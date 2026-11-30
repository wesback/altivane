import type { AuditEvent, CaseHistory, CaseRecord } from './api';
import currencyCodes from './currency-codes.json';
import { DEFAULT_TIME_ZONE, formatRelativeCalendarDate, formatRelativeOrAudit } from './formatDate';
import generatedAircraftProfiles from './aircraft-profiles.generated.json';

export type Actor = 'ai' | 'human' | 'rules';
export type AircraftCategory = 'narrow-body' | 'regional' | 'wide-body';

export type AircraftProfile = {
  caseId: string;
  model: string;
  manufacturer: string;
  category: AircraftCategory;
  registration: string;
  msn: string;
  engines: string;
  outgoingLessee: string;
  nextLessee: string;
  returnDate: string;
  seats: number;
};

type FleetTemplate = Omit<AircraftProfile, 'returnDate'> & { returnOffsetDays: number };
const FLEET_TEMPLATES = generatedAircraftProfiles as Record<string, FleetTemplate>;

export function aircraftFor(caseId: string, now: Date = new Date()): AircraftProfile {
  const template = FLEET_TEMPLATES[caseId];
  if (template) {
    const { returnOffsetDays, ...rest } = template;
    return { ...rest, returnDate: formatRelativeCalendarDate(returnOffsetDays, now) };
  }
  return {
    caseId, manufacturer: 'Aircraft', model: caseId, category: 'narrow-body', registration: caseId.toUpperCase(),
    msn: 'Unrecorded', engines: '2 engines', outgoingLessee: 'Outgoing lessee', nextLessee: 'Pending assignment',
    returnDate: 'Not scheduled', seats: 0,
  };
}

export type StepId = 'arrival' | 'intake' | 'technical' | 'finance' | 'legal' | 'release';

export type StepDefinition = {
  id: StepId;
  title: string;
  short: string;
  actor: Actor;
  actorLabel: string;
  owner: string;
  ownerRole?: string;
  description: string;
};

export const STEPS: StepDefinition[] = [
  { id: 'arrival', title: 'Arrival in the return pool', short: 'Arrival', actor: 'rules', actorLabel: 'Automated', owner: 'Asset system',
    description: 'The aircraft comes off lease and joins the transition pool with its contract, return conditions and target redelivery date.' },
  { id: 'intake', title: 'Records package intake', short: 'Records intake', actor: 'rules', actorLabel: 'Automated', owner: 'Intake service',
    description: 'The outgoing lessee uploads the records package. Every document is parsed, versioned and pinned to an evidence basis.' },
  { id: 'technical', title: 'Technical review', short: 'Technical review', actor: 'human', actorLabel: 'Human decision', owner: 'Technical reviewer', ownerRole: 'technical-reviewer',
    description: 'A technical reviewer checks the return records and accepts or rejects them. Specialist output, if available, is advisory only. Nothing moves on without this human decision.' },
  { id: 'finance', title: 'Maintenance reserve', short: 'Finance reserve', actor: 'human', actorLabel: 'Rules + human approval', owner: 'Finance reviewer', ownerRole: 'finance-reviewer',
    description: 'The reserve is calculated by contract rules from utilisation and rate reports. A finance reviewer approves it or returns it.' },
  { id: 'legal', title: 'Return obligations sign-off', short: 'Legal sign-off', actor: 'human', actorLabel: 'Rules + human sign-off', owner: 'Legal reviewer', ownerRole: 'legal-reviewer',
    description: 'Contract obligations are evaluated against the evidence. A legal reviewer signs off; no notice is ever sent automatically.' },
  { id: 'release', title: 'Release to the next lessee', short: 'Release', actor: 'human', actorLabel: 'Human decision', owner: 'Transition lead', ownerRole: 'presenter',
    description: 'After all required gate decisions are signed off, the transition lead records the aircraft release decision in the audit trail.' },
];

export type StepState = 'done' | 'current' | 'upcoming' | 'returned';

