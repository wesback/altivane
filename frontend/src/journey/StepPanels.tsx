import { useRef, useState, type FormEvent, type ReactNode } from 'react';
import { ApiError, caseUrl, postJson, postPackage, type CaseHistory, type CaseRecord, type ObligationRecord, type Readiness, type ReserveDraft, type Session, type TechnicalReviews } from './api';
import type { AgentRun } from '../agents/agentsApi';
import { actorName, aircraftFor, formatAmount, formatWhen, STEPS, validCurrency, type CaseProgress, type StepDefinition } from './model';
import { ActorGlyph, CheckIcon, DocumentIcon } from './Art';
import ArrivalSources from './ArrivalSources';
import { GateAgentSection } from './GateAgentContext';

export type JourneyData = {
  record: CaseRecord;
  progress: CaseProgress;
  history: CaseHistory | null;
  reviews: TechnicalReviews | null;
  reserve: ReserveDraft | null;
  obligations: ObligationRecord | null;
  readiness: Readiness | null;
  agentRun?: AgentRun | null;
};

export type PanelProps = {
  step: StepDefinition;
  data: JourneyData;
  session: Session;
  onChanged: () => Promise<void> | void;
  onDecisionRecorded?: () => void;
  onOpenAgents?: () => void;
  onSwitchPersona?: (userId: string) => void;
};

export function StepPanel(props: PanelProps) {
  switch (props.step.id) {
    case 'arrival': return <ArrivalPanel {...props} />;
    case 'intake': return <IntakePanel {...props} />;
    case 'technical': return <TechnicalPanel {...props} />;
    case 'finance': return <FinancePanel {...props} />;
    case 'legal': return <LegalPanel {...props} />;
    default: return <ReleasePanel {...props} />;
  }
}

function ArrivalPanel({ data, session, onChanged }: PanelProps) {
  const aircraft = aircraftFor(data.record.caseId);
  return (
    <>
      {data.record.arrival
        ? data.progress.arrivalReady
          ? <Outcome tone="done">Arrival is complete. The case is ready for records intake.</Outcome>
          : <Outcome tone="pending">Arrival is not complete. Retrieve the required sources before continuing.</Outcome>
        : <Outcome tone="done">This aircraft is listed in the return pool.</Outcome>}
      <dl className="av-facts">
        <Fact label="Aircraft" value={`${aircraft.manufacturer} ${aircraft.model}`} />
        <Fact label="Registration" value={aircraft.registration} />
        <Fact label="Serial number" value={aircraft.msn} />
        <Fact label="Engines" value={aircraft.engines} />
        <Fact label="Seats" value={aircraft.seats ? String(aircraft.seats) : 'Not recorded'} />
        <Fact label="Lease return" value={aircraft.returnDate} />
        <Fact label="Outgoing lessee" value={aircraft.outgoingLessee} />
        <Fact label="Next lessee" value={aircraft.nextLessee} />
      </dl>
      {data.record.arrival
        ? <ArrivalSources key={`${data.record.caseId}:${session.id}`} caseId={data.record.caseId} session={session}
            onChanged={onChanged} />
        :         <p className="av-muted">Governed arrival details are not recorded for this case.</p>}
    </>
  );
}

function documentsOf(history: CaseHistory | null) {
  const seen = new Map<string, { documentId: string; version: number; pages: Set<number> }>();
  for (const event of history?.events ?? []) {
    for (const witness of event.witnesses) {
      const entry = seen.get(witness.documentId) ?? { documentId: witness.documentId, version: witness.documentVersion, pages: new Set<number>() };
      entry.pages.add(witness.page);
      seen.set(witness.documentId, entry);
    }
  }
  return [...seen.values()];
}

export function documentTitle(documentId: string) {
  const name = documentId.split('/').pop() ?? documentId;
  const base = name.replace(/\.[a-z0-9]+$/i, '').replace(/[-_]+/g, ' ');
  return base.charAt(0).toUpperCase() + base.slice(1);
}

