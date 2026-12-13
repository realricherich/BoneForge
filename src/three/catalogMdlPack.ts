import * as THREE from 'three';
import type {BodyModProportionId, BossNpcModel, GlamourerNpcProfile} from '../types/boneforge';
import {
  type ClothSlotKey,
  type ParsedFfxivMdl,
  type ParsedMdlSubmesh,
  parseFfxivMdlFile,
} from './mdlLoader';
import {makeRgbaDataTexture} from './texDecoder';

export interface CatalogMdlPack {
  mdls: ParsedFfxivMdl[];
  textures: Map<string, THREE.Texture>;
}

export interface GlamourerEquippedSlotOverride {
  itemId: number;
  stainId: number;
  apply: boolean;
  tintRgb?: [number, number, number];
}

export interface GlamourerPreviewOverrides {
  profileId: string;
  profileName: string;
  applyEquipment: boolean;
  applyCustomization: boolean;
  raceHumanBase?: string;
  skinColorRgb?: [number, number, number];
  hairColorRgb?: [number, number, number];
  equippedSlots: Partial<Record<'head' | 'top' | 'gloves' | 'bottoms' | 'shoes', GlamourerEquippedSlotOverride>>;
  mods: string[];
  signature: string;
}

export interface BuildCatalogPackOptions {
  forceSmallclothes?: boolean;
  glamourerOverrides?: GlamourerPreviewOverrides | null;
}

interface CharacterPalette {
  skin: [number, number, number];
  hair: [number, number, number];
  headgear: [number, number, number];
  top: [number, number, number];
  topAccent: [number, number, number];
  gloves: [number, number, number];
  bottoms: [number, number, number];
  shoes: [number, number, number];
  accessories: [number, number, number];
  hasWings?: boolean;
  hasHalo?: boolean;
  hasMantle?: boolean;
  hasSkirt?: boolean;
  hasTail?: boolean;
  hasEarWings?: boolean;
  hasLongEars?: boolean;
  hasCrown?: boolean;
  robeLength?: 'short' | 'mid' | 'gown';
  chestProfile?: 'feminine' | 'petite' | 'masculine';
}

const CHARACTER_PALETTES: Record<string, CharacterPalette> = {
  titania: {
    skin: [242, 224, 218],
    hair: [236, 178, 214],
    headgear: [228, 198, 128],
    top: [148, 102, 212],
    topAccent: [236, 198, 126],
    gloves: [232, 216, 244],
    bottoms: [198, 146, 238],
    shoes: [212, 184, 124],
    accessories: [130, 226, 245],
    hasWings: true,
    hasSkirt: true,
    hasCrown: true,
    robeLength: 'mid',
    chestProfile: 'feminine',
  },
  hydaelyn: {
    skin: [246, 244, 250],
    hair: [228, 240, 255],
    headgear: [175, 226, 255],
    top: [232, 242, 255],
    topAccent: [110, 192, 255],
    gloves: [214, 232, 252],
    bottoms: [224, 236, 252],
    shoes: [188, 216, 244],
    accessories: [118, 212, 255],
    hasHalo: true,
    hasMantle: true,
    hasSkirt: true,
    hasCrown: true,
    robeLength: 'gown',
    chestProfile: 'feminine',
  },
  venat: {
    skin: [242, 220, 206],
    hair: [238, 240, 246],
    headgear: [214, 198, 152],
    top: [234, 236, 242],
    topAccent: [194, 172, 118],
    gloves: [222, 224, 232],
    bottoms: [226, 228, 236],
    shoes: [172, 152, 122],
    accessories: [204, 214, 228],
    hasMantle: true,
    hasSkirt: true,
    robeLength: 'gown',
    chestProfile: 'feminine',
  },
  emet_selch: {
    skin: [232, 212, 202],
    hair: [116, 108, 112],
    headgear: [196, 156, 78],
    top: [34, 34, 42],
    topAccent: [176, 46, 58],
    gloves: [28, 28, 34],
    bottoms: [42, 40, 48],
    shoes: [24, 24, 30],
    accessories: [132, 32, 46],
    hasMantle: true,
    robeLength: 'gown',
    chestProfile: 'masculine',
  },
  athena: {
    skin: [242, 234, 240],
    hair: [228, 218, 244],
    headgear: [220, 192, 126],
    top: [62, 54, 92],
    topAccent: [216, 188, 118],
    gloves: [88, 76, 124],
    bottoms: [74, 62, 108],
    shoes: [52, 46, 74],
    accessories: [164, 208, 252],
    hasWings: true,
    hasHalo: true,
    hasSkirt: true,
    hasCrown: true,
    robeLength: 'gown',
    chestProfile: 'feminine',
  },
  meteion: {
    skin: [236, 230, 236],
    hair: [122, 184, 228],
    headgear: [152, 212, 248],
    top: [52, 92, 146],
    topAccent: [158, 214, 246],
    gloves: [46, 74, 118],
    bottoms: [72, 118, 178],
    shoes: [34, 48, 76],
    accessories: [112, 186, 236],
    hasEarWings: true,
    hasWings: true,
    hasSkirt: true,
    robeLength: 'short',
    chestProfile: 'petite',
  },
  gaia: {
    skin: [238, 220, 214],
    hair: [44, 42, 56],
    headgear: [164, 134, 196],
    top: [32, 30, 42],
    topAccent: [156, 108, 208],
    gloves: [38, 34, 52],
    bottoms: [48, 40, 68],
    shoes: [28, 24, 38],
    accessories: [128, 86, 178],
    hasSkirt: true,
    robeLength: 'mid',
    chestProfile: 'feminine',
  },
  ryne: {
    skin: [242, 218, 204],
    hair: [198, 92, 46],
    headgear: [228, 214, 188],
    top: [228, 230, 236],
    topAccent: [164, 128, 78],
    gloves: [112, 96, 84],
    bottoms: [52, 58, 76],
    shoes: [94, 72, 58],
    accessories: [188, 146, 86],
    hasSkirt: true,
    robeLength: 'short',
    chestProfile: 'petite',
  },
  feo_ul: {
    skin: [234, 224, 236],
    hair: [166, 212, 238],
    headgear: [214, 168, 242],
    top: [124, 96, 196],
    topAccent: [186, 232, 214],
    gloves: [148, 192, 224],
    bottoms: [162, 126, 224],
    shoes: [118, 148, 196],
    accessories: [152, 238, 234],
    hasWings: true,
    hasSkirt: true,
    hasCrown: true,
    robeLength: 'short',
    chestProfile: 'petite',
  },
  zero: {
    skin: [224, 214, 218],
    hair: [212, 216, 224],
    headgear: [36, 36, 46],
    top: [44, 42, 54],
    topAccent: [154, 44, 62],
    gloves: [34, 32, 40],
    bottoms: [38, 36, 48],
    shoes: [26, 24, 32],
    accessories: [122, 36, 54],
    hasMantle: true,
    hasCrown: true,
    robeLength: 'mid',
    chestProfile: 'feminine',
  },
  sphene: {
    skin: [242, 222, 210],
    hair: [166, 206, 234],
    headgear: [226, 192, 118],
    top: [232, 238, 246],
    topAccent: [108, 182, 228],
    gloves: [214, 224, 238],
    bottoms: [194, 218, 244],
    shoes: [178, 152, 108],
    accessories: [218, 186, 114],
    hasSkirt: true,
    hasCrown: true,
    robeLength: 'gown',
    chestProfile: 'feminine',
  },
  yotsuyu: {
    skin: [242, 224, 216],
    hair: [34, 34, 44],
    headgear: [198, 62, 86],
    top: [146, 38, 66],
    topAccent: [216, 174, 96],
    gloves: [124, 34, 58],
    bottoms: [104, 32, 58],
    shoes: [62, 34, 38],
    accessories: [214, 172, 92],
    hasSkirt: true,
    robeLength: 'gown',
    chestProfile: 'feminine',
  },
  loporrit: {
    skin: [244, 238, 232],
    hair: [238, 232, 224],
    headgear: [212, 152, 168],
    top: [172, 62, 74],
    topAccent: [228, 198, 134],
    gloves: [236, 228, 216],
    bottoms: [64, 72, 96],
    shoes: [94, 68, 54],
    accessories: [218, 188, 128],
    hasLongEars: true,
    robeLength: 'short',
    chestProfile: 'petite',
  },
  ananta: {
    skin: [172, 206, 192],
    hair: [52, 84, 96],
    headgear: [218, 178, 92],
    top: [172, 68, 94],
    topAccent: [224, 184, 98],
    gloves: [198, 156, 86],
    bottoms: [72, 134, 126],
    shoes: [58, 108, 102],
    accessories: [84, 154, 142],
    hasTail: true,
    hasCrown: true,
    robeLength: 'mid',
    chestProfile: 'feminine',
  },
  pixie: {
    skin: [232, 224, 198],
    hair: [132, 196, 118],
    headgear: [224, 196, 134],
    top: [112, 152, 92],
    topAccent: [236, 174, 196],
    gloves: [198, 224, 168],
    bottoms: [148, 118, 188],
    shoes: [94, 126, 78],
    accessories: [228, 126, 162],
    hasWings: true,
    hasSkirt: true,
    robeLength: 'short',
    chestProfile: 'petite',
  },
  yshtola: {
    skin: [228, 212, 202],
    hair: [232, 234, 240],
    headgear: [168, 134, 86],
    top: [32, 34, 46],
    topAccent: [148, 122, 76],
    gloves: [36, 36, 48],
    bottoms: [28, 30, 42],
    shoes: [24, 24, 34],
    accessories: [118, 178, 224],
    hasSkirt: true,
    robeLength: 'gown',
    chestProfile: 'feminine',
  },
  thancred: {
    skin: [232, 208, 192],
    hair: [224, 222, 218],
    headgear: [140, 146, 158],
    top: [44, 46, 56],
    topAccent: [176, 158, 124],
    gloves: [34, 36, 44],
    bottoms: [40, 42, 50],
    shoes: [28, 28, 34],
    accessories: [168, 152, 112],
    hasMantle: true,
    robeLength: 'mid',
    chestProfile: 'masculine',
  },
  alphinaud: {
    skin: [242, 226, 216],
    hair: [234, 238, 244],
    headgear: [114, 154, 198],
    top: [46, 76, 118],
    topAccent: [212, 216, 226],
    gloves: [38, 44, 62],
    bottoms: [42, 46, 58],
    shoes: [34, 36, 44],
    accessories: [112, 172, 228],
    robeLength: 'mid',
    chestProfile: 'petite',
  },
  alisaie: {
    skin: [242, 226, 216],
    hair: [234, 238, 244],
    headgear: [184, 52, 68],
    top: [146, 40, 56],
    topAccent: [216, 218, 226],
    gloves: [40, 42, 52],
    bottoms: [36, 38, 48],
    shoes: [32, 32, 42],
    accessories: [198, 72, 88],
    robeLength: 'mid',
    chestProfile: 'petite',
  },
  estinien: {
    skin: [232, 214, 204],
    hair: [224, 226, 232],
    headgear: [68, 76, 98],
    top: [48, 54, 72],
    topAccent: [168, 54, 66],
    gloves: [38, 42, 56],
    bottoms: [42, 46, 62],
    shoes: [32, 36, 48],
    accessories: [144, 48, 62],
    hasMantle: true,
    robeLength: 'mid',
    chestProfile: 'masculine',
  },
  graha_tia: {
    skin: [236, 216, 204],
    hair: [182, 54, 58],
    headgear: [194, 168, 108],
    top: [54, 78, 96],
    topAccent: [188, 162, 104],
    gloves: [46, 52, 66],
    bottoms: [42, 46, 58],
    shoes: [36, 38, 46],
    accessories: [94, 198, 218],
    robeLength: 'mid',
    chestProfile: 'masculine',
  },
  wuk_lamat: {
    skin: [196, 152, 114],
    hair: [212, 178, 134],
    headgear: [198, 154, 76],
    top: [176, 86, 44],
    topAccent: [218, 176, 88],
    gloves: [98, 56, 42],
    bottoms: [76, 48, 38],
    shoes: [62, 42, 34],
    accessories: [108, 186, 162],
    robeLength: 'short',
    chestProfile: 'feminine',
  },
  lyse: {
    skin: [240, 218, 204],
    hair: [228, 212, 162],
    headgear: [196, 66, 72],
    top: [178, 52, 62],
    topAccent: [222, 188, 112],
    gloves: [142, 46, 54],
    bottoms: [46, 44, 56],
    shoes: [82, 54, 44],
    accessories: [214, 178, 98],
    hasSkirt: true,
    robeLength: 'mid',
    chestProfile: 'feminine',
  },
  hien: {
    skin: [232, 208, 190],
    hair: [38, 36, 46],
    headgear: [196, 158, 84],
    top: [48, 86, 128],
    topAccent: [212, 176, 98],
    gloves: [42, 44, 56],
    bottoms: [36, 44, 62],
    shoes: [58, 44, 38],
    accessories: [198, 162, 86],
    hasMantle: true,
    robeLength: 'gown',
    chestProfile: 'masculine',
  },
};

