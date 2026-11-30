import { getJson, postJson } from './api';

/** Stable workload identifiers returned by the specialist workflow API. */
export const SPECIALIST_WORKLOADS = [
  'records-digitisation',
  'utilisation-reserves',
  'transition-planning',
  'credit-sanctions-monitoring',
  'contract-compliance',
] as const;

/** Identifies one specialist workload. */
export type SpecialistWorkload = typeof SPECIALIST_WORKLOADS[number];

/** Describes whether the signed-in user can run a configured specialist. */
export type SpecialistRoleAvailability = {
  workload: SpecialistWorkload;
  status: 'available' | 'unauthorized' | 'unconfigured';
};

/** Provides server-owned availability for all five specialist workloads. */
export type SpecialistAvailability = {
  contractVersion: 1;
  caseId: string;
  roles: SpecialistRoleAvailability[];
};

/** Describes a role's persisted state for one specialist run. */
export type SpecialistRoleRunStatus = {
  workload: SpecialistWorkload;
  status: 'queued' | 'running' | 'completed' | 'failed';
  agentVersion: string;
  inputTokenEstimate: number | null;
  outputTokens: number | null;
  errorCode: string | null;
};

/** References synthetic evidence without including source excerpts. */
export type SpecialistEvidenceReference = {
  evidenceId: string;
  sourceId: string;
  recordId: string;
  recordVersion: number;
};

/** Describes one validated specialist finding and its evidence citations. */
export type SpecialistFinding = {
  statement: string;
  status: 'supported' | 'uncertain' | 'insufficient-evidence';
  evidenceIds: string[];
  uncertainty: string;
};

/** Contains a validated result and its safe evidence references. */
export type SpecialistRunResult = {
  workload: SpecialistWorkload;
  agentVersion: string;
  evidenceDisposition: 'available' | 'partially-filtered' | 'filtered' | 'empty';
  evidence: SpecialistEvidenceReference[];
  output: {
    role: SpecialistWorkload;
    summary: string;
    findings: SpecialistFinding[];
    limitations: string[];
  };
};

/** Contains the server-owned status and validated output for a specialist run. */
export type SpecialistRun = {
  contractVersion: 1;
  caseId: string;
  runId: string;
  status: 'completed' | 'partial' | 'failed';
  roles: SpecialistRoleRunStatus[];
  results: SpecialistRunResult[];
};

const specialistUrl = (caseId: string, suffix = '') =>
  `/api/v1/cases/${encodeURIComponent(caseId)}/specialists${suffix}`;

function isRecord(value: unknown): value is Record<string, unknown> {
  return value !== null && typeof value === 'object' && !Array.isArray(value);
}

function isWorkload(value: unknown): value is SpecialistWorkload {
  return typeof value === 'string'
    && SPECIALIST_WORKLOADS.some((workload) => workload === value);
}

function isNullableCount(value: unknown): value is number | null {
  return value === null || (typeof value === 'number' && Number.isSafeInteger(value) && value >= 0);
}

function isRoleAvailability(value: unknown): value is SpecialistRoleAvailability {
  return isRecord(value)
    && isWorkload(value.workload)
    && (value.status === 'available' || value.status === 'unauthorized' || value.status === 'unconfigured');
}

function isRoleRunStatus(value: unknown): value is SpecialistRoleRunStatus {
  return isRecord(value)
    && isWorkload(value.workload)
    && (value.status === 'queued' || value.status === 'running' || value.status === 'completed' || value.status === 'failed')
    && typeof value.agentVersion === 'string'
    && isNullableCount(value.inputTokenEstimate)
    && isNullableCount(value.outputTokens)
    && (value.errorCode === null || typeof value.errorCode === 'string');
}

function isEvidenceReference(value: unknown): value is SpecialistEvidenceReference {
  return isRecord(value)
    && typeof value.evidenceId === 'string'
    && typeof value.sourceId === 'string'
    && typeof value.recordId === 'string'
    && typeof value.recordVersion === 'number'
    && Number.isSafeInteger(value.recordVersion)
    && value.recordVersion > 0;
}

function isFinding(value: unknown): value is SpecialistFinding {
  return isRecord(value)
    && typeof value.statement === 'string'
    && (value.status === 'supported' || value.status === 'uncertain' || value.status === 'insufficient-evidence')
    && Array.isArray(value.evidenceIds)
    && value.evidenceIds.every((id) => typeof id === 'string')
    && typeof value.uncertainty === 'string';
}

function isRunResult(value: unknown): value is SpecialistRunResult {
  return isRecord(value)
    && isWorkload(value.workload)
    && typeof value.agentVersion === 'string'
    && (value.evidenceDisposition === 'available'
      || value.evidenceDisposition === 'partially-filtered'
      || value.evidenceDisposition === 'filtered'
      || value.evidenceDisposition === 'empty')
    && Array.isArray(value.evidence)
    && value.evidence.every(isEvidenceReference)
    && isRecord(value.output)
    && value.output.role === value.workload
    && typeof value.output.summary === 'string'
    && Array.isArray(value.output.findings)
    && value.output.findings.every(isFinding)
    && Array.isArray(value.output.limitations)
    && value.output.limitations.every((item) => typeof item === 'string');
}

function isSpecialistRun(value: unknown, caseId: string): value is SpecialistRun {
  return isRecord(value)
    && value.contractVersion === 1
    && value.caseId === caseId
    && typeof value.runId === 'string'
    && (value.status === 'completed' || value.status === 'partial' || value.status === 'failed')
    && Array.isArray(value.roles)
    && value.roles.every(isRoleRunStatus)
    && Array.isArray(value.results)
    && value.results.every(isRunResult);
}

/** Loads role availability from the API for the specified case. */
export async function getSpecialistAvailability(caseId: string): Promise<SpecialistAvailability> {
  const response = await getJson<unknown>(specialistUrl(caseId, '/roles'));
  const roles = isRecord(response) ? response.roles : null;
  if (!isRecord(response) || response.contractVersion !== 1 || response.caseId !== caseId
    || !Array.isArray(roles) || roles.length !== SPECIALIST_WORKLOADS.length
    || !roles.every(isRoleAvailability)
    || roles.some((role, index) => role.workload !== SPECIALIST_WORKLOADS[index])) {
    throw new Error('Malformed specialist availability contract');
  }
  return { contractVersion: 1, caseId, roles };
}

/** Starts one bounded workflow for the selected workloads and rejects malformed server results. */
export async function startSpecialistRun(
  caseId: string,
  csrfToken: string,
  roles: SpecialistWorkload[],
): Promise<SpecialistRun> {
  const response = await postJson<unknown>(
    specialistUrl(caseId, '/runs'),
    csrfToken,
    { roles },
  );
  if (!isSpecialistRun(response, caseId)) throw new Error('Malformed specialist run contract');
  return response;
}
