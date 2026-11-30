import { createElement, useEffect, useLayoutEffect, useMemo, useRef, useState, useSyncExternalStore, type ComponentType, type KeyboardEvent } from 'react';
import { createHangarCameraController } from './cameraController';
import manifest from './sceneManifest.json';
import { createHangarAvatarController, HangarReducedMotion } from './reducedMotion';
import { validateHangarRackAvatarManifest } from './dataRoomAdapter';
import { buildHangarAircraftSceneGroups, disposeHangarSceneGroup } from './sceneBuilder';
import { HangarCanvasAdapter, applyHangarOwnedCamera, createHangarOwnedPerspectiveCamera } from './HangarCanvasAdapter';
import { clampHangarZoom, fitHangarCamera, measureHangarCameraBounds, type HangarCameraPose } from './cameraFit';
import { validateHangarLayout } from './layoutValidator';
import type { HangarCameraMode } from './interactionState';
import type { HangarAvatarMotionSource } from './avatarMotionSource';
import type { ServerSceneSnapshot } from './sceneRefresh';

export const SUPPORTED_HANGAR_CONTRACT_VERSION = 1;
export const SUPPORTED_HANGAR_BROWSERS = ['Chrome', 'Edge'] as const;
export type HangarFallbackReason = 'unsupported_browser' | 'webgl_unavailable' | 'contract_invalid' | 'asset_invalid';
export type WebGl2Probe = { webgl2?: boolean; supported?: boolean } | object | null;
export type HangarEntryOptions = {
  browserSupported?: unknown;
  browserEligibility?: unknown;
  browser?: unknown;
  mode?: 'regular' | 'hangar' | '3d';
  userAgent?: string;
  webgl2?: WebGl2Probe;
  webgl2Probe?: WebGl2Probe;
  probe?: WebGl2Probe;
  contractVersion?: unknown;
};
export type HangarEntryDecision = {
  mode: '3d' | 'fallback';
  fallbackReason: HangarFallbackReason | 'asset_invalid' | null;
  browserSupported: boolean;
  contractValid: boolean;
  loaderCalled: boolean;
  loadedScene?: unknown;
};

export function isHangarBrowserSupported(browser: unknown, userAgent?: string): boolean {
  if (typeof browser === 'boolean') return browser;
  if (browser && typeof browser === 'object') {
    const candidate = browser as { supported?: unknown; eligible?: unknown; browserSupported?: unknown; eligibleBrowser?: unknown; major?: unknown; version?: unknown; name?: unknown };
    if (Object.keys(candidate).length === 0) return false;
    if ((candidate.name === 'Chrome' || candidate.name === 'Edge') && typeof candidate.version === 'number') return candidate.version >= 120;
    if (typeof candidate.supported === 'boolean') return candidate.supported;
    if (typeof candidate.eligibleBrowser === 'boolean') return candidate.eligibleBrowser;
    if (typeof candidate.name === 'string' && candidate.name !== 'Chrome' && candidate.name !== 'Edge') return false;
    if (typeof candidate.major === 'number') return candidate.major >= 120;
    if (typeof candidate.version === 'string' || typeof candidate.version === 'number') return Number(String(candidate.version).split('.')[0]) >= 120;
    if (typeof candidate.eligible === 'boolean') return candidate.eligible;
    if (typeof candidate.browserSupported === 'boolean') return candidate.browserSupported;
    return false;
  }
  const ua = typeof browser === 'string' ? browser : userAgent ?? (typeof navigator !== 'undefined' ? navigator.userAgent : '');
  if (/Firefox|Safari|FxiOS|CriOS|EdgiOS/i.test(ua) && !/EdgA?|Chrome|Chromium/i.test(ua)) return false;
  const match = ua.match(/(?:Chrome|Chromium|Edg(?:e|A|iOS)?|Edg)\/([0-9]+)/i);
  if (!match) return false;
  return Number(match[1]) >= 120;
}

export function probeWebGl2(input?: WebGl2Probe | true | false | unknown): WebGl2Probe | null {
  if (input !== undefined) {
    if (input === true) return { webgl2: true };
    if (typeof input !== 'object' || input === null || Array.isArray(input)) return null;
    const probe = input as { webgl2?: unknown; supported?: unknown };
    if ('webgl2' in probe && probe.webgl2 !== true) return null;
    if ('supported' in probe && probe.supported !== true) return null;
    return ('webgl2' in probe || 'supported' in probe) ? input as WebGl2Probe : null;
  }
  if (typeof document === 'undefined') return null;
  try {
    const canvas = document.createElement('canvas');
    const context = canvas.getContext('webgl2');
    return context ? { webgl2: true } : null;
  } catch { return null; }
}

