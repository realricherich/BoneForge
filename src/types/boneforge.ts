export type BoneCategory =
  | 'Chest'
  | 'Pelvis & Glutes'
  | 'Torso'
  | 'Limbs'
  | 'Head & Face'
  | 'Appendages'
  | 'Custom';

export interface Vec3 {
  x: number;
  y: number;
  z: number;
}

export interface BoneInjectionRule {
  id: string;
  boneName: string;
  sourceMod: string;
  category: BoneCategory;
  parentBoneName: string;
  fallbackParents: string[];
  partialSkeletonIndex: number;
  referenceTranslation: Vec3;
  referenceRotationDeg: Vec3;
  referenceScale: Vec3;
  liveTranslation: Vec3;
  liveRotationDeg: Vec3;
  liveScale: Vec3;
  propagateToChildren: boolean;
  syncMove?: boolean;
  syncRotate?: boolean;
  syncScale?: boolean;
  syncWithCustomizePlus: boolean;
  proxyNativeBones: string[];
  proxyWeight: number;
  enabled: boolean;
}

export interface NativeBoneNode {
  index: number;
  name: string;
  parentName: string | null;
  partialSlot: number;
  category: BoneCategory;
  /** Normalized 2D coordinates on the interactive rig viewport [0..400, 0..560] */
  x: number;
  y: number;
  localTranslation: Vec3;
}

export type ExpansionId = 'ALL' | 'ARR' | 'HW' | 'SB' | 'SHB' | 'EW' | 'DT';

export type ActorCategoryKind = 'Boss' | 'Demi-Human' | 'Normal NPC';

export interface BossNpcModel {
  id: string;
  name: string;
  subtitle: string;
  modelCode: string;
  modelId: number;
  partialSkeletons: number;
  expansion?: Exclude<ExpansionId, 'ALL'>;
  actorCategory?: ActorCategoryKind;
  description: string;
  nativeBones: NativeBoneNode[];
  recommendedRules: Omit<BoneInjectionRule, 'id'>[];
}

export interface BodyModPack {
  id: string;
  name: string;
  shortName: string;
  version: string;
  authorNote: string;
  description: string;
  bones: Omit<BoneInjectionRule, 'id'>[];
}

export interface HumanBaseTarget {
  code: string;
  label: string;
  race: string;
  gender: 'Female' | 'Male';
}

export interface DemihumanEntry {
  id: string;
  name: string;
  category: 'Story / Unique Demi-Human' | 'Allied Society / Tribe';
  assetCode: string;
  modelCharaId: number;
  defaultHumanBase: string;
  expansion?: Exclude<ExpansionId, 'ALL'>;
  skeletonPath: string;
  notes: string;
  nativeBones: NativeBoneNode[];
  humanConversionRules: Omit<BoneInjectionRule, 'id'>[];
}

export interface NormalNpcPreset {
  id: string;
  name: string;
  title: string;
  modelCode: string;
  modelCharaId: number;
  defaultHumanBase: string;
  expansion: Exclude<ExpansionId, 'ALL'>;
  notes: string;
}

export interface PluginSourceFile {
  path: string;
  name: string;
  language: 'csharp' | 'json' | 'xml' | 'markdown' | 'sln';
  description: string;
  content: string;
}

export type BodyModProportionId = 'native' | 'bibo_plus' | 'yas_skeleton' | 'ivcs2' | 'tbse' | 'gen3';

export interface ClothVisibility {
  body: boolean;
  face: boolean;
  hair: boolean;
  head: boolean;
  top: boolean;
  gloves: boolean;
  bottoms: boolean;
  shoes: boolean;
  accessories: boolean;
}

export interface ImportedSkinTexture {
  name: string;
  bytes: Uint8Array;
}

export interface ImportedMdlAsset {
  fileName: string;
  gamePath?: string;
  bytes: Uint8Array;
}

export interface ImportedMtrlAsset {
  fileName: string;
  gamePath?: string;
  bytes: Uint8Array;
  texPaths: string[];
}

export interface ImportedModBundle {
  mdls: ImportedMdlAsset[];
  textures: ImportedSkinTexture[];
  mtrls: ImportedMtrlAsset[];
}

export interface ActiveBodyModStatus {
  actorId: string;
  subjectName: string;
  bodyModName: string;
  presetId: BodyModProportionId;
  isDemiHuman: boolean;
  humanBaseCode: string;
  collectionName: string;
  penumbraRecognizedAsHuman: boolean;
  glamourerHumanActive: boolean;
  importedBoneCount: number;
  overwroteSkinAndSections?: boolean;
  importedAssetCount?: number;
}

export interface GlamourerNpcProfile {
  id: string;
  profileName: string;
  actorNamePattern: string;
  modelId: number;
  designData: string;
  autoApply: boolean;
  applyEquipment: boolean;
  applyCustomization: boolean;
  preserveBonesAndAnimations: boolean;
  cutsceneSafeMode: boolean;
  forceHumanModelIdForDemiHuman: boolean;
  updatedAt: string;
}

