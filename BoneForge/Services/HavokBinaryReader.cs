using System.Numerics;
using System.Text;

namespace BoneForge.Services;

/// <summary>
/// Pure managed FFXIV Havok (.sklb / .pap / .hkx) packfile parser and spline animation sampler.
/// Supports both 32-bit legacy and 64-bit modern FFXIV Havok packfiles without touching native C++ vtables
/// or allocating Havok memory objects inside the game process.
/// </summary>
public static class HavokBinaryReader
{
    public sealed record ParsedSklbData(
        string[] BoneNames,
        short[] ParentIndices,
        Vector3[] RefTranslations,
        Quaternion[] RefRotations,
        Vector3[] RefScales,
        Quaternion[] RefModelRotations,
        Dictionary<string, int> IndexByName,
        List<string> StructuralErrors,
        List<string> StructuralWarnings,
        int HavokPointerSize = 8,
        string HavokSdkVersion = "",
        string SkeletonName = "",
        int FloatSlotCount = 0,
        string[]? FloatSlotNames = null);

    public readonly record struct PapHeaderInfo(
        bool IsPap,
        int Version,
        short AnimationCount,
        short ModelId,
        byte ModelType,
        byte Variant,
        uint InfoOffset,
        uint HavokPosition,
        uint FooterPosition);

    public sealed record ParsedPapAnimationEntry(
        string Name,
        int HavokIndex,
        string OriginalSkeletonName,
        float Duration,
        int TransformTrackCount,
        int FloatTrackCount,
        short[] TransformTrackToBoneIndices,
        short MaxBoneIndex,
        int AnimationType,
        DecodedAnimationTrack? DecodedTrack,
        bool HasNullAnimation = false,
        bool DecodeFailed = false,
        short[]? FloatTrackToFloatSlotIndices = null,
        short[]? PartitionIndices = null);

    public sealed record ParsedPapData(
        int HavokPointerSize,
        List<ParsedSklbData> EmbeddedSkeletons,
        List<ParsedPapAnimationEntry> Animations,
        List<string> ParseErrors,
        byte PapModelType = 0,
        short PapModelId = 0,
        byte PapVariant = 0,
        string HavokSdkVersion = "");

    public sealed record ParsedMdlSummary(
        uint Version,
        ushort MeshCount,
        ushort BoneCount,
        ushort MaterialCount,
        ushort ShapeCount,
        string[] BoneNames,
        string[] MaterialNames,
        List<string> Errors,
        List<string> Warnings);

    public sealed record ParsedPhybSummary(
        int PackfileCount,
        int[] PointerSizes,
        string[] SdkVersions,
        string[] ReferencedBoneNames,
        List<string> Errors,
        List<string> Warnings);

    public sealed class DecodedTransformTrack
    {
        public float[] KnotValues = [];
        public int Degree;
        public byte PosMask;
        public byte RotMask;
        public byte ScaleMask;

        public Vector3 StaticTranslation;
        public Quaternion StaticRotation = Quaternion.Identity;
        public Vector3 StaticScale = Vector3.One;

        public Vector3[] ControlTranslations = [];
        public Quaternion[] ControlRotations = [];
        public Vector3[] ControlScales = [];

        public float[] PosKnots = [];
        public int PosDegree;
        public float[] RotKnots = [];
        public int RotDegree;
        public float[] ScaleKnots = [];
        public int ScaleDegree;
    }

    public sealed class DecodedSplineBlock
    {
        public required DecodedTransformTrack[] Tracks { get; init; }
    }

    public sealed class DecodedAnimationTrack
    {
        public float Duration { get; init; }
        public int AnimationType { get; init; }
        public int NumTransformTracks { get; init; }

        // Type == 1 (InterleavedUncompressed)
        public int UncompressedFrameCount { get; init; }
        public Vector3[] UncompressedTrans { get; init; } = [];
        public Quaternion[] UncompressedRots { get; init; } = [];
        public Vector3[] UncompressedScales { get; init; } = [];

        // Type == 3 (SplineCompressed)
        public int NumFrames { get; init; }
        public float BlockDuration { get; init; }
        public float BlockInvDuration { get; init; }
        public float FrameDuration { get; init; }
        public DecodedSplineBlock[] Blocks { get; init; } = [];

        public (Vector3 Translation, Quaternion Rotation, Vector3 Scale) SampleTrack(int trackIndex, float timeSeconds)
        {
            if (trackIndex < 0 || trackIndex >= NumTransformTracks)
                return (Vector3.Zero, Quaternion.Identity, Vector3.One);

            if (AnimationType == 1 && UncompressedFrameCount > 0)
            {
                var tNorm = Duration > 0.0001f ? Math.Clamp(timeSeconds / Duration, 0f, 1f) : 0f;
                var frameF = tNorm * Math.Max(0, UncompressedFrameCount - 1);
                var f0 = Math.Clamp((int)MathF.Floor(frameF), 0, UncompressedFrameCount - 1);
                var f1 = Math.Clamp(f0 + 1, 0, UncompressedFrameCount - 1);
                var alpha = frameF - f0;

                var idx0 = f0 * NumTransformTracks + trackIndex;
                var idx1 = f1 * NumTransformTracks + trackIndex;
                if (idx0 >= UncompressedTrans.Length || idx1 >= UncompressedTrans.Length)
                    return (Vector3.Zero, Quaternion.Identity, Vector3.One);

                var tr = Vector3.Lerp(UncompressedTrans[idx0], UncompressedTrans[idx1], alpha);
                var rot = Quaternion.Slerp(UncompressedRots[idx0], UncompressedRots[idx1], alpha);
                var sc = Vector3.Lerp(UncompressedScales[idx0], UncompressedScales[idx1], alpha);
                return (tr, NormalizeSafe(rot), sc);
            }

            if (AnimationType == 3 && Blocks.Length > 0)
            {
                var safeTime = Duration > 0.0001f ? Math.Clamp(timeSeconds, 0f, Duration) : 0f;
                var bIdx = BlockInvDuration > 0f
                    ? Math.Clamp((int)MathF.Floor(safeTime * BlockInvDuration), 0, Blocks.Length - 1)
                    : 0;
                var block = Blocks[bIdx];
                if (trackIndex >= block.Tracks.Length)
                    return (Vector3.Zero, Quaternion.Identity, Vector3.One);

                var localTime = Math.Max(0f, safeTime - bIdx * BlockDuration);
                var u = FrameDuration > 0.00001f ? localTime / FrameDuration : 0f;
                return SampleSplineTrack(block.Tracks[trackIndex], u);
            }

            return (Vector3.Zero, Quaternion.Identity, Vector3.One);
        }

        private static (Vector3 Translation, Quaternion Rotation, Vector3 Scale) SampleSplineTrack(
            DecodedTransformTrack tr,
            float u)
        {
            var trans = tr.ControlTranslations.Length > 0
                ? EvaluateVec3Spline(tr.ControlTranslations, tr.PosKnots, tr.PosDegree, u)
                : tr.StaticTranslation;

            var rot = tr.ControlRotations.Length > 0
                ? EvaluateQuatSpline(tr.ControlRotations, tr.RotKnots, tr.RotDegree, u)
                : tr.StaticRotation;

            var scale = tr.ControlScales.Length > 0
                ? EvaluateVec3Spline(tr.ControlScales, tr.ScaleKnots, tr.ScaleDegree, u)
                : tr.StaticScale;

            return (SanitizeVec(trans, Vector3.Zero), NormalizeSafe(rot), SanitizeVec(scale, Vector3.One));
        }

