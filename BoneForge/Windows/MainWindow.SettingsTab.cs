using System.Numerics;
using BoneForge.Models;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Objects.Types;

namespace BoneForge.Windows;

public sealed partial class MainWindow
{
    private void DrawSettingsTab(IGameObject? liveObj)
    {
        var changed = false;

        ImGui.TextColored(new Vector4(0.55f, 0.82f, 1f, 1f), "Boneforge General & Plugin Integration Settings");
        ImGui.SameLine();
        if (ImGui.SmallButton("Refresh All IPC##set_refresh_ipc"))
        {
            _penumbraGlamourerIpc.RefreshAvailability();
            _cplusIpc.RefreshAvailability();
            _statusMessage = "Refreshed Penumbra, Glamourer, and Customize+ IPC status.";
        }

        ImGui.Separator();

        if (ImGui.BeginChild("SettingsScrollRegion", new Vector2(-1, -1), false))
        {
            var colW = MathF.Max(340f, (ImGui.GetContentRegionAvail().X - 10f) * 0.5f);

            // Left Column: BoneForge Core & UI
            if (ImGui.BeginChild("SettingsLeftCol", new Vector2(colW, 0), true))
            {
                ImGui.TextColored(new Vector4(0.58f, 0.90f, 0.68f, 1f), "BoneForge Core & UI");
                ImGui.Separator();

                var enableAutoProfiles = _config.EnableNpcProfileAutoApply;
                if (ImGui.Checkbox("Enable NPC Profile Auto-Apply##set_npc_auto", ref enableAutoProfiles))
                {
                    _config.EnableNpcProfileAutoApply = enableAutoProfiles;
                    changed = true;
                }
                DrawHelpTooltip("NPC Profile Auto-Apply", "Master switch for automatically applying saved NPC Profiles across zones, GPose, and cutscenes.");

                var autoBones = _config.AutoApplyEnabled;
                if (ImGui.Checkbox("Enable Skeleton Bone Auto-Injection##set_bone_auto", ref autoBones))
                {
                    _config.AutoApplyEnabled = autoBones;
                    changed = true;
                }
                DrawHelpTooltip("Bone Auto-Injection", "Automatically injects saved/profile skeleton bone rules onto live matching actors.");

                var demiAnim = _config.EnableDemiHumanAnimationTranslation;
                if (ImGui.Checkbox("Enable Demi-Human -> Human Animation Translation##set_demi_anim", ref demiAnim))
                {
                    _config.EnableDemiHumanAnimationTranslation = demiAnim;
                    changed = true;
                }
                DrawHelpTooltip("Animation Retargeting", "Translates native Demi-Human/monster cutscene and body motions onto Human skeleton rigs so custom poses do not snap or T-pose.");

                var faceAnim = _config.EnableFacialAnimationTranslation;
                if (ImGui.Checkbox("Enable Facial Animation Bone Translation##set_face_anim", ref faceAnim))
                {
                    _config.EnableFacialAnimationTranslation = faceAnim;
                    changed = true;
                }
                DrawHelpTooltip("Facial Bone Folding", "Folds missing facial expression bone tracks (e.g. unweighted eyelid/jaw/brow bones on modded faces) onto the nearest weighted parent bone.");

                ImGui.Spacing();
                ImGui.Separator();

                var followTarget = _config.AutoFollowGameTarget;
                if (ImGui.Checkbox("Auto-Follow In-Game / GPose Target##set_follow", ref followTarget))
                {
                    _config.AutoFollowGameTarget = followTarget;
                    _autoFollowGameTarget = followTarget;
                    if (followTarget)
                        _lastObservedTargetAddress = nint.Zero;
                    changed = true;
                }

                var showBones = _config.ShowInjectedBonesInOverlay;
                if (ImGui.Checkbox("Show Bones Overlay in Model Viewer##set_show_bones", ref showBones))
                {
                    _config.ShowInjectedBonesInOverlay = showBones;
                    _modelViewer.ShowBones = showBones;
                    changed = true;
                }

                var overwriteImport = _config.OverwriteOnImport;
                if (ImGui.Checkbox("Overwrite Matching Rules & Files on Import##set_overwrite", ref overwriteImport))
                {
                    _config.OverwriteOnImport = overwriteImport;
                    _overwriteOnImport = overwriteImport;
                    changed = true;
                }

                var diagAuto = _config.DiagnosticsAutoScan;
                if (ImGui.Checkbox("Auto-Scan Collection on Diagnostics Tab Open##set_diag_auto", ref diagAuto))
                {
                    _config.DiagnosticsAutoScan = diagAuto;
                    changed = true;
                }

                ImGui.Spacing();
                var lastDir = _config.LastImportDirectory;
                ImGui.SetNextItemWidth(-70f);
                if (ImGui.InputTextWithHint("Import Dir##set_imp_dir", "Default folder path for mod imports...", ref lastDir, 512))
                {
                    _config.LastImportDirectory = lastDir;
                    changed = true;
                }
                if (!string.IsNullOrEmpty(_config.LastImportDirectory))
                {
                    ImGui.SameLine(0, 6f);
                    if (ImGui.SmallButton("Clear##set_clr_dir"))
                    {
                        _config.LastImportDirectory = string.Empty;
                        changed = true;
                    }
                }

                ImGui.Spacing();
                ImGui.Separator();
                ImGui.Spacing();

                ImGui.TextColored(new Vector4(0.92f, 0.78f, 0.52f, 1f), "Miscellaneous Fixes");
                ImGui.Separator();

                var enableCutsceneFaceFocus = _config.EnableCutsceneSpeakerFaceFocus;
                if (ImGui.Checkbox("Dynamic Camera for Cutscenes##set_misc_cs_face_focus", ref enableCutsceneFaceFocus))
                {
                    _config.EnableCutsceneSpeakerFaceFocus = enableCutsceneFaceFocus;
                    changed = true;
                }
                DrawHelpTooltip(
                    "Dynamic Camera for Cutscenes",
                    "Automatically reframes stationary cutscene shots around the speaking humanoid character's actual scaled model (accounting for Penumbra height mods, Customize+, and BoneForge).\n\nFits the subject's head at the top and chest at the bottom when visible, or centers on the face for tighter close-ups, and lingers cleanly once they finish speaking.\n\nSkips Demi-Humans/Monsters, preserves slow cutscene zoom-ins, and smoothly yields whenever the camera moves.");

                ImGui.BeginDisabled(!_config.EnableCutsceneSpeakerFaceFocus);
                var enableCinematicCam = _config.EnableCutsceneCinematicCamera;
                if (ImGui.Checkbox("Cinematic Camera##set_misc_cs_cinematic", ref enableCinematicCam))
                {
                    _config.EnableCutsceneCinematicCamera = enableCinematicCam;
                    changed = true;
                }
                DrawHelpTooltip(
                    "Cinematic Camera",
                    "Makes cutscene camera panning feel more cinematic by smoothly following the main speaker's movements and framing as many visible humanoid subjects as possible inside the frame without cutting off the speaker.");

                var enableDynamicPan = _config.EnableCutsceneDynamicPanTime;
                if (ImGui.Checkbox("Dynamic Pan Time##set_misc_cs_dyn_pan", ref enableDynamicPan))
                {
                    _config.EnableCutsceneDynamicPanTime = enableDynamicPan;
                    changed = true;
                }
                DrawHelpTooltip(
                    "Dynamic Pan Time",
                    "Automatically adjusts the camera pan duration based on the length of the current dialogue line (longer dialogue = slower pan, up to 10.00 s). Disables the manual Pan Smooth Time slider while enabled.");
                ImGui.EndDisabled();

                ImGui.BeginDisabled(!_config.EnableCutsceneSpeakerFaceFocus || _config.EnableCutsceneDynamicPanTime);
                var facePanSeconds = Math.Clamp(_config.CutsceneSpeakerFaceFocusPanSeconds, 0f, 10f);
                ImGui.SetNextItemWidth(MathF.Max(140f, ImGui.GetContentRegionAvail().X - 135f));
                if (ImGui.SliderFloat("Pan Smooth Time##set_misc_cs_face_pan", ref facePanSeconds, 0f, 10f, "%.2f s"))
                {
                    _config.CutsceneSpeakerFaceFocusPanSeconds = Math.Clamp(facePanSeconds, 0f, 10f);
                    changed = true;
                }
                DrawHelpTooltip(
                    "Pan Smooth Time",
                    "Smooths the camera panning from Point A (initial or previous gaze) to Point B (the speaking character's target framing), from 0.00 s (instant) up to 10.00 s.");
                ImGui.EndDisabled();

                ImGui.Spacing();
                ImGui.Separator();
                ImGui.Spacing();
                if (ImGui.SmallButton("Reset Settings to Default##set_reset"))
                    ImGui.OpenPopup("Confirm Reset Settings##set_reset_defaults_modal");

                if (ImGui.IsItemHovered())
                {
                    ImGui.BeginTooltip();
                    ImGui.PushTextWrapPos(ImGui.GetFontSize() * 26f);
                    ImGui.TextColored(new Vector4(1.0f, 0.52f, 0.32f, 1f), "Warning: Resets all BoneForge settings back to default");
                    ImGui.TextUnformatted("Clicking this will prompt to reset all general and integration settings back to default (saved NPC profiles & Customize+ groups are preserved).");
                    ImGui.PopTextWrapPos();
                    ImGui.EndTooltip();
                }

                DrawResetSettingsToDefaultsModal();

                ImGui.EndChild();
            }

            ImGui.SameLine(0, 10f);

            // Right Column: Decoupled Glamourer, Penumbra, and Customize+ Integrations
            if (ImGui.BeginChild("SettingsRightCol", new Vector2(0, 0), true))
            {
                // 1. Glamourer Integration
                var glamStatusColor = _penumbraGlamourerIpc.IsGlamourerAvailable
                    ? new Vector4(0.42f, 0.90f, 0.56f, 1f)
                    : new Vector4(0.95f, 0.55f, 0.38f, 1f);
                ImGui.TextColored(new Vector4(0.58f, 0.85f, 1.0f, 1f), "Glamourer Integration");
                ImGui.SameLine();
                ImGui.TextColored(glamStatusColor,
                    _penumbraGlamourerIpc.IsGlamourerAvailable
                        ? $"({_penumbraGlamourerIpc.GlamourerVersionText} Online)"
                        : $"({_penumbraGlamourerIpc.GlamourerVersionText})");
                ImGui.Separator();

                var enableGlam = _config.EnableGlamourerIntegration;
                if (ImGui.Checkbox("Enable Glamourer Integration##set_glam_enable", ref enableGlam))
                {
                    _config.EnableGlamourerIntegration = enableGlam;
                    if (!enableGlam)
                    {
                        var unloaded = _penumbraGlamourerIpc.UnloadAllGlamourerAfflictedActors();
                        _statusMessage = unloaded > 0
                            ? $"Disabled Glamourer integration and unloaded {unloaded} afflicted model(s) to default."
                            : "Disabled Glamourer integration.";
                    }
                    changed = true;
                }
                DrawHelpTooltip("Glamourer Integration", "Enables Glamourer IPC calls for applying/reverting designs, capturing current character states, and compiling design gear/appearance overrides.");

                ImGui.BeginDisabled(!_config.EnableGlamourerIntegration);

                var syncLive = _config.SyncGlamourerDesignsLive;
                if (ImGui.Checkbox("Sync Linked Glamourer Designs Live##set_glam_sync", ref syncLive))
                {
                    _config.SyncGlamourerDesignsLive = syncLive;
                    changed = true;
                }
                DrawHelpTooltip("Live Design Sync", "Watches Glamourer's design folder and automatically updates any linked Boneforge NPC Profiles when a design changes.");

                var autoRedraw = _config.AutoRedrawOnDesignSync;
                if (ImGui.Checkbox("Auto-Redraw NPCs After Live Design Sync##set_glam_redraw", ref autoRedraw))
                {
                    _config.AutoRedrawOnDesignSync = autoRedraw;
                    changed = true;
                }

                var boneSafe = _config.GlamourerBoneSafeMode;
                if (ImGui.Checkbox("Bone-Safe Mode (Strip Glamourer Parameters)##set_glam_bonesafe", ref boneSafe))
                {
                    _config.GlamourerBoneSafeMode = boneSafe;
                    changed = true;
                }
                DrawHelpTooltip("Glamourer Bone-Safe Mode", "Strips risky Glamourer shader/scaling parameters from compiled payloads so injected skeletons and cutscenes stay stable.");

                var forceHumanId = _config.GlamourerForceHumanModelId;
                if (ImGui.Checkbox("Force Human ModelId for Demi-Humans##set_glam_humanid", ref forceHumanId))
                {
                    _config.GlamourerForceHumanModelId = forceHumanId;
                    changed = true;
                }

                var cutsceneSafe = _config.GlamourerCutsceneSafeMode;
                if (ImGui.Checkbox("Cutscene-Safe Mode on Swaps & Profiles##set_glam_cs", ref cutsceneSafe))
                {
                    _config.GlamourerCutsceneSafeMode = cutsceneSafe;
                    changed = true;
                }

                var defEquip = _config.DefaultApplyEquipment;
                if (ImGui.Checkbox("Default 'Apply Gear' on New Profiles##set_glam_defeq", ref defEquip))
                {
                    _config.DefaultApplyEquipment = defEquip;
                    _glamourApplyEquip = defEquip;
                    changed = true;
                }

                var defCust = _config.DefaultApplyCustomization;
                if (ImGui.Checkbox("Default 'Apply Appearance' on New Profiles##set_glam_defcu", ref defCust))
                {
                    _config.DefaultApplyCustomization = defCust;
                    _glamourApplyCust = defCust;
                    changed = true;
                }

                if (ImGui.SmallButton("Sync Linked Designs Now##set_sync_now"))
                {
                    var count = _penumbraGlamourerIpc.ForceSyncLinkedGlamourerDesignsNow();
                    _savedGlamourerDesigns = _penumbraGlamourerIpc.ScanSavedGlamourerDesigns();
                    _savedGlamourDesignsLoaded = true;
                    _statusMessage = count > 0
                        ? $"Synced {count} linked Glamourer design update(s) and refreshed design list."
                        : $"Checked linked designs ({_savedGlamourerDesigns.Count} design(s) scanned, already up to date).";
                }
                ImGui.SameLine(0, 6f);
                if (ImGui.SmallButton("Reload Glamourer Designs##set_reload_designs"))
                {
                    _savedGlamourerDesigns = _penumbraGlamourerIpc.ScanSavedGlamourerDesigns();
                    _savedGlamourDesignsLoaded = true;
                    _statusMessage = $"Reloaded {_savedGlamourerDesigns.Count} Glamourer design(s) from disk.";
                }

                ImGui.EndDisabled();

                ImGui.Spacing();
                ImGui.Spacing();

                // 2. Penumbra Integration (decoupled from Customize+)
                var penColor = _penumbraGlamourerIpc.IsPenumbraAvailable
                    ? new Vector4(0.42f, 0.90f, 0.56f, 1f)
                    : new Vector4(0.95f, 0.55f, 0.38f, 1f);
                ImGui.TextColored(new Vector4(0.96f, 0.78f, 0.38f, 1f), "Penumbra Integration");
                ImGui.SameLine();
                ImGui.TextColored(penColor,
                    _penumbraGlamourerIpc.IsPenumbraAvailable
                        ? $"({_penumbraGlamourerIpc.PenumbraVersionText} · Engine {(_penumbraGlamourerIpc.IsPenumbraModEngineEnabled ? "On" : "Off")})"
                        : $"({_penumbraGlamourerIpc.PenumbraVersionText})");
                ImGui.Separator();

                var enableTempMods = _config.EnablePenumbraTempMods;
                if (ImGui.Checkbox("Enable Penumbra Temporary Mod Redirects##set_pen_temp", ref enableTempMods))
                {
                    _config.EnablePenumbraTempMods = enableTempMods;
                    if (!enableTempMods)
                    {
                        var unloaded = _penumbraGlamourerIpc.UnloadPenumbraAfflictedActors(clearTempMods: true, clearModSettings: true, clearAnimRouting: false);
                        _statusMessage = unloaded > 0
                            ? $"Disabled Penumbra temp mods and unloaded {unloaded} afflicted model(s) to default."
                            : "Disabled Penumbra temporary mod redirects.";
                    }
                    changed = true;
                }
                DrawHelpTooltip("Penumbra Temp Mods", "Allows Boneforge to push temporary skeleton, datapath, and custom mod file redirects to Penumbra collections.");

                var enableAnimRouting = _config.EnablePenumbraAnimPathRouting;
                if (ImGui.Checkbox("Enable Penumbra .pap / .tmb Animation Routing##set_pen_anim", ref enableAnimRouting))
                {
                    _config.EnablePenumbraAnimPathRouting = enableAnimRouting;
                    if (!enableAnimRouting)
                    {
                        var unloaded = _penumbraGlamourerIpc.UnloadPenumbraAfflictedActors(clearTempMods: false, clearModSettings: false, clearAnimRouting: true);
                        _statusMessage = unloaded > 0
                            ? $"Disabled Penumbra animation routing and reset {unloaded} afflicted model(s) to default."
                            : "Disabled Penumbra .pap / .tmb animation routing.";
                    }
                    changed = true;
                }
                DrawHelpTooltip("Animation Path Routing", "Routes missing Human/Demi-Human animation (.pap) and timeline (.tmb) paths back to native files or Race Swapper overrides.");

                var enableDesignMods = _config.EnableDesignModOverrides;
                if (ImGui.Checkbox("Apply Design Penumbra Mod Settings to Collection##set_pen_mods", ref enableDesignMods))
                {
                    _config.EnableDesignModOverrides = enableDesignMods;
                    if (!enableDesignMods)
                    {
                        var unloaded = _penumbraGlamourerIpc.UnloadPenumbraAfflictedActors(clearTempMods: false, clearModSettings: true, clearAnimRouting: false);
                        _statusMessage = unloaded > 0
                            ? $"Disabled design Penumbra mod overrides and unloaded {unloaded} afflicted model(s) to default."
                            : "Disabled design Penumbra mod overrides.";
                    }
                    changed = true;
                }

                ImGui.Spacing();
                ImGui.TextDisabled($"Active Boneforge Penumbra temp entries: {_penumbraGlamourerIpc.ActiveTempModCount}");
                if (ImGui.SmallButton("Clear All Temp BoneForge Mods##set_clr_temp"))
                {
                    var removed = _penumbraGlamourerIpc.ClearAllBoneForgeTempMods();
                    _statusMessage = $"Cleared {removed} temporary Penumbra mod redirect(s)/setting(s).";
                }
                if (liveObj is not null)
                {
                    ImGui.SameLine(0, 6f);
                    if (ImGui.SmallButton($"Redraw Target ({liveObj.Name.TextValue})##set_redraw_tgt"))
                    {
                        _penumbraGlamourerIpc.RedrawObjectViaPenumbra(liveObj.ObjectIndex);
                        _statusMessage = $"Triggered Penumbra redraw for '{liveObj.Name.TextValue}'.";
                    }
                }

                ImGui.Spacing();
                ImGui.Spacing();

                // 3. Customize+ Integration (all Customize+-specific toggles and Clear All Groups live here)
                var cplusColor = _cplusIpc.IsAvailable
                    ? new Vector4(0.42f, 0.90f, 0.56f, 1f)
                    : new Vector4(0.95f, 0.62f, 0.34f, 1f);
                ImGui.TextColored(new Vector4(0.62f, 0.88f, 0.72f, 1f), "Customize+ Integration");
                ImGui.SameLine();
                ImGui.TextColored(cplusColor, $"({_cplusIpc.ApiVersionText})");
                ImGui.Separator();

                var enableCplus = _config.EnableCustomizePlusIntegration;
                if (ImGui.Checkbox("Enable Customize+ IPC Integration##set_cplus_enable", ref enableCplus))
                {
                    _config.EnableCustomizePlusIntegration = enableCplus;
                    if (!enableCplus)
                    {
                        var unloaded = _customizePlusRuntime.RevertAllTemporaryProfiles(redrawDirectFallbackActors: true);
                        _statusMessage = unloaded > 0
                            ? $"Disabled Customize+ integration and unloaded {unloaded} afflicted model(s) to default."
                            : "Disabled Customize+ integration.";
                    }
                    _cplusIpc.RefreshAvailability();
                    _customizePlusRuntime.InvalidateAssignments();
                    changed = true;
                }

                ImGui.BeginDisabled(!_config.EnableCustomizePlusIntegration);

                var enableCplusGroups = _config.EnableCustomizePlusGroupInjection;
                if (ImGui.Checkbox("Inject Customize+ Group Assignments##set_cplus_grp", ref enableCplusGroups))
                {
                    _config.EnableCustomizePlusGroupInjection = enableCplusGroups;
                    if (!enableCplusGroups)
                    {
                        var unloaded = _customizePlusRuntime.RevertAllTemporaryProfiles(redrawDirectFallbackActors: true);
                        _statusMessage = unloaded > 0
                            ? $"Disabled Customize+ group injection and unloaded {unloaded} afflicted model(s) to default."
                            : "Disabled Customize+ group injection.";
                    }
                    _customizePlusRuntime.InvalidateAssignments();
                    changed = true;
                }

                var cplusLiveSync = _config.EnableCustomizePlusLiveSync;
                if (ImGui.Checkbox("Follow Customize+ Profile Updates Live##set_cplus_livesync", ref cplusLiveSync))
                {
                    _config.EnableCustomizePlusLiveSync = cplusLiveSync;
                    _cplusIpc.InvalidateProfilesCache();
                    _customizePlusRuntime.InvalidateAssignments();
                    changed = true;
                }
                DrawHelpTooltip("Live Customize+ Sync", "Automatically detects Customize+ profile edits, renames, additions, removals, and bone slider changes live without manual refreshes.");

                var cplusShowAssignedOnly = _config.CustomizePlusShowAssignedOnly;
                if (ImGui.Checkbox("Show Assigned Groups Only in Customize+ Assignments##set_cplus_assigned_only", ref cplusShowAssignedOnly))
                {
                    _config.CustomizePlusShowAssignedOnly = cplusShowAssignedOnly;
                    changed = true;
                }

                var cplusFallback = _config.CustomizePlusInjectUntargetableFallback;
                if (ImGui.Checkbox("Apply Groups to Others, Minions, Mounts & Fashion##set_cplus_fb", ref cplusFallback))
                {
                    _config.CustomizePlusInjectUntargetableFallback = cplusFallback;
                    if (!cplusFallback)
                    {
                        var unloaded = _customizePlusRuntime.RevertDirectFallbackActors();
                        if (unloaded > 0)
                            _statusMessage = $"Disabled Customize+ entity groups and unloaded {unloaded} afflicted model(s) to default.";
                    }
                    _customizePlusRuntime.InvalidateAssignments();
                    changed = true;
                }
                DrawHelpTooltip("Others, Minions, Mounts & Fashion", "Applies saved Customize+ templates directly onto non-character entities (Others, Minions, Mounts, and Fashion Accessories) during rendering.");

                var cplusPreserveOrigGender = _config.CustomizePlusPreserveOriginalGender;
                if (ImGui.Checkbox("Preserve Original Pre-Glamourer Gender##set_cplus_orig_gender", ref cplusPreserveOrigGender))
                {
                    _config.CustomizePlusPreserveOriginalGender = cplusPreserveOrigGender;
                    _customizePlusRuntime.InvalidateAssignments();
                    changed = true;
                }
                DrawHelpTooltip("Preserve Original Gender", "When enabled, Glamourer-swapped subjects match Customize+ groups using their original pre-Glamourer gender (and original race/clan when known). Disable to match their current Glamourer-swapped appearance instead.");

                ImGui.EndDisabled();

                ImGui.Spacing();
                ImGui.TextDisabled($"Assigned Customize+ groups: {_config.CustomizePlusGroupAssignments.Count}");
                if (ImGui.SmallButton("Clear All Groups##set_cp_clr_groups"))
                    ImGui.OpenPopup("Confirm Clear All Groups##cp_clear_groups_modal");

                if (ImGui.IsItemHovered())
                {
                    ImGui.BeginTooltip();
                    ImGui.PushTextWrapPos(ImGui.GetFontSize() * 26f);
                    ImGui.TextColored(new Vector4(1.0f, 0.52f, 0.32f, 1f), "Warning: Resets all Customize+ groups back to default");
                    ImGui.TextUnformatted("Clicking this will prompt to clear every Customize+ group assignment back to Unassigned.");
                    ImGui.PopTextWrapPos();
                    ImGui.EndTooltip();
                }

                DrawClearAllCustomizePlusGroupsModal();

                ImGui.EndChild();
            }

            ImGui.EndChild();
        }

        if (changed)
        {
            _pluginInterface.SavePluginConfig(_config);
            _penumbraGlamourerIpc.InvalidateGlamourerProfileCache();
        }
    }

