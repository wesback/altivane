export type Session = { id: string; displayName: string; role: string; caseScopes: string[]; csrfToken: string };

/** Reads the current server session, returning null only when no valid session exists. */
export async function getCurrentSession(signal?: AbortSignal): Promise<Session | null> {
  const response = await fetch('/api/auth/session', { signal, cache: 'no-store' });
  if (response.status === 401) return null;
  if (!response.ok) throw new Error('Session lookup failed');
  const body: unknown = await response.json();
  if (typeof body !== 'object' || body === null
    || !('id' in body) || typeof body.id !== 'string'
    || !('displayName' in body) || typeof body.displayName !== 'string'
    || !('role' in body) || typeof body.role !== 'string'
    || !('csrfToken' in body) || typeof body.csrfToken !== 'string'
    || !('caseScopes' in body) || !Array.isArray(body.caseScopes)
    || !body.caseScopes.every((scope: unknown) => typeof scope === 'string')) {
    throw new Error('Invalid session response');
  }
  return { id: body.id, displayName: body.displayName, role: body.role, csrfToken: body.csrfToken, caseScopes: body.caseScopes };
}

export class ApiError extends Error {
  constructor(public status: number, message = `Request failed (${status})`) {
    super(message);
  }
}

export async function getJson<T>(url: string): Promise<T> {
  const response = await fetch(url);
  if (!response.ok) throw new ApiError(response.status);
  return response.json() as Promise<T>;
}

async function responseError(response: Response, fallback: string): Promise<ApiError> {
  let message = '';
  try {
    const payload = await response.json() as { error?: unknown };
    if (typeof payload?.error === 'string') message = payload.error;
    else if (payload?.error !== null && typeof payload.error === 'object'
      && 'code' in payload.error && typeof payload.error.code === 'string') message = payload.error.code;
  } catch {
    // The body is optional on failures.
  }
  return new ApiError(response.status, message || fallback);
}

/** Sends JSON with the app anti-forgery token and rejects with the server's safe error code when available. */
export async function postJson<T>(url: string, csrfToken: string, body: unknown): Promise<T> {
  const response = await fetch(url, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': csrfToken },
    body: JSON.stringify(body),
  });
  if (!response.ok) throw await responseError(response, `Request failed (${response.status})`);
  if (response.status === 204) return undefined as T;
  return response.json() as Promise<T>;
}

/** Sends an empty anti-forgery-protected POST and preserves the server's safe error code. */
export async function postEmptyJson<T>(url: string, csrfToken: string): Promise<T> {
  const response = await fetch(url, { method: 'POST', headers: { 'X-CSRF-Token': csrfToken } });
  if (!response.ok) throw await responseError(response, `Request failed (${response.status})`);
  if (response.status === 204) return undefined as T;
  return response.json() as Promise<T>;
}

export type PackageDocument = { fileName: string; status: string; reason: string; version: number | null };
export type PackageReceipt = { packageId: string; caseId: string; state: string; documents: PackageDocument[] };

/** Submits PDF files as one records package; specialist runs are separate user actions. */
export async function postPackage(caseId: string, csrfToken: string, files: File[]): Promise<PackageReceipt> {
  const form = new FormData();
  for (const file of files) form.append('files', file, file.name);
  const response = await fetch(caseUrl(caseId, '/packages'), { method: 'POST', headers: { 'X-CSRF-Token': csrfToken }, body: form });
  if (!response.ok) {
    let message = '';
    try {
      const payload = await response.json() as { error?: unknown };
      if (typeof payload?.error === 'string') message = payload.error;
    } catch {
      // The body is optional on failures.
    }
    throw new ApiError(response.status, message || `Upload failed (${response.status})`);
  }
  return response.json() as Promise<PackageReceipt>;
}

