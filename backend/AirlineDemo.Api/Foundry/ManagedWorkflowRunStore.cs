using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AirlineDemo.Api.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AirlineDemo.Api.Foundry;

public static class ManagedWorkflowLimits
{
    public const int MaxRoles = 5;
    public const int MaxSupervisorCalls = 5;
    public const int MaxWorkflowCalls = MaxRoles + MaxSupervisorCalls;
    public const int MaxInputTokensPerRole = 8_000;
    public const int MaxInputTokensPerWorkflow = 32_000;
    public const int MaxOutputTokensPerRole = 1_000;
    public const int MaxOutputTokensPerWorkflow = 5_000;
    public const int MaxStartsPer15Minutes = 3;
    public const int MaxStartsPer24Hours = 10;
    public static readonly TimeSpan MaxElapsed = TimeSpan.FromSeconds(90);
    public static readonly TimeSpan Rolling15Minutes = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan Rolling24Hours = TimeSpan.FromHours(24);

    public static bool RoleCountWithinLimits(int count) => count is >= 1 and <= MaxRoles;

    public static bool InputTokenCountsWithinLimits(IReadOnlyList<int> counts) =>
        counts.Count is >= 1 and <= MaxRoles
        && counts.All(count => count is >= 0 and <= MaxInputTokensPerRole)
        && counts.Sum(count => (long)count) <= MaxInputTokensPerWorkflow;

    public static bool OutputTokenCountsWithinLimits(IReadOnlyList<long> counts) =>
        counts.Count is >= 1 and <= MaxRoles
        && counts.All(count => count is >= 0 and <= MaxOutputTokensPerRole)
        && counts.Sum() <= MaxOutputTokensPerWorkflow;

    public static bool WorkflowInputTokenCountsWithinLimits(IReadOnlyList<int> counts) =>
        counts.Count is >= 1 and <= MaxWorkflowCalls
        && counts.All(count => count is >= 0 and <= MaxInputTokensPerRole)
        && counts.Sum(count => (long)count) <= MaxInputTokensPerWorkflow;

    public static bool WorkflowOutputTokenCountsWithinLimits(IReadOnlyList<long> counts) =>
        counts.Count is >= 1 and <= MaxWorkflowCalls
        && counts.All(count => count is >= 0 and <= MaxOutputTokensPerRole)
        && counts.Sum() <= MaxOutputTokensPerWorkflow;
}

internal sealed class ManagedWorkflowTokenLedger
{
    private readonly List<int> _inputTokens = [];
    private readonly List<long> _outputTokens = [];

    public IReadOnlyList<int> InputTokens => _inputTokens;
    public IList<long> OutputTokens => _outputTokens;

    public bool TryReserveCall(int inputTokens, out int outputReservation, out string? errorCode)
    {
        outputReservation = -1;
        errorCode = null;
        var proposedInputs = _inputTokens.Append(inputTokens).ToArray();
        if (!ManagedWorkflowLimits.WorkflowInputTokenCountsWithinLimits(proposedInputs))
        {
            errorCode = "workflow_input_token_limit";
            return false;
        }
        var proposedOutputs = _outputTokens.Append(ManagedWorkflowLimits.MaxOutputTokensPerRole).ToArray();
        if (!ManagedWorkflowLimits.WorkflowOutputTokenCountsWithinLimits(proposedOutputs))
        {
            errorCode = "workflow_output_token_limit";
            return false;
        }

        _inputTokens.Add(inputTokens);
        _outputTokens.Add(ManagedWorkflowLimits.MaxOutputTokensPerRole);
        outputReservation = _outputTokens.Count - 1;
        return true;
    }

    public bool CompleteCall(int outputReservation, long? outputTokens)
    {
        if (outputReservation < 0 || outputReservation >= _outputTokens.Count)
            throw new ArgumentOutOfRangeException(nameof(outputReservation));
        if (outputTokens is not { } actual) return false;

        var proposed = _outputTokens.ToArray();
        proposed[outputReservation] = actual;
        if (!ManagedWorkflowLimits.WorkflowOutputTokenCountsWithinLimits(proposed))
            return false;
        _outputTokens[outputReservation] = actual;
        return true;
    }
}

