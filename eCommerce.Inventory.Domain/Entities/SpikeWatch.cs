namespace eCommerce.Inventory.Domain.Entities;

/// <summary>
/// Carta singola schizzata su Cardmarket e seguita per qualche giorno su Card Trader (feature 008, Fase 0).
///
/// Serve a misurare se, dopo uno spike su Cardmarket, il prezzo su Card Trader resta indietro abbastanza
/// da comprare su CM e rivendere su CT. Solo raccolta dati: nessun acquisto, avviso o modifica alle inserzioni.
/// </summary>
public class SpikeWatch
{
    public int Id { get; set; }

    /// <summary>Prodotto del listino Cardmarket.</summary>
    public int IdProduct { get; set; }

    /// <summary>Blueprint locale abbinato tramite <see cref="Blueprint.CardMarketIds"/>.</summary>
    public int BlueprintId { get; set; }
    public Blueprint? Blueprint { get; set; }

    /// <summary>Giorno del listino che ha fatto scattare il segnale.</summary>
    public DateOnly SignalDate { get; set; }

    /// <summary>Ultimo giorno in cui la carta si legge (<see cref="SignalDate"/> + 14).</summary>
    public DateOnly EndsOn { get; set; }

    // Valori Cardmarket del giorno del segnale (non foil).
    public decimal? Avg1 { get; set; }
    public decimal? Avg7 { get; set; }
    public decimal? Avg30 { get; set; }
    public decimal? Trend { get; set; }
    public decimal? Low { get; set; }

    public List<SpikeWatchReading> Readings { get; set; } = new();
}

/// <summary>
/// Una lettura al giorno di una carta seguita. La parte Cardmarket arriva col listino di ogni giorno,
/// quella Card Trader solo nei giorni di lettura (<c>SpikeWatch:ReadDays</c>), per stare nel limite di
/// 20 richieste al minuto.
///
/// Offerte Card Trader comparabili: non foil, Near Mint, inglese, né firmate né alterate né gradate, escluse
/// le proprie. Prezzi in scala vetrina (quello che paga chi compra).
/// </summary>
public class SpikeWatchReading
{
    public int Id { get; set; }

    public int SpikeWatchId { get; set; }
    public SpikeWatch? SpikeWatch { get; set; }

    public DateOnly Date { get; set; }

    public decimal? CmTrend { get; set; }
    public decimal? CmLow { get; set; }
    public decimal? CmAvg1 { get; set; }

    /// <summary>Quando è stato letto il mercato Card Trader; null se quel giorno non si è letto.</summary>
    public DateTime? CtReadAt { get; set; }

    public decimal? CtLowest { get; set; }
    public decimal? CtSecond { get; set; }
    public decimal? CtZeroLowest { get; set; }
    public decimal? CtZeroSecond { get; set; }
    public int? CtOffers { get; set; }
}
