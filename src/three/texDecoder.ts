import * as THREE from 'three';

export interface DecodedTexResult {
  width: number;
  height: number;
  rgba: Uint8Array;
  texture: THREE.DataTexture;
  colorName: string;
}

const FFXIV_TEX_FORMATS = {
  L8: 0x1130,
  A8: 0x1131,
  B4G4R4A4: 0x1440,
  B5G5R5A1: 0x1441,
  B8G8R8A8: 0x1450,
  B8G8R8X8: 0x1451,
  DXT1: 0x3420,
  DXT3: 0x3430,
  DXT5: 0x3431,
  BC4: 0x6120,
  BC5: 0x6230,
  BC7: 0x6432,
} as const;

function rgb565ToRgb(c: number): [number, number, number] {
  const r = (((c >> 11) & 0x1f) * 255) / 31;
  const g = (((c >> 5) & 0x3f) * 255) / 63;
  const b = ((c & 0x1f) * 255) / 31;
  return [Math.round(r), Math.round(g), Math.round(b)];
}

function decodeBc1Block(
  src: Uint8Array,
  off: number,
  dst: Uint8Array,
  bx: number,
  by: number,
  w: number,
  h: number,
  hasAlpha: boolean,
) {
  const c0 = src[off] | (src[off + 1] << 8);
  const c1 = src[off + 2] | (src[off + 3] << 8);
  const [r0, g0, b0] = rgb565ToRgb(c0);
  const [r1, g1, b1] = rgb565ToRgb(c1);

  const pal: [number, number, number, number][] = [
    [r0, g0, b0, 255],
    [r1, g1, b1, 255],
    c0 > c1 || !hasAlpha
      ? [Math.round((2 * r0 + r1) / 3), Math.round((2 * g0 + g1) / 3), Math.round((2 * b0 + b1) / 3), 255]
      : [Math.round((r0 + r1) / 2), Math.round((g0 + g1) / 2), Math.round((b0 + b1) / 2), 255],
    c0 > c1 || !hasAlpha
      ? [Math.round((r0 + 2 * r1) / 3), Math.round((g0 + 2 * g1) / 3), Math.round((b0 + 2 * b1) / 3), 255]
      : [0, 0, 0, 0],
  ];

  const bits =
    src[off + 4] |
    (src[off + 5] << 8) |
    (src[off + 6] << 16) |
    ((src[off + 7] << 24) >>> 0);

  for (let py = 0; py < 4; py++) {
    const y = by * 4 + py;
    if (y >= h) continue;
    for (let px = 0; px < 4; px++) {
      const x = bx * 4 + px;
      if (x >= w) continue;
      const idx = (bits >>> ((py * 4 + px) * 2)) & 0x3;
      const col = pal[idx];
      const di = (y * w + x) * 4;
      dst[di] = col[0];
      dst[di + 1] = col[1];
      dst[di + 2] = col[2];
      dst[di + 3] = col[3];
    }
  }
}

function decodeBc3Alpha(src: Uint8Array, off: number, alphas: Uint8Array) {
  const a0 = src[off];
  const a1 = src[off + 1];
  const lut = new Uint8Array(8);
  lut[0] = a0;
  lut[1] = a1;
  if (a0 > a1) {
    for (let i = 1; i <= 6; i++) lut[i + 1] = Math.round(((7 - i) * a0 + i * a1) / 7);
  } else {
    for (let i = 1; i <= 4; i++) lut[i + 1] = Math.round(((5 - i) * a0 + i * a1) / 5);
    lut[6] = 0;
    lut[7] = 255;
  }

  let lo = src[off + 2] | (src[off + 3] << 8) | (src[off + 4] << 16);
  let hi = src[off + 5] | (src[off + 6] << 8) | (src[off + 7] << 16);
  for (let i = 0; i < 8; i++) {
    alphas[i] = lut[lo & 0x7];
    lo >>>= 3;
  }
  for (let i = 8; i < 16; i++) {
    alphas[i] = lut[hi & 0x7];
    hi >>>= 3;
  }
}

