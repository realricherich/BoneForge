using System.Text.RegularExpressions;
using BoneForge.GameData;
using BoneForge.Models;
using Dalamud.Game.ClientState.Objects.Types;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using Newtonsoft.Json.Linq;
using CSGameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace BoneForge.Api;

public sealed partial class PenumbraGlamourerIpc
{
    private static bool IsSharedGlobalHumanOrEquipPath(string? gamePath)
    {
        if (string.IsNullOrWhiteSpace(gamePath))
            return false;
        var norm = gamePath.Trim().Replace('\\', '/');
        return norm.StartsWith("chara/human/", StringComparison.OrdinalIgnoreCase) ||
               norm.StartsWith("chara/equipment/e0000/", StringComparison.OrdinalIgnoreCase);
    }

    internal (bool Success, string CollectionName, string Message, bool SwapsChanged) ApplyPenumbraHumanSkeletonSwapInternal(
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
        IReadOnlyCollection<string>? extraSourceHumanCodes = null,
        bool customizationOverridesRace = false)
    {
        if (!_config.EnablePenumbraTempMods)
            return (false, "Disabled", "Penumbra temporary mod redirects are disabled in Settings.", false);

        if (!IsPenumbraAvailable)
            return (false, "None", "Penumbra IPC unavailable.", false);

        try
        {
            var (collId, resolvedCollName, isIndividualCollection) = ResolveEffectiveCollectionWithIndividuality(
                objectIndex,
                overrideCollectionId: overrideCollectionId);
            var collName = string.IsNullOrWhiteSpace(resolvedCollName) ? "Default" : resolvedCollName;

            var skelCode = ResolveSkeletonBaseCode(humanBaseCode);
            var targetHumanSklb = $"chara/human/{skelCode}/skeleton/base/b0001/skl_{skelCode}b0001.sklb";
            var targetHumanSkp = $"chara/human/{skelCode}/skeleton/base/b0001/skp_{skelCode}b0001.skp";

            var resolvedHumanSklb = ResolvePenumbraPath(targetHumanSklb, objectIndex);
            var resolvedHumanSkp = ResolvePenumbraPath(targetHumanSkp, objectIndex);
            var swaps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var skippedSharedGlobalHumanPaths = false;

            // Only include the specific human race code(s) this actor's CharacterBase actually constructs with,
            // never piling together stale live races + unused defaults onto unrelated races.
            var sourceHumanCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (extraSourceHumanCodes is not null)
            {
                foreach (var c in extraSourceHumanCodes)
                {
                    if (!string.IsNullOrWhiteSpace(c) && c.StartsWith("c", StringComparison.OrdinalIgnoreCase))
                        sourceHumanCodes.Add(ResolveSkeletonBaseCode(c));
                }
            }

            if (customizationOverridesRace)
            {
                if (sourceHumanCodes.Count == 0 && !string.IsNullOrWhiteSpace(skelCode) && skelCode.StartsWith("c", StringComparison.OrdinalIgnoreCase))
                    sourceHumanCodes.Add(skelCode);
            }
            else
            {
                var liveHumanCode = ResolveLiveHumanSkeletonCode(objectIndex);
                if (!string.IsNullOrWhiteSpace(liveHumanCode))
                    sourceHumanCodes.Add(liveHumanCode);
                else if (sourceHumanCodes.Count == 0 && !string.IsNullOrWhiteSpace(skelCode) && skelCode.StartsWith("c", StringComparison.OrdinalIgnoreCase))
                    sourceHumanCodes.Add(skelCode);
            }

            if (!string.IsNullOrWhiteSpace(skeletonPath))
            {
                if (isIndividualCollection || !IsSharedGlobalHumanOrEquipPath(skeletonPath))
                {
                    swaps[skeletonPath] = !string.IsNullOrWhiteSpace(resolvedHumanSklb) ? resolvedHumanSklb : targetHumanSklb;
                    var skpPath = skeletonPath.Replace("skl_", "skp_", StringComparison.OrdinalIgnoreCase)
                                              .Replace(".sklb", ".skp", StringComparison.OrdinalIgnoreCase);
                    swaps[skpPath] = !string.IsNullOrWhiteSpace(resolvedHumanSkp) ? resolvedHumanSkp : targetHumanSkp;
                }
                else
                {
                    skippedSharedGlobalHumanPaths = true;
                }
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
                    {
                        if (!isIndividualCollection && IsSharedGlobalHumanOrEquipPath(kv.Key))
                        {
                            skippedSharedGlobalHumanPaths = true;
                            continue;
                        }
                        swaps[kv.Key] = kv.Value;
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(customSkinTexPath) && File.Exists(customSkinTexPath))
            {
                if (isIndividualCollection)
                {
                    var skinTexGamePath = $"chara/human/{skelCode}/obj/body/b0001/texture/{skelCode}b0001_d.tex";
                    swaps[skinTexGamePath] = customSkinTexPath;
                }
                else
                {
                    skippedSharedGlobalHumanPaths = true;
                }
            }

            if (isIndividualCollection)
            {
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

                    // Never write chara/human/* skeleton overrides into a shared Penumbra collection (e.g. Default),
                    // as that redirects skeletons for every NPC/player of that race in the game (such as Wuk Lamat).
                    if (isIndividualCollection)
                    {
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
                    }
                    else if (sourceHumanCodes.Any(c => !string.Equals(c, raceSkelCode, StringComparison.OrdinalIgnoreCase)))
                    {
                        skippedSharedGlobalHumanPaths = true;
                    }

                    if (!string.IsNullOrWhiteSpace(skeletonPath) &&
                        (isIndividualCollection || !IsSharedGlobalHumanOrEquipPath(skeletonPath)))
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

                    if (!isIndividualCollection && IsSharedGlobalHumanOrEquipPath(origPath))
                    {
                        skippedSharedGlobalHumanPaths = true;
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

            const int priority = 50;
            var safeTagName = string.IsNullOrWhiteSpace(characterName) ? $"Obj_{objectIndex}" : characterName;
            var modTag = $"BoneForge::HumanMode_{safeTagName}";

            var state = InspectLiveActorState(objectIndex);
            ActorSlotIdentity ownerIdentity = default;
            if (state.ActorAddress != nint.Zero)
            {
                unsafe
                {
                    ownerIdentity = ExtractSlotIdentity((Character*)state.ActorAddress);
                }
            }
            var fromCutscene = objectIndex >= 200;
            var now = Environment.TickCount64;

            if (swaps.Count == 0)
            {
                var prevRemoved = ClearPenumbraTempModForActor(objectIndex, characterName);
                if (prevRemoved && triggerRedraw)
                    TriggerSafeObjectRedraw(objectIndex, state.ActorAddress);

                if (skippedSharedGlobalHumanPaths)
                {
                    _log.Debug($"BoneForge skipped global Human Penumbra swap for '{safeTagName}' on shared collection '{collName}' (assign an Individual collection in Penumbra to isolate per-actor).");
                    return (true, collName, $"Skipped global Human skeleton swap in shared collection '{collName}' (assign an Individual collection in Penumbra for '{safeTagName}').", prevRemoved);
                }

                return (true, collName, $"No Penumbra file swaps required for '{safeTagName}'.", prevRemoved);
            }

            if (_appliedTempMods.TryGetValue(safeTagName, out var prevMod) &&
                prevMod.CollectionId == collId &&
                prevMod.Priority == priority &&
                SwapsDictionaryEquals(prevMod.Swaps, swaps))
            {
                _appliedTempMods[safeTagName] = prevMod with
                {
                    OwnerActorAddress = state.ActorAddress != nint.Zero ? state.ActorAddress : prevMod.OwnerActorAddress,
                    OwnerIdentity = state.ActorAddress != nint.Zero ? ownerIdentity : prevMod.OwnerIdentity,
                    FromCutscene = prevMod.FromCutscene || fromCutscene,
                    LastSeenActiveTick = now,
                };
                if (triggerRedraw)
                    TriggerSafeObjectRedraw(objectIndex, state.ActorAddress);
                return (true, collName, $"Penumbra swap already active for '{safeTagName}' in '{collName}' ({swaps.Count} file swaps).", false);
            }

            if (prevMod is not null)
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
                if (rc != 0)
                {
                    rc = _penumbraAddTempModAll.InvokeFunc(modTag, swaps, string.Empty, priority);
                    _appliedTempMods[safeTagName] = new AppliedTempModEntry(modTag, Guid.Empty, priority, swaps, state.ActorAddress, ownerIdentity, fromCutscene, now);
                }
                else
                {
                    _appliedTempMods[safeTagName] = new AppliedTempModEntry(modTag, collId, priority, swaps, state.ActorAddress, ownerIdentity, fromCutscene, now);
                }
            }
            else
            {
                rc = _penumbraAddTempModAll.InvokeFunc(modTag, swaps, string.Empty, priority);
                _appliedTempMods[safeTagName] = new AppliedTempModEntry(modTag, Guid.Empty, priority, swaps, state.ActorAddress, ownerIdentity, fromCutscene, now);
            }

            if (triggerRedraw)
                TriggerSafeObjectRedraw(objectIndex, state.ActorAddress);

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

    internal bool ClearPenumbraTempModForActor(int objectIndex, string characterName)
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

            var csObj = (CSGameObject*)obj.Address;
            if (!csObj->IsCharacter())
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

    internal bool ApplyDesignModsToCollection(
        Guid collectionId,
        CompiledGlamourerOverride compiled,
        nint ownerActorAddress = 0,
        ActorSlotIdentity ownerIdentity = default,
        bool fromCutscene = false)
    {
        if (!IsPenumbraAvailable || collectionId == Guid.Empty)
            return false;

        if (!_config.EnablePenumbraTempMods || !_config.EnableDesignModOverrides || !_config.EnableGlamourerIntegration || compiled.Mods.Count == 0)
        {
            if (_appliedTempModSettingsSigByCollection.Remove(collectionId))
            {
                _appliedTempModSettingsMetaByCollection.Remove(collectionId);
                try { _penumbraRemoveAllTempModSettings.InvokeFunc(collectionId, BoneForgeTempModSettingKey); }
                catch { /* ignore */ }
                return true;
            }
            return false;
        }

        var now = Environment.TickCount64;
        if (_appliedTempModSettingsSigByCollection.TryGetValue(collectionId, out var prevSig) &&
            string.Equals(prevSig, compiled.ModsSignature, StringComparison.Ordinal))
        {
            if (ownerActorAddress != nint.Zero)
                _appliedTempModSettingsMetaByCollection[collectionId] = new AppliedTempModSettingsMeta(ownerActorAddress, ownerIdentity, fromCutscene, now);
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
            _appliedTempModSettingsMetaByCollection[collectionId] = new AppliedTempModSettingsMeta(ownerActorAddress, ownerIdentity, fromCutscene, now);
            return true;
        }
        catch (Exception ex)
        {
            _log.Debug($"Penumbra temporary mod settings skipped: {ex.Message}");
            return false;
        }
    }

    private unsafe (bool IsNonHuman, CharacterBase.ModelType CurrentModelType, uint EffectiveModelCharaId, nint DrawObjPtr, nint ActorAddress) InspectLiveActorState(int objectIndex)
    {
        if (objectIndex < 0 || objectIndex >= _objectTable.Length)
            return (false, 0, 0, nint.Zero, nint.Zero);

        var obj = _objectTable[objectIndex];
        if (obj is null || obj.Address == nint.Zero)
            return (false, 0, 0, nint.Zero, nint.Zero);

        var csObj = (CSGameObject*)obj.Address;
        var isChara = csObj->IsCharacter();
        var chara = (Character*)obj.Address;
        var mc1 = isChara && chara->ModelContainer.ModelCharaId > 0 ? (uint)chara->ModelContainer.ModelCharaId : 0u;
        var mc2 = isChara && chara->ModelContainer.ModelCharaId_2 >= 0 ? (uint)chara->ModelContainer.ModelCharaId_2 : 0u;
        var effMc = mc2 > 0 ? mc2 : mc1;

        var drawObj = csObj->DrawObject;
        var drawPtr = (nint)drawObj;
        CharacterBase.ModelType modelType = 0;
        if (drawObj != null && drawObj->GetObjectType() == ObjectType.CharacterBase)
            modelType = ((CharacterBase*)drawObj)->GetModelType();

        var isNonHuman = effMc != 0 || (drawObj != null && modelType != CharacterBase.ModelType.Human);
        return (isNonHuman, modelType, effMc, drawPtr, obj.Address);
    }

}