/** Current workflow progress plus an optional presentation-only scripted stage. */
export type CaseProgress = {
  caseId: string;
  revision: number;
  stepIndex: number;
  /** Scripted stage for seeded examples; never authoritative for workflow state. */
  demoStageIndex: number | null;
  states: Record<StepId, StepState>;
  technical: string | null;
  finance: string | null;
  legal: string | null;
  lastActivity: string | null;
  blocked: boolean;
  released: boolean;
  decisionStatusKnown: boolean;
  releaseBlockers: string[] | null;
  arrivalReady: boolean;
  missingSources: string[];
};

function decisionOf(audit: AuditEvent[], action: string): string | null {
  const event = [...audit].reverse().find((item) => item.action === action);
  if (!event) return null;
  try {
    const parsed = JSON.parse(event.detail) as Record<string, unknown>;
    const value = parsed.decision ?? parsed.Decision;
    return typeof value === 'string' ? value : null;
  } catch {
    return null;
  }
}

const AI_ACTORS = new Set(['records-agent', 'assessment-service']);

export function actorKind(actor: string, action = ''): Actor {
  if (action === 'create-work-item' || actor === 'system' || actor === 'intake' || actor === 'demo-seeder') return 'rules';
  if (action === 'journey' && actor === 'presenter') return 'rules';
  if (AI_ACTORS.has(actor)) return 'ai';
  return 'human';
}

/**
 * Derives current workflow progress and, when safely available, a separate scripted demo-board stage.
 *
 * @remarks
 * `demoStageIndex` is presentation-only; the current gate and actions remain based on server readiness.
 */
export function deriveProgress(record: CaseRecord, history?: CaseHistory | null): CaseProgress {
  const audit = record.audit ?? [];
  const hasBasis = (record.basis ?? []).length > 0;
  const arrivalReady = !record.arrival || record.arrival.state === 'ready';
  const intakeRecorded = record.arrival
    ? history?.events?.some((event) => event.eventType === 'package-received') ?? false
    : hasBasis;
  const intakeComplete = arrivalReady && intakeRecorded;
  const gate = record.releaseReadiness?.caseId === record.caseId && record.releaseReadiness.caseRevision === record.revision
    ? record.releaseReadiness : null;
  const technical = gate?.decisions.technical ?? null;
  const finance = gate?.decisions.finance ?? null;
  const legal = gate?.decisions.legal ?? null;
  const seededAudit = audit.filter((item) => item.actor === 'demo-seeder');
  const seededTechnicalAccepted = decisionOf(seededAudit, 'technical-review.decided') === 'accept';
  const seededFinanceApproved = decisionOf(seededAudit, 'reserve.decided') === 'approve';
  const demoStageIndex = gate && technical === null && finance === null && legal === null
    ? seededFinanceApproved && seededTechnicalAccepted
      ? STEPS.findIndex((step) => step.id === 'legal')
      : seededTechnicalAccepted ? STEPS.findIndex((step) => step.id === 'finance') : null
    : null;
  const released = audit.some((item) => item.action === 'aircraft.released');

  const done: Record<StepId, boolean> = {
    arrival: arrivalReady,
    intake: intakeComplete,
    technical: technical === 'accept',
    finance: technical === 'accept' && finance === 'approve',
    legal: technical === 'accept' && finance === 'approve' && legal === 'signed-off',
    release: released,
  };
  let stepIndex = STEPS.findIndex((step) => !done[step.id]);
  if (released || stepIndex < 0) stepIndex = STEPS.length - 1;
  const states = Object.fromEntries(STEPS.map((step, index) => [step.id,
    done[step.id] ? 'done' : index === stepIndex ? 'current' : 'upcoming'])) as Record<StepId, StepState>;
  if (technical === 'reject') states.technical = 'returned';
  if (finance === 'return') states.finance = 'returned';
  if (legal === 'rejected') states.legal = 'returned';
  const blocked = technical === 'reject' || finance === 'return' || legal === 'rejected';
  const last = audit.length ? audit[audit.length - 1].at : null;
  return { caseId: record.caseId, revision: record.revision, stepIndex, demoStageIndex, states, technical, finance, legal, lastActivity: last, blocked, released,
    decisionStatusKnown: gate !== null, releaseBlockers: gate?.blockers ?? null,
    arrivalReady, missingSources: record.arrival?.missingSources ?? [] };
}

