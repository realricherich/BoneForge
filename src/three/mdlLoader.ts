import * as THREE from 'three';
import type {
  BodyModProportionId,
  BoneInjectionRule,
  BossNpcModel,
  ClothVisibility,
} from '../types/boneforge';
import {resolveParentAnchor} from '../utils/modImporter';

export type ClothSlotKey = keyof ClothVisibility;

export interface ParsedMdlSubmesh {
  id: string;
  meshIndex: number;
  name: string;
  materialName: string;
  clothSlot: ClothSlotKey;
  positions: Float32Array;
  normals: Float32Array;
  uvs: Float32Array;
  skinIndices: Uint16Array;
  skinWeights: Float32Array;
  indices: Uint16Array;
  boneNamesUsed: string[];
  triangleCount: number;
}

export interface ParsedFfxivMdl {
  fileName: string;
  radius: number;
  boundsCenter: THREE.Vector3;
  boundsRadius: number;
  boneNames: string[];
  materialNames: string[];
  submeshes: ParsedMdlSubmesh[];
}

export interface BuiltRigScene {
  group: THREE.Group;
  skeleton: THREE.Skeleton;
  boneMap: Map<string, THREE.Bone>;
  restLocalPos: Map<string, THREE.Vector3>;
  parentMap: Map<string, string | null>;
  proportionRings: {
    boneName: string;
    ring: THREE.LineLoop;
    baseRadius: number;
    axisScaleMode: 'bust' | 'waist' | 'rib' | 'hip' | 'glute' | 'thigh';
  }[];
  loadedMdlMeshes: {
    submeshId: string;
    name: string;
    materialName: string;
    clothSlot: ClothSlotKey;
    triangleCount: number;
    dominantRgb: [number, number, number];
    boundBoneNames: string[];
    mesh: THREE.SkinnedMesh;
    material: THREE.MeshStandardMaterial;
    originalColors: Float32Array;
  }[];
  dispose: () => void;
}

export interface ConnectedBoneResolution {
  boneName: string | null;
  childBones: string[];
  syncedChildBones: string[];
  connectedSubmeshIds: string[];
}

interface BodyModTuning {
  shoulderScale: number;
  bustScale: THREE.Vector3;
  bustOffsetZ: number;
  ribScaleX: number;
  waistScaleX: number;
  hipScaleX: number;
  gluteScale: THREE.Vector3;
  thighScale: number;
}

export const BODY_MOD_TUNINGS: Record<BodyModProportionId, BodyModTuning> = {
  native: {
    shoulderScale: 1.0,
    bustScale: new THREE.Vector3(1, 1, 1),
    bustOffsetZ: 0,
    ribScaleX: 1.0,
    waistScaleX: 1.0,
    hipScaleX: 1.0,
    gluteScale: new THREE.Vector3(1, 1, 1),
    thighScale: 1.0,
  },
  bibo_plus: {
    shoulderScale: 0.95,
    bustScale: new THREE.Vector3(1.26, 1.22, 1.34),
    bustOffsetZ: 0.016,
    ribScaleX: 0.94,
    waistScaleX: 0.84,
    hipScaleX: 1.16,
    gluteScale: new THREE.Vector3(1.16, 1.14, 1.35),
    thighScale: 1.14,
  },
  yas_skeleton: {
    shoulderScale: 0.96,
    bustScale: new THREE.Vector3(1.18, 1.16, 1.24),
    bustOffsetZ: 0.01,
    ribScaleX: 0.91,
    waistScaleX: 0.80,
    hipScaleX: 1.22,
    gluteScale: new THREE.Vector3(1.22, 1.18, 1.32),
    thighScale: 1.2,
  },
  ivcs2: {
    shoulderScale: 1.0,
    bustScale: new THREE.Vector3(1.12, 1.1, 1.14),
    bustOffsetZ: 0.006,
    ribScaleX: 0.98,
    waistScaleX: 0.92,
    hipScaleX: 1.1,
    gluteScale: new THREE.Vector3(1.12, 1.1, 1.16),
    thighScale: 1.08,
  },
  tbse: {
    shoulderScale: 1.18,
    bustScale: new THREE.Vector3(1.05, 0.78, 0.65),
    bustOffsetZ: -0.014,
    ribScaleX: 1.18,
    waistScaleX: 1.08,
    hipScaleX: 0.95,
    gluteScale: new THREE.Vector3(0.95, 0.95, 0.92),
    thighScale: 1.1,
  },
  gen3: {
    shoulderScale: 0.98,
    bustScale: new THREE.Vector3(1.14, 1.12, 1.16),
    bustOffsetZ: 0.008,
    ribScaleX: 0.96,
    waistScaleX: 0.89,
    hipScaleX: 1.12,
    gluteScale: new THREE.Vector3(1.12, 1.1, 1.18),
    thighScale: 1.1,
  },
};

const CANONICAL_REST_WORLD: Record<string, [number, number, number]> = {
  n_root: [0, 0, 0],
  n_hara: [0, 0.88, 0],
  j_kosi: [0, 0.9, 0],
  j_sebo_a: [0, 1.01, 0],
  j_sebo_b: [0, 1.15, 0],
  j_sebo_c: [0, 1.29, 0],
  j_kubi: [0, 1.43, 0],
  j_kao: [0, 1.56, 0],
  j_ude_a_l: [0.155, 1.33, -0.01],
  j_ude_b_l: [0.31, 1.13, 0],
  j_te_l: [0.41, 0.92, 0.035],
  j_ude_a_r: [-0.155, 1.33, -0.01],
  j_ude_b_r: [-0.31, 1.13, 0],
  j_te_r: [-0.41, 0.92, 0.035],
  j_asi_a_l: [0.088, 0.85, 0],
  j_asi_b_l: [0.096, 0.47, 0.015],
  j_asi_c_l: [0.096, 0.08, 0],
  j_asi_a_r: [-0.088, 0.85, 0],
  j_asi_b_r: [-0.096, 0.47, 0.015],
  j_asi_c_r: [-0.096, 0.08, 0],
  j_mune_l: [0.068, 1.245, 0.085],
  j_mune_r: [-0.068, 1.245, 0.085],
  j_siri_l: [0.072, 0.88, -0.068],
  j_siri_r: [-0.072, 0.88, -0.068],
  iv_hara: [0, 1.03, 0],
  iv_futo_l: [0.092, 0.69, 0.008],
  iv_futo_r: [-0.092, 0.69, 0.008],
  j_ex_wing_a_l: [0.14, 1.36, -0.11],
  j_ex_wing_b_l: [0.42, 1.49, -0.18],
  j_ex_wing_a_r: [-0.14, 1.36, -0.11],
  j_ex_wing_b_r: [-0.42, 1.49, -0.18],
  j_ex_halo_root: [0, 1.68, -0.18],
  j_mimi_l: [0.055, 1.72, -0.01],
  j_mimi_r: [-0.055, 1.72, -0.01],
  j_sippo_a: [0, 0.62, -0.08],
  j_sippo_b: [0.05, 0.36, -0.16],
  j_sippo_c: [0.18, 0.14, -0.12],
};

function createRingLoop(radius: number, color: number, opacity: number): THREE.LineLoop {
  const segs = 36;
  const pts: THREE.Vector3[] = [];
  for (let i = 0; i < segs; i++) {
    const a = (i / segs) * Math.PI * 2;
    pts.push(new THREE.Vector3(Math.cos(a) * radius, 0, Math.sin(a) * radius * 0.78));
  }
  const geom = new THREE.BufferGeometry().setFromPoints(pts);
  const mat = new THREE.LineBasicMaterial({
    color,
    transparent: true,
    opacity,
    depthTest: false,
  });
  return new THREE.LineLoop(geom, mat);
}

const COLOR_NAME_FALLBACK_RGB: Record<string, [number, number, number]> = {
  obsidian: [34, 38, 48],
  charcoal: [72, 78, 92],
  slate: [108, 120, 140],
  silver: [176, 184, 198],
  ivory: [224, 212, 198],
  crimson: [198, 66, 78],
  amber: [212, 138, 64],
  gold: [218, 182, 74],
  emerald: [68, 168, 114],
  teal: [64, 168, 174],
  cerulean: [78, 164, 224],
  cobalt: [74, 112, 214],
  indigo: [108, 88, 206],
  violet: [152, 92, 204],
  rose: [210, 102, 152],
};

export function sampleTextureDominantRgb(
  tex: THREE.Texture | null | undefined,
): [number, number, number] {
  const img = tex?.image as {data?: Uint8Array} | undefined;
  if (img?.data instanceof Uint8Array && img.data.length >= 4) {
    let rSum = 0;
    let gSum = 0;
    let bSum = 0;
    let count = 0;
    const total = Math.floor(img.data.length / 4);
    const step = Math.max(1, Math.floor(total / 256));
    for (let i = 0; i < total; i += step) {
      const p = i * 4;
      if (img.data[p + 3] < 64) continue;
      const r = img.data[p];
      const g = img.data[p + 1];
      const b = img.data[p + 2];
      if (r + g + b < 24) continue;
      rSum += r;
      gSum += g;
      bSum += b;
      count++;
    }
    if (count > 0) {
      return [Math.round(rSum / count), Math.round(gSum / count), Math.round(bSum / count)];
    }
  }
  return [138, 150, 172];
}

