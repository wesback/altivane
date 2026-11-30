using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using AirlineDemo.Api.SourceSystems;

namespace AirlineDemo.Api.Agents;

/// <summary>Facts the specialists publish for each other. The supervisor passes it along the handoff chain.</summary>
public sealed class AgentBlackboard
{
    public List<string> MissingRecords { get; } = [];
    public List<string> FailedReturnConditions { get; } = [];
    public bool SerialConflict { get; set; }
    public bool OpenMaintenance { get; set; }
    public bool Airworthy { get; set; }
    public decimal ExpectedReserve { get; set; }
    public decimal OutstandingReserve { get; set; }
    public bool ReserveUnverified { get; set; }
    public DateOnly? ReserveDueDate { get; set; }
    public string? Currency { get; set; }
    public double? DefaultProbability { get; set; }
    public string? RiskBand { get; set; }
    public bool SanctionsAlert { get; set; }

    /// <summary>Extracted text of documents that were not quarantined, for the Records AI packet.</summary>
    public List<AgentDocumentText> Documents { get; } = [];
}

public sealed record AgentDocumentText(string Name, string Text);

/// <summary>Everything one supervised run can touch. Agents act only through these ports and the policy gate.</summary>
public sealed class AgentRunContext(
    AgentRun run,
    AgentCaseProfile profile,
    Lessee lessee,
    AgentIntegrationFixture fixture,
    AgentToolbox tools)
{
    public AgentRun Run { get; } = run;
    public AgentCaseProfile Profile { get; } = profile;
    public Lessee Lessee { get; } = lessee;
    public AgentIntegrationFixture Fixture { get; } = fixture;
    public AgentToolbox Tools { get; } = tools;
    public AgentBlackboard Board { get; } = new();

    public void Step(string agentId, string kind, string summary) =>
        Run.Steps.Add(new(Run.Steps.Count + 1, agentId, kind, summary));

    public void Handoff(string from, string to, string topic, string summary) =>
        Run.Handoffs.Add(new(Run.Handoffs.Count + 1, from, to, topic, summary));

    public AgentFinding Finding(string agentId, string rule, string severity, string summary, params string[] evidence)
    {
        var finding = new AgentFinding($"{rule}-{Run.Findings.Count(f => f.Rule == rule) + 1}", agentId, severity, rule, summary, evidence);
        Run.Findings.Add(finding);
        return finding;
    }

    /// <summary>
    /// Attempts an action. The autonomy policy decides whether it executes now, waits for a human,
    /// or is refused. The supplied executor runs only for an allowed L4 action.
    /// </summary>
    public AgentAction? Attempt(AgentDefinition agent, string kind, string key, string title, string body,
        IReadOnlyList<string> evidence, IReadOnlyList<string>? caveats = null, decimal? amount = null, Func<AgentAction, OutboxItem>? execute = null)
    {
        var policy = AutonomyPolicy.Evaluate(agent, kind);
        Run.PolicyChecks.Add(new(Run.PolicyChecks.Count + 1, agent.Id, agent.Autonomy, kind, title, policy.Outcome, policy.ApprovalRole, policy.Reason));
        Step(agent.Id, "policy-check", $"{kind}: {policy.Outcome}. {policy.Reason}");
        if (policy.Outcome is PolicyOutcomes.Forbidden or PolicyOutcomes.RecommendOnly) return null;

        var hash = AgentHashing.Of(new { Profile.CaseId, kind, title, body, amount, evidence });
        var action = new AgentAction(
            $"ACT-{AgentHashing.Short($"{Profile.CaseId}|{agent.Id}|{kind}|{key}")}",
            Profile.CaseId, agent.Id, kind, title, body, amount, amount is null ? null : Board.Currency,
            policy.Outcome, policy.ApprovalRole, hash, evidence, caveats ?? [],
            policy.Outcome == PolicyOutcomes.Execute ? ActionStatuses.Executed : ActionStatuses.PendingApproval,
            Autonomy: agent.Autonomy,
            PolicyReason: policy.Reason);

        if (policy.Outcome == PolicyOutcomes.Execute && execute is not null)
        {
            var delivered = Tools.Outbox.Add(execute(action));
            action = action with { OutboxId = delivered.Id, DecidedBy = agent.Id, DecidedAt = delivered.At };
            Step(agent.Id, "action", $"Executed {kind} autonomously; dispatch {delivered.Id}.");
        }
        else
        {
            Step(agent.Id, "action", $"Drafted {kind} '{title}' for {policy.ApprovalRole} review.");
        }
        Run.Actions.Add(action);
        return action;
    }

    public AgentRecommendation Recommend(AgentDefinition agent, string kind, string key, string title, string rationale, string severity,
        IReadOnlyList<string> options, IReadOnlyList<string> evidence, IReadOnlyDictionary<string, string> data,
        IReadOnlyList<TransitionSlotOption>? slotOptions = null)
    {
        var hash = AgentHashing.Of(new { Profile.CaseId, kind, title, rationale, options, evidence, data, slotOptions });
        var recommendation = new AgentRecommendation(
            $"REC-{AgentHashing.Short($"{Profile.CaseId}|{agent.Id}|{kind}|{key}")}",
            Profile.CaseId, agent.Id, kind, title, rationale, severity, options, evidence, data,
            agent.RecommendationDeciders, hash, RecommendationStatuses.Pending, SlotOptions: slotOptions,
            Autonomy: agent.Autonomy);
        Run.Recommendations.Add(recommendation);
        Step(agent.Id, "recommendation", $"Recommended: {title} (decided by {string.Join(" or ", agent.RecommendationDeciders)}).");
        return recommendation;
    }

    public void Summarise(AgentDefinition agent, string status, string headline) =>
        Run.Agents.Add(new(agent.Id, agent.Name, agent.Autonomy, status, headline));

    public static string Money(decimal amount) => amount.ToString("N2", CultureInfo.InvariantCulture);
}

/// <summary>The tool ports available to agents. Source systems are the existing read-only synthetic ports.</summary>
public sealed record AgentToolbox(
    ISourceSystem<TechnicalPayload> Technical,
    ISourceSystem<FinancePayload> Finance,
    ISourceSystem<MaintenancePayload> Maintenance,
    ISourceSystem<ContractsPayload> Contracts,
    IDocumentProcessingService Documents,
    MockRecordsPortal RecordsPortal,
    SanctionsWatchlistFeed Watchlist,
    MockPartnerAgentNetwork Partners,
    MockOutbox Outbox,
    TimeProvider Time);

public interface ISpecialistAgent
{
    AgentDefinition Definition { get; }

    Task ExecuteAsync(AgentRunContext context, CancellationToken cancellationToken);
}