export function getHangarEntryDecision(options: HangarEntryOptions = {}): HangarEntryDecision {
  const browserSupported = options.browserSupported !== undefined
    ? isHangarBrowserSupported(options.browserSupported)
    : options.browserEligibility !== undefined
      ? isHangarBrowserSupported(options.browserEligibility)
      : options.browser !== undefined
        ? isHangarBrowserSupported(options.browser)
        : isHangarBrowserSupported(options.userAgent);
  const probeInput = options.webgl2Probe !== undefined
    ? options.webgl2Probe
    : options.webgl2 !== undefined
      ? options.webgl2
      : options.probe;
  const hasProbeInput = probeInput !== undefined;
  const probe = hasProbeInput ? probeWebGl2(probeInput) : probeWebGl2();
  const contractValid = options.contractVersion === SUPPORTED_HANGAR_CONTRACT_VERSION;
  let fallbackReason: HangarFallbackReason | null = null;
  if (!contractValid) fallbackReason = 'contract_invalid';
  else if (!validateHangarRackAvatarManifest().valid) fallbackReason = 'asset_invalid';
  else if (!browserSupported) fallbackReason = 'unsupported_browser';
  else if (probe === null) fallbackReason = 'webgl_unavailable';
  return { mode: fallbackReason ? 'fallback' : '3d', fallbackReason, browserSupported, contractValid, loaderCalled: false };
}

export async function selectHangarEntry<T>(options: HangarEntryOptions = {}, lazyLoader?: () => Promise<T> | T): Promise<HangarEntryDecision> {
  const decision = getHangarEntryDecision(options);
  if (decision.mode !== '3d' || !lazyLoader) return decision;
  const loadedScene = await lazyLoader();
  return { ...decision, loaderCalled: true, loadedScene };
}

export function createHangarSceneMotionControllers(targetRadius: number | HangarReducedMotion = 10, motion = new HangarReducedMotion()) {
  const resolvedMotion = targetRadius instanceof HangarReducedMotion ? targetRadius : motion;
  const resolvedTargetRadius = typeof targetRadius === 'number' ? targetRadius : Math.sqrt(2650);
  return {
    motion: resolvedMotion,
    camera: createHangarCameraController(resolvedTargetRadius, resolvedMotion),
    avatar: createHangarAvatarController({ x: manifest.layout.avatarStart.x, z: manifest.layout.avatarStart.z }, resolvedMotion),
  };
}

export type HangarCameraPresetRequest = { preset: 'overview' | 'aircraft'; letter?: 'A' | 'B' | 'C'; requestId: number };
export type HangarSceneProps = {
  mode?: HangarCameraMode;
  /** Changes whenever a non-Walk mode is explicitly selected, including reselection. */
  cameraModeRequest?: number;
  stageSize?: { width: number; height: number };
  selectedCaseId?: string | null;
  selectedObjectId?: string | null;
  onSelect?: (objectId: string) => unknown;
  avatarTarget?: { x: number; z: number } | null;
  /** Publishes the latest interpolated walking pose without requiring a 3D dependency in the caller. */
  avatarMotion?: HangarAvatarMotionSource;
  /** Supplies the current world-space camera-follow target at the avatar's eye level. */
  followPose?: { target: { x: number; y: number; z: number } } | null;
  onCameraAzimuthChange?: (azimuthDegrees: number) => void;
  route?: unknown;
  sceneData?: unknown;
  onCreated?: (state: unknown) => unknown;
  onContextLost?: () => unknown;
  externalRefresh?: boolean;
  refreshReader?: () => Promise<unknown> | unknown;
  snapshot?: ServerSceneSnapshot | null;
};