export function decodeFfxivTexFile(buffer: ArrayBuffer): DecodedTexResult {
  const dv = new DataView(buffer);
  const bytes = new Uint8Array(buffer);
  if (bytes.length < 80) {
    throw new Error('File too small to be a valid FFXIV .tex file.');
  }

  const format = dv.getUint32(4, true);
  const width = dv.getUint16(8, true);
  const height = dv.getUint16(10, true);
  if (width <= 0 || height <= 0 || width > 8192 || height > 8192) {
    throw new Error(`Unsupported .tex dimensions (${width}x${height}).`);
  }

  const offset0 = dv.getUint32(28, true);
  const dataStart = offset0 >= 80 && offset0 < bytes.length ? offset0 : 80;
  const surface = bytes.subarray(dataStart);
  const rgba = new Uint8Array(width * height * 4);

  if (format === FFXIV_TEX_FORMATS.B8G8R8A8 || format === FFXIV_TEX_FORMATS.B8G8R8X8) {
    const pxCount = Math.min(width * height, Math.floor(surface.length / 4));
    for (let i = 0; i < pxCount; i++) {
      const s = i * 4;
      rgba[s] = surface[s + 2];
      rgba[s + 1] = surface[s + 1];
      rgba[s + 2] = surface[s];
      rgba[s + 3] = format === FFXIV_TEX_FORMATS.B8G8R8X8 ? 255 : surface[s + 3];
    }
  } else if (format === FFXIV_TEX_FORMATS.B4G4R4A4) {
    const pxCount = Math.min(width * height, Math.floor(surface.length / 2));
    for (let i = 0; i < pxCount; i++) {
      const v = surface[i * 2] | (surface[i * 2 + 1] << 8);
      const d = i * 4;
      rgba[d] = ((v >> 8) & 0xf) * 17;
      rgba[d + 1] = ((v >> 4) & 0xf) * 17;
      rgba[d + 2] = (v & 0xf) * 17;
      rgba[d + 3] = ((v >> 12) & 0xf) * 17;
    }
  } else if (format === FFXIV_TEX_FORMATS.B5G5R5A1) {
    const pxCount = Math.min(width * height, Math.floor(surface.length / 2));
    for (let i = 0; i < pxCount; i++) {
      const v = surface[i * 2] | (surface[i * 2 + 1] << 8);
      const d = i * 4;
      rgba[d] = Math.round((((v >> 10) & 0x1f) * 255) / 31);
      rgba[d + 1] = Math.round((((v >> 5) & 0x1f) * 255) / 31);
      rgba[d + 2] = Math.round(((v & 0x1f) * 255) / 31);
      rgba[d + 3] = (v & 0x8000) !== 0 ? 255 : 0;
    }
  } else if (format === FFXIV_TEX_FORMATS.L8 || format === FFXIV_TEX_FORMATS.A8) {
    const pxCount = Math.min(width * height, surface.length);
    for (let i = 0; i < pxCount; i++) {
      const val = surface[i];
      const d = i * 4;
      rgba[d] = val;
      rgba[d + 1] = val;
      rgba[d + 2] = val;
      rgba[d + 3] = 255;
    }
  } else if (format === FFXIV_TEX_FORMATS.DXT1) {
    const bw = Math.ceil(width / 4);
    const bh = Math.ceil(height / 4);
    for (let by = 0; by < bh; by++) {
      for (let bx = 0; bx < bw; bx++) {
        const off = (by * bw + bx) * 8;
        if (off + 8 <= surface.length) decodeBc1Block(surface, off, rgba, bx, by, width, height, true);
      }
    }
  } else if (format === FFXIV_TEX_FORMATS.DXT3) {
    const bw = Math.ceil(width / 4);
    const bh = Math.ceil(height / 4);
    for (let by = 0; by < bh; by++) {
      for (let bx = 0; bx < bw; bx++) {
        const off = (by * bw + bx) * 16;
        if (off + 16 > surface.length) continue;
        decodeBc1Block(surface, off + 8, rgba, bx, by, width, height, false);
        for (let py = 0; py < 4; py++) {
          const y = by * 4 + py;
          if (y >= height) continue;
          const rowA = surface[off + py * 2] | (surface[off + py * 2 + 1] << 8);
          for (let px = 0; px < 4; px++) {
            const x = bx * 4 + px;
            if (x >= width) continue;
            rgba[(y * width + x) * 4 + 3] = ((rowA >> (px * 4)) & 0xf) * 17;
          }
        }
      }
    }
  } else if (format === FFXIV_TEX_FORMATS.DXT5) {
    const bw = Math.ceil(width / 4);
    const bh = Math.ceil(height / 4);
    const alphas = new Uint8Array(16);
    for (let by = 0; by < bh; by++) {
      for (let bx = 0; bx < bw; bx++) {
        const off = (by * bw + bx) * 16;
        if (off + 16 > surface.length) continue;
        decodeBc3Alpha(surface, off, alphas);
        decodeBc1Block(surface, off + 8, rgba, bx, by, width, height, false);
        for (let py = 0; py < 4; py++) {
          const y = by * 4 + py;
          if (y >= height) continue;
          for (let px = 0; px < 4; px++) {
            const x = bx * 4 + px;
            if (x >= width) continue;
            rgba[(y * width + x) * 4 + 3] = alphas[py * 4 + px];
          }
        }
      }
    }
  } else if (format === FFXIV_TEX_FORMATS.BC4) {
    const bw = Math.ceil(width / 4);
    const bh = Math.ceil(height / 4);
    const vals = new Uint8Array(16);
    for (let by = 0; by < bh; by++) {
      for (let bx = 0; bx < bw; bx++) {
        const off = (by * bw + bx) * 8;
        if (off + 8 > surface.length) continue;
        decodeBc3Alpha(surface, off, vals);
        for (let py = 0; py < 4; py++) {
          const y = by * 4 + py;
          if (y >= height) continue;
          for (let px = 0; px < 4; px++) {
            const x = bx * 4 + px;
            if (x >= width) continue;
            const v = vals[py * 4 + px];
            const d = (y * width + x) * 4;
            rgba[d] = v;
            rgba[d + 1] = v;
            rgba[d + 2] = v;
            rgba[d + 3] = 255;
          }
        }
      }
    }
  } else if (format === FFXIV_TEX_FORMATS.BC5) {
    const bw = Math.ceil(width / 4);
    const bh = Math.ceil(height / 4);
    const rVals = new Uint8Array(16);
    const gVals = new Uint8Array(16);
    for (let by = 0; by < bh; by++) {
      for (let bx = 0; bx < bw; bx++) {
        const off = (by * bw + bx) * 16;
        if (off + 16 > surface.length) continue;
        decodeBc3Alpha(surface, off, rVals);
        decodeBc3Alpha(surface, off + 8, gVals);
        for (let py = 0; py < 4; py++) {
          const y = by * 4 + py;
          if (y >= height) continue;
          for (let px = 0; px < 4; px++) {
            const x = bx * 4 + px;
            if (x >= width) continue;
            const i16 = py * 4 + px;
            const d = (y * width + x) * 4;
            rgba[d] = rVals[i16];
            rgba[d + 1] = gVals[i16];
            rgba[d + 2] = 255;
            rgba[d + 3] = 255;
          }
        }
      }
    }
  } else if (format === FFXIV_TEX_FORMATS.BC7) {
    const bw = Math.ceil(width / 4);
    const bh = Math.ceil(height / 4);
    for (let by = 0; by < bh; by++) {
      for (let bx = 0; bx < bw; bx++) {
        const off = (by * bw + bx) * 16;
        if (off + 16 <= surface.length) {
          decodeBc7Block(surface, off, rgba, bx, by, width, height);
        }
      }
    }
  } else {
    // Unknown/exotic fallback swatch sample
    for (let i = 0; i < width * height; i++) {
      const d = i * 4;
      rgba[d] = 196;
      rgba[d + 1] = 202;
      rgba[d + 2] = 214;
      rgba[d + 3] = 255;
    }
  }

  const texture = makeRgbaDataTexture(rgba, width, height);
  texture.flipY = true;
  texture.needsUpdate = true;
  const colorName = detectColorNameFromRgba(rgba);
  return {width, height, rgba, texture, colorName};
}

