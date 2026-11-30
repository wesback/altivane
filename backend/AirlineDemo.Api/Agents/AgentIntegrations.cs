using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AirlineDemo.Api.Agents;

public sealed record UtilisationReport(string ReportId, string Period, decimal Hours, int Cycles);

public sealed record ReturnCondition(string Id, string Text, string? StandardRef = null, string? ScopeNote = null);

/// <summary>Synthetic off-lease recovery and critical-path context for transition planning.</summary>
public sealed record RecoveryContext(
    string TransitionType,
    string? NoticeStatus = null,
    int OffLeaseStorageDays = 0,
    bool CalendarTasksDueInStorage = false,
    IReadOnlyList<string>? ThirdPartyLiensToClear = null,
    int CabinReconfigurationDays = 0,
    string? CabinNote = null,
    int EngineShopVisitDays = 0);

public sealed record AgentCaseProfile(
    string CaseId,
    string SourceCaseId,
    string Aircraft,
    string Category,
    string LesseeId,
    string LeaseId,
    DateOnly ReturnDate,
    string CurrentLocation,
    string RedeliveryLocation,
    decimal HoldoverCostPerDay,
    string? HoldoverCurrency,
    UtilisationReport LesseeUtilisationReport,
    IReadOnlyList<ReturnCondition> ReturnConditions,
    string Manufacturer = "",
    string Model = "",
    string Msn = "",
    string Engines = "",
    string NextLessee = "",
    int Seats = 0,
    RecoveryContext? RecoveryContext = null);

public sealed record CreditFile(decimal DaysPastDueAvg, decimal LiquidityMonths, decimal NetLeverage, int PaymentIncidents12m, decimal UtilisationTrendPct);

public sealed record Lessee(string LesseeId, string Name, string Jurisdiction, IReadOnlyList<string> Owners, CreditFile Credit);

public sealed record WatchlistEntry(string EntryId, string Name, string Program, string? Regime = null);

public sealed record WatchlistVersion(int Version, DateOnly PublishedOn, IReadOnlyList<WatchlistEntry> Entries);

public sealed record SanctionsWatchlist(string Provider, IReadOnlyList<WatchlistVersion> Versions);

public sealed record RiskScorecard(
    string Label,
    double Intercept,
    double DaysPastDueAvg,
    double InverseLiquidityMonths,
    double NetLeverage,
    double PaymentIncidents12m,
    double ArrearsRatio,
    double UtilisationTrendPct);

public sealed record MroSlot(string SlotId, DateOnly Start, int CapacityDays);

public sealed record MroPartner(string PartnerId, string Name, string Location, IReadOnlyList<string> Capabilities, decimal DailyRate, string? Currency, IReadOnlyList<MroSlot> Slots);

public sealed record FerryOperator(string PartnerId, string Name, IReadOnlyList<string> Capabilities, decimal PricePerFlight, string? Currency, int PermitLeadDays);

/// <summary>Synthetic data behind every mocked external system the agents use.</summary>
/// <summary>One fictional fleet aircraft. Only aircraft with a <see cref="CaseId"/> are working cases; the rest are summary-only.</summary>
public sealed record FleetAircraft(
    string SlotId,
    string Registration,
    string AirframeFamily,
    string EngineFamily,
    string LifecycleCategory,
    string Story,
    string Lessee,
    string? CaseId,
    string SourceCoverage);