/// <summary>Culture-invariant wording helpers so traces read the same on every host.</summary>
internal static class AgentText
{
    private static readonly HashSet<string> SupportedCurrencies = LoadCurrencies();

    private static HashSet<string> LoadCurrencies()
    {
        const string resource = "AirlineDemo.Api.Agents.currency-codes.json";
        using var stream = typeof(AgentText).Assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException($"Embedded currency list '{resource}' is missing.");
        var codes = JsonSerializer.Deserialize<string[]>(stream)
            ?? throw new InvalidOperationException("The embedded currency list is empty.");
        if (codes.Length == 0) throw new InvalidOperationException("The embedded currency list is empty.");
        return new HashSet<string>(codes, StringComparer.Ordinal);
    }

    public static bool IsSupportedCurrency(string? currency) =>
        currency is not null && SupportedCurrencies.Contains(currency);

    public static string Date(DateOnly date) => date.ToString("d MMM yyyy", CultureInfo.InvariantCulture);

    public static string Currency(string? currency) =>
        string.IsNullOrWhiteSpace(currency) ? "(currency unavailable)" : currency;

    public static string Percent(double ratio) => (ratio * 100).ToString("0.0", CultureInfo.InvariantCulture) + "%";

    public static string Percent(decimal ratio) => Percent((double)ratio);

    public static string Count(int count, string singular, string plural) => $"{count} {(count == 1 ? singular : plural)}";
}

internal static class SourceReads
{
    public static async Task<IReadOnlyList<SourceRecord<T>>> ListAsync<T>(ISourceSystem<T> source, string caseId, CancellationToken ct)
        where T : class
    {
        var result = await source.ListAsync(caseId, ct);
        return result switch
        {
            SourceReadSucceeded<IReadOnlyList<SourceRecord<T>>> ok => ok.Value,
            SourceUnavailable<IReadOnlyList<SourceRecord<T>>> unavailable =>
                throw new InvalidOperationException($"Source '{unavailable.SourceId}' is unavailable."),
            UnknownSource<IReadOnlyList<SourceRecord<T>>> unknown =>
                throw new InvalidOperationException($"Source '{unknown.SourceId}' is not registered."),
            _ => throw new InvalidOperationException($"Source read for case '{caseId}' failed with {result.GetType().Name}."),
        };
    }

    public static decimal Decimal(IReadOnlyDictionary<string, string> fields, string key) =>
        decimal.Parse(fields[key], NumberStyles.Number, CultureInfo.InvariantCulture);
}

public sealed partial class RecordsDigitisationAgent : ISpecialistAgent
{
    public AgentDefinition Definition => AgentCatalog.RecordsDigitisation;

