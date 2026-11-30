using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AirlineDemo.Api.Auth;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AirlineDemo.Api.Tests;

public sealed class AuthBoundaryTests
{
    private const string Passcode = "test-passcode";

    private sealed record Session(string Cookie, string Csrf);

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan duration) => _now += duration;
    }

    private static WebApplicationFactory<Program> CreateFactory()
    {
        var path = CaseSeed.CreateFile();
        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Demo:Passcode"] = Passcode,
                    ["Persistence:CaseStateProvider"] = "File",
                    ["CaseState:Path"] = path,
                })));
    }

    private static Task<HttpResponseMessage> SignInRawAsync(HttpClient client, string? userId, string? passcode, CancellationToken ct) =>
        client.PostAsJsonAsync("/api/auth/sign-in", new { userId, passcode }, ct);

    private static async Task<Session> SignInAsync(HttpClient client, string userId, CancellationToken ct)
    {
        using var response = await SignInRawAsync(client, userId, Passcode, ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var cookie = response.Headers.GetValues("Set-Cookie").Single().Split(';')[0];
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        return new Session(cookie, body.GetProperty("csrfToken").GetString()!);
    }

    private static Task<HttpResponseMessage> SendAsync(
        HttpClient client, HttpMethod method, string url, Session? session, bool withCsrf, object? body, CancellationToken ct)
    {
        var request = new HttpRequestMessage(method, url);
        if (session is not null) request.Headers.Add("Cookie", session.Cookie);
        if (session is not null && withCsrf) request.Headers.Add("X-CSRF-Token", session.Csrf);
        if (body is not null) request.Content = JsonContent.Create(body);
        return client.SendAsync(request, ct);
    }

    private static async Task<int> RevisionAsync(HttpClient client, Session reader, string caseId, CancellationToken ct)
    {
        using var response = await SendAsync(client, HttpMethod.Get, $"/api/cases/{caseId}", reader, false, null, ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("revision").GetInt32();
    }

    [Fact]
    public async Task Successful_sign_in_issues_host_prefixed_strict_http_only_secure_cookie()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();
        using var response = await SignInRawAsync(client, "reviewer", Passcode, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var setCookie = response.Headers.GetValues("Set-Cookie").Single().ToLowerInvariant();
        Assert.StartsWith("__host-demo-session=", setCookie);
        Assert.Contains("httponly", setCookie);
        Assert.Contains("secure", setCookie);
        Assert.Contains("samesite=strict", setCookie);
    }

    [Fact]
    public async Task Current_session_returns_the_existing_session_and_token_without_caching_or_rotation()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var ct = TestContext.Current.CancellationToken;
        var presenter = await SignInAsync(client, "presenter", ct);

        using var response = await SendAsync(client, HttpMethod.Get, "/api/auth/session", presenter, false, null, ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.False(response.Headers.Contains("Set-Cookie"));
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        Assert.Equal("presenter", body.GetProperty("id").GetString());
        Assert.Equal("presenter", body.GetProperty("role").GetString());
        Assert.False(string.IsNullOrEmpty(body.GetProperty("displayName").GetString()));
        Assert.Equal(JsonValueKind.Array, body.GetProperty("caseScopes").ValueKind);
        Assert.Equal(presenter.Csrf, body.GetProperty("csrfToken").GetString());
        Assert.Equal(5, body.EnumerateObject().Count());

        var recovered = new Session(presenter.Cookie, body.GetProperty("csrfToken").GetString()!);
        using var signOut = await SendAsync(client, HttpMethod.Post, "/api/auth/sign-out", recovered, true, null, ct);
        Assert.Equal(HttpStatusCode.NoContent, signOut.StatusCode);
    }

    [Fact]
    public async Task Current_session_rejects_missing_and_expired_sessions_without_caching()
    {
        var clock = new ManualClock();
        using var factory = CreateFactory().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<TimeProvider>(clock)));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var ct = TestContext.Current.CancellationToken;
        using var missing = await SendAsync(client, HttpMethod.Get, "/api/auth/session", null, false, null, ct);
        Assert.Equal(HttpStatusCode.Unauthorized, missing.StatusCode);
        Assert.True(missing.Headers.CacheControl?.NoStore);
        Assert.False(missing.Headers.Contains("Set-Cookie"));

        var presenter = await SignInAsync(client, "presenter", ct);
        clock.Advance(DemoSessionStore.Lifetime);
        using var expired = await SendAsync(client, HttpMethod.Get, "/api/auth/session", presenter, false, null, ct);
        Assert.Equal(HttpStatusCode.Unauthorized, expired.StatusCode);
        Assert.True(expired.Headers.CacheControl?.NoStore);
        Assert.False(expired.Headers.Contains("Set-Cookie"));
    }

    [Fact]
    public async Task Wrong_passcode_or_unknown_user_gets_generic_failure_without_cookie()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();
        var ct = TestContext.Current.CancellationToken;
        using var wrongPasscode = await SignInRawAsync(client, "reviewer", "nope", ct);
        using var unknownUser = await SignInRawAsync(client, "intruder", Passcode, ct);

        Assert.Equal(HttpStatusCode.Unauthorized, wrongPasscode.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, unknownUser.StatusCode);
        Assert.False(wrongPasscode.Headers.Contains("Set-Cookie"));
        Assert.False(unknownUser.Headers.Contains("Set-Cookie"));
        Assert.Equal(await wrongPasscode.Content.ReadAsStringAsync(ct), await unknownUser.Content.ReadAsStringAsync(ct));
    }

    [Fact]
    public async Task Repeated_wrong_passcodes_lock_out_even_the_correct_passcode()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();
        var ct = TestContext.Current.CancellationToken;
        for (var i = 0; i < 5; i++)
        {
            using var wrong = await SignInRawAsync(client, "reviewer", "nope", ct);
            Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        }

        using var locked = await SignInRawAsync(client, "reviewer", Passcode, ct);
        Assert.Equal(HttpStatusCode.TooManyRequests, locked.StatusCode);
        Assert.False(locked.Headers.Contains("Set-Cookie"));
    }

    [Fact]
    public async Task Protected_read_without_session_is_denied()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/api/cases/case-001", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Presenter_cannot_read_case_outside_their_scope()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();
        var ct = TestContext.Current.CancellationToken;
        var presenter = await SignInAsync(client, "presenter", ct);
        using var outOfScope = await SendAsync(client, HttpMethod.Get, "/api/cases/case-003", presenter, false, null, ct);
        using var inScope = await SendAsync(client, HttpMethod.Get, "/api/cases/case-002", presenter, false, null, ct);

        Assert.Equal(HttpStatusCode.NotFound, outOfScope.StatusCode);
        Assert.Equal(HttpStatusCode.OK, inScope.StatusCode);
    }

    [Fact]
    public async Task Review_without_anti_forgery_token_is_denied_and_changes_nothing()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();
        var ct = TestContext.Current.CancellationToken;
        var reviewer = await SignInAsync(client, "reviewer", ct);
        using var response = await SendAsync(client, HttpMethod.Post, "/api/cases/case-001/reviews",
            reviewer, false, new { expectedRevision = 1, expectedBasisVersion = 1, decision = "accept", reason = "basis reviewed" }, ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(1, await RevisionAsync(client, reviewer, "case-001", ct));
    }

    [Fact]
    public async Task Presenter_review_is_denied_by_role_and_changes_nothing()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();
        var ct = TestContext.Current.CancellationToken;
        var presenter = await SignInAsync(client, "presenter", ct);
        using var response = await SendAsync(client, HttpMethod.Post, "/api/cases/case-001/reviews",
            presenter, true, new { expectedRevision = 1, expectedBasisVersion = 1, decision = "accept", reason = "basis reviewed" }, ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(1, await RevisionAsync(client, presenter, "case-001", ct));
    }

    [Fact]
    public async Task Reviewer_review_outside_scope_is_not_found_and_changes_nothing()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();
        var ct = TestContext.Current.CancellationToken;
        var reviewer = await SignInAsync(client, "reviewer", ct);
        var presenter = await SignInAsync(client, "presenter", ct);
        using var response = await SendAsync(client, HttpMethod.Post, "/api/cases/case-002/reviews",
            reviewer, true, new { expectedRevision = 1, expectedBasisVersion = 1, decision = "accept", reason = "basis reviewed" }, ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(1, await RevisionAsync(client, presenter, "case-002", ct));
    }

    [Fact]
    public async Task Stale_revision_review_is_rejected_and_changes_nothing()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();
        var ct = TestContext.Current.CancellationToken;
        var reviewer = await SignInAsync(client, "reviewer", ct);
        using var response = await SendAsync(client, HttpMethod.Post, "/api/cases/case-001/reviews",
            reviewer, true, new { expectedRevision = 0, expectedBasisVersion = 1, decision = "accept", reason = "basis reviewed" }, ct);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(1, await RevisionAsync(client, reviewer, "case-001", ct));
    }

    [Fact]
    public async Task Reviewer_with_valid_session_and_token_records_review_and_advances_revision()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();
        var ct = TestContext.Current.CancellationToken;
        var reviewer = await SignInAsync(client, "reviewer", ct);
        using var response = await SendAsync(client, HttpMethod.Post, "/api/cases/case-001/reviews",
            reviewer, true, new { expectedRevision = 1, expectedBasisVersion = 1, decision = "accept", reason = "basis reviewed" }, ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, await RevisionAsync(client, reviewer, "case-001", ct));
    }

    [Fact]
    public async Task Sign_out_invalidates_session_and_requires_anti_forgery()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();
        var ct = TestContext.Current.CancellationToken;
        var presenter = await SignInAsync(client, "presenter", ct);
        using var noToken = await SendAsync(client, HttpMethod.Post, "/api/auth/sign-out", presenter, false, null, ct);
        using var signOut = await SendAsync(client, HttpMethod.Post, "/api/auth/sign-out", presenter, true, null, ct);
        using var afterSignOut = await SendAsync(client, HttpMethod.Get, "/api/cases/case-001", presenter, false, null, ct);

        Assert.Equal(HttpStatusCode.Forbidden, noToken.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, signOut.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, afterSignOut.StatusCode);
    }

    [Fact]
    public async Task Switch_user_with_session_and_token_issues_a_session_for_the_target_user()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();
        var ct = TestContext.Current.CancellationToken;
        var presenter = await SignInAsync(client, "presenter", ct);

        using var switchResponse = await SendAsync(client, HttpMethod.Post, "/api/auth/switch-user",
            presenter, true, new { userId = "exec-1" }, ct);
        Assert.Equal(HttpStatusCode.OK, switchResponse.StatusCode);

        var setCookie = switchResponse.Headers.GetValues("Set-Cookie").Single();
        var cookieValue = setCookie.Split(';')[0];
        var attributes = setCookie.ToLowerInvariant();
        Assert.StartsWith("__host-demo-session=", attributes);
        Assert.Contains("httponly", attributes);
        Assert.Contains("secure", attributes);
        Assert.Contains("samesite=strict", attributes);
        Assert.Contains("path=/", attributes);

        var body = await switchResponse.Content.ReadFromJsonAsync<JsonElement>(ct);
        Assert.Equal("exec-1", body.GetProperty("id").GetString());
        Assert.Equal("Executive observer", body.GetProperty("displayName").GetString());
        Assert.Equal("executive", body.GetProperty("role").GetString());
        Assert.Equal(new[] { "cp-case-a", "cp-case-b", "cp-case-c" },
            body.GetProperty("caseScopes").EnumerateArray().Select(x => x.GetString()).ToArray());
        var csrfToken = body.GetProperty("csrfToken").GetString();
        Assert.False(string.IsNullOrEmpty(csrfToken));

        var executive = new Session(cookieValue, csrfToken!);
        using var denied = await SendAsync(client, HttpMethod.Get, "/api/cases/case-001",
            executive, false, null, ct);
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);

        using var signOut = await SendAsync(client, HttpMethod.Post, "/api/auth/sign-out",
            executive, true, null, ct);
        Assert.Equal(HttpStatusCode.NoContent, signOut.StatusCode);
    }

    [Fact]
    public async Task Switch_user_invalidates_the_previous_session()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();
        var ct = TestContext.Current.CancellationToken;
        var oldPresenter = await SignInAsync(client, "presenter", ct);

        using var switched = await SendAsync(client, HttpMethod.Post, "/api/auth/switch-user",
            oldPresenter, true, new { userId = "exec-1" }, ct);
        Assert.Equal(HttpStatusCode.OK, switched.StatusCode);

        using var oldRequest = await SendAsync(client, HttpMethod.Get, "/api/cases/case-001",
            oldPresenter, false, null, ct);
        Assert.Equal(HttpStatusCode.Unauthorized, oldRequest.StatusCode);
        Assert.Equal("{\"error\":\"Not signed in.\"}", await oldRequest.Content.ReadAsStringAsync(ct));
    }

    [Theory]
    [InlineData("no-session", 401, "{\"error\":\"Not signed in.\"}")]
    [InlineData("no-token", 403, "{\"error\":\"Anti-forgery validation failed.\"}")]
    [InlineData("wrong-token", 403, "{\"error\":\"Anti-forgery validation failed.\"}")]
    [InlineData("unknown-user", 400, "{\"error\":\"Unknown user.\"}")]
    [InlineData("empty-user", 400, "{\"error\":\"Unknown user.\"}")]
    public async Task Switch_user_rejections_keep_the_current_session(string scenario, int status, string expectedJson)
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();
        var ct = TestContext.Current.CancellationToken;
        Session? presenter = null;
        object body = new { userId = "exec-1" };

        if (scenario != "no-session") presenter = await SignInAsync(client, "presenter", ct);
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/switch-user");
        if (presenter is not null) request.Headers.Add("Cookie", presenter.Cookie);
        if (scenario == "wrong-token") request.Headers.Add("X-CSRF-Token", "wrong-token");
        if (scenario == "unknown-user") body = new { userId = "nobody" };
        if (scenario == "empty-user") body = new { userId = "" };
        if (scenario != "no-session" && scenario != "no-token" && scenario != "wrong-token")
            request.Headers.Add("X-CSRF-Token", presenter!.Csrf);
        request.Content = JsonContent.Create(body);

        using var response = await client.SendAsync(request, ct);
        Assert.Equal((HttpStatusCode)status, response.StatusCode);
        Assert.Equal(expectedJson, await response.Content.ReadAsStringAsync(ct));
        Assert.False(response.Headers.Contains("Set-Cookie"));

        if (presenter is not null)
        {
            using var stillOriginal = await SendAsync(client, HttpMethod.Get, "/api/cases/case-001",
                presenter, false, null, ct);
            Assert.Equal(HttpStatusCode.OK, stillOriginal.StatusCode);
        }
    }

    [Fact]
    public async Task Switching_users_while_signed_in_is_refused()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();
        var ct = TestContext.Current.CancellationToken;
        var presenter = await SignInAsync(client, "presenter", ct);
        using var response = await SendAsync(client, HttpMethod.Post, "/api/auth/sign-in",
            presenter, false, new { userId = "reviewer", passcode = Passcode }, ct);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [Fact]
    public void Passcode_failures_preserve_locked_entries_at_capacity_and_fail_closed_for_new_sources()
    {
        var clock = new ManualClock();
        var throttle = new PasscodeThrottle(clock);
        for (var index = 0; index < PasscodeThrottle.MaxTrackedSources; index++)
            throttle.RecordFailure($"source-{index}");
        for (var index = 1; index < PasscodeThrottle.MaxFailures; index++)
            throttle.RecordFailure("source-0");

        throttle.RecordFailure("overflow-source");
        Assert.True(throttle.IsLocked("source-0"));
        Assert.True(throttle.IsLocked("overflow-source"));

        clock.Advance(PasscodeThrottle.Window);
        Assert.False(throttle.IsLocked("overflow-source"));
    }

    [Fact]
    public void Session_store_evicts_only_the_oldest_active_session_at_capacity()
    {
        var clock = new ManualClock();
        var store = new DemoSessionStore(clock);
        var oldest = store.Create(new DemoUser("oldest", "Oldest", "presenter", ["case-001"]));
        clock.Advance(TimeSpan.FromSeconds(1));
        for (var index = 1; index < DemoSessionStore.MaxSessions; index++)
            store.Create(new DemoUser($"session-{index}", "Session", "presenter", ["case-001"]));

        var replacement = store.Create(new DemoUser("replacement", "Replacement", "presenter", ["case-001"]));
        Assert.Null(store.Find(oldest.Id));
        Assert.NotNull(store.Find(replacement.Id));

        clock.Advance(DemoSessionStore.Lifetime);
        var afterExpiry = store.Create(new DemoUser("after-expiry", "After expiry", "presenter", ["case-001"]));
        Assert.NotNull(store.Find(afterExpiry.Id));
    }
}