export function waitingOn(progress: CaseProgress): { actor: Actor; label: string } {
  const step = STEPS[progress.stepIndex];
  if (progress.states[step.id] === 'returned') return { actor: 'human', label: `Returned at ${step.short.toLowerCase()}` };
  if (step.id === 'arrival') return { actor: 'rules', label: 'Arrived' };
  if (step.id === 'intake') return { actor: 'rules', label: 'Waiting for the records package' };
  if (progress.released) return { actor: 'human', label: 'Release recorded' };
  if (!progress.decisionStatusKnown) return { actor: 'rules', label: 'Decision status unavailable; refresh the case' };
  if (step.id === 'release') return { actor: 'human', label: 'Ready for release' };
  return { actor: step.actor, label: `Waiting for ${step.owner.toLowerCase()}` };
}

export type Persona = { id: string; label: string; role: string; description: string };

export const PERSONAS: Persona[] = [
  { id: 'presenter', label: 'Transition lead', role: 'presenter', description: 'Coordinates aircraft returns and records release sign-offs.' },
  { id: 'reviewer', label: 'Technical reviewer', role: 'technical-reviewer', description: 'Accepts or rejects the technical review.' },
  { id: 'fin-1', label: 'Finance reviewer', role: 'finance-reviewer', description: 'Approves reserves and invoice drafts.' },
  { id: 'legal-1', label: 'Legal reviewer', role: 'legal-reviewer', description: 'Signs off return obligations.' },
  { id: 'exec-1', label: 'Executive observer', role: 'executive', description: 'Follows the portfolio, read only.' },
];

export const personaForRole = (role: string) => PERSONAS.find((persona) => persona.role === role);

export function humanizeAction(event: AuditEvent): string {
  if (event.actor === 'demo-seeder' && event.action === 'technical-review.decided') return 'Baseline record: technical review decision';
  if (event.actor === 'demo-seeder' && event.action === 'reserve.decided') return 'Baseline record: reserve decision';
  switch (event.action) {
    case 'technical-review.decided': return `Technical review ${decisionOf([event], event.action) === 'accept' ? 'accepted the findings' : 'rejected the findings'}`;
    case 'reserve.decided': return `Reserve ${decisionOf([event], event.action) === 'approve' ? 'approved' : 'returned'} by finance`;
    case 'obligation.legal-decided': return `Obligations ${decisionOf([event], event.action) === 'signed-off' ? 'signed off' : 'rejected'} by legal`;
    case 'create-work-item': return 'Review task created for the technical reviewer';
    case 'change-work-item-state': return 'Review task closed';
    case 'aircraft.released': return 'Release recorded';
    case 'journey': return event.detail;
    default: return event.action.replace(/[.-]/g, ' ');
  }
}

export function actorName(actor: string): string {
  const map: Record<string, string> = {
    'records-agent': 'Records agent',
    'assessment-service': 'Routing rules',
    'demo-seeder': 'Asset system',
    presenter: 'Transition lead',
    reviewer: 'Technical reviewer',
    'technical-reviewer': 'Technical reviewer',
    'fin-1': 'Finance reviewer',
    'finance-reviewer': 'Finance reviewer',
    'legal-1': 'Legal reviewer',
    'legal-reviewer': 'Legal reviewer',
    'exec-1': 'Executive observer',
  };
  return map[actor] ?? actor;
}

export type SourceReadReference = { sourceId: string; recordId: string; recordVersion: number };
export type SourceReadActivity = {
  sourceId: string;
  role: string;
  outcome: string;
  errorCode: string | null;
  recordRefs: SourceReadReference[];
};
export type ActivityItem = {
  key: string;
  actor: Actor;
  who: string;
  what: string;
  reason: string | null;
  at: string;
  sourceRead?: SourceReadActivity;
  /** The audit names an AI actor; that attribution alone does not prove a model run. */
  aiAttributed?: true;
};

const ROLE_NARRATION = new Set(['technical-reviewer', 'finance-reviewer', 'legal-reviewer']);