const DEMO_PACKAGE_FILES = ['engine-identity-record.pdf', 'llp-status-sheet.pdf', 'maintenance-log-extract.pdf'];
// Synthetic records packages served from frontend/public/demo-records; the server only sends registered synthetic text to the model.
const DEMO_PACKAGES: Record<string, string[]> = { 'case-001': DEMO_PACKAGE_FILES, 'case-002': DEMO_PACKAGE_FILES };

type UploadPhase = 'idle' | 'intake';

function IntakePanel({ data, session, onChanged }: PanelProps) {
  const basis = data.record.basis;
  const documents = documentsOf(data.history);
  if (data.progress.states.intake !== 'done') {
    if (session.role !== 'presenter') {
      return (
        <div className="av-handoff">
          <span className="av-handoff-icon"><DocumentIcon /></span>
          <div>
            <strong>Waiting for the records package</strong>
            <p>The outgoing lessee has not delivered the return records yet. The transition lead can upload or submit the records package on their behalf.</p>
          </div>
          <p>Use the role menu to switch to the transition lead.</p>
        </div>
      );
    }
    return <>
      <PackageUpload caseId={data.record.caseId} csrfToken={session.csrfToken} onChanged={onChanged} />
    </>;
  }
  return (
    <>
      <Outcome tone="done">Records package received and pinned as evidence basis version {basis[basis.length - 1].version}.</Outcome>
      {documents.length > 0 && (
        <>
          <h3 className="av-panel-sub">Documents in the package</h3>
          <ul className="av-docs">
            {documents.map((doc) => (
              <li key={doc.documentId}>
                <DocumentIcon />
                <span><strong>{documentTitle(doc.documentId)}</strong><span>Version {doc.version}, cited on page {[...doc.pages].join(', ')}</span></span>
              </li>
            ))}
          </ul>
        </>
      )}
    </>
  );
}

function PackageUpload({ caseId, csrfToken, onChanged }: {
  caseId: string; csrfToken: string; onChanged: PanelProps['onChanged'];
}) {
  const demoFiles = DEMO_PACKAGES[caseId];
  const [phase, setPhase] = useState<UploadPhase>('idle');
  const [error, setError] = useState('');
  const busy = phase !== 'idle';

  async function send(files: File[]) {
    if (files.length === 0) return;
    setError('');
    setPhase('intake');
    try {
      const receipt = await postPackage(caseId, csrfToken, files);
      const refused = receipt.documents.filter((doc) => doc.status !== 'accepted');
      if (refused.length === receipt.documents.length) {
        setError(`No document was accepted: ${refused.map((doc) => `${doc.fileName} (${doc.reason})`).join(', ')}.`);
      }
      await onChanged();
    } catch (caught) {
      setError(caught instanceof ApiError && caught.status === 429
        ? 'Another package is being processed. Try again in a minute.'
        : caught instanceof Error ? caught.message : 'The package could not be sent.');
    } finally {
      setPhase('idle');
    }
  }

  async function sendDemo() {
    setError('');
    try {
      const files = await Promise.all(demoFiles.map(async (name) => {
        const response = await fetch(`/demo-records/${caseId}/${name}`);
        if (!response.ok) throw new Error(`The document ${name} could not be loaded.`);
        return new File([await response.blob()], name, { type: 'application/pdf' });
      }));
      await send(files);
    } catch (caught) {
      setError(caught instanceof Error ? caught.message : 'The records package could not be loaded.');
    }
  }

  return (
    <div className="av-upload">
      <div className="av-upload-head">
        <span className="av-handoff-icon"><DocumentIcon /></span>
        <div>
          <strong>Send the return records package</strong>
          <p>Stand in for the outgoing lessee. Intake parses and pins every accepted PDF. Uploading does not start a specialist run.</p>
        </div>
      </div>
      {demoFiles && (
        <ul className="av-docs" aria-label="Return records package">
          {demoFiles.map((name) => (
            <li key={name}><DocumentIcon /><span><strong>{documentTitle(name)}</strong><span>PDF, 1 page</span></span></li>
          ))}
        </ul>
      )}
      <ol className="av-upload-stages" aria-live="polite">
        <li className={phase === 'intake' ? 'is-active' : ''}>
          <ActorGlyph actor="rules" size={14} /> Intake parses and pins the documents
        </li>
        <li><ActorGlyph actor="human" size={14} /> A technical reviewer decides</li>
      </ol>
      <div className="av-upload-actions">
        {demoFiles && (
          <button type="button" className="av-button av-button-primary" disabled={busy} onClick={() => void sendDemo()}>
            {phase === 'intake' ? 'Parsing documents…' : 'Submit return records package'}
          </button>
        )}
        <label className={`av-button ${demoFiles ? 'av-button-secondary' : 'av-button-primary'}${busy ? ' is-disabled' : ''}`}>
          {!demoFiles && busy ? 'Parsing documents…' : 'Upload PDFs…'}
          <input className="av-visually-hidden" type="file" accept="application/pdf,.pdf" multiple disabled={busy}
            onChange={(event) => { const files = [...(event.target.files ?? [])]; event.target.value = ''; void send(files); }} />
        </label>
      </div>
      <p className="av-footnote">Accepted PDFs are pinned as case evidence. Uploading does not call an AI model; authorized specialist runs are a separate action.</p>
      {error && <p className="av-notice av-notice-alert" role="alert">{error}</p>}
    </div>
  );
}

