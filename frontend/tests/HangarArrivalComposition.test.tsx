import { createElement } from 'react';
import { cleanup, fireEvent, screen, waitFor, within } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import type { HangarSceneProps } from '../src/hangar/entryController';
import { HANGAR_TEST_SESSION, renderHangarMode, stubCaseApi } from './hangarAppHarness';

function assertReadOnly(fetchSpy: ReturnType<typeof vi.fn>) {
  expect(fetchSpy.mock.calls.filter(([, init]) => ['POST', 'PUT', 'PATCH', 'DELETE'].includes(init?.method?.toUpperCase() ?? 'GET'))).toEqual([]);
}

async function openHangar(options: {
  onOpenCase: (caseId: string) => void;
  onSelectedCaseChange: (caseId: string | null) => void;
  onSelect?: (aircraftId: string) => void;
}) {
  let scene: HangarSceneProps = {};
  renderHangarMode({
    session: { ...HANGAR_TEST_SESSION, caseScopes: ['cp-case-a', 'cp-case-b', 'cp-case-c'] },
    hangarBrowserSupported: true,
    hangarWebGl2Probe: { webgl2: true },
    hangarLazyLoader: () => {
      function Scene(props: HangarSceneProps) {
        scene = props;
        return createElement('canvas', { 'aria-label': '3D hangar scene' });
      }
      return Scene;
    },
    onOpenCase: options.onOpenCase,
    onSelectedCaseChange: options.onSelectedCaseChange,
    hangarAircraftSelectionHandler: options.onSelect,
  });
  await screen.findByRole('button', { name: 'Refresh Hangar scene' }, { timeout: 5000 });
  return { walk: screen.getByLabelText('Hangar 3D scene'), scene: () => scene };
}

function steps(walk: HTMLElement, key: string, count: number) {
  for (let index = 0; index < count; index += 1) {
    fireEvent.keyDown(walk, { key });
    fireEvent.keyUp(walk, { key });
  }
}

function stubMappedEvidence(caseId: string, invalid = false) {
  stubCaseApi();
  const original = vi.mocked(fetch);
  const spy = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const response = await original(input, init);
    if (String(input) !== `/api/v1/cases/${caseId}/scene`) return response;
    const scene = await response.json() as {
      objects: Array<{ evidenceIds?: string[] }>;
      documentRefs: unknown[];
      evidence: unknown[];
    };
    scene.objects[0].evidenceIds = ['ref-1'];
    scene.objects[1].evidenceIds = ['ref-1'];
    scene.documentRefs = [{
      evidenceRefId: 'ref-1', caseId: invalid ? 'cp-case-a' : caseId,
      documentId: 'case-c/manual.txt', documentVersion: 2, basisId: 'basis-v2', basisVersion: 2,
      displayLabel: 'Engine manual', processingState: 'accepted', usableAsEvidence: true,
    }];
    scene.evidence = [{
      witnessId: 'wit-1', caseId, evidenceRefId: 'ref-1', documentId: 'case-c/manual.txt',
      documentVersion: 2, basisId: 'basis-v2', basisVersion: 2, page: 3,
    }];
    return new Response(JSON.stringify(scene), { status: 200, headers: { 'Content-Type': 'application/json' } });
  });
  vi.stubGlobal('fetch', spy);
  return spy;
}

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
  sessionStorage.clear();
});