const BC7_WEIGHTS_2 = [0, 21, 43, 64];
const BC7_WEIGHTS_3 = [0, 9, 18, 27, 37, 46, 55, 64];
const BC7_WEIGHTS_4 = [0, 4, 9, 13, 17, 21, 26, 30, 34, 38, 43, 47, 51, 55, 60, 64];

// Khronos BPTC 2-subset & 3-subset partition tables
const BC7_PART2_BITS: readonly string[] = [
  '0011001100110011', '0001000100010001', '0111011101110111', '0001001100110111',
  '0000000100010011', '0011011101111111', '0001001101111111', '0000000100110111',
  '0000000000010011', '0011011111111111', '0000000101111111', '0000000000010111',
  '0001011111111111', '0000000011111111', '0000111111111111', '0000000000001111',
  '0000100011001110', '0111001100010000', '1110110010000000', '0111001100010000',
  '0011000100000000', '1110110010000000', '0000000010001100', '1111011100110001',
  '1111011100110000', '1111111101110011', '1110110011101100', '1110110010000000',
  '1111100001110000', '1111111101110000', '0001000000001110', '0000110011101111',
  '1111111100000000', '1100111010001110', '1110000100110111', '1111111011001000',
  '0000111001110011', '0111001111100000', '1110111000010011', '0011000111101110',
  '1110110000010011', '1111111011000000', '1111011100110000', '1110001101111111',
  '0011000110001110', '1100111001111111', '0000111000111111', '1111011111100000',
  '0111001111000000', '0000110000110111', '1111111011001110', '1111111111000000',
  '0111111111101110', '1110001111110111', '1110110011101111', '0001001101111110',
  '0111001111101111', '1110111100110111', '1111000000001111', '1111000011110000',
  '1100001111110011', '1100001100111100', '0011001111001100', '0011110000111100',
];