function TechnicalPanel(props: PanelProps) {
  const { data, session, step } = props;
  const current = [...(data.reviews?.decisions ?? [])].reverse().find((decision) =>
    decision.current && decision.actor !== 'demo-seeder' && decision.decision === data.progress.technical);
  const state = data.progress.states.technical;
  const ready = data.progress.states.intake === 'done';
  return (
    <>
      {current ? (
        <Decision accepted={current.decision === 'accept'} who={actorName(current.actor ?? 'reviewer')} at={current.at}
          verb={current.decision === 'accept' ? 'Accepted the technical review' : 'Rejected the technical review'} reason={current.reason} />
      ) : data.progress.technical && (
        <Decision accepted={data.progress.technical === 'accept'} who="Technical reviewer" at={null}
          verb={data.progress.technical === 'accept' ? 'Accepted the technical review' : 'Rejected the technical review'} reason={null} />
      )}
      {!ready && <Empty title="Waiting for the records package">The technical review opens after the package is received and pinned.</Empty>}
      <GateAgentSection gateId="technical" run={data.agentRun} session={session} onChanged={props.onChanged} onOpenAgents={props.onOpenAgents} onSwitchPersona={props.onSwitchPersona} />
      {ready && data.progress.decisionStatusKnown && state !== 'done' && (
        session.role === step.ownerRole ? (
          <DecisionForm
            onStale={props.onChanged}
            title="Your decision"
            hint="Review the return records and any advisory specialist results, then record your decision. The case moves on only if you accept."
            options={[{ value: 'accept', label: 'Accept technical review', tone: 'primary' }, { value: 'reject', label: 'Reject technical review', tone: 'danger' }]}
            onSubmit={async (decision, reason) => {
              await postJson(caseUrl(data.record.caseId, '/technical-reviews'), session.csrfToken, {
                expectedRevision: data.record.revision,
                expectedBasisVersion: data.reviews?.basisVersion ?? data.record.basis[data.record.basis.length - 1]?.version ?? 0,
                decision,
                reason,
              });
              props.onDecisionRecorded?.();
              await props.onChanged();
            }}
          />
        ) : <HandOff {...props} />
      )}
    </>
  );
}

