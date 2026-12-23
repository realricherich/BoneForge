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
    private void DrawModelViewerAndNpcListTab(InspectionContext ctx, IGameObject? liveObj)
    {
        EnsureDemiHumanDatabasePopulated();
        var avail = ImGui.GetContentRegionAvail();
        var listWidth = Math.Clamp(avail.X * 0.24f, 245f, 305f);

        // 1. Left Pane: NPC & Model Directory
        if (ImGui.BeginChild("NpcDirectorySidebar", new Vector2(listWidth, -1), true))
        {
            ImGui.TextColored(new Vector4(0.55f, 0.82f, 1f, 1f), "Models & NPCs");
            ImGui.SameLine();
            ImGui.SetCursorPosX(MathF.Max(ImGui.GetCursorPosX(), listWidth - 88f));
            ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.55f, 0.25f, 0.20f, 0.90f));
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.72f, 0.32f, 0.25f, 1.0f));
            if (ImGui.SmallButton("Reload DB"))
                ImGui.OpenPopup("Confirm Database Reload##reload_db");
            ImGui.PopStyleColor(2);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Rebuild Demi-Humans & Normal NPCs across all FFXIV expansions.");

            ImGui.SetNextItemWidth(-1);
            ImGui.InputTextWithHint("##npc_dir_search", "Search NPC, code (d1074), ID...", ref _npcDirectorySearch, 80);

            var filterComboW = MathF.Max(90f, (listWidth - 22f) * 0.5f);
            ImGui.SetNextItemWidth(filterComboW);
            ImGui.Combo("##npc_exp_filter", ref _npcExpansionFilter, NpcExpansionLabels, NpcExpansionLabels.Length);
            ImGui.SameLine(0, 4f);
            string[] filterLabels = ["All Types", "Live Scene", "Bosses", "Demi-Humans", "Normal NPCs"];
            ImGui.SetNextItemWidth(filterComboW);
            ImGui.Combo("##npc_cat_filter", ref _npcCategoryFilter, filterLabels, filterLabels.Length);

            if (ImGui.Checkbox("Follow Target##mv_follow", ref _autoFollowGameTarget))
            {
                _config.AutoFollowGameTarget = _autoFollowGameTarget;
                _pluginInterface.SavePluginConfig(_config);
            }
            DrawHelpTooltip("Follow Game Target", "Automatically switches the viewer to whichever character or NPC you target in-game or in GPose.");
            if (ctx.IsCatalogModel && liveObj is not null)
            {
                ImGui.SameLine(0, 8f);
                if (ImGui.SmallButton("Inspect Live##mv_live"))
                {
                    _selectedCatalogId = null;
                    _selectedGameNpc = null;
                    _selectedLiveObjectId = liveObj.EntityId;
                    _statusMessage = $"Inspecting live DrawObject for {liveObj.Name.TextValue}.";
                }
            }

            var q = _npcDirectorySearch.Trim();
            var expCode = _npcExpansionFilter > 0 && _npcExpansionFilter < DemihumanCatalog.Expansions.Length
                ? DemihumanCatalog.Expansions[_npcExpansionFilter].Code
                : "ALL";

            var liveActors = new List<IGameObject>();
            if (_npcCategoryFilter is 0 or 1 && expCode == "ALL")
            {
                var seenIds = new HashSet<uint>();
                foreach (var obj in _objectTable)
                {
                    if (obj is not ICharacter && obj.ObjectKind is not (ObjectKind.BattleNpc or ObjectKind.EventNpc or ObjectKind.Companion))
                        continue;
                    var n = obj.Name.TextValue;
                    if (string.IsNullOrWhiteSpace(n))
                        continue;
                    if (!string.IsNullOrEmpty(q) && !n.Contains(q, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (seenIds.Add(obj.EntityId))
                        liveActors.Add(obj);
                    if (liveActors.Count >= 32)
                        break;
                }
            }

            var bossMatches = (_npcCategoryFilter is 0 or 2)
                ? BodyModPacks.BossPresets
                    .Where(b => (expCode == "ALL" || string.Equals(b.Expansion, expCode, StringComparison.OrdinalIgnoreCase)) &&
                                (string.IsNullOrEmpty(q) ||
                                 b.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                                 b.ModelCode.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                                 b.DefaultModelId.ToString().Contains(q, StringComparison.OrdinalIgnoreCase)))
                    .ToList()
                : [];

            var demiMatches = (_npcCategoryFilter is 0 or 3)
                ? _demihumanDatabase
                    .Where(d => !string.Equals(d.Category, "Normal NPC", StringComparison.OrdinalIgnoreCase) &&
                                (expCode == "ALL" || string.Equals(d.Expansion, expCode, StringComparison.OrdinalIgnoreCase)) &&
                                (string.IsNullOrEmpty(q) ||
                                 d.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                                 d.AssetCode.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                                 d.ModelCharaId.ToString().Contains(q, StringComparison.OrdinalIgnoreCase)))
                    .ToList()
                : [];

            var normalNpcMatches = (_npcCategoryFilter is 0 or 4)
                ? _demihumanDatabase
                    .Where(d => string.Equals(d.Category, "Normal NPC", StringComparison.OrdinalIgnoreCase) &&
                                (expCode == "ALL" || string.Equals(d.Expansion, expCode, StringComparison.OrdinalIgnoreCase)) &&
                                (string.IsNullOrEmpty(q) ||
                                 d.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                                 d.AssetCode.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                                 d.EnpcRowId.ToString().Contains(q, StringComparison.OrdinalIgnoreCase)))
                    .ToList()
                : [];

            if (_npcCategoryFilter is 0 or 3 or 4 && q.Length >= 2 && !string.Equals(_lastGameNpcQuery, q, StringComparison.OrdinalIgnoreCase))
            {
                _cachedGameNpcMatches = _assetLoader.SearchGameNpcs(q, 50, demiHumansOnly: _npcCategoryFilter == 3);
                _lastGameNpcQuery = q;
            }
            else if (q.Length < 2)
            {
                _cachedGameNpcMatches.Clear();
                _lastGameNpcQuery = string.Empty;
            }

            // Merge entries sharing the same normalized name across lists
            static string NormalizeEntryName(string rawName)
            {
                var paren = rawName.IndexOf('(');
                return (paren > 0 ? rawName[..paren] : rawName).Trim();
            }

            var seenMergedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bossMatches = bossMatches.Where(b => seenMergedNames.Add(NormalizeEntryName(b.DisplayName))).ToList();
            demiMatches = demiMatches.Where(d => seenMergedNames.Add(NormalizeEntryName(d.Name))).ToList();
            normalNpcMatches = normalNpcMatches.Where(n => seenMergedNames.Add(NormalizeEntryName(n.Name))).ToList();

            var gameNpcMatches = _cachedGameNpcMatches
                .Where(g =>
                {
                    var gExp = DemihumanCatalog.InferExpansionFromEnpcRowId(g.RowId);
                    if (expCode != "ALL" && !string.Equals(gExp, expCode, StringComparison.OrdinalIgnoreCase))
                        return false;
                    return seenMergedNames.Add(NormalizeEntryName(g.Name));
                })
                .ToList();

            var totalCount = liveActors.Count + bossMatches.Count + demiMatches.Count + normalNpcMatches.Count + gameNpcMatches.Count;
            ImGui.TextDisabled($"{totalCount} models  ·  Merged by name");
            ImGui.Separator();

            if (ImGui.BeginChild("NpcSidebarScroll", new Vector2(0, -1), false))
            {
                foreach (var actor in liveActors)
                {
                    var isSel = !ctx.IsCatalogModel && ctx.LiveObject?.EntityId == actor.EntityId;
                    if (ImGui.Selectable($"[LIVE] {actor.Name.TextValue} · #{actor.ObjectIndex}##sb_live_{actor.EntityId}", isSel))
                    {
                        _selectedCatalogId = null;
                        _selectedGameNpc = null;
                        _selectedLiveObjectId = actor.EntityId;
                        _statusMessage = $"Inspecting live DrawObject for {actor.Name.TextValue}.";
                    }
                }

                foreach (var boss in bossMatches)
                {
                    var isSel = ctx.IsCatalogModel && _selectedGameNpc is null &&
                                string.Equals(ctx.ContextKey, boss.Id, StringComparison.OrdinalIgnoreCase);
                    if (ImGui.Selectable($"[{boss.Expansion}] {boss.DisplayName} · {boss.ModelCode}##sb_boss_{boss.Id}", isSel))
                        SelectCatalogModel(boss.Id);
                }

                foreach (var demi in demiMatches)
                {
                    var isSel = ctx.IsCatalogModel && _selectedGameNpc is null &&
                                string.Equals(ctx.ContextKey, demi.Id, StringComparison.OrdinalIgnoreCase);
                    if (ImGui.Selectable($"[{demi.Expansion}] {demi.Name} · {demi.AssetCode}##sb_demi_{demi.Id}", isSel))
                        SelectCatalogModel(demi.Id);
                }

                foreach (var npc in normalNpcMatches)
                {
                    var isSel = ctx.IsCatalogModel && _selectedGameNpc is null &&
                                string.Equals(ctx.ContextKey, npc.Id, StringComparison.OrdinalIgnoreCase);
                    if (ImGui.Selectable($"[{npc.Expansion}] {npc.Name} · {npc.AssetCode}##sb_npc_{npc.Id}", isSel))
                        SelectCatalogModel(npc.Id);
                }

                foreach (var gNpc in gameNpcMatches)
                {
                    var gExp = DemihumanCatalog.InferExpansionFromEnpcRowId(gNpc.RowId);
                    var isSel = _selectedGameNpc?.RowId == gNpc.RowId;
                    if (ImGui.Selectable($"[{gExp}] {gNpc.Name} · {gNpc.AssetCode}##sb_enpc_{gNpc.RowId}", isSel))
                    {
                        _selectedGameNpc = gNpc;
                        _selectedCatalogId = null;
                        _selectedLiveObjectId = null;
                        for (var h = 0; h < HumanBases.Length; h++)
                        {
                            if (gNpc.AssetCode.StartsWith(HumanBases[h].Code, StringComparison.OrdinalIgnoreCase))
                            {
                                _selectedHumanBaseIndex = h;
                                break;
                            }
                        }
                        _statusMessage = $"Loaded '{gNpc.Name}' ({gNpc.AssetCode}) from ENpcResident.";
                    }
                }

                ImGui.EndChild();
            }

            ImGui.EndChild();
        }

        ImGui.SameLine();

        // 2. Right Pane: Integrated Body Swap Bar + 3D Model & Part Viewer
        if (ImGui.BeginChild("NpcSearchViewerPane", new Vector2(0, -1), true))
        {
            DrawIntegratedBodySwapBar(ctx, liveObj);
            ImGui.Separator();

            if (ctx.Snapshot is not null)
            {
                var activeBodyModStatus = _activeBodyModStatuses.GetValueOrDefault(ctx.ContextKey);
                var activePayload = _activeBodyModPayloads.GetValueOrDefault(ctx.ContextKey);
                var resolvedHumanBase = ResolveTargetHumanBase(ctx);
                var matchingGlam = FindMatchingGlamourerProfile(ctx.DisplayName, ctx.ModelId);
                var hasInjectedBones = _injectedBoneContextKeys.Contains(ctx.ContextKey) ||
                                       ctx.Rules.Any(r => r.Enabled && r.IsAppliedInMemory);

                var clickedBone = _modelViewer.Draw(
                    "search_viewer",
                    ctx.Snapshot,
                    ctx.Rules,
                    _selectedBoneName,
                    new Vector2(0, -1),
                    ctx.ContextKey,
                    ctx.DisplayName,
                    ctx.AssetCode,
                    ctx.IsCatalogModel ? null : liveObj,
                    ctx.EnpcRowId,
                    activeBodyModStatus,
                    activePayload,
                    resolvedHumanBase.Code,
                    ctx.MergedEnpcRowIds,
                    ctx.MergedModelCharaIds,
                    matchingGlam,
                    hasInjectedBones);
                if (_modelViewer.ShowBones != _config.ShowInjectedBonesInOverlay)
                {
                    _config.ShowInjectedBonesInOverlay = _modelViewer.ShowBones;
                    _pluginInterface.SavePluginConfig(_config);
                }
                if (!string.IsNullOrEmpty(clickedBone))
                {
                    _selectedBoneName = clickedBone;
                    _statusMessage = $"Selected bone '{clickedBone}'.";
                }
            }

            ImGui.EndChild();
        }
    }

    private void DrawIntegratedBodySwapBar(InspectionContext ctx, IGameObject? liveObj)
    {
        var humanBase = ResolveTargetHumanBase(ctx);
        var matchingGlam = FindMatchingGlamourerProfile(ctx.DisplayName, ctx.ModelId);
        var conversionRules = ctx.DemihumanEntry?.HumanConversionRules
            ?? ctx.BossPreset?.RecommendedRules
            ?? DemihumanCatalog.CreateDefaultHumanConversionRules(ctx.DisplayName);

        // Clear live target indicator so body swaps never silently target the player character
        if (liveObj is not null)
        {
            ImGui.TextColored(new Vector4(0.42f, 0.90f, 0.56f, 1f),
                $"Target NPC: {liveObj.Name.TextValue} (#{liveObj.ObjectIndex})");
        }
        else
        {
            ImGui.TextColored(new Vector4(0.96f, 0.78f, 0.34f, 1f),
                $"Target NPC: {ctx.DisplayName} (Not spawned — viewer & profile only)");
        }

        ImGui.SetNextItemWidth(220f);
        if (ImGui.Combo("##swap_humanbase", ref _selectedHumanBaseIndex, HumanBaseLabels, HumanBaseLabels.Length))
            _assetLoader.InvalidateCache();
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Target Human Base race/gender used when swapping this Demi-Human or NPC.");

        ImGui.SameLine(0, 8f);
        if (ImGui.Button("Swap to Human##swap_full"))
        {
            var isMaleBase = string.Equals(humanBase.Gender, "Male", StringComparison.OrdinalIgnoreCase);
            var targetPreset = ResolvePresetFromKitName(matchingGlam?.BodyModKit, isMaleBase);
            var kitKey = matchingGlam?.BodyModKit;
            if (string.IsNullOrWhiteSpace(kitKey))
                kitKey = "Auto";

            var packImport = _importer.ImportFromModPack(ResolvePackIdFromPreset(targetPreset));
            var baseRules = matchingGlam is { BoneRules.Count: > 0 }
                ? matchingGlam.BoneRules.Select(r => r.Clone())
                : (packImport.Success ? packImport.ImportedRules : conversionRules);
            var fullRules = BuildCombinedBodyModRules(ctx, baseRules);

            if (ctx.IsCatalogModel)
                _boneInjector.AddOrMergeRulesForCatalogModel(ctx.ContextKey, fullRules, false);
            _injectedBoneContextKeys.Add(ctx.ContextKey);

            // Ensure a unified NPC Profile exists with native DataPath & Skeleton preserved so custom animations stay intact
            var cleanName = NormalizeProfileKeyName(ctx.DisplayName);
            var (nativeDataPath, nativeSklbPath) = InferNativeDataAndSkeleton(ctx);
            var profileToUse = matchingGlam is not null ? matchingGlam.Clone() : new GlamourerNpcProfile
            {
                ProfileName = cleanName,
                ActorNamePattern = cleanName,
                ModelId = ctx.ModelId,
                AutoApply = true,
                ApplyEquipment = _config.DefaultApplyEquipment,
                ApplyCustomization = _config.DefaultApplyCustomization,
                PreserveBonesAndAnimations = _config.GlamourerBoneSafeMode,
                CutsceneSafeMode = _config.GlamourerCutsceneSafeMode,
                ForceHumanModelIdForDemiHuman = _config.GlamourerForceHumanModelId,
                InjectBodyModelAndBones = true,
            };

            profileToUse.TargetHumanBaseCode = humanBase.Code;
            profileToUse.BodyModKit = kitKey;
            profileToUse.InjectBodyModelAndBones = true;
            profileToUse.PreserveBonesAndAnimations = _config.GlamourerBoneSafeMode;
            profileToUse.CutsceneSafeMode = _config.GlamourerCutsceneSafeMode;
            profileToUse.ForceHumanModelIdForDemiHuman = _config.GlamourerForceHumanModelId;
            if (string.IsNullOrWhiteSpace(profileToUse.NativeAssetDataPath) && !string.IsNullOrWhiteSpace(nativeDataPath))
                profileToUse.NativeAssetDataPath = nativeDataPath;
            if (string.IsNullOrWhiteSpace(profileToUse.NativeSkeletonPath) && !string.IsNullOrWhiteSpace(nativeSklbPath))
                profileToUse.NativeSkeletonPath = nativeSklbPath;
            profileToUse.BoneRules = fullRules.Select(r => r.Clone()).ToList();
            profileToUse.UpdatedAt = DateTimeOffset.UtcNow;

            UpsertUnifiedProfile(profileToUse, ctx.Rules);

            if (liveObj is null)
            {
                ApplyBodyModAndReflect(
                    ctx,
                    null,
                    $"{humanBase.Race} {humanBase.Gender} · {ModelViewerWidget.BodyModNames[(int)targetPreset]}",
                    targetPreset,
                    ctx.Rules.Count,
                    _activeBodyModPayloads.GetValueOrDefault(ctx.ContextKey),
                    runPenumbraSwap: false);
                _statusMessage = $"Saved & previewed Human body swap ({humanBase.Code}) for '{cleanName}'. It will auto-apply when this NPC spawns or enters a cutscene.";
            }
            else
            {
                var (ok, msg) = _penumbraGlamourerIpc.ApplyGlamourerDesignToNpc(liveObj.ObjectIndex, liveObj.Name.TextValue, profileToUse);

                var (_, collName) = _penumbraGlamourerIpc.GetActiveCollectionForDiagnostics(liveObj.ObjectIndex);
                _modelViewer.BodyModPreset = targetPreset;
                _activeBodyModStatuses[ctx.ContextKey] = new ActiveBodyModStatus(
                    ctx.ContextKey,
                    ctx.DisplayName,
                    $"{humanBase.Race} {humanBase.Gender} · {ModelViewerWidget.BodyModNames[(int)targetPreset]}",
                    targetPreset,
                    true,
                    humanBase.Code,
                    collName,
                    ok,
                    ok,
                    fullRules.Count,
                    DateTimeOffset.UtcNow);
                _assetLoader.InvalidateCache();
                _statusMessage = msg;
            }
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Converts the target NPC (never yourself) into a playable Human using their saved NPC Profile + native animation preservation.");

        if (liveObj is not null)
        {
            ImGui.SameLine(0, 6f);
            if (ImGui.Button("Revert Target NPC##swap_rev"))
            {
                var (_, msg) = _penumbraGlamourerIpc.RevertDemiHumanToNative(liveObj.ObjectIndex, liveObj.Name.TextValue);
                if (_activeBodyModStatuses.TryGetValue(ctx.ContextKey, out var prev))
                {
                    _activeBodyModStatuses[ctx.ContextKey] = prev with
                    {
                        PenumbraRecognizedAsHuman = false,
                        GlamourerHumanActive = false,
                        CollectionName = "Native",
                    };
                }
                _assetLoader.InvalidateCache();
                _statusMessage = msg;
            }
        }

        ImGui.SameLine(0, 8f);
        if (ImGui.Button("Configure Body Mod & Profile...##mv_edit_prof"))
        {
            PopulateEditorFromContext(ctx, liveObj);
            _requestedTab = "glamourer";
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Opens the NPC Profiles tab preloaded with this NPC's profile, bones, and auto-detected Penumbra/Glamourer settings.");
    }

    private static string ResolvePackIdFromPreset(BodyModProportionPreset preset) => preset switch
    {
        BodyModProportionPreset.Yas => "yas_skeleton",
        BodyModProportionPreset.Ivcs2 => "ivcs2",
        BodyModProportionPreset.Tbse => "tbse",
        BodyModProportionPreset.Gen3 => "gen3",
        _ => "bibo_plus",
    };

}
