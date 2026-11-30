using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using AirlineDemo.Api.Evaluation;
using AirlineDemo.Api.Foundry;

namespace AirlineDemo.Api.Tests;

internal static class ManagedFoundryTestDoubles
{
    internal sealed class RejectingProjectClient : IManagedProjectClient
    {
        private const string ConfigurationId = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

        public ConcurrentQueue<string> ResponseWorkloads { get; } = new();
        public ConcurrentQueue<ManagedAgentTarget> AgentTargets { get; } = new();

        public ManagedAgentTarget Agent(string workload)
        {
            AgentTargets.Enqueue(new ManagedAgentTarget("test-agent", "1", ConfigurationId));
            throw UnexpectedCall();
        }

        public ManagedAgentSubmission PrepareStatelessResponse(string workload, JsonArray input, int maxOutputTokens, string callIdentity)
        {
            ResponseWorkloads.Enqueue(workload);
            throw UnexpectedCall();
        }

        public Task<JsonObject> SubmitStatelessResponseAsync(
            ManagedAgentSubmission submission, GatewayCorrelation correlation, CancellationToken cancellationToken) =>
            throw UnexpectedCall();

        public Task<JsonObject> ReadResponseAsync(
            string workload, string id, GatewayCorrelation correlation, CancellationToken cancellationToken) =>
            throw UnexpectedCall();

        private static InvalidOperationException UnexpectedCall() =>
            new("An unexpected managed project-client call was made.");
    }
}