function sourceReadOf(event: AuditEvent): SourceReadActivity | null {
  if (event.action !== 'arrival.source_read') return null;
  try {
    const detail = JSON.parse(event.detail) as Record<string, unknown>;
    if (typeof detail.sourceId !== 'string' || typeof detail.role !== 'string' || typeof detail.outcome !== 'string') return null;
    const refs = Array.isArray(detail.recordRefs) ? detail.recordRefs.filter((item): item is SourceReadReference => {
      if (typeof item !== 'object' || item === null) return false;
      const ref = item as Record<string, unknown>;
      return typeof ref.sourceId === 'string' && typeof ref.recordId === 'string'
        && Number.isSafeInteger(ref.recordVersion) && (ref.recordVersion as number) > 0;
    }) : [];
    return {
      sourceId: detail.sourceId,
      role: detail.role,
      outcome: detail.outcome,
      errorCode: typeof detail.errorCode === 'string' ? detail.errorCode : null,
      recordRefs: refs,
    };
  } catch {
    return null;
  }
}

/** Audit trail as a readable timeline, newest first. Narration events that repeat a recorded decision are dropped. */
export function activityFrom(audit: AuditEvent[]): ActivityItem[] {
  return audit
    .filter((event) => event.actor !== 'records-agent'
      && !(event.action === 'journey' && ROLE_NARRATION.has(event.actor)))
    .map((event) => {
      let reason: string | null = null;
      if (event.detail.startsWith('{')) {
        try {
          const parsed = JSON.parse(event.detail) as Record<string, unknown>;
          const value = parsed.reason ?? parsed.Reason ?? parsed.note;
          reason = typeof value === 'string' ? value : null;
        } catch { reason = null; }
      }
      const sourceRead = sourceReadOf(event);
      const actor = actorKind(event.actor, event.action);
      return {
        key: `${event.sequence}`,
        actor,
        who: sourceRead ? actorName(sourceRead.role)
          : event.action === 'journey' && event.actor === 'presenter' ? 'Intake service'
          : event.action === 'aircraft.released' ? 'Transition lead' : actorName(event.actor),
        what: sourceRead ? `${sourceRead.sourceId} source read: ${sourceRead.outcome}` : humanizeAction(event),
        reason,
        at: event.at,
        ...(sourceRead ? { sourceRead } : {}),
        ...(actor === 'ai' ? { aiAttributed: true as const } : {}),
      };
    })
    .reverse();
}

/** Formats an ISO calendar date without converting it through the viewer's time zone. */
export function formatDate(value: string): string {
  const match = /^(\d{4})-(\d{2})-(\d{2})$/.exec(value);
  if (!match) return 'Date unavailable';
  const date = new Date(`${value}T00:00:00Z`);
  if (Number.isNaN(date.getTime()) || date.toISOString().slice(0, 10) !== value) return 'Date unavailable';
  return new Intl.DateTimeFormat('en-GB', { day: 'numeric', month: 'short', year: 'numeric', timeZone: 'UTC' }).format(date);
}

/** Formats an ISO instant in 24-hour time with its time zone (Europe/Brussels default), using relative labels for recent events. */
export function formatWhen(iso: string | null, timeZone: string = DEFAULT_TIME_ZONE, now?: Date): string {
  if (!iso) return 'No activity yet';
  if (!/^\d{4}-\d{2}-\d{2}T.*(?:Z|[+-]\d{2}:\d{2})$/i.test(iso)
    || formatDate(iso.slice(0, 10)) === 'Date unavailable') return 'Date and time unavailable';
  const date = new Date(iso);
  if (Number.isNaN(date.getTime())) return 'Date and time unavailable';
  if (now) return formatRelativeOrAudit(iso, now, timeZone);
  return formatRelativeOrAudit(iso, new Date(), timeZone);
}

const currencies = new Set(currencyCodes);

/** Returns a supported source currency code without guessing a missing or invalid currency. */
export function validCurrency(value: string | null | undefined): string | null {
  return value && currencies.has(value) ? value : null;
}

/** Formats an amount while explicitly identifying a missing or invalid source currency. */
export function formatAmount(amount: number, currency: string | null | undefined): string {
  if (!Number.isFinite(amount)) return 'Amount unavailable';
  const formatted = new Intl.NumberFormat('en-GB', { minimumFractionDigits: 2, maximumFractionDigits: 2 }).format(amount);
  return `${formatted} ${validCurrency(currency) ?? '(currency unavailable)'}`;
}
