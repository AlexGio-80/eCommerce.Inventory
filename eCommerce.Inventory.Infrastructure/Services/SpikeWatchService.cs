using System.Text.Json;
using eCommerce.Inventory.Application.DTOs;
using eCommerce.Inventory.Application.Interfaces;
using eCommerce.Inventory.Domain.Entities;
using eCommerce.Inventory.Infrastructure.ExternalServices.Cardmarket;
using eCommerce.Inventory.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace eCommerce.Inventory.Infrastructure.Services;

/// <summary>
/// Osservatorio degli spike (feature 008, Fase 0): solo raccolta dati.
///
/// Ogni mattina, sul listino Cardmarket completo appena scaricato, cerca le singole schizzate
/// (<c>Avg1 ≥ Ratio × Avg30</c>) e le segue per <c>WatchDays</c> giorni: ogni giorno il prezzo CM dal
/// listino, nei giorni <c>ReadDays</c> anche il mercato Card Trader. Dopo qualche settimana i dati dicono se
/// fra lo spike su CM e il prezzo su CT resta una finestra per comprare su CM e rivendere su CT.
/// </summary>
public class SpikeWatchService
{
    /// <summary>Categoria "Magic Single" del listino Cardmarket.</summary>
    public const int SingleCategoryId = 1;

    /// <summary>Espansioni escluse dai segnali (nome che contiene questo testo).</summary>
    private const string ArtSeries = "Art Series";
    // Varianti Card Trader dei set ("Kaldheim Prerelease", "Ikoria: Lair of Behemoths Collectors"): quasi solo
    // foil, quindi senza offerte non foil da confrontare.
    private const string Prerelease = " Prerelease";
    private const string Collectors = " Collectors";
    private const string Collector = " Collector";

    /// <summary>Errori Card Trader consecutivi dopo cui il giro si ferma (sito giù o in manutenzione).</summary>
    private const int MaxConsecutiveErrors = 5;

    private readonly ApplicationDbContext _db;
    private readonly ICardTraderApiService _cardTraderApi;
    private readonly IConfiguration _configuration;
    private readonly ILogger<SpikeWatchService> _logger;

    public SpikeWatchService(
        ApplicationDbContext db,
        ICardTraderApiService cardTraderApi,
        IConfiguration configuration,
        ILogger<SpikeWatchService> logger)
    {
        _db = db;
        _cardTraderApi = cardTraderApi;
        _configuration = configuration;
        _logger = logger;
    }

    public SpikeWatchSettings Settings => SpikeWatchSettings.From(_configuration);

