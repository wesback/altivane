using AirlineDemo.Api.Agents;

namespace AirlineDemo.Api.Tests;

public sealed class AgentRunStoreTests
{
    [Fact]
    public async Task Latest_returns_isolated_collection_snapshots_during_concurrent_updates()
    {
        var store = new AgentRunStore();
        var run = new AgentRun
        {
            RunId = "run-1",
            CaseId = "case-1",
            Aircraft = "SYN-CP-A-REG",
            Lessee = "Synthetic lessee",
            Trigger = "test",
            StartedAt = DateTimeOffset.UtcNow,
            AsOfDate = DateOnly.FromDateTime(DateTime.UtcNow),
            WatchlistVersion = 1,
        };
        run.Steps.Add(new AgentStep(1, "supervisor", "start", "Started"));
        var saved = store.Save(run);
        Assert.NotSame(run, saved);

        run.Steps.Add(new AgentStep(2, "records-digitisation", "external-mutation", "Must not leak"));
        var initial = store.Latest("case-1");
        Assert.NotNull(initial);
        Assert.DoesNotContain(initial.Steps, step => step.Kind == "external-mutation");

        var writer = Task.Run(() =>
        {
            for (var index = 0; index < 500; index++)
            {
                var sequence = index + 2;
                store.UpdateAction("case-1", current =>
                {
                    current.Steps.Add(new AgentStep(sequence, "writer", "progress", "Updated"));
                    return 0;
                });
            }
        }, TestContext.Current.CancellationToken);
        var readers = Enumerable.Range(0, 4).Select(reader => Task.Run(() =>
        {
            for (var index = 0; index < 500; index++)
            {
                var snapshot = store.Latest("case-1");
                Assert.NotNull(snapshot);
                _ = snapshot.Steps.ToArray();
                snapshot.Steps.Clear();
            }
        }, TestContext.Current.CancellationToken));

        await Task.WhenAll(readers.Append(writer));
        Assert.Equal(501, store.Latest("case-1")!.Steps.Count);
    }
}
