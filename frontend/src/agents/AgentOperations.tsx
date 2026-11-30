import { useCallback, useEffect, useRef, useState } from 'react';
import type { Session } from '../journey/api';
import { formatAmount, formatDate, PERSONAS, personaForRole } from '../journey/model';
import {
  acceptSyntheticRecordsResponse, admitSyntheticJourney, cancelApproval, decideAction, decideRecommendation, getFleet,
  getLatestRun, getOutbox, getRunProgress, publishWatchlist, startRun, startSyntheticJourney,
  VERIFIED_SYNTHETIC_CASE_ID, VERIFIED_SYNTHETIC_FIXTURE_VERSION, VERIFIED_SYNTHETIC_JOURNEY_ID,
  type AgentAction, type AgentDefinition, type AgentPolicyCheck, type AgentRecommendation, type AgentRun,
  type AgentRunProgress, type Fleet, type FleetAircraft, type FleetCase, type OutboxItem, type SyntheticRecordsResponse,
} from './agentsApi';
import {
  AgentOutcomeLedger, AutonomyBadge, extractPolicyChecks, stateLabel,
} from './AgentOutcomeLedger';
import { PartnerCommunicationsList, RunTraceTimeline } from './RunTraceTimeline';
import { SPECIALIST_WORKLOADS } from '../journey/specialistApi';
import './agents.css';

const RUN_ROLES = ['presenter', 'technical-reviewer'];

const errorText = (error: unknown) => error instanceof Error ? error.message : 'The request failed.';

const DECISION_LABELS: Record<string, string> = {
  approve: 'Approve', reject: 'Reject', accept: 'Accept', decline: 'Decline', 'cancel the pause': 'Cancel approval pause',
};

const PROGRESS_LABELS: Record<string, string> = {
  queued: 'Waiting', running: 'Running', completed: 'Finished', failed: 'Failed', cancelled: 'Cancelled',
};

const AUTONOMY_DESCRIPTIONS: Record<AgentDefinition['autonomy'], string> = {
  L4: 'Bounded owned actions execute automatically under policy.',
  L3: 'Draft created; named reviewer approves before simulated dispatch.',
  L2: 'Execution blocked by policy; prepares recommendation for human decision.',
};

const roleLabel = (role: string) => personaForRole(role)?.label ?? PERSONAS.find(persona => persona.id === role)?.label ?? role;
const countLabel = (count: number, singular: string) => `${count} ${singular}${count === 1 ? '' : 's'}`;

function humanBoundary(agent: AgentDefinition): string {
  if (agent.approvalRole) return `${roleLabel(agent.approvalRole)} must decide the exact draft before outbound dispatch.`;
  if (agent.recommendationDeciders.length > 0) {
    return `${agent.recommendationDeciders.map(roleLabel).join(' or ')} records a recommendation decision. No action executes automatically.`;
  }
  return 'Only bounded, owned actions can execute. Human technical, approval and release decisions remain separate.';
}

function AutonomyLegend() {
  return (
    <section className="av-agents-legend" aria-label="Autonomy levels">
      <ul className="av-agents-legend-list">
        {(Object.keys(AUTONOMY_DESCRIPTIONS) as AgentDefinition['autonomy'][]).map(level => (
          <li key={level} className="av-agents-legend-item">
            <AutonomyBadge level={level} />
            <span>{AUTONOMY_DESCRIPTIONS[level]}</span>
          </li>
        ))}
      </ul>
      <p className="av-agents-legend-boundary">
        These levels govern deterministic rules and configured integrations. When managed AI is invoked, its validated advice is advisory only: it has no tools, approvals or business-write authority.
      </p>
    </section>
  );
}

function criticalPathLabel(driver: string | undefined): string | null {
  switch (driver) {
    case 'physical-maintenance-or-cabin': return 'Critical path: physical maintenance / cabin lead time';
    case 'records-wait': return 'Critical path: records response wait';
    case 'mro-slot-and-permits': return 'Critical path: MRO slot & ferry permits';
    default: return null;
  }
}

function TransitionContextPanel({ selectedCase, run }: { selectedCase: FleetCase; run: AgentRun | null }) {
  const recovery = selectedCase.recoveryContext ?? null;
  const conditions = selectedCase.returnConditions ?? [];
  if (!recovery && conditions.length === 0) return null;

  const planRec = run?.recommendations.find(item => item.kind === 'transition-plan');
  const driverLabel = criticalPathLabel(planRec?.data?.criticalPathDriver);
  const liens = recovery?.thirdPartyLiensToClear ?? [];
  const hasPhysicalLead = (recovery?.engineShopVisitDays ?? 0) > 0 || (recovery?.cabinReconfigurationDays ?? 0) > 0;
  const isRecovery = recovery?.transitionType === 'early-termination-recovery';

  return (
    <section className="av-agents-panel av-agents-context" aria-label="Transition context and synthetic return conditions">
      {recovery && (
        <div className="av-agents-context-block">
          <div className="av-agents-badges">
            <span className={`av-agents-outcome-badge ${isRecovery ? 'av-agents-tone-waiting' : 'av-agents-tone-muted'}`}>
              {isRecovery ? 'Early-termination recovery (synthetic)' : 'Scheduled redelivery (synthetic)'}
            </span>
            {recovery.noticeStatus === 'contested-by-lessee' && (
              <span className="av-agents-outcome-badge av-agents-tone-danger">Termination notice contested by lessee</span>
            )}
            {driverLabel && (
              <span className="av-agents-outcome-badge av-agents-tone-guardrail">{driverLabel}</span>
            )}
          </div>
          {recovery.offLeaseStorageDays > 0 && (
            <p className="av-agents-meta">
              Off-lease storage: {recovery.offLeaseStorageDays} days
              {recovery.calendarTasksDueInStorage
                ? ' · Simulated storage checks are due; a qualified reviewer must assess the work package.'
                : '.'}
            </p>
          )}
          {liens.length > 0 && (
            <p className="av-agents-meta">
              Third-party liens to clear before ferry: <code>{liens.join(', ')}</code> (Legal &amp; Finance confirmation required).
            </p>
          )}
          {hasPhysicalLead && (
            <p className="av-agents-meta">
              Physical lead time:{' '}
              {[
                recovery.engineShopVisitDays > 0 ? `${recovery.engineShopVisitDays}d engine shop visit` : null,
                recovery.cabinReconfigurationDays > 0 ? `${recovery.cabinReconfigurationDays}d cabin reconfiguration` : null,
              ].filter(Boolean).join(' + ')}
              {recovery.cabinNote ? ` (${recovery.cabinNote})` : ''}.
              {' '}Faster records processing brings delivery forward only when records sit on the transition critical path and an incoming lessee is ready.
            </p>
          )}
        </div>
      )}

      {conditions.length > 0 && (
        <details className="av-agents-details av-agents-standards">
          <summary>Synthetic return conditions ({conditions.length})</summary>
          <p className="av-agents-meta">
            These example conditions are not regulatory or contractual guidance. Qualified reviewers remain accountable for real-world determinations.
          </p>
          <ul className="av-agents-standards-list">
            {conditions.map(condition => (
              <li key={condition.id} className="av-agents-standard-row">
                <div className="av-agents-action-top">
                  <strong><code>{condition.id}</code> · {condition.text}</strong>
                  {condition.standardRef && <span className="av-agents-chip">{condition.standardRef}</span>}
                </div>
                {condition.scopeNote && <p className="av-agents-meta">{condition.scopeNote}</p>}
              </li>
            ))}
          </ul>
        </details>
      )}
    </section>
  );
}

