import { useState } from 'react';
import {
  DomainIcon,
  FlowIcon,
  StageIcon,
  type SourceDomainId,
  type StageIconId,
} from './DataFlowIcons';
import './dataFlowWalkthrough.css';

type Flow = 'sources' | 'pdf';

interface SourceExample {
  name: string;
  detail: string;
}

interface SourceDomain {
  id: SourceDomainId;
  name: string;
  capability: string;
  summary: string;
  examples: SourceExample[];
}

interface StageItem {
  text: string;
  icon: StageIconId;
}

const sourceSystems: SourceDomain[] = [
  {
    id: 'technical',
    name: 'Technical',
    capability: 'Airworthiness data',
    summary: 'Flight logs, component applicability, and aircraft technical records.',
    examples: [
      { name: 'Technical log repository', detail: 'Flight and component records for review.' },
      { name: 'Component register', detail: 'Component identity and history references.' },
      { name: 'Asset records archive', detail: 'Return context and technical records.' },
    ],
  },
  {
    id: 'maintenance',
    name: 'Maintenance',
    capability: 'Work packages',
    summary: 'Maintenance planning, execution, engineering, and documentation.',
    examples: [
      { name: 'Maintenance work planner', detail: 'Example work packages and task status.' },
      { name: 'Repair records archive', detail: 'Example maintenance and inspection documents.' },
    ],
  },
  {
    id: 'finance',
    name: 'Finance',
    capability: 'Lease and billing',
    summary: 'Accounting, invoicing, payments, billing, and maintenance-reserve context.',
    examples: [
      { name: 'Lease billing ledger', detail: 'Illustrative billing and payment records.' },
      { name: 'Reserve records register', detail: 'Illustrative maintenance-reserve records.' },
    ],
  },
  {
    id: 'records',
    name: 'Records',
    capability: 'Document stores',
    summary: 'Document libraries and records governance are related, distinct capabilities.',
    examples: [
      { name: 'Document library', detail: 'Example document storage and versioning.' },
      { name: 'Records-retention register', detail: 'Example record and retention references.' },
    ],
  },
  {
    id: 'contracts',
    name: 'Contracts',
    capability: 'Obligations',
    summary: 'Aircraft lease obligations and enterprise contract-lifecycle management.',
    examples: [
      { name: 'Lease obligation register', detail: 'Illustrative lease terms and return conditions.' },
      { name: 'Contract review workspace', detail: 'Example contract and obligation references.' },
    ],
  },
];

const sourceStages: StageItem[] = [
  { icon: 'auth', text: 'Check the signed-in user’s authorization and case scope.' },
  { icon: 'adapter', text: 'Read permitted synthetic records from the five fixture-backed source adapters.' },
  { icon: 'pin', text: 'Pin permitted evidence references to the case evidence basis.' },
  { icon: 'audit', text: 'Record an audit receipt and updated case revision.' },
];

const pdfStages: StageItem[] = [
  { icon: 'upload', text: 'Upload a PDF records package for the case.' },
  { icon: 'validate', text: 'The server validates and parses the documents.' },
  { icon: 'pin', text: 'Accepted documents are pinned as evidence.' },
  { icon: 'boundary', text: 'Package upload does not start a specialist run or send document text to a model.' },
  { icon: 'review', text: 'A technical-review work item opens so a person can review the records.' },
];