function getPalette(boss: BossNpcModel, humanBaseCode?: string): CharacterPalette {
  const boneNames = boss.nativeBones.map((b) => b.name.toLowerCase());
  const ruleNames = boss.recommendedRules.map((r) => r.boneName.toLowerCase());
  const allBones = [...boneNames, ...ruleNames];
  const baseStr = `${humanBaseCode ?? ''} ${boss.subtitle}`.toLowerCase();

  const structuralWings = allBones.some((n) => n.includes('wing') || n.includes('hane'));
  const structuralEarWings = allBones.some((n) => n.includes('ex_mimi'));
  const structuralHalo = allBones.some((n) => n.includes('halo'));
  const structuralTail = allBones.some((n) => n.includes('sippo') || n.includes('tail'));
  const structuralLongEars = boss.nativeBones.some(
    (b) => b.name.toLowerCase().includes('mimi') && b.localTranslation.y > 0.08,
  );
  const mascCodeMatch = /\bc(0101|0104|0301|0501|0504|0701|0704|0901|1101|1301|1304|1501|1701)\b/.test(baseStr);
  const femCodeMatch = /\bc(0201|0204|0401|0601|0604|0801|0804|1001|1201|1401|1404|1601|1801)\b/.test(baseStr);
  const structuralMasc =
    mascCodeMatch ||
    (!femCodeMatch &&
      (allBones.some((n) => n.includes('pectoral')) ||
        boss.subtitle.toLowerCase().includes('male')));
  const structuralPetite =
    /\bc(0104|0204|0504|0604|0704|0804|1304|1404|1101|1201)\b/.test(baseStr);

  const curated = CHARACTER_PALETTES[boss.id];
  if (curated) {
    return {
      ...curated,
      hasWings: curated.hasWings || structuralWings,
      hasEarWings: curated.hasEarWings || structuralEarWings,
      hasHalo: curated.hasHalo || structuralHalo,
      hasTail: curated.hasTail || structuralTail,
      hasLongEars: curated.hasLongEars || structuralLongEars,
      chestProfile: structuralMasc
        ? 'masculine'
        : structuralPetite
          ? 'petite'
          : curated.chestProfile,
    };
  }

  // Deterministic palette fallback derived structurally from asset hash & bone structure
  let hash = 0;
  for (let i = 0; i < boss.id.length; i++) hash = (hash * 31 + boss.id.charCodeAt(i)) | 0;
  const h = Math.abs(hash) % 360;
  const hsl = (deg: number, s: number, l: number): [number, number, number] => {
    const c = new THREE.Color().setHSL(((deg % 360) + 360) % 360 / 360, s, l);
    return [Math.round(c.r * 255), Math.round(c.g * 255), Math.round(c.b * 255)];
  };

  return {
    skin: hsl(h, 0.28, 0.68),
    hair: hsl(h + 40, 0.45, 0.36),
    headgear: hsl(h + 180, 0.55, 0.58),
    top: hsl(h, 0.52, 0.42),
    topAccent: hsl(h + 35, 0.65, 0.62),
    gloves: hsl(h + 10, 0.4, 0.34),
    bottoms: hsl(h + 200, 0.42, 0.32),
    shoes: hsl(h + 215, 0.32, 0.22),
    accessories: hsl(h + 140, 0.6, 0.56),
    hasWings: structuralWings,
    hasEarWings: structuralEarWings,
    hasHalo: structuralHalo,
    hasTail: structuralTail,
    hasLongEars: structuralLongEars,
    robeLength: 'short',
    chestProfile: structuralMasc ? 'masculine' : structuralPetite ? 'petite' : 'feminine',
  };
}

function createProceduralFabricTexture(
  baseRgb: [number, number, number],
  accentRgb: [number, number, number],
  kind: 'skin' | 'face' | 'hair' | 'cloth' | 'metal' | 'wing',
  bodyModId: BodyModProportionId = 'native',
): THREE.DataTexture {
  const size = 128;
  const rgba = new Uint8Array(size * size * 4);
  for (let y = 0; y < size; y++) {
    const v = y / (size - 1);
    for (let x = 0; x < size; x++) {
      const u = x / (size - 1);
      let r = baseRgb[0];
      let g = baseRgb[1];
      let b = baseRgb[2];

      if (kind === 'cloth') {
        const weave = ((x + y) % 4 === 0 ? 8 : -4) + (Math.sin(u * Math.PI * 16) * 4);
        const trimBand = v < 0.14 || v > 0.88 ? 1 : 0;
        if (trimBand) {
          r = Math.round(r * 0.35 + accentRgb[0] * 0.65);
          g = Math.round(g * 0.35 + accentRgb[1] * 0.65);
          b = Math.round(b * 0.35 + accentRgb[2] * 0.65);
        } else {
          const shade = 0.88 + 0.14 * Math.sin(v * Math.PI);
          r = Math.max(0, Math.min(255, Math.round(r * shade + weave)));
          g = Math.max(0, Math.min(255, Math.round(g * shade + weave)));
          b = Math.max(0, Math.min(255, Math.round(b * shade + weave)));
        }
      } else if (kind === 'hair') {
        const strand = Math.sin(u * Math.PI * 36) * 14 + (0.9 - v * 0.22);
        const shade = 0.85 + 0.18 * (1 - v);
        r = Math.max(0, Math.min(255, Math.round(r * shade + strand)));
        g = Math.max(0, Math.min(255, Math.round(g * shade + strand)));
        b = Math.max(0, Math.min(255, Math.round(b * shade + strand)));
      } else if (kind === 'face') {
        // Subtle blush, brows, and eyes on front face UV center (u ~ 0.5)
        const eyeL = Math.hypot(u - 0.38, v - 0.54);
        const eyeR = Math.hypot(u - 0.62, v - 0.54);
        const browL = Math.abs(u - 0.38) < 0.08 && Math.abs(v - 0.63) < 0.015;
        const browR = Math.abs(u - 0.62) < 0.08 && Math.abs(v - 0.63) < 0.015;
        const mouth = Math.abs(u - 0.5) < 0.055 && Math.abs(v - 0.34) < 0.014;
        if (eyeL < 0.036 || eyeR < 0.036) {
          r = Math.round(accentRgb[0] * 0.55 + 24);
          g = Math.round(accentRgb[1] * 0.55 + 24);
          b = Math.round(accentRgb[2] * 0.55 + 32);
        } else if (browL || browR) {
          r = Math.round(accentRgb[0] * 0.6);
          g = Math.round(accentRgb[1] * 0.6);
          b = Math.round(accentRgb[2] * 0.6);
        } else if (mouth) {
          r = Math.min(255, Math.round(r * 0.85 + 34));
          g = Math.round(g * 0.66);
          b = Math.round(b * 0.68);
        }
      } else if (kind === 'wing') {
        const vein = Math.abs(Math.sin((u * 6 + v * 4) * Math.PI)) < 0.14 ? 1 : 0;
        if (vein) {
          r = Math.min(255, Math.round(r * 0.5 + accentRgb[0] * 0.55));
          g = Math.min(255, Math.round(g * 0.5 + accentRgb[1] * 0.55));
          b = Math.min(255, Math.round(b * 0.5 + accentRgb[2] * 0.55));
        }
      } else if (kind === 'metal') {
        const sheen = 0.84 + 0.26 * Math.sin((u + v) * Math.PI * 4);
        r = Math.max(0, Math.min(255, Math.round(r * sheen)));
        g = Math.max(0, Math.min(255, Math.round(g * sheen)));
        b = Math.max(0, Math.min(255, Math.round(b * sheen)));
      } else {
        // Skin shading & anatomical contour highlight driven by active Body Mod
        let shade = 0.94 + 0.06 * Math.sin(v * Math.PI);
        if (bodyModId !== 'native') {
          const contour = Math.sin(v * Math.PI * 2) * 0.045 + Math.cos((u - 0.5) * Math.PI * 2) * 0.035;
          const warmth = bodyModId === 'bibo_plus' || bodyModId === 'yas_skeleton' ? 1.03 : 0.99;
          shade = 0.92 + contour;
          r = Math.min(255, Math.round(r * shade * warmth));
          g = Math.min(255, Math.round(g * shade * 0.985));
          b = Math.min(255, Math.round(b * shade * 0.975));
        } else {
          r = Math.round(r * shade);
          g = Math.round(g * shade);
          b = Math.round(b * shade);
        }
      }

      const idx = (y * size + x) * 4;
      rgba[idx] = r;
      rgba[idx + 1] = g;
      rgba[idx + 2] = b;
      rgba[idx + 3] = 255;
    }
  }
  return makeRgbaDataTexture(rgba, size, size);
}

