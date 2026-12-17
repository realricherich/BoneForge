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
    }

    private sealed record ConvertedActorMeta(
        nint ActorAddress,
        int ObjectIndex,
        uint NativeModelCharaId,
        uint NativeModelId,
        string NativeFolder,
        string NativeCode);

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
        public required Dictionary<string, int> IndexByName { get; init; }
        public int HaraIndex { get; init; } = -1;
    }

    private static readonly Regex HumanPrefixRegex =
        new(@"chara/human/c\d{4}/", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex AnimSlotRegex =
        new(@"/animation/a\d{4}/", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SklbCodeRegex =
        new(@"([cdm]\d{4})([bfhwte]\d{4})", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SklbRootCodeRegex =
        new(@"([cdm]\d{4})", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly Configuration _config;
    private readonly IDataManager _dataManager;
    private readonly IObjectTable _objectTable;
    private readonly IGameInteropProvider _gameInterop;
    private readonly IPluginLog _log;
    private readonly string _pluginConfigsDir;

    // Penumbra IPC v5/v6 subscribers
    private readonly ICallGateSubscriber<(int, int)> _penumbraApiVersion;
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

    private sealed class RemappedBindingRecord
    {
        public required nint DrawObjPtr { get; init; }
        public required nint TargetSkelPtr { get; init; }
        public required string OrigSkelName { get; init; }
        public required string SourceCode { get; init; }
        public required short[] OriginalIndices { get; init; }
        public required short[] RemappedIndices { get; init; }
    }

    private sealed class AnimThreadScratch
    {
        public readonly Dictionary<nint, nint> CtrlToPap = [];
        public bool[] CrossDriven = [];
        public int[] MappedSrcIdx = [];
        public Quaternion[] SrcAnimLocal = [];
        public Quaternion[] SrcAnimModel = [];
        public byte[] SrcState = [];
        public Quaternion[] TgtSampledLocal = [];
        public Quaternion[] TgtAnimModel = [];
        public byte[] TgtState = [];
    }

    [ThreadStatic]
    private static AnimThreadScratch? _threadScratch;

    private static AnimThreadScratch GetScratch() => _threadScratch ??= new AnimThreadScratch();

    private readonly object _animSyncLock = new();
    private readonly int _mainThreadId;

    private readonly Dictionary<string, (string Tag, Guid CollectionId, int Priority, Dictionary<string, string> Swaps)> _appliedTempMods =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<nint, (nint DrawObjPtr, string Signature)> _appliedGlamourerByAddress = [];
    private readonly Dictionary<nint, Guid> _lastCollectionIdByAddress = [];
    private readonly Dictionary<nint, nint> _lastDrawObjByAddress = [];
    private readonly Dictionary<nint, (GlamourerNpcProfile Profile, CompiledGlamourerOverride Compiled)> _manualOverridesByAddress = [];
    private readonly Dictionary<nint, (nint ActorAddress, CompiledGlamourerOverride Compiled, ConvertedActorMeta? NativeMeta)> _pendingCreatedActors = [];
    private readonly Dictionary<nint, ConvertedActorMeta> _convertedActorsByDrawObj = [];
    private readonly Dictionary<nint, nint> _drawObjToActorPtr = [];
    private ConvertedActorMeta? _activeCreatingMeta;
    private nint _activeCreatingActorAddress;
    private nint _activeCreatingDrawObjPtr;
    private readonly Dictionary<nint, (nint CbPtr, int PartialIdx)> _listenerToActorPartial = [];
    private readonly Dictionary<nint, List<nint>> _listenersByDrawObj = [];
    private readonly Dictionary<string, CompiledGlamourerOverride> _compiledDesignCache = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, string> _appliedTempModSettingsSigByCollection = [];
    private readonly HashSet<Guid> _pendingTempModCleanupCollections = [];
    private readonly Dictionary<nint, long> _lastRedrawTickByAddress = [];
    private readonly HashSet<nint> _suppressedActorAddresses = [];

    // Glamourer designs live watcher & mtime cache
    private FileSystemWatcher? _glamourerDesignWatcher;
    private volatile bool _glamourerDesignsDirty = true;
    private long _lastGlamourerDesignSyncTick;
    private readonly Dictionary<string, long> _glamourerFileTicks = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SavedGlamourerDesign> _glamourerDesignSnapshotByFile = new(StringComparer.OrdinalIgnoreCase);

    // Animation datapath routing, Havok track-to-bone remapping, pre-sample bounds sanitization, and FinishAnimation pose stabilization
    private Hook<ResolvePapPathDelegate>? _resolvePapHook;
    private Hook<ResolveTmbPathDelegate>? _resolveTmbHook;
    private Hook<CreateAnimationControlDelegate>? _createAnimControlHook;
    private Hook<FinishAnimationDelegate>? _updateAnimHook;
    private Hook<FinishAnimationDelegate>? _finishAnimHook;
    private sealed class PapMetadataHint
    {
        public byte ModelType { get; init; }
        public short ModelId { get; init; }
        public HashSet<string> AnimationNames { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private readonly Dictionary<string, string?> _papRouteCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string?> _tmbRouteCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SklbSkeletonSnapshot> _sklbSnapshotCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, PapMetadataHint?> _papMetadataCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<nint, SklbSkeletonSnapshot> _targetSnapshotCache = [];
    private readonly Dictionary<(SklbSkeletonSnapshot Src, nint TgtPtr), bool> _retargetNeededCache = [];
    private readonly Dictionary<nint, RemappedBindingRecord> _remappedBindings = [];
    private readonly Dictionary<nint, HashSet<nint>> _bindingsByDrawObj = [];

    private long _lastGlamourerScanTick;
    private bool _forceGlamourerScan;
    private bool _hooksSubscribed;

    public int DesignSyncRevision { get; private set; }

    public event Action<nint, byte, byte, byte, bool>? GlamourerDesignInjected;

    public bool IsPenumbraAvailable { get; private set; }
    public string PenumbraVersionText { get; private set; } = "Unavailable";

    public bool IsGlamourerAvailable { get; private set; }
    public string GlamourerVersionText { get; private set; } = "Unavailable";

    public PenumbraGlamourerIpc(
        IDalamudPluginInterface pluginInterface,
        Configuration config,
        IDataManager dataManager,
        IObjectTable objectTable,
        IGameInteropProvider gameInterop,
        IPluginLog log)
    {
        _mainThreadId = Environment.CurrentManagedThreadId;
        _pluginInterface = pluginInterface;
        _config = config;
        _dataManager = dataManager;
        _objectTable = objectTable;
        _gameInterop = gameInterop;
        _log = log;
        _pluginConfigsDir = pluginInterface.ConfigDirectory.Parent?.FullName ?? string.Empty;

        _penumbraApiVersion = pluginInterface.GetIpcSubscriber<(int, int)>("Penumbra.ApiVersion.V5");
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
        _penumbraGetCollections = pluginInterface.GetIpcSubscriber<Dictionary<Guid, string>>("Penumbra.GetCollections.V5");
        _penumbraGetCollectionByTypeV5 = pluginInterface.GetIpcSubscriber<byte, (Guid Id, string Name)?>("Penumbra.GetCollection.V5");
        _penumbraGetCollectionByType = pluginInterface.GetIpcSubscriber<byte, (Guid Id, string Name)?>("Penumbra.GetCollection");
        _penumbraGetModList = pluginInterface.GetIpcSubscriber<Dictionary<string, string>>("Penumbra.GetModList");
        _penumbraGetAllModSettingsV5 = pluginInterface.GetIpcSubscriber<Guid, bool, bool, int, (int, Dictionary<string, (bool, int, Dictionary<string, List<string>>, bool, bool)>?)>("Penumbra.GetAllModSettings.V5");
        _penumbraGetAllModSettings = pluginInterface.GetIpcSubscriber<Guid, bool, bool, int, (int, Dictionary<string, (bool, int, Dictionary<string, List<string>>, bool, bool)>?)>("Penumbra.GetAllModSettings");
        _penumbraGetModPath = pluginInterface.GetIpcSubscriber<string, string, (int, string, bool, bool)>("Penumbra.GetModPath.V5");

        _glamourerApiVersion = pluginInterface.GetIpcSubscriber<(int, int)>("Glamourer.ApiVersion.V2");
        _glamourerGetState = pluginInterface.GetIpcSubscriber<int, uint, (int, JObject?)>("Glamourer.GetState");
        _glamourerGetStateBase64 = pluginInterface.GetIpcSubscriber<int, uint, (int, string?)>("Glamourer.GetStateBase64");
        _glamourerApplyState = pluginInterface.GetIpcSubscriber<object, int, uint, ulong, int>("Glamourer.ApplyState");
        _glamourerRevertState = pluginInterface.GetIpcSubscriber<int, uint, ulong, int>("Glamourer.RevertState");

        TrySubscribePenumbraHooks();
        TryInstallHumanPathHooksFromObjectTable();
        TryEnsureCreateAnimControlHook();
        TryEnsureUpdateAnimationsHook();
        TryEnsureFinishAnimationHook();
        RegisterAllLiveActorListeners();
        InitializeGlamourerDesignWatcher();
        RefreshAvailability();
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
            // Fall through to Current/Default collection IPC
        }

        // ApiCollectionType: Current = 0xE2, Default = 0xE0, Yourself = 0x00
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
                // Try next collection type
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
        catch
        {
            // Penumbra unavailable
        }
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
        catch
        {
            // Fall through to non-V5 subscriber
        }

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
        catch
        {
            // Penumbra unavailable
        }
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
        catch
        {
            // Try non-V5 subscriber
        }

        try
        {
            var (ec, dict) = _penumbraGetAllModSettings.InvokeFunc(collectionId, false, false, 0);
            if (ec == 0 && dict is not null)
                return dict;
        }
        catch
        {
            // Fall back to disk parsing
        }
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
        catch
        {
            // Fall back to ModDirectory + modDirectory
        }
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

    public void RefreshAvailability()
    {
        TrySubscribePenumbraHooks();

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

    public (bool Success, string CollectionName, string Message) ApplyPenumbraHumanSkeletonSwap(
        int objectIndex,
        string characterName,
        string demiCodeOrAsset,
        string skeletonPath,
        string humanBaseCode = "c0201",
        IReadOnlyDictionary<string, string>? extraModFiles = null,
        bool skipNativeDemihumanSklbSwap = false)
    {
        if (!IsPenumbraAvailable)
            return (false, "None", "Penumbra IPC unavailable.");

        try
        {
            var skelCode = ResolveSkeletonBaseCode(humanBaseCode);
            var targetHumanSklb = $"chara/human/{skelCode}/skeleton/base/b0001/skl_{skelCode}b0001.sklb";
            var targetHumanSkp = $"chara/human/{skelCode}/skeleton/base/b0001/skp_{skelCode}b0001.skp";

            var resolvedHumanSklb = ResolvePenumbraPath(targetHumanSklb, objectIndex);
            var resolvedHumanSkp = ResolvePenumbraPath(targetHumanSkp, objectIndex);
            var swaps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            // When the actor is converted to a true Human CharacterBase (ModelId = 0 via OnCreatingCharacterBase),
            // FFXIV natively loads skl_{skelCode}b0001.sklb directly. Do NOT overwrite skl_dXXXXb0001.sklb in Penumbra,
            // because doing so poisons FFXIV's hkaSkeletonMapper (making SkeletonA == Human) and breaks cutscene retargeting.
            if (!skipNativeDemihumanSklbSwap)
            {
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
            }

            if (extraModFiles is not null)
            {
                foreach (var kv in extraModFiles)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value) && File.Exists(kv.Value))
                        swaps[kv.Key] = kv.Value;
                }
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

            var collInfo = _penumbraGetCollectionForObject.InvokeFunc(objectIndex);
            var collId = collInfo.ObjectValid ? collInfo.EffectiveCollection.Id : Guid.Empty;
            var collName = collInfo.ObjectValid && !string.IsNullOrWhiteSpace(collInfo.EffectiveCollection.Name)
                ? collInfo.EffectiveCollection.Name
                : "Default";

            const int priority = 50;
            var modTag = $"BoneForge::HumanMode_{characterName}";

            if (_appliedTempMods.TryGetValue(characterName, out var prevTemp))
            {
                try
                {
                    if (prevTemp.CollectionId != Guid.Empty)
                        _penumbraRemoveTempMod.InvokeFunc(prevTemp.Tag, prevTemp.CollectionId, prevTemp.Priority);
                    else
                        _penumbraRemoveTempModAll.InvokeFunc(prevTemp.Tag, prevTemp.Priority);
                }
                catch { /* ignore stale removal */ }
                _appliedTempMods.Remove(characterName);
            }

            if (swaps.Count == 0 && skipNativeDemihumanSklbSwap)
            {
                return (true, collName, $"Penumbra synced '{characterName}' as native Human ({humanBaseCode}) in '{collName}' (native Demihuman .sklb preserved for cutscene retargeting).");
            }

            int rc;
            if (collId != Guid.Empty)
            {
                rc = _penumbraAddTempMod.InvokeFunc(modTag, collId, swaps, string.Empty, priority);
                _appliedTempMods[characterName] = (modTag, collId, priority, swaps);
            }
            else
            {
                rc = _penumbraAddTempModAll.InvokeFunc(modTag, swaps, string.Empty, priority);
                _appliedTempMods[characterName] = (modTag, Guid.Empty, priority, swaps);
            }

            _penumbraRedrawObject.InvokeAction(objectIndex, 0);

            return rc == 0
                ? (true, collName, $"Penumbra now recognizes '{characterName}' as Human ({humanBaseCode}) in '{collName}' ({swaps.Count} file swaps).")
                : (false, collName, $"Penumbra temporary mod returned status {rc}.");
        }
        catch (Exception ex)
        {
            _log.Warning($"Penumbra IPC swap failed: {ex.Message}");
            return (false, "Error", $"Penumbra IPC call failed: {ex.Message}");
        }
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
        var (pOk, collName, pMsg) = ApplyPenumbraHumanSkeletonSwap(
            objectIndex,
            characterName,
            demiCodeOrAsset,
            skeletonPath,
            humanBaseCode,
            extraModFiles,
            skipNativeDemihumanSklbSwap: gOk);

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

    public string? CaptureCurrentGlamourerBase64(int objectIndex)
    {
        if (!IsGlamourerAvailable) return null;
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
        // 1. Query live Penumbra IPC first (always authoritative regardless of config path)
        try
        {
            var ipcDir = _penumbraGetModDirectory.InvokeFunc();
            if (!string.IsNullOrWhiteSpace(ipcDir))
            {
                if (!IsPenumbraAvailable)
                    RefreshAvailability();
                return ipcDir.Trim();
            }
        }
        catch
        {
            // Penumbra IPC unavailable; fall back to config files on disk
        }

        if (string.IsNullOrWhiteSpace(_pluginConfigsDir))
            return string.Empty;

        // 2. Standard Dalamud ConfigFile for Penumbra is pluginConfigs/Penumbra.json;
        //    also check legacy/alternate pluginConfigs/Penumbra/config.json as fallback.
        var candidateConfigs = new[]
        {
            Path.Combine(_pluginConfigsDir, "Penumbra.json"),
            Path.Combine(_pluginConfigsDir, "Penumbra", "config.json"),
        };

        foreach (var penConfig in candidateConfigs)
        {
            try
            {
                if (!File.Exists(penConfig))
                    continue;
                var obj = JObject.Parse(File.ReadAllText(penConfig));
                var dir = obj["ModDirectory"]?.ToString()?.Trim();
                if (!string.IsNullOrWhiteSpace(dir))
                    return dir;
            }
            catch
            {
                // Try next config location
            }
        }

        return string.Empty;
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

    private static string BuildProfileSignature(GlamourerNpcProfile profile) =>
        $"{profile.Id}:{profile.UpdatedAt.UtcTicks}:{profile.ApplyEquipment}:{profile.ApplyCustomization}:" +
        $"{profile.PreserveBonesAndAnimations}:{profile.CutsceneSafeMode}:{profile.ForceHumanModelIdForDemiHuman}:" +
        $"{profile.DesignData.GetHashCode(StringComparison.Ordinal)}";

    private static JObject BuildSafeDesignPayload(JObject source, GlamourerNpcProfile profile)
    {
        var clone = (JObject)source.DeepClone();

        if (profile.PreserveBonesAndAnimations)
            clone.Remove("Parameters");

        if (profile.ForceHumanModelIdForDemiHuman && clone["Customize"] is JObject cust)
            cust["ModelId"] = 0u;

        return clone;
    }

    private CompiledGlamourerOverride? GetOrCompileProfile(GlamourerNpcProfile profile)
    {
        var sig = BuildProfileSignature(profile);
        if (_compiledDesignCache.TryGetValue(sig, out var cached))
            return cached;

        if (!TryDecodeGlamourerDesign(profile.DesignData, out var designObj, out _) || designObj is null)
            return null;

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
            targetModelId = profile.ForceHumanModelIdForDemiHuman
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

        return new CompiledGlamourerOverride
        {
            Signature = signature,
            ApplyEquipment = profile.ApplyEquipment,
            ApplyCustomization = profile.ApplyCustomization,
            CutsceneSafeMode = profile.CutsceneSafeMode,
            ForceHuman = profile.ForceHumanModelIdForDemiHuman,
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

        var objIdx = chara->GameObject.ObjectIndex;
        if (objIdx >= 200 && IsPenumbraAvailable)
        {
            try
            {
                var parentIdx = _penumbraGetCutsceneParentIndex.InvokeFunc(objIdx);
                if (parentIdx >= 0 && parentIdx < _objectTable.Length)
                {
                    var parentObj = _objectTable[parentIdx];
                    if (parentObj is not null &&
                        parentObj.Address != nint.Zero &&
                        _manualOverridesByAddress.TryGetValue(parentObj.Address, out var parentManual))
                    {
                        matchedProfileModelId = parentManual.Profile.ModelId;
                        return parentManual.Compiled;
                    }
                }
            }
            catch
            {
                // Ignore cutscene parent lookup failures
            }
        }

        for (var i = 0; i < _config.GlamourerProfiles.Count; i++)
        {
            var p = _config.GlamourerProfiles[i];
            if (!p.AutoApply || string.IsNullOrWhiteSpace(p.DesignData))
                continue;

            if (MatchesGlamourerProfile(p, resolvedName, mc1, mc2, incomingModelId))
            {
                matchedProfileModelId = p.ModelId;
                return GetOrCompileProfile(p);
            }
        }

        return null;
    }

    private void ApplyDesignModsToCollection(Guid collectionId, CompiledGlamourerOverride compiled)
    {
        if (!IsPenumbraAvailable || collectionId == Guid.Empty || compiled.Mods.Count == 0)
            return;

        if (_appliedTempModSettingsSigByCollection.TryGetValue(collectionId, out var prevSig) &&
            string.Equals(prevSig, compiled.ModsSignature, StringComparison.Ordinal))
        {
            return;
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
        }
        catch (Exception ex)
        {
            _log.Debug($"Penumbra temporary mod settings skipped: {ex.Message}");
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
            _pendingCreatedActors.Remove(gameObjectPtr);
            _activeCreatingActorAddress = nint.Zero;
            _activeCreatingMeta = null;
            _activeCreatingDrawObjPtr = nint.Zero;

            var chara = (Character*)gameObjectPtr;
            var currentDrawPtr = (nint)chara->GameObject.DrawObject;

            if (_lastDrawObjByAddress.Remove(gameObjectPtr, out var prevTrackedDrawPtr) &&
                prevTrackedDrawPtr != nint.Zero)
            {
                ForgetDrawObjectTracking(prevTrackedDrawPtr);
            }

            if (currentDrawPtr != nint.Zero)
                ForgetDrawObjectTracking(currentDrawPtr);

            HandleActorCollectionOrDrawChange(gameObjectPtr, collectionId, nint.Zero);

            var incomingModelId = *(uint*)modelIdPtr;
            var (actorName, mc1, mc2) = ExtractActorIdentity(chara);

            var compiled = FindActiveOverrideForCharacter(chara, incomingModelId, mc1, mc2, actorName, out var matchedProfileModelId);
            if (compiled is null)
                return;

            var nativeMeta = ResolveNativeActorMeta(chara, incomingModelId, mc1, mc2, matchedProfileModelId);
            var isNativeNonHuman = incomingModelId != 0 || mc1 != 0 || mc2 != 0 || nativeMeta is not null;

            if (!isNativeNonHuman && !compiled.ForceHuman)
                return;

            ApplyDesignModsToCollection(collectionId, compiled);

            var forceHumanOnNonHuman = isNativeNonHuman;
            if (forceHumanOnNonHuman || compiled.ApplyCustomization)
            {
                var targetModelId = forceHumanOnNonHuman ? 0u : compiled.TargetModelId;
                *(uint*)modelIdPtr = targetModelId;

                if (customizePtr != nint.Zero && targetModelId == 0)
                {
                    var dst = (byte*)customizePtr;
                    for (var i = 0; i < 26; i++)
                    {
                        var mask = compiled.CustomizeApplyMasks[i];
                        if (isNativeNonHuman)
                            dst[i] = compiled.CustomizeBytes[i];
                        else if (mask != 0 && compiled.ApplyCustomization)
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
                else if (isNativeNonHuman && *(uint*)modelIdPtr == 0)
                {
                    for (var s = 0; s < 10; s++)
                        equipArr[s] = new EquipmentModelId { Id = 0, Variant = 0, Stain0 = 0, Stain1 = 0 };
                }
            }

            _pendingCreatedActors[gameObjectPtr] = (gameObjectPtr, compiled, nativeMeta);
            _activeCreatingActorAddress = gameObjectPtr;
            _activeCreatingMeta = nativeMeta;
            _log.Debug($"BoneForge transformed CreatingCharacterBase for '{actorName}' (Model {incomingModelId} -> {*(uint*)modelIdPtr}, Native={nativeMeta?.NativeCode ?? "Human"}).");
        }
        catch (Exception ex)
        {
            _activeCreatingActorAddress = nint.Zero;
            _activeCreatingMeta = null;
            _activeCreatingDrawObjPtr = nint.Zero;
            _log.Warning($"OnCreatingCharacterBase error: {ex.Message}");
        }
    }

    private unsafe void OnCreatedCharacterBase(nint gameObjectPtr, Guid collectionId, nint drawObjectPtr)
    {
        if (gameObjectPtr == nint.Zero)
            return;

        if (drawObjectPtr != nint.Zero)
        {
            ForgetDrawObjectTracking(drawObjectPtr);
            HandleActorCollectionOrDrawChange(gameObjectPtr, collectionId, drawObjectPtr);
            RegisterDrawObjectListeners((CharacterBase*)drawObjectPtr);
            InvalidateAnimationCaches();
        }

        if (!_pendingCreatedActors.Remove(gameObjectPtr, out var pending))
        {
            if (_activeCreatingActorAddress == gameObjectPtr)
            {
                _activeCreatingActorAddress = nint.Zero;
                _activeCreatingMeta = null;
                _activeCreatingDrawObjPtr = nint.Zero;
            }
            return;
        }

        if (_activeCreatingActorAddress == gameObjectPtr)
        {
            _activeCreatingActorAddress = nint.Zero;
            _activeCreatingMeta = null;
            _activeCreatingDrawObjPtr = nint.Zero;
        }

        try
        {
            if (drawObjectPtr != nint.Zero)
            {
                var chara = (Character*)gameObjectPtr;
                var cb = (CharacterBase*)drawObjectPtr;

                if (pending.Compiled is not { } c)
                    return;

                if (cb->GetModelType() == CharacterBase.ModelType.Human)
                {
                    TryEnsureHumanPathHooks((Human*)cb);
                    TryEnsureCreateAnimControlHook();
                    TryEnsureUpdateAnimationsHook();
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

                    if (pending.NativeMeta is not null)
                    {
                        PreloadSkeletonSnapshotsForActor(cb, pending.NativeMeta);
                        lock (_animSyncLock)
                        {
                            _convertedActorsByDrawObj[drawObjectPtr] = pending.NativeMeta;
                            _drawObjToActorPtr[drawObjectPtr] = gameObjectPtr;
                            _papRouteCache.Clear();
                            _tmbRouteCache.Clear();
                            _targetSnapshotCache.Clear();
                            _retargetNeededCache.Clear();
                        }

                        SyncConvertedActorAnimationBindings(cb, pending.NativeMeta);
                    }

                    var human = (Human*)cb;
                    GlamourerDesignInjected?.Invoke(
                        pending.ActorAddress,
                        human->Customize.Race,
                        human->Customize.Sex,
                        human->Customize.BodyType,
                        pending.NativeMeta is not null);
                }

                _appliedGlamourerByAddress[pending.ActorAddress] = (drawObjectPtr, c.Signature);
            }
        }
        catch (Exception ex)
        {
            _log.Debug($"OnCreatedCharacterBase post-apply warning: {ex.Message}");
        }
    }

    private unsafe void PreloadSkeletonSnapshotsForActor(CharacterBase* cb, ConvertedActorMeta nativeMeta)
    {
        try
        {
            var nativeSklb = $"chara/{nativeMeta.NativeFolder}/{nativeMeta.NativeCode}/skeleton/base/b0001/skl_{nativeMeta.NativeCode}b0001.sklb";
            _ = GetSklbSnapshot(nativeSklb);

            if (cb != null && cb->Skeleton != null && cb->Skeleton->PartialSkeletons != null)
            {
                for (var p = 0; p < cb->Skeleton->PartialSkeletonCount; p++)
                {
                    var sh = cb->Skeleton->PartialSkeletons[p].SkeletonResourceHandle;
                    if (sh != null && sh->HavokSkeleton != null && sh->HavokSkeleton->Bones.Length > 0)
                    {
                        var loadedName = sh->FileName.ToString().Replace('\\', '/');
                        var loadedCode = ExtractSklbFullCode(loadedName) ?? string.Empty;
                        CacheSklbSnapshot(loadedName, BuildSnapshotFromHkaSkeleton(sh->HavokSkeleton, loadedCode));
                    }
                }
            }

            // Warm common Human base skeletons on the main thread so Penumbra IVCS/Bibo mods are cached cleanly
            _ = GetSklbSnapshot("chara/human/c0204/skeleton/base/b0001/skl_c0204b0001.sklb");
            _ = GetSklbSnapshot("chara/human/c0201/skeleton/base/b0001/skl_c0201b0001.sklb");
            _ = GetSklbSnapshot("chara/human/c0101/skeleton/base/b0001/skl_c0101b0001.sklb");
        }
        catch
        {
            // Ignore preload failures
        }
    }

    private unsafe void TryInstallHumanPathHooksFromObjectTable()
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
                    break;
                }
            }
        }
        catch
        {
            // Deferred until first Human OnCreatedCharacterBase
        }
    }

    private void HandleActorCollectionOrDrawChange(nint actorAddress, Guid collectionId, nint currentDrawPtr)
    {
        var collChanged = false;
        Guid oldCollectionId = Guid.Empty;
        if (collectionId != Guid.Empty)
        {
            if (_lastCollectionIdByAddress.TryGetValue(actorAddress, out var prevColl))
            {
                if (prevColl != collectionId)
                {
                    oldCollectionId = prevColl;
                    collChanged = true;
                    _lastCollectionIdByAddress[actorAddress] = collectionId;
                }
            }
            else
            {
                _lastCollectionIdByAddress[actorAddress] = collectionId;
            }
        }

        var oldDrawPtr = nint.Zero;
        if (_lastDrawObjByAddress.TryGetValue(actorAddress, out var prevDraw) && prevDraw != currentDrawPtr)
            oldDrawPtr = prevDraw;

        if (currentDrawPtr != nint.Zero)
            _lastDrawObjByAddress[actorAddress] = currentDrawPtr;
        else
            _lastDrawObjByAddress.Remove(actorAddress);

        if (oldDrawPtr != nint.Zero)
            ForgetDrawObjectTracking(oldDrawPtr);

        if (collChanged)
        {
            InvalidateAnimationCaches();
            _appliedGlamourerByAddress.Remove(actorAddress);

            if (oldCollectionId != Guid.Empty &&
                _appliedTempModSettingsSigByCollection.ContainsKey(oldCollectionId) &&
                !_lastCollectionIdByAddress.Values.Contains(oldCollectionId))
            {
                _pendingTempModCleanupCollections.Add(oldCollectionId);
            }
        }
    }

    private void InvalidateAnimationCaches()
    {
        lock (_animSyncLock)
        {
            _papRouteCache.Clear();
            _tmbRouteCache.Clear();
            _sklbSnapshotCache.Clear();
            _papMetadataCache.Clear();
            _targetSnapshotCache.Clear();
            _retargetNeededCache.Clear();
        }
    }

    private void ForgetDrawObjectTracking(nint drawObjPtr)
    {
        if (drawObjPtr == nint.Zero)
            return;

        lock (_animSyncLock)
        {
            _convertedActorsByDrawObj.Remove(drawObjPtr);
            _drawObjToActorPtr.Remove(drawObjPtr);

            if (_listenersByDrawObj.Remove(drawObjPtr, out var listenerPtrs))
            {
                foreach (var lp in listenerPtrs)
                    _listenerToActorPartial.Remove(lp);
            }

            // Never write to freed hkaAnimationBinding* pointers when a DrawObject is destroyed;
            // just forget the tracking records so reused addresses can never be falsely restored.
            if (_bindingsByDrawObj.Remove(drawObjPtr, out var bindingPtrs))
            {
                foreach (var bp in bindingPtrs)
                {
                    if (_remappedBindings.TryGetValue(bp, out var rec) && rec.DrawObjPtr == drawObjPtr)
                        _remappedBindings.Remove(bp);
                }
            }
        }
    }

    private unsafe void RegisterDrawObjectListeners(CharacterBase* cb)
    {
        if (cb == null || cb->Skeleton == null || cb->Skeleton->PartialSkeletons == null)
            return;

        var drawPtr = (nint)cb;
        var count = cb->Skeleton->PartialSkeletonCount;
        if (count <= 0)
            return;

        lock (_animSyncLock)
        {
            if (_listenersByDrawObj.TryGetValue(drawPtr, out var existing))
            {
                foreach (var lp in existing)
                    _listenerToActorPartial.Remove(lp);
                existing.Clear();
            }
            else
            {
                existing = new List<nint>(count);
                _listenersByDrawObj[drawPtr] = existing;
            }

            for (var p = 0; p < count; p++)
            {
                var partial = &cb->Skeleton->PartialSkeletons[p];
                var listenerPtr = (nint)(&partial->IAnimationControllerListener);
                _listenerToActorPartial[listenerPtr] = (drawPtr, p);
                existing.Add(listenerPtr);
            }
        }
    }

    private unsafe void EnsureDrawObjectListenersRegistered(CharacterBase* cb)
    {
        if (cb == null || cb->Skeleton == null || cb->Skeleton->PartialSkeletons == null)
            return;

        var drawPtr = (nint)cb;
        lock (_animSyncLock)
        {
            if (_listenersByDrawObj.ContainsKey(drawPtr))
                return;
        }

        RegisterDrawObjectListeners(cb);
    }

    private unsafe void RegisterAllLiveActorListeners()
    {
        try
        {
            foreach (var obj in _objectTable)
            {
                if (obj is null || obj.Address == nint.Zero)
                    continue;
                var chara = (Character*)obj.Address;
                var drawObj = chara->GameObject.DrawObject;
                if (drawObj != null && drawObj->GetObjectType() == ObjectType.CharacterBase)
                    EnsureDrawObjectListenersRegistered((CharacterBase*)drawObj);
            }
        }
        catch
        {
            // Ignore transient object table enumeration errors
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

    public unsafe (bool Success, string Message) ApplyGlamourerDesignToNpc(
        int objectIndex,
        string actorName,
        GlamourerNpcProfile profile)
    {
        if (!profile.ApplyEquipment && !profile.ApplyCustomization)
            return (false, "Enable Apply Equipment or Apply Customization on the profile.");

        if (!TryDecodeGlamourerDesign(profile.DesignData, out var designObj, out var parseStatus) || designObj is null)
            return (false, parseStatus);

        var state = InspectLiveActorState(objectIndex);
        if (state.ActorAddress != nint.Zero)
            _suppressedActorAddresses.Remove(state.ActorAddress);

        var effectiveProfile = state.IsNonHuman && !profile.ForceHumanModelIdForDemiHuman
            ? profile.Clone()
            : profile;
        if (state.IsNonHuman && !effectiveProfile.ForceHumanModelIdForDemiHuman)
            effectiveProfile.ForceHumanModelIdForDemiHuman = true;

        var compiled = GetOrCompileProfile(effectiveProfile);
        if (compiled is null)
            return (false, "Failed to compile Glamourer design override.");

        if (state.IsNonHuman)
        {
            if (!IsPenumbraAvailable)
                return (false, "Penumbra IPC unavailable (required to transform non-human NPCs).");

            try
            {
                if (state.ActorAddress != nint.Zero)
                {
                    _manualOverridesByAddress[state.ActorAddress] = (effectiveProfile.Clone(), compiled);
                    _appliedGlamourerByAddress.Remove(state.ActorAddress);
                    _lastRedrawTickByAddress[state.ActorAddress] = Environment.TickCount64;
                }

                var collInfo = _penumbraGetCollectionForObject.InvokeFunc(objectIndex);
                if (collInfo.ObjectValid && collInfo.EffectiveCollection.Id != Guid.Empty)
                    ApplyDesignModsToCollection(collInfo.EffectiveCollection.Id, compiled);

                _penumbraRedrawObject.InvokeAction(objectIndex, 0);
                return (true, $"Injected Glamourer design '{effectiveProfile.ProfileName}' onto non-human '{actorName}' (ModelChara #{state.EffectiveModelCharaId} -> Human).");
            }
            catch (Exception ex)
            {
                _log.Warning($"Non-human Glamourer injection failed for '{actorName}': {ex.Message}");
                return (false, $"Non-human Penumbra injection failed: {ex.Message}");
            }
        }

        if (!IsGlamourerAvailable)
            return (false, "Glamourer IPC unavailable.");

        try
        {
            var payload = BuildSafeDesignPayload(designObj, effectiveProfile);
            ulong flags = 1ul;
            if (effectiveProfile.ApplyEquipment) flags |= 2ul;
            if (effectiveProfile.ApplyCustomization) flags |= 4ul;

            var ec = _glamourerApplyState.InvokeFunc(payload, objectIndex, 0u, flags);
            if (ec != 0)
                return (false, $"Glamourer ApplyState returned code {ec} for '{actorName}'.");

            if (!effectiveProfile.CutsceneSafeMode && IsPenumbraAvailable)
            {
                try { _penumbraRedrawObject.InvokeAction(objectIndex, 0); } catch { /* ignore */ }
            }

            if (state.ActorAddress != nint.Zero && state.DrawObjPtr != nint.Zero)
            {
                _appliedGlamourerByAddress[state.ActorAddress] = (state.DrawObjPtr, compiled.Signature);
                var drawBase = (CharacterBase*)state.DrawObjPtr;
                if (drawBase != null && drawBase->GetModelType() == CharacterBase.ModelType.Human)
                {
                    var h = (Human*)drawBase;
                    GlamourerDesignInjected?.Invoke(state.ActorAddress, h->Customize.Race, h->Customize.Sex, h->Customize.BodyType, false);
                }
            }

            return (true, $"Injected Glamourer profile '{effectiveProfile.ProfileName}' onto '{actorName}' (bones & animations preserved).");
        }
        catch (Exception ex)
        {
            _log.Warning($"Glamourer NPC injection failed for '{actorName}': {ex.Message}");
            return (false, $"Glamourer IPC call failed: {ex.Message}");
        }
    }

    public unsafe (bool Success, string Message) RevertNpcGlamourerDesign(int objectIndex, bool cutsceneSafeMode = true)
    {
        var state = InspectLiveActorState(objectIndex);
        if (state.DrawObjPtr != nint.Zero)
        {
            RestoreLiveDrawObjectBindings((CharacterBase*)state.DrawObjPtr);
            ForgetDrawObjectTracking(state.DrawObjPtr);
        }

        if (state.ActorAddress != nint.Zero)
        {
            _suppressedActorAddresses.Add(state.ActorAddress);
            _manualOverridesByAddress.Remove(state.ActorAddress);
            _appliedGlamourerByAddress.Remove(state.ActorAddress);
        }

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

        if (IsGlamourerAvailable)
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

    public unsafe void ProcessAutoGlamourerProfiles(IObjectTable objectTable, Configuration config)
    {
        FlushPendingTempModCleanups();
        RegisterAllLiveActorListeners();
        ProcessConvertedActorAnimations(objectTable);
        SyncLinkedGlamourerProfiles(config);

        if (!IsGlamourerAvailable && !IsPenumbraAvailable)
            return;

        var now = Environment.TickCount64;
        if (!_forceGlamourerScan && now - _lastGlamourerScanTick < 350)
            return;

        _lastGlamourerScanTick = now;
        _forceGlamourerScan = false;

        if (_appliedGlamourerByAddress.Count > 512)
            _appliedGlamourerByAddress.Clear();
        if (_lastRedrawTickByAddress.Count > 512)
            _lastRedrawTickByAddress.Clear();

        var activeProfiles = config.GlamourerProfiles
            .Where(p => p.AutoApply && !string.IsNullOrWhiteSpace(p.DesignData))
            .ToList();

        foreach (var obj in objectTable)
        {
            if (obj is null || obj.Address == nint.Zero)
                continue;

            var actorAddr = obj.Address;
            var chara = (Character*)actorAddr;
            var drawObj = chara->GameObject.DrawObject;
            var drawPtr = (nint)drawObj;

            if (drawObj != null && drawObj->GetObjectType() == ObjectType.CharacterBase)
                RegisterDrawObjectListeners((CharacterBase*)drawObj);

            if (IsPenumbraAvailable)
            {
                try
                {
                    var collInfo = _penumbraGetCollectionForObject.InvokeFunc(obj.ObjectIndex);
                    if (collInfo.ObjectValid && collInfo.EffectiveCollection.Id != Guid.Empty)
                        HandleActorCollectionOrDrawChange(actorAddr, collInfo.EffectiveCollection.Id, drawPtr);
                    else if (drawPtr != nint.Zero)
                        HandleActorCollectionOrDrawChange(actorAddr, Guid.Empty, drawPtr);
                }
                catch
                {
                    if (drawPtr != nint.Zero)
                        HandleActorCollectionOrDrawChange(actorAddr, Guid.Empty, drawPtr);
                }
            }
            else if (drawPtr != nint.Zero)
            {
                HandleActorCollectionOrDrawChange(actorAddr, Guid.Empty, drawPtr);
            }

            if (drawPtr == nint.Zero || _suppressedActorAddresses.Contains(actorAddr))
                continue;

            if (activeProfiles.Count == 0 && _manualOverridesByAddress.Count == 0)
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
                if (!isNativeNonHuman || !matched.ForceHumanModelIdForDemiHuman || currentModelType == CharacterBase.ModelType.Human)
                    continue;
            }

            if (isNativeNonHuman)
            {
                if (_lastRedrawTickByAddress.TryGetValue(actorAddr, out var lastRedraw) && now - lastRedraw < 1500)
                    continue;

                var (ok, _) = ApplyGlamourerDesignToNpc(obj.ObjectIndex, string.IsNullOrWhiteSpace(actorName) ? $"Model#{effMc}" : actorName, matched);
                if (ok)
                    _lastRedrawTickByAddress[actorAddr] = now;
            }
            else if (IsGlamourerAvailable)
            {
                var (ok, _) = ApplyGlamourerDesignToNpc(obj.ObjectIndex, actorName, matched);
                if (ok)
                    _appliedGlamourerByAddress[actorAddr] = (drawPtr, signature);
            }
        }
    }

    private unsafe ConvertedActorMeta? ResolveNativeActorMeta(
        Character* chara,
        uint incomingModelId,
        uint mc1,
        uint mc2,
        uint profileModelId = 0)
    {
        var mcSheet = _dataManager.GetExcelSheet<ModelChara>();
        if (mcSheet is null)
            return null;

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
                $"{codePrefix}{row.Model:D4}");
        }

        return null;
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

    private unsafe void TryEnsureUpdateAnimationsHook()
    {
        if (_updateAnimHook is not null)
            return;

        try
        {
            var addr = Skeleton.Addresses.UpdateAnimations.Value;
            if (addr != nint.Zero)
            {
                _updateAnimHook = _gameInterop.HookFromAddress<FinishAnimationDelegate>(addr, UpdateAnimationsDetour);
                _updateAnimHook.Enable();
            }
        }
        catch (Exception ex)
        {
            _log.Debug($"UpdateAnimations hook setup skipped: {ex.Message}");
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

    private unsafe ConvertedActorMeta? TryResolvePendingConvertedMeta(nint drawObjPtr)
    {
        if (drawObjPtr == nint.Zero || Environment.CurrentManagedThreadId != _mainThreadId)
            return null;

        try
        {
            foreach (var kv in _pendingCreatedActors)
            {
                if (kv.Key == nint.Zero || kv.Value.NativeMeta is null)
                    continue;
                var ch = (Character*)kv.Key;
                if ((nint)ch->GameObject.DrawObject == drawObjPtr)
                {
                    RegisterDrawObjectListeners((CharacterBase*)drawObjPtr);
                    lock (_animSyncLock)
                    {
                        _convertedActorsByDrawObj[drawObjPtr] = kv.Value.NativeMeta;
                        _drawObjToActorPtr[drawObjPtr] = kv.Key;
                    }
                    return kv.Value.NativeMeta;
                }
            }

            // During CharacterBase::Create (after CreatingCharacterBase, before CreatedCharacterBase),
            // Character.DrawObject is not yet assigned to the newly constructed CharacterBase*.
            var cb = (CharacterBase*)drawObjPtr;
            if (cb->GetModelType() == CharacterBase.ModelType.Human && _activeCreatingMeta is { } activeMeta)
            {
                _activeCreatingDrawObjPtr = drawObjPtr;
                RegisterDrawObjectListeners(cb);
                lock (_animSyncLock)
                {
                    _convertedActorsByDrawObj[drawObjPtr] = activeMeta;
                    if (_activeCreatingActorAddress != nint.Zero)
                        _drawObjToActorPtr[drawObjPtr] = _activeCreatingActorAddress;
                }
                return activeMeta;
            }
        }
        catch
        {
            // Ignore early pointer inspection failures
        }

        return null;
    }

    private unsafe nint ResolveOwnerActorAddress(nint drawObjPtr, ConvertedActorMeta? meta)
    {
        if (drawObjPtr != nint.Zero)
        {
            lock (_animSyncLock)
            {
                if (_drawObjToActorPtr.TryGetValue(drawObjPtr, out var cachedActor) && cachedActor != nint.Zero)
                    return cachedActor;
            }
        }

        if (meta is not null && meta.ActorAddress != nint.Zero)
            return meta.ActorAddress;

        return nint.Zero;
    }

    private unsafe byte* ResolvePapPathDetour(
        CharacterBase* charaBase,
        byte* pathBuffer,
        nuint pathBufferSize,
        uint unkAnimationIndex,
        byte* animationName)
    {
        var ret = _resolvePapHook!.Original(charaBase, pathBuffer, pathBufferSize, unkAnimationIndex, animationName);
        if (charaBase == null || ret == null || pathBuffer == null || pathBufferSize <= 1)
            return ret;

        ConvertedActorMeta? meta;
        lock (_animSyncLock)
        {
            _convertedActorsByDrawObj.TryGetValue((nint)charaBase, out meta);
        }

        meta ??= TryResolvePendingConvertedMeta((nint)charaBase);
        if (meta is null)
            return ret;

        try
        {
            var humanPath = Marshal.PtrToStringUTF8((nint)ret);
            if (string.IsNullOrWhiteSpace(humanPath))
                return ret;

            var animName = animationName != null ? (Marshal.PtrToStringUTF8((nint)animationName) ?? string.Empty) : string.Empty;
            var actorPtr = ResolveOwnerActorAddress((nint)charaBase, meta);
            var rewritten = ResolveBestAnimationPath(meta, humanPath, animName, isTmb: false, actorPtr);
            if (!string.IsNullOrEmpty(rewritten))
                WritePathBuffer(pathBuffer, pathBufferSize, rewritten);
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
        if (charaBase == null || ret == null || pathBuffer == null || pathBufferSize <= 1)
            return ret;

        ConvertedActorMeta? meta;
        lock (_animSyncLock)
        {
            _convertedActorsByDrawObj.TryGetValue((nint)charaBase, out meta);
        }

        meta ??= TryResolvePendingConvertedMeta((nint)charaBase);
        if (meta is null)
            return ret;

        try
        {
            var humanPath = Marshal.PtrToStringUTF8((nint)ret);
            if (string.IsNullOrWhiteSpace(humanPath))
                return ret;

            var tlName = timelineName != null ? (Marshal.PtrToStringUTF8((nint)timelineName) ?? string.Empty) : string.Empty;
            var actorPtr = ResolveOwnerActorAddress((nint)charaBase, meta);
            var rewritten = ResolveBestAnimationPath(meta, humanPath, tlName, isTmb: true, actorPtr);
            if (!string.IsNullOrEmpty(rewritten))
                WritePathBuffer(pathBuffer, pathBufferSize, rewritten);
        }
        catch
        {
            // Fall back safely to humanPath
        }

        return ret;
    }

    private unsafe List<string> CollectActiveTimelineClipKeys(nint actorPtr)
    {
        var keys = new List<string>();
        if (actorPtr == nint.Zero || Environment.CurrentManagedThreadId != _mainThreadId)
            return keys;

        try
        {
            var sheet = _dataManager.GetExcelSheet<ActionTimeline>();
            if (sheet is null)
                return keys;

            var chara = (Character*)actorPtr;
            var seen = new HashSet<ushort>();

            void AddTimelineId(ushort id)
            {
                if (id == 0 || !seen.Add(id))
                    return;
                if (!sheet.TryGetRow(id, out var row))
                    return;
                var raw = row.Key.ToString();
                if (string.IsNullOrWhiteSpace(raw))
                    return;
                // ActionTimeline.Key may be "cbnm_id0" or "resident/idle" or "cut/..."; take leaf clip name if slashed
                var slash = raw.LastIndexOf('/');
                var clip = slash >= 0 ? raw[(slash + 1)..] : raw;
                if (!string.IsNullOrWhiteSpace(clip))
                    keys.Add(clip);
            }

            AddTimelineId(chara->Timeline.BaseOverride);
            var ids1 = chara->Timeline.TimelineSequencer.TimelineIds;
            for (var i = 0; i < ids1.Length; i++)
                AddTimelineId(ids1[i]);
            var ids2 = chara->Timeline.TimelineSequencer.TimelineIds2;
            for (var i = 0; i < ids2.Length; i++)
                AddTimelineId(ids2[i]);
        }
        catch
        {
            // Ignore transient timeline inspection errors
        }

        return keys;
    }

    private string? ResolveBestAnimationPath(
        ConvertedActorMeta meta,
        string humanPath,
        string animName,
        bool isTmb,
        nint actorPtr = 0)
    {
        if (!humanPath.StartsWith("chara/human/", StringComparison.OrdinalIgnoreCase))
            return null;

        // Keep facial animations on Human face skeleton so blinking/lip-sync stay aligned
        if (humanPath.Contains("/animation/f", StringComparison.OrdinalIgnoreCase) ||
            humanPath.EndsWith("/face.pap", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var humanExists = IsPathModdedInPenumbra(humanPath, meta.ObjectIndex) || _dataManager.FileExists(humanPath);
        var isResident = !isTmb && IsResidentLocomotionPap(humanPath);

        var humanAdultFallback = GetHumanAdultFallbackPath(humanPath);
        var humanAdultExists = humanAdultFallback is not null &&
                               (IsPathModdedInPenumbra(humanAdultFallback, meta.ObjectIndex) || _dataManager.FileExists(humanAdultFallback));
        var humanUniversalFallback = GetHumanUniversalFallbackPath(humanPath);
        var humanUniversalExists = humanUniversalFallback is not null &&
                                   !string.Equals(humanUniversalFallback, humanAdultFallback, StringComparison.OrdinalIgnoreCase) &&
                                   (IsPathModdedInPenumbra(humanUniversalFallback, meta.ObjectIndex) || _dataManager.FileExists(humanUniversalFallback));

        var nativePrimary = HumanPrefixRegex.Replace(humanPath, $"chara/{meta.NativeFolder}/{meta.NativeCode}/");
        var nativeNoBtCommon = nativePrimary.Contains("/bt_common/", StringComparison.OrdinalIgnoreCase)
            ? nativePrimary.Replace("/bt_common/", "/", StringComparison.OrdinalIgnoreCase)
            : null;
        string? nativeFallback = null;
        string? nativeFallbackNoBtCommon = null;
        if (!isTmb)
        {
            var slotReplaced = AnimSlotRegex.Replace(nativePrimary, "/animation/a0001/");
            if (!string.Equals(slotReplaced, nativePrimary, StringComparison.OrdinalIgnoreCase))
            {
                nativeFallback = slotReplaced;
                if (slotReplaced.Contains("/bt_common/", StringComparison.OrdinalIgnoreCase))
                    nativeFallbackNoBtCommon = slotReplaced.Replace("/bt_common/", "/", StringComparison.OrdinalIgnoreCase);
            }
        }

        // Check active ActionTimeline clip keys from Character.Timeline so we can disambiguate
        // whether the requested animation clip lives in Human (c0204/c0201) vs Demi-Human (d1074) .pap packs.
        var timelineClips = !isTmb ? CollectActiveTimelineClipKeys(actorPtr) : [];
        var isClipKey = !isTmb && !string.IsNullOrWhiteSpace(animName) &&
                        !animName.Contains('/') && !animName.Contains('\\') && !animName.Contains('.');

        bool CandidateExists(string? candidatePath) =>
            !string.IsNullOrWhiteSpace(candidatePath) &&
            (IsPathModdedInPenumbra(candidatePath, meta.ObjectIndex) || _dataManager.FileExists(candidatePath));

        bool CandidateMatchesClip(string candidatePath)
        {
            if (!isClipKey)
                return true;
            var hint = GetPapMetadataHint(candidatePath);
            return hint is not null && (hint.AnimationNames.Count == 0 || hint.AnimationNames.Contains(animName));
        }

        // If any active ActionTimeline clip exists strictly in Demi-Human or strictly in Human for this .pap, pick that side.
        if (!isTmb && !isClipKey && timelineClips.Count > 0)
        {
            string?[] humanCandidates = [humanExists ? humanPath : null, humanAdultExists ? humanAdultFallback : null, humanUniversalExists ? humanUniversalFallback : null];
            string?[] nativeCandidates =
            [
                CandidateExists(nativePrimary) ? nativePrimary : null,
                CandidateExists(nativeNoBtCommon) ? nativeNoBtCommon : null,
                CandidateExists(nativeFallback) ? nativeFallback : null,
                CandidateExists(nativeFallbackNoBtCommon) ? nativeFallbackNoBtCommon : null,
            ];

            string? humanClipMatch = null;
            string? nativeClipMatch = null;

            foreach (var hc in humanCandidates)
            {
                if (hc is null) continue;
                var h = GetPapMetadataHint(hc);
                if (h is not null && timelineClips.Any(k => h.AnimationNames.Contains(k)))
                {
                    humanClipMatch = hc;
                    break;
                }
            }

            foreach (var nc in nativeCandidates)
            {
                if (nc is null) continue;
                var h = GetPapMetadataHint(nc);
                if (h is not null && timelineClips.Any(k => h.AnimationNames.Contains(k)))
                {
                    nativeClipMatch = nc;
                    break;
                }
            }

            if (nativeClipMatch is not null && humanClipMatch is null)
                return nativeClipMatch;
            if (humanClipMatch is not null && nativeClipMatch is null)
                return string.Equals(humanClipMatch, humanPath, StringComparison.OrdinalIgnoreCase) ? null : humanClipMatch;
        }

        var cache = isTmb ? _tmbRouteCache : _papRouteCache;
        var cacheKey = $"{meta.ObjectIndex}|{meta.NativeCode}|{humanPath}|{animName}";
        if (!isResident || timelineClips.Count > 0)
        {
            lock (_animSyncLock)
            {
                if (cache.TryGetValue(cacheKey, out var cached))
                    return cached;
            }
        }

        var isHumanSocial = IsHumanSocialAnimation(humanPath, animName);
        string? chosen = null;

        if (isHumanSocial && (humanExists || humanAdultExists || humanUniversalExists))
        {
            if (IsPathModdedInPenumbra(nativePrimary, meta.ObjectIndex) &&
                !IsPathModdedInPenumbra(humanPath, meta.ObjectIndex) &&
                CandidateMatchesClip(nativePrimary))
            {
                chosen = nativePrimary;
            }
            else if (!humanExists && humanAdultExists)
            {
                chosen = humanAdultFallback;
            }
            else if (!humanExists && humanUniversalExists)
            {
                chosen = humanUniversalFallback;
            }
        }
        else if (isResident)
        {
            // Converted Demi-Humans / NPCs use their native resident locomotion/idle .pap clips in zones & cutscenes
            // whenever available (e.g. Meteion d1074 resident/idle.pap), falling back to Human only if missing.
            if (IsPathModdedInPenumbra(nativePrimary, meta.ObjectIndex) && CandidateMatchesClip(nativePrimary))
                chosen = nativePrimary;
            else if (nativeNoBtCommon is not null && IsPathModdedInPenumbra(nativeNoBtCommon, meta.ObjectIndex) && CandidateMatchesClip(nativeNoBtCommon))
                chosen = nativeNoBtCommon;
            else if (nativeFallback is not null && IsPathModdedInPenumbra(nativeFallback, meta.ObjectIndex) && CandidateMatchesClip(nativeFallback))
                chosen = nativeFallback;
            else if (nativeFallbackNoBtCommon is not null && IsPathModdedInPenumbra(nativeFallbackNoBtCommon, meta.ObjectIndex) && CandidateMatchesClip(nativeFallbackNoBtCommon))
                chosen = nativeFallbackNoBtCommon;
            else if (_dataManager.FileExists(nativePrimary) && CandidateMatchesClip(nativePrimary))
                chosen = nativePrimary;
            else if (nativeNoBtCommon is not null && _dataManager.FileExists(nativeNoBtCommon) && CandidateMatchesClip(nativeNoBtCommon))
                chosen = nativeNoBtCommon;
            else if (nativeFallback is not null && _dataManager.FileExists(nativeFallback) && CandidateMatchesClip(nativeFallback))
                chosen = nativeFallback;
            else if (nativeFallbackNoBtCommon is not null && _dataManager.FileExists(nativeFallbackNoBtCommon) && CandidateMatchesClip(nativeFallbackNoBtCommon))
                chosen = nativeFallbackNoBtCommon;
            else if (!humanExists && humanAdultExists)
                chosen = humanAdultFallback;
            else if (!humanExists && humanUniversalExists)
                chosen = humanUniversalFallback;
        }
        else if (!humanExists)
        {
            if (IsPathModdedInPenumbra(nativePrimary, meta.ObjectIndex) && CandidateMatchesClip(nativePrimary))
                chosen = nativePrimary;
            else if (nativeNoBtCommon is not null && IsPathModdedInPenumbra(nativeNoBtCommon, meta.ObjectIndex) && CandidateMatchesClip(nativeNoBtCommon))
                chosen = nativeNoBtCommon;
            else if (nativeFallback is not null && IsPathModdedInPenumbra(nativeFallback, meta.ObjectIndex) && CandidateMatchesClip(nativeFallback))
                chosen = nativeFallback;
            else if (nativeFallbackNoBtCommon is not null && IsPathModdedInPenumbra(nativeFallbackNoBtCommon, meta.ObjectIndex) && CandidateMatchesClip(nativeFallbackNoBtCommon))
                chosen = nativeFallbackNoBtCommon;
            else if (_dataManager.FileExists(nativePrimary) && CandidateMatchesClip(nativePrimary))
                chosen = nativePrimary;
            else if (nativeNoBtCommon is not null && _dataManager.FileExists(nativeNoBtCommon) && CandidateMatchesClip(nativeNoBtCommon))
                chosen = nativeNoBtCommon;
            else if (nativeFallback is not null && _dataManager.FileExists(nativeFallback) && CandidateMatchesClip(nativeFallback))
                chosen = nativeFallback;
            else if (nativeFallbackNoBtCommon is not null && _dataManager.FileExists(nativeFallbackNoBtCommon) && CandidateMatchesClip(nativeFallbackNoBtCommon))
                chosen = nativeFallbackNoBtCommon;
            else if (humanAdultExists)
                chosen = humanAdultFallback;
            else if (humanUniversalExists)
                chosen = humanUniversalFallback;
        }
        else
        {
            if (IsPathModdedInPenumbra(nativePrimary, meta.ObjectIndex) && CandidateMatchesClip(nativePrimary))
                chosen = nativePrimary;
            else if (isClipKey)
            {
                if (_dataManager.FileExists(nativePrimary) && CandidateMatchesClip(nativePrimary) && !CandidateMatchesClip(humanPath))
                    chosen = nativePrimary;
                else if (nativeNoBtCommon is not null && _dataManager.FileExists(nativeNoBtCommon) && CandidateMatchesClip(nativeNoBtCommon) && !CandidateMatchesClip(humanPath))
                    chosen = nativeNoBtCommon;
                else if (nativeFallback is not null && _dataManager.FileExists(nativeFallback) && CandidateMatchesClip(nativeFallback) && !CandidateMatchesClip(humanPath))
                    chosen = nativeFallback;
                else if (nativeFallbackNoBtCommon is not null && _dataManager.FileExists(nativeFallbackNoBtCommon) && CandidateMatchesClip(nativeFallbackNoBtCommon) && !CandidateMatchesClip(humanPath))
                    chosen = nativeFallbackNoBtCommon;
            }
        }

        if (!isResident || timelineClips.Count > 0)
        {
            lock (_animSyncLock)
            {
                if (cache.Count > 1024)
                    cache.Clear();
                cache[cacheKey] = chosen;
            }
        }
        return chosen;
    }

    private static string? GetHumanAdultFallbackPath(string humanPath)
    {
        var m = HumanPrefixRegex.Match(humanPath);
        if (!m.Success)
            return null;

        var code = m.Value.Split('/', StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(2)?.ToLowerInvariant();
        if (string.IsNullOrEmpty(code) || code is "c0101" or "c0201")
            return null;

        var adultCode = code switch
        {
            "c0104" or "c0301" or "c0501" or "c0504" or "c0701" or "c0704" or "c0901" or "c1101" or "c1301" or "c1304" or "c1501" or "c1701" => "c0101",
            _ => "c0201",
        };
        return HumanPrefixRegex.Replace(humanPath, $"chara/human/{adultCode}/");
    }

    private static string? GetHumanUniversalFallbackPath(string humanPath)
    {
        var m = HumanPrefixRegex.Match(humanPath);
        if (!m.Success)
            return null;

        var code = m.Value.Split('/', StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(2)?.ToLowerInvariant();
        if (string.IsNullOrEmpty(code) || code == "c0101")
            return null;

        return HumanPrefixRegex.Replace(humanPath, "chara/human/c0101/");
    }

    private static bool IsResidentLocomotionPap(string path) =>
        path.Contains("/bt_common/resident/", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith("/resident/idle.pap", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith("/resident/move_a.pap", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith("/resident/move_b.pap", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith("/resident/mount.pap", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith("/resident/swimming.pap", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith("/resident/stay.pap", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith("/resident/greeting.pap", StringComparison.OrdinalIgnoreCase);

    private bool IsPathModdedInPenumbra(string gamePath, int objectIndex)
    {
        var resolved = ResolvePenumbraPath(gamePath, objectIndex);
        return !string.IsNullOrWhiteSpace(resolved) &&
               !string.Equals(resolved, gamePath, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsHumanSocialAnimation(string humanPath, string animName)
    {
        return ContainsSocialKeyword(humanPath) || ContainsSocialKeyword(animName);

        static bool ContainsSocialKeyword(string text)
        {
            if (string.IsNullOrEmpty(text))
                return false;

            return text.Contains("/emote", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("emote/", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("/dance", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("/pose", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("/sit", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("/sleep", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("/doze", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("/fashion", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("/umbrella", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("/eat", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("/drink", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("/hug", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("/dote", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("/clap", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("/wave", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("/pray", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("/toast", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("/cheer", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("/playdead", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("cbnm", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("cbbm", StringComparison.OrdinalIgnoreCase);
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

    private void FlushPendingTempModCleanups()
    {
        if (_pendingTempModCleanupCollections.Count == 0 || !IsPenumbraAvailable)
            return;

        var pending = _pendingTempModCleanupCollections.ToList();
        _pendingTempModCleanupCollections.Clear();

        foreach (var collId in pending)
        {
            if (collId == Guid.Empty || _lastCollectionIdByAddress.Values.Contains(collId))
                continue;

            try
            {
                _penumbraRemoveAllTempModSettings.InvokeFunc(collId, BoneForgeTempModSettingKey);
                _appliedTempModSettingsSigByCollection.Remove(collId);
            }
            catch
            {
                // Ignore cleanup errors when collection was deleted/rebuilt
            }
        }
    }

    private unsafe void CreateAnimationControlDetour(
        AnimationController* controller,
        hkaAnimationBinding* animationBinding,
        byte startEasedIn,
        short maxCycles)
    {
        try
        {
            if (controller != null && animationBinding != null)
            {
                var prePap = controller->PapResourceHandle;
                var preMatch = ResolveActorPartialForController(controller, prePap, animationBinding);
                if (preMatch is { TargetCbPtr: not 0 } pm)
                {
                    var preCb = (CharacterBase*)pm.TargetCbPtr;
                    if (preCb->Skeleton != null &&
                        preCb->Skeleton->PartialSkeletons != null &&
                        pm.PartialIndex >= 0 &&
                        pm.PartialIndex < preCb->Skeleton->PartialSkeletonCount)
                    {
                        var prePartial = &preCb->Skeleton->PartialSkeletons[pm.PartialIndex];
                        var prePose = prePartial->GetHavokPose(0);
                        if (prePose != null && prePose->Skeleton != null && prePose->Skeleton->Bones.Length > 0)
                        {
                            var preSkel = prePose->Skeleton;
                            var origName = animationBinding->OriginalSkeletonName.String ?? string.Empty;
                            var targetName = preSkel->Name.String ?? string.Empty;
                            var willSkipMapper = string.IsNullOrEmpty(origName) ||
                                                 string.Equals(origName, "n_root", StringComparison.OrdinalIgnoreCase) ||
                                                 string.Equals(origName, "Root", StringComparison.OrdinalIgnoreCase) ||
                                                 string.Equals(origName, targetName, StringComparison.OrdinalIgnoreCase);

                            if (willSkipMapper)
                            {
                                var conflicting = HasConflictingLiveActorUsingBinding(pm.TargetCbPtr, prePap, animationBinding, (nint)preSkel, pm.Meta?.NativeModelCharaId ?? 0);
                                if (!conflicting)
                                {
                                    if (pm.Meta is not null)
                                        TryRemapBindingForActor(pm.TargetCbPtr, animationBinding, prePap, preSkel, pm.Meta);
                                    else if (ShouldAttemptCustomAnimationRemap(animationBinding, prePap, preSkel))
                                        TryRemapCustomAnimationFromEmbeddedPap(pm.TargetCbPtr, animationBinding, prePap, preSkel);

                                    SanitizeBindingAndControlBounds(pm.TargetCbPtr, (nint)preSkel, null, animationBinding, preSkel);
                                }
                            }
                            else
                            {
                                SanitizeBindingFloatAndPartitionBounds(null, animationBinding, preSkel);
                            }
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

            var pap = controller->PapResourceHandle;
            var ctrl = controller->HavokAnimationControl;
            var matched = ResolveActorPartialForController(controller, pap, animationBinding);
            if (matched is not { TargetCbPtr: not 0 } m)
                return;

            var targetCb = (CharacterBase*)m.TargetCbPtr;
            if (targetCb->Skeleton == null ||
                targetCb->Skeleton->PartialSkeletons == null ||
                m.PartialIndex < 0 ||
                m.PartialIndex >= targetCb->Skeleton->PartialSkeletonCount)
            {
                return;
            }

            var partial = &targetCb->Skeleton->PartialSkeletons[m.PartialIndex];
            var pose = partial->GetHavokPose(0);
            if (pose == null || pose->Skeleton == null || pose->Skeleton->Bones.Length <= 0)
                return;

            var targetSkel = pose->Skeleton;

            if (ctrl != null && ctrl->Mapper != null)
            {
                if (m.Meta is not null)
                    RestoreBindingIfRemapped(animationBinding, m.TargetCbPtr);

                SanitizeMapperBounds(ctrl, animationBinding, targetSkel);
                SanitizeBindingFloatAndPartitionBounds(ctrl, animationBinding, targetSkel);
                return;
            }

            var postConflicting = HasConflictingLiveActorUsingBinding(m.TargetCbPtr, pap, animationBinding, (nint)targetSkel, m.Meta?.NativeModelCharaId ?? 0);
            if (!postConflicting)
            {
                if (m.Meta is not null)
                    TryRemapBindingForActor(m.TargetCbPtr, animationBinding, pap, targetSkel, m.Meta);
                else if (ShouldAttemptCustomAnimationRemap(animationBinding, pap, targetSkel))
                    TryRemapCustomAnimationFromEmbeddedPap(m.TargetCbPtr, animationBinding, pap, targetSkel);

                SanitizeBindingAndControlBounds(m.TargetCbPtr, (nint)targetSkel, ctrl, animationBinding, targetSkel);
            }
            else
            {
                // Shared binding used by another actor on a different skeleton: only zero weights on this control, never mutate shared binding
                ZeroOutOfBoundsControlWeightsOnly(ctrl, animationBinding, targetSkel);
                SanitizeBindingFloatAndPartitionBounds(ctrl, animationBinding, targetSkel);
            }
        }
        catch
        {
            // Never interrupt native Havok animation control construction
        }
    }

    private unsafe (nint TargetCbPtr, int PartialIndex, ConvertedActorMeta? Meta)? ResolveActorPartialForController(
        AnimationController* controller,
        PartialAnimationPackResourceHandle* pap,
        hkaAnimationBinding* binding)
    {
        var listeners = controller != null
            ? controller->Listeners
            : ReadOnlySpan<FFXIVClientStructs.Interop.Pointer<IAnimationControllerListener>>.Empty;

        lock (_animSyncLock)
        {
            for (var i = 0; i < listeners.Length; i++)
            {
                var lp = (nint)listeners[i].Value;
                if (lp != nint.Zero && _listenerToActorPartial.TryGetValue(lp, out var hit))
                {
                    _convertedActorsByDrawObj.TryGetValue(hit.CbPtr, out var meta);
                    return (hit.CbPtr, hit.PartialIdx, meta);
                }
            }
        }

        if (Environment.CurrentManagedThreadId != _mainThreadId)
            return null;

        var papPath = pap != null ? pap->FileName.ToString() : string.Empty;
        var origSkelName = binding->OriginalSkeletonName.String ?? string.Empty;

        if (_activeCreatingDrawObjPtr != nint.Zero)
        {
            ConvertedActorMeta? activeMeta;
            lock (_animSyncLock)
                _convertedActorsByDrawObj.TryGetValue(_activeCreatingDrawObjPtr, out activeMeta);
            activeMeta ??= _activeCreatingMeta;

            var earlyHit = CheckDrawObjectForController((CharacterBase*)_activeCreatingDrawObjPtr, activeMeta, controller, listeners, pap, papPath, origSkelName);
            if (earlyHit is not null)
                return earlyHit;
        }

        List<(nint DrawPtr, ConvertedActorMeta Meta)>? convertedSnapshot = null;
        lock (_animSyncLock)
        {
            if (_convertedActorsByDrawObj.Count > 0)
            {
                convertedSnapshot = new List<(nint, ConvertedActorMeta)>(_convertedActorsByDrawObj.Count);
                foreach (var kv in _convertedActorsByDrawObj)
                    convertedSnapshot.Add((kv.Key, kv.Value));
            }
        }

        if (convertedSnapshot is not null)
        {
            for (var i = 0; i < convertedSnapshot.Count; i++)
            {
                var (convPtr, convMeta) = convertedSnapshot[i];
                var convHit = CheckDrawObjectForController((CharacterBase*)convPtr, convMeta, controller, listeners, pap, papPath, origSkelName);
                if (convHit is not null)
                    return convHit;
            }
        }

        foreach (var obj in _objectTable)
        {
            if (obj is null || obj.Address == nint.Zero)
                continue;

            var chara = (Character*)obj.Address;
            var drawObj = chara->GameObject.DrawObject;
            if (drawObj == null || drawObj->GetObjectType() != ObjectType.CharacterBase)
                continue;

            var cb = (CharacterBase*)drawObj;
            ConvertedActorMeta? meta;
            lock (_animSyncLock)
                _convertedActorsByDrawObj.TryGetValue((nint)drawObj, out meta);

            var hitObj = CheckDrawObjectForController(cb, meta, controller, listeners, pap, papPath, origSkelName);
            if (hitObj is not null)
                return hitObj;
        }

        return null;
    }

    private unsafe (nint TargetCbPtr, int PartialIndex, ConvertedActorMeta? Meta)? CheckDrawObjectForController(
        CharacterBase* cb,
        ConvertedActorMeta? meta,
        AnimationController* controller,
        ReadOnlySpan<FFXIVClientStructs.Interop.Pointer<IAnimationControllerListener>> listeners,
        PartialAnimationPackResourceHandle* pap,
        string papPath,
        string origSkelName)
    {
        if (cb == null)
            return null;

        RegisterDrawObjectListeners(cb);

        if (cb->Skeleton != null && cb->Skeleton->PartialSkeletons != null)
        {
            for (var p = 0; p < cb->Skeleton->PartialSkeletonCount; p++)
            {
                var partial = &cb->Skeleton->PartialSkeletons[p];
                var listenerPtr = (nint)(&partial->IAnimationControllerListener);
                for (var i = 0; i < listeners.Length; i++)
                {
                    if ((nint)listeners[i].Value == listenerPtr)
                        return ((nint)cb, p, meta);
                }

                foreach (var acPtr in partial->AnimationControllers)
                {
                    if ((nint)acPtr.Value == (nint)controller)
                        return ((nint)cb, p, meta);
                }

                foreach (var acPtr in partial->AnimationControllersEasingOut)
                {
                    if ((nint)acPtr.Value == (nint)controller)
                        return ((nint)cb, p, meta);
                }
            }
        }

        if (meta is null)
            return null;

        if (pap != null && CharacterBaseReferencesPap(cb, pap))
            return ((nint)cb, 0, meta);

        if (!string.IsNullOrEmpty(papPath) &&
            papPath.Contains(meta.NativeCode, StringComparison.OrdinalIgnoreCase))
        {
            return ((nint)cb, 0, meta);
        }

        if (!string.IsNullOrEmpty(origSkelName) &&
            origSkelName.Contains(meta.NativeCode, StringComparison.OrdinalIgnoreCase))
        {
            return ((nint)cb, 0, meta);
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

    private unsafe void ProcessConvertedActorAnimations(IObjectTable objectTable)
    {
        int convertedCount;
        lock (_animSyncLock)
            convertedCount = _convertedActorsByDrawObj.Count;

        if (convertedCount == 0)
            return;

        var liveDrawObjs = new HashSet<nint>();
        var liveConverted = new List<(nint DrawPtr, ConvertedActorMeta Meta)>();

        foreach (var obj in objectTable)
        {
            if (obj is null || obj.Address == nint.Zero)
                continue;

            var chara = (Character*)obj.Address;
            var drawObj = chara->GameObject.DrawObject;
            var drawPtr = (nint)drawObj;
            if (drawObj == null || drawObj->GetObjectType() != ObjectType.CharacterBase)
                continue;

            liveDrawObjs.Add(drawPtr);
            ConvertedActorMeta? meta;
            lock (_animSyncLock)
            {
                if (!_convertedActorsByDrawObj.TryGetValue(drawPtr, out meta))
                    continue;
            }

            liveConverted.Add((drawPtr, meta));
        }

        foreach (var (drawPtr, meta) in liveConverted)
            SyncConvertedActorAnimationBindings((CharacterBase*)drawPtr, meta);

        List<nint>? vanished = null;
        lock (_animSyncLock)
        {
            foreach (var key in _convertedActorsByDrawObj.Keys)
            {
                if (!liveDrawObjs.Contains(key))
                    (vanished ??= []).Add(key);
            }
        }

        if (vanished is not null)
        {
            foreach (var deadDrawPtr in vanished)
                ForgetDrawObjectTracking(deadDrawPtr);
        }
    }

    private static unsafe void CollectPartialControllerPaps(PartialSkeleton* partial, Dictionary<nint, nint> ctrlToPap)
    {
        ctrlToPap.Clear();
        if (partial == null)
            return;

        foreach (var acPtr in partial->AnimationControllers)
        {
            var ac = acPtr.Value;
            if (ac == null || ac->HavokAnimationControl == null)
                continue;
            if (ac->PapResourceHandle != null)
                ctrlToPap[(nint)ac->HavokAnimationControl] = (nint)ac->PapResourceHandle;
        }

        foreach (var acPtr in partial->AnimationControllersEasingOut)
        {
            var ac = acPtr.Value;
            if (ac == null || ac->HavokAnimationControl == null)
                continue;
            if (ac->PapResourceHandle != null)
                ctrlToPap[(nint)ac->HavokAnimationControl] = (nint)ac->PapResourceHandle;
        }
    }

    private unsafe void SyncConvertedActorAnimationBindings(CharacterBase* cb, ConvertedActorMeta meta)
    {
        if (cb == null || cb->Skeleton == null || cb->Skeleton->PartialSkeletons == null)
            return;

        var scratch = GetScratch();
        var cbPtr = (nint)cb;
        var partialCount = cb->Skeleton->PartialSkeletonCount;
        for (var p = 0; p < partialCount; p++)
        {
            var partial = &cb->Skeleton->PartialSkeletons[p];
            var pose = partial->GetHavokPose(0);
            if (pose == null || pose->Skeleton == null || pose->Skeleton->Bones.Length <= 0)
                continue;

            CollectPartialControllerPaps(partial, scratch.CtrlToPap);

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

                    if (ctrl->Mapper != null)
                    {
                        RestoreBindingIfRemapped(binding, cbPtr);
                        SanitizeMapperBounds(ctrl, binding, targetSkel);
                        SanitizeBindingFloatAndPartitionBounds(ctrl, binding, targetSkel);
                        continue;
                    }

                    PartialAnimationPackResourceHandle* pap = null;
                    if (scratch.CtrlToPap.TryGetValue((nint)ctrl, out var ctrlPapPtr) && ctrlPapPtr != nint.Zero)
                        pap = (PartialAnimationPackResourceHandle*)ctrlPapPtr;

                    TryRemapBindingForActor(cbPtr, binding, pap, targetSkel, meta);
                    SanitizeBindingAndControlBounds(cbPtr, (nint)targetSkel, ctrl, binding, targetSkel);
                }
            }
        }
    }

    private static unsafe bool ShouldAttemptCustomAnimationRemap(
        hkaAnimationBinding* binding,
        PartialAnimationPackResourceHandle* pap,
        hkaSkeleton* targetSkel)
    {
        if (binding == null || targetSkel == null)
            return false;

        if (HasOutOfBoundsBoneTrack(binding, targetSkel))
            return true;

        if (pap != null && pap->HavokAnimationContainer != null && pap->HavokAnimationContainer->Skeletons.Length > 0)
            return true;

        return false;
    }

    private static unsafe void ZeroOutOfBoundsControlWeightsOnly(
        hkaDefaultAnimationControl* ctrl,
        hkaAnimationBinding* binding,
        hkaSkeleton* targetSkel)
    {
        if (ctrl == null || binding == null || targetSkel == null)
            return;

        var boneCount = targetSkel->Bones.Length;
        var tracks = binding->TransformTrackToBoneIndices;
        var trackWeights = ctrl->TransformTrackWeights;
        var trackWeightLen = trackWeights.Length;

        for (var t = 0; t < tracks.Length; t++)
        {
            var boneIdx = tracks[t];
            if ((boneIdx >= boneCount || boneIdx < -1) && t < trackWeightLen)
                trackWeights[t] = 0;
        }
    }

    private static unsafe bool HasOutOfBoundsBoneTrack(hkaAnimationBinding* binding, hkaSkeleton* targetSkel)
    {
        if (binding == null || targetSkel == null)
            return false;

        var boneCount = targetSkel->Bones.Length;
        var tracks = binding->TransformTrackToBoneIndices;
        for (var t = 0; t < tracks.Length; t++)
        {
            if (tracks[t] >= boneCount || tracks[t] < -1)
                return true;
        }

        var floatCount = targetSkel->FloatSlots.Length;
        var floatTracks = binding->FloatTrackToFloatSlotIndices;
        for (var f = 0; f < floatTracks.Length; f++)
        {
            if (floatTracks[f] >= floatCount || floatTracks[f] < -1)
                return true;
        }

        return false;
    }

    private unsafe void SanitizeBindingAndControlBounds(
        nint ownerCbPtr,
        nint targetSkelPtr,
        hkaDefaultAnimationControl* ctrl,
        hkaAnimationBinding* binding,
        hkaSkeleton* targetSkel)
    {
        if (binding == null || targetSkel == null)
            return;

        var boneCount = targetSkel->Bones.Length;
        var tracks = binding->TransformTrackToBoneIndices;
        var trackWeights = ctrl != null ? ctrl->TransformTrackWeights : default;
        var trackWeightLen = ctrl != null ? trackWeights.Length : 0;

        var anyOutOfBounds = false;
        for (var t = 0; t < tracks.Length; t++)
        {
            var boneIdx = tracks[t];
            if (boneIdx >= boneCount || boneIdx < -1)
            {
                anyOutOfBounds = true;
                break;
            }
        }

        if (anyOutOfBounds && ownerCbPtr != nint.Zero)
        {
            var bindingPtr = (nint)binding;
            lock (_animSyncLock)
            {
                if (!_remappedBindings.ContainsKey(bindingPtr))
                {
                    var trackCount = tracks.Length;
                    var origCopy = new short[trackCount];
                    var clampedCopy = new short[trackCount];
                    for (var t = 0; t < trackCount; t++)
                    {
                        var v = tracks[t];
                        origCopy[t] = v;
                        clampedCopy[t] = (v >= boneCount || v < -1) ? (short)-1 : v;
                    }

                    if (_remappedBindings.Count > 2048)
                    {
                        _remappedBindings.Clear();
                        _bindingsByDrawObj.Clear();
                    }

                    _remappedBindings[bindingPtr] = new RemappedBindingRecord
                    {
                        DrawObjPtr = ownerCbPtr,
                        TargetSkelPtr = targetSkelPtr,
                        OrigSkelName = binding->OriginalSkeletonName.String ?? string.Empty,
                        SourceCode = "__SANITIZED__",
                        OriginalIndices = origCopy,
                        RemappedIndices = clampedCopy,
                    };
                    if (!_bindingsByDrawObj.TryGetValue(ownerCbPtr, out var set))
                    {
                        set = [];
                        _bindingsByDrawObj[ownerCbPtr] = set;
                    }
                    set.Add(bindingPtr);
                }
            }
        }

        for (var t = 0; t < tracks.Length; t++)
        {
            var boneIdx = tracks[t];
            if (boneIdx >= boneCount || boneIdx < -1)
            {
                tracks[t] = -1;
                if (t < trackWeightLen)
                    trackWeights[t] = 0;
            }
        }

        SanitizeBindingFloatAndPartitionBounds(ctrl, binding, targetSkel);
    }

    private static unsafe void SanitizeBindingAndControlBounds(
        hkaDefaultAnimationControl* ctrl,
        hkaAnimationBinding* binding,
        hkaSkeleton* targetSkel)
    {
        if (binding == null || targetSkel == null)
            return;

        var boneCount = targetSkel->Bones.Length;
        var tracks = binding->TransformTrackToBoneIndices;
        var trackWeights = ctrl != null ? ctrl->TransformTrackWeights : default;
        var trackWeightLen = ctrl != null ? trackWeights.Length : 0;

        for (var t = 0; t < tracks.Length; t++)
        {
            var boneIdx = tracks[t];
            if (boneIdx >= boneCount || boneIdx < -1)
            {
                tracks[t] = -1;
                if (t < trackWeightLen)
                    trackWeights[t] = 0;
            }
        }

        SanitizeBindingFloatAndPartitionBounds(ctrl, binding, targetSkel);
    }

    private static unsafe void SanitizeBindingFloatAndPartitionBounds(
        hkaDefaultAnimationControl* ctrl,
        hkaAnimationBinding* binding,
        hkaSkeleton* targetSkel)
    {
        if (binding == null || targetSkel == null)
            return;

        var floatCount = targetSkel->FloatSlots.Length;
        var floatTracks = binding->FloatTrackToFloatSlotIndices;
        var floatWeights = ctrl != null ? ctrl->FloatTrackWeights : default;
        var floatWeightLen = ctrl != null ? floatWeights.Length : 0;

        for (var f = 0; f < floatTracks.Length; f++)
        {
            var slotIdx = floatTracks[f];
            if (slotIdx >= floatCount || slotIdx < -1)
            {
                floatTracks[f] = -1;
                if (f < floatWeightLen)
                    floatWeights[f] = 0;
            }
            else if (slotIdx < 0 && f < floatWeightLen)
            {
                floatWeights[f] = 0;
            }
        }

        var partitionCount = targetSkel->Partitions.Length;
        if (partitionCount > 0)
        {
            var partIndices = binding->PartitionIndices;
            for (var p = 0; p < partIndices.Length; p++)
            {
                if (partIndices[p] < 0 || partIndices[p] >= partitionCount)
                    partIndices[p] = 0;
            }
        }
    }

    private static unsafe void SanitizeMapperBounds(
        hkaDefaultAnimationControl* ctrl,
        hkaAnimationBinding* binding,
        hkaSkeleton* targetSkel)
    {
        if (ctrl == null || ctrl->Mapper == null || targetSkel == null)
            return;

        var mapper = ctrl->Mapper;
        var boneCount = targetSkel->Bones.Length;
        var dstTrackToBone = mapper->DstTrackToBoneIndices;
        for (var i = 0; i < dstTrackToBone.Length; i++)
        {
            if (dstTrackToBone[i] >= boneCount || dstTrackToBone[i] < -1)
                dstTrackToBone[i] = -1;
        }

        if (binding != null)
        {
            var trackCount = binding->TransformTrackToBoneIndices.Length;
            var dstBoneToTrack = mapper->DstBoneToTrackIndices;
            for (var i = 0; i < dstBoneToTrack.Length; i++)
            {
                if (dstBoneToTrack[i] >= trackCount || dstBoneToTrack[i] < -1)
                    dstBoneToTrack[i] = -1;
            }

            var srcBoneToTrack = mapper->SrcBoneToTrackIndices;
            for (var i = 0; i < srcBoneToTrack.Length; i++)
            {
                if (srcBoneToTrack[i] >= trackCount || srcBoneToTrack[i] < -1)
                    srcBoneToTrack[i] = -1;
            }
        }
    }

    private static unsafe void SanitizeSkeletonAnimationBounds(Skeleton* skel)
    {
        if (skel == null || skel->PartialSkeletons == null)
            return;

        var partialCount = skel->PartialSkeletonCount;
        for (var p = 0; p < partialCount; p++)
        {
            var partial = &skel->PartialSkeletons[p];
            var pose = partial->GetHavokPose(0);
            if (pose == null || pose->Skeleton == null || pose->Skeleton->Bones.Length <= 0)
                continue;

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
                    if (binding == null)
                        continue;

                    if (ctrl->Mapper != null)
                    {
                        SanitizeMapperBounds(ctrl, binding, targetSkel);
                        SanitizeBindingFloatAndPartitionBounds(ctrl, binding, targetSkel);
                    }
                    else
                    {
                        SanitizeBindingAndControlBounds(ctrl, binding, targetSkel);
                    }
                }
            }
        }
    }

    private unsafe void UpdateAnimationsDetour(Skeleton* skel, float deltaTime)
    {
        try
        {
            var count = 0;
            for (var cur = skel; cur != null && count < 2048; cur = cur->LinkedListNext, count++)
            {
                if (cur->Owner == null)
                    continue;

                var cb = (CharacterBase*)cur->Owner;
                EnsureDrawObjectListenersRegistered(cb);

                ConvertedActorMeta? meta = null;
                lock (_animSyncLock)
                {
                    if (_convertedActorsByDrawObj.Count > 0)
                        _convertedActorsByDrawObj.TryGetValue((nint)cb, out meta);
                }

                if (meta is not null)
                    SyncConvertedActorAnimationBindings(cb, meta);
                else
                    SanitizeSkeletonAnimationBounds(cur);
            }
        }
        catch
        {
            // Never interrupt native Skeleton.UpdateAnimations
        }

        _updateAnimHook!.Original(skel, deltaTime);
    }

    private unsafe void FinishAnimationDetour(Skeleton* skel, float deltaTime)
    {
        try
        {
            if (skel != null && skel->Owner != null)
            {
                var ownerPtr = (nint)skel->Owner;
                ConvertedActorMeta? meta = null;
                lock (_animSyncLock)
                {
                    if (_convertedActorsByDrawObj.Count > 0)
                        _convertedActorsByDrawObj.TryGetValue(ownerPtr, out meta);
                }

                if (meta is not null)
                {
                    var cb = (CharacterBase*)ownerPtr;
                    SyncConvertedActorAnimationBindings(cb, meta);
                    StabilizeConvertedBodyPose(skel, meta);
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
        if (skel->PartialSkeletons == null || skel->PartialSkeletonCount <= 0)
            return;

        var partial = &skel->PartialSkeletons[0];
        var pose = partial->GetHavokPose(0);
        if (pose == null || pose->Skeleton == null)
            return;

        var targetSkel = pose->Skeleton;
        var boneCount = Math.Min(pose->LocalPose.Length, Math.Min(targetSkel->Bones.Length, targetSkel->ReferencePose.Length));
        if (boneCount <= 0)
            return;

        if (pose->LocalInSync == 0 && pose->ModelInSync != 0)
            pose->SyncLocalSpace();

        var targetCode = partial->SkeletonResourceHandle != null
            ? ExtractSklbFullCode(partial->SkeletonResourceHandle->FileName.ToString())
            : null;

        var scratch = GetScratch();
        CollectPartialControllerPaps(partial, scratch.CtrlToPap);

        EnsureCapacity(ref scratch.CrossDriven, boneCount);
        Array.Clear(scratch.CrossDriven, 0, boneCount);

        var maxHumanWeight = 0f;
        var maxNonHumanWeight = 0f;
        var maxNonResidentHumanWeight = 0f;
        var maxNonResidentNonHumanWeight = 0f;
        SklbSkeletonSnapshot? dominantSnap = null;
        var dominantWeight = -1f;
        var dominantHasValidMapper = false;

        Span<float> boneHumanWeight = boneCount <= 512 ? stackalloc float[boneCount] : new float[boneCount];
        Span<float> boneNonHumanWeight = boneCount <= 512 ? stackalloc float[boneCount] : new float[boneCount];
        Span<float> boneNonResHumanWeight = boneCount <= 512 ? stackalloc float[boneCount] : new float[boneCount];
        Span<float> boneNonResNonHumanWeight = boneCount <= 512 ? stackalloc float[boneCount] : new float[boneCount];
        boneHumanWeight.Clear();
        boneNonHumanWeight.Clear();
        boneNonResHumanWeight.Clear();
        boneNonResNonHumanWeight.Clear();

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

                var hasMapper = ctrl->Mapper != null;
                var w = Math.Clamp(ctrl->Weight, 0f, 1f);
                var binding = ctrl->Binding.ptr;
                if (binding->BlendHint.Storage != 0)
                    continue;

                PartialAnimationPackResourceHandle* pap = null;
                if (scratch.CtrlToPap.TryGetValue((nint)ctrl, out var ctrlPapPtr) && ctrlPapPtr != nint.Zero)
                    pap = (PartialAnimationPackResourceHandle*)ctrlPapPtr;

                var papPath = pap != null ? pap->FileName.ToString() : string.Empty;
                var isResidentCtrl = IsResidentLocomotionPap(papPath);
                var origSkelName = binding->OriginalSkeletonName.String ?? string.Empty;
                string? mapperSrcName = null;
                var mapperLooksPoisoned = false;
                if (hasMapper && ctrl->Mapper->Mapper != null && ctrl->Mapper->Mapper->Mapping.SkeletonA.ptr != null)
                {
                    var skelA = ctrl->Mapper->Mapper->Mapping.SkeletonA.ptr;
                    mapperSrcName = skelA->Name.String;
                    var mapperCode = ExtractSklbFullCode(mapperSrcName);
                    if ((nint)skelA == (nint)targetSkel ||
                        (!string.IsNullOrEmpty(mapperCode) && mapperCode.StartsWith("c", StringComparison.OrdinalIgnoreCase)) ||
                        (skelA->Bones.Length == targetSkel->Bones.Length &&
                         skelA->Bones.Length > 0 &&
                         string.Equals(skelA->Bones[skelA->Bones.Length - 1].Name.String, targetSkel->Bones[targetSkel->Bones.Length - 1].Name.String, StringComparison.Ordinal)))
                    {
                        mapperLooksPoisoned = true;
                    }
                    else if (!string.IsNullOrWhiteSpace(mapperSrcName))
                    {
                        origSkelName = mapperSrcName;
                    }
                }

                string? remappedSrcCode = null;
                lock (_animSyncLock)
                {
                    if (_remappedBindings.TryGetValue((nint)binding, out var rec) &&
                        !string.Equals(rec.SourceCode, "__SANITIZED__", StringComparison.Ordinal))
                    {
                        remappedSrcCode = rec.SourceCode;
                    }
                }

                var snap = ResolveSourceSkeletonSnapshot(pap, binding, meta, targetSkel);
                var srcCode = ExtractSklbFullCode(origSkelName)
                              ?? ExtractSklbFullCodeFromPapPath(papPath)
                              ?? remappedSrcCode
                              ?? snap?.Code;

                var isExplicitNonHumanPath =
                    papPath.StartsWith("chara/demihuman/", StringComparison.OrdinalIgnoreCase) ||
                    papPath.StartsWith("chara/monster/", StringComparison.OrdinalIgnoreCase);
                var isExplicitHumanPath = papPath.StartsWith("chara/human/", StringComparison.OrdinalIgnoreCase);

                var isNonHumanSource = isExplicitNonHumanPath ||
                    (!string.IsNullOrEmpty(srcCode) && (srcCode[0] == 'd' || srcCode[0] == 'm'));

                if (!isNonHumanSource && !isExplicitHumanPath &&
                    (papPath.StartsWith("cut/", StringComparison.OrdinalIgnoreCase) ||
                     papPath.StartsWith("event/", StringComparison.OrdinalIgnoreCase)))
                {
                    var hint = GetPapMetadataHint(papPath);
                    if (hint is not null && (hint.ModelType == 1 || hint.ModelType == 2))
                        isNonHumanSource = true;
                    else if (snap is not null && !string.IsNullOrEmpty(snap.Code) && (snap.Code[0] == 'd' || snap.Code[0] == 'm'))
                        isNonHumanSource = true;
                }

                var tracks = binding->TransformTrackToBoneIndices;
                var weights = ctrl->TransformTrackWeights;

                if (!isNonHumanSource)
                {
                    if (w > maxHumanWeight)
                        maxHumanWeight = w;
                    if (!isResidentCtrl && w > maxNonResidentHumanWeight)
                        maxNonResidentHumanWeight = w;

                    for (var t = 0; t < tracks.Length; t++)
                    {
                        var boneIdx = tracks[t];
                        if (boneIdx < 0 || boneIdx >= boneCount)
                            continue;
                        var tw = t < weights.Length ? w * (weights[t] / 255f) : w;
                        if (tw <= 0.001f)
                            continue;
                        if (tw > boneHumanWeight[boneIdx])
                            boneHumanWeight[boneIdx] = tw;
                        if (!isResidentCtrl && tw > boneNonResHumanWeight[boneIdx])
                            boneNonResHumanWeight[boneIdx] = tw;
                    }
                    continue;
                }

                if (w > maxNonHumanWeight)
                    maxNonHumanWeight = w;
                if (!isResidentCtrl && w > maxNonResidentNonHumanWeight)
                    maxNonResidentNonHumanWeight = w;

                var hasValidMapper = hasMapper && !mapperLooksPoisoned;
                if (snap != null && !snap.Code.StartsWith("c", StringComparison.OrdinalIgnoreCase) && w > dominantWeight)
                {
                    dominantWeight = w;
                    dominantSnap = snap;
                    dominantHasValidMapper = hasValidMapper;
                }

                if (!hasValidMapper)
                {
                    for (var t = 0; t < tracks.Length; t++)
                    {
                        var boneIdx = tracks[t];
                        if (boneIdx < 0 || boneIdx >= boneCount)
                            continue;
                        var tw = t < weights.Length ? w * (weights[t] / 255f) : w;
                        if (tw <= 0.001f)
                            continue;
                        if (tw > boneNonHumanWeight[boneIdx])
                            boneNonHumanWeight[boneIdx] = tw;
                        if (!isResidentCtrl && tw > boneNonResNonHumanWeight[boneIdx])
                            boneNonResNonHumanWeight[boneIdx] = tw;
                    }
                }
            }
        }

        // A non-resident cutscene/event non-human animation overrides resident Human idle layers (even when both have weight 1.0).
        // Only abort when no non-human animation is active, or when Human layers dominate without an active non-resident non-human layer.
        var nonResidentNonHumanDominant =
            maxNonResidentNonHumanWeight > 0.25f &&
            maxNonResidentNonHumanWeight >= maxNonResidentHumanWeight - 0.05f;

        if (maxNonHumanWeight <= 0.25f ||
            (!nonResidentNonHumanDominant && (maxHumanWeight >= maxNonHumanWeight - 0.05f || maxNonResidentHumanWeight > 0.25f)))
        {
            return;
        }

        var anyCrossDriven = false;
        for (var b = 0; b < boneCount; b++)
        {
            var drivenByNonRes = nonResidentNonHumanDominant &&
                                 boneNonResNonHumanWeight[b] > 0.001f &&
                                 boneNonResNonHumanWeight[b] >= boneNonResHumanWeight[b] - 0.05f;
            var drivenByOverall = boneNonHumanWeight[b] > 0.001f &&
                                  boneNonHumanWeight[b] > boneHumanWeight[b] + 0.05f;
            if (drivenByNonRes || drivenByOverall)
            {
                scratch.CrossDriven[b] = true;
                anyCrossDriven = true;
            }
        }

        var tgtSnap = GetOrBuildTargetSnapshot(targetSkel, targetCode ?? string.Empty);

        // If a non-resident cutscene animation is active via a valid/untracked controller with no per-bone weights set,
        // still mark shared bones present in dominantSnap so translations stay stabilized.
        if (!anyCrossDriven && dominantSnap is not null)
        {
            for (var b = 0; b < boneCount; b++)
            {
                if (!string.IsNullOrEmpty(tgtSnap.BoneNames[b]) && dominantSnap.IndexByName.ContainsKey(tgtSnap.BoneNames[b]))
                    scratch.CrossDriven[b] = true;
            }
        }

        var effectiveCrossWeight = nonResidentNonHumanDominant ? maxNonResidentNonHumanWeight : maxNonHumanWeight;

        // Apply rotation retargeting whenever Havok's own hkaSkeletonMapper isn't genuinely mapping from the Demihuman skeleton
        if (!dominantHasValidMapper && dominantSnap is not null && NeedsRotationRetarget(dominantSnap, tgtSnap, (nint)targetSkel))
            RetargetCrossSkeletonRotations(pose, scratch, tgtSnap, dominantSnap, boneCount, effectiveCrossWeight);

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

            if (!boneName.StartsWith("j_f_", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(boneName, "j_ago", StringComparison.OrdinalIgnoreCase))
                local.Translation = refPose.Translation;

            pose->LocalPose[b] = local;
        }

        pose->LocalInSync = 1;
        pose->ModelInSync = 0;
    }

    private static unsafe void RetargetCrossSkeletonRotations(
        hkaPose* pose,
        AnimThreadScratch scratch,
        SklbSkeletonSnapshot tgtSnap,
        SklbSkeletonSnapshot srcSnap,
        int boneCount,
        float crossWeight)
    {
        var srcCount = srcSnap.BoneNames.Length;
        if (srcCount <= 0 || boneCount <= 0)
            return;

        EnsureCapacity(ref scratch.MappedSrcIdx, boneCount);
        EnsureCapacity(ref scratch.TgtSampledLocal, boneCount);
        EnsureCapacity(ref scratch.TgtAnimModel, boneCount);
        EnsureCapacity(ref scratch.TgtState, boneCount);

        EnsureCapacity(ref scratch.SrcAnimLocal, srcCount);
        EnsureCapacity(ref scratch.SrcAnimModel, srcCount);
        EnsureCapacity(ref scratch.SrcState, srcCount);

        Array.Copy(srcSnap.RefRotations, scratch.SrcAnimLocal, srcCount);
        Array.Clear(scratch.SrcState, 0, srcCount);
        Array.Clear(scratch.TgtState, 0, boneCount);

        for (var b = 0; b < boneCount; b++)
        {
            var r = pose->LocalPose[b].Rotation;
            var q = new Quaternion(r.X, r.Y, r.Z, r.W);
            q = q.LengthSquared() < 0.0001f || !IsFiniteQuat(q) ? Quaternion.Identity : Quaternion.Normalize(q);
            scratch.TgtSampledLocal[b] = q;

            if (scratch.CrossDriven[b] &&
                !string.IsNullOrEmpty(tgtSnap.BoneNames[b]) &&
                srcSnap.IndexByName.TryGetValue(tgtSnap.BoneNames[b], out var srcIdx))
            {
                scratch.MappedSrcIdx[b] = srcIdx;
                scratch.SrcAnimLocal[srcIdx] = q;
            }
            else
            {
                scratch.MappedSrcIdx[b] = -1;
            }
        }

        Quaternion EvalSrcModel(int s)
        {
            if (scratch.SrcState[s] == 2) return scratch.SrcAnimModel[s];
            if (scratch.SrcState[s] == 1) return scratch.SrcAnimLocal[s];
            scratch.SrcState[s] = 1;

            var p = srcSnap.ParentIndices[s];
            var q = p >= 0 && p < srcCount && p != s
                ? Quaternion.Normalize(EvalSrcModel(p) * scratch.SrcAnimLocal[s])
                : scratch.SrcAnimLocal[s];

            scratch.SrcAnimModel[s] = q;
            scratch.SrcState[s] = 2;
            return q;
        }

        Quaternion EvalTgtModel(int b)
        {
            if (scratch.TgtState[b] == 2) return scratch.TgtAnimModel[b];
            if (scratch.TgtState[b] == 1) return scratch.TgtSampledLocal[b];
            scratch.TgtState[b] = 1;

            var p = tgtSnap.ParentIndices[b];
            var hasParent = p >= 0 && p < boneCount && p != b;
            var parentModel = hasParent ? EvalTgtModel(p) : Quaternion.Identity;

            var srcIdx = scratch.MappedSrcIdx[b];
            Quaternion qModel;
            if (srcIdx >= 0)
            {
                var qSrcAnimModel = EvalSrcModel(srcIdx);
                var qWorldDelta = qSrcAnimModel * Quaternion.Conjugate(srcSnap.RefModelRotations[srcIdx]);
                qModel = Quaternion.Normalize(qWorldDelta * tgtSnap.RefModelRotations[b]);
            }
            else
            {
                qModel = hasParent
                    ? Quaternion.Normalize(parentModel * scratch.TgtSampledLocal[b])
                    : scratch.TgtSampledLocal[b];
            }

            scratch.TgtAnimModel[b] = qModel;
            scratch.TgtState[b] = 2;
            return qModel;
        }

        for (var b = 0; b < boneCount; b++)
            EvalTgtModel(b);

        for (var b = 0; b < boneCount; b++)
        {
            if (scratch.MappedSrcIdx[b] < 0)
                continue;

            var p = tgtSnap.ParentIndices[b];
            var parentModel = p >= 0 && p < boneCount && p != b ? scratch.TgtAnimModel[p] : Quaternion.Identity;
            var qNewLocal = Quaternion.Normalize(Quaternion.Conjugate(parentModel) * scratch.TgtAnimModel[b]);

            if (Quaternion.Dot(qNewLocal, scratch.TgtSampledLocal[b]) < 0f)
                qNewLocal = -qNewLocal;

            if (crossWeight < 0.999f)
                qNewLocal = Quaternion.Normalize(Quaternion.Slerp(scratch.TgtSampledLocal[b], qNewLocal, crossWeight));

            if (!IsFiniteQuat(qNewLocal) || qNewLocal.LengthSquared() < 0.0001f)
                continue;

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

    private static bool IsFiniteQuat(Quaternion q) =>
        float.IsFinite(q.X) && float.IsFinite(q.Y) && float.IsFinite(q.Z) && float.IsFinite(q.W);

    private bool NeedsRotationRetarget(SklbSkeletonSnapshot src, SklbSkeletonSnapshot tgt, nint tgtSkelPtr)
    {
        var key = (src, tgtSkelPtr);
        lock (_animSyncLock)
        {
            if (_retargetNeededCache.TryGetValue(key, out var needed))
                return needed;
        }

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

        lock (_animSyncLock)
        {
            if (_retargetNeededCache.Count > 256)
                _retargetNeededCache.Clear();
            _retargetNeededCache[key] = diffFound;
        }
        return diffFound;
    }

    private unsafe SklbSkeletonSnapshot GetOrBuildTargetSnapshot(hkaSkeleton* targetSkel, string code)
    {
        var ptr = (nint)targetSkel;
        var count = targetSkel->Bones.Length;
        lock (_animSyncLock)
        {
            if (_targetSnapshotCache.TryGetValue(ptr, out var cached) &&
                cached.BoneNames.Length == count &&
                MatchesSkeletonEdgeBones(cached, targetSkel, count))
            {
                return cached;
            }
        }

        var snap = BuildSnapshotFromHkaSkeleton(targetSkel, code);
        lock (_animSyncLock)
        {
            if (_targetSnapshotCache.Count > 128)
                _targetSnapshotCache.Clear();
            _targetSnapshotCache[ptr] = snap;
            _retargetNeededCache.Clear();
        }
        return snap;
    }

    private static unsafe bool MatchesSkeletonEdgeBones(SklbSkeletonSnapshot snap, hkaSkeleton* skel, int count)
    {
        if (count == 0)
            return true;

        var first = skel->Bones[0].Name.String ?? string.Empty;
        var mid = skel->Bones[count / 2].Name.String ?? string.Empty;
        var last = skel->Bones[count - 1].Name.String ?? string.Empty;
        return string.Equals(snap.BoneNames[0], first, StringComparison.Ordinal) &&
               string.Equals(snap.BoneNames[count / 2], mid, StringComparison.Ordinal) &&
               string.Equals(snap.BoneNames[count - 1], last, StringComparison.Ordinal);
    }

    private static void EnsureCapacity<T>(ref T[] arr, int needed)
    {
        if (arr.Length < needed)
            arr = new T[Math.Max(needed, 256)];
    }

    private unsafe bool HasConflictingLiveActorUsingBinding(
        nint ownerCbPtr,
        PartialAnimationPackResourceHandle* pap,
        hkaAnimationBinding* binding,
        nint targetSkeletonPtr,
        uint nativeModelCharaId)
    {
        _ = pap;
        _ = nativeModelCharaId;

        if (Environment.CurrentManagedThreadId != _mainThreadId)
            return false;

        foreach (var obj in _objectTable)
        {
            if (obj is null || obj.Address == nint.Zero)
                continue;

            var chara = (Character*)obj.Address;
            var drawObj = chara->GameObject.DrawObject;
            var drawPtr = (nint)drawObj;
            if (drawObj == null || drawObj->GetObjectType() != ObjectType.CharacterBase || drawPtr == ownerCbPtr)
                continue;

            var cb = (CharacterBase*)drawObj;
            if (cb->Skeleton == null || cb->Skeleton->PartialSkeletonCount <= 0)
                continue;

            var pose = cb->Skeleton->PartialSkeletons[0].GetHavokPose(0);
            if (pose == null || (nint)pose->Skeleton == targetSkeletonPtr)
                continue;

            for (var p = 0; p < cb->Skeleton->PartialSkeletonCount; p++)
            {
                var part = &cb->Skeleton->PartialSkeletons[p];
                for (var a = 0; a < part->HavokAnimatedSkeletons.Length; a++)
                {
                    var animSkel = part->GetHavokAnimatedSkeleton(a);
                    if (animSkel == null) continue;
                    for (var c = 0; c < animSkel->AnimationControls.Length; c++)
                    {
                        var ctrl = animSkel->AnimationControls[c].Value;
                        if (ctrl != null && ctrl->Binding.ptr == binding)
                            return true;
                    }
                }
            }
        }

        return false;
    }

    private unsafe hkaSkeleton* FindMatchingEmbeddedSkeleton(
        PartialAnimationPackResourceHandle* pap,
        hkaAnimationBinding* binding,
        string? preferredCode = null)
    {
        if (pap == null || pap->HavokAnimationContainer == null)
            return null;

        var skeletons = pap->HavokAnimationContainer->Skeletons;
        if (skeletons.Length == 0)
            return null;

        var origSkelName = binding != null ? (binding->OriginalSkeletonName.String ?? string.Empty) : string.Empty;
        var origCode = ExtractSklbFullCode(origSkelName);
        var prefFullCode = ExtractSklbFullCode(preferredCode);
        var prefRoot = !string.IsNullOrEmpty(preferredCode) && preferredCode.Length >= 5
            ? preferredCode[..5].ToLowerInvariant()
            : null;

        short maxBoneIdx = -1;
        if (binding != null)
        {
            var tracks = binding->TransformTrackToBoneIndices;
            for (var t = 0; t < tracks.Length; t++)
            {
                if (tracks[t] > maxBoneIdx)
                    maxBoneIdx = tracks[t];
            }
        }

        hkaSkeleton* best = null;
        var bestScore = int.MinValue;
        for (var i = 0; i < skeletons.Length; i++)
        {
            var sk = skeletons[i].ptr;
            if (sk == null || sk->Bones.Length <= 0)
                continue;

            var score = 0;
            var skName = sk->Name.String ?? string.Empty;
            var skCode = ExtractSklbFullCode(skName);

            if (!string.IsNullOrEmpty(origSkelName) &&
                !string.Equals(origSkelName, "n_root", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(origSkelName, "Root", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(skName, origSkelName, StringComparison.OrdinalIgnoreCase))
            {
                score += 1000;
            }

            if (!string.IsNullOrEmpty(origCode) && !string.IsNullOrEmpty(skCode))
            {
                if (string.Equals(origCode, skCode, StringComparison.OrdinalIgnoreCase))
                    score += 500;
                else
                    score -= 300;
            }
            else if (!string.IsNullOrEmpty(skCode) && !string.IsNullOrEmpty(prefRoot))
            {
                if (!string.IsNullOrEmpty(prefFullCode) && string.Equals(skCode, prefFullCode, StringComparison.OrdinalIgnoreCase))
                    score += 450;
                else if (skCode.StartsWith(prefRoot, StringComparison.OrdinalIgnoreCase))
                    score += 350;
            }

            if (maxBoneIdx >= 0)
            {
                if (maxBoneIdx < sk->Bones.Length)
                    score += 200 - Math.Abs(sk->Bones.Length - (maxBoneIdx + 1)) / 4;
                else
                    score -= 400;
            }

            if (i == 0)
                score += 1;

            if (score > bestScore)
            {
                bestScore = score;
                best = sk;
            }
        }

        if (bestScore < 0 && (!string.IsNullOrEmpty(origCode) || (best != null && maxBoneIdx >= best->Bones.Length)))
            return null;

        return best;
    }

    private unsafe void TryRemapCustomAnimationFromEmbeddedPap(
        nint ownerCbPtr,
        hkaAnimationBinding* binding,
        PartialAnimationPackResourceHandle* pap,
        hkaSkeleton* targetSkeleton)
    {
        if (binding == null || pap == null || targetSkeleton == null || targetSkeleton->Bones.Length == 0)
            return;

        var origSkelName = binding->OriginalSkeletonName.String ?? string.Empty;
        var targetSkelName = targetSkeleton->Name.String ?? string.Empty;
        var origCode = ExtractSklbFullCode(origSkelName);
        var tgtCode = ExtractSklbFullCode(targetSkelName);
        if (!HasOutOfBoundsBoneTrack(binding, targetSkeleton) &&
            ((!string.IsNullOrEmpty(origCode) && !string.IsNullOrEmpty(tgtCode) &&
              string.Equals(origCode, tgtCode, StringComparison.OrdinalIgnoreCase)) ||
             (!string.IsNullOrEmpty(origSkelName) &&
              !string.Equals(origSkelName, "n_root", StringComparison.OrdinalIgnoreCase) &&
              !string.Equals(origSkelName, "Root", StringComparison.OrdinalIgnoreCase) &&
              string.Equals(origSkelName, targetSkelName, StringComparison.OrdinalIgnoreCase))))
        {
            return;
        }

        if (HasConflictingLiveActorUsingBinding(ownerCbPtr, pap, binding, (nint)targetSkeleton, 0))
            return;

        var bindingPtr = (nint)binding;
        var targetSkelPtr = (nint)targetSkeleton;
        var trackCount = binding->TransformTrackToBoneIndices.Length;

        lock (_animSyncLock)
        {
            if (_remappedBindings.TryGetValue(bindingPtr, out var existing))
            {
                if (!string.Equals(existing.SourceCode, "__SANITIZED__", StringComparison.Ordinal) &&
                    DoesRemapRecordStillMatch(existing, targetSkelPtr, origSkelName, trackCount, binding))
                {
                    return;
                }

                RestoreRecordIfStillActive(binding, existing);
                _remappedBindings.Remove(bindingPtr);
                if (_bindingsByDrawObj.TryGetValue(existing.DrawObjPtr, out var set))
                    set.Remove(bindingPtr);
            }
        }

        var papPath = pap->FileName.ToString();
        var srcSkel = FindMatchingEmbeddedSkeleton(pap, binding);
        SklbSkeletonSnapshot? sourceSnap = null;
        string code;

        if (srcSkel != null && srcSkel->Bones.Length > 0)
        {
            var skelName = srcSkel->Name.String ?? string.Empty;
            code = ExtractSklbFullCode(origSkelName)
                   ?? ExtractSklbFullCode(skelName)
                   ?? ExtractSklbFullCodeFromPapPath(papPath)
                   ?? string.Empty;
            sourceSnap = BuildSnapshotFromHkaSkeleton(srcSkel, code);
        }
        else
        {
            sourceSnap = ResolveSourceSkeletonSnapshot(pap, binding, null, targetSkeleton);
            code = sourceSnap?.Code ?? string.Empty;
        }

        if (sourceSnap is null || sourceSnap.BoneNames.Length == 0)
            return;

        var isHumanHint = code.StartsWith("c", StringComparison.OrdinalIgnoreCase) ||
                          papPath.StartsWith("chara/human/", StringComparison.OrdinalIgnoreCase) ||
                          (GetPapMetadataHint(papPath) is { ModelType: 0 });
        ApplyNameRemapToBinding(ownerCbPtr, binding, sourceSnap, targetSkeleton, isHumanHint);
    }

    private unsafe void TryRemapBindingForActor(
        nint ownerCbPtr,
        hkaAnimationBinding* binding,
        PartialAnimationPackResourceHandle* pap,
        hkaSkeleton* targetSkeleton,
        ConvertedActorMeta meta)
    {
        if (binding == null || targetSkeleton == null || targetSkeleton->Bones.Length == 0)
            return;

        var bindingPtr = (nint)binding;
        var targetSkelPtr = (nint)targetSkeleton;
        var origSkelName = binding->OriginalSkeletonName.String ?? string.Empty;
        var targetSkelName = targetSkeleton->Name.String ?? string.Empty;
        var trackCount = binding->TransformTrackToBoneIndices.Length;

        // If the binding already targets this exact Human skeleton with all indices in bounds, never rewrite it
        var origCode = ExtractSklbFullCode(origSkelName);
        var tgtCode = ExtractSklbFullCode(targetSkelName);
        if (!HasOutOfBoundsBoneTrack(binding, targetSkeleton) &&
            ((!string.IsNullOrEmpty(origCode) && !string.IsNullOrEmpty(tgtCode) &&
              string.Equals(origCode, tgtCode, StringComparison.OrdinalIgnoreCase)) ||
             (!string.IsNullOrEmpty(origSkelName) &&
              !string.Equals(origSkelName, "n_root", StringComparison.OrdinalIgnoreCase) &&
              !string.Equals(origSkelName, "Root", StringComparison.OrdinalIgnoreCase) &&
              string.Equals(origSkelName, targetSkelName, StringComparison.OrdinalIgnoreCase))))
        {
            return;
        }

        lock (_animSyncLock)
        {
            if (_remappedBindings.TryGetValue(bindingPtr, out var existing))
            {
                if (!string.Equals(existing.SourceCode, "__SANITIZED__", StringComparison.Ordinal) &&
                    DoesRemapRecordStillMatch(existing, targetSkelPtr, origSkelName, trackCount, binding))
                {
                    return;
                }

                // If pap was unknown earlier and we only sanitized, wait until pap is resolved before retrying
                if (string.Equals(existing.SourceCode, "__SANITIZED__", StringComparison.Ordinal) && pap == null)
                    return;

                // Only restore if this binding pointer still holds the exact remapped data we wrote
                RestoreRecordIfStillActive(binding, existing);
                _remappedBindings.Remove(bindingPtr);
                if (_bindingsByDrawObj.TryGetValue(existing.DrawObjPtr, out var set))
                    set.Remove(bindingPtr);
            }
        }

        if (HasConflictingLiveActorUsingBinding(ownerCbPtr, pap, binding, targetSkelPtr, meta.NativeModelCharaId))
            return;

        var sourceSnap = ResolveSourceSkeletonSnapshot(pap, binding, meta, targetSkeleton);
        if (sourceSnap is null || sourceSnap.BoneNames.Length == 0)
            return;

        var papPath = pap != null ? pap->FileName.ToString() : string.Empty;
        var isExplicitNonHumanSnap = !string.IsNullOrEmpty(sourceSnap.Code) &&
                                     (sourceSnap.Code[0] == 'd' || sourceSnap.Code[0] == 'm');
        var isHumanHint = !isExplicitNonHumanSnap &&
                          (sourceSnap.Code.StartsWith("c", StringComparison.OrdinalIgnoreCase) ||
                           papPath.StartsWith("chara/human/", StringComparison.OrdinalIgnoreCase));

        ApplyNameRemapToBinding(ownerCbPtr, binding, sourceSnap, targetSkeleton, isHumanHint);
    }

    private static unsafe bool DoesRemapRecordStillMatch(
        RemappedBindingRecord rec,
        nint targetSkelPtr,
        string origSkelName,
        int trackCount,
        hkaAnimationBinding* binding)
    {
        if (rec.TargetSkelPtr != targetSkelPtr ||
            !string.Equals(rec.OrigSkelName, origSkelName, StringComparison.Ordinal) ||
            rec.OriginalIndices.Length != trackCount ||
            rec.RemappedIndices.Length != trackCount)
        {
            return false;
        }

        var tracks = binding->TransformTrackToBoneIndices;
        for (var i = 0; i < trackCount; i++)
        {
            if (tracks[i] != rec.RemappedIndices[i])
                return false;
        }

        return true;
    }

    private unsafe void ApplyNameRemapToBinding(
        nint ownerCbPtr,
        hkaAnimationBinding* binding,
        SklbSkeletonSnapshot sourceSnap,
        hkaSkeleton* targetSkeleton,
        bool isHumanSourceHint = false)
    {
        var bindingPtr = (nint)binding;
        var targetSkelPtr = (nint)targetSkeleton;
        var origSkelName = binding->OriginalSkeletonName.String ?? string.Empty;

        var sourceBoneNames = sourceSnap.BoneNames;
        var isHumanSource = isHumanSourceHint || sourceSnap.Code.StartsWith("c", StringComparison.OrdinalIgnoreCase);
        var targetBones = targetSkeleton->Bones;
        var targetIndexByName = new Dictionary<string, short>(targetBones.Length, StringComparer.OrdinalIgnoreCase);
        for (short i = 0; i < targetBones.Length; i++)
        {
            var bName = targetBones[i].Name.String;
            if (!string.IsNullOrWhiteSpace(bName))
                targetIndexByName.TryAdd(bName, i);
        }

        var tracks = binding->TransformTrackToBoneIndices;
        var trackCount = tracks.Length;
        var origCopy = new short[trackCount];
        var mappedIndices = new short[trackCount];
        var anyDiff = false;

        for (var t = 0; t < trackCount; t++)
        {
            var origIdx = tracks[t];
            origCopy[t] = origIdx;

            short mapped = -1;
            if (origIdx >= 0 && origIdx < sourceBoneNames.Length)
            {
                var srcName = sourceBoneNames[origIdx];
                if (!string.IsNullOrEmpty(srcName))
                {
                    if (targetIndexByName.TryGetValue(srcName, out var targetIdx))
                        mapped = targetIdx;
                }
            }
            else if (isHumanSource && origIdx >= sourceBoneNames.Length && origIdx < targetBones.Length)
            {
                // Preserve valid Human extended/IVCS bone tracks when source snapshot came from a vanilla skeleton
                mapped = origIdx;
            }

            mappedIndices[t] = mapped;
            if (mapped != origIdx)
                anyDiff = true;
        }

        if (!anyDiff)
            return;

        var rec = new RemappedBindingRecord
        {
            DrawObjPtr = ownerCbPtr,
            TargetSkelPtr = targetSkelPtr,
            OrigSkelName = origSkelName,
            SourceCode = sourceSnap.Code,
            OriginalIndices = origCopy,
            RemappedIndices = mappedIndices,
        };

        lock (_animSyncLock)
        {
            if (_remappedBindings.Count > 2048)
            {
                _remappedBindings.Clear();
                _bindingsByDrawObj.Clear();
            }

            _remappedBindings[bindingPtr] = rec;
            if (!_bindingsByDrawObj.TryGetValue(ownerCbPtr, out var set))
            {
                set = [];
                _bindingsByDrawObj[ownerCbPtr] = set;
            }
            set.Add(bindingPtr);
        }

        for (var t = 0; t < trackCount; t++)
            tracks[t] = mappedIndices[t];
    }

    private unsafe SklbSkeletonSnapshot? ResolveSourceSkeletonSnapshot(
        PartialAnimationPackResourceHandle* pap,
        hkaAnimationBinding* binding,
        ConvertedActorMeta? meta,
        hkaSkeleton* targetSkeleton = null)
    {
        var papPath = pap != null ? pap->FileName.ToString() : null;
        var origSkelName = binding->OriginalSkeletonName.String;
        var origCode = ExtractSklbFullCode(origSkelName);
        var papHint = !string.IsNullOrEmpty(papPath) ? GetPapMetadataHint(papPath) : null;
        var isCutOrEventPap = !string.IsNullOrEmpty(papPath) &&
                              (papPath.StartsWith("cut/", StringComparison.OrdinalIgnoreCase) ||
                               papPath.StartsWith("event/", StringComparison.OrdinalIgnoreCase));

        // Never assume a cut/ or event/ .pap is Human solely because its header has ModelType == 0 (often default/unset).
        var isExplicitHumanPap = (!string.IsNullOrEmpty(papPath) && papPath.StartsWith("chara/human/", StringComparison.OrdinalIgnoreCase)) ||
                                 (!string.IsNullOrEmpty(origCode) && origCode.StartsWith("c", StringComparison.OrdinalIgnoreCase)) ||
                                 (!isCutOrEventPap && meta is null && papHint is { ModelType: 0 });

        var embeddedSkel = FindMatchingEmbeddedSkeleton(pap, binding, isExplicitHumanPap ? null : meta?.NativeCode);
        if (embeddedSkel != null && embeddedSkel->Bones.Length > 0)
        {
            var code = origCode
                       ?? ExtractSklbFullCode(embeddedSkel->Name.String)
                       ?? ExtractSklbFullCodeFromPapPath(papPath)
                       ?? string.Empty;
            if (string.IsNullOrEmpty(code) && papHint is not null && papHint.ModelId > 0)
            {
                code = papHint.ModelType switch
                {
                    0 => $"c{papHint.ModelId:D4}b0001",
                    1 => $"m{papHint.ModelId:D4}b0001",
                    2 => $"d{papHint.ModelId:D4}b0001",
                    _ => string.Empty,
                };
            }
            if (string.IsNullOrEmpty(code) && meta is not null && !isExplicitHumanPap)
                code = $"{meta.NativeCode}b0001";

            return BuildSnapshotFromHkaSkeleton(embeddedSkel, code);
        }

        var sklbPath = InferSklbPathFromPapPath(papPath)
                       ?? InferSklbPathFromOriginalSkeletonName(origSkelName);

        short maxTrackBoneIdx = -1;
        string? cachedRemapSourceCode = null;
        if (binding != null)
        {
            short[]? origIndices = null;
            lock (_animSyncLock)
            {
                if (_remappedBindings.TryGetValue((nint)binding, out var existingRec))
                {
                    origIndices = existingRec.OriginalIndices;
                    if (!string.Equals(existingRec.SourceCode, "__SANITIZED__", StringComparison.Ordinal))
                        cachedRemapSourceCode = existingRec.SourceCode;
                }
            }

            if (origIndices is not null)
            {
                for (var t = 0; t < origIndices.Length; t++)
                {
                    if (origIndices[t] > maxTrackBoneIdx)
                        maxTrackBoneIdx = origIndices[t];
                }
            }
            else
            {
                var tracks = binding->TransformTrackToBoneIndices;
                for (var t = 0; t < tracks.Length; t++)
                {
                    if (tracks[t] > maxTrackBoneIdx)
                        maxTrackBoneIdx = tracks[t];
                }
            }
        }

        if (string.IsNullOrEmpty(sklbPath) && !string.IsNullOrEmpty(cachedRemapSourceCode))
            sklbPath = InferSklbPathFromOriginalSkeletonName(cachedRemapSourceCode);

        // For cutscene/event/shared .pap packs without an explicit skeleton name in path or binding,
        // disambiguate between the converted actor's native Demihuman/Monster skeleton and Human c0101
        // using path tokens, PAP header ModelType/ModelId, animation clip names, and bone index bounds.
        if (string.IsNullOrEmpty(sklbPath) && !string.IsNullOrEmpty(papPath))
        {
            var pathCode = ExtractSklbFullCode(papPath);
            if (!string.IsNullOrEmpty(pathCode))
            {
                sklbPath = InferSklbPathFromOriginalSkeletonName(pathCode);
            }

            if (string.IsNullOrEmpty(sklbPath) && papHint is not null && papHint.ModelId > 0 && papHint.ModelType is 1 or 2)
            {
                sklbPath = papHint.ModelType == 1
                    ? $"chara/monster/m{papHint.ModelId:D4}/skeleton/base/b0001/skl_m{papHint.ModelId:D4}b0001.sklb"
                    : $"chara/demihuman/d{papHint.ModelId:D4}/skeleton/base/b0001/skl_d{papHint.ModelId:D4}b0001.sklb";
            }

            if (string.IsNullOrEmpty(sklbPath) && meta is not null &&
                (papPath.Contains(meta.NativeCode, StringComparison.OrdinalIgnoreCase) ||
                 (papHint is not null && papHint.AnimationNames.Any(n => n.Contains(meta.NativeCode, StringComparison.OrdinalIgnoreCase)))))
            {
                sklbPath = $"chara/{meta.NativeFolder}/{meta.NativeCode}/skeleton/base/b0001/skl_{meta.NativeCode}b0001.sklb";
            }

            if (string.IsNullOrEmpty(sklbPath) && papHint is { ModelType: 0, ModelId: > 0 })
            {
                var humanCandidatePath = $"chara/human/c{papHint.ModelId:D4}/skeleton/base/b0001/skl_c{papHint.ModelId:D4}b0001.sklb";
                if (meta is not null && isCutOrEventPap)
                {
                    var nativePath = $"chara/{meta.NativeFolder}/{meta.NativeCode}/skeleton/base/b0001/skl_{meta.NativeCode}b0001.sklb";
                    var humanSnap = GetSklbSnapshot(humanCandidatePath, preferVanillaSqPack: true);
                    var nativeSnap = GetSklbSnapshot(nativePath, preferVanillaSqPack: true);
                    // If tracks exceed the Human skeleton's bone count (or fit the native skeleton more closely when native has extra bones),
                    // treat the cutscene pack as authored for the actor's native Demihuman/Monster skeleton.
                    if (nativeSnap is not null && maxTrackBoneIdx >= 0 &&
                        humanSnap is not null && maxTrackBoneIdx >= humanSnap.BoneNames.Length &&
                        maxTrackBoneIdx < nativeSnap.BoneNames.Length)
                    {
                        sklbPath = nativePath;
                    }
                    else
                    {
                        sklbPath = humanCandidatePath;
                    }
                }
                else
                {
                    sklbPath = humanCandidatePath;
                }
            }
            else if (string.IsNullOrEmpty(sklbPath) && meta is not null && isCutOrEventPap)
            {
                // Header had ModelType=0, ModelId=0 (unset) or unreadable: prefer the converted actor's native skeleton
                // whenever track indices fit it, falling back to c0101 only if tracks exceed native bone count.
                var nativePath = $"chara/{meta.NativeFolder}/{meta.NativeCode}/skeleton/base/b0001/skl_{meta.NativeCode}b0001.sklb";
                var nativeSnap = GetSklbSnapshot(nativePath, preferVanillaSqPack: true);
                if (nativeSnap is not null && (maxTrackBoneIdx < 0 || maxTrackBoneIdx < nativeSnap.BoneNames.Length))
                    sklbPath = nativePath;
                else
                    sklbPath = "chara/human/c0101/skeleton/base/b0001/skl_c0101b0001.sklb";
            }
            else if (string.IsNullOrEmpty(sklbPath) && papHint is { ModelType: 0 })
            {
                sklbPath = "chara/human/c0101/skeleton/base/b0001/skl_c0101b0001.sklb";
            }
            else if (string.IsNullOrEmpty(sklbPath) && meta is null &&
                     targetSkeleton != null &&
                     HasOutOfBoundsBoneTrack(binding, targetSkeleton) &&
                     isCutOrEventPap)
            {
                sklbPath = "chara/human/c0101/skeleton/base/b0001/skl_c0101b0001.sklb";
            }
        }
        else if (string.IsNullOrEmpty(sklbPath) && string.IsNullOrEmpty(papPath) && meta is not null &&
                 targetSkeleton != null && HasOutOfBoundsBoneTrack(binding, targetSkeleton))
        {
            var nativePath = $"chara/{meta.NativeFolder}/{meta.NativeCode}/skeleton/base/b0001/skl_{meta.NativeCode}b0001.sklb";
            var nativeSnap = GetSklbSnapshot(nativePath, preferVanillaSqPack: true);
            if (nativeSnap is not null && maxTrackBoneIdx >= 0 && maxTrackBoneIdx < nativeSnap.BoneNames.Length)
                sklbPath = nativePath;
        }

        if (string.IsNullOrEmpty(sklbPath))
            return null;

        // If the .pap itself is vanilla (not modded in Penumbra) and has no embedded skeleton,
        // resolve its vanilla SqPack .sklb so modded/IVCS target skeletons still remap shifted bone indices cleanly.
        var isPapModded = !string.IsNullOrEmpty(papPath) &&
                          Environment.CurrentManagedThreadId == _mainThreadId &&
                          IsPathModdedInPenumbra(papPath, meta?.ObjectIndex ?? -1);
        return GetSklbSnapshot(sklbPath, preferVanillaSqPack: !isPapModded);
    }

    private PapMetadataHint? GetPapMetadataHint(string? papPath)
    {
        if (string.IsNullOrWhiteSpace(papPath))
            return null;

        var norm = papPath.Trim().Replace('\\', '/').TrimStart('/');
        lock (_animSyncLock)
        {
            if (_papMetadataCache.TryGetValue(norm, out var cached))
                return cached;
        }

        var isMainThread = Environment.CurrentManagedThreadId == _mainThreadId;
        PapMetadataHint? result = null;
        try
        {
            byte[]? bytes = null;
            if (isMainThread)
            {
                try
                {
                    var resolved = ResolvePenumbraPath(norm);
                    if (!string.IsNullOrWhiteSpace(resolved) &&
                        !string.Equals(resolved, norm, StringComparison.OrdinalIgnoreCase) &&
                        File.Exists(resolved))
                    {
                        bytes = File.ReadAllBytes(resolved);
                    }
                }
                catch
                {
                    // Fall through to Lumina SqPack lookup
                }
            }

            if (bytes is null && _dataManager.FileExists(norm))
            {
                bytes = _dataManager.GetFile(norm)?.Data;
            }

            if (bytes is { Length: >= 0x1A })
            {
                var header = HavokBinaryReader.ReadPapHeader(bytes);
                if (header.IsPap)
                {
                    var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    for (var i = 0; i < Math.Clamp((int)header.AnimationCount, 0, 2048); i++)
                    {
                        var off = (int)header.InfoOffset + i * 40;
                        if (off < 0 || off + 32 > bytes.Length)
                            break;
                        var len = 0;
                        while (len < 32 && bytes[off + len] != 0)
                            len++;
                        if (len > 0)
                            names.Add(Encoding.UTF8.GetString(bytes, off, len));
                    }

                    result = new PapMetadataHint
                    {
                        ModelType = header.ModelType,
                        ModelId = header.ModelId,
                        AnimationNames = names,
                    };
                }
            }
        }
        catch
        {
            // Ignore transient Lumina/disk lookup errors
        }

        if (result is not null || isMainThread)
        {
            lock (_animSyncLock)
            {
                if (_papMetadataCache.Count > 512)
                    _papMetadataCache.Clear();
                _papMetadataCache[norm] = result;
            }
        }

        return result;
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

    private static string? ExtractSklbFullCodeFromPapPath(string? papPath)
    {
        var sklb = InferSklbPathFromPapPath(papPath);
        return sklb is not null ? ExtractSklbFullCode(sklb) : null;
    }

    private static string? InferSklbPathFromPapPath(string? papPath)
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

    private unsafe SklbSkeletonSnapshot? GetSklbSnapshot(string sklbPath, bool preferVanillaSqPack = false)
    {
        var cacheKey = preferVanillaSqPack ? $"vanilla|{sklbPath}" : sklbPath;
        lock (_animSyncLock)
        {
            if (_sklbSnapshotCache.TryGetValue(cacheKey, out var cached))
                return cached;
        }

        var code = ExtractSklbFullCode(sklbPath) ?? string.Empty;
        var isNonHumanNative = sklbPath.StartsWith("chara/demihuman/", StringComparison.OrdinalIgnoreCase) ||
                               sklbPath.StartsWith("chara/monster/", StringComparison.OrdinalIgnoreCase);

        // 1. For modded/live Human skeletons (when not explicitly requesting vanilla SqPack for a vanilla .pap),
        //    check live actors or Penumbra overrides first so custom/IVCS skeletons are respected.
        if (!preferVanillaSqPack && !isNonHumanNative && Environment.CurrentManagedThreadId == _mainThreadId)
        {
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
                            CacheSklbSnapshot(cacheKey, liveSnap);
                            return liveSnap;
                        }
                    }
                }
            }
            catch
            {
                // Fall through to managed/ResourceHandle lookup
            }

            try
            {
                var resolved = ResolvePenumbraPath(sklbPath);
                if (!string.IsNullOrWhiteSpace(resolved) &&
                    !string.Equals(resolved, sklbPath, StringComparison.OrdinalIgnoreCase) &&
                    File.Exists(resolved))
                {
                    var modParsed = HavokBinaryReader.ParseSklb(File.ReadAllBytes(resolved));
                    if (modParsed is not null && modParsed.BoneNames.Length > 0)
                    {
                        var snap = BuildSnapshotFromParsedSklb(modParsed, code);
                        CacheSklbSnapshot(cacheKey, snap);
                        return snap;
                    }
                }
            }
            catch
            {
                // Fall through to SqPack
            }
        }

        // 2. Read directly from Lumina SqPack via IDataManager + HavokBinaryReader:
        //    This works on any thread AND bypasses Penumbra human-skeleton swaps when resolving Demi-Human native bones.
        try
        {
            if (_dataManager.FileExists(sklbPath))
            {
                var file = _dataManager.GetFile(sklbPath);
                if (file is not null && file.Data.Length > 0)
                {
                    var parsed = HavokBinaryReader.ParseSklb(file.Data);
                    if (parsed is not null && parsed.BoneNames.Length > 0)
                    {
                        var snap = BuildSnapshotFromParsedSklb(parsed, code);
                        // Only cache Human skeletons if resolved on the main thread (where Penumbra overrides apply)
                        if (preferVanillaSqPack || isNonHumanNative || Environment.CurrentManagedThreadId == _mainThreadId)
                            CacheSklbSnapshot(cacheKey, snap);
                        return snap;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _log.Debug($"Managed GetSklbSnapshot skipped for '{sklbPath}': {ex.Message}");
        }

        if (Environment.CurrentManagedThreadId != _mainThreadId)
            return null;

        // 3. Final fallback via native SkeletonResourceHandle
        SklbSkeletonSnapshot? result = null;
        try
        {
            if (_dataManager.FileExists(sklbPath))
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
            CacheSklbSnapshot(cacheKey, result);

        return result;
    }

    private static SklbSkeletonSnapshot BuildSnapshotFromParsedSklb(HavokBinaryReader.ParsedSklbData parsed, string code)
    {
        var haraIdx = parsed.IndexByName.TryGetValue("n_hara", out var idx) ? idx : -1;
        return new SklbSkeletonSnapshot
        {
            Code = code,
            BoneNames = parsed.BoneNames,
            ParentIndices = parsed.ParentIndices,
            RefTranslations = parsed.RefTranslations,
            RefRotations = parsed.RefRotations,
            RefScales = parsed.RefScales,
            RefModelRotations = parsed.RefModelRotations,
            IndexByName = parsed.IndexByName,
            HaraIndex = haraIdx,
        };
    }

    private void CacheSklbSnapshot(string sklbPath, SklbSkeletonSnapshot snap)
    {
        lock (_animSyncLock)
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

        return new SklbSkeletonSnapshot
        {
            Code = code,
            BoneNames = names,
            ParentIndices = parents,
            RefTranslations = refTrans,
            RefRotations = refRots,
            RefScales = refScales,
            RefModelRotations = refModelRots,
            IndexByName = indexByName,
            HaraIndex = haraIndex,
        };
    }

    private unsafe void RestoreBindingIfRemapped(hkaAnimationBinding* binding, nint ownerDrawObjPtr)
    {
        if (binding == null)
            return;

        lock (_animSyncLock)
        {
            var bindingPtr = (nint)binding;
            if (_remappedBindings.TryGetValue(bindingPtr, out var entry) &&
                entry.DrawObjPtr == ownerDrawObjPtr)
            {
                RestoreRecordIfStillActive(binding, entry);
                _remappedBindings.Remove(bindingPtr);
                if (_bindingsByDrawObj.TryGetValue(entry.DrawObjPtr, out var set))
                    set.Remove(bindingPtr);
            }
        }
    }

    private static unsafe void RestoreRecordIfStillActive(hkaAnimationBinding* binding, RemappedBindingRecord entry)
    {
        if (binding == null)
            return;

        var origSkel = binding->OriginalSkeletonName.String ?? string.Empty;
        var tracks = binding->TransformTrackToBoneIndices;
        if (tracks.Length != entry.OriginalIndices.Length ||
            !string.Equals(origSkel, entry.OrigSkelName, StringComparison.Ordinal))
        {
            return;
        }

        // Only restore if the binding still contains our remapped indices (protects against address reuse)
        var checkLen = Math.Min(tracks.Length, entry.RemappedIndices.Length);
        for (var i = 0; i < checkLen; i++)
        {
            if (tracks[i] != entry.RemappedIndices[i])
                return;
        }

        for (var i = 0; i < tracks.Length; i++)
            tracks[i] = entry.OriginalIndices[i];
    }

    private unsafe void RestoreLiveDrawObjectBindings(CharacterBase* cb)
    {
        if (cb == null || cb->Skeleton == null || cb->Skeleton->PartialSkeletons == null)
            return;

        var cbPtr = (nint)cb;
        for (var p = 0; p < cb->Skeleton->PartialSkeletonCount; p++)
        {
            var partial = &cb->Skeleton->PartialSkeletons[p];
            for (var a = 0; a < partial->HavokAnimatedSkeletons.Length; a++)
            {
                var animSkel = partial->GetHavokAnimatedSkeleton(a);
                if (animSkel == null)
                    continue;

                for (var c = 0; c < animSkel->AnimationControls.Length; c++)
                {
                    var ctrl = animSkel->AnimationControls[c].Value;
                    if (ctrl != null && ctrl->Binding.ptr != null)
                        RestoreBindingIfRemapped(ctrl->Binding.ptr, cbPtr);
                }
            }
        }
    }

    private unsafe void RestoreLiveRemappedBindings()
    {
        try
        {
            foreach (var obj in _objectTable)
            {
                if (obj is null || obj.Address == nint.Zero)
                    continue;

                var chara = (Character*)obj.Address;
                var drawObj = chara->GameObject.DrawObject;
                if (drawObj != null && drawObj->GetObjectType() == ObjectType.CharacterBase)
                    RestoreLiveDrawObjectBindings((CharacterBase*)drawObj);
            }
        }
        catch
        {
            // Ignore shutdown teardown errors
        }

        lock (_animSyncLock)
        {
            _remappedBindings.Clear();
            _bindingsByDrawObj.Clear();
        }
    }

    // =========================================================================
    // Live Glamourer Design Watcher & Auto-Sync -> Saved NPC Profiles
    // =========================================================================

    private void InitializeGlamourerDesignWatcher()
    {
        if (string.IsNullOrWhiteSpace(_pluginConfigsDir))
            return;

        var designsRoot = Path.Combine(_pluginConfigsDir, "Glamourer", "designs");
        if (!Directory.Exists(designsRoot))
            return;

        try
        {
            _glamourerDesignWatcher = new FileSystemWatcher(designsRoot, "*.json")
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime,
                EnableRaisingEvents = true,
            };

            FileSystemEventHandler onChanged = (_, _) => _glamourerDesignsDirty = true;
            RenamedEventHandler onRenamed = (_, _) => _glamourerDesignsDirty = true;

            _glamourerDesignWatcher.Created += onChanged;
            _glamourerDesignWatcher.Changed += onChanged;
            _glamourerDesignWatcher.Deleted += onChanged;
            _glamourerDesignWatcher.Renamed += onRenamed;
        }
        catch (Exception ex)
        {
            _log.Debug($"Glamourer design watcher unavailable: {ex.Message}");
        }
    }

    public bool SyncLinkedGlamourerProfiles(Configuration config, bool force = false)
    {
        if (string.IsNullOrWhiteSpace(_pluginConfigsDir) || config.GlamourerProfiles.Count == 0)
            return false;

        var now = Environment.TickCount64;
        if (!force && !_glamourerDesignsDirty && now - _lastGlamourerDesignSyncTick < 1500)
            return false;

        _lastGlamourerDesignSyncTick = now;
        _glamourerDesignsDirty = false;

        var designsRoot = Path.Combine(_pluginConfigsDir, "Glamourer", "designs");
        if (!Directory.Exists(designsRoot))
            return false;

        try
        {
            var currentFiles = Directory.EnumerateFiles(designsRoot, "*.json", SearchOption.AllDirectories)
                .Take(1000)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var oldFile in _glamourerFileTicks.Keys.Where(f => !currentFiles.Contains(f)).ToList())
            {
                _glamourerFileTicks.Remove(oldFile);
                _glamourerDesignSnapshotByFile.Remove(oldFile);
            }

            foreach (var file in currentFiles)
            {
                try
                {
                    var ticks = File.GetLastWriteTimeUtc(file).Ticks;
                    if (_glamourerFileTicks.TryGetValue(file, out var prevTicks) &&
                        prevTicks == ticks &&
                        _glamourerDesignSnapshotByFile.ContainsKey(file))
                    {
                        continue;
                    }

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

                    _glamourerFileTicks[file] = ticks;
                    _glamourerDesignSnapshotByFile[file] = new SavedGlamourerDesign(
                        identifier,
                        name,
                        rel,
                        file,
                        raw,
                        string.Empty,
                        string.Empty,
                        []);
                }
                catch
                {
                    // Skip partially written design file; next tick will pick it up
                }
            }
        }
        catch
        {
            return false;
        }

        if (_glamourerDesignSnapshotByFile.Count == 0)
            return false;

        var byIdentifier = new Dictionary<string, SavedGlamourerDesign>(StringComparer.OrdinalIgnoreCase);
        var byPath = new Dictionary<string, SavedGlamourerDesign>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in _glamourerDesignSnapshotByFile.Values)
        {
            if (!string.IsNullOrWhiteSpace(d.Identifier))
                byIdentifier.TryAdd(d.Identifier, d);
            byPath[d.FilePath] = d;
        }

        var anyChanged = false;
        foreach (var profile in config.GlamourerProfiles)
        {
            if (!profile.SyncWithGlamourerDesign)
                continue;

            SavedGlamourerDesign? matched = null;
            if (!string.IsNullOrWhiteSpace(profile.SourceDesignIdentifier))
                byIdentifier.TryGetValue(profile.SourceDesignIdentifier, out matched);

            if (matched is null && !string.IsNullOrWhiteSpace(profile.SourceDesignFilePath))
                byPath.TryGetValue(profile.SourceDesignFilePath, out matched);

            if (matched is null &&
                TryDecodeGlamourerDesign(profile.DesignData, out var embeddedObj, out _) &&
                embeddedObj is not null)
            {
                var embeddedId = embeddedObj["Identifier"]?.ToString()?.Trim();
                if (!string.IsNullOrWhiteSpace(embeddedId))
                    byIdentifier.TryGetValue(embeddedId, out matched);
            }

            if (matched is null)
                continue;

            var nameChanged = !string.IsNullOrWhiteSpace(matched.Name) &&
                              !string.Equals(profile.ProfileName, matched.Name, StringComparison.Ordinal);
            var dataChanged = !string.Equals(profile.DesignData.Trim(), matched.RawJson.Trim(), StringComparison.Ordinal);
            var metaBackfill = !string.Equals(profile.SourceDesignIdentifier, matched.Identifier, StringComparison.OrdinalIgnoreCase) ||
                               !string.Equals(profile.SourceDesignFilePath, matched.FilePath, StringComparison.OrdinalIgnoreCase);

            if (nameChanged || dataChanged || metaBackfill)
            {
                if (nameChanged)
                    profile.ProfileName = matched.Name;
                if (dataChanged)
                    profile.DesignData = matched.RawJson;

                profile.SourceDesignIdentifier = matched.Identifier;
                profile.SourceDesignFilePath = matched.FilePath;
                if (nameChanged || dataChanged)
                {
                    profile.UpdatedAt = DateTimeOffset.UtcNow;
                    anyChanged = true;
                }
            }
        }

        if (!anyChanged)
            return false;

        try
        {
            _pluginInterface.SavePluginConfig(config);
        }
        catch (Exception ex)
        {
            _log.Debug($"Failed saving live-synced Glamourer profiles: {ex.Message}");
        }

        // Refresh manual actor overrides referencing updated profiles
        foreach (var addr in _manualOverridesByAddress.Keys.ToList())
        {
            var cur = _manualOverridesByAddress[addr];
            var updated = config.GlamourerProfiles.FirstOrDefault(p =>
                string.Equals(p.Id, cur.Profile.Id, StringComparison.OrdinalIgnoreCase));
            if (updated is not null)
            {
                var recompiled = GetOrCompileProfile(updated);
                if (recompiled is not null)
                    _manualOverridesByAddress[addr] = (updated.Clone(), recompiled);
            }
        }

        DesignSyncRevision++;
        InvalidateGlamourerProfileCache();
        _log.Debug($"Live-synced updated Glamourer design(s) to saved NPC profiles (rev {DesignSyncRevision}).");
        return true;
    }

    public void Dispose()
    {
        _glamourerDesignWatcher?.Dispose();
        _glamourerDesignWatcher = null;

        _resolvePapHook?.Dispose();
        _resolvePapHook = null;
        _resolveTmbHook?.Dispose();
        _resolveTmbHook = null;
        _createAnimControlHook?.Dispose();
        _createAnimControlHook = null;
        _updateAnimHook?.Dispose();
        _updateAnimHook = null;
        _finishAnimHook?.Dispose();
        _finishAnimHook = null;

        RestoreLiveRemappedBindings();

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
        _pendingTempModCleanupCollections.Clear();
        _appliedGlamourerByAddress.Clear();
        _lastCollectionIdByAddress.Clear();
        _lastDrawObjByAddress.Clear();
        _manualOverridesByAddress.Clear();
        _pendingCreatedActors.Clear();
        _compiledDesignCache.Clear();
        _lastRedrawTickByAddress.Clear();
        _suppressedActorAddresses.Clear();
        _activeCreatingMeta = null;
        _activeCreatingActorAddress = nint.Zero;
        _activeCreatingDrawObjPtr = nint.Zero;

        lock (_animSyncLock)
        {
            _convertedActorsByDrawObj.Clear();
            _listenerToActorPartial.Clear();
            _listenersByDrawObj.Clear();
            _papRouteCache.Clear();
            _tmbRouteCache.Clear();
            _sklbSnapshotCache.Clear();
            _targetSnapshotCache.Clear();
            _retargetNeededCache.Clear();
        }
    }
}
