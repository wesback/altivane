import { createElement, useCallback, useEffect, useMemo, useRef, useState, type ComponentType, type PointerEvent as ReactPointerEvent, type ReactNode, type WheelEvent as ReactWheelEvent } from 'react';
import * as THREE from 'three';
import { HANGAR_ASSET_INVALID } from './assetPolicy';
import { validateHangarAircraftDescriptor } from './sceneDescriptor';
import { HANGAR_SCENE_THEME } from './sceneTheme';
import { buildHangarAircraftLabelText, buildHangarSelectedObjectLabel, HANGAR_LABEL_MAPPING_ERROR } from './selectionPanel';
import { refreshHangarScene, buildHangarServerSceneView, snapshotFromServer, type RefreshResult, type ServerSceneSnapshot } from './sceneRefresh';
import { HANGAR_CAMERA_FOV, HANGAR_CAMERA_NEAR, HANGAR_CAMERA_FAR } from './cameraConfig';
import type { HangarCameraMode } from './interactionState';
import { layoutHangarLabels, type HangarLabelBox } from './labelLayout';
import hangarManifest from './sceneManifest.json';
import { HANGAR_ROOF_GROUP } from './sceneBuilder';

export { HANGAR_CAMERA_FOV, HANGAR_CAMERA_NEAR, HANGAR_CAMERA_FAR } from './cameraConfig';

export type HangarAircraftAsset='aircraft-a'|'aircraft-b'|'aircraft-c';
export function loadHangarAircraftAsset<T>(_asset:HangarAircraftAsset,_bytes:unknown,options:{loader:(bytes:Uint8Array)=>T;onFallback:(reason:typeof HANGAR_ASSET_INVALID)=>void;aggregateBytes:number;resource?:unknown;provenance?:unknown;manifest?:unknown}){
  if(!validateHangarAircraftDescriptor(options.manifest).valid){options.onFallback(HANGAR_ASSET_INVALID);return {loaded:false as const,reason:HANGAR_ASSET_INVALID};}
  options.onFallback(HANGAR_ASSET_INVALID); return {loaded:false as const,reason:HANGAR_ASSET_INVALID};
}
export const loadAircraftAsset = loadHangarAircraftAsset; export const loadAircraftHangarAsset = loadHangarAircraftAsset;

export function createHangarOwnedPerspectiveCamera(){ return new THREE.PerspectiveCamera(HANGAR_CAMERA_FOV,1,HANGAR_CAMERA_NEAR,HANGAR_CAMERA_FAR); }
export function getHangarCameraPosition(targetRadius:number, azimuthDegrees=0, polarDegrees=45, target:{x:number;y:number;z:number}={x:0,y:0,z:0}){
  if(typeof targetRadius!=='number'||!Number.isFinite(targetRadius)||targetRadius<=0)return null;
  const az=azimuthDegrees*Math.PI/180, polar=polarDegrees*Math.PI/180, horizontal=targetRadius*Math.sin(polar);
  return new THREE.Vector3(target.x-horizontal*Math.sin(az),target.y+targetRadius*Math.cos(polar),target.z+horizontal*Math.cos(az));
}
export function applyHangarOwnedCamera(camera:THREE.PerspectiveCamera|null|undefined,targetRadius:number,azimuthDegrees=0,polarDegrees=45,target={x:0,y:0,z:0}){
  const position=getHangarCameraPosition(targetRadius,azimuthDegrees,polarDegrees,target);
  if(!camera||!position)return false;
  camera.position.copy(position); camera.lookAt(target.x,target.y,target.z); camera.updateProjectionMatrix(); return true;
}
type HangarCanvasInteractions = {
  onPointerDown: (event: ReactPointerEvent<HTMLElement>) => void;
  onPointerMove: (event: ReactPointerEvent<HTMLElement>) => void;
  onPointerUp: (event: ReactPointerEvent<HTMLElement>) => void;
  onPointerCancel: () => void;
  onWheel: (event: ReactWheelEvent<HTMLElement>) => void;
};
/** Filmic tone mapping keeps the untextured palette from clipping to flat white under the key light; canvas props stay as DD-035 fixes them. */
export function applyHangarRendererSettings(gl:unknown){
  if(!gl||typeof gl!=='object')return false;
  const renderer=gl as {toneMapping?:number;toneMappingExposure?:number};
  if(!('toneMapping' in renderer))return false;
  renderer.toneMapping=THREE.ACESFilmicToneMapping;
  renderer.toneMappingExposure=0.98;
  return true;
}
/** Cuts the roof structure away when the camera looks in from above the wall line; returns true when visibility changed. */
export function applyHangarRoofCutaway(sceneGroup:THREE.Object3D|null|undefined,camera:THREE.PerspectiveCamera|null|undefined):boolean{
  if(!sceneGroup||!camera)return false;
  const roof=sceneGroup.getObjectByName(HANGAR_ROOF_GROUP);
  if(!roof)return false;
  const roofLine=typeof roof.userData.roofLine==='number'?roof.userData.roofLine:Infinity;
  const visible=camera.position.y<roofLine;
  if(roof.visible===visible)return false;
  roof.visible=visible;
  return true;
}
export function getHangarDemandCanvasProps(camera:THREE.PerspectiveCamera, onCreated?: (state:any)=>unknown, interactions?: HangarCanvasInteractions){ return {frameloop:'demand'as const,dpr:[1,2] as [number,number],gl:{antialias:true},camera,...(onCreated ? {onCreated} : {}),...interactions}; }

