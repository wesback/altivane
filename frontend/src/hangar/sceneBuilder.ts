import * as THREE from 'three';
import manifestDefault from './sceneManifest.json';
import { validateHangarAircraftDescriptor } from './sceneDescriptor';
import { HANGAR_SCENE_THEME } from './sceneTheme';
import { createHangarMaterial as material, HANGAR_FINISH } from './sceneMaterials';
import { buildHangarAircraftGeometry } from './aircraftGeometry';
import { buildHangarAvatar } from './avatarGeometry';
import { HANGAR_HARD_HAT_COLOR } from './dataRoomAdapter';

export const HANGAR_SCENE_BUILDER_ERROR = 'Visible mapping error';
export const HANGAR_ROUTE_ERROR = 'Visible route error';
export const HANGAR_MAX_ROUTE_POINTS = 64;
/** Name of the roof structure group; it is hidden whenever the camera sits above its `userData.roofLine`. */
export const HANGAR_ROOF_GROUP = 'EnvironmentRoof';
export type HangarSceneView = unknown;
export type HangarSelectionHandler = (objectId: string, object: THREE.Object3D) => unknown;

function viewIsValid(view: unknown): boolean {
  if (view == null) return true;
  if (Array.isArray(view)) {
    const ids = view.map((v: any) => v?.caseId ?? v?.id).filter((v: unknown): v is string => typeof v === 'string');
    return ids.length === 3 && new Set(ids).size === 3 && ['cp-case-a', 'cp-case-b', 'cp-case-c'].every(id => ids.includes(id));
  }
  if (typeof view === 'object') {
    const value = view as any;
    if (Object.prototype.hasOwnProperty.call(value, 'route') || Object.prototype.hasOwnProperty.call(value, 'guideLine') || Object.prototype.hasOwnProperty.call(value, 'selectedObjectId') || Object.prototype.hasOwnProperty.call(value, 'selection')) return true;
    const list = Array.isArray(value.cases) ? value.cases : Array.isArray(value.caseList) ? value.caseList : null;
    if (list) return viewIsValid(list);
    const ids = Array.isArray(value.objects) ? value.objects.map((o: any) => o?.caseId).filter((v: unknown): v is string => typeof v === 'string') : [];
    if (ids.length) {
      const unique = new Set(ids);
      if (unique.size !== 3 || !['cp-case-a','cp-case-b','cp-case-c'].every(id => unique.has(id))) return false;
      return value.case?.caseId ? ['cp-case-a','cp-case-b','cp-case-c'].includes(value.case.caseId) : true;
    }
  }
  return false;
}

function addHangarLighting(root: THREE.Group, width: number) {
  const hemisphere = new THREE.HemisphereLight(0xeef4ff, 0x8795a4, 1.05);
  hemisphere.name = 'HangarSkyLight';
  root.add(hemisphere);
  const ambient = new THREE.AmbientLight(0xf6f8ff, 0.3);
  ambient.name = 'HangarAmbientLight';
  root.add(ambient);
  const sources: Array<{ name: string; color: number; intensity: number; position: [number, number, number] }> = [
    { name: 'HangarKeyLight', color: 0xfff8ed, intensity: 2.3, position: [width * 0.4, width * 0.6, width * 0.5] },
    { name: 'HangarFillLight', color: 0xd8eaff, intensity: 1.2, position: [-width * 0.45, width * 0.4, -width * 0.25] },
    { name: 'HangarRimLight', color: 0xffffff, intensity: 0.5, position: [0, width * 0.4, -width * 0.7] },
  ];
  for (const source of sources) {
    const light = new THREE.DirectionalLight(source.color, source.intensity);
    light.name = source.name;
    light.position.set(...source.position);
    root.add(light, light.target);
  }
}

