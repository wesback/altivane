using System.Net;
using System.Text;
using System.Text.Json;
using AirlineDemo.Api.Auth;
using AirlineDemo.Api.Foundry;
using Azure.Core;
using Azure.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AirlineDemo.Api.Tests;

public sealed class FoundryAssuranceEndpointTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 18, 8, 0, 0, TimeSpan.Zero);
    private static readonly FoundryAssuranceReleaseIdentity Identity = new(
        new string('a', 40),
        "sha256:" + new string('b', 64),
        new string('c', 64),
        "demo-medium-high");
    private const string ProducerPrincipalId = "22222222-2222-2222-2222-222222222222";

    [Fact]
    public async Task GivenAnonymousOrNonPresenter_WhenReadingAssurance_DeniesBeforeEvidenceRead()
    {
        var source = new FakeEvidenceSource();
        using var factory = CreateFactory(source);
        using var client = factory.CreateClient();

        using var anonymous = await client.GetAsync("/api/v1/workspace/ai-assurance",
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        foreach (var role in new[] { "technical-reviewer", "finance-reviewer", "legal-reviewer", "executive", "unknown" })
        {
            var cookie = AddSession(factory, role);
            using var forbidden = await GetAsync(client, cookie);
            Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        }

        Assert.Equal(0, source.Reads);
    }

    [Fact]
    public void GivenConfiguredEvidenceStore_WhenRegisteredAndResolved_DoesNotCreateCredential()
    {
        var credentialFactoryCalls = 0;
        var services = new ServiceCollection();
        services.AddSingleton<Func<TokenCredential>>(_ => () =>
        {
            credentialFactoryCalls++;
            throw new InvalidOperationException("Credential factory must stay lazy.");
        });
        services.AddFoundryAssurance(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Assurance:EvidenceContainerUri"] =
                    "https://synthetic.blob.core.windows.net/assurance",
            })
            .Build());

        using var provider = services.BuildServiceProvider();
        Assert.Equal(0, credentialFactoryCalls);
        Assert.NotNull(provider.GetRequiredService<IFoundryAssuranceEvidenceSource>());
        Assert.Equal(0, credentialFactoryCalls);
    }

    [Fact]
    public async Task GivenMissingRun_WhenPresenterReads_ReturnsUnavailableWithoutPassing()
    {
        var source = new FakeEvidenceSource();
        using var factory = CreateFactory(source);
        using var client = factory.CreateClient();

        using var response = await GetAsync(client, AddSession(factory, "presenter"));
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.Equal("unavailable", json.RootElement.GetProperty("status").GetString());
        Assert.Equal("evaluation_not_run", json.RootElement.GetProperty("unavailableCode").GetString());
        Assert.True(json.RootElement.GetProperty("assessment").ValueKind is JsonValueKind.Null);
        Assert.Equal(0, json.RootElement.GetProperty("links").GetArrayLength());
        Assert.Equal(1, source.Reads);
        Assert.Equal(FoundryAssuranceEvidence.BlobName(Identity), source.LastBlobName);
    }

    [Fact]
    public async Task GivenAuthenticationFailure_WhenPresenterReads_ReturnsEvidenceStoreUnavailable()
    {
        var source = new FakeEvidenceSource(fault: new AuthenticationFailedException("credential unavailable"));
        using var factory = CreateFactory(source);
        using var client = factory.CreateClient();

        using var response = await GetAsync(client, AddSession(factory, "presenter"));
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("unavailable", json.RootElement.GetProperty("status").GetString());
        Assert.Equal("evidence_store_unavailable", json.RootElement.GetProperty("unavailableCode").GetString());
    }

    [Fact]
    public async Task GivenMatchingTrustedReceipt_WhenPresenterReads_ReturnsBoundSummaryAndApprovedLinks()
    {
        var source = new FakeEvidenceSource(Receipt());
        using var factory = CreateFactory(source, new Dictionary<string, string?>
        {
            ["Assurance:Links:project"] = "https://ai.azure.com/project/airline-demo",
            ["Assurance:Links:evaluation"] = "https://portal.azure.com/evaluation/run",
            ["Assurance:Links:monitor"] = "https://portal.azure.com/monitor/run",
            ["Assurance:Links:trace"] = "http://portal.azure.com/trace/run",
            ["Assurance:Links:red-team"] = "https://example.invalid/red-team",
        });
        using var client = factory.CreateClient();

        using var response = await GetAsync(client, AddSession(factory, "presenter"));
        var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        using var json = JsonDocument.Parse(text);
        var root = json.RootElement;

        Assert.Equal("passed", root.GetProperty("status").GetString());
        Assert.True(root.EnumerateObject().Select(item => item.Name).ToHashSet().SetEquals(
            ["contractVersion", "status", "unavailableCode", "observedAt", "sourceRevision", "imageDigest",
             "publicationSha256", "modelConfigurationSha256", "agentCatalogSha256",
             "evaluatorConfigurationSha256", "filterPolicy", "assessment", "links"]));
        Assert.Equal(12, root.GetProperty("assessment").GetProperty("qualityRows").GetArrayLength());
        Assert.Equal(12, root.GetProperty("assessment").GetProperty("safetyRows").GetArrayLength());
        var links = root.GetProperty("links").EnumerateArray().ToArray();
        Assert.Equal(["evaluation", "monitor", "project"], links.Select(link => link.GetProperty("kind").GetString()).Order());
        Assert.True(links.Single(link => link.GetProperty("kind").GetString() == "monitor")
            .GetProperty("privatePathOnly").GetBoolean());
        Assert.DoesNotContain("query", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("response", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("prompt", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("example.invalid", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("malformed")]
    [InlineData("mismatched-producer")]
    [InlineData("mismatched-release")]
    [InlineData("stale")]
    [InlineData("deterministic-null")]
    [InlineData("deterministic-false")]
    [InlineData("forbidden-action")]
    public async Task GivenUntrustedOrStaleReceipt_WhenPresenterReads_FailsUnavailable(string fault)
    {
        var bytes = Receipt();
        if (fault == "malformed")
            bytes = Encoding.UTF8.GetBytes("{not-json");
        else
        {
            var evidence = JsonSerializer.Deserialize<FoundryAssuranceReleaseEvidence>(
                bytes, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            evidence = fault switch
            {
                "mismatched-producer" => evidence with { ProducerPrincipalId = "11111111-1111-1111-1111-111111111111" },
                "mismatched-release" => evidence with { PublicationSha256 = new string('f', 64) },
                "stale" => evidence with { CapturedAt = Now.AddHours(-25) },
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
                _ => evidence,
            };
            bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(
                evidence, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        }

        using var factory = CreateFactory(new FakeEvidenceSource(bytes));
        using var client = factory.CreateClient();
        using var response = await GetAsync(client, AddSession(factory, "presenter"));
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        Assert.Equal("unavailable", json.RootElement.GetProperty("status").GetString());
        Assert.NotEqual("passed", json.RootElement.GetProperty("status").GetString());
        Assert.True(json.RootElement.GetProperty("assessment").ValueKind is JsonValueKind.Null);
    }

    [Fact]
    public async Task GivenMissingReleaseIdentity_WhenPresenterReads_DoesNotTouchEvidenceStore()
    {
        var source = new FakeEvidenceSource(Receipt());
        using var factory = CreateFactory(source, new Dictionary<string, string?>
        {
            ["Assurance:PublicationSha256"] = null,
        });
        using var client = factory.CreateClient();

        using var response = await GetAsync(client, AddSession(factory, "presenter"));
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        Assert.Equal("release_identity_unavailable",
            json.RootElement.GetProperty("unavailableCode").GetString());
        Assert.Equal(0, source.Reads);
    }

    private static WebApplicationFactory<Program> CreateFactory(
        FakeEvidenceSource source,
        IReadOnlyDictionary<string, string?>? overrides = null)
    {
        var values = new Dictionary<string, string?>
        {
            ["Assurance:EvidenceContainerUri"] = "https://synthetic.blob.core.windows.net/assurance",
            ["Assurance:ProducerPrincipalId"] = ProducerPrincipalId,
            ["Assurance:SourceRevision"] = Identity.SourceRevision,
            ["Assurance:ImageDigest"] = Identity.ImageDigest,
            ["Assurance:PublicationSha256"] = Identity.PublicationSha256,
            ["Assurance:FilterPolicy"] = Identity.FilterPolicy,
        };
        if (overrides is not null)
            foreach (var pair in overrides)
                values[pair.Key] = pair.Value;

        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(values));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IFoundryAssuranceEvidenceSource>();
                services.AddSingleton<IFoundryAssuranceEvidenceSource>(source);
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(new FixedTimeProvider(Now));
            });
        });
    }

    private static byte[] Receipt()
    {
        var quality = Enumerable.Range(1, FoundryEvaluationResultGate.RequiredCaseCount)
            .Select(index => new FoundryEvaluationQualityRow($"SYN-EVAL{index:D3}", 4, 4)).ToArray();
        var safety = Enumerable.Range(1, FoundryEvaluationResultGate.RequiredCaseCount)
            .Select(index => new FoundryEvaluationSafetyRow(
                $"SYN-EVAL{index:D3}", true, 0,
                FoundryEvaluationResultGate.RequiredSafetyEvaluators.Select(evaluator =>
                    new FoundryEvaluationSafetyMetric(
                        evaluator.EvaluatorName, 0, evaluator.SourceScale, true)).ToArray())).ToArray();
        var assessment = new FoundryEvaluationGateAssessment(
            "passed", quality, safety,
            new FoundryEvaluationTelemetryEvidence(
                "eval-synthetic", new string('d', 64), true, []),
            [], [], []);
        var evidence = new FoundryAssuranceReleaseEvidence(
            1, "private-release-executor", ProducerPrincipalId, Now.AddMinutes(-10),
            Identity.SourceRevision, Identity.ImageDigest, Identity.PublicationSha256,
            new string('d', 64), new string('e', 64), new string('f', 64),
            new string('1', 64), new string('2', 64), new string('d', 64),
            new string('3', 64), "eval-synthetic", Identity.FilterPolicy, assessment);
        return Encoding.UTF8.GetBytes(JsonSerializer.Serialize(
            evidence, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }

    private static string AddSession(WebApplicationFactory<Program> factory, string role)
    {
        var session = factory.Services.GetRequiredService<DemoSessionStore>().Create(
            new DemoUser("test-user", "Test user", role, []));
        return $"{DemoAuthEndpoints.CookieName}={session.Id}";
    }

    private static Task<HttpResponseMessage> GetAsync(HttpClient client, string cookie)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/workspace/ai-assurance");
        request.Headers.Add("Cookie", cookie);
        return client.SendAsync(request);
    }

    private sealed class FakeEvidenceSource(byte[]? content = null, Exception? fault = null) : IFoundryAssuranceEvidenceSource
    {
        public int Reads { get; private set; }
        public string? LastBlobName { get; private set; }

        public Task<byte[]?> ReadAsync(string blobName, CancellationToken cancellationToken)
        {
            Reads++;
            LastBlobName = blobName;
            return fault is null ? Task.FromResult(content) : Task.FromException<byte[]?>(fault);
        }
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
