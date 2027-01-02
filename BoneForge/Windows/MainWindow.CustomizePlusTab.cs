using System.Numerics;
using BoneForge.GameData;
using BoneForge.Models;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Objects.Types;

namespace BoneForge.Windows;

public sealed partial class MainWindow
{
    private void DrawCustomizePlusAssignmentsTab(IGameObject? liveObj)
    {
        var profiles = _cplusIpc.GetSavedProfiles();
        var (directCount, _) = _customizePlusRuntime.GetActiveInjectionCounts();

        // Status & Runtime Action Toolbar (settings/options live cleanly in the Settings tab)
        var cplusColor = _cplusIpc.IsAvailable
            ? new Vector4(0.42f, 0.90f, 0.56f, 1f)
            : new Vector4(0.95f, 0.62f, 0.34f, 1f);
        ImGui.TextColored(cplusColor,
            _cplusIpc.IsAvailable
                ? $"Customize+ {_cplusIpc.ApiVersionText} · Active: {directCount} Direct"
                : $"Customize+ {_cplusIpc.ApiVersionText} · Direct Mode: {directCount}");

        if (!_config.EnableCustomizePlusIntegration || !_config.EnableCustomizePlusGroupInjection)
        {
            ImGui.SameLine(0, 10f);
            ImGui.TextColored(new Vector4(0.95f, 0.62f, 0.34f, 1f), "(Injection disabled in Settings)");
        }
        else if (_customizePlusRuntime.IsTemporarilyUnloaded)
        {
            ImGui.SameLine(0, 10f);
            ImGui.TextColored(new Vector4(0.95f, 0.78f, 0.34f, 1f), "(Temporarily unloaded — click Apply Now)");
        }

        ImGui.SameLine(0, 12f);
        if (ImGui.SmallButton("Apply Now##cp_apply_now"))
        {
            var count = _customizePlusRuntime.ForceReapplyAll();
            _statusMessage = $"Applied Customize+ group assignments across {count} active actor(s)/object(s).";
        }
        ImGui.SameLine(0, 6f);
        if (ImGui.SmallButton("Revert All##cp_revert_all"))
        {
            var reverted = _customizePlusRuntime.TemporarilyUnloadAllProfiles();
            _statusMessage = reverted > 0
                ? $"Temporarily unloaded {reverted} active Customize+ profile injection(s). Click Apply Now to re-apply."
                : "Temporarily unloaded all Customize+ profile injections. Click Apply Now to re-apply.";
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Temporarily unloads all Customize+ profile injections without clearing your group assignments.\nClick Apply Now to re-apply them.");

        var incognito = _config.CustomizePlusIncognitoMode;
        var pushedIncognitoStyle = incognito;
        ImGui.SameLine(0, 6f);
        if (pushedIncognitoStyle)
        {
            ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.32f, 0.24f, 0.56f, 0.95f));
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.40f, 0.30f, 0.68f, 1.0f));
            ImGui.PushStyleColor(ImGuiCol.ButtonActive, new Vector4(0.27f, 0.20f, 0.48f, 1.0f));
        }
        if (ImGui.SmallButton(incognito ? "Incognito Mode: ON##cp_incognito" : "Incognito Mode: OFF##cp_incognito"))
        {
            _config.CustomizePlusIncognitoMode = !incognito;
            incognito = _config.CustomizePlusIncognitoMode;
            _pluginInterface.SavePluginConfig(_config);
            _statusMessage = incognito
                ? "Enabled Customize+ Incognito Mode (renaming profiles to their short IDs)."
                : "Disabled Customize+ Incognito Mode.";
        }
        if (pushedIncognitoStyle)
            ImGui.PopStyleColor(3);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Renames Customize+ profiles to their short IDs across this tab.");

        var (profileDisplayLookup, profileAssignedGroupsLookup) = BuildCustomizePlusProfileDisplayLookups(profiles, incognito);

        // Live target resolution preview bar (using original pre-Glamourer gender/race when enabled & respecting Customize+'s own active profiles)
        if (liveObj is not null)
        {
            var cutsceneParent = liveObj.ObjectIndex >= 200
                ? _customizePlusRuntime.ResolveCutsceneParentObjectForUi(liveObj)
                : null;

            var classified = RaceGenderCatalog.ClassifyLiveActor(
                liveObj,
                _dataManager,
                preferOriginalAppearance: _config.CustomizePlusPreserveOriginalGender,
                cutsceneParentObj: cutsceneParent,
                localPlayerObj: _objectTable.LocalPlayer);
            var yieldedNativeName = _customizePlusRuntime.GetYieldedCustomizePlusProfileName(liveObj, classified);
            var targetLabel = incognito && classified.IsPlayerCharacter ? "Incognito" : classified.Name;

            if (_cplusIpc.IsAvailable && !_cplusIpc.GetOwnSettings().PluginEnabled)
            {
                ImGui.TextColored(
                    new Vector4(0.95f, 0.56f, 0.56f, 1f),
                    $"Target [{targetLabel}] ({classified.SummaryLabel})  ->  Disabled  [Customize+ Paused]");
            }
            else if (!_cplusIpc.IsActorAllowedByCustomizePlusSettings(classified))
            {
                ImGui.TextColored(
                    new Vector4(0.95f, 0.72f, 0.40f, 1f),
                    $"Target [{targetLabel}] ({classified.SummaryLabel})  ->  Skipped  [Customize+ Settings]");
            }
            else if (_customizePlusRuntime.IsTemporarilyUnloaded)
            {
                ImGui.TextColored(
                    new Vector4(0.95f, 0.78f, 0.34f, 1f),
                    $"Target [{targetLabel}] ({classified.SummaryLabel})  ->  Unloaded  [Temporarily Reverted]");
            }
            else if (string.Equals(yieldedNativeName, "Customize+ Template Editor", StringComparison.Ordinal))
            {
                ImGui.TextColored(
                    new Vector4(0.55f, 0.85f, 1f, 1f),
                    $"Target [{targetLabel}] ({classified.SummaryLabel})  ->  Customize+ Template Editor  [Editing]");
            }
            else
            {
                var appliedLayers = _customizePlusRuntime.GetActorAppliedLayersForUi(liveObj, classified);
                if (appliedLayers.Count > 0)
                {
                    var hasNative = appliedLayers.Any(l => l.IsNativeCustomizePlus);
                    var col = hasNative
                        ? new Vector4(0.55f, 0.85f, 1f, 1f)
                        : new Vector4(0.45f, 0.92f, 0.58f, 1f);

                    string FormatLayer(BoneForge.Runtime.AppliedProfileLayer layer)
                    {
                        var name = incognito
                            ? (profileDisplayLookup.TryGetValue(layer.ProfileId, out var masked)
                                ? masked
                                : layer.ProfileId.ToString("N")[..8])
                            : layer.ProfileName;
                        return $"{name} ({layer.SourceLabel})";
                    }

                    if (appliedLayers.Count == 1)
                    {
                        var single = appliedLayers[0];
                        var singleName = incognito
                            ? (profileDisplayLookup.TryGetValue(single.ProfileId, out var masked)
                                ? masked
                                : single.ProfileId.ToString("N")[..8])
                            : single.ProfileName;
                        ImGui.TextColored(col, $"Target [{targetLabel}] ({classified.SummaryLabel})  ->  {singleName}  [{single.SourceLabel}]");
                    }
                    else
                    {
                        var chain = string.Join("  ->  ", appliedLayers.Select(FormatLayer));
                        ImGui.TextColored(col, $"Target [{targetLabel}] ({classified.SummaryLabel})  ->  {chain}");
                    }
                }
                else
                {
                    var resolved = _customizePlusRuntime.ResolveAssignmentForActor(classified);
                    var col = resolved.Mode switch
                    {
                        CustomizePlusAssignmentMode.Disable => new Vector4(0.95f, 0.45f, 0.45f, 1f),
                        _ => new Vector4(0.68f, 0.72f, 0.80f, 1f),
                    };
                    ImGui.TextColored(col, $"Target [{targetLabel}] ({classified.SummaryLabel})  ->  {resolved.ProfileName}  [{resolved.ResolutionLabel}]");
                }
            }
        }

        ImGui.Separator();

        var avail = ImGui.GetContentRegionAvail();
        var leftWidth = Math.Clamp(avail.X * 0.22f, 215f, 275f);

        // LEFT PANE: Penumbra-style saved Customize+ profile list (clicking lights up assigned groups in green)
        if (ImGui.BeginChild("CPlusProfileListPane", new Vector2(leftWidth, -1), true))
        {
            ImGui.TextColored(new Vector4(0.62f, 0.85f, 1f, 1f), $"Profiles ({profiles.Count})");
            var refreshBtnW = 68f;
            ImGui.SameLine(MathF.Max(110f, leftWidth - refreshBtnW - 14f));
            if (ImGui.SmallButton("Refresh##cp_refresh_list"))
            {
                _cplusIpc.RefreshAvailability();
                _cplusIpc.InvalidateProfilesCache();
                profiles = _cplusIpc.GetSavedProfiles(forceRefresh: true);
                (profileDisplayLookup, profileAssignedGroupsLookup) = BuildCustomizePlusProfileDisplayLookups(profiles, incognito);
            }

            ImGui.SetNextItemWidth(-1);
            ImGui.InputTextWithHint("##cp_prof_search", "Filter profiles...", ref _cpProfileSearch, 96);
            ImGui.Separator();

            if (ImGui.BeginChild("CPlusProfileScroll", new Vector2(-1, -1), false))
            {
                DrawSelectableProfileListRow("Unassigned", "Unassigned", "Clear assignment (inherit)", true, 0, true, incognito);
                DrawSelectableProfileListRow("Disable", "Disable", "Block inherited profiles on group", true, 0, false, incognito);
                ImGui.Separator();

                var pq = _cpProfileSearch.Trim();
                foreach (var prof in profiles)
                {
                    var visibleName = profileDisplayLookup.TryGetValue(prof.UniqueId, out var resolvedName)
                        ? resolvedName
                        : prof.Name;

                    if (!string.IsNullOrEmpty(pq))
                    {
                        var matched = incognito
                            ? visibleName.Contains(pq, StringComparison.OrdinalIgnoreCase)
                            : prof.Name.Contains(pq, StringComparison.OrdinalIgnoreCase) ||
                              prof.VirtualPath.Contains(pq, StringComparison.OrdinalIgnoreCase);
                        if (!matched)
                            continue;
                    }

                    var key = prof.UniqueId.ToString("N");
                    var badge = prof.BoneCount > 0 ? $"{prof.BoneCount}b" : string.Empty;
                    string sub;
                    if (incognito)
                    {
                        var assignedGroupsText = profileAssignedGroupsLookup.TryGetValue(prof.UniqueId, out var groupNames) && groupNames.Count > 0
                            ? $"Assigned To: {string.Join(", ", groupNames)}"
                            : "Not currently assigned to any group";
                        sub = prof.IsEnabled ? assignedGroupsText : $"{assignedGroupsText} (Disabled)";
                    }
                    else
                    {
                        sub = !string.IsNullOrWhiteSpace(prof.VirtualPath)
                            ? $"{prof.VirtualPath} {(prof.IsEnabled ? "" : "(Off)")}".Trim()
                            : prof.IsEnabled ? $"{prof.SourceKind}" : $"{prof.SourceKind} · Disabled";
                    }

                    var display = prof.BoneCount > 0 ? $"{visibleName} ({badge})" : visibleName;
                    DrawSelectableProfileListRow(key, display, sub, prof.IsEnabled, prof.BoneCount, false, incognito, visibleName, prof);
                }

                if (profiles.Count == 0)
                {
                    ImGui.Spacing();
                    ImGui.TextDisabled("No Customize+ profiles found.\nOpen Customize+ or add profiles to\npluginConfigs/CustomizePlus/profiles.");
                }

                ImGui.EndChild();
            }

            ImGui.EndChild();
        }

        ImGui.SameLine(0, 6f);

        // RIGHT PANE: Unified Penumbra-style Group Assignments Grid (PC, NPC, Children, Elderly, Minions, Mounts, Fashion, Others)
        if (ImGui.BeginChild("CPlusAssignmentsRightPane", new Vector2(-1, -1), true))
        {
            DrawCustomizePlusGroupGrid(profiles, profileDisplayLookup, incognito);
            ImGui.EndChild();
        }
    }

    private (Dictionary<Guid, string> DisplayNames, Dictionary<Guid, List<string>> AssignedGroups) BuildCustomizePlusProfileDisplayLookups(
        IReadOnlyList<CustomizePlusSavedProfileInfo> profiles,
        bool incognito)
    {
        var displayNames = new Dictionary<Guid, string>(profiles.Count);
        var assignedGroups = new Dictionary<Guid, List<string>>();

        if (!incognito)
        {
            foreach (var prof in profiles)
                displayNames[prof.UniqueId] = prof.Name;
            return (displayNames, assignedGroups);
        }

        var activeGroupsByProfile = new Dictionary<Guid, List<string>>();
        var pausedGroupsByProfile = new Dictionary<Guid, List<string>>();

        foreach (var assign in _config.CustomizePlusGroupAssignments)
        {
            if (string.IsNullOrWhiteSpace(assign.GroupKey))
                continue;

            var groupTitle = RaceGenderCatalog.GroupByKey.TryGetValue(assign.GroupKey, out var def)
                ? def.DisplayName
                : assign.GroupKey;

            if (assign.IsTemporarilyUnassigned)
            {
                if (assign.StashedMode == CustomizePlusAssignmentMode.Profile &&
                    assign.StashedProfileId is { } spid &&
                    spid != Guid.Empty)
                {
                    if (!pausedGroupsByProfile.TryGetValue(spid, out var plist))
                    {
                        plist = [];
                        pausedGroupsByProfile[spid] = plist;
                    }
                    if (!plist.Contains(groupTitle, StringComparer.OrdinalIgnoreCase))
                        plist.Add(groupTitle);
                }
            }
            else if (assign.Mode == CustomizePlusAssignmentMode.Profile &&
                     assign.ProfileId is { } pid &&
                     pid != Guid.Empty)
            {
                if (!activeGroupsByProfile.TryGetValue(pid, out var alist))
                {
                    alist = [];
                    activeGroupsByProfile[pid] = alist;
                }
                if (!alist.Contains(groupTitle, StringComparer.OrdinalIgnoreCase))
                    alist.Add(groupTitle);
            }
        }

        foreach (var prof in profiles)
        {
            if (activeGroupsByProfile.TryGetValue(prof.UniqueId, out var activeList) && activeList.Count > 0)
                assignedGroups[prof.UniqueId] = activeList;
            else if (pausedGroupsByProfile.TryGetValue(prof.UniqueId, out var pausedList) && pausedList.Count > 0)
                assignedGroups[prof.UniqueId] = pausedList;

            displayNames[prof.UniqueId] = prof.UniqueId.ToString("N")[..8];
        }

        return (displayNames, assignedGroups);
    }

    private void DrawSelectableProfileListRow(
        string key,
        string label,
        string tooltipSub,
        bool isEnabled,
        int boneCount,
        bool isSpecialUnassigned,
        bool incognito,
        string? displayNameOverride = null,
        CustomizePlusSavedProfileInfo? profileObj = null)
    {
        var isSelected = string.Equals(_cpSelectedProfileKey, key, StringComparison.OrdinalIgnoreCase);

        if (isSelected)
            ImGui.PushStyleColor(ImGuiCol.Header, new Vector4(0.20f, 0.48f, 0.29f, 0.90f));
        else if (string.Equals(key, "Disable", StringComparison.OrdinalIgnoreCase))
            ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(0.95f, 0.56f, 0.56f, 1f));
        else if (isSpecialUnassigned)
            ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(0.72f, 0.76f, 0.84f, 1f));
        else if (!isEnabled)
            ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(0.56f, 0.58f, 0.64f, 1f));

        if (ImGui.Selectable($"{label}##cp_prof_{key}", isSelected))
            _cpSelectedProfileKey = key;

        if (isSelected || string.Equals(key, "Disable", StringComparison.OrdinalIgnoreCase) || isSpecialUnassigned || !isEnabled)
            ImGui.PopStyleColor();

        var resolvedDragOrTipName = profileObj is not null
            ? (incognito && !string.IsNullOrWhiteSpace(displayNameOverride) ? displayNameOverride : profileObj.Name)
            : label;

        if (ImGui.BeginDragDropSource())
        {
            ImGui.SetDragDropPayload("CPLUS_PROFILE", []);
            _cpSelectedProfileKey = key;
            ImGui.TextUnformatted(profileObj is not null ? $"Assign: {resolvedDragOrTipName}" : $"Assign: {key}");
            ImGui.EndDragDropSource();
        }

        if (ImGui.IsItemHovered())
        {
            var tip = profileObj is not null
                ? $"{resolvedDragOrTipName}\nBones: {boneCount} | Priority: {profileObj.Priority}\n{tooltipSub}\n\nDrag onto any tile or Ctrl+Click a tile to assign."
                : $"{label}\n{tooltipSub}\n\nDrag onto any tile or Ctrl+Click a tile to set.";
            ImGui.SetTooltip(tip);
        }
    }

    private void DrawCustomizePlusGroupGrid(
        IReadOnlyList<CustomizePlusSavedProfileInfo> profiles,
        IReadOnlyDictionary<Guid, string> profileDisplayLookup,
        bool incognito)
    {
        ImGui.SetNextItemWidth(240f);
        ImGui.InputTextWithHint("##cp_grp_filter", "Filter race, clan, gender, entity...", ref _cpGroupSearch, 64);
        ImGui.SameLine(0, 10f);
        ImGui.TextDisabled("Click: Pick  |  Ctrl+Click / Drag: Assign Selected  |  Shift+Click: Toggle Paused  |  Right-Click: Unassign");
        ImGui.Separator();

        var assignmentByGroup = _config.CustomizePlusGroupAssignments
            .Where(g => !string.IsNullOrWhiteSpace(g.GroupKey))
            .ToDictionary(g => g.GroupKey, StringComparer.OrdinalIgnoreCase);

        if (!ImGui.BeginChild("CPlusGroupGridScroll", new Vector2(-1, -1), false))
        {
            ImGui.EndChild();
            return;
        }

        var gq = _cpGroupSearch.Trim();
        var filtered = RaceGenderCatalog.AllGroups.Where(g =>
        {
            if (_config.CustomizePlusShowAssignedOnly)
            {
                if (!assignmentByGroup.TryGetValue(g.Key, out var a) ||
                    (a.Mode == CustomizePlusAssignmentMode.Unassigned && !a.IsTemporarilyUnassigned))
                    return false;
            }
            if (!string.IsNullOrEmpty(gq) &&
                !g.DisplayName.Contains(gq, StringComparison.OrdinalIgnoreCase) &&
                !g.ShortTag.Contains(gq, StringComparison.OrdinalIgnoreCase) &&
                !g.Key.Contains(gq, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            return true;
        }).ToList();

        const int columns = 4;
        var spacing = 8f;
        var availW = ImGui.GetContentRegionAvail().X;
        var cardW = MathF.Max(135f, (availW - spacing * (columns - 1) - 6f) / columns);
        var cardH = 44f;
        var io = ImGui.GetIO();
        var drawList = ImGui.GetWindowDrawList();

        var enabledById = profiles.ToDictionary(p => p.UniqueId, p => p.IsEnabled);

        for (var i = 0; i < filtered.Count; i++)
        {
            var grp = filtered[i];
            if (i % columns != 0)
                ImGui.SameLine(0, spacing);

            assignmentByGroup.TryGetValue(grp.Key, out var assign);
            var mode = assign?.Mode ?? CustomizePlusAssignmentMode.Unassigned;
            var assignedId = assign?.ProfileId;
            var isPaused = assign?.IsTemporarilyUnassigned == true;
            var isDisabledInCPlus = !isPaused &&
                                    mode == CustomizePlusAssignmentMode.Profile &&
                                    assignedId is { } cpid &&
                                    enabledById.TryGetValue(cpid, out var cplusEnabled) &&
                                    !cplusEnabled;

            var stashedLabel = assign is not null && isPaused
                ? (assign.StashedMode == CustomizePlusAssignmentMode.Disable
                    ? "Disable"
                    : assign.StashedProfileId is { } spid && profileDisplayLookup.TryGetValue(spid, out var liveStashed)
                        ? liveStashed
                        : incognito && assign.StashedProfileId is { } spidFallback && spidFallback != Guid.Empty
                            ? spidFallback.ToString("N")[..8]
                            : !string.IsNullOrWhiteSpace(assign.StashedProfileName)
                                ? assign.StashedProfileName
                                : "Profile")
                : string.Empty;

            var assignedBaseText = isPaused
                ? $"Paused ({stashedLabel})"
                : mode switch
                {
                    CustomizePlusAssignmentMode.Disable => "Disable",
                    CustomizePlusAssignmentMode.Profile when assignedId is { } pid && profileDisplayLookup.TryGetValue(pid, out var liveName) => liveName,
                    CustomizePlusAssignmentMode.Profile when incognito && assignedId is { } pidFallback && pidFallback != Guid.Empty => pidFallback.ToString("N")[..8],
                    CustomizePlusAssignmentMode.Profile when !string.IsNullOrWhiteSpace(assign?.ProfileName) => assign!.ProfileName,
                    CustomizePlusAssignmentMode.Profile => "(Missing Profile)",
                    _ => "Unassigned",
                };
            var assignedText = isDisabledInCPlus ? $"{assignedBaseText} (Paused in C+)" : assignedBaseText;

            // Highlight matching tiles in green when selected in the Left Pane
            var isHighlightedMatch =
                !isPaused &&
                ((string.Equals(_cpSelectedProfileKey, "Unassigned", StringComparison.OrdinalIgnoreCase) && mode == CustomizePlusAssignmentMode.Unassigned) ||
                 (string.Equals(_cpSelectedProfileKey, "Disable", StringComparison.OrdinalIgnoreCase) && mode == CustomizePlusAssignmentMode.Disable) ||
                 (mode == CustomizePlusAssignmentMode.Profile &&
                  assignedId is { } aid &&
                  string.Equals(_cpSelectedProfileKey, aid.ToString("N"), StringComparison.OrdinalIgnoreCase)));

            var cardPos = ImGui.GetCursorScreenPos();
            var cardEnd = cardPos + new Vector2(cardW, cardH);

            ImGui.InvisibleButton($"##cp_tile_{grp.Key}", new Vector2(cardW, cardH));
            var hovered = ImGui.IsItemHovered();

            uint bgCol;
            uint borderCol;
            if (isPaused)
            {
                bgCol = hovered
                    ? ImGui.GetColorU32(new Vector4(0.24f, 0.21f, 0.16f, 1f))
                    : ImGui.GetColorU32(new Vector4(0.18f, 0.16f, 0.13f, 1f));
                borderCol = ImGui.GetColorU32(new Vector4(0.82f, 0.68f, 0.34f, 0.85f));
            }
            else if (isHighlightedMatch)
            {
                bgCol = hovered
                    ? ImGui.GetColorU32(new Vector4(0.24f, 0.56f, 0.34f, 1f))
                    : ImGui.GetColorU32(new Vector4(0.19f, 0.46f, 0.28f, 1f));
                borderCol = ImGui.GetColorU32(new Vector4(0.40f, 0.85f, 0.52f, 1f));
            }
            else if (mode == CustomizePlusAssignmentMode.Disable)
            {
                bgCol = hovered
                    ? ImGui.GetColorU32(new Vector4(0.32f, 0.16f, 0.17f, 1f))
                    : ImGui.GetColorU32(new Vector4(0.24f, 0.13f, 0.14f, 1f));
                borderCol = ImGui.GetColorU32(new Vector4(0.82f, 0.38f, 0.38f, 0.85f));
            }
            else if (mode == CustomizePlusAssignmentMode.Profile)
            {
                bgCol = hovered
                    ? ImGui.GetColorU32(new Vector4(0.22f, 0.24f, 0.29f, 1f))
                    : ImGui.GetColorU32(new Vector4(0.16f, 0.18f, 0.22f, 1f));
                borderCol = ImGui.GetColorU32(new Vector4(0.90f, 0.65f, 0.28f, 0.85f));
            }
            else
            {
                bgCol = hovered
                    ? ImGui.GetColorU32(new Vector4(0.20f, 0.21f, 0.25f, 1f))
                    : ImGui.GetColorU32(new Vector4(0.14f, 0.15f, 0.18f, 1f));
                borderCol = ImGui.GetColorU32(new Vector4(0.32f, 0.34f, 0.40f, 0.85f));
            }

            drawList.AddRectFilled(cardPos, cardEnd, bgCol, 3f);
            drawList.AddRect(cardPos, cardEnd, borderCol, 3f, ImDrawFlags.None, isHighlightedMatch ? 1.5f : 1f);

            // Top-left: Group Name
            var titleCol = ImGui.GetColorU32(new Vector4(0.95f, 0.96f, 0.98f, 1f));
            drawList.PushClipRect(cardPos + new Vector2(6f, 3f), cardEnd - new Vector2(6f, 3f), true);
            drawList.AddText(cardPos + new Vector2(7f, 4f), titleCol, grp.DisplayName);

            // Bottom-right: Assigned Profile / Paused / Unassigned / Disable
            var valSize = ImGui.CalcTextSize(assignedText);
            var valX = MathF.Max(cardPos.X + 7f, cardEnd.X - valSize.X - 7f);
            var valCol = isPaused
                ? ImGui.GetColorU32(new Vector4(0.94f, 0.78f, 0.40f, 0.95f))
                : mode switch
                {
                    CustomizePlusAssignmentMode.Profile => ImGui.GetColorU32(new Vector4(0.92f, 0.94f, 0.98f, 1f)),
                    CustomizePlusAssignmentMode.Disable => ImGui.GetColorU32(new Vector4(0.98f, 0.62f, 0.62f, 1f)),
                    _ => ImGui.GetColorU32(isHighlightedMatch ? new Vector4(0.86f, 0.94f, 0.88f, 0.95f) : new Vector4(0.55f, 0.58f, 0.64f, 1f)),
                };
            drawList.AddText(new Vector2(valX, cardEnd.Y - valSize.Y - 4f), valCol, assignedText);
            drawList.PopClipRect();

            // Drag-Drop assignment directly onto card
            if (ImGui.BeginDragDropTarget())
            {
                if (ImGui.AcceptDragDropPayload("CPLUS_PROFILE").Delivery)
                    ApplySelectedLeftProfileToGroup(grp.Key, profiles);
                ImGui.EndDragDropTarget();
            }

            // Click actions
            if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
            {
                SetGroupAssignment(grp.Key, CustomizePlusAssignmentMode.Unassigned, null, string.Empty);
            }
            else if (ImGui.IsItemClicked(ImGuiMouseButton.Left))
            {
                if (io.KeyShift)
                {
                    ToggleTemporaryGroupUnassigned(grp.Key, profiles, profileDisplayLookup, incognito);
                }
                else if (io.KeyCtrl)
                {
                    ApplySelectedLeftProfileToGroup(grp.Key, profiles);
                }
                else
                {
                    _cpPopupGroupKey = grp.Key;
                    _cpPopupProfileSearch = string.Empty;
                    ImGui.OpenPopup($"CPlusTilePopup_{grp.Key}");
                }
            }

            if (hovered)
            {
                var chainText = string.Join(" > ", RaceGenderCatalog.ExpandGroupChain(grp.Key)
                    .Select(k => RaceGenderCatalog.GroupByKey.TryGetValue(k, out var gd) ? gd.DisplayName : k));
                var stateNote = isPaused ? $"\nTemporarily Unassigned (Shift+Click again to restore '{stashedLabel}')" : string.Empty;
                ImGui.SetTooltip($"{grp.DisplayName}\nAssigned: {assignedText}{stateNote}\nFallback Chain: {chainText}\n\nClick: Choose profile | Ctrl+Click: Assign selected | Shift+Click: Toggle Assigned/Unassigned | Right-Click: Unassign");
            }

            if (ImGui.BeginPopup($"CPlusTilePopup_{grp.Key}"))
            {
                ImGui.TextColored(new Vector4(0.62f, 0.85f, 1f, 1f), grp.DisplayName);
                ImGui.SetNextItemWidth(220f);
                ImGui.InputTextWithHint("##cp_pop_search", "Filter profiles...", ref _cpPopupProfileSearch, 64);
                ImGui.Separator();

                if (ImGui.Selectable("Unassigned (Inherit)", !isPaused && mode == CustomizePlusAssignmentMode.Unassigned))
                    SetGroupAssignment(grp.Key, CustomizePlusAssignmentMode.Unassigned, null, string.Empty);

                if (ImGui.Selectable("Disable (Block Inheritance)", !isPaused && mode == CustomizePlusAssignmentMode.Disable))
                    SetGroupAssignment(grp.Key, CustomizePlusAssignmentMode.Disable, null, "Disable");

                ImGui.Separator();
                var pqPop = _cpPopupProfileSearch.Trim();
                if (ImGui.BeginChild("CPlusPopupScroll", new Vector2(240f, 220f), false))
                {
                    foreach (var p in profiles)
                    {
                        var popDisplayName = profileDisplayLookup.TryGetValue(p.UniqueId, out var dn) ? dn : p.Name;
                        if (!string.IsNullOrEmpty(pqPop) && !popDisplayName.Contains(pqPop, StringComparison.OrdinalIgnoreCase))
                            continue;
                        var pSel = !isPaused && mode == CustomizePlusAssignmentMode.Profile && assignedId == p.UniqueId;
                        if (ImGui.Selectable($"{popDisplayName}##pop_{p.UniqueId}", pSel))
                        {
                            SetGroupAssignment(grp.Key, CustomizePlusAssignmentMode.Profile, p.UniqueId, p.Name);
                            ImGui.CloseCurrentPopup();
                        }
                    }
                    ImGui.EndChild();
                }

                ImGui.EndPopup();
            }
        }

        ImGui.EndChild();
    }

    private void ToggleTemporaryGroupUnassigned(
        string groupKey,
        IReadOnlyList<CustomizePlusSavedProfileInfo> profiles,
        IReadOnlyDictionary<Guid, string> profileDisplayLookup,
        bool incognito)
    {
        var idx = _config.CustomizePlusGroupAssignments.FindIndex(g =>
            string.Equals(g.GroupKey, groupKey, StringComparison.OrdinalIgnoreCase));

        if (idx < 0)
            return;

        var entry = _config.CustomizePlusGroupAssignments[idx];
        var grpName = RaceGenderCatalog.GroupByKey.TryGetValue(groupKey, out var def) ? def.DisplayName : groupKey;

        if (entry.IsTemporarilyUnassigned)
        {
            var restoredName = entry.StashedProfileName;
            if (entry.StashedProfileId is { } spid)
            {
                var liveMatch = profiles.FirstOrDefault(p => p.UniqueId == spid);
                if (liveMatch is not null)
                    restoredName = liveMatch.Name;
            }

            entry.Mode = entry.StashedMode;
            entry.ProfileId = entry.StashedProfileId;
            entry.ProfileName = restoredName;
            entry.IsTemporarilyUnassigned = false;
            entry.StashedMode = CustomizePlusAssignmentMode.Unassigned;
            entry.StashedProfileId = null;
            entry.StashedProfileName = string.Empty;

            if (entry.Mode == CustomizePlusAssignmentMode.Unassigned)
                _config.CustomizePlusGroupAssignments.RemoveAt(idx);

            SaveAndInvalidateCustomizePlus();
            var displayRestored = incognito
                ? (entry.ProfileId is { } rpid && profileDisplayLookup.TryGetValue(rpid, out var maskedName) ? maskedName : grpName)
                : restoredName;
            _statusMessage = $"Restored '{displayRestored}' on group '{grpName}'.";
        }
        else if (entry.Mode != CustomizePlusAssignmentMode.Unassigned)
        {
            var stashedName = entry.Mode == CustomizePlusAssignmentMode.Disable ? "Disable" : entry.ProfileName;
            var displayStashed = incognito && entry.Mode != CustomizePlusAssignmentMode.Disable
                ? (entry.ProfileId is { } pid && profileDisplayLookup.TryGetValue(pid, out var maskedName) ? maskedName : grpName)
                : stashedName;
            entry.StashedMode = entry.Mode;
            entry.StashedProfileId = entry.ProfileId;
            entry.StashedProfileName = entry.ProfileName;
            entry.Mode = CustomizePlusAssignmentMode.Unassigned;
            entry.ProfileId = null;
            entry.ProfileName = string.Empty;
            entry.IsTemporarilyUnassigned = true;

            SaveAndInvalidateCustomizePlus();
            _statusMessage = $"Temporarily unassigned '{grpName}' (Shift+Click again to restore '{displayStashed}').";
        }
    }

    private void ApplySelectedLeftProfileToGroup(string groupKey, IReadOnlyList<CustomizePlusSavedProfileInfo> profiles)
    {
        if (string.Equals(_cpSelectedProfileKey, "Unassigned", StringComparison.OrdinalIgnoreCase))
        {
            SetGroupAssignment(groupKey, CustomizePlusAssignmentMode.Unassigned, null, string.Empty);
        }
        else if (string.Equals(_cpSelectedProfileKey, "Disable", StringComparison.OrdinalIgnoreCase))
        {
            SetGroupAssignment(groupKey, CustomizePlusAssignmentMode.Disable, null, "Disable");
        }
        else if (Guid.TryParse(_cpSelectedProfileKey, out var pid))
        {
            var p = profiles.FirstOrDefault(x => x.UniqueId == pid);
            SetGroupAssignment(groupKey, CustomizePlusAssignmentMode.Profile, pid, p?.Name ?? pid.ToString("N")[..8]);
        }
    }

    private void SetGroupAssignment(string groupKey, CustomizePlusAssignmentMode mode, Guid? profileId, string profileName)
    {
        var idx = _config.CustomizePlusGroupAssignments.FindIndex(g =>
            string.Equals(g.GroupKey, groupKey, StringComparison.OrdinalIgnoreCase));

        if (mode == CustomizePlusAssignmentMode.Unassigned)
        {
            if (idx >= 0)
                _config.CustomizePlusGroupAssignments.RemoveAt(idx);
        }
        else
        {
            var entry = new CustomizePlusGroupAssignment
            {
                GroupKey = groupKey,
                Mode = mode,
                ProfileId = profileId,
                ProfileName = profileName,
                IsTemporarilyUnassigned = false,
                StashedMode = CustomizePlusAssignmentMode.Unassigned,
                StashedProfileId = null,
                StashedProfileName = string.Empty,
            };
            if (idx >= 0)
                _config.CustomizePlusGroupAssignments[idx] = entry;
            else
                _config.CustomizePlusGroupAssignments.Add(entry);
        }

        SaveAndInvalidateCustomizePlus();
    }

    private void SaveAndInvalidateCustomizePlus()
    {
        _pluginInterface.SavePluginConfig(_config);
        _customizePlusRuntime.InvalidateAssignments();
    }
}
