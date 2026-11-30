import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import CaseJourney from '../src/journey/CaseJourney';
import type { AgentRun } from '../src/agents/agentsApi';

const at = '2026-10-30T10:00:00Z';
const baseCase = {
  caseId: 'cp-case-b',
  revision: 4,
  basis: [{ version: 1 }],
  audit: [
    { sequence: 1, revision: 1, actor: 'presenter', action: 'journey', detail: 'Package received.', at },
    { sequence: 2, revision: 2, actor: 'reviewer', action: 'technical-review', detail: 'Accepted technical review.', at },
  ],
};

function makeRun(overrides: Partial<AgentRun> = {}): AgentRun {
  return {
    runId: 'RUN-cp-case-b-001',
    caseId: 'cp-case-b',
    aircraft: 'SYN-CP-B-REG',
    lessee: 'SYN LESSEE BRAVO',
    trigger: 'manual',
    startedAt: at,
    watchlistVersion: 1,
    outcome: 'Drafts waiting.',
    route: 'transition-planning',
    screeningStatus: 'clear',
    aiStatus: 'not-requested',
    aiRunId: null,
    advisories: [],
    approvalStatus: 'pending',
    approvalExpiresAt: null,
    agents: [
      { agentId: 'records-digitisation', name: 'Records Digitisation Agent', autonomy: 'L4', status: 'attention', headline: '1 blocking gap; request sent autonomously.' },
      { agentId: 'utilisation-reserves', name: 'Utilisation & Reserves Agent', autonomy: 'L3', status: 'awaiting-approval', headline: 'Invoice drafted for finance review.' },
      { agentId: 'contract-compliance', name: 'Contract Compliance Agent', autonomy: 'L3', status: 'awaiting-approval', headline: '1 notice drafted for legal sign-off.' },
      { agentId: 'transition-planning', name: 'Transition Planning Agent', autonomy: 'L2', status: 'recommended', headline: 'Recommends SYN-SLOT-A1.' },
    ],
    steps: [],
    policyChecks: [
      { sequence: 1, agentId: 'transition-planning', autonomy: 'L2', actionKind: 'mro.book-slot', actionTitle: 'Book MRO slot', outcome: 'recommend-only', approvalRole: null, reason: 'L2 recommend only.' },
    ],
    handoffs: [],
    findings: [
      { id: 'SEC-06-1', agentId: 'records-digitisation', severity: 'warning', rule: 'SEC-06', summary: 'Instruction-like task card quarantined.', evidence: ['TC-1'] },
    ],
    actions: [
      {
        id: 'ACT-REC', caseId: 'cp-case-b', agentId: 'records-digitisation', kind: 'records.request-missing',
        title: 'Request missing LLP record', body: 'Signed LLP history.', amount: null, currency: null,
        policyOutcome: 'execute', approvalRole: null, evidenceHash: 'hash-rec', evidence: ['LLP-1'], caveats: [],
        status: 'executed', decidedBy: 'records-digitisation', decisionReason: null, outboxId: 'OUT-1', autonomy: 'L4',
      },
      {
        id: 'ACT-INV', caseId: 'cp-case-b', agentId: 'utilisation-reserves', kind: 'invoice.issue',
        title: 'Reserve arrears invoice', body: '182.5 FH vs 176.5 FH reported.', amount: 13312.5, currency: 'USD',
        policyOutcome: 'approval-required', approvalRole: 'finance-reviewer', evidenceHash: 'hash-inv', evidence: ['RPT-1'], caveats: [],
        status: 'pending-approval', decidedBy: null, decisionReason: null, outboxId: null, autonomy: 'L3',
      },
      {
        id: 'ACT-NOT', caseId: 'cp-case-b', agentId: 'contract-compliance', kind: 'notice.send',
        title: 'Payment default notice', body: 'Reserves unpaid after grace period.', amount: null, currency: null,
        policyOutcome: 'approval-required', approvalRole: 'legal-reviewer', evidenceHash: 'hash-not', evidence: ['CL-1'], caveats: [],
        status: 'approved', decidedBy: 'legal-1', decisionReason: 'Clause verified in Agents view.', outboxId: 'OUT-NOT', autonomy: 'L3',
      },
    ],
    recommendations: [
      {
        id: 'REC-SLOT', caseId: 'cp-case-b', agentId: 'transition-planning', kind: 'transition-plan',
        title: 'Induct SYN-CP-B-REG at SYN MRO ALPHA slot SYN-SLOT-A1', rationale: 'Lowest estimated cost.', severity: 'medium', options: [],
        evidence: [], data: {}, deciders: ['presenter'], evidenceHash: 'hash-slot', status: 'pending',
        decidedBy: null, decisionReason: null, outboxId: null, autonomy: 'L2',
        slotOptions: [
          { id: 'SYN-MRO-A:SYN-SLOT-A1', slotId: 'SYN-SLOT-A1', partnerId: 'SYN-MRO-A', partnerName: 'SYN MRO ALPHA', start: '2026-10-26', estimatedCost: 203000, currency: 'USD', recommended: true },
          { id: 'SYN-MRO-C:SYN-SLOT-C1', slotId: 'SYN-SLOT-C1', partnerId: 'SYN-MRO-C', partnerName: 'SYN MRO CHARLIE', start: '2026-10-28', estimatedCost: 215000, currency: 'USD', recommended: false },
        ],
      },
    ],
    partnerMessages: [],
    ...overrides,
  };
}