function FleetSummary({ aircraft }: { aircraft: FleetAircraft[] }) {
  if (aircraft.length === 0) return null;
  return (
    <section aria-labelledby="av-agents-fleet-title">
      <h2 id="av-agents-fleet-title">Fleet overview</h2>
      <p className="av-agents-meta">Only aircraft marked as a working case have active source records and specialist checks.</p>
      <ul className="av-agents-fleet" aria-label="Fleet aircraft">
        {aircraft.map(item => (
          <li key={item.registration} className="av-agents-item">
            <div className="av-agents-card-head">
              <strong>{item.registration} · {item.airframeFamily} · {item.engineFamily}</strong>
              <span className="av-agents-chip">{item.workingCase ? 'Working case' : 'Fleet summary only; no working case'}</span>
            </div>
            <span className="av-agents-meta">{item.lessee} · {item.lifecycleCategory.replace(/-/g, ' ')}</span>
            <span>{item.story}</span>
          </li>
        ))}
      </ul>
    </section>
  );
}

function AutonomySummary({ agents }: { agents: AgentDefinition[] }) {
  return (
    <section className="av-agents-autonomy" aria-labelledby="av-agents-autonomy-title">
      <h2 id="av-agents-autonomy-title">Who can do what</h2>
      <ul className="av-agents-roster av-agents-roster-visible" aria-label="Specialist autonomy and boundaries">
        {agents.map(agent => (
          <li key={agent.id} className="av-agents-card">
            <div className="av-agents-card-head">
              <h3>{agent.name}</h3>
              <AutonomyBadge
                level={agent.autonomy}
                approvalRoleLabel={agent.approvalRole ? roleLabel(agent.approvalRole) : null}
              />
            </div>
            <p>{agent.owns}</p>
            <p><strong>Human boundary:</strong> {humanBoundary(agent)}</p>
            <ul className="av-agents-guardrails" aria-label={`${agent.name} guardrails`}>
              {agent.guardrails.map(guardrail => <li key={guardrail}>{guardrail}</li>)}
            </ul>
          </li>
        ))}
      </ul>
    </section>
  );
}

function SwitchRoleControls({ roles, onSwitchPersona }: { roles: string[]; onSwitchPersona?: (userId: string) => void }) {
  if (!onSwitchPersona) return null;
  const targets = roles
    .map(role => personaForRole(role))
    .filter((persona): persona is NonNullable<typeof persona> => Boolean(persona))
    .filter((persona, index, all) => all.findIndex(item => item.id === persona.id) === index);
  if (targets.length === 0) return null;
  return (
    <div className="av-agents-switch-row">
      {targets.map(persona => (
        <button key={persona.id} type="button" onClick={() => onSwitchPersona(persona.id)}>
          Switch to {persona.label}
        </button>
      ))}
    </div>
  );
}

type DecisionProps = {
  label: string;
  choices: string[];
  allowed: boolean;
  operationBusy: boolean;
  blockedReason: string;
  switchRoles?: string[];
  onSwitchPersona?: (userId: string) => void;
  onDecide: (choice: string, reason: string) => Promise<string | null>;
};

function DecisionForm({ label, choices, allowed, operationBusy, blockedReason, switchRoles = [], onSwitchPersona, onDecide }: DecisionProps) {
  const [reason, setReason] = useState('');
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  if (!allowed) {
    return (
      <div className="av-agents-gate-block">
        <p className="av-agents-gate">{blockedReason}</p>
        <SwitchRoleControls roles={switchRoles} onSwitchPersona={onSwitchPersona} />
      </div>
    );
  }
  const submit = async (choice: string) => {
    setBusy(true);
    try {
      const failure = await onDecide(choice, reason.trim());
      setError(failure);
      if (!failure) setReason('');
    } finally { setBusy(false); }
  };
  return (
    <div className="av-agents-decision">
      <label>
        Reason for the record
        <textarea aria-label={`Reason for ${label}`} value={reason} maxLength={2000} rows={2} onChange={event => setReason(event.target.value)} />
      </label>
      <div className="av-agents-buttons">
        {choices.map(choice => (
          <button key={choice} type="button" disabled={operationBusy || busy || reason.trim().length === 0} onClick={() => void submit(choice)}>
            {DECISION_LABELS[choice] ?? choice}
          </button>
        ))}
      </div>
      {error && <p role="alert" className="av-agents-gate">{error}</p>}
    </div>
  );
}

