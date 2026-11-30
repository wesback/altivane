import * as THREE from 'three';
import { HANGAR_CAMERA_FOV, HANGAR_CAMERA_NEAR } from './cameraConfig';
import type { HangarCameraMode } from './interactionState';
import type { HangarLayout } from './layoutValidator';
import type { HangarPoint } from './walkController';

/** World-space bounds measured from the built scene and the validated floor. */
export type HangarCameraBounds = {
  rack: THREE.Box3;
  human: THREE.Box3;
  marker: THREE.Box3;
  floorCorners: THREE.Vector3[];
  aircraft: THREE.Box3 | null;
};

/** A fitted camera distance and its permitted user-zoom interval. */
export type HangarCameraPose = {
  target: { x: number; y: number; z: number };
  radius: number;
  azimuthDegrees: number;
  polarDegrees: number;
  minRadius: number;
  maxRadius: number;
  status: 'fitted' | 'limited';
};

type Stage = { width: number; height: number };
type ProjectedPoint = { right: number; up: number; depthOffset: number; human: boolean };
type Projection = { minX: number; maxX: number; minY: number; maxY: number; humanHeight: number };

function boxFor(root: THREE.Object3D, names: string[]): THREE.Box3 | null {
  const bounds = new THREE.Box3();
  for (const name of names) {
    const node = root.getObjectByName(name);
    if (!node) return null;
    bounds.union(new THREE.Box3().setFromObject(node));
  }
  return bounds.isEmpty() ? null : bounds;
}

/**
 * Measures rendered geometry, excluding the avatar's locator ring from the human bounds.
 * Returns null if any required scene object is missing.
 */
export function measureHangarCameraBounds(
  root: THREE.Object3D,
  layout: HangarLayout,
  avatarPosition: HangarPoint,
  selectedCaseId: string | null,
): HangarCameraBounds | null {
  root.updateMatrixWorld(true);
  const rack = boxFor(root, [
    'RackFrame',
    ...['Technical', 'Maintenance', 'Finance', 'Records', 'Contracts'].map(name => `RackUnit${name}`),
    ...[0, 1, 2, 3, 4].map(index => `RackLed${index}`),
  ]);
  const avatar = root.getObjectByName('Avatar');
  if (!rack || !avatar) return null;
  const human = new THREE.Box3();
  avatar.traverse(node => {
    if (node instanceof THREE.Mesh && node.name !== 'AvatarLocator') human.union(new THREE.Box3().setFromObject(node));
  });
  if (human.isEmpty()) return null;
  const avatarWorld = avatar.getWorldPosition(new THREE.Vector3());
  human.translate(new THREE.Vector3(avatarPosition.x - avatarWorld.x, 0, avatarPosition.z - avatarWorld.z));
  const visibleAircraft = layout.aircraft.filter(candidate =>
    !!root.getObjectByName(`Case${candidate.caseId.slice(-1).toUpperCase()}`));
  const nearest = visibleAircraft.reduce<(typeof visibleAircraft)[number] | null>((best, candidate) =>
    !best ||
    Math.hypot(candidate.marker.x - avatarPosition.x, candidate.marker.z - avatarPosition.z) <
    Math.hypot(best.marker.x - avatarPosition.x, best.marker.z - avatarPosition.z) ? candidate : best, null);
  const marker = nearest ? boxFor(root, [`FloorMarker${nearest.caseId.slice(-1).toUpperCase()}`]) : rack.clone();
  if (!marker) return null;
  const selected = layout.aircraft.find(candidate => candidate.caseId === selectedCaseId);
  const aircraft = selected ? boxFor(root, [`Aircraft${selected.caseId.slice(-1).toUpperCase()}`]) : null;
  return {
    rack,
    human,
    marker,
    floorCorners: layout.floorPolygon.map(point => new THREE.Vector3(point.x, layout.floorSlab.topY, point.z)),
    aircraft,
  };
}

