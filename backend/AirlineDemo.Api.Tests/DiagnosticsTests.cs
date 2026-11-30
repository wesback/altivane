using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Text.Json.Nodes;
using AirlineDemo.Api.Diagnostics;
using AirlineDemo.Api.Evaluation;
using AirlineDemo.Api.Foundry;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace AirlineDemo.Api.Tests;

[Collection("Telemetry listeners")]
public sealed class DiagnosticsTests
{
    private static readonly IReadOnlySet<string> TestApprovedSourceAttributes =
        new HashSet<string>(["case.id", "event.outcome"], StringComparer.Ordinal);
    private const string Passcode = "SENTINEL-PASSCODE-7731";
    private const string CookieValue = "SENTINEL-COOKIE-VALUE";
    private const string BearerValue = "SENTINEL-BEARER-VALUE";
    private const string Jwt = "xyzabc12.payload123.signature99";
    private const string PromptText = "SENTINEL-PROMPT-TEXT";
    private const string DocumentText = "SENTINEL-DOCUMENT-TEXT";

    private static readonly string[] SensitiveEntryNames =
    [
        "prompt", "gen_ai.prompt", "gen_ai.content.prompt", "document", "document.text", "document.content",
        "evidence.text", "passcode", "cookie", "set-cookie", "authorization", "token", "access_token",
        "refresh_token", "password", "secret", "email", "user.email", "user.name", "phone", "address",
        "http.request.header.cookie", "http.request.header.authorization", "enduser.id", "user.id",
    ];

    private static IConfiguration Config(string? connectionString) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(connectionString is null
                ? new Dictionary<string, string?>()
                : new Dictionary<string, string?> { [DiagnosticsSetup.ConnectionStringSetting] = connectionString })
            .Build();

    [Fact]
    public void ApplicationInsights_exporters_follow_connection_string_configuration()
    {
        var previous = Environment.GetEnvironmentVariable(DiagnosticsSetup.ConnectionStringSetting);
        try
        {
            Environment.SetEnvironmentVariable(DiagnosticsSetup.ConnectionStringSetting, "InstrumentationKey=00000000-0000-0000-0000-000000000000");
            var services = new ServiceCollection();
            services.AddAirlineDiagnostics(
                new ConfigurationBuilder().AddEnvironmentVariables().Build(),
                static () => throw new InvalidOperationException("Credential must remain lazy."));

            using var provider = services.BuildServiceProvider();
            var loggerFactory = provider.GetRequiredService<ILoggerFactory>();
            var tracerProvider = provider.GetRequiredService<TracerProvider>();
            var meterProvider = provider.GetRequiredService<MeterProvider>();

            Assert.True(ContainsObjectOfType(loggerFactory, "AzureMonitorLogExporter"), "Log exporter was not registered.");
            Assert.True(ContainsObjectOfType(tracerProvider, "AzureMonitorTraceExporter"), "Trace exporter was not registered.");
            Assert.True(ContainsObjectOfType(meterProvider, "AzureMonitorMetricExporter"), "Metric exporter was not registered.");
            Assert.True(HasAadEnabledTransmitter(loggerFactory), "Log exporter Entra credential was not configured.");
            Assert.True(HasAadEnabledTransmitter(tracerProvider), "Trace exporter Entra credential was not configured.");
            Assert.True(HasAadEnabledTransmitter(meterProvider), "Metric exporter Entra credential was not configured.");
        }
        finally
        {
            Environment.SetEnvironmentVariable(DiagnosticsSetup.ConnectionStringSetting, previous);
        }
    }

