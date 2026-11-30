import * as THREE from 'three';
import { getHangarCameraPosition } from './HangarCanvasAdapter';
import { HANGAR_AVATAR_START_HEADING, hangarHeadingOf, type HangarAvatarPose } from './avatarMotionSource';

export { createHangarAvatarMotionSource, HANGAR_AVATAR_START_HEADING, hangarHeadingOf, type HangarAvatarMotionSource, type HangarAvatarPose } from './avatarMotionSource';

export const HANGAR_AVATAR_POSITION_RATE = 16;
export const HANGAR_AVATAR_TURN_RATE = 12;
export const HANGAR_AVATAR_MAX_TURN_SPEED = 10;
export const HANGAR_AVATAR_TELEPORT_DISTANCE = 4;
export const HANGAR_AVATAR_STRIDE = 1.15;
export const HANGAR_FOLLOW_POSITION_RATE = 6;
export const HANGAR_FOLLOW_LOOK_RATE = 10;

export type HangarFollowFrame = { camera: THREE.PerspectiveCamera; radius: number; azimuthDegrees: number; polarDegrees: number };

const wrapAngle = (angle: number) => Math.atan2(Math.sin(angle), Math.cos(angle));
const approach = (rate: number, dt: number) => 1 - Math.exp(-rate * dt);

type AvatarRig = { root: THREE.Object3D; rig: THREE.Object3D | null; hips: [THREE.Object3D | null, THREE.Object3D | null]; knees: [THREE.Object3D | null, THREE.Object3D | null]; shoulders: [THREE.Object3D | null, THREE.Object3D | null]; elbows: [THREE.Object3D | null, THREE.Object3D | null] };

function findRig(group: THREE.Object3D | null | undefined): AvatarRig | null {
  if (!group) return null;
  let root: THREE.Object3D | null = null;
  group.traverse(node => { if (!root && node.name === 'Avatar') root = node; });
  if (!root) return null;
  const avatar: THREE.Object3D = root;
  const named = (name: string) => avatar.getObjectByName(name) ?? null;
  return {
    root: avatar, rig: named('AvatarRig'),
    hips: [named('AvatarHipLeft'), named('AvatarHipRight')],
    knees: [named('AvatarKneeLeft'), named('AvatarKneeRight')],
    shoulders: [named('AvatarShoulderLeft'), named('AvatarShoulderRight')],
    elbows: [named('AvatarElbowLeft'), named('AvatarElbowRight')],
  };
}

/**
 * Per-frame avatar and follow-camera animator. Positions ease exponentially toward the live target, the body turns
 * along the shortest arc with a capped angular speed, and a gait cycle driven by distance travelled swings the limbs.
 * `step` returns true while anything is still moving so the demand frameloop keeps rendering.
 */
export class HangarAvatarAnimator {
  private x: number; private z: number; private yaw: number;
  private phase = 0; private gait = 0; private speed = 0;
  private rig: AvatarRig | null = null;
  private look: { x: number; y: number; z: number } | null = null;

  constructor(start: { x: number; z: number }, heading = HANGAR_AVATAR_START_HEADING) { this.x = start.x; this.z = start.z; this.yaw = heading; }

  get state() { return { x: this.x, z: this.z, yaw: this.yaw, gait: this.gait, speed: this.speed }; }

  /** Binds the avatar inside a (re)built scene group and applies the current pose immediately. */
  attach(group: THREE.Object3D | null | undefined): void { this.rig = findRig(group); this.apply(); }

  /** Lets the next follow frame start from the camera's current view instead of snapping its look target. */
  releaseCamera(): void { this.look = null; }

