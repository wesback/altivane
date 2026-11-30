using System.Text.Json;
using AirlineDemo.Api.Auth;
using AirlineDemo.Api.Decisions;
using AirlineDemo.Api.Evidence;
using AirlineDemo.Api.Finance;
using AirlineDemo.Api.Obligations;
using AirlineDemo.Api.Persistence;
using AirlineDemo.Api.Reviews;
using AirlineDemo.Api.SourceSystems;
using Microsoft.Extensions.DependencyInjection;

namespace AirlineDemo.Api.Tests;

internal static class CurrentReleaseFixture
{
    public static IReadOnlyList<string> Blockers(IServiceProvider services, CaseState state) =>
        ReleaseEndpoints.Blockers(state, services.GetRequiredService<FinanceInputStore>(), services.GetRequiredService<SourceModeStore>());

    public static void Prepare(IServiceProvider services, string caseId, bool decideTechnical = true)
    {
        var store = services.GetRequiredService<ICaseStateStore>();
        var clock = services.GetRequiredService<AppClock>();
        var scope = store.AuthorizeCase(caseId, store.OwnerOf(caseId)!);
        var content = Basis(caseId, clock);
        var state = store.Read(scope);
        if (state.Basis.LastOrDefault()?.Content != content)
        {
            var basis = CaseStateStore.CreateBasisVersion(state.Basis.Count + 1, content, state.Basis.LastOrDefault()?.BasisDigest ?? "");
            store.Commit(scope, state.Revision, new CaseCommit(basis, null, "presenter", "source-basis.gathered", "Synthetic test basis."));
        }

        var inputs = services.GetRequiredService<FinanceInputStore>();
        var obligation = new Obligation("OBL-1", 1, clock.Today.AddDays(-4), clock.Today,
            new DateTimeOffset(clock.Today.AddDays(6).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
            [new LinkedRequirement("REQ-1", RequirementEvidence.Missing, null)], null);
        inputs.Set(caseId, new FinanceInputs(null, null, obligation, []));
        state = store.Read(scope);
        if (decideTechnical && !ReleaseEndpoints.CurrentDecisions(state, inputs, services.GetRequiredService<SourceModeStore>()).Technical)
        {
            var result = TechnicalReviewPolicy.Decide(store, [caseId], CaseEndpoints.ReviewerRole, "reviewer", caseId,
                new TechnicalReviewCommand(state.Revision, state.Basis[^1].Version, "accept", "Reviewed synthetic evidence."), "trace-test");
            Assert.Equal(TechnicalReviewOutcome.Recorded, result.Outcome);
        }
    }

    public static void Approve(IServiceProvider services, string caseId)
    {
        var store = services.GetRequiredService<ICaseStateStore>();
        var scope = store.AuthorizeCase(caseId, store.OwnerOf(caseId)!);
        var inputs = services.GetRequiredService<FinanceInputStore>();
        var modes = services.GetRequiredService<SourceModeStore>();
        var state = store.Read(scope);
        var reserve = FinanceEndpoints.EvaluateCurrentReserve(caseId, inputs.Find(caseId), state, modes);
        Assert.Equal(ReserveDraftStatus.ReadyForReview, reserve.Status);
        store.Commit(scope, state.Revision, new CaseCommit(null, null, "fin-1", FinanceEndpoints.ReserveDecisionAction,
            JsonSerializer.Serialize(new { decision = "approve", basisDigest = state.Basis[^1].BasisDigest, reviewBasisFingerprint = reserve.Fingerprint })));
        state = store.Read(scope);
        var evaluation = FinanceEndpoints.EvaluateCurrentObligation(caseId, inputs.Find(caseId)!, state, modes);
        var draft = Assert.Single(evaluation.Drafts, item => item.Status == NoticeDraftStatus.Current);
        Assert.NotNull(evaluation.ReviewBasisFingerprint);
        var legal = ObligationEvaluator.RecordLegalDecision(draft, "legal-1", "signed-off", "Reviewed synthetic notice.",
            new DateTimeOffset(2026, 10, 13, 0, 0, 0, TimeSpan.Zero)) with
        {
            BasisDigest = state.Basis[^1].BasisDigest,
            ReviewBasisFingerprint = evaluation.ReviewBasisFingerprint,
        };
        store.Commit(scope, state.Revision, new CaseCommit(null, null, "legal-1", FinanceEndpoints.LegalDecisionAction, JsonSerializer.Serialize(legal)));
        Assert.Empty(Blockers(services, store.Read(scope)));
    }

    private static string Basis(string caseId, AppClock clock)
    {
        var date = clock.Today;
        var (start, end, period) = clock.MonthBounds(-1);
        var technical = new SourceRecord<TechnicalPayload>
        {
            SourceId = "technical", RecordId = "usage-1", RecordVersion = 1, CaseId = caseId, AsOf = date, Kind = "utilization",
            Payload = new(new Dictionary<string, string>
            {
                ["periodStart"] = start.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                ["periodEnd"] = end.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                ["hours"] = "4",
            }),
        };
        var finance = new SourceRecord<FinancePayload>
        {
            SourceId = "finance", RecordId = "rate-1", RecordVersion = 1, CaseId = caseId, AsOf = date, Kind = "maintenance_reserve",
            Payload = new(new Dictionary<string, string> { ["period"] = period, ["rateBasis"] = "per_flight_hour", ["rate"] = "12.345" }),
        };
        var contracts = new SourceRecord<ContractsPayload>
        {
            SourceId = "contracts", RecordId = "clause-1", RecordVersion = 1, CaseId = caseId, AsOf = date, Kind = "obligation_clause",
            Payload = new(new Dictionary<string, string> { ["clauseId"] = "SYN-1", ["obligation"] = "return_condition_report",
                ["noticeWindowStart"] = date.AddDays(-4).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                ["noticeWindowEnd"] = date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), ["noticeWindowDays"] = "5" }),
        };
        var pins = EvidenceIntake.CreateSourcePins("technical", caseId, [technical]).ToList();
        pins.AddRange(EvidenceIntake.CreateSourcePins("finance", caseId, [finance]));
        pins.AddRange(EvidenceIntake.CreateSourcePins("contracts", caseId, [contracts]));
        return EvidenceIntake.CreateSourceBasis(pins).Content;
    }
}
