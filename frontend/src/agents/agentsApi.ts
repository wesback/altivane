import { getJson, postEmptyJson, postJson } from '../journey/api';
import { SPECIALIST_WORKLOADS, type SpecialistWorkload } from '../journey/specialistApi';

export const VERIFIED_SYNTHETIC_CASE_ID = 'case-001';
export const VERIFIED_SYNTHETIC_JOURNEY_ID = 'presenter-five-specialist-synthetic';
export const VERIFIED_SYNTHETIC_FIXTURE_VERSION = '1.1.3';

export type AgentDefinition = {
  id: string; name: string; owns: string; autonomy: 'L2' | 'L3' | 'L4'; autonomyLabel: string;
  tools: string[]; actionKinds: string[]; approvalRole: string | null; recommendationDeciders: string[]; guardrails: string[];
};

export type FleetCaseLatestRun = {
  runId: string;
  startedAt: string;
  outcome: string;
  trigger: string;
  route?: string;
  approvalStatus?: string;
  pendingApprovals?: number;
  pendingRecommendations?: number;
};

export type ReturnConditionInfo = {
  id: string;
  text: string;
  standardRef?: string | null;
  scopeNote?: string | null;
};

export type RecoveryContext = {
  transitionType: string;
  noticeStatus?: string | null;
  offLeaseStorageDays: number;
  calendarTasksDueInStorage: boolean;
  thirdPartyLiensToClear?: string[] | null;
  cabinReconfigurationDays: number;
  cabinNote?: string | null;
  engineShopVisitDays: number;
};

export type FleetCase = {
  caseId: string; aircraft: string; category: string; lessee: string; returnDate: string;
  returnConditions?: ReturnConditionInfo[];
  recoveryContext?: RecoveryContext | null;
  latestRun: FleetCaseLatestRun | null;
};

/** One fictional fleet aircraft. Summary-only aircraft have no working case, sources or run controls. */
export type FleetAircraft = {
  registration: string; airframeFamily: string; engineFamily: string; lifecycleCategory: string; story: string;
  lessee: string; caseId: string | null; workingCase: boolean; sourceCoverage: string;
};

export type Fleet = {
  supervisor: { id: string; name: string; role: string };
  agents: AgentDefinition[];
  watchlist: { provider: string; version: number; publishedOn: string; hasNext: boolean };
  cases: FleetCase[];
  fleet?: FleetAircraft[];
};

export type AgentStep = { sequence: number; agentId: string; kind: string; summary: string };
export type AgentPolicyCheck = {
  sequence: number; agentId: string; autonomy: 'L2' | 'L3' | 'L4' | string; actionKind: string; actionTitle: string;
  outcome: string; approvalRole: string | null; reason: string;
};
export type AgentHandoff = { sequence: number; from: string; to: string; topic: string; summary: string };
export type AgentFinding = { id: string; agentId: string; severity: string; rule: string; summary: string; evidence: string[] };
export type AgentAction = {
  id: string; caseId: string; agentId: string; kind: string; title: string; body: string; amount: number | null; currency: string | null;
  policyOutcome: string; approvalRole: string | null; evidenceHash: string; evidence: string[]; caveats: string[]; status: string;
  decidedBy: string | null; decisionReason: string | null; outboxId: string | null;
  autonomy?: 'L2' | 'L3' | 'L4' | string | null; policyReason?: string | null;
};
/** A synthetic offer that can be selected without placing a booking or hold. */
export type TransitionSlotOption = {
  id: string; slotId: string; partnerId: string; partnerName: string; start: string; estimatedCost: number; currency: string; recommended: boolean;
};
export type AgentRecommendation = {
  id: string; caseId: string; agentId: string; kind: string; title: string; rationale: string; severity: string; options: string[];
  evidence: string[]; data: Record<string, string>; deciders: string[]; evidenceHash: string; status: string;
  decidedBy: string | null; decisionReason: string | null; outboxId: string | null;
  slotOptions?: TransitionSlotOption[] | null; selectedOptionId?: string | null;
  autonomy?: 'L2' | 'L3' | 'L4' | string | null;
};
export type PartnerMessage = { messageId: string; conversationId: string; from: string; to: string; performative: string; summary: string };
export type AgentSummary = { agentId: string; name: string; autonomy: string; status: string; headline: string };

/** One validated AI claim and the evidence IDs it cites. */
export type AgentAdvisoryClaim = { statement: string; status: string; evidenceIds: string[] };

/**
 * AI advice for one role, kept apart from the rule result. `status` is the role invocation status (for example
 * `validated`, `filtered`, `unavailable`) or `not-requested`; `agreement` is `agrees`, `differs` or `not-compared`.
 */
export type AgentAdvisory = {
  role: string; status: string; claims: AgentAdvisoryClaim[]; evidenceIds: string[]; agreement: string;
  agentVersion: string | null; errorCode: string | null;
};

