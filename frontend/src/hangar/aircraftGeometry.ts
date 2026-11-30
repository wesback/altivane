import * as THREE from 'three';
import { createHangarMaterial, HANGAR_FINISH } from './sceneMaterials';
import { HANGAR_SCENE_THEME } from './sceneTheme';

type AircraftDimensions = { length: number; span: number; height: number };
export type HangarAircraftCategory = 'narrow-body' | 'regional' | 'wide-body';
type AircraftIdentity = { name: string; aircraftId: string; engineName: string; engineId: string; category?: HangarAircraftCategory | string };
type AircraftGeometry = THREE.BoxGeometry | THREE.CapsuleGeometry | THREE.CircleGeometry | THREE.CylinderGeometry | THREE.ExtrudeGeometry | THREE.SphereGeometry;

function addMesh(parent: THREE.Object3D, name: string, geometry: AircraftGeometry, material: THREE.Material, x: number, y: number, z: number) {
  const mesh = new THREE.Mesh(geometry, material);
  mesh.name = name;
  mesh.position.set(x, y, z);
  parent.add(mesh);
  return mesh;
}

function slab(points: Array<[number, number]>, thickness: number) {
  const shape = new THREE.Shape();
  shape.moveTo(...points[0]);
  for (const point of points.slice(1)) shape.lineTo(...point);
  shape.closePath();
  return new THREE.ExtrudeGeometry(shape, { depth: thickness, bevelEnabled: false });
}

