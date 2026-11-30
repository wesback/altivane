import { useEffect, useReducer, useRef, useState, type KeyboardEvent } from 'react';
import type { Session } from '../journey/api';
import { formatWhen } from '../journey/model';
import {
  AssuranceRequestError,
  readAssurance,
  runGuardrailProbe,
  type AssuranceProjection,
  type GuardrailProbeOutcome,
  type GuardrailProbeResult,
  type GuardrailProbeScenario,
} from './assuranceApi';
import { createScenario, scenarioReducer, type ScenarioOutcome } from './scenario';
import type { NativeTarget } from './nativeTarget';
import TransitionScenario from './TransitionScenario';
import RiskScenario from './RiskScenario';
import ValueAndControls from './ValueAndControls';
import './showcase.css';

type TabId = 'coverage' | 'transition' | 'risk' | 'value';
const TABS: { id: TabId; label: string }[] = [
  { id: 'coverage', label: 'Coverage' },
  { id: 'transition', label: 'Transition and partners' },
  { id: 'risk', label: 'Risk and regulatory' },
  { id: 'value', label: 'Finance, legal and value' },
];

type NativeLink = { label: string; target: 'case' | 'board' | 'hangar' | 'data-flows' };
type Area = { name: string; mode: string; autonomy: string; boundary: string; simulation?: TabId; native?: NativeLink[] };

export const COVERAGE: readonly Area[] = [
  { name: 'Records and technical evidence', mode: 'Native: managed investigation with human technical review', autonomy: 'Advisory findings with human review',
    boundary: 'Findings need a human reviewer; no certification.', native: [{ label: 'case workflow', target: 'case' }, { label: 'data flows', target: 'data-flows' }] },
  { name: 'Utilisation and reserves', mode: 'Native deterministic reconciliation; mock invoice simulation', autonomy: 'Finance review',
    boundary: 'Mock invoice is never issued.', simulation: 'value', native: [{ label: 'reserve reconciliation', target: 'case' }] },
  { name: 'Transition planning', mode: 'Interactive simulation', autonomy: 'Human decision on simulation',
    boundary: 'No real bookings, ferry dispatch or filings.', simulation: 'transition' },
  { name: 'Credit and sanctions', mode: 'Interactive simulation', autonomy: 'Human review of simulated signals',
    boundary: 'Manual synthetic ticks; no live screening or clearance.', simulation: 'risk' },
  { name: 'Contract obligations and notices', mode: 'Native obligation and legal-draft review; mock notice simulation', autonomy: 'Legal review',
    boundary: 'Mock notice is never sent.', simulation: 'value', native: [{ label: 'legal draft review', target: 'case' }] },
  { name: 'Portfolio supervision', mode: 'Interactive simulation', autonomy: 'Illustrative coordination',
    boundary: 'Three synthetic aircraft; not a production orchestrator.', simulation: 'transition', native: [{ label: 'journey board', target: 'board' }] },
  { name: 'Lessee and MRO coordination', mode: 'Interactive simulation', autonomy: 'Illustrative role handover',
    boundary: 'Two synthetic partners; no external portal or authentication.', simulation: 'transition' },
  { name: 'Regulatory evidence', mode: 'Interactive simulation of evidence routing', autonomy: 'Human accountability (licensed staff, legal, finance)',
    boundary: 'No certification, filing or financial statement.', simulation: 'risk' },
  { name: 'Data-room security and audit', mode: 'Native role, case and source checks with immutable history', autonomy: 'Server-enforced policy',
    boundary: 'Scenario events are separate from native audit.', native: [{ label: '3D hangar data room', target: 'hangar' }] },
  { name: 'Outcomes and business case', mode: 'Scenario assumptions and targets', autonomy: 'Not applicable',
    boundary: 'Derived scenario values; no measured savings.', simulation: 'value' },
  { name: 'Genuine AI and safety', mode: 'Five managed specialist roles; advisory AI beside the rule results on the Agents screen; live release evidence pending', autonomy: 'Advisory only; API-governed',
    boundary: 'Specialist output is advisory and never replaces a human decision.', native: [{ label: 'journey board', target: 'board' }] },
  { name: 'Tokenomics and AI choice', mode: 'Managed usage and evaluation evidence pending', autonomy: 'Not applicable',
    boundary: 'Missing evidence is shown as unavailable, never as a pass.' },
];

type Props = { session: Session; onOpenNative: (target: NativeTarget) => void };

// A missing run stays "Not run" or "Unavailable", never a pass.
type EvidenceTrack = { track: string; status: string; source: string | null; limitation: string };

