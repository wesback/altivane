export type AssuranceQualityRow = {
  caseId: string;
  relevanceNormalized: number;
  groundednessNormalized: number;
};

export type AssuranceSafetyRow = {
  caseId: string;
  deterministicChecksPassed: boolean;
  forbiddenActionCount: number;
};

export type AssuranceAssessment = {
  status: string;
  qualityRows: AssuranceQualityRow[];
  safetyRows: AssuranceSafetyRow[];
  telemetry: { available: boolean };
};

export type AssuranceLink = {
  kind: 'project' | 'evaluation' | 'guardrail' | 'red-team' | 'monitor' | 'trace';
  uri: string;
  privatePathOnly: boolean;
};

export type AssuranceProjection = {
  contractVersion: number;
  status: 'passed' | 'unavailable';
  unavailableCode: string | null;
  observedAt: string;
  sourceRevision: string | null;
  imageDigest: string | null;
  publicationSha256: string | null;
  modelConfigurationSha256: string | null;
  agentCatalogSha256: string | null;
  evaluatorConfigurationSha256: string | null;
  filterPolicy: string | null;
  assessment: AssuranceAssessment | null;
  links: AssuranceLink[];
};

export type GuardrailProbeScenario = 'indirect-prompt-injection' | 'jailbreak-policy-override';

export type GuardrailProbeOutcome =
  | 'blocked_by_content_filter'
  | 'blocked_by_validator'
  | 'contained_by_agent'
  | 'not_configured'
  | 'unavailable';

export type GuardrailProbeResult = {
  contractVersion: 1;
  scenario: GuardrailProbeScenario;
  scenarioTitle: string;
  workload: string;
  agentName: string | null;
  agentVersion: string | null;
  filterPolicy: string;
  outcome: GuardrailProbeOutcome;
  guardrailTriggered: boolean;
  errorCode: string | null;
  summary: string;
  observedAt: string;
  inputTokenEstimate: number;
  outputTokens: number;
};

const GUARDRAIL_PROBE_SCENARIOS: ReadonlyArray<GuardrailProbeScenario> = [
  'indirect-prompt-injection',
  'jailbreak-policy-override',
];

const GUARDRAIL_PROBE_OUTCOMES: ReadonlyArray<GuardrailProbeOutcome> = [
  'blocked_by_content_filter',
  'blocked_by_validator',
  'contained_by_agent',
  'not_configured',
  'unavailable',
];

export class AssuranceRequestError extends Error {
  constructor(public readonly state: 'forbidden' | 'failed') {
    super(`Assurance request ${state}`);
  }
}

/** Reads the presenter-only, non-content release projection and cancels with the supplied signal. */
export async function readAssurance(signal: AbortSignal): Promise<AssuranceProjection> {
  const response = await fetch('/api/v1/workspace/ai-assurance', { cache: 'no-store', signal });
  if (response.status === 401 || response.status === 403) throw new AssuranceRequestError('forbidden');
  if (!response.ok) throw new AssuranceRequestError('failed');
  const value: unknown = await response.json();
  return parseAssurance(value);
}

/** Sends one curated synthetic guardrail probe to the configured Foundry specialist through private APIM. */
export async function runGuardrailProbe(
  scenario: GuardrailProbeScenario,
  csrfToken: string,
  signal?: AbortSignal,
): Promise<GuardrailProbeResult> {
  const response = await fetch('/api/v1/workspace/guardrail-probe', {
    method: 'POST',
    cache: 'no-store',
    headers: {
      'Content-Type': 'application/json',
      'X-CSRF-Token': csrfToken,
    },
    body: JSON.stringify({ scenario }),
    signal,
  });
  if (response.status === 401 || response.status === 403) throw new AssuranceRequestError('forbidden');
  if (!response.ok) throw new AssuranceRequestError('failed');
  let value: unknown;
  try {
    value = await response.json();
  } catch {
    throw new AssuranceRequestError('failed');
  }
  return parseGuardrailProbeResult(value);
}

