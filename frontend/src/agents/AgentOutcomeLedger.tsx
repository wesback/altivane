import { formatAmount } from '../journey/model';
import type {
  AgentAction, AgentAdvisory, AgentDefinition, AgentFinding, AgentHandoff, AgentPolicyCheck,
  AgentRecommendation, AgentRun, AgentStep, OutboxItem,
} from './agentsApi';

export const STATUS_LABELS: Record<string, string> = {
  attention: 'Needs attention',
  blocked: 'Blocked',
  clear: 'Clear',
  escalated: 'Escalated',
  failed: 'Failed',
  'on-hold': 'On hold',
  'awaiting-approval': 'Waiting for approval',
  recommended: 'Recommendation ready',
  'pending-approval': 'Waiting for approval',
  pending: 'Awaiting decision',
  executed: 'Completed automatically',
  approved: 'Approved',
  rejected: 'Rejected',
  'not-required': 'Not required',
  expired: 'Expired',
  accepted: 'Accepted',
  declined: 'Declined',
  supported: 'Evidence supported',
  uncertain: 'Uncertain',
  'insufficient-evidence': 'Insufficient evidence',
};

const STATUS_ICONS: Record<string, string> = {
  clear: '✓',
  executed: '✓',
  approved: '✓',
  accepted: '✓',
  attention: '!',
  'awaiting-approval': '◷',
  'pending-approval': '◷',
  pending: '◷',
  recommended: '★',
  'on-hold': '⏸',
  escalated: '⚠',
  failed: '✕',
  blocked: '⊘',
  rejected: '✕',
  declined: '✕',
  expired: '⊘',
};

const ACTION_KIND_LABELS: Record<string, string> = {
  'records.publish-register': 'Publish records register',
  'records.request-missing': 'Request missing records',
  'records.retry-processing': 'Retry document extraction',
  'invoice.issue': 'Issue maintenance reserve invoice',
  'notice.send': 'Send lease notice',
  'mro.book-slot': 'Book MRO slot',
  'ferry.book': 'Book ferry flight',
  'counterparty.restrict': 'Restrict counterparty',
};

const SEVERITY_LABELS: Record<string, string> = {
  blocking: 'Blocking',
  critical: 'Critical',
  warning: 'Warning',
  pass: 'Passed',
};

const ADVICE_STATE: Record<string, string> = {
  'not-requested': 'Not requested for this run.',
  'not-configured': 'AI not configured.',
  'limit-reached': 'AI limit reached.',
  unavailable: 'AI unavailable.',
  filtered: 'Filtered by content safety; no advice shown.',
  rejected: 'Rejected: the advice failed validation.',
  stale: 'Stale: the evidence changed before the advice arrived.',
};

const AGREEMENT: Record<string, string> = {
  agrees: 'Agrees with the rules',
  differs: 'Differs from the rules: review both',
  'not-compared': 'Not compared with the rules',
};

export const stateLabel = (value: string) => STATUS_LABELS[value] ?? `Unknown status: ${value}`;
export const statusIcon = (value: string) => STATUS_ICONS[value] ?? '•';
export const actionKindLabel = (kind: string) => ACTION_KIND_LABELS[kind] ?? kind;

export function autonomyShortLabel(level: string | null | undefined, approvalRoleLabel?: string | null): string {
  switch (level) {
    case 'L4': return 'L4 · Acts';
    case 'L3': return approvalRoleLabel ? `L3 · Acts after approval by ${approvalRoleLabel}` : 'L3 · Acts after approval';
    case 'L2': return 'L2 · Recommends';
    default: return level ? `${level}` : 'Policy rule';
  }
}

export function AutonomyIcon({ level }: { level: string | null | undefined }) {
  switch (level) {
    case 'L4':
      return (
        <svg className="av-agents-badge-icon" viewBox="0 0 16 16" width="12" height="12" fill="none" aria-hidden="true">
          <path d="M3 8h8M8 4l4 4-4 4" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" strokeLinejoin="round" />
        </svg>
      );
    case 'L3':
      return (
        <svg className="av-agents-badge-icon" viewBox="0 0 16 16" width="12" height="12" fill="none" aria-hidden="true">
          <rect x="3" y="6" width="10" height="7" rx="1.5" stroke="currentColor" strokeWidth="1.5" />
          <path d="M5.5 6V4.5a2.5 2.5 0 0 1 5 0V6M8 8.5v2" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" />
        </svg>
      );
    case 'L2':
      return (
        <svg className="av-agents-badge-icon" viewBox="0 0 16 16" width="12" height="12" fill="none" aria-hidden="true">
          <rect x="2.5" y="3" width="11" height="10" rx="2" stroke="currentColor" strokeWidth="1.5" />
          <path d="M5 6.5h6M5 9.5h4" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" />
        </svg>
      );
    default:
      return (
        <svg className="av-agents-badge-icon" viewBox="0 0 16 16" width="12" height="12" fill="none" aria-hidden="true">
          <path d="M8 3l5 5-5 5-5-5z" stroke="currentColor" strokeWidth="1.5" strokeLinejoin="round" />
        </svg>
      );
  }
}

