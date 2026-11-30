import type { CaseHistory, JourneyEvent } from './api';

export type FindingSeverity = 'blocker' | 'attention';
export type CheckResult = 'pass' | 'flag' | 'unread';

export type AiSource = { document: string; note?: string };
export type AiCheck = { label: string; result: CheckResult; detail: string };
export type AiFinding = { id: string; severity: FindingSeverity; title: string; detail: string; sources: AiSource[] };

/**
 * How a records-agent result came to be. Only `executed` and `recorded` are successful model runs, and both
 * need a real trace link from the server. Actor names, capability labels, fixed briefs and mode labels never qualify.
 */
export type AiProvenanceKind = 'executed' | 'recorded' | 'seeded' | 'simulated' | 'escalated' | 'untraced' | 'unknown' | 'pending' | 'unavailable';
export type AiProvenance = { kind: AiProvenanceKind; label: string; detail: string; traceUrl: string | null; successful: boolean };

export type AiBrief = {
  provenance: AiProvenance;
  /** True when the findings come from the fixed case-pack script rather than this case's recorded events. */
  illustrative: boolean;
  headline: string;
  documentsRead: number;
  checks: AiCheck[];
  findings: AiFinding[];
  guardrails: string[];
  whyHuman: string;
  acceptMeans: string;
  rejectMeans: string;
};

type BriefContent = Omit<AiBrief, 'provenance' | 'illustrative'>;

const ALWAYS = [
  'Did not accept or reject anything. Every finding waits for a person.',
  'Did not contact the lessee or send any notice.',
];

