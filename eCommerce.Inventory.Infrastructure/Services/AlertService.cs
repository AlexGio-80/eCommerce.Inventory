using System.Globalization;
using System.Net;
using eCommerce.Inventory.Domain.Entities;
using eCommerce.Inventory.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace eCommerce.Inventory.Infrastructure.Services;

/// <summary>
/// Avvisi sugli acquisti di sigillati (Fase 4 dell'analisi acquisti): valuta le regole sui dati del
/// giorno (listino Cardmarket, storico giornaliero dei sigillati, classifica delle opportunità).
///
/// Una regola vale per un prodotto o per tutti quelli che passano i suoi filtri. Per ogni regola,
/// i prodotti per cui la condizione è diventata vera in questo giro diventano un unico avviso con
/// l'elenco; l'email è un unico riepilogo per giro.
/// </summary>
public class AlertService
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly CultureInfo Italian = CultureInfo.GetCultureInfo("it-IT");

    /// <summary>Prodotti elencati per esteso in un avviso; gli altri si riassumono con il numero.</summary>
    private const int MaxListedProducts = 15;

    /// <summary>
    /// Resa dell'apertura oltre la quale l'avviso non si fida: nelle revisioni erano sempre trend
    /// fermi o di riempimento (mazzi con trend di 3 € e nessuna offerta). Le opportunità vere arrivano
    /// al +215% (Secret Lair). È una difesa in più rispetto al "Prezzo CM dubbio" della classifica.
    /// </summary>
    public const decimal MaxCredibleOpeningRoi = 300m;

    private readonly ApplicationDbContext _db;
    private readonly IEmailSender _email;
    private readonly ILogger<AlertService> _logger;

    public AlertService(ApplicationDbContext db, IEmailSender email, ILogger<AlertService> logger)
    {
        _db = db;
        _email = email;
        _logger = logger;
    }

    /// <summary>
    /// Per quanto un prodotto uscito dalla condizione resta ricordato: se rientra prima non c'è un avviso
    /// nuovo. Le rinotifiche osservate (prodotti che oscillano intorno alla soglia, nuovi minimi di pochi
    /// centesimi) arrivavano a 2–9 giorni di distanza.
    /// </summary>
    public static readonly TimeSpan RenotifySilence = TimeSpan.FromDays(14);

    /// <summary>
    /// "Prezzo al minimo": di quanto il trend deve stare sotto il minimo precedente perché valga come
    /// minimo nuovo. A dicembre 2026 metà dei minimi segnalati erano cali dello 0,06–0,6%.
    /// </summary>
    public const decimal MinNewLowMarginPercent = 1m;

    /// <exception cref="InvalidOperationException">Se un'altra valutazione è in corso.</exception>
    public async Task<AlertEvaluationResult> EvaluateAsync(CancellationToken cancellationToken = default)
    {
        if (!await Gate.WaitAsync(0, cancellationToken))
            throw new InvalidOperationException("La valutazione degli avvisi è già in corso");

        try
        {
            var rules = await _db.AlertRules.Where(r => r.IsActive).ToListAsync(cancellationToken);
            var context = await LoadContextAsync(rules, cancellationToken);
            var created = new List<AlertNotification>();
            var digest = new List<DigestEntry>();

            var now = DateTime.UtcNow;

            foreach (var rule in rules)
            {
                var current = MatchesWithOwned(rule, context);
                var previous = await _db.AlertRuleMatches.Where(m => m.AlertRuleId == rule.Id).ToListAsync(cancellationToken);
                var previousById = previous.ToDictionary(m => m.SealedProductId);

                var fresh = current.Where(m => !previousById.ContainsKey(m.ProductId)).ToList();
                foreach (var match in fresh)
                    _db.AlertRuleMatches.Add(new AlertRuleMatch { AlertRuleId = rule.Id, SealedProductId = match.ProductId });

                if (fresh.Count > 0)
                {
                    var notification = BuildNotification(rule, fresh);
                    _db.AlertNotifications.Add(notification);
                    created.Add(notification);
                    if (notification.EmailRequested) digest.Add(BuildDigestEntry(notification, fresh, context));
                }

                var currentIds = current.Select(m => m.ProductId).ToHashSet();
                foreach (var match in previous)
                {
                    if (currentIds.Contains(match.SealedProductId))
                        match.NotMatchingSince = null; // rientrato entro il periodo di silenzio: nessun avviso
                    else if (match.NotMatchingSince == null)
                        match.NotMatchingSince = now;
                    else if (now - match.NotMatchingSince.Value >= RenotifySilence)
                        _db.AlertRuleMatches.Remove(match); // se ridiventa vera, l'avviso scatta di nuovo
                }

                rule.LastEvaluatedAt = DateTime.UtcNow;
            }

            await _db.SaveChangesAsync(cancellationToken);

            var emailed = await SendDigestAsync(digest, cancellationToken);

            _logger.LogInformation("Avvisi acquisti: {Rules} regole valutate, {New} avvisi nuovi, email {Email}",
                rules.Count, created.Count, emailed);

            return new AlertEvaluationResult(rules.Count, created.Count, emailed);
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>
    /// Avviso che non nasce da una regola (es. un drop nuovo nel negozio Secret Lair): campanella e,
    /// se richiesta, email.
    /// </summary>
    public async Task NotifyAsync(string title, string message, bool sendEmail, CancellationToken cancellationToken = default)
    {
        var notification = new AlertNotification
        {
            Title = Truncate(title, 300),
            Message = Truncate(message, 2000),
            EmailRequested = sendEmail
        };
        _db.AlertNotifications.Add(notification);
        await _db.SaveChangesAsync(cancellationToken);

        if (sendEmail) await SendDigestAsync(new List<DigestEntry> { new(notification, null, 0) }, cancellationToken);
    }

    private static AlertNotification BuildNotification(AlertRule rule, List<Match> fresh)
    {
        var ordered = fresh.OrderByDescending(m => m.SortKey).ToList();
        var single = ordered.Count == 1 ? ordered[0] : null;
        var sets = ordered.Select(m => m.SetCode).Distinct().ToList();

        var lines = ordered.Take(MaxListedProducts).Select(m => single != null ? m.Detail : $"• {m.ProductName}: {m.Detail}").ToList();

        return new AlertNotification
        {
            AlertRuleId = rule.Id,
            SealedProductId = single?.ProductId,
            SetCode = sets.Count == 1 ? sets[0] : null,
            Title = Truncate(single != null ? $"{rule.Name}: {single.ProductName}" : $"{rule.Name}: {ordered.Count} prodotti", 300),
            Message = FitMessage(lines, ordered.Count),
            EmailRequested = rule.SendEmail
        };
    }

    /// <summary>
    /// Righe dell'email per un avviso di regola: gli stessi prodotti dell'avviso, ciascuno con i link
    /// per aprirlo su Card Trader e su Cardmarket (per fare il carrello senza cercarli a mano).
    /// </summary>
    private static DigestEntry BuildDigestEntry(AlertNotification notification, List<Match> fresh, EvaluationContext context)
    {
        var ordered = fresh.OrderByDescending(m => m.SortKey).ToList();
        var lines = ordered.Take(MaxListedProducts).Select(m =>
        {
            var info = context.Products[m.ProductId];
            var cmName = info.CardmarketId is { } cmId ? context.CardmarketNames.GetValueOrDefault(cmId) : null;
            return new DigestLine(ordered.Count == 1 ? m.Detail : $"{m.ProductName}: {m.Detail}",
                info.CardTraderBlueprintId, cmName ?? info.Name);
        }).ToList();
        return new DigestEntry(notification, lines, ordered.Count);
    }

    /// <summary>Link Card Trader del prodotto (pagina del blueprint, con le offerte).</summary>
    public static string CardTraderUrl(int blueprintId) => $"https://www.cardtrader.com/cards/{blueprintId}";

    /// <summary>Cardmarket non ha un indirizzo per id prodotto: si apre la ricerca col nome esatto.</summary>
    public static string CardmarketSearchUrl(string name) =>
        "https://www.cardmarket.com/en/Magic/Products/Search?searchString=" + Uri.EscapeDataString(name);

    /// <summary>
    /// Corpo HTML dell'email di riepilogo. Gli avvisi di regola elencano i prodotti con i link CT e CM;
    /// gli altri (es. drop Secret Lair) mostrano il loro testo.
    /// </summary>
    public static string BuildDigestBody(IEnumerable<DigestEntry> entries)
    {
        static string Link(string url, string text) => $"<a href=\"{WebUtility.HtmlEncode(url)}\">{text}</a>";

        static string Item(DigestEntry e)
        {
            var title = $"<strong>{WebUtility.HtmlEncode(e.Notification.Title)}</strong>";
            if (e.Lines == null)
                return $"<li>{title}<br>{WebUtility.HtmlEncode(e.Notification.Message).Replace("\n", "<br>")}</li>";

            var bullet = e.TotalProducts == 1 ? string.Empty : "• ";
            var rows = e.Lines.Select(l =>
            {
                var links = new List<string>();
                if (l.CardTraderBlueprintId is { } bp) links.Add(Link(CardTraderUrl(bp), "Card Trader"));
                if (!string.IsNullOrWhiteSpace(l.CardmarketName)) links.Add(Link(CardmarketSearchUrl(l.CardmarketName), "Cardmarket"));
                return bullet + WebUtility.HtmlEncode(l.Text) + (links.Count > 0 ? " — " + string.Join(" · ", links) : string.Empty);
            }).ToList();
            if (e.TotalProducts > e.Lines.Count)
                rows.Add(WebUtility.HtmlEncode($"… e altri {e.TotalProducts - e.Lines.Count} prodotti (scheda Opportunità o Avvisi della pagina Acquisti)"));
            return $"<li>{title}<br>{string.Join("<br>", rows)}</li>";
        }

        return "<p>Nuovi avvisi sugli acquisti di sigillati:</p><ul>"
               + string.Concat(entries.Select(Item))
               + "</ul><p>Dettagli nella pagina Acquisti di eCommerce.Inventory.</p>";
    }

    /// <summary>
    /// Elenco dei prodotti entro la lunghezza della colonna, solo a righe intere, con il conto di
    /// quelli rimasti fuori. Tagliare il testo a 2.000 caratteri spezzava l'ultima riga e perdeva il
    /// "… e altri N" (avviso "Da tenere" del 15/10: 14 prodotti visibili su 25, nessun cenno agli altri).
    /// </summary>
    public static string FitMessage(List<string> lines, int total, int maxLength = MaxMessageLength)
    {
        string Trailer(int shown) => $"… e altri {total - shown} prodotti (scheda Opportunità o Avvisi della pagina Acquisti)";
        string Compose(int shown) => string.Join("\n", lines.Take(shown).Concat(shown < total ? new[] { Trailer(shown) } : Array.Empty<string>()));

        var shown = lines.Count;
        while (shown > 1 && Compose(shown).Length > maxLength) shown--;
        return Truncate(Compose(shown), maxLength);
    }

    private const int MaxMessageLength = 2000;

    public async Task SendTestEmailAsync(CancellationToken cancellationToken = default) =>
        await _email.SendAsync("Avvisi acquisti — email di prova",
            "<p>Se leggi questo messaggio, l'invio degli avvisi sugli acquisti di eCommerce.Inventory è configurato correttamente.</p>",
            cancellationToken);

    public bool EmailConfigured => _email.IsConfigured;

    public async Task<List<AlertRuleDto>> ListRulesAsync(CancellationToken cancellationToken = default)
    {
        var matches = await _db.AlertRuleMatches.AsNoTracking()
            .Where(m => m.NotMatchingSince == null)
            .GroupBy(m => m.AlertRuleId)
            .Select(g => new { RuleId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.RuleId, x => x.Count, cancellationToken);

        return (await _db.AlertRules.AsNoTracking().Include(r => r.SealedProduct).OrderBy(r => r.Name).ToListAsync(cancellationToken))
            .Select(r => MapRule(r, matches.GetValueOrDefault(r.Id)))
            .ToList();
    }

    /// <exception cref="ArgumentException">Dati non validi.</exception>
    public async Task<AlertRuleDto> SaveRuleAsync(int? id, AlertRuleInput input, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(input.Name)) throw new ArgumentException("Il nome è obbligatorio");
        if (input.Threshold <= 0 && input.Type != AlertRuleType.OpeningOpportunity)
            throw new ArgumentException("La soglia deve essere maggiore di zero");
        if (input.Type == AlertRuleType.PriceAtLow && input.Threshold < 7)
            throw new ArgumentException("Per \"prezzo al minimo\" la soglia sono i giorni di storico: almeno 7");
        if (input.Type == AlertRuleType.HoldCandidate && input.Threshold > 100)
            throw new ArgumentException("Per \"da tenere\" la soglia è il punteggio minimo, da 0 a 100");

        SealedProduct? product = null;
        if (input.SealedProductId is { } productId)
        {
            product = await _db.SealedProducts.FirstOrDefaultAsync(p => p.Id == productId, cancellationToken)
                      ?? throw new ArgumentException($"Prodotto {productId} inesistente");
            if (product.CardmarketId == null && input.Type != AlertRuleType.OpeningOpportunity)
                throw new ArgumentException($"\"{product.Name}\" non ha un prodotto Cardmarket abbinato: il prezzo non è controllabile");
        }

        AlertRule rule;
        if (id is { } existingId)
        {
            rule = await _db.AlertRules.FirstOrDefaultAsync(r => r.Id == existingId, cancellationToken)
                   ?? throw new ArgumentException($"Regola {existingId} inesistente");

            // Cambiando la condizione lo stato precedente non vale più: si riparte da zero.
            if (rule.Type != input.Type || rule.SealedProductId != product?.Id || rule.Threshold != input.Threshold
                || rule.UseLowPrice != input.UseLowPrice || rule.SetCode != Clean(input.SetCode)?.ToUpperInvariant()
                || rule.Category != Clean(input.Category) || rule.Subtype != Clean(input.Subtype)
                || rule.RecentReleaseDays != input.RecentReleaseDays)
            {
                _db.AlertRuleMatches.RemoveRange(await _db.AlertRuleMatches.Where(m => m.AlertRuleId == rule.Id).ToListAsync(cancellationToken));
            }
        }
        else
        {
            rule = new AlertRule();
            _db.AlertRules.Add(rule);
        }

        rule.Name = Truncate(input.Name.Trim(), 200);
        rule.Type = input.Type;
        rule.SealedProductId = product?.Id;
        // Con un prodotto preciso i filtri non servono: si azzerano per non lasciare condizioni nascoste.
        rule.SetCode = product == null ? Clean(input.SetCode)?.ToUpperInvariant() : null;
        rule.Category = product == null ? Clean(input.Category) : null;
        rule.Subtype = product == null ? Clean(input.Subtype) : null;
        rule.RecentReleaseDays = product == null && input.RecentReleaseDays is > 0 ? input.RecentReleaseDays : null;
        rule.Threshold = input.Threshold;
        rule.UseLowPrice = input.Type == AlertRuleType.PriceBelow && input.UseLowPrice;
        rule.IsActive = input.IsActive;
        rule.SendEmail = input.SendEmail;

        await _db.SaveChangesAsync(cancellationToken);
        rule.SealedProduct = product;
        return MapRule(rule, 0);
    }

    public async Task<bool> DeleteRuleAsync(int id, CancellationToken cancellationToken = default)
    {
        var rule = await _db.AlertRules.FirstOrDefaultAsync(r => r.Id == id, cancellationToken);
        if (rule == null) return false;
        _db.AlertRules.Remove(rule);
        await _db.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<AlertNotificationList> ListNotificationsAsync(int take, CancellationToken cancellationToken = default)
    {
        var unread = await _db.AlertNotifications.CountAsync(n => n.ReadAt == null, cancellationToken);
        var items = await _db.AlertNotifications.AsNoTracking()
            .OrderByDescending(n => n.CreatedAt)
            .Take(Math.Clamp(take, 1, 500))
            .Select(n => new AlertNotificationDto(n.Id, n.AlertRuleId, n.SealedProductId, n.SetCode, n.Title, n.Message,
                n.CreatedAt, n.ReadAt, n.EmailRequested, n.EmailSentAt, n.EmailError))
            .ToListAsync(cancellationToken);
        return new AlertNotificationList(unread, _email.IsConfigured, items);
    }

    /// <summary>Segna come letto un avviso, o tutti se <paramref name="id"/> è null.</summary>
    public async Task MarkReadAsync(int? id, CancellationToken cancellationToken = default)
    {
        var unread = await _db.AlertNotifications
            .Where(n => n.ReadAt == null && (id == null || n.Id == id))
            .ToListAsync(cancellationToken);
        foreach (var n in unread) n.ReadAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(cancellationToken);
    }

    private static AlertRuleDto MapRule(AlertRule r, int matching) => new(
        r.Id, r.Name, r.Type, r.SealedProductId, r.SealedProduct?.Name, r.SetCode, r.Category, r.Subtype, r.RecentReleaseDays,
        r.Threshold, r.UseLowPrice, r.IsActive, r.SendEmail, r.LastEvaluatedAt, matching);

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    // ---------------------------------------------------------------------------------------------
    // Valutazione

    private record ProductInfo(int Id, string Name, string? Category, string? Subtype, string MainSetCode, DateOnly? ReleaseDate, int? CardmarketId, int? CardTraderBlueprintId);

    private record EvaluationContext(
        Dictionary<int, ProductInfo> Products,
        Dictionary<int, string> CardmarketNames,
        Dictionary<int, CardmarketLatestPrice> LatestPrices,
        Dictionary<int, decimal?> TrendWeekAgo,
        Dictionary<int, List<(DateOnly Date, decimal Trend)>> History,
        Dictionary<int, DateOnly> FirstSeen,
        List<SealedOpportunity> Opportunities,
        Dictionary<int, int> OwnedSealed);

    private async Task<EvaluationContext> LoadContextAsync(List<AlertRule> rules, CancellationToken cancellationToken)
    {
        var sets = await _db.MtgjsonSets.AsNoTracking().Select(s => new { s.Code, s.ParentCode, s.ReleaseDate }).ToListAsync(cancellationToken);
        var setByCode = sets.ToDictionary(s => s.Code);
        string MainOf(string code) =>
            setByCode.TryGetValue(code, out var s) && s.ParentCode != null && setByCode.ContainsKey(s.ParentCode) ? s.ParentCode : code;

        // I case si escludono: non si comprano, e il loro prezzo Cardmarket è spesso abbinato male.
        var products = (await _db.SealedProducts.AsNoTracking()
                .Where(p => p.Category == null || !p.Category.EndsWith("_case"))
                .Select(p => new { p.Id, p.Name, p.Category, p.Subtype, p.SetCode, p.CardmarketId, p.CardTraderBlueprintId })
                .ToListAsync(cancellationToken))
            .Select(p =>
            {
                var main = MainOf(p.SetCode);
                return new ProductInfo(p.Id, p.Name, p.Category, p.Subtype, main,
                    setByCode.TryGetValue(main, out var s) ? s.ReleaseDate : null, p.CardmarketId, p.CardTraderBlueprintId);
            })
            .ToDictionary(p => p.Id);

        // Nome Cardmarket per il link di ricerca nell'email.
        var cardmarketNames = await _db.CardmarketProducts.AsNoTracking()
            .Where(c => _db.SealedProducts.Any(s => s.CardmarketId == c.IdProduct))
            .ToDictionaryAsync(c => c.IdProduct, c => c.Name, cancellationToken);

        var latest = await _db.CardmarketLatestPrices.AsNoTracking()
            .Where(p => _db.SealedProducts.Any(s => s.CardmarketId == p.IdProduct))
            .ToDictionaryAsync(p => p.IdProduct, cancellationToken);

        var today = DateOnly.FromDateTime(DateTime.Today);
        var weekAgo = today.AddDays(-7);
        var trendWeekAgo = await _db.CardmarketPriceSnapshots.AsNoTracking()
            .Where(s => s.Date == weekAgo && _db.SealedProducts.Any(p => p.CardmarketId == s.IdProduct))
            .ToDictionaryAsync(s => s.IdProduct, s => s.Trend, cancellationToken);

        // Storico per "prezzo al minimo": solo se qualche regola lo usa, ed è il più lungo richiesto.
        var lowWindow = rules.Where(r => r.Type == AlertRuleType.PriceAtLow).Select(r => (int)r.Threshold).DefaultIfEmpty(0).Max();
        var history = new Dictionary<int, List<(DateOnly, decimal)>>();
        var firstSeen = new Dictionary<int, DateOnly>();
        if (lowWindow > 0)
        {
            var from = today.AddDays(-lowWindow);
            history = (await _db.CardmarketPriceSnapshots.AsNoTracking()
                    .Where(s => s.Date >= from && s.Trend != null && _db.SealedProducts.Any(p => p.CardmarketId == s.IdProduct))
                    .Select(s => new { s.IdProduct, s.Date, Trend = s.Trend!.Value })
                    .ToListAsync(cancellationToken))
                .GroupBy(s => s.IdProduct)
                .ToDictionary(g => g.Key, g => g.Select(s => (s.Date, s.Trend)).ToList());
            // Prima rilevazione di ogni prodotto: il minimo di una finestra ha senso solo se lo storico
            // del prodotto parte prima della finestra.
            firstSeen = await _db.CardmarketPriceSnapshots.AsNoTracking()
                .Where(s => _db.SealedProducts.Any(p => p.CardmarketId == s.IdProduct))
                .GroupBy(s => s.IdProduct)
                .Select(g => new { IdProduct = g.Key, First = g.Min(s => s.Date) })
                .ToDictionaryAsync(x => x.IdProduct, x => x.First, cancellationToken);
        }

        var lastDate = await _db.SealedOpportunities.Select(o => (DateOnly?)o.Date).MaxAsync(cancellationToken);
        var opportunities = lastDate == null
            ? new List<SealedOpportunity>()
            : await _db.SealedOpportunities.AsNoTracking().Where(o => o.Date == lastDate).ToListAsync(cancellationToken);

        // Copie già comprate e ancora chiuse: l'avviso lo dice, così si capisce subito se interessa
        // comprarne altre o se è un prodotto che si ha già.
        var ownedSealed = await _db.ProductPurchases.AsNoTracking()
            .Where(p => p.OpenedAt == null)
            .GroupBy(p => p.SealedProductId)
            .Select(g => new { ProductId = g.Key, Quantity = g.Sum(p => p.Quantity) })
            .ToDictionaryAsync(x => x.ProductId, x => x.Quantity, cancellationToken);

        return new EvaluationContext(products, cardmarketNames, latest, trendWeekAgo, history, firstSeen, opportunities, ownedSealed);
    }

    /// <param name="SortKey">Per ordinare l'elenco nell'avviso: prima i prodotti più interessanti.</param>
    private record Match(int ProductId, string ProductName, string SetCode, string Detail, decimal SortKey);

    /// <summary>Prodotti a cui si applica la regola: quello scelto, o tutti quelli che passano i filtri.</summary>
    private static IEnumerable<ProductInfo> InScope(AlertRule rule, EvaluationContext context)
    {
        if (rule.SealedProductId is { } id)
            return context.Products.TryGetValue(id, out var p) ? new[] { p } : Array.Empty<ProductInfo>();

        var today = DateOnly.FromDateTime(DateTime.Today);
        return context.Products.Values.Where(p =>
            (rule.SetCode == null || string.Equals(p.MainSetCode, rule.SetCode, StringComparison.OrdinalIgnoreCase))
            && (rule.Category == null || p.Category == rule.Category)
            && (rule.Subtype == null || p.Subtype == rule.Subtype)
            && (rule.RecentReleaseDays == null || (p.ReleaseDate is { } release && release >= today.AddDays(-rule.RecentReleaseDays.Value))));
    }

    private static List<Match> MatchesWithOwned(AlertRule rule, EvaluationContext context) =>
        Matches(rule, context)
            .Select(m => context.OwnedSealed.TryGetValue(m.ProductId, out var owned) && owned > 0
                ? m with { Detail = $"{m.Detail} — ne hai già {owned} {(owned == 1 ? "chiuso" : "chiusi")}" }
                : m)
            .ToList();

    private static List<Match> Matches(AlertRule rule, EvaluationContext context)
    {
        var result = new List<Match>();
        var today = DateOnly.FromDateTime(DateTime.Today);

        if (rule.Type == AlertRuleType.OpeningOpportunity)
        {
            var scope = InScope(rule, context).Select(p => p.Id).ToHashSet();
            foreach (var o in context.Opportunities.Where(o => o.Decision == "Apri" && o.OpeningRoiPercent >= rule.Threshold
                         && o.OpeningRoiPercent <= MaxCredibleOpeningRoi && scope.Contains(o.SealedProductId)))
            {
                var info = context.Products[o.SealedProductId];
                result.Add(new Match(info.Id, info.Name, info.MainSetCode,
                    $"aprirlo rende il {o.OpeningRoiPercent!.Value.ToString("+0.0;-0.0", Italian)}% (valore atteso netto {Euro(o.OpenValueCm ?? 0)}, trend {Euro(o.CmTrend ?? 0)})",
                    o.OpeningRoiPercent.Value));
            }
            return result;
        }

        if (rule.Type == AlertRuleType.HoldCandidate)
        {
            var scope = InScope(rule, context).Select(p => p.Id).ToHashSet();
            foreach (var o in context.Opportunities.Where(o => o.IsHoldCandidate && o.HoldScore >= rule.Threshold && scope.Contains(o.SealedProductId)))
            {
                var info = context.Products[o.SealedProductId];
                var age = o.ReleaseAgeMonths is { } months ? $", uscito {months} mesi fa" : string.Empty;
                result.Add(new Match(info.Id, info.Name, info.MainSetCode,
                    $"da tenere, punteggio {o.HoldScore!.Value.ToString("0.0", Italian)}: le carte valgono il {o.FloorPercent?.ToString("0", Italian)}% del prezzo (trend {Euro(o.CmTrend ?? 0)}){age}",
                    o.HoldScore.Value));
            }
            return result;
        }

        foreach (var info in InScope(rule, context))
        {
            if (info.CardmarketId is not { } cmId || !context.LatestPrices.TryGetValue(cmId, out var price)) continue;

            switch (rule.Type)
            {
                case AlertRuleType.PriceBelow:
                {
                    var value = rule.UseLowPrice ? price.Low : price.Trend;
                    if (value is > 0 && value <= rule.Threshold)
                        result.Add(new Match(info.Id, info.Name, info.MainSetCode,
                            $"{(rule.UseLowPrice ? "prezzo più basso" : "trend")} Cardmarket {Euro(value.Value)}, sotto la soglia di {Euro(rule.Threshold)}",
                            rule.Threshold - value.Value));
                    break;
                }

                case AlertRuleType.PriceDrop:
                {
                    var before = context.TrendWeekAgo.GetValueOrDefault(cmId);
                    if (price.Trend is > 0 && before is > 0)
                    {
                        var drop = (before.Value - price.Trend.Value) / before.Value * 100m;
                        if (drop >= rule.Threshold)
                            result.Add(new Match(info.Id, info.Name, info.MainSetCode,
                                $"trend sceso del {drop.ToString("0.0", Italian)}% in 7 giorni, da {Euro(before.Value)} a {Euro(price.Trend.Value)}",
                                drop));
                    }
                    break;
                }

                case AlertRuleType.PriceAtLow:
                {
                    // Un minimo ha senso solo se lo storico del prodotto copre tutta la finestra: uno
                    // comparso su Cardmarket da pochi giorni avrebbe un "minimo dei 90 giorni" di pochi giorni.
                    var window = (int)rule.Threshold;
                    if (!context.FirstSeen.TryGetValue(cmId, out var first) || first > today.AddDays(-window)) break;
                    if (price.Trend is not > 0 || !context.History.TryGetValue(cmId, out var points)) break;

                    // Serve un minimo vero: un trend sceso di pochi centesimi sotto il precedente
                    // (es. 280,21 → 280,04 €) non è un'occasione.
                    var previousMin = points.Where(p => p.Date < today).Select(p => p.Trend).DefaultIfEmpty(decimal.MaxValue).Min();
                    if (previousMin != decimal.MaxValue && price.Trend.Value <= previousMin * (1 - MinNewLowMarginPercent / 100m))
                        result.Add(new Match(info.Id, info.Name, info.MainSetCode,
                            $"trend {Euro(price.Trend.Value)}, il più basso degli ultimi {window} giorni (minimo precedente {Euro(previousMin)})",
                            (previousMin - price.Trend.Value) / previousMin * 100m));
                    break;
                }
            }
        }

        return result;
    }

    /// <summary>Un'unica email per giro con tutti gli avvisi nuovi; l'esito resta sull'avviso.</summary>
    private async Task<string> SendDigestAsync(List<DigestEntry> entries, CancellationToken cancellationToken)
    {
        var notifications = entries.Select(e => e.Notification).ToList();
        if (notifications.Count == 0) return "nessun avviso da inviare";
        if (!_email.IsConfigured)
        {
            foreach (var n in notifications) n.EmailError = "Invio email non configurato";
            await _db.SaveChangesAsync(cancellationToken);
            return "non configurata";
        }

        var body = BuildDigestBody(entries);
        var subject = notifications.Count == 1 ? notifications[0].Title : $"{notifications.Count} nuovi avvisi sugli acquisti";

        try
        {
            await _email.SendAsync(Truncate(subject, 200), body, cancellationToken);
            foreach (var n in notifications) n.EmailSentAt = DateTime.UtcNow;
            await _db.SaveChangesAsync(cancellationToken);
            return "inviata";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Invio email degli avvisi fallito");
            foreach (var n in notifications) n.EmailError = Truncate($"{ex.GetType().Name}: {ex.Message}", 1000);
            await _db.SaveChangesAsync(cancellationToken);
            return "fallita";
        }
    }

    private static string Euro(decimal value) => value.ToString("C2", Italian);

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];
}

/// <summary>Prodotto nell'email di riepilogo, con gli id per i link CT e CM.</summary>
public record DigestLine(string Text, int? CardTraderBlueprintId, string? CardmarketName);

/// <param name="Lines">Prodotti elencati (avvisi di regola); null per gli avvisi solo testo.</param>
/// <param name="TotalProducts">Prodotti dell'avviso, anche quelli oltre l'elenco.</param>
public record DigestEntry(AlertNotification Notification, List<DigestLine>? Lines, int TotalProducts);

public record AlertEvaluationResult(int RulesEvaluated, int NewNotifications, string Email);

/// <param name="SealedProductId">Un solo prodotto; null = tutti quelli che passano i filtri.</param>
/// <param name="RecentReleaseDays">Solo uscite di non più di tanti giorni fa, comprese quelle in arrivo.</param>
public record AlertRuleInput(
    string Name,
    AlertRuleType Type,
    int? SealedProductId,
    string? SetCode,
    string? Category,
    decimal Threshold,
    bool UseLowPrice,
    bool IsActive,
    bool SendEmail,
    string? Subtype = null,
    int? RecentReleaseDays = null);

/// <param name="MatchingCount">Prodotti per cui la regola è vera dall'ultima valutazione.</param>
public record AlertRuleDto(
    int Id,
    string Name,
    AlertRuleType Type,
    int? SealedProductId,
    string? ProductName,
    string? SetCode,
    string? Category,
    string? Subtype,
    int? RecentReleaseDays,
    decimal Threshold,
    bool UseLowPrice,
    bool IsActive,
    bool SendEmail,
    DateTime? LastEvaluatedAt,
    int MatchingCount);

public record AlertNotificationDto(
    int Id,
    int? AlertRuleId,
    int? SealedProductId,
    string? SetCode,
    string Title,
    string Message,
    DateTime CreatedAt,
    DateTime? ReadAt,
    bool EmailRequested,
    DateTime? EmailSentAt,
    string? EmailError);

public record AlertNotificationList(int Unread, bool EmailConfigured, List<AlertNotificationDto> Items);