function addHangarEnvironment(root: THREE.Group, m: any) {
  const { width, depth } = m.layout.floorSlab;
  const halfWidth = width / 2, halfDepth = depth / 2, wallHeight = 14;
  const frame = material(HANGAR_SCENE_THEME.rack, false, 1, HANGAR_FINISH.steel);
  const beam = material(HANGAR_SCENE_THEME.rackUnit, false, 1, HANGAR_FINISH.steel);
  const line = material(HANGAR_SCENE_THEME.aircraftTrim, true);
  const safety = material(HANGAR_HARD_HAT_COLOR, true);
  const environment = new THREE.Group();
  environment.name = 'Environment';
  root.add(environment);
  const roof = new THREE.Group();
  roof.name = HANGAR_ROOF_GROUP;
  roof.userData.roofLine = wallHeight - 1;
  environment.add(roof);

  for (let index = 0; index <= 6; index += 1) {
    const x = -halfWidth + width * index / 6;
    box(`EnvironmentBackPost${index}`, [0.7, wallHeight, 0.7], [x, wallHeight / 2, -halfDepth + 0.4], frame, environment);
  }
  for (let index = 0; index <= 4; index += 1) {
    const z = -halfDepth + depth * index / 4;
    for (const side of [-1, 1]) {
      box(`EnvironmentSidePost${side}_${index}`, [0.7, wallHeight, 0.7], [side * (halfWidth - 0.4), wallHeight / 2, z], frame, environment);
    }
    box(`EnvironmentRoofBeam${index}`, [width, 0.35, 0.45], [0, wallHeight + 0.3, z], beam, roof);
  }
  for (const side of [-1, 1]) {
    box(`EnvironmentRoofRail${side}`, [0.4, 0.4, depth], [side * width * 0.25, wallHeight + 0.5, 0], beam, roof);
    box(`EnvironmentSafetySide${side}`, [0.2, 0.03, depth], [side * (halfWidth - 0.65), 0.015, 0], safety, environment);
  }
  box('EnvironmentSafetyBack', [width, 0.03, 0.2], [0, 0.015, -halfDepth + 0.65], safety, environment);
  box('EnvironmentEntranceBeam', [width, 0.8, 0.6], [0, wallHeight, halfDepth], frame, roof);
  for (let index = 1; index < 6; index += 1) {
    const x = -halfWidth + width * index / 6;
    box(`EnvironmentFloorSeamX${index}`, [0.05, 0.02, depth], [x, 0.012, 0], line, environment);
  }
  for (let index = 1; index < 5; index += 1) {
    const z = -halfDepth + depth * index / 5;
    box(`EnvironmentFloorSeamZ${index}`, [width, 0.02, 0.05], [0, 0.012, z], line, environment);
  }
  const guidance = material(HANGAR_SCENE_THEME.floorMarking, true);
  for (const layout of m.layout.aircraft) {
    const start = layout.centre.z + layout.dimensions.length / 2 + 0.5;
    for (let z = start; z + 1 <= halfDepth - 1; z += 2) {
      box(`EnvironmentLeadIn${layout.caseId}_${z}`, [0.25, 0.02, 1], [layout.centre.x, 0.018, z + 0.5], guidance, environment);
    }
  }
}

/** Releases the GPU resources of a scene group built by buildHangarAircraftSceneGroups. */
export function disposeHangarSceneGroup(root: THREE.Object3D | null | undefined) {
  if (!root) return;
  root.traverse(object => {
    if (!(object instanceof THREE.Mesh)) return;
    object.geometry?.dispose();
    const materials = Array.isArray(object.material) ? object.material : [object.material];
    for (const item of materials) item?.dispose?.();
  });
}

function box(name: string, size: [number, number, number], position: [number, number, number], mat: THREE.Material, parent: THREE.Object3D) {
  const mesh = new THREE.Mesh(new THREE.BoxGeometry(...size), mat);
  mesh.name = name; mesh.position.set(...position); parent.add(mesh); return mesh;
}