export default function DataFlowWalkthrough() {
  const [flow, setFlow] = useState<Flow>('sources');

  return (
    <main className="av-page av-data-flows" id="main">
      <header className="av-data-flows-head">
        <p className="av-data-flows-kicker">Source architecture · governed evidence intake</p>
        <h1>Connected systems</h1>
        <p className="av-lede">
          This synthetic demo illustrates two separate ways evidence enters a case. No external source system is connected.
        </p>
      </header>

      <nav className="av-data-flow-controls" aria-label="Evidence flow">
        <button type="button" aria-pressed={flow === 'sources'} onClick={() => setFlow('sources')}>
          <FlowIcon flow="sources" />
          <span>Source-system retrieval</span>
        </button>
        <button type="button" aria-pressed={flow === 'pdf'} onClick={() => setFlow('pdf')}>
          <FlowIcon flow="pdf" />
          <span>Uploaded PDF intake</span>
        </button>
      </nav>

      {flow === 'sources' ? (
        <section className="av-data-flow-panel" aria-labelledby="source-flow-heading">
          <div className="av-data-flow-panel-head">
            <div>
              <h2 id="source-flow-heading">Source-system retrieval</h2>
              <p>Read-only adapters expose authorized synthetic fixture records per role. The systems below are illustrative, not live integrations.</p>
            </div>
            <span className="av-data-flow-landscape-label">Integration architecture</span>
          </div>

          <div className="av-df-architecture">
            <div className="av-df-coordination-banner">
              <div className="av-df-coordination-copy">
                <p className="av-df-coordination-kicker">
                  Coordination layer · owns workflow state and decisions
                </p>
                <p className="av-df-coordination-pillars">
                  Evidence · Discrepancies · Obligations · Approvals · Transition dependencies
                </p>
              </div>
              <span className="av-df-coordination-pill">Fixture-backed source adapters</span>
            </div>

            <div className="av-df-connectors" aria-hidden="true">
              {sourceSystems.map((source) => (
                <div key={source.id} className="av-df-connector-stem">
                  <span className="av-df-connector-node" />
                </div>
              ))}
            </div>

            <ul className="av-data-flow-landscape" aria-label="Source domains">
              {sourceSystems.map((source) => (
                <li key={source.id}>
                  <article className="av-source-card av-data-flow-source-card" aria-labelledby={`source-domain-${source.id}`}>
                    <header className="av-data-flow-source-head">
                      <span className="av-df-domain-icon" aria-hidden="true">
                        <DomainIcon domain={source.id} />
                      </span>
                      <div className="av-df-domain-titles">
                        <h3 id={`source-domain-${source.id}`}>{source.name}</h3>
                        <p className="av-df-domain-capability">{source.capability}</p>
                      </div>
                    </header>
                    <p className="av-data-flow-source-summary">{source.summary}</p>
                    <div className="av-df-products-block">
                      <p className="av-df-products-heading">Illustrative source types</p>
                      <ul className="av-data-flow-products">
                        {source.examples.map((example) => (
                          <li key={example.name}>
                            <div className="av-df-product-row">
                              <span className="av-df-sys-badge" aria-hidden="true">
                                <DomainIcon domain={source.id} />
                              </span>
                              <span className="av-df-product-name">{example.name}</span>
                            </div>
                            <p>{example.detail}</p>
                          </li>
                        ))}
                      </ul>
                    </div>
                  </article>
                </li>
              ))}
            </ul>

            <p className="av-df-principle">
              These source types are examples. The demo reads synthetic fixtures, not external platforms.
            </p>
          </div>

          <div className="av-df-stages-section">
            <h3>Retrieval stages</h3>
            <ol className="av-data-flow-stages av-df-stages-4" aria-label="Source retrieval stages">
              {sourceStages.map((stage) => (
                <li key={stage.text}>
                  <span className="av-df-stage-icon" aria-hidden="true">
                    <StageIcon icon={stage.icon} />
                  </span>
                  <span className="av-df-stage-text">{stage.text}</span>
                </li>
              ))}
            </ol>
          </div>
        </section>
      ) : (
        <section className="av-data-flow-panel" aria-labelledby="pdf-flow-heading">
          <div className="av-data-flow-panel-head">
            <div>
              <h2 id="pdf-flow-heading">Uploaded PDF intake</h2>
              <p>The server validates and parses an uploaded package, then pins accepted documents as evidence. Specialist runs are a separate action and use authorized source records; a human technical review does not depend on an agent run.</p>
            </div>
            <span className="av-data-flow-landscape-label">Human-in-the-loop intake</span>
          </div>

          <div className="av-df-coordination-banner av-df-intake-banner">
            <div className="av-df-coordination-copy">
              <p className="av-df-coordination-kicker">
                Document intake · validated before review
              </p>
              <p className="av-df-coordination-pillars">
                Upload · Server validation &amp; parsing · Evidence pinning · Human technical review
              </p>
            </div>
            <span className="av-df-coordination-pill">No model call on upload</span>
          </div>

          <div className="av-df-stages-section">
            <h3>Intake stages</h3>
            <ol className="av-data-flow-stages av-df-stages-5" aria-label="PDF intake stages">
              {pdfStages.map((stage) => (
                <li key={stage.text}>
                  <span className="av-df-stage-icon" aria-hidden="true">
                    <StageIcon icon={stage.icon} />
                  </span>
                  <span className="av-df-stage-text">{stage.text}</span>
                </li>
              ))}
            </ol>
          </div>
        </section>
      )}
    </main>
  );
}
