import { Children, isValidElement, type PointerEventHandler, type ReactElement, type ReactNode } from 'react';
import { act, cleanup, fireEvent, screen, waitFor, within } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import * as THREE from 'three';
import { raycastHangarSelection } from '../src/hangar/HangarCanvasAdapter';
import { HANGAR_SOURCE_IDS } from '../src/hangar/sourceSummary';
import { getHangarCameraRelativeStep } from '../src/hangar/walkController';
import { HANGAR_TEST_SESSION, renderHangarMode, stubCaseApi } from './hangarAppHarness';

type CanvasProps = {
  camera: THREE.PerspectiveCamera;
  children: ReactNode;
  onCreated?: (state: unknown) => void;
  onPointerDown?: PointerEventHandler<HTMLDivElement>;
  onPointerMove?: PointerEventHandler<HTMLDivElement>;
  onPointerUp?: PointerEventHandler<HTMLDivElement>;
  onPointerCancel?: PointerEventHandler<HTMLDivElement>;
};

const fiber = vi.hoisted(() => ({ props: [] as CanvasProps[], invalidate: vi.fn() }));
vi.mock('@react-three/fiber', async () => {
  const React = await import('react');
  return {
    useThree: (selector: (state: { invalidate: () => void }) => unknown) => selector({ invalidate: fiber.invalidate }),
    Canvas: (props: CanvasProps) => {
      fiber.props.push(props);
      const element = React.useRef<HTMLDivElement>(null);
      React.useEffect(() => { props.onCreated?.({ gl: { domElement: element.current } }); }, []);
      const children = React.Children.toArray(props.children).filter(child =>
        React.isValidElement(child) && typeof child.type === 'function');
      return React.createElement('div', {
        ref: element,
        'data-testid': 'hangar-canvas',
        onPointerDown: props.onPointerDown,
        onPointerMove: props.onPointerMove,
        onPointerUp: props.onPointerUp,
        onPointerCancel: props.onPointerCancel,
      }, children);
    },
  };
});

const stage = { width: 1280, height: 720 };
const caseId = 'cp-case-a';

function mountedScene() {
  const props = fiber.props.at(-1);
  expect(props).toBeDefined();
  const primitive = Children.toArray(props!.children).find((child): child is ReactElement<{ object: THREE.Group }> =>
    isValidElement<{ object: THREE.Group }>(child) && child.props.object instanceof THREE.Group);
  expect(primitive).toBeDefined();
  return { camera: props!.camera, group: primitive!.props.object };
}

function sourceEnvelope(id: string, detailSources: readonly string[] = [], contractVersion = 1) {
  return {
    contractVersion, fixtureVersion: '1.0.0', caseId: id, caseRevision: 7,
    sources: [...HANGAR_SOURCE_IDS].reverse().map(sourceId => {
      const index = HANGAR_SOURCE_IDS.indexOf(sourceId);
      return {
        sourceId, mode: 'available', capabilityLabel: 'Simulated', coverage: index % 2 === 0,
        ...(detailSources.includes(sourceId) ? {
          recordCount: index % 2 === 0 ? index + 1 : 0,
          pinnedInBasis: index % 2 === 0,
          recordsInUse: index % 2 === 0 ? [{ sourceId, recordId: 'private-reference-not-visible', recordVersion: 1 }] : [],
        } : {}),
      };
    }),
  };
}

function overrideApi(handler: (url: string, init?: RequestInit) => Response | Promise<Response> | undefined) {
  stubCaseApi();
  const original = vi.mocked(fetch);
  const fetchSpy = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) =>
    handler(String(input), init) ?? original(input, init));
  vi.stubGlobal('fetch', fetchSpy);
  return fetchSpy;
}

function json(value: unknown, status = 200) {
  return new Response(JSON.stringify(value), { status, headers: { 'Content-Type': 'application/json' } });
}

type TechnicalStatus = { mode: 'available' | 'stale' | 'conflicting'; coverage: boolean; recordCount: number; pinnedInBasis: boolean };

/** Builds a summary whose technical fields can change independently of the other sources. */
function summaryWithTechnical(id: string, status: TechnicalStatus) {
  const envelope = sourceEnvelope(id, ['technical']);
  return {
    ...envelope,
    sources: envelope.sources.map(source => source.sourceId === 'technical' ? { ...source, ...status } : source),
  };
}