public sealed record AgentIntegrationFixture(
    int SchemaVersion,
    bool Synthetic,
    DateOnly AsOfDate,
    int RecordsResponseDays,
    int PaymentGraceDays,
    IReadOnlyList<AgentCaseProfile> Cases,
    IReadOnlyList<Lessee> Lessees,
    SanctionsWatchlist SanctionsWatchlist,
    RiskScorecard RiskScorecard,
    IReadOnlyList<MroPartner> MroPartners,
    IReadOnlyList<FerryOperator> FerryOperators,
    IReadOnlyDictionary<string, int> WorkScopeDays,
    IReadOnlyList<FleetAircraft>? Fleet = null)
{
    public const string ResourceName = "AirlineDemo.Api.Agents.Fixtures.agent-integrations-v1.json";

    public static AgentIntegrationFixture LoadEmbedded(DateOnly? anchorDate = null)
    {
        var bytes = ReadEmbeddedBytes();
        return Parse(bytes, anchorDate);
    }

    internal static byte[] ReadEmbeddedBytes()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Embedded agent fixture '{ResourceName}' is missing.");
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    internal static AgentIntegrationFixture Parse(byte[] bytes, DateOnly? anchorDate = null)
    {
        var anchor = anchorDate ?? new AppClock(TimeProvider.System).Today;
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new RelativeDateOnlyJsonConverter(anchor));
        var fixture = JsonSerializer.Deserialize<AgentIntegrationFixture>(bytes, options)
            ?? throw new InvalidOperationException("The agent fixture is empty.");
        if (fixture.SchemaVersion != 1 || !fixture.Synthetic)
            throw new InvalidOperationException("The agent fixture must be synthetic schema version 1.");
        var resolvedCases = fixture.Cases
            .Select(c => c with
            {
                LesseeUtilisationReport = c.LesseeUtilisationReport with
                {
                    Period = AppClock.ResolvePeriodToken(anchor, c.LesseeUtilisationReport.Period),
                },
            })
            .ToArray();
        return fixture with { Cases = resolvedCases };
    }

    private sealed class RelativeDateOnlyJsonConverter(DateOnly anchor) : System.Text.Json.Serialization.JsonConverter<DateOnly>
    {
        public override DateOnly Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            var raw = reader.GetString() ?? throw new JsonException("Expected date token string.");
            return AppClock.ResolveDateToken(anchor, raw);
        }

        public override void Write(Utf8JsonWriter writer, DateOnly value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
    }

    public AgentCaseProfile? FindCase(string caseId) => Cases.FirstOrDefault(c => c.CaseId == caseId);

    public Lessee LesseeFor(AgentCaseProfile profile) => Lessees.Single(l => l.LesseeId == profile.LesseeId);
}

/// <summary>Resolves the embedded agent integration fixture against the current <see cref="AppClock"/> date per operation.</summary>
public sealed class AgentIntegrationFixtureProvider
{
    private readonly Func<AgentIntegrationFixture> _resolver;

    public AgentIntegrationFixtureProvider(AppClock clock)
    {
        var bytes = AgentIntegrationFixture.ReadEmbeddedBytes();
        _resolver = () => AgentIntegrationFixture.Parse(bytes, clock.Today);
    }

    private AgentIntegrationFixtureProvider(Func<AgentIntegrationFixture> resolver) =>
        _resolver = resolver;

    public static AgentIntegrationFixtureProvider Fixed(AgentIntegrationFixture fixedFixture) =>
        new(() => fixedFixture);

    public AgentIntegrationFixture Current() => _resolver();
}

/// <summary>Every message or delivery that leaves the agent boundary lands here.</summary>
public sealed record OutboxItem(
    string Id,
    string CaseId,
    string Channel,
    string Kind,
    string Summary,
    string AuthorisedBy,
    string AuthorityBasis,
    DateTimeOffset At,
    [property: System.Text.Json.Serialization.JsonIgnore] bool SimulatedDelivery = true);

public sealed class MockOutbox
{
    private readonly List<OutboxItem> _items = [];
    private readonly Dictionary<(string PartnerId, string SlotId), OutboxItem> _slotHolds = [];
    private readonly Lock _gate = new();

    /// <summary>Idempotent by item ID, like a delivery API with an idempotency key.</summary>
    public OutboxItem Add(OutboxItem item)
    {
        lock (_gate)
        {
            if (_items.FirstOrDefault(existing => existing.Id == item.Id) is { } existing) return existing;
            _items.Add(item);
            return item;
        }
    }