export function raycastHangarSelection(sceneGroup:THREE.Group|null|undefined,camera:THREE.PerspectiveCamera|null|undefined,clientX:number,clientY:number,width:number,height:number):{objectId:string;object:THREE.Object3D}|null{
  if(!sceneGroup||!camera||width<=0||height<=0||!Number.isFinite(clientX)||!Number.isFinite(clientY))return null;
  const ndc=new THREE.Vector2((clientX/width)*2-1,-(clientY/height)*2+1);
  camera.updateMatrixWorld(true); camera.updateProjectionMatrix(); sceneGroup.updateMatrixWorld(true);
  const raycaster=new THREE.Raycaster(); raycaster.setFromCamera(ndc,camera);
  const hits=raycaster.intersectObject(sceneGroup,true).filter(hit=>{
    let node:THREE.Object3D|null=hit.object;
    while(node){if(!node.visible)return false;node=node.parent;}
    return true;
  }).sort((a,b)=>a.distance-b.distance);
  if(!hits.length)return null;
  let rack:THREE.Object3D|null=hits[0].object;
  while(rack&&rack.name!=='Rack')rack=rack.parent;
  if(rack)return {objectId:'rack',object:rack};
  if(/^(Floor|FloorMarking|Environment|Avatar|AvatarBody|AvatarHead|HardHat|GuideLine|SelectionRing|GroundShadow)/.test(hits[0].object.name))return null;
  for(const hit of hits){
    if(/^(Floor|FloorMarking|Environment|Rack|RackUnit|Avatar|AvatarBody|AvatarHead|HardHat|GuideLine|SelectionRing|GroundShadow)/.test(hit.object.name))continue;
    let node:THREE.Object3D|null=hit.object;
    while(node){
      const visibleId=typeof node.userData.objectId==='string'&&node.visible&&!(node instanceof THREE.Mesh&&(node.material as THREE.Material).visible===false)?node.userData.objectId:null;
      const pickId=typeof node.userData.pickObjectId==='string'?node.userData.pickObjectId:null;
      const id=visibleId??pickId;
      if(id){
        let selectable=node;
        if(pickId){let match:THREE.Object3D|null=null;sceneGroup.traverse(candidate=>{if(!match&&typeof candidate.userData.objectId==='string'&&candidate.userData.objectId===pickId)match=candidate;});if(match)selectable=match;}
        return {objectId:id,object:selectable};
      }
      node=node.parent;
    }
  }
  return null;
}

