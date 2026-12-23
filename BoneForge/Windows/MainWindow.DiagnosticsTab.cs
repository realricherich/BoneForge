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
    private void DrawPenumbraDiagnosticsTab(IGameObject? liveObj)
    {
        var targetObjIdx = liveObj?.ObjectIndex ?? 0;
        if (_diagReport is null && _config.DiagnosticsAutoScan)
            _diagReport = _penumbraDiagnostics.RunScan(_diagSelectedCollectionId, targetObjIdx);

        var rep = _diagReport;

        ImGui.TextColored(new Vector4(0.55f, 0.82f, 1f, 1f), "Penumbra Active Collection Mod & Animation Diagnostics");
        DrawHelpTooltip(
            "Mod & Animation Diagnostics",
            "Scans all enabled mods in the active or selected Penumbra collection (including inheritance & BoneForge swaps) across .pap, .sklb, .skp, .mdl, .phyb, .kdb, .pbd, .bnmb, .tmb, .eid, .avfx, .mtrl, .tex, .shpk, .scd, and Penumbra manipulations (Est/Atch/Rsp/Imc/Eqp/Eqdp/Gmp) to catch missing bones, corrupt Havok/MDL/Phyb data, cross-race mismatches, or mod conflicts that can distort or crash custom animations.");

        if (ImGui.Button("Scan Collection##diag_scan"))
            _diagReport = _penumbraDiagnostics.RunScan(_diagSelectedCollectionId, targetObjIdx);

        ImGui.SameLine();
        if (ImGui.Button("Use Live Target Collection##diag_live_coll"))
        {
            var (liveCollId, _) = _penumbraGlamourerIpc.GetActiveCollectionForDiagnostics(targetObjIdx);
            _diagSelectedCollectionId = liveCollId != Guid.Empty ? liveCollId : null;
            _diagReport = _penumbraDiagnostics.RunScan(_diagSelectedCollectionId, targetObjIdx);
        }

        if (rep is null)
        {
            ImGui.Separator();
            ImGui.TextDisabled("Auto-scan on tab open is disabled in Settings. Click 'Scan Collection' to run diagnostics.");
            return;
        }

        if (rep.AvailableCollections.Count > 0)
        {
            ImGui.SameLine();
            ImGui.SetNextItemWidth(240f);
            var previewColl = $"{rep.ActiveCollectionName}##diag_coll";
            if (ImGui.BeginCombo("##diag_coll_combo", previewColl))
            {
                foreach (var c in rep.AvailableCollections)
                {
                    var selected = c.Id == rep.ActiveCollectionId;
                    if (ImGui.Selectable($"{c.Name} ({c.EnabledModCount} enabled)##{c.Id}", selected))
                    {
                        _diagSelectedCollectionId = c.Id;
                        _diagReport = _penumbraDiagnostics.RunScan(_diagSelectedCollectionId, targetObjIdx);
                    }
                }
                ImGui.EndCombo();
            }
        }

        ImGui.SameLine();
        ImGui.TextDisabled($"Scanned {rep.ScannedAt.LocalDateTime:HH:mm:ss}  |  Penumbra: {(rep.IsPenumbraRunning ? rep.PenumbraVersionText : "Offline")}  |  Enabled Mods: {rep.TotalEnabledMods}  |  Mods Scanned: {rep.AnimAffectingModCount}");

        if (!string.IsNullOrWhiteSpace(rep.PenumbraModRoot))
            ImGui.TextDisabled($"Mod Root: {rep.PenumbraModRoot}");

        if (!string.IsNullOrWhiteSpace(rep.PluginIssueTitle))
        {
            ImGui.Spacing();
            ImGui.PushStyleColor(ImGuiCol.ChildBg, new Vector4(0.32f, 0.14f, 0.10f, 0.72f));
            if (ImGui.BeginChild("##diag_plugin_issue", new Vector2(-1, 86f), true))
            {
                ImGui.TextColored(new Vector4(0.98f, 0.76f, 0.25f, 1f), $"Penumbra Plugin Notice: {rep.PluginIssueTitle}");
                if (!string.IsNullOrWhiteSpace(rep.PluginIssueDetails))
                    ImGui.TextWrapped(rep.PluginIssueDetails);
                if (!string.IsNullOrWhiteSpace(rep.PluginIssueMitigation))
                    ImGui.TextColored(new Vector4(0.58f, 0.92f, 0.65f, 1f), $"Action: {rep.PluginIssueMitigation}");
            }
            ImGui.EndChild();
            ImGui.PopStyleColor();
            return;
        }

        ImGui.Separator();

        // Severity filter + Summary counts
        ImGui.TextColored(new Vector4(0.95f, 0.35f, 0.35f, 1f), $"Errors: {rep.ErrorCount}");
        ImGui.SameLine();
        ImGui.Checkbox("Show Errors##diag_err", ref _diagShowErrors);

        ImGui.SameLine();
        ImGui.TextColored(new Vector4(0.96f, 0.76f, 0.28f, 1f), $"Warnings: {rep.WarningCount}");
        ImGui.SameLine();
        ImGui.Checkbox("Show Warnings##diag_warn", ref _diagShowWarnings);

        ImGui.SameLine();
        ImGui.TextColored(new Vector4(0.45f, 0.85f, 0.98f, 1f), $"Info: {rep.InfoCount}");
        ImGui.SameLine();
        ImGui.Checkbox("Show Info##diag_info", ref _diagShowInfo);

        ImGui.SameLine();
        ImGui.SetNextItemWidth(260f);
        ImGui.InputTextWithHint("##diag_search", "Filter by mod name, .pap/.sklb/.mdl/.phyb path, or issue...", ref _diagSearch, 96);

        ImGui.Separator();

        var q = _diagSearch.Trim();
        var filtered = rep.Items.Where(it =>
        {
            if (it.Severity == DiagnosticSeverity.Error && !_diagShowErrors) return false;
            if (it.Severity == DiagnosticSeverity.Warning && !_diagShowWarnings) return false;
            if (it.Severity == DiagnosticSeverity.Info && !_diagShowInfo) return false;

            if (!string.IsNullOrEmpty(q) &&
                !it.ModName.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !it.GamePath.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !it.Title.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !it.Details.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !it.Category.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            return true;
        }).ToList();

        if (filtered.Count == 0)
        {
            ImGui.Spacing();
            ImGui.TextColored(
                new Vector4(0.45f, 0.90f, 0.55f, 1f),
                rep.Items.Count == 0
                    ? $"No animation, skeleton, model, or mod issues detected in collection '{rep.ActiveCollectionName}'."
                    : "No diagnostic entries match your current severity/search filters.");
            return;
        }

        const ImGuiTableFlags tableFlags = ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable | ImGuiTableFlags.ScrollY | ImGuiTableFlags.SizingStretchProp;
        if (ImGui.BeginTable("PenumbraDiagTable", 5, tableFlags, new Vector2(-1, -1)))
        {
            ImGui.TableSetupScrollFreeze(0, 1);
            ImGui.TableSetupColumn("Severity", ImGuiTableColumnFlags.WidthFixed, 78f);
            ImGui.TableSetupColumn("Affected Mod", ImGuiTableColumnFlags.WidthFixed, 190f);
            ImGui.TableSetupColumn("Category", ImGuiTableColumnFlags.WidthFixed, 155f);
            ImGui.TableSetupColumn("Asset Path", ImGuiTableColumnFlags.WidthStretch, 0.36f);
            ImGui.TableSetupColumn("Issue & Recommended Action", ImGuiTableColumnFlags.WidthStretch, 0.64f);
            ImGui.TableHeadersRow();

            for (var i = 0; i < filtered.Count; i++)
            {
                var item = filtered[i];
                ImGui.TableNextRow();
                ImGui.PushID($"diag_{i}");

                // Col 0: Severity badge
                ImGui.TableNextColumn();
                var (sevText, sevColor) = item.Severity switch
                {
                    DiagnosticSeverity.Error => ("ERROR", new Vector4(0.98f, 0.32f, 0.32f, 1f)),
                    DiagnosticSeverity.Warning => ("WARN", new Vector4(0.98f, 0.78f, 0.25f, 1f)),
                    _ => ("INFO", new Vector4(0.50f, 0.84f, 1.0f, 1f)),
                };
                ImGui.TextColored(sevColor, sevText);

                // Col 1: Mod Name + Priority
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(item.ModName);
                ImGui.TextDisabled($"Priority {item.Priority}");

                // Col 2: Category
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(item.Category);

                // Col 3: GamePath
                ImGui.TableNextColumn();
                ImGui.TextWrapped(string.IsNullOrEmpty(item.GamePath) ? "(collection-wide)" : item.GamePath);

                // Col 4: Details + Expandable mitigation
                ImGui.TableNextColumn();
                ImGui.TextColored(sevColor, item.Title);
                var rowKey = $"{i}_{item.ModDirectory}_{item.GamePath}";
                var expanded = string.Equals(_diagExpandedKey, rowKey, StringComparison.Ordinal);
                ImGui.TextWrapped(item.Details);
                if (!string.IsNullOrWhiteSpace(item.Mitigation))
                {
                    if (expanded)
                    {
                        ImGui.TextColored(new Vector4(0.58f, 0.92f, 0.65f, 1f), $"Fix: {item.Mitigation}");
                        if (ImGui.SmallButton("Hide Fix"))
                            _diagExpandedKey = string.Empty;
                    }
                    else if (ImGui.SmallButton("Show Fix"))
                    {
                        _diagExpandedKey = rowKey;
                    }
                }

                ImGui.PopID();
            }

            ImGui.EndTable();
        }
    }

}
