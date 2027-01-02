using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using BoneForge.Externals;
using BoneForge.GameData;
using BoneForge.Models;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using Lumina.Excel.Sheets;
using Newtonsoft.Json.Linq;
using CSGameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("BoneForge.Runtime")]

namespace BoneForge.Api;

/// <summary>
/// Live IPC integration with Penumbra (v5/v6) and Glamourer (v2).
/// Supports human Glamourer State IPC and exposes Penumbra CharacterBase IPC hooks
/// for PenumbraAnimationRuntime so Glamourer designs inject cleanly onto non-human / Demi-Human NPCs.
/// </summary>
public sealed partial class PenumbraGlamourerIpc : IDisposable, IPenumbraPathResolver
{
    private const int BoneForgeTempModSettingKey = 0x4246474D; // 'BFGM'

    internal sealed class DecodedModEntry
    {
        public string Name = string.Empty;
        public string Directory = string.Empty;
        public bool ForceInherit;
        public bool Enabled = true;
        public int Priority;
        public IReadOnlyDictionary<string, IReadOnlyList<string>> Settings =
            new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
    }

    internal sealed class CompiledGlamourerOverride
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

    public sealed record AppliedTempModSnapshot(
        string Tag,
        Guid CollectionId,
        int Priority,
        Dictionary<string, string> Swaps);

    private readonly Configuration _config;
    private readonly IDataManager _dataManager;
    private readonly IObjectTable _objectTable;
    private readonly IPluginLog _log;
    private readonly string _pluginConfigsDir;

    // Penumbra IPC v5/v6 subscribers
    private readonly ICallGateSubscriber<(int, int)> _penumbraApiVersion;
    private readonly ICallGateSubscriber<bool> _penumbraGetEnabledState;
    private readonly ICallGateSubscriber<int, int, object> _penumbraRedrawObject;
    private readonly ICallGateSubscriber<int, (bool ObjectValid, bool IndividualSet, (Guid Id, string Name) EffectiveCollection)> _penumbraGetCollectionForObject;
    private readonly ICallGateSubscriber<nint, (nint GameObject, (Guid Id, string Name) Collection)> _penumbraGetDrawObjectInfo;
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
    private readonly ICallGateSubscriber<int, string> _penumbraGetMetaManipulations;

    // Glamourer IPC v2 subscribers
    private readonly ICallGateSubscriber<(int, int)> _glamourerApiVersion;
    private readonly ICallGateSubscriber<int, uint, (int, JObject?)> _glamourerGetState;
    private readonly ICallGateSubscriber<int, uint, (int, string?)> _glamourerGetStateBase64;
    private readonly ICallGateSubscriber<object, int, uint, ulong, int> _glamourerApplyState;
    private readonly ICallGateSubscriber<int, uint, ulong, int> _glamourerRevertState;

    internal readonly record struct ActorSlotIdentity(uint EntityId, uint BaseId, string Name)
    {
        public bool Matches(in ActorSlotIdentity other)
        {
            if (EntityId != other.EntityId)
                return false;
            if (EntityId != 0 && EntityId != 0xE0000000u)
                return true;
            if (BaseId != other.BaseId)
                return false;
            if (!string.IsNullOrEmpty(Name) && !string.IsNullOrEmpty(other.Name))
                return string.Equals(Name, other.Name, StringComparison.OrdinalIgnoreCase);
            return true;
        }
    }

    private sealed record AppliedTempModEntry(
        string Tag,
        Guid CollectionId,
        int Priority,
        Dictionary<string, string> Swaps,
        nint OwnerActorAddress,
        ActorSlotIdentity OwnerIdentity,
        bool FromCutscene,
        long LastSeenActiveTick);

    private sealed record AppliedTempModSettingsMeta(
        nint OwnerActorAddress,
        ActorSlotIdentity OwnerIdentity,
        bool FromCutscene,
        long LastSeenActiveTick);

    private readonly Dictionary<string, AppliedTempModEntry> _appliedTempMods = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<nint, (nint DrawObjPtr, string Signature, ActorSlotIdentity Identity)> _appliedGlamourerByAddress = [];
    private readonly Dictionary<nint, (GlamourerNpcProfile Profile, CompiledGlamourerOverride Compiled, ActorSlotIdentity Identity)> _manualOverridesByAddress = [];
    private readonly Dictionary<string, CompiledGlamourerOverride> _compiledDesignCache = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, string> _appliedTempModSettingsSigByCollection = [];
    private readonly Dictionary<Guid, AppliedTempModSettingsMeta> _appliedTempModSettingsMetaByCollection = [];
    private readonly Dictionary<nint, long> _lastRedrawTickByAddress = [];
    private readonly Dictionary<nint, ActorSlotIdentity> _suppressedActorAddresses = [];

