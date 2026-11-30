import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import App, { parseRoute } from '../src/App';
import type { ReleaseReadiness } from '../src/journey/api';
import { deriveProgress, STEPS } from '../src/journey/model';
import { StepPanel, type JourneyData } from '../src/journey/StepPanels';

const reviewer = { id: 'reviewer', displayName: 'Riley Reviewer', role: 'technical-reviewer', caseScopes: ['cp-case-c'], csrfToken: 'csrf-1' };
const finance = { id: 'fin-1', displayName: 'Fin Analyst', role: 'finance-reviewer', caseScopes: ['cp-case-c'], csrfToken: 'csrf-2' };
const at = '2026-10-30T10:00:00Z';
const audit = [
  { sequence: 1, revision: 1, actor: 'presenter', action: 'journey', detail: 'Package received.', at },
  { sequence: 2, revision: 2, actor: 'records-agent', action: 'journey', detail: 'AI agent raised findings.', at },
  { sequence: 3, revision: 3, actor: 'assessment-service', action: 'create-work-item', detail: 'review-cp-case-c', at },
];
const caseRecord = { caseId: 'cp-case-c', revision: 3, basis: [{ version: 1 }], audit };
const history = { events: [{ eventId: 'e2', sequence: 2, eventType: 'findings-raised', actorRole: 'records-agent', summary: 'AI agent raised findings.', capabilityLabel: 'AI agent',
  witnesses: [{ witnessId: 'w1', documentId: 'case-c/engine-serial-record.txt', documentVersion: 1, page: 1 }] }] };

it('malformed route encodings fall back to the board', () => {
  expect(parseRoute('/cases/%E0%A4%A')).toEqual({ view: 'board' });
  expect(parseRoute('/agents/%E0%A4%A')).toEqual({ view: 'board' });
  expect(parseRoute('/cases/cp-case-c')).toEqual({ view: 'case', caseId: 'cp-case-c' });
});

function json(body: unknown, status = 200) {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
}

function readiness(caseId: string, caseRevision: number,
  decisions: ReleaseReadiness['decisions'] = { technical: null, finance: null, legal: null }, released = false): ReleaseReadiness {
  return { caseId, caseRevision, decisions, released, blockers: [
    ...(decisions.technical === 'accept' ? [] : ['technical_review_not_accepted']),
    ...(decisions.finance === 'approve' ? [] : ['reserve_not_approved']),
    ...(decisions.legal === 'signed-off' ? [] : ['obligations_not_signed_off']),
  ] };
}

let fetchMock: ReturnType<typeof vi.fn>;

function stubApi(overrides: Record<string, (init?: RequestInit) => Response> = {}) {
  const routes: Record<string, (init?: RequestInit) => Response> = {
    'GET /api/health': () => json({ status: 'ok' }),
    'GET /api/auth/session': () => new Response(null, { status: 401 }),
    'POST /api/auth/passcode': () => new Response(null, { status: 204 }),
    'GET /api/auth/users': () => json([{ id: 'reviewer', displayName: 'Riley Reviewer', role: 'technical-reviewer' }, { id: 'fin-1', displayName: 'Fin Analyst', role: 'finance-reviewer' }]),
    'POST /api/auth/sign-in': () => json(reviewer),
    'GET /api/cases/cp-case-c': () => json(caseRecord),
    'GET /api/cases/cp-case-c/release-readiness': () => json(readiness('cp-case-c', 3)),
    'GET /api/cases/case-001/release-readiness': () => json(readiness('case-001', 1)),
    'GET /api/cases/cp-case-c/history': () => json(history),
    'GET /api/cases/cp-case-c/technical-reviews': () => json({ basisVersion: 1, decisions: [] }),
    'GET /api/cases/cp-case-c/reserve': () => new Response(null, { status: 403 }),
    'GET /api/cases/cp-case-c/obligations': () => new Response(null, { status: 403 }),
    'GET /api/cases/cp-case-c/readiness': () => json({ sentence: 'Return in 9 months.' }),
    'GET /api/v1/cases/cp-case-c/specialists/roles': () => json({
      contractVersion: 1, caseId: 'cp-case-c', roles: specialistRolesFor('technical-reviewer'),
    }),
    ...overrides,
  };
  fetchMock = vi.fn(async (url: string, init?: RequestInit) => {
    const handler = routes[`${init?.method ?? 'GET'} ${url}`];
    if (!handler) throw new Error(`unexpected request ${init?.method ?? 'GET'} ${url}`);
    return handler(init);
  });
  vi.stubGlobal('fetch', fetchMock);
}

const arrivalSources = ['technical', 'maintenance', 'finance', 'records', 'contracts'] as const;
const arrivalPermissions: Record<string, readonly string[]> = {
  presenter: [],
  'technical-reviewer': ['technical', 'maintenance', 'records'],
  'finance-reviewer': ['technical', 'finance'],
  'legal-reviewer': ['records', 'contracts'],
};
const specialistSources = {
  'records-digitisation': ['records'],
  'utilisation-reserves': ['technical', 'finance'],
  'transition-planning': ['maintenance', 'records'],
  'credit-sanctions-monitoring': ['contracts'],
  'contract-compliance': ['contracts'],
} as const;

function specialistRolesFor(role: string) {
  const allowedSources = arrivalPermissions[role] ?? [];
  return Object.entries(specialistSources).map(([workload, sources]) => ({
    workload,
    status: sources.every((source) => allowedSources.includes(source)) ? 'available' : 'unauthorized',
  }));
}

