import { useState } from 'react';
import type { Session } from './api';
import { formatAmount, formatDate, PERSONAS, personaForRole, type StepId } from './model';
import { decideAction, decideRecommendation, type AgentAction, type AgentRecommendation, type AgentRun } from '../agents/agentsApi';

const roleLabel = (role: string) =>
  personaForRole(role)?.label ?? PERSONAS.find(persona => persona.id === role)?.label ?? role;

const actorLabel = (id: string) =>
  PERSONAS.find(persona => persona.id === id)?.label ?? roleLabel(id);

function routeCopy(route: string): { text: string; tone: 'hold' | 'neutral' } | null {
  if (route === 'transition-hold') return { text: 'Held: open sanctions alert', tone: 'hold' };
  if (route === 'screening-unavailable-hold') return { text: 'Held: screening unavailable', tone: 'hold' };
  if (route === 'transition-planning') return { text: 'Route: transition planning', tone: 'neutral' };
  return route ? { text: `Route: ${route}`, tone: 'neutral' } : null;
}

function actionStatusLabel(action: AgentAction): { text: string; tone: 'done' | 'waiting' | 'danger' | 'muted' } {
  const level = action.autonomy || (action.policyOutcome === 'execute' ? 'L4' : 'L3');
  switch (action.status) {
    case 'executed': return { text: `${level} · Executed automatically`, tone: 'done' };
    case 'approved': return { text: `${level} · Approved`, tone: 'done' };
    case 'rejected': return { text: `${level} · Rejected`, tone: 'danger' };
    case 'pending-approval': return { text: `${level} · Waiting for ${action.approvalRole ? roleLabel(action.approvalRole) : 'reviewer'}`, tone: 'waiting' };
    case 'expired': return { text: `${level} · Expired`, tone: 'muted' };
    default: return { text: `${level} · ${action.status}`, tone: 'muted' };
  }
}

/** Compact strip in the Case Cockpit summarizing the latest agent run's autonomy outcomes and route. */
export function CaseAgentSummaryStrip({ run, onOpenAgents }: {
  run: AgentRun;
  onOpenAgents?: () => void;
}) {
  const autoCount = run.actions.filter(action => action.status === 'executed').length;
  const pendingDrafts = run.actions.filter(action => action.status === 'pending-approval');
  const decidedCount = run.actions.filter(action => action.status === 'approved' || action.status === 'rejected').length
    + run.recommendations.filter(rec => rec.status !== 'pending').length;
  const pendingRecs = run.recommendations.filter(rec => rec.status === 'pending');
  const blockedCount = (run.policyChecks ?? []).filter(check => check.outcome === 'recommend-only' || check.outcome === 'forbidden').length;
  const draftOwners = [...new Set(pendingDrafts.map(action => action.approvalRole).filter((role): role is string => Boolean(role)))];
  const route = routeCopy(run.route);

  return (
    <section className="av-case-agent-strip" aria-label="Latest agent run summary">
      <div className="av-case-agent-strip-head">
        <div className="av-case-agent-strip-title">
          <strong>Latest agent checks</strong>
          {route && <span className={`av-gate-badge av-gate-badge-${route.tone}`}>{route.text}</span>}
          {run.approvalStatus === 'pending' && (
            <span className="av-gate-badge av-gate-badge-waiting">Paused for approval</span>
          )}
        </div>
        {onOpenAgents && (
          <button type="button" className="av-link-button" onClick={onOpenAgents}>
            Open full Agents view
          </button>
        )}
      </div>

      <dl className="av-case-agent-counts" aria-label="Case agent run counters">
        <div className="av-case-agent-count av-case-agent-count-l4">
          <dt>L4 automatic</dt>
          <dd>{autoCount}</dd>
        </div>
        <div className="av-case-agent-count av-case-agent-count-l3">
          <dt>L3 waiting{draftOwners.length > 0 ? ` (${draftOwners.map(roleLabel).join(', ')})` : ''}</dt>
          <dd>{pendingDrafts.length}</dd>
        </div>
        <div className="av-case-agent-count av-case-agent-count-decided">
          <dt>Human decided</dt>
          <dd>{decidedCount}</dd>
        </div>
        <div className="av-case-agent-count av-case-agent-count-l2">
          <dt>L2 recommendations{blockedCount > 0 ? ` · ${blockedCount} blocked` : ''}</dt>
          <dd>{pendingRecs.length}</dd>
        </div>
      </dl>
    </section>
  );
}

