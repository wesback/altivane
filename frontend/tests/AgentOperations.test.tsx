import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, describe, expect, it, vi } from 'vitest';
import AgentOperations from '../src/agents/AgentOperations';
import type { AgentRun, Fleet } from '../src/agents/agentsApi';
import { SPECIALIST_WORKLOADS } from '../src/journey/specialistApi';

const session = (role: string) => ({ id: role, displayName: role, role, caseScopes: ['cp-case-b'], csrfToken: `csrf-${role}` });

const fleet: Fleet = {
  supervisor: { id: 'return-supervisor', name: 'Return Supervisor', role: 'Sequences specialists.' },
  agents: [
    { id: 'utilisation-reserves', name: 'Utilisation & Reserves Agent', owns: 'Reserves', autonomy: 'L3', autonomyLabel: 'L3 - simulated invoice after finance approval',
      tools: ['billing'], actionKinds: ['invoice.issue'], approvalRole: 'finance-reviewer', recommendationDeciders: [],
      guardrails: ['Only the exact evidence-bound draft can be approved.'] },
    { id: 'records-digitisation', name: 'Records Digitisation Agent', owns: 'Records', autonomy: 'L4', autonomyLabel: 'L4 - autonomous',
      tools: ['ocr'], actionKinds: ['records.request-missing'], approvalRole: null, recommendationDeciders: [],
      guardrails: ['The agent never certifies airworthiness or releases an aircraft.'] },
    { id: 'transition-planning', name: 'Transition Planning Agent', owns: 'Transition options', autonomy: 'L2', autonomyLabel: 'L2 - recommend',
      tools: ['partner quotes'], actionKinds: ['mro.book-slot'], approvalRole: null, recommendationDeciders: ['presenter', 'executive'],
      guardrails: ['Recording a slot choice does not place a hold or contact a partner.'] },
    { id: 'credit-sanctions-monitoring', name: 'Credit & Sanctions Monitoring Agent', owns: 'Synthetic flags and risk score', autonomy: 'L2',
      autonomyLabel: 'L2 - recommend', tools: ['sanctions screening'], actionKinds: ['counterparty.restrict'], approvalRole: null,
      recommendationDeciders: ['executive', 'finance-reviewer'],
      guardrails: ['Synthetic screening is event-triggered, not live or continuous.'] },
    { id: 'contract-compliance', name: 'Contract Compliance Agent', owns: 'Contract notice drafts', autonomy: 'L3',
      autonomyLabel: 'L3 - simulated notice after legal approval', tools: ['contracts'], actionKinds: ['notice.send'],
      approvalRole: 'legal-reviewer', recommendationDeciders: [], guardrails: ['No notice is sent without legal review.'] },
  ],
  watchlist: { provider: 'Synthetic watchlist', version: 1, publishedOn: '2026-10-01', hasNext: true },
  cases: [{ caseId: 'cp-case-b', aircraft: 'SYN-B', category: 'B', lessee: 'Lessee B', returnDate: '2026-10-20', latestRun: null }],
};

const run: AgentRun = {
  runId: 'RUN-cp-case-b-001', caseId: 'cp-case-b', aircraft: 'SYN-B', lessee: 'Lessee B', trigger: 'manual', startedAt: '2026-10-14T00:00:00Z',
  watchlistVersion: 1, outcome: 'Two drafts await human approval.',
  agents: [{ agentId: 'utilisation-reserves', name: 'Utilisation & Reserves Agent', autonomy: 'L3', status: 'awaiting-approval', headline: 'Invoice drafted.' }],
  steps: [{ sequence: 1, agentId: 'return-supervisor', kind: 'plan', summary: 'Plan the run.' }],
  handoffs: [{ sequence: 2, from: 'utilisation-reserves', to: 'contract-compliance', topic: 'arrears', summary: 'Arrears found.' }],
  findings: [{ id: 'MR-01-1', agentId: 'utilisation-reserves', severity: 'blocking', rule: 'MR-01', summary: 'Reported hours differ.', evidence: [] }],
  actions: [{ id: 'ACT-1', caseId: 'cp-case-b', agentId: 'utilisation-reserves', kind: 'invoice.issue', title: 'Maintenance reserve invoice', body: 'Arrears.',
    amount: 13312.5, currency: 'USD', policyOutcome: 'approval-required', approvalRole: 'finance-reviewer', evidenceHash: 'hash-1', evidence: [], caveats: [],
    status: 'pending-approval', decidedBy: null, decisionReason: null, outboxId: null }],
  recommendations: [], partnerMessages: [],
  route: 'transition-planning', screeningStatus: 'clear', aiStatus: 'not-requested', aiRunId: null, advisories: [],
  approvalStatus: 'pending', approvalExpiresAt: '2026-10-14T00:30:00Z',
};