function stubArrivalScenario(initialState: 'not_started' | 'collecting' = 'not_started') {
  const sessions: Record<string, { id: string; displayName: string; role: string; caseScopes: string[]; csrfToken: string }> = {
    presenter: { id: 'presenter', displayName: 'Pat Presenter', role: 'presenter', caseScopes: ['case-001'], csrfToken: 'csrf-presenter' },
    reviewer: { id: 'reviewer', displayName: 'Riley Reviewer', role: 'technical-reviewer', caseScopes: ['case-001'], csrfToken: 'csrf-reviewer' },
    'fin-1': { id: 'fin-1', displayName: 'Fin Analyst', role: 'finance-reviewer', caseScopes: ['case-001'], csrfToken: 'csrf-finance' },
    'legal-1': { id: 'legal-1', displayName: 'Lee Legal', role: 'legal-reviewer', caseScopes: ['case-001'], csrfToken: 'csrf-legal' },
  };
  let activeSession = sessions.presenter;
  let revision = 1;
  let arrivalState: 'not_started' | 'collecting' | 'ready' = initialState;
  const pinned = new Set<string>();
  const audit: { sequence: number; revision: number; actor: string; action: string; detail: string; at: string }[] = [];
  const projectedAudit = () => audit.map((event) => {
    if (event.action !== 'arrival.source_read') return event;
    const detail = JSON.parse(event.detail) as { sourceId: string; recordRefs?: unknown[]; [key: string]: unknown };
    if (arrivalPermissions[activeSession.role].includes(detail.sourceId)) return event;
    const { recordRefs: _recordRefs, ...safeDetail } = detail;
    return { ...event, detail: JSON.stringify(safeDetail) };
  });
  const appendAudit = (actor: string, action: string, detail = '') => {
    revision += 1;
    audit.push({ sequence: audit.length + 1, revision, actor, action, detail, at });
  };
  const status = () => {
    const missingSources = arrivalState === 'ready' ? [] : arrivalSources.filter((sourceId) => !pinned.has(sourceId));
    return { contractVersion: 1, caseId: 'case-001', caseRevision: revision, state: arrivalState, missingSources,
      canComplete: arrivalState === 'collecting' && missingSources.length === 0 };
  };
  const routes: Record<string, (init?: RequestInit) => Response> = {
    'GET /api/auth/users': () => json([
      { id: 'presenter', displayName: 'Pat Presenter', role: 'presenter' },
      { id: 'reviewer', displayName: 'Riley Reviewer', role: 'technical-reviewer' },
      { id: 'fin-1', displayName: 'Fin Analyst', role: 'finance-reviewer' },
      { id: 'legal-1', displayName: 'Lee Legal', role: 'legal-reviewer' },
    ]),
    'POST /api/auth/sign-in': () => json(sessions.presenter),
    'POST /api/auth/switch-user': (init) => {
      const { userId } = JSON.parse(String(init?.body)) as { userId: string };
      activeSession = sessions[userId];
      return json(activeSession);
    },
    'GET /api/cases/case-001': () => json({
      caseId: 'case-001', revision, basis: pinned.size > 0 ? [{ version: pinned.size }] : [], audit: projectedAudit(),
      arrival: status(),
    }),
    'GET /api/cases/case-001/release-readiness': () => json(readiness('case-001', revision)),
    'GET /api/cases/case-001/history': () => json({ events: [] }),
    'GET /api/cases/case-001/technical-reviews': () => json({ basisVersion: pinned.size, decisions: [] }),
    'GET /api/cases/case-001/reserve': () => new Response(null, { status: 403 }),
    'GET /api/cases/case-001/obligations': () => new Response(null, { status: 403 }),
    'GET /api/cases/case-001/readiness': () => json({ sentence: 'Return in 9 months.' }),
    'GET /api/v1/cases/case-001/specialists/roles': () => json({
      contractVersion: 1, caseId: 'case-001', roles: specialistRolesFor(activeSession.role),
    }),
    'GET /api/v1/cases/case-001/arrival': () => json(status()),
    'GET /api/v1/cases/case-001/sources': () => json({
      contractVersion: 1, caseId: 'case-001', caseRevision: revision,
      sources: arrivalSources.map((sourceId) => ({
        sourceId, mode: 'available', capabilityLabel: 'Simulated', coverage: true,
        ...(arrivalPermissions[activeSession.role].includes(sourceId) ? { recordCount: 2 } : {}),
      })),
    }),
    'POST /api/v1/cases/case-001/arrival/start': (init) => {
      const command = JSON.parse(String(init?.body)) as { expectedRevision: number };
      if (command.expectedRevision !== revision) return json({ error: { code: 'stale_revision' } }, 409);
      arrivalState = 'collecting';
      appendAudit(activeSession.id, 'arrival.started');
      return json({ contractVersion: 1 });
    },
    'POST /api/v1/cases/case-001/arrival/complete': (init) => {
      const command = JSON.parse(String(init?.body)) as { expectedRevision: number };
      if (command.expectedRevision !== revision || pinned.size !== arrivalSources.length)
        return json({ error: { code: 'stale_revision' } }, 409);
      arrivalState = 'ready';
      appendAudit(activeSession.id, 'arrival.completed');
      return json({ contractVersion: 1 });
    },
  };
  for (const sourceId of arrivalSources) {
    routes[`POST /api/v1/cases/case-001/arrival/sources/${sourceId}/retrieve`] = (init) => {
      const command = JSON.parse(String(init?.body)) as { expectedRevision: number };
      if (command.expectedRevision !== revision) return json({ error: { code: 'stale_revision' } }, 409);
      if (!arrivalPermissions[activeSession.role].includes(sourceId))
        return json({ error: { code: 'forbidden' } }, 403);
      const priorRevision = revision;
      pinned.add(sourceId);
      const recordRefs = [{ sourceId, recordId: `${sourceId}-record-1`, recordVersion: 1 }];
      appendAudit(activeSession.id, 'arrival.source_read', JSON.stringify({
        contractVersion: 1, sourceId, role: activeSession.role, outcome: 'pinned', recordRefs,
      }));
      return json({ contractVersion: 1, commandId: 'ui-test', caseId: 'case-001', sourceId, outcome: 'pinned',
        priorRevision, newRevision: revision, auditEventId: `audit-${revision}`, recordRefs });
    };
  }
  stubApi(routes);
  return {
    fetchMock,
    isPinned(sourceId: string) { return pinned.has(sourceId); },
    getSession() { return activeSession; },
  };
}

async function signInAs(name: string) {
  fireEvent.change(await screen.findByLabelText('Access passcode'), { target: { value: 'demo' } });
  fireEvent.click(screen.getByRole('button', { name: 'Continue' }));
  fireEvent.click(await screen.findByRole('radio', { name: new RegExp(name) }));
  fireEvent.click(screen.getByRole('button', { name: 'Sign in' }));
}

beforeEach(() => { window.history.replaceState({}, '', '/'); window.localStorage.clear(); });
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

const trailTexts = (trail: HTMLElement) => within(trail).getAllByRole('listitem').map((item) => item.querySelector('p')?.textContent);

describe('activity trail', () => {
  it('shows application history without presenting seeded legacy agent entries as live activity', async () => {
    stubApi();
    window.history.replaceState({}, '', '/cases/cp-case-c');
    render(<App />);
    await signInAs('Riley Reviewer');
    const trail = await screen.findByRole('complementary', { name: 'Activity' });
    await waitFor(() => expect(within(trail).getAllByRole('listitem')).toHaveLength(2));
    expect(trailTexts(trail)).not.toContain('AI agent raised findings.');
  });
});

