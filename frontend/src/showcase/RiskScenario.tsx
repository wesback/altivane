import { useState } from 'react';
import type { Dispatch } from 'react';
import { GOVERNANCE_STEPS, MONITORING_TICKS, REGIMES } from './scenarios';
import type { RegimeStatus, RiskRecommendation, ScenarioAction, ScenarioView } from './scenario';
import { SimulationBadge } from './SimulationBadge';
import { formatWhen } from '../journey/model';

type Props = { view: ScenarioView; dispatch: Dispatch<ScenarioAction> };

const resultLabel = { no_match: 'No match', potential_match: 'Potential match', unavailable: 'Screening unavailable' } as const;
const statusLabel: Record<RegimeStatus | RiskRecommendation, string> = {
  no_match: 'No match (synthetic; not a clearance)',
  hold_recommendation: 'Recommendation held for specialist review',
  review_required: 'Human review required',
  no_alert: 'No alert at this tick (not a clearance)',
};

export default function RiskScenario({ view, dispatch }: Props) {
  const { risk } = view.state;
  const latest = risk.history[risk.history.length - 1];
  const [step, setStep] = useState(GOVERNANCE_STEPS[0].id);
  const governance = GOVERNANCE_STEPS.find(item => item.id === step)!;

  return (
    <section className="av-showcase-panel" aria-labelledby="showcase-risk-heading">
      <div className="av-showcase-panel-head">
        <h2 id="showcase-risk-heading">Credit and sanctions monitoring</h2>
        <SimulationBadge />
      </div>
      <p>Each manual tick processes one bundled synthetic credit change and separate EU, US and UK sanctions results for Lessee L1 (synthetic). There is no continuous live feed, no external screening service and no calibrated default probability.</p>
      <div className="av-showcase-actions">
        <button type="button" onClick={() => dispatch({ type: 'monitoring_tick' })}>Next monitoring tick</button>
        <span className="av-showcase-note">Ticks processed: {risk.ticksProcessed} of {MONITORING_TICKS.length}</span>
      </div>

      {latest ? (
        <div className="av-showcase-card" role="region" aria-label="Latest monitoring tick">
          <h3>Tick {latest.tick} · input time {formatWhen(latest.inputTime)}</h3>
          <table className="av-showcase-table">
            <caption className="av-visually-hidden">Screening results by signal</caption>
            <thead><tr><th scope="col">Signal</th><th scope="col">Input</th><th scope="col">Status</th></tr></thead>
            <tbody>
              <tr><th scope="row">Credit</th><td>{latest.credit}: {latest.creditReason}</td><td>{latest.credit === 'stable' ? 'No credit alert' : statusLabel.review_required}</td></tr>
              {REGIMES.map(regime => (
                <tr key={regime} data-regime={regime}>
                  <th scope="row">{regime} sanctions</th>
                  <td>{resultLabel[latest.regimes[regime].result]}</td>
                  <td>{statusLabel[latest.regimes[regime].status]} <code>{latest.regimes[regime].status}</code></td>
                </tr>
              ))}
            </tbody>
          </table>
          <p>Synthetic matching basis: {latest.basis}</p>
          <p>Recommendation: <strong data-testid="risk-recommendation">{statusLabel[latest.recommendation]}</strong> <code>{latest.recommendation}</code></p>
        </div>
      ) : <p className="av-showcase-note">No tick processed yet. Select Next monitoring tick to process the first synthetic input.</p>}

      {risk.alerts.length > 0 && (
        <div className="av-showcase-card">
          <h3>Alerts and human disposition</h3>
          <ol className="av-showcase-alerts" aria-label="Risk alerts">
            {risk.alerts.map(alert => (
              <li key={alert.alertId}>
                <p><strong>{alert.signal === 'credit' ? 'Credit' : `${alert.signal} sanctions`}</strong> · tick {alert.tick} · {formatWhen(alert.inputTime)}</p>
                <p>Reason: {alert.reason}</p>
                <p>Basis: {alert.basis}</p>
                <p>Status: <code>{alert.status}</code> · Disposition: {alert.disposition === 'awaiting_human_review' ? 'Awaiting human review' : 'Routed to specialist (simulated)'}</p>
                <button type="button" aria-label={`Route to specialist (simulated): ${alert.alertId}`}
                  onClick={() => dispatch({ type: 'route_alert', alertId: alert.alertId })}>Route to specialist (simulated)</button>
              </li>
            ))}
          </ol>
        </div>
      )}

      <div className="av-showcase-card" role="region" aria-label="Regulatory evidence walkthrough">
        <h3>Regulatory evidence walkthrough</h3>
        <p className="av-showcase-note">Synthetic evidence routing to accountable people. Not certifications, filings, legal conclusions or compliant financial statements.</p>
        <div className="av-showcase-choices" role="group" aria-label="Regulatory frameworks">
          {GOVERNANCE_STEPS.map(item => (
            <button key={item.id} type="button" aria-pressed={item.id === step} onClick={() => setStep(item.id)}>{item.framework}</button>
          ))}
        </div>
        <dl className="av-showcase-dl">
          <dt>Evidence (synthetic)</dt><dd>{governance.evidence}</dd>
          <dt>Accountable</dt><dd>{governance.accountable}</dd>
          <dt>Boundary</dt><dd>{governance.boundary}</dd>
        </dl>
      </div>
    </section>
  );
}
