using System.IO.Compression;
using System.Text;
using BoneForge.Models;
using BoneForge.Services;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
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
/// Live IPC integration with Penumbra (v5/v6) and Glamourer (v2) so Demi-Human -> Human swaps
/// (e.g. Meteion, Gaia, Ryne, Feo Ul, Ananta, Namazu) make Penumbra recognize and mod the target
/// as a normal playable Human rather than a monster/demi-human, keeping all active human body mods.
/// </summary>
public sealed class PenumbraGlamourerIpc : IDisposable
{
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

    // Glamourer IPC v2 subscribers
    private readonly ICallGateSubscriber<(int, int)> _glamourerApiVersion;
    private readonly ICallGateSubscriber<int, uint, (int, JObject?)> _glamourerGetState;
    private readonly ICallGateSubscriber<int, uint, (int, string?)> _glamourerGetStateBase64;
    private readonly ICallGateSubscriber<object, int, uint, ulong, int> _glamourerApplyState;
    private readonly ICallGateSubscriber<int, uint, ulong, int> _glamourerRevertState;

    private readonly Dictionary<string, (string Tag, Guid CollectionId, int Priority)> _appliedTempMods = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<uint, (nint DrawObjPtr, string Signature)> _appliedGlamourerByEntity = [];
    private long _lastGlamourerScanTick;
    private bool _forceGlamourerScan;

    public bool IsPenumbraAvailable { get; private set; }
    public string PenumbraVersionText { get; private set; } = "Unavailable";

    public bool IsGlamourerAvailable { get; private set; }
    public string GlamourerVersionText { get; private set; } = "Unavailable";

    public PenumbraGlamourerIpc(IDalamudPluginInterface pluginInterface, IPluginLog log)
    {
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

        _glamourerApiVersion = pluginInterface.GetIpcSubscriber<(int, int)>("Glamourer.ApiVersion.V2");
        _glamourerGetState = pluginInterface.GetIpcSubscriber<int, uint, (int, JObject?)>("Glamourer.GetState");
        _glamourerGetStateBase64 = pluginInterface.GetIpcSubscriber<int, uint, (int, string?)>("Glamourer.GetStateBase64");
        _glamourerApplyState = pluginInterface.GetIpcSubscriber<object, int, uint, ulong, int>("Glamourer.ApplyState");
        _glamourerRevertState = pluginInterface.GetIpcSubscriber<int, uint, ulong, int>("Glamourer.RevertState");

        RefreshAvailability();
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

            // Resolve through Penumbra first so if Bibo+/YAS/IVCS2 already overrides human sklb, we map onto it!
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

            // Also redirect human smallclothes/base lookups & demi-human base skeleton cleanly inside the actor's active collection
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

            // Ensure human body skin (b0001) & smallclothes (e0000) resolve cleanly through Penumbra mods for the target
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

            // Inspect the actor's ACTUAL effective Penumbra collection so all user body mods stay active!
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
        if (!IsGlamourerAvailable)
            return (false, "Glamourer IPC unavailable.");

        try
        {
            var (raceByte, clanByte) = ResolveRaceClanBytes(humanRace);
            byte genderByte = string.Equals(gender, "Male", StringComparison.OrdinalIgnoreCase) ? (byte)0 : (byte)1;
            byte bodyTypeByte = humanBaseCode.EndsWith("04", StringComparison.OrdinalIgnoreCase) ? (byte)4 : (byte)1;

            JObject? stateObj = null;
            try
            {
                var (getRc, liveState) = _glamourerGetState.InvokeFunc(objectIndex, 0u);
                if (getRc == 0 && liveState is not null)
                    stateObj = (JObject)liveState.DeepClone();
            }
            catch
            {
                // Build a clean human customization state if GetState was unavailable
            }

            stateObj ??= new JObject
            {
                ["FileVersion"] = 1,
                ["Name"] = $"BoneForge::{subjectName}",
            };

            if (stateObj["Customize"] is not JObject customize)
            {
                customize = new JObject();
                stateObj["Customize"] = customize;
            }

            // ModelId = 0 tells both FFXIV and Penumbra this actor is a normal playable Human (not a Monster/Demi-Human!)
            customize["ModelId"] = 0u;
            customize["Race"] = new JObject { ["Value"] = raceByte, ["Apply"] = true };
            customize["Clan"] = new JObject { ["Value"] = clanByte, ["Apply"] = true };
            customize["Gender"] = new JObject { ["Value"] = genderByte, ["Apply"] = true };
            customize["BodyType"] = new JObject { ["Value"] = bodyTypeByte, ["Apply"] = true };

            // ApplyFlag.Once (1) | ApplyFlag.Customization (4) = 5ul
            var ec = _glamourerApplyState.InvokeFunc(stateObj, objectIndex, 0u, 5ul);
            return ec == 0
                ? (true, $"Applied Human form ({humanBaseCode} {humanRace} {gender}, ModelId = 0) via Glamourer IPC.")
                : (false, $"Glamourer IPC returned error code {ec}.");
        }
        catch (Exception ex)
        {
            _log.Warning($"Glamourer IPC apply failed: {ex.Message}");
            return (false, $"Glamourer IPC call failed: {ex.Message}");
        }
    }