export type HangarCanvasAdapterProps={sceneGroup?:THREE.Group|null;camera?:THREE.PerspectiveCamera;invalidate?:()=>unknown;invalidationCapture?:ComponentType<any>;sceneData?:unknown;avatar?:unknown;avatarHeading?:number|null;mode?:HangarCameraMode;selection?:unknown;route?:unknown;target?:{x:number;y:number;z:number};radius?:number;azimuthDegrees?:number;polarDegrees?:number;reducedMotion?:boolean;onCameraAzimuthChange?:(azimuthDegrees:number)=>void;onOrbit?:(deltaX:number,deltaY:number)=>void;onZoom?:(deltaY:number)=>void;canvasComponent?:ComponentType<any>;onCreated?: (state:any)=>unknown;onContextLost?:()=>unknown;refreshReader?:()=>Promise<unknown>|unknown;externalRefresh?:boolean;snapshot?:ServerSceneSnapshot|null;onRefresh?:(result:RefreshResult)=>unknown};
export function projectHangarLabelAnchor(camera:THREE.PerspectiveCamera|null|undefined,anchor:{x:number;y:number;z:number}|THREE.Vector3|null|undefined):{x:number;y:number;z:number;visible:boolean}|null{
  if(!camera||!anchor)return null;
  (camera as any).updateMatrixWorld(true);camera.updateProjectionMatrix();(camera as any).updateWorldMatrix(true,false);
  const point=anchor instanceof THREE.Vector3?(anchor as any).clone():new THREE.Vector3(anchor.x,anchor.y,anchor.z);
  const toAnchor=(point as any).clone().sub(camera.position); const direction=new THREE.Vector3();(camera as any).getWorldDirection(direction);
  if((toAnchor as any).dot(direction)<=0)return {x:0,y:0,z:0,visible:false};
  (point as any).project(camera); const visible=Number.isFinite(point.x)&&Number.isFinite(point.y)&&Number.isFinite(point.z)&&point.x>=-1&&point.x<=1&&point.y>=-1&&point.y<=1&&point.z>=-1&&point.z<=1;
  return {x:point.x,y:point.y,z:point.z,visible};
}
export const projectHangarLabelToNdc=projectHangarLabelAnchor;
export function createHangarDemandInvalidator(invalidate:()=>unknown){
  const values=new Map<string,unknown>(); let easingActive=false; let easingTargetDistance=Infinity;
  const invalidateOnChange=(name:string,value:unknown)=>{if(!Object.is(values.get(name),value)){values.set(name,value);invalidate();return true;}return false;};
  return {invalidate,count:0,values,invalidateOnChange,
    tick(){return this.count;},
    change(nameOrValue?:unknown,value?:unknown){const name=typeof nameOrValue==='string'?nameOrValue:'change';const next=arguments.length>1?value:nameOrValue;if(invalidateOnChange(name,next)){this.count++;}},
    easing(current?:unknown,target?:unknown){if(current!==undefined&&target!==undefined){let distance=Infinity;if(typeof current==='number'&&typeof target==='number')distance=Math.abs(target-current);else if(current&&target&&typeof (current as any).distanceTo==='function')distance=(current as any).distanceTo(target);else if(Array.isArray(current)&&Array.isArray(target))distance=Math.sqrt(current.reduce((sum,v,i)=>sum+(v-(target[i]??0))**2,0));else if(current&&target&&typeof (current as any).x==='number'&&typeof (target as any).x==='number')distance=Math.hypot((current as any).x-(target as any).x,(current as any).y-(target as any).y,(current as any).z-(target as any).z);easingTargetDistance=distance;easingActive=distance>0.05;}else easingActive=true;if(easingActive){invalidate();this.count++;return true;}return false;},
    reset(){values.clear();easingActive=false;easingTargetDistance=Infinity;},
  };
}
export const HangarDemandInvalidator=createHangarDemandInvalidator;

function notifyRenderedAzimuth(camera:THREE.PerspectiveCamera,target:NonNullable<HangarCanvasAdapterProps['target']>,notify?:HangarCanvasAdapterProps['onCameraAzimuthChange']){
  const x=target.x-camera.position.x,z=camera.position.z-target.z;
  if(notify&&Math.hypot(x,z)>1e-9)notify((Math.atan2(x,z)*180/Math.PI+360)%360);
}

