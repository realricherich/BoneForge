using System.Numerics;
using System.Text;

namespace BoneForge.Externals;

/// <summary>
/// Pure managed FFXIV Havok (.sklb / .pap / .hkx) packfile parser and spline animation sampler.
/// Supports both 32-bit legacy and 64-bit modern FFXIV Havok packfiles without touching native C++ vtables
/// or allocating Havok memory objects inside the game process.
/// </summary>
public static partial class HavokBinaryReader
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