function corners(box: THREE.Box3): THREE.Vector3[] {
  const result: THREE.Vector3[] = [];
  for (const x of [box.min.x, box.max.x]) {
    for (const y of [box.min.y, box.max.y]) {
      for (const z of [box.min.z, box.max.z]) result.push(new THREE.Vector3(x, y, z));
    }
  }
  return result;
}

function coordinates(points: Array<{ point: THREE.Vector3; human: boolean }>, target: THREE.Vector3, azimuth: number, polar: number): ProjectedPoint[] {
  const a = THREE.MathUtils.degToRad(azimuth);
  const p = THREE.MathUtils.degToRad(polar);
  const sa = Math.sin(a), ca = Math.cos(a), sp = Math.sin(p), cp = Math.cos(p);
  return points.map(({ point, human }) => {
    const x = point.x - target.x, y = point.y - target.y, z = point.z - target.z;
    return {
      right: x * ca + z * sa,
      up: x * cp * sa + y * sp - z * cp * ca,
      depthOffset: -x * sp * sa + y * cp + z * sp * ca,
      human,
    };
  });
}

function minimumRadius(points: ProjectedPoint[], aspect: number): number {
  const tangent = Math.tan(THREE.MathUtils.degToRad(HANGAR_CAMERA_FOV / 2));
  return Math.max(...points.map(point => point.depthOffset + Math.max(
    HANGAR_CAMERA_NEAR + 0.001,
    Math.abs(point.right) / (tangent * aspect * 0.9),
    Math.abs(point.up) / (tangent * 0.9),
  )), HANGAR_CAMERA_NEAR + 0.001);
}

function project(points: ProjectedPoint[], radius: number, aspect: number): Projection {
  const tangent = Math.tan(THREE.MathUtils.degToRad(HANGAR_CAMERA_FOV / 2));
  let minX = Infinity, maxX = -Infinity, minY = Infinity, maxY = -Infinity;
  let humanMinY = Infinity, humanMaxY = -Infinity;
  for (const point of points) {
    const depth = radius - point.depthOffset;
    const x = point.right / (depth * tangent * aspect);
    const y = point.up / (depth * tangent);
    minX = Math.min(minX, x); maxX = Math.max(maxX, x);
    minY = Math.min(minY, y); maxY = Math.max(maxY, y);
    if (point.human) { humanMinY = Math.min(humanMinY, y); humanMaxY = Math.max(humanMaxY, y); }
  }
  return { minX, maxX, minY, maxY, humanHeight: (humanMaxY - humanMinY) / 2 };
}

function pose(target: THREE.Vector3, radius: number, azimuthDegrees: number, polarDegrees: number, status: HangarCameraPose['status']): HangarCameraPose {
  return {
    target: { x: target.x, y: target.y, z: target.z },
    radius,
    azimuthDegrees,
    polarDegrees,
    minRadius: radius * 0.8,
    maxRadius: radius * 1.4,
    status,
  };
}

function outside(value: number, min: number, max: number): number {
  return Math.max(0, min - value, value - max);
}

function workingFit(bounds: HangarCameraBounds, aspect: number): HangarCameraPose {
  const box = bounds.rack.clone().union(bounds.human).union(bounds.marker);
  const target = box.getCenter(new THREE.Vector3());
  const points = [
    ...corners(bounds.rack).map(point => ({ point, human: false })),
    ...corners(bounds.human).map(point => ({ point, human: true })),
    ...corners(bounds.marker).map(point => ({ point, human: false })),
  ];
  let best: { score: number; pose: HangarCameraPose } | null = null;
  for (let azimuth = -180; azimuth <= 180; azimuth += 15) {
    for (let polar = 15; polar <= 85; polar += 10) {
      const projected = coordinates(points, target, azimuth, polar);
      const minimum = minimumRadius(projected, aspect);
      for (let step = 0; step <= 24; step += 1) {
        const radius = minimum * (1 + step * 0.025);
        const result = project(projected, radius, aspect);
        const width = (result.maxX - result.minX) / 2;
        const height = (result.maxY - result.minY) / 2;
        const violation = outside(width, 0.6, 0.92) + outside(height, 0.45, 0.85) + outside(result.humanHeight, 0.06, 0.16);
        const cameraZ = target.z + radius * Math.sin(THREE.MathUtils.degToRad(polar)) * Math.cos(THREE.MathUtils.degToRad(azimuth));
        const backOfRack = cameraZ >= bounds.rack.min.z;
        // Among poses that satisfy the occupancy bounds, prefer an oblique view over a map-like one from overhead.
        const score = violation * 100 + (backOfRack ? 10 : 0) +
          Math.abs(width - 0.72) + Math.abs(height - 0.6) + Math.abs(result.humanHeight - 0.11) + (85 - polar) * 0.006;
        if (!best || score < best.score) best = { score, pose: pose(target, radius, azimuth, polar, violation < 1e-9 ? 'fitted' : 'limited') };
      }
    }
  }
  if (!best) throw new Error('Unable to fit Working camera bounds');
  return best.pose;
}

