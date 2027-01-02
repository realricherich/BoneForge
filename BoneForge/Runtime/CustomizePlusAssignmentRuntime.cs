using BoneForge.Api;
using BoneForge.GameData;
using BoneForge.Models;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using CSClientObjectManager = FFXIVClientStructs.FFXIV.Client.Game.Object.ClientObjectManager;
using CSGameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;
using CSGameObjectManager = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObjectManager;

namespace BoneForge.Runtime;

public sealed record AppliedProfileLayer(
    Guid ProfileId,
    string ProfileName,
    string SourceLabel,
    bool IsNativeCustomizePlus = false);

public sealed record ResolvedCustomizePlusAssignment(
    CustomizePlusAssignmentMode Mode,
    Guid? ProfileId,
    string ProfileName,
    string WinningGroupKey,
    string ResolutionLabel,
    bool YieldedToCustomizePlus = false,
    IReadOnlyList<AppliedProfileLayer>? AppliedLayers = null);

/// <summary>
/// Evaluates Penumbra-style Race/Clan/Gender/Age/Entity group assignments across all live actors
/// (PC, NPC, Children, Elderly, Minions, Mounts, Fashion Accessories, Others, Cutscenes, and UI screens),
/// yields cleanly whenever Customize+ itself or its Template Editor targets an actor,
/// and applies Customize+'s saved profiles and ordered templates directly using Customize+-identical Havok math.
/// </summary>
public sealed unsafe class CustomizePlusAssignmentRuntime : IDisposable
{
    private readonly record struct DrawObjectHookEntry(
        IReadOnlyDictionary<string, CustomizePlusBoneTransform> Bones,
        bool IsMount);

    private sealed class ActorScanCandidate(
        CSGameObject* csObj,
        IGameObject? managedObj,
        ushort objIndex,
        nint drawObjectPtr,
        SpecialScreenKind specialScreen,
        bool isClientObject,
        bool treatAsLocalPlayer,
        uint entityId,
        uint baseId,
        ushort homeWorldId)
    {
        public CSGameObject* CsObj { get; } = csObj;
        public IGameObject? ManagedObj { get; } = managedObj;
        public ushort ObjIndex { get; } = objIndex;
        public nint DrawObjectPtr { get; } = drawObjectPtr;
        public SpecialScreenKind SpecialScreen { get; } = specialScreen;
        public bool IsClientObject { get; } = isClientObject;
        public bool TreatAsLocalPlayer { get; } = treatAsLocalPlayer;
        public uint EntityId { get; } = entityId;
        public uint BaseId { get; } = baseId;
        public ushort HomeWorldId { get; } = homeWorldId;
    }

    private sealed class ActiveObjectInjection
    {
        public ushort ObjectIndex;
        public uint EntityId;
        public nint DrawObjectPtr;
        public long AppearanceSig;
        public string? AliasKey;
        public Guid? TargetProfileId;
        public Guid[] WatchedProfileIds = [];
        public IReadOnlyList<AppliedProfileLayer> AppliedLayers = [];
        public long ProfileContentRevision;
        public CustomizePlusAssignmentMode Mode;
        public string ResolutionLabel = string.Empty;
        public bool YieldedToNative;
    }

    private sealed class CachedActorResolution
    {
        public uint EntityId;
        public nint DrawObjPtr;
        public long AppearanceSig;
        public long ProfilesRevision;
        public long LocalAssignRev;
        public long LastEvalTick;
        public LiveActorClassification Classified = null!;
        public ResolvedCustomizePlusAssignment Resolved = null!;
    }

    private readonly Configuration _config;
    private readonly CustomizePlusIpc _cplusIpc;
    private readonly SkeletonService _skeletonService;
    private readonly IObjectTable _objectTable;
    private readonly IDataManager _dataManager;
    private readonly IPluginLog _log;

    private readonly Dictionary<ushort, ActiveObjectInjection> _activeByObjectIndex = [];
    private readonly Dictionary<nint, Guid[]> _activeClientViewsByDrawObj = [];
    private readonly Dictionary<ushort, CachedActorResolution> _evalCacheByIndex = [];
    private readonly Dictionary<nint, DrawObjectHookEntry> _havokHooksByDrawObj = [];
    private IReadOnlyDictionary<nint, DrawObjectHookEntry> _havokHooksSnapshot =
        new Dictionary<nint, DrawObjectHookEntry>();
    private readonly Dictionary<nint, IReadOnlyDictionary<string, CustomizePlusBoneTransform>> _fullCombinedHooksByDrawObj = [];
    private IReadOnlyDictionary<nint, IReadOnlyDictionary<string, CustomizePlusBoneTransform>> _fullCombinedHooksSnapshot =
        new Dictionary<nint, IReadOnlyDictionary<string, CustomizePlusBoneTransform>>();
    private readonly HashSet<nint> _liveDrawObjSet = [];
    private readonly HashSet<nint> _editorYieldedDrawObjs = [];
    private long _lastIpcSyncTick;
    private long _lastEditorCheckTick;
    private string _lastEditorTargetSig = string.Empty;
    private int _pendingEditorReapplyFrames;
    private long _localAssignRev = 1;
    private volatile bool _forceResync = true;
    private bool _isTemporarilyUnloaded;

    public bool IsTemporarilyUnloaded => _isTemporarilyUnloaded;

    public long ConfigSyncRevision { get; private set; }
    public Action<int, nint>? RequestActorRedraw { get; set; }
    public Func<int, int>? GetCutsceneParentIndex { get; set; }
    public Func<nint, bool>? IsActorDrawBusy { get; set; }

    public CustomizePlusAssignmentRuntime(
        Configuration config,
        CustomizePlusIpc cplusIpc,
        SkeletonService skeletonService,
        IObjectTable objectTable,
        IDataManager dataManager,
        IPluginLog log)
    {
        _config = config;
        _cplusIpc = cplusIpc;
        _skeletonService = skeletonService;
        _objectTable = objectTable;
        _dataManager = dataManager;
        _log = log;

        _cplusIpc.LiveProfilesChanged += OnLiveProfilesChanged;
    }

    private void OnLiveProfilesChanged(Guid? changedProfileId)
    {
        _localAssignRev++;
        _forceResync = true;
    }

    public void InvalidateAssignments()
    {
        _localAssignRev++;
        _forceResync = true;
    }

    private void PublishHavokHooksSnapshot()
    {
        if (_havokHooksByDrawObj.Count == 0)
        {
            Volatile.Write(ref _havokHooksSnapshot, new Dictionary<nint, DrawObjectHookEntry>());
        }
        else
        {
            Volatile.Write(ref _havokHooksSnapshot, new Dictionary<nint, DrawObjectHookEntry>(_havokHooksByDrawObj));
        }

        if (_fullCombinedHooksByDrawObj.Count == 0)
        {
            Volatile.Write(
                ref _fullCombinedHooksSnapshot,
                new Dictionary<nint, IReadOnlyDictionary<string, CustomizePlusBoneTransform>>());
        }
        else
        {
            Volatile.Write(
                ref _fullCombinedHooksSnapshot,
                new Dictionary<nint, IReadOnlyDictionary<string, CustomizePlusBoneTransform>>(_fullCombinedHooksByDrawObj));
        }
    }

    public bool TryGetAppliedBoneMapForActor(
        nint drawObjPtr,
        ushort objIndex,
        out IReadOnlyDictionary<string, CustomizePlusBoneTransform>? bones)
    {
        if (!_isTemporarilyUnloaded &&
            _config.EnableCustomizePlusIntegration &&
            _config.EnableCustomizePlusGroupInjection)
        {
            var fullSnapshot = Volatile.Read(ref _fullCombinedHooksSnapshot);
            if (drawObjPtr != nint.Zero &&
                fullSnapshot.TryGetValue(drawObjPtr, out var combinedBones) &&
                combinedBones.Count > 0)
            {
                bones = combinedBones;
                return true;
            }

            var snapshot = Volatile.Read(ref _havokHooksSnapshot);
            if (drawObjPtr != nint.Zero &&
                snapshot.TryGetValue(drawObjPtr, out var hookEntry) &&
                hookEntry.Bones.Count > 0)
            {
                bones = hookEntry.Bones;
                return true;
            }

            if (_activeByObjectIndex.TryGetValue(objIndex, out var active) &&
                !active.YieldedToNative &&
                active.Mode == CustomizePlusAssignmentMode.Profile &&
                active.TargetProfileId is { } pid &&
                pid != Guid.Empty)
            {
                bones = _cplusIpc.GetSavedProfileBoneMap(pid);
                if (bones is not null && bones.Count > 0)
                    return true;
            }
        }

        bones = null;
        return false;
    }

    public (int DirectCount, int DisabledCount) GetActiveInjectionCounts()
    {
        var direct = 0;
        var disabled = 0;
        var accountedDrawObjs = new HashSet<nint>();
        var hookSnapshot = Volatile.Read(ref _havokHooksSnapshot);
        foreach (var s in _activeByObjectIndex.Values)
        {
            if (s.Mode == CustomizePlusAssignmentMode.Disable && !s.YieldedToNative)
            {
                disabled++;
            }
            else if (s.DrawObjectPtr != nint.Zero &&
                     hookSnapshot.ContainsKey(s.DrawObjectPtr))
            {
                if (accountedDrawObjs.Add(s.DrawObjectPtr))
                    direct++;
            }
        }
        foreach (var drawPtr in _activeClientViewsByDrawObj.Keys)
        {
            if (hookSnapshot.ContainsKey(drawPtr) && accountedDrawObjs.Add(drawPtr))
                direct++;
        }
        return (direct, disabled);
    }

    private static bool IsOwnedTemporaryProfile(Guid _) => false;

    private bool IsMeaningfulExternalActiveProfile(Guid? guid, LiveActorClassification classified)
    {
        if (guid is not { } g || g == Guid.Empty)
            return false;

        var editorProfileId = _cplusIpc.GetEditorProfileUniqueId();
        if (editorProfileId != Guid.Empty && g == editorProfileId)
            return false;

        var settings = _cplusIpc.GetOwnSettings();
        if (settings.DefaultLocalPlayerProfileId != Guid.Empty &&
            g == settings.DefaultLocalPlayerProfileId &&
            !classified.IsLocalPlayer &&
            classified.SpecialScreen != SpecialScreenKind.Lobby)
        {
            // Customize+ GetActiveProfileIdOnCharacter falls back to DefaultLocalPlayerProfile even on NPCs/other players,
            // while ArmatureManager only applies it to LocalPlayer and Lobby characters.
            return false;
        }

        if (settings.DefaultProfileId != Guid.Empty &&
            g == settings.DefaultProfileId &&
            !classified.IsPlayerCharacter &&
            classified.ObjectKind != Dalamud.Game.ClientState.Objects.Enums.ObjectKind.Retainer)
        {
            return false;
        }

        return true;
    }