const BC7_PART3_BITS: readonly string[] = [
  '0011001102212221', '0001000122212221', '1111111100110022', '0222002200110111',
  '0000000011221122', '0011001100220022', '0022002211221122', '0011001100112222',
  '0000000011112222', '0000111111112222', '0000000011111122', '0012001200120012',
  '0112011201120112', '0122012201220122', '0012001200220022', '0000111122222222',
  '0000111111221122', '0122012200110000', '0012001201120222', '0122012200120001',
  '0122001200010000', '0012012212222222', '0001001201221222', '1111001100220022',
  '0011000122222222', '0000011101120122', '0110011002200220', '0000112211220000',
  '0000221122110000', '0022002222112211', '0012001202210221', '0000111112222222',
  '0000000111221222', '0222002200120011', '0012001200122222', '0120012001200120',
  '0000111122220000', '0120120120120120', '0120201212010120', '0011220011220011',
  '0011112222000011', '0001001211222222', '0000001101221222', '0000001201221222',
  '0122001200010000', '0011002211221122', '0110011022222222', '0000112222110000',
  '0000211122112221', '0222012200120001', '0000111211222222', '0000011201221222',
  '0122011200110001', '2211221100110011', '0112011222222222', '0000111211221122',
  '0001001122112221', '0011001102220222', '0000112200112222', '0000112211222222',
  '0001001200120122', '0022001100220011', '0122001100110000', '0122012201221222',
];

const BC7_ANCHOR_2 = [
  15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15,
  15, 2, 8, 2, 2, 8, 8, 15, 2, 8, 2, 2, 8, 8, 2, 2,
  15, 15, 6, 8, 2, 8, 15, 15, 2, 8, 2, 2, 2, 15, 15, 6,
  6, 2, 6, 8, 15, 15, 2, 2, 15, 15, 15, 15, 15, 2, 2, 15,
];
const BC7_ANCHOR_3_1 = [
  3, 3, 15, 15, 8, 3, 15, 15, 8, 8, 6, 6, 6, 5, 3, 3,
  3, 3, 8, 15, 3, 3, 6, 10, 5, 8, 8, 6, 8, 5, 15, 15,
  8, 15, 3, 5, 6, 10, 8, 15, 15, 3, 15, 5, 15, 15, 15, 15,
  3, 15, 5, 5, 5, 8, 5, 10, 5, 10, 8, 13, 15, 12, 3, 3,
];
const BC7_ANCHOR_3_2 = [
  15, 8, 8, 3, 15, 15, 3, 8, 15, 15, 15, 15, 15, 15, 15, 8,
  15, 8, 15, 3, 15, 8, 15, 8, 3, 15, 6, 10, 15, 15, 10, 8,
  15, 3, 15, 10, 10, 8, 9, 10, 6, 15, 8, 15, 3, 6, 6, 8,
  15, 3, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 3, 15, 15, 8,
];