export function buildHangarAircraftGeometry({ length, span, height }: AircraftDimensions, identity: AircraftIdentity): THREE.Group {
  const { name, aircraftId, engineName, engineId } = identity;
  const regional = identity.category === 'regional';
  const wide = identity.category === 'wide-body';
  const aircraft = new THREE.Group();
  aircraft.name = name;
  aircraft.userData.pickObjectId = aircraftId;

  const paint = createHangarMaterial(HANGAR_SCENE_THEME.aircraftBody, false, 1, HANGAR_FINISH.paint);
  const accent = createHangarMaterial(HANGAR_SCENE_THEME.avatarBody, false, 1, HANGAR_FINISH.paint);
  const metal = createHangarMaterial(HANGAR_SCENE_THEME.aircraftTrim, false, 1, HANGAR_FINISH.metal);
  const glass = createHangarMaterial(HANGAR_SCENE_THEME.rack, false, 1, HANGAR_FINISH.glass);
  const rubber = createHangarMaterial(HANGAR_SCENE_THEME.rack, false, 1, HANGAR_FINISH.matte);
  const radius = length * 0.055;
  const centreY = height * 0.16 + radius;
  const wingY = centreY - radius * 0.2;
  const thickness = height * 0.025;

  const fuselage = addMesh(aircraft, `${name}Fuselage`, new THREE.CapsuleGeometry(radius, length - 2 * radius, 10, 24), paint, 0, centreY, 0);
  fuselage.rotation.x = Math.PI / 2;
  fuselage.userData.objectId = aircraftId;
  const cockpit = addMesh(aircraft, `${name}Cockpit`, new THREE.SphereGeometry(1, 16, 10), glass, 0, centreY + radius * 0.66, length * 0.36);
  cockpit.scale.set(radius * 0.7, radius * 0.3, length * 0.07);

  for (const side of [-1, 1]) {
    const label = side < 0 ? 'Left' : 'Right';
    for (let index = 0; index < 12; index += 1) {
      addMesh(aircraft, `${name}Window${label}${index}`, new THREE.BoxGeometry(radius * 0.04, radius * 0.17, radius * 0.16), glass,
        side * radius * 0.99, centreY + radius * 0.22, length * (0.27 - index * 0.045));
    }
    const stripe = addMesh(aircraft, `${name}Stripe${label}`, new THREE.BoxGeometry(radius * 0.04, radius * 0.08, length * 0.56), accent,
      side * radius, centreY - radius * 0.15, 0);
    stripe.rotation.y = side * 0.005;

    const wing = addMesh(aircraft, `${name}Wing${label}`, slab([
      [side * radius * 0.7, length * 0.13],
      [side * span * 0.5, -length * 0.12],
      [side * span * 0.5, -length * 0.22],
      [side * radius * 0.7, -length * 0.2],
    ], thickness), paint, 0, wingY + thickness / 2, 0);
    wing.rotation.x = Math.PI / 2;
    if (!wide) {
      addMesh(aircraft, `${name}Winglet${label}`, new THREE.BoxGeometry(thickness, height * 0.09, length * 0.08), accent,
        side * (span / 2 - thickness / 2), wingY + height * 0.045, -length * 0.17);
    }
  }

  const fin = addMesh(aircraft, `${name}VerticalFin`, slab([
    [-length * 0.2, centreY + radius * 0.5],
    [-length * 0.34, height],
    [-length * 0.41, height],
    [-length * 0.47, centreY + radius * 0.45],
  ], thickness), accent, thickness / 2, 0, 0);
  fin.rotation.y = -Math.PI / 2;
  const tailY = regional ? height - thickness : centreY + radius * 0.45;
  for (const side of [-1, 1]) {
    const label = side < 0 ? 'Left' : 'Right';
    const stabilizer = addMesh(aircraft, `${name}HorizontalStabilizer${label}`, slab([
      [side * radius * 0.3, -length * 0.31],
      [side * span * 0.16, -length * 0.39],
      [side * span * 0.16, -length * 0.46],
      [side * radius * 0.3, -length * 0.46],
    ], thickness * 0.7), paint, 0, tailY, 0);
    stabilizer.rotation.x = Math.PI / 2;
  }

  const engineRadius = radius * (wide ? 0.6 : 0.5);
  const engineLength = length * 0.15;
  const engines = new THREE.Group();
  engines.name = engineName;
  engines.userData.pickObjectId = engineId;
  aircraft.add(engines);
  for (const side of [-1, 1]) {
    const label = side < 0 ? 'Left' : 'Right';
    const parent = side < 0 ? engines : aircraft;
    const pod = new THREE.Group();
    pod.name = `${name}EnginePod${label}`;
    pod.position.set(side * span * 0.24, wingY - engineRadius * 0.85, length * 0.045);
    parent.add(pod);
    const shell = addMesh(pod, `${name}Nacelle${label}`, new THREE.CylinderGeometry(engineRadius, engineRadius * 0.85, engineLength, 24), metal, 0, 0, 0);
    shell.rotation.x = Math.PI / 2;
    addMesh(pod, `${name}Pylon${label}`, new THREE.BoxGeometry(engineRadius * 0.35, engineRadius, engineLength * 0.45), paint, 0, engineRadius * 0.7, 0);
    const intake = addMesh(pod, side < 0 ? `${engineName}Visible` : `${name}NacelleRightIntake`,
      new THREE.CircleGeometry(engineRadius * 0.82, 24), rubber, 0, 0, engineLength / 2 + 0.01);
    if (side < 0) {
      intake.userData.objectId = engineId;
      intake.geometry.computeBoundingSphere();
      const pickRadius = Math.max(1, 1.25 * (intake.geometry.boundingSphere?.radius ?? 0));
      const hidden = createHangarMaterial(HANGAR_SCENE_THEME.groundShadow, true);
      hidden.visible = false;
      const pick = addMesh(pod, `${engineName}PickSphere`, new THREE.SphereGeometry(pickRadius, 12, 8), hidden, 0, 0, engineLength / 2 + 0.01);
      pick.userData.pickObjectId = engineId;
    }
    addMesh(pod, `${name}EngineHub${label}`, new THREE.CircleGeometry(engineRadius * 0.22, 16), metal, 0, 0, engineLength / 2 + 0.02);
  }

  const wheelRadius = height * 0.045;
  const wheelWidth = radius * 0.2;
  for (const [label, x, z] of [
    ['Left', -radius, -length * 0.08],
    ['Right', radius, -length * 0.08],
    ['Nose', 0, length * 0.34],
  ] as Array<[string, number, number]>) {
    const strutTop = centreY - radius * 0.7;
    addMesh(aircraft, `${name}LandingGear${label}`, new THREE.CylinderGeometry(radius * 0.05, radius * 0.05, strutTop - wheelRadius, 10), metal,
      x, (strutTop + wheelRadius) / 2, z);
    const offsets = wide && label !== 'Nose' ? [-wheelRadius, wheelRadius] : [0];
    for (const [index, offset] of offsets.entries()) {
      const tyre = addMesh(aircraft, `${name}Wheel${label}${index}`, new THREE.CylinderGeometry(wheelRadius, wheelRadius, wheelWidth, 16), rubber,
        x, wheelRadius, z + offset);
      tyre.rotation.z = Math.PI / 2;
    }
  }
  return aircraft;
}