        private static Vector3 EvaluateVec3Spline(Vector3[] cps, float[] knots, int degree, float u)
        {
            if (cps.Length == 0)
                return Vector3.Zero;
            if (cps.Length == 1 || knots.Length < cps.Length + degree + 1 || degree <= 0)
                return cps[0];

            var n = cps.Length - 1;
            if (u <= knots[degree])
                return cps[0];
            if (u >= knots[n + 1])
                return cps[n];

            var k = FindKnotSpan(n, degree, u, knots);
            Span<Vector3> d = degree <= 8 ? stackalloc Vector3[degree + 1] : new Vector3[degree + 1];
            for (var j = 0; j <= degree; j++)
            {
                var idx = Math.Clamp(j + k - degree, 0, n);
                d[j] = cps[idx];
            }

            for (var r = 1; r <= degree; r++)
            {
                for (var j = degree; j >= r; j--)
                {
                    var left = knots[j + k - degree];
                    var right = knots[j + 1 + k - r];
                    var denom = right - left;
                    var alpha = MathF.Abs(denom) > 1e-6f ? Math.Clamp((u - left) / denom, 0f, 1f) : 0f;
                    d[j] = Vector3.Lerp(d[j - 1], d[j], alpha);
                }
            }

            return d[degree];
        }

        private static Quaternion EvaluateQuatSpline(Quaternion[] cps, float[] knots, int degree, float u)
        {
            if (cps.Length == 0)
                return Quaternion.Identity;
            if (cps.Length == 1 || knots.Length < cps.Length + degree + 1 || degree <= 0)
                return NormalizeSafe(cps[0]);

            var n = cps.Length - 1;
            if (u <= knots[degree])
                return NormalizeSafe(cps[0]);
            if (u >= knots[n + 1])
                return NormalizeSafe(cps[n]);

            var k = FindKnotSpan(n, degree, u, knots);
            Span<Quaternion> d = degree <= 8 ? stackalloc Quaternion[degree + 1] : new Quaternion[degree + 1];
            for (var j = 0; j <= degree; j++)
            {
                var idx = Math.Clamp(j + k - degree, 0, n);
                var q = NormalizeSafe(cps[idx]);
                if (j > 0 && Quaternion.Dot(d[0], q) < 0f)
                    q = -q;
                d[j] = q;
            }

            for (var r = 1; r <= degree; r++)
            {
                for (var j = degree; j >= r; j--)
                {
                    var left = knots[j + k - degree];
                    var right = knots[j + 1 + k - r];
                    var denom = right - left;
                    var alpha = MathF.Abs(denom) > 1e-6f ? Math.Clamp((u - left) / denom, 0f, 1f) : 0f;
                    var q0 = d[j - 1];
                    var q1 = d[j];
                    if (Quaternion.Dot(q0, q1) < 0f)
                        q1 = -q1;
                    d[j] = NormalizeSafe(Quaternion.Lerp(q0, q1, alpha));
                }
            }

            return NormalizeSafe(d[degree]);
        }

        private static int FindKnotSpan(int n, int degree, float u, float[] knots)
        {
            if (u >= knots[n + 1])
                return n;

            var low = degree;
            var high = n + 1;
            var mid = (low + high) >> 1;
            var guard = 0;
            while ((u < knots[mid] || u >= knots[mid + 1]) && guard++ < 64)
            {
                if (u < knots[mid])
                    high = mid;
                else
                    low = mid;
                mid = (low + high) >> 1;
                if (low + 1 >= high)
                    break;
            }
            return Math.Clamp(mid, degree, n);
        }
    }

    private sealed class PackfileContext
    {
        public required byte[] Data { get; init; }
        public required int PointerSize { get; init; }
        public string SdkVersion { get; init; } = string.Empty;
        public required int ClassSectionStart { get; init; }
        public required int DataSectionStart { get; init; }
        public required int DataSectionEnd { get; init; }
        public required Dictionary<int, int> PointerTargets { get; init; }
        public required List<(int DataOffset, string ClassName)> VirtualObjects { get; init; }
    }