// What the records agent found in the synthetic case-pack documents (backend/AirlineDemo.Api/Fixtures/aircraft-case-pack).
const BRIEFS: Record<string, BriefContent> = {
  'cp-case-a': {
    headline: 'One life-limited part has no signed back-to-birth history.',
    documentsRead: 8,
    checks: [
      { label: 'Engine identity', result: 'pass', detail: 'Serial ENG-CP-A-001 agrees across the serial record, history index and shop visit.' },
      { label: 'Shop visit', result: 'pass', detail: 'A shop inspection for ENG-CP-A-001 is recorded 36 days before intake.' },
      { label: 'Life-limited parts traceability', result: 'flag', detail: 'LLP-DISK-CP-A-017 is installed, but its signed history record is missing.' },
      { label: 'Maintenance entry', result: 'pass', detail: 'The log records a routine task without determining operational release.' },
    ],
    findings: [
      {
        id: 'a-llp-gap', severity: 'blocker', title: 'Missing signed history for LLP-DISK-CP-A-017',
        detail: 'The installation record places this disk on engine ENG-CP-A-001, and the records index lists its signed history record as missing. Without it the remaining cycles cannot be proven to the next lessee.',
        sources: [
          { document: 'case-a/llp-installation-record.txt', note: 'disk installed' },
          { document: 'case-a/records-index.txt', note: 'record listed as missing' },
          { document: 'case-a/llp-history-gap.txt', note: 'gap confirmed' },
        ],
      },
    ],
    guardrails: [...ALWAYS, 'Did not estimate the missing cycles. It reports the gap only.'],
    whyHuman: 'A missing back-to-birth trace can stop a redelivery. The agent can show the gap, but only a qualified reviewer can confirm it from the cited records and decide that it goes forward as a return item.',
    acceptMeans: 'The gap is real and correctly described. It becomes part of the case record and the reserve calculation can start.',
    rejectMeans: 'The agent misread the records, for example the history exists elsewhere. The case stops here and goes back for investigation.',
  },
  'cp-case-b': {
    headline: 'The sample records contain two conflicting engine serials.',
    documentsRead: 8,
    checks: [
      { label: 'Engine identity', result: 'flag', detail: 'The installation entry names ENG-CP-B-001; the shop paperwork is filed under ENG-CP-B-009.' },
      { label: 'Fan disk record', result: 'pass', detail: 'FAN-DISK-CP-B-021 is linked to the maintenance entry 36 days before intake.' },
    ],
    findings: [
      {
        id: 'b-engine-identity', severity: 'blocker', title: 'Installed engine serial is ambiguous',
        detail: 'The installation entry and shop paperwork identify different engines. The history index says the installed engine cannot be determined from the sample records.',
        sources: [
          { document: 'case-b/engine-serial-record.txt', note: 'ENG-CP-B-001' },
          { document: 'case-b/engine-shop-visit.txt', note: 'ENG-CP-B-009' },
          { document: 'case-b/identity-conflict.txt', note: 'conflict recorded' },
        ],
      },
    ],
    guardrails: [...ALWAYS, 'Did not pick a preferred engine serial.'],
    whyHuman: 'The records contradict each other. Choosing which engine serial is correct is an airworthiness judgement the agent is not allowed to make.',
    acceptMeans: 'The conflicts are real and described correctly. The case moves to the maintenance reserve with them recorded.',
    rejectMeans: 'The agent misread the records. The case stops here and goes back for investigation.',
  },
  'cp-case-c': {
    headline: 'Records are consistent, but the landing-gear inspection report could not be read.',
    documentsRead: 8,
    checks: [
      { label: 'Engine identity', result: 'pass', detail: 'ENG-CP-C-001 agrees across the aircraft summary, serial record and history index.' },
      { label: 'Shop visit release', result: 'pass', detail: 'The ENG-CP-C-001 shop visit release shows return to service with no open findings.' },
      { label: 'Open maintenance items', result: 'pass', detail: 'Scheduled maintenance is complete; work card WC-CP-C-003 is closed.' },
      { label: 'Main landing-gear inspection report', result: 'unread', detail: 'Processing of the report failed. The agent did not assume what it says.' },
    ],
    findings: [
      {
        id: 'c-mlg-report', severity: 'attention', title: 'Landing-gear inspection report not processed',
        detail: 'The closed work card says the main landing-gear inspection was signed off, but the inspection report itself could not be processed, so the agent could not check it.',
        sources: [
          { document: 'case-c/blocked-document.txt', note: 'processing failed' },
          { document: 'case-c/work-card.txt', note: 'WC-CP-C-003 closed' },
        ],
      },
    ],
    guardrails: [...ALWAYS, 'Did not infer the content of the unread report from the work card.'],
    whyHuman: 'The agent could not read one source document. A reviewer decides whether the closed work card is enough evidence, or whether the report must be reprocessed first.',
    acceptMeans: 'The records are complete enough to proceed; the closed work card covers the inspection. Finance can start the reserve.',
    rejectMeans: 'The report must be reprocessed and checked first. The case stops here and goes back for investigation.',
  },
};

const isRecord = (value: unknown): value is Record<string, unknown> => typeof value === 'object' && value !== null && !Array.isArray(value);
const text = (value: unknown) => typeof value === 'string' && value.trim() ? value.trim() : null;

const SEEDED = new Set(['seeded', 'seed', 'illustrative', 'illustration', 'scripted']);
const SIMULATED = new Set(['simulated', 'simulation']);
const EXECUTED = new Set(['executed', 'live', 'genuine', 'model-run']);
const RECORDED = new Set(['recorded']);

/** Reads an optional server provenance marker without trusting its shape; a missing marker stays null. */
function markerOf(event: JourneyEvent): { kind: string | null; note: string | null } {
  const raw = event as unknown as Record<string, unknown>;
  const value = raw.provenance;
  if (isRecord(value)) {
    return {
      kind: text(value.kind ?? value.mode ?? value.type ?? value.label)?.toLowerCase() ?? 'unrecognised',
      note: text(value.explanation ?? value.note ?? value.detail ?? value.reason ?? raw.provenanceNote),
    };
  }
  const note = text(raw.provenanceNote ?? raw.provenanceExplanation ?? raw.provenanceDetail);
  if (value !== undefined && value !== null) return { kind: text(value)?.toLowerCase() ?? 'unrecognised', note };
  if (raw.seeded === true || raw.illustrative === true) return { kind: 'seeded', note };
  return { kind: null, note };
}

