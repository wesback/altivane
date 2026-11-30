import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, describe, expect, it, vi } from 'vitest';
import SpecialistActivity from '../src/journey/SpecialistActivity';
import { SPECIALIST_WORKLOADS } from '../src/journey/specialistApi';

const caseId = 'cp-case-c';
const session = { id: 'reviewer', displayName: 'Riley Reviewer', role: 'technical-reviewer', caseScopes: [caseId], csrfToken: 'csrf-1' };

function json(body: unknown, status = 200) {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
}

function availability(statuses: Partial<Record<typeof SPECIALIST_WORKLOADS[number], string>> = {}) {
  return {
    contractVersion: 1,
    caseId,
    roles: SPECIALIST_WORKLOADS.map((workload) => ({
      workload,
      status: statuses[workload] ?? 'available',
    })),
  };
}

function completedRun(overrides: Record<string, unknown> = {}) {
  return {
    contractVersion: 1,
    caseId,
    runId: 'run-1',
    status: 'completed',
    roles: [{
      workload: 'records-digitisation',
      status: 'completed',
      agentVersion: '7',
      inputTokenEstimate: 200,
      outputTokens: 50,
      errorCode: null,
    }],
    results: [{
      workload: 'records-digitisation',
      agentVersion: '7',
      evidenceDisposition: 'available',
      evidence: [{
        evidenceId: 'ev-1',
        sourceId: 'records',
        recordId: 'SYN-REC-01',
        recordVersion: 1,
        excerpt: 'SYNTHETIC RAW EXCERPT MUST NOT BE DISPLAYED',
      }],
      output: {
        role: 'records-digitisation',
        summary: 'The record package contains a versioned item for review.',
        findings: [{
          statement: 'The record requires a reviewer check.',
          status: 'uncertain',
          evidenceIds: ['ev-1'],
          uncertainty: 'The source does not establish a final decision.',
        }],
        limitations: [],
      },
    }],
    ...overrides,
  };
}