function HangarDemandFrame({invalidate,camera,sceneGroup,target,radius,azimuthDegrees,polarDegrees,reducedMotion,onCameraAzimuthChange}:HangarCanvasAdapterProps){
  const requestInvalidate = invalidate;
  useEffect(()=>{
    if(reducedMotion||!camera||typeof radius!== 'number'||!Number.isFinite(radius)||radius<=0)return;
    const desired=getHangarCameraPosition(radius,azimuthDegrees,polarDegrees,target);
    if(!desired)return;
    let active=true;
    const tick=()=>{
      if(!active)return;
      const distance=camera.position.distanceTo(desired);
      if(distance<=0.05){if(target)notifyRenderedAzimuth(camera,target,onCameraAzimuthChange);return;}
      const nextX=camera.position.x+(desired.x-camera.position.x)*0.2;
      const nextY=camera.position.y+(desired.y-camera.position.y)*0.2;
      const nextZ=camera.position.z+(desired.z-camera.position.z)*0.2;
      camera.position.x=nextX;camera.position.y=nextY;camera.position.z=nextZ;
      camera.lookAt(target?.x??0,target?.y??0,target?.z??0);
      camera.updateProjectionMatrix();
      applyHangarRoofCutaway(sceneGroup,camera);
      if(target)notifyRenderedAzimuth(camera,target,onCameraAzimuthChange);
      requestInvalidate?.();
      if(camera.position.distanceTo(desired)<=0.05){camera.position.copy(desired);camera.lookAt(target?.x??0,target?.y??0,target?.z??0);camera.updateProjectionMatrix();if(target)notifyRenderedAzimuth(camera,target,onCameraAzimuthChange);return;}
      if(typeof requestAnimationFrame==='function')requestAnimationFrame(tick);
    };
    if(typeof requestAnimationFrame==='function')requestAnimationFrame(tick);
    return ()=>{active=false;};
  },[requestInvalidate,camera,sceneGroup,target,radius,azimuthDegrees,polarDegrees,reducedMotion,onCameraAzimuthChange]);
  return null;
}

