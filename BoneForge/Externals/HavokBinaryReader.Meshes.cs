using System.Numerics;
using System.Text;

namespace BoneForge.Externals;

public static partial class HavokBinaryReader
{
    public static ParsedMdlSummary ParseMdlSummary(byte[] bytes)
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        if (bytes.Length < 0x44)
        {
            errors.Add($"MDL buffer too small ({bytes.Length} bytes, expected >= 68-byte ModelFileHeader).");
            return new ParsedMdlSummary(0, 0, 0, 0, 0, [], [], errors, warnings);
        }

        var pos = 0;
        uint ReadU32() { var v = BitConverter.ToUInt32(bytes, pos); pos += 4; return v; }
        ushort ReadU16() { var v = BitConverter.ToUInt16(bytes, pos); pos += 2; return v; }
        byte ReadU8() => bytes[pos++];

        var version = ReadU32();
        var stackSize = ReadU32();
        var runtimeSize = ReadU32();
        var vtxDeclCount = ReadU16();
        _ = ReadU16(); // MaterialCount in FileHeader
        var vtxOffsets = new[] { ReadU32(), ReadU32(), ReadU32() };
        var idxOffsets = new[] { ReadU32(), ReadU32(), ReadU32() };
        var vtxSizes = new[] { ReadU32(), ReadU32(), ReadU32() };
        var idxSizes = new[] { ReadU32(), ReadU32(), ReadU32() };
        pos += 4; // StackStart / LodCount / flags padding to 0x44

        if (version < 0x01000005 || version > 0x02000000)
            errors.Add($"Unrecognized MDL version 0x{version:X8}.");
        else if (version < 0x01000006)
            warnings.Add($"Pre-Dawntrail MDL format (0x{version:X8} vs Dawntrail 0x01000006); skinning/shader layout may misbehave.");

        var declBytesNeeded = 0x44 + vtxDeclCount * 136;
        if (vtxDeclCount > 256 || declBytesNeeded > bytes.Length)
        {
            errors.Add($"MDL vertex declaration table out of bounds (count={vtxDeclCount}, len={bytes.Length}).");
            return new ParsedMdlSummary(version, 0, 0, 0, 0, [], [], errors, warnings);
        }

        pos = declBytesNeeded;
        if (pos + 8 > bytes.Length)
        {
            errors.Add("MDL truncated before string table.");
            return new ParsedMdlSummary(version, 0, 0, 0, 0, [], [], errors, warnings);
        }

        _ = ReadU16(); // stringCount
        pos += 2;
        var stringSize = (int)ReadU32();
        if (stringSize < 0 || pos + stringSize + 56 > bytes.Length)
        {
            errors.Add($"MDL string table invalid or truncated (stringSize={stringSize}, fileLen={bytes.Length}).");
            return new ParsedMdlSummary(version, 0, 0, 0, 0, [], [], errors, warnings);
        }

        var strStart = pos;
        pos += stringSize;

        pos += 4; // Radius float
        var meshCount = ReadU16();
        var attrCount = ReadU16();
        var submeshCount = ReadU16();
        var materialCount = ReadU16();
        var boneCount = ReadU16();
        var boneTableCount = ReadU16();
        var shapeCount = ReadU16();
        pos += 4; // ShapeMeshCount + ShapeValueCount
        _ = ReadU16(); // LodCount + Flags1
        var elementIdCount = ReadU16();
        var terrainShadowMeshCount = ReadU8();
        var flags2 = ReadU8();
        pos += 10;
        var terrainShadowSubmeshCount = ReadU16();
        pos += 16;

        pos += elementIdCount * 32;
        pos += 3 * 60; // Lods[3]
        if ((flags2 & 0x10) != 0)
            pos += 3 * 40; // ExtraLods[3]

        pos += meshCount * 36;
        pos += attrCount * 4;
        pos += terrainShadowMeshCount * 20;
        pos += submeshCount * 16;
        pos += terrainShadowSubmeshCount * 8;

