namespace AirlineDemo.Api.Auth;

public sealed class PasscodeThrottle(TimeProvider time)
{
    public const int MaxFailures = 5;
    public const int MaxTrackedSources = 1_024;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(15);

    private readonly Dictionary<string, (int Failures, DateTimeOffset WindowStart)> _failures = [];
    private readonly Lock _gate = new();

    public bool IsLocked(string source)
    {
        lock (_gate)
        {
            var now = time.GetUtcNow();
            PurgeExpired(now);
            if (!_failures.TryGetValue(source, out var state))
                return _failures.Count >= MaxTrackedSources;

            return state.Failures >= MaxFailures;
        }
    }

    public void RecordFailure(string source)
    {
        lock (_gate)
        {
            var now = time.GetUtcNow();
            PurgeExpired(now);
            if (_failures.TryGetValue(source, out var state))
            {
                _failures[source] = (state.Failures + 1, state.WindowStart);
                return;
            }
            if (_failures.Count < MaxTrackedSources) _failures[source] = (1, now);
        }
    }

    public void Reset(string source)
    {
        lock (_gate) _failures.Remove(source);
    }

    private void PurgeExpired(DateTimeOffset now)
    {
        foreach (var key in _failures
            .Where(item => now - item.Value.WindowStart >= Window)
            .Select(item => item.Key)
            .ToArray())
            _failures.Remove(key);
    }
}
