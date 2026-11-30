import { useEffect, useRef, useState, type FormEvent } from 'react';
import { ApiError, type Session } from './api';
import { getLatestRun, type AgentAdvisory, type AgentRun } from '../agents/agentsApi';
import { formatWhen } from './model';
import {
  getSpecialistAvailability,
  SPECIALIST_WORKLOADS,
  startSpecialistRun,
  type SpecialistAvailability,
  type SpecialistEvidenceReference,
  type SpecialistRoleAvailability,
  type SpecialistRoleRunStatus,
  type SpecialistRun,
  type SpecialistRunResult,
  type SpecialistWorkload,
} from './specialistApi';

type Props = {
  caseId: string;
  session: Session;
  /** Optional fleet run lifted by CaseJourney to avoid duplicate requests. */
  fleetRun?: AgentRun | null;
  onRunCompleted?: () => void | Promise<void>;
  /** Opens the Agents screen, where runs are started for the whole fleet and drafts are decided. */
  onOpenAgents?: () => void;
};

type RequestState = 'idle' | 'waiting' | 'unauthorized' | 'unconfigured' | 'unavailable' | 'failed';

const ROLE_LABELS: Record<SpecialistWorkload, string> = {
  'records-digitisation': 'Records Digitisation',
  'utilisation-reserves': 'Utilisation & Reserves',
  'transition-planning': 'Transition Planning',
  'credit-sanctions-monitoring': 'Credit & Sanctions Monitoring',
  'contract-compliance': 'Contract Compliance',
};

function availabilityLabel(role: SpecialistRoleAvailability): string {
  switch (role.status) {
    case 'available': return 'Available to run';
    case 'unauthorized': return 'Unavailable for this signed-in role';
    case 'unconfigured': return 'Not configured';
  }
}

function requestFailure(error: unknown): { state: RequestState; message: string } {
  if (!(error instanceof ApiError)) {
    return {
      state: error instanceof TypeError ? 'unavailable' : 'failed',
      message: error instanceof TypeError
        ? 'The specialist service could not be reached. No result was recorded.'
        : 'The specialist response could not be validated. No result is shown as successful.',
    };
  }

  if (error.status === 401) {
    return { state: 'unauthorized', message: 'Your session is no longer authorized. Sign in again before requesting specialist analysis.' };
  }
  if (error.status === 403) {
    return { state: 'unauthorized', message: 'Your signed-in role cannot access the selected specialist evidence.' };
  }
  if (error.message === 'workflow_active') {
    return { state: 'failed', message: 'A specialist workflow is already active for your account. Wait for it to finish before starting another.' };
  }
  if (error.message === 'approval_pending') {
    return { state: 'failed', message: 'An agent draft for this case is waiting for a human approval decision. Approve, reject or cancel it in Agent checks before requesting specialist analysis.' };
  }
  if (error.message === 'managed_agent_unconfigured') {
    return { state: 'unconfigured', message: 'A selected specialist is not configured. No run result was recorded.' };
  }
  if (error.status === 502 || error.status === 503 || error.status === 504) {
    return { state: 'unavailable', message: 'The specialist service is unavailable. No run result is shown as successful.' };
  }
  if (error.status === 409) {
    return { state: 'failed', message: 'The case or workflow changed before completion. Reload the case before trying again.' };
  }
  if (error.status === 429) {
    return { state: 'failed', message: 'The specialist run limit was reached. Wait before starting another run.' };
  }
  return { state: 'failed', message: 'The specialist run failed. No successful result is shown.' };
}

function roleStatusLabel(status: SpecialistRoleRunStatus | undefined): string {
  if (!status) return 'Not selected in this run';
  if (status.status === 'failed' && status.errorCode === 'managed_content_filtered') return 'Filtered by content safety';
  switch (status.status) {
    case 'queued': return 'Waiting';
    case 'running': return 'Running';
    case 'completed': return 'Completed';
    case 'failed': return 'Failed';
  }
}

function evidenceDispositionLabel(result: SpecialistRunResult): string {
  const count = result.evidence.length;
  switch (result.evidenceDisposition) {
    case 'available': return `${count} evidence reference${count === 1 ? '' : 's'} available`;
    case 'partially-filtered': return `${count} evidence reference${count === 1 ? '' : 's'} available; some source records were filtered`;
    case 'filtered': return 'Source records were filtered from this role view';
    case 'empty': return 'No source records were available for this role';
  }
}

function evidenceLabel(reference: SpecialistEvidenceReference): string {
  return `${reference.sourceId}: ${reference.recordId}, version ${reference.recordVersion}`;
}

