import { useState } from 'react';
import type { AgentDefinition, AgentHandoff, AgentPolicyCheck, AgentRun, AgentStep, PartnerMessage } from './agentsApi';
import { AutonomyBadge, parsePolicyCheckStep, PolicyVerdictChip, policyVerdictSummary } from './AgentOutcomeLedger';

const TRACE_LABELS: Record<string, string> = {
  plan: 'Planned',
  'tool-call': 'Used tool',
  'policy-check': 'Policy check',
  action: 'Action',
  recommendation: 'Recommendation',
  observation: 'Observation',
  route: 'Routing',
  'approval-pause': 'Approval paused',
  'approval-complete': 'Approval completed',
  'approval-expired': 'Approval ended',
  'human-decision': 'Human decision',
  summary: 'Summary',
  error: 'Error',
};

type TraceFilter = 'all' | 'governance' | 'activity';

const GOVERNANCE_KINDS = new Set([
  'policy-check',
  'action',
  'approval-pause',
  'approval-complete',
  'approval-expired',
  'human-decision',
  'recommendation',
  'route',
]);

function stepTone(step: AgentStep, parsedCheck: AgentPolicyCheck | null, roleLabel: (role: string) => string): string {
  if (parsedCheck) return policyVerdictSummary(parsedCheck.outcome, parsedCheck.approvalRole, roleLabel).tone;
  switch (step.kind) {
    case 'action':
    case 'plan':
    case 'route':
      return 'guardrail';
    case 'approval-pause':
    case 'approval-complete':
    case 'human-decision':
    case 'recommendation':
      return 'waiting';
    case 'error':
      return 'danger';
    default:
      return 'muted';
  }
}

function partnerPerformativeTone(performative: string): string {
  switch (performative) {
    case 'propose': return 'done';
    case 'refuse': return 'danger';
    default: return 'muted';
  }
}

export type RunTraceTimelineProps = {
  run: AgentRun;
  agents: AgentDefinition[];
  policyChecks: AgentPolicyCheck[];
  agentName: (id: string) => string;
  roleLabel: (role: string) => string;
};

