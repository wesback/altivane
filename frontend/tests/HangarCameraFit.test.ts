import { afterAll, describe, expect, it } from 'vitest';
import * as THREE from 'three';
import manifest from '../src/hangar/sceneManifest.json';
import { HANGAR_CAMERA_FOV, HANGAR_CAMERA_NEAR, applyHangarOwnedCamera } from '../src/hangar/HangarCanvasAdapter';
import { clampHangarZoom, fitHangarCamera, measureHangarCameraBounds, type HangarCameraPose } from '../src/hangar/cameraFit';
import { buildHangarAircraftSceneGroups, disposeHangarSceneGroup } from '../src/hangar/sceneBuilder';
import { validateHangarLayout } from '../src/hangar/layoutValidator';

const scene = buildHangarAircraftSceneGroups(manifest)!;
const validation = validateHangarLayout(manifest);
if (!validation.ok) throw new Error(validation.reason);
const layout = validation.layout;
const stageProfiles = [{ width: 1280, height: 720 }, { width: 1440, height: 1100 }, { width: 390, height: 844 }];
const boundsFor = (caseId: string) => {
  const bounds = measureHangarCameraBounds(scene, layout, layout.avatarStart, caseId);
  if (!bounds) throw new Error('Scene bounds are missing');
  return bounds;
};

function cameraFor(pose: HangarCameraPose, width: number, height: number) {
  const camera = new THREE.PerspectiveCamera(HANGAR_CAMERA_FOV, width / height, HANGAR_CAMERA_NEAR, 1000);
  applyHangarOwnedCamera(camera, pose.radius, pose.azimuthDegrees, pose.polarDegrees, pose.target);
  camera.updateMatrixWorld(true);
  return camera;
}

function projected(camera: THREE.PerspectiveCamera, box: THREE.Box3) {
  const points: THREE.Vector3[] = [];
  for (const x of [box.min.x, box.max.x]) {
    for (const y of [box.min.y, box.max.y]) {
      for (const z of [box.min.z, box.max.z]) points.push(new THREE.Vector3(x, y, z).project(camera));
    }
  }
  return {
    minX: Math.min(...points.map(point => point.x)),
    maxX: Math.max(...points.map(point => point.x)),
    minY: Math.min(...points.map(point => point.y)),
    maxY: Math.max(...points.map(point => point.y)),
    minZ: Math.min(...points.map(point => point.z)),
    maxZ: Math.max(...points.map(point => point.z)),
  };
}

function expectInset(projection: ReturnType<typeof projected>) {
  expect(projection.minX).toBeGreaterThanOrEqual(-0.9 - 1e-6);
  expect(projection.maxX).toBeLessThanOrEqual(0.9 + 1e-6);
  expect(projection.minY).toBeGreaterThanOrEqual(-0.9 - 1e-6);
  expect(projection.maxY).toBeLessThanOrEqual(0.9 + 1e-6);
  expect(projection.minZ).toBeGreaterThanOrEqual(-1);
  expect(projection.maxZ).toBeLessThanOrEqual(1);
}

afterAll(() => disposeHangarSceneGroup(scene));

