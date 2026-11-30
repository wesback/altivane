using AirlineDemo.Api.Auth;
using AirlineDemo.Api.Finance;
using AirlineDemo.Api.SourceSystems;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json;

namespace AirlineDemo.Api.Tests;

public class ReserveCalculationTests
{
    private const string Period = "2026-09";
    private static HttpContext Reviewer => Actor("fin-1");

    /// <summary>A request carrying a real demo session cookie issued by DemoSessionStore for the user.</summary>
    private static HttpContext Actor(string userId)
    {
        var store = new DemoSessionStore(TimeProvider.System);
        var session = store.Create(new DemoUser(userId, userId, "finance", []));
        return RequestWith(store, session.Id);
    }

    private static HttpContext RequestWith(DemoSessionStore store, string? sessionId)
    {
        var services = new ServiceCollection().AddSingleton(store).BuildServiceProvider();
        var http = new DefaultHttpContext { RequestServices = services };
        if (sessionId is not null)
        {
            http.Request.Headers.Cookie = $"{DemoAuthEndpoints.CookieName}={sessionId}";
        }
        return http;
    }
    private static readonly DateTimeOffset At = new(2026, 10, 13, 1, 0, 0, TimeSpan.Zero);

    private static UsageReport Usage(params UsageEntry[] entries) => new("USE-2026-09", Period, entries);

    private static RateReport Rates(params RateEntry[] entries) => new("RATE-2026-09", Period, entries);

    private static RateReport StandardRates() =>
        Rates(new RateEntry("FH-A", Period, 0.10m), new RateEntry("CYC-B", Period, 12.345m));

    private static RateReport FhRates() => Rates(new RateEntry("FH-A", Period, 0.10m));

    private static ReserveDraft Calc(UsageReport? usage, RateReport? rates, int version = 1) =>
        ReserveCalculator.Calculate("DRAFT-1", version, Period, usage, rates);

    private static SourceRecord<FinancePayload> FinanceRecord(string id, string kind, params (string Key, string Value)[] additional)
    {
        var fields = new Dictionary<string, string>
        {
            ["recordedAmount"] = "100.00", ["collectedAmount"] = "70.00", ["currency"] = "USD",
            ["period"] = Period, ["dueDate"] = "2026-09-20",
        };
        foreach (var (key, value) in additional) fields[key] = value;
        return new SourceRecord<FinancePayload>
        {
            SourceId = "finance", RecordId = id, RecordVersion = 1, AsOf = new DateOnly(2026, 9, 1),
            CaseId = "case-001", Kind = kind, Payload = new FinancePayload(fields), Synthetic = true,
        };
    }

    [Fact]
    public void Lines_round_before_totals_with_midpoints_away_from_zero()
    {
        var draft = Calc(Usage(new UsageEntry("FH-A", 1.25m), new UsageEntry("FH-B", 1.25m)),
            Rates(new RateEntry("FH-A", Period, 0.10m), new RateEntry("FH-B", Period, 0.10m)));

        Assert.Equal(ReserveDraftStatus.ReadyForReview, draft.Status);
        Assert.Equal(new[] { 0.13m, 0.13m }, draft.Lines.Select(l => l.Amount));
        Assert.Equal(0.26m, draft.PayableTotal);
    }

    [Fact]
    public void Hand_calculated_line_and_total_match()
    {
        var draft = Calc(Usage(new UsageEntry("CYC-B", 1m), new UsageEntry("FH-A", 5m)), StandardRates());

        Assert.Equal(ReserveDraftStatus.ReadyForReview, draft.Status);
        Assert.Equal(12.35m, draft.Lines[0].Amount);
        Assert.Equal(0.50m, draft.Lines[1].Amount);
        Assert.Equal(12.85m, draft.PayableTotal);
    }