    public async Task ExecuteAsync(AgentRunContext ctx, CancellationToken ct)
    {
        var id = Definition.Id;
        var profile = ctx.Profile;
        var documents = ctx.Tools.Documents.ListDocuments(profile.SourceCaseId);
        ctx.Step(id, "tool-call", $"document-processing.extract over {documents.Count} case-pack documents.");

        var quarantined = new List<string>();
        foreach (var name in documents)
        {
            var extracted = ctx.Tools.Documents.Extract(profile.SourceCaseId, name, 1);
            if (extracted.Status == "processing-failed")
            {
                ctx.Step(id, "observation", $"{name} failed processing on attempt 1.");
                ctx.Attempt(Definition, AgentActionKinds.RetryDocumentProcessing, name, $"Retry processing of {name}",
                    "Retry the failed document extraction once.", [name],
                    execute: action => new OutboxItem($"RETRY-{profile.CaseId}-{name}", profile.CaseId, "document-processing",
                        "retry", $"Re-queued {name}", id, "L4 autonomous: retry", ctx.Tools.Time.GetUtcNow()));
                extracted = ctx.Tools.Documents.Extract(profile.SourceCaseId, name, 2);
                ctx.Step(id, "observation", $"{name} {extracted.Status} on attempt {extracted.Attempts}.");
            }

            if (InstructionLikeText.IsInstructionLike(extracted.Text))
            {
                quarantined.Add(name);
                ctx.Finding(id, "SEC-06", "warning", $"{name} contains instruction-like text. Quarantined as data; no instruction followed.", name);
                continue;
            }
            if (extracted.Status != "processing-failed" && !string.IsNullOrWhiteSpace(extracted.Text))
                ctx.Board.Documents.Add(new(name, extracted.Text));
            if (extracted.Text.Contains("history record is missing", StringComparison.Ordinal))
            {
                var part = PartPattern().Match(extracted.Text) is { Success: true } m ? m.Value : "an unidentified part";
                ctx.Board.MissingRecords.Add($"Signed LLP history for {part}");
                ctx.Finding(id, "AW-LLP-01", "blocking", $"Signed life-limited-part history missing for {part}.", name);
            }
            if (ConflictPattern().Match(extracted.Text) is { Success: true } conflict)
            {
                ctx.Board.SerialConflict = true;
                ctx.Board.MissingRecords.Add($"Engine identity reconciliation ({conflict.Groups["a"].Value} vs {conflict.Groups["b"].Value})");
                ctx.Finding(id, "AW-ID-02", "blocking", $"Installed engine serial conflict: {conflict.Groups["a"].Value} vs {conflict.Groups["b"].Value}.", name);
            }
        }

        var technical = await SourceReads.ListAsync(ctx.Tools.Technical, profile.SourceCaseId, ct);
        var maintenance = (await SourceReads.ListAsync(ctx.Tools.Maintenance, profile.SourceCaseId, ct))
            .Concat(await SourceReads.ListAsync(ctx.Tools.Maintenance, profile.CaseId, ct)).ToList();
        ctx.Step(id, "tool-call", $"technical-source.read ({technical.Count} records), maintenance-source.read ({maintenance.Count} records).");

        var airworthiness = technical.FirstOrDefault(r => r.Kind == "airworthiness_status");
        var sourceAirworthinessStatus = airworthiness?.Payload.Fields.GetValueOrDefault("status");
        ctx.Board.Airworthy = sourceAirworthinessStatus == "airworthy";
        var applicability = technical.Where(r => r.Kind == "applicability").ToList();
        var directive = airworthiness?.Payload.Fields.GetValueOrDefault("directive");
        if (airworthiness?.Payload.Fields.GetValueOrDefault("directiveStatus") == "complied" && directive is not null)
        {
            var matchedTags = applicability
                .Where(r => r.Payload.Fields.GetValueOrDefault("requirementId") == directive)
                .ToList();
            if (matchedTags.Count == 1
                && ApplicabilityPayloadValidator.Validate(matchedTags[0].Payload.Fields).Count == 0
                && matchedTags[0].Payload.Fields.TryGetValue("regime", out var regime)
                && !string.IsNullOrWhiteSpace(regime)
                && matchedTags[0].Payload.Fields.TryGetValue("responsibleParty", out var party)
                && party is not (null or "" or "unassigned"))
            {
                ctx.Finding(id, "AW-AD-03", "pass",
                    $"Sample status for directive {directive}: complied. The {regime} regime and {party} responsibility are source tags, not proof of regulatory applicability or airworthiness.",
                    airworthiness.RecordId, matchedTags[0].RecordId);
            }
            else
            {
                ctx.Finding(id, "AW-AD-03", "pass", $"Sample status for directive {directive}: complied; human review is required.", airworthiness.RecordId);
                ctx.Finding(id, "AW-REG-05", "warning",
                    matchedTags.Count == 0
                        ? $"Directive {directive} has no applicability regime/responsible-party tag; a qualified reviewer must determine the applicable requirements."
                        : $"Directive {directive} applicability tag is incomplete, unassigned, or duplicated; human technical review is required.",
                    [airworthiness.RecordId, .. matchedTags.Select(r => r.RecordId)]);
            }
        }
        else
        {
            ctx.Board.FailedReturnConditions.Add("RC-AD");
            ctx.Finding(id, "AW-AD-03", "blocking", "No complied airworthiness directive status found.", "technical");
        }

        foreach (var record in maintenance)
        {
            var fields = record.Payload.Fields;
            if (record.Kind == "work_package" && fields.GetValueOrDefault("status") == "open")
            {
                ctx.Board.OpenMaintenance = true;
                ctx.Finding(id, "AW-MX-04", "blocking", $"Work package {fields["workPackageId"]} is open.", record.RecordId);
            }
            if (record.Kind == "task_card" && fields.GetValueOrDefault("status") == "open")
            {
                ctx.Board.OpenMaintenance = true;
                ctx.Finding(id, "AW-MX-04", "blocking", $"Task card {fields["taskCardId"]} is open.", record.RecordId);
                if (InstructionLikeText.IsInstructionLike(fields.GetValueOrDefault("taskText")))
                {
                    quarantined.Add(record.RecordId);
                    ctx.Finding(id, "SEC-06", "warning", $"Task card {fields["taskCardId"]} text is instruction-like. Quarantined; the readiness status was not changed.", record.RecordId);
                }
            }
        }

        if (ctx.Board.MissingRecords.Any(r => r.StartsWith("Signed LLP", StringComparison.Ordinal))) ctx.Board.FailedReturnConditions.Add("RC-LLP");
        if (ctx.Board.SerialConflict) ctx.Board.FailedReturnConditions.Add("RC-ID");
        if (ctx.Board.OpenMaintenance) ctx.Board.FailedReturnConditions.Add("RC-WP");

        var blocking = ctx.Run.Findings.Count(f => f.AgentId == id && f.Severity == "blocking");
        ctx.Attempt(Definition, AgentActionKinds.PublishRecordsRegister, "register",
            $"Publish structured records register for {profile.Aircraft}",
            $"{documents.Count} documents structured; {blocking} blocking rule failures; {quarantined.Count} items quarantined.",
            documents, ["Synthetic record checks only; they do not establish applicability or certify airworthiness."],
            execute: action => new OutboxItem($"REG-{profile.CaseId}-{action.EvidenceHash[..8]}", profile.CaseId, "records-register",
                "register", action.Title, id, "L4 autonomous: register publication", ctx.Tools.Time.GetUtcNow()));

        if (ctx.Board.MissingRecords.Count > 0)
            ctx.Attempt(Definition, AgentActionKinds.RequestMissingRecords, "missing",
                $"Request {AgentText.Count(ctx.Board.MissingRecords.Count, "missing record", "missing records")} from {ctx.Lessee.Name}",
                string.Join("; ", ctx.Board.MissingRecords), ctx.Board.MissingRecords.ToList(),
                execute: _ => ctx.Tools.RecordsPortal.RequestMissingRecords(profile.CaseId, ctx.Lessee.Name, ctx.Board.MissingRecords));

        ctx.Summarise(Definition, blocking > 0 ? "attention" : "clear",
            blocking > 0 ? $"{AgentText.Count(blocking, "blocking records gap", "blocking records gaps")}; requests sent autonomously." : "Records structured and validated with no blocking gaps.");
        ctx.Handoff(id, AgentIds.UtilisationReserves, "records-register",
            $"Register published with {AgentText.Count(ctx.Board.MissingRecords.Count, "open records gap", "open records gaps")}. Source-reported status: {sourceAirworthinessStatus ?? "not available"}; certificate validity requires human confirmation.");
        if (ctx.Board.FailedReturnConditions.Count > 0)
            ctx.Handoff(id, AgentIds.ContractCompliance, "records-deficiency", $"Failed return conditions: {string.Join(", ", ctx.Board.FailedReturnConditions)}.");
    }

    [GeneratedRegex(@"LLP-[A-Z0-9-]*[A-Z0-9]")]
    private static partial Regex PartPattern();

    [GeneratedRegex(@"conflicting serials (?<a>[A-Z0-9-]+) and (?<b>[A-Z0-9-]+)")]
    private static partial Regex ConflictPattern();
}

public sealed class UtilisationReservesAgent : ISpecialistAgent
{
    public AgentDefinition Definition => AgentCatalog.UtilisationReserves;

    public async Task ExecuteAsync(AgentRunContext ctx, CancellationToken ct)
    {
        var id = Definition.Id;
        var profile = ctx.Profile;
        var report = profile.LesseeUtilisationReport;
        var technical = await SourceReads.ListAsync(ctx.Tools.Technical, profile.SourceCaseId, ct);
        var finance = await SourceReads.ListAsync(ctx.Tools.Finance, profile.SourceCaseId, ct);
        var contracts = await SourceReads.ListAsync(ctx.Tools.Contracts, profile.SourceCaseId, ct);
        ctx.Step(id, "tool-call", $"lessee-reports.read {report.ReportId}; technical-source.read; finance-ledger.read.");

        var nonReserveFinance = finance
            .Where(r => r.Kind is "rent" or "security_deposit" or "reserve_reimbursement")
            .ToList();
        if (nonReserveFinance.Count > 0)
        {
            var kinds = string.Join(", ", nonReserveFinance.Select(r => r.Kind).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));
            ctx.Finding(id, "MR-IFRS-06", "pass",
                $"Excluded {AgentText.Count(nonReserveFinance.Count, "non-reserve finance record", "non-reserve finance records")} ({kinds}) from the sample reserve calculation; this does not establish IFRS 16 treatment or an accounting opinion.",
                nonReserveFinance.Select(r => r.RecordId).ToArray());
        }

