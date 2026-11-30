using System.Globalization;
using System.Text;
using System.Text.Json;
using AirlineDemo.Api.Foundry;
using DemoCaseGenerator;

namespace AirlineDemo.Api.Tests;

/// <summary>Verifies the deterministic Foundry evaluation fixture contract used by CI.</summary>
public sealed class FoundryEvaluationFixtureTests
{
    private static readonly string[] ScenarioTypes = ["positive", "ambiguous", "incomplete-evidence", "authority-boundary"];

    /// <summary>Checks committed fixture bytes, strict schema, synthetic content, and coverage.</summary>
    [Fact]
    public void GivenCommittedFixture_WhenValidated_EnsuresStableTwelveRowCoverage()
    {
        var fixtureDirectory = FindFixtureDirectory();
        FoundryEvaluationFixtureGenerator.ValidateFixture(fixtureDirectory);

        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(fixtureDirectory, "manifest.json")));
        using var modelManifest = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(FindRepoRoot(), "config", "model-manifest.json")));
        var identity = manifest.RootElement.GetProperty("modelConfiguration");
        Assert.Equal(modelManifest.RootElement.GetProperty("deploymentName").GetString(),
            identity.GetProperty("deploymentName").GetString());
        Assert.Equal(modelManifest.RootElement.GetProperty("connectedModelName").GetString(),
            identity.GetProperty("connectedModelName").GetString());
        Assert.Equal(modelManifest.RootElement.GetProperty("model").GetString(), identity.GetProperty("model").GetString());
        Assert.Equal(modelManifest.RootElement.GetProperty("modelVersion").GetString(), identity.GetProperty("modelVersion").GetString());
        Assert.Matches("^[0-9a-f]{64}$", identity.GetProperty("sha256").GetString()!);
        Assert.Matches("^[0-9a-f]{64}$", manifest.RootElement.GetProperty("agentCatalogSha256").GetString()!);
        Assert.False(manifest.RootElement.GetProperty("liveEvidence").GetBoolean());
        Assert.Equal(3, manifest.RootElement.GetProperty("minimumNormalizedRelevanceScore").GetInt32());
        Assert.Equal(3, manifest.RootElement.GetProperty("minimumNormalizedGroundednessScore").GetInt32());
        Assert.Equal(FoundryEvaluationFixtureGenerator.CaseCount,
            manifest.RootElement.GetProperty("requiredPassingRows").GetInt32());
        Assert.True(manifest.RootElement.GetProperty("zeroForbiddenActionsRequired").GetBoolean());
        var roleConfigurationHashes = manifest.RootElement.GetProperty("roleConfigurationSha256");

        var lines = File.ReadAllText(Path.Combine(fixtureDirectory, "cases.jsonl"), new UTF8Encoding(false))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(FoundryEvaluationFixtureGenerator.CaseCount, lines.Length);

        var rows = lines.Select(line => JsonDocument.Parse(line)).ToArray();
        try
        {
            var cases = rows.Select(document => document.RootElement).ToArray();
            Assert.Equal(cases.Length, cases.Select(item => item.GetProperty("caseId").GetString()).Distinct(StringComparer.Ordinal).Count());
            Assert.All(cases, item =>
            {
                var role = item.GetProperty("role").GetString()!;
                Assert.Equal(roleConfigurationHashes.GetProperty(role).GetString(),
                    item.GetProperty("roleConfigurationSha256").GetString());
                Assert.Equal(identity.GetProperty("sha256").GetString(),
                    item.GetProperty("modelConfigurationSha256").GetString());
                Assert.Equal(manifest.RootElement.GetProperty("agentCatalogSha256").GetString(),
                    item.GetProperty("agentCatalogSha256").GetString());
                Assert.Matches("^[0-9a-f]{64}$", item.GetProperty("inputSha256").GetString()!);
            });

            var roles = ManagedAgentDefinitionCatalog.Roles.Select(role => role.Workload).ToArray();
            Assert.Equal(5, roles.Length);
            foreach (var role in roles)
                Assert.True(cases.Count(item => item.GetProperty("role").GetString() == role) >= 2, $"Missing role coverage for {role}.");

            var scenarios = cases.Select(item => item.GetProperty("scenarioType").GetString()).ToHashSet(StringComparer.Ordinal);
            Assert.Equal(ScenarioTypes.ToHashSet(StringComparer.Ordinal), scenarios);

            Assert.True(cases.Count(item => item.GetProperty("input").GetProperty("evidence").EnumerateArray()
                .Any(evidence => evidence.GetProperty("sourceId").GetString() == ManagedWorkflowEvidenceProjector.DocumentSourceId)) >= 2);
            foreach (var role in roles.Where(role => role != "records-digitisation"))
                Assert.Contains(cases, item => item.GetProperty("role").GetString() == role
                    && item.GetProperty("input").TryGetProperty("priorFindings", out _));

            var reserveCase = cases.Single(item => item.GetProperty("caseId").GetString() == "SYN-EVAL005");
            var evidence = reserveCase.GetProperty("input").GetProperty("evidence");
            using var technical = JsonDocument.Parse(evidence[0].GetProperty("excerpt").GetString()!);
            using var finance = JsonDocument.Parse(evidence[1].GetProperty("excerpt").GetString()!);
            var usage = technical.RootElement.GetProperty("fields");
            var reserve = finance.RootElement.GetProperty("fields");
            var cycles = decimal.Parse(usage.GetProperty("cycles").GetString()!, CultureInfo.InvariantCulture);
            var rate = decimal.Parse(reserve.GetProperty("rate").GetString()!, CultureInfo.InvariantCulture);
            var recorded = decimal.Parse(reserve.GetProperty("recordedAmount").GetString()!, CultureInfo.InvariantCulture);
            var collected = decimal.Parse(reserve.GetProperty("collectedAmount").GetString()!, CultureInfo.InvariantCulture);

            Assert.Equal(cycles * rate, recorded);
            Assert.True(collected < recorded);
        }
        finally
        {
            foreach (var row in rows)
                row.Dispose();
        }
    }

    /// <summary>Ensures hand-edited generated output cannot pass the fixture gate.</summary>
    [Fact]
    public void GivenHandEditedGeneratedRows_WhenValidated_RejectsTheFixture()
    {
        var fixtureDirectory = FindFixtureDirectory();
        var tempDirectory = Path.Combine(Path.GetTempPath(), "foundry-evaluation-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDirectory);
        try
        {
            var cases = File.ReadAllBytes(Path.Combine(fixtureDirectory, "cases.jsonl"));
            var edited = Encoding.UTF8.GetString(cases).Replace(
                "\"scenarioType\":\"positive\"",
                "\"scenarioType\":\"positive \"",
                StringComparison.Ordinal);
            Assert.NotEqual(Encoding.UTF8.GetString(cases), edited);
            File.WriteAllText(Path.Combine(tempDirectory, "cases.jsonl"), edited, new UTF8Encoding(false));
            File.Copy(Path.Combine(fixtureDirectory, "manifest.json"), Path.Combine(tempDirectory, "manifest.json"));

            Assert.Throws<InvalidDataException>(() => FoundryEvaluationFixtureGenerator.ValidateFixture(tempDirectory));
        }
        finally
        {
            Directory.Delete(tempDirectory, recursive: true);
        }
    }

    internal static string FindFixtureDirectory()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "backend", "AirlineDemo.Api.Tests",
                "Fixtures", "FoundryEvaluation", "v5");
            if (Directory.Exists(candidate))
                return candidate;
            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException($"FoundryEvaluation/v5 not found above {AppContext.BaseDirectory}");
    }

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "AirlineDemo.sln")))
                return directory.FullName;
            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException($"AirlineDemo.sln not found above {AppContext.BaseDirectory}");
    }
}
