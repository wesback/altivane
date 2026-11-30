using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AirlineDemo.Api.Diagnostics;
using AirlineDemo.Api.Evaluation;
using Azure.Core;
using Azure.Identity;

namespace AirlineDemo.Api.Foundry;

public sealed record ManagedAgentTarget(string Name, string Version, string ConfigurationId);

/// <summary>
/// Holds a validated stateless agent request ready for a single gateway submission.
/// </summary>
public sealed record ManagedAgentSubmission
{
    internal ManagedAgentSubmission(string workload, ManagedAgentTarget target, string serializedBody)
    {
        Workload = workload;
        Target = target;
        SerializedBody = serializedBody;
    }

    /// <summary>
    /// Gets the specialist workload bound to this request.
    /// </summary>
    public string Workload { get; }

    /// <summary>
    /// Gets the approved agent target bound to this request.
    /// </summary>
    public ManagedAgentTarget Target { get; }

    /// <summary>
    /// Gets the serialized request body validated before submission.
    /// </summary>
    public string SerializedBody { get; }
}

public sealed class ManagedProjectException(string code, bool uncertainWrite = false, bool retryableRead = false) : Exception(code)
{
    public string Code { get; } = code;
    public bool UncertainWrite { get; } = uncertainWrite;
    public bool RetryableRead { get; } = retryableRead;
}

public interface IManagedProjectClient
{
    ManagedAgentTarget Agent(string workload);

    /// <summary>
    /// Validates and serializes one bounded user message for a specialist agent.
    /// </summary>
    /// <param name="workload">The configured specialist workload.</param>
    /// <param name="input">The single user message to submit.</param>
    /// <param name="maxOutputTokens">The response token ceiling, from 1 through 1000.</param>
    /// <param name="callIdentity">A safe identifier used for gateway correlation.</param>
    /// <returns>A prepared request bound to the workload's current approved configuration.</returns>
    ManagedAgentSubmission PrepareStatelessResponse(string workload, JsonArray input, int maxOutputTokens, string callIdentity);

    /// <summary>
    /// Submits one prepared stateless request with no server-side thread state.
    /// </summary>
    /// <param name="submission">The previously validated request.</param>
    /// <param name="correlation">The gateway correlation headers for the call.</param>
    /// <param name="cancellationToken">The cancellation token for the request.</param>
    /// <returns>The gateway response object.</returns>
    Task<JsonObject> SubmitStatelessResponseAsync(ManagedAgentSubmission submission, GatewayCorrelation correlation, CancellationToken cancellationToken);

    /// <summary>
    /// Reads one previously created stateless response.
    /// </summary>
    Task<JsonObject> ReadResponseAsync(string workload, string id, GatewayCorrelation correlation, CancellationToken cancellationToken);
}