    [Fact]
    public void Exact_rate_and_units_are_preserved_and_mixed_currencies_are_blocked()
    {
        var usd = new RateEntry("CYC-B", Period, 12.345m) { Currency = "USD", Unit = "cycle" };
        var draft = Calc(Usage(new UsageEntry("CYC-B", 4m)), Rates(usd));
        var line = Assert.Single(draft.Lines);
        Assert.Equal(("4", "12.345", "USD", "cycle", 49.38m),
            (line.UnitsExact, line.UnitRateExact, line.Currency, line.Unit, line.Amount));
        var json = JsonSerializer.SerializeToElement(line, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal("12.345", json.GetProperty("unitRateExact").GetString());
        Assert.Equal("4", json.GetProperty("unitsExact").GetString());

        var precise = Calc(Usage(new UsageEntry("CYC-B", 1m)),
            Rates(usd with { UnitRate = 1.234567890123456789012345678m }));
        Assert.Equal("1.234567890123456789012345678", precise.Lines[0].UnitRateExact);

        var mixed = Calc(Usage(new UsageEntry("CYC-B", 4m), new UsageEntry("FH-A", 1m)),
            Rates(usd, new RateEntry("FH-A", Period, 1m) { Currency = "EUR", Unit = "flight hour" }));
        Assert.Equal(ReserveDraftStatus.Blocked, mixed.Status);
        Assert.Contains(mixed.Blockers, blocker => blocker.Code == "mixed-currencies");
        Assert.Null(mixed.PayableTotal);
    }

    [Fact]
    public void Finance_reserve_draft_uses_only_reserves_and_reports_exact_amounts()
    {
        var reserve = FinanceRecord("reserve-1", "maintenance_reserve",
            ("rateBasis", "per_flight_hour"), ("rate", "0.10"));
        var reimbursement = FinanceRecord("claim-1", "reserve_reimbursement",
            ("claimId", "claim-1"), ("status", "approved"), ("recordedAmount", "25.00"),
            ("collectedAmount", "5.00"), ("dueDate", "2026-09-30"));
        var baseDraft = ReserveCalculator.CalculateFinanceRecords("DRAFT-F", 1, Period, [reserve, reimbursement]);
        var withUnrelated = ReserveCalculator.CalculateFinanceRecords("DRAFT-F", 1, Period,
            [reserve, reimbursement, FinanceRecord("rent-1", "rent"), FinanceRecord("deposit-1", "security_deposit")]);

        Assert.Equal(ReserveDraftStatus.ReadyForReview, baseDraft.Status);
        Assert.Equal(new FinanceReserveLine("reserve-1", "maintenance_reserve", "USD", 100m, 70m, 30m, 30m, 0m), baseDraft.Lines[0]);
        Assert.Equal(new FinanceReserveLine("claim-1", "reserve_reimbursement", "USD", 25m, 5m, 20m, 0m, 25m), baseDraft.Lines[1]);
        Assert.Equal(50m, baseDraft.Total);
        Assert.Equal(baseDraft.Lines, withUnrelated.Lines);
        Assert.Equal(baseDraft.Total, withUnrelated.Total);
        Assert.Equal(
            "Finance lines report billed, collected, underbilled, overdue and reimbursable amounts; total = sum of underbilled amounts. This draft makes no profit, revenue, or cash-recognition claim.",
            baseDraft.CalculationBasis);
    }

    [Fact]
    public void Finance_reserve_draft_blocks_when_rate_is_missing_or_deposit_is_misclassified()
    {
        foreach (var record in new[]
        {
            FinanceRecord("reserve-1", "maintenance_reserve", ("rateBasis", "per_flight_hour")),
            FinanceRecord("deposit-1", "maintenance_reserve"),
        })
        {
            var draft = ReserveCalculator.CalculateFinanceRecords("DRAFT-F", 1, Period, [record]);
            Assert.Equal(ReserveDraftStatus.Blocked, draft.Status);
            Assert.Empty(draft.Lines);
            Assert.Null(draft.Total);
        }
    }

    [Fact]
    public void Mismatched_line_is_discrepancy_not_approved_and_usage_is_unchanged()
    {
        var draft = Calc(Usage(new UsageEntry("FH-A", 2m, 0.10m)), FhRates());

        Assert.Equal(ReserveDraftStatus.Discrepancy, draft.Status);
        Assert.Equal(2m, draft.Lines[0].Units);
        Assert.Equal(0.10m, draft.Lines[0].ReportedAmount);
        Assert.Equal(0.20m, draft.Lines[0].Amount);
        Assert.Single(draft.Discrepancies);
        Assert.Equal("USE-2026-09", draft.UsageReportId);
        Assert.Equal("RATE-2026-09", draft.RateReportId);
        Assert.Equal(Period, draft.Period);
        Assert.Equal(0.10m, draft.Lines[0].UnitRate);
        Assert.Equal(ReserveCalculator.CalculationBasis, draft.CalculationBasis);
        Assert.Empty(draft.Blockers);
        Assert.Throws<InvalidOperationException>(() =>
            ReserveCalculator.Review(draft, FinanceDecisionKind.Approve, Reviewer, "ok", At));
    }

    [Fact]
    public void Mismatched_total_is_discrepancy_not_approved()
    {
        var draft = Calc(new UsageReport("USE-2026-09", Period, [new UsageEntry("FH-A", 2m)], ReportedTotal: 99.99m),
            FhRates());

        Assert.Equal(ReserveDraftStatus.Discrepancy, draft.Status);
        Assert.Contains(draft.Discrepancies, d => d.StartsWith("Total:", StringComparison.Ordinal));
        Assert.Throws<InvalidOperationException>(() =>
            ReserveCalculator.Review(draft, FinanceDecisionKind.Approve, Reviewer, "ok", At));
    }

    public static TheoryData<UsageReport?, RateReport?, string> BlockedInputs => new()
    {
        { null, StandardRates(), "usage-report-missing" },
        { new UsageReport("USE-2026-08", "2026-08", [new UsageEntry("FH-A", 2m)]),
            FhRates(), "usage-report-wrong-period" },
        { Usage(new UsageEntry("FH-A", null)), FhRates(), "usage-missing" },
        { Usage(new UsageEntry("FH-A", 2m), new UsageEntry("CYC-B", 1m)),
            Rates(new RateEntry("CYC-B", Period, 12.345m)), "rate-coverage-missing" },
        { Usage(new UsageEntry("FH-A", 2m)),
            Rates(new RateEntry("FH-A", Period, 0.10m), new RateEntry("FH-A", Period, 0.12m)), "rate-coverage-overlap" },
        { Usage(new UsageEntry("FH-A", 2m)), StandardRates(), "usage-line-missing" },
        { Usage(new UsageEntry("FH-A", 2m)), null, "rate-report-missing" },
        { Usage(new UsageEntry("FH-A", 2m)),
            new RateReport("RATE-2026-08", "2026-08", [new RateEntry("FH-A", Period, 0.10m)]), "rate-report-wrong-period" },
    };

    [Theory]
    [MemberData(nameof(BlockedInputs))]
    public void Incomplete_or_ambiguous_inputs_block_charges_and_approval(
        UsageReport? usage, RateReport? rates, string blockerCode)
    {
        var draft = Calc(usage, rates);

        Assert.Equal(ReserveDraftStatus.Blocked, draft.Status);
        var blocker = Assert.Single(draft.Blockers);
        Assert.Equal(blockerCode, blocker.Code);
        if (blockerCode == "usage-line-missing")
        {
            Assert.Contains("CYC-B", blocker.Detail);
        }
        Assert.Equal(usage?.ReportId, draft.UsageReportId);
        Assert.Equal(rates?.ReportId, draft.RateReportId);
        Assert.Empty(draft.Lines);
        Assert.Null(draft.PayableTotal);
        Assert.Throws<InvalidOperationException>(() =>
            ReserveCalculator.Review(draft, FinanceDecisionKind.Approve, Reviewer, "ok", At));
    }

    [Fact]
    public void Malformed_inputs_fail_validation()
    {
        Assert.Throws<ArgumentException>(() =>
            ReserveCalculator.Calculate("DRAFT-1", 1, "2026-13", Usage(), StandardRates()));
        Assert.Throws<ArgumentException>(() => Calc(Usage(new UsageEntry("FH-A", -1m)), StandardRates()));
        Assert.Throws<ArgumentException>(() =>
            Calc(Usage(new UsageEntry("FH-A", 1m), new UsageEntry("FH-A", 2m)), StandardRates()));
        Assert.Throws<ArgumentException>(() => ReserveCalculator.Calculate(" ", 1, Period, Usage(), StandardRates()));
        Assert.Throws<ArgumentException>(() => ReserveCalculator.Calculate("DRAFT-1", 0, Period, Usage(), StandardRates()));
    }

    [Fact]
    public void Null_entries_in_reports_fail_validation_instead_of_throwing_NullReference()
    {
        Assert.Throws<ArgumentNullException>(() => Calc(Usage((UsageEntry)null!), StandardRates()));
        Assert.Throws<ArgumentNullException>(() => Calc(Usage(), Rates((RateEntry)null!)));
    }

    [Fact]
    public void Unauthorized_actor_cannot_record_decision()
    {
        var draft = Calc(Usage(new UsageEntry("FH-A", 2m)), StandardRates());
        var presenter = Actor("pres-1");

        Assert.Throws<UnauthorizedAccessException>(() =>
            ReserveCalculator.Review(draft, FinanceDecisionKind.Approve, presenter, "ok", At));
        Assert.Throws<UnauthorizedAccessException>(() =>
            ReserveCalculator.Review(draft, FinanceDecisionKind.Return, presenter, "ok", At));
    }

    [Fact]
    public void Actor_not_on_server_roster_is_refused_even_when_claiming_reviewer_identity()
    {
        var draft = Calc(Usage(new UsageEntry("FH-A", 2m)), StandardRates());
        var claimant = Actor("fin-2");

        Assert.Throws<UnauthorizedAccessException>(() =>
            ReserveCalculator.Review(draft, FinanceDecisionKind.Approve, claimant, "ok", At));
    }

    [Fact]
    public void Request_without_session_cannot_name_itself_reviewer()
    {
        var draft = Calc(Usage(new UsageEntry("FH-A", 2m)), StandardRates());
        var http = RequestWith(new DemoSessionStore(TimeProvider.System), null);
        http.Request.Headers["X-User-Id"] = "fin-1";

        Assert.Throws<UnauthorizedAccessException>(() =>
            ReserveCalculator.Review(draft, FinanceDecisionKind.Approve, http, "ok", At));
    }

    [Fact]
    public void Forged_session_cookie_naming_reviewer_is_refused()
    {
        var draft = Calc(Usage(new UsageEntry("FH-A", 2m)), StandardRates());
        var http = RequestWith(new DemoSessionStore(TimeProvider.System), "FORGED-fin-1");

        Assert.Throws<UnauthorizedAccessException>(() =>
            ReserveCalculator.Review(draft, FinanceDecisionKind.Approve, http, "ok", At));
    }

    [Fact]
    public void Caller_supplied_identity_cannot_elevate_a_non_reviewer_session()
    {
        var draft = Calc(Usage(new UsageEntry("FH-A", 2m)), StandardRates());
        var presenter = Actor("pres-1");
        presenter.Request.Headers["X-User-Id"] = "fin-1";

        Assert.Throws<UnauthorizedAccessException>(() =>
            ReserveCalculator.Review(draft, FinanceDecisionKind.Approve, presenter, "ok", At));
    }

    [Fact]
    public void Undefined_decision_value_is_rejected()
    {
        var draft = Calc(Usage(new UsageEntry("FH-A", 2m)), StandardRates());

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ReserveCalculator.Review(draft, (FinanceDecisionKind)99, Reviewer, "ok", At));
    }