    public IReadOnlyList<OutboxItem> ForCases(IEnumerable<string> caseIds)
    {
        var scope = caseIds.ToHashSet(StringComparer.Ordinal);
        lock (_gate) return _items.Where(item => scope.Contains(item.CaseId)).ToList();
    }

    internal OutboxItem? TryReserveSlot(string partnerId, string slotId, OutboxItem item)
    {
        lock (_gate)
        {
            var key = (partnerId, slotId);
            if (_slotHolds.TryGetValue(key, out var existing))
                return existing.CaseId == item.CaseId ? existing : null;
            if (_items.Any(existing => existing.Id == item.Id))
                throw new InvalidOperationException("The simulated hold ID is already in use.");
            _slotHolds.Add(key, item);
            _items.Add(item);
            return item;
        }
    }
}

public sealed record ExtractedDocument(string FileName, string Status, string Text, int Attempts);

/// <summary>Mock document-processing service. Files named "blocked-*" fail their first attempt, modelling a retryable failure.</summary>
public interface IDocumentProcessingService
{
    ExtractedDocument Extract(string caseFolder, string fileName, int attempt);

    IReadOnlyList<string> ListDocuments(string caseFolder);
}

public sealed class FixtureDocumentProcessingService(string root) : IDocumentProcessingService
{
    public IReadOnlyList<string> ListDocuments(string caseFolder)
    {
        var folder = Path.Combine(root, caseFolder);
        return Directory.Exists(folder)
            ? Directory.GetFiles(folder, "*.txt").Select(Path.GetFileName).OfType<string>().Order(StringComparer.Ordinal).ToList()
            : [];
    }

    public ExtractedDocument Extract(string caseFolder, string fileName, int attempt)
    {
        if (fileName.StartsWith("blocked-", StringComparison.Ordinal) && attempt < 2)
            return new(fileName, "processing-failed", string.Empty, attempt);
        var path = Path.Combine(root, caseFolder, fileName);
        return File.Exists(path)
            ? new(fileName, "extracted", File.ReadAllText(path), attempt)
            : new(fileName, "missing", string.Empty, attempt);
    }
}

/// <summary>Lessee records portal: routine requests for missing records are logged in the outbox.</summary>
public sealed class MockRecordsPortal(MockOutbox outbox, TimeProvider time)
{
    public OutboxItem RequestMissingRecords(string caseId, string lesseeName, IReadOnlyList<string> items) =>
        outbox.Add(new($"RRQ-{caseId}-{items.Count}-{Hash(items)}", caseId, "lessee-records-portal", "records-request",
            $"Request to {lesseeName}: {string.Join("; ", items)}", AgentIds.RecordsDigitisation,
            "L4 autonomous: routine records request", time.GetUtcNow()));

    private static string Hash(IEnumerable<string> items) => AgentHashing.Short(string.Join("|", items));
}

/// <summary>Watchlist feed resolving publication dates against the current application clock.</summary>
public sealed class SanctionsWatchlistFeed
{
    private readonly Func<AgentIntegrationFixture> _getFixture;
    private int _index;

    [ActivatorUtilitiesConstructor]
    public SanctionsWatchlistFeed(AgentIntegrationFixtureProvider provider) => _getFixture = provider.Current;
    public SanctionsWatchlistFeed(AgentIntegrationFixture fixture) => _getFixture = () => fixture;

    public WatchlistVersion Current => _getFixture().SanctionsWatchlist.Versions[Volatile.Read(ref _index)];

    public string Provider => _getFixture().SanctionsWatchlist.Provider;

    public bool PublishNext()
    {
        var count = _getFixture().SanctionsWatchlist.Versions.Count;
        while (true)
        {
            var current = Volatile.Read(ref _index);
            if (current >= count - 1) return false;
            if (Interlocked.CompareExchange(ref _index, current + 1, current) == current) return true;
        }
    }
}

public sealed record ScreeningHit(string ScreenedName, string EntryId, string ListedName, string Program, double Score, string? Regime = null);

