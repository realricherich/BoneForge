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

    private readonly Dictionary<string, (string Tag, Guid CollectionId, int Priority, Dictionary<string, string> Swaps)> _appliedTempMods = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<nint, (nint DrawObjPtr, string Signature, ActorSlotIdentity Identity)> _appliedGlamourerByAddress = [];
    private readonly Dictionary<nint, (GlamourerNpcProfile Profile, CompiledGlamourerOverride Compiled, ActorSlotIdentity Identity)> _manualOverridesByAddress = [];
    private readonly Dictionary<string, CompiledGlamourerOverride> _compiledDesignCache = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, string> _appliedTempModSettingsSigByCollection = [];
    private readonly Dictionary<nint, long> _lastRedrawTickByAddress = [];
    private readonly Dictionary<nint, ActorSlotIdentity> _suppressedActorAddresses = [];

    private long _lastDesignSyncCheckTick;
    private bool _forceGlamourerScan;
    private volatile bool _designFilesChangedPending;
    private FileSystemWatcher? _glamourDesignsWatcher;
    private readonly Dictionary<string, long> _designFileLastWriteTicks = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _designFileByIdentifier = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _pendingSyncRedrawProfileIds = new(StringComparer.OrdinalIgnoreCase);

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

    public unsafe (Guid Id, string Name) ResolveEffectiveCollection(int objectIndex, nint drawObjPtr = 0, Guid overrideCollectionId = default)
    {
        if (!IsPenumbraAvailable)
            return (Guid.Empty, "Default");

        if (overrideCollectionId != Guid.Empty)
        {
            var colls = GetPenumbraCollectionsViaIpc();
            var ovrName = colls.TryGetValue(overrideCollectionId, out var foundName) && !string.IsNullOrWhiteSpace(foundName)
                ? foundName
                : "Default";
            return (overrideCollectionId, ovrName);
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
                    return drawColl;
            }
        }
        catch
        {
            // Fall through to object / collection-by-type lookup
        }

        try
        {
            if (objectIndex >= 0)
            {
                // Even when Penumbra marks an actor ObjectValid == false (e.g. untargetables / special NPCs),
                // EffectiveCollection still carries the active collection GUID.
                var info = _penumbraGetCollectionForObject.InvokeFunc(objectIndex);
                if (info.EffectiveCollection.Id != Guid.Empty)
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
            foreach (var collId in _appliedTempModSettingsSigByCollection.Keys.ToList())
            {
                try { _penumbraRemoveAllTempModSettings.InvokeFunc(collId, BoneForgeTempModSettingKey); } catch { /* ignore */ }
            }
        }

        _appliedTempModSettingsSigByCollection.Clear();
        _appliedGlamourerByAddress.Clear();
        _manualOverridesByAddress.Clear();
        _compiledDesignCache.Clear();
        _lastRedrawTickByAddress.Clear();
        _suppressedActorAddresses.Clear();
    }
}
