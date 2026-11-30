import manifestDefault from './sceneManifest.json';
import { planHangarRoute } from './routePlanner';
import {
  distancePointToSegment,
  isHangarWalkStepAllowed,
  pointInHangarPolygon,
  type HangarPoint,
  type HangarWalkConfig,
} from './walkController';

export const HANGAR_MANIFEST_ERROR = 'scene_manifest_invalid';

type Footprint = { minX: number; maxX: number; minZ: number; maxZ: number };
type AircraftLayout = {
  caseId: string;
  centre: HangarPoint;
  dimensions: { length: number; span: number; height: number };
  footprint: Footprint;
  marker: HangarPoint;
};

/** The scene coordinates shared by rendering, walking and route planning. */
export type HangarLayout = {
  floorPolygon: HangarPoint[];
  floorSlab: { width: number; height: number; depth: number; topY: number };
  aircraft: AircraftLayout[];
  rack: { footprint: Footprint; height: number; frontZ: number };
  interactionCircle: { centre: HangarPoint; radius: number };
  avatarStart: HangarPoint;
  cameraBox: { minX: number; maxX: number; minY: number; maxY: number; minZ: number; maxZ: number };
};

type ModelMapping = { caseId: string; nodes: { objectIds: string[] } };
type LayoutFailure =
  | 'malformed_layout'
  | 'rack_outside_floor'
  | 'rack_intersects_aircraft'
  | 'interaction_outside_floor'
  | 'interaction_intersects_aircraft'
  | 'interaction_not_walkable'
  | 'start_not_walkable'
  | 'marker_unreachable';

/** A rejected layout identifies the failing invariant without exposing scene data. */
export type HangarLayoutResult =
  | { ok: true; layout: HangarLayout; models: ModelMapping[]; config: HangarWalkConfig }
  | { ok: false; reason: LayoutFailure };

const isRecord = (value: unknown): value is Record<string, unknown> =>
  typeof value === 'object' && value !== null && !Array.isArray(value);
const isNumber = (value: unknown): value is number => typeof value === 'number' && Number.isFinite(value);
const isPoint = (value: unknown): value is HangarPoint =>
  isRecord(value) && isNumber(value.x) && isNumber(value.z);
const isFootprint = (value: unknown): value is Footprint =>
  isRecord(value) && isNumber(value.minX) && isNumber(value.maxX) && value.minX < value.maxX &&
  isNumber(value.minZ) && isNumber(value.maxZ) && value.minZ < value.maxZ;

function isAircraftLayout(value: unknown): value is AircraftLayout {
  return isRecord(value) && typeof value.caseId === 'string' && value.caseId.length > 0 &&
    isPoint(value.centre) && isPoint(value.marker) && isFootprint(value.footprint) &&
    isRecord(value.dimensions) && isNumber(value.dimensions.length) && value.dimensions.length > 0 &&
    isNumber(value.dimensions.span) && value.dimensions.span > 0 &&
    isNumber(value.dimensions.height) && value.dimensions.height > 0;
}

function isLayout(value: unknown): value is HangarLayout {
  if (!isRecord(value) || !Array.isArray(value.floorPolygon) || value.floorPolygon.length < 3 ||
      !value.floorPolygon.every(isPoint) || !isRecord(value.floorSlab) ||
      !isNumber(value.floorSlab.width) || value.floorSlab.width <= 0 ||
      !isNumber(value.floorSlab.height) || value.floorSlab.height <= 0 ||
      !isNumber(value.floorSlab.depth) || value.floorSlab.depth <= 0 ||
      !isNumber(value.floorSlab.topY) || !Array.isArray(value.aircraft) ||
      value.aircraft.length !== 3 || !value.aircraft.every(isAircraftLayout) ||
      !isRecord(value.rack) || !isFootprint(value.rack.footprint) ||
      !isNumber(value.rack.height) || value.rack.height <= 0 ||
      !isNumber(value.rack.frontZ) || value.rack.frontZ !== value.rack.footprint.minZ ||
      !isRecord(value.interactionCircle) || !isPoint(value.interactionCircle.centre) ||
      !isNumber(value.interactionCircle.radius) || value.interactionCircle.radius <= 0 ||
      !isPoint(value.avatarStart) || !isRecord(value.cameraBox)) return false;
  const box = value.cameraBox;
  return isNumber(box.minX) && isNumber(box.maxX) && box.minX < box.maxX &&
    isNumber(box.minY) && isNumber(box.maxY) && box.minY < box.maxY &&
    isNumber(box.minZ) && isNumber(box.maxZ) && box.minZ < box.maxZ;
}

function isModelMapping(value: unknown): value is ModelMapping {
  return isRecord(value) && typeof value.caseId === 'string' && isRecord(value.nodes) &&
    Array.isArray(value.nodes.objectIds) && value.nodes.objectIds.length > 0 &&
    value.nodes.objectIds.every((id: unknown) => typeof id === 'string' && id.length > 0);
}

function overlaps(a: Footprint, b: Footprint): boolean {
  return a.minX <= b.maxX && a.maxX >= b.minX && a.minZ <= b.maxZ && a.maxZ >= b.minZ;
}