/// <summary>Mock screening service: normalised token matching that ignores legal-form suffixes.</summary>
public static partial class SanctionsScreening
{
    public const double PotentialMatchThreshold = 0.85;
    private static readonly HashSet<string> LegalForms = new(StringComparer.Ordinal) { "ltd", "limited", "llc", "inc", "plc", "gmbh", "sa", "bv", "co" };

    public static IReadOnlyList<ScreeningHit> Screen(IEnumerable<string> names, WatchlistVersion list) =>
        names.SelectMany(name => list.Entries.Select(entry => new ScreeningHit(name, entry.EntryId, entry.Name, entry.Program, Similarity(name, entry.Name), entry.Regime)))
            .Where(hit => hit.Score >= PotentialMatchThreshold)
            .OrderByDescending(hit => hit.Score)
            .ToList();

    public static double Similarity(string left, string right)
    {
        var a = Tokens(left);
        var b = Tokens(right);
        if (a.Count == 0 || b.Count == 0) return 0;
        var shared = a.Intersect(b, StringComparer.Ordinal).Count();
        return 2.0 * shared / (a.Count + b.Count);
    }

    private static HashSet<string> Tokens(string value) =>
        WordPattern().Matches(value.ToLowerInvariant()).Select(m => m.Value).Where(token => !LegalForms.Contains(token)).ToHashSet(StringComparer.Ordinal);

    [GeneratedRegex("[a-z0-9]+")]
    private static partial Regex WordPattern();
}

/// <summary>A2A-style envelope exchanged with partner agents.</summary>
public sealed record PartnerMessage(
    string MessageId,
    string ConversationId,
    string From,
    string To,
    string Performative,
    string Summary,
    IReadOnlyDictionary<string, string> Content);

public sealed record SlotOffer(string PartnerId, string PartnerName, string Location, string SlotId, DateOnly Start, int CapacityDays, decimal DailyRate, string? Currency);

/// <summary>Partner-agent network resolving slot offers and validity dates against the current application clock.</summary>
public sealed class MockPartnerAgentNetwork
{
    private readonly Func<AgentIntegrationFixture> _getFixture;
    private readonly MockOutbox _outbox;
    private readonly TimeProvider _time;

    [ActivatorUtilitiesConstructor]
    public MockPartnerAgentNetwork(AgentIntegrationFixtureProvider provider, MockOutbox outbox, TimeProvider time)
        : this(provider.Current, outbox, time) { }

    public MockPartnerAgentNetwork(AgentIntegrationFixture fixture, MockOutbox outbox, TimeProvider time)
        : this(() => fixture, outbox, time) { }

    private MockPartnerAgentNetwork(Func<AgentIntegrationFixture> getFixture, MockOutbox outbox, TimeProvider time)
    {
        _getFixture = getFixture;
        _outbox = outbox;
        _time = time;
    }

    public IReadOnlyList<string> MroPartnerIds => _getFixture().MroPartners.Select(p => p.PartnerId).ToList();

    public IReadOnlyList<string> FerryPartnerIds => _getFixture().FerryOperators.Select(p => p.PartnerId).ToList();

    public (PartnerMessage Reply, IReadOnlyList<SlotOffer> Offers) RequestMroQuote(PartnerMessage request, string category, int scopeDays, DateOnly earliestStart)
    {
        var fixture = _getFixture();
        var partner = fixture.MroPartners.Single(p => p.PartnerId == request.To);
        if (!partner.Capabilities.Contains(category, StringComparer.Ordinal))
            return (Reply(request, "refuse", $"{partner.Name} has no {category} capability.", new Dictionary<string, string> { ["reason"] = "capability" }), []);

        var offers = partner.Slots
            .Where(slot => slot.Start >= earliestStart && slot.CapacityDays >= scopeDays)
            .Select(slot => new SlotOffer(partner.PartnerId, partner.Name, partner.Location, slot.SlotId, slot.Start, slot.CapacityDays, partner.DailyRate, partner.Currency))
            .ToList();
        if (offers.Count == 0)
            return (Reply(request, "refuse", $"{partner.Name} has no {scopeDays}-day slot from {AgentText.Date(earliestStart)}.",
                new Dictionary<string, string> { ["reason"] = "capacity" }), []);

        return (Reply(request, "propose", $"{partner.Name} proposes {string.Join(", ", offers.Select(o => $"{o.SlotId} from {AgentText.Date(o.Start)}"))}.",
            new Dictionary<string, string>
            {
                ["slots"] = string.Join(",", offers.Select(o => o.SlotId)),
                ["dailyRate"] = partner.DailyRate.ToString(CultureInfo.InvariantCulture),
                ["currency"] = partner.Currency ?? "unavailable",
                ["validUntil"] = fixture.AsOfDate.AddDays(7).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            }), offers);
    }