describe.each(stageProfiles)('camera fit for $width × $height stage', (stage) => {
  it('frames the actual rack, human and nearest marker in Working', () => {
    const bounds = boundsFor('cp-case-b');
    const pose = fitHangarCamera('working', bounds, stage, null);
    expect(pose?.status).toBe('fitted');
    if (!pose) throw new Error('Working fit failed');
    const camera = cameraFor(pose, stage.width, stage.height);
    expect(camera.position.z).toBeLessThan(bounds.rack.min.z);
    expect(bounds.marker.getCenter(new THREE.Vector3()).x).toBeCloseTo(-4);
    expect(bounds.marker.getCenter(new THREE.Vector3()).z).toBeCloseTo(9);
    const combined = bounds.rack.clone().union(bounds.human).union(bounds.marker);
    const full = projected(camera, combined);
    for (const box of [bounds.rack, bounds.human, bounds.marker]) expectInset(projected(camera, box));
    const projections = [bounds.rack, bounds.human, bounds.marker].map(box => projected(camera, box));
    const width = (Math.max(...projections.map(value => value.maxX)) - Math.min(...projections.map(value => value.minX))) / 2;
    const height = (Math.max(...projections.map(value => value.maxY)) - Math.min(...projections.map(value => value.minY))) / 2;
    const human = projected(camera, bounds.human);
    expect(width).toBeGreaterThanOrEqual(0.60);
    expect(width).toBeLessThanOrEqual(0.92);
    expect(height).toBeGreaterThanOrEqual(0.45);
    expect(height).toBeLessThanOrEqual(0.85);
    expect((human.maxY - human.minY) / 2).toBeGreaterThanOrEqual(0.06);
    expect((human.maxY - human.minY) / 2).toBeLessThanOrEqual(0.16);
    expect(full.minZ).toBeGreaterThanOrEqual(-1);
  });

  it('keeps the complete walkable floor within the Overview inset', () => {
    const bounds = boundsFor('cp-case-b');
    const pose = fitHangarCamera('overview', bounds, stage, null);
    if (!pose) throw new Error('Overview fit failed');
    const camera = cameraFor(pose, stage.width, stage.height);
    for (const corner of bounds.floorCorners) {
      const point = corner.clone().project(camera);
      expect(Math.abs(point.x)).toBeLessThanOrEqual(0.9 + 1e-6);
      expect(Math.abs(point.y)).toBeLessThanOrEqual(0.9 + 1e-6);
      expect(point.z).toBeGreaterThanOrEqual(-1);
      expect(point.z).toBeLessThanOrEqual(1);
    }
  });

  it('keeps the human at the required Walk scale', () => {
    const bounds = boundsFor('cp-case-b');
    const pose = fitHangarCamera('walk', bounds, stage, null);
    if (!pose) throw new Error('Walk fit failed');
    const human = projected(cameraFor(pose, stage.width, stage.height), bounds.human);
    expectInset(human);
    expect((human.maxY - human.minY) / 2).toBeGreaterThanOrEqual(0.08);
    expect((human.maxY - human.minY) / 2).toBeLessThanOrEqual(0.22);
  });

  it.each(['cp-case-a', 'cp-case-b', 'cp-case-c'])('fits aircraft %s without clipping', (caseId) => {
    const bounds = boundsFor(caseId);
    const pose = fitHangarCamera('inspect', bounds, stage, null);
    if (!pose || !bounds.aircraft) throw new Error('Inspect fit failed');
    const projection = projected(cameraFor(pose, stage.width, stage.height), bounds.aircraft);
    expectInset(projection);
    const largest = Math.max(projection.maxX - projection.minX, projection.maxY - projection.minY) / 2;
    expect(largest).toBeGreaterThanOrEqual(0.35);
    expect(largest).toBeLessThanOrEqual(0.75);
    expect(clampHangarZoom(pose.radius * 0.5, pose)).toBeCloseTo(pose.radius * 0.8);
    expect(clampHangarZoom(pose.radius * 2, pose)).toBeCloseTo(pose.radius * 1.4);
  });
});

it('retains the previous pose for invalid stage sizes or modes', () => {
  const bounds = boundsFor('cp-case-b');
  const previous = fitHangarCamera('working', bounds, stageProfiles[0], null);
  if (!previous) throw new Error('Working fit failed');
  for (const stage of [
    { width: 0, height: 720 }, { width: 1280, height: -1 }, { width: Number.NaN, height: 720 },
    { width: Number.MIN_VALUE, height: Number.MAX_VALUE },
  ]) expect(fitHangarCamera('working', bounds, stage, previous)).toBe(previous);
  expect(fitHangarCamera('unknown', bounds, stageProfiles[0], previous)).toBe(previous);
  expect(() => clampHangarZoom(Number.NaN, previous)).toThrow('Camera distance must be finite and positive');
});