    [Fact]
    public void Trace_pipeline_preserves_supervisor_span_names()
    {
        var captured = new List<Activity>();
        using var source = new ActivitySource(TelemetryRedaction.ServiceName);
        using var provider = Sdk.CreateTracerProviderBuilder()
            .AddSource(TelemetryRedaction.ServiceName)
            .AddRedaction(TestApprovedSourceAttributes)
            .AddProcessor(new CaptureActivities(captured))
            .Build();

        using (source.StartActivity("invoke_supervisor"))
        {
        }
        using (TelemetryRedaction.StartManagedOperation(
            "invoke_supervisor",
            new ManagedAgentTarget("return-supervisor", "1", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")))
        {
        }

        Assert.Equal(["invoke_supervisor", "invoke.supervisor"], captured.Select(activity => activity.DisplayName).ToArray());
    }

    [Fact]
    public void Exporters_are_not_registered_when_connection_string_is_absent()
    {
        var previous = Environment.GetEnvironmentVariable(DiagnosticsSetup.ConnectionStringSetting);
        try
        {
            Environment.SetEnvironmentVariable(DiagnosticsSetup.ConnectionStringSetting, null);
            var services = new ServiceCollection();
            services.AddAirlineDiagnostics(
                new ConfigurationBuilder().AddEnvironmentVariables().Build(),
                static () => throw new InvalidOperationException("Credential must remain lazy."));

            using var provider = services.BuildServiceProvider();
            Assert.Empty(services);
            Assert.Null(provider.GetService<ILoggerFactory>());
            Assert.Null(provider.GetService<TracerProvider>());
            Assert.Null(provider.GetService<MeterProvider>());
        }
        finally
        {
            Environment.SetEnvironmentVariable(DiagnosticsSetup.ConnectionStringSetting, previous);
        }
    }

    // Walks the object graph of a built provider and reports whether an object of the exporter type is reachable.
    // The exporter is found through the processors that hold it, not through any flag set by the setup code.
    private static bool ContainsObjectOfType(object root, string typeNameFragment) =>
        FindObjectOfType(root, typeNameFragment) is not null;

    private static bool HasAadEnabledTransmitter(object root)
    {
        var transmitter = FindObjectOfType(root, "AzureMonitorTransmitter");
        if (transmitter is null) return false;
        var field = transmitter.GetType().GetField(
            "_isAadEnabled",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        return field?.GetValue(transmitter) is true;
    }

    private static object? FindObjectOfType(object root, string typeNameFragment)
    {
        var visited = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<(object Value, int Depth)>();
        pending.Push((root, 0));
        while (pending.Count > 0)
        {
            var (value, depth) = pending.Pop();
            if (!visited.Add(value))
            {
                continue;
            }

            if ((value.GetType().FullName ?? string.Empty).Contains(typeNameFragment, StringComparison.Ordinal))
            {
                return value;
            }

            if (depth >= 16)
            {
                continue;
            }

            if (value is Array array)
            {
                foreach (var item in array)
                {
                    if (item is not null && IsWalkable(item))
                    {
                        pending.Push((item, depth + 1));
                    }
                }
                continue;
            }

            for (var type = value.GetType(); type is not null && type != typeof(object); type = type.BaseType)
            {
                foreach (var field in type.GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic))
                {
                    if (field.FieldType.IsValueType)
                    {
                        continue;
                    }

                    var child = field.GetValue(value);
                    if (child is not null && IsWalkable(child))
                    {
                        pending.Push((child, depth + 1));
                    }
                }
            }
        }

        return null;
    }

    private static bool IsWalkable(object value)
    {
        if (value is Array)
        {
            return true;
        }

        var name = value.GetType().FullName ?? string.Empty;
        return name.StartsWith("OpenTelemetry", StringComparison.Ordinal)
            || name.StartsWith("Azure.Monitor", StringComparison.Ordinal)
            || name.StartsWith("Azure.Core", StringComparison.Ordinal)
            || name.StartsWith("AirlineDemo.Api.Diagnostics", StringComparison.Ordinal)
            || name.StartsWith("Microsoft.Extensions.Logging", StringComparison.Ordinal)
            || name.StartsWith("System.Collections", StringComparison.Ordinal)
            || name.StartsWith("System.Diagnostics", StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("prompt")]
    [InlineData("Document")]
    [InlineData("passcode")]
    [InlineData("cookie")]
    [InlineData("authorization")]
    [InlineData("__Host-session")]
    [InlineData(".AspNetCore.Cookies")]
    public void Sensitive_keys_are_redacted(string key)
    {
        Assert.Equal(RedactionFilter.Redacted, RedactionFilter.RedactValue(key, "anything"));
    }

    [Fact]
    public void Bearer_token_and_jwt_values_are_redacted_by_shape()
    {
        Assert.DoesNotContain(BearerValue, RedactionFilter.RedactValue("note", $"Bearer {BearerValue}")!);
        Assert.DoesNotContain("xyzabc12", RedactionFilter.RedactValue("note", $"token {Jwt} end")!);
    }

    [Fact]
    public void Jwt_with_header_not_starting_with_e_is_redacted()
    {
        var jwt = "xyzabc12.payload123.signature99";
        Assert.DoesNotContain(jwt, RedactionFilter.RedactValue("note", jwt)!);
    }

    [Fact]
    public void Unrelated_safe_metadata_is_preserved()
    {
        Assert.Equal("case-42", RedactionFilter.RedactValue("case.id", "case-42"));
        Assert.Equal("trace-abcd1234", RedactionFilter.RedactValue("trace.id", "trace-abcd1234"));
        Assert.Equal("v1.2.3", RedactionFilter.RedactValue("service.version", "v1.2.3"));
    }

    [Fact]
    public void Log_properties_and_scopes_redact_sensitive_values_and_keep_safe_metadata()
    {
        var captured = new List<CapturedLog>();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.AddOpenTelemetry(o =>
        {
            o.IncludeFormattedMessage = true;
            o.IncludeScopes = true;
            o.AddRedaction(TestApprovedSourceAttributes);
            o.AddProcessor(new CaptureLogs(captured));
        }));

        using var provider = services.BuildServiceProvider();
        var logger = provider.GetRequiredService<ILogger<DiagnosticsTests>>();

        logger.LogInformation("Case {case.id} state {State}", "case-42", "approved");
        logger.LogInformation(
            "Attempt {Passcode} cookie {Cookie} bearer {Auth} jwt {Jwt} prompt {Prompt} doc {Document}",
            Passcode, CookieValue, $"Bearer {BearerValue}", Jwt, PromptText, DocumentText);
        using (logger.BeginScope(new Dictionary<string, object?>
        {
            ["passcode"] = Passcode,
            ["__Host-session"] = CookieValue,
            [".AspNetCore.Cookies"] = CookieValue,
            ["case.id"] = "scope-case-5521",
            ["event.outcome"] = "success",
        }))
        {
            logger.LogInformation("Scoped event {State}", "approved");
        }

        const string NamedValue = "SENTINEL-NAMED-VALUE";
        var namedEntries = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["case.id"] = "named-case-9",
        };
        foreach (var name in SensitiveEntryNames)
        {
            namedEntries[name] = NamedValue;
        }

        using (logger.BeginScope(namedEntries))
        {
            logger.LogInformation("Named entries {State}", "approved");
        }

        var attributes = string.Join("\n", captured.SelectMany(r => r.Attributes.Select(a => $"{a.Key}={a.Value}")));
        var scopes = string.Join("\n", captured.SelectMany(r => r.Scopes.Select(a => $"{a.Key}={a.Value}")));
        var messages = string.Join("\n", captured.Select(r => r.Message));
        var output = attributes + "\n" + scopes + "\n" + messages;

        Assert.DoesNotContain(Passcode, output);
        Assert.DoesNotContain(CookieValue, output);
        Assert.DoesNotContain(BearerValue, output);
        Assert.DoesNotContain("xyzabc12", output);
        Assert.DoesNotContain(PromptText, output);
        Assert.DoesNotContain(DocumentText, output);
        Assert.DoesNotContain(NamedValue, output);
        Assert.Contains("named-case-9", attributes);
        Assert.Contains("case.id=case-42", attributes);
        Assert.Contains("case.id=scope-case-5521", attributes);
        Assert.Contains("event.outcome=success", attributes);
        Assert.DoesNotContain("approved", attributes);
        Assert.All(captured, r => Assert.Equal("diagnostic event", r.Message));

        // Sensitive entries must be dropped by name, not merely given placeholder values.
        var keys = captured.SelectMany(r => r.Attributes.Select(a => a.Key).Concat(r.Scopes.Select(s => s.Key)))
            .Select(k => k.ToLowerInvariant())
            .ToList();
        foreach (var name in SensitiveEntryNames)
        {
            Assert.DoesNotContain(name, keys);
        }
    }

    [Fact]
    public void Logging_pipeline_omits_formatted_message_and_exception_details_when_no_properties_or_scopes()
    {
        const string ExceptionCanary = "SENTINEL-EXCEPTION-MESSAGE";
        const string InnerCanary = "SENTINEL-INNER-EXCEPTION";

        var captured = new List<CapturedLog>();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.AddOpenTelemetry(o =>
        {
            o.IncludeFormattedMessage = true;
            o.IncludeScopes = true;
            o.AddRedaction(TestApprovedSourceAttributes);
            o.AddProcessor(new CaptureLogs(captured));
        }));

        using var provider = services.BuildServiceProvider();
        var logger = provider.GetRequiredService<ILogger<DiagnosticsTests>>();

        const string FormattedCanary = "SENTINEL-FORMATTED-MESSAGE";
        Exception thrown;
        try
        {
            throw new InvalidOperationException(ExceptionCanary, new IOException(InnerCanary));
        }
        catch (Exception ex)
        {
            thrown = ex;
        }
        Assert.NotNull(thrown.StackTrace);

        // No template arguments: the canary exists only in the rendered text.
        logger.LogError(thrown, $"Operation failed {FormattedCanary}");
        logger.LogError(thrown, "Operation failed");

        // AC-05: every exported record carries the fixed body, whatever the call supplied.
        Assert.Equal(2, captured.Count);
        Assert.All(captured, r => Assert.Equal("diagnostic event", r.Message));

        var output = string.Join("\n", captured.SelectMany(r => r.Attributes.Select(a => $"{a.Key}={a.Value}"))
            .Concat(captured.Select(r => r.Message))
            .Concat(captured.Select(r => r.FormattedMessage ?? string.Empty))
            .Concat(captured.Select(r => r.ExceptionText ?? string.Empty)));
        Assert.DoesNotContain(FormattedCanary, output);
        Assert.DoesNotContain(ExceptionCanary, output);
        Assert.DoesNotContain(InnerCanary, output);
        Assert.DoesNotContain(FormattedCanary, output);
        Assert.DoesNotContain("   at ", output);
        Assert.DoesNotContain("System.InvalidOperationException", output);
        // AC-05: the mapped error.type passes the allowlist and is preserved on records without properties or scopes.
        Assert.All(captured, r => Assert.Contains(r.Attributes, a => a.Key == "error.type" && (string?)a.Value == "invalid-operation"));

        // With structured data, only the allowlisted error.type is exported for the exception.
        captured.Clear();
        // AC-05: the formatted message carries a canary alongside the safe structured property Case.
        logger.LogError(thrown, $"Operation failed {FormattedCanary} for {{case.id}}", "case-42");
        Assert.All(captured, r => Assert.Equal("diagnostic event", r.Message));
        var structured = string.Join("\n", captured.SelectMany(r => r.Attributes.Select(a => $"{a.Key}={a.Value}"))
            .Concat(captured.Select(r => r.Message))
            .Concat(captured.Select(r => r.FormattedMessage ?? string.Empty))
            .Concat(captured.Select(r => r.ExceptionText ?? string.Empty)));
        Assert.Contains("case.id=case-42", structured);
        Assert.Contains("error.type=invalid-operation", structured);
        Assert.DoesNotContain(FormattedCanary, structured);
        Assert.DoesNotContain(ExceptionCanary, structured);
        Assert.DoesNotContain(InnerCanary, structured);
        Assert.DoesNotContain("   at ", structured);
        Assert.DoesNotContain("System.InvalidOperationException", structured);

        // Safe scope metadata with an exception: metadata stays and error.type is preserved.
        captured.Clear();
        using (logger.BeginScope(new List<KeyValuePair<string, object?>> { new("case.id", "case-42") }))
        {
            logger.LogError(thrown, $"Operation failed {FormattedCanary}");
        }
        var scoped = captured.Single();
        Assert.Equal("diagnostic event", scoped.Message);
        Assert.Contains(scoped.Attributes, a => a.Key == "case.id" && (string?)a.Value == "case-42");
        Assert.Contains(scoped.Attributes, a => a.Key == "error.type" && (string?)a.Value == "invalid-operation");
        // AC-05: no captured field (attributes, body, formatted message, exception text) carries the canaries or exception details.
        var scopedOutput = string.Join("\n", scoped.Attributes.Select(a => $"{a.Key}={a.Value}"))
            + "\n" + scoped.Message
            + "\n" + (scoped.FormattedMessage ?? string.Empty)
            + "\n" + (scoped.ExceptionText ?? string.Empty);
        Assert.DoesNotContain(FormattedCanary, scopedOutput);
        Assert.DoesNotContain(ExceptionCanary, scopedOutput);
        Assert.DoesNotContain(InnerCanary, scopedOutput);
        Assert.DoesNotContain("   at ", scopedOutput);
        Assert.DoesNotContain("System.InvalidOperationException", scopedOutput);

        // An error.type value that fails the allowlist rule is omitted.
        captured.Clear();
        logger.Log(
            LogLevel.Error,
            default,
            new List<KeyValuePair<string, object?>> { new("case.id", "case-42"), new("error.type", "CANARY-ERROR") },
            null,
            (_, _) => $"Operation failed {FormattedCanary}");
        var rejected = captured.Single();
        Assert.Equal("diagnostic event", rejected.Message);
        Assert.Contains(rejected.Attributes, a => a.Key == "case.id" && (string?)a.Value == "case-42");
        Assert.DoesNotContain(rejected.Attributes, a => a.Key == "error.type");
        Assert.DoesNotContain("CANARY-ERROR", string.Join("\n", rejected.Attributes.Select(a => $"{a.Key}={a.Value}")));
    }

    [Fact]
    public void Logging_pipeline_omits_interpolated_message_when_only_scopes_are_present_and_keeps_allowlisted_error_type()
    {
        const string FormattedCanary = "SENTINEL-SCOPED-FORMATTED";
        var captured = new List<CapturedLog>();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.AddOpenTelemetry(o =>
        {
            o.IncludeFormattedMessage = true;
            o.IncludeScopes = true;
            o.AddRedaction(TestApprovedSourceAttributes);
            o.AddProcessor(new CaptureLogs(captured));
        }));

        using var provider = services.BuildServiceProvider();
        var logger = provider.GetRequiredService<ILogger<DiagnosticsTests>>();

        using (logger.BeginScope(new List<KeyValuePair<string, object?>> { new("case.id", "case-42") }))
        {
            logger.LogError(new airline.demo.BoomException("ignored"), $"Operation failed {FormattedCanary}");
        }

        var record = captured.Single();
        var output = string.Join("\n", record.Attributes.Select(a => $"{a.Key}={a.Value}")) + "\n" + record.Message;
        Assert.DoesNotContain(FormattedCanary, output);
        Assert.Contains("case.id=case-42", output);
        // AC-05: an error.type that passes the allowlist rule is preserved.
        Assert.Contains("error.type=airline.demo.-boom", output);
        Assert.DoesNotContain("ignored", output);
    }