        for (var l = 0; l < 3; l++)
        {
            if (vtxSizes[l] > 0 && (long)vtxOffsets[l] + vtxSizes[l] > bytes.Length)
                errors.Add($"MDL LOD{l} vertex buffer ({vtxOffsets[l]}+{vtxSizes[l]}) exceeds file length ({bytes.Length}).");
            if (idxSizes[l] > 0 && (long)idxOffsets[l] + idxSizes[l] > bytes.Length)
                errors.Add($"MDL LOD{l} index buffer ({idxOffsets[l]}+{idxSizes[l]}) exceeds file length ({bytes.Length}).");
        }

        _ = stackSize;
        _ = runtimeSize;
        _ = boneTableCount;

        if (pos + (materialCount + boneCount) * 4 > bytes.Length)
        {
            errors.Add($"MDL material/bone name offset table extends past EOF (pos={pos}, mats={materialCount}, bones={boneCount}, len={bytes.Length}).");
            return new ParsedMdlSummary(version, meshCount, boneCount, materialCount, shapeCount, [], [], errors, warnings);
        }

        var matNames = new string[materialCount];
        for (var i = 0; i < materialCount; i++)
        {
            var rel = (int)BitConverter.ToUInt32(bytes, pos);
            pos += 4;
            matNames[i] = rel >= 0 && rel < stringSize
                ? ReadNullTerminatedAscii(bytes, strStart + rel, 256)
                : string.Empty;
        }

        var boneNames = new string[boneCount];
        for (var i = 0; i < boneCount; i++)
        {
            var rel = (int)BitConverter.ToUInt32(bytes, pos);
            pos += 4;
            boneNames[i] = rel >= 0 && rel < stringSize
                ? ReadNullTerminatedAscii(bytes, strStart + rel, 128)
                : string.Empty;
        }

