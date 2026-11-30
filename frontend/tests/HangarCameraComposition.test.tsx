import { Children, isValidElement, type PointerEventHandler, type ReactElement, type ReactNode, type WheelEventHandler } from 'react';
import { act, cleanup, fireEvent, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import * as THREE from 'three';
import { fitHangarCamera, measureHangarCameraBounds } from '../src/hangar/cameraFit';
import { raycastHangarSelection } from '../src/hangar/HangarCanvasAdapter';
import { validateHangarLayout } from '../src/hangar/layoutValidator';
import { getHangarCameraRelativeStep } from '../src/hangar/walkController';
import { renderHangarMode, stubCaseApi } from './hangarAppHarness';

type CanvasProps = {
  camera: THREE.PerspectiveCamera;
  children: ReactNode;
  onCreated?: (state: unknown) => void;
  onPointerDown?: PointerEventHandler<HTMLDivElement>;
  onPointerMove?: PointerEventHandler<HTMLDivElement>;
  onPointerUp?: PointerEventHandler<HTMLDivElement>;
  onPointerCancel?: PointerEventHandler<HTMLDivElement>;
  onWheel?: WheelEventHandler<HTMLDivElement>;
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
      const functionalChildren = React.Children.toArray(props.children).filter(child =>
        React.isValidElement(child) && typeof child.type === 'function');
      return React.createElement('div', {
        ref: element,
        'data-testid': 'hangar-canvas',
        onPointerDown: props.onPointerDown,
        onPointerMove: props.onPointerMove,
        onPointerUp: props.onPointerUp,
        onPointerCancel: props.onPointerCancel,
        onWheel: props.onWheel,
      }, functionalChildren);
    },
  };
});

let stage = { width: 1280, height: 720 };
let resize: (() => void) | null = null;

function mountedScene() {
  const props = fiber.props.at(-1);
  expect(props).toBeDefined();
  const primitive = Children.toArray(props!.children).find((child): child is ReactElement<{ object: THREE.Group }> =>
    isValidElement<{ object: THREE.Group }>(child) && child.props.object instanceof THREE.Group);
  expect(primitive).toBeDefined();
  return { camera: props!.camera, group: primitive!.props.object };
}

function fit(mode: 'working' | 'overview' | 'walk' | 'inspect', avatar = { x: -4, z: 18.5 }, selected = 'cp-case-a') {
  const layout = validateHangarLayout();
  if (!layout.ok) throw new Error(layout.reason);
  const bounds = measureHangarCameraBounds(mountedScene().group, layout.layout, avatar, selected);
  if (!bounds) throw new Error('Scene bounds are unavailable');
  const result = fitHangarCamera(mode, bounds, stage, null);
  if (!result) throw new Error('Camera fit is unavailable');
  return result;
}

function expectedPosition(pose: { target: { x: number; y: number; z: number }; radius: number; azimuthDegrees: number; polarDegrees: number }) {
  const azimuth = pose.azimuthDegrees * Math.PI / 180;
  const polar = pose.polarDegrees * Math.PI / 180;
  const horizontal = pose.radius * Math.sin(polar);
  return new THREE.Vector3(
    pose.target.x - horizontal * Math.sin(azimuth),
    pose.target.y + pose.radius * Math.cos(polar),
    pose.target.z + horizontal * Math.cos(azimuth),
  );
}

/** Runs the captured animation frames until camera easing has settled. */
function settleFrames(frames: FrameRequestCallback[]) {
  act(() => {
    for (let index = 0; index < 200 && frames.length; index += 1) frames.shift()!(index * 16);
  });
  expect(frames).toHaveLength(0);
}

async function openHangar(selection = vi.fn()) {
  stubCaseApi();
  renderHangarMode({
    hangarBrowserSupported: true,
    hangarWebGl2Probe: { webgl2: true },
    hangarAircraftSelectionHandler: selection,
  });
  await screen.findByTestId('hangar-canvas');
  await waitFor(() => expect(mountedScene().camera.aspect).toBeCloseTo(stage.width / stage.height));
  return { selection, canvas: screen.getByTestId('hangar-canvas'), walk: screen.getByLabelText('Hangar 3D scene') };
}

describe('Production aircraft asset loading', () => {
  it('renders the authored scene without requesting model files', async () => {
    const onModelRequest = vi.fn();
    stubCaseApi(onModelRequest);
    renderHangarMode({ hangarBrowserSupported: true, hangarWebGl2Probe: { webgl2: true } });
    await screen.findByTestId('hangar-canvas');
    await waitFor(() => {
      expect(mountedScene().group.getObjectByName('AircraftAFuselage')).toBeInstanceOf(THREE.Mesh);
      expect(mountedScene().group.getObjectByName('AircraftCNacelleRight')).toBeInstanceOf(THREE.Mesh);
    });
    expect(onModelRequest).not.toHaveBeenCalled();
  });
});

