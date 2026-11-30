import { createElement } from 'react';

vi.mock('@react-three/fiber', () => ({ Canvas: () => null }));
import { act, cleanup, fireEvent, screen, waitFor, within } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { renderHangarMode, stubCaseApi } from './hangarAppHarness';
import type { HangarSceneProps } from '../src/hangar/entryController';

let sceneProps: HangarSceneProps = {};
const lazyLoader = () => function Scene(props: HangarSceneProps) { sceneProps = props; return createElement('canvas', { 'aria-label': '3D hangar scene' }); };

async function renderPlayableHangar(selection = vi.fn()) {
  stubCaseApi();
  renderHangarMode({ hangarContractVersion: 1, hangarBrowserSupported: true, hangarWebGl2Probe: { webgl2: true }, hangarLazyLoader: lazyLoader, hangarAircraftSelectionHandler: selection, onOpenCase: vi.fn() });
  await screen.findByRole('button', { name: 'Refresh Hangar scene' }, { timeout: 5000 });
  return screen.getByLabelText('Hangar 3D scene');
}

// A tap is a key press and release; holding a key walks continuously and is covered separately.
function press(stage: HTMLElement, key: string, times = 1) {
  for (let i = 0; i < times; i++) act(() => { fireEvent.keyDown(stage, { key }); fireEvent.keyUp(stage, { key }); });
}

afterEach(() => { cleanup(); vi.unstubAllGlobals(); sceneProps = {}; });

