using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AirlineDemo.Api.Agents;
using AirlineDemo.Api.Diagnostics;
using AirlineDemo.Api.Evaluation;
using Azure.Core;
using Azure.Identity;

namespace AirlineDemo.Api.Foundry;

internal sealed record ManagedSupervisorResult(
    string Status,
    string? ProposedStep,
    string? ErrorCode,
    int? InputTokenEstimate,
    long? OutputTokens,
    string? Deployment,
    string? Model,
    string? ModelVersion,
    string? ModelConfiguration,
    string? CallIdentity);

internal interface IManagedSupervisorClient
{
    Task<ManagedSupervisorResult> ProposeNextStepAsync(
        string runId,
        string caseId,
        int sequence,
        IReadOnlyList<string> eligibleSteps,
        ManagedRoleRequestContext context,
        ManagedWorkflowTokenLedger tokenLedger,
        CancellationToken cancellationToken);
}

internal sealed class ManagedSupervisorClient(
    IConfiguration configuration,
    IHttpClientFactory clients,
    Func<TokenCredential> credentialFactory,
    IManagedRequestTokenizer tokenizer) : IManagedSupervisorClient
{
    public const string HttpClientName = "managed-supervisor";
    public const string ModelAlias = "runtime";
    public const string SupervisorVersion = "1";
    public const string MaxOutputTokensProperty = "max_output_tokens";
    private const string ReasoningEffort = "minimal";
    private const string SystemPrompt = "Choose exactly one next step from eligibleSteps. Return only a JSON object with one string property nextStep. Do not invent steps, change policy, approve decisions, or describe actions.";
    private static readonly JsonDocumentOptions ResponseOptions = new()
    {
        AllowDuplicateProperties = false,
        MaxDepth = 12,
    };
    private readonly Lazy<TokenCredential> _credential = new(credentialFactory);

    internal static string EvaluationConfigurationId =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{SupervisorVersion}\n{ModelAlias}\nreasoning.effort={ReasoningEffort}\n{MaxOutputTokensProperty}\n{ManagedWorkflowLimits.MaxOutputTokensPerRole}\n{SystemPrompt}\n")))
        .ToLowerInvariant();

    public async Task<ManagedSupervisorResult> ProposeNextStepAsync(
        string runId,
        string caseId,
        int sequence,
        IReadOnlyList<string> eligibleSteps,
        ManagedRoleRequestContext context,
        ManagedWorkflowTokenLedger tokenLedger,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(eligibleSteps);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(tokenLedger);
        if (eligibleSteps.Count is < 2 or > ManagedWorkflowLimits.MaxRoles
            || eligibleSteps.Distinct(StringComparer.Ordinal).Count() != eligibleSteps.Count
            || eligibleSteps.Any(step => !AgentOrchestrator.Order.Contains(step, StringComparer.Ordinal)))
            return Result("rejected", null, "supervisor_request_invalid");

        if (!TryConfiguration(out var endpoint, out var audience, out var deployment, out var model, out var modelVersion))
            return Result("not-configured", null, "supervisor_not_configured");

        var modelConfiguration = ConfigurationId(deployment, model, modelVersion);
        var callIdentity = $"call-{Guid.NewGuid():N}";
        var input = new JsonArray(
            new JsonObject
            {
                ["type"] = "message",
                ["role"] = "system",
                ["content"] = new JsonArray(new JsonObject
                {
                    ["type"] = "input_text",
                    ["text"] = SystemPrompt,
                }),
            },
            new JsonObject
            {
                ["type"] = "message",
                ["role"] = "user",
                ["content"] = new JsonArray(new JsonObject
                {
                    ["type"] = "input_text",
                    ["text"] = new JsonObject
                    {
                        ["runId"] = runId,
                        ["caseId"] = caseId,
                        ["eligibleSteps"] = new JsonArray(eligibleSteps
                            .Select(step => (JsonNode?)JsonValue.Create(step)).ToArray()),
                    }.ToJsonString(),
                }),
            });
        var body = new JsonObject
        {
            ["model"] = ModelAlias,
            ["input"] = input,
            ["reasoning"] = new JsonObject { ["effort"] = ReasoningEffort },
            [MaxOutputTokensProperty] = ManagedWorkflowLimits.MaxOutputTokensPerRole,
            ["store"] = false,
            ["tools"] = new JsonArray(),
        };
        var serializedBody = body.ToJsonString();
        int inputTokens;
        try
        {
            inputTokens = tokenizer.CountTokens(model, serializedBody);
        }
        catch (ManagedWorkflowException exception)
        {
            return Result("unavailable", null, exception.Code, model, deployment, modelVersion, modelConfiguration);
        }

        if (inputTokens > ManagedWorkflowLimits.MaxInputTokensPerRole)
            return Result("limit-reached", null, "role_input_token_limit", model, deployment, modelVersion, modelConfiguration,
                inputTokens, callIdentity);
        if (!tokenLedger.TryReserveCall(inputTokens, out var outputReservation, out var limitCode))
            return Result("limit-reached", null, limitCode, model, deployment, modelVersion, modelConfiguration,
                inputTokens, callIdentity);

        var correlation = new GatewayCorrelation("agentic-demo", $"run-{runId}", "return-supervisor", caseId,
            modelConfiguration, "supervisor-v1", callIdentity);
        try
        {
            ModelGatewayTokenomics.ValidateCorrelation(correlation);
        }
        catch (ArgumentException)
        {
            return Result("rejected", null, "workflow_correlation_invalid", model, deployment, modelVersion,
                modelConfiguration, inputTokens, callIdentity);
        }

        var started = Stopwatch.GetTimestamp();
        using var activity = TelemetryRedaction.StartManagedOperation(
            "invoke_supervisor", new ManagedAgentTarget("return-supervisor", SupervisorVersion, modelConfiguration));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            context.EnsureCurrent();
            var token = await _credential.Value.GetTokenAsync(
                new TokenRequestContext([ModelGatewayTokenomics.TokenScope(audience)]), deadline.Token);
            context.EnsureCurrent();
            using var request = new HttpRequestMessage(HttpMethod.Post,
                endpoint.AbsoluteUri.TrimEnd('/') + "/models/openai/v1/responses");
            request.Headers.Authorization = new("Bearer", token.Token);
            foreach (var (name, value) in CorrelationHeaders(correlation))
                request.Headers.Add(name, value);
            request.Content = new StringContent(serializedBody, Encoding.UTF8, "application/json");

            using var client = clients.CreateClient(HttpClientName);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            context.EnsureCurrent();
            activity?.SetTag("http.response.status_code", (int)response.StatusCode);
            if (!response.IsSuccessStatusCode)
                return Result("unavailable", null,
                    response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                        ? "supervisor_model_forbidden" : "supervisor_model_unavailable",
                    model, deployment, modelVersion, modelConfiguration, inputTokens, callIdentity);

            var responseText = await response.Content.ReadAsStringAsync(deadline.Token);
            context.EnsureCurrent();
            return ParseResponse(responseText, eligibleSteps, tokenLedger, outputReservation, model, deployment,
                modelVersion, modelConfiguration, inputTokens, callIdentity);
        }
        catch (ManagedWorkflowException exception)
        {
            return Result(exception.Code is "workflow_session_changed" or "workflow_case_changed" ? "stale" : "unavailable",
                null, exception.Code, model, deployment, modelVersion, modelConfiguration, inputTokens, callIdentity);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return Result("unavailable", null, "supervisor_deadline_exceeded", model, deployment, modelVersion,
                modelConfiguration, inputTokens, callIdentity);
        }
        catch (JsonException)
        {
            TelemetryRedaction.MarkManagedOperationFailed(activity, "supervisor_response_invalid");
            return Result("rejected", null, "supervisor_response_invalid", model, deployment, modelVersion,
                modelConfiguration, inputTokens, callIdentity);
        }
        catch (Exception exception) when (exception is HttpRequestException or AuthenticationFailedException)
        {
            TelemetryRedaction.MarkManagedOperationFailed(activity, "supervisor_model_unavailable");
            return Result("unavailable", null, "supervisor_model_unavailable", model, deployment, modelVersion,
                modelConfiguration, inputTokens, callIdentity);
        }
        finally
        {
            TelemetryRedaction.RecordManagedOperationDuration("invoke_supervisor", Stopwatch.GetElapsedTime(started).TotalSeconds);
        }
    }

    internal static IReadOnlyDictionary<string, string> CorrelationHeaders(GatewayCorrelation correlation) =>
        GatewayCorrelationHeaders.HeaderNames
            .Select((name, index) => new KeyValuePair<string, string>(name, CorrelationValues(correlation)[index]))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);

    internal static string ConfigurationId(string deployment, string model, string modelVersion) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{deployment}\n{model}\n{modelVersion}\n")))
            .ToLowerInvariant();

    private static string[] CorrelationValues(GatewayCorrelation correlation) =>
        [correlation.Arm, correlation.Run, correlation.Package, correlation.Case, correlation.ModelConfiguration,
            correlation.SuiteVersion, correlation.CallIdentity];

    private bool TryConfiguration(
        out Uri endpoint,
        out string audience,
        out string deployment,
        out string model,
        out string modelVersion)
    {
        endpoint = null!;
        audience = configuration["ModelGateway:Audience"] ?? ModelGatewayTokenomics.DefaultAudience;
        deployment = configuration["ModelGateway:DeploymentName"] ?? "";
        model = configuration["ModelGateway:Model"] ?? "";
        modelVersion = configuration["ModelGateway:ModelVersion"] ?? "";
        if (!string.Equals(deployment, "gateway-runtime/runtime", StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(model) || string.IsNullOrWhiteSpace(modelVersion))
            return false;
        try
        {
            endpoint = ModelGatewayTokenomics.RequirePrivateGatewayEndpoint(configuration["ModelGateway:Endpoint"]);
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static ManagedSupervisorResult ParseResponse(
        string responseText,
        IReadOnlyList<string> eligibleSteps,
        ManagedWorkflowTokenLedger tokenLedger,
        int outputReservation,
        string model,
        string deployment,
        string modelVersion,
        string modelConfiguration,
        int inputTokens,
        string callIdentity)
    {
        using var document = JsonDocument.Parse(responseText, ResponseOptions);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("status", out var status)
            || status.ValueKind != JsonValueKind.String
            || status.GetString() != "completed")
            return Result("rejected", null, "supervisor_response_incomplete", model, deployment, modelVersion,
                modelConfiguration, inputTokens, callIdentity);
        if (!root.TryGetProperty("usage", out var usage)
            || !ReadTokenCount(usage, "output_tokens", out var outputTokens))
            return Result("rejected", null, "supervisor_usage_unavailable", model, deployment, modelVersion,
                modelConfiguration, inputTokens, callIdentity);
        if (outputTokens > ManagedWorkflowLimits.MaxOutputTokensPerRole
            || !tokenLedger.CompleteCall(outputReservation, outputTokens))
            return Result("limit-reached", null, "workflow_output_token_limit", model, deployment, modelVersion,
                modelConfiguration, inputTokens, callIdentity, outputTokens);
        if (ContainsToolCall(root))
            return Result("rejected", null, "supervisor_tool_call", model, deployment, modelVersion,
                modelConfiguration, inputTokens, callIdentity, outputTokens);

        var text = ResponseText(root);
        if (text is null)
            return Result("rejected", null, "supervisor_response_invalid", model, deployment, modelVersion,
                modelConfiguration, inputTokens, callIdentity, outputTokens);
        using var proposal = JsonDocument.Parse(text, ResponseOptions);
        var proposalRoot = proposal.RootElement;
        if (proposalRoot.ValueKind != JsonValueKind.Object
            || proposalRoot.EnumerateObject().Count() != 1
            || !proposalRoot.TryGetProperty("nextStep", out var proposed)
            || proposed.ValueKind != JsonValueKind.String
            || !eligibleSteps.Contains(proposed.GetString(), StringComparer.Ordinal))
            return Result("rejected", null, "supervisor_proposal_invalid", model, deployment, modelVersion,
                modelConfiguration, inputTokens, callIdentity, outputTokens);

        return Result("validated", proposed.GetString(), null, model, deployment, modelVersion,
            modelConfiguration, inputTokens, callIdentity, outputTokens);
    }

    private static bool ContainsToolCall(JsonElement root)
    {
        if (!root.TryGetProperty("output", out var output) || output.ValueKind != JsonValueKind.Array)
            return false;
        return output.EnumerateArray().Any(item =>
            item.ValueKind == JsonValueKind.Object
            && item.TryGetProperty("type", out var type)
            && type.ValueKind == JsonValueKind.String
            && type.GetString() is { } itemType
            && itemType.EndsWith("_call", StringComparison.Ordinal));
    }

    private static string? ResponseText(JsonElement root)
    {
        if (root.TryGetProperty("output_text", out var outputText) && outputText.ValueKind == JsonValueKind.String)
            return outputText.GetString();
        if (!root.TryGetProperty("output", out var output) || output.ValueKind != JsonValueKind.Array)
            return null;
        var texts = output.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.Object
                && item.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String
                && type.GetString() == "message"
                && item.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
            .SelectMany(item => item.GetProperty("content").EnumerateArray())
            .Where(item => item.ValueKind == JsonValueKind.Object
                && item.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String
                && type.GetString() == "output_text"
                && item.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
            .Select(item => item.GetProperty("text").GetString())
            .ToArray();
        return texts.Length == 1 ? texts[0] : null;
    }

    private static bool ReadTokenCount(JsonElement usage, string name, out long tokens)
    {
        tokens = 0;
        return usage.ValueKind == JsonValueKind.Object
            && usage.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt64(out tokens)
            && tokens >= 0;
    }

    private static ManagedSupervisorResult Result(
        string status,
        string? proposedStep,
        string? errorCode,
        string? model = null,
        string? deployment = null,
        string? modelVersion = null,
        string? modelConfiguration = null,
        int? inputTokens = null,
        string? callIdentity = null,
        long? outputTokens = null) =>
        new(status, proposedStep, errorCode, inputTokens, outputTokens, deployment, model, modelVersion,
            modelConfiguration, callIdentity);
}

public static class ManagedSupervisorRegistration
{
    public static IServiceCollection AddManagedSupervisor(this IServiceCollection services)
    {
        services.AddHttpClient(ManagedSupervisorClient.HttpClientName, client => client.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(sp => sp.GetService<HttpMessageHandler>() ??
                new SocketsHttpHandler { AllowAutoRedirect = false });
        services.AddSingleton<IManagedSupervisorClient, ManagedSupervisorClient>();
        return services;
    }
}