    [Fact]
    public void Trace_pipeline_redacts_span_tags_and_direct_activity_event_attributes()
    {
        var captured = new List<Activity>();
        using var source = new ActivitySource(TelemetryRedaction.ServiceName);
        using var providers = Sdk.CreateTracerProviderBuilder()
            .AddSource(TelemetryRedaction.ServiceName)
            .AddRedaction(TestApprovedSourceAttributes)
            .AddProcessor(new CaptureActivities(captured))
            .Build();

        using (var activity = source.StartActivity("review"))
        {
            activity!.SetTag("prompt", PromptText);
            activity.SetTag("passcode", Passcode);
            activity.SetTag("cookie", CookieValue);
            activity.SetTag("note", $"Bearer {BearerValue}");
            activity.SetTag(".AspNetCore.Cookies", CookieValue);
            activity.SetTag("__Host-session", CookieValue);
            activity.SetTag("case.id", "case-42");
            activity.AddEvent(new ActivityEvent("exception", tags: new ActivityTagsCollection(new Dictionary<string, object?>
            {
                ["prompt"] = PromptText,
                ["document.text"] = DocumentText,
                ["passcode"] = Passcode,
                ["cookie"] = CookieValue,
                [".AspNetCore.Cookies"] = CookieValue,
                ["note"] = $"Bearer {BearerValue}",
                ["jwt"] = Jwt,
                ["case.id"] = "case-42",
            })));
        }

        var activityRecord = captured.Single();
        var tags = string.Join("\n", activityRecord.TagObjects.Select(t => $"{t.Key}={t.Value}"));

        Assert.DoesNotContain(PromptText, tags);
        Assert.DoesNotContain(Passcode, tags);
        Assert.DoesNotContain(CookieValue, tags);
        Assert.DoesNotContain(BearerValue, tags);
        Assert.Contains("case.id=case-42", tags);
        foreach (var name in new[] { "prompt", "document.text", "passcode", "cookie" })
        {
            Assert.DoesNotContain(activityRecord.TagObjects, t => t.Key == name);
        }
        Assert.DoesNotContain(activityRecord.TagObjects, t => t.Key == "__Host-session");
        Assert.DoesNotContain(activityRecord.TagObjects, t => t.Key == ".AspNetCore.Cookies");

        var eventTags = string.Join("\n", activityRecord.Events.Single().Tags!.Select(t => $"{t.Key}={t.Value}"));
        Assert.DoesNotContain(PromptText, eventTags);
        Assert.DoesNotContain(DocumentText, eventTags);
        Assert.DoesNotContain(Passcode, eventTags);
        Assert.DoesNotContain(CookieValue, eventTags);
        Assert.DoesNotContain(BearerValue, eventTags);
        Assert.DoesNotContain(Jwt, eventTags);
        Assert.Contains("case.id=case-42", eventTags);
        var eventTagList = activityRecord.Events.Single().Tags!.ToList();
        foreach (var name in new[] { "prompt", "document.text", "passcode", "cookie", ".AspNetCore.Cookies" })
        {
            Assert.DoesNotContain(eventTagList, t => t.Key == name);
        }
    }

