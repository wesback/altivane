import { useId, useState } from 'react';
import type { Dispatch } from 'react';
import { MONTHLY_IDLE_COST_EUR } from './scenarios';
import { formatEur, reserveDiscrepancy, type ScenarioAction, type ScenarioView } from './scenario';
import type { NativeTarget } from './nativeTarget';
import { SimulationBadge } from './SimulationBadge';

type Props = {
  view: ScenarioView;
  dispatch: Dispatch<ScenarioAction>;
  nativeCaseId: string | null;
  onOpenNative: (target: NativeTarget) => void;
};

export type ValueInputs = { monthlyIdleCost: string; baselineMonths: string; reductionFraction: string; annualTransitions: string };
export type ValueResult = { ok: true; annualAvoidedDelayCostEur: number } | { ok: false; error: string };

const DEFAULT_INPUTS: ValueInputs = { monthlyIdleCost: String(MONTHLY_IDLE_COST_EUR), baselineMonths: '2.5', reductionFraction: '0.2', annualTransitions: '36' };

export function computeAvoidedDelayCost(inputs: ValueInputs): ValueResult {
  const values = [inputs.monthlyIdleCost, inputs.baselineMonths, inputs.reductionFraction, inputs.annualTransitions]
    .map(raw => raw.trim() === '' ? Number.NaN : Number(raw));
  if (values.some(value => !Number.isFinite(value) || value < 0)) {
    return { ok: false, error: 'Enter a non-negative number for every assumption.' };
  }
  const [monthly, months, fraction, transitions] = values;
  if (fraction > 1) return { ok: false, error: 'The reduction fraction must be between 0 and 1.' };
  return { ok: true, annualAvoidedDelayCostEur: Math.round(monthly * months * fraction * transitions * 100) / 100 };
}

const FIELDS: { key: keyof ValueInputs; label: string }[] = [
  { key: 'monthlyIdleCost', label: 'Monthly idle cost in EUR (scenario assumption)' },
  { key: 'baselineMonths', label: 'Baseline transition months (scenario assumption)' },
  { key: 'reductionFraction', label: 'Transition-time reduction fraction, 0 to 1 (scenario assumption)' },
  { key: 'annualTransitions', label: 'Annual transitions (scenario assumption)' },
];

