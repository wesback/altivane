import { isInHangarRackZone, moveHangarAvatar, stepHangarAvatar, type HangarPlayLayout, type HangarPlayMarker } from './hangarPlay';
import { HANGAR_ROUTE_ARRIVAL_THRESHOLD } from './routePlanner';
import type { HangarPoint } from './walkController';

export type HangarCameraMode = 'working' | 'overview' | 'walk' | 'inspect';
export type HangarDossierOrigin = 'rack-click' | 'proximity' | 'button' | 'non3d';
export type HangarInteractionCase = Pick<HangarPlayMarker, 'caseId' | 'aircraftId' | 'objectIds'>;

/** Transient interaction state; it contains no server workflow state. */
export type HangarInteractionState = {
  layout: HangarPlayLayout | null;
  cases: readonly HangarInteractionCase[];
  mode: HangarCameraMode;
  avatar: HangarPoint;
  guideCaseId: string | null;
  selectedCaseId: string | null;
  selectedObjectId: string | null;
  dossiersOpen: boolean;
  arrivedCaseId: string | null;
  dismissedArrivalCaseIds: readonly string[];
  inRackZone: boolean;
};

/** Actions change local presentation only; none opens a journey or writes server data. */
export type HangarInteractionAction =
  | { type: 'setCases'; cases: readonly HangarInteractionCase[] }
  | { type: 'walk'; key: string; azimuthDegrees: number }
  | { type: 'move'; delta: HangarPoint }
  | { type: 'guide'; caseId: string }
  | { type: 'clearGuide' }
  | { type: 'dismissArrival' }
  | { type: 'openDossiers'; origin: HangarDossierOrigin }
  | { type: 'closeDossiers' }
  | { type: 'selectFleet'; caseId: string }
  | { type: 'selectObject'; caseId: string; objectId: string }
  | { type: 'setMode'; mode: HangarCameraMode | 'follow' }
  | { type: 'setFollow'; enabled: boolean }
  | { type: 'reset' };

/** Creates the Working entry state; a missing layout permits only non-3D interactions. */
export function createHangarInteractionState(
  layout: HangarPlayLayout | null,
  cases: readonly HangarInteractionCase[] = layout?.markers ?? [],
): HangarInteractionState {
  return {
    layout,
    cases,
    mode: 'working',
    avatar: layout ? { ...layout.start } : { x: 0, z: 0 },
    guideCaseId: null,
    selectedCaseId: null,
    selectedObjectId: null,
    dossiersOpen: false,
    arrivedCaseId: null,
    dismissedArrivalCaseIds: [],
    inRackZone: layout ? isInHangarRackZone(layout.start, layout) : false,
  };
}

function isAtMarker(position: HangarPoint, marker: HangarPlayMarker): boolean {
  return Math.hypot(position.x - marker.marker.x, position.z - marker.marker.z) <= HANGAR_ROUTE_ARRIVAL_THRESHOLD;
}

function arrive(state: HangarInteractionState, marker: HangarPlayMarker): HangarInteractionState {
  return {
    ...state,
    guideCaseId: null,
    selectedCaseId: marker.caseId,
    selectedObjectId: marker.aircraftId,
    dossiersOpen: false,
    arrivedCaseId: marker.caseId,
  };
}

function updateAvatarPosition(state: HangarInteractionState, position: HangarPoint): HangarInteractionState {
  const layout = state.layout;
  if (!layout || (position.x === state.avatar.x && position.z === state.avatar.z)) return state;
  const inRackZone = isInHangarRackZone(position, layout);
  const dismissed = state.dismissedArrivalCaseIds.filter(caseId => {
    const marker = layout.markers.find(candidate => candidate.caseId === caseId);
    return marker && isAtMarker(position, marker);
  });
  const next = {
    ...state,
    avatar: position,
    inRackZone,
    dossiersOpen: state.dossiersOpen || (inRackZone && !state.inRackZone),
    dismissedArrivalCaseIds: dismissed,
  };
  const marker = layout.markers.find(candidate =>
    state.cases.some(entry => entry.caseId === candidate.caseId) &&
    !isAtMarker(state.avatar, candidate) && isAtMarker(position, candidate) && !dismissed.includes(candidate.caseId));
  return marker ? arrive(next, marker) : next;
}