export type AgentSupervisorCall = {
  sequence: number;
  status: string;
  proposedStep: string | null;
  selectedStep: string | null;
  errorCode: string | null;
};

export type AgentRun = {
  runId: string; caseId: string; aircraft: string; lessee: string; trigger: string; startedAt: string;
  watchlistVersion: number; outcome: string;
  agents: AgentSummary[]; steps: AgentStep[]; policyChecks?: AgentPolicyCheck[]; handoffs: AgentHandoff[]; findings: AgentFinding[];
  actions: AgentAction[]; recommendations: AgentRecommendation[]; partnerMessages: PartnerMessage[];
  /** `transition-hold`, `screening-unavailable-hold`, or `transition-planning`; empty before routing. */
  route: string;
  /** An incomplete screen is unavailable even when a partial potential match was recorded. */
  screeningStatus: 'pending' | 'clear' | 'potential-match' | 'unavailable';
  /** `not-requested`, `not-configured`, `limit-reached`, `completed`, `partial`, `unavailable` or `stale`. */
  aiStatus: string;
  aiRunId: string | null;
  advisories: AgentAdvisory[];
  supervisorCalls?: AgentSupervisorCall[];
  verifiedJourneyId?: string | null;
  verifiedFixtureVersion?: string | null;
  verifiedFixtureRoles?: string[];
  /** `not-required`, `pending`, `completed` or `expired`. */
  approvalStatus: string;
  approvalExpiresAt: string | null;
};

export type SyntheticJourneyAdmission = {
  caseId: string;
  roles: SpecialistWorkload[];
};

export type SyntheticJourneyRunReceipt = {
  caseId: string;
  runId: string;
  status: 'completed' | 'partial' | 'failed';
};

export type SyntheticRecordsResponse = {
  caseId: string;
  status: 'accepted' | 'replayed';
  requestId: string;
  basisVersion: number;
  reassessment: 'Review';
};

export type OutboxItem = {
  id: string; caseId: string; channel: string; kind: string; summary: string; authorisedBy: string; authorityBasis: string; at: string;
};

/** Metadata-only status for one client-correlated request, not the result of a previous run. */
export type AgentRunProgress = {
  requestId: string; caseId: string; status: string; roles: { agentId: string; status: string }[];
};

function isRoleProgress(value: unknown): value is AgentRunProgress['roles'][number] {
  return value !== null && typeof value === 'object' && 'agentId' in value && typeof value.agentId === 'string'
    && 'status' in value && typeof value.status === 'string';
}

const caseUrl = (caseId: string, suffix: string) => `/api/cases/${encodeURIComponent(caseId)}${suffix}`;
const syntheticJourneyUrl = (caseId: string, suffix: string) =>
  `/api/v1/cases/${encodeURIComponent(caseId)}/synthetic-journey${suffix}`;

function isRecord(value: unknown): value is Record<string, unknown> {
  return value !== null && typeof value === 'object' && !Array.isArray(value);
}

function isVerifiedRoleList(value: unknown): value is SpecialistWorkload[] {
  return Array.isArray(value) && value.length === SPECIALIST_WORKLOADS.length
    && value.every((role, index) => role === SPECIALIST_WORKLOADS[index]);
}

export const getFleet = () => getJson<Fleet>('/api/agents');
export const getOutbox = () => getJson<{ items: OutboxItem[] }>('/api/agents/outbox');
export const startRun = (caseId: string, csrf: string, progressId?: string) =>
  postJson<AgentRun>(caseUrl(caseId, `/agent-runs${progressId ? `?progressId=${encodeURIComponent(progressId)}` : ''}`), csrf, {});
export const publishWatchlist = (csrf: string) => postJson<{
  version: number; rescreened: { caseId: string; runId: string; alerts: number; screeningStatus: AgentRun['screeningStatus'] }[];
}>('/api/agents/watchlist/publish-next', csrf, {});

/** Admits only the API-pinned presenter journey and its complete five-role set. */
export async function admitSyntheticJourney(caseId: string, csrfToken: string): Promise<SyntheticJourneyAdmission> {
  const value = await postEmptyJson<unknown>(syntheticJourneyUrl(caseId, '/admissions'), csrfToken);
  if (!isRecord(value) || value.contractVersion !== 1 || value.caseId !== caseId || value.status !== 'admitted'
    || !isRecord(value.fixture) || value.fixture.identity !== VERIFIED_SYNTHETIC_JOURNEY_ID
    || value.fixture.fixtureVersion !== VERIFIED_SYNTHETIC_FIXTURE_VERSION
    || value.humanDecisionRequired !== true || !isVerifiedRoleList(value.roles)) {
    throw new Error('Workflow admission did not match the verified specialist contract.');
  }
  return { caseId, roles: value.roles };
}