class MeshBuilder {
  positions: number[] = [];
  normals: number[] = [];
  uvs: number[] = [];
  skinIndices: number[] = [];
  skinWeights: number[] = [];
  indices: number[] = [];
  boneNamesUsed: string[] = [];
  private boneLookup = new Map<string, number>();

  private boneIdx(name: string): number {
    let idx = this.boneLookup.get(name);
    if (idx === undefined) {
      idx = this.boneNamesUsed.length;
      this.boneNamesUsed.push(name);
      this.boneLookup.set(name, idx);
    }
    return idx;
  }

  addLathe(
    rings: {y: number; rx: number; rz: number; cz?: number; cx?: number; bone: string; bustBulge?: number}[],
    segs = 18,
  ) {
    const base = this.positions.length / 3;
    for (let r = 0; r < rings.length; r++) {
      const ring = rings[r];
      const bi = this.boneIdx(ring.bone);
      const cx = ring.cx ?? 0;
      const cz = ring.cz ?? 0;
      const bulge = ring.bustBulge ?? 0;
      for (let s = 0; s <= segs; s++) {
        const theta = (s / segs) * Math.PI * 2;
        const cos = Math.cos(theta);
        const sin = Math.sin(theta);
        // Sculpt subtle twin bust contour when bulge > 0 and front-facing (sin > 0)
        const bustExtra =
          bulge > 0 && sin > 0 ? bulge * Math.pow(sin, 1.4) * (0.45 + 0.55 * Math.pow(Math.abs(cos), 0.7)) : 0;
        const x = cx + cos * ring.rx;
        const y = ring.y;
        const z = cz + sin * ring.rz + bustExtra;
        this.positions.push(x, y, z);
        const nLen = Math.hypot(cos, 0.08, sin) || 1;
        this.normals.push(cos / nLen, 0.08 / nLen, sin / nLen);
        this.uvs.push(s / segs, r / Math.max(1, rings.length - 1));
        this.skinIndices.push(bi, 0, 0, 0);
        this.skinWeights.push(1, 0, 0, 0);
      }
    }
    const stride = segs + 1;
    for (let r = 0; r < rings.length - 1; r++) {
      for (let s = 0; s < segs; s++) {
        const a = base + r * stride + s;
        const b = a + 1;
        const c = a + stride;
        const d = c + 1;
        this.indices.push(a, c, b, b, c, d);
      }
    }
  }

  addLimbTube(
    p0: [number, number, number],
    p1: [number, number, number],
    r0: number,
    r1: number,
    b0: string,
    b1: string,
    segs = 12,
  ) {
    const base = this.positions.length / 3;
    const i0 = this.boneIdx(b0);
    const i1 = this.boneIdx(b1);
    const dx = p1[0] - p0[0];
    const dy = p1[1] - p0[1];
    const dz = p1[2] - p0[2];
    const dir = new THREE.Vector3(dx, dy, dz).normalize();
    const ref = Math.abs(dir.y) > 0.9 ? new THREE.Vector3(1, 0, 0) : new THREE.Vector3(0, 1, 0);
    const tangent = new THREE.Vector3().crossVectors(dir, ref).normalize();
    const bitangent = new THREE.Vector3().crossVectors(dir, tangent).normalize();

    const rings = 3;
    for (let r = 0; r <= rings; r++) {
      const t = r / rings;
      const cx = p0[0] + dx * t;
      const cy = p0[1] + dy * t;
      const cz = p0[2] + dz * t;
      const rad = r0 + (r1 - r0) * t;
      for (let s = 0; s <= segs; s++) {
        const a = (s / segs) * Math.PI * 2;
        const c = Math.cos(a);
        const sn = Math.sin(a);
        const nx = tangent.x * c + bitangent.x * sn;
        const ny = tangent.y * c + bitangent.y * sn;
        const nz = tangent.z * c + bitangent.z * sn;
        this.positions.push(cx + nx * rad, cy + ny * rad, cz + nz * rad);
        this.normals.push(nx, ny, nz);
        this.uvs.push(s / segs, t);
        this.skinIndices.push(i0, i1, 0, 0);
        this.skinWeights.push(1 - t, t, 0, 0);
      }
    }

    const stride = segs + 1;
    for (let r = 0; r < rings; r++) {
      for (let s = 0; s < segs; s++) {
        const a = base + r * stride + s;
        const b = a + 1;
        const c = a + stride;
        const d = c + 1;
        this.indices.push(a, c, b, b, c, d);
      }
    }
  }

  addWingPanel(
    origin: [number, number, number],
    spanX: number,
    heightY: number,
    sweepZ: number,
    sign: 1 | -1,
    boneA: string,
    boneB: string,
  ) {
    const iA = this.boneIdx(boneA);
    const iB = this.boneIdx(boneB);
    const base = this.positions.length / 3;
    const pts: [number, number, number, number, number, number][] = [
      [origin[0], origin[1] + 0.03, origin[2], 0, 0.85, 1],
      [origin[0] + sign * spanX * 0.52, origin[1] + heightY * 0.62, origin[2] + sweepZ * 0.55, 0.5, 1, 0.5],
      [origin[0] + sign * spanX, origin[1] + heightY * 0.35, origin[2] + sweepZ, 1, 0.85, 0],
      [origin[0] + sign * spanX * 0.72, origin[1] - heightY * 0.48, origin[2] + sweepZ * 0.75, 0.75, 0.15, 0.25],
      [origin[0] + sign * spanX * 0.18, origin[1] - heightY * 0.32, origin[2] + sweepZ * 0.2, 0.2, 0.2, 0.8],
    ];
    for (const [x, y, z, u, v, wA] of pts) {
      this.positions.push(x, y, z);
      this.normals.push(0, 0.15, -0.98);
      this.uvs.push(u, v);
      this.skinIndices.push(iA, iB, 0, 0);
      this.skinWeights.push(wA, 1 - wA, 0, 0);
    }
    this.indices.push(base, base + 1, base + 4, base + 1, base + 2, base + 3, base + 1, base + 3, base + 4);
  }

  toSubmesh(
    id: string,
    meshIndex: number,
    name: string,
    materialName: string,
    clothSlot: ClothSlotKey,
  ): ParsedMdlSubmesh {
    const indices = new Uint16Array(this.indices);
    return {
      id,
      meshIndex,
      name,
      materialName,
      clothSlot,
      positions: new Float32Array(this.positions),
      normals: new Float32Array(this.normals),
      uvs: new Float32Array(this.uvs),
      skinIndices: new Uint16Array(this.skinIndices),
      skinWeights: new Float32Array(this.skinWeights),
      indices,
      boneNamesUsed: this.boneNamesUsed,
      triangleCount: Math.floor(indices.length / 3),
    };
  }
}

function float32ToFloat16Bits(val: number): number {
  const f32 = new Float32Array(1);
  const u32 = new Uint32Array(f32.buffer);
  f32[0] = val;
  const x = u32[0];
  const sign = (x >>> 16) & 0x8000;
  let exp = ((x >>> 23) & 0xff) - 127 + 15;
  let mant = (x >>> 13) & 0x03ff;
  if (exp <= 0) {
    if (exp < -10) return sign;
    mant = ((x & 0x007fffff) | 0x00800000) >>> (14 - exp);
    return sign | mant;
  }
  if (exp >= 31) return sign | 0x7c00;
  return sign | (exp << 10) | mant;
}

