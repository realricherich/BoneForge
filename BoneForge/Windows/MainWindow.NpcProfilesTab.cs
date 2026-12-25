using System.Numerics;
using BoneForge.Api;
using BoneForge.Externals;
using BoneForge.GameData;
using BoneForge.Models;
using BoneForge.Runtime;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace BoneForge.Windows;

public sealed partial class MainWindow
{
    private GlamourerNpcProfile? FindMatchingGlamourerProfile(string actorName, uint modelId)
    {
        var active = _config.GlamourerProfiles.FirstOrDefault(p => p.AutoApply && MatchesActorForProfile(actorName, modelId, p));
        return active ?? _config.GlamourerProfiles.FirstOrDefault(p => MatchesActorForProfile(actorName, modelId, p));
    }

    private void EnsureSavedGlamourerDesignsLoaded()
    {
        if (_savedGlamourDesignsLoaded)
            return;
        _savedGlamourDesignsLoaded = true;
        _savedGlamourerDesigns = _penumbraGlamourerIpc.ScanSavedGlamourerDesigns();
    }

    private static string NormalizeProfileKeyName(string? rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName))
            return string.Empty;
        var paren = rawName.IndexOf('(');
        return (paren > 0 ? rawName[..paren] : rawName).Trim();
    }

    private List<MergedNpcProfileEntry> BuildMergedSavedProfiles()
    {
        var result = new List<MergedNpcProfileEntry>();
        var matchedBones = new HashSet<ActorBoneProfile>();

        foreach (var gp in _config.GlamourerProfiles)
        {
            var gpPatternNorm = NormalizeProfileKeyName(gp.ActorNamePattern);
            var gpTitleNorm = NormalizeProfileKeyName(gp.ProfileName);

            var pairedBone = _config.Profiles.FirstOrDefault(bp =>
            {
                if (matchedBones.Contains(bp))
                    return false;
                if (gp.ModelId > 0 && bp.ModelId > 0 && gp.ModelId == bp.ModelId)
                    return true;
                var bpPatternNorm = NormalizeProfileKeyName(bp.ActorNamePattern);
                var bpTitleNorm = NormalizeProfileKeyName(bp.ProfileName);
                if (!string.IsNullOrEmpty(gpPatternNorm) && !string.IsNullOrEmpty(bpPatternNorm) &&
                    string.Equals(gpPatternNorm, bpPatternNorm, StringComparison.OrdinalIgnoreCase))
                    return true;
                if (!string.IsNullOrEmpty(gpTitleNorm) && !string.IsNullOrEmpty(bpTitleNorm) &&
                    string.Equals(gpTitleNorm, bpTitleNorm, StringComparison.OrdinalIgnoreCase))
                    return true;
                return false;
            });

            if (pairedBone is not null)
                matchedBones.Add(pairedBone);

            var title = !string.IsNullOrWhiteSpace(gp.ProfileName)
                ? gp.ProfileName
                : !string.IsNullOrWhiteSpace(gp.ActorNamePattern)
                    ? gp.ActorNamePattern
                    : pairedBone?.ProfileName ?? $"Model #{gp.ModelId}";

            var pattern = !string.IsNullOrWhiteSpace(gp.ActorNamePattern)
                ? gp.ActorNamePattern
                : pairedBone?.ActorNamePattern ?? string.Empty;

            var modelId = gp.ModelId > 0 ? gp.ModelId : (pairedBone?.ModelId ?? 0u);
            result.Add(new MergedNpcProfileEntry($"design_{gp.Id}", title, pattern, modelId, gp, pairedBone));
        }

        for (var i = 0; i < _config.Profiles.Count; i++)
        {
            var bp = _config.Profiles[i];
            if (matchedBones.Contains(bp))
                continue;

            var title = !string.IsNullOrWhiteSpace(bp.ProfileName)
                ? bp.ProfileName
                : !string.IsNullOrWhiteSpace(bp.ActorNamePattern)
                    ? bp.ActorNamePattern
                    : $"Model #{bp.ModelId}";

            var key = $"bone_{i}_{bp.ModelId}_{bp.ProfileName}";
            result.Add(new MergedNpcProfileEntry(key, title, bp.ActorNamePattern, bp.ModelId, null, bp));
        }

        return result;
    }

    private void DrawGlamourerProfilesTab(InspectionContext ctx, IGameObject? liveObj)
    {
        EnsureSavedGlamourerDesignsLoaded();
        var avail = ImGui.GetContentRegionAvail();
        var leftWidth = MathF.Max(450f, avail.X * 0.56f);

        if (ImGui.BeginChild("NpcProfileEditorPane", new Vector2(leftWidth, -1), true))
        {
            // Active Subject summary & Target NPC status
            var nativeCount = ctx.Snapshot?.Bones.Count(b => !b.IsInjected) ?? 0;
            var injectedCount = ctx.Snapshot?.Bones.Count(b => b.IsInjected) ?? 0;

            ImGui.TextColored(
                ctx.IsCatalogModel ? new Vector4(0.45f, 0.78f, 1f, 1f) : new Vector4(0.45f, 0.90f, 0.55f, 1f),
                ctx.IsCatalogModel ? "Active Subject:" : "Live Target:");
            ImGui.SameLine(0, 6f);
            ImGui.TextUnformatted($"{ctx.DisplayName} ({ctx.AssetCode})");
            ImGui.SameLine(0, 8f);
            ImGui.TextDisabled($"· {nativeCount} native, +{injectedCount} added");

            if (liveObj is not null)
            {
                ImGui.TextColored(new Vector4(0.42f, 0.90f, 0.56f, 1f),
                    $"Matched Live NPC: {liveObj.Name.TextValue} (#{liveObj.ObjectIndex})");
            }
            else
            {
                ImGui.TextColored(new Vector4(0.96f, 0.78f, 0.34f, 1f),
                    "Matched Live NPC: Not currently spawned (saves & auto-applies on spawn/cutscene)");
            }

            if (ImGui.SmallButton("Populate from Subject##prof_use_ctx"))
            {
                PopulateEditorFromContext(ctx, liveObj);
            }
            DrawHelpTooltip("Populate from Subject", "Loads this NPC's name, ModelChara ID, Target Human Base, auto-detected Penumbra/Glamourer body kit, and bones into the editor.");

            if (liveObj is not null)
            {
                ImGui.SameLine(0, 6f);
                if (ImGui.SmallButton($"Use Live ({liveObj.Name.TextValue})##prof_use_live"))
                {
                    var liveName = liveObj.Name.TextValue.Trim();
                    var liveModelId = ctx.IsCatalogModel ? 0u : ctx.ModelId;
                    _glamourEditingId = string.Empty;
                    _glamourProfileName = liveName;
                    _glamourActorPattern = liveName;
                    _glamourModelId = (int)liveModelId;
                    var (dp, sk) = InferNativeDataAndSkeleton(ctx);
                    if (!string.IsNullOrWhiteSpace(dp)) _glamourNativeDataPath = dp;
                    if (!string.IsNullOrWhiteSpace(sk)) _glamourNativeSkeletonPath = sk;
                    LoadMatchingSavedGlamourerProfileIfAny(liveName, liveModelId);
                    RefreshDetectedBodyKitFromIpc(liveObj.ObjectIndex);
                }

                if (ctx.IsCatalogModel)
                {
                    ImGui.SameLine(0, 6f);
                    if (ImGui.SmallButton("Inspect Live##prof_insp_live"))
                    {
                        _selectedCatalogId = null;
                        _selectedGameNpc = null;
                        _selectedLiveObjectId = liveObj.EntityId;
                        _statusMessage = $"Inspecting live DrawObject for {liveObj.Name.TextValue}.";
                    }
                }
            }

            var reportedCplus = liveObj is not null
                ? _cplusIpc.GetReportedProfileSummary((ushort)liveObj.ObjectIndex)
                : null;
            var cplusText = !_cplusIpc.IsAvailable
                ? $"C+: {_cplusIpc.ApiVersionText}"
                : reportedCplus is { HasActiveProfile: true }
                    ? $"C+: {reportedCplus.ProfileName} ({reportedCplus.BoneCount})"
                    : "C+: None";
            ImGui.TextColored(
                _cplusIpc.IsAvailable ? new Vector4(0.42f, 0.90f, 0.55f, 1f) : new Vector4(0.70f, 0.74f, 0.80f, 1f),
                cplusText);
            ImGui.SameLine(0, 8f);
            if (ImGui.SmallButton("Refresh##prof_ref"))
            {
                _cplusIpc.RefreshAvailability();
                _penumbraGlamourerIpc.RefreshAvailability();
                _savedGlamourerDesigns = _penumbraGlamourerIpc.ScanSavedGlamourerDesigns();
                RefreshDetectedBodyKitFromIpc(liveObj?.ObjectIndex ?? -1);
            }
            if (!_penumbraGlamourerIpc.IsGlamourerAvailable)
            {
                ImGui.SameLine(0, 8f);
                ImGui.TextColored(new Vector4(0.95f, 0.72f, 0.35f, 1f), "Glamourer IPC offline");
            }

            ImGui.Separator();

            // 1. Target NPC & Human Base (DataPath & Body Mod Kit are auto-detected from Glamourer & Penumbra)
            ImGui.TextColored(new Vector4(0.55f, 0.82f, 1f, 1f), "NPC Profile Setup");
            DrawHelpTooltip(
                "NPC Profile Setup",
                "Assign a Human appearance/design and bone setup to any NPC. Affected DataPaths, native skeletons, and active Body Mod Kits (Bibo+ for Female / TBSE for Male by default) are detected automatically from Glamourer and Penumbra.");

            ImGui.SetNextItemWidth(260);
            ImGui.InputText("Profile Name##prof_pname", ref _glamourProfileName, 80);

            ImGui.SetNextItemWidth(260);
            ImGui.InputText("NPC Name Match##prof_nmatch", ref _glamourActorPattern, 80);
            DrawHelpTooltip("NPC Name Match", "Matches any in-game zone, GPose, or cutscene NPC (including Demi-Humans like Meteion, Gaia, Feo Ul, Pixies) whose name contains this text.");

            ImGui.SetNextItemWidth(130);
            if (ImGui.InputInt("ModelChara ID##prof_mid", ref _glamourModelId))
                _glamourModelId = Math.Max(0, _glamourModelId);
            ImGui.SameLine(0, 10f);
            ImGui.SetNextItemWidth(220);
            if (ImGui.Combo("Human Base##prof_hbase", ref _glamourHumanBaseIndex, HumanBaseLabels, HumanBaseLabels.Length))
                RefreshDetectedBodyKitFromIpc(liveObj?.ObjectIndex ?? -1);

            ImGui.TextColored(new Vector4(0.45f, 0.90f, 0.72f, 1f),
                $"Auto Body & Rig: {_glamourDetectedBodyKit} ({_glamourDetectedBodySource})");

            ImGui.Separator();

            // 2. Glamourer Designs
            ImGui.TextColored(new Vector4(0.86f, 0.72f, 1f, 1f), $"Glamourer Designs ({_savedGlamourerDesigns.Count})");
            ImGui.SetNextItemWidth(-1);
            ImGui.InputTextWithHint("##saved_glam_filter", "Filter Glamourer designs by name, tag, or mod...", ref _savedGlamourSearch, 64);

            if (ImGui.BeginChild("SavedGlamourDesignPicker", new Vector2(-1, 128), true))
            {
                if (_savedGlamourerDesigns.Count == 0)
                {
                    ImGui.TextDisabled("No saved Glamourer design files found (you can also capture or paste one below).");
                }
                else
                {
                    var fq = _savedGlamourSearch.Trim();
                    foreach (var gd in _savedGlamourerDesigns)
                    {
                        if (!string.IsNullOrEmpty(fq) &&
                            !gd.Name.Contains(fq, StringComparison.OrdinalIgnoreCase) &&
                            !gd.TagsText.Contains(fq, StringComparison.OrdinalIgnoreCase) &&
                            !gd.ModNames.Any(m => m.Contains(fq, StringComparison.OrdinalIgnoreCase)))
                        {
                            continue;
                        }

                        var modsHint = gd.ModNames.Length > 0 ? $" · [{string.Join(", ", gd.ModNames.Take(2))}]" : string.Empty;
                        var rowLabel = $"{gd.Name}  ({gd.Summary}{modsHint})##sgd_{gd.Identifier}";
                        if (ImGui.Selectable(rowLabel, string.Equals(_glamourDesignData.Trim(), gd.RawJson.Trim(), StringComparison.Ordinal)))
                        {
                            _glamourDesignData = gd.RawJson;
                            _glamourSourceDesignId = gd.Identifier;
                            _glamourSourceDesignPath = gd.FilePath;
                            if (string.IsNullOrWhiteSpace(_glamourProfileName))
                                _glamourProfileName = gd.Name;
                            if (string.IsNullOrWhiteSpace(_glamourActorPattern))
                            {
                                _glamourActorPattern = NormalizeProfileKeyName(ctx.DisplayName);
                                _glamourModelId = (int)ctx.ModelId;
                            }

                            var currentCode = HumanBases[Math.Clamp(_glamourHumanBaseIndex, 0, HumanBases.Length - 1)].Code;
                            var detectedBase = PenumbraGlamourerIpc.ResolveHumanBaseCodeFromGlamourerDesign(gd.RawJson, currentCode);
                            var hbIdx = Array.FindIndex(HumanBases, h => string.Equals(h.Code, detectedBase, StringComparison.OrdinalIgnoreCase));
                            if (hbIdx >= 0)
                                _glamourHumanBaseIndex = hbIdx;

                            RefreshDetectedBodyKitFromIpc(liveObj?.ObjectIndex ?? -1);
                            SeedBonesFromDetectedBodyKitIfEmpty(ctx);
                            _statusMessage = $"Linked Glamourer design '{gd.Name}' ({detectedBase} · {_glamourDetectedBodyKit}).";
                        }
                    }
                }
                ImGui.EndChild();
            }

            if (ImGui.CollapsingHeader("Capture / Clipboard Design (Optional)"))
            {
                if (liveObj is not null)
                {
                    if (ImGui.SmallButton($"Capture from {liveObj.Name.TextValue}##prof_cap"))
                    {
                        var captured = _penumbraGlamourerIpc.CaptureCurrentGlamourerBase64(liveObj.ObjectIndex);
                        if (!string.IsNullOrWhiteSpace(captured))
                        {
                            _glamourDesignData = captured;
                            _glamourSourceDesignId = string.Empty;
                            _glamourSourceDesignPath = string.Empty;
                            var currentCode = HumanBases[Math.Clamp(_glamourHumanBaseIndex, 0, HumanBases.Length - 1)].Code;
                            var detectedBase = PenumbraGlamourerIpc.ResolveHumanBaseCodeFromGlamourerDesign(captured, currentCode);
                            var hbIdx = Array.FindIndex(HumanBases, h => string.Equals(h.Code, detectedBase, StringComparison.OrdinalIgnoreCase));
                            if (hbIdx >= 0)
                                _glamourHumanBaseIndex = hbIdx;
                            RefreshDetectedBodyKitFromIpc(liveObj.ObjectIndex);
                            _statusMessage = $"Captured current design from {liveObj.Name.TextValue}.";
                        }
                        else
                        {
                            _statusMessage = "Failed to capture design from live target (verify IPC is active).";
                        }
                    }
                    ImGui.SameLine();
                }

                if (ImGui.SmallButton("Paste Clipboard##prof_paste"))
                {
                    var clip = ImGui.GetClipboardText();
                    if (!string.IsNullOrWhiteSpace(clip))
                    {
                        _glamourDesignData = clip.Trim();
                        _glamourSourceDesignId = string.Empty;
                        _glamourSourceDesignPath = string.Empty;
                        if (PenumbraGlamourerIpc.TryDecodeGlamourerDesign(_glamourDesignData, out var clipObj, out _) && clipObj is not null)
                        {
                            var clipId = clipObj["Identifier"]?.ToString()?.Trim();
                            if (!string.IsNullOrWhiteSpace(clipId))
                            {
                                _glamourSourceDesignId = clipId;
                                var matchedDesign = _savedGlamourerDesigns.FirstOrDefault(d =>
                                    string.Equals(d.Identifier, clipId, StringComparison.OrdinalIgnoreCase));
                                if (matchedDesign is not null)
                                    _glamourSourceDesignPath = matchedDesign.FilePath;
                            }
                        }
                        var currentCode = HumanBases[Math.Clamp(_glamourHumanBaseIndex, 0, HumanBases.Length - 1)].Code;
                        var detectedBase = PenumbraGlamourerIpc.ResolveHumanBaseCodeFromGlamourerDesign(_glamourDesignData, currentCode);
                        var hbIdx = Array.FindIndex(HumanBases, h => string.Equals(h.Code, detectedBase, StringComparison.OrdinalIgnoreCase));
                        if (hbIdx >= 0)
                            _glamourHumanBaseIndex = hbIdx;
                        RefreshDetectedBodyKitFromIpc(liveObj?.ObjectIndex ?? -1);
                    }
                }

                ImGui.SameLine();
                if (ImGui.SmallButton("Clear Design##prof_clr"))
                {
                    _glamourDesignData = string.Empty;
                    _glamourSourceDesignId = string.Empty;
                    _glamourSourceDesignPath = string.Empty;
                }

                if (ImGui.InputTextMultiline("##prof_design_box", ref _glamourDesignData, 65536, new Vector2(-1, 74)))
                {
                    _glamourSourceDesignId = string.Empty;
                    _glamourSourceDesignPath = string.Empty;
                    if (PenumbraGlamourerIpc.TryDecodeGlamourerDesign(_glamourDesignData, out var editedObj, out _) && editedObj is not null)
                    {
                        var editedId = editedObj["Identifier"]?.ToString()?.Trim();
                        if (!string.IsNullOrWhiteSpace(editedId))
                        {
                            _glamourSourceDesignId = editedId;
                            var matchedDesign = _savedGlamourerDesigns.FirstOrDefault(d =>
                                string.Equals(d.Identifier, editedId, StringComparison.OrdinalIgnoreCase));
                            if (matchedDesign is not null)
                                _glamourSourceDesignPath = matchedDesign.FilePath;
                        }
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(_glamourDesignData))
            {
                var (designValid, designSummary) = _penumbraGlamourerIpc.ValidateGlamourerDesign(_glamourDesignData);
                ImGui.TextColored(
                    designValid ? new Vector4(0.42f, 0.90f, 0.55f, 1f) : new Vector4(0.95f, 0.72f, 0.35f, 1f),
                    designSummary);
            }

            ImGui.Separator();

            // 3. Apply Options (Animation Mode & Datapath Race Swapper live inside each saved profile)
            ImGui.Checkbox("Auto-Apply##prof_auto", ref _glamourAutoApply);
            DrawHelpTooltip("Auto-Apply", "Automatically applies this profile when the NPC spawns, enters GPose, or appears in a cutscene, and keeps linked designs synced.");
            ImGui.SameLine(0, 10f);
            ImGui.Checkbox("Apply Gear##prof_eq", ref _glamourApplyEquip);
            ImGui.SameLine(0, 10f);
            ImGui.Checkbox("Apply Appearance##prof_cu", ref _glamourApplyCust);
            if (!string.IsNullOrWhiteSpace(_glamourSourceDesignId))
            {
                ImGui.SameLine(0, 10f);
                ImGui.TextDisabled("· Auto-syncing design");
            }

            ImGui.TextDisabled("Applies To:");
            ImGui.SameLine(0, 8f);
            ImGui.Checkbox("Event NPC##prof_evnpc", ref _glamourApplyEventNpcs);
            ImGui.SameLine(0, 8f);
            ImGui.Checkbox("Battle NPC##prof_bnpc", ref _glamourApplyBattleNpcs);
            ImGui.SameLine(0, 8f);
            ImGui.Checkbox("Cutscene##prof_cut", ref _glamourApplyCutsceneActors);
            ImGui.SameLine(0, 8f);
            ImGui.Checkbox("Player##prof_pc", ref _glamourApplyPlayers);
            ImGui.SameLine(0, 10f);
            ImGui.SetNextItemWidth(138f);
            ImGui.Combo("Forms##prof_fscope", ref _glamourFormScopeIdx, GlamourerFormScopeLabels, GlamourerFormScopeLabels.Length);
            DrawHelpTooltip(
                "Actor Type & Form Scope",
                "Restrict which actor types (Event NPC, Battle NPC, Cutscene, Player) and model forms receive this profile.\nFor example, select 'Humanoid Only' so a human Glamourer profile affects Meteion's human girl form without overwriting her bird/monster form.");

            // 4. Optional Custom Mod Files, Skin .tex & Bone Overrides (Collapsed by default)
            if (ImGui.CollapsingHeader($"Custom Files, Skin .tex & Bones ({_glamourMergedBones.Count} bones)##prof_adv_hdr"))
            {
                ImGui.SetNextItemWidth(-125f);
                ImGui.InputTextWithHint("##prof_imp_path", "Import .pmp, .ttmp2, .zip, .mdl, .tex, .sklb, or .json...", ref _importFilePath, 512);
                ImGui.SameLine(0, 6f);
                if (ImGui.Button("Import & Merge##prof_imp_btn"))
                    ImportFileIntoProfileEditor(ctx);

                ImGui.SetNextItemWidth(-60f);
                ImGui.InputTextWithHint("Skin .tex##prof_skintex", "Optional custom skin diffuse .tex path on disk...", ref _glamourCustomSkinTexPath, 512);
                if (!string.IsNullOrWhiteSpace(_glamourCustomSkinTexPath))
                {
                    ImGui.SameLine(0, 6f);
                    if (ImGui.SmallButton("Clear##prof_clr_tex"))
                        _glamourCustomSkinTexPath = string.Empty;
                }

                if (_glamourCustomModFiles.Count > 0 || !string.IsNullOrWhiteSpace(_glamourBodyModSourceLabel))
                {
                    var srcTxt = string.IsNullOrWhiteSpace(_glamourBodyModSourceLabel) ? "Custom Mod" : _glamourBodyModSourceLabel;
                    ImGui.TextColored(new Vector4(0.58f, 0.88f, 1f, 1f),
                        $"Merged Mod Source: {srcTxt} ({_glamourCustomModFiles.Count} custom file override(s))");
                    ImGui.SameLine(0, 8f);
                    if (ImGui.SmallButton("Clear Files##prof_clr_files"))
                    {
                        _glamourCustomModFiles.Clear();
                        _glamourBodyModSourcePath = string.Empty;
                        _glamourBodyModSourceLabel = string.Empty;
                        _glamourActivePayload = null;
                    }
                }

                ImGui.Spacing();
                if (ImGui.Checkbox("Overwrite##prof_ovw", ref _overwriteOnImport))
                {
                    _config.OverwriteOnImport = _overwriteOnImport;
                    _pluginInterface.SavePluginConfig(_config);
                }
                ImGui.SameLine(0, 8f);
                if (ImGui.SmallButton("Pull Subject Bones##prof_pull_subj"))
                {
                    MergeBonesIntoProfileEditor(ctx.Rules, _overwriteOnImport);
                    _statusMessage = $"Merged {ctx.Rules.Count} subject bones into profile editor ({_glamourMergedBones.Count} total).";
                }
                if (_glamourMergedBones.Count > 0)
                {
                    ImGui.SameLine(0, 6f);
                    if (ImGui.SmallButton("Clear Bones##prof_clr_bones"))
                        _glamourMergedBones.Clear();

                    var bh = MathF.Min(110f, MathF.Max(34f, _glamourMergedBones.Count * 20f + 8f));
                    if (ImGui.BeginChild("ProfMergedBonesList", new Vector2(-1, bh), true))
                    {
                        Guid? remId = null;
                        foreach (var r in _glamourMergedBones)
                        {
                            ImGui.PushID($"pmb_{r.Id}");
                            if (ImGui.SmallButton("x"))
                                remId = r.Id;
                            ImGui.SameLine(0, 6f);
                            ImGui.TextUnformatted($"{r.BoneName} -> {r.ParentBoneName}");
                            ImGui.SameLine(0, 6f);
                            ImGui.TextDisabled($"[{r.SourceMod} / {r.Category}]");
                            ImGui.PopID();
                        }
                        if (remId is Guid rid)
                            _glamourMergedBones.RemoveAll(b => b.Id == rid);
                        ImGui.EndChild();
                    }
                }
            }

            ImGui.Spacing();
            ImGui.Separator();

            if (ImGui.Button("Save / Overwrite Profile##prof_save"))
            {
                var saved = SaveOrOverwriteCurrentGlamourerProfile(ctx, liveObj);
                if (saved is not null)
                {
                    var targets = FindAllLiveActorsForSavedProfile(saved, liveObj);
                    if (targets.Count > 0)
                    {
                        var lastMsg = string.Empty;
                        foreach (var targetLive in targets)
                        {
                            var (_, msg) = _penumbraGlamourerIpc.ApplyGlamourerDesignToNpc(targetLive.ObjectIndex, targetLive.Name.TextValue, saved);
                            lastMsg = msg;
                        }
                        var primaryTarget = targets[0];
                        _statusMessage = $"Saved '{saved.ProfileName}' & swapped live NPC '{primaryTarget.Name.TextValue}' — {lastMsg}";
                    }
                }
            }

            ImGui.SameLine();
            if (ImGui.Button("Apply to Target NPC##prof_inject"))
            {
                if (liveObj is null)
                {
                    _statusMessage = "Target NPC is not currently spawned. Click 'Save / Overwrite Profile' so it auto-applies when they appear.";
                }
                else
                {
                    var previewProfile = BuildGlamourerProfileFromEditor(ctx, liveObj);
                    var (_, msg) = _penumbraGlamourerIpc.ApplyGlamourerDesignToNpc(liveObj.ObjectIndex, liveObj.Name.TextValue, previewProfile);
                    _statusMessage = msg;
                }
            }

            if (liveObj is not null)
            {
                ImGui.SameLine();
                if (ImGui.Button("Revert Target##prof_rev"))
                {
                    var (_, msg) = _penumbraGlamourerIpc.RevertDemiHumanToNative(liveObj.ObjectIndex, liveObj.Name.TextValue);
                    _statusMessage = msg;
                }
            }

            ImGui.EndChild();
        }

        ImGui.SameLine();

        if (ImGui.BeginChild("SavedNpcProfilesPane", new Vector2(0, -1), true))
        {
            var mergedEntries = BuildMergedSavedProfiles();

            ImGui.TextColored(new Vector4(0.55f, 0.82f, 1f, 1f), $"Saved NPC Profiles ({mergedEntries.Count})");
            ImGui.SetNextItemWidth(-1);
            ImGui.InputTextWithHint("##prof_search", "Filter saved profiles by NPC or type...", ref _glamourProfileSearch, 64);
            ImGui.Separator();

            if (mergedEntries.Count == 0)
            {
                ImGui.TextDisabled("No saved NPC profiles yet.\n\nPick a Glamourer design or Human Base on the left and click Save / Overwrite Profile.");
            }
            else if (ImGui.BeginChild("SavedNpcProfilesScroll", new Vector2(0, -1), false))
            {
                string? deleteDesignId = null;
                ActorBoneProfile? deleteBoneProfile = null;
                var configDirty = false;
                var pq = _glamourProfileSearch.Trim();

                foreach (var entry in mergedEntries)
                {
                    var hasDes = entry.DesignProfile is not null && !string.IsNullOrWhiteSpace(entry.DesignProfile.DesignData);
                    var hasBody = entry.DesignProfile is { InjectBodyModelAndBones: true } ||
                                  entry.DesignProfile is { CustomModFileOverrides.Count: > 0 } ||
                                  (entry.DesignProfile is not null && !string.IsNullOrWhiteSpace(entry.DesignProfile.CustomSkinTexPath));
                    var hasBones = (entry.BoneProfile?.Rules.Count ?? 0) > 0 || (entry.DesignProfile?.BoneRules.Count ?? 0) > 0;
                    var swapCount = entry.DesignProfile is not null && !entry.DesignProfile.TranslateNativeMotionsToHuman
                        ? entry.DesignProfile.ParentBoneDatapathSwaps.Count(s => s.Enabled)
                        : 0;

                    var badgeParts = new List<string>(4);
                    if (hasDes) badgeParts.Add("Design");
                    if (hasBody) badgeParts.Add("Body");
                    if (hasBones) badgeParts.Add("Bones");
                    if (swapCount > 0) badgeParts.Add("Swaps");
                    if (badgeParts.Count == 0) badgeParts.Add("Profile");
                    var typeBadge = $"[{string.Join(" + ", badgeParts)}]";

                    if (!string.IsNullOrEmpty(pq) &&
                        !entry.DisplayName.Contains(pq, StringComparison.OrdinalIgnoreCase) &&
                        !entry.ActorPattern.Contains(pq, StringComparison.OrdinalIgnoreCase) &&
                        !typeBadge.Contains(pq, StringComparison.OrdinalIgnoreCase) &&
                        !(entry.ModelId > 0 && entry.ModelId.ToString().Contains(pq, StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }

                    ImGui.PushID($"mprof_{entry.Key}");

                    var auto = (entry.DesignProfile?.AutoApply ?? false) || (entry.BoneProfile?.AutoApplyOnLoad ?? false);
                    if (ImGui.Checkbox("##auto", ref auto))
                    {
                        if (entry.DesignProfile is not null)
                        {
                            entry.DesignProfile.AutoApply = auto;
                            entry.DesignProfile.UpdatedAt = DateTimeOffset.UtcNow;
                        }
                        if (entry.BoneProfile is not null)
                            entry.BoneProfile.AutoApplyOnLoad = auto;
                        configDirty = true;
                        _penumbraGlamourerIpc.InvalidateGlamourerProfileCache();
                    }
                    if (ImGui.IsItemHovered())
                        ImGui.SetTooltip("Auto-Apply when this NPC spawns or enters a cutscene.");

                    ImGui.SameLine();
                    var isExpanded = string.Equals(_expandedSavedProfileKey, entry.Key, StringComparison.Ordinal);
                    var isEditing = entry.DesignProfile is not null &&
                        string.Equals(_glamourEditingId, entry.DesignProfile.Id, StringComparison.OrdinalIgnoreCase);
                    if (ImGui.Selectable($"{entry.DisplayName}  {typeBadge}##sel", isEditing || isExpanded))
                    {
                        if (entry.DesignProfile is not null)
                        {
                            LoadGlamourerProfileIntoEditor(entry.DesignProfile, entry.BoneProfile);
                            RefreshDetectedBodyKitFromIpc(liveObj?.ObjectIndex ?? -1);
                        }
                        else
                        {
                            LoadBoneProfileIntoEditor(entry.BoneProfile!, ctx);
                        }
                    }

                    var matchText = string.IsNullOrWhiteSpace(entry.ActorPattern)
                        ? $"Model #{entry.ModelId}"
                        : entry.ActorPattern;
                    var summaryParts = new List<string> { $"Match: {matchText}" };
                    if (entry.ModelId > 0)
                        summaryParts.Add($"ID {entry.ModelId}");
                    var boneCount = Math.Max(entry.BoneProfile?.Rules.Count ?? 0, entry.DesignProfile?.BoneRules.Count ?? 0);
                    if (boneCount > 0)
                        summaryParts.Add($"{boneCount} bones");
                    if (entry.DesignProfile is not null)
                    {
                        summaryParts.Add(entry.DesignProfile.TargetHumanBaseCode);
                        summaryParts.Add(entry.DesignProfile.TranslateNativeMotionsToHuman ? "Demi-Human Anims" : "Human Anims");
                        if (!string.IsNullOrWhiteSpace(entry.DesignProfile.BodyModKit) &&
                            !string.Equals(entry.DesignProfile.BodyModKit, "Auto", StringComparison.OrdinalIgnoreCase))
                        {
                            summaryParts.Add(entry.DesignProfile.BodyModKit);
                        }
                        if (entry.DesignProfile.CustomModFileOverrides.Count > 0)
                            summaryParts.Add($"{entry.DesignProfile.CustomModFileOverrides.Count} files");
                        if (swapCount > 0)
                            summaryParts.Add($"{swapCount} datapath swap(s)");
                        if (!string.IsNullOrWhiteSpace(entry.DesignProfile.CustomSkinTexPath))
                            summaryParts.Add("Custom .tex");
                        if (entry.DesignProfile.FormScope == GlamourerFormScope.HumanoidOnly)
                            summaryParts.Add("Humanoid Only");
                        else if (entry.DesignProfile.FormScope == GlamourerFormScope.NonHumanoidOnly)
                            summaryParts.Add("Non-Humanoid Only");
                        if (!entry.DesignProfile.ApplyToEventNpcs ||
                            !entry.DesignProfile.ApplyToBattleNpcs ||
                            !entry.DesignProfile.ApplyToCutsceneActors ||
                            !entry.DesignProfile.ApplyToPlayers)
                        {
                            var allowedTypes = new List<string>(4);
                            if (entry.DesignProfile.ApplyToEventNpcs) allowedTypes.Add("Event");
                            if (entry.DesignProfile.ApplyToBattleNpcs) allowedTypes.Add("Battle");
                            if (entry.DesignProfile.ApplyToCutsceneActors) allowedTypes.Add("Cutscene");
                            if (entry.DesignProfile.ApplyToPlayers) allowedTypes.Add("Player");
                            summaryParts.Add(allowedTypes.Count > 0 ? string.Join("/", allowedTypes) : "No Actor Types");
                        }
                    }
                    ImGui.TextDisabled(string.Join(" · ", summaryParts));

                    if (ImGui.SmallButton(isExpanded ? "Hide##vw" : "View##vw"))
                        _expandedSavedProfileKey = isExpanded ? string.Empty : entry.Key;

                    ImGui.SameLine();
                    if (ImGui.SmallButton("Edit##ed"))
                    {
                        if (entry.DesignProfile is not null)
                        {
                            LoadGlamourerProfileIntoEditor(entry.DesignProfile, entry.BoneProfile);
                            RefreshDetectedBodyKitFromIpc(liveObj?.ObjectIndex ?? -1);
                        }
                        else if (entry.BoneProfile is not null)
                        {
                            LoadBoneProfileIntoEditor(entry.BoneProfile, ctx);
                        }
                    }

                    var applyTargets = entry.DesignProfile is not null
                        ? FindAllLiveActorsForSavedProfile(entry.DesignProfile, liveObj)
                        : (liveObj is not null ? [liveObj] : new List<IGameObject>());
                    if (applyTargets.Count > 0)
                    {
                        ImGui.SameLine();
                        if (ImGui.SmallButton("Apply##inj"))
                        {
                            var messages = new List<string>();
                            var rulesToApply = entry.BoneProfile?.Rules is { Count: > 0 } bpRules
                                ? bpRules
                                : entry.DesignProfile?.BoneRules;
                            foreach (var target in applyTargets)
                            {
                                if (entry.DesignProfile is not null)
                                {
                                    var profileToApply = entry.DesignProfile.Clone();
                                    if (rulesToApply is { Count: > 0 })
                                        profileToApply.BoneRules = rulesToApply.Select(r => r.Clone()).ToList();

                                    var (_, msg) = _penumbraGlamourerIpc.ApplyGlamourerDesignToNpc(target.ObjectIndex, target.Name.TextValue, profileToApply);
                                    if (messages.Count == 0)
                                        messages.Add(msg);
                                }
                                else if (rulesToApply is { Count: > 0 })
                                {
                                    _boneInjector.AddOrMergeRules(target, rulesToApply, true);
                                }
                            }
                            if (rulesToApply is { Count: > 0 })
                                messages.Insert(0, $"{rulesToApply.Count} bones");
                            _statusMessage = messages.Count > 0 ? string.Join(" | ", messages) : $"Applied '{entry.DisplayName}'.";
                        }
                    }

                    ImGui.SameLine();
                    if (ImGui.SmallButton("Remove##del"))
                    {
                        if (entry.DesignProfile is not null)
                            deleteDesignId = entry.DesignProfile.Id;
                        if (entry.BoneProfile is not null)
                            deleteBoneProfile = entry.BoneProfile;
                    }

                    if (isExpanded)
                    {
                        ImGui.Spacing();
                        ImGui.Indent(12f);
                        var viewRules = entry.BoneProfile?.Rules ?? entry.DesignProfile?.BoneRules;
                        var parentBoneOptions = BuildParentBoneOptions(ctx, viewRules);

                        if (entry.DesignProfile is not null)
                        {
                            var dp = entry.DesignProfile;
                            var kitDisplay = string.IsNullOrWhiteSpace(dp.BodyModKit) || string.Equals(dp.BodyModKit, "Auto", StringComparison.OrdinalIgnoreCase)
                                ? (PenumbraGlamourerIpc.IsMaleHumanBaseCode(dp.TargetHumanBaseCode) ? "TBSE (Auto)" : "Bibo+ (Auto)")
                                : dp.BodyModKit;
                            ImGui.TextDisabled($"Human Base: {dp.TargetHumanBaseCode} · Body: {kitDisplay}");
                            if (!string.IsNullOrWhiteSpace(dp.CustomSkinTexPath))
                                ImGui.TextDisabled($"Skin .tex: {dp.CustomSkinTexPath}");
                            if (dp.CustomModFileOverrides.Count > 0)
                                ImGui.TextDisabled($"Custom Asset Overrides: {dp.CustomModFileOverrides.Count} ({dp.BodyModSourceLabel})");

                            if (!string.IsNullOrWhiteSpace(dp.DesignData))
                            {
                                var (_, dSum) = _penumbraGlamourerIpc.ValidateGlamourerDesign(dp.DesignData);
                                ImGui.TextColored(new Vector4(0.86f, 0.72f, 1f, 1f), "Saved Design:");
                                ImGui.TextWrapped(dSum);
                            }

                            void SyncAndAutoRedrawProfile(string statusText)
                            {
                                dp.UpdatedAt = DateTimeOffset.UtcNow;
                                if (string.Equals(_glamourEditingId, dp.Id, StringComparison.OrdinalIgnoreCase))
                                {
                                    _glamourApplyEventNpcs = dp.ApplyToEventNpcs;
                                    _glamourApplyBattleNpcs = dp.ApplyToBattleNpcs;
                                    _glamourApplyCutsceneActors = dp.ApplyToCutsceneActors;
                                    _glamourApplyPlayers = dp.ApplyToPlayers;
                                    _glamourFormScopeIdx = Math.Clamp((int)dp.FormScope, 0, GlamourerFormScopeLabels.Length - 1);
                                    _glamourTranslateNativeMotions = dp.TranslateNativeMotionsToHuman;
                                    _glamourParentBoneDatapathSwaps = dp.ParentBoneDatapathSwaps.Select(s => s.Clone()).ToList();
                                }
                                configDirty = true;
                                _penumbraGlamourerIpc.InvalidateGlamourerProfileCache();

                                if (applyTargets.Count > 0)
                                {
                                    var rulesToApply = entry.BoneProfile?.Rules is { Count: > 0 } bpRules
                                        ? bpRules
                                        : dp.BoneRules;
                                    var lastMsg = string.Empty;
                                    foreach (var target in applyTargets)
                                    {
                                        var (_, liveMc) = _penumbraGlamourerIpc.GetLiveActorIdentity(target);
                                        if (!IsLiveObjectAllowedByGlamourerScope(target, liveMc, dp))
                                        {
                                            var (_, revMsg) = _penumbraGlamourerIpc.RevertDemiHumanToNative(target.ObjectIndex, target.Name.TextValue);
                                            lastMsg = revMsg;
                                            continue;
                                        }

                                        var profileToApply = dp.Clone();
                                        if (rulesToApply is { Count: > 0 })
                                            profileToApply.BoneRules = rulesToApply.Select(r => r.Clone()).ToList();
                                        var (_, msg) = _penumbraGlamourerIpc.ApplyGlamourerDesignToNpc(
                                            target.ObjectIndex,
                                            target.Name.TextValue,
                                            profileToApply,
                                            forceRedraw: true);
                                        lastMsg = msg;
                                    }
                                    _statusMessage = string.IsNullOrWhiteSpace(lastMsg) ? statusText : $"{statusText} — {lastMsg}";
                                }
                                else
                                {
                                    _statusMessage = statusText;
                                }
                            }

                            ImGui.Spacing();
                            ImGui.TextColored(new Vector4(0.55f, 0.82f, 1f, 1f), "Applies To:");
                            ImGui.SameLine(0, 8f);
                            var evNpc = dp.ApplyToEventNpcs;
                            if (ImGui.Checkbox("Event NPC##sp_ev", ref evNpc))
                            {
                                dp.ApplyToEventNpcs = evNpc;
                                SyncAndAutoRedrawProfile($"Updated Event NPC filter on '{dp.ProfileName}'.");
                            }
                            ImGui.SameLine(0, 8f);
                            var btNpc = dp.ApplyToBattleNpcs;
                            if (ImGui.Checkbox("Battle NPC##sp_bt", ref btNpc))
                            {
                                dp.ApplyToBattleNpcs = btNpc;
                                SyncAndAutoRedrawProfile($"Updated Battle NPC filter on '{dp.ProfileName}'.");
                            }
                            ImGui.SameLine(0, 8f);
                            var cutNpc = dp.ApplyToCutsceneActors;
                            if (ImGui.Checkbox("Cutscene##sp_cut", ref cutNpc))
                            {
                                dp.ApplyToCutsceneActors = cutNpc;
                                SyncAndAutoRedrawProfile($"Updated Cutscene filter on '{dp.ProfileName}'.");
                            }
                            ImGui.SameLine(0, 8f);
                            var pcNpc = dp.ApplyToPlayers;
                            if (ImGui.Checkbox("Player##sp_pc", ref pcNpc))
                            {
                                dp.ApplyToPlayers = pcNpc;
                                SyncAndAutoRedrawProfile($"Updated Player filter on '{dp.ProfileName}'.");
                            }

                            var scopeIdx = Math.Clamp((int)dp.FormScope, 0, GlamourerFormScopeLabels.Length - 1);
                            ImGui.TextColored(new Vector4(0.55f, 0.82f, 1f, 1f), "Form Scope:");
                            ImGui.SameLine(0, 8f);
                            ImGui.SetNextItemWidth(160f);
                            if (ImGui.Combo("##sp_fscope", ref scopeIdx, GlamourerFormScopeLabels, GlamourerFormScopeLabels.Length))
                            {
                                dp.FormScope = (GlamourerFormScope)scopeIdx;
                                SyncAndAutoRedrawProfile($"Set form scope to {GlamourerFormScopeLabels[scopeIdx]} on '{dp.ProfileName}'.");
                            }

                            ImGui.Spacing();
                            ImGui.TextColored(new Vector4(0.55f, 0.82f, 1f, 1f), "Animations:");
                            ImGui.SameLine(0, 8f);
                            var useDemiAnims = dp.TranslateNativeMotionsToHuman;
                            if (ImGui.RadioButton("Demi-Human Animations##sp_anim_demi", useDemiAnims) && !useDemiAnims)
                            {
                                dp.TranslateNativeMotionsToHuman = true;
                                SyncAndAutoRedrawProfile($"Switched '{dp.ProfileName}' to Demi-Human Animations.");
                            }
                            ImGui.SameLine(0, 10f);
                            if (ImGui.RadioButton("Human Animations##sp_anim_human", !useDemiAnims) && useDemiAnims)
                            {
                                dp.TranslateNativeMotionsToHuman = false;
                                SyncAndAutoRedrawProfile($"Switched '{dp.ProfileName}' to Human Animations.");
                            }
                            DrawHelpTooltip(
                                "Animation Mode",
                                "Demi-Human Animations translates the NPC's native and cutscene animations onto the Human rig (Datapath Race Swapper disabled).\nHuman Animations uses normal Human animations and enables the Datapath Race Swapper.");

                            ImGui.Spacing();
                            var datapathDisabled = dp.TranslateNativeMotionsToHuman;
                            ImGui.BeginDisabled(datapathDisabled);

                            var activeRaceSwap = dp.ParentBoneDatapathSwaps
                                .LastOrDefault(s => s.Enabled && !string.IsNullOrWhiteSpace(s.TargetRaceCode));
                            var activeRaceIdx = activeRaceSwap is not null
                                ? Array.FindIndex(HumanBases, h => string.Equals(h.Code, activeRaceSwap.TargetRaceCode, StringComparison.OrdinalIgnoreCase))
                                : -1;
                            var comboIdx = activeRaceIdx >= 0 ? activeRaceIdx + 1 : 0;

                            ImGui.TextColored(new Vector4(0.95f, 0.78f, 0.40f, 1f), "Datapath Race Swapper:");
                            ImGui.SetNextItemWidth(260f);
                            if (ImGui.Combo("##pb_race_select", ref comboIdx, SwapRaceDropdownLabels, SwapRaceDropdownLabels.Length))
                            {
                                if (comboIdx <= 0)
                                {
                                    dp.ParentBoneDatapathSwaps.Clear();
                                    SyncAndAutoRedrawProfile($"Cleared datapath race swap on '{dp.ProfileName}'.");
                                }
                                else
                                {
                                    var raceEntry = HumanBases[comboIdx - 1];
                                    dp.ParentBoneDatapathSwaps.Clear();
                                    dp.ParentBoneDatapathSwaps.Add(new ParentBoneDatapathSwap
                                    {
                                        ParentBoneName = "j_sebo_c",
                                        TargetRaceCode = raceEntry.Code,
                                        Enabled = true,
                                    });
                                    SyncAndAutoRedrawProfile($"Applied {SwapRaceDropdownLabels[comboIdx]} datapath swap on '{dp.ProfileName}'.");
                                }
                            }

                            ImGui.EndDisabled();
                            if (datapathDisabled)
                            {
                                ImGui.SameLine(0, 8f);
                                ImGui.TextDisabled("(Select Human Animations to use)");
                            }
                        }

                        if (viewRules is { Count: > 0 })
                        {
                            ImGui.Spacing();
                            ImGui.TextColored(new Vector4(0.45f, 0.85f, 0.98f, 1f), $"Saved Subject Bones ({viewRules.Count}):");
                            ImGui.SameLine(0, 8f);
                            if (ImGui.SmallButton("Load onto Active Subject##load_bones"))
                            {
                                ReplaceInActiveContext(ctx, viewRules);
                                _injectedBoneContextKeys.Add(ctx.ContextKey);
                                _assetLoader.InvalidateCache();
                                _statusMessage = $"Loaded {viewRules.Count} saved bone rules onto {ctx.DisplayName}.";
                            }

                            var listH = MathF.Min(150f, MathF.Max(34f, viewRules.Count * 24f + 10f));
                            if (ImGui.BeginChild($"BoneRulesView_{entry.Key}", new Vector2(-1, listH), true))
                            {
                                Guid? removeRuleId = null;
                                foreach (var rule in viewRules)
                                {
                                    ImGui.PushID(rule.Id.ToString());
                                    if (ImGui.SmallButton("x"))
                                        removeRuleId = rule.Id;
                                    ImGui.SameLine(0, 6f);
                                    ImGui.TextUnformatted($"{rule.BoneName} ->");
                                    ImGui.SameLine(0, 4f);
                                    ImGui.SetNextItemWidth(130f);
                                    if (ImGui.BeginCombo("##rule_parent_combo", rule.ParentBoneName))
                                    {
                                        foreach (var boneOpt in parentBoneOptions)
                                        {
                                            var sel = string.Equals(rule.ParentBoneName, boneOpt, StringComparison.OrdinalIgnoreCase);
                                            if (ImGui.Selectable($"{boneOpt}##rpo", sel))
                                            {
                                                rule.ParentBoneName = boneOpt;
                                                var pairedRule = entry.DesignProfile?.BoneRules.FirstOrDefault(r =>
                                                    r.Id == rule.Id || string.Equals(r.BoneName, rule.BoneName, StringComparison.OrdinalIgnoreCase));
                                                if (pairedRule is not null && !ReferenceEquals(pairedRule, rule))
                                                    pairedRule.ParentBoneName = boneOpt;
                                                var pairedBpRule = entry.BoneProfile?.Rules.FirstOrDefault(r =>
                                                    r.Id == rule.Id || string.Equals(r.BoneName, rule.BoneName, StringComparison.OrdinalIgnoreCase));
                                                if (pairedBpRule is not null && !ReferenceEquals(pairedBpRule, rule))
                                                    pairedBpRule.ParentBoneName = boneOpt;
                                                if (entry.DesignProfile is not null)
                                                    entry.DesignProfile.UpdatedAt = DateTimeOffset.UtcNow;
                                                configDirty = true;
                                            }
                                        }
                                        ImGui.EndCombo();
                                    }
                                    ImGui.SameLine(0, 6f);
                                    ImGui.TextDisabled($"[{rule.SourceMod} / {rule.Category}]");
                                    ImGui.PopID();
                                }
                                if (removeRuleId is Guid rid)
                                {
                                    entry.BoneProfile?.Rules.RemoveAll(r => r.Id == rid);
                                    entry.DesignProfile?.BoneRules.RemoveAll(r => r.Id == rid);
                                    configDirty = true;
                                }
                                ImGui.EndChild();
                            }
                        }

                        ImGui.Unindent(12f);
                    }

                    ImGui.Separator();
                    ImGui.PopID();
                }

                if (!string.IsNullOrEmpty(deleteDesignId))
                {
                    _config.GlamourerProfiles.RemoveAll(p => string.Equals(p.Id, deleteDesignId, StringComparison.OrdinalIgnoreCase));
                    if (string.Equals(_glamourEditingId, deleteDesignId, StringComparison.OrdinalIgnoreCase))
                        _glamourEditingId = string.Empty;
                    configDirty = true;
                    _penumbraGlamourerIpc.InvalidateGlamourerProfileCache();
                }

                if (deleteBoneProfile is not null)
                {
                    _boneInjector.RemoveSavedProfile(deleteBoneProfile);
                    configDirty = true;
                }

                if (!string.IsNullOrEmpty(deleteDesignId) || deleteBoneProfile is not null)
                {
                    _expandedSavedProfileKey = string.Empty;
                    _assetLoader.InvalidateCache();
                    _statusMessage = "Removed saved NPC profile.";
                }

                if (configDirty)
                    _pluginInterface.SavePluginConfig(_config);

                ImGui.EndChild();
            }

            ImGui.EndChild();
        }
    }

    private void RefreshDetectedBodyKitFromIpc(int objectIndex = -1)
    {
        var hb = HumanBases[Math.Clamp(_glamourHumanBaseIndex, 0, HumanBases.Length - 1)];
        var (kit, source) = _penumbraGlamourerIpc.DetectPenumbraActiveBodyKit(hb.Code, objectIndex, _glamourDesignData);
        _glamourDetectedBodyKit = kit;
        _glamourDetectedBodySource = source;
        var idx = Array.FindIndex(ProfileBodyKitKeys, k => string.Equals(k, kit, StringComparison.OrdinalIgnoreCase));
        _glamourBodyKitIndex = idx >= 0 ? idx : 0;
    }

    private void SeedBonesFromDetectedBodyKitIfEmpty(InspectionContext ctx)
    {
        if (_glamourMergedBones.Count > 0)
            return;

        var hb = HumanBases[Math.Clamp(_glamourHumanBaseIndex, 0, HumanBases.Length - 1)];
        var isMale = string.Equals(hb.Gender, "Male", StringComparison.OrdinalIgnoreCase);
        var preset = ResolvePresetFromKitName(_glamourDetectedBodyKit, isMale);
        var packRes = _importer.ImportFromModPack(ResolvePackIdFromPreset(preset));
        var seeded = BuildCombinedBodyModRules(ctx, packRes.Success ? packRes.ImportedRules : ctx.Rules);
        if (seeded.Count > 0)
            _glamourMergedBones = seeded.Select(r => r.Clone()).ToList();
    }

    private void PopulateEditorFromContext(InspectionContext ctx, IGameObject? liveObj)
    {
        var cleanName = NormalizeProfileKeyName(ctx.DisplayName);
        var match = _config.GlamourerProfiles.FirstOrDefault(p => MatchesActorForProfile(cleanName, ctx.ModelId, p));
        var (dp, sk) = InferNativeDataAndSkeleton(ctx);

        if (match is not null)
        {
            LoadGlamourerProfileIntoEditor(match);
            if (string.IsNullOrWhiteSpace(_glamourNativeDataPath) && !string.IsNullOrWhiteSpace(dp))
                _glamourNativeDataPath = dp;
            if (string.IsNullOrWhiteSpace(_glamourNativeSkeletonPath) && !string.IsNullOrWhiteSpace(sk))
                _glamourNativeSkeletonPath = sk;
            if (_glamourMergedBones.Count == 0 && ctx.Rules.Count > 0)
                MergeBonesIntoProfileEditor(ctx.Rules, overwrite: false);
            RefreshDetectedBodyKitFromIpc(liveObj?.ObjectIndex ?? -1);
            _statusMessage = $"Loaded existing profile '{match.ProfileName}' into editor.";
            return;
        }

        _glamourEditingId = string.Empty;
        _glamourProfileName = cleanName;
        _glamourActorPattern = cleanName;
        _glamourModelId = (int)ctx.ModelId;
        _glamourHumanBaseIndex = _selectedHumanBaseIndex;
        _glamourNativeDataPath = dp;
        _glamourNativeSkeletonPath = sk;
        _glamourBodyModSourcePath = string.Empty;
        _glamourBodyModSourceLabel = string.Empty;
        _glamourCustomSkinTexPath = string.Empty;
        _glamourCustomModFiles = _activeBodyModPayloads.GetValueOrDefault(ctx.ContextKey)?.ExtractedFilePathsByGamePath is { Count: > 0 } activeFiles
            ? new Dictionary<string, string>(activeFiles, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        _glamourMergedBones = ctx.Rules.Select(r => r.Clone()).ToList();
        _glamourParentBoneDatapathSwaps = [];
        _glamourActivePayload = _activeBodyModPayloads.GetValueOrDefault(ctx.ContextKey);
        _glamourDesignData = string.Empty;
        _glamourSourceDesignId = string.Empty;
        _glamourSourceDesignPath = string.Empty;
        _glamourAutoApply = true;
        _glamourApplyEventNpcs = true;
        _glamourApplyBattleNpcs = true;
        _glamourApplyCutsceneActors = true;
        _glamourApplyPlayers = true;
        _glamourFormScopeIdx = 0;
        _glamourApplyEquip = _config.DefaultApplyEquipment;
        _glamourApplyCust = _config.DefaultApplyCustomization;
        _glamourTranslateNativeMotions = true;
        _glamourBodyKitIndex = 0;

        if (liveObj is not null && _glamourModelId == 0)
        {
            var (_, liveMc) = _penumbraGlamourerIpc.GetLiveActorIdentity(liveObj);
            if (liveMc > 0)
                _glamourModelId = (int)liveMc;
        }

        RefreshDetectedBodyKitFromIpc(liveObj?.ObjectIndex ?? -1);
        _statusMessage = $"Populated NPC Profile Editor from {ctx.DisplayName}.";
    }

    private (string DataPath, string SkeletonPath) InferNativeDataAndSkeleton(InspectionContext ctx)
    {
        var rawSkel = (ctx.SkeletonPath ?? string.Empty).Replace('\\', '/').Trim();
        if (rawSkel.StartsWith("chara/", StringComparison.OrdinalIgnoreCase))
        {
            var skelIdx = rawSkel.IndexOf("/skeleton/", StringComparison.OrdinalIgnoreCase);
            var dp = skelIdx > 0 ? rawSkel[..skelIdx] : string.Empty;
            return (dp, rawSkel);
        }

        var code = (ctx.AssetCode ?? string.Empty).Trim().ToLowerInvariant();
        if (code.Length >= 5 && int.TryParse(code[1..5], out _))
        {
            var folder = code[0] switch
            {
                'd' => "demihuman",
                'm' => "monster",
                'c' => "human",
                _ => string.Empty,
            };
            if (!string.IsNullOrEmpty(folder))
            {
                var dp = $"chara/{folder}/{code[..5]}";
                var sk = $"{dp}/skeleton/base/b0001/skl_{code[..5]}b0001.sklb";
                return (dp, sk);
            }
        }

        return (string.Empty, string.Empty);
    }

    private void MergeBonesIntoProfileEditor(IEnumerable<BoneInjectionRule> incoming, bool overwrite)
    {
        foreach (var inc in incoming)
        {
            var idx = _glamourMergedBones.FindIndex(r =>
                string.Equals(r.BoneName, inc.BoneName, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
            {
                if (overwrite)
                    _glamourMergedBones[idx] = inc.Clone();
            }
            else
            {
                _glamourMergedBones.Add(inc.Clone());
            }
        }
    }

    private void ImportFileIntoProfileEditor(InspectionContext ctx)
    {
        var trimmedPath = _importFilePath.Trim('"').Trim();
        if (string.IsNullOrWhiteSpace(trimmedPath))
        {
            _statusMessage = "Enter a file path (.pmp, .ttmp2, .zip, .mdl, .tex, .sklb, or .json) to import.";
            return;
        }

        if (!System.IO.Path.IsPathRooted(trimmedPath) && !string.IsNullOrWhiteSpace(_config.LastImportDirectory))
            trimmedPath = System.IO.Path.Combine(_config.LastImportDirectory.Trim(), trimmedPath);

        var result = _importer.ImportFromFile(trimmedPath);
        if (!result.Success)
        {
            _statusMessage = result.Summary;
            return;
        }

        var parentDir = System.IO.Path.GetDirectoryName(trimmedPath);
        if (!string.IsNullOrWhiteSpace(parentDir) && !string.Equals(_config.LastImportDirectory, parentDir, StringComparison.OrdinalIgnoreCase))
        {
            _config.LastImportDirectory = parentDir;
            _pluginInterface.SavePluginConfig(_config);
        }

        if (result.ImportedRules.Count > 0)
        {
            var combined = BuildCombinedBodyModRules(ctx, result.ImportedRules);
            MergeBonesIntoProfileEditor(combined, _overwriteOnImport);
        }

        _glamourBodyModSourcePath = trimmedPath;
        _glamourBodyModSourceLabel = !string.IsNullOrWhiteSpace(result.SourceLabel)
            ? result.SourceLabel
            : System.IO.Path.GetFileNameWithoutExtension(trimmedPath);

        if (trimmedPath.EndsWith(".tex", StringComparison.OrdinalIgnoreCase) && File.Exists(trimmedPath))
            _glamourCustomSkinTexPath = trimmedPath;

        if (result.AssetPayload is not null)
        {
            _glamourActivePayload = result.AssetPayload;
            foreach (var kv in result.AssetPayload.ExtractedFilePathsByGamePath)
            {
                if (_overwriteOnImport || !_glamourCustomModFiles.ContainsKey(kv.Key))
                    _glamourCustomModFiles[kv.Key] = kv.Value;

                if (string.IsNullOrWhiteSpace(_glamourCustomSkinTexPath) &&
                    kv.Key.EndsWith("_d.tex", StringComparison.OrdinalIgnoreCase) &&
                    kv.Key.Contains("b0001", StringComparison.OrdinalIgnoreCase) &&
                    File.Exists(kv.Value))
                {
                    _glamourCustomSkinTexPath = kv.Value;
                }
            }
            _activeBodyModPayloads[ctx.ContextKey] = result.AssetPayload;
        }

        var detectedPreset = ResolveBodyModPresetFromName(trimmedPath, result.Summary);
        var detectedKitKey = detectedPreset switch
        {
            BodyModProportionPreset.Yas => "YAS",
            BodyModProportionPreset.Tbse => "TBSE",
            BodyModProportionPreset.BiboPlus => "Bibo+",
            BodyModProportionPreset.Ivcs2 => "IVCS2",
            BodyModProportionPreset.Gen3 => "Gen3",
            _ => "Auto",
        };
        var kitIdx = Array.FindIndex(ProfileBodyKitKeys, k => string.Equals(k, detectedKitKey, StringComparison.OrdinalIgnoreCase));
        if (kitIdx >= 0)
            _glamourBodyKitIndex = kitIdx;

        _statusMessage = $"Merged '{_glamourBodyModSourceLabel}' ({_glamourMergedBones.Count} bones, {_glamourCustomModFiles.Count} custom file(s)) into profile editor.";
    }

    private void LoadBoneProfileIntoEditor(ActorBoneProfile bp, InspectionContext ctx)
    {
        _glamourEditingId = string.Empty;
        _glamourProfileName = bp.ProfileName;
        _glamourActorPattern = bp.ActorNamePattern;
        _glamourModelId = (int)bp.ModelId;
        _glamourMergedBones = bp.Rules.Select(r => r.Clone()).ToList();
        _glamourParentBoneDatapathSwaps = [];
        var (dp, sk) = InferNativeDataAndSkeleton(ctx);
        if (string.IsNullOrWhiteSpace(_glamourNativeDataPath) && !string.IsNullOrWhiteSpace(dp))
            _glamourNativeDataPath = dp;
        if (string.IsNullOrWhiteSpace(_glamourNativeSkeletonPath) && !string.IsNullOrWhiteSpace(sk))
            _glamourNativeSkeletonPath = sk;
        _statusMessage = $"Loaded '{bp.ProfileName}' ({bp.Rules.Count} bone rules) into profile editor.";
    }

    private void UpsertUnifiedProfile(GlamourerNpcProfile profile, IReadOnlyList<BoneInjectionRule>? fallbackBones = null)
    {
        var existingIdx = _config.GlamourerProfiles.FindIndex(p =>
            (!string.IsNullOrWhiteSpace(profile.Id) && string.Equals(p.Id, profile.Id, StringComparison.OrdinalIgnoreCase)) ||
            (!string.IsNullOrWhiteSpace(profile.ActorNamePattern) && string.Equals(p.ActorNamePattern, profile.ActorNamePattern, StringComparison.OrdinalIgnoreCase)) ||
            (profile.ModelId > 0 && p.ModelId == profile.ModelId));

        if (existingIdx >= 0)
        {
            profile.Id = _config.GlamourerProfiles[existingIdx].Id;
            _config.GlamourerProfiles[existingIdx] = profile;
        }
        else
        {
            _config.GlamourerProfiles.Add(profile);
        }

        var bonesToSave = profile.BoneRules.Count > 0 ? profile.BoneRules : fallbackBones;
        if (bonesToSave is { Count: > 0 })
        {
            var actorKey = !string.IsNullOrWhiteSpace(profile.ActorNamePattern)
                ? profile.ActorNamePattern
                : profile.ProfileName;
            _boneInjector.SaveProfileForCatalogModel(actorKey, profile.ModelId, bonesToSave);
        }

        _pluginInterface.SavePluginConfig(_config);
        _penumbraGlamourerIpc.InvalidateGlamourerProfileCache();
        _assetLoader.InvalidateCache();
    }

    private static BodyModProportionPreset ResolvePresetFromKitName(string? kitName, bool isMaleBase)
    {
        var k = (kitName ?? string.Empty).Trim().ToLowerInvariant();
        if (k is "yas" or "yas (female)") return BodyModProportionPreset.Yas;
        if (k is "tbse" or "tbse (male)") return BodyModProportionPreset.Tbse;
        if (k is "bibo+" or "bibo") return BodyModProportionPreset.BiboPlus;
        if (k is "ivcs2" or "ivcs") return BodyModProportionPreset.Ivcs2;
        if (k is "gen3") return BodyModProportionPreset.Gen3;
        if (k is "vanilla" or "native") return BodyModProportionPreset.Native;
        return isMaleBase ? BodyModProportionPreset.Tbse : BodyModProportionPreset.BiboPlus;
    }

    private GlamourerNpcProfile BuildGlamourerProfileFromEditor(InspectionContext? ctx = null, IGameObject? liveObj = null)
    {
        var humanCode = HumanBases[Math.Clamp(_glamourHumanBaseIndex, 0, HumanBases.Length - 1)].Code;
        var nativeDp = _glamourNativeDataPath.Trim().Replace('\\', '/').TrimEnd('/');
        var nativeSk = _glamourNativeSkeletonPath.Trim().Replace('\\', '/');
        if ((string.IsNullOrWhiteSpace(nativeDp) || string.IsNullOrWhiteSpace(nativeSk)) && ctx is not null)
        {
            var (inferredDp, inferredSk) = InferNativeDataAndSkeleton(ctx);
            if (string.IsNullOrWhiteSpace(nativeDp)) nativeDp = inferredDp;
            if (string.IsNullOrWhiteSpace(nativeSk)) nativeSk = inferredSk;
        }

        var (detectedKit, _) = _penumbraGlamourerIpc.DetectPenumbraActiveBodyKit(
            humanCode,
            liveObj?.ObjectIndex ?? -1,
            _glamourDesignData);

        var kitKey = string.IsNullOrWhiteSpace(_glamourBodyModSourceLabel)
            ? detectedKit
            : ProfileBodyKitKeys[Math.Clamp(_glamourBodyKitIndex, 0, ProfileBodyKitKeys.Length - 1)];
        if (string.Equals(kitKey, "Auto", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(kitKey))
            kitKey = detectedKit;

        return new GlamourerNpcProfile
        {
            Id = string.IsNullOrWhiteSpace(_glamourEditingId) ? Guid.NewGuid().ToString("N")[..8] : _glamourEditingId,
            ProfileName = string.IsNullOrWhiteSpace(_glamourProfileName)
                ? (_glamourActorPattern.Trim().Length > 0 ? _glamourActorPattern.Trim() : $"NPC_{_glamourModelId}")
                : _glamourProfileName.Trim(),
            ActorNamePattern = _glamourActorPattern.Trim(),
            ModelId = (uint)Math.Max(0, _glamourModelId),
            TargetHumanBaseCode = humanCode,
            NativeAssetDataPath = nativeDp,
            NativeSkeletonPath = nativeSk,
            DesignData = _glamourDesignData.Trim(),
            AutoApply = _glamourAutoApply,
            ApplyToEventNpcs = _glamourApplyEventNpcs,
            ApplyToBattleNpcs = _glamourApplyBattleNpcs,
            ApplyToCutsceneActors = _glamourApplyCutsceneActors,
            ApplyToPlayers = _glamourApplyPlayers,
            FormScope = (GlamourerFormScope)Math.Clamp(_glamourFormScopeIdx, 0, GlamourerFormScopeLabels.Length - 1),
            ApplyEquipment = _glamourApplyEquip,
            ApplyCustomization = _glamourApplyCust,
            PreserveBonesAndAnimations = _config.GlamourerBoneSafeMode,
            CutsceneSafeMode = _config.GlamourerCutsceneSafeMode,
            TranslateNativeMotionsToHuman = _glamourTranslateNativeMotions,
            ForceHumanModelIdForDemiHuman = _config.GlamourerForceHumanModelId,
            InjectBodyModelAndBones = true,
            BodyModKit = kitKey,
            BodyModSourcePath = _glamourBodyModSourcePath.Trim(),
            BodyModSourceLabel = _glamourBodyModSourceLabel.Trim(),
            CustomSkinTexPath = _glamourCustomSkinTexPath.Trim(),
            CustomModFileOverrides = new Dictionary<string, string>(_glamourCustomModFiles, StringComparer.OrdinalIgnoreCase),
            BoneRules = _glamourMergedBones.Select(r => r.Clone()).ToList(),
            ParentBoneDatapathSwaps = _glamourParentBoneDatapathSwaps.Select(s => s.Clone()).ToList(),
            SourceDesignIdentifier = _glamourSourceDesignId,
            SourceDesignFilePath = _glamourSourceDesignPath,
            SyncWithGlamourerDesign = !string.IsNullOrWhiteSpace(_glamourSourceDesignId),
            UpdatedAt = DateTimeOffset.UtcNow,
        };
    }

    private List<IGameObject> FindAllLiveActorsForSavedProfile(GlamourerNpcProfile profile, IGameObject? preferredLiveObj)
    {
        var matches = new List<(int Score, IGameObject Obj)>();
        var seenAddresses = new HashSet<nint>();

        string? profileAssetCode = null;
        var probe = !string.IsNullOrWhiteSpace(profile.NativeAssetDataPath)
            ? profile.NativeAssetDataPath
            : profile.NativeSkeletonPath;
        if (!string.IsNullOrWhiteSpace(probe))
        {
            var slashParts = probe.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            foreach (var part in slashParts)
            {
                if (part.Length >= 5 && (part[0] == 'd' || part[0] == 'm') && int.TryParse(part.AsSpan(1, 4), out _))
                {
                    profileAssetCode = part[..5];
                    break;
                }
            }
        }

        void Consider(IGameObject? obj, int bonus)
        {
            if (obj is null || obj.Address == nint.Zero || obj.ObjectIndex == 0 || !seenAddresses.Add(obj.Address))
                return;

            var (resolvedName, mcId) = _penumbraGlamourerIpc.GetLiveActorIdentity(obj);
            var effectiveName = !string.IsNullOrWhiteSpace(resolvedName) ? resolvedName : obj.Name.TextValue;
            var matched = MatchesActorForProfile(effectiveName, mcId, profile);

            if (!matched && !string.IsNullOrWhiteSpace(profileAssetCode) && mcId > 0)
            {
                var liveCode = _penumbraGlamourerIpc.TryResolveModelCharaAssetCode(mcId);
                matched = string.Equals(liveCode, profileAssetCode, StringComparison.OrdinalIgnoreCase);
            }

            if (!matched || !IsLiveObjectAllowedByGlamourerScope(obj, mcId, profile))
                return;

            // Prioritize cutscene/GPose actors (ObjectIndex >= 200) over duplicate zone instances
            var score = (obj.ObjectIndex >= 200 ? 20 : 1) + bonus;
            if (!string.IsNullOrWhiteSpace(profile.ActorNamePattern) &&
                effectiveName.Contains(profile.ActorNamePattern, StringComparison.OrdinalIgnoreCase))
            {
                score += 5;
            }
            matches.Add((score, obj));
        }

        Consider(preferredLiveObj, 2);
        foreach (var obj in _objectTable)
            Consider(obj, 0);

        matches.Sort((a, b) => b.Score.CompareTo(a.Score));
        return matches.Select(m => m.Obj).ToList();
    }

    private GlamourerNpcProfile? SaveOrOverwriteCurrentGlamourerProfile(InspectionContext ctx, IGameObject? liveObj = null)
    {
        if (string.IsNullOrWhiteSpace(_glamourActorPattern) && _glamourModelId <= 0)
        {
            _statusMessage = "Enter an NPC Name Match or ModelChara ID before saving.";
            return null;
        }

        if (!string.IsNullOrWhiteSpace(_glamourDesignData) &&
            !_penumbraGlamourerIpc.ValidateGlamourerDesign(_glamourDesignData).Valid)
        {
            _statusMessage = "Invalid Glamourer Design payload (fix or click Clear Design).";
            return null;
        }

        var next = BuildGlamourerProfileFromEditor(ctx, liveObj);
        if (next.BoneRules.Count == 0)
        {
            var hb = HumanBases[Math.Clamp(_glamourHumanBaseIndex, 0, HumanBases.Length - 1)];
            var isMaleBase = string.Equals(hb.Gender, "Male", StringComparison.OrdinalIgnoreCase);
            var autoPreset = ResolvePresetFromKitName(next.BodyModKit, isMaleBase);
            var packRes = _importer.ImportFromModPack(ResolvePackIdFromPreset(autoPreset));
            var seeded = BuildCombinedBodyModRules(ctx, packRes.Success ? packRes.ImportedRules : ctx.Rules);
            if (seeded.Count > 0)
            {
                next.BoneRules = seeded.Select(r => r.Clone()).ToList();
                _glamourMergedBones = next.BoneRules.Select(r => r.Clone()).ToList();
            }
        }

        if (!PenumbraGlamourerIpc.HasAnyProfileEffect(next))
        {
            _statusMessage = "Select a Glamourer design, Human Base, or custom files before saving.";
            return null;
        }

        var existed = _config.GlamourerProfiles.Any(p =>
            (!string.IsNullOrWhiteSpace(_glamourEditingId) && string.Equals(p.Id, _glamourEditingId, StringComparison.OrdinalIgnoreCase)) ||
            (!string.IsNullOrWhiteSpace(next.ActorNamePattern) && string.Equals(p.ActorNamePattern, next.ActorNamePattern, StringComparison.OrdinalIgnoreCase)) ||
            (next.ModelId > 0 && p.ModelId == next.ModelId));

        UpsertUnifiedProfile(next);

        if (next.BoneRules.Count > 0 &&
            (ctx.IsCatalogModel || liveObj is null) &&
            MatchesActorForProfile(ctx.DisplayName, ctx.ModelId, next))
        {
            ReplaceInActiveContext(ctx, next.BoneRules);
            _injectedBoneContextKeys.Add(ctx.ContextKey);
        }

        if (_glamourActivePayload is not null)
            _activeBodyModPayloads[ctx.ContextKey] = _glamourActivePayload;

        _glamourEditingId = next.Id;
        _selectedHumanBaseIndex = _glamourHumanBaseIndex;
        RefreshDetectedBodyKitFromIpc(liveObj?.ObjectIndex ?? -1);
        _statusMessage = existed
            ? $"Overwrote NPC profile '{next.ProfileName}' ({next.TargetHumanBaseCode} · {next.BodyModKit})."
            : $"Saved new NPC profile '{next.ProfileName}' ({next.TargetHumanBaseCode} · {next.BodyModKit}).";
        return next;
    }

    private void LoadMatchingSavedGlamourerProfileIfAny(string actorName, uint modelId)
    {
        var match = _config.GlamourerProfiles.FirstOrDefault(p => MatchesActorForProfile(actorName, modelId, p));
        if (match is not null)
            LoadGlamourerProfileIntoEditor(match);
    }

    private void LoadGlamourerProfileIntoEditor(GlamourerNpcProfile profile, ActorBoneProfile? pairedBones = null)
    {
        _glamourEditingId = profile.Id;
        _glamourProfileName = profile.ProfileName;
        _glamourActorPattern = profile.ActorNamePattern;
        _glamourModelId = (int)profile.ModelId;
        _glamourNativeDataPath = profile.NativeAssetDataPath;
        _glamourNativeSkeletonPath = profile.NativeSkeletonPath;
        _glamourBodyModSourcePath = profile.BodyModSourcePath;
        _glamourBodyModSourceLabel = profile.BodyModSourceLabel;
        _glamourCustomSkinTexPath = profile.CustomSkinTexPath;
        _glamourCustomModFiles = profile.CustomModFileOverrides is not null
            ? new Dictionary<string, string>(profile.CustomModFileOverrides, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var sourceBones = profile.BoneRules is { Count: > 0 }
            ? profile.BoneRules
            : pairedBones?.Rules;
        _glamourMergedBones = sourceBones?.Select(r => r.Clone()).ToList() ?? [];
        _glamourParentBoneDatapathSwaps = profile.ParentBoneDatapathSwaps?.Select(s => s.Clone()).ToList() ?? [];

        var hbIdx = Array.FindIndex(HumanBases, h => string.Equals(h.Code, profile.TargetHumanBaseCode, StringComparison.OrdinalIgnoreCase));
        _glamourHumanBaseIndex = hbIdx >= 0 ? hbIdx : 0;

        _glamourDesignData = profile.DesignData;
        _glamourSourceDesignId = profile.SourceDesignIdentifier;
        _glamourSourceDesignPath = profile.SourceDesignFilePath;
        _glamourAutoApply = profile.AutoApply;
        _glamourApplyEventNpcs = profile.ApplyToEventNpcs;
        _glamourApplyBattleNpcs = profile.ApplyToBattleNpcs;
        _glamourApplyCutsceneActors = profile.ApplyToCutsceneActors;
        _glamourApplyPlayers = profile.ApplyToPlayers;
        _glamourFormScopeIdx = Math.Clamp((int)profile.FormScope, 0, GlamourerFormScopeLabels.Length - 1);
        _glamourApplyEquip = profile.ApplyEquipment;
        _glamourApplyCust = profile.ApplyCustomization;
        _glamourTranslateNativeMotions = profile.TranslateNativeMotionsToHuman;
        var kitIdx = Array.FindIndex(ProfileBodyKitKeys, k => string.Equals(k, profile.BodyModKit, StringComparison.OrdinalIgnoreCase));
        _glamourBodyKitIndex = kitIdx >= 0 ? kitIdx : 0;
        RefreshDetectedBodyKitFromIpc();
    }

    private static List<string> BuildParentBoneOptions(InspectionContext ctx, IReadOnlyList<BoneInjectionRule>? rules)
    {
        var list = new List<string>(CanonicalParentBones.Length + 16);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string? name)
        {
            var trimmed = name?.Trim();
            if (!string.IsNullOrEmpty(trimmed) && seen.Add(trimmed))
                list.Add(trimmed);
        }

        foreach (var b in CanonicalParentBones)
            Add(b);

        if (ctx.Snapshot?.Bones is not null)
        {
            foreach (var b in ctx.Snapshot.Bones)
                Add(b.Name);
        }

        if (rules is not null)
        {
            foreach (var r in rules)
            {
                Add(r.ParentBoneName);
                Add(r.BoneName);
            }
        }

        return list;
    }

}