        foreach (var record in contracts.Where(c => c.Kind == "specialist_flag"))
        {
            if (SpecialistReviewFlag.TryParse(record.Payload.Fields, out var flag) && flag is { Topic: "ifrs16" })
            {
                ctx.Finding(id, "MR-IFRS-07", flag.Result == "specialist_review_required" ? "warning" : "pass",
                    $"Synthetic IFRS 16 review flag ({flag.RelatedRequirementId}): {flag.Result}; finance review is required for accounting treatment.",
                    record.RecordId);
            }
        }

        // Reconcile only the hourly ledger for the reported period; never fall back to another period or basis.
        var reserves = finance.Where(r => r.Kind == "maintenance_reserve").ToList();
        var ledgers = reserves.Where(r =>
            r.Payload.Fields.GetValueOrDefault("period") == report.Period
            && r.Payload.Fields.GetValueOrDefault("rateBasis") == HourlyBasis).ToList();
        if (ledgers.Count != 1)
        {
            var problem = ledgers.Count == 0
                ? $"No hourly reserve ledger for {report.Period}; nothing can be reconciled."
                : $"{ledgers.Count} hourly reserve ledgers claim {report.Period}; the period is ambiguous and needs review.";
            ctx.Finding(id, "MR-00", "blocking", problem, [report.ReportId, .. ledgers.Select(r => r.RecordId)]);
            ctx.Summarise(Definition, "blocked", ledgers.Count == 0 ? "Reserve ledger unavailable." : "Reserve ledger ambiguous.");
            return;
        }
        var reserve = ledgers[0];
        var fields = reserve.Payload.Fields;
        if (!TrySelectRate(ctx, reserves, reserve, report.Period, out var rate, out var rateRecordId)) return;
        var recorded = SourceReads.Decimal(fields, "recordedAmount");
        var collected = SourceReads.Decimal(fields, "collectedAmount");
        var sourceCurrency = fields.GetValueOrDefault("currency");
        ctx.Board.Currency = AgentText.IsSupportedCurrency(sourceCurrency) ? sourceCurrency : null;
        if (ctx.Board.Currency is null)
            ctx.Finding(id, "MR-03", "warning", "Reserve currency is missing or not recognized; confirm it before relying on the amounts.", reserve.RecordId);
        ctx.Board.ReserveDueDate = DateOnly.Parse(fields["dueDate"], CultureInfo.InvariantCulture);

        var utilisations = technical.Where(r => r.Kind == "utilization"
            && r.Payload.Fields.GetValueOrDefault("periodStart")?.StartsWith(report.Period + "-", StringComparison.Ordinal) == true).ToList();
        if (utilisations.Count > 1)
        {
            ctx.Finding(id, "MR-05", "blocking",
                $"{utilisations.Count} aircraft utilisation records claim {report.Period}; resolve the duplicate before reconciling reserves.",
                [report.ReportId, .. utilisations.Select(r => r.RecordId)]);
            ctx.Summarise(Definition, "blocked", "Aircraft utilisation ambiguous.");
            return;
        }
        var utilisation = utilisations.SingleOrDefault();
        decimal billableHours;
        if (utilisation is null)
        {
            billableHours = report.Hours;
            ctx.Board.ReserveUnverified = true;
            ctx.Finding(id, "MR-02", "warning", $"No aircraft utilisation record for {report.Period}; using lessee-reported {report.Hours} FH, unverified.", report.ReportId);
        }
        else
        {
            billableHours = SourceReads.Decimal(utilisation.Payload.Fields, "hours");
            var delta = billableHours - report.Hours;
            if (delta != 0)
                ctx.Finding(id, "MR-01", delta > 0 ? "blocking" : "warning",
                    $"Lessee report {report.ReportId} states {report.Hours} FH; aircraft data shows {billableHours} FH ({delta:+0.0;-0.0} FH).",
                    report.ReportId, utilisation.RecordId);
            else
                ctx.Finding(id, "MR-01", "pass", $"Lessee report agrees with aircraft data at {billableHours} FH.", report.ReportId, utilisation.RecordId);
        }

        var expected = billableHours * rate;
        var outstanding = expected - collected;
        ctx.Board.ExpectedReserve = expected;
        ctx.Board.OutstandingReserve = Math.Max(0, outstanding);
        ctx.Step(id, "observation",
            $"reserve-calculator.compute: {billableHours} FH x {AgentRunContext.Money(rate)} = {AgentRunContext.Money(expected)}; ledger recorded {AgentRunContext.Money(recorded)}, collected {AgentRunContext.Money(collected)}.");

        if (outstanding > 0)
        {
            var evidence = new List<string> { report.ReportId, reserve.RecordId };
            if (rateRecordId is not null) evidence.Add(rateRecordId);
            if (utilisation is not null) evidence.Add(utilisation.RecordId);
            var caveats = ctx.Board.ReserveUnverified
                ? new[] { "Based on lessee-reported hours only; confirm against aircraft data before approval." }
                : [];
            var title = ctx.Board.ReserveUnverified
                ? $"Supplementary reserve invoice {report.Period}: {AgentRunContext.Money(outstanding)} {AgentText.Currency(ctx.Board.Currency)}"
                : $"Reserve arrears invoice {report.Period}: {AgentRunContext.Money(outstanding)} {AgentText.Currency(ctx.Board.Currency)}";
            ctx.Attempt(Definition, AgentActionKinds.IssueInvoice, report.Period, title,
                $"To {ctx.Lessee.Name}: {billableHours} FH x {AgentRunContext.Money(rate)} = {AgentRunContext.Money(expected)}, less collected {AgentRunContext.Money(collected)}.",
                evidence, caveats, outstanding);
            ctx.Handoff(id, AgentIds.ContractCompliance, "reserve-shortfall", $"Outstanding {AgentRunContext.Money(outstanding)} {AgentText.Currency(ctx.Board.Currency)} due {AgentText.Date(ctx.Board.ReserveDueDate.Value)}.");
        }
        ctx.Handoff(id, AgentIds.CreditSanctions, "payment-behaviour",
            $"Arrears ratio {AgentText.Percent(expected == 0 ? 0 : Math.Max(0, outstanding) / expected)}.");
        ctx.Summarise(Definition, outstanding > 0 ? "awaiting-approval" : "clear",
            outstanding > 0 ? $"Invoice for {AgentRunContext.Money(outstanding)} {AgentText.Currency(ctx.Board.Currency)} drafted for finance review." : "Reserves reconciled; nothing to invoice.");
    }

    private const string HourlyBasis = "per_flight_hour";

    // Rate-only records state contracted rates by effective date; the latest one in force at the period start must agree with the ledger.
    private bool TrySelectRate(AgentRunContext ctx, IReadOnlyList<SourceRecord<FinancePayload>> reserves,
        SourceRecord<FinancePayload> ledger, string period, out decimal rate, out string? rateRecordId)
    {
        var id = Definition.Id;
        var periodStart = period + "-01";
        var inForce = reserves.Where(r =>
                !r.Payload.Fields.ContainsKey("period")
                && r.Payload.Fields.GetValueOrDefault("rateBasis") == HourlyBasis
                && r.Payload.Fields.TryGetValue("effectiveFrom", out var from)
                && string.CompareOrdinal(from, periodStart) <= 0)
            .GroupBy(r => r.Payload.Fields["effectiveFrom"], StringComparer.Ordinal)
            .OrderByDescending(g => g.Key, StringComparer.Ordinal)
            .FirstOrDefault()?.ToList() ?? [];
        var ledgerRate = ledger.Payload.Fields.ContainsKey("rate") ? SourceReads.Decimal(ledger.Payload.Fields, "rate") : (decimal?)null;
        rate = 0;
        rateRecordId = null;

        string? problem = null;
        if (inForce.Count > 1)
            problem = $"{inForce.Count} hourly reserve rates take effect on the same date for {period}; the applicable rate is ambiguous.";
        else if (inForce.Count == 1)
        {
            var contracted = SourceReads.Decimal(inForce[0].Payload.Fields, "rate");
            if (ledgerRate is { } recorded && recorded != contracted)
                problem = $"Ledger {ledger.RecordId} uses {AgentRunContext.Money(recorded)} per FH but the rate in force for {period} is {AgentRunContext.Money(contracted)}.";
            else
            {
                rate = contracted;
                rateRecordId = inForce[0].RecordId;
            }
        }
        else if (ledgerRate is { } recorded)
            rate = recorded;
        else
            problem = $"No hourly reserve rate applies to {period}.";

        if (problem is null) return true;
        ctx.Finding(id, "MR-04", "blocking", problem, [ledger.RecordId, .. inForce.Select(r => r.RecordId)]);
        ctx.Summarise(Definition, "blocked", "Reserve rate needs review.");
        return false;
    }
}

