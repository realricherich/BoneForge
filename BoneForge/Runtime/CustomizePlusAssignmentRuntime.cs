using System.Numerics;
using BoneForge.Api;
using BoneForge.GameData;
using BoneForge.Models;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using Newtonsoft.Json.Linq;
using CSGameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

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
    private readonly Dictionary<ushort, CachedActorResolution> _evalCacheByIndex = [];
    private readonly Dictionary<nint, DrawObjectHookEntry> _havokHooksByDrawObj = [];
    private IReadOnlyDictionary<nint, DrawObjectHookEntry> _havokHooksSnapshot =
        new Dictionary<nint, DrawObjectHookEntry>();
    private readonly Dictionary<Guid, ParsedBoneProfile> _parsedBoneMapCache = [];
    private readonly HashSet<Guid> _ownedTempProfileGuids = [];
    private long _lastIpcSyncTick;
    private long _localAssignRev = 1;
    private bool _forceResync = true;

    public long ConfigSyncRevision { get; private set; }
    public Action<int, nint>? RequestActorRedraw { get; set; }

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
        foreach (var s in _activeByObjectIndex.Values)
        {
            if (s.YieldedToNative)
                continue;
            if (s.Mode == CustomizePlusAssignmentMode.Disable)
                disabled++;
            else if (s.UsesDirectFallback)
                direct++;
            else if (s.TempIpcGuid is { } g && g != Guid.Empty)
                ipc++;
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
        if (_cplusIpc.TryFindNativeCustomizePlusProfileForActor(classified, homeWorldId, obj.BaseId, out var nativeName))
            return nativeName;

        return null;
    }

    public ResolvedCustomizePlusAssignment ResolveAssignmentForActor(LiveActorClassification actor)
    {
        var groupMap = BuildGroupAssignmentLookup();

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

    public int ForceReapplyAll()
    {
        RevertAllTemporaryProfiles();
        _localAssignRev++;
        _forceResync = true;
        ProcessFrameworkUpdate();
        return _activeByObjectIndex.Count(kv => !kv.Value.YieldedToNative);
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
        _evalCacheByIndex.Clear();
        if (_havokHooksByDrawObj.Count > 0)
        {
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
            return;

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
                    applyForkExtensions: hookEntry.ApplyForkExtensions);
            }
        }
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
        if (!_config.EnableCustomizePlusIntegration || !_config.EnableCustomizePlusGroupInjection)
        {
            if (_activeByObjectIndex.Count > 0 || _havokHooksByDrawObj.Count > 0)
                RevertAllTemporaryProfiles(redrawDirectFallbackActors: true);
            _evalCacheByIndex.Clear();
            return;
        }

        // Poll / flush Customize+ live updates automatically so bone edits, renames, toggles follow live
        var watchedIds = _activeByObjectIndex.Values
            .Where(s => !s.YieldedToNative && s.TargetProfileId is { } pid && pid != Guid.Empty)
            .Select(s => s.TargetProfileId!.Value)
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

        var anyAssignedRule = false;
        for (var i = 0; i < _config.CustomizePlusGroupAssignments.Count; i++)
        {
            if (_config.CustomizePlusGroupAssignments[i].Mode != CustomizePlusAssignmentMode.Unassigned)
            {
                anyAssignedRule = true;
                break;
            }
        }

        if (!anyAssignedRule)
        {
            if (_activeByObjectIndex.Count > 0 || _havokHooksByDrawObj.Count > 0)
                RevertAllTemporaryProfiles();
            _evalCacheByIndex.Clear();
            return;
        }

        var seenIndices = new HashSet<ushort>();
        var seenDrawObjs = new HashSet<nint>();
        var hooksChanged = false;
        var profilesRev = _cplusIpc.ProfilesRevision;
        var localAssignRev = _localAssignRev;

        foreach (var obj in _objectTable)
        {
            if (obj is null || obj.Address == nint.Zero)
                continue;

            var objIndex = (ushort)obj.ObjectIndex;
            var csObj = (CSGameObject*)obj.Address;
            var drawObjPtr = csObj != null ? (nint)csObj->DrawObject : nint.Zero;
            if (drawObjPtr == nint.Zero)
                continue;

            seenIndices.Add(objIndex);

            LiveActorClassification classified;
            ResolvedCustomizePlusAssignment resolved;
            if (_evalCacheByIndex.TryGetValue(objIndex, out var cachedEval) &&
                !resyncRequested &&
                cachedEval.EntityId == obj.EntityId &&
                cachedEval.DrawObjPtr == drawObjPtr &&
                cachedEval.ProfilesRevision == profilesRev &&
                cachedEval.LocalAssignRev == localAssignRev &&
                now - cachedEval.LastEvalTick < 3000)
            {
                classified = cachedEval.Classified;
                resolved = cachedEval.Resolved;
            }
            else
            {
                // Classify using original pre-Glamourer gender/race for Customize+ group matching
                classified = RaceGenderCatalog.ClassifyLiveActor(obj, _dataManager, preferOriginalAppearance: true);
                resolved = ResolveAssignmentForActor(classified);
                _evalCacheByIndex[objIndex] = new CachedActorResolution
                {
                    EntityId = obj.EntityId,
                    DrawObjPtr = drawObjPtr,
                    ProfilesRevision = profilesRev,
                    LocalAssignRev = localAssignRev,
                    LastEvalTick = now,
                    Classified = classified,
                    Resolved = resolved,
                };
            }

            if (resolved.Mode == CustomizePlusAssignmentMode.Unassigned)
            {
                if (_activeByObjectIndex.ContainsKey(objIndex))
                    hooksChanged |= ClearObjectInjectionIfNeeded(objIndex, yieldedToNative: false);
                continue;
            }

            // Follow Customize+'s own settings & never overwrite named/native Customize+ profiles.
            var homeWorldId = obj is IPlayerCharacter pc ? (ushort)pc.HomeWorld.RowId : (ushort)0;
            var hasNativeConfigTarget = _cplusIpc.TryFindNativeCustomizePlusProfileForActor(classified, homeWorldId, obj.BaseId, out _);
            var hasLiveExternalProfile = false;
            if (_cplusIpc.IsAvailable)
            {
                var (codeNow, idNow) = _cplusIpc.GetActiveProfileIdWithCode(objIndex);
                if (codeNow == 0 && idNow is { } activeGuid && activeGuid != Guid.Empty && !_ownedTempProfileGuids.Contains(activeGuid))
                    hasLiveExternalProfile = true;
            }

            if (hasNativeConfigTarget || hasLiveExternalProfile)
            {
                if (!_activeByObjectIndex.TryGetValue(objIndex, out var prevState) || !prevState.YieldedToNative)
                {
                    hooksChanged |= ClearObjectInjectionIfNeeded(objIndex, yieldedToNative: true);
                    _activeByObjectIndex[objIndex] = new ActiveObjectInjection
                    {
                        ObjectIndex = objIndex,
                        EntityId = obj.EntityId,
                        DrawObjectPtr = drawObjPtr,
                        Mode = resolved.Mode,
                        ResolutionLabel = "Native C+ Profile",
                        YieldedToNative = true,
                        LastIpcVerifyTick = now,
                    };
                }
                continue;
            }

            if (resolved.Mode == CustomizePlusAssignmentMode.Disable)
            {
                if (_activeByObjectIndex.TryGetValue(objIndex, out var prevDis) &&
                    !prevDis.YieldedToNative &&
                    prevDis.EntityId == obj.EntityId &&
                    prevDis.DrawObjectPtr == drawObjPtr &&
                    prevDis.Mode == CustomizePlusAssignmentMode.Disable)
                {
                    continue;
                }

                hooksChanged |= ClearObjectInjectionIfNeeded(objIndex, yieldedToNative: false);
                _activeByObjectIndex[objIndex] = new ActiveObjectInjection
                {
                    ObjectIndex = objIndex,
                    EntityId = obj.EntityId,
                    DrawObjectPtr = drawObjPtr,
                    Mode = CustomizePlusAssignmentMode.Disable,
                    ResolutionLabel = resolved.ResolutionLabel,
                };
                continue;
            }

            if (resolved.ProfileId is not { } targetPid || targetPid == Guid.Empty)
            {
                if (_activeByObjectIndex.ContainsKey(objIndex))
                    hooksChanged |= ClearObjectInjectionIfNeeded(objIndex, yieldedToNative: false);
                continue;
            }

            var contentRev = _cplusIpc.GetProfileContentRevision(targetPid);

            if (_activeByObjectIndex.TryGetValue(objIndex, out var existing) &&
                !existing.YieldedToNative &&
                existing.EntityId == obj.EntityId &&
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
                    var (activeCode, activeOnObj) = _cplusIpc.GetActiveProfileIdWithCode(objIndex);
                    if (activeCode == 0 && activeOnObj is { } curGuid && curGuid != Guid.Empty && !_ownedTempProfileGuids.Contains(curGuid))
                    {
                        // A higher-priority Customize+ profile became active on this actor — yield immediately!
                        hooksChanged |= ClearObjectInjectionIfNeeded(objIndex, yieldedToNative: true);
                        _activeByObjectIndex[objIndex] = new ActiveObjectInjection
                        {
                            ObjectIndex = objIndex,
                            EntityId = obj.EntityId,
                            DrawObjectPtr = drawObjPtr,
                            Mode = resolved.Mode,
                            ResolutionLabel = "Native C+ Profile",
                            YieldedToNative = true,
                            LastIpcVerifyTick = now,
                        };
                        continue;
                    }

                    // Note: Customize+ GetActiveProfileIdOnCharacter filters out IsTemporary profiles and returns
                    // ErrorCode 2 (ProfileNotFound) when only a temporary profile is active; never treat 2 as lost!
                    if (existing.TempIpcGuid is { } tg && tg != Guid.Empty &&
                        ((activeCode == 0 && activeOnObj != tg) || (activeCode != 0 && activeCode != 2)))
                    {
                        ipcStillHolding = false;
                    }
                }

                if (ipcStillHolding)
                {
                    // Normal IPC-managed characters run 100% natively in Customize+ without BoneForge Havok hooks.
                    // Only Direct Fallback (untargetables / invalid / Others) uses the post-FinishAnimation ModelPose hook.
                    if (existing.UsesDirectFallback && (_config.CustomizePlusInjectUntargetableFallback || classified.IsUntargetable))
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

            if (_cplusIpc.IsAvailable)
            {
                // Always inject with Priority = -10000 so BoneForge never outranks Customize+'s own profiles
                var lowPriorityPayload = CustomizePlusIpc.BuildLowPriorityTemporaryProfileJson(json, -10000);
                var (code, ipcTempGuid) = _cplusIpc.SetTemporaryProfileOnCharacter(objIndex, lowPriorityPayload);
                if (code == 0 && ipcTempGuid is { } validGuid && validGuid != Guid.Empty)
                {
                    tempId = validGuid;
                    _ownedTempProfileGuids.Add(validGuid);
                }
                else
                {
                    // Customize+ rejects untargetables, mounts, fashion accessories, minions, and event/cutscene models as "Invalid" (ErrorCode 1)
                    useDirectFallback = _config.CustomizePlusInjectUntargetableFallback || classified.IsUntargetable;
                }
            }
            else if (_config.CustomizePlusInjectUntargetableFallback || classified.IsUntargetable)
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
                    EntityId = obj.EntityId,
                    DrawObjectPtr = drawObjPtr,
                    TargetProfileId = targetPid,
                    ProfileContentRevision = contentRev,
                    TempIpcGuid = tempId,
                    Mode = CustomizePlusAssignmentMode.Profile,
                    ResolutionLabel = resolved.ResolutionLabel,
                    UsesDirectFallback = useDirectFallback,
                    UsesForkHook = attachDirectHook,
                    LastIpcVerifyTick = now,
                };
            }
        }

        // Clean up actors that disappeared from the object table
        foreach (var staleIdx in _activeByObjectIndex.Keys.Where(idx => !seenIndices.Contains(idx)).ToList())
            hooksChanged |= ClearObjectInjectionIfNeeded(staleIdx, yieldedToNative: false);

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
                _cplusIpc.DeleteTemporaryProfileByUniqueId(g);
                _ownedTempProfileGuids.Remove(g);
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
                  ?? true;

            var topConstraints = GetProp(obj, "BoneConstraints") as JObject ?? GetProp(obj, "Constraints") as JObject;
            if (GetProp(obj, "RigFixes") is not null || GetProp(obj, "EnableRigFixes") is not null || GetProp(obj, "ChildScaling") is not null || topConstraints is not null)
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
                    var boneRigFix = GetProp(bv, "RigFixes")?.Value<bool>()
                        ?? GetProp(bv, "RigFix")?.Value<bool>()
                        ?? profileRigFix;

                    var constraint = ParseBoneConstraint(
                        GetProp(bv, "Constraints") as JObject
                        ?? GetProp(bv, "BoneConstraints") as JObject
                        ?? (topConstraints is not null ? GetProp(topConstraints, prop.Name) as JObject : null),
                        bv);

                    var hasCs = Vector3.DistanceSquared(cs, Vector3.One) >= 0.00001f;
                    if (hasCs || propTrans || propRot || propScale || csIndependent || constraint.HasValue)
                        hasForkExtensions = true;

                    if (t == Vector3.Zero &&
                        r == Vector3.Zero &&
                        Vector3.DistanceSquared(s, Vector3.One) < 0.00001f &&
                        !hasCs &&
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
                        constraint);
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
