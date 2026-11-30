using System.Diagnostics;
using AirlineDemo.Api.Security;
using Azure.Core;
using Azure.Monitor.OpenTelemetry.Exporter;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace AirlineDemo.Api.Diagnostics;

// Registers Application Insights exporters only when a connection string is configured (DD-029).
public static class DiagnosticsSetup
{
    public const string ConnectionStringSetting = "APPLICATIONINSIGHTS_CONNECTION_STRING";
    public const string SourceAttributeApprovalPathSetting = "Telemetry:SourceAttributeApprovalPath";

    public static IServiceCollection AddAirlineDiagnostics(
        this IServiceCollection services,
        IConfiguration configuration,
        Func<TokenCredential> credentialFactory)
    {
        var connectionString = configuration[ConnectionStringSetting];
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return services;
        }

        var environment = configuration["Telemetry:Environment"]
            ?? configuration["DOTNET_ENVIRONMENT"]
            ?? configuration["ASPNETCORE_ENVIRONMENT"]
            ?? Environments.Production;
        var resourceAttributes = TelemetryRedaction.ResourceAttributes(
            TelemetryRedaction.ServiceVersion,
            environment.ToLowerInvariant())
            .Select(attribute => new KeyValuePair<string, object>(attribute.Key, attribute.Value));
        var resource = ResourceBuilder.CreateEmpty()
            .AddTelemetrySdk()
            .AddAttributes(resourceAttributes);
        var approvalPath = configuration[SourceAttributeApprovalPathSetting]
            ?? Path.Combine(Directory.GetCurrentDirectory(), "config", "telemetry", "source-system-proposed-additions.md");
        var approvedSourceAttributes = TelemetryRedaction.ReadApprovedSourceAttributes(approvalPath);
        // Application Insights disables local authentication, so exporters authenticate with Entra lazily on first token request.
        var credential = new DeferredTokenCredential(credentialFactory);

        services.AddLogging(logging => logging.AddOpenTelemetry(logs =>
        {
            logs.SetResourceBuilder(resource);
            logs.AddRedaction(approvedSourceAttributes);
            logs.AddAzureMonitorLogExporter(o =>
            {
                o.ConnectionString = connectionString;
                o.Credential = credential;
            });
        }));

        services.AddOpenTelemetry()
            .ConfigureResource(configure => configure
                .AddTelemetrySdk()
                .AddAttributes(resourceAttributes))
            .WithTracing(tracing =>
            {
                tracing.AddSource(TelemetryRedaction.ServiceName, "System.Net.Http");
                // Processors run in registration order, so redaction must be added before the exporter.
                tracing.AddRedaction(approvedSourceAttributes);
                tracing.AddAzureMonitorTraceExporter(o =>
                {
                    o.ConnectionString = connectionString;
                    o.Credential = credential;
                });
            })
            .WithMetrics(metrics =>
            {
                metrics.AddMeter(TelemetryRedaction.SourceSystemMeterName, TelemetryRedaction.ManagedAgentMeterName);
                metrics.AddAzureMonitorMetricExporter(o =>
                {
                    o.ConnectionString = connectionString;
                    o.Credential = credential;
                });
            });

