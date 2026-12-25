using System.Numerics;
using BoneForge.Api;
using BoneForge.GameData;
using BoneForge.Models;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using Newtonsoft.Json.Linq;
using CSClientObjectManager = FFXIVClientStructs.FFXIV.Client.Game.Object.ClientObjectManager;
using CSGameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;
using CSGameObjectManager = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObjectManager;

namespace BoneForge.Runtime;

public sealed record ResolvedCustomizePlusAssignment(
    CustomizePlusAssignmentMode Mode,
    Guid? ProfileId,
    string ProfileName,
    string WinningGroupKey,
    string ResolutionLabel,
    bool YieldedToCustomizePlus = false);

/// <summary>
/// Evaluates Penumbra-style Race/Clan/Gender/Age/Entity group assignments across all live actors
/// (PC, NPC, Children, Elderly, Minions, Mounts, Fashion Accessories, Others),
/// respects Customize+'s own active profiles and settings (never overwriting named profile characters),
/// injects temporary profiles at lower priority (-10000) with fork features auto-applied, and runs
/// clean FinishAnimation-hooked Havok transforms for untargetable/non-IPC actors.
/// </summary>
public sealed unsafe class CustomizePlusAssignmentRuntime : IDisposable
{
    private readonly record struct ParsedBoneProfile(
        IReadOnlyDictionary<string, CustomizePlusBoneTransform> Bones,
        bool HasForkExtensions);