/** Applies one local action; invalid identifiers and blocked movement leave the same state object. */
export function hangarInteractionReducer(state: HangarInteractionState, action: HangarInteractionAction): HangarInteractionState {
  switch (action.type) {
    case 'setCases': {
      const selected = action.cases.find(entry => entry.caseId === state.selectedCaseId);
      return {
        ...state,
        cases: action.cases,
        selectedCaseId: selected?.caseId ?? null,
        selectedObjectId: selected?.objectIds.includes(state.selectedObjectId ?? '') ? state.selectedObjectId : null,
        guideCaseId: action.cases.some(entry => entry.caseId === state.guideCaseId) ? state.guideCaseId : null,
        arrivedCaseId: action.cases.some(entry => entry.caseId === state.arrivedCaseId) ? state.arrivedCaseId : null,
      };
    }
    case 'walk': {
      const layout = state.layout;
      if (!layout || !Number.isFinite(action.azimuthDegrees)) return state;
      const step = stepHangarAvatar(state.avatar, action.key, action.azimuthDegrees, layout);
      if (!step?.accepted) return state;
      return updateAvatarPosition(state, step.position);
    }
    case 'move': {
      if (!state.layout) return state;
      const position = moveHangarAvatar(state.avatar, action.delta, state.layout);
      return position ? updateAvatarPosition(state, position) : state;
    }
    case 'guide': {
      const marker = state.cases.some(entry => entry.caseId === action.caseId)
        ? state.layout?.markers.find(candidate => candidate.caseId === action.caseId)
        : undefined;
      if (!marker) return state;
      const next = {
        ...state,
        guideCaseId: marker.caseId,
        selectedCaseId: marker.caseId,
        selectedObjectId: marker.aircraftId,
        dossiersOpen: false,
        arrivedCaseId: null,
      };
      return isAtMarker(state.avatar, marker) && !state.dismissedArrivalCaseIds.includes(marker.caseId)
        ? arrive(next, marker)
        : next;
    }
    case 'clearGuide':
      return state.guideCaseId ? { ...state, guideCaseId: null } : state;
    case 'dismissArrival': {
      if (!state.arrivedCaseId) return state;
      const marker = state.layout?.markers.find(candidate => candidate.caseId === state.arrivedCaseId);
      return {
        ...state,
        dismissedArrivalCaseIds: marker && isAtMarker(state.avatar, marker)
          ? [...new Set([...state.dismissedArrivalCaseIds, marker.caseId])]
          : state.dismissedArrivalCaseIds,
        arrivedCaseId: null,
      };
    }
    case 'openDossiers':
      return state.dossiersOpen ? state : { ...state, dossiersOpen: true };
    case 'closeDossiers':
      return state.dossiersOpen ? { ...state, dossiersOpen: false } : state;
    case 'selectFleet': {
      const entry = state.cases.find(candidate => candidate.caseId === action.caseId);
      return entry ? { ...state, selectedCaseId: entry.caseId, selectedObjectId: entry.aircraftId } : state;
    }
    case 'selectObject': {
      const entry = state.cases.find(candidate => candidate.caseId === action.caseId);
      return entry?.objectIds.includes(action.objectId)
        ? { ...state, selectedCaseId: entry.caseId, selectedObjectId: action.objectId }
        : state;
    }
    case 'setMode': {
      const mode = action.mode === 'follow' ? 'walk' : action.mode;
      if (!['working', 'overview', 'walk', 'inspect'].includes(mode)) return state;
      return mode === state.mode ? state : { ...state, mode };
    }
    case 'setFollow': {
      const mode = action.enabled ? 'walk' : 'working';
      return mode === state.mode ? state : { ...state, mode };
    }
    case 'reset':
      return createHangarInteractionState(state.layout, state.cases);
    default:
      return state;
  }
}