function json(body: unknown, status = 200) {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
}

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('CaseJourney agent summary strip and gate-aligned approvals', () => {
  it('shows the cockpit agent summary strip, Gate 3 L4 records summary, Gate 4 inline Finance draft approval, Gate 5 Legal decision sync, and Gate 6 readiness', async () => {
    let currentRun = makeRun();
    const onOpenAgents = vi.fn();
    const onSwitchPersona = vi.fn();

    const fetchMock = vi.fn(async (url: string, init?: RequestInit) => {
      if (url === '/api/cases/cp-case-b') return json(baseCase);
      if (url === '/api/cases/cp-case-b/release-readiness') {
        return json({
          caseId: 'cp-case-b', caseRevision: 4,
          decisions: { technical: 'accept', finance: null, legal: null },
          released: false, blockers: ['reserve_not_approved', 'obligations_not_signed_off'],
        });
      }
      if (url === '/api/cases/cp-case-b/history') return json({ events: [] });
      if (url === '/api/cases/cp-case-b/technical-reviews') return json({ basisVersion: 1, decisions: [{ current: true, actor: 'reviewer', decision: 'accept', reason: 'Checked.', at }] });
      if (url === '/api/cases/cp-case-b/reserve') {
        return json({
          period: '2026-09', status: 'ReadyForReview', reviewBasisFingerprint: 'fp-1', payableTotal: 59312.5,
          calculationBasis: 'Contract rates.', blockers: [],
          lines: [{ contractLine: 'Airframe', units: 182.5, unitsExact: '182.5', unitRate: 325, unitRateExact: '325.00', currency: 'USD', unit: 'FH', amount: 59312.5 }],
        });
      }
      if (url === '/api/cases/cp-case-b/obligations') {
        return json({ state: 'Needs review', reasons: [], reviewBasisFingerprint: 'fp-legal', drafts: [{ id: 'd-1', obligationId: 'ob-1', status: 'Current', body: 'Return notice.' }] });
      }
      if (url === '/api/cases/cp-case-b/readiness') return json({ sentence: 'Return soon.' });
      if (url === '/api/cases/cp-case-b/agent-runs/latest') return json(currentRun);
      if (url === '/api/v1/cases/cp-case-b/specialists/roles') return json({ contractVersion: 1, caseId: 'cp-case-b', roles: [] });
      if (url === '/api/cases/cp-case-b/agent-actions/ACT-INV/decisions' && init?.method === 'POST') {
        currentRun = makeRun({
          approvalStatus: 'completed',
          actions: currentRun.actions.map(action => action.id === 'ACT-INV'
            ? { ...action, status: 'approved', decidedBy: 'fin-1', decisionReason: 'Approved inline in Gate 4.', outboxId: 'OUT-INV' }
            : action),
        });
        return json(currentRun.actions[1]);
      }
      if (url === '/api/cases/cp-case-b/agent-recommendations/REC-SLOT/decisions' && init?.method === 'POST') {
        const payload = JSON.parse(String(init.body)) as { optionId?: string; reason?: string };
        currentRun = makeRun({
          approvalStatus: 'completed',
          actions: currentRun.actions,
          recommendations: currentRun.recommendations.map(rec => rec.id === 'REC-SLOT'
            ? { ...rec, status: 'accepted', decidedBy: 'presenter', decisionReason: payload.reason ?? null, selectedOptionId: payload.optionId ?? null }
            : rec),
        });
        return json(currentRun.recommendations[0]);
      }
      return json({}, 404);
    });
    vi.stubGlobal('fetch', fetchMock);

    const presenter = { id: 'presenter', displayName: 'Pat Presenter', role: 'presenter', caseScopes: ['cp-case-b'], csrfToken: 'csrf-p' };
    const finance = { id: 'fin-1', displayName: 'Fin Analyst', role: 'finance-reviewer', caseScopes: ['cp-case-b'], csrfToken: 'csrf-f' };

    const { rerender } = render(
      <CaseJourney session={presenter} caseId="cp-case-b" onBack={vi.fn()} onChanged={vi.fn()} onOpenCase={vi.fn()}
        onOpenAgents={onOpenAgents} onSwitchPersona={onSwitchPersona} />,
    );

    // Cockpit summary strip shows autonomy counts and route
    const strip = await screen.findByRole('region', { name: 'Latest agent run summary' });
    expect(within(strip).getByText('Route: transition planning')).toBeTruthy();
    expect(within(strip).getByText('Paused for approval')).toBeTruthy();
    expect(within(strip).getByText('L4 automatic').closest('div')?.querySelector('dd')?.textContent).toBe('1');
    expect(within(strip).getByText(/L3 waiting/).closest('div')?.querySelector('dd')?.textContent).toBe('1');
    expect(within(strip).getByText('Human decided').closest('div')?.querySelector('dd')?.textContent).toBe('1');
    expect(within(strip).getByText(/L2 recommendations/).closest('div')?.querySelector('dd')?.textContent).toBe('1');
    fireEvent.click(within(strip).getByRole('button', { name: 'Open full Agents view' }));
    expect(onOpenAgents).toHaveBeenCalledTimes(1);

    // Gate 4 (Finance) opens automatically as current gate; presenter sees Switch to Finance reviewer
    const finSection = screen.getByRole('region', { name: 'Agent drafts for finance' });
    expect(within(finSection).getByText(/Reserve arrears invoice/)).toBeTruthy();
    fireEvent.click(within(finSection).getByRole('button', { name: 'Switch to Finance reviewer' }));
    expect(onSwitchPersona).toHaveBeenCalledWith('fin-1');

    // Switch to Finance reviewer and approve the L3 invoice draft inline inside Gate 4
    rerender(
      <CaseJourney session={finance} caseId="cp-case-b" onBack={vi.fn()} onChanged={vi.fn()} onOpenCase={vi.fn()}
        onOpenAgents={onOpenAgents} onSwitchPersona={onSwitchPersona} />,
    );
    const finInput = await screen.findByLabelText('Reason for agent draft Reserve arrears invoice');
    fireEvent.change(finInput, { target: { value: 'Approved inline in Gate 4.' } });
    fireEvent.click(screen.getByRole('button', { name: 'Approve draft' }));

    await waitFor(() => expect(fetchMock.mock.calls.some(([url, init]) =>
      url === '/api/cases/cp-case-b/agent-actions/ACT-INV/decisions' && init?.method === 'POST')).toBe(true));
    expect(await screen.findByText(/Approved inline in Gate 4\./)).toBeTruthy();
    expect(screen.getByText(/Queued in simulated outbox\./)).toBeTruthy();

    // Gate 3 (Technical) shows L4 automatic action and SEC-06 security guardrail
    const rail = screen.getByRole('navigation', { name: 'Journey steps' });
    fireEvent.click(within(rail).getByRole('button', { name: /Technical/ }));
    const techSection = screen.getByRole('region', { name: 'Agent checks for technical review' });
    expect(within(techSection).getByText('L4 · Executed automatically')).toBeTruthy();
    expect(within(techSection).getByText('Security guardrail')).toBeTruthy();

    // Gate 5 (Legal) reflects the notice already approved on Agents
    fireEvent.click(within(rail).getByRole('button', { name: /Legal/ }));
    const legalSection = screen.getByRole('region', { name: 'Agent notice drafts for legal' });
    expect(within(legalSection).getByText('L3 · Approved')).toBeTruthy();
    expect(within(legalSection).getByText(/Clause verified in Agents view\./)).toBeTruthy();

    // Gate 6 (Release) shows all L3 drafts decided, Switch to Transition lead for Finance, and inline L2 slot selection for Transition lead
    fireEvent.click(within(rail).getByRole('button', { name: /Release/ }));
    const releaseSection = screen.getByRole('region', { name: 'Agent readiness summary' });
    expect(within(releaseSection).getByText('All L3 drafts decided')).toBeTruthy();
    expect(within(releaseSection).getByText(/Induct SYN-CP-B-REG at SYN MRO ALPHA slot SYN-SLOT-A1/)).toBeTruthy();
    fireEvent.click(within(releaseSection).getByRole('button', { name: 'Switch to Transition lead' }));
    expect(onSwitchPersona).toHaveBeenCalledWith('presenter');

    rerender(
      <CaseJourney session={presenter} caseId="cp-case-b" onBack={vi.fn()} onChanged={vi.fn()} onOpenCase={vi.fn()}
        onOpenAgents={onOpenAgents} onSwitchPersona={onSwitchPersona} />,
    );
    const presenterRail = await screen.findByRole('navigation', { name: 'Journey steps' });
    fireEvent.click(within(presenterRail).getByRole('button', { name: /Release/ }));
    const presenterRelease = screen.getByRole('region', { name: 'Agent readiness summary' });
    fireEvent.click(within(presenterRelease).getByRole('radio', { name: /Alternative: SYN-SLOT-C1/ }));
    fireEvent.change(within(presenterRelease).getByLabelText(/Reason for slot choice/), { target: { value: 'SYN MRO CHARLIE fits ferry timing.' } });
    fireEvent.click(within(presenterRelease).getByRole('button', { name: 'Record slot choice' }));

    await waitFor(() => expect(fetchMock.mock.calls.some(([url, init]) =>
      url === '/api/cases/cp-case-b/agent-recommendations/REC-SLOT/decisions' && init?.method === 'POST')).toBe(true));
    expect(await screen.findByText(/Selected slot SYN-SLOT-C1; no hold sent/)).toBeTruthy();
  });
});