    private readonly record struct DrawObjectHookEntry(
        IReadOnlyDictionary<string, CustomizePlusBoneTransform> Bones,
        bool ApplyBaseTransforms,
        bool ApplyForkExtensions);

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
        public Guid? TargetProfileId;
        public long ProfileContentRevision;
        public Guid? TempIpcGuid;
        public CustomizePlusAssignmentMode Mode;
        public string ResolutionLabel = string.Empty;
        public bool UsesDirectFallback;
        public bool UsesForkHook;
        public bool YieldedToNative;
        public long LastIpcVerifyTick;
    }

    private sealed class CachedActorResolution
    {
        public uint EntityId;
        public nint DrawObjPtr;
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
    private readonly Dictionary<nint, Guid> _activeClientViewsByDrawObj = [];
    private readonly Dictionary<ushort, CachedActorResolution> _evalCacheByIndex = [];
    private readonly Dictionary<nint, DrawObjectHookEntry> _havokHooksByDrawObj = [];
    private IReadOnlyDictionary<nint, DrawObjectHookEntry> _havokHooksSnapshot =
        new Dictionary<nint, DrawObjectHookEntry>();
    private readonly Dictionary<Guid, ParsedBoneProfile> _parsedBoneMapCache = [];
    private readonly HashSet<Guid> _ownedTempProfileGuids = [];
    private long _lastIpcSyncTick;
    private long _localAssignRev = 1;
    private bool _forceResync = true;
    private bool _isTemporarilyUnloaded;

    public bool IsTemporarilyUnloaded => _isTemporarilyUnloaded;

    public long ConfigSyncRevision { get; private set; }
    public Action<int, nint>? RequestActorRedraw { get; set; }
    public Func<int, int>? GetCutsceneParentIndex { get; set; }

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
        if (changedProfileId is { } uid && uid != Guid.Empty)
            _parsedBoneMapCache.Remove(uid);
        else
            _parsedBoneMapCache.Clear();

        _localAssignRev++;
        _forceResync = true;
    }

    public void InvalidateAssignments()
    {
        _localAssignRev++;
        _forceResync = true;
        _parsedBoneMapCache.Clear();
    }

    private void PublishHavokHooksSnapshot()
    {
        if (_havokHooksByDrawObj.Count == 0)
        {
            Volatile.Write(ref _havokHooksSnapshot, new Dictionary<nint, DrawObjectHookEntry>());
            return;
        }

        Volatile.Write(ref _havokHooksSnapshot, new Dictionary<nint, DrawObjectHookEntry>(_havokHooksByDrawObj));
    }

    public (int IpcCount, int DirectFallbackCount, int DisabledCount) GetActiveInjectionCounts()
    {
        var ipc = 0;
        var direct = 0;
        var disabled = 0;
        var accountedDrawObjs = new HashSet<nint>();
        foreach (var s in _activeByObjectIndex.Values)
        {
            if (s.YieldedToNative)
                continue;
            if (s.Mode == CustomizePlusAssignmentMode.Disable)
            {
                disabled++;
            }
            else if (s.UsesDirectFallback)
            {
                direct++;
                if (s.DrawObjectPtr != nint.Zero)
                    accountedDrawObjs.Add(s.DrawObjectPtr);
            }
            else if (s.TempIpcGuid is { } g && g != Guid.Empty)
            {
                ipc++;
            }
        }
        foreach (var drawPtr in _activeClientViewsByDrawObj.Keys)
        {
            if (accountedDrawObjs.Add(drawPtr))
                direct++;
        }
        return (ipc, direct, disabled);
    }

    public bool IsOwnedTemporaryProfile(Guid? profileId) =>
        profileId is { } g && g != Guid.Empty && _ownedTempProfileGuids.Contains(g);

    public string? GetYieldedCustomizePlusProfileName(IGameObject obj, LiveActorClassification classified)
    {
        if (obj.Address == nint.Zero)
            return null;

        var objIndex = (ushort)obj.ObjectIndex;
        var (activeCode, activeId) = _cplusIpc.GetActiveProfileIdWithCode(objIndex);
        if (activeCode == 0 && activeId is { } aid && aid != Guid.Empty && !_ownedTempProfileGuids.Contains(aid))
        {
            var rep = _cplusIpc.GetReportedProfileSummary(objIndex);
            return rep.HasActiveProfile ? rep.ProfileName : aid.ToString("N")[..8];
        }

        var homeWorldId = obj is IPlayerCharacter pc ? (ushort)pc.HomeWorld.RowId : (ushort)0;
        if (_cplusIpc.TryFindNativeCustomizePlusProfileForActor(classified, homeWorldId, obj.BaseId, out var nativeName, out _, obj.Name.TextValue))
            return nativeName;

        return null;
    }

    public ResolvedCustomizePlusAssignment ResolveAssignmentForActor(
        LiveActorClassification actor,
        IReadOnlyDictionary<Guid, bool>? enabledProfileById = null)
    {
        var groupMap = BuildGroupAssignmentLookup();
        var enabledLookup = enabledProfileById ?? BuildEnabledProfileLookup();

        // Walk actor's ordered specificity chain:
        // Yourself -> Minions/Mounts/Fashion -> Children/Elderly -> Clan -> Generic Gender -> Others -> Base
        foreach (var groupKey in actor.CandidateGroupKeys)
        {
            if (!groupMap.TryGetValue(groupKey, out var assign) || assign.Mode == CustomizePlusAssignmentMode.Unassigned)
                continue;

            if (assign.Mode == CustomizePlusAssignmentMode.Disable)
            {
                return new ResolvedCustomizePlusAssignment(
                    CustomizePlusAssignmentMode.Disable,
                    null,
                    "Disable",
                    groupKey,
                    $"Disabled ({FormatGroupTitle(groupKey)})");
            }

            if (assign.Mode == CustomizePlusAssignmentMode.Profile && assign.ProfileId is { } pid && pid != Guid.Empty)
            {
                // Respect Customize+'s own Enabled/Paused toggle: never force-inject a paused/disabled Customize+ profile.
                if (enabledLookup.TryGetValue(pid, out var isEnabledInCPlus) && !isEnabledInCPlus)
                    continue;

                return new ResolvedCustomizePlusAssignment(
                    CustomizePlusAssignmentMode.Profile,
                    pid,
                    assign.ProfileName,
                    groupKey,
                    FormatGroupTitle(groupKey));
            }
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

    private IGameObject? ResolveCutsceneParentObject(IGameObject obj)
    {
        if (obj.ObjectIndex < 200 || GetCutsceneParentIndex is null)
            return null;

        try
        {
            var parentIdx = GetCutsceneParentIndex(obj.ObjectIndex);
            if (parentIdx >= 0 && parentIdx < _objectTable.Length && parentIdx != obj.ObjectIndex)
                return _objectTable[parentIdx];
        }
        catch
        {
            // Ignore IPC failures when Penumbra is unavailable
        }

        return null;
    }

    public int ForceReapplyAll()
    {
        _isTemporarilyUnloaded = false;
        RevertAllTemporaryProfiles();
        _localAssignRev++;
        _forceResync = true;
        ProcessFrameworkUpdate();
        return _activeByObjectIndex.Count(kv => !kv.Value.YieldedToNative);
    }

    public int TemporarilyUnloadAllProfiles()
    {
        _isTemporarilyUnloaded = true;
        return RevertAllTemporaryProfiles(redrawDirectFallbackActors: true);
    }

    public int RevertAllTemporaryProfiles(bool redrawDirectFallbackActors = true)
    {
        var reverted = 0;
        var directFallbackTargets = redrawDirectFallbackActors && RequestActorRedraw is not null
            ? new List<(int ObjectIndex, nint ActorAddr, uint EntityId)>()
            : null;

        foreach (var kv in _activeByObjectIndex.ToList())
        {
            var state = kv.Value;
            if (!state.YieldedToNative)
            {
                if (state.TempIpcGuid is { } tempGuid && tempGuid != Guid.Empty)
                {
                    _cplusIpc.DeleteTemporaryProfileByUniqueId(tempGuid, ignoreIntegrationToggle: true);
                    _ownedTempProfileGuids.Remove(tempGuid);
                    reverted++;
                }
                else if (!state.UsesDirectFallback && state.Mode == CustomizePlusAssignmentMode.Profile)
                {
                    _cplusIpc.DeleteTemporaryProfileOnCharacter(state.ObjectIndex, ignoreIntegrationToggle: true);
                    reverted++;
                }
            }

            if (state.UsesDirectFallback || state.UsesForkHook)
            {
                RevertPoseIfLive(state.ObjectIndex, state.EntityId, state.DrawObjectPtr);
            }

            if (state.UsesDirectFallback)
            {
                reverted++;
                if (directFallbackTargets is not null)
                {
                    var obj = state.ObjectIndex < _objectTable.Length ? _objectTable[state.ObjectIndex] : null;
                    if (obj is not null && obj.Address != nint.Zero && obj.EntityId == state.EntityId)
                        directFallbackTargets.Add((state.ObjectIndex, obj.Address, state.EntityId));
                }
            }
        }

        _activeByObjectIndex.Clear();
        _activeClientViewsByDrawObj.Clear();
        _evalCacheByIndex.Clear();
        if (_havokHooksByDrawObj.Count > 0)
        {
            foreach (var staleDrawPtr in _havokHooksByDrawObj.Keys.ToList())
            {
                var d = (DrawObject*)staleDrawPtr;
                if (d != null && d->GetObjectType() == ObjectType.CharacterBase)
                    _skeletonService.RevertCustomizePlusPoseOnCharacterBase((CharacterBase*)d);
            }
            _havokHooksByDrawObj.Clear();
            PublishHavokHooksSnapshot();
        }
        _skeletonService.ClearCustomizePlusPoseCache();

        if (directFallbackTargets is not null)
        {
            foreach (var target in directFallbackTargets)
                RequestActorRedraw?.Invoke(target.ObjectIndex, target.ActorAddr);
        }

        return reverted;
    }

    public int RevertDirectFallbackActors()
    {
        var reverted = 0;
        var redrawTargets = new List<(int ObjectIndex, nint ActorAddr)>();

        foreach (var kv in _activeByObjectIndex.Where(p => p.Value.UsesDirectFallback).ToList())
        {
            var state = kv.Value;
            if (state.DrawObjectPtr != nint.Zero)
                _havokHooksByDrawObj.Remove(state.DrawObjectPtr);

            RevertPoseIfLive(state.ObjectIndex, state.EntityId, state.DrawObjectPtr);

            var obj = state.ObjectIndex < _objectTable.Length ? _objectTable[state.ObjectIndex] : null;
            if (obj is not null && obj.Address != nint.Zero && obj.EntityId == state.EntityId)
                redrawTargets.Add((state.ObjectIndex, obj.Address));

            _activeByObjectIndex.Remove(kv.Key);
            _evalCacheByIndex.Remove(kv.Key);
            reverted++;
        }

        if (reverted > 0)
        {
            PublishHavokHooksSnapshot();
            foreach (var target in redrawTargets)
                RequestActorRedraw?.Invoke(target.ObjectIndex, target.ActorAddr);
        }

        return reverted;
    }

    public void ApplyAllDirectFallbackForRender()
    {
        if (!_config.EnableCustomizePlusIntegration || !_config.EnableCustomizePlusGroupInjection)
        {
            _skeletonService.RestorePendingDirectFallbackPoses();
            return;
        }

        _skeletonService.BeginDirectFallbackRenderFrame();

        var snapshot = Volatile.Read(ref _havokHooksSnapshot);
        if (snapshot.Count == 0)
            return;

        foreach (var kv in snapshot)
        {
            var drawObjPtr = kv.Key;
            var hookEntry = kv.Value;
            if (drawObjPtr == nint.Zero || hookEntry.Bones.Count == 0)
                continue;

            var drawObj = (DrawObject*)drawObjPtr;
            if (drawObj != null && drawObj->GetObjectType() == ObjectType.CharacterBase)
            {
                _skeletonService.ApplyCustomizePlusTransformsToCharacterBase(
                    (CharacterBase*)drawObj,
                    hookEntry.Bones,
                    applyBaseTransforms: hookEntry.ApplyBaseTransforms,
                    applyForkExtensions: hookEntry.ApplyForkExtensions,
                    recordForPostRenderRestore: true);
            }
        }
    }

    public void RestoreAllDirectFallbackAfterRender()
    {
        _skeletonService.RestorePendingDirectFallbackPoses();
    }

    public void OnDrawObjectDestroyed(nint drawObjPtr)
    {
        if (drawObjPtr == nint.Zero)
            return;

        if (_havokHooksByDrawObj.Remove(drawObjPtr))
            PublishHavokHooksSnapshot();

        var drawObj = (DrawObject*)drawObjPtr;
        if (drawObj != null && drawObj->GetObjectType() == ObjectType.CharacterBase)
            _skeletonService.ForgetDrawObject((CharacterBase*)drawObj);
    }

    public void ProcessFrameworkUpdate()
    {
        if (_isTemporarilyUnloaded ||
            !_config.EnableCustomizePlusIntegration ||
            !_config.EnableCustomizePlusGroupInjection)
        {
            if (_activeByObjectIndex.Count > 0 || _activeClientViewsByDrawObj.Count > 0 || _havokHooksByDrawObj.Count > 0)
                RevertAllTemporaryProfiles(redrawDirectFallbackActors: true);
            _evalCacheByIndex.Clear();
            return;
        }

        // Poll / flush Customize+ live updates automatically so bone edits, renames, toggles follow live
        var watchedIds = _activeByObjectIndex.Values
            .Where(s => !s.YieldedToNative && s.TargetProfileId is { } pid && pid != Guid.Empty)
            .Select(s => s.TargetProfileId!.Value)
            .Concat(_activeClientViewsByDrawObj.Values.Where(id => id != Guid.Empty))
            .Distinct()
            .ToArray();

        if (_cplusIpc.SyncLiveUpdatesIfDue(watchedIds))
        {
            foreach (var uid in watchedIds)
                _parsedBoneMapCache.Remove(uid);
            _localAssignRev++;
            _forceResync = true;
            ConfigSyncRevision++;
        }

        var now = Environment.TickCount64;
        var resyncRequested = _forceResync;
        if (!resyncRequested && now - _lastIpcSyncTick < 450)
            return;

        _lastIpcSyncTick = now;
        _forceResync = false;

        // Respect Customize+'s own global PluginEnabled switch so pausing Customize+ itself also pauses BoneForge injections.
        var ownSettings = _cplusIpc.GetOwnSettings();
        if (_cplusIpc.IsAvailable && !ownSettings.PluginEnabled)
        {
            if (_activeByObjectIndex.Count > 0 || _activeClientViewsByDrawObj.Count > 0 || _havokHooksByDrawObj.Count > 0)
                RevertAllTemporaryProfiles(redrawDirectFallbackActors: true);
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

        var seenIndices = new HashSet<ushort>();
        var seenDrawObjs = new HashSet<nint>();
        var seenClientDrawObjs = new HashSet<nint>();
        var hooksChanged = false;
        var profilesRev = _cplusIpc.ProfilesRevision;
        var localAssignRev = _localAssignRev;

        var candidates = CollectLiveActorCandidates();
        foreach (var cand in candidates)
        {
            var drawObjPtr = cand.DrawObjectPtr;
            if (drawObjPtr == nint.Zero || cand.CsObj == null)
                continue;

            var objIndex = cand.ObjIndex;
            if (!cand.IsClientObject)
                seenIndices.Add(objIndex);

            LiveActorClassification classified;
            ResolvedCustomizePlusAssignment resolved;
            if (!cand.IsClientObject &&
                _evalCacheByIndex.TryGetValue(objIndex, out var cachedEval) &&
                !resyncRequested &&
                cachedEval.EntityId == cand.EntityId &&
                cachedEval.DrawObjPtr == drawObjPtr &&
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
                var cutsceneParent = !cand.IsClientObject && cand.ManagedObj is not null
                    ? ResolveCutsceneParentObject(cand.ManagedObj)
                    : null;
                classified = RaceGenderCatalog.ClassifyNativeActor(
                    cand.CsObj,
                    _dataManager,
                    preferOriginalAppearance: _config.CustomizePlusPreserveOriginalGender,
                    specialScreen: cand.SpecialScreen,
                    isClientObject: cand.IsClientObject,
                    cutsceneParentCs: cutsceneParent is not null ? (CSGameObject*)cutsceneParent.Address : null,
                    localPlayerObj: localPlayerCs,
                    treatAsLocalPlayer: cand.TreatAsLocalPlayer,
                    nameOverride: cand.ManagedObj?.Name.TextValue);
                resolved = ResolveAssignmentForActor(classified, enabledLookup);

                if (!cand.IsClientObject)
                {
                    _evalCacheByIndex[objIndex] = new CachedActorResolution
                    {
                        EntityId = cand.EntityId,
                        DrawObjPtr = drawObjPtr,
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
                    hooksChanged |= ClearObjectInjectionIfNeeded(objIndex, yieldedToNative: false);
                if (cand.IsClientObject && _activeClientViewsByDrawObj.Remove(drawObjPtr))
                    hooksChanged |= RemoveDirectHookAndRevert(drawObjPtr);
                continue;
            }

            var rawActorName = cand.ManagedObj?.Name.TextValue ?? RaceGenderCatalog.ReadGameObjectName(cand.CsObj);
            var isSpecialOrUiSlot = cand.IsClientObject || cand.SpecialScreen != SpecialScreenKind.None || objIndex >= 240;
            var hasNativeConfigTarget = _cplusIpc.TryFindNativeCustomizePlusProfileForActor(
                classified,
                cand.HomeWorldId,
                cand.BaseId,
                out _,
                out var nativeProfileId,
                rawActorName);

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

            var activeCode = -1;
            Guid? activeGuid = null;
            if (_cplusIpc.IsAvailable && cplusCheckIdx < 260)
            {
                (activeCode, activeGuid) = _cplusIpc.GetActiveProfileIdWithCode(cplusCheckIdx);
                if (cand.IsClientObject &&
                    activeCode != 0 &&
                    classified.IsLocalPlayer &&
                    cand.SpecialScreen is SpecialScreenKind.CharacterWindow or SpecialScreenKind.TryOn or SpecialScreenKind.Cards)
                {
                    var (lpCode, lpGuid) = _cplusIpc.GetActiveProfileIdWithCode(0);
                    if (lpCode == 0 && lpGuid is { } lg && lg != Guid.Empty && !_ownedTempProfileGuids.Contains(lg))
                    {
                        activeCode = lpCode;
                        activeGuid = lpGuid;
                    }
                }
            }

            var hasLiveExternalProfile = activeCode == 0 &&
                                         activeGuid is { } ag &&
                                         ag != Guid.Empty &&
                                         !_ownedTempProfileGuids.Contains(ag);

            // Strictly one winning profile per actor: whenever base Customize+ has an active or matching native profile
            // and did not reject the actor as Invalid (activeCode == 1), yield completely so only that one profile applies.
            var cplusCanApplyNative = (hasLiveExternalProfile || hasNativeConfigTarget) &&
                                      activeCode != 1 &&
                                      (classified.SpecialScreen != SpecialScreenKind.Lobby || hasLiveExternalProfile);

            if (!cand.IsClientObject && !isSpecialOrUiSlot && cplusCanApplyNative)
            {
                if (!_activeByObjectIndex.TryGetValue(objIndex, out var prevState) || !prevState.YieldedToNative)
                {
                    hooksChanged |= ClearObjectInjectionIfNeeded(objIndex, yieldedToNative: true);
                    _activeByObjectIndex[objIndex] = new ActiveObjectInjection
                    {
                        ObjectIndex = objIndex,
                        EntityId = cand.EntityId,
                        DrawObjectPtr = drawObjPtr,
                        Mode = resolved.Mode,
                        ResolutionLabel = "Native C+ Profile",
                        YieldedToNative = true,
                        LastIpcVerifyTick = now,
                    };
                }
                else
                {
                    if (prevState.EntityId != cand.EntityId || prevState.DrawObjectPtr != drawObjPtr)
                    {
                        if (prevState.DrawObjectPtr != nint.Zero && prevState.DrawObjectPtr != drawObjPtr)
                            hooksChanged |= RemoveDirectHookAndRevert(prevState.DrawObjectPtr);
                        prevState.EntityId = cand.EntityId;
                        prevState.DrawObjectPtr = drawObjPtr;
                    }
                    if (_havokHooksByDrawObj.ContainsKey(drawObjPtr))
                        hooksChanged |= RemoveDirectHookAndRevert(drawObjPtr);
                }
                continue;
            }

            var uiHandledNativelyByCPlus = hasLiveExternalProfile ||
                                           (hasNativeConfigTarget &&
                                            activeCode != 1 &&
                                            _cplusIpc.IsAvailable &&
                                            classified.SpecialScreen != SpecialScreenKind.Lobby);
            if (isSpecialOrUiSlot && uiHandledNativelyByCPlus)
            {
                // Customize+ itself is already driving this UI slot natively; never apply a second profile/hook on top!
                if (!cand.IsClientObject && _activeByObjectIndex.ContainsKey(objIndex))
                    hooksChanged |= ClearObjectInjectionIfNeeded(objIndex, yieldedToNative: true);
                if (cand.IsClientObject && _activeClientViewsByDrawObj.Remove(drawObjPtr))
                    hooksChanged |= RemoveDirectHookAndRevert(drawObjPtr);
                else if (_havokHooksByDrawObj.ContainsKey(drawObjPtr))
                    hooksChanged |= RemoveDirectHookAndRevert(drawObjPtr);
                continue;
            }

            // Determine the single winning profile ID:
            // 1. Highest-priority matching base Customize+ profile (when Customize+ rejected actor as Invalid or IPC is offline / Lobby).
            // 2. Otherwise, the single highest-priority matching BoneForge group assignment.
            Guid? effectiveTargetPid = null;
            string effectiveLabel;
            var isNativeCPlusFallback = false;

            if (hasNativeConfigTarget &&
                nativeProfileId != Guid.Empty &&
                (activeCode == 1 || classified.SpecialScreen == SpecialScreenKind.Lobby || !_cplusIpc.IsAvailable))
            {
                effectiveTargetPid = nativeProfileId;
                effectiveLabel = classified.SpecialScreen != SpecialScreenKind.None
                    ? $"C+ ({classified.SpecialScreen})"
                    : "C+ (Invalid Fallback)";
                isNativeCPlusFallback = true;
            }
            else
            {
                if (resolved.Mode == CustomizePlusAssignmentMode.Disable)
                {
                    if (!cand.IsClientObject)
                    {
                        if (!(_activeByObjectIndex.TryGetValue(objIndex, out var prevDis) &&
                              !prevDis.YieldedToNative &&
                              prevDis.EntityId == cand.EntityId &&
                              prevDis.DrawObjectPtr == drawObjPtr &&
                              prevDis.Mode == CustomizePlusAssignmentMode.Disable))
                        {
                            hooksChanged |= ClearObjectInjectionIfNeeded(objIndex, yieldedToNative: false);
                            _activeByObjectIndex[objIndex] = new ActiveObjectInjection
                            {
                                ObjectIndex = objIndex,
                                EntityId = cand.EntityId,
                                DrawObjectPtr = drawObjPtr,
                                Mode = CustomizePlusAssignmentMode.Disable,
                                ResolutionLabel = resolved.ResolutionLabel,
                            };
                        }
                    }
                    else if (_activeClientViewsByDrawObj.Remove(drawObjPtr))
                    {
                        hooksChanged |= RemoveDirectHookAndRevert(drawObjPtr);
                    }
                    continue;
                }

                if (resolved.Mode == CustomizePlusAssignmentMode.Profile &&
                    resolved.ProfileId is { } groupPid &&
                    groupPid != Guid.Empty)
                {
                    effectiveTargetPid = groupPid;
                    effectiveLabel = resolved.ResolutionLabel;
                }
                else
                {
                    effectiveLabel = string.Empty;
                }
            }

            if (effectiveTargetPid is not { } targetPid || targetPid == Guid.Empty)
            {
                if (!cand.IsClientObject && _activeByObjectIndex.ContainsKey(objIndex))
                    hooksChanged |= ClearObjectInjectionIfNeeded(objIndex, yieldedToNative: false);
                if (cand.IsClientObject && _activeClientViewsByDrawObj.Remove(drawObjPtr))
                    hooksChanged |= RemoveDirectHookAndRevert(drawObjPtr);
                continue;
            }

            var contentRev = _cplusIpc.GetProfileContentRevision(targetPid);
            var allowDirectFallback = isNativeCPlusFallback || isSpecialOrUiSlot || _config.CustomizePlusInjectUntargetableFallback || classified.IsUntargetable;

            if (isSpecialOrUiSlot)
            {
                // Special UI screens (Lobby / Character Window / Try-On / Inspect / Cards / ClientObjectManager)
                // NEVER use SetTemporaryProfileOnCharacter because Customize+ aliases screen slots to LocalPlayer.
                if (allowDirectFallback)
                {
                    var parsedUi = GetOrParseProfileBoneMap(targetPid);
                    if (parsedUi is { Bones.Count: > 0 } uiData)
                    {
                        var entry = new DrawObjectHookEntry(uiData.Bones, ApplyBaseTransforms: true, ApplyForkExtensions: true);
                        if (!_havokHooksByDrawObj.TryGetValue(drawObjPtr, out var curHook) || curHook != entry)
                        {
                            _havokHooksByDrawObj[drawObjPtr] = entry;
                            hooksChanged = true;
                        }
                        seenDrawObjs.Add(drawObjPtr);
                        if (cand.IsClientObject)
                        {
                            seenClientDrawObjs.Add(drawObjPtr);
                            _activeClientViewsByDrawObj[drawObjPtr] = targetPid;
                        }
                        else
                        {
                            _activeByObjectIndex[objIndex] = new ActiveObjectInjection
                            {
                                ObjectIndex = objIndex,
                                EntityId = cand.EntityId,
                                DrawObjectPtr = drawObjPtr,
                                TargetProfileId = targetPid,
                                ProfileContentRevision = contentRev,
                                TempIpcGuid = null,
                                Mode = CustomizePlusAssignmentMode.Profile,
                                ResolutionLabel = effectiveLabel,
                                UsesDirectFallback = true,
                                UsesForkHook = true,
                                LastIpcVerifyTick = now,
                            };
                        }
                    }
                }
                continue;
            }

            if (_activeByObjectIndex.TryGetValue(objIndex, out var existing) &&
                !existing.YieldedToNative &&
                existing.EntityId == cand.EntityId &&
                existing.DrawObjectPtr == drawObjPtr &&
                existing.Mode == CustomizePlusAssignmentMode.Profile &&
                existing.TargetProfileId == targetPid &&
                existing.ProfileContentRevision == contentRev)
            {
                var ipcStillHolding = true;
                if (!existing.UsesDirectFallback &&
                    _cplusIpc.IsAvailable &&
                    (resyncRequested || now - existing.LastIpcVerifyTick >= 3000))
                {
                    existing.LastIpcVerifyTick = now;
                    var (curActiveCode, activeOnObj) = _cplusIpc.GetActiveProfileIdWithCode(objIndex);
                    if (curActiveCode == 0 && activeOnObj is { } curGuid && curGuid != Guid.Empty && !_ownedTempProfileGuids.Contains(curGuid))
                    {
                        hooksChanged |= ClearObjectInjectionIfNeeded(objIndex, yieldedToNative: true);
                        _activeByObjectIndex[objIndex] = new ActiveObjectInjection
                        {
                            ObjectIndex = objIndex,
                            EntityId = cand.EntityId,
                            DrawObjectPtr = drawObjPtr,
                            Mode = resolved.Mode,
                            ResolutionLabel = "Native C+ Profile",
                            YieldedToNative = true,
                            LastIpcVerifyTick = now,
                        };
                        continue;
                    }

                    if (existing.TempIpcGuid is { } tg && tg != Guid.Empty &&
                        ((curActiveCode == 0 && activeOnObj != tg) || (curActiveCode != 0 && curActiveCode != 2)))
                    {
                        ipcStillHolding = false;
                    }
                }

                if (ipcStillHolding)
                {
                    if (existing.UsesDirectFallback && allowDirectFallback)
                    {
                        var parsedLive = GetOrParseProfileBoneMap(targetPid);
                        if (parsedLive is { Bones.Count: > 0 } pl)
                        {
                            var desiredEntry = new DrawObjectHookEntry(pl.Bones, ApplyBaseTransforms: true, ApplyForkExtensions: true);
                            if (!_havokHooksByDrawObj.TryGetValue(drawObjPtr, out var curHook) || curHook != desiredEntry)
                            {
                                _havokHooksByDrawObj[drawObjPtr] = desiredEntry;
                                hooksChanged = true;
                            }
                            seenDrawObjs.Add(drawObjPtr);
                        }
                    }
                    continue;
                }
            }

            hooksChanged |= ClearObjectInjectionIfNeeded(objIndex, yieldedToNative: false);

            var json = _cplusIpc.GetProfileCharacterJson(targetPid, forceRefresh: false);
            if (string.IsNullOrWhiteSpace(json))
                json = _cplusIpc.GetProfileCharacterJson(targetPid, forceRefresh: true);
            if (string.IsNullOrWhiteSpace(json))
                continue;

            contentRev = _cplusIpc.GetProfileContentRevision(targetPid);
            var useDirectFallback = false;
            Guid? tempId = null;

            if (!isNativeCPlusFallback && !hasLiveExternalProfile && !hasNativeConfigTarget && _cplusIpc.IsAvailable)
            {
                // Always inject with Priority = -10000 so BoneForge never outranks Customize+'s own profiles
                var lowPriorityPayload = CustomizePlusIpc.BuildLowPriorityTemporaryProfileJson(json, -10000);
                var (code, ipcTempGuid) = _cplusIpc.SetTemporaryProfileOnCharacter(objIndex, lowPriorityPayload);
                if (code == 0 && ipcTempGuid is { } validGuid && validGuid != Guid.Empty)
                {
                    tempId = validGuid;
                    _ownedTempProfileGuids.Add(validGuid);
                }
                else if (code == 1 || classified.IsUntargetable)
                {
                    // Customize+ rejects untargetables, mounts, fashion accessories, minions, and event/cutscene models as "Invalid" (ErrorCode 1)
                    useDirectFallback = allowDirectFallback;
                }
            }
            else if (allowDirectFallback && !hasLiveExternalProfile && (isNativeCPlusFallback || !hasNativeConfigTarget))
            {
                useDirectFallback = true;
            }

            var attachDirectHook = false;
            if (useDirectFallback)
            {
                var parsed = GetOrParseProfileBoneMap(targetPid);
                if (parsed is { Bones.Count: > 0 } attachData)
                {
                    var entry = new DrawObjectHookEntry(attachData.Bones, ApplyBaseTransforms: true, ApplyForkExtensions: true);
                    if (!_havokHooksByDrawObj.TryGetValue(drawObjPtr, out var curHook) || curHook != entry)
                    {
                        _havokHooksByDrawObj[drawObjPtr] = entry;
                        hooksChanged = true;
                    }
                    seenDrawObjs.Add(drawObjPtr);
                    attachDirectHook = true;
                }
            }

            if (tempId is not null || useDirectFallback)
            {
                _activeByObjectIndex[objIndex] = new ActiveObjectInjection
                {
                    ObjectIndex = objIndex,
                    EntityId = cand.EntityId,
                    DrawObjectPtr = drawObjPtr,
                    TargetProfileId = targetPid,
                    ProfileContentRevision = contentRev,
                    TempIpcGuid = tempId,
                    Mode = CustomizePlusAssignmentMode.Profile,
                    ResolutionLabel = effectiveLabel,
                    UsesDirectFallback = useDirectFallback,
                    UsesForkHook = attachDirectHook,
                    LastIpcVerifyTick = now,
                };
            }
        }

        // Clean up actors that disappeared from the object table / client views
        foreach (var staleIdx in _activeByObjectIndex.Keys.Where(idx => !seenIndices.Contains(idx)).ToList())
            hooksChanged |= ClearObjectInjectionIfNeeded(staleIdx, yieldedToNative: false);

        foreach (var staleClientDraw in _activeClientViewsByDrawObj.Keys.Where(d => !seenClientDrawObjs.Contains(d)).ToList())
            _activeClientViewsByDrawObj.Remove(staleClientDraw);

        foreach (var staleEval in _evalCacheByIndex.Keys.Where(idx => !seenIndices.Contains(idx)).ToList())
            _evalCacheByIndex.Remove(staleEval);

        foreach (var staleDraw in _havokHooksByDrawObj.Keys.Where(d => !seenDrawObjs.Contains(d)).ToList())
        {
            _havokHooksByDrawObj.Remove(staleDraw);
            hooksChanged = true;
        }

        if (hooksChanged)
            PublishHavokHooksSnapshot();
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
            var homeWorld = obj is IPlayerCharacter pc ? (ushort)pc.HomeWorld.RowId : (ushort)0;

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

    private bool RemoveDirectHookAndRevert(nint drawObjPtr)
    {
        if (drawObjPtr == nint.Zero)
            return false;

        var removed = _havokHooksByDrawObj.Remove(drawObjPtr);
        var drawObj = (DrawObject*)drawObjPtr;
        if (drawObj != null && drawObj->GetObjectType() == ObjectType.CharacterBase)
            _skeletonService.RevertCustomizePlusPoseOnCharacterBase((CharacterBase*)drawObj);
        return removed;
    }

    private void RevertPoseIfLive(ushort objIndex, uint entityId, nint drawObjPtr)
    {
        if (drawObjPtr == nint.Zero)
            return;

        var obj = objIndex < _objectTable.Length ? _objectTable[objIndex] : null;
        if (obj is null || obj.Address == nint.Zero || obj.EntityId != entityId)
            return;

        var csObj = (CSGameObject*)obj.Address;
        if (csObj == null || (nint)csObj->DrawObject != drawObjPtr)
            return;

        var drawObj = (DrawObject*)drawObjPtr;
        if (drawObj != null && drawObj->GetObjectType() == ObjectType.CharacterBase)
            _skeletonService.RevertCustomizePlusPoseOnCharacterBase((CharacterBase*)drawObj);
    }

    private bool ClearObjectInjectionIfNeeded(ushort objIndex, bool yieldedToNative)
    {
        if (!_activeByObjectIndex.TryGetValue(objIndex, out var prev))
            return false;

        var hookRemoved = prev.DrawObjectPtr != nint.Zero && _havokHooksByDrawObj.Remove(prev.DrawObjectPtr);

        if (prev.UsesDirectFallback || prev.UsesForkHook)
            RevertPoseIfLive(prev.ObjectIndex, prev.EntityId, prev.DrawObjectPtr);

        if (!prev.YieldedToNative)
        {
            if (prev.TempIpcGuid is { } g && g != Guid.Empty)
            {
                var delCode = _cplusIpc.DeleteTemporaryProfileByUniqueId(g);
                _ownedTempProfileGuids.Remove(g);
                if (delCode != 0 && !yieldedToNative)
                    _cplusIpc.DeleteTemporaryProfileOnCharacter(objIndex);
            }
            else if (!yieldedToNative && !prev.UsesDirectFallback && prev.Mode == CustomizePlusAssignmentMode.Profile)
            {
                // Never call indiscriminate DeleteTemporaryProfileOnCharacter when yielding to native Customize+!
                _cplusIpc.DeleteTemporaryProfileOnCharacter(objIndex);
            }
        }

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

    private ParsedBoneProfile? GetOrParseProfileBoneMap(Guid profileId)
    {
        if (_parsedBoneMapCache.TryGetValue(profileId, out var cached))
            return cached;

        var json = _cplusIpc.GetProfileCharacterJson(profileId);
        if (string.IsNullOrWhiteSpace(json))
            return null;

        var map = new Dictionary<string, CustomizePlusBoneTransform>(StringComparer.OrdinalIgnoreCase);
        var hasForkExtensions = false;

        try
        {
            var obj = JObject.Parse(json);

            var profileRigFix = GetProp(obj, "RigFixes")?.Type == JTokenType.Boolean
                ? GetProp(obj, "RigFixes")!.Value<bool>()
                : GetProp(obj, "EnableRigFixes")?.Value<bool>()
                  ?? GetProp(obj, "ApplyRigFixes")?.Value<bool>()
                  ?? false;

            var profileFalloff = GetProp(obj, "PropagationFalloff")?.Value<float>() ?? 1.0f;
            if (!float.IsFinite(profileFalloff) || profileFalloff <= 0f)
                profileFalloff = 1.0f;

            var topConstraints = GetProp(obj, "BoneConstraints") as JObject ?? GetProp(obj, "Constraints") as JObject;
            if (profileRigFix || GetProp(obj, "RigFixes") is not null || GetProp(obj, "EnableRigFixes") is not null || GetProp(obj, "ChildScaling") is not null || topConstraints is not null)
                hasForkExtensions = true;

            if (GetProp(obj, "Bones") is JObject bonesObj)
            {
                foreach (var prop in bonesObj.Properties())
                {
                    if (prop.Value is not JObject bv)
                        continue;

                    var t = ReadVec3(GetProp(bv, "Translation"), Vector3.Zero);
                    var r = ReadVec3(GetProp(bv, "Rotation"), Vector3.Zero);
                    var s = ReadVec3(GetProp(bv, "Scaling"), Vector3.One);
                    var cs = ReadVec3(GetProp(bv, "ChildScaling"), Vector3.One);

                    var propTrans = GetProp(bv, "PropagateTranslation")?.Value<bool>() ?? false;
                    var propRot = GetProp(bv, "PropagateRotation")?.Value<bool>() ?? false;
                    var propScale = GetProp(bv, "PropagateScale")?.Value<bool>()
                        ?? GetProp(bv, "PropagateScaling")?.Value<bool>()
                        ?? false;
                    var csIndependent = GetProp(bv, "ChildScalingIndependent")?.Value<bool>()
                        ?? GetProp(bv, "ChildScaleIndependent")?.Value<bool>()
                        ?? false;

                    // Customize+ BoneTransform parity: zero ChildScaling when not independent reverts to One
                    if (cs == Vector3.Zero && !csIndependent)
                        cs = Vector3.One;

                    var boneRigFix = GetProp(bv, "RigFixes")?.Value<bool>()
                        ?? GetProp(bv, "RigFix")?.Value<bool>()
                        ?? profileRigFix;
                    var boneFalloff = GetProp(bv, "PropagationFalloff")?.Value<float>() ?? profileFalloff;
                    if (!float.IsFinite(boneFalloff) || boneFalloff < 0f)
                        boneFalloff = profileFalloff;

                    var constraint = ParseBoneConstraint(
                        GetProp(bv, "Constraints") as JObject
                        ?? GetProp(bv, "BoneConstraints") as JObject
                        ?? (topConstraints is not null ? GetProp(topConstraints, prop.Name) as JObject : null),
                        bv);

                    var hasEffectiveChildScale = propScale && csIndependent && Vector3.DistanceSquared(cs, Vector3.One) >= 0.00001f;
                    if (hasEffectiveChildScale || propTrans || propRot || propScale || csIndependent || constraint.HasValue || boneRigFix || boneFalloff < 0.9999f)
                        hasForkExtensions = true;

                    if (t == Vector3.Zero &&
                        r == Vector3.Zero &&
                        Vector3.DistanceSquared(s, Vector3.One) < 0.00001f &&
                        !hasEffectiveChildScale &&
                        !propTrans &&
                        !propRot &&
                        !propScale &&
                        !constraint.HasValue)
                    {
                        continue;
                    }

                    map[prop.Name] = new CustomizePlusBoneTransform(
                        t,
                        r,
                        s,
                        cs,
                        propTrans,
                        propRot,
                        propScale,
                        csIndependent,
                        boneRigFix,
                        constraint,
                        boneFalloff);
                }
            }
        }
        catch (Exception ex)
        {
            _log.Debug($"Failed parsing Customize+ bone map {profileId}: {ex.Message}");
        }

        var parsed = new ParsedBoneProfile(map, hasForkExtensions);
        _parsedBoneMapCache[profileId] = parsed;
        return parsed;
    }

    private static JToken? GetProp(JObject obj, string name) =>
        obj.GetValue(name, StringComparison.OrdinalIgnoreCase);

    private static CustomizePlusBoneConstraint? ParseBoneConstraint(JObject? cObj, JObject boneObj)
    {
        var src = cObj ?? boneObj;
        var minT = ReadNullableVec3(GetProp(src, "MinTranslation"));
        var maxT = ReadNullableVec3(GetProp(src, "MaxTranslation"));
        var minR = ReadNullableVec3(GetProp(src, "MinRotation"));
        var maxR = ReadNullableVec3(GetProp(src, "MaxRotation"));
        var minS = ReadNullableVec3(GetProp(src, "MinScaling") ?? GetProp(src, "MinScale"));
        var maxS = ReadNullableVec3(GetProp(src, "MaxScaling") ?? GetProp(src, "MaxScale"));

        if (!minT.HasValue && !maxT.HasValue && !minR.HasValue && !maxR.HasValue && !minS.HasValue && !maxS.HasValue)
            return null;

        return new CustomizePlusBoneConstraint(minT, maxT, minR, maxR, minS, maxS);
    }

    private static Vector3 ReadVec3(JToken? tok, Vector3 fallback)
    {
        if (tok is not JObject obj)
            return fallback;
        return new Vector3(
            GetProp(obj, "X")?.Value<float>() ?? fallback.X,
            GetProp(obj, "Y")?.Value<float>() ?? fallback.Y,
            GetProp(obj, "Z")?.Value<float>() ?? fallback.Z);
    }

    private static Vector3? ReadNullableVec3(JToken? tok)
    {
        if (tok is not JObject obj)
            return null;
        return new Vector3(
            GetProp(obj, "X")?.Value<float>() ?? 0f,
            GetProp(obj, "Y")?.Value<float>() ?? 0f,
            GetProp(obj, "Z")?.Value<float>() ?? 0f);
    }

    public void Dispose()
    {
        _cplusIpc.LiveProfilesChanged -= OnLiveProfilesChanged;
        RevertAllTemporaryProfiles();
        _evalCacheByIndex.Clear();
        _parsedBoneMapCache.Clear();
        _ownedTempProfileGuids.Clear();
    }
}