describe('journey app', () => {
  it('navigates between a case journey and that same case in agent operations', async () => {
    stubApi({
      'GET /api/auth/session': () => json(reviewer),
      'GET /api/agents': () => json({
        integrations: 'mock', scenarioDate: '2026-10-14',
        supervisor: { id: 'supervisor', name: 'Supervisor', role: 'Sequences agents.' },
        agents: [], watchlist: { provider: 'Synthetic', version: 1, publishedOn: '2026-10-01', hasNext: false },
        cases: [
          { caseId: 'cp-case-b', aircraft: 'SYN-B', lessee: 'Lessee B', returnDate: '2026-10-20' },
          { caseId: 'cp-case-c', aircraft: 'SYN-C', lessee: 'Lessee C', returnDate: '2026-10-21' },
        ],
      }),
      'GET /api/agents/outbox': () => json({ simulatedDelivery: true, items: [] }),
      'GET /api/cases/cp-case-c/agent-runs/latest': () => json({ error: 'No agent run for this case yet.' }, 404),
    });
    window.history.replaceState({}, '', '/cases/cp-case-c');
    render(<App />);

    const rail = await screen.findByRole('navigation', { name: 'Journey steps' });
    fireEvent.click(within(rail).getByRole('button', { name: /Technical review/ }));
    fireEvent.click(screen.getByRole('button', { name: 'Open agent drafts for this case' }));
    expect((await screen.findByRole('button', { name: 'SYN-C · Lessee C' })).getAttribute('aria-pressed')).toBe('true');
    expect(window.location.pathname).toBe('/agents/cp-case-c');
    expect(fetchMock).toHaveBeenCalledWith('/api/cases/cp-case-c/agent-runs/latest');
    fireEvent.click(screen.getByRole('button', { name: 'Open this case journey' }));
    expect(window.location.pathname).toBe('/cases/cp-case-c');
    expect(await screen.findByRole('navigation', { name: 'Journey steps' })).toBeTruthy();
  });

  it('restores a session on a deep link without storing its credentials', async () => {
    stubApi({ 'GET /api/auth/session': () => json(reviewer) });
    window.history.replaceState({}, '', '/data-flows');
    render(<App />);

    expect(await screen.findByRole('heading', { name: 'Connected systems', level: 1 })).toBeTruthy();
    expect(window.location.pathname).toBe('/data-flows');
    expect(screen.queryByLabelText('Access passcode')).toBeNull();
    expect(JSON.stringify(window.localStorage)).not.toContain(reviewer.csrfToken);
    expect(fetchMock).not.toHaveBeenCalledWith('/api/auth/sign-in', expect.anything());
  });

  it('waits for the session check and shows sign-in when the session is absent', async () => {
    stubApi();
    render(<App />);

    expect(screen.getByText('Checking your session…')).toBeTruthy();
    expect(screen.queryByLabelText('Access passcode')).toBeNull();
    expect(await screen.findByLabelText('Access passcode')).toBeTruthy();
  });

  it.each(['server error', 'network', 'malformed'])('offers a retry when startup session lookup fails: %s', async (failure) => {
    let attempts = 0;
    stubApi({ 'GET /api/auth/session': () => {
      if (++attempts > 1) return new Response(null, { status: 401 });
      if (failure === 'network') throw new Error('offline');
      return failure === 'malformed' ? json({ id: 'invalid' }) : new Response(null, { status: 503 });
    } });
    render(<App />);

    expect((await screen.findByRole('alert')).textContent).toContain('Your session could not be checked');
    expect(screen.getByText('Asset transitions')).toBeTruthy();
    expect(screen.queryByLabelText('Access passcode')).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: 'Retry session check' }));
    expect(await screen.findByLabelText('Access passcode')).toBeTruthy();
  });

  it.each(['valid', 'retry', 'expired'])('reconciles a sign-in conflict: %s', async (scenario) => {
    let attempts = 0;
    stubApi({
      'GET /api/auth/session': () => {
        attempts += 1;
        if (attempts === 1) return new Response(null, { status: 401 });
        if (attempts === 2 && scenario === 'retry') throw new Error('offline');
        if (attempts === 2 && scenario === 'expired') return new Response(null, { status: 401 });
        return json(finance);
      },
      'POST /api/auth/sign-in': () => new Response(null, { status: 409 }),
    });
    render(<App />);
    await signInAs('Riley Reviewer');

    if (scenario === 'expired') {
      expect((await screen.findByRole('alert')).textContent).toContain('session is no longer active');
      expect(screen.getByLabelText('Access passcode')).toBeTruthy();
      return;
    }
    if (scenario === 'retry') {
      expect((await screen.findByRole('alert')).textContent).toContain('existing session could not be checked');
      fireEvent.click(screen.getByRole('button', { name: 'Retry session check' }));
    }
    expect(await screen.findByRole('button', { name: /Fin Analyst/ })).toBeTruthy();
    expect(fetchMock.mock.calls.filter(([url]) => url === '/api/auth/sign-in')).toHaveLength(1);
    expect(JSON.stringify(window.localStorage)).not.toContain(finance.csrfToken);
  });

  it.each([403, 500, 'network'])('keeps the session visible when sign-out fails (%s)', async (failure) => {
    stubApi({
      'POST /api/auth/sign-out': () => {
        if (typeof failure !== 'number') throw new Error('offline');
        return new Response(null, { status: failure });
      },
    });
    render(<App />);
    await signInAs('Riley Reviewer');
    fireEvent.click(await screen.findByRole('button', { name: /Riley Reviewer/ }));
    fireEvent.click(screen.getByRole('menuitem', { name: 'Sign out' }));

    expect((await screen.findByRole('alert')).textContent).toContain('Refresh the page');
    expect(screen.getByRole('button', { name: /Riley Reviewer/ })).toBeTruthy();
    expect(screen.queryByLabelText('Access passcode')).toBeNull();
    expect(fetchMock.mock.calls.filter(([url]) => url === '/api/auth/sign-out')).toHaveLength(1);
  });

  it.each([204, 401])('returns to sign-in after confirmed sign-out or absent session (%i)', async (status) => {
    stubApi({ 'POST /api/auth/sign-out': () => new Response(null, { status }) });
    render(<App />);
    await signInAs('Riley Reviewer');
    fireEvent.click(await screen.findByRole('button', { name: /Riley Reviewer/ }));
    fireEvent.click(screen.getByRole('menuitem', { name: 'Sign out' }));

    expect(await screen.findByLabelText('Access passcode')).toBeTruthy();
  });

  it('shows Connected systems only after sign-in from its direct route', async () => {
    stubApi();
    window.history.replaceState({}, '', '/data-flows');
    render(<App />);

    expect(await screen.findByRole('heading', { name: 'Sign in to Altivane' })).toBeTruthy();
    expect(screen.getByText(/Specialists can provide advisory analysis; people make the calls/)).toBeTruthy();
    expect(screen.queryByRole('heading', { name: 'Connected systems' })).toBeNull();
    await signInAs('Riley Reviewer');

    expect(await screen.findByRole('heading', { name: 'Connected systems', level: 1 })).toBeTruthy();
    expect(window.location.pathname).toBe('/data-flows');
  });

  it('opens Connected systems from global navigation and preserves the unknown-route fallback', async () => {
    stubApi();
    render(<App />);
    await signInAs('Riley Reviewer');
    await screen.findByRole('heading', { name: 'Return pool' });

    fireEvent.click(screen.getByRole('button', { name: 'Connected systems' }));
    expect(await screen.findByRole('heading', { name: 'Connected systems', level: 1 })).toBeTruthy();
    expect(window.location.pathname).toBe('/data-flows');

    window.history.pushState({}, '', '/not-a-route');
    window.dispatchEvent(new PopStateEvent('popstate'));
    expect(await screen.findByRole('heading', { name: 'Return pool' })).toBeTruthy();
  });

  it('renders the Connected systems page without Hangar Data Room content', async () => {
    stubApi();
    window.history.replaceState({}, '', '/data-flows');
    render(<App />);
    await signInAs('Riley Reviewer');

    expect(await screen.findByRole('heading', { name: 'Connected systems', level: 1 })).toBeTruthy();
    expect(screen.queryByRole('region', { name: 'Data Room aircraft' })).toBeNull();
  });

  it('blocks the next gate with exact missing sources', async () => {
    stubArrivalScenario('collecting');
    window.history.replaceState({}, '', '/cases/case-001');
    render(<App />);
    await signInAs('Pat Presenter');

    fireEvent.click(await screen.findByRole('button', { name: /Records intake/ }));
    expect(await screen.findByText('Missing sources: technical, maintenance, finance, records, contracts')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Send demo records package' })).toBeNull();
    expect((screen.getByRole('button', { name: 'Next gate' }) as HTMLButtonElement).disabled).toBe(true);

    fireEvent.click(screen.getByRole('button', { name: /Technical review/ }));
    expect(await screen.findByRole('alert')).toBeTruthy();
    expect(screen.queryByRole('button', { name: /Record decision/ })).toBeNull();
  });

  it('preserves the open arrival case through authenticated reviewer handoffs', async () => {
    const scenario = stubArrivalScenario();
    window.history.replaceState({}, '', '/');
    render(<App />);
    await signInAs('Pat Presenter');

    fireEvent.click(await screen.findByRole('button', { name: 'Fictional Aero SYN-NB-100 SYN-FLEET-01: Arrived' }));
    expect(await screen.findByRole('heading', { name: 'SYN-FLEET-01', level: 1 })).toBeTruthy();
    expect(window.location.pathname).toBe('/cases/case-001');
    fireEvent.click(await screen.findByRole('button', { name: 'Start arrival' }));
    expect(await screen.findByText('Arrival started. Request records from each permitted source.')).toBeTruthy();

    const switchFromSource = async (sourceId: string, label: string, role: string) => {
      const panel = await screen.findByRole('article', { name: `${sourceId} source` });
      expect(within(panel).getByText(`Use the persona menu to switch to ${label} and request this source.`)).toBeTruthy();
      fireEvent.click(screen.getByRole('button', { name: /Switch role/ }));
      fireEvent.click(screen.getByRole('menuitemradio', { name: new RegExp(label) }));
      await waitFor(() => expect(scenario.getSession().role).toBe(role));
      expect(window.location.pathname).toBe('/cases/case-001');
    };
    const retrieve = async (sourceId: string) => {
      const panel = await screen.findByRole('article', { name: `${sourceId} source` });
      fireEvent.click(within(panel).getByRole('button', { name: 'Retrieve and pin records' }));
      expect(await within(panel).findByText('Records retrieved and pinned.')).toBeTruthy();
      await waitFor(() => expect(
        (within(panel).getByRole('button', { name: 'Retrieve and pin records' }) as HTMLButtonElement).disabled,
      ).toBe(false));
      expect(scenario.isPinned(sourceId)).toBe(true);
    };
    const switchFromMenu = async (userId: string, displayName: string) => {
      fireEvent.click(screen.getByRole('button', { name: new RegExp(displayName) }));
      fireEvent.click(screen.getByRole('menuitemradio', { name: /Transition lead/ }));
      await waitFor(() => expect(scenario.getSession().id).toBe(userId));
      expect(window.location.pathname).toBe('/cases/case-001');
    };

    await switchFromSource('technical', 'Technical reviewer', 'technical-reviewer');
    await retrieve('technical');
    await switchFromMenu('presenter', 'Riley Reviewer');
    const activity = await screen.findByRole('complementary', { name: 'Activity' });
    expect(within(activity).getByText('technical source read: pinned')).toBeTruthy();
    expect(within(activity).getByText('technical-reviewer')).toBeTruthy();
    expect(within(activity).queryByText('technical-record-1')).toBeNull();

    await switchFromSource('technical', 'Technical reviewer', 'technical-reviewer');
    await retrieve('maintenance');
    await retrieve('records');
    await switchFromSource('finance', 'Finance reviewer', 'finance-reviewer');
    await retrieve('finance');
    await switchFromSource('contracts', 'Legal reviewer', 'legal-reviewer');
    await retrieve('contracts');
    await switchFromMenu('presenter', 'Lee Legal');

    fireEvent.click(await screen.findByRole('button', { name: 'Complete arrival' }));
    expect(await screen.findByRole('heading', { name: 'Records package intake', level: 2 })).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Submit return records package' })).toBeTruthy();
    expect(window.location.pathname).toBe('/cases/case-001');
    expect(await screen.findByRole('heading', { name: 'Records package intake', level: 2 })).toBeTruthy();
    expect(screen.queryByRole('button', { name: /AI investigation/ })).toBeNull();
    expect(arrivalSources.every((sourceId) => scenario.isPinned(sourceId))).toBe(true);
  });

  it('opens the read-only compliance view from the case decision dossier', async () => {
    stubApi({
      'GET /api/v1/cases/cp-case-c/compliance-evidence': () => json({
        basisVersion: 1, currentBasis: true, applicabilityAccess: 'permitted', regimes: [], untagged: [],
        basisDecision: null, decisions: [],
        responsibilities: { platform: ['Access control', 'Audit trail', 'Pinned evidence'], customer: ['Review evidence and record decisions'], limitation: 'Evidence only.' },
      }),
    });
    window.history.replaceState({}, '', '/cases/cp-case-c');
    render(<App />);
    await signInAs('Riley Reviewer');
    fireEvent.click(within(await screen.findByRole('complementary', { name: 'Decision dossier' })).getByRole('button', { name: 'Compliance evidence' }));
    expect(await screen.findByRole('heading', { name: 'Compliance evidence', level: 2 })).toBeTruthy();
    expect(await screen.findByText('No permitted, tagged regimes are recorded on this basis. Needs review.')).toBeTruthy();
    expect(screen.queryByRole('link', { name: 'Open source-system case' })).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: 'Back to journey' }));
    expect(await screen.findByRole('heading', { name: 'Technical review', level: 2 })).toBeTruthy();
  });

  it('navigates an authorized presenter to a separate legacy source case without labelling it as a pool aircraft', async () => {
    const emptyEvidence = { basisVersion: 1, currentBasis: true, applicabilityAccess: 'permitted', regimes: [], untagged: [],
      basisDecision: null, decisions: [], responsibilities: { platform: [], customer: [], limitation: 'Evidence only.' } };
    stubApi({
      'GET /api/auth/users': () => json([{ id: 'presenter', displayName: 'Pat Presenter', role: 'presenter' }]),
      'POST /api/auth/sign-in': () => json({ ...reviewer, id: 'presenter', role: 'presenter', caseScopes: ['cp-case-c', 'case-001'] }),
      'GET /api/v1/cases/cp-case-c/compliance-evidence': () => json(emptyEvidence),
      'GET /api/cases/case-001': () => json({ caseId: 'case-001', revision: 1, basis: [{ version: 1 }], audit: [] }),
      'GET /api/v1/cases/case-001/compliance-evidence': () => json(emptyEvidence),
    });
    window.history.replaceState({}, '', '/cases/cp-case-c');
    render(<App />);
    await signInAs('Pat Presenter');
    fireEvent.click(within(await screen.findByRole('complementary', { name: 'Decision dossier' })).getByRole('button', { name: 'Compliance evidence' }));
    fireEvent.click(await screen.findByRole('link', { name: 'Open source-system case' }));
    expect(await screen.findByRole('heading', { name: 'SYN-FLEET-01', level: 1 })).toBeTruthy();
    expect(window.location.pathname).toBe('/cases/case-001');
    expect(screen.getByText('Fictional Aero SYN-NB-100')).toBeTruthy();
    fireEvent.click(within(await screen.findByRole('complementary', { name: 'Decision dossier' })).getByRole('button', { name: 'Compliance evidence' }));
    expect(await screen.findByText('No permitted, tagged regimes are recorded on this basis. Needs review.')).toBeTruthy();
    expect(screen.queryByRole('link', { name: 'Open source-system case' })).toBeNull();
    expect(fetchMock.mock.calls.some(([url]) => url === '/api/v1/cases/case-001/compliance-evidence')).toBe(true);
  });

  it('signs in and shows the aircraft at its gate with the human waiting state', async () => {
    stubApi();
    render(<App />);
    await signInAs('Riley Reviewer');

    expect(await screen.findByRole('heading', { name: 'Return pool' })).toBeTruthy();
    const card = await screen.findByRole('button', { name: 'Fictional Aero SYN-WB-300 SYN-CP-C-REG: Waiting for technical reviewer' });
    expect(card).toBeTruthy();
    expect(within(screen.getByRole('region', { name: 'Waiting on you' })).getByText('Technical review')).toBeTruthy();
  });

  it('records a technical decision with the expected revision and basis version', async () => {
    let decided = false;
    stubApi({
      'POST /api/cases/cp-case-c/technical-reviews': () => { decided = true; return json({ decision: 'accept' }); },
      'GET /api/cases/cp-case-c': () => json(decided
        ? { ...caseRecord, revision: 4, audit: [...audit, { sequence: 4, revision: 4, actor: 'reviewer', action: 'technical-review.decided', detail: '{"Decision":"accept","Reason":"Checked."}', at }] }
        : caseRecord),
      'GET /api/cases/cp-case-c/release-readiness': () => json(decided
        ? readiness('cp-case-c', 4, { technical: 'accept', finance: null, legal: null }) : readiness('cp-case-c', 3)),
    });
    window.history.replaceState({}, '', '/cases/cp-case-c');
    render(<App />);
    await signInAs('Riley Reviewer');

    expect(await screen.findByRole('heading', { name: 'Technical review', level: 2 })).toBeTruthy();
    expect(screen.getByRole('region', { name: 'Case status' })).toBeTruthy();
    expect((screen.getByRole('button', { name: 'Record decision' }) as HTMLButtonElement).disabled).toBe(true);
    expect(fetchMock.mock.calls.some(([url, init]) => url === '/api/cases/cp-case-c/technical-reviews' && init?.method === 'POST')).toBe(false);
    fireEvent.click(screen.getByRole('radio', { name: 'Accept technical review' }));
    expect((screen.getByRole('button', { name: 'Record decision' }) as HTMLButtonElement).disabled).toBe(true);

    fireEvent.change(screen.getByLabelText('Reason'), { target: { value: 'Checked.' } });
    fireEvent.click(screen.getByRole('button', { name: 'Record decision' }));

    await waitFor(() => expect(decided).toBe(true));
    const post = fetchMock.mock.calls.find(([url, init]) => url === '/api/cases/cp-case-c/technical-reviews' && init?.method === 'POST')!;
    expect((post[1] as RequestInit).headers).toEqual({ 'Content-Type': 'application/json', 'X-CSRF-Token': 'csrf-1' });
    expect(JSON.parse((post[1] as RequestInit).body as string)).toEqual({ expectedRevision: 3, expectedBasisVersion: 1, decision: 'accept', reason: 'Checked.' });
    expect(await screen.findByText('Accepted the technical review')).toBeTruthy();
    expect(await screen.findByText(/Next: Finance reserve, Finance reviewer/)).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: 'Go to Finance reserve' }));
    expect(screen.getByRole('heading', { name: 'Maintenance reserve', level: 2 })).toBeTruthy();
  });

  it('retains the case shell and retries a failed case load', async () => {
    let available = false;
    stubApi({
      'GET /api/auth/session': () => json(reviewer),
      'GET /api/cases/cp-case-c': () => available ? json(caseRecord) : new Response(null, { status: 503 }),
    });
    window.history.replaceState({}, '', '/cases/cp-case-c');
    render(<App />);

    expect(await screen.findByText(/This case could not be loaded or is outside your access/)).toBeTruthy();
    expect(screen.getByRole('heading', { name: 'SYN-CP-C-REG', level: 1 })).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Return pool' })).toBeTruthy();
    available = true;
    fireEvent.click(screen.getByRole('button', { name: 'Retry case' }));
    expect(await screen.findByRole('heading', { name: 'Technical review', level: 2 })).toBeTruthy();
  });

  it('does not announce a decision as recorded when submission fails', async () => {
    stubApi({ 'POST /api/cases/cp-case-c/technical-reviews': () => json({ error: 'Unavailable' }, 503) });
    window.history.replaceState({}, '', '/cases/cp-case-c');
    render(<App />);
    await signInAs('Riley Reviewer');
    fireEvent.click(await screen.findByRole('radio', { name: 'Accept technical review' }));
    fireEvent.change(screen.getByLabelText('Reason'), { target: { value: 'Checked.' } });
    fireEvent.click(screen.getByRole('button', { name: 'Record decision' }));
    expect((await screen.findByRole('alert')).textContent).toBe('Unavailable');
    expect(screen.queryByText(/Decision recorded\./)).toBeNull();
  });

  it('does not suggest a later gate after a rejected decision', async () => {
    let decided = false;
    stubApi({
      'GET /api/auth/session': () => json(reviewer),
      'POST /api/cases/cp-case-c/technical-reviews': () => { decided = true; return json({ decision: 'reject' }); },
      'GET /api/cases/cp-case-c': () => json(decided ? { ...caseRecord, revision: 4 } : caseRecord),
      'GET /api/cases/cp-case-c/release-readiness': () => json(decided
        ? readiness('cp-case-c', 4, { technical: 'reject', finance: null, legal: null }) : readiness('cp-case-c', 3)),
    });
    window.history.replaceState({}, '', '/cases/cp-case-c');
    render(<App />);
    fireEvent.click(await screen.findByRole('radio', { name: 'Reject technical review' }));
    fireEvent.change(screen.getByLabelText('Reason'), { target: { value: 'Needs correction.' } });
    fireEvent.click(screen.getByRole('button', { name: 'Record decision' }));
    expect(await screen.findByText(/Decision recorded\. Review the current case status/)).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Go to Finance reserve' })).toBeNull();
  });

  it('offers retry rather than stale next-step guidance when the post-decision refresh fails', async () => {
    let failRefresh = false;
    stubApi({
      'GET /api/auth/session': () => json(reviewer),
      'POST /api/cases/cp-case-c/technical-reviews': () => { failRefresh = true; return json({ decision: 'accept' }); },
      'GET /api/cases/cp-case-c': () => failRefresh ? new Response(null, { status: 503 }) : json(caseRecord),
    });
    window.history.replaceState({}, '', '/cases/cp-case-c');
    render(<App />);
    fireEvent.click(await screen.findByRole('radio', { name: 'Accept technical review' }));
    fireEvent.change(screen.getByLabelText('Reason'), { target: { value: 'Checked.' } });
    fireEvent.click(screen.getByRole('button', { name: 'Record decision' }));
    expect(await screen.findByText(/This case could not be loaded or is outside your access/)).toBeTruthy();
    expect(screen.queryByText(/Decision recorded\./)).toBeNull();
    expect(screen.queryByRole('button', { name: 'Go to Finance reserve' })).toBeNull();
    failRefresh = false;
    fireEvent.click(screen.getByRole('button', { name: 'Retry case' }));
    expect(await screen.findByRole('heading', { name: 'Technical review', level: 2 })).toBeTruthy();
  });

  it.each([
    ['technical', 'Accept technical review', 'accept'],
    ['technical', 'Reject technical review', 'reject'],
    ['finance', 'Approve reserve', 'approve'],
    ['finance', 'Return for correction', 'return'],
    ['legal', 'Sign off', 'signed-off'],
    ['legal', 'Reject', 'rejected'],
  ] as const)('requires an explicit %s selection before recording %s', async (stepId, label, value) => {
    const decisions: ReleaseReadiness['decisions'] = {
      technical: stepId === 'technical' ? null : 'accept',
      finance: stepId === 'legal' ? 'approve' : null,
      legal: null,
    };
    const record = { ...caseRecord, releaseReadiness: readiness('cp-case-c', 3, decisions) };
    const data: JourneyData = {
      record, progress: deriveProgress(record), history: null,
      reviews: { basisVersion: 1, decisions: [] },
      reserve: { draftId: 'RSV-1', period: '2026-09', status: 2, usageReportId: null, rateReportId: null,
        lines: [], payableTotal: null, blockers: [], discrepancies: [], calculationBasis: 'Synthetic.', reviewBasisFingerprint: 'finance-basis' },
      obligations: { state: 2, reasons: [], drafts: [{ id: 'NOTICE-1', obligationId: 'OBL-1', status: 0 }],
        newDraft: null, reviewBasisFingerprint: 'legal-basis' },
      readiness: null,
    };
    const role = stepId === 'technical' ? reviewer : stepId === 'finance' ? finance : { ...reviewer, role: 'legal-reviewer' };
    const fetcher = vi.fn(async (_url: string, _init?: RequestInit) => json({}));
    vi.stubGlobal('fetch', fetcher);
    render(<StepPanel step={STEPS.find((item) => item.id === stepId)!} data={data} session={role}
      onChanged={() => {}} />);

    expect(screen.getAllByRole('radio').every((radio) => !(radio as HTMLInputElement).checked)).toBe(true);
    expect((screen.getByRole('button', { name: 'Record decision' }) as HTMLButtonElement).disabled).toBe(true);
    fireEvent.change(screen.getByLabelText('Reason'), { target: { value: 'Reviewed.' } });
    expect((screen.getByRole('button', { name: 'Record decision' }) as HTMLButtonElement).disabled).toBe(true);
    expect(fetcher).not.toHaveBeenCalled();
    fireEvent.click(screen.getByRole('radio', { name: label }));
    expect((screen.getByRole('button', { name: 'Record decision' }) as HTMLButtonElement).disabled).toBe(false);
    fireEvent.click(screen.getByRole('button', { name: 'Record decision' }));
    await waitFor(() => expect(fetcher).toHaveBeenCalledTimes(1));
    const [, init] = fetcher.mock.calls[0];
    expect(JSON.parse(String(init?.body))).toMatchObject({ decision: value, reason: 'Reviewed.' });
  });

  it('submits the displayed reserve fingerprint with the finance decision', async () => {
    let submitted = false;
    const accepted = { sequence: 4, revision: 4, actor: 'reviewer', action: 'technical-review.decided',
      detail: '{"Decision":"accept","Reason":"Checked."}', at };
    stubApi({
      'POST /api/auth/sign-in': () => json(finance),
      'GET /api/cases/cp-case-c': () => json({ ...caseRecord, revision: 4, audit: [...audit, accepted] }),
      'GET /api/cases/cp-case-c/release-readiness': () => json(readiness('cp-case-c', 4, { technical: 'accept', finance: null, legal: null })),
      'GET /api/cases/cp-case-c/reserve': () => json({ draftId: 'RSV-1', period: '2026-09', status: 2,
        usageReportId: 'USE-1', rateReportId: 'RATE-1', lines: [], payableTotal: 49.38,
        blockers: [], discrepancies: [], calculationBasis: 'Synthetic calculation.', reviewBasisFingerprint: 'review-fingerprint' }),
      'POST /api/cases/cp-case-c/reserve/decisions': () => { submitted = true; return json({ decision: 'approve' }); },
    });
    window.history.replaceState({}, '', '/cases/cp-case-c');
    render(<App />);
    await signInAs('Fin Analyst');
    expect(await screen.findByRole('heading', { name: 'Maintenance reserve', level: 2 })).toBeTruthy();
    fireEvent.click(screen.getByRole('radio', { name: 'Approve reserve' }));
    fireEvent.change(screen.getByLabelText('Reason'), { target: { value: 'Checked inputs.' } });
    fireEvent.click(screen.getByRole('button', { name: 'Record decision' }));
    await waitFor(() => expect(submitted).toBe(true));
    const post = fetchMock.mock.calls.find(([url, init]) => url === '/api/cases/cp-case-c/reserve/decisions' && init?.method === 'POST')!;
    expect(JSON.parse((post[1] as RequestInit).body as string)).toEqual({ expectedRevision: 4, decision: 'approve',
      reason: 'Checked inputs.', expectedReviewBasisFingerprint: 'review-fingerprint' });
  });

  it('displays exact reserve inputs and never invents or combines currencies', () => {
    const record = { ...caseRecord, revision: 4, releaseReadiness: readiness('cp-case-c', 4, { technical: 'accept', finance: null, legal: null }) };
    const line = { contractLine: 'CYC-B', units: 4, unitsExact: '4', unitRate: 12.345, unitRateExact: '12.345',
      amount: 49.38, reportedAmount: null, currency: 'USD', unit: 'cycle' };
    const reserve = { draftId: 'RSV-1', period: '2026-09', status: 2, usageReportId: 'USE-1', rateReportId: 'RATE-1',
      lines: [line], payableTotal: 49.38, blockers: [], discrepancies: [], calculationBasis: 'Round each line to cents.',
      reviewBasisFingerprint: 'fingerprint' };
    const data: JourneyData = { record, progress: deriveProgress(record), history: null, reviews: null, reserve, obligations: null, readiness: null };
    const step = STEPS.find((item) => item.id === 'finance')!;
    const panel = (nextData: JourneyData) => <StepPanel step={step} data={nextData} session={finance} onChanged={() => {}} />;
    const { rerender } = render(panel(data));
    const row = screen.getByRole('row', { name: /CYC-B/ });
    expect(within(row).getByText('12.345 USD / cycle')).toBeTruthy();
    expect(within(row).getByText('49.38 USD')).toBeTruthy();
    expect(within(row).getByText('4')).toBeTruthy();

    rerender(panel({ ...data, reserve: { ...reserve, lines: [{ ...line, currency: undefined, unitRateExact: undefined }] } }));
    expect(screen.getAllByText(/currency unavailable/).length).toBeGreaterThan(0);
    expect(screen.getByText(/exact rate unavailable/)).toBeTruthy();
    rerender(panel({ ...data, reserve: { ...reserve, lines: [line, { ...line, contractLine: 'FH-A', currency: 'EUR' }] } }));
    expect(screen.getByText('Not comparable: mixed currencies')).toBeTruthy();
  });

  it('explains blocked finance approval and distinguishes assessment gaps at release', async () => {
    let returned = false;
    const accepted = { sequence: 4, revision: 4, actor: 'reviewer', action: 'technical-review.decided',
      detail: '{"Decision":"accept","Reason":"Checked."}', at };
    stubApi({
      'POST /api/auth/sign-in': () => json(finance),
      'GET /api/cases/cp-case-c': () => json({ ...caseRecord, revision: 4, audit: [...audit, accepted] }),
      'GET /api/cases/cp-case-c/release-readiness': () => json(readiness('cp-case-c', 4, { technical: 'accept', finance: null, legal: null })),
      'GET /api/cases/cp-case-c/readiness': () => json({ gapsFound: 0, sentence: 'Return in 9 months.' }),
      'GET /api/cases/cp-case-c/reserve': () => json({ draftId: 'RSV-1', period: '2026-09', status: 0,
        usageReportId: null, rateReportId: null, lines: [], payableTotal: null,
        blockers: [{ code: 'source_stale', detail: 'September utilisation is stale.' }], discrepancies: [], calculationBasis: 'Not calculable.' }),
      'POST /api/cases/cp-case-c/reserve/decisions': () => { returned = true; return json({ decision: 'return' }); },
    });
    window.history.replaceState({}, '', '/cases/cp-case-c');
    render(<App />);
    await signInAs('Fin Analyst');
    expect(await screen.findByText('September utilisation is stale.')).toBeTruthy();
    expect(screen.getByText(/The Finance gate is open, but this reserve cannot be calculated or approved until the required source evidence is current\. You can return it for correction with a reason\./)).toBeTruthy();
    expect((screen.getByRole('radio', { name: 'Approve reserve' }) as HTMLInputElement).disabled).toBe(true);
    expect((screen.getByRole('button', { name: 'Record decision' }) as HTMLButtonElement).disabled).toBe(true);
    expect((screen.getByRole('radio', { name: 'Return for correction' }) as HTMLInputElement).disabled).toBe(false);
    fireEvent.click(screen.getByRole('radio', { name: 'Return for correction' }));
    expect((screen.getByRole('button', { name: 'Record decision' }) as HTMLButtonElement).disabled).toBe(true);
    fireEvent.change(screen.getByLabelText('Reason'), { target: { value: 'Obtain usage.' } });
    expect((screen.getByRole('button', { name: 'Record decision' }) as HTMLButtonElement).disabled).toBe(false);
    fireEvent.click(screen.getByRole('button', { name: 'Record decision' }));
    await waitFor(() => expect(returned).toBe(true));
    fireEvent.click(screen.getByRole('button', { name: /Gate 6.*Release/ }));
    expect(await screen.findByText('A current finance reserve approval is required.')).toBeTruthy();
    expect(screen.getByText('A current legal notice sign-off is required.')).toBeTruthy();
    expect(screen.getByText(/Assessment records gaps: 0.*illustrative briefing findings are a separate population/)).toBeTruthy();
    expect(screen.queryByText('Return in 9 months.')).toBeNull();
  });

  it('recovers unavailable fleet status and refuses a legal sign-off without a current draft fingerprint', async () => {
    const legal = { id: 'legal-1', displayName: 'Lee Legal', role: 'legal-reviewer', caseScopes: ['cp-case-c'], csrfToken: 'csrf-legal' };
    const decisions = { technical: 'accept', finance: 'approve', legal: null } as const;
    let available = false;
    stubApi({
      'GET /api/auth/users': () => json([{ id: legal.id, displayName: legal.displayName, role: legal.role }]),
      'POST /api/auth/sign-in': () => json(legal),
      'GET /api/cases/cp-case-c': () => json({ ...caseRecord, revision: 5 }),
      'GET /api/cases/cp-case-c/release-readiness': () => json(readiness('cp-case-c', available ? 5 : 4, decisions)),
      'GET /api/cases/cp-case-c/obligations': () => json({ state: 0, reasons: ['source_basis_invalid'],
        drafts: [{ id: 'old-draft', obligationId: 'OBL-1', status: 0, body: 'Old draft' }], newDraft: null }),
    });
    render(<App />);
    await signInAs('Lee Legal');
    expect(await screen.findByText(/Some current decision statuses are unavailable/)).toBeTruthy();
    expect(screen.queryByRole('region', { name: 'Waiting on you' })).toBeNull();
    available = true;
    fireEvent.click(screen.getByRole('button', { name: 'Refresh the fleet' }));
    await waitFor(() => expect(screen.queryByText(/Some current decision statuses are unavailable/)).toBeNull());
    fireEvent.click(await screen.findByRole('button', { name: /SYN-CP-C-REG: Waiting for legal reviewer/ }));
    expect(await screen.findByText(/Sign-off is blocked until the rules produce a current notice draft/)).toBeTruthy();
    expect(screen.queryByRole('radio', { name: 'Sign off' })).toBeNull();
    expect(screen.queryByText('Old draft')).toBeNull();
  });

  it('shows specialist activity without presenting seeded history as a live result', async () => {
    stubApi();
    window.history.replaceState({}, '', '/cases/cp-case-c');
    render(<App />);
    await signInAs('Riley Reviewer');

    expect(await screen.findByRole('heading', { name: 'Technical review', level: 2 })).toBeTruthy();
    expect(screen.queryByRole('region', { name: 'AI insight' })).toBeNull();
    expect(screen.queryByText(/Live run: the records agent/)).toBeNull();
    expect(await screen.findByRole('region', { name: 'Specialist activity' })).toBeTruthy();
  });

  it('hands a human gate to its owner instead of showing the form to another persona', async () => {
    stubApi({
      'POST /api/auth/sign-in': () => json(finance),
      'POST /api/auth/switch-user': (init) => { expect(JSON.parse(init!.body as string)).toEqual({ userId: 'reviewer' }); return json(reviewer); },
    });
    window.history.replaceState({}, '', '/cases/cp-case-c');
    render(<App />);
    await signInAs('Fin Analyst');

    expect(await screen.findByText('Waiting for the technical reviewer')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Record decision' })).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: /Switch role/ }));
    fireEvent.click(screen.getByRole('menuitemradio', { name: /Technical reviewer/ }));
    expect(await screen.findByRole('button', { name: 'Record decision' })).toBeTruthy();
  });

  it('lets the transition lead release a fully signed-off aircraft to its next lessee', async () => {
    const presenter = { id: 'presenter', displayName: 'Pat Presenter', role: 'presenter', caseScopes: ['cp-case-c'], csrfToken: 'csrf-3' };
    const signedOff = [...audit,
      { sequence: 4, revision: 4, actor: 'reviewer', action: 'technical-review.decided', detail: '{"Decision":"accept","Reason":"ok"}', at },
      { sequence: 5, revision: 5, actor: 'fin-1', action: 'reserve.decided', detail: '{"decision":"approve","reason":"ok"}', at },
      { sequence: 6, revision: 6, actor: 'legal-1', action: 'obligation.legal-decided', detail: '{"Decision":"signed-off","Reason":"ok"}', at }];
    let released = false;
    stubApi({
      'GET /api/auth/users': () => json([{ id: 'presenter', displayName: 'Pat Presenter', role: 'presenter' }]),
      'POST /api/auth/sign-in': () => json(presenter),
      'GET /api/cases/cp-case-c/history': () => json({ events: [{ ...history.events[0], actorRole: 'demo-seeder', capabilityLabel: 'Simulated', provenance: 'seeded' }] }),
      'POST /api/cases/cp-case-c/release': () => { released = true; return json({ decision: 'released' }); },
      'GET /api/cases/cp-case-c': () => json(released
        ? { ...caseRecord, revision: 7, audit: [...signedOff, { sequence: 7, revision: 7, actor: 'presenter', action: 'aircraft.released', detail: '{"decision":"released","note":"Keys handed over."}', at }] }
        : { ...caseRecord, revision: 6, audit: signedOff }),
      'GET /api/cases/cp-case-c/release-readiness': () => json(readiness('cp-case-c', released ? 7 : 6,
        { technical: 'accept', finance: 'approve', legal: 'signed-off' }, released)),
    });
    window.history.replaceState({}, '', '/cases/cp-case-c');
    render(<App />);
    await signInAs('Pat Presenter');

    const submit = await screen.findByRole('button', { name: 'Release to SYN-NEXT-LESSEE-C' });
    expect(screen.getByText('Recorded history')).toBeTruthy();
    const releasePanel = screen.getByRole('region', { name: 'Release to the next lessee' });
    expect(within(releasePanel).queryByText('AI records investigation')).toBeNull();
    expect(within(releasePanel).getByText(/ready for release sign-off/)).toBeTruthy();
    fireEvent.click(submit);
    expect((await screen.findByRole('alert')).textContent).toBe('Add a short handover note. It is kept in the audit trail.');
    expect(released).toBe(false);

    fireEvent.change(screen.getByLabelText('Handover note'), { target: { value: 'Keys handed over.' } });
    fireEvent.click(submit);
    await waitFor(() => expect(released).toBe(true));
    const post = fetchMock.mock.calls.find(([url, init]) => url === '/api/cases/cp-case-c/release' && init?.method === 'POST')!;
    expect((post[1] as RequestInit).headers).toEqual({ 'Content-Type': 'application/json', 'X-CSRF-Token': 'csrf-3' });
    expect(JSON.parse((post[1] as RequestInit).body as string)).toEqual({ expectedRevision: 6, note: 'Keys handed over.' });
    expect(await screen.findByText('Release recorded for SYN-NEXT-LESSEE-C')).toBeTruthy();
    expect(screen.getByText(/was recorded in the audit trail/)).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Release to SYN-NEXT-LESSEE-C' })).toBeNull();
  });

  it('lets the presenter send the demo records package from the intake step', async () => {
    const presenter = { id: 'presenter', displayName: 'Pat Presenter', role: 'presenter', caseScopes: ['case-001'], csrfToken: 'csrf-4' };
    let uploaded = false;
    const pdf = () => new Response('%PDF-1.4', { status: 200, headers: { 'Content-Type': 'application/pdf' } });
    stubApi({
      'GET /api/auth/users': () => json([{ id: 'presenter', displayName: 'Pat Presenter', role: 'presenter' }]),
      'POST /api/auth/sign-in': () => json(presenter),
      'GET /demo-records/case-001/engine-identity-record.pdf': pdf,
      'GET /demo-records/case-001/llp-status-sheet.pdf': pdf,
      'GET /demo-records/case-001/maintenance-log-extract.pdf': pdf,
      'POST /api/cases/case-001/packages': () => { uploaded = true; return json({ packageId: 'pkg-1', caseId: 'case-001', state: 'complete', documents: [] }, 201); },
      'GET /api/cases/case-001': () => json(uploaded
        ? { caseId: 'case-001', revision: 3, basis: [{ version: 1 }], audit: [
          { sequence: 1, revision: 1, actor: 'intake', action: 'journey', detail: 'Records package received.', at },
          { sequence: 2, revision: 2, actor: 'records-agent', action: 'journey', detail: 'Records agent read 3 documents.', at }] }
        : { caseId: 'case-001', revision: 0, basis: [], audit: [] }),
      'GET /api/cases/case-001/release-readiness': () => json(readiness('case-001', uploaded ? 3 : 0)),
      'GET /api/cases/case-001/history': () => json({ events: [] }),
      'GET /api/cases/case-001/technical-reviews': () => json({ basisVersion: 1, decisions: [] }),
      'GET /api/cases/case-001/reserve': () => new Response(null, { status: 403 }),
      'GET /api/cases/case-001/obligations': () => new Response(null, { status: 403 }),
      'GET /api/cases/case-001/readiness': () => json({ sentence: 'Return in 9 months.' }),
    });
    window.history.replaceState({}, '', '/cases/case-001');
    render(<App />);
    await signInAs('Pat Presenter');

    fireEvent.click(await screen.findByRole('button', { name: 'Submit return records package' }));
    await waitFor(() => expect(uploaded).toBe(true));
    const post = fetchMock.mock.calls.find(([url, init]) => url === '/api/cases/case-001/packages' && init?.method === 'POST')!;
    const init = post[1] as RequestInit;
    expect(init.headers).toEqual({ 'X-CSRF-Token': 'csrf-4' });
    expect((init.body as FormData).getAll('files').map((file) => (file as File).name))
      .toEqual(['engine-identity-record.pdf', 'llp-status-sheet.pdf', 'maintenance-log-extract.pdf']);
    await waitFor(() => expect(screen.queryByRole('button', { name: 'Submit return records package' })).toBeNull());
  });

  it('switches to the 3D hangar mode from the top bar', async () => {
    stubApi();
    render(<App />);
    await signInAs('Riley Reviewer');
    await screen.findByRole('heading', { name: 'Return pool' });
    fireEvent.click(screen.getByRole('button', { name: '3D hangar' }));
    expect(window.location.pathname).toBe('/hangar');
    expect(screen.getByRole('button', { name: '3D hangar' }).getAttribute('aria-pressed')).toBe('true');
    expect(screen.queryByRole('heading', { name: 'Connected systems' })).toBeNull();
  });
});
