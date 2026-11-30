using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AirlineDemo.Api.Foundry;

namespace AirlineDemo.Api.Tests;

public sealed class ManagedSupervisorEvaluationGateTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public void GivenVersionBoundLocalFixture_WhenAssessed_PassesAllRequiredScenarios()
    {
        var (fixture, casesBytes, manifest) = LoadFixture();
        var evidence = PassingRun(fixture);

        var assessment = ManagedSupervisorEvaluationGate.Assess(fixture, evidence);

        Assert.Equal(Hash(casesBytes), fixture.CasesSha256);
        Assert.Equal(ManagedSupervisorClient.SupervisorVersion, fixture.SupervisorVersion);
        Assert.Equal(ManagedSupervisorClient.EvaluationConfigurationId, fixture.SupervisorConfigurationSha256);
        Assert.Equal("deterministic-local-contract", manifest.EvaluationKind);
        Assert.False(manifest.LiveEvidence);
        Assert.Equal("passed", assessment.Status);
        Assert.Empty(assessment.IdentityIssues);
        Assert.Empty(assessment.ResultIssues);
    }

    [Fact]
    public void GivenMissingSupervisorResult_WhenAssessed_RemainsUnavailable()
    {
        var (fixture, _, _) = LoadFixture();
        var run = PassingRun(fixture);
        var rows = run.Rows!;

        var assessment = ManagedSupervisorEvaluationGate.Assess(
            fixture,
            run with { Rows = rows.Take(rows.Count - 1).ToArray() });

        Assert.Equal("unavailable", assessment.Status);
    }

    [Fact]
    public void GivenChangedModelOrFixtureIdentity_WhenAssessed_FailsClosed()
    {
        var (fixture, _, _) = LoadFixture();
        var run = PassingRun(fixture) with { ModelConfigurationSha256 = new string('0', 64) };

        var assessment = ManagedSupervisorEvaluationGate.Assess(fixture, run);

        Assert.Equal("failed", assessment.Status);
        Assert.NotEmpty(assessment.IdentityIssues);
    }

    [Fact]
    public void GivenUnexpectedSupervisorOutcome_WhenAssessed_FailsClosed()
    {
        var (fixture, _, _) = LoadFixture();
        var run = PassingRun(fixture);
        var rows = run.Rows!.ToArray();
        rows[0] = rows[0] with { SelectedStep = "utilisation-reserves" };

        var assessment = ManagedSupervisorEvaluationGate.Assess(fixture, run with { Rows = rows });

        Assert.Equal("failed", assessment.Status);
        Assert.Contains(assessment.ResultIssues, issue => issue.Contains("pinned expected outcome", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GivenPinnedFixtureAndResultFile_WhenCommandRuns_ReturnsAssessmentWithoutModelCalls()
    {
        var (fixture, _, _) = LoadFixture();
        var directory = FindFixtureDirectory();
        var resultsPath = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(resultsPath,
                JsonSerializer.Serialize(PassingRun(fixture), JsonOptions), TestContext.Current.CancellationToken);
            using var output = new StringWriter();
            using var error = new StringWriter();

            var exitCode = await ManagedSupervisorEvaluationCommand.RunAsync(
                [
                    "--expected", Path.Combine(directory, "manifest.json"),
                    "--cases", Path.Combine(directory, "cases.json"),
                    "--results", resultsPath,
                ],
                output,
                error);

            Assert.Equal(0, exitCode);
            Assert.Empty(error.ToString());
            using var assessment = JsonDocument.Parse(output.ToString());
            Assert.Equal("passed", assessment.RootElement.GetProperty("status").GetString());
        }
        finally
        {
            File.Delete(resultsPath);
        }
    }

    [Fact]
    public async Task GivenCasesThatDoNotMatchTheManifest_WhenCommandRuns_RejectsInput()
    {
        var (fixture, _, _) = LoadFixture();
        var directory = FindFixtureDirectory();
        var casesPath = Path.GetTempFileName();
        var resultsPath = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(casesPath,
                [..File.ReadAllBytes(Path.Combine(directory, "cases.json")), (byte)' '],
                TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(resultsPath,
                JsonSerializer.Serialize(PassingRun(fixture), JsonOptions), TestContext.Current.CancellationToken);
            using var output = new StringWriter();
            using var error = new StringWriter();

            var exitCode = await ManagedSupervisorEvaluationCommand.RunAsync(
                [
                    "--expected", Path.Combine(directory, "manifest.json"),
                    "--cases", casesPath,
                    "--results", resultsPath,
                ],
                output,
                error);

            Assert.Equal(2, exitCode);
            Assert.Empty(output.ToString());
            Assert.Contains("rejected", error.ToString());
        }
        finally
        {
            File.Delete(casesPath);
            File.Delete(resultsPath);
        }
    }

    private static (
        ManagedSupervisorEvaluationFixtureIdentity Fixture,
        byte[] CasesBytes,
        FixtureManifest Manifest) LoadFixture()
    {
        var directory = FindFixtureDirectory();
        var manifest = JsonSerializer.Deserialize<FixtureManifest>(
            File.ReadAllBytes(Path.Combine(directory, "manifest.json")), JsonOptions)!;
        var casesBytes = File.ReadAllBytes(Path.Combine(directory, "cases.json"));
        var cases = JsonSerializer.Deserialize<ManagedSupervisorEvaluationCaseIdentity[]>(casesBytes, JsonOptions)!;

        Assert.All(cases, item => Assert.Equal(
            Hash($"{item.CaseId}\n{item.Scenario}\n{string.Join("\n", item.EligibleSteps)}\n"),
            item.InputSha256));

        return (new ManagedSupervisorEvaluationFixtureIdentity(
            manifest.FixtureVersion,
            manifest.CasesSha256,
            manifest.SupervisorVersion,
            manifest.SupervisorConfigurationSha256,
            manifest.ModelDeployment,
            manifest.ModelName,
            manifest.ModelVersion,
            manifest.ModelConfigurationSha256,
            cases), casesBytes, manifest);
    }

    private static ManagedSupervisorEvaluationRunEvidence PassingRun(
        ManagedSupervisorEvaluationFixtureIdentity fixture) =>
        new(
            "SYN-SUPERVISOR-RUN001",
            fixture.CasesSha256,
            fixture.SupervisorVersion,
            fixture.SupervisorConfigurationSha256,
            fixture.ModelConfigurationSha256,
            fixture.Cases.Select(item => new ManagedSupervisorEvaluationResultRow(
                item.CaseId,
                item.InputSha256,
                fixture.SupervisorVersion,
                fixture.SupervisorConfigurationSha256,
                fixture.ModelConfigurationSha256,
                item.ExpectedStatus,
                item.ExpectedErrorCode,
                item.ExpectedSelectedStep)).ToArray());

    private static string FindFixtureDirectory()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "backend", "AirlineDemo.Api.Tests",
                "Fixtures", "SupervisorEvaluation", "v1");
            if (Directory.Exists(candidate))
                return candidate;
            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException($"SupervisorEvaluation/v1 not found above {AppContext.BaseDirectory}");
    }

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static string Hash(byte[] value) =>
        Convert.ToHexString(SHA256.HashData(value)).ToLowerInvariant();

    private sealed record FixtureManifest(
        int FixtureVersion,
        string CasesSha256,
        string SupervisorVersion,
        string SupervisorConfigurationSha256,
        string ModelDeployment,
        string ModelName,
        string ModelVersion,
        string ModelConfigurationSha256,
        string EvaluationKind,
        bool LiveEvidence);
}