/** Starts the exact role set returned by verified synthetic admission. */
export async function startSyntheticJourney(
  caseId: string,
  csrfToken: string,
  roles: SpecialistWorkload[],
): Promise<SyntheticJourneyRunReceipt> {
  if (!isVerifiedRoleList(roles)) throw new Error('The verified specialist workflow requires all five specialist roles.');
  const value = await postJson<unknown>(syntheticJourneyUrl(caseId, '/runs'), csrfToken, { roles });
  if (!isRecord(value) || value.contractVersion !== 1 || value.caseId !== caseId
    || typeof value.runId !== 'string' || value.runId.length === 0
    || (value.status !== 'completed' && value.status !== 'partial' && value.status !== 'failed')
    || !Array.isArray(value.roles)
    || value.roles.length !== SPECIALIST_WORKLOADS.length
    || !value.roles.every((role, index) => isRecord(role)
      && role.workload === SPECIALIST_WORKLOADS[index]
      && typeof role.status === 'string')) {
    throw new Error('Verified specialist run did not match the managed workflow contract.');
  }
  return { caseId, runId: value.runId, status: value.status };
}

/** Accepts or replays only the pinned synthetic records response after a verified run. */
export async function acceptSyntheticRecordsResponse(
  caseId: string,
  csrfToken: string,
): Promise<SyntheticRecordsResponse> {
  const value = await postEmptyJson<unknown>(syntheticJourneyUrl(caseId, '/records-response'), csrfToken);
  if (!isRecord(value) || value.contractVersion !== 1 || value.caseId !== caseId
    || (value.status !== 'accepted' && value.status !== 'replayed')
    || typeof value.requestId !== 'string' || value.requestId.length === 0
    || !isRecord(value.response) || value.response.basisVersion !== 2
    || value.reassessment !== 'Review') {
    throw new Error('Records response did not match the reassessment contract.');
  }
  return {
    caseId,
    status: value.status,
    requestId: value.requestId,
    basisVersion: value.response.basisVersion,
    reassessment: 'Review',
  };
}

/** Reads progress for this exact request, or null when it has not been registered or is no longer available. */
export async function getRunProgress(caseId: string, requestId: string): Promise<AgentRunProgress | null> {
  const response = await fetch(caseUrl(caseId, `/agent-runs/progress/${encodeURIComponent(requestId)}`), { cache: 'no-store' });
  if (response.status === 404) return null;
  if (!response.ok) throw new Error(`Progress request failed (${response.status})`);
  const body: unknown = await response.json();
  if (!body || typeof body !== 'object' || !('requestId' in body) || body.requestId !== requestId
    || !('caseId' in body) || body.caseId !== caseId || !('status' in body) || typeof body.status !== 'string'
    || !('roles' in body) || !Array.isArray(body.roles) || !body.roles.every(isRoleProgress)) {
    throw new Error('Progress response did not match this request.');
  }
  return { requestId: body.requestId, caseId: body.caseId, status: body.status, roles: body.roles };
}

/** Returns the latest run, or null only when the server confirms the case has no run. */
export async function getLatestRun(caseId: string): Promise<AgentRun | null> {
  const response = await fetch(caseUrl(caseId, '/agent-runs/latest'));
  if (response.status === 404) {
    if (response.headers.get('Content-Type')?.includes('application/json')) {
      const body: unknown = await response.json();
      if (body !== null && typeof body === 'object' && 'error' in body && body.error === 'No agent run for this case yet.') return null;
    }
    throw new Error('Agent run unavailable or case outside your access.');
  }
  if (!response.ok) throw new Error(`Request failed (${response.status})`);
  return response.json() as Promise<AgentRun>;
}

/** Decides a pending draft of run `runId`; the API refuses a decision for any other run or a pause that has gone. */
export const decideAction = (caseId: string, actionId: string, runId: string, csrf: string, decision: 'approve' | 'reject', reason: string, evidenceHash: string) =>
  postJson<AgentAction>(caseUrl(caseId, `/agent-actions/${encodeURIComponent(actionId)}/decisions`), csrf, { decision, reason, evidenceHash, runId });

/** Ends an approval pause early; its undecided drafts expire and the case can be re-run. */
export const cancelApproval = (caseId: string, runId: string, csrf: string, reason: string) =>
  postJson<unknown>(caseUrl(caseId, `/agent-runs/${encodeURIComponent(runId)}/approval/cancel`), csrf, { reason });

/** Records a recommendation decision; transition acceptance requires a server-offered option ID. */
export const decideRecommendation = (caseId: string, id: string, csrf: string, decision: 'accept' | 'decline', reason: string, evidenceHash: string, optionId?: string, runId?: string) =>
  postJson<AgentRecommendation>(caseUrl(caseId, `/agent-recommendations/${encodeURIComponent(id)}/decisions`), csrf, { decision, reason, evidenceHash, optionId, runId });