    private void DrawClearAllCustomizePlusGroupsModal()
    {
        var center = ImGui.GetMainViewport().GetCenter();
        ImGui.SetNextWindowPos(center, ImGuiCond.Appearing, new Vector2(0.5f, 0.5f));
        var open = true;
        if (ImGui.BeginPopupModal("Confirm Clear All Groups##cp_clear_groups_modal", ref open, ImGuiWindowFlags.AlwaysAutoResize))
        {
            ImGui.TextColored(new Vector4(1.0f, 0.65f, 0.35f, 1f), "Warning: Reset All Customize+ Groups");
            ImGui.Separator();
            ImGui.PushTextWrapPos(390f);
            ImGui.TextWrapped(
                "This will clear all Customize+ group assignments and reset the groups back to default (Unassigned).\n\nDo you want to continue?");
            ImGui.PopTextWrapPos();
            ImGui.Spacing();
            ImGui.Separator();

            if (ImGui.Button("Reset Groups to Default", new Vector2(185f, 0f)))
            {
                _config.CustomizePlusGroupAssignments.Clear();
                SaveAndInvalidateCustomizePlus();
                _customizePlusRuntime.RevertAllTemporaryProfiles();
                _statusMessage = "Cleared all Customize+ group assignments and reset groups back to default.";
                ImGui.CloseCurrentPopup();
            }

            ImGui.SameLine();
            if (ImGui.Button("Cancel", new Vector2(105f, 0f)))
                ImGui.CloseCurrentPopup();

            ImGui.EndPopup();
        }
    }