function FinancePanel(props: PanelProps) {
  const { data, session, step } = props;
  const reserve = data.reserve;
  const state = data.progress.states.finance;
  const ready = data.progress.technical === 'accept';
  const canApprove = (reserve?.status === 2 || reserve?.status === 'ReadyForReview') && Boolean(reserve.reviewBasisFingerprint);
  const currencies = reserve?.lines.map((line) => validCurrency(line.currency)) ?? [];
  const mixedCurrencies = new Set(currencies.filter((currency) => currency !== null)).size > 1;
  const totalCurrency = currencies.length > 0 && currencies.every((currency) => currency && currency === currencies[0])
    ? currencies[0] : null;
  return (
    <>
      {data.progress.finance && (
        <Decision accepted={data.progress.finance === 'approve'} who="Finance reviewer" at={null}
          verb={data.progress.finance === 'approve' ? 'Approved the maintenance reserve' : 'Returned the reserve for correction'} reason={null} />
      )}
      {reserve ? (
        <div className="av-reserve">
          <div className="av-reserve-head">
            <span><ActorGlyph actor="rules" size={14} /> Calculated by contract rules for {reserve.period}</span>
            <strong>{mixedCurrencies ? 'Not comparable: mixed currencies'
              : reserve.payableTotal !== null ? formatAmount(reserve.payableTotal, totalCurrency) : 'Not calculable'}</strong>
          </div>
          <table className="av-table">
            <thead><tr><th scope="col">Contract line</th><th scope="col">Units</th><th scope="col">Rate</th><th scope="col">Amount</th></tr></thead>
            <tbody>
              {reserve.lines.map((line) => (
                <tr key={line.contractLine}>
                  <th scope="row">{line.contractLine}</th>
                  <td>{line.unitsExact ?? `${line.units} (exact units unavailable)`}</td>
                  <td>{line.unitRateExact ?? `${line.unitRate} (exact rate unavailable)`} {validCurrency(line.currency) ?? '(currency unavailable)'} / {line.unit ?? 'unit unspecified'}</td>
                  <td>{formatAmount(line.amount, line.currency)}</td>
                </tr>
              ))}
            </tbody>
          </table>
          {reserve.blockers.length > 0 && (
            <ul className="av-issues">{reserve.blockers.map((blocker) => <li key={blocker.code}>{blocker.detail}</li>)}</ul>
          )}
          {reserve.blockers.some((blocker) => blocker.code === 'source_stale') && (
            <p className="av-footnote">
              The Finance gate is open, but this reserve cannot be calculated or approved until the required source evidence is current.
              You can return it for correction with a reason.
            </p>
          )}
          <p className="av-footnote">{reserve.calculationBasis}</p>
        </div>
      ) : (
        <Empty title="No reserve worksheet">The finance view of this aircraft is not available to your persona.</Empty>
      )}
      <GateAgentSection gateId="finance" run={data.agentRun} session={session} onChanged={props.onChanged} onOpenAgents={props.onOpenAgents} onSwitchPersona={props.onSwitchPersona} />
      {!ready && <Empty title="Waiting for technical review">Finance starts once a technical reviewer has accepted the findings.</Empty>}
      {ready && state !== 'done' && reserve && (
        session.role === step.ownerRole ? (
          <DecisionForm
            onStale={props.onChanged}
            title="Your decision"
            hint={canApprove ? 'Approve the reserve to pass the aircraft to legal, or return it with a reason.'
              : 'Approval is unavailable until the calculation is ready for review. You can return it with a reason.'}
            options={[{ value: 'approve', label: 'Approve reserve', tone: 'primary', disabled: !canApprove }, { value: 'return', label: 'Return for correction', tone: 'danger' }]}
            onSubmit={async (decision, reason) => {
              await postJson(caseUrl(data.record.caseId, '/reserve/decisions'), session.csrfToken,
                { expectedRevision: data.record.revision, decision, reason, expectedReviewBasisFingerprint: reserve.reviewBasisFingerprint });
              props.onDecisionRecorded?.();
              await props.onChanged();
            }}
          />
        ) : <HandOff {...props} />
      )}
    </>
  );
}

const REASONS: Record<string, string> = {
  source_basis_missing: 'No evidence basis has been recorded for this aircraft yet.',
  source_basis_invalid: 'The evidence basis is not yet pinned to the contract source records.',
  source_conflict: 'Two sources disagree about this obligation.',
  source_stale: 'The evidence is older than the current records.',
  source_unavailable: 'A source record could not be read.',
  contracts_record_missing: 'The lease contract record is missing.',
  contracts_clause_invalid: 'The return clause in the lease could not be read.',
  notice_window_start_missing_or_invalid: 'The notice window start date is missing.',
  notice_window_end_missing_or_invalid: 'The notice window end date is missing.',
};
const OBLIGATION_STATES = ['Blocked', 'Needs review', 'At risk', 'Evidenced', 'Accepted'];

