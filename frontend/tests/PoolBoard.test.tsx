import { act, cleanup, fireEvent, render, renderHook, screen, waitFor, within } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { PresenterDrawer, PresenterModeProvider } from '../src/journey/presenterMode';
import PoolBoard from '../src/journey/PoolBoard';
import type { CaseRecord, Session } from '../src/journey/api';
import { deriveProgress } from '../src/journey/model';
import { useFleet, type FleetEntry } from '../src/journey/useFleet';

const session: Session = {
  id: 'presenter',
  displayName: 'Demo Presenter',
  role: 'presenter',
  caseScopes: ['cp-case-a', 'cp-case-b', 'cp-case-c'],
  csrfToken: 'csrf',
};

const auditEvent = (sequence: number, actor: string, action: string, detail: string) => ({
  sequence, revision: sequence, actor, action, detail, at: '2026-10-30T10:00:00Z',
});

function entry(caseId: string, audit: CaseRecord['audit']): FleetEntry {
  const revision = audit.length;
  const record: CaseRecord = {
    caseId,
    revision,
    basis: [{ version: 1 }],
    audit,
    releaseReadiness: {
      caseId,
      caseRevision: revision,
      decisions: { technical: null, finance: null, legal: null },
      blockers: ['technical_review_not_accepted', 'reserve_not_approved', 'obligations_not_signed_off'],
      released: false,
    },
  };
  return { record, progress: deriveProgress(record) };
}

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('PoolBoard scripted demo stages', () => {
  it('keeps seeded examples at the live gate with optional scripted annotations', () => {
    const investigation = [
      auditEvent(1, 'presenter', 'journey', 'Package received.'),
      auditEvent(2, 'records-agent', 'journey', 'Cross-checked records.'),
      auditEvent(3, 'assessment-service', 'create-work-item', 'review'),
    ];
    const technicalDecision = auditEvent(4, 'demo-seeder', 'technical-review.decided', '{"decision":"accept"}');
    const financeDecision = auditEvent(5, 'demo-seeder', 'reserve.decided', '{"decision":"approve"}');
    const entries = [
      entry('cp-case-c', investigation),
      entry('cp-case-b', [...investigation, technicalDecision]),
      entry('cp-case-a', [...investigation, technicalDecision, financeDecision]),
    ];

    render(
      <PresenterModeProvider initialEnabled>
        <PoolBoard session={session} entries={entries} state="ready" onOpen={() => {}} onRefresh={() => {}} />
        <PresenterDrawer />
      </PresenterModeProvider>,
    );

    const technicalCard = screen.getByRole('button', { name: /Fictional Aero SYN-WB-300 SYN-CP-C-REG: Waiting for technical reviewer/ });
    const financeCard = screen.getByRole('button', { name: /Fictional Regional SYN-RJ-200 SYN-CP-B-REG: Waiting for technical reviewer/ });
    const legalCard = screen.getByRole('button', { name: /Fictional Aero SYN-NB-100 SYN-CP-A-REG: Waiting for technical reviewer/ });
    expect(technicalCard.closest('li')?.querySelector('.av-gate-name')?.textContent).toBe('Technical review');
    expect(financeCard.closest('li')?.querySelector('.av-gate-name')?.textContent).toBe('Technical review');
    expect(legalCard.closest('li')?.querySelector('.av-gate-name')?.textContent).toBe('Technical review');
    expect(financeCard.textContent).not.toContain('Staged marker');
    fireEvent.click(screen.getByRole('button', { name: 'Presenter notes' }));
    fireEvent.click(screen.getByRole('checkbox', { name: 'Show staged board markers' }));
    expect(financeCard.textContent).toContain('Staged marker: Finance reserve');
    expect(legalCard.textContent).toContain('Staged marker: Legal sign-off');
    expect(financeCard.closest('li')?.querySelector('.av-gate-name')?.textContent).toBe('Technical review');
    fireEvent.click(screen.getByRole('checkbox', { name: 'Show staged board markers' }));
    expect(financeCard.textContent).not.toContain('Staged marker');
  });

  it('counts this reviewer and other reviewers without counting released or unavailable cases', () => {
    const technical = entry('cp-case-a', []);
    const financeBase = entry('cp-case-b', []);
    financeBase.record.releaseReadiness!.decisions.technical = 'accept';
    financeBase.progress = deriveProgress(financeBase.record);
    const releasedBase = entry('cp-case-c', [auditEvent(1, 'presenter', 'aircraft.released', '{}')]);
    releasedBase.record.releaseReadiness!.decisions = { technical: 'accept', finance: 'approve', legal: 'signed-off' };
    releasedBase.record.releaseReadiness!.released = true;
    releasedBase.progress = deriveProgress(releasedBase.record);
    const unavailable = { ...entry('case-001', []), historyUnavailable: true };
    render(<PoolBoard session={{ ...session, role: 'technical-reviewer' }} entries={[technical, financeBase, releasedBase, unavailable]}
      state="ready" onOpen={() => {}} onRefresh={() => {}} />);

    expect(screen.getByText(/1 needs a decision from you.*1 is waiting on other reviewers/)).toBeTruthy();
    expect(screen.getByText('Known waiting on people').nextElementSibling?.textContent).toBe('2');
    expect(screen.getByText('Known released').nextElementSibling?.textContent).toBe('1');
    expect(within(screen.getByRole('region', { name: 'Current gate unavailable' })).getByRole('button', { name: /SYN-FLEET-01/ })).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Open the 3D hangar' })).toBeNull();
  });

  it.each([
    ['technical-reviewer', { technical: 'reject', finance: null, legal: null }, 'Technical review'],
    ['finance-reviewer', { technical: 'accept', finance: 'return', legal: null }, 'Finance reserve'],
    ['legal-reviewer', { technical: 'accept', finance: 'approve', legal: 'rejected' }, 'Legal sign-off'],
  ] as const)('shows returned work separately for its %s', (role, decisions, gate) => {
    const returned = entry('cp-case-a', []);
    returned.record.releaseReadiness!.decisions = decisions;
    returned.progress = deriveProgress(returned.record);
    const open = vi.fn();
    const { rerender } = render(<PoolBoard session={{ ...session, role }} entries={[returned]} state="ready" onOpen={open} onRefresh={() => {}} />);

    expect(screen.getByText(/No decisions are ready for you\. 1 returned case needs your attention/)).toBeTruthy();
    expect(screen.getByText('Waiting on people').nextElementSibling?.textContent).toBe('0');
    const returnedWork = screen.getByRole('region', { name: 'Returned work for you' });
    fireEvent.click(within(returnedWork).getByRole('button', { name: new RegExp(`Returned at ${gate}`) }));
    expect(open).toHaveBeenCalledWith('cp-case-a');
    rerender(<PoolBoard session={session} entries={[returned]} state="ready" onOpen={open} onRefresh={() => {}} />);
    expect(screen.queryByRole('region', { name: 'Returned work for you' })).toBeNull();
    expect(screen.getByText(/1 case was returned, separate from ready decisions/)).toBeTruthy();
  });

  it('does not imply an empty fleet when loading or a failed case load', () => {
    const refresh = vi.fn();
    const props = { session, entries: [], onOpen: () => {}, onRefresh: refresh };
    const { rerender } = render(<PoolBoard {...props} state="loading" />);
    expect(screen.getByText('Loading the fleet…')).toBeTruthy();
    expect(screen.getByText('Aircraft shown').nextElementSibling?.textContent).toBe('—');
    rerender(<PoolBoard {...props} state="error" />);
    expect(screen.getByText('Fleet status is unavailable.')).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: 'Refresh the fleet' }));
    expect(refresh).toHaveBeenCalledOnce();
  });

  it('uses package history for the live gate and reports unavailable history', async () => {
    const record = entry('cp-case-a', []).record;
    record.arrival = { contractVersion: 1, caseId: record.caseId, caseRevision: record.revision,
      state: 'ready', missingSources: [], canComplete: false };
    let historyAvailable = true;
    vi.stubGlobal('fetch', vi.fn(async (url: string) => {
      if (url.endsWith('/history')) return historyAvailable
        ? new Response(JSON.stringify({ events: [{ eventType: 'package-received' }] }), { status: 200 })
        : new Response('', { status: 503 });
      return new Response(JSON.stringify(url.endsWith('/release-readiness') ? record.releaseReadiness : record), { status: 200 });
    }));
    const scoped = { ...session, caseScopes: ['cp-case-a'] };
    const { result } = renderHook(() => useFleet(scoped));
    await waitFor(() => expect(result.current.state).toBe('ready'));
    expect(result.current.entries[0].progress.stepIndex).toBe(2);
    expect(result.current.entries[0].historyUnavailable).toBe(false);
    historyAvailable = false;
    await act(async () => { await result.current.reload(); });
    await waitFor(() => expect(result.current.entries[0].historyUnavailable).toBe(true));
  });

  it('reports a partial fleet when a scoped case cannot load', async () => {
    const record = entry('cp-case-a', []).record;
    vi.stubGlobal('fetch', vi.fn(async (url: string) => {
      if (url.includes('cp-case-b')) return new Response('', { status: 503 });
      return new Response(JSON.stringify(url.endsWith('/release-readiness') ? record.releaseReadiness : record), { status: 200 });
    }));
    const scoped = { ...session, caseScopes: ['cp-case-a', 'cp-case-b'] };
    const { result } = renderHook(() => useFleet(scoped));
    await waitFor(() => expect(result.current.state).toBe('error'));
    expect(result.current.entries).toHaveLength(1);
  });

  it('surfaces agent hold and L3/L2 badges on aircraft cards from latestRun summaries', async () => {
    const held: FleetEntry = {
      ...entry('cp-case-b', []),
      agentSummary: {
        runId: 'RUN-b-1', startedAt: '2026-10-30T10:00:00Z', outcome: 'Held', trigger: 'watchlist',
        route: 'transition-hold', approvalStatus: 'pending', pendingApprovals: 2, pendingRecommendations: 1,
      },
    };
    const recommended: FleetEntry = {
      ...entry('cp-case-a', []),
      agentSummary: {
        runId: 'RUN-a-1', startedAt: '2026-10-30T10:00:00Z', outcome: 'Recommended', trigger: 'manual',
        route: 'transition-planning', approvalStatus: 'completed', pendingApprovals: 0, pendingRecommendations: 1,
      },
    };

    render(<PoolBoard session={session} entries={[held, recommended]} state="ready" onOpen={() => {}} onRefresh={() => {}} />);

    const cardB = screen.getByRole('button', { name: /SYN-CP-B-REG.*Sanctions hold, L3 · 2 drafts waiting/ });
    expect(within(cardB).getByText('Sanctions hold')).toBeTruthy();
    expect(within(cardB).getByText('L3 · 2 drafts waiting')).toBeTruthy();
    const cardA = screen.getByRole('button', { name: /SYN-CP-A-REG.*L2 · 1 recommendation/ });
    expect(within(cardA).getByText('L2 · 1 recommendation')).toBeTruthy();

    const record = entry('cp-case-a', []).record;
    vi.stubGlobal('fetch', vi.fn(async (url: string) => {
      if (url === '/api/agents') {
        return new Response(JSON.stringify({
          cases: [{
            caseId: 'cp-case-a', aircraft: 'SYN-CP-A-REG', category: 'A', lessee: 'Altair', returnDate: '2026-11-30',
            latestRun: { runId: 'RUN-a-2', startedAt: '2026-10-30T10:00:00Z', outcome: 'Paused', trigger: 'manual', route: 'transition-planning', approvalStatus: 'pending', pendingApprovals: 1, pendingRecommendations: 1 },
          }],
        }), { status: 200 });
      }
      return new Response(JSON.stringify(url.endsWith('/release-readiness') ? record.releaseReadiness : record), { status: 200 });
    }));
    const { result } = renderHook(() => useFleet({ ...session, caseScopes: ['cp-case-a'] }));
    await waitFor(() => expect(result.current.state).toBe('ready'));
    expect(result.current.entries[0].agentSummary?.pendingApprovals).toBe(1);
    expect(result.current.entries[0].agentSummary?.route).toBe('transition-planning');
  });
});
