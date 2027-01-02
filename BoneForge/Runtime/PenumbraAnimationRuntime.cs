using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using BoneForge.Api;
using BoneForge.Externals;
using BoneForge.Models;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Graphics.Animation;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;
using FFXIVClientStructs.Havok.Animation.Animation;
using FFXIVClientStructs.Havok.Animation.Playback.Control.Default;
using FFXIVClientStructs.Havok.Animation.Rig;
using FFXIVClientStructs.Havok.Common.Base.Math.Quaternion;
using FFXIVClientStructs.Havok.Common.Base.Math.Vector;
using Lumina.Excel.Sheets;
using CSClientObjectManager = FFXIVClientStructs.FFXIV.Client.Game.Object.ClientObjectManager;
using CSGameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;
using CSGameObjectManager = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObjectManager;

namespace BoneForge.Runtime;

public sealed class PenumbraAnimationRuntime : IDisposable
{
    private sealed record ConvertedActorMeta(
        nint ActorAddress,
        int ObjectIndex,
        uint NativeModelCharaId,
        uint NativeModelId,
        string NativeFolder,
        string NativeCode,
        bool TranslateNativeMotionsToHuman = true,
        bool CheckBodySkeletonRemap = false);

    [UnmanagedFunctionPointer(CallingConvention.ThisCall)]
    private unsafe delegate byte* ResolvePapPathDelegate(
        CharacterBase* charaBase,
        byte* pathBuffer,
        nuint pathBufferSize,
        uint unkAnimationIndex,
        byte* animationName);

    [UnmanagedFunctionPointer(CallingConvention.ThisCall)]
    private unsafe delegate byte* ResolveTmbPathDelegate(
        CharacterBase* charaBase,
        byte* pathBuffer,
        nuint pathBufferSize,
        byte* timelineName);

    [UnmanagedFunctionPointer(CallingConvention.ThisCall)]
    private unsafe delegate void CreateAnimationControlDelegate(
        AnimationController* controller,
        hkaAnimationBinding* animationBinding,
        byte startEasedIn,
        short maxCycles);

    [UnmanagedFunctionPointer(CallingConvention.ThisCall)]
    private unsafe delegate void FinishAnimationDelegate(
        Skeleton* skeleton,
        float deltaTime);

    [UnmanagedFunctionPointer(CallingConvention.ThisCall)]
    private unsafe delegate void RenderManagerRenderDelegate(
        FFXIVClientStructs.FFXIV.Client.Graphics.Render.Manager* manager);

    [UnmanagedFunctionPointer(CallingConvention.ThisCall)]
    private unsafe delegate void CharacterBaseDestroyDelegate(
        CharacterBase* charaBase);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nint CustomizeRenderDelegate(nint a1, nint a2, nint a3, int a4);

    private const string CustomizePlusRenderHookAddress =
        "E8 ?? ?? ?? ?? 48 81 C3 ?? ?? ?? ?? BF ?? ?? ?? ?? 33 ED";

    private sealed class SklbSkeletonSnapshot
    {
        public required string Code { get; init; }
        public required string[] BoneNames { get; init; }
        public required short[] ParentIndices { get; init; }
        public required Vector3[] RefTranslations { get; init; }
        public required Quaternion[] RefRotations { get; init; }
        public required Vector3[] RefScales { get; init; }
        public required Quaternion[] RefModelRotations { get; init; }
        public required Vector3[] RefHeadPositions { get; init; }
        public required Quaternion[] RefHeadRotations { get; init; }
        public required Dictionary<string, int> IndexByName { get; init; }
        public int HaraIndex { get; init; } = -1;
        public int KaoIndex { get; init; } = -1;
    }

    private sealed class WeightedFaceFoldMap
    {
        public required int[] FoldTargetIndex { get; init; }
        public required bool[] IsWeightedFacial { get; init; }
        public required bool[] IsChildOfTarget { get; init; }
        public bool HasAnyFoldableBone { get; init; }
    }