public sealed record ManagedWorkflowRoleStatus(
    string Workload,
    string Status,
    string AgentName,
    string AgentVersion,
    string ConfigurationId,
    int? InputTokenEstimate,
    long? OutputTokens,
    string? ErrorCode);

public sealed record ManagedWorkflowRunSnapshot(
    Guid RunId,
    string Status,
    DateTimeOffset StartedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? CompletedAt,
    string? ErrorCode,
    IReadOnlyList<ManagedWorkflowRoleStatus> Roles);

public enum ManagedWorkflowAdmission
{
    Started,
    ActiveWorkflow,
    RateLimited15Minutes,
    RateLimited24Hours,
}

public sealed record ManagedWorkflowStartResult(
    ManagedWorkflowAdmission Admission,
    ManagedWorkflowRunSnapshot? Run);

public interface IManagedWorkflowRunStore
{
    Task<ManagedWorkflowStartResult> TryStartAsync(
        string userId,
        string caseId,
        IReadOnlyList<ManagedWorkflowRoleStatus> roles,
        DateTimeOffset requestedAt,
        CancellationToken cancellationToken);

    Task<ManagedWorkflowRunSnapshot?> ReadAsync(
        Guid runId,
        string userId,
        string caseId,
        CancellationToken cancellationToken);

    Task<bool> UpdateRoleAsync(
        Guid runId,
        string userId,
        string caseId,
        string workload,
        string status,
        int? inputTokenEstimate,
        long? outputTokens,
        string? errorCode,
        DateTimeOffset updatedAt,
        CancellationToken cancellationToken);

    Task<bool> CompleteAsync(
        Guid runId,
        string userId,
        string caseId,
        string status,
        string? errorCode,
        DateTimeOffset completedAt,
        CancellationToken cancellationToken);
}

public sealed class ManagedWorkflowRunRow
{
    public Guid RunId { get; set; }
    public byte[] UserHash { get; set; } = [];
    public byte[] CaseHash { get; set; } = [];
    public string Status { get; set; } = string.Empty;
    public long StartedAtTicks { get; set; }
    public long UpdatedAtTicks { get; set; }
    public long? CompletedAtTicks { get; set; }
    public string? ErrorCode { get; set; }
    public string RolesJson { get; set; } = "[]";
}