function sceneSelection(view: unknown): string | null {
  if (!view || typeof view !== 'object') return null;
  const value = view as any;
  const candidates = [value.selectedObjectId, value.selectionObjectId, value.selection?.objectId, value.selection?.id, value.selection?.selectedObjectId, value.selection?.selectedId, value.selected?.objectId, value.selected?.id, value.selectedObject?.objectId, value.selection, value.selectedObject];
  for (const candidate of candidates) {
    if (typeof candidate === 'string') return candidate;
  }
  return null;
}

function sceneRoute(view: unknown): Array<{x:number;z:number}> | null {
  if (!view || typeof view !== 'object') return null;
  const value = view as any;
  const raw = value.route?.points ?? value.route?.route ?? value.guideLine?.points ?? value.guideLine?.route ?? value.route ?? value.points;
  if (!Array.isArray(raw) || raw.length === 0) return null;
  if (raw.length > HANGAR_MAX_ROUTE_POINTS) return null;
  if (raw.some((point: any) => point && (point.objectId != null || point.selectionHandler != null))) return null;
  const points: Array<{x:number;z:number} | null> = raw.map((point: any) => typeof point === 'object' && point && typeof point.x === 'number' && typeof point.z === 'number' ? {x:point.x,z:point.z} : null);
  return points.every((point): point is {x:number;z:number} => point !== null && Number.isFinite(point.x) && Number.isFinite(point.z)) ? points : null;
}

function sceneRouteCandidate(view: unknown): boolean {
  if (!view || typeof view !== 'object') return false;
  const value = view as any;
  const raw = value.route?.points ?? value.route?.route ?? value.guideLine?.points ?? value.guideLine?.route ?? value.route ?? value.points;
  return Array.isArray(raw) && raw.length > 0;
}

function pointInsideFloor(x: number, z: number, m: any): boolean {
  const polygon = m.layout.floorPolygon;
  if (!Array.isArray(polygon) || polygon.length < 3) return false;
  let inside = false;
  for (let i = 0, j = polygon.length - 1; i < polygon.length; j = i++) {
    const a = polygon[i], b = polygon[j];
    if (((a.z > z) !== (b.z > z)) && x < (b.x - a.x) * (z - a.z) / (b.z - a.z || 1e-12) + a.x) inside = !inside;
  }
  return inside;
}

function buildAircraft(layout: any, model: any): THREE.Group {
  const aircraft = buildHangarAircraftGeometry(layout.dimensions, {
    name: model.nodes.aircraft,
    aircraftId: model.nodes.objectIds[0],
    engineName: model.nodes.engine,
    engineId: model.nodes.objectIds[1],
    category: model.category,
  });
  aircraft.position.set(layout.centre.x, 0, layout.centre.z);
  return aircraft;
}