    /// <summary>
    /// Dal listino del giorno: prezzo CM delle carte già seguite e nuove carte da seguire. Non chiama Card
    /// Trader. Si può ripetere sullo stesso listino: non duplica né le carte né le letture.
    /// </summary>
    public async Task RecordFromPriceGuideAsync(
        IReadOnlyCollection<CardmarketPriceGuideEntry> guide, DateOnly date, CancellationToken cancellationToken = default)
    {
        var settings = Settings;
        if (!settings.Enabled) return;

        var prices = guide.GroupBy(p => p.IdProduct).ToDictionary(g => g.Key, g => g.First());

        var active = await _db.SpikeWatches
            .Include(w => w.Readings.Where(r => r.Date == date))
            .Where(w => w.EndsOn >= date && w.SignalDate <= date)
            .ToListAsync(cancellationToken);

        foreach (var watch in active)
        {
            if (prices.TryGetValue(watch.IdProduct, out var price))
                ApplyCardmarket(ReadingFor(watch, date), price);
        }

        var candidates = SelectSignals(prices.Values, settings);
        var watched = active.Select(w => w.IdProduct).ToHashSet();
        var newCandidates = candidates.Where(c => !watched.Contains(c.IdProduct)).ToList();

        var takenToday = active.Count(w => w.SignalDate == date);
        var room = Math.Max(0, settings.MaxNewPerDay - takenToday);

        var blueprints = newCandidates.Count == 0 || room == 0
            ? new Dictionary<int, int>()
            : await BlueprintsByCardmarketIdAsync(newCandidates.Select(c => c.IdProduct).ToHashSet(), settings.MinReleaseDate, cancellationToken);

        var matched = newCandidates.Where(c => blueprints.ContainsKey(c.IdProduct)).ToList();
        var taken = matched.Take(room).ToList();

        foreach (var price in taken)
        {
            var watch = new SpikeWatch
            {
                IdProduct = price.IdProduct,
                BlueprintId = blueprints[price.IdProduct],
                SignalDate = date,
                EndsOn = date.AddDays(settings.WatchDays),
                Avg1 = price.Avg1,
                Avg7 = price.Avg7,
                Avg30 = price.Avg30,
                Trend = price.Trend,
                Low = price.Low
            };
            ApplyCardmarket(ReadingFor(watch, date), price);
            _db.SpikeWatches.Add(watch);
        }

        await _db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation(
            "Osservatorio spike, listino del {Date:dd/MM/yyyy}: {Signals} segnali ({New} non già seguiti), {Matched} con un blueprint Card Trader (espansioni dal {MinRelease:dd/MM/yyyy}), {Taken} presi (tetto {Max} al giorno, {Before} già presi oggi). Carte seguite: {Active}",
            date, candidates.Count, newCandidates.Count, matched.Count, settings.MinReleaseDate, taken.Count, settings.MaxNewPerDay, takenToday,
            active.Count + taken.Count);
    }

    /// <summary>
    /// Mercato Card Trader delle carte seguite che oggi hanno un giorno di lettura e non sono ancora state
    /// lette. Una chiamata per carta, nella coda condivisa del limite di 20 al minuto.
    /// </summary>
    public async Task<int> ReadCardTraderAsync(CancellationToken cancellationToken = default)
    {
        var settings = Settings;
        if (!settings.Enabled) return 0;

        var today = DateOnly.FromDateTime(DateTime.Now);
        var myUserId = _configuration.GetValue<int>("CardTraderApi:UserId", 0);

        var watches = await _db.SpikeWatches
            .Include(w => w.Blueprint)
            .Include(w => w.Readings.Where(r => r.Date == today))
            .Where(w => w.SignalDate <= today && w.EndsOn >= today)
            .OrderBy(w => w.SignalDate)
            .ToListAsync(cancellationToken);

        var due = watches
            .Where(w => IsReadDay(w.SignalDate, today, settings.ReadDays))
            .Where(w => w.Readings.All(r => r.CtReadAt == null))
            .ToList();

        var read = 0;
        var errors = 0;
        foreach (var watch in due)
        {
            try
            {
                var offers = await _cardTraderApi.GetMarketplaceProductsAsync(watch.Blueprint!.CardTraderId, cancellationToken);
                ApplyCardTrader(ReadingFor(watch, today), offers, myUserId);
                await _db.SaveChangesAsync(cancellationToken);
                read++;
                errors = 0;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Osservatorio spike: lettura Card Trader fallita per il blueprint {BlueprintId}", watch.BlueprintId);
                if (++errors >= MaxConsecutiveErrors)
                {
                    _logger.LogError("Osservatorio spike: {Errors} errori Card Trader di fila, giro interrotto", errors);
                    break;
                }
            }
        }

        _logger.LogInformation("Osservatorio spike: {Read}/{Due} carte lette su Card Trader ({Active} seguite)",
            read, due.Count, watches.Count);
        return read;
    }

