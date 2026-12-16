using eCommerce.Inventory.Infrastructure.BackgroundJobs;
using FluentAssertions;

namespace eCommerce.Inventory.Tests.Unit.Services;

/// <summary>
/// Orario del prossimo import del listino Cardmarket, con i tentativi in giornata quando il listino
/// di oggi non è ancora uscito.
/// </summary>
public class CardmarketImportWorkerScheduleTests
{
    private static readonly TimeSpan RunTime = new(7, 0, 0);
    private static readonly TimeSpan Every = TimeSpan.FromHours(2);
    private static readonly TimeSpan Until = new(20, 0, 0);

    private static (DateTime, bool) Next(string now, bool missing) =>
        CardmarketImportWorker.NextRun(DateTime.Parse(now), RunTime, missing, Every, Until);

    [Fact]
    public void Guide_present_waits_for_tomorrow_morning()
    {
        Next("2026-12-10 07:01", missing: false).Should().Be((new DateTime(2026, 12, 11, 7, 0, 0), false));
    }

    [Fact]
    public void Guide_missing_retries_after_the_interval()
    {
        Next("2026-12-10 07:01", missing: true).Should().Be((new DateTime(2026, 12, 10, 9, 1, 0), true));
    }

    [Fact]
    public void Guide_missing_stops_retrying_after_the_last_hour()
    {
        Next("2026-12-10 18:30", missing: true).Should().Be((new DateTime(2026, 12, 11, 7, 0, 0), false));
    }

    [Fact]
    public void Before_the_morning_run_waits_for_it_even_without_todays_guide()
    {
        Next("2026-12-10 03:00", missing: true).Should().Be((new DateTime(2026, 12, 10, 7, 0, 0), false));
    }
}