export default function ValueAndControls({ view, dispatch, nativeCaseId, onOpenNative }: Props) {
  const { state } = view;
  const reserve = reserveDiscrepancy();
  const [inputs, setInputs] = useState(DEFAULT_INPUTS);
  const result = computeAvoidedDelayCost(inputs);
  const id = useId();
  const firstAlertTick = state.risk.alerts[0]?.tick;

  const nativeButton = (label: string) => nativeCaseId
    ? <button type="button" onClick={() => onOpenNative({ view: 'case', caseId: nativeCaseId })}>{label}</button>
    : <span className="av-showcase-note">No authorized native case is in your session scope.</span>;

  return (
    <section className="av-showcase-panel" aria-labelledby="showcase-value-heading">
      <div className="av-showcase-panel-head">
        <h2 id="showcase-value-heading">Finance, legal proof and value story</h2>
        <SimulationBadge />
      </div>
      <p>Native reserve reconciliation and legal-draft review keep their deterministic decimal calculations, current-basis approvals and notice-window rules. The illustrations below are separate and local: nothing is issued, sent or approved natively.</p>

      <div className="av-showcase-grid">
        <div className="av-showcase-card" role="region" aria-label="Reserve discrepancy simulation">
          <h3>Reserve discrepancy (synthetic)</h3>
          <dl className="av-showcase-dl">
            <dt>Lessee-reported flight hours</dt><dd>{reserve.reportedFlightHours} → {formatEur(reserve.reportedEur)}</dd>
            <dt>Utilisation-derived flight hours</dt><dd>{reserve.derivedFlightHours} → {formatEur(reserve.derivedEur)}</dd>
            <dt>Rate (scenario assumption)</dt><dd>{formatEur(reserve.ratePerFlightHourEur)} per flight hour</dd>
            <dt>Simulated discrepancy</dt><dd><strong>{formatEur(reserve.differenceEur)}</strong></dd>
            <dt>Simulated review outcome</dt><dd>{state.reserve.review === 'pending' ? 'Pending finance review' : state.reserve.review === 'query_lessee' ? 'Lessee queried (simulated)' : 'Adjustment accepted (simulated)'}</dd>
          </dl>
          <div className="av-showcase-actions">
            <button type="button" onClick={() => dispatch({ type: 'review_reserve', outcome: 'query_lessee' })}>Query lessee (simulated)</button>
            <button type="button" onClick={() => dispatch({ type: 'review_reserve', outcome: 'accept_adjustment' })}>Accept adjustment (simulated)</button>
            <button type="button" onClick={() => dispatch({ type: 'prepare_mock_invoice' })}>Prepare mock invoice</button>
          </div>
          {state.mockInvoice === 'prepared_not_issued' && (
            <div className="av-showcase-mock" role="note" aria-label="Mock invoice">
              <strong>MOCK INVOICE · synthetic · not issued</strong>
              <p>Reserve adjustment for Scenario aircraft Alpha: {formatEur(reserve.differenceEur)}. Native invoice issuance remains design-only.</p>
            </div>
          )}
          {nativeButton('Open native reserve reconciliation')}
        </div>

        <div className="av-showcase-card" role="region" aria-label="Contract notice simulation">
          <h3>Contract notice (synthetic)</h3>
          <p>A return-condition notice is illustrated locally. Formal notice dispatch remains design-only and requires native legal sign-off.</p>
          <div className="av-showcase-actions">
            <button type="button" onClick={() => dispatch({ type: 'prepare_mock_notice' })}>Prepare mock notice</button>
          </div>
          {state.mockNotice === 'prepared_not_sent' && (
            <div className="av-showcase-mock" role="note" aria-label="Mock notice">
              <strong>MOCK NOTICE · synthetic · not sent</strong>
              <p>Notice to Lessee L1 (synthetic): return conditions for Scenario aircraft Alpha are due within the scenario notice window.</p>
            </div>
          )}
          {nativeButton('Open native legal draft review')}
        </div>
      </div>

      <div className="av-showcase-card" role="region" aria-label="Value calculator">
        <h3>Value calculator (scenario assumptions)</h3>
        <p>Formula: annual avoided delay cost = monthly idle cost × baseline transition months × reduction fraction × annual transitions. Currency: EUR for these scenario examples only; no FX conversion and unrelated to token-price currency.</p>
        <p>The default inputs are invented scenario assumptions, not targets or measured savings. Change any assumption below to inspect the sensitivity.</p>
        <div className="av-showcase-form">
          {FIELDS.map(field => (
            <label key={field.key} htmlFor={`${id}-${field.key}`}>
              {field.label}
              <input id={`${id}-${field.key}`} type="number" inputMode="decimal" value={inputs[field.key]}
                aria-invalid={!result.ok} aria-describedby={result.ok ? undefined : `${id}-error`}
                onChange={event => setInputs(previous => ({ ...previous, [field.key]: event.target.value }))} />
            </label>
          ))}
        </div>
        {result.ok
          ? <p role="status">Derived annual avoided delay cost (synthetic scenario value, not a measured saving): <output data-testid="value-result">{formatEur(result.annualAvoidedDelayCostEur)}</output></p>
          : <p role="alert" id={`${id}-error`} className="av-showcase-error">{result.error}</p>}
      </div>

      <div className="av-showcase-card">
        <h3>Outcome indicators</h3>
        <table className="av-showcase-table">
          <caption className="av-visually-hidden">Outcome indicators and evidence kind</caption>
          <thead><tr><th scope="col">Indicator</th><th scope="col">Value</th><th scope="col">Evidence kind</th></tr></thead>
          <tbody>
            <tr><th scope="row">Transition time</th><td>Not measured</td><td>No measurement collected</td></tr>
            <tr><th scope="row">Records-review effort</th><td>Not measured</td><td>No measurement collected</td></tr>
            <tr><th scope="row">Reserve leakage</th><td>{formatEur(reserve.differenceEur)} discrepancy found</td><td>Synthetic scenario outcome</td></tr>
            <tr><th scope="row">Early credit-risk warning</th><td>{firstAlertTick ? `First alert at scenario tick ${firstAlertTick}` : 'No tick processed'}</td><td>Synthetic scenario outcome</td></tr>
          </tbody>
        </table>
      </div>
    </section>
  );
}
