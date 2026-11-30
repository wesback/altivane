using AirlineDemo.Api.Foundry;
using AirlineDemo.Api.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace AirlineDemo.Api.Tests;

public sealed class ManagedWorkflowRunStoreTests : IDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly DbContextOptions<CaseStateDbContext> _options;
    private readonly SqlManagedWorkflowRunStore _store;

    public ManagedWorkflowRunStoreTests()
    {
        _connection.Open();
        _options = new DbContextOptionsBuilder<CaseStateDbContext>().UseSqlite(_connection).Options;
        using var db = new CaseStateDbContext(_options);
        db.Database.Migrate();
        _store = new SqlManagedWorkflowRunStore(_options);
    }

    [Fact]
    public async Task StartAllowsOneActiveRunAndHidesItFromOtherUsersAndCases()
    {
        var now = DateTimeOffset.Parse("2026-11-09T12:00:00Z");
        var start = await Start("reviewer-1", "case-a", now);
        Assert.Equal(ManagedWorkflowAdmission.Started, start.Admission);
        Assert.NotNull(start.Run);

        var active = await _store.TryStartAsync("reviewer-1", "case-b", Roles(), now.AddMinutes(1),
            TestContext.Current.CancellationToken);
        Assert.Equal(ManagedWorkflowAdmission.ActiveWorkflow, active.Admission);
        Assert.Null(await _store.ReadAsync(start.Run!.RunId, "reviewer-2", "case-a", TestContext.Current.CancellationToken));
        Assert.Null(await _store.ReadAsync(start.Run.RunId, "reviewer-1", "case-b", TestContext.Current.CancellationToken));
        Assert.NotNull(await _store.ReadAsync(start.Run.RunId, "reviewer-1", "case-a", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task StartEnforcesThreeStartsPerRolling15MinutesAtExactBoundary()
    {
        var now = DateTimeOffset.Parse("2026-11-09T12:00:00Z");
        for (var index = 0; index < ManagedWorkflowLimits.MaxStartsPer15Minutes; index++)
        {
            var start = await Start("reviewer-15", "case-a", now.AddMinutes(index));
            Assert.Equal(ManagedWorkflowAdmission.Started, start.Admission);
            Assert.True(await Complete(start.Run!, "reviewer-15", "case-a", now.AddMinutes(index)));
        }

        var over = await Start("reviewer-15", "case-a", now.AddMinutes(14).AddSeconds(59));
        Assert.Equal(ManagedWorkflowAdmission.RateLimited15Minutes, over.Admission);
        var boundary = await Start("reviewer-15", "case-a", now.AddMinutes(15));
        Assert.Equal(ManagedWorkflowAdmission.Started, boundary.Admission);
    }

    [Fact]
    public async Task StartEnforcesTenStartsPerRolling24Hours()
    {
        var now = DateTimeOffset.Parse("2026-11-09T12:00:00Z");
        ManagedWorkflowRunSnapshot? latest = null;
        for (var index = 0; index < ManagedWorkflowLimits.MaxStartsPer24Hours; index++)
        {
            var at = now.AddMinutes(index * 16);
            var start = await Start("reviewer-24", "case-a", at);
            Assert.Equal(ManagedWorkflowAdmission.Started, start.Admission);
            latest = start.Run;
            Assert.True(await Complete(start.Run!, "reviewer-24", "case-a", at));
        }

        var over = await Start("reviewer-24", "case-a", now.AddMinutes(160));
        Assert.Equal(ManagedWorkflowAdmission.RateLimited24Hours, over.Admission);
        var boundary = await Start("reviewer-24", "case-a", now.AddHours(24));
        Assert.Equal(ManagedWorkflowAdmission.Started, boundary.Admission);
        Assert.NotNull(latest);
    }

    [Fact]
    public async Task TimedOutActiveRunIsFailedAtTheDeadlineBeforeAnotherRunIsAdmitted()
    {
        var now = DateTimeOffset.Parse("2026-11-09T12:00:00Z");
        var first = await Start("reviewer-timeout", "case-a", now);
        var beforeDeadline = await Start("reviewer-timeout", "case-a",
            now.Add(ManagedWorkflowLimits.MaxElapsed).Subtract(TimeSpan.FromTicks(1)));
        Assert.Equal(ManagedWorkflowAdmission.ActiveWorkflow, beforeDeadline.Admission);

        var second = await Start("reviewer-timeout", "case-a", now.Add(ManagedWorkflowLimits.MaxElapsed));

        Assert.Equal(ManagedWorkflowAdmission.Started, second.Admission);
        var expired = await _store.ReadAsync(first.Run!.RunId, "reviewer-timeout", "case-a", TestContext.Current.CancellationToken);
        Assert.Equal("failed", expired!.Status);
        Assert.Equal("workflow_deadline_exceeded", expired.ErrorCode);
        Assert.Equal("failed", Assert.Single(expired.Roles).Status);

        var third = await Start("reviewer-timeout", "case-a",
            second.Run!.StartedAt.Add(ManagedWorkflowLimits.MaxElapsed).AddMilliseconds(1));
        Assert.Equal(ManagedWorkflowAdmission.Started, third.Admission);
        var secondExpired = await _store.ReadAsync(second.Run!.RunId, "reviewer-timeout", "case-a",
            TestContext.Current.CancellationToken);
        Assert.Equal("failed", secondExpired!.Status);
        Assert.Equal("workflow_deadline_exceeded", secondExpired.ErrorCode);
    }

    [Fact]
    public async Task RunPersistsOnlyAllowlistedRoleStatusAndNeverPromptOrOutput()
    {
        const string privatePrompt = "DO_NOT_PERSIST_SYNTHETIC_PROMPT";
        const string privateOutput = "DO_NOT_PERSIST_SYNTHETIC_OUTPUT";
        var now = DateTimeOffset.Parse("2026-11-09T12:00:00Z");
        var start = await Start("reviewer-metadata", "case-a", now);
        Assert.True(await _store.UpdateRoleAsync(start.Run!.RunId, "reviewer-metadata", "case-a",
            "records-digitisation", "running", 12, null, null, now.AddSeconds(1),
            TestContext.Current.CancellationToken));
        Assert.True(await _store.UpdateRoleAsync(start.Run.RunId, "reviewer-metadata", "case-a",
            "records-digitisation", "completed", 12, 21, null, now.AddSeconds(2),
            TestContext.Current.CancellationToken));
        Assert.True(await Complete(start.Run, "reviewer-metadata", "case-a", now.AddSeconds(3)));

        using var db = new CaseStateDbContext(_options);
        var row = await db.ManagedWorkflowRuns.SingleAsync(item => item.RunId == start.Run.RunId,
            TestContext.Current.CancellationToken);
        Assert.DoesNotContain(privatePrompt, row.RolesJson, StringComparison.Ordinal);
        Assert.DoesNotContain(privateOutput, row.RolesJson, StringComparison.Ordinal);
        Assert.Equal("completed", (await _store.ReadAsync(start.Run.RunId, "reviewer-metadata", "case-a",
            TestContext.Current.CancellationToken))!.Roles[0].Status);
    }

    [Fact]
    public async Task RefusedInputEstimateIsPersistedWithoutAllowingOversizedRunningRoles()
    {
        var now = DateTimeOffset.Parse("2026-11-09T12:00:00Z");
        var start = await Start("reviewer-limit", "case-a", now);
        var runId = start.Run!.RunId;
        var token = TestContext.Current.CancellationToken;

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _store.UpdateRoleAsync(runId,
            "reviewer-limit", "case-a", "records-digitisation", "running", 8_001, null, null, now, token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _store.UpdateRoleAsync(runId,
            "reviewer-limit", "case-a", "records-digitisation", "failed", 8_001, null, "other_error", now, token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _store.UpdateRoleAsync(runId,
            "reviewer-limit", "case-a", "records-digitisation", "failed", -1, null, "role_input_token_limit", now, token));
        Assert.True(await _store.UpdateRoleAsync(runId, "reviewer-limit", "case-a", "records-digitisation",
            "failed", 8_001, null, "role_input_token_limit", now, token));
        var role = Assert.Single((await _store.ReadAsync(runId, "reviewer-limit", "case-a", token))!.Roles);
        Assert.Equal(8_001, role.InputTokenEstimate);
        Assert.Equal("role_input_token_limit", role.ErrorCode);
    }

    private Task<ManagedWorkflowStartResult> Start(string userId, string caseId, DateTimeOffset now) =>
        _store.TryStartAsync(userId, caseId, Roles(), now, TestContext.Current.CancellationToken);

    private Task<bool> Complete(ManagedWorkflowRunSnapshot run, string userId, string caseId, DateTimeOffset now) =>
        _store.CompleteAsync(run.RunId, userId, caseId, "completed", null, now, TestContext.Current.CancellationToken);

    private static IReadOnlyList<ManagedWorkflowRoleStatus> Roles() =>
    [
        new("records-digitisation", "queued", "airline-records-digitisation", "1",
            new string('a', 64), null, null, null),
    ];

    public void Dispose() => _connection.Dispose();
}