    private long _lastDesignSyncCheckTick;
    private bool _forceGlamourerScan;
    private volatile bool _designFilesChangedPending;
    private FileSystemWatcher? _glamourDesignsWatcher;
    private readonly Dictionary<string, long> _designFileLastWriteTicks = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _designFileByIdentifier = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _pendingSyncRedrawProfileIds = new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, (long CheckTickMs, long FileTicks, float[] ScaleTable)> _humanCmpCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<Guid, (long FetchTickMs, Dictionary<(byte Tribe, byte Attr), float> RspOverrides)> _penumbraRspCache = [];

    internal Dictionary<nint, (nint DrawObjPtr, string Signature, ActorSlotIdentity Identity)> AppliedGlamourerByAddress => _appliedGlamourerByAddress;
    internal Dictionary<nint, (GlamourerNpcProfile Profile, CompiledGlamourerOverride Compiled, ActorSlotIdentity Identity)> ManualOverridesByAddress => _manualOverridesByAddress;
    internal Dictionary<nint, ActorSlotIdentity> SuppressedActorAddresses => _suppressedActorAddresses;
    internal Dictionary<nint, long> LastRedrawTickByAddress => _lastRedrawTickByAddress;
    internal HashSet<string> PendingSyncRedrawProfileIds => _pendingSyncRedrawProfileIds;
    internal bool ForceGlamourerScan
    {
        get => _forceGlamourerScan;
        set => _forceGlamourerScan = value;
    }

    internal event System.Action? AvailabilityRefreshed;
    internal event System.Action? GlamourerProfileCacheInvalidated;
    internal Func<nint, int, GlamourerNpcProfile, uint, bool>? SyncRuntimeActorOnDesignApplied;
    internal System.Action<nint>? RevertRuntimeActor;
    internal Func<IReadOnlyList<(int ObjectIndex, nint ActorAddress, nint DrawObjPtr)>>? GetRuntimeAfflictedActors;
    internal System.Action? RestoreRuntimeBindings;
    public Func<nint, bool>? IsActorDrawBusy;

    public bool IsPenumbraAvailable { get; private set; }
    public bool IsPenumbraModEngineEnabled { get; private set; }
    public string PenumbraVersionText { get; private set; } = "Unavailable";

    public bool IsGlamourerAvailable { get; private set; }
    public string GlamourerVersionText { get; private set; } = "Unavailable";
    public int DesignSyncRevision { get; private set; }
    public int ActiveTempModCount => _appliedTempMods.Count + _appliedTempModSettingsSigByCollection.Count;
    internal bool HasActiveCutsceneTempMods =>
        _appliedTempMods.Values.Any(v => v.FromCutscene) ||
        _appliedTempModSettingsMetaByCollection.Values.Any(v => v.FromCutscene);
    internal bool HasAnyTempModsOrSettings => _appliedTempMods.Count > 0 || _appliedTempModSettingsSigByCollection.Count > 0;

    public PenumbraGlamourerIpc(
        IDalamudPluginInterface pluginInterface,
        Configuration config,
        IDataManager dataManager,
        IObjectTable objectTable,
        IPluginLog log)
    {
        _config = config;
        _dataManager = dataManager;
        _objectTable = objectTable;
        _log = log;
        _pluginConfigsDir = pluginInterface.ConfigDirectory.Parent?.FullName ?? string.Empty;

        _penumbraApiVersion = pluginInterface.GetIpcSubscriber<(int, int)>("Penumbra.ApiVersion.V5");
        _penumbraGetEnabledState = pluginInterface.GetIpcSubscriber<bool>("Penumbra.GetEnabledState");
        _penumbraRedrawObject = pluginInterface.GetIpcSubscriber<int, int, object>("Penumbra.RedrawObject.V5");
        _penumbraGetCollectionForObject = pluginInterface.GetIpcSubscriber<int, (bool, bool, (Guid, string))>("Penumbra.GetCollectionForObject.V5");
        _penumbraGetDrawObjectInfo = pluginInterface.GetIpcSubscriber<nint, (nint, (Guid, string))>("Penumbra.GetDrawObjectInfo.V5");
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
        _penumbraGetMetaManipulations = pluginInterface.GetIpcSubscriber<int, string>("Penumbra.GetMetaManipulations.V5");

        _glamourerApiVersion = pluginInterface.GetIpcSubscriber<(int, int)>("Glamourer.ApiVersion.V2");
        _glamourerGetState = pluginInterface.GetIpcSubscriber<int, uint, (int, JObject?)>("Glamourer.GetState");
        _glamourerGetStateBase64 = pluginInterface.GetIpcSubscriber<int, uint, (int, string?)>("Glamourer.GetStateBase64");
        _glamourerApplyState = pluginInterface.GetIpcSubscriber<object, int, uint, ulong, int>("Glamourer.ApplyState");
        _glamourerRevertState = pluginInterface.GetIpcSubscriber<int, uint, ulong, int>("Glamourer.RevertState");

        TryEnsureGlamourDesignsWatcher();
        RefreshAvailability();
    }

