import { useCallback, useEffect, useRef, useState } from 'react';
import { caseUrl, getCurrentReleaseReadiness, getJson, type CaseHistory, type CaseRecord, type ObligationRecord, type Readiness, type ReserveDraft, type Session, type TechnicalReviews } from './api';
import { getLatestRun } from '../agents/agentsApi';
import { activityFrom, aircraftFor, deriveProgress, STEPS, waitingOn, type StepId } from './model';
import ActivityTrail from './ActivityTrail';
import { ActorGlyph, ActorTag, CheckIcon } from './Art';
import { StepPanel, type JourneyData } from './StepPanels';
import ComplianceEvidence from './ComplianceEvidence';
import SpecialistActivity from './SpecialistActivity';
import { CaseAgentSummaryStrip } from './GateAgentContext';

type Props = {
  session: Session;
  caseId: string;
  onBack: () => void;
  onChanged: () => void;
  onOpenCase: (caseId: string) => void;
  onOpenAgents?: () => void;
  onSwitchPersona?: (userId: string) => void;
};

const optional = <T,>(url: string) => getJson<T>(url).catch(() => null);

export default function CaseJourney({ session, caseId, onBack, onChanged, onOpenCase, onOpenAgents, onSwitchPersona }: Props) {
  const [data, setData] = useState<JourneyData | null>(null);
  const [dataSessionId, setDataSessionId] = useState<string | null>(null);
  const [failedSessionId, setFailedSessionId] = useState<string | null>(null);
  const [selected, setSelected] = useState<StepId | null>(null);
  const [evidenceOpen, setEvidenceOpen] = useState(false);
  const [recordedGate, setRecordedGate] = useState<StepId | null>(null);
  const headingRef = useRef<HTMLHeadingElement>(null);
  const loadGeneration = useRef(0);

  const load = useCallback(async () => {
    const activeGeneration = ++loadGeneration.current;
    try {
      const baseRecord = await getJson<CaseRecord>(caseUrl(caseId));
      const [history, reviews, reserve, obligations, readiness, releaseReadiness, agentRun] = await Promise.all([
        optional<CaseHistory>(caseUrl(caseId, '/history')),
        optional<TechnicalReviews>(caseUrl(caseId, '/technical-reviews')),
        optional<ReserveDraft>(caseUrl(caseId, '/reserve')),
        optional<ObligationRecord>(caseUrl(caseId, '/obligations')),
        optional<Readiness>(caseUrl(caseId, '/readiness')),
        getCurrentReleaseReadiness(baseRecord).catch(() => null),
        getLatestRun(caseId).catch(() => null),
      ]);
      if (activeGeneration !== loadGeneration.current) return false;
      const record = { ...baseRecord, releaseReadiness };
      setData({ record, progress: deriveProgress(record, history), history, reviews, reserve, obligations, readiness, agentRun });
      setDataSessionId(session.id);
      setFailedSessionId(null);
      return history !== null && readiness !== null && releaseReadiness !== null;
    } catch {
      if (activeGeneration !== loadGeneration.current) return false;
      setFailedSessionId(session.id);
      return false;
    }
  }, [caseId, session.id]);

  useEffect(() => {
    setData(null);
    setDataSessionId(null);
    setFailedSessionId(null);
    setSelected(null);
    setEvidenceOpen(false);
    setRecordedGate(null);
    void load();
    return () => { loadGeneration.current += 1; };
  }, [load]);
  useEffect(() => { headingRef.current?.focus(); }, [caseId]);

  const refresh = useCallback(async () => { await load(); onChanged(); }, [load, onChanged]);

  const aircraft = aircraftFor(caseId);
  const currentData = dataSessionId === session.id ? data : null;
  const failed = failedSessionId === session.id;
  const sourceDemo = caseId === 'case-001' && !currentData?.record.arrival;
  const progress = failed ? undefined : currentData?.progress;
  const arrivalIncomplete = Boolean(currentData?.record.arrival && !currentData.progress.arrivalReady);
  const activeId: StepId = selected ?? STEPS[progress?.stepIndex ?? 0].id;
  const activeIndex = STEPS.findIndex((step) => step.id === activeId);
  const step = STEPS[activeIndex];
  const wait = progress ? waitingOn(progress) : null;
  const passed = progress ? STEPS.filter((item) => progress.states[item.id] === 'done').length : 0;
  const progressLabel = `${passed} of ${STEPS.length} gates passed`;
  const nextAfterDecision = recordedGate && progress?.decisionStatusKnown && !progress.blocked
    && progress.stepIndex > STEPS.findIndex((item) => item.id === recordedGate)
    ? STEPS[progress.stepIndex] : null;

  return (
    <main className="av-page av-journey" id="main">
      <button type="button" className="av-back" onClick={onBack}>
        <svg viewBox="0 0 16 16" width="16" height="16" aria-hidden="true"><path d="M12.5 8h-9M7 4L3 8l4 4" fill="none" strokeWidth="1.8" strokeLinecap="round" strokeLinejoin="round" /></svg>
        Return pool
      </button>

      <section className="av-case-status" aria-label="Case status">
        <div className="av-case-status-primary">
          <p className="av-case-status-type">{`${aircraft.manufacturer} ${aircraft.model}`}</p>
          <h1 ref={headingRef} tabIndex={-1}>{aircraft.registration}</h1>
          {!sourceDemo && <p className="av-case-status-route">{aircraft.outgoingLessee} to {aircraft.nextLessee}</p>}
        </div>
        <div className="av-case-status-state">
          {wait && (
            <p className={`av-wait av-wait-${wait.actor} av-wait-large`}><ActorGlyph actor={wait.actor} size={14} />{wait.label}</p>
          )}
          {progress && <span className="av-case-status-progress">Gate {activeIndex + 1} of {STEPS.length} · {progressLabel}</span>}
          {!failed && currentData?.history?.events.some(event => event.provenance === 'seeded') &&
            <span className="av-case-status-demo">Recorded history</span>}
        </div>
      </section>

      {!failed && currentData?.agentRun && (
        <CaseAgentSummaryStrip run={currentData.agentRun} onOpenAgents={onOpenAgents} />
      )}

      {failed && <p className="av-notice av-notice-alert" role="alert">This case could not be loaded or is outside your access. <button type="button" className="av-link-button" onClick={() => void refresh()}>Retry case</button> or return to the pool.</p>}
      {!failed && recordedGate && <p className="av-notice" role="status">
        Decision recorded. {nextAfterDecision ? <>Next: {nextAfterDecision.short}, {nextAfterDecision.owner}.{' '}
          <button type="button" className="av-link-button" onClick={() => { setSelected(nextAfterDecision.id); setRecordedGate(null); }}>Go to {nextAfterDecision.short}</button></>
          : 'Review the current case status before continuing.'}
      </p>}
      {!failed && currentData && !currentData.progress.decisionStatusKnown &&
        <p className="av-notice av-notice-alert" role="alert">Current decision status is unavailable or changed. <button type="button" className="av-link-button" onClick={() => void refresh()}>Refresh the case</button> before relying on its gates.</p>}
      {failed ? null : !currentData ? <p className="av-loading" role="status">Loading the journey…</p> : (
        <div className="av-journey-grid">
          <nav className="av-rail" aria-label="Journey steps">
            <ol>
              {STEPS.map((item, index) => {
                const state = currentData.progress.states[item.id];
                return (
                  <li key={item.id}>
                    <button type="button" className={`av-rail-step is-${state}${item.id === activeId ? ' is-active' : ''}`}
                      aria-current={item.id === activeId ? 'step' : undefined} onClick={() => setSelected(item.id)}>
                      <span className={`av-rail-dot av-rail-dot-${item.actor}`}>{state === 'done' ? <CheckIcon /> : <ActorGlyph actor={item.actor} size={14} />}</span>
                      <span className="av-rail-text">
                        <span className="av-rail-index">Gate {index + 1}</span>
                        <strong>{item.short}</strong>
                        <span className={`av-rail-actor av-rail-actor-${item.actor}`}>{item.actorLabel}</span>
                      </span>
                    </button>
                  </li>
                );
              })}
            </ol>
          </nav>

          <section className="av-panel" aria-labelledby={evidenceOpen ? 'evidence-heading' : 'step-heading'}>
            {evidenceOpen ? <ComplianceEvidence key={`${caseId}:${session.id}`} caseId={caseId} onClose={() => setEvidenceOpen(false)}
              sourceCase={!sourceDemo && session.caseScopes.includes('case-001')
                ? { id: 'case-001', open: () => onOpenCase('case-001') } : undefined} /> : <>
            <header className="av-panel-head">
              <div>
                <p className="av-panel-kicker">Gate {activeIndex + 1} of {STEPS.length}</p>
                <h2 id="step-heading">{step.title}</h2>
              </div>
              <ActorTag actor={step.actor} label={step.actorLabel} />
            </header>
            <p className="av-panel-desc">{step.description}</p>
            {onOpenAgents && ['technical', 'finance', 'legal', 'release'].includes(activeId) && (
              <p className="av-footnote">
                Journey decisions and aircraft release are separate from agent-draft approvals.{' '}
                <button type="button" className="av-link-button" onClick={onOpenAgents}>Open agent drafts for this case</button>
              </p>
            )}
            <div className="av-panel-body">
              {arrivalIncomplete && activeId !== 'arrival' ? (
                <div className="av-arrival-gate-blocker" role="alert">
                  <strong>This gate is blocked until arrival is complete.</strong>
                  {currentData.progress.missingSources.length > 0
                    ? <p>Missing sources: {currentData.progress.missingSources.join(', ')}</p>
                    : <p>The presenter must complete the arrival step before this gate can continue.</p>}
                </div>
              ) : <StepPanel step={step} data={currentData} session={session}
                onOpenAgents={onOpenAgents}
                onSwitchPersona={onSwitchPersona}
                onChanged={async () => { setSelected(activeId === 'arrival' ? null : activeId); await refresh(); }}
                onDecisionRecorded={() => setRecordedGate(activeId)} />}
            </div>
            <footer className="av-panel-foot">
              <button type="button" className="av-button av-button-ghost" disabled={activeIndex === 0} onClick={() => setSelected(STEPS[activeIndex - 1].id)}>Previous gate</button>
              <button type="button" className="av-button av-button-secondary" disabled={activeIndex === STEPS.length - 1 || arrivalIncomplete} onClick={() => setSelected(STEPS[activeIndex + 1].id)}>Next gate</button>
            </footer>
            </>}
          </section>

          <div className="av-journey-side">
          {session.role !== 'executive' && <aside className="av-activity" aria-label="Decision dossier">
            <h2>Decision dossier</h2>
            <p className="av-muted">Requirements, pinned record versions and recorded reviews.</p>
            <button type="button" className="av-button av-button-secondary" onClick={() => setEvidenceOpen(true)}>Compliance evidence</button>
          </aside>}
          <SpecialistActivity key={`${caseId}:${session.id}`} caseId={caseId} session={session} fleetRun={currentData.agentRun ?? null} onRunCompleted={refresh} onOpenAgents={onOpenAgents} />
          <ActivityTrail business={activityFrom(currentData.record.audit)} />
          </div>
        </div>
      )}
    </main>
  );
}