function InlineDraftDecision({
  action,
  runId,
  session,
  onChanged,
  onSwitchPersona,
}: {
  action: AgentAction;
  runId: string;
  session: Session;
  onChanged: () => Promise<void> | void;
  onSwitchPersona?: (userId: string) => void;
}) {
  const [reason, setReason] = useState('');
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const allowed = action.approvalRole === session.role;
  const targetPersona = action.approvalRole ? personaForRole(action.approvalRole) : undefined;

  if (!allowed) {
    return (
      <div className="av-gate-agent-gate">
        <p className="av-muted">
          Needs {action.approvalRole ? roleLabel(action.approvalRole) : 'an authorized reviewer'} to approve or reject this draft.
        </p>
        {onSwitchPersona && targetPersona && (
          <button type="button" className="av-button av-button-secondary av-button-small" onClick={() => onSwitchPersona(targetPersona.id)}>
            Switch to {targetPersona.label}
          </button>
        )}
      </div>
    );
  }

  async function submit(decision: 'approve' | 'reject') {
    setBusy(true);
    setError(null);
    try {
      await decideAction(action.caseId, action.id, runId, session.csrfToken, decision, reason.trim(), action.evidenceHash);
      setReason('');
      await onChanged();
    } catch (caught) {
      setError(caught instanceof Error ? caught.message : 'The draft decision could not be recorded.');
    } finally {
      setBusy(false);
    }
  }

  return (
    <div className="av-gate-agent-form">
      <label className="av-field">
        <span>Reason for agent draft decision</span>
        <textarea
          aria-label={`Reason for agent draft ${action.title}`}
          rows={2}
          maxLength={2000}
          value={reason}
          onChange={event => setReason(event.target.value)}
        />
      </label>
      <div className="av-gate-agent-buttons">
        <button type="button" className="av-button av-button-primary av-button-small" disabled={busy || reason.trim().length === 0} onClick={() => void submit('approve')}>
          Approve draft
        </button>
        <button type="button" className="av-button av-button-secondary av-button-small" disabled={busy || reason.trim().length === 0} onClick={() => void submit('reject')}>
          Reject draft
        </button>
      </div>
      {error && <p role="alert" className="av-notice av-notice-alert">{error}</p>}
    </div>
  );
}

function DraftActionCard({
  action,
  runId,
  session,
  onChanged,
  onSwitchPersona,
}: {
  action: AgentAction;
  runId: string;
  session: Session;
  onChanged: () => Promise<void> | void;
  onSwitchPersona?: (userId: string) => void;
}) {
  const status = actionStatusLabel(action);
  const formattedAmount = action.amount !== null ? formatAmount(action.amount, action.currency) : null;
  const showAmount = formattedAmount !== null && !action.title.includes(formattedAmount);
  return (
    <article className="av-gate-agent-item">
      <div className="av-gate-agent-item-head">
        <strong>
          {action.title}
          {showAmount && <> · {formattedAmount}</>}
        </strong>
        <span className={`av-gate-badge av-gate-badge-${status.tone}`}>{status.text}</span>
      </div>
      {action.body && <p>{action.body}</p>}
      {action.caveats.map(caveat => <p key={caveat} className="av-gate-agent-caveat">{caveat}</p>)}
      {action.status === 'pending-approval' ? (
        <InlineDraftDecision
          action={action}
          runId={runId}
          session={session}
          onChanged={onChanged}
          onSwitchPersona={onSwitchPersona}
        />
      ) : (
        <p className="av-muted">
          {action.status === 'approved' && (
            <>Approved by {action.decidedBy ? actorLabel(action.decidedBy) : 'reviewer'}{action.decisionReason ? `: "${action.decisionReason}"` : ''}.{action.outboxId ? ' Queued in simulated outbox.' : ''}</>
          )}
          {action.status === 'rejected' && (
            <>Rejected by {action.decidedBy ? actorLabel(action.decidedBy) : 'reviewer'}{action.decisionReason ? `: "${action.decisionReason}"` : ''}. Not dispatched.</>
          )}
          {action.status === 'expired' && 'Draft expired when the approval pause ended. Re-run agents to draft again.'}
          {action.status === 'executed' && 'Executed autonomously under L4 policy.'}
        </p>
      )}
    </article>
  );
}