    public (PartnerMessage Reply, FerryOperator? Operator) RequestFerryQuote(PartnerMessage request, string category)
    {
        var ferry = _getFixture().FerryOperators.Single(p => p.PartnerId == request.To);
        if (!ferry.Capabilities.Contains(category, StringComparer.Ordinal))
            return (Reply(request, "refuse", $"{ferry.Name} cannot position a {category} aircraft.", new Dictionary<string, string> { ["reason"] = "capability" }), null);
        return (Reply(request, "propose", $"{ferry.Name} quotes {ferry.PricePerFlight.ToString("N0", CultureInfo.InvariantCulture)} {ferry.Currency ?? "(currency unavailable)"} per flight; permit lead time {ferry.PermitLeadDays} days.",
            new Dictionary<string, string>
            {
                ["pricePerFlight"] = ferry.PricePerFlight.ToString(CultureInfo.InvariantCulture),
                ["currency"] = ferry.Currency ?? "unavailable",
                ["permitLeadDays"] = ferry.PermitLeadDays.ToString(CultureInfo.InvariantCulture),
            }), ferry);
    }

    /// <summary>Places a tentative slot hold after human acceptance, or returns null if another case holds the slot.</summary>
    public OutboxItem? TryPlaceTentativeHold(string caseId, string partnerId, string slotId, string acceptedBy, string recommendationId)
    {
        var partner = _getFixture().MroPartners.Single(p => p.PartnerId == partnerId);
        _ = partner.Slots.Single(slot => slot.SlotId == slotId);
        return _outbox.TryReserveSlot(partnerId, slotId,
            new($"HOLD-{caseId}-{partnerId}-{slotId}", caseId, $"partner-agent:{partnerId}", "mro-slot-hold",
            $"Tentative slot hold on {slotId} at {partner.Name}.", acceptedBy,
            $"Human acceptance of L2 recommendation {recommendationId}", _time.GetUtcNow()));
    }

    private static PartnerMessage Reply(PartnerMessage request, string performative, string summary, IReadOnlyDictionary<string, string> content) =>
        new($"{request.MessageId}-reply", request.ConversationId, request.To, request.From, performative, summary, content);
}

/// <summary>Billing gateway. Records an invoice draft dispatch only with an approval reference.</summary>
public sealed class MockBillingGateway(MockOutbox outbox, TimeProvider time)
{
    public OutboxItem Issue(AgentAction action, string approvedBy) =>
        outbox.Add(new($"INV-{action.Id}", action.CaseId, "billing-system", "invoice", action.Title, approvedBy,
            $"Finance review of draft {action.Id}, evidence {action.EvidenceHash[..12]}", time.GetUtcNow()));
}

/// <summary>Notice delivery gateway. Queues a notice dispatch only with a legal sign-off reference.</summary>
public sealed class MockNoticeGateway(MockOutbox outbox, TimeProvider time)
{
    public OutboxItem Send(AgentAction action, string signedOffBy) =>
        outbox.Add(new($"NTC-{action.Id}", action.CaseId, "notice-delivery", "notice", action.Title, signedOffBy,
            $"Legal sign-off of draft {action.Id}, evidence {action.EvidenceHash[..12]}", time.GetUtcNow()));
}

public static class AgentHashing
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    public static string Of(object value) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, Options)));

    public static string Short(string value) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)))[..10];
}
