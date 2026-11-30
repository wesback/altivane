using AirlineDemo.Api.Admission;
using AirlineDemo.Api.Auth;
using AirlineDemo.Api.Persistence;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Configuration;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AirlineDemo.Api.Tests;

public sealed class CasePackRequestLimiterTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 21, 10, 0, 0, TimeSpan.Zero);

    private sealed class AdjustableTime : TimeProvider
    {
        public DateTimeOffset Current { get; set; } = Now;
        public override DateTimeOffset GetUtcNow() => Current;
    }

    private static WebApplicationFactory<Program> ReadFactory(
        InMemoryCasePackRequestWindowStore store,
        AdjustableTime time) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(time);
                services.RemoveAll<ICasePackRequestWindowStore>();
                services.AddSingleton<ICasePackRequestWindowStore>(store);
            }));

    private static WebApplicationFactory<Program> ResetOutcomeFactory(
        InMemoryCasePackRequestWindowStore store,
        AdjustableTime time,
        string caseStatePath) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["CaseState:Path"] = caseStatePath,
                }));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(time);
                services.RemoveAll<ICasePackRequestWindowStore>();
                services.AddSingleton<ICasePackRequestWindowStore>(store);
            });
        });

    private sealed class RacingStore : ICasePackRequestWindowStore
    {
        private readonly List<(string User, string Endpoint, DateTimeOffset At)> _attempts = [];
        private bool _raced;

        public int Count => _attempts.Count;

        public Task<bool> TryRecordAttemptAsync(
            string userId,
            string endpoint,
            DateTimeOffset attemptedAt,
            CancellationToken cancellationToken)
        {
            var cutoff = attemptedAt - CasePackRequestLimiter.RollingWindow;
            var activeCount = _attempts.Count(attempt => attempt.User == userId
                && attempt.Endpoint == endpoint && attempt.At > cutoff);
            var maximum = CasePackRequestLimiter.MaximumFor(endpoint);
            if (!_raced && activeCount == maximum - 1)
            {
                _attempts.Add((userId, endpoint, attemptedAt));
                _raced = true;
            }

            var currentCount = _attempts.Count(attempt => attempt.User == userId
                && attempt.Endpoint == endpoint && attempt.At > cutoff);
            if (activeCount >= maximum
                || currentCount >= maximum)
                return Task.FromResult(false);

            _attempts.Add((userId, endpoint, attemptedAt));
            return Task.FromResult(true);
        }
    }

    [Theory]
    [InlineData("case-list", 28, 0, "user-a", "case-list", "user-a", true)]
    [InlineData("case-list", 29, 0, "user-a", "case-list", "user-a", true)]
    [InlineData("case-list", 30, 0, "user-a", "case-list", "user-a", false)]
    [InlineData("scene", 28, 0, "user-a", "scene", "user-a", true)]
    [InlineData("scene", 29, 0, "user-a", "scene", "user-a", true)]
    [InlineData("scene", 30, 0, "user-a", "scene", "user-a", false)]
    [InlineData("case-list", 30, 59, "user-a", "case-list", "user-a", false)]
    [InlineData("scene", 30, 59, "user-a", "scene", "user-a", false)]
    [InlineData("case-list", 30, 60, "user-a", "case-list", "user-a", true)]
    [InlineData("scene", 30, 60, "user-a", "scene", "user-a", true)]
    [InlineData("case-list", 30, 0, "user-a", "case-list", "user-b", true)]
    [InlineData("case-list", 30, 0, "user-a", "scene", "user-a", true)]
    [InlineData("scene", 30, 0, "user-a", "case-list", "user-a", true)]
    public async Task AC029_ReadLimitsUsePerUserEndpointRollingWindows(
        string seededEndpoint,
        int activeAttempts,
        int oldestAgeSeconds,
        string seededUser,
        string requestEndpoint,
        string requestUser,
        bool expected)
    {
        var time = new AdjustableTime();
        var store = new InMemoryCasePackRequestWindowStore();
        var limiter = new CasePackRequestLimiter(store, time);
        var attemptTime = Now.AddSeconds(-oldestAgeSeconds);
        for (var attempt = 0; attempt < activeAttempts; attempt++)
        {
            Assert.True(await store.TryRecordAttemptAsync(seededUser, seededEndpoint, attemptTime, CancellationToken.None));
        }

        Assert.Equal(expected, await limiter.TryRecordAttemptAsync(requestUser, requestEndpoint, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(2, 59, "accepted", 200, 2, "/api/runs/run-a/reset")]
    [InlineData(2, 30, "accepted", 200, 2, "/api/runs/run-a/reset")]
    [InlineData(3, 59, "accepted", 200, 3, "/api/runs/run-a/reset")]
    [InlineData(4, 59, "accepted", 429, 3, "/api/runs/run-a/reset")]
    [InlineData(4, 59, "accepted", 429, 3, "/API/RUNS/run-a/ReSeT")]
    [InlineData(3, 60, "accepted", 200, 1, "/api/runs/run-a/reset")]
    [InlineData(3, 59, "denied-role", 403, 3, "/api/runs/run-a/reset")]
    [InlineData(3, 59, "invalid", 400, 3, "/api/runs/run-a/reset")]
    [InlineData(3, 59, "replayed", 409, 3, "/api/runs/run-a/reset")]
    public async Task AC030_ResetAttemptsCountEveryAuthenticatedOutcome(
        int totalAttempts,
        int oldestAgeSeconds,
        string outcome,
        int expectedStatus,
        int expectedActiveResetAttempts,
        string resetPath)
    {
        var directory = Path.Combine(Path.GetTempPath(), "case-pack-reset-http-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var caseStatePath = Path.Combine(directory, "state.json");
        try
        {
            var seedStore = new CaseStateStore(caseStatePath);
            var runA = seedStore.CreateCase("run-a", "user-a");
            seedStore.Commit(runA, 0, new CaseCommit(null, null, "user-a", "open", "opened"));
            var runB = seedStore.CreateCase("run-b", "user-a");
            seedStore.Commit(runB, 0, new CaseCommit(null, null, "user-a", "open", "opened"));

            var time = new AdjustableTime();
            var store = new InMemoryCasePackRequestWindowStore();
            var attemptTime = Now.AddSeconds(-oldestAgeSeconds);
            var seededAttempts = Math.Min(totalAttempts - 1, CasePackRequestLimiter.MaxResetRequests);
            for (var attempt = 0; attempt < seededAttempts; attempt++)
            {
                Assert.True(await store.TryRecordAttemptAsync(
                    "user-a", CasePackRequestLimiter.ResetEndpoint, attemptTime, CancellationToken.None));
            }

            using var factory = ResetOutcomeFactory(store, time, caseStatePath);
            using var client = factory.CreateClient();
            var sessions = factory.Services.GetRequiredService<DemoSessionStore>();
            var role = outcome == "denied-role" ? "Reader" : "presenter";
            var session = sessions.Create(new DemoUser("user-a", "Reader", role, ["run-a", "run-b"]));
            client.DefaultRequestHeaders.Add("Cookie", $"{DemoAuthEndpoints.CookieName}={session.Id}");
            client.DefaultRequestHeaders.Add(DemoAuthEndpoints.CsrfHeaderName, session.CsrfToken);

            object body = outcome switch
            {
                "invalid" => new { newRunId = "run-new", fixtureId = "fixture", applicationVersion = (string?)null },
                "replayed" => new { newRunId = "run-b", fixtureId = "fixture", applicationVersion = (string?)"1.0.0" },
                _ => new { newRunId = "run-new", fixtureId = "fixture", applicationVersion = (string?)"1.0.0" },
            };
            using var response = await client.PostAsJsonAsync(
                resetPath, body, TestContext.Current.CancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

            Assert.Equal((HttpStatusCode)expectedStatus, response.StatusCode);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                using var json = JsonDocument.Parse(responseBody);
                var root = json.RootElement;
                Assert.Equal(2, root.EnumerateObject().Count());
                Assert.Equal(1, root.GetProperty("contractVersion").GetInt32());
                var error = root.GetProperty("error");
                Assert.Equal(2, error.EnumerateObject().Count());
                Assert.Equal("rate_limit_exceeded", error.GetProperty("code").GetString());
                Assert.Equal("rate_limit_exceeded", error.GetProperty("message").GetString());
            }

            var limiter = new CasePackRequestLimiter(store, time);
            Assert.True(await limiter.TryRecordAttemptAsync("user-b", CasePackRequestLimiter.ResetEndpoint, TestContext.Current.CancellationToken));
            Assert.True(await limiter.TryRecordAttemptAsync("user-a", CasePackRequestLimiter.CaseListEndpoint, TestContext.Current.CancellationToken));
            Assert.True(await limiter.TryRecordAttemptAsync("user-a", CasePackRequestLimiter.SceneEndpoint, TestContext.Current.CancellationToken));

            Assert.Equal(expectedActiveResetAttempts,
                store.ActiveCount("user-a", CasePackRequestLimiter.ResetEndpoint, Now));
            Assert.Equal(1,
                store.ActiveCount("user-b", CasePackRequestLimiter.ResetEndpoint, Now));
            Assert.Equal(1,
                store.ActiveCount("user-a", CasePackRequestLimiter.CaseListEndpoint, Now));
            Assert.Equal(1,
                store.ActiveCount("user-a", CasePackRequestLimiter.SceneEndpoint, Now));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task AC030_HostLimiterAdmitsThreeResetAttemptsThenDeniesTheFourth()
    {
        var time = new AdjustableTime();
        var store = new InMemoryCasePackRequestWindowStore();
        using var factory = ReadFactory(store, time);
        using var scope = factory.Services.CreateScope();
        var limiter = scope.ServiceProvider.GetRequiredService<CasePackRequestLimiter>();

        for (var attempt = 1; attempt <= CasePackRequestLimiter.MaxResetRequests; attempt++)
            Assert.True(await limiter.TryRecordAttemptAsync("user-a", CasePackRequestLimiter.ResetEndpoint, TestContext.Current.CancellationToken));

        Assert.False(await limiter.TryRecordAttemptAsync("user-a", CasePackRequestLimiter.ResetEndpoint, TestContext.Current.CancellationToken));
        Assert.True(await limiter.TryRecordAttemptAsync("user-b", CasePackRequestLimiter.ResetEndpoint, TestContext.Current.CancellationToken));
        Assert.Equal(CasePackRequestLimiter.MaxResetRequests,
            store.ActiveCount("user-a", CasePackRequestLimiter.ResetEndpoint, Now));
    }

    [Fact]
    public async Task AC030_ConcurrentResetAdmissionIsAtomic()
    {
        var path = Path.Combine(Path.GetTempPath(), "case-pack-reset-limit-" + Guid.NewGuid().ToString("N") + ".sqlite");
        try
        {
            await using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            var options = new DbContextOptionsBuilder<CaseStateDbContext>().UseSqlite(connection).Options;
            await using (var db = new CaseStateDbContext(options))
                await db.Database.MigrateAsync(cancellationToken: TestContext.Current.CancellationToken);

            var store = new SqlCasePackRequestWindowStore(options);
            for (var attempt = 0; attempt < CasePackRequestLimiter.MaxResetRequests - 1; attempt++)
                Assert.True(await store.TryRecordAttemptAsync(
                    "user-a", CasePackRequestLimiter.ResetEndpoint, Now, CancellationToken.None));

            var ready = 0;
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task<bool> ConcurrentAttempt()
            {
                if (Interlocked.Increment(ref ready) == 2) start.TrySetResult();
                await start.Task;
                return await store.TryRecordAttemptAsync(
                    "user-a", CasePackRequestLimiter.ResetEndpoint, Now, CancellationToken.None);
            }

            var results = await Task.WhenAll(ConcurrentAttempt(), ConcurrentAttempt());
            Assert.Equal(1, results.Count(result => result));
            Assert.Equal(1, results.Count(result => !result));

            await using (var db = new CaseStateDbContext(options))
            {
                var cutoff = Now.UtcDateTime.Ticks - CasePackRequestLimiter.RollingWindow.Ticks;
                var hash = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("user-a"));
                var active = await db.CasePackRequestWindows.CountAsync(row =>
                    row.UserHash == hash && row.Endpoint == CasePackRequestLimiter.ResetEndpoint
                    && row.RequestedAtTicks > cutoff, cancellationToken: TestContext.Current.CancellationToken);
                Assert.Equal(CasePackRequestLimiter.MaxResetRequests, active);
            }
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public async Task SharedSqliteConnectionIsTouchedOnlyInsideTheGate()
    {
        // AC030 flaked in CI: the store read the provider from a fresh context before taking its SQLite gate, which registers
        // EF Core's SQLite functions on the shared connection while the other attempt had a statement running on it.
        var path = Path.Combine(Path.GetTempPath(), "case-pack-gate-" + Guid.NewGuid().ToString("N") + ".sqlite");
        try
        {
            await using var connection = new SqliteConnection($"Data Source={path}");
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            var options = new DbContextOptionsBuilder<CaseStateDbContext>().UseSqlite(connection).Options;
            await using (var db = new CaseStateDbContext(options))
                await db.Database.MigrateAsync(cancellationToken: TestContext.Current.CancellationToken);
            var store = new SqlCasePackRequestWindowStore(options);
            var gate = (SemaphoreSlim)typeof(SqlCasePackRequestWindowStore)
                .GetField("SqliteGate", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
                .GetValue(null)!;

            // Another attempt holds the gate and has a statement running on the shared connection.
            await gate.WaitAsync(TestContext.Current.CancellationToken);
            Task<bool> attempt;
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT 1 UNION ALL SELECT 2";
                using var reader = command.ExecuteReader();
                reader.Read();
                attempt = store.TryRecordAttemptAsync("user-a", CasePackRequestLimiter.ResetEndpoint, Now, CancellationToken.None);
                await Task.Delay(200, TestContext.Current.CancellationToken);
                Assert.False(attempt.IsFaulted, attempt.Exception?.InnerException?.Message);
            }
            gate.Release();
            Assert.True(await attempt);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public async Task UnsupportedEndpointIsRejected()
    {
        var limiter = new CasePackRequestLimiter(new InMemoryCasePackRequestWindowStore(), new AdjustableTime());

        var error = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => limiter.TryRecordAttemptAsync("user-a", "unknown-endpoint", TestContext.Current.CancellationToken));

        Assert.Equal("endpoint", error.ParamName);
    }

    [Fact]
    public void RegistrationUsesTheConfiguredCaseStateProvider()
    {
        var fileConfiguration = new ConfigurationBuilder().Build();
        var fileServices = new ServiceCollection();
        fileServices.AddSingleton<TimeProvider>(new AdjustableTime());
        fileServices.AddCasePackRequestLimiter(fileConfiguration);
        using (var fileProvider = fileServices.BuildServiceProvider())
        {
            Assert.IsType<InMemoryCasePackRequestWindowStore>(
                fileProvider.GetRequiredService<ICasePackRequestWindowStore>());
            Assert.IsType<CasePackRequestLimiter>(fileProvider.GetRequiredService<CasePackRequestLimiter>());
        }

        var missingConnection = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Persistence:CaseStateProvider"] = "Sql" })
            .Build();
        Assert.Throws<InvalidOperationException>(
            () => new ServiceCollection().AddCasePackRequestLimiter(missingConnection));

        const string connectionString =
            "Server=tcp:case-state.database.windows.net,1433;Database=casestate;Encrypt=True;Authentication=Active Directory Managed Identity;";
        var sqlConfiguration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Persistence:CaseStateProvider"] = "Sql",
                ["ConnectionStrings:CaseState"] = connectionString,
            })
            .Build();
        var sqlServices = new ServiceCollection();
        sqlServices.AddCasePackRequestLimiter(sqlConfiguration);
        using var sqlProvider = sqlServices.BuildServiceProvider();

        Assert.IsType<SqlCasePackRequestWindowStore>(
            sqlProvider.GetRequiredService<ICasePackRequestWindowStore>());
    }

    [Fact]
    public async Task AC029_ConcurrentReadAdmissionIsAtomic()
    {
        var time = new AdjustableTime();
        var store = new InMemoryCasePackRequestWindowStore();
        var limiter = new CasePackRequestLimiter(store, time);
        for (var attempt = 0; attempt < CasePackRequestLimiter.MaxRequests - 1; attempt++)
            Assert.True(await limiter.TryRecordAttemptAsync("user-a", CasePackRequestLimiter.CaseListEndpoint, TestContext.Current.CancellationToken));

        var ready = 0;
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<bool> ConcurrentAttempt()
        {
            if (Interlocked.Increment(ref ready) == 2) start.TrySetResult();
            await start.Task;
            return await limiter.TryRecordAttemptAsync("user-a", CasePackRequestLimiter.CaseListEndpoint);
        }
        var results = await Task.WhenAll(ConcurrentAttempt(), ConcurrentAttempt());
        Assert.Equal(1, results.Count(result => result));
        Assert.Equal(1, results.Count(result => !result));
        Assert.Equal(CasePackRequestLimiter.MaxRequests,
            store.ActiveCount("user-a", CasePackRequestLimiter.CaseListEndpoint, Now));

        var racingStore = new RacingStore();
        var racingLimiter = new CasePackRequestLimiter(racingStore, time);
        for (var attempt = 0; attempt < CasePackRequestLimiter.MaxRequests - 1; attempt++)
            Assert.True(await racingLimiter.TryRecordAttemptAsync("user-a", CasePackRequestLimiter.CaseListEndpoint, TestContext.Current.CancellationToken));

        Assert.False(await racingLimiter.TryRecordAttemptAsync("user-a", CasePackRequestLimiter.CaseListEndpoint, TestContext.Current.CancellationToken));
        Assert.Equal(CasePackRequestLimiter.MaxRequests, racingStore.Count);
    }

    [Theory]
    [InlineData("/api/v1/cases", "case-list")]
    [InlineData("/api/v1/cases/cp-case-a/scene", "scene")]
    public async Task AC029_ReadRoutesReturn429WithoutCaseDataWhenWindowIsFull(string path, string endpoint)
    {
        var time = new AdjustableTime();
        var store = new InMemoryCasePackRequestWindowStore();
        for (var attempt = 0; attempt < CasePackRequestLimiter.MaxRequests; attempt++)
            Assert.True(await store.TryRecordAttemptAsync("user-a", endpoint, Now, CancellationToken.None));

        using var factory = ReadFactory(store, time);
        using var client = factory.CreateClient();
        var sessions = factory.Services.GetRequiredService<DemoSessionStore>();
        var session = sessions.Create(new DemoUser("user-a", "Reader", "presenter", ["cp-case-a"]));
        client.DefaultRequestHeaders.Add("Cookie", $"{DemoAuthEndpoints.CookieName}={session.Id}");

        using var response = await client.GetAsync(path, TestContext.Current.CancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        using var json = JsonDocument.Parse(responseBody);
        var root = json.RootElement;
        Assert.Equal(2, root.EnumerateObject().Count());
        Assert.Equal(1, root.GetProperty("contractVersion").GetInt32());
        var error = root.GetProperty("error");
        Assert.Equal(2, error.EnumerateObject().Count());
        Assert.Equal("rate_limit_exceeded", error.GetProperty("code").GetString());
        Assert.Equal("rate_limit_exceeded", error.GetProperty("message").GetString());
    }

    [Fact]
    public async Task AC029_CaseListReturnsOnlyCasesInAuthenticatedSessionScope()
    {
        var time = new AdjustableTime();
        using var factory = ReadFactory(new InMemoryCasePackRequestWindowStore(), time);
        using var client = factory.CreateClient();
        var snapshot = factory.Services.GetRequiredService<IAircraftCasePackSnapshotStore>().Read();
        Assert.NotNull(snapshot);
        Assert.True(snapshot.Cases.Count > 1);
        var visibleCase = snapshot.Cases[0];
        var session = factory.Services.GetRequiredService<DemoSessionStore>()
            .Create(new DemoUser("user-a", "Reader", "presenter", [visibleCase.CaseId]));
        client.DefaultRequestHeaders.Add("Cookie", $"{DemoAuthEndpoints.CookieName}={session.Id}");
        var caseStore = factory.Services.GetRequiredService<ICaseStateStore>();

        using var response = await client.GetAsync("/api/v1/cases", TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(body);
        var root = json.RootElement;
        Assert.Equal(3, root.EnumerateObject().Count());
        Assert.Equal(1, root.GetProperty("contractVersion").GetInt32());
        Assert.Equal(snapshot.PackVersion, root.GetProperty("packVersion").GetString());
        var cases = root.GetProperty("cases");
        Assert.Equal(1, cases.GetArrayLength());
        var resultCase = cases[0];
        Assert.Equal(new[]
        {
            "activityId", "aircraftCategory", "capabilityLabel", "caseId", "caseRevision",
            "currentRunId", "name", "nextAction", "owner", "status",
        }, resultCase.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(visibleCase.CaseId, resultCase.GetProperty("caseId").GetString());
        Assert.All(new[] { "synthetic", "integrations", "simulatedDelivery", "scenarioDate" },
            property => Assert.False(resultCase.TryGetProperty(property, out _)));
        var owner = caseStore.OwnerOf(visibleCase.CaseId);
        var expectedRevision = owner is null
            ? 0L
            : caseStore.Read(caseStore.AuthorizeCase(visibleCase.CaseId, owner)).Revision;
        Assert.Equal(expectedRevision, resultCase.GetProperty("caseRevision").GetInt64());
        Assert.Equal(6, resultCase.GetProperty("status").EnumerateObject().Count());
    }

    [Fact]
    public async Task AC029_SceneReturnsThePublishedSceneForAnInScopeCase()
    {
        var time = new AdjustableTime();
        using var factory = ReadFactory(new InMemoryCasePackRequestWindowStore(), time);
        using var client = factory.CreateClient();
        var snapshot = factory.Services.GetRequiredService<IAircraftCasePackSnapshotStore>().Read();
        Assert.NotNull(snapshot);
        var sceneCase = snapshot.Cases.First(scene =>
            scene.Components.Count > 0 && scene.Documents.Count > 0);
        var caseStore = factory.Services.GetRequiredService<ICaseStateStore>();
        if (caseStore.OwnerOf(sceneCase.CaseId) is null)
        {
            var scope = caseStore.CreateCase(sceneCase.CaseId, "user-a");
            caseStore.Commit(scope, 0, new CaseCommit(
                CaseStateStore.CreateBasisVersion(1, "current basis", string.Empty),
                null, "user-a", "scene-ready", "seeded", At: Now));
        }
        var session = factory.Services.GetRequiredService<DemoSessionStore>()
            .Create(new DemoUser("user-a", "Reader", "presenter", [sceneCase.CaseId]));
        client.DefaultRequestHeaders.Add("Cookie", $"{DemoAuthEndpoints.CookieName}={session.Id}");

        using var response = await client.GetAsync(
            $"/api/v1/cases/{sceneCase.CaseId}/scene", TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(body);
        var root = json.RootElement;
        Assert.Equal(10, root.EnumerateObject().Count());
        Assert.Equal(1, root.GetProperty("contractVersion").GetInt32());
        Assert.Equal(snapshot.PackVersion, root.GetProperty("packVersion").GetString());
        var resultCase = root.GetProperty("case");
        Assert.Equal(sceneCase.CaseId, resultCase.GetProperty("caseId").GetString());
        Assert.False(resultCase.TryGetProperty("synthetic", out _));
        Assert.False(root.TryGetProperty("scenarioDate", out _));
        Assert.False(root.GetProperty("canResetBlockedVariant").GetBoolean());
        Assert.Empty(root.GetProperty("allowedActions").EnumerateArray());
        Assert.Equal(4, root.GetProperty("objects").GetArrayLength());
        Assert.Equal(0, root.GetProperty("history").GetArrayLength());
    }

    [Fact]
    public async Task AC029_SceneDoesNotReturnMissingOrOutOfScopeCases()
    {
        var time = new AdjustableTime();
        using var factory = ReadFactory(new InMemoryCasePackRequestWindowStore(), time);
        using var client = factory.CreateClient();
        var snapshot = factory.Services.GetRequiredService<IAircraftCasePackSnapshotStore>().Read();
        Assert.NotNull(snapshot);
        var existingCaseId = snapshot.Cases[0].CaseId;
        var session = factory.Services.GetRequiredService<DemoSessionStore>()
            .Create(new DemoUser("user-a", "Reader", "presenter", []));
        client.DefaultRequestHeaders.Add("Cookie", $"{DemoAuthEndpoints.CookieName}={session.Id}");

        foreach (var caseId in new[] { existingCaseId, "not-published" })
        {
            using var response = await client.GetAsync(
                $"/api/v1/cases/{caseId}/scene", TestContext.Current.CancellationToken);
            var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Equal("{\"contractVersion\":1,\"error\":{\"code\":\"not_found\",\"message\":\"Not found.\"}}", body);
        }
    }

    [Fact]
    public async Task SqlStorePersistsAttemptsAndExcludesTheExactExpiryBoundary()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        var options = new DbContextOptionsBuilder<CaseStateDbContext>().UseSqlite(connection).Options;
        await using (var db = new CaseStateDbContext(options))
            await db.Database.MigrateAsync(cancellationToken: TestContext.Current.CancellationToken);

        var store = new SqlCasePackRequestWindowStore(options);
        for (var attempt = 0; attempt < CasePackRequestLimiter.MaxRequests; attempt++)
        {
            Assert.True(await store.TryRecordAttemptAsync(
                "user-a", CasePackRequestLimiter.SceneEndpoint, Now, CancellationToken.None));
        }

        Assert.False(await store.TryRecordAttemptAsync(
            "user-a", CasePackRequestLimiter.SceneEndpoint, Now, CancellationToken.None));
        Assert.True(await store.TryRecordAttemptAsync(
            "user-a", CasePackRequestLimiter.SceneEndpoint,
            Now + CasePackRequestLimiter.RollingWindow, CancellationToken.None));
    }

    [Fact]
    public async Task SqlStoreReusesExpiredAttemptsWithoutDeletingRows()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        var options = new DbContextOptionsBuilder<CaseStateDbContext>().UseSqlite(connection).Options;
        await using (var db = new CaseStateDbContext(options))
        {
            await db.Database.MigrateAsync(cancellationToken: TestContext.Current.CancellationToken);
            // The deployed app identity has no DELETE grant on this table.
            await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER deny_request_window_delete BEFORE DELETE ON case_pack_request_windows BEGIN SELECT RAISE(ABORT, 'DELETE permission denied'); END;", cancellationToken: TestContext.Current.CancellationToken);
        }

        var store = new SqlCasePackRequestWindowStore(options);
        for (var attempt = 0; attempt < CasePackRequestLimiter.MaxRequests; attempt++)
            Assert.True(await store.TryRecordAttemptAsync(
                "user-a", CasePackRequestLimiter.SceneEndpoint, Now, CancellationToken.None));
        Assert.False(await store.TryRecordAttemptAsync(
            "user-a", CasePackRequestLimiter.SceneEndpoint, Now, CancellationToken.None));

        var later = Now + CasePackRequestLimiter.RollingWindow;
        Assert.True(await store.TryRecordAttemptAsync(
            "user-b", CasePackRequestLimiter.CaseListEndpoint, later, CancellationToken.None));

        await using (var db = new CaseStateDbContext(options))
        {
            Assert.Equal(CasePackRequestLimiter.MaxRequests + 1, await db.CasePackRequestWindows.CountAsync(cancellationToken: TestContext.Current.CancellationToken));
            var hash = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("user-b"));
            Assert.Equal(1, await db.CasePackRequestWindows.CountAsync(row =>
                row.UserHash == hash && row.Endpoint == CasePackRequestLimiter.CaseListEndpoint
                && row.RequestedAtTicks == later.UtcDateTime.Ticks, cancellationToken: TestContext.Current.CancellationToken));
        }
    }

    [Fact]
    public async Task SqliteMigrationCanDropTheRequestWindowTable()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        var options = new DbContextOptionsBuilder<CaseStateDbContext>().UseSqlite(connection).Options;
        await using var db = new CaseStateDbContext(options);
        await db.Database.MigrateAsync(cancellationToken: TestContext.Current.CancellationToken);

        await db.GetService<IMigrator>().MigrateAsync("20261019120000_AddCaseHistory", TestContext.Current.CancellationToken);

        var tableCount = await db.Database.SqlQueryRaw<int>(
                "SELECT COUNT(*) AS Value FROM sqlite_master WHERE type = 'table' AND name = 'case_pack_request_windows'")
            .SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(0, tableCount);
    }
}