    private void DrawResetSettingsToDefaultsModal()
    {
        var center = ImGui.GetMainViewport().GetCenter();
        ImGui.SetNextWindowPos(center, ImGuiCond.Appearing, new Vector2(0.5f, 0.5f));
        var open = true;
        if (ImGui.BeginPopupModal("Confirm Reset Settings##set_reset_defaults_modal", ref open, ImGuiWindowFlags.AlwaysAutoResize))
        {
            ImGui.TextColored(new Vector4(1.0f, 0.65f, 0.35f, 1f), "Warning: Reset All Settings to Default");
            ImGui.Separator();
            ImGui.PushTextWrapPos(390f);
            ImGui.TextWrapped(
                "This will reset all general, UI, Glamourer, Penumbra, and Customize+ settings back to default (saved NPC profiles & Customize+ groups are preserved).\n\nDo you want to continue?");
            ImGui.PopTextWrapPos();
            ImGui.Spacing();
            ImGui.Separator();

            if (ImGui.Button("Reset Settings to Default", new Vector2(195f, 0f)))
            {
                _config.EnableNpcProfileAutoApply = true;
                _config.AutoApplyEnabled = true;
                _config.EnableDemiHumanAnimationTranslation = true;
                _config.EnableFacialAnimationTranslation = true;
                _config.AutoFollowGameTarget = true;
                _config.ShowInjectedBonesInOverlay = false;
                _config.OverwriteOnImport = true;
                _config.DiagnosticsAutoScan = true;

                _config.EnableGlamourerIntegration = true;
                _config.SyncGlamourerDesignsLive = true;
                _config.AutoRedrawOnDesignSync = true;
                _config.GlamourerBoneSafeMode = true;
                _config.GlamourerForceHumanModelId = true;
                _config.GlamourerCutsceneSafeMode = true;
                _config.DefaultApplyEquipment = true;
                _config.DefaultApplyCustomization = true;

                _config.EnablePenumbraTempMods = true;
                _config.EnablePenumbraAnimPathRouting = true;
                _config.EnableDesignModOverrides = true;

                _config.EnableCustomizePlusIntegration = true;
                _config.EnableCustomizePlusGroupInjection = true;
                _config.EnableCustomizePlusLiveSync = true;
                _config.CustomizePlusShowAssignedOnly = false;
                _config.CustomizePlusInjectUntargetableFallback = true;
                _config.CustomizePlusIncognitoMode = false;
                _config.CustomizePlusPreserveOriginalGender = true;

                _config.EnableCutsceneSpeakerFaceFocus = false;
                _config.EnableCutsceneDynamicPanTime = false;
                _config.EnableCutsceneCinematicCamera = false;
                _config.CutsceneSpeakerFaceFocusPanSeconds = 0.75f;

                _autoFollowGameTarget = _config.AutoFollowGameTarget;
                _overwriteOnImport = _config.OverwriteOnImport;
                _modelViewer.ShowBones = _config.ShowInjectedBonesInOverlay;
                _glamourApplyEquip = _config.DefaultApplyEquipment;
                _glamourApplyCust = _config.DefaultApplyCustomization;

                _pluginInterface.SavePluginConfig(_config);
                _penumbraGlamourerIpc.InvalidateGlamourerProfileCache();
                _cplusIpc.RefreshAvailability();
                _customizePlusRuntime.InvalidateAssignments();
                _statusMessage = "Reset general plugin settings to defaults (saved NPC profiles & Customize+ groups preserved).";
                ImGui.CloseCurrentPopup();
            }

            ImGui.SameLine();
            if (ImGui.Button("Cancel", new Vector2(105f, 0f)))
                ImGui.CloseCurrentPopup();

            ImGui.EndPopup();
        }
    }
}