export function inferCanonicalParent(boneName: string): string {
  const l = boneName.toLowerCase();
  switch (l) {
    case 'n_root': return '';
    case 'n_hara': return 'n_root';
    case 'j_kosi': return 'n_hara';
    case 'j_sebo_a': return 'n_hara';
    case 'j_sebo_b': return 'j_sebo_a';
    case 'j_sebo_c': return 'j_sebo_b';
    case 'j_kubi': return 'j_sebo_c';
    case 'j_kao': return 'j_kubi';
    case 'j_ude_a_l':
    case 'j_ude_a_r':
      return 'j_sebo_c';
    case 'j_ude_b_l':
    case 'n_hkata_l':
      return 'j_ude_a_l';
    case 'j_ude_b_r':
    case 'n_hkata_r':
      return 'j_ude_a_r';
    case 'j_te_l':
    case 'n_hhiji_l':
      return 'j_ude_b_l';
    case 'j_te_r':
    case 'n_hhiji_r':
      return 'j_ude_b_r';
    case 'n_hte_l': return 'j_te_l';
    case 'n_hte_r': return 'j_te_r';
    case 'j_asi_a_l':
    case 'j_asi_a_r':
      return 'j_kosi';
    case 'j_asi_b_l':
    case 'iv_futo_l':
      return 'j_asi_a_l';
    case 'j_asi_b_r':
    case 'iv_futo_r':
      return 'j_asi_a_r';
    case 'j_asi_c_l': return 'j_asi_b_l';
    case 'j_asi_c_r': return 'j_asi_b_r';
    case 'j_asi_d_l':
    case 'j_asi_e_l':
    case 'n_asi_e_l':
      return 'j_asi_c_l';
    case 'j_asi_d_r':
    case 'j_asi_e_r':
    case 'n_asi_e_r':
      return 'j_asi_c_r';
    case 'iv_hara': return 'j_sebo_a';
  }

  const isRight = l.endsWith('_r') || l.includes('_r_');
  if (l.includes('hkata')) return isRight ? 'j_ude_a_r' : 'j_ude_a_l';
  if (l.includes('hhiji')) return isRight ? 'j_ude_b_r' : 'j_ude_b_l';
  if (l.includes('hte_') || l.includes('oya') || l.includes('hito') || l.includes('naka') || l.includes('kusuri') || l.includes('koyu') || l.includes('yubi') || l.includes('finger')) {
    return isRight ? 'j_te_r' : 'j_te_l';
  }
  if (l.includes('te_') || l.includes('hand')) return isRight ? 'j_ude_b_r' : 'j_ude_b_l';
  if (l.includes('ude_b') || l.includes('bicep') || l.includes('elbow')) return isRight ? 'j_ude_a_r' : 'j_ude_a_l';
  if (l.includes('ude_a') || l.includes('kata')) return 'j_sebo_c';
  if (l.includes('hiza')) return isRight ? 'j_asi_b_r' : 'j_asi_b_l';
  if (l.includes('asi_d') || l.includes('asi_e') || l.includes('tumasaki') || l.includes('toe')) return isRight ? 'j_asi_c_r' : 'j_asi_c_l';
  if (l.includes('asi_c') || l.includes('foot') || l.includes('calf')) return isRight ? 'j_asi_b_r' : 'j_asi_b_l';
  if (l.includes('futo')) return isRight ? 'j_asi_a_r' : 'j_asi_a_l';
  if (l.includes('asi_b')) return isRight ? 'j_asi_a_r' : 'j_asi_a_l';
  if (l.includes('siri') || l.includes('oshiri') || l.includes('asi_a') || l.includes('skirt') || l.includes('sippo') || l.includes('dress') || l.includes('coat') || l.includes('tail')) {
    return 'j_kosi';
  }
  if (l.includes('mimi') || l.includes('kami') || l.includes('hair') || l.includes('eye') || l.includes('face') || l.startsWith('j_f_') || l.includes('kao') || l.includes('jaw') || l.includes('brow') || l.includes('lip')) {
    return 'j_kao';
  }
  if (l.includes('mune') || l.includes('chichi') || l.includes('wing') || l.includes('sako') || l.includes('rib')) {
    return 'j_sebo_c';
  }
  if (l.includes('sebo_c')) return 'j_sebo_b';
  if (l.includes('sebo_b')) return 'j_sebo_a';
  if (l.includes('sebo') || l.includes('hara') || l.includes('waist')) return 'j_sebo_a';
  return 'n_root';
}

export interface RigLandmarks {
  groundY: number;
  neckY: number;
  neckCenter: THREE.Vector3;
  shoulderHalfX: number;
  bodyHeight: number;
}

export function measureRigLandmarks(mdls: ParsedFfxivMdl[]): RigLandmarks {
  let minY = Infinity;
  let maxBodyY = -Infinity;
  let faceMinY = Infinity;
  let faceSumX = 0;
  let faceSumZ = 0;
  let faceCount = 0;

  const subs = mdls.flatMap((m) => m.submeshes);
  const nonAccessorySubs = subs.filter((s) => s.clothSlot !== 'accessories');
  const measureSubs = nonAccessorySubs.length > 0 ? nonAccessorySubs : subs;

  for (const sub of measureSubs) {
    const vc = Math.floor(sub.positions.length / 3);
    for (let i = 0; i < vc; i++) {
      const x = sub.positions[i * 3];
      const y = sub.positions[i * 3 + 1];
      const z = sub.positions[i * 3 + 2];
      if (y < minY) minY = y;
      if (sub.clothSlot === 'face') {
        if (y < faceMinY) faceMinY = y;
        faceSumX += x;
        faceSumZ += z;
        faceCount++;
      } else if (sub.clothSlot === 'body' || sub.clothSlot === 'top') {
        if (y > maxBodyY) maxBodyY = y;
      }
    }
  }

  const groundY = Number.isFinite(minY) && Math.abs(minY) < 0.25 ? minY : 0;
  const neckY = Number.isFinite(faceMinY)
    ? faceMinY
    : Number.isFinite(maxBodyY)
      ? maxBodyY
      : 1.43;
  const neckCenter =
    faceCount > 0
      ? new THREE.Vector3(faceSumX / faceCount, neckY, faceSumZ / faceCount)
      : new THREE.Vector3(0, neckY, 0);

  let shoulderHalfX = 0;
  const shoulderMinY = neckY - Math.max(0.12, (neckY - groundY) * 0.16);
  for (const sub of measureSubs) {
    if (sub.clothSlot !== 'body' && sub.clothSlot !== 'top') continue;
    const vc = Math.floor(sub.positions.length / 3);
    for (let i = 0; i < vc; i++) {
      const x = Math.abs(sub.positions[i * 3]);
      const y = sub.positions[i * 3 + 1];
      if (y >= shoulderMinY && y <= neckY && x <= 0.26) {
        if (x > shoulderHalfX) shoulderHalfX = x;
      }
    }
  }
  if (shoulderHalfX < 0.06) shoulderHalfX = 0.155;

  return {
    groundY,
    neckY,
    neckCenter,
    shoulderHalfX,
    bodyHeight: Math.max(0.5, neckY - groundY),
  };
}

export function retargetImportedMdlsToBase(
  baseMdls: ParsedFfxivMdl[],
  importedMdls: ParsedFfxivMdl[],
): ParsedFfxivMdl[] {
  if (baseMdls.length === 0 || importedMdls.length === 0) return importedMdls;
  const target = measureRigLandmarks(baseMdls);
  const srcSubs = importedMdls.flatMap((m) => m.submeshes);
  const nonAcc = srcSubs.filter((s) => s.clothSlot !== 'accessories');
  const measureSubs = nonAcc.length > 0 ? nonAcc : srcSubs;

  let srcMinY = Infinity;
  let srcMaxY = -Infinity;
  let srcFaceMinY = Infinity;
  let srcBodyMaxY = -Infinity;
  let srcBodyMinY = Infinity;
  let srcCxSum = 0;
  let srcCzSum = 0;
  let srcCount = 0;

  for (const sub of measureSubs) {
    const vc = Math.floor(sub.positions.length / 3);
    for (let i = 0; i < vc; i++) {
      const x = sub.positions[i * 3];
      const y = sub.positions[i * 3 + 1];
      const z = sub.positions[i * 3 + 2];
      if (y < srcMinY) srcMinY = y;
      if (y > srcMaxY) srcMaxY = y;
      if (sub.clothSlot === 'face') {
        if (y < srcFaceMinY) srcFaceMinY = y;
      }
      if (sub.clothSlot === 'body' || sub.clothSlot === 'top') {
        if (y > srcBodyMaxY) srcBodyMaxY = y;
        if (y < srcBodyMinY) srcBodyMinY = y;
      }
      srcCxSum += x;
      srcCzSum += z;
      srcCount++;
    }
  }

  if (!Number.isFinite(srcMinY) || srcCount === 0) return importedMdls;

  const hasFullSpan = srcMinY < 0.22 && srcMaxY > 1.12;
  const srcGroundY = hasFullSpan ? srcMinY : 0;
  const srcNeckY = Number.isFinite(srcFaceMinY)
    ? srcFaceMinY
    : Number.isFinite(srcBodyMaxY) && srcBodyMaxY > 1.25
      ? srcBodyMaxY
      : 1.43;

  const srcHeight = Math.max(0.45, srcNeckY - srcGroundY);
  const scaleY = THREE.MathUtils.clamp(target.bodyHeight / srcHeight, 0.45, 1.45);

  let srcShoulderHalfX = 0;
  const srcShoulderMinY = srcNeckY - Math.max(0.12, srcHeight * 0.16);
  for (const sub of measureSubs) {
    if (sub.clothSlot !== 'body' && sub.clothSlot !== 'top') continue;
    const vc = Math.floor(sub.positions.length / 3);
    for (let i = 0; i < vc; i++) {
      const ax = Math.abs(sub.positions[i * 3]);
      const y = sub.positions[i * 3 + 1];
      if (y >= srcShoulderMinY && y <= srcNeckY && ax <= 0.26 && ax > srcShoulderHalfX) {
        srcShoulderHalfX = ax;
      }
    }
  }
  const scaleX =
    srcShoulderHalfX > 0.06
      ? THREE.MathUtils.clamp(target.shoulderHalfX / srcShoulderHalfX, 0.45, 1.45)
      : THREE.MathUtils.clamp(target.shoulderHalfX / 0.155, 0.45, 1.45);
  const scaleZ = (scaleX + scaleY) * 0.5;
  const srcCenterX = srcCount > 0 && Math.abs(srcCxSum / srcCount) < 0.08 ? srcCxSum / srcCount : 0;
  const srcCenterZ = 0;

  if (
    Math.abs(scaleX - 1) < 0.025 &&
    Math.abs(scaleY - 1) < 0.025 &&
    Math.abs(target.neckCenter.x - srcCenterX) < 0.02 &&
    Math.abs(target.groundY - srcGroundY) < 0.02
  ) {
    return importedMdls;
  }

  return importedMdls.map((mdl) => {
    const minB = new THREE.Vector3(Infinity, Infinity, Infinity);
    const maxB = new THREE.Vector3(-Infinity, -Infinity, -Infinity);

    const nextSubs = mdl.submeshes.map((sub) => {
      const nextPos = new Float32Array(sub.positions.length);
      const vc = Math.floor(sub.positions.length / 3);
      for (let i = 0; i < vc; i++) {
        const nx = target.neckCenter.x + (sub.positions[i * 3] - srcCenterX) * scaleX;
        const ny = target.groundY + (sub.positions[i * 3 + 1] - srcGroundY) * scaleY;
        const nz = target.neckCenter.z + (sub.positions[i * 3 + 2] - srcCenterZ) * scaleZ;
        nextPos[i * 3] = nx;
        nextPos[i * 3 + 1] = ny;
        nextPos[i * 3 + 2] = nz;
        minB.x = Math.min(minB.x, nx);
        minB.y = Math.min(minB.y, ny);
        minB.z = Math.min(minB.z, nz);
        maxB.x = Math.max(maxB.x, nx);
        maxB.y = Math.max(maxB.y, ny);
        maxB.z = Math.max(maxB.z, nz);
      }
      return {...sub, positions: nextPos};
    });

    const boundsCenter = Number.isFinite(minB.x)
      ? minB.clone().add(maxB).multiplyScalar(0.5)
      : mdl.boundsCenter;
    const boundsRadius = Number.isFinite(minB.x)
      ? Math.max(0.45, maxB.clone().sub(minB).length() * 0.5)
      : mdl.boundsRadius;

    return {
      ...mdl,
      boundsCenter,
      boundsRadius,
      submeshes: nextSubs,
    };
  });
}