function LegalPanel(props: PanelProps) {
  const { data, session, step } = props;
  const obligations = data.obligations;
  const ready = data.progress.finance === 'approve' && data.progress.technical === 'accept';
  const draft = obligations?.drafts.find((item) => item.status === 0 || item.status === 'Current');
  const stateLabel = obligations ? (typeof obligations.state === 'number' ? OBLIGATION_STATES[obligations.state] : String(obligations.state)) : null;
  return (
    <>
      {data.progress.legal && (
        <Decision accepted={data.progress.legal === 'signed-off'} who="Legal reviewer" at={null}
          verb={data.progress.legal === 'signed-off' ? 'Signed off the return obligations' : 'Rejected the return obligations'} reason={null} />
      )}
      {obligations ? (
        <div className="av-obligation">
          <div className="av-reserve-head">
            <span><ActorGlyph actor="rules" size={14} /> Obligations evaluated by contract rules</span>
            <span className={`av-pill av-pill-${stateLabel === 'Accepted' || stateLabel === 'Evidenced' ? 'green' : 'alert'}`}>{stateLabel}</span>
          </div>
          {obligations.reasons.length > 0 && (
            <ul className="av-issues">{obligations.reasons.map((reason) => <li key={reason}>{REASONS[reason] ?? reason.replace(/_/g, ' ')}</li>)}</ul>
          )}
          {draft && obligations.reviewBasisFingerprint && draft.body && <p>{draft.body}</p>}
          {draft && obligations.reviewBasisFingerprint && obligations.reasons.length > 0 && (
            <p className="av-footnote">The rules could not confirm every item, so the decision rests with the legal reviewer: sign off with a reason, or reject.</p>
          )}
          <p className="av-footnote">No notice is ever sent automatically. A legal reviewer signs off a current notice draft.</p>
        </div>
      ) : (
        <Empty title="Obligations not available">The legal view of this aircraft is not available to your persona.</Empty>
      )}
      <GateAgentSection gateId="legal" run={data.agentRun} session={session} onChanged={props.onChanged} onOpenAgents={props.onOpenAgents} onSwitchPersona={props.onSwitchPersona} />
      {!ready && <Empty title="Waiting for finance">Legal review starts once the maintenance reserve is approved.</Empty>}
      {ready && data.progress.states.legal !== 'done' && (
        session.role !== step.ownerRole ? <HandOff {...props} /> : draft && obligations?.reviewBasisFingerprint ? (
          <DecisionForm
            onStale={props.onChanged}
            title="Your sign-off"
            hint="Sign off the notice draft, or reject it with a reason."
            options={[{ value: 'signed-off', label: 'Sign off', tone: 'primary' }, { value: 'rejected', label: 'Reject', tone: 'danger' }]}
            onSubmit={async (decision, reason) => {
              await postJson(caseUrl(data.record.caseId, `/obligations/${encodeURIComponent(draft.obligationId)}/decisions`), session.csrfToken,
                { expectedRevision: data.record.revision, decision, reason, expectedDraftId: draft.id,
                  expectedReviewBasisFingerprint: obligations.reviewBasisFingerprint });
              props.onDecisionRecorded?.();
              await props.onChanged();
            }}
          />
        ) : (
          <Outcome tone="alert">Sign-off is blocked until the rules produce a current notice draft. Resolve the items above first.</Outcome>
        )
      )}
    </>
  );
}