function InlineSlotDecision({
  item,
  runId,
  session,
  onChanged,
  onSwitchPersona,
}: {
  item: AgentRecommendation;
  runId: string;
  session: Session;
  onChanged: () => Promise<void> | void;
  onSwitchPersona?: (userId: string) => void;
}) {
  const [optionId, setOptionId] = useState('');
  const [reason, setReason] = useState('');
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const allowed = item.deciders.includes(session.role);
  const switchTargets = item.deciders
    .map(role => personaForRole(role))
    .filter((persona): persona is NonNullable<typeof persona> => Boolean(persona))
    .filter((persona, index, all) => all.findIndex(other => other.id === persona.id) === index);

  if (!allowed) {
    return (
      <div className="av-gate-agent-gate">
        <p className="av-muted">Decided by {item.deciders.map(roleLabel).join(' or ')}.</p>
        {onSwitchPersona && switchTargets.length > 0 && (
          <div className="av-gate-agent-buttons">
            {switchTargets.map(persona => (
              <button key={persona.id} type="button" className="av-button av-button-secondary av-button-small" onClick={() => onSwitchPersona(persona.id)}>
                Switch to {persona.label}
              </button>
            ))}
          </div>
        )}
      </div>
    );
  }

  async function submit(decision: 'accept' | 'decline') {
    setBusy(true);
    setError(null);
    try {
      await decideRecommendation(
        item.caseId,
        item.id,
        session.csrfToken,
        decision,
        reason.trim(),
        item.evidenceHash,
        decision === 'accept' ? optionId : undefined,
        runId,
      );
      setReason('');
      setOptionId('');
      await onChanged();
    } catch (caught) {
      setError(caught instanceof Error ? caught.message : 'The slot choice could not be recorded.');
    } finally {
      setBusy(false);
    }
  }

  return (
    <div className="av-gate-agent-form">
      <p className="av-muted">Recording a choice does not place a hold, book a slot, or send a partner message.</p>
      <fieldset className="av-gate-slot-options">
        <legend>Choose an offered slot</legend>
        {(item.slotOptions ?? []).map(option => (
          <label key={option.id} className="av-gate-slot-option">
            <input
              type="radio"
              name={`gate-slot-${item.id}`}
              value={option.id}
              checked={optionId === option.id}
              onChange={() => setOptionId(option.id)}
            />
            <span>
              {option.recommended ? 'Recommended: ' : 'Alternative: '}
              {option.slotId}, {option.partnerName}, {formatDate(option.start)}, {formatAmount(option.estimatedCost, option.currency)} (estimate)
            </span>
          </label>
        ))}
      </fieldset>
      <label className="av-field">
        <span>Reason for slot decision</span>
        <textarea
          aria-label={`Reason for slot choice ${item.title}`}
          rows={2}
          maxLength={2000}
          value={reason}
          onChange={event => setReason(event.target.value)}
        />
      </label>
      <div className="av-gate-agent-buttons">
        <button type="button" className="av-button av-button-primary av-button-small" disabled={busy || !reason.trim() || !optionId} onClick={() => void submit('accept')}>
          Record slot choice
        </button>
        <button type="button" className="av-button av-button-secondary av-button-small" disabled={busy || !reason.trim()} onClick={() => void submit('decline')}>
          Decline all slots
        </button>
      </div>
      {error && <p role="alert" className="av-notice av-notice-alert">{error}</p>}
    </div>
  );
}

