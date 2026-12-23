import JSZip from 'jszip';
import {BODY_MOD_PACKS} from '../data/ffxivSkeletons';
import type {
  BodyModProportionId,
  BoneCategory,
  BoneInjectionRule,
  ImportedMdlAsset,
  ImportedModBundle,
  ImportedMtrlAsset,
  ImportedSkinTexture,
  NativeBoneNode,
  PluginSourceFile,
  Vec3,
} from '../types/boneforge';

const BONE_NAME_PATTERN = /^(j_|iv_|n_|mh_|oh_|e\d{4}_)[a-zA-Z0-9_]{2,48}$/;

export interface ParsedImportResult {
  success: boolean;
  sourceLabel: string;
  summary: string;
  rules: BoneInjectionRule[];
  detectedPresetId?: BodyModProportionId;
  extractedSkinTex?: ImportedSkinTexture | null;
  importedAssets?: ImportedModBundle | null;
}

export function extractTexPathsFromMtrlBytes(bytes: Uint8Array): string[] {
  const text = new TextDecoder('latin1').decode(bytes);
  const matches = text.match(/[a-zA-Z0-9_./-]+\.tex/gi);
  if (!matches) return [];
  const unique = new Set<string>();
  for (const m of matches) {
    const clean = m.replace(/^[^a-zA-Z0-9_]+/, '').replace(/\\/g, '/').toLowerCase();
    if (clean.endsWith('.tex') && clean.length >= 6) {
      unique.add(clean);
    }
  }
  return Array.from(unique);
}

