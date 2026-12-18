using eCommerce.Inventory.Application.DTOs;
using eCommerce.Inventory.Application.Interfaces;
using eCommerce.Inventory.Domain.Entities;
using eCommerce.Inventory.Infrastructure.ExternalServices.Cardmarket;
using eCommerce.Inventory.Infrastructure.Persistence;
using eCommerce.Inventory.Infrastructure.Services;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace eCommerce.Inventory.Tests.Unit.Services;

/// <summary>
/// Osservatorio degli spike (feature 008, Fase 0): quali carte si seguono e cosa si registra.
/// </summary>
public class SpikeWatchServiceTests
{
    private static readonly DateOnly Day = new(2026, 12, 10);

    private static SpikeWatchSettings Settings(int maxNewPerDay = 30) =>
        new(true, 2m, 1m, 1m, maxNewPerDay, 14, new HashSet<int> { 0, 1, 2, 3, 5, 7, 10, 14 });

    private static CardmarketPriceGuideEntry Entry(int id, decimal? avg30, decimal? avg1, decimal? trend = 5m, int category = 1) => new()
    {
        IdProduct = id,
        IdCategory = category,
        Avg30 = avg30,
        Avg1 = avg1,
        Avg7 = avg30,
        Trend = trend,
        Low = 1m
    };

    [Fact]
    public void SelectSignals_takes_singles_whose_last_day_doubles_the_month_most_valuable_first()
    {
        var guide = new[]
        {
            Entry(1, 2m, 4m),                  // esattamente il doppio: dentro
            Entry(2, 2m, 3.99m),               // sotto il doppio
            Entry(3, 0.5m, 5m),                // Avg30 sotto 1 €
            Entry(4, 2m, 6m, trend: 0.8m),     // trend sotto 1 €
            Entry(5, 20m, 50m, category: 7),   // display, non singola
            Entry(6, 10m, 25m),                // dentro, più cara
            Entry(7, null, 5m),                // senza media a 30 giorni
            Entry(8, 150m, 400m)               // sopra il tetto di prezzo (Power, dual di Alpha)
        };

        SpikeWatchService.SelectSignals(guide, Settings()).Select(e => e.IdProduct)
            .Should().Equal(6, 1);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(4, false)]
    [InlineData(14, true)]
    [InlineData(15, false)]
    public void IsReadDay_follows_the_configured_days(int offset, bool expected)
    {
        SpikeWatchService.IsReadDay(Day, Day.AddDays(offset), Settings().ReadDays).Should().Be(expected);
    }

    [Fact]
    public void ApplyCardTrader_records_first_and_second_non_foil_offer_of_any_condition_overall_and_ct_zero()
    {
        static CardTraderMarketplaceProductDto Offer(int cents, bool ctZero = false, string condition = "Near Mint",
            bool foil = false, int seller = 2) => new()
        {
            PriceCents = cents,
            Quantity = 1,
            Properties = new CardTraderMarketplacePropertiesDto { Condition = condition, Language = "en", IsFoil = foil },
            User = new CardTraderMarketplaceUserDto { Id = seller, CanSellViaHub = ctZero }
        };

        var offers = new[]
        {
            Offer(500), Offer(450, ctZero: true), Offer(700, ctZero: true), Offer(300, condition: "Played"),
            Offer(200, foil: true), Offer(100, seller: 99)
        };

        var reading = new SpikeWatchReading();
        SpikeWatchService.ApplyCardTrader(reading, offers, myUserId: 99);

        reading.CtOffers.Should().Be(4); // anche la Played; fuori la foil e la mia
        reading.CtLowest.Should().Be(3.00m);
        reading.CtSecond.Should().Be(4.50m);
        reading.CtZeroLowest.Should().Be(4.50m);
        reading.CtZeroSecond.Should().Be(7.00m);
        reading.CtReadAt.Should().NotBeNull();
    }

    [Theory]
    [InlineData("[363550]", new[] { 363550 })]
    [InlineData("[1,2]", new[] { 1, 2 })]
    [InlineData("non json", new int[0])]
    public void ParseIds_reads_the_cardmarket_ids_of_a_blueprint(string json, int[] expected)
    {
        SpikeWatchService.ParseIds(json).Should().Equal(expected);
    }