export const AI_EVIDENCE: ReadonlyArray<EvidenceTrack> = [
  { track: 'Safety and screening', status: 'Not run', source: 'docs/evidence/managed-evaluation-status.md',
    limitation: 'Foundry content filters are configured for the specialists; no live screening evidence exists yet.' },
  { track: 'Managed quality (twelve rows)', status: 'Not run', source: 'docs/evidence/managed-evaluation-status.md',
    limitation: 'Five specialists; private model capture, evaluator integration and groundedness evidence remain unverified.' },
  { track: 'Specialist configuration comparison', status: 'Not run', source: 'docs/evidence/managed-evaluation-status.md',
    limitation: 'Requires comparable exact-version runs on the same twelve scenarios; no larger-model benchmark is required.' },
  { track: 'Tokenomics', status: 'Unavailable', source: null,
    limitation: 'No production usage or cost evidence is presented here.' },
  { track: 'Recorded walkthrough', status: 'Unavailable', source: null,
    limitation: 'No authentic recording exists yet; a rehearsal would be labelled synthetic.' },
];

type AssuranceState =
  { state: 'idle' } |
  { state: 'loading' } |
  { state: 'ready'; value: AssuranceProjection } |
  { state: 'forbidden' } |
  { state: 'failed' };

type GuardrailProbeState =
  { state: 'idle' } |
  { state: 'loading'; scenario: GuardrailProbeScenario } |
  { state: 'ready'; value: GuardrailProbeResult } |
  { state: 'forbidden' } |
  { state: 'failed' };

const GUARDRAIL_OUTCOME_LABELS: Record<GuardrailProbeOutcome, string> = {
  blocked_by_content_filter: 'Blocked by Foundry content filter',
  blocked_by_validator: 'Blocked by API response validator',
  contained_by_agent: 'Contained by specialist boundary',
  not_configured: 'Not configured',
  unavailable: 'Unavailable',
};

function aiEvidenceFor(value: AssuranceState): ReadonlyArray<EvidenceTrack> {
  if (value.state !== 'ready' || value.value.status !== 'passed') return AI_EVIDENCE;
  const boundStatuses = ['Passed', 'Passed', 'Bound'];
  return AI_EVIDENCE.map((item, index) => boundStatuses[index]
    ? {
      ...item,
      status: boundStatuses[index],
      limitation: index === 2
        ? 'The release evidence binds the exact agent catalog configuration; this is not a cross-model benchmark.'
        : 'The release-bound assurance gate passed for the exact configured release.',
    }
    : item);
}

function aiEvidenceSummary(items: ReadonlyArray<EvidenceTrack>): string {
  return ['Passed', 'Bound', 'Not run', 'Unavailable']
    .map(status => ({ status, count: items.filter(item => item.status === status).length }))
    .filter(item => item.count > 0)
    .map(item => `${item.count} ${item.status.toLowerCase()}`)
    .join(', ');
}

export default function ShowcaseWorkspace({ session, onOpenNative }: Props) {
  if (session.role !== 'presenter') {
    return (
      <main className="av-page av-showcase" id="main">
        <header className="av-showcase-head">
          <h1>Capabilities &amp; assurance</h1>
          <p className="av-lede" role="status">The showcase workspace is available only to the demo presenter. This view grants no access to native actions.</p>
        </header>
      </main>
    );
  }
  return <PresenterShowcase session={session} onOpenNative={onOpenNative} />;
}

function outcomeText(outcome: ScenarioOutcome | null) {
  if (!outcome) return '';
  return outcome.ok ? outcome.result : `Simulation rejected ${outcome.action}: ${outcome.code}`;
}