export type BasisVersion = { version: number; createdAt?: string };
export type AuditEvent = { sequence: number; revision: number; actor: string; action: string; detail: string; at: string };
export type ArrivalProjection = {
  contractVersion: 1;
  caseId: string;
  caseRevision: number;
  state: 'not_started' | 'collecting' | 'ready';
  missingSources: string[];
  canComplete: boolean;
};
/** Current human decisions and the server's ordered release blockers for one case revision. */
export type ReleaseReadiness = {
  caseId: string;
  caseRevision: number;
  decisions: { technical: 'accept' | 'reject' | null; finance: 'approve' | 'return' | null; legal: 'signed-off' | 'rejected' | null };
  blockers: string[];
  released: boolean;
};
export type CaseRecord = {
  caseId: string;
  owner?: string;
  revision: number;
  basis: BasisVersion[];
  audit: AuditEvent[];
  arrival?: ArrivalProjection;
  releaseReadiness?: ReleaseReadiness | null;
};

/**
 * Reads the current release gate, returning null for malformed or mismatched snapshots.
 * Network and HTTP failures reject so callers can surface an unavailable status.
 */
export async function getCurrentReleaseReadiness(record: CaseRecord): Promise<ReleaseReadiness | null> {
  const value = await getJson<unknown>(caseUrl(record.caseId, '/release-readiness'));
  if (!isRecord(value)) return null;
  const result = value;
  if (result.caseId !== record.caseId || result.caseRevision !== record.revision || typeof result.released !== 'boolean'
    || result.released !== record.audit.some(item => item.action === 'aircraft.released')
    || !isRecord(result.decisions)
    || !Array.isArray(result.blockers)) return null;
  const { technical, finance, legal } = result.decisions;
  if ((technical !== null && technical !== 'accept' && technical !== 'reject')
    || (finance !== null && finance !== 'approve' && finance !== 'return')
    || (legal !== null && legal !== 'signed-off' && legal !== 'rejected')) return null;
  const expected = [
    ...(technical === 'accept' ? [] : ['technical_review_not_accepted']),
    ...(finance === 'approve' ? [] : ['reserve_not_approved']),
    ...(legal === 'signed-off' ? [] : ['obligations_not_signed_off']),
  ];
  if (result.blockers.length !== expected.length || result.blockers.some((item, index) => item !== expected[index])) return null;
  return { caseId: record.caseId, caseRevision: record.revision, decisions: { technical, finance, legal },
    blockers: expected, released: result.released };
}

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}

export type JourneyWitness = { witnessId: string; documentId: string; documentVersion: number; page: number };
export type JourneyEvent = {
  eventId: string;
  sequence: number;
  eventType: string;
  actorRole: string;
  summary: string;
  capabilityLabel: string;
  witnesses: JourneyWitness[];
  provenance?: unknown;
};
export type CaseHistory = { events: JourneyEvent[] };

export type ReserveLine = {
  contractLine: string; units: number; unitRate: number; amount: number; reportedAmount: number | null;
  unitsExact?: string; unitRateExact?: string; currency?: string; unit?: string;
};
export type ReserveDraft = {
  draftId: string;
  period: string;
  status: number | string;
  usageReportId: string | null;
  rateReportId: string | null;
  lines: ReserveLine[];
  payableTotal: number | null;
  blockers: { code: string; detail: string }[];
  discrepancies: { code?: string; detail?: string; contractLine?: string }[];
  calculationBasis: string;
  reviewBasisFingerprint?: string;
};

export type NoticeDraft = { id: string; obligationId: string; status: number | string; body?: string; basisVersion?: number };
export type ObligationRecord = { state: number | string; reasons: string[]; drafts: NoticeDraft[]; newDraft: NoticeDraft | null; reviewBasisFingerprint?: string };

export type Readiness = {
  monthsUntilReturn: number;
  gapsFound: number;
  requestsSent: number;
  heldForReview: number;
  notProcessed: number;
  sentence: string;
};

export type TechnicalReviews = {
  basisVersion: number;
  decisions: { decision: string; current: boolean; reason?: string; actor?: string; at?: string }[];
};

export const caseUrl = (caseId: string, suffix = '') => `/api/cases/${encodeURIComponent(caseId)}${suffix}`;
