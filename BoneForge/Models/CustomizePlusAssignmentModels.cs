using System.Numerics;

namespace BoneForge.Models;

public readonly record struct CustomizePlusBoneTransform(
    Vector3 Translation,
    Vector3 RotationDeg,
    Vector3 Scaling,
    Vector3 ChildScaling,
    bool PropagateTranslation = false,
    bool PropagateRotation = false,
    bool PropagateScale = false,
    bool ChildScalingIndependent = false);

public enum CustomizePlusAssignmentMode
{
    Unassigned = 0,
    Disable = 1,
    Profile = 2,
}

public enum CustomizePlusGroupCategory
{
    Special = 0,
    Generic = 1,
    Entities = 2,
    AgeGender = 3,
    RaceClan = 4,
}

public sealed record CustomizePlusGroupDefinition(
    string Key,
    string DisplayName,
    string ShortTag,
    CustomizePlusGroupCategory Category,
    int ClanId = 0,
    byte Gender = 255,
    bool IsNpc = false,
    bool IsChild = false,
    bool IsElderly = false);

public sealed record CustomizePlusCharacterTarget(
    string Name,
    ushort WorldId,
    byte ObjectKind,
    uint DataId);

public sealed record CustomizePlusSavedProfileInfo(
    Guid UniqueId,
    string Name,
    string VirtualPath,
    int Priority,
    bool IsEnabled,
    int CharacterCount,
    int BoneCount,
    string SourceKind,
    IReadOnlyList<CustomizePlusCharacterTarget>? Characters = null);

public sealed class CustomizePlusGroupAssignment
{
    public string GroupKey { get; set; } = string.Empty;
    public CustomizePlusAssignmentMode Mode { get; set; } = CustomizePlusAssignmentMode.Unassigned;
    public Guid? ProfileId { get; set; }
    public string ProfileName { get; set; } = string.Empty;

    public bool IsTemporarilyUnassigned { get; set; }
    public CustomizePlusAssignmentMode StashedMode { get; set; } = CustomizePlusAssignmentMode.Unassigned;
    public Guid? StashedProfileId { get; set; }
    public string StashedProfileName { get; set; } = string.Empty;

    public CustomizePlusGroupAssignment Clone() => new()
    {
        GroupKey = GroupKey,
        Mode = Mode,
        ProfileId = ProfileId,
        ProfileName = ProfileName,
        IsTemporarilyUnassigned = IsTemporarilyUnassigned,
        StashedMode = StashedMode,
        StashedProfileId = StashedProfileId,
        StashedProfileName = StashedProfileName,
    };
}

public sealed class CustomizePlusModelAssignment
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Category { get; set; } = "Minion"; // Minion, Mount, Fashion Accessory, Untargetable, NPC / Custom
    public string ModelName { get; set; } = string.Empty;
    public uint ModelCharaId { get; set; } = 0;
    public string AssignedRaceGroupKey { get; set; } = string.Empty; // Optional race+gender slot to inherit from
    public CustomizePlusAssignmentMode Mode { get; set; } = CustomizePlusAssignmentMode.Unassigned;
    public Guid? ProfileId { get; set; }
    public string ProfileName { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;

    public CustomizePlusModelAssignment Clone() => new()
    {
        Id = Id,
        Category = Category,
        ModelName = ModelName,
        ModelCharaId = ModelCharaId,
        AssignedRaceGroupKey = AssignedRaceGroupKey,
        Mode = Mode,
        ProfileId = ProfileId,
        ProfileName = ProfileName,
        Enabled = Enabled,
    };
}