    [Fact]
    public async Task RecordFromPriceGuide_follows_new_signals_with_a_blueprint_up_to_the_daily_cap_and_is_repeatable()
    {
        await using var db = NewDb();
        AddBlueprint(db, 1, "[101]");
        AddBlueprint(db, 2, "[102]");
        AddBlueprint(db, 3, "[103]");
        await db.SaveChangesAsync();

        var guide = new[] { Entry(101, 5m, 12m), Entry(102, 3m, 8m), Entry(103, 2m, 5m), Entry(104, 9m, 30m) };
        var service = Service(db, maxNewPerDay: 2);

        await service.RecordFromPriceGuideAsync(guide, Day);
        await service.RecordFromPriceGuideAsync(guide, Day);

        var watches = await db.SpikeWatches.Include(w => w.Readings).OrderBy(w => w.IdProduct).ToListAsync();
        watches.Select(w => w.IdProduct).Should().Equal(101, 102); // 104 senza blueprint, 103 oltre il tetto
        watches[0].BlueprintId.Should().Be(1);
        watches[0].EndsOn.Should().Be(Day.AddDays(14));
        watches[0].Avg1.Should().Be(12m);
        watches.Should().OnlyContain(w => w.Readings.Count == 1 && w.Readings[0].Date == Day);
    }

    [Fact]
    public async Task RecordFromPriceGuide_adds_the_daily_cardmarket_price_of_followed_cards_without_restarting_them()
    {
        await using var db = NewDb();
        AddBlueprint(db, 1, "[101]");
        await db.SaveChangesAsync();
        var service = Service(db);

        await service.RecordFromPriceGuideAsync(new[] { Entry(101, 5m, 12m, trend: 9m) }, Day);
        await service.RecordFromPriceGuideAsync(new[] { Entry(101, 5.5m, 13m, trend: 11m) }, Day.AddDays(1));

        var watch = await db.SpikeWatches.Include(w => w.Readings).SingleAsync();
        watch.SignalDate.Should().Be(Day);
        watch.Readings.OrderBy(r => r.Date).Select(r => r.CmTrend).Should().Equal(9m, 11m);
    }

    [Fact]
    public void ReleaseDates_gives_card_trader_variant_sets_the_date_of_the_base_set()
    {
        var mh2 = new DateTime(2021, 6, 18);
        var dates = SpikeWatchService.ReleaseDates(new (int, string, DateTime?)[]
        {
            (1, "mh2", mh2), (2, "cmh2", null), (3, "pmh2", null), (4, "premh2", null), (5, "plist", null)
        });

        dates.Should().BeEquivalentTo(new Dictionary<int, DateTime> { [1] = mh2, [2] = mh2, [3] = mh2, [4] = mh2 });
    }

    [Fact]
    public async Task RecordFromPriceGuide_with_a_minimum_release_date_skips_cards_of_older_sets()
    {
        await using var db = NewDb();
        var game = new Game { Id = 1, CardTraderId = 1, Name = "Magic", Code = "mtg" };
        var alpha = new Expansion { Id = 1, Name = "Alpha", Code = "lea", Game = game, ReleaseDate = new DateTime(1993, 8, 5) };
        var mh2 = new Expansion { Id = 2, Name = "MH2", Code = "mh2", Game = game, ReleaseDate = new DateTime(2021, 6, 18) };
        var undated = new Expansion { Id = 3, Name = "The List", Code = "plist", Game = game };
        foreach (var (id, set) in new[] { (1, alpha), (2, mh2), (3, undated) })
            db.Blueprints.Add(new Blueprint
            {
                Id = id, CardTraderId = 1000 + id, Name = $"Card {id}", Version = "", Expansion = set, Game = game,
                CardMarketIds = $"[{100 + id}]"
            });
        await db.SaveChangesAsync();

        var guide = new[] { Entry(101, 50m, 120m), Entry(102, 5m, 12m), Entry(103, 9m, 30m) };
        await Service(db, minReleaseDate: "2003-07-28").RecordFromPriceGuideAsync(guide, Day);

        (await db.SpikeWatches.Select(w => w.IdProduct).ToListAsync()).Should().Equal(102);
    }

