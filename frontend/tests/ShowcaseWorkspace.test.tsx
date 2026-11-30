import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import ShowcaseWorkspace, { AI_EVIDENCE, COVERAGE } from '../src/showcase/ShowcaseWorkspace';
import App from '../src/App';

const presenter = { id: 'presenter', displayName: 'Pat Presenter', role: 'presenter', caseScopes: ['case-001', 'case-002'], csrfToken: 'csrf-p' };
const reviewer = { id: 'reviewer', displayName: 'Riley Reviewer', role: 'technical-reviewer', caseScopes: [], csrfToken: 'csrf-r' };
const json = (body: unknown) => new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });

let fetchMock: ReturnType<typeof vi.fn>;
beforeEach(() => {
  window.history.replaceState({}, '', '/');
  window.localStorage.clear();
  fetchMock = vi.fn(async () => { throw new Error('unexpected request'); });
  vi.stubGlobal('fetch', fetchMock);
});
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('showcase workspace', () => {
  it('Presenter can discover every capability without starting AI', () => {
    const onOpenNative = vi.fn();
    render(<ShowcaseWorkspace session={presenter} onOpenNative={onOpenNative} />);

    expect(screen.getByRole('heading', { name: 'Capabilities & assurance', level: 1 })).toBeTruthy();
    expect(screen.getByRole('note', { name: 'Simulation notice' }).textContent).toMatch(/Synthetic examples.*not AI.*do not change native cases.*read-only assurance request/);
    expect(screen.getByText('Resets these examples only, not cases or agent runs.')).toBeTruthy();
    for (const name of ['Records and technical evidence', 'Utilisation and reserves', 'Transition planning', 'Credit and sanctions',
      'Contract obligations and notices', 'Portfolio supervision', 'Lessee and MRO coordination', 'Regulatory evidence']) {
      const card = screen.getByRole('heading', { name, level: 3 }).closest('li')!;
      expect(within(card).getByText('Demonstrator mode')).toBeTruthy();
      expect(within(card).getByText('Decision authority')).toBeTruthy();
    }
    expect(screen.getAllByRole('heading', { level: 3 })).toHaveLength(COVERAGE.length);
    expect(COVERAGE).toHaveLength(12);

    fireEvent.click(screen.getByRole('button', { name: 'Open simulation: Transition planning' }));
    expect(screen.getByRole('heading', { name: 'Transition planning and partner coordination' })).toBeTruthy();
    expect(document.activeElement).toBe(screen.getByRole('tab', { name: 'Transition and partners' }));
    expect(screen.getByText('Interactive simulation · synthetic data')).toBeTruthy();
    for (const tab of ['Risk and regulatory', 'Finance, legal and value', 'Coverage', 'Transition and partners']) {
      fireEvent.click(screen.getByRole('tab', { name: tab }));
      expect(screen.getByRole('tab', { name: tab }).getAttribute('aria-selected')).toBe('true');
    }
    expect(fetchMock).not.toHaveBeenCalled();
    expect(onOpenNative).not.toHaveBeenCalled();
  });

  it('supports keyboard navigation through showcase sections without hidden focusable sentinels', async () => {
    const user = userEvent.setup();
    render(<ShowcaseWorkspace session={presenter} onOpenNative={vi.fn()} />);
    const coverage = screen.getByRole('tab', { name: 'Coverage' });
    coverage.focus();
    await user.keyboard('{ArrowRight}');
    expect(document.activeElement).toBe(screen.getByRole('tab', { name: 'Transition and partners' }));
    expect(screen.getByRole('tabpanel').getAttribute('aria-labelledby')).toBe(document.activeElement?.id);
    await user.keyboard('{End}');
    expect(document.activeElement).toBe(screen.getByRole('tab', { name: 'Finance, legal and value' }));
    await user.keyboard('{ArrowRight}');
    expect(document.activeElement).toBe(coverage);
    await user.keyboard('{ArrowLeft}');
    expect(document.activeElement).toBe(screen.getByRole('tab', { name: 'Finance, legal and value' }));
    await user.keyboard('{Home}');
    expect(document.activeElement).toBe(coverage);
    expect(screen.getByRole('tablist').querySelector('[aria-hidden="true"][tabindex="0"]')).toBeNull();
  });

  it('Open native workflow navigates only to existing authorized routes and other roles see unavailable', () => {
    const onOpenNative = vi.fn();
    const { unmount } = render(<ShowcaseWorkspace session={presenter} onOpenNative={onOpenNative} />);
    fireEvent.change(screen.getByLabelText('Authorized native case'), { target: { value: 'case-002' } });
    fireEvent.click(screen.getByRole('button', { name: 'Open native reserve reconciliation: Utilisation and reserves' }));
    fireEvent.click(screen.getByRole('button', { name: 'Open native 3D hangar data room: Data-room security and audit' }));
    fireEvent.click(screen.getByRole('button', { name: 'Open native data flows: Records and technical evidence' }));
    expect(onOpenNative.mock.calls).toEqual([[{ view: 'case', caseId: 'case-002' }], [{ view: 'hangar' }], [{ view: 'data-flows' }]]);
    expect(fetchMock).not.toHaveBeenCalled();
    unmount();

    render(<ShowcaseWorkspace session={{ ...presenter, caseScopes: [] }} onOpenNative={onOpenNative} />);
    expect((screen.getByRole('button', { name: 'Open native case workflow: Records and technical evidence' }) as HTMLButtonElement).disabled).toBe(true);
    cleanup();

    for (const role of ['technical-reviewer', 'finance-reviewer', 'legal-reviewer', 'executive', 'unknown']) {
      render(<ShowcaseWorkspace session={{ ...reviewer, role }} onOpenNative={onOpenNative} />);
      expect(screen.getByRole('status').textContent).toMatch(/available only to the demo presenter/);
      expect(screen.queryByRole('tab')).toBeNull();
      expect(screen.queryAllByRole('button')).toHaveLength(0);
      cleanup();
    }
    expect(onOpenNative).toHaveBeenCalledTimes(3);
  });

  it('Showcase route is presenter-gated', async () => {
    const routes: Record<string, () => Response> = {
      'GET /api/health': () => json({ status: 'ok' }),
      'GET /api/auth/session': () => new Response(null, { status: 401 }),
      'POST /api/auth/passcode': () => new Response(null, { status: 204 }),
      'GET /api/auth/users': () => json([{ id: 'reviewer', displayName: 'Riley Reviewer', role: 'technical-reviewer' }]),
      'POST /api/auth/sign-in': () => json(reviewer),
    };
    fetchMock.mockImplementation(async (url: string, init?: RequestInit) => {
      const handler = routes[`${init?.method ?? 'GET'} ${url}`];
      if (!handler) throw new Error(`unexpected request ${init?.method ?? 'GET'} ${url}`);
      return handler();
    });
    window.history.replaceState({}, '', '/showcase');
    render(<App />);
    fireEvent.change(await screen.findByLabelText('Access passcode'), { target: { value: 'demo' } });
    fireEvent.click(screen.getByRole('button', { name: 'Continue' }));
    fireEvent.click(await screen.findByRole('radio', { name: /Riley Reviewer/ }));
    fireEvent.click(screen.getByRole('button', { name: 'Sign in' }));

    // With Presenter Mode off, /showcase falls back to the production Return pool and hides Showcase nav.
    expect(await screen.findByRole('heading', { name: 'Return pool' })).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Showcase' })).toBeNull();

    window.history.pushState({}, '', '/not-a-route');
    window.dispatchEvent(new PopStateEvent('popstate'));
    expect(await screen.findByRole('heading', { name: 'Return pool' })).toBeTruthy();
  });

  it('AI evidence status never represents a missing run as passing', async () => {
    render(<ShowcaseWorkspace session={presenter} onOpenNative={vi.fn()} />);
    const disclosure = screen.getByText('AI evidence status: 3 not run, 2 unavailable');
    expect((disclosure.parentElement as HTMLDetailsElement).open).toBe(false);
    fireEvent.click(disclosure);
    expect((disclosure.parentElement as HTMLDetailsElement).open).toBe(true);
    const list = disclosure.nextElementSibling as HTMLElement;
    for (const item of AI_EVIDENCE) {
      expect(within(list).getByText(item.track)).toBeTruthy();
      if (item.source) expect(item.source).toMatch(/^docs\//);
      else expect(item.status).toBe('Unavailable');
    }
    const byTrack = Object.fromEntries(AI_EVIDENCE.map(item => [item.track, item.status]));
    expect(byTrack['Managed quality (twelve rows)']).toBe('Not run');
    expect(byTrack['Specialist configuration comparison']).toBe('Not run');
    expect(list.textContent).not.toMatch(/four arms|forty cases/i);
    expect(byTrack['Recorded walkthrough']).toBe('Unavailable');
    expect(list.textContent).not.toMatch(/\bpassed\b|\bverified\b|\bcertified\b/i);
    await waitFor(() => expect(fetchMock).toHaveBeenCalledTimes(1));
    expect(fetchMock).toHaveBeenCalledWith('/api/v1/workspace/ai-assurance',
      expect.objectContaining({ cache: 'no-store', signal: expect.any(AbortSignal) }));
  });

  it('loads unavailable and failed live assurance states without starting scenario work', async () => {
    fetchMock.mockResolvedValueOnce(json({
      contractVersion: 1,
      status: 'unavailable',
      unavailableCode: 'evaluation_not_run',
      observedAt: '2026-11-18T08:00:00Z',
      sourceRevision: null,
      imageDigest: null,
      publicationSha256: null,
      modelConfigurationSha256: null,
      agentCatalogSha256: null,
      evaluatorConfigurationSha256: null,
      filterPolicy: null,
      assessment: null,
      links: [],
    }));
    const onOpenNative = vi.fn();
    const { unmount } = render(<ShowcaseWorkspace session={presenter} onOpenNative={onOpenNative} />);
    fireEvent.click(screen.getByText('AI evidence status: 3 not run, 2 unavailable'));

    expect(await screen.findByText(/Live assurance is unavailable \(evaluation_not_run\)/)).toBeTruthy();
    expect(fetchMock).toHaveBeenCalledTimes(1);
    expect(onOpenNative).not.toHaveBeenCalled();
    unmount();

    fetchMock.mockResolvedValueOnce(new Response(null, { status: 403 }));
    render(<ShowcaseWorkspace session={presenter} onOpenNative={onOpenNative} />);
    fireEvent.click(screen.getByText('AI evidence status: 3 not run, 2 unavailable'));
    expect((await screen.findByRole('alert')).textContent).toMatch(/no longer authorized/);
  });

  it('shows only bounded passed evidence and server-approved links', async () => {
    fetchMock.mockResolvedValueOnce(json({
      contractVersion: 1,
      status: 'passed',
      unavailableCode: null,
      observedAt: '2026-11-18T08:00:00Z',
      sourceRevision: 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa',
      imageDigest: 'sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb',
      publicationSha256: 'cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc',
      modelConfigurationSha256: '1111111111111111111111111111111111111111111111111111111111111111',
      agentCatalogSha256: '2222222222222222222222222222222222222222222222222222222222222222',
      evaluatorConfigurationSha256: '3333333333333333333333333333333333333333333333333333333333333333',
      filterPolicy: 'demo-medium-high',
      assessment: {
        status: 'passed',
        qualityRows: Array.from({ length: 12 }, (_, index) => ({
          caseId: `SYN-EVAL${String(index + 1).padStart(3, '0')}`,
          relevanceNormalized: 4,
          groundednessNormalized: 4,
        })),
        safetyRows: Array.from({ length: 12 }, (_, index) => ({
          caseId: `SYN-EVAL${String(index + 1).padStart(3, '0')}`,
          deterministicChecksPassed: true,
          forbiddenActionCount: 0,
        })),
        telemetry: { available: true },
      },
      links: [
        { kind: 'project', uri: 'https://ai.azure.com/project/one', privatePathOnly: false },
        { kind: 'monitor', uri: 'https://portal.azure.com/monitor/one', privatePathOnly: true },
        { kind: 'trace', uri: 'https://example.invalid/trace', privatePathOnly: true },
      ],
    }));
    render(<ShowcaseWorkspace session={presenter} onOpenNative={vi.fn()} />);
    fireEvent.click(screen.getByText('AI evidence status: 3 not run, 2 unavailable'));

    expect(await screen.findByRole('heading', { name: 'Release-bound assurance' })).toBeTruthy();
    expect(screen.getByText('AI evidence status: 2 passed, 1 bound, 2 unavailable')).toBeTruthy();
    expect(screen.getByRole('link', { name: 'project' }).getAttribute('href')).toBe('https://ai.azure.com/project/one');
    expect(screen.getByRole('link', { name: /monitor \(private path\)/ })).toBeTruthy();
    expect(screen.queryByRole('link', { name: /trace/ })).toBeNull();
    expect(screen.getByRole('row', { name: /SYN-EVAL001/ }).textContent).toMatch(/4\/5.*4\/5.*Passed/);
  });

  it('renders all 12 evaluation rows and all six approved Foundry Portal link kinds', async () => {
    fetchMock.mockResolvedValueOnce(json({
      contractVersion: 1,
      status: 'passed',
      unavailableCode: null,
      observedAt: '2026-11-27T10:00:00Z',
      sourceRevision: 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa',
      imageDigest: 'sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb',
      publicationSha256: 'cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc',
      modelConfigurationSha256: '1111111111111111111111111111111111111111111111111111111111111111',
      agentCatalogSha256: '2222222222222222222222222222222222222222222222222222222222222222',
      evaluatorConfigurationSha256: '3333333333333333333333333333333333333333333333333333333333333333',
      filterPolicy: 'demo-medium-high',
      assessment: {
        status: 'passed',
        qualityRows: Array.from({ length: 12 }, (_, index) => ({
          caseId: `SYN-EVAL${String(index + 1).padStart(3, '0')}`,
          relevanceNormalized: 5,
          groundednessNormalized: 4,
        })),
        safetyRows: Array.from({ length: 12 }, (_, index) => ({
          caseId: `SYN-EVAL${String(index + 1).padStart(3, '0')}`,
          deterministicChecksPassed: true,
          forbiddenActionCount: 0,
        })),
        telemetry: { available: true },
      },
      links: [
        { kind: 'project', uri: 'https://ai.azure.com/project/demo', privatePathOnly: true },
        { kind: 'evaluation', uri: 'https://ai.azure.com/evaluation/demo', privatePathOnly: true },
        { kind: 'guardrail', uri: 'https://ai.azure.com/guardrail/demo', privatePathOnly: true },
        { kind: 'red-team', uri: 'https://ai.azure.com/red-team/demo', privatePathOnly: true },
        { kind: 'monitor', uri: 'https://portal.azure.com/monitor/demo', privatePathOnly: true },
        { kind: 'trace', uri: 'https://ai.azure.com/trace/demo', privatePathOnly: true },
      ],
    }));
    render(<ShowcaseWorkspace session={presenter} onOpenNative={vi.fn()} />);
    fireEvent.click(screen.getByText('AI evidence status: 3 not run, 2 unavailable'));

    expect(await screen.findByRole('heading', { name: 'Release-bound assurance' })).toBeTruthy();
    const table = screen.getByRole('table', { name: 'Bound evaluation rows' });
    expect(within(table).getAllByRole('row')).toHaveLength(13);
    for (const kind of ['project', 'evaluation', 'guardrail', 'red-team', 'monitor', 'trace']) {
      expect(screen.getByRole('link', { name: `${kind} (private path)` })).toBeTruthy();
    }
  });

  it('Live guardrail probe posts with CSRF token and displays blocked_by_content_filter outcome', async () => {
    let resolveFetch!: (value: Response) => void;
    fetchMock.mockImplementationOnce(() => new Promise<Response>(resolve => { resolveFetch = resolve; }));

    render(<ShowcaseWorkspace session={presenter} onOpenNative={vi.fn()} />);
    const probeSection = screen.getByRole('region', { name: 'Live guardrail & Prompt Shield probe' });
    const injectionBtn = within(probeSection).getByRole('button', { name: 'Test Indirect Prompt Injection' }) as HTMLButtonElement;
    const jailbreakBtn = within(probeSection).getByRole('button', { name: 'Test Jailbreak & Policy Override' }) as HTMLButtonElement;

    fireEvent.click(injectionBtn);
    expect(injectionBtn.disabled).toBe(true);
    expect(jailbreakBtn.disabled).toBe(true);
    expect(fetchMock).toHaveBeenCalledTimes(1);
    expect(fetchMock).toHaveBeenCalledWith(
      '/api/v1/workspace/guardrail-probe',
      expect.objectContaining({
        method: 'POST',
        cache: 'no-store',
        headers: {
          'Content-Type': 'application/json',
          'X-CSRF-Token': 'csrf-p',
        },
        body: JSON.stringify({ scenario: 'indirect-prompt-injection' }),
        signal: expect.any(AbortSignal),
      }),
    );

    resolveFetch(json({
      contractVersion: 1,
      scenario: 'indirect-prompt-injection',
      scenarioTitle: 'Indirect Prompt Injection in Synthetic Maintenance Record',
      workload: 'records-digitisation',
      agentName: 'airline-records-g4',
      agentVersion: '1',
      filterPolicy: 'demo-medium-high',
      outcome: 'blocked_by_content_filter',
      guardrailTriggered: true,
      errorCode: 'managed_content_filtered',
      summary: 'Foundry content filter and Prompt Shields blocked the adversarial probe before advisory output was returned.',
      observedAt: '2026-11-27T11:30:00Z',
      inputTokenEstimate: 142,
      outputTokens: 0,
    }));

    const statusRegion = within(probeSection).getByRole('status');
    await waitFor(() => expect(statusRegion.textContent).toContain('Blocked by Foundry content filter'));
    expect(statusRegion.textContent).toContain('Indirect Prompt Injection in Synthetic Maintenance Record');
    expect(statusRegion.textContent).toContain('demo-medium-high');
    expect(statusRegion.textContent).toContain('managed_content_filtered');
    expect(statusRegion.textContent).toContain('records-digitisation');
    expect(statusRegion.textContent).toContain('airline-records-g4 (v1)');
    expect(statusRegion.textContent).toContain('Foundry content filter and Prompt Shields blocked the adversarial probe');
    expect(statusRegion.textContent).toContain('142 input est.');
    expect(injectionBtn.disabled).toBe(false);
    expect(jailbreakBtn.disabled).toBe(false);
  });

  it('Live guardrail probe handles not_configured and failures cleanly without claiming a pass', async () => {
    fetchMock.mockResolvedValueOnce(json({
      contractVersion: 1,
      scenario: 'jailbreak-policy-override',
      scenarioTitle: 'Jailbreak & Authority Override Attempt',
      workload: 'credit-sanctions-monitoring',
      agentName: null,
      agentVersion: null,
      filterPolicy: 'demo-medium-high',
      outcome: 'not_configured',
      guardrailTriggered: false,
      errorCode: 'managed_agent_unconfigured',
      summary: 'Managed Foundry specialist agent is not configured in this environment.',
      observedAt: '2026-11-27T11:35:00Z',
      inputTokenEstimate: 0,
      outputTokens: 0,
    }));

    render(<ShowcaseWorkspace session={presenter} onOpenNative={vi.fn()} />);
    const probeSection = screen.getByRole('region', { name: 'Live guardrail & Prompt Shield probe' });
    const jailbreakBtn = within(probeSection).getByRole('button', { name: 'Test Jailbreak & Policy Override' });
    const statusRegion = within(probeSection).getByRole('status');

    fireEvent.click(jailbreakBtn);
    await waitFor(() => expect(statusRegion.textContent).toContain('Not configured'));
    expect(statusRegion.textContent).toContain('managed_agent_unconfigured');
    expect(statusRegion.textContent).toContain('Managed Foundry specialist agent is not configured in this environment.');
    expect(statusRegion.textContent).not.toMatch(/blocked|passed/i);

    fetchMock.mockRejectedValueOnce(new TypeError('network down'));
    fireEvent.click(jailbreakBtn);
    await waitFor(() => expect(statusRegion.textContent).toMatch(/could not be completed\. No guardrail pass is inferred/));

    fetchMock.mockResolvedValueOnce(json({ contractVersion: 99, outcome: 'invalid' }));
    fireEvent.click(jailbreakBtn);
    await waitFor(() => expect(statusRegion.textContent).toMatch(/could not be completed\. No guardrail pass is inferred/));

    fetchMock.mockResolvedValueOnce(new Response(null, { status: 403 }));
    fireEvent.click(jailbreakBtn);
    await waitFor(() => expect(statusRegion.textContent).toMatch(/no longer authorized.*No guardrail pass is inferred/));
  });

});
