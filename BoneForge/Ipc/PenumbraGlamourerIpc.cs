using System.IO.Compression;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using BoneForge.Models;
using BoneForge.Services;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Hooking;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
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
using Newtonsoft.Json.Linq;

namespace BoneForge.Ipc;

/// <summary>
/// Live status record of an active Body Mod / Human conversion applied to a Demi-Human or NPC,
/// reflected directly inside the Model Viewer and synced with Penumbra / Glamourer IPC.
/// </summary>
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

/// <summary>
/// Live IPC integration with Penumbra (v5/v6) and Glamourer (v2).
/// Supports human Glamourer State IPC AND Penumbra CreatingCharacterBase/CreatedCharacterBase hooks
/// so Glamourer designs inject cleanly onto non-human / Demi-Human NPCs (e.g. Meteion, Gaia, Feo Ul)
/// both in live zones and when loading cutscenes without breaking bones or animations.
/// </summary>
public sealed class PenumbraGlamourerIpc : IDisposable
{
    private const int BoneForgeTempModSettingKey = 0x4246474D; // 'BFGM'

    private sealed class DecodedModEntry
    {
        public string Name = string.Empty;
        public string Directory = string.Empty;
        public bool ForceInherit;
        public bool Enabled = true;
        public int Priority;
        public IReadOnlyDictionary<string, IReadOnlyList<string>> Settings =
            new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class CompiledGlamourerOverride
    {
        public required string Signature { get; init; }
        public required bool ApplyEquipment { get; init; }
        public required bool ApplyCustomization { get; init; }
        public required bool CutsceneSafeMode { get; init; }
        public required bool ForceHuman { get; init; }
        public uint TargetModelId { get; init; }

        // 26-byte CustomizeData layout + per-byte mask indicating which fields the design explicitly sets
        public byte[] CustomizeBytes { get; init; } = new byte[26];
        public byte[] CustomizeApplyMasks { get; init; } = new byte[26];

        // 10 EquipmentModelId slots: Head(0)..LFinger(9)
        public EquipmentModelId[] Equipment { get; init; } = new EquipmentModelId[10];
        public bool[] EquipmentApply { get; init; } = new bool[10];
        public bool[] StainApply { get; init; } = new bool[10];

        public bool ApplyHat { get; init; }
        public bool ShowHat { get; init; } = true;
        public bool ApplyWeapon { get; init; }
        public bool ShowWeapon { get; init; } = true;
        public bool ApplyVisor { get; init; }
        public bool VisorToggled { get; init; }
        public bool ApplyVieraEars { get; init; }
        public bool ShowVieraEars { get; init; } = true;

        public List<DecodedModEntry> Mods { get; init; } = [];
        public string ModsSignature { get; init; } = string.Empty;
        public GlamourerNpcProfile? SourceProfile { get; init; }
        public bool HasDatapathOrFileSwaps { get; init; }
    }

    private sealed record ConvertedActorMeta(
        nint ActorAddress,
        int ObjectIndex,
        uint NativeModelCharaId,
        uint NativeModelId,
        string NativeFolder,
        string NativeCode,
        bool TranslateNativeMotionsToHuman = true);

    public sealed record AppliedTempModSnapshot(
        string Tag,
        Guid CollectionId,
        int Priority,
        Dictionary<string, string> Swaps);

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
    private readonly IGameInteropProvider _gameInterop;
    private readonly IPluginLog _log;
    private readonly string _pluginConfigsDir;

    // Penumbra IPC v5/v6 subscribers
    private readonly ICallGateSubscriber<(int, int)> _penumbraApiVersion;
    private readonly ICallGateSubscriber<bool> _penumbraGetEnabledState;
    private readonly ICallGateSubscriber<int, int, object> _penumbraRedrawObject;
    private readonly ICallGateSubscriber<int, (bool ObjectValid, bool IndividualSet, (Guid Id, string Name) EffectiveCollection)> _penumbraGetCollectionForObject;
    private readonly ICallGateSubscriber<string, Guid, Dictionary<string, string>, string, int, int> _penumbraAddTempMod;
    private readonly ICallGateSubscriber<string, Dictionary<string, string>, string, int, int> _penumbraAddTempModAll;
    private readonly ICallGateSubscriber<string, Guid, int, int> _penumbraRemoveTempMod;
    private readonly ICallGateSubscriber<string, int, int> _penumbraRemoveTempModAll;
    private readonly ICallGateSubscriber<string, string> _penumbraResolvePlayerPath;
    private readonly ICallGateSubscriber<string, int, string> _penumbraResolveGameObjectPath;
    private readonly ICallGateSubscriber<nint, Guid, nint, nint, nint, object> _penumbraCreatingCharacterBase;
    private readonly ICallGateSubscriber<nint, Guid, nint, object> _penumbraCreatedCharacterBase;
    private readonly ICallGateSubscriber<int, int> _penumbraGetCutsceneParentIndex;
    private readonly ICallGateSubscriber<Guid, string, string, (bool, bool, int, IReadOnlyDictionary<string, IReadOnlyList<string>>), string, int, int> _penumbraSetTempModSettings;
    private readonly ICallGateSubscriber<Guid, int, int> _penumbraRemoveAllTempModSettings;
    private readonly ICallGateSubscriber<string> _penumbraGetModDirectory;
    private readonly ICallGateSubscriber<Dictionary<Guid, string>> _penumbraGetCollections;
    private readonly ICallGateSubscriber<byte, (Guid Id, string Name)?> _penumbraGetCollectionByTypeV5;
    private readonly ICallGateSubscriber<byte, (Guid Id, string Name)?> _penumbraGetCollectionByType;
    private readonly ICallGateSubscriber<Dictionary<string, string>> _penumbraGetModList;
    private readonly ICallGateSubscriber<Guid, bool, bool, int, (int, Dictionary<string, (bool, int, Dictionary<string, List<string>>, bool, bool)>?)> _penumbraGetAllModSettingsV5;
    private readonly ICallGateSubscriber<Guid, bool, bool, int, (int, Dictionary<string, (bool, int, Dictionary<string, List<string>>, bool, bool)>?)> _penumbraGetAllModSettings;
    private readonly ICallGateSubscriber<string, string, (int, string, bool, bool)> _penumbraGetModPath;

    // Glamourer IPC v2 subscribers
    private readonly ICallGateSubscriber<(int, int)> _glamourerApiVersion;
    private readonly ICallGateSubscriber<int, uint, (int, JObject?)> _glamourerGetState;
    private readonly ICallGateSubscriber<int, uint, (int, string?)> _glamourerGetStateBase64;
    private readonly ICallGateSubscriber<object, int, uint, ulong, int> _glamourerApplyState;
    private readonly ICallGateSubscriber<int, uint, ulong, int> _glamourerRevertState;

    private readonly Dictionary<string, (string Tag, Guid CollectionId, int Priority, Dictionary<string, string> Swaps)> _appliedTempMods = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<nint, (nint DrawObjPtr, string Signature)> _appliedGlamourerByAddress = [];
    private readonly Dictionary<nint, (GlamourerNpcProfile Profile, CompiledGlamourerOverride Compiled)> _manualOverridesByAddress = [];
    private readonly Dictionary<nint, (nint ActorAddress, CompiledGlamourerOverride Compiled, ConvertedActorMeta? NativeMeta)> _pendingCreatedActors = [];
    private readonly Dictionary<nint, ConvertedActorMeta> _convertedActorsByDrawObj = [];
    private readonly Dictionary<string, CompiledGlamourerOverride> _compiledDesignCache = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, string> _appliedTempModSettingsSigByCollection = [];
    private readonly Dictionary<nint, long> _lastRedrawTickByAddress = [];
    private readonly HashSet<nint> _suppressedActorAddresses = [];

    // Animation datapath routing, Havok track-to-bone remapping, and FinishAnimation pose stabilization
    private Hook<ResolvePapPathDelegate>? _resolvePapHook;
    private Hook<ResolveTmbPathDelegate>? _resolveTmbHook;
    private Hook<CreateAnimationControlDelegate>? _createAnimControlHook;
    private Hook<FinishAnimationDelegate>? _finishAnimHook;
    private readonly Dictionary<string, string?> _papRouteCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string?> _tmbRouteCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<string>?> _papClipsCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SklbSkeletonSnapshot> _sklbSnapshotCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<nint, SklbSkeletonSnapshot> _targetSnapshotCache = [];
    private readonly Dictionary<(SklbSkeletonSnapshot Src, nint TgtPtr), bool> _retargetNeededCache = [];
    private readonly Dictionary<nint, nint> _papByBindingPtr = [];
    private readonly Dictionary<string, nint> _papPathToDrawObj = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<nint, (short[] OriginalIndices, nint AppliedSkeletonPtr, nint AnimationPtr, string FaceSig)> _remappedBindings = [];
    private readonly Dictionary<string, HashSet<string>?> _weightedBonesByMdlKey = new(StringComparer.Ordinal);
    private readonly Dictionary<nint, string> _weightedFaceBonesSigByDrawObj = [];
    private readonly Dictionary<(nint TgtSkelPtr, string FaceSig), WeightedFaceFoldMap?> _weightedFaceFoldMapCache = [];
    private readonly Dictionary<nint, nint> _scratchCtrlToPap = [];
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

    private nint _activeCreatingActorPtr;
    private long _lastGlamourerScanTick;
    private long _lastDesignSyncCheckTick;
    private bool _forceGlamourerScan;
    private bool _hooksSubscribed;
    private volatile bool _designFilesChangedPending;
    private FileSystemWatcher? _glamourDesignsWatcher;
    private readonly Dictionary<string, long> _designFileLastWriteTicks = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _designFileByIdentifier = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _pendingSyncRedrawProfileIds = new(StringComparer.OrdinalIgnoreCase);

    public bool IsPenumbraAvailable { get; private set; }
    public bool IsPenumbraModEngineEnabled { get; private set; }
    public string PenumbraVersionText { get; private set; } = "Unavailable";

    public bool IsGlamourerAvailable { get; private set; }
    public string GlamourerVersionText { get; private set; } = "Unavailable";
    public int DesignSyncRevision { get; private set; }
    public int ActiveTempModCount => _appliedTempMods.Count + _appliedTempModSettingsSigByCollection.Count;

    public PenumbraGlamourerIpc(
        IDalamudPluginInterface pluginInterface,
        Configuration config,
        IDataManager dataManager,
        IObjectTable objectTable,
        IGameInteropProvider gameInterop,
        IPluginLog log)
    {
        _config = config;
        _dataManager = dataManager;
        _objectTable = objectTable;
        _gameInterop = gameInterop;
        _log = log;
        _pluginConfigsDir = pluginInterface.ConfigDirectory.Parent?.FullName ?? string.Empty;

        _penumbraApiVersion = pluginInterface.GetIpcSubscriber<(int, int)>("Penumbra.ApiVersion.V5");
        _penumbraGetEnabledState = pluginInterface.GetIpcSubscriber<bool>("Penumbra.GetEnabledState");
        _penumbraRedrawObject = pluginInterface.GetIpcSubscriber<int, int, object>("Penumbra.RedrawObject.V5");
        _penumbraGetCollectionForObject = pluginInterface.GetIpcSubscriber<int, (bool, bool, (Guid, string))>("Penumbra.GetCollectionForObject.V5");
        _penumbraAddTempMod = pluginInterface.GetIpcSubscriber<string, Guid, Dictionary<string, string>, string, int, int>("Penumbra.AddTemporaryMod.V5");
        _penumbraAddTempModAll = pluginInterface.GetIpcSubscriber<string, Dictionary<string, string>, string, int, int>("Penumbra.AddTemporaryModAll.V5");
        _penumbraRemoveTempMod = pluginInterface.GetIpcSubscriber<string, Guid, int, int>("Penumbra.RemoveTemporaryMod.V5");
        _penumbraRemoveTempModAll = pluginInterface.GetIpcSubscriber<string, int, int>("Penumbra.RemoveTemporaryModAll.V5");
        _penumbraResolvePlayerPath = pluginInterface.GetIpcSubscriber<string, string>("Penumbra.ResolvePlayerPath");
        _penumbraResolveGameObjectPath = pluginInterface.GetIpcSubscriber<string, int, string>("Penumbra.ResolveGameObjectPath");
        _penumbraCreatingCharacterBase = pluginInterface.GetIpcSubscriber<nint, Guid, nint, nint, nint, object>("Penumbra.CreatingCharacterBase.V5");
        _penumbraCreatedCharacterBase = pluginInterface.GetIpcSubscriber<nint, Guid, nint, object>("Penumbra.CreatedCharacterBase.V5");
        _penumbraGetCutsceneParentIndex = pluginInterface.GetIpcSubscriber<int, int>("Penumbra.GetCutsceneParentIndex");
        _penumbraSetTempModSettings = pluginInterface.GetIpcSubscriber<Guid, string, string, (bool, bool, int, IReadOnlyDictionary<string, IReadOnlyList<string>>), string, int, int>("Penumbra.SetTemporaryModSettings.V5");
        _penumbraRemoveAllTempModSettings = pluginInterface.GetIpcSubscriber<Guid, int, int>("Penumbra.RemoveAllTemporaryModSettings.V5");
        _penumbraGetModDirectory = pluginInterface.GetIpcSubscriber<string>("Penumbra.GetModDirectory");
        _penumbraGetCollections = pluginInterface.GetIpcSubscriber<Dictionary<Guid, string>>("Penumbra.GetCollections");
        _penumbraGetCollectionByTypeV5 = pluginInterface.GetIpcSubscriber<byte, (Guid Id, string Name)?>("Penumbra.GetCollectionByType.V5");
        _penumbraGetCollectionByType = pluginInterface.GetIpcSubscriber<byte, (Guid Id, string Name)?>("Penumbra.GetCollectionByType");
        _penumbraGetModList = pluginInterface.GetIpcSubscriber<Dictionary<string, string>>("Penumbra.GetModList");
        _penumbraGetAllModSettingsV5 = pluginInterface.GetIpcSubscriber<Guid, bool, bool, int, (int, Dictionary<string, (bool, int, Dictionary<string, List<string>>, bool, bool)>?)>("Penumbra.GetAllModSettings.V5");
        _penumbraGetAllModSettings = pluginInterface.GetIpcSubscriber<Guid, bool, bool, int, (int, Dictionary<string, (bool, int, Dictionary<string, List<string>>, bool, bool)>?)>("Penumbra.GetAllModSettings");
        _penumbraGetModPath = pluginInterface.GetIpcSubscriber<string, string, (int, string, bool, bool)>("Penumbra.GetModPath");

        _glamourerApiVersion = pluginInterface.GetIpcSubscriber<(int, int)>("Glamourer.ApiVersion.V2");
        _glamourerGetState = pluginInterface.GetIpcSubscriber<int, uint, (int, JObject?)>("Glamourer.GetState");
        _glamourerGetStateBase64 = pluginInterface.GetIpcSubscriber<int, uint, (int, string?)>("Glamourer.GetStateBase64");
        _glamourerApplyState = pluginInterface.GetIpcSubscriber<object, int, uint, ulong, int>("Glamourer.ApplyState");
        _glamourerRevertState = pluginInterface.GetIpcSubscriber<int, uint, ulong, int>("Glamourer.RevertState");

        TrySubscribePenumbraHooks();
        TryEnsureHumanPathHooksFromObjectTable();
        TryEnsureCreateAnimControlHook();
        TryEnsureFinishAnimationHook();
        TryEnsureGlamourDesignsWatcher();
        RefreshAvailability();
    }

    private void TryEnsureGlamourDesignsWatcher()
    {
        if (_glamourDesignsWatcher is not null || string.IsNullOrWhiteSpace(_pluginConfigsDir))
            return;

        var designsRoot = Path.Combine(_pluginConfigsDir, "Glamourer", "designs");
        if (!Directory.Exists(designsRoot))
            return;

        try
        {
            var watcher = new FileSystemWatcher(designsRoot, "*.json")
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.CreationTime,
            };
            watcher.Changed += (_, _) => _designFilesChangedPending = true;
            watcher.Created += (_, _) => _designFilesChangedPending = true;
            watcher.Renamed += (_, _) => _designFilesChangedPending = true;
            watcher.EnableRaisingEvents = true;
            _glamourDesignsWatcher = watcher;
        }
        catch (Exception ex)
        {
            _log.Debug($"Glamourer designs watcher setup skipped: {ex.Message}");
        }
    }

    private void TrySubscribePenumbraHooks()
    {
        if (_hooksSubscribed)
            return;

        try
        {
            _penumbraCreatingCharacterBase.Subscribe(OnCreatingCharacterBase);
            _penumbraCreatedCharacterBase.Subscribe(OnCreatedCharacterBase);
            _hooksSubscribed = true;
        }
        catch (Exception ex)
        {
            _log.Debug($"Penumbra CharacterBase IPC subscription deferred: {ex.Message}");
        }
    }

    public string ResolvePenumbraPath(string gamePath, int objectIndex = -1)
    {
        if (!IsPenumbraAvailable || string.IsNullOrWhiteSpace(gamePath))
            return gamePath;

        try
        {
            if (objectIndex >= 0)
            {
                var resolved = _penumbraResolveGameObjectPath.InvokeFunc(gamePath, objectIndex);
                if (!string.IsNullOrWhiteSpace(resolved))
                    return resolved;
            }
            var def = _penumbraResolvePlayerPath.InvokeFunc(gamePath);
            if (!string.IsNullOrWhiteSpace(def))
                return def;
        }
        catch
        {
            // Penumbra IPC version mismatch or disabled; fall back to vanilla game path
        }

        return gamePath;
    }

