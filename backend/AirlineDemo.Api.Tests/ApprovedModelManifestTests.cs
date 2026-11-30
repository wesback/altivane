using AirlineDemo.Api.Investigation;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AirlineDemo.Api.Tests;

/// <summary>Covers M-18 (manifest gating of the configured runtime model).</summary>
public class ApprovedModelManifestTests
{
    private const string ApprovedJson = """
        {
          "manifestVersion": "2026.10.1",
          "approved": true,
          "arm": "investigation-live",
          "deploymentName": "fixture-deployment",
          "connectedModelName": "fixture-connection/deployment",
          "model": "fixture-model",
          "modelVersion": "2026-09-22",
          "apiVersion": "v1",
          "region": "swedencentral",
          "contentFilter": "demo-medium-high"
        }
        """;

    private static ApprovedModelManifest Approved() => ApprovedModelManifest.Parse(ApprovedJson);

    private static ApprovedModelManifest Approved(string field, JsonNode? value)
    {
        var node = JsonNode.Parse(ApprovedJson)!.AsObject();
        node[field] = value;
        return ApprovedModelManifest.Parse(node.ToJsonString());
    }

    private static string ShippedManifestPath()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "config", "model-manifest.json");
        return File.Exists(path)
            ? path
            : throw new FileNotFoundException("config/model-manifest.json was not copied beside the test binaries", path);
    }

    [Fact]
    public void Shipped_manifest_is_approved_candidate_and_usable()
    {
        var manifest = ApprovedModelManifest.Load(ShippedManifestPath());

        Assert.True(manifest.Approved);
        Assert.Equal("runtime", manifest.DeploymentName);
        Assert.Equal("gateway-runtime/runtime", manifest.ConnectedModelName);
        Assert.Equal("gpt-5", manifest.Model);
        Assert.Equal("2025-08-07", manifest.ModelVersion);
        var errors = manifest.Validate();
        Assert.Empty(errors);
        manifest.RequireUsable();
    }

    [Fact]
    public void Program_requires_manifest_usability_before_configuration_matching()
    {
        var program = File.ReadAllText(Path.Combine(
            SourceDirectory(), "..", "AirlineDemo.Api", "Program.cs"));

        Assert.Contains("ApprovedModelManifest.Load(approvedModelManifestPath).RequireUsable()", program);
    }

    [Fact]
    public void Approved_complete_manifest_is_usable()
    {
        var manifest = Approved();

        Assert.Empty(manifest.Validate());
        Assert.Same(manifest, manifest.RequireUsable());
    }

    [Theory]
    [InlineData("deploymentName", "sk-live-abc123def456")]
    [InlineData("model", "https://user:secret@example.test/model")]
    [InlineData("region", "east us 2;token=abc")]
    [InlineData("manifestVersion", "2026.10.1 Bearer xyz")]
    [InlineData("apiVersion", "myApiKeyValue")]
    [InlineData("deploymentName", "Qz7mR2pL9xVb4kTn8WcF")]
    [InlineData("connectedModelName", "https://gateway.example/runtime")]
    [InlineData("connectedModelName", "gateway-runtime/runtime/extra")]
    [InlineData("model", "fixture-model-0a1b2c3d4e5f6g7h8i9j")]
    [InlineData("modelVersion", "2026-99-99")]
    [InlineData("modelVersion", "2026-09-22-preview")]
    [InlineData("region", "janesmith")]
    [InlineData("region", "Jane Smith")]
    [InlineData("apiVersion", "2025-01-01-Jane")]
    public void Credential_or_non_identifier_values_are_refused(string field, string value)
    {
        var manifest = Approved(field, value);

        Assert.Contains($"{field} is not a plain identifier", manifest.Validate());
        Assert.Throws<ModelGateException>(() => manifest.RequireUsable());
    }

    [Theory]
    [InlineData("manifestVersion")]
    [InlineData("deploymentName")]
    [InlineData("connectedModelName")]
    [InlineData("model")]
    [InlineData("modelVersion")]
    [InlineData("apiVersion")]
    [InlineData("region")]
    [InlineData("contentFilter")]
    [InlineData("arm")]
    public void Missing_value_is_refused(string field)
    {
        var manifest = Approved(field, null);

        Assert.Contains($"{field} is missing", manifest.Validate());
        Assert.Throws<ModelGateException>(() => manifest.RequireUsable());
    }

    [Fact]
    public void Unapproved_manifest_is_refused_even_with_complete_values()
    {
        var manifest = Approved("approved", (JsonNode?)false);

        Assert.Contains("manifest is not approved", manifest.Validate());
        Assert.Throws<ModelGateException>(() => manifest.RequireUsable());
    }

    [Fact]
    public void Stub_value_is_refused_even_when_approved()
    {
        var manifest = Approved("model", "STUB-model");

        Assert.Contains("model is still a stub value", manifest.Validate());
        Assert.Throws<ModelGateException>(() => manifest.RequireUsable());
    }

    [Fact]
    public void Stub_manifest_version_is_refused_even_when_approved()
    {
        var manifest = Approved("manifestVersion", "STUB-1.0.0");

        Assert.Contains("manifestVersion is still a stub value", manifest.Validate());
        Assert.Throws<ModelGateException>(() => manifest.RequireUsable());
    }

    [Fact]
    public void Unsupported_arm_and_disabled_content_filter_are_refused()
    {
        Assert.Contains("arm 'shadow-run' is not supported", Approved("arm", "shadow-run").Validate());
        Assert.Contains("contentFilter must be 'demo-medium-high'",
            Approved("contentFilter", "disabled").Validate());
    }

    [Fact]
    public void Dated_api_version_is_refused()
    {
        var manifest = Approved("apiVersion", "2024-10-21");

        Assert.Contains("apiVersion is not a plain identifier", manifest.Validate());
        Assert.Throws<ModelGateException>(() => manifest.RequireUsable());
    }

    [Fact]
    public void Approved_manifest_requires_exact_configured_model_settings()
    {
        var manifest = Approved();

        manifest.RequireConfigurationMatches(
            "fixture-deployment", "fixture-connection/deployment", "fixture-model", "2026-09-22");
        Assert.Throws<ModelGateException>(() =>
            manifest.RequireConfigurationMatches(
                "other-deployment", "fixture-connection/deployment", "fixture-model", "2026-09-22"));
        Assert.Throws<ModelGateException>(() =>
            manifest.RequireConfigurationMatches(
                "fixture-deployment", "fixture-connection/deployment", "other-model", "2026-09-22"));
        Assert.Throws<ModelGateException>(() =>
            manifest.RequireConfigurationMatches(
                "fixture-deployment", "fixture-connection/deployment", "fixture-model", "2026-09-23"));
        Assert.Throws<ModelGateException>(() =>
            manifest.RequireConfigurationMatches(
                "fixture-deployment", "fixture-connection/deployment", "fixture-model", null));
        Assert.Throws<ModelGateException>(() =>
            manifest.RequireConfigurationMatches(
                "fixture-deployment", "other-connection/deployment", "fixture-model", "2026-09-22"));
    }

    [Fact]
    public void Unapproved_manifest_does_not_require_deployment_settings()
    {
        Approved("approved", (JsonNode?)false)
            .RequireConfigurationMatches(null, null, null, null);
    }

    [Fact]
    public void Invalid_json_is_refused_explicitly()
    {
        Assert.Throws<ModelGateException>(() => ApprovedModelManifest.Parse("{ not json"));
    }

    [Fact]
    public void Empty_manifest_document_is_refused_explicitly()
    {
        Assert.Throws<ModelGateException>(() => ApprovedModelManifest.Parse("null"));
    }

    [Theory]
    [InlineData("model", "STUB-model")]
    [InlineData("arm", "shadow-run")]
    [InlineData("contentFilter", "disabled")]
    [InlineData("approved", false)]
    [InlineData("deploymentName", null)]
    public void Every_unusable_manifest_is_refused(string field, object? value)
    {
        var manifest = Approved(field, value is null ? null : JsonValue.Create(value));

        Assert.NotEmpty(manifest.Validate());
        Assert.Throws<ModelGateException>(() => manifest.RequireUsable());
    }

    [Fact]
    public void Region_is_fixed_to_sweden_central()
    {
        Assert.Empty(Approved().Validate());

        foreach (var region in new[]
        {
            "eastus2", "northeurope", "westeurope", "southcentralus", "eastus", "westus", "westus2", "westus3",
            "centralus", "uksouth", "ukwest", "", " ", "SwedenCentral", "swedencentral ", "unknown-region-1"
        })
        {
            Assert.NotEmpty(Approved("region", region).Validate());
        }
    }

    [Fact]
    public void Shipped_manifest_matches_approved_candidate_values()
    {
        var manifest = ApprovedModelManifest.Load(ShippedManifestPath());

        Assert.True(manifest.Approved);
        Assert.Equal("investigation-live", manifest.Arm);
        Assert.Equal("runtime", manifest.DeploymentName);
        Assert.Equal("gateway-runtime/runtime", manifest.ConnectedModelName);
        Assert.Equal("gpt-5", manifest.Model);
        Assert.Equal("2025-08-07", manifest.ModelVersion);
        Assert.Equal("v1", manifest.ApiVersion);
        Assert.Equal("swedencentral", manifest.Region);
        Assert.Equal("demo-medium-high", manifest.ContentFilter);
        Assert.Empty(manifest.Validate());
    }

    private static string SourceDirectory([CallerFilePath] string path = "") =>
        Path.GetDirectoryName(path)!;
}