beforeEach(() => {
  stage = { width: 1280, height: 720 };
  resize = null;
  fiber.props = [];
  fiber.invalidate.mockClear();
  vi.spyOn(HTMLElement.prototype, 'getBoundingClientRect').mockImplementation(() =>
    ({ x: 0, y: 0, top: 0, left: 0, right: stage.width, bottom: stage.height, width: stage.width, height: stage.height, toJSON: () => ({}) }));
  vi.stubGlobal('matchMedia', () => ({ matches: true }));
  vi.stubGlobal('PointerEvent', MouseEvent);
  vi.stubGlobal('ResizeObserver', class implements ResizeObserver {
    constructor(private callback: ResizeObserverCallback) {}
    observe(target: Element) {
      if (target.getAttribute('aria-label') === 'Hangar 3D scene') resize = () => this.callback([], this);
    }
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

describe('Hangar camera production composition', () => {
  it('fits the actual mounted camera and geometry, then refits on stage resize', async () => {
    await openHangar();
    const { camera, group } = mountedScene();
    expect(group.getObjectByName('RackFrame')).toBeTruthy();
    expect(group.getObjectByName('Avatar')).toBeTruthy();
    const initial = fit('working');
    expect(camera.position.distanceTo(expectedPosition(initial))).toBeLessThan(1e-6);
    const direction = new THREE.Vector3();
    camera.getWorldDirection(direction);
    const towardTarget = new THREE.Vector3(initial.target.x, initial.target.y, initial.target.z).sub(camera.position).normalize();
    expect(direction.dot(towardTarget)).toBeGreaterThan(0.999999);

    stage = { width: 390, height: 844 };
    act(() => resize?.());
    const resized = fit('working');
    expect(camera.aspect).toBeCloseTo(390 / 844);
    expect(camera.position.distanceTo(expectedPosition(resized))).toBeLessThan(1e-6);
    expect(fiber.invalidate).toHaveBeenCalled();

    const position = camera.position.clone();
    stage = { width: 0, height: 0 };
    act(() => resize?.());
    expect(camera.aspect).toBeCloseTo(390 / 844);
    expect(camera.position.distanceTo(position)).toBe(0);
  });

  it('uses the measured window-resize fallback when ResizeObserver is unavailable', async () => {
    vi.stubGlobal('ResizeObserver', undefined);
    await openHangar();
    stage = { width: 1440, height: 1100 };
    fireEvent(window, new Event('resize'));
    const { camera } = mountedScene();
    expect(camera.aspect).toBeCloseTo(1440 / 1100);
    expect(camera.position.distanceTo(expectedPosition(fit('working')))).toBeLessThan(1e-6);
  });

  it('switches the owned camera to Overview and each selected aircraft fit', async () => {
    await openHangar();
    const { camera } = mountedScene();
    fireEvent.click(screen.getByRole('button', { name: 'Overview' }));
    expect(camera.position.distanceTo(expectedPosition(fit('overview')))).toBeLessThan(1e-6);
    for (const [name, caseId] of [['Air One', 'cp-case-a'], ['Air Two', 'cp-case-b'], ['Air Three', 'cp-case-c']] as const) {
      fireEvent.click(screen.getByRole('button', { name: `View ${name}` }));
      expect(camera.position.distanceTo(expectedPosition(fit('inspect', { x: -4, z: 18.5 }, caseId)))).toBeLessThan(1e-6);
    }
  });

  it('reapplies the Working and Inspect fits when their controls are selected again', async () => {
    await openHangar();
    const { camera } = mountedScene();
    const controls = screen.getByRole('group', { name: 'Hangar camera' });
    fireEvent.keyDown(controls, { key: 'ArrowLeft' });
    fireEvent.keyDown(controls, { key: '+' });
    fireEvent.click(screen.getByRole('button', { name: 'Working' }));
    expect(camera.position.distanceTo(expectedPosition(fit('working')))).toBeLessThan(1e-6);

    fireEvent.click(screen.getByRole('button', { name: 'View Air One' }));
    fireEvent.keyDown(controls, { key: 'ArrowRight' });
    fireEvent.keyDown(controls, { key: '+' });
    fireEvent.click(screen.getByRole('button', { name: 'View Air One' }));
    expect(camera.position.distanceTo(expectedPosition(fit('inspect')))).toBeLessThan(1e-6);
  });

  it('visibly reports a limited fit without applying an invalid stage size', async () => {
    await openHangar();
    stage = { width: 24, height: 1000 };
    act(() => resize?.());
    expect(fit('working').status).toBe('limited');
    expect(screen.getByRole('alert').textContent).toBe('Camera framing is limited at this stage size.');
  });

  it('uses one fitted mode and keeps the orbit offset when Walk follows the avatar', async () => {
    const { walk } = await openHangar();
    const { camera, group } = mountedScene();
    fireEvent.click(screen.getByRole('button', { name: 'Follow avatar: off' }));
    const walkFit = fit('walk');
    expect(camera.position.distanceTo(expectedPosition(walkFit))).toBeLessThan(1e-6);

    const cameraControls = screen.getByRole('group', { name: 'Hangar camera' });
    fireEvent.keyDown(cameraControls, { key: 'ArrowLeft' });
    const azimuth = (walkFit.azimuthDegrees + 350) % 360;
    const offsetPose = { ...walkFit, azimuthDegrees: azimuth };
    expect(camera.position.distanceTo(expectedPosition(offsetPose))).toBeLessThan(1e-6);
    const before = camera.position.clone();
    const step = getHangarCameraRelativeStep('ArrowUp', azimuth)!;
    fireEvent.keyDown(walk, { key: 'ArrowUp' });
    fireEvent.keyUp(walk, { key: 'ArrowUp' });
    const avatar = group.getObjectByName('Avatar')!;
    expect(avatar.position.x).toBeCloseTo(-4 + step.x, 6);
    expect(avatar.position.z).toBeCloseTo(18.5 + step.z, 6);
    expect(camera.position.x - before.x).toBeCloseTo(step.x, 6);
    expect(camera.position.z - before.z).toBeCloseTo(step.z, 6);
    expect(screen.getByRole('button', { name: 'Follow avatar: on' })).toBeTruthy();

    fireEvent.click(screen.getByRole('button', { name: 'Overview' }));
    expect(screen.getByRole('button', { name: 'Follow avatar: off' })).toBeTruthy();
    expect(camera.position.distanceTo(before)).toBeGreaterThan(1);
  });

  it('carries user controls into Walk, then anchors a fresh Working fit when Follow is disabled', async () => {
    const { walk } = await openHangar();
    const controls = screen.getByRole('group', { name: 'Hangar camera' });
    fireEvent.keyDown(controls, { key: 'ArrowLeft' });
    fireEvent.keyDown(controls, { key: 'ArrowUp' });
    fireEvent.keyDown(controls, { key: '+' });
    fireEvent.click(screen.getByRole('button', { name: 'Follow avatar: off' }));

    const { camera, group } = mountedScene();
    const walkFit = fit('walk');
    const expectedWalk = {
      ...walkFit,
      radius: walkFit.radius * 0.9,
      azimuthDegrees: (walkFit.azimuthDegrees + 350) % 360,
      polarDegrees: walkFit.polarDegrees - 10,
    };
    expect(camera.position.distanceTo(expectedPosition(expectedWalk))).toBeLessThan(1e-6);
    fireEvent.keyDown(walk, { key: 'ArrowUp' });
    fireEvent.keyUp(walk, { key: 'ArrowUp' });
    const avatar = group.getObjectByName('Avatar')!;
    const currentAvatar = { x: avatar.position.x, z: avatar.position.z };

    fireEvent.click(screen.getByRole('button', { name: 'Follow avatar: on' }));
    expect(camera.position.distanceTo(expectedPosition(fit('working', currentAvatar)))).toBeLessThan(1e-6);
    const before = camera.position.clone();
    fireEvent.keyDown(walk, { key: 'ArrowUp' });
    fireEvent.keyUp(walk, { key: 'ArrowUp' });
    expect(camera.position.distanceTo(before)).toBeLessThan(1e-8);
  });

  it.each([true, false])('keeps Working fixed while the avatar walks with reduced motion %s', async (reduced) => {
    const frames: FrameRequestCallback[] = [];
    vi.stubGlobal('matchMedia', () => ({ matches: reduced }));
    vi.stubGlobal('requestAnimationFrame', (callback: FrameRequestCallback) => { frames.push(callback); return frames.length; });
    stage = { width: 836, height: 563 };
    const { walk } = await openHangar();
    const controls = screen.getByRole('group', { name: 'Hangar camera' });
    fireEvent.keyDown(controls, { key: 'ArrowLeft' });
    fireEvent.keyDown(controls, { key: '+' });
    settleFrames(frames);

    const { camera, group } = mountedScene();
    const before = camera.position.clone();
    const direction = camera.getWorldDirection(new THREE.Vector3());
    const targetPose = document.querySelector('[data-hangar-camera-position]')?.getAttribute('data-hangar-camera-position');
    const avatar = group.getObjectByName('Avatar')!;
    const previousAvatar = avatar.position.clone();
    fireEvent.keyDown(walk, { key: 'ArrowUp' });
    fireEvent.keyUp(walk, { key: 'ArrowUp' });
    settleFrames(frames);

    expect(avatar.position.distanceTo(previousAvatar)).toBeGreaterThan(0.49);
    expect(camera.position.distanceTo(before)).toBeLessThan(1e-8);
    expect(camera.getWorldDirection(new THREE.Vector3()).distanceTo(direction)).toBeLessThan(1e-8);
    expect(document.querySelector('[data-hangar-camera-position]')?.getAttribute('data-hangar-camera-position')).toBe(targetPose);

    stage = { width: 996, height: 859 };
    act(() => resize?.());
    settleFrames(frames);
    const resized = fit('working');
    const expected = { ...resized, radius: resized.radius * 0.9, azimuthDegrees: (resized.azimuthDegrees + 350) % 360 };
    expect(camera.aspect).toBeCloseTo(996 / 859);
    expect(camera.position.distanceTo(expectedPosition(expected))).toBeLessThan(1e-6);
  });

  it('keeps Working fixed when an active guide rebuilds the scene after walking', async () => {
    const { walk } = await openHangar();
    fireEvent.click(screen.getByRole('button', { name: 'Open dossiers' }));
    fireEvent.click(screen.getByRole('button', { name: 'Guide me to Air One' }));
    await waitFor(() => expect(mountedScene().group.getObjectByName('GuideLine')).toBeTruthy(), { timeout: 5000 });
    const { camera, group } = mountedScene();
    const before = camera.position.clone();
    const beforeAvatar = group.getObjectByName('Avatar')!.position.clone();
    for (let index = 0; index < 3; index += 1) {
      fireEvent.keyDown(walk, { key: 'ArrowUp' });
      fireEvent.keyUp(walk, { key: 'ArrowUp' });
    }
    await waitFor(() => expect(mountedScene().group).not.toBe(group), { timeout: 5000 });
    expect(mountedScene().group.getObjectByName('Avatar')!.position.distanceTo(beforeAvatar)).toBeGreaterThan(1.49);
    expect(camera.position.distanceTo(before)).toBeLessThan(1e-8);
  }, 15000);

  it.each([
    { width: 836, height: 563 },
    { width: 996, height: 859 },
    { width: 358, height: 474 },
  ].flatMap(size => [true, false].map(reduced => ({ ...size, reduced }))))(
    'restores Overview at $width × $height with reduced motion $reduced',
    async ({ width, height, reduced }) => {
    const frames: FrameRequestCallback[] = [];
    vi.stubGlobal('matchMedia', () => ({ matches: reduced }));
    vi.stubGlobal('requestAnimationFrame', (callback: FrameRequestCallback) => { frames.push(callback); return frames.length; });
    stage = { width, height };
    await openHangar();
    const controls = screen.getByRole('group', { name: 'Hangar camera' });
    fireEvent.keyDown(controls, { key: 'ArrowLeft' });
    fireEvent.keyDown(controls, { key: 'ArrowUp' });
    for (let index = 0; index < 3; index += 1) fireEvent.keyDown(controls, { key: '+' });
    settleFrames(frames);
    fireEvent.click(screen.getByRole('button', { name: 'Overview' }));
    settleFrames(frames);

    const { camera } = mountedScene();
    const overview = fit('overview');
    expect(camera.position.distanceTo(expectedPosition(overview))).toBeLessThan(1e-6);
    const layout = validateHangarLayout();
    if (!layout.ok) throw new Error(layout.reason);
    camera.updateMatrixWorld(true);
    for (const corner of layout.layout.floorPolygon) {
      const point = new THREE.Vector3(corner.x, layout.layout.floorSlab.topY, corner.z).project(camera);
      expect(Math.abs(point.x)).toBeLessThanOrEqual(0.9 + 1e-6);
      expect(Math.abs(point.y)).toBeLessThanOrEqual(0.9 + 1e-6);
      expect(point.z).toBeGreaterThanOrEqual(-1);
      expect(point.z).toBeLessThanOrEqual(1);
    }

    fireEvent.keyDown(controls, { key: '+' });
    settleFrames(frames);
    expect(camera.position.distanceTo(expectedPosition(overview))).toBeGreaterThan(0.01);
    fireEvent.click(screen.getByRole('button', { name: 'Overview' }));
    settleFrames(frames);
    expect(camera.position.distanceTo(expectedPosition(overview))).toBeLessThan(1e-6);
  });

  it('distinguishes clicks from drags and clamps canvas wheel zoom', async () => {
    const { canvas, selection } = await openHangar();
    fireEvent.click(screen.getByRole('button', { name: 'View Air One' }));
    const { camera, group } = mountedScene();
    let point: { x: number; y: number } | null = null;
    for (let y = 80; y < stage.height && !point; y += 20) {
      for (let x = 80; x < stage.width; x += 20) {
        if (raycastHangarSelection(group, camera, x, y, stage.width, stage.height)?.objectId === 'SYN-CP-A-AIR-001'
          && raycastHangarSelection(group, camera, x + 6, y, stage.width, stage.height)?.objectId === 'SYN-CP-A-AIR-001') {
          point = { x, y };
          break;
        }
      }
    }
    expect(point).not.toBeNull();
    const { x, y } = point!;
    const before = camera.position.clone();
    fireEvent.pointerDown(canvas, { button: 0, clientX: x, clientY: y });
    fireEvent.pointerMove(canvas, { clientX: x + 6, clientY: y });
    fireEvent.pointerUp(canvas, { clientX: x + 6, clientY: y });
    expect(selection).toHaveBeenCalledTimes(1);
    expect(selection).toHaveBeenCalledWith('AIR-1');
    expect(camera.position.distanceTo(before)).toBeLessThan(1e-6);

    selection.mockClear();
    fireEvent.pointerDown(canvas, { button: 0, clientX: x, clientY: y });
    fireEvent.pointerMove(canvas, { clientX: x + 7, clientY: y });
    fireEvent.pointerUp(canvas, { clientX: x + 7, clientY: y });
    expect(selection).not.toHaveBeenCalled();
    expect(camera.position.distanceTo(before)).toBeGreaterThan(0.01);
    const afterShortDrag = camera.position.clone();
    fireEvent.pointerDown(canvas, { button: 0, clientX: x, clientY: y });
    fireEvent.pointerMove(canvas, { clientX: x + 40, clientY: y + 1000 });
    fireEvent.pointerUp(canvas, { clientX: x + 40, clientY: y + 1000 });
    expect(camera.position.distanceTo(afterShortDrag)).toBeGreaterThan(0.01);
    const polar = Number(document.querySelector('[data-hangar-camera-position]')?.getAttribute('data-hangar-camera-position')?.split(',')[2]);
    expect(polar).toBe(85);

    const inspect = fit('inspect');
    const target = new THREE.Vector3(inspect.target.x, inspect.target.y, inspect.target.z);
    const zoomIn = new WheelEvent('wheel', { deltaY: -100000, bubbles: true, cancelable: true });
    act(() => { canvas.dispatchEvent(zoomIn); });
    expect(zoomIn.defaultPrevented).toBe(true);
    expect(camera.position.distanceTo(target)).toBeCloseTo(inspect.minRadius, 6);
    const zoomOut = new WheelEvent('wheel', { deltaY: 100000, bubbles: true, cancelable: true });
    act(() => { canvas.dispatchEvent(zoomOut); });
    expect(camera.position.distanceTo(target)).toBeCloseTo(inspect.maxRadius, 6);
  });

  it('keeps Tab, form keys and page scrolling outside the camera controls untouched', async () => {
    await openHangar();
    const controls = screen.getByRole('group', { name: 'Hangar camera' });
    expect(controls.tabIndex).toBe(0);
    expect(controls.textContent).toContain('Arrow keys orbit; + / - zoom.');
    const input = document.createElement('input');
    const button = document.createElement('button');
    controls.appendChild(input);
    controls.appendChild(button);
    const before = mountedScene().camera.position.clone();
    expect(fireEvent.keyDown(controls, { key: 'Tab' })).toBe(true);
    expect(fireEvent.keyDown(input, { key: 'ArrowLeft' })).toBe(true);
    expect(fireEvent.keyDown(button, { key: 'ArrowLeft' })).toBe(true);
    expect(mountedScene().camera.position.distanceTo(before)).toBe(0);
    const outsideWheel = new WheelEvent('wheel', { deltaY: 100, bubbles: true, cancelable: true });
    act(() => { document.body.dispatchEvent(outsideWheel); });
    expect(outsideWheel.defaultPrevented).toBe(false);
    expect(mountedScene().camera.position.distanceTo(before)).toBe(0);
    input.remove();
    button.remove();
  });
});
