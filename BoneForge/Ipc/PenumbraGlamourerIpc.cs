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
    private readonly Dictionary<string, SklbSkeletonSnapshot> _sklbSnapshotCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<nint, SklbSkeletonSnapshot> _targetSnapshotCache = [];
    private readonly Dictionary<(SklbSkeletonSnapshot Src, nint TgtPtr), bool> _retargetNeededCache = [];
    private readonly Dictionary<nint, nint> _papByBindingPtr = [];
    private readonly Dictionary<nint, (short[] OriginalIndices, nint AppliedSkeletonPtr)> _remappedBindings = [];
    private readonly Dictionary<nint, nint> _scratchCtrlToPap = [];
    private bool[] _scratchCrossDriven = [];
    private int[] _scratchMappedSrcIdx = [];
    private Quaternion[] _scratchSrcAnimLocal = [];
    private Quaternion[] _scratchSrcAnimModel = [];
    private byte[] _scratchSrcState = [];
    private Quaternion[] _scratchTgtSampledLocal = [];
    private Quaternion[] _scratchTgtAnimModel = [];
    private byte[] _scratchTgtState = [];

    private long _lastGlamourerScanTick;
    private bool _forceGlamourerScan;
    private bool _hooksSubscribed;

    public bool IsPenumbraAvailable { get; private set; }
    public string PenumbraVersionText { get; private set; } = "Unavailable";

    public bool IsGlamourerAvailable { get; private set; }
    public string GlamourerVersionText { get; private set; } = "Unavailable";
    public int DesignSyncRevision { get; private set; }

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
        TryEnsureCreateAnimControlHook();
        TryEnsureFinishAnimationHook();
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
                foreach (var swap in parentBoneDatapathSwaps)
                {
                    if (!swap.Enabled)
                        continue;

                    var raceCode = (swap.TargetRaceCode ?? string.Empty).Trim().ToLowerInvariant();
                    if (!string.IsNullOrWhiteSpace(raceCode))
                    {
                        var raceSkelCode = ResolveSkeletonBaseCode(raceCode);
                        var raceSklb = $"chara/human/{raceSkelCode}/skeleton/base/b0001/skl_{raceSkelCode}b0001.sklb";
                        var raceSkp = $"chara/human/{raceSkelCode}/skeleton/base/b0001/skp_{raceSkelCode}b0001.skp";
                        var resolvedRaceSklb = ResolvePenumbraPath(raceSklb, objectIndex);
                        var resolvedRaceSkp = ResolvePenumbraPath(raceSkp, objectIndex);
                        var finalRaceSklb = !string.IsNullOrWhiteSpace(resolvedRaceSklb) ? resolvedRaceSklb : raceSklb;
                        var finalRaceSkp = !string.IsNullOrWhiteSpace(resolvedRaceSkp) ? resolvedRaceSkp : raceSkp;

                        swaps[$"chara/human/{skelCode}/skeleton/base/b0001/skl_{skelCode}b0001.sklb"] = finalRaceSklb;
                        swaps[$"chara/human/{skelCode}/skeleton/base/b0001/skp_{skelCode}b0001.skp"] = finalRaceSkp;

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

                        var parentLower = (swap.ParentBoneName ?? string.Empty).Trim().ToLowerInvariant();
                        if (parentLower is "j_kao" or "j_ago" or "j_kubi" or "j_mimi_l" or "j_mimi_r")
                        {
                            var raceFaceSklb = $"chara/human/{raceSkelCode}/skeleton/face/f0001/skl_{raceSkelCode}f0001.sklb";
                            var raceFaceSkp = $"chara/human/{raceSkelCode}/skeleton/face/f0001/skp_{raceSkelCode}f0001.skp";
                            var raceHairSklb = $"chara/human/{raceSkelCode}/skeleton/hair/h0001/skl_{raceSkelCode}h0001.sklb";
                            var resFaceSklb = ResolvePenumbraPath(raceFaceSklb, objectIndex);
                            var resFaceSkp = ResolvePenumbraPath(raceFaceSkp, objectIndex);
                            var resHairSklb = ResolvePenumbraPath(raceHairSklb, objectIndex);

                            swaps[$"chara/human/{skelCode}/skeleton/face/f0001/skl_{skelCode}f0001.sklb"] =
                                !string.IsNullOrWhiteSpace(resFaceSklb) ? resFaceSklb : raceFaceSklb;
                            swaps[$"chara/human/{skelCode}/skeleton/face/f0001/skp_{skelCode}f0001.skp"] =
                                !string.IsNullOrWhiteSpace(resFaceSkp) ? resFaceSkp : raceFaceSkp;
                            swaps[$"chara/human/{skelCode}/skeleton/hair/h0001/skl_{skelCode}h0001.sklb"] =
                                !string.IsNullOrWhiteSpace(resHairSklb) ? resHairSklb : raceHairSklb;
                        }
                    }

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

            var collInfo = _penumbraGetCollectionForObject.InvokeFunc(objectIndex);
            var collId = collInfo.ObjectValid ? collInfo.EffectiveCollection.Id : Guid.Empty;
            var collName = collInfo.ObjectValid && !string.IsNullOrWhiteSpace(collInfo.EffectiveCollection.Name)
                ? collInfo.EffectiveCollection.Name
                : "Default";

            const int priority = 50;
            var modTag = $"BoneForge::HumanMode_{characterName}";

            if (_appliedTempMods.TryGetValue(characterName, out var prevMod))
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
                _appliedTempMods[characterName] = (modTag, collId, priority, swaps);
            }
            else
            {
                rc = _penumbraAddTempModAll.InvokeFunc(modTag, swaps, string.Empty, priority);
                _appliedTempMods[characterName] = (modTag, Guid.Empty, priority, swaps);
            }

            if (triggerRedraw)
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
        profile.ParentBoneDatapathSwaps.Any(IsSwapActive) ||
        (profile.InjectBodyModelAndBones && !string.IsNullOrWhiteSpace(profile.TargetHumanBaseCode));

    private static bool IsSwapActive(ParentBoneDatapathSwap swap) =>
        swap.Enabled &&
        (!string.IsNullOrWhiteSpace(swap.TargetRaceCode) ||
         (!string.IsNullOrWhiteSpace(swap.OriginalDataPath) && !string.IsNullOrWhiteSpace(swap.ReplacementDataPath)));

    private static string BuildProfileSignature(GlamourerNpcProfile profile)
    {
        var swapsSig = profile.ParentBoneDatapathSwaps is { Count: > 0 }
            ? string.Join(",", profile.ParentBoneDatapathSwaps.Where(s => s.Enabled).Select(s => $"{s.ParentBoneName}={s.TargetRaceCode}"))
            : string.Empty;
        return $"{profile.Id}:{profile.UpdatedAt.UtcTicks}:{profile.ApplyEquipment}:{profile.ApplyCustomization}:" +
               $"{profile.PreserveBonesAndAnimations}:{profile.CutsceneSafeMode}:{profile.ForceHumanModelIdForDemiHuman}:" +
               $"{profile.TargetHumanBaseCode}:{swapsSig}:{profile.CustomModFileOverrides?.Count ?? 0}:{profile.CustomSkinTexPath}:" +
               $"{profile.DesignData.GetHashCode(StringComparison.Ordinal)}";
    }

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
            var chara = (Character*)gameObjectPtr;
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

                    if (pending.NativeMeta is not null)
                    {
                        _convertedActorsByDrawObj[drawObjectPtr] = pending.NativeMeta;
                        _papRouteCache.Clear();
                        _tmbRouteCache.Clear();
                        SyncConvertedActorAnimationBindings(cb, pending.NativeMeta);
                    }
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
        GlamourerNpcProfile profile)
    {
        if (!profile.ApplyEquipment && !profile.ApplyCustomization &&
            !profile.ParentBoneDatapathSwaps.Any(s => s.Enabled) &&
            profile.CustomModFileOverrides.Count == 0 &&
            string.IsNullOrWhiteSpace(profile.CustomSkinTexPath))
        {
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

        var hasDatapathOrFileSwaps =
            profile.ParentBoneDatapathSwaps.Any(IsSwapActive) ||
            profile.CustomModFileOverrides.Count > 0 ||
            !string.IsNullOrWhiteSpace(profile.CustomSkinTexPath);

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
                    ApplyPenumbraHumanSkeletonSwap(
                        objectIndex,
                        actorName,
                        string.IsNullOrEmpty(nativeCode) ? profile.NativeAssetDataPath : nativeCode,
                        profile.NativeSkeletonPath,
                        profile.TargetHumanBaseCode,
                        extraModFiles: profile.CustomModFileOverrides,
                        parentBoneDatapathSwaps: profile.ParentBoneDatapathSwaps,
                        customSkinTexPath: profile.CustomSkinTexPath,
                        triggerRedraw: false);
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
        if (IsPenumbraAvailable && hasDatapathOrFileSwaps)
        {
            var (pOk, _, _) = ApplyPenumbraHumanSkeletonSwap(
                objectIndex,
                actorName,
                profile.NativeAssetDataPath,
                profile.NativeSkeletonPath,
                profile.TargetHumanBaseCode,
                extraModFiles: profile.CustomModFileOverrides,
                parentBoneDatapathSwaps: profile.ParentBoneDatapathSwaps,
                customSkinTexPath: profile.CustomSkinTexPath,
                triggerRedraw: false);
            anyApplied |= pOk;
        }

        if (!IsGlamourerAvailable)
            return anyApplied
                ? (true, $"Applied parent bone datapath swaps for '{profile.ProfileName}' onto '{actorName}'.")
                : (false, "Glamourer IPC unavailable.");

        try
        {
            var payload = BuildSafeDesignPayload(designObj, profile);
            ulong flags = 1ul;
            if (profile.ApplyEquipment) flags |= 2ul;
            if (profile.ApplyCustomization) flags |= 4ul;

            var ec = _glamourerApplyState.InvokeFunc(payload, objectIndex, 0u, flags);
            if (ec != 0 && !anyApplied)
                return (false, $"Glamourer ApplyState returned code {ec} for '{actorName}'.");

            if ((!profile.CutsceneSafeMode || hasDatapathOrFileSwaps) && IsPenumbraAvailable)
            {
                try
                {
                    if (state.ActorAddress != nint.Zero)
                        _lastRedrawTickByAddress[state.ActorAddress] = Environment.TickCount64;
                    _penumbraRedrawObject.InvokeAction(objectIndex, 0);
                }
                catch { /* ignore */ }
            }

            if (state.ActorAddress != nint.Zero && state.DrawObjPtr != nint.Zero)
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
            _convertedActorsByDrawObj.Remove(state.DrawObjPtr);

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
        ProcessConvertedActorAnimations();

        if (!IsGlamourerAvailable && !IsPenumbraAvailable)
            return;

        var now = Environment.TickCount64;
        if (!_forceGlamourerScan && now - _lastGlamourerScanTick < 350)
            return;

        _lastGlamourerScanTick = now;
        _forceGlamourerScan = false;

        if (config.GlamourerProfiles.Count == 0 && _manualOverridesByAddress.Count == 0)
            return;

        var activeProfiles = config.GlamourerProfiles
            .Where(p => p.AutoApply && HasAnyProfileEffect(p))
            .ToList();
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
            else if (IsGlamourerAvailable ||
                     matched.ParentBoneDatapathSwaps.Any(s => s.Enabled) ||
                     matched.CustomModFileOverrides.Count > 0 ||
                     !string.IsNullOrWhiteSpace(matched.CustomSkinTexPath))
            {
                if (_lastRedrawTickByAddress.TryGetValue(actorAddr, out var lastRedraw) && now - lastRedraw < 1500)
                    continue;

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
        if (charaBase == null || ret == null || pathBuffer == null || pathBufferSize <= 1)
            return ret;

        if (!_convertedActorsByDrawObj.TryGetValue((nint)charaBase, out var meta))
            return ret;

        try
        {
            var humanPath = Marshal.PtrToStringUTF8((nint)ret);
            if (string.IsNullOrWhiteSpace(humanPath))
                return ret;

            var animName = animationName != null ? (Marshal.PtrToStringUTF8((nint)animationName) ?? string.Empty) : string.Empty;
            var rewritten = ResolveBestAnimationPath(meta, humanPath, animName, isTmb: false);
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

        if (!_convertedActorsByDrawObj.TryGetValue((nint)charaBase, out var meta))
            return ret;

        try
        {
            var humanPath = Marshal.PtrToStringUTF8((nint)ret);
            if (string.IsNullOrWhiteSpace(humanPath))
                return ret;

            var tlName = timelineName != null ? (Marshal.PtrToStringUTF8((nint)timelineName) ?? string.Empty) : string.Empty;
            var rewritten = ResolveBestAnimationPath(meta, humanPath, tlName, isTmb: true);
            if (!string.IsNullOrEmpty(rewritten))
                WritePathBuffer(pathBuffer, pathBufferSize, rewritten);
        }
        catch
        {
            // Fall back safely to humanPath
        }

        return ret;
    }

    private string? ResolveBestAnimationPath(ConvertedActorMeta meta, string humanPath, string animName, bool isTmb)
    {
        if (!humanPath.StartsWith("chara/human/", StringComparison.OrdinalIgnoreCase))
            return null;

        // Keep facial animations on Human face skeleton so blinking/lip-sync stay aligned
        if (humanPath.Contains("/animation/f", StringComparison.OrdinalIgnoreCase) ||
            humanPath.EndsWith("/face.pap", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var cache = isTmb ? _tmbRouteCache : _papRouteCache;
        var cacheKey = $"{meta.ObjectIndex}|{meta.NativeCode}|{humanPath}";
        if (cache.TryGetValue(cacheKey, out var cached))
            return cached;

        var nativePrimary = HumanPrefixRegex.Replace(humanPath, $"chara/{meta.NativeFolder}/{meta.NativeCode}/");
        string? nativeFallback = null;
        if (!isTmb)
        {
            var slotReplaced = AnimSlotRegex.Replace(nativePrimary, "/animation/a0001/");
            if (!string.Equals(slotReplaced, nativePrimary, StringComparison.OrdinalIgnoreCase))
                nativeFallback = slotReplaced;
        }

        var isHumanSocial = IsHumanSocialAnimation(humanPath, animName);
        string? chosen = null;

        if (isHumanSocial)
        {
            if (IsPathModdedInPenumbra(nativePrimary, meta.ObjectIndex) &&
                !IsPathModdedInPenumbra(humanPath, meta.ObjectIndex))
            {
                chosen = nativePrimary;
            }
            // Otherwise keep humanPath so all human emotes, poses, dances, and modded custom animations work
        }
        else
        {
            if (IsPathModdedInPenumbra(nativePrimary, meta.ObjectIndex))
                chosen = nativePrimary;
            else if (nativeFallback is not null && IsPathModdedInPenumbra(nativeFallback, meta.ObjectIndex))
                chosen = nativeFallback;
            else if (_dataManager.FileExists(nativePrimary))
                chosen = nativePrimary;
            else if (nativeFallback is not null && _dataManager.FileExists(nativeFallback))
                chosen = nativeFallback;
            // Otherwise keep humanPath so human-only animations/emotes/mods play seamlessly
        }

        if (cache.Count > 1024)
            cache.Clear();
        cache[cacheKey] = chosen;
        return chosen;
    }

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

    private unsafe void CreateAnimationControlDetour(
        AnimationController* controller,
        hkaAnimationBinding* animationBinding,
        byte startEasedIn,
        short maxCycles)
    {
        PartialAnimationPackResourceHandle* pap = null;
        if (controller != null && animationBinding != null)
        {
            pap = controller->PapResourceHandle;
            if (pap != null)
            {
                if (_papByBindingPtr.Count > 2048)
                    _papByBindingPtr.Clear();
                _papByBindingPtr[(nint)animationBinding] = (nint)pap;
            }
        }

        _createAnimControlHook!.Original(controller, animationBinding, startEasedIn, maxCycles);

        try
        {
            if (_convertedActorsByDrawObj.Count == 0 || controller == null || animationBinding == null)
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

            var matched = FindConvertedActorForController(controller, pap, animationBinding);
            if (matched is { TargetCbPtr: not 0 } m)
            {
                var targetCb = (CharacterBase*)m.TargetCbPtr;
                if (targetCb->Skeleton != null && m.PartialIndex >= 0 && m.PartialIndex < targetCb->Skeleton->PartialSkeletonCount)
                {
                    var partial = &targetCb->Skeleton->PartialSkeletons[m.PartialIndex];
                    var pose = partial->GetHavokPose(0);
                    if (pose != null && pose->Skeleton != null)
                    {
                        TryRemapBindingForActor(animationBinding, pap, pose->Skeleton, m.Meta);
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
        var origSkelName = binding->OriginalSkeletonName.String ?? string.Empty;
        var listeners = controller != null ? controller->Listeners : ReadOnlySpan<FFXIVClientStructs.Interop.Pointer<IAnimationControllerListener>>.Empty;

        foreach (var obj in _objectTable)
        {
            if (obj is null || obj.Address == nint.Zero)
                continue;

            var chara = (Character*)obj.Address;
            var drawObj = chara->GameObject.DrawObject;
            if (drawObj == null || drawObj->GetObjectType() != ObjectType.CharacterBase)
                continue;

            if (!_convertedActorsByDrawObj.TryGetValue((nint)drawObj, out var meta))
                continue;

            var cb = (CharacterBase*)drawObj;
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
                    _convertedActorsByDrawObj.Remove(key);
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

        var partialCount = cb->Skeleton->PartialSkeletonCount;
        for (var p = 0; p < partialCount; p++)
        {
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

                    if (ctrl->Mapper != null)
                    {
                        RestoreBindingIfRemapped(binding);
                        continue;
                    }

                    PartialAnimationPackResourceHandle* pap = null;
                    if (_scratchCtrlToPap.TryGetValue((nint)ctrl, out var ctrlPapPtr) && ctrlPapPtr != nint.Zero)
                        pap = (PartialAnimationPackResourceHandle*)ctrlPapPtr;
                    else if (_papByBindingPtr.TryGetValue((nint)binding, out var papPtr) && papPtr != nint.Zero)
                        pap = (PartialAnimationPackResourceHandle*)papPtr;

                    TryRemapBindingForActor(binding, pap, targetSkel, meta);
                    ZeroUnmappedTrackWeights(ctrl, binding);
                }
            }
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
                StabilizeConvertedBodyPose(skel, meta);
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

                var snap = ResolveSourceSkeletonSnapshot(pap, binding, meta);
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

    private unsafe void RetargetCrossSkeletonRotations(
        hkaPose* pose,
        hkaSkeleton* targetSkel,
        SklbSkeletonSnapshot tgtSnap,
        SklbSkeletonSnapshot srcSnap,
        int boneCount,
        float crossWeight)
    {
        var srcCount = srcSnap.BoneNames.Length;
        if (srcCount <= 0 || boneCount <= 0)
            return;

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

        for (var b = 0; b < boneCount; b++)
        {
            var r = pose->LocalPose[b].Rotation;
            var q = new Quaternion(r.X, r.Y, r.Z, r.W);
            q = q.LengthSquared() < 0.0001f ? Quaternion.Identity : Quaternion.Normalize(q);
            _scratchTgtSampledLocal[b] = q;

            if (_scratchCrossDriven[b] &&
                !string.IsNullOrEmpty(tgtSnap.BoneNames[b]) &&
                srcSnap.IndexByName.TryGetValue(tgtSnap.BoneNames[b], out var srcIdx))
            {
                _scratchMappedSrcIdx[b] = srcIdx;
                _scratchSrcAnimLocal[srcIdx] = q;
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
            _scratchSrcState[s] = 1;

            var p = srcSnap.ParentIndices[s];
            var q = p >= 0 && p < srcCount && p != s
                ? Quaternion.Normalize(EvalSrcModel(p) * _scratchSrcAnimLocal[s])
                : _scratchSrcAnimLocal[s];

            _scratchSrcAnimModel[s] = q;
            _scratchSrcState[s] = 2;
            return q;
        }

        Quaternion EvalTgtModel(int b)
        {
            if (_scratchTgtState[b] == 2) return _scratchTgtAnimModel[b];
            if (_scratchTgtState[b] == 1) return _scratchTgtSampledLocal[b];
            _scratchTgtState[b] = 1;

            var p = tgtSnap.ParentIndices[b];
            var hasParent = p >= 0 && p < boneCount && p != b;
            var parentModel = hasParent ? EvalTgtModel(p) : Quaternion.Identity;

            var srcIdx = _scratchMappedSrcIdx[b];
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

    private unsafe bool HasConflictingUnconvertedActorUsingPap(
        nint papPtr,
        uint nativeModelCharaId,
        nint targetSkeletonPtr)
    {
        if (papPtr == nint.Zero)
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
            if (cb->Skeleton == null || cb->Skeleton->PartialSkeletonCount <= 0)
                continue;

            var pose = cb->Skeleton->PartialSkeletons[0].GetHavokPose(0);
            if (pose == null || (nint)pose->Skeleton == targetSkeletonPtr)
                continue;

            if (CharacterBaseReferencesPap(cb, (PartialAnimationPackResourceHandle*)papPtr))
                return true;

            var mc1 = chara->ModelContainer.ModelCharaId > 0 ? (uint)chara->ModelContainer.ModelCharaId : 0u;
            var mc2 = chara->ModelContainer.ModelCharaId_2 >= 0 ? (uint)chara->ModelContainer.ModelCharaId_2 : 0u;
            if (nativeModelCharaId > 0 && (mc1 == nativeModelCharaId || mc2 == nativeModelCharaId))
                return true;
        }

        return false;
    }

    private unsafe void TryRemapBindingForActor(
        hkaAnimationBinding* binding,
        PartialAnimationPackResourceHandle* pap,
        hkaSkeleton* targetSkeleton,
        ConvertedActorMeta meta)
    {
        if (binding == null || targetSkeleton == null || targetSkeleton->Bones.Length == 0)
            return;

        var bindingPtr = (nint)binding;
        var targetSkelPtr = (nint)targetSkeleton;

        if (_remappedBindings.TryGetValue(bindingPtr, out var existing))
        {
            if (existing.AppliedSkeletonPtr == targetSkelPtr)
                return;

            RestoreBindingIfRemapped(binding);
        }

        if (pap != null && HasConflictingUnconvertedActorUsingPap((nint)pap, meta.NativeModelCharaId, targetSkelPtr))
            return;

        var sourceSnap = ResolveSourceSkeletonSnapshot(pap, binding, meta);
        if (sourceSnap is null || sourceSnap.BoneNames.Length == 0)
            return;

        var sourceBoneNames = sourceSnap.BoneNames;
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
                if (!string.IsNullOrEmpty(srcName) && targetIndexByName.TryGetValue(srcName, out var targetIdx))
                    mapped = targetIdx;
            }

            mappedIndices[t] = mapped;
            if (mapped != origIdx)
                anyDiff = true;
        }

        if (!anyDiff)
            return;

        if (_remappedBindings.Count > 2048)
            _remappedBindings.Clear();

        _remappedBindings[bindingPtr] = (origCopy, targetSkelPtr);
        for (var t = 0; t < trackCount; t++)
            tracks[t] = mappedIndices[t];
    }

    private unsafe SklbSkeletonSnapshot? ResolveSourceSkeletonSnapshot(
        PartialAnimationPackResourceHandle* pap,
        hkaAnimationBinding* binding,
        ConvertedActorMeta? meta)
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
                       ?? InferSklbPathFromOriginalSkeletonName(origSkelName);

        if (string.IsNullOrEmpty(sklbPath) && meta is not null)
        {
            var isNativeOrCut = !string.IsNullOrEmpty(papPath) &&
                (papPath.StartsWith("cut/", StringComparison.OrdinalIgnoreCase) ||
                 papPath.StartsWith("event/", StringComparison.OrdinalIgnoreCase) ||
                 papPath.Contains($"/{meta.NativeCode}/", StringComparison.OrdinalIgnoreCase));
            var mentionsHumanCode = !string.IsNullOrEmpty(origSkelName) &&
                SklbRootCodeRegex.Match(origSkelName) is { Success: true } rm &&
                rm.Value.StartsWith("c", StringComparison.OrdinalIgnoreCase);

            if (isNativeOrCut && !mentionsHumanCode)
                sklbPath = $"chara/{meta.NativeFolder}/{meta.NativeCode}/skeleton/base/b0001/skl_{meta.NativeCode}b0001.sklb";
        }

        return string.IsNullOrEmpty(sklbPath) ? null : GetSklbSnapshot(sklbPath);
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
            CacheSklbSnapshot(sklbPath, result);

        return result;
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
        _sklbSnapshotCache.Clear();
        _targetSnapshotCache.Clear();
        _retargetNeededCache.Clear();
        _papByBindingPtr.Clear();
    }
}