    [Fact]
    public void Approve_records_simulated_decision_with_provenance_and_no_invoice()
    {
        var draft = Calc(Usage(new UsageEntry("FH-A", 2m)), FhRates());

        var record = ReserveCalculator.Review(draft, FinanceDecisionKind.Approve, Reviewer, " reviewed ", At);

        Assert.Equal(FinanceDecisionKind.Approve, record.Decision);
        Assert.Equal("fin-1", record.ActorId);
        Assert.Equal("reviewed", record.Reason);
        Assert.Equal(At, record.DecidedAt);
        Assert.Equal(ReserveCalculator.CalculationBasis, record.CalculationBasis);
        Assert.Equal(0.20m, record.PayableTotal);
        Assert.Equal(1, record.DraftVersion);
        Assert.True(record.Simulated);
        Assert.False(record.InvoiceIssued);
    }

    [Fact]
    public void Return_records_decision_for_blocked_draft_without_payable_total()
    {
        var draft = Calc(null, StandardRates());

        var record = ReserveCalculator.Review(draft, FinanceDecisionKind.Return, Reviewer, "need usage", At);

        Assert.Equal(FinanceDecisionKind.Return, record.Decision);
        Assert.True(record.Simulated);
        Assert.Equal("fin-1", record.ActorId);
        Assert.Equal("need usage", record.Reason);
        Assert.Equal(At, record.DecidedAt);
        Assert.Equal(ReserveCalculator.CalculationBasis, record.CalculationBasis);
        Assert.Null(record.PayableTotal);
        Assert.False(record.InvoiceIssued);
    }