export function buildHangarAircraftSceneGroups(manifest: unknown = manifestDefault, sceneView: HangarSceneView = null, selectionHandler?: HangarSelectionHandler | null): THREE.Group | null {
  const descriptor = validateHangarAircraftDescriptor(manifest);
  if (!descriptor.valid || !viewIsValid(sceneView)) return null;
  const m = manifest as any; const root = new THREE.Group(); root.name = 'HangarAircraftScene';
  const sceneCases = sceneView && typeof sceneView === 'object' && !Array.isArray(sceneView)
    ? (sceneView as { cases?: unknown }).cases : null;
  const visibleCases = Array.isArray(sceneCases)
    ? new Set(sceneCases.flatMap(entry => entry && typeof entry.caseId === 'string' ? [entry.caseId] : []))
    : null;
  addHangarLighting(root, m.layout.floorSlab.width);

  const floor = new THREE.Mesh(new THREE.BoxGeometry(m.layout.floorSlab.width, m.layout.floorSlab.height, m.layout.floorSlab.depth), material(HANGAR_SCENE_THEME.floor, false, 1, HANGAR_FINISH.floor));
  floor.name = 'Floor'; floor.position.y = -m.layout.floorSlab.height / 2; root.add(floor);
  addHangarEnvironment(root, m);

  for (const layout of m.layout.aircraft) {
    if (visibleCases && !visibleCases.has(layout.caseId)) continue;
    const footprint = layout.footprint;
    if (!footprint || footprint.minX >= footprint.maxX || footprint.minZ >= footprint.maxZ) return null;
    const outside = 1;
    const minX = footprint.minX - outside, maxX = footprint.maxX + outside;
    const minZ = footprint.minZ - outside, maxZ = footprint.maxZ + outside;
    const markingMaterial = material(HANGAR_SCENE_THEME.floorMarking, true);
    const letter = layout.caseId.slice(-1).toUpperCase();
    const width = maxX - minX, depth = maxZ - minZ;
    for (const [name, size, position] of [
      [`FloorMarking${letter}North`, [width, 0.02, 0.12], [(minX + maxX) / 2, 0.025, maxZ]],
      [`FloorMarking${letter}South`, [width, 0.02, 0.12], [(minX + maxX) / 2, 0.025, minZ]],
      [`FloorMarking${letter}East`, [0.12, 0.02, depth], [maxX, 0.025, (minZ + maxZ) / 2]],
      [`FloorMarking${letter}West`, [0.12, 0.02, depth], [minX, 0.025, (minZ + maxZ) / 2]],
    ] as Array<[string, [number,number,number], [number,number,number]]>) {
      box(name, size, position, markingMaterial, root);
    }
  }

  const rackGroup = new THREE.Group(); rackGroup.name = 'Rack'; root.add(rackGroup);
  if (selectionHandler) rackGroup.userData.selectionHandler = selectionHandler;
  const rackFootprint = m.layout.rack.footprint;
  if (m.layout.avatarStart && ('objectId' in m.layout.avatarStart || 'selectionHandler' in m.layout.avatarStart)) return null;
  if ('objectId' in m.avatar.hardHat || 'selectionHandler' in m.avatar.hardHat) return null;
  if ('objectId' in m.layout.rack || 'selectionHandler' in m.layout.rack || m.rack.units?.some((unit: any) => unit?.objectId != null || unit?.selectionHandler != null)) return null;
  if ('objectId' in m.layout.floorSlab || 'selectionHandler' in m.layout.floorSlab) return null;
  const rackWidth = rackFootprint.maxX - rackFootprint.minX, rackDepth = rackFootprint.maxZ - rackFootprint.minZ;
  const rackCentreX = (rackFootprint.minX + rackFootprint.maxX) / 2;
  const rackCentreZ = (rackFootprint.minZ + rackFootprint.maxZ) / 2;
  const rackSteel = material(HANGAR_SCENE_THEME.rack, false, 1, HANGAR_FINISH.steel);
  const rackHeight = m.layout.rack.height;
  box('RackFrame', [rackWidth * 0.9, rackHeight * 0.88, rackDepth * 0.72],
    [rackCentreX, rackHeight / 2, rackCentreZ], rackSteel, rackGroup);
  if (!Array.isArray(m.rack?.units) || m.rack.units.length !== 5) return null;
  const unitHeight = rackHeight / 5;
  box('RackFoot', [rackWidth, 0.14, rackDepth * 0.9], [rackCentreX, 0.07, rackCentreZ], rackSteel, rackGroup);
  box('RackCrown', [rackWidth, 0.12, rackDepth * 0.9], [rackCentreX, rackHeight - 0.06, rackCentreZ], rackSteel, rackGroup);
  for (const side of [-1, 1]) {
    box(`RackEdge${side}`, [rackWidth * 0.07, rackHeight, rackDepth * 0.85],
      [rackCentreX + side * rackWidth * 0.46, rackHeight / 2, rackCentreZ], rackSteel, rackGroup);
  }
  const unitMaterial = material(HANGAR_SCENE_THEME.rackUnit, false, 1, HANGAR_FINISH.steel);
  const ledMaterial = material(HANGAR_SCENE_THEME.guideLine, true);
  for (let i = 0; i < m.rack.units.length; i++) {
    const unit = m.rack.units[i];
    const unitName = unit?.node;
    if (!unitName || unitName !== ['RackUnitTechnical','RackUnitMaintenance','RackUnitFinance','RackUnitRecords','RackUnitContracts'][i]) return null;
    const y = rackHeight - unitHeight * (i + 0.5);
    const faces: Array<{ face: 'Front' | 'Back'; panelZ: number; detailZ: number }> = [
      { face: 'Front', panelZ: m.layout.rack.frontZ - 0.06, detailZ: m.layout.rack.frontZ - 0.13 },
      { face: 'Back', panelZ: rackFootprint.maxZ + 0.06, detailZ: rackFootprint.maxZ + 0.13 },
    ];
    for (const { face, panelZ, detailZ } of faces) {
      const panelName = face === 'Front' ? unitName : `RackUnitBack${i}`;
      box(panelName, [rackWidth * 0.8, unitHeight * 0.62, 0.1],
        [rackCentreX, y, panelZ], unitMaterial, rackGroup);
      const ledName = face === 'Front' ? `RackLed${i}` : `RackLed${i}${face}`;
      box(ledName, [0.07, 0.07, 0.035], [rackCentreX + rackWidth * 0.29, y, detailZ], ledMaterial, rackGroup);
      for (const slot of [-1, 0, 1]) {
        box(`RackVent${i}${face}${slot}`, [rackWidth * 0.36, 0.025, 0.035],
          [rackCentreX - rackWidth * 0.12, y + slot * unitHeight * 0.12, detailZ], rackSteel, rackGroup);
      }
    }
    const unitLabel = new THREE.Object3D();
    unitLabel.name = `${unitName}LabelAnchor`;
    unitLabel.position.set(rackCentreX, y, m.layout.rack.frontZ - 0.1);
    rackGroup.add(unitLabel);
  }
  const rackLabel = new THREE.Object3D();
  rackLabel.name = 'RackDataRoomLabelAnchor';
  rackLabel.position.set(rackCentreX, m.layout.rack.height + 0.2, m.layout.rack.frontZ);
  rackGroup.add(rackLabel);
  const zone = m.layout.interactionCircle;
  if (zone?.centre && Number.isFinite(zone.radius)) {
    const pad = new THREE.Mesh(new THREE.CircleGeometry(zone.radius, 40), material(HANGAR_SCENE_THEME.guideLine, true, 0.22));
    pad.name = 'RackInteractionPad'; pad.rotation.x = -Math.PI / 2; pad.position.set(zone.centre.x, 0.03, zone.centre.z); rackGroup.add(pad);
    const rim = new THREE.Mesh(new THREE.TorusGeometry(zone.radius, 0.05, 6, 48), material(HANGAR_SCENE_THEME.guideLine, true));
    rim.name = 'RackInteractionRim'; rim.rotation.x = -Math.PI / 2; rim.position.set(zone.centre.x, 0.04, zone.centre.z); rackGroup.add(rim);
  }

  const walls = new THREE.Group(); walls.name = 'FloorWalls'; root.add(walls);
  const halfWidth = m.layout.floorSlab.width / 2, halfDepth = m.layout.floorSlab.depth / 2, wallHeight = 14;
  const wallMaterial = material(HANGAR_SCENE_THEME.partsStand, false, 1, HANGAR_FINISH.matte);
  box('FloorWallBack', [m.layout.floorSlab.width, wallHeight, 0.4], [0, wallHeight / 2, -halfDepth - 0.2], wallMaterial, walls);
  box('FloorWallLeft', [0.4, wallHeight, m.layout.floorSlab.depth], [-halfWidth - 0.2, wallHeight / 2, 0], wallMaterial, walls);
  box('FloorWallRight', [0.4, wallHeight, m.layout.floorSlab.depth], [halfWidth + 0.2, wallHeight / 2, 0], wallMaterial, walls);

  const avatarStart = m.layout.avatarStart;
  const avatar = buildHangarAvatar(); avatar.position.set(avatarStart.x, 0, avatarStart.z); root.add(avatar);

  for (let i = 0; i < 3; i++) {
    const model = m.aircraft.models[i], layout = m.layout.aircraft[i];
    if (visibleCases && !visibleCases.has(layout.caseId)) continue;
    const marker = new THREE.Mesh(new THREE.RingGeometry(0.35, 0.55, 32), material(HANGAR_SCENE_THEME.guideLine, true));
    marker.name = `FloorMarker${model.nodes.aircraft.slice(-1)}`;
    marker.rotation.x = -Math.PI / 2;
    marker.position.set(layout.marker.x, 0.05, layout.marker.z);
    root.add(marker);
    const caseGroup = new THREE.Group(); caseGroup.name = `Case${model.nodes.aircraft.slice(-1)}`; caseGroup.userData.caseId = layout.caseId;
    const aircraft = buildAircraft(layout, model); caseGroup.add(aircraft);

    const standX = layout.centre.x - 0.3 * layout.dimensions.span;
    const standZ = layout.centre.z + 0.3 * layout.dimensions.length;
    const stand = new THREE.Group(); stand.name = `PartsStand${model.nodes.aircraft.slice(-1)}`; stand.position.set(standX, 0, standZ); caseGroup.add(stand);
    const standMaterial = material(HANGAR_SCENE_THEME.partsStand);
    box('PartsStandBase', [1.6, 0.16, 1.3], [0, 0.18, 0], standMaterial, stand);
    box('PartsStandTop', [1.6, 0.12, 1.3], [0, 1.02, 0], standMaterial, stand);
    for (const side of [-1, 1]) {
      box(`PartsStandRiser${side}`, [0.18, 0.78, 0.18], [side * 0.6, 0.6, 0], standMaterial, stand);
      for (const end of [-1, 1]) {
        const wheel = new THREE.Mesh(new THREE.CylinderGeometry(0.13, 0.13, 0.16, 10), standMaterial);
        wheel.name = `PartsStandWheel${side}_${end}`;
        wheel.rotation.z = Math.PI / 2;
        wheel.position.set(side * 0.6, 0.13, end * 0.42);
        stand.add(wheel);
      }
    }
    for (let c = 1; c <= 2; c++) {
      const componentName = c === 1 ? model.nodes.component1 : model.nodes.component2;
      const component = new THREE.Group(); component.name = componentName;
      const visible = c === 1
        ? new THREE.Mesh(new THREE.ConeGeometry(0.38, 0.82, 6), material(HANGAR_SCENE_THEME.component))
        : new THREE.Mesh(new THREE.TorusGeometry(0.36, 0.12, 8, 18), material(HANGAR_SCENE_THEME.component));
      visible.name = `${componentName}Visible`;
      if (c === 2) visible.rotation.x = Math.PI / 2;
      visible.position.set(c === 1 ? -0.44 : 0.44, c === 1 ? 1.5 : 1.21, 0);
      visible.userData.objectId = model.nodes.objectIds[c + 1];
      component.add(visible);
      visible.geometry.computeBoundingSphere();
      const visibleRadius = visible.geometry.boundingSphere?.radius ?? 0;
      const pickRadius = Math.max(1, 1.25 * visibleRadius);
      const pickMaterial = material(HANGAR_SCENE_THEME.groundShadow, true); pickMaterial.visible = false;
      const pick = new THREE.Mesh(new THREE.SphereGeometry(pickRadius, 12, 8), pickMaterial); pick.name = `${componentName}PickSphere`; pick.position.copy(visible.position); pick.userData.pickObjectId = model.nodes.objectIds[c + 1]; component.add(pick);
      stand.add(component);
    }
    const shadow = new THREE.Mesh(new THREE.CircleGeometry(1, 32), material(HANGAR_SCENE_THEME.groundShadow, true, 0.06));
    shadow.name = `GroundShadow${model.nodes.aircraft.slice(-1)}`; shadow.rotation.x = -Math.PI / 2; shadow.position.set(layout.centre.x, 0.01, layout.centre.z); shadow.scale.set(layout.dimensions.span / 2, layout.dimensions.length / 2, 1); caseGroup.add(shadow);
    root.add(caseGroup);
  }

  const route = sceneRoute(sceneView);
  if (sceneRouteCandidate(sceneView)) {
    if (!route || route.length < 2) throw new Error(HANGAR_ROUTE_ERROR);
    if (!route.every(point => pointInsideFloor(point.x, point.z, m) && Number.isFinite(point.x) && Number.isFinite(point.z))) throw new Error(HANGAR_ROUTE_ERROR);
  }
  if (route && route.length >= 2) {
    const curve = new THREE.CatmullRomCurve3(route.map(point => new THREE.Vector3(point.x, 0.05, point.z)));
    const tube = new THREE.Mesh(new THREE.TubeGeometry(curve, Math.max(2, route.length * 12), 0.16, 8, false), material(HANGAR_SCENE_THEME.guideLine, true));
    tube.name = 'GuideLine'; tube.userData.routePoints = route.map(point => ({x: point.x, y: 0.05, z: point.z})); root.add(tube);
    const end = route[route.length - 1];
    const marker = new THREE.Mesh(new THREE.TorusGeometry(1.5, 0.08, 6, 40), material(HANGAR_SCENE_THEME.guideLine, true));
    marker.name = 'GuideLineDestination'; marker.rotation.x = -Math.PI / 2; marker.position.set(end.x, 0.06, end.z); root.add(marker);
  }

  const selectedId = sceneSelection(sceneView);
  if (selectedId) {
    let selected: THREE.Object3D | undefined;
    root.traverse(object => { if (typeof object.userData.objectId === 'string' && object.userData.objectId === selectedId) selected = selected ?? object; });
    if (!selected && /^SYN-CP-[ABC]-AIR-001$/.test(selectedId)) {
      root.traverse(object => { if (object.name === `Aircraft${selectedId.slice(8,9)}`) selected = selected ?? object; });
    }
    if (selected) {
      // An aircraft is highlighted as a whole, not only its fuselage mesh.
      let highlight: THREE.Object3D = selected;
      const aircraftLetter = /^SYN-CP-([ABC])-AIR-001$/.exec(selectedId)?.[1];
      if (aircraftLetter) root.traverse(object => { if (object.name === `Aircraft${aircraftLetter}`) highlight = object; });
      const bounds = new THREE.Box3().setFromObject(highlight);
      const size = bounds.getSize(new THREE.Vector3());
      const centre = bounds.getCenter(new THREE.Vector3());
      const radius = Math.max(size.x, size.z, 1) / 2 + 1;
      const ring = new THREE.Mesh(new THREE.TorusGeometry(radius, 0.12, 10, 72), material(HANGAR_SCENE_THEME.selection, true));
      ring.name = 'SelectionRing'; ring.rotation.x = Math.PI / 2; ring.position.set(centre.x, 0.05, centre.z); root.add(ring);
      highlight.traverse(object => {
        if (!(object instanceof THREE.Mesh) || !(object.material instanceof THREE.MeshStandardMaterial) || object.material.visible === false) return;
        object.material.emissive.set(HANGAR_SCENE_THEME.selection);
        object.material.emissiveIntensity = 0.16;
      });
    }
  }

  if (selectionHandler) root.traverse((object) => { if (typeof object.userData.objectId === 'string') object.userData.selectionHandler = selectionHandler; });
  return root;
}

export const buildHangarScene = buildHangarAircraftSceneGroups;
export const buildHangarSceneGroups = buildHangarAircraftSceneGroups;
export const buildHangarAircraftScene = buildHangarAircraftSceneGroups;
export const buildRealAircraftSceneGroups = buildHangarAircraftSceneGroups;
