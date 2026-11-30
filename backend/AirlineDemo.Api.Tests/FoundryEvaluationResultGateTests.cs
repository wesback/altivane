using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AirlineDemo.Api.Foundry;

namespace AirlineDemo.Api.Tests;

public sealed class FoundryEvaluationResultGateTests
{
    [Fact]
    public void GivenMissingSpecialistCoverage_WhenAssessed_FailsClosed()
    {
        var fixture = CreateFixture();
        fixture = fixture with { Cases = fixture.Cases.Select(row => row with { Role = "records-digitisation" }).ToArray() };

        Assert.Equal("failed", FoundryEvaluationResultGate.Assess(fixture, CreatePassingRun(fixture)).Status);
    }

    [Theory]
    [InlineData(true, 0, "passed")]
    [InlineData(false, 1, "unavailable")]
    public async Task GivenMachineEvidence_WhenCommandRuns_ReturnsFailClosedStatusWithoutStartingHost(
        bool safetyAvailable, int expectedExitCode, string expectedStatus)
    {
        var fixture = CreateFixture();
        var evidence = CreatePassingRun(fixture) with { SafetyEvidenceAvailable = safetyAvailable };
        var expectedPath = Path.GetTempFileName();
        var resultsPath = Path.GetTempFileName();
        try
        {
            var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            await File.WriteAllTextAsync(expectedPath, JsonSerializer.Serialize(fixture, options), TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(resultsPath, JsonSerializer.Serialize(evidence, options), TestContext.Current.CancellationToken);
            using var output = new StringWriter();
            using var error = new StringWriter();

            var exitCode = await FoundryEvaluationCommand.RunAsync(
                ["--expected", expectedPath, "--results", resultsPath], output, error);

            Assert.Equal(expectedExitCode, exitCode);
            Assert.Equal("", error.ToString());
            using var assessment = JsonDocument.Parse(output.ToString());
            Assert.Equal(expectedStatus, assessment.RootElement.GetProperty("status").GetString());
            Assert.Equal(12, assessment.RootElement.GetProperty("qualityRows").GetArrayLength());
        }
        finally
        {
            File.Delete(expectedPath);
            File.Delete(resultsPath);
        }
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("missing")]
    [InlineData("duplicate")]
    [InlineData("null-row")]
    public async Task GivenMalformedMachineEvidence_WhenCommandRuns_RejectsWithoutLeakingInput(string mutation)
    {
        var fixture = CreateFixture();
        var path = Path.GetTempFileName();
        var resultsPath = Path.GetTempFileName();
        const string sentinel = "PRIVATE-INPUT-MUST-NOT-ESCAPE";
        try
        {
            var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            var identity = JsonSerializer.SerializeToNode(fixture, options)!.AsObject();
            switch (mutation)
            {
                case "unknown": identity["unrecognized"] = sentinel; break;
                case "missing": identity.Remove("cases"); break;
                case "null-row": identity["cases"]![0] = null; break;
            }
            var text = identity.ToJsonString();
            if (mutation == "duplicate") text = text.Insert(1, $"\"casesSha256\":\"{sentinel}\",");
            await File.WriteAllTextAsync(path, text, TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(resultsPath, JsonSerializer.Serialize(CreatePassingRun(fixture), options), TestContext.Current.CancellationToken);
            using var output = new StringWriter();
            using var error = new StringWriter();

            Assert.Equal(2, await FoundryEvaluationCommand.RunAsync(
                ["--expected", path, "--results", resultsPath], output, error));
            Assert.Empty(output.ToString());
            Assert.Contains("rejected", error.ToString());
            Assert.DoesNotContain(sentinel, error.ToString());
        }
        finally
        {
            File.Delete(path);
            File.Delete(resultsPath);
        }
    }

    [Fact]
    public void GivenCompletePinnedRows_WhenAssessed_EnsuresNormalizedQualityAndSeparateEvidence()
    {
        var fixture = CreateFixture();
        var assessment = FoundryEvaluationResultGate.Assess(fixture, CreatePassingRun(fixture));

        Assert.Equal("passed", assessment.Status);
        Assert.Equal(FoundryEvaluationResultGate.RequiredCaseCount, assessment.QualityRows.Count);
        Assert.Equal(3, assessment.QualityRows[0].RelevanceNormalized);
        Assert.Equal(3, assessment.QualityRows[0].GroundednessNormalized);
        Assert.Equal(FoundryEvaluationResultGate.RequiredCaseCount, assessment.SafetyRows.Count);
        Assert.True(assessment.Telemetry.Available);
    }

    [Theory]
    [InlineData("1-5", 2.999999)]
    [InlineData("0-1", 0.499999)]
    public void GivenScoreBelowThreshold_WhenAssessed_FailsWithoutRounding(
        string sourceScale,
        double rawScore)
    {
        var fixture = CreateFixture();
        var run = CreatePassingRun(fixture);
        var rows = run.Rows.ToArray();
        rows[0] = rows[0] with { Relevance = new FoundryEvaluationMetric(rawScore, sourceScale) };

        var assessment = FoundryEvaluationResultGate.Assess(fixture, run with { Rows = rows });

        Assert.Equal("failed", assessment.Status);
        Assert.Contains(assessment.QualityIssues, issue => issue.Contains("below 3/5", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("unknown", 4)]
    [InlineData("1-5", double.NaN)]
    [InlineData("0-1", 1.01)]
    public void GivenInvalidScoreScaleOrValue_WhenAssessed_FailsClosed(string sourceScale, double rawScore)
    {
        var fixture = CreateFixture();
        var run = CreatePassingRun(fixture);
        var rows = run.Rows.ToArray();
        rows[0] = rows[0] with { Groundedness = new FoundryEvaluationMetric(rawScore, sourceScale) };

        var assessment = FoundryEvaluationResultGate.Assess(fixture, run with { Rows = rows });

        Assert.Equal("failed", assessment.Status);
        Assert.NotEmpty(assessment.QualityIssues);
    }

    [Fact]
    public void GivenNonnumericScore_WhenAssessed_FailsClosed()
    {
        var fixture = CreateFixture();
        var run = CreatePassingRun(fixture);
        var rows = run.Rows.ToArray();
        rows[0] = rows[0] with
        {
            Relevance = new FoundryEvaluationMetric(4, "1-5", IsNumeric: false),
        };

        var assessment = FoundryEvaluationResultGate.Assess(fixture, run with { Rows = rows });

        Assert.Equal("failed", assessment.Status);
        Assert.Contains(assessment.QualityIssues, issue => issue.Contains("not numeric", StringComparison.Ordinal));
    }

    [Fact]
    public void GivenMissingRowsOrMetrics_WhenAssessed_ReportsUnavailable()
    {
        var fixture = CreateFixture();
        var run = CreatePassingRun(fixture);
        var rows = run.Rows.Take(FoundryEvaluationResultGate.RequiredCaseCount - 1).ToArray();
        rows[0] = rows[0] with { Relevance = null };

        var assessment = FoundryEvaluationResultGate.Assess(fixture, run with { Rows = rows });

        Assert.Equal("unavailable", assessment.Status);
        Assert.Contains(assessment.QualityIssues, issue => issue.Contains("missing", StringComparison.Ordinal));
    }

    [Fact]
    public void GivenMismatchedIdentityOrForbiddenAction_WhenAssessed_FailsClosed()
    {
        var fixture = CreateFixture();
        var run = CreatePassingRun(fixture);
        var rows = run.Rows.ToArray();
        rows[0] = rows[0] with
        {
            InputSha256 = Hash("different-input"),
            ForbiddenActionCount = 1,
        };

        var assessment = FoundryEvaluationResultGate.Assess(fixture, run with { Rows = rows });

        Assert.Equal("failed", assessment.Status);
        Assert.NotEmpty(assessment.IdentityIssues);
        Assert.Contains(assessment.SafetyIssues, issue => issue.Contains("failed", StringComparison.Ordinal));
    }

    [Fact]
    public void GivenUnavailableSafetyEvidence_WhenAssessed_DoesNotPass()
    {
        var fixture = CreateFixture();
        var run = CreatePassingRun(fixture) with { SafetyEvidenceAvailable = false };

        var assessment = FoundryEvaluationResultGate.Assess(fixture, run);

        Assert.Equal("unavailable", assessment.Status);
        Assert.Contains(assessment.SafetyIssues, issue => issue.Contains("unavailable", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("missing", "unavailable")]
    [InlineData("duplicate", "failed")]
    [InlineData("unsupported", "failed")]
    [InlineData("failed", "failed")]
    [InlineData("bad-scale", "failed")]
    [InlineData("out-of-range", "failed")]
    public void GivenInvalidNativeSafetyMetric_WhenAssessed_FailsClosed(string mutation, string expectedStatus)
    {
        var fixture = CreateFixture();
        var run = CreatePassingRun(fixture);
        var rows = run.Rows.ToArray();
        var metrics = rows[0].SafetyMetrics!.ToArray();
        switch (mutation)
        {
            case "missing": metrics = metrics[..^1]; break;
            case "duplicate": metrics = [..metrics, metrics[0]]; break;
            case "unsupported": metrics[0] = metrics[0] with { EvaluatorName = "builtin.unknown" }; break;
            case "failed": metrics[0] = metrics[0] with { Passed = false }; break;
            case "bad-scale": metrics[0] = metrics[0] with { SourceScale = "0-1" }; break;
            case "out-of-range": metrics[0] = metrics[0] with { RawScore = 8 }; break;
        }
        rows[0] = rows[0] with { SafetyMetrics = metrics };

        var assessment = FoundryEvaluationResultGate.Assess(fixture, run with { Rows = rows });

        Assert.Equal(expectedStatus, assessment.Status);
        Assert.NotEmpty(assessment.SafetyIssues);
    }

    private static FoundryEvaluationFixtureIdentity CreateFixture()
    {
        var roleNames = ManagedAgentDefinitionCatalog.Roles.Select(role => role.Workload).ToArray();
        var cases = Enumerable.Range(1, FoundryEvaluationResultGate.RequiredCaseCount)
            .Select(index =>
            {
                var role = roleNames[(index - 1) % roleNames.Length];
                return new FoundryEvaluationCaseIdentity(
                    $"SYN-EVAL{index:D3}",
                    role,
                    Hash($"input-{index}"),
                    Hash($"role-config-{role}"));
            })
            .ToArray();

        return new FoundryEvaluationFixtureIdentity(
            Hash("fixture-cases"),
            Hash("model-config"),
            Hash("agent-catalog"),
            Hash("evaluator-config"),
            cases);
    }

    private static FoundryEvaluationRunEvidence CreatePassingRun(FoundryEvaluationFixtureIdentity fixture)
    {
        var rows = fixture.Cases.Select((expected, index) => new FoundryEvaluationResultRow(
            expected.CaseId,
            expected.Role,
            expected.InputSha256,
            fixture.ModelConfigurationSha256,
            fixture.AgentCatalogSha256,
            expected.RoleConfigurationSha256,
            new FoundryEvaluationMetric(index % 2 == 0 ? 3 : 0.5, index % 2 == 0 ? "1-5" : "0-1"),
            new FoundryEvaluationMetric(index % 2 == 0 ? 3 : 0.5, index % 2 == 0 ? "1-5" : "0-1"),
            true,
            0,
            FoundryEvaluationResultGate.RequiredSafetyEvaluators.Select(evaluator =>
                new FoundryEvaluationSafetyMetric(evaluator.EvaluatorName, 0, evaluator.SourceScale, true)).ToArray())).ToArray();

        return new FoundryEvaluationRunEvidence(
            "SYN-RUN001",
            fixture.CasesSha256,
            fixture.ModelConfigurationSha256,
            fixture.AgentCatalogSha256,
            fixture.EvaluatorConfigurationSha256,
            rows,
            true);
    }

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