/** Resolves an older successful request and waits until its response body has been consumed. */
async function resolveConsumed(resolve: (response: Response) => void, response: Response) {
  let finish!: () => void;
  const consumed = new Promise<void>(done => { finish = done; });
  const read = response.json.bind(response);
  vi.spyOn(response, 'json').mockImplementation(async () => {
    const body = await read();
    finish();
    return body;
  });
  await act(async () => { resolve(response); await consumed; });
}

function dossierCase(id: string) {
  const item = document.querySelector<HTMLElement>(`[data-hangar-dossier-case="${id}"]`);
  expect(item).not.toBeNull();
  return item!;
}

async function open3d() {
  renderHangarMode({ hangarBrowserSupported: true, hangarWebGl2Probe: { webgl2: true } });
  await screen.findByTestId('hangar-canvas', {}, { timeout: 5000 });
  await waitFor(() => expect(mountedScene().camera.aspect).toBeCloseTo(stage.width / stage.height));
}

beforeEach(() => {
  fiber.props = [];
  fiber.invalidate.mockClear();
  vi.spyOn(HTMLElement.prototype, 'getBoundingClientRect').mockImplementation(() =>
    ({ x: 0, y: 0, top: 0, left: 0, right: stage.width, bottom: stage.height, ...stage, toJSON: () => ({}) }));
  vi.stubGlobal('PointerEvent', MouseEvent);
  vi.stubGlobal('matchMedia', () => ({ matches: true }));
  vi.stubGlobal('ResizeObserver', class implements ResizeObserver {
    observe() {}
    unobserve() {}
    disconnect() {}
  });
});

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
  sessionStorage.clear();
});

