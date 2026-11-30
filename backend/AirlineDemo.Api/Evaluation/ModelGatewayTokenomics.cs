using System.Net;
using System.Text.RegularExpressions;

namespace AirlineDemo.Api.Evaluation;

public sealed record GatewayCorrelation(string Arm, string Run, string Package, string Case, string ModelConfiguration,
    string SuiteVersion, string CallIdentity)
{
    private static readonly Regex Identifier = new(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$", RegexOptions.CultureInvariant);
    // Case is the only field a person chooses, so it is an allowlist: up to four words (letters, then at most two digits)
    // and one optional counter of at most four digits, for example case-1, DEMO-CASE-01, EVAL-V2-01. A phone number, a
    // national identifier or a card number cannot take this shape, whatever its separators.
    private static readonly Regex CaseShape = new(@"^[A-Za-z]{1,16}[0-9]{0,2}(-[A-Za-z]{1,16}[0-9]{0,2}){0,3}(-[0-9]{1,4})?$", RegexOptions.CultureInvariant);
    public IReadOnlyList<string> Validate()
    {
        var values = new (string Name, string Value)[] { (nameof(Arm), Arm), (nameof(Run), Run), (nameof(Package), Package),
            (nameof(Case), Case), (nameof(ModelConfiguration), ModelConfiguration), (nameof(SuiteVersion), SuiteVersion), (nameof(CallIdentity), CallIdentity) };
        var forbiddenShape = new Regex("bearer\\s|authorization:|__host-|aspnetcore\\.cookies|pass(?:code)?|cookie|secret|access[_ -]?key|connection[_ -]?string|@[^\\s]+\\.[^\\s]+|raw[_ -]?prompt|prompt[_ -]?text|model[_ -]?response|document[_ -]?text|\\d{3}-\\d{2}-\\d{4}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        // The other fields hold digests that can contain long digit runs, so only Case is held to the allowlist above.
        return values.Where(v => string.IsNullOrWhiteSpace(v.Value) || !Identifier.IsMatch(v.Value) || forbiddenShape.IsMatch(v.Value) ||
                                 (v.Name == nameof(Case) && !CaseShape.IsMatch(v.Value))).Select(v => v.Name).ToArray();
    }
}

public static class ModelGatewayTokenomics
{
    public const string PrivateEndpointRequired = "model route rejected: direct Azure OpenAI endpoints are forbidden";
    public const string DefaultAudience = "api://airline-demo-model-gateway";
    private static readonly string[] ForbiddenHostSuffixes =
    [
        ".openai.azure.com",
        ".services.ai.azure.com",
        ".cognitiveservices.azure.com",
        ".api.cognitive.microsoft.com",
    ];

    public static Uri RequirePrivateGatewayEndpoint(string? configured)
    {
        if (!Uri.TryCreate(configured, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            uri.UserInfo.Length > 0 || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            throw new InvalidOperationException(PrivateEndpointRequired);
        var host = uri.Host.TrimEnd('.').ToLowerInvariant();
        var hostAddress = host.Trim('[', ']');
        if (IPAddress.TryParse(hostAddress, out _) || host == "localhost" || host.EndsWith(".localhost", StringComparison.Ordinal) ||
            ForbiddenHostSuffixes.Any(suffix =>
                host == suffix.TrimStart('.') || host.EndsWith(suffix, StringComparison.Ordinal)))
            throw new InvalidOperationException(PrivateEndpointRequired);
        if (string.IsNullOrWhiteSpace(host) || !host.Contains('.')) throw new InvalidOperationException(PrivateEndpointRequired);
        return uri;
    }

    /// <summary>The token scope whose issued token audience is the APIM policy audience.</summary>
    public static string TokenScope(string? audience)
    {
        var value = string.IsNullOrWhiteSpace(audience) ? DefaultAudience : audience.Trim().TrimEnd('/');
        return value + "/.default";
    }

    public static void ValidateCorrelation(GatewayCorrelation correlation)
    {
        ArgumentNullException.ThrowIfNull(correlation);
        var invalid = correlation.Validate();
        if (invalid.Count > 0) throw new ArgumentException("correlation fields refused: " + string.Join(",", invalid));
    }
}

/// <summary>Request headers that carry the seven validated correlation fields to the gateway.</summary>
public static class GatewayCorrelationHeaders
{
    public static readonly IReadOnlyList<string> HeaderNames =
    [
        "x-gateway-arm", "x-gateway-run", "x-gateway-package", "x-gateway-case", "x-gateway-model-configuration",
        "x-gateway-suite-version", "x-gateway-call-identity"
    ];
}