    internal bool TrySubscribeCharacterBaseHooks(
        Action<nint, Guid, nint, nint, nint> onCreating,
        Action<nint, Guid, nint> onCreated)
    {
        try
        {
            _penumbraCreatingCharacterBase.Subscribe(onCreating);
            _penumbraCreatedCharacterBase.Subscribe(onCreated);
            return true;
        }
        catch (Exception ex)
        {
            _log.Debug($"Penumbra CharacterBase IPC subscription deferred: {ex.Message}");
            return false;
        }
    }

    internal void UnsubscribeCharacterBaseHooks(
        Action<nint, Guid, nint, nint, nint> onCreating,
        Action<nint, Guid, nint> onCreated)
    {
        try
        {
            _penumbraCreatingCharacterBase.Unsubscribe(onCreating);
            _penumbraCreatedCharacterBase.Unsubscribe(onCreated);
        }
        catch
        {
            // Ignore IPC teardown errors
        }
    }

    public int GetCutsceneParentIndex(int objectIndex)
    {
        if (!IsPenumbraAvailable || objectIndex < 200)
            return -1;
        try { return _penumbraGetCutsceneParentIndex.InvokeFunc(objectIndex); }
        catch { return -1; }
    }

    internal bool IsPathModdedInPenumbra(string gamePath, int objectIndex = -1)
    {
        var resolved = ResolvePenumbraPath(gamePath, objectIndex);
        return !string.IsNullOrWhiteSpace(resolved) &&
               !string.Equals(resolved, gamePath, StringComparison.OrdinalIgnoreCase);
    }

    internal unsafe (string Name, uint ModelChara1, uint ModelChara2) ExtractActorIdentity(Character* chara)
    {
        if (chara == null)
            return (string.Empty, 0u, 0u);

        var csObj = (CSGameObject*)chara;
        var isChara = csObj->IsCharacter();
        var mc1 = isChara && chara->ModelContainer.ModelCharaId > 0 ? (uint)chara->ModelContainer.ModelCharaId : 0u;
        var mc2 = isChara && chara->ModelContainer.ModelCharaId_2 >= 0 ? (uint)chara->ModelContainer.ModelCharaId_2 : 0u;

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
            var rawSpan = csObj->Name;
            var nullIdx = rawSpan.IndexOf((byte)0);
            var slice = nullIdx >= 0 ? rawSpan[..nullIdx] : rawSpan;
            if (slice.Length > 0)
                actorName = Encoding.UTF8.GetString(slice);
        }

        var objIdx = csObj->ObjectIndex;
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
                        if (parentObj.Address != nint.Zero && ((CSGameObject*)parentObj.Address)->IsCharacter())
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

    internal unsafe ActorSlotIdentity ExtractSlotIdentity(Character* chara)
    {
        if (chara == null)
            return default;

        var csObj = (CSGameObject*)chara;
        var (actorName, _, _) = ExtractActorIdentity(chara);
        return new ActorSlotIdentity(csObj->EntityId, csObj->BaseId, actorName);
    }

    internal bool IsActorSuppressed(nint actorAddress, in ActorSlotIdentity identity)
    {
        if (actorAddress == nint.Zero || !_suppressedActorAddresses.TryGetValue(actorAddress, out var stored))
            return false;

        if (stored.Matches(identity))
            return true;

        _suppressedActorAddresses.Remove(actorAddress);
        return false;
    }

    internal bool TryGetManualOverride(
        nint actorAddress,
        in ActorSlotIdentity identity,
        out (GlamourerNpcProfile Profile, CompiledGlamourerOverride Compiled) manual)
    {
        manual = default;
        if (actorAddress == nint.Zero || !_manualOverridesByAddress.TryGetValue(actorAddress, out var stored))
            return false;

        if (!stored.Identity.Matches(identity))
        {
            _manualOverridesByAddress.Remove(actorAddress);
            return false;
        }

        manual = (stored.Profile, stored.Compiled);
        return true;
    }