    private static string? BuildCustomizePlusActorAliasKey(
        bool isClientObject,
        SpecialScreenKind specialScreen,
        ushort objIndex,
        CSGameObject* csObj,
        uint baseId,
        LiveActorClassification classified,
        int cutsceneParentIdx,
        IGameObject? cutsceneParentObj,
        ushort effectiveHomeWorldId,
        string actorName)
    {
        if (isClientObject || specialScreen != SpecialScreenKind.None || objIndex >= 240)
            return null;

        var effectiveKind = classified.ObjectKind;
        var effectiveBaseId = baseId;
        var effectiveCsObj = csObj;
        if (objIndex >= 200 && cutsceneParentIdx >= 0 && cutsceneParentObj is { Address: not 0 } cp)
        {
            effectiveKind = cp.ObjectKind;
            if (cp.BaseId != 0)
                effectiveBaseId = cp.BaseId;
            effectiveCsObj = (CSGameObject*)cp.Address;
        }

        if (classified.IsLocalPlayer)
            return "LP";

        if (classified.IsPlayerCharacter)
        {
            var cleanName = !string.IsNullOrWhiteSpace(actorName) ? actorName.Trim() : classified.Name;
            return $"PC:{cleanName}@{effectiveHomeWorldId}";
        }

        if (effectiveKind == Dalamud.Game.ClientState.Objects.Enums.ObjectKind.Retainer)
        {
            var cleanName = !string.IsNullOrWhiteSpace(actorName) ? actorName.Trim() : classified.Name;
            return $"RET:{cleanName}";
        }

        if (classified.IsMinion || classified.IsMount || classified.IsFashionAccessory)
        {
            var ownerId = effectiveCsObj != null ? effectiveCsObj->OwnerId : 0u;
            return $"OWN:{(byte)effectiveKind}:{effectiveBaseId}:{ownerId}";
        }

        if (effectiveKind == Dalamud.Game.ClientState.Objects.Enums.ObjectKind.BattleNpc)
        {
            var ownerId = effectiveCsObj != null ? effectiveCsObj->OwnerId : 0u;
            var nameId = effectiveCsObj != null && effectiveCsObj->IsCharacter()
                ? ((Character*)effectiveCsObj)->NameId
                : 0u;
            if (nameId == 0)
                nameId = effectiveBaseId;
            if (ownerId is not 0 and not 0xE0000000u)
                return $"BOWN:{nameId}:{ownerId}";
            if (nameId > 0)
                return $"BNPC:{nameId}";
        }

        if (effectiveKind == Dalamud.Game.ClientState.Objects.Enums.ObjectKind.EventNpc && effectiveBaseId > 0)
            return $"ENPC:{effectiveBaseId}";

        if (objIndex >= 200 && cutsceneParentIdx >= 0)
            return $"PARENT:{cutsceneParentIdx}";

        return null;
    }

    private static string ComputeEditorTargetsSignature(IReadOnlyList<CustomizePlusEditorTarget> targets)
    {
        if (targets.Count == 0)
            return string.Empty;
        if (targets.Count == 1)
        {
            var t = targets[0];
            return $"{t.IdentifierType}:{t.ObjectKind}:{t.IndexOrWorld}:{t.DataId}:{t.Name}";
        }
        return string.Join("|", targets.Select(t => $"{t.IdentifierType}:{t.ObjectKind}:{t.IndexOrWorld}:{t.DataId}:{t.Name}"));
    }