describe('Hangar play', () => {
  it.each([['presenter', true], ['technical-reviewer', false]])('gates the blocked-run reset to the server-authorised presenter (%s)', async (role, permitted) => {
    stubCaseApi(undefined, (caseId, scene) => {
      if (caseId !== 'cp-case-c') return;
      scene.case.permission = permitted;
      scene.canResetBlockedVariant = permitted;
      scene.allowedActions = permitted ? ['resetBlockedVariant'] : [];
    });
    renderHangarMode({
      session: { id: role, displayName: role, role, csrfToken: 'token', caseScopes: ['cp-case-c'] },
      hangarContractVersion: 1, hangarBrowserSupported: true, hangarWebGl2Probe: { webgl2: true }, hangarLazyLoader: lazyLoader,
    });
    await screen.findByRole('button', { name: 'Refresh Hangar scene' }, { timeout: 5000 });
    const caseC = document.querySelector('[data-hangar-case="cp-case-c"]') as HTMLElement;
    fireEvent.click(within(caseC).getByRole('button', { name: /Select/ }));
    if (permitted) expect(await screen.findByRole('button', { name: 'Reset blocked variant' })).toBeTruthy();
    else expect(screen.queryByRole('button', { name: 'Reset blocked variant' })).toBeNull();
  });

  it('keeps scenario context out of normal hangar UI and switches guided journeys when selecting aircraft', async () => {
    await renderPlayableHangar();
    expect(screen.queryByLabelText('Synthetic scenario context')).toBeNull();
    const caseB = document.querySelector('[data-hangar-case="cp-case-b"]') as HTMLElement;
    fireEvent.click(within(caseB).getByRole('button', { name: /Select/ }));
    expect(screen.getByRole('region', { name: 'Case B guided journey' })).toBeTruthy();
    expect(screen.queryByRole('region', { name: 'Case A guided journey' })).toBeNull();
    expect(caseB.textContent).toContain('Next: Refresh the case before relying on its next action');
    const caseC = document.querySelector('[data-hangar-case="cp-case-c"]') as HTMLElement;
    fireEvent.click(within(caseC).getByRole('button', { name: /Select/ }));
    expect(screen.getByRole('region', { name: 'Case C guided journey' })).toBeTruthy();
  });

  it('walks the avatar in the scene with arrow keys, key repeats included, and the camera follows it', async () => {
    const stage = await renderPlayableHangar();
    expect(stage.tabIndex).toBe(0);
    await waitFor(() => expect(document.activeElement).toBe(stage));
    expect(sceneProps.avatarTarget).toEqual({ x: -4, z: 18.5 });
    expect(sceneProps.mode).toBe('working');
    fireEvent.click(screen.getByRole('button', { name: 'Follow avatar: off' }));
    expect(sceneProps.mode).toBe('walk');

    press(stage, 'ArrowUp');
    act(() => { fireEvent.keyDown(stage, { key: 'ArrowUp', repeat: true }); });
    expect(sceneProps.avatarTarget).toEqual({ x: -4, z: 17.5 });
    expect(sceneProps.mode).toBe('walk');

    press(stage, 'w');
    fireEvent.keyDown(screen.getByRole('button', { name: 'Refresh Hangar scene' }), { key: 'ArrowUp' });
    expect(sceneProps.avatarTarget).toEqual({ x: -4, z: 17.5 });

    fireEvent.click(within(screen.getByRole('group', { name: 'Hangar view modes' })).getByRole('button', { name: 'Overview' }));
    expect(sceneProps.mode).toBe('overview');
    expect(screen.getByRole('button', { name: 'Follow avatar: off' })).toBeTruthy();
  });

  it('walks continuously while an arrow key is held, ignores OS repeats, and commits the position on release', async () => {
    const callbacks: FrameRequestCallback[] = [];
    let now = 1000;
    vi.spyOn(performance, 'now').mockImplementation(() => now);
    vi.stubGlobal('requestAnimationFrame', (callback: FrameRequestCallback) => { callbacks.push(callback); return callbacks.length; });
    vi.stubGlobal('cancelAnimationFrame', () => undefined);
    const runFrames = (count: number) => { for (let i = 0; i < count; i++) { now += 16; const callback = callbacks.shift(); if (callback) act(() => { callback(now); }); } };
    try {
      const stage = await renderPlayableHangar();
      const motion = sceneProps.avatarMotion!;
      act(() => { fireEvent.keyDown(stage, { key: 'ArrowUp' }); });
      // The press itself is still one 0.5 step, and the avatar turns to face away from the camera.
      expect(sceneProps.avatarTarget).toEqual({ x: -4, z: 18 });
      expect(motion.get().heading).toBeCloseTo(Math.PI, 9);

      runFrames(8);
      expect(motion.get().z).toBeLessThan(18);
      runFrames(40);
      const held = motion.get().z;
      expect(held).toBeLessThan(18.5);
      act(() => { fireEvent.keyDown(stage, { key: 'ArrowUp', repeat: true }); });
      expect(motion.get().z).toBe(held);

      act(() => { fireEvent.keyDown(stage, { key: 'ArrowLeft' }); });
      runFrames(20);
      expect(motion.get().heading).toBeCloseTo(-3 * Math.PI / 4, 9);

      act(() => { fireEvent.keyUp(stage, { key: 'ArrowUp' }); fireEvent.keyUp(stage, { key: 'ArrowLeft' }); });
      runFrames(5);
      expect(callbacks).toHaveLength(0);
      const final = motion.get();
      expect(sceneProps.avatarTarget).toEqual({ x: final.x, z: final.z });
      expect(sceneProps.followPose?.target).toEqual({ x: final.x, y: 1, z: final.z });
    } finally { vi.restoreAllMocks(); }
  });

  it('opens the dossiers at the data rack, guides to the chosen aircraft and selects it on arrival', async () => {
    const selection = vi.fn();
    const stage = await renderPlayableHangar(selection);
    expect(screen.queryByRole('dialog', { name: 'Aircraft dossiers' })).toBeNull();
    press(stage, 'ArrowRight', 5);
    expect(sceneProps.avatarTarget).toEqual({ x: -1.5, z: 18.5 });

    const dialog = screen.getByRole('dialog', { name: 'Aircraft dossiers' });
    const guideButtons = within(dialog).getAllByRole('button', { name: /^Guide me to / });
    expect(guideButtons.map(button => button.textContent)).toEqual(['Guide me to Air One', 'Guide me to Air Two', 'Guide me to Air Three']);
    expect(document.activeElement).toBe(guideButtons[0]);
    fireEvent.keyDown(guideButtons[0], { key: 'ArrowDown' });
    expect(document.activeElement).toBe(guideButtons[1]);
    fireEvent.click(guideButtons[1]);

    expect(screen.queryByRole('dialog', { name: 'Aircraft dossiers' })).toBeNull();
    await waitFor(() => expect((sceneProps.route as Array<{ x: number; z: number }> | null)?.at(-1)).toEqual({ x: -4, z: 9 }));
    expect(selection).not.toHaveBeenCalled();

    press(stage, 'ArrowLeft', 5);
    press(stage, 'ArrowUp', 16);

    expect(sceneProps.route).toBeNull();
    expect(document.querySelector('[data-hangar-play-arrival="cp-case-b"]')?.textContent).toContain('Arrived at Air Two.');
    expect(document.querySelector('[data-hangar-play-live]')?.textContent).toBe('Arrived at Air Two.');
    expect(screen.getByRole('button', { name: 'Open Air Two journey' })).toBeTruthy();
    expect(sceneProps.selectedObjectId).toBe('SYN-CP-B-AIR-001');
    expect(selection).toHaveBeenCalledWith('AIR-2');
  });

  it('closes the dossiers with Escape and reopens them with E only inside the rack zone', async () => {
    const stage = await renderPlayableHangar();
    press(stage, 'e');
    expect(screen.queryByRole('dialog', { name: 'Aircraft dossiers' })).toBeNull();
    press(stage, 'ArrowRight', 5);
    fireEvent.keyDown(screen.getByRole('dialog', { name: 'Aircraft dossiers' }), { key: 'Escape' });
    expect(screen.queryByRole('dialog', { name: 'Aircraft dossiers' })).toBeNull();
    expect(document.activeElement).toBe(stage);
    press(stage, 'e');
    expect(screen.getByRole('dialog', { name: 'Aircraft dossiers' })).toBeTruthy();
  });
});