    internal bool TryGetAppliedGlamourer(
        nint actorAddress,
        in ActorSlotIdentity identity,
        out (nint DrawObjPtr, string Signature) applied)
    {
        applied = default;
        if (actorAddress == nint.Zero || !_appliedGlamourerByAddress.TryGetValue(actorAddress, out var stored))
            return false;

        if (!stored.Identity.Matches(identity))
        {
            _appliedGlamourerByAddress.Remove(actorAddress);
            return false;
        }

        applied = (stored.DrawObjPtr, stored.Signature);
        return true;
    }

    internal void OnDrawObjectDestroyed(nint drawObjPtr)
    {
        if (drawObjPtr == nint.Zero)
            return;

        foreach (var kv in _appliedGlamourerByAddress.Where(p => p.Value.DrawObjPtr == drawObjPtr).Select(p => p.Key).ToList())
            _appliedGlamourerByAddress.Remove(kv);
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

    public bool TryGetPenumbraRacialHeightScale(
        int objectIndex,
        byte tribe,
        byte sex,
        byte heightByte,
        out float scale)
    {
        scale = 1.0f;
        if (tribe < 1 || tribe > 16 || sex > 1)
            return false;

        var cmpTable = GetHumanCmpScaleTable(objectIndex);
        if (cmpTable is null)
            return false;

        var baseIdx = (tribe - 1) * 4;
        var minAttr = sex == 0 ? (byte)0 : (byte)4; // MaleMinSize=0, FemaleMinSize=4
        var maxAttr = sex == 0 ? (byte)1 : (byte)5; // MaleMaxSize=1, FemaleMaxSize=5

        var minSize = cmpTable[baseIdx + (sex == 0 ? 0 : 2)];
        var maxSize = cmpTable[baseIdx + (sex == 0 ? 1 : 3)];

        var rsp = GetPenumbraRspOverrides(objectIndex);
        if (rsp is not null)
        {
            if (rsp.TryGetValue((tribe, minAttr), out var modMin))
                minSize = modMin;
            if (rsp.TryGetValue((tribe, maxAttr), out var modMax))
                maxSize = modMax;
        }

        if (!float.IsFinite(minSize) || !float.IsFinite(maxSize) || minSize <= 0.001f || maxSize <= 0.001f)
            return false;

        // Extended heights (0..255, e.g. Glamourer/mods setting 255) scale linearly beyond 100 without clamping.
        var computed = minSize + (maxSize - minSize) * (heightByte / 100.0f);
        if (!float.IsFinite(computed) || computed <= 0.01f || computed > 512f)
            return false;

        scale = computed;
        return true;
    }

    private float[]? GetHumanCmpScaleTable(int objectIndex)
    {
        const string gameCmpPath = "chara/xls/charamake/human.cmp";
        var resolvedPath = IsPenumbraAvailable && IsPenumbraModEngineEnabled
            ? ResolvePenumbraPath(gameCmpPath, objectIndex)
            : gameCmpPath;

        if (string.IsNullOrWhiteSpace(resolvedPath))
            resolvedPath = gameCmpPath;

        var now = Environment.TickCount64;
        var isDiskFile = Path.IsPathRooted(resolvedPath);

        if (_humanCmpCache.TryGetValue(resolvedPath, out var cached) && now - cached.CheckTickMs < 1000)
            return cached.ScaleTable;

        byte[]? rawBytes = null;
        long fileTicks = 0;

        if (isDiskFile)
        {
            try
            {
                if (File.Exists(resolvedPath))
                {
                    fileTicks = File.GetLastWriteTimeUtc(resolvedPath).Ticks;
                    if (cached.ScaleTable is not null && cached.FileTicks == fileTicks)
                    {
                        _humanCmpCache[resolvedPath] = (now, fileTicks, cached.ScaleTable);
                        return cached.ScaleTable;
                    }

                    rawBytes = File.ReadAllBytes(resolvedPath);
                }
            }
            catch
            {
                // Fall back to base Lumina human.cmp if disk read fails
            }
        }

        if (rawBytes is null)
        {
            var luminaPath = isDiskFile ? gameCmpPath : resolvedPath;
            var file = _dataManager.GetFile(luminaPath) ?? _dataManager.GetFile(gameCmpPath);
            rawBytes = file?.Data;
        }

        if (rawBytes is null || rawBytes.Length < 0x34800 + 8 * 10 * 56)
            return cached.ScaleTable;

        var table = new float[16 * 4];
        const int scaleBaseOffset = 0x34800;
        for (var t = 0; t < 16; t++)
        {
            var entryOffset = scaleBaseOffset + (t >> 1) * 560 + (t & 1) * 56;
            if (entryOffset + 24 > rawBytes.Length)
                break;

            var span = rawBytes.AsSpan(entryOffset, 24);
            table[t * 4 + 0] = BinaryPrimitives.ReadSingleLittleEndian(span[0..4]);   // MaleMinSize
            table[t * 4 + 1] = BinaryPrimitives.ReadSingleLittleEndian(span[4..8]);   // MaleMaxSize
            table[t * 4 + 2] = BinaryPrimitives.ReadSingleLittleEndian(span[16..20]); // FemaleMinSize
            table[t * 4 + 3] = BinaryPrimitives.ReadSingleLittleEndian(span[20..24]); // FemaleMaxSize
        }

        if (_humanCmpCache.Count > 32)
            _humanCmpCache.Clear();
        _humanCmpCache[resolvedPath] = (now, fileTicks, table);
        return table;
    }

    private Dictionary<(byte Tribe, byte Attr), float>? GetPenumbraRspOverrides(int objectIndex)
    {
        if (!IsPenumbraAvailable || !IsPenumbraModEngineEnabled || objectIndex < 0)
            return null;

        var (collId, _) = ResolveEffectiveCollection(objectIndex);
        var now = Environment.TickCount64;
        if (_penumbraRspCache.TryGetValue(collId, out var cached) && now - cached.FetchTickMs < 300)
            return cached.RspOverrides;

        var overrides = new Dictionary<(byte Tribe, byte Attr), float>();
        try
        {
            var b64 = _penumbraGetMetaManipulations.InvokeFunc(objectIndex);
            if (!string.IsNullOrWhiteSpace(b64))
                ParsePenumbraRspManipulations(b64, overrides);
        }
        catch
        {
            // Ignore Penumbra GetMetaManipulations IPC failures
        }

        if (_penumbraRspCache.Count > 64)
            _penumbraRspCache.Clear();
        _penumbraRspCache[collId] = (now, overrides);
        return overrides;
    }

    private static void ParsePenumbraRspManipulations(
        string base64Gzip,
        Dictionary<(byte Tribe, byte Attr), float> output)
    {
        byte[] compressed;
        try
        {
            compressed = Convert.FromBase64String(base64Gzip);
        }
        catch
        {
            return;
        }

        using var msIn = new MemoryStream(compressed);
        using var gzip = new GZipStream(msIn, CompressionMode.Decompress);
        using var msOut = new MemoryStream();
        gzip.CopyTo(msOut);

        var buf = msOut.GetBuffer();
        var len = (int)msOut.Length;
        if (len <= 1)
            return;

        var version = buf[0];
        var payload = buf.AsSpan(1, len - 1);

        if (version == 0 || buf[0] == (byte)'[' || buf[0] == (byte)'{')
        {
            var jsonSpan = version == 0 ? payload : buf.AsSpan(0, len);
            var jsonText = Encoding.UTF8.GetString(jsonSpan);
            var arr = JArray.Parse(jsonText);
            foreach (var item in arr)
            {
                var typeStr = item["Type"]?.ToString();
                if (!string.Equals(typeStr, "Rsp", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(typeStr, "5", StringComparison.Ordinal))
                {
                    continue;
                }

                if (item["Manipulation"] is not JObject manip)
                    continue;

                if (!TryParseSubRaceToken(manip["SubRace"], out var tribe) ||
                    !TryParseRspAttrToken(manip["Attribute"], out var attr))
                {
                    continue;
                }

                var val = manip["Entry"]?.Value<float>() ?? 0f;
                if (float.IsFinite(val) && val is >= 0.01f and <= 512f)
                    output[(tribe, attr)] = val;
            }
        }
    }

    private static bool TryParseSubRaceToken(JToken? tok, out byte tribe)
    {
        tribe = 0;
        if (tok is null)
            return false;

        if (tok.Type == JTokenType.Integer)
        {
            var iv = tok.Value<int>();
            if (iv is >= 1 and <= 16)
            {
                tribe = (byte)iv;
                return true;
            }
            return false;
        }

        tribe = (tok.ToString().Trim()) switch
        {
            "Midlander" or "1" => 1,
            "Highlander" or "2" => 2,
            "Wildwood" or "3" => 3,
            "Duskwight" or "4" => 4,
            "Plainsfolk" or "5" => 5,
            "Dunesfolk" or "6" => 6,
            "SeekerOfTheSun" or "Seeker of the Sun" or "7" => 7,
            "KeeperOfTheMoon" or "Keeper of the Moon" or "8" => 8,
            "Seawolf" or "9" => 9,
            "Hellsguard" or "10" => 10,
            "Raen" or "11" => 11,
            "Xaela" or "12" => 12,
            "Helion" or "Helions" or "13" => 13,
            "Lost" or "The Lost" or "14" => 14,
            "Rava" or "15" => 15,
            "Veena" or "16" => 16,
            _ => 0,
        };
        return tribe is >= 1 and <= 16;
    }

    private static bool TryParseRspAttrToken(JToken? tok, out byte attr)
    {
        attr = 255;
        if (tok is null)
            return false;

        if (tok.Type == JTokenType.Integer)
        {
            var iv = tok.Value<int>();
            if (iv is 0 or 1 or 4 or 5)
            {
                attr = (byte)iv;
                return true;
            }
            return false;
        }

        attr = (tok.ToString().Trim()) switch
        {
            "MaleMinSize" or "0" => 0,
            "MaleMaxSize" or "1" => 1,
            "FemaleMinSize" or "4" => 4,
            "FemaleMaxSize" or "5" => 5,
            _ => 255,
        };
        return attr is 0 or 1 or 4 or 5;
    }

    public void RefreshAvailability()
    {
        AvailabilityRefreshed?.Invoke();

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

    public (Guid Id, string Name) ResolveEffectiveCollection(int objectIndex, nint drawObjPtr = 0, Guid overrideCollectionId = default)
    {
        var (id, name, _) = ResolveEffectiveCollectionWithIndividuality(objectIndex, drawObjPtr, overrideCollectionId);
        return (id, name);
    }

    public unsafe (Guid Id, string Name, bool IsIndividual) ResolveEffectiveCollectionWithIndividuality(
        int objectIndex,
        nint drawObjPtr = 0,
        Guid overrideCollectionId = default)
    {
        if (!IsPenumbraAvailable)
            return (Guid.Empty, "Default", false);

        var objectValidAndIndividual = false;
        Guid objectCollId = Guid.Empty;
        string objectCollName = string.Empty;

        try
        {
            if (objectIndex >= 0)
            {
                var info = _penumbraGetCollectionForObject.InvokeFunc(objectIndex);
                objectCollId = info.EffectiveCollection.Id;
                objectCollName = info.EffectiveCollection.Name ?? string.Empty;
                objectValidAndIndividual = info.IndividualSet;

                if (!objectValidAndIndividual && objectIndex >= 200)
                {
                    var parentIdx = GetCutsceneParentIndex(objectIndex);
                    if (parentIdx >= 0)
                    {
                        var parentInfo = _penumbraGetCollectionForObject.InvokeFunc(parentIdx);
                        if (parentInfo.EffectiveCollection.Id == objectCollId && parentInfo.IndividualSet)
                            objectValidAndIndividual = true;
                    }
                }
            }
        }
        catch
        {
            // Fall through
        }

        if (overrideCollectionId != Guid.Empty)
        {
            var colls = GetPenumbraCollectionsViaIpc();
            var ovrName = colls.TryGetValue(overrideCollectionId, out var foundName) && !string.IsNullOrWhiteSpace(foundName)
                ? foundName
                : (objectCollId == overrideCollectionId && !string.IsNullOrWhiteSpace(objectCollName) ? objectCollName : "Default");
            var isIndiv = objectCollId == overrideCollectionId && objectValidAndIndividual;
            return (overrideCollectionId, ovrName, isIndiv);
        }

        try
        {
            if (drawObjPtr == nint.Zero && objectIndex >= 0 && objectIndex < _objectTable.Length)
            {
                var obj = _objectTable[objectIndex];
                if (obj is not null && obj.Address != nint.Zero)
                {
                    var csObj = (CSGameObject*)obj.Address;
                    if (csObj != null && csObj->DrawObject != null)
                        drawObjPtr = (nint)csObj->DrawObject;
                }
            }

            if (drawObjPtr != nint.Zero)
            {
                var (_, drawColl) = _penumbraGetDrawObjectInfo.InvokeFunc(drawObjPtr);
                if (drawColl.Id != Guid.Empty)
                {
                    var isIndiv = objectCollId == drawColl.Id && objectValidAndIndividual;
                    return (drawColl.Id, drawColl.Name, isIndiv);
                }
            }
        }
        catch
        {
            // Fall through to object / collection-by-type lookup
        }

        if (objectCollId != Guid.Empty)
            return (objectCollId, objectCollName, objectValidAndIndividual);

        foreach (var collType in new byte[] { 0xE2, 0xE0, 0x00 })
        {
            try
            {
                var col = _penumbraGetCollectionByType.InvokeFunc(collType);
                if (col is { Id: var id, Name: var name } && id != Guid.Empty)
                    return (id, name, false);
            }
            catch
            {
                // Try next
            }
        }

        return (Guid.Empty, "Default", false);
    }

    public (Guid Id, string Name) GetActiveCollectionForDiagnostics(int objectIndex = 0)
    {
        RefreshAvailability();
        return ResolveEffectiveCollection(objectIndex);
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
        _appliedTempModSettingsMetaByCollection.Clear();
        InvalidateGlamourerProfileCache();
        return cleared;
    }

    internal int PruneCutsceneAndStaleTempMods(
        bool isCutsceneActive,
        HashSet<string>? activeTempModTagsThisScan = null,
        HashSet<Guid>? activeSettingsCollectionsThisScan = null)
    {
        if (!IsPenumbraAvailable && _appliedTempMods.Count == 0 && _appliedTempModSettingsSigByCollection.Count == 0)
            return 0;

        var removed = 0;
        var now = Environment.TickCount64;

        // Build fast lookup of live object addresses & identities
        var liveOwners = new Dictionary<nint, (int ObjectIndex, ActorSlotIdentity Identity)>();
        foreach (var obj in _objectTable)
        {
            if (obj is null || obj.Address == nint.Zero)
                continue;
            unsafe
            {
                var id = ExtractSlotIdentity((Character*)obj.Address);
                liveOwners[obj.Address] = (obj.ObjectIndex, id);
            }
        }

        if (_appliedTempMods.Count > 0)
        {
            foreach (var key in _appliedTempMods.Keys.ToList())
            {
                var entry = _appliedTempMods[key];
                var ownerLive = entry.OwnerActorAddress != nint.Zero &&
                                liveOwners.TryGetValue(entry.OwnerActorAddress, out var liveInfo) &&
                                liveInfo.Identity.Matches(entry.OwnerIdentity);

                if (ownerLive)
                {
                    if (activeTempModTagsThisScan is null || activeTempModTagsThisScan.Contains(key))
                    {
                        var isStillCutsceneSlot = liveOwners[entry.OwnerActorAddress].ObjectIndex >= 200;
                        _appliedTempMods[key] = entry with
                        {
                            FromCutscene = entry.FromCutscene && (isCutsceneActive || isStillCutsceneSlot),
                            LastSeenActiveTick = now,
                        };
                        continue;
                    }
                }

                // Prune immediately on cutscene exit if this came from a cutscene actor and isn't matched by any live actor,
                // or if this owner is gone and not in activeTempModTagsThisScan.
                var cutsceneFinishedForEntry = entry.FromCutscene && !isCutsceneActive && !ownerLive;
                var inactiveInFullScan = activeTempModTagsThisScan is not null && !activeTempModTagsThisScan.Contains(key);
                var timedOutMissingOwner = entry.OwnerActorAddress != nint.Zero && !ownerLive && now - entry.LastSeenActiveTick > 1000;

                if (cutsceneFinishedForEntry || (inactiveInFullScan && (!ownerLive || now - entry.LastSeenActiveTick > 600)) || timedOutMissingOwner)
                {
                    if (_appliedTempMods.Remove(key) && IsPenumbraAvailable)
                    {
                        try
                        {
                            if (entry.CollectionId != Guid.Empty)
                                _penumbraRemoveTempMod.InvokeFunc(entry.Tag, entry.CollectionId, entry.Priority);
                            else
                                _penumbraRemoveTempModAll.InvokeFunc(entry.Tag, entry.Priority);
                            removed++;
                        }
                        catch { /* ignore */ }
                    }
                }
            }
        }

        if (_appliedTempModSettingsSigByCollection.Count > 0)
        {
            foreach (var collId in _appliedTempModSettingsSigByCollection.Keys.ToList())
            {
                _appliedTempModSettingsMetaByCollection.TryGetValue(collId, out var meta);
                var ownerLive = meta is not null &&
                                meta.OwnerActorAddress != nint.Zero &&
                                liveOwners.TryGetValue(meta.OwnerActorAddress, out var liveInfo) &&
                                liveInfo.Identity.Matches(meta.OwnerIdentity);

                if (activeSettingsCollectionsThisScan is not null && activeSettingsCollectionsThisScan.Contains(collId))
                {
                    if (meta is not null)
                        _appliedTempModSettingsMetaByCollection[collId] = meta with { LastSeenActiveTick = now };
                    continue;
                }

                var cutsceneFinished = meta is { FromCutscene: true } && !isCutsceneActive && !ownerLive;
                var inactiveInFullScan = activeSettingsCollectionsThisScan is not null && !activeSettingsCollectionsThisScan.Contains(collId);
                var timedOutOwner = meta is not null && meta.OwnerActorAddress != nint.Zero && !ownerLive && now - meta.LastSeenActiveTick > 1000;

                if (cutsceneFinished || inactiveInFullScan || timedOutOwner)
                {
                    if (_appliedTempModSettingsSigByCollection.Remove(collId) && IsPenumbraAvailable)
                    {
                        try
                        {
                            _penumbraRemoveAllTempModSettings.InvokeFunc(collId, BoneForgeTempModSettingKey);
                            removed++;
                        }
                        catch { /* ignore */ }
                    }
                    _appliedTempModSettingsMetaByCollection.Remove(collId);
                }
            }
        }

        // Prune vanished cutscene/despawned entries from actor tracking dictionaries
        foreach (var addr in _appliedGlamourerByAddress.Keys.ToList())
        {
            if (!liveOwners.TryGetValue(addr, out var liveInfo) || !liveInfo.Identity.Matches(_appliedGlamourerByAddress[addr].Identity))
                _appliedGlamourerByAddress.Remove(addr);
        }

        foreach (var addr in _manualOverridesByAddress.Keys.ToList())
        {
            if (!liveOwners.TryGetValue(addr, out var liveInfo) || !liveInfo.Identity.Matches(_manualOverridesByAddress[addr].Identity))
                _manualOverridesByAddress.Remove(addr);
        }

        foreach (var addr in _suppressedActorAddresses.Keys.ToList())
        {
            if (!liveOwners.TryGetValue(addr, out var liveInfo) || !liveInfo.Identity.Matches(_suppressedActorAddresses[addr]))
                _suppressedActorAddresses.Remove(addr);
        }

        return removed;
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

    public unsafe void TriggerSafeObjectRedraw(int objectIndex, nint actorAddress = 0)
    {
        try
        {
            var liveObj = objectIndex >= 0 && objectIndex < _objectTable.Length ? _objectTable[objectIndex] : null;
            var addr = actorAddress != nint.Zero ? actorAddress : (liveObj?.Address ?? nint.Zero);
            if (addr == nint.Zero || objectIndex < 0)
                return;

            // Validate the slot still points to the expected live actor
            if (liveObj is not null && liveObj.Address != nint.Zero && liveObj.Address != addr)
                return;

            var csObj = (CSGameObject*)addr;
            if (csObj == null || csObj->DrawObject == null || !csObj->IsCharacter())
                return;

            if (IsActorDrawBusy?.Invoke(addr) == true)
                return;

            var now = Environment.TickCount64;
            if (_lastRedrawTickByAddress.TryGetValue(addr, out var lastTick) && now - lastTick < 300)
                return;

            var isCutsceneSlot = objectIndex >= 200;
            var forceDirectDrawToggle = false;
            if (IsPenumbraAvailable)
            {
                try
                {
                    var info = _penumbraGetCollectionForObject.InvokeFunc(objectIndex);
                    forceDirectDrawToggle = !info.ObjectValid;
                }
                catch
                {
                    // Ignore IPC check failure
                }
            }

            if (forceDirectDrawToggle)
            {
                // Never run synchronous DisableDraw/EnableDraw on cutscene slots; Penumbra RedrawObject handles queueing safely.
                if (!isCutsceneSlot)
                {
                    _lastRedrawTickByAddress[addr] = now;
                    csObj->DisableDraw();
                    csObj->EnableDraw();
                }
                else if (IsPenumbraAvailable)
                {
                    _lastRedrawTickByAddress[addr] = now;
                    _penumbraRedrawObject.InvokeAction(objectIndex, 0);
                }
                return;
            }

            if (IsPenumbraAvailable)
            {
                _lastRedrawTickByAddress[addr] = now;
                _penumbraRedrawObject.InvokeAction(objectIndex, 0);
            }
        }
        catch
        {
            // Ignore redraw failures
        }
    }

    public bool RedrawObjectViaPenumbra(int objectIndex)
    {
        if (!IsPenumbraAvailable || objectIndex < 0)
            return false;
        TriggerSafeObjectRedraw(objectIndex);
        return true;
    }

    public void Dispose()
    {
        if (_glamourDesignsWatcher is not null)
        {
            _glamourDesignsWatcher.EnableRaisingEvents = false;
            _glamourDesignsWatcher.Dispose();
            _glamourDesignsWatcher = null;
        }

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
                }
                catch { /* ignore */ }
            }

            foreach (var collId in _appliedTempModSettingsSigByCollection.Keys.ToList())
            {
                try { _penumbraRemoveAllTempModSettings.InvokeFunc(collId, BoneForgeTempModSettingKey); } catch { /* ignore */ }
            }
        }

        _appliedTempMods.Clear();
        _appliedTempModSettingsSigByCollection.Clear();
        _appliedTempModSettingsMetaByCollection.Clear();
        _appliedGlamourerByAddress.Clear();
        _manualOverridesByAddress.Clear();
        _compiledDesignCache.Clear();
        _lastRedrawTickByAddress.Clear();
        _suppressedActorAddresses.Clear();
        _humanCmpCache.Clear();
        _penumbraRspCache.Clear();
    }
}