function SlotChoiceForm({ item, allowed, operationBusy, onSwitchPersona, onDecide }: {
  item: AgentRecommendation;
  allowed: boolean;
  operationBusy: boolean;
  onSwitchPersona?: (userId: string) => void;
  onDecide: (choice: 'accept' | 'decline', reason: string, optionId?: string) => Promise<string | null>;
}) {
  const [optionId, setOptionId] = useState('');
  const [reason, setReason] = useState('');
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  if (!allowed) {
    return (
      <div className="av-agents-gate-block">
        <p className="av-agents-gate">Decided by {item.deciders.map(roleLabel).join(' or ')}.</p>
        <SwitchRoleControls roles={item.deciders} onSwitchPersona={onSwitchPersona} />
      </div>
    );
  }
  const submit = async (choice: 'accept' | 'decline') => {
    setBusy(true);
    try {
      const failure = await onDecide(choice, reason.trim(), choice === 'accept' ? optionId : undefined);
      setError(failure);
      if (!failure) setReason('');
    } finally { setBusy(false); }
  };
  return (
    <div className="av-agents-decision">
      <p>Recording a choice does not place a hold, book a slot, or send a partner message.</p>
      <fieldset>
        <legend>Choose an offered slot</legend>
        {(item.slotOptions ?? []).map(option => (
          <label key={option.id}>
            <input type="radio" name={`slot-${item.id}`} value={option.id} checked={optionId === option.id} onChange={() => setOptionId(option.id)} />
            {option.recommended ? 'Recommended: ' : 'Alternative: '}{option.slotId}, {option.partnerName}, {formatDate(option.start)}, {formatAmount(option.estimatedCost, option.currency)} (estimate)
          </label>
        ))}
      </fieldset>
      <label>Reason for the record
        <textarea aria-label={`Reason for ${item.title}`} value={reason} maxLength={2000} rows={2} onChange={event => setReason(event.target.value)} />
      </label>
      <div className="av-agents-buttons">
        <button type="button" disabled={operationBusy || busy || !reason.trim() || !optionId} onClick={() => void submit('accept')}>Record slot choice</button>
        <button type="button" disabled={operationBusy || busy || !reason.trim()} onClick={() => void submit('decline')}>Decline all slots</button>
      </div>
      {error && <p role="alert" className="av-agents-gate">{error}</p>}
    </div>
  );
}

function isVerifiedJourneyRun(run: AgentRun | null): boolean {
  return run?.caseId === VERIFIED_SYNTHETIC_CASE_ID
    && run.verifiedJourneyId === VERIFIED_SYNTHETIC_JOURNEY_ID
    && run.verifiedFixtureVersion === VERIFIED_SYNTHETIC_FIXTURE_VERSION
    && run.verifiedFixtureRoles?.length === SPECIALIST_WORKLOADS.length
    && run.verifiedFixtureRoles.every((role, index) => role === SPECIALIST_WORKLOADS[index])
    && run.aiRunId !== null
    && run.aiStatus === 'completed'
    && run.advisories.length === SPECIALIST_WORKLOADS.length
    && run.advisories.every(advisory => advisory.status === 'validated');
}

/** Plain wording for the run's AI status; AI advice never decides anything. */
function aiStatement(run: AgentRun | null): string {
  if (!run) return 'Each run applies deterministic rules. When AI is configured, validated AI advice appears beside each rule result. AI never decides.';
  switch (run.aiStatus) {
    case 'completed': return 'AI used: validated advice appears beside the relevant rule results. It is advisory and decides nothing.';
    case 'partial':
    case 'unavailable': return 'AI advice is not available for every role. See each specialist for its status. Rules and approvals are unaffected.';
    case 'not-configured': return 'AI not configured: this run used deterministic rules only. Rules and approvals work without Azure.';
    case 'limit-reached': return 'AI limit reached: this run used deterministic rules only. Try again later for AI advice.';
    case 'stale': return 'AI advice arrived after the evidence changed and was discarded. Rule results stand.';
    case 'not-requested': return 'AI not requested for this run: deterministic rules only.';
    default: return `AI status: ${run.aiStatus}. See each specialist for its status.`;
  }
}

function routeLabel(route: string): string | null {
  if (route === 'transition-hold') return 'Held: open sanctions alert';
  if (route === 'screening-unavailable-hold') return 'Held: screening unavailable';
  if (route === 'transition-planning') return 'Route: transition planning';
  return route ? `Other route: ${route}` : null;
}

function approvalLabel(run: AgentRun): string | null {
  switch (run.approvalStatus) {
    case 'pending': return 'Waiting for human approval. The case cannot be re-run until each draft is decided or an authorized reviewer cancels the pause. A re-screen can supersede it. A restart loses the checkpoint and requires a new run.';
    case 'completed': return 'Nothing is waiting for draft approval. Every draft has a human decision.';
    case 'expired': return 'Approval pause ended; undecided drafts expired. Re-run the case to draft them again.';
    case 'not-required': return 'No draft approval was required for this run.';
    default: return `Approval status: ${run.approvalStatus}.`;
  }
}

function EvidenceId({ label, value }: { label: string; value: string }) {
  const [message, setMessage] = useState('');
  async function copy() {
    try {
      if (!navigator.clipboard) throw new Error('Clipboard unavailable');
      await navigator.clipboard.writeText(value);
      setMessage('Evidence ID copied.');
    } catch {
      setMessage('Could not copy. Select the evidence ID and copy it manually.');
    }
  }
  return <li><span>{label}: </span><code>{value}</code>{' '}
    <button type="button" onClick={() => void copy()} aria-label={`Copy evidence ID for ${label}`}>Copy evidence ID</button>
    {message && <span role="status"> {message}</span>}
  </li>;
}

/** Shows specialist actions, autonomy applied, pending human decisions, per-agent outcomes, and simulated dispatches.
 * A requested case that is not in the scoped fleet is not replaced by another case.
 */