/** Surfacing gate-aligned agent actions, inline L3 draft approvals, and readiness holds inside Journey gates. */
export function GateAgentSection({
  gateId,
  run,
  session,
  onChanged,
  onOpenAgents,
  onSwitchPersona,
}: {
  gateId: StepId;
  run: AgentRun | null | undefined;
  session: Session;
  onChanged: () => Promise<void> | void;
  onOpenAgents?: () => void;
  onSwitchPersona?: (userId: string) => void;
}) {
  if (!run) return null;

  if (gateId === 'technical') {
    const recordsSummary = run.agents.find(agent => agent.agentId === 'records-digitisation');
    const recordsActions = run.actions.filter(action => action.agentId === 'records-digitisation');
    const keyFindings = run.findings.filter(
      finding => finding.agentId === 'records-digitisation' && (finding.severity === 'blocking' || finding.rule === 'SEC-06'),
    );
    if (!recordsSummary && recordsActions.length === 0 && keyFindings.length === 0) return null;

    return (
      <section className="av-gate-agent" aria-label="Agent checks for technical review">
        <div className="av-gate-agent-head">
          <div>
            <h3>Records Digitisation Agent</h3>
            <p className="av-muted">L4 bounded records administration; airworthiness acceptance remains a Technical reviewer decision.</p>
          </div>
          <span className="av-gate-badge av-gate-badge-l4">L4 · Autonomous</span>
        </div>
        {recordsSummary && <p className="av-gate-agent-headline">{recordsSummary.headline}</p>}
        {recordsActions.length > 0 && (
          <ul className="av-gate-agent-list">
            {recordsActions.map(action => (
              <li key={action.id}>
                <strong>{action.title}</strong>{' '}
                <span className="av-gate-badge av-gate-badge-done">L4 · Executed automatically</span>
                {action.body && <span className="av-muted"> — {action.body}</span>}
              </li>
            ))}
          </ul>
        )}
        {keyFindings.length > 0 && (
          <ul className="av-gate-agent-list">
            {keyFindings.map(finding => (
              <li key={finding.id}>
                <span className={`av-gate-badge ${finding.rule === 'SEC-06' ? 'av-gate-badge-l4' : 'av-gate-badge-danger'}`}>
                  {finding.rule === 'SEC-06' ? 'Security guardrail' : 'Blocking'}
                </span>{' '}
                <code>{finding.rule}</code> {finding.summary}
              </li>
            ))}
          </ul>
        )}
      </section>
    );
  }

  if (gateId === 'finance') {
    const summary = run.agents.find(agent => agent.agentId === 'utilisation-reserves');
    const actions = run.actions.filter(action => action.agentId === 'utilisation-reserves');
    const creditRecs = run.recommendations.filter(rec => rec.agentId === 'credit-sanctions-monitoring');
    if (!summary && actions.length === 0 && creditRecs.length === 0) return null;

    return (
      <section className="av-gate-agent" aria-label="Agent drafts for finance">
        <div className="av-gate-agent-head">
          <div>
            <h3>Utilisation &amp; Reserves Agent drafts</h3>
            <p className="av-muted">Approving an L3 invoice draft queues a simulated dispatch; Gate 4 reserve approval remains a separate audit record.</p>
          </div>
          <span className="av-gate-badge av-gate-badge-waiting">L3 · Human approval</span>
        </div>
        {actions.length === 0 && summary && <p className="av-gate-agent-headline">{summary.headline}</p>}
        {actions.map(action => (
          <DraftActionCard
            key={action.id}
            action={action}
            runId={run.runId}
            session={session}
            onChanged={onChanged}
            onSwitchPersona={onSwitchPersona}
          />
        ))}
        {creditRecs.length > 0 && (
          <p className="av-muted">
            Credit &amp; Sanctions Monitoring ({creditRecs[0].autonomy || 'L2'}): {creditRecs[0].title} ({creditRecs[0].status}).
            {onOpenAgents && <> <button type="button" className="av-link-button" onClick={onOpenAgents}>Review in Agents</button></>}
          </p>
        )}
      </section>
    );
  }

  if (gateId === 'legal') {
    const summary = run.agents.find(agent => agent.agentId === 'contract-compliance');
    const actions = run.actions.filter(action => action.agentId === 'contract-compliance');
    if (!summary && actions.length === 0) return null;

    return (
      <section className="av-gate-agent" aria-label="Agent notice drafts for legal">
        <div className="av-gate-agent-head">
          <div>
            <h3>Contract Compliance Agent notice drafts</h3>
            <p className="av-muted">Approving an L3 notice draft queues a simulated notice dispatch; Gate 5 Legal sign-off remains a separate audit record.</p>
          </div>
          <span className="av-gate-badge av-gate-badge-waiting">L3 · Human approval</span>
        </div>
        {actions.length === 0 && summary && <p className="av-gate-agent-headline">{summary.headline}</p>}
        {actions.map(action => (
          <DraftActionCard
            key={action.id}
            action={action}
            runId={run.runId}
            session={session}
            onChanged={onChanged}
            onSwitchPersona={onSwitchPersona}
          />
        ))}
      </section>
    );
  }

  if (gateId === 'release') {
    const pendingDrafts = run.actions.filter(action => action.status === 'pending-approval');
    const transitionRecs = run.recommendations.filter(rec => rec.agentId === 'transition-planning');
    const route = routeCopy(run.route);
    const isHold = route?.tone === 'hold';

    return (
      <section className="av-gate-agent" aria-label="Agent readiness summary">
        <div className="av-gate-agent-head">
          <div>
            <h3>Agent readiness summary</h3>
            <p className="av-muted">Live status from the latest agent run for this aircraft. Release sign-off still requires all passed journey gates.</p>
          </div>
          {onOpenAgents && (
            <button type="button" className="av-link-button" onClick={onOpenAgents}>Open Agents view</button>
          )}
        </div>
        <ul className="av-gate-agent-list">
          {isHold && route && (
            <li>
              <span className="av-gate-badge av-gate-badge-hold">{route.text}</span>{' '}
              Transition partner planning is held until compliance resolves screening.
            </li>
          )}
          <li>
            <span className={`av-gate-badge ${pendingDrafts.length > 0 ? 'av-gate-badge-waiting' : 'av-gate-badge-done'}`}>
              {pendingDrafts.length > 0 ? `${pendingDrafts.length} L3 draft${pendingDrafts.length === 1 ? '' : 's'} waiting` : 'All L3 drafts decided'}
            </span>{' '}
            {pendingDrafts.length > 0
              ? `Pending approval from ${[...new Set(pendingDrafts.map(a => a.approvalRole ? roleLabel(a.approvalRole) : 'reviewer'))].join(', ')}.`
              : 'No pending L3 agent drafts remain.'}
          </li>
          {transitionRecs.map(rec => {
            const slot = rec.selectedOptionId
              ? rec.slotOptions?.find(option => option.id === rec.selectedOptionId)?.slotId
              : null;
            const hasInlineSlotForm = rec.status === 'pending' && rec.kind === 'transition-plan' && (rec.slotOptions?.length ?? 0) > 0;
            return (
              <li key={rec.id} className={hasInlineSlotForm ? 'av-gate-agent-item' : undefined}>
                <div className={hasInlineSlotForm ? 'av-gate-agent-item-head' : undefined}>
                  <span className={`av-gate-badge ${rec.status === 'pending' ? 'av-gate-badge-neutral' : 'av-gate-badge-done'}`}>
                    {rec.autonomy || 'L2'} · {rec.status === 'pending' ? 'Awaiting choice' : rec.status}
                  </span>{' '}
                  <strong>{rec.title}</strong>
                </div>
                {hasInlineSlotForm ? (
                  <>
                    <p>{rec.rationale}</p>
                    <InlineSlotDecision
                      item={rec}
                      runId={run.runId}
                      session={session}
                      onChanged={onChanged}
                      onSwitchPersona={onSwitchPersona}
                    />
                  </>
                ) : (
                  <>
                    {rec.decidedBy && (
                      <span className="av-muted">
                        {' '}— {actorLabel(rec.decidedBy)}{rec.decisionReason ? `: "${rec.decisionReason}"` : ''}
                      </span>
                    )}
                    {slot ? ` (Selected slot ${slot}; no hold sent)` : ''}
                  </>
                )}
              </li>
            );
          })}
        </ul>
      </section>
    );
  }

  return null;
}