describe('Hangar arrival production composition', () => {
  it('opens unguided from the server, latches dismissal and inspects only on request', async () => {
    stubCaseApi();
    const fetchSpy = vi.mocked(fetch);
    const onOpenCase = vi.fn();
    const onSelectedCaseChange = vi.fn();
    const selection = vi.fn();
    const { walk, scene } = await openHangar({ onOpenCase, onSelectedCaseChange, onSelect: selection });

    const requestsBeforeArrival = fetchSpy.mock.calls.length;
    steps(walk, 'ArrowUp', 16);
    const arrival = screen.getByRole('dialog', { name: 'Arrived at Air Two.' });
    expect(fetchSpy.mock.calls.slice(requestsBeforeArrival).map(([input, init]) => `${init?.method ?? 'GET'} ${String(input)}`))
      .toEqual(['GET /api/v1/cases/cp-case-b/sources']);
    expect(document.activeElement).toBe(arrival);
    expect(arrival.getAttribute('data-hangar-play-arrival')).toBe('cp-case-b');
    expect(within(arrival).getByText(/regional/).textContent).toBe('regional | cp-case-b');
    expect(within(arrival).getByText('Technical reviewer')).toBeTruthy();
    expect(within(arrival).getByText('Scene task owner')).toBeTruthy();
    expect(within(arrival).getByText('Refresh the case before relying on its next action')).toBeTruthy();
    expect(within(arrival).getByText('No mapped evidence for this case.')).toBeTruthy();
    expect(scene().route).toBeNull();
    expect(onOpenCase).not.toHaveBeenCalled();
    expect(onSelectedCaseChange).not.toHaveBeenCalled();
    expect(selection).toHaveBeenCalledExactlyOnceWith('AIR-2');

    fireEvent.keyDown(arrival, { key: 'Escape' });
    expect(document.activeElement).toBe(walk);
    steps(walk, 'ArrowUp', 1);
    steps(walk, 'ArrowDown', 1);
    expect(screen.queryByRole('dialog', { name: 'Arrived at Air Two.' })).toBeNull();
    expect(selection).toHaveBeenCalledTimes(1);
    const requestsBeforeReentry = fetchSpy.mock.calls.length;
    steps(walk, 'ArrowDown', 1);
    steps(walk, 'ArrowUp', 1);
    expect(screen.getByRole('dialog', { name: 'Arrived at Air Two.' })).toBeTruthy();
    expect(fetchSpy.mock.calls.slice(requestsBeforeReentry).map(([input]) => String(input))).toEqual(['/api/v1/cases/cp-case-b/sources']);
    expect(selection).toHaveBeenCalledTimes(2);
    expect(onOpenCase).not.toHaveBeenCalled();
    expect(onSelectedCaseChange).not.toHaveBeenCalled();

    fireEvent.click(screen.getByRole('button', { name: 'Inspect aircraft' }));
    expect(scene().mode).toBe('inspect');
    expect(scene().selectedCaseId).toBe('cp-case-b');
    expect(screen.queryByRole('dialog', { name: 'Arrived at Air Two.' })).toBeNull();
    expect(onSelectedCaseChange).toHaveBeenCalledExactlyOnceWith('cp-case-b');
    expect(onOpenCase).not.toHaveBeenCalled();
    assertReadOnly(fetchSpy);
  });

  it('replaces an arrival with a guide, shows mapped evidence and opens the journey only on click', async () => {
    const fetchSpy = stubMappedEvidence('cp-case-c');
    const onOpenCase = vi.fn();
    const onSelectedCaseChange = vi.fn();
    const { walk, scene } = await openHangar({ onOpenCase, onSelectedCaseChange });
    steps(walk, 'ArrowUp', 16);
    expect(screen.getByRole('dialog', { name: 'Arrived at Air Two.' })).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: 'Open dossiers' }));
    fireEvent.click(screen.getByRole('button', { name: 'Guide me to Air Three' }));
    expect(screen.queryByRole('dialog', { name: 'Arrived at Air Two.' })).toBeNull();
    await waitFor(() => expect((scene().route as Array<{ x: number; z: number }> | null)?.at(-1)).toEqual({ x: 25, z: 18 }));
    expect(onSelectedCaseChange).toHaveBeenCalledExactlyOnceWith('cp-case-c');
    expect(onOpenCase).not.toHaveBeenCalled();

    steps(walk, 'ArrowDown', 12);
    steps(walk, 'ArrowRight', 58);
    const arrival = screen.getByRole('dialog', { name: 'Arrived at Air Three.' });
    expect(scene().route).toBeNull();
    expect(within(arrival).getAllByText('Engine manual (case-c/manual.txt v2, basis-v2 v2)')).toHaveLength(1);
    expect(within(arrival).queryByText('No mapped evidence for this case.')).toBeNull();
    expect(onOpenCase).not.toHaveBeenCalled();
    expect(onSelectedCaseChange).toHaveBeenCalledTimes(1);
    fireEvent.click(within(arrival).getByRole('button', { name: 'Open Air Three journey' }));
    expect(onOpenCase).toHaveBeenCalledExactlyOnceWith('cp-case-c');
    assertReadOnly(fetchSpy);
  });

  it('reports an invalid cross-case evidence mapping without exposing the reference', async () => {
    stubMappedEvidence('cp-case-c', true);
    const { walk } = await openHangar({ onOpenCase: vi.fn(), onSelectedCaseChange: vi.fn() });
    steps(walk, 'ArrowUp', 4);
    steps(walk, 'ArrowRight', 58);
    const arrival = screen.getByRole('dialog', { name: 'Arrived at Air Three.' });
    expect(within(arrival).getByRole('alert').textContent).toBe('Some mapped evidence is unavailable.');
    expect(within(arrival).queryByText(/Engine manual/)).toBeNull();
    expect(within(arrival).queryByText('No mapped evidence for this case.')).toBeNull();
  });

  it('reloads to the entry defaults and clears explicit case selection without writes', async () => {
    stubCaseApi();
    const fetchSpy = vi.mocked(fetch);
    const onSelectedCaseChange = vi.fn();
    const { walk, scene } = await openHangar({ onOpenCase: vi.fn(), onSelectedCaseChange });
    fireEvent.click(screen.getByRole('button', { name: 'Follow avatar: off' }));
    fireEvent.click(screen.getByRole('button', { name: 'Open dossiers' }));
    fireEvent.click(screen.getByRole('button', { name: 'Guide me to Air Two' }));
    steps(walk, 'ArrowUp', 16);
    expect(screen.getByRole('dialog', { name: 'Arrived at Air Two.' })).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: 'Open dossiers' }));
    expect(screen.getByRole('dialog', { name: 'Aircraft dossiers' })).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: 'Reload hangar' }));
    await waitFor(() => expect(screen.getByLabelText('Hangar 3D scene').getAttribute('data-hangar-avatar-position')).toBe('-4,18.5'));
    expect(scene().mode).toBe('working');
    expect(scene().selectedCaseId).toBe('cp-case-a');
    expect(scene().route).toBeNull();
    expect(screen.queryByRole('dialog', { name: /Arrived at/ })).toBeNull();
    expect(screen.queryByRole('dialog', { name: 'Aircraft dossiers' })).toBeNull();
    expect(onSelectedCaseChange.mock.calls).toEqual([['cp-case-b'], [null]]);
    assertReadOnly(fetchSpy);
  });
});