export default function AgentOperations({ session, initialCaseId, onOpenCase, onSelectCase, onSwitchPersona, onChanged }: {
  session: Session;
  initialCaseId?: string;
  onOpenCase?: (caseId: string) => void;
  onSelectCase?: (caseId: string) => void;
  onSwitchPersona?: (userId: string) => void;
  onChanged?: () => void;
}) {
  const [fleet, setFleet] = useState<Fleet | null>(null);
  const [caseId, setCaseId] = useState<string | null>(null);
  const [run, setRun] = useState<AgentRun | null>(null);
  const [runLoaded, setRunLoaded] = useState(false);
  const [outbox, setOutbox] = useState<OutboxItem[]>([]);
  const [recordsResponse, setRecordsResponse] = useState<SyntheticRecordsResponse | null>(null);
  const [status, setStatus] = useState('');
  const [busy, setBusy] = useState(false);
  const [myDecisionsOnly, setMyDecisionsOnly] = useState(false);
  const [loadError, setLoadError] = useState(false);
  const loadGeneration = useRef(0);
  const operationInProgress = useRef(false);
  const [inFlight, setInFlight] = useState<{ caseId: string; requestId: string | null; sessionId: string; csrfToken: string } | null>(null);
  const [progress, setProgress] = useState<AgentRunProgress | null>(null);
  const activeFlight = inFlight?.caseId === caseId && inFlight.sessionId === session.id && inFlight.csrfToken === session.csrfToken
    ? inFlight : null;

  const refresh = useCallback(async (selected: string | null) => {
    const generation = ++loadGeneration.current;
    setRunLoaded(false);
    setRun(null);
    setLoadError(false);
    try {
      const [nextFleet, nextOutbox] = await Promise.all([getFleet(), getOutbox()]);
      if (generation !== loadGeneration.current) return false;
      setFleet(nextFleet);
      setOutbox(nextOutbox.items);
      const target = selected
        ? nextFleet.cases.find(item => item.caseId === selected)?.caseId ?? null
        : nextFleet.cases[0]?.caseId ?? null;
      if (selected && !target) setStatus('Agent operations are unavailable for this case. Select an available case.');
      setCaseId(target);
      const latest = target ? await getLatestRun(target) : null;
      if (generation !== loadGeneration.current) return false;
      setRun(latest);
      setRunLoaded(Boolean(target));
      return true;
    } catch (error) {
      if (generation === loadGeneration.current) throw error;
      return false;
    }
  }, []);

  useEffect(() => {
    let active = true;
    refresh(initialCaseId ?? null).catch(error => { if (active) { setLoadError(true); setStatus(errorText(error)); } });
    return () => { active = false; loadGeneration.current += 1; };
  }, [refresh, initialCaseId, session.id, session.csrfToken]);

  useEffect(() => {
    if (!activeFlight?.requestId) return;
    const requestId = activeFlight.requestId;
    let active = true;
    let timer: ReturnType<typeof setTimeout>;
    const poll = async () => {
      try {
        const next = await getRunProgress(activeFlight.caseId, requestId);
        if (active) setProgress(next);
      } catch {
        if (active) setProgress(null);
      } finally {
        if (active) timer = setTimeout(() => void poll(), 750);
      }
    };
    void poll();
    return () => { active = false; clearTimeout(timer); };
  }, [activeFlight]);

  async function act<T>(work: () => Promise<T>, done: string | ((result: T) => string)): Promise<string | null> {
    if (operationInProgress.current) return 'Another operation is in progress. Wait for it to finish.';
    operationInProgress.current = true;
    setBusy(true);
    const generation = loadGeneration.current;
    let submitted = false;
    let message = '';
    try {
      const result = await work();
      if (generation !== loadGeneration.current) return null;
      submitted = true;
      message = typeof done === 'function' ? done(result) : done;
      if (!await refresh(caseId)) return null;
      onChanged?.();
      setStatus(message);
      return null;
    } catch (error) {
      if ((!submitted && generation !== loadGeneration.current) || (submitted && generation + 1 !== loadGeneration.current)) return null;
      const failure = submitted ? `${message} The view could not refresh: ${errorText(error)}` : errorText(error);
      if (submitted) setLoadError(true);
      setStatus(failure);
      return failure;
    } finally {
      operationInProgress.current = false;
      setBusy(false);
    }
  }

  async function select(next: string) {
    if (onSelectCase) {
      onSelectCase(next);
      return;
    }
    const generation = ++loadGeneration.current;
    setCaseId(next);
    setRun(null);
    setRunLoaded(false);
    setLoadError(false);
    setStatus('');
    try {
      const latest = await getLatestRun(next);
      if (generation === loadGeneration.current) { setRun(latest); setRunLoaded(true); }
    } catch (error) {
      if (generation === loadGeneration.current) { setLoadError(true); setStatus(errorText(error)); }
    }
  }

  async function runAgents(selected: string) {
    const requestId = typeof crypto.randomUUID === 'function' ? crypto.randomUUID() : null;
    setProgress(null);
    setStatus('');
    setInFlight({ caseId: selected, requestId, sessionId: session.id, csrfToken: session.csrfToken });
    try {
      const failure = await act(() => startRun(selected, session.csrfToken, requestId ?? undefined), 'Agent run finished. Review results for any failed checks.');
      if (failure) {
        setRun(null);
        setRunLoaded(false);
        setLoadError(true);
      }
    } finally {
      setInFlight(null);
      setProgress(null);
    }
  }

  async function runVerifiedJourney() {
    await act(async () => {
      const admission = await admitSyntheticJourney(VERIFIED_SYNTHETIC_CASE_ID, session.csrfToken);
      return startSyntheticJourney(admission.caseId, session.csrfToken, admission.roles);
    }, result => result.status === 'completed'
      ? 'Verified five-specialist journey completed. Review the API-validated outcomes and any approval gates.'
      : `Verified five-specialist journey ended with status ${result.status}. No incomplete result is presented as complete.`);
  }

  async function receiveSyntheticRecordsResponse() {
    setRecordsResponse(null);
    let result: SyntheticRecordsResponse | null = null;
    const failure = await act(async () => {
      result = await acceptSyntheticRecordsResponse(VERIFIED_SYNTHETIC_CASE_ID, session.csrfToken);
      return result;
    }, response => response.status === 'accepted'
      ? 'Records response accepted. Reassessment: Review; aircraft release remains a separate decision.'
      : 'Records response replayed. The existing Review reassessment was returned without duplicate effects.');
    if (!failure && result) setRecordsResponse(result);
  }

  if (!fleet) return <main className="av-page av-agents" id="main">
    {status ? <><p role="alert">{status}</p><button type="button" onClick={() => { setStatus(''); void refresh(initialCaseId ?? null).catch(error => { setLoadError(true); setStatus(errorText(error)); }); }}>Retry agent operations</button></>
      : <p className="av-loading" role="status">Loading the agent fleet…</p>}
  </main>;

  const agentName = (id: string) => id === fleet.supervisor.id ? fleet.supervisor.name : fleet.agents.find(a => a.id === id)?.name ?? roleLabel(id);
  const defById = new Map(fleet.agents.map(agent => [agent.id, agent]));
  const canRun = RUN_ROLES.includes(session.role);
  const autoExecutedActions = run?.actions.filter(a => a.status === 'executed') ?? [];
  const pendingActions = run?.actions.filter(a => a.status === 'pending-approval') ?? [];
  const approvedActions = run?.actions.filter(a => a.status === 'approved') ?? [];
  const rejectedActions = run?.actions.filter(a => a.status === 'rejected') ?? [];
  const expiredActions = run?.actions.filter(a => a.status === 'expired') ?? [];
  const pauseRoles = [...new Set(pendingActions.map(a => a.approvalRole).filter((role): role is string => role !== null))];
  const paused = run?.approvalStatus === 'pending';
  const caseOutbox = outbox.filter(item => item.caseId === caseId);
  const selectedCase = fleet.cases.find(item => item.caseId === caseId);
  const verifiedJourneyReady = isVerifiedJourneyRun(run);
  const pendingRecommendations = run?.recommendations.filter(item => item.status === 'pending') ?? [];
  const decidedRecommendations = run?.recommendations.filter(item => item.status !== 'pending') ?? [];
  const pendingRecRoles = [...new Set(pendingRecommendations.flatMap(item => item.deciders))];
  const humanDecidedTotal = approvedActions.length + rejectedActions.length + decidedRecommendations.length;
  const policyChecks: AgentPolicyCheck[] = run ? extractPolicyChecks(run, fleet.agents) : [];
  const blockedPolicyChecks = policyChecks.filter(check => check.outcome === 'recommend-only' || check.outcome === 'forbidden');
  const blockedByAgent = new Map<string, AgentPolicyCheck[]>();
  for (const check of blockedPolicyChecks) {
    const existing = blockedByAgent.get(check.agentId) ?? [];
    existing.push(check);
    blockedByAgent.set(check.agentId, existing);
  }

  const visibleActions = myDecisionsOnly ? pendingActions.filter(action => action.approvalRole === session.role) : pendingActions;
  const visibleRecommendations = myDecisionsOnly
    ? run?.recommendations.filter(item => item.status === 'pending' && item.deciders.includes(session.role)) ?? []
    : [...pendingRecommendations, ...decidedRecommendations];
  const supervisorCalls = run?.supervisorCalls ?? [];

  const humanDecidedBreakdown = (() => {
    if (humanDecidedTotal === 0) return 'No human decisions recorded yet';
    const parts: string[] = [];
    if (approvedActions.length > 0) parts.push(`${approvedActions.length} approved`);
    if (rejectedActions.length > 0) parts.push(`${rejectedActions.length} rejected`);
    const acceptedRecs = decidedRecommendations.filter(item => item.status === 'accepted').length;
    const declinedRecs = decidedRecommendations.filter(item => item.status === 'declined').length;
    if (acceptedRecs > 0) parts.push(`${acceptedRecs} accepted`);
    if (declinedRecs > 0) parts.push(`${declinedRecs} declined`);
    return parts.join(' · ');
  })();

  const decideOnAction = (action: AgentAction) => (choice: string, reason: string) =>
    act(() => decideAction(action.caseId, action.id, run!.runId, session.csrfToken, choice as 'approve' | 'reject', reason, action.evidenceHash),
      `${action.title}: ${choice === 'approve' ? 'approved and queued in outbound dispatches' : 'rejected'}.`);
  const decideOnRecommendation = (item: AgentRecommendation) => (choice: 'accept' | 'decline', reason: string, optionId?: string) =>
    act(() => decideRecommendation(item.caseId, item.id, session.csrfToken, choice, reason, item.evidenceHash, optionId, item.kind === 'transition-plan' ? run?.runId : undefined),
      item.kind === 'transition-plan' && choice === 'accept'
        ? `Slot ${item.slotOptions?.find(option => option.id === optionId)?.slotId ?? optionId} recorded. No hold or partner message was sent.`
        : `${item.title}: ${choice === 'accept' ? 'accepted' : 'declined'}.`);

  return (
    <main className="av-page av-agents" id="main">
      <header className="av-agents-head">
        <p className="av-agents-kicker">Agent operations</p>
        <h1>Agent checks</h1>
        <p aria-live="polite" className="av-agents-ai-status">
          {activeFlight ? 'Agent checks are in progress. AI advice, when available, will be shown with the final results.' : aiStatement(run)}
        </p>
      </header>

      <AutonomyLegend />

      <section className="av-agents-panel av-agents-controls" aria-label="Case and run controls">
        <div className="av-agents-toolbar">
          <div role="group" aria-label="Aircraft">
            {fleet.cases.map(c => (
              <button key={c.caseId} type="button" disabled={busy} aria-pressed={c.caseId === caseId} onClick={() => void select(c.caseId)}>
                {c.aircraft} · {c.lessee}
              </button>
            ))}
          </div>
          <div className="av-agents-actions-bar">
            {caseId && (
              <button type="button" className="av-agents-btn-primary" disabled={!canRun || busy || paused || !runLoaded || loadError} onClick={() => void runAgents(caseId)}
                title={!canRun ? 'Only the transition lead or technical reviewer can start a run.' : paused ? 'The case is waiting for human approval.' : undefined}>
                {activeFlight ? 'Running agents…' : run ? 'Re-run agents' : 'Run agents'}
              </button>
            )}
            {onOpenCase && caseId && <button type="button" onClick={() => onOpenCase(caseId)}>Open this case journey</button>}
            {session.role === 'presenter' && (
              <button type="button" disabled={busy || !fleet.watchlist.hasNext}
                onClick={() => void act(() => publishWatchlist(session.csrfToken), result =>
                  result.rescreened.some(item => item.screeningStatus !== 'clear' && item.screeningStatus !== 'potential-match')
                    ? 'Watchlist update published; screening was unavailable for one or more cases.'
                    : 'Watchlist update published; every case was re-screened.')}>
                Publish watchlist update
              </button>
            )}
          </div>
        </div>
        <div className="av-agents-controls-meta">
          {selectedCase && <span className="av-agents-meta">Redelivery planning deadline: {formatDate(selectedCase.returnDate)}. This is separate from the journey&apos;s lease return date.</span>}
          <span className="av-agents-chip">{fleet.watchlist.provider} v{fleet.watchlist.version} ({formatDate(fleet.watchlist.publishedOn)})</span>
        </div>
      </section>

      {selectedCase && <TransitionContextPanel selectedCase={selectedCase} run={run} />}

      {status && <p className="av-agents-status" role="status">{status}</p>}
      {loadError && <button type="button" onClick={() => { setStatus(''); void refresh(caseId).catch(error => { setLoadError(true); setStatus(errorText(error)); }); }}>Retry agent operations</button>}
      {caseId && !runLoaded && !loadError && <p role="status">Loading the agent run…</p>}

      {session.role === 'presenter' && caseId === VERIFIED_SYNTHETIC_CASE_ID && (
        <section className="av-agents-panel av-agents-verified-journey" aria-labelledby="av-agents-verified-journey">
          <h2 id="av-agents-verified-journey">Five-specialist workflow</h2>
          <p>SYN-FLEET-01 runs the five-specialist return review. The managed supervisor may propose only an API-eligible step; the API validates the proposal, while rules and L2-L4 human boundaries remain authoritative.</p>
          <p className="av-agents-meta">Specialist results are advisory. L4 records actions stay bounded, L3 drafts keep their named reviewer, and L2 recommendations do not execute. This workflow does not certify or release the aircraft.</p>
          <div className="av-agents-toolbar">
            <button type="button" className="av-agents-btn-primary" disabled={busy || !runLoaded || loadError || paused}
              onClick={() => void runVerifiedJourney()}>
              Run five-specialist workflow
            </button>
            <button type="button" disabled={busy || !runLoaded || loadError || !verifiedJourneyReady}
              onClick={() => void receiveSyntheticRecordsResponse()}>
              {recordsResponse ? 'Replay records response' : 'Accept records response'}
            </button>
          </div>
          {!verifiedJourneyReady && <p className="av-agents-meta">Run all five specialists successfully before accepting the response. A partial, rules-only, stale or unavailable run does not qualify.</p>}
          {recordsResponse && (
            <p className="av-agents-meta" role="status" aria-live="polite">
              Response {recordsResponse.status}; basis version {recordsResponse.basisVersion}; reassessment {recordsResponse.reassessment}. No aircraft release was recorded.
            </p>
          )}
        </section>
      )}

      {activeFlight && <section className="av-agents-panel" aria-label="Agent run progress" aria-live="polite">
        <h2>Agent checks in progress</h2>
        {progress ? <>
          <p>Workflow: {progress.status === 'completed' ? 'Finished; loading results' : PROGRESS_LABELS[progress.status] ?? `Unknown status: ${progress.status}`}</p>
          <ul>{progress.roles.map(role => <li key={role.agentId}>{agentName(role.agentId)}: {PROGRESS_LABELS[role.status] ?? `Unknown status: ${role.status}`}</li>)}</ul>
        </> : <p>Detailed progress is unavailable. The request is still in progress.</p>}
      </section>}

      {!activeFlight && !run && caseId && runLoaded && (
        <p className="av-agents-empty">No agent run for this aircraft yet.{canRun ? ' Start one to see what actions the specialists take, what outcomes they produce, and which autonomy level applies.' : ''}</p>
      )}

      {!activeFlight && run && (
        <div className="av-agents-run">
          <section className="av-agents-panel av-agents-summary-panel" aria-labelledby="av-agents-outcome">
            <div className="av-agents-run-header">
              <div>
                <h2 id="av-agents-outcome">Checks for {run.aircraft}</h2>
                <p className="av-agents-meta">{run.lessee} · Watchlist v{run.watchlistVersion}</p>
              </div>
              {routeLabel(run.route) && (
                <p className={`av-agents-route av-agents-route-${run.route}`}>{routeLabel(run.route)}</p>
              )}
            </div>

            <div aria-live="polite" className="av-agents-run-state">
              {approvalLabel(run) && <p className={`av-agents-approval av-agents-approval-${run.approvalStatus}`}>{approvalLabel(run)}</p>}
            </div>

            <dl className="av-agents-counters" aria-label="Agent run counters">
              <div className="av-agents-counter-L4">
                <dt>Done automatically <AutonomyBadge level="L4" compact /></dt>
                <dd>{autoExecutedActions.length}</dd>
                <span className="av-agents-counter-note">
                  {autoExecutedActions.length > 0 ? 'Bounded actions executed under policy' : 'No automatic actions needed'}
                </span>
              </div>
              <div className="av-agents-counter-L3">
                <dt>Drafts waiting <AutonomyBadge level="L3" compact /></dt>
                <dd>{pendingActions.length}</dd>
                <span className="av-agents-counter-note">
                  {pendingActions.length > 0
                    ? `Needs ${pauseRoles.map(roleLabel).join(', ') || 'authorized reviewer'}`
                    : 'No drafts awaiting approval'}
                </span>
              </div>
              <div className="av-agents-counter-human">
                <dt>Decided by humans</dt>
                <dd>{humanDecidedTotal}</dd>
                <span className="av-agents-counter-note">{humanDecidedBreakdown}</span>
              </div>
              <div className="av-agents-counter-L2">
                <dt>Recommendations waiting <AutonomyBadge level="L2" compact /></dt>
                <dd>{pendingRecommendations.length}</dd>
                <span className="av-agents-counter-note">
                  {pendingRecommendations.length > 0
                    ? `Needs ${pendingRecRoles.map(roleLabel).join(', ') || 'authorized reviewer'}`
                    : 'No open recommendations'}
                  {blockedPolicyChecks.length > 0 && ` · ${countLabel(blockedPolicyChecks.length, 'auto-action')} blocked`}
                </span>
              </div>
            </dl>

            <label className="av-agents-filter">
              <input type="checkbox" checked={myDecisionsOnly} onChange={event => setMyDecisionsOnly(event.target.checked)} />
              Show only pending decisions for my role
            </label>
          </section>

          <section className="av-agents-panel" aria-labelledby="av-agents-approvals">
            <div className="av-agents-section-head">
              <h2 id="av-agents-approvals">Approvals inbox ({pendingActions.length})</h2>
              <p className="av-agents-meta">L3 drafts paused for human approval before simulated dispatch. Journey gates and aircraft release are separate decisions.</p>
            </div>
            {pendingActions.length === 0 && <p>Nothing is waiting for draft approval.</p>}
            {pendingActions.length > 0 && visibleActions.length === 0 && <p>No drafts are waiting for your role.</p>}
            {visibleActions.map(action => {
              const appliedLevel = action.autonomy || defById.get(action.agentId)?.autonomy || 'L3';
              return (
                <article key={action.id} className="av-agents-item av-agents-decision-card">
                  <div className="av-agents-badges">
                    <AutonomyBadge
                      level={appliedLevel}
                      approvalRoleLabel={action.approvalRole ? roleLabel(action.approvalRole) : null}
                    />
                    <span className="av-agents-chip">{agentName(action.agentId)}</span>
                    <span className="av-agents-outcome-badge av-agents-tone-waiting">
                      Waiting for {action.approvalRole ? roleLabel(action.approvalRole) : 'an authorized reviewer'}
                    </span>
                  </div>
                  <h3>{action.title} {action.amount !== null && <span>{formatAmount(action.amount, action.currency)}</span>}</h3>
                  <p>{action.body}</p>
                  {action.policyReason && <p className="av-agents-meta">Policy: {action.policyReason}</p>}
                  {action.caveats.map(caveat => <p key={caveat} className="av-agents-caveat">{caveat}</p>)}
                  <p className="av-agents-meta">{agentName(action.agentId)} · Approval needed from {action.approvalRole ? roleLabel(action.approvalRole) : 'an authorized reviewer'}</p>
                  <DecisionForm
                    label={action.title}
                    choices={['approve', 'reject']}
                    allowed={session.role === action.approvalRole}
                    operationBusy={busy}
                    blockedReason={`Needs ${action.approvalRole ? roleLabel(action.approvalRole) : 'an authorized reviewer'}. Switch persona to decide.`}
                    switchRoles={action.approvalRole ? [action.approvalRole] : []}
                    onSwitchPersona={onSwitchPersona}
                    onDecide={decideOnAction(action)}
                  />
                </article>
              );
            })}
            {paused && (!myDecisionsOnly || pauseRoles.includes(session.role)) && (
              <article className="av-agents-item">
                <h3>End the approval pause</h3>
                <p>Cancelling expires every undecided draft and releases the case for a new run. Nothing is dispatched.</p>
                <DecisionForm
                  label="the approval pause"
                  choices={['cancel the pause']}
                  allowed={pauseRoles.includes(session.role)}
                  operationBusy={busy}
                  blockedReason={`Only ${pauseRoles.map(roleLabel).join(' or ') || 'an authorized reviewer'} can cancel this pause.`}
                  switchRoles={pauseRoles}
                  onSwitchPersona={onSwitchPersona}
                  onDecide={(_, reason) => act(() => cancelApproval(run.caseId, run.runId, session.csrfToken, reason), 'Approval pause cancelled; the drafts expired.')}
                />
              </article>
            )}
            {expiredActions.length > 0 && (
              <>
                <h3>Expired drafts</h3>
                <ul>
                  {expiredActions.map(action => (
                    <li key={action.id}><strong>{action.title}</strong> <span className="av-agents-chip">Expired</span> Not dispatched. Re-run the case to draft it again.</li>
                  ))}
                </ul>
              </>
            )}
          </section>

          <section className="av-agents-panel" aria-labelledby="av-agents-recs">
            <div className="av-agents-section-head">
              <h2 id="av-agents-recs">Recommendations ({pendingRecommendations.length} waiting)</h2>
              <p className="av-agents-meta">L2 specialists cannot execute these actions; policy converts them to options for a human decision.</p>
            </div>
            {visibleRecommendations.length === 0 && <p>{myDecisionsOnly ? 'No recommendations are waiting for your role.' : 'No recommendation in this run.'}</p>}
            {visibleRecommendations.map(item => {
              const appliedLevel = item.autonomy || defById.get(item.agentId)?.autonomy || 'L2';
              const agentBlocks = blockedByAgent.get(item.agentId) ?? [];
              return (
                <article key={item.id} className="av-agents-item av-agents-decision-card">
                  <div className="av-agents-badges">
                    <AutonomyBadge level={appliedLevel} />
                    <span className="av-agents-chip">{agentName(item.agentId)}</span>
                    {agentBlocks.length > 0 && (
                      <span className="av-agents-outcome-badge av-agents-tone-guardrail">
                        Policy stopped automatic execution ({agentBlocks[0].actionTitle})
                      </span>
                    )}
                  </div>
                  <h3>{item.title} <span className="av-agents-chip">{stateLabel(item.status)}</span></h3>
                  <p>{item.rationale}</p>
                  {item.options.length > 0 && <ul>{item.options.map(option => <li key={option}>{option}</li>)}</ul>}
                  <p className="av-agents-meta">{agentName(item.agentId)} · Decided by {item.deciders.map(roleLabel).join(' or ') || 'an authorized reviewer'}</p>
                  {item.status === 'pending'
                    ? item.kind === 'transition-plan'
                      ? <SlotChoiceForm item={item} allowed={item.deciders.includes(session.role)} operationBusy={busy} onSwitchPersona={onSwitchPersona} onDecide={decideOnRecommendation(item)} />
                      : <DecisionForm
                          label={item.title}
                          choices={['accept', 'decline']}
                          allowed={item.deciders.includes(session.role)}
                          operationBusy={busy}
                          blockedReason={`Decided by ${item.deciders.map(roleLabel).join(' or ')}.`}
                          switchRoles={item.deciders}
                          onSwitchPersona={onSwitchPersona}
                          onDecide={(choice, reason) => decideOnRecommendation(item)(choice as 'accept' | 'decline', reason)}
                        />
                    : <p className="av-agents-meta">{item.decidedBy ? agentName(item.decidedBy) : 'Decision owner unavailable'}: {item.decisionReason}
                      {item.selectedOptionId && ` ${item.slotOptions?.find(option => option.id === item.selectedOptionId)?.slotId ? `Selected slot ${item.slotOptions.find(option => option.id === item.selectedOptionId)?.slotId}` : 'Selected slot details unavailable'}; no hold or partner message was sent.`}</p>}
                </article>
              );
            })}
          </section>

          <AgentOutcomeLedger
            run={run}
            definitions={fleet.agents}
            policyChecks={policyChecks}
            outbox={caseOutbox}
            agentName={agentName}
            roleLabel={roleLabel}
          />

          {supervisorCalls.length > 0 && (
            <section className="av-agents-panel" aria-labelledby="av-agents-supervisor">
              <h2 id="av-agents-supervisor">Supervisor proposals and API decisions</h2>
              <p>The supervisor model runs only when multiple eligible steps remain. The API accepts only a proposal in its current eligible set; otherwise the workflow continues through rules-only selection.</p>
              <ol>
                {supervisorCalls.map(call => (
                  <li key={call.sequence}>
                    <span className="av-agents-chip">{call.status === 'validated' ? 'Proposal validated' : call.status === 'rules-only' ? 'Rules-only fallback' : stateLabel(call.status)}</span>
                    {call.status === 'validated' && call.proposedStep
                      ? <p>Model proposal: {agentName(call.proposedStep)}. API-selected step: {agentName(call.selectedStep ?? call.proposedStep)}.</p>
                      : <p>The model proposal was not used. API-selected step: {call.selectedStep ? agentName(call.selectedStep) : 'unavailable'}.</p>}
                  </li>
                ))}
              </ol>
            </section>
          )}

          <section className="av-agents-panel" aria-labelledby="av-agents-outbox">
            <div className="av-agents-section-head">
              <h2 id="av-agents-outbox">Outbound dispatches (simulated) ({caseOutbox.length})</h2>
              <p className="av-agents-meta">Simulated deliveries generated by autonomous L4 actions and human-approved L3 drafts. Nothing leaves this environment.</p>
            </div>
            {caseOutbox.length === 0 ? (
              <p>Nothing dispatched for this aircraft yet.</p>
            ) : (
              <ul className="av-agents-outbox-list">
                {caseOutbox.map(item => (
                  <li key={item.id} className="av-agents-outbox-row">
                    <span className="av-agents-chip">{item.channel}</span>
                    <span>
                      <strong>{item.summary}</strong>{' '}
                      <span className="av-agents-meta">authorised by {agentName(item.authorisedBy)} · {item.authorityBasis}</span>
                    </span>
                  </li>
                ))}
              </ul>
            )}
          </section>
        </div>
      )}

      <details className="av-agents-panel av-agents-details">
        <summary>Autonomy rules &amp; fleet overview</summary>
        <AutonomySummary agents={fleet.agents} />
        <FleetSummary aircraft={fleet.fleet ?? []} />
      </details>

      <details className="av-agents-panel av-agents-details">
        <summary>Behind the scenes</summary>
        <section aria-labelledby="av-agents-roster">
          <h2 id="av-agents-roster">Agent roster</h2>
          <ul className="av-agents-roster">
            {fleet.agents.map(agent => (
              <li key={agent.id} className="av-agents-card">
                <div className="av-agents-card-head">
                  <h3>{agent.name}</h3>
                  <AutonomyBadge
                    level={agent.autonomy}
                    approvalRoleLabel={agent.approvalRole ? roleLabel(agent.approvalRole) : null}
                  />
                </div>
                <p>{agent.owns}</p>
                <p className="av-agents-meta">Tools: {agent.tools.join(', ')}</p>
                <p className="av-agents-meta">Owned deterministic actions: {agent.actionKinds.join(', ') || 'none declared'}</p>
              </li>
            ))}
          </ul>
          <p className="av-agents-meta">{fleet.supervisor.name}: {fleet.supervisor.role}</p>
        </section>
        {!activeFlight && run && <>
          {supervisorCalls.length === 0 && (
            <section aria-labelledby="av-agents-supervisor-note">
              <h2 id="av-agents-supervisor-note">Supervisor step selection</h2>
              <p className="av-agents-meta">No model proposal was needed for this run; the API followed the fixed eligible-step rules.</p>
            </section>
          )}
          <RunTraceTimeline
            run={run}
            agents={fleet.agents}
            policyChecks={policyChecks}
            agentName={agentName}
            roleLabel={roleLabel}
          />
          <section aria-labelledby="av-agents-evidence">
            <h2 id="av-agents-evidence">Evidence and policy details</h2>
            <ul>
              {run.actions.map(action => <EvidenceId key={action.id} label={action.title} value={action.evidenceHash} />)}
              {run.recommendations.map(item => <EvidenceId key={item.id} label={item.title} value={item.evidenceHash} />)}
            </ul>
            {run.actions.map(action => <p key={action.id}>{action.title}: policy {action.policyOutcome}; action ID <code>{action.id}</code>; references {action.evidence.join(', ') || 'none supplied'}</p>)}
            {run.recommendations.map(item => <p key={item.id}>{item.title}: {item.severity}; recommendation ID <code>{item.id}</code>; references {item.evidence.join(', ') || 'none supplied'}</p>)}
            {run.findings.map(finding => <p key={finding.id}>{finding.rule} ({finding.id}): {finding.evidence.join(', ') || 'No evidence references supplied'}</p>)}
            {caseOutbox.map(item => <p key={item.id}>Outbox ID <code>{item.id}</code>; {item.kind} via {item.channel}; {item.authorityBasis}</p>)}
            {run.advisories.map(advisory => <p key={advisory.role}>{agentName(advisory.role)} references: {advisory.evidenceIds.join(', ') || 'none supplied'}</p>)}
            {run.advisories.flatMap(advisory => advisory.claims.map((claim, index) =>
              <p key={`${advisory.role}-${index}`}>{claim.statement}: {claim.evidenceIds.join(', ') || 'No evidence references supplied'}</p>))}
          </section>
          <PartnerCommunicationsList messages={run.partnerMessages} />
        </>}
      </details>
    </main>
  );
}
