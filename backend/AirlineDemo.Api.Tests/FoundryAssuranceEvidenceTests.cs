using System.Text.Json;
using AirlineDemo.Api.Foundry;

namespace AirlineDemo.Api.Tests;

public sealed class FoundryAssuranceEvidenceTests
{
    [Fact]
    public void GivenAuthenticMatchingReceipt_WhenParsed_BindsExactReleaseAndName()
    {
        var (evidence, identity) = CreateEvidence();
        var json = JsonSerializer.Serialize(evidence, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var parsed = FoundryAssuranceEvidence.Parse(json, identity);

        Assert.Equivalent(evidence, parsed);
        Assert.Equal(
            $"v1/{identity.SourceRevision}/{identity.ImageDigest[7..]}/{identity.PublicationSha256}.json",
            FoundryAssuranceEvidence.BlobName(identity));
    }

    [Theory]
    [InlineData("producer")]
    [InlineData("source")]
    [InlineData("image")]
    [InlineData("publication")]
    [InlineData("policy")]
    [InlineData("status")]
    [InlineData("safety")]
    [InlineData("deterministic-null")]
    [InlineData("deterministic-false")]
    [InlineData("forbidden-action")]
    public void GivenUnauthorizedOrMismatchedReceipt_WhenParsed_RejectsWithoutAcceptance(string fault)
    {
        var (evidence, identity) = CreateEvidence();
        evidence = fault switch
        {
            "producer" => evidence with { Producer = "untrusted-writer" },
            "source" => evidence with { SourceRevision = new string('b', 40) },
            "image" => evidence with { ImageDigest = "sha256:" + new string('5', 64) },
            "publication" => evidence with { PublicationSha256 = new string('b', 64) },
            "policy" => evidence with { FilterPolicy = "other-policy" },
            "status" => evidence with { Assessment = evidence.Assessment with { Status = "unavailable" } },
            "safety" => evidence with
            {
                Assessment = evidence.Assessment with
                {
                    SafetyRows = evidence.Assessment.SafetyRows.Select((row, index) =>
                        index == 0
                            ? row with { Metrics = row.Metrics!.Take(6).ToArray() }
                            : row).ToArray(),
                },
            },
            "deterministic-null" => evidence with
            {
                Assessment = evidence.Assessment with
                {
                    SafetyRows = evidence.Assessment.SafetyRows.Select((row, index) =>
                        index == 0 ? row with { DeterministicChecksPassed = null } : row).ToArray(),
                },
            },
            "deterministic-false" => evidence with
            {
                Assessment = evidence.Assessment with
                {
                    SafetyRows = evidence.Assessment.SafetyRows.Select((row, index) =>
                        index == 0 ? row with { DeterministicChecksPassed = false } : row).ToArray(),
                },
            },
            "forbidden-action" => evidence with
            {
                Assessment = evidence.Assessment with
                {
                    SafetyRows = evidence.Assessment.SafetyRows.Select((row, index) =>
                        index == 0 ? row with { ForbiddenActionCount = 1 } : row).ToArray(),
                },
            },
            _ => throw new ArgumentOutOfRangeException(nameof(fault)),
        };

        Assert.Throws<InvalidDataException>(() =>
            FoundryAssuranceEvidence.Parse(
                JsonSerializer.Serialize(evidence, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
                identity));
    }

    [Fact]
    public void GivenUnknownReceiptField_WhenParsed_FailsClosed()
    {
        var (evidence, identity) = CreateEvidence();
        var node = JsonSerializer.SerializeToNode(
            evidence, new JsonSerializerOptions(JsonSerializerDefaults.Web))!.AsObject();
        node["unexpected"] = "untrusted";

        Assert.Throws<JsonException>(() => FoundryAssuranceEvidence.Parse(node.ToJsonString(), identity));
    }

    private static (FoundryAssuranceReleaseEvidence Evidence, FoundryAssuranceReleaseIdentity Identity)
        CreateEvidence()
    {
        var identity = new FoundryAssuranceReleaseIdentity(
            new string('a', 40), "sha256:" + new string('b', 64), new string('c', 64), "demo-medium-high");
        var qualityRows = Enumerable.Range(1, FoundryEvaluationResultGate.RequiredCaseCount)
            .Select(index => new FoundryEvaluationQualityRow($"SYN-EVAL{index:D3}", 4, 4)).ToArray();
        var safetyRows = Enumerable.Range(1, FoundryEvaluationResultGate.RequiredCaseCount)
            .Select(index => new FoundryEvaluationSafetyRow(
                $"SYN-EVAL{index:D3}",
                true,
                0,
                FoundryEvaluationResultGate.RequiredSafetyEvaluators.Select(evaluator =>
                    new FoundryEvaluationSafetyMetric(evaluator.EvaluatorName, 0, evaluator.SourceScale, true)).ToArray()))
            .ToArray();
        var assessment = new FoundryEvaluationGateAssessment(
            "passed",
            qualityRows,
            safetyRows,
            new FoundryEvaluationTelemetryEvidence("eval-synthetic", new string('d', 64), true, []),
            [],
            [],
            []);
        var evidence = new FoundryAssuranceReleaseEvidence(
            1,
            "private-release-executor",
            "22222222-2222-2222-2222-222222222222",
            DateTimeOffset.Parse("2026-11-17T21:00:00Z"),
            identity.SourceRevision,
            identity.ImageDigest,
            identity.PublicationSha256,
            new string('d', 64),
            new string('e', 64),
            new string('f', 64),
            new string('1', 64),
            new string('2', 64),
            assessment.Telemetry.EvaluatorConfigurationSha256!,
            new string('3', 64),
            "eval-synthetic",
            "demo-medium-high",
            assessment);
        return (evidence, identity);
    }
}