    private static readonly Regex HumanPrefixRegex =
        new(@"chara/human/c\d{4}/", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex AnimSlotRegex =
        new(@"/animation/[a-z]\d{4}/", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BtFolderRegex =
        new(@"/bt_[^/]+/", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SklbCodeRegex =
        new(@"([cdm]\d{4})([bfhwte]\d{4})", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SklbRootCodeRegex =
        new(@"([cdm]\d{4})", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly Configuration _config;
    private readonly IDataManager _dataManager;
    private readonly IObjectTable _objectTable;
    private readonly ICondition _condition;
    private readonly ISigScanner _sigScanner;
    private readonly IGameInteropProvider _gameInterop;
    private readonly IPluginLog _log;
    private readonly PenumbraGlamourerIpc _ipc;

    private readonly Dictionary<nint, (nint ActorAddress, PenumbraGlamourerIpc.CompiledGlamourerOverride Compiled, ConvertedActorMeta? NativeMeta, long CreatedTick)> _pendingCreatedActors = [];
    private readonly Dictionary<nint, ConvertedActorMeta> _convertedActorsByDrawObj = [];
    private readonly object _runtimeLock = new();
    private readonly HashSet<nint> _dyingDrawObjs = [];
    private volatile int _convertedActorCount;
    private readonly Dictionary<nint, long> _lastAutoApplyAttemptByAddress = [];

    private Hook<ResolvePapPathDelegate>? _resolvePapHook;
    private Hook<ResolveTmbPathDelegate>? _resolveTmbHook;
    private Hook<CreateAnimationControlDelegate>? _createAnimControlHook;
    private Hook<FinishAnimationDelegate>? _finishAnimHook;
    private Hook<CustomizeRenderDelegate>? _customizeRenderHook;
    private Hook<RenderManagerRenderDelegate>? _renderManagerRenderHook;
    private Hook<CharacterBaseDestroyDelegate>? _characterBaseDestroyHook;
    private readonly Dictionary<string, string?> _papRouteCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string?> _tmbRouteCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<string>?> _papClipsCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SklbSkeletonSnapshot> _sklbSnapshotCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<nint, SklbSkeletonSnapshot> _targetSnapshotCache = [];
    private readonly Dictionary<(SklbSkeletonSnapshot Src, nint TgtPtr), bool> _retargetNeededCache = [];
    private readonly Dictionary<nint, (nint AnimPtr, string PapPath)> _papPathByBindingPtr = [];
    private readonly Dictionary<string, nint> _papPathToDrawObj = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<nint, (short[] OriginalIndices, nint AppliedSkeletonPtr, nint AnimationPtr, string FaceSig)> _remappedBindings = [];
    private readonly Dictionary<string, HashSet<string>?> _weightedBonesByMdlKey = new(StringComparer.Ordinal);
    private readonly Dictionary<nint, string> _weightedFaceBonesSigByDrawObj = [];
    private readonly Dictionary<(nint TgtSkelPtr, string FaceSig), WeightedFaceFoldMap?> _weightedFaceFoldMapCache = [];
    private readonly Dictionary<nint, string> _scratchCtrlToPapPath = [];
    private bool[] _scratchCrossDriven = [];
    private bool[] _scratchFaceCrossDriven = [];
    private int[] _scratchFaceMappedSrcIdx = [];
    private float[] _scratchFaceBoneBestWeight = [];
    private SklbSkeletonSnapshot?[] _scratchFaceBoneSnap = [];
    private int[] _scratchFaceBoneSrcIdx = [];
    private Vector3[] _scratchFoldTransSum = [];
    private Quaternion[] _scratchFoldRotSum = [];
    private int[] _scratchFoldCount = [];
    private Vector3[] _scratchFoldChildTransSum = [];
    private Quaternion[] _scratchFoldChildRotSum = [];
    private int[] _scratchFoldChildCount = [];
    private int[] _scratchMappedSrcIdx = [];
    private Quaternion[] _scratchSrcAnimLocal = [];
    private Quaternion[] _scratchSrcAnimModel = [];
    private byte[] _scratchSrcState = [];
    private Quaternion[] _scratchTgtSampledLocal = [];
    private Quaternion[] _scratchTgtAnimModel = [];
    private byte[] _scratchTgtState = [];

    private readonly List<(nint ActorAddr, long Tick)> _activeCreatingActors = [];
    private long _lastGlamourerScanTick;
    private bool _hooksSubscribed;
    private bool _wasCutsceneActive;

    public System.Action? BeforeRender;
    public System.Action? AfterRender;
    public Action<nint>? OnCharacterBaseDestroyed;
    public Action<nint, nint>? OnCharacterBaseCreated;

    public bool IsActorDrawBusy(nint actorAddress)
    {
        if (actorAddress == nint.Zero)
            return false;

        lock (_runtimeLock)
        {
            if (!_pendingCreatedActors.TryGetValue(actorAddress, out var pending))
                return false;

            if (Environment.TickCount64 - pending.CreatedTick < 2000)
                return true;

            _pendingCreatedActors.Remove(actorAddress);
            return false;
        }
    }

    public PenumbraAnimationRuntime(
        Configuration config,
        IDataManager dataManager,
        IObjectTable objectTable,
        ICondition condition,
        ISigScanner sigScanner,
        IGameInteropProvider gameInterop,
        IPluginLog log,
        PenumbraGlamourerIpc ipc)
    {
        _config = config;
        _dataManager = dataManager;
        _objectTable = objectTable;
        _condition = condition;
        _sigScanner = sigScanner;
        _gameInterop = gameInterop;
        _log = log;
        _ipc = ipc;

        _ipc.AvailabilityRefreshed += OnAvailabilityRefreshed;
        _ipc.GlamourerProfileCacheInvalidated += OnGlamourerProfileCacheInvalidated;
        _ipc.SyncRuntimeActorOnDesignApplied = SyncRuntimeActorOnDesignApplied;
        _ipc.RevertRuntimeActor = RevertRuntimeActor;
        _ipc.GetRuntimeAfflictedActors = GetRuntimeAfflictedActors;
        _ipc.RestoreRuntimeBindings = UnloadAnimationRoutingInternal;

        TrySubscribePenumbraHooks();
        TryEnsureHumanPathHooksFromObjectTable();
        TryEnsureCreateAnimControlHook();
        TryEnsureFinishAnimationHook();
        TryEnsureRenderHooks();
    }

    private void OnAvailabilityRefreshed()
    {
        TrySubscribePenumbraHooks();
        TryEnsureHumanPathHooksFromObjectTable();
    }

    private void OnGlamourerProfileCacheInvalidated()
    {
        lock (_runtimeLock)
        {
            _papRouteCache.Clear();
            _tmbRouteCache.Clear();
            _papClipsCache.Clear();
            _papPathToDrawObj.Clear();
        }
    }

    private unsafe IReadOnlyList<(int ObjectIndex, nint ActorAddress, nint DrawObjPtr)> GetRuntimeAfflictedActors()
    {
        if (_convertedActorCount == 0)
            return [];

        var candidates = new List<(int ObjectIndex, nint ActorAddress, nint DrawObjPtr)>();
        foreach (var obj in _objectTable)
        {
            if (obj is null || obj.Address == nint.Zero)
                continue;

            var csObj = (CSGameObject*)obj.Address;
            var drawPtr = csObj != null ? (nint)csObj->DrawObject : nint.Zero;
            if (drawPtr != nint.Zero)
                candidates.Add((obj.ObjectIndex, obj.Address, drawPtr));
        }

        if (candidates.Count == 0)
            return [];

        var list = new List<(int, nint, nint)>();
        lock (_runtimeLock)
        {
            for (var i = 0; i < candidates.Count; i++)
            {
                var c = candidates[i];
                if (_convertedActorsByDrawObj.ContainsKey(c.DrawObjPtr))
                    list.Add(c);
            }
        }
        return list;
    }

    private void UnloadAnimationRoutingInternal()
    {
        lock (_runtimeLock)
        {
            _papRouteCache.Clear();
            _tmbRouteCache.Clear();
            _papClipsCache.Clear();
            _papPathToDrawObj.Clear();
            _weightedFaceBonesSigByDrawObj.Clear();
            RestoreAllRemappedBindingsLocked();
        }
    }

    private unsafe bool SyncRuntimeActorOnDesignApplied(
        nint drawObjPtr,
        int objectIndex,
        GlamourerNpcProfile profile,
        uint effectiveModelCharaId)
    {
        if (drawObjPtr == nint.Zero)
            return false;

        lock (_runtimeLock)
        {
            if (_dyingDrawObjs.Contains(drawObjPtr))
                return false;

            var wantBodyCheck = PenumbraGlamourerIpc.HasEffectiveDatapathSwaps(profile) || profile.CustomModFileOverrides.Count > 0;
            if (_convertedActorsByDrawObj.TryGetValue(drawObjPtr, out var existingMeta))
            {
                if (existingMeta.TranslateNativeMotionsToHuman != profile.TranslateNativeMotionsToHuman ||
                    existingMeta.CheckBodySkeletonRemap != (wantBodyCheck || !string.IsNullOrEmpty(existingMeta.NativeCode)))
                {
                    _convertedActorsByDrawObj[drawObjPtr] = existingMeta with
                    {
                        TranslateNativeMotionsToHuman = profile.TranslateNativeMotionsToHuman,
                        CheckBodySkeletonRemap = wantBodyCheck || !string.IsNullOrEmpty(existingMeta.NativeCode),
                    };
                    _papRouteCache.Clear();
                    _tmbRouteCache.Clear();
                    return true;
                }

                return false;
            }
        }

        if (HasNativeAssetOrModelId(profile, effectiveModelCharaId))
            return true;

        var obj = objectIndex >= 0 && objectIndex < _objectTable.Length ? _objectTable[objectIndex] : null;
        var actorAddress = obj?.Address ?? nint.Zero;
        var cb = (CharacterBase*)drawObjPtr;
        if (cb != null && cb->GetModelType() == CharacterBase.ModelType.Human && actorAddress != nint.Zero)
        {
            TryEnsureHumanPathHooks((Human*)cb);
            TryEnsureCreateAnimControlHook();
            TryEnsureFinishAnimationHook();
            var faceOnlyMeta = new ConvertedActorMeta(
                actorAddress,
                objectIndex,
                0,
                0,
                string.Empty,
                string.Empty,
                TranslateNativeMotionsToHuman: false,
                CheckBodySkeletonRemap: PenumbraGlamourerIpc.HasEffectiveDatapathSwaps(profile) || profile.CustomModFileOverrides.Count > 0);

            PrewarmActorResources(cb, faceOnlyMeta);

            lock (_runtimeLock)
            {
                if (!_dyingDrawObjs.Contains(drawObjPtr))
                {
                    _convertedActorsByDrawObj[drawObjPtr] = faceOnlyMeta;
                    _convertedActorCount = _convertedActorsByDrawObj.Count;
                    SyncConvertedActorAnimationBindings(cb, faceOnlyMeta, allowIpcAndObjectTable: false);
                }
            }
        }

        return false;
    }

    private void RevertRuntimeActor(nint drawObjPtr)
    {
        lock (_runtimeLock)
        {
            if (drawObjPtr != nint.Zero)
            {
                _convertedActorsByDrawObj.Remove(drawObjPtr);
                _convertedActorCount = _convertedActorsByDrawObj.Count;
                _weightedFaceBonesSigByDrawObj.Remove(drawObjPtr);
            }

            if (_convertedActorsByDrawObj.Count == 0 && _remappedBindings.Count > 0)
                RestoreAllRemappedBindingsLocked();
        }
    }

    private void TrySubscribePenumbraHooks()
    {
        if (_hooksSubscribed)
            return;

        if (_ipc.TrySubscribeCharacterBaseHooks(OnCreatingCharacterBase, OnCreatedCharacterBase))
            _hooksSubscribed = true;
    }

    private bool DoesModelIdMatch(uint profileModelId, uint mc1, uint mc2, uint incomingModelId)
    {
        if (profileModelId == 0)
            return false;

        if (profileModelId == incomingModelId || profileModelId == mc1 || profileModelId == mc2)
            return true;

        var mcSheet = _dataManager.GetExcelSheet<ModelChara>();
        if (mcSheet is null)
            return false;

        foreach (var candidateId in new[] { incomingModelId, mc2, mc1 })
        {
            if (candidateId == 0)
                continue;
            if (mcSheet.TryGetRow(candidateId, out var row) && row.Model == profileModelId)
                return true;
        }

        return false;
    }

    private bool IsNativeHumanoidForm(uint incomingModelId, uint mc1, uint mc2, CharacterBase.ModelType? drawModelType = null)
    {
        var mcId = incomingModelId > 0 ? incomingModelId : (mc2 > 0 ? mc2 : mc1);
        if (mcId > 0)
        {
            var mcSheet = _dataManager.GetExcelSheet<ModelChara>();
            if (mcSheet is not null && mcSheet.TryGetRow(mcId, out var row))
                return row.Type is 1 or 2;
        }

        if (drawModelType is { } dmt)
            return dmt is CharacterBase.ModelType.Human or CharacterBase.ModelType.DemiHuman;

        return true;
    }

    private bool DoesActorMatchProfileScope(
        GlamourerNpcProfile profile,
        ObjectKind objKind,
        ushort objectIndex,
        uint mc1,
        uint mc2,
        uint incomingModelId,
        CharacterBase.ModelType? drawModelType = null)
    {
        if (objectIndex >= 200 && !profile.ApplyToCutsceneActors)
            return false;

        switch (objKind)
        {
            case ObjectKind.EventNpc:
            case ObjectKind.Retainer:
                if (!profile.ApplyToEventNpcs)
                    return false;
                break;
            case ObjectKind.BattleNpc:
                if (!profile.ApplyToBattleNpcs)
                    return false;
                break;
            case ObjectKind.Pc:
                if (!profile.ApplyToPlayers)
                    return false;
                break;
            case ObjectKind.Cutscene:
                if (!profile.ApplyToCutsceneActors)
                    return false;
                break;
        }

        if (profile.FormScope != GlamourerFormScope.AllForms)
        {
            var isHumanoid = IsNativeHumanoidForm(incomingModelId, mc1, mc2, drawModelType);
            if (profile.FormScope == GlamourerFormScope.HumanoidOnly && !isHumanoid)
                return false;
            if (profile.FormScope == GlamourerFormScope.NonHumanoidOnly && isHumanoid)
                return false;
        }

        return true;
    }

    private bool MatchesGlamourerProfile(
        GlamourerNpcProfile profile,
        string actorName,
        ObjectKind objKind,
        ushort objectIndex,
        uint mc1,
        uint mc2,
        uint incomingModelId,
        CharacterBase.ModelType? drawModelType = null)
    {
        if (!DoesActorMatchProfileScope(profile, objKind, objectIndex, mc1, mc2, incomingModelId, drawModelType))
            return false;

        if (DoesModelIdMatch(profile.ModelId, mc1, mc2, incomingModelId))
            return true;

        if (!string.IsNullOrWhiteSpace(profile.ActorNamePattern) &&
            !string.IsNullOrWhiteSpace(actorName) &&
            actorName.Contains(profile.ActorNamePattern, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private unsafe PenumbraGlamourerIpc.CompiledGlamourerOverride? FindActiveOverrideForCharacter(
        Character* chara,
        uint incomingModelId,
        uint mc1,
        uint mc2,
        string resolvedName,
        out uint matchedProfileModelId)
    {
        matchedProfileModelId = 0;
        var actorAddr = (nint)chara;
        var slotId = _ipc.ExtractSlotIdentity(chara);

        if (_ipc.IsActorSuppressed(actorAddr, slotId))
            return null;

        if (_ipc.TryGetManualOverride(actorAddr, slotId, out var manual))
        {
            matchedProfileModelId = manual.Profile.ModelId;
            return manual.Compiled;
        }

        // Inherit manual overrides onto cutscene clone actors via Penumbra's CutsceneParentIndex
        var objIdx = chara->GameObject.ObjectIndex;
        var objKind = (ObjectKind)(byte)chara->GameObject.ObjectKind;
        if (objIdx >= 200 && _ipc.IsPenumbraAvailable && _ipc.ManualOverridesByAddress.Count > 0)
        {
            try
            {
                var parentIdx = _ipc.GetCutsceneParentIndex(objIdx);
                if (parentIdx >= 0 && parentIdx < _objectTable.Length)
                {
                    var parentObj = _objectTable[parentIdx];
                    if (parentObj is not null && parentObj.Address != nint.Zero)
                    {
                        var parentSlotId = _ipc.ExtractSlotIdentity((Character*)parentObj.Address);
                        if (!_ipc.IsActorSuppressed(parentObj.Address, parentSlotId) &&
                            _ipc.TryGetManualOverride(parentObj.Address, parentSlotId, out var parentManual))
                        {
                            matchedProfileModelId = parentManual.Profile.ModelId;
                            return parentManual.Compiled;
                        }
                    }
                }
            }
            catch
            {
                // Ignore cutscene parent lookup errors
            }
        }

        if (_config.EnableNpcProfileAutoApply)
        {
            for (var i = 0; i < _config.GlamourerProfiles.Count; i++)
            {
                var p = _config.GlamourerProfiles[i];
                if (!p.AutoApply || !PenumbraGlamourerIpc.HasAnyProfileEffect(p))
                    continue;

                if (MatchesGlamourerProfile(p, resolvedName, objKind, objIdx, mc1, mc2, incomingModelId))
                {
                    matchedProfileModelId = p.ModelId;
                    return _ipc.GetOrCompileProfile(p);
                }
            }
        }

        return null;
    }

    private unsafe void OnCreatingCharacterBase(
        nint gameObjectPtr,
        Guid collectionId,
        nint modelIdPtr,
        nint customizePtr,
        nint equipDataPtr)
    {
        if (gameObjectPtr == nint.Zero || modelIdPtr == nint.Zero)
            return;

        try
        {
            TryEnsureHumanPathHooksFromObjectTable();

            var chara = (Character*)gameObjectPtr;
            var objIdx = chara->GameObject.ObjectIndex;
            if (objIdx < 200 && _ipc.HasActiveCutsceneTempMods && !IsCutsceneActive())
                _ipc.PruneCutsceneAndStaleTempMods(isCutsceneActive: false);

            var incomingModelId = *(uint*)modelIdPtr;
            var (actorName, mc1, mc2) = _ipc.ExtractActorIdentity(chara);

            var compiled = FindActiveOverrideForCharacter(chara, incomingModelId, mc1, mc2, actorName, out var matchedProfileModelId);
            if (compiled is null)
                return;

            var translateMotions = compiled.SourceProfile?.TranslateNativeMotionsToHuman ?? true;
            var nativeMeta = ResolveNativeActorMeta(
                chara,
                incomingModelId,
                mc1,
                mc2,
                matchedProfileModelId,
                translateMotions,
                compiled.SourceProfile);
            var isNativeNonHuman = incomingModelId != 0 || mc1 != 0 || mc2 != 0 || nativeMeta is not null;

            var canApplyMods = _config.EnableGlamourerIntegration &&
                               _config.EnablePenumbraTempMods &&
                               _config.EnableDesignModOverrides &&
                               compiled.Mods.Count > 0;
            var canApplyHumanConv = _config.EnableGlamourerIntegration && compiled.ApplyCustomization;
            var canApplyPenumbraSwaps = _config.EnablePenumbraTempMods && compiled.HasDatapathOrFileSwaps;

            if (!canApplyPenumbraSwaps && !canApplyHumanConv && !compiled.ApplyEquipment && !canApplyMods)
            {
                return;
            }

            var slotId = _ipc.ExtractSlotIdentity(chara);
            var customizationOverridesRace =
                compiled.ApplyCustomization &&
                compiled.TargetModelId == 0 &&
                (compiled.CustomizeApplyMasks[0] != 0 ||
                 compiled.CustomizeApplyMasks[1] != 0 ||
                 compiled.CustomizeApplyMasks[2] != 0 ||
                 compiled.CustomizeApplyMasks[4] != 0);
            var fromCutscene = objIdx >= 200 || IsCutsceneActive();

            // Human / Penumbra datapath swaps FIRST before CharacterBase is constructed
            if (compiled.SourceProfile is { } srcProfile)
            {
                var effectiveName = string.IsNullOrWhiteSpace(actorName) ? srcProfile.ProfileName : actorName;
                if (canApplyPenumbraSwaps || (canApplyHumanConv && isNativeNonHuman && string.IsNullOrWhiteSpace(srcProfile.DesignData)))
                {
                    var nativeCode = nativeMeta?.NativeCode ?? srcProfile.NativeAssetDataPath;
                    var designBaseCode = PenumbraGlamourerIpc.ResolveHumanBaseCodeFromCustomize(compiled.CustomizeBytes);
                    var activeSwaps = srcProfile.TranslateNativeMotionsToHuman ? null : srcProfile.ParentBoneDatapathSwaps;
                    _ipc.ApplyPenumbraHumanSkeletonSwapInternal(
                        objIdx,
                        effectiveName,
                        nativeCode,
                        srcProfile.NativeSkeletonPath,
                        srcProfile.TargetHumanBaseCode,
                        extraModFiles: srcProfile.CustomModFileOverrides,
                        parentBoneDatapathSwaps: activeSwaps,
                        customSkinTexPath: srcProfile.CustomSkinTexPath,
                        triggerRedraw: false,
                        overrideCollectionId: collectionId,
                        extraSourceHumanCodes: [designBaseCode],
                        customizationOverridesRace: customizationOverridesRace);
                }
                else
                {
                    _ipc.ClearPenumbraTempModForActor(objIdx, effectiveName);
                }
            }

            _ipc.ApplyDesignModsToCollection(collectionId, compiled, gameObjectPtr, slotId, fromCutscene);

            if (compiled.ApplyCustomization)
            {
                *(uint*)modelIdPtr = compiled.TargetModelId;

                if (customizePtr != nint.Zero && compiled.TargetModelId == 0)
                {
                    var dst = (byte*)customizePtr;
                    for (var i = 0; i < 26; i++)
                    {
                        var mask = compiled.CustomizeApplyMasks[i];
                        if (isNativeNonHuman)
                            dst[i] = compiled.CustomizeBytes[i];
                        else if (mask != 0)
                            dst[i] = (byte)((dst[i] & ~mask) | (compiled.CustomizeBytes[i] & mask));
                    }
                }
            }

            if (equipDataPtr != nint.Zero)
            {
                var equipArr = (EquipmentModelId*)equipDataPtr;
                if (compiled.ApplyEquipment)
                {
                    for (var s = 0; s < 10; s++)
                    {
                        if (isNativeNonHuman)
                        {
                            equipArr[s] = compiled.EquipmentApply[s]
                                ? new EquipmentModelId
                                {
                                    Id = compiled.Equipment[s].Id,
                                    Variant = compiled.Equipment[s].Variant,
                                    Stain0 = compiled.StainApply[s] ? compiled.Equipment[s].Stain0 : (byte)0,
                                    Stain1 = compiled.StainApply[s] ? compiled.Equipment[s].Stain1 : (byte)0,
                                }
                                : new EquipmentModelId { Id = 0, Variant = 0, Stain0 = 0, Stain1 = 0 };
                        }
                        else
                        {
                            if (compiled.EquipmentApply[s])
                            {
                                equipArr[s].Id = compiled.Equipment[s].Id;
                                equipArr[s].Variant = compiled.Equipment[s].Variant;
                            }
                            if (compiled.StainApply[s])
                            {
                                equipArr[s].Stain0 = compiled.Equipment[s].Stain0;
                                equipArr[s].Stain1 = compiled.Equipment[s].Stain1;
                            }
                        }
                    }
                }
                else if (isNativeNonHuman && compiled.TargetModelId == 0)
                {
                    for (var s = 0; s < 10; s++)
                        equipArr[s] = new EquipmentModelId { Id = 0, Variant = 0, Stain0 = 0, Stain1 = 0 };
                }
            }

            var nowTick = Environment.TickCount64;
            lock (_runtimeLock)
            {
                _pendingCreatedActors[gameObjectPtr] = (gameObjectPtr, compiled, nativeMeta, nowTick);
                _activeCreatingActors.RemoveAll(e => e.ActorAddr == gameObjectPtr || nowTick - e.Tick > 1500);
                _activeCreatingActors.Add((gameObjectPtr, nowTick));
            }
            _log.Debug($"BoneForge transformed CreatingCharacterBase for '{actorName}' (Model {incomingModelId} -> {compiled.TargetModelId}, Native={nativeMeta?.NativeCode ?? "Human"}).");
        }
        catch (Exception ex)
        {
            _log.Warning($"OnCreatingCharacterBase error: {ex.Message}");
        }
    }

    private unsafe void OnCreatedCharacterBase(nint gameObjectPtr, Guid collectionId, nint drawObjectPtr)
    {
        if (gameObjectPtr == nint.Zero)
            return;

        (nint ActorAddress, PenumbraGlamourerIpc.CompiledGlamourerOverride Compiled, ConvertedActorMeta? NativeMeta, long CreatedTick) pending;
        var hasPending = false;
        lock (_runtimeLock)
        {
            _activeCreatingActors.RemoveAll(e => e.ActorAddr == gameObjectPtr);
            if (drawObjectPtr != nint.Zero)
                _dyingDrawObjs.Remove(drawObjectPtr);

            hasPending = _pendingCreatedActors.Remove(gameObjectPtr, out pending);
        }

        if (!hasPending)
        {
            if (drawObjectPtr != nint.Zero)
                OnCharacterBaseCreated?.Invoke(gameObjectPtr, drawObjectPtr);
            return;
        }

        try
        {
            if (drawObjectPtr != nint.Zero)
            {
                var chara = (Character*)gameObjectPtr;
                var cb = (CharacterBase*)drawObjectPtr;
                var c = pending.Compiled;
                var slotId = _ipc.ExtractSlotIdentity(chara);

                if (cb->GetModelType() == CharacterBase.ModelType.Human)
                {
                    TryEnsureHumanPathHooks((Human*)cb);
                    TryEnsureCreateAnimControlHook();
                    TryEnsureFinishAnimationHook();

                    if (c.ApplyVisor)
                    {
                        cb->VisorToggled = c.VisorToggled;
                        cb->IsChangingVisor = true;
                    }

                    if (c.ApplyVieraEars)
                    {
                        cb->HideVieraEars = !c.ShowVieraEars;
                        cb->VieraEarsChanging = true;
                    }

                    if (((CSGameObject*)gameObjectPtr)->IsCharacter())
                    {
                        if (c.ApplyHat)
                            chara->DrawData.HideHeadgear(0, !c.ShowHat);

                        if (c.ApplyWeapon)
                            chara->DrawData.HideWeapons(!c.ShowWeapon);
                    }

                    var effectiveMeta = pending.NativeMeta is not null
                        ? pending.NativeMeta with { CheckBodySkeletonRemap = true }
                        : new ConvertedActorMeta(
                            pending.ActorAddress,
                            ((CSGameObject*)gameObjectPtr)->ObjectIndex,
                            0,
                            0,
                            string.Empty,
                            string.Empty,
                            TranslateNativeMotionsToHuman: false,
                            CheckBodySkeletonRemap: c.HasDatapathOrFileSwaps);

                    PrewarmActorResources(cb, effectiveMeta);

                    lock (_runtimeLock)
                    {
                        if (!_dyingDrawObjs.Contains(drawObjectPtr))
                        {
                            _convertedActorsByDrawObj[drawObjectPtr] = effectiveMeta;
                            _convertedActorCount = _convertedActorsByDrawObj.Count;
                            if (pending.NativeMeta is not null)
                            {
                                _papRouteCache.Clear();
                                _tmbRouteCache.Clear();
                            }
                            SyncConvertedActorAnimationBindings(cb, effectiveMeta, allowIpcAndObjectTable: false);
                        }
                    }
                }

                // For pure Human actors when Glamourer is active with equipment/customization changes,
                // let ProcessAutoGlamourerProfiles perform a clean state sync without forcing another redraw.
                var keepPendingGlamourerSync =
                    pending.NativeMeta is null &&
                    _config.EnableGlamourerIntegration &&
                    _ipc.IsGlamourerAvailable &&
                    (c.ApplyEquipment || c.ApplyCustomization);

                if (keepPendingGlamourerSync)
                    _ipc.AppliedGlamourerByAddress.Remove(pending.ActorAddress);
                else
                    _ipc.AppliedGlamourerByAddress[pending.ActorAddress] = (drawObjectPtr, c.Signature, slotId);
            }
        }
        catch (Exception ex)
        {
            _log.Debug($"OnCreatedCharacterBase post-apply warning: {ex.Message}");
        }

        if (drawObjectPtr != nint.Zero)
            OnCharacterBaseCreated?.Invoke(gameObjectPtr, drawObjectPtr);
    }

    private bool IsCutsceneActive() =>
        _condition[ConditionFlag.OccupiedInCutSceneEvent] ||
        _condition[ConditionFlag.WatchingCutscene] ||
        _condition[ConditionFlag.WatchingCutscene78];

    public unsafe void ProcessAutoGlamourerProfiles(IObjectTable objectTable, Configuration config)
    {
        var now = Environment.TickCount64;
        lock (_runtimeLock)
        {
            if (_activeCreatingActors.Count > 0)
                _activeCreatingActors.RemoveAll(e => now - e.Tick > 1500);

            if (_pendingCreatedActors.Count > 0)
            {
                foreach (var kv in _pendingCreatedActors.Where(p => now - p.Value.CreatedTick > 2500).Select(p => p.Key).ToList())
                    _pendingCreatedActors.Remove(kv);
            }
        }

        if (_resolvePapHook is null || _resolveTmbHook is null)
            TryEnsureHumanPathHooksFromObjectTable();

        ProcessConvertedActorAnimations();

        if (!_ipc.IsGlamourerAvailable && !_ipc.IsPenumbraAvailable)
            return;

        // Immediately clear cutscene-originated temp mods the moment cutscene ends so overworld actors
        // spawning on cutscene exit never inherit stale cutscene skeleton/mod swaps.
        var isCutsceneNow = IsCutsceneActive();
        if ((_wasCutsceneActive && !isCutsceneNow) || (!isCutsceneNow && _ipc.HasActiveCutsceneTempMods))
        {
            _ipc.PruneCutsceneAndStaleTempMods(isCutsceneActive: false);
            _ipc.ForceGlamourerScan = true;
        }
        _wasCutsceneActive = isCutsceneNow;

        _ipc.SyncLinkedGlamourerDesigns(config, now);

        if (!_ipc.ForceGlamourerScan && now - _lastGlamourerScanTick < 350)
            return;

        _lastGlamourerScanTick = now;
        _ipc.ForceGlamourerScan = false;

        if (config.GlamourerProfiles.Count == 0 && _ipc.ManualOverridesByAddress.Count == 0 && !_ipc.HasAnyTempModsOrSettings)
            return;

        var activeProfiles = config.EnableNpcProfileAutoApply
            ? config.GlamourerProfiles.Where(p => p.AutoApply && PenumbraGlamourerIpc.HasAnyProfileEffect(p)).ToList()
            : [];
        if (activeProfiles.Count == 0 && _ipc.ManualOverridesByAddress.Count == 0 && !_ipc.HasAnyTempModsOrSettings)
            return;

        if (_ipc.AppliedGlamourerByAddress.Count > 512)
            _ipc.AppliedGlamourerByAddress.Clear();
        if (_ipc.LastRedrawTickByAddress.Count > 512)
            _ipc.LastRedrawTickByAddress.Clear();
        if (_lastAutoApplyAttemptByAddress.Count > 512)
            _lastAutoApplyAttemptByAddress.Clear();

        var activeTempModTagsThisScan = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var activeSettingsCollsThisScan = new HashSet<Guid>();

        foreach (var obj in objectTable)
        {
            if (obj is null || obj.Address == nint.Zero)
                continue;

            var actorAddr = obj.Address;
            var csObj = (CSGameObject*)actorAddr;
            var chara = (Character*)actorAddr;
            var slotId = _ipc.ExtractSlotIdentity(chara);
            if (_ipc.IsActorSuppressed(actorAddr, slotId))
                continue;

            var (actorName, mc1, mc2) = _ipc.ExtractActorIdentity(chara);
            var effMc = mc2 > 0 ? mc2 : mc1;
            var drawObj = csObj->DrawObject;
            var drawPtr = (nint)drawObj;
            var drawModelType = drawObj != null && drawObj->GetObjectType() == ObjectType.CharacterBase
                ? ((CharacterBase*)drawObj)->GetModelType()
                : (CharacterBase.ModelType?)null;

            GlamourerNpcProfile? matched = null;
            if (_ipc.TryGetManualOverride(actorAddr, slotId, out var manual))
            {
                matched = manual.Profile;
            }
            else
            {
                for (var i = 0; i < activeProfiles.Count; i++)
                {
                    if (MatchesGlamourerProfile(activeProfiles[i], actorName, obj.ObjectKind, (ushort)obj.ObjectIndex, mc1, mc2, 0, drawModelType))
                    {
                        matched = activeProfiles[i];
                        break;
                    }
                }
            }

            if (matched is not null)
            {
                var hasSwapsForKeep = config.EnablePenumbraTempMods &&
                                      (PenumbraGlamourerIpc.HasEffectiveDatapathSwaps(matched) ||
                                       matched.CustomModFileOverrides.Count > 0 ||
                                       !string.IsNullOrWhiteSpace(matched.CustomSkinTexPath) ||
                                       ((effMc != 0 || (drawModelType != null && drawModelType != CharacterBase.ModelType.Human)) &&
                                        string.IsNullOrWhiteSpace(matched.DesignData)));
                if (hasSwapsForKeep)
                {
                    var keepName = string.IsNullOrWhiteSpace(actorName) ? $"Model#{effMc}" : actorName;
                    activeTempModTagsThisScan.Add(keepName);
                    if (!string.IsNullOrWhiteSpace(actorName))
                        activeTempModTagsThisScan.Add(actorName);
                    activeTempModTagsThisScan.Add($"Obj_{obj.ObjectIndex}");
                }

                if (config.EnableDesignModOverrides && _ipc.IsPenumbraAvailable)
                {
                    var (cId, _) = _ipc.ResolveEffectiveCollection(obj.ObjectIndex, drawPtr);
                    if (cId != Guid.Empty)
                    {
                        var comp = _ipc.GetOrCompileProfile(matched);
                        if (comp is not null && comp.Mods.Count > 0)
                            activeSettingsCollsThisScan.Add(cId);
                    }
                }
            }

            bool isDrawPending;
            lock (_runtimeLock)
            {
                isDrawPending = _pendingCreatedActors.ContainsKey(actorAddr);
            }
            if (isDrawPending || drawPtr == nint.Zero)
                continue;

            if (matched is null)
            {
                _ipc.AppliedGlamourerByAddress.Remove(actorAddr);
                continue;
            }

            var signature = _ipc.BuildProfileSignature(matched);
            var currentModelType = drawModelType ?? 0;
            var isNativeNonHuman = effMc != 0 || (currentModelType != 0 && currentModelType != CharacterBase.ModelType.Human);
            var hasBodyCheck = PenumbraGlamourerIpc.HasEffectiveDatapathSwaps(matched) || matched.CustomModFileOverrides.Count > 0;

            var hasPendingSyncRedraw = _ipc.PendingSyncRedrawProfileIds.Contains(matched.Id) && config.AutoRedrawOnDesignSync;
            if (!hasPendingSyncRedraw &&
                _ipc.TryGetAppliedGlamourer(actorAddr, slotId, out var prev) &&
                prev.DrawObjPtr == drawPtr &&
                prev.Signature == signature)
            {
                if (!isNativeNonHuman && currentModelType == CharacterBase.ModelType.Human)
                {
                    bool needsRegister;
                    lock (_runtimeLock)
                    {
                        needsRegister = !_dyingDrawObjs.Contains(drawPtr) && !_convertedActorsByDrawObj.ContainsKey(drawPtr);
                    }

                    if (needsRegister)
                    {
                        var cb = (CharacterBase*)drawObj;
                        TryEnsureHumanPathHooks((Human*)cb);
                        TryEnsureCreateAnimControlHook();
                        TryEnsureFinishAnimationHook();
                        var faceOnlyMeta = new ConvertedActorMeta(
                            actorAddr,
                            obj.ObjectIndex,
                            0,
                            0,
                            string.Empty,
                            string.Empty,
                            TranslateNativeMotionsToHuman: false,
                            CheckBodySkeletonRemap: hasBodyCheck);

                        PrewarmActorResources(cb, faceOnlyMeta);

                        lock (_runtimeLock)
                        {
                            if (!_dyingDrawObjs.Contains(drawPtr) && !_convertedActorsByDrawObj.ContainsKey(drawPtr))
                            {
                                _convertedActorsByDrawObj[drawPtr] = faceOnlyMeta;
                                _convertedActorCount = _convertedActorsByDrawObj.Count;
                                SyncConvertedActorAnimationBindings(cb, faceOnlyMeta, allowIpcAndObjectTable: false);
                            }
                        }
                    }
                }

                continue;
            }

            var forceRedraw = _ipc.PendingSyncRedrawProfileIds.Remove(matched.Id) && config.AutoRedrawOnDesignSync;
            var hasPenumbraSwaps = config.EnablePenumbraTempMods &&
                                   _ipc.IsPenumbraAvailable &&
                                   (PenumbraGlamourerIpc.HasEffectiveDatapathSwaps(matched) ||
                                    matched.CustomModFileOverrides.Count > 0 ||
                                    !string.IsNullOrWhiteSpace(matched.CustomSkinTexPath));
            var canApplyGlamourer = config.EnableGlamourerIntegration && (_ipc.IsGlamourerAvailable || _ipc.IsPenumbraAvailable);

            if (!canApplyGlamourer && !hasPenumbraSwaps)
                continue;

            if (isNativeNonHuman)
            {
                if (!config.EnableGlamourerIntegration && !hasPenumbraSwaps)
                    continue;

                if (!forceRedraw && _lastAutoApplyAttemptByAddress.TryGetValue(actorAddr, out var lastAttempt) && now - lastAttempt < 1500)
                    continue;

                var (ok, _) = _ipc.ApplyGlamourerDesignToNpc(
                    obj.ObjectIndex,
                    string.IsNullOrWhiteSpace(actorName) ? $"Model#{effMc}" : actorName,
                    matched,
                    forceRedraw,
                    registerAsManualOverride: false);
                if (ok)
                    _lastAutoApplyAttemptByAddress[actorAddr] = now;
            }
            else if ((config.EnableGlamourerIntegration && _ipc.IsGlamourerAvailable) || hasPenumbraSwaps)
            {
                if (!forceRedraw && _lastAutoApplyAttemptByAddress.TryGetValue(actorAddr, out var lastAttempt) && now - lastAttempt < 1500)
                    continue;

                var (ok, _) = _ipc.ApplyGlamourerDesignToNpc(
                    obj.ObjectIndex,
                    actorName,
                    matched,
                    forceRedraw,
                    registerAsManualOverride: false);
                if (ok)
                    _lastAutoApplyAttemptByAddress[actorAddr] = now;
            }
        }

        if (_ipc.HasAnyTempModsOrSettings)
            _ipc.PruneCutsceneAndStaleTempMods(isCutsceneNow, activeTempModTagsThisScan, activeSettingsCollsThisScan);
    }

    private static bool HasNativeAssetOrModelId(GlamourerNpcProfile profile, uint effectiveModelCharaId)
    {
        if (effectiveModelCharaId > 0 || profile.ModelId > 0)
            return true;

        var probe = !string.IsNullOrWhiteSpace(profile.NativeAssetDataPath)
            ? profile.NativeAssetDataPath
            : profile.NativeSkeletonPath;
        if (string.IsNullOrWhiteSpace(probe))
            return false;

        var m = SklbRootCodeRegex.Match(probe);
        return m.Success && (m.Value.StartsWith("d", StringComparison.OrdinalIgnoreCase) ||
                             m.Value.StartsWith("m", StringComparison.OrdinalIgnoreCase));
    }

    private unsafe ConvertedActorMeta? ResolveNativeActorMeta(
        Character* chara,
        uint incomingModelId,
        uint mc1,
        uint mc2,
        uint profileModelId = 0,
        bool translateNativeMotionsToHuman = true,
        GlamourerNpcProfile? srcProfile = null)
    {
        var mcSheet = _dataManager.GetExcelSheet<ModelChara>();
        if (mcSheet is not null)
        {
            foreach (var candidateId in new[] { incomingModelId, mc2, mc1, profileModelId })
            {
                if (candidateId == 0)
                    continue;
                if (!mcSheet.TryGetRow(candidateId, out var row))
                    continue;

                string? folder = row.Type switch
                {
                    2 => "demihuman",
                    3 => "monster",
                    _ => null,
                };
                if (folder is null || row.Model == 0)
                    continue;

                var codePrefix = folder[0];
                return new ConvertedActorMeta(
                    (nint)chara,
                    chara->GameObject.ObjectIndex,
                    candidateId,
                    row.Model,
                    folder,
                    $"{codePrefix}{row.Model:D4}",
                    translateNativeMotionsToHuman);
            }
        }

        if (srcProfile is not null)
        {
            foreach (var pathCandidate in new[] { srcProfile.NativeAssetDataPath, srcProfile.NativeSkeletonPath })
            {
                if (string.IsNullOrWhiteSpace(pathCandidate))
                    continue;

                var m = SklbRootCodeRegex.Match(pathCandidate);
                if (!m.Success)
                    continue;

                var code = m.Groups[1].Value.ToLowerInvariant();
                if (!uint.TryParse(code.AsSpan(1), out var modelNum) || modelNum == 0)
                    continue;

                string? folder = code[0] switch
                {
                    'd' => "demihuman",
                    'm' => "monster",
                    _ => null,
                };
                if (folder is null)
                    continue;

                return new ConvertedActorMeta(
                    (nint)chara,
                    chara->GameObject.ObjectIndex,
                    profileModelId > 0 ? profileModelId : Math.Max(mc2, mc1),
                    modelNum,
                    folder,
                    code,
                    translateNativeMotionsToHuman);
            }
        }

        return null;
    }

    private unsafe void TryEnsureHumanPathHooksFromObjectTable()
    {
        if (_resolvePapHook is not null && _resolveTmbHook is not null)
            return;

        try
        {
            foreach (var obj in _objectTable)
            {
                if (obj is null || obj.Address == nint.Zero)
                    continue;
                var chara = (Character*)obj.Address;
                var drawObj = chara->GameObject.DrawObject;
                if (drawObj != null &&
                    drawObj->GetObjectType() == ObjectType.CharacterBase &&
                    ((CharacterBase*)drawObj)->GetModelType() == CharacterBase.ModelType.Human)
                {
                    TryEnsureHumanPathHooks((Human*)drawObj);
                    if (_resolvePapHook is not null && _resolveTmbHook is not null)
                        return;
                }
            }
        }
        catch
        {
            // Ignore object table scan errors during startup/zone load
        }
    }

    private unsafe void TryEnsureHumanPathHooks(Human* human)
    {
        if (human == null || human->VirtualTable == null)
            return;

        if (_resolvePapHook is null)
        {
            try
            {
                var papAddr = (nint)human->VirtualTable->ResolvePapPath;
                if (papAddr != nint.Zero)
                {
                    _resolvePapHook = _gameInterop.HookFromAddress<ResolvePapPathDelegate>(papAddr, ResolvePapPathDetour);
                    _resolvePapHook.Enable();
                }
            }
            catch (Exception ex)
            {
                _log.Debug($"ResolvePapPath hook setup deferred: {ex.Message}");
            }
        }

        if (_resolveTmbHook is null)
        {
            try
            {
                var tmbAddr = (nint)human->VirtualTable->ResolveTmbPath;
                if (tmbAddr != nint.Zero)
                {
                    _resolveTmbHook = _gameInterop.HookFromAddress<ResolveTmbPathDelegate>(tmbAddr, ResolveTmbPathDetour);
                    _resolveTmbHook.Enable();
                }
            }
            catch (Exception ex)
            {
                _log.Debug($"ResolveTmbPath hook setup deferred: {ex.Message}");
            }
        }
    }

    private static unsafe bool IsLiveGameObjectPointer(nint actorAddr)
    {
        if (actorAddr == nint.Zero)
            return false;

        var gom = CSGameObjectManager.Instance();
        if (gom != null)
        {
            var sorted = gom->Objects.IndexSorted;
            for (var i = 0; i < sorted.Length; i++)
            {
                if ((nint)sorted[i].Value == actorAddr)
                    return true;
            }
        }

        var com = CSClientObjectManager.Instance();
        if (com != null)
        {
            var bcs = com->BattleCharas;
            for (var i = 0; i < bcs.Length; i++)
            {
                if ((nint)bcs[i].BattleChara == actorAddr)
                    return true;
            }
        }

        return false;
    }

    private unsafe ConvertedActorMeta? TryGetOrBridgeConvertedMetaLocked(CharacterBase* charaBase)
    {
        if (charaBase == null)
            return null;

        var cbPtr = (nint)charaBase;
        if (_dyingDrawObjs.Contains(cbPtr))
            return null;

        if (_convertedActorsByDrawObj.TryGetValue(cbPtr, out var meta))
            return meta;

        if (_activeCreatingActors.Count > 0)
        {
            var now = Environment.TickCount64;
            for (var i = _activeCreatingActors.Count - 1; i >= 0; i--)
            {
                var entry = _activeCreatingActors[i];
                if (now - entry.Tick > 1500)
                {
                    _activeCreatingActors.RemoveAt(i);
                    continue;
                }

                if (_pendingCreatedActors.TryGetValue(entry.ActorAddr, out var pending) &&
                    pending.NativeMeta is not null &&
                    IsLiveGameObjectPointer(entry.ActorAddr))
                {
                    var creatingChara = (Character*)entry.ActorAddr;
                    var existingDraw = creatingChara->GameObject.DrawObject;
                    if ((existingDraw == null || (nint)existingDraw == cbPtr) &&
                        charaBase->GetModelType() == CharacterBase.ModelType.Human)
                    {
                        _convertedActorsByDrawObj[cbPtr] = pending.NativeMeta;
                        _convertedActorCount = _convertedActorsByDrawObj.Count;
                        return pending.NativeMeta;
                    }
                }
            }
        }

        return null;
    }

    private unsafe void TryEnsureCreateAnimControlHook()
    {
        if (_createAnimControlHook is not null)
            return;

        try
        {
            var addr = AnimationController.Addresses.CreateAnimationControl.Value;
            if (addr != nint.Zero)
            {
                _createAnimControlHook = _gameInterop.HookFromAddress<CreateAnimationControlDelegate>(addr, CreateAnimationControlDetour);
                _createAnimControlHook.Enable();
            }
        }
        catch (Exception ex)
        {
            _log.Debug($"CreateAnimationControl hook setup skipped: {ex.Message}");
        }
    }

    private unsafe void TryEnsureFinishAnimationHook()
    {
        if (_finishAnimHook is not null)
            return;

        try
        {
            var addr = Skeleton.Addresses.FinishAnimation.Value;
            if (addr != nint.Zero)
            {
                _finishAnimHook = _gameInterop.HookFromAddress<FinishAnimationDelegate>(addr, FinishAnimationDetour);
                _finishAnimHook.Enable();
            }
        }
        catch (Exception ex)
        {
            _log.Debug($"FinishAnimation hook setup skipped: {ex.Message}");
        }
    }

    private unsafe void TryEnsureRenderHooks()
    {
        if (_customizeRenderHook is null)
        {
            try
            {
                if (_sigScanner.TryScanText(CustomizePlusRenderHookAddress, out var customizeRenderAddr) && customizeRenderAddr != nint.Zero)
                {
                    _customizeRenderHook = _gameInterop.HookFromAddress<CustomizeRenderDelegate>(customizeRenderAddr, CustomizeRenderDetour);
                    _customizeRenderHook.Enable();
                }
            }
            catch (Exception ex)
            {
                _log.Debug($"CustomizeRender hook setup skipped: {ex.Message}");
            }
        }

        if (_renderManagerRenderHook is null)
        {
            try
            {
                var addr = FFXIVClientStructs.FFXIV.Client.Graphics.Render.Manager.Addresses.Render.Value;
                if (addr != nint.Zero)
                {
                    _renderManagerRenderHook = _gameInterop.HookFromAddress<RenderManagerRenderDelegate>(addr, RenderManagerRenderDetour);
                    _renderManagerRenderHook.Enable();
                }
            }
            catch (Exception ex)
            {
                _log.Debug($"RenderManager.Render hook setup skipped: {ex.Message}");
            }
        }

        if (_characterBaseDestroyHook is null)
        {
            try
            {
                var addr = CharacterBase.Addresses.Destroy.Value;
                if (addr != nint.Zero)
                {
                    _characterBaseDestroyHook = _gameInterop.HookFromAddress<CharacterBaseDestroyDelegate>(addr, CharacterBaseDestroyDetour);
                    _characterBaseDestroyHook.Enable();
                }
            }
            catch (Exception ex)
            {
                _log.Debug($"CharacterBase.Destroy hook setup skipped: {ex.Message}");
            }
        }
    }

    private nint CustomizeRenderDetour(nint a1, nint a2, nint a3, int a4)
    {
        try
        {
            BeforeRender?.Invoke();
        }
        catch
        {
            // Never interrupt native render dispatch
        }

        return _customizeRenderHook!.Original(a1, a2, a3, a4);
    }

    private unsafe void RenderManagerRenderDetour(FFXIVClientStructs.FFXIV.Client.Graphics.Render.Manager* manager)
    {
        if (_customizeRenderHook is not { IsEnabled: true })
        {
            try
            {
                BeforeRender?.Invoke();
            }
            catch
            {
                // Never interrupt native RenderManager.Render
            }
        }

        try
        {
            _renderManagerRenderHook!.Original(manager);
        }
        finally
        {
            try
            {
                AfterRender?.Invoke();
            }
            catch
            {
                // Never interrupt native RenderManager.Render
            }
        }
    }

    private unsafe void CharacterBaseDestroyDetour(CharacterBase* charaBase)
    {
        var cbPtr = (nint)charaBase;
        try
        {
            if (cbPtr != nint.Zero)
            {
                lock (_runtimeLock)
                {
                    _dyingDrawObjs.Add(cbPtr);
                    _convertedActorsByDrawObj.Remove(cbPtr);
                    _convertedActorCount = _convertedActorsByDrawObj.Count;
                    _weightedFaceBonesSigByDrawObj.Remove(cbPtr);

                    RestoreExclusiveBindingsOnCharacterBaseLocked(charaBase);

                    if (_papPathToDrawObj.Count > 0)
                    {
                        foreach (var k in _papPathToDrawObj.Where(p => p.Value == cbPtr).Select(p => p.Key).ToList())
                            _papPathToDrawObj.Remove(k);
                    }

                    if (charaBase->Skeleton != null && charaBase->Skeleton->PartialSkeletons != null)
                    {
                        for (var p = 0; p < charaBase->Skeleton->PartialSkeletonCount; p++)
                        {
                            var pose = charaBase->Skeleton->PartialSkeletons[p].GetHavokPose(0);
                            if (pose != null && pose->Skeleton != null)
                            {
                                var skelPtr = (nint)pose->Skeleton;
                                _targetSnapshotCache.Remove(skelPtr);

                                if (_retargetNeededCache.Count > 0)
                                {
                                    foreach (var k in _retargetNeededCache.Keys.Where(k => k.TgtPtr == skelPtr).ToList())
                                        _retargetNeededCache.Remove(k);
                                }

                                if (_weightedFaceFoldMapCache.Count > 0)
                                {
                                    foreach (var k in _weightedFaceFoldMapCache.Keys.Where(k => k.TgtSkelPtr == skelPtr).ToList())
                                        _weightedFaceFoldMapCache.Remove(k);
                                }
                            }
                        }
                    }

                    if (_convertedActorsByDrawObj.Count == 0 && _remappedBindings.Count > 0)
                        RestoreAllRemappedBindingsLocked(excludeDrawObj: cbPtr);
                }

                _ipc.OnDrawObjectDestroyed(cbPtr);
                OnCharacterBaseDestroyed?.Invoke(cbPtr);
            }
        }
        catch
        {
            // Never interrupt CharacterBase.Destroy
        }

        try
        {
            _characterBaseDestroyHook!.Original(charaBase);
        }
        finally
        {
            if (cbPtr != nint.Zero)
            {
                lock (_runtimeLock)
                    _dyingDrawObjs.Remove(cbPtr);
            }
        }
    }

    private unsafe byte* ResolvePapPathDetour(
        CharacterBase* charaBase,
        byte* pathBuffer,
        nuint pathBufferSize,
        uint unkAnimationIndex,
        byte* animationName)
    {
        var ret = _resolvePapHook!.Original(charaBase, pathBuffer, pathBufferSize, unkAnimationIndex, animationName);
        if (!_config.EnablePenumbraAnimPathRouting || charaBase == null || ret == null || pathBuffer == null || pathBufferSize <= 1)
            return ret;

        ConvertedActorMeta? meta;
        lock (_runtimeLock)
        {
            if (_convertedActorCount == 0 && _activeCreatingActors.Count == 0)
                return ret;
            meta = TryGetOrBridgeConvertedMetaLocked(charaBase);
        }
        if (meta is null || string.IsNullOrEmpty(meta.NativeCode))
            return ret;

        try
        {
            var humanPath = Marshal.PtrToStringUTF8((nint)ret);
            if (string.IsNullOrWhiteSpace(humanPath))
                return ret;

            var animName = animationName != null ? (Marshal.PtrToStringUTF8((nint)animationName) ?? string.Empty) : string.Empty;
            var rewritten = ResolveBestAnimationPath(meta, humanPath, animName, isTmb: false);
            var finalPath = humanPath;
            if (!string.IsNullOrEmpty(rewritten))
            {
                WritePathBuffer(pathBuffer, pathBufferSize, rewritten);
                finalPath = rewritten;
            }
            RecordResolvedAnimationPath(finalPath, (nint)charaBase);
        }
        catch
        {
            // Fall back safely to humanPath on malformed string
        }

        return ret;
    }

    private unsafe byte* ResolveTmbPathDetour(
        CharacterBase* charaBase,
        byte* pathBuffer,
        nuint pathBufferSize,
        byte* timelineName)
    {
        var ret = _resolveTmbHook!.Original(charaBase, pathBuffer, pathBufferSize, timelineName);
        if (!_config.EnablePenumbraAnimPathRouting || charaBase == null || ret == null || pathBuffer == null || pathBufferSize <= 1)
            return ret;

        ConvertedActorMeta? meta;
        lock (_runtimeLock)
        {
            if (_convertedActorCount == 0 && _activeCreatingActors.Count == 0)
                return ret;
            meta = TryGetOrBridgeConvertedMetaLocked(charaBase);
        }
        if (meta is null || string.IsNullOrEmpty(meta.NativeCode))
            return ret;

        try
        {
            var humanPath = Marshal.PtrToStringUTF8((nint)ret);
            if (string.IsNullOrWhiteSpace(humanPath))
                return ret;

            var tlName = timelineName != null ? (Marshal.PtrToStringUTF8((nint)timelineName) ?? string.Empty) : string.Empty;
            var rewritten = ResolveBestAnimationPath(meta, humanPath, tlName, isTmb: true);
            var finalPath = humanPath;
            if (!string.IsNullOrEmpty(rewritten))
            {
                WritePathBuffer(pathBuffer, pathBufferSize, rewritten);
                finalPath = rewritten;
            }
            RecordResolvedAnimationPath(finalPath, (nint)charaBase);
        }
        catch
        {
            // Fall back safely to humanPath
        }

        return ret;
    }

    private void RecordResolvedAnimationPath(string path, nint cbPtr)
    {
        if (string.IsNullOrWhiteSpace(path) || cbPtr == nint.Zero)
            return;

        var norm = path.Replace('\\', '/');
        lock (_runtimeLock)
        {
            if (_dyingDrawObjs.Contains(cbPtr))
                return;
            if (_papPathToDrawObj.Count > 2048)
                _papPathToDrawObj.Clear();
            _papPathToDrawObj[norm] = cbPtr;
        }
    }

    private string? ResolveBestAnimationPath(ConvertedActorMeta meta, string humanPath, string animName, bool isTmb)
    {
        if (!humanPath.StartsWith("chara/human/", StringComparison.OrdinalIgnoreCase))
            return null;

        var cacheKey = $"{meta.ObjectIndex}|{meta.NativeCode}|{meta.TranslateNativeMotionsToHuman}|{humanPath}|{animName}";
        lock (_runtimeLock)
        {
            var cache = isTmb ? _tmbRouteCache : _papRouteCache;
            if (cache.TryGetValue(cacheKey, out var cached))
                return cached;
        }

        var isResidentFace = !isTmb &&
                             (humanPath.Contains("/resident/face.pap", StringComparison.OrdinalIgnoreCase) ||
                              humanPath.Contains("/resident/lip.pap", StringComparison.OrdinalIgnoreCase));
        var isFacial = humanPath.Contains("/animation/f", StringComparison.OrdinalIgnoreCase) ||
                       humanPath.EndsWith("/face.pap", StringComparison.OrdinalIgnoreCase) ||
                       humanPath.EndsWith("/lip.pap", StringComparison.OrdinalIgnoreCase);

        var nativePrimary = HumanPrefixRegex.Replace(humanPath, $"chara/{meta.NativeFolder}/{meta.NativeCode}/");
        var candidates = new List<string>(6);
        void AddCandidate(string path)
        {
            if (!string.IsNullOrWhiteSpace(path) && !candidates.Contains(path, StringComparer.OrdinalIgnoreCase))
                candidates.Add(path);
        }

        AddCandidate(nativePrimary);

        var btReplaced = BtFolderRegex.Replace(nativePrimary, "/bt_common/");
        AddCandidate(btReplaced);

        if (!isTmb)
        {
            if (isFacial)
            {
                AddCandidate(AnimSlotRegex.Replace(nativePrimary, "/animation/f0001/"));
                AddCandidate(AnimSlotRegex.Replace(btReplaced, "/animation/f0001/"));
            }

            AddCandidate(AnimSlotRegex.Replace(nativePrimary, "/animation/a0001/"));
            AddCandidate(AnimSlotRegex.Replace(btReplaced, "/animation/a0001/"));
        }

        string? PickFirstCandidate(bool moddedOnly)
        {
            for (var i = 0; i < candidates.Count; i++)
            {
                var cand = candidates[i];
                var isModded = _ipc.IsPathModdedInPenumbra(cand, meta.ObjectIndex);
                if (moddedOnly && !isModded)
                    continue;
                if (!DoesResourceExistForClip(cand, animName, meta.ObjectIndex, isTmb))
                    continue;
                if (isResidentFace && !isModded && !HasRichFacialClips(cand, meta.ObjectIndex))
                    continue;
                return cand;
            }
            return null;
        }

        string? chosen = null;

        if (!meta.TranslateNativeMotionsToHuman)
        {
            if (meta.ObjectIndex >= 200 && !DoesResourceExistForClip(humanPath, animName, meta.ObjectIndex, isTmb))
                chosen = PickFirstCandidate(moddedOnly: true) ?? PickFirstCandidate(moddedOnly: false);
        }
        else
        {
            // When Demi-Human Animations is enabled, prefer the Demi-Human's own native animations
            // (body, idle, emote, cutscene, and facial) over the injected Human design's racial animations,
            // keeping Human resident face/lip only when the Demi-Human resident face lacks blink/expression clips.
            chosen = PickFirstCandidate(moddedOnly: true) ?? PickFirstCandidate(moddedOnly: false);
        }

        lock (_runtimeLock)
        {
            var cache = isTmb ? _tmbRouteCache : _papRouteCache;
            if (cache.Count > 1024)
                cache.Clear();
            cache[cacheKey] = chosen;
        }
        return chosen;
    }

    private bool HasRichFacialClips(string gamePath, int objectIndex)
    {
        var resolved = _ipc.ResolvePenumbraPath(gamePath, objectIndex);
        var cacheKey = !string.IsNullOrWhiteSpace(resolved) && File.Exists(resolved) ? resolved : gamePath;
        HashSet<string>? clips;
        bool found;
        lock (_runtimeLock)
            found = _papClipsCache.TryGetValue(cacheKey, out clips);

        if (!found)
        {
            clips = ReadPapClipNames(gamePath, resolved);
            lock (_runtimeLock)
            {
                if (_papClipsCache.Count > 512)
                    _papClipsCache.Clear();
                _papClipsCache[cacheKey] = clips;
            }
        }

        if (clips is null || clips.Count == 0)
            return false;
        if (clips.Count >= 4)
            return true;

        foreach (var clip in clips)
        {
            if (clip.Contains("blnk", StringComparison.OrdinalIgnoreCase) ||
                clip.Contains("blink", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private bool DoesResourceExistForClip(string gamePath, string animName, int objectIndex, bool isTmb)
    {
        var resolved = _ipc.ResolvePenumbraPath(gamePath, objectIndex);
        var hasModFile = !string.IsNullOrWhiteSpace(resolved) &&
                         !string.Equals(resolved, gamePath, StringComparison.OrdinalIgnoreCase) &&
                         (File.Exists(resolved) || _dataManager.FileExists(resolved));
        if (!hasModFile && !_dataManager.FileExists(gamePath))
            return false;

        if (isTmb || string.IsNullOrWhiteSpace(animName))
            return true;

        // CharacterBase::ResolvePapPath receives the relative .pap path/filename (e.g. "resident/idle" or "face"),
        // not an internal Havok clip key; do not reject valid .pap files by matching paths against clip headers.
        if (animName.Contains('/') ||
            animName.Contains('\\') ||
            gamePath.EndsWith($"/{animName}.pap", StringComparison.OrdinalIgnoreCase) ||
            gamePath.EndsWith($"/{animName}", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(Path.GetFileNameWithoutExtension(gamePath), animName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return DoesPapContainAnimation(gamePath, animName, objectIndex);
    }

    private bool DoesPapContainAnimation(string gamePath, string animName, int objectIndex)
    {
        if (string.IsNullOrWhiteSpace(animName))
            return true;

        var resolved = _ipc.ResolvePenumbraPath(gamePath, objectIndex);
        var cacheKey = !string.IsNullOrWhiteSpace(resolved) && File.Exists(resolved) ? resolved : gamePath;

        HashSet<string>? clips;
        bool found;
        lock (_runtimeLock)
            found = _papClipsCache.TryGetValue(cacheKey, out clips);

        if (!found)
        {
            clips = ReadPapClipNames(gamePath, resolved);
            lock (_runtimeLock)
            {
                if (_papClipsCache.Count > 512)
                    _papClipsCache.Clear();
                _papClipsCache[cacheKey] = clips;
            }
        }

        // If header could not be parsed cleanly, do not block existing behavior
        if (clips is null || clips.Count == 0)
            return true;

        return clips.Contains(animName);
    }

    private HashSet<string>? ReadPapClipNames(string gamePath, string resolvedPath)
    {
        try
        {
            byte[]? headerAndTable = null;
            if (!string.IsNullOrWhiteSpace(resolvedPath) && File.Exists(resolvedPath))
            {
                using var fs = new FileStream(resolvedPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                if (fs.Length >= 0x1A)
                {
                    var headBuf = new byte[0x1A];
                    if (fs.Read(headBuf, 0, 0x1A) == 0x1A)
                    {
                        var info = HavokBinaryReader.ReadPapHeader(headBuf);
                        if (info.IsPap && info.AnimationCount > 0 && info.AnimationCount <= 4096)
                        {
                            var tableBytes = info.AnimationCount * 40;
                            var needed = (int)Math.Min(fs.Length, info.InfoOffset + tableBytes);
                            if (needed >= info.InfoOffset + 40)
                            {
                                fs.Position = 0;
                                headerAndTable = new byte[needed];
                                _ = fs.Read(headerAndTable, 0, needed);
                            }
                        }
                    }
                }
            }
            else if (_dataManager.FileExists(gamePath))
            {
                headerAndTable = _dataManager.GetFile(gamePath)?.Data;
            }

            if (headerAndTable is null || headerAndTable.Length < 0x1A)
                return null;

            var hdr = HavokBinaryReader.ReadPapHeader(headerAndTable);
            if (!hdr.IsPap || hdr.AnimationCount <= 0 || hdr.AnimationCount > 4096)
                return null;

            var set = new HashSet<string>(hdr.AnimationCount, StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < hdr.AnimationCount; i++)
            {
                var off = (int)hdr.InfoOffset + i * 40;
                if (off < 0 || off + 32 > headerAndTable.Length)
                    break;
                var len = 0;
                while (len < 32 && headerAndTable[off + len] != 0)
                    len++;
                if (len > 0)
                    set.Add(Encoding.ASCII.GetString(headerAndTable, off, len));
            }
            return set;
        }
        catch
        {
            return null;
        }
    }

    private static unsafe void WritePathBuffer(byte* pathBuffer, nuint pathBufferSize, string value)
    {
        if (pathBuffer == null || pathBufferSize <= 1)
            return;

        var byteCount = Encoding.UTF8.GetByteCount(value);
        if (byteCount >= (int)pathBufferSize)
            return;

        var span = new Span<byte>(pathBuffer, (int)pathBufferSize);
        var written = Encoding.UTF8.GetBytes(value, span);
        span[written] = 0;
    }

    private unsafe void RecordPapPathForBindingLocked(hkaAnimationBinding* binding, PartialAnimationPackResourceHandle* pap)
    {
        if (binding == null || pap == null)
            return;

        var path = pap->FileName.ToString();
        if (string.IsNullOrWhiteSpace(path))
            return;

        if (_papPathByBindingPtr.Count > 2048)
            _papPathByBindingPtr.Clear();
        _papPathByBindingPtr[(nint)binding] = ((nint)binding->Animation.ptr, path);
    }

    private unsafe string? TryGetCachedPapPathLocked(hkaAnimationBinding* binding)
    {
        if (binding == null || !_papPathByBindingPtr.TryGetValue((nint)binding, out var entry))
            return null;

        if (entry.AnimPtr == (nint)binding->Animation.ptr)
            return entry.PapPath;

        _papPathByBindingPtr.Remove((nint)binding);
        return null;
    }

    private unsafe void CreateAnimationControlDetour(
        AnimationController* controller,
        hkaAnimationBinding* animationBinding,
        byte startEasedIn,
        short maxCycles)
    {
        PartialAnimationPackResourceHandle* pap = null;
        (nint TargetCbPtr, int PartialIndex, ConvertedActorMeta Meta)? matched = null;

        try
        {
            if (controller != null && animationBinding != null)
            {
                pap = controller->PapResourceHandle;
                lock (_runtimeLock)
                {
                    if (pap != null)
                        RecordPapPathForBindingLocked(animationBinding, pap);

                    if (_convertedActorCount > 0 || _activeCreatingActors.Count > 0)
                    {
                        matched = FindConvertedActorForControllerLocked(controller, pap, animationBinding);
                        if (matched is { TargetCbPtr: not 0 } preMatch &&
                            !_dyingDrawObjs.Contains(preMatch.TargetCbPtr) &&
                            (preMatch.PartialIndex == 1 ? _config.EnableFacialAnimationTranslation : _config.EnableDemiHumanAnimationTranslation))
                        {
                            var targetCb = (CharacterBase*)preMatch.TargetCbPtr;
                            if (targetCb->Skeleton != null && preMatch.PartialIndex >= 0 && preMatch.PartialIndex < targetCb->Skeleton->PartialSkeletonCount)
                            {
                                var partial = &targetCb->Skeleton->PartialSkeletons[preMatch.PartialIndex];
                                var pose = partial->GetHavokPose(0);
                                if (pose != null && pose->Skeleton != null)
                                    TryRemapBindingForActor(animationBinding, pap, pose->Skeleton, preMatch.Meta, null, preMatch.PartialIndex, targetCb, allowIpcAndObjectTable: false);
                            }
                        }
                        else
                        {
                            // Never let an unconverted actor construct a control against a remapped binding
                            RestoreBindingIfRemapped(animationBinding);
                        }
                    }
                }
            }
        }
        catch
        {
            // Never interrupt native Havok animation control construction
        }

        _createAnimControlHook!.Original(controller, animationBinding, startEasedIn, maxCycles);

        try
        {
            if (controller == null || animationBinding == null)
                return;

            lock (_runtimeLock)
            {
                if (_convertedActorCount == 0 && _activeCreatingActors.Count == 0)
                    return;

                if (pap == null)
                    pap = controller->PapResourceHandle;
                if (pap != null)
                    RecordPapPathForBindingLocked(animationBinding, pap);

                var ctrl = controller->HavokAnimationControl;
                if (ctrl != null && ctrl->Mapper != null)
                {
                    RestoreBindingIfRemapped(animationBinding);
                    return;
                }

                matched ??= FindConvertedActorForControllerLocked(controller, pap, animationBinding);
                if (matched is { TargetCbPtr: not 0 } m &&
                    !_dyingDrawObjs.Contains(m.TargetCbPtr) &&
                    (m.PartialIndex == 1 ? _config.EnableFacialAnimationTranslation : _config.EnableDemiHumanAnimationTranslation))
                {
                    var targetCb = (CharacterBase*)m.TargetCbPtr;
                    if (targetCb->Skeleton != null && m.PartialIndex >= 0 && m.PartialIndex < targetCb->Skeleton->PartialSkeletonCount)
                    {
                        var partial = &targetCb->Skeleton->PartialSkeletons[m.PartialIndex];
                        var pose = partial->GetHavokPose(0);
                        if (pose != null && pose->Skeleton != null)
                        {
                            TryRemapBindingForActor(animationBinding, pap, pose->Skeleton, m.Meta, ctrl, m.PartialIndex, targetCb, allowIpcAndObjectTable: false);
                            ZeroUnmappedTrackWeights(ctrl, animationBinding);
                        }
                    }
                }
            }
        }
        catch
        {
            // Never interrupt native Havok animation control construction
        }
    }

    private unsafe (nint TargetCbPtr, int PartialIndex, ConvertedActorMeta Meta)? FindConvertedActorForControllerLocked(
        AnimationController* controller,
        PartialAnimationPackResourceHandle* pap,
        hkaAnimationBinding* binding)
    {
        var papPath = pap != null ? pap->FileName.ToString() : (TryGetCachedPapPathLocked(binding) ?? string.Empty);
        var normPapPath = !string.IsNullOrEmpty(papPath) ? papPath.Replace('\\', '/') : string.Empty;
        var isFacePap = !string.IsNullOrEmpty(normPapPath) &&
                        (normPapPath.Contains("/animation/f", StringComparison.OrdinalIgnoreCase) ||
                         normPapPath.EndsWith("/face.pap", StringComparison.OrdinalIgnoreCase) ||
                         normPapPath.EndsWith("/lip.pap", StringComparison.OrdinalIgnoreCase));
        var origSkelName = binding->OriginalSkeletonName.String ?? string.Empty;
        var listeners = controller != null ? controller->Listeners : ReadOnlySpan<FFXIVClientStructs.Interop.Pointer<IAnimationControllerListener>>.Empty;

        // 1. Check active converted DrawObjects directly (works even while GameObject.DrawObject is still NULL during creation)
        foreach (var (cbPtr, meta) in _convertedActorsByDrawObj)
        {
            if (cbPtr == nint.Zero || _dyingDrawObjs.Contains(cbPtr))
                continue;

            var cb = (CharacterBase*)cbPtr;
            if (cb->Skeleton != null && cb->Skeleton->PartialSkeletons != null)
            {
                for (var p = 0; p < cb->Skeleton->PartialSkeletonCount; p++)
                {
                    var partial = &cb->Skeleton->PartialSkeletons[p];
                    var listenerPtr = (nint)(&partial->IAnimationControllerListener);
                    for (var i = 0; i < listeners.Length; i++)
                    {
                        if ((nint)listeners[i].Value == listenerPtr)
                            return (cbPtr, p, meta);
                    }

                    foreach (var acPtr in partial->AnimationControllersFixed)
                    {
                        if ((nint)acPtr.Value == (nint)controller)
                            return (cbPtr, p, meta);
                    }

                    foreach (var acPtr in partial->AnimationControllersEasingOutFixed)
                    {
                        if ((nint)acPtr.Value == (nint)controller)
                            return (cbPtr, p, meta);
                    }
                }
            }

            var fallbackPartial = isFacePap && cb->Skeleton != null && cb->Skeleton->PartialSkeletonCount > 1 ? 1 : 0;

            if (pap != null && CharacterBaseReferencesPap(cb, pap))
                return (cbPtr, fallbackPartial, meta);

            if (!string.IsNullOrEmpty(meta.NativeCode) &&
                !string.IsNullOrEmpty(papPath) &&
                papPath.Contains(meta.NativeCode, StringComparison.OrdinalIgnoreCase))
            {
                return (cbPtr, fallbackPartial, meta);
            }

            if (!string.IsNullOrEmpty(meta.NativeCode) &&
                !string.IsNullOrEmpty(origSkelName) &&
                origSkelName.Contains(meta.NativeCode, StringComparison.OrdinalIgnoreCase))
            {
                return (cbPtr, fallbackPartial, meta);
            }
        }

        // 1b. Check exact resolved path -> DrawObject mapping recorded by ResolvePapPathDetour
        if (!string.IsNullOrEmpty(normPapPath) &&
            _papPathToDrawObj.TryGetValue(normPapPath, out var mappedCbPtr) &&
            mappedCbPtr != nint.Zero &&
            !_dyingDrawObjs.Contains(mappedCbPtr) &&
            _convertedActorsByDrawObj.TryGetValue(mappedCbPtr, out var mappedMeta))
        {
            var mappedCb = (CharacterBase*)mappedCbPtr;
            var fallbackPartial = isFacePap && mappedCb->Skeleton != null && mappedCb->Skeleton->PartialSkeletonCount > 1 ? 1 : 0;
            return (mappedCbPtr, fallbackPartial, mappedMeta);
        }

        return null;
    }

    private static unsafe bool CharacterBaseReferencesPap(CharacterBase* cb, PartialAnimationPackResourceHandle* pap)
    {
        if (cb == null || pap == null)
            return false;

        var containers = cb->SkeletonAnimationContainers;
        for (var i = 0; i < containers.Length; i++)
        {
            var layers = containers[i].LayerAnimationContainers;
            for (var l = 0; l < layers.Length; l++)
            {
                var packVectors = layers[l].AllAnimationPackVectors;
                for (var v = 0; v < packVectors.Length; v++)
                {
                    foreach (var p in packVectors[v])
                    {
                        if ((nint)p.Value == (nint)pap) return true;
                    }
                }
            }
        }

        return false;
    }

    private unsafe void PrewarmActorResources(CharacterBase* cb, ConvertedActorMeta meta)
    {
        if (cb == null)
            return;

        if (_config.EnableFacialAnimationTranslation)
            _ = GetWeightedFaceBones(cb, meta.ObjectIndex, out _, allowIpc: true);

        if (!string.IsNullOrEmpty(meta.NativeCode) && !string.IsNullOrEmpty(meta.NativeFolder))
        {
            _ = GetSklbSnapshot($"chara/{meta.NativeFolder}/{meta.NativeCode}/skeleton/base/b0001/skl_{meta.NativeCode}b0001.sklb", allowIpcAndObjectTable: true);
            _ = GetSklbSnapshot($"chara/{meta.NativeFolder}/{meta.NativeCode}/skeleton/face/f0001/skl_{meta.NativeCode}f0001.sklb", allowIpcAndObjectTable: true);
        }

        if (cb->Skeleton != null && cb->Skeleton->PartialSkeletons != null)
        {
            for (var p = 0; p < cb->Skeleton->PartialSkeletonCount; p++)
            {
                var partial = &cb->Skeleton->PartialSkeletons[p];
                var pose = partial->GetHavokPose(0);
                var targetBoneCount = pose != null && pose->Skeleton != null ? pose->Skeleton->Bones.Length : 0;

                foreach (var acPtr in partial->AnimationControllersFixed)
                {
                    var ac = acPtr.Value;
                    if (ac == null || ac->HavokAnimationControl == null)
                        continue;
                    var b = ac->HavokAnimationControl->Binding.ptr;
                    if (b == null)
                        continue;
                    var cachedPapPath = ac->PapResourceHandle != null ? ac->PapResourceHandle->FileName.ToString() : null;
                    _ = ResolveSourceSkeletonSnapshot(ac->PapResourceHandle, b, meta, targetBoneCount, p, cachedPapPath, allowIpcAndObjectTable: true);
                }
            }
        }
    }

    private unsafe void ProcessConvertedActorAnimations()
    {
        if (_convertedActorCount == 0)
            return;

        Dictionary<nint, ConvertedActorMeta> snapshot;
        lock (_runtimeLock)
        {
            if (_convertedActorsByDrawObj.Count == 0)
                return;
            snapshot = new Dictionary<nint, ConvertedActorMeta>(_convertedActorsByDrawObj);
        }

        var liveDrawObjs = new HashSet<nint>();
        var liveTargets = new List<(nint CbPtr, ConvertedActorMeta Meta)>();
        foreach (var obj in _objectTable)
        {
            if (obj is null || obj.Address == nint.Zero)
                continue;

            var chara = (Character*)obj.Address;
            var drawObj = chara->GameObject.DrawObject;
            var drawPtr = (nint)drawObj;
            if (drawObj == null || drawObj->GetObjectType() != ObjectType.CharacterBase)
                continue;

            if (snapshot.TryGetValue(drawPtr, out var meta))
            {
                liveDrawObjs.Add(drawPtr);
                var cb = (CharacterBase*)drawObj;
                PrewarmActorResources(cb, meta);
                liveTargets.Add((drawPtr, meta));
            }
        }

        lock (_runtimeLock)
        {
            for (var i = 0; i < liveTargets.Count; i++)
            {
                var (ptr, meta) = liveTargets[i];
                if (!_dyingDrawObjs.Contains(ptr) && _convertedActorsByDrawObj.ContainsKey(ptr))
                    SyncConvertedActorAnimationBindings((CharacterBase*)ptr, meta, allowIpcAndObjectTable: false);
            }

            if (liveDrawObjs.Count != _convertedActorsByDrawObj.Count)
            {
                foreach (var key in _convertedActorsByDrawObj.Keys.ToList())
                {
                    if (!liveDrawObjs.Contains(key))
                    {
                        _convertedActorsByDrawObj.Remove(key);
                        _weightedFaceBonesSigByDrawObj.Remove(key);
                    }
                }
                _convertedActorCount = _convertedActorsByDrawObj.Count;
            }

            if (_convertedActorsByDrawObj.Count == 0 && _remappedBindings.Count > 0)
                RestoreAllRemappedBindingsLocked();
        }
    }

    private unsafe void CollectPartialControllerPapsLocked(PartialSkeleton* partial)
    {
        _scratchCtrlToPapPath.Clear();
        if (partial == null)
            return;

        foreach (var acPtr in partial->AnimationControllersFixed)
        {
            var ac = acPtr.Value;
            if (ac == null || ac->HavokAnimationControl == null)
                continue;
            if (ac->PapResourceHandle != null)
            {
                var papPath = ac->PapResourceHandle->FileName.ToString();
                if (!string.IsNullOrWhiteSpace(papPath))
                    _scratchCtrlToPapPath[(nint)ac->HavokAnimationControl] = papPath;
                var b = ac->HavokAnimationControl->Binding.ptr;
                if (b != null)
                    RecordPapPathForBindingLocked(b, ac->PapResourceHandle);
            }
        }

        foreach (var acPtr in partial->AnimationControllersEasingOutFixed)
        {
            var ac = acPtr.Value;
            if (ac == null || ac->HavokAnimationControl == null)
                continue;
            if (ac->PapResourceHandle != null)
            {
                var papPath = ac->PapResourceHandle->FileName.ToString();
                if (!string.IsNullOrWhiteSpace(papPath))
                    _scratchCtrlToPapPath[(nint)ac->HavokAnimationControl] = papPath;
                var b = ac->HavokAnimationControl->Binding.ptr;
                if (b != null)
                    RecordPapPathForBindingLocked(b, ac->PapResourceHandle);
            }
        }
    }

    private unsafe void SyncConvertedActorAnimationBindings(
        CharacterBase* cb,
        ConvertedActorMeta meta,
        bool allowIpcAndObjectTable = true)
    {
        if (cb == null || cb->Skeleton == null || cb->Skeleton->PartialSkeletons == null || _dyingDrawObjs.Contains((nint)cb))
            return;

        var hasNativeCode = !string.IsNullOrEmpty(meta.NativeCode);
        var faceSig = string.Empty;
        var weightedFaceBones = _config.EnableFacialAnimationTranslation
            ? GetWeightedFaceBones(cb, meta.ObjectIndex, out faceSig, allowIpcAndObjectTable)
            : null;
        _weightedFaceBonesSigByDrawObj[(nint)cb] = faceSig;

        var partialCount = cb->Skeleton->PartialSkeletonCount;
        var checkBody = hasNativeCode || meta.CheckBodySkeletonRemap;
        var startPartial = checkBody ? 0 : 1;
        for (var p = startPartial; p < partialCount; p++)
        {
            if (!checkBody && p != 1)
                continue;

            var allowPartialRemap = p == 1
                ? _config.EnableFacialAnimationTranslation
                : (_config.EnableDemiHumanAnimationTranslation || meta.CheckBodySkeletonRemap);

            var partial = &cb->Skeleton->PartialSkeletons[p];
            var pose = partial->GetHavokPose(0);
            if (pose == null || pose->Skeleton == null)
                continue;

            CollectPartialControllerPapsLocked(partial);

            var targetSkel = pose->Skeleton;
            var animSkelCount = partial->HavokAnimatedSkeletons.Length;
            for (var a = 0; a < animSkelCount; a++)
            {
                var animSkel = partial->GetHavokAnimatedSkeleton(a);
                if (animSkel == null)
                    continue;

                for (var c = 0; c < animSkel->AnimationControls.Length; c++)
                {
                    var ctrl = animSkel->AnimationControls[c].Value;
                    if (ctrl == null)
                        continue;

                    var binding = ctrl->Binding.ptr;
                    if (binding == null || binding->TransformTrackToBoneIndices.Length == 0)
                        continue;

                    if (ctrl->Mapper != null || !allowPartialRemap)
                    {
                        RestoreBindingIfRemapped(binding);
                        continue;
                    }

                    PartialAnimationPackResourceHandle* pap = null;
                    string? cachedPapPath = null;
                    if (_scratchCtrlToPapPath.TryGetValue((nint)ctrl, out var ctrlPapPath) && !string.IsNullOrEmpty(ctrlPapPath))
                    {
                        cachedPapPath = ctrlPapPath;
                    }
                    else
                    {
                        cachedPapPath = TryGetCachedPapPathLocked(binding);
                        if (string.IsNullOrEmpty(cachedPapPath))
                        {
                            pap = FindPapForBindingOnCharacterBase(cb, binding);
                            if (pap != null)
                            {
                                RecordPapPathForBindingLocked(binding, pap);
                                cachedPapPath = pap->FileName.ToString();
                            }
                        }
                    }

                    TryRemapBindingForActor(binding, pap, targetSkel, meta, ctrl, p, cb, p == 1 ? weightedFaceBones : null, p == 1 ? faceSig : string.Empty, cachedPapPath, allowIpcAndObjectTable);
                    ZeroUnmappedTrackWeights(ctrl, binding);
                }
            }
        }
    }

    private static unsafe PartialAnimationPackResourceHandle* FindPapForBindingOnCharacterBase(
        CharacterBase* cb,
        hkaAnimationBinding* binding)
    {
        if (cb == null || binding == null)
            return null;

        var containers = cb->SkeletonAnimationContainers;
        for (var i = 0; i < containers.Length; i++)
        {
            var layers = containers[i].LayerAnimationContainers;
            for (var l = 0; l < layers.Length; l++)
            {
                var packVectors = layers[l].AllAnimationPackVectors;
                for (var v = 0; v < packVectors.Length; v++)
                {
                    foreach (var p in packVectors[v])
                    {
                        var pap = p.Value;
                        if (PapContainsBinding(pap, binding)) return pap;
                    }
                }
            }
        }

        return null;

        static bool PapContainsBinding(PartialAnimationPackResourceHandle* candidate, hkaAnimationBinding* target)
        {
            if (candidate == null ||
                !candidate->FileName.ToString().EndsWith(".pap", StringComparison.OrdinalIgnoreCase) ||
                candidate->HavokAnimationContainer == null)
            {
                return false;
            }

            var bindings = candidate->HavokAnimationContainer->Bindings;
            for (var b = 0; b < bindings.Length; b++)
            {
                if (bindings[b].ptr == target)
                    return true;
            }
            return false;
        }
    }

    private static unsafe void ZeroUnmappedTrackWeights(hkaDefaultAnimationControl* ctrl, hkaAnimationBinding* binding)
    {
        if (ctrl == null || binding == null)
            return;

        var tracks = binding->TransformTrackToBoneIndices;
        var weights = ctrl->TransformTrackWeights;
        var weightCount = weights.Length;
        for (var t = 0; t < tracks.Length && t < weightCount; t++)
        {
            if (tracks[t] < 0)
                weights[t] = 0;
        }
    }

    private unsafe void FinishAnimationDetour(Skeleton* skel, float deltaTime)
    {
        if (_convertedActorCount == 0)
        {
            _finishAnimHook!.Original(skel, deltaTime);
            return;
        }

        try
        {
            if (skel != null && skel->Owner != null)
            {
                var ownerPtr = (nint)skel->Owner;
                lock (_runtimeLock)
                {
                    if (!_dyingDrawObjs.Contains(ownerPtr) &&
                        _convertedActorsByDrawObj.TryGetValue(ownerPtr, out var meta))
                    {
                        var cb = (CharacterBase*)ownerPtr;
                        SyncConvertedActorAnimationBindings(cb, meta, allowIpcAndObjectTable: false);
                        if (_config.EnableDemiHumanAnimationTranslation)
                            StabilizeConvertedBodyPose(skel, meta);
                        if (_config.EnableFacialAnimationTranslation)
                            StabilizeConvertedFacePose(skel, meta);
                    }
                }
            }
        }
        catch
        {
            // Never interrupt native Skeleton.FinishAnimation
        }

        _finishAnimHook!.Original(skel, deltaTime);
    }

    private unsafe void StabilizeConvertedBodyPose(Skeleton* skel, ConvertedActorMeta meta)
    {
        if ((!meta.CheckBodySkeletonRemap && string.IsNullOrEmpty(meta.NativeCode)) ||
            skel->PartialSkeletons == null ||
            skel->PartialSkeletonCount <= 0)
        {
            return;
        }

        var partial = &skel->PartialSkeletons[0];
        var pose = partial->GetHavokPose(0);
        if (pose == null || pose->Skeleton == null)
            return;

        var targetSkel = pose->Skeleton;
        var boneCount = Math.Min(pose->LocalPose.Length, Math.Min(targetSkel->Bones.Length, targetSkel->ReferencePose.Length));
        if (boneCount <= 0)
            return;

        var targetCode = partial->SkeletonResourceHandle != null
            ? ExtractSklbFullCode(partial->SkeletonResourceHandle->FileName.ToString())
            : null;

        CollectPartialControllerPapsLocked(partial);

        EnsureCapacity(ref _scratchCrossDriven, boneCount);
        Array.Clear(_scratchCrossDriven, 0, boneCount);

        var hasCrossControl = false;
        var maxCrossWeight = 0f;
        SklbSkeletonSnapshot? dominantSnap = null;
        var dominantWeight = -1f;

        var animSkelCount = partial->HavokAnimatedSkeletons.Length;
        for (var a = 0; a < animSkelCount; a++)
        {
            var animSkel = partial->GetHavokAnimatedSkeleton(a);
            if (animSkel == null)
                continue;

            for (var c = 0; c < animSkel->AnimationControls.Length; c++)
            {
                var ctrl = animSkel->AnimationControls[c].Value;
                if (ctrl == null || ctrl->Weight <= 0.001f || ctrl->Binding.ptr == null)
                    continue;

                if (ctrl->Mapper != null)
                    continue;

                var binding = ctrl->Binding.ptr;
                var papPath = _scratchCtrlToPapPath.TryGetValue((nint)ctrl, out var ctrlPapPath) && !string.IsNullOrEmpty(ctrlPapPath)
                    ? ctrlPapPath
                    : (TryGetCachedPapPathLocked(binding) ?? string.Empty);

                var origSkelName = binding->OriginalSkeletonName.String ?? string.Empty;
                var srcCode = ExtractSklbFullCode(origSkelName) ?? ExtractSklbFullCodeFromPapPath(papPath, allowIpc: false);

                var wasRemapped = _remappedBindings.ContainsKey((nint)binding);
                var differentCode = !string.IsNullOrEmpty(srcCode) &&
                                    !string.IsNullOrEmpty(targetCode) &&
                                    !string.Equals(srcCode, targetCode, StringComparison.OrdinalIgnoreCase);
                var isNativeOrCutscene =
                    papPath.StartsWith("chara/demihuman/", StringComparison.OrdinalIgnoreCase) ||
                    papPath.StartsWith("chara/monster/", StringComparison.OrdinalIgnoreCase) ||
                    (!string.IsNullOrEmpty(papPath) &&
                     (papPath.StartsWith("cut/", StringComparison.OrdinalIgnoreCase) ||
                      papPath.StartsWith("event/", StringComparison.OrdinalIgnoreCase)) &&
                     (string.IsNullOrEmpty(targetCode) || !string.Equals(srcCode, targetCode, StringComparison.OrdinalIgnoreCase)));

                if (!wasRemapped && !differentCode && !isNativeOrCutscene)
                    continue;

                hasCrossControl = true;
                var w = Math.Clamp(ctrl->Weight, 0f, 1f);
                if (w > maxCrossWeight)
                    maxCrossWeight = w;

                var snap = ResolveSourceSkeletonSnapshot(null, binding, meta, targetSkel->Bones.Length, cachedPapPath: papPath, allowIpcAndObjectTable: false);
                if (snap != null && w > dominantWeight)
                {
                    dominantWeight = w;
                    dominantSnap = snap;
                }

                var tracks = binding->TransformTrackToBoneIndices;
                var weights = ctrl->TransformTrackWeights;
                for (var t = 0; t < tracks.Length; t++)
                {
                    var boneIdx = tracks[t];
                    if (boneIdx >= 0 && boneIdx < boneCount && (t >= weights.Length || weights[t] > 0))
                        _scratchCrossDriven[boneIdx] = true;
                }
            }
        }

        if (!hasCrossControl)
            return;

        var tgtSnap = GetOrBuildTargetSnapshot(targetSkel, targetCode ?? string.Empty);

        // 1. Retarget rest-pose rotation offsets if source & target skeletons have different bone bind orientations
        if (dominantSnap is not null && NeedsRotationRetarget(dominantSnap, tgtSnap, (nint)targetSkel))
            RetargetCrossSkeletonRotations(pose, targetSkel, tgtSnap, dominantSnap, boneCount, maxCrossWeight);

        // 2. Preserve Human bone Translations & Scales on structural body bones so Demi-Human/Cutscene tracks
        //    never collapse limbs, squash spines, or shrink character proportions.
        for (var b = 0; b < boneCount; b++)
        {
            var local = pose->LocalPose[b];
            var refPose = targetSkel->ReferencePose[b];
            var boneName = tgtSnap.BoneNames[b];

            local.Scale = refPose.Scale;

            if (string.Equals(boneName, "n_root", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(boneName, "n_throw", StringComparison.OrdinalIgnoreCase))
            {
                pose->LocalPose[b] = local;
                continue;
            }

            if (string.Equals(boneName, "n_hara", StringComparison.OrdinalIgnoreCase))
            {
                if (dominantSnap is not null && dominantSnap.HaraIndex >= 0)
                {
                    var srcHaraRef = dominantSnap.RefTranslations[dominantSnap.HaraIndex];
                    var ratio = srcHaraRef.Y > 0.1f && refPose.Translation.Y > 0.1f
                        ? Math.Clamp(refPose.Translation.Y / srcHaraRef.Y, 0.5f, 2.5f)
                        : 1f;
                    local.Translation = new hkVector4f
                    {
                        X = refPose.Translation.X + (local.Translation.X - srcHaraRef.X) * ratio,
                        Y = refPose.Translation.Y + (local.Translation.Y - srcHaraRef.Y) * ratio,
                        Z = refPose.Translation.Z + (local.Translation.Z - srcHaraRef.Z) * ratio,
                        W = refPose.Translation.W,
                    };
                }
                else if (refPose.Translation.Y > 0.1f && local.Translation.Y < refPose.Translation.Y * 0.65f)
                {
                    local.Translation = new hkVector4f
                    {
                        X = local.Translation.X,
                        Y = refPose.Translation.Y * 0.85f,
                        Z = local.Translation.Z,
                        W = refPose.Translation.W,
                    };
                }

                pose->LocalPose[b] = local;
                continue;
            }

            if (!boneName.StartsWith("j_f_", StringComparison.OrdinalIgnoreCase))
                local.Translation = refPose.Translation;

            pose->LocalPose[b] = local;
        }

        pose->LocalInSync = 1;
        pose->ModelInSync = 0;
    }

    private unsafe void StabilizeConvertedFacePose(Skeleton* skel, ConvertedActorMeta meta)
    {
        if (skel->PartialSkeletons == null || skel->PartialSkeletonCount <= 1 || skel->Owner == null)
            return;

        var partial = &skel->PartialSkeletons[1];
        var pose = partial->GetHavokPose(0);
        if (pose == null || pose->Skeleton == null)
            return;

        var targetSkel = pose->Skeleton;
        var boneCount = Math.Min(pose->LocalPose.Length, Math.Min(targetSkel->Bones.Length, targetSkel->ReferencePose.Length));
        if (boneCount <= 0)
            return;

        var cb = (CharacterBase*)skel->Owner;
        var targetCode = partial->SkeletonResourceHandle != null
            ? ExtractSklbFullCode(partial->SkeletonResourceHandle->FileName.ToString())
            : null;

        CollectPartialControllerPapsLocked(partial);

        EnsureCapacity(ref _scratchFaceCrossDriven, boneCount);
        EnsureCapacity(ref _scratchFaceMappedSrcIdx, boneCount);
        EnsureCapacity(ref _scratchFaceBoneBestWeight, boneCount);
        EnsureCapacity(ref _scratchFaceBoneSnap, boneCount);
        EnsureCapacity(ref _scratchFaceBoneSrcIdx, boneCount);

        Array.Clear(_scratchFaceCrossDriven, 0, boneCount);
        Array.Fill(_scratchFaceMappedSrcIdx, -1, 0, boneCount);
        Array.Clear(_scratchFaceBoneBestWeight, 0, boneCount);
        Array.Clear(_scratchFaceBoneSnap, 0, boneCount);
        Array.Fill(_scratchFaceBoneSrcIdx, -1, 0, boneCount);

        var hasCrossControl = false;
        var maxCrossWeight = 0f;
        SklbSkeletonSnapshot? dominantSnap = null;
        var dominantWeight = -1f;

        var animSkelCount = partial->HavokAnimatedSkeletons.Length;
        for (var a = 0; a < animSkelCount; a++)
        {
            var animSkel = partial->GetHavokAnimatedSkeleton(a);
            if (animSkel == null)
                continue;

            for (var c = 0; c < animSkel->AnimationControls.Length; c++)
            {
                var ctrl = animSkel->AnimationControls[c].Value;
                if (ctrl == null || ctrl->Weight <= 0.001f || ctrl->Binding.ptr == null)
                    continue;

                if (ctrl->Mapper != null)
                    continue;

                var binding = ctrl->Binding.ptr;
                var papPath = _scratchCtrlToPapPath.TryGetValue((nint)ctrl, out var ctrlPapPath) && !string.IsNullOrEmpty(ctrlPapPath)
                    ? ctrlPapPath
                    : (TryGetCachedPapPathLocked(binding) ?? string.Empty);

                var origSkelName = binding->OriginalSkeletonName.String ?? string.Empty;
                var srcCode = ExtractSklbFullCode(origSkelName) ?? ExtractSklbFullCodeFromPapPath(papPath, allowIpc: false);

                var wasRemapped = _remappedBindings.TryGetValue((nint)binding, out var remapInfo);
                var differentCode = !string.IsNullOrEmpty(srcCode) &&
                                    !string.IsNullOrEmpty(targetCode) &&
                                    !string.Equals(srcCode, targetCode, StringComparison.OrdinalIgnoreCase);
                var isNativeOrCutscene =
                    papPath.StartsWith("chara/demihuman/", StringComparison.OrdinalIgnoreCase) ||
                    papPath.StartsWith("chara/monster/", StringComparison.OrdinalIgnoreCase) ||
                    (!string.IsNullOrEmpty(papPath) &&
                     (papPath.StartsWith("cut/", StringComparison.OrdinalIgnoreCase) ||
                      papPath.StartsWith("event/", StringComparison.OrdinalIgnoreCase)) &&
                     (string.IsNullOrEmpty(targetCode) || !string.Equals(srcCode, targetCode, StringComparison.OrdinalIgnoreCase)));

                if (!wasRemapped && !differentCode && !isNativeOrCutscene)
                    continue;

                hasCrossControl = true;
                var w = Math.Clamp(ctrl->Weight, 0f, 1f);
                if (w > maxCrossWeight)
                    maxCrossWeight = w;

                var snap = ResolveSourceSkeletonSnapshot(null, binding, meta, targetSkel->Bones.Length, partialIndex: 1, cachedPapPath: papPath, allowIpcAndObjectTable: false);
                if (snap != null && w > dominantWeight)
                {
                    dominantWeight = w;
                    dominantSnap = snap;
                }

                var tracks = binding->TransformTrackToBoneIndices;
                var weights = ctrl->TransformTrackWeights;
                for (var t = 0; t < tracks.Length; t++)
                {
                    var boneIdx = tracks[t];
                    if (boneIdx < 0 || boneIdx >= boneCount || (t < weights.Length && weights[t] == 0))
                        continue;

                    _scratchFaceCrossDriven[boneIdx] = true;
                    if (snap != null && w >= _scratchFaceBoneBestWeight[boneIdx])
                    {
                        var mappedSrc = -1;
                        if (wasRemapped && t < remapInfo.OriginalIndices.Length)
                        {
                            var ob = remapInfo.OriginalIndices[t];
                            if (ob >= 0 && ob < snap.BoneNames.Length)
                                mappedSrc = ob;
                        }

                        if (mappedSrc < 0 &&
                            boneIdx < targetSkel->Bones.Length &&
                            targetSkel->Bones[boneIdx].Name.String is { Length: > 0 } tbName &&
                            snap.IndexByName.TryGetValue(tbName, out var exactIdx))
                        {
                            mappedSrc = exactIdx;
                        }

                        if (mappedSrc >= 0)
                        {
                            _scratchFaceBoneBestWeight[boneIdx] = w;
                            _scratchFaceBoneSnap[boneIdx] = snap;
                            _scratchFaceBoneSrcIdx[boneIdx] = mappedSrc;
                        }
                    }
                }
            }
        }

        var weightedFaceBones = GetWeightedFaceBones(cb, meta.ObjectIndex, out var faceSig, allowIpc: false);
        var hasWeightedSubset = weightedFaceBones is { Count: > 0 };

        if (!hasCrossControl && !hasWeightedSubset)
            return;

        var tgtSnap = GetOrBuildTargetSnapshot(targetSkel, targetCode ?? string.Empty);
        var modified = false;

        if (hasCrossControl)
        {
            if (dominantSnap is not null)
            {
                var needsFaceRotRetarget = false;
                for (var b = 0; b < boneCount; b++)
                {
                    if (!_scratchFaceCrossDriven[b])
                        continue;

                    var boneSnap = _scratchFaceBoneSnap[b] ?? dominantSnap;
                    var s = _scratchFaceBoneSrcIdx[b];
                    if (s < 0 &&
                        !string.IsNullOrEmpty(tgtSnap.BoneNames[b]) &&
                        boneSnap.IndexByName.TryGetValue(tgtSnap.BoneNames[b], out var exactIdx))
                    {
                        s = exactIdx;
                        _scratchFaceBoneSnap[b] = boneSnap;
                        _scratchFaceBoneSrcIdx[b] = exactIdx;
                    }

                    _scratchFaceMappedSrcIdx[b] = s;

                    if (s >= 0 && s < boneSnap.RefHeadRotations.Length &&
                        IsFacialBoneName(tgtSnap.BoneNames[b]))
                    {
                        var dot = MathF.Abs(Quaternion.Dot(boneSnap.RefHeadRotations[s], tgtSnap.RefHeadRotations[b]));
                        if (dot < 0.9995f)
                            needsFaceRotRetarget = true;
                    }
                }

                if (needsFaceRotRetarget)
                {
                    RetargetCrossSkeletonRotations(
                        pose,
                        targetSkel,
                        tgtSnap,
                        dominantSnap,
                        boneCount,
                        maxCrossWeight,
                        _scratchFaceCrossDriven,
                        _scratchFaceMappedSrcIdx,
                        useHeadSpace: true,
                        perBoneSrcSnaps: _scratchFaceBoneSnap);
                    modified = true;
                }
            }

            const float maxFaceDelta = 0.06f;
            for (var b = 0; b < boneCount; b++)
            {
                if (!_scratchFaceCrossDriven[b])
                    continue;

                var local = pose->LocalPose[b];
                var refPose = targetSkel->ReferencePose[b];
                var boneName = tgtSnap.BoneNames[b];
                local.Scale = refPose.Scale;

                if (string.Equals(boneName, "n_root", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(boneName, "n_throw", StringComparison.OrdinalIgnoreCase))
                {
                    pose->LocalPose[b] = local;
                    modified = true;
                    continue;
                }

                if (!IsFacialBoneName(boneName))
                {
                    local.Translation = refPose.Translation;
                    pose->LocalPose[b] = local;
                    modified = true;
                    continue;
                }

                var animTrans = new Vector3(local.Translation.X, local.Translation.Y, local.Translation.Z);
                var tgtRefTrans = new Vector3(refPose.Translation.X, refPose.Translation.Y, refPose.Translation.Z);
                Vector3 delta;

                var boneSnap = _scratchFaceBoneSnap[b] ?? dominantSnap;
                var srcIdx = _scratchFaceMappedSrcIdx[b];
                if (boneSnap is not null && srcIdx >= 0 && srcIdx < boneSnap.RefTranslations.Length)
                {
                    delta = animTrans - boneSnap.RefTranslations[srcIdx];
                    var sp = boneSnap.ParentIndices[srcIdx];
                    var tp = tgtSnap.ParentIndices[b];
                    var sParentRot = sp >= 0 && sp < boneSnap.RefHeadRotations.Length ? boneSnap.RefHeadRotations[sp] : Quaternion.Identity;
                    var tParentRot = tp >= 0 && tp < tgtSnap.RefHeadRotations.Length ? tgtSnap.RefHeadRotations[tp] : Quaternion.Identity;
                    var frameConv = Quaternion.Normalize(Quaternion.Conjugate(tParentRot) * sParentRot);
                    delta = Vector3.Transform(delta, frameConv);
                }
                else
                {
                    delta = animTrans - tgtRefTrans;
                }

                var lenSq = delta.LengthSquared();
                if (float.IsNaN(lenSq) || float.IsInfinity(lenSq))
                    delta = Vector3.Zero;
                else if (lenSq > maxFaceDelta * maxFaceDelta)
                    delta = Vector3.Normalize(delta) * maxFaceDelta;

                if (maxCrossWeight < 0.999f)
                    delta *= maxCrossWeight;

                var finalTrans = tgtRefTrans + delta;
                local.Translation = new hkVector4f
                {
                    X = finalTrans.X,
                    Y = finalTrans.Y,
                    Z = finalTrans.Z,
                    W = refPose.Translation.W,
                };
                pose->LocalPose[b] = local;
                modified = true;
            }
        }

        if (hasWeightedSubset && weightedFaceBones is not null)
        {
            var foldMap = GetOrBuildWeightedFaceFoldMap(targetSkel, tgtSnap, weightedFaceBones, faceSig);
            if (foldMap is { HasAnyFoldableBone: true })
                modified |= FoldUnweightedFacialBonesIntoWeighted(pose, targetSkel, tgtSnap, foldMap, boneCount);
        }

        if (modified)
        {
            pose->LocalInSync = 1;
            pose->ModelInSync = 0;
        }
    }

    private unsafe bool FoldUnweightedFacialBonesIntoWeighted(
        hkaPose* pose,
        hkaSkeleton* targetSkel,
        SklbSkeletonSnapshot tgtSnap,
        WeightedFaceFoldMap foldMap,
        int boneCount)
    {
        EnsureCapacity(ref _scratchFoldTransSum, boneCount);
        EnsureCapacity(ref _scratchFoldRotSum, boneCount);
        EnsureCapacity(ref _scratchFoldCount, boneCount);
        EnsureCapacity(ref _scratchFoldChildTransSum, boneCount);
        EnsureCapacity(ref _scratchFoldChildRotSum, boneCount);
        EnsureCapacity(ref _scratchFoldChildCount, boneCount);

        Array.Clear(_scratchFoldTransSum, 0, boneCount);
        Array.Clear(_scratchFoldRotSum, 0, boneCount);
        Array.Clear(_scratchFoldCount, 0, boneCount);
        Array.Clear(_scratchFoldChildTransSum, 0, boneCount);
        Array.Clear(_scratchFoldChildRotSum, 0, boneCount);
        Array.Clear(_scratchFoldChildCount, 0, boneCount);

        var foldCountMax = Math.Min(boneCount, foldMap.FoldTargetIndex.Length);
        var anyFolded = false;

        for (var u = 0; u < foldCountMax; u++)
        {
            var w = foldMap.FoldTargetIndex[u];
            if (w < 0 || w >= boneCount)
                continue;

            var local = pose->LocalPose[u];
            var refPose = targetSkel->ReferencePose[u];

            var transDeltaLocal = new Vector3(
                local.Translation.X - refPose.Translation.X,
                local.Translation.Y - refPose.Translation.Y,
                local.Translation.Z - refPose.Translation.Z);

            var qLocal = new Quaternion(local.Rotation.X, local.Rotation.Y, local.Rotation.Z, local.Rotation.W);
            var qRef = new Quaternion(refPose.Rotation.X, refPose.Rotation.Y, refPose.Rotation.Z, refPose.Rotation.W);
            qLocal = qLocal.LengthSquared() < 0.0001f ? Quaternion.Identity : Quaternion.Normalize(qLocal);
            qRef = qRef.LengthSquared() < 0.0001f ? Quaternion.Identity : Quaternion.Normalize(qRef);
            var rotDeltaLocal = Quaternion.Normalize(qLocal * Quaternion.Conjugate(qRef));
            if (rotDeltaLocal.W < 0f)
                rotDeltaLocal = -rotDeltaLocal;

            var hasTrans = transDeltaLocal.LengthSquared() > 4e-8f &&
                           float.IsFinite(transDeltaLocal.X) &&
                           float.IsFinite(transDeltaLocal.Y) &&
                           float.IsFinite(transDeltaLocal.Z);
            var hasRot = rotDeltaLocal.W < 0.99999f &&
                         float.IsFinite(rotDeltaLocal.W);

            // Clear unweighted bone to ReferencePose regardless so stray motion does not interfere
            pose->LocalPose[u] = refPose;

            if (!hasTrans && !hasRot)
                continue;

            var pu = tgtSnap.ParentIndices[u];
            var puHeadRot = pu >= 0 && pu < tgtSnap.RefHeadRotations.Length ? tgtSnap.RefHeadRotations[pu] : Quaternion.Identity;

            var transHead = hasTrans ? Vector3.Transform(transDeltaLocal, puHeadRot) : Vector3.Zero;
            var rotHead = hasRot
                ? Quaternion.Normalize(puHeadRot * rotDeltaLocal * Quaternion.Conjugate(puHeadRot))
                : Quaternion.Identity;
            if (rotHead.W < 0f)
                rotHead = -rotHead;

            if (foldMap.IsChildOfTarget[u])
            {
                _scratchFoldChildTransSum[w] += transHead;
                if (_scratchFoldChildCount[w] == 0)
                    _scratchFoldChildRotSum[w] = rotHead;
                else
                {
                    if (Quaternion.Dot(_scratchFoldChildRotSum[w], rotHead) < 0f)
                        rotHead = -rotHead;
                    _scratchFoldChildRotSum[w] += rotHead;
                }
                _scratchFoldChildCount[w]++;
            }
            else
            {
                _scratchFoldTransSum[w] += transHead;
                if (_scratchFoldCount[w] == 0)
                    _scratchFoldRotSum[w] = rotHead;
                else
                {
                    if (Quaternion.Dot(_scratchFoldRotSum[w], rotHead) < 0f)
                        rotHead = -rotHead;
                    _scratchFoldRotSum[w] += rotHead;
                }
                _scratchFoldCount[w]++;
            }

            anyFolded = true;
        }

        if (!anyFolded)
            return false;

        const float maxFaceDelta = 0.06f;
        for (var w = 0; w < boneCount; w++)
        {
            var sibCount = _scratchFoldCount[w];
            var childCount = _scratchFoldChildCount[w];
            if (sibCount == 0 && childCount == 0)
                continue;

            var localW = pose->LocalPose[w];
            var refW = targetSkel->ReferencePose[w];
            var pw = tgtSnap.ParentIndices[w];
            var pwHeadRot = pw >= 0 && pw < tgtSnap.RefHeadRotations.Length ? tgtSnap.RefHeadRotations[pw] : Quaternion.Identity;
            var invPwHeadRot = Quaternion.Conjugate(pwHeadRot);

            var curTransDelta = new Vector3(
                localW.Translation.X - refW.Translation.X,
                localW.Translation.Y - refW.Translation.Y,
                localW.Translation.Z - refW.Translation.Z);
            var qCurLocal = new Quaternion(localW.Rotation.X, localW.Rotation.Y, localW.Rotation.Z, localW.Rotation.W);
            var qRefW = new Quaternion(refW.Rotation.X, refW.Rotation.Y, refW.Rotation.Z, refW.Rotation.W);
            qCurLocal = qCurLocal.LengthSquared() < 0.0001f ? Quaternion.Identity : Quaternion.Normalize(qCurLocal);
            qRefW = qRefW.LengthSquared() < 0.0001f ? Quaternion.Identity : Quaternion.Normalize(qRefW);
            var curRotDeltaLocal = Quaternion.Normalize(qCurLocal * Quaternion.Conjugate(qRefW));
            if (curRotDeltaLocal.W < 0f)
                curRotDeltaLocal = -curRotDeltaLocal;

            var curHasTrans = curTransDelta.LengthSquared() > 4e-8f;
            var curHasRot = curRotDeltaLocal.W < 0.99999f;

            var curTransHead = curHasTrans ? Vector3.Transform(curTransDelta, pwHeadRot) : Vector3.Zero;
            var curRotHead = curHasRot
                ? Quaternion.Normalize(pwHeadRot * curRotDeltaLocal * invPwHeadRot)
                : Quaternion.Identity;
            if (curRotHead.W < 0f)
                curRotHead = -curRotHead;

            var combinedTransHead = curTransHead;
            var combinedRotHead = curRotHead;

            // Blend sibling sub-bones into target bone (include direct motion in denominator when active)
            if (sibCount > 0)
            {
                if (curHasTrans || curHasRot)
                {
                    var denom = sibCount + 1f;
                    combinedTransHead = (curTransHead + _scratchFoldTransSum[w]) / denom;
                    var qSum = curRotHead + _scratchFoldRotSum[w];
                    combinedRotHead = qSum.LengthSquared() > 1e-6f ? Quaternion.Normalize(qSum) : curRotHead;
                }
                else
                {
                    combinedTransHead = _scratchFoldTransSum[w] / sibCount;
                    var qSum = _scratchFoldRotSum[w];
                    combinedRotHead = qSum.LengthSquared() > 1e-6f ? Quaternion.Normalize(qSum) : Quaternion.Identity;
                }
            }

            // Compose child bone motion cleanly on top of parent weighted bone (e.g. hitomi iris under eye)
            if (childCount > 0)
            {
                var childTrans = _scratchFoldChildTransSum[w] / childCount;
                var childRot = _scratchFoldChildRotSum[w].LengthSquared() > 1e-6f
                    ? Quaternion.Normalize(_scratchFoldChildRotSum[w])
                    : Quaternion.Identity;
                combinedTransHead += childTrans;
                combinedRotHead = Quaternion.Normalize(combinedRotHead * childRot);
            }

            var finalTransDeltaLocal = Vector3.Transform(combinedTransHead, invPwHeadRot);
            var deltaLenSq = finalTransDeltaLocal.LengthSquared();
            if (!float.IsFinite(deltaLenSq))
                finalTransDeltaLocal = Vector3.Zero;
            else if (deltaLenSq > maxFaceDelta * maxFaceDelta)
                finalTransDeltaLocal = Vector3.Normalize(finalTransDeltaLocal) * maxFaceDelta;

            localW.Translation = new hkVector4f
            {
                X = refW.Translation.X + finalTransDeltaLocal.X,
                Y = refW.Translation.Y + finalTransDeltaLocal.Y,
                Z = refW.Translation.Z + finalTransDeltaLocal.Z,
                W = refW.Translation.W,
            };

            var finalRotDeltaLocal = Quaternion.Normalize(invPwHeadRot * combinedRotHead * pwHeadRot);
            var finalLocalRot = Quaternion.Normalize(finalRotDeltaLocal * qRefW);
            if (Quaternion.Dot(finalLocalRot, qCurLocal) < 0f)
                finalLocalRot = -finalLocalRot;

            localW.Rotation = new hkQuaternionf
            {
                X = finalLocalRot.X,
                Y = finalLocalRot.Y,
                Z = finalLocalRot.Z,
                W = finalLocalRot.W,
            };

            pose->LocalPose[w] = localW;
        }

        return true;
    }

    private unsafe void RetargetCrossSkeletonRotations(
        hkaPose* pose,
        hkaSkeleton* targetSkel,
        SklbSkeletonSnapshot tgtSnap,
        SklbSkeletonSnapshot srcSnap,
        int boneCount,
        float crossWeight,
        bool[]? drivenMask = null,
        int[]? explicitMappedSrc = null,
        bool useHeadSpace = false,
        SklbSkeletonSnapshot?[]? perBoneSrcSnaps = null)
    {
        var srcCount = srcSnap.BoneNames.Length;
        if (srcCount <= 0 || boneCount <= 0)
            return;

        drivenMask ??= _scratchCrossDriven;

        EnsureCapacity(ref _scratchMappedSrcIdx, boneCount);
        EnsureCapacity(ref _scratchTgtSampledLocal, boneCount);
        EnsureCapacity(ref _scratchTgtAnimModel, boneCount);
        EnsureCapacity(ref _scratchTgtState, boneCount);

        EnsureCapacity(ref _scratchSrcAnimLocal, srcCount);
        EnsureCapacity(ref _scratchSrcAnimModel, srcCount);
        EnsureCapacity(ref _scratchSrcState, srcCount);

        Array.Copy(srcSnap.RefRotations, _scratchSrcAnimLocal, srcCount);
        Array.Clear(_scratchSrcState, 0, srcCount);
        Array.Clear(_scratchTgtState, 0, boneCount);

        var tgtRefModels = useHeadSpace ? tgtSnap.RefHeadRotations : tgtSnap.RefModelRotations;
        var srcRefModels = useHeadSpace ? srcSnap.RefHeadRotations : srcSnap.RefModelRotations;

        for (var b = 0; b < boneCount; b++)
        {
            var r = pose->LocalPose[b].Rotation;
            var q = new Quaternion(r.X, r.Y, r.Z, r.W);
            q = q.LengthSquared() < 0.0001f ? Quaternion.Identity : Quaternion.Normalize(q);
            _scratchTgtSampledLocal[b] = q;

            var bSrcSnap = perBoneSrcSnaps is not null && b < perBoneSrcSnaps.Length && perBoneSrcSnaps[b] is not null
                ? perBoneSrcSnaps[b]!
                : srcSnap;

            var mappedSrc = -1;
            if (drivenMask[b])
            {
                if (explicitMappedSrc is not null && b < explicitMappedSrc.Length && explicitMappedSrc[b] >= 0 && explicitMappedSrc[b] < bSrcSnap.BoneNames.Length)
                    mappedSrc = explicitMappedSrc[b];
                else if (!string.IsNullOrEmpty(tgtSnap.BoneNames[b]) && bSrcSnap.IndexByName.TryGetValue(tgtSnap.BoneNames[b], out var exactIdx))
                    mappedSrc = exactIdx;
            }

            if (mappedSrc >= 0)
            {
                _scratchMappedSrcIdx[b] = mappedSrc;
                if (ReferenceEquals(bSrcSnap, srcSnap) && mappedSrc < srcCount)
                    _scratchSrcAnimLocal[mappedSrc] = q;
            }
            else
            {
                _scratchMappedSrcIdx[b] = -1;
            }
        }

        Quaternion EvalSrcModel(int s)
        {
            if (_scratchSrcState[s] == 2) return _scratchSrcAnimModel[s];
            if (_scratchSrcState[s] == 1) return _scratchSrcAnimLocal[s];
            if (useHeadSpace && s == srcSnap.KaoIndex)
            {
                _scratchSrcAnimModel[s] = Quaternion.Identity;
                _scratchSrcState[s] = 2;
                return Quaternion.Identity;
            }

            _scratchSrcState[s] = 1;

            var p = srcSnap.ParentIndices[s];
            var q = p >= 0 && p < srcCount && p != s
                ? Quaternion.Normalize(EvalSrcModel(p) * _scratchSrcAnimLocal[s])
                : _scratchSrcAnimLocal[s];

            _scratchSrcAnimModel[s] = q;
            _scratchSrcState[s] = 2;
            return q;
        }

        Quaternion GetNonDrivenAncestorDelta(int b)
        {
            var p = tgtSnap.ParentIndices[b];
            if (p < 0 || p >= boneCount || p == b)
                return Quaternion.Identity;
            if (useHeadSpace && p == tgtSnap.KaoIndex)
                return Quaternion.Identity;
            if (_scratchMappedSrcIdx[p] < 0)
                return EvalTgtModel(p) * Quaternion.Conjugate(tgtRefModels[p]);
            return GetNonDrivenAncestorDelta(p);
        }

        Quaternion EvalTgtModel(int b)
        {
            if (_scratchTgtState[b] == 2) return _scratchTgtAnimModel[b];
            if (_scratchTgtState[b] == 1) return _scratchTgtSampledLocal[b];
            if (useHeadSpace && b == tgtSnap.KaoIndex)
            {
                _scratchTgtAnimModel[b] = Quaternion.Identity;
                _scratchTgtState[b] = 2;
                return Quaternion.Identity;
            }

            _scratchTgtState[b] = 1;

            var p = tgtSnap.ParentIndices[b];
            var hasParent = p >= 0 && p < boneCount && p != b;
            var parentModel = hasParent ? EvalTgtModel(p) : Quaternion.Identity;

            var srcIdx = _scratchMappedSrcIdx[b];
            Quaternion qModel;
            if (srcIdx >= 0)
            {
                var bSrcSnap = perBoneSrcSnaps is not null && b < perBoneSrcSnaps.Length && perBoneSrcSnaps[b] is not null
                    ? perBoneSrcSnaps[b]!
                    : srcSnap;

                Quaternion qWorldDelta;
                if (ReferenceEquals(bSrcSnap, srcSnap))
                {
                    var qSrcAnimModel = EvalSrcModel(srcIdx);
                    qWorldDelta = qSrcAnimModel * Quaternion.Conjugate(srcRefModels[srcIdx]);
                }
                else
                {
                    var bSrcRefs = useHeadSpace ? bSrcSnap.RefHeadRotations : bSrcSnap.RefModelRotations;
                    var sp = bSrcSnap.ParentIndices[srcIdx];
                    var spRot = sp >= 0 && sp < bSrcRefs.Length ? bSrcRefs[sp] : Quaternion.Identity;
                    var qSrcAnimModel = Quaternion.Normalize(spRot * _scratchTgtSampledLocal[b]);
                    qWorldDelta = qSrcAnimModel * Quaternion.Conjugate(bSrcRefs[srcIdx]);
                }

                var qAncDelta = GetNonDrivenAncestorDelta(b);
                qModel = Quaternion.Normalize(qAncDelta * qWorldDelta * tgtRefModels[b]);
            }
            else
            {
                qModel = hasParent
                    ? Quaternion.Normalize(parentModel * _scratchTgtSampledLocal[b])
                    : _scratchTgtSampledLocal[b];
            }

            _scratchTgtAnimModel[b] = qModel;
            _scratchTgtState[b] = 2;
            return qModel;
        }

        for (var b = 0; b < boneCount; b++)
            EvalTgtModel(b);

        for (var b = 0; b < boneCount; b++)
        {
            if (_scratchMappedSrcIdx[b] < 0)
                continue;

            var p = tgtSnap.ParentIndices[b];
            var parentModel = p >= 0 && p < boneCount && p != b ? _scratchTgtAnimModel[p] : Quaternion.Identity;
            var qNewLocal = Quaternion.Normalize(Quaternion.Conjugate(parentModel) * _scratchTgtAnimModel[b]);

            if (Quaternion.Dot(qNewLocal, _scratchTgtSampledLocal[b]) < 0f)
                qNewLocal = -qNewLocal;

            if (crossWeight < 0.999f)
                qNewLocal = Quaternion.Normalize(Quaternion.Slerp(_scratchTgtSampledLocal[b], qNewLocal, crossWeight));

            var local = pose->LocalPose[b];
            local.Rotation = new hkQuaternionf
            {
                X = qNewLocal.X,
                Y = qNewLocal.Y,
                Z = qNewLocal.Z,
                W = qNewLocal.W,
            };
            pose->LocalPose[b] = local;
        }
    }

    private bool NeedsRotationRetarget(SklbSkeletonSnapshot src, SklbSkeletonSnapshot tgt, nint tgtSkelPtr)
    {
        var key = (src, tgtSkelPtr);
        if (_retargetNeededCache.TryGetValue(key, out var needed))
            return needed;

        var diffFound = false;
        for (var b = 0; b < tgt.BoneNames.Length; b++)
        {
            var name = tgt.BoneNames[b];
            if (string.IsNullOrEmpty(name) ||
                string.Equals(name, "n_root", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "n_throw", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("j_f_", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (src.IndexByName.TryGetValue(name, out var s))
            {
                var dot = MathF.Abs(Quaternion.Dot(src.RefModelRotations[s], tgt.RefModelRotations[b]));
                if (dot < 0.9995f)
                {
                    diffFound = true;
                    break;
                }
            }
        }

        if (_retargetNeededCache.Count > 256)
            _retargetNeededCache.Clear();
        _retargetNeededCache[key] = diffFound;
        return diffFound;
    }

    private unsafe SklbSkeletonSnapshot GetOrBuildTargetSnapshot(hkaSkeleton* targetSkel, string code)
    {
        var ptr = (nint)targetSkel;
        if (_targetSnapshotCache.TryGetValue(ptr, out var cached) && cached.BoneNames.Length == targetSkel->Bones.Length)
            return cached;

        var snap = BuildSnapshotFromHkaSkeleton(targetSkel, code);
        if (_targetSnapshotCache.Count > 128)
            _targetSnapshotCache.Clear();
        _targetSnapshotCache[ptr] = snap;
        _retargetNeededCache.Clear();
        return snap;
    }

    private static void EnsureCapacity<T>(ref T[] arr, int needed)
    {
        if (arr.Length < needed)
            arr = new T[Math.Max(needed, 256)];
    }

    private unsafe bool HasConflictingUnconvertedActorUsingBinding(
        nint bindingPtr,
        nint targetSkeletonPtr)
    {
        if (bindingPtr == nint.Zero)
            return false;

        bool CheckDrawObj(CSGameObject* csObj)
        {
            if (csObj == null)
                return false;

            var drawObj = csObj->DrawObject;
            var drawPtr = (nint)drawObj;
            if (drawObj == null || drawObj->GetObjectType() != ObjectType.CharacterBase)
                return false;

            if (_dyingDrawObjs.Contains(drawPtr) || _convertedActorsByDrawObj.ContainsKey(drawPtr))
                return false;

            var cb = (CharacterBase*)drawObj;
            if (cb->Skeleton == null || cb->Skeleton->PartialSkeletons == null)
                return false;

            for (var p = 0; p < cb->Skeleton->PartialSkeletonCount; p++)
            {
                var partial = &cb->Skeleton->PartialSkeletons[p];
                var pose = partial->GetHavokPose(0);
                if (pose == null || (nint)pose->Skeleton == targetSkeletonPtr)
                    continue;

                foreach (var acPtr in partial->AnimationControllersFixed)
                {
                    var ac = acPtr.Value;
                    if (ac != null && ac->HavokAnimationControl != null && (nint)ac->HavokAnimationControl->Binding.ptr == bindingPtr)
                        return true;
                }

                foreach (var acPtr in partial->AnimationControllersEasingOutFixed)
                {
                    var ac = acPtr.Value;
                    if (ac != null && ac->HavokAnimationControl != null && (nint)ac->HavokAnimationControl->Binding.ptr == bindingPtr)
                        return true;
                }

                for (var a = 0; a < partial->HavokAnimatedSkeletons.Length; a++)
                {
                    var animSkel = partial->GetHavokAnimatedSkeleton(a);
                    if (animSkel == null)
                        continue;
                    for (var c = 0; c < animSkel->AnimationControls.Length; c++)
                    {
                        var ac = animSkel->AnimationControls[c].Value;
                        if (ac != null && (nint)ac->Binding.ptr == bindingPtr)
                            return true;
                    }
                }
            }

            return false;
        }

        var gom = CSGameObjectManager.Instance();
        if (gom != null)
        {
            var sorted = gom->Objects.IndexSorted;
            for (var i = 0; i < sorted.Length; i++)
            {
                if (CheckDrawObj(sorted[i].Value))
                    return true;
            }
        }

        var com = CSClientObjectManager.Instance();
        if (com != null)
        {
            var bcs = com->BattleCharas;
            for (var i = 0; i < bcs.Length; i++)
            {
                if (CheckDrawObj((CSGameObject*)bcs[i].BattleChara))
                    return true;
            }
        }

        return false;
    }

    private enum FacialSemanticCategory
    {
        None = 0,
        Eye,
        UpperEyelid,
        LowerEyelid,
        AnyEyelid,
        Eyebrow,
        UpperLip,
        LowerLip,
        CornerMouth,
        Jaw,
        Cheek,
        Nose,
        Teeth,
        Tongue,
    }

    private static bool IsFacialBoneName(string? boneName) =>
        !string.IsNullOrWhiteSpace(boneName) &&
        (boneName.StartsWith("j_f_", StringComparison.OrdinalIgnoreCase) ||
         string.Equals(boneName, "j_ago", StringComparison.OrdinalIgnoreCase));

    private static bool IsTeethOrTongueBone(string? boneName)
    {
        if (string.IsNullOrWhiteSpace(boneName))
            return false;
        return boneName.Contains("_ha_", StringComparison.OrdinalIgnoreCase) ||
               boneName.EndsWith("_ha", StringComparison.OrdinalIgnoreCase) ||
               boneName.Contains("bero", StringComparison.OrdinalIgnoreCase) ||
               boneName.Contains("shita", StringComparison.OrdinalIgnoreCase);
    }

    private static int GetFacialSide(string boneName)
    {
        if (boneName.EndsWith("_l", StringComparison.OrdinalIgnoreCase))
            return -1;
        if (boneName.EndsWith("_r", StringComparison.OrdinalIgnoreCase))
            return 1;
        return 0;
    }

    private static FacialSemanticCategory GetFacialCategory(string boneName)
    {
        if (string.IsNullOrWhiteSpace(boneName))
            return FacialSemanticCategory.None;

        if (boneName.Contains("_ha_", StringComparison.OrdinalIgnoreCase) || boneName.EndsWith("_ha", StringComparison.OrdinalIgnoreCase))
            return FacialSemanticCategory.Teeth;
        if (boneName.Contains("bero", StringComparison.OrdinalIgnoreCase) || boneName.Contains("shita", StringComparison.OrdinalIgnoreCase))
            return FacialSemanticCategory.Tongue;

        if (boneName.Contains("mabup", StringComparison.OrdinalIgnoreCase) ||
            boneName.Contains("umeyelid", StringComparison.OrdinalIgnoreCase) ||
            boneName.Contains("u_eyelid", StringComparison.OrdinalIgnoreCase))
            return FacialSemanticCategory.UpperEyelid;

        if (boneName.Contains("mabdn", StringComparison.OrdinalIgnoreCase) ||
            boneName.Contains("dmeyelid", StringComparison.OrdinalIgnoreCase) ||
            boneName.Contains("d_eyelid", StringComparison.OrdinalIgnoreCase) ||
            boneName.Contains("memoto", StringComparison.OrdinalIgnoreCase) ||
            boneName.Contains("mejiri", StringComparison.OrdinalIgnoreCase))
            return FacialSemanticCategory.LowerEyelid;

        if (boneName.Contains("mab", StringComparison.OrdinalIgnoreCase) ||
            boneName.Contains("eyelid", StringComparison.OrdinalIgnoreCase))
            return FacialSemanticCategory.AnyEyelid;

        if (boneName.Contains("eye", StringComparison.OrdinalIgnoreCase) ||
            boneName.Contains("hitomi", StringComparison.OrdinalIgnoreCase) ||
            boneName.Contains("eyepuru", StringComparison.OrdinalIgnoreCase))
            return FacialSemanticCategory.Eye;

        if (boneName.Contains("mayu", StringComparison.OrdinalIgnoreCase) ||
            boneName.Contains("miken", StringComparison.OrdinalIgnoreCase))
            return FacialSemanticCategory.Eyebrow;

        if (boneName.Contains("ulip", StringComparison.OrdinalIgnoreCase) ||
            boneName.Contains("uslip", StringComparison.OrdinalIgnoreCase) ||
            boneName.Contains("u_lip", StringComparison.OrdinalIgnoreCase))
            return FacialSemanticCategory.UpperLip;

        if (boneName.Contains("dlip", StringComparison.OrdinalIgnoreCase) ||
            boneName.Contains("dslip", StringComparison.OrdinalIgnoreCase) ||
            boneName.Contains("d_lip", StringComparison.OrdinalIgnoreCase))
            return FacialSemanticCategory.LowerLip;

        if (boneName.Contains("kuchi", StringComparison.OrdinalIgnoreCase) ||
            boneName.Contains("lip", StringComparison.OrdinalIgnoreCase))
            return FacialSemanticCategory.CornerMouth;

        if (boneName.Contains("ago", StringComparison.OrdinalIgnoreCase) ||
            boneName.Contains("hige", StringComparison.OrdinalIgnoreCase))
            return FacialSemanticCategory.Jaw;

        if (boneName.Contains("hoho", StringComparison.OrdinalIgnoreCase) ||
            boneName.Contains("face_", StringComparison.OrdinalIgnoreCase))
            return FacialSemanticCategory.Cheek;

        if (boneName.Contains("hana", StringComparison.OrdinalIgnoreCase))
            return FacialSemanticCategory.Nose;

        return FacialSemanticCategory.None;
    }

    private static bool IsSecondaryFacialTrackName(string boneName)
    {
        return boneName.Contains("_02", StringComparison.OrdinalIgnoreCase) ||
               boneName.Contains("_03", StringComparison.OrdinalIgnoreCase) ||
               boneName.Contains("_b", StringComparison.OrdinalIgnoreCase) ||
               boneName.Contains("eyepuru", StringComparison.OrdinalIgnoreCase);
    }

    private static readonly string[][] FacialBoneAliasGroups =
    [
        // Eyes & pupils (side-strict _l / _r)
        ["j_f_eye_l", "j_f_dm_eye_l", "j_f_hitomi_l", "j_f_dm_hitomi_l", "j_f_eyepuru_l", "j_f_dm_eyepuru_l"],
        ["j_f_eye_r", "j_f_dm_eye_r", "j_f_hitomi_r", "j_f_dm_hitomi_r", "j_f_eyepuru_r", "j_f_dm_eyepuru_r"],

        // Upper eyelids (side-strict _l / _r)
        ["j_f_mabup_l", "j_f_dm_mabup_l", "j_f_umeyelid_l", "j_f_mabup_01_l", "j_f_dm_mabup_01_l", "j_f_mabup_02in_l", "j_f_dm_mabup_02in_l", "j_f_mabup_02out_l", "j_f_dm_mabup_02out_l", "j_f_mabup_03in_l", "j_f_mabup_03out_l", "j_f_mab_l", "j_f_dm_mab_l"],
        ["j_f_mabup_r", "j_f_dm_mabup_r", "j_f_umeyelid_r", "j_f_mabup_01_r", "j_f_dm_mabup_01_r", "j_f_mabup_02in_r", "j_f_dm_mabup_02in_r", "j_f_mabup_02out_r", "j_f_dm_mabup_02out_r", "j_f_mabup_03in_r", "j_f_mabup_03out_r", "j_f_mab_r", "j_f_dm_mab_r"],

        // Lower eyelids (side-strict _l / _r)
        ["j_f_mabdn_l", "j_f_dm_mabdn_l", "j_f_dmeyelid_l", "j_f_mabdn_01_l", "j_f_dm_mabdn_01_l", "j_f_mabdn_02in_l", "j_f_dm_mabdn_02in_l", "j_f_mabdn_02out_l", "j_f_dm_mabdn_02out_l", "j_f_mabdn_03in_l", "j_f_mabdn_03out_l", "j_f_memoto_l", "j_f_dm_memoto_l", "j_f_mejiri_l", "j_f_dm_mejiri_l", "j_f_mab_l"],
        ["j_f_mabdn_r", "j_f_dm_mabdn_r", "j_f_dmeyelid_r", "j_f_mabdn_01_r", "j_f_dm_mabdn_01_r", "j_f_mabdn_02in_r", "j_f_dm_mabdn_02in_r", "j_f_mabdn_02out_r", "j_f_dm_mabdn_02out_r", "j_f_mabdn_03in_r", "j_f_mabdn_03out_r", "j_f_memoto_r", "j_f_dm_memoto_r", "j_f_mejiri_r", "j_f_dm_mejiri_r", "j_f_mab_r"],

        // Eyebrows & glabella (side-strict _l / _r / center)
        ["j_f_mayu_l", "j_f_dm_mayu_l", "j_f_mmayu_l", "j_f_dm_mmayu_l", "j_f_mayu_01_l", "j_f_dm_mayu_01_l", "j_f_mayu_02_l", "j_f_dm_mayu_02_l", "j_f_mayu_03_l", "j_f_dm_mayu_03_l", "j_f_mayugashira_l", "j_f_mayujiri_l", "j_f_miken_l", "j_f_dm_miken_l"],
        ["j_f_mayu_r", "j_f_dm_mayu_r", "j_f_mmayu_r", "j_f_dm_mmayu_r", "j_f_mayu_01_r", "j_f_dm_mayu_01_r", "j_f_mayu_02_r", "j_f_dm_mayu_02_r", "j_f_mayu_03_r", "j_f_dm_mayu_03_r", "j_f_mayugashira_r", "j_f_mayujiri_r", "j_f_miken_r", "j_f_dm_miken_r"],
        ["j_f_miken", "j_f_dm_miken"],

        // Cheeks & nose
        ["j_f_hoho_l", "j_f_dm_hoho_l", "j_f_uhoho_l", "j_f_dm_uhoho_l", "j_f_dhoho_l", "j_f_dm_dhoho_l", "j_f_hoho_01_l", "j_f_hoho_02_l", "j_f_face_l", "j_f_hohobone_l"],
        ["j_f_hoho_r", "j_f_dm_hoho_r", "j_f_uhoho_r", "j_f_dm_uhoho_r", "j_f_dhoho_r", "j_f_dm_dhoho_r", "j_f_hoho_01_r", "j_f_hoho_02_r", "j_f_face_r", "j_f_hohobone_r"],
        ["j_f_hana", "j_f_dm_hana"],
        ["j_f_hana_l", "j_f_dm_hana_l"],
        ["j_f_hana_r", "j_f_dm_hana_r"],

        // Mouth corners & lateral lips (side-strict _l / _r, falling back to weighted center lips only when no lateral bone is weighted)
        ["j_f_kuchikaku_l", "j_f_dm_kuchikaku_l", "j_f_kuchi_l", "j_f_dm_kuchi_l", "j_f_lip_l", "j_f_dm_lip_l", "j_f_uslip_l", "j_f_dslip_l", "j_f_ulip_02_l", "j_f_dlip_02_l", "j_f_ulip_01_l", "j_f_dlip_01_l"],
        ["j_f_kuchikaku_r", "j_f_dm_kuchikaku_r", "j_f_kuchi_r", "j_f_dm_kuchi_r", "j_f_lip_r", "j_f_dm_lip_r", "j_f_uslip_r", "j_f_dslip_r", "j_f_ulip_02_r", "j_f_dlip_02_r", "j_f_ulip_01_r", "j_f_dlip_01_r"],
        ["j_f_ulip_l", "j_f_dm_ulip_l", "j_f_ulip_01_l", "j_f_dm_ulip_01_l", "j_f_ulip_02_l", "j_f_dm_ulip_02_l", "j_f_uslip_l", "j_f_lip_l", "j_f_kuchi_l", "j_f_kuchikaku_l", "j_f_ulip_a"],
        ["j_f_ulip_r", "j_f_dm_ulip_r", "j_f_ulip_01_r", "j_f_dm_ulip_01_r", "j_f_ulip_02_r", "j_f_dm_ulip_02_r", "j_f_uslip_r", "j_f_lip_r", "j_f_kuchi_r", "j_f_kuchikaku_r", "j_f_ulip_a"],
        ["j_f_dlip_l", "j_f_dm_dlip_l", "j_f_dlip_01_l", "j_f_dm_dlip_01_l", "j_f_dlip_02_l", "j_f_dm_dlip_02_l", "j_f_dslip_l", "j_f_lip_l", "j_f_kuchi_l", "j_f_kuchikaku_l", "j_f_dlip_a"],
        ["j_f_dlip_r", "j_f_dm_dlip_r", "j_f_dlip_01_r", "j_f_dm_dlip_01_r", "j_f_dlip_02_r", "j_f_dm_dlip_02_r", "j_f_dslip_r", "j_f_lip_r", "j_f_kuchi_r", "j_f_kuchikaku_r", "j_f_dlip_a"],

        // Center upper & lower lips, jaw, tongue, teeth
        ["j_f_ulip_a", "j_f_dm_ulip_a", "j_f_ulip_b", "j_f_dm_ulip_b", "j_f_ulip", "j_f_dm_ulip"],
        ["j_f_dlip_a", "j_f_dm_dlip_a", "j_f_dlip_b", "j_f_dm_dlip_b", "j_f_dlip", "j_f_dm_dlip"],
        ["j_ago", "j_f_ago", "j_f_dm_ago", "j_f_hige"],
        ["j_f_bero_01", "j_f_dm_bero_01", "j_f_shita", "j_f_bero_02", "j_f_dm_bero_02", "j_f_bero_03", "j_f_dm_bero_03"],
        ["j_f_ha_u", "j_f_dm_ha_u"],
        ["j_f_ha_d", "j_f_dm_ha_d"],
    ];

    private static bool AreCompatibleFacialCategories(FacialSemanticCategory a, FacialSemanticCategory b)
    {
        if (a == FacialSemanticCategory.None || b == FacialSemanticCategory.None)
            return false;
        if (a == b)
            return true;
        if ((a == FacialSemanticCategory.AnyEyelid && (b == FacialSemanticCategory.UpperEyelid || b == FacialSemanticCategory.LowerEyelid)) ||
            (b == FacialSemanticCategory.AnyEyelid && (a == FacialSemanticCategory.UpperEyelid || a == FacialSemanticCategory.LowerEyelid)))
            return true;
        return false;
    }

    private static short TryFindFacialTargetAlias(
        string srcName,
        SklbSkeletonSnapshot? sourceSnap,
        int srcIndex,
        SklbSkeletonSnapshot? targetSnap,
        Dictionary<string, short> targetIndexByName,
        HashSet<short>? claimedTargets,
        HashSet<string>? weightedTargetFilter)
    {
        if (!IsFacialBoneName(srcName))
            return -1;

        var srcIsTeethOrTongue = IsTeethOrTongueBone(srcName);

        bool TryPick(string candidateName, out short pickedIdx)
        {
            if (targetIndexByName.TryGetValue(candidateName, out var tidx) &&
                (claimedTargets is null || !claimedTargets.Contains(tidx)) &&
                (weightedTargetFilter is null || weightedTargetFilter.Count == 0 || weightedTargetFilter.Contains(candidateName)) &&
                (srcIsTeethOrTongue == IsTeethOrTongueBone(candidateName)))
            {
                pickedIdx = tidx;
                return true;
            }
            pickedIdx = -1;
            return false;
        }

        // 1. Direct Dawntrail "j_f_dm_*" <-> legacy "j_f_*" swap
        if (srcName.StartsWith("j_f_dm_", StringComparison.OrdinalIgnoreCase))
        {
            if (TryPick("j_f_" + srcName[7..], out var tidx))
                return tidx;
        }
        else if (srcName.StartsWith("j_f_", StringComparison.OrdinalIgnoreCase))
        {
            if (TryPick("j_f_dm_" + srcName[4..], out var tidx))
                return tidx;
        }

        // 2. Semantic bilateral facial bone group lookup
        foreach (var group in FacialBoneAliasGroups)
        {
            var inGroup = false;
            for (var i = 0; i < group.Length; i++)
            {
                if (string.Equals(group[i], srcName, StringComparison.OrdinalIgnoreCase))
                {
                    inGroup = true;
                    break;
                }
            }

            if (!inGroup)
                continue;

            for (var i = 0; i < group.Length; i++)
            {
                if (TryPick(group[i], out var tidx))
                    return tidx;
            }
        }

        if (srcIsTeethOrTongue)
            return -1;

        // 3. Bounded facial parent fallback (never climbs to j_kao or body/root bones)
        if (sourceSnap is not null && srcIndex >= 0 && srcIndex < sourceSnap.ParentIndices.Length)
        {
            var cur = srcIndex;
            for (var depth = 0; depth < 4 && cur >= 0 && cur < sourceSnap.ParentIndices.Length; depth++)
            {
                var parent = sourceSnap.ParentIndices[cur];
                if (parent < 0 || parent >= sourceSnap.BoneNames.Length || parent == cur)
                    break;

                var parentName = sourceSnap.BoneNames[parent];
                if (!IsFacialBoneName(parentName))
                    break;

                if (TryPick(parentName, out var tidx))
                    return tidx;

                if (parentName.StartsWith("j_f_dm_", StringComparison.OrdinalIgnoreCase) &&
                    TryPick("j_f_" + parentName[7..], out var legTidx))
                    return legTidx;

                if (parentName.StartsWith("j_f_", StringComparison.OrdinalIgnoreCase) &&
                    !parentName.StartsWith("j_f_dm_", StringComparison.OrdinalIgnoreCase) &&
                    TryPick("j_f_dm_" + parentName[4..], out var dmTidx))
                    return dmTidx;

                cur = parent;
            }
        }

        if (targetSnap is not null && targetIndexByName.TryGetValue(srcName, out var tgtSelfIdx))
        {
            var cur = (int)tgtSelfIdx;
            for (var depth = 0; depth < 4 && cur >= 0 && cur < targetSnap.ParentIndices.Length; depth++)
            {
                var parent = targetSnap.ParentIndices[cur];
                if (parent < 0 || parent >= targetSnap.BoneNames.Length || parent == cur)
                    break;

                var parentName = targetSnap.BoneNames[parent];
                if (!IsFacialBoneName(parentName))
                    break;

                if (TryPick(parentName, out var tidx))
                    return tidx;

                cur = parent;
            }
        }

        // 4. Semantic category + strict side match (with 3D head-local tie-break) + pure 3D proximity fallback
        Vector3 srcHeadPos = Vector3.Zero;
        var hasSrcPos = false;
        if (sourceSnap is not null && srcIndex >= 0 && srcIndex < sourceSnap.RefHeadPositions.Length)
        {
            srcHeadPos = sourceSnap.RefHeadPositions[srcIndex];
            hasSrcPos = true;
        }
        else if (targetSnap is not null && targetIndexByName.TryGetValue(srcName, out var tsIdx) && tsIdx >= 0 && tsIdx < targetSnap.RefHeadPositions.Length)
        {
            srcHeadPos = targetSnap.RefHeadPositions[tsIdx];
            hasSrcPos = true;
        }

        var srcSide = GetFacialSide(srcName);
        var srcCat = GetFacialCategory(srcName);

        short bestCatIdx = -1;
        var bestCatDistSq = float.MaxValue;
        short bestProxIdx = -1;
        var bestProxDistSq = 0.025f * 0.025f;

        if (targetSnap is not null)
        {
            for (var i = 0; i < targetSnap.BoneNames.Length; i++)
            {
                var candName = targetSnap.BoneNames[i];
                if (!IsFacialBoneName(candName) || IsTeethOrTongueBone(candName))
                    continue;
                if (!targetIndexByName.TryGetValue(candName, out var tidx))
                    continue;
                if (claimedTargets is not null && claimedTargets.Contains(tidx))
                    continue;
                if (weightedTargetFilter is not null && weightedTargetFilter.Count > 0 && !weightedTargetFilter.Contains(candName))
                    continue;
                if (GetFacialSide(candName) != srcSide)
                    continue;

                var distSq = hasSrcPos && i < targetSnap.RefHeadPositions.Length
                    ? Vector3.DistanceSquared(srcHeadPos, targetSnap.RefHeadPositions[i])
                    : 0f;

                var candCat = GetFacialCategory(candName);
                if (AreCompatibleFacialCategories(srcCat, candCat) && distSq < bestCatDistSq)
                {
                    bestCatDistSq = distSq;
                    bestCatIdx = tidx;
                }

                if (hasSrcPos && i < targetSnap.RefHeadPositions.Length && distSq < bestProxDistSq)
                {
                    bestProxDistSq = distSq;
                    bestProxIdx = tidx;
                }
            }
        }

        return bestCatIdx >= 0 ? bestCatIdx : bestProxIdx;
    }

    private static bool IsFaceModelPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        return path.Contains("/obj/face/", StringComparison.OrdinalIgnoreCase) ||
               path.EndsWith("_fac.mdl", StringComparison.OrdinalIgnoreCase) ||
               path.EndsWith("_iri.mdl", StringComparison.OrdinalIgnoreCase) ||
               (path.Contains("/face/", StringComparison.OrdinalIgnoreCase) && path.EndsWith("_etc.mdl", StringComparison.OrdinalIgnoreCase));
    }

    private unsafe HashSet<string>? GetWeightedFaceBones(
        CharacterBase* cb,
        int objectIndex,
        out string cacheSig,
        bool allowIpc = true)
    {
        cacheSig = string.Empty;
        if (cb == null)
            return null;

        var modelsSpan = cb->ModelsSpan;
        if (modelsSpan.Length == 0)
            return null;

        HashSet<string>? combined = null;
        StringBuilder? sigBuilder = null;

        for (var i = 0; i < modelsSpan.Length; i++)
        {
            var rModel = modelsSpan[i].Value;
            if (rModel == null)
                continue;

            var mdlHandle = rModel->ModelResourceHandle;
            if (mdlHandle == null)
                continue;

            var rawPath = mdlHandle->FileName.ToString().TrimEnd('\0');
            if (string.IsNullOrWhiteSpace(rawPath))
                continue;

            var normPath = rawPath.Replace('\\', '/').TrimStart('/');
            if (!IsFaceModelPath(normPath))
                continue;

            var span = mdlHandle->GetDataSpan();
            var resolved = span.Length < 68 && allowIpc ? _ipc.ResolvePenumbraPath(normPath, objectIndex) : string.Empty;
            var lenTag = span.Length >= 68
                ? span.Length.ToString()
                : (!string.IsNullOrWhiteSpace(resolved) && File.Exists(resolved) ? $"disk:{new FileInfo(resolved).Length}" : "loading");

            sigBuilder ??= new StringBuilder();
            if (sigBuilder.Length > 0)
                sigBuilder.Append(';');
            sigBuilder.Append(normPath).Append(':').Append(lenTag);

            var mdlKey = $"{normPath}|{resolved}|{lenTag}";
            HashSet<string>? parsedSet;
            bool foundCached;
            if (allowIpc)
            {
                lock (_runtimeLock)
                    foundCached = _weightedBonesByMdlKey.TryGetValue(mdlKey, out parsedSet);
            }
            else
            {
                foundCached = _weightedBonesByMdlKey.TryGetValue(mdlKey, out parsedSet);
            }

            if (!foundCached)
            {
                if (span.Length >= 68)
                    parsedSet = HavokBinaryReader.ExtractWeightedMdlBones(span);
                else if (allowIpc && !string.IsNullOrWhiteSpace(resolved) && File.Exists(resolved))
                {
                    try { parsedSet = HavokBinaryReader.ExtractWeightedMdlBones(File.ReadAllBytes(resolved)); }
                    catch { parsedSet = null; }
                }
                else
                {
                    continue;
                }

                if (parsedSet is not null || !string.Equals(lenTag, "loading", StringComparison.Ordinal))
                {
                    if (allowIpc)
                    {
                        lock (_runtimeLock)
                        {
                            if (_weightedBonesByMdlKey.Count > 256)
                                _weightedBonesByMdlKey.Clear();
                            _weightedBonesByMdlKey[mdlKey] = parsedSet;
                        }
                    }
                    else
                    {
                        if (_weightedBonesByMdlKey.Count > 256)
                            _weightedBonesByMdlKey.Clear();
                        _weightedBonesByMdlKey[mdlKey] = parsedSet;
                    }
                }
            }

            if (parsedSet is { Count: > 0 })
            {
                combined ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                combined.UnionWith(parsedSet);
            }
        }

        cacheSig = sigBuilder?.ToString() ?? string.Empty;
        return combined is { Count: > 0 } ? combined : null;
    }

    private unsafe WeightedFaceFoldMap? GetOrBuildWeightedFaceFoldMap(
        hkaSkeleton* targetSkel,
        SklbSkeletonSnapshot tgtSnap,
        HashSet<string> weightedFaceBones,
        string faceSig)
    {
        var key = ((nint)targetSkel, faceSig);
        if (_weightedFaceFoldMapCache.TryGetValue(key, out var cached))
            return cached;

        var count = tgtSnap.BoneNames.Length;
        var indexByName = new Dictionary<string, short>(count, StringComparer.OrdinalIgnoreCase);
        for (short i = 0; i < count; i++)
        {
            var bn = tgtSnap.BoneNames[i];
            if (!string.IsNullOrWhiteSpace(bn))
                indexByName.TryAdd(bn, i);
        }

        var isWeighted = new bool[count];
        var anyWeightedInSkel = false;
        for (var i = 0; i < count; i++)
        {
            var bn = tgtSnap.BoneNames[i];
            if (IsFacialBoneName(bn) && !IsTeethOrTongueBone(bn) && weightedFaceBones.Contains(bn))
            {
                isWeighted[i] = true;
                anyWeightedInSkel = true;
            }
        }

        if (!anyWeightedInSkel)
        {
            if (_weightedFaceFoldMapCache.Count > 128)
                _weightedFaceFoldMapCache.Clear();
            _weightedFaceFoldMapCache[key] = null;
            return null;
        }

        var foldTargets = new int[count];
        Array.Fill(foldTargets, -1);
        var isChildOfTarget = new bool[count];
        var anyFoldable = false;

        for (var i = 0; i < count; i++)
        {
            var bn = tgtSnap.BoneNames[i];
            if (!IsFacialBoneName(bn) || isWeighted[i] || IsTeethOrTongueBone(bn))
                continue;

            var targetIdx = TryFindFacialTargetAlias(
                bn,
                tgtSnap,
                i,
                tgtSnap,
                indexByName,
                claimedTargets: null,
                weightedTargetFilter: weightedFaceBones);

            if (targetIdx >= 0 && targetIdx < count)
            {
                foldTargets[i] = targetIdx;
                anyFoldable = true;

                var p = tgtSnap.ParentIndices[i];
                for (var depth = 0; depth < 6 && p >= 0 && p < count; depth++)
                {
                    if (p == targetIdx)
                    {
                        isChildOfTarget[i] = true;
                        break;
                    }
                    p = tgtSnap.ParentIndices[p];
                }
            }
        }

        var map = new WeightedFaceFoldMap
        {
            FoldTargetIndex = foldTargets,
            IsWeightedFacial = isWeighted,
            IsChildOfTarget = isChildOfTarget,
            HasAnyFoldableBone = anyFoldable,
        };

        if (_weightedFaceFoldMapCache.Count > 128)
            _weightedFaceFoldMapCache.Clear();
        _weightedFaceFoldMapCache[key] = map;
        return map;
    }

    private unsafe void TryRemapBindingForActor(
        hkaAnimationBinding* binding,
        PartialAnimationPackResourceHandle* pap,
        hkaSkeleton* targetSkeleton,
        ConvertedActorMeta meta,
        hkaDefaultAnimationControl* ctrl = null,
        int partialIndex = -1,
        CharacterBase* targetCb = null,
        HashSet<string>? weightedFaceBones = null,
        string faceSig = "",
        string? cachedPapPath = null,
        bool allowIpcAndObjectTable = true)
    {
        if (binding == null || targetSkeleton == null || targetSkeleton->Bones.Length == 0)
            return;

        if (partialIndex == 1 && weightedFaceBones is null && targetCb != null)
            weightedFaceBones = GetWeightedFaceBones(targetCb, meta.ObjectIndex, out faceSig, allowIpcAndObjectTable);

        var bindingPtr = (nint)binding;
        var targetSkelPtr = (nint)targetSkeleton;
        var animPtr = (nint)binding->Animation.ptr;
        var trackCount = binding->TransformTrackToBoneIndices.Length;

        if (_remappedBindings.TryGetValue(bindingPtr, out var existing))
        {
            if (existing.AnimationPtr == animPtr && existing.OriginalIndices.Length == trackCount)
            {
                if (existing.AppliedSkeletonPtr == targetSkelPtr &&
                    (partialIndex != 1 || string.Equals(existing.FaceSig, faceSig, StringComparison.Ordinal)))
                {
                    RestoreUnblockedOobTrackWeights(ctrl, binding, existing.OriginalIndices, targetSkeleton->Bones.Length);
                    return;
                }

                RestoreBindingIfRemapped(binding);
            }
            else
            {
                // Address was reused by a newly loaded hkaAnimationBinding; drop stale snapshot
                _remappedBindings.Remove(bindingPtr);
            }
        }

        if (HasConflictingUnconvertedActorUsingBinding(bindingPtr, targetSkelPtr))
            return;

        var sourceSnap = ResolveSourceSkeletonSnapshot(pap, binding, meta, targetSkeleton->Bones.Length, partialIndex, cachedPapPath, allowIpcAndObjectTable);
        if (sourceSnap is null || sourceSnap.BoneNames.Length == 0)
            return;

        var targetCode = targetCb != null &&
                         targetCb->Skeleton != null &&
                         targetCb->Skeleton->PartialSkeletons != null &&
                         partialIndex >= 0 &&
                         partialIndex < targetCb->Skeleton->PartialSkeletonCount &&
                         targetCb->Skeleton->PartialSkeletons[partialIndex].SkeletonResourceHandle != null
            ? ExtractSklbFullCode(targetCb->Skeleton->PartialSkeletons[partialIndex].SkeletonResourceHandle->FileName.ToString())
            : null;
        var targetSnap = GetOrBuildTargetSnapshot(targetSkeleton, targetCode ?? string.Empty);

        var sourceBoneNames = sourceSnap.BoneNames;
        var targetBones = targetSkeleton->Bones;
        var targetIndexByName = new Dictionary<string, short>(targetBones.Length, StringComparer.OrdinalIgnoreCase);
        for (short i = 0; i < targetBones.Length; i++)
        {
            var bName = targetBones[i].Name.String;
            if (!string.IsNullOrWhiteSpace(bName))
                targetIndexByName.TryAdd(bName, i);
        }

        var useWeightedFaceFilter = partialIndex == 1 && weightedFaceBones is { Count: > 0 };
        var tracks = binding->TransformTrackToBoneIndices;
        var origCopy = new short[trackCount];
        var mappedIndices = new short[trackCount];
        var exactUnweightedFallback = new short[trackCount];
        var claimedTargets = new HashSet<short>();

        // If pure Human (no NativeCode) with same skeleton code and all tracks valid in targetSkeleton,
        // per-actor unweighted->weighted folding in StabilizeConvertedFacePose handles everything cleanly
        // without mutating shared Human .pap bindings across actors.
        var allTracksAlreadyInTarget = string.IsNullOrEmpty(meta.NativeCode) &&
                                       (string.IsNullOrEmpty(sourceSnap.Code) ||
                                        string.IsNullOrEmpty(targetCode) ||
                                        string.Equals(sourceSnap.Code, targetCode, StringComparison.OrdinalIgnoreCase));

        // Pass 1: exact matches on weighted (or non-facial) bones win first
        for (var t = 0; t < trackCount; t++)
        {
            var origIdx = tracks[t];
            origCopy[t] = origIdx;
            exactUnweightedFallback[t] = -1;

            short mapped = -1;
            if (origIdx >= 0 && origIdx < sourceBoneNames.Length)
            {
                var srcName = sourceBoneNames[origIdx];
                if (!string.IsNullOrEmpty(srcName) && targetIndexByName.TryGetValue(srcName, out var targetIdx))
                {
                    if (targetIdx != origIdx)
                        allTracksAlreadyInTarget = false;

                    if (!useWeightedFaceFilter || !IsFacialBoneName(srcName) || weightedFaceBones!.Contains(srcName))
                    {
                        mapped = targetIdx;
                        claimedTargets.Add(targetIdx);
                    }
                    else
                    {
                        exactUnweightedFallback[t] = targetIdx;
                    }
                }
                else
                {
                    allTracksAlreadyInTarget = false;
                }
            }
            else if (origIdx >= targetBones.Length)
            {
                allTracksAlreadyInTarget = false;
            }

            mappedIndices[t] = mapped;
        }

        if (allTracksAlreadyInTarget)
            return;

        // Pass 2: translate missing/unweighted facial bones onto unclaimed weighted target facial bones
        // Process primary facial tracks before secondary (_02, _03, _b, eyepuru) tracks
        for (var pass = 0; pass < 2; pass++)
        {
            var wantSecondary = pass == 1;
            for (var t = 0; t < trackCount; t++)
            {
                if (mappedIndices[t] >= 0)
                    continue;

                var origIdx = origCopy[t];
                if (origIdx < 0 || origIdx >= sourceBoneNames.Length)
                    continue;

                var srcName = sourceBoneNames[origIdx];
                if (IsSecondaryFacialTrackName(srcName) != wantSecondary)
                    continue;

                var aliasTarget = TryFindFacialTargetAlias(
                    srcName,
                    sourceSnap,
                    origIdx,
                    targetSnap,
                    targetIndexByName,
                    claimedTargets,
                    useWeightedFaceFilter ? weightedFaceBones : null);

                if (aliasTarget >= 0)
                {
                    mappedIndices[t] = aliasTarget;
                    claimedTargets.Add(aliasTarget);
                }
            }
        }

        // Pass 3: preserve exact unweighted .sklb index if no unclaimed weighted alias was free
        // so Havok still samples it into LocalPose for StabilizeConvertedFacePose folding.
        for (var t = 0; t < trackCount; t++)
        {
            if (mappedIndices[t] < 0 && exactUnweightedFallback[t] >= 0)
                mappedIndices[t] = exactUnweightedFallback[t];
        }

        var anyDiff = false;
        for (var t = 0; t < trackCount; t++)
        {
            if (mappedIndices[t] != origCopy[t])
            {
                anyDiff = true;
                break;
            }
        }

        if (!anyDiff)
            return;

        if (_remappedBindings.Count > 2048)
            _remappedBindings.Clear();

        _remappedBindings[bindingPtr] = (origCopy, targetSkelPtr, animPtr, faceSig);
        for (var t = 0; t < trackCount; t++)
            tracks[t] = mappedIndices[t];

        RestoreUnblockedOobTrackWeights(ctrl, binding, origCopy, targetBones.Length);
    }

    private static unsafe void RestoreUnblockedOobTrackWeights(
        hkaDefaultAnimationControl* ctrl,
        hkaAnimationBinding* binding,
        short[] origIndices,
        int targetBoneCount)
    {
        if (ctrl == null || binding == null || ctrl->TransformTrackWeights.Length == 0)
            return;

        var tracks = binding->TransformTrackToBoneIndices;
        var weights = ctrl->TransformTrackWeights;
        var count = Math.Min(origIndices.Length, Math.Min(tracks.Length, weights.Length));
        for (var t = 0; t < count; t++)
        {
            if ((origIndices[t] < 0 || origIndices[t] >= targetBoneCount) && tracks[t] >= 0 && tracks[t] < targetBoneCount && weights[t] == 0)
                weights[t] = 255;
        }
    }

    private unsafe SklbSkeletonSnapshot? ResolveSourceSkeletonSnapshot(
        PartialAnimationPackResourceHandle* pap,
        hkaAnimationBinding* binding,
        ConvertedActorMeta? meta,
        int targetBoneCount = 0,
        int partialIndex = -1,
        string? cachedPapPath = null,
        bool allowIpcAndObjectTable = true)
    {
        if (pap != null && pap->HavokAnimationContainer != null)
        {
            var skeletons = pap->HavokAnimationContainer->Skeletons;
            if (skeletons.Length > 0 && skeletons[0].ptr != null && skeletons[0].ptr->Bones.Length > 0)
            {
                var srcSkel = skeletons[0].ptr;
                var code = ExtractSklbFullCode(binding->OriginalSkeletonName.String) ?? string.Empty;
                return BuildSnapshotFromHkaSkeleton(srcSkel, code);
            }
        }

        var papPath = pap != null ? pap->FileName.ToString() : cachedPapPath;
        var origSkelName = binding->OriginalSkeletonName.String;
        var sklbPath = InferSklbPathFromPapPath(papPath, allowIpcAndObjectTable)
                       ?? InferSklbPathFromOriginalSkeletonName(origSkelName)
                       ?? InferSklbPathFromOriginalSkeletonName(papPath);

        if (!string.IsNullOrEmpty(sklbPath))
        {
            var direct = GetSklbSnapshot(sklbPath, allowIpcAndObjectTable);
            if (direct is not null)
                return direct;

            // If an inferred face skeleton (fXXXX) does not exist (common on Demi-Humans whose face bones live in b0001),
            // fall back to the same asset's base skeleton (b0001).
            var rootMatch = SklbRootCodeRegex.Match(sklbPath);
            if (rootMatch.Success)
            {
                var rootCode = rootMatch.Groups[1].Value.ToLowerInvariant();
                var baseFallback = InferSklbPathFromOriginalSkeletonName(rootCode);
                if (!string.IsNullOrEmpty(baseFallback) && !string.Equals(baseFallback, sklbPath, StringComparison.OrdinalIgnoreCase))
                {
                    var fallbackSnap = GetSklbSnapshot(baseFallback, allowIpcAndObjectTable);
                    if (fallbackSnap is not null)
                        return fallbackSnap;
                }
            }
        }

        if (meta is not null)
        {
            var isNativeOrCut = !string.IsNullOrEmpty(papPath) &&
                (papPath.StartsWith("cut/", StringComparison.OrdinalIgnoreCase) ||
                 papPath.StartsWith("event/", StringComparison.OrdinalIgnoreCase) ||
                 papPath.Contains($"/{meta.NativeCode}/", StringComparison.OrdinalIgnoreCase));
            var mentionsHumanCode = !string.IsNullOrEmpty(origSkelName) &&
                SklbRootCodeRegex.Match(origSkelName) is { Success: true } rm &&
                rm.Value.StartsWith("c", StringComparison.OrdinalIgnoreCase);

            var anyTrackOutOfRange = false;
            if (!mentionsHumanCode && targetBoneCount > 0 && binding != null)
            {
                var tracks = binding->TransformTrackToBoneIndices;
                for (var t = 0; t < tracks.Length; t++)
                {
                    if (tracks[t] >= targetBoneCount)
                    {
                        anyTrackOutOfRange = true;
                        break;
                    }
                }
            }

            if ((isNativeOrCut || (string.IsNullOrEmpty(papPath) && anyTrackOutOfRange)) && !mentionsHumanCode)
            {
                if (partialIndex == 1)
                {
                    var faceSklb = $"chara/{meta.NativeFolder}/{meta.NativeCode}/skeleton/face/f0001/skl_{meta.NativeCode}f0001.sklb";
                    var faceSnap = GetSklbSnapshot(faceSklb, allowIpcAndObjectTable);
                    if (faceSnap is not null)
                        return faceSnap;
                }

                var baseSklb = $"chara/{meta.NativeFolder}/{meta.NativeCode}/skeleton/base/b0001/skl_{meta.NativeCode}b0001.sklb";
                return GetSklbSnapshot(baseSklb, allowIpcAndObjectTable);
            }
        }

        return null;
    }

    private static string? ExtractSklbFullCode(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var m = SklbCodeRegex.Match(text);
        if (m.Success)
            return $"{m.Groups[1].Value.ToLowerInvariant()}{m.Groups[2].Value.ToLowerInvariant()}";

        var r = SklbRootCodeRegex.Match(text);
        return r.Success ? $"{r.Value.ToLowerInvariant()}b0001" : null;
    }

    private string? ExtractSklbFullCodeFromPapPath(string? papPath, bool allowIpc = true)
    {
        var sklb = InferSklbPathFromPapPath(papPath, allowIpc);
        return sklb is not null ? ExtractSklbFullCode(sklb) : null;
    }

    private string? InferSklbPathFromPapPath(string? papPath, bool allowIpc = true)
    {
        if (string.IsNullOrWhiteSpace(papPath))
            return null;

        var norm = papPath.Replace('\\', '/');
        var parts = norm.Split('/', StringSplitOptions.RemoveEmptyEntries);
        // chara/<folder>/<code>/animation/<slot>/...
        if (parts.Length < 5 || !string.Equals(parts[0], "chara", StringComparison.OrdinalIgnoreCase))
            return null;

        var folder = parts[1].ToLowerInvariant();
        var code = parts[2].ToLowerInvariant();
        var slot = parts[4].ToLowerInvariant();

        if (folder == "human" && slot.StartsWith("f", StringComparison.Ordinal))
            return $"chara/human/{code}/skeleton/face/{slot}/skl_{code}{slot}.sklb";

        if (folder == "demihuman" && slot.StartsWith("f", StringComparison.Ordinal))
        {
            var faceSklb = $"chara/demihuman/{code}/skeleton/face/{slot}/skl_{code}{slot}.sklb";
            if (_dataManager.FileExists(faceSklb) ||
                _sklbSnapshotCache.ContainsKey(faceSklb) ||
                (allowIpc && _ipc.IsPathModdedInPenumbra(faceSklb)))
            {
                return faceSklb;
            }
        }

        return folder switch
        {
            "human" => $"chara/human/{code}/skeleton/base/b0001/skl_{code}b0001.sklb",
            "demihuman" => $"chara/demihuman/{code}/skeleton/base/b0001/skl_{code}b0001.sklb",
            "monster" => $"chara/monster/{code}/skeleton/base/b0001/skl_{code}b0001.sklb",
            _ => null,
        };
    }

    private static string? InferSklbPathFromOriginalSkeletonName(string? skelName)
    {
        if (string.IsNullOrWhiteSpace(skelName))
            return null;

        string rootCode;
        string subCode;
        var m = SklbCodeRegex.Match(skelName);
        if (m.Success)
        {
            rootCode = m.Groups[1].Value.ToLowerInvariant();
            subCode = m.Groups[2].Value.ToLowerInvariant();
        }
        else
        {
            var r = SklbRootCodeRegex.Match(skelName);
            if (!r.Success)
                return null;
            rootCode = r.Groups[1].Value.ToLowerInvariant();
            subCode = "b0001";
        }

        var folder = rootCode[0] switch
        {
            'c' => "human",
            'd' => "demihuman",
            'm' => "monster",
            _ => null,
        };
        if (folder is null)
            return null;

        var category = subCode[0] switch
        {
            'f' => "face",
            'h' => "hair",
            't' => "tail",
            _ => "base",
        };
        return $"chara/{folder}/{rootCode}/skeleton/{category}/{subCode}/skl_{rootCode}{subCode}.sklb";
    }

    private unsafe SklbSkeletonSnapshot? GetSklbSnapshot(string sklbPath, bool allowIpcAndObjectTable = true)
    {
        if (allowIpcAndObjectTable)
        {
            lock (_runtimeLock)
            {
                if (_sklbSnapshotCache.TryGetValue(sklbPath, out var cached))
                    return cached;
            }
        }
        else if (_sklbSnapshotCache.TryGetValue(sklbPath, out var cached))
        {
            return cached;
        }

        var code = ExtractSklbFullCode(sklbPath) ?? string.Empty;

        if (allowIpcAndObjectTable)
        {
            // First check if any live unconverted actor already has this exact skeleton handle loaded
            try
            {
                foreach (var obj in _objectTable)
                {
                    if (obj is null || obj.Address == nint.Zero)
                        continue;
                    var chara = (Character*)obj.Address;
                    var drawObj = chara->GameObject.DrawObject;
                    if (drawObj == null || drawObj->GetObjectType() != ObjectType.CharacterBase)
                        continue;
                    var cb = (CharacterBase*)drawObj;
                    if (cb->Skeleton == null || cb->Skeleton->PartialSkeletons == null)
                        continue;
                    for (var p = 0; p < cb->Skeleton->PartialSkeletonCount; p++)
                    {
                        var sh = cb->Skeleton->PartialSkeletons[p].SkeletonResourceHandle;
                        if (sh == null || sh->HavokSkeleton == null || sh->HavokSkeleton->Bones.Length == 0)
                            continue;
                        var loadedName = sh->FileName.ToString().Replace('\\', '/');
                        if (string.Equals(loadedName, sklbPath, StringComparison.OrdinalIgnoreCase))
                        {
                            var liveSnap = BuildSnapshotFromHkaSkeleton(sh->HavokSkeleton, code);
                            CacheSklbSnapshot(sklbPath, liveSnap, takeLock: true);
                            return liveSnap;
                        }
                    }
                }
            }
            catch
            {
                // Fall through to ResourceHandle lookup
            }
        }

        // Read native SKLB directly when Penumbra redirects this SKLB to a different race/code (e.g. BoneForge's own dXXXX -> cXXXX swap)
        SklbSkeletonSnapshot? result = null;
        try
        {
            var resolved = allowIpcAndObjectTable ? _ipc.ResolvePenumbraPath(sklbPath) : string.Empty;
            var resolvedCode = ExtractSklbFullCode(resolved);
            var isCrossRaceSwap = !string.IsNullOrEmpty(resolved) &&
                                  !string.Equals(resolved, sklbPath, StringComparison.OrdinalIgnoreCase) &&
                                  !string.IsNullOrEmpty(code) &&
                                  !string.IsNullOrEmpty(resolvedCode) &&
                                  !string.Equals(resolvedCode, code, StringComparison.OrdinalIgnoreCase);

            if (allowIpcAndObjectTable && !isCrossRaceSwap && !string.IsNullOrEmpty(resolved) && File.Exists(resolved))
            {
                var parsedMod = HavokBinaryReader.ParseSklb(File.ReadAllBytes(resolved));
                if (parsedMod is not null && parsedMod.BoneNames.Length > 0)
                    result = BuildSnapshotFromParsedSklb(parsedMod, code);
            }

            if (result is null && _dataManager.FileExists(sklbPath))
            {
                var fileBytes = _dataManager.GetFile(sklbPath)?.Data;
                if (fileBytes is not null && fileBytes.Length > 0)
                {
                    var parsedNative = HavokBinaryReader.ParseSklb(fileBytes);
                    if (parsedNative is not null && parsedNative.BoneNames.Length > 0)
                        result = BuildSnapshotFromParsedSklb(parsedNative, code);
                }
            }

            if (allowIpcAndObjectTable && result is null && !isCrossRaceSwap && _dataManager.FileExists(sklbPath))
            {
                var handle = SkeletonResourceHandle.GetSync(sklbPath, nint.Zero, nint.Zero, 0);
                if (handle != null)
                {
                    var skelHandle = (SkeletonResourceHandle*)handle;
                    var havokSkel = skelHandle->HavokSkeleton;
                    if (havokSkel != null && havokSkel->Bones.Length > 0)
                    {
                        var loadedName = skelHandle->FileName.ToString();
                        var loadedCode = ExtractSklbFullCode(loadedName);
                        if (string.IsNullOrEmpty(loadedCode) || string.IsNullOrEmpty(code) ||
                            string.Equals(loadedCode, code, StringComparison.OrdinalIgnoreCase))
                        {
                            result = BuildSnapshotFromHkaSkeleton(havokSkel, code);
                        }
                    }
                    handle->DecRef();
                }
            }
        }
        catch (Exception ex)
        {
            _log.Debug($"GetSklbSnapshot skipped for '{sklbPath}': {ex.Message}");
        }

        if (result is not null)
            CacheSklbSnapshot(sklbPath, result, takeLock: allowIpcAndObjectTable);

        return result;
    }

    private static (Vector3[] HeadPositions, Quaternion[] HeadRotations, int KaoIndex) ComputeHeadSpacePose(
        string[] boneNames,
        short[] parents,
        Vector3[] refTrans,
        Quaternion[] refRots)
    {
        var count = boneNames.Length;
        var headPos = new Vector3[count];
        var headRot = new Quaternion[count];
        for (var i = 0; i < count; i++)
            headRot[i] = Quaternion.Identity;

        var kaoIdx = -1;
        for (var i = 0; i < count; i++)
        {
            if (string.Equals(boneNames[i], "j_kao", StringComparison.OrdinalIgnoreCase))
            {
                kaoIdx = i;
                break;
            }
        }

        var state = new byte[count];
        void Eval(int i)
        {
            if (state[i] == 2) return;
            if (state[i] == 1 || i == kaoIdx)
            {
                headPos[i] = Vector3.Zero;
                headRot[i] = Quaternion.Identity;
                state[i] = 2;
                return;
            }

            state[i] = 1;
            var p = parents[i];
            if (p >= 0 && p < count && p != i)
            {
                Eval(p);
                headPos[i] = headPos[p] + Vector3.Transform(refTrans[i], headRot[p]);
                headRot[i] = Quaternion.Normalize(headRot[p] * refRots[i]);
            }
            else
            {
                headPos[i] = Vector3.Zero;
                headRot[i] = Quaternion.Identity;
            }
            state[i] = 2;
        }

        for (var i = 0; i < count; i++)
            Eval(i);

        return (headPos, headRot, kaoIdx);
    }

    private static SklbSkeletonSnapshot BuildSnapshotFromParsedSklb(HavokBinaryReader.ParsedSklbData parsed, string code)
    {
        var haraIndex = parsed.IndexByName.TryGetValue("n_hara", out var idx) ? idx : -1;
        var (headPos, headRot, kaoIndex) = ComputeHeadSpacePose(parsed.BoneNames, parsed.ParentIndices, parsed.RefTranslations, parsed.RefRotations);
        return new SklbSkeletonSnapshot
        {
            Code = code,
            BoneNames = parsed.BoneNames,
            ParentIndices = parsed.ParentIndices,
            RefTranslations = parsed.RefTranslations,
            RefRotations = parsed.RefRotations,
            RefScales = parsed.RefScales,
            RefModelRotations = parsed.RefModelRotations,
            RefHeadPositions = headPos,
            RefHeadRotations = headRot,
            IndexByName = parsed.IndexByName,
            HaraIndex = haraIndex,
            KaoIndex = kaoIndex,
        };
    }

    private void CacheSklbSnapshot(string sklbPath, SklbSkeletonSnapshot snap, bool takeLock = true)
    {
        if (takeLock)
        {
            lock (_runtimeLock)
            {
                if (_sklbSnapshotCache.Count > 256)
                    _sklbSnapshotCache.Clear();
                _sklbSnapshotCache[sklbPath] = snap;
            }
        }
        else
        {
            if (_sklbSnapshotCache.Count > 256)
                _sklbSnapshotCache.Clear();
            _sklbSnapshotCache[sklbPath] = snap;
        }
    }

    private static unsafe SklbSkeletonSnapshot BuildSnapshotFromHkaSkeleton(hkaSkeleton* skel, string code)
    {
        var count = skel->Bones.Length;
        var names = new string[count];
        var parents = new short[count];
        var refTrans = new Vector3[count];
        var refRots = new Quaternion[count];
        var refScales = new Vector3[count];
        var refModelRots = new Quaternion[count];
        var indexByName = new Dictionary<string, int>(count, StringComparer.OrdinalIgnoreCase);
        var haraIndex = -1;

        for (var i = 0; i < count; i++)
        {
            var name = skel->Bones[i].Name.String ?? string.Empty;
            names[i] = name;
            parents[i] = i < skel->ParentIndices.Length ? skel->ParentIndices[i] : (short)-1;
            if (!string.IsNullOrWhiteSpace(name))
            {
                indexByName.TryAdd(name, i);
                if (haraIndex < 0 && string.Equals(name, "n_hara", StringComparison.OrdinalIgnoreCase))
                    haraIndex = i;
            }

            if (i < skel->ReferencePose.Length)
            {
                var rp = skel->ReferencePose[i];
                refTrans[i] = new Vector3(rp.Translation.X, rp.Translation.Y, rp.Translation.Z);
                var q = new Quaternion(rp.Rotation.X, rp.Rotation.Y, rp.Rotation.Z, rp.Rotation.W);
                refRots[i] = q.LengthSquared() < 0.0001f ? Quaternion.Identity : Quaternion.Normalize(q);
                refScales[i] = new Vector3(rp.Scale.X, rp.Scale.Y, rp.Scale.Z);
            }
            else
            {
                refRots[i] = Quaternion.Identity;
                refScales[i] = Vector3.One;
            }
        }

        var state = new byte[count];
        Quaternion EvalRefModel(int i)
        {
            if (state[i] == 2) return refModelRots[i];
            if (state[i] == 1) return refRots[i];
            state[i] = 1;
            var p = parents[i];
            var q = p >= 0 && p < count && p != i
                ? Quaternion.Normalize(EvalRefModel(p) * refRots[i])
                : refRots[i];
            refModelRots[i] = q;
            state[i] = 2;
            return q;
        }

        for (var i = 0; i < count; i++)
            EvalRefModel(i);

        var (headPos, headRot, kaoIndex) = ComputeHeadSpacePose(names, parents, refTrans, refRots);
        return new SklbSkeletonSnapshot
        {
            Code = code,
            BoneNames = names,
            ParentIndices = parents,
            RefTranslations = refTrans,
            RefRotations = refRots,
            RefScales = refScales,
            RefModelRotations = refModelRots,
            RefHeadPositions = headPos,
            RefHeadRotations = headRot,
            IndexByName = indexByName,
            HaraIndex = haraIndex,
            KaoIndex = kaoIndex,
        };
    }

    private unsafe void RestoreBindingIfRemapped(hkaAnimationBinding* binding)
    {
        if (binding == null)
            return;

        if (_remappedBindings.Remove((nint)binding, out var entry))
        {
            if (entry.AnimationPtr == (nint)binding->Animation.ptr &&
                entry.OriginalIndices.Length == binding->TransformTrackToBoneIndices.Length)
            {
                for (var i = 0; i < entry.OriginalIndices.Length; i++)
                    binding->TransformTrackToBoneIndices[i] = entry.OriginalIndices[i];
            }
        }
    }

    private static unsafe void CollectCharacterBaseBindings(CharacterBase* cb, HashSet<nint> outBindings)
    {
        if (cb == null)
            return;

        var containers = cb->SkeletonAnimationContainers;
        for (var i = 0; i < containers.Length; i++)
        {
            var layers = containers[i].LayerAnimationContainers;
            for (var l = 0; l < layers.Length; l++)
            {
                var packVectors = layers[l].AllAnimationPackVectors;
                for (var v = 0; v < packVectors.Length; v++)
                {
                    foreach (var p in packVectors[v])
                    {
                        var pap = p.Value;
                        if (pap == null ||
                            !pap->FileName.ToString().EndsWith(".pap", StringComparison.OrdinalIgnoreCase) ||
                            pap->HavokAnimationContainer == null)
                        {
                            continue;
                        }
                        var bindings = pap->HavokAnimationContainer->Bindings;
                        for (var b = 0; b < bindings.Length; b++)
                        {
                            if (bindings[b].ptr != null)
                                outBindings.Add((nint)bindings[b].ptr);
                        }
                    }
                }
            }
        }

        if (cb->Skeleton != null && cb->Skeleton->PartialSkeletons != null)
        {
            for (var p = 0; p < cb->Skeleton->PartialSkeletonCount; p++)
            {
                var partial = &cb->Skeleton->PartialSkeletons[p];
                foreach (var acPtr in partial->AnimationControllersFixed)
                {
                    var ac = acPtr.Value;
                    if (ac != null && ac->HavokAnimationControl != null && ac->HavokAnimationControl->Binding.ptr != null)
                        outBindings.Add((nint)ac->HavokAnimationControl->Binding.ptr);
                }
                foreach (var acPtr in partial->AnimationControllersEasingOutFixed)
                {
                    var ac = acPtr.Value;
                    if (ac != null && ac->HavokAnimationControl != null && ac->HavokAnimationControl->Binding.ptr != null)
                        outBindings.Add((nint)ac->HavokAnimationControl->Binding.ptr);
                }
                for (var a = 0; a < partial->HavokAnimatedSkeletons.Length; a++)
                {
                    var animSkel = partial->GetHavokAnimatedSkeleton(a);
                    if (animSkel == null)
                        continue;
                    for (var c = 0; c < animSkel->AnimationControls.Length; c++)
                    {
                        var ctrl = animSkel->AnimationControls[c].Value;
                        if (ctrl != null && ctrl->Binding.ptr != null)
                            outBindings.Add((nint)ctrl->Binding.ptr);
                    }
                }
            }
        }
    }

    private unsafe void CollectLiveAnimationBindingsLocked(HashSet<nint> liveBindings, nint excludeDrawObj = 0)
    {
        void ScanCsObj(CSGameObject* csObj)
        {
            if (csObj == null)
                return;
            var drawObj = csObj->DrawObject;
            var drawPtr = (nint)drawObj;
            if (drawObj == null || drawPtr == excludeDrawObj || _dyingDrawObjs.Contains(drawPtr))
                return;
            if (drawObj->GetObjectType() == ObjectType.CharacterBase)
                CollectCharacterBaseBindings((CharacterBase*)drawObj, liveBindings);
        }

        var gom = CSGameObjectManager.Instance();
        if (gom != null)
        {
            var sorted = gom->Objects.IndexSorted;
            for (var i = 0; i < sorted.Length; i++)
                ScanCsObj(sorted[i].Value);
        }

        var com = CSClientObjectManager.Instance();
        if (com != null)
        {
            var bcs = com->BattleCharas;
            for (var i = 0; i < bcs.Length; i++)
                ScanCsObj((CSGameObject*)bcs[i].BattleChara);
        }
    }

    private unsafe void RestoreExclusiveBindingsOnCharacterBaseLocked(CharacterBase* cb)
    {
        if (cb == null || _remappedBindings.Count == 0)
            return;

        var cbBindings = new HashSet<nint>();
        CollectCharacterBaseBindings(cb, cbBindings);
        if (cbBindings.Count == 0)
            return;

        var otherConvertedBindings = new HashSet<nint>();
        foreach (var otherCbPtr in _convertedActorsByDrawObj.Keys)
        {
            if (otherCbPtr == nint.Zero || otherCbPtr == (nint)cb || _dyingDrawObjs.Contains(otherCbPtr))
                continue;
            CollectCharacterBaseBindings((CharacterBase*)otherCbPtr, otherConvertedBindings);
        }

        foreach (var bindingPtr in cbBindings)
        {
            if (!otherConvertedBindings.Contains(bindingPtr) && _remappedBindings.ContainsKey(bindingPtr))
                RestoreBindingIfRemapped((hkaAnimationBinding*)bindingPtr);
        }
    }

    private unsafe void RestoreAllRemappedBindingsLocked(nint excludeDrawObj = 0)
    {
        if (_remappedBindings.Count == 0)
            return;

        var liveBindings = new HashSet<nint>();
        CollectLiveAnimationBindingsLocked(liveBindings, excludeDrawObj);

        foreach (var (bindingPtr, entry) in _remappedBindings)
        {
            if (!liveBindings.Contains(bindingPtr))
                continue;

            try
            {
                var binding = (hkaAnimationBinding*)bindingPtr;
                if (binding == null)
                    continue;

                if (entry.AnimationPtr == (nint)binding->Animation.ptr &&
                    entry.OriginalIndices.Length == binding->TransformTrackToBoneIndices.Length)
                {
                    for (var i = 0; i < entry.OriginalIndices.Length; i++)
                        binding->TransformTrackToBoneIndices[i] = entry.OriginalIndices[i];
                }
            }
            catch
            {
                // Ignore freed animation resources during shutdown/zone transition
            }
        }

        _remappedBindings.Clear();
    }

    public void Dispose()
    {
        _ipc.AvailabilityRefreshed -= OnAvailabilityRefreshed;
        _ipc.GlamourerProfileCacheInvalidated -= OnGlamourerProfileCacheInvalidated;
        if (ReferenceEquals(_ipc.SyncRuntimeActorOnDesignApplied?.Target, this))
            _ipc.SyncRuntimeActorOnDesignApplied = null;
        if (ReferenceEquals(_ipc.RevertRuntimeActor?.Target, this))
            _ipc.RevertRuntimeActor = null;
        if (ReferenceEquals(_ipc.GetRuntimeAfflictedActors?.Target, this))
            _ipc.GetRuntimeAfflictedActors = null;
        if (ReferenceEquals(_ipc.RestoreRuntimeBindings?.Target, this))
            _ipc.RestoreRuntimeBindings = null;

        _resolvePapHook?.Dispose();
        _resolvePapHook = null;
        _resolveTmbHook?.Dispose();
        _resolveTmbHook = null;
        _createAnimControlHook?.Dispose();
        _createAnimControlHook = null;
        _finishAnimHook?.Dispose();
        _finishAnimHook = null;
        _customizeRenderHook?.Dispose();
        _customizeRenderHook = null;
        _renderManagerRenderHook?.Dispose();
        _renderManagerRenderHook = null;
        _characterBaseDestroyHook?.Dispose();
        _characterBaseDestroyHook = null;

        if (_hooksSubscribed)
        {
            _ipc.UnsubscribeCharacterBaseHooks(OnCreatingCharacterBase, OnCreatedCharacterBase);
            _hooksSubscribed = false;
        }

        lock (_runtimeLock)
        {
            RestoreAllRemappedBindingsLocked();

            _pendingCreatedActors.Clear();
            _activeCreatingActors.Clear();
            _convertedActorsByDrawObj.Clear();
            _convertedActorCount = 0;
            _dyingDrawObjs.Clear();
            _lastAutoApplyAttemptByAddress.Clear();
            _papRouteCache.Clear();
            _tmbRouteCache.Clear();
            _papClipsCache.Clear();
            _sklbSnapshotCache.Clear();
            _targetSnapshotCache.Clear();
            _retargetNeededCache.Clear();
            _papPathByBindingPtr.Clear();
            _papPathToDrawObj.Clear();
            _weightedBonesByMdlKey.Clear();
            _weightedFaceBonesSigByDrawObj.Clear();
            _weightedFaceFoldMapCache.Clear();
        }
    }
}