function serializeSubmeshToFfxivMdl(sub: ParsedMdlSubmesh): Uint8Array {
  const vertCount = Math.min(Math.floor(sub.positions.length / 3), 65535);
  const idxCount = sub.indices.length;
  const boneNames = sub.boneNamesUsed.length > 0 ? sub.boneNamesUsed.slice(0, 64) : ['n_root'];
  const mtrlName = sub.materialName.startsWith('/') ? sub.materialName : `/${sub.materialName}`;

  const enc = new TextEncoder();
  const strChunks: Uint8Array[] = [];
  let strLen = 0;
  const pushCStr = (s: string): number => {
    const off = strLen;
    const b = enc.encode(s);
    strChunks.push(b, new Uint8Array([0]));
    strLen += b.length + 1;
    return off;
  };
  const matOff = pushCStr(mtrlName);
  const boneOffsets = boneNames.map((bn) => pushCStr(bn));
  const strPad = (4 - (strLen % 4)) % 4;
  if (strPad > 0) {
    strChunks.push(new Uint8Array(strPad));
    strLen += strPad;
  }

  const vStride = 40;
  const vBufSize = vertCount * vStride;
  const iBufSize = idxCount * 2;

  const hdrSize = 68;
  const declSize = 136;
  const strBlockSize = 8 + strLen;
  const modelHdrSize = 56;
  const lodsSize = 3 * 60;
  const meshSize = 36;
  const submeshSize = 16;
  const matOffSize = 4;
  const boneOffSize = boneNames.length * 4;
  const boneTableSize = 132;
  const vtxOffset0 =
    hdrSize +
    declSize +
    strBlockSize +
    modelHdrSize +
    lodsSize +
    meshSize +
    submeshSize +
    matOffSize +
    boneOffSize +
    boneTableSize;
  const idxOffset0 = vtxOffset0 + vBufSize;
  const totalBytes = idxOffset0 + iBufSize;

  const buf = new ArrayBuffer(totalBytes);
  const dv = new DataView(buf);
  const out = new Uint8Array(buf);
  let pos = 0;

  const wu8 = (v: number) => dv.setUint8(pos++, v);
  const wu16 = (v: number) => {
    dv.setUint16(pos, v, true);
    pos += 2;
  };
  const wu32 = (v: number) => {
    dv.setUint32(pos, v, true);
    pos += 4;
  };
  const wf32 = (v: number) => {
    dv.setFloat32(pos, v, true);
    pos += 4;
  };

  wu32(0x01000105);
  wu32(0);
  wu32(0);
  wu16(1);
  wu16(1);
  wu32(vtxOffset0);
  wu32(0);
  wu32(0);
  wu32(idxOffset0);
  wu32(0);
  wu32(0);
  wu32(vBufSize);
  wu32(0);
  wu32(0);
  wu32(iBufSize);
  wu32(0);
  wu32(0);
  wu8(1);
  wu8(0);
  wu8(0);
  wu8(0);

  const wElem = (s: number, o: number, t: number, u: number, ui: number) => {
    wu8(s);
    wu8(o);
    wu8(t);
    wu8(u);
    wu8(ui);
    pos += 3;
  };
  wElem(0, 0, 2, 0, 0);
  wElem(0, 12, 8, 1, 0);
  wElem(0, 16, 5, 2, 0);
  wElem(0, 20, 2, 3, 0);
  wElem(0, 32, 13, 4, 0);
  for (let s = 5; s < 17; s++) wElem(255, 0, 0, 0, 0);

  wu16(1 + boneNames.length);
  wu16(0);
  wu32(strLen);
  for (const chunk of strChunks) {
    out.set(chunk, pos);
    pos += chunk.length;
  }

  wf32(1.25);
  wu16(1);
  wu16(0);
  wu16(1);
  wu16(1);
  wu16(boneNames.length);
  wu16(1);
  wu16(0);
  wu16(0);
  wu16(0);
  wu8(1);
  wu8(0);
  wu16(0);
  wu8(0);
  wu8(0);
  wf32(0);
  wf32(0);
  wu16(0);
  wu16(0);
  pos += 16;

  wu16(0);
  wu16(1);
  pos += 32;
  wu32(Math.floor(idxCount / 3));
  wu32(0);
  wu32(vBufSize);
  wu32(iBufSize);
  wu32(vtxOffset0);
  wu32(idxOffset0);
  pos += 120;

  wu16(vertCount);
  wu16(0);
  wu32(idxCount);
  wu16(0);
  wu16(0);
  wu16(1);
  wu16(0);
  wu32(0);
  wu32(0);
  wu32(0);
  wu32(0);
  wu8(vStride);
  wu8(0);
  wu8(0);
  wu8(1);

  wu32(0);
  wu32(idxCount);
  wu32(0);
  wu16(0);
  wu16(0);

  wu32(matOff);
  for (const bo of boneOffsets) wu32(bo);

  for (let k = 0; k < 64; k++) wu16(k < boneNames.length ? k : 0);
  wu8(Math.min(64, boneNames.length));
  pos += 3;

  pos = vtxOffset0;
  for (let v = 0; v < vertCount; v++) {
    wf32(sub.positions[v * 3]);
    wf32(sub.positions[v * 3 + 1]);
    wf32(sub.positions[v * 3 + 2]);

    wu8(Math.max(0, Math.min(255, Math.round(sub.skinWeights[v * 4] * 255))));
    wu8(Math.max(0, Math.min(255, Math.round(sub.skinWeights[v * 4 + 1] * 255))));
    wu8(Math.max(0, Math.min(255, Math.round(sub.skinWeights[v * 4 + 2] * 255))));
    wu8(Math.max(0, Math.min(255, Math.round(sub.skinWeights[v * 4 + 3] * 255))));

    wu8(sub.skinIndices[v * 4] & 0xff);
    wu8(sub.skinIndices[v * 4 + 1] & 0xff);
    wu8(sub.skinIndices[v * 4 + 2] & 0xff);
    wu8(sub.skinIndices[v * 4 + 3] & 0xff);

    wf32(sub.normals[v * 3]);
    wf32(sub.normals[v * 3 + 1]);
    wf32(sub.normals[v * 3 + 2]);

    wu16(float32ToFloat16Bits(sub.uvs[v * 2]));
    wu16(float32ToFloat16Bits(1 - sub.uvs[v * 2 + 1]));
    wu32(0xffffffff);
  }

  pos = idxOffset0;
  for (let i = 0; i < idxCount; i++) wu16(sub.indices[i]);

  return out;
}

interface StatureProportion {
  bodyX: number;
  bodyY: number;
  bodyZ: number;
  headScale: number;
}

const CANONICAL_NECK_Y = 1.43;

function applyCohesiveStature(sub: ParsedMdlSubmesh, prop: StatureProportion): ParsedMdlSubmesh {
  if (
    Math.abs(prop.bodyX - 1) < 0.001 &&
    Math.abs(prop.bodyY - 1) < 0.001 &&
    Math.abs(prop.bodyZ - 1) < 0.001 &&
    Math.abs(prop.headScale - 1) < 0.001
  ) {
    return sub;
  }

  const targetNeckY = CANONICAL_NECK_Y * prop.bodyY;
  const isHeadSlot = sub.clothSlot === 'face' || sub.clothSlot === 'hair' || sub.clothSlot === 'head';
  const vc = Math.floor(sub.positions.length / 3);
  for (let i = 0; i < vc; i++) {
    const px = sub.positions[i * 3];
    const py = sub.positions[i * 3 + 1];
    const pz = sub.positions[i * 3 + 2];
    if (isHeadSlot) {
      sub.positions[i * 3] = px * prop.headScale;
      sub.positions[i * 3 + 1] = targetNeckY + (py - CANONICAL_NECK_Y) * prop.headScale;
      sub.positions[i * 3 + 2] = pz * prop.headScale;
    } else {
      sub.positions[i * 3] = px * prop.bodyX;
      sub.positions[i * 3 + 1] = py * prop.bodyY;
      sub.positions[i * 3 + 2] = pz * prop.bodyZ;
    }
  }
  return sub;
}

function compileSingleSubmeshMdl(
  fileName: string,
  sub: ParsedMdlSubmesh,
  prop?: StatureProportion,
): ParsedFfxivMdl {
  const scaledSub = prop ? applyCohesiveStature(sub, prop) : sub;
  const bytes = serializeSubmeshToFfxivMdl(scaledSub);
  const copy = new Uint8Array(bytes.length);
  copy.set(bytes);
  const parsed = parseFfxivMdlFile(copy.buffer, fileName, {splitIslands: false});
  if (parsed.submeshes[0]) {
    parsed.submeshes[0].clothSlot = scaledSub.clothSlot;
    parsed.submeshes[0].name = scaledSub.name;
  }
  return parsed;
}

const STAIN_RGB_LUT: Record<number, [number, number, number]> = {
  1: [24, 24, 30],   // Jet Black
  2: [244, 244, 248], // Pure White
  14: [142, 26, 36], // Dalamud Red
  46: [68, 134, 204], // Othard / Cerulean Blue
  63: [74, 82, 98],  // Slate / Gunmetal
  84: [112, 66, 148], // Abyssal / Violet
  92: [204, 164, 72], // Metallic Gold
};

