using System.Numerics;
using Newtonsoft.Json;

namespace BoneForge.Models;

/// <summary>
/// Represents a single bone injected onto an actor's Havok skeleton (or virtual bone layer)
/// when the underlying model (e.g. Titania, Hydaelyn, unique boss NPCs) lacks it by default.
/// </summary>
public sealed class BoneInjectionRule
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>
    /// Target bone name to inject (e.g. "j_mune_l", "j_siri_r", "iv_chichi_l", "iv_c_spine_a").
    /// </summary>
    public string BoneName { get; set; } = "j_mune_l";

    /// <summary>
    /// Human-readable category or source tag (e.g. "Bibo+", "YAS", "IVCS", "Standard Humanoid").
    /// </summary>
    public string SourceMod { get; set; } = "Standard";

    /// <summary>
    /// Bone group for selective import/filtering ("Chest", "Pelvis & Glutes", "Torso", "Limbs", "Head & Face", "Appendages").
    /// </summary>
    public string Category { get; set; } = "Chest";

    /// <summary>
    /// Existing native bone on the boss/NPC skeleton to anchor this injected bone to.
    /// </summary>
    public string ParentBoneName { get; set; } = "j_sebo_c";

    /// <summary>
    /// Ordered fallback chain evaluated if ParentBoneName is absent on a given boss skeleton.
    /// </summary>
    public List<string> FallbackParents { get; set; } = ["j_sebo_b", "j_hara", "j_kosi", "n_root"];

    /// <summary>
    /// Target PartialSkeleton slot index (0 = main body, 1 = face/head, 2+ = hair/accessories).
    /// </summary>
    public int PartialSkeletonIndex { get; set; } = 0;

    /// <summary>
    /// Local reference offset relative to the parent bone in model meters.
    /// </summary>
    public Vector3 ReferenceTranslation { get; set; } = new(0.08f, 0.04f, 0.11f);

    /// <summary>
    /// Local reference Euler rotation (degrees) relative to the parent bone.
    /// </summary>
    public Vector3 ReferenceRotationDeg { get; set; } = Vector3.Zero;

    /// <summary>
    /// Default scale applied to this bone.
    /// </summary>
    public Vector3 ReferenceScale { get; set; } = Vector3.One;

    /// <summary>
    /// Live runtime transform adjustments (synced to CustomizePlus IPC and Havok pose pass).
    /// </summary>
    public Vector3 LiveTranslation { get; set; } = Vector3.Zero;
    public Vector3 LiveRotationDeg { get; set; } = Vector3.Zero;
    public Vector3 LiveScale { get; set; } = Vector3.One;

    /// <summary>
    /// Propagates transform deltas onto child injected bones or mapped proxy bones.
    /// </summary>
    public bool PropagateToChildren { get; set; } = true;

    /// <summary>
    /// Per-channel child morph synchronization flags retained for config backwards compatibility.
    /// </summary>
    public bool SyncMove { get; set; } = true;
    public bool SyncRotate { get; set; } = true;
    public bool SyncScale { get; set; } = true;

    /// <summary>
    /// Single unified Sync toggle for this bone section: when enabled, every connected child and
    /// descendant bone moves, rotates, and scales proportionally in conjunction with this bone.
    /// </summary>
    [JsonIgnore]
    public bool SyncChildren
    {
        get => PropagateToChildren && (SyncMove || SyncRotate || SyncScale);
        set
        {
            PropagateToChildren = value;
            SyncMove = value;
            SyncRotate = value;
            SyncScale = value;
        }
    }

    /// <summary>
    /// Exposes this bone in temporary profiles pushed to CustomizePlus IPC.
    /// </summary>
    public bool SyncWithCustomizePlus { get; set; } = true;

    /// <summary>
    /// Optional native proxy bones on the boss model (e.g. "j_ex_wing_l" or "j_sebo_c")
    /// that receive weighted transform propagation when this injected bone is adjusted in CustomizePlus.
    /// </summary>
    public List<string> ProxyNativeBones { get; set; } = [];

    /// <summary>
    /// Blend weight [0..1] applied when forwarding virtual transforms to ProxyNativeBones.
    /// </summary>
    public float ProxyWeight { get; set; } = 0.65f;

    public bool Enabled { get; set; } = true;

    [JsonIgnore]
    public bool IsAppliedInMemory { get; set; }

    [JsonIgnore]
    public string ResolvedParentBone { get; set; } = string.Empty;

    public BoneInjectionRule Clone() => new()
    {
        Id = Guid.NewGuid(),
        BoneName = BoneName,
        SourceMod = SourceMod,
        Category = Category,
        ParentBoneName = ParentBoneName,
        FallbackParents = [.. FallbackParents],
        PartialSkeletonIndex = PartialSkeletonIndex,
        ReferenceTranslation = ReferenceTranslation,
        ReferenceRotationDeg = ReferenceRotationDeg,
        ReferenceScale = ReferenceScale,
        LiveTranslation = LiveTranslation,
        LiveRotationDeg = LiveRotationDeg,
        LiveScale = LiveScale,
        PropagateToChildren = PropagateToChildren,
        SyncMove = SyncMove,
        SyncRotate = SyncRotate,
        SyncScale = SyncScale,
        SyncWithCustomizePlus = SyncWithCustomizePlus,
        ProxyNativeBones = [.. ProxyNativeBones],
        ProxyWeight = ProxyWeight,
        Enabled = Enabled,
    };
}

