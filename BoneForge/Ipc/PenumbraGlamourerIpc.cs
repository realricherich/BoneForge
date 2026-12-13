using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using BoneForge.Models;
using BoneForge.Services;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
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

    private readonly Configuration _config;
    private readonly IDataManager _dataManager;
    private readonly IObjectTable _objectTable;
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

    // Glamourer IPC v2 subscribers
    private readonly ICallGateSubscriber<(int, int)> _glamourerApiVersion;
    private readonly ICallGateSubscriber<int, uint, (int, JObject?)> _glamourerGetState;
    private readonly ICallGateSubscriber<int, uint, (int, string?)> _glamourerGetStateBase64;
    private readonly ICallGateSubscriber<object, int, uint, ulong, int> _glamourerApplyState;
    private readonly ICallGateSubscriber<int, uint, ulong, int> _glamourerRevertState;

    private readonly Dictionary<string, (string Tag, Guid CollectionId, int Priority)> _appliedTempMods = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<nint, (nint DrawObjPtr, string Signature)> _appliedGlamourerByAddress = [];
    private readonly Dictionary<nint, (GlamourerNpcProfile Profile, CompiledGlamourerOverride Compiled)> _manualOverridesByAddress = [];
    private readonly Dictionary<nint, (nint ActorAddress, CompiledGlamourerOverride Compiled)> _pendingCreatedActors = [];
    private readonly Dictionary<string, CompiledGlamourerOverride> _compiledDesignCache = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, string> _appliedTempModSettingsSigByCollection = [];
    private readonly Dictionary<nint, long> _lastRedrawTickByAddress = [];
    private readonly HashSet<nint> _suppressedActorAddresses = [];

    private long _lastGlamourerScanTick;
    private bool _forceGlamourerScan;
    private bool _boneInjectorDirtyRequested;
    private bool _hooksSubscribed;

    public bool IsPenumbraAvailable { get; private set; }
    public string PenumbraVersionText { get; private set; } = "Unavailable";

    public bool IsGlamourerAvailable { get; private set; }
    public string GlamourerVersionText { get; private set; } = "Unavailable";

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

        _glamourerApiVersion = pluginInterface.GetIpcSubscriber<(int, int)>("Glamourer.ApiVersion.V2");
        _glamourerGetState = pluginInterface.GetIpcSubscriber<int, uint, (int, JObject?)>("Glamourer.GetState");
        _glamourerGetStateBase64 = pluginInterface.GetIpcSubscriber<int, uint, (int, string?)>("Glamourer.GetStateBase64");
        _glamourerApplyState = pluginInterface.GetIpcSubscriber<object, int, uint, ulong, int>("Glamourer.ApplyState");
        _glamourerRevertState = pluginInterface.GetIpcSubscriber<int, uint, ulong, int>("Glamourer.RevertState");

        TrySubscribePenumbraHooks();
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

    public (bool Success, string CollectionName, string Message) ApplyPenumbraHumanSkeletonSwap(
        int objectIndex,
        string characterName,
        string demiCodeOrAsset,
        string skeletonPath,
        string humanBaseCode = "c0201",
        IReadOnlyDictionary<string, string>? extraModFiles = null)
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

            int rc;
            if (collId != Guid.Empty)
            {
                rc = _penumbraAddTempMod.InvokeFunc(modTag, collId, swaps, string.Empty, priority);
                _appliedTempMods[characterName] = (modTag, collId, priority);
            }
            else
            {
                rc = _penumbraAddTempModAll.InvokeFunc(modTag, swaps, string.Empty, priority);
                _appliedTempMods[characterName] = (modTag, Guid.Empty, priority);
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
        if (string.IsNullOrWhiteSpace(actorName) && objIdx >= 200 && IsPenumbraAvailable)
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
        out string actorName)
    {
        var actorAddr = (nint)chara;
        var (resolvedName, mc1, mc2) = ExtractActorIdentity(chara);
        actorName = resolvedName;

        if (_suppressedActorAddresses.Contains(actorAddr))
            return null;

        if (_manualOverridesByAddress.TryGetValue(actorAddr, out var manual))
            return manual.Compiled;

        for (var i = 0; i < _config.GlamourerProfiles.Count; i++)
        {
            var p = _config.GlamourerProfiles[i];
            if (!p.AutoApply || string.IsNullOrWhiteSpace(p.DesignData))
                continue;

            if (MatchesGlamourerProfile(p, resolvedName, mc1, mc2, incomingModelId))
                return GetOrCompileProfile(p);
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
            var mc1 = chara->ModelContainer.ModelCharaId > 0 ? (uint)chara->ModelContainer.ModelCharaId : 0u;
            var mc2 = chara->ModelContainer.ModelCharaId_2 >= 0 ? (uint)chara->ModelContainer.ModelCharaId_2 : 0u;
            var isNativeNonHuman = incomingModelId != 0 || mc1 != 0 || mc2 != 0;

            var compiled = FindActiveOverrideForCharacter(chara, incomingModelId, out var actorName);
            if (compiled is null)
                return;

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

            _pendingCreatedActors[gameObjectPtr] = (gameObjectPtr, compiled);
            _log.Debug($"BoneForge transformed CreatingCharacterBase for '{actorName}' (Model {incomingModelId} -> {compiled.TargetModelId}).");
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
                }

                _appliedGlamourerByAddress[pending.ActorAddress] = (drawObjectPtr, c.Signature);
            }

            _boneInjectorDirtyRequested = true;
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
        if (!profile.ApplyEquipment && !profile.ApplyCustomization)
            return (false, "Enable Apply Equipment or Apply Customization on the profile.");

        if (!TryDecodeGlamourerDesign(profile.DesignData, out var designObj, out var parseStatus) || designObj is null)
            return (false, parseStatus);

        var compiled = GetOrCompileProfile(profile);
        if (compiled is null)
            return (false, "Failed to compile Glamourer design override.");

        var state = InspectLiveActorState(objectIndex);
        if (state.ActorAddress != nint.Zero)
            _suppressedActorAddresses.Remove(state.ActorAddress);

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

                _penumbraRedrawObject.InvokeAction(objectIndex, 0);
                _boneInjectorDirtyRequested = true;
                return (true, $"Injected Glamourer design '{profile.ProfileName}' onto non-human '{actorName}' (ModelChara #{state.EffectiveModelCharaId} -> Human).");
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
            var payload = BuildSafeDesignPayload(designObj, profile);
            ulong flags = 1ul;
            if (profile.ApplyEquipment) flags |= 2ul;
            if (profile.ApplyCustomization) flags |= 4ul;

            var ec = _glamourerApplyState.InvokeFunc(payload, objectIndex, 0u, flags);
            if (ec != 0)
                return (false, $"Glamourer ApplyState returned code {ec} for '{actorName}'.");

            if (!profile.CutsceneSafeMode && IsPenumbraAvailable)
            {
                try { _penumbraRedrawObject.InvokeAction(objectIndex, 0); } catch { /* ignore */ }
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

    public unsafe bool ProcessAutoGlamourerProfiles(IObjectTable objectTable, Configuration config)
    {
        var injectedAny = _boneInjectorDirtyRequested;
        _boneInjectorDirtyRequested = false;

        if (!IsGlamourerAvailable && !IsPenumbraAvailable)
            return injectedAny;

        var now = Environment.TickCount64;
        if (!_forceGlamourerScan && now - _lastGlamourerScanTick < 350)
            return injectedAny;

        _lastGlamourerScanTick = now;
        _forceGlamourerScan = false;

        if (config.GlamourerProfiles.Count == 0 && _manualOverridesByAddress.Count == 0)
            return injectedAny;

        var activeProfiles = config.GlamourerProfiles
            .Where(p => p.AutoApply && !string.IsNullOrWhiteSpace(p.DesignData))
            .ToList();
        if (activeProfiles.Count == 0 && _manualOverridesByAddress.Count == 0)
            return injectedAny;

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
                {
                    _lastRedrawTickByAddress[actorAddr] = now;
                    injectedAny = true;
                }
            }
            else if (IsGlamourerAvailable)
            {
                var (ok, _) = ApplyGlamourerDesignToNpc(obj.ObjectIndex, actorName, matched);
                if (ok)
                {
                    _appliedGlamourerByAddress[actorAddr] = (drawPtr, signature);
                    injectedAny = true;
                }
            }
        }

        return injectedAny;
    }

    public void Dispose()
    {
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
        _compiledDesignCache.Clear();
        _lastRedrawTickByAddress.Clear();
        _suppressedActorAddresses.Clear();
    }
}