const RACE_TO_HUMAN_BASE: Record<string, string> = {
  '1:1:1': 'c0201', '1:0:1': 'c0101', '1:1:4': 'c0204', '1:0:4': 'c0104',
  '1:1:2': 'c0401', '1:0:2': 'c0301',
  '2:1:1': 'c0601', '2:0:1': 'c0501', '2:1:4': 'c0604', '2:0:4': 'c0504',
  '3:1:1': 'c1201', '3:0:1': 'c1101',
  '4:1:1': 'c0801', '4:0:1': 'c0701', '4:1:4': 'c0804', '4:0:4': 'c0704',
  '5:1:1': 'c1001', '5:0:1': 'c0901',
  '6:1:1': 'c1401', '6:0:1': 'c1301', '6:1:4': 'c1404', '6:0:4': 'c1304',
  '7:1:1': 'c1601', '7:0:1': 'c1501',
  '8:1:1': 'c1801', '8:0:1': 'c1701',
};

function skinByteToRgb(val: number): [number, number, number] {
  const t = Math.max(0, Math.min(1, (val % 64) / 63));
  return [
    Math.round(246 - t * 62),
    Math.round(228 - t * 76),
    Math.round(218 - t * 88),
  ];
}

function hairByteToRgb(val: number): [number, number, number] {
  const hue = ((val * 37) % 360) / 360;
  const lum = 0.25 + ((val % 16) / 16) * 0.52;
  const c = new THREE.Color().setHSL(hue, 0.42, lum);
  return [Math.round(c.r * 255), Math.round(c.g * 255), Math.round(c.b * 255)];
}

function stainOrItemRgb(itemId: number, stainId: number): [number, number, number] {
  if (STAIN_RGB_LUT[stainId]) return STAIN_RGB_LUT[stainId];
  if (stainId > 0) {
    const c = new THREE.Color().setHSL(((stainId * 53) % 360) / 360, 0.56, 0.46);
    return [Math.round(c.r * 255), Math.round(c.g * 255), Math.round(c.b * 255)];
  }
  const c = new THREE.Color().setHSL(((itemId * 41) % 360) / 360, 0.44, 0.42);
  return [Math.round(c.r * 255), Math.round(c.g * 255), Math.round(c.b * 255)];
}

async function decodeGlamourerRawPayload(rawInput: string): Promise<Record<string, unknown> | null> {
  const trimmed = rawInput.trim();
  if (!trimmed) return null;
  try {
    if (trimmed.startsWith('{')) {
      return JSON.parse(trimmed) as Record<string, unknown>;
    }
    const binary = atob(trimmed);
    const bytes = new Uint8Array(binary.length);
    for (let i = 0; i < binary.length; i++) bytes[i] = binary.charCodeAt(i);
    if (bytes.length === 0) return null;
    if (bytes[0] === 0x7b) {
      return JSON.parse(new TextDecoder().decode(bytes)) as Record<string, unknown>;
    }
    if (typeof DecompressionStream === 'undefined') return null;
    const slice =
      bytes.length >= 2 && bytes[0] === 0x1f && bytes[1] === 0x8b
        ? bytes
        : bytes.length >= 3 && bytes[1] === 0x1f && bytes[2] === 0x8b
          ? bytes.subarray(1)
          : null;
    if (!slice) return null;
    const copy = new Uint8Array(slice.byteLength);
    copy.set(slice);
    const text = await new Response(
      new Blob([copy]).stream().pipeThrough(new DecompressionStream('gzip')),
    ).text();
    return JSON.parse(text) as Record<string, unknown>;
  } catch {
    return null;
  }
}

export async function parseGlamourerDesignForPreview(
  profile: GlamourerNpcProfile | null | undefined,
): Promise<GlamourerPreviewOverrides | null> {
  if (!profile || !profile.designData.trim()) return null;
  const obj = await decodeGlamourerRawPayload(profile.designData);
  if (!obj) return null;

  const equippedSlots: GlamourerPreviewOverrides['equippedSlots'] = {};
  const eq = obj.Equipment && typeof obj.Equipment === 'object' ? (obj.Equipment as Record<string, unknown>) : null;
  if (eq && profile.applyEquipment) {
    const slotKeyMap: Record<string, 'head' | 'top' | 'gloves' | 'bottoms' | 'shoes'> = {
      Head: 'head',
      Body: 'top',
      Hands: 'gloves',
      Legs: 'bottoms',
      Feet: 'shoes',
    };
    for (const [k, slotKey] of Object.entries(slotKeyMap)) {
      const entry = eq[k];
      if (!entry || typeof entry !== 'object') continue;
      const rec = entry as {ItemId?: unknown; Stain?: unknown; Apply?: unknown};
      const itemId = Math.max(0, Number(rec.ItemId ?? 0) || 0);
      const stainId = Math.max(0, Number(rec.Stain ?? 0) || 0);
      const apply = rec.Apply === undefined ? true : Boolean(rec.Apply);
      equippedSlots[slotKey] = {
        itemId,
        stainId,
        apply,
        tintRgb: itemId > 0 || stainId > 0 ? stainOrItemRgb(itemId, stainId) : undefined,
      };
    }
  }

  let raceHumanBase: string | undefined;
  let skinColorRgb: [number, number, number] | undefined;
  let hairColorRgb: [number, number, number] | undefined;
  const cust = obj.Customize && typeof obj.Customize === 'object' ? (obj.Customize as Record<string, unknown>) : null;
  if (cust && profile.applyCustomization) {
    const readVal = (field: string): number | undefined => {
      const f = cust[field];
      if (typeof f === 'number') return f;
      if (f && typeof f === 'object' && 'Value' in f) {
        return Number((f as {Value: unknown}).Value);
      }
      return undefined;
    };
    const race = readVal('Race');
    const gender = readVal('Gender') ?? 1;
    const bodyType = readVal('BodyType') ?? 1;
    if (race !== undefined) {
      raceHumanBase = RACE_TO_HUMAN_BASE[`${race}:${gender}:${bodyType}`] ?? RACE_TO_HUMAN_BASE[`${race}:${gender}:1`];
    }
    const skin = readVal('SkinColor');
    if (skin !== undefined && !Number.isNaN(skin)) skinColorRgb = skinByteToRgb(skin);
    const hair = readVal('HairColor');
    if (hair !== undefined && !Number.isNaN(hair)) hairColorRgb = hairByteToRgb(hair);
  }

  const mods: string[] = [];
  if (Array.isArray(obj.Mods)) {
    for (const item of obj.Mods) {
      if (typeof item === 'string' && item.trim()) mods.push(item.trim());
      else if (item && typeof item === 'object') {
        const rec = item as {Name?: unknown; Mod?: {Name?: unknown}};
        if (typeof rec.Name === 'string' && rec.Name.trim()) mods.push(rec.Name.trim());
        else if (rec.Mod && typeof rec.Mod.Name === 'string' && rec.Mod.Name.trim()) mods.push(rec.Mod.Name.trim());
      }
    }
  }

  const signature = `${profile.id}:${profile.updatedAt}:${profile.applyEquipment ? 1 : 0}:${profile.applyCustomization ? 1 : 0}`;
  return {
    profileId: profile.id,
    profileName: profile.profileName,
    applyEquipment: profile.applyEquipment,
    applyCustomization: profile.applyCustomization,
    raceHumanBase,
    skinColorRgb,
    hairColorRgb,
    equippedSlots,
    mods,
    signature,
  };
}

const packCache = new Map<string, CatalogMdlPack>();

/**
 * Generates genuine binary FFXIV `.mdl` (v0x01000105) character meshes + UV textures
 * for any catalog Boss, Demi-Human, or Normal NPC so the Web 3D Viewer shows the full character
 * (segmented chest/torso, arms, legs, feet body sections + face, hair, e0000 smallclothes or equipped Glamourer gear)
 * proportioned cohesively for any playable Human base.
 */