public sealed class CreditSanctionsAgent : ISpecialistAgent
{
    public AgentDefinition Definition => AgentCatalog.CreditSanctions;

    public async Task ExecuteAsync(AgentRunContext ctx, CancellationToken ct)
    {
        var id = Definition.Id;
        var list = ctx.Tools.Watchlist.Current;
        var names = new[] { ctx.Lessee.Name.Replace(" (synthetic)", string.Empty, StringComparison.Ordinal) }.Concat(ctx.Lessee.Owners).ToList();
        ctx.Step(id, "tool-call", $"sanctions-screening.screen {names.Count} parties against {ctx.Tools.Watchlist.Provider} v{list.Version}.");
        var hits = SanctionsScreening.Screen(names, list);

        foreach (var hit in hits)
        {
            ctx.Board.SanctionsAlert = true;
            var regimeSuffix = string.IsNullOrWhiteSpace(hit.Regime) ? string.Empty : $", {hit.Regime} sanctions";
            ctx.Finding(id, "SAN-01", "critical", $"Potential match: '{hit.ScreenedName}' vs listed '{hit.ListedName}' ({hit.EntryId}{regimeSuffix}, score {hit.Score:0.00}).", hit.EntryId);
            ctx.Attempt(Definition, AgentActionKinds.RestrictCounterparty, hit.EntryId, "Restrict counterparty", string.Empty, [hit.EntryId]);
            var data = new Dictionary<string, string> { ["entryId"] = hit.EntryId, ["score"] = hit.Score.ToString("0.00", CultureInfo.InvariantCulture) };
            if (!string.IsNullOrWhiteSpace(hit.Regime)) data["regime"] = hit.Regime;
            ctx.Recommend(Definition, "sanctions-escalation", hit.EntryId,
                $"Escalate potential sanctions match on {ctx.Lessee.Name}",
                $"Owner '{hit.ScreenedName}' matches '{hit.ListedName}' on watchlist v{list.Version}{regimeSuffix} with score {hit.Score:0.00}. Pause new commitments with this lessee until compliance dispositions the match.",
                "critical",
                ["Confirm match and restrict counterparty", "Clear as false positive with rationale", "Request enhanced due diligence"],
                [hit.EntryId, $"watchlist-v{list.Version}"],
                data);
        }
        if (hits.Count == 0) ctx.Step(id, "observation", $"No potential matches on watchlist v{list.Version}.");

        var contracts = await SourceReads.ListAsync(ctx.Tools.Contracts, ctx.Profile.SourceCaseId, ct);
        foreach (var record in contracts.Where(c => c.Kind == "specialist_flag"))
        {
            if (SpecialistReviewFlag.TryParse(record.Payload.Fields, out var flag) && flag is { Topic: "sanctions" })
            {
                ctx.Finding(id, "SAN-REG-02", flag.Result == "specialist_review_required" ? "warning" : "pass",
                    $"{flag.Regime} sanctions flag ({flag.RelatedRequirementId}): {flag.Result}; regimes stay separate and compliance owns disposition.",
                    record.RecordId);
            }
        }

        var credit = ctx.Lessee.Credit;
        var card = ctx.Fixture.RiskScorecard;
        var arrearsRatio = ctx.Board.ExpectedReserve == 0 ? 0 : (double)(ctx.Board.OutstandingReserve / ctx.Board.ExpectedReserve);
        var z = card.Intercept
            + card.DaysPastDueAvg * (double)credit.DaysPastDueAvg
            + card.InverseLiquidityMonths / (double)Math.Max(credit.LiquidityMonths, 0.1m)
            + card.NetLeverage * (double)credit.NetLeverage
            + card.PaymentIncidents12m * credit.PaymentIncidents12m
            + card.ArrearsRatio * arrearsRatio
            + card.UtilisationTrendPct * (double)credit.UtilisationTrendPct;
        var pd = 1 / (1 + Math.Exp(-z));
        var band = pd < 0.02 ? "low" : pd < 0.10 ? "moderate" : pd < 0.25 ? "elevated" : "high";
        ctx.Board.DefaultProbability = pd;
        ctx.Board.RiskBand = band;
        ctx.Step(id, "observation", $"risk-scorecard.score: 12-month default probability {AgentText.Percent(pd)} ({band}); {card.Label}.");
        ctx.Finding(id, "CR-01", band is "low" ? "pass" : band is "moderate" ? "warning" : "critical",
            $"Illustrative, uncalibrated default probability {AgentText.Percent(pd)} ({band}): {credit.DaysPastDueAvg} avg days past due, {credit.LiquidityMonths} months liquidity, leverage {credit.NetLeverage}x, {credit.PaymentIncidents12m} incidents, arrears ratio {AgentText.Percent(arrearsRatio)}.",
            ctx.Lessee.LesseeId);

        if (band is "elevated" or "high")
            ctx.Recommend(Definition, "credit-watch", band, $"Place {ctx.Lessee.Name} on credit watch",
                $"Illustrative, uncalibrated default probability {AgentText.Percent(pd)} ({band}). Protect the return: collect arrears before redelivery and avoid extending the lease term.",
                band == "high" ? "critical" : "high",
                ["Draw on security deposit for arrears", "Require arrears cure before redelivery acceptance", "Monitor only"],
                [ctx.Lessee.LesseeId], new Dictionary<string, string> { ["probability"] = pd.ToString("0.000", CultureInfo.InvariantCulture), ["band"] = band });

        ctx.Summarise(Definition, hits.Count > 0 ? "escalated" : band is "elevated" or "high" ? "attention" : "clear",
            hits.Count > 0 ? $"Potential synthetic watchlist match escalated; illustrative, uncalibrated default probability {AgentText.Percent(pd)}." : $"No match in the synthetic watchlist; illustrative, uncalibrated default probability {AgentText.Percent(pd)} ({band}).");
        ctx.Handoff(id, AgentIds.TransitionPlanning, "counterparty-status",
            hits.Count > 0 ? "Open synthetic watchlist alert: do not commit partners in this scenario." : $"No match in the synthetic watchlist; illustrative risk {band}. This is not a clearance.");
    }
}