function circleOverlapsFootprint(centre: HangarPoint, radius: number, footprint: Footprint): boolean {
  const dx = Math.max(footprint.minX - centre.x, 0, centre.x - footprint.maxX);
  const dz = Math.max(footprint.minZ - centre.z, 0, centre.z - footprint.maxZ);
  return dx * dx + dz * dz <= radius * radius;
}

function pointHasClearance(point: HangarPoint, radius: number, polygon: HangarPoint[]): boolean {
  return pointInHangarPolygon(point, polygon) && polygon.every((corner, index) =>
    distancePointToSegment(point, corner, polygon[(index + 1) % polygon.length]) >= radius);
}

const cache = new WeakMap<object, { signature: string; result: Extract<HangarLayoutResult, { ok: true }> }>();

/**
 * Validates the shared manifest layout and verifies routes from both entry points.
 *
 * Successful results are reused only while their coordinate and object-ID inputs are unchanged.
 * Invalid input returns a named reason and must not be used for scene or walk state.
 */
export function validateHangarLayout(input: unknown = manifestDefault): HangarLayoutResult {
  if (!isRecord(input) || !isLayout(input.layout) || !isRecord(input.aircraft) ||
      !Array.isArray(input.aircraft.models) || input.aircraft.models.length !== 3 ||
      !input.aircraft.models.every(isModelMapping)) return { ok: false, reason: 'malformed_layout' };

  const layout = input.layout;
  const models: ModelMapping[] = input.aircraft.models;
  if (new Set(layout.aircraft.map(aircraft => aircraft.caseId)).size !== 3 ||
      models.some((model, index) => model.caseId !== layout.aircraft[index].caseId)) {
    return { ok: false, reason: 'malformed_layout' };
  }

  const signature = JSON.stringify({
    floor: layout.floorPolygon.map(({ x, z }) => [x, z]),
    slab: Object.values(layout.floorSlab),
    aircraft: layout.aircraft.map(aircraft => [
      aircraft.caseId, aircraft.centre.x, aircraft.centre.z,
      aircraft.dimensions.length, aircraft.dimensions.span, aircraft.dimensions.height,
      aircraft.footprint.minX, aircraft.footprint.maxX, aircraft.footprint.minZ, aircraft.footprint.maxZ,
      aircraft.marker.x, aircraft.marker.z,
    ]),
    rack: [layout.rack.footprint.minX, layout.rack.footprint.maxX, layout.rack.footprint.minZ,
      layout.rack.footprint.maxZ, layout.rack.height, layout.rack.frontZ],
    interaction: [layout.interactionCircle.centre.x, layout.interactionCircle.centre.z, layout.interactionCircle.radius],
    start: [layout.avatarStart.x, layout.avatarStart.z],
    camera: Object.values(layout.cameraBox),
    models: models.map(model => [model.caseId, ...model.nodes.objectIds]),
  });
  const cached = cache.get(input);
  if (cached?.signature === signature) return cached.result;

  const rack = layout.rack.footprint;
  const corners = [
    { x: rack.minX, z: rack.minZ }, { x: rack.maxX, z: rack.minZ },
    { x: rack.maxX, z: rack.maxZ }, { x: rack.minX, z: rack.maxZ },
  ];
  if (!corners.every(point => pointInHangarPolygon(point, layout.floorPolygon))) {
    return { ok: false, reason: 'rack_outside_floor' };
  }
  if (layout.aircraft.some(aircraft => overlaps(rack, aircraft.footprint))) {
    return { ok: false, reason: 'rack_intersects_aircraft' };
  }

  const zone = layout.interactionCircle;
  if (!pointHasClearance(zone.centre, zone.radius, layout.floorPolygon)) {
    return { ok: false, reason: 'interaction_outside_floor' };
  }
  if (layout.aircraft.some(aircraft => circleOverlapsFootprint(zone.centre, zone.radius, aircraft.footprint))) {
    return { ok: false, reason: 'interaction_intersects_aircraft' };
  }

  const config: HangarWalkConfig = {
    walkablePolygon: layout.floorPolygon.map(point => ({ ...point })),
    aircraftFootprints: layout.aircraft.map(aircraft => ({ ...aircraft.footprint, ...aircraft.centre })),
    rackFootprints: [{ ...rack, x: (rack.minX + rack.maxX) / 2, z: (rack.minZ + rack.maxZ) / 2 }],
    avatarRadius: 0.3,
  };
  if (!isHangarWalkStepAllowed(zone.centre, zone.centre, config)) {
    return { ok: false, reason: 'interaction_not_walkable' };
  }
  if (!isHangarWalkStepAllowed(layout.avatarStart, layout.avatarStart, config)) {
    return { ok: false, reason: 'start_not_walkable' };
  }
  for (const aircraft of layout.aircraft) {
    if (!isHangarWalkStepAllowed(aircraft.marker, aircraft.marker, config) ||
        [layout.avatarStart, zone.centre].some(origin => !planHangarRoute(origin, aircraft.marker, config).reachable)) {
      return { ok: false, reason: 'marker_unreachable' };
    }
  }

  const result: Extract<HangarLayoutResult, { ok: true }> = { ok: true, layout, models, config };
  cache.set(input, { signature, result });
  return result;
}