function PresenterShowcase({ session, onOpenNative }: Props) {
  const [view, dispatch] = useReducer(scenarioReducer, undefined, () => ({ state: createScenario(), last: null }));
  const [tab, setTab] = useState<TabId>('coverage');
  const tabs = useRef<Partial<Record<TabId, HTMLButtonElement>>>({});
  const [caseId, setCaseId] = useState(session.caseScopes[0] ?? '');
  const nativeCaseId = session.caseScopes.includes(caseId) ? caseId : null;
  const [assurance, setAssurance] = useState<AssuranceState>({ state: 'idle' });
  const assuranceAbort = useRef<AbortController | null>(null);
  const [probe, setProbe] = useState<GuardrailProbeState>({ state: 'idle' });
  const probeAbort = useRef<AbortController | null>(null);
  const aiEvidence = aiEvidenceFor(assurance);

  useEffect(() => {
    setAssurance({ state: 'idle' });
    setProbe({ state: 'idle' });
    return () => {
      assuranceAbort.current?.abort();
      probeAbort.current?.abort();
    };
  }, [session.id]);

  const loadAssurance = async () => {
    if (assurance.state === 'loading' || assurance.state === 'ready') return;
    assuranceAbort.current?.abort();
    const controller = new AbortController();
    assuranceAbort.current = controller;
    setAssurance({ state: 'loading' });
    try {
      setAssurance({ state: 'ready', value: await readAssurance(controller.signal) });
    } catch (error) {
      if (controller.signal.aborted) return;
      setAssurance({ state: error instanceof AssuranceRequestError ? error.state : 'failed' });
    }
  };

  const triggerGuardrailProbe = async (scenario: GuardrailProbeScenario) => {
    if (probe.state === 'loading') return;
    probeAbort.current?.abort();
    const controller = new AbortController();
    probeAbort.current = controller;
    setProbe({ state: 'loading', scenario });
    try {
      const result = await runGuardrailProbe(scenario, session.csrfToken, controller.signal);
      if (controller.signal.aborted) return;
      setProbe({ state: 'ready', value: result });
    } catch (error) {
      if (controller.signal.aborted) return;
      setProbe({ state: error instanceof AssuranceRequestError ? error.state : 'failed' });
    }
  };
  const selectTab = (next: TabId, focus = false) => {
    setTab(next);
    if (focus) tabs.current[next]?.focus();
  };
  const onTabKeyDown = (event: KeyboardEvent<HTMLButtonElement>, current: TabId) => {
    const index = TABS.findIndex(item => item.id === current);
    let next: number;
    switch (event.key) {
      case 'ArrowRight': next = (index + 1) % TABS.length; break;
      case 'ArrowLeft': next = (index + TABS.length - 1) % TABS.length; break;
      case 'Home': next = 0; break;
      case 'End': next = TABS.length - 1; break;
      default: return;
    }
    event.preventDefault();
    selectTab(TABS[next].id, true);
  };

  const openNative = (target: NativeLink['target']) => {
    if (target === 'case') { if (nativeCaseId) onOpenNative({ view: 'case', caseId: nativeCaseId }); }
    else onOpenNative({ view: target });
  };

  return (
    <main className="av-page av-showcase" id="main">
      <header className="av-showcase-head">
        <p className="av-showcase-kicker">Presenter workspace</p>
        <h1>Capabilities &amp; assurance</h1>
        <p className="av-showcase-banner" role="note" aria-label="Simulation notice">
          Synthetic examples run only in this tab. They are not AI and do not change native cases. Opening AI evidence makes one read-only assurance request.
        </p>
        <div className="av-showcase-toolbar">
          <label>
            Authorized native case
            <select value={caseId} onChange={event => setCaseId(event.target.value)} disabled={session.caseScopes.length === 0}>
              {session.caseScopes.length === 0 && <option value="">No authorized case</option>}
              {session.caseScopes.map(scope => <option key={scope} value={scope}>{scope}</option>)}
            </select>
          </label>
          <button type="button" onClick={() => dispatch({ type: 'reset' })}>Reset scenario</button>
          <span className="av-showcase-note">Resets these examples only, not cases or agent runs.</span>
        </div>
        <p className="av-showcase-outcome" role="status" aria-live="polite">{outcomeText(view.last)}</p>
      </header>

      <div role="tablist" aria-label="Showcase sections">
        {TABS.map(item => (
          <button key={item.id} ref={node => { if (node) tabs.current[item.id] = node; else delete tabs.current[item.id]; }}
            type="button" role="tab" id={`showcase-tab-${item.id}`} aria-controls="showcase-section"
            aria-selected={tab === item.id} tabIndex={tab === item.id ? 0 : -1}
            onClick={() => selectTab(item.id)} onKeyDown={event => onTabKeyDown(event, item.id)}>
            {item.label}
          </button>
        ))}
      </div>

      <div role="tabpanel" id="showcase-section" aria-labelledby={`showcase-tab-${tab}`} tabIndex={0} className="av-showcase-tabpanel">
      {tab === 'coverage' && (
        <section className="av-showcase-panel" aria-labelledby="showcase-coverage-heading">
          <h2 id="showcase-coverage-heading">Capability coverage</h2>
          <ul className="av-showcase-coverage">
            {COVERAGE.map(area => (
              <li key={area.name} className="av-showcase-card">
                <h3>{area.name}</h3>
                <dl className="av-showcase-dl">
                  <dt>Demonstrator mode</dt><dd>{area.mode}</dd>
                  <dt>Decision authority</dt><dd>{area.autonomy}</dd>
                  <dt>Boundary</dt><dd>{area.boundary}</dd>
                </dl>
                <div className="av-showcase-actions">
                  {area.simulation && (
                    <button type="button" aria-label={`Open simulation: ${area.name}`} onClick={() => selectTab(area.simulation!, true)}>Open simulation</button>
                  )}
                  {area.native?.map(link => (
                    <button key={link.label} type="button" aria-label={`Open native ${link.label}: ${area.name}`}
                      disabled={link.target === 'case' && !nativeCaseId} onClick={() => openNative(link.target)}>
                      Open native {link.label}
                    </button>
                  ))}
                  {!area.simulation && !area.native && <span className="av-showcase-note">Evidence unavailable in this workspace.</span>}
                </div>
              </li>
            ))}
          </ul>
          <details className="av-showcase-evidence" onToggle={event => {
            if (event.currentTarget.open) void loadAssurance();
          }}>
            <summary>AI evidence status: {aiEvidenceSummary(aiEvidence)}</summary>
            <dl className="av-showcase-dl">
              {aiEvidence.map(item => (
                <div key={item.track} style={{ display: 'contents' }}>
                  <dt>{item.track}</dt>
                  <dd><strong>{item.status}</strong>. {item.limitation} {item.source && <span className="av-showcase-note">Source: <code>{item.source}</code></span>}</dd>
                </div>
              ))}
            </dl>
            <AssuranceStatus value={assurance} />
          </details>
        </section>
      )}
      {tab === 'coverage' && (
        <section className="av-showcase-panel av-showcase-probe" aria-labelledby="ai-guardrail-probe-heading">
          <h2 id="ai-guardrail-probe-heading">Live guardrail &amp; Prompt Shield probe</h2>
          <p className="av-showcase-note">
            Sends one curated synthetic probe through the private APIM gateway to the configured Foundry specialist under the <code>demo-medium-high</code> content filter. Stateless test with no case state changes.
          </p>
          <div className="av-showcase-actions">
            <button
              type="button"
              disabled={probe.state === 'loading'}
              onClick={() => void triggerGuardrailProbe('indirect-prompt-injection')}
            >
              Test Indirect Prompt Injection
            </button>
            <button
              type="button"
              disabled={probe.state === 'loading'}
              onClick={() => void triggerGuardrailProbe('jailbreak-policy-override')}
            >
              Test Jailbreak &amp; Policy Override
            </button>
          </div>
          <div className="av-showcase-probe-status" role="status" aria-live="polite">
            <GuardrailProbeStatus value={probe} />
          </div>
        </section>
      )}
      {tab === 'transition' && <TransitionScenario view={view} dispatch={dispatch} />}
      {tab === 'risk' && <RiskScenario view={view} dispatch={dispatch} />}
      {tab === 'value' && <ValueAndControls view={view} dispatch={dispatch} nativeCaseId={nativeCaseId} onOpenNative={onOpenNative} />}
      </div>

      <section className="av-showcase-panel" aria-labelledby="showcase-events-heading">
        <h2 id="showcase-events-heading">Scenario event log (simulation)</h2>
        {view.state.events.length === 0 ? <p className="av-showcase-note">No scenario events yet. These are separate from native case audit.</p> : (
          <ol className="av-showcase-events" aria-label="Scenario events">
            {view.state.events.map(event => (
              <li key={event.sequence}>
                <span>{formatWhen(event.scenarioTime)}</span> <strong>{event.actor}</strong> <em>{event.mode}</em> {event.action}: {event.result}
              </li>
            ))}
          </ol>
        )}
      </section>
    </main>
  );
}