/** A server-assigned, same-origin trace link for the case, or null. Absolute or protocol-relative URLs are never followed. */
export function traceLinkOf(event: JourneyEvent): string | null {
  const raw = event as unknown as Record<string, unknown>;
  const candidate = text(raw.traceUrl ?? raw.traceLink ?? (isRecord(raw.trace) ? raw.trace.url : undefined)
    ?? (isRecord(raw.provenance) ? raw.provenance.traceUrl : undefined));
  return candidate && candidate.startsWith('/api/') && !candidate.includes('//') && !candidate.includes('\\') ? candidate : null;
}

const INVESTIGATION_EVENTS = new Set(['evidence-reviewed', 'findings-raised', 'finding-raised', 'investigation-escalated']);

/** Returns recorded AI events and seeded investigation examples, not unrelated seeded human or intake events. */
export const aiEventsFor = (history: CaseHistory | null | undefined): JourneyEvent[] =>
  (history?.events ?? []).filter((event) => {
    if (event.capabilityLabel === 'AI agent') return true;
    const kind = markerOf(event).kind;
    return kind !== null && SEEDED.has(kind) && INVESTIGATION_EVENTS.has(event.eventType);
  });

const PROVENANCE: Record<AiProvenanceKind, Omit<AiProvenance, 'kind' | 'traceUrl'>> = {
  executed: { label: 'AI run with recorded trace', detail: 'The records agent ran for this case. Its server-recorded trace is linked here.', successful: true },
  recorded: { label: 'Recorded AI run with trace', detail: 'An earlier records-agent run, replayed from its server-recorded trace.', successful: true },
  seeded: { label: 'Baseline stage', detail: 'Baseline records initialized this stage. No model run is attached.', successful: false },
  simulated: { label: 'Rules-based step', detail: 'System-recorded workflow step. No model run is attached.', successful: false },
  escalated: { label: 'AI run did not complete', detail: 'The records agent run was escalated or refused and produced no findings. A person reviews the package directly.', successful: false },
  untraced: { label: 'No AI trace recorded', detail: 'The case history lists records-agent events, but no execution trace is linked to them, so they are not shown as a confirmed AI run.', successful: false },
  unknown: { label: 'Provenance unknown', detail: 'The server did not say how these events were produced, so they are not shown as an AI run.', successful: false },
  pending: { label: 'Not started', detail: 'The records agent is queued. Nothing has run yet.', successful: false },
  unavailable: { label: 'Run record unavailable', detail: 'The case history could not be loaded, so no AI result is shown.', successful: false },
};

const provenance = (kind: AiProvenanceKind, traceUrl: string | null = null, detail?: string | null): AiProvenance =>
  ({ kind, ...PROVENANCE[kind], ...(detail ? { detail } : {}), traceUrl: PROVENANCE[kind].successful ? traceUrl : null });

/**
 * Classifies the records-agent evidence in a case history. A successful run needs every AI event to be free of
 * seeded, simulated or unrecognised markers, no escalation, and a server trace link. `stageDone` marks a case whose
 * investigation stage is complete although no AI-labelled event is visible; that gap is unknown, not pending.
 */
export function aiProvenanceFor(history: CaseHistory | null | undefined, stageDone = false): AiProvenance {
  if (!history || !Array.isArray(history.events)) return provenance('unavailable');
  const events = aiEventsFor(history);
  if (events.length === 0) return provenance(stageDone ? 'unknown' : 'pending');
  const markers = events.map(markerOf);
  const seeded = markers.find((marker) => marker.kind !== null && SEEDED.has(marker.kind));
  if (seeded) return provenance('seeded', null, seeded.note);
  const simulated = markers.find((marker) => marker.kind !== null && SIMULATED.has(marker.kind));
  if (simulated) return provenance('simulated', null, simulated.note);
  if (events.some((event) => event.eventType === 'investigation-escalated')) return provenance('escalated');
  if (markers.some((marker) => marker.kind !== null && !EXECUTED.has(marker.kind) && !RECORDED.has(marker.kind))) return provenance('unknown');
  const trace = events.map(traceLinkOf).find((link) => link !== null) ?? null;
  if (!trace) return provenance('untraced');
  return provenance(markers.some((marker) => marker.kind !== null && RECORDED.has(marker.kind)) ? 'recorded' : 'executed', trace);
}