function findEvidence(result: SpecialistRunResult, evidenceId: string): SpecialistEvidenceReference | undefined {
  return result.evidence.find((reference) => reference.evidenceId === evidenceId);
}

function roleFailureLabel(errorCode: string | null): string {
  return errorCode ? `Safe failure code: ${errorCode}` : 'No safe failure code was provided.';
}

const ADVICE_STATUS: Record<string, string> = {
  validated: 'Validated',
  'not-requested': 'Not requested',
  'not-configured': 'Not configured',
  'limit-reached': 'Limit reached; not run',
  unavailable: 'Unavailable; no result',
  filtered: 'Filtered by content safety',
  rejected: 'Rejected by validation',
  stale: 'Discarded; evidence changed',
};

const AI_RUN_STATUS: Record<string, string> = {
  completed: 'AI used for every requested role',
  partial: 'AI unavailable for some roles',
  unavailable: 'AI unavailable',
  'not-configured': 'AI not configured',
  'not-requested': 'AI not requested',
  'limit-reached': 'AI limit reached',
  stale: 'AI advice discarded; evidence changed',
};

const DECISION_VERB: Record<string, string> = {
  approved: 'approved', rejected: 'rejected', accepted: 'accepted', declined: 'declined',
};

/** Human decisions on the fleet run's drafts and recommendations for one role, or `null` when none is linked. */
function humanDecision(fleetRun: AgentRun | null, workload: string): string | null {
  if (!fleetRun) return null;
  const items = [...fleetRun.actions, ...fleetRun.recommendations].filter((item) => item.agentId === workload);
  const decided = items.filter((item) => item.decidedBy || item.status === 'expired');
  if (decided.length > 0) {
    return decided.map((item) => item.decidedBy
      ? `${item.title} ${DECISION_VERB[item.status] ?? item.status} by ${item.decidedBy}`
      : `${item.title} expired undecided`).join('; ');
  }
  const pending = fleetRun.actions.filter((item) => item.agentId === workload && item.status === 'pending-approval');
  return pending.length > 0 ? `${pending.map((item) => item.title).join('; ')} awaiting ${pending[0].approvalRole ?? 'a reviewer'}` : null;
}

function adviceLine(advisory: AgentAdvisory): string {
  const label = ADVICE_STATUS[advisory.status] ?? `Not successful (${advisory.status})`;
  return advisory.status === 'validated' ? `${label}: ${advisory.claims.length} claim${advisory.claims.length === 1 ? '' : 's'}` : label;
}