    public void RefreshAvailability()
    {
        TrySubscribePenumbraHooks();
        TryEnsureHumanPathHooksFromObjectTable();

        try
        {
            var (maj, min) = _penumbraApiVersion.InvokeFunc();
            IsPenumbraAvailable = maj > 0;
            PenumbraVersionText = $"v{maj}.{min}";
        }
        catch
        {
            IsPenumbraAvailable = false;
            PenumbraVersionText = "Not Installed / Inactive";
        }

        if (IsPenumbraAvailable)
        {
            try { IsPenumbraModEngineEnabled = _penumbraGetEnabledState.InvokeFunc(); }
            catch { IsPenumbraModEngineEnabled = true; }
        }
        else
        {
            IsPenumbraModEngineEnabled = false;
        }

        try
        {
            var (maj, min) = _glamourerApiVersion.InvokeFunc();
            IsGlamourerAvailable = maj > 0;
            GlamourerVersionText = $"v{maj}.{min}";
        }
        catch
        {
            IsGlamourerAvailable = false;
            GlamourerVersionText = "Not Installed / Inactive";
        }
    }

    public (Guid Id, string Name) GetActiveCollectionForDiagnostics(int objectIndex = 0)
    {
        RefreshAvailability();
        if (!IsPenumbraAvailable)
            return (Guid.Empty, "Default");

        try
        {
            if (objectIndex >= 0)
            {
                var info = _penumbraGetCollectionForObject.InvokeFunc(objectIndex);
                if (info.ObjectValid && info.EffectiveCollection.Id != Guid.Empty)
                    return info.EffectiveCollection;
            }
        }
        catch
        {
            // Fall through
        }

        foreach (var collType in new byte[] { 0xE2, 0xE0, 0x00 })
        {
            try
            {
                var col = _penumbraGetCollectionByType.InvokeFunc(collType);
                if (col is { Id: var id, Name: var name } && id != Guid.Empty)
                    return (id, name);
            }
            catch
            {
                // Try next
            }
        }

        return (Guid.Empty, "Default");
    }

    public Dictionary<Guid, string> GetPenumbraCollectionsViaIpc()
    {
        try
        {
            var res = _penumbraGetCollections.InvokeFunc();
            if (res is not null)
                return res;
        }
        catch { /* ignore */ }
        return [];
    }

    public (Guid Id, string Name)? GetPenumbraCollectionByTypeViaIpc(byte collectionType)
    {
        try
        {
            var res = _penumbraGetCollectionByTypeV5.InvokeFunc(collectionType);
            if (res is { Id: var id } && id != Guid.Empty)
                return res;
        }
        catch { /* fall through */ }

        try
        {
            return _penumbraGetCollectionByType.InvokeFunc(collectionType);
        }
        catch
        {
            return null;
        }
    }

    public Dictionary<string, string> GetPenumbraModListViaIpc()
    {
        try
        {
            var res = _penumbraGetModList.InvokeFunc();
            if (res is not null)
                return res;
        }
        catch { /* ignore */ }
        return [];
    }

    public Dictionary<string, (bool Enabled, int Priority, Dictionary<string, List<string>> Options, bool Inherited, bool Temporary)>? GetPenumbraAllModSettingsViaIpc(Guid collectionId)
    {
        if (collectionId == Guid.Empty)
            return null;

        try
        {
            var (ec, dict) = _penumbraGetAllModSettingsV5.InvokeFunc(collectionId, false, false, 0);
            if (ec == 0 && dict is not null)
                return dict;
        }
        catch { /* fall through */ }

        try
        {
            var (ec, dict) = _penumbraGetAllModSettings.InvokeFunc(collectionId, false, false, 0);
            if (ec == 0 && dict is not null)
                return dict;
        }
        catch { /* ignore */ }
        return null;
    }

    public string? GetPenumbraModPathViaIpc(string modDirectory, string modName = "")
    {
        if (!IsPenumbraAvailable || string.IsNullOrWhiteSpace(modDirectory))
            return null;

        try
        {
            var (ec, fullPath, _, _) = _penumbraGetModPath.InvokeFunc(modDirectory, modName ?? string.Empty);
            if (ec == 0 && !string.IsNullOrWhiteSpace(fullPath))
                return fullPath;
        }
        catch { /* ignore */ }
        return null;
    }

    public List<AppliedTempModSnapshot> GetAppliedTempModsSnapshot() =>
        _appliedTempMods.Values
            .Select(v => new AppliedTempModSnapshot(
                v.Tag,
                v.CollectionId,
                v.Priority,
                new Dictionary<string, string>(v.Swaps, StringComparer.OrdinalIgnoreCase)))
            .ToList();

    public unsafe (string Name, uint ModelCharaId) GetLiveActorIdentity(IGameObject? obj)
    {
        if (obj is null || obj.Address == nint.Zero)
            return (string.Empty, 0u);

        var (name, mc1, mc2) = ExtractActorIdentity((Character*)obj.Address);
        return (name, mc2 > 0 ? mc2 : mc1);
    }

    public string TryResolveModelCharaAssetCode(uint modelCharaId)
    {
        if (modelCharaId == 0)
            return string.Empty;

        try
        {
            var mcSheet = _dataManager.GetExcelSheet<ModelChara>();
            if (mcSheet is not null && mcSheet.TryGetRow(modelCharaId, out var row))
            {
                return row.Type switch
                {
                    2 => $"d{row.Model:D4}",
                    3 => $"m{row.Model:D4}",
                    _ => string.Empty,
                };
            }
        }
        catch { /* ignore */ }

        return string.Empty;
    }

    public (bool Success, string CollectionName, string Message) ApplyPenumbraHumanSkeletonSwap(
        int objectIndex,
        string characterName,
        string demiCodeOrAsset,
        string skeletonPath,
        string humanBaseCode = "c0201",
        IReadOnlyDictionary<string, string>? extraModFiles = null,
        IReadOnlyList<ParentBoneDatapathSwap>? parentBoneDatapathSwaps = null,
        string? customSkinTexPath = null,
        bool triggerRedraw = true)
    {
        var (success, collectionName, message, _) = ApplyPenumbraHumanSkeletonSwapInternal(
            objectIndex,
            characterName,
            demiCodeOrAsset,
            skeletonPath,
            humanBaseCode,
            extraModFiles,
            parentBoneDatapathSwaps,
            customSkinTexPath,
            triggerRedraw,
            Guid.Empty);
        return (success, collectionName, message);
    }

    public int ClearAllBoneForgeTempMods()
    {
        var cleared = 0;
        if (IsPenumbraAvailable)
        {
            foreach (var info in _appliedTempMods.Values.ToList())
            {
                try
                {
                    if (info.CollectionId != Guid.Empty)
                        _penumbraRemoveTempMod.InvokeFunc(info.Tag, info.CollectionId, info.Priority);
                    else
                        _penumbraRemoveTempModAll.InvokeFunc(info.Tag, info.Priority);
                    cleared++;
                }
                catch { /* ignore */ }
            }

            foreach (var collId in _appliedTempModSettingsSigByCollection.Keys.ToList())
            {
                try
                {
                    _penumbraRemoveAllTempModSettings.InvokeFunc(collId, BoneForgeTempModSettingKey);
                    cleared++;
                }
                catch { /* ignore */ }
            }
        }

        _appliedTempMods.Clear();
        _appliedTempModSettingsSigByCollection.Clear();
        InvalidateGlamourerProfileCache();
        return cleared;
    }

    public int ForceSyncLinkedGlamourerDesignsNow()
    {
        _designFileLastWriteTicks.Clear();
        _designFileByIdentifier.Clear();
        _lastDesignSyncCheckTick = 0;
        _designFilesChangedPending = true;
        var prevRev = DesignSyncRevision;
        SyncLinkedGlamourerDesigns(_config, Environment.TickCount64, ignoreToggle: true);
        return DesignSyncRevision - prevRev;
    }