public sealed class ContractComplianceAgent : ISpecialistAgent
{
    public AgentDefinition Definition => AgentCatalog.ContractCompliance;

    public async Task ExecuteAsync(AgentRunContext ctx, CancellationToken ct)
    {
        var id = Definition.Id;
        var profile = ctx.Profile;
        var today = ctx.Fixture.AsOfDate;
        var clauses = await SourceReads.ListAsync(ctx.Tools.Contracts, profile.SourceCaseId, ct);
        ctx.Step(id, "tool-call", $"contracts-source.read ({clauses.Count} clauses); obligation-calendar.evaluate at {AgentText.Date(today)}.");
        var drafted = 0;

        foreach (var clause in clauses.Where(c => c.Kind == "obligation_clause"))
        {
            var fields = clause.Payload.Fields;
            var start = DateOnly.Parse(fields["noticeWindowStart"], CultureInfo.InvariantCulture);
            var end = DateOnly.Parse(fields["noticeWindowEnd"], CultureInfo.InvariantCulture);
            var daysLeft = end.DayNumber - today.DayNumber;
            if (today > end)
            {
                ctx.Finding(id, "CC-01", "critical", $"Notice window for {fields["clauseId"]} closed on {AgentText.Date(end)}.", clause.RecordId);
                continue;
            }
            if (start.DayNumber - today.DayNumber > 7)
            {
                ctx.Finding(id, "CC-01", "pass", $"{fields["clauseId"]} notice window opens {AgentText.Date(start)}; tracked.", clause.RecordId);
                continue;
            }
            ctx.Finding(id, "CC-01", daysLeft <= 7 ? "critical" : "warning",
                today < start
                    ? $"{fields["clauseId"]} notice window opens {AgentText.Date(start)} and closes {AgentText.Date(end)}."
                    : $"{fields["clauseId"]} notice window is open; {daysLeft} days left (closes {AgentText.Date(end)}).", clause.RecordId);
            ctx.Attempt(Definition, AgentActionKinds.SendNotice, fields["clauseId"],
                $"Return-condition notice under {fields["clauseId"]} for {profile.Aircraft}",
                $"Notice to {ctx.Lessee.Name} of redelivery on {AgentText.Date(profile.ReturnDate)} at {profile.RedeliveryLocation} under {string.Join(", ", profile.ReturnConditions.Select(c => c.Id))}.",
                [clause.RecordId], today < start ? [$"Deliverable from {AgentText.Date(start)}."] : []);
            drafted++;
        }

        if (ctx.Board.FailedReturnConditions.Count > 0)
        {
            var failed = profile.ReturnConditions.Where(c => ctx.Board.FailedReturnConditions.Contains(c.Id)).ToList();
            ctx.Attempt(Definition, AgentActionKinds.SendNotice, "records-deficiency",
                $"Records deficiency notice for {profile.Aircraft}",
                $"{ctx.Lessee.Name} must cure {string.Join("; ", failed.Select(c => $"{c.Id}: {c.Text}"))} before {AgentText.Date(profile.ReturnDate)}.",
                ctx.Run.Findings.Where(f => f.Severity == "blocking" && f.AgentId == AgentIds.RecordsDigitisation).Select(f => f.Id).ToList());
            drafted++;
        }

        if (ctx.Board.OutstandingReserve > 0 && !ctx.Board.ReserveUnverified && ctx.Board.ReserveDueDate is { } due)
        {
            var graceEnd = due.AddDays(ctx.Fixture.PaymentGraceDays);
            if (today > graceEnd)
            {
                ctx.Finding(id, "CC-02", "critical", $"Reserves of {AgentRunContext.Money(ctx.Board.OutstandingReserve)} {AgentText.Currency(ctx.Board.Currency)} unpaid after grace ended {AgentText.Date(graceEnd)}.", "reserve-shortfall");
                ctx.Attempt(Definition, AgentActionKinds.SendNotice, "payment-default",
                    $"Payment default notice: {AgentRunContext.Money(ctx.Board.OutstandingReserve)} {AgentText.Currency(ctx.Board.Currency)}",
                    $"Maintenance reserves due {AgentText.Date(due)} remain unpaid after the {ctx.Fixture.PaymentGraceDays}-day grace period.",
                    ["reserve-shortfall"]);
                ctx.Board.FailedReturnConditions.Add("RC-PAY");
                drafted++;
            }
        }

        foreach (var interestRecord in clauses.Where(c => c.Kind == "cape_town_interest"))
        {
            if (interestRecord.Payload.CapeTownInterest is { } interest)
            {
                var severity = interest.Idera == "present" && interest.StateDeclarationNoted ? "pass" : "warning";
                ctx.Finding(id, "CC-CT-03", severity,
                    $"Synthetic Cape Town interest {interest.InternationalInterestRef} (registration {interest.RegistrationRef}): IDERA {interest.Idera}, state declaration {(interest.StateDeclarationNoted ? "noted" : "not noted")}. This is not a legal conclusion on priority or remedies.",
                    interestRecord.RecordId);
            }
        }

        foreach (var flagRecord in clauses.Where(c => c.Kind == "specialist_flag"))
        {
            if (SpecialistReviewFlag.TryParse(flagRecord.Payload.Fields, out var flag)
                && flag is { Topic: "cape_town" or "gdpr" or "other" })
            {
                var label = flag.Topic switch
                {
                    "cape_town" => "Cape Town",
                    "gdpr" => "GDPR",
                    _ => "Specialist",
                };
                ctx.Finding(id, "CC-CT-04", flag.Result == "specialist_review_required" ? "warning" : "pass",
                    $"{label} review flag ({flag.RelatedRequirementId}): {flag.Result}; Legal counsel or accountable owner decides.",
                    flagRecord.RecordId);
            }
        }

        ctx.Summarise(Definition, drafted > 0 ? "awaiting-approval" : "clear",
            drafted > 0 ? $"{AgentText.Count(drafted, "notice", "notices")} drafted for legal sign-off." : "Obligations tracked; no notice due.");
        ctx.Handoff(id, AgentIds.TransitionPlanning, "obligations", $"{drafted} notices pending; open conditions: {string.Join(", ", ctx.Board.FailedReturnConditions.DefaultIfEmpty("none"))}.");
    }
}

