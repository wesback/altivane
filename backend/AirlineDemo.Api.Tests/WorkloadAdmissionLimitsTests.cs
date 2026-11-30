using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AirlineDemo.Api.Admission;
using AirlineDemo.Api.Auth;
using AirlineDemo.Api.Evidence;
using AirlineDemo.Api.Evidence.PdfWorker;
using AirlineDemo.Api.Foundry;
using AirlineDemo.Api.Persistence;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AirlineDemo.Api.Tests;

[Collection("IsolatedPdfParser")]
public sealed class WorkloadAdmissionLimitsTests
{
    private const string Passcode = "test-passcode";
    private const string Case = "case-001";
    private const string OtherCase = "case-002";
    private const string SessionCookieName = "__Host-demo-session";

    private sealed record Session(string Cookie, string Csrf);

    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private static WebApplicationFactory<Program> CreateFactory(WorkloadAdmissionLimits limits)
    {
        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Demo:Passcode"] = Passcode,
                    // Each factory needs isolated case state so package submissions cannot leak between tests.
                    ["CaseState:Path"] = Path.Combine(Path.GetTempPath(), $"workload-limits-{Guid.NewGuid():N}.json"),
                }));
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<IManagedProjectClient>(new ManagedFoundryTestDoubles.RejectingProjectClient());
            });
            builder.ConfigureTestServices(services => services.AddSingleton(FakeApprovedManifest.Approved()));
            // The test host runs as root on Linux, so point the isolated PDF worker at this test assembly.
            builder.ConfigureTestServices(services => services.AddSingleton(new IsolatedPdfParserOptions
            {
                WorkerFileName = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
                WorkerArguments = new[] { typeof(IsolatedPdfParser).Assembly.Location, PdfWorkerEntry.Switch },
            }));
            builder.ConfigureTestServices(services => services.AddSingleton(limits));
        });
    }

    private static async Task<Session> SignInAsync(HttpClient client, string userId)
    {
        using var response = await client.PostAsJsonAsync("/api/auth/sign-in", new { userId, passcode = Passcode });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var cookie = response.Headers.GetValues("Set-Cookie").Single().Split(';')[0];
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return new Session(cookie, body.GetProperty("csrfToken").GetString()!);
    }

    // A second authenticated presenter session, created directly in the server's session store.
    private static Session AddPresenterSession(WebApplicationFactory<Program> factory, string userId)
    {
        var session = factory.Services.GetRequiredService<DemoSessionStore>()
            .Create(new DemoUser(userId, "Second presenter", EvidenceEndpoints.PresenterRole, [Case]));
        return new Session($"{SessionCookieName}={session.Id}", session.CsrfToken);
    }

    private static byte[] FakePdf(int size)
    {
        var bytes = new byte[size];
        Encoding.ASCII.GetBytes("%PDF-").CopyTo(bytes, 0);
        return bytes;
    }

    // A one-page text PDF with synthetic content, accepted by the package intake path.
    // Extra comment bytes make each document distinct, so each submission creates its own package.
    private static string RegisteredEvidenceText() => "SYNTHETIC EVIDENCE: Return readiness is pending reserve approval.";

    private static byte[] TextPdf(int extraBytes)
    {
        var sb = new StringBuilder("%PDF-1.4\n");
        if (extraBytes > 0) sb.Append('%', extraBytes).Append('\n');
        var offsets = new List<int>();
        void Add(string body)
        {
            offsets.Add(sb.Length);
            sb.Append(offsets.Count).Append(" 0 obj ").Append(body).Append('\n');
        }

        var content = $"BT /F1 12 Tf 72 720 Td ({RegisteredEvidenceText()}) Tj ET";
        Add("<< /Type /Catalog /Pages 2 0 R >> endobj");
        Add("<< /Type /Pages /Count 1 /Kids [3 0 R] >> endobj");
        Add("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> >> >> endobj");
        Add($"<< /Length {content.Length} >> stream\n{content}\nendstream endobj");
        Add("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >> endobj");
        var xrefPosition = sb.Length;
        sb.Append("xref\n0 ").Append(offsets.Count + 1).Append("\n0000000000 65535 f \n");
        foreach (var offset in offsets)
        {
            sb.Append(offset.ToString("D10")).Append(" 00000 n \n");
        }

        sb.Append("trailer << /Size ").Append(offsets.Count + 1).Append(" /Root 1 0 R >>\nstartxref\n")
            .Append(xrefPosition.ToString("D10")).Append("\n%%EOF\n");
        return Encoding.ASCII.GetBytes(sb.ToString());
    }

    private static Task<HttpResponseMessage> PostPackageAsync(HttpClient client, Session session, string? forgedUserId = null, int size = 1024, byte[]? bytes = null, CancellationToken ct = default, string caseId = Case)
    {
        var form = new MultipartFormDataContent();
        var part = new ByteArrayContent(bytes ?? FakePdf(size));
        part.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        form.Add(part, EvidenceEndpoints.FormFieldName, "statement.pdf");
        if (forgedUserId is not null) form.Add(new StringContent(forgedUserId), "userId");

        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/cases/{caseId}/packages") { Content = form };
        request.Headers.Add("Cookie", session.Cookie);
        request.Headers.Add("X-CSRF-Token", session.Csrf);
        return client.SendAsync(request, ct);
    }

    // Reads the same stores the endpoint writes to: a rejected submission must leave none of this state behind.
    private static void AssertNoPackage(WebApplicationFactory<Program> factory, byte[] bytes) =>
        Assert.Null(factory.Services.GetRequiredService<EvidencePackageStore>()
            .Find(Case, EvidenceEndpoints.PackageIdFor(Case, [new EvidenceDocument("statement.pdf", bytes)])));

    private static void AssertNoPackage(WebApplicationFactory<Program> factory, int size) =>
        AssertNoPackage(factory, FakePdf(size));

    private static int BasisCount(WebApplicationFactory<Program> factory) =>
        factory.Services.GetRequiredService<EvidenceBasisStore>().History($"{Case}/statement.pdf").Count;

    [Fact]
    public async Task Package_rate_limit_uses_authenticated_session_and_rolling_window()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var limits = new WorkloadAdmissionLimits(clock);
        using var factory = CreateFactory(limits);
        using var client = factory.CreateClient();
        var presenter = await SignInAsync(client, "presenter");
        factory.Services.GetRequiredService<DemoSessionStore>().GrantScope(presenter.Cookie.Split('=')[1], OtherCase);
        var second = AddPresenterSession(factory, "presenter-2");

        // The forged multipart userId names the other session; it must not change this caller's quota.
        for (var i = 0; i < WorkloadAdmissionLimits.PackageAttemptsPerWindow; i++)
        {
            var caseId = i % 2 == 0 ? Case : OtherCase;
            using var admitted = await PostPackageAsync(client, presenter, forgedUserId: "presenter-2", size: 1024 + i, caseId: caseId, ct: TestContext.Current.CancellationToken);
            Assert.NotEqual(HttpStatusCode.TooManyRequests, admitted.StatusCode);
        }

        var basisBefore = BasisCount(factory);
        using var rejected = await PostPackageAsync(client, presenter, forgedUserId: "presenter-2", size: 2048, ct: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.TooManyRequests, rejected.StatusCode);
        var error = await rejected.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("package submission limit exceeded", error.GetProperty("error").GetString());
        Assert.False(error.TryGetProperty("packageId", out _));
        var refusal = Assert.Single(limits.Events);
        Assert.Equal(WorkloadAdmissionLimits.PackageKind, refusal.Kind);
        Assert.Equal("presenter", refusal.Subject);
        Assert.Equal(basisBefore, BasisCount(factory));
        AssertNoPackage(factory, 2048);

        // The other session has its own quota and is still admitted.
        using var independent = await PostPackageAsync(client, second, size: 3000, ct: TestContext.Current.CancellationToken);
        Assert.NotEqual(HttpStatusCode.TooManyRequests, independent.StatusCode);

        clock.Advance(WorkloadAdmissionLimits.PackageWindow);
        using var afterWindow = await PostPackageAsync(client, presenter, size: 4000, ct: TestContext.Current.CancellationToken);
        Assert.NotEqual(HttpStatusCode.TooManyRequests, afterWindow.StatusCode);
    }

    [Fact]
    public async Task Accepted_package_does_not_invoke_managed_project_client()
    {
        var limits = new WorkloadAdmissionLimits(TimeProvider.System);
        using var factory = CreateFactory(limits);
        using var client = factory.CreateClient();
        var presenter = await SignInAsync(client, "presenter");
        using var accepted = await PostPackageAsync(client, presenter, bytes: TextPdf(1), ct: TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Created, accepted.StatusCode);
        Assert.Empty(limits.Events);
        var managedClient = Assert.IsType<ManagedFoundryTestDoubles.RejectingProjectClient>(
            factory.Services.GetRequiredService<IManagedProjectClient>());
        Assert.Empty(managedClient.ResponseWorkloads);
        Assert.Empty(managedClient.AgentTargets);
    }

    [Fact]
    public async Task Limit_failures_are_recorded_without_partial_admission_state()
    {
        var limits = new WorkloadAdmissionLimits(new ManualClock(DateTimeOffset.UtcNow));
        using var factory = CreateFactory(limits);
        using var client = factory.CreateClient();
        var presenter = await SignInAsync(client, "presenter");

        // Exhaust the presenter's package quota, then submit: rejected with no package created.
        for (var i = 0; i < WorkloadAdmissionLimits.PackageAttemptsPerWindow; i++)
        {
            Assert.True(limits.TryAdmitPackage("presenter"));
        }

        using var rateRejected = await PostPackageAsync(client, presenter, size: 2048, ct: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.TooManyRequests, rateRejected.StatusCode);
        var rateBody = await rateRejected.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("package submission limit exceeded", rateBody.GetProperty("error").GetString());
        Assert.False(rateBody.TryGetProperty("packageId", out _));
        AssertNoPackage(factory, 2048);
        Assert.Equal(0, BasisCount(factory));

        Assert.Equal([WorkloadAdmissionLimits.PackageKind], limits.Events.Select(e => e.Kind));
        Assert.Equal([WorkloadAdmissionLimits.PackageLimitError], limits.Events.Select(e => e.Error));
    }

    [Fact]
    public void Refusals_are_recorded_up_to_a_fixed_bound()
    {
        var limits = new WorkloadAdmissionLimits(TimeProvider.System);
        for (var i = 0; i < WorkloadAdmissionLimits.PackageAttemptsPerWindow; i++)
            Assert.True(limits.TryAdmitPackage("presenter"));

        for (var i = 0; i < WorkloadAdmissionLimits.MaxRecordedEvents + 50; i++)
        {
            Assert.False(limits.TryAdmitPackage("presenter"));
        }

        Assert.Equal(WorkloadAdmissionLimits.MaxRecordedEvents, limits.Events.Count);
        Assert.All(limits.Events, entry => Assert.Equal(WorkloadAdmissionLimits.PackageKind, entry.Kind));
    }
}