function stubApi() {
  const fetchMock = vi.fn(async (url: string, init?: RequestInit) => {
    const body = url === '/api/agents' ? fleet
      : url === '/api/agents/outbox' ? { simulatedDelivery: true, items: [] }
        : url.endsWith('/agent-runs/latest') ? run
          : init?.method === 'POST' ? run.actions[0] : {};
    return new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });
  });
  vi.stubGlobal('fetch', fetchMock);
  return fetchMock;
}

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('agent operations', () => {
  it('distinguishes unavailable screening from an open alert and reports failed re-screening', async () => {
    const unavailable: AgentRun = { ...run, route: 'screening-unavailable-hold', screeningStatus: 'unavailable' };
    vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
      const body = url === '/api/agents' ? fleet
        : url === '/api/agents/outbox' ? { simulatedDelivery: true, items: [] }
          : init?.method === 'POST' ? { version: 2, rescreened: [{ caseId: 'cp-case-b', runId: run.runId, alerts: 0, screeningStatus: 'unavailable' }] }
            : unavailable;
      return new Response(JSON.stringify(body), { status: 200 });
    }));
    render(<AgentOperations session={session('presenter')} />);
    expect(await screen.findByText('Held: screening unavailable')).toBeTruthy();
    expect(screen.queryByText('Held: open sanctions alert')).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: 'Publish watchlist update' }));
    expect(await screen.findByText('Watchlist update published; screening was unavailable for one or more cases.')).toBeTruthy();
  });

  it('lists summary-only fleet aircraft as non-interactive rows without run controls', async () => {
    const withFleet: Fleet = { ...fleet, fleet: [
      { registration: 'SYN-FLEET-02', airframeFamily: 'SYN-NB-100', engineFamily: 'SYN-ENG-100', lifecycleCategory: 'in-service', story: 'Routine monitoring.',
        lessee: 'SYN LESSEE ALPHA (synthetic)', caseId: null, workingCase: false, sourceCoverage: 'fleet-summary-only' },
    ] };
    vi.stubGlobal('fetch', vi.fn(async (url: string) => new Response(JSON.stringify(url === '/api/agents' ? withFleet
      : url === '/api/agents/outbox' ? { simulatedDelivery: true, items: [] } : run), { status: 200 })));
    render(<AgentOperations session={session('presenter')} />);
    const list = await screen.findByRole('list', { name: 'Fleet aircraft' });
    const row = within(list).getByText(/SYN-FLEET-02/).closest('li')!;
    expect(within(row).getByText('Fleet summary only; no working case')).toBeTruthy();
    expect(within(row).queryByRole('button')).toBeNull();
    expect(within(screen.getByRole('group', { name: 'Aircraft' })).queryByRole('button', { name: /SYN-FLEET-02/ })).toBeNull();
  });

  it('shows the compact autonomy legend and AI boundary without opening drawers, and expands full policy rules on demand', async () => {
    stubApi();
    render(<AgentOperations session={session('presenter')} />);

    const legend = await screen.findByRole('region', { name: 'Autonomy levels' });
    expect(within(legend).getByText('L4 · Acts')).toBeTruthy();
    expect(within(legend).getByText('L3 · Acts after approval')).toBeTruthy();
    expect(within(legend).getByText('L2 · Recommends')).toBeTruthy();
    expect(legend.querySelectorAll('svg.av-agents-badge-icon')).toHaveLength(3);
    expect(screen.getByText(/These levels govern deterministic rules and configured integrations/)).toBeTruthy();
    expect(screen.getByText(/advisory only: it has no tools, approvals or business-write authority/)).toBeTruthy();
    expect(screen.getByLabelText('Agent run counters')).toBeTruthy();
    expect(screen.getByText('AI not requested for this run: deterministic rules only.')).toBeTruthy();
    expect(screen.queryByText(/Synthetic data, mock integrations and simulated delivery/)).toBeNull();
    expect(screen.getByText('Redelivery planning deadline: 20 Oct 2026. This is separate from the journey\'s lease return date.')).toBeTruthy();
    expect(await screen.findByRole('heading', { name: 'Approvals inbox (1)' })).toBeTruthy();

    const referenceSummary = screen.getByText('Autonomy rules & fleet overview');
    expect((referenceSummary.parentElement as HTMLDetailsElement).open).toBe(false);
    fireEvent.click(referenceSummary);
    expect((referenceSummary.parentElement as HTMLDetailsElement).open).toBe(true);
    const autonomyRoster = within(screen.getByRole('list', { name: 'Specialist autonomy and boundaries' }));
    expect(autonomyRoster.getByText('L4 · Acts')).toBeTruthy();
    expect(autonomyRoster.getByText('L3 · Acts after approval by Finance reviewer')).toBeTruthy();
    expect(autonomyRoster.getByText('L3 · Acts after approval by Legal reviewer')).toBeTruthy();
    expect(autonomyRoster.getAllByText('L2 · Recommends')).toHaveLength(2);
    expect(screen.getByText(/Finance reviewer must decide the exact draft before outbound dispatch/)).toBeTruthy();
    expect(screen.getByText(/The agent never certifies airworthiness or releases an aircraft/)).toBeTruthy();
    expect(screen.getByText(/Synthetic screening is event-triggered, not live or continuous/)).toBeTruthy();
    expect(screen.getByRole('list', { name: 'Specialist autonomy and boundaries' }).children).toHaveLength(5);

    const details = screen.getByText('Behind the scenes');
    expect((details.parentElement as HTMLDetailsElement).open).toBe(false);
    fireEvent.click(details);
    expect(screen.getByText('Agent roster')).toBeTruthy();
  });

  it('shows validated supervisor proposals separately from rules-only fallback decisions', async () => {
    const coordinated: AgentRun = {
      ...run,
      supervisorCalls: [
        { sequence: 1, status: 'validated', proposedStep: 'contract-compliance', selectedStep: 'contract-compliance', errorCode: null },
        { sequence: 2, status: 'rules-only', proposedStep: 'untrusted model text', selectedStep: 'credit-sanctions-monitoring', errorCode: 'supervisor_unavailable' },
      ],
    };
    vi.stubGlobal('fetch', vi.fn(async (url: string) => new Response(JSON.stringify(url === '/api/agents' ? fleet
      : url === '/api/agents/outbox' ? { simulatedDelivery: true, items: [] } : coordinated), { status: 200 })));
    render(<AgentOperations session={session('presenter')} />);

    const supervisor = await screen.findByRole('region', { name: 'Supervisor proposals and API decisions' });
    expect(within(supervisor).getByText(/Proposal validated/)).toBeTruthy();
    expect(within(supervisor).getByText(/Model proposal: Contract Compliance Agent\. API-selected step: Contract Compliance Agent/)).toBeTruthy();
    expect(within(supervisor).getByText(/Rules-only fallback/)).toBeTruthy();
    expect(within(supervisor).getByText(/API-selected step: Credit & Sanctions Monitoring Agent/)).toBeTruthy();
    expect(within(supervisor).queryByText(/untrusted model text/)).toBeNull();
  });

  it('runs only the admitted five-role journey and displays the native response reassessment', async () => {
    const heroFleet: Fleet = {
      ...fleet,
      cases: [{ ...fleet.cases[0], caseId: 'case-001', aircraft: 'SYN-FLEET-01', lessee: 'SYN LESSEE ALPHA (synthetic)' }],
    };
    const verifiedRun: AgentRun = {
      ...run,
      caseId: 'case-001',
      aircraft: 'SYN-FLEET-01',
      approvalStatus: 'pending',
      aiStatus: 'completed',
      aiRunId: '00000000-0000-0000-0000-000000000001',
      advisories: SPECIALIST_WORKLOADS.map(role => ({
        role, status: 'validated', claims: [], evidenceIds: [], agreement: 'not-compared', agentVersion: '1', errorCode: null,
      })),
      verifiedJourneyId: 'presenter-five-specialist-synthetic',
      verifiedFixtureVersion: '1.1.3',
      verifiedFixtureRoles: [...SPECIALIST_WORKLOADS],
    };
    const admission = {
      contractVersion: 1, caseId: 'case-001', status: 'admitted',
      fixture: { identity: 'presenter-five-specialist-synthetic', fixtureVersion: '1.1.3', synthetic: true },
      roles: [...SPECIALIST_WORKLOADS], humanDecisionRequired: true,
    };
    const runReceipt = {
      contractVersion: 1, caseId: 'case-001', runId: 'managed-run-1', status: 'completed',
      roles: SPECIALIST_WORKLOADS.map(workload => ({ workload, status: 'completed' })),
    };
    let latestRun: AgentRun | null = null;
    const fetchMock = vi.fn(async (url: string, init?: RequestInit) => {
      let body: unknown = {};
      let status = 200;
      if (url === '/api/agents') body = heroFleet;
      else if (url === '/api/agents/outbox') body = { simulatedDelivery: true, items: [] };
      else if (url === '/api/cases/case-001/agent-runs/latest') {
        if (latestRun) body = latestRun;
        else { body = { error: 'No agent run for this case yet.' }; status = 404; }
      } else if (url === '/api/v1/cases/case-001/synthetic-journey/admissions') {
        expect(init?.method).toBe('POST');
        expect(init?.body).toBeUndefined();
        body = admission;
      } else if (url === '/api/v1/cases/case-001/synthetic-journey/runs') {
        expect(JSON.parse(String(init?.body))).toEqual({ roles: [...SPECIALIST_WORKLOADS] });
        latestRun = verifiedRun;
        body = runReceipt;
      } else if (url === '/api/v1/cases/case-001/synthetic-journey/records-response') {
        expect(init?.method).toBe('POST');
        expect(init?.body).toBeUndefined();
        body = {
          contractVersion: 1, caseId: 'case-001', status: 'accepted', requestId: 'request-1',
          response: { basisVersion: 2 }, reassessment: 'Review',
        };
      }
      return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
    });
    vi.stubGlobal('fetch', fetchMock);
    render(<AgentOperations session={session('presenter')} initialCaseId="case-001" />);

    const responseButtonBeforeRun = await screen.findByRole('button', { name: 'Accept records response' });
    expect(responseButtonBeforeRun.hasAttribute('disabled')).toBe(true);
    fireEvent.click(await screen.findByRole('button', { name: 'Run five-specialist workflow' }));
    expect(await screen.findByText(/Verified five-specialist journey completed/)).toBeTruthy();
    const responseButton = await screen.findByRole('button', { name: 'Accept records response' });
    expect(responseButton.hasAttribute('disabled')).toBe(false);
    fireEvent.click(responseButton);
    expect(await screen.findByText(/Response accepted; basis version 2; reassessment Review/)).toBeTruthy();
    expect(await screen.findByText(/aircraft release remains a separate decision/)).toBeTruthy();
    expect(fetchMock.mock.calls.some(([url, init]) =>
      url === '/api/v1/cases/case-001/synthetic-journey/admissions'
      && init?.headers && new Headers(init.headers).get('X-CSRF-Token') === 'csrf-presenter')).toBe(true);
  });

  it('keeps the selected case when opening its journey and explains the separate decisions', async () => {
    stubApi();
    const onOpenCase = vi.fn();
    render(<AgentOperations session={session('presenter')} initialCaseId="cp-case-b" onOpenCase={onOpenCase} />);

    expect(await screen.findByText(/Journey gates and aircraft release are separate decisions/)).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: 'Open this case journey' }));
    expect(onOpenCase).toHaveBeenCalledWith('cp-case-b');
  });

  it('renders synthetic recovery context, critical-path badge and collapsible example return conditions', async () => {
    const enrichedFleet: Fleet = {
      ...fleet,
      cases: [{
        ...fleet.cases[0],
        recoveryContext: {
          transitionType: 'early-termination-recovery',
          noticeStatus: 'contested-by-lessee',
          offLeaseStorageDays: 12,
          calendarTasksDueInStorage: true,
          thirdPartyLiensToClear: ['SYN-CHARGE-REC-01', 'SYN-FEE-REC-02'],
          cabinReconfigurationDays: 16,
          cabinNote: 'Synthetic cabin refit estimate',
          engineShopVisitDays: 42,
        },
        returnConditions: [{
          id: 'RC-LLP',
          text: 'Review the supplied part-history evidence for gaps.',
          standardRef: 'SYN-RETURN-01',
          scopeNote: 'A missing record remains unresolved in this scenario.',
        }],
      }],
    };
    const enrichedRun: AgentRun = {
      ...run,
      recommendations: [{
        id: 'REC-PLAN', caseId: 'cp-case-b', agentId: 'transition-planning', kind: 'transition-plan',
        title: 'Induct SYN-B', rationale: 'Physical lead governs.', severity: 'medium', options: [], evidence: [],
        data: { criticalPathDriver: 'physical-maintenance-or-cabin' }, deciders: ['presenter'],
        evidenceHash: 'hash-plan', status: 'pending', decidedBy: null, decisionReason: null, outboxId: null,
      }],
    };
    vi.stubGlobal('fetch', vi.fn(async (url: string) => new Response(JSON.stringify(url === '/api/agents' ? enrichedFleet
      : url === '/api/agents/outbox' ? { simulatedDelivery: true, items: [] } : enrichedRun), { status: 200 })));

    const user = userEvent.setup();
    render(<AgentOperations session={session('presenter')} />);
    const context = await screen.findByRole('region', { name: 'Transition context and synthetic return conditions' });
    expect(within(context).getByText('Early-termination recovery (synthetic)')).toBeTruthy();
    expect(within(context).getByText('Termination notice contested by lessee')).toBeTruthy();
    expect(within(context).getByText('Critical path: physical maintenance / cabin lead time')).toBeTruthy();
    expect(within(context).getByText(/Off-lease storage: 12 days/)).toBeTruthy();
    expect(within(context).getByText(/Simulated storage checks are due/)).toBeTruthy();
    expect(within(context).getByText('SYN-CHARGE-REC-01, SYN-FEE-REC-02')).toBeTruthy();
    expect(within(context).getByText(/42d engine shop visit \+ 16d cabin reconfiguration/)).toBeTruthy();

    const summary = within(context).getByText('Synthetic return conditions (1)');
    expect((summary.parentElement as HTMLDetailsElement).open).toBe(false);
    await user.click(summary);
    expect((summary.parentElement as HTMLDetailsElement).open).toBe(true);
    expect(within(context).getByText('SYN-RETURN-01')).toBeTruthy();
    expect(within(context).getByText(/not regulatory or contractual guidance/)).toBeTruthy();
  });

  it('does not silently select a different case when the requested case is unavailable', async () => {
    const fetchMock = stubApi();
    render(<AgentOperations session={session('presenter')} initialCaseId="cp-case-unknown" />);

    expect(await screen.findByText('Agent operations are unavailable for this case. Select an available case.')).toBeTruthy();
    expect(fetchMock.mock.calls.some(([url]) => String(url).endsWith('/agent-runs/latest'))).toBe(false);
    expect(screen.queryByText(/No agent run for this aircraft yet/)).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: 'SYN-B · Lessee B' }));
    expect(await screen.findByRole('heading', { name: 'Approvals inbox (1)' })).toBeTruthy();
    expect(screen.queryByText('Agent operations are unavailable for this case. Select an available case.')).toBeNull();
  });

  it('retries a failed fleet load without presenting an empty run as successful', async () => {
    let available = false;
    vi.stubGlobal('fetch', vi.fn(async (url: string) => {
      if (!available) return new Response(null, { status: 503 });
      return new Response(JSON.stringify(url === '/api/agents' ? fleet
        : url === '/api/agents/outbox' ? { simulatedDelivery: true, items: [] } : run), { status: 200 });
    }));
    render(<AgentOperations session={session('presenter')} />);
    expect(await screen.findByRole('alert')).toBeTruthy();
    expect(screen.queryByText(/No agent run for this aircraft yet/)).toBeNull();
    available = true;
    fireEvent.click(screen.getByRole('button', { name: 'Retry agent operations' }));
    expect(await screen.findByRole('heading', { name: 'Approvals inbox (1)' })).toBeTruthy();
  });

  it.each([
    [new Response(JSON.stringify({ error: 'No agent run for this case yet.' }), { status: 404, headers: { 'Content-Type': 'application/json' } }), true],
    [new Response(null, { status: 404 }), false],
  ])('distinguishes confirmed empty runs from unavailable or inaccessible runs', async (latestResponse, empty) => {
    vi.stubGlobal('fetch', vi.fn(async (url: string) => url.endsWith('/agent-runs/latest') ? latestResponse
      : new Response(JSON.stringify(url === '/api/agents' ? fleet : { simulatedDelivery: true, items: [] }), { status: 200 })));
    render(<AgentOperations session={session('presenter')} />);
    if (empty) {
      expect(await screen.findByText(/No agent run for this aircraft yet/)).toBeTruthy();
    } else {
      expect(await screen.findByText('Agent run unavailable or case outside your access.')).toBeTruthy();
      expect(screen.queryByText(/No agent run for this aircraft yet/)).toBeNull();
    }
  });

  it.each(['presenter', 'technical-reviewer', 'finance-reviewer', 'legal-reviewer', 'executive'])(
    'keeps the trace closed but accessible to a case-scoped %s', async role => {
      stubApi();
      const user = userEvent.setup();
      render(<AgentOperations session={session(role)} />);
      await screen.findByRole('heading', { name: 'Checks for SYN-B' });
      const details = screen.getByText('Behind the scenes');
      expect((details.parentElement as HTMLDetailsElement).open).toBe(false);
      await user.click(details);
      expect((details.parentElement as HTMLDetailsElement).open).toBe(true);
      expect(screen.getByRole('heading', { name: 'Run trace' })).toBeTruthy();
      expect(screen.getByText('Plan the run.')).toBeTruthy();
    },
  );

  it('copies an evidence ID from the closed-by-default detail and explains clipboard failure', async () => {
    stubApi();
    const user = userEvent.setup();
    const write = vi.spyOn(navigator.clipboard, 'writeText').mockResolvedValueOnce().mockRejectedValueOnce(new Error('Unavailable'));
    render(<AgentOperations session={session('presenter')} />);
    await screen.findByRole('heading', { name: 'Checks for SYN-B' });
    expect((screen.getByText('Behind the scenes').parentElement as HTMLDetailsElement).open).toBe(false);
    await user.click(screen.getByText('Behind the scenes'));
    const copy = screen.getByRole('button', { name: 'Copy evidence ID for Maintenance reserve invoice' });
    await user.click(copy);
    expect(write).toHaveBeenCalledWith('hash-1');
    expect(await screen.findByText('Evidence ID copied.')).toBeTruthy();
    await user.click(copy);
    expect(await screen.findByText('Could not copy. Select the evidence ID and copy it manually.')).toBeTruthy();
    write.mockRestore();
  });

  it('filters pending decisions by their actual owner while retaining total counters', async () => {
    const recommendation: AgentRun['recommendations'][number] = {
      id: 'REC-1', caseId: 'cp-case-b', agentId: 'records-digitisation', kind: 'credit-watch',
      title: 'Review credit', rationale: 'Check the record.', severity: 'high', options: [], evidence: [], data: {},
      deciders: ['presenter'], evidenceHash: 'hash-2', status: 'pending', decidedBy: null, decisionReason: null, outboxId: null,
    };
    vi.stubGlobal('fetch', vi.fn(async (url: string) => new Response(JSON.stringify(url === '/api/agents' ? fleet
      : url === '/api/agents/outbox' ? { simulatedDelivery: true, items: [] }
        : { ...run, recommendations: [recommendation] }), { status: 200 })));
    render(<AgentOperations session={session('presenter')} />);
    const summary = (await screen.findByRole('heading', { name: 'Checks for SYN-B' })).closest('section')!;
    expect(within(summary).getByText('Drafts waiting')).toBeTruthy();
    expect(within(summary).getByText('Recommendations waiting')).toBeTruthy();
    const counters = within(summary).getByLabelText('Agent run counters');
    expect(within(counters).getByText('Drafts waiting').closest('div')?.querySelector('dd')?.textContent).toBe('1');
    expect(within(counters).getByText('Recommendations waiting').closest('div')?.querySelector('dd')?.textContent).toBe('1');
    expect(screen.getByText(/Decided by Transition lead/)).toBeTruthy();
    fireEvent.click(screen.getByRole('checkbox', { name: 'Show only pending decisions for my role' }));
    expect(screen.queryByRole('heading', { name: 'Maintenance reserve invoice' })).toBeNull();
    expect(screen.getByRole('heading', { name: /Review credit Awaiting decision/ })).toBeTruthy();
    expect(screen.getByText('No drafts are waiting for your role.')).toBeTruthy();
  });

  it('reports an empty inbox and unknown states without claiming a completed approval', async () => {
    const unknown: AgentRun = { ...run, approvalStatus: 'new-state', route: 'new-route',
      agents: [{ ...run.agents[0], status: 'new-status' }], actions: [] };
    vi.stubGlobal('fetch', vi.fn(async (url: string) => new Response(JSON.stringify(url === '/api/agents' ? fleet
      : url === '/api/agents/outbox' ? { simulatedDelivery: true, items: [] } : unknown), { status: 200 })));
    render(<AgentOperations session={session('presenter')} />);
    expect(await screen.findByText('Nothing is waiting for draft approval.')).toBeTruthy();
    expect(screen.getByText('Approval status: new-state.')).toBeTruthy();
    expect(screen.getByText('Other route: new-route')).toBeTruthy();
    expect(screen.getByText('Unknown status: new-status')).toBeTruthy();
  });

  it.each([
    ['attention', 'Needs attention'], ['clear', 'Clear'], ['escalated', 'Escalated'], ['on-hold', 'On hold'],
    ['awaiting-approval', 'Waiting for approval'], ['recommended', 'Recommendation ready'],
  ])('shows the %s rule result in plain language', async (status, label) => {
    const updated: AgentRun = { ...run, agents: [{ ...run.agents[0], status }] };
    vi.stubGlobal('fetch', vi.fn(async (url: string) => new Response(JSON.stringify(url === '/api/agents' ? fleet
      : url === '/api/agents/outbox' ? { simulatedDelivery: true, items: [] } : updated), { status: 200 })));
    render(<AgentOperations session={session('presenter')} />);
    expect(await screen.findByText(label)).toBeTruthy();
  });

  it('uses current decision counts rather than the original run summary', async () => {
    const decided: AgentRun = { ...run, approvalStatus: 'completed',
      actions: [{ ...run.actions[0], status: 'approved', decidedBy: 'fin-1' }] };
    vi.stubGlobal('fetch', vi.fn(async (url: string) => new Response(JSON.stringify(url === '/api/agents' ? fleet
      : url === '/api/agents/outbox' ? { simulatedDelivery: true, items: [] } : decided), { status: 200 })));
    render(<AgentOperations session={session('presenter')} />);
    const summary = (await screen.findByRole('heading', { name: 'Checks for SYN-B' })).closest('section')!;
    expect(within(summary).getByText('Drafts waiting')).toBeTruthy();
    const counters = within(summary).getByLabelText('Agent run counters');
    expect(within(counters).getByText('Drafts waiting').closest('div')?.querySelector('dd')?.textContent).toBe('0');
    expect(within(summary).queryByText(run.outcome)).toBeNull();
    expect(screen.getByText(/Original run summary \(may not reflect later decisions\)/)).toBeTruthy();
  });

  it('only lets the named approval role decide an invoice draft', async () => {
    stubApi();
    render(<AgentOperations session={session('legal-reviewer')} />);

    expect(await screen.findByText('Needs Finance reviewer. Switch persona to decide.')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Approve' })).toBeNull();
  });

  it.each([null, 'BAD'])('labels an invoice with %s currency as unavailable instead of assuming USD', async currency => {
    vi.stubGlobal('fetch', vi.fn(async (url: string) => new Response(JSON.stringify(url === '/api/agents' ? fleet
      : url === '/api/agents/outbox' ? { simulatedDelivery: true, items: [] }
        : { ...run, actions: [{ ...run.actions[0], currency }] }), { status: 200 })));
    render(<AgentOperations session={session('presenter')} />);
    const heading = await screen.findByRole('heading', { name: /Maintenance reserve invoice/ });
    expect(heading.textContent).toContain('13,312.50 (currency unavailable)');
    expect(heading.textContent).not.toContain('USD');
  });

  it('distinguishes a neutral date caveat from a planning hold', async () => {
    const updated: AgentRun = { ...run, route: 'transition-hold',
      actions: [{ ...run.actions[0], caveats: ['Deliverable from 15 Oct 2026.'] }] };
    vi.stubGlobal('fetch', vi.fn(async (url: string) => new Response(JSON.stringify(url === '/api/agents' ? fleet
      : url === '/api/agents/outbox' ? { simulatedDelivery: true, items: [] } : updated), { status: 200 })));
    render(<AgentOperations session={session('presenter')} />);
    expect((await screen.findByText('Deliverable from 15 Oct 2026.')).classList.contains('av-agents-caveat')).toBe(true);
    expect(screen.getByText('Held: open sanctions alert').classList.contains('av-agents-route-transition-hold')).toBe(true);
  });

  it('sends the reason and evidence hash with a finance approval', async () => {
    const fetchMock = stubApi();
    render(<AgentOperations session={session('finance-reviewer')} />);

    const inbox = (await screen.findByRole('heading', { name: 'Approvals inbox (1)' })).closest('section')!;
    const approve = within(inbox).getByRole('button', { name: 'Approve' });
    expect((approve as HTMLButtonElement).disabled).toBe(true);
    fireEvent.change(within(inbox).getByLabelText('Reason for Maintenance reserve invoice'), { target: { value: 'Arrears verified.' } });
    fireEvent.click(approve);

    await waitFor(() => expect(fetchMock.mock.calls.some(([url]) => String(url).includes('/agent-actions/ACT-1/decisions'))).toBe(true));
    const [, init] = fetchMock.mock.calls.find(([url]) => String(url).includes('/agent-actions/ACT-1/decisions'))!;
    expect(JSON.parse(String(init!.body))).toEqual({ decision: 'approve', reason: 'Arrears verified.', evidenceHash: 'hash-1', runId: 'RUN-cp-case-b-001' });
    expect((init!.headers as Record<string, string>)['X-CSRF-Token']).toBe('csrf-finance-reviewer');
  });

  it('serializes draft decisions until the first result is refreshed and shows a later failure', async () => {
    const second = { ...run.actions[0], id: 'ACT-2', title: 'Second invoice', evidenceHash: 'hash-2' };
    let current: AgentRun = { ...run, actions: [run.actions[0], second] };
    let finishFirst: (response: Response) => void = () => { throw new Error('First decision not started'); };
    const fetchMock = vi.fn(async (url: string, init?: RequestInit) => {
      if (init?.method === 'POST' && url.includes('ACT-1')) return new Promise<Response>(resolve => { finishFirst = resolve; });
      if (init?.method === 'POST' && url.includes('ACT-2')) return new Response(JSON.stringify({ error: 'Second decision failed.' }), { status: 409 });
      return new Response(JSON.stringify(url === '/api/agents' ? fleet
        : url === '/api/agents/outbox' ? { simulatedDelivery: true, items: [] } : current), { status: 200 });
    });
    vi.stubGlobal('fetch', fetchMock);
    render(<AgentOperations session={session('finance-reviewer')} />);
    fireEvent.change(await screen.findByLabelText('Reason for Maintenance reserve invoice'), { target: { value: 'First reviewed.' } });
    fireEvent.change(screen.getByLabelText('Reason for Second invoice'), { target: { value: 'Second reviewed.' } });
    const firstArticle = screen.getByRole('heading', { name: /Maintenance reserve invoice/ }).closest('article')!;
    const secondArticle = screen.getByRole('heading', { name: /Second invoice/ }).closest('article')!;
    fireEvent.click(within(firstArticle).getByRole('button', { name: 'Approve' }));
    expect((within(secondArticle).getByRole('button', { name: 'Approve' }) as HTMLButtonElement).disabled).toBe(true);
    fireEvent.click(within(secondArticle).getByRole('button', { name: 'Approve' }));
    expect(fetchMock.mock.calls.filter(([, init]) => init?.method === 'POST')).toHaveLength(1);
    current = { ...current, actions: [{ ...run.actions[0], status: 'approved' }, second] };
    finishFirst(new Response('{}', { status: 200 }));
    expect(await screen.findByText(/Maintenance reserve invoice: approved and queued/)).toBeTruthy();
    const refreshedSecond = screen.getByRole('heading', { name: /Second invoice/ }).closest('article')!;
    fireEvent.change(within(refreshedSecond).getByLabelText('Reason for Second invoice'), { target: { value: 'Second reviewed.' } });
    fireEvent.click(within(refreshedSecond).getByRole('button', { name: 'Approve' }));
    expect(await within(refreshedSecond).findByText('Second decision failed.')).toBeTruthy();
    expect(fetchMock.mock.calls.filter(([, init]) => init?.method === 'POST')).toHaveLength(2);
  });

  it('hides stale decisions and offers retry if the confirmed decision cannot be refreshed', async () => {
    let refreshFails = false;
    vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
      if (init?.method === 'POST') { refreshFails = true; return new Response('{}', { status: 200 }); }
      if (url.endsWith('/agent-runs/latest') && refreshFails) return new Response(null, { status: 503 });
      return new Response(JSON.stringify(url === '/api/agents' ? fleet
        : url === '/api/agents/outbox' ? { simulatedDelivery: true, items: [] } : run), { status: 200 });
    }));
    render(<AgentOperations session={session('finance-reviewer')} />);
    fireEvent.change(await screen.findByLabelText('Reason for Maintenance reserve invoice'), { target: { value: 'Reviewed.' } });
    fireEvent.click(screen.getByRole('button', { name: 'Approve' }));
    expect(await screen.findByText(/approved and queued in outbound dispatches\. The view could not refresh/)).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Approve' })).toBeNull();
    refreshFails = false;
    fireEvent.click(screen.getByRole('button', { name: 'Retry agent operations' }));
    expect(await screen.findByRole('heading', { name: 'Approvals inbox (1)' })).toBeTruthy();
  });

  it('does not replace the selected case with a late response from an earlier selection', async () => {
    const anotherFleet: Fleet = { ...fleet, cases: [...fleet.cases,
      { ...fleet.cases[0], caseId: 'cp-case-c', aircraft: 'SYN-C', lessee: 'Lessee C' }] };
    let resolveOlder: (response: Response) => void = () => { throw new Error('Older request not started'); };
    vi.stubGlobal('fetch', vi.fn(async (url: string) => {
      if (url === '/api/agents') return new Response(JSON.stringify(anotherFleet), { status: 200 });
      if (url === '/api/agents/outbox') return new Response(JSON.stringify({ simulatedDelivery: true, items: [] }), { status: 200 });
      if (url === '/api/cases/cp-case-c/agent-runs/latest') return new Promise<Response>(resolve => { resolveOlder = resolve; });
      return new Response(JSON.stringify(run), { status: 200 });
    }));
    render(<AgentOperations session={session('presenter')} />);
    await screen.findByRole('heading', { name: 'Checks for SYN-B' });
    fireEvent.click(screen.getByRole('button', { name: 'SYN-C · Lessee C' }));
    fireEvent.click(screen.getByRole('button', { name: 'SYN-B · Lessee B' }));
    await screen.findByRole('heading', { name: 'Checks for SYN-B' });
    resolveOlder(new Response(JSON.stringify({ ...run, caseId: 'cp-case-c', aircraft: 'SYN-C' }), { status: 200 }));
    await waitFor(() => expect(screen.queryByRole('heading', { name: 'Checks for SYN-C' })).toBeNull());
    expect(screen.getByRole('heading', { name: 'Checks for SYN-B' })).toBeTruthy();
  });

  it('shows correlated queued, running and failed progress before loading the final result', async () => {
    let phase = 'queued';
    let release: (response: Response) => void = () => { throw new Error('Run not started'); };
    let latest: AgentRun = { ...run, approvalStatus: 'not-required', actions: [] };
    const fetcher = vi.fn(async (url: string, init?: RequestInit) => {
      if (init?.method === 'POST') return new Promise<Response>(resolve => { release = resolve; });
      if (url.includes('/agent-runs/progress/')) {
        const requestId = url.split('/').pop();
        return new Response(JSON.stringify({ requestId, caseId: 'cp-case-b', status: phase === 'queued' ? 'queued' : 'running',
          roles: [{ agentId: 'records-digitisation', status: phase === 'failed' ? 'completed' : phase },
            { agentId: 'utilisation-reserves', status: phase === 'failed' ? 'failed' : 'queued' }] }), { status: 200 });
      }
      return new Response(JSON.stringify(url === '/api/agents' ? fleet
        : url === '/api/agents/outbox' ? { simulatedDelivery: true, items: [] } : latest), { status: 200 });
    });
    vi.stubGlobal('fetch', fetcher);
    render(<AgentOperations session={session('presenter')} />);
    await screen.findByRole('heading', { name: 'Checks for SYN-B' });
    fireEvent.click(screen.getByRole('button', { name: 'Re-run agents' }));
    expect(await screen.findByText('Records Digitisation Agent: Waiting')).toBeTruthy();
    expect(screen.queryByRole('heading', { name: 'Checks for SYN-B' })).toBeNull();
    const postUrl = fetcher.mock.calls.find(([, init]) => init?.method === 'POST')?.[0];
    const progressUrl = fetcher.mock.calls.find(([url]) => url.includes('/agent-runs/progress/'))?.[0];
    expect(new URL(String(postUrl), 'http://localhost').searchParams.get('progressId')).toBe(progressUrl?.split('/').pop());
    phase = 'running';
    expect(await screen.findByText('Records Digitisation Agent: Running', {}, { timeout: 2500 })).toBeTruthy();
    phase = 'failed';
    expect(await screen.findByText('Utilisation & Reserves Agent: Failed', {}, { timeout: 2500 })).toBeTruthy();
    expect(screen.getByText('Records Digitisation Agent: Finished')).toBeTruthy();
    expect(screen.getByText(/AI advice, when available, will be shown with the final results/)).toBeTruthy();
    latest = { ...latest, runId: 'new-run', agents: [{ ...run.agents[0], status: 'failed', headline: 'New result.' }] };
    release(new Response(JSON.stringify(latest), { status: 200 }));
    expect(await screen.findByText('New result.')).toBeTruthy();
    expect(screen.getByText('Failed')).toBeTruthy();
    expect(screen.queryByRole('region', { name: 'Agent run progress' })).toBeNull();
    expect(screen.getByText(/Agent run finished\. Review results for any failed checks/)).toBeTruthy();
  });

  it.each(['missing', 'wrong-request', 'error'])('shows indeterminate progress for %s and does not restore an old run after failure', async kind => {
    let release: (response: Response) => void = () => { throw new Error('Run not started'); };
    vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
      if (init?.method === 'POST') return new Promise<Response>(resolve => { release = resolve; });
      if (url.includes('/agent-runs/progress/')) {
        if (kind === 'missing') return new Response(null, { status: 404 });
        if (kind === 'error') return new Response(null, { status: 503 });
        return new Response(JSON.stringify({ requestId: 'older-request', caseId: 'cp-case-b', status: 'completed', roles: [] }), { status: 200 });
      }
      return new Response(JSON.stringify(url === '/api/agents' ? fleet
        : url === '/api/agents/outbox' ? { simulatedDelivery: true, items: [] }
          : { ...run, approvalStatus: 'not-required', actions: [] }), { status: 200 });
    }));
    render(<AgentOperations session={session('presenter')} />);
    await screen.findByRole('heading', { name: 'Checks for SYN-B' });
    fireEvent.click(screen.getByRole('button', { name: 'Re-run agents' }));
    expect(await screen.findByText('Detailed progress is unavailable. The request is still in progress.')).toBeTruthy();
    expect(screen.queryByText('Workflow: Finished; loading results')).toBeNull();
    release(new Response(JSON.stringify({ error: 'run failed' }), { status: 503 }));
    expect(await screen.findByRole('button', { name: 'Retry agent operations' })).toBeTruthy();
    expect(screen.queryByRole('heading', { name: 'Checks for SYN-B' })).toBeNull();
    expect(screen.queryByText(/Agent run finished/)).toBeNull();
  });

  it('ignores a prior case’s late progress and completion after the requested case changes', async () => {
    const anotherFleet: Fleet = { ...fleet, cases: [...fleet.cases,
      { ...fleet.cases[0], caseId: 'cp-case-c', aircraft: 'SYN-C', lessee: 'Lessee C' }] };
    let finishRun: (response: Response) => void = () => { throw new Error('Run not started'); };
    let finishProgress: (response: Response) => void = () => { throw new Error('Progress not started'); };
    let progressId = '';
    vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
      if (init?.method === 'POST') return new Promise<Response>(resolve => { finishRun = resolve; });
      if (url.includes('/agent-runs/progress/')) {
        progressId = url.split('/').pop() ?? '';
        return new Promise<Response>(resolve => { finishProgress = resolve; });
      }
      return new Response(JSON.stringify(url === '/api/agents' ? anotherFleet
        : url === '/api/agents/outbox' ? { simulatedDelivery: true, items: [] }
          : url.includes('cp-case-c') ? { ...run, caseId: 'cp-case-c', aircraft: 'SYN-C' }
            : { ...run, approvalStatus: 'not-required', actions: [] }), { status: 200 });
    }));
    const { rerender } = render(<AgentOperations session={session('presenter')} initialCaseId="cp-case-b" />);
    await screen.findByRole('heading', { name: 'Checks for SYN-B' });
    fireEvent.click(screen.getByRole('button', { name: 'Re-run agents' }));
    await waitFor(() => expect(progressId).not.toBe(''));
    rerender(<AgentOperations session={session('presenter')} initialCaseId="cp-case-c" />);
    expect(await screen.findByRole('heading', { name: 'Checks for SYN-C' })).toBeTruthy();
    finishProgress(new Response(JSON.stringify({ requestId: progressId, caseId: 'cp-case-b', status: 'completed', roles: [] }), { status: 200 }));
    finishRun(new Response(JSON.stringify(run), { status: 200 }));
    await waitFor(() => expect(screen.queryByRole('button', { name: 'Running agents…' })).toBeNull());
    expect(screen.getByRole('heading', { name: 'Checks for SYN-C' })).toBeTruthy();
    expect(screen.queryByText('Workflow: Finished; loading results')).toBeNull();
    expect(screen.queryByText(/Agent run finished/)).toBeNull();
  });

  it('labels validated AI advice beside the rule result and announces the route and pause', async () => {
    const advised: AgentRun = {
      ...run, aiStatus: 'completed', aiRunId: '00000000-0000-0000-0000-000000000001',
      advisories: [{ role: 'utilisation-reserves', status: 'validated', agreement: 'differs', agentVersion: '3', errorCode: null, evidenceIds: ['EV-1'],
        claims: [{ statement: 'Hours look under-reported.', status: 'supported', evidenceIds: ['EV-1'] }] }],
    };
    vi.stubGlobal('fetch', vi.fn(async (url: string) => new Response(JSON.stringify(
      url === '/api/agents' ? fleet : url === '/api/agents/outbox' ? { simulatedDelivery: true, items: [] } : advised), { status: 200 })));
    render(<AgentOperations session={session('presenter')} />);

    const advice = (await screen.findByRole('heading', { name: /AI advice/ })).closest('section')!;
    expect(within(advice).getByText('AI-generated · validated · advisory')).toBeTruthy();
    expect(within(advice).getByText('Differs from the rules: review both')).toBeTruthy();
    expect(within(advice).getByText(/Hours look under-reported\./).textContent).toContain('1 evidence reference');
    expect(within(advice).queryByRole('button')).toBeNull();
    expect(screen.getByText('Rule result')).toBeTruthy();
    expect(screen.getByText(/AI used:/).getAttribute('aria-live')).toBe('polite');
    const pause = screen.getByText(/Waiting for human approval\. The case cannot be re-run/);
    expect(pause.closest('[aria-live="polite"]')).toBeTruthy();
    expect(pause.textContent).toContain('A restart loses the checkpoint');
    expect(pause.textContent).not.toContain('until 00:30');
    expect(screen.getByText('Route: transition planning')).toBeTruthy();
    expect((screen.getByRole('button', { name: 'Re-run agents' }) as HTMLButtonElement).disabled).toBe(true);
  });

  it.each([
    ['not-requested', 'Not requested for this run.'],
    ['filtered', 'Filtered by content safety; no advice shown.'],
    ['rejected', 'Rejected: the advice failed validation.'],
    ['unavailable', 'AI unavailable.'],
    ['stale', 'Stale: the evidence changed before the advice arrived.'],
  ])('does not label %s advice as validated', async (status, message) => {
    const advisory: AgentRun['advisories'][number] = {
      role: 'utilisation-reserves', status, agreement: 'not-compared', agentVersion: null,
      errorCode: null, evidenceIds: [], claims: [],
    };
    vi.stubGlobal('fetch', vi.fn(async (url: string) => new Response(JSON.stringify(
      url === '/api/agents' ? fleet : url === '/api/agents/outbox' ? { simulatedDelivery: true, items: [] }
        : { ...run, aiStatus: 'partial', advisories: [advisory] }), { status: 200 })));
    render(<AgentOperations session={session('presenter')} />);

    expect(await screen.findByText(message)).toBeTruthy();
    expect(screen.queryByText('AI-generated · validated · advisory')).toBeNull();
  });

  it('suppresses per-card AI boxes on rules-only runs and reports missing role advice when AI was attempted', async () => {
    stubApi();
    render(<AgentOperations session={session('presenter')} />);
    expect(await screen.findByText('AI not requested for this run: deterministic rules only.')).toBeTruthy();
    expect(screen.queryByText('No AI advice was reported for this role.')).toBeNull();
    expect(screen.queryByText('AI-generated · validated · advisory')).toBeNull();
    cleanup();

    vi.stubGlobal('fetch', vi.fn(async (url: string) => new Response(JSON.stringify(
      url === '/api/agents' ? fleet : url === '/api/agents/outbox' ? { simulatedDelivery: true, items: [] }
        : { ...run, aiStatus: 'partial', advisories: [] }), { status: 200 })));
    render(<AgentOperations session={session('presenter')} />);
    expect(await screen.findByText('No AI advice was reported for this role.')).toBeTruthy();
    expect(screen.queryByText('AI-generated · validated · advisory')).toBeNull();
  });

  it('breaks down outcomes by autonomy level, inline dispatches, policy-blocked L2 attempts, and security guardrails', async () => {
    const richRun: AgentRun = {
      ...run,
      agents: [
        { agentId: 'records-digitisation', name: 'Records Digitisation Agent', autonomy: 'L4', status: 'attention', headline: '1 blocking gap; request sent autonomously.' },
        { agentId: 'utilisation-reserves', name: 'Utilisation & Reserves Agent', autonomy: 'L3', status: 'clear', headline: 'Invoice approved by finance.' },
        { agentId: 'transition-planning', name: 'Transition Planning Agent', autonomy: 'L2', status: 'recommended', headline: 'Recommends SYN-SLOT-A1.' },
      ],
      policyChecks: [
        { sequence: 1, agentId: 'records-digitisation', autonomy: 'L4', actionKind: 'records.request-missing', actionTitle: 'Request missing LLP record', outcome: 'execute', approvalRole: null, reason: 'L4 - autonomous: executes automatically.' },
        { sequence: 2, agentId: 'transition-planning', autonomy: 'L2', actionKind: 'mro.book-slot', actionTitle: 'Book MRO slot', outcome: 'recommend-only', approvalRole: null, reason: 'L2 - recommend: cannot book slots directly.' },
      ],
      findings: [
        { id: 'SEC-06-1', agentId: 'records-digitisation', severity: 'warning', rule: 'SEC-06', summary: 'Task card contained instruction-like text and was quarantined.', evidence: ['TC-1'] },
      ],
      actions: [
        {
          id: 'ACT-L4', caseId: 'cp-case-b', agentId: 'records-digitisation', kind: 'records.request-missing',
          title: 'Request missing LLP record', body: 'Signed LLP history for LLP-01.', amount: null, currency: null,
          policyOutcome: 'execute', approvalRole: null, evidenceHash: 'hash-l4', evidence: ['LLP-01'], caveats: [],
          status: 'executed', decidedBy: 'records-digitisation', decisionReason: null, outboxId: 'OUT-L4',
          autonomy: 'L4', policyReason: 'L4 - autonomous: executes automatically.',
        },
        {
          id: 'ACT-L3-DONE', caseId: 'cp-case-b', agentId: 'utilisation-reserves', kind: 'invoice.issue',
          title: 'Reserve arrears invoice', body: 'Arrears reconciled.', amount: 5000, currency: 'USD',
          policyOutcome: 'approval-required', approvalRole: 'finance-reviewer', evidenceHash: 'hash-l3', evidence: ['MR-01'], caveats: [],
          status: 'approved', decidedBy: 'fin-1', decisionReason: 'Verified against flight log.', outboxId: 'OUT-L3',
          autonomy: 'L3', policyReason: 'L3 - simulated invoice after finance approval.',
        },
      ],
      recommendations: [
        {
          id: 'REC-L2', caseId: 'cp-case-b', agentId: 'transition-planning', kind: 'transition-plan',
          title: 'Induct at SYN MRO ALPHA slot SYN-SLOT-A1', rationale: 'Lowest estimated cost.', severity: 'medium', options: [],
          evidence: [], data: {}, deciders: ['presenter', 'executive'], evidenceHash: 'hash-rec', status: 'pending',
          decidedBy: null, decisionReason: null, outboxId: null, autonomy: 'L2',
        },
      ],
      approvalStatus: 'completed',
    };
    const outboxItems = [
      { id: 'OUT-L4', caseId: 'cp-case-b', channel: 'records-portal', kind: 'missing-records', summary: 'Missing LLP requested from Lessee B', authorisedBy: 'records-digitisation', authorityBasis: 'L4 autonomous: records portal', at: '2026-10-14T00:01:00Z' },
      { id: 'OUT-L3', caseId: 'cp-case-b', channel: 'billing', kind: 'invoice', summary: 'Invoice issued for 5,000.00 USD', authorisedBy: 'fin-1', authorityBasis: 'L3 approved by fin-1', at: '2026-10-14T00:05:00Z' },
    ];
    vi.stubGlobal('fetch', vi.fn(async (url: string) => new Response(JSON.stringify(
      url === '/api/agents' ? fleet
        : url === '/api/agents/outbox' ? { simulatedDelivery: true, items: outboxItems }
          : richRun), { status: 200 })));
    render(<AgentOperations session={session('presenter')} />);

    const counters = await screen.findByLabelText('Agent run counters');
    expect(within(counters).getByText('Done automatically').closest('div')?.querySelector('dd')?.textContent).toBe('1');
    expect(within(counters).getByText('Drafts waiting').closest('div')?.querySelector('dd')?.textContent).toBe('0');
    expect(within(counters).getByText('Decided by humans').closest('div')?.querySelector('dd')?.textContent).toBe('1');
    expect(within(counters).getByText('Recommendations waiting').closest('div')?.querySelector('dd')?.textContent).toBe('1');

    const ledger = screen.getByRole('list', { name: 'Specialist activity and outcomes' });
    expect(within(ledger).getByText('L4 · Executed automatically')).toBeTruthy();
    expect(within(ledger).getByText('L3 · Approved by human')).toBeTruthy();
    expect(within(ledger).getByText(/Verified against flight log\./)).toBeTruthy();
    expect(within(ledger).getByText(/Simulated dispatch \(records-portal\):/)).toBeTruthy();
    expect(within(ledger).getByText('L2 · Blocked by policy')).toBeTruthy();
    expect(within(ledger).getByText(/Automatic execution stopped \(recommend-only\)/)).toBeTruthy();
    expect(within(ledger).getByText('Security guardrail')).toBeTruthy();
  });

  it('offers one-click persona switching on gated L3 drafts and L2 recommendations', async () => {
    const onSwitchPersona = vi.fn();
    const rec: AgentRun['recommendations'][number] = {
      id: 'REC-1', caseId: 'cp-case-b', agentId: 'credit-sanctions-monitoring', kind: 'credit-watch',
      title: 'Place lessee on credit watch', rationale: 'Elevated illustrative risk.', severity: 'high', options: [],
      evidence: [], data: {}, deciders: ['executive'], evidenceHash: 'hash-rec', status: 'pending',
      decidedBy: null, decisionReason: null, outboxId: null, autonomy: 'L2',
    };
    vi.stubGlobal('fetch', vi.fn(async (url: string) => new Response(JSON.stringify(
      url === '/api/agents' ? fleet
        : url === '/api/agents/outbox' ? { simulatedDelivery: true, items: [] }
          : { ...run, recommendations: [rec] }), { status: 200 })));
    render(<AgentOperations session={session('presenter')} onSwitchPersona={onSwitchPersona} />);

    const inbox = (await screen.findByRole('heading', { name: 'Approvals inbox (1)' })).closest('section')!;
    fireEvent.click(within(inbox).getAllByRole('button', { name: 'Switch to Finance reviewer' })[0]);
    expect(onSwitchPersona).toHaveBeenCalledWith('fin-1');

    const recs = screen.getByRole('heading', { name: /Recommendations/ }).closest('section')!;
    fireEvent.click(within(recs).getByRole('button', { name: 'Switch to Executive observer' }));
    expect(onSwitchPersona).toHaveBeenCalledWith('exec-1');
  });

  it('walks through SYN-CP-B-REG finance approval, watchlist update, sanctions hold, and L2 counterparty restriction block', async () => {
    const onSwitchPersona = vi.fn();
    let watchlistVersion = 1;
    let invoiceApproved = false;
    let sanctionsActive = false;

    const buildVnbRun = (): AgentRun => ({
      ...run,
      runId: sanctionsActive ? 'RUN-cp-case-b-002' : 'RUN-cp-case-b-001',
      aircraft: 'SYN-CP-B-REG',
      lessee: 'SYN LESSEE BRAVO',
      watchlistVersion,
      route: sanctionsActive ? 'transition-hold' : 'transition-planning',
      screeningStatus: sanctionsActive ? 'potential-match' : 'clear',
      approvalStatus: sanctionsActive ? 'expired' : 'pending',
      agents: [
        { agentId: 'utilisation-reserves', name: 'Utilisation & Reserves Agent', autonomy: 'L3', status: invoiceApproved ? 'clear' : 'awaiting-approval', headline: invoiceApproved ? 'Arrears invoice approved.' : 'Invoice for 13,312.50 USD drafted for finance review.' },
        { agentId: 'credit-sanctions-monitoring', name: 'Credit & Sanctions Monitoring Agent', autonomy: 'L2', status: sanctionsActive ? 'escalated' : 'attention', headline: sanctionsActive ? 'Potential synthetic watchlist match escalated; illustrative, uncalibrated default probability 12.5%.' : 'No match in the synthetic watchlist; illustrative, uncalibrated default probability 12.5% (elevated).' },
        { agentId: 'contract-compliance', name: 'Contract Compliance Agent', autonomy: 'L3', status: 'awaiting-approval', headline: '1 notice drafted for legal sign-off.' },
        { agentId: 'transition-planning', name: 'Transition Planning Agent', autonomy: 'L2', status: sanctionsActive ? 'on-hold' : 'recommended', headline: sanctionsActive ? 'Planning held: open sanctions alert.' : 'Recommends slot.' },
      ],
      policyChecks: [
        { sequence: 1, agentId: 'utilisation-reserves', autonomy: 'L3', actionKind: 'invoice.issue', actionTitle: 'Reserve arrears invoice', outcome: 'approval-required', approvalRole: 'finance-reviewer', reason: 'L3 - simulated invoice after finance approval.' },
        { sequence: 2, agentId: 'contract-compliance', autonomy: 'L3', actionKind: 'notice.send', actionTitle: 'Payment default notice', outcome: 'approval-required', approvalRole: 'legal-reviewer', reason: 'L3 - simulated notice after legal approval.' },
        ...(sanctionsActive ? [{
          sequence: 3, agentId: 'credit-sanctions-monitoring', autonomy: 'L2', actionKind: 'counterparty.restrict',
          actionTitle: 'Restrict counterparty', outcome: 'recommend-only', approvalRole: null,
          reason: "L2 - recommend: the agent may recommend 'counterparty.restrict' but cannot perform it.",
        }] : []),
      ],
      findings: [
        { id: 'MR-01-1', agentId: 'utilisation-reserves', severity: 'blocking', rule: 'MR-01', summary: 'Lessee report states 176.5 FH; aircraft data shows 182.5 FH.', evidence: ['RPT-B'] },
        ...(sanctionsActive ? [{
          id: 'SAN-01-1', agentId: 'credit-sanctions-monitoring', severity: 'critical', rule: 'SAN-01',
          summary: "Potential match: 'SYN OWNER B' vs listed entry (SYN-SAN-02, score 0.94).", evidence: ['SYN-SAN-02'],
        }] : []),
      ],
      actions: [
        {
          id: 'ACT-INV', caseId: 'cp-case-b', agentId: 'utilisation-reserves', kind: 'invoice.issue',
          title: 'Reserve arrears invoice 2026-09: 13,312.50 USD', body: '182.5 FH reconciled against ledger.',
          amount: 13312.5, currency: 'USD', policyOutcome: 'approval-required', approvalRole: 'finance-reviewer',
          evidenceHash: 'hash-inv-b', evidence: ['RPT-B'], caveats: [],
          status: invoiceApproved ? 'approved' : 'pending-approval',
          decidedBy: invoiceApproved ? 'fin-1' : null,
          decisionReason: invoiceApproved ? 'Arrears verified against aircraft log.' : null,
          outboxId: invoiceApproved ? 'OUT-INV-B' : null,
          autonomy: 'L3', policyReason: 'L3 - simulated invoice after finance approval.',
        },
        {
          id: 'ACT-NOT', caseId: 'cp-case-b', agentId: 'contract-compliance', kind: 'notice.send',
          title: 'Payment default notice: 13,312.50 USD', body: 'Reserves unpaid after grace period.',
          amount: null, currency: null, policyOutcome: 'approval-required', approvalRole: 'legal-reviewer',
          evidenceHash: 'hash-not-b', evidence: ['reserve-shortfall'], caveats: [],
          status: sanctionsActive ? 'expired' : 'pending-approval',
          decidedBy: null, decisionReason: null, outboxId: null,
          autonomy: 'L3', policyReason: 'L3 - simulated notice after legal approval.',
        },
      ],
      recommendations: [
        ...(sanctionsActive ? [{
          id: 'REC-SAN', caseId: 'cp-case-b', agentId: 'credit-sanctions-monitoring', kind: 'sanctions-escalation',
          title: 'Escalate potential sanctions match on SYN LESSEE BRAVO', rationale: 'Watchlist v2 hit on beneficial owner.',
          severity: 'critical', options: ['Confirm match and restrict counterparty', 'Clear as false positive with rationale'],
          evidence: ['SYN-SAN-02'], data: {}, deciders: ['executive', 'finance-reviewer'], evidenceHash: 'hash-san',
          status: 'pending', decidedBy: null, decisionReason: null, outboxId: null, autonomy: 'L2',
        }] : []),
      ],
    });

    const vnbFleet: Fleet = {
      ...fleet,
      watchlist: { provider: 'Synthetic watchlist', version: watchlistVersion, publishedOn: '2026-10-01', hasNext: !sanctionsActive },
      cases: [{ caseId: 'cp-case-b', aircraft: 'SYN-CP-B-REG', category: 'B', lessee: 'SYN LESSEE BRAVO', returnDate: '2026-10-20', latestRun: null }],
    };

    const fetcher = vi.fn(async (url: string, init?: RequestInit) => {
      if (url === '/api/agents') {
        return new Response(JSON.stringify({ ...vnbFleet, watchlist: { ...vnbFleet.watchlist, version: watchlistVersion, hasNext: !sanctionsActive } }), { status: 200 });
      }
      if (url === '/api/agents/outbox') {
        const items = invoiceApproved
          ? [{ id: 'OUT-INV-B', caseId: 'cp-case-b', channel: 'billing', kind: 'invoice', summary: 'Reserve arrears invoice 2026-09: 13,312.50 USD', authorisedBy: 'fin-1', authorityBasis: 'L3 approved by fin-1', at: '2026-10-14T00:05:00Z' }]
          : [];
        return new Response(JSON.stringify({ simulatedDelivery: true, items }), { status: 200 });
      }
      if (url === '/api/cases/cp-case-b/agent-actions/ACT-INV/decisions' && init?.method === 'POST') {
        invoiceApproved = true;
        return new Response(JSON.stringify(buildVnbRun().actions[0]), { status: 200 });
      }
      if (url === '/api/agents/watchlist/publish-next' && init?.method === 'POST') {
        watchlistVersion = 2;
        sanctionsActive = true;
        return new Response(JSON.stringify({ version: 2, rescreened: [{ caseId: 'cp-case-b', runId: 'RUN-cp-case-b-002', alerts: 1, screeningStatus: 'potential-match' }] }), { status: 200 });
      }
      return new Response(JSON.stringify(buildVnbRun()), { status: 200 });
    });
    vi.stubGlobal('fetch', fetcher);

    // 1. Presenter views SYN-CP-B-REG and clicks one-click Switch to Finance reviewer
    const { rerender } = render(<AgentOperations session={session('presenter')} onSwitchPersona={onSwitchPersona} />);
    const inbox = (await screen.findByRole('heading', { name: 'Approvals inbox (2)' })).closest('section')!;
    fireEvent.click(within(inbox).getAllByRole('button', { name: 'Switch to Finance reviewer' })[0]);
    expect(onSwitchPersona).toHaveBeenCalledWith('fin-1');

    // 2. Finance reviewer approves the L3 invoice draft
    rerender(<AgentOperations session={session('finance-reviewer')} onSwitchPersona={onSwitchPersona} />);
    const finReason = await screen.findByLabelText('Reason for Reserve arrears invoice 2026-09: 13,312.50 USD');
    fireEvent.change(finReason, { target: { value: 'Arrears verified against aircraft log.' } });
    fireEvent.click(screen.getByRole('button', { name: 'Approve' }));
    expect(await screen.findByText(/approved and queued in outbound dispatches/)).toBeTruthy();

    const countersAfterApproval = screen.getByLabelText('Agent run counters');
    expect(within(countersAfterApproval).getByText('Decided by humans').closest('div')?.querySelector('dd')?.textContent).toBe('1');
    const ledgerAfterApproval = screen.getByRole('list', { name: 'Specialist activity and outcomes' });
    expect(within(ledgerAfterApproval).getByText('L3 · Approved by human')).toBeTruthy();
    expect(within(ledgerAfterApproval).getByText(/Simulated dispatch \(billing\):/)).toBeTruthy();

    // 3. Presenter publishes watchlist v2 -> sanctions hold, L2 Restrict counterparty blocked, approved invoice preserved
    rerender(<AgentOperations session={session('presenter')} onSwitchPersona={onSwitchPersona} />);
    fireEvent.click(await screen.findByRole('button', { name: 'Publish watchlist update' }));
    expect(await screen.findByText('Held: open sanctions alert')).toBeTruthy();
    expect(screen.getByRole('heading', { name: 'Expired drafts' })).toBeTruthy();

    const ledgerAfterSanctions = screen.getByRole('list', { name: 'Specialist activity and outcomes' });
    expect(within(ledgerAfterSanctions).getByText('Restrict counterparty')).toBeTruthy();
    expect(within(ledgerAfterSanctions).getByText('L2 · Blocked by policy')).toBeTruthy();
    expect(within(ledgerAfterSanctions).getByText('L3 · Approved by human')).toBeTruthy();
    expect(within(ledgerAfterSanctions).getByText(/Simulated dispatch \(billing\):/)).toBeTruthy();
  });

  it('renders icon-backed policy verdict chips on run trace steps and policy checks', async () => {
    const tracedRun: AgentRun = {
      ...run,
      steps: [
        { sequence: 1, agentId: 'records-digitisation', kind: 'policy-check', summary: 'records.request-missing: execute. L4 - autonomous: executes automatically.' },
        { sequence: 2, agentId: 'utilisation-reserves', kind: 'policy-check', summary: 'invoice.issue: approval-required. L3 - simulated invoice after finance approval.' },
        { sequence: 3, agentId: 'transition-planning', kind: 'policy-check', summary: 'mro.book-slot: recommend-only. L2 - recommend: cannot book slots directly.' },
        { sequence: 4, agentId: 'contract-compliance', kind: 'policy-check', summary: 'aircraft.release: forbidden. Action is outside agent ownership.' },
      ],
      policyChecks: [
        { sequence: 1, agentId: 'records-digitisation', autonomy: 'L4', actionKind: 'records.request-missing', actionTitle: 'Request missing records', outcome: 'execute', approvalRole: null, reason: 'L4 - autonomous: executes automatically.' },
        { sequence: 2, agentId: 'utilisation-reserves', autonomy: 'L3', actionKind: 'invoice.issue', actionTitle: 'Issue invoice', outcome: 'approval-required', approvalRole: 'finance-reviewer', reason: 'L3 - simulated invoice after finance approval.' },
        { sequence: 3, agentId: 'transition-planning', autonomy: 'L2', actionKind: 'mro.book-slot', actionTitle: 'Book MRO slot', outcome: 'recommend-only', approvalRole: null, reason: 'L2 - recommend: cannot book slots directly.' },
        { sequence: 4, agentId: 'contract-compliance', autonomy: 'L3', actionKind: 'aircraft.release', actionTitle: 'aircraft.release', outcome: 'forbidden', approvalRole: null, reason: 'Action is outside agent ownership.' },
      ],
    };
    vi.stubGlobal('fetch', vi.fn(async (url: string) => new Response(JSON.stringify(
      url === '/api/agents' ? fleet : url === '/api/agents/outbox' ? { simulatedDelivery: true, items: [] } : tracedRun,
    ), { status: 200 })));
    render(<AgentOperations session={session('presenter')} />);

    await screen.findByRole('heading', { name: 'Checks for SYN-B' });
    fireEvent.click(screen.getByText('Behind the scenes'));
    const traceSection = screen.getByRole('heading', { name: 'Run trace' }).closest('section')!;
    expect(within(traceSection).getAllByText('Executed')).toHaveLength(2);
    expect(within(traceSection).getAllByText('Waiting for Finance reviewer')).toHaveLength(2);
    expect(within(traceSection).getAllByText('Blocked: recommend-only')).toHaveLength(2);
    expect(within(traceSection).getAllByText('Blocked: forbidden')).toHaveLength(2);
    expect(traceSection.querySelectorAll('.av-agents-verdict-chip svg.av-agents-badge-icon').length).toBeGreaterThanOrEqual(8);
    expect(within(traceSection).getByText('1 executed (L4)')).toBeTruthy();
    expect(within(traceSection).getByText('1 waiting for approval (L3)')).toBeTruthy();
    expect(within(traceSection).getByText('2 blocked by policy (L2)')).toBeTruthy();
    fireEvent.click(within(traceSection).getByRole('button', { name: 'Tools & notes (0)' }));
    expect(within(traceSection).getByText('No trace steps match this filter.')).toBeTruthy();
    fireEvent.click(within(traceSection).getByRole('button', { name: 'Policy & decisions (4)' }));
    expect(within(traceSection).getAllByText('Blocked: recommend-only')).toHaveLength(2);
  });

  it('lets the approval role cancel the pause with a reason and lists expired drafts', async () => {
    const fetchMock = stubApi();
    render(<AgentOperations session={session('finance-reviewer')} />);

    const reason = await screen.findByLabelText('Reason for the approval pause');
    fireEvent.change(reason, { target: { value: 'Superseded by a new reading.' } });
    const cancel = screen.getByRole('button', { name: 'Cancel approval pause' });
    cancel.focus();
    expect(document.activeElement).toBe(cancel);
    await userEvent.setup().keyboard('{Enter}');

    const cancelUrl = '/api/cases/cp-case-b/agent-runs/RUN-cp-case-b-001/approval/cancel';
    await waitFor(() => expect(fetchMock.mock.calls.some(([url]) => url === cancelUrl)).toBe(true));
    const [, init] = fetchMock.mock.calls.find(([url]) => url === cancelUrl)!;
    expect(JSON.parse(String(init!.body))).toEqual({ reason: 'Superseded by a new reading.' });
    cleanup();

    const expired: AgentRun = { ...run, approvalStatus: 'expired', approvalExpiresAt: null,
      actions: [{ ...run.actions[0], status: 'expired' }], route: 'transition-hold' };
    vi.stubGlobal('fetch', vi.fn(async (url: string) => new Response(JSON.stringify(
      url === '/api/agents' ? fleet : url === '/api/agents/outbox' ? { simulatedDelivery: true, items: [] } : expired), { status: 200 })));
    render(<AgentOperations session={session('legal-reviewer')} />);

    expect(await screen.findByRole('heading', { name: 'Expired drafts' })).toBeTruthy();
    expect(screen.getByText(/Approval pause ended; undecided drafts expired/)).toBeTruthy();
    expect(screen.getByText('Held: open sanctions alert')).toBeTruthy();
    expect(screen.queryByRole('heading', { name: 'End the approval pause' })).toBeNull();
  });

  it('shows the cancel gate to a role that cannot end the pause', async () => {
    stubApi();
    render(<AgentOperations session={session('legal-reviewer')} />);
    expect(await screen.findByText('Only Finance reviewer can cancel this pause.')).toBeTruthy();
  });

  it('records an explicitly chosen alternative without booking a slot', async () => {
    const recommendation: AgentRun['recommendations'][number] = {
      id: 'REC-1', caseId: 'cp-case-b', agentId: 'transition-planning', kind: 'transition-plan',
      title: 'Select a slot', rationale: 'Lowest cost.', severity: 'medium', options: [],
      evidence: [], data: { action: 'select-slot' }, deciders: ['presenter'], evidenceHash: 'hash-1',
      status: 'pending', decidedBy: null, decisionReason: null, outboxId: null,
      slotOptions: [
        { id: 'SYN-MRO-A:SYN-SLOT-A1', slotId: 'SYN-SLOT-A1', partnerId: 'SYN-MRO-A', partnerName: 'SYN MRO ALPHA', start: '2026-10-26', estimatedCost: 100, currency: 'USD', recommended: true },
        { id: 'SYN-MRO-C:SYN-SLOT-C1', slotId: 'SYN-SLOT-C1', partnerId: 'SYN-MRO-C', partnerName: 'SYN MRO CHARLIE', start: '2026-10-28', estimatedCost: 120, currency: 'USD', recommended: false },
      ],
    };
    const fetcher = vi.fn(async (url: string, init?: RequestInit) => {
      if (init?.method === 'POST') return new Response(JSON.stringify(recommendation), { status: 200 });
      const body = url === '/api/agents' ? fleet
        : url === '/api/agents/outbox' ? { simulatedDelivery: true, items: [] }
          : { ...run, recommendations: [recommendation] };
      return new Response(JSON.stringify(body), { status: 200 });
    });
    vi.stubGlobal('fetch', fetcher);
    render(<AgentOperations session={session('presenter')} />);

    const heading = await screen.findByRole('heading', { name: /Select a slot Awaiting decision/ });
    const article = heading.closest('article')!;
    expect(within(article).getByText(/does not place a hold/)).toBeTruthy();
    expect(within(article).getAllByText(/\(estimate\)/)).toHaveLength(2);
    expect(within(article).getByText(/26 Oct 2026/)).toBeTruthy();
    const reason = within(article).getByLabelText('Reason for Select a slot') as HTMLTextAreaElement;
    fireEvent.change(reason, { target: { value: 'Reviewed the options.' } });
    expect((within(article).getByRole('button', { name: 'Record slot choice' }) as HTMLButtonElement).disabled).toBe(true);
    fireEvent.click(within(article).getByRole('radio', { name: /Alternative: SYN-SLOT-C1/ }));
    fireEvent.click(within(article).getByRole('button', { name: 'Record slot choice' }));
    await waitFor(() => expect(fetcher.mock.calls.some(([, init]) => init?.method === 'POST')).toBe(true));
    const [, init] = fetcher.mock.calls.find(([, call]) => call?.method === 'POST')!;
    expect(JSON.parse(String(init?.body))).toMatchObject({
      decision: 'accept', optionId: 'SYN-MRO-C:SYN-SLOT-C1', runId: run.runId, reason: 'Reviewed the options.', evidenceHash: 'hash-1',
    });
  });
});
