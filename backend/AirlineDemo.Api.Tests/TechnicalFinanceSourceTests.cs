using AirlineDemo.Api.SourceSystems;

namespace AirlineDemo.Api.Tests;

public sealed class TechnicalFinanceSourceTests
{
    private const string CoreCase = "case-001";

    private static readonly string[] FinanceKinds = ["rent", "maintenance_reserve", "security_deposit", "reserve_reimbursement"];

    private static SourceRecord<FinancePayload> FinanceRecord(string kind, IReadOnlyDictionary<string, string>? fields = null) => new()
    {
        SourceId = "finance",
        RecordId = "fin-test-001",
        RecordVersion = 1,
        AsOf = new DateOnly(2026, 10, 1),
        CaseId = CoreCase,
        Kind = kind,
        Payload = new FinancePayload(fields ?? FinanceFields(kind)),
        Synthetic = true,
    };

    private static Dictionary<string, string> FinanceFields(string kind)
    {
        var fields = new Dictionary<string, string>
        {
            ["recordedAmount"] = "100.00", ["collectedAmount"] = "75.00", ["currency"] = "USD",
            ["period"] = "2026-09", ["dueDate"] = "2026-09-30",
        };
        if (kind == "maintenance_reserve")
            fields["rateBasis"] = "per_flight_hour";
        if (kind == "maintenance_reserve") fields["rate"] = "0.10";
        if (kind == "reserve_reimbursement")
            fields["claimId"] = "claim-001";
        if (kind == "reserve_reimbursement") fields["status"] = "approved";
        return fields;
    }

    private static T Succeeded<T>(SourceReadResult<T> result) =>
        Assert.IsType<SourceReadSucceeded<T>>(result).Value;

    // Payload fields as "key=value" pairs sorted by key, so expectations do not depend on JSON order.
    private static string Flatten(IReadOnlyDictionary<string, string> fields) =>
        string.Join(";", fields.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}={p.Value}"));

    private static AppClock PinnedClock() => new(new PinnedTimeProvider(new DateTimeOffset(2026, 10, 1, 10, 0, 0, TimeSpan.Zero)));