    /// <summary>
    /// Singole schizzate, la più cara (per Avg30) per prima: col tetto giornaliero restano fuori le meno
    /// interessanti da comprare. Sopra <c>MaxAvg30</c> restano fuori le carte da collezione (Power, dual di
    /// Alpha/Beta): una sola vendita raddoppia la media e su Card Trader non hanno offerte.
    /// </summary>
    public static List<CardmarketPriceGuideEntry> SelectSignals(
        IEnumerable<CardmarketPriceGuideEntry> guide, SpikeWatchSettings settings) =>
        guide.Where(p => p.IdCategory == SingleCategoryId
                         && p.Avg30 >= settings.MinAvg30
                         && p.Avg30 <= settings.MaxAvg30
                         && p.Trend >= settings.MinTrend
                         && p.Avg1 >= settings.Ratio * p.Avg30)
            .OrderByDescending(p => p.Avg30)
            .ThenBy(p => p.IdProduct)
            .ToList();

    public static bool IsReadDay(DateOnly signalDate, DateOnly today, IReadOnlySet<int> readDays) =>
        readDays.Contains(today.DayNumber - signalDate.DayNumber);

    /// <summary>
    /// Prima e seconda offerta comparabile, di tutti i venditori e dei soli Card Trader Zero. Comparabili: non
    /// foil, in qualsiasi lingua e condizione (quando una carta sale si vendono bene anche le copie meno
    /// belle; il listino CM mescola comunque lingue e condizioni). Fuori le gradate, firmate e alterate.
    /// </summary>
    public static void ApplyCardTrader(SpikeWatchReading reading, IEnumerable<CardTraderMarketplaceProductDto> offers, int myUserId)
    {
        var same = offers.Where(o =>
                o.Quantity > 0 &&
                o.PriceCents > 0 && o.PriceCents <= 100_000 &&
                !o.Graded && !o.OnVacation &&
                (myUserId == 0 || o.User?.Id != myUserId) &&
                !o.Properties.IsFoil && !o.Properties.IsSigned && !o.Properties.IsAltered)
            .ToList();
        var all = same.Select(o => o.PriceCents / 100m).OrderBy(p => p).ToList();
        var zero = same.Where(o => o.User?.CanSellViaHub == true).Select(o => o.PriceCents / 100m).OrderBy(p => p).ToList();

        reading.CtReadAt = DateTime.UtcNow;
        reading.CtOffers = same.Count;
        reading.CtLowest = Nth(all, 0);
        reading.CtSecond = Nth(all, 1);
        reading.CtZeroLowest = Nth(zero, 0);
        reading.CtZeroSecond = Nth(zero, 1);
    }

    private static decimal? Nth(List<decimal> sorted, int index) => sorted.Count > index ? sorted[index] : null;

    private static void ApplyCardmarket(SpikeWatchReading reading, CardmarketPriceGuideEntry price)
    {
        reading.CmTrend = price.Trend;
        reading.CmLow = price.Low;
        reading.CmAvg1 = price.Avg1;
    }

    private static SpikeWatchReading ReadingFor(SpikeWatch watch, DateOnly date)
    {
        var reading = watch.Readings.FirstOrDefault(r => r.Date == date);
        if (reading == null)
        {
            reading = new SpikeWatchReading { Date = date };
            watch.Readings.Add(reading);
        }
        return reading;
    }