/** Shows API-owned specialist availability, run states, validated findings, and safe evidence references. */
export default function SpecialistActivity({ caseId, session, fleetRun: providedFleetRun, onRunCompleted, onOpenAgents }: Props) {
  const [availability, setAvailability] = useState<SpecialistAvailability | null>(null);
  const [availabilityState, setAvailabilityState] = useState<'loading' | 'ready' | 'unavailable'>('loading');
  const [selected, setSelected] = useState<Set<SpecialistWorkload>>(() => new Set());
  const [runState, setRunState] = useState<RequestState>('idle');
  const [run, setRun] = useState<SpecialistRun | null>(null);
  const [message, setMessage] = useState('');
  const [announcement, setAnnouncement] = useState('');
  const [loadedFleetRun, setLoadedFleetRun] = useState<AgentRun | null>(null);
  const submitting = useRef(false);
  const fleetRun = providedFleetRun !== undefined ? providedFleetRun : loadedFleetRun;

  async function loadFleetRun(isCurrent: () => boolean) {
    if (providedFleetRun !== undefined) return;
    try {
      const latest = await getLatestRun(caseId);
      if (isCurrent()) setLoadedFleetRun(latest);
    } catch {
      if (isCurrent()) setLoadedFleetRun(null);
    }
  }

  async function loadAvailability(isCurrent: () => boolean) {
    setAvailabilityState('loading');
    try {
      const currentAvailability = await getSpecialistAvailability(caseId);
      if (!isCurrent()) return;
      setAvailability(currentAvailability);
      setSelected(new Set(currentAvailability.roles
        .filter((role) => role.status === 'available')
        .map((role) => role.workload)));
      setAvailabilityState('ready');
      setAnnouncement('Specialist availability loaded.');
    } catch {
      if (!isCurrent()) return;
      setAvailability(null);
      setAvailabilityState('unavailable');
      setAnnouncement('Specialist availability is unavailable.');
    }
  }

  useEffect(() => {
    let active = true;
    void loadAvailability(() => active);
    void loadFleetRun(() => active);
    return () => { active = false; };
  }, [caseId, session.id]);

  async function handleSubmit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (submitting.current || selected.size === 0) return;

    submitting.current = true;
    setRun(null);
    setRunState('waiting');
    setMessage('');
    setAnnouncement('Specialist run submitted. Waiting for the API to finish the selected roles.');
    try {
      const result = await startSpecialistRun(caseId, session.csrfToken, SPECIALIST_WORKLOADS
        .filter((workload) => selected.has(workload)));
      setRun(result);
      setRunState(result.status === 'failed' ? 'failed' : 'idle');
      setAnnouncement(result.status === 'completed'
        ? 'Specialist run completed. Validated role outcomes are displayed.'
        : result.status === 'partial'
          ? 'Specialist run completed with one or more failed roles.'
          : 'Specialist run failed. No result is shown as successful.');
      if (result.status === 'failed') setMessage('The specialist run failed. Review the recorded role states below.');
      void loadFleetRun(() => true);
      void onRunCompleted?.();
    } catch (error) {
      const failure = requestFailure(error);
      setRunState(failure.state);
      setMessage(failure.message);
      setAnnouncement(failure.message);
    } finally {
      submitting.current = false;
    }
  }

  function toggleSelection(workload: SpecialistWorkload) {
    setSelected((current) => {
      const next = new Set(current);
      if (next.has(workload)) next.delete(workload);
      else next.add(workload);
      return next;
    });
  }

  const roleStatuses = new Map(run?.roles.map((role) => [role.workload, role]) ?? []);
  const results = new Map(run?.results.map((result) => [result.workload, result]) ?? []);
  const availableCount = availability?.roles.filter((role) => role.status === 'available').length ?? 0;
  const busy = availabilityState !== 'ready' || runState === 'waiting';

  return (
    <section className="av-activity av-specialist" aria-labelledby="specialist-activity-heading">
      <h2 id="specialist-activity-heading">Specialist activity</h2>
      <p className="av-muted">
        Specialist findings are advisory. Agent drafts are decided separately on the Agents screen.
      </p>
      <p className="av-specialist-live" role="status" aria-live="polite" aria-atomic="true">{announcement}</p>

      {availabilityState === 'loading' && <p className="av-specialist-note">Loading specialist availability…</p>}
      {availabilityState === 'unavailable' && (
        <div className="av-specialist-note">
          <p>Specialist availability could not be loaded.</p>
          <button type="button" className="av-button av-button-secondary av-button-small"
            onClick={() => { void loadAvailability(() => true); }}>
            Retry availability
          </button>
        </div>
      )}

      {availability && availableCount === 0 && (
        <p className="av-specialist-note">No specialists are available to run for this persona.
          {availability.roles.some((role) => role.status === 'unconfigured') && ' Some specialists are not configured.'}
        </p>
      )}
      {availability && availableCount > 0 && (
        <form className="av-specialist-form" onSubmit={(event) => { void handleSubmit(event); }}>
          {availableCount < availability.roles.length && <p className="av-specialist-note">Other specialists require a different persona or configuration.</p>}
          <fieldset disabled={busy || availableCount === 0} aria-describedby="specialist-role-help">
            <legend>Choose specialist roles</legend>
            <p id="specialist-role-help" className="av-specialist-help">
              Only roles authorized and configured by the API can be selected.
            </p>
            <ul className="av-specialist-roles">
              {availability.roles.filter((role) => role.status === 'available').map((role) => {
                const status = roleStatuses.get(role.workload);
                const runLabel = run ? roleStatusLabel(status) : availabilityLabel(role);
                return (
                  <li key={role.workload}>
                    <label className="av-specialist-role">
                      <input type="checkbox" checked={selected.has(role.workload)}
                        disabled={role.status !== 'available' || busy}
                        onChange={() => toggleSelection(role.workload)} />
                      <span className="av-specialist-role-main">
                        <span className="av-specialist-role-name">{ROLE_LABELS[role.workload]}</span>
                        <span className="av-specialist-role-status">{runLabel}</span>
                      </span>
                    </label>
                  </li>
                );
              })}
            </ul>
          </fieldset>
          <button type="submit" className="av-button av-button-primary av-button-small"
            disabled={busy || selected.size === 0 || availableCount === 0}>
            {runState === 'waiting' ? 'Waiting for specialist run…' : 'Run selected specialists'}
          </button>
        </form>
      )}

      {message && <p className={`av-specialist-note is-${runState}`}>{message}</p>}

      {run && (
        <section className="av-specialist-results" aria-labelledby="specialist-run-heading">
          <h3 id="specialist-run-heading">Latest specialist run</h3>
          <p className="av-specialist-run-state">Run status: {run.status === 'partial' ? 'Partially completed' : run.status}</p>
          <ol className="av-specialist-timeline" aria-label="Specialist run outcomes">
            {SPECIALIST_WORKLOADS.map((workload) => {
              const status = roleStatuses.get(workload);
              const result = results.get(workload);
              return (
                <li key={workload} className="av-specialist-result">
                  <h4>{ROLE_LABELS[workload]}</h4>
                  <p className="av-specialist-role-status">Run state: {roleStatusLabel(status)}</p>
                  {status && <p>Configured version: {status.agentVersion}</p>}
                  {status && (
                    <p>
                      Input tokens (estimated): {status.inputTokenEstimate ?? 'Unavailable'}.
                      {' '}Output tokens (reported): {status.outputTokens ?? 'Unavailable'}.
                      {' '}Cost: unavailable; no rate or cloud bill is supplied.
                    </p>
                  )}
                  {status?.status === 'failed' && <p>{roleFailureLabel(status.errorCode)}</p>}
                  {status?.status === 'failed' && status.errorCode === 'managed_content_filtered'
                    && <p>The safety filter stopped this role. No finding is shown.</p>}
                  {status?.status === 'completed' && result && (
                    <>
                      <p>AI agent outcome validated for configured version {result.agentVersion}.</p>
                      <p>{evidenceDispositionLabel(result)}</p>
                      <p>{result.output.summary}</p>
                      {result.output.findings.length > 0 && (
                        <ul className="av-specialist-findings">
                          {result.output.findings.map((finding, index) => (
                            <li key={`${workload}-${index}`}>
                              <p><strong>{finding.status === 'supported' ? 'Evidence-supported' : 'Human review needed'}:</strong> {finding.statement}</p>
                              {finding.uncertainty && <p>{finding.uncertainty}</p>}
                              {finding.evidenceIds.length > 0 && (
                                <details>
                                  <summary>Evidence references ({finding.evidenceIds.length})</summary>
                                  <ul>
                                    {finding.evidenceIds.map((id) => {
                                      const reference = findEvidence(result, id);
                                      return <li key={id}>{reference ? evidenceLabel(reference) : 'Evidence reference unavailable'}</li>;
                                    })}
                                  </ul>
                                </details>
                              )}
                            </li>
                          ))}
                        </ul>
                      )}
                      {result.output.limitations.length > 0 && (
                        <div>
                          <strong>Limitations</strong>
                          <ul>{result.output.limitations.map((limitation, index) => <li key={`${workload}-limitation-${index}`}>{limitation}</li>)}</ul>
                        </div>
                      )}
                      <p>Human decision: {(fleetRun?.aiRunId === run.runId ? humanDecision(fleetRun, workload) : null)
                        ?? 'none is recorded by this specialist run.'}</p>
                    </>
                  )}
                  {status?.status === 'completed' && !result
                    && <p>The role completed, but its validated result was not returned.</p>}
                  {!status && run && <p>This role was not selected in this run.</p>}
                </li>
              );
            })}
          </ol>
          <p className="av-specialist-human-note">Specialist output is advisory. No specialist run approves an aircraft, reserve, contract, or consequential action.</p>
        </section>
      )}

      {fleetRun && (
        <section className="av-specialist-results" aria-labelledby="specialist-fleet-log-heading">
          <h3 id="specialist-fleet-log-heading">AI log for the latest agent run</h3>
          <p>
            {fleetRun.runId}, started {formatWhen(fleetRun.startedAt)}. {AI_RUN_STATUS[fleetRun.aiStatus] ?? `AI status: ${fleetRun.aiStatus}`}.
            {' '}Per-role timing is not recorded; the run start time applies to every role.
          </p>
          {fleetRun.advisories.length === 0
            ? <p>No role was sent to AI in this run.</p>
            : (
              <ul className="av-specialist-findings" aria-label="AI outcome per role">
                {fleetRun.advisories.map((advisory) => (
                  <li key={advisory.role}>
                    <strong>{ROLE_LABELS[advisory.role as SpecialistWorkload] ?? advisory.role}</strong>: {adviceLine(advisory)}.
                    {' '}Agent version: {advisory.agentVersion ?? 'unavailable'}.
                    {advisory.errorCode && <> {roleFailureLabel(advisory.errorCode)}.</>}
                    {' '}Human decision: {humanDecision(fleetRun, advisory.role) ?? 'none recorded for this role'}.
                  </li>
                ))}
              </ul>
            )}
        </section>
      )}

      <p>
        <a href={`/agents/${encodeURIComponent(caseId)}`} onClick={(event) => { if (onOpenAgents) { event.preventDefault(); onOpenAgents(); } }}>
          Open the Agents screen to run the fleet and decide drafts
        </a>
      </p>
    </section>
  );
}