    private static bool IsActorTargetedByEditor(
        IReadOnlyList<CustomizePlusEditorTarget> editorTargets,
        CSGameObject* csObj,
        ushort objIndex,
        bool isClientObject,
        uint baseId,
        ushort homeWorldId,
        LiveActorClassification classified,
        int cutsceneParentIdx,
        IGameObject? cutsceneParentObj,
        string actorName,
        ushort specialScreenIndex)
    {
        if (editorTargets.Count == 0)
            return false;

        var candNameId = csObj != null && csObj->IsCharacter() ? ((Character*)csObj)->NameId : 0u;
        var parentBaseId = 0u;
        var parentNameId = 0u;
        var parentKind = Dalamud.Game.ClientState.Objects.Enums.ObjectKind.None;
        var parentName = string.Empty;
        if (cutsceneParentObj is { Address: not 0 } cpObj)
        {
            parentBaseId = cpObj.BaseId;
            parentKind = cpObj.ObjectKind;
            parentName = cpObj.Name.TextValue;
            var cpCs = (CSGameObject*)cpObj.Address;
            if (cpCs != null && cpCs->IsCharacter())
                parentNameId = ((Character*)cpCs)->NameId;
        }

        var cleanActorName = !string.IsNullOrWhiteSpace(actorName) ? actorName.Trim() : classified.Name;
        foreach (var t in editorTargets)
        {
            switch (t.IdentifierType)
            {
                case 1: // Player
                {
                    if (!classified.IsPlayerCharacter)
                        continue;
                    if (t.IndexOrWorld != 0 && t.IndexOrWorld != ushort.MaxValue && homeWorldId != 0 && t.IndexOrWorld != homeWorldId)
                        continue;
                    var cleanTarget = t.Name;
                    var atIdx = cleanTarget.IndexOf('@');
                    if (atIdx > 0)
                        cleanTarget = cleanTarget[..atIdx].Trim();
                    if (!string.IsNullOrWhiteSpace(cleanTarget) &&
                        (string.Equals(cleanTarget, cleanActorName, StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(cleanTarget, classified.Name, StringComparison.OrdinalIgnoreCase) ||
                         (!string.IsNullOrWhiteSpace(parentName) && string.Equals(cleanTarget, parentName, StringComparison.OrdinalIgnoreCase))))
                    {
                        return true;
                    }
                    break;
                }
                case 2: // Owned (Companion / Mount / Ornament / Pet BattleNpc)
                {
                    var isOwnedLike = classified.IsMinion ||
                                      classified.IsMount ||
                                      classified.IsFashionAccessory ||
                                      (csObj != null && csObj->OwnerId is not 0 and not 0xE0000000u);
                    if (!isOwnedLike)
                        continue;

                    var kindMatch = t.ObjectKind == 0 ||
                                    t.ObjectKind == (byte)classified.ObjectKind ||
                                    (parentKind != Dalamud.Game.ClientState.Objects.Enums.ObjectKind.None && t.ObjectKind == (byte)parentKind) ||
                                    classified.ObjectKind == Dalamud.Game.ClientState.Objects.Enums.ObjectKind.Cutscene;
                    if (!kindMatch)
                        continue;

                    var dataMatch = t.DataId == 0 ||
                                    t.DataId == baseId ||
                                    (candNameId != 0 && t.DataId == candNameId) ||
                                    (baseId == 952 && t.DataId == 780) ||
                                    (parentBaseId != 0 && t.DataId == parentBaseId) ||
                                    (parentNameId != 0 && t.DataId == parentNameId) ||
                                    (parentBaseId == 952 && t.DataId == 780);
                    if (dataMatch)
                        return true;
                    break;
                }
                case 3: // Special (ScreenActor)
                {
                    if ((isClientObject && specialScreenIndex == t.IndexOrWorld) ||
                        (!isClientObject && objIndex == t.IndexOrWorld))
                    {
                        return true;
                    }
                    break;
                }
                case 4: // Npc (EventNpc / BattleNpc / Cutscene)
                {
                    var isNpcLike = classified.IsNpc ||
                                    classified.ObjectKind is Dalamud.Game.ClientState.Objects.Enums.ObjectKind.EventNpc
                                        or Dalamud.Game.ClientState.Objects.Enums.ObjectKind.BattleNpc
                                        or Dalamud.Game.ClientState.Objects.Enums.ObjectKind.Cutscene ||
                                    parentKind is Dalamud.Game.ClientState.Objects.Enums.ObjectKind.EventNpc
                                        or Dalamud.Game.ClientState.Objects.Enums.ObjectKind.BattleNpc;
                    if (!isNpcLike)
                        continue;

                    if (t.IndexOrWorld != ushort.MaxValue &&
                        objIndex != t.IndexOrWorld &&
                        cutsceneParentIdx != t.IndexOrWorld)
                    {
                        continue;
                    }

                    var isCutsceneActor = classified.ObjectKind == Dalamud.Game.ClientState.Objects.Enums.ObjectKind.Cutscene || objIndex >= 200;
                    var effectiveKindByte = parentKind != Dalamud.Game.ClientState.Objects.Enums.ObjectKind.None
                        ? (byte)parentKind
                        : (byte)classified.ObjectKind;
                    if (t.ObjectKind != 0 &&
                        t.ObjectKind != effectiveKindByte &&
                        !(isCutsceneActor && parentKind == Dalamud.Game.ClientState.Objects.Enums.ObjectKind.None))
                    {
                        continue;
                    }

                    var dataMatch = t.DataId != 0 &&
                                    (t.DataId == baseId ||
                                     (candNameId != 0 && t.DataId == candNameId) ||
                                     (baseId == 952 && t.DataId == 780) ||
                                     (parentBaseId != 0 && t.DataId == parentBaseId) ||
                                     (parentNameId != 0 && t.DataId == parentNameId) ||
                                     (parentBaseId == 952 && t.DataId == 780));
                    if (dataMatch)
                        return true;

                    if ((t.DataId == 0 || (isCutsceneActor && cutsceneParentIdx < 0)) &&
                        !string.IsNullOrWhiteSpace(t.Name) &&
                        (string.Equals(t.Name, cleanActorName, StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(t.Name, classified.Name, StringComparison.OrdinalIgnoreCase) ||
                         (!string.IsNullOrWhiteSpace(parentName) && string.Equals(t.Name, parentName, StringComparison.OrdinalIgnoreCase))))
                    {
                        return true;
                    }
                    break;
                }
                case 5: // Retainer
                {
                    if (classified.ObjectKind != Dalamud.Game.ClientState.Objects.Enums.ObjectKind.Retainer)
                        continue;
                    if (!string.IsNullOrWhiteSpace(t.Name) &&
                        (string.Equals(t.Name, cleanActorName, StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(t.Name, classified.Name, StringComparison.OrdinalIgnoreCase)))
                    {
                        return true;
                    }
                    break;
                }
            }
        }

        return false;
    }

    public IGameObject? ResolveCutsceneParentObjectForUi(IGameObject obj)
    {
        if (obj.Address == nint.Zero || obj.ObjectIndex < 200)
            return null;
        var pIdx = ResolveCutsceneParentIndex((ushort)obj.ObjectIndex, (CSGameObject*)obj.Address);
        return ResolveCutsceneParentObject(pIdx);
    }

    public string? GetYieldedCustomizePlusProfileName(IGameObject obj, LiveActorClassification classified)
    {
        if (obj.Address == nint.Zero)
            return null;

        var objIndex = (ushort)obj.ObjectIndex;
        var csObj = (CSGameObject*)obj.Address;
        var cutsceneParentIdx = objIndex >= 200 ? ResolveCutsceneParentIndex(objIndex, csObj) : -1;
        var cutsceneParentObj = ResolveCutsceneParentObject(cutsceneParentIdx);

        var homeWorldId = obj is IPlayerCharacter pc
            ? (ushort)pc.HomeWorld.RowId
            : (csObj != null && csObj->IsCharacter() ? ((Character*)csObj)->HomeWorld : (ushort)0);
        if (homeWorldId == 0 && cutsceneParentObj is { Address: not 0 } cpWorldObj)
        {
            var cpCs = (CSGameObject*)cpWorldObj.Address;
            if (cpCs != null && cpCs->IsCharacter())
                homeWorldId = ((Character*)cpCs)->HomeWorld;
        }

        var candNameId = csObj != null && csObj->IsCharacter() ? ((Character*)csObj)->NameId : 0u;
        var parentBaseId = cutsceneParentObj?.BaseId ?? 0u;
        var parentNameId = cutsceneParentObj is { Address: not 0 } cpIdObj && ((CSGameObject*)cpIdObj.Address)->IsCharacter()
            ? ((Character*)cpIdObj.Address)->NameId
            : 0u;
        var effectiveBaseId = obj.BaseId != 0 ? obj.BaseId : parentBaseId;
        var effectiveNameId = candNameId != 0 ? candNameId : parentNameId;

        var rawActorName = obj.Name.TextValue;
        if (string.IsNullOrWhiteSpace(rawActorName) && cutsceneParentObj is not null)
            rawActorName = cutsceneParentObj.Name.TextValue;
        var actorNameForNative = !string.IsNullOrWhiteSpace(rawActorName) ? rawActorName : classified.Name;

        if (_cplusIpc.TryGetActiveTemplateEditorTargets(out var editorTargets) &&
            IsActorTargetedByEditor(
                editorTargets,
                csObj,
                objIndex,
                classified.IsClientObject,
                obj.BaseId,
                homeWorldId,
                classified,
                cutsceneParentIdx,
                cutsceneParentObj,
                actorNameForNative,
                objIndex))
        {
            return "Customize+ Template Editor";
        }

        var (activeCode, activeId) = _cplusIpc.GetActiveProfileIdWithCode(objIndex);
        if ((activeCode != 0 || activeId is null || activeId.Value == Guid.Empty) &&
            objIndex >= 200 &&
            cutsceneParentIdx >= 0)
        {
            var (pCode, pId) = _cplusIpc.GetActiveProfileIdWithCode((ushort)cutsceneParentIdx);
            if (pCode == 0 && IsMeaningfulExternalActiveProfile(pId, classified))
            {
                activeCode = pCode;
                activeId = pId;
            }
        }

        if (activeCode == 0 && IsMeaningfulExternalActiveProfile(activeId, classified) && activeId is { } aid)
        {
            var rep = _cplusIpc.GetReportedProfileSummary(objIndex);
            return rep.HasActiveProfile ? rep.ProfileName : aid.ToString("N")[..8];
        }

        if (_cplusIpc.TryFindActiveArmatureProfileForActor(
                classified,
                homeWorldId,
                effectiveBaseId,
                effectiveNameId,
                actorNameForNative,
                IsOwnedTemporaryProfile,
                out var armProfName,
                out var armProfId,
                cutsceneParentIdx,
                parentBaseId,
                parentNameId) &&
            IsMeaningfulExternalActiveProfile(armProfId, classified))
        {
            return armProfName;
        }

        if (_cplusIpc.TryFindNativeCustomizePlusProfileForActor(
                classified,
                homeWorldId,
                effectiveBaseId,
                out var nativeName,
                out _,
                actorNameForNative,
                effectiveNameId))
        {
            return nativeName;
        }

        return null;
    }

    public IReadOnlyList<AppliedProfileLayer> GetActorAppliedLayersForUi(IGameObject obj, LiveActorClassification classified)
    {
        if (obj.Address == nint.Zero)
            return Array.Empty<AppliedProfileLayer>();

        var objIndex = (ushort)obj.ObjectIndex;
        var csObj = (CSGameObject*)obj.Address;
        var cutsceneParentIdx = objIndex >= 200 ? ResolveCutsceneParentIndex(objIndex, csObj) : -1;
        var cutsceneParentObj = ResolveCutsceneParentObject(cutsceneParentIdx);

        var homeWorldId = obj is IPlayerCharacter pc
            ? (ushort)pc.HomeWorld.RowId
            : (csObj != null && csObj->IsCharacter() ? ((Character*)csObj)->HomeWorld : (ushort)0);
        if (homeWorldId == 0 && cutsceneParentObj is { Address: not 0 } cpWorldObj)
        {
            var cpCs = (CSGameObject*)cpWorldObj.Address;
            if (cpCs != null && cpCs->IsCharacter())
                homeWorldId = ((Character*)cpCs)->HomeWorld;
        }

        var candNameId = csObj != null && csObj->IsCharacter() ? ((Character*)csObj)->NameId : 0u;
        var parentBaseId = cutsceneParentObj?.BaseId ?? 0u;
        var parentNameId = cutsceneParentObj is { Address: not 0 } cpIdObj && ((CSGameObject*)cpIdObj.Address)->IsCharacter()
            ? ((Character*)cpIdObj.Address)->NameId
            : 0u;
        var effectiveBaseId = obj.BaseId != 0 ? obj.BaseId : parentBaseId;
        var effectiveNameId = candNameId != 0 ? candNameId : parentNameId;

        var rawActorName = obj.Name.TextValue;
        if (string.IsNullOrWhiteSpace(rawActorName) && cutsceneParentObj is not null)
            rawActorName = cutsceneParentObj.Name.TextValue;
        var actorNameForNative = !string.IsNullOrWhiteSpace(rawActorName) ? rawActorName : classified.Name;

        var resolved = ResolveAssignmentForActor(classified);
        var layers = new List<AppliedProfileLayer>();
        if (resolved.AppliedLayers is not null)
            layers.AddRange(resolved.AppliedLayers);

        var nativeMatches = _cplusIpc.FindMatchingNativeCustomizePlusProfilesForActor(
            classified,
            homeWorldId,
            effectiveBaseId,
            actorNameForNative,
            effectiveNameId);
        foreach (var nat in nativeMatches)
            layers.Add(new AppliedProfileLayer(nat.UniqueId, nat.Name, "Customize+ Priority", IsNativeCustomizePlus: true));

        var (activeCode, activeId) = _cplusIpc.GetActiveProfileIdWithCode(objIndex);
        if ((activeCode != 0 || activeId is null || activeId.Value == Guid.Empty) &&
            objIndex >= 200 &&
            cutsceneParentIdx >= 0)
        {
            var (pCode, pId) = _cplusIpc.GetActiveProfileIdWithCode((ushort)cutsceneParentIdx);
            if (pCode == 0 && IsMeaningfulExternalActiveProfile(pId, classified))
            {
                activeCode = pCode;
                activeId = pId;
            }
        }

        if (activeCode == 0 && IsMeaningfulExternalActiveProfile(activeId, classified) && activeId is { } aid &&
            layers.All(l => l.ProfileId != aid))
        {
            var rep = _cplusIpc.GetReportedProfileSummary(objIndex);
            var extName = rep.HasActiveProfile ? rep.ProfileName : aid.ToString("N")[..8];
            layers.Add(new AppliedProfileLayer(aid, extName, "Customize+ Active", IsNativeCustomizePlus: true));
        }

        return layers;
    }

    public ResolvedCustomizePlusAssignment ResolveAssignmentForActor(
        LiveActorClassification actor,
        IReadOnlyDictionary<Guid, bool>? enabledProfileById = null)
    {
        var groupMap = BuildGroupAssignmentLookup();
        var enabledLookup = enabledProfileById ?? BuildEnabledProfileLookup();
        var highToLowLayers = new List<AppliedProfileLayer>();
        var seenProfileIds = new HashSet<Guid>();
        string? firstWinningGroupKey = null;
        string? firstResolutionLabel = null;
        string? disabledByGroupKey = null;

        // Walk actor's ordered specificity chain from highest to lowest:
        // Yourself -> Minions/Mounts/Fashion -> Children/Elderly -> Clan -> Generic Gender -> Base -> Others.
        // Collect all active layers so non-overlapping bones combine, stopping inheritance below any Disable rule.
        foreach (var groupKey in actor.CandidateGroupKeys)
        {
            if (!groupMap.TryGetValue(groupKey, out var assign) || assign.Mode == CustomizePlusAssignmentMode.Unassigned)
                continue;

            if (assign.Mode == CustomizePlusAssignmentMode.Disable)
            {
                disabledByGroupKey = groupKey;
                break;
            }

            if (assign.Mode == CustomizePlusAssignmentMode.Profile && assign.ProfileId is { } pid && pid != Guid.Empty)
            {
                // Respect Customize+'s own Enabled/Paused toggle: never apply a paused/disabled Customize+ profile.
                if (enabledLookup.TryGetValue(pid, out var isEnabledInCPlus) && !isEnabledInCPlus)
                    continue;

                var isEntityFallbackCategory = actor.IsMinion ||
                                               actor.IsMount ||
                                               actor.IsFashionAccessory ||
                                               string.Equals(groupKey, "untargetable", StringComparison.OrdinalIgnoreCase);
                if (isEntityFallbackCategory && !_config.CustomizePlusInjectUntargetableFallback)
                    continue;

                if (!seenProfileIds.Add(pid))
                    continue;

                var groupTitle = FormatGroupTitle(groupKey);
                highToLowLayers.Add(new AppliedProfileLayer(pid, assign.ProfileName, groupTitle, IsNativeCustomizePlus: false));
                firstWinningGroupKey ??= groupKey;
                firstResolutionLabel ??= groupTitle;
            }
        }

        if (highToLowLayers.Count > 0)
        {
            // Reverse so layers apply from lowest priority -> highest priority (last layer wins per bone).
            highToLowLayers.Reverse();
            var topLayer = highToLowLayers[^1];
            var combinedLabel = highToLowLayers.Count == 1
                ? firstResolutionLabel!
                : string.Join(" -> ", highToLowLayers.Select(l => l.SourceLabel));
            return new ResolvedCustomizePlusAssignment(
                CustomizePlusAssignmentMode.Profile,
                topLayer.ProfileId,
                topLayer.ProfileName,
                firstWinningGroupKey!,
                combinedLabel,
                AppliedLayers: highToLowLayers);
        }

        if (disabledByGroupKey is not null)
        {
            return new ResolvedCustomizePlusAssignment(
                CustomizePlusAssignmentMode.Disable,
                null,
                "Disable",
                disabledByGroupKey,
                $"Disabled ({FormatGroupTitle(disabledByGroupKey)})");
        }

        return new ResolvedCustomizePlusAssignment(
            CustomizePlusAssignmentMode.Unassigned,
            null,
            "Unassigned",
            string.Empty,
            "Unassigned");
    }

    private Dictionary<Guid, bool> BuildEnabledProfileLookup()
    {
        var saved = _cplusIpc.GetSavedProfiles();
        var dict = new Dictionary<Guid, bool>(saved.Count);
        foreach (var p in saved)
            dict[p.UniqueId] = p.IsEnabled;
        return dict;
    }

    public int ResolveCutsceneParentIndex(ushort objIndex, CSGameObject* csObj = null)
    {
        if (objIndex < 200)
            return -1;

        if (GetCutsceneParentIndex is not null)
        {
            try
            {
                var parentIdx = GetCutsceneParentIndex(objIndex);
                if (parentIdx >= 0 && parentIdx < _objectTable.Length && parentIdx != objIndex && _objectTable[parentIdx] is not null)
                    return parentIdx;
            }
            catch
            {
                // Ignore IPC failures when Penumbra is unavailable
            }
        }

        if (_cplusIpc.TryGetCutsceneParentIndex(objIndex, out var cpIdx) &&
            cpIdx >= 0 && cpIdx < _objectTable.Length && cpIdx != objIndex && _objectTable[cpIdx] is not null)
        {
            return cpIdx;
        }

        if (csObj == null && objIndex < _objectTable.Length && _objectTable[objIndex] is { Address: not 0 } cloneObj)
            csObj = (CSGameObject*)cloneObj.Address;
        if (csObj == null)
            return -1;

        var csCh = csObj->IsCharacter() ? (Character*)csObj : null;
        var contentId = csCh != null ? csCh->ContentId : 0ul;
        var homeWorld = csCh != null ? csCh->HomeWorld : (ushort)0;
        var baseId = csObj->BaseId;
        var nameId = csCh != null ? csCh->NameId : 0u;
        var rawName = RaceGenderCatalog.ReadGameObjectName(csObj);

        if (contentId != 0)
        {
            var limit = Math.Min(200, _objectTable.Length);
            for (var i = 0; i < limit; i++)
            {
                var o = _objectTable[i];
                if (o is null || o.Address == nint.Zero)
                    continue;
                var oCs = (CSGameObject*)o.Address;
                if (oCs->IsCharacter() && ((Character*)oCs)->ContentId == contentId)
                    return i;
            }
        }

        if ((Dalamud.Game.ClientState.Objects.Enums.ObjectKind)(byte)csObj->ObjectKind == Dalamud.Game.ClientState.Objects.Enums.ObjectKind.Pc &&
            _objectTable.LocalPlayer is { Address: not 0 } lp)
        {
            var lpCs = (CSGameObject*)lp.Address;
            var lpWorld = lpCs->IsCharacter() ? ((Character*)lpCs)->HomeWorld : (ushort)0;
            if ((homeWorld == 0 || lpWorld == 0 || homeWorld == lpWorld) &&
                !string.IsNullOrWhiteSpace(rawName) &&
                string.Equals(rawName, lp.Name.TextValue, StringComparison.OrdinalIgnoreCase))
            {
                return lp.ObjectIndex;
            }
        }

        if (baseId != 0)
        {
            var bestIdx = -1;
            foreach (var o in _objectTable)
            {
                if (o is null || o.Address == nint.Zero || o.ObjectIndex >= 200)
                    continue;
                if (o.ObjectKind == Dalamud.Game.ClientState.Objects.Enums.ObjectKind.Pc)
                    continue;
                if (o.BaseId != baseId)
                    continue;
                if (!string.IsNullOrWhiteSpace(rawName) &&
                    string.Equals(rawName, o.Name.TextValue, StringComparison.OrdinalIgnoreCase))
                {
                    return o.ObjectIndex;
                }
                if (bestIdx < 0)
                    bestIdx = o.ObjectIndex;
            }
            if (bestIdx >= 0)
                return bestIdx;
        }

        if (nameId != 0)
        {
            foreach (var o in _objectTable)
            {
                if (o is null || o.Address == nint.Zero || o.ObjectIndex >= 200)
                    continue;
                if (o.ObjectKind == Dalamud.Game.ClientState.Objects.Enums.ObjectKind.Pc)
                    continue;
                var oCs = (CSGameObject*)o.Address;
                if (oCs->IsCharacter() && ((Character*)oCs)->NameId == nameId)
                    return o.ObjectIndex;
            }
        }

        if (!string.IsNullOrWhiteSpace(rawName))
        {
            var nameMatchIdx = -1;
            var nameMatchCount = 0;
            foreach (var o in _objectTable)
            {
                if (o is null || o.Address == nint.Zero || o.ObjectIndex >= 200)
                    continue;
                if (string.Equals(rawName, o.Name.TextValue, StringComparison.OrdinalIgnoreCase))
                {
                    nameMatchIdx = o.ObjectIndex;
                    nameMatchCount++;
                    if (nameMatchCount > 1)
                        break;
                }
            }
            if (nameMatchCount == 1)
                return nameMatchIdx;
        }

        return -1;
    }

    private IGameObject? ResolveCutsceneParentObject(int parentIdx)
    {
        if (parentIdx < 0 || parentIdx >= _objectTable.Length)
            return null;
        return _objectTable[parentIdx];
    }

    public int ForceReapplyAll()
    {
        _isTemporarilyUnloaded = false;
        RevertAllTemporaryProfiles();
        _localAssignRev++;
        _forceResync = true;
        ProcessFrameworkUpdate();
        return GetActiveInjectionCounts().DirectCount;
    }

    public int TemporarilyUnloadAllProfiles()
    {
        _isTemporarilyUnloaded = true;
        return RevertAllTemporaryProfiles(redrawDirectFallbackActors: false);
    }

    public int RevertAllTemporaryProfiles(bool redrawDirectFallbackActors = false)
    {
        var reverted = 0;
        CollectLiveDrawObjectPointers(_liveDrawObjSet);

        foreach (var kv in _activeByObjectIndex.ToList())
        {
            var state = kv.Value;
            if (!state.YieldedToNative && state.Mode == CustomizePlusAssignmentMode.Profile)
            {
                RevertPoseIfLive(state.ObjectIndex, state.EntityId, state.DrawObjectPtr, _liveDrawObjSet);
                reverted++;
            }
        }

        foreach (var drawPtr in _activeClientViewsByDrawObj.Keys.ToList())
        {
            if (!_liveDrawObjSet.Contains(drawPtr))
                continue;
            var d = (DrawObject*)drawPtr;
            if (d != null && d->GetObjectType() == ObjectType.CharacterBase)
                _skeletonService.RevertCustomizePlusPoseOnCharacterBase((CharacterBase*)d);
            reverted++;
        }

        _activeByObjectIndex.Clear();
        _activeClientViewsByDrawObj.Clear();
        _evalCacheByIndex.Clear();
        _fullCombinedHooksByDrawObj.Clear();
        if (_havokHooksByDrawObj.Count > 0)
        {
            foreach (var staleDrawPtr in _havokHooksByDrawObj.Keys.ToList())
            {
                if (!_liveDrawObjSet.Contains(staleDrawPtr))
                    continue;
                var d = (DrawObject*)staleDrawPtr;
                if (d != null && d->GetObjectType() == ObjectType.CharacterBase)
                    _skeletonService.RevertCustomizePlusPoseOnCharacterBase((CharacterBase*)d);
            }
            _havokHooksByDrawObj.Clear();
        }
        PublishHavokHooksSnapshot();
        _skeletonService.ClearCustomizePlusPoseCache(_liveDrawObjSet);

        return reverted;
    }

    public int RevertDirectFallbackActors()
    {
        var reverted = 0;
        CollectLiveDrawObjectPointers(_liveDrawObjSet);

        foreach (var kv in _activeByObjectIndex.Where(p => !p.Value.YieldedToNative && p.Value.Mode == CustomizePlusAssignmentMode.Profile).ToList())
        {
            var state = kv.Value;
            if (state.DrawObjectPtr != nint.Zero)
            {
                _havokHooksByDrawObj.Remove(state.DrawObjectPtr);
                _fullCombinedHooksByDrawObj.Remove(state.DrawObjectPtr);
            }

            RevertPoseIfLive(state.ObjectIndex, state.EntityId, state.DrawObjectPtr, _liveDrawObjSet);

            _activeByObjectIndex.Remove(kv.Key);
            _evalCacheByIndex.Remove(kv.Key);
            reverted++;
        }

        if (reverted > 0)
            PublishHavokHooksSnapshot();

        return reverted;
    }

    public void ApplyAllDirectFallbackForRender()
    {
        CollectLiveDrawObjectPointers(_liveDrawObjSet);

        if (_isTemporarilyUnloaded || !_config.EnableCustomizePlusIntegration || !_config.EnableCustomizePlusGroupInjection)
        {
            _skeletonService.RestorePendingDirectFallbackPoses(_liveDrawObjSet);
            _skeletonService.RestoreAllDirectFallbackScales(_liveDrawObjSet);
            return;
        }

        _skeletonService.BeginDirectFallbackRenderFrame(_liveDrawObjSet);

        var snapshot = Volatile.Read(ref _havokHooksSnapshot);
        if (snapshot.Count == 0)
            return;

        var hasAnyMount = false;
        foreach (var kv in snapshot)
        {
            var drawObjPtr = kv.Key;
            var hookEntry = kv.Value;
            if (drawObjPtr == nint.Zero || hookEntry.Bones.Count == 0 || !_liveDrawObjSet.Contains(drawObjPtr))
                continue;

            var drawObj = (DrawObject*)drawObjPtr;
            if (drawObj != null && drawObj->GetObjectType() == ObjectType.CharacterBase)
            {
                _skeletonService.ApplyCustomizePlusTransformsToCharacterBase(
                    (CharacterBase*)drawObj,
                    hookEntry.Bones,
                    recordForPostRenderRestore: true);
                hasAnyMount |= hookEntry.IsMount;
            }
        }

        if (hasAnyMount)
        {
            foreach (var kv in snapshot)
            {
                var hookEntry = kv.Value;
                if (!hookEntry.IsMount)
                    continue;
                var drawObjPtr = kv.Key;
                if (drawObjPtr == nint.Zero || hookEntry.Bones.Count == 0 || !_liveDrawObjSet.Contains(drawObjPtr))
                    continue;

                var drawObj = (DrawObject*)drawObjPtr;
                if (drawObj != null && drawObj->GetObjectType() == ObjectType.CharacterBase)
                    _skeletonService.CompensateMountRiderScale((CharacterBase*)drawObj, hookEntry.Bones);
            }
        }
    }

    public void RestoreAllDirectFallbackAfterRender()
    {
        CollectLiveDrawObjectPointers(_liveDrawObjSet);
        _skeletonService.RestorePendingDirectFallbackPoses(_liveDrawObjSet);
    }

    public void OnDrawObjectCreated(nint gameObjectPtr, nint drawObjPtr)
    {
        if (drawObjPtr != nint.Zero)
            _skeletonService.ForgetDrawObject((CharacterBase*)drawObjPtr);
        _forceResync = true;
    }

    public void OnDrawObjectDestroyed(nint drawObjPtr)
    {
        if (drawObjPtr == nint.Zero)
            return;

        var hookRemoved = _havokHooksByDrawObj.Remove(drawObjPtr);
        hookRemoved |= _fullCombinedHooksByDrawObj.Remove(drawObjPtr);
        if (hookRemoved)
            PublishHavokHooksSnapshot();

        _activeClientViewsByDrawObj.Remove(drawObjPtr);

        foreach (var kv in _activeByObjectIndex.Where(p => p.Value.DrawObjectPtr == drawObjPtr).ToList())
        {
            _activeByObjectIndex.Remove(kv.Key);
            _evalCacheByIndex.Remove(kv.Key);
            _forceResync = true;
        }

        foreach (var kv in _evalCacheByIndex.Where(p => p.Value.DrawObjPtr == drawObjPtr).Select(p => p.Key).ToList())
            _evalCacheByIndex.Remove(kv);

        var drawObj = (DrawObject*)drawObjPtr;
        if (drawObj != null && drawObj->GetObjectType() == ObjectType.CharacterBase)
            _skeletonService.ForgetDrawObject((CharacterBase*)drawObj);
    }

    public void ProcessFrameworkUpdate()
    {
        var integrationDisabled = _isTemporarilyUnloaded ||
                                  !_config.EnableCustomizePlusIntegration ||
                                  !_config.EnableCustomizePlusGroupInjection;

        if (integrationDisabled)
        {
            if (_activeByObjectIndex.Count > 0 || _activeClientViewsByDrawObj.Count > 0 || _havokHooksByDrawObj.Count > 0)
                RevertAllTemporaryProfiles(redrawDirectFallbackActors: false);
            _evalCacheByIndex.Clear();
            return;
        }

        var now = Environment.TickCount64;
        var resyncRequested = _forceResync;

        IReadOnlyList<CustomizePlusEditorTarget> editorTargets = Array.Empty<CustomizePlusEditorTarget>();
        var editorSig = _lastEditorTargetSig;
        var checkedEditorThisTick = false;
        if (_cplusIpc.IsAvailable && (resyncRequested || _pendingEditorReapplyFrames > 0 || now - _lastEditorCheckTick >= 100))
        {
            _lastEditorCheckTick = now;
            checkedEditorThisTick = true;
            _cplusIpc.TryGetActiveTemplateEditorTargets(out editorTargets);
            editorSig = ComputeEditorTargetsSignature(editorTargets);
            if (!string.Equals(editorSig, _lastEditorTargetSig, StringComparison.Ordinal))
                resyncRequested = true;
        }

        var wasEditing = !string.IsNullOrEmpty(_lastEditorTargetSig);
        var isEditingNow = !string.IsNullOrEmpty(editorSig);
        var exitedEditor = wasEditing && !isEditingNow;
        var editorChanged = !string.Equals(editorSig, _lastEditorTargetSig, StringComparison.Ordinal);

        if (checkedEditorThisTick)
            _lastEditorTargetSig = editorSig;

        if (exitedEditor)
            _pendingEditorReapplyFrames = 5;

        if (_pendingEditorReapplyFrames > 0)
        {
            _pendingEditorReapplyFrames--;
            resyncRequested = true;
        }

        // Poll / flush Customize+ live updates automatically so template edits, renames, toggles, and Template Editor exits follow immediately
        var watchedIds = _activeByObjectIndex.Values
            .SelectMany(s => s.WatchedProfileIds)
            .Concat(_activeClientViewsByDrawObj.Values.SelectMany(ids => ids))
            .Concat(_config.CustomizePlusGroupAssignments
                .Where(g => g.Mode == CustomizePlusAssignmentMode.Profile && g.ProfileId is { } gp && gp != Guid.Empty)
                .Select(g => g.ProfileId!.Value))
            .Where(id => id != Guid.Empty)
            .Distinct()
            .ToArray();

        if (exitedEditor || editorChanged)
            _cplusIpc.InvalidateProfilesCache();

        if (_cplusIpc.SyncLiveUpdatesIfDue(watchedIds, force: exitedEditor || editorChanged))
        {
            _localAssignRev++;
            _forceResync = true;
            resyncRequested = true;
            ConfigSyncRevision++;
        }

        if (exitedEditor)
        {
            _evalCacheByIndex.Clear();
            _localAssignRev++;
            resyncRequested = true;
        }

        if (!resyncRequested && now - _lastIpcSyncTick < 350)
            return;

        if (!checkedEditorThisTick && _cplusIpc.IsAvailable)
        {
            _lastEditorCheckTick = now;
            _cplusIpc.TryGetActiveTemplateEditorTargets(out editorTargets);
            editorSig = ComputeEditorTargetsSignature(editorTargets);
            _lastEditorTargetSig = editorSig;
        }

        _lastIpcSyncTick = now;
        _forceResync = false;

        // Respect Customize+'s own global PluginEnabled switch so pausing Customize+ itself also pauses BoneForge.
        var ownSettings = _cplusIpc.GetOwnSettings();
        if (_cplusIpc.IsAvailable && !ownSettings.PluginEnabled)
        {
            if (_activeByObjectIndex.Count > 0 || _activeClientViewsByDrawObj.Count > 0 || _havokHooksByDrawObj.Count > 0)
                RevertAllTemporaryProfiles(redrawDirectFallbackActors: false);
            _evalCacheByIndex.Clear();
            return;
        }

        var anyAssignedRule = false;
        for (var i = 0; i < _config.CustomizePlusGroupAssignments.Count; i++)
        {
            if (_config.CustomizePlusGroupAssignments[i].Mode != CustomizePlusAssignmentMode.Unassigned)
            {
                anyAssignedRule = true;
                break;
            }
        }

        var enabledLookup = BuildEnabledProfileLookup();
        if (!anyAssignedRule && enabledLookup.Values.All(v => !v))
        {
            if (_activeByObjectIndex.Count > 0 || _activeClientViewsByDrawObj.Count > 0 || _havokHooksByDrawObj.Count > 0)
                RevertAllTemporaryProfiles();
            _evalCacheByIndex.Clear();
            return;
        }

        var seenDrawObjs = new HashSet<nint>();
        var hooksChanged = false;
        var profilesRev = _cplusIpc.ProfilesRevision;
        var localAssignRev = _localAssignRev;

        var candidates = CollectLiveActorCandidates();
        var liveNonClientIndices = new HashSet<ushort>();
        var liveClientDrawObjs = new HashSet<nint>();
        foreach (var c in candidates)
        {
            if (c.DrawObjectPtr == nint.Zero || c.CsObj == null)
                continue;
            if (c.IsClientObject)
                liveClientDrawObjs.Add(c.DrawObjectPtr);
            else
                liveNonClientIndices.Add(c.ObjIndex);
        }

        foreach (var staleIdx in _activeByObjectIndex.Keys.Where(idx => !liveNonClientIndices.Contains(idx)).ToList())
            hooksChanged |= ClearObjectInjectionIfNeeded(staleIdx);

        foreach (var staleClientDraw in _activeClientViewsByDrawObj.Keys.Where(d => !liveClientDrawObjs.Contains(d)).ToList())
        {
            _activeClientViewsByDrawObj.Remove(staleClientDraw);
            hooksChanged |= _havokHooksByDrawObj.Remove(staleClientDraw);
            hooksChanged |= _fullCombinedHooksByDrawObj.Remove(staleClientDraw);
        }

        foreach (var staleEval in _evalCacheByIndex.Keys.Where(idx => !liveNonClientIndices.Contains(idx)).ToList())
            _evalCacheByIndex.Remove(staleEval);

        // Track Customize+ active profiles per actor alias so cutscene clones share knowledge of Customize+'s live armature.
        var nativeActiveByAlias = new Dictionary<string, Guid>(StringComparer.Ordinal);

        foreach (var cand in candidates)
        {
            var drawObjPtr = cand.DrawObjectPtr;
            if (drawObjPtr == nint.Zero || cand.CsObj == null)
                continue;

            var objIndex = cand.ObjIndex;

            if (IsActorDrawBusy?.Invoke((nint)cand.CsObj) == true)
            {
                _forceResync = true;
                if (_havokHooksByDrawObj.ContainsKey(drawObjPtr))
                    seenDrawObjs.Add(drawObjPtr);
                continue;
            }

            var cutsceneParentIdx = !cand.IsClientObject && objIndex >= 200
                ? ResolveCutsceneParentIndex(objIndex, cand.CsObj)
                : -1;
            var cutsceneParentObj = ResolveCutsceneParentObject(cutsceneParentIdx);

            var rawActorName = cand.ManagedObj?.Name.TextValue ?? RaceGenderCatalog.ReadGameObjectName(cand.CsObj);
            if (string.IsNullOrWhiteSpace(rawActorName) && cutsceneParentObj is not null)
                rawActorName = cutsceneParentObj.Name.TextValue;

            var effectiveHomeWorldId = cand.HomeWorldId;
            if (effectiveHomeWorldId == 0 && cutsceneParentObj is { Address: not 0 } cpWorldObj)
            {
                var cpCs = (CSGameObject*)cpWorldObj.Address;
                if (cpCs != null && cpCs->IsCharacter())
                    effectiveHomeWorldId = ((Character*)cpCs)->HomeWorld;
            }

            var appSig = ComputeActorAppearanceSignature(
                cand.CsObj,
                objIndex >= 200,
                cutsceneParentIdx,
                rawActorName,
                cand.TreatAsLocalPlayer,
                _config.CustomizePlusPreserveOriginalGender);

            LiveActorClassification classified;
            ResolvedCustomizePlusAssignment resolved;
            if (!cand.IsClientObject &&
                _evalCacheByIndex.TryGetValue(objIndex, out var cachedEval) &&
                !resyncRequested &&
                cachedEval.EntityId == cand.EntityId &&
                cachedEval.DrawObjPtr == drawObjPtr &&
                cachedEval.AppearanceSig == appSig &&
                cachedEval.ProfilesRevision == profilesRev &&
                cachedEval.LocalAssignRev == localAssignRev &&
                cachedEval.Classified.SpecialScreen == cand.SpecialScreen &&
                now - cachedEval.LastEvalTick < 3000)
            {
                classified = cachedEval.Classified;
                resolved = cachedEval.Resolved;
            }
            else
            {
                var localPlayerCs = _objectTable.LocalPlayer is { Address: not 0 } lp ? (CSGameObject*)lp.Address : null;
                classified = RaceGenderCatalog.ClassifyNativeActor(
                    cand.CsObj,
                    _dataManager,
                    preferOriginalAppearance: _config.CustomizePlusPreserveOriginalGender,
                    specialScreen: cand.SpecialScreen,
                    isClientObject: cand.IsClientObject,
                    cutsceneParentCs: cutsceneParentObj is { Address: not 0 } cp ? (CSGameObject*)cp.Address : null,
                    localPlayerObj: localPlayerCs,
                    treatAsLocalPlayer: cand.TreatAsLocalPlayer,
                    nameOverride: !string.IsNullOrWhiteSpace(rawActorName) ? rawActorName : cand.ManagedObj?.Name.TextValue);
                resolved = ResolveAssignmentForActor(classified, enabledLookup);

                if (!cand.IsClientObject)
                {
                    _evalCacheByIndex[objIndex] = new CachedActorResolution
                    {
                        EntityId = cand.EntityId,
                        DrawObjPtr = drawObjPtr,
                        AppearanceSig = appSig,
                        ProfilesRevision = profilesRev,
                        LocalAssignRev = localAssignRev,
                        LastEvalTick = now,
                        Classified = classified,
                        Resolved = resolved,
                    };
                }
            }

            // Strictly follow Customize+'s own global, screen-window, NPC, Cutscene, LocalPlayer, and OtherPlayer toggles.
            if (!_cplusIpc.IsActorAllowedByCustomizePlusSettings(classified))
            {
                if (!cand.IsClientObject && _activeByObjectIndex.ContainsKey(objIndex))
                    hooksChanged |= ClearObjectInjectionIfNeeded(objIndex);
                if (cand.IsClientObject && _activeClientViewsByDrawObj.Remove(drawObjPtr))
                    hooksChanged |= RemoveDirectHookAndRevert(drawObjPtr);
                continue;
            }

            var candNameId = cand.CsObj->IsCharacter() ? ((Character*)cand.CsObj)->NameId : 0u;
            var parentBaseId = cutsceneParentObj?.BaseId ?? 0u;
            var parentNameId = cutsceneParentObj is { Address: not 0 } cpIdObj && ((CSGameObject*)cpIdObj.Address)->IsCharacter()
                ? ((Character*)cpIdObj.Address)->NameId
                : 0u;
            var effectiveBaseId = cand.BaseId != 0 ? cand.BaseId : parentBaseId;
            var effectiveNameId = candNameId != 0 ? candNameId : parentNameId;
            var actorNameForNative = !string.IsNullOrWhiteSpace(rawActorName) ? rawActorName : classified.Name;
            var isSpecialOrUiSlot = cand.IsClientObject || cand.SpecialScreen != SpecialScreenKind.None || objIndex >= 240;

            var aliasKey = BuildCustomizePlusActorAliasKey(
                cand.IsClientObject,
                cand.SpecialScreen,
                objIndex,
                cand.CsObj,
                effectiveBaseId,
                classified,
                cutsceneParentIdx,
                cutsceneParentObj,
                effectiveHomeWorldId,
                actorNameForNative);

            var cplusCheckIdx = !cand.IsClientObject
                ? objIndex
                : (classified.SpecialScreen switch
                {
                    SpecialScreenKind.CharacterWindow => (ushort)240,
                    SpecialScreenKind.Inspect => (ushort)241,
                    SpecialScreenKind.TryOn => (ushort)242,
                    SpecialScreenKind.Cards => (ushort)244,
                    _ => ushort.MaxValue,
                });

            // 1. Always yield to Customize+ Template Editor so live edits never stack on top of the model
            var isEditedInCustomizePlus = editorTargets.Count > 0 &&
                                          IsActorTargetedByEditor(
                                              editorTargets,
                                              cand.CsObj,
                                              objIndex,
                                              cand.IsClientObject,
                                              cand.BaseId,
                                              effectiveHomeWorldId,
                                              classified,
                                              cutsceneParentIdx,
                                              cutsceneParentObj,
                                              actorNameForNative,
                                              cplusCheckIdx);
            if (isEditedInCustomizePlus)
            {
                _editorYieldedDrawObjs.Add(drawObjPtr);
                var drawObj = (DrawObject*)drawObjPtr;
                if (drawObj != null && drawObj->GetObjectType() == ObjectType.CharacterBase)
                    _skeletonService.RecordBaseScaleForEditorYield((CharacterBase*)drawObj);

                hooksChanged |= MarkObjectYielded(cand, objIndex, drawObjPtr, appSig, aliasKey, resolved.Mode, "C+ Template Editor");
                continue;
            }

            if (_editorYieldedDrawObjs.Remove(drawObjPtr))
            {
                var drawObj = (DrawObject*)drawObjPtr;
                if (drawObj != null && drawObj->GetObjectType() == ObjectType.CharacterBase)
                    _skeletonService.RestoreBaseScaleAfterEditorExit((CharacterBase*)drawObj);

                if (!cand.IsClientObject &&
                    _activeByObjectIndex.TryGetValue(objIndex, out var prevYield) &&
                    prevYield.YieldedToNative)
                {
                    _activeByObjectIndex.Remove(objIndex);
                }
            }

            // 2. Collect ALL matching profiles affecting this actor in priority order (lowest -> highest):
            //    BoneForge Groups (Others -> Base -> Gender -> Clan -> Children/Elderly -> Entities -> Yourself)
            //    -> Customize+ Defaults / Wildcards / Explicit Targets (Priority ascending)
            //    -> External live temporary profile (if any).
            //    Each bone takes ONLY the transform from the LAST profile in the list that touches that bone.
            var directActiveCode = -1;
            Guid? directActiveGuid = null;
            if (_cplusIpc.IsAvailable && cplusCheckIdx < 260)
                (directActiveCode, directActiveGuid) = _cplusIpc.GetActiveProfileIdWithCode(cplusCheckIdx);

            var activeCode = directActiveCode;
            Guid? activeGuid = directActiveGuid;
            if (_cplusIpc.IsAvailable && cplusCheckIdx < 260)
            {
                if (cand.IsClientObject &&
                    activeCode != 0 &&
                    classified.IsLocalPlayer &&
                    cand.SpecialScreen is SpecialScreenKind.CharacterWindow or SpecialScreenKind.TryOn or SpecialScreenKind.Cards)
                {
                    var (lpCode, lpGuid) = _cplusIpc.GetActiveProfileIdWithCode(0);
                    if (lpCode == 0 && IsMeaningfulExternalActiveProfile(lpGuid, classified))
                    {
                        activeCode = lpCode;
                        activeGuid = lpGuid;
                    }
                }
                else if (!cand.IsClientObject &&
                         objIndex >= 200 &&
                         cutsceneParentIdx >= 0 &&
                         (activeCode != 0 || activeGuid is null || activeGuid.Value == Guid.Empty))
                {
                    var (parentCode, parentGuid) = _cplusIpc.GetActiveProfileIdWithCode((ushort)cutsceneParentIdx);
                    if (parentCode == 0 && IsMeaningfulExternalActiveProfile(parentGuid, classified))
                    {
                        activeCode = parentCode;
                        activeGuid = parentGuid;
                    }
                }
            }

            var hasDirectLiveProfile = directActiveCode == 0 && IsMeaningfulExternalActiveProfile(directActiveGuid, classified);
            var hasLiveExternalProfile = activeCode == 0 && IsMeaningfulExternalActiveProfile(activeGuid, classified);
            var armProfId = Guid.Empty;
            var hasActiveArmature = _cplusIpc.IsAvailable &&
                                    _cplusIpc.TryFindActiveArmatureProfileForActor(
                                        classified,
                                        effectiveHomeWorldId,
                                        effectiveBaseId,
                                        effectiveNameId,
                                        actorNameForNative,
                                        IsOwnedTemporaryProfile,
                                        out _,
                                        out armProfId,
                                        cutsceneParentIdx,
                                        parentBaseId,
                                        parentNameId) &&
                                    IsMeaningfulExternalActiveProfile(armProfId, classified);

            var nativeMatches = _cplusIpc.FindMatchingNativeCustomizePlusProfilesForActor(
                classified,
                effectiveHomeWorldId,
                effectiveBaseId,
                actorNameForNative,
                effectiveNameId);

            var siblingNativeGuid = !isSpecialOrUiSlot &&
                                    aliasKey is not null &&
                                    nativeActiveByAlias.TryGetValue(aliasKey, out var sibGuid)
                ? sibGuid
                : Guid.Empty;

            // Identify the single profile (if any) that Customize+ itself is currently rendering in OnRender
            // so BoneForge never double-applies bones whose winning priority belongs to that live C+ profile.
            var liveCplusRenderedGuid = Guid.Empty;
            if (!isSpecialOrUiSlot)
            {
                if (hasActiveArmature && armProfId != Guid.Empty)
                    liveCplusRenderedGuid = armProfId;
                else if (hasLiveExternalProfile && activeGuid is { } ag && ag != Guid.Empty)
                    liveCplusRenderedGuid = ag;
                else if (siblingNativeGuid != Guid.Empty)
                    liveCplusRenderedGuid = siblingNativeGuid;
                else if (nativeMatches.Count > 0 && _cplusIpc.IsAvailable && classified.SpecialScreen != SpecialScreenKind.Lobby)
                    liveCplusRenderedGuid = nativeMatches[^1].UniqueId;
            }
            else
            {
                if (hasActiveArmature && armProfId != Guid.Empty)
                    liveCplusRenderedGuid = armProfId;
                else if (hasDirectLiveProfile && directActiveGuid is { } dg && dg != Guid.Empty)
                    liveCplusRenderedGuid = dg;
                else if (nativeMatches.Count > 0 &&
                         directActiveCode != 1 &&
                         _cplusIpc.IsAvailable &&
                         classified.SpecialScreen != SpecialScreenKind.Lobby)
                {
                    liveCplusRenderedGuid = nativeMatches[^1].UniqueId;
                }
            }

            if (!isSpecialOrUiSlot && !string.IsNullOrEmpty(aliasKey) && liveCplusRenderedGuid != Guid.Empty)
                nativeActiveByAlias[aliasKey] = liveCplusRenderedGuid;

            // Build ordered layer list (lowest priority applied first -> highest priority applied last).
            var orderedLayers = new List<AppliedProfileLayer>();
            var layerIdsSeen = new HashSet<Guid>();

            if (resolved.Mode == CustomizePlusAssignmentMode.Profile && resolved.AppliedLayers is not null)
            {
                foreach (var gl in resolved.AppliedLayers)
                {
                    if (gl.ProfileId != Guid.Empty && layerIdsSeen.Add(gl.ProfileId))
                        orderedLayers.Add(gl);
                }
            }

            foreach (var nat in nativeMatches)
            {
                if (nat.UniqueId != Guid.Empty && layerIdsSeen.Add(nat.UniqueId))
                {
                    var label = classified.SpecialScreen != SpecialScreenKind.None
                        ? $"C+ ({classified.SpecialScreen})"
                        : "C+ Priority";
                    orderedLayers.Add(new AppliedProfileLayer(nat.UniqueId, nat.Name, label, IsNativeCustomizePlus: true));
                }
            }

            if (hasLiveExternalProfile && activeGuid is { } extGuid && extGuid != Guid.Empty && layerIdsSeen.Add(extGuid))
            {
                var rep = _cplusIpc.GetReportedProfileSummary(cplusCheckIdx < 260 ? cplusCheckIdx : objIndex);
                var extName = rep.HasActiveProfile ? rep.ProfileName : extGuid.ToString("N")[..8];
                orderedLayers.Add(new AppliedProfileLayer(extGuid, extName, "C+ Active", IsNativeCustomizePlus: true));
                if (liveCplusRenderedGuid == Guid.Empty && (!isSpecialOrUiSlot || hasDirectLiveProfile))
                    liveCplusRenderedGuid = extGuid;
            }

            // If no profile applies at all (e.g. Unassigned or blocked by Disable), revert any lingering hooks.
            if (orderedLayers.Count == 0)
            {
                if (resolved.Mode == CustomizePlusAssignmentMode.Disable && !cand.IsClientObject)
                {
                    if (!(_activeByObjectIndex.TryGetValue(objIndex, out var prevDis) &&
                          !prevDis.YieldedToNative &&
                          prevDis.EntityId == cand.EntityId &&
                          prevDis.DrawObjectPtr == drawObjPtr &&
                          prevDis.Mode == CustomizePlusAssignmentMode.Disable))
                    {
                        hooksChanged |= ClearObjectInjectionIfNeeded(objIndex);
                        _activeByObjectIndex[objIndex] = new ActiveObjectInjection
                        {
                            ObjectIndex = objIndex,
                            EntityId = cand.EntityId,
                            DrawObjectPtr = drawObjPtr,
                            AppearanceSig = appSig,
                            AliasKey = aliasKey,
                            Mode = CustomizePlusAssignmentMode.Disable,
                            ResolutionLabel = resolved.ResolutionLabel,
                        };
                    }
                }
                else
                {
                    if (!cand.IsClientObject && _activeByObjectIndex.ContainsKey(objIndex))
                        hooksChanged |= ClearObjectInjectionIfNeeded(objIndex);
                    if (cand.IsClientObject && _activeClientViewsByDrawObj.Remove(drawObjPtr))
                        hooksChanged |= RemoveDirectHookAndRevert(drawObjPtr);
                    else if (_havokHooksByDrawObj.ContainsKey(drawObjPtr) || _fullCombinedHooksByDrawObj.ContainsKey(drawObjPtr))
                        hooksChanged |= RemoveDirectHookAndRevert(drawObjPtr);
                }
                continue;
            }

            // 3. Merge bones from lowest priority -> highest priority per bone.
            //    If multiple profiles edit the same bone, ONLY the last profile in priority order applies it.
            var mergedFullMap = new Dictionary<string, CustomizePlusBoneTransform>(StringComparer.OrdinalIgnoreCase);
            var winningProfileByBone = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
            var revHash = new HashCode();

            foreach (var layer in orderedLayers)
            {
                revHash.Add(layer.ProfileId);
                revHash.Add(_cplusIpc.GetProfileContentRevision(layer.ProfileId));
                var layerBones = _cplusIpc.GetSavedProfileBoneMap(layer.ProfileId);
                if (layerBones is not { Count: > 0 })
                    continue;

                foreach (var kvBone in layerBones)
                {
                    mergedFullMap[kvBone.Key] = kvBone.Value;
                    winningProfileByBone[kvBone.Key] = layer.ProfileId;
                }
            }

            if (mergedFullMap.Count == 0)
            {
                if (!cand.IsClientObject && _activeByObjectIndex.ContainsKey(objIndex))
                    hooksChanged |= ClearObjectInjectionIfNeeded(objIndex);
                if (cand.IsClientObject && _activeClientViewsByDrawObj.Remove(drawObjPtr))
                    hooksChanged |= RemoveDirectHookAndRevert(drawObjPtr);
                else if (_havokHooksByDrawObj.ContainsKey(drawObjPtr) || _fullCombinedHooksByDrawObj.ContainsKey(drawObjPtr))
                    hooksChanged |= RemoveDirectHookAndRevert(drawObjPtr);
                continue;
            }

            // Record the full merged bone map for camera framing simulation.
            if (!_fullCombinedHooksByDrawObj.TryGetValue(drawObjPtr, out var prevFull) || !BoneMapsEqual(prevFull, mergedFullMap))
                hooksChanged = true;
            _fullCombinedHooksByDrawObj[drawObjPtr] = mergedFullMap;

            // Exclude bones whose winning (last) profile is currently being rendered natively by Customize+
            // so BoneForge never double-applies the same bone on top of Customize+.
            Dictionary<string, CustomizePlusBoneTransform> hookBones;
            if (liveCplusRenderedGuid == Guid.Empty)
            {
                hookBones = mergedFullMap;
            }
            else
            {
                hookBones = new Dictionary<string, CustomizePlusBoneTransform>(mergedFullMap.Count, StringComparer.OrdinalIgnoreCase);
                foreach (var kvBone in mergedFullMap)
                {
                    if (winningProfileByBone.TryGetValue(kvBone.Key, out var winnerId) && winnerId != liveCplusRenderedGuid)
                        hookBones[kvBone.Key] = kvBone.Value;
                }
            }

            if (hookBones.Count > 0)
            {
                var desiredEntry = new DrawObjectHookEntry(hookBones, classified.IsMount);
                if (!_havokHooksByDrawObj.TryGetValue(drawObjPtr, out var curHook) || curHook != desiredEntry)
                {
                    _havokHooksByDrawObj[drawObjPtr] = desiredEntry;
                    hooksChanged = true;
                }
                seenDrawObjs.Add(drawObjPtr);
            }
            else if (_havokHooksByDrawObj.ContainsKey(drawObjPtr))
            {
                hooksChanged |= RemoveDirectHookAndRevert(drawObjPtr);
                _fullCombinedHooksByDrawObj[drawObjPtr] = mergedFullMap;
            }

            var watchedArray = orderedLayers.Select(l => l.ProfileId).ToArray();
            var topLayerInfo = orderedLayers[^1];
            var combinedSummary = orderedLayers.Count == 1
                ? topLayerInfo.SourceLabel
                : string.Join(" -> ", orderedLayers.Select(l => l.SourceLabel));
            var contentRev = (long)revHash.ToHashCode();
            var allYieldedToNative = hookBones.Count == 0 && liveCplusRenderedGuid != Guid.Empty;

            if (cand.IsClientObject)
            {
                _activeClientViewsByDrawObj[drawObjPtr] = watchedArray;
            }
            else
            {
                if (_activeByObjectIndex.TryGetValue(objIndex, out var prevObj) &&
                    prevObj.DrawObjectPtr != nint.Zero &&
                    prevObj.DrawObjectPtr != drawObjPtr)
                {
                    hooksChanged |= RemoveDirectHookAndRevert(prevObj.DrawObjectPtr);
                }

                _activeByObjectIndex[objIndex] = new ActiveObjectInjection
                {
                    ObjectIndex = objIndex,
                    EntityId = cand.EntityId,
                    DrawObjectPtr = drawObjPtr,
                    AppearanceSig = appSig,
                    AliasKey = aliasKey,
                    TargetProfileId = topLayerInfo.ProfileId,
                    WatchedProfileIds = watchedArray,
                    AppliedLayers = orderedLayers,
                    ProfileContentRevision = contentRev,
                    Mode = CustomizePlusAssignmentMode.Profile,
                    ResolutionLabel = combinedSummary,
                    YieldedToNative = allYieldedToNative,
                };
            }
        }

        foreach (var staleDraw in _havokHooksByDrawObj.Keys.Where(d => !seenDrawObjs.Contains(d)).ToList())
        {
            hooksChanged |= RemoveDirectHookAndRevert(staleDraw);
        }

        foreach (var staleFull in _fullCombinedHooksByDrawObj.Keys.Where(d => !liveClientDrawObjs.Contains(d) && !_activeByObjectIndex.Values.Any(v => v.DrawObjectPtr == d)).ToList())
        {
            _fullCombinedHooksByDrawObj.Remove(staleFull);
            hooksChanged = true;
        }

        if (editorTargets.Count == 0 && _editorYieldedDrawObjs.Count > 0)
        {
            foreach (var staleYielded in _editorYieldedDrawObjs)
            {
                if (staleYielded != nint.Zero)
                {
                    var d = (DrawObject*)staleYielded;
                    if (d != null && d->GetObjectType() == ObjectType.CharacterBase)
                        _skeletonService.RestoreBaseScaleAfterEditorExit((CharacterBase*)d);
                }
            }
            _editorYieldedDrawObjs.Clear();
        }

        if (hooksChanged)
            PublishHavokHooksSnapshot();
    }

    private bool MarkObjectYielded(
        ActorScanCandidate cand,
        ushort objIndex,
        nint drawObjPtr,
        long appSig,
        string? aliasKey,
        CustomizePlusAssignmentMode mode,
        string label)
    {
        var hooksChanged = false;
        if (!cand.IsClientObject)
        {
            if (!_activeByObjectIndex.TryGetValue(objIndex, out var prev) ||
                !prev.YieldedToNative ||
                !string.Equals(prev.ResolutionLabel, label, StringComparison.Ordinal))
            {
                var prevWatched = _activeByObjectIndex.TryGetValue(objIndex, out var existing)
                    ? existing.WatchedProfileIds
                    : [];
                hooksChanged |= ClearObjectInjectionIfNeeded(objIndex);
                _activeByObjectIndex[objIndex] = new ActiveObjectInjection
                {
                    ObjectIndex = objIndex,
                    EntityId = cand.EntityId,
                    DrawObjectPtr = drawObjPtr,
                    AppearanceSig = appSig,
                    AliasKey = aliasKey,
                    WatchedProfileIds = prevWatched,
                    Mode = mode,
                    ResolutionLabel = label,
                    YieldedToNative = true,
                };
            }
            else
            {
                if (prev.EntityId != cand.EntityId || prev.DrawObjectPtr != drawObjPtr)
                {
                    if (prev.DrawObjectPtr != nint.Zero && prev.DrawObjectPtr != drawObjPtr)
                        hooksChanged |= RemoveDirectHookAndRevert(prev.DrawObjectPtr);
                    prev.EntityId = cand.EntityId;
                    prev.DrawObjectPtr = drawObjPtr;
                }
                prev.AppearanceSig = appSig;
                prev.AliasKey = aliasKey;
            }

            if (_havokHooksByDrawObj.ContainsKey(drawObjPtr) || _fullCombinedHooksByDrawObj.ContainsKey(drawObjPtr))
                hooksChanged |= RemoveDirectHookAndRevert(drawObjPtr);
        }
        else
        {
            if (_activeClientViewsByDrawObj.Remove(drawObjPtr))
                hooksChanged |= RemoveDirectHookAndRevert(drawObjPtr);
            else if (_havokHooksByDrawObj.ContainsKey(drawObjPtr))
                hooksChanged |= RemoveDirectHookAndRevert(drawObjPtr);
        }
        return hooksChanged;
    }

    private List<ActorScanCandidate> CollectLiveActorCandidates()
    {
        var candidates = new List<ActorScanCandidate>();
        var seenDrawObjs = new HashSet<nint>();
        var seenCsObjs = new HashSet<nint>();

        var lobbyAgent = AgentLobby.Instance();
        var isInLobby = lobbyAgent != null && lobbyAgent->IsAgentActive() && !lobbyAgent->IsLoggedIntoZone;
        var inspectActive = AgentInspect.Instance() != null && AgentInspect.Instance()->IsAgentActive();

        var clientScreenByIdx = new Dictionary<uint, (SpecialScreenKind Screen, bool TreatAsLocalPlayer)>();

        void RegisterCharaViewClient(uint clientObjIdx, SpecialScreenKind screen, bool isLocal)
        {
            if (clientObjIdx != 0 && clientObjIdx < 200)
                clientScreenByIdx[clientObjIdx] = (screen, isLocal);
        }

        var agentStatus = AgentStatus.Instance();
        if (agentStatus != null && agentStatus->IsAgentActive())
            RegisterCharaViewClient(agentStatus->CharaView.ClientObjectIndex, SpecialScreenKind.CharacterWindow, true);

        var agentTryon = AgentTryon.Instance();
        if (agentTryon != null && agentTryon->IsAgentActive())
            RegisterCharaViewClient(agentTryon->CharaView.ClientObjectIndex, SpecialScreenKind.TryOn, true);

        var agentColorant = AgentColorant.Instance();
        if (agentColorant != null && agentColorant->IsAgentActive())
            RegisterCharaViewClient(agentColorant->CharaView.ClientObjectIndex, SpecialScreenKind.TryOn, true);

        var agentGearSet = AgentGearSet.Instance();
        if (agentGearSet != null && agentGearSet->IsAgentActive())
            RegisterCharaViewClient(agentGearSet->CharaView.ClientObjectIndex, SpecialScreenKind.TryOn, true);

        var agentFashion = AgentFashion.Instance();
        if (agentFashion != null && agentFashion->IsAgentActive())
            RegisterCharaViewClient(agentFashion->CharaView.ClientObjectIndex, SpecialScreenKind.TryOn, true);

        var agentMirage = AgentMiragePrismMiragePlate.Instance();
        if (agentMirage != null && agentMirage->IsAgentActive())
            RegisterCharaViewClient(agentMirage->CharaView.ClientObjectIndex, SpecialScreenKind.TryOn, true);

        var agentInspect = AgentInspect.Instance();
        if (agentInspect != null && agentInspect->IsAgentActive())
            RegisterCharaViewClient(agentInspect->CharaView.ClientObjectIndex, SpecialScreenKind.Inspect, false);

        var agentCard = AgentCharaCard.Instance();
        if (agentCard != null && agentCard->IsAgentActive() && agentCard->Data != null)
        {
            var isLocalCard = _objectTable.LocalPlayer is { } lp &&
                              agentCard->Data->EntityId == lp.EntityId;
            RegisterCharaViewClient(agentCard->Data->CharaView.ClientObjectIndex, SpecialScreenKind.Cards, isLocalCard);
        }

        SpecialScreenKind ResolveScreenForWorldSlot(ushort idx, out bool treatLocal)
        {
            treatLocal = false;
            if (isInLobby)
            {
                treatLocal = true;
                return SpecialScreenKind.Lobby;
            }
            if (idx == 240)
            {
                treatLocal = true;
                return SpecialScreenKind.CharacterWindow;
            }
            if (idx == 241)
                return inspectActive ? SpecialScreenKind.Inspect : SpecialScreenKind.TryOn;
            if (idx is 242 or 243)
            {
                treatLocal = true;
                return SpecialScreenKind.TryOn;
            }
            if (idx is >= 244 and <= 259)
            {
                treatLocal = idx == 244;
                return SpecialScreenKind.Cards;
            }
            return SpecialScreenKind.None;
        }

        // 1. Primary managed ObjectTable entries (0..259)
        foreach (var obj in _objectTable)
        {
            if (obj is null || obj.Address == nint.Zero)
                continue;

            var csObj = (CSGameObject*)obj.Address;
            var drawPtr = csObj != null ? (nint)csObj->DrawObject : nint.Zero;
            if (drawPtr == nint.Zero)
                continue;

            seenCsObjs.Add(obj.Address);
            seenDrawObjs.Add(drawPtr);

            var idx = (ushort)obj.ObjectIndex;
            var screen = ResolveScreenForWorldSlot(idx, out var treatLocal);
            var homeWorld = obj is IPlayerCharacter pc
                ? (ushort)pc.HomeWorld.RowId
                : (csObj != null && csObj->IsCharacter() ? ((Character*)csObj)->HomeWorld : (ushort)0);

            candidates.Add(new ActorScanCandidate(
                csObj,
                obj,
                idx,
                drawPtr,
                screen,
                isClientObject: false,
                treatAsLocalPlayer: treatLocal,
                obj.EntityId,
                obj.BaseId,
                homeWorld));
        }

        // 2. Native GameObjectManager slots (catches Lobby & ScreenActor UI slots 240..259 omitted by ObjectTable)
        var gom = CSGameObjectManager.Instance();
        if (gom != null)
        {
            var sorted = gom->Objects.IndexSorted;
            for (var i = 0; i < sorted.Length; i++)
            {
                var csObj = sorted[i].Value;
                if (csObj == null || !seenCsObjs.Add((nint)csObj))
                    continue;

                var drawPtr = (nint)csObj->DrawObject;
                if (drawPtr == nint.Zero || !seenDrawObjs.Add(drawPtr))
                    continue;

                var idx = csObj->ObjectIndex;
                var screen = ResolveScreenForWorldSlot(idx, out var treatLocal);
                var homeWorld = csObj->IsCharacter() ? ((Character*)csObj)->HomeWorld : (ushort)0;

                candidates.Add(new ActorScanCandidate(
                    csObj,
                    null,
                    idx,
                    drawPtr,
                    screen,
                    isClientObject: false,
                    treatAsLocalPlayer: treatLocal,
                    csObj->EntityId,
                    csObj->BaseId,
                    homeWorld));
            }
        }

        // 3. ClientObjectManager CharaViews (Character Window, Try-On, Glamour Plate, Dye, Gearset, Portraits, Lobby)
        var com = CSClientObjectManager.Instance();
        if (com != null)
        {
            var battleCharas = com->BattleCharas;
            for (var i = 0; i < battleCharas.Length; i++)
            {
                var entry = battleCharas[i];
                var bc = entry.BattleChara;
                if (bc == null)
                    continue;

                var csObj = (CSGameObject*)bc;
                if (!seenCsObjs.Add((nint)csObj))
                    continue;

                var drawPtr = (nint)csObj->DrawObject;
                if (drawPtr == nint.Zero || !seenDrawObjs.Add(drawPtr))
                    continue;

                SpecialScreenKind screen;
                bool treatLocal;
                if (clientScreenByIdx.TryGetValue(entry.Index, out var mapped))
                {
                    screen = mapped.Screen;
                    treatLocal = mapped.TreatAsLocalPlayer;
                }
                else if (isInLobby)
                {
                    screen = SpecialScreenKind.Lobby;
                    treatLocal = true;
                }
                else if (agentInspect != null && agentInspect->IsAgentActive())
                {
                    screen = SpecialScreenKind.Inspect;
                    treatLocal = false;
                }
                else
                {
                    screen = SpecialScreenKind.TryOn;
                    treatLocal = true;
                }

                candidates.Add(new ActorScanCandidate(
                    csObj,
                    null,
                    entry.Index,
                    drawPtr,
                    screen,
                    isClientObject: true,
                    treatAsLocalPlayer: treatLocal,
                    csObj->EntityId,
                    csObj->BaseId,
                    bc->HomeWorld));
            }
        }

        return candidates;
    }

    private static long ComputeActorAppearanceSignature(
        CSGameObject* csObj,
        bool isCutsceneSlot,
        int cutsceneParentIdx,
        string? rawActorName,
        bool treatAsLocalPlayer,
        bool preferOrigGender)
    {
        if (csObj == null)
            return 0;

        var hc = new HashCode();
        hc.Add(csObj->ObjectKind);
        hc.Add(csObj->BaseId);
        hc.Add(csObj->GetIsTargetable());
        hc.Add(csObj->Sex);
        hc.Add(isCutsceneSlot);
        hc.Add(cutsceneParentIdx);
        hc.Add(string.IsNullOrEmpty(rawActorName) ? 0 : StringComparer.Ordinal.GetHashCode(rawActorName));
        hc.Add(treatAsLocalPlayer);
        hc.Add(preferOrigGender);

        if (csObj->IsCharacter())
        {
            var ch = (Character*)csObj;
            hc.Add(ch->ContentId);
            hc.Add(ch->HomeWorld);
            hc.Add(ch->ModelContainer.ModelCharaId);
            hc.Add(ch->ModelContainer.ModelCharaId_2);
            hc.Add(ch->DrawData.CustomizeData.Race);
            hc.Add(ch->DrawData.CustomizeData.Tribe);
            hc.Add(ch->DrawData.CustomizeData.Sex);
            hc.Add(ch->DrawData.CustomizeData.BodyType);
            hc.Add(ch->DrawData.CustomizeData.Face);
        }

        if (csObj->DrawObject != null &&
            csObj->DrawObject->GetObjectType() == ObjectType.CharacterBase)
        {
            var cb = (CharacterBase*)csObj->DrawObject;
            var mt = cb->GetModelType();
            hc.Add((byte)mt);
            if (cb->Skeleton != null &&
                cb->Skeleton->PartialSkeletons != null &&
                cb->Skeleton->PartialSkeletonCount > 0)
            {
                hc.Add((nint)cb->Skeleton->PartialSkeletons[0].SkeletonResourceHandle);
            }
            if (mt == CharacterBase.ModelType.Human)
            {
                var h = (Human*)cb;
                hc.Add(h->Customize.Race);
                hc.Add(h->Customize.Tribe);
                hc.Add(h->Customize.Sex);
                hc.Add(h->Customize.BodyType);
                hc.Add(h->Customize.Face);
            }
        }

        return hc.ToHashCode();
    }

    private void CollectLiveDrawObjectPointers(HashSet<nint> dst)
    {
        dst.Clear();

        var gom = CSGameObjectManager.Instance();
        if (gom != null)
        {
            var sorted = gom->Objects.IndexSorted;
            for (var i = 0; i < sorted.Length; i++)
            {
                var csObj = sorted[i].Value;
                if (csObj != null && csObj->DrawObject != null)
                    dst.Add((nint)csObj->DrawObject);
            }
        }

        var com = CSClientObjectManager.Instance();
        if (com != null)
        {
            var battleCharas = com->BattleCharas;
            for (var i = 0; i < battleCharas.Length; i++)
            {
                var bc = battleCharas[i].BattleChara;
                if (bc != null)
                {
                    var csObj = (CSGameObject*)bc;
                    if (csObj->DrawObject != null)
                        dst.Add((nint)csObj->DrawObject);
                }
            }
        }
    }

    private bool RemoveDirectHookAndRevert(nint drawObjPtr)
    {
        if (drawObjPtr == nint.Zero)
            return false;

        var removed = _havokHooksByDrawObj.Remove(drawObjPtr);
        removed |= _fullCombinedHooksByDrawObj.Remove(drawObjPtr);
        CollectLiveDrawObjectPointers(_liveDrawObjSet);
        if (_liveDrawObjSet.Contains(drawObjPtr))
        {
            var drawObj = (DrawObject*)drawObjPtr;
            if (drawObj != null && drawObj->GetObjectType() == ObjectType.CharacterBase)
                _skeletonService.RevertCustomizePlusPoseOnCharacterBase((CharacterBase*)drawObj);
        }
        return removed;
    }

    private void RevertPoseIfLive(ushort objIndex, uint entityId, nint drawObjPtr, HashSet<nint>? liveDrawObjs = null)
    {
        if (drawObjPtr == nint.Zero)
            return;

        if (liveDrawObjs is null)
        {
            CollectLiveDrawObjectPointers(_liveDrawObjSet);
            liveDrawObjs = _liveDrawObjSet;
        }

        if (!liveDrawObjs.Contains(drawObjPtr))
            return;

        var obj = objIndex < _objectTable.Length ? _objectTable[objIndex] : null;
        if (obj is not null && obj.Address != nint.Zero && obj.EntityId == entityId)
        {
            var csObj = (CSGameObject*)obj.Address;
            if (csObj == null || (nint)csObj->DrawObject != drawObjPtr)
                return;
        }

        var drawObj = (DrawObject*)drawObjPtr;
        if (drawObj != null && drawObj->GetObjectType() == ObjectType.CharacterBase)
            _skeletonService.RevertCustomizePlusPoseOnCharacterBase((CharacterBase*)drawObj);
    }

    private bool ClearObjectInjectionIfNeeded(ushort objIndex)
    {
        if (!_activeByObjectIndex.TryGetValue(objIndex, out var prev))
            return false;

        var hookRemoved = false;
        if (prev.DrawObjectPtr != nint.Zero)
        {
            hookRemoved |= _havokHooksByDrawObj.Remove(prev.DrawObjectPtr);
            hookRemoved |= _fullCombinedHooksByDrawObj.Remove(prev.DrawObjectPtr);
        }

        if (!prev.YieldedToNative && prev.Mode == CustomizePlusAssignmentMode.Profile)
            RevertPoseIfLive(prev.ObjectIndex, prev.EntityId, prev.DrawObjectPtr);

        _activeByObjectIndex.Remove(objIndex);
        return hookRemoved;
    }

    private Dictionary<string, CustomizePlusGroupAssignment> BuildGroupAssignmentLookup()
    {
        var map = new Dictionary<string, CustomizePlusGroupAssignment>(StringComparer.OrdinalIgnoreCase);
        foreach (var g in _config.CustomizePlusGroupAssignments)
        {
            if (!string.IsNullOrWhiteSpace(g.GroupKey))
                map[g.GroupKey] = g;
        }
        return map;
    }

    private static string FormatGroupTitle(string key) =>
        RaceGenderCatalog.GroupByKey.TryGetValue(key, out var def) ? def.DisplayName : key;

    private static bool BoneMapsEqual(
        IReadOnlyDictionary<string, CustomizePlusBoneTransform> a,
        IReadOnlyDictionary<string, CustomizePlusBoneTransform> b)
    {
        if (ReferenceEquals(a, b))
            return true;
        if (a.Count != b.Count)
            return false;
        foreach (var kv in a)
        {
            if (!b.TryGetValue(kv.Key, out var bVal) || kv.Value != bVal)
                return false;
        }
        return true;
    }

    public void Dispose()
    {
        _cplusIpc.LiveProfilesChanged -= OnLiveProfilesChanged;
        RevertAllTemporaryProfiles();
        _evalCacheByIndex.Clear();
    }
}