export function AutonomyBadge({
  level,
  approvalRoleLabel,
  compact = false,
}: {
  level: string | null | undefined;
  approvalRoleLabel?: string | null;
  compact?: boolean;
}) {
  const key = autonomyCssKey(level);
  const label = compact ? (level || 'Policy') : autonomyShortLabel(level, approvalRoleLabel);
  return (
    <span className={`av-agents-level av-agents-level-${key}`}>
      <AutonomyIcon level={level} />
      <span>{label}</span>
    </span>
  );
}

export function autonomyCssKey(level: string | null | undefined): 'L4' | 'L3' | 'L2' | 'other' {
  if (level === 'L4' || level === 'L3' || level === 'L2') return level;
  return 'other';
}

export function parsePolicyCheckStep(step: AgentStep, definitions: AgentDefinition[]): AgentPolicyCheck | null {
  if (step.kind !== 'policy-check') return null;
  const match = /^([^:]+):\s*([^.]+)\.\s*(.*)$/.exec(step.summary);
  if (!match) return null;
  const actionKind = match[1].trim();
  const outcome = match[2].trim();
  const reason = match[3].trim();
  const definition = definitions.find(agent => agent.id === step.agentId);
  return {
    sequence: step.sequence,
    agentId: step.agentId,
    autonomy: definition?.autonomy ?? '',
    actionKind,
    actionTitle: actionKindLabel(actionKind),
    outcome,
    approvalRole: definition?.approvalRole ?? null,
    reason,
  };
}

export function policyVerdictSummary(
  outcome: string,
  approvalRole: string | null | undefined,
  roleLabel: (role: string) => string,
): { label: string; tone: 'done' | 'waiting' | 'guardrail' | 'danger' | 'muted'; icon: 'check' | 'clock' | 'block' | 'cross' | 'dot' } {
  switch (outcome) {
    case 'execute':
      return { label: 'Executed', tone: 'done', icon: 'check' };
    case 'approval-required':
      return {
        label: approvalRole ? `Waiting for ${roleLabel(approvalRole)}` : 'Waiting for reviewer',
        tone: 'waiting',
        icon: 'clock',
      };
    case 'recommend-only':
      return { label: 'Blocked: recommend-only', tone: 'guardrail', icon: 'block' };
    case 'forbidden':
      return { label: 'Blocked: forbidden', tone: 'danger', icon: 'cross' };
    default:
      return { label: outcome, tone: 'muted', icon: 'dot' };
  }
}

export function PolicyVerdictChip({
  outcome,
  approvalRole,
  roleLabel,
}: {
  outcome: string;
  approvalRole?: string | null;
  roleLabel: (role: string) => string;
}) {
  const verdict = policyVerdictSummary(outcome, approvalRole, roleLabel);
  return (
    <span className={`av-agents-outcome-badge av-agents-verdict-chip av-agents-tone-${verdict.tone}`}>
      <svg className="av-agents-badge-icon" viewBox="0 0 16 16" width="12" height="12" fill="none" aria-hidden="true">
        {verdict.icon === 'check' && (
          <path d="M3 8l3 3.5L13 4.5" stroke="currentColor" strokeWidth="1.6" strokeLinecap="round" strokeLinejoin="round" />
        )}
        {verdict.icon === 'clock' && (
          <>
            <circle cx="8" cy="8" r="5" stroke="currentColor" strokeWidth="1.5" />
            <path d="M8 4.5V8h3" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" strokeLinejoin="round" />
          </>
        )}
        {verdict.icon === 'block' && (
          <>
            <circle cx="8" cy="8" r="5" stroke="currentColor" strokeWidth="1.5" />
            <path d="M4.5 4.5l7 7" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" />
          </>
        )}
        {verdict.icon === 'cross' && (
          <path d="M4 4l8 8M12 4l-8 8" stroke="currentColor" strokeWidth="1.6" strokeLinecap="round" />
        )}
        {verdict.icon === 'dot' && <path d="M8 4l4 4-4 4-4-4z" fill="currentColor" />}
      </svg>
      <span>{verdict.label}</span>
    </span>
  );
}