/**
 * Builds a clean Proteus-style 3D Skeleton Rig + skinned FFXIV .mdl meshes
 * scaled cohesively to match the loaded subject's anatomical landmarks.
 */
export function buildProteusRigScene(
  boss: BossNpcModel,
  rules: BoneInjectionRule[],
  loadedMdls: ParsedFfxivMdl[],
  loadedTextures: Map<string, THREE.Texture>,
  options?: {mtrlTexHints?: Map<string, string[]>},
): BuiltRigScene {
  const group = new THREE.Group();
  const boneMap = new Map<string, THREE.Bone>();
  const restWorldMap = new Map<string, THREE.Vector3>();
  const restLocalPos = new Map<string, THREE.Vector3>();
  const parentMap = new Map<string, string | null>();
  const orderedBones: THREE.Bone[] = [];

  const rigLandmarks = loadedMdls.length > 0 ? measureRigLandmarks(loadedMdls) : null;
  const rigScaleY = rigLandmarks
    ? THREE.MathUtils.clamp(rigLandmarks.bodyHeight / 1.43, 0.55, 1.35)
    : 1;
  const rigScaleX = rigLandmarks
    ? THREE.MathUtils.clamp(rigLandmarks.shoulderHalfX / 0.155, 0.55, 1.35)
    : 1;
  const rigScaleZ = (rigScaleX + rigScaleY) * 0.5;
  const rigGroundY = rigLandmarks ? rigLandmarks.groundY : 0;

  const ensureBone = (
    name: string,
    parentName: string | null,
    explicitWorld?: THREE.Vector3,
    explicitLocal?: THREE.Vector3,
  ): THREE.Bone => {
    const existing = boneMap.get(name);
    if (existing) return existing;

    const bone = new THREE.Bone();
    bone.name = name;
    boneMap.set(name, bone);
    orderedBones.push(bone);

    const pName = parentName && parentName !== name ? parentName : null;
    parentMap.set(name, pName);

    let world = explicitWorld?.clone();
    if (!world) {
      const canon = CANONICAL_REST_WORLD[name.toLowerCase()];
      if (canon) {
        world = new THREE.Vector3(
          canon[0] * rigScaleX,
          rigGroundY + canon[1] * rigScaleY,
          canon[2] * rigScaleZ,
        );
      } else if (pName && restWorldMap.has(pName)) {
        const scaledDelta = (explicitLocal ?? new THREE.Vector3(0, 0.06, 0)).clone();
        scaledDelta.set(
          scaledDelta.x * rigScaleX,
          scaledDelta.y * rigScaleY,
          scaledDelta.z * rigScaleZ,
        );
        world = restWorldMap.get(pName)!.clone().add(scaledDelta);
      } else {
        world = explicitLocal?.clone() ?? new THREE.Vector3(0, rigGroundY + 0.9 * rigScaleY, 0);
      }
    }
    restWorldMap.set(name, world);
    return bone;
  };

  // 1. Native bones from catalog/actor
  for (const nb of boss.nativeBones) {
    ensureBone(
      nb.name,
      nb.parentName || (nb.name === 'n_root' ? null : 'n_root'),
      undefined,
      new THREE.Vector3(nb.localTranslation.x, nb.localTranslation.y, nb.localTranslation.z),
    );
  }

  // 2. Any extra bones required by loaded .mdl files
  for (const mdl of loadedMdls) {
    for (const bn of mdl.boneNames) {
      if (!bn) continue;
      if (!boneMap.has(bn)) {
        const inferredParent = inferCanonicalParent(bn);
        ensureBone(bn, inferredParent || null);
      }
    }
  }

  // 3. Injected / edited BoneForge rules
  for (const r of rules) {
    if (!boneMap.has(r.boneName)) {
      const resolvedP = resolveParentAnchor(r, boss.nativeBones, rules);
      const pw = restWorldMap.get(resolvedP) ?? new THREE.Vector3(0, rigGroundY + 0.9 * rigScaleY, 0);
      const world = pw.clone().add(
        new THREE.Vector3(
          r.referenceTranslation.x * rigScaleX,
          r.referenceTranslation.y * rigScaleY,
          r.referenceTranslation.z * rigScaleZ,
        ),
      );
      ensureBone(r.boneName, resolvedP, world);
    }
  }

  // Wire parent-child hierarchy & compute local rest offsets
  for (const bone of orderedBones) {
    const pName = parentMap.get(bone.name);
    const parentBone = pName ? boneMap.get(pName) : undefined;
    const world = restWorldMap.get(bone.name) ?? new THREE.Vector3();
    if (parentBone) {
      const pWorld = restWorldMap.get(parentBone.name) ?? new THREE.Vector3();
      const local = world.clone().sub(pWorld);
      bone.position.copy(local);
      restLocalPos.set(bone.name, local.clone());
      parentBone.add(bone);
    } else {
      bone.position.copy(world);
      restLocalPos.set(bone.name, world.clone());
      group.add(bone);
    }
  }

  group.updateMatrixWorld(true);
  const skeleton = new THREE.Skeleton(orderedBones);

  // Subtle Body Mod proportion reference wireframe rings (pure technical guides, never a fake body)
  const proportionRings: BuiltRigScene['proportionRings'] = [];
  const addGuideRing = (
    boneName: string,
    baseRadius: number,
    color: number,
    axisScaleMode: BuiltRigScene['proportionRings'][number]['axisScaleMode'],
  ) => {
    const bone = boneMap.get(boneName);
    if (!bone) return;
    const ring = createRingLoop(baseRadius * rigScaleX, color, 0.45);
    ring.renderOrder = 5;
    bone.add(ring);
    proportionRings.push({boneName, ring, baseRadius: baseRadius * rigScaleX, axisScaleMode});
  };

  addGuideRing('j_sebo_c', 0.145, 0x38bdf8, 'rib');
  addGuideRing('iv_hara', 0.112, 0x22d3ee, 'waist');
  addGuideRing('j_kosi', 0.148, 0x818cf8, 'hip');
  addGuideRing('j_mune_l', 0.048, 0xf472b6, 'bust');
  addGuideRing('j_mune_r', 0.048, 0xf472b6, 'bust');
  addGuideRing('j_siri_l', 0.058, 0xc084fc, 'glute');
  addGuideRing('j_siri_r', 0.058, 0xc084fc, 'glute');
  addGuideRing('iv_futo_l', 0.068, 0x60a5fa, 'thigh');
  addGuideRing('iv_futo_r', 0.068, 0x60a5fa, 'thigh');

  // Attach REAL loaded FFXIV .mdl meshes (when user loads .mdl/.tex)
  const loadedMdlMeshes: BuiltRigScene['loadedMdlMeshes'] = [];
  const boneIndexMap = new Map<string, number>();
  orderedBones.forEach((b, idx) => boneIndexMap.set(b.name.toLowerCase(), idx));

  const texEntries = Array.from(loadedTextures.entries());
  const mtrlTexHints = options?.mtrlTexHints;
  const isUtilityMap = (name: string) => /_(n|m|s|id|mask|normal|multi)\b|_n\.tex|_m\.tex|_s\.tex/i.test(name);
  const isOverrideKey = (name: string) => name.toLowerCase().startsWith('override::');
  const isProceduralKey = (name: string) => /^mt_[^/\\]+\.mtrl$/i.test(name.trim());
  const isImportedKey = (name: string) => !isOverrideKey(name) && !isProceduralKey(name);

  const findMatchingTexture = (
    materialName: string,
    submeshName: string,
    clothSlot: ClothSlotKey,
  ): THREE.Texture | null => {
    if (texEntries.length === 0) return null;

    const matNorm = materialName.toLowerCase().replace(/\\/g, '/').replace(/^\/+/, '');
    const matBase = matNorm.replace(/^.*\//, '');

    // 1. Material -> .mtrl -> .tex link resolution (imported diffuse textures preferred, utility maps excluded)
    if (mtrlTexHints) {
      const hintPaths =
        mtrlTexHints.get(matNorm) ??
        mtrlTexHints.get(matBase) ??
        mtrlTexHints.get(matBase.replace(/\.mtrl$/, ''));
      if (hintPaths && hintPaths.length > 0) {
        const sortedHints = [...hintPaths]
          .filter((h) => !isUtilityMap(h))
          .sort((a, b) => {
            const aScore = /(_d\.tex|_base|diff)/i.test(a) ? 5 : 1;
            const bScore = /(_d\.tex|_base|diff)/i.test(b) ? 5 : 1;
            return bScore - aScore;
          });
        for (const hint of sortedHints) {
          const hintNorm = hint.toLowerCase().replace(/\\/g, '/').replace(/^\/+/, '');
          const hintBase = hintNorm.replace(/^.*\//, '');
          for (const [texName, tex] of texEntries) {
            if (!isImportedKey(texName)) continue;
            const tLow = texName.toLowerCase().replace(/\\/g, '/').replace(/^\/+/, '');
            if (tLow === hintNorm || tLow.endsWith(`/${hintBase}`) || tLow === hintBase) {
              return tex;
            }
          }
        }
      }
    }

    // 2. Direct imported texture match by material token or submesh token (diffuse only)
    const mLower = matBase.replace(/^mt_/, '').replace(/\.mtrl$/, '').replace(/_[a-z]$/, '');
    const sLower = submeshName.toLowerCase();
    const importedCandidates: [THREE.Texture, number][] = [];
    for (const [texName, tex] of texEntries) {
      if (!isImportedKey(texName)) continue;
      const tLower = texName.toLowerCase().replace(/\\/g, '/');
      if (isUtilityMap(tLower)) continue;
      const tBase = tLower.replace(/^.*\//, '').replace(/\.[a-z0-9]+$/, '');
      let score = 0;
      if (tLower === matNorm || tLower.endsWith(`/${matBase}`)) score += 24;
      if (mLower && mLower.length >= 3 && (tLower.includes(mLower) || mLower.includes(tBase))) score += 14;
      if (sLower && sLower.length >= 3 && tLower.includes(sLower)) score += 6;
      if (score > 0) {
        if (/(_d\.tex|_base|diff)/i.test(tLower)) score += 5;
        importedCandidates.push([tex, score]);
      }
    }
    if (importedCandidates.length > 0) {
      importedCandidates.sort((a, b) => b[1] - a[1]);
      return importedCandidates[0][0];
    }

    // 3. Explicit slot override (e.g. override::body from standalone skin .tex)
    for (const [texName, tex] of texEntries) {
      if (texName.toLowerCase() === `override::${clothSlot}`) {
        return tex;
      }
    }

    // 4. Slot-based match against imported textures only (strictly matching part slot, never cross-slot)
    const slotTag =
      clothSlot === 'top'
        ? '_top'
        : clothSlot === 'gloves'
          ? '_glv'
          : clothSlot === 'bottoms'
            ? '_dwn'
            : clothSlot === 'shoes'
              ? '_sho'
              : clothSlot === 'face'
                ? '_fac'
                : clothSlot === 'hair'
                  ? '_hir'
                  : clothSlot === 'head'
                    ? '_met'
                    : clothSlot === 'accessories'
                      ? '_etc'
                      : 'b0001';
    for (const [texName, tex] of texEntries) {
      if (!isImportedKey(texName)) continue;
      const tLower = texName.toLowerCase();
      if (isUtilityMap(tLower)) continue;
      if (clothSlot === 'body') {
        if (/(_top|_glv|_dwn|_sho|_met|_fac|_hir|_etc)/i.test(tLower) && !tLower.includes('b0001')) {
          continue;
        }
        if (tLower.includes('skin') || tLower.includes('body') || tLower.includes('b0001') || tLower.includes('bibo')) {
          return tex;
        }
      } else if (tLower.includes(slotTag) || tLower.includes(`/${clothSlot}/`)) {
        return tex;
      }
    }

    // 5. Procedural catalog fallback matching the submesh material or slot
    for (const [texName, tex] of texEntries) {
      if (!isProceduralKey(texName)) continue;
      const tLower = texName.toLowerCase();
      if (tLower === matNorm || tLower === matBase) {
        return tex;
      }
    }
    for (const [texName, tex] of texEntries) {
      if (!isProceduralKey(texName)) continue;
      const tLower = texName.toLowerCase();
      if (clothSlot === 'body' && tLower.includes('_body')) return tex;
      if (clothSlot !== 'body' && tLower.includes(slotTag)) return tex;
    }

    return null;
  };

  for (const mdl of loadedMdls) {
    for (const sub of mdl.submeshes) {
      const geom = new THREE.BufferGeometry();
      geom.setAttribute('position', new THREE.BufferAttribute(sub.positions, 3));
      geom.setAttribute('normal', new THREE.BufferAttribute(sub.normals, 3));
      geom.setAttribute('uv', new THREE.BufferAttribute(sub.uvs, 2));

      // Collect actually bound bones (weight > 0.04) and zero any invalid BoneTable slots
      const vertCount = sub.positions.length / 3;
      const mappedIndices = new Uint16Array(vertCount * 4);
      const cleanedWeights = new Float32Array(vertCount * 4);
      const rootIdx = boneIndexMap.get('n_root') ?? 0;
      const activeBonesSet = new Set<string>();

      for (let vi = 0; vi < vertCount; vi++) {
        let validSum = 0;
        let firstValidIdx = -1;
        for (let k = 0; k < 4; k++) {
          const localIdx = sub.skinIndices[vi * 4 + k];
          const w = sub.skinWeights[vi * 4 + k];
          const bName = localIdx < sub.boneNamesUsed.length ? sub.boneNamesUsed[localIdx] : '';
          const mapped = bName ? boneIndexMap.get(bName.toLowerCase()) : undefined;
          if (mapped !== undefined && w > 0) {
            mappedIndices[vi * 4 + k] = mapped;
            cleanedWeights[vi * 4 + k] = w;
            validSum += w;
            if (firstValidIdx < 0) firstValidIdx = mapped;
            if (w > 0.04) activeBonesSet.add(bName.toLowerCase());
          } else {
            mappedIndices[vi * 4 + k] = 0;
            cleanedWeights[vi * 4 + k] = 0;
          }
        }
        if (validSum > 0.0001) {
          const inv = 1 / validSum;
          for (let k = 0; k < 4; k++) {
            cleanedWeights[vi * 4 + k] *= inv;
            if (cleanedWeights[vi * 4 + k] === 0 && firstValidIdx >= 0) {
              mappedIndices[vi * 4 + k] = firstValidIdx;
            }
          }
        } else {
          mappedIndices[vi * 4] = rootIdx;
          cleanedWeights[vi * 4] = 1;
        }
      }
      if (activeBonesSet.size === 0) {
        for (const bn of sub.boneNamesUsed) {
          if (bn) activeBonesSet.add(bn.toLowerCase());
        }
      }

      geom.setAttribute('skinIndex', new THREE.Uint16BufferAttribute(mappedIndices, 4));
      geom.setAttribute('skinWeight', new THREE.Float32BufferAttribute(cleanedWeights, 4));
      geom.setIndex(new THREE.BufferAttribute(sub.indices, 1));

      const colors = new Float32Array(vertCount * 3);
      colors.fill(1);
      geom.setAttribute('color', new THREE.BufferAttribute(colors, 3));

      const tex = findMatchingTexture(sub.materialName, sub.name, sub.clothSlot);
      const dominantRgb = sampleTextureDominantRgb(tex);
      const mat = new THREE.MeshStandardMaterial({
        map: tex,
        color: tex ? 0xffffff : 0xcbd5e1,
        roughness: sub.clothSlot === 'body' || sub.clothSlot === 'face' ? 0.56 : 0.62,
        metalness: sub.clothSlot === 'accessories' ? 0.24 : 0.08,
        side: THREE.DoubleSide,
        vertexColors: false,
      });

      const skinnedMesh = new THREE.SkinnedMesh(geom, mat);
      skinnedMesh.name = sub.name;
      skinnedMesh.userData.submeshId = sub.id;
      skinnedMesh.castShadow = true;
      skinnedMesh.receiveShadow = true;
      skinnedMesh.bind(skeleton);
      group.add(skinnedMesh);

      loadedMdlMeshes.push({
        submeshId: sub.id,
        name: sub.name,
        materialName: sub.materialName,
        clothSlot: sub.clothSlot,
        triangleCount: sub.triangleCount,
        dominantRgb,
        boundBoneNames: Array.from(activeBonesSet),
        mesh: skinnedMesh,
        material: mat,
        originalColors: colors,
      });
    }
  }

  return {
    group,
    skeleton,
    boneMap,
    restLocalPos,
    parentMap,
    proportionRings,
    loadedMdlMeshes,
    dispose: () => {
      for (const ring of proportionRings) {
        ring.ring.geometry.dispose();
        (ring.ring.material as THREE.Material).dispose();
      }
      for (const item of loadedMdlMeshes) {
        item.mesh.geometry.dispose();
        item.material.dispose();
      }
    },
  };
}

const _tmpDeltaPos = new THREE.Vector3();
const _tmpDeltaEuler = new THREE.Euler();
const _tmpDeltaQuat = new THREE.Quaternion();
const _tmpInvQuat = new THREE.Quaternion();

function isSafeAppendageProxy(sourceBoneName: string, proxyName: string, parentBoneName?: string | null): boolean {
  if (!proxyName) return false;
  const sLow = sourceBoneName.toLowerCase();
  const p = proxyName.toLowerCase();
  if (p === sLow || (parentBoneName && p === parentBoneName.toLowerCase())) return false;

  if (
    p === 'n_root' ||
    p === 'n_hara' ||
    p === 'j_kosi' ||
    p === 'j_kubi' ||
    p === 'j_kao' ||
    p.startsWith('j_sebo_') ||
    p.startsWith('j_sako_') ||
    p.startsWith('j_ude_') ||
    p.startsWith('j_te_') ||
    p.startsWith('n_hkata_') ||
    p.startsWith('n_hhiji_') ||
    p.startsWith('n_hte_') ||
    p.startsWith('j_asi_') ||
    p.startsWith('n_hiza') ||
    p.startsWith('j_mune_') ||
    p.startsWith('j_siri_')
  ) {
    return false;
  }

  return (
    p.startsWith('j_ex_') ||
    p.startsWith('j_sippo') ||
    p.includes('wing') ||
    p.includes('halo') ||
    p.includes('skirt') ||
    p.includes('mimi')
  );
}

export function resolveConnectedBonesAndParts(
  rig: BuiltRigScene,
  rules: BoneInjectionRule[],
  selectedBoneName: string | null,
): ConnectedBoneResolution {
  if (!selectedBoneName) {
    return {
      boneName: null,
      childBones: [],
      syncedChildBones: [],
      connectedSubmeshIds: [],
    };
  }

  const ruleByLower = new Map<string, BoneInjectionRule>();
  for (const r of rules) {
    if (r.enabled) {
      ruleByLower.set(r.boneName.toLowerCase(), r);
    }
  }

  const childrenMap = new Map<string, string[]>();
  const canonicalNameByLower = new Map<string, string>();
  for (const [bName, pName] of rig.parentMap.entries()) {
    canonicalNameByLower.set(bName.toLowerCase(), bName);
    if (pName) {
      const pLow = pName.toLowerCase();
      let list = childrenMap.get(pLow);
      if (!list) {
        list = [];
        childrenMap.set(pLow, list);
      }
      list.push(bName);
    }
  }

  const selLow = selectedBoneName.toLowerCase();
  const rootCanonical = canonicalNameByLower.get(selLow) ?? selectedBoneName;
  const rootRule = ruleByLower.get(selLow);
  const rootAnyChannelSync = rootRule
    ? rootRule.propagateToChildren &&
      ((rootRule.syncMove ?? true) || (rootRule.syncRotate ?? true) || (rootRule.syncScale ?? true))
    : true;

  // BFS all structural descendant bones
  const allChildBones: string[] = [];
  const allSeen = new Set<string>([selLow]);
  const qAll: string[] = [selLow];
  while (qAll.length > 0) {
    const curLow = qAll.shift()!;
    const kids = childrenMap.get(curLow) ?? [];
    for (const kid of kids) {
      const kLow = kid.toLowerCase();
      if (!allSeen.has(kLow)) {
        allSeen.add(kLow);
        allChildBones.push(kid);
        qAll.push(kLow);
      }
    }
  }

  // Track strict ancestors so parent spine/pelvis proxies (e.g. j_sebo_c for j_mune_l) are never listed as child bones
  const ancestors = new Set<string>();
  let curAnc: string | null | undefined = rig.parentMap.get(rootCanonical);
  let guard = 0;
  while (curAnc && guard++ < 64) {
    const low = curAnc.toLowerCase();
    if (!ancestors.add(low)) break;
    curAnc = rig.parentMap.get(curAnc);
  }

  // BFS synced child/proxy chain
  const syncedChildBones: string[] = [];
  const syncedSeen = new Set<string>([selLow]);
  if (rootAnyChannelSync) {
    const qSync: string[] = [selLow];
    while (qSync.length > 0) {
      const curLow = qSync.shift()!;
      const curRule = ruleByLower.get(curLow);
      const curPropagates = curRule
        ? curRule.propagateToChildren &&
          ((curRule.syncMove ?? true) || (curRule.syncRotate ?? true) || (curRule.syncScale ?? true))
        : true;
      if (!curPropagates) continue;

      const kids = childrenMap.get(curLow) ?? [];
      for (const kid of kids) {
        const kLow = kid.toLowerCase();
        if (!syncedSeen.has(kLow)) {
          syncedSeen.add(kLow);
          syncedChildBones.push(kid);
          qSync.push(kLow);
        }
      }
    }

    if (rootRule) {
      for (const pName of rootRule.proxyNativeBones) {
        if (!isSafeAppendageProxy(rootRule.boneName, pName, rootRule.parentBoneName)) continue;
        const pLow = pName.toLowerCase();
        if (ancestors.has(pLow)) continue;
        if (!syncedSeen.has(pLow)) {
          const canon = canonicalNameByLower.get(pLow) ?? pName;
          syncedSeen.add(pLow);
          syncedChildBones.push(canon);
          if (!allSeen.has(pLow)) {
            allSeen.add(pLow);
            allChildBones.push(canon);
          }
        }
      }
    }
  }

  const connectedSubmeshIds: string[] = [];
  for (const item of rig.loadedMdlMeshes) {
    if (item.boundBoneNames.some((bn) => syncedSeen.has(bn.toLowerCase()))) {
      connectedSubmeshIds.push(item.submeshId);
    }
  }

  return {
    boneName: rootCanonical,
    childBones: allChildBones,
    syncedChildBones,
    connectedSubmeshIds,
  };
}

export function applyRigDeformations(
  rig: BuiltRigScene,
  rules: BoneInjectionRule[],
  bodyModId: BodyModProportionId,
  clothVisibility: ClothVisibility,
  hiddenSubmeshIds: Set<string>,
) {
  const tuning = BODY_MOD_TUNINGS[bodyModId];

  // Reset bones to bind local positions
  for (const [name, bone] of rig.boneMap.entries()) {
    const rest = rig.restLocalPos.get(name);
    if (rest) bone.position.copy(rest);
    bone.rotation.set(0, 0, 0);
    bone.quaternion.identity();
    bone.scale.set(1, 1, 1);
  }

  // Build parent -> child bone lookup (exact names)
  const childrenMap = new Map<string, string[]>();
  const boneByLower = new Map<string, THREE.Bone>();
  for (const [bName, bone] of rig.boneMap.entries()) {
    boneByLower.set(bName.toLowerCase(), bone);
    const pName = rig.parentMap.get(bName);
    if (pName) {
      const pLow = pName.toLowerCase();
      let list = childrenMap.get(pLow);
      if (!list) {
        list = [];
        childrenMap.set(pLow, list);
      }
      list.push(bName);
    }
  }

  const accumBone = (
    name: string,
    deltaX: number,
    deltaY: number,
    deltaZ: number,
    rotDegX: number,
    rotDegY: number,
    rotDegZ: number,
    scaleX: number,
    scaleY: number,
    scaleZ: number,
    weight = 1,
  ) => {
    const bone = boneByLower.get(name.toLowerCase());
    if (!bone) return;
    bone.position.x += deltaX * weight;
    bone.position.y += deltaY * weight;
    bone.position.z += deltaZ * weight;
    if (rotDegX !== 0 || rotDegY !== 0 || rotDegZ !== 0) {
      _tmpDeltaEuler.set(
        THREE.MathUtils.degToRad(rotDegX * weight),
        THREE.MathUtils.degToRad(rotDegY * weight),
        THREE.MathUtils.degToRad(rotDegZ * weight),
      );
      _tmpDeltaQuat.setFromEuler(_tmpDeltaEuler);
      bone.quaternion.multiply(_tmpDeltaQuat);
    }
    bone.scale.x *= 1 + (scaleX - 1) * weight;
    bone.scale.y *= 1 + (scaleY - 1) * weight;
    bone.scale.z *= 1 + (scaleZ - 1) * weight;
  };

  if (bodyModId !== 'native') {
    accumBone('j_mune_l', 0, 0, tuning.bustOffsetZ, 0, 0, 0, tuning.bustScale.x, tuning.bustScale.y, tuning.bustScale.z);
    accumBone('j_mune_r', 0, 0, tuning.bustOffsetZ, 0, 0, 0, tuning.bustScale.x, tuning.bustScale.y, tuning.bustScale.z);
    accumBone('j_siri_l', 0, 0, 0, 0, 0, 0, tuning.gluteScale.x, tuning.gluteScale.y, tuning.gluteScale.z);
    accumBone('j_siri_r', 0, 0, 0, 0, 0, 0, tuning.gluteScale.x, tuning.gluteScale.y, tuning.gluteScale.z);
    accumBone('iv_hara', 0, 0, 0, 0, 0, 0, tuning.waistScaleX, 1, 0.95 + (tuning.waistScaleX - 1) * 0.5);
    accumBone('iv_futo_l', 0, 0, 0, 0, 0, 0, tuning.thighScale, 1, tuning.thighScale);
    accumBone('iv_futo_r', 0, 0, 0, 0, 0, 0, tuning.thighScale, 1, tuning.thighScale);
  }

  for (const r of rules) {
    if (!r.enabled) continue;
    const syncChildren =
      r.propagateToChildren &&
      ((r.syncMove ?? true) || (r.syncRotate ?? true) || (r.syncScale ?? true));

    const dx = r.liveTranslation.x;
    const dy = r.liveTranslation.y;
    const dz = r.liveTranslation.z;
    const rx = r.liveRotationDeg.x;
    const ry = r.liveRotationDeg.y;
    const rz = r.liveRotationDeg.z;
    const sx = r.liveScale.x;
    const sy = r.liveScale.y;
    const sz = r.liveScale.z;

    accumBone(r.boneName, dx, dy, dz, rx, ry, rz, sx, sy, sz, 1);

    // Note: when syncChildren is ON, Three.js parentBone.add(kid) naturally propagates
    // 100% proportional translation, rotation, and scale across ALL child & descendant bones!
    // Only when syncChildren is OFF do we isolate direct children cleanly.
    const directKids = childrenMap.get(r.boneName.toLowerCase()) ?? [];
    if (!syncChildren) {
      const safeSx = Math.abs(sx) < 0.1 ? 0.1 : sx;
      const safeSy = Math.abs(sy) < 0.1 ? 0.1 : sy;
      const safeSz = Math.abs(sz) < 0.1 ? 0.1 : sz;
      _tmpDeltaEuler.set(
        THREE.MathUtils.degToRad(rx),
        THREE.MathUtils.degToRad(ry),
        THREE.MathUtils.degToRad(rz),
      );
      _tmpDeltaQuat.setFromEuler(_tmpDeltaEuler);
      _tmpInvQuat.copy(_tmpDeltaQuat).invert();
      _tmpDeltaPos.set(dx, dy, dz);

      for (const kidName of directKids) {
        const kidBone = boneByLower.get(kidName.toLowerCase());
        if (!kidBone) continue;
        kidBone.scale.x /= safeSx;
        kidBone.scale.y /= safeSy;
        kidBone.scale.z /= safeSz;
        kidBone.position.x /= safeSx;
        kidBone.position.y /= safeSy;
        kidBone.position.z /= safeSz;
        if (rx !== 0 || ry !== 0 || rz !== 0) {
          kidBone.position.applyQuaternion(_tmpInvQuat);
          kidBone.quaternion.premultiply(_tmpInvQuat);
        }
        kidBone.position.sub(_tmpDeltaPos);
      }
    }

    // Softly mirror onto genuine non-ancestor appendage proxy bones ONLY (never core structural bones)
    if (syncChildren && r.category === 'Appendages' && r.proxyNativeBones.length > 0) {
      const ruleAncestors = new Set<string>();
      let anc = rig.parentMap.get(r.boneName);
      let g = 0;
      while (anc && g++ < 64) {
        const low = anc.toLowerCase();
        if (!ruleAncestors.add(low)) break;
        anc = rig.parentMap.get(anc);
      }

      const pw = THREE.MathUtils.clamp(r.proxyWeight, 0.05, 1) * 0.45;
      for (const p of r.proxyNativeBones) {
        if (!isSafeAppendageProxy(r.boneName, p, r.parentBoneName)) continue;
        const lower = p.toLowerCase();
        if (ruleAncestors.has(lower)) continue;
        accumBone(p, dx, dy, dz, rx, ry, rz, sx, sy, sz, pw);
      }
    }
  }

  rig.group.updateMatrixWorld(true);

  for (const item of rig.loadedMdlMeshes) {
    const slotShown = clothVisibility[item.clothSlot] ?? true;
    item.mesh.visible = slotShown && !hiddenSubmeshIds.has(item.submeshId);
  }
}

export function updateRigWeightHeatmap(
  rig: BuiltRigScene,
  selectedBoneName: string | null,
  enabled: boolean,
  rules: BoneInjectionRule[],
) {
  const targetWeights = new Map<number, number>();
  if (enabled && selectedBoneName) {
    const bones = rig.skeleton.bones;
    for (let i = 0; i < bones.length; i++) {
      if (bones[i].name.toLowerCase() === selectedBoneName.toLowerCase()) {
        targetWeights.set(i, 1.0);
      }
    }
    const activeRule = rules.find((r) => r.boneName.toLowerCase() === selectedBoneName.toLowerCase());
    if (activeRule) {
      for (const pName of activeRule.proxyNativeBones) {
        if (!isSafeAppendageProxy(activeRule.boneName, pName, activeRule.parentBoneName)) continue;
        for (let i = 0; i < bones.length; i++) {
          if (bones[i].name.toLowerCase() === pName.toLowerCase() && !targetWeights.has(i)) {
            targetWeights.set(i, activeRule.proxyWeight);
          }
        }
      }
    }
  }

  for (const item of rig.loadedMdlMeshes) {
    item.material.vertexColors = enabled;
    item.material.needsUpdate = true;
    if (!enabled) continue;

    const geom = item.mesh.geometry;
    const colorAttr = geom.attributes.color as THREE.BufferAttribute;
    const idxAttr = geom.attributes.skinIndex as THREE.BufferAttribute;
    const wtAttr = geom.attributes.skinWeight as THREE.BufferAttribute;
    if (!colorAttr || !idxAttr || !wtAttr) continue;

    for (let v = 0; v < colorAttr.count; v++) {
      let w = 0;
      for (let k = 0; k < 4; k++) {
        const bIdx = idxAttr.array[v * 4 + k];
        const bWt = wtAttr.array[v * 4 + k];
        const mul = targetWeights.get(bIdx);
        if (mul !== undefined) w += bWt * mul;
      }
      const c = THREE.MathUtils.clamp(w, 0, 1);
      let r = 0.12;
      let g = 0.2;
      let b = 0.42;
      if (c >= 0.01) {
        if (c < 0.25) {
          const t = c / 0.25;
          r = 0.12;
          g = 0.2 + t * 0.6;
          b = 0.42 + t * 0.55;
        } else if (c < 0.5) {
          const t = (c - 0.25) / 0.25;
          r = 0.12 + t * 0.1;
          g = 0.8;
          b = 0.97 - t * 0.6;
        } else if (c < 0.75) {
          const t = (c - 0.5) / 0.25;
          r = 0.22 + t * 0.76;
          g = 0.8 + t * 0.05;
          b = 0.37 - t * 0.3;
        } else {
          const t = (c - 0.75) / 0.25;
          r = 0.98;
          g = 0.85 - t * 0.65;
          b = 0.07;
        }
      }
      colorAttr.setXYZ(v, r, g, b);
    }
    colorAttr.needsUpdate = true;
  }
}

// =========================================================================
// Binary FFXIV .mdl Parser (supports Endwalker 0x01000104 & Dawntrail 0x01000105)
// =========================================================================

function float16ToFloat32(h: number): number {
  const s = (h & 0x8000) >> 15;
  const e = (h & 0x7c00) >> 10;
  const f = h & 0x03ff;
  if (e === 0) return (s ? -1 : 1) * Math.pow(2, -14) * (f / 1024);
  if (e === 31) return f ? NaN : (s ? -1 : 1) * Infinity;
  return (s ? -1 : 1) * Math.pow(2, e - 15) * (1 + f / 1024);
}

function readCString(bytes: Uint8Array, offset: number): string {
  if (offset < 0 || offset >= bytes.length) return '';
  let end = offset;
  while (end < bytes.length && bytes[end] !== 0) end++;
  return new TextDecoder('utf-8').decode(bytes.subarray(offset, end));
}

function inferClothSlot(fileName: string, materialName: string): ClothSlotKey {
  const matLow = materialName.toLowerCase();
  const fLow = fileName.toLowerCase();
  const s = `${fLow} ${matLow}`;

  // Face / Hair take priority
  if (matLow.includes('_fac') || (fLow.includes('_fac') && !matLow.includes('body'))) return 'face';
  if (matLow.includes('_hir') || matLow.includes('hair') || (fLow.includes('_hir') && !matLow.includes('body'))) return 'hair';

  // Strict Body Anatomy vs Clothes separation (even when embedded inside _top.mdl or body mod archives)
  const matHasSkinHint =
    matLow.includes('b0001') ||
    matLow.includes('bibo') ||
    matLow.includes('gen3') ||
    matLow.includes('tbse') ||
    matLow.includes('yas') ||
    matLow.includes('_skin') ||
    matLow.includes('skin_') ||
    matLow.includes('skin.mtrl') ||
    matLow.includes('/body/') ||
    matLow.includes('_body_');

  const matHasGarmentHint =
    matLow.includes('bodysuit') ||
    matLow.includes('dress') ||
    matLow.includes('cloth') ||
    matLow.includes('robe') ||
    matLow.includes('_top') ||
    matLow.includes('_glv') ||
    matLow.includes('_dwn') ||
    matLow.includes('_sho') ||
    matLow.includes('_met') ||
    /_e\d{4}/.test(matLow);

  if (matHasSkinHint && !matHasGarmentHint) {
    return 'body';
  }

  if (matLow.includes('bodysuit') || matLow.includes('_top') || (fLow.includes('_top') && !matLow.includes('b0001'))) {
    return 'top';
  }
  if (s.includes('_glv')) return 'gloves';
  if (s.includes('_dwn')) return 'bottoms';
  if (s.includes('_sho')) return 'shoes';
  if (s.includes('_met')) return 'head';
  if (
    s.includes('_etc') ||
    s.includes('_ear') ||
    s.includes('_nek') ||
    s.includes('_wrs') ||
    s.includes('_rir') ||
    s.includes('_ril') ||
    s.includes('wing') ||
    s.includes('halo') ||
    s.includes('mantle') ||
    s.includes('tail') ||
    s.includes('sippo')
  ) {
    return 'accessories';
  }
  if (s.includes('b0001') || s.includes('bibo') || s.includes('gen3') || s.includes('tbse') || s.includes('yas') || s.includes('skin')) {
    return 'body';
  }
  return /[_/]e\d{4}/.test(s) ? 'top' : 'body';
}

function shortMaterialTag(materialName: string): string {
  return materialName
    .replace(/^.*\//, '')
    .replace(/^mt_c\d{4}[a-z]?\d{4}_?/i, '')
    .replace(/^mt_/i, '')
    .replace(/\.mtrl$/i, '')
    .trim();
}

function inferPartAnatomyTag(sub: ParsedMdlSubmesh): string {
  const vc = Math.floor(sub.positions.length / 3);
  if (vc === 0) return 'Part';

  let minY = Infinity;
  let maxY = -Infinity;
  let minX = Infinity;
  let maxX = -Infinity;
  let sumY = 0;
  for (let i = 0; i < vc; i++) {
    const px = sub.positions[i * 3];
    const py = sub.positions[i * 3 + 1];
    if (py < minY) minY = py;
    if (py > maxY) maxY = py;
    if (px < minX) minX = px;
    if (px > maxX) maxX = px;
    sumY += py;
  }
  const cy = sumY / vc;
  const spanX = maxX - minX;
  const height = maxY - minY;
  const bonesLower = sub.boneNamesUsed.map((b) => b.toLowerCase());
  const hasArmBone = bonesLower.some((b) => b.includes('ude') || b.includes('_te_'));
  const hasChestBone = bonesLower.some((b) => b.includes('sebo') || b.includes('mune'));
  const hasHipBone = bonesLower.some((b) => b.includes('kosi') || b.includes('siri') || b.includes('asi'));
  const hasNeckBone = bonesLower.some((b) => b.includes('kubi') || b.includes('kao'));
  const matLow = sub.materialName.toLowerCase();

  if (sub.clothSlot === 'body') {
    if (hasArmBone && !hasChestBone && !hasHipBone) return 'Body · Arms & Hands';
    if (maxY < 0.28) return 'Body · Feet';
    if (maxY < 1.0 && (hasHipBone || bonesLower.some((b) => b.includes('asi')))) return 'Body · Pelvis & Legs';
    return 'Body · Chest & Torso';
  }
  if (sub.clothSlot === 'face') return matLow.includes('iri') || matLow.includes('eye') ? 'Eyes & Lashes' : 'Face';
  if (sub.clothSlot === 'hair') return 'Hair';
  if (sub.clothSlot === 'head') return 'Headgear';

  if (sub.clothSlot === 'top') {
    if (matLow.includes('bodysuit')) return 'Bodysuit Layer';
    if ((hasArmBone && !hasChestBone && spanX > 0.25) || (sub.triangleCount < 700 && cy > 1.0 && spanX > 0.38)) {
      return 'Sleeves & Cuffs';
    }
    if ((hasNeckBone || cy > 1.29) && height < 0.24 && sub.triangleCount < 650) {
      return 'Collar & Mantle';
    }
    if (minY < 0.72 && maxY > 1.12) return 'Dress / Full Gown';
    if (maxY < 1.08 && hasHipBone) return 'Lower Skirt / Coat Tail';
    if (cy > 1.15 && sub.triangleCount >= 400) return 'Bodice & Chest';
    return height < 0.26 ? 'Brooch & Front Trim' : 'Upper Garment';
  }
  if (sub.clothSlot === 'gloves') {
    return height > 0.22 ? 'Armlets & Sleeves' : 'Gloves & Cuffs';
  }
  if (sub.clothSlot === 'bottoms') {
    if (height < 0.22 && minY > 0.78) return 'Waistband & Belt';
    return spanX > 0.34 ? 'Skirt / Robe Lower' : 'Trousers / Shorts';
  }
  if (sub.clothSlot === 'shoes') return maxY > 0.42 ? 'Tall Boots' : 'Boots & Greaves';
  return 'Accessories & Appendages';
}

function splitSingleSubmeshByIslands(sub: ParsedMdlSubmesh): ParsedMdlSubmesh[] {
  if (sub.triangleCount < 16 || sub.triangleCount > 28000) return [sub];
  if (sub.clothSlot !== 'top' && sub.clothSlot !== 'bottoms' && sub.clothSlot !== 'gloves' && sub.clothSlot !== 'accessories') {
    return [sub];
  }

  const vc = Math.floor(sub.positions.length / 3);
  if (vc < 12) return [sub];

  const parent = new Int32Array(vc);
  for (let i = 0; i < vc; i++) parent[i] = i;

  const find = (x: number): number => {
    while (parent[x] !== x) {
      parent[x] = parent[parent[x]];
      x = parent[x];
    }
    return x;
  };
  const unite = (a: number, b: number) => {
    const ra = find(a);
    const rb = find(b);
    if (ra !== rb) parent[rb] = ra;
  };

  // Weld duplicate split-normal / UV seam vertices by quantized 3D position
  const firstByCoord = new Map<string, number>();
  for (let v = 0; v < vc; v++) {
    const qx = Math.round(sub.positions[v * 3] * 400);
    const qy = Math.round(sub.positions[v * 3 + 1] * 400);
    const qz = Math.round(sub.positions[v * 3 + 2] * 400);
    const key = `${qx},${qy},${qz}`;
    const existing = firstByCoord.get(key);
    if (existing !== undefined) {
      unite(existing, v);
    } else {
      firstByCoord.set(key, v);
    }
  }

  for (let i = 0; i + 2 < sub.indices.length; i += 3) {
    const a = sub.indices[i];
    const b = sub.indices[i + 1];
    const c = sub.indices[i + 2];
    if (a < vc && b < vc && c < vc) {
      unite(a, b);
      unite(a, c);
    }
  }

  const triListsByRoot = new Map<number, number[]>();
  for (let i = 0; i + 2 < sub.indices.length; i += 3) {
    const a = sub.indices[i];
    if (a >= vc) continue;
    const root = find(a);
    let list = triListsByRoot.get(root);
    if (!list) {
      list = [];
      triListsByRoot.set(root, list);
    }
    list.push(i);
  }

  if (triListsByRoot.size <= 1) return [sub];

  const minMajorTris = Math.max(8, Math.floor(sub.triangleCount * 0.03));
  const sortedComps = Array.from(triListsByRoot.values()).sort((a, b) => b.length - a.length);
  const kept: number[][] = [];
  for (const comp of sortedComps) {
    if (kept.length < 6 && comp.length >= minMajorTris) {
      kept.push(comp);
    } else if (kept.length > 0) {
      kept[0].push(...comp);
    } else {
      kept.push(comp);
    }
  }

  if (kept.length <= 1) return [sub];

  return kept.map((triStarts, partIdx) => {
    const oldToNew = new Map<number, number>();
    const usedOld: number[] = [];
    const newIndices = new Uint16Array(triStarts.length * 3);

    for (let t = 0; t < triStarts.length; t++) {
      const src = triStarts[t];
      for (let k = 0; k < 3; k++) {
        const oldV = sub.indices[src + k];
        let newV = oldToNew.get(oldV);
        if (newV === undefined) {
          newV = usedOld.length;
          oldToNew.set(oldV, newV);
          usedOld.push(oldV);
        }
        newIndices[t * 3 + k] = newV;
      }
    }

    const nvc = usedOld.length;
    const positions = new Float32Array(nvc * 3);
    const normals = new Float32Array(nvc * 3);
    const uvs = new Float32Array(nvc * 2);
    const skinIndices = new Uint16Array(nvc * 4);
    const skinWeights = new Float32Array(nvc * 4);

    for (let nv = 0; nv < nvc; nv++) {
      const ov = usedOld[nv];
      positions[nv * 3] = sub.positions[ov * 3];
      positions[nv * 3 + 1] = sub.positions[ov * 3 + 1];
      positions[nv * 3 + 2] = sub.positions[ov * 3 + 2];
      normals[nv * 3] = sub.normals[ov * 3];
      normals[nv * 3 + 1] = sub.normals[ov * 3 + 1];
      normals[nv * 3 + 2] = sub.normals[ov * 3 + 2];
      uvs[nv * 2] = sub.uvs[ov * 2];
      uvs[nv * 2 + 1] = sub.uvs[ov * 2 + 1];
      for (let k = 0; k < 4; k++) {
        skinIndices[nv * 4 + k] = sub.skinIndices[ov * 4 + k];
        skinWeights[nv * 4 + k] = sub.skinWeights[ov * 4 + k];
      }
    }

    return {
      ...sub,
      id: `${sub.id}#p${partIdx + 1}`,
      name: `${sub.name} Part ${partIdx + 1}`,
      positions,
      normals,
      uvs,
      skinIndices,
      skinWeights,
      indices: newIndices,
      triangleCount: triStarts.length,
    };
  });
}

function differentiateMdlSubmeshes(rawSubs: ParsedMdlSubmesh[], splitIslands: boolean): ParsedMdlSubmesh[] {
  const expanded = splitIslands ? rawSubs.flatMap(splitSingleSubmeshByIslands) : [...rawSubs];
  const baseNames = expanded.map((sub) => inferPartAnatomyTag(sub));
  const countsByName = new Map<string, number>();
  for (const n of baseNames) countsByName.set(n, (countsByName.get(n) ?? 0) + 1);

  const seenByName = new Map<string, number>();
  return expanded.map((sub, idx) => {
    const tag = baseNames[idx];
    const total = countsByName.get(tag) ?? 1;
    const matShort = shortMaterialTag(sub.materialName);
    if (total > 1) {
      const ord = (seenByName.get(tag) ?? 0) + 1;
      seenByName.set(tag, ord);
      return {
        ...sub,
        name: matShort ? `${tag} (${matShort} #${ord})` : `${tag} #${ord}`,
      };
    }
    return {
      ...sub,
      name: matShort ? `${tag} · ${matShort}` : tag,
    };
  });
}

export function parseFfxivMdlFile(
  buffer: ArrayBuffer,
  fileName: string,
  options?: {splitIslands?: boolean},
): ParsedFfxivMdl {
  const dv = new DataView(buffer);
  const bytes = new Uint8Array(buffer);
  let pos = 0;

  const u8 = () => dv.getUint8(pos++);
  const u16 = () => {
    const v = dv.getUint16(pos, true);
    pos += 2;
    return v;
  };
  const u32 = () => {
    const v = dv.getUint32(pos, true);
    pos += 4;
    return v;
  };
  const f32 = () => {
    const v = dv.getFloat32(pos, true);
    pos += 4;
    return v;
  };

  // ModelFileHeader (68 bytes)
  const _version = u32();
  const _stackSize = u32();
  const _runtimeSize = u32();
  const vertexDeclarationCount = u16();
  const _fileMatCount = u16();
  const vertexOffset = [u32(), u32(), u32()];
  const indexOffset = [u32(), u32(), u32()];
  const _vertexBufferSize = [u32(), u32(), u32()];
  const _indexBufferSize = [u32(), u32(), u32()];
  const _hdrLodCount = u8();
  const _enableIdxStream = u8();
  const _enableEdge = u8();
  pos += 1; // Padding
  void _version;
  void _stackSize;
  void _runtimeSize;
  void _fileMatCount;
  void _vertexBufferSize;
  void _indexBufferSize;
  void _hdrLodCount;
  void _enableIdxStream;
  void _enableEdge;

  // VertexDeclarations (each 136 bytes = 17 * 8-byte VertexElement)
  interface VtxElem {
    stream: number;
    offset: number;
    type: number;
    usage: number;
    usageIndex: number;
  }
  const vertexDecls: VtxElem[][] = [];
  for (let d = 0; d < vertexDeclarationCount; d++) {
    const elems: VtxElem[] = [];
    for (let e = 0; e < 17; e++) {
      const stream = u8();
      const offset = u8();
      const type = u8();
      const usage = u8();
      const usageIndex = u8();
      pos += 3; // Padding[3]
      if (stream !== 255) {
        elems.push({stream, offset, type, usage, usageIndex});
      }
    }
    vertexDecls.push(elems);
  }

  // String Table
  const _stringCount = u16();
  pos += 2; // Padding
  const stringSize = u32();
  const stringsBuf = bytes.subarray(pos, pos + stringSize);
  pos += stringSize;
  void _stringCount;

  // ModelHeader (64 bytes)
  const radius = f32();
  const meshCount = u16();
  const attributeCount = u16();
  const submeshCount = u16();
  const materialCount = u16();
  const boneCount = u16();
  const boneTableCount = u16();
  const shapeCount = u16();
  const shapeMeshCount = u16();
  const shapeValueCount = u16();
  const lodCount = u8();
  const _flags1 = u8();
  const elementIdCount = u16();
  const terrainShadowMeshCount = u8();
  const flags2 = u8();
  pos += 4 + 4 + 2; // ModelClipOutDistance + ShadowClipOutDistance + Unknown4
  const terrainShadowSubmeshCount = u16();
  pos += 1 + 1 + 1 + 1 + 2 + 2 + 2 + 6; // Unknown5..9 + 6-byte padding (56 bytes total)
  void _flags1;

  // ElementIds (32 bytes each)
  pos += elementIdCount * 32;

  // Lods (60 bytes each)
  const lods: {meshIndex: number; meshCount: number}[] = [];
  for (let l = 0; l < 3; l++) {
    const mIndex = u16();
    const mCount = u16();
    pos += 56;
    lods.push({meshIndex: mIndex, meshCount: mCount});
  }

  // ExtraLods (only if Flags2 & 0x10 ExtraLodEnabled)
  if ((flags2 & 0x10) !== 0) {
    pos += 3 * 40;
  }

  // Meshes (36 bytes each)
  interface RawMesh {
    vertexCount: number;
    indexCount: number;
    materialIndex: number;
    subMeshIndex: number;
    subMeshCount: number;
    boneTableIndex: number;
    startIndex: number;
    vertexBufferOffset: number[];
    vertexBufferStride: number[];
    vertexStreamCount: number;
  }
  const meshes: RawMesh[] = [];
  for (let m = 0; m < meshCount; m++) {
    const vertexCount = u16();
    pos += 2;
    const indexCount = u32();
    const materialIndex = u16();
    const subMeshIndex = u16();
    const subMeshCount = u16();
    const boneTableIndex = u16();
    const startIndex = u32();
    const vbo = [u32(), u32(), u32()];
    const stride = [u8(), u8(), u8()];
    const streamCount = u8();
    meshes.push({
      vertexCount,
      indexCount,
      materialIndex,
      subMeshIndex,
      subMeshCount,
      boneTableIndex,
      startIndex,
      vertexBufferOffset: vbo,
      vertexBufferStride: stride,
      vertexStreamCount: streamCount,
    });
  }

  // AttributeNameOffsets (4 * attributeCount)
  pos += attributeCount * 4;
  // TerrainShadowMeshes (20 bytes) + Submeshes (16 bytes) + TerrainShadowSubmeshes (8 bytes)
  pos += terrainShadowMeshCount * 20;
  pos += submeshCount * 16;
  pos += terrainShadowSubmeshCount * 8;
  const materialOffsets: number[] = [];
  for (let i = 0; i < materialCount; i++) materialOffsets.push(u32());
  const materialNames = materialOffsets.map((off) => readCString(stringsBuf, off));

  const boneOffsets: number[] = [];
  for (let i = 0; i < boneCount; i++) boneOffsets.push(u32());
  const boneNames = boneOffsets.map((off) => readCString(stringsBuf, off));

  // BoneTables (132 bytes each: 64*u16 + u8 BoneCount + 3*u8 pad)
  const boneTables: number[][] = [];
  for (let bt = 0; bt < boneTableCount; bt++) {
    if (pos + 132 > bytes.length) break;
    const table: number[] = [];
    for (let k = 0; k < 64; k++) table.push(u16());
    const count = u8();
    pos += 3;
    boneTables.push(table.slice(0, Math.min(64, count)));
  }

  void shapeCount;
  void shapeMeshCount;
  void shapeValueCount;
  void lodCount;

  // Parse High LOD (lod 0) meshes
  const lod0 = lods[0] ?? {meshIndex: 0, meshCount: meshes.length};
  const vtxBase = vertexOffset[0];
  const idxBase = indexOffset[0];
  const submeshes: ParsedMdlSubmesh[] = [];

  const minBound = new THREE.Vector3(Infinity, Infinity, Infinity);
  const maxBound = new THREE.Vector3(-Infinity, -Infinity, -Infinity);

  const readElement = (byteOff: number, type: number): [number, number, number, number] => {
    if (byteOff < 0 || byteOff + 4 > bytes.length) return [0, 0, 0, 0];
    switch (type) {
      case 2: // Single3
        return [
          dv.getFloat32(byteOff, true),
          dv.getFloat32(byteOff + 4, true),
          dv.getFloat32(byteOff + 8, true),
          1,
        ];
      case 3: // Single4
        return [
          dv.getFloat32(byteOff, true),
          dv.getFloat32(byteOff + 4, true),
          dv.getFloat32(byteOff + 8, true),
          dv.getFloat32(byteOff + 12, true),
        ];
      case 5: // UInt (4 bytes, e.g. BlendIndices)
        return [bytes[byteOff], bytes[byteOff + 1], bytes[byteOff + 2], bytes[byteOff + 3]];
      case 8: // ByteFloat4 (normalized u8 / 255)
        return [
          bytes[byteOff] / 255,
          bytes[byteOff + 1] / 255,
          bytes[byteOff + 2] / 255,
          bytes[byteOff + 3] / 255,
        ];
      case 13: // Half2
        return [
          float16ToFloat32(dv.getUint16(byteOff, true)),
          float16ToFloat32(dv.getUint16(byteOff + 2, true)),
          0,
          0,
        ];
      case 14: // Half4
        return [
          float16ToFloat32(dv.getUint16(byteOff, true)),
          float16ToFloat32(dv.getUint16(byteOff + 2, true)),
          float16ToFloat32(dv.getUint16(byteOff + 4, true)),
          float16ToFloat32(dv.getUint16(byteOff + 6, true)),
        ];
      default:
        return [0, 0, 0, 0];
    }
  };

  for (let mOff = 0; mOff < lod0.meshCount; mOff++) {
    const meshIndex = lod0.meshIndex + mOff;
    const raw = meshes[meshIndex];
    if (!raw || raw.vertexCount === 0 || raw.indexCount === 0) continue;

    const decl = vertexDecls[meshIndex] ?? [];
    const positions = new Float32Array(raw.vertexCount * 3);
    const normals = new Float32Array(raw.vertexCount * 3);
    const uvs = new Float32Array(raw.vertexCount * 2);
    const skinIndices = new Uint16Array(raw.vertexCount * 4);
    const skinWeights = new Float32Array(raw.vertexCount * 4);

    for (let v = 0; v < raw.vertexCount; v++) {
      let px = 0, py = 0, pz = 0;
      let nx = 0, ny = 1, nz = 0;
      let u = 0, tv = 0;
      let bi0 = 0, bi1 = 0, bi2 = 0, bi3 = 0;
      let bw0 = 1, bw1 = 0, bw2 = 0, bw3 = 0;

      for (const el of decl) {
        const stream = el.stream;
        const stride = raw.vertexBufferStride[stream] ?? 0;
        const base = vtxBase + (raw.vertexBufferOffset[stream] ?? 0) + v * stride + el.offset;
        const val = readElement(base, el.type);

        if (el.usage === 0) {
          px = val[0];
          py = val[1];
          pz = val[2];
        } else if (el.usage === 1) {
          const sum = val[0] + val[1] + val[2] + val[3];
          if (sum > 0.0001) {
            bw0 = val[0] / sum;
            bw1 = val[1] / sum;
            bw2 = val[2] / sum;
            bw3 = val[3] / sum;
          }
        } else if (el.usage === 2) {
          bi0 = Math.round(val[0]);
          bi1 = Math.round(val[1]);
          bi2 = Math.round(val[2]);
          bi3 = Math.round(val[3]);
        } else if (el.usage === 3) {
          const len = Math.hypot(val[0], val[1], val[2]) || 1;
          nx = val[0] / len;
          ny = val[1] / len;
          nz = val[2] / len;
        } else if (el.usage === 4 && el.usageIndex === 0) {
          u = val[0];
          tv = 1 - val[1]; // Three.js flipY image convention
        }
      }

      positions[v * 3] = px;
      positions[v * 3 + 1] = py;
      positions[v * 3 + 2] = pz;
      normals[v * 3] = nx;
      normals[v * 3 + 1] = ny;
      normals[v * 3 + 2] = nz;
      uvs[v * 2] = u;
      uvs[v * 2 + 1] = tv;
      skinIndices[v * 4] = bi0;
      skinIndices[v * 4 + 1] = bi1;
      skinIndices[v * 4 + 2] = bi2;
      skinIndices[v * 4 + 3] = bi3;
      skinWeights[v * 4] = bw0;
      skinWeights[v * 4 + 1] = bw1;
      skinWeights[v * 4 + 2] = bw2;
      skinWeights[v * 4 + 3] = bw3;

      minBound.x = Math.min(minBound.x, px);
      minBound.y = Math.min(minBound.y, py);
      minBound.z = Math.min(minBound.z, pz);
      maxBound.x = Math.max(maxBound.x, px);
      maxBound.y = Math.max(maxBound.y, py);
      maxBound.z = Math.max(maxBound.z, pz);
    }

    const indices = new Uint16Array(raw.indexCount);
    const idxStartByte = idxBase + raw.startIndex * 2;
    for (let i = 0; i < raw.indexCount; i++) {
      const b = idxStartByte + i * 2;
      indices[i] = b + 2 <= bytes.length ? dv.getUint16(b, true) : 0;
    }

    const matName = materialNames[raw.materialIndex] ?? `material_${raw.materialIndex}`;
    const bTable = boneTables[raw.boneTableIndex] ?? [];
    const boneNamesUsed = bTable.map((globalIdx) => boneNames[globalIdx] ?? 'n_root');

    submeshes.push({
      id: `${fileName}::${meshIndex}`,
      meshIndex,
      name: `${fileName.replace(/\.mdl$/i, '')} [Mesh ${meshIndex}]`,
      materialName: matName,
      clothSlot: inferClothSlot(fileName, matName),
      positions,
      normals,
      uvs,
      skinIndices,
      skinWeights,
      indices,
      boneNamesUsed,
      triangleCount: Math.floor(raw.indexCount / 3),
    });
  }

  const splitIslands = options?.splitIslands ?? true;
  const finalizedSubmeshes = splitIslands
    ? differentiateMdlSubmeshes(submeshes, true)
    : submeshes;

  const boundsCenter = Number.isFinite(minBound.x)
    ? minBound.clone().add(maxBound).multiplyScalar(0.5)
    : new THREE.Vector3(0, 0.9, 0);
  const boundsRadius = Number.isFinite(minBound.x)
    ? Math.max(0.45, maxBound.clone().sub(minBound).length() * 0.5)
    : Math.max(0.45, radius || 1.0);

  return {
    fileName,
    radius,
    boundsCenter,
    boundsRadius,
    boneNames,
    materialNames,
    submeshes: finalizedSubmeshes,
  };
}