function ReleasePanel(props: PanelProps) {
  const { data, session, step } = props;
  const gates = STEPS.filter((item) => item.id !== 'release');
  const allDone = gates.every((item) => data.progress.states[item.id] === 'done');
  const ready = allDone && data.progress.decisionStatusKnown && data.progress.releaseBlockers?.length === 0;
  const aircraft = aircraftFor(data.record.caseId);
  const release = [...data.record.audit].reverse().find((item) => item.action === 'aircraft.released');
  const blockerLabels: Record<string, string> = {
    technical_review_not_accepted: 'A current technical review acceptance is required.',
    reserve_not_approved: 'A current finance reserve approval is required.',
    obligations_not_signed_off: 'A current legal notice sign-off is required.',
  };
  return (
    <>
      {release ? (
        <>
          <Outcome tone="done">Release decision for {aircraft.registration} to {aircraft.nextLessee} was recorded in the audit trail.</Outcome>
          <Decision accepted who="Transition lead" at={release.at} verb={`Release recorded for ${aircraft.nextLessee}`} reason={noteOf(release.detail)} />
        </>
      ) : ready
        ? <Outcome tone="done">Required decisions are current. {aircraft.registration} is ready for release sign-off to {aircraft.nextLessee}.</Outcome>
        : <Outcome tone="pending">Release sign-off opens when the workflow and required decisions are ready.</Outcome>}
      <ul className="av-checklist">
        {gates.map((item) => {
          const state = data.progress.states[item.id];
          return (
            <li key={item.id} className={`is-${state}`}>
              <span className="av-checklist-box">{state === 'done' ? <CheckIcon /> : null}</span>
              <span>{item.title}</span>
              <span className="av-checklist-state">{state === 'done' ? 'Passed' : state === 'returned' ? 'Returned' : state === 'current' ? 'In progress' : 'Not started'}</span>
            </li>
          );
        })}
      </ul>
      <GateAgentSection gateId="release" run={data.agentRun} session={session} onChanged={props.onChanged} onOpenAgents={props.onOpenAgents} onSwitchPersona={props.onSwitchPersona} />
      {!release && data.progress.releaseBlockers && data.progress.releaseBlockers.length > 0 && (
        <div role="status"><strong>Release blockers</strong>
          <ul>{data.progress.releaseBlockers.map((code) => <li key={code}>{blockerLabels[code] ?? code}</li>)}</ul>
        </div>
      )}
      {data.readiness && !release && typeof data.readiness.gapsFound === 'number' && (
        <p className="av-footnote">Assessment records gaps: {data.readiness.gapsFound}. This counts missing-requirement claims in Request assessments; illustrative briefing findings are a separate population.</p>
      )}
      {ready && !release && (
        session.role !== step.ownerRole ? <HandOff {...props} /> : (
          <ReleaseForm
            nextLessee={aircraft.nextLessee}
            onStale={props.onChanged}
            onSubmit={async (note) => {
              await postJson(caseUrl(data.record.caseId, '/release'), session.csrfToken, { expectedRevision: data.record.revision, note });
              await props.onChanged();
            }}
          />
        )
      )}
    </>
  );
}

function noteOf(detail: string): string | null {
  try {
    const parsed = JSON.parse(detail) as { note?: unknown };
    return typeof parsed.note === 'string' ? parsed.note : null;
  } catch {
    return null;
  }
}

function ReleaseForm({ nextLessee, onSubmit, onStale }: { nextLessee: string; onSubmit: (note: string) => Promise<void>; onStale: () => Promise<void> | void }) {
  const [note, setNote] = useState('');
  const [error, setError] = useState('');
  const [busy, setBusy] = useState(false);

  async function submit(event: FormEvent) {
    event.preventDefault();
    if (!note.trim()) { setError('Add a short handover note. It is kept in the audit trail.'); return; }
    setBusy(true);
    setError('');
    try {
      await onSubmit(note.trim());
    } catch (caught) {
      if (caught instanceof ApiError && caught.status === 409) await onStale();
      setError(caught instanceof Error ? caught.message : 'The release could not be saved.');
    } finally {
      setBusy(false);
    }
  }

  return (
    <form className="av-decision-form" onSubmit={submit} aria-label="Release the aircraft">
      <div className="av-decision-form-head">
        <ActorGlyph actor="human" size={18} />
        <div><strong>Your release decision</strong><p>Recording the release decision appends a signed audit entry; external handover dispatch is handled separately.</p></div>
      </div>
      <label className="av-field">
        <span>Handover note</span>
        <textarea rows={3} value={note} maxLength={500} onChange={(event) => setNote(event.target.value)} placeholder="Anything the next lessee should know?" />
      </label>
      {error && <p className="av-notice av-notice-alert" role="alert">{error}</p>}
      <button className="av-button av-button-primary" type="submit" disabled={busy}>{busy ? 'Releasing…' : `Release to ${nextLessee}`}</button>
    </form>
  );
}