describe('Hangar dossier production composition', () => {
  it('opens the same dialog from the header, real rack raycast, proximity and non-3D list', async () => {
    stubCaseApi();
    await open3d();
    const header = screen.getByRole('button', { name: 'Open dossiers' });
    header.focus();
    fireEvent.click(header);
    const dialog = screen.getByRole('dialog', { name: 'Aircraft dossiers' });
    expect(dialog.id).toBe('hangar-dossiers');
    fireEvent.keyDown(dialog, { key: 'End' });
    expect(document.activeElement).toBe(within(dialog).getByRole('button', { name: 'Guide me to Air Three' }));
    fireEvent.keyDown(dialog, { key: 'Tab' });
    expect(document.activeElement).toBe(within(dialog).getByRole('button', { name: 'Close dossiers' }));
    fireEvent.keyDown(dialog, { key: 'Tab', shiftKey: true });
    expect(document.activeElement).toBe(within(dialog).getByRole('button', { name: 'Guide me to Air Three' }));
    fireEvent.keyDown(dialog, { key: 'Escape' });
    expect(document.activeElement).toBe(header);

    const { camera, group } = mountedScene();
    const rack = group.getObjectByName('Rack');
    expect(rack).toBeDefined();
    const center = new THREE.Box3().setFromObject(rack!).getCenter(new THREE.Vector3()).project(camera);
    const x = (center.x + 1) * stage.width / 2;
    const y = (1 - center.y) * stage.height / 2;
    expect(raycastHangarSelection(group, camera, x, y, stage.width, stage.height)?.objectId).toBe('rack');
    const canvas = screen.getByTestId('hangar-canvas');
    fireEvent.pointerDown(canvas, { button: 0, clientX: x, clientY: y });
    fireEvent.pointerUp(canvas, { clientX: x, clientY: y });
    expect(screen.getByRole('dialog', { name: 'Aircraft dossiers' }).id).toBe('hangar-dossiers');
    fireEvent.click(screen.getByRole('button', { name: 'Close dossiers' }));

    const walk = screen.getByLabelText('Hangar 3D scene');
    walk.focus();
    for (let index = 0; index < 20 && !screen.queryByRole('dialog'); index += 1) {
      const [x, z] = walk.getAttribute('data-hangar-avatar-position')!.split(',').map(Number);
      const azimuth = Number(document.querySelector('[data-hangar-camera-position]')!.getAttribute('data-hangar-camera-position')!.split(',')[1]);
      const keys = ['ArrowUp', 'ArrowDown', 'ArrowLeft', 'ArrowRight'];
      const key = keys.reduce((best, candidate) => {
        const distance = (direction: string) => {
          const step = getHangarCameraRelativeStep(direction, azimuth)!;
          return Math.hypot(x + step.x, z + step.z - 18.5);
        };
        return distance(candidate) < distance(best) ? candidate : best;
      });
      fireEvent.keyDown(walk, { key });
      fireEvent.keyUp(walk, { key });
    }
    expect(screen.getByRole('dialog', { name: 'Aircraft dossiers' }).id).toBe('hangar-dossiers');
    fireEvent.keyDown(screen.getByRole('dialog'), { key: 'Escape' });
    expect(document.activeElement).toBe(walk);

    cleanup();
    stubCaseApi();
    renderHangarMode({ hangarBrowserSupported: false, hangarWebGl2Probe: { webgl2: true } });
    const dataRoom = await screen.findByRole('region', { name: 'Data Room aircraft' }, { timeout: 5000 });
    const fallbackButton = within(dataRoom).getByRole('button', { name: /^Air One, narrow-body/ });
    fallbackButton.focus();
    fireEvent.click(fallbackButton);
    expect(screen.getByRole('dialog', { name: 'Aircraft dossiers' }).id).toBe('hangar-dossiers');
    fireEvent.keyDown(screen.getByRole('dialog'), { key: 'Escape' });
    expect(document.activeElement).toBe(fallbackButton);
  });

  it('renders only the five validated source summaries in canonical order', async () => {
    overrideApi(url => url.endsWith('/sources') ? json(sourceEnvelope(url.split('/')[4], HANGAR_SOURCE_IDS)) : undefined);
    await open3d();
    fireEvent.click(screen.getByRole('button', { name: 'Open dossiers' }));
    await waitFor(() => expect(dossierCase(caseId).querySelectorAll('[data-hangar-source]')).toHaveLength(5));
    const sources = Array.from(dossierCase(caseId).querySelectorAll('[data-hangar-source]'));
    expect(sources.map(source => source.getAttribute('data-hangar-source'))).toEqual([...HANGAR_SOURCE_IDS]);
    expect(sources.map(source => source.querySelector('dd')?.textContent)).toEqual([
      'mode: available; coverage: true; record count: 1; pinned in basis: true',
      'mode: available; coverage: false; record count: 0; pinned in basis: false',
      'mode: available; coverage: true; record count: 3; pinned in basis: true',
      'mode: available; coverage: false; record count: 0; pinned in basis: false',
      'mode: available; coverage: true; record count: 5; pinned in basis: true',
    ]);
    expect(screen.getByRole('dialog').textContent).not.toContain('private-reference-not-visible');
  });

  it('rereads scoped summaries on dossier opening, case selection and scene refresh', async () => {
    let status: TechnicalStatus = { mode: 'available', coverage: true, recordCount: 1, pinnedInBasis: true };
    const fetchSpy = overrideApi(url => url.endsWith('/sources') ? json(summaryWithTechnical(url.split('/')[4], status)) : undefined);
    await open3d();
    fireEvent.click(screen.getByRole('button', { name: 'Open dossiers' }));
    const technicalText = () => dossierCase(caseId).querySelector('[data-hangar-source="technical"] dd')?.textContent;
    await waitFor(() => expect(technicalText()).toBe('mode: available; coverage: true; record count: 1; pinned in basis: true'));
    fireEvent.click(screen.getByRole('button', { name: 'Close dossiers' }));

    status = { mode: 'stale', coverage: false, recordCount: 2, pinnedInBasis: false };
    fireEvent.click(screen.getByRole('button', { name: 'Open dossiers' }));
    await waitFor(() => expect(technicalText()).toBe('mode: stale; coverage: false; record count: 2; pinned in basis: false'));

    status = { mode: 'conflicting', coverage: true, recordCount: 3, pinnedInBasis: true };
    fireEvent.click(within(dossierCase(caseId)).getByRole('button', { name: 'Select Air One' }));
    await waitFor(() => expect(technicalText()).toBe('mode: conflicting; coverage: true; record count: 3; pinned in basis: true'));

    status = { mode: 'available', coverage: false, recordCount: 4, pinnedInBasis: false };
    fireEvent.click(screen.getByRole('button', { name: 'Refresh Hangar scene' }));
    await waitFor(() => expect(technicalText()).toBe('mode: available; coverage: false; record count: 4; pinned in basis: false'));
    expect(fetchSpy.mock.calls.filter(([, init]) => ['POST', 'PUT', 'PATCH', 'DELETE'].includes(init?.method?.toUpperCase() ?? 'GET'))).toEqual([]);
  });

  it.each(['failed', 'unsupported'])('replaces previously displayed summary data when a later read is %s', async (failure) => {
    let fail = false;
    overrideApi(url => {
      if (url !== `/api/v1/cases/${caseId}/sources`) return undefined;
      if (!fail) return json(sourceEnvelope(caseId, ['technical']));
      return failure === 'failed' ? json({ error: 'unavailable' }, 503) : json(sourceEnvelope(caseId, [], 2));
    });
    await open3d();
    fireEvent.click(screen.getByRole('button', { name: 'Open dossiers' }));
    await waitFor(() => expect(dossierCase(caseId).querySelectorAll('[data-hangar-source]')).toHaveLength(5));

    fail = true;
    fireEvent.click(within(dossierCase(caseId)).getByRole('button', { name: 'Select Air One' }));
    await waitFor(() => expect(within(dossierCase(caseId)).getByRole('status').textContent).toBe('source summary unavailable'));
    expect(dossierCase(caseId).textContent).not.toContain('coverage:');
    expect(within(dossierCase(caseId)).getByRole('button', { name: 'Select Air One' })).toBeTruthy();
  });

  it.each(['success', 'failure'])('keeps the newest %s when older summary requests complete later', async (latest) => {
    const pending: Array<(response: Response) => void> = [];
    let hold = false;
    overrideApi(url => {
      if (url !== `/api/v1/cases/${caseId}/sources`) return undefined;
      if (hold) return new Promise<Response>(resolve => pending.push(resolve));
      return json(sourceEnvelope(caseId, ['technical']));
    });
    await open3d();
    fireEvent.click(screen.getByRole('button', { name: 'Open dossiers' }));
    await waitFor(() => expect(dossierCase(caseId).querySelectorAll('[data-hangar-source]')).toHaveLength(5));
    hold = true;
    fireEvent.click(within(dossierCase(caseId)).getByRole('button', { name: 'Select Air One' }));
    fireEvent.click(within(dossierCase(caseId)).getByRole('button', { name: 'Select Air One' }));
    expect(pending).toHaveLength(2);

    const newest = { mode: 'stale', coverage: false, recordCount: 9, pinnedInBasis: false } as const;
    await act(async () => { pending[1](latest === 'success' ? json(summaryWithTechnical(caseId, newest)) : json({}, 503)); });
    const assertLatest = () => {
      if (latest === 'success') {
        expect(dossierCase(caseId).querySelector('[data-hangar-source="technical"] dd')?.textContent)
          .toBe('mode: stale; coverage: false; record count: 9; pinned in basis: false');
      } else {
        expect(within(dossierCase(caseId)).getByRole('status').textContent).toBe('source summary unavailable');
        expect(dossierCase(caseId).textContent).not.toContain('coverage:');
      }
    };
    await waitFor(assertLatest);

    await resolveConsumed(pending[0], json(sourceEnvelope(caseId, ['technical'])));
    assertLatest();
  });

  it('updates other cases independently while a newer selected-case read is pending', async () => {
    const pending = new Map<string, Array<(response: Response) => void>>();
    let hold = false;
    overrideApi(url => {
      if (!url.endsWith('/sources')) return undefined;
      const id = url.split('/')[4];
      if (!hold) return json(sourceEnvelope(id, ['technical']));
      return new Promise<Response>(resolve => pending.set(id, [...pending.get(id) ?? [], resolve]));
    });
    await open3d();
    fireEvent.click(screen.getByRole('button', { name: 'Open dossiers' }));
    await waitFor(() => expect(dossierCase('cp-case-c').querySelectorAll('[data-hangar-source]')).toHaveLength(5));
    fireEvent.click(screen.getByRole('button', { name: 'Close dossiers' }));

    hold = true;
    fireEvent.click(screen.getByRole('button', { name: 'Open dossiers' }));
    expect(within(dossierCase('cp-case-a')).getByRole('status').textContent).toBe('Loading source summary');
    fireEvent.click(within(dossierCase('cp-case-b')).getByRole('button', { name: 'Select Air Two' }));
    expect(pending.get('cp-case-a')).toHaveLength(1);
    expect(pending.get('cp-case-b')).toHaveLength(2);
    expect(pending.get('cp-case-c')).toHaveLength(1);

    const newer = { mode: 'stale', coverage: false, recordCount: 9, pinnedInBasis: false } as const;
    await act(async () => {
      pending.get('cp-case-b')![1](json(summaryWithTechnical('cp-case-b', newer)));
      pending.get('cp-case-a')![0](json(summaryWithTechnical('cp-case-a', newer)));
      pending.get('cp-case-c')![0](json(summaryWithTechnical('cp-case-c', newer)));
    });
    const expected = 'mode: stale; coverage: false; record count: 9; pinned in basis: false';
    await waitFor(() => {
      for (const id of ['cp-case-a', 'cp-case-b', 'cp-case-c']) {
        expect(dossierCase(id).querySelector('[data-hangar-source="technical"] dd')?.textContent).toBe(expected);
      }
    });
    await resolveConsumed(pending.get('cp-case-b')![0], json(sourceEnvelope('cp-case-b', ['technical'])));
    expect(dossierCase('cp-case-b').querySelector('[data-hangar-source="technical"] dd')?.textContent).toBe(expected);
  });

  it('discards an old entry response after the hangar is reloaded', async () => {
    let oldRequest!: (response: Response) => void;
    let hold = true;
    const current = { mode: 'stale', coverage: false, recordCount: 9, pinnedInBasis: false } as const;
    overrideApi(url => {
      if (!url.endsWith('/sources')) return undefined;
      const id = url.split('/')[4];
      if (id === caseId && hold) {
        hold = false;
        return new Promise<Response>(resolve => { oldRequest = resolve; });
      }
      return json(summaryWithTechnical(id, current));
    });
    await open3d();
    expect(oldRequest).toBeTypeOf('function');
    fireEvent.click(screen.getByRole('button', { name: 'Reload hangar' }));
    await screen.findByTestId('hangar-canvas', {}, { timeout: 5000 });
    fireEvent.click(screen.getByRole('button', { name: 'Open dossiers' }));
    const expected = 'mode: stale; coverage: false; record count: 9; pinned in basis: false';
    await waitFor(() => expect(dossierCase(caseId).querySelector('[data-hangar-source="technical"] dd')?.textContent).toBe(expected));
    await resolveConsumed(oldRequest, json(sourceEnvelope(caseId, ['technical'])));
    expect(dossierCase(caseId).querySelector('[data-hangar-source="technical"] dd')?.textContent).toBe(expected);
  });

  it('refreshes current summaries through the non-3D Data Room selection', async () => {
    let status: TechnicalStatus = { mode: 'available', coverage: true, recordCount: 1, pinnedInBasis: true };
    overrideApi(url => url.endsWith('/sources') ? json(summaryWithTechnical(url.split('/')[4], status)) : undefined);
    renderHangarMode({ hangarBrowserSupported: false, hangarWebGl2Probe: { webgl2: true } });
    const dataRoom = await screen.findByRole('region', { name: 'Data Room aircraft' }, { timeout: 5000 });
    await within(dataRoom).findAllByText('technical: mode: available; coverage: true');
    status = { mode: 'stale', coverage: false, recordCount: 9, pinnedInBasis: false };
    fireEvent.click(within(dataRoom).getByRole('button', { name: 'Air One, narrow-body' }));
    await waitFor(() => expect(dossierCase(caseId).querySelector('[data-hangar-source="technical"] dd')?.textContent)
      .toBe('mode: stale; coverage: false; record count: 9; pinned in basis: false'));
    await waitFor(() => expect(within(dataRoom).getAllByText('technical: mode: stale; coverage: false')).toHaveLength(3));
  });

  it.each([
    ['unauthenticated', 401, 'unauthenticated'],
    ['forbidden', 403, 'forbidden'],
    ['not found', 404, 'not_found'],
    ['unsupported route version', 400, 'unsupported_contract_version'],
    ['service unavailable', 503, 'source_unavailable'],
    ['source timeout', 504, 'source_read_timeout'],
    ['payload limit', 422, 'source_payload_limit'],
    ['unsupported envelope version', 200, 'wrong_version'],
  ])('keeps a case selectable when the source response is %s', async (_label, status, code) => {
    const selection = vi.fn();
    overrideApi(url => url === `/api/v1/cases/${caseId}/sources`
      ? status === 200 ? json(sourceEnvelope(caseId, [], 2)) : json({ error: { code } }, status)
      : undefined);
    renderHangarMode({
      hangarBrowserSupported: true,
      hangarWebGl2Probe: { webgl2: true },
      hangarLazyLoader: () => () => null,
      hangarAircraftSelectionHandler: selection,
    });
    fireEvent.click(await screen.findByRole('button', { name: 'Open dossiers' }, { timeout: 5000 }));
    await waitFor(() => expect(within(dossierCase(caseId)).getByRole('status').textContent).toBe('source summary unavailable'));
    expect(dossierCase(caseId).textContent).not.toContain('coverage:');
    fireEvent.click(within(dossierCase(caseId)).getByRole('button', { name: 'Select Air One' }));
    expect(selection).toHaveBeenCalledExactlyOnceWith('AIR-1');
  });

  it('never renders or requests a case omitted from the authenticated list', async () => {
    const fetchSpy = overrideApi(url => url === '/api/v1/cases' ? json({
      contractVersion: 1, packVersion: '1.0.2',
      cases: [
        { caseId: 'cp-case-a', name: 'Air One', aircraftCategory: 'narrow-body', caseRevision: 7 },
        { caseId: 'cp-case-c', name: 'Air Three', aircraftCategory: 'wide-body', caseRevision: 7 },
      ],
    }) : undefined);
    await open3d();
    fireEvent.click(screen.getByRole('button', { name: 'Open dossiers' }));
    await waitFor(() => expect(fetchSpy.mock.calls.filter(([input]) => String(input).endsWith('/sources')).length).toBeGreaterThanOrEqual(4));
    expect(Array.from(document.querySelectorAll('[data-hangar-dossier-case]')).map(item => item.getAttribute('data-hangar-dossier-case'))).toEqual(['cp-case-a', 'cp-case-c']);
    expect(screen.queryByText('Air Two')).toBeNull();
    expect(mountedScene().group.getObjectByName('AircraftB')).toBeUndefined();
    expect(fetchSpy.mock.calls.map(([input]) => String(input))).not.toContain('/api/v1/cases/cp-case-b/sources');
    expect(fetchSpy.mock.calls.map(([input]) => String(input))).not.toContain('/api/v1/cases/cp-case-b/scene');
    fireEvent.click(within(dossierCase('cp-case-a')).getByRole('button', { name: 'Select Air One' }));
    fireEvent.click(screen.getByRole('button', { name: 'Refresh Hangar scene' }));
    await waitFor(() => expect(fetchSpy.mock.calls.filter(([input]) => String(input).endsWith('/sources')).length).toBeGreaterThanOrEqual(7));
    expect(fetchSpy.mock.calls.map(([input]) => String(input))).not.toContain('/api/v1/cases/cp-case-b/sources');
  });

  it.each([
    ['technical-reviewer', ['technical', 'maintenance', 'records']],
    ['finance-reviewer', ['technical', 'finance']],
    ['legal-reviewer', ['records', 'contracts']],
    ['presenter', []],
    ['executive', []],
  ])('renders only the %s summary fields without mutating requests', async (role, allowed) => {
    const fetchSpy = overrideApi(url => url.endsWith('/sources') ? json(sourceEnvelope(url.split('/')[4], allowed)) : undefined);
    renderHangarMode({
      session: { ...HANGAR_TEST_SESSION, role },
      hangarBrowserSupported: true,
      hangarWebGl2Probe: { webgl2: true },
      hangarLazyLoader: () => () => null,
    });
    fireEvent.click(await screen.findByRole('button', { name: 'Open dossiers' }, { timeout: 5000 }));
    await waitFor(() => expect(dossierCase(caseId).querySelectorAll('[data-hangar-source]')).toHaveLength(5));
    for (const [index, sourceId] of HANGAR_SOURCE_IDS.entries()) {
      const detail = allowed.includes(sourceId)
        ? `; record count: ${index % 2 === 0 ? index + 1 : 0}; pinned in basis: ${String(index % 2 === 0)}`
        : '';
      expect(dossierCase(caseId).querySelector(`[data-hangar-source="${sourceId}"] dd`)?.textContent)
        .toBe(`mode: available; coverage: ${String(index % 2 === 0)}${detail}`);
    }
    expect(screen.getByRole('dialog').textContent).not.toContain('private-reference-not-visible');
    fireEvent.click(within(dossierCase('cp-case-b')).getByRole('button', { name: 'Select Air Two' }));
    fireEvent.click(screen.getByRole('button', { name: 'Close dossiers' }));
    fireEvent.click(screen.getByRole('button', { name: 'Open dossiers' }));
    expect(fetchSpy.mock.calls.filter(([, init]) => ['POST', 'PUT', 'PATCH', 'DELETE'].includes(init?.method?.toUpperCase() ?? 'GET'))).toEqual([]);
  });
});