public sealed class SqlManagedWorkflowRunStore(DbContextOptions<CaseStateDbContext> options)
    : IManagedWorkflowRunStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly Regex SafeCode = new("^[a-z0-9_]{1,64}$", RegexOptions.CultureInvariant);

    public async Task<ManagedWorkflowStartResult> TryStartAsync(
        string userId,
        string caseId,
        IReadOnlyList<ManagedWorkflowRoleStatus> roles,
        DateTimeOffset requestedAt,
        CancellationToken cancellationToken)
    {
        ValidateStart(userId, caseId, roles);
        var now = requestedAt.UtcDateTime.Ticks;
        var userHash = Hash(userId);
        var caseHash = Hash(caseId);
        await using var db = new CaseStateDbContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        if (!string.Equals(db.Database.ProviderName, "Microsoft.EntityFrameworkCore.Sqlite", StringComparison.Ordinal))
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT [RunId] FROM [dbo].[managed_workflow_runs] WITH (UPDLOCK, HOLDLOCK, ROWLOCK) WHERE [RunId] = {Guid.Empty}",
                cancellationToken);
        }

        var userRuns = db.ManagedWorkflowRuns.Where(row => row.RunId != Guid.Empty && row.UserHash == userHash);
        var expiredRuns = await userRuns
            .Where(row => row.Status == "running" && row.StartedAtTicks <= now - ManagedWorkflowLimits.MaxElapsed.Ticks)
            .ToListAsync(cancellationToken);
        foreach (var row in expiredRuns)
        {
            row.Status = "failed";
            row.ErrorCode = "workflow_deadline_exceeded";
            row.UpdatedAtTicks = now;
            row.CompletedAtTicks = now;
            row.RolesJson = FailUnfinishedRoles(row.RolesJson, "workflow_deadline_exceeded");
        }
        if (expiredRuns.Count > 0) await db.SaveChangesAsync(cancellationToken);

        if (await userRuns.CountAsync(row => row.Status == "running", cancellationToken) > 0)
        {
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new(ManagedWorkflowAdmission.ActiveWorkflow, null);
        }

        if (await userRuns.CountAsync(row => row.StartedAtTicks > now - ManagedWorkflowLimits.Rolling15Minutes.Ticks,
                cancellationToken) >= ManagedWorkflowLimits.MaxStartsPer15Minutes)
        {
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new(ManagedWorkflowAdmission.RateLimited15Minutes, null);
        }

        if (await userRuns.CountAsync(row => row.StartedAtTicks > now - ManagedWorkflowLimits.Rolling24Hours.Ticks,
                cancellationToken) >= ManagedWorkflowLimits.MaxStartsPer24Hours)
        {
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new(ManagedWorkflowAdmission.RateLimited24Hours, null);
        }

        var runId = Guid.NewGuid();
        var rowToAdd = new ManagedWorkflowRunRow
        {
            RunId = runId,
            UserHash = userHash,
            CaseHash = caseHash,
            Status = "running",
            StartedAtTicks = now,
            UpdatedAtTicks = now,
            RolesJson = JsonSerializer.Serialize(roles, Json),
        };
        db.ManagedWorkflowRuns.Add(rowToAdd);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(ManagedWorkflowAdmission.Started, Snapshot(rowToAdd));
    }

    public async Task<ManagedWorkflowRunSnapshot?> ReadAsync(
        Guid runId,
        string userId,
        string caseId,
        CancellationToken cancellationToken)
    {
        await using var db = new CaseStateDbContext(options);
        var row = await FindOwned(db, runId, userId, caseId).SingleOrDefaultAsync(cancellationToken);
        return row is null ? null : Snapshot(row);
    }

    public async Task<bool> UpdateRoleAsync(
        Guid runId,
        string userId,
        string caseId,
        string workload,
        string status,
        int? inputTokenEstimate,
        long? outputTokens,
        string? errorCode,
        DateTimeOffset updatedAt,
        CancellationToken cancellationToken)
    {
        ValidateRoleUpdate(workload, status, inputTokenEstimate, outputTokens, errorCode);
        await using var db = new CaseStateDbContext(options);
        var row = await FindOwned(db, runId, userId, caseId).SingleOrDefaultAsync(cancellationToken);
        if (row is null || row.Status != "running") return false;
        var roles = DeserializeRoles(row.RolesJson);
        var index = roles.FindIndex(role => role.Workload == workload);
        if (index < 0) return false;
        roles[index] = roles[index] with
        {
            Status = status,
            InputTokenEstimate = inputTokenEstimate ?? roles[index].InputTokenEstimate,
            OutputTokens = outputTokens ?? roles[index].OutputTokens,
            ErrorCode = errorCode,
        };
        row.RolesJson = JsonSerializer.Serialize(roles, Json);
        row.UpdatedAtTicks = updatedAt.UtcDateTime.Ticks;
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<bool> CompleteAsync(
        Guid runId,
        string userId,
        string caseId,
        string status,
        string? errorCode,
        DateTimeOffset completedAt,
        CancellationToken cancellationToken)
    {
        if (status is not ("completed" or "partial" or "failed" or "timed_out"))
            throw new ArgumentOutOfRangeException(nameof(status));
        ValidateCode(errorCode);
        await using var db = new CaseStateDbContext(options);
        var row = await FindOwned(db, runId, userId, caseId).SingleOrDefaultAsync(cancellationToken);
        if (row is null) return false;
        if (row.Status != "running")
        {
            if (status != "failed" || errorCode is not ("workflow_case_changed" or "workflow_session_changed")
                || row.Status is not ("completed" or "partial"))
                return false;
            row.Status = "failed";
            row.ErrorCode = errorCode;
            row.UpdatedAtTicks = completedAt.UtcDateTime.Ticks;
            row.CompletedAtTicks = completedAt.UtcDateTime.Ticks;
            row.RolesJson = FailAllRoles(row.RolesJson, errorCode);
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        row.Status = status;
        row.ErrorCode = errorCode;
        row.UpdatedAtTicks = completedAt.UtcDateTime.Ticks;
        row.CompletedAtTicks = completedAt.UtcDateTime.Ticks;
        if (errorCode is "workflow_case_changed" or "workflow_session_changed")
            row.RolesJson = FailAllRoles(row.RolesJson, errorCode);
        else if (status is "failed" or "timed_out")
            row.RolesJson = FailUnfinishedRoles(row.RolesJson, errorCode ?? status);
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    private static IQueryable<ManagedWorkflowRunRow> FindOwned(
        CaseStateDbContext db, Guid runId, string userId, string caseId)
    {
        var userHash = Hash(userId);
        var caseHash = Hash(caseId);
        return db.ManagedWorkflowRuns.Where(row =>
            row.RunId == runId && row.RunId != Guid.Empty && row.UserHash == userHash && row.CaseHash == caseHash);
    }

    internal static void ValidateStart(string userId, string caseId, IReadOnlyList<ManagedWorkflowRoleStatus> roles)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        ArgumentException.ThrowIfNullOrWhiteSpace(caseId);
        ArgumentNullException.ThrowIfNull(roles);
        if (roles.Count is < 1 or > ManagedWorkflowLimits.MaxRoles ||
            roles.Select(role => role.Workload).Distinct(StringComparer.Ordinal).Count() != roles.Count ||
            roles.Any(role => !ManagedAgentDefinitionCatalog.Roles.Any(candidate => candidate.Workload == role.Workload)
                || role.Status != "queued" || role.InputTokenEstimate is not null || role.OutputTokens is not null
                || role.ErrorCode is not null))
        {
            throw new ArgumentException("Managed workflow role metadata is invalid.", nameof(roles));
        }
    }

    internal static void ValidateRoleUpdate(
        string workload, string status, int? inputTokens, long? outputTokens, string? errorCode)
    {
        if (!ManagedAgentDefinitionCatalog.Roles.Any(role => role.Workload == workload))
            throw new ArgumentException("Unknown managed workflow role.", nameof(workload));
        if (status is not ("queued" or "running" or "completed" or "failed"))
            throw new ArgumentOutOfRangeException(nameof(status));
        if (inputTokens is < 0 || outputTokens is < 0 ||
            (inputTokens > ManagedWorkflowLimits.MaxInputTokensPerRole &&
             (status != "failed" || errorCode != "role_input_token_limit")))
            throw new ArgumentOutOfRangeException(nameof(inputTokens));
        ValidateCode(errorCode);
    }

    internal static void ValidateCode(string? code)
    {
        if (code is not null && !SafeCode.IsMatch(code))
            throw new ArgumentException("Managed workflow error code is invalid.", nameof(code));
    }

    private static List<ManagedWorkflowRoleStatus> DeserializeRoles(string value) =>
        JsonSerializer.Deserialize<List<ManagedWorkflowRoleStatus>>(value, Json)
        ?? throw new InvalidDataException("Managed workflow role metadata is invalid.");

    private static string FailUnfinishedRoles(string value, string errorCode) =>
        JsonSerializer.Serialize(DeserializeRoles(value).Select(role =>
            role.Status is "queued" or "running"
                ? role with { Status = "failed", ErrorCode = errorCode }
                : role), Json);

    private static string FailAllRoles(string value, string errorCode) =>
        JsonSerializer.Serialize(DeserializeRoles(value).Select(role =>
            role with { Status = "failed", ErrorCode = errorCode }), Json);

    private static ManagedWorkflowRunSnapshot Snapshot(ManagedWorkflowRunRow row) =>
        new(row.RunId, row.Status, At(row.StartedAtTicks), At(row.UpdatedAtTicks),
            row.CompletedAtTicks is long completed ? At(completed) : null, row.ErrorCode, DeserializeRoles(row.RolesJson));

    private static DateTimeOffset At(long ticks) => new(ticks, TimeSpan.Zero);
    private static byte[] Hash(string value) => SHA256.HashData(Encoding.UTF8.GetBytes(value));
}

public sealed class InMemoryManagedWorkflowRunStore : IManagedWorkflowRunStore
{
    private sealed record StoredRun(
        Guid RunId,
        string UserHash,
        string CaseHash,
        string Status,
        long StartedAtTicks,
        long UpdatedAtTicks,
        long? CompletedAtTicks,
        string? ErrorCode,
        IReadOnlyList<ManagedWorkflowRoleStatus> Roles);

    private readonly Lock _gate = new();
    private readonly List<StoredRun> _runs = [];

    public Task<ManagedWorkflowStartResult> TryStartAsync(
        string userId,
        string caseId,
        IReadOnlyList<ManagedWorkflowRoleStatus> roles,
        DateTimeOffset requestedAt,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        SqlManagedWorkflowRunStore.ValidateStart(userId, caseId, roles);
        var now = requestedAt.UtcDateTime.Ticks;
        var userHash = Hash(userId);
        var caseHash = Hash(caseId);
        lock (_gate)
        {
            for (var index = 0; index < _runs.Count; index++)
            {
                var run = _runs[index];
                if (run.UserHash != userHash || run.Status != "running" ||
                    run.StartedAtTicks > now - ManagedWorkflowLimits.MaxElapsed.Ticks) continue;
                var failedRoles = run.Roles.Select(role => role.Status is "queued" or "running"
                    ? role with { Status = "failed", ErrorCode = "workflow_deadline_exceeded" }
                    : role).ToArray();
                _runs[index] = run with
                {
                    Status = "failed",
                    ErrorCode = "workflow_deadline_exceeded",
                    UpdatedAtTicks = now,
                    CompletedAtTicks = now,
                    Roles = failedRoles,
                };
            }

            var userRuns = _runs.Where(run => run.UserHash == userHash).ToArray();
            if (userRuns.Any(run => run.Status == "running"))
                return Task.FromResult(new ManagedWorkflowStartResult(ManagedWorkflowAdmission.ActiveWorkflow, null));
            if (userRuns.Count(run => run.StartedAtTicks > now - ManagedWorkflowLimits.Rolling15Minutes.Ticks)
                >= ManagedWorkflowLimits.MaxStartsPer15Minutes)
                return Task.FromResult(new ManagedWorkflowStartResult(ManagedWorkflowAdmission.RateLimited15Minutes, null));
            if (userRuns.Count(run => run.StartedAtTicks > now - ManagedWorkflowLimits.Rolling24Hours.Ticks)
                >= ManagedWorkflowLimits.MaxStartsPer24Hours)
                return Task.FromResult(new ManagedWorkflowStartResult(ManagedWorkflowAdmission.RateLimited24Hours, null));

            var started = new StoredRun(Guid.NewGuid(), userHash, caseHash, "running", now, now, null, null, roles.ToArray());
            _runs.Add(started);
            return Task.FromResult(new ManagedWorkflowStartResult(ManagedWorkflowAdmission.Started, Snapshot(started)));
        }
    }

    public Task<ManagedWorkflowRunSnapshot?> ReadAsync(
        Guid runId, string userId, string caseId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var run = _runs.SingleOrDefault(candidate => candidate.RunId == runId
                && candidate.UserHash == Hash(userId) && candidate.CaseHash == Hash(caseId));
            return Task.FromResult(run is null ? null : Snapshot(run));
        }
    }

    public Task<bool> UpdateRoleAsync(
        Guid runId, string userId, string caseId, string workload, string status,
        int? inputTokenEstimate, long? outputTokens, string? errorCode, DateTimeOffset updatedAt,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        SqlManagedWorkflowRunStore.ValidateRoleUpdate(workload, status, inputTokenEstimate, outputTokens, errorCode);
        lock (_gate)
        {
            var index = FindOwned(runId, userId, caseId);
            if (index < 0 || _runs[index].Status != "running") return Task.FromResult(false);
            var run = _runs[index];
            var roles = run.Roles.ToArray();
            var roleIndex = Array.FindIndex(roles, role => role.Workload == workload);
            if (roleIndex < 0) return Task.FromResult(false);
            roles[roleIndex] = roles[roleIndex] with
            {
                Status = status,
                InputTokenEstimate = inputTokenEstimate ?? roles[roleIndex].InputTokenEstimate,
                OutputTokens = outputTokens ?? roles[roleIndex].OutputTokens,
                ErrorCode = errorCode,
            };
            _runs[index] = run with { Roles = roles, UpdatedAtTicks = updatedAt.UtcDateTime.Ticks };
            return Task.FromResult(true);
        }
    }

    public Task<bool> CompleteAsync(
        Guid runId, string userId, string caseId, string status, string? errorCode,
        DateTimeOffset completedAt, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (status is not ("completed" or "partial" or "failed" or "timed_out"))
            throw new ArgumentOutOfRangeException(nameof(status));
        SqlManagedWorkflowRunStore.ValidateCode(errorCode);
        lock (_gate)
        {
            var index = FindOwned(runId, userId, caseId);
            if (index < 0) return Task.FromResult(false);
            if (_runs[index].Status != "running")
            {
                if (status != "failed" || errorCode is not ("workflow_case_changed" or "workflow_session_changed")
                    || _runs[index].Status is not ("completed" or "partial"))
                    return Task.FromResult(false);
                var invalidated = _runs[index];
                _runs[index] = invalidated with
                {
                    Status = "failed",
                    ErrorCode = errorCode,
                    UpdatedAtTicks = completedAt.UtcDateTime.Ticks,
                    CompletedAtTicks = completedAt.UtcDateTime.Ticks,
                    Roles = invalidated.Roles.Select(role =>
                        role with { Status = "failed", ErrorCode = errorCode }).ToArray(),
                };
                return Task.FromResult(true);
            }
            var run = _runs[index];
            var roles = errorCode is "workflow_case_changed" or "workflow_session_changed"
                ? run.Roles.Select(role => role with { Status = "failed", ErrorCode = errorCode }).ToArray()
                : status is "failed" or "timed_out"
                ? run.Roles.Select(role => role.Status is "queued" or "running"
                    ? role with { Status = "failed", ErrorCode = errorCode ?? status }
                    : role).ToArray()
                : run.Roles;
            _runs[index] = run with
            {
                Status = status,
                ErrorCode = errorCode,
                UpdatedAtTicks = completedAt.UtcDateTime.Ticks,
                CompletedAtTicks = completedAt.UtcDateTime.Ticks,
                Roles = roles,
            };
            return Task.FromResult(true);
        }
    }

    private int FindOwned(Guid runId, string userId, string caseId) =>
        _runs.FindIndex(run => run.RunId == runId && run.UserHash == Hash(userId) && run.CaseHash == Hash(caseId));

    private static ManagedWorkflowRunSnapshot Snapshot(StoredRun run) =>
        new(run.RunId, run.Status, At(run.StartedAtTicks), At(run.UpdatedAtTicks),
            run.CompletedAtTicks is long completed ? At(completed) : null, run.ErrorCode, run.Roles.ToArray());

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static DateTimeOffset At(long ticks) => new(ticks, TimeSpan.Zero);
}

public static class ManagedWorkflowRunStoreRegistration
{
    public static IServiceCollection AddManagedWorkflowRunStore(
        this IServiceCollection services, IConfiguration configuration)
    {
        if (string.Equals(configuration["Persistence:CaseStateProvider"], "Sql", StringComparison.OrdinalIgnoreCase))
        {
            var connectionString = configuration.GetConnectionString("CaseState");
            if (string.IsNullOrWhiteSpace(connectionString))
                throw new InvalidOperationException("ConnectionStrings:CaseState is required when Persistence:CaseStateProvider is Sql.");
            CaseStateStoreRegistration.ValidateManagedIdentityConnectionString(connectionString);
            var options = new DbContextOptionsBuilder<CaseStateDbContext>().UseSqlServer(connectionString).Options;
            services.AddSingleton<IManagedWorkflowRunStore>(new SqlManagedWorkflowRunStore(options));
        }
        else
        {
            services.AddSingleton<IManagedWorkflowRunStore, InMemoryManagedWorkflowRunStore>();
        }

        return services;
    }
}