    [Fact]
    public void Non_string_property_values_are_scrubbed_for_bearer_and_jwt()
    {
        var holder = new Holder($"Bearer {BearerValue}", Jwt);
        var attributes = RedactionFilter.RedactAttributes(new[] { new KeyValuePair<string, object?>("holder", holder) });
        var text = string.Join("\n", attributes.Select(a => $"{a.Key}={a.Value}"));

        Assert.DoesNotContain(BearerValue, text);
        Assert.DoesNotContain("xyzabc12", text);
    }

    [Fact]
    public async Task ManagedTelemetry_MetadataOnlyAtExporterBoundary()
    {
        const string responseId = "resp_telemetry_456";
        const string prompt = "SENTINEL-MANAGED-PROMPT";
        const string output = "SENTINEL-MANAGED-OUTPUT";
        const string exceptionText = "SENTINEL-MANAGED-EXCEPTION";
        const string eventName = "SENTINEL-MANAGED-EVENT-NAME";
        const string eventValue = "SENTINEL-MANAGED-EVENT-VALUE";

        var logs = new List<CapturedLog>();
        var spans = new List<Activity>();
        var measurements = new List<(string Name, object Value, string Unit, KeyValuePair<string, object?>[] Tags)>();
        var settings = new Dictionary<string, string?>
        {
            [DiagnosticsSetup.ConnectionStringSetting] =
                "InstrumentationKey=00000000-0000-0000-0000-000000000000;IngestionEndpoint=http://127.0.0.1:1/",
            ["Telemetry:Environment"] = Environments.Development,
            ["ModelGateway:Endpoint"] = "https://gateway.private.invalid/",
            ["ModelGateway:Audience"] = "api://managed-gateway",
            ["Foundry:GatewayEndpoint"] = "https://gateway.private.invalid/foundry/projects/airline-demo",
            ["Foundry:ProjectName"] = "airline-demo",
            ["Foundry:Agents:records-digitisation:Name"] = "airline-records-digitisation",
            ["Foundry:Agents:records-digitisation:Version"] = "1",
            ["Foundry:Agents:records-digitisation:ConfigurationId"] = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
        };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddAirlineDiagnostics(
            configuration,
            static () => throw new InvalidOperationException("Credential must remain lazy."));
        services.AddLogging(logging => logging.AddOpenTelemetry(options => options.AddProcessor(new CaptureLogs(logs))));
        services.AddOpenTelemetry().WithTracing(tracing => tracing.AddProcessor(new CaptureActivities(spans)));

        using var provider = services.BuildServiceProvider();
        using var tracerProvider = provider.GetRequiredService<TracerProvider>();
        var logger = provider.GetRequiredService<ILogger<DiagnosticsTests>>();
        var handler = new ManagedTelemetryHandler(logger, prompt, output, exceptionText, eventName, eventValue, responseId);
        var clientFactory = new FixedHttpClientFactory(handler);
        var client = new ManagedProjectClient(configuration, clientFactory, () => new TestTokenCredential());
        using var activitySource = new ActivitySource(TelemetryRedaction.ServiceName);
        using var parentActivity = activitySource.StartActivity("invoke_agent");
        Assert.NotNull(parentActivity);
        var tokenMeasurements = new List<(long Value, KeyValuePair<string, object?>[] Tags)>();
        var durationMeasurements = new List<(double Value, KeyValuePair<string, object?>[] Tags)>();
        using var meterListener = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == TelemetryRedaction.ManagedAgentMeterName)
                    listener.EnableMeasurementEvents(instrument);
            },
        };
        meterListener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
            tokenMeasurements.Add((value, tags.ToArray())));
        meterListener.SetMeasurementEventCallback<double>((_, value, tags, _) =>
            durationMeasurements.Add((value, tags.ToArray())));
        meterListener.Start();

        const string configurationId = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        var correlation = new GatewayCorrelation("managed-workflow", "run-1", "managed", "case-1", configurationId, "v1", "call-1");
        var input = new JsonArray(new JsonObject
        {
            ["type"] = "message",
            ["role"] = "user",
            ["content"] = new JsonArray(new JsonObject { ["type"] = "input_text", ["text"] = prompt }),
        });
        var first = await client.SubmitStatelessResponseAsync(client.PrepareStatelessResponse("records-digitisation", input, 100, "call-1"),
            correlation, TestContext.Current.CancellationToken);
        Assert.Equal(responseId, first["id"]!.GetValue<string>());
        var second = await client.SubmitStatelessResponseAsync(client.PrepareStatelessResponse("records-digitisation", input, 100, "call-2"),
            correlation with { CallIdentity = "call-2" }, TestContext.Current.CancellationToken);
        Assert.Equal("resp_telemetry_789", second["id"]!.GetValue<string>());

        var managedSpans = spans.Where(span => span.Source.Name == TelemetryRedaction.ServiceName && span.OperationName == "invoke_agent").ToArray();
        Assert.Equal(2, managedSpans.Length);
        Assert.All(managedSpans, span =>
        {
            Assert.Contains(span.TagObjects, tag => tag.Key == "gen_ai.agent.name" && (string?)tag.Value == "airline-records-digitisation");
            Assert.Contains(span.TagObjects, tag => tag.Key == "gen_ai.agent.version" && (string?)tag.Value == "1");
            Assert.Contains(span.TagObjects, tag => tag.Key == "gen_ai.agent.id" && ((string?)tag.Value)?.StartsWith("ref-", StringComparison.Ordinal) == true);
            Assert.DoesNotContain(span.TagObjects, tag => tag.Key == "gen_ai.conversation.id");
            Assert.Contains(span.TagObjects, tag => tag.Key == "http.request.method" && (string?)tag.Value == "POST");
            Assert.Contains(span.TagObjects, tag => tag.Key == "http.response.status_code" && Convert.ToInt32(tag.Value) == 200);
            Assert.Contains(span.TagObjects, tag => tag.Key == "http.request.resend_count" && Convert.ToInt32(tag.Value) == 0);
            Assert.All(span.TagObjects.Where(tag => tag.Key == "gen_ai.response.id"),
                tag => Assert.Matches("^ref-[0-9a-f]{16}$", (string)tag.Value!));
        });
        Assert.All(managedSpans, span => Assert.Contains(span.TagObjects, tag => tag.Key == "gen_ai.response.id"
            && ((string?)tag.Value)?.StartsWith("ref-", StringComparison.Ordinal) == true));
        Assert.Contains(managedSpans[0].TagObjects, tag => tag.Key == "gen_ai.usage.input_tokens" && Convert.ToInt64(tag.Value) == 11);
        Assert.Contains(managedSpans[0].TagObjects, tag => tag.Key == "gen_ai.usage.output_tokens" && Convert.ToInt64(tag.Value) == 5);
        Assert.DoesNotContain(managedSpans[1].TagObjects, tag => tag.Key is "gen_ai.usage.input_tokens" or "gen_ai.usage.output_tokens");

        Assert.Equal(2, durationMeasurements.Count);
        Assert.All(durationMeasurements, measurement => Assert.True(double.IsFinite(measurement.Value) && measurement.Value >= 0));
        Assert.Equal([5L, 11L], tokenMeasurements.Select(measurement => measurement.Value).Order().ToArray());
        Assert.Equal(2, tokenMeasurements.Count);
        Assert.All(tokenMeasurements.SelectMany(measurement => measurement.Tags), tag =>
            Assert.Contains(tag.Key, new[] { "gen_ai.token.type" }));

        Assert.NotEmpty(logs);
        Assert.All(logs, record =>
        {
            Assert.NotNull(record.TraceId);
            Assert.NotNull(record.SpanId);
            Assert.Equal("diagnostic event", record.Message);
        });
        var outputText = string.Join("\n",
            logs.Select(record => record.Message)
                .Concat(logs.Select(record => record.FormattedMessage ?? string.Empty))
                .Concat(logs.Select(record => record.ExceptionText ?? string.Empty))
                .Concat(logs.SelectMany(record => record.Attributes.Select(attribute => $"{attribute.Key}={attribute.Value}")))
                .Concat(spans.Select(span => span.DisplayName))
                .Concat(spans.SelectMany(span => span.TagObjects.Select(tag => $"{tag.Key}={tag.Value}")))
                .Concat(spans.SelectMany(span => span.Events.Select(activityEvent => activityEvent.Name))
                    .Concat(spans.SelectMany(span => span.Events.SelectMany(activityEvent =>
                        activityEvent.Tags?.Select(tag => $"{tag.Key}={tag.Value}") ?? [])))));
        foreach (var sentinel in new[] { prompt, output, exceptionText, eventName, eventValue, responseId })
            Assert.DoesNotContain(sentinel, outputText);
        Assert.All(spans.SelectMany(span => span.Events), activityEvent => Assert.Equal("exception", activityEvent.Name));
        Assert.Equal(2, handler.TraceContexts.Count);
        Assert.All(handler.TraceContexts, context => Assert.Contains(managedSpans,
            span => span.TraceId.ToHexString() == context.TraceId && span.SpanId.ToHexString() == context.SpanId));
    }

    private sealed record Holder(string Auth, string Token);

    // LogRecord instances are pooled by the SDK, so snapshot the attributes, scopes and rendered message during OnEnd.
    private sealed record CapturedLog(
        string Message,
        List<KeyValuePair<string, object?>> Attributes,
        List<KeyValuePair<string, object?>> Scopes,
        string? FormattedMessage = null,
        string? ExceptionText = null,
        string? TraceId = null,
        string? SpanId = null);

    private sealed class CaptureLogs(List<CapturedLog> sink) : BaseProcessor<LogRecord>
    {
        public override void OnEnd(LogRecord data)
        {
            // Scopes are folded into the redacted attributes and removed from the record, so the attributes carry them.
            // FormattedMessage and the exception (with inner exceptions and stack trace) are captured so leaks through them are caught.
            sink.Add(new CapturedLog(
                data.Body ?? string.Empty,
                (data.Attributes ?? []).ToList(),
                [],
                data.FormattedMessage,
                data.Exception?.ToString(),
                data.TraceId.ToHexString(),
                data.SpanId.ToHexString()));
        }
    }

    private sealed class CaptureActivities(List<Activity> sink) : BaseProcessor<Activity>
    {
        public override void OnEnd(Activity data) => sink.Add(data);
    }

    private sealed class FixedHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class TestTokenCredential : Azure.Core.TokenCredential
    {
        public override Azure.Core.AccessToken GetToken(Azure.Core.TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            new("synthetic-token", DateTimeOffset.UtcNow.AddMinutes(5));

        public override ValueTask<Azure.Core.AccessToken> GetTokenAsync(
            Azure.Core.TokenRequestContext requestContext,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult(new Azure.Core.AccessToken("synthetic-token", DateTimeOffset.UtcNow.AddMinutes(5)));
    }

    private sealed class ManagedTelemetryHandler(
        ILogger logger,
        string prompt,
        string output,
        string exceptionText,
        string eventName,
        string eventValue,
        string responseId) : HttpMessageHandler
    {
        private int calls;
        public List<(string TraceId, string SpanId)> TraceContexts { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var requestBody = await request.Content!.ReadAsStringAsync(cancellationToken);
            Assert.Contains(prompt, requestBody);
            var current = Activity.Current ?? throw new InvalidOperationException("The managed request has no active trace span.");
            TraceContexts.Add((current.TraceId.ToHexString(), current.SpanId.ToHexString()));
            using (logger.BeginScope(new Dictionary<string, object?>
            {
                ["prompt"] = requestBody,
                ["gen_ai.agent.name"] = "airline-records-digitisation",
                ["gen_ai.output.messages"] = new Dictionary<string, object?> { ["text"] = output },
            }))
            {
                logger.LogError(new InvalidOperationException(exceptionText), "Managed request {response}", output);
            }

            Activity.Current?.AddEvent(new ActivityEvent("exception", tags: new ActivityTagsCollection(new Dictionary<string, object?>
            {
                ["exception.type"] = "invalid-operation",
                ["exception.message"] = exceptionText,
                ["exception.stacktrace"] = eventValue,
                ["gen_ai.output.messages"] = new Dictionary<string, object?> { ["text"] = output },
            })));
            Activity.Current?.AddEvent(new ActivityEvent(eventName, tags: new ActivityTagsCollection(new Dictionary<string, object?>
            {
                ["note"] = eventValue,
            })));

            var responseBody = Interlocked.Increment(ref calls) == 1
                ? $$$"""{"id":"{{{responseId}}}","output":[{"type":"output_message","content":[{"type":"output_text","text":"{{{output}}}"}]}],"usage":{"input_tokens":11,"output_tokens":5}}"""
                : $$$"""{"id":"resp_telemetry_789","output":[{"type":"output_message","content":[{"type":"output_text","text":"{{{output}}}"}]}]}""";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseBody),
            };
        }
    }
}