interface Bc7ModeDesc {
  ns: number;
  pb: number;
  rb: number;
  isb: number;
  cb: number;
  ab: number;
  epb: number;
  spb: number;
  ib: number;
  ib2: number;
}

const BC7_MODES: readonly Bc7ModeDesc[] = [
  {ns: 3, pb: 4, rb: 0, isb: 0, cb: 4, ab: 0, epb: 1, spb: 0, ib: 3, ib2: 0},
  {ns: 2, pb: 6, rb: 0, isb: 0, cb: 6, ab: 0, epb: 0, spb: 1, ib: 3, ib2: 0},
  {ns: 3, pb: 6, rb: 0, isb: 0, cb: 5, ab: 0, epb: 0, spb: 0, ib: 2, ib2: 0},
  {ns: 2, pb: 6, rb: 0, isb: 0, cb: 7, ab: 0, epb: 1, spb: 0, ib: 2, ib2: 0},
  {ns: 1, pb: 0, rb: 2, isb: 1, cb: 5, ab: 6, epb: 0, spb: 0, ib: 2, ib2: 3},
  {ns: 1, pb: 0, rb: 2, isb: 0, cb: 7, ab: 8, epb: 0, spb: 0, ib: 2, ib2: 2},
  {ns: 1, pb: 0, rb: 0, isb: 0, cb: 7, ab: 7, epb: 1, spb: 0, ib: 4, ib2: 0},
  {ns: 2, pb: 6, rb: 0, isb: 0, cb: 5, ab: 5, epb: 1, spb: 0, ib: 2, ib2: 0},
];

