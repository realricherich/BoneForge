using System.Numerics;
using BoneForge.Api;
using BoneForge.GameData;
using BoneForge.Models;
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
    string ResolutionLabel);

/// <summary>
/// Evaluates Penumbra-style Race/Clan/Gender/Age/Entity group assignments across all live actors
/// (PC, NPC, Children, Elderly, Minions, Mounts, Fashion Accessories, Untargetable models),
/// syncs live Customize+ profile edits automatically, and injects temporary profiles or
/// FinishAnimation-hooked Havok bone transforms regardless of targetability.
/// </summary>
public sealed unsafe class CustomizePlusAssignmentRuntime : IDisposable
{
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
        public long LastIpcVerifyTick;
    }

    private sealed class CachedActorResolution
    {
        public uint EntityId;
        public nint DrawObjPtr;
        public long ProfilesRevision;
        public long LocalAssignRev;
        public long LastEvalTick;
        public ResolvedCustomizePlusAssignment Resolved = null!;
        public bool IsUntargetable;
    }

    private readonly Configuration _config;
    private readonly CustomizePlusIpc _cplusIpc;
    private readonly SkeletonService _skeletonService;
    private readonly IObjectTable _objectTable;
    private readonly IDataManager _dataManager;
    private readonly IPluginLog _log;

    private readonly Dictionary<ushort, ActiveObjectInjection> _activeByObjectIndex = [];
    private readonly Dictionary<ushort, CachedActorResolution> _evalCacheByIndex = [];
    private readonly Dictionary<nint, IReadOnlyDictionary<string, CustomizePlusBoneTransform>> _directFallbackByDrawObj = [];
    private IReadOnlyDictionary<nint, IReadOnlyDictionary<string, CustomizePlusBoneTransform>> _directFallbackSnapshot =
        new Dictionary<nint, IReadOnlyDictionary<string, CustomizePlusBoneTransform>>();
    private readonly Dictionary<Guid, IReadOnlyDictionary<string, CustomizePlusBoneTransform>> _parsedBoneMapCache = [];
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

    private void PublishDirectFallbackSnapshot()
    {
        if (_directFallbackByDrawObj.Count == 0)
        {
            Volatile.Write(
                ref _directFallbackSnapshot,
                new Dictionary<nint, IReadOnlyDictionary<string, CustomizePlusBoneTransform>>());
            return;
        }

        Volatile.Write(
            ref _directFallbackSnapshot,
            new Dictionary<nint, IReadOnlyDictionary<string, CustomizePlusBoneTransform>>(_directFallbackByDrawObj));
    }

    public (int IpcCount, int DirectFallbackCount, int DisabledCount) GetActiveInjectionCounts()
    {
        var ipc = 0;
        var direct = 0;
        var disabled = 0;
        foreach (var s in _activeByObjectIndex.Values)
        {
            if (s.Mode == CustomizePlusAssignmentMode.Disable)
                disabled++;
            else if (s.UsesDirectFallback)
                direct++;
            else if (s.TempIpcGuid is { } g && g != Guid.Empty)
                ipc++;
        }
        return (ipc, direct, disabled);
    }

    public ResolvedCustomizePlusAssignment ResolveAssignmentForActor(LiveActorClassification actor)
    {
        var groupMap = BuildGroupAssignmentLookup();

        // Walk actor's ordered specificity chain (Yourself -> Minion/Mount/Fashion -> Age/Gender -> Clan -> Untargetable -> Generic -> Base)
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
        return _activeByObjectIndex.Count;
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
            if (state.TempIpcGuid is { } tempGuid && tempGuid != Guid.Empty)
            {
                _cplusIpc.DeleteTemporaryProfileByUniqueId(tempGuid, ignoreIntegrationToggle: true);
                reverted++;
            }
            if (!state.UsesDirectFallback && state.Mode == CustomizePlusAssignmentMode.Profile)
            {
                _cplusIpc.DeleteTemporaryProfileOnCharacter(state.ObjectIndex, ignoreIntegrationToggle: true);
                if (state.TempIpcGuid is null || state.TempIpcGuid == Guid.Empty)
                    reverted++;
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
        if (_directFallbackByDrawObj.Count > 0)
        {
            _directFallbackByDrawObj.Clear();
            PublishDirectFallbackSnapshot();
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
                _directFallbackByDrawObj.Remove(state.DrawObjectPtr);

            var obj = state.ObjectIndex < _objectTable.Length ? _objectTable[state.ObjectIndex] : null;
            if (obj is not null && obj.Address != nint.Zero && obj.EntityId == state.EntityId)
                redrawTargets.Add((state.ObjectIndex, obj.Address));

            _activeByObjectIndex.Remove(kv.Key);
            _evalCacheByIndex.Remove(kv.Key);
            reverted++;
        }

        if (reverted > 0)
        {
            PublishDirectFallbackSnapshot();
            _skeletonService.ClearCustomizePlusPoseCache();
            foreach (var target in redrawTargets)
                RequestActorRedraw?.Invoke(target.ObjectIndex, target.ActorAddr);
        }

        return reverted;
    }

    public void ApplyDirectFallbackForDrawObject(nint drawObjPtr)
    {
        if (drawObjPtr == nint.Zero || !_config.EnableCustomizePlusIntegration || !_config.EnableCustomizePlusGroupInjection)
            return;

        var snapshot = Volatile.Read(ref _directFallbackSnapshot);
        if (!snapshot.TryGetValue(drawObjPtr, out var boneMap) || boneMap.Count == 0)
            return;

        var drawObj = (DrawObject*)drawObjPtr;
        if (drawObj != null && drawObj->GetObjectType() == ObjectType.CharacterBase)
            _skeletonService.ApplyCustomizePlusTransformsToCharacterBase((CharacterBase*)drawObj, boneMap);
    }

    public void ProcessFrameworkUpdate()
    {
        if (!_config.EnableCustomizePlusIntegration || !_config.EnableCustomizePlusGroupInjection)
        {
            if (_activeByObjectIndex.Count > 0 || _directFallbackByDrawObj.Count > 0)
                RevertAllTemporaryProfiles(redrawDirectFallbackActors: true);
            _evalCacheByIndex.Clear();
            return;
        }

        // Poll / flush Customize+ live updates automatically so bone edits, renames, toggles follow live
        var watchedIds = _activeByObjectIndex.Values
            .Where(s => s.TargetProfileId is { } pid && pid != Guid.Empty)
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
            if (_activeByObjectIndex.Count > 0 || _directFallbackByDrawObj.Count > 0)
                RevertAllTemporaryProfiles();
            _evalCacheByIndex.Clear();
            return;
        }

        var seenIndices = new HashSet<ushort>();
        var seenDrawObjs = new HashSet<nint>();
        var directChanged = false;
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

            ResolvedCustomizePlusAssignment resolved;
            bool isUntargetable;
            if (_evalCacheByIndex.TryGetValue(objIndex, out var cachedEval) &&
                !resyncRequested &&
                cachedEval.EntityId == obj.EntityId &&
                cachedEval.DrawObjPtr == drawObjPtr &&
                cachedEval.ProfilesRevision == profilesRev &&
                cachedEval.LocalAssignRev == localAssignRev &&
                now - cachedEval.LastEvalTick < 3000)
            {
                resolved = cachedEval.Resolved;
                isUntargetable = cachedEval.IsUntargetable;
            }
            else
            {
                var classified = RaceGenderCatalog.ClassifyLiveActor(obj, _dataManager);
                resolved = ResolveAssignmentForActor(classified);
                isUntargetable = classified.IsUntargetable;
                _evalCacheByIndex[objIndex] = new CachedActorResolution
                {
                    EntityId = obj.EntityId,
                    DrawObjPtr = drawObjPtr,
                    ProfilesRevision = profilesRev,
                    LocalAssignRev = localAssignRev,
                    LastEvalTick = now,
                    Resolved = resolved,
                    IsUntargetable = isUntargetable,
                };
            }

            if (resolved.Mode == CustomizePlusAssignmentMode.Unassigned)
            {
                if (_activeByObjectIndex.ContainsKey(objIndex))
                    directChanged |= ClearObjectInjectionIfNeeded(objIndex);
                continue;
            }

            if (resolved.Mode == CustomizePlusAssignmentMode.Disable)
            {
                if (_activeByObjectIndex.TryGetValue(objIndex, out var prevDis) &&
                    prevDis.EntityId == obj.EntityId &&
                    prevDis.DrawObjectPtr == drawObjPtr &&
                    prevDis.Mode == CustomizePlusAssignmentMode.Disable)
                {
                    continue;
                }

                directChanged |= ClearObjectInjectionIfNeeded(objIndex);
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
                    directChanged |= ClearObjectInjectionIfNeeded(objIndex);
                continue;
            }

            var contentRev = _cplusIpc.GetProfileContentRevision(targetPid);

            if (_activeByObjectIndex.TryGetValue(objIndex, out var existing) &&
                existing.EntityId == obj.EntityId &&
                existing.DrawObjectPtr == drawObjPtr &&
                existing.Mode == CustomizePlusAssignmentMode.Profile &&
                existing.TargetProfileId == targetPid &&
                existing.ProfileContentRevision == contentRev)
            {
                // Throttle IPC drift checks to 3000ms and only invalidate on genuine replacement/removal (code 0 mismatch or code 2 NotFound),
                // avoiding delete+reinject loops when Customize+ returns ErrorCode.InvalidCharacter (1).
                var ipcStillHolding = true;
                if (!existing.UsesDirectFallback &&
                    _cplusIpc.IsAvailable &&
                    (resyncRequested || now - existing.LastIpcVerifyTick >= 3000))
                {
                    existing.LastIpcVerifyTick = now;
                    var (activeCode, activeOnObj) = _cplusIpc.GetActiveProfileIdWithCode(objIndex);
                    if (existing.TempIpcGuid is { } tg && tg != Guid.Empty &&
                        ((activeCode == 0 && activeOnObj != tg) || activeCode == 2))
                    {
                        ipcStillHolding = false;
                    }
                }

                if (ipcStillHolding)
                {
                    if (existing.UsesDirectFallback &&
                        (_config.CustomizePlusInjectUntargetableFallback || isUntargetable) &&
                        GetOrParseProfileBoneMap(targetPid) is { Count: > 0 } liveBoneMap)
                    {
                        if (!_directFallbackByDrawObj.TryGetValue(drawObjPtr, out var curMap) || !ReferenceEquals(curMap, liveBoneMap))
                        {
                            _directFallbackByDrawObj[drawObjPtr] = liveBoneMap;
                            directChanged = true;
                        }
                        seenDrawObjs.Add(drawObjPtr);
                    }
                    continue;
                }
            }

            directChanged |= ClearObjectInjectionIfNeeded(objIndex);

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
                var (code, ipcTempGuid) = _cplusIpc.SetTemporaryProfileOnCharacter(objIndex, json);
                if (code == 0 && ipcTempGuid is { } validGuid && validGuid != Guid.Empty)
                {
                    tempId = validGuid;
                }
                else
                {
                    // Customize+ rejects untargetables, mounts, fashion accessories, minions, and event/cutscene models as "Invalid" (ErrorCode 1)
                    useDirectFallback = _config.CustomizePlusInjectUntargetableFallback || isUntargetable;
                }
            }
            else if (_config.CustomizePlusInjectUntargetableFallback || isUntargetable)
            {
                useDirectFallback = true;
            }

            if (useDirectFallback)
            {
                var boneMap = GetOrParseProfileBoneMap(targetPid);
                if (boneMap is { Count: > 0 })
                {
                    if (!_directFallbackByDrawObj.TryGetValue(drawObjPtr, out var curMap) || !ReferenceEquals(curMap, boneMap))
                    {
                        _directFallbackByDrawObj[drawObjPtr] = boneMap;
                        directChanged = true;
                    }
                    seenDrawObjs.Add(drawObjPtr);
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
                    LastIpcVerifyTick = now,
                };
            }
        }

        // Clean up actors that disappeared from the object table
        foreach (var staleIdx in _activeByObjectIndex.Keys.Where(idx => !seenIndices.Contains(idx)).ToList())
            directChanged |= ClearObjectInjectionIfNeeded(staleIdx);

        foreach (var staleEval in _evalCacheByIndex.Keys.Where(idx => !seenIndices.Contains(idx)).ToList())
            _evalCacheByIndex.Remove(staleEval);

        foreach (var staleDraw in _directFallbackByDrawObj.Keys.Where(d => !seenDrawObjs.Contains(d)).ToList())
        {
            _directFallbackByDrawObj.Remove(staleDraw);
            directChanged = true;
        }

        if (directChanged)
            PublishDirectFallbackSnapshot();
    }

    private bool ClearObjectInjectionIfNeeded(ushort objIndex)
    {
        if (!_activeByObjectIndex.TryGetValue(objIndex, out var prev))
            return false;

        var directRemoved = prev.DrawObjectPtr != nint.Zero && _directFallbackByDrawObj.Remove(prev.DrawObjectPtr);

        if (prev.TempIpcGuid is { } g && g != Guid.Empty)
            _cplusIpc.DeleteTemporaryProfileByUniqueId(g);
        if (!prev.UsesDirectFallback && prev.Mode == CustomizePlusAssignmentMode.Profile)
            _cplusIpc.DeleteTemporaryProfileOnCharacter(objIndex);

        _activeByObjectIndex.Remove(objIndex);
        return directRemoved;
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

    private IReadOnlyDictionary<string, CustomizePlusBoneTransform>? GetOrParseProfileBoneMap(Guid profileId)
    {
        if (_parsedBoneMapCache.TryGetValue(profileId, out var cached))
            return cached;

        var json = _cplusIpc.GetProfileCharacterJson(profileId);
        if (string.IsNullOrWhiteSpace(json))
            return null;

        var map = new Dictionary<string, CustomizePlusBoneTransform>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var obj = JObject.Parse(json);
            if (obj["Bones"] is JObject bonesObj)
            {
                foreach (var prop in bonesObj.Properties())
                {
                    if (prop.Value is not JObject bv)
                        continue;

                    var t = ReadVec3(bv["Translation"], Vector3.Zero);
                    var r = ReadVec3(bv["Rotation"], Vector3.Zero);
                    var s = ReadVec3(bv["Scaling"], Vector3.One);
                    var cs = ReadVec3(bv["ChildScaling"], Vector3.One);

                    if (t == Vector3.Zero &&
                        r == Vector3.Zero &&
                        Vector3.DistanceSquared(s, Vector3.One) < 0.00001f &&
                        Vector3.DistanceSquared(cs, Vector3.One) < 0.00001f)
                    {
                        continue;
                    }

                    map[prop.Name] = new CustomizePlusBoneTransform(t, r, s, cs);
                }
            }
        }
        catch (Exception ex)
        {
            _log.Debug($"Failed parsing Customize+ bone map {profileId}: {ex.Message}");
        }

        _parsedBoneMapCache[profileId] = map;
        return map;
    }

    private static Vector3 ReadVec3(JToken? tok, Vector3 fallback)
    {
        if (tok is not JObject obj)
            return fallback;
        return new Vector3(
            obj["X"]?.Value<float>() ?? fallback.X,
            obj["Y"]?.Value<float>() ?? fallback.Y,
            obj["Z"]?.Value<float>() ?? fallback.Z);
    }

    public void Dispose()
    {
        _cplusIpc.LiveProfilesChanged -= OnLiveProfilesChanged;
        RevertAllTemporaryProfiles();
        _evalCacheByIndex.Clear();
        _parsedBoneMapCache.Clear();
    }
}
