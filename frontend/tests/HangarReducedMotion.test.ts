import { createElement, Children, type ReactNode } from 'react';
import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import {
  HANGAR_REDUCED_MOTION_STORAGE_KEY,
  HangarReducedMotion,
  createHangarAvatarController,
  applyHangarTransition,
  getHangarReducedMotionOverride,
  getHangarSystemReducedMotion,
  shouldReduceHangarMotion,
} from '../src/hangar/reducedMotion';
import * as THREE from 'three';
import { createHangarCameraController } from '../src/hangar/cameraController';
import { HangarCanvasAdapter, applyHangarOwnedCamera, createHangarOwnedPerspectiveCamera, getHangarDemandCanvasProps, createHangarDemandInvalidator } from '../src/hangar/HangarCanvasAdapter';
import { createHangarSceneMotionControllers, loadHangarScene } from '../src/hangar/entryController';
import manifest from '../src/hangar/sceneManifest.json';
import { fitHangarCamera, measureHangarCameraBounds } from '../src/hangar/cameraFit';
import { validateHangarLayout } from '../src/hangar/layoutValidator';

const fiberHarness = vi.hoisted(() => ({ canvasProps: [] as any[], invalidate: vi.fn(), frames: [] as FrameRequestCallback[], builderGroups: [] as any[] }));
vi.mock('../src/hangar/sceneBuilder', async (importOriginal) => {
  const actual=await importOriginal<typeof import('../src/hangar/sceneBuilder')>();
  return {...actual,buildHangarAircraftSceneGroups:(...args:any[])=>{const group=actual.buildHangarAircraftSceneGroups(...args as [any,any,any?]);if(group)fiberHarness.builderGroups.push(group);return group;}};
});
vi.mock('@react-three/fiber', async () => {
  const React = await import('react');
  return {
    useFrame: () => undefined,
    useThree: (selector: (state: { invalidate: () => void }) => unknown) => selector({ invalidate: fiberHarness.invalidate }),
    Canvas: (props: any) => {
      fiberHarness.canvasProps.push(props);
      const childList=React.Children.toArray(props.children as ReactNode);
      const sceneMounted=childList.some((child:any)=>React.isValidElement(child)&&(child as any).props?.object instanceof THREE.Group);
      return React.createElement(
        'div',
        { 'data-hangar-rendered-camera-position': props.camera?.position?.toArray?.().join(',') ?? '', 'data-hangar-scene-mounted': sceneMounted?'true':'false' },
        props.children as ReactNode,
      );
    },
  };
});

const memoryStorage = () => {
  const values = new Map<string, string>();
  return {
    getItem: (key: string) => values.get(key) ?? null,
    setItem: (key: string, value: string) => { values.set(key, value); },
    removeItem: (key: string) => { values.delete(key); },
  };
};

const stageSize = { width: 1280, height: 720 };
const sceneProps = { stageSize, selectedCaseId: 'cp-case-a' };
const mountedGroup = () => {
  const children = Children.toArray(fiberHarness.canvasProps.at(-1)?.children);
  return (children.find((child:any) => child?.props?.object instanceof THREE.Group) as any).props.object as THREE.Group;
};
const fittedPose = (mode: 'working' | 'overview' | 'walk' | 'inspect', caseId = 'cp-case-a', avatar = { x: -4, z: 18.5 }) => {
  const layout = validateHangarLayout();
  if (!layout.ok) throw new Error(layout.reason);
  const bounds = measureHangarCameraBounds(mountedGroup(), layout.layout, avatar, caseId);
  if (!bounds) throw new Error('Scene bounds are unavailable');
  const pose = fitHangarCamera(mode, bounds, stageSize, null);
  if (!pose) throw new Error('Camera fit is unavailable');
  return pose;
};
const posePosition = (pose: { radius: number; azimuthDegrees: number; polarDegrees: number; target: { x: number; y: number; z: number } }) => {
  const azimuth = pose.azimuthDegrees * Math.PI / 180, polar = pose.polarDegrees * Math.PI / 180;
  const horizontal = pose.radius * Math.sin(polar);
  return new THREE.Vector3(pose.target.x - horizontal * Math.sin(azimuth), pose.target.y + pose.radius * Math.cos(polar), pose.target.z + horizontal * Math.cos(azimuth));
};

afterEach(() => { cleanup(); sessionStorage.clear(); });