public sealed class ManagedProjectClient(IConfiguration configuration, IHttpClientFactory clients,
    Func<TokenCredential> credentialFactory) : IManagedProjectClient
{
    public const string HttpClientName = "managed-foundry";
    private const int MaxErrorBodyBytes = 65_536;
    private static readonly Regex Identifier = new("^[A-Za-z0-9_-]{1,128}\\z", RegexOptions.CultureInvariant);
    private static readonly Regex Digest = new("^[a-f0-9]{64}\\z", RegexOptions.CultureInvariant);
    private readonly Lazy<TokenCredential> _credential = new(credentialFactory);

    public ManagedAgentTarget Agent(string workload) => RequireAgent(configuration, workload);

    internal static ManagedAgentTarget RequireAgent(IConfiguration configuration, string workload)
    {
        if (!ManagedAgentDefinitionCatalog.Roles.Any(role => role.Workload == workload))
            throw new ManagedProjectException("managed_agent_unconfigured");
        var section = configuration.GetSection($"Foundry:Agents:{workload}");
        var target = new ManagedAgentTarget(section["Name"] ?? "", section["Version"] ?? "", section["ConfigurationId"] ?? "");
        if (!Regex.IsMatch(target.Name, "^[A-Za-z][A-Za-z0-9_-]{0,62}\\z", RegexOptions.CultureInvariant) ||
            !Regex.IsMatch(target.Version, "^[1-9][0-9]{0,9}\\z", RegexOptions.CultureInvariant) ||
            !Digest.IsMatch(target.ConfigurationId))
            throw new ManagedProjectException("managed_agent_unconfigured");
        return target;
    }

    public ManagedAgentSubmission PrepareStatelessResponse(
        string workload,
        JsonArray input,
        int maxOutputTokens,
        string callIdentity)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!ManagedAgentDefinitionCatalog.Roles.Any(role => role.Workload == workload) ||
            input.Count != 1 ||
            input[0] is not JsonObject message ||
            (string?)message["type"] != "message" ||
            (string?)message["role"] != "user" ||
            message["content"] is not JsonArray { Count: 1 } content ||
            content[0] is not JsonObject part ||
            (string?)part["type"] != "input_text" ||
            string.IsNullOrWhiteSpace((string?)part["text"]) ||
            string.IsNullOrWhiteSpace(callIdentity) || !Identifier.IsMatch(callIdentity) ||
            maxOutputTokens is < 1 or > 1000)
            throw new ManagedProjectException("managed_request_invalid");

        var target = Agent(workload);
        var body = new JsonObject
        {
            ["agent_reference"] = new JsonObject { ["type"] = "agent_reference", ["name"] = target.Name, ["version"] = target.Version },
            ["input"] = input.DeepClone(),
            ["max_output_tokens"] = maxOutputTokens,
            ["truncation"] = "disabled",
            ["background"] = false,
            ["stream"] = false,
            ["metadata"] = new JsonObject { ["submission_id"] = callIdentity },
        };
        return new ManagedAgentSubmission(workload, target, body.ToJsonString());
    }

    public Task<JsonObject> SubmitStatelessResponseAsync(
        ManagedAgentSubmission submission,
        GatewayCorrelation correlation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(submission);
        var target = Agent(submission.Workload);
        if (target != submission.Target)
            throw new ManagedProjectException("managed_agent_unconfigured");

        return SendAsync(submission.Workload, HttpMethod.Post, "responses", null, correlation, cancellationToken,
            "invoke_agent", serializedBody: submission.SerializedBody);
    }

    internal static Uri RequireEndpoint(IConfiguration configuration)
    {
        var project = configuration["Foundry:ProjectName"] ?? "";
        var gateway = configuration["Foundry:GatewayEndpoint"];
        var root = configuration["ModelGateway:Endpoint"];
        if (!Identifier.IsMatch(project) || !Uri.TryCreate(gateway, UriKind.Absolute, out var endpoint) ||
            !Uri.TryCreate(root, UriKind.Absolute, out var gatewayRoot) || endpoint.Scheme != "https" ||
            endpoint.UserInfo != "" || endpoint.Query != "" || endpoint.Fragment != "" ||
            endpoint.AbsolutePath.TrimEnd('/') != $"/foundry/projects/{project}" ||
            endpoint.Authority != gatewayRoot.Authority || gatewayRoot.Scheme != "https" ||
            endpoint.Host is "services.ai.azure.com" or "openai.azure.com" or "cognitiveservices.azure.com" ||
            endpoint.Host.EndsWith(".services.ai.azure.com", StringComparison.OrdinalIgnoreCase) ||
            endpoint.Host.EndsWith(".openai.azure.com", StringComparison.OrdinalIgnoreCase) ||
            endpoint.Host.EndsWith(".cognitiveservices.azure.com", StringComparison.OrdinalIgnoreCase))
            throw new ManagedProjectException("managed_agent_unconfigured");
        return endpoint;
    }

    private static string Id(string value)
    {
        if (!Identifier.IsMatch(value)) throw new ManagedProjectException("managed_request_invalid");
        return value;
    }

    public Task<JsonObject> ReadResponseAsync(string workload, string id, GatewayCorrelation correlation, CancellationToken cancellationToken) =>
        SendAsync(workload, HttpMethod.Get, $"responses/{Id(id)}", null, correlation, cancellationToken, "get_response", responseId: id);

    private async Task<JsonObject> SendAsync(string workload, HttpMethod method, string path, JsonObject? body,
        GatewayCorrelation correlation, CancellationToken cancellationToken, string operation,
        string? responseId = null, string? serializedBody = null)
    {
        var agent = Agent(workload);
        var endpoint = RequireEndpoint(configuration);
        ModelGatewayTokenomics.ValidateCorrelation(correlation);
        if (correlation.ModelConfiguration != agent.ConfigurationId) throw new ManagedProjectException("managed_agent_unconfigured");
        var started = Stopwatch.GetTimestamp();
        using var activity = TelemetryRedaction.StartManagedOperation(operation, agent, responseId);
        activity?.SetTag("http.request.method", method.Method);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var write = method != HttpMethod.Get;
        var dispatched = false;
        try
        {
            var token = await _credential.Value.GetTokenAsync(
                new TokenRequestContext([ModelGatewayTokenomics.TokenScope(configuration["ModelGateway:Audience"])]), deadline.Token);
            using var request = new HttpRequestMessage(method, endpoint.AbsoluteUri.TrimEnd('/') + "/openai/v1/" + path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
            string[] values = [correlation.Arm, correlation.Run, correlation.Package, correlation.Case,
                correlation.ModelConfiguration, correlation.SuiteVersion, correlation.CallIdentity];
            for (var i = 0; i < values.Length; i++) request.Headers.Add(GatewayCorrelationHeaders.HeaderNames[i], values[i]);
            if (serializedBody is not null)
                request.Content = new StringContent(serializedBody, Encoding.UTF8, "application/json");
            else if (body is not null)
                request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            dispatched = true;
            using var client = clients.CreateClient(HttpClientName);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            activity?.SetTag("http.response.status_code", (int)response.StatusCode);
            if (!response.IsSuccessStatusCode)
            {
                if (response.StatusCode == HttpStatusCode.BadRequest)
                {
                    var errorBody = await ReadBoundedBodyAsync(response.Content, deadline.Token);
                    if (IsContentFilterErrorBody(errorBody))
                        throw new ManagedProjectException("managed_content_filtered");
                }
                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                    throw new ManagedProjectException("model_unavailable");
                var transient = (int)response.StatusCode >= 500 || response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests;
                throw new ManagedProjectException("model_unavailable", write && transient, !write && transient);
            }
            var result = JsonNode.Parse(await response.Content.ReadAsStringAsync(deadline.Token),
                documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false }) as JsonObject
                ?? throw new JsonException();
            if (operation == "invoke_agent")
            {
                if (ServiceId(result["id"]) is { } createdResponse)
                {
                    activity?.SetTag("gen_ai.response.id", TelemetryRedaction.OpaqueReference(createdResponse));
                }
                if (result["usage"] is JsonObject usage)
                {
                    RecordUsage(usage, "input_tokens", "input", activity);
                    RecordUsage(usage, "output_tokens", "output", activity);
                }
            }
            return result;
        }
        catch (ManagedProjectException exception)
        {
            TelemetryRedaction.MarkManagedOperationFailed(activity, exception.Code);
            throw;
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or JsonException or AuthenticationFailedException)
        {
            TelemetryRedaction.MarkManagedOperationFailed(activity, "model_unavailable");
            throw new ManagedProjectException("model_unavailable", write && dispatched,
                !write && !cancellationToken.IsCancellationRequested && (exception is HttpRequestException or OperationCanceledException));
        }
        finally
        {
            TelemetryRedaction.RecordManagedOperationDuration(operation, Stopwatch.GetElapsedTime(started).TotalSeconds);
        }
    }

    private static async Task<string?> ReadBoundedBodyAsync(HttpContent content, CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken);
        var buffer = new byte[MaxErrorBodyBytes + 1];
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), cancellationToken);
            if (read == 0) break;
            total += read;
        }
        if (total == 0 || total > MaxErrorBodyBytes) return null;
        return Encoding.UTF8.GetString(buffer, 0, total);
    }

    internal static bool IsContentFilterErrorBody(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return false;
        try
        {
            using var document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 16 });
            if (document.RootElement.ValueKind != JsonValueKind.Object) return false;
            if (!TryGetPropertyIgnoreCase(document.RootElement, "error", out var error) || error.ValueKind != JsonValueKind.Object)
                return false;
            if (IsContentFilterCode(error) || HasFilteredResult(error)) return true;
            if (TryGetPropertyIgnoreCase(error, "innererror", out var inner) && inner.ValueKind == JsonValueKind.Object)
                return IsContentFilterCode(inner) || HasFilteredResult(inner);
            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool IsContentFilterCode(JsonElement container)
    {
        if (!TryGetPropertyIgnoreCase(container, "code", out var code) || code.ValueKind != JsonValueKind.String)
            return false;
        var text = code.GetString();
        return string.Equals(text, "content_filter", StringComparison.OrdinalIgnoreCase)
            || string.Equals(text, "ResponsibleAIPolicyViolation", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasFilteredResult(JsonElement container)
    {
        foreach (var propertyName in new[] { "content_filter_result", "content_filter_results" })
        {
            if (!TryGetPropertyIgnoreCase(container, propertyName, out var filterResult)
                || filterResult.ValueKind != JsonValueKind.Object)
                continue;
            foreach (var category in filterResult.EnumerateObject())
            {
                if (category.Value.ValueKind != JsonValueKind.Object) continue;
                if (TryGetPropertyIgnoreCase(category.Value, "filtered", out var filtered)
                    && filtered.ValueKind == JsonValueKind.True)
                    return true;
                if (string.Equals(category.Name, "jailbreak", StringComparison.OrdinalIgnoreCase)
                    && TryGetPropertyIgnoreCase(category.Value, "detected", out var detected)
                    && detected.ValueKind == JsonValueKind.True)
                    return true;
            }
        }
        return false;
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.TryGetProperty(name, out value)) return true;
        foreach (var property in obj.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static string? ServiceId(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) && Identifier.IsMatch(text) ? text : null;

    private static void RecordUsage(JsonObject usage, string property, string tokenType, Activity? activity)
    {
        if (usage[property] is JsonValue value && value.TryGetValue<long>(out var count) && count >= 0)
        {
            activity?.SetTag($"gen_ai.usage.{property}", count);
            TelemetryRedaction.RecordManagedTokenUsage(tokenType, count);
        }
    }
}

public static class ManagedFoundryRegistration
{
    public static IServiceCollection AddManagedFoundry(this IServiceCollection services)
    {
        services.AddHttpClient(ManagedProjectClient.HttpClientName, client => client.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(sp => sp.GetService<HttpMessageHandler>() ??
                new SocketsHttpHandler { AllowAutoRedirect = false });
        services.AddSingleton<IManagedProjectClient, ManagedProjectClient>();
        services.AddSingleton<ManagedRoleInvoker>();
        return services;
    }
}