export function HangarCanvasAdapter({sceneGroup,camera,invalidate,invalidationCapture,sceneData,avatar,avatarHeading,mode,selection,route,target,radius,azimuthDegrees,polarDegrees,reducedMotion,onCameraAzimuthChange,onOrbit,onZoom,canvasComponent,onCreated,onContextLost,refreshReader,externalRefresh=false,snapshot,onRefresh}:HangarCanvasAdapterProps){
  const [ownedCamera,setOwnedCamera]=useState(()=>camera ?? createHangarOwnedPerspectiveCamera());
  const [refreshedView,setRefreshedView]=useState<unknown|null>(null);
  const [labelRevision,setLabelRevision]=useState(0);
  const requestInvalidate=useCallback(()=>{invalidate?.();setLabelRevision(revision=>revision+1);},[invalidate]);
  const effectiveSceneData=refreshedView ?? sceneData;
  const latestSnapshot=useRef<ServerSceneSnapshot|null>(snapshot ?? snapshotFromServer(sceneData));
  const refreshRevision=useRef(0);
  useEffect(()=>{if(snapshot){latestSnapshot.current=snapshot;}else {const server=snapshotFromServer(sceneData);if(server)latestSnapshot.current=server;}},[snapshot,sceneData]);
  useEffect(()=>{
    if(externalRefresh)return;
    const caseId=typeof sceneData==='object'&&sceneData!==null&&typeof (sceneData as any).case?.caseId==='string'? (sceneData as any).case.caseId:null;
    const reader=typeof refreshReader==='function'?refreshReader:(caseId?()=>fetch(`/api/v1/cases/${encodeURIComponent(caseId)}/scene`).then(async response=>{if(!response.ok)throw new Error('refresh_failed');return response.json();}):null);
    if(typeof reader!=='function')return;
    const onFocus=()=>{
      const request=++refreshRevision.current;
      void refreshHangarScene(reader,latestSnapshot.current).then((result)=>{
        if(request!==refreshRevision.current)return;
        const currentRevision=latestSnapshot.current?.revision;
        const resultRevision=result.snapshot?.revision;
        if(result.valid&&currentRevision!==null&&currentRevision!==undefined&&resultRevision!==null&&resultRevision!==undefined&&resultRevision<currentRevision)return;
        latestSnapshot.current=result.snapshot;
        if(result.valid&&result.scene){
          const view=buildHangarServerSceneView(result.scene);
          if(view)setRefreshedView(view);
        }
        onRefresh?.(result);
      });
    };
    window.addEventListener('focus',onFocus);
    return ()=>window.removeEventListener('focus',onFocus);
  },[refreshReader,externalRefresh,sceneData,onRefresh]);
  const pointerRef=useRef<{x:number;y:number;lastX:number;lastY:number;max:number;dragging:boolean}|null>(null);
  const zoomRef=useRef(onZoom); zoomRef.current=onZoom;
  const [wheelElement,setWheelElement]=useState<HTMLElement|null>(null);
  useEffect(()=>{
    if(!wheelElement)return;
    const handleWheel=(event:WheelEvent)=>{
      if(event.defaultPrevented||!zoomRef.current||!Number.isFinite(event.deltaY))return;
      event.preventDefault();
      zoomRef.current(event.deltaY);
    };
    wheelElement.addEventListener('wheel',handleWheel,{passive:false});
    return ()=>wheelElement.removeEventListener('wheel',handleWheel);
  },[wheelElement]);
  const pointerProps:HangarCanvasInteractions={
    onPointerDown:(event)=>{
      if(event.button!==0||!Number.isFinite(event.clientX)||!Number.isFinite(event.clientY))return;
      pointerRef.current={x:event.clientX,y:event.clientY,lastX:event.clientX,lastY:event.clientY,max:0,dragging:false};
      event.currentTarget.setPointerCapture?.(event.pointerId);
    },
    onPointerMove:(event)=>{
      const start=pointerRef.current;
      if(!start||!Number.isFinite(event.clientX)||!Number.isFinite(event.clientY))return;
      const dx=event.clientX-start.x,dy=event.clientY-start.y;
      start.max=Math.max(start.max,Math.hypot(dx,dy));
      if(start.max>6){
        onOrbit?.(start.dragging?event.clientX-start.lastX:dx,start.dragging?event.clientY-start.lastY:dy);
        start.dragging=true;
      }
      start.lastX=event.clientX;start.lastY=event.clientY;
    },
    onPointerUp:(event)=>{
      const start=pointerRef.current;pointerRef.current=null;
      if(!start||!Number.isFinite(event.clientX)||!Number.isFinite(event.clientY))return;
      const distance=Math.max(start.max,Math.hypot(event.clientX-start.x,event.clientY-start.y));
      if(distance>6)return;
      const rect=event.currentTarget.getBoundingClientRect();
      const hit=raycastHangarSelection(sceneGroup,ownedCamera,event.clientX-rect.left,event.clientY-rect.top,rect.width,rect.height);
      if(!hit)return;
      const handler=hit.object.userData.selectionHandler;
      if(typeof handler==='function')handler(hit.objectId,hit.object);
    },
    onPointerCancel:()=>{pointerRef.current=null;},
    onWheel:(event)=>{
      if(event.defaultPrevented||!onZoom||!Number.isFinite(event.deltaY))return;
      event.preventDefault();
      onZoom(event.deltaY);
    },
  };
  useEffect(()=>{if(camera)setOwnedCamera(camera)},[camera]);
  useEffect(()=>{if(radius!==undefined&&Number.isFinite(radius)&&radius>0&&reducedMotion)applyHangarOwnedCamera(ownedCamera,radius,azimuthDegrees,polarDegrees,target)},[ownedCamera,radius,azimuthDegrees,polarDegrees,target,reducedMotion]);
  useEffect(()=>{if(applyHangarRoofCutaway(sceneGroup,ownedCamera))requestInvalidate();},[sceneGroup,ownedCamera,requestInvalidate,radius,azimuthDegrees,polarDegrees,target,reducedMotion]);
  useEffect(()=>{
    if(!sceneGroup||!avatar||typeof avatar !== 'object')return;
    const position=(avatar as any); if(typeof position.x !== 'number'||typeof position.z !== 'number')return;
    let avatarNode:any=null;
    sceneGroup.traverse((node:any)=>{if(!avatarNode&&node.name==='Avatar')avatarNode=node;});
    if(avatarNode){avatarNode.position.x=position.x; avatarNode.position.z=position.z; if(typeof avatarHeading==='number'&&Number.isFinite(avatarHeading))avatarNode.rotation.y=avatarHeading;}
  },[sceneGroup,avatar,avatarHeading,reducedMotion,requestInvalidate]);
  useEffect(()=>{requestInvalidate()},[requestInvalidate,effectiveSceneData,avatar,avatarHeading,selection,route,ownedCamera,sceneGroup,radius,target?.x,target?.y,target?.z,azimuthDegrees,polarDegrees]);
  useEffect(()=>{requestInvalidate()},[requestInvalidate,selection]);
  const [contextLost,setContextLost]=useState(false);
  if (contextLost) return null;
  if (!canvasComponent) return createElement('canvas',{'aria-label':'3D hangar scene','data-hangar-visible-fallback':'true'});
  const frame=createElement(HangarDemandFrame,{camera:ownedCamera,sceneGroup,invalidate:requestInvalidate,target,radius,azimuthDegrees,polarDegrees,reducedMotion,onCameraAzimuthChange});
  const capture=invalidationCapture?createElement(invalidationCapture):null;
  const handleCreated=(state:any)=>{
    applyHangarRendererSettings(state?.gl);
    onCreated?.(state);
    const element=state?.gl?.domElement ?? state?.canvas;
    if(element && typeof element.addEventListener==='function'){
      setWheelElement(element);
      element.addEventListener('webglcontextlost',(event:any)=>{event.preventDefault?.();setContextLost(true);onContextLost?.();},{once:true});
    }
  };
  const canvas=createElement(canvasComponent,getHangarDemandCanvasProps(ownedCamera,handleCreated,pointerProps),sceneGroup?createElement('primitive',{object:sceneGroup}):createElement('group',{'data-hangar-visible-fallback':'true'}),capture,frame);
  return createElement(HangarLabelOverlay,{sceneGroup,camera:ownedCamera,sceneData:effectiveSceneData,avatar,mode,selection,revision:labelRevision},canvas);
}

