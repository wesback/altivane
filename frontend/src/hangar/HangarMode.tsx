import { useEffect, useMemo, useReducer, useRef, useState, type ComponentType, type KeyboardEvent as ReactKeyboardEvent, type ReactNode } from 'react';
import HangarLocalDiagnostics from './localDiagnostics';
// Type-only: the entry controller (and three.js behind it) is imported lazily in enterHangar.
import type { HangarSceneProps } from './entryController';
import { validateHangarSceneEnvelope } from './sceneProjection';
import { canAdmitHangarCommands, refreshHangarScene, snapshotFromServer, type ServerSceneSnapshot } from './sceneRefresh';
import HangarSemanticControls from './semanticControls';
import HangarSelectionEvidence, { resolveHangarSelection } from './selectionPanel';
import HangarGuidedJourney from './guidedJourney';
import HangarCaseReset from './caseReset';
import HangarErrorBoundary from './errorBoundary';
import hangarManifest from './sceneManifest.json';
import { refreshHangarSourceSummary, SOURCE_UNAVAILABLE_TEXT, type HangarSourceSummaryEntry } from './sourceSummary';
import { advanceHangarPlayRoute, createHangarPlayLayout, isInHangarRackZone, planHangarPlayRoute } from './hangarPlay';
import { createHangarInteractionState, hangarInteractionReducer, type HangarCameraMode, type HangarDossierOrigin, type HangarInteractionAction, type HangarInteractionCase } from './interactionState';
import { validateHangarLayout } from './layoutValidator';
import { getHangarRouteLiveDirection } from './routePlanner';
import { createHangarAvatarMotionSource, HANGAR_AVATAR_START_HEADING, hangarHeadingOf } from './avatarMotionSource';
import { getHangarCameraRelativeStep } from './walkController';
import HangarNon3dDataRoom from './non3dDataRoom';
import { aircraftFor, STEPS, waitingOn } from '../journey/model';
import type { FleetEntry } from '../journey/useFleet';
import './hangarMode.css';

export type HangarEntryAppProps = {
  hangarContractVersion?: unknown;
  hangarBrowserSupported?: unknown;
  hangarWebGl2Probe?: unknown;
  hangarLazyLoader?: () => unknown | Promise<unknown>;
  hangarMonotonicClock?: () => number;
  hangarAircraftSelectionHandler?: (aircraftId: string) => unknown;
  hangarClientSnapshot?: unknown;
};

export type HangarModeSession = { id: string; displayName: string; role: string; csrfToken: string; caseScopes: string[] };

export type HangarModeProps = HangarEntryAppProps & {
  session: HangarModeSession;
  onExit?: () => void;
  onOpenCase?: (caseId: string) => void;
  /** Current board projections; absent or conflicting revisions are shown as unavailable. */
  fleetEntries?: readonly FleetEntry[];
  onRefreshFleet?: () => Promise<boolean>;
  /** Publishes user-selected cases only, never the default scene selection or camera proximity. */
  onSelectedCaseChange?: (caseId: string | null) => void;
  registerHangarRefresh?: (refresh: (() => Promise<boolean>) | null) => void;
};

type HangarView = 'loading' | '3d' | 'fallback' | 'contract-error';
type HangarFallbackReason = 'unsupported_browser' | 'webgl_unavailable' | 'asset_invalid' | 'asset_load_failed' | 'render_failed' | 'contract_invalid' | 'refresh_failed' | null;
type HangarDiagnostics = { sceneLoadDurationMs: number | null; webgl2Available: boolean; browserSupported: boolean; fallbackReason: HangarFallbackReason };
type HangarMotionControllers = {
  motion: { enable: () => boolean; disable: () => boolean; clearOverride: () => null; reduced: boolean };
  camera: { overview: () => unknown };
  avatar: { move: (target: { x: number; z: number }, duration?: number) => unknown };
};
type CaseTone = 'done' | 'human' | 'unknown';
type Letter = 'A' | 'B' | 'C';

const HANGAR_PLAY_LAYOUT = validateHangarLayout(hangarManifest).ok ? createHangarPlayLayout(hangarManifest) : null;
const HANGAR_ROUTE_REPLAN_MS = 150;
const HANGAR_CONTINUOUS_WALK_SPEED = 2.5;
const NON_3D_ACTION_TARGETS = {
  selection: 'non-3d-data-room-heading',
  status: 'hangar-case-status-heading',
  evidence: 'non-3d-data-room-heading',
  journey: 'hangar-case-status-heading',
  review: 'hangar-case-status-heading',
} as const;
const NON_3D_ACTION_MESSAGES = {
  selection: 'Case selected.',
  status: 'Case status selected.',
  evidence: 'Case evidence selected.',
  journey: 'Case journey selected.',
  review: 'Technical review selected.',
} as const;

const isRecord = (value: unknown): value is Record<string, unknown> => typeof value === 'object' && value !== null && !Array.isArray(value);
const letterOf = (caseOrObjectId: string): Letter | null => {
  const fromCase = /^cp-case-([abc])$/.exec(caseOrObjectId)?.[1];
  if (fromCase) return fromCase.toUpperCase() as Letter;
  const fromObject = /^SYN-CP-([ABC])-/.exec(caseOrObjectId)?.[1];
  return (fromObject as Letter | undefined) ?? null;
};
const nowFrom = (clock?: () => number) => clock ? clock() : (typeof performance !== 'undefined' && typeof performance.now === 'function' ? performance.now() : Date.now());

/** Uses the board's live gate only when it matches the current case-scoped scene revision. */
export function describeHangarCaseStatus(envelope: unknown, entry: FleetEntry | undefined, stale = false): { tone: CaseTone; text: string } {
  const caseView = isRecord(envelope) && isRecord(envelope.case) ? envelope.case : null;
  const sceneStatus = caseView && isRecord(caseView.status) ? caseView.status : null;
  if (stale || !entry || !caseView || caseView.caseId !== entry.record.caseId
    || caseView.caseRevision !== entry.record.revision || entry.progress.caseId !== entry.record.caseId
    || entry.progress.revision !== entry.record.revision
    || (entry.progress.decisionStatusKnown && (!sceneStatus
      || sceneStatus.acceptance !== entry.progress.technical || sceneStatus.finance !== entry.progress.finance
      || sceneStatus.legal !== entry.progress.legal))
    || (!entry.progress.released && (entry.historyUnavailable || (!entry.progress.decisionStatusKnown && entry.progress.stepIndex >= 2)))) {
    return { tone: 'unknown', text: 'Current case status unavailable; refresh the case' };
  }
  const wait = waitingOn(entry.progress);
  return { tone: entry.progress.released || entry.progress.stepIndex === STEPS.length - 1 && !entry.progress.blocked ? 'done' : wait.actor === 'human' ? 'human' : 'unknown', text: wait.label };
}

function nextActionText(status: { tone: CaseTone; text: string }): string {
  if (status.text.startsWith('Current case status unavailable')) return 'Refresh the case before relying on its next action';
  if (status.text === 'Release recorded') return 'Open the journey to review the recorded release';
  return `Open the journey: ${status.text}`;
}