    /// <summary>
    /// Blueprint locale di ogni prodotto Cardmarket richiesto. Se più blueprint puntano allo stesso prodotto
    /// si tiene il più recente. Con <paramref name="minReleaseDate"/> solo le espansioni uscite da quel giorno
    /// (vedi <see cref="ReleaseDates"/>). Fuori le espansioni Art Series: cartoncini da collezione, non carte
    /// da gioco, che schizzano spesso e prendevano quasi metà dei posti del giorno. Fuori anche le varianti
    /// Prerelease e Collectors: quasi solo foil, senza offerte non foil su Card Trader (16 posti su 30 il 16/12).
    /// </summary>
    private async Task<Dictionary<int, int>> BlueprintsByCardmarketIdAsync(
        IReadOnlySet<int> cardmarketIds, DateTime? minReleaseDate, CancellationToken cancellationToken)
    {
        var rows = await _db.Blueprints.AsNoTracking()
            .Where(b => b.CardMarketIds != null && b.CardMarketIds != "" && b.CardMarketIds != "[]")
            .Where(b => !b.Expansion.Name.Contains(ArtSeries))
            .Where(b => !b.Expansion.Name.EndsWith(Prerelease)
                && !b.Expansion.Name.EndsWith(Collectors) && !b.Expansion.Name.EndsWith(Collector))
            .Select(b => new { b.Id, b.ExpansionId, b.CardMarketIds })
            .ToListAsync(cancellationToken);

        var released = minReleaseDate == null
            ? null
            : ReleaseDates(await _db.Expansions.AsNoTracking()
                .Select(e => new ValueTuple<int, string, DateTime?>(e.Id, e.Code, e.ReleaseDate))
                .ToListAsync(cancellationToken));

        var map = new Dictionary<int, int>();
        foreach (var row in rows.OrderBy(r => r.Id))
        {
            if (released != null
                && !(released.TryGetValue(row.ExpansionId, out var date) && date >= minReleaseDate))
                continue;

            foreach (var id in ParseIds(row.CardMarketIds!))
            {
                if (cardmarketIds.Contains(id)) map[id] = row.Id;
            }
        }
        return map;
    }

    /// <summary>
    /// Data di uscita di ogni espansione. Le espansioni Card Trader senza data che sono varianti di un set
    /// ("cmh2" Collectors, "pmh2" promo, "premh2" prerelease) prendono la data del set base, come in
    /// <see cref="CardScanService.SetCodeVariants"/>; le altre senza data (The List, Mystery Booster, vecchie
    /// edizioni alternative) restano senza e quindi fuori dal filtro.
    /// </summary>
    public static Dictionary<int, DateTime> ReleaseDates(IEnumerable<(int Id, string Code, DateTime? ReleaseDate)> expansions)
    {
        var list = expansions.ToList();
        var byCode = list.Where(e => e.ReleaseDate != null && !string.IsNullOrEmpty(e.Code))
            .GroupBy(e => e.Code.ToLowerInvariant())
            .ToDictionary(g => g.Key, g => g.Min(e => e.ReleaseDate!.Value));

        var result = new Dictionary<int, DateTime>();
        foreach (var (id, code, releaseDate) in list)
        {
            if (releaseDate != null) { result[id] = releaseDate.Value; continue; }

            var lower = (code ?? "").ToLowerInvariant();
            foreach (var prefix in new[] { "pre", "c", "p" })
            {
                if (lower.Length > prefix.Length && lower.StartsWith(prefix)
                    && byCode.TryGetValue(lower[prefix.Length..], out var baseDate))
                {
                    result[id] = baseDate;
                    break;
                }
            }
        }
        return result;
    }

    public static IEnumerable<int> ParseIds(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<List<int>>(json) ?? new List<int>();
        }
        catch (JsonException)
        {
            return Array.Empty<int>();
        }
    }
}

public record SpikeWatchSettings(
    bool Enabled, decimal Ratio, decimal MinAvg30, decimal MinTrend, int MaxNewPerDay, int WatchDays, IReadOnlySet<int> ReadDays,
    decimal MaxAvg30 = 100m, DateTime? MinReleaseDate = null)
{
    public static SpikeWatchSettings From(IConfiguration configuration)
    {
        var section = configuration.GetSection("SpikeWatch");
        var readDays = (section.GetValue<string>("ReadDays") ?? "0,1,2,3,5,7,10,14")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(d => int.TryParse(d, out var n) ? n : -1)
            .Where(n => n >= 0)
            .ToHashSet();

        return new SpikeWatchSettings(
            section.GetValue("Enabled", false),
            section.GetValue("Ratio", 2m),
            section.GetValue("MinAvg30", 1m),
            section.GetValue("MinTrend", 1m),
            section.GetValue("MaxNewPerDay", 30),
            section.GetValue("WatchDays", 14),
            readDays,
            section.GetValue("MaxAvg30", 100m),
            DateTime.TryParse(section.GetValue<string>("MinReleaseDate"), System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var minRelease) ? minRelease : null);
    }
}