    [Fact]
    public void Correction_creates_new_version_without_inherited_approval()
    {
        var first = Calc(Usage(new UsageEntry("FH-A", 2m, 0.20m)), FhRates());
        var firstApproval = ReserveCalculator.Review(first, FinanceDecisionKind.Approve, Reviewer, "v1 ok", At);
        Assert.Equal(1, firstApproval.DraftVersion);
        Assert.Equal(0.20m, firstApproval.PayableTotal);

        var corrected = Calc(Usage(new UsageEntry("FH-A", 3m, 0.30m)), FhRates(), version: 2);
        Assert.Equal(ReserveDraftStatus.ReadyForReview, corrected.Status);
        Assert.Equal(2, corrected.Version);
        Assert.Equal(0.30m, corrected.PayableTotal);

        var returned = ReserveCalculator.Review(corrected, FinanceDecisionKind.Return, Reviewer, "recheck", At);
        Assert.Equal(2, returned.DraftVersion);
        Assert.Equal(FinanceDecisionKind.Return, returned.Decision);
        Assert.False(returned.InvoiceIssued);

        var approval = ReserveCalculator.Review(corrected, FinanceDecisionKind.Approve, Reviewer, "corrected", At);
        Assert.Equal(2, approval.DraftVersion);
        Assert.Equal(0.30m, approval.PayableTotal);
        Assert.Equal(1, firstApproval.DraftVersion);
        Assert.Equal(0.20m, firstApproval.PayableTotal);

        var blockedV3 = Calc(Usage(new UsageEntry("FH-A", 3m, 0.30m)), null, version: 3);
        Assert.Equal(ReserveDraftStatus.Blocked, blockedV3.Status);
        Assert.Throws<InvalidOperationException>(() =>
            ReserveCalculator.Review(blockedV3, FinanceDecisionKind.Approve, Reviewer, "no inherited approval", At));
    }