export function extractPenumbraFileMapFromJson(text: string): Map<string, string[]> {
  const archiveToGame = new Map<string, string[]>();
  try {
    const root = JSON.parse(text) as unknown;
    const walk = (node: unknown) => {
      if (!node || typeof node !== 'object') return;
      if (Array.isArray(node)) {
        for (const item of node) walk(item);
        return;
      }
      const obj = node as Record<string, unknown>;
      for (const [k, v] of Object.entries(obj)) {
        if (k === 'Files' && v && typeof v === 'object' && !Array.isArray(v)) {
          for (const [gamePath, relVal] of Object.entries(v as Record<string, unknown>)) {
            if (typeof relVal === 'string') {
              const normRel = relVal.replace(/\\/g, '/').replace(/^\.\//, '').toLowerCase();
              const normGame = gamePath.replace(/\\/g, '/').toLowerCase();
              const list = archiveToGame.get(normRel) ?? [];
              if (!list.includes(normGame)) list.push(normGame);
              archiveToGame.set(normRel, list);
            }
          }
        } else {
          walk(v);
        }
      }
    };
    walk(root);
  } catch {
    // Ignore malformed optional metadata JSON
  }
  return archiveToGame;
}

export function createRuleId(): string {
  return typeof crypto !== 'undefined' && 'randomUUID' in crypto
    ? crypto.randomUUID()
    : `rule_${Math.random().toString(36).slice(2, 10)}`;
}

export function inferBoneMetadata(boneName: string, sourceMod: string): BoneInjectionRule {
  const lower = boneName.toLowerCase();
  let parent = 'j_sebo_c';
  let fallbacks = ['j_sebo_b', 'n_hara', 'n_root'];
  let category: BoneCategory = 'Torso';
  let offset: Vec3 = {x: 0, y: 0, z: 0};
  let partialSlot = 0;

  if (lower.includes('mune') || lower.includes('chichi') || lower.includes('pectoral')) {
    category = 'Chest';
    parent = 'j_sebo_c';
    fallbacks = ['j_sebo_b', 'n_hara', 'n_root'];
    const sign = lower.endsWith('_r') ? -1 : 1;
    offset = {x: 0.085 * sign, y: 0.045, z: 0.115};
  } else if (
    lower.includes('siri') ||
    lower.includes('shiri') ||
    lower.includes('hip') ||
    lower.includes('koumon') ||
    lower.includes('omanko') ||
    lower.includes('ochinko') ||
    lower.includes('kintama') ||
    lower.includes('kuritorisu')
  ) {
    category = 'Pelvis & Glutes';
    parent = 'j_kosi';
    fallbacks = ['n_hara', 'n_root'];
    const sign = lower.endsWith('_r') ? -1 : lower.endsWith('_l') ? 1 : 0;
    offset = {x: 0.082 * sign, y: -0.045, z: -0.065};
  } else if (lower.includes('futo') || lower.includes('thigh')) {
    category = 'Limbs';
    const side = lower.endsWith('_r') ? 'r' : 'l';
    parent = `j_asi_a_${side}`;
    fallbacks = ['j_kosi', 'n_root'];
    offset = {x: side === 'r' ? -0.015 : 0.015, y: -0.15, z: 0.01};
  } else if (lower.includes('calf') || lower.includes('asi_b')) {
    category = 'Limbs';
    const side = lower.endsWith('_r') ? 'r' : 'l';
    parent = `j_asi_b_${side}`;
    fallbacks = [`j_asi_a_${side}`, 'j_kosi'];
    offset = {x: 0, y: -0.16, z: -0.02};
  } else if (lower.includes('bicep') || lower.includes('nitoukin') || lower.includes('forearm') || lower.includes('ude')) {
    category = 'Limbs';
    const side = lower.endsWith('_r') ? 'r' : 'l';
    parent = lower.includes('forearm') ? `j_ude_b_${side}` : `j_ude_a_${side}`;
    fallbacks = [`j_ude_a_${side}`, 'j_sebo_c'];
    offset = {x: 0, y: -0.11, z: 0};
  } else if (lower.includes('kao') || lower.includes('mimi') || lower.includes('ago') || lower.includes('kuchi')) {
    category = 'Head & Face';
    parent = 'j_kao';
    fallbacks = ['j_kubi', 'j_sebo_c'];
    partialSlot = 1;
  } else if (lower.includes('wing') || lower.includes('tail') || lower.includes('sippo') || lower.includes('halo')) {
    category = 'Appendages';
    parent = lower.includes('tail') || lower.includes('sippo') ? 'j_kosi' : 'j_sebo_c';
    fallbacks = ['j_sebo_b', 'n_hara', 'n_root'];
  } else if (lower.includes('hara') || lower.includes('waist') || lower.includes('abs') || lower.includes('rib')) {
    category = 'Torso';
    parent = lower.includes('rib') ? 'j_sebo_b' : 'j_sebo_a';
    fallbacks = ['j_sebo_b', 'n_hara', 'j_kosi'];
    offset = {x: lower.endsWith('_r') ? -0.07 : lower.endsWith('_l') ? 0.07 : 0, y: 0.02, z: 0.075};
  }

  return {
    id: createRuleId(),
    boneName,
    sourceMod,
    category,
    parentBoneName: parent,
    fallbackParents: fallbacks,
    partialSkeletonIndex: partialSlot,
    referenceTranslation: offset,
    referenceRotationDeg: {x: 0, y: 0, z: 0},
    referenceScale: {x: 1, y: 1, z: 1},
    liveTranslation: {x: 0, y: 0, z: 0},
    liveRotationDeg: {x: 0, y: 0, z: 0},
    liveScale: {x: 1, y: 1, z: 1},
    propagateToChildren: true,
    syncMove: true,
    syncRotate: true,
    syncScale: true,
    syncWithCustomizePlus: true,
    proxyNativeBones: [],
    proxyWeight: 0.65,
    enabled: true,
  };
}

function inferSourceTag(names: string[], label: string): string {
  const lower = label.toLowerCase();
  if (lower.includes('bibo')) return 'Bibo+';
  if (lower.includes('yas')) return 'YAS';
  if (lower.includes('tbse')) return 'TBSE';
  if (lower.includes('gen3')) return 'Gen3';
  if (names.some((n) => n.startsWith('iv_c_'))) return 'YAS';
  if (names.some((n) => n.includes('chichi') || n.includes('oshiri'))) return 'Bibo+';
  if (names.some((n) => n.startsWith('iv_'))) return 'IVCS';
  return 'Imported Mod';
}

function inferPresetId(label: string, names: string[]): BodyModProportionId {
  const lower = label.toLowerCase();
  if (lower.includes('yas') || names.some((n) => n.startsWith('iv_c_'))) return 'yas_skeleton';
  if (lower.includes('tbse') || names.some((n) => n.includes('pectoral'))) return 'tbse';
  if (lower.includes('ivcs') || names.some((n) => n.includes('nitoukin'))) return 'ivcs2';
  if (lower.includes('gen3')) return 'gen3';
  return 'bibo_plus';
}

function scoreSkinTexCandidate(entryPath: string): number {
  const lower = entryPath.toLowerCase().replace(/\\/g, '/');
  if (!lower.endsWith('.tex')) return -1;
  if (/_(n|m|s|id|mask|normal|multi)\b|_n\.tex|_m\.tex|_s\.tex/i.test(lower)) return -1;
  if (
    /(_top|_glv|_dwn|_sho|_met|_ear|_nek|_wrs|_rir|_ril|_fac|_hir|_etc|equipment\/|\/hair\/|\/face\/|\/eye|weapon\/)/i.test(
      lower,
    ) &&
    !lower.includes('b0001')
  ) {
    return -1;
  }
  let score = 0;
  if (lower.includes('skin') || lower.includes('body') || lower.includes('b0001')) score += 12;
  if (lower.includes('bibo') || lower.includes('gen3') || lower.includes('yas') || lower.includes('tbse')) score += 10;
  if (score >= 10 && (lower.includes('_d.tex') || lower.includes('_base'))) score += 4;
  return score >= 10 ? score : -1;
}

export interface ExtractedTtmp2Asset {
  fullPath: string;
  bytes: Uint8Array;
}

async function decompressRawDeflate(compressed: Uint8Array): Promise<Uint8Array> {
  const copy = new Uint8Array(compressed.byteLength);
  copy.set(compressed);
  const ds = new DecompressionStream('deflate-raw');
  const writer = ds.writable.getWriter();
  void writer.write(copy).then(() => writer.close());
  const ab = await new Response(ds.readable).arrayBuffer();
  return new Uint8Array(ab);
}

async function appendSqPackBlock(
  entry: Uint8Array,
  absPos: number,
  chunks: Uint8Array[],
): Promise<number> {
  if (absPos < 0 || absPos + 16 > entry.length) return 0;
  const dv = new DataView(entry.buffer, entry.byteOffset + absPos, Math.min(16, entry.length - absPos));
  const blkHdrSize = dv.getInt32(0, true);
  const compLen = dv.getInt32(8, true);
  const rawLen = dv.getInt32(12, true);
  if (blkHdrSize < 16 || rawLen <= 0 || rawLen > 1_048_576 || absPos + blkHdrSize >= entry.length) {
    return 0;
  }
  if (compLen === 32000) {
    const end = Math.min(entry.length, absPos + blkHdrSize + rawLen);
    const slice = entry.subarray(absPos + blkHdrSize, end);
    chunks.push(slice);
    return slice.length;
  }
  const compEnd = Math.min(entry.length, absPos + blkHdrSize + Math.max(0, compLen));
  const raw = await decompressRawDeflate(entry.subarray(absPos + blkHdrSize, compEnd));
  chunks.push(raw);
  return raw.length;
}

async function decompressSqPackEntry(entry: Uint8Array): Promise<Uint8Array | null> {
  if (entry.length < 24) return null;
  const dv = new DataView(entry.buffer, entry.byteOffset, entry.byteLength);
  const headerSize = dv.getInt32(0, true);
  const fileType = dv.getInt32(4, true);
  const rawFileSize = dv.getInt32(8, true);
  if (headerSize < 24 || headerSize > entry.length || rawFileSize <= 0 || rawFileSize > 128_000_000) {
    return null;
  }

  const concatChunks = (chunks: Uint8Array[], prefix?: Uint8Array): Uint8Array => {
    let total = prefix ? prefix.length : 0;
    for (const c of chunks) total += c.length;
    const out = new Uint8Array(total);
    let pos = 0;
    if (prefix) {
      out.set(prefix, 0);
      pos += prefix.length;
    }
    for (const c of chunks) {
      out.set(c, pos);
      pos += c.length;
    }
    return out;
  };

  if (fileType === 2) {
    const blockCount = dv.getInt32(20, true);
    if (blockCount <= 0 || 24 + blockCount * 8 > headerSize) return null;
    const chunks: Uint8Array[] = [];
    for (let i = 0; i < blockCount; i++) {
      const relOff = dv.getUint32(24 + i * 8, true);
      await appendSqPackBlock(entry, headerSize + relOff, chunks);
    }
    const out = concatChunks(chunks);
    return out.length > 0 ? out : null;
  }

  if (fileType === 4) {
    const mipCount = dv.getInt32(20, true);
    if (mipCount <= 0 || mipCount > 14 || 24 + mipCount * 20 > headerSize || headerSize + 80 > entry.length) {
      return null;
    }
    const texHdr = new Uint8Array(entry.subarray(headerSize, headerSize + 80));
    const texDv = new DataView(texHdr.buffer);
    const chunks: Uint8Array[] = [];
    let outPos = 80;
    const blockSizesStart = 24 + mipCount * 20;

    for (let m = 0; m < mipCount; m++) {
      const mipOff = 24 + m * 20;
      const compOffset = dv.getUint32(mipOff, true);
      const blkStart = dv.getUint32(mipOff + 12, true);
      const blkCnt = dv.getUint32(mipOff + 16, true);
      texDv.setUint32(0x1c + m * 4, outPos, true);

      let curBlockPos = headerSize + compOffset;
      for (let b = 0; b < blkCnt; b++) {
        outPos += await appendSqPackBlock(entry, curBlockPos, chunks);
        const sizeIdx = blockSizesStart + (blkStart + b) * 2;
        if (sizeIdx + 2 > headerSize) break;
        const blkStep = dv.getUint16(sizeIdx, true);
        if (blkStep === 0) break;
        curBlockPos += blkStep;
      }
    }
    const out = concatChunks(chunks, texHdr);
    return out.length > 80 ? out : null;
  }

  if (fileType === 3 && headerSize >= 0xd0) {
    const mdlHdr = new Uint8Array(68);
    const mdlDv = new DataView(mdlHdr.buffer);
    mdlDv.setUint32(0, dv.getUint32(0x14, true), true);
    mdlDv.setUint32(4, dv.getUint32(0x18, true), true);
    mdlDv.setUint32(8, dv.getUint32(0x1c, true), true);
    mdlDv.setUint16(12, dv.getUint16(0xc8, true), true);
    mdlDv.setUint16(14, dv.getUint16(0xca, true), true);
    mdlHdr[64] = entry[0xcc];
    mdlHdr[65] = entry[0xcd];
    mdlHdr[66] = entry[0xce];
    mdlHdr[67] = entry[0xcf];

    for (let lod = 0; lod < 3; lod++) {
      mdlDv.setUint32(40 + lod * 4, dv.getUint32(0x20 + lod * 4, true), true);
      mdlDv.setUint32(52 + lod * 4, dv.getUint32(0x38 + lod * 4, true), true);
    }

    const chunks: Uint8Array[] = [];
    let outPos = 68;
    for (let chunk = 0; chunk < 11; chunk++) {
      if (chunk >= 2 && chunk <= 4) mdlDv.setUint32(16 + (chunk - 2) * 4, outPos, true);
      else if (chunk >= 8 && chunk <= 10) mdlDv.setUint32(28 + (chunk - 8) * 4, outPos, true);

      const compChunkOff = dv.getUint32(0x70 + chunk * 4, true);
      const blkStart = dv.getUint16(0x9c + chunk * 2, true);
      const blkCnt = dv.getUint16(0xb2 + chunk * 2, true);
      let curPos = headerSize + compChunkOff;
      for (let b = 0; b < blkCnt; b++) {
        outPos += await appendSqPackBlock(entry, curPos, chunks);
        const sizeIdx = 0xd0 + (blkStart + b) * 2;
        if (sizeIdx + 2 > headerSize) break;
        const blkStep = dv.getUint16(sizeIdx, true);
        if (blkStep === 0) break;
        curPos += blkStep;
      }
    }
    const out = concatChunks(chunks, mdlHdr);
    return out.length > 68 ? out : null;
  }

  return null;
}

export async function extractTtmp2Entries(zip: JSZip): Promise<ExtractedTtmp2Asset[]> {
  let mplEntry: JSZip.JSZipObject | null = null;
  let mpdEntry: JSZip.JSZipObject | null = null;
  for (const [entryPath, entry] of Object.entries(zip.files)) {
    if (entry.dir) continue;
    const base = entryPath.replace(/\\/g, '/').split('/').pop()?.toLowerCase() ?? '';
    if (base === 'ttmpl.mpl') mplEntry = entry;
    else if (base === 'ttmpd.mpd') mpdEntry = entry;
  }
  if (!mplEntry || !mpdEntry) return [];

  const mplRaw = (await mplEntry.async('string')).replace(/^\uFEFF/, '');
  const specs: {fullPath: string; offset: number; size: number}[] = [];
  const collectObj = (node: unknown) => {
    if (!node || typeof node !== 'object') return;
    if (Array.isArray(node)) {
      for (const item of node) collectObj(item);
      return;
    }
    const obj = node as Record<string, unknown>;
    if (typeof obj.FullPath === 'string' && typeof obj.ModOffset === 'number' && typeof obj.ModSize === 'number') {
      const fp = obj.FullPath.replace(/\\/g, '/').replace(/^\/+/, '');
      if (fp && obj.ModOffset >= 0 && obj.ModSize > 24) {
        specs.push({fullPath: fp, offset: obj.ModOffset, size: obj.ModSize});
      }
    }
    if (Array.isArray(obj.SimpleModsList)) collectObj(obj.SimpleModsList);
    if (Array.isArray(obj.ModPackPages)) collectObj(obj.ModPackPages);
    if (Array.isArray(obj.ModGroups)) collectObj(obj.ModGroups);
    if (Array.isArray(obj.OptionList)) collectObj(obj.OptionList);
    if (Array.isArray(obj.ModsJsons)) collectObj(obj.ModsJsons);
  };

  try {
    collectObj(JSON.parse(mplRaw));
  } catch {
    for (const line of mplRaw.split(/\r?\n/)) {
      const t = line.trim();
      if (!t.startsWith('{')) continue;
      try {
        collectObj(JSON.parse(t));
      } catch {
        // ignore malformed NDJSON line
      }
    }
  }
  if (specs.length === 0) return [];

  const mpdBytes = await mpdEntry.async('uint8array');
  const seen = new Set<string>();
  const results: ExtractedTtmp2Asset[] = [];

  for (const spec of specs) {
    const key = spec.fullPath.toLowerCase();
    if (seen.has(key)) continue;
    seen.add(key);
    if (spec.offset + 24 > mpdBytes.length) continue;
    const end = Math.min(mpdBytes.length, spec.offset + spec.size);
    const decoded = await decompressSqPackEntry(mpdBytes.subarray(spec.offset, end));
    if (decoded && decoded.length > 0) {
      results.push({fullPath: spec.fullPath, bytes: decoded});
    }
  }
  return results;
}

export function extractBoneNamesFromSklbBytes(bytes: Uint8Array): string[] {
  const found = new Set<string>();
  let current = '';

  for (let i = 0; i < bytes.length; i++) {
    const b = bytes[i];
    const isAsciiIdent =
      (b >= 0x30 && b <= 0x39) ||
      (b >= 0x41 && b <= 0x5a) ||
      (b >= 0x61 && b <= 0x7a) ||
      b === 0x5f;

    if (isAsciiIdent) {
      current += String.fromCharCode(b);
    } else {
      if (current.length >= 4 && BONE_NAME_PATTERN.test(current)) {
        found.add(current);
      }
      current = '';
    }
  }
  if (current.length >= 4 && BONE_NAME_PATTERN.test(current)) {
    found.add(current);
  }
  return Array.from(found);
}

export function parseJsonBones(text: string, label: string): ParsedImportResult {
  try {
    const parsed = JSON.parse(text) as Record<string, unknown>;
    const rules: BoneInjectionRule[] = [];

    if (Array.isArray(parsed.Rules)) {
      for (const item of parsed.Rules) {
        const rec = item as Partial<BoneInjectionRule> & {
          BoneName?: string;
          ParentBoneName?: string;
          SyncMove?: boolean;
          SyncRotate?: boolean;
          SyncScale?: boolean;
        };
        if (!rec.boneName && !rec.BoneName) continue;
        const name = rec.boneName || rec.BoneName!;
        const base = inferBoneMetadata(name, rec.sourceMod || `JSON (${label})`);
        rules.push({
          ...base,
          parentBoneName: rec.parentBoneName || rec.ParentBoneName || base.parentBoneName,
          syncMove: rec.syncMove ?? rec.SyncMove ?? true,
          syncRotate: rec.syncRotate ?? rec.SyncRotate ?? true,
          syncScale: rec.syncScale ?? rec.SyncScale ?? true,
        });
      }
    } else if (parsed.Bones && typeof parsed.Bones === 'object' && !Array.isArray(parsed.Bones)) {
      const bonesObj = parsed.Bones as Record<string, Record<string, {X?: number; Y?: number; Z?: number}>>;
      for (const [boneName, val] of Object.entries(bonesObj)) {
        const rule = inferBoneMetadata(boneName, `CustomizePlus (${label})`);
        if (val?.Translation) {
          rule.liveTranslation = {
            x: Number(val.Translation.X ?? 0),
            y: Number(val.Translation.Y ?? 0),
            z: Number(val.Translation.Z ?? 0),
          };
        }
        if (val?.Rotation) {
          rule.liveRotationDeg = {
            x: Number(val.Rotation.X ?? 0),
            y: Number(val.Rotation.Y ?? 0),
            z: Number(val.Rotation.Z ?? 0),
          };
        }
        if (val?.Scaling) {
          rule.liveScale = {
            x: Number(val.Scaling.X ?? 1),
            y: Number(val.Scaling.Y ?? 1),
            z: Number(val.Scaling.Z ?? 1),
          };
        }
        rules.push(rule);
      }
    } else {
      for (const key of Object.keys(parsed)) {
        if (BONE_NAME_PATTERN.test(key)) {
          rules.push(inferBoneMetadata(key, `Pose JSON (${label})`));
        }
      }
    }

    return rules.length > 0
      ? {success: true, sourceLabel: label, summary: `Imported ${rules.length} bones from ${label}.`, rules}
      : {success: false, sourceLabel: label, summary: 'No recognizable BoneForge or CustomizePlus bone entries found in JSON.', rules: []};
  } catch (err) {
    return {
      success: false,
      sourceLabel: label,
      summary: `Invalid JSON: ${err instanceof Error ? err.message : 'parse error'}`,
      rules: [],
    };
  }
}

export function parsePlainTextBoneList(text: string, label: string): ParsedImportResult {
  const tokens = text
    .split(/[\r\n,;\t ]+/)
    .map((s) => s.trim())
    .filter((s) => BONE_NAME_PATTERN.test(s));

  const unique = Array.from(new Set(tokens));
  if (unique.length === 0) {
    return {
      success: false,
      sourceLabel: label,
      summary: 'No valid FFXIV bone identifiers (e.g. j_mune_l, iv_c_rib_l, iv_oshiri_l) detected.',
      rules: [],
    };
  }

  const tag = inferSourceTag(unique, label);
  const rules = unique.map((n) => inferBoneMetadata(n, tag));
  return {
    success: true,
    sourceLabel: label,
    summary: `Parsed ${rules.length} bones (${tag}) from ${label}.`,
    rules,
    detectedPresetId: inferPresetId(label, unique),
  };
}

export async function parseUploadedModFile(file: File): Promise<ParsedImportResult> {
  const lower = file.name.toLowerCase();

  if (lower.endsWith('.json')) {
    const text = await file.text();
    return parseJsonBones(text, file.name);
  }

  if (lower.endsWith('.sklb')) {
    const buf = new Uint8Array(await file.arrayBuffer());
    const names = extractBoneNamesFromSklbBytes(buf);
    if (names.length === 0) {
      return {
        success: false,
        sourceLabel: file.name,
        summary: 'No Havok ASCII bone names found inside .sklb binary.',
        rules: [],
      };
    }
    const tag = inferSourceTag(names, file.name);
    return {
      success: true,
      sourceLabel: file.name,
      summary: `Extracted ${names.length} bones (${tag}) from ${file.name}.`,
      rules: names.map((n) => inferBoneMetadata(n, tag)),
      detectedPresetId: inferPresetId(file.name, names),
    };
  }

  if (lower.endsWith('.mdl')) {
    const bytes = new Uint8Array(await file.arrayBuffer());
    const names = extractBoneNamesFromSklbBytes(bytes);
    const presetId = inferPresetId(file.name, names);
    const tag = inferSourceTag(names, file.name);
    let rules = names.map((n) => inferBoneMetadata(n, tag));
    if (rules.length === 0) {
      const pack = BODY_MOD_PACKS.find((p) => p.id === presetId) ?? BODY_MOD_PACKS[0];
      rules = pack.bones.map((b) => ({...b, id: createRuleId()}));
    }
    return {
      success: true,
      sourceLabel: file.name,
      summary: `Imported body/gear mesh ${file.name} (${rules.length} bones) for live viewer replacement.`,
      rules,
      detectedPresetId: presetId,
      importedAssets: {
        mdls: [{fileName: file.name, gamePath: file.name, bytes}],
        textures: [],
        mtrls: [],
      },
    };
  }

  if (lower.endsWith('.tex')) {
    const bytes = new Uint8Array(await file.arrayBuffer());
    const presetId = inferPresetId(file.name, []);
    const pack = BODY_MOD_PACKS.find((p) => p.id === presetId) ?? BODY_MOD_PACKS[0];
    const rules = pack.bones.map((b) => ({...b, id: createRuleId()}));
    const texAsset: ImportedSkinTexture = {name: file.name, bytes};
    const isSkin = scoreSkinTexCandidate(file.name) >= 10;
    return {
      success: true,
      sourceLabel: file.name,
      summary: isSkin
        ? `Imported skin texture ${file.name} and paired ${pack.shortName} body bones.`
        : `Imported texture ${file.name} for matching gear/part slots.`,
      rules,
      detectedPresetId: presetId,
      extractedSkinTex: isSkin ? texAsset : null,
      importedAssets: {
        mdls: [],
        textures: [texAsset],
        mtrls: [],
      },
    };
  }

  if (lower.endsWith('.mtrl')) {
    const bytes = new Uint8Array(await file.arrayBuffer());
    const texPaths = extractTexPathsFromMtrlBytes(bytes);
    const presetId = inferPresetId(file.name, []);
    const pack = BODY_MOD_PACKS.find((p) => p.id === presetId) ?? BODY_MOD_PACKS[0];
    const rules = pack.bones.map((b) => ({...b, id: createRuleId()}));
    return {
      success: true,
      sourceLabel: file.name,
      summary: `Imported material ${file.name} (${texPaths.length} .tex links).`,
      rules,
      detectedPresetId: presetId,
      importedAssets: {
        mdls: [],
        textures: [],
        mtrls: [{fileName: file.name, gamePath: file.name, bytes, texPaths}],
      },
    };
  }

  if (lower.endsWith('.pmp') || lower.endsWith('.ttmp2') || lower.endsWith('.zip')) {
    try {
      const zip = await JSZip.loadAsync(await file.arrayBuffer());
      const byBoneName = new Map<string, BoneInjectionRule>();
      const penumbraFileMap = new Map<string, string[]>();
      const mdls: ImportedMdlAsset[] = [];
      const textures: ImportedSkinTexture[] = [];
      const mtrls: ImportedMtrlAsset[] = [];
      let entryCount = 0;
      const bestTex: {score: number; candidate: ImportedSkinTexture | null} = {
        score: 9,
        candidate: null,
      };

      // Pass 1: Read JSON configs (BoneForge/CustomizePlus rules + Penumbra Files map)
      for (const [entryPath, entry] of Object.entries(zip.files)) {
        if (entry.dir) continue;
        if (entryPath.toLowerCase().endsWith('.json')) {
          const text = await entry.async('string');
          const res = parseJsonBones(text, entryPath);
          if (res.success) {
            entryCount++;
            for (const r of res.rules) {
              if (!byBoneName.has(r.boneName)) {
                byBoneName.set(r.boneName, r);
              }
            }
          }
          const mapFromJson = extractPenumbraFileMapFromJson(text);
          for (const [relPath, gamePaths] of mapFromJson.entries()) {
            const existing = penumbraFileMap.get(relPath) ?? [];
            for (const gp of gamePaths) {
              if (!existing.includes(gp)) existing.push(gp);
            }
            penumbraFileMap.set(relPath, existing);
          }
        }
      }

      const ingestAssetBytes = (
        entryPath: string,
        data: Uint8Array,
        mappedGamePaths: string[],
      ) => {
        const normRel = entryPath.replace(/\\/g, '/').replace(/^\.\//, '').toLowerCase();
        const primaryGamePath = mappedGamePaths[0] ?? entryPath;

        if (normRel.endsWith('.sklb')) {
          const names = extractBoneNamesFromSklbBytes(data);
          if (names.length > 0) {
            entryCount++;
            const tag = inferSourceTag(names, `${file.name}/${entryPath}`);
            for (const name of names) {
              if (!byBoneName.has(name)) {
                byBoneName.set(name, inferBoneMetadata(name, tag));
              }
            }
          }
        } else if (normRel.endsWith('.mdl')) {
          entryCount++;
          mdls.push({
            fileName: entryPath,
            gamePath: primaryGamePath,
            bytes: data,
          });
          const names = extractBoneNamesFromSklbBytes(data);
          if (names.length > 0) {
            const tag = inferSourceTag(names, `${file.name}/${primaryGamePath}`);
            for (const name of names) {
              if (!byBoneName.has(name)) {
                byBoneName.set(name, inferBoneMetadata(name, tag));
              }
            }
          }
        } else if (normRel.endsWith('.mtrl')) {
          const texPaths = extractTexPathsFromMtrlBytes(data);
          mtrls.push({
            fileName: entryPath,
            gamePath: primaryGamePath,
            bytes: data,
            texPaths,
          });
          for (const gp of mappedGamePaths) {
            if (gp !== primaryGamePath) {
              mtrls.push({fileName: gp, gamePath: gp, bytes: data, texPaths});
            }
          }
        } else if (
          normRel.endsWith('.tex') ||
          normRel.endsWith('.png') ||
          normRel.endsWith('.jpg') ||
          normRel.endsWith('.jpeg') ||
          normRel.endsWith('.webp')
        ) {
          const texName = primaryGamePath || entryPath;
          const texItem: ImportedSkinTexture = {name: texName, bytes: data};
          textures.push(texItem);
          if (entryPath !== texName) {
            textures.push({name: entryPath, bytes: data});
          }
          for (const gp of mappedGamePaths) {
            if (gp !== texName && gp !== entryPath) {
              textures.push({name: gp, bytes: data});
            }
          }
          if (normRel.endsWith('.tex')) {
            const score = Math.max(
              scoreSkinTexCandidate(entryPath),
              ...mappedGamePaths.map(scoreSkinTexCandidate),
            );
            if (score > bestTex.score) {
              bestTex.score = score;
              bestTex.candidate = texItem;
            }
          }
        }
      };

      // Pass 2a: Extract TexTools .ttmp2 entries if present
      const ttmpAssets = await extractTtmp2Entries(zip);
      for (const item of ttmpAssets) {
        ingestAssetBytes(item.fullPath, item.bytes, [item.fullPath]);
      }

      // Pass 2b: Extract loose .sklb, .mdl, .mtrl, and .tex/.png assets across arbitrary / Top / option folders
      for (const [entryPath, entry] of Object.entries(zip.files)) {
        if (entry.dir) continue;
        const normRel = entryPath.replace(/\\/g, '/').replace(/^\.\//, '').toLowerCase();
        if (
          normRel.endsWith('.sklb') ||
          normRel.endsWith('.mdl') ||
          normRel.endsWith('.mtrl') ||
          normRel.endsWith('.tex') ||
          normRel.endsWith('.png') ||
          normRel.endsWith('.jpg') ||
          normRel.endsWith('.jpeg') ||
          normRel.endsWith('.webp')
        ) {
          const data = await entry.async('uint8array');
          const mappedGamePaths = penumbraFileMap.get(normRel) ?? [];
          ingestAssetBytes(entryPath, data, mappedGamePaths);
        }
      }

      let rules = Array.from(byBoneName.values());
      const presetId = inferPresetId(
        `${file.name} ${mdls.map((m) => m.gamePath ?? m.fileName).join(' ')}`,
        rules.map((r) => r.boneName),
      );

      if (rules.length === 0 && (mdls.length > 0 || mtrls.length > 0 || textures.length > 0)) {
        const pack = BODY_MOD_PACKS.find((p) => p.id === presetId) ?? BODY_MOD_PACKS[0];
        rules = pack.bones.map((b) => ({...b, id: createRuleId()}));
      }

      const importedAssets: ImportedModBundle | null =
        mdls.length > 0 || textures.length > 0 || mtrls.length > 0
          ? {mdls, textures, mtrls}
          : null;

      return rules.length > 0
        ? {
            success: true,
            sourceLabel: file.name,
            summary:
              mdls.length > 0
                ? `Imported ${mdls.length} .mdl mesh(es), ${textures.length} texture(s), & ${rules.length} bones from ${file.name}.`
                : bestTex.candidate
                  ? `Replaced ${rules.length} bones & extracted skin texture (${bestTex.candidate.name}) from ${file.name}.`
                  : `Replaced ${rules.length} unique bones across ${Math.max(1, entryCount)} entries in ${file.name}.`,
            rules,
            detectedPresetId: presetId,
            extractedSkinTex: bestTex.candidate,
            importedAssets,
          }
        : {
            success: false,
            sourceLabel: file.name,
            summary: `Archive ${file.name} did not contain .mdl models, .sklb skeletons, body textures, or bone profiles.`,
            rules: [],
          };
    } catch (err) {
      return {
        success: false,
        sourceLabel: file.name,
        summary: `Failed to read archive: ${err instanceof Error ? err.message : 'unknown error'}`,
        rules: [],
      };
    }
  }

  const fallbackText = await file.text();
  return parsePlainTextBoneList(fallbackText, file.name);
}

export function resolveParentAnchor(
  rule: BoneInjectionRule,
  nativeBones: NativeBoneNode[],
  allRules: BoneInjectionRule[],
): string {
  const nativeSet = new Set(nativeBones.map((b) => b.name));
  const virtualSet = new Set(allRules.filter((r) => r.enabled).map((r) => r.boneName));

  if (nativeSet.has(rule.parentBoneName) || virtualSet.has(rule.parentBoneName)) {
    return rule.parentBoneName;
  }
  for (const fb of rule.fallbackParents) {
    if (nativeSet.has(fb) || virtualSet.has(fb)) {
      return fb;
    }
  }
  return nativeSet.has('n_root') ? 'n_root' : nativeBones[0]?.name ?? 'n_root';
}

export async function downloadDevPluginZip(
  sourceFiles: PluginSourceFile[],
  activeActorName: string,
  activeModelId: number,
  activeRules: BoneInjectionRule[],
): Promise<void> {
  const zip = new JSZip();

  // 1. Prebuilt direct drop-in devPlugin folder (copy straight to %appdata%\XIVLauncher\devPlugins\BoneForge\)
  const prebuiltFiles = [
    'BoneForge.dll',
    'BoneForge.Models.dll',
    'BoneForge.Externals.dll',
    'BoneForge.GameData.dll',
    'BoneForge.Api.dll',
    'BoneForge.Runtime.dll',
    'BoneForge.Windows.dll',
    'BoneForge.deps.json',
    'BoneForge.json',
    'images/icon.png',
  ];
  await Promise.all(
    prebuiltFiles.map(async (fileName) => {
      const res = await fetch(`/devPlugin/BoneForge/${fileName}`);
      if (!res.ok) {
        throw new Error(`Failed to load prebuilt ${fileName} (${res.status})`);
      }
      const contentType = res.headers.get('content-type') ?? '';
      if (contentType.includes('text/html')) {
        throw new Error(`Unexpected HTML response when fetching ${fileName}`);
      }
      const bytes = await res.arrayBuffer();
      if (bytes.byteLength === 0) {
        throw new Error(`Empty response when fetching ${fileName}`);
      }
      zip.file(`BoneForge/${fileName}`, bytes);
    }),
  );

  // 2. Include the user's currently configured profile as a ready-to-import BoneForge preset
  const presetExport = {
    ProfileName: activeActorName,
    ActorNamePattern: activeActorName,
    ModelId: activeModelId,
    AutoApplyOnLoad: true,
    Rules: activeRules.map((r) => ({
      BoneName: r.boneName,
      SourceMod: r.sourceMod,
      Category: r.category,
      ParentBoneName: r.parentBoneName,
      FallbackParents: r.fallbackParents,
      PartialSkeletonIndex: r.partialSkeletonIndex,
      ReferenceTranslation: {X: r.referenceTranslation.x, Y: r.referenceTranslation.y, Z: r.referenceTranslation.z},
      ReferenceRotationDeg: {X: r.referenceRotationDeg.x, Y: r.referenceRotationDeg.y, Z: r.referenceRotationDeg.z},
      ReferenceScale: {X: r.referenceScale.x, Y: r.referenceScale.y, Z: r.referenceScale.z},
      LiveTranslation: {X: r.liveTranslation.x, Y: r.liveTranslation.y, Z: r.liveTranslation.z},
      LiveRotationDeg: {X: r.liveRotationDeg.x, Y: r.liveRotationDeg.y, Z: r.liveRotationDeg.z},
      LiveScale: {X: r.liveScale.x, Y: r.liveScale.y, Z: r.liveScale.z},
      PropagateToChildren: r.propagateToChildren,
      SyncMove: r.syncMove ?? true,
      SyncRotate: r.syncRotate ?? true,
      SyncScale: r.syncScale ?? true,
      SyncWithCustomizePlus: r.syncWithCustomizePlus,
      ProxyNativeBones: r.proxyNativeBones,
      ProxyWeight: r.proxyWeight,
      Enabled: r.enabled,
    })),
  };

  zip.file(
    `BoneForge/Presets/${activeActorName.toLowerCase().replace(/[^a-z0-9]+/g, '_')}_profile.json`,
    JSON.stringify(presetExport, null, 2),
  );

  // 3. Full C# source project in Source/ for optional modification/rebuilds
  for (const file of sourceFiles) {
    zip.file(`Source/${file.path}`, file.content);
  }

  const zipBytes = await zip.generateAsync({
    type: 'uint8array',
    compression: 'DEFLATE',
    compressionOptions: {level: 6},
  });
  const blob = new Blob([zipBytes.buffer as ArrayBuffer], {type: 'application/zip'});
  const url = URL.createObjectURL(blob);
  const link = document.createElement('a');
  link.href = url;
  link.download = 'BoneForge-DevPlugin-DropIn.zip';
  document.body.appendChild(link);
  link.click();
  document.body.removeChild(link);
  window.setTimeout(() => URL.revokeObjectURL(url), 10_000);
}