function installFetch(
  getRoles: () => Response | Promise<Response> = () => json(availability({
    'utilisation-reserves': 'unauthorized',
    'transition-planning': 'unauthorized',
    'credit-sanctions-monitoring': 'unauthorized',
    'contract-compliance': 'unauthorized',
  })),
  postRun: (init?: RequestInit) => Response | Promise<Response> = () => json(completedRun()),
  getLatest: () => Response | Promise<Response> = () => json({ error: 'No agent run for this case yet.' }, 404),
) {
  const fetchMock = vi.fn(async (url: string, init?: RequestInit) => {
    if (url === `/api/v1/cases/${caseId}/specialists/roles` && (init?.method ?? 'GET') === 'GET') return getRoles();
    if (url === `/api/v1/cases/${caseId}/specialists/runs` && init?.method === 'POST') return postRun(init);
    if (url === `/api/cases/${caseId}/agent-runs/latest`) return getLatest();
    throw new Error(`unexpected request ${init?.method ?? 'GET'} ${url}`);
  });
  vi.stubGlobal('fetch', fetchMock);
  return fetchMock;
}

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe('SpecialistActivity', () => {
  it('keeps an empty live region present before availability updates', async () => {
    let resolveRoles!: (response: Response) => void;
    installFetch(() => new Promise((resolve) => { resolveRoles = resolve; }));
    render(<SpecialistActivity caseId={caseId} session={session} />);

    const liveRegion = screen.getByRole('status');
    expect(liveRegion.textContent).toBe('');
    resolveRoles(json(availability({
      'utilisation-reserves': 'unauthorized',
      'transition-planning': 'unauthorized',
      'credit-sanctions-monitoring': 'unauthorized',
      'contract-compliance': 'unauthorized',
    })));
    await waitFor(() => expect(liveRegion.textContent).toContain('Specialist availability loaded.'));
  });

  it('shows server-owned availability and does not claim an invocation before a run', async () => {
    installFetch(() => json(availability({
      'utilisation-reserves': 'unauthorized',
      'transition-planning': 'unconfigured',
      'credit-sanctions-monitoring': 'unauthorized',
      'contract-compliance': 'unauthorized',
    })));
    render(<SpecialistActivity caseId={caseId} session={session} />);

    expect(await screen.findByText('Available to run')).toBeTruthy();
    expect(screen.getByText('Other specialists require a different persona or configuration.')).toBeTruthy();
    expect((screen.getByRole('checkbox', { name: /Records Digitisation/ }) as HTMLInputElement).checked).toBe(true);
    expect(screen.queryByRole('checkbox', { name: /Transition Planning/ })).toBeNull();
    expect(screen.queryByText(/AI agent outcome validated/)).toBeNull();
  });

  it('summarizes when no specialist is available to this persona', async () => {
    installFetch(() => json(availability(Object.fromEntries(SPECIALIST_WORKLOADS.map((role) => [role, 'unconfigured'])))));
    render(<SpecialistActivity caseId={caseId} session={session} />);

    expect(await screen.findByText(/No specialists are available to run for this persona/)).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Run selected specialists' })).toBeNull();
  });

  it('announces waiting and renders validated findings with references but no source excerpt', async () => {
    let resolveRun!: (response: Response) => void;
    const fetchMock = installFetch(undefined, () => new Promise((resolve) => { resolveRun = resolve; }));
    const user = userEvent.setup();
    render(<SpecialistActivity caseId={caseId} session={session} />);

    const liveRegion = await screen.findByRole('status');
    await screen.findByRole('button', { name: 'Run selected specialists' });
    const checkbox = screen.getByRole('checkbox', { name: /Records Digitisation/ });
    await user.tab();
    expect(document.activeElement).toBe(checkbox);
    expect((checkbox as HTMLInputElement).checked).toBe(true);
    const button = screen.getByRole('button', { name: 'Run selected specialists' });
    await user.tab();
    expect(document.activeElement).toBe(button);
    await user.tab({ shift: true });
    expect(document.activeElement).toBe(checkbox);
    await user.keyboard(' ');
    expect((checkbox as HTMLInputElement).checked).toBe(false);
    await user.keyboard(' ');
    expect((checkbox as HTMLInputElement).checked).toBe(true);

    fireEvent.click(button);
    expect(liveRegion.textContent).toContain('Waiting for the API to finish');
    expect(fetchMock).toHaveBeenCalledWith(
      `/api/v1/cases/${caseId}/specialists/runs`,
      expect.objectContaining({
        method: 'POST',
        headers: expect.objectContaining({ 'X-CSRF-Token': session.csrfToken }),
        body: JSON.stringify({ roles: ['records-digitisation'] }),
      }),
    );

    resolveRun(json(completedRun()));
    expect(await screen.findByText('AI agent outcome validated for configured version 7.')).toBeTruthy();
    expect(screen.getByText('records: SYN-REC-01, version 1')).toBeTruthy();
    expect(screen.getByText(/The record requires a reviewer check/)).toBeTruthy();
    expect(screen.getByText('Human decision: none is recorded by this specialist run.')).toBeTruthy();
    expect(screen.getByText(/Input tokens \(estimated\): 200. Output tokens \(reported\): 50./)).toBeTruthy();
    expect(screen.queryByText(/SYNTHETIC RAW EXCERPT/)).toBeNull();
    expect(liveRegion.textContent).toContain('Specialist run completed.');
  });

  it.each([null, 0])('preserves unknown versus reported-zero output tokens (%s)', async (outputTokens) => {
    installFetch(undefined, () => json(completedRun({
      roles: [{
        workload: 'records-digitisation', status: 'completed', agentVersion: '7',
        inputTokenEstimate: 200, outputTokens, errorCode: null,
      }],
    })));
    render(<SpecialistActivity caseId={caseId} session={session} />);
    fireEvent.click(await screen.findByRole('button', { name: 'Run selected specialists' }));

    expect(await screen.findByText(new RegExp(`Output tokens \\(reported\\): ${outputTokens ?? 'Unavailable'}\\.`))).toBeTruthy();
    expect(screen.getByText(/Cost: unavailable; no rate or cloud bill is supplied/)).toBeTruthy();
  });

  it.each([
    { status: 403, code: 'forbidden', expected: 'Your signed-in role cannot access the selected specialist evidence.' },
    { status: 503, code: 'managed_agent_unconfigured', expected: 'A selected specialist is not configured.' },
    { status: 503, code: 'workflow_unavailable', expected: 'The specialist service is unavailable.' },
  ])('shows a distinct request failure for $code', async ({ status, code, expected }) => {
    installFetch(undefined, () => json({ contractVersion: 1, error: { code } }, status));
    render(<SpecialistActivity caseId={caseId} session={session} />);

    fireEvent.click(await screen.findByRole('button', { name: 'Run selected specialists' }));
    expect((await screen.findByRole('status')).textContent).toContain(expected);
  });

  it('shows filtered evidence and failed role states without upgrading them to success', async () => {
    installFetch(() => json(availability({
      'transition-planning': 'unauthorized',
      'credit-sanctions-monitoring': 'unauthorized',
      'contract-compliance': 'unauthorized',
    })), () => json({
      contractVersion: 1,
      caseId,
      runId: 'run-2',
      status: 'partial',
      roles: [
        { workload: 'records-digitisation', status: 'completed', agentVersion: '7', inputTokenEstimate: 200, outputTokens: 50, errorCode: null },
        { workload: 'utilisation-reserves', status: 'failed', agentVersion: '3', inputTokenEstimate: 150, outputTokens: null, errorCode: 'role_input_token_limit' },
      ],
      results: [{
        workload: 'records-digitisation',
        agentVersion: '7',
        evidenceDisposition: 'filtered',
        evidence: [],
        output: {
          role: 'records-digitisation',
          summary: 'No eligible evidence was available.',
          findings: [{
            statement: 'The source does not support a conclusion.',
            status: 'insufficient-evidence',
            evidenceIds: [],
            uncertainty: 'A human reviewer must assess the missing evidence.',
          }],
          limitations: [],
        },
      }],
    }));
    render(<SpecialistActivity caseId={caseId} session={session} />);

    fireEvent.click(await screen.findByRole('button', { name: 'Run selected specialists' }));
    expect(await screen.findByText(/Run status: Partially completed/)).toBeTruthy();
    expect(screen.getByText('Source records were filtered from this role view')).toBeTruthy();
    expect(screen.getByText('Configured version: 3')).toBeTruthy();
    expect(screen.getByText('Safe failure code: role_input_token_limit')).toBeTruthy();
    expect(screen.queryByText(/AI agent outcome validated for configured version 3/)).toBeNull();
  });

  const fleetRun = (overrides: Record<string, unknown> = {}) => ({
    runId: 'RUN-cp-case-c-001', caseId, startedAt: '2026-10-14T00:00:00Z', aiStatus: 'partial', aiRunId: 'run-1',
    advisories: [
      { role: 'records-digitisation', status: 'validated', claims: [{ statement: 'x', status: 'supported', evidenceIds: ['ev-1'] }],
        evidenceIds: ['ev-1'], agreement: 'agrees', agentVersion: '7', errorCode: null },
      { role: 'utilisation-reserves', status: 'unavailable', claims: [], evidenceIds: [], agreement: 'not-compared', agentVersion: null, errorCode: 'managed_timeout' },
    ],
    actions: [{ id: 'ACT-1', agentId: 'records-digitisation', title: 'Records notice', status: 'approved', decidedBy: 'legal-reviewer', approvalRole: 'legal-reviewer' },
      { id: 'ACT-2', agentId: 'utilisation-reserves', title: 'Reserve invoice', status: 'pending-approval', decidedBy: null, approvalRole: 'finance-reviewer' }],
    recommendations: [],
    ...overrides,
  });

  it('logs the latest agent run per role without showing an unavailable role as success', async () => {
    installFetch(undefined, undefined, () => json(fleetRun()));
    render(<SpecialistActivity caseId={caseId} session={session} />);

    const log = (await screen.findByRole('heading', { name: 'AI log for the latest agent run' })).closest('section')!;
    expect(log.textContent).toContain('AI unavailable for some roles');
    const items = screen.getAllByRole('listitem').filter((item) => log.contains(item));
    expect(items[0].textContent).toContain('Records Digitisation: Validated: 1 claim. Agent version: 7.');
    expect(items[0].textContent).toContain('Human decision: Records notice approved by legal-reviewer.');
    expect(items[1].textContent).toContain('Utilisation & Reserves: Unavailable; no result. Agent version: unavailable.');
    expect(items[1].textContent).toContain('Safe failure code: managed_timeout');
    expect(items[1].textContent).toContain('Reserve invoice awaiting finance-reviewer');
    expect(items[1].textContent).not.toMatch(/Validated|Completed/);
  });

  it('names the linked human decision for a specialist run that fed the agent run', async () => {
    let latest = json({ error: 'none' }, 404);
    installFetch(undefined, undefined, () => latest);
    render(<SpecialistActivity caseId={caseId} session={session} />);
    const button = await screen.findByRole('button', { name: 'Run selected specialists' });
    latest = json(fleetRun());
    fireEvent.click(button);

    expect(await screen.findByText('Human decision: Records notice approved by legal-reviewer')).toBeTruthy();
    expect(screen.queryByText('Human decision: none is recorded by this specialist run.')).toBeNull();
  });

  it('links to the Agents screen with the keyboard', async () => {
    installFetch();
    const onOpenAgents = vi.fn();
    const user = userEvent.setup();
    render(<SpecialistActivity caseId={caseId} session={session} onOpenAgents={onOpenAgents} />);

    const link = await screen.findByRole('link', { name: 'Open the Agents screen to run the fleet and decide drafts' });
    expect(link.getAttribute('href')).toBe(`/agents/${caseId}`);
    link.focus();
    await user.keyboard('{Enter}');
    expect(onOpenAgents).toHaveBeenCalledTimes(1);
  });
});