    public (bool Success, string Message) ApplyGlamourerHumanRaceSwap(
        int objectIndex,
        DemihumanEntry entry,
        string humanRace = "Midlander",
        string gender = "Female")
        => ApplyGlamourerHumanRaceSwap(objectIndex, entry.Name, humanRace, gender);

    /// <summary>
    /// Ensures both Penumbra (skeleton/base/body-mod paths in actor's effective collection) and Glamourer (ModelId=0 human race)
    /// recognize the target demi-human as a normal playable Human so human Body Mods &amp; skin textures apply cleanly in-game.
    /// </summary>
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

        if (IsGlamourerAvailable)
        {
            try
            {
                // ApplyFlag.Equipment (2) | ApplyFlag.Customization (4) = 6ul
                var ec = _glamourerRevertState.InvokeFunc(objectIndex, 0u, 6ul);
                if (ec == 0)
                {
                    anyOk = true;
                    messages.Add("Reverted Glamourer state");
                }
            }
            catch (Exception ex)
            {
                messages.Add($"Glamourer revert error: {ex.Message}");
            }
        }

        if (IsPenumbraAvailable)
        {
            try { _penumbraRedrawObject.InvokeAction(objectIndex, 0); } catch { /* ignore */ }
        }

        return (anyOk, messages.Count > 0 ? string.Join("; ", messages) + "." : "Nothing to revert.");
    }

    private static string ResolveSkeletonBaseCode(string humanBaseCode)
    {
        // Only c0104/c0204 have dedicated child skeletons on disk; other child bases (e.g. Elezen/Miqo'te/Au Ra Child)
        // pair Glamourer BodyType = 4 with c0204/c0104 child skeleton parity or adult race skeleton cleanly.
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
        return (1, 1); // Hyur Midlander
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
        _appliedGlamourerByEntity.Clear();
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

    private static JObject BuildSafeDesignPayload(JObject source, GlamourerNpcProfile profile)
    {
        var clone = (JObject)source.DeepClone();

        if (profile.PreserveBonesAndAnimations)
        {
            // Keep skeletal/Customize+ bones, animations, and cutscene lip-sync/emotes intact
            clone.Remove("Parameters");
        }

        if (profile.ForceHumanModelIdForDemiHuman && clone["Customize"] is JObject cust)
        {
            // ModelId = 0 lets Glamourer apply equipment & customization onto Demi-Humans omitted from Glamourer's NPC UI
            cust["ModelId"] = 0u;
        }

        return clone;
    }

    public (bool Success, string Message) ApplyGlamourerDesignToNpc(
        int objectIndex,
        string actorName,
        GlamourerNpcProfile profile)
    {
        if (!IsGlamourerAvailable)
            return (false, "Glamourer IPC unavailable.");

        if (!profile.ApplyEquipment && !profile.ApplyCustomization)
            return (false, "Enable Apply Equipment or Apply Customization on the profile.");

        if (!TryDecodeGlamourerDesign(profile.DesignData, out var designObj, out var parseStatus) || designObj is null)
            return (false, parseStatus);

        try
        {
            var payload = BuildSafeDesignPayload(designObj, profile);
            // ApplyFlag.Once (1) | Optional Equipment (2) | Optional Customization (4)
            ulong flags = 1ul;
            if (profile.ApplyEquipment) flags |= 2ul;
            if (profile.ApplyCustomization) flags |= 4ul;

            var ec = _glamourerApplyState.InvokeFunc(payload, objectIndex, 0u, flags);
            if (ec != 0)
                return (false, $"Glamourer ApplyState returned code {ec} for '{actorName}'.");

            // In CutsceneSafeMode, do NOT invoke Penumbra redraw so running animations, emotes, and cutscenes never reset
            if (!profile.CutsceneSafeMode && IsPenumbraAvailable)
            {
                try { _penumbraRedrawObject.InvokeAction(objectIndex, 0); } catch { /* ignore */ }
            }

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
        if (!IsGlamourerAvailable)
            return (false, "Glamourer IPC unavailable.");

        try
        {
            var ec = _glamourerRevertState.InvokeFunc(objectIndex, 0u, 6ul);
            if (!cutsceneSafeMode && IsPenumbraAvailable)
            {
                try { _penumbraRedrawObject.InvokeAction(objectIndex, 0); } catch { /* ignore */ }
            }
            return ec == 0
                ? (true, "Reverted target NPC's Glamourer design cleanly.")
                : (false, $"Glamourer RevertState returned code {ec}.");
        }
        catch (Exception ex)
        {
            return (false, $"Glamourer revert failed: {ex.Message}");
        }
    }

    public unsafe bool ProcessAutoGlamourerProfiles(IObjectTable objectTable, Configuration config)
    {
        if (!IsGlamourerAvailable || config.GlamourerProfiles.Count == 0)
            return false;

        var now = Environment.TickCount64;
        if (!_forceGlamourerScan && now - _lastGlamourerScanTick < 350)
            return false;

        _lastGlamourerScanTick = now;
        _forceGlamourerScan = false;

        var activeProfiles = config.GlamourerProfiles
            .Where(p => p.AutoApply && !string.IsNullOrWhiteSpace(p.DesignData))
            .ToList();
        if (activeProfiles.Count == 0)
            return false;

        var injectedAny = false;

        if (_appliedGlamourerByEntity.Count > 512)
            _appliedGlamourerByEntity.Clear();

        foreach (var obj in objectTable)
        {
            if (obj is null || obj.Address == nint.Zero)
                continue;

            var actorName = obj.Name.TextValue;
            if (string.IsNullOrWhiteSpace(actorName))
                continue;

            var chara = (Character*)obj.Address;
            var drawPtr = (nint)chara->GameObject.DrawObject;
            if (drawPtr == nint.Zero)
                continue;

            var modelId = chara->ModelContainer.ModelCharaId > 0
                ? (uint)chara->ModelContainer.ModelCharaId
                : 0u;

            GlamourerNpcProfile? matched = null;
            for (var i = 0; i < activeProfiles.Count; i++)
            {
                var p = activeProfiles[i];
                var idMatch = p.ModelId > 0 && p.ModelId == modelId;
                var nameMatch = !string.IsNullOrWhiteSpace(p.ActorNamePattern) &&
                                actorName.Contains(p.ActorNamePattern, StringComparison.OrdinalIgnoreCase);
                if (idMatch || nameMatch)
                {
                    matched = p;
                    break;
                }
            }

            if (matched is null)
                continue;

            var signature =
                $"{matched.Id}:{matched.UpdatedAt.UtcTicks}:{matched.ApplyEquipment}:{matched.ApplyCustomization}:" +
                $"{matched.PreserveBonesAndAnimations}:{matched.CutsceneSafeMode}:{matched.ForceHumanModelIdForDemiHuman}";

            if (_appliedGlamourerByEntity.TryGetValue(obj.EntityId, out var prev) &&
                prev.DrawObjPtr == drawPtr &&
                prev.Signature == signature)
            {
                continue;
            }

            var (ok, _) = ApplyGlamourerDesignToNpc(obj.ObjectIndex, actorName, matched);
            if (ok)
            {
                _appliedGlamourerByEntity[obj.EntityId] = (drawPtr, signature);
                injectedAny = true;
            }
        }

        return injectedAny;
    }

    public void Dispose()
    {
        _appliedGlamourerByEntity.Clear();
    }
}