export function buildCatalogMdlPack(
  boss: BossNpcModel,
  bodyModId: BodyModProportionId = 'native',
  humanBaseCode?: string,
  options?: BuildCatalogPackOptions,
): CatalogMdlPack {
  const glam = options?.glamourerOverrides ?? null;
  const forceSmallclothes = Boolean(options?.forceSmallclothes);
  const resolvedBase = (
    (glam?.applyCustomization && glam.raceHumanBase) ||
    humanBaseCode ||
    boss.subtitle ||
    ''
  ).toLowerCase();
  const codeMatch = resolvedBase.match(/\bc\d{4}\b/);
  const baseCode = codeMatch ? codeMatch[0] : '';
  const basePal = getPalette(boss, resolvedBase);
  const pal: CharacterPalette = {
    ...basePal,
    skin: glam?.applyCustomization && glam.skinColorRgb ? glam.skinColorRgb : basePal.skin,
    hair: glam?.applyCustomization && glam.hairColorRgb ? glam.hairColorRgb : basePal.hair,
  };

  const isChildCode = /\bc(0104|0204|0504|0604|0704|0804|1304|1404)\b/.test(resolvedBase);
  const isChildBase = isChildCode || (!baseCode && pal.chestProfile === 'petite');

  let statureProp: StatureProportion = {bodyX: 1, bodyY: 1, bodyZ: 1, headScale: 1};
  if (isChildBase) {
    if (baseCode === 'c0504' || baseCode === 'c0604') {
      statureProp = {bodyX: 0.76, bodyY: 0.80, bodyZ: 0.76, headScale: 0.86};
    } else if (baseCode === 'c0704' || baseCode === 'c0804' || baseCode === 'c1304' || baseCode === 'c1404') {
      statureProp = {bodyX: 0.77, bodyY: 0.73, bodyZ: 0.77, headScale: 0.86};
    } else {
      statureProp = {bodyX: 0.78, bodyY: 0.74, bodyZ: 0.78, headScale: 0.86};
    }
  } else {
    switch (baseCode) {
      case 'c1101':
      case 'c1201': // Lalafell
        statureProp = {bodyX: 0.76, bodyY: 0.56, bodyZ: 0.80, headScale: 1.05};
        break;
      case 'c0901':
      case 'c1001': // Roegadyn
        statureProp = {bodyX: 1.24, bodyY: 1.24, bodyZ: 1.20, headScale: 1.08};
        break;
      case 'c1501':
      case 'c1601': // Hrothgar
        statureProp = {bodyX: 1.22, bodyY: 1.18, bodyZ: 1.22, headScale: 1.10};
        break;
      case 'c0501':
      case 'c0601': // Elezen
        statureProp = {bodyX: 0.96, bodyY: 1.14, bodyZ: 0.96, headScale: 0.98};
        break;
      case 'c1701':
      case 'c1801': // Viera
        statureProp = {bodyX: 0.97, bodyY: 1.10, bodyZ: 0.97, headScale: 0.98};
        break;
      case 'c0301':
      case 'c0401': // Highlander
        statureProp = {bodyX: 1.08, bodyY: 1.08, bodyZ: 1.06, headScale: 1.02};
        break;
      case 'c0701':
      case 'c0801': // Miqo'te
        statureProp = {bodyX: 0.95, bodyY: 0.96, bodyZ: 0.96, headScale: 0.98};
        break;
      case 'c1301':
      case 'c1401': // Au Ra
        statureProp = baseCode === 'c1301'
          ? {bodyX: 1.08, bodyY: 1.16, bodyZ: 1.06, headScale: 1.02}
          : {bodyX: 0.92, bodyY: 0.93, bodyZ: 0.92, headScale: 0.96};
        break;
      case 'c0101': // Midlander M
        statureProp = {bodyX: 1.04, bodyY: 1.04, bodyZ: 1.04, headScale: 1.01};
        break;
      default: // c0201 Midlander F
        statureProp = {bodyX: 1, bodyY: 1, bodyZ: 1, headScale: 1};
        break;
    }
  }

  const cacheKey = `${boss.id}:${bodyModId}:${baseCode || (isChildBase ? 'petite' : 'adult')}:${forceSmallclothes ? 1 : 0}:${glam?.signature ?? 'noglam'}`;
  const cached = packCache.get(cacheKey);
  if (cached) return cached;

  const code = boss.modelCode.split(' ')[0].replace(/[^a-zA-Z0-9]/g, '') || boss.id;
  const textures = new Map<string, THREE.Texture>();
  const mdls: ParsedFfxivMdl[] = [];

  // Register Body Mod skin texture for segmented under-body sections
  const skinTex = createProceduralFabricTexture(pal.skin, pal.skin, 'skin', bodyModId);
  const bodyMat = `mt_${code}_body_${bodyModId}.mtrl`;
  textures.set(bodyMat, skinTex);
  textures.set('mt_c0201b0001_a.mtrl', skinTex);

  // 1. Face (Head) _fac.mdl
  const faceMat = `mt_${code}_fac.mtrl`;
  textures.set(faceMat, createProceduralFabricTexture(pal.skin, pal.hair, 'face'));
  const faceB = new MeshBuilder();
  faceB.addLathe(
    [
      {y: 1.46, rx: 0.048, rz: 0.052, cz: 0.005, bone: 'j_kao'},
      {y: 1.51, rx: 0.072, rz: 0.080, cz: 0.012, bone: 'j_kao'},
      {y: 1.57, rx: 0.082, rz: 0.090, cz: 0.010, bone: 'j_kao'},
      {y: 1.63, rx: 0.074, rz: 0.082, cz: 0.002, bone: 'j_kao'},
      {y: 1.675, rx: 0.036, rz: 0.042, cz: -0.005, bone: 'j_kao'},
    ],
    16,
  );
  mdls.push(compileSingleSubmeshMdl(`${code}_f0001_fac.mdl`, faceB.toSubmesh(`${code}_fac`, 0, `${boss.name} Face`, faceMat, 'face'), statureProp));

  // 2. Hair (plus race/character ear features) _hir.mdl
  const hairMat = `mt_${code}_hir.mtrl`;
  textures.set(hairMat, createProceduralFabricTexture(pal.hair, pal.topAccent, 'hair'));
  const hairB = new MeshBuilder();
  hairB.addLathe(
    [
      {y: 1.38, rx: 0.098, rz: 0.082, cz: -0.058, bone: 'j_kubi'},
      {y: 1.52, rx: 0.096, rz: 0.088, cz: -0.018, bone: 'j_kao'},
      {y: 1.61, rx: 0.092, rz: 0.096, cz: -0.004, bone: 'j_kao'},
      {y: 1.68, rx: 0.076, rz: 0.082, cz: -0.004, bone: 'j_kao'},
      {y: 1.71, rx: 0.025, rz: 0.028, cz: -0.006, bone: 'j_kao'},
    ],
    16,
  );
  if (pal.hasEarWings) {
    hairB.addWingPanel([0.075, 1.60, -0.01], 0.16, 0.12, -0.06, 1, 'j_kao', 'j_ex_mimi_a_l');
    hairB.addWingPanel([-0.075, 1.60, -0.01], 0.16, 0.12, -0.06, -1, 'j_kao', 'j_ex_mimi_a_r');
  }
  if (pal.hasLongEars) {
    hairB.addLimbTube([0.048, 1.66, -0.01], [0.068, 1.92, -0.02], 0.028, 0.016, 'j_kao', 'j_mimi_l', 10);
    hairB.addLimbTube([-0.048, 1.66, -0.01], [-0.068, 1.92, -0.02], 0.028, 0.016, 'j_kao', 'j_mimi_r', 10);
  }
  mdls.push(compileSingleSubmeshMdl(`${code}_h0001_hir.mdl`, hairB.toSubmesh(`${code}_hir`, 1, `${boss.name} Hair`, hairMat, 'hair'), statureProp));

  // 3. Headgear / Crown / Halo-tiara _met.mdl (when applicable)
  if (pal.hasCrown) {
    const metMat = `mt_${code}_met.mtrl`;
    textures.set(metMat, createProceduralFabricTexture(pal.headgear, pal.topAccent, 'metal'));
    const metB = new MeshBuilder();
    metB.addLathe(
      [
        {y: 1.655, rx: 0.092, rz: 0.094, cz: 0.002, bone: 'j_kao'},
        {y: 1.725, rx: 0.104, rz: 0.102, cz: 0.004, bone: 'j_kao'},
        {y: 1.765, rx: 0.062, rz: 0.062, cz: 0.004, bone: 'j_kao'},
      ],
      14,
    );
    mdls.push(compileSingleSubmeshMdl(`${code}_e0001_met.mdl`, metB.toSubmesh(`${code}_met`, 2, `${boss.name} Crown`, metMat, 'head'), statureProp));
  }

  // 4. Segmented Underlying Body Sections (Chest & Torso, Arms & Hands, Pelvis & Legs, Feet)
  const modTag = bodyModId === 'native' ? '' : ` · ${bodyModId.replace('_skeleton', '').replace('_', '+').toUpperCase()}`;
  const isMascMod = bodyModId === 'tbse' || (bodyModId === 'native' && pal.chestProfile === 'masculine');
  const bustMul = isMascMod
    ? 0.01
    : bodyModId === 'bibo_plus'
      ? 0.048
      : bodyModId === 'yas_skeleton'
        ? 0.042
        : bodyModId === 'ivcs2' || bodyModId === 'gen3'
          ? 0.036
          : pal.chestProfile === 'feminine'
            ? 0.036
            : 0.018;
  const hipRx = isMascMod ? 0.132 : bodyModId === 'native' ? 0.146 : 0.156;
  const waistRx = isMascMod ? 0.128 : bodyModId === 'yas_skeleton' || bodyModId === 'bibo_plus' ? 0.094 : 0.106;

  // 4a. Chest & Torso [b0001_top]
  const bodyTopB = new MeshBuilder();
  bodyTopB.addLathe(
    [
      {y: 0.93, rx: hipRx * 0.88, rz: 0.106, cz: -0.01, bone: 'j_kosi'},
      {y: 1.04, rx: waistRx * 0.88, rz: 0.086, cz: 0, bone: 'j_sebo_a'},
      {y: 1.16, rx: 0.124, rz: 0.104, cz: 0.01, bone: 'j_sebo_b', bustBulge: bustMul * 0.55},
      {y: 1.26, rx: 0.138, rz: 0.114, cz: 0.02, bone: 'j_sebo_c', bustBulge: bustMul},
      {y: 1.35, rx: 0.102, rz: 0.084, cz: 0, bone: 'j_sebo_c'},
      {y: 1.43, rx: 0.048, rz: 0.048, cz: 0, bone: 'j_kubi'},
    ],
    18,
  );
  mdls.push(
    compileSingleSubmeshMdl(
      `${code}_b0001_body_top.mdl`,
      bodyTopB.toSubmesh(`${code}_body_top`, 3, `Body · Chest & Torso [b0001_top]${modTag}`, bodyMat, 'body'),
      statureProp,
    ),
  );

  // 4b. Arms & Hands [b0001_glv]
  const bodyArmsB = new MeshBuilder();
  for (const s of [1, -1] as const) {
    const sd = s > 0 ? 'l' : 'r';
    bodyArmsB.addLimbTube([0.148 * s, 1.33, -0.01], [0.295 * s, 1.13, 0], 0.046, 0.038, `j_ude_a_${sd}`, `j_ude_b_${sd}`, 10);
    bodyArmsB.addLimbTube([0.295 * s, 1.13, 0], [0.405 * s, 0.91, 0.035], 0.038, 0.028, `j_ude_b_${sd}`, `j_te_${sd}`, 10);
  }
  mdls.push(
    compileSingleSubmeshMdl(
      `${code}_b0001_body_glv.mdl`,
      bodyArmsB.toSubmesh(`${code}_body_glv`, 4, `Body · Arms & Hands [b0001_glv]${modTag}`, bodyMat, 'body'),
      statureProp,
    ),
  );

  // 4c. Pelvis & Legs [b0001_dwn]
  const bodyLegsB = new MeshBuilder();
  bodyLegsB.addLathe(
    [
      {y: 0.85, rx: hipRx * 0.84, rz: 0.104, cz: -0.015, bone: 'j_kosi'},
      {y: 0.94, rx: hipRx * 0.90, rz: 0.110, cz: -0.010, bone: 'j_kosi'},
    ],
    16,
  );
  for (const s of [1, -1] as const) {
    const sd = s > 0 ? 'l' : 'r';
    const thighR = bodyModId === 'native' ? 0.076 : 0.084;
    bodyLegsB.addLimbTube([0.086 * s, 0.86, 0], [0.094 * s, 0.45, 0.012], thighR, 0.052, `j_asi_a_${sd}`, `j_asi_b_${sd}`, 10);
    bodyLegsB.addLimbTube([0.094 * s, 0.45, 0.012], [0.094 * s, 0.14, 0.01], 0.052, 0.040, `j_asi_b_${sd}`, `j_asi_c_${sd}`, 10);
  }
  mdls.push(
    compileSingleSubmeshMdl(
      `${code}_b0001_body_dwn.mdl`,
      bodyLegsB.toSubmesh(`${code}_body_dwn`, 5, `Body · Pelvis & Legs [b0001_dwn]${modTag}`, bodyMat, 'body'),
      statureProp,
    ),
  );

  // 4d. Feet [b0001_sho]
  const bodyFeetB = new MeshBuilder();
  for (const s of [1, -1] as const) {
    const sd = s > 0 ? 'l' : 'r';
    bodyFeetB.addLimbTube([0.094 * s, 0.14, 0.008], [0.094 * s, 0.04, 0.018], 0.040, 0.036, `j_asi_b_${sd}`, `j_asi_c_${sd}`, 10);
    bodyFeetB.addLimbTube([0.094 * s, 0.05, -0.015], [0.094 * s, 0.025, 0.105], 0.036, 0.028, `j_asi_c_${sd}`, `j_asi_c_${sd}`, 10);
  }
  mdls.push(
    compileSingleSubmeshMdl(
      `${code}_b0001_body_sho.mdl`,
      bodyFeetB.toSubmesh(`${code}_body_sho`, 6, `Body · Feet [b0001_sho]${modTag}`, bodyMat, 'body'),
      statureProp,
    ),
  );

  // 5. Clothing / Smallclothes (e0000 when body mod or bone injection active, or Glamourer ItemId overrides)
  const smallclothesColor: [number, number, number] = [232, 232, 236];
  const smallclothesTrim: [number, number, number] = [184, 190, 202];

  const resolveSlotGear = (
    slot: 'top' | 'gloves' | 'bottoms' | 'shoes' | 'head',
    defaultRgb: [number, number, number],
  ): {isSmallclothes: boolean; itemId: number; rgb: [number, number, number]; tag: string} => {
    const glamSlot = glam?.applyEquipment ? glam.equippedSlots[slot] : undefined;
    if (glamSlot && glamSlot.apply) {
      if (glamSlot.itemId > 0) {
        return {
          isSmallclothes: false,
          itemId: glamSlot.itemId,
          rgb: glamSlot.tintRgb ?? defaultRgb,
          tag: `Glamourer ID ${glamSlot.itemId}`,
        };
      }
      return {
        isSmallclothes: true,
        itemId: 0,
        rgb: smallclothesColor,
        tag: `Smallclothes [e0000]`,
      };
    }
    if (forceSmallclothes) {
      return {
        isSmallclothes: true,
        itemId: 0,
        rgb: smallclothesColor,
        tag: `Smallclothes [e0000]`,
      };
    }
    return {isSmallclothes: false, itemId: 1, rgb: defaultRgb, tag: boss.name};
  };

  const headGear = resolveSlotGear('head', pal.headgear);
  if (headGear.itemId > 0 && (pal.hasCrown || (glam?.applyEquipment && glam.equippedSlots.head?.itemId))) {
    const metMat = `mt_${code}_glam_met.mtrl`;
    textures.set(metMat, createProceduralFabricTexture(headGear.rgb, pal.topAccent, 'metal'));
    const metB = new MeshBuilder();
    metB.addLathe(
      [
        {y: 1.655, rx: 0.092, rz: 0.094, cz: 0.002, bone: 'j_kao'},
        {y: 1.725, rx: 0.104, rz: 0.102, cz: 0.004, bone: 'j_kao'},
        {y: 1.765, rx: 0.062, rz: 0.062, cz: 0.004, bone: 'j_kao'},
      ],
      14,
    );
    mdls.push(
      compileSingleSubmeshMdl(
        `${code}_e${String(headGear.itemId).padStart(4, '0')}_met.mdl`,
        metB.toSubmesh(`${code}_glam_met`, 2, `${headGear.tag} Headgear`, metMat, 'head'),
        statureProp,
      ),
    );
  }

  const topGear = resolveSlotGear('top', pal.top);
  const glvGear = resolveSlotGear('gloves', pal.gloves);
  const dwnGear = resolveSlotGear('bottoms', pal.bottoms);
  const shoGear = resolveSlotGear('shoes', pal.shoes);

  const topBodiceMat = `mt_${code}_top_bodice.mtrl`;
  const topSleeveMat = `mt_${code}_top_sleeves.mtrl`;
  const topCollarMat = `mt_${code}_top_collar.mtrl`;
  const glvMat = `mt_${code}_glv.mtrl`;
  const dwnMat = `mt_${code}_dwn.mtrl`;
  const shoMat = `mt_${code}_sho.mtrl`;
  textures.set(topBodiceMat, createProceduralFabricTexture(topGear.rgb, topGear.isSmallclothes ? smallclothesTrim : pal.topAccent, 'cloth'));
  textures.set(topSleeveMat, createProceduralFabricTexture(topGear.rgb, topGear.isSmallclothes ? smallclothesTrim : pal.topAccent, 'cloth'));
  textures.set(topCollarMat, createProceduralFabricTexture(topGear.isSmallclothes ? smallclothesTrim : pal.topAccent, topGear.rgb, 'metal'));
  textures.set(glvMat, createProceduralFabricTexture(glvGear.rgb, glvGear.isSmallclothes ? smallclothesTrim : pal.topAccent, 'cloth'));
  textures.set(dwnMat, createProceduralFabricTexture(dwnGear.rgb, dwnGear.isSmallclothes ? smallclothesTrim : pal.topAccent, 'cloth'));
  textures.set(shoMat, createProceduralFabricTexture(shoGear.rgb, shoGear.isSmallclothes ? smallclothesTrim : pal.topAccent, 'cloth'));

  if (topGear.isSmallclothes) {
    // 5a-smallclothes: Fitted e0000 undershirt torso band + straps
    const scTopB = new MeshBuilder();
    scTopB.addLathe(
      [
        {y: 1.03, rx: waistRx * 0.90, rz: 0.089, cz: 0, bone: 'j_sebo_a'},
        {y: 1.16, rx: 0.128, rz: 0.107, cz: 0.01, bone: 'j_sebo_b', bustBulge: bustMul * 0.56},
        {y: 1.26, rx: 0.141, rz: 0.117, cz: 0.02, bone: 'j_sebo_c', bustBulge: bustMul * 1.02},
        {y: 1.32, rx: 0.112, rz: 0.092, cz: 0.005, bone: 'j_sebo_c'},
      ],
      20,
    );
    mdls.push(
      compileSingleSubmeshMdl(
        `${code}_e0000_top.mdl`,
        scTopB.toSubmesh(`${code}_e0000_top`, 4, `Smallclothes Undershirt [e0000_top]`, topBodiceMat, 'top'),
        statureProp,
      ),
    );
  } else {
    // 5a. Top Part 1: Bodice & Waist
    const bodiceB = new MeshBuilder();
    bodiceB.addLathe(
      [
        {y: 0.93, rx: hipRx, rz: 0.118, cz: -0.01, bone: 'j_kosi'},
        {y: 1.04, rx: waistRx, rz: 0.094, cz: 0, bone: 'j_sebo_a'},
        {y: 1.16, rx: 0.134, rz: 0.112, cz: 0.01, bone: 'j_sebo_b', bustBulge: bustMul * 0.55},
        {y: 1.26, rx: 0.146, rz: 0.122, cz: 0.02, bone: 'j_sebo_c', bustBulge: bustMul},
        {y: 1.35, rx: 0.112, rz: 0.092, cz: 0, bone: 'j_sebo_c'},
      ],
      20,
    );
    mdls.push(
      compileSingleSubmeshMdl(
        `${code}_e0001_top_bodice.mdl`,
        bodiceB.toSubmesh(`${code}_top_bodice`, 4, `${topGear.tag} Bodice & Waist`, topBodiceMat, 'top'),
        statureProp,
      ),
    );

    // 5b. Top Part 2: Sleeves & Shoulders
    const sleeveB = new MeshBuilder();
    for (const s of [1, -1] as const) {
      const sd = s > 0 ? 'l' : 'r';
      sleeveB.addLimbTube([0.155 * s, 1.33, -0.01], [0.27 * s, 1.17, 0], 0.054, 0.046, `j_ude_a_${sd}`, `j_ude_b_${sd}`, 12);
    }
    mdls.push(
      compileSingleSubmeshMdl(
        `${code}_e0001_top_sleeves.mdl`,
        sleeveB.toSubmesh(`${code}_top_sleeves`, 5, `${topGear.tag} Sleeves & Shoulders`, topSleeveMat, 'top'),
        statureProp,
      ),
    );

    // 5c. Top Part 3: Collar & Mantle Trim
    const collarB = new MeshBuilder();
    collarB.addLathe(
      [
        {y: 1.335, rx: 0.118, rz: 0.096, cz: 0, bone: 'j_sebo_c'},
        {y: 1.385, rx: 0.082, rz: 0.072, cz: 0.005, bone: 'j_kubi'},
        {y: 1.43, rx: 0.056, rz: 0.056, cz: 0, bone: 'j_kubi'},
      ],
      16,
    );
    collarB.addLathe(
      [
        {y: 1.24, rx: 0.036, rz: 0.022, cz: 0.125, bone: 'j_sebo_c'},
        {y: 1.30, rx: 0.044, rz: 0.024, cz: 0.118, bone: 'j_sebo_c'},
        {y: 1.34, rx: 0.028, rz: 0.018, cz: 0.095, bone: 'j_sebo_c'},
      ],
      12,
    );
    mdls.push(
      compileSingleSubmeshMdl(
        `${code}_e0001_top_collar.mdl`,
        collarB.toSubmesh(`${code}_top_collar`, 6, `${topGear.tag} Collar & Trim`, topCollarMat, 'top'),
        statureProp,
      ),
    );
  }

  // Gloves / Smallclothes Wristwraps [e0000_glv]
  const glvB = new MeshBuilder();
  if (glvGear.isSmallclothes) {
    for (const s of [1, -1] as const) {
      const sd = s > 0 ? 'l' : 'r';
      glvB.addLimbTube([0.365 * s, 0.99, 0.022], [0.395 * s, 0.93, 0.030], 0.036, 0.032, `j_ude_b_${sd}`, `j_te_${sd}`, 10);
    }
    mdls.push(compileSingleSubmeshMdl(`${code}_e0000_glv.mdl`, glvB.toSubmesh(`${code}_e0000_glv`, 7, `Smallclothes Wristwraps [e0000_glv]`, glvMat, 'gloves'), statureProp));
  } else {
    for (const s of [1, -1] as const) {
      const sd = s > 0 ? 'l' : 'r';
      glvB.addLimbTube([0.27 * s, 1.17, 0], [0.415 * s, 0.91, 0.035], 0.046, 0.034, `j_ude_b_${sd}`, `j_te_${sd}`, 12);
    }
    mdls.push(compileSingleSubmeshMdl(`${code}_e0001_glv.mdl`, glvB.toSubmesh(`${code}_glv`, 7, `${glvGear.tag} Gloves`, glvMat, 'gloves'), statureProp));
  }

  // Bottoms / Smallclothes Shorts [e0000_dwn]
  const dwnB = new MeshBuilder();
  if (dwnGear.isSmallclothes) {
    dwnB.addLathe(
      [
        {y: 0.79, rx: hipRx * 0.89, rz: 0.110, cz: -0.01, bone: 'j_kosi'},
        {y: 0.93, rx: hipRx * 0.92, rz: 0.113, cz: -0.01, bone: 'j_kosi'},
      ],
      18,
    );
    for (const s of [1, -1] as const) {
      const sd = s > 0 ? 'l' : 'r';
      dwnB.addLimbTube([0.088 * s, 0.86, 0], [0.092 * s, 0.72, 0.006], 0.084, 0.074, `j_asi_a_${sd}`, `j_asi_a_${sd}`, 10);
    }
    mdls.push(compileSingleSubmeshMdl(`${code}_e0000_dwn.mdl`, dwnB.toSubmesh(`${code}_e0000_dwn`, 8, `Smallclothes Shorts [e0000_dwn]`, dwnMat, 'bottoms'), statureProp));
  } else if (pal.hasSkirt && dwnGear.itemId <= 1) {
    const flare = pal.robeLength === 'gown' ? 0.25 : 0.20;
    const hemY = pal.robeLength === 'gown' ? 0.30 : 0.44;
    dwnB.addLathe(
      [
        {y: hemY, rx: flare, rz: flare * 0.9, cz: -0.01, bone: 'j_kosi'},
        {y: (hemY + 0.92) * 0.5, rx: flare * 0.82, rz: flare * 0.76, cz: -0.01, bone: 'j_kosi'},
        {y: 0.92, rx: hipRx + 0.008, rz: 0.124, cz: -0.01, bone: 'j_kosi'},
      ],
      20,
    );
    mdls.push(compileSingleSubmeshMdl(`${code}_e0001_dwn.mdl`, dwnB.toSubmesh(`${code}_dwn`, 8, `${dwnGear.tag} Bottoms`, dwnMat, 'bottoms'), statureProp));
  } else {
    for (const s of [1, -1] as const) {
      const sd = s > 0 ? 'l' : 'r';
      dwnB.addLimbTube([0.088 * s, 0.88, 0], [0.096 * s, 0.32, 0.012], 0.084, 0.056, `j_asi_a_${sd}`, `j_asi_b_${sd}`, 12);
    }
    mdls.push(compileSingleSubmeshMdl(`${code}_e0001_dwn.mdl`, dwnB.toSubmesh(`${code}_dwn`, 8, `${dwnGear.tag} Bottoms`, dwnMat, 'bottoms'), statureProp));
  }

  // Shoes / Smallclothes Sandals [e0000_sho]
  const shoB = new MeshBuilder();
  if (shoGear.isSmallclothes) {
    for (const s of [1, -1] as const) {
      const sd = s > 0 ? 'l' : 'r';
      shoB.addLimbTube([0.094 * s, 0.048, -0.012], [0.094 * s, 0.022, 0.110], 0.039, 0.030, `j_asi_c_${sd}`, `j_asi_c_${sd}`, 10);
    }
    mdls.push(compileSingleSubmeshMdl(`${code}_e0000_sho.mdl`, shoB.toSubmesh(`${code}_e0000_sho`, 9, `Smallclothes Sandals [e0000_sho]`, shoMat, 'shoes'), statureProp));
  } else {
    for (const s of [1, -1] as const) {
      const sd = s > 0 ? 'l' : 'r';
      shoB.addLimbTube([0.096 * s, 0.30, 0.008], [0.096 * s, 0.05, 0.02], 0.056, 0.048, `j_asi_b_${sd}`, `j_asi_c_${sd}`, 12);
      shoB.addLimbTube([0.096 * s, 0.06, -0.02], [0.096 * s, 0.03, 0.12], 0.046, 0.038, `j_asi_c_${sd}`, `j_asi_c_${sd}`, 10);
    }
    mdls.push(compileSingleSubmeshMdl(`${code}_e0001_sho.mdl`, shoB.toSubmesh(`${code}_sho`, 9, `${shoGear.tag} Shoes`, shoMat, 'shoes'), statureProp));
  }

  // 6. Accessories: Wings / Halo / Mantle / Serpentine Tail _etc.mdl
  if (pal.hasWings || pal.hasHalo || pal.hasMantle || pal.hasTail) {
    const etcMat = `mt_${code}_etc.mtrl`;
    textures.set(etcMat, createProceduralFabricTexture(pal.accessories, pal.topAccent, 'wing'));
    const etcB = new MeshBuilder();
    if (pal.hasWings) {
      etcB.addWingPanel([0.12, 1.32, -0.10], 0.42, 0.38, -0.16, 1, 'j_sebo_c', 'j_ex_wing_b_l');
      etcB.addWingPanel([-0.12, 1.32, -0.10], 0.42, 0.38, -0.16, -1, 'j_sebo_c', 'j_ex_wing_b_r');
    }
    if (pal.hasHalo) {
      etcB.addLathe(
        [
          {y: 1.54, rx: 0.24, rz: 0.028, cz: -0.20, bone: 'j_ex_halo_root'},
          {y: 1.72, rx: 0.28, rz: 0.028, cz: -0.20, bone: 'j_ex_halo_root'},
          {y: 1.88, rx: 0.22, rz: 0.024, cz: -0.20, bone: 'j_ex_halo_root'},
        ],
        16,
      );
    }
    if (pal.hasMantle) {
      etcB.addWingPanel([0.09, 1.34, -0.10], 0.22, 0.52, -0.10, 1, 'j_sebo_c', 'j_kosi');
      etcB.addWingPanel([-0.09, 1.34, -0.10], 0.22, 0.52, -0.10, -1, 'j_sebo_c', 'j_kosi');
    }
    if (pal.hasTail) {
      etcB.addLimbTube([0, 0.80, -0.06], [0, 0.42, -0.16], 0.11, 0.075, 'j_kosi', 'j_sippo_b', 12);
      etcB.addLimbTube([0, 0.42, -0.16], [0.16, 0.12, -0.12], 0.075, 0.032, 'j_sippo_b', 'j_sippo_c', 12);
    }
    mdls.push(compileSingleSubmeshMdl(`${code}_e0001_etc.mdl`, etcB.toSubmesh(`${code}_etc`, 10, `${boss.name} Accessories`, etcMat, 'accessories'), statureProp));
  }

  if (packCache.size >= 32) {
    const oldestKey = packCache.keys().next().value;
    if (oldestKey !== undefined) {
      const oldPack = packCache.get(oldestKey);
      oldPack?.textures.forEach((tex) => tex.dispose());
      packCache.delete(oldestKey);
    }
  }
  const pack = {mdls, textures};
  packCache.set(cacheKey, pack);
  return pack;
}
