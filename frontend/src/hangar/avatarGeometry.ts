import * as THREE from 'three';
import { HANGAR_AVATAR_HARD_HAT, HANGAR_HARD_HAT_COLOR } from './dataRoomAdapter';
import { createHangarMaterial } from './sceneMaterials';
import { HANGAR_SCENE_THEME } from './sceneTheme';

export const HANGAR_AVATAR_HEIGHT = 1.9;

type AvatarGeometry = THREE.BoxGeometry | THREE.CapsuleGeometry | THREE.CylinderGeometry | THREE.SphereGeometry;

function part(parent: THREE.Object3D, name: string, geometry: AvatarGeometry, material: THREE.Material, x: number, y: number, z: number) {
  const mesh = new THREE.Mesh(geometry, material);
  mesh.name = name;
  mesh.position.set(x, y, z);
  parent.add(mesh);
  return mesh;
}

function joint(parent: THREE.Object3D, name: string, x: number, y: number) {
  const group = new THREE.Group();
  group.name = name;
  group.position.set(x, y, 0);
  parent.add(group);
  return group;
}

export function buildHangarAvatar(): THREE.Group {
  const avatar = new THREE.Group();
  avatar.name = 'Avatar';
  const rig = new THREE.Group();
  rig.name = 'AvatarRig';
  avatar.add(rig);

  const clothing = createHangarMaterial(HANGAR_SCENE_THEME.avatarBody);
  const dark = createHangarMaterial(HANGAR_SCENE_THEME.rack);
  const skin = createHangarMaterial(HANGAR_SCENE_THEME.component);
  const reflective = createHangarMaterial(HANGAR_SCENE_THEME.aircraftBody);
  const safety = createHangarMaterial(HANGAR_HARD_HAT_COLOR);

  const body = part(rig, 'AvatarBody', new THREE.CapsuleGeometry(0.2, 0.38, 6, 12), clothing, 0, 1.16, 0);
  body.scale.z = 0.7;
  part(rig, 'AvatarPelvis', new THREE.BoxGeometry(0.35, 0.18, 0.23), clothing, 0, 0.83, 0);
  part(rig, 'AvatarVest', new THREE.BoxGeometry(0.42, 0.32, 0.28), safety, 0, 1.17, 0);
  part(rig, 'AvatarVestStripe', new THREE.BoxGeometry(0.4, 0.045, 0.015), reflective, 0, 1.18, 0.148);

  for (const side of [-1, 1]) {
    const label = side < 0 ? 'Left' : 'Right';
    const hip = joint(rig, `AvatarHip${label}`, side * 0.1, 0.8);
    part(hip, `AvatarThigh${label}`, new THREE.BoxGeometry(0.14, 0.34, 0.16), clothing, 0, -0.17, 0);
    const knee = joint(hip, `AvatarKnee${label}`, 0, -0.36);
    part(knee, `AvatarShin${label}`, new THREE.BoxGeometry(0.12, 0.3, 0.14), clothing, 0, -0.15, 0);
    part(knee, `AvatarBoot${label}`, new THREE.BoxGeometry(0.16, 0.16, 0.28), dark, 0, -0.36, 0.04);

    const shoulder = joint(rig, `AvatarShoulder${label}`, side * 0.25, 1.37);
    part(shoulder, `AvatarUpperArm${label}`, new THREE.BoxGeometry(0.13, 0.28, 0.14), clothing, 0, -0.14, 0);
    const elbow = joint(shoulder, `AvatarElbow${label}`, 0, -0.3);
    part(elbow, `AvatarForearm${label}`, new THREE.BoxGeometry(0.11, 0.23, 0.12), clothing, 0, -0.12, 0);
    part(elbow, `AvatarHand${label}`, new THREE.SphereGeometry(0.065, 12, 8), skin, 0, -0.27, 0);
  }

  part(rig, 'AvatarNeck', new THREE.CylinderGeometry(0.07, 0.07, 0.12, 12), skin, 0, 1.49, 0);
  part(rig, 'AvatarHead', new THREE.SphereGeometry(0.15, 20, 12), skin, 0, 1.62, 0);
  const hair = part(rig, 'AvatarHair', new THREE.SphereGeometry(0.152, 20, 10, 0, Math.PI * 2, 0, Math.PI / 2), dark, 0, 1.62, 0);
  hair.scale.y = 0.8;
  part(rig, 'AvatarNose', new THREE.SphereGeometry(0.025, 10, 8), skin, 0, 1.6, 0.16);
  for (const side of [-1, 1]) {
    part(rig, `AvatarEye${side < 0 ? 'Left' : 'Right'}`, new THREE.SphereGeometry(0.012, 8, 6), dark, side * 0.045, 1.63, 0.15);
  }
  part(rig, HANGAR_AVATAR_HARD_HAT, new THREE.SphereGeometry(0.17, 20, 10, 0, Math.PI * 2, 0, Math.PI / 2),
    safety, 0, HANGAR_AVATAR_HEIGHT - 0.17, 0);
  part(rig, 'HardHatBrim', new THREE.CylinderGeometry(0.19, 0.19, 0.025, 16), safety, 0, HANGAR_AVATAR_HEIGHT - 0.17, 0);

  const locator = new THREE.Mesh(new THREE.TorusGeometry(0.75, 0.06, 6, 32), createHangarMaterial(HANGAR_HARD_HAT_COLOR, true));
  locator.name = 'AvatarLocator';
  locator.rotation.x = -Math.PI / 2;
  locator.position.y = 0.07;
  avatar.add(locator);
  return avatar;
}