export default function HangarMode({
  session,
  onExit,
  onOpenCase,
  fleetEntries = [],
  onRefreshFleet,
  onSelectedCaseChange,
  registerHangarRefresh,
  hangarContractVersion: contractVersionProp,
  hangarBrowserSupported,
  hangarWebGl2Probe,
  hangarLazyLoader,
  hangarMonotonicClock,
  hangarAircraftSelectionHandler,
  hangarClientSnapshot,
}: HangarModeProps) {
  const [hangarView, setHangarView] = useState<HangarView>('loading');
  const [hangarFallback, setHangarFallback] = useState<HangarFallbackReason>(null);
  const [hangarContractVersion] = useState<unknown>(contractVersionProp === undefined ? 1 : contractVersionProp);
  const [hangarSceneLoaded, setHangarSceneLoaded] = useState(false);
  const [hangarEntries, setHangarEntries] = useState<HangarSourceSummaryEntry[]>([]);
  const [summaryLoadingCaseIds, setSummaryLoadingCaseIds] = useState<ReadonlySet<string>>(() => new Set());
  const scopedSourceCases = useRef<HangarSourceSummaryEntry[]>([]);
  const summaryRequestVersions = useRef(new Map<string, number>());
  const [hangarSnapshot, setHangarSnapshot] = useState<ServerSceneSnapshot | null>(null);
  const [hangarCaseSnapshots, setHangarCaseSnapshots] = useState<Record<string, ServerSceneSnapshot>>({});
  const [hangarSceneEnvelopes, setHangarSceneEnvelopes] = useState<Record<string, unknown>>({});
  const [interaction, dispatchInteraction] = useReducer(
    hangarInteractionReducer,
    HANGAR_PLAY_LAYOUT,
    createHangarInteractionState,
  );
  const [avatarMotion] = useState(() => createHangarAvatarMotionSource(
    HANGAR_PLAY_LAYOUT?.start ?? { x: 0, z: 0 },
    HANGAR_AVATAR_START_HEADING,
  ));
  const hangarSelectedCaseId = interaction.selectedCaseId;
  const hangarSelectedObjectId = interaction.selectedObjectId;
  const interactionRef = useRef(interaction);
  interactionRef.current = interaction;
  function applyInteraction(action: HangarInteractionAction) {
    const current = interactionRef.current;
    const next = hangarInteractionReducer(current, action);
    if (next !== current) {
      interactionRef.current = next;
      const dx = next.avatar.x - current.avatar.x;
      const dz = next.avatar.z - current.avatar.z;
      if (dx !== 0 || dz !== 0) avatarMotion.set(next.avatar, hangarHeadingOf(dx, dz));
      dispatchInteraction(action);
    }
    return next;
  }
  const explicitCase = useRef<string | null>(null);
  function selectHangarCase(caseId: string, objectId?: string) {
    if (!hangarEntries.some(entry => entry.caseId === caseId)) return;
    const selected = applyInteraction(objectId ? { type: 'selectObject', caseId, objectId } : { type: 'selectFleet', caseId });
    if (selected.selectedCaseId !== caseId || (objectId && selected.selectedObjectId !== objectId)) return;
    const admitted = session.caseScopes.includes(caseId) ? caseId : null;
    explicitCase.current = admitted;
    onSelectedCaseChange?.(admitted);
    void refreshHangarSummaries([caseId]);
  }
  const hangarSnapshotRef = useRef<ServerSceneSnapshot | null>(null);
  const hangarCaseSnapshotsRef = useRef<Record<string, ServerSceneSnapshot>>({});
  const hangarRefreshQueue = useRef<Promise<void>>(Promise.resolve());
  const [hangarStale, setHangarStale] = useState(false);
  const HangarSceneRef = useRef<ComponentType<HangarSceneProps> | null>(null);
  const [hangarActionMessage, setHangarActionMessage] = useState('');
  const hangarMotion = useRef<HangarMotionControllers | null>(null);
  const [hangarReducedMotion, setHangarReducedMotion] = useState(false);
  const hangarFollowEnabled = interaction.mode === 'walk';
  const [hangarDiagnostics, setHangarDiagnostics] = useState<HangarDiagnostics>({ sceneLoadDurationMs: null, webgl2Available: false, browserSupported: false, fallbackReason: null });
  const hangarEntryStartedAt = useRef<number | null>(null);
  const hangarContextLostRef = useRef(false);
  const hangarEntryToken = useRef(0);
  const hangarEnteredRef = useRef(false);
  const [hangarRenderFailed, setHangarRenderFailed] = useState(false);
  const [cameraModeRequest, setCameraModeRequest] = useState(0);
  // In-scene play state: the avatar walks the manifest layout; route and avatar stay in the client (DD-020).
  const hangarStageRef = useRef<HTMLDivElement | null>(null);
  const playAvatar = interaction.avatar;
  const cameraAzimuth = useRef(0);
  const heldWalkKeys = useRef(new Set<string>());
  const walkFrame = useRef<number | null>(null);
  const lastWalkFrameAt = useRef<number | null>(null);
  const [stageSize, setStageSize] = useState({ width: 0, height: 0 });
  const playFollowPose = useMemo(() => ({
    target: { x: playAvatar.x, y: 1, z: playAvatar.z },
  }), [playAvatar.x, playAvatar.z]);
  const playGuideCaseId = interaction.guideCaseId;
  const [playRoute, setPlayRoute] = useState<Array<{ x: number; z: number }> | null>(null);
  const [playLive, setPlayLive] = useState('');
  const playDossiersOpen = interaction.dossiersOpen;
  const playArrivedCaseId = interaction.arrivedCaseId;
  const playLastPlan = useRef(0);
  const playDossierButtons = useRef<Array<HTMLButtonElement | null>>([]);
  const dossierRef = useRef<HTMLDivElement | null>(null);
  const dossierReturnFocus = useRef<HTMLElement | null>(null);
  const arrivalRef = useRef<HTMLElement | null>(null);

  function chooseCameraMode(mode: HangarCameraMode) {
    if (mode !== 'walk') setCameraModeRequest(request => request + 1);
    applyInteraction({ type: 'setMode', mode });
  }

  function requestCamera(preset: 'overview' | 'aircraft') {
    chooseCameraMode(preset === 'overview' ? 'overview' : 'inspect');
  }

  function handleHangarContextLost() {
    if (hangarContextLostRef.current) return;
    hangarContextLostRef.current = true;
    setHangarView('fallback');
    setHangarFallback('render_failed');
    setHangarSceneLoaded(false);
    HangarSceneRef.current = null;
    setHangarDiagnostics(current => ({ ...current, sceneLoadDurationMs: null, fallbackReason: 'render_failed' }));
  }

  function handleHangarRenderError() {
    setHangarRenderFailed(true);
    setHangarDiagnostics(current => ({ ...current, sceneLoadDurationMs: null, fallbackReason: 'render_failed' }));
  }

  function handleHangarCanvasCreated(state: any) {
    if (hangarContextLostRef.current) return;
    const element = state?.gl?.domElement ?? state?.canvas;
    if (element && typeof element.addEventListener === 'function') {
      element.addEventListener('webglcontextlost', handleHangarContextLost, { once: true });
    }
    const endedAt = nowFrom(hangarMonotonicClock);
    const startedAt = hangarEntryStartedAt.current;
    if (startedAt !== null) setHangarDiagnostics(current => ({ ...current, sceneLoadDurationMs: Math.max(0, Math.round(endedAt - startedAt)), fallbackReason: null }));
  }

  const sharedHangarAircraftSelectionHandler = (caseId: string) => {
    if (hangarSnapshot && !canAdmitHangarCommands(hangarSnapshot)) return;
    const letter = letterOf(caseId);
    if (!letter || !hangarEntries.some(entry => entry.caseId === caseId)) return;
    hangarAircraftSelectionHandler?.(`AIR-${letter.charCodeAt(0) - 64}`);
  };

  const handleSceneSelect = (objectId: string) => {
    if (objectId === 'rack') {
      openDossiers('rack-click');
      return;
    }
    const letter = letterOf(objectId);
    const caseId = letter ? `cp-case-${letter.toLowerCase()}` : null;
    if (!caseId || !interactionRef.current.cases.some(entry => entry.caseId === caseId && entry.objectIds.includes(objectId))) return;
    selectHangarCase(caseId, objectId);
    if (objectId.endsWith('-AIR-001')) requestCamera('aircraft');
    sharedHangarAircraftSelectionHandler(caseId);
  };

  const handleDataRoomConfirm = (caseId: string) => {
    if (!hangarEntries.some(entry => entry.caseId === caseId)) return;
    selectHangarCase(caseId);
    sharedHangarAircraftSelectionHandler(caseId);
    openDossiers('non3d');
  };

  function setHangarMotionOverride(enabled: boolean) {
    const controllers = hangarMotion.current;
    if (!controllers) return;
    if (enabled) controllers.motion.enable(); else controllers.motion.disable();
    setHangarReducedMotion(controllers.motion.reduced);
  }

  function clearHangarMotionOverride() {
    const controllers = hangarMotion.current;
    if (!controllers) return;
    controllers.motion.clearOverride();
    setHangarReducedMotion(controllers.motion.reduced);
  }

  function toggleFollowCamera() {
    const enabled = interactionRef.current.mode !== 'walk';
    applyInteraction({ type: 'setFollow', enabled });
  }

  function runNon3dAction(action: keyof typeof NON_3D_ACTION_TARGETS) {
    const target = document.getElementById(NON_3D_ACTION_TARGETS[action]);
    if (target && !target.hasAttribute('tabindex')) target.setAttribute('tabindex', '-1');
    target?.focus();
    if (typeof target?.scrollIntoView === 'function') target.scrollIntoView();
    setHangarActionMessage(NON_3D_ACTION_MESSAGES[action]);
  }

  async function refreshHangarSummaries(caseIds?: readonly string[]) {
    const entryToken = hangarEntryToken.current;
    const requested = caseIds ? new Set(caseIds) : null;
    const cases = scopedSourceCases.current.filter(entry => !requested || requested.has(entry.caseId));
    if (!cases.length) return;
    const requests = cases.map(entry => {
      const version = (summaryRequestVersions.current.get(entry.caseId) ?? 0) + 1;
      summaryRequestVersions.current.set(entry.caseId, version);
      return { entry, version };
    });
    setSummaryLoadingCaseIds(previous => {
      const next = new Set(previous);
      for (const { entry } of requests) next.add(entry.caseId);
      return next;
    });
    await Promise.all(requests.map(async ({ entry, version }) => {
      const [summary] = await refreshHangarSourceSummary([entry], [entry.caseId], async caseId => {
        const response = await fetch(`/api/v1/cases/${encodeURIComponent(caseId)}/sources`);
        if (!response.ok) throw new Error(`Source summary request failed: ${response.status}`);
        return response.json();
      });
      const current = () => entryToken === hangarEntryToken.current && summaryRequestVersions.current.get(entry.caseId) === version;
      if (!current()) return;
      if (!summary) console.error('Unable to project the listed source summary.', entry.caseId);
      const nextSummary = summary ?? { ...entry, unavailable: true, sources: null };
      setHangarEntries(previous => current() ? previous.map(item => item.caseId === entry.caseId ? nextSummary : item) : previous);
      setSummaryLoadingCaseIds(previous => {
        if (!current()) return previous;
        const next = new Set(previous);
        next.delete(entry.caseId);
        return next;
      });
    }));
  }

  function refreshHangarSnapshot() {
    let succeeded = false;
    const entryToken = hangarEntryToken.current;
    const summaries = refreshHangarSummaries();
    const fleetRefresh = onRefreshFleet?.();
    hangarRefreshQueue.current = hangarRefreshQueue.current.then(async () => {
      if (entryToken !== hangarEntryToken.current) return;
      setHangarStale(false);
      try {
        const cases = hangarEntries;
        const nextCaseSnapshots = { ...hangarCaseSnapshotsRef.current };
        const nextSceneEnvelopes = { ...hangarSceneEnvelopes };
        let nextSnapshot = hangarSnapshotRef.current;
        for (const entry of cases) {
          const response = await fetch(`/api/v1/cases/${encodeURIComponent(entry.caseId)}/scene`);
          if (!response.ok) throw new Error('refresh_failed');
          const envelope = await response.json();
          const envelopeCase = isRecord(envelope) ? envelope.case : null;
          const envelopeCaseId = isRecord(envelopeCase) ? envelopeCase.caseId : null;
          if (envelopeCaseId !== entry.caseId) throw new Error('refresh_failed');
          const result = await refreshHangarScene(() => envelope, nextCaseSnapshots[entry.caseId] ?? hangarSnapshotRef.current);
          if (!result.valid || !result.snapshot) {
            if (result.stale && (result.error === 'Stale scene revision' || result.error === 'Changed content at retained scene revision')) {
              throw new Error(result.error);
            }
            throw new Error('refresh_failed');
          }
          nextCaseSnapshots[entry.caseId] = result.snapshot;
          nextSceneEnvelopes[entry.caseId] = envelope;
          if (!nextSnapshot?.revision || (result.snapshot.revision ?? -1) >= (nextSnapshot.revision ?? -1)) nextSnapshot = result.snapshot;
        }
        if (!cases.length) throw new Error('refresh_failed');
        if (entryToken !== hangarEntryToken.current) return;
        const recoveredCaseSnapshots = Object.fromEntries(Object.entries(nextCaseSnapshots).map(([caseId, snapshot]) => [caseId, { ...snapshot, current: true, fallbackReason: null }]));
        const recoveredSnapshot = Object.values(recoveredCaseSnapshots).reduce<ServerSceneSnapshot | null>((highest, snapshot) => !highest || (snapshot.revision ?? -1) > (highest.revision ?? -1) ? snapshot : highest, nextSnapshot);
        hangarCaseSnapshotsRef.current = recoveredCaseSnapshots;
        hangarSnapshotRef.current = recoveredSnapshot;
        setHangarSceneEnvelopes(nextSceneEnvelopes);
        setHangarCaseSnapshots(recoveredCaseSnapshots);
        setHangarSnapshot(recoveredSnapshot);
        setHangarStale(false);
        if (HANGAR_PLAY_LAYOUT && HangarSceneRef.current) {
          setHangarFallback(null);
          setHangarView('3d');
          setHangarSceneLoaded(true);
        } else if (!HANGAR_PLAY_LAYOUT) {
          setHangarFallback('asset_invalid');
          setHangarDiagnostics(current => ({ ...current, sceneLoadDurationMs: null, fallbackReason: 'asset_invalid' }));
        }
        succeeded = true;
      } catch (error) {
        if (entryToken !== hangarEntryToken.current) return;
        const staleCases: Record<string, ServerSceneSnapshot> = Object.fromEntries(Object.entries(hangarCaseSnapshotsRef.current).map(([caseId, snapshot]) => [caseId, { ...snapshot, current: false, fallbackReason: 'refresh_failed' as const }]));
        await refreshHangarScene(() => { throw new Error('refresh_failed'); }, hangarSnapshotRef.current);
        const retained = Object.values(staleCases).reduce<ServerSceneSnapshot | null>((highest, snapshot) => !highest || (snapshot.revision ?? -1) >= (highest.revision ?? -1) ? snapshot : highest, hangarSnapshotRef.current);
        const retainedStale = retained ? { ...retained, current: false, fallbackReason: 'refresh_failed' as const } : null;
        hangarCaseSnapshotsRef.current = staleCases;
        hangarSnapshotRef.current = retainedStale;
        setHangarCaseSnapshots(staleCases);
        setHangarSnapshot(retainedStale);
        setHangarStale(true);
        const staleRevisionError = error instanceof Error && (error.message === 'Stale scene revision' || error.message === 'Changed content at retained scene revision');
        if (staleRevisionError) {
          setHangarView('fallback');
          setHangarSceneLoaded(false);
        } else if (hangarSelectedObjectId && HANGAR_PLAY_LAYOUT && HangarSceneRef.current) {
          setHangarView('3d');
          setHangarSceneLoaded(true);
        } else {
          setHangarView('fallback');
        }
        setHangarFallback('refresh_failed');
        setHangarDiagnostics(current => ({ ...current, sceneLoadDurationMs: null, fallbackReason: 'refresh_failed' }));
      }
    });
    return Promise.all([hangarRefreshQueue.current, summaries, fleetRefresh]).then(([, , fleetSucceeded]) => succeeded && fleetSucceeded !== false);
  }
  useEffect(() => {
    registerHangarRefresh?.(refreshHangarSnapshot);
    return () => registerHangarRefresh?.(null);
  }, [registerHangarRefresh, hangarEntries, hangarSceneEnvelopes, hangarSelectedObjectId]);
  useEffect(() => {
    if (explicitCase.current && !hangarEntries.some(entry => entry.caseId === explicitCase.current)) {
      explicitCase.current = null; onSelectedCaseChange?.(null);
    }
  }, [hangarEntries, onSelectedCaseChange]);

  useEffect(() => {
    if (hangarView !== '3d') return;
    const onFocus = () => { void refreshHangarSnapshot(); };
    window.addEventListener('focus', onFocus);
    return () => window.removeEventListener('focus', onFocus);
  }, [hangarView, hangarEntries, hangarSnapshot, hangarSelectedObjectId]);

  async function enterHangar() {
    const token = ++hangarEntryToken.current;
    const current = () => token === hangarEntryToken.current;
    if (explicitCase.current) {
      explicitCase.current = null;
      onSelectedCaseChange?.(null);
    }
    applyInteraction({ type: 'reset' });
    applyInteraction({ type: 'setCases', cases: [] });
    setPlayRoute(null);
    setPlayLive('');
    scopedSourceCases.current = [];
    summaryRequestVersions.current.clear();
    setHangarEntries([]);
    setSummaryLoadingCaseIds(new Set());
    setHangarSceneEnvelopes({});
    setHangarCaseSnapshots({});
    setHangarSnapshot(null);
    hangarCaseSnapshotsRef.current = {};
    hangarSnapshotRef.current = null;
    hangarContextLostRef.current = false;
    hangarEntryStartedAt.current = nowFrom(hangarMonotonicClock);
    setHangarView('loading');
    setHangarSceneLoaded(false);
    setHangarRenderFailed(false);
    setHangarFallback(null);
    HangarSceneRef.current = null;
    try {
      const listResponse = await fetch('/api/v1/cases');
      if (!listResponse.ok) throw new Error('refresh_failed');
      const list = await listResponse.json() as Record<string, unknown>;
      if (list.contractVersion !== 1 || !Array.isArray(list.cases)) throw { fallback: 'contract_invalid' };
      if (!list.cases.every(isRecord)) throw { fallback: 'contract_invalid' };
      const cases = list.cases;
      const ids = cases.map(entry => entry.caseId);
      if (ids.some(id => typeof id !== 'string' || !/^cp-case-[abc]$/.test(id)) || new Set(ids).size !== ids.length) {
        throw { fallback: 'contract_invalid' };
      }
      const envelopes: unknown[] = [];
      for (const entry of cases) {
        const caseId = typeof entry.caseId === 'string' ? entry.caseId : '';
        if (!caseId) throw { fallback: 'contract_invalid' };
        const sceneResponse = await fetch(`/api/v1/cases/${encodeURIComponent(caseId)}/scene`);
        if (!sceneResponse.ok) throw { fallback: 'refresh_failed' };
        let envelope: unknown;
        try { envelope = await sceneResponse.json(); } catch { throw { fallback: 'contract_invalid' }; }
        envelopes.push(envelope);
      }
      for (const envelope of envelopes) {
        if (!validateHangarSceneEnvelope(envelope).valid) throw { fallback: 'contract_invalid' };
      }
      const interactionCases: HangarInteractionCase[] = [];
      const entries = envelopes.map((envelope, index): HangarSourceSummaryEntry => {
        const scene = envelope as Record<string, unknown>;
        const c = isRecord(scene.case) ? scene.case : {};
        const listed = cases[index] ?? {};
        const listedId = typeof listed.caseId === 'string' ? listed.caseId : '';
        const envelopeId = typeof c.caseId === 'string' ? c.caseId : '';
        const name = typeof listed.name === 'string' ? listed.name : '';
        const category = typeof listed.aircraftCategory === 'string' ? listed.aircraftCategory : '';
        const objects = Array.isArray(scene.objects) ? scene.objects.filter(isRecord) : [];
        const objectIds = objects.flatMap(object => typeof object.objectId === 'string' ? [object.objectId] : []);
        const aircraftId = objects.find(object => object.kind === 'aircraft' && typeof object.objectId === 'string')?.objectId;
        if (!listedId || envelopeId !== listedId || !name.trim() || !category.trim() || typeof aircraftId !== 'string') {
          throw { fallback: 'contract_invalid' };
        }
        interactionCases.push({ caseId: listedId, aircraftId, objectIds });
        return {
          caseId: listedId,
          name,
          category,
          unavailable: true,
          sources: null,
        };
      });
      if (!current()) return;
      scopedSourceCases.current = entries;
      setHangarEntries(entries);
      applyInteraction({ type: 'setCases', cases: interactionCases });
      if (entries[0]) applyInteraction({ type: 'selectFleet', caseId: entries[0].caseId });
      void refreshHangarSummaries();
      const initialCaseSnapshots: Record<string, ServerSceneSnapshot> = {};
      const sceneEnvelopes: Record<string, unknown> = {};
      let latestSnapshot: ServerSceneSnapshot | null = null;
      for (let index = 0; index < envelopes.length; index += 1) {
        const snapshot = snapshotFromServer(envelopes[index]);
        if (!snapshot) throw { fallback: 'contract_invalid' };
        const caseId = typeof cases[index]?.caseId === 'string' ? cases[index].caseId as string : '';
        initialCaseSnapshots[caseId] = snapshot;
        if (caseId) sceneEnvelopes[caseId] = envelopes[index];
        latestSnapshot = snapshot;
      }
      setHangarSceneEnvelopes(sceneEnvelopes);
      hangarCaseSnapshotsRef.current = initialCaseSnapshots;
      hangarSnapshotRef.current = latestSnapshot;
      setHangarCaseSnapshots(initialCaseSnapshots);
      if (latestSnapshot) setHangarSnapshot(latestSnapshot);
      setHangarStale(false);
    } catch (error) {
      if (!current()) return;
      const fallback = isRecord(error) && 'fallback' in error ? String(error.fallback) : 'refresh_failed';
      if (fallback === 'contract_invalid') {
        setHangarView('contract-error');
        setHangarDiagnostics(state => ({ ...state, sceneLoadDurationMs: null, fallbackReason: 'contract_invalid' }));
        return;
      }
      setHangarFallback('refresh_failed');
      setHangarView('fallback');
      setHangarDiagnostics(state => ({ ...state, sceneLoadDurationMs: null, fallbackReason: 'refresh_failed' }));
      return;
    }
    if (!HANGAR_PLAY_LAYOUT) {
      setHangarDiagnostics(state => ({ ...state, sceneLoadDurationMs: null, fallbackReason: 'asset_invalid' }));
      setHangarFallback('asset_invalid');
      setHangarView('fallback');
      return;
    }
    const { isHangarBrowserSupported, probeWebGl2Capability, selectHangarEntry, loadHangarScene, createHangarSceneMotionControllers } = await import('./entryController');
    if (!current()) return;
    const browserSupported = isHangarBrowserSupported(hangarBrowserSupported !== undefined ? hangarBrowserSupported : undefined);
    const webgl2 = hangarWebGl2Probe !== undefined ? hangarWebGl2Probe as never : probeWebGl2Capability();
    const webgl2Available = isRecord(webgl2) && (webgl2.webgl2 === true || webgl2.supported === true);
    const hangarMotionControllers = createHangarSceneMotionControllers();
    hangarMotion.current = hangarMotionControllers;
    setHangarReducedMotion(hangarMotionControllers.motion.reduced);
    const decision = await selectHangarEntry({ browserSupported, contractVersion: hangarContractVersion, webgl2 }, hangarLazyLoader ?? (() => loadHangarScene(hangarMotionControllers)));
    if (!current()) return;
    const fallbackReason = decision.fallbackReason as HangarFallbackReason;
    setHangarDiagnostics({ sceneLoadDurationMs: null, webgl2Available, browserSupported, fallbackReason });
    if (decision.mode === '3d') {
      if (typeof decision.loadedScene === 'function') HangarSceneRef.current = decision.loadedScene as ComponentType<HangarSceneProps>;
      setHangarSceneLoaded(true);
      setHangarView('3d');
    } else if (decision.fallbackReason === 'contract_invalid') setHangarView('contract-error');
    else {
      setHangarFallback(fallbackReason);
      setHangarView('fallback');
    }
  }

  // Enter once per mount; the ref keeps a StrictMode double effect from starting a second entry.
  useEffect(() => {
    if (hangarEnteredRef.current) return;
    hangarEnteredRef.current = true;
    void enterHangar();
  }, []);

  const LoadedHangarScene = HangarSceneRef.current;
  const hangarActiveEnvelope = (hangarSelectedCaseId ? hangarSceneEnvelopes[hangarSelectedCaseId] : null) ?? hangarSnapshot?.completeContent;
  const hangarComposedScene = isRecord(hangarActiveEnvelope) ? hangarActiveEnvelope : hangarSnapshot?.completeContent;
  const isPresenter = session.role === 'presenter';
  const hangarCaseResetEnvelopeBase = hangarSceneEnvelopes['cp-case-c'] ?? hangarCaseSnapshots['cp-case-c']?.completeContent ?? hangarComposedScene;
  const hangarCaseResetEnvelope = !isPresenter
    ? { ...(isRecord(hangarCaseResetEnvelopeBase) ? hangarCaseResetEnvelopeBase : {}), canResetBlockedVariant: false, allowedActions: [] }
    : hangarCaseResetEnvelopeBase;
  const hangarCompositionObjects = useMemo(() => hangarEntries.flatMap(entry => {
    const envelope = hangarSceneEnvelopes[entry.caseId];
    const objects = isRecord(envelope) && Array.isArray(envelope.objects) ? envelope.objects as Record<string, unknown>[] : [];
    return objects.map(object => {
      const objectId = String(object.objectId ?? '');
      const caseName = entry.name;
      const label = String(object.accessibleName ?? object.label ?? object.displayName ?? (
        objectId.endsWith('-AIR-001') ? `${caseName} aircraft`
          : objectId.endsWith('-ENG-001') ? `${caseName} engine`
            : objectId.endsWith('-CMP-001') ? `${caseName} component 1`
              : objectId.endsWith('-CMP-002') ? `${caseName} component 2` : objectId
      ));
      return { ...object, label, accessibleName: label } as Record<string, unknown> & { label: string; accessibleName: string };
    });
  }), [hangarEntries, hangarSceneEnvelopes]);
  const selectedCaseEnvelopeBase = (hangarSelectedCaseId ? hangarSceneEnvelopes[hangarSelectedCaseId] : null) ?? (isRecord(hangarComposedScene) ? hangarComposedScene : {});
  const selectedCaseEnvelope = !isPresenter && isRecord(selectedCaseEnvelopeBase)
    ? { ...selectedCaseEnvelopeBase, canResetBlockedVariant: false, allowedActions: [], case: { ...(isRecord(selectedCaseEnvelopeBase.case) ? selectedCaseEnvelopeBase.case : {}), permission: false, allowedActions: [] } }
    : selectedCaseEnvelopeBase;
  const selectedCaseRoot = isRecord(selectedCaseEnvelope) ? selectedCaseEnvelope : {};
  const combinedHangarEnvelope = { ...selectedCaseRoot, objects: hangarCompositionObjects };

  // Every aircraft gets a label in the scene: the overlay reads one case view per aircraft and the composed objects.
  const hangarSceneData = useMemo(() => {
    const base = isRecord(hangarComposedScene) ? hangarComposedScene : {};
    const cases = hangarEntries.map(entry => {
      const envelope = hangarSceneEnvelopes[entry.caseId];
      const caseView = isRecord(envelope) && isRecord(envelope.case) ? envelope.case : {};
      return {
        ...caseView,
        caseId: entry.caseId,
        name: entry.name,
        category: entry.category,
        capabilityLabel: typeof caseView.capabilityLabel === 'string' ? caseView.capabilityLabel : 'Unknown',
        nextAction: nextActionText(describeHangarCaseStatus(envelope, fleetEntries.find(item => item.record.caseId === entry.caseId), hangarStale)),
      };
    });
    return { ...base, cases, objects: hangarCompositionObjects };
  }, [hangarComposedScene, hangarEntries, hangarSceneEnvelopes, hangarCompositionObjects, fleetEntries, hangarStale]);

  const playAvatarRef = useRef(playAvatar);
  playAvatarRef.current = playAvatar;
  const playRouteRef = useRef<Array<{ x: number; z: number }> | null>(null);
  const [playReplan, setPlayReplan] = useState(0);
  const [playFocused, setPlayFocused] = useState(false);
  const playMarkerOf = (caseId: string | null) => HANGAR_PLAY_LAYOUT?.markers.find(marker => marker.caseId === caseId) ?? null;
  const playModelOf = (caseId: string) => hangarEntries.find(entry => entry.caseId === caseId)?.name ?? caseId;
  const setPlayRouteState = (points: Array<{ x: number; z: number }> | null) => { playRouteRef.current = points; setPlayRoute(points); };
  const focusHangarStage = () => hangarStageRef.current?.focus({ preventScroll: true });

  function reportHangarArrival(caseId: string) {
    setPlayRouteState(null);
    setPlayLive(`Arrived at ${playModelOf(caseId)}.`);
    void refreshHangarSummaries([caseId]);
    sharedHangarAircraftSelectionHandler(caseId);
  }

  function openDossiers(origin: HangarDossierOrigin) {
    if (!interactionRef.current.dossiersOpen) {
      dossierReturnFocus.current = document.activeElement instanceof HTMLElement ? document.activeElement : null;
    }
    applyInteraction({ type: 'openDossiers', origin });
  }

  function closeDossiers() {
    applyInteraction({ type: 'closeDossiers' });
    const target = dossierReturnFocus.current;
    if (target?.isConnected) target.focus({ preventScroll: true });
    else focusHangarStage();
  }

  function guideToHangarAircraft(caseId: string) {
    const marker = playMarkerOf(caseId);
    const position = playAvatarRef.current;
    if (!marker || !position || !interactionRef.current.cases.some(entry => entry.caseId === caseId)) return;
    selectHangarCase(caseId);
    const next = applyInteraction({ type: 'guide', caseId });
    if (next.arrivedCaseId === caseId) {
      reportHangarArrival(caseId);
    } else {
      setPlayRouteState(null);
      playLastPlan.current = 0;
      setPlayReplan(count => count + 1);
      setPlayLive(`Guide line to ${playModelOf(caseId)}: ${getHangarRouteLiveDirection(position, marker.marker, 0).liveText}.`);
    }
    focusHangarStage();
  }

  function clearHangarGuide() {
    applyInteraction({ type: 'clearGuide' });
    setPlayRouteState(null);
    setPlayLive('Guide line cleared.');
  }

  function dismissHangarArrival() {
    applyInteraction({ type: 'dismissArrival' });
    focusHangarStage();
  }

  function inspectHangarArrival(caseId: string) {
    const letter = letterOf(caseId);
    if (!letter) return;
    selectHangarCase(caseId);
    applyInteraction({ type: 'dismissArrival' });
    requestCamera('aircraft');
    focusHangarStage();
  }

  function publishHangarAvatarMovement(previous: typeof interaction, result: typeof interaction) {
    const layout = HANGAR_PLAY_LAYOUT;
    if (result === previous || !layout) return;
    const position = result.avatar;
    playAvatarRef.current = position;
    if (!previous.dossiersOpen && result.dossiersOpen) dossierReturnFocus.current = hangarStageRef.current;
    if (result.arrivedCaseId && result.arrivedCaseId !== previous.arrivedCaseId) {
      reportHangarArrival(result.arrivedCaseId);
      return;
    }
    const marker = playMarkerOf(result.guideCaseId);
    if (!marker) return;
    setPlayLive(getHangarRouteLiveDirection(position, marker.marker, cameraAzimuth.current).liveText);
    const current = playRouteRef.current;
    const advanced = current ? advanceHangarPlayRoute(position, current, layout) : null;
    if (!advanced) setPlayReplan(count => count + 1);
    else if (!current || advanced.length !== current.length || advanced[0] !== current[0]) setPlayRouteState(advanced);
  }

  function walkHangarAvatar(key: string) {
    if (!HANGAR_PLAY_LAYOUT || !playAvatarRef.current) return;
    const previous = interactionRef.current;
    const result = applyInteraction({ type: 'walk', key, azimuthDegrees: cameraAzimuth.current });
    publishHangarAvatarMovement(previous, result);
  }

  function stopContinuousWalk() {
    heldWalkKeys.current.clear();
    lastWalkFrameAt.current = null;
    if (walkFrame.current !== null && typeof cancelAnimationFrame === 'function') {
      cancelAnimationFrame(walkFrame.current);
    }
    walkFrame.current = null;
  }

  function scheduleContinuousWalk() {
    if (walkFrame.current !== null || typeof requestAnimationFrame !== 'function') return;
    const tick = (timestamp: number) => {
      if (heldWalkKeys.current.size === 0) {
        walkFrame.current = null;
        lastWalkFrameAt.current = null;
        return;
      }
      const previousTime = lastWalkFrameAt.current ?? timestamp;
      const elapsed = Math.min(Math.max((timestamp - previousTime) / 1000, 0), 0.1);
      lastWalkFrameAt.current = timestamp;
      if (elapsed > 0) {
        const distance = HANGAR_CONTINUOUS_WALK_SPEED * elapsed;
        let dx = 0;
        let dz = 0;
        for (const key of heldWalkKeys.current) {
          const step = getHangarCameraRelativeStep(key, cameraAzimuth.current, distance);
          if (step) {
            dx += step.x;
            dz += step.z;
          }
        }
        const magnitude = Math.hypot(dx, dz);
        if (magnitude > distance) {
          dx = dx / magnitude * distance;
          dz = dz / magnitude * distance;
        }
        const previous = interactionRef.current;
        const result = applyInteraction({ type: 'move', delta: { x: dx, z: dz } });
        publishHangarAvatarMovement(previous, result);
      }
      walkFrame.current = requestAnimationFrame(tick);
    };
    walkFrame.current = requestAnimationFrame(tick);
  }

  const handleHangarStageKeyDown = (event: ReactKeyboardEvent<HTMLDivElement>) => {
    if (event.target !== event.currentTarget) return;
    if (['ArrowUp', 'ArrowDown', 'ArrowLeft', 'ArrowRight'].includes(event.key)) {
      event.preventDefault();
      if (heldWalkKeys.current.has(event.key)) return;
      walkHangarAvatar(event.key);
      if (event.repeat) return;
      heldWalkKeys.current.add(event.key);
      lastWalkFrameAt.current = nowFrom(hangarMonotonicClock);
      scheduleContinuousWalk();
    } else if ((event.key === 'e' || event.key === 'E' || event.key === 'Enter') &&
      HANGAR_PLAY_LAYOUT && playAvatarRef.current && isInHangarRackZone(playAvatarRef.current, HANGAR_PLAY_LAYOUT)) {
      event.preventDefault();
      openDossiers('proximity');
    } else if (event.key === 'Escape' && playGuideCaseId) {
      event.preventDefault();
      clearHangarGuide();
    }
  };

  const handleHangarStageKeyUp = (event: ReactKeyboardEvent<HTMLDivElement>) => {
    if (['ArrowUp', 'ArrowDown', 'ArrowLeft', 'ArrowRight'].includes(event.key)) {
      heldWalkKeys.current.delete(event.key);
      if (heldWalkKeys.current.size === 0) stopContinuousWalk();
    }
  };

  const handleHangarDossierKeyDown = (event: ReactKeyboardEvent<HTMLDivElement>) => {
    const buttons = playDossierButtons.current.filter((button): button is HTMLButtonElement => !!button);
    const index = buttons.indexOf(document.activeElement as HTMLButtonElement);
    let next = -1;
    if (event.key === 'ArrowDown') next = (index + 1) % buttons.length;
    else if (event.key === 'ArrowUp') next = (index - 1 + buttons.length) % buttons.length;
    else if (event.key === 'Home') next = 0;
    else if (event.key === 'End') next = buttons.length - 1;
    else if (event.key === 'Escape') {
      event.preventDefault();
      closeDossiers();
      return;
    }
    if (event.key === 'Tab') {
      const focusable = Array.from(event.currentTarget.querySelectorAll<HTMLButtonElement>('button:not(:disabled)'));
      const first = focusable[0], last = focusable.at(-1);
      if (first && last && ((event.shiftKey && document.activeElement === first) || (!event.shiftKey && document.activeElement === last))) {
        event.preventDefault();
        (event.shiftKey ? last : first).focus();
      }
      return;
    }
    if (next >= 0 && buttons[next]) {
      event.preventDefault();
      buttons[next].focus();
    }
  };

  // Full replans are throttled because the grid search is the expensive part; cheap advances happen per step.
  useEffect(() => {
    const marker = playMarkerOf(playGuideCaseId);
    const layout = HANGAR_PLAY_LAYOUT;
    if (!marker || !layout) return;
    const elapsed = nowFrom() - playLastPlan.current;
    const timer = setTimeout(() => {
      playLastPlan.current = nowFrom();
      if (!playAvatarRef.current) return;
      const planned = planHangarPlayRoute(playAvatarRef.current, marker.marker, cameraAzimuth.current, layout);
      if (planned.status === 'route') setPlayRouteState(planned.points);
      else if (planned.status === 'arrival') {
        const next = applyInteraction({ type: 'guide', caseId: marker.caseId });
        if (next.arrivedCaseId === marker.caseId) reportHangarArrival(marker.caseId);
      }
      else { setPlayRouteState(null); setPlayLive(`No walkable route to ${playModelOf(marker.caseId)} from here.`); }
    }, Math.max(0, HANGAR_ROUTE_REPLAN_MS - elapsed));
    return () => clearTimeout(timer);
  }, [playGuideCaseId, playReplan]);

  useEffect(() => {
    if (!playDossiersOpen) return;
    void refreshHangarSummaries();
    const selectedIndex = Math.max(0, hangarEntries.findIndex(entry => entry.caseId === hangarSelectedCaseId));
    const first = playDossierButtons.current[selectedIndex] ?? dossierRef.current?.querySelector<HTMLButtonElement>('button');
    first?.focus();
  }, [playDossiersOpen]);

  useEffect(() => {
    if (playArrivedCaseId) arrivalRef.current?.focus({ preventScroll: true });
  }, [playArrivedCaseId]);

  useEffect(() => {
    if (hangarView === '3d' && hangarSceneLoaded) focusHangarStage();
  }, [hangarView, hangarSceneLoaded]);

  useEffect(() => {
    const stage = hangarStageRef.current;
    if (!stage || hangarView !== '3d' || !hangarSceneLoaded) return;
    const measure = () => {
      const { width, height } = stage.getBoundingClientRect();
      setStageSize(current => current.width === width && current.height === height ? current : { width, height });
    };
    measure();
    if (typeof ResizeObserver !== 'undefined') {
      const observer = new ResizeObserver(measure);
      observer.observe(stage);
      return () => observer.disconnect();
    }
    window.addEventListener('resize', measure);
    return () => window.removeEventListener('resize', measure);
  }, [hangarView, hangarSceneLoaded]);

  const caseViewOf = (caseId: string) => {
    const envelope = hangarSceneEnvelopes[caseId];
    return isRecord(envelope) && isRecord(envelope.case) ? envelope.case : null;
  };
  const modelOf = (entry: HangarSourceSummaryEntry) => entry.name;
  const casePackRegistration = (caseId: string) => {
    const object = hangarCompositionObjects.find(item => item.caseId === caseId && item.kind === 'aircraft');
    return typeof object?.displayName === 'string' && object.displayName.trim() ? object.displayName : null;
  };
  const selectedEntry = hangarEntries.find(entry => entry.caseId === hangarSelectedCaseId) ?? hangarEntries[0];
  const selectedObject = hangarCompositionObjects.find(object => object.objectId === hangarSelectedObjectId);

  function selectCase(entry: HangarSourceSummaryEntry) {
    const letter = letterOf(entry.caseId);
    selectHangarCase(entry.caseId);
    if (letter) {
      requestCamera('aircraft');
    }
  }

  function caseStatus(caseId: string) {
    return describeHangarCaseStatus(hangarSceneEnvelopes[caseId], fleetEntries.find(entry => entry.record.caseId === caseId), hangarStale);
  }

  function statusPill(caseId: string) {
    const status = caseStatus(caseId);
    return <span className={`hangar-pill hangar-pill--${status.tone}`} data-hangar-status-tone={status.tone}>{status.text}</span>;
  }

  function renderCaseStatusList(withSelect: boolean): ReactNode {
    return (
      <section className="hangar-card" aria-labelledby="hangar-case-status-heading">
        <h3 id="hangar-case-status-heading" className="hangar-card__title">Case status</h3>
        <ul className="hangar-case-list">
          {hangarEntries.map(entry => {
            const selected = entry.caseId === hangarSelectedCaseId;
            return (
              <li key={entry.caseId} className={`hangar-case${selected ? ' hangar-case--selected' : ''}`} data-hangar-case={entry.caseId}>
                <div className="hangar-case__text">
                  <span className="hangar-case__model">{modelOf(entry)}</span>
                  <span className="hangar-case__meta">{entry.category}</span>
                  <span className="hangar-case__meta">Board aircraft: {aircraftFor(entry.caseId).registration}</span>
                  <span className="hangar-case__meta">Case-pack registration: {casePackRegistration(entry.caseId) ?? 'unavailable'}
                    {casePackRegistration(entry.caseId) && casePackRegistration(entry.caseId) !== aircraftFor(entry.caseId).registration && '. Identifiers differ; aircraft identity cannot be confirmed.'}
                  </span>
                  {statusPill(entry.caseId)}
                  <span className="hangar-case__meta">Next: {nextActionText(caseStatus(entry.caseId))}</span>
                </div>
                <div className="hangar-case__actions">
                  {withSelect && <button type="button" className="hangar-btn hangar-btn--quiet" aria-pressed={selected} onClick={() => selectCase(entry)}>{selected ? 'Selected' : 'Select'}<span className="hangar-visually-hidden"> {modelOf(entry)}</span></button>}
                  {onOpenCase && <button type="button" className="hangar-btn hangar-btn--quiet" onClick={() => onOpenCase(entry.caseId)}>Open journey<span className="hangar-visually-hidden"> for {modelOf(entry)}</span></button>}
                </div>
              </li>
            );
          })}
        </ul>
      </section>
    );
  }

  function renderNon3d(): ReactNode {
    return (
      <div className="hangar-fallback-grid" id="non-3d-list">
        <div className="hangar-card hangar-card--data-room">
          <HangarNon3dDataRoom
            entries={hangarEntries}
            scope={hangarEntries.map(entry => entry.caseId)}
            onConfirm={handleDataRoomConfirm}
            loadingCaseIds={summaryLoadingCaseIds}
            displayNames={Object.fromEntries(hangarEntries.map(entry => [entry.caseId, `Board aircraft: ${aircraftFor(entry.caseId).registration}`]))}
          />
        </div>
        <div className="hangar-fallback-side">
          {renderCaseStatusList(false)}
          <section className="hangar-card" aria-label="Legacy non-3D actions">
            <h3 className="hangar-card__title">Non-3D actions</h3>
            <div className="hangar-button-row">
              <button type="button" className="hangar-btn" onClick={() => runNon3dAction('selection')}>Select case</button>
              <button type="button" className="hangar-btn" onClick={() => runNon3dAction('status')}>View status</button>
              <button type="button" className="hangar-btn" onClick={() => runNon3dAction('evidence')}>View evidence</button>
              <button type="button" className="hangar-btn" onClick={() => runNon3dAction('journey')}>Follow journey</button>
              <button type="button" className="hangar-btn" onClick={() => runNon3dAction('review')}>Open review</button>
            </div>
            <p role="status" className="hangar-muted">{hangarActionMessage}</p>
          </section>
        </div>
      </div>
    );
  }

  function renderDossiers(): ReactNode {
    if (!playDossiersOpen) return null;
    return (
      <div id="hangar-dossiers" ref={dossierRef} className="hangar-dossiers" role="dialog" aria-modal="true" aria-labelledby="hangar-dossiers-heading" onKeyDown={handleHangarDossierKeyDown}>
        <div className="hangar-dossiers__header">
          <div>
            <p className="hangar-card__eyebrow">Data rack</p>
            <h3 id="hangar-dossiers-heading" className="hangar-dossiers__title">Aircraft dossiers</h3>
            <p className="hangar-muted">Select an aircraft or follow its guide line.</p>
          </div>
          <button type="button" className="hangar-btn hangar-btn--quiet" onClick={closeDossiers}>Close dossiers</button>
        </div>
        <ul className="hangar-dossiers__list">
          {hangarEntries.map((entry, index) => (
            <li key={entry.caseId} className="hangar-dossier" data-hangar-dossier-case={entry.caseId}>
              <span className="hangar-case__model">{modelOf(entry)}</span>
              <span className="hangar-case__meta">{entry.category}</span>
              {summaryLoadingCaseIds.has(entry.caseId) ? <p role="status">Loading source summary</p> : entry.unavailable || !entry.sources
                ? <p role="status">{SOURCE_UNAVAILABLE_TEXT}</p>
                : <dl aria-label={`${entry.name} source summary`}>
                    {entry.sources.map(source => (
                      <div key={source.sourceId} data-hangar-source={source.sourceId}>
                        <dt>{source.sourceId}</dt>
                        <dd>{source.modeText}; {source.coverageText}
                          {source.recordCount !== undefined && <>; record count: {source.recordCount}</>}
                          {source.pinnedInBasis !== undefined && <>; pinned in basis: {String(source.pinnedInBasis)}</>}
                        </dd>
                      </div>
                    ))}
                  </dl>}
              <button type="button" className="hangar-btn" onClick={() => { selectHangarCase(entry.caseId); sharedHangarAircraftSelectionHandler(entry.caseId); }}>Select {modelOf(entry)}</button>
              {hangarView === '3d' && interaction.layout && (
                <button type="button" ref={element => { playDossierButtons.current[index] = element; }} className="hangar-btn hangar-btn--primary" onClick={() => guideToHangarAircraft(entry.caseId)}>Guide me to {modelOf(entry)}</button>
              )}
            </li>
          ))}
        </ul>
      </div>
    );
  }

  function renderSelectionPanel(): ReactNode {
    if (!selectedEntry) return null;
    const registration = casePackRegistration(selectedEntry.caseId);
    const boardAircraft = aircraftFor(selectedEntry.caseId);
    const part = selectedObject && !String(selectedObject.objectId).endsWith('-AIR-001') ? String(selectedObject.label) : null;
    let evidence: ReactNode = null;
    if (hangarSelectedObjectId) {
      const letter = letterOf(hangarSelectedObjectId)?.toLowerCase();
      const selectionSnapshotEnvelope = letter ? hangarCaseSnapshots[`cp-case-${letter}`]?.completeContent : null;
      const selectionEnvelopeFromSnapshot = isRecord(selectionSnapshotEnvelope) ? selectionSnapshotEnvelope : null;
      const sceneEnvelopeForSelection = letter ? hangarSceneEnvelopes[`cp-case-${letter}`] ?? selectedCaseEnvelope : selectedCaseEnvelope;
      const snapshotCase = selectionEnvelopeFromSnapshot && isRecord(selectionEnvelopeFromSnapshot.case) ? selectionEnvelopeFromSnapshot.case : null;
      const sceneCase = isRecord(sceneEnvelopeForSelection) && isRecord(sceneEnvelopeForSelection.case) ? sceneEnvelopeForSelection.case : null;
      const snapshotRevision = typeof snapshotCase?.caseRevision === 'number' ? snapshotCase.caseRevision : -1;
      const sceneRevision = typeof sceneCase?.caseRevision === 'number' ? sceneCase.caseRevision : -1;
      const selectionEnvelope = sceneRevision >= snapshotRevision ? sceneEnvelopeForSelection : selectionEnvelopeFromSnapshot;
      const selectionCase = isRecord(selectionEnvelope) && isRecord(selectionEnvelope.case) ? selectionEnvelope.case : undefined;
      const selectionRevision = typeof selectionCase?.caseRevision === 'number' ? selectionCase.caseRevision : null;
      const selectionSnapshot = letter ? hangarCaseSnapshots[`cp-case-${letter}`] : hangarSnapshot;
      evidence = <HangarSelectionEvidence key={`${hangarSelectedObjectId}:${selectionRevision}`} scene={selectionEnvelope} manifest={hangarManifest.objectIds} identifier={hangarSelectedObjectId} snapshot={hangarStale ? { ...selectionSnapshot, current: false, fallbackReason: 'refresh_failed' } : selectionSnapshot ? { ...selectionSnapshot, current: true, fallbackReason: null } : selectionSnapshot} stale={hangarStale} />;
    }
    return (
      <section className="hangar-card hangar-card--selection" aria-labelledby="hangar-selection-heading">
        <p className="hangar-card__eyebrow">Selected aircraft</p>
        <h3 id="hangar-selection-heading" className="hangar-card__headline">{modelOf(selectedEntry)}</h3>
        <p className="hangar-case__meta">{selectedEntry.category} <span aria-hidden="true">|</span> Board aircraft: {boardAircraft.registration}</p>
        {registration && <p className="hangar-case__meta">Case-pack registration: {registration}{registration !== boardAircraft.registration && '. Identifiers differ; aircraft identity cannot be confirmed from these projections.'}</p>}
        {statusPill(selectedEntry.caseId)}
        <dl className="hangar-facts">
          {part && <div><dt>Selected part</dt><dd>{part}</dd></div>}
          <div><dt>Next action</dt><dd>{nextActionText(caseStatus(selectedEntry.caseId))}</dd></div>
        </dl>
        {onOpenCase && <button type="button" className="hangar-btn hangar-btn--primary" onClick={() => onOpenCase(selectedEntry.caseId)}>Open journey</button>}
        {evidence && <div className="hangar-evidence">{evidence}</div>}
      </section>
    );
  }

  function renderArrivalPanel(): ReactNode {
    if (!playArrivedCaseId) return null;
    const entry = hangarEntries.find(candidate => candidate.caseId === playArrivedCaseId);
    const scopedCase = interaction.cases.find(candidate => candidate.caseId === playArrivedCaseId);
    if (!entry || !scopedCase) return null;
    const caseView = caseViewOf(entry.caseId);
    const envelope = hangarSceneEnvelopes[entry.caseId];
    const mapped = new Map<string, NonNullable<ReturnType<typeof resolveHangarSelection>>['evidence'][number]>();
    let mappingFailed = false;
    for (const objectId of scopedCase.objectIds) {
      const selection = resolveHangarSelection(envelope, objectId, hangarManifest.objectIds);
      if (!selection || selection.error) mappingFailed = true;
      for (const item of selection?.evidence ?? []) {
        mapped.set(JSON.stringify([item.documentId, item.version, item.basisId, item.basisVersion]), item);
      }
    }
    const evidence = [...mapped.values()];
    const owner = typeof caseView?.owner === 'string' && caseView.owner.trim() ? caseView.owner : 'Unassigned';
    return (
      <section
        ref={arrivalRef}
        className="hangar-arrival"
        role="dialog"
        aria-labelledby="hangar-arrival-heading"
        data-hangar-play-arrival={entry.caseId}
        tabIndex={-1}
        onKeyDown={event => {
          if (event.key === 'Escape') {
            event.preventDefault();
            dismissHangarArrival();
          }
        }}
      >
        <h3 id="hangar-arrival-heading">Arrived at {entry.name}.</h3>
        <p>{entry.category} <span aria-hidden="true">|</span> {entry.caseId}</p>
        <dl className="hangar-facts">
          <div><dt>Scene task owner</dt><dd>{owner}</dd></div>
          <div><dt>Next action</dt><dd>{nextActionText(caseStatus(entry.caseId))}</dd></div>
        </dl>
        <h4>Mapped evidence</h4>
        {mappingFailed && <p role="alert">Some mapped evidence is unavailable.</p>}
        {evidence.length ? (
          <ul>{evidence.map(item => (
            <li key={JSON.stringify([item.documentId, item.version, item.basisId, item.basisVersion])}>
              {item.displayLabel} ({item.documentId} v{item.version}, {item.basisId} v{item.basisVersion})
              {item.blocked && ' - processing or retry required'}
            </li>
          ))}</ul>
        ) : !mappingFailed ? <p>No mapped evidence for this case.</p> : null}
        <div className="hangar-button-row">
          <button type="button" className="hangar-btn" onClick={() => inspectHangarArrival(entry.caseId)}>Inspect aircraft</button>
          {onOpenCase && <button type="button" className="hangar-btn hangar-btn--primary" onClick={() => { selectHangarCase(entry.caseId); onOpenCase(entry.caseId); }}>Open {entry.name} journey</button>}
          <button type="button" className="hangar-btn hangar-btn--quiet" onClick={dismissHangarArrival}>Dismiss</button>
        </div>
      </section>
    );
  }

  const fallbackNotice = (() => {
    if (hangarView === 'contract-error') return { title: 'Hangar data needs attention', body: <p>Invalid hangar scene contract. <a href="#non-3d-list">Use the supported contract version in the non-3D list.</a></p> };
    if (hangarFallback === 'asset_invalid') return { title: '3D hangar layout is invalid', body: <p>The scene manifest could not be validated. Use the non-3D list.</p> };
    if (hangarFallback === 'unsupported_browser') return { title: '3D hangar not available in this browser', body: <p>Your browser is not supported. Use the current or previous major version of Chrome or Edge.</p> };
    if (hangarFallback === 'refresh_failed') return { title: 'Hangar data could not be loaded', body: <p>Hangar refresh failed. Use the non-3D list.</p> };
    if (hangarFallback === 'render_failed') return { title: 'The 3D scene stopped rendering', body: <p>The graphics context was lost. Reload the hangar or use the non-3D list.</p> };
    return { title: '3D graphics unavailable', body: <p>WebGL 2 is unavailable. Enable hardware acceleration or use a WebGL 2-capable browser.</p> };
  })();

  const diagnosticsSection = (
    <details className="hangar-details">
      <summary>Accessibility and diagnostics</summary>
      <div className="hangar-details__body">
        <div aria-label="Hangar diagnostics">
          <HangarLocalDiagnostics session={session} {...hangarDiagnostics} />
        </div>
        {hangarView === '3d' && hangarSceneLoaded && (
          <>
            <HangarSemanticControls
              scene={combinedHangarEnvelope}
              manifest={hangarManifest}
              onActivate={(control, source) => {
                const objectId = typeof control === 'string' ? control : control.id;
                const caseId = isRecord(source) && typeof source.caseId === 'string' ? source.caseId : null;
                if (caseId) selectHangarCase(caseId, objectId);
              }}
            />
            <div className="hangar-button-row" aria-label="Reduced motion controls">
              <button type="button" className="hangar-btn" aria-pressed={hangarReducedMotion} onClick={() => setHangarMotionOverride(true)}>Enable reduced motion</button>
              <button type="button" className="hangar-btn" aria-pressed={!hangarReducedMotion} onClick={() => setHangarMotionOverride(false)}>Disable reduced motion</button>
              <button type="button" className="hangar-btn" onClick={clearHangarMotionOverride}>Use system preference</button>
            </div>
          </>
        )}
      </div>
    </details>
  );

  return (
    <section className="hangar-mode" aria-labelledby="hangar-heading">
      <header className="hangar-mode__header">
        <div>
          <p className="hangar-mode__eyebrow">Hangar mode</p>
          <h2 id="hangar-heading" className="hangar-mode__title">Hangar</h2>
          <p className="hangar-mode__lede">Select an aircraft in the hangar to see its evidence, then open its journey.</p>
          {hangarSnapshot && <p className="hangar-mode__snapshot hangar-visually-hidden" aria-label="Hangar retained snapshot">Revision: {hangarSnapshot.revision}; Owner: {typeof hangarSnapshot.owner === 'string' && hangarSnapshot.owner ? hangarSnapshot.owner : 'Not assigned'}; Capability: {typeof hangarSnapshot.capabilityLabel === 'string' ? hangarSnapshot.capabilityLabel : 'Unknown'}</p>}
        </div>
        <div className="hangar-button-row">
          <button type="button" className="hangar-btn" disabled={hangarView === 'loading'} onClick={() => { void enterHangar(); }}>Reload hangar</button>
          {hangarView !== 'loading' && <button type="button" className="hangar-btn hangar-btn--primary" aria-haspopup="dialog" aria-controls={playDossiersOpen ? 'hangar-dossiers' : undefined} onClick={() => openDossiers(hangarView === '3d' ? 'button' : 'non3d')}>Open dossiers</button>}
          {onExit && <button type="button" className="hangar-btn hangar-btn--ghost" onClick={onExit}>Back to journey board</button>}
        </div>
      </header>

      {hangarView === 'loading' && (
        <div className="hangar-stage hangar-stage--loading" role="status">
          <span className="hangar-spinner" aria-hidden="true" />
          <span>Loading the hangar</span>
        </div>
      )}

      {hangarView === '3d' && hangarSceneLoaded && (
        <div className="hangar-mode__layout">
          <div className="hangar-mode__main">
            <div className="hangar-toolbar">
              <div className="hangar-segmented" role="group" aria-label="Hangar view modes">
                {([
                  ['working', 'Working'],
                  ['overview', 'Overview'],
                  ['walk', 'Walk'],
                  ['inspect', 'Inspect'],
                ] as const).map(([mode, label]) => (
                  <button key={mode} type="button" aria-pressed={interaction.mode === mode} disabled={mode === 'inspect' && !hangarSelectedCaseId} onClick={() => chooseCameraMode(mode)}>{label}</button>
                ))}
              </div>
              <div className="hangar-segmented hangar-fleet" role="group" aria-label="Aircraft fleet">
                {hangarEntries.map(entry => (
                  <button key={entry.caseId} type="button" aria-label={`View ${entry.name}`} aria-describedby={`hangar-fleet-category-${entry.caseId}`} aria-pressed={hangarSelectedCaseId === entry.caseId} onClick={() => selectCase(entry)}>
                    <span>{entry.name}</span>
                    <span id={`hangar-fleet-category-${entry.caseId}`} className="hangar-fleet__category">{entry.category}</span>
                  </button>
                ))}
              </div>
              <div className="hangar-toolbar__actions">
                <button type="button" className="hangar-btn" onClick={() => { void refreshHangarSnapshot(); }}>Refresh Hangar scene</button>
                <button type="button" className="hangar-btn hangar-btn--toggle" aria-pressed={hangarReducedMotion} onClick={() => setHangarMotionOverride(!hangarReducedMotion)}>Reduced motion</button>
                <button type="button" className="hangar-btn hangar-btn--toggle" aria-pressed={hangarFollowEnabled} onClick={toggleFollowCamera}>{hangarFollowEnabled ? 'Follow avatar: on' : 'Follow avatar: off'}</button>
              </div>
            </div>
            <div
              ref={hangarStageRef}
              className={`hangar-stage${playFocused ? ' hangar-stage--active' : ''}`}
              aria-label="Hangar 3D scene"
              aria-describedby="hangar-play-hint"
              data-hangar-avatar-position={`${playAvatar.x},${playAvatar.z}`}
              tabIndex={0}
              onKeyDown={handleHangarStageKeyDown}
              onKeyUp={handleHangarStageKeyUp}
              onFocus={event => { if (event.target === event.currentTarget) setPlayFocused(true); }}
              onBlur={event => { if (event.target === event.currentTarget) { setPlayFocused(false); stopContinuousWalk(); } }}
              onPointerDown={event => { if (!(event.target as HTMLElement).closest('button, a, [role="dialog"], [data-hangar-camera-region]')) focusHangarStage(); }}
            >
              {hangarStale && <p className="hangar-stage__banner" role="status">Showing the last loaded scene. Refresh to try again.</p>}
              <HangarErrorBoundary snapshot={hangarSnapshot} lastSnapshot={hangarSnapshot} onError={handleHangarRenderError}>
                {LoadedHangarScene ? (
                  <LoadedHangarScene
                    {...({
                      sceneData: hangarSceneData,
                      hangarClientSnapshot,
                      refreshReader: async () => {
                        const first = hangarEntries[0]?.caseId;
                        if (!first) throw new Error('refresh_failed');
                        const response = await fetch(`/api/v1/cases/${encodeURIComponent(first)}/scene`);
                        if (!response.ok) throw new Error('refresh_failed');
                        return response.json();
                      },
                      externalRefresh: true,
                      snapshot: hangarSnapshot,
                    } as Record<string, unknown>)}
                    mode={interaction.mode}
                    cameraModeRequest={cameraModeRequest}
                    stageSize={stageSize}
                    selectedCaseId={interaction.selectedCaseId}
                    avatarTarget={playAvatar}
                    avatarMotion={avatarMotion}
                    followPose={playFollowPose}
                    onCameraAzimuthChange={azimuth => { cameraAzimuth.current = azimuth; }}
                    route={playRoute && playRoute.length >= 2 ? playRoute : null}
                    selectedObjectId={hangarSelectedObjectId}
                    onSelect={handleSceneSelect}
                    onCreated={handleHangarCanvasCreated}
                    onContextLost={handleHangarContextLost}
                  />
                ) : <canvas aria-label="3D hangar scene" />}
              </HangarErrorBoundary>
              <div className="hangar-hud">
                <p id="hangar-play-hint" className="hangar-hud__hint">
                  {playFocused
                    ? 'Arrow keys walk. Walk onto the green pad at the data rack (green beacon) to open the aircraft dossiers. Escape clears the guide line.'
                    : 'Click the hangar, then use the arrow keys to walk.'}
                </p>
                {playGuideCaseId && <p className="hangar-hud__guide">Follow the green line to {playModelOf(playGuideCaseId)}: {playLive}</p>}
              </div>
              <p className="hangar-visually-hidden" aria-live="polite" data-hangar-play-live="true">{playLive}</p>
              {renderArrivalPanel()}
              <ul className="hangar-legend" aria-label="Status colours">
                <li><span className="hangar-dot hangar-dot--done" aria-hidden="true" />Complete</li>
                <li><span className="hangar-dot hangar-dot--human" aria-hidden="true" />Waiting for a person</li>
                <li><span className="hangar-dot hangar-dot--ai" aria-hidden="true" />AI at work</li>
              </ul>
            </div>
            {hangarRenderFailed && renderNon3d()}
          </div>
          <aside className="hangar-side" aria-label="Hangar details">
            {renderSelectionPanel()}
            <div className="hangar-card hangar-card--journey">
              <HangarGuidedJourney scene={selectedCaseEnvelope} />
            </div>
            {renderCaseStatusList(true)}
            {hangarSelectedCaseId === 'cp-case-c' && (
              <div className="hangar-card hangar-card--reset">
                <HangarCaseReset
                  envelope={hangarCaseResetEnvelope}
                  csrfToken={session.csrfToken}
                  transport={(url, init) => fetch(url, init)}
                  refetch={() => refreshHangarSnapshot()}
                  confirmReset={() => true}
                />
              </div>
            )}
          </aside>
        </div>
      )}

      {(hangarView === 'fallback' || hangarView === 'contract-error') && (
        <div className="hangar-fallback">
          <div className="hangar-notice" role="alert">
            <h3 className="hangar-notice__title">{fallbackNotice.title}</h3>
            {fallbackNotice.body}
          </div>
          {hangarView === 'fallback' && (
            <div className="hangar-button-row">
              <button type="button" className="hangar-btn hangar-btn--primary" onClick={() => { void refreshHangarSnapshot(); }}>Refresh Hangar scene</button>
            </div>
          )}
          {renderNon3d()}
        </div>
      )}

      {renderDossiers()}
      {hangarView !== 'loading' && diagnosticsSection}
    </section>
  );
}
