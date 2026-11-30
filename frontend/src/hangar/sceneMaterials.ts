import * as THREE from 'three';

/** Surface finish for an untextured standard material; the palette colour stays the only visual token. */
export type HangarMaterialFinish = { roughness?: number; metalness?: number };

export const HANGAR_FINISH = {
  /** Painted aircraft skin: satin, slightly reflective. */
  paint: { roughness: 0.42, metalness: 0.08 },
  /** Bare or anodised metal trim such as nacelles and gear. */
  metal: { roughness: 0.55, metalness: 0.22 },
  /** Cockpit and cabin glazing. */
  glass: { roughness: 0.22, metalness: 0.35 },
  /** Sealed epoxy hangar floor. */
  floor: { roughness: 0.5, metalness: 0.02 },
  /** Painted steel structure and cabinets. */
  steel: { roughness: 0.6, metalness: 0.18 },
  /** Matte cloth and rubber. */
  matte: { roughness: 0.72, metalness: 0.05 },
} as const satisfies Record<string, HangarMaterialFinish>;

/** Creates an untextured scene material using the existing hangar palette. */
export function createHangarMaterial(color: string, basic = false, opacity = 1, finish: HangarMaterialFinish = HANGAR_FINISH.matte): THREE.MeshStandardMaterial | THREE.MeshBasicMaterial {
  const result = basic
    ? new THREE.MeshBasicMaterial({ color, transparent: opacity < 1, opacity })
    : new THREE.MeshStandardMaterial({
      color,
      roughness: finish.roughness ?? HANGAR_FINISH.matte.roughness,
      metalness: finish.metalness ?? HANGAR_FINISH.matte.metalness,
      transparent: opacity < 1,
      opacity,
    });
  const textureSlots = [
    'map', 'alphaMap', 'aoMap', 'bumpMap', 'displacementMap', 'emissiveMap', 'envMap', 'metalnessMap',
    'normalMap', 'roughnessMap', 'clearcoatMap', 'clearcoatNormalMap', 'clearcoatRoughnessMap',
    'iridescenceMap', 'iridescenceThicknessMap', 'sheenColorMap', 'sheenRoughnessMap', 'thicknessMap',
    'transmissionMap', 'specularIntensityMap', 'specularColorMap', 'lightMap',
  ];
  Object.assign(result, Object.fromEntries(textureSlots.map(slot => [slot, null])));
  return result;
}