function decodeBc7Block(
  src: Uint8Array,
  off: number,
  dst: Uint8Array,
  bx: number,
  by: number,
  w: number,
  h: number,
) {
  let bitPos = 0;
  const readBits = (count: number): number => {
    let v = 0;
    for (let i = 0; i < count; i++) {
      const byteIdx = off + (bitPos >> 3);
      const bit = (src[byteIdx] >> (bitPos & 7)) & 1;
      v |= bit << i;
      bitPos++;
    }
    return v;
  };

  let mode = 0;
  while (mode < 8 && readBits(1) === 0) mode++;
  if (mode >= 8) {
    for (let py = 0; py < 4; py++) {
      const y = by * 4 + py;
      if (y >= h) continue;
      for (let px = 0; px < 4; px++) {
        const x = bx * 4 + px;
        if (x >= w) continue;
        const di = (y * w + x) * 4;
        dst[di] = 0;
        dst[di + 1] = 0;
        dst[di + 2] = 0;
        dst[di + 3] = 0;
      }
    }
    return;
  }

  const desc = BC7_MODES[mode];
  const partition = desc.pb > 0 ? readBits(desc.pb) : 0;
  const rotation = desc.rb > 0 ? readBits(desc.rb) : 0;
  const idxSel = desc.isb > 0 ? readBits(desc.isb) : 0;

  const epCount = desc.ns * 2;
  const r = new Int32Array(epCount);
  const g = new Int32Array(epCount);
  const b = new Int32Array(epCount);
  const a = new Int32Array(epCount);

  for (let i = 0; i < epCount; i++) r[i] = readBits(desc.cb);
  for (let i = 0; i < epCount; i++) g[i] = readBits(desc.cb);
  for (let i = 0; i < epCount; i++) b[i] = readBits(desc.cb);
  if (desc.ab > 0) {
    for (let i = 0; i < epCount; i++) a[i] = readBits(desc.ab);
  } else {
    a.fill(255);
  }

  if (desc.epb > 0) {
    for (let i = 0; i < epCount; i++) {
      const p = readBits(1);
      r[i] = (r[i] << 1) | p;
      g[i] = (g[i] << 1) | p;
      b[i] = (b[i] << 1) | p;
      if (desc.ab > 0) a[i] = (a[i] << 1) | p;
    }
  } else if (desc.spb > 0) {
    for (let s = 0; s < desc.ns; s++) {
      const p = readBits(1);
      r[s * 2] = (r[s * 2] << 1) | p;
      r[s * 2 + 1] = (r[s * 2 + 1] << 1) | p;
      g[s * 2] = (g[s * 2] << 1) | p;
      g[s * 2 + 1] = (g[s * 2 + 1] << 1) | p;
      b[s * 2] = (b[s * 2] << 1) | p;
      b[s * 2 + 1] = (b[s * 2 + 1] << 1) | p;
    }
  }

  const cTot = desc.cb + desc.epb + desc.spb;
  const aTot = desc.ab > 0 ? desc.ab + desc.epb : 8;
  const unquant = (v: number, bits: number): number =>
    ((v << (8 - bits)) | (v >> (2 * bits - 8))) & 0xff;

  for (let i = 0; i < epCount; i++) {
    r[i] = unquant(r[i], cTot);
    g[i] = unquant(g[i], cTot);
    b[i] = unquant(b[i], cTot);
    if (desc.ab > 0) a[i] = unquant(a[i], aTot);
  }

  const partStr =
    desc.ns === 2
      ? BC7_PART2_BITS[partition & 63]
      : desc.ns === 3
        ? BC7_PART3_BITS[partition & 63]
        : '0000000000000000';

  const anchor1 =
    desc.ns === 2
      ? BC7_ANCHOR_2[partition & 63]
      : desc.ns === 3
        ? BC7_ANCHOR_3_1[partition & 63]
        : -1;
  const anchor2 = desc.ns === 3 ? BC7_ANCHOR_3_2[partition & 63] : -1;

  const idx1 = new Uint8Array(16);
  const idx2 = new Uint8Array(16);
  for (let p = 0; p < 16; p++) {
    const isAnchor = p === 0 || p === anchor1 || p === anchor2;
    idx1[p] = readBits(isAnchor ? desc.ib - 1 : desc.ib);
  }
  if (desc.ib2 > 0) {
    for (let p = 0; p < 16; p++) {
      idx2[p] = readBits(p === 0 ? desc.ib2 - 1 : desc.ib2);
    }
  }

  const wTab1 =
    desc.ib === 4 ? BC7_WEIGHTS_4 : desc.ib === 3 ? BC7_WEIGHTS_3 : BC7_WEIGHTS_2;
  const wTab2 = desc.ib2 === 3 ? BC7_WEIGHTS_3 : BC7_WEIGHTS_2;

  const interp = (e0: number, e1: number, wt: number) =>
    (((64 - wt) * e0 + wt * e1 + 32) >> 6) & 0xff;

  for (let py = 0; py < 4; py++) {
    const y = by * 4 + py;
    if (y >= h) continue;
    for (let px = 0; px < 4; px++) {
      const x = bx * 4 + px;
      if (x >= w) continue;
      const p = py * 4 + px;
      const s = partStr.charCodeAt(p) - 48;
      const e0 = s * 2;
      const e1 = s * 2 + 1;

      const cWt =
        desc.ib2 > 0 && idxSel === 1 ? wTab2[idx2[p]] : wTab1[idx1[p]];
      const aWt =
        desc.ib2 > 0
          ? idxSel === 1
            ? wTab1[idx1[p]]
            : wTab2[idx2[p]]
          : wTab1[idx1[p]];

      let pr = interp(r[e0], r[e1], cWt);
      let pg = interp(g[e0], g[e1], cWt);
      let pb = interp(b[e0], b[e1], cWt);
      let pa = interp(a[e0], a[e1], aWt);

      if (rotation === 1) {
        const t = pa;
        pa = pr;
        pr = t;
      } else if (rotation === 2) {
        const t = pa;
        pa = pg;
        pg = t;
      } else if (rotation === 3) {
        const t = pa;
        pa = pb;
        pb = t;
      }

      const di = (y * w + x) * 4;
      dst[di] = pr;
      dst[di + 1] = pg;
      dst[di + 2] = pb;
      dst[di + 3] = pa;
    }
  }
}