        return new ParsedMdlSummary(version, meshCount, boneCount, materialCount, shapeCount, boneNames, matNames, errors, warnings);
    }

    public static HashSet<string>? ExtractWeightedMdlBones(ReadOnlySpan<byte> span)
    {
        if (span.Length < 0x44)
            return null;

        var pos = 0;
        static uint ReadU32(ReadOnlySpan<byte> s, ref int p) { var v = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(s[p..]); p += 4; return v; }
        static ushort ReadU16(ReadOnlySpan<byte> s, ref int p) { var v = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(s[p..]); p += 2; return v; }
        static byte ReadU8(ReadOnlySpan<byte> s, ref int p) => s[p++];

        var version = ReadU32(span, ref pos);
        if (version < 0x01000005 || version > 0x02000000)
            return null;

        _ = ReadU32(span, ref pos); // stackSize
        _ = ReadU32(span, ref pos); // runtimeSize
        var vtxDeclCount = ReadU16(span, ref pos);
        _ = ReadU16(span, ref pos); // materialCount
        var vtxOffsets = new[] { ReadU32(span, ref pos), ReadU32(span, ref pos), ReadU32(span, ref pos) };
        var idxOffsets = new[] { ReadU32(span, ref pos), ReadU32(span, ref pos), ReadU32(span, ref pos) };
        pos += 28;

        if (vtxDeclCount > 256 || 0x44 + vtxDeclCount * 136 > span.Length)
            return null;

        var decls = new (byte Stream, byte Offset, byte Type, byte Usage)[vtxDeclCount][];
        for (var d = 0; d < vtxDeclCount; d++)
        {
            var list = new List<(byte, byte, byte, byte)>(8);
            for (var e = 0; e < 17; e++)
            {
                if (pos + 8 > span.Length) break;
                var s = ReadU8(span, ref pos);
                var o = ReadU8(span, ref pos);
                var t = ReadU8(span, ref pos);
                var u = ReadU8(span, ref pos);
                pos += 4;
                if (s != 255)
                    list.Add((s, o, t, u));
            }
            decls[d] = [.. list];
        }

        if (pos + 8 > span.Length)
            return null;

        _ = ReadU16(span, ref pos); // stringCount
        pos += 2;
        var stringSize = (int)ReadU32(span, ref pos);
        if (stringSize < 0 || pos + stringSize + 56 > span.Length)
            return null;

        var strStart = pos;
        pos += stringSize;

        pos += 4; // Radius
        var meshCount = ReadU16(span, ref pos);
        var attrCount = ReadU16(span, ref pos);
        var submeshCount = ReadU16(span, ref pos);
        var materialCount = ReadU16(span, ref pos);
        var boneCount = ReadU16(span, ref pos);
        var boneTableCount = ReadU16(span, ref pos);
        pos += 8; // shapeCount + shapeMeshCount + shapeValueCount + lodCount + flags1
        var elementIdCount = ReadU16(span, ref pos);
        var terrainShadowMeshCount = ReadU8(span, ref pos);
        var flags2 = ReadU8(span, ref pos);
        pos += 10;
        var terrainShadowSubmeshCount = ReadU16(span, ref pos);
        pos += 16;

        pos += elementIdCount * 32;
        if (pos + 3 * 60 > span.Length)
            return null;

        var lodMeshIdx = 0;
        var lodMeshCount = (int)meshCount;
        var vtxBaseRaw = (int)vtxOffsets[0];
        for (var l = 0; l < 3; l++)
        {
            var mi = ReadU16(span, ref pos);
            var mc = ReadU16(span, ref pos);
            pos += 48;
            var lVtxOff = ReadU32(span, ref pos);
            _ = ReadU32(span, ref pos);
            if (l == 0)
            {
                lodMeshIdx = mi;
                lodMeshCount = mc > 0 ? mc : meshCount;
                if (lVtxOff > 0 && lVtxOff < (uint)span.Length)
                    vtxBaseRaw = (int)lVtxOff;
            }
        }

        _ = idxOffsets;
        if ((flags2 & 0x10) != 0)
            pos += 3 * 40;

        if (pos + meshCount * 36 > span.Length)
            return null;

        var rawMeshes = new (ushort VCount, ushort BtIdx, uint[] Vbo, byte[] Stride)[meshCount];
        for (var m = 0; m < meshCount; m++)
        {
            var vc = ReadU16(span, ref pos);
            pos += 2;
            _ = ReadU32(span, ref pos); // indexCount
            pos += 6; // matIdx + submeshIdx + submeshCount
            var bt = ReadU16(span, ref pos);
            _ = ReadU32(span, ref pos); // startIndex
            var vbo = new[] { ReadU32(span, ref pos), ReadU32(span, ref pos), ReadU32(span, ref pos) };
            var st = new[] { ReadU8(span, ref pos), ReadU8(span, ref pos), ReadU8(span, ref pos) };
            _ = ReadU8(span, ref pos);
            rawMeshes[m] = (vc, bt, vbo, st);
        }

        pos += attrCount * 4;
        pos += terrainShadowMeshCount * 20;
        pos += submeshCount * 16;
        pos += terrainShadowSubmeshCount * 8;
        pos += materialCount * 4;

        if (pos + boneCount * 4 > span.Length)
            return null;

        var boneNames = new string[boneCount];
        for (var i = 0; i < boneCount; i++)
        {
            var rel = (int)ReadU32(span, ref pos);
            boneNames[i] = rel >= 0 && rel < stringSize
                ? ReadNullTerminatedAscii(span, strStart + rel, 128)
                : string.Empty;
        }

        var boneTables = new ushort[boneTableCount][];
        for (var bt = 0; bt < boneTableCount; bt++)
        {
            if (pos + 132 > span.Length)
            {
                boneTables[bt] = [];
                continue;
            }
            var arr = new ushort[64];
            for (var k = 0; k < 64; k++)
                arr[k] = ReadU16(span, ref pos);
            var bc = Math.Min((int)ReadU8(span, ref pos), 64);
            pos += 3;
            boneTables[bt] = arr[..bc];
        }

        var weightedBones = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var anyBlendDecl = false;

        for (var mOff = 0; mOff < lodMeshCount; mOff++)
        {
            var meshIdx = lodMeshIdx + mOff;
            if (meshIdx < 0 || meshIdx >= rawMeshes.Length || meshIdx >= decls.Length)
                continue;

            var rm = rawMeshes[meshIdx];
            if (rm.VCount == 0 || rm.BtIdx >= boneTables.Length)
                continue;

            var bt = boneTables[rm.BtIdx];
            if (bt.Length == 0)
                continue;

            byte bwStream = 255, bwOff = 0, bwType = 0;
            byte biStream = 255, biOff = 0;
            foreach (var el in decls[meshIdx])
            {
                if (el.Usage == 1 && bwStream == 255)
                {
                    bwStream = el.Stream;
                    bwOff = el.Offset;
                    bwType = el.Type;
                }
                else if (el.Usage == 2 && biStream == 255)
                {
                    biStream = el.Stream;
                    biOff = el.Offset;
                }
            }

            if (bwStream == 255 || biStream == 255 ||
                bwStream >= rm.Vbo.Length || biStream >= rm.Vbo.Length ||
                rm.Stride[bwStream] == 0 || rm.Stride[biStream] == 0)
            {
                continue;
            }

            anyBlendDecl = true;
            var seenLocal = new bool[bt.Length];
            var seenCount = 0;
            var bwBase = vtxBaseRaw + (int)rm.Vbo[bwStream] + bwOff;
            var biBase = vtxBaseRaw + (int)rm.Vbo[biStream] + biOff;
            int bwStride = rm.Stride[bwStream];
            int biStride = rm.Stride[biStream];

            for (var vi = 0; vi < rm.VCount; vi++)
            {
                var biPtr = biBase + vi * biStride;
                var bwPtr = bwBase + vi * bwStride;
                if (biPtr < 0 || biPtr + 4 > span.Length || bwPtr < 0 || bwPtr + 4 > span.Length)
                    continue;

                var (w0, w1, w2, w3) = ReadBlendWeights4(span, bwPtr, bwType);
                if (w0 > 0.001f) { var idx = span[biPtr]; if (idx < bt.Length && !seenLocal[idx]) { seenLocal[idx] = true; seenCount++; } }
                if (w1 > 0.001f) { var idx = span[biPtr + 1]; if (idx < bt.Length && !seenLocal[idx]) { seenLocal[idx] = true; seenCount++; } }
                if (w2 > 0.001f) { var idx = span[biPtr + 2]; if (idx < bt.Length && !seenLocal[idx]) { seenLocal[idx] = true; seenCount++; } }
                if (w3 > 0.001f) { var idx = span[biPtr + 3]; if (idx < bt.Length && !seenLocal[idx]) { seenLocal[idx] = true; seenCount++; } }

                if (seenCount >= bt.Length)
                    break;
            }

            for (var k = 0; k < bt.Length; k++)
            {
                if (!seenLocal[k])
                    continue;
                var gIdx = bt[k];
                if (gIdx < boneNames.Length && !string.IsNullOrWhiteSpace(boneNames[gIdx]))
                    weightedBones.Add(boneNames[gIdx]);
            }
        }

        if (weightedBones.Count > 0)
            return weightedBones;

        if (!anyBlendDecl && boneNames.Length > 0)
        {
            foreach (var bn in boneNames)
            {
                if (!string.IsNullOrWhiteSpace(bn))
                    weightedBones.Add(bn);
            }
            return weightedBones.Count > 0 ? weightedBones : null;
        }

        return null;
    }

    private static (float W0, float W1, float W2, float W3) ReadBlendWeights4(ReadOnlySpan<byte> span, int off, byte type)
    {
        switch (type)
        {
            case 8 when off + 4 <= span.Length:
                return (span[off] / 255f, span[off + 1] / 255f, span[off + 2] / 255f, span[off + 3] / 255f);
            case 5 when off + 4 <= span.Length:
                return (span[off], span[off + 1], span[off + 2], span[off + 3]);
            case 14 when off + 8 <= span.Length:
                return (
                    (float)BitConverter.UInt16BitsToHalf(System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(span[off..])),
                    (float)BitConverter.UInt16BitsToHalf(System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(span[(off + 2)..])),
                    (float)BitConverter.UInt16BitsToHalf(System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(span[(off + 4)..])),
                    (float)BitConverter.UInt16BitsToHalf(System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(span[(off + 6)..])));
            case 13 when off + 4 <= span.Length:
                return (
                    (float)BitConverter.UInt16BitsToHalf(System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(span[off..])),
                    (float)BitConverter.UInt16BitsToHalf(System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(span[(off + 2)..])),
                    0f, 0f);
            case 3 when off + 16 <= span.Length:
                return (
                    System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(span[off..]),
                    System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(span[(off + 4)..]),
                    System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(span[(off + 8)..]),
                    System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(span[(off + 12)..]));
            case 2 when off + 12 <= span.Length:
                return (
                    System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(span[off..]),
                    System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(span[(off + 4)..]),
                    System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(span[(off + 8)..]),
                    0f);
            default:
                return (0f, 0f, 0f, 0f);
        }
    }

    private static string ReadNullTerminatedAscii(ReadOnlySpan<byte> data, int offset, int maxLen)
    {
        if ((uint)offset >= (uint)data.Length)
            return string.Empty;
        var limit = Math.Min(data.Length - offset, maxLen);
        var len = 0;
        while (len < limit && data[offset + len] != 0)
            len++;
        return len > 0 ? Encoding.ASCII.GetString(data.Slice(offset, len)) : string.Empty;
    }

    public static ParsedPhybSummary ParsePhybSummary(byte[] bytes)
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        if (bytes.Length < 16)
        {
            errors.Add($"PHYB file is only {bytes.Length} bytes long.");
            return new ParsedPhybSummary(0, [], [], [], errors, warnings);
        }

        var ptrSizes = new List<int>();
        var sdkVersions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var referencedBones = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var scanPos = 0;
        var packCount = 0;
        while (scanPos <= bytes.Length - 16)
        {
            var hkxOff = FindHavokMagicOffset(bytes, scanPos, bytes.Length - 16);
            if (hkxOff < 0)
                break;

            packCount++;
            var ctx = ParsePackfile(bytes, hkxOff);
            if (ctx is null)
            {
                errors.Add($"Embedded Havok physics packfile at +0x{hkxOff:X} failed to parse.");
                scanPos = hkxOff + 8;
                continue;
            }

            ptrSizes.Add(ctx.PointerSize);
            if (!string.IsNullOrWhiteSpace(ctx.SdkVersion))
                sdkVersions.Add(ctx.SdkVersion);

            if (ctx.PointerSize != 8)
                errors.Add($"32-bit Havok PHYB packfile at +0x{hkxOff:X} (pointer size {ctx.PointerSize}B) — CRASH RISK.");
            else if (!string.IsNullOrWhiteSpace(ctx.SdkVersion) && !ctx.SdkVersion.Contains("2014", StringComparison.OrdinalIgnoreCase))
                warnings.Add($"PHYB packfile uses non-Dawntrail Havok SDK '{ctx.SdkVersion}'.");

            foreach (var skel in ExtractSkeletons(ctx, validate: false))
            {
                foreach (var bn in skel.BoneNames)
                {
                    if (!string.IsNullOrWhiteSpace(bn))
                        referencedBones.Add(bn);
                }
            }

            // Also scan null-terminated ASCII bone names pointed into __data__
            foreach (var targetRel in ctx.PointerTargets.Values)
            {
                var abs = ctx.DataSectionStart + targetRel;
                if (abs < ctx.DataSectionStart || abs >= ctx.DataSectionEnd)
                    continue;
                var s = ReadNullTerminatedAscii(bytes, abs, 64);
                if (LooksLikeFfxivBoneName(s))
                    referencedBones.Add(s);
            }

            scanPos = Math.Max(hkxOff + 64, ctx.DataSectionEnd);
        }

        if (packCount == 0)
            errors.Add("Missing Havok physics packfile signature inside .phyb file.");

        return new ParsedPhybSummary(
            packCount,
            [.. ptrSizes],
            [.. sdkVersions],
            [.. referencedBones],
            errors,
            warnings);
    }

}