function singleFit(points: THREE.Vector3[], target: THREE.Vector3, aspect: number, azimuth: number, polar: number, kind: 'overview' | 'walk' | 'inspect'): HangarCameraPose {
  const projected = coordinates(points.map(point => ({ point, human: kind === 'walk' })), target, azimuth, polar);
  const minimum = minimumRadius(projected, aspect);
  let radius = minimum * 1.001;
  const desired = kind === 'walk' ? 0.15 : 0.6;
  if (kind !== 'overview') {
    const size = (value: number) => {
      const result = project(projected, value, aspect);
      return kind === 'walk' ? result.humanHeight : Math.max(result.maxX - result.minX, result.maxY - result.minY) / 2;
    };
    if (size(radius) > desired) {
      let high = radius;
      while (size(high) > desired) high *= 2;
      let low = radius;
      for (let index = 0; index < 32; index += 1) {
        const middle = (low + high) / 2;
        if (size(middle) > desired) low = middle; else high = middle;
      }
      radius = high;
    }
    const achieved = size(radius);
    const limited = kind === 'walk' ? outside(achieved, 0.08, 0.22) : outside(achieved, 0.35, 0.75);
    return pose(target, radius, azimuth, polar, limited > 1e-9 ? 'limited' : 'fitted');
  }
  return pose(target, radius, azimuth, polar, 'fitted');
}

/**
 * Fits the measured scene to the stage; invalid sizes or modes retain the previous pose.
 * `limited` means the inset is preserved but an occupancy target could not be met.
 */
export function fitHangarCamera(mode: HangarCameraMode | string, bounds: HangarCameraBounds, stage: Stage, previous: HangarCameraPose | null): HangarCameraPose | null {
  if (!Number.isFinite(stage.width) || stage.width <= 0 || !Number.isFinite(stage.height) || stage.height <= 0 ||
      !['working', 'overview', 'walk', 'inspect'].includes(mode)) return previous;
  const aspect = stage.width / stage.height;
  if (!Number.isFinite(aspect) || aspect <= 0) return previous;
  if (mode === 'working') return workingFit(bounds, aspect);
  if (mode === 'overview') {
    const target = new THREE.Box3().setFromPoints(bounds.floorCorners).getCenter(new THREE.Vector3());
    return singleFit(bounds.floorCorners, target, aspect, 0, 45, 'overview');
  }
  if (mode === 'walk') return singleFit(corners(bounds.human), bounds.human.getCenter(new THREE.Vector3()), aspect, 0, 68, 'walk');
  if (!bounds.aircraft) return previous;
  return singleFit(corners(bounds.aircraft), bounds.aircraft.getCenter(new THREE.Vector3()), aspect, 35, 55, 'inspect');
}

/** Clamps a positive requested distance to 0.8–1.4 times the fitted distance. */
export function clampHangarZoom(radius: number, fit: HangarCameraPose): number {
  if (!Number.isFinite(radius) || radius <= 0) throw new RangeError('Camera distance must be finite and positive');
  return Math.max(fit.minRadius, Math.min(fit.maxRadius, radius));
}