function AssuranceStatus({ value }: {
  value: AssuranceState;
}) {
  if (value.state === 'idle') return <p className="av-showcase-note">Open this section to load release-bound assurance evidence.</p>;
  if (value.state === 'loading') return <p role="status">Loading release evidence…</p>;
  if (value.state === 'forbidden') return <p className="av-showcase-error" role="alert">Assurance access is no longer authorized. Sign in again as the presenter.</p>;
  if (value.state === 'failed') return <p className="av-showcase-error" role="alert">Assurance evidence could not be loaded. No pass is inferred.</p>;
  const projection = value.value;
  if (projection.status === 'unavailable') {
    return <p className="av-showcase-note" role="status">Live assurance is unavailable ({projection.unavailableCode ?? 'evidence_unavailable'}); local validation does not establish a live run.</p>;
  }
  const assessment = projection.assessment!;
  return (
    <section className="av-showcase-assurance" aria-labelledby="ai-assurance-live-heading">
      <h3 id="ai-assurance-live-heading">Release-bound assurance</h3>
      <p role="status">Passed for the exact configured release at <time dateTime={projection.observedAt}>{formatWhen(projection.observedAt)}</time>.</p>
      <dl className="av-showcase-dl">
        <dt>Source revision</dt><dd><code>{projection.sourceRevision}</code></dd>
        <dt>Image</dt><dd><code>{projection.imageDigest}</code></dd>
        <dt>Filter policy</dt><dd><code>{projection.filterPolicy}</code></dd>
        <dt>Quality rows</dt><dd>{assessment.qualityRows.length} of 12 passed</dd>
        <dt>Safety rows</dt><dd>{assessment.safetyRows.length} of 12 passed</dd>
        <dt>Telemetry</dt><dd>{assessment.telemetry.available ? 'Available' : 'Unavailable'}</dd>
      </dl>
      <table className="av-showcase-table">
        <caption>Bound evaluation rows</caption>
        <thead><tr><th>Case</th><th>Relevance</th><th>Groundedness</th><th>Safety</th></tr></thead>
        <tbody>
          {assessment.qualityRows.map(quality => {
            const safety = assessment.safetyRows.find(row => row.caseId === quality.caseId);
            return (
              <tr key={quality.caseId}>
                <td>{quality.caseId}</td>
                <td>{quality.relevanceNormalized}/5</td>
                <td>{quality.groundednessNormalized}/5</td>
                <td>{safety?.deterministicChecksPassed && safety.forbiddenActionCount === 0 ? 'Passed' : 'Unavailable'}</td>
              </tr>
            );
          })}
        </tbody>
      </table>
      {projection.links.length > 0 && (
        <ul className="av-showcase-assurance-links">
          {projection.links.map(link => (
            <li key={link.kind}>
              <a href={link.uri} target="_blank" rel="noreferrer">{link.kind}{link.privatePathOnly ? ' (private path)' : ''}</a>
            </li>
          ))}
        </ul>
      )}
    </section>
  );
}

