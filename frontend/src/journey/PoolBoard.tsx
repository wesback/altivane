import type { Session } from './api';
import { aircraftFor, formatWhen, STEPS, waitingOn, type Actor } from './model';
import { ActorGlyph, ActorTag, AircraftArt, CheckIcon } from './Art';
import { usePresenterMode } from './presenterMode';
import type { FleetEntry } from './useFleet';

type Props = {
  session: Session;
  entries: FleetEntry[];
  state: 'loading' | 'ready' | 'error';
  onOpen: (caseId: string) => void;
  onRefresh: () => void;
};

/** Places aircraft at their live gate, with optional presenter-mode stage annotations. */
export default function PoolBoard({ session, entries, state, onOpen, onRefresh }: Props) {
  const presenterMode = usePresenterMode();
  const showScriptedStages = presenterMode.enabled && presenterMode.showScriptedStages;
  const waiting = entries.map((entry) => ({
    entry,
    wait: waitingOn(entry.progress),
    step: STEPS[entry.progress.stepIndex],
    scriptedStep: entry.progress.demoStageIndex === null ? null : STEPS[entry.progress.demoStageIndex],
    uncertain: !entry.progress.released && (!!entry.historyUnavailable || (!entry.progress.decisionStatusKnown && entry.progress.stepIndex >= 2)),
  }));
  const pending = waiting.filter((item) => !item.uncertain && item.wait.actor === 'human'
    && !item.entry.progress.released && !item.entry.progress.blocked);
  const ready = pending.filter((item) => item.step.id === 'release').length;
  const released = waiting.filter((item) => item.entry.progress.released).length;
  const mine = pending.filter((item) => item.step.ownerRole === session.role);
  const others = pending.length - mine.length;
  const returned = waiting.filter((item) => !item.uncertain && !item.entry.progress.released
    && item.entry.progress.states[item.step.id] === 'returned');
  const returnedMine = returned.filter((item) => item.step.ownerRole === session.role);
  const statusUnavailable = entries.some((entry) => !entry.progress.decisionStatusKnown || entry.historyUnavailable);
  const partial = state !== 'ready' || statusUnavailable;
  const noCounts = state === 'loading' || (state === 'error' && entries.length === 0);
  const firstName = session.displayName.split(' ')[0];

  return (
    <main className="av-page av-board" id="main">
      <section className="av-board-head">
        <div>
          <h1>Return pool</h1>
          <p className="av-lede">
            {state === 'loading' ? 'Loading the fleet…' : state === 'error' && entries.length === 0 ? 'Fleet status is unavailable.' : (
              <>
                {partial ? `${entries.length} aircraft shown; some status is unavailable. ` : `${entries.length} aircraft between leases. `}
                {mine.length > 0 ? `${mine.length} ${mine.length === 1 ? 'needs' : 'need'} a decision from you, ${firstName}.` : partial ? 'Check unavailable cases before relying on waiting counts.' : 'No decisions are ready for you.'}
                {returnedMine.length > 0 && ` ${returnedMine.length} returned ${returnedMine.length === 1 ? 'case needs' : 'cases need'} your attention.`}
                {' '}{others} {others === 1 ? 'is' : 'are'} waiting on other reviewers{partial ? ' among the cases shown' : ''}.
                {returned.length > 0 && ` ${returned.length} ${returned.length === 1 ? 'case was' : 'cases were'} returned, separate from ready decisions.`}
              </>
            )}
          </p>
        </div>
        <dl className="av-kpis">
          <Kpi label={partial ? 'Aircraft shown' : 'In the pool'} value={noCounts ? '—' : entries.length} />
          <Kpi label={partial ? 'Known waiting on people' : 'Waiting on people'} value={noCounts ? '—' : pending.length} actor="human" />
          <Kpi label={partial ? 'Known ready for release' : 'Ready for release'} value={noCounts ? '—' : ready} tone="green" />
          <Kpi label={partial ? 'Known released' : 'Released'} value={noCounts ? '—' : released} tone="green" />
        </dl>
      </section>

      {state === 'error' && <p className="av-notice av-notice-alert" role="alert">Some aircraft could not be loaded. <button type="button" className="av-link-button" onClick={onRefresh}>Refresh the fleet</button> to try again.</p>}
      {statusUnavailable && <p className="av-notice av-notice-alert" role="alert">Some current decision statuses are unavailable or changed. <button type="button" className="av-link-button" onClick={onRefresh}>Refresh the fleet</button> before relying on its gates.</p>}

      {mine.length > 0 && (
        <section className="av-mine" aria-labelledby="mine-heading">
          <h2 id="mine-heading">Waiting on you</h2>
          <ul>
            {mine.map(({ entry, step }) => {
              const aircraft = aircraftFor(entry.record.caseId);
              return (
                <li key={entry.record.caseId}>
                  <button type="button" className="av-mine-item" onClick={() => onOpen(entry.record.caseId)}>
                    <AircraftArt category={aircraft.category} className="av-mine-art" />
                    <span>
                      <strong>{step.title}</strong>
                      <span>{aircraft.manufacturer} {aircraft.model}, {aircraft.registration}</span>
                    </span>
                    <span className="av-button av-button-primary av-button-small">Review</span>
                  </button>
                </li>
              );
            })}
          </ul>
        </section>
      )}

      {returnedMine.length > 0 && (
        <section className="av-mine" aria-labelledby="returned-heading">
          <h2 id="returned-heading">Returned work for you</h2>
          <p>Review the returned case and what needs correction before recording a new decision.</p>
          <ul>{returnedMine.map(({ entry, step }) => {
            const aircraft = aircraftFor(entry.record.caseId);
            return <li key={entry.record.caseId}>
              <button type="button" className="av-mine-item" onClick={() => onOpen(entry.record.caseId)}>
                <AircraftArt category={aircraft.category} className="av-mine-art" />
                <span><strong>Returned at {step.short}</strong><span>{aircraft.manufacturer} {aircraft.model}, {aircraft.registration}</span></span>
                <span className="av-button av-button-primary av-button-small">Review returned case</span>
              </button>
            </li>;
          })}</ul>
        </section>
      )}

      <section className="av-path" aria-labelledby="path-heading">
        <div className="av-path-title">
          <h2 id="path-heading">From return to redelivery</h2>
          <div className="av-legend" aria-label="Legend">
            <ActorTag actor="human" label="Human in the loop" />
            <ActorTag actor="rules" label="Automated rules" />
          </div>
        </div>
        <div className="av-path-scroll">
          <ol className="av-path-grid">
            {STEPS.map((step, index) => {
              const here = waiting.filter((item) => !item.uncertain && item.entry.progress.stepIndex === index);
              return (
                <li key={step.id} className={`av-lane av-lane-${step.actor}${here.length ? ' has-aircraft' : ''}`}>
                  <div className="av-gate">
                    <span className={`av-gate-marker av-gate-${step.actor}`}><ActorGlyph actor={step.actor} size={18} /></span>
                    <span className="av-gate-number">Gate {index + 1}</span>
                    <strong className="av-gate-name">{step.short}</strong>
                    <span className="av-gate-owner">{step.owner}</span>
                  </div>
                  <div className="av-lane-body">
                    {here.length === 0 && <span className="av-lane-empty">Clear</span>}
                    {here.map(({ entry, wait, scriptedStep }) => {
                      const aircraft = aircraftFor(entry.record.caseId);
                      const agentBadges: { text: string; tone: 'danger' | 'waiting' | 'neutral' }[] = [];
                      if (entry.agentSummary?.route === 'transition-hold') {
                        agentBadges.push({ text: 'Sanctions hold', tone: 'danger' });
                      } else if (entry.agentSummary?.route === 'screening-unavailable-hold') {
                        agentBadges.push({ text: 'Screening hold', tone: 'waiting' });
                      }
                      const pendingDrafts = entry.agentSummary?.pendingApprovals ?? 0;
                      const pendingRecs = entry.agentSummary?.pendingRecommendations ?? 0;
                      if (pendingDrafts > 0) {
                        agentBadges.push({ text: `L3 · ${pendingDrafts} draft${pendingDrafts === 1 ? '' : 's'} waiting`, tone: 'waiting' });
                      } else if (pendingRecs > 0 && agentBadges.length === 0) {
                        agentBadges.push({ text: `L2 · ${pendingRecs} recommendation${pendingRecs === 1 ? '' : 's'}`, tone: 'neutral' });
                      }
                      const agentNote = agentBadges.length > 0 ? `; ${agentBadges.map(badge => badge.text).join(', ')}` : '';
                      const cardLabel = `${wait.label}${showScriptedStages && scriptedStep ? `; staged marker: ${scriptedStep.short}` : ''}${agentNote}`;
                      return (
                        <button key={entry.record.caseId} type="button" className={`av-plane-card${entry.progress.blocked ? ' is-blocked' : ''}${entry.progress.released ? ' is-released' : ''}`}
                          onClick={() => onOpen(entry.record.caseId)} aria-label={`${aircraft.manufacturer} ${aircraft.model} ${aircraft.registration}: ${cardLabel}`}>
                          <span className="av-plane-card-reg">{aircraft.registration}</span>
                          <span className={`av-wait av-wait-${entry.progress.released ? 'released' : wait.actor}`}>{entry.progress.released ? <CheckIcon /> : <ActorGlyph actor={wait.actor} size={12} />}{wait.label}</span>
                          {agentBadges.length > 0 && (
                            <span className="av-plane-card-agent-badges">
                              {agentBadges.map(badge => (
                                <span key={badge.text} className={`av-gate-badge av-gate-badge-${badge.tone}`}>{badge.text}</span>
                              ))}
                            </span>
                          )}
                          <AircraftArt category={aircraft.category} className="av-plane-card-art" />
                          <span className="av-plane-card-model">{aircraft.manufacturer} {aircraft.model}</span>
                          <span className="av-plane-card-route">{aircraft.outgoingLessee}<span aria-hidden="true"> › </span>{aircraft.nextLessee}</span>
                          {showScriptedStages && scriptedStep && <span className="av-plane-card-when">Staged marker: {scriptedStep.short}</span>}
                          <span className="av-plane-card-when">{entry.progress.lastActivity ? `Updated ${formatWhen(entry.progress.lastActivity)}` : 'Just arrived'}</span>
                        </button>
                      );
                    })}
                  </div>
                </li>
              );
            })}
          </ol>
        </div>
      </section>

      {waiting.some((item) => item.uncertain) && (
        <section className="av-mine" aria-labelledby="unknown-gates">
          <h2 id="unknown-gates">Current gate unavailable</h2>
          <p>Refresh the fleet before relying on these case positions.</p>
          <ul>{waiting.filter((item) => item.uncertain).map(({ entry }) => (
            <li key={entry.record.caseId}><button type="button" className="av-mine-item" onClick={() => onOpen(entry.record.caseId)}>
              Open {aircraftFor(entry.record.caseId).registration}: current gate unavailable
            </button></li>
          ))}</ul>
        </section>
      )}
    </main>
  );
}

function Kpi({ label, value, actor, tone }: { label: string; value: number | string; actor?: Actor; tone?: 'green' }) {
  return (
    <div className={`av-kpi${tone ? ` av-kpi-${tone}` : ''}${actor ? ` av-kpi-${actor}` : ''}`}>
      <dt>{actor && <ActorGlyph actor={actor} size={14} />}{label}</dt>
      <dd>{value}</dd>
    </div>
  );
}