    [Theory]
    [InlineData(FinanceDecisionKind.Approve)]
    [InlineData(FinanceDecisionKind.Return)]
    public void Review_refuses_hand_built_or_copied_draft(FinanceDecisionKind decision)
    {
        var line = new ReserveLine("FH-A", 2m, 0.20m, 0.40m, null);
        var consistent = new ReserveDraft("draft-z", 1, "2026-03", ReserveDraftStatus.ReadyForReview,
            "U-1", "R-1", [line], 0.40m, [], [], ReserveCalculator.CalculationBasis);
        Assert.Throws<InvalidOperationException>(() =>
            ReserveCalculator.Review(consistent, decision, Reviewer, "hand-built but self-consistent", At));

        var calculated = Calc(Usage(new UsageEntry("FH-A", 2m)), FhRates());
        var copied = calculated with { Status = ReserveDraftStatus.ReadyForReview };
        Assert.Throws<InvalidOperationException>(() =>
            ReserveCalculator.Review(copied, decision, Reviewer, "copied draft", At));

        var record = ReserveCalculator.Review(calculated, decision, Reviewer, "unchanged draft", At);
        Assert.Equal(decision, record.Decision);
        Assert.False(record.InvoiceIssued);
    }

    [Theory]
    [InlineData("edit")]
    [InlineData("add")]
    [InlineData("remove")]
    public void Issued_draft_with_mutated_lines_is_refused_for_approve_and_return(string mutation)
    {
        var issued = Calc(Usage(new UsageEntry("FH-A", 2m)), FhRates());
        var lines = (List<ReserveLine>)issued.Lines;
        switch (mutation)
        {
            case "edit":
                lines[0] = lines[0] with { ReportedAmount = 0.40m };
                break;
            case "add":
                lines.Add(new ReserveLine("FH-B", 1m, 0.10m, 0.10m, null));
                break;
            case "remove":
                lines.RemoveAt(0);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(mutation), mutation, "Unknown mutation.");
        }

        Assert.Throws<InvalidOperationException>(() =>
            ReserveCalculator.Review(issued, FinanceDecisionKind.Approve, Reviewer, mutation, At));
        Assert.Throws<InvalidOperationException>(() =>
            ReserveCalculator.Review(issued, FinanceDecisionKind.Return, Reviewer, mutation, At));
    }
}