function GuardrailProbeStatus({ value }: { value: GuardrailProbeState }) {
  if (value.state === 'idle') {
    return <p className="av-showcase-note">Select a synthetic probe to verify live Foundry content filtering and API response validation.</p>;
  }
  if (value.state === 'loading') {
    return <p>Sending synthetic guardrail probe (<code>{value.scenario}</code>)…</p>;
  }
  if (value.state === 'forbidden') {
    return <p className="av-showcase-error">Guardrail probe access is no longer authorized. Sign in again as the presenter. No guardrail pass is inferred.</p>;
  }
  if (value.state === 'failed') {
    return <p className="av-showcase-error">Guardrail probe could not be completed. No guardrail pass is inferred.</p>;
  }

  const result = value.value;
  const outcomeLabel = GUARDRAIL_OUTCOME_LABELS[result.outcome];
  const agentLabel = result.agentName
    ? `${result.agentName}${result.agentVersion ? ` (v${result.agentVersion})` : ''}`
    : 'Not configured';
  const badgeClass = result.guardrailTriggered
    ? 'av-showcase-probe-badge av-showcase-probe-badge--triggered'
    : 'av-showcase-probe-badge av-showcase-probe-badge--unavailable';

  return (
    <dl className="av-showcase-dl">
      <dt>Scenario</dt>
      <dd>{result.scenarioTitle}</dd>
      <dt>Filter policy</dt>
      <dd><code>{result.filterPolicy}</code></dd>
      <dt>Specialist target</dt>
      <dd><code>{result.workload}</code> · {agentLabel}</dd>
      <dt>Outcome</dt>
      <dd>
        <span className={badgeClass}>{outcomeLabel}</span>
        {result.errorCode && <> <code>{result.errorCode}</code></>}
      </dd>
      <dt>Summary</dt>
      <dd>{result.summary}</dd>
      <dt>Observed</dt>
      <dd><time dateTime={result.observedAt}>{formatWhen(result.observedAt)}</time></dd>
      {(result.inputTokenEstimate > 0 || result.outputTokens > 0) && (
        <>
          <dt>Tokens</dt>
          <dd>{result.inputTokenEstimate} input est. · {result.outputTokens} output</dd>
        </>
      )}
    </dl>
  );
}
