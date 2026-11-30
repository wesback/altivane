// Kept free of three.js so the eagerly loaded Hangar page can publish walking without pulling in the 3D chunk.
export type HangarAvatarPose = { x: number; z: number; heading: number | null };

/** Live avatar position published outside React so the renderer can follow continuous walking every frame. */
export type HangarAvatarMotionSource = {
  get(): HangarAvatarPose;
  set(position: { x: number; z: number }, heading?: number | null): void;
  subscribe(listener: () => void): () => void;
};

export function createHangarAvatarMotionSource(start: { x: number; z: number }, heading: number | null = null): HangarAvatarMotionSource {
  let pose: HangarAvatarPose = { x: start.x, z: start.z, heading };
  const listeners = new Set<() => void>();
  return {
    get: () => pose,
    set(position, nextHeading) {
      const resolved = nextHeading === undefined ? pose.heading : nextHeading;
      if (pose.x === position.x && pose.z === position.z && pose.heading === resolved) return;
      pose = { x: position.x, z: position.z, heading: resolved };
      for (const listener of listeners) listener();
    },
    subscribe(listener) { listeners.add(listener); return () => { listeners.delete(listener); }; },
  };
}

/** Yaw (radians about +Y) that turns the avatar's +Z front toward a ground-plane direction. */
export const hangarHeadingOf = (dx: number, dz: number) => Math.atan2(dx, dz);
export const HANGAR_AVATAR_START_HEADING = Math.PI;
