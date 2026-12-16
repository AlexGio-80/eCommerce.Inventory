using eCommerce.Inventory.Domain.Entities;
using eCommerce.Inventory.Infrastructure.Persistence;
using eCommerce.Inventory.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace eCommerce.Inventory.Infrastructure.BackgroundJobs;

/// <summary>
/// Import giornaliero del listino Cardmarket e del catalogo sigillati MTGJSON (attivabile via
/// <c>CardmarketImport:Enabled</c>).
///
/// Cardmarket rigenera il listino intorno all'01:00 italiana; l'import parte all'orario
/// <c>CardmarketImport:RunTime</c> (default 07:00). Gira anche all'avvio del servizio: dopo una
/// pubblicazione o un riavvio il giorno non va perso, e se il listino è già stato importato
/// l'import si ferma subito senza scaricare nulla.
///
/// Alcuni giorni Cardmarket pubblica il listino tardi (anche nel pomeriggio) o non lo pubblica. Se manca
/// il listino del giorno, l'import si ritenta ogni <c>CardmarketImport:RetryEveryMinutes</c> minuti (default
/// 120) fino alle <c>CardmarketImport:RetryUntil</c> (default 20:00). Un tentativo che non trova il listino
/// nuovo si ferma lì: il resto del giro (catalogo, classifica, avvisi, Card Trader) riparte solo quando il
/// listino arriva.
/// </summary>
public class CardmarketImportWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<CardmarketImportWorker> _logger;
    private readonly IConfiguration _configuration;

    public CardmarketImportWorker(
        IServiceScopeFactory scopeFactory,
        ILogger<CardmarketImportWorker> logger,
        IConfiguration configuration)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _configuration = configuration;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_configuration.GetValue("CardmarketImport:Enabled", false))
        {
            _logger.LogInformation(
                "CardmarketImportWorker disabilitato da configurazione (CardmarketImport:Enabled). Nessun import del listino.");
            return;
        }

        _logger.LogInformation("CardmarketImportWorker avviato.");

        try
        {
            // Lascia finire l'avvio (migration, altri worker) prima di scaricare decine di MB.
            await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
            await RunAsync(CardmarketImportTrigger.Startup, stoppingToken);

            while (!stoppingToken.IsCancellationRequested)
            {
                var guideMissing = await IsTodayGuideMissingAsync(stoppingToken);
                var (nextRun, isRetry) = NextRun(DateTime.Now, Setting("RunTime", "07:00", new TimeSpan(7, 0, 0)), guideMissing,
                    TimeSpan.FromMinutes(_configuration.GetValue("CardmarketImport:RetryEveryMinutes", 120)),
                    Setting("RetryUntil", "20:00", new TimeSpan(20, 0, 0)));

                if (isRetry)
                    _logger.LogInformation("Listino Cardmarket di oggi non ancora pubblicato: nuovo tentativo alle {NextRun}", nextRun);
                else
                    _logger.LogInformation("Prossimo import listino Cardmarket previsto per {NextRun}", nextRun);

                await Task.Delay(nextRun - DateTime.Now, stoppingToken);
                await RunAsync(isRetry ? CardmarketImportTrigger.Retry : CardmarketImportTrigger.Scheduled, stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
        }

        _logger.LogInformation("CardmarketImportWorker fermato.");
    }

    private async Task RunAsync(CardmarketImportTrigger trigger, CancellationToken stoppingToken)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var importer = scope.ServiceProvider.GetRequiredService<CardmarketPriceImportService>();
            var log = await importer.ImportAsync(trigger, cancellationToken: stoppingToken);

            // Un tentativo in giornata che non trova il listino nuovo non rifà il resto del giro, già fatto
            // stamattina sugli stessi dati.
            if (trigger == CardmarketImportTrigger.Retry && log.Outcome != CardmarketImportOutcome.Succeeded)
                return;

            // Osservatorio degli spike (feature 008): sul listino appena scaricato, in un contesto nuovo
            // perché quello dell'import tiene traccia di decine di migliaia di righe.
            if (log.Outcome == CardmarketImportOutcome.Succeeded && importer.LastPriceGuide is { } guide)
            {
                try
                {
                    using var spikeScope = _scopeFactory.CreateScope();
                    var spikes = spikeScope.ServiceProvider.GetRequiredService<SpikeWatchService>();
                    await spikes.RecordFromPriceGuideAsync(guide.Guide.PriceGuides, guide.Date, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Osservatorio spike: segnali dal listino falliti");
                }
            }
        }
        catch (CardmarketImportAlreadyRunningException)
        {
            _logger.LogWarning("Import listino Cardmarket saltato: ne è già in corso uno lanciato a mano");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // L'esito di un import fallito è già a registro; qui arriva solo ciò che è successo
            // prima di poterlo scrivere (es. database irraggiungibile). Il giorno dopo si riprova.
            _logger.LogError(ex, "Errore nel CardmarketImportWorker");
        }

        // Catalogo dei sigillati da MTGJSON, nello stesso giro ma indipendente: un errore qui non
        // tocca lo storico prezzi, e viceversa. Il contenuto dei prodotti cambia di rado, ma i
        // prodotti nuovi delle uscite in preordine compaiono nel giro di pochi giorni.
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var catalog = scope.ServiceProvider.GetRequiredService<SealedCatalogImportService>();
            await catalog.ImportAsync(stoppingToken);

            // Composizione delle buste delle uscite recenti e in arrivo: per quelle in preordine
            // compare su MTGJSON intorno all'uscita, e così arriva senza doverla chiedere a mano.
            var details = scope.ServiceProvider.GetRequiredService<MtgjsonSetDetailImportService>();
            await details.ImportRecentAsync(stoppingToken);

            // Le altre uscite a lotti, per la classifica delle opportunità (Fase 3): in pochi giorni
            // tutte le uscite con sigillati in vendita hanno i dati delle buste.
            await details.ImportPendingAsync(_configuration.GetValue("Purchasing:DetailImportBatchSize", 60), stoppingToken);

            var opportunities = scope.ServiceProvider.GetRequiredService<SealedOpportunityService>();
            await opportunities.ComputeAsync(stoppingToken);

            // Offerta più bassa su Card Trader dei prodotti del magazzino da tenere: pochi prodotti,
            // una chiamata ciascuno.
            var holdStock = scope.ServiceProvider.GetRequiredService<HoldStockService>();
            await holdStock.RefreshCardTraderPricesAsync(stoppingToken);

            // Avvisi sugli acquisti (Fase 4): sui dati appena aggiornati.
            var alerts = scope.ServiceProvider.GetRequiredService<AlertService>();
            await alerts.EvaluateAsync(stoppingToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Import del catalogo sigillati, dei dati delle buste MTGJSON o classifica delle opportunità falliti");
        }

        // Osservatorio spike: mercato Card Trader delle carte seguite, per ultimo perché è il passo più
        // lungo (una chiamata per carta) e non serve a nient'altro del giro. All'avvio recupera le letture
        // del giorno se il servizio era fermo alle 07:00.
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var spikes = scope.ServiceProvider.GetRequiredService<SpikeWatchService>();
            await spikes.ReadCardTraderAsync(stoppingToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Osservatorio spike: letture Card Trader fallite");
        }
    }

    /// <summary>
    /// Prossimo giro: l'orario fisso del giorno dopo, o un nuovo tentativo fra <paramref name="retryEvery"/>
    /// se il listino di oggi manca e il tentativo cade prima di <paramref name="retryUntil"/>.
    /// </summary>
    public static (DateTime NextRun, bool IsRetry) NextRun(
        DateTime now, TimeSpan runTime, bool todayGuideMissing, TimeSpan retryEvery, TimeSpan retryUntil)
    {
        var scheduled = now.Date.Add(runTime);
        if (scheduled <= now) scheduled = scheduled.AddDays(1);

        var retry = now.Add(retryEvery);
        if (todayGuideMissing && retryEvery > TimeSpan.Zero
            && now.TimeOfDay >= runTime && retry <= now.Date.Add(retryUntil) && retry < scheduled)
            return (retry, true);

        return (scheduled, false);
    }

    /// <summary>Il listino di oggi non è nello storico (il giorno è quello del listino, non dell'import).</summary>
    private async Task<bool> IsTodayGuideMissingAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var today = DateOnly.FromDateTime(DateTime.Now);
            return !await db.CardmarketPriceSnapshots.AnyAsync(s => s.Date == today, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Controllo del listino Cardmarket di oggi fallito: nessun nuovo tentativo");
            return false;
        }
    }

    private TimeSpan Setting(string key, string fallback, TimeSpan fallbackValue)
    {
        var configured = _configuration.GetValue<string>($"CardmarketImport:{key}") ?? fallback;
        if (TimeSpan.TryParse(configured, out var value)) return value;

        _logger.LogWarning("CardmarketImport:{Key} '{Configured}' non valido, uso {Fallback}", key, configured, fallback);
        return fallbackValue;
    }
}
