using AirlineDemo.Api.Auth;
using AirlineDemo.Api.Evidence;
using AirlineDemo.Api.Persistence;
using AirlineDemo.Api.Reviews;

namespace AirlineDemo.Api.Dashboard;

public sealed record CaseReadinessSummary(int MonthsUntilReturn, int GapsFound, int RequestsSent, int HeldForReview, int NotProcessed, string Sentence);

public static class CaseReadinessSummaryProjection
{
    private static readonly DateOnly ScenarioNow = new(2026, 10, 1);
    private static readonly DateOnly ReturnDate = new(2026, 11, 3);

    public static CaseReadinessSummary Build(CaseState state, IReadOnlyList<EvidencePackageRecord> packages)
    {
        var gaps = (state.Assessments ?? [])
            .Where(assessment => assessment.Outcome == "Request")
            .Sum(assessment => assessment.Claims.Count(claim => claim.Kind == "MissingRequirement"));
        var requests = state.RequestReceipts?.Count ?? 0;
        var held = (state.WorkItems ?? []).Count(item =>
            item.State == "open" && item.Owner == CaseEndpoints.ReviewerRole);
        var notProcessed = packages.SelectMany(package => package.Documents)
            .Count(document => document.Status != "accepted");
        var months = WholeMonthsUntil(ScenarioNow, ReturnDate);
        var sentence = $"Return in {months} {(months == 1 ? "month" : "months")}. " +
            ReadinessSummaryProjection.DescribeActivity(gaps, requests, held, notProcessed);
        return new CaseReadinessSummary(months, gaps, requests, held, notProcessed, sentence);
    }

    public static int WholeMonthsUntil(DateOnly scenarioNow, DateOnly returnDate)
    {
        var months = (returnDate.Year - scenarioNow.Year) * 12 + returnDate.Month - scenarioNow.Month;
        if (returnDate.Day < scenarioNow.Day) months--;
        return Math.Max(0, months);
    }
}

public static class ReadinessSummaryEndpoints
{
    public static IEndpointRouteBuilder MapReadinessSummaryEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/cases/{caseId}/readiness", GetReadinessSummary);
        return app;
    }

    private static IResult GetReadinessSummary(
        string caseId,
        HttpContext http,
        DemoSessionStore sessions,
        ICaseStateStore cases,
        EvidencePackageStore packages)
    {
        var session = DemoAuthEndpoints.CurrentSession(http, sessions);
        if (session is null) return DemoAuthEndpoints.Unauthenticated();

        var scope = TechnicalReviewPolicy.ScopeFor(cases, session.User.CaseScopes, caseId);
        if (scope is null) return Results.NotFound();

        var state = cases.Read(scope);
        return Results.Ok(CaseReadinessSummaryProjection.Build(state, packages.ListForCase(caseId)));
    }
}