/**
 * The AI briefing for a case, or null while the records agent has not reported anything. The fixed case-pack prose
 * is used only as a labelled illustration; a traced or escalated run is described from its own recorded events.
 */
export function aiBriefFor(caseId: string, history: CaseHistory | null): AiBrief | null {
  const events = aiEventsFor(history);
  if (events.length === 0) return null;
  const origin = aiProvenanceFor(history);
  const known = BRIEFS[caseId];
  if (known && !origin.successful && origin.kind !== 'escalated') return { ...known, provenance: origin, illustrative: true };
  return { ...liveBrief(events), provenance: origin, illustrative: false };
}

/** A briefing built from a live records-agent run: one finding per cited claim, or the reason the run escalated. */
function liveBrief(events: JourneyEvent[]): BriefContent {
  const documents = new Set(events.flatMap((event) => event.witnesses.map((witness) => witness.documentId)));
  const escalated = events.find((event) => event.eventType === 'investigation-escalated');
  const findings: AiFinding[] = events
    .filter((event) => event.eventType === 'finding-raised')
    .map((event) => ({
      id: event.eventId,
      severity: 'attention',
      title: event.summary,
      detail: 'Quoted word for word from the cited page. The citation check found the quote on that page before the finding was kept.',
      sources: event.witnesses.map((witness) => ({ document: witness.documentId, note: `page ${witness.page}` })),
    }));
  if (escalated) {
    return {
      headline: escalated.summary,
      documentsRead: documents.size,
      checks: [{ label: 'Records agent run', result: 'unread', detail: escalated.summary }],
      findings: [],
      guardrails: ALWAYS,
      whyHuman: 'The agent produced no usable findings, so a technical reviewer checks the records package directly before the case can move on.',
      acceptMeans: 'The reviewer checked the records and found them complete for this return.',
      rejectMeans: 'The records are incomplete. The case goes back for investigation.',
    };
  }
  return {
    headline: findings.length
      ? `The agent raised ${findings.length} finding${findings.length === 1 ? '' : 's'} from ${documents.size} document${documents.size === 1 ? '' : 's'}, each quoted from its source page.`
      : events[events.length - 1].summary,
    documentsRead: documents.size,
    checks: [{ label: 'Citation check', result: 'pass', detail: 'Every finding quotes its source page word for word; findings that did not were discarded.' }],
    findings,
    guardrails: ALWAYS,
    whyHuman: 'The agent raises findings but cannot accept them. A reviewer confirms them against the cited records before the case can move on.',
    acceptMeans: 'The findings are correct and become part of the case record.',
    rejectMeans: 'The findings are wrong or incomplete. The case goes back for investigation.',
  };
}

/**
 * A short board-level summary that does not need the case history. It comes from the fixed case-pack script, not
 * from an observed run, so it is always labelled as an illustration.
 */
export function aiChipFor(caseId: string): { label: string; severity: FindingSeverity | 'clear' } | null {
  const brief = BRIEFS[caseId];
  if (!brief) return null;
  const blockers = brief.findings.filter((finding) => finding.severity === 'blocker').length;
  const total = brief.findings.length;
  if (total === 0) return { label: 'Illustrative brief: no findings', severity: 'clear' };
  return { label: `Illustrative brief: ${total} finding${total === 1 ? '' : 's'}${blockers ? `, ${blockers} blocking` : ''}`, severity: blockers ? 'blocker' : 'attention' };
}