        return services;
    }

    // Redacts log attributes and scope values before any exporter sees them. Message text is re-rendered from the
    // redacted values. Scopes are read by the processor, folded into the attributes through the same filter, and
    // then removed from the record so exporters cannot read the raw scope values.
    public static OpenTelemetryLoggerOptions AddRedaction(this OpenTelemetryLoggerOptions options)
        => options.AddRedaction(null);

    public static OpenTelemetryLoggerOptions AddRedaction(
        this OpenTelemetryLoggerOptions options,
        IReadOnlySet<string>? approvedSourceAttributes)
    {
        options.IncludeScopes = true;
        options.AddProcessor(new RedactingLogProcessor(approvedSourceAttributes));
        return options;
    }

    // Redacts span tags and span event attributes before export.
    public static TracerProviderBuilder AddRedaction(this TracerProviderBuilder builder) =>
        builder.AddRedaction(null);

    public static TracerProviderBuilder AddRedaction(
        this TracerProviderBuilder builder,
        IReadOnlySet<string>? approvedSourceAttributes) =>
        builder.AddProcessor(new RedactingActivityProcessor(approvedSourceAttributes));

    private sealed class RedactingLogProcessor : BaseProcessor<LogRecord>
    {
        private readonly IReadOnlySet<string>? approvedSourceAttributes;

        public RedactingLogProcessor(IReadOnlySet<string>? approvedSourceAttributes) =>
            this.approvedSourceAttributes = approvedSourceAttributes;

        // LogRecord keeps scopes in an internal ScopeStorage field; it is cleared after scopes are copied so exporters see no raw scopes.
        private const System.Reflection.BindingFlags AnyInstance =
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;

        private const string FixedLogBody = "diagnostic event";

        private static readonly Action<LogRecord> ClearScopeProvider = ResolveScopeProviderClearer();

        // Maps the exception type to an allowlist-shaped identifier: System.InvalidOperationException -> invalid-operation,
        // airline.demo.BoomException becomes airline.demo.-boom. Names that still fail the rule are omitted by the caller.
        private static string ErrorTypeName(Exception exception)
        {
            var name = exception.GetType().FullName ?? exception.GetType().Name;
            if (name.StartsWith("System.", StringComparison.Ordinal))
            {
                name = name["System.".Length..];
            }

            if (name.EndsWith("Exception", StringComparison.Ordinal) && name.Length > "Exception".Length)
            {
                name = name[..^"Exception".Length];
            }

            return string.Concat(name.Select((c, i) =>
                i > 0 && char.IsUpper(c) ? "-" + char.ToLowerInvariant(c) : char.ToLowerInvariant(c).ToString()));
        }

        private static Action<LogRecord> ResolveScopeProviderClearer()
        {
            var field = typeof(LogRecord).GetField("ScopeStorage", AnyInstance)
                ?? throw new InvalidOperationException("LogRecord exposes no ScopeStorage field; scopes cannot be removed before export.");
            return record => field.SetValue(record, null);
        }

        public override void OnEnd(LogRecord data)
        {
            var source = new List<KeyValuePair<string, object?>>();
            if (data.Attributes is { } attributes)
            {
                // OpenTelemetry adds the raw message template as {OriginalFormat}; it is free text, so it is never kept.
                source.AddRange(attributes.Where(a => a.Key != "{OriginalFormat}"));
            }

            data.ForEachScope(static (scope, pairs) =>
            {
                foreach (var pair in scope)
                {
                    pairs.Add(pair);
                }
            }, source);
            ClearScopeProvider(data);

            // Exception messages and stack traces are free text that the filter cannot check, so only the exception's type name
            // (mapped to a lowercase identifier) is kept as error.type, and only when it passes the allowlist.
            if (data.Exception is { } exception)
            {
                var errorType = ErrorTypeName(exception);
                if (TelemetryRedaction.IsAllowedErrorType(errorType))
                {
                    source.Add(new KeyValuePair<string, object?>("error.type", errorType));
                }
                data.Exception = null;
            }

            // Body and rendered message are always replaced by the fixed text, so no interpolated or formatted message is exported.
            data.Attributes = source.Count > 0 ? RedactionFilter.RedactAttributes(source, approvedSourceAttributes) : null;
            data.Body = FixedLogBody;
            data.FormattedMessage = FixedLogBody;
        }
    }

    private sealed class RedactingActivityProcessor(IReadOnlySet<string>? approvedSourceAttributes) : BaseProcessor<Activity>
    {
        private static readonly HashSet<string> AllowedSpanNames = new(StringComparer.Ordinal)
        {
            "invoke_agent", "invoke_supervisor", "invoke.supervisor", "get.response", "review",
            "GET", "POST", "DELETE", "HTTP GET", "HTTP POST", "HTTP DELETE",
        };

        public override void OnEnd(Activity data)
        {
            if (!AllowedSpanNames.Contains(data.DisplayName))
            {
                data.DisplayName = "diagnostic operation";
            }
            if (data.Status != ActivityStatusCode.Unset)
            {
                data.SetStatus(data.Status);
            }

            foreach (var tag in data.TagObjects.ToList())
            {
                if (!RedactionFilter.TryRedact(tag.Key, tag.Value, out var redacted, approvedSourceAttributes))
                {
                    RemoveActivityTag(data, tag.Key);
                }
                else if (!Equals(redacted, tag.Value))
                {
                    data.SetTag(tag.Key, redacted);
                }
            }

            // Events recorded with Activity.AddEvent keep a reference to their tag collection, which stays mutable
            // after recording, so event attributes are rewritten here, in the same pass as span tags.
            var events = data.Events.ToList();
            var approvedEvents = new List<ActivityEvent>();
            foreach (var activityEvent in events)
            {
                if (activityEvent.Name != "exception")
                {
                    continue;
                }
                approvedEvents.Add(activityEvent);

                if (activityEvent.Tags is not { } eventTags)
                {
                    continue;
                }

                foreach (var tag in eventTags.ToList())
                {
                    if (!RedactionFilter.TryRedact(tag.Key, tag.Value, out var redacted, approvedSourceAttributes))
                    {
                        RemoveEventTag(eventTags, tag);
                    }
                    else if (!Equals(redacted, tag.Value))
                    {
                        SetEventTag(eventTags, tag.Key, redacted);
                    }
                }
            }

            if (events.Count > 0)
            {
                ReplaceActivityEvents(data, approvedEvents);
            }
        }

        private static void ReplaceActivityEvents(Activity activity, IReadOnlyList<ActivityEvent> events)
        {
            const System.Reflection.BindingFlags Any =
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
            var store = typeof(Activity).GetField("_events", Any)?.GetValue(activity)
                ?? throw new InvalidOperationException("Activity event storage is unavailable; unapproved event names cannot be removed.");
            var methods = store.GetType().GetMethods(Any);
            var clear = methods.FirstOrDefault(method => method.Name == "Clear" && method.GetParameters().Length == 0)
                ?? throw new InvalidOperationException("Activity event storage has no Clear method; unapproved event names cannot be removed.");
            var add = methods.FirstOrDefault(method => method.Name == "Add"
                && method.GetParameters() is [{ ParameterType: var parameterType }]
                && parameterType == typeof(ActivityEvent))
                ?? throw new InvalidOperationException("Activity event storage has no Add method; approved events cannot be restored.");

            clear.Invoke(store, null);
            foreach (var activityEvent in events)
            {
                add.Invoke(store, [activityEvent]);
            }
        }

        // Activity has no public remove for span tags, so the key is removed from the tag list Activity stores internally.
        // The list is located by its Remove method; if none exists the export fails closed rather than keeping the key.
        private static void RemoveActivityTag(Activity activity, string key)
        {
            const System.Reflection.BindingFlags Any =
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
            foreach (var field in typeof(Activity).GetFields(Any))
            {
                if (field.GetValue(activity) is not { } store)
                {
                    continue;
                }
                var remove = store.GetType().GetMethods(Any)
                    .FirstOrDefault(m => m.Name == "Remove" && m.GetParameters() is [{ ParameterType: var p }] && p == typeof(string));
                if (remove is not null)
                {
                    remove.Invoke(store, [key]);
                    return;
                }
            }
            throw new InvalidOperationException("Activity tag storage has no Remove method; span tags cannot be redacted.");
        }

        // Activity stores event tags in an internal list (TagsLinkedList), not ActivityTagsCollection. The entry is
        // removed through that list's Remove method, which must exist, so a sensitive key is never kept.
        private static void RemoveEventTag(object eventTags, KeyValuePair<string, object?> tag)
        {
            var methods = eventTags.GetType()
                .GetMethods(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)
                .Where(m => m.Name == "Remove" && m.GetParameters().Length == 1)
                .ToList();
            if (methods.FirstOrDefault(m => m.GetParameters()[0].ParameterType == typeof(string)) is { } byKey)
            {
                byKey.Invoke(eventTags, [tag.Key]);
                return;
            }
            var byPair = methods.FirstOrDefault(m => m.GetParameters()[0].ParameterType == typeof(KeyValuePair<string, object?>))
                ?? throw new InvalidOperationException("Activity event tag list has no Remove method; sensitive event attributes cannot be removed.");
            byPair.Invoke(eventTags, [tag]);
        }

        // Activity stores event tags in an internal list (TagsLinkedList), not ActivityTagsCollection, so the
        // value is replaced through that list's Set method. If the method is missing the export fails closed.
        private static void SetEventTag(object eventTags, string key, object? value)
        {
            var set = eventTags.GetType()
                .GetMethods(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)
                .FirstOrDefault(m => m.Name == "Set" && m.GetParameters() is [{ ParameterType: var p }] && p == typeof(KeyValuePair<string, object?>))
                ?? throw new InvalidOperationException("Activity event tag list has no Set method; event attributes cannot be redacted.");
            set.Invoke(eventTags, [new KeyValuePair<string, object?>(key, value)]);
        }
    }
}