    public static ParsedSklbData? ParseSklb(byte[] bytes)
    {
        if (bytes.Length < 0x50)
            return null;

        var hkxOff = FindHavokMagicOffset(bytes, maxScan: Math.Min(bytes.Length - 64, 0x400));
        if (hkxOff < 0)
            return null;

        var ctx = ParsePackfile(bytes, hkxOff);
        if (ctx is null)
            return null;

        var skeletons = ExtractSkeletons(ctx, validate: true);
        if (skeletons.Count > 0)
            return skeletons[0];

        return new ParsedSklbData(
            [], [], [], [], [], [],
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase),
            ["Havok packfile contains no hkaSkeleton object."],
            [],
            ctx.PointerSize,
            ctx.SdkVersion);
    }

    public static PapHeaderInfo ReadPapHeader(byte[] bytes)
    {
        if (bytes.Length < 0x1A ||
            bytes[0] != (byte)'p' ||
            bytes[1] != (byte)'a' ||
            bytes[2] != (byte)'p' ||
            bytes[3] != (byte)' ')
        {
            return default;
        }

        // Standard FFXIV PAP header:
        // +0x00 magic ("pap "), +0x04 version (int32),
        // +0x08 numAnimations (int16), +0x0A modelId (int16),
        // +0x0C modelType (byte: 0=Human,1=Monster,2=DemiHuman,3=Weapon), +0x0D variant (byte),
        // +0x0E infoOffset (uint32), +0x12 havokPosition (uint32), +0x16 footerPosition (uint32)
        return new PapHeaderInfo(
            IsPap: true,
            Version: BitConverter.ToInt32(bytes, 0x04),
            AnimationCount: BitConverter.ToInt16(bytes, 0x08),
            ModelId: BitConverter.ToInt16(bytes, 0x0A),
            ModelType: bytes[0x0C],
            Variant: bytes[0x0D],
            InfoOffset: BitConverter.ToUInt32(bytes, 0x0E),
            HavokPosition: BitConverter.ToUInt32(bytes, 0x12),
            FooterPosition: BitConverter.ToUInt32(bytes, 0x16));
    }

    public static ParsedPapData? ParsePap(byte[] bytes, bool decodeAnimations = false)
    {
        var parseErrors = new List<string>();
        if (bytes.Length < 0x1A)
        {
            parseErrors.Add($"PAP buffer too small ({bytes.Length} bytes).");
            return new ParsedPapData(8, [], [], parseErrors);
        }

        var animNames = new List<(string Name, ushort HavokIdx)>();
        var header = ReadPapHeader(bytes);
        int hkxOff;

        if (header.IsPap)
        {
            if (header.AnimationCount <= 0 || header.AnimationCount > 4096)
                parseErrors.Add($"Suspicious animation entry count in PAP header: {header.AnimationCount}.");

            for (var i = 0; i < Math.Clamp((int)header.AnimationCount, 0, 2048); i++)
            {
                var entryOff = (int)header.InfoOffset + i * 40;
                if (entryOff < 0 || entryOff + 40 > bytes.Length)
                {
                    parseErrors.Add($"PAP animation header entry {i} extends beyond file length.");
                    break;
                }

                var rawName = ReadNullTerminatedAscii(bytes, entryOff, 32);
                var havokIdx = BitConverter.ToUInt16(bytes, entryOff + 34);
                animNames.Add((rawName, havokIdx));
            }

            hkxOff = header.HavokPosition < bytes.Length
                ? FindHavokMagicOffset(bytes, startOffset: (int)header.HavokPosition, maxScan: Math.Min(bytes.Length, (int)header.HavokPosition + 64))
                : -1;
            if (hkxOff < 0)
                hkxOff = FindHavokMagicOffset(bytes, maxScan: Math.Min(bytes.Length - 64, 0x20000));
        }
        else
        {
            hkxOff = FindHavokMagicOffset(bytes, maxScan: Math.Min(bytes.Length - 64, 0x1000));
        }

        if (hkxOff < 0)
        {
            parseErrors.Add("No Havok packfile signature (0x57E0E057 0x10C0C010) found in PAP.");
            return new ParsedPapData(8, [], [], parseErrors, header.ModelType, header.ModelId, header.Variant);
        }

        var ctx = ParsePackfile(bytes, hkxOff);
        if (ctx is null)
        {
            parseErrors.Add("Failed to parse Havok packfile sections/fixups.");
            return new ParsedPapData(8, [], [], parseErrors, header.ModelType, header.ModelId, header.Variant);
        }

        var skeletons = ExtractSkeletons(ctx, validate: false);
        var entries = ExtractPapBindingsAndAnimations(ctx, animNames, decodeAnimations, parseErrors);
        return new ParsedPapData(ctx.PointerSize, skeletons, entries, parseErrors, header.ModelType, header.ModelId, header.Variant, ctx.SdkVersion);
    }

    private static int FindHavokMagicOffset(byte[] bytes, int startOffset = 0, int maxScan = int.MaxValue)
    {
        var limit = Math.Min(bytes.Length - 16, maxScan);
        for (var i = Math.Max(0, startOffset); i <= limit; i++)
        {
            if (bytes[i] == 0x57 && bytes[i + 1] == 0xE0 && bytes[i + 2] == 0xE0 && bytes[i + 3] == 0x57 &&
                bytes[i + 4] == 0x10 && bytes[i + 5] == 0xC0 && bytes[i + 6] == 0xC0 && bytes[i + 7] == 0x10)
            {
                return i;
            }
        }
        return -1;
    }

    private static PackfileContext? ParsePackfile(byte[] bytes, int hkxOff)
    {
        if (hkxOff + 0x40 > bytes.Length)
            return null;

        var ptrSize = bytes[hkxOff + 0x10];
        var littleEndian = bytes[hkxOff + 0x11];
        if ((ptrSize != 4 && ptrSize != 8) || littleEndian != 1)
            return null;

        var sdkVersion = hkxOff + 0x38 <= bytes.Length
            ? ReadNullTerminatedAscii(bytes, hkxOff + 0x28, 16)
            : string.Empty;

        var numSections = BitConverter.ToInt32(bytes, hkxOff + 0x14);
        if (numSections <= 0 || numSections > 16)
            return null;

        // Locate section headers by scanning for "__classnames__\0" near +0x38..+0x90
        var sec0Off = FindAsciiString(bytes, "__classnames__"u8, hkxOff + 0x38, Math.Min(bytes.Length, hkxOff + 0x90));
        if (sec0Off < 0)
            return null;

        var secTypesOff = FindAsciiString(bytes, "__types__"u8, sec0Off + 20, Math.Min(bytes.Length, sec0Off + 0x100));
        var secDataOff = FindAsciiString(bytes, "__data__"u8, sec0Off + 20, Math.Min(bytes.Length, sec0Off + 0x180));
        if (secDataOff < 0)
            return null;

        var headerStride = secTypesOff > sec0Off ? secTypesOff - sec0Off : (secDataOff - sec0Off) / Math.Max(1, numSections - 1);
        if (headerStride < 48 || headerStride > 96)
            headerStride = 64;

        int? classSecStart = null;
        int? dataSecStart = null;
        int dataLocalRel = 0, dataGlobalRel = 0, dataVirtualRel = 0, dataExportsRel = 0, dataEndRel = 0;

        for (var s = 0; s < numSections; s++)
        {
            var shOff = sec0Off + s * headerStride;
            if (shOff + 48 > bytes.Length)
                break;

            var tag = ReadNullTerminatedAscii(bytes, shOff, 19);
            var absStart = hkxOff + (int)BitConverter.ToUInt32(bytes, shOff + 20);
            var localOff = (int)BitConverter.ToUInt32(bytes, shOff + 24);
            var globalOff = (int)BitConverter.ToUInt32(bytes, shOff + 28);
            var virtualOff = (int)BitConverter.ToUInt32(bytes, shOff + 32);
            var exportsOff = (int)BitConverter.ToUInt32(bytes, shOff + 36);
            var endOff = (int)BitConverter.ToUInt32(bytes, shOff + 44);

            if (string.Equals(tag, "__classnames__", StringComparison.Ordinal))
            {
                classSecStart = absStart;
            }
            else if (string.Equals(tag, "__data__", StringComparison.Ordinal))
            {
                dataSecStart = absStart;
                dataLocalRel = localOff;
                dataGlobalRel = globalOff;
                dataVirtualRel = virtualOff;
                dataExportsRel = exportsOff;
                dataEndRel = endOff;
            }
        }

        if (classSecStart is null || dataSecStart is null)
            return null;

        var ds = dataSecStart.Value;
        var ptrTargets = new Dictionary<int, int>(256);

        // Local fixups: (uint32 src, uint32 dst) inside __data__
        var localStart = ds + dataLocalRel;
        var localEnd = Math.Min(bytes.Length, ds + dataGlobalRel);
        for (var p = localStart; p + 8 <= localEnd; p += 8)
        {
            var src = BitConverter.ToUInt32(bytes, p);
            var dst = BitConverter.ToUInt32(bytes, p + 4);
            if (src == 0xFFFFFFFF)
                break;
            ptrTargets[(int)src] = (int)dst;
        }

        // Global fixups: (uint32 src, uint32 dstSecIdx, uint32 dstOff)
        var globalStart = ds + dataGlobalRel;
        var globalEnd = Math.Min(bytes.Length, ds + dataVirtualRel);
        var dataSecIdx = numSections - 1;
        for (var s = 0; s < numSections; s++)
        {
            var shOff = sec0Off + s * headerStride;
            if (shOff + 19 <= bytes.Length && ReadNullTerminatedAscii(bytes, shOff, 19) == "__data__")
            {
                dataSecIdx = s;
                break;
            }
        }

        for (var p = globalStart; p + 12 <= globalEnd; p += 12)
        {
            var src = BitConverter.ToUInt32(bytes, p);
            var secIdx = BitConverter.ToUInt32(bytes, p + 4);
            var dst = BitConverter.ToUInt32(bytes, p + 8);
            if (src == 0xFFFFFFFF)
                break;
            if (secIdx == dataSecIdx)
                ptrTargets[(int)src] = (int)dst;
        }

        // Virtual fixups: (uint32 dataOff, uint32 classSecIdx, uint32 classNameOff)
        var virtStart = ds + dataVirtualRel;
        var virtEnd = Math.Min(bytes.Length, ds + Math.Max(dataExportsRel, dataEndRel));
        var virtObjs = new List<(int DataOffset, string ClassName)>();
        var cs = classSecStart.Value;

        for (var p = virtStart; p + 12 <= virtEnd; p += 12)
        {
            var dataOff = BitConverter.ToUInt32(bytes, p);
            var secIdx = BitConverter.ToUInt32(bytes, p + 4);
            var nameOff = BitConverter.ToUInt32(bytes, p + 8);
            if (dataOff == 0xFFFFFFFF)
                break;
            _ = secIdx;
            var nameAbs = cs + (int)nameOff;
            if (nameAbs >= 0 && nameAbs < bytes.Length)
            {
                var clsName = ReadNullTerminatedAscii(bytes, nameAbs, 96);
                if (!string.IsNullOrEmpty(clsName))
                    virtObjs.Add(((int)dataOff, clsName));
            }
        }

        return new PackfileContext
        {
            Data = bytes,
            PointerSize = ptrSize,
            SdkVersion = sdkVersion,
            ClassSectionStart = cs,
            DataSectionStart = ds,
            DataSectionEnd = Math.Min(bytes.Length, ds + Math.Max(dataLocalRel, dataEndRel)),
            PointerTargets = ptrTargets,
            VirtualObjects = virtObjs,
        };
    }

    private static List<ParsedSklbData> ExtractSkeletons(PackfileContext ctx, bool validate)
    {
        var results = new List<ParsedSklbData>();
        var pSize = ctx.PointerSize;

        foreach (var (objRel, clsName) in ctx.VirtualObjects)
        {
            if (!string.Equals(clsName, "hkaSkeleton", StringComparison.Ordinal))
                continue;

            var errors = new List<string>();
            var warnings = new List<string>();

            // hkaSkeleton layout:
            // +0..+2*pSize: hkReferencedObject
            // +2*pSize: m_name (hkStringPtr)
            // +3*pSize: m_parentIndices (hkArray<int16>)
            // +3*pSize + hkArraySize: m_bones (hkArray<hkaBone>)
            // +3*pSize + 2*hkArraySize: m_referencePose (hkArray<hkQsTransformf>)
            var hkArrSize = pSize + 8;
            var skelName = ReadStringPtr(ctx, objRel + 2 * pSize);
            var parentsArrRel = objRel + 3 * pSize;
            var bonesArrRel = parentsArrRel + hkArrSize;
            var refPoseArrRel = bonesArrRel + hkArrSize;
            var floatSlotsArrRel = refPoseArrRel + 2 * hkArrSize;

            var (parentsDataRel, parentsLen) = ReadArray(ctx, parentsArrRel);
            var (bonesDataRel, bonesLen) = ReadArray(ctx, bonesArrRel);
            var (refPoseDataRel, refPoseLen) = ReadArray(ctx, refPoseArrRel);
            var (floatSlotsDataRel, floatSlotsLen) = ReadArray(ctx, floatSlotsArrRel);

            var boneCount = Math.Clamp(bonesLen, 0, 2048);
            if (bonesLen < 0 || bonesLen > 2048)
                errors.Add($"Invalid hkaSkeleton bone count: {bonesLen}.");
            if (boneCount == 0)
                errors.Add("hkaSkeleton contains zero bones.");
            if (validate && !string.IsNullOrEmpty(ctx.SdkVersion) && !ctx.SdkVersion.Contains("2014", StringComparison.OrdinalIgnoreCase))
                warnings.Add($"Non-Dawntrail Havok SDK header '{ctx.SdkVersion}' (Dawntrail uses hk_2014.1.0-r1).");

            var names = new string[boneCount];
            var parents = new short[boneCount];
            var refTrans = new Vector3[boneCount];
            var refRots = new Quaternion[boneCount];
            var refScales = new Vector3[boneCount];
            var refModelRots = new Quaternion[boneCount];
            var indexByName = new Dictionary<string, int>(boneCount, StringComparer.OrdinalIgnoreCase);

            var hkaBoneStride = pSize == 8 ? 16 : 8;
            for (var i = 0; i < boneCount; i++)
            {
                var boneRel = bonesDataRel >= 0 ? bonesDataRel + i * hkaBoneStride : -1;
                var name = boneRel >= 0 ? ReadStringPtr(ctx, boneRel) : $"bone_{i}";
                names[i] = string.IsNullOrWhiteSpace(name) ? $"bone_{i}" : name;
                indexByName.TryAdd(names[i], i);

                short pIdx = -1;
                if (parentsDataRel >= 0 && i < parentsLen)
                {
                    var absP = ctx.DataSectionStart + parentsDataRel + i * 2;
                    if (absP + 2 <= ctx.Data.Length)
                        pIdx = BitConverter.ToInt16(ctx.Data, absP);
                }
                parents[i] = pIdx;

                if (validate && (pIdx < -1 || pIdx >= boneCount || pIdx == i))
                    errors.Add($"Bone '{names[i]}' [{i}] has invalid parent index {pIdx} (boneCount={boneCount}).");

                var tr = Vector3.Zero;
                var rot = Quaternion.Identity;
                var sc = Vector3.One;
                if (refPoseDataRel >= 0 && i < refPoseLen)
                {
                    var absRp = ctx.DataSectionStart + refPoseDataRel + i * 48;
                    if (absRp + 48 <= ctx.Data.Length)
                    {
                        tr = new Vector3(
                            BitConverter.ToSingle(ctx.Data, absRp + 0),
                            BitConverter.ToSingle(ctx.Data, absRp + 4),
                            BitConverter.ToSingle(ctx.Data, absRp + 8));
                        rot = NormalizeSafe(new Quaternion(
                            BitConverter.ToSingle(ctx.Data, absRp + 16),
                            BitConverter.ToSingle(ctx.Data, absRp + 20),
                            BitConverter.ToSingle(ctx.Data, absRp + 24),
                            BitConverter.ToSingle(ctx.Data, absRp + 28)));
                        sc = new Vector3(
                            BitConverter.ToSingle(ctx.Data, absRp + 32),
                            BitConverter.ToSingle(ctx.Data, absRp + 36),
                            BitConverter.ToSingle(ctx.Data, absRp + 40));

                        if (validate && (!float.IsFinite(tr.X) || !float.IsFinite(tr.Y) || !float.IsFinite(tr.Z) ||
                                         !float.IsFinite(sc.X) || !float.IsFinite(sc.Y) || !float.IsFinite(sc.Z)))
                        {
                            errors.Add($"Bone '{names[i]}' [{i}] has non-finite ReferencePose values.");
                        }
                    }
                }
                refTrans[i] = tr;
                refRots[i] = rot;
                refScales[i] = sc;
            }

            if (validate && parentsLen != boneCount)
                warnings.Add($"ParentIndices length ({parentsLen}) differs from Bones length ({boneCount}).");
            if (validate && refPoseLen != boneCount)
                errors.Add($"ReferencePose length ({refPoseLen}) differs from Bones length ({boneCount}).");

            var state = new byte[boneCount];
            Quaternion EvalModelRot(int idx)
            {
                if (state[idx] == 2) return refModelRots[idx];
                if (state[idx] == 1)
                {
                    if (validate)
                        errors.Add($"Parent cycle detected involving bone '{names[idx]}' [{idx}].");
                    return refRots[idx];
                }
                state[idx] = 1;
                var p = parents[idx];
                var q = p >= 0 && p < boneCount && p != idx
                    ? NormalizeSafe(EvalModelRot(p) * refRots[idx])
                    : refRots[idx];
                refModelRots[idx] = q;
                state[idx] = 2;
                return q;
            }

            for (var i = 0; i < boneCount; i++)
                EvalModelRot(i);

            var safeFloatSlots = Math.Clamp(floatSlotsLen, 0, 1024);
            var floatSlotNames = safeFloatSlots > 0 ? new string[safeFloatSlots] : Array.Empty<string>();
            for (var f = 0; f < safeFloatSlots; f++)
            {
                floatSlotNames[f] = floatSlotsDataRel >= 0
                    ? ReadStringPtr(ctx, floatSlotsDataRel + f * pSize)
                    : string.Empty;
            }

            results.Add(new ParsedSklbData(
                names,
                parents,
                refTrans,
                refRots,
                refScales,
                refModelRots,
                indexByName,
                errors,
                warnings,
                ctx.PointerSize,
                ctx.SdkVersion,
                skelName,
                Math.Max(0, floatSlotsLen),
                floatSlotNames));
        }

        return results;
    }

    private static List<ParsedPapAnimationEntry> ExtractPapBindingsAndAnimations(
        PackfileContext ctx,
        List<(string Name, ushort HavokIdx)> papHeaderEntries,
        bool decodeAnimations,
        List<string> parseErrors)
    {
        var pSize = ctx.PointerSize;
        var hkArrSize = pSize + 8;
        var results = new List<ParsedPapAnimationEntry>();

        // Locate hkaAnimationContainer to preserve official binding order
        var bindingRels = new List<int>();
        var animContainerRel = ctx.VirtualObjects
            .FirstOrDefault(v => string.Equals(v.ClassName, "hkaAnimationContainer", StringComparison.Ordinal))
            .DataOffset;

        var hasContainer = ctx.VirtualObjects.Any(v =>
            string.Equals(v.ClassName, "hkaAnimationContainer", StringComparison.Ordinal));
        if (hasContainer)
        {
            // hkaAnimationContainer:
            // +2*pSize: Skeletons (hkArray)
            // +2*pSize + hkArrSize: Animations (hkArray)
            // +2*pSize + 2*hkArrSize: Bindings (hkArray<hkaAnimationBinding*>)
            var bindingsArrRel = animContainerRel + 2 * pSize + 2 * hkArrSize;
            var (bindingsDataRel, bindingsLen) = ReadArray(ctx, bindingsArrRel);
            if (bindingsDataRel >= 0 && bindingsLen > 0 && bindingsLen <= 4096)
            {
                for (var i = 0; i < bindingsLen; i++)
                {
                    if (ctx.PointerTargets.TryGetValue(bindingsDataRel + i * pSize, out var bRel))
                        bindingRels.Add(bRel);
                }
            }
        }

        if (bindingRels.Count == 0)
        {
            foreach (var v in ctx.VirtualObjects)
            {
                if (string.Equals(v.ClassName, "hkaAnimationBinding", StringComparison.Ordinal))
                    bindingRels.Add(v.DataOffset);
            }
        }

        var classByRel = new Dictionary<int, string>();
        foreach (var v in ctx.VirtualObjects)
            classByRel[v.DataOffset] = v.ClassName;

        var nameByHavokIdx = new Dictionary<int, string>();
        foreach (var (n, idx) in papHeaderEntries)
            nameByHavokIdx.TryAdd(idx, n);

        var decodedAnimCache = new Dictionary<int, DecodedAnimationTrack?>();

        for (var i = 0; i < bindingRels.Count; i++)
        {
            var bRel = bindingRels[i];
            var origSkelName = ReadStringPtr(ctx, bRel + 2 * pSize);
            var animPtrRel = bRel + 3 * pSize;
            var animRel = ctx.PointerTargets.TryGetValue(animPtrRel, out var ar) ? ar : -1;

            var tracksArrRel = bRel + 4 * pSize;
            var floatTracksArrRel = tracksArrRel + hkArrSize;
            var partitionsArrRel = floatTracksArrRel + hkArrSize;
            var (tracksDataRel, tracksLen) = ReadArray(ctx, tracksArrRel);
            var (floatDataRel, floatLen) = ReadArray(ctx, floatTracksArrRel);
            var (partDataRel, partLen) = ReadArray(ctx, partitionsArrRel);

            var safeTrackLen = Math.Clamp(tracksLen, 0, 4096);
            if (tracksLen < 0 || tracksLen > 4096)
                parseErrors.Add($"Binding #{i} has invalid track count {tracksLen}.");

            var trackMap = new short[safeTrackLen];
            short maxBoneIdx = -1;
            for (var t = 0; t < safeTrackLen; t++)
            {
                if (tracksDataRel >= 0)
                {
                    var absT = ctx.DataSectionStart + tracksDataRel + t * 2;
                    if (absT + 2 <= ctx.Data.Length)
                    {
                        var v = BitConverter.ToInt16(ctx.Data, absT);
                        trackMap[t] = v;
                        if (v > maxBoneIdx)
                            maxBoneIdx = v;
                    }
                }
            }

            var safeFloatLen = Math.Clamp(floatLen, 0, 1024);
            var floatMap = safeFloatLen > 0 ? new short[safeFloatLen] : Array.Empty<short>();
            for (var f = 0; f < safeFloatLen; f++)
            {
                if (floatDataRel >= 0)
                {
                    var absF = ctx.DataSectionStart + floatDataRel + f * 2;
                    if (absF + 2 <= ctx.Data.Length)
                        floatMap[f] = BitConverter.ToInt16(ctx.Data, absF);
                }
            }

            var safePartLen = Math.Clamp(partLen, 0, 256);
            var partMap = safePartLen > 0 ? new short[safePartLen] : Array.Empty<short>();
            for (var p = 0; p < safePartLen; p++)
            {
                if (partDataRel >= 0)
                {
                    var absP = ctx.DataSectionStart + partDataRel + p * 2;
                    if (absP + 2 <= ctx.Data.Length)
                        partMap[p] = BitConverter.ToInt16(ctx.Data, absP);
                }
            }

            var animType = 0;
            var duration = 0f;
            var numTransformTracks = safeTrackLen;
            var numFloatTracks = 0;
            DecodedAnimationTrack? decodedTrack = null;
            var hasNullAnim = animRel < 0;
            var decodeFailed = false;

            if (animRel >= 0)
            {
                var absAnim = ctx.DataSectionStart + animRel;
                if (absAnim + 2 * pSize + 16 <= ctx.Data.Length)
                {
                    animType = BitConverter.ToInt32(ctx.Data, absAnim + 2 * pSize + 0);
                    duration = BitConverter.ToSingle(ctx.Data, absAnim + 2 * pSize + 4);
                    numTransformTracks = BitConverter.ToInt32(ctx.Data, absAnim + 2 * pSize + 8);
                    numFloatTracks = BitConverter.ToInt32(ctx.Data, absAnim + 2 * pSize + 12);
                }

                if (decodeAnimations)
                {
                    if (!decodedAnimCache.TryGetValue(animRel, out decodedTrack))
                    {
                        classByRel.TryGetValue(animRel, out var animCls);
                        decodedTrack = DecodeAnimationObject(ctx, animRel, animCls, animType, duration, numTransformTracks, numFloatTracks);
                        decodedAnimCache[animRel] = decodedTrack;
                    }

                    if (decodedTrack is null && numTransformTracks > 0)
                        decodeFailed = true;
                }
            }

            var animName = nameByHavokIdx.TryGetValue(i, out var foundName) && !string.IsNullOrWhiteSpace(foundName)
                ? foundName
                : $"anim_{i}";

            results.Add(new ParsedPapAnimationEntry(
                animName,
                i,
                origSkelName,
                float.IsFinite(duration) ? duration : 0f,
                numTransformTracks,
                numFloatTracks,
                trackMap,
                maxBoneIdx,
                animType,
                decodedTrack,
                hasNullAnim,
                decodeFailed,
                floatMap,
                partMap));
        }

        return results;
    }

    private static DecodedAnimationTrack? DecodeAnimationObject(
        PackfileContext ctx,
        int animRel,
        string? className,
        int animType,
        float duration,
        int numTransformTracks,
        int numFloatTracks)
    {
        if (numTransformTracks <= 0 || numTransformTracks > 2048 || !float.IsFinite(duration))
            return null;

        var pSize = ctx.PointerSize;
        // sizeof(hkaAnimation):
        // 64-bit: 0x38 (56 bytes)
        // 32-bit: 0x28 (40 bytes)
        var baseAnimSize = pSize == 8 ? 0x38 : 0x28;
        var hkArrSize = pSize + 8;

        if (animType == 1 || string.Equals(className, "hkaInterleavedUncompressedAnimation", StringComparison.Ordinal))
        {
            var (transDataRel, totalTransforms) = ReadArray(ctx, animRel + baseAnimSize);
            if (transDataRel < 0 || totalTransforms <= 0)
                return null;

            var frames = totalTransforms / numTransformTracks;
            if (frames <= 0 || frames > 32768)
                return null;

            var count = frames * numTransformTracks;
            var uTrans = new Vector3[count];
            var uRots = new Quaternion[count];
            var uScales = new Vector3[count];

            for (var i = 0; i < count; i++)
            {
                var absT = ctx.DataSectionStart + transDataRel + i * 48;
                if (absT + 48 > ctx.Data.Length)
                    break;

                uTrans[i] = new Vector3(
                    BitConverter.ToSingle(ctx.Data, absT + 0),
                    BitConverter.ToSingle(ctx.Data, absT + 4),
                    BitConverter.ToSingle(ctx.Data, absT + 8));
                uRots[i] = NormalizeSafe(new Quaternion(
                    BitConverter.ToSingle(ctx.Data, absT + 16),
                    BitConverter.ToSingle(ctx.Data, absT + 20),
                    BitConverter.ToSingle(ctx.Data, absT + 24),
                    BitConverter.ToSingle(ctx.Data, absT + 28)));
                uScales[i] = new Vector3(
                    BitConverter.ToSingle(ctx.Data, absT + 32),
                    BitConverter.ToSingle(ctx.Data, absT + 36),
                    BitConverter.ToSingle(ctx.Data, absT + 40));
            }

            return new DecodedAnimationTrack
            {
                Duration = duration,
                AnimationType = 1,
                NumTransformTracks = numTransformTracks,
                UncompressedFrameCount = frames,
                UncompressedTrans = uTrans,
                UncompressedRots = uRots,
                UncompressedScales = uScales,
            };
        }

        if (animType == 3 || string.Equals(className, "hkaSplineCompressedAnimation", StringComparison.Ordinal))
        {
            var absBase = ctx.DataSectionStart + animRel + baseAnimSize;
            // +0x00 numFrames, +0x04 numBlocks, +0x08 maxFramesPerBlock, +0x0C maskAndQuantSize,
            // +0x10 blockDuration, +0x14 blockInvDuration, +0x18 frameDuration
            // In 64-bit, array starts at +0x20 (aligned to 8: 0x38 + 0x20 = 0x58).
            // In 32-bit, array starts at +0x1C (0x28 + 0x1C = 0x44).
            if (absBase + 0x20 > ctx.Data.Length)
                return null;

            var numFrames = BitConverter.ToInt32(ctx.Data, absBase + 0x00);
            var numBlocks = BitConverter.ToInt32(ctx.Data, absBase + 0x04);
            var blockDuration = BitConverter.ToSingle(ctx.Data, absBase + 0x10);
            var blockInvDuration = BitConverter.ToSingle(ctx.Data, absBase + 0x14);
            var frameDuration = BitConverter.ToSingle(ctx.Data, absBase + 0x18);

            var arrStartRel = animRel + baseAnimSize + (pSize == 8 ? 0x20 : 0x1C);
            var (blockOffsetsRel, blockOffsetsLen) = ReadArray(ctx, arrStartRel);
            var (dataRel, dataLen) = ReadArray(ctx, arrStartRel + 4 * hkArrSize);

            if (blockOffsetsRel < 0 || dataRel < 0 || dataLen <= 0 || numBlocks <= 0 || numBlocks > 2048)
                return null;

            var absDataStart = ctx.DataSectionStart + dataRel;
            var absDataEnd = Math.Min(ctx.Data.Length, absDataStart + dataLen);
            if (absDataStart >= absDataEnd)
                return null;

            var decodedBlocks = new List<DecodedSplineBlock>(numBlocks);
            for (var b = 0; b < Math.Min(numBlocks, blockOffsetsLen); b++)
            {
                var offPos = ctx.DataSectionStart + blockOffsetsRel + b * 4;
                if (offPos + 4 > ctx.Data.Length)
                    break;
                var blockRelInData = (int)BitConverter.ToUInt32(ctx.Data, offPos);
                var blockAbsStart = absDataStart + blockRelInData;
                var blockAbsEnd = (b + 1 < Math.Min(numBlocks, blockOffsetsLen)) && (offPos + 8 <= ctx.Data.Length)
                    ? Math.Min(absDataEnd, absDataStart + (int)BitConverter.ToUInt32(ctx.Data, offPos + 4))
                    : absDataEnd;

                var block = DecodeSplineBlock(
                    ctx.Data,
                    blockAbsStart,
                    blockAbsEnd,
                    numTransformTracks,
                    numFloatTracks);
                decodedBlocks.Add(block);
            }

            if (decodedBlocks.Count == 0)
                return null;

            return new DecodedAnimationTrack
            {
                Duration = duration,
                AnimationType = 3,
                NumTransformTracks = numTransformTracks,
                NumFrames = numFrames,
                BlockDuration = blockDuration,
                BlockInvDuration = blockInvDuration,
                FrameDuration = frameDuration,
                Blocks = [.. decodedBlocks],
            };
        }

        return null;
    }

    private static DecodedSplineBlock DecodeSplineBlock(
        byte[] data,
        int start,
        int end,
        int numTransformTracks,
        int numFloatTracks)
    {
        var tracks = new DecodedTransformTrack[numTransformTracks];
        for (var i = 0; i < numTransformTracks; i++)
            tracks[i] = new DecodedTransformTrack();

        var pos = start;
        var masksEnd = pos + numTransformTracks * 4;
        if (masksEnd > end)
            return new DecodedSplineBlock { Tracks = tracks };

        var quantTypes = new byte[numTransformTracks];
        for (var t = 0; t < numTransformTracks; t++)
        {
            quantTypes[t] = data[pos + 0];
            tracks[t].PosMask = data[pos + 1];
            tracks[t].RotMask = data[pos + 2];
            tracks[t].ScaleMask = data[pos + 3];
            pos += 4;
        }

        // Skip float track masks (1 byte per float track), align to 4
        pos += Math.Max(0, numFloatTracks);
        pos = AlignUp(pos, 4);

        for (var t = 0; t < numTransformTracks && pos < end; t++)
        {
            var tr = tracks[t];
            var q = quantTypes[t];
            var posQuant = q & 0x03;
            var rotQuant = (q >> 2) & 0x0F;
            var scaleQuant = (q >> 6) & 0x03;

            // 1. Translation
            var (staticTrans, dynTrans, posKnots, posDeg) = ReadVec3SubTrack(data, ref pos, end, tr.PosMask, posQuant, Vector3.Zero);
            tr.StaticTranslation = staticTrans;
            tr.ControlTranslations = dynTrans;
            tr.PosKnots = posKnots;
            tr.PosDegree = posDeg;
            pos = AlignUp(pos, 4);

            // 2. Rotation
            var (staticRot, dynRot, rotKnots, rotDeg) = ReadQuatSubTrack(data, ref pos, end, tr.RotMask, rotQuant);
            tr.StaticRotation = staticRot;
            tr.ControlRotations = dynRot;
            tr.RotKnots = rotKnots;
            tr.RotDegree = rotDeg;
            pos = AlignUp(pos, 4);

            // 3. Scale
            var (staticScale, dynScale, scaleKnots, scaleDeg) = ReadVec3SubTrack(data, ref pos, end, tr.ScaleMask, scaleQuant, Vector3.One);
            tr.StaticScale = staticScale;
            tr.ControlScales = dynScale;
            tr.ScaleKnots = scaleKnots;
            tr.ScaleDegree = scaleDeg;
            pos = AlignUp(pos, 4);
        }

        return new DecodedSplineBlock { Tracks = tracks };
    }

    private static (Vector3 StaticVal, Vector3[] Cps, float[] Knots, int Degree) ReadVec3SubTrack(
        byte[] data,
        ref int pos,
        int end,
        byte mask,
        int scalarQuant,
        Vector3 defaultStatic)
    {
        var vStatic = defaultStatic;
        var hasSpline = (mask & 0x70) != 0;

        if ((mask & 0x01) != 0 && pos + 4 <= end) { vStatic.X = BitConverter.ToSingle(data, pos); pos += 4; }
        if ((mask & 0x02) != 0 && pos + 4 <= end) { vStatic.Y = BitConverter.ToSingle(data, pos); pos += 4; }
        if ((mask & 0x04) != 0 && pos + 4 <= end) { vStatic.Z = BitConverter.ToSingle(data, pos); pos += 4; }

        if (!hasSpline || pos + 4 > end)
            return (vStatic, [], [], 0);

        var numItems = BitConverter.ToUInt16(data, pos);
        int degree = data[pos + 2];
        pos += 3;

        var numCps = numItems + 1;
        var numKnots = numItems + degree + 2;
        if (numCps <= 0 || numCps > 4096 || pos + numKnots > end)
            return (vStatic, [], [], 0);

        var knots = new float[numKnots];
        for (var i = 0; i < numKnots; i++)
            knots[i] = data[pos++];

        pos = AlignUp(pos, 4);

        var dynX = (mask & 0x10) != 0;
        var dynY = (mask & 0x20) != 0;
        var dynZ = (mask & 0x40) != 0;

        float minX = vStatic.X, maxX = vStatic.X;
        float minY = vStatic.Y, maxY = vStatic.Y;
        float minZ = vStatic.Z, maxZ = vStatic.Z;

        if (dynX && pos + 8 <= end) { minX = BitConverter.ToSingle(data, pos); maxX = BitConverter.ToSingle(data, pos + 4); pos += 8; }
        if (dynY && pos + 8 <= end) { minY = BitConverter.ToSingle(data, pos); maxY = BitConverter.ToSingle(data, pos + 4); pos += 8; }
        if (dynZ && pos + 8 <= end) { minZ = BitConverter.ToSingle(data, pos); maxZ = BitConverter.ToSingle(data, pos + 4); pos += 8; }

        var cps = new Vector3[numCps];
        var bytesPerScalar = scalarQuant == 1 ? 2 : 1;
        var denom = scalarQuant == 1 ? 65535f : 255f;

        for (var c = 0; c < numCps; c++)
        {
            var pt = vStatic;
            if (dynX && pos + bytesPerScalar <= end)
            {
                var qv = scalarQuant == 1 ? BitConverter.ToUInt16(data, pos) : data[pos];
                pt.X = minX + (maxX - minX) * (qv / denom);
                pos += bytesPerScalar;
            }
            if (dynY && pos + bytesPerScalar <= end)
            {
                var qv = scalarQuant == 1 ? BitConverter.ToUInt16(data, pos) : data[pos];
                pt.Y = minY + (maxY - minY) * (qv / denom);
                pos += bytesPerScalar;
            }
            if (dynZ && pos + bytesPerScalar <= end)
            {
                var qv = scalarQuant == 1 ? BitConverter.ToUInt16(data, pos) : data[pos];
                pt.Z = minZ + (maxZ - minZ) * (qv / denom);
                pos += bytesPerScalar;
            }
            cps[c] = pt;
        }

        return (vStatic, cps, knots, degree);
    }

    private static (Quaternion StaticVal, Quaternion[] Cps, float[] Knots, int Degree) ReadQuatSubTrack(
        byte[] data,
        ref int pos,
        int end,
        byte mask,
        int rotQuant)
    {
        var qStatic = Quaternion.Identity;
        var isSpline = (mask & 0xF0) != 0;
        var isStatic = !isSpline && (mask & 0x0F) != 0;

        if (isStatic)
        {
            qStatic = ReadCompressedQuat(data, ref pos, end, rotQuant);
            return (qStatic, [], [], 0);
        }

        if (!isSpline || pos + 4 > end)
            return (qStatic, [], [], 0);

        var numItems = BitConverter.ToUInt16(data, pos);
        int degree = data[pos + 2];
        pos += 3;

        var numCps = numItems + 1;
        var numKnots = numItems + degree + 2;
        if (numCps <= 0 || numCps > 4096 || pos + numKnots > end)
            return (qStatic, [], [], 0);

        var knots = new float[numKnots];
        for (var i = 0; i < numKnots; i++)
            knots[i] = data[pos++];

        if (rotQuant == 5) // UNCOMPRESSED: 4-byte alignment
            pos = AlignUp(pos, 4);
        else if (rotQuant == 4) // STRAIGHT16: 2-byte alignment
            pos = AlignUp(pos, 2);

        var cps = new Quaternion[numCps];
        for (var c = 0; c < numCps; c++)
            cps[c] = ReadCompressedQuat(data, ref pos, end, rotQuant);

        return (qStatic, cps, knots, degree);
    }

    private static Quaternion ReadCompressedQuat(byte[] data, ref int pos, int end, int rotQuant)
    {
        switch (rotQuant)
        {
            case 0: // POLAR32 (4 bytes)
            {
                if (pos + 4 > end) { pos = end; return Quaternion.Identity; }
                var val = BitConverter.ToUInt32(data, pos);
                pos += 4;
                const float rFrac = MathF.PI / 1023f;
                const float tFrac = MathF.PI / 511f;
                const float pFrac = (2f * MathF.PI) / 4095f;
                var r = (val & 0x3FF) * rFrac;
                var theta = ((val >> 10) & 0x1FF) * tFrac;
                var phi = ((val >> 19) & 0xFFF) * pFrac;
                var neg = (val >> 31) != 0;
                var sinTheta = MathF.Sin(theta);
                var sinR = MathF.Sin(r);
                var q = new Quaternion(
                    sinTheta * MathF.Cos(phi) * sinR,
                    sinTheta * MathF.Sin(phi) * sinR,
                    MathF.Cos(theta) * sinR,
                    MathF.Cos(r) * (neg ? -1f : 1f));
                return NormalizeSafe(q);
            }

            case 1: // THREECOMP40 (5 bytes)
            {
                if (pos + 5 > end) { pos = end; return Quaternion.Identity; }
                var b0 = data[pos + 0];
                var b1 = data[pos + 1];
                var b2 = data[pos + 2];
                var b3 = data[pos + 3];
                var b4 = data[pos + 4];
                pos += 5;

                const float fractal = 0.00034543605f; // 1 / (sqrt(2) * 2047)
                var c0 = (((b1 & 0x0F) << 8) | b0) - 2047;
                var c1 = ((b2 << 4) | (b1 >> 4)) - 2047;
                var c2 = (((b4 & 0x0F) << 8) | b3) - 2047;
                var shift = (b4 >> 4) & 0x03;
                var wNeg = (b4 & 0x40) != 0;

                return ReconstructDroppedQuat(c0 * fractal, c1 * fractal, c2 * fractal, shift, wNeg);
            }

            case 2: // THREECOMP48 (6 bytes)
            {
                if (pos + 6 > end) { pos = end; return Quaternion.Identity; }
                var r0 = BitConverter.ToUInt16(data, pos + 0);
                var r1 = BitConverter.ToUInt16(data, pos + 2);
                var r2 = BitConverter.ToUInt16(data, pos + 4);
                pos += 6;

                const float fractal = 0.000043161028f; // 1 / (sqrt(2) * 16383)
                var c0 = ((r0 & 0x7FFF) - 0x3FFF) * fractal;
                var c1 = ((r1 & 0x7FFF) - 0x3FFF) * fractal;
                var c2 = ((r2 & 0x7FFF) - 0x3FFF) * fractal;
                var shift = ((r0 >> 15) & 1) | (((r1 >> 15) & 1) << 1);
                var wNeg = (r2 & 0x8000) != 0;

                return ReconstructDroppedQuat(c0, c1, c2, shift, wNeg);
            }

            case 3: // THREECOMP24 (3 bytes)
            {
                if (pos + 3 > end) { pos = end; return Quaternion.Identity; }
                var raw = (uint)(data[pos] | (data[pos + 1] << 8) | (data[pos + 2] << 16));
                pos += 3;

                const float fractal = 0.011223903f; // 1 / (sqrt(2) * 63)
                var c0 = ((int)(raw & 0x7F) - 63) * fractal;
                var c1 = ((int)((raw >> 7) & 0x7F) - 63) * fractal;
                var c2 = ((int)((raw >> 14) & 0x7F) - 63) * fractal;
                var shift = (int)((raw >> 21) & 0x03);
                var wNeg = ((raw >> 23) & 0x01) != 0;

                return ReconstructDroppedQuat(c0, c1, c2, shift, wNeg);
            }

            case 5: // UNCOMPRESSED (16 bytes)
            {
                if (pos + 16 > end) { pos = end; return Quaternion.Identity; }
                var q = new Quaternion(
                    BitConverter.ToSingle(data, pos + 0),
                    BitConverter.ToSingle(data, pos + 4),
                    BitConverter.ToSingle(data, pos + 8),
                    BitConverter.ToSingle(data, pos + 12));
                pos += 16;
                return NormalizeSafe(q);
            }

            default:
                return Quaternion.Identity;
        }
    }

    private static Quaternion ReconstructDroppedQuat(float a, float b, float c, int shift, bool neg)
    {
        var sq = Math.Max(0f, 1f - (a * a + b * b + c * c));
        var missing = MathF.Sqrt(sq) * (neg ? -1f : 1f);
        var q = shift switch
        {
            0 => new Quaternion(missing, a, b, c),
            1 => new Quaternion(a, missing, b, c),
            2 => new Quaternion(a, b, missing, c),
            _ => new Quaternion(a, b, c, missing),
        };
        return NormalizeSafe(q);
    }

    private static (int DataRel, int Length) ReadArray(PackfileContext ctx, int arrRel)
    {
        var abs = ctx.DataSectionStart + arrRel;
        if (abs + ctx.PointerSize + 4 > ctx.Data.Length)
            return (-1, 0);

        var len = BitConverter.ToInt32(ctx.Data, abs + ctx.PointerSize);
        if (len <= 0)
            return (-1, len);

        return ctx.PointerTargets.TryGetValue(arrRel, out var targetRel)
            ? (targetRel, len)
            : (-1, len);
    }

    private static string ReadStringPtr(PackfileContext ctx, int ptrRel)
    {
        if (!ctx.PointerTargets.TryGetValue(ptrRel, out var strRel))
            return string.Empty;
        var abs = ctx.DataSectionStart + strRel;
        return abs >= 0 && abs < ctx.Data.Length
            ? ReadNullTerminatedAscii(ctx.Data, abs, 128)
            : string.Empty;
    }

    private static string ReadNullTerminatedAscii(byte[] data, int offset, int maxLen)
    {
        if (offset < 0 || offset >= data.Length)
            return string.Empty;
        var len = 0;
        var limit = Math.Min(maxLen, data.Length - offset);
        while (len < limit && data[offset + len] != 0)
            len++;
        return len == 0 ? string.Empty : Encoding.UTF8.GetString(data, offset, len);
    }

    private static int FindAsciiString(byte[] data, ReadOnlySpan<byte> needle, int start, int end)
    {
        var limit = Math.Min(end, data.Length) - needle.Length;
        for (var i = Math.Max(0, start); i <= limit; i++)
        {
            var match = true;
            for (var j = 0; j < needle.Length; j++)
            {
                if (data[i + j] != needle[j])
                {
                    match = false;
                    break;
                }
            }
            if (match && (i + needle.Length >= data.Length || data[i + needle.Length] == 0))
                return i;
        }
        return -1;
    }

    private static int AlignUp(int value, int alignment) => (value + (alignment - 1)) & ~(alignment - 1);

    private static Vector3 SanitizeVec(Vector3 v, Vector3 fallback) =>
        float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z) ? v : fallback;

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

    private static bool LooksLikeFfxivBoneName(string s)
    {
        if (s.Length < 4 || s.Length > 48)
            return false;
        if (!s.StartsWith("j_", StringComparison.Ordinal) &&
            !s.StartsWith("n_", StringComparison.Ordinal) &&
            !s.StartsWith("ivcs_", StringComparison.Ordinal))
        {
            return false;
        }
        for (var i = 0; i < s.Length; i++)
        {
            var ch = s[i];
            if (!((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9') || ch == '_'))
                return false;
        }
        return true;
    }

    private static Quaternion NormalizeSafe(Quaternion q)
    {
        if (!float.IsFinite(q.X) || !float.IsFinite(q.Y) || !float.IsFinite(q.Z) || !float.IsFinite(q.W))
            return Quaternion.Identity;
        var lenSq = q.LengthSquared();
        if (lenSq < 0.00001f)
            return Quaternion.Identity;
        return Quaternion.Normalize(q);
    }
}