/** Structured chronological trace, policy-verdict summary, and handoff flow for Behind the scenes. */
export function RunTraceTimeline({ run, agents, policyChecks, agentName, roleLabel }: RunTraceTimelineProps) {
  const [filter, setFilter] = useState<TraceFilter>('all');

  const governanceCount = run.steps.filter(step => GOVERNANCE_KINDS.has(step.kind)).length;
  const activityCount = run.steps.length - governanceCount;
  const visibleSteps = run.steps.filter(step => {
    if (filter === 'governance') return GOVERNANCE_KINDS.has(step.kind);
    if (filter === 'activity') return !GOVERNANCE_KINDS.has(step.kind);
    return true;
  });

  const executedCount = policyChecks.filter(check => check.outcome === 'execute').length;
  const approvalCount = policyChecks.filter(check => check.outcome === 'approval-required').length;
  const blockedCount = policyChecks.filter(check => check.outcome === 'recommend-only' || check.outcome === 'forbidden').length;

  return (
    <section className="av-trace-section" aria-labelledby="av-agents-trace">
      <div className="av-trace-header">
        <div className="av-trace-title-group">
          <h2 id="av-agents-trace">Run trace</h2>
          <code className="av-trace-run-id">{run.runId}</code>
        </div>
        <div className="av-trace-filters" role="group" aria-label="Filter trace steps">
          <button type="button" aria-pressed={filter === 'all'} onClick={() => setFilter('all')}>
            All steps ({run.steps.length})
          </button>
          <button type="button" aria-pressed={filter === 'governance'} onClick={() => setFilter('governance')}>
            Policy &amp; decisions ({governanceCount})
          </button>
          <button type="button" aria-pressed={filter === 'activity'} onClick={() => setFilter('activity')}>
            Tools &amp; notes ({activityCount})
          </button>
        </div>
      </div>

      <p className="av-agents-meta">Original run summary (may not reflect later decisions): {run.outcome}</p>

      {policyChecks.length > 0 && (
        <div className="av-trace-summary-strip" aria-label="Policy verdict counts">
          <span className="av-agents-outcome-badge av-agents-tone-done">{executedCount} executed (L4)</span>
          <span className="av-agents-outcome-badge av-agents-tone-waiting">{approvalCount} waiting for approval (L3)</span>
          <span className="av-agents-outcome-badge av-agents-tone-guardrail">{blockedCount} blocked by policy (L2)</span>
        </div>
      )}

      {visibleSteps.length === 0 ? (
        <p className="av-agents-no-action">No trace steps match this filter.</p>
      ) : (
        <ol className="av-agents-trace">
          {visibleSteps.map(step => {
            const parsedCheck = parsePolicyCheckStep(step, agents);
            const tone = stepTone(step, parsedCheck, roleLabel);
            const label = TRACE_LABELS[step.kind] ?? `Other event: ${step.kind}`;
            return (
              <li key={step.sequence} className={`av-agents-trace-row av-trace-tone-${tone}`}>
                <span className={`av-trace-node av-trace-node-${tone}`} aria-hidden="true">
                  {step.sequence}
                </span>
                <div className="av-agents-trace-card">
                  <div className="av-agents-trace-top">
                    <div className="av-agents-trace-who">
                      <span className={`av-agents-chip av-trace-kind-${step.kind}`}>{label}</span>
                      <strong>{agentName(step.agentId)}</strong>
                      {parsedCheck && <code className="av-trace-action-code">{parsedCheck.actionKind}</code>}
                    </div>
                    {parsedCheck && (
                      <div className="av-agents-badges">
                        <AutonomyBadge level={parsedCheck.autonomy} compact />
                        <PolicyVerdictChip
                          outcome={parsedCheck.outcome}
                          approvalRole={parsedCheck.approvalRole}
                          roleLabel={roleLabel}
                        />
                      </div>
                    )}
                  </div>
                  <p className="av-agents-trace-body">
                    {parsedCheck ? parsedCheck.reason : step.summary}
                  </p>
                </div>
              </li>
            );
          })}
        </ol>
      )}

      {policyChecks.length > 0 && (
        <div className="av-trace-subblock">
          <h3>Policy checks</h3>
          <ol className="av-agents-policy-list">
            {policyChecks.map(check => {
              const verdict = policyVerdictSummary(check.outcome, check.approvalRole, roleLabel);
              return (
                <li key={check.sequence} className={`av-agents-policy-row av-trace-card-tone-${verdict.tone}`}>
                  <div className="av-agents-action-top">
                    <div className="av-agents-trace-who">
                      <AutonomyBadge level={check.autonomy} compact />
                      <strong>{agentName(check.agentId)}</strong>
                      <code className="av-trace-action-code">{check.actionKind}</code>
                    </div>
                    <PolicyVerdictChip
                      outcome={check.outcome}
                      approvalRole={check.approvalRole}
                      roleLabel={roleLabel}
                    />
                  </div>
                  <p className="av-agents-meta">{check.reason}</p>
                </li>
              );
            })}
          </ol>
        </div>
      )}

      {run.handoffs.length > 0 && (
        <div className="av-trace-subblock">
          <h3>Handoffs</h3>
          <ol className="av-agents-handoff-flow">
            {run.handoffs.map((handoff: AgentHandoff) => (
              <li key={handoff.sequence} className="av-agents-handoff-row">
                <div className="av-agents-handoff-route">
                  <span className="av-agents-chip">{agentName(handoff.from)}</span>
                  <span className="av-agents-handoff-arrow" aria-hidden="true">→</span>
                  <span className="av-agents-chip">{agentName(handoff.to)}</span>
                </div>
                <p className="av-agents-handoff-summary">{handoff.summary}</p>
              </li>
            ))}
          </ol>
        </div>
      )}
    </section>
  );
}

export function PartnerCommunicationsList({ messages }: { messages: PartnerMessage[] }) {
  if (messages.length === 0) return null;
  return (
    <section className="av-trace-subblock" aria-labelledby="av-agents-partners">
      <h2 id="av-agents-partners">Partner communications</h2>
      <ul className="av-agents-partner-list">
        {messages.map(message => {
          const tone = partnerPerformativeTone(message.performative);
          return (
            <li key={message.messageId} className={`av-agents-partner-row av-trace-card-tone-${tone}`}>
              <div className="av-agents-action-top">
                <div className="av-agents-trace-who">
                  <span className={`av-agents-outcome-badge av-agents-tone-${tone}`}>
                    {message.performative.replaceAll('-', ' ')}
                  </span>
                  <strong>{message.from}</strong>
                  <span className="av-agents-handoff-arrow" aria-hidden="true">→</span>
                  <strong>{message.to}</strong>
                </div>
              </div>
              <p className="av-agents-handoff-summary">{message.summary}</p>
            </li>
          );
        })}
      </ul>
    </section>
  );
}