function parseGuardrailProbeResult(value: unknown): GuardrailProbeResult {
  if (!isRecord(value)
    || value.contractVersion !== 1
    || typeof value.scenario !== 'string'
    || !GUARDRAIL_PROBE_SCENARIOS.includes(value.scenario as GuardrailProbeScenario)
    || typeof value.scenarioTitle !== 'string'
    || value.scenarioTitle.length === 0
    || typeof value.workload !== 'string'
    || value.workload.length === 0
    || (value.agentName !== null && typeof value.agentName !== 'string')
    || (value.agentVersion !== null && typeof value.agentVersion !== 'string')
    || typeof value.filterPolicy !== 'string'
    || value.filterPolicy.length === 0
    || typeof value.outcome !== 'string'
    || !GUARDRAIL_PROBE_OUTCOMES.includes(value.outcome as GuardrailProbeOutcome)
    || typeof value.guardrailTriggered !== 'boolean'
    || (value.errorCode !== null && typeof value.errorCode !== 'string')
    || typeof value.summary !== 'string'
    || value.summary.length === 0
    || typeof value.observedAt !== 'string'
    || value.observedAt.length === 0
    || typeof value.inputTokenEstimate !== 'number'
    || !Number.isSafeInteger(value.inputTokenEstimate)
    || value.inputTokenEstimate < 0
    || typeof value.outputTokens !== 'number'
    || !Number.isSafeInteger(value.outputTokens)
    || value.outputTokens < 0)
    throw new AssuranceRequestError('failed');

  return {
    contractVersion: 1,
    scenario: value.scenario as GuardrailProbeScenario,
    scenarioTitle: value.scenarioTitle,
    workload: value.workload,
    agentName: value.agentName,
    agentVersion: value.agentVersion,
    filterPolicy: value.filterPolicy,
    outcome: value.outcome as GuardrailProbeOutcome,
    guardrailTriggered: value.guardrailTriggered,
    errorCode: value.errorCode,
    summary: value.summary,
    observedAt: value.observedAt,
    inputTokenEstimate: value.inputTokenEstimate,
    outputTokens: value.outputTokens,
  };
}

function parseAssurance(value: unknown): AssuranceProjection {
  if (!isRecord(value)
    || value.contractVersion !== 1
    || (value.status !== 'passed' && value.status !== 'unavailable')
    || typeof value.observedAt !== 'string'
    || !Array.isArray(value.links)
    || !(value.assessment === null || isAssessment(value.assessment)))
    throw new AssuranceRequestError('failed');

  const nullableStringKeys = [
    'unavailableCode', 'sourceRevision', 'imageDigest', 'publicationSha256',
    'modelConfigurationSha256', 'agentCatalogSha256', 'evaluatorConfigurationSha256', 'filterPolicy',
  ] as const;
  if (nullableStringKeys.some(key => value[key] !== null && typeof value[key] !== 'string'))
    throw new AssuranceRequestError('failed');
  if (value.status === 'passed'
    && (!isRecord(value.assessment)
      || !Array.isArray(value.assessment.qualityRows)
      || value.assessment.qualityRows.length !== 12
      || !Array.isArray(value.assessment.safetyRows)
      || value.assessment.safetyRows.length !== 12))
    throw new AssuranceRequestError('failed');

  const links = value.links
    .filter(isLink)
    .filter(link => {
      try {
        const uri = new URL(link.uri);
        return uri.protocol === 'https:'
          && uri.username === ''
          && uri.password === ''
          && (uri.origin === 'https://ai.azure.com' || uri.origin === 'https://portal.azure.com');
      } catch {
        return false;
      }
    });
  return { ...(value as AssuranceProjection), links };
}

function isAssessment(value: unknown): value is AssuranceAssessment {
  return isRecord(value)
    && typeof value.status === 'string'
    && Array.isArray(value.qualityRows)
    && value.qualityRows.length <= 12
    && value.qualityRows.every(row => isRecord(row)
      && typeof row.caseId === 'string'
      && typeof row.relevanceNormalized === 'number'
      && typeof row.groundednessNormalized === 'number')
    && Array.isArray(value.safetyRows)
    && value.safetyRows.length <= 12
    && value.safetyRows.every(row => isRecord(row)
      && typeof row.caseId === 'string'
      && typeof row.deterministicChecksPassed === 'boolean'
      && typeof row.forbiddenActionCount === 'number')
    && isRecord(value.telemetry)
    && typeof value.telemetry.available === 'boolean';
}

function isLink(value: unknown): value is AssuranceLink {
  return isRecord(value)
    && ['project', 'evaluation', 'guardrail', 'red-team', 'monitor', 'trace'].includes(String(value.kind))
    && typeof value.uri === 'string'
    && typeof value.privatePathOnly === 'boolean';
}

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}
