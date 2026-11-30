namespace AirlineDemo.Api.Admission;

/// <summary>A refused admission, recorded so a rejected request leaves an explicit trace of the limit that stopped it.</summary>
public sealed record AdmissionEvent(DateTimeOffset At, string Kind, string Subject, string Error);

/// <summary>
/// A per-user rolling package submission rate. Rejections are recorded and never create admission state.
/// </summary>
public sealed class WorkloadAdmissionLimits(TimeProvider time)
{
    public const int PackageAttemptsPerWindow = 10;
    public static readonly TimeSpan PackageWindow = TimeSpan.FromSeconds(60);
    public const string PackageKind = "package-rate-limit";
    public const string PackageLimitError = "package submission limit exceeded";
    // Only the most recent refusals are kept, so repeated refusals cannot grow memory without bound.
    public const int MaxRecordedEvents = 256;

    private readonly object _gate = new();
    private readonly Dictionary<string, Queue<DateTimeOffset>> _admittedPackages = new(StringComparer.Ordinal);
    private readonly Queue<AdmissionEvent> _events = new();

    public IReadOnlyList<AdmissionEvent> Events
    {
        get
        {
            lock (_gate)
            {
                return _events.ToArray();
            }
        }
    }

    /// <summary>Admits one package submission for a user; only admitted attempts count toward the rolling window.</summary>
    public bool TryAdmitPackage(string userId)
    {
        lock (_gate)
        {
            var now = time.GetUtcNow();
            RemoveExpiredPackageAttempts(now);
            if (!_admittedPackages.TryGetValue(userId, out var admitted))
            {
                admitted = new Queue<DateTimeOffset>();
                _admittedPackages[userId] = admitted;
            }

            if (admitted.Count >= PackageAttemptsPerWindow)
            {
                Record(new AdmissionEvent(now, PackageKind, userId, PackageLimitError));
                return false;
            }

            admitted.Enqueue(now);
            return true;
        }
    }

    private void RemoveExpiredPackageAttempts(DateTimeOffset now)
    {
        List<string>? expiredUsers = null;
        foreach (var (userId, admitted) in _admittedPackages)
        {
            while (admitted.Count > 0 && admitted.Peek() <= now - PackageWindow)
            {
                admitted.Dequeue();
            }

            if (admitted.Count == 0)
            {
                (expiredUsers ??= []).Add(userId);
            }
        }

        if (expiredUsers is null) return;
        foreach (var userId in expiredUsers)
        {
            _admittedPackages.Remove(userId);
        }
    }

    private void Record(AdmissionEvent refusal)
    {
        if (_events.Count == MaxRecordedEvents) _events.Dequeue();
        _events.Enqueue(refusal);
    }

}
