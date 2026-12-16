using eCommerce.Inventory.Domain.Entities;
using eCommerce.Inventory.Infrastructure.Persistence;
using eCommerce.Inventory.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace eCommerce.Inventory.Tests.Unit.Services;

/// <summary>Avvisi sugli acquisti (Fase 4): devono scattare una volta, quando la condizione diventa vera.</summary>
public class AlertServiceTests
{
    private readonly ApplicationDbContext _db = new(new DbContextOptionsBuilder<ApplicationDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .Options);

    private readonly Mock<IEmailSender> _email = new();
    private static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.Today);

    private AlertService CreateService() => new(_db, _email.Object, NullLogger<AlertService>.Instance);

    private async Task<SealedProduct> SeedBoxAsync(decimal trend, decimal? trendWeekAgo = null)
    {
        _db.MtgjsonSets.Add(new MtgjsonSet { Code = "TRK", Name = "Star Trek" });
        var box = new SealedProduct { Uuid = Guid.NewGuid(), SetCode = "TRK", Name = "Star Trek Play Booster Box", Category = "booster_box", CardmarketId = 897524 };
        _db.SealedProducts.Add(box);
        _db.CardmarketLatestPrices.Add(new CardmarketLatestPrice { IdProduct = 897524, Trend = trend, Low = trend - 5 });
        if (trendWeekAgo.HasValue)
            _db.CardmarketPriceSnapshots.Add(new CardmarketPriceSnapshot { IdProduct = 897524, Date = Today.AddDays(-7), Trend = trendWeekAgo });
        await _db.SaveChangesAsync();
        return box;
    }

    private async Task SetTrendAsync(decimal trend)
    {
        var price = await _db.CardmarketLatestPrices.SingleAsync();
        price.Trend = trend;
        await _db.SaveChangesAsync();
    }

    [Fact]
    public async Task PriceBelow_FiresOnce_WhileTheConditionStaysTrue_AndAgainAfterItWasFalseForTwoWeeks()
    {
        var box = await SeedBoxAsync(trend: 140.35m);
        var service = CreateService();
        await service.SaveRuleAsync(null, new AlertRuleInput("Play Box TRK sotto 130", AlertRuleType.PriceBelow, box.Id, null, null, 130m, false, true, false));

        (await service.EvaluateAsync()).NewNotifications.Should().Be(0, "140,35 € non è sotto 130");

        await SetTrendAsync(128m);
        (await service.EvaluateAsync()).NewNotifications.Should().Be(1);
        (await service.EvaluateAsync()).NewNotifications.Should().Be(0, "la condizione era già vera: niente avvisi ripetuti");

        await SetTrendAsync(135m);
        await service.EvaluateAsync();
        (await service.ListRulesAsync()).Single().MatchingCount.Should().Be(0, "il prodotto ricordato non soddisfa più la regola");
        await PretendOutOfConditionForAsync(AlertService.RenotifySilence);
        await service.EvaluateAsync();
        await SetTrendAsync(125m);
        (await service.EvaluateAsync()).NewNotifications.Should().Be(1, "è tornata vera dopo due settimane di condizione falsa");

        var notification = (await service.ListNotificationsAsync(10)).Items.First();
        notification.Title.Should().Be("Play Box TRK sotto 130: Star Trek Play Booster Box");
        notification.SetCode.Should().Be("TRK");
        notification.Message.Should().Contain("125,00");
    }

    /// <summary>Retrodata l'uscita dalla condizione, come se fossero passati quei giorni.</summary>
    private async Task PretendOutOfConditionForAsync(TimeSpan elapsed)
    {
        foreach (var match in await _db.AlertRuleMatches.Where(m => m.NotMatchingSince != null).ToListAsync())
            match.NotMatchingSince = DateTime.UtcNow - elapsed;
        await _db.SaveChangesAsync();
    }

    [Fact]
    public async Task ProductOscillatingAroundTheThreshold_IsNotNotifiedAgainWithinTwoWeeks()
    {
        var box = await SeedBoxAsync(trend: 128m);
        var service = CreateService();
        await service.SaveRuleAsync(null, new AlertRuleInput("Play Box TRK sotto 130", AlertRuleType.PriceBelow, box.Id, null, null, 130m, false, true, false));
        (await service.EvaluateAsync()).NewNotifications.Should().Be(1);

        await SetTrendAsync(131m);
        await service.EvaluateAsync();
        await PretendOutOfConditionForAsync(TimeSpan.FromDays(9));
        await SetTrendAsync(129m);

        (await service.EvaluateAsync()).NewNotifications.Should().Be(0, "fuori dalla condizione da 9 giorni: rientro silenzioso");
        (await service.ListRulesAsync()).Single().MatchingCount.Should().Be(1);

        // Il rientro azzera il periodo: un'altra uscita ricomincia a contare da capo.
        await SetTrendAsync(131m);
        await service.EvaluateAsync();
        await SetTrendAsync(129m);
        (await service.EvaluateAsync()).NewNotifications.Should().Be(0);
    }

    [Fact]
    public async Task ProductAlreadyBoughtAndStillSealed_IsNotifiedWithTheCopiesOwned()
    {
        var box = await SeedBoxAsync(trend: 100m);
        _db.ProductPurchases.AddRange(
            new ProductPurchase { SealedProductId = box.Id, Quantity = 2, UnitPrice = 140m },
            new ProductPurchase { SealedProductId = box.Id, Quantity = 4, UnitPrice = 140m },
            new ProductPurchase { SealedProductId = box.Id, Quantity = 3, UnitPrice = 140m, OpenedAt = Today.AddDays(-5) });
        await _db.SaveChangesAsync();
        var service = CreateService();
        await service.SaveRuleAsync(null, new AlertRuleInput("Sotto 130", AlertRuleType.PriceBelow, box.Id, null, null, 130m, false, true, false));

        await service.EvaluateAsync();

        (await service.ListNotificationsAsync(10)).Items.Single().Message.Should().EndWith("— ne hai già 6 chiusi", "le 3 copie aperte non contano");
    }

    [Fact]
    public async Task PriceDrop_ComparesWithTheTrendOfSevenDaysAgo()
    {
        var box = await SeedBoxAsync(trend: 126m, trendWeekAgo: 140m);
        var service = CreateService();
        await service.SaveRuleAsync(null, new AlertRuleInput("Calo Play Box", AlertRuleType.PriceDrop, box.Id, null, null, 10m, false, true, false));

        var result = await service.EvaluateAsync();

        result.NewNotifications.Should().Be(1, "da 140 a 126 € è un calo del 10%");
        (await service.ListNotificationsAsync(10)).Items.Single().Message.Should().Contain("10,0%");
    }

    [Fact]
    public async Task OpeningOpportunity_FiltersByReleaseAndCategory()
    {
        var box = await SeedBoxAsync(trend: 140m);
        var deck = new SealedProduct { Uuid = Guid.NewGuid(), SetCode = "TRC", Name = "Commander Deck", Category = "deck" };
        _db.SealedProducts.Add(deck);
        _db.SealedOpportunities.AddRange(
            new SealedOpportunity { Date = Today, SealedProductId = box.Id, MainSetCode = "TRK", Decision = "Apri", OpeningRoiPercent = 25m, OpenValueCm = 175m, CmTrend = 140m },
            new SealedOpportunity { Date = Today, SealedProductId = deck.Id, MainSetCode = "TRK", Decision = "Apri", OpeningRoiPercent = 60m, OpenValueCm = 80m, CmTrend = 50m });
        await _db.SaveChangesAsync();
        var service = CreateService();
        await service.SaveRuleAsync(null, new AlertRuleInput("Box TRK da aprire", AlertRuleType.OpeningOpportunity, null, "trk", "booster_box", 20m, false, true, false));

        (await service.EvaluateAsync()).NewNotifications.Should().Be(1, "il mazzo è escluso dal filtro sulla categoria");
    }

    [Fact]
    public async Task OpeningOpportunity_IgnoresReturnsTooHighToBeReal()
    {
        var box = await SeedBoxAsync(trend: 140m);
        var welcome = new SealedProduct { Uuid = Guid.NewGuid(), SetCode = "TRK", Name = "Welcome Booster", Category = "booster_pack" };
        _db.SealedProducts.Add(welcome);
        _db.SealedOpportunities.AddRange(
            new SealedOpportunity { Date = Today, SealedProductId = box.Id, MainSetCode = "TRK", Decision = "Apri", OpeningRoiPercent = 300m, OpenValueCm = 560m, CmTrend = 140m },
            new SealedOpportunity { Date = Today, SealedProductId = welcome.Id, MainSetCode = "TRK", Decision = "Apri", OpeningRoiPercent = 4450m, OpenValueCm = 0.91m, CmTrend = 0.02m });
        await _db.SaveChangesAsync();
        var service = CreateService();
        await service.SaveRuleAsync(null, new AlertRuleInput("Box", AlertRuleType.OpeningOpportunity, box.Id, null, null, 85m, false, true, false));
        await service.SaveRuleAsync(null, new AlertRuleInput("Welcome", AlertRuleType.OpeningOpportunity, welcome.Id, null, null, 85m, false, true, false));

        (await service.EvaluateAsync()).NewNotifications.Should().Be(1, "oltre il 300% la resa è quasi sempre un trend di riempimento");
        (await service.ListNotificationsAsync(10)).Items.Single().Message.Should().Contain("+300,0%");
    }

    [Fact]
    public async Task HoldCandidate_FiresOnCandidatesAboveTheScore_OnlyWhenTheyBecomeCandidates()
    {
        var box = await SeedBoxAsync(trend: 140m);
        var deck = new SealedProduct { Uuid = Guid.NewGuid(), SetCode = "TRK", Name = "Commander Deck", Category = "deck" };
        var bundle = new SealedProduct { Uuid = Guid.NewGuid(), SetCode = "TRK", Name = "Bundle", Category = "bundle" };
        _db.SealedProducts.AddRange(deck, bundle);
        _db.SealedOpportunities.AddRange(
            new SealedOpportunity { Date = Today, SealedProductId = box.Id, MainSetCode = "TRK", Decision = "Apri", CmTrend = 140m,
                OpeningRoiPercent = -3m, HoldScore = 85m, FloorPercent = 97m, ReleaseAgeMonths = 24, IsHoldCandidate = true },
            // Punteggio sotto la soglia della regola.
            new SealedOpportunity { Date = Today, SealedProductId = deck.Id, MainSetCode = "TRK", Decision = "Apri", CmTrend = 50m,
                OpeningRoiPercent = -8m, HoldScore = 65m, FloorPercent = 90m, ReleaseAgeMonths = 24, IsHoldCandidate = true },
            // Punteggio alto ma non candidato (es. uscita troppo recente).
            new SealedOpportunity { Date = Today, SealedProductId = bundle.Id, MainSetCode = "TRK", Decision = "Tieni sigillato", CmTrend = 40m,
                OpeningRoiPercent = -10m, HoldScore = 80m, FloorPercent = 88m, ReleaseAgeMonths = 3, IsHoldCandidate = false });
        await _db.SaveChangesAsync();
        var service = CreateService();
        await service.SaveRuleAsync(null, new AlertRuleInput("Da tenere", AlertRuleType.HoldCandidate, null, null, null, 70m, false, true, false));

        (await service.EvaluateAsync()).NewNotifications.Should().Be(1);
        (await service.ListNotificationsAsync(10)).Items.Single().Message.Should().Contain("punteggio 85,0").And.Contain("97%");

        (await service.EvaluateAsync()).NewNotifications.Should().Be(0, "resta candidato: l'avviso non si ripete");
    }

    [Fact]
    public void FitMessage_KeepsWholeLines_AndCountsTheProductsLeftOut()
    {
        var lines = Enumerable.Range(1, 15).Select(i => $"• Prodotto {i}: " + new string('x', 140)).ToList();

        var message = AlertService.FitMessage(lines, total: 25);

        message.Length.Should().BeLessThanOrEqualTo(2000);
        var parts = message.Split('\n');
        parts[..^1].Should().Equal(lines.Take(parts.Length - 1), "solo righe intere, nell'ordine");
        parts[^1].Should().Be($"… e altri {25 - (parts.Length - 1)} prodotti (scheda Opportunità o Avvisi della pagina Acquisti)");
    }

    [Fact]
    public void FitMessage_ShortList_HasNoTrailer() =>
        AlertService.FitMessage(new List<string> { "• A: uno", "• B: due" }, total: 2).Should().Be("• A: uno\n• B: due");

    [Fact]
    public async Task HoldCandidate_ScoreAbove100_IsRejected()
    {
        var act = () => CreateService().SaveRuleAsync(null, new AlertRuleInput("Da tenere", AlertRuleType.HoldCandidate, null, null, null, 150m, false, true, false));

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task Email_IsOneDigestPerRun_AndAFailureIsRecordedOnTheNotifications()
    {
        var box = await SeedBoxAsync(trend: 100m, trendWeekAgo: 200m);
        _email.SetupGet(e => e.IsConfigured).Returns(true);
        _email.Setup(e => e.SendAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("SMTP non raggiungibile"));
        var service = CreateService();
        await service.SaveRuleAsync(null, new AlertRuleInput("Sotto 130", AlertRuleType.PriceBelow, box.Id, null, null, 130m, false, true, true));
        await service.SaveRuleAsync(null, new AlertRuleInput("Calo", AlertRuleType.PriceDrop, box.Id, null, null, 20m, false, true, true));

        var result = await service.EvaluateAsync();

        result.NewNotifications.Should().Be(2);
        result.Email.Should().Be("fallita");
        _email.Verify(e => e.SendAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        (await service.ListNotificationsAsync(10)).Items.Should().OnlyContain(n => n.EmailError!.Contains("SMTP non raggiungibile"));
    }

    private async Task<SealedProduct> AddBoxAsync(string set, DateOnly? release, string subtype, int cmId, decimal trend, params (int DaysAgo, decimal Trend)[] history)
    {
        if (!await _db.MtgjsonSets.AnyAsync(s => s.Code == set))
            _db.MtgjsonSets.Add(new MtgjsonSet { Code = set, Name = set, ReleaseDate = release });
        var box = new SealedProduct { Uuid = Guid.NewGuid(), SetCode = set, Name = $"{set} {subtype} box", Category = "booster_box", Subtype = subtype, CardmarketId = cmId };
        _db.SealedProducts.Add(box);
        _db.CardmarketLatestPrices.Add(new CardmarketLatestPrice { IdProduct = cmId, Trend = trend });
        foreach (var (daysAgo, value) in history)
            _db.CardmarketPriceSnapshots.Add(new CardmarketPriceSnapshot { IdProduct = cmId, Date = Today.AddDays(-daysAgo), Trend = value });
        await _db.SaveChangesAsync();
        return box;
    }

    [Fact]
    public async Task GenericRule_CoversEveryProductInScope_WithOneNotificationForAllOfThem()
    {
        await AddBoxAsync("AAA", new DateOnly(2026, 1, 1), "collector", 1, 300m, (7, 400m));
        await AddBoxAsync("BBB", new DateOnly(2025, 6, 1), "collector", 2, 450m, (7, 500m));
        await AddBoxAsync("CCC", new DateOnly(2026, 2, 1), "play", 3, 100m, (7, 150m));
        _db.SealedProducts.Add(new SealedProduct { Uuid = Guid.NewGuid(), SetCode = "AAA", Name = "AAA collector case", Category = "booster_case", Subtype = "collector", CardmarketId = 4 });
        _db.CardmarketLatestPrices.Add(new CardmarketLatestPrice { IdProduct = 4, Trend = 10m });
        _db.CardmarketPriceSnapshots.Add(new CardmarketPriceSnapshot { IdProduct = 4, Date = Today.AddDays(-7), Trend = 100m });
        await _db.SaveChangesAsync();
        var service = CreateService();
        await service.SaveRuleAsync(null, new AlertRuleInput("Collector in calo", AlertRuleType.PriceDrop, null, null, "booster_box", 10m, false, true, false, Subtype: "collector"));

        var result = await service.EvaluateAsync();

        result.NewNotifications.Should().Be(1, "un avviso per regola, con l'elenco dei prodotti");
        var notification = (await service.ListNotificationsAsync(10)).Items.Single();
        notification.Title.Should().Be("Collector in calo: 2 prodotti", "AAA −25% e BBB −10%; il play box e il case sono fuori ambito");
        notification.Message.Should().StartWith("• AAA collector box", "il calo più forte per primo");
        notification.SetCode.Should().BeNull("due uscite diverse");
        (await service.ListRulesAsync()).Single().MatchingCount.Should().Be(2);
    }

    [Fact]
    public async Task RecentReleaseFilter_KeepsOnlyRecentAndUpcomingReleases()
    {
        await AddBoxAsync("OLD", Today.AddDays(-400), "play", 1, 100m, (7, 200m));
        await AddBoxAsync("NEW", Today.AddDays(-30), "play", 2, 100m, (7, 200m));
        await AddBoxAsync("PRE", Today.AddDays(30), "play", 3, 100m, (7, 200m));
        var service = CreateService();
        await service.SaveRuleAsync(null, new AlertRuleInput("Recenti in calo", AlertRuleType.PriceDrop, null, null, "booster_box", 10m, false, true, false, RecentReleaseDays: 180));

        await service.EvaluateAsync();

        (await service.ListRulesAsync()).Single().MatchingCount.Should().Be(2, "uscita di un mese fa e preordine; quella di 400 giorni fa no");
    }

    [Fact]
    public async Task PriceAtLow_FiresOnlyWhenTheHistoryCoversTheWholeWindow()
    {
        // Prodotto con storico di 35 giorni: oggi 90 €, minimo precedente 95 €
        await AddBoxAsync("LOW", Today.AddDays(-60), "play", 1, 90m, (35, 120m), (20, 95m), (1, 100m));
        // Prodotto comparso da 3 giorni: il suo "minimo" non vuol dire niente
        await AddBoxAsync("NEW", Today.AddDays(-3), "play", 2, 50m, (3, 80m));
        var service = CreateService();
        await service.SaveRuleAsync(null, new AlertRuleInput("Al minimo di 30 giorni", AlertRuleType.PriceAtLow, null, null, "booster_box", 30m, false, true, false));

        await service.EvaluateAsync();

        var notification = (await service.ListNotificationsAsync(10)).Items.Single();
        notification.Title.Should().Be("Al minimo di 30 giorni: LOW play box");
        notification.Message.Should().Contain("95,00");
    }

    [Fact]
    public async Task PriceAtLow_IgnoresANewLowOfAFewCents()
    {
        // 280,04 € contro il minimo precedente di 280,21 €: −0,06%, non è un minimo vero.
        await AddBoxAsync("RFC", Today.AddDays(-60), "collector", 1, 280.04m, (35, 300m), (4, 280.21m));
        // 277,40 € contro 280,21 €: −1,0%, basta.
        await AddBoxAsync("TRK", Today.AddDays(-60), "collector", 2, 277.40m, (35, 300m), (4, 280.21m));
        var service = CreateService();
        await service.SaveRuleAsync(null, new AlertRuleInput("Al minimo di 30 giorni", AlertRuleType.PriceAtLow, null, null, "booster_box", 30m, false, true, false));

        await service.EvaluateAsync();

        (await service.ListNotificationsAsync(10)).Items.Single().Title.Should().Be("Al minimo di 30 giorni: TRK collector box");
    }

    [Fact]
    public async Task PriceAtLow_IsRejectedWithTooShortAWindow()
    {
        var save = () => CreateService().SaveRuleAsync(null, new AlertRuleInput("Minimo di 3 giorni", AlertRuleType.PriceAtLow, null, null, null, 3m, false, true, false));

        await save.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task MarkRead_WithoutId_MarksEverything()
    {
        var box = await SeedBoxAsync(trend: 100m);
        var service = CreateService();
        await service.SaveRuleAsync(null, new AlertRuleInput("Sotto 130", AlertRuleType.PriceBelow, box.Id, null, null, 130m, false, true, false));
        await service.EvaluateAsync();

        (await service.ListNotificationsAsync(10)).Unread.Should().Be(1);
        await service.MarkReadAsync(null);

        (await service.ListNotificationsAsync(10)).Unread.Should().Be(0);
    }

    [Fact]
    public async Task Email_ListsEachProductWithItsCardTraderAndCardmarketLinks()
    {
        var box = await SeedBoxAsync(trend: 100m);
        box.CardTraderBlueprintId = 4321;
        _db.CardmarketProducts.Add(new CardmarketProduct { IdProduct = 897524, Name = "Star Trek Play Booster Box" });
        await _db.SaveChangesAsync();
        string? body = null;
        _email.SetupGet(e => e.IsConfigured).Returns(true);
        _email.Setup(e => e.SendAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((_, html, _) => body = html)
            .Returns(Task.CompletedTask);
        var service = CreateService();
        await service.SaveRuleAsync(null, new AlertRuleInput("Sotto 130", AlertRuleType.PriceBelow, box.Id, null, null, 130m, false, true, true));

        (await service.EvaluateAsync()).Email.Should().Be("inviata");

        body.Should().Contain("href=\"https://www.cardtrader.com/cards/4321\"");
        body.Should().Contain("href=\"https://www.cardmarket.com/en/Magic/Products/Search?searchString=Star%20Trek%20Play%20Booster%20Box\"");
    }

    [Fact]
    public void DigestBody_TextOnlyNotification_KeepsItsMessage_AndProductsBeyondTheListAreCounted()
    {
        var text = new DigestEntry(new AlertNotification { Title = "Drop Secret Lair", Message = "riga 1\nriga 2" }, null, 0);
        var list = new DigestEntry(new AlertNotification { Title = "Box da aprire: 17 prodotti", Message = "" },
            new List<DigestLine> { new("Box A: rende il +20%", null, null) }, 17);

        var body = AlertService.BuildDigestBody(new[] { text, list });

        body.Should().Contain("riga 1<br>riga 2");
        body.Should().Contain("• Box A: rende il +20%");
        body.Should().NotContain("<a ", "senza blueprint e senza nome Cardmarket non ci sono link");
        body.Should().Contain("… e altri 16 prodotti");
    }
}