  step(deltaSeconds: number, target: HangarAvatarPose, options: { reduced?: boolean; follow?: HangarFollowFrame | null } = {}): boolean {
    const dt = Math.min(Math.max(Number.isFinite(deltaSeconds) ? deltaSeconds : 0, 0), 0.1);
    const reduced = options.reduced === true;
    const dx = target.x - this.x, dz = target.z - this.z;
    const distance = Math.hypot(dx, dz);
    const previousX = this.x, previousZ = this.z;
    if (reduced || distance > HANGAR_AVATAR_TELEPORT_DISTANCE || distance < 1e-4) { this.x = target.x; this.z = target.z; }
    else { const k = approach(HANGAR_AVATAR_POSITION_RATE, dt); this.x += dx * k; this.z += dz * k; }
    const moved = distance > HANGAR_AVATAR_TELEPORT_DISTANCE ? 0 : Math.hypot(this.x - previousX, this.z - previousZ);
    const instantSpeed = dt > 0 ? moved / dt : 0;
    this.speed = reduced ? 0 : this.speed + (instantSpeed - this.speed) * approach(10, dt);
    if (this.speed < 1e-3) this.speed = 0;

    const desired = target.heading ?? (moved > 1e-4 ? hangarHeadingOf(this.x - previousX, this.z - previousZ) : this.yaw);
    const turn = wrapAngle(desired - this.yaw);
    if (reduced || Math.abs(turn) < 1e-3) this.yaw = wrapAngle(desired);
    else {
      const eased = turn * approach(HANGAR_AVATAR_TURN_RATE, dt);
      const limit = HANGAR_AVATAR_MAX_TURN_SPEED * dt;
      this.yaw = wrapAngle(this.yaw + Math.max(-limit, Math.min(limit, eased)));
    }

    const gaitTarget = Math.min(1, this.speed / 2.5);
    this.gait = reduced ? 0 : this.gait + (gaitTarget - this.gait) * approach(8, dt);
    if (this.gait < 1e-3 && gaitTarget < 1e-3) this.gait = 0;
    this.phase = (this.phase + (moved / HANGAR_AVATAR_STRIDE) * Math.PI * 2) % (Math.PI * 2);
    this.apply();

    let cameraBusy = false;
    if (options.follow) cameraBusy = this.stepCamera(dt, options.follow, reduced);
    else this.look = null;

    const positionBusy = Math.hypot(target.x - this.x, target.z - this.z) > 1e-3;
    const turnBusy = Math.abs(wrapAngle(desired - this.yaw)) > 0;
    return positionBusy || turnBusy || this.gait > 0 || this.speed > 1e-3 || cameraBusy;
  }

  private stepCamera(dt: number, follow: HangarFollowFrame, reduced: boolean): boolean {
    const camera = follow.camera;
    const goal = { x: this.x, y: 1, z: this.z };
    if (!this.look || reduced) {
      if (reduced) this.look = { ...goal };
      else {
        // Start from the point the camera currently looks at, at the avatar's distance, so turning on follow glides.
        const direction = new THREE.Vector3(); camera.getWorldDirection(direction);
        const reach = Math.hypot(goal.x - camera.position.x, goal.y - camera.position.y, goal.z - camera.position.z);
        this.look = { x: camera.position.x + direction.x * reach, y: camera.position.y + direction.y * reach, z: camera.position.z + direction.z * reach };
      }
    }
    const lookRate = approach(HANGAR_FOLLOW_LOOK_RATE, dt);
    this.look = { x: this.look.x + (goal.x - this.look.x) * lookRate, y: this.look.y + (goal.y - this.look.y) * lookRate, z: this.look.z + (goal.z - this.look.z) * lookRate };
    const desired = getHangarCameraPosition(follow.radius, follow.azimuthDegrees, follow.polarDegrees, this.look);
    if (!desired) return false;
    if (reduced) camera.position.copy(desired);
    else {
      const k = approach(HANGAR_FOLLOW_POSITION_RATE, dt);
      camera.position.set(camera.position.x + (desired.x - camera.position.x) * k, camera.position.y + (desired.y - camera.position.y) * k, camera.position.z + (desired.z - camera.position.z) * k);
    }
    camera.lookAt(this.look.x, this.look.y, this.look.z);
    camera.updateProjectionMatrix();
    return camera.position.distanceTo(desired) > 0.01 || Math.hypot(goal.x - this.look.x, goal.y - this.look.y, goal.z - this.look.z) > 0.005;
  }

  private apply(): void {
    const rig = this.rig;
    if (!rig) return;
    rig.root.position.x = this.x; rig.root.position.z = this.z;
    rig.root.rotation.y = this.yaw;
    const swing = Math.sin(this.phase) * this.gait;
    if (rig.rig) {
      rig.rig.position.y = Math.abs(Math.cos(this.phase)) * 0.04 * this.gait;
      rig.rig.rotation.x = 0.07 * this.gait;
    }
    for (const [index, sign] of [[0, 1], [1, -1]] as const) {
      const legSwing = sign * swing;
      const hip = rig.hips[index]; if (hip) hip.rotation.x = -0.55 * legSwing;
      // The knee bends while the leg swings forward, lifting the foot clear of the floor.
      const knee = rig.knees[index]; if (knee) knee.rotation.x = 0.9 * Math.max(0, legSwing) * this.gait + 0.05;
      const shoulder = rig.shoulders[index]; if (shoulder) shoulder.rotation.x = 0.5 * legSwing;
      const elbow = rig.elbows[index]; if (elbow) elbow.rotation.x = -0.25 - 0.35 * this.gait * Math.max(0, -legSwing);
    }
  }
}

export function createHangarAvatarAnimator(start: { x: number; z: number }, heading?: number): HangarAvatarAnimator { return new HangarAvatarAnimator(start, heading); }
