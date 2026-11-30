import { describe, expect, it } from 'vitest';
import { createHangarPlayLayout } from '../src/hangar/hangarPlay';
import {
  createHangarInteractionState,
  hangarInteractionReducer,
  type HangarDossierOrigin,
  type HangarInteractionState,
} from '../src/hangar/interactionState';

const layout = createHangarPlayLayout();
const at = (x: number, z: number) => createHangarInteractionState({ ...layout, start: { x, z } });
const walk = (state: HangarInteractionState, key: string) =>
  hangarInteractionReducer(state, { type: 'walk', key, azimuthDegrees: 0 });

describe('hangar interaction state', () => {
  it('starts in Working with the manifest avatar and no transient panels or selection', () => {
    expect(createHangarInteractionState(layout)).toMatchObject({
      mode: 'working', avatar: { x: -4, z: 18.5 }, guideCaseId: null,
      selectedCaseId: null, selectedObjectId: null, dossiersOpen: false,
      arrivedCaseId: null, dismissedArrivalCaseIds: [],
    });
  });

  it('arrives at B without a guide when walking into its marker radius', () => {
    const result = walk(at(-4, 11), 'ArrowUp');
    expect(result).toMatchObject({
      avatar: { x: -4, z: 10.5 }, arrivedCaseId: 'cp-case-b', guideCaseId: null,
      selectedCaseId: 'cp-case-b', selectedObjectId: 'SYN-CP-B-AIR-001',
    });
  });

  it('clears the guide and arrives when walking into the guided marker', () => {
    const guided = hangarInteractionReducer(at(25, 20), { type: 'guide', caseId: 'cp-case-c' });
    expect(guided.guideCaseId).toBe('cp-case-c');
    const arrived = walk(guided, 'ArrowUp');
    expect(arrived.arrivedCaseId).toBe('cp-case-c');
    expect(arrived.guideCaseId).toBeNull();
  });

  it('latches a dismissed marker until the avatar leaves and re-enters it', () => {
    const arrived = walk(at(-4, 11), 'ArrowUp');
    const dismissed = hangarInteractionReducer(arrived, { type: 'dismissArrival' });
    const inside = walk(dismissed, 'ArrowUp');
    expect(inside.arrivedCaseId).toBeNull();
    expect(inside.dismissedArrivalCaseIds).toEqual(['cp-case-b']);
    const stillInside = walk(inside, 'ArrowDown');
    expect(stillInside.arrivedCaseId).toBeNull();
    const outside = walk(stillInside, 'ArrowDown');
    expect(outside.dismissedArrivalCaseIds).toEqual([]);
    expect(walk(outside, 'ArrowUp').arrivedCaseId).toBe('cp-case-b');
  });

  it('replaces a guide destination and closes an existing arrival', () => {
    const arrived = walk(at(-4, 11), 'ArrowUp');
    const first = hangarInteractionReducer(arrived, { type: 'guide', caseId: 'cp-case-a' });
    const second = hangarInteractionReducer(first, { type: 'guide', caseId: 'cp-case-c' });
    expect(second.guideCaseId).toBe('cp-case-c');
    expect(second.arrivedCaseId).toBeNull();
  });

  it('does not latch a marker dismissed after the avatar has already left it', () => {
    const arrived = walk(at(-4, 11), 'ArrowUp');
    const outside = walk(arrived, 'ArrowDown');
    const dismissed = hangarInteractionReducer(outside, { type: 'dismissArrival' });
    expect(dismissed.dismissedArrivalCaseIds).toEqual([]);
    expect(walk(dismissed, 'ArrowUp').arrivedCaseId).toBe('cp-case-b');
  });

  it.each<HangarDossierOrigin>(['rack-click', 'proximity', 'button', 'non3d'])(
    'opens the same dossier state from %s', (origin) => {
      const state = createHangarInteractionState(layout);
      expect(hangarInteractionReducer(state, { type: 'openDossiers', origin }))
        .toEqual({ ...state, dossiersOpen: true });
    },
  );

  it('opens dossiers once on entering the rack zone and can reopen them after leaving', () => {
    let state = createHangarInteractionState(layout);
    for (let index = 0; index < 5; index += 1) state = walk(state, 'ArrowRight');
    expect(state.dossiersOpen).toBe(true);
    state = hangarInteractionReducer(state, { type: 'closeDossiers' });
    state = walk(state, 'ArrowLeft');
    expect(state.dossiersOpen).toBe(false);
    expect(walk(state, 'ArrowRight').dossiersOpen).toBe(true);
  });

  it('selects a fleet case without moving the avatar or changing the camera mode', () => {
    const initial = createHangarInteractionState(layout);
    const result = hangarInteractionReducer(initial, { type: 'selectFleet', caseId: 'cp-case-c' });
    expect(result.selectedCaseId).toBe('cp-case-c');
    expect(result.selectedObjectId).toBe('SYN-CP-C-AIR-001');
    expect(result.avatar).toEqual(initial.avatar);
    expect(result.mode).toBe('working');
    expect(result.arrivedCaseId).toBeNull();
  });

  it('treats Follow as Walk, returns to Working, and resets all transient state', () => {
    const initial = createHangarInteractionState(layout);
    const follow = hangarInteractionReducer(initial, { type: 'setMode', mode: 'follow' });
    expect(follow.mode).toBe('walk');
    const working = hangarInteractionReducer(follow, { type: 'setFollow', enabled: false });
    expect(working.mode).toBe('working');
    const changed = hangarInteractionReducer(working, { type: 'openDossiers', origin: 'button' });
    expect(hangarInteractionReducer(changed, { type: 'reset' })).toEqual(initial);
  });

  it('leaves the state object unchanged for blocked steps, invalid keys and unknown identifiers', () => {
    const blocked = at(-1.5, 20.5);
    expect(walk(blocked, 'ArrowRight')).toBe(blocked);
    expect(walk(blocked, 'KeyW')).toBe(blocked);
    expect(hangarInteractionReducer(blocked, { type: 'guide', caseId: 'outside' })).toBe(blocked);
    expect(hangarInteractionReducer(blocked, { type: 'selectFleet', caseId: 'outside' })).toBe(blocked);
    expect(hangarInteractionReducer(blocked, {
      type: 'selectObject', caseId: 'cp-case-a', objectId: 'SYN-CP-B-AIR-001',
    })).toBe(blocked);
  });
});