    [Fact]
    public async Task RecordFromPriceGuide_skips_art_series_cards()
    {
        await using var db = NewDb();
        var game = new Game { Id = 1, CardTraderId = 1, Name = "Magic", Code = "mtg" };
        var art = new Expansion { Id = 1, Name = "Avatar: The Last Airbender Art Series", Code = "atla", Game = game };
        var set = new Expansion { Id = 2, Name = "Avatar: The Last Airbender", Code = "tla", Game = game };
        db.Blueprints.Add(new Blueprint { Id = 1, CardTraderId = 1001, Name = "Art Series: Appa", Version = "", Expansion = art, Game = game, CardMarketIds = "[101]" });
        db.Blueprints.Add(new Blueprint { Id = 2, CardTraderId = 1002, Name = "Appa", Version = "", Expansion = set, Game = game, CardMarketIds = "[102]" });
        await db.SaveChangesAsync();

        await Service(db).RecordFromPriceGuideAsync(new[] { Entry(101, 20m, 60m), Entry(102, 5m, 12m) }, Day);

        (await db.SpikeWatches.Select(w => w.IdProduct).ToListAsync()).Should().Equal(102);
    }

    [Fact]
    public async Task RecordFromPriceGuide_skips_prerelease_and_collectors_variants()
    {
        await using var db = NewDb();
        var game = new Game { Id = 1, CardTraderId = 1, Name = "Magic", Code = "mtg" };
        var prerelease = new Expansion { Id = 1, Name = "Kaldheim Prerelease", Code = "prekhm", Game = game };
        var collectors = new Expansion { Id = 2, Name = "Ikoria: Lair of Behemoths Collectors", Code = "ciko", Game = game };
        var collector = new Expansion { Id = 3, Name = "Commander: The Brothers' War Collector", Code = "cbrc", Game = game };
        var set = new Expansion { Id = 4, Name = "Kaldheim", Code = "khm", Game = game };
        db.Blueprints.Add(new Blueprint { Id = 1, CardTraderId = 1001, Name = "A", Version = "", Expansion = prerelease, Game = game, CardMarketIds = "[101]" });
        db.Blueprints.Add(new Blueprint { Id = 2, CardTraderId = 1002, Name = "B", Version = "", Expansion = collectors, Game = game, CardMarketIds = "[102]" });
        db.Blueprints.Add(new Blueprint { Id = 3, CardTraderId = 1003, Name = "C", Version = "", Expansion = collector, Game = game, CardMarketIds = "[103]" });
        db.Blueprints.Add(new Blueprint { Id = 4, CardTraderId = 1004, Name = "D", Version = "", Expansion = set, Game = game, CardMarketIds = "[104]" });
        await db.SaveChangesAsync();

        await Service(db).RecordFromPriceGuideAsync(
            new[] { Entry(101, 20m, 60m), Entry(102, 20m, 60m), Entry(103, 20m, 60m), Entry(104, 5m, 12m) }, Day);

        (await db.SpikeWatches.Select(w => w.IdProduct).ToListAsync()).Should().Equal(104);
    }

    private static ApplicationDbContext NewDb() =>
        new(new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static void AddBlueprint(ApplicationDbContext db, int id, string cardMarketIds)
    {
        var game = db.Games.Local.FirstOrDefault() ?? new Game { Id = 1, CardTraderId = 1, Name = "Magic", Code = "mtg" };
        var set = db.Expansions.Local.FirstOrDefault() ?? new Expansion { Id = 1, Name = "Set", Code = "set", Game = game };
        db.Blueprints.Add(new Blueprint
        {
            Id = id, CardTraderId = 1000 + id, Name = $"Card {id}", Version = "", Expansion = set, Game = game,
            CardMarketIds = cardMarketIds
        });
    }

    private static SpikeWatchService Service(ApplicationDbContext db, int maxNewPerDay = 30, string? minReleaseDate = null)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SpikeWatch:Enabled"] = "true",
            ["SpikeWatch:MaxNewPerDay"] = maxNewPerDay.ToString(),
            ["SpikeWatch:MinReleaseDate"] = minReleaseDate
        }).Build();
        return new SpikeWatchService(db, Mock.Of<ICardTraderApiService>(), configuration, NullLogger<SpikeWatchService>.Instance);
    }
}