type HangarLabelKind = 'aircraft' | 'selected' | 'rack' | 'rack-units' | 'nearest' | 'locator';
type HangarLabelEntry = { id: string; text: string; anchor: THREE.Object3D | null; kind: HangarLabelKind };
const HANGAR_LABEL_PRIORITY: Record<HangarLabelKind, number> = {
  rack: 0, nearest: 1, locator: 2, 'rack-units': 3, selected: 4, aircraft: 5,
};

export function HangarLabelOverlay({sceneGroup,camera,sceneData,avatar,mode,selection,revision=0,children}:{sceneGroup?:THREE.Group|null;camera:THREE.PerspectiveCamera;sceneData?:unknown;avatar?:unknown;mode?:HangarCameraMode;selection?:unknown;revision?:number;children?:ReactNode}){
  const host=useRef<HTMLDivElement|null>(null);
  const data=useMemo(()=>{
    const entries:HangarLabelEntry[]=[]; let mappingFailed=false;
    if(!sceneGroup)return {entries,mappingFailed:true};
    const root=typeof sceneData==='object'&&sceneData!==null?sceneData as Record<string,unknown>:{};
    const cases=Array.isArray(root.cases)?root.cases:(Array.isArray(root.caseList)?root.caseList:null);
    for(const model of [0,1,2]){
      const letter=['A','B','C'][model], caseId=`cp-case-${letter.toLowerCase()}`; let count=0,aircraft:any=null;
      if(cases&&!cases.some(entry=>entry&&typeof entry==='object'&&entry.caseId===caseId))continue;
      sceneGroup.traverse(o=>{if(/^Aircraft[A-C]$/.test(o.name)&&o.name===`Aircraft${letter}`){count++;if(!aircraft)aircraft=o;}});
      if(count!==1){mappingFailed=true;continue;}
      const singleValue=root.case&&typeof root.case==='object'?root.case as Record<string,unknown>:null;
      const singleCase=singleValue&&singleValue.caseId===caseId?[singleValue]:null;
      const caseSource=cases||singleCase;
      const text=buildHangarAircraftLabelText({cases:caseSource},caseId);
      if(count===1&&!text){mappingFailed=true;continue;}
      if(count===1&&text){entries.push({id:`SYN-CP-${letter}-AIR-001`,text,anchor:aircraft,kind:'aircraft'});}
    }
    if(typeof selection==='string'){
      const aircraftSelection=/^SYN-CP-([ABC])-AIR-001$/.exec(selection);
      if(aircraftSelection){
        let count=0;
        sceneGroup.traverse(o=>{if(o.name===`Aircraft${aircraftSelection[1]}`)count++;});
        if(count!==1)mappingFailed=true;
      }else{
        const selected=buildHangarSelectedObjectLabel(sceneData,selection); let anchor:any=null,count=0;
        sceneGroup.traverse(o=>{if(typeof o.userData.objectId==='string'&&o.userData.objectId===selection){count++;if(!anchor)anchor=o;}});
        if(!selected||count!==1||!anchor){mappingFailed=true;}else entries.push({id:selection,text:selected,anchor,kind:'selected'});
      }
    }
    if(mode){
      const rack=sceneGroup.getObjectByName('RackDataRoomLabelAnchor');
      if(rack) entries.push({id:'data-room',text:'Data Room',anchor:rack,kind:'rack'});
      const firstUnit=sceneGroup.getObjectByName(`${hangarManifest.rack.units[0].node}LabelAnchor`);
      if(firstUnit) entries.push({id:'rack-units',text:'',anchor:firstUnit,kind:'rack-units'});
      const position=avatar && typeof avatar==='object' ? avatar as {x?:unknown;z?:unknown} : null;
      if(position && typeof position.x==='number' && typeof position.z==='number' && cases){
        let nearest:{distance:number;caseId:string;name:string;anchor:THREE.Object3D}|null=null;
        for(const candidate of cases){
          if(!candidate||typeof candidate!=='object')continue;
          const entry=candidate as {caseId?:unknown;name?:unknown};
          if(typeof entry.caseId!=='string'||typeof entry.name!=='string')continue;
          const letter=/^cp-case-([abc])$/.exec(entry.caseId)?.[1]?.toUpperCase();
          const anchor=letter?sceneGroup.getObjectByName(`FloorMarker${letter}`):undefined;
          if(!anchor)continue;
          const point=anchor.getWorldPosition(new THREE.Vector3());
          const distance=Math.hypot(point.x-position.x,point.z-position.z);
          if(!nearest||distance<nearest.distance)nearest={distance,caseId:entry.caseId,name:entry.name,anchor};
        }
        if(nearest)entries.push({id:`nearest-${nearest.caseId}`,text:nearest.name,anchor:nearest.anchor,kind:'nearest'});
      }
      const locator=mode==='overview'?sceneGroup.getObjectByName('AvatarLocator'):undefined;
      if(locator)entries.push({id:'avatar-locator',text:'You are here',anchor:locator,kind:'locator'});
    }
    return {entries,mappingFailed};
  },[sceneGroup,sceneData,avatar,mode,selection]);
  useEffect(()=>{
    const hostNode=host.current;
    if(!hostNode)return;
    let active=true, previousFrame='';
    const elements=Array.from(hostNode.querySelectorAll<HTMLElement>('[data-hangar-positioned]'));
    const entries=new Map(data.entries.map(entry=>[entry.id,entry]));
    const avatarNode=sceneGroup?.getObjectByName('Avatar');
    const stageNode=hostNode.closest<HTMLElement>('.hangar-stage');
    const blockers=[
      stageNode?.querySelector<HTMLElement>('.hangar-camera'),
      stageNode?.querySelector<HTMLElement>('.hangar-legend'),
    ].filter((element):element is HTMLElement=>!!element);
    const update=()=>{
      if(!active)return;
      const rect=hostNode.getBoundingClientRect();
      const width=hostNode.clientWidth||rect.width,height=hostNode.clientHeight||rect.height;
      if(width<=0||height<=0)return;
      const compact=mode==='overview'&&width<500;
      for(const element of elements){
        if(element.classList.contains('hangar-scene-label--aircraft'))element.classList.toggle('hangar-scene-label--compact',compact);
      }
      const obstacles=blockers.flatMap(element=>{
        const bounds=element.getBoundingClientRect();
        const left=Math.max(0,bounds.left-rect.left),top=Math.max(0,bounds.top-rect.top);
        const right=Math.min(width,bounds.right-rect.left),bottom=Math.min(height,bounds.bottom-rect.top);
        return right>left&&bottom>top&&(bounds.width<width||bounds.height<height)
          ? [{left,top,width:right-left,height:bottom-top}] : [];
      });
      const direction=camera.getWorldDirection(new THREE.Vector3());
      const frame=[width,height,camera.position.x,camera.position.y,camera.position.z,direction.x,direction.y,direction.z,camera.aspect,camera.fov,camera.near,camera.far,avatarNode?.position.x,avatarNode?.position.y,avatarNode?.position.z,JSON.stringify(obstacles)].join(',');
      if(frame===previousFrame)return;
      previousFrame=frame;
      sceneGroup?.updateMatrixWorld(true);
      const projected:Array<{element:HTMLElement;entry:HangarLabelEntry;x:number;y:number}>=[];
      for(const element of elements){
        const entry=entries.get(element.getAttribute('data-hangar-label')??'');
        if(!entry?.anchor){element.style.display='none';continue;}
        let anchor:THREE.Vector3;
        if(entry.kind==='aircraft'||entry.kind==='selected'){
          const bounds=new THREE.Box3().setFromObject(entry.anchor);const center=bounds.getCenter(new THREE.Vector3());
          anchor=entry.kind==='aircraft'?new THREE.Vector3(center.x,bounds.max.y+1.5,center.z):center;
        }else anchor=entry.anchor.getWorldPosition(new THREE.Vector3());
        const point=projectHangarLabelAnchor(camera,anchor);
        if(!point?.visible){element.style.display='none';continue;}
        element.style.display='block';
        projected.push({element,entry,x:(point.x*.5+.5)*width,y:(-point.y*.5+.5)*height});
      }
      projected.sort((a,b)=>HANGAR_LABEL_PRIORITY[a.entry.kind]-HANGAR_LABEL_PRIORITY[b.entry.kind]);
      const labels:HangarLabelBox[]=projected.map(({element,entry,x,y})=>({
        id:entry.id,x,y,width:element.offsetWidth,height:element.offsetHeight,
        anchor:entry.kind==='rack-units'?'below':entry.kind==='selected'?'center':'above',
      }));
      const positions=layoutHangarLabels(labels,{width,height},obstacles);
      let overcrowded=false;
      positions.forEach((position,index)=>{
        const element=projected[index].element;
        element.style.visibility=position?'visible':'hidden';
        if(position)element.style.transform=`translate(${position.left}px,${position.top}px)`;
        else overcrowded=true;
      });
      const warning=hostNode.querySelector<HTMLElement>('[data-hangar-label-overflow]');
      if(warning)warning.style.display=overcrowded?'block':'none';
    };
    const observer=typeof ResizeObserver==='function'?new ResizeObserver(()=>{previousFrame='';update();}):null;
    const onResize=()=>{previousFrame='';update();};
    observer?.observe(hostNode);
    for(const element of elements)observer?.observe(element);
    for(const element of blockers)observer?.observe(element);
    window.addEventListener('resize',onResize);
    update();
    return ()=>{active=false;observer?.disconnect();window.removeEventListener('resize',onResize);};
  },[data,camera,sceneGroup,mode,revision]);
  const mappingError=data.mappingFailed?HANGAR_LABEL_MAPPING_ERROR:null;
  return createElement('div',{ref:host,className:'hangar-label-host','data-hangar-label-host':'true',style:{position:'relative'}},children as any,
    mappingError?createElement('p',{role:'alert'},mappingError):null,
    createElement('p',{role:'status',className:'hangar-label-overflow','data-hangar-label-overflow':'true',style:{display:'none'}},'Some scene labels are hidden. Use the fleet and Open dossiers controls.'),
    data.entries.map(entry=>createElement('div',{key:entry.id,className:`${entry.kind==='rack-units'?'':'hangar-scene-label '}hangar-scene-label--${entry.kind}`,'data-hangar-label':entry.id,'data-hangar-positioned':'true','aria-hidden':entry.kind==='aircraft'||entry.kind==='selected'?'true':undefined,style:{position:'absolute',left:0,top:0,zIndex:1,pointerEvents:'none',whiteSpace:'pre-line',...(entry.kind==='aircraft'||entry.kind==='selected'?{background:HANGAR_SCENE_THEME.labelBackground,color:HANGAR_SCENE_THEME.labelText,border:`1px solid ${HANGAR_SCENE_THEME.labelMuted}`} : {}),display:'none'}},
      entry.kind==='rack-units'?createElement('div',{className:'hangar-rack-label-list'},hangarManifest.rack.units.map(unit=>createElement('div',{key:unit.source,className:'hangar-scene-label hangar-scene-label--rack-unit','data-hangar-label':`source-${unit.source}`,style:{display:'block'}},unit.source))):entry.text)));
}
export default HangarCanvasAdapter;
