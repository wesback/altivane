namespace AirlineDemo.Api.Agents;

/// <summary>Metadata-only progress for a single client-correlated fleet request.</summary>
public sealed record AgentRunProgress(Guid RequestId, string CaseId, string Status, IReadOnlyList<AgentRoleProgress> Roles);

/// <summary>Progress of one specialist's rules and advisory step.</summary>
public sealed record AgentRoleProgress(string AgentId, string Status);

/// <summary>Keeps bounded, process-local progress snapshots without exposing mutable runs or evidence.</summary>
public sealed class AgentRunProgressStore(TimeProvider time)
{
    private const int Capacity = 128;
    private static readonly TimeSpan Retention = TimeSpan.FromMinutes(5);
    private readonly Dictionary<Guid, Entry> _entries = [];
    private readonly Lock _gate = new();

    private sealed class Entry(string caseId)
    {
        public string CaseId { get; } = caseId;
        public string Status { get; set; } = "queued";
        public Dictionary<string, string> Roles { get; } = AgentOrchestrator.Order.ToDictionary(id => id, _ => "queued", StringComparer.Ordinal);
        public DateTimeOffset? EndedAt { get; set; }
    }

    /// <summary>Returns false when capacity is full; rejects a duplicate correlation ID.</summary>
    public bool TryBegin(Guid requestId, string caseId)
    {
        lock (_gate)
        {
            Prune();
            if (_entries.ContainsKey(requestId)) throw new InvalidOperationException("Progress ID is already in use.");
            if (_entries.Count >= Capacity) return false;
            _entries.Add(requestId, new Entry(caseId));
            return true;
        }
    }

    public void Start(Guid requestId)
    {
        lock (_gate)
            if (_entries.TryGetValue(requestId, out var entry) && entry.EndedAt is null) entry.Status = "running";
    }

    public void UpdateRole(Guid requestId, string agentId, string status)
    {
        lock (_gate)
            if (_entries.TryGetValue(requestId, out var entry) && entry.EndedAt is null && entry.Roles.ContainsKey(agentId))
                entry.Roles[agentId] = status;
    }

    public void End(Guid requestId, string status)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(requestId, out var entry) || entry.EndedAt is not null) return;
            entry.Status = status;
            if (status is "failed" or "cancelled")
                foreach (var role in entry.Roles.Where(pair => pair.Value == "running").Select(pair => pair.Key).ToArray())
                    entry.Roles[role] = status;
            entry.EndedAt = time.GetUtcNow();
        }
    }

    /// <summary>Returns an immutable copy only for the matching case and request, or null when unavailable.</summary>
    public AgentRunProgress? Get(Guid requestId, string caseId)
    {
        lock (_gate)
        {
            Prune();
            return _entries.TryGetValue(requestId, out var entry) && entry.CaseId == caseId
                ? new(requestId, caseId, entry.Status, entry.Roles.Select(pair => new AgentRoleProgress(pair.Key, pair.Value)).ToArray())
                : null;
        }
    }

    private void Prune()
    {
        var cutoff = time.GetUtcNow() - Retention;
        foreach (var id in _entries.Where(pair => pair.Value.EndedAt is { } ended && ended <= cutoff).Select(pair => pair.Key).ToArray())
            _entries.Remove(id);
    }
}