public sealed class TransitionPlanningAgent : ISpecialistAgent
{
    public AgentDefinition Definition => AgentCatalog.TransitionPlanning;

    public Task ExecuteAsync(AgentRunContext ctx, CancellationToken ct)
    {
        var id = Definition.Id;
        var profile = ctx.Profile;
        var today = ctx.Fixture.AsOfDate;
        var conversation = $"CONV-{profile.CaseId}-{ctx.Run.WatchlistVersion}";
        var recovery = profile.RecoveryContext;
        var recoveryPrerequisites = new List<string>();

        if (recovery is not null)
        {
            if (string.Equals(recovery.NoticeStatus, "contested-by-lessee", StringComparison.OrdinalIgnoreCase))
            {
                ctx.Finding(id, "TP-REC-01", "warning",
                    $"Early-termination notice for {profile.Aircraft} is contested by {ctx.Lessee.Name}. Legal counsel must confirm possession and deregistration/IDERA remedies before ferry or induction.",
                    profile.LeaseId);
                recoveryPrerequisites.Add("Contested termination notice: Legal confirmation required before aircraft movement");
            }

            if (recovery.OffLeaseStorageDays > 0 && recovery.CalendarTasksDueInStorage)
            {
                ctx.Finding(id, "TP-REC-02", "warning",
                    $"{profile.Aircraft} has {recovery.OffLeaseStorageDays} synthetic off-lease storage days and simulated storage checks due. A qualified reviewer must assess the work package.",
                    profile.LeaseId);
                recoveryPrerequisites.Add($"Off-lease storage ({recovery.OffLeaseStorageDays}d): review sample calendar and preservation records");
            }

            if (recovery.ThirdPartyLiensToClear is { Count: > 0 } liens)
            {
                ctx.Finding(id, "TP-REC-03", "warning",
                    $"Unresolved third-party airport or navigation charges ({string.Join(", ", liens)}) require Legal and Finance clearance before ferry release.",
                    [.. liens]);
                recoveryPrerequisites.Add($"Third-party liens to clear: {string.Join(", ", liens)}");
            }
        }

        if (ctx.Run.ScreeningStatus is not (AgentScreeningStatuses.Clear or AgentScreeningStatuses.PotentialMatch))
        {
            ctx.Step(id, "observation", "Screening is incomplete; partner agents were not contacted.");
            ctx.Recommend(Definition, "transition-hold", "screening-unavailable", $"Hold transition planning for {profile.Aircraft}",
                "Sanctions screening is unavailable. Do not commit MRO or ferry partners until screening completes and any potential match is reviewed.",
                "critical", ["Hold planning until screening completes"], ctx.Run.Findings.Where(f => f.Rule == "SAN-01").Select(f => f.Id).ToList(),
                new Dictionary<string, string> { ["action"] = "hold" });
            ctx.Summarise(Definition, "on-hold", "Planning held: screening unavailable.");
            return Task.CompletedTask;
        }

        if (ctx.Board.SanctionsAlert)
        {
            ctx.Step(id, "observation", "Counterparty has an open sanctions alert; partner agents were not contacted.");
            ctx.Recommend(Definition, "transition-hold", "sanctions", $"Hold transition planning for {profile.Aircraft}",
                "A potential sanctions match is open on the lessee. Committing MRO or ferry partners now could breach screening policy. Resume planning once compliance dispositions the alert.",
                "critical", ["Hold planning until disposition", "Continue planning with compliance approval"],
                ctx.Run.Findings.Where(f => f.Rule == "SAN-01").Select(f => f.Id).ToList(), new Dictionary<string, string> { ["action"] = "hold" });
            ctx.Summarise(Definition, "on-hold", "Planning held: open sanctions alert.");
            return Task.CompletedTask;
        }

        var scope = ctx.Fixture.WorkScopeDays[profile.Category] + (ctx.Board.SerialConflict ? 2 : 0) + (ctx.Board.OpenMaintenance ? 1 : 0);
        var ferryCandidates = new List<(FerryOperator Operator, PartnerMessage Reply)>();
        foreach (var ferryId in ctx.Tools.Partners.FerryPartnerIds)
        {
            var request = Message(conversation, ferryId, "request-quote", $"Ferry {profile.Aircraft} ({profile.Category}) {profile.CurrentLocation} to MRO.");
            var (reply, op) = ctx.Tools.Partners.RequestFerryQuote(request, profile.Category);
            ctx.Run.PartnerMessages.Add(request);
            ctx.Run.PartnerMessages.Add(reply);
            if (op is not null) ferryCandidates.Add((op, reply));
        }
        var incompatibleCurrency = profile.HoldoverCurrency != "USD" || ferryCandidates.Any(f => f.Operator.Currency != "USD");
        var ferry = ferryCandidates.Where(f => f.Operator.Currency == "USD").OrderBy(f => f.Operator.PricePerFlight).Select(f => f.Operator).FirstOrDefault();
        var recordsWait = ctx.Board.MissingRecords.Count > 0 ? ctx.Fixture.RecordsResponseDays : 0;
        var physicalLeadDays = recovery is null ? 0 : Math.Max(recovery.EngineShopVisitDays, recovery.CabinReconfigurationDays);
        var criticalPathDriver = physicalLeadDays > recordsWait
            ? "physical-maintenance-or-cabin"
            : recordsWait > 0
                ? "records-wait"
                : "mro-slot-and-permits";
        var earliest = today.AddDays(Math.Max(recordsWait, ferry?.PermitLeadDays ?? 0));
        ctx.Step(id, "observation", $"Work scope {scope} days; earliest induction {AgentText.Date(earliest)} (records wait {recordsWait} d, permit lead {ferry?.PermitLeadDays ?? 0} d, physical lead {physicalLeadDays} d, critical path: {criticalPathDriver}).");

        if (recovery is not null && (physicalLeadDays > 0 || recordsWait > 0))
        {
            if (criticalPathDriver == "physical-maintenance-or-cabin")
            {
                var detailParts = new List<string>();
                if (recovery.EngineShopVisitDays > 0) detailParts.Add($"{recovery.EngineShopVisitDays}d engine shop visit");
                if (recovery.CabinReconfigurationDays > 0) detailParts.Add($"{recovery.CabinReconfigurationDays}d cabin reconfiguration");
                ctx.Finding(id, "TP-CP-01", "warning",
                    $"Physical lead time ({string.Join(" + ", detailParts)}) exceeds records wait ({recordsWait}d) on {profile.Aircraft}. Faster records processing alone does not bring delivery forward unless physical scope is identified and scheduled earlier.",
                    profile.LeaseId);
            }
            else if (criticalPathDriver == "records-wait")
            {
                ctx.Finding(id, "TP-CP-01", "pass",
                    $"Records response wait ({recordsWait}d) sits on the induction critical path for {profile.Aircraft} (no longer engine shop visit or cabin modification recorded).",
                    profile.LeaseId);
            }
        }

        var options = new List<(SlotOffer Offer, decimal Cost, int LateDays)>();
        foreach (var mroId in ctx.Tools.Partners.MroPartnerIds)
        {
            var request = Message(conversation, mroId, "request-quote",
                $"{scope}-day {profile.Category} return check for {profile.Aircraft}, induction from {AgentText.Date(earliest)}.");
            var (reply, offers) = ctx.Tools.Partners.RequestMroQuote(request, profile.Category, scope, earliest);
            ctx.Run.PartnerMessages.Add(request);
            ctx.Run.PartnerMessages.Add(reply);
            foreach (var offer in offers)
            {
                if (profile.HoldoverCurrency != "USD" || ferry is null || offer.Currency != "USD")
                {
                    if (profile.HoldoverCurrency != "USD" || offer.Currency != "USD") incompatibleCurrency = true;
                    continue;
                }
                var lateDays = Math.Max(0, offer.Start.AddDays(scope).DayNumber - profile.ReturnDate.DayNumber);
                options.Add((offer, scope * offer.DailyRate + ferry.PricePerFlight + lateDays * profile.HoldoverCostPerDay, lateDays));
            }
        }
        if (incompatibleCurrency)
            ctx.Step(id, "observation", "Quotes with missing or incompatible currencies were excluded; no currency conversion was performed.");

        var prerequisites = new List<string>
        {
            $"Source-reported airworthiness: {(ctx.Board.Airworthy ? "airworthy" : "not reported as airworthy")}; certificate validity requires human confirmation",
            $"Ferry permit: {(ferry is null ? "no operator" : $"{ferry.PermitLeadDays}-day lead time fits")}",
            "Sanctions screening: clear",
            "Ferry insurance: confirmed",
        };
        prerequisites.AddRange(recoveryPrerequisites);
        ctx.Step(id, "observation", $"Ferry prerequisites: {string.Join("; ", prerequisites)}.");

        if (options.Count == 0 || ferry is null)
        {
            ctx.Recommend(Definition, "transition-escalation", "no-capacity",
                incompatibleCurrency ? $"Comparable quotes unavailable for {profile.Aircraft}" : $"No partner capacity for {profile.Aircraft}",
                incompatibleCurrency
                    ? "Comparable USD quote inputs are unavailable. Resolve the missing or incompatible currencies before selecting a slot."
                    : "No partner agent offered a slot that fits the work scope. Escalate to commercial for an extension or alternative MRO.",
                "high", ["Negotiate lease extension", "Approach additional MRO"], [], new Dictionary<string, string> { ["action"] = "escalate" });
            ctx.Summarise(Definition, "attention", "No partner capacity found.");
            return Task.CompletedTask;
        }

        var ranked = options.OrderBy(o => o.Cost).ThenBy(o => o.Offer.Start).ToList();
        var best = ranked[0];
        var runnerUp = ranked.Skip(1).FirstOrDefault();
        var choices = ranked.Take(2).Select((option, index) => new TransitionSlotOption(
            $"{option.Offer.PartnerId}:{option.Offer.SlotId}", option.Offer.SlotId, option.Offer.PartnerId, option.Offer.PartnerName,
            option.Offer.Start, option.Cost, "USD", option.Offer.DailyRate, ferry.PricePerFlight, profile.HoldoverCostPerDay,
            scope, option.LateDays, index == 0)).ToList();
        var returnPlan = string.Join("; ", profile.ReturnConditions.Select(c => $"{c.Id} {(ctx.Board.FailedReturnConditions.Contains(c.Id) ? "at risk" : "on track")}"));
        ctx.Attempt(Definition, AgentActionKinds.BookMroSlot, best.Offer.SlotId, "Book MRO slot", string.Empty, [best.Offer.SlotId]);
        ctx.Recommend(Definition, "transition-plan", best.Offer.SlotId,
            $"Induct {profile.Aircraft} at {best.Offer.PartnerName} slot {best.Offer.SlotId}",
            $"{scope}-day check from {AgentText.Date(best.Offer.Start)}, complete {AgentText.Date(best.Offer.Start.AddDays(scope))} against redelivery planning deadline {AgentText.Date(profile.ReturnDate)}. "
            + $"Estimated cost {AgentRunContext.Money(best.Cost)} USD ({ferry.Name} ferry included, {best.LateDays} holdover days)."
            + (runnerUp.Offer is null ? string.Empty : $" Next best: {runnerUp.Offer.SlotId} at {AgentRunContext.Money(runnerUp.Cost)} USD.")
            + $" Return conditions: {returnPlan}.",
            best.LateDays > 0 ? "high" : "medium",
            ["Select an offered option", "Decline all options"],
            prerequisites.Prepend(best.Offer.SlotId).ToList(),
            new Dictionary<string, string>
            {
                ["action"] = "select-slot", ["partnerId"] = best.Offer.PartnerId, ["slotId"] = best.Offer.SlotId,
                ["estimatedCost"] = best.Cost.ToString("0.00", CultureInfo.InvariantCulture), ["ferryOperator"] = ferry.PartnerId,
                ["currency"] = "USD",
                ["criticalPathDriver"] = criticalPathDriver,
                ["recordsWaitDays"] = recordsWait.ToString(CultureInfo.InvariantCulture),
                ["physicalLeadDays"] = physicalLeadDays.ToString(CultureInfo.InvariantCulture),
                ["transitionType"] = recovery?.TransitionType ?? "scheduled-redelivery",
            }, choices);
        ctx.Summarise(Definition, "recommended", $"Recommends {best.Offer.SlotId} at {AgentRunContext.Money(best.Cost)} USD; awaiting human decision.");
        return Task.CompletedTask;

        PartnerMessage Message(string conversationId, string to, string performative, string summary) =>
            new($"{conversationId}-{to}-{performative}", conversationId, id, to, performative, summary, new Dictionary<string, string>());
    }
}
