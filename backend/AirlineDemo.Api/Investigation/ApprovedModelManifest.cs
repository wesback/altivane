using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Globalization;
using AirlineDemo.Api.Diagnostics;
using Microsoft.Extensions.Logging;

namespace AirlineDemo.Api.Investigation;

public sealed class ModelGateException(string message) : Exception(message);

/// <summary>
/// Non-secret, versioned model configuration. Ships with STUB values and approved=false, so it is refused until a
/// reviewer replaces every value and sets approved=true. No deployment identifiers or credentials are guessed.
/// </summary>
public sealed record ApprovedModelManifest(
    string? ManifestVersion,
    bool Approved,
    string? Arm,
    string? DeploymentName,
    string? ConnectedModelName,
    string? Model,
    string? ModelVersion,
    string? ApiVersion,
    string? Region,
    string? ContentFilter)
{
    public const string StubMarker = "STUB";
    public const string LiveArm = "investigation-live";
    public const string RequiredContentFilter = "demo-medium-high";

    private static readonly string[] SupportedArms = [LiveArm];

    private static readonly Regex PlainIdentifierPattern =
        new(@"^[A-Za-z0-9][A-Za-z0-9._\-]{0,63}\z", RegexOptions.Compiled);

    // Per-field shapes. Values are copied into every trace, so each field accepts only its own narrow format.
    private static readonly Regex ManifestVersionPattern =
        new(@"^\d{1,4}\.\d{1,4}\.\d{1,4}\z", RegexOptions.Compiled);

    private static readonly Regex DeploymentNamePattern =
        new(@"^[A-Za-z0-9][A-Za-z0-9\-]{0,63}(\.[0-9][A-Za-z0-9\-]{0,15})?\z", RegexOptions.Compiled);

    private static readonly Regex ConnectedModelNamePattern =
        new(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}/[A-Za-z0-9][A-Za-z0-9._-]{0,63}\z", RegexOptions.Compiled);

    private static readonly Regex ApiVersionPattern =
        new(@"^v1\z", RegexOptions.Compiled);

    private static readonly Regex ModelVersionPattern =
        new(@"^\d{4}-\d{2}-\d{2}\z", RegexOptions.Compiled);

    // The approved model manifest accepts only Sweden Central as the model region.
    private static readonly Regex RegionPattern =
        new(@"^swedencentral\z", RegexOptions.Compiled);

    // Credential shapes and markers, including SAS query parameters, AWS/GitHub/Slack/JWT prefixes.
    private static readonly Regex CredentialHintPattern =
        new(@"(?i)(secret|token|passw|pwd|bearer|key|cred|auth|sig=|sv=|sas=|sk-|akia|ghp_|xox|eyj)", RegexOptions.Compiled);

    // A 20+ character letter-and-digit run looks like a generated key, even without a credential marker.
    private static readonly Regex RandomLookingRunPattern =
        new(@"(?=[A-Za-z0-9]*\d)(?=[A-Za-z0-9]*[A-Za-z])[A-Za-z0-9]{20,}", RegexOptions.Compiled);

    private static bool HasValidFormat(Regex format, string value) =>
        format.IsMatch(value) && !CredentialHintPattern.IsMatch(value) && !RandomLookingRunPattern.IsMatch(value);

    public static ApprovedModelManifest Parse(string json)
    {
        try
        {
            var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            return JsonSerializer.Deserialize<ApprovedModelManifest>(json, options)
                ?? throw new ModelGateException("model manifest is empty");
        }
        catch (JsonException ex)
        {
            throw new ModelGateException($"model manifest is not valid JSON: {ex.Message}");
        }
    }

    public static ApprovedModelManifest Load(string path) => Parse(File.ReadAllText(path));

    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(ManifestVersion))
        {
            errors.Add("manifestVersion is missing");
        }
        else if (ManifestVersion.Contains(StubMarker, StringComparison.OrdinalIgnoreCase))
        {
            errors.Add("manifestVersion is still a stub value");
        }
        else if (!HasValidFormat(ManifestVersionPattern, ManifestVersion))
        {
            errors.Add("manifestVersion is not a plain identifier");
        }

        if (!Approved)
        {
            errors.Add("manifest is not approved");
        }

        foreach (var (name, value, format) in Values())
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                errors.Add($"{name} is missing");
            }
            else if (value.Contains(StubMarker, StringComparison.OrdinalIgnoreCase))
            {
                errors.Add($"{name} is still a stub value");
            }
            else if (!HasValidFormat(format, value) ||
                     (name == "modelVersion" &&
                      !DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)))
            {
                // Values are copied into every trace, so each must match its field's format (no secrets, names, URLs, or spaces).
                errors.Add($"{name} is not a plain identifier");
            }
        }

        if (!string.IsNullOrWhiteSpace(Arm) && !SupportedArms.Contains(Arm))
        {
            errors.Add($"arm '{Arm}' is not supported");
        }

        if (!string.IsNullOrWhiteSpace(ContentFilter) && ContentFilter != RequiredContentFilter)
        {
            errors.Add($"contentFilter must be '{RequiredContentFilter}'");
        }

        return errors;
    }

    /// <summary>Returns this manifest when usable; otherwise throws, listing every refusal reason.</summary>
    public ApprovedModelManifest RequireUsable()
    {
        var errors = Validate();
        if (errors.Count > 0)
        {
            throw new ModelGateException("model manifest refused: " + string.Join("; ", errors));
        }

        return this;
    }

    public void RequireConfigurationMatches(
        string? deploymentName,
        string? connectedModelName,
        string? model,
        string? modelVersion)
    {
        if (!Approved)
        {
            return;
        }

        RequireUsable();
        if (!string.Equals(DeploymentName, deploymentName, StringComparison.Ordinal) ||
            !string.Equals(ConnectedModelName, connectedModelName, StringComparison.Ordinal) ||
            !string.Equals(Model, model, StringComparison.Ordinal) ||
            !string.Equals(ModelVersion, modelVersion, StringComparison.Ordinal))
        {
            throw new ModelGateException("model manifest does not match the configured model deployment");
        }
    }

    private IEnumerable<(string Name, string? Value, Regex Format)> Values() =>
    [
        ("arm", Arm, PlainIdentifierPattern),
        ("deploymentName", DeploymentName, DeploymentNamePattern),
        ("connectedModelName", ConnectedModelName, ConnectedModelNamePattern),
        ("model", Model, DeploymentNamePattern),
        ("modelVersion", ModelVersion, ModelVersionPattern),
        ("apiVersion", ApiVersion, ApiVersionPattern),
        ("region", Region, RegionPattern),
        ("contentFilter", ContentFilter, PlainIdentifierPattern),
    ];
}
