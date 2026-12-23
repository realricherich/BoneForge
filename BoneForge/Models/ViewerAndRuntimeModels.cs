using System.Numerics;

namespace BoneForge.Models;

public interface IPenumbraPathResolver
{
    string ResolvePenumbraPath(string gamePath, int objectIndex = -1);
}

public enum BodyModProportionPreset
{
    Native = 0,
    BiboPlus = 1,
    Yas = 2,
    Ivcs2 = 3,
    Tbse = 4,
    Gen3 = 5,
}

public enum ViewerRenderMode
{
    InGameTextured = 0,
    SkinWeights = 1,
    Wireframe = 2,
    MatcapNormals = 3,
}

public enum ClothSlotKind
{
    Body = 0,
    Face = 1,
    Hair = 2,
    Head = 3,
    Top = 4,
    Gloves = 5,
    Bottoms = 6,
    Shoes = 7,
    Weapon = 8,
    Accessories = 9,
}

public struct SkinnedVertex
{
    public Vector3 Position;
    public Vector3 Normal;
    public Vector2 UV;
    public int Bone0, Bone1, Bone2, Bone3;
    public float Weight0, Weight1, Weight2, Weight3;
}

public sealed class TextureBitmap(int width, int height, byte[] rgba)
{
    public int Width { get; } = width;
    public int Height { get; } = height;
    public byte[] Rgba { get; } = rgba;
    public uint CachedSwatchAbgr { get; set; }
}

public sealed class SkinnedSubmesh
{
    public required string Name { get; init; }
    public string DisplayPartTag { get; set; } = string.Empty;
    public required ClothSlotKind ClothSlot { get; init; }
    public required string MaterialName { get; init; }
    public required string TextureSource { get; init; }
    public required SkinnedVertex[] Vertices { get; init; }
    public required ushort[] Indices { get; init; }
    public required TextureBitmap Texture { get; init; }
    public bool DoubleSided { get; init; } = true;
    public bool AlphaClip { get; init; }
    public bool AlphaBlend { get; init; }
    public IReadOnlySet<string> BoundBoneNames { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
}

public sealed class RenderableSkinnedModel
{
    public required string ModelKey { get; init; }
    public required string SourceLabel { get; init; }
    public required List<string> BoneNames { get; init; }
    public required Dictionary<string, Vector3> RestBoneWorldPositions { get; init; }
    public required Dictionary<string, string?> BoneParents { get; init; }
    public required List<SkinnedSubmesh> Submeshes { get; init; }
    public required Vector3 BoundsCenter { get; init; }
    public required float BoundsRadius { get; init; }
    public required Vector3 BoundsMin { get; init; }
    public required Vector3 BoundsMax { get; init; }
}

public sealed record BodyModAssetPayload(
    string ModTag,
    string? RawSkinTexSourceName,
    byte[]? RawSkinTexBytes,
    Dictionary<string, string> ExtractedFilePathsByGamePath,
    Dictionary<string, byte[]> SectionMdlBytes,
    Dictionary<string, byte[]>? EquipmentMdlBytes = null);

public sealed record ModImportResult(
    bool Success,
    string SourceLabel,
    string Summary,
    List<BoneInjectionRule> ImportedRules,
    BodyModAssetPayload? AssetPayload = null);

public sealed record BodyModLiveOverride(
    BodyModProportionPreset Preset,
    string BodyModName,
    string HumanBaseCode,
    BodyModAssetPayload? Payload = null,
    bool ForceSmallclothesAndBodyTex = false);

public sealed record NativeBoneInfo(
    int PartialSkeletonIndex,
    int BoneIndex,
    string Name,
    short ParentIndex,
    string ParentName,
    Vector3 LocalTranslation,
    bool IsInjected);

public sealed record ActorSkeletonSnapshot(
    uint ObjectIndex,
    nint Address,
    string ActorName,
    uint ModelId,
    int PartialSkeletonCount,
    List<NativeBoneInfo> Bones);

public sealed record ActiveBodyModStatus(
    string ContextKey,
    string SubjectName,
    string BodyModName,
    BodyModProportionPreset Preset,
    bool IsDemiHuman,
    string HumanBaseCode,
    string CollectionName,
    bool PenumbraRecognizedAsHuman,
    bool GlamourerHumanActive,
    int ImportedBoneCount,
    DateTimeOffset AppliedAt);

public sealed record SavedGlamourerDesign(
    string Identifier,
    string Name,
    string RelativePath,
    string FilePath,
    string RawJson,
    string Summary,
    string TagsText,
    string[] ModNames);