export function makeRgbaDataTexture(rgba: Uint8Array, width: number, height: number): THREE.DataTexture {
  const tex = new THREE.DataTexture(rgba, width, height, THREE.RGBAFormat);
  tex.colorSpace = THREE.SRGBColorSpace;
  tex.flipY = false;
  tex.wrapS = THREE.RepeatWrapping;
  tex.wrapT = THREE.RepeatWrapping;
  tex.magFilter = THREE.LinearFilter;
  tex.minFilter = THREE.LinearMipmapLinearFilter;
  tex.generateMipmaps = true;
  tex.needsUpdate = true;
  return tex;
}

export function detectColorNameFromRgba(rgba: Uint8Array): string {
  if (rgba.length < 4) return 'Slate';

  let sumR = 0;
  let sumG = 0;
  let sumB = 0;
  let count = 0;
  const pxTotal = Math.floor(rgba.length / 4);
  const step = Math.max(1, Math.floor(pxTotal / 320));

  for (let p = 0; p < pxTotal; p += step) {
    const i = p * 4;
    if (rgba[i + 3] < 80) continue;
    const r = rgba[i];
    const g = rgba[i + 1];
    const b = rgba[i + 2];
    if (r + g + b < 24) continue;
    sumR += r;
    sumG += g;
    sumB += b;
    count++;
  }

  if (count === 0) return 'Obsidian';
  return rgbToColorName(sumR / (count * 255), sumG / (count * 255), sumB / (count * 255));
}

export function detectColorNameFromTexture(tex: THREE.Texture | null | undefined): string | null {
  if (!tex) return null;
  const img = tex.image as {data?: Uint8Array; width?: number; height?: number} | HTMLImageElement | undefined;
  if (!img) return null;

  if ('data' in img && img.data instanceof Uint8Array) {
    return detectColorNameFromRgba(img.data);
  }

  if (typeof document !== 'undefined' && 'width' in img && img.width && img.height) {
    try {
      const c = document.createElement('canvas');
      c.width = Math.min(32, img.width);
      c.height = Math.min(32, img.height);
      const ctx = c.getContext('2d');
      if (ctx) {
        ctx.drawImage(img as CanvasImageSource, 0, 0, c.width, c.height);
        const data = ctx.getImageData(0, 0, c.width, c.height).data;
        return detectColorNameFromRgba(new Uint8Array(data.buffer));
      }
    } catch {
      return null;
    }
  }
  return null;
}

export function rgbToColorName(r: number, g: number, b: number): string {
  const max = Math.max(r, g, b);
  const min = Math.min(r, g, b);
  const l = (max + min) * 0.5;
  const d = max - min;
  const s = d < 0.001 ? 0 : d / (1 - Math.abs(2 * l - 1));

  if (l < 0.16) return 'Obsidian';
  if (s < 0.13) {
    if (l < 0.34) return 'Charcoal';
    if (l < 0.56) return 'Slate';
    if (l < 0.80) return 'Silver';
    return 'Ivory';
  }

  let h = 0;
  if (max === r) h = (g - b) / d + (g < b ? 6 : 0);
  else if (max === g) h = (b - r) / d + 2;
  else h = (r - g) / d + 4;
  h *= 60;

  if (h < 18 || h >= 342) return 'Crimson';
  if (h < 38) return 'Amber';
  if (h < 58) return 'Gold';
  if (h < 145) return 'Emerald';
  if (h < 178) return 'Teal';
  if (h < 215) return 'Cerulean';
  if (h < 248) return 'Cobalt';
  if (h < 276) return 'Indigo';
  if (h < 312) return 'Violet';
  return 'Rose';
}