export function extractPolicyChecks(run: AgentRun, definitions: AgentDefinition[]): AgentPolicyCheck[] {
  if (run.policyChecks && run.policyChecks.length > 0) return run.policyChecks;
  // Fallback for fixtures or older payloads that only carry policy-check trace steps.
  const parsed: AgentPolicyCheck[] = [];
  for (const step of run.steps) {
    const check = parsePolicyCheckStep(step, definitions);
    if (check) parsed.push(check);
  }
  return parsed;
}

function AiAdvice({ advisory, agentName }: { advisory: AgentAdvisory | undefined; agentName: string }) {
  const headingId = `av-agents-ai-${advisory?.role ?? agentName.replace(/\W+/g, '-').toLowerCase()}`;
  return (
    <section className="av-agents-ai" aria-labelledby={headingId}>
      <h4 id={headingId}>
        AI advice {advisory?.status === 'validated' && <span className="av-agents-ai-label">AI-generated · validated · advisory</span>}
      </h4>
      {!advisory || advisory.status !== 'validated'
        ? <p className="av-agents-meta">{advisory ? ADVICE_STATE[advisory.status] ?? `AI ${advisory.status}.` : 'No AI advice was reported for this role.'}</p>
        : (
          <>
            <p><span className={`av-agents-chip av-agents-agree-${advisory.agreement}`}>{AGREEMENT[advisory.agreement] ?? advisory.agreement}</span></p>
            <ul>
              {advisory.claims.map(claim => (
                <li key={claim.statement}>
                  {claim.statement}{' '}
                  <span className="av-agents-meta">({stateLabel(claim.status)}; {claim.evidenceIds.length} evidence reference{claim.evidenceIds.length === 1 ? '' : 's'})</span>
                </li>
              ))}
            </ul>
            {advisory.agentVersion && <p className="av-agents-meta">Agent version {advisory.agentVersion}</p>}
          </>
        )}
    </section>
  );
}

function actionOutcomeSummary(
  action: AgentAction,
  autonomy: string,
  agentName: (id: string) => string,
  roleLabel: (role: string) => string,
): { badge: string; tone: string; actor: string } {
  switch (action.status) {
    case 'executed':
      return {
        badge: `${autonomy} · Executed automatically`,
        tone: 'done',
        actor: `Executed autonomously by ${agentName(action.agentId)} under policy.`,
      };
    case 'approved':
      return {
        badge: `${autonomy} · Approved by human`,
        tone: 'done',
        actor: `Approved by ${action.decidedBy ? agentName(action.decidedBy) : roleLabel(action.approvalRole ?? '')}.`,
      };
    case 'rejected':
      return {
        badge: `${autonomy} · Rejected by human`,
        tone: 'danger',
        actor: `Rejected by ${action.decidedBy ? agentName(action.decidedBy) : roleLabel(action.approvalRole ?? '')}; not dispatched.`,
      };
    case 'pending-approval':
      return {
        badge: `${autonomy} · Paused for ${action.approvalRole ? roleLabel(action.approvalRole) : 'reviewer'}`,
        tone: 'waiting',
        actor: `Draft waiting for ${action.approvalRole ? roleLabel(action.approvalRole) : 'an authorized reviewer'} before simulated dispatch.`,
      };
    case 'expired':
      return {
        badge: `${autonomy} · Expired (not sent)`,
        tone: 'muted',
        actor: 'Approval pause ended before a decision; re-run the case to draft again.',
      };
    default:
      return {
        badge: `${autonomy} · ${stateLabel(action.status)}`,
        tone: 'muted',
        actor: action.decidedBy ? `Recorded by ${agentName(action.decidedBy)}.` : `Recorded by ${agentName(action.agentId)}.`,
      };
  }
}

function renderFindingSeverity(finding: AgentFinding): { label: string; tone: string } {
  if (finding.rule === 'SEC-06') return { label: 'Security guardrail', tone: 'guardrail' };
  const label = SEVERITY_LABELS[finding.severity] ?? finding.severity;
  const tone = finding.severity === 'blocking' || finding.severity === 'critical'
    ? 'danger'
    : finding.severity === 'warning' ? 'waiting' : 'done';
  return { label, tone };
}

export type AgentOutcomeLedgerProps = {
  run: AgentRun;
  definitions: AgentDefinition[];
  policyChecks: AgentPolicyCheck[];
  outbox: OutboxItem[];
  agentName: (id: string) => string;
  roleLabel: (role: string) => string;
};