function HandOff({ step }: PanelProps) {
  return (
    <div className="av-handoff">
      <span className={`av-handoff-icon`}><ActorGlyph actor="human" size={20} /></span>
      <div>
        <strong>Waiting for the {step.owner.toLowerCase()}</strong>
        <p>This is a human-in-the-loop gate. Only the {step.owner.toLowerCase()} can record this decision.</p>
      </div>
      <p>Use the role menu to switch to the required reviewer.</p>
    </div>
  );
}

type Option = { value: string; label: string; tone: 'primary' | 'danger'; disabled?: boolean };

function DecisionForm({ title, hint, options, onSubmit, onStale }: { title: string; hint: string; options: Option[]; onSubmit: (decision: string, reason: string) => Promise<void>; onStale: () => Promise<void> | void }) {
  const [decision, setDecision] = useState<string | null>(null);
  const [reason, setReason] = useState('');
  const [error, setError] = useState('');
  const [busy, setBusy] = useState(false);

  async function submit(event: FormEvent) {
    event.preventDefault();
    if (!decision || !options.some((option) => option.value === decision && !option.disabled)) {
      setError('Choose an available decision.');
      return;
    }
    if (!reason.trim()) { setError('Add a short reason. It is kept in the audit trail.'); return; }
    setBusy(true);
    setError('');
    try {
      await onSubmit(decision, reason.trim());
    } catch (caught) {
      if (caught instanceof ApiError && caught.status === 409) await onStale();
      setError(caught instanceof ApiError && caught.status === 409
        ? 'Someone changed this case. Refresh and review the current version before deciding again.'
        : caught instanceof Error ? caught.message : 'The decision could not be saved.');
    } finally {
      setBusy(false);
    }
  }

  return (
    <form className="av-decision-form" onSubmit={submit}>
      <div className="av-decision-form-head">
        <ActorGlyph actor="human" size={18} />
        <div><strong>{title}</strong><p>{hint}</p></div>
      </div>
      <fieldset className="av-segmented">
        <legend className="av-visually-hidden">Decision</legend>
        {options.map((option) => (
          <label key={option.value} className={`av-segment av-segment-${option.tone}${decision === option.value ? ' is-selected' : ''}`}>
            <input type="radio" name="decision" value={option.value} checked={decision === option.value} disabled={option.disabled} onChange={() => setDecision(option.value)} />
            {option.label}
          </label>
        ))}
      </fieldset>
      <label className="av-field">
        <span>Reason</span>
        <textarea rows={3} value={reason} maxLength={500} onChange={(event) => setReason(event.target.value)} placeholder="What did you check?" />
      </label>
      {error && <p className="av-notice av-notice-alert" role="alert">{error}</p>}
      <button className="av-button av-button-primary" type="submit"
        disabled={busy || !decision || !reason.trim() || Boolean(options.find((option) => option.value === decision)?.disabled)}>
        {busy ? 'Saving…' : 'Record decision'}
      </button>
    </form>
  );
}

function Decision({ accepted, who, at, verb, reason }: { accepted: boolean; who: string; at: string | null | undefined; verb: string; reason: string | null | undefined }) {
  return (
    <div className={`av-decision ${accepted ? 'is-accepted' : 'is-returned'}`}>
      <span className="av-decision-icon"><ActorGlyph actor="human" size={18} /></span>
      <div>
        <strong>{verb}</strong>
        <p>{who}{at ? `, ${formatWhen(at)}` : ''}</p>
        {reason && <blockquote>{reason}</blockquote>}
      </div>
    </div>
  );
}

function Outcome({ tone, children }: { tone: 'done' | 'ai' | 'pending' | 'alert'; children: ReactNode }) {
  return (
    <p className={`av-outcome av-outcome-${tone}`}>
      {tone === 'done' ? <CheckIcon /> : tone === 'ai' ? <ActorGlyph actor="ai" size={14} /> : null}
      {children}
    </p>
  );
}

function Empty({ title, children }: { title: string; children: ReactNode }) {
  return (
    <div className="av-empty">
      <strong>{title}</strong>
      <p>{children}</p>
    </div>
  );
}

function Fact({ label, value }: { label: string; value: string }) {
  return <div><dt>{label}</dt><dd>{value}</dd></div>;
}
