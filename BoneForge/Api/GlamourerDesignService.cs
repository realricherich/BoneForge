using System.Text;
using BoneForge.Externals;
using BoneForge.Models;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using Lumina.Excel.Sheets;
using Newtonsoft.Json.Linq;

namespace BoneForge.Api;

public sealed partial class PenumbraGlamourerIpc
{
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

    internal static string ResolveHumanBaseCodeFromCustomize(byte[]? cust)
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
        _forceGlamourerScan = true;
        GlamourerProfileCacheInvalidated?.Invoke();
    }

    public (bool Valid, string Status) ValidateGlamourerDesign(string rawInput)
        => TryDecodeGlamourerDesign(rawInput, out _, out var status)
            ? (true, status)
            : (false, status);

    public static bool TryDecodeGlamourerDesign(string rawInput, out JObject? designObj, out string status)
        => GlamourerDesignCodec.TryDecodeGlamourerDesign(rawInput, out designObj, out status);

    public static bool HasAnyProfileEffect(GlamourerNpcProfile profile) =>
        !string.IsNullOrWhiteSpace(profile.DesignData) ||
        profile.CustomModFileOverrides.Count > 0 ||
        !string.IsNullOrWhiteSpace(profile.CustomSkinTexPath) ||
        HasEffectiveDatapathSwaps(profile) ||
        (profile.InjectBodyModelAndBones && !string.IsNullOrWhiteSpace(profile.TargetHumanBaseCode));

    internal static bool HasEffectiveDatapathSwaps(GlamourerNpcProfile profile) =>
        !profile.TranslateNativeMotionsToHuman &&
        profile.ParentBoneDatapathSwaps.Any(IsSwapActive);

    private static bool IsSwapActive(ParentBoneDatapathSwap swap) =>
        swap.Enabled &&
        (!string.IsNullOrWhiteSpace(swap.TargetRaceCode) ||
         (!string.IsNullOrWhiteSpace(swap.OriginalDataPath) && !string.IsNullOrWhiteSpace(swap.ReplacementDataPath)));

    internal string BuildProfileSignature(GlamourerNpcProfile profile)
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

    internal CompiledGlamourerOverride? GetOrCompileProfile(GlamourerNpcProfile profile)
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
            ApplyHat = _config.EnableGlamourerIntegration && applyHat,
            ShowHat = showHat,
            ApplyWeapon = _config.EnableGlamourerIntegration && applyWeapon,
            ShowWeapon = showWeapon,
            ApplyVisor = _config.EnableGlamourerIntegration && applyVisor,
            VisorToggled = visorToggled,
            ApplyVieraEars = _config.EnableGlamourerIntegration && applyVieraEars,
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

    public (bool Success, string Message) ApplyGlamourerDesignToNpc(
        int objectIndex,
        string actorName,
        GlamourerNpcProfile profile,
        bool forceRedraw = false,
        bool registerAsManualOverride = true)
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
                TriggerSafeObjectRedraw(objectIndex);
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
        ActorSlotIdentity slotIdentity = default;
        if (state.ActorAddress != nint.Zero)
        {
            unsafe
            {
                slotIdentity = ExtractSlotIdentity((Character*)state.ActorAddress);
            }
            _suppressedActorAddresses.Remove(state.ActorAddress);
        }

        var designBaseCode = ResolveHumanBaseCodeFromCustomize(compiled.CustomizeBytes);
        var customizationOverridesRace =
            compiled.ApplyCustomization &&
            compiled.TargetModelId == 0 &&
            (compiled.CustomizeApplyMasks[0] != 0 ||
             compiled.CustomizeApplyMasks[1] != 0 ||
             compiled.CustomizeApplyMasks[2] != 0 ||
             compiled.CustomizeApplyMasks[4] != 0);
        var fromCutscene = objectIndex >= 200;

        if (state.IsNonHuman && _config.EnableGlamourerIntegration)
        {
            if (!IsPenumbraAvailable)
                return (false, "Penumbra IPC unavailable (required to transform non-human NPCs).");

            try
            {
                if (state.ActorAddress != nint.Zero)
                {
                    if (registerAsManualOverride)
                        _manualOverridesByAddress[state.ActorAddress] = (profile.Clone(), compiled, slotIdentity);
                    _appliedGlamourerByAddress.Remove(state.ActorAddress);
                }

                var (collId, _) = ResolveEffectiveCollection(objectIndex, state.DrawObjPtr);
                if (collId != Guid.Empty)
                    ApplyDesignModsToCollection(collId, compiled, state.ActorAddress, slotIdentity, fromCutscene);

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
                        overrideCollectionId: collId,
                        extraSourceHumanCodes: [designBaseCode],
                        customizationOverridesRace: customizationOverridesRace);
                }
                else
                {
                    ClearPenumbraTempModForActor(objectIndex, actorName);
                }

                TriggerSafeObjectRedraw(objectIndex, state.ActorAddress);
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
        var (resolvedCollId, _) = IsPenumbraAvailable ? ResolveEffectiveCollection(objectIndex, state.DrawObjPtr) : (Guid.Empty, "Default");
        if (IsPenumbraAvailable)
        {
            if (resolvedCollId != Guid.Empty)
                modsChanged = ApplyDesignModsToCollection(resolvedCollId, compiled, state.ActorAddress, slotIdentity, fromCutscene);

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
                    overrideCollectionId: resolvedCollId,
                    extraSourceHumanCodes: [designBaseCode],
                    customizationOverridesRace: customizationOverridesRace);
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
            var needPenumbraRedraw = (forceRedraw || swapsChanged || modsChanged) && IsPenumbraAvailable;
            if (needPenumbraRedraw)
            {
                if (state.ActorAddress != nint.Zero)
                    _appliedGlamourerByAddress.Remove(state.ActorAddress);
                TriggerSafeObjectRedraw(objectIndex, state.ActorAddress);
            }
            else if (anyApplied && state.ActorAddress != nint.Zero && state.DrawObjPtr != nint.Zero)
            {
                _appliedGlamourerByAddress[state.ActorAddress] = (state.DrawObjPtr, compiled.Signature, slotIdentity);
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
            if (state.ActorAddress != nint.Zero && registerAsManualOverride)
                _manualOverridesByAddress[state.ActorAddress] = (profile.Clone(), compiled, slotIdentity);

            var payload = BuildSafeDesignPayload(designObj, profile);
            ulong flags = 1ul;
            if (profile.ApplyEquipment) flags |= 2ul;
            if (profile.ApplyCustomization) flags |= 4ul;

            var ec = _glamourerApplyState.InvokeFunc(payload, objectIndex, 0u, flags);
            var glamourerRejected = ec != 0;
            if (glamourerRejected)
            {
                _log.Debug($"Glamourer ApplyState returned code {ec} for '{actorName}'; forcing direct Penumbra CharacterBase injection fallback.");
                if (!IsPenumbraAvailable && !anyApplied)
                    return (false, $"Glamourer ApplyState returned code {ec} and Penumbra IPC is unavailable for '{actorName}'.");
            }

            var runtimeNeedsRedraw = state.DrawObjPtr != nint.Zero &&
                                     (SyncRuntimeActorOnDesignApplied?.Invoke(
                                         state.DrawObjPtr,
                                         objectIndex,
                                         profile,
                                         state.EffectiveModelCharaId) ?? false);

            var shouldRedraw = glamourerRejected || forceRedraw || swapsChanged || modsChanged || runtimeNeedsRedraw;
            if (shouldRedraw && IsPenumbraAvailable)
            {
                if (state.ActorAddress != nint.Zero)
                    _appliedGlamourerByAddress.Remove(state.ActorAddress);
                TriggerSafeObjectRedraw(objectIndex, state.ActorAddress);
            }
            else if (state.ActorAddress != nint.Zero)
            {
                var currentDrawPtr = state.DrawObjPtr;
                unsafe
                {
                    var csObj = (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)state.ActorAddress;
                    if (csObj != null && csObj->DrawObject != null)
                        currentDrawPtr = (nint)csObj->DrawObject;
                }

                if (currentDrawPtr != nint.Zero)
                    _appliedGlamourerByAddress[state.ActorAddress] = (currentDrawPtr, compiled.Signature, slotIdentity);
            }

            return (true, glamourerRejected
                ? $"Injected NPC profile '{profile.ProfileName}' directly via Penumbra onto '{actorName}' (bypassed Glamourer invalid state code {ec})."
                : $"Injected Glamourer profile '{profile.ProfileName}' onto '{actorName}' (bones & animations preserved).");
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
            RevertRuntimeActor?.Invoke(state.DrawObjPtr);

        if (state.ActorAddress != nint.Zero)
        {
            ActorSlotIdentity slotIdentity;
            unsafe
            {
                slotIdentity = ExtractSlotIdentity((Character*)state.ActorAddress);
            }
            _suppressedActorAddresses[state.ActorAddress] = slotIdentity;
            _manualOverridesByAddress.Remove(state.ActorAddress);
            _appliedGlamourerByAddress.Remove(state.ActorAddress);
        }

        var anyOk = false;
        var messages = new List<string>();

        if (IsPenumbraAvailable)
        {
            try
            {
                var (collId, _) = ResolveEffectiveCollection(objectIndex, state.DrawObjPtr);
                if (collId != Guid.Empty)
                {
                    _penumbraRemoveAllTempModSettings.InvokeFunc(collId, BoneForgeTempModSettingKey);
                    _appliedTempModSettingsSigByCollection.Remove(collId);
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
            TriggerSafeObjectRedraw(objectIndex, state.ActorAddress);
            anyOk = true;
            messages.Add("Redrew target back to native model");
        }

        return (anyOk, messages.Count > 0 ? string.Join("; ", messages) + "." : "Reverted target.");
    }

    public unsafe int UnloadAllGlamourerAfflictedActors()
    {
        var targets = new Dictionary<int, (nint ActorAddr, nint DrawObjPtr, string ActorName, uint EffMc)>();

        if (GetRuntimeAfflictedActors is not null)
        {
            foreach (var (objIdx, addr, drawPtr) in GetRuntimeAfflictedActors())
            {
                if (objIdx >= 0 && addr != nint.Zero)
                    targets[objIdx] = (addr, drawPtr, string.Empty, 0u);
            }
        }

        foreach (var obj in _objectTable)
        {
            if (obj is null || obj.Address == nint.Zero)
                continue;

            var addr = obj.Address;
            var csObj = (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)addr;
            var drawPtr = csObj != null ? (nint)csObj->DrawObject : nint.Zero;
            var chara = (Character*)addr;
            var (actorName, mc1, mc2) = ExtractActorIdentity(chara);
            var effMc = mc2 > 0 ? mc2 : mc1;

            var isAfflicted =
                _appliedGlamourerByAddress.ContainsKey(addr) ||
                _manualOverridesByAddress.ContainsKey(addr) ||
                targets.ContainsKey(obj.ObjectIndex) ||
                DoesAnyProfileMatchActor(actorName, mc1, mc2);

            if (isAfflicted)
                targets[obj.ObjectIndex] = (addr, drawPtr, actorName, effMc);
        }

        _manualOverridesByAddress.Clear();
        _appliedGlamourerByAddress.Clear();
        _lastRedrawTickByAddress.Clear();
        _suppressedActorAddresses.Clear();
        _pendingSyncRedrawProfileIds.Clear();

        if (IsPenumbraAvailable)
        {
            foreach (var collId in _appliedTempModSettingsSigByCollection.Keys.ToList())
            {
                try { _penumbraRemoveAllTempModSettings.InvokeFunc(collId, BoneForgeTempModSettingKey); }
                catch { /* ignore */ }
            }
        }
        _appliedTempModSettingsSigByCollection.Clear();
        InvalidateGlamourerProfileCache();

        var unloaded = 0;
        foreach (var (objIdx, info) in targets)
        {
            if (info.DrawObjPtr != nint.Zero)
                RevertRuntimeActor?.Invoke(info.DrawObjPtr);

            ClearPenumbraTempModForActor(objIdx, info.ActorName);
            if (info.EffMc > 0)
                ClearPenumbraTempModForActor(objIdx, $"Model#{info.EffMc}");

            if (IsGlamourerAvailable)
            {
                try { _glamourerRevertState.InvokeFunc(objIdx, 0u, 6ul); }
                catch { /* ignore */ }
            }

            if (IsPenumbraAvailable || info.DrawObjPtr != nint.Zero)
                TriggerSafeObjectRedraw(objIdx, info.ActorAddr);

            unloaded++;
        }

        return unloaded;
    }

    public unsafe int UnloadPenumbraAfflictedActors(bool clearTempMods, bool clearModSettings, bool clearAnimRouting)
    {
        var affectedCollections = clearModSettings
            ? _appliedTempModSettingsSigByCollection.Keys.ToHashSet()
            : [];
        var affectedTempTags = clearTempMods
            ? _appliedTempMods.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var targets = new Dictionary<int, (nint ActorAddr, nint DrawObjPtr)>();

        if ((clearTempMods || clearAnimRouting) && GetRuntimeAfflictedActors is not null)
        {
            foreach (var (objIdx, addr, drawPtr) in GetRuntimeAfflictedActors())
            {
                if (objIdx >= 0 && addr != nint.Zero)
                    targets[objIdx] = (addr, drawPtr);
            }
        }

        foreach (var obj in _objectTable)
        {
            if (obj is null || obj.Address == nint.Zero)
                continue;

            var addr = obj.Address;
            var objIdx = obj.ObjectIndex;
            var csObj = (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)addr;
            var drawPtr = csObj != null ? (nint)csObj->DrawObject : nint.Zero;
            var chara = (Character*)addr;
            var (actorName, mc1, mc2) = ExtractActorIdentity(chara);
            var effMc = mc2 > 0 ? mc2 : mc1;

            var isAfflicted =
                targets.ContainsKey(objIdx) ||
                _appliedGlamourerByAddress.ContainsKey(addr) ||
                _manualOverridesByAddress.ContainsKey(addr);

            if (!isAfflicted && clearTempMods && affectedTempTags.Count > 0)
            {
                var safeName = string.IsNullOrWhiteSpace(actorName) ? $"Obj_{objIdx}" : actorName;
                if (affectedTempTags.Contains(safeName) ||
                    (effMc > 0 && affectedTempTags.Contains($"Model#{effMc}")))
                {
                    isAfflicted = true;
                }
            }

            if (!isAfflicted && clearModSettings && affectedCollections.Count > 0 && IsPenumbraAvailable)
            {
                var (collId, _) = ResolveEffectiveCollection(objIdx, drawPtr);
                if (collId != Guid.Empty && affectedCollections.Contains(collId))
                    isAfflicted = true;
            }

            if (!isAfflicted && clearTempMods && DoesAnyProfileMatchActor(actorName, mc1, mc2))
                isAfflicted = true;

            if (isAfflicted)
                targets[objIdx] = (addr, drawPtr);
        }

        if (clearTempMods)
        {
            ClearAllBoneForgeTempMods();
        }
        else if (clearModSettings)
        {
            if (IsPenumbraAvailable)
            {
                foreach (var collId in _appliedTempModSettingsSigByCollection.Keys.ToList())
                {
                    try { _penumbraRemoveAllTempModSettings.InvokeFunc(collId, BoneForgeTempModSettingKey); }
                    catch { /* ignore */ }
                }
            }
            _appliedTempModSettingsSigByCollection.Clear();
            InvalidateGlamourerProfileCache();
        }

        if (clearAnimRouting)
            RestoreRuntimeBindings?.Invoke();

        var unloaded = 0;
        foreach (var (objIdx, info) in targets)
        {
            _appliedGlamourerByAddress.Remove(info.ActorAddr);
            _lastRedrawTickByAddress.Remove(info.ActorAddr);

            if (clearTempMods)
            {
                if (_manualOverridesByAddress.TryGetValue(info.ActorAddr, out var man) &&
                    (!_config.EnableGlamourerIntegration || (!man.Compiled.ApplyCustomization && !man.Compiled.ApplyEquipment)))
                {
                    _manualOverridesByAddress.Remove(info.ActorAddr);
                }

                if (info.DrawObjPtr != nint.Zero)
                    RevertRuntimeActor?.Invoke(info.DrawObjPtr);
            }

            if (IsPenumbraAvailable || info.DrawObjPtr != nint.Zero)
                TriggerSafeObjectRedraw(objIdx, info.ActorAddr);

            unloaded++;
        }

        return unloaded;
    }

    private bool DoesAnyProfileMatchActor(string actorName, uint mc1, uint mc2)
    {
        for (var i = 0; i < _config.GlamourerProfiles.Count; i++)
        {
            var p = _config.GlamourerProfiles[i];
            if (!HasAnyProfileEffect(p))
                continue;

            if (p.ModelId != 0 && (p.ModelId == mc1 || p.ModelId == mc2))
                return true;

            if (!string.IsNullOrWhiteSpace(p.ActorNamePattern) &&
                !string.IsNullOrWhiteSpace(actorName) &&
                actorName.Contains(p.ActorNamePattern, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    internal void SyncLinkedGlamourerDesigns(Configuration config, long nowTicks, bool ignoreToggle = false)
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
                            var cur = _manualOverridesByAddress[addr];
                            if (string.Equals(cur.Profile.Id, profile.Id, StringComparison.OrdinalIgnoreCase))
                                _manualOverridesByAddress[addr] = (profile.Clone(), recompiled, cur.Identity);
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

}
