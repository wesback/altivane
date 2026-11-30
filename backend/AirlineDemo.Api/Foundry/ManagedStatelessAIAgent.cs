using System.Runtime.CompilerServices;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace AirlineDemo.Api.Foundry;

internal sealed class ManagedStatelessAIAgent : DelegatingAIAgent
{
    public ManagedStatelessAIAgent(string workload, Func<CancellationToken, Task<string>> invoke)
        : base(new ChatClientAgent(new StatelessChatClient(invoke), name: workload))
    {
    }

    private sealed class StatelessChatClient(
        Func<CancellationToken, Task<string>> invoke) : IChatClient
    {
        public ChatClientMetadata Metadata { get; } = new("managed-foundry-stateless");

        public async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(messages);
            if (options is not null &&
                (options.ConversationId is not null
                 || options.Tools is { Count: > 0 }
                 || options.ToolMode is not null
                 || options.ResponseFormat is not null
                 || options.AdditionalProperties is { Count: > 0 }))
                throw new ManagedProjectException("managed_agent_run_options_invalid");

            var result = await invoke(cancellationToken);
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, result));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var response = await GetResponseAsync(messages, options, cancellationToken);
            yield return new ChatResponseUpdate(ChatRole.Assistant, response.Text);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceKey is null && serviceType == typeof(ChatClientMetadata) ? Metadata : null;

        public void Dispose()
        {
        }
    }
}