/** Unified per-specialist view connecting applied autonomy, actions, policy blocks, outcomes, dispatches and findings. */
export function AgentOutcomeLedger({
  run,
  definitions,
  policyChecks,
  outbox,
  agentName,
  roleLabel,
}: AgentOutcomeLedgerProps) {
  const defById = new Map(definitions.map(agent => [agent.id, agent]));
  const outboxById = new Map(outbox.map(item => [item.id, item]));
  const showAiPerCard = run.aiStatus !== 'not-requested' && run.aiStatus !== 'not-configured';

  const summaryIds = new Set(run.agents.map(agent => agent.agentId));
  const extraAgentIds = [
    ...run.actions.map(action => action.agentId),
    ...run.recommendations.map(rec => rec.agentId),
    ...run.findings.map(finding => finding.agentId),
  ].filter((id, index, all) => !summaryIds.has(id) && all.indexOf(id) === index);

  const entries = [
    ...run.agents,
    ...extraAgentIds.map(agentId => ({
      agentId,
      name: agentName(agentId),
      autonomy: defById.get(agentId)?.autonomy ?? '',
      status: 'attention',
      headline: 'Activity recorded during this run.',
    })),
  ];

  return (
    <section className="av-agents-panel" aria-labelledby="av-agents-ledger-title">
      <div className="av-agents-section-head">
        <h2 id="av-agents-ledger-title">Specialist actions &amp; outcomes</h2>
        <p className="av-agents-meta">
          Each specialist shows the autonomy level applied, every action executed, paused or stopped by policy, the outcome, and key findings.
        </p>
      </div>

      <ul className="av-agents-ledger" aria-label="Specialist activity and outcomes">
        {entries.map(agent => {
          const definition = defById.get(agent.agentId);
          const autonomy = agent.autonomy || definition?.autonomy || '';
          const levelKey = autonomyCssKey(autonomy);
          const actions = run.actions.filter(action => action.agentId === agent.agentId);
          const recommendations = run.recommendations.filter(rec => rec.agentId === agent.agentId);
          const blockedChecks = policyChecks.filter(
            check => check.agentId === agent.agentId && (check.outcome === 'recommend-only' || check.outcome === 'forbidden'),
          );
          const findings = run.findings.filter(finding => finding.agentId === agent.agentId);
          const handoffs: AgentHandoff[] = run.handoffs.filter(handoff => handoff.from === agent.agentId);
          const advisory = run.advisories?.find(item => item.role === agent.agentId);
          const shouldRenderAi = advisory?.status === 'validated' || showAiPerCard;
          const hasActivity = actions.length > 0 || blockedChecks.length > 0 || recommendations.length > 0;

          return (
            <li key={agent.agentId} className={`av-agents-specialist-card av-agents-specialist-${levelKey}`}>
              <div className="av-agents-specialist-head">
                <div className="av-agents-specialist-title">
                  <h3 className="av-agents-rule-head">
                    {agent.name}{' '}
                    <span className="av-agents-rule-label">Rule result</span>
                  </h3>
                  <div className="av-agents-badges">
                    <AutonomyBadge
                      level={autonomy}
                      approvalRoleLabel={definition?.approvalRole ? roleLabel(definition.approvalRole) : null}
                    />
                    <span className={`av-agents-status-pill av-agents-status-${agent.status}`}>
                      <span aria-hidden="true">{statusIcon(agent.status)}</span> {stateLabel(agent.status)}
                    </span>
                  </div>
                </div>
                <p className="av-agents-headline">{agent.headline}</p>
              </div>

              <div className="av-agents-activity">
                <h4>Actions &amp; autonomy outcomes</h4>
                {!hasActivity ? (
                  <p className="av-agents-no-action">
                    No action taken — checks completed under {autonomyShortLabel(autonomy)} with nothing to execute, draft, or escalate.
                  </p>
                ) : (
                  <ul className="av-agents-action-rows">
                    {actions.map(action => {
                      const appliedLevel = action.autonomy || autonomy || 'Policy';
                      const outcome = actionOutcomeSummary(action, appliedLevel, agentName, roleLabel);
                      const dispatch = action.outboxId ? outboxById.get(action.outboxId) : undefined;
                      const formattedAmount = action.amount !== null ? formatAmount(action.amount, action.currency) : null;
                      const showAmount = formattedAmount !== null && !action.title.includes(formattedAmount);
                      return (
                        <li key={action.id} className={`av-agents-action-row av-agents-tone-${outcome.tone}`}>
                          <div className="av-agents-action-top">
                            <strong>
                              {action.title}
                              {showAmount && <span className="av-agents-amount"> · {formattedAmount}</span>}
                            </strong>
                            <span className={`av-agents-outcome-badge av-agents-tone-${outcome.tone}`}>{outcome.badge}</span>
                          </div>
                          {action.body && <p className="av-agents-action-body">{action.body}</p>}
                          <p className="av-agents-meta">{outcome.actor}</p>
                          {action.decisionReason && (
                            <p className="av-agents-decision-note"><strong>Decision reason:</strong> {action.decisionReason}</p>
                          )}
                          {action.status !== 'pending-approval' && action.caveats.map(caveat => (
                            <p key={caveat} className="av-agents-caveat">{caveat}</p>
                          ))}
                          {dispatch && (
                            <p className="av-agents-dispatch-receipt">
                              <strong>Simulated dispatch ({dispatch.channel}):</strong> {dispatch.summary}{' '}
                              <span className="av-agents-meta">· {dispatch.authorityBasis}</span>
                            </p>
                          )}
                        </li>
                      );
                    })}

                    {blockedChecks.map(check => (
                      <li key={`policy-${check.sequence}`} className="av-agents-action-row av-agents-tone-guardrail">
                        <div className="av-agents-action-top">
                          <strong>{check.actionTitle || actionKindLabel(check.actionKind)}</strong>
                          <span className="av-agents-outcome-badge av-agents-tone-guardrail">
                            {check.autonomy || autonomy || 'L2'} · Blocked by policy
                          </span>
                        </div>
                        <p className="av-agents-action-body">
                          Automatic execution stopped ({check.outcome}). {check.reason}
                        </p>
                      </li>
                    ))}

                    {recommendations.map(rec => {
                      const appliedLevel = rec.autonomy || autonomy || 'L2';
                      const selectedSlot = rec.selectedOptionId
                        ? rec.slotOptions?.find(option => option.id === rec.selectedOptionId)?.slotId
                        : null;
                      const recTone = rec.status === 'pending' ? 'waiting' : rec.status === 'accepted' ? 'done' : 'muted';
                      return (
                        <li key={rec.id} className={`av-agents-action-row av-agents-tone-${recTone}`}>
                          <div className="av-agents-action-top">
                            <strong>{rec.title}</strong>
                            <span className={`av-agents-outcome-badge av-agents-tone-${recTone}`}>
                              {appliedLevel} · {stateLabel(rec.status)}
                            </span>
                          </div>
                          {rec.status === 'pending' ? (
                            <p className="av-agents-meta">
                              No action executed automatically. Waiting for {rec.deciders.map(roleLabel).join(' or ') || 'an authorized reviewer'} in Recommendations above.
                            </p>
                          ) : (
                            <p className="av-agents-decision-note">
                              <strong>{stateLabel(rec.status)} by {rec.decidedBy ? agentName(rec.decidedBy) : 'decision owner unavailable'}:</strong>{' '}
                              {rec.decisionReason}
                              {rec.selectedOptionId && (
                                <> {selectedSlot ? `Selected slot ${selectedSlot}` : 'Selected slot details unavailable'}; no hold or partner message was sent.</>
                              )}
                            </p>
                          )}
                        </li>
                      );
                    })}
                  </ul>
                )}
              </div>

              {findings.length > 0 && (
                <div className="av-agents-subblock">
                  <h4>Findings ({findings.length})</h4>
                  <ul className="av-agents-findings-list">
                    {findings.map(finding => {
                      const badge = renderFindingSeverity(finding);
                      return (
                        <li key={finding.id} className={`av-agents-finding av-agents-sev-${finding.severity}`}>
                          <span className={`av-agents-sev-badge av-agents-tone-${badge.tone}`}>{badge.label}</span>
                          <span>
                            <code className="av-agents-rule-code">{finding.rule}</code> {finding.summary}
                          </span>
                        </li>
                      );
                    })}
                  </ul>
                </div>
              )}

              {handoffs.length > 0 && (
                <div className="av-agents-subblock">
                  <h4>Handoffs sent</h4>
                  <ul className="av-agents-handoffs-list">
                    {handoffs.map(handoff => (
                      <li key={handoff.sequence}>
                        <strong>→ {agentName(handoff.to)}</strong>: {handoff.summary}
                      </li>
                    ))}
                  </ul>
                </div>
              )}

              {shouldRenderAi && <AiAdvice advisory={advisory} agentName={agent.name} />}
            </li>
          );
        })}
      </ul>
    </section>
  );
}

/** Ensures a step list without policyChecks still resolves cleanly. */
export type PolicyStepFallback = AgentStep;