describe('HangarReducedMotion', () => {
  it('HangarReducedMotion applies system preference', () => {
    const storage = memoryStorage();
    const motion = new HangarReducedMotion(() => ({ matches: true }), storage);

    expect(getHangarSystemReducedMotion(() => ({ matches: true }))).toBe(true);
    expect(shouldReduceHangarMotion(() => ({ matches: true }), storage)).toBe(true);
    expect(motion.getDuration(480)).toBe(0);

    const cameraTransitionResult = motion.applyTransition({ radius: 20, azimuthDegrees: 10 }, 480);
    const avatarTransitionResult = motion.applyTransition({ x: 4, z: -2 }, 240);
    expect(cameraTransitionResult).toEqual({ target: { radius: 20, azimuthDegrees: 10 }, duration: 0, immediate: true });
    expect(avatarTransitionResult).toEqual({ target: { x: 4, z: -2 }, duration: 0, immediate: true });
    expect(applyHangarTransition('final', 999, true).duration).toBe(0);

    const camera = createHangarCameraController(10, motion);
    const cameraTransition = camera.applyCameraTransition(camera.overview().state, 480);
    expect(cameraTransition).toEqual({ target: camera.getState(), duration: 0, immediate: true });
    expect(camera.overview().state.radius).toBe(30);
    expect(camera.transitionDuration).toBe(0);
    expect(motion.applyAvatarTransition({ x: 4, z: -2 }, 240)).toEqual({ target: { x: 4, z: -2 }, duration: 0, immediate: true });
    const avatar = createHangarAvatarController({ x: 0, z: 0 }, motion);
    expect(avatar.move({ x: 4, z: -2 }, 240)).toEqual({ target: { x: 4, z: -2 }, duration: 0, immediate: true });
    expect(avatar.getState()).toEqual({ x: 4, z: -2 });
    expect(avatar.transitionDuration).toBe(0);
  });

  it('HangarReducedMotion renders camera and avatar targets immediately for system preference', async () => {
    const motion = new HangarReducedMotion(() => ({ matches: true }), memoryStorage());
    const controllers = createHangarSceneMotionControllers(motion);
    const Scene = await loadHangarScene(controllers);
    const rendered=render(createElement(Scene,{...sceneProps,mode:'inspect'}));
    expect(rendered.container.querySelector('[data-hangar-camera-duration]')?.getAttribute('data-hangar-camera-duration')).toBe('0');
    let pose = fittedPose('inspect');
    let camera = fiberHarness.canvasProps.at(-1)?.camera as THREE.PerspectiveCamera;
    expect(camera.position.distanceTo(posePosition(pose))).toBeLessThan(1e-6);
    rendered.rerender(createElement(Scene,{...sceneProps,mode:'overview',avatarTarget:{x:2,z:-3}}));
    pose = fittedPose('overview', 'cp-case-a', {x:2,z:-3});
    expect(camera.position.distanceTo(posePosition(pose))).toBeLessThan(1e-6);
    expect(rendered.container.querySelector('[data-hangar-avatar-target]')?.getAttribute('data-hangar-avatar-target')).toBe('2,-3');
    const group=mountedGroup();
    let avatarNode:THREE.Object3D|undefined; group?.traverse(node=>{if(node.name==='Avatar')avatarNode=node;});
    expect(avatarNode?.position.toArray()).toEqual([2,0,-3]);

    const normalMotion = new HangarReducedMotion(() => ({ matches: false }), memoryStorage());
    const normalControllers = createHangarSceneMotionControllers(normalMotion);
    const NormalScene = await loadHangarScene(normalControllers);
    const normal = render(createElement(NormalScene,{...sceneProps,mode:'inspect'}));
    expect(normal.container.querySelector('[data-hangar-camera-duration]')?.getAttribute('data-hangar-camera-duration')).toBe('480');
    camera = fiberHarness.canvasProps.at(-1)?.camera as THREE.PerspectiveCamera;
    expect(camera.position.distanceTo(posePosition(fittedPose('inspect')))).toBeLessThan(1e-6);
  });

  it('HangarCamera mounts one owned perspective camera and exact fitted modes', async () => {
    const camera = createHangarOwnedPerspectiveCamera();
    expect(camera).toBeInstanceOf(THREE.PerspectiveCamera);
    expect(camera.fov).toBe(40); expect(camera.near).toBe(0.5); expect(camera.far).toBe(1000);
    const formula=(R:number,a:number,p:number,t={x:0,y:0,z:0})=>{const az=a*Math.PI/180,polar=p*Math.PI/180,h=R*Math.sin(polar);return new THREE.Vector3(t.x-h*Math.sin(az),t.y+R*Math.cos(polar),t.z+h*Math.cos(az));};
    const overview=3*Math.sqrt(2650); expect(applyHangarOwnedCamera(camera,overview,0,45,{x:0,y:0,z:0})).toBe(true);
    expect(camera.position.distanceTo(formula(overview,0,45))).toBeLessThanOrEqual(1e-6);
    const last=camera.position.clone(); const lastQuaternion=(camera as any).quaternion.clone();
    for(const radius of [undefined,null,Number.NaN,Infinity,-Infinity,0,-1,'3']) {
      expect(applyHangarOwnedCamera(camera,radius as number,0,35)).toBe(false);
      expect(camera.position.toArray()).toEqual(last.toArray());
      expect((camera as any).quaternion.toArray()).toEqual(lastQuaternion.toArray());
    }
    render(createElement(HangarCanvasAdapter,{sceneGroup:null,camera}));
    expect(document.querySelector('[data-hangar-visible-fallback="true"]')).toBeInstanceOf(HTMLCanvasElement);

    fiberHarness.canvasProps=[];
    const motion=new HangarReducedMotion(()=>({matches:true}),memoryStorage());
    const controllers=createHangarSceneMotionControllers(motion); const Scene=await loadHangarScene(controllers);
    fiberHarness.builderGroups=[];
    {
      const rendered=render(createElement(Scene,{...sceneProps,mode:'working'}));
      const props=fiberHarness.canvasProps.at(-1)!;
      expect(props.frameloop).toBe('demand'); expect(props.dpr).toEqual([1,2]); expect(props.gl).toEqual({antialias:true}); expect(props).not.toHaveProperty('shadows');
      expect(props.camera).toBeInstanceOf(THREE.PerspectiveCamera); expect(props.camera.fov).toBe(40); expect(props.camera.near).toBe(0.5); expect(props.camera.far).toBe(1000);
      expect(fiberHarness.builderGroups).toContain(mountedGroup());
      expect(props.camera.parent).toBeNull();
      rendered.rerender(createElement(Scene,{...sceneProps,mode:'overview'}));
      const overviewFit=fittedPose('overview');
      expect(props.camera.position.distanceTo(posePosition(overviewFit))).toBeLessThan(1e-6);
      for(const row of manifest.layout.aircraft){
        rendered.rerender(createElement(Scene,{...sceneProps,mode:'inspect',selectedCaseId:row.caseId}));
        const fit=fittedPose('inspect',row.caseId);
        expect(props.camera.position.distanceTo(posePosition(fit))).toBeLessThan(1e-6);
        const direction=new THREE.Vector3();props.camera.getWorldDirection(direction);
        const toTarget=new THREE.Vector3(fit.target.x,fit.target.y,fit.target.z).sub(props.camera.position).normalize();
        expect(direction.dot(toTarget)).toBeGreaterThan(0.999999);
      }
    }
  });

  it('Hangar demand canvas invalidates only on named changes', async () => {
    const camera=createHangarOwnedPerspectiveCamera(); const props=getHangarDemandCanvasProps(camera);
    expect(props).toEqual({frameloop:'demand',dpr:[1,2],gl:{antialias:true},camera}); expect(props).not.toHaveProperty('shadows');
    fiberHarness.invalidate.mockClear(); fiberHarness.canvasProps=[]; fiberHarness.frames=[];
    const raf=vi.spyOn(globalThis,'requestAnimationFrame').mockImplementation((callback)=>{fiberHarness.frames.push(callback);return fiberHarness.frames.length;});
    const normal=new HangarReducedMotion(()=>({matches:false}),memoryStorage()); const controllers=createHangarSceneMotionControllers(normal); const Scene=await loadHangarScene(controllers);
    const rendered=render(createElement(Scene,{...sceneProps,mode:'working'}));
    const productionCamera=fiberHarness.canvasProps.at(-1)?.camera as THREE.PerspectiveCamera;
    expect(fiberHarness.canvasProps.at(-1)?.frameloop).toBe('demand');

    fiberHarness.invalidate.mockClear(); rendered.rerender(createElement(Scene,{...sceneProps,mode:'inspect'}));
    expect(fiberHarness.invalidate.mock.calls.length).toBeGreaterThanOrEqual(1);
    fiberHarness.invalidate.mockClear(); rendered.rerender(createElement(Scene,{...sceneProps,mode:'inspect',avatarTarget:{x:1,z:2}}));
    expect(fiberHarness.invalidate.mock.calls.length).toBeGreaterThanOrEqual(1);
    fiberHarness.invalidate.mockClear(); rendered.rerender(createElement(Scene,{...sceneProps,mode:'inspect',avatarTarget:{x:1,z:2},selectedObjectId:'SYN-CP-A-AIR-001'}));
    await waitFor(()=>expect(fiberHarness.invalidate.mock.calls.length).toBeGreaterThanOrEqual(1));
    const route=[{x:-4,z:20},{x:-4,z:15}], snapshot={snapshot:'new'};
    fiberHarness.invalidate.mockClear(); rendered.rerender(createElement(Scene,{...sceneProps,mode:'inspect',avatarTarget:{x:1,z:2},selectedObjectId:'SYN-CP-A-AIR-001',route}));
    await waitFor(()=>expect(fiberHarness.invalidate.mock.calls.length).toBeGreaterThanOrEqual(1));
    fiberHarness.invalidate.mockClear(); rendered.rerender(createElement(Scene,{...sceneProps,mode:'inspect',avatarTarget:{x:1,z:2},selectedObjectId:'SYN-CP-A-AIR-001',route,sceneData:snapshot}));
    await waitFor(()=>expect(fiberHarness.invalidate.mock.calls.length).toBeGreaterThanOrEqual(1));
    fiberHarness.invalidate.mockClear(); rendered.rerender(createElement(Scene,{...sceneProps,mode:'inspect',avatarTarget:{x:1,z:2},selectedObjectId:'SYN-CP-A-AIR-001',route,sceneData:snapshot}));
    expect(fiberHarness.invalidate.mock.calls.length).toBe(0);

    fiberHarness.frames=[]; fiberHarness.invalidate.mockClear();
    rendered.rerender(createElement(Scene,{...sceneProps,mode:'overview',avatarTarget:{x:1,z:2},selectedObjectId:'SYN-CP-A-AIR-001',route,sceneData:snapshot}));
    const desired=posePosition(fittedPose('overview','cp-case-a',{x:1,z:2}));
    productionCamera.position.set(desired.x+1,desired.y,desired.z);
    fiberHarness.invalidate.mockClear();
    for(let i=0;i<3;i++){const callback=fiberHarness.frames.shift(); if(callback)callback(performance.now()+16);}
    expect(fiberHarness.invalidate.mock.calls.length).toBe(3);
    productionCamera.position.set(desired.x+0.04,desired.y,desired.z);
    fiberHarness.invalidate.mockClear();
    const thresholdFrame=fiberHarness.frames.shift();
    expect(thresholdFrame).toBeTypeOf('function');
    const settledPosition=productionCamera.position.clone();
    thresholdFrame!(performance.now()+16);
    expect(fiberHarness.invalidate.mock.calls.length).toBe(0);
    expect(fiberHarness.frames).toHaveLength(0);

    // Ten idle injected clock ticks: the production easing callback runs with no input change.
    fiberHarness.invalidate.mockClear();
    let clock=performance.now();
    for(let i=0;i<10;i++){clock+=16; thresholdFrame!(clock);}
    expect(fiberHarness.invalidate.mock.calls.length).toBe(0);
    expect(fiberHarness.frames).toHaveLength(0);
    expect(productionCamera.position.distanceTo(settledPosition)).toBe(0);
    raf.mockRestore();
  });

  it('HangarReducedMotion session override controls rendered transitions in both directions', async () => {
    const storage = memoryStorage();
    let systemReduce = false;
    const motion = new HangarReducedMotion(() => ({ matches: systemReduce }), storage);
    const controllers = createHangarSceneMotionControllers(motion);
    const Scene = await loadHangarScene(controllers);
    const rendered=render(createElement(Scene,{...sceneProps,mode:'working'}));
    act(() => { motion.setOverride(true); });
    expect(storage.getItem(HANGAR_REDUCED_MOTION_STORAGE_KEY)).toBe('reduce');
    expect(rendered.container.querySelector('[data-hangar-camera-duration]')?.getAttribute('data-hangar-camera-duration')).toBe('0');

    systemReduce = true;
    act(() => { motion.setOverride(false); });
    expect(storage.getItem(HANGAR_REDUCED_MOTION_STORAGE_KEY)).toBe('no-preference');
    expect(rendered.container.querySelector('[data-hangar-camera-duration]')?.getAttribute('data-hangar-camera-duration')).toBe('480');
  });

  it('HangarReducedMotion connects camera targets to the rendered scene', async () => {
    const motion = new HangarReducedMotion(() => ({ matches: true }), memoryStorage());
    const controllers = createHangarSceneMotionControllers(motion);
    const Scene = await loadHangarScene(controllers);
    const rendered=render(createElement(Scene,{...sceneProps,mode:'inspect'}));
    const fit=fittedPose('inspect');
    const camera=fiberHarness.canvasProps.at(-1)?.camera as THREE.PerspectiveCamera;
    expect(camera.position.distanceTo(posePosition(fit))).toBeLessThan(1e-6);
    expect(document.querySelector('[data-hangar-camera-position]')?.getAttribute('data-hangar-camera-position')).toBe(`${fit.radius},${fit.azimuthDegrees},${fit.polarDegrees}`);
    rendered.rerender(createElement(Scene,{...sceneProps,mode:'overview'}));
    expect(camera.position.distanceTo(posePosition(fittedPose('overview')))).toBeLessThan(1e-6);
  });

  it('Inspect ArrowLeft preserves fitted radius and updates the owned camera pose', async () => {
    const motion=new HangarReducedMotion(()=>({matches:true}),memoryStorage());
    const controllers=createHangarSceneMotionControllers(motion); const Scene=await loadHangarScene(controllers);
    render(createElement(Scene,{...sceneProps,mode:'inspect'}));
    const fit=fittedPose('inspect');
    fireEvent.keyDown(screen.getByRole('group',{name:'Hangar camera'}),{key:'ArrowLeft'});
    const camera=fiberHarness.canvasProps.at(-1)?.camera as THREE.PerspectiveCamera;
    const expected=posePosition({...fit,azimuthDegrees:(fit.azimuthDegrees+350)%360});
    expect(camera.position.distanceTo(expected)).toBeLessThan(1e-6);
    expect(camera.position.distanceTo(new THREE.Vector3(fit.target.x,fit.target.y,fit.target.z))).toBeCloseTo(fit.radius,6);
  });

  it('HangarReducedMotion session override', () => {
    const storage = memoryStorage();
    let systemReduce = false;
    const motion = new HangarReducedMotion(() => ({ matches: systemReduce }), storage);

    expect(motion.reduced).toBe(false);
    const updates: boolean[] = [];
    const unsubscribe = motion.subscribe((active) => updates.push(active));
    expect(motion.setOverride(true)).toBe(true);
    expect(updates).toEqual([true]);
    expect(getHangarReducedMotionOverride(storage)).toBe(true);
    expect(motion.reduced).toBe(true);
    expect(motion.applyTransition('camera-final', 600).duration).toBe(0);
    expect(motion.applyTransition('avatar-final', 300).duration).toBe(0);

    systemReduce = true;
    expect(motion.setOverride(false)).toBe(false);
    expect(updates).toEqual([true, false]);
    expect(motion.reduced).toBe(false);
    expect(motion.getDuration(600)).toBe(600);
    expect(motion.getDuration(300)).toBe(300);
    const normalCamera = createHangarCameraController(10, motion);
    expect(normalCamera.applyCameraTransition(normalCamera.overview().state, 600).duration).toBe(600);
    expect(normalCamera.applyCameraTransition(normalCamera.aircraft().state, 300).duration).toBe(300);

    motion.clearOverride();
    expect(motion.overrideValue).toBeNull();
    expect(motion.reduced).toBe(true);
    expect(storage.getItem(HANGAR_REDUCED_MOTION_STORAGE_KEY)).toBeNull();

    const controllerWithReduction = createHangarCameraController(10, motion);
    expect(controllerWithReduction.applyCameraTransition(controllerWithReduction.overview().state, 480)).toEqual({ target: controllerWithReduction.getState(), duration: 0, immediate: true });

    systemReduce = false;
    motion.setOverride(true);
    const controllerWithOverride = createHangarCameraController(10, motion);
    expect(controllerWithOverride.applyCameraTransition(controllerWithOverride.overview().state, 600).duration).toBe(0);
    expect(controllerWithOverride.applyCameraTransition(controllerWithOverride.aircraft().state, 300)).toEqual({ target: controllerWithOverride.getState(), duration: 0, immediate: true });
    unsubscribe();
  });
});
