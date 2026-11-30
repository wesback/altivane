import { createElement, type ReactNode } from 'react';
import { cleanup, render } from '@testing-library/react';
import { afterEach, describe, expect, it } from 'vitest';
import * as THREE from 'three';
import manifest from '../src/hangar/sceneManifest.json';
import { buildHangarAircraftSceneGroups } from '../src/hangar/sceneBuilder';
import { createHangarAvatarAnimator, createHangarAvatarMotionSource, HANGAR_AVATAR_START_HEADING, hangarHeadingOf } from '../src/hangar/avatarMotion';
import { createHangarPlayLayout, moveHangarAvatar } from '../src/hangar/hangarPlay';
import { HangarCanvasAdapter, createHangarOwnedPerspectiveCamera, getHangarCameraPosition } from '../src/hangar/HangarCanvasAdapter';

const frames = (count: number, step: (dt: number) => boolean) => { let busy = true; for (let i = 0; i < count && busy; i++) busy = step(1 / 60); return busy; };
const find = (root: THREE.Object3D, name: string) => { let found: THREE.Object3D | undefined; root.traverse(o => { if (!found && o.name === name) found = o; }); return found!; };

describe('Hangar avatar motion', () => {
  afterEach(cleanup);

  it('turns the rendered avatar so its face points along the published heading', () => {
    const root = buildHangarAircraftSceneGroups(manifest, null)!;
    const camera = createHangarOwnedPerspectiveCamera();
    const canvasComponent = ({ children }: { children?: ReactNode }) => createElement('div', null, children);
    const props = { sceneGroup: root, camera, avatar: { x: 2, z: 3 }, canvasComponent };
    const noseOffset = () => { root.updateMatrixWorld(true); const nose = find(root, 'AvatarNose').getWorldPosition(new THREE.Vector3()); return { x: nose.x - 2, z: nose.z - 3 }; };
    const rendered = render(createElement(HangarCanvasAdapter, { ...props, avatarHeading: hangarHeadingOf(1, 0) }));
    expect(find(root, 'Avatar').rotation.y).toBeCloseTo(Math.PI / 2, 9);
    expect(noseOffset().x).toBeGreaterThan(0.1);
    rendered.rerender(createElement(HangarCanvasAdapter, { ...props, avatarHeading: hangarHeadingOf(0, -1) }));
    expect(noseOffset().z).toBeLessThan(-0.1);
  });

  it('publishes live poses to subscribers only when the pose changes', () => {
    const source = createHangarAvatarMotionSource({ x: 1, z: 2 });
    let calls = 0; const unsubscribe = source.subscribe(() => { calls++; });
    source.set({ x: 1, z: 2 });
    expect(calls).toBe(0);
    source.set({ x: 1, z: 1.5 }, 0.5);
    expect(source.get()).toEqual({ x: 1, z: 1.5, heading: 0.5 });
    source.set({ x: 1, z: 1 });
    expect(source.get().heading).toBe(0.5);
    unsubscribe(); source.set({ x: 0, z: 0 });
    expect(calls).toBe(2);
  });

  it('eases the avatar node to its target instead of teleporting, then settles', () => {
    const root = buildHangarAircraftSceneGroups(manifest, null)!;
    const animator = createHangarAvatarAnimator({ x: -4, z: 20 });
    animator.attach(root);
    const avatar = find(root, 'Avatar');
    expect(avatar.rotation.y).toBeCloseTo(HANGAR_AVATAR_START_HEADING, 9);
    animator.step(1 / 60, { x: -4, z: 19.5, heading: null });
    expect(avatar.position.z).toBeLessThan(20);
    expect(avatar.position.z).toBeGreaterThan(19.5);
    expect(frames(240, dt => animator.step(dt, { x: -4, z: 19.5, heading: null }))).toBe(false);
    expect(avatar.position.z).toBeCloseTo(19.5, 3);
  });

  it('turns along the shortest arc with a capped angular speed and swings the limbs while walking', () => {
    const root = buildHangarAircraftSceneGroups(manifest, null)!;
    const animator = createHangarAvatarAnimator({ x: 0, z: 0 }, 0);
    animator.attach(root);
    const avatar = find(root, 'Avatar');
    const left = hangarHeadingOf(-1, 0);
    animator.step(1 / 60, { x: 0, z: 0, heading: left });
    // One 60 Hz frame turns at most the capped rate, so a quarter turn never snaps.
    expect(Math.abs(avatar.rotation.y)).toBeGreaterThan(0);
    expect(Math.abs(avatar.rotation.y)).toBeLessThanOrEqual(10 / 60 + 1e-9);
    expect(Math.sign(avatar.rotation.y)).toBe(-1);
    frames(120, dt => animator.step(dt, { x: 0, z: 0, heading: left }));
    expect(avatar.rotation.y).toBeCloseTo(left, 3);

    // Walking: heading wraps across +/-PI the short way and the hips swing.
    const animatorWalk = createHangarAvatarAnimator({ x: 0, z: 0 }, Math.PI - 0.1);
    animatorWalk.attach(root);
    let z = 0, maxHip = 0;
    for (let i = 0; i < 60; i++) {
      z -= 4 / 60;
      animatorWalk.step(1 / 60, { x: 0, z, heading: -Math.PI + 0.1 });
      expect(Math.abs(Math.abs(find(root, 'Avatar').rotation.y) - Math.PI)).toBeLessThan(0.11);
      maxHip = Math.max(maxHip, Math.abs(find(root, 'AvatarHipLeft').rotation.x));
    }
    expect(maxHip).toBeGreaterThan(0.2);
    expect(animatorWalk.state.gait).toBeGreaterThan(0.5);
  });

  it('snaps position and heading under reduced motion', () => {
    const root = buildHangarAircraftSceneGroups(manifest, null)!;
    const animator = createHangarAvatarAnimator({ x: 0, z: 0 });
    animator.attach(root);
    expect(animator.step(1 / 60, { x: 3, z: -2, heading: 1 }, { reduced: true })).toBe(false);
    const avatar = find(root, 'Avatar');
    expect([avatar.position.x, avatar.position.z, avatar.rotation.y]).toEqual([3, -2, 1]);
    expect(find(root, 'AvatarHipLeft').rotation.x).toBeCloseTo(0, 9);
  });

  it('glides the follow camera onto the eased avatar without snapping its view', () => {
    const camera = new THREE.PerspectiveCamera(40, 1, 0.5, 1000);
    camera.position.set(0, 60, 80); camera.lookAt(0, 0, 0); camera.updateProjectionMatrix();
    const animator = createHangarAvatarAnimator({ x: -4, z: 20 });
    const follow = { camera, radius: 6, azimuthDegrees: 0, polarDegrees: 55 };
    const start = camera.position.clone();
    const firstGoal = getHangarCameraPosition(6, 0, 55, { x: -4, y: 1, z: 20 })!;
    animator.step(1 / 60, { x: -4, z: 20, heading: null }, { follow });
    // One frame covers only a small share of the gap: the camera glides rather than cutting to the avatar.
    expect(camera.position.distanceTo(start)).toBeGreaterThan(0);
    expect(camera.position.distanceTo(start)).toBeLessThan(0.15 * start.distanceTo(firstGoal));
    expect(frames(600, dt => animator.step(dt, { x: -4, z: 20, heading: null }, { follow }))).toBe(false);
    const expected = getHangarCameraPosition(6, 0, 55, { x: -4, y: 1, z: 20 })!;
    expect(camera.position.distanceTo(expected)).toBeLessThan(0.02);
  });

  it('slides a blocked continuous move along the obstacle instead of stopping', () => {
    const layout = createHangarPlayLayout();
    // Case B's footprint spans z [-11, 7]; walk diagonally into its entrance-side edge.
    const start = { x: -4, z: 7.32 };
    const moved = moveHangarAvatar(start, { x: 0.1, z: -0.1 }, layout)!;
    expect(moved).not.toBeNull();
    expect(moved.x).toBeCloseTo(-3.9, 9);
    expect(moved.z).toBe(start.z);
    expect(moveHangarAvatar({ x: 44.68, z: 0 }, { x: 0.2, z: 0 }, layout)).toBeNull();
  });
});