/// <summary>
/// Per-actor or per-model-ID injection profile stored in plugin configuration.
/// </summary>
public sealed class ActorBoneProfile
{
    public string ProfileName { get; set; } = "Default";
    public string ActorNamePattern { get; set; } = string.Empty;
    public uint ModelId { get; set; } = 0;
    public bool AutoApplyOnLoad { get; set; } = true;
    public List<BoneInjectionRule> Rules { get; set; } = [];
}

public enum GlamourerFormScope
{
    AllForms = 0,
    HumanoidOnly = 1,
    NonHumanoidOnly = 2,
}

/// <summary>
/// Per-NPC Glamourer design profile targeting any live, Demi-Human, or cutscene NPC
/// while preserving skeleton bones, animations, and cutscene stability.
/// </summary>
public sealed class GlamourerNpcProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string ProfileName { get; set; } = string.Empty;
    public string ActorNamePattern { get; set; } = string.Empty;
    public uint ModelId { get; set; } = 0;
    public string TargetHumanBaseCode { get; set; } = "c0201";
    public string NativeAssetDataPath { get; set; } = string.Empty;
    public string NativeSkeletonPath { get; set; } = string.Empty;
    public string DesignData { get; set; } = string.Empty;
    public bool AutoApply { get; set; } = true;
    public bool ApplyToEventNpcs { get; set; } = true;
    public bool ApplyToBattleNpcs { get; set; } = true;
    public bool ApplyToCutsceneActors { get; set; } = true;
    public bool ApplyToPlayers { get; set; } = true;
    public GlamourerFormScope FormScope { get; set; } = GlamourerFormScope.AllForms;
    public bool ApplyEquipment { get; set; } = true;
    public bool ApplyCustomization { get; set; } = true;
    public bool PreserveBonesAndAnimations { get; set; } = true;
    public bool CutsceneSafeMode { get; set; } = true;
    public bool TranslateNativeMotionsToHuman { get; set; } = true;
    public bool ForceHumanModelIdForDemiHuman { get; set; } = true;
    public bool InjectBodyModelAndBones { get; set; } = true;
    public string BodyModKit { get; set; } = "Auto";
    public string BodyModSourcePath { get; set; } = string.Empty;
    public string BodyModSourceLabel { get; set; } = string.Empty;
    public string CustomSkinTexPath { get; set; } = string.Empty;
    public Dictionary<string, string> CustomModFileOverrides { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<BoneInjectionRule> BoneRules { get; set; } = [];
    public string SourceDesignIdentifier { get; set; } = string.Empty;
    public string SourceDesignFilePath { get; set; } = string.Empty;
    public bool SyncWithGlamourerDesign { get; set; } = true;
    public List<ParentBoneDatapathSwap> ParentBoneDatapathSwaps { get; set; } = [];
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    public GlamourerNpcProfile Clone() => new()
    {
        Id = Id,
        ProfileName = ProfileName,
        ActorNamePattern = ActorNamePattern,
        ModelId = ModelId,
        TargetHumanBaseCode = TargetHumanBaseCode,
        NativeAssetDataPath = NativeAssetDataPath,
        NativeSkeletonPath = NativeSkeletonPath,
        DesignData = DesignData,
        AutoApply = AutoApply,
        ApplyToEventNpcs = ApplyToEventNpcs,
        ApplyToBattleNpcs = ApplyToBattleNpcs,
        ApplyToCutsceneActors = ApplyToCutsceneActors,
        ApplyToPlayers = ApplyToPlayers,
        FormScope = FormScope,
        ApplyEquipment = ApplyEquipment,
        ApplyCustomization = ApplyCustomization,
        PreserveBonesAndAnimations = PreserveBonesAndAnimations,
        CutsceneSafeMode = CutsceneSafeMode,
        TranslateNativeMotionsToHuman = TranslateNativeMotionsToHuman,
        ForceHumanModelIdForDemiHuman = ForceHumanModelIdForDemiHuman,
        InjectBodyModelAndBones = InjectBodyModelAndBones,
        BodyModKit = BodyModKit,
        BodyModSourcePath = BodyModSourcePath,
        BodyModSourceLabel = BodyModSourceLabel,
        CustomSkinTexPath = CustomSkinTexPath,
        CustomModFileOverrides = CustomModFileOverrides is not null
            ? new Dictionary<string, string>(CustomModFileOverrides, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
        BoneRules = BoneRules?.Select(r => r.Clone()).ToList() ?? [],
        SourceDesignIdentifier = SourceDesignIdentifier,
        SourceDesignFilePath = SourceDesignFilePath,
        SyncWithGlamourerDesign = SyncWithGlamourerDesign,
        ParentBoneDatapathSwaps = ParentBoneDatapathSwaps?.Select(s => s.Clone()).ToList() ?? [],
        UpdatedAt = UpdatedAt,
    };
}

public sealed class ParentBoneDatapathSwap
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string ParentBoneName { get; set; } = "j_sebo_c";
    public string TargetRaceCode { get; set; } = "c0201";
    public string OriginalDataPath { get; set; } = string.Empty;
    public string ReplacementDataPath { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;

    public ParentBoneDatapathSwap Clone() => new()
    {
        Id = Id,
        ParentBoneName = ParentBoneName,
        TargetRaceCode = TargetRaceCode,
        OriginalDataPath = OriginalDataPath,
        ReplacementDataPath = ReplacementDataPath,
        Enabled = Enabled,
    };
}
