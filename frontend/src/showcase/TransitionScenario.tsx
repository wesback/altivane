import type { Dispatch } from 'react';
import { DEPENDENCIES, MRO_SLOTS, PARTNERS, AIRCRAFT, MONTHLY_IDLE_COST_EUR } from './scenarios';
import { formatEur, portfolioQueue, transitionRecommendation, type ScenarioAction, type ScenarioView } from './scenario';
import { SimulationBadge } from './SimulationBadge';

type Props = { view: ScenarioView; dispatch: Dispatch<ScenarioAction> };

export default function TransitionScenario({ view, dispatch }: Props) {
  const { state } = view;
  const aircraft = AIRCRAFT.find(item => item.id === state.selectedAircraftId)!;
  const transition = state.transitions[aircraft.id];
  const recommendation = transitionRecommendation(state);
  const { queue, totalIdleCostEur } = portfolioQueue(state);
  const messages = state.messages.filter(message => message.aircraftId === aircraft.id);

  return (
    <section className="av-showcase-panel" aria-labelledby="showcase-transition-heading">
      <div className="av-showcase-panel-head">
        <h2 id="showcase-transition-heading">Transition planning and partner coordination</h2>
        <SimulationBadge />
      </div>
      <p>Return conditions, MRO slot choice, ferry prerequisites and human handovers for up to three synthetic aircraft. The recommendation is computed locally in this tab; secure partner portals are illustrated as a role handover, not deployed external authentication or agent-to-agent networking.</p>

      <div className="av-showcase-choices" role="group" aria-label="Scenario aircraft">
        {AIRCRAFT.map(item => (
          <button key={item.id} type="button" aria-pressed={item.id === aircraft.id} onClick={() => dispatch({ type: 'select_aircraft', aircraftId: item.id })}>
            {item.label}<span>{item.type}</span>
          </button>
        ))}
      </div>

      <div className="av-showcase-grid">
        <div className="av-showcase-card">
          <h3>Return conditions</h3>
          <ul>{aircraft.returnConditions.map(condition => <li key={condition}>{condition}</li>)}</ul>
          <fieldset className="av-showcase-slots">
            <legend>MRO slot</legend>
            {MRO_SLOTS.map(slot => (
              <label key={slot.id}>
                <input type="radio" name={`mro-slot-${aircraft.id}`} value={slot.id} checked={transition.slotId === slot.id}
                  onChange={() => dispatch({ type: 'select_slot', slotId: slot.id })} />
                {slot.label}: induction day {slot.inductionDay}, {slot.durationDays} days, ferry {slot.ferryDays} day{slot.ferryDays === 1 ? '' : 's'}
              </label>
            ))}
          </fieldset>
        </div>

        <div className="av-showcase-card">
          <h3>Dependencies</h3>
          <ul className="av-showcase-status-list" aria-label="Transition dependencies">
            {DEPENDENCIES.map(item => (
              <li key={item.id}><span>{item.label}</span> <strong>{transition.dependencies[item.id] === 'met' ? 'Met' : 'Pending'}</strong> <small>{item.owner}</small></li>
            ))}
            <li><span>Technical sign-off (simulated)</span> <strong>{transition.technicalReview === 'signed_simulated' ? 'Signed (simulated)' : 'Pending'}</strong></li>
            <li><span>Legal sign-off (simulated)</span> <strong>{transition.legalReview === 'signed_simulated' ? 'Signed (simulated)' : 'Pending'}</strong></li>
          </ul>
          <div className="av-showcase-actions">
            <button type="button" onClick={() => dispatch({ type: 'complete_prerequisite', dependencyId: 'records-pack' })}>Assemble records pack (simulated)</button>
            <button type="button" onClick={() => dispatch({ type: 'complete_prerequisite', dependencyId: 'ferry-permit' })}>Confirm ferry prerequisites (simulated)</button>
            <button type="button" onClick={() => dispatch({ type: 'record_review', reviewer: 'technical' })}>Record technical sign-off (simulated)</button>
            <button type="button" onClick={() => dispatch({ type: 'record_review', reviewer: 'legal' })}>Record legal sign-off (simulated)</button>
          </div>
        </div>
      </div>

      <div className="av-showcase-card" role="region" aria-label="Simulated recommendation">
        <h3>Simulated recommendation</h3>
        <p data-status={recommendation.status}>{recommendation.text}</p>
        {recommendation.schedule.length > 0 && (
          <ol aria-label="Scenario schedule">
            {recommendation.schedule.map(item => <li key={item.label}>{item.label}: scenario day {item.day}</li>)}
          </ol>
        )}
        <p className="av-showcase-note">Simulated sign-off is not airworthiness certification and not the native trusted-UI confirmation. No ferry flight can be dispatched and nothing is filed from here.</p>
        <button type="button" onClick={() => dispatch({ type: 'approve_transition' })}>Accept handover recommendation (simulated)</button>
      </div>

      <div className="av-showcase-grid">
        <div className="av-showcase-card">
          <h3>Partner message exchange (simulated portal)</h3>
          <div className="av-showcase-actions">
            {PARTNERS.map(partner => (
              <button key={partner.id} type="button" onClick={() => dispatch({ type: 'partner_message', partnerId: partner.id })}>
                Message {partner.label}
              </button>
            ))}
          </div>
          {messages.length === 0 ? <p className="av-showcase-note">No simulated messages for this aircraft yet.</p> : (
            <ol className="av-showcase-messages" aria-label="Partner messages">
              {messages.map(message => <li key={message.sequence}><strong>{message.from} → {message.to}</strong> {message.text}</li>)}
            </ol>
          )}
        </div>

        <div className="av-showcase-card">
          <h3>Portfolio queue (synthetic)</h3>
          <table className="av-showcase-table">
            <caption className="av-visually-hidden">Synthetic portfolio priority queue</caption>
            <thead><tr><th scope="col">Aircraft</th><th scope="col">Open blockers</th><th scope="col">Projected idle days</th><th scope="col">Idle cost</th></tr></thead>
            <tbody>
              {queue.map(entry => (
                <tr key={entry.aircraftId}><th scope="row">{entry.label}</th><td>{entry.openBlockers}</td><td>{entry.projectedIdleDays}</td><td>{formatEur(entry.idleCostEur)}</td></tr>
              ))}
            </tbody>
          </table>
          <p className="av-showcase-total">Synthetic scenario total, projected idle cost: <strong>{formatEur(totalIdleCostEur)}</strong></p>
          <p className="av-showcase-note">Synthetic scenario value ({formatEur(MONTHLY_IDLE_COST_EUR)} per idle month assumption). Not a live or fleet-wide total.</p>
        </div>
      </div>
    </section>
  );
}
