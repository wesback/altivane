using System.Globalization;
using AirlineDemo.Api.Agents;
using AirlineDemo.Api.SourceSystems;

namespace AirlineDemo.Api.Tests;

internal sealed class PinnedTimeProvider(DateTimeOffset initial) : TimeProvider
{
    private DateTimeOffset _now = initial;
    public override DateTimeOffset GetUtcNow() => _now;
    public void SetUtcNow(DateTimeOffset next) => _now = next;
}

public sealed class AppClockAndRelativeFixturesTests
{
    [Theory]
    [InlineData(2028, 3, 15, "2028-02-01", "2028-02-29", "2028-02")] // leap-year February
    [InlineData(2027, 3, 15, "2027-02-01", "2027-02-28", "2027-02")] // non-leap February
    [InlineData(2026, 1, 10, "2025-12-01", "2025-12-31", "2025-12")] // year rollover
    [InlineData(2026, 10, 1, "2026-09-01", "2026-09-30", "2026-09")] // 30-day month
    public void MonthBounds_resolves_exact_calendar_boundaries_including_leap_years(
        int year, int month, int day, string expectedStart, string expectedEnd, string expectedPeriod)
    {
        var clock = new AppClock(new PinnedTimeProvider(new DateTimeOffset(year, month, day, 12, 0, 0, TimeSpan.Zero)));
        var (start, end, period) = clock.MonthBounds(-1);

        Assert.Equal(expectedStart, start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        Assert.Equal(expectedEnd, end.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        Assert.Equal(expectedPeriod, period);
    }

    [Fact]
    public void AppClock_applies_Europe_Brussels_timezone_across_midnight_boundary()
    {
        // 23:30 UTC in summer (CEST = UTC+2) is 01:30 the next calendar day in Brussels.
        var summer = new AppClock(new PinnedTimeProvider(new DateTimeOffset(2026, 7, 10, 23, 30, 0, TimeSpan.Zero)));
        Assert.Equal(new DateOnly(2026, 7, 11), summer.Today);

        // 23:30 UTC in winter (CET = UTC+1) is 00:30 the next calendar day in Brussels.
        var winter = new AppClock(new PinnedTimeProvider(new DateTimeOffset(2026, 12, 10, 23, 30, 0, TimeSpan.Zero)));
        Assert.Equal(new DateOnly(2026, 12, 11), winter.Today);
    }

    [Fact]
    public async Task Source_and_agent_fixtures_advance_across_midnight_and_month_rollover_on_a_single_instance()
    {
        var time = new PinnedTimeProvider(new DateTimeOffset(2028, 2, 29, 10, 0, 0, TimeSpan.Zero));
        var clock = new AppClock(time);
        var technical = new TechnicalSource(clock);
        var finance = new FinanceSource(clock);
        var agents = new AgentIntegrationFixtureProvider(clock);

        var febTech = Assert.IsType<SourceReadSucceeded<IReadOnlyList<SourceRecord<TechnicalPayload>>>>(
            await technical.ListAsync("case-001", TestContext.Current.CancellationToken)).Value;
        var febUtil = febTech.Single(r => r.RecordId == "tech-utilization-reference-month");
        Assert.Equal(new DateOnly(2028, 1, 31), febUtil.AsOf);
        Assert.True(febUtil.Stale);
        Assert.Equal("2028-01-01", febUtil.Payload.Fields["periodStart"]);
        Assert.Equal("2028-01-31", febUtil.Payload.Fields["periodEnd"]);

        var febAgent = agents.Current();
        var febCaseA = febAgent.FindCase("cp-case-a")!;
        Assert.Equal(new DateOnly(2028, 2, 29).AddDays(48), febCaseA.ReturnDate);
        Assert.Equal("2028-01", febCaseA.LesseeUtilisationReport.Period);

        // Advance the same running instances past midnight into March 1, 2028 (leap year).
        time.SetUtcNow(new DateTimeOffset(2028, 3, 1, 10, 0, 0, TimeSpan.Zero));

        var marTech = Assert.IsType<SourceReadSucceeded<IReadOnlyList<SourceRecord<TechnicalPayload>>>>(
            await technical.ListAsync("case-001", TestContext.Current.CancellationToken)).Value;
        var marUtil = marTech.Single(r => r.RecordId == "tech-utilization-reference-month");
        Assert.Equal(new DateOnly(2028, 2, 29), marUtil.AsOf);
        Assert.True(marUtil.Stale);
        Assert.Equal("2028-02-01", marUtil.Payload.Fields["periodStart"]);
        Assert.Equal("2028-02-29", marUtil.Payload.Fields["periodEnd"]);

        var marFin = Assert.IsType<SourceReadSucceeded<IReadOnlyList<SourceRecord<FinancePayload>>>>(
            await finance.ListAsync("case-b", TestContext.Current.CancellationToken)).Value;
        var marReserve = Assert.Single(marFin, r => r.Kind == "maintenance_reserve");
        Assert.Equal("2028-02", marReserve.Payload.Fields["period"]);
        Assert.Equal("2028-02-20", marReserve.Payload.Fields["dueDate"]); // -P10D

        var marAgent = agents.Current();
        var marCaseA = marAgent.FindCase("cp-case-a")!;
        Assert.Equal(new DateOnly(2028, 3, 1).AddDays(48), marCaseA.ReturnDate);
        Assert.Equal("2028-02", marCaseA.LesseeUtilisationReport.Period);
    }
}