    public bool RedrawObjectViaPenumbra(int objectIndex)
    {
        if (!IsPenumbraAvailable || objectIndex < 0)
            return false;
        try
        {
            _penumbraRedrawObject.InvokeAction(objectIndex, 0);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private (bool Success, string CollectionName, string Message, bool SwapsChanged) ApplyPenumbraHumanSkeletonSwapInternal(
        int objectIndex,
        string characterName,
        string demiCodeOrAsset,
        string skeletonPath,
        string humanBaseCode = "c0201",
        IReadOnlyDictionary<string, string>? extraModFiles = null,
        IReadOnlyList<ParentBoneDatapathSwap>? parentBoneDatapathSwaps = null,
        string? customSkinTexPath = null,
        bool triggerRedraw = true,
        Guid overrideCollectionId = default,
        IReadOnlyCollection<string>? extraSourceHumanCodes = null)
    {
        if (!_config.EnablePenumbraTempMods)
            return (false, "Disabled", "Penumbra temporary mod redirects are disabled in Settings.", false);

        if (!IsPenumbraAvailable)
            return (false, "None", "Penumbra IPC unavailable.", false);

        try
        {
            var skelCode = ResolveSkeletonBaseCode(humanBaseCode);
            var targetHumanSklb = $"chara/human/{skelCode}/skeleton/base/b0001/skl_{skelCode}b0001.sklb";
            var targetHumanSkp = $"chara/human/{skelCode}/skeleton/base/b0001/skp_{skelCode}b0001.skp";

            var resolvedHumanSklb = ResolvePenumbraPath(targetHumanSklb, objectIndex);
            var resolvedHumanSkp = ResolvePenumbraPath(targetHumanSkp, objectIndex);
            var swaps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            var sourceHumanCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(skelCode) && skelCode.StartsWith("c", StringComparison.OrdinalIgnoreCase))
                sourceHumanCodes.Add(skelCode);

            if (extraSourceHumanCodes is not null)
            {
                foreach (var c in extraSourceHumanCodes)
                {
                    if (!string.IsNullOrWhiteSpace(c) && c.StartsWith("c", StringComparison.OrdinalIgnoreCase))
                        sourceHumanCodes.Add(ResolveSkeletonBaseCode(c));
                }
            }

            var liveHumanCode = ResolveLiveHumanSkeletonCode(objectIndex);
            if (!string.IsNullOrWhiteSpace(liveHumanCode))
                sourceHumanCodes.Add(liveHumanCode);

            if (!string.IsNullOrWhiteSpace(skeletonPath))
            {
                swaps[skeletonPath] = !string.IsNullOrWhiteSpace(resolvedHumanSklb) ? resolvedHumanSklb : targetHumanSklb;
                var skpPath = skeletonPath.Replace("skl_", "skp_", StringComparison.OrdinalIgnoreCase)
                                          .Replace(".sklb", ".skp", StringComparison.OrdinalIgnoreCase);
                swaps[skpPath] = !string.IsNullOrWhiteSpace(resolvedHumanSkp) ? resolvedHumanSkp : targetHumanSkp;
            }

            var dMatch = System.Text.RegularExpressions.Regex.Match(demiCodeOrAsset ?? string.Empty, @"d\d{4}", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (dMatch.Success)
            {
                var d = dMatch.Value.ToLowerInvariant();
                swaps[$"chara/demihuman/{d}/skeleton/base/b0001/skl_{d}b0001.sklb"] =
                    !string.IsNullOrWhiteSpace(resolvedHumanSklb) ? resolvedHumanSklb : targetHumanSklb;
                swaps[$"chara/demihuman/{d}/skeleton/base/b0001/skp_{d}b0001.skp"] =
                    !string.IsNullOrWhiteSpace(resolvedHumanSkp) ? resolvedHumanSkp : targetHumanSkp;
            }

            if (extraModFiles is not null)
            {
                foreach (var kv in extraModFiles)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value) && File.Exists(kv.Value))
                        swaps[kv.Key] = kv.Value;
                }
            }

            if (!string.IsNullOrWhiteSpace(customSkinTexPath) && File.Exists(customSkinTexPath))
            {
                var skinTexGamePath = $"chara/human/{skelCode}/obj/body/b0001/texture/{skelCode}b0001_d.tex";
                swaps[skinTexGamePath] = customSkinTexPath;
            }

            foreach (var suffix in new[] { "top", "glv", "dwn", "sho" })
            {
                var bodyGamePath = $"chara/human/{skelCode}/obj/body/b0001/model/{skelCode}b0001_{suffix}.mdl";
                if (!swaps.ContainsKey(bodyGamePath))
                {
                    var resolvedBody = ResolvePenumbraPath(bodyGamePath, objectIndex);
                    if (!string.IsNullOrWhiteSpace(resolvedBody) && !string.Equals(resolvedBody, bodyGamePath, StringComparison.OrdinalIgnoreCase))
                        swaps[bodyGamePath] = resolvedBody;
                }

                var smallGamePath = $"chara/equipment/e0000/model/{skelCode}e0000_{suffix}.mdl";
                if (!swaps.ContainsKey(smallGamePath))
                {
                    var resolvedSmall = ResolvePenumbraPath(smallGamePath, objectIndex);
                    if (!string.IsNullOrWhiteSpace(resolvedSmall) && !string.Equals(resolvedSmall, smallGamePath, StringComparison.OrdinalIgnoreCase))
                        swaps[smallGamePath] = resolvedSmall;
                }
            }

            if (parentBoneDatapathSwaps is not null)
            {
                // Apply only the single selected active race swap
                var activeRaceSwap = parentBoneDatapathSwaps
                    .LastOrDefault(s => s.Enabled && !string.IsNullOrWhiteSpace(s.TargetRaceCode));

                if (activeRaceSwap is not null)
                {
                    var raceCode = activeRaceSwap.TargetRaceCode.Trim().ToLowerInvariant();
                    var raceSkelCode = ResolveSkeletonBaseCode(raceCode);
                    var raceSklb = $"chara/human/{raceSkelCode}/skeleton/base/b0001/skl_{raceSkelCode}b0001.sklb";
                    var raceSkp = $"chara/human/{raceSkelCode}/skeleton/base/b0001/skp_{raceSkelCode}b0001.skp";
                    var resolvedRaceSklb = ResolvePenumbraPath(raceSklb, objectIndex);
                    var resolvedRaceSkp = ResolvePenumbraPath(raceSkp, objectIndex);
                    var finalRaceSklb = !string.IsNullOrWhiteSpace(resolvedRaceSklb) ? resolvedRaceSklb : raceSklb;
                    var finalRaceSkp = !string.IsNullOrWhiteSpace(resolvedRaceSkp) ? resolvedRaceSkp : raceSkp;

                    var parentLower = (activeRaceSwap.ParentBoneName ?? string.Empty).Trim().ToLowerInvariant();
                    var swapHeadSlots = parentLower is "j_kao" or "j_ago" or "j_kubi" or "j_mimi_l" or "j_mimi_r";

                    string? finalRaceFaceSklb = null;
                    string? finalRaceFaceSkp = null;
                    string? finalRaceHairSklb = null;
                    if (swapHeadSlots)
                    {
                        var raceFaceSklb = $"chara/human/{raceSkelCode}/skeleton/face/f0001/skl_{raceSkelCode}f0001.sklb";
                        var raceFaceSkp = $"chara/human/{raceSkelCode}/skeleton/face/f0001/skp_{raceSkelCode}f0001.skp";
                        var raceHairSklb = $"chara/human/{raceSkelCode}/skeleton/hair/h0001/skl_{raceSkelCode}h0001.sklb";
                        var resFaceSklb = ResolvePenumbraPath(raceFaceSklb, objectIndex);
                        var resFaceSkp = ResolvePenumbraPath(raceFaceSkp, objectIndex);
                        var resHairSklb = ResolvePenumbraPath(raceHairSklb, objectIndex);
                        finalRaceFaceSklb = !string.IsNullOrWhiteSpace(resFaceSklb) ? resFaceSklb : raceFaceSklb;
                        finalRaceFaceSkp = !string.IsNullOrWhiteSpace(resFaceSkp) ? resFaceSkp : raceFaceSkp;
                        finalRaceHairSklb = !string.IsNullOrWhiteSpace(resHairSklb) ? resHairSklb : raceHairSklb;
                    }

                    foreach (var srcCode in sourceHumanCodes)
                    {
                        if (string.Equals(srcCode, raceSkelCode, StringComparison.OrdinalIgnoreCase))
                            continue;

                        swaps[$"chara/human/{srcCode}/skeleton/base/b0001/skl_{srcCode}b0001.sklb"] = finalRaceSklb;
                        swaps[$"chara/human/{srcCode}/skeleton/base/b0001/skp_{srcCode}b0001.skp"] = finalRaceSkp;

                        if (swapHeadSlots && finalRaceFaceSklb is not null && finalRaceFaceSkp is not null && finalRaceHairSklb is not null)
                        {
                            swaps[$"chara/human/{srcCode}/skeleton/face/f0001/skl_{srcCode}f0001.sklb"] = finalRaceFaceSklb;
                            swaps[$"chara/human/{srcCode}/skeleton/face/f0001/skp_{srcCode}f0001.skp"] = finalRaceFaceSkp;
                            swaps[$"chara/human/{srcCode}/skeleton/hair/h0001/skl_{srcCode}h0001.sklb"] = finalRaceHairSklb;
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(skeletonPath))
                    {
                        swaps[skeletonPath] = finalRaceSklb;
                        var skpPath = skeletonPath.Replace("skl_", "skp_", StringComparison.OrdinalIgnoreCase)
                                                  .Replace(".sklb", ".skp", StringComparison.OrdinalIgnoreCase);
                        swaps[skpPath] = finalRaceSkp;
                    }

                    if (dMatch.Success)
                    {
                        var d = dMatch.Value.ToLowerInvariant();
                        swaps[$"chara/demihuman/{d}/skeleton/base/b0001/skl_{d}b0001.sklb"] = finalRaceSklb;
                        swaps[$"chara/demihuman/{d}/skeleton/base/b0001/skp_{d}b0001.skp"] = finalRaceSkp;
                    }
                }

                foreach (var swap in parentBoneDatapathSwaps)
                {
                    if (!swap.Enabled)
                        continue;

                    var origPath = (swap.OriginalDataPath ?? string.Empty).Trim().Replace('\\', '/');
                    var repPath = (swap.ReplacementDataPath ?? string.Empty).Trim().Replace('\\', '/');
                    if (string.IsNullOrWhiteSpace(origPath) || string.IsNullOrWhiteSpace(repPath) ||
                        string.Equals(origPath, repPath, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (File.Exists(swap.ReplacementDataPath))
                    {
                        swaps[origPath] = swap.ReplacementDataPath.Trim();
                    }
                    else
                    {
                        var resolvedTarget = ResolvePenumbraPath(repPath, objectIndex);
                        swaps[origPath] = !string.IsNullOrWhiteSpace(resolvedTarget) ? resolvedTarget : repPath;
                    }
                }
            }

            var collId = overrideCollectionId;
            var collName = "Default";
            var collInfo = _penumbraGetCollectionForObject.InvokeFunc(objectIndex);
            if (collInfo.ObjectValid)
            {
                if (collId == Guid.Empty)
                    collId = collInfo.EffectiveCollection.Id;
                if (!string.IsNullOrWhiteSpace(collInfo.EffectiveCollection.Name))
                    collName = collInfo.EffectiveCollection.Name;
            }

            const int priority = 50;
            var safeTagName = string.IsNullOrWhiteSpace(characterName) ? $"Obj_{objectIndex}" : characterName;
            var modTag = $"BoneForge::HumanMode_{safeTagName}";

            if (_appliedTempMods.TryGetValue(safeTagName, out var prevMod) &&
                prevMod.CollectionId == collId &&
                prevMod.Priority == priority &&
                SwapsDictionaryEquals(prevMod.Swaps, swaps))
            {
                if (triggerRedraw)
                    _penumbraRedrawObject.InvokeAction(objectIndex, 0);
                return (true, collName, $"Penumbra swap already active for '{safeTagName}' in '{collName}' ({swaps.Count} file swaps).", false);
            }

            if (prevMod.Tag is not null)
            {
                try
                {
                    if (prevMod.CollectionId != Guid.Empty)
                        _penumbraRemoveTempMod.InvokeFunc(prevMod.Tag, prevMod.CollectionId, prevMod.Priority);
                    else
                        _penumbraRemoveTempModAll.InvokeFunc(prevMod.Tag, prevMod.Priority);
                }
                catch { /* ignore */ }
            }

            int rc;
            if (collId != Guid.Empty)
            {
                rc = _penumbraAddTempMod.InvokeFunc(modTag, collId, swaps, string.Empty, priority);
                _appliedTempMods[safeTagName] = (modTag, collId, priority, swaps);
            }
            else
            {
                rc = _penumbraAddTempModAll.InvokeFunc(modTag, swaps, string.Empty, priority);
                _appliedTempMods[safeTagName] = (modTag, Guid.Empty, priority, swaps);
            }

            if (triggerRedraw)
                _penumbraRedrawObject.InvokeAction(objectIndex, 0);

            return rc == 0
                ? (true, collName, $"Penumbra now recognizes '{safeTagName}' as Human ({humanBaseCode}) in '{collName}' ({swaps.Count} file swaps).", true)
                : (false, collName, $"Penumbra temporary mod returned status {rc}.", false);
        }
        catch (Exception ex)
        {
            _log.Warning($"Penumbra IPC swap failed: {ex.Message}");
            return (false, "Error", $"Penumbra IPC call failed: {ex.Message}", false);
        }
    }

    private bool ClearPenumbraTempModForActor(int objectIndex, string characterName)
    {
        if (!IsPenumbraAvailable)
            return false;

        var safeTagName = string.IsNullOrWhiteSpace(characterName) ? $"Obj_{objectIndex}" : characterName;
        if (!_appliedTempMods.Remove(safeTagName, out var prevMod))
            return false;

        try
        {
            if (prevMod.CollectionId != Guid.Empty)
                _penumbraRemoveTempMod.InvokeFunc(prevMod.Tag, prevMod.CollectionId, prevMod.Priority);
            else
                _penumbraRemoveTempModAll.InvokeFunc(prevMod.Tag, prevMod.Priority);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private unsafe string? ResolveLiveHumanSkeletonCode(int objectIndex)
    {
        if (objectIndex < 0 || objectIndex >= _objectTable.Length)
            return null;

        try
        {
            var obj = _objectTable[objectIndex];
            if (obj is null || obj.Address == nint.Zero)
                return null;

            var chara = (Character*)obj.Address;
            var mc1 = chara->ModelContainer.ModelCharaId > 0 ? (uint)chara->ModelContainer.ModelCharaId : 0u;
            var mc2 = chara->ModelContainer.ModelCharaId_2 >= 0 ? (uint)chara->ModelContainer.ModelCharaId_2 : 0u;
            if (mc1 != 0 || mc2 != 0)
                return null;

            var custSpan = chara->DrawData.CustomizeData.Data;
            if (custSpan.Length < 5 || custSpan[0] == 0)
                return null;

            var arr = new byte[5];
            for (var i = 0; i < 5; i++)
                arr[i] = custSpan[i];

            return ResolveSkeletonBaseCode(ResolveHumanBaseCodeFromCustomize(arr));
        }
        catch
        {
            return null;
        }
    }

    private static bool SwapsDictionaryEquals(Dictionary<string, string> a, Dictionary<string, string> b)
    {
        if (ReferenceEquals(a, b))
            return true;
        if (a.Count != b.Count)
            return false;
        foreach (var kv in a)
        {
            if (!b.TryGetValue(kv.Key, out var bVal) || !string.Equals(kv.Value, bVal, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    public (bool Success, string CollectionName, string Message) ApplyPenumbraHumanSkeletonSwap(
        int objectIndex,
        string characterName,
        DemihumanEntry entry,
        string humanBaseCode = "c0201",
        IReadOnlyDictionary<string, string>? extraModFiles = null)
        => ApplyPenumbraHumanSkeletonSwap(objectIndex, characterName, entry.AssetCode, entry.SkeletonPath, humanBaseCode, extraModFiles);

    public (bool Success, string Message) ApplyGlamourerHumanRaceSwap(
        int objectIndex,
        string subjectName,
        string humanRace = "Midlander",
        string gender = "Female",
        string humanBaseCode = "c0201")
    {
        try
        {
            var (raceByte, clanByte) = ResolveRaceClanBytes(humanRace);
            byte genderByte = string.Equals(gender, "Male", StringComparison.OrdinalIgnoreCase) ? (byte)0 : (byte)1;
            byte bodyTypeByte = humanBaseCode.EndsWith("04", StringComparison.OrdinalIgnoreCase) ? (byte)4 : (byte)1;

            var stateObj = new JObject
            {
                ["FileVersion"] = 1,
                ["Name"] = $"BoneForge::{subjectName}",
                ["Customize"] = new JObject
                {
                    ["ModelId"] = 0u,
                    ["Race"] = new JObject { ["Value"] = raceByte, ["Apply"] = true },
                    ["Clan"] = new JObject { ["Value"] = clanByte, ["Apply"] = true },
                    ["Gender"] = new JObject { ["Value"] = genderByte, ["Apply"] = true },
                    ["BodyType"] = new JObject { ["Value"] = bodyTypeByte, ["Apply"] = true },
                },
            };

            var profile = new GlamourerNpcProfile
            {
                Id = $"race_{subjectName}",
                ProfileName = $"HumanBase::{subjectName}",
                ActorNamePattern = subjectName,
                DesignData = stateObj.ToString(Newtonsoft.Json.Formatting.None),
                AutoApply = false,
                ApplyEquipment = false,
                ApplyCustomization = true,
                PreserveBonesAndAnimations = true,
                CutsceneSafeMode = false,
                ForceHumanModelIdForDemiHuman = true,
                UpdatedAt = DateTimeOffset.UtcNow,
            };

            return ApplyGlamourerDesignToNpc(objectIndex, subjectName, profile);
        }
        catch (Exception ex)
        {
            _log.Warning($"Glamourer Human race swap failed: {ex.Message}");
            return (false, $"Glamourer Human race swap failed: {ex.Message}");
        }
    }

    public (bool Success, string Message) ApplyGlamourerHumanRaceSwap(
        int objectIndex,
        DemihumanEntry entry,
        string humanRace = "Midlander",
        string gender = "Female")
        => ApplyGlamourerHumanRaceSwap(objectIndex, entry.Name, humanRace, gender);

    public (bool PenumbraOk, bool GlamourerOk, string CollectionName, string Summary) ApplyFullDemiHumanAsHuman(
        int objectIndex,
        string characterName,
        string demiCodeOrAsset,
        string skeletonPath,
        string humanBaseCode,
        string humanRace,
        string gender,
        IReadOnlyDictionary<string, string>? extraModFiles = null)
    {
        var (gOk, gMsg) = ApplyGlamourerHumanRaceSwap(objectIndex, characterName, humanRace, gender, humanBaseCode);
        var (pOk, collName, pMsg) = ApplyPenumbraHumanSkeletonSwap(objectIndex, characterName, demiCodeOrAsset, skeletonPath, humanBaseCode, extraModFiles);

        var summary = pOk && gOk
            ? $"Penumbra & Glamourer synced: '{characterName}' is now recognized as Human ({humanBaseCode}) in collection '{collName}'."
            : pOk
                ? $"{pMsg} ({gMsg})"
                : gOk
                    ? $"{gMsg} ({pMsg})"
                    : $"{pMsg} | {gMsg}";

        return (pOk, gOk, collName, summary);
    }

    public (bool Success, string Message) RevertDemiHumanToNative(int objectIndex, string characterName)
    {
        var messages = new List<string>();
        var anyOk = false;

        if (IsPenumbraAvailable && _appliedTempMods.TryGetValue(characterName, out var info))
        {
            try
            {
                if (info.CollectionId != Guid.Empty)
                    _penumbraRemoveTempMod.InvokeFunc(info.Tag, info.CollectionId, info.Priority);
                else
                    _penumbraRemoveTempModAll.InvokeFunc(info.Tag, info.Priority);
                _appliedTempMods.Remove(characterName);
                anyOk = true;
                messages.Add("Removed BoneForge Penumbra temporary mod");
            }
            catch (Exception ex)
            {
                messages.Add($"Penumbra revert error: {ex.Message}");
            }
        }

        var (revOk, revMsg) = RevertNpcGlamourerDesign(objectIndex, cutsceneSafeMode: false);
        if (revOk)
        {
            anyOk = true;
            messages.Add(revMsg);
        }

        return (anyOk, messages.Count > 0 ? string.Join("; ", messages) + "." : "Nothing to revert.");
    }

    private static string ResolveSkeletonBaseCode(string humanBaseCode)
    {
        return humanBaseCode.ToLowerInvariant() switch
        {
            "c0604" or "c0804" or "c1404" => "c0204",
            "c0504" or "c0704" or "c1304" => "c0104",
            _ => humanBaseCode,
        };
    }

    private static (byte Race, byte Clan) ResolveRaceClanBytes(string humanRace)
    {
        var lower = humanRace.ToLowerInvariant();
        if (lower.Contains("highlander")) return (1, 2);
        if (lower.Contains("elezen")) return (2, 3);
        if (lower.Contains("lalafell")) return (3, 5);
        if (lower.Contains("miqo")) return (4, 7);
        if (lower.Contains("roegadyn")) return (5, 9);
        if (lower.Contains("au ra") || lower.Contains("aura")) return (6, 11);
        if (lower.Contains("hrothgar")) return (7, 13);
        if (lower.Contains("viera")) return (8, 15);
        return (1, 1);
    }

    public static bool IsMaleHumanBaseCode(string? humanBaseCode)
    {
        var code = (humanBaseCode ?? string.Empty).Trim().ToLowerInvariant();
        return code is "c0101" or "c0104" or "c0301" or "c0501" or "c0504" or
            "c0701" or "c0704" or "c0901" or "c1101" or "c1301" or "c1304" or "c1501" or "c1701";
    }

    private static (byte Race, byte Clan, byte Gender, byte BodyType) ResolveCustomizeFromHumanBaseCode(string? humanBaseCode)
    {
        return (humanBaseCode ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "c0101" => (1, 1, 0, 1),
            "c0104" => (1, 1, 0, 4),
            "c0204" => (1, 1, 1, 4),
            "c0301" => (1, 2, 0, 1),
            "c0401" => (1, 2, 1, 1),
            "c0501" => (2, 3, 0, 1),
            "c0504" => (2, 3, 0, 4),
            "c0601" => (2, 3, 1, 1),
            "c0604" => (2, 3, 1, 4),
            "c0701" => (4, 7, 0, 1),
            "c0704" => (4, 7, 0, 4),
            "c0801" => (4, 7, 1, 1),
            "c0804" => (4, 7, 1, 4),
            "c0901" => (5, 9, 0, 1),
            "c1001" => (5, 9, 1, 1),
            "c1101" => (3, 5, 0, 1),
            "c1201" => (3, 5, 1, 1),
            "c1301" => (6, 11, 0, 1),
            "c1304" => (6, 11, 0, 4),
            "c1401" => (6, 11, 1, 1),
            "c1404" => (6, 11, 1, 4),
            "c1501" => (7, 13, 0, 1),
            "c1601" => (7, 13, 1, 1),
            "c1701" => (8, 15, 0, 1),
            "c1801" => (8, 15, 1, 1),
            _ => (1, 1, 1, 1),
        };
    }

    private static JObject SynthesizeHumanBaseDesign(GlamourerNpcProfile profile)
    {
        var (raceByte, clanByte, genderByte, bodyTypeByte) = ResolveCustomizeFromHumanBaseCode(profile.TargetHumanBaseCode);
        return new JObject
        {
            ["FileVersion"] = 1,
            ["Name"] = string.IsNullOrWhiteSpace(profile.ProfileName) ? "BoneForge::HumanSwap" : profile.ProfileName,
            ["Customize"] = new JObject
            {
                ["ModelId"] = 0u,
                ["Race"] = new JObject { ["Value"] = raceByte, ["Apply"] = true },
                ["Clan"] = new JObject { ["Value"] = clanByte, ["Apply"] = true },
                ["Gender"] = new JObject { ["Value"] = genderByte, ["Apply"] = true },
                ["BodyType"] = new JObject { ["Value"] = bodyTypeByte, ["Apply"] = true },
            },
        };
    }

    private static string ResolveHumanBaseCodeFromCustomize(byte[]? cust)
    {
        if (cust is null || cust.Length < 5)
            return "c0201";

        var race = cust[0];
        var female = cust[1] != 0;
        var bodyType = cust[2];
        var clan = cust[4];

        if (bodyType == 4)
            return female ? "c0204" : "c0104";

        if (race == 1 && clan == 2)
            return female ? "c0401" : "c0301";

        return race switch
        {
            1 => female ? "c0201" : "c0101",
            2 => female ? "c0601" : "c0501",
            3 => female ? "c1201" : "c1101",
            4 => female ? "c0801" : "c0701",
            5 => female ? "c1001" : "c0901",
            6 => female ? "c1401" : "c1301",
            7 => female ? "c1601" : "c1501",
            8 => female ? "c1801" : "c1701",
            _ => female ? "c0201" : "c0101",
        };
    }

    public static string ResolveHumanBaseCodeFromGlamourerDesign(string? designData, string fallbackCode = "c0201")
    {
        var fallback = !string.IsNullOrWhiteSpace(fallbackCode) && fallbackCode.StartsWith("c", StringComparison.OrdinalIgnoreCase)
            ? fallbackCode.ToLowerInvariant()
            : "c0201";

        if (string.IsNullOrWhiteSpace(designData) || !TryDecodeGlamourerDesign(designData, out var designObj, out _))
            return fallback;

        if (designObj?["Customize"] is not JObject cust)
            return fallback;

        var custBytes = new byte[26];
        var (defRace, defClan, defGender, defBodyType) = ResolveCustomizeFromHumanBaseCode(fallback);
        custBytes[0] = defRace;
        custBytes[1] = defGender;
        custBytes[2] = defBodyType;
        custBytes[4] = defClan;

        if (cust["Array"] is JValue arrTok && !string.IsNullOrWhiteSpace(arrTok.ToString()))
        {
            try
            {
                var decoded = Convert.FromBase64String(arrTok.ToString());
                Array.Copy(decoded, custBytes, Math.Min(decoded.Length, 26));
            }
            catch { /* ignore */ }
        }

        foreach (var prop in cust.Properties())
        {
            if (!TryMapCustomizeKey(prop.Name, out var byteIdx, out var mask))
                continue;

            byte rawVal = 0;
            if (prop.Value is JObject subObj && subObj["Value"] is not null)
                rawVal = (byte)Math.Clamp(subObj["Value"]!.Value<int>(), 0, 255);
            else if (prop.Value is JValue jv && int.TryParse(jv.ToString(), out var parsed))
                rawVal = (byte)Math.Clamp(parsed, 0, 255);
            else
                continue;

            if (mask == 0xFF)
                custBytes[byteIdx] = rawVal;
        }

        return ResolveHumanBaseCodeFromCustomize(custBytes);
    }

    public (string KitKey, string SourceSummary) DetectPenumbraActiveBodyKit(
        string humanBaseCode,
        int objectIndex = -1,
        string? designData = null)
    {
        var isMale = IsMaleHumanBaseCode(humanBaseCode);
        var defaultKit = isMale ? "TBSE" : "Bibo+";

        static string? MatchKitFromText(string? text, bool male)
        {
            if (string.IsNullOrWhiteSpace(text))
                return null;
            var lower = text.ToLowerInvariant();
            if (!male && (lower.Contains("yas") || lower.Contains("yet another")))
                return "YAS";
            if (!male && lower.Contains("bibo"))
                return "Bibo+";
            if (!male && lower.Contains("gen3"))
                return "Gen3";
            if (male && lower.Contains("tbse"))
                return "TBSE";
            if (lower.Contains("ivcs"))
                return "IVCS2";
            if (lower.Contains("bibo"))
                return "Bibo+";
            if (lower.Contains("tbse"))
                return "TBSE";
            return null;
        }

        if (!string.IsNullOrWhiteSpace(designData) &&
            TryDecodeGlamourerDesign(designData, out var designObj, out _) &&
            designObj?["Mods"] is JArray modsArr)
        {
            foreach (var mToken in modsArr)
            {
                if (mToken is not JObject mObj || mObj["Remove"]?.Value<bool>() == true)
                    continue;
                var stateStr = mObj["State"]?.ToString();
                var enabled = mObj["Enabled"]?.Type == JTokenType.Boolean
                    ? mObj["Enabled"]!.Value<bool>()
                    : !string.Equals(stateStr, "Disabled", StringComparison.OrdinalIgnoreCase);
                if (!enabled)
                    continue;

                var hit = MatchKitFromText($"{mObj["Name"]} {mObj["Directory"]}", isMale);
                if (hit is not null)
                    return (hit, $"Glamourer Design ({mObj["Name"] ?? mObj["Directory"]})");
            }
        }

        if (IsPenumbraAvailable)
        {
            var skelCode = ResolveSkeletonBaseCode(humanBaseCode);
            if (string.IsNullOrWhiteSpace(skelCode) || !skelCode.StartsWith("c", StringComparison.OrdinalIgnoreCase))
                skelCode = isMale ? "c0101" : "c0201";

            var matProbes = isMale
                ? new[] { ("tbse", "TBSE") }
                : new[] { ("bibo", "Bibo+"), ("yas", "YAS"), ("gen3", "Gen3") };

            foreach (var (matSuffix, kitKey) in matProbes)
            {
                var matPath = $"chara/human/{skelCode}/obj/body/b0001/material/v0001/mt_{skelCode}b0001_{matSuffix}.mtrl";
                var resolved = ResolvePenumbraPath(matPath, objectIndex);
                if (!string.IsNullOrWhiteSpace(resolved) &&
                    !string.Equals(resolved, matPath, StringComparison.OrdinalIgnoreCase))
                {
                    return (kitKey, "Penumbra active collection");
                }
            }

            try
            {
                var (collId, _) = GetActiveCollectionForDiagnostics(objectIndex);
                if (collId != Guid.Empty)
                {
                    var settings = GetPenumbraAllModSettingsViaIpc(collId);
                    var modNames = GetPenumbraModListViaIpc();
                    if (settings is not null)
                    {
                        var bestPriority = int.MinValue;
                        string? bestKit = null;
                        string? bestModName = null;
                        foreach (var kv in settings)
                        {
                            if (!kv.Value.Enabled)
                                continue;
                            var displayName = modNames.TryGetValue(kv.Key, out var mn) ? mn : kv.Key;
                            var hit = MatchKitFromText($"{displayName} {kv.Key}", isMale);
                            if (hit is not null && kv.Value.Priority >= bestPriority)
                            {
                                bestPriority = kv.Value.Priority;
                                bestKit = hit;
                                bestModName = displayName;
                            }
                        }
                        if (bestKit is not null)
                            return (bestKit, $"Penumbra ({bestModName})");
                    }
                }
            }
            catch { /* ignore */ }
        }

        return (defaultKit, isMale ? "Default (Male -> TBSE)" : "Default (Female -> Bibo+)");
    }

    public string? CaptureCurrentGlamourerBase64(int objectIndex)
    {
        if (!_config.EnableGlamourerIntegration || !IsGlamourerAvailable) return null;
        try
        {
            var (ec, b64) = _glamourerGetStateBase64.InvokeFunc(objectIndex, 0u);
            return ec == 0 ? b64 : null;
        }
        catch
        {
            return null;
        }
    }

    public string GetPenumbraModDirectory()
    {
        if (string.IsNullOrWhiteSpace(_pluginConfigsDir))
            return string.Empty;

        try
        {
            var penConfig = Path.Combine(_pluginConfigsDir, "Penumbra", "config.json");
            if (!File.Exists(penConfig))
                return string.Empty;
            var obj = JObject.Parse(File.ReadAllText(penConfig));
            return obj["ModDirectory"]?.ToString() ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    public List<SavedGlamourerDesign> ScanSavedGlamourerDesigns(int maxDesigns = 500)
    {
        var list = new List<SavedGlamourerDesign>();
        if (string.IsNullOrWhiteSpace(_pluginConfigsDir))
            return list;

        var designsRoot = Path.Combine(_pluginConfigsDir, "Glamourer", "designs");
        if (!Directory.Exists(designsRoot))
            return list;

        try
        {
            foreach (var file in Directory.EnumerateFiles(designsRoot, "*.json", SearchOption.AllDirectories))
            {
                if (list.Count >= maxDesigns)
                    break;

                try
                {
                    var raw = File.ReadAllText(file);
                    if (string.IsNullOrWhiteSpace(raw) || !raw.TrimStart().StartsWith('{'))
                        continue;

                    var obj = JObject.Parse(raw);
                    var name = obj["Name"]?.ToString()?.Trim();
                    var identifier = obj["Identifier"]?.ToString()?.Trim()
                                     ?? Path.GetFileNameWithoutExtension(file);
                    var rel = Path.GetRelativePath(designsRoot, file).Replace('\\', '/');
                    if (string.IsNullOrWhiteSpace(name))
                        name = Path.GetFileNameWithoutExtension(file);

                    var tags = obj["Tags"] is JArray tagArr
                        ? tagArr.Select(t => t.ToString().Trim()).Where(t => !string.IsNullOrEmpty(t)).ToArray()
                        : [];

                    var modNames = obj["Mods"] is JArray modsArr
                        ? modsArr
                            .Select(m => m["Name"]?.ToString() ?? m["Directory"]?.ToString() ?? string.Empty)
                            .Where(s => !string.IsNullOrWhiteSpace(s))
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .ToArray()
                        : [];

                    var eqCount = obj["Equipment"] is JObject eq ? eq.Count : 0;
                    var hasCust = obj["Customize"] is JObject cu && cu.Count > 0;
                    var summaryParts = new List<string>();
                    if (eqCount > 0) summaryParts.Add($"{eqCount} gear slots");
                    if (hasCust) summaryParts.Add("Customize");
                    if (modNames.Length > 0) summaryParts.Add($"{modNames.Length} mods");

                    list.Add(new SavedGlamourerDesign(
                        identifier,
                        name,
                        rel,
                        file,
                        raw,
                        summaryParts.Count > 0 ? string.Join(" · ", summaryParts) : "Glamourer Design",
                        tags.Length > 0 ? string.Join(", ", tags) : string.Empty,
                        modNames));
                }
                catch
                {
                    // Skip malformed design files
                }
            }
        }
        catch (Exception ex)
        {
            _log.Debug($"ScanSavedGlamourerDesigns warning: {ex.Message}");
        }

        return list.OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public void InvalidateGlamourerProfileCache()
    {
        _appliedGlamourerByAddress.Clear();
        _compiledDesignCache.Clear();
        _suppressedActorAddresses.Clear();
        _lastRedrawTickByAddress.Clear();
        _papRouteCache.Clear();
        _tmbRouteCache.Clear();
        _papClipsCache.Clear();
        _papPathToDrawObj.Clear();
        _forceGlamourerScan = true;
    }

    public (bool Valid, string Status) ValidateGlamourerDesign(string rawInput)
        => TryDecodeGlamourerDesign(rawInput, out _, out var status)
            ? (true, status)
            : (false, status);

    public static bool TryDecodeGlamourerDesign(string rawInput, out JObject? designObj, out string status)
    {
        designObj = null;
        var trimmed = (rawInput ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            status = "Paste a Glamourer Base64 share string or raw design JSON.";
            return false;
        }

        try
        {
            if (trimmed.StartsWith('{'))
            {
                designObj = JObject.Parse(trimmed);
                status = SummarizeDecodedDesign(designObj, "JSON");
                return true;
            }

            var rawBytes = Convert.FromBase64String(trimmed);
            if (rawBytes.Length == 0)
            {
                status = "Base64 design payload is empty.";
                return false;
            }

            if (rawBytes[0] == (byte)'{')
            {
                designObj = JObject.Parse(Encoding.UTF8.GetString(rawBytes));
                status = SummarizeDecodedDesign(designObj, "Base64 JSON");
                return true;
            }

            var gzipOffset = -1;
            if (rawBytes.Length >= 2 && rawBytes[0] == 0x1F && rawBytes[1] == 0x8B)
                gzipOffset = 0;
            else if (rawBytes.Length >= 3 && rawBytes[1] == 0x1F && rawBytes[2] == 0x8B)
                gzipOffset = 1;

            if (gzipOffset >= 0)
            {
                using var ms = new MemoryStream(rawBytes, gzipOffset, rawBytes.Length - gzipOffset);
                using var gz = new GZipStream(ms, CompressionMode.Decompress);
                using var reader = new StreamReader(gz, Encoding.UTF8);
                var json = reader.ReadToEnd();
                designObj = JObject.Parse(json);
                var verLabel = gzipOffset == 1 ? $"Base64 v{rawBytes[0]}" : "Base64 GZip";
                status = SummarizeDecodedDesign(designObj, verLabel);
                return true;
            }

            status = "Unrecognized Glamourer design format (expected JSON or Glamourer Base64 string).";
            return false;
        }
        catch (Exception ex)
        {
            designObj = null;
            status = $"Design parse failed: {ex.Message}";
            return false;
        }
    }

    private static string SummarizeDecodedDesign(JObject obj, string formatLabel)
    {
        var name = obj["Name"]?.ToString();
        var hasEquip = obj["Equipment"] is JObject eq && eq.Count > 0;
        var hasCust = obj["Customize"] is JObject cu && cu.Count > 0;
        var hasParams = obj["Parameters"] is JObject pr && pr.Count > 0;
        var eqCount = obj["Equipment"] is JObject eqObj ? eqObj.Count : 0;

        var parts = new List<string>();
        if (hasEquip) parts.Add($"{eqCount} gear slots");
        if (hasCust) parts.Add("Customize");
        if (hasParams) parts.Add("Parameters (stripped in Bone-Safe mode)");
        var detail = parts.Count > 0 ? string.Join(" · ", parts) : "empty design";
        var label = string.IsNullOrWhiteSpace(name) ? formatLabel : $"{name} ({formatLabel})";
        return $"Valid Glamourer design: {label} — {detail}";
    }

    public static bool HasAnyProfileEffect(GlamourerNpcProfile profile) =>
        !string.IsNullOrWhiteSpace(profile.DesignData) ||
        profile.CustomModFileOverrides.Count > 0 ||
        !string.IsNullOrWhiteSpace(profile.CustomSkinTexPath) ||
        HasEffectiveDatapathSwaps(profile) ||
        (profile.InjectBodyModelAndBones && !string.IsNullOrWhiteSpace(profile.TargetHumanBaseCode));

    private static bool HasEffectiveDatapathSwaps(GlamourerNpcProfile profile) =>
        !profile.TranslateNativeMotionsToHuman &&
        profile.ParentBoneDatapathSwaps.Any(IsSwapActive);

    private static bool IsSwapActive(ParentBoneDatapathSwap swap) =>
        swap.Enabled &&
        (!string.IsNullOrWhiteSpace(swap.TargetRaceCode) ||
         (!string.IsNullOrWhiteSpace(swap.OriginalDataPath) && !string.IsNullOrWhiteSpace(swap.ReplacementDataPath)));

    private string BuildProfileSignature(GlamourerNpcProfile profile)
    {
        var activeRaceSwap = HasEffectiveDatapathSwaps(profile)
            ? profile.ParentBoneDatapathSwaps?.LastOrDefault(IsSwapActive)
            : null;
        var swapsSig = activeRaceSwap is not null
            ? $"{activeRaceSwap.ParentBoneName}={activeRaceSwap.TargetRaceCode}"
            : string.Empty;
        return $"{profile.Id}:{profile.UpdatedAt.UtcTicks}:{profile.ApplyEquipment}:{profile.ApplyCustomization}:" +
               $"{profile.PreserveBonesAndAnimations}:{profile.CutsceneSafeMode}:{profile.ForceHumanModelIdForDemiHuman}:" +
               $"{profile.TranslateNativeMotionsToHuman}:{profile.TargetHumanBaseCode}:{swapsSig}:" +
               $"{profile.CustomModFileOverrides?.Count ?? 0}:{profile.CustomSkinTexPath}:" +
               $"{_config.EnableGlamourerIntegration}:{_config.GlamourerBoneSafeMode}:{_config.GlamourerForceHumanModelId}:{_config.GlamourerCutsceneSafeMode}:" +
               $"{_config.EnablePenumbraTempMods}:{_config.EnableDesignModOverrides}:" +
               $"{profile.DesignData.GetHashCode(StringComparison.Ordinal)}";
    }

    private JObject BuildSafeDesignPayload(JObject source, GlamourerNpcProfile profile)
    {
        var clone = (JObject)source.DeepClone();

        if (profile.PreserveBonesAndAnimations && _config.GlamourerBoneSafeMode)
            clone.Remove("Parameters");

        if (profile.ForceHumanModelIdForDemiHuman && _config.GlamourerForceHumanModelId && clone["Customize"] is JObject cust)
            cust["ModelId"] = 0u;

        return clone;
    }

    private CompiledGlamourerOverride? GetOrCompileProfile(GlamourerNpcProfile profile)
    {
        var sig = BuildProfileSignature(profile);
        if (_compiledDesignCache.TryGetValue(sig, out var cached))
            return cached;

        if (!TryDecodeGlamourerDesign(profile.DesignData, out var designObj, out _) || designObj is null)
        {
            if (!HasAnyProfileEffect(profile))
                return null;
            designObj = SynthesizeHumanBaseDesign(profile);
        }

        var compiled = CompileDesignOverride(designObj, profile, sig);
        if (_compiledDesignCache.Count > 128)
            _compiledDesignCache.Clear();
        _compiledDesignCache[sig] = compiled;
        return compiled;
    }

    private CompiledGlamourerOverride CompileDesignOverride(JObject designObj, GlamourerNpcProfile profile, string signature)
    {
        var custBytes = new byte[26];
        var custMasks = new byte[26];

        // Seed sane human defaults (Midlander Adult Female) so any omitted fields still render validly on non-humans
        custBytes[0] = 1;   // Race: Hyur
        custBytes[1] = 1;   // Gender: Female
        custBytes[2] = 1;   // BodyType: Adult
        custBytes[3] = 50;  // Height
        custBytes[4] = 1;   // Clan: Midlander
        custBytes[5] = 1;   // Face
        custBytes[6] = 1;   // Hairstyle
        custBytes[8] = 1;   // SkinColor
        custBytes[9] = 1;   // EyeColorRight
        custBytes[10] = 1;  // HairColor
        custBytes[14] = 1;  // Eyebrows
        custBytes[15] = 1;  // EyeColorLeft
        custBytes[17] = 1;  // Nose
        custBytes[18] = 1;  // Jaw
        custBytes[23] = 50; // BustSize

        uint targetModelId = 0;

        if (designObj["Customize"] is JObject cust)
        {
            targetModelId = (profile.ForceHumanModelIdForDemiHuman && _config.GlamourerForceHumanModelId)
                ? 0u
                : (cust["ModelId"]?.Value<uint>() ?? 0u);

            if (targetModelId == 0)
            {
                if (cust["Race"] is not null || cust["Gender"] is not null || cust["BodyType"] is not null)
                {
                    custMasks[0] = 0xFF;
                    custMasks[1] = 0xFF;
                    custMasks[2] = 0xFF;
                    custMasks[4] = 0xFF;
                }

                foreach (var prop in cust.Properties())
                {
                    if (string.Equals(prop.Name, "ModelId", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(prop.Name, "Wetness", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(prop.Name, "Array", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (!TryMapCustomizeKey(prop.Name, out var byteIdx, out var mask))
                        continue;

                    byte rawVal = 0;
                    var apply = false;
                    if (prop.Value is JObject subObj)
                    {
                        rawVal = (byte)Math.Clamp(subObj["Value"]?.Value<int>() ?? 0, 0, 255);
                        apply = subObj["Apply"]?.Value<bool>() ?? false;
                    }
                    else if (prop.Value is JValue jv && int.TryParse(jv.ToString(), out var parsed))
                    {
                        rawVal = (byte)Math.Clamp(parsed, 0, 255);
                        apply = true;
                    }

                    var effectiveBits = mask is 0x80 or 0x40 or 0x20 or 0x10 or 0x08 or 0x04 or 0x02 or 0x01
                        ? (rawVal != 0 ? mask : (byte)0)
                        : (byte)(rawVal & mask);

                    custBytes[byteIdx] = (byte)((custBytes[byteIdx] & ~mask) | effectiveBits);
                    if (apply)
                        custMasks[byteIdx] |= mask;
                }

                if (custBytes[0] == 0) custBytes[0] = 1;
                if (custBytes[2] == 0) custBytes[2] = 1;
                if (custBytes[4] == 0) custBytes[4] = 1;
                if (custBytes[5] == 0) custBytes[5] = 1;
                if (custBytes[6] == 0) custBytes[6] = 1;
            }
            else if (cust["Array"] is JValue arrTok && !string.IsNullOrWhiteSpace(arrTok.ToString()))
            {
                try
                {
                    var decoded = Convert.FromBase64String(arrTok.ToString());
                    Array.Copy(decoded, custBytes, Math.Min(decoded.Length, 26));
                    Array.Fill(custMasks, (byte)0xFF);
                }
                catch
                {
                    // Ignore malformed base64 array
                }
            }
        }

        var equipSlots = new EquipmentModelId[10];
        var equipApply = new bool[10];
        var stainApply = new bool[10];
        var applyHat = false;
        var showHat = true;
        var applyWeapon = false;
        var showWeapon = true;
        var applyVisor = false;
        var visorToggled = false;
        var applyVieraEars = false;
        var showVieraEars = true;

        if (designObj["Equipment"] is JObject equip)
        {
            var slotMap = new (string JsonKey, int SlotIdx, uint EquipSlotEnumVal, bool IsAcc)[]
            {
                ("Head", 0, 3u, false),
                ("Body", 1, 4u, false),
                ("Hands", 2, 5u, false),
                ("Legs", 3, 7u, false),
                ("Feet", 4, 8u, false),
                ("Ears", 5, 9u, true),
                ("Neck", 6, 10u, true),
                ("Wrists", 7, 11u, true),
                ("RFinger", 8, 12u, true),
                ("LFinger", 9, 14u, true),
            };

            var itemSheet = _dataManager.GetExcelSheet<Item>();

            foreach (var (jsonKey, slotIdx, enumVal, isAcc) in slotMap)
            {
                if (equip[jsonKey] is not JObject slotObj)
                    continue;

                equipApply[slotIdx] = slotObj["Apply"]?.Value<bool>() ?? false;
                stainApply[slotIdx] = slotObj["ApplyStain"]?.Value<bool>() ?? false;

                var itemId = slotObj["ItemId"]?.Value<ulong>() ?? 0ul;
                var (stain0, stain1) = ReadGlamourerStains(slotObj);

                var modelId = ResolveEquipmentModelFromGlamourerItemId(itemId, enumVal, isAcc, itemSheet);
                modelId.Stain0 = stain0;
                modelId.Stain1 = stain1;

                equipSlots[slotIdx] = modelId;
            }

            if (equip["Hat"] is JObject hatObj)
            {
                applyHat = hatObj["Apply"]?.Value<bool>() ?? false;
                showHat = hatObj["Show"]?.Value<bool>() ?? true;
            }

            if (equip["Weapon"] is JObject wpnObj)
            {
                applyWeapon = wpnObj["Apply"]?.Value<bool>() ?? false;
                showWeapon = wpnObj["Show"]?.Value<bool>() ?? true;
            }

            if (equip["Visor"] is JObject visorObj)
            {
                applyVisor = visorObj["Apply"]?.Value<bool>() ?? false;
                visorToggled = visorObj["IsToggled"]?.Value<bool>() ?? false;
            }

            if (equip["VieraEars"] is JObject earsObj)
            {
                applyVieraEars = earsObj["Apply"]?.Value<bool>() ?? false;
                showVieraEars = earsObj["Show"]?.Value<bool>() ?? true;
            }
        }

        var mods = new List<DecodedModEntry>();
        var modSigBuilder = new StringBuilder();
        if (designObj["Mods"] is JArray modsArr)
        {
            foreach (var mToken in modsArr)
            {
                if (mToken is not JObject mObj)
                    continue;

                var dir = mObj["Directory"]?.ToString()?.Trim() ?? string.Empty;
                var name = mObj["Name"]?.ToString()?.Trim() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(dir) && string.IsNullOrWhiteSpace(name))
                    continue;

                if (mObj["Remove"]?.Value<bool>() == true)
                    continue;

                var stateStr = mObj["State"]?.ToString();
                var inherit = mObj["Inherit"]?.Value<bool>() ??
                              mObj["ForceInherit"]?.Value<bool>() ??
                              string.Equals(stateStr, "Inherited", StringComparison.OrdinalIgnoreCase);

                bool? enabledNullable = mObj["Enabled"]?.Type == JTokenType.Boolean
                    ? mObj["Enabled"]!.Value<bool>()
                    : stateStr switch
                    {
                        "Enabled" => true,
                        "Disabled" => false,
                        _ => null,
                    };

                if (!inherit && !enabledNullable.HasValue)
                    continue;

                var priority = mObj["Priority"]?.Value<int>() ?? 0;
                var settings = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
                if (mObj["Settings"] is JObject settingsObj)
                {
                    foreach (var sProp in settingsObj.Properties())
                    {
                        if (sProp.Value is JArray arr)
                            settings[sProp.Name] = arr.Select(x => x.ToString()).ToList();
                        else if (sProp.Value is JValue sv)
                            settings[sProp.Name] = [sv.ToString()];
                    }
                }

                var entry = new DecodedModEntry
                {
                    Directory = dir,
                    Name = name,
                    ForceInherit = inherit,
                    Enabled = enabledNullable ?? true,
                    Priority = priority,
                    Settings = settings,
                };
                mods.Add(entry);
                modSigBuilder.Append(dir).Append('|').Append(entry.Enabled).Append('|').Append(priority).Append(';');
            }
        }

        var hasDatapathOrFileSwaps =
            HasEffectiveDatapathSwaps(profile) ||
            profile.CustomModFileOverrides.Count > 0 ||
            !string.IsNullOrWhiteSpace(profile.CustomSkinTexPath);

        return new CompiledGlamourerOverride
        {
            Signature = signature,
            ApplyEquipment = _config.EnableGlamourerIntegration && profile.ApplyEquipment,
            ApplyCustomization = _config.EnableGlamourerIntegration && profile.ApplyCustomization,
            CutsceneSafeMode = profile.CutsceneSafeMode && _config.GlamourerCutsceneSafeMode,
            ForceHuman = profile.ForceHumanModelIdForDemiHuman && _config.GlamourerForceHumanModelId,
            TargetModelId = targetModelId,
            CustomizeBytes = custBytes,
            CustomizeApplyMasks = custMasks,
            Equipment = equipSlots,
            EquipmentApply = equipApply,
            StainApply = stainApply,
            ApplyHat = applyHat,
            ShowHat = showHat,
            ApplyWeapon = applyWeapon,
            ShowWeapon = showWeapon,
            ApplyVisor = applyVisor,
            VisorToggled = visorToggled,
            ApplyVieraEars = applyVieraEars,
            ShowVieraEars = showVieraEars,
            Mods = mods,
            ModsSignature = modSigBuilder.ToString(),
            SourceProfile = profile.Clone(),
            HasDatapathOrFileSwaps = hasDatapathOrFileSwaps,
        };
    }

    private static (byte Stain0, byte Stain1) ReadGlamourerStains(JObject slotObj)
    {
        byte s0 = 0;
        byte s1 = 0;

        if (slotObj["Stains"] is JArray stainArr)
        {
            if (stainArr.Count > 0) s0 = (byte)Math.Clamp(stainArr[0].Value<int>(), 0, 255);
            if (stainArr.Count > 1) s1 = (byte)Math.Clamp(stainArr[1].Value<int>(), 0, 255);
        }
        else
        {
            s0 = (byte)Math.Clamp(slotObj["Stain"]?.Value<int>() ?? slotObj["Stain1"]?.Value<int>() ?? 0, 0, 255);
            s1 = (byte)Math.Clamp(slotObj["Stain2"]?.Value<int>() ?? 0, 0, 255);
        }

        return (s0, s1);
    }

    private static EquipmentModelId ResolveEquipmentModelFromGlamourerItemId(
        ulong itemId,
        uint equipSlotEnumVal,
        bool isAcc,
        Lumina.Excel.ExcelSheet<Item>? itemSheet)
    {
        if (itemId == 0 || (itemId >= uint.MaxValue - 512 && itemId <= uint.MaxValue))
        {
            var isSmallclothesNpc = itemId >= uint.MaxValue - 300 && itemId < uint.MaxValue - 180;
            return isSmallclothesNpc && !isAcc && equipSlotEnumVal != 3u
                ? new EquipmentModelId { Id = 9903, Variant = 1 }
                : new EquipmentModelId { Id = 0, Variant = 0 };
        }

        if ((itemId & (1ul << 48)) != 0)
        {
            return new EquipmentModelId
            {
                Id = (ushort)(itemId & 0xFFFF),
                Variant = (byte)((itemId >> 32) & 0xFF),
            };
        }

        if (itemId <= uint.MaxValue && itemSheet is not null && itemSheet.TryGetRow((uint)itemId, out var row))
        {
            var packed = row.ModelMain;
            return new EquipmentModelId
            {
                Id = (ushort)(packed & 0xFFFF),
                Variant = (byte)((packed >> 16) & 0xFF),
            };
        }

        return new EquipmentModelId { Id = 0, Variant = 0 };
    }

    private static bool TryMapCustomizeKey(string key, out int byteIdx, out byte mask)
    {
        switch (key.ToLowerInvariant())
        {
            case "race": byteIdx = 0; mask = 0xFF; return true;
            case "gender": byteIdx = 1; mask = 0xFF; return true;
            case "bodytype": byteIdx = 2; mask = 0xFF; return true;
            case "height": byteIdx = 3; mask = 0xFF; return true;
            case "clan": byteIdx = 4; mask = 0xFF; return true;
            case "face": case "headstyle": byteIdx = 5; mask = 0xFF; return true;
            case "hairstyle": case "hair style": byteIdx = 6; mask = 0xFF; return true;
            case "highlights": case "enablehighlights": byteIdx = 7; mask = 0x80; return true;
            case "skincolor": byteIdx = 8; mask = 0xFF; return true;
            case "eyecolorright": case "righteye": byteIdx = 9; mask = 0xFF; return true;
            case "haircolor": byteIdx = 10; mask = 0xFF; return true;
            case "highlightscolor": byteIdx = 11; mask = 0xFF; return true;
            case "facialfeature1": byteIdx = 12; mask = 0x01; return true;
            case "facialfeature2": byteIdx = 12; mask = 0x02; return true;
            case "facialfeature3": byteIdx = 12; mask = 0x04; return true;
            case "facialfeature4": byteIdx = 12; mask = 0x08; return true;
            case "facialfeature5": byteIdx = 12; mask = 0x10; return true;
            case "facialfeature6": byteIdx = 12; mask = 0x20; return true;
            case "facialfeature7": byteIdx = 12; mask = 0x40; return true;
            case "legacytattoo": byteIdx = 12; mask = 0x80; return true;
            case "tattoocolor": case "featurecolor": byteIdx = 13; mask = 0xFF; return true;
            case "eyebrows": case "eyebrowstyle": byteIdx = 14; mask = 0xFF; return true;
            case "eyecolorleft": case "lefteye": byteIdx = 15; mask = 0xFF; return true;
            case "eyeshape": case "smallpupils": byteIdx = 16; mask = 0x7F; return true;
            case "smalliris": byteIdx = 16; mask = 0x80; return true;
            case "nose": case "nosestyle": byteIdx = 17; mask = 0xFF; return true;
            case "jaw": case "jawstyle": byteIdx = 18; mask = 0xFF; return true;
            case "mouth": case "mouthstyle": byteIdx = 19; mask = 0x7F; return true;
            case "lipstick": case "enablelipstick": byteIdx = 19; mask = 0x80; return true;
            case "lipcolor": byteIdx = 20; mask = 0xFF; return true;
            case "musclemass": case "muscletone": byteIdx = 21; mask = 0xFF; return true;
            case "tailshape": byteIdx = 22; mask = 0xFF; return true;
            case "bustsize": byteIdx = 23; mask = 0xFF; return true;
            case "facepaint": byteIdx = 24; mask = 0x7F; return true;
            case "facepaintreversed": case "reversefacepaint": byteIdx = 24; mask = 0x80; return true;
            case "facepaintcolor": byteIdx = 25; mask = 0xFF; return true;
            default: byteIdx = 0; mask = 0; return false;
        }
    }

    private unsafe (string Name, uint ModelChara1, uint ModelChara2) ExtractActorIdentity(Character* chara)
    {
        var mc1 = chara->ModelContainer.ModelCharaId > 0 ? (uint)chara->ModelContainer.ModelCharaId : 0u;
        var mc2 = chara->ModelContainer.ModelCharaId_2 >= 0 ? (uint)chara->ModelContainer.ModelCharaId_2 : 0u;

        var actorName = string.Empty;
        try
        {
            var objRef = _objectTable.CreateObjectReference((nint)chara);
            actorName = objRef?.Name.TextValue ?? string.Empty;
        }
        catch
        {
            // Fallback to reading raw null-terminated name buffer below
        }

        if (string.IsNullOrWhiteSpace(actorName))
        {
            var rawSpan = chara->GameObject.Name;
            var nullIdx = rawSpan.IndexOf((byte)0);
            var slice = nullIdx >= 0 ? rawSpan[..nullIdx] : rawSpan;
            if (slice.Length > 0)
                actorName = Encoding.UTF8.GetString(slice);
        }

        var objIdx = chara->GameObject.ObjectIndex;
        if ((string.IsNullOrWhiteSpace(actorName) || (mc1 == 0 && mc2 == 0)) && objIdx >= 200 && IsPenumbraAvailable)
        {
            try
            {
                var parentIdx = _penumbraGetCutsceneParentIndex.InvokeFunc(objIdx);
                if (parentIdx >= 0 && parentIdx < _objectTable.Length)
                {
                    var parentObj = _objectTable[parentIdx];
                    if (parentObj is not null)
                    {
                        if (string.IsNullOrWhiteSpace(actorName))
                            actorName = parentObj.Name.TextValue;
                        if (parentObj.Address != nint.Zero)
                        {
                            var parentChara = (Character*)parentObj.Address;
                            if (mc1 == 0 && parentChara->ModelContainer.ModelCharaId > 0)
                                mc1 = (uint)parentChara->ModelContainer.ModelCharaId;
                            if (mc2 == 0 && parentChara->ModelContainer.ModelCharaId_2 >= 0)
                                mc2 = (uint)parentChara->ModelContainer.ModelCharaId_2;
                        }
                    }
                }
            }
            catch
            {
                // Ignore cutscene parent query failures
            }
        }

        return (actorName.Trim(), mc1, mc2);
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

    private bool MatchesGlamourerProfile(
        GlamourerNpcProfile profile,
        string actorName,
        uint mc1,
        uint mc2,
        uint incomingModelId)
    {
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

    private unsafe CompiledGlamourerOverride? FindActiveOverrideForCharacter(
        Character* chara,
        uint incomingModelId,
        uint mc1,
        uint mc2,
        string resolvedName,
        out uint matchedProfileModelId)
    {
        matchedProfileModelId = 0;
        var actorAddr = (nint)chara;

        if (_suppressedActorAddresses.Contains(actorAddr))
            return null;

        if (_manualOverridesByAddress.TryGetValue(actorAddr, out var manual))
        {
            matchedProfileModelId = manual.Profile.ModelId;
            return manual.Compiled;
        }

        // Inherit manual overrides onto cutscene clone actors via Penumbra's CutsceneParentIndex
        var objIdx = chara->GameObject.ObjectIndex;
        if (objIdx >= 200 && IsPenumbraAvailable && _manualOverridesByAddress.Count > 0)
        {
            try
            {
                var parentIdx = _penumbraGetCutsceneParentIndex.InvokeFunc(objIdx);
                if (parentIdx >= 0 && parentIdx < _objectTable.Length)
                {
                    var parentObj = _objectTable[parentIdx];
                    if (parentObj is not null &&
                        parentObj.Address != nint.Zero &&
                        !_suppressedActorAddresses.Contains(parentObj.Address) &&
                        _manualOverridesByAddress.TryGetValue(parentObj.Address, out var parentManual))
                    {
                        matchedProfileModelId = parentManual.Profile.ModelId;
                        return parentManual.Compiled;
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
                if (!p.AutoApply || !HasAnyProfileEffect(p))
                    continue;

                if (MatchesGlamourerProfile(p, resolvedName, mc1, mc2, incomingModelId))
                {
                    matchedProfileModelId = p.ModelId;
                    return GetOrCompileProfile(p);
                }
            }
        }

        return null;
    }

    private bool ApplyDesignModsToCollection(Guid collectionId, CompiledGlamourerOverride compiled)
    {
        if (!IsPenumbraAvailable || collectionId == Guid.Empty)
            return false;

        if (!_config.EnablePenumbraTempMods || !_config.EnableDesignModOverrides || compiled.Mods.Count == 0)
        {
            if (_appliedTempModSettingsSigByCollection.Remove(collectionId))
            {
                try { _penumbraRemoveAllTempModSettings.InvokeFunc(collectionId, BoneForgeTempModSettingKey); }
                catch { /* ignore */ }
                return true;
            }
            return false;
        }

        if (_appliedTempModSettingsSigByCollection.TryGetValue(collectionId, out var prevSig) &&
            string.Equals(prevSig, compiled.ModsSignature, StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            _penumbraRemoveAllTempModSettings.InvokeFunc(collectionId, BoneForgeTempModSettingKey);
            foreach (var mod in compiled.Mods)
            {
                _penumbraSetTempModSettings.InvokeFunc(
                    collectionId,
                    mod.Directory,
                    mod.Name,
                    (mod.ForceInherit, mod.Enabled, mod.Priority, mod.Settings),
                    "BoneForge",
                    BoneForgeTempModSettingKey);
            }
            _appliedTempModSettingsSigByCollection[collectionId] = compiled.ModsSignature;
            return true;
        }
        catch (Exception ex)
        {
            _log.Debug($"Penumbra temporary mod settings skipped: {ex.Message}");
            return false;
        }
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
            var incomingModelId = *(uint*)modelIdPtr;
            var (actorName, mc1, mc2) = ExtractActorIdentity(chara);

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

            if (!isNativeNonHuman &&
                !compiled.ForceHuman &&
                !compiled.HasDatapathOrFileSwaps &&
                !compiled.ApplyCustomization &&
                !compiled.ApplyEquipment &&
                compiled.Mods.Count == 0)
            {
                return;
            }

            // Human / Penumbra datapath swaps FIRST before CharacterBase is constructed
            if (compiled.SourceProfile is { } srcProfile)
            {
                var effectiveName = string.IsNullOrWhiteSpace(actorName) ? srcProfile.ProfileName : actorName;
                if (compiled.HasDatapathOrFileSwaps || (isNativeNonHuman && string.IsNullOrWhiteSpace(srcProfile.DesignData)))
                {
                    var nativeCode = nativeMeta?.NativeCode ?? srcProfile.NativeAssetDataPath;
                    var designBaseCode = ResolveHumanBaseCodeFromCustomize(compiled.CustomizeBytes);
                    var activeSwaps = srcProfile.TranslateNativeMotionsToHuman ? null : srcProfile.ParentBoneDatapathSwaps;
                    ApplyPenumbraHumanSkeletonSwapInternal(
                        chara->GameObject.ObjectIndex,
                        effectiveName,
                        nativeCode,
                        srcProfile.NativeSkeletonPath,
                        srcProfile.TargetHumanBaseCode,
                        extraModFiles: srcProfile.CustomModFileOverrides,
                        parentBoneDatapathSwaps: activeSwaps,
                        customSkinTexPath: srcProfile.CustomSkinTexPath,
                        triggerRedraw: false,
                        overrideCollectionId: collectionId,
                        extraSourceHumanCodes: [designBaseCode]);
                }
                else
                {
                    ClearPenumbraTempModForActor(chara->GameObject.ObjectIndex, effectiveName);
                }
            }

            ApplyDesignModsToCollection(collectionId, compiled);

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

            _pendingCreatedActors[gameObjectPtr] = (gameObjectPtr, compiled, nativeMeta);
            _activeCreatingActorPtr = gameObjectPtr;
            _log.Debug($"BoneForge transformed CreatingCharacterBase for '{actorName}' (Model {incomingModelId} -> {compiled.TargetModelId}, Native={nativeMeta?.NativeCode ?? "Human"}).");
        }
        catch (Exception ex)
        {
            _log.Warning($"OnCreatingCharacterBase error: {ex.Message}");
        }
    }

    private unsafe void OnCreatedCharacterBase(nint gameObjectPtr, Guid collectionId, nint drawObjectPtr)
    {
        if (_activeCreatingActorPtr == gameObjectPtr)
            _activeCreatingActorPtr = nint.Zero;

        if (gameObjectPtr == nint.Zero)
            return;

        if (!_pendingCreatedActors.Remove(gameObjectPtr, out var pending))
            return;

        try
        {
            if (drawObjectPtr != nint.Zero)
            {
                var chara = (Character*)gameObjectPtr;
                var cb = (CharacterBase*)drawObjectPtr;
                var c = pending.Compiled;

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

                    if (c.ApplyHat)
                        chara->DrawData.HideHeadgear(0, !c.ShowHat);

                    if (c.ApplyWeapon)
                        chara->DrawData.HideWeapons(!c.ShowWeapon);

                    var effectiveMeta = pending.NativeMeta ?? new ConvertedActorMeta(
                        pending.ActorAddress,
                        chara->GameObject.ObjectIndex,
                        0,
                        0,
                        string.Empty,
                        string.Empty,
                        TranslateNativeMotionsToHuman: false);

                    _convertedActorsByDrawObj[drawObjectPtr] = effectiveMeta;
                    if (pending.NativeMeta is not null)
                    {
                        _papRouteCache.Clear();
                        _tmbRouteCache.Clear();
                    }
                    SyncConvertedActorAnimationBindings(cb, effectiveMeta);
                }

                _appliedGlamourerByAddress[pending.ActorAddress] = (drawObjectPtr, c.Signature);
            }
        }
        catch (Exception ex)
        {
            _log.Debug($"OnCreatedCharacterBase post-apply warning: {ex.Message}");
        }
    }

    private unsafe (bool IsNonHuman, CharacterBase.ModelType CurrentModelType, uint EffectiveModelCharaId, nint DrawObjPtr, nint ActorAddress) InspectLiveActorState(int objectIndex)
    {
        if (objectIndex < 0 || objectIndex >= _objectTable.Length)
            return (false, 0, 0, nint.Zero, nint.Zero);

        var obj = _objectTable[objectIndex];
        if (obj is null || obj.Address == nint.Zero)
            return (false, 0, 0, nint.Zero, nint.Zero);

        var chara = (Character*)obj.Address;
        var mc1 = chara->ModelContainer.ModelCharaId > 0 ? (uint)chara->ModelContainer.ModelCharaId : 0u;
        var mc2 = chara->ModelContainer.ModelCharaId_2 >= 0 ? (uint)chara->ModelContainer.ModelCharaId_2 : 0u;
        var effMc = mc2 > 0 ? mc2 : mc1;

        var drawObj = chara->GameObject.DrawObject;
        var drawPtr = (nint)drawObj;
        CharacterBase.ModelType modelType = 0;
        if (drawObj != null && drawObj->GetObjectType() == ObjectType.CharacterBase)
            modelType = ((CharacterBase*)drawObj)->GetModelType();

        var isNonHuman = effMc != 0 || (drawObj != null && modelType != CharacterBase.ModelType.Human);
        return (isNonHuman, modelType, effMc, drawPtr, obj.Address);
    }

    public (bool Success, string Message) ApplyGlamourerDesignToNpc(
        int objectIndex,
        string actorName,
        GlamourerNpcProfile profile,
        bool forceRedraw = false)
    {
        var effectiveDatapathSwaps = profile.TranslateNativeMotionsToHuman
            ? null
            : profile.ParentBoneDatapathSwaps;
        var hasDatapathOrFileSwaps =
            HasEffectiveDatapathSwaps(profile) ||
            profile.CustomModFileOverrides.Count > 0 ||
            !string.IsNullOrWhiteSpace(profile.CustomSkinTexPath);

        if (!profile.ApplyEquipment && !profile.ApplyCustomization && !hasDatapathOrFileSwaps)
        {
            var cleared = ClearPenumbraTempModForActor(objectIndex, actorName);
            if (cleared)
            {
                try { _penumbraRedrawObject.InvokeAction(objectIndex, 0); } catch { /* ignore */ }
                return (true, $"Cleared datapath swaps and redrew '{actorName}'.");
            }
            return (false, "Enable Apply Equipment, Apply Customization, or add Datapath Swaps on the profile.");
        }

        JObject? designObj = null;
        if (!string.IsNullOrWhiteSpace(profile.DesignData) &&
            (!TryDecodeGlamourerDesign(profile.DesignData, out designObj, out var parseStatus) || designObj is null))
        {
            return (false, parseStatus);
        }

        if (designObj is null && !HasAnyProfileEffect(profile))
            return (false, "Profile has no Glamourer design, Human base, or parent bone datapath swaps configured.");

        designObj ??= SynthesizeHumanBaseDesign(profile);

        var compiled = GetOrCompileProfile(profile);
        if (compiled is null)
            return (false, "Failed to compile Glamourer design override.");

        var state = InspectLiveActorState(objectIndex);
        if (state.ActorAddress != nint.Zero)
            _suppressedActorAddresses.Remove(state.ActorAddress);

        var designBaseCode = ResolveHumanBaseCodeFromCustomize(compiled.CustomizeBytes);

        if (state.IsNonHuman)
        {
            if (!IsPenumbraAvailable)
                return (false, "Penumbra IPC unavailable (required to transform non-human NPCs).");

            try
            {
                if (state.ActorAddress != nint.Zero)
                {
                    _manualOverridesByAddress[state.ActorAddress] = (profile.Clone(), compiled);
                    _appliedGlamourerByAddress.Remove(state.ActorAddress);
                    _lastRedrawTickByAddress[state.ActorAddress] = Environment.TickCount64;
                }

                var collInfo = _penumbraGetCollectionForObject.InvokeFunc(objectIndex);
                if (collInfo.ObjectValid && collInfo.EffectiveCollection.Id != Guid.Empty)
                    ApplyDesignModsToCollection(collInfo.EffectiveCollection.Id, compiled);

                if (hasDatapathOrFileSwaps || string.IsNullOrWhiteSpace(profile.DesignData))
                {
                    var nativeCode = TryResolveModelCharaAssetCode(state.EffectiveModelCharaId);
                    ApplyPenumbraHumanSkeletonSwapInternal(
                        objectIndex,
                        actorName,
                        string.IsNullOrEmpty(nativeCode) ? profile.NativeAssetDataPath : nativeCode,
                        profile.NativeSkeletonPath,
                        profile.TargetHumanBaseCode,
                        extraModFiles: profile.CustomModFileOverrides,
                        parentBoneDatapathSwaps: effectiveDatapathSwaps,
                        customSkinTexPath: profile.CustomSkinTexPath,
                        triggerRedraw: false,
                        extraSourceHumanCodes: [designBaseCode]);
                }
                else
                {
                    ClearPenumbraTempModForActor(objectIndex, actorName);
                }

                _penumbraRedrawObject.InvokeAction(objectIndex, 0);
                return (true, $"Injected Glamourer design '{profile.ProfileName}' onto non-human '{actorName}' (ModelChara #{state.EffectiveModelCharaId} -> Human).");
            }
            catch (Exception ex)
            {
                _log.Warning($"Non-human Glamourer injection failed for '{actorName}': {ex.Message}");
                return (false, $"Non-human Penumbra injection failed: {ex.Message}");
            }
        }

        var anyApplied = false;
        var swapsChanged = false;
        var modsChanged = false;
        if (IsPenumbraAvailable)
        {
            try
            {
                var collInfo = _penumbraGetCollectionForObject.InvokeFunc(objectIndex);
                if (collInfo.ObjectValid && collInfo.EffectiveCollection.Id != Guid.Empty)
                    modsChanged = ApplyDesignModsToCollection(collInfo.EffectiveCollection.Id, compiled);
            }
            catch { /* ignore */ }

            if (hasDatapathOrFileSwaps)
            {
                var (pOk, _, _, changed) = ApplyPenumbraHumanSkeletonSwapInternal(
                    objectIndex,
                    actorName,
                    profile.NativeAssetDataPath,
                    profile.NativeSkeletonPath,
                    profile.TargetHumanBaseCode,
                    extraModFiles: profile.CustomModFileOverrides,
                    parentBoneDatapathSwaps: effectiveDatapathSwaps,
                    customSkinTexPath: profile.CustomSkinTexPath,
                    triggerRedraw: false,
                    extraSourceHumanCodes: [designBaseCode]);
                anyApplied |= pOk;
                swapsChanged |= changed;
            }
            else if (ClearPenumbraTempModForActor(objectIndex, actorName))
            {
                anyApplied = true;
                swapsChanged = true;
            }
        }

        if (!IsGlamourerAvailable || !_config.EnableGlamourerIntegration)
        {
            if ((forceRedraw || swapsChanged || modsChanged) && IsPenumbraAvailable)
            {
                try
                {
                    if (state.ActorAddress != nint.Zero)
                        _lastRedrawTickByAddress[state.ActorAddress] = Environment.TickCount64;
                    _penumbraRedrawObject.InvokeAction(objectIndex, 0);
                }
                catch { /* ignore */ }
            }

            if (!_config.EnableGlamourerIntegration)
            {
                return anyApplied
                    ? (true, $"Applied Penumbra swaps for '{profile.ProfileName}' onto '{actorName}' (Glamourer integration disabled in Settings).")
                    : (false, "Glamourer integration is disabled in Settings.");
            }

            return anyApplied
                ? (true, $"Applied parent bone datapath swaps for '{profile.ProfileName}' onto '{actorName}'.")
                : (false, "Glamourer IPC unavailable.");
        }

        try
        {
            if (state.ActorAddress != nint.Zero)
                _manualOverridesByAddress[state.ActorAddress] = (profile.Clone(), compiled);

            var payload = BuildSafeDesignPayload(designObj, profile);
            ulong flags = 1ul;
            if (profile.ApplyEquipment) flags |= 2ul;
            if (profile.ApplyCustomization) flags |= 4ul;

            var ec = _glamourerApplyState.InvokeFunc(payload, objectIndex, 0u, flags);
            if (ec != 0 && !anyApplied)
                return (false, $"Glamourer ApplyState returned code {ec} for '{actorName}'.");

            var isCutsceneActor = objectIndex >= 200;
            var modeChanged = false;
            var missingConvertedMeta = false;
            if (state.DrawObjPtr != nint.Zero)
            {
                if (_convertedActorsByDrawObj.TryGetValue(state.DrawObjPtr, out var existingMeta))
                {
                    if (existingMeta.TranslateNativeMotionsToHuman != profile.TranslateNativeMotionsToHuman)
                    {
                        modeChanged = true;
                        _convertedActorsByDrawObj[state.DrawObjPtr] = existingMeta with
                        {
                            TranslateNativeMotionsToHuman = profile.TranslateNativeMotionsToHuman,
                        };
                        _papRouteCache.Clear();
                        _tmbRouteCache.Clear();
                    }
                }
                else if (HasNativeAssetOrModelId(profile, state.EffectiveModelCharaId))
                {
                    missingConvertedMeta = true;
                }
                else
                {
                    unsafe
                    {
                        var cb = (CharacterBase*)state.DrawObjPtr;
                        if (cb != null && cb->GetModelType() == CharacterBase.ModelType.Human && state.ActorAddress != nint.Zero)
                        {
                            TryEnsureHumanPathHooks((Human*)cb);
                            TryEnsureCreateAnimControlHook();
                            TryEnsureFinishAnimationHook();
                            var faceOnlyMeta = new ConvertedActorMeta(
                                state.ActorAddress,
                                objectIndex,
                                0,
                                0,
                                string.Empty,
                                string.Empty,
                                TranslateNativeMotionsToHuman: false);
                            _convertedActorsByDrawObj[state.DrawObjPtr] = faceOnlyMeta;
                            SyncConvertedActorAnimationBindings(cb, faceOnlyMeta);
                        }
                    }
                }
            }

            var shouldRedraw = forceRedraw || swapsChanged || modsChanged || modeChanged || missingConvertedMeta || !profile.CutsceneSafeMode || (hasDatapathOrFileSwaps && !isCutsceneActor);
            if (shouldRedraw && IsPenumbraAvailable)
            {
                try
                {
                    if (state.ActorAddress != nint.Zero)
                    {
                        _appliedGlamourerByAddress.Remove(state.ActorAddress);
                        _lastRedrawTickByAddress[state.ActorAddress] = Environment.TickCount64;
                    }
                    _penumbraRedrawObject.InvokeAction(objectIndex, 0);
                }
                catch { /* ignore */ }
            }

            if (state.ActorAddress != nint.Zero && state.DrawObjPtr != nint.Zero && !shouldRedraw)
                _appliedGlamourerByAddress[state.ActorAddress] = (state.DrawObjPtr, compiled.Signature);

            return (true, $"Injected Glamourer profile '{profile.ProfileName}' onto '{actorName}' (bones & animations preserved).");
        }
        catch (Exception ex)
        {
            _log.Warning($"Glamourer NPC injection failed for '{actorName}': {ex.Message}");
            return (false, $"Glamourer IPC call failed: {ex.Message}");
        }
    }

    public (bool Success, string Message) RevertNpcGlamourerDesign(int objectIndex, bool cutsceneSafeMode = true)
    {
        var state = InspectLiveActorState(objectIndex);
        if (state.DrawObjPtr != nint.Zero)
        {
            _convertedActorsByDrawObj.Remove(state.DrawObjPtr);
            _weightedFaceBonesSigByDrawObj.Remove(state.DrawObjPtr);
        }

        if (state.ActorAddress != nint.Zero)
        {
            _suppressedActorAddresses.Add(state.ActorAddress);
            _manualOverridesByAddress.Remove(state.ActorAddress);
            _appliedGlamourerByAddress.Remove(state.ActorAddress);
        }

        if (_convertedActorsByDrawObj.Count == 0)
            RestoreAllRemappedBindings();

        var anyOk = false;
        var messages = new List<string>();

        if (IsPenumbraAvailable)
        {
            try
            {
                var collInfo = _penumbraGetCollectionForObject.InvokeFunc(objectIndex);
                if (collInfo.ObjectValid && collInfo.EffectiveCollection.Id != Guid.Empty)
                {
                    _penumbraRemoveAllTempModSettings.InvokeFunc(collInfo.EffectiveCollection.Id, BoneForgeTempModSettingKey);
                    _appliedTempModSettingsSigByCollection.Remove(collInfo.EffectiveCollection.Id);
                }
            }
            catch
            {
                // Ignore temp mod cleanup warnings
            }
        }

        if (_config.EnableGlamourerIntegration && IsGlamourerAvailable)
        {
            try
            {
                var ec = _glamourerRevertState.InvokeFunc(objectIndex, 0u, 6ul);
                if (ec == 0)
                {
                    anyOk = true;
                    messages.Add("Reverted Glamourer state");
                }
            }
            catch (Exception ex)
            {
                messages.Add($"Glamourer revert warning: {ex.Message}");
            }
        }

        if ((state.IsNonHuman || !cutsceneSafeMode) && IsPenumbraAvailable)
        {
            try
            {
                _penumbraRedrawObject.InvokeAction(objectIndex, 0);
                anyOk = true;
                messages.Add("Redrew target back to native model");
            }
            catch { /* ignore */ }
        }

        return (anyOk, messages.Count > 0 ? string.Join("; ", messages) + "." : "Reverted target.");
    }

    private void SyncLinkedGlamourerDesigns(Configuration config, long nowTicks, bool ignoreToggle = false)
    {
        if (!ignoreToggle && !config.SyncGlamourerDesignsLive)
            return;

        TryEnsureGlamourDesignsWatcher();

        var dueByPoll = nowTicks - _lastDesignSyncCheckTick >= 1500;
        if (!_designFilesChangedPending && !dueByPoll)
            return;

        _designFilesChangedPending = false;
        _lastDesignSyncCheckTick = nowTicks;

        if (string.IsNullOrWhiteSpace(_pluginConfigsDir) || config.GlamourerProfiles.Count == 0)
            return;

        var designsRoot = Path.Combine(_pluginConfigsDir, "Glamourer", "designs");
        if (!Directory.Exists(designsRoot))
            return;

        bool indexBuilt = false;
        void EnsureIdentifierIndex()
        {
            if (indexBuilt)
                return;
            indexBuilt = true;
            _designFileByIdentifier.Clear();
            try
            {
                foreach (var file in Directory.EnumerateFiles(designsRoot, "*.json", SearchOption.AllDirectories))
                {
                    try
                    {
                        var text = File.ReadAllText(file);
                        if (string.IsNullOrWhiteSpace(text) || !text.TrimStart().StartsWith('{'))
                            continue;
                        var obj = JObject.Parse(text);
                        var id = obj["Identifier"]?.ToString()?.Trim();
                        if (!string.IsNullOrWhiteSpace(id))
                            _designFileByIdentifier[id] = file;
                    }
                    catch
                    {
                        // Ignore files mid-write or malformed
                    }
                }
            }
            catch
            {
                // Ignore enumeration failures
            }
        }

        var anyUpdated = false;
        foreach (var profile in config.GlamourerProfiles)
        {
            if (!profile.SyncWithGlamourerDesign)
                continue;

            var hasSourceId = !string.IsNullOrWhiteSpace(profile.SourceDesignIdentifier);
            var hasSourcePath = !string.IsNullOrWhiteSpace(profile.SourceDesignFilePath);
            if (!hasSourceId && !hasSourcePath)
                continue;

            var targetPath = hasSourcePath && File.Exists(profile.SourceDesignFilePath)
                ? profile.SourceDesignFilePath
                : string.Empty;

            if (string.IsNullOrEmpty(targetPath) && hasSourceId)
            {
                EnsureIdentifierIndex();
                _designFileByIdentifier.TryGetValue(profile.SourceDesignIdentifier, out targetPath);
            }

            if (string.IsNullOrEmpty(targetPath) || !File.Exists(targetPath))
                continue;

            try
            {
                var writeTicks = File.GetLastWriteTimeUtc(targetPath).Ticks;
                var pathChanged = !string.Equals(profile.SourceDesignFilePath, targetPath, StringComparison.OrdinalIgnoreCase);
                if (!pathChanged &&
                    _designFileLastWriteTicks.TryGetValue(targetPath, out var prevTicks) &&
                    prevTicks == writeTicks)
                {
                    continue;
                }

                var raw = File.ReadAllText(targetPath);
                if (string.IsNullOrWhiteSpace(raw) || !raw.TrimStart().StartsWith('{'))
                    continue;

                if (!TryDecodeGlamourerDesign(raw, out var obj, out _) || obj is null)
                    continue;

                var fileId = obj["Identifier"]?.ToString()?.Trim() ?? string.Empty;
                if (hasSourceId && !string.IsNullOrEmpty(fileId) &&
                    !string.Equals(fileId, profile.SourceDesignIdentifier, StringComparison.OrdinalIgnoreCase))
                {
                    EnsureIdentifierIndex();
                    if (_designFileByIdentifier.TryGetValue(profile.SourceDesignIdentifier, out var movedPath) &&
                        File.Exists(movedPath))
                    {
                        targetPath = movedPath;
                        writeTicks = File.GetLastWriteTimeUtc(targetPath).Ticks;
                        raw = File.ReadAllText(targetPath);
                        if (!TryDecodeGlamourerDesign(raw, out obj, out _) || obj is null)
                            continue;
                        fileId = obj["Identifier"]?.ToString()?.Trim() ?? fileId;
                    }
                }

                _designFileLastWriteTicks[targetPath] = writeTicks;
                if (!string.IsNullOrEmpty(fileId))
                    _designFileByIdentifier[fileId] = targetPath;

                var designChanged = !string.Equals(raw.Trim(), (profile.DesignData ?? string.Empty).Trim(), StringComparison.Ordinal);
                pathChanged = !string.Equals(profile.SourceDesignFilePath, targetPath, StringComparison.OrdinalIgnoreCase);

                if (designChanged || pathChanged)
                {
                    profile.DesignData = raw;
                    profile.SourceDesignFilePath = targetPath;
                    if (!string.IsNullOrEmpty(fileId))
                        profile.SourceDesignIdentifier = fileId;
                    profile.TargetHumanBaseCode = ResolveHumanBaseCodeFromGlamourerDesign(raw, profile.TargetHumanBaseCode);
                    profile.UpdatedAt = DateTimeOffset.UtcNow;

                    var recompiled = GetOrCompileProfile(profile);
                    if (recompiled is not null)
                    {
                        foreach (var addr in _manualOverridesByAddress.Keys.ToList())
                        {
                            if (string.Equals(_manualOverridesByAddress[addr].Profile.Id, profile.Id, StringComparison.OrdinalIgnoreCase))
                                _manualOverridesByAddress[addr] = (profile.Clone(), recompiled);
                        }
                    }

                    _pendingSyncRedrawProfileIds.Add(profile.Id);
                    anyUpdated = true;
                }
            }
            catch
            {
                // Transient file lock while Glamourer writes; retry next poll
            }
        }

        if (anyUpdated)
        {
            _compiledDesignCache.Clear();
            _lastRedrawTickByAddress.Clear();
            _forceGlamourerScan = true;
            DesignSyncRevision++;
        }
    }

    public unsafe void ProcessAutoGlamourerProfiles(IObjectTable objectTable, Configuration config)
    {
        _activeCreatingActorPtr = nint.Zero;
        if (_resolvePapHook is null || _resolveTmbHook is null)
            TryEnsureHumanPathHooksFromObjectTable();

        ProcessConvertedActorAnimations();

        if (!IsGlamourerAvailable && !IsPenumbraAvailable)
            return;

        var now = Environment.TickCount64;
        SyncLinkedGlamourerDesigns(config, now);

        if (!_forceGlamourerScan && now - _lastGlamourerScanTick < 350)
            return;

        _lastGlamourerScanTick = now;
        _forceGlamourerScan = false;

        if (config.GlamourerProfiles.Count == 0 && _manualOverridesByAddress.Count == 0)
            return;

        var activeProfiles = config.EnableNpcProfileAutoApply
            ? config.GlamourerProfiles.Where(p => p.AutoApply && HasAnyProfileEffect(p)).ToList()
            : [];
        if (activeProfiles.Count == 0 && _manualOverridesByAddress.Count == 0)
            return;

        if (_appliedGlamourerByAddress.Count > 512)
            _appliedGlamourerByAddress.Clear();
        if (_lastRedrawTickByAddress.Count > 512)
            _lastRedrawTickByAddress.Clear();

        foreach (var obj in objectTable)
        {
            if (obj is null || obj.Address == nint.Zero)
                continue;

            var actorAddr = obj.Address;
            if (_suppressedActorAddresses.Contains(actorAddr))
                continue;

            var chara = (Character*)actorAddr;
            var drawObj = chara->GameObject.DrawObject;
            var drawPtr = (nint)drawObj;
            if (drawPtr == nint.Zero)
                continue;

            var (actorName, mc1, mc2) = ExtractActorIdentity(chara);
            var effMc = mc2 > 0 ? mc2 : mc1;

            GlamourerNpcProfile? matched = null;
            if (_manualOverridesByAddress.TryGetValue(actorAddr, out var manual))
            {
                matched = manual.Profile;
            }
            else
            {
                for (var i = 0; i < activeProfiles.Count; i++)
                {
                    if (MatchesGlamourerProfile(activeProfiles[i], actorName, mc1, mc2, 0))
                    {
                        matched = activeProfiles[i];
                        break;
                    }
                }
            }

            if (matched is null)
                continue;

            var signature = BuildProfileSignature(matched);
            var currentModelType = drawObj->GetObjectType() == ObjectType.CharacterBase
                ? ((CharacterBase*)drawObj)->GetModelType()
                : 0;
            var isNativeNonHuman = effMc != 0 || (currentModelType != 0 && currentModelType != CharacterBase.ModelType.Human);

            if (_appliedGlamourerByAddress.TryGetValue(actorAddr, out var prev) &&
                prev.DrawObjPtr == drawPtr &&
                prev.Signature == signature)
            {
                if (!isNativeNonHuman &&
                    currentModelType == CharacterBase.ModelType.Human &&
                    !_convertedActorsByDrawObj.ContainsKey(drawPtr))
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
                        TranslateNativeMotionsToHuman: false);
                    _convertedActorsByDrawObj[drawPtr] = faceOnlyMeta;
                    SyncConvertedActorAnimationBindings(cb, faceOnlyMeta);
                }

                if (!isNativeNonHuman || !matched.ForceHumanModelIdForDemiHuman || currentModelType == CharacterBase.ModelType.Human)
                    continue;
            }

            var forceRedraw = _pendingSyncRedrawProfileIds.Remove(matched.Id) && config.AutoRedrawOnDesignSync;

            if (isNativeNonHuman)
            {
                if (!forceRedraw && _lastRedrawTickByAddress.TryGetValue(actorAddr, out var lastRedraw) && now - lastRedraw < 1500)
                    continue;

                var (ok, _) = ApplyGlamourerDesignToNpc(obj.ObjectIndex, string.IsNullOrWhiteSpace(actorName) ? $"Model#{effMc}" : actorName, matched, forceRedraw);
                if (ok)
                    _lastRedrawTickByAddress[actorAddr] = now;
            }
            else if (IsGlamourerAvailable ||
                     HasEffectiveDatapathSwaps(matched) ||
                     matched.CustomModFileOverrides.Count > 0 ||
                     !string.IsNullOrWhiteSpace(matched.CustomSkinTexPath))
            {
                if (!forceRedraw && _lastRedrawTickByAddress.TryGetValue(actorAddr, out var lastRedraw) && now - lastRedraw < 1500)
                    continue;

                var (ok, _) = ApplyGlamourerDesignToNpc(obj.ObjectIndex, actorName, matched, forceRedraw);
                if (ok)
                    _appliedGlamourerByAddress[actorAddr] = (drawPtr, signature);
            }
        }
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

    private unsafe ConvertedActorMeta? TryGetOrBridgeConvertedMeta(CharacterBase* charaBase)
    {
        if (charaBase == null)
            return null;

        if (_convertedActorsByDrawObj.TryGetValue((nint)charaBase, out var meta))
            return meta;

        if (_activeCreatingActorPtr != nint.Zero &&
            _pendingCreatedActors.TryGetValue(_activeCreatingActorPtr, out var pending) &&
            pending.NativeMeta is not null)
        {
            var creatingChara = (Character*)_activeCreatingActorPtr;
            var existingDraw = creatingChara->GameObject.DrawObject;
            if (existingDraw == null || (nint)existingDraw == (nint)charaBase)
            {
                _convertedActorsByDrawObj[(nint)charaBase] = pending.NativeMeta;
                return pending.NativeMeta;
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

        var meta = TryGetOrBridgeConvertedMeta(charaBase);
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

        var meta = TryGetOrBridgeConvertedMeta(charaBase);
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

        if (_papPathToDrawObj.Count > 2048)
            _papPathToDrawObj.Clear();

        var norm = path.Replace('\\', '/');
        _papPathToDrawObj[norm] = cbPtr;
    }

    private string? ResolveBestAnimationPath(ConvertedActorMeta meta, string humanPath, string animName, bool isTmb)
    {
        if (!humanPath.StartsWith("chara/human/", StringComparison.OrdinalIgnoreCase))
            return null;

        var cache = isTmb ? _tmbRouteCache : _papRouteCache;
        var cacheKey = $"{meta.ObjectIndex}|{meta.NativeCode}|{meta.TranslateNativeMotionsToHuman}|{humanPath}|{animName}";
        if (cache.TryGetValue(cacheKey, out var cached))
            return cached;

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
                var isModded = IsPathModdedInPenumbra(cand, meta.ObjectIndex);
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

        if (cache.Count > 1024)
            cache.Clear();
        cache[cacheKey] = chosen;
        return chosen;
    }

    private bool HasRichFacialClips(string gamePath, int objectIndex)
    {
        var resolved = ResolvePenumbraPath(gamePath, objectIndex);
        var cacheKey = !string.IsNullOrWhiteSpace(resolved) && File.Exists(resolved) ? resolved : gamePath;
        if (!_papClipsCache.TryGetValue(cacheKey, out var clips))
        {
            clips = ReadPapClipNames(gamePath, resolved);
            if (_papClipsCache.Count > 512)
                _papClipsCache.Clear();
            _papClipsCache[cacheKey] = clips;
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
        var resolved = ResolvePenumbraPath(gamePath, objectIndex);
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

        var resolved = ResolvePenumbraPath(gamePath, objectIndex);
        var cacheKey = !string.IsNullOrWhiteSpace(resolved) && File.Exists(resolved) ? resolved : gamePath;

        if (!_papClipsCache.TryGetValue(cacheKey, out var clips))
        {
            clips = ReadPapClipNames(gamePath, resolved);
            if (_papClipsCache.Count > 512)
                _papClipsCache.Clear();
            _papClipsCache[cacheKey] = clips;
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

    private bool IsPathModdedInPenumbra(string gamePath, int objectIndex = -1)
    {
        var resolved = ResolvePenumbraPath(gamePath, objectIndex);
        return !string.IsNullOrWhiteSpace(resolved) &&
               !string.Equals(resolved, gamePath, StringComparison.OrdinalIgnoreCase);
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
                if (pap != null)
                {
                    if (_papByBindingPtr.Count > 2048)
                        _papByBindingPtr.Clear();
                    _papByBindingPtr[(nint)animationBinding] = (nint)pap;
                }

                if (_convertedActorsByDrawObj.Count > 0 || _activeCreatingActorPtr != nint.Zero)
                {
                    matched = FindConvertedActorForController(controller, pap, animationBinding);
                    if (matched is { TargetCbPtr: not 0 } preMatch &&
                        (preMatch.PartialIndex == 1 ? _config.EnableFacialAnimationTranslation : _config.EnableDemiHumanAnimationTranslation))
                    {
                        var targetCb = (CharacterBase*)preMatch.TargetCbPtr;
                        if (targetCb->Skeleton != null && preMatch.PartialIndex >= 0 && preMatch.PartialIndex < targetCb->Skeleton->PartialSkeletonCount)
                        {
                            var partial = &targetCb->Skeleton->PartialSkeletons[preMatch.PartialIndex];
                            var pose = partial->GetHavokPose(0);
                            if (pose != null && pose->Skeleton != null)
                                TryRemapBindingForActor(animationBinding, pap, pose->Skeleton, preMatch.Meta, null, preMatch.PartialIndex, targetCb);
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
        catch
        {
            // Never interrupt native Havok animation control construction
        }

        _createAnimControlHook!.Original(controller, animationBinding, startEasedIn, maxCycles);

        try
        {
            if ((_convertedActorsByDrawObj.Count == 0 && _activeCreatingActorPtr == nint.Zero) || controller == null || animationBinding == null)
                return;

            if (pap == null)
                pap = controller->PapResourceHandle;
            if (pap != null)
                _papByBindingPtr[(nint)animationBinding] = (nint)pap;

            var ctrl = controller->HavokAnimationControl;
            if (ctrl != null && ctrl->Mapper != null)
            {
                RestoreBindingIfRemapped(animationBinding);
                return;
            }

            matched ??= FindConvertedActorForController(controller, pap, animationBinding);
            if (matched is { TargetCbPtr: not 0 } m &&
                (m.PartialIndex == 1 ? _config.EnableFacialAnimationTranslation : _config.EnableDemiHumanAnimationTranslation))
            {
                var targetCb = (CharacterBase*)m.TargetCbPtr;
                if (targetCb->Skeleton != null && m.PartialIndex >= 0 && m.PartialIndex < targetCb->Skeleton->PartialSkeletonCount)
                {
                    var partial = &targetCb->Skeleton->PartialSkeletons[m.PartialIndex];
                    var pose = partial->GetHavokPose(0);
                    if (pose != null && pose->Skeleton != null)
                    {
                        TryRemapBindingForActor(animationBinding, pap, pose->Skeleton, m.Meta, ctrl, m.PartialIndex, targetCb);
                        ZeroUnmappedTrackWeights(ctrl, animationBinding);
                    }
                }
            }
        }
        catch
        {
            // Never interrupt native Havok animation control construction
        }
    }

    private unsafe (nint TargetCbPtr, int PartialIndex, ConvertedActorMeta Meta)? FindConvertedActorForController(
        AnimationController* controller,
        PartialAnimationPackResourceHandle* pap,
        hkaAnimationBinding* binding)
    {
        var papPath = pap != null ? pap->FileName.ToString() : string.Empty;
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
            if (cbPtr == nint.Zero)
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

                    foreach (var acPtr in partial->AnimationControllers)
                    {
                        if ((nint)acPtr.Value == (nint)controller)
                            return (cbPtr, p, meta);
                    }

                    foreach (var acPtr in partial->AnimationControllersEasingOut)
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
            _convertedActorsByDrawObj.TryGetValue(mappedCbPtr, out var mappedMeta))
        {
            var mappedCb = (CharacterBase*)mappedCbPtr;
            var fallbackPartial = isFacePap && mappedCb->Skeleton != null && mappedCb->Skeleton->PartialSkeletonCount > 1 ? 1 : 0;
            return (mappedCbPtr, fallbackPartial, mappedMeta);
        }

        // 2. If inside CreatingCharacterBase -> CreatedCharacterBase before ResolvePapPath fired, resolve PartialSkeleton owner from listeners
        if (_activeCreatingActorPtr != nint.Zero &&
            _pendingCreatedActors.TryGetValue(_activeCreatingActorPtr, out var pending) &&
            pending.NativeMeta is not null &&
            listeners.Length > 0)
        {
            var listenerOffset = (nint)(&((PartialSkeleton*)0)->IAnimationControllerListener);
            for (var i = 0; i < listeners.Length; i++)
            {
                var lPtr = (nint)listeners[i].Value;
                if (lPtr == nint.Zero)
                    continue;

                var partial = (PartialSkeleton*)(lPtr - listenerOffset);
                var skel = partial->Skeleton;
                if (skel == null || skel->Owner == null || skel->PartialSkeletons == null)
                    continue;

                var ownerCb = skel->Owner;
                var ownerPtr = (nint)ownerCb;
                var partialIdx = -1;
                for (var p = 0; p < skel->PartialSkeletonCount; p++)
                {
                    if (&skel->PartialSkeletons[p] == partial)
                    {
                        partialIdx = p;
                        break;
                    }
                }

                if (partialIdx >= 0)
                {
                    _convertedActorsByDrawObj[ownerPtr] = pending.NativeMeta;
                    return (ownerPtr, partialIdx, pending.NativeMeta);
                }
            }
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
            ref var c = ref containers[i];
            foreach (var p in c.PapVector1)
            {
                if ((nint)p.Value == (nint)pap) return true;
            }
            foreach (var p in c.PapVector2)
            {
                if ((nint)p.Value == (nint)pap) return true;
            }
            foreach (var p in c.PapVector3)
            {
                if ((nint)p.Value == (nint)pap) return true;
            }
        }

        return false;
    }

    private unsafe void ProcessConvertedActorAnimations()
    {
        if (_convertedActorsByDrawObj.Count == 0)
            return;

        var liveDrawObjs = new HashSet<nint>();
        foreach (var obj in _objectTable)
        {
            if (obj is null || obj.Address == nint.Zero)
                continue;

            var chara = (Character*)obj.Address;
            var drawObj = chara->GameObject.DrawObject;
            var drawPtr = (nint)drawObj;
            if (drawObj == null || drawObj->GetObjectType() != ObjectType.CharacterBase)
                continue;

            if (_convertedActorsByDrawObj.TryGetValue(drawPtr, out var meta))
            {
                liveDrawObjs.Add(drawPtr);
                SyncConvertedActorAnimationBindings((CharacterBase*)drawObj, meta);
            }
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
        }

        if (_convertedActorsByDrawObj.Count == 0 && _remappedBindings.Count > 0)
            RestoreAllRemappedBindings();
    }

    private unsafe void CollectPartialControllerPaps(PartialSkeleton* partial)
    {
        _scratchCtrlToPap.Clear();
        if (partial == null)
            return;

        foreach (var acPtr in partial->AnimationControllers)
        {
            var ac = acPtr.Value;
            if (ac == null || ac->HavokAnimationControl == null)
                continue;
            if (ac->PapResourceHandle != null)
            {
                _scratchCtrlToPap[(nint)ac->HavokAnimationControl] = (nint)ac->PapResourceHandle;
                var b = ac->HavokAnimationControl->Binding.ptr;
                if (b != null)
                    _papByBindingPtr[(nint)b] = (nint)ac->PapResourceHandle;
            }
        }

        foreach (var acPtr in partial->AnimationControllersEasingOut)
        {
            var ac = acPtr.Value;
            if (ac == null || ac->HavokAnimationControl == null)
                continue;
            if (ac->PapResourceHandle != null)
            {
                _scratchCtrlToPap[(nint)ac->HavokAnimationControl] = (nint)ac->PapResourceHandle;
                var b = ac->HavokAnimationControl->Binding.ptr;
                if (b != null)
                    _papByBindingPtr[(nint)b] = (nint)ac->PapResourceHandle;
            }
        }
    }

    private unsafe void SyncConvertedActorAnimationBindings(CharacterBase* cb, ConvertedActorMeta meta)
    {
        if (cb == null || cb->Skeleton == null || cb->Skeleton->PartialSkeletons == null)
            return;

        var hasNativeCode = !string.IsNullOrEmpty(meta.NativeCode);
        var faceSig = string.Empty;
        var weightedFaceBones = _config.EnableFacialAnimationTranslation
            ? GetWeightedFaceBones(cb, meta.ObjectIndex, out faceSig)
            : null;
        _weightedFaceBonesSigByDrawObj[(nint)cb] = faceSig;

        var partialCount = cb->Skeleton->PartialSkeletonCount;
        var startPartial = hasNativeCode ? 0 : 1;
        for (var p = startPartial; p < partialCount; p++)
        {
            if (!hasNativeCode && p != 1)
                continue;

            var allowPartialRemap = p == 1
                ? _config.EnableFacialAnimationTranslation
                : _config.EnableDemiHumanAnimationTranslation;

            var partial = &cb->Skeleton->PartialSkeletons[p];
            var pose = partial->GetHavokPose(0);
            if (pose == null || pose->Skeleton == null)
                continue;

            CollectPartialControllerPaps(partial);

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
                    if (_scratchCtrlToPap.TryGetValue((nint)ctrl, out var ctrlPapPtr) && ctrlPapPtr != nint.Zero)
                        pap = (PartialAnimationPackResourceHandle*)ctrlPapPtr;
                    else if (_papByBindingPtr.TryGetValue((nint)binding, out var papPtr) && papPtr != nint.Zero)
                        pap = (PartialAnimationPackResourceHandle*)papPtr;
                    else
                    {
                        pap = FindPapForBindingOnCharacterBase(cb, binding);
                        if (pap != null)
                            _papByBindingPtr[(nint)binding] = (nint)pap;
                    }

                    TryRemapBindingForActor(binding, pap, targetSkel, meta, ctrl, p, cb, p == 1 ? weightedFaceBones : null, p == 1 ? faceSig : string.Empty);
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
            ref var c = ref containers[i];
            foreach (var p in c.PapVector1)
            {
                var pap = (PartialAnimationPackResourceHandle*)p.Value;
                if (PapContainsBinding(pap, binding)) return pap;
            }
            foreach (var p in c.PapVector2)
            {
                var pap = (PartialAnimationPackResourceHandle*)p.Value;
                if (PapContainsBinding(pap, binding)) return pap;
            }
            foreach (var p in c.PapVector3)
            {
                var pap = (PartialAnimationPackResourceHandle*)p.Value;
                if (PapContainsBinding(pap, binding)) return pap;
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
        try
        {
            if (skel != null &&
                skel->Owner != null &&
                _convertedActorsByDrawObj.Count > 0 &&
                _convertedActorsByDrawObj.TryGetValue((nint)skel->Owner, out var meta))
            {
                var cb = (CharacterBase*)skel->Owner;
                SyncConvertedActorAnimationBindings(cb, meta);
                if (_config.EnableDemiHumanAnimationTranslation)
                    StabilizeConvertedBodyPose(skel, meta);
                if (_config.EnableFacialAnimationTranslation)
                    StabilizeConvertedFacePose(skel, meta);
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
        if (string.IsNullOrEmpty(meta.NativeCode) || skel->PartialSkeletons == null || skel->PartialSkeletonCount <= 0)
            return;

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

        CollectPartialControllerPaps(partial);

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
                PartialAnimationPackResourceHandle* pap = null;
                if (_scratchCtrlToPap.TryGetValue((nint)ctrl, out var ctrlPapPtr) && ctrlPapPtr != nint.Zero)
                    pap = (PartialAnimationPackResourceHandle*)ctrlPapPtr;
                else if (_papByBindingPtr.TryGetValue((nint)binding, out var papPtr) && papPtr != nint.Zero)
                    pap = (PartialAnimationPackResourceHandle*)papPtr;

                var papPath = pap != null ? pap->FileName.ToString() : string.Empty;
                var origSkelName = binding->OriginalSkeletonName.String ?? string.Empty;
                var srcCode = ExtractSklbFullCode(origSkelName) ?? ExtractSklbFullCodeFromPapPath(papPath);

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

                var snap = ResolveSourceSkeletonSnapshot(pap, binding, meta, targetSkel->Bones.Length);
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

        CollectPartialControllerPaps(partial);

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
                PartialAnimationPackResourceHandle* pap = null;
                if (_scratchCtrlToPap.TryGetValue((nint)ctrl, out var ctrlPapPtr) && ctrlPapPtr != nint.Zero)
                    pap = (PartialAnimationPackResourceHandle*)ctrlPapPtr;
                else if (_papByBindingPtr.TryGetValue((nint)binding, out var papPtr) && papPtr != nint.Zero)
                    pap = (PartialAnimationPackResourceHandle*)papPtr;

                var papPath = pap != null ? pap->FileName.ToString() : string.Empty;
                var origSkelName = binding->OriginalSkeletonName.String ?? string.Empty;
                var srcCode = ExtractSklbFullCode(origSkelName) ?? ExtractSklbFullCodeFromPapPath(papPath);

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

                var snap = ResolveSourceSkeletonSnapshot(pap, binding, meta, targetSkel->Bones.Length, partialIndex: 1);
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

        var weightedFaceBones = GetWeightedFaceBones(cb, meta.ObjectIndex, out var faceSig);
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

        foreach (var obj in _objectTable)
        {
            if (obj is null || obj.Address == nint.Zero)
                continue;

            var chara = (Character*)obj.Address;
            var drawObj = chara->GameObject.DrawObject;
            var drawPtr = (nint)drawObj;
            if (drawObj == null || drawObj->GetObjectType() != ObjectType.CharacterBase)
                continue;

            if (_convertedActorsByDrawObj.ContainsKey(drawPtr))
                continue;

            var cb = (CharacterBase*)drawObj;
            if (cb->Skeleton == null || cb->Skeleton->PartialSkeletons == null)
                continue;

            for (var p = 0; p < cb->Skeleton->PartialSkeletonCount; p++)
            {
                var partial = &cb->Skeleton->PartialSkeletons[p];
                var pose = partial->GetHavokPose(0);
                if (pose == null || (nint)pose->Skeleton == targetSkeletonPtr)
                    continue;

                foreach (var acPtr in partial->AnimationControllers)
                {
                    var ac = acPtr.Value;
                    if (ac != null && ac->HavokAnimationControl != null && (nint)ac->HavokAnimationControl->Binding.ptr == bindingPtr)
                        return true;
                }

                foreach (var acPtr in partial->AnimationControllersEasingOut)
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

    private unsafe HashSet<string>? GetWeightedFaceBones(CharacterBase* cb, int objectIndex, out string cacheSig)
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
            var resolved = span.Length < 68 ? ResolvePenumbraPath(normPath, objectIndex) : string.Empty;
            var lenTag = span.Length >= 68
                ? span.Length.ToString()
                : (!string.IsNullOrWhiteSpace(resolved) && File.Exists(resolved) ? $"disk:{new FileInfo(resolved).Length}" : "loading");

            sigBuilder ??= new StringBuilder();
            if (sigBuilder.Length > 0)
                sigBuilder.Append(';');
            sigBuilder.Append(normPath).Append(':').Append(lenTag);

            var mdlKey = $"{normPath}|{resolved}|{lenTag}";
            if (!_weightedBonesByMdlKey.TryGetValue(mdlKey, out var parsedSet))
            {
                if (span.Length >= 68)
                    parsedSet = HavokBinaryReader.ExtractWeightedMdlBones(span);
                else if (!string.IsNullOrWhiteSpace(resolved) && File.Exists(resolved))
                {
                    try { parsedSet = HavokBinaryReader.ExtractWeightedMdlBones(File.ReadAllBytes(resolved)); }
                    catch { parsedSet = null; }
                }

                if (parsedSet is not null || !string.Equals(lenTag, "loading", StringComparison.Ordinal))
                {
                    if (_weightedBonesByMdlKey.Count > 256)
                        _weightedBonesByMdlKey.Clear();
                    _weightedBonesByMdlKey[mdlKey] = parsedSet;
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
        string faceSig = "")
    {
        if (binding == null || targetSkeleton == null || targetSkeleton->Bones.Length == 0)
            return;

        if (partialIndex == 1 && weightedFaceBones is null && targetCb != null)
            weightedFaceBones = GetWeightedFaceBones(targetCb, meta.ObjectIndex, out faceSig);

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

        var sourceSnap = ResolveSourceSkeletonSnapshot(pap, binding, meta, targetSkeleton->Bones.Length, partialIndex);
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
        int partialIndex = -1)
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

        var papPath = pap != null ? pap->FileName.ToString() : null;
        var origSkelName = binding->OriginalSkeletonName.String;
        var sklbPath = InferSklbPathFromPapPath(papPath)
                       ?? InferSklbPathFromOriginalSkeletonName(origSkelName)
                       ?? InferSklbPathFromOriginalSkeletonName(papPath);

        if (!string.IsNullOrEmpty(sklbPath))
        {
            var direct = GetSklbSnapshot(sklbPath);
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
                    var fallbackSnap = GetSklbSnapshot(baseFallback);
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

            if ((isNativeOrCut || (pap == null && anyTrackOutOfRange)) && !mentionsHumanCode)
            {
                if (partialIndex == 1)
                {
                    var faceSklb = $"chara/{meta.NativeFolder}/{meta.NativeCode}/skeleton/face/f0001/skl_{meta.NativeCode}f0001.sklb";
                    var faceSnap = GetSklbSnapshot(faceSklb);
                    if (faceSnap is not null)
                        return faceSnap;
                }

                var baseSklb = $"chara/{meta.NativeFolder}/{meta.NativeCode}/skeleton/base/b0001/skl_{meta.NativeCode}b0001.sklb";
                return GetSklbSnapshot(baseSklb);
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

    private string? ExtractSklbFullCodeFromPapPath(string? papPath)
    {
        var sklb = InferSklbPathFromPapPath(papPath);
        return sklb is not null ? ExtractSklbFullCode(sklb) : null;
    }

    private string? InferSklbPathFromPapPath(string? papPath)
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
            if (_dataManager.FileExists(faceSklb) || IsPathModdedInPenumbra(faceSklb))
                return faceSklb;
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

    private unsafe SklbSkeletonSnapshot? GetSklbSnapshot(string sklbPath)
    {
        if (_sklbSnapshotCache.TryGetValue(sklbPath, out var cached))
            return cached;

        var code = ExtractSklbFullCode(sklbPath) ?? string.Empty;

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
                        CacheSklbSnapshot(sklbPath, liveSnap);
                        return liveSnap;
                    }
                }
            }
        }
        catch
        {
            // Fall through to ResourceHandle lookup
        }

        // Read native SKLB directly when Penumbra redirects this SKLB to a different race/code (e.g. BoneForge's own dXXXX -> cXXXX swap)
        SklbSkeletonSnapshot? result = null;
        try
        {
            var resolved = ResolvePenumbraPath(sklbPath);
            var resolvedCode = ExtractSklbFullCode(resolved);
            var isCrossRaceSwap = !string.IsNullOrEmpty(resolved) &&
                                  !string.Equals(resolved, sklbPath, StringComparison.OrdinalIgnoreCase) &&
                                  !string.IsNullOrEmpty(code) &&
                                  !string.IsNullOrEmpty(resolvedCode) &&
                                  !string.Equals(resolvedCode, code, StringComparison.OrdinalIgnoreCase);

            if (!isCrossRaceSwap && !string.IsNullOrEmpty(resolved) && File.Exists(resolved))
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

            if (result is null && !isCrossRaceSwap && _dataManager.FileExists(sklbPath))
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
            CacheSklbSnapshot(sklbPath, result);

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

    private void CacheSklbSnapshot(string sklbPath, SklbSkeletonSnapshot snap)
    {
        if (_sklbSnapshotCache.Count > 256)
            _sklbSnapshotCache.Clear();
        _sklbSnapshotCache[sklbPath] = snap;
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
            var count = Math.Min(entry.OriginalIndices.Length, binding->TransformTrackToBoneIndices.Length);
            for (var i = 0; i < count; i++)
                binding->TransformTrackToBoneIndices[i] = entry.OriginalIndices[i];
        }
    }

    private unsafe void RestoreAllRemappedBindings()
    {
        foreach (var (bindingPtr, entry) in _remappedBindings)
        {
            try
            {
                var binding = (hkaAnimationBinding*)bindingPtr;
                if (binding == null)
                    continue;

                var count = Math.Min(entry.OriginalIndices.Length, binding->TransformTrackToBoneIndices.Length);
                for (var i = 0; i < count; i++)
                    binding->TransformTrackToBoneIndices[i] = entry.OriginalIndices[i];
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
        if (_glamourDesignsWatcher is not null)
        {
            _glamourDesignsWatcher.EnableRaisingEvents = false;
            _glamourDesignsWatcher.Dispose();
            _glamourDesignsWatcher = null;
        }

        _resolvePapHook?.Dispose();
        _resolvePapHook = null;
        _resolveTmbHook?.Dispose();
        _resolveTmbHook = null;
        _createAnimControlHook?.Dispose();
        _createAnimControlHook = null;
        _finishAnimHook?.Dispose();
        _finishAnimHook = null;

        RestoreAllRemappedBindings();

        if (_hooksSubscribed)
        {
            try
            {
                _penumbraCreatingCharacterBase.Unsubscribe(OnCreatingCharacterBase);
                _penumbraCreatedCharacterBase.Unsubscribe(OnCreatedCharacterBase);
            }
            catch
            {
                // Ignore IPC teardown errors
            }
            _hooksSubscribed = false;
        }

        if (IsPenumbraAvailable)
        {
            foreach (var collId in _appliedTempModSettingsSigByCollection.Keys.ToList())
            {
                try { _penumbraRemoveAllTempModSettings.InvokeFunc(collId, BoneForgeTempModSettingKey); } catch { /* ignore */ }
            }
        }

        _appliedTempModSettingsSigByCollection.Clear();
        _appliedGlamourerByAddress.Clear();
        _manualOverridesByAddress.Clear();
        _pendingCreatedActors.Clear();
        _convertedActorsByDrawObj.Clear();
        _compiledDesignCache.Clear();
        _lastRedrawTickByAddress.Clear();
        _suppressedActorAddresses.Clear();
        _papRouteCache.Clear();
        _tmbRouteCache.Clear();
        _papClipsCache.Clear();
        _sklbSnapshotCache.Clear();
        _targetSnapshotCache.Clear();
        _retargetNeededCache.Clear();
        _papByBindingPtr.Clear();
        _papPathToDrawObj.Clear();
        _weightedBonesByMdlKey.Clear();
        _weightedFaceBonesSigByDrawObj.Clear();
        _weightedFaceFoldMapCache.Clear();
    }
}
