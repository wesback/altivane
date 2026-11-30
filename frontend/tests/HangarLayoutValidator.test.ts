import { describe, expect, it } from 'vitest';
import * as THREE from 'three';
import manifest from '../src/hangar/sceneManifest.json';
import { HANGAR_MANIFEST_ERROR, validateHangarRackAvatarManifest } from '../src/hangar/dataRoomAdapter';
import { createHangarPlayLayout } from '../src/hangar/hangarPlay';
import { validateHangarLayout } from '../src/hangar/layoutValidator';
import { planHangarRoute } from '../src/hangar/routePlanner';
import { buildHangarAircraftSceneGroups, disposeHangarSceneGroup } from '../src/hangar/sceneBuilder';

const clone = () => structuredClone(manifest);

describe('hangar layout validation', () => {
  it('uses the entry-side manifest for the rack, walk start and all reachable markers', () => {
    const result = validateHangarLayout(manifest);
    expect(result.ok).toBe(true);
    if (!result.ok) throw new Error(result.reason);

    expect(result.layout.rack).toEqual({
      footprint: { minX: -1, maxX: 1, minZ: 20, maxZ: 22 },
      height: 2.2,
      frontZ: 20,
    });
    expect(result.layout.interactionCircle).toEqual({ centre: { x: 0, z: 18.5 }, radius: 1.5 });
    expect(result.layout.avatarStart).toEqual({ x: -4, z: 18.5 });

    const play = createHangarPlayLayout(manifest);
    for (const origin of [play.start, play.rackZone.centre]) {
      for (const marker of play.markers) {
        expect(planHangarRoute(origin, marker.marker, play.config).status).toBe('route');
      }
    }

    const scene = buildHangarAircraftSceneGroups(manifest);
    expect(scene).not.toBeNull();
    if (!scene) throw new Error('Scene was not built');
    const units = manifest.rack.units.map(unit => scene.getObjectByName(unit.node));
    expect(units.every(unit => unit instanceof THREE.Mesh)).toBe(true);
    expect(units.map(unit => unit?.name)).toEqual([
      'RackUnitTechnical', 'RackUnitMaintenance', 'RackUnitFinance', 'RackUnitRecords', 'RackUnitContracts',
    ]);
    for (let index = 1; index < units.length; index += 1) {
      expect(units[index - 1]!.position.y).toBeGreaterThan(units[index]!.position.y);
    }
    for (const [index, unit] of units.entries()) {
      expect(unit?.position.z).toBeLessThan(20);
      expect(scene.getObjectByName(`RackLed${index}`)?.position.z).toBeLessThan(20);
      expect(scene.getObjectByName(`${manifest.rack.units[index].node}LabelAnchor`)?.position.y).toBe(unit?.position.y);
    }
    expect(scene.getObjectByName('RackDataRoomLabelAnchor')?.position.y).toBeGreaterThan(2.2);
    disposeHangarSceneGroup(scene);
  });

  it.each([
    ['rack_outside_floor', (value: typeof manifest) => {
      value.layout.rack.footprint.minX = 44;
      value.layout.rack.footprint.maxX = 46;
    }],
    ['rack_intersects_aircraft', (value: typeof manifest) => {
      value.layout.rack.footprint = { minX: -5, maxX: -3, minZ: -4, maxZ: -2 };
      value.layout.rack.frontZ = -4;
    }],
    ['start_not_walkable', (value: typeof manifest) => {
      value.layout.avatarStart = { x: -4, z: -2 };
    }],
    ['marker_unreachable', (value: typeof manifest) => {
      value.layout.aircraft[1].marker = { x: -4, z: -2 };
    }],
    ['interaction_intersects_aircraft', (value: typeof manifest) => {
      value.layout.interactionCircle.centre = { x: -4, z: 7.5 };
    }],
  ])('rejects %s and uses the existing manifest-error path', (reason, mutate) => {
    const invalid = clone();
    mutate(invalid);
    expect(validateHangarLayout(invalid)).toEqual({ ok: false, reason });
    expect(validateHangarRackAvatarManifest(invalid)).toEqual({ valid: false, reason: HANGAR_MANIFEST_ERROR });
    expect(buildHangarAircraftSceneGroups(invalid)).toBeNull();
    expect(() => createHangarPlayLayout(invalid)).toThrow(HANGAR_MANIFEST_ERROR);
  });

  it('propagates a valid changed rack and zone to both walking and rendering', () => {
    const changed = clone();
    changed.layout.rack.footprint.minX += 2;
    changed.layout.rack.footprint.maxX += 2;
    changed.layout.interactionCircle.centre.x += 2;
    expect(validateHangarLayout(changed).ok).toBe(true);

    const play = createHangarPlayLayout(changed);
    const scene = buildHangarAircraftSceneGroups(changed);
    expect(play.rackZone.centre).toEqual({ x: 2, z: 18.5 });
    expect(play.config.rackFootprints?.[0].minX).toBe(1);
    expect(scene?.getObjectByName('RackFrame')?.position.x).toBe(2);
    expect(scene?.getObjectByName('RackInteractionPad')?.position.x).toBe(2);
    disposeHangarSceneGroup(scene);
  });

  it('rejects malformed or non-finite layout values instead of using defaults', () => {
    const invalid = clone();
    invalid.layout.avatarStart.x = Number.NaN;
    expect(validateHangarLayout(invalid)).toEqual({ ok: false, reason: 'malformed_layout' });
    expect(validateHangarLayout(null)).toEqual({ ok: false, reason: 'malformed_layout' });
  });

  it('reuses unchanged validation and invalidates the cache after a layout change', () => {
    const value = clone();
    const first = validateHangarLayout(value);
    expect(first.ok).toBe(true);
    expect(validateHangarLayout(value)).toBe(first);
    value.layout.avatarStart.x = -4.5;
    const changed = validateHangarLayout(value);
    expect(changed.ok).toBe(true);
    expect(changed).not.toBe(first);
    value.layout.avatarStart.x = Number.NaN;
    expect(validateHangarLayout(value)).toEqual({ ok: false, reason: 'malformed_layout' });
  });
});