    // AC-004: the core case has the exact technical and finance records; an unknown case has none.
    [Fact]
    public async Task CoreCaseHasTechnicalAndFinanceRecords()
    {
        var clock = PinnedClock();
        ISourceSystem<TechnicalPayload> technical = new TechnicalSource(clock);
        ISourceSystem<FinancePayload> finance = new FinanceSource(clock);

        var technicalRecords = Succeeded(await technical.ListAsync(CoreCase, TestContext.Current.CancellationToken));
        Assert.Equal(
            new (string, int, string, string, DateOnly, bool)[]
            {
                ("tech-airworthiness-001", 1, "case-001", "airworthiness_status", new DateOnly(2026, 10, 1), false),
                ("tech-component-001", 2, "case-001", "component_identity", new DateOnly(2026, 10, 1), false),
                ("tech-utilization-prior-period", 2, "case-001", "utilization", new DateOnly(2026, 8, 31), true),
                ("tech-utilization-reference-month", 2, "case-001", "utilization", new DateOnly(2026, 9, 30), true),
                ("tech-applicability-001", 1, "case-001", "applicability", new DateOnly(2026, 10, 1), false),
                ("tech-app-cape-town-001", 1, "case-001", "applicability", new DateOnly(2026, 10, 1), false),
                ("tech-app-gdpr-001", 1, "case-001", "applicability", new DateOnly(2026, 10, 1), false),
                ("tech-app-ifrs16-001", 1, "case-001", "applicability", new DateOnly(2026, 10, 1), false),
                ("tech-app-sanctions-eu-001", 1, "case-001", "applicability", new DateOnly(2026, 10, 1), false),
                ("tech-app-sanctions-us-001", 1, "case-001", "applicability", new DateOnly(2026, 10, 1), false),
                ("tech-app-sanctions-uk-001", 1, "case-001", "applicability", new DateOnly(2026, 10, 1), false),
            },
            technicalRecords.Select(r => (r.RecordId, r.RecordVersion, r.CaseId, r.Kind, r.AsOf, r.Stale)).ToArray());
        Assert.All(technicalRecords, r => Assert.Equal("technical", r.SourceId));
        Assert.Equal(
            new[]
            {
                "directive=SYN-AD-LEG-014;directiveStatus=complied;status=airworthy",
                "partNumber=SYN-ENG-042A;position=engine_1;serialNumber=EN-SYN-4163",
                "cycles=71;hours=149.0;periodEnd=2026-08-31;periodStart=2026-08-01",
                "cycles=73;hours=157;periodEnd=2026-09-30;periodStart=2026-09-01",
                "regime=EASA;requirementId=SYN-AD-LEG-014;responsibleParty=lessee-operator",
                "regime=Cape Town;requirementId=REQ-CAPE-TOWN;responsibleParty=unassigned",
                "regime=GDPR;requirementId=REQ-GDPR;responsibleParty=unassigned",
                "regime=IFRS 16;requirementId=REQ-IFRS16;responsibleParty=unassigned",
                "regime=EU sanctions;requirementId=REQ-SANCTIONS-EU;responsibleParty=unassigned",
                "regime=US sanctions;requirementId=REQ-SANCTIONS-US;responsibleParty=unassigned",
                "regime=UK sanctions;requirementId=REQ-SANCTIONS-UK;responsibleParty=unassigned",
            },
            technicalRecords.Select(r => Flatten(r.Payload.Fields)).ToArray());

        var financeRecords = Succeeded(await finance.ListAsync(CoreCase, TestContext.Current.CancellationToken));
        Assert.Equal(
            new (string, int, string, string, DateOnly, bool)[]
            {
                ("fin-lease-001", 1, "case-001", "lease_terms", new DateOnly(2026, 10, 1), false),
                ("fin-reserve-rate-hour-prior", 1, "case-001", "maintenance_reserve", new DateOnly(2026, 8, 1), true),
                ("fin-reserve-rate-hour-current", 2, "case-001", "maintenance_reserve", new DateOnly(2026, 10, 1), false),
                ("fin-reserve-rate-cycle-current", 1, "case-001", "maintenance_reserve", new DateOnly(2026, 10, 1), false),
                ("fin-reserve-ledger-reference", 1, "case-001", "maintenance_reserve", new DateOnly(2026, 10, 1), false),
            },
            financeRecords.Select(r => (r.RecordId, r.RecordVersion, r.CaseId, r.Kind, r.AsOf, r.Stale)).ToArray());
        Assert.All(financeRecords, r => Assert.Equal("finance", r.SourceId));
        Assert.Equal(
            new[]
            {
                "billingPeriod=monthly;currency=USD;leaseId=SYN-LEASE-001;reserveBasis=flight_hour_and_cycle",
                "currency=USD;effectiveFrom=2026-08-01;rate=305.00;rateBasis=per_flight_hour",
                "currency=USD;effectiveFrom=2026-10-01;rate=425.00;rateBasis=per_flight_hour",
                "currency=USD;effectiveFrom=2026-10-01;rate=260.00;rateBasis=per_cycle",
                "collectedAmount=44285.00;currency=USD;dueDate=2026-10-31;period=2026-09;rate=305.00;rateBasis=per_flight_hour;recordedAmount=47885.00",
            },
            financeRecords.Select(r => Flatten(r.Payload.Fields)).ToArray());

        Assert.Empty(Succeeded(await technical.ListAsync("case-999", TestContext.Current.CancellationToken)));
        Assert.Empty(Succeeded(await finance.ListAsync("case-999", TestContext.Current.CancellationToken)));
    }