export async function loadHangarScene(controllers = createHangarSceneMotionControllers()): Promise<ComponentType<HangarSceneProps>> {
  const fiber = await import('@react-three/fiber');
  const { Canvas } = fiber;
  const validation = validateHangarLayout();
  if (!validation.ok) throw new Error('Unable to build a camera for an invalid hangar layout');
  const HangarScene: ComponentType<HangarSceneProps> = function HangarScene(props: HangarSceneProps | null = {}) {
    const { onSelect, avatarTarget, route, sceneData, mode = 'working', selectedCaseId = null, selectedObjectId = null } = props ?? {};
    const stage = props?.stageSize ?? { width: 0, height: 0 };
    const [reduced, setReduced] = useState(controllers.motion.reduced);
    const [orbit, setOrbit] = useState({ azimuth: 0, polar: 0, zoom: 1 });
    const onSelectRef = useRef(onSelect); onSelectRef.current = onSelect;
    const onAzimuthRef = useRef(props?.onCameraAzimuthChange); onAzimuthRef.current = props?.onCameraAzimuthChange;
    const [notifyAzimuth] = useState(() => (azimuth: number) => onAzimuthRef.current?.(azimuth));
    const [ownedCamera] = useState(createHangarOwnedPerspectiveCamera);
    const [canvasInvalidate,setCanvasInvalidate]=useState<(() => unknown)|undefined>();
    const CaptureCanvasInvalidation: ComponentType = function CaptureCanvasInvalidation(){
      const invalidate=fiber.useThree(state=>state.invalidate);
      useEffect(()=>{if(typeof invalidate==='function')setCanvasInvalidate((previous)=>previous===invalidate?previous:invalidate);},[invalidate]);
      return null;
    };
    useEffect(() => controllers.motion.subscribe(setReduced), []);
    const avatarState = useMemo(() => ({
      x: avatarTarget?.x ?? validation.layout.avatarStart.x,
      z: avatarTarget?.z ?? validation.layout.avatarStart.z,
    }), [avatarTarget?.x, avatarTarget?.z]);
    useEffect(() => { controllers.avatar.move(avatarState, 240); }, [avatarState]);
    const avatarMotion = props?.avatarMotion;
    const subscribeHeading = useMemo(() => avatarMotion ? avatarMotion.subscribe : () => () => undefined, [avatarMotion]);
    const avatarHeading = useSyncExternalStore(subscribeHeading, () => avatarMotion?.get().heading ?? null);
    const cameraModeRequest = props?.cameraModeRequest ?? 0;
    const previousCameraRequest = useRef({ mode, request: cameraModeRequest });
    const workingAvatar = useRef(avatarState);
    const cameraRequestChanged = previousCameraRequest.current.mode !== mode || previousCameraRequest.current.request !== cameraModeRequest;
    const reframeWorking = mode === 'working' && cameraRequestChanged;
    const resetOrbit = mode !== 'walk' && cameraRequestChanged;
    const fitAvatar = mode === 'working' ? (reframeWorking ? avatarState : workingAvatar.current) : avatarState;
    const effectiveOrbit = resetOrbit ? { azimuth: 0, polar: 0, zoom: 1 } : orbit;
    useLayoutEffect(() => {
      if (reframeWorking) workingAvatar.current = avatarState;
      previousCameraRequest.current = { mode, request: cameraModeRequest };
      if (resetOrbit) setOrbit({ azimuth: 0, polar: 0, zoom: 1 });
    }, [mode, cameraModeRequest, avatarState, reframeWorking, resetOrbit]);
    const sceneCases = sceneData && typeof sceneData === 'object' && Array.isArray((sceneData as { cases?: unknown }).cases)
      ? (sceneData as { cases: Array<{ caseId?: string }> }).cases
      : validation.layout.aircraft.map(aircraft => ({ caseId: aircraft.caseId }));
    const caseKey = sceneCases.map(entry => entry.caseId ?? '').join(',');
    const sceneView=useMemo(()=>({
      ...(sceneData && typeof sceneData==='object' ? sceneData as object : {}),
      contractVersion:1,
      cases:sceneCases,
      selectedObjectId,
      route:route ?? undefined,
    }),[selectedObjectId,sceneData,route]);
    const sceneGroup=useMemo(()=>buildHangarAircraftSceneGroups(undefined,{cases:sceneCases,selectedObjectId,route:route ?? undefined},id=>onSelectRef.current?.(id)),[selectedObjectId,route,caseKey]);
    useEffect(()=>()=>disposeHangarSceneGroup(sceneGroup),[sceneGroup]);
    const previousFit = useRef<HangarCameraPose | null>(null);
    const fit = useMemo(() => {
      if (!sceneGroup) return previousFit.current;
      const bounds = measureHangarCameraBounds(sceneGroup, validation.layout, fitAvatar, selectedCaseId);
      if (!bounds) return previousFit.current;
      const result = fitHangarCamera(mode, bounds, stage, previousFit.current);
      if (result) previousFit.current = result;
      return result;
    }, [sceneGroup, mode, stage.width, stage.height, fitAvatar, selectedCaseId]);
    const pose = useMemo(() => fit ? {
      target: fit.target,
      radius: clampHangarZoom(fit.radius * effectiveOrbit.zoom, fit),
      azimuthDegrees: ((fit.azimuthDegrees + effectiveOrbit.azimuth) % 360 + 360) % 360,
      polarDegrees: Math.max(15, Math.min(85, fit.polarDegrees + effectiveOrbit.polar)),
    } : null, [fit, effectiveOrbit]);
    const initialized = useRef(false);
    useLayoutEffect(() => {
      if (!pose || stage.width <= 0 || stage.height <= 0) return;
      ownedCamera.aspect = stage.width / stage.height;
      ownedCamera.updateProjectionMatrix();
      if (!initialized.current || reduced) {
        applyHangarOwnedCamera(ownedCamera, pose.radius, pose.azimuthDegrees, pose.polarDegrees, pose.target);
        notifyAzimuth(pose.azimuthDegrees);
        initialized.current = true;
      }
      canvasInvalidate?.();
    }, [ownedCamera, pose, reduced, stage.width, stage.height, canvasInvalidate, notifyAzimuth]);
    const rotate = (azimuth: number, polar: number) => {
      if (!fit) return;
      setOrbit(current => ({
        ...current,
        azimuth: current.azimuth + azimuth,
        polar: Math.max(15 - fit.polarDegrees, Math.min(85 - fit.polarDegrees, current.polar + polar)),
      }));
    };
    const zoom = (factor: number) => {
      if (!fit || !Number.isFinite(factor) || factor <= 0) return;
      setOrbit(current => ({ ...current, zoom: Math.max(0.8, Math.min(1.4, current.zoom * factor)) }));
    };
    const handleCameraKey = (event: KeyboardEvent<HTMLElement>) => {
      if (event.target !== event.currentTarget || event.altKey || event.ctrlKey || event.metaKey) return;
      switch (event.key) {
        case 'ArrowLeft': rotate(-10, 0); break;
        case 'ArrowRight': rotate(10, 0); break;
        case 'ArrowUp': rotate(0, -10); break;
        case 'ArrowDown': rotate(0, 10); break;
        case '+': case '=': zoom(0.9); break;
        case '-': case '_': zoom(1 / 0.9); break;
        default: return;
      }
      event.preventDefault();
    };
    return createElement('div',{className:'hangar-scene','data-hangar-reduced-motion':reduced?'true':'false','data-hangar-camera-duration':String(controllers.motion.getDuration(480)),'data-hangar-camera-position':pose?`${pose.radius},${pose.azimuthDegrees},${pose.polarDegrees}`:'','data-hangar-avatar-target':`${avatarState.x},${avatarState.z}`},
      createElement('section',{className:'hangar-camera','data-hangar-camera-region':true,role:'group','aria-label':'Hangar camera',tabIndex:0,onKeyDown:handleCameraKey},
        createElement('span',null,'Arrow keys orbit; + / - zoom. Drag or use the wheel on the scene.'),
        fit?.status === 'limited' ? createElement('span',{role:'alert'},'Camera framing is limited at this stage size.') : null,
        !fit && stage.width > 0 && stage.height > 0 ? createElement('span',{role:'alert'},'Camera framing is unavailable.') : null,
      ),
      createElement(HangarCanvasAdapter,{externalRefresh:props?.externalRefresh,refreshReader:props?.refreshReader,snapshot:props?.snapshot,camera:ownedCamera,sceneGroup,sceneData:sceneData ?? sceneView,selection:selectedObjectId,avatar:avatarState,avatarHeading,mode,route:route ?? null,invalidate:canvasInvalidate,invalidationCapture:CaptureCanvasInvalidation,target:pose?.target,radius:pose?.radius,reducedMotion:reduced,azimuthDegrees:pose?.azimuthDegrees,polarDegrees:pose?.polarDegrees,onCameraAzimuthChange:notifyAzimuth,onOrbit:(dx,dy)=>rotate(dx * 0.3,dy * 0.3),onZoom:delta=>zoom(Math.exp(Math.max(-10,Math.min(10,delta * 0.001)))),canvasComponent:Canvas,onCreated:props?.onCreated,onContextLost:props?.onContextLost}),
    );
  };
  return HangarScene;
}

export function isNon3dFallbackDecision(decision: HangarEntryDecision): boolean { return decision.mode === 'fallback'; }
export const decideHangarEntry = getHangarEntryDecision;
export const evaluateHangarEntry = getHangarEntryDecision;
export const canEnterHangar3d = (options: HangarEntryOptions = {}) => getHangarEntryDecision(options).mode === '3d';

export const HANGAR_NON_3D_ACTIONS = ['selection', 'status', 'evidence', 'journey', 'review'] as const;
export function getHangarNon3dActions(): readonly string[] { return [...HANGAR_NON_3D_ACTIONS]; }
export const isSupportedBrowser = isHangarBrowserSupported;
export const probeWebGl2Capability = probeWebGl2;
export function checkHangarContractEligibility(contractVersion: unknown): boolean { return contractVersion === SUPPORTED_HANGAR_CONTRACT_VERSION; }
export function getHangarFallbackReason(options: HangarEntryOptions = {}): HangarFallbackReason | null { return getHangarEntryDecision(options).fallbackReason; }
export const HANGAR_3D_ACTIONS = ['selection', 'status', 'evidence', 'journey', 'review'] as const;