    // AC-004 / FR-002: repeated reads return identical records, and a record requested under another case is denied.
    [Fact]
    public async Task RepeatedReadsAreStableAndCrossCaseRecordsAreDenied()
    {
        var clock = PinnedClock();
        ISourceSystem<TechnicalPayload> technical = new TechnicalSource(clock);
        ISourceSystem<FinancePayload> finance = new FinanceSource(clock);

        var firstList = Succeeded(await technical.ListAsync(CoreCase, TestContext.Current.CancellationToken));
        var secondList = Succeeded(await technical.ListAsync(CoreCase, TestContext.Current.CancellationToken));
        Assert.Equal(firstList.Select(r => r.RecordId), secondList.Select(r => r.RecordId));
        Assert.Equal(firstList.Select(r => Flatten(r.Payload.Fields)), secondList.Select(r => Flatten(r.Payload.Fields)));

        var component = Succeeded(await technical.GetAsync(CoreCase, "tech-component-001", TestContext.Current.CancellationToken));
        Assert.Equal("tech-component-001", component.RecordId);
        Assert.Equal(2, component.RecordVersion);
        Assert.Equal("component_identity", component.Kind);
        Assert.Equal("partNumber=SYN-ENG-042A;position=engine_1;serialNumber=EN-SYN-4163", Flatten(component.Payload.Fields));
        Assert.Equal(
            "partNumber=SYN-ENG-042A;position=engine_1;serialNumber=EN-SYN-4163",
            Flatten(Succeeded(await technical.GetAsync(CoreCase, "tech-component-001", TestContext.Current.CancellationToken)).Payload.Fields));

        var rate = Succeeded(await finance.GetAsync(CoreCase, "fin-reserve-rate-hour-current", TestContext.Current.CancellationToken));
        Assert.Equal(2, rate.RecordVersion);
        Assert.Equal("currency=USD;effectiveFrom=2026-10-01;rate=425.00;rateBasis=per_flight_hour", Flatten(rate.Payload.Fields));

        Assert.Equal(
            new SourceRecordNotFound<SourceRecord<TechnicalPayload>>("tech-component-001"),
            await technical.GetAsync("case-002", "tech-component-001", TestContext.Current.CancellationToken));
        Assert.Equal(
            new SourceRecordNotFound<SourceRecord<FinancePayload>>("fin-lease-001"),
            await finance.GetAsync("case-002", "fin-lease-001", TestContext.Current.CancellationToken));
        Assert.Equal(
            new SourceRecordNotFound<SourceRecord<TechnicalPayload>>("tech-missing-999"),
            await technical.GetAsync(CoreCase, "tech-missing-999", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task CasePackSourcesExposeOnlyCurrentSyntheticRecordsForTheirCase()
    {
        const string caseId = "cp-case-a";
        var clock = PinnedClock();
        ISourceSystem<TechnicalPayload> technical = new TechnicalSource(clock);
        ISourceSystem<FinancePayload> finance = new FinanceSource(clock);
        ISourceSystem<ContractsPayload> contracts = new ContractsSource(clock);
        var cancellationToken = TestContext.Current.CancellationToken;

        var utilization = Assert.Single(Succeeded(await technical.ListAsync(caseId, cancellationToken)));
        Assert.Equal("tech-cp-a-utilization-reference-month", utilization.RecordId);
        Assert.Equal("utilization", utilization.Kind);
        Assert.Equal(new DateOnly(2026, 10, 1), utilization.AsOf);
        Assert.True(utilization.Synthetic);
        Assert.False(utilization.Stale);
        Assert.Equal("cycles=83;hours=168.0;periodEnd=2026-09-30;periodStart=2026-09-01", Flatten(utilization.Payload.Fields));

        var rates = Succeeded(await finance.ListAsync(caseId, cancellationToken));
        Assert.Equal(2, rates.Count);
        Assert.All(rates, rate =>
        {
            Assert.Equal(caseId, rate.CaseId);
            Assert.Equal(new DateOnly(2026, 10, 1), rate.AsOf);
            Assert.True(rate.Synthetic);
            Assert.False(rate.Stale);
            Assert.Empty(FinanceRecordValidator.Validate(rate));
            Assert.Equal("USD", rate.Payload.Fields["currency"]);
            Assert.Equal("2026-09", rate.Payload.Fields["period"]);
        });
        Assert.Contains(rates, rate => rate.Payload.Fields["rateBasis"] == "per_flight_hour" && rate.Payload.Fields["rate"] == "325.00");
        Assert.Contains(rates, rate => rate.Payload.Fields["rateBasis"] == "per_cycle" && rate.Payload.Fields["rate"] == "13.245");

        var clause = Assert.Single(Succeeded(await contracts.ListAsync(caseId, cancellationToken)));
        Assert.Equal("con-cp-a-return-notice-001", clause.RecordId);
        Assert.Equal("obligation_clause", clause.Kind);
        Assert.Equal(new DateOnly(2026, 10, 1), clause.AsOf);
        Assert.True(clause.Synthetic);
        Assert.False(clause.Stale);
        Assert.Equal("SYN-CL-CP-A7", clause.Payload.Fields["clauseId"]);
        Assert.Equal("return_condition_report", clause.Payload.Fields["obligation"]);

        Assert.IsType<SourceRecordNotFound<SourceRecord<TechnicalPayload>>>(
            await technical.GetAsync(CoreCase, utilization.RecordId, cancellationToken));
        Assert.IsType<SourceRecordNotFound<SourceRecord<FinancePayload>>>(
            await finance.GetAsync(CoreCase, rates[0].RecordId, cancellationToken));
        Assert.IsType<SourceRecordNotFound<SourceRecord<ContractsPayload>>>(
            await contracts.GetAsync(CoreCase, clause.RecordId, cancellationToken));
    }

    [Theory]
    [InlineData("rent")]
    [InlineData("maintenance_reserve")]
    [InlineData("security_deposit")]
    [InlineData("reserve_reimbursement")]
    public void Finance_records_accept_each_kind_with_its_exact_payload(string kind)
    {
        Assert.Empty(FinanceRecordValidator.Validate(FinanceRecord(kind)));
    }

    [Theory]
    [InlineData("maintenance_reserve", "rateBasis", "per_cycle")]
    [InlineData("reserve_reimbursement", "status", "claimed")]
    [InlineData("reserve_reimbursement", "status", "paid")]
    public void Finance_records_accept_each_additional_enumerated_value(string kind, string field, string value)
    {
        var fields = FinanceFields(kind);
        fields[field] = value;

        Assert.Empty(FinanceRecordValidator.Validate(FinanceRecord(kind, fields)));
    }

    [Fact]
    public void Finance_records_reject_unknown_kinds_missing_fields_bad_values_and_extra_fields()
    {
        Assert.NotEmpty(FinanceRecordValidator.Validate(FinanceRecord("unknown_kind")));
        foreach (var kind in FinanceKinds)
        {
            var missing = FinanceFields(kind);
            missing.Remove("recordedAmount");
            Assert.NotEmpty(FinanceRecordValidator.Validate(FinanceRecord(kind, missing)));
        }
        var malformed = FinanceFields("rent");
        malformed["currency"] = "usd";
        Assert.NotEmpty(FinanceRecordValidator.Validate(FinanceRecord("rent", malformed)));
        var trailingNewlineCurrency = FinanceFields("rent");
        trailingNewlineCurrency["currency"] = "USD\n";
        Assert.Equal(
            new[] { "Currency must be three uppercase letters." },
            FinanceRecordValidator.Validate(FinanceRecord("rent", trailingNewlineCurrency)));
        Assert.Equal(
            new[] { "Finance payload fields are required." },
            FinanceRecordValidator.Validate(FinanceRecord("rent") with { Payload = new FinancePayload(null!) }));
        var extra = FinanceFields("rent");
        extra["leaseId"] = "lease-001";
        Assert.NotEmpty(FinanceRecordValidator.Validate(FinanceRecord("rent", extra)));
        Assert.NotEmpty(FinanceRecordValidator.Validate(
            FinanceRecord("maintenance_reserve", FinanceFields("security_deposit"))));
    }

    [Fact]
    public void Finance_records_reject_null_field_values_without_throwing()
    {
        var fields = FinanceFields("rent");
        fields["recordedAmount"] = null!;

        Assert.Equal(
            new[] { "Finance amounts must be non-negative decimal strings." },
            FinanceRecordValidator.Validate(FinanceRecord("rent", fields)));
    }

    [Fact]
    public void FixtureBytesThatDifferFromSignedDigestAreRejected()
    {
        // AC-004: a fixture altered without updating its digest is refused before any record is served.
        var tampered = EmbeddedBytes("AirlineDemo.Api.Fixtures.sources.technical.json").Append((byte)'\n').ToArray();

        var error = Assert.Throws<InvalidOperationException>(() =>
            FixtureSourceSystem<TechnicalPayload>.ParseFixture(
                "technical",
                "AirlineDemo.Api.Fixtures.sources.technical.json",
                TechnicalSource.CoreManifest,
                tampered,
                fields => new TechnicalPayload(fields)));

        Assert.Equal(
            "Source fixture 'AirlineDemo.Api.Fixtures.sources.technical.json' does not match its manifest digest.",
            error.Message);
    }

    [Fact]
    public void FixtureRecordCountThatDiffersFromManifestIsRejected()
    {
        // AC-004: the manifest's declared record count must match the fixture's records.
        var counts = new Dictionary<string, int>(TechnicalSource.CoreManifest.RecordCounts) { ["technical"] = 12 };
        var manifest = TechnicalSource.CoreManifest with { RecordCounts = counts };

        var error = Assert.Throws<InvalidOperationException>(() =>
            FixtureSourceSystem<TechnicalPayload>.ParseFixture(
                "technical",
                "AirlineDemo.Api.Fixtures.sources.technical.json",
                manifest,
                EmbeddedBytes("AirlineDemo.Api.Fixtures.sources.technical.json"),
                fields => new TechnicalPayload(fields)));

        Assert.Equal(
            "Source fixture 'AirlineDemo.Api.Fixtures.sources.technical.json' has 23 records; manifest declares 12.",
            error.Message);
    }

    private static byte[] EmbeddedBytes(string resourceName)
    {
        using var stream = typeof(TechnicalSource).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Missing {resourceName}.");
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }
}
