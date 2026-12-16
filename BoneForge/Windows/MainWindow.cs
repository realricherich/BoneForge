using System.Numerics;
using BoneForge.Ipc;
using BoneForge.Models;
using BoneForge.Services;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace BoneForge.Windows;

public sealed class MainWindow : Window, IDisposable
{
    private readonly Configuration _config;
    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly ITargetManager _targetManager;
    private readonly IObjectTable _objectTable;
    private readonly SkeletonService _skeletonService;
    private readonly BoneInjector _boneInjector;
    private readonly ModBoneImporter _importer;
    private readonly CustomizePlusIpc _cplusIpc;
    private readonly PenumbraGlamourerIpc _penumbraGlamourerIpc;
    private readonly PenumbraAnimationDiagnostics _penumbraDiagnostics;
    private readonly GameModelAssetLoader _assetLoader;
    private readonly ModelViewerWidget _modelViewer;

    private string _npcDirectorySearch = string.Empty;
    private int _npcCategoryFilter = 0; // 0 = All, 1 = Live Scene, 2 = Bosses, 3 = Demi-Humans, 4 = Normal NPCs
    private int _npcExpansionFilter = 0; // 0 = ALL, 1..6 = ARR, HW, SB, SHB, EW, DT
    private string _demihumanSearch = string.Empty;
    private string _importFilePath = string.Empty;
    private string _statusMessage = string.Empty;
    private bool _overwriteOnImport = true;
    private bool _autoFollowGameTarget = true;
    private uint _lastObservedTargetId = 0;
    private int _selectedPackIndex = 0;
    private int _selectedDemihumanIndex = 0;
    private int _selectedHumanBaseIndex = 0;

    // Direct Catalog / Live / ENpc Model Inspection state
    private string? _selectedCatalogId = "titania";
    private uint? _selectedLiveObjectId = null;
    private GameModelAssetLoader.GameNpcMatch? _selectedGameNpc;
    private string _lastGameNpcQuery = string.Empty;
    private List<GameModelAssetLoader.GameNpcMatch> _cachedGameNpcMatches = [];
    private string? _selectedBoneName = "j_mune_l";
    private string? _requestedTab;
    private readonly Dictionary<string, ActiveBodyModStatus> _activeBodyModStatuses = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, BodyModAssetPayload> _activeBodyModPayloads = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _injectedBoneContextKeys = new(StringComparer.OrdinalIgnoreCase);
    private List<DemihumanEntry> _demihumanDatabase = [];
    private int _ignoredHumanBodyCount = 0;
    private bool _demiDatabasePopulated;

    // Glamourer NPC Profiles tab state (per-NPC savable overwriting injector + live-synced saved designs)
    private string _glamourEditingId = string.Empty;
    private string _glamourProfileName = string.Empty;
    private string _glamourActorPattern = string.Empty;
    private int _glamourModelId = 0;
    private string _glamourDesignData = string.Empty;
    private string _glamourSourceDesignId = string.Empty;
    private string _glamourSourceDesignPath = string.Empty;
    private bool _glamourSyncWithDesign = true;
    private bool _glamourAutoApply = true;
    private bool _glamourApplyEquip = true;
    private bool _glamourApplyCust = true;
    private bool _glamourPreserveBones = true;
    private bool _glamourCutsceneSafe = true;
    private bool _glamourForceHumanModelId = true;
    private string _glamourProfileSearch = string.Empty;
    private string _savedGlamourSearch = string.Empty;
    private List<SavedGlamourerDesign> _savedGlamourerDesigns = [];
    private bool _savedGlamourDesignsLoaded;
    private string _penumbraModDir = string.Empty;
    private int _lastObservedDesignSyncRev = 0;

    // Penumbra Mod & Animation Diagnostics tab state
    private PenumbraDiagnosticsReport? _diagReport;
    private Guid? _diagSelectedCollectionId;
    private string _diagSearch = string.Empty;
    private bool _diagShowErrors = true;
    private bool _diagShowWarnings = true;
    private bool _diagShowInfo = true;
    private string _diagExpandedKey = string.Empty;

    // Frame-level snapshot cache so ImGui Draw() doesn't re-scan skeletons every frame
    private string _cachedSnapKey = string.Empty;
    private long _cachedRulesHash;
    private nint _cachedLiveAddr;
    private long _lastLiveSnapTick;
    private ActorSkeletonSnapshot? _cachedSnapshot;

    private sealed record InspectionContext(
        bool IsCatalogModel,
        string ContextKey,
        string DisplayName,
        string AssetCode,
        uint ModelId,
        string SkeletonPath,
        string Notes,
        IGameObject? LiveObject,
        BossSkeletonPreset? BossPreset,
        DemihumanEntry? DemihumanEntry,
        ActorSkeletonSnapshot? Snapshot,
        IReadOnlyList<BoneInjectionRule> Rules,
        uint EnpcRowId = 0,
        IReadOnlyList<uint>? MergedEnpcRowIds = null,
        IReadOnlyList<uint>? MergedModelCharaIds = null);

    private static readonly (string Code, string Label, string Race, string Gender)[] HumanBases =
    [
        ("c0201", "c0201 — Midlander Adult Female", "Midlander", "Female"),
        ("c0101", "c0101 — Midlander Adult Male", "Midlander", "Male"),
        ("c0204", "c0204 — Midlander Child Female", "Midlander Child", "Female"),
        ("c0104", "c0104 — Midlander Child Male", "Midlander Child", "Male"),
        ("c0401", "c0401 — Highlander Female", "Highlander", "Female"),
        ("c0301", "c0301 — Highlander Male", "Highlander", "Male"),
        ("c0601", "c0601 — Elezen Adult Female", "Elezen", "Female"),
        ("c0501", "c0501 — Elezen Adult Male", "Elezen", "Male"),
        ("c0604", "c0604 — Elezen Child Female", "Elezen Child", "Female"),
        ("c0504", "c0504 — Elezen Child Male", "Elezen Child", "Male"),
        ("c1201", "c1201 — Lalafell Female", "Lalafell", "Female"),
        ("c1101", "c1101 — Lalafell Male", "Lalafell", "Male"),
        ("c0801", "c0801 — Miqo'te Adult Female", "Miqo'te", "Female"),
        ("c0701", "c0701 — Miqo'te Adult Male", "Miqo'te", "Male"),
        ("c0804", "c0804 — Miqo'te Child Female", "Miqo'te Child", "Female"),
        ("c0704", "c0704 — Miqo'te Child Male", "Miqo'te Child", "Male"),
        ("c1001", "c1001 — Roegadyn Female", "Roegadyn", "Female"),
        ("c0901", "c0901 — Roegadyn Male", "Roegadyn", "Male"),
        ("c1401", "c1401 — Au Ra Adult Female", "Au Ra", "Female"),
        ("c1301", "c1301 — Au Ra Adult Male", "Au Ra", "Male"),
        ("c1404", "c1404 — Au Ra Child Female", "Au Ra Child", "Female"),
        ("c1304", "c1304 — Au Ra Child Male", "Au Ra Child", "Male"),
        ("c1601", "c1601 — Hrothgar Female", "Hrothgar", "Female"),
        ("c1501", "c1501 — Hrothgar Male", "Hrothgar", "Male"),
        ("c1801", "c1801 — Viera Female", "Viera", "Female"),
        ("c1701", "c1701 — Viera Male", "Viera", "Male"),
    ];

    private static readonly string[] HumanBaseLabels = HumanBases.Select(h => h.Label).ToArray();
    private static readonly string[] BodyModPackLabels = BodyModPacks.ModPacks.Select(p => $"{p.Name} ({p.Bones.Count} bones)").ToArray();

    private readonly HashSet<string> _importCategoryFilters =
    [
        "Chest", "Pelvis & Glutes", "Torso", "Limbs", "Head & Face", "Appendages",
    ];

    public MainWindow(
        Configuration config,
        IDalamudPluginInterface pluginInterface,
        ITargetManager targetManager,
        IObjectTable objectTable,
        SkeletonService skeletonService,
        BoneInjector boneInjector,
        ModBoneImporter importer,
        CustomizePlusIpc cplusIpc,
        PenumbraGlamourerIpc penumbraGlamourerIpc,
        PenumbraAnimationDiagnostics penumbraDiagnostics,
        ITextureProvider textureProvider,
        GameModelAssetLoader assetLoader)
        : base("BoneForge — Live Model & Skeleton Editor###BoneForgeMain")
    {
        _config = config;
        _pluginInterface = pluginInterface;
        _targetManager = targetManager;
        _objectTable = objectTable;
        _skeletonService = skeletonService;
        _boneInjector = boneInjector;
        _importer = importer;
        _cplusIpc = cplusIpc;
        _penumbraGlamourerIpc = penumbraGlamourerIpc;
        _penumbraDiagnostics = penumbraDiagnostics;
        _assetLoader = assetLoader;
        _modelViewer = new ModelViewerWidget(textureProvider, assetLoader);
        _demihumanDatabase = [.. DemihumanCatalog.Entries];

        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(1040, 660),
            MaximumSize = new Vector2(1800, 1140),
        };
    }

    private void EnsureDemiHumanDatabasePopulated()
    {
        if (_demiDatabasePopulated)
            return;
        ReloadDemiHumanDatabase(selectFirstIfMissing: false);
    }

    private void ReloadDemiHumanDatabase(bool selectFirstIfMissing)
    {
        _demiDatabasePopulated = true;
        _demihumanDatabase.Clear();
        _cachedGameNpcMatches.Clear();
        _lastGameNpcQuery = string.Empty;

        var scan = _assetLoader.ScanDemiHumanDatabase();
        _demihumanDatabase = scan.Entries;
        _ignoredHumanBodyCount = scan.IgnoredHumanBodyCount;

        if (_demihumanDatabase.Count > 0 && _selectedDemihumanIndex >= _demihumanDatabase.Count)
            _selectedDemihumanIndex = 0;

        if (selectFirstIfMissing && _demihumanDatabase.Count > 0)
        {
            var first = _demihumanDatabase[0];
            _selectedCatalogId = first.Id;
            _selectedGameNpc = null;
            _selectedLiveObjectId = null;
            _selectedDemihumanIndex = 0;
            _selectedBoneName = first.HumanConversionRules.FirstOrDefault()?.BoneName
                ?? first.UniqueNativeBones.FirstOrDefault();
        }
    }

    public override void Draw()
    {
        if (_lastObservedDesignSyncRev != _penumbraGlamourerIpc.DesignSyncRevision)
        {
            _lastObservedDesignSyncRev = _penumbraGlamourerIpc.DesignSyncRevision;
            _savedGlamourerDesigns = _penumbraGlamourerIpc.ScanSavedGlamourerDesigns();
            _savedGlamourDesignsLoaded = true;
            _assetLoader.InvalidateCache();
            if (!string.IsNullOrWhiteSpace(_glamourEditingId))
            {
                var updated = _config.GlamourerProfiles.FirstOrDefault(p =>
                    string.Equals(p.Id, _glamourEditingId, StringComparison.OrdinalIgnoreCase));
                if (updated is not null)
                    LoadGlamourerProfileIntoEditor(updated);
            }
            _statusMessage = "Synced updated Glamourer design(s) live to NPC profiles.";
        }

        var explicitTarget = _targetManager.Target ?? _targetManager.GPoseTarget;
        if (_autoFollowGameTarget && explicitTarget is not null && explicitTarget.EntityId != _lastObservedTargetId)
        {
            _lastObservedTargetId = explicitTarget.EntityId;
            _selectedCatalogId = null;
            _selectedGameNpc = null;
            _selectedLiveObjectId = explicitTarget.EntityId;
        }
        else if (explicitTarget is null)
        {
            _lastObservedTargetId = 0;
        }

        var liveObj = ResolveLiveTarget();
        var ctx = BuildInspectionContext(liveObj);

        DrawContextHeader(ctx, liveObj);
        ImGui.Separator();

        if (!string.IsNullOrEmpty(_statusMessage))
        {
            ImGui.TextColored(new Vector4(0.45f, 0.85f, 0.55f, 1f), _statusMessage);
            ImGui.Separator();
        }

        if (ImGui.BeginTabBar("BoneForgeTabs"))
        {
            var viewerFlags = string.Equals(_requestedTab, "viewer", StringComparison.Ordinal)
                ? ImGuiTabItemFlags.SetSelected
                : ImGuiTabItemFlags.None;
            if (ImGui.BeginTabItem("Model Viewer", viewerFlags))
            {
                if (string.Equals(_requestedTab, "viewer", StringComparison.Ordinal))
                    _requestedTab = null;
                DrawModelViewerAndNpcListTab(ctx, liveObj);
                ImGui.EndTabItem();
            }

            if (ImGui.BeginTabItem("Body Mods & Human Swap"))
            {
                DrawBodyModAndHumanSwapTab(ctx, liveObj);
                ImGui.EndTabItem();
            }

            var glamFlags = string.Equals(_requestedTab, "glamourer", StringComparison.Ordinal)
                ? ImGuiTabItemFlags.SetSelected
                : ImGuiTabItemFlags.None;
            if (ImGui.BeginTabItem("Glamourer NPC Profiles", glamFlags))
            {
                if (string.Equals(_requestedTab, "glamourer", StringComparison.Ordinal))
                    _requestedTab = null;
                DrawGlamourerProfilesTab(ctx, liveObj);
                ImGui.EndTabItem();
            }

            var diagLabel = _diagReport is { ErrorCount: > 0 }
                ? $"Mod & Anim Diagnostics ({_diagReport.ErrorCount} err)###DiagTab"
                : _diagReport is { WarningCount: > 0 }
                    ? $"Mod & Anim Diagnostics ({_diagReport.WarningCount} warn)###DiagTab"
                    : "Mod & Anim Diagnostics###DiagTab";
            if (ImGui.BeginTabItem(diagLabel))
            {
                DrawPenumbraDiagnosticsTab(liveObj);
                ImGui.EndTabItem();
            }

            ImGui.EndTabBar();
        }

        DrawDatabaseReloadModal();
    }

    private static void DrawHelpTooltip(string title, string text)
    {
        ImGui.SameLine();
        ImGui.TextDisabled("(?)");
        if (ImGui.IsItemHovered())
        {
            ImGui.BeginTooltip();
            ImGui.PushTextWrapPos(340f);
            ImGui.TextColored(new Vector4(0.55f, 0.82f, 1.0f, 1.0f), title);
            ImGui.Separator();
            ImGui.TextUnformatted(text);
            ImGui.PopTextWrapPos();
            ImGui.EndTooltip();
        }
    }

    private IGameObject? ResolveLiveTarget()
    {
        if (_selectedLiveObjectId is uint objId)
        {
            foreach (var obj in _objectTable)
            {
                if (obj.EntityId == objId)
                    return obj;
            }
        }

        return _targetManager.Target
            ?? _targetManager.GPoseTarget
            ?? _objectTable.LocalPlayer;
    }

    private static long ComputeSnapshotRulesHash(IReadOnlyList<BoneInjectionRule> rules)
    {
        unchecked
        {
            long h = 17 + rules.Count * 397L;
            for (var i = 0; i < rules.Count; i++)
            {
                var r = rules[i];
                h = h * 31 + (r.Enabled ? 1 : 0);
                h = h * 31 + StringComparer.OrdinalIgnoreCase.GetHashCode(r.BoneName);
                h = h * 31 + StringComparer.OrdinalIgnoreCase.GetHashCode(r.ParentBoneName);
                h = h * 31 + r.LiveTranslation.GetHashCode();
            }
            return h;
        }
    }

    private ActorSkeletonSnapshot GetOrBuildCatalogSnapshot(
        string snapKey,
        string displayName,
        uint modelId,
        IReadOnlyList<string> nativeBones,
        IReadOnlyList<BoneInjectionRule> rules)
    {
        var rHash = ComputeSnapshotRulesHash(rules);
        if (_cachedSnapshot is not null && _cachedSnapKey == snapKey && _cachedRulesHash == rHash)
            return _cachedSnapshot;

        var snap = _skeletonService.BuildCatalogSnapshot(displayName, modelId, nativeBones, rules);
        _cachedSnapKey = snapKey;
        _cachedRulesHash = rHash;
        _cachedLiveAddr = nint.Zero;
        _cachedSnapshot = snap;
        return snap;
    }

    private InspectionContext BuildInspectionContext(IGameObject? liveObj)
    {
        if (_selectedGameNpc is not null)
        {
            var npcKey = $"enpc_{_selectedGameNpc.RowId}";
            var rules = _boneInjector.GetRulesForCatalogModel(npcKey, BodyModPacks.ModPacks[0].Bones);
            var snap = GetOrBuildCatalogSnapshot(
                npcKey,
                _selectedGameNpc.Name,
                _selectedGameNpc.ModelCharaId,
                ["n_root", "n_hara", "j_kosi", "j_sebo_a", "j_sebo_b", "j_sebo_c", "j_kubi", "j_kao", "j_ude_a_l", "j_ude_b_l", "j_te_l", "j_ude_a_r", "j_ude_b_r", "j_te_r", "j_asi_a_l", "j_asi_b_l", "j_asi_c_l", "j_asi_a_r", "j_asi_b_r", "j_asi_c_r"],
                rules);
            return new InspectionContext(
                true,
                npcKey,
                _selectedGameNpc.Name,
                _selectedGameNpc.AssetCode,
                _selectedGameNpc.ModelCharaId,
                $"ENpcResident #{_selectedGameNpc.RowId}",
                $"FFXIV ENpcResident database entry ({_selectedGameNpc.AssetCode}).",
                liveObj,
                null,
                null,
                snap,
                rules,
                _selectedGameNpc.RowId,
                _selectedGameNpc.MergedEnpcRowIds,
                _selectedGameNpc.MergedModelCharaIds);
        }

        if (!string.IsNullOrEmpty(_selectedCatalogId))
        {
            var boss = BodyModPacks.BossPresets.FirstOrDefault(b =>
                string.Equals(b.Id, _selectedCatalogId, StringComparison.OrdinalIgnoreCase));
            if (boss is not null)
            {
                var rules = _boneInjector.GetRulesForCatalogModel(boss.Id, boss.RecommendedRules);
                var snap = GetOrBuildCatalogSnapshot(
                    boss.Id,
                    boss.DisplayName,
                    boss.DefaultModelId,
                    boss.NativeBones,
                    rules);
                var path = $"chara/monster/m{boss.DefaultModelId:D4}/skeleton/base/b0001/skl_m{boss.DefaultModelId:D4}b0001.sklb";
                return new InspectionContext(
                    true,
                    boss.Id,
                    boss.DisplayName,
                    boss.ModelCode,
                    boss.DefaultModelId,
                    path,
                    boss.Notes,
                    liveObj,
                    boss,
                    null,
                    snap,
                    rules);
            }

            var demi = _demihumanDatabase.FirstOrDefault(d =>
                string.Equals(d.Id, _selectedCatalogId, StringComparison.OrdinalIgnoreCase));
            if (demi is not null)
            {
                var rules = _boneInjector.GetRulesForCatalogModel(demi.Id, demi.HumanConversionRules);
                var snap = GetOrBuildCatalogSnapshot(
                    demi.Id,
                    demi.Name,
                    demi.ModelCharaId,
                    demi.UniqueNativeBones,
                    rules);
                return new InspectionContext(
                    true,
                    demi.Id,
                    demi.Name,
                    demi.AssetCode,
                    demi.ModelCharaId,
                    demi.SkeletonPath,
                    demi.Notes,
                    liveObj,
                    null,
                    demi,
                    snap,
                    rules,
                    demi.EnpcRowId,
                    demi.MergedEnpcRowIds,
                    demi.MergedModelCharaIds);
            }
        }

        if (liveObj is not null)
        {
            var rules = _boneInjector.GetRulesForObject(liveObj);
            var liveKey = $"live_{liveObj.EntityId}";
            var now = Environment.TickCount64;
            ActorSkeletonSnapshot? snap;
            if (_cachedSnapshot is not null &&
                _cachedSnapKey == liveKey &&
                _cachedLiveAddr == liveObj.Address &&
                now - _lastLiveSnapTick < 150)
            {
                snap = _cachedSnapshot;
            }
            else
            {
                snap = _skeletonService.InspectActor(liveObj);
                _cachedSnapKey = liveKey;
                _cachedLiveAddr = liveObj.Address;
                _lastLiveSnapTick = now;
                _cachedSnapshot = snap;
            }

            return new InspectionContext(
                false,
                liveObj.EntityId.ToString(),
                liveObj.Name.TextValue,
                $"Model {snap?.ModelId ?? 0}",
                snap?.ModelId ?? 0,
                "(Live In-Game Havok Skeleton)",
                "Inspecting live in-game actor.",
                liveObj,
                null,
                null,
                snap,
                rules);
        }

        var fallbackBoss = BodyModPacks.BossPresets[0];
        var fallbackRules = _boneInjector.GetRulesForCatalogModel(fallbackBoss.Id, fallbackBoss.RecommendedRules);
        var fallbackSnap = GetOrBuildCatalogSnapshot(
            fallbackBoss.Id,
            fallbackBoss.DisplayName,
            fallbackBoss.DefaultModelId,
            fallbackBoss.NativeBones,
            fallbackRules);
        return new InspectionContext(
            true,
            fallbackBoss.Id,
            fallbackBoss.DisplayName,
            fallbackBoss.ModelCode,
            fallbackBoss.DefaultModelId,
            $"chara/monster/m{fallbackBoss.DefaultModelId:D4}/skeleton/base/b0001/skl_m{fallbackBoss.DefaultModelId:D4}b0001.sklb",
            fallbackBoss.Notes,
            null,
            fallbackBoss,
            null,
            fallbackSnap,
            fallbackRules);
    }

    private void SelectCatalogModel(string id)
    {
        _selectedCatalogId = id;
        _selectedGameNpc = null;
        _selectedLiveObjectId = null;
        _modelViewer.BodyModPreset = _activeBodyModStatuses.GetValueOrDefault(id)?.Preset ?? BodyModProportionPreset.Native;

        var boss = BodyModPacks.BossPresets.FirstOrDefault(b =>
            string.Equals(b.Id, id, StringComparison.OrdinalIgnoreCase));
        if (boss is not null)
        {
            var rules = _boneInjector.GetRulesForCatalogModel(boss.Id, boss.RecommendedRules);
            _selectedBoneName = rules.FirstOrDefault()?.BoneName ?? boss.NativeBones.FirstOrDefault();
            _statusMessage = $"Loaded {boss.DisplayName} ({boss.ModelCode}).";
            return;
        }

        var demiIdx = -1;
        for (var i = 0; i < _demihumanDatabase.Count; i++)
        {
            if (string.Equals(_demihumanDatabase[i].Id, id, StringComparison.OrdinalIgnoreCase))
            {
                demiIdx = i;
                break;
            }
        }

        if (demiIdx >= 0)
        {
            var demi = _demihumanDatabase[demiIdx];
            _demihumanSearch = string.Empty;
            _selectedDemihumanIndex = demiIdx;
            for (var h = 0; h < HumanBases.Length; h++)
            {
                if (demi.TargetHumanBase.StartsWith(HumanBases[h].Code, StringComparison.OrdinalIgnoreCase))
                {
                    _selectedHumanBaseIndex = h;
                    break;
                }
            }

            var rules = _boneInjector.GetRulesForCatalogModel(demi.Id, demi.HumanConversionRules);
            _selectedBoneName = rules.FirstOrDefault()?.BoneName ?? demi.UniqueNativeBones.FirstOrDefault();
            _statusMessage = $"Loaded {demi.Name} ({demi.AssetCode}).";
        }
    }

    private void ReplaceInActiveContext(
        InspectionContext ctx,
        IEnumerable<BoneInjectionRule> incoming)
    {
        if (ctx.IsCatalogModel)
            _boneInjector.ReplaceRulesForCatalogModel(ctx.ContextKey, incoming);
        else if (ctx.LiveObject is not null)
            _boneInjector.ReplaceRules(ctx.LiveObject, incoming);
    }

    private void AddOrMergeToActiveContext(
        InspectionContext ctx,
        IEnumerable<BoneInjectionRule> incoming,
        bool overwrite)
    {
        if (ctx.IsCatalogModel)
            _boneInjector.AddOrMergeRulesForCatalogModel(ctx.ContextKey, incoming, overwrite);
        else if (ctx.LiveObject is not null)
            _boneInjector.AddOrMergeRules(ctx.LiveObject, incoming, overwrite);
    }

    private void RemoveFromActiveContext(InspectionContext ctx, Guid ruleId)
    {
        if (ctx.IsCatalogModel)
            _boneInjector.RemoveRuleForCatalogModel(ctx.ContextKey, ruleId);
        else if (ctx.LiveObject is not null)
            _boneInjector.RemoveRule(ctx.LiveObject, ruleId);
    }

    private void DrawContextHeader(InspectionContext ctx, IGameObject? liveObj)
    {
        var nativeCount = ctx.Snapshot?.Bones.Count(b => !b.IsInjected) ?? 0;
        var injectedCount = ctx.Snapshot?.Bones.Count(b => b.IsInjected) ?? 0;

        ImGui.TextColored(
            ctx.IsCatalogModel ? new Vector4(0.45f, 0.78f, 1f, 1f) : new Vector4(0.45f, 0.90f, 0.55f, 1f),
            ctx.IsCatalogModel ? "Subject:" : "Live Target:");
        ImGui.SameLine();
        ImGui.TextUnformatted($"{ctx.DisplayName} ({ctx.AssetCode})  |  Native: {nativeCount}  |  Added: {injectedCount}");

        ImGui.SameLine();
        if (ImGui.SmallButton("Save Profile"))
        {
            if (ctx.IsCatalogModel)
                _boneInjector.SaveProfileForCatalogModel(ctx.DisplayName, ctx.ModelId, ctx.Rules);
            else if (ctx.LiveObject is not null)
                _boneInjector.SaveProfileForActor(ctx.LiveObject, ctx.ModelId);

            _pluginInterface.SavePluginConfig(_config);
            _statusMessage = $"Saved profile for {ctx.DisplayName}.";
        }
        DrawHelpTooltip("Save Profile", "Saves your bone edits and body mod adjustments for this model to disk so they persist across game restarts.");

        if (ctx.IsCatalogModel && liveObj is not null)
        {
            ImGui.SameLine();
            if (ImGui.SmallButton($"Apply to {liveObj.Name.TextValue}"))
            {
                _boneInjector.AddOrMergeRules(liveObj, ctx.Rules, true);
                _statusMessage = $"Applied {ctx.Rules.Count} bone rules onto {liveObj.Name.TextValue}.";
            }
            DrawHelpTooltip("Apply to Live Target", "Copies the current model's bone setup onto whichever character or NPC you currently have targeted in-game.");

            ImGui.SameLine();
            if (ImGui.SmallButton("Inspect Live Target"))
            {
                _selectedCatalogId = null;
                _selectedGameNpc = null;
                _selectedLiveObjectId = liveObj.EntityId;
                _statusMessage = $"Inspecting live DrawObject for {liveObj.Name.TextValue}.";
            }
        }

        ImGui.SameLine();
        ImGui.Checkbox("Follow Game Target", ref _autoFollowGameTarget);
        DrawHelpTooltip("Follow Game Target", "Automatically switches the viewer to whichever character or NPC you target in-game or in GPose.");

        // Line 2: Read-only CustomizePlus observer (BoneForge relies strictly on what CustomizePlus reports)
        var reportedCplus = liveObj is not null
            ? _cplusIpc.GetReportedProfileSummary((ushort)liveObj.ObjectIndex)
            : null;
        var cplusText = !_cplusIpc.IsAvailable
            ? $"CustomizePlus: {_cplusIpc.ApiVersionText}"
            : reportedCplus is { HasActiveProfile: true }
                ? $"CustomizePlus Reported: {reportedCplus.ProfileName} ({reportedCplus.BoneCount} bones)"
                : "CustomizePlus Reported: None";
        ImGui.TextColored(
            _cplusIpc.IsAvailable ? new Vector4(0.42f, 0.90f, 0.55f, 1f) : new Vector4(0.75f, 0.78f, 0.82f, 1f),
            cplusText);
        ImGui.SameLine();
        if (ImGui.SmallButton("Refresh C+"))
            _cplusIpc.RefreshAvailability();
        DrawHelpTooltip("CustomizePlus Status", "Read-only observer displaying whichever active profile CustomizePlus currently reports for the live target.");
    }

    private static readonly string[] NpcExpansionLabels =
        DemihumanCatalog.Expansions.Select(e => e.Label).ToArray();

    private void DrawModelViewerAndNpcListTab(InspectionContext ctx, IGameObject? liveObj)
    {
        EnsureDemiHumanDatabasePopulated();
        var avail = ImGui.GetContentRegionAvail();
        var listWidth = Math.Clamp(avail.X * 0.27f, 275f, 345f);

        // 1. Left Pane: Integrated NPC & Model Directory (Live Scene, Bosses, Demi-Humans, Normal NPCs by Expansion)
        if (ImGui.BeginChild("NpcDirectorySidebar", new Vector2(listWidth, -1), true))
        {
            ImGui.TextColored(new Vector4(0.55f, 0.82f, 1f, 1f), "NPC & Model Directory");
            ImGui.SameLine();
            ImGui.SetCursorPosX(MathF.Max(ImGui.GetCursorPosX(), listWidth - 96f));
            ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.55f, 0.25f, 0.20f, 0.90f));
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.72f, 0.32f, 0.25f, 1.0f));
            if (ImGui.SmallButton("Reload DB"))
                ImGui.OpenPopup("Confirm Database Reload##reload_db");
            ImGui.PopStyleColor(2);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Rebuild Demi-Humans & Normal NPCs across all FFXIV expansions (same-named models merged).");

            ImGui.SetNextItemWidth(-1);
            ImGui.InputTextWithHint("##npc_dir_search", "Search NPC, code (d1074 / c0801), ID...", ref _npcDirectorySearch, 80);

            ImGui.SetNextItemWidth(listWidth - 18f);
            ImGui.Combo("##npc_exp_filter", ref _npcExpansionFilter, NpcExpansionLabels, NpcExpansionLabels.Length);

            string[] filterLabels = ["All Types", "Live Scene Actors", "Bosses & Unique", "Demi-Humans", "Normal NPCs"];
            ImGui.SetNextItemWidth(listWidth - 18f);
            ImGui.Combo("##npc_cat_filter", ref _npcCategoryFilter, filterLabels, filterLabels.Length);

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
                        _statusMessage = $"Loaded '{gNpc.Name}' ({gNpc.AssetCode}) from ENpcResident.";
                    }
                }

                ImGui.EndChild();
            }

            ImGui.EndChild();
        }

        ImGui.SameLine();

        // 2. Right Pane: Dedicated Proteus-Style 3D Model & Part Viewer
        if (ImGui.BeginChild("NpcSearchViewerPane", new Vector2(0, -1), true))
        {
            ImGui.TextUnformatted($"{ctx.DisplayName}");
            ImGui.SameLine();
            ImGui.TextDisabled($"({ctx.AssetCode})");

            if (liveObj is not null)
            {
                ImGui.SameLine();
                if (ImGui.SmallButton($"Apply Bones to {liveObj.Name.TextValue}##vw_push"))
                {
                    _boneInjector.AddOrMergeRules(liveObj, ctx.Rules, true);
                    _injectedBoneContextKeys.Add(ctx.ContextKey);
                    _assetLoader.InvalidateCache();
                    _statusMessage = $"Applied {ctx.Rules.Count} bone rules + Smallclothes parity onto {liveObj.Name.TextValue}.";
                }
            }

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
                if (_modelViewer.BodyModChangedThisFrame)
                    HandleViewerBodyModDropdownChange(ctx, liveObj);
                if (!string.IsNullOrEmpty(clickedBone))
                {
                    _selectedBoneName = clickedBone;
                    _statusMessage = $"Selected bone '{clickedBone}'.";
                }
            }

            ImGui.EndChild();
        }
    }

    private GlamourerNpcProfile? FindMatchingGlamourerProfile(string actorName, uint modelId)
    {
        var active = _config.GlamourerProfiles.FirstOrDefault(p => p.AutoApply && MatchesActorForProfile(actorName, modelId, p));
        return active ?? _config.GlamourerProfiles.FirstOrDefault(p => MatchesActorForProfile(actorName, modelId, p));
    }

    private void DrawBodyModAndHumanSwapTab(InspectionContext ctx, IGameObject? liveObj)
    {
        EnsureDemiHumanDatabasePopulated();
        var avail = ImGui.GetContentRegionAvail();
        var leftWidth = MathF.Max(360f, avail.X * 0.48f);

        // Left Half: Body Mod Kits & File Import (live application)
        if (ImGui.BeginChild("BodyModKitPane", new Vector2(leftWidth, -1), true))
        {
            ImGui.TextColored(new Vector4(0.55f, 0.82f, 1f, 1f), "Body Mod Kits & Bone Importer");
            DrawHelpTooltip("Body Mod Kits", "Applies proportions and extra bones from a Body Mod kit or file (.pmp, .ttmp2, .sklb, CustomizePlus .json) directly onto the active subject and reflects changes live in the viewer.");
            ImGui.TextUnformatted($"Active Subject: {ctx.DisplayName} ({ctx.AssetCode})");
            ImGui.Separator();

            ImGui.SetNextItemWidth(260);
            ImGui.Combo("Body Mod Kit", ref _selectedPackIndex, BodyModPackLabels, BodyModPackLabels.Length);
            ImGui.SameLine();
            ImGui.Checkbox("Overwrite Bones & Skin", ref _overwriteOnImport);
            DrawHelpTooltip("Overwrite Bones & Skin", "Replaces existing bone rules, skin textures, and body sections (chest, torso, arms, legs, feet) with the Body Mod's own and auto-converts Demi-Humans into Humans live.");

            var selectedPack = BodyModPacks.ModPacks[_selectedPackIndex];
            ImGui.TextWrapped(selectedPack.Description);

            foreach (var cat in new[] { "Chest", "Pelvis & Glutes", "Torso", "Limbs", "Head & Face", "Appendages" })
            {
                var active = _importCategoryFilters.Contains(cat);
                if (ImGui.Checkbox(cat, ref active))
                {
                    if (active) _importCategoryFilters.Add(cat);
                    else _importCategoryFilters.Remove(cat);
                }
                ImGui.SameLine();
            }
            ImGui.NewLine();

            if (ImGui.Button($"Apply {selectedPack.Name} Live"))
            {
                var result = _importer.ImportFromModPack(selectedPack.Id, _importCategoryFilters);
                if (result.Success)
                {
                    var combinedRules = BuildCombinedBodyModRules(ctx, result.ImportedRules);
                    if (_overwriteOnImport)
                        ReplaceInActiveContext(ctx, combinedRules);
                    else
                        AddOrMergeToActiveContext(ctx, combinedRules, false);

                    if (result.AssetPayload is not null)
                        _activeBodyModPayloads[ctx.ContextKey] = result.AssetPayload;

                    var preset = ResolveBodyModPresetFromName(selectedPack.Id, selectedPack.Name);
                    ApplyBodyModAndReflect(ctx, liveObj, selectedPack.Name, preset, combinedRules.Count, result.AssetPayload);
                }
                else
                {
                    _statusMessage = result.Summary;
                }
            }

            ImGui.Separator();
            ImGui.TextUnformatted("Extract Bones, Models & Skin (.pmp, .ttmp2, .zip, .mdl, .tex, .sklb, .json)");
            ImGui.SetNextItemWidth(-95);
            ImGui.InputText("##import_path", ref _importFilePath, 512);
            ImGui.SameLine();
            if (ImGui.Button("Import##btn_imp"))
            {
                var trimmedPath = _importFilePath.Trim('"');
                var result = _importer.ImportFromFile(trimmedPath);
                if (result.Success)
                {
                    var combinedRules = BuildCombinedBodyModRules(ctx, result.ImportedRules);
                    if (_overwriteOnImport)
                        ReplaceInActiveContext(ctx, combinedRules);
                    else
                        AddOrMergeToActiveContext(ctx, combinedRules, false);

                    var hasVisualAssets = result.AssetPayload is not null &&
                        (result.AssetPayload.RawSkinTexBytes is not null ||
                         result.AssetPayload.SectionMdlBytes.Count > 0 ||
                         (result.AssetPayload.EquipmentMdlBytes?.Count ?? 0) > 0 ||
                         result.AssetPayload.ExtractedFilePathsByGamePath.Count > 0);

                    if (hasVisualAssets)
                    {
                        _activeBodyModPayloads[ctx.ContextKey] = result.AssetPayload!;
                        var preset = ResolveBodyModPresetFromName(trimmedPath, result.Summary);
                        var modLabel = !string.IsNullOrWhiteSpace(result.SourceLabel)
                            ? result.SourceLabel
                            : System.IO.Path.GetFileNameWithoutExtension(trimmedPath);
                        if (string.IsNullOrWhiteSpace(modLabel))
                            modLabel = "Imported Body Mod";
                        // Reflect imported models & textures in the viewer; keep Penumbra/Glamourer Demi-Human -> Human conversion manual
                        ApplyBodyModAndReflect(ctx, liveObj, modLabel, preset, combinedRules.Count, result.AssetPayload, runPenumbraSwap: false);
                    }
                    else
                    {
                        // Bone-only import (.sklb / .json / .txt): also apply body textures & smallclothes in Viewer
                        _injectedBoneContextKeys.Add(ctx.ContextKey);
                        var modLabel = !string.IsNullOrWhiteSpace(result.SourceLabel)
                            ? $"{result.SourceLabel} (+ Smallclothes)"
                            : "Injected Bones + Smallclothes";
                        ApplyBodyModAndReflect(ctx, liveObj, modLabel, BodyModProportionPreset.Gen3, combinedRules.Count, null, runPenumbraSwap: false);
                    }
                }
                else
                {
                    _statusMessage = result.Summary;
                }
            }

            if (_activeBodyModStatuses.TryGetValue(ctx.ContextKey, out var curStatus))
            {
                ImGui.Spacing();
                ImGui.Separator();
                ImGui.TextColored(
                    curStatus.PenumbraRecognizedAsHuman
                        ? new Vector4(0.38f, 0.92f, 0.56f, 1f)
                        : new Vector4(0.55f, 0.85f, 1.0f, 1f),
                    $"Model Viewer Status: {curStatus.BodyModName} ({curStatus.ImportedBoneCount} bones)");
                if (curStatus.IsDemiHuman)
                {
                    ImGui.TextWrapped(curStatus.PenumbraRecognizedAsHuman
                        ? $"Penumbra is recognizing {curStatus.SubjectName} as Human ({curStatus.HumanBaseCode}) inside collection '{curStatus.CollectionName}' with overwritten skin & body sections."
                        : $"Demi-Human automatically converted to Human ({curStatus.HumanBaseCode}) in Model Viewer with overwritten skin textures & sections. Target actor in-game to sync live Penumbra IPC.");
                }
            }

            ImGui.EndChild();
        }

        ImGui.SameLine();

        // Right Half: Live Human Skeleton Swap (Penumbra / Glamourer IPC — no exporters)
        if (ImGui.BeginChild("HumanSwapLivePane", new Vector2(0, -1), true))
        {
            ImGui.TextColored(new Vector4(0.55f, 0.82f, 1f, 1f), "Human Skeleton Swap (Live Penumbra / Glamourer IPC)");
            DrawHelpTooltip("Human Swap", "Makes Penumbra and Glamourer treat humanoid demi-humans and NPCs as normal playable Humans (ModelId = 0 + human skeleton + body mod textures) so Body Mods apply directly in-game.");
            ImGui.Separator();

            ImGui.TextUnformatted(
                $"Penumbra: {(_penumbraGlamourerIpc.IsPenumbraAvailable ? _penumbraGlamourerIpc.PenumbraVersionText : "Unavailable")}   |   " +
                $"Glamourer: {(_penumbraGlamourerIpc.IsGlamourerAvailable ? _penumbraGlamourerIpc.GlamourerVersionText : "Unavailable")}");
            ImGui.SameLine();
            if (ImGui.SmallButton("Refresh IPC"))
                _penumbraGlamourerIpc.RefreshAvailability();

            ImGui.SetNextItemWidth(240);
            ImGui.InputText("Filter Demi-Humans", ref _demihumanSearch, 64);

            var filtered = _demihumanDatabase
                .Where(e => string.IsNullOrWhiteSpace(_demihumanSearch) ||
                            e.Name.Contains(_demihumanSearch, StringComparison.OrdinalIgnoreCase) ||
                            e.AssetCode.Contains(_demihumanSearch, StringComparison.OrdinalIgnoreCase) ||
                            e.Category.Contains(_demihumanSearch, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (filtered.Count == 0)
            {
                ImGui.TextDisabled("No demi-humans match your filter.");
                ImGui.EndChild();
                return;
            }

            if (_selectedDemihumanIndex >= filtered.Count)
                _selectedDemihumanIndex = 0;

            var demiNames = filtered.Select(e => $"{e.Name} ({e.AssetCode})").ToArray();
            ImGui.SetNextItemWidth(280);
            if (ImGui.Combo("Subject", ref _selectedDemihumanIndex, demiNames, demiNames.Length))
                SelectCatalogModel(filtered[_selectedDemihumanIndex].Id);

            ImGui.SetNextItemWidth(260);
            if (ImGui.Combo("Target Human Base", ref _selectedHumanBaseIndex, HumanBaseLabels, HumanBaseLabels.Length))
            {
                _assetLoader.InvalidateCache();
            }

            var entry = filtered[_selectedDemihumanIndex];
            var humanBase = HumanBases[_selectedHumanBaseIndex];
            var targetAsset = IsDemiHumanOrNonHumanContext(ctx) ? ctx.AssetCode : entry.AssetCode;
            var targetSkel = IsDemiHumanOrNonHumanContext(ctx) ? ctx.SkeletonPath : entry.SkeletonPath;
            var targetName = IsDemiHumanOrNonHumanContext(ctx) ? ctx.DisplayName : entry.Name;
            var activePayloadFiles = _activeBodyModPayloads.GetValueOrDefault(ctx.ContextKey)?.ExtractedFilePathsByGamePath;

            ImGui.Separator();
            ImGui.TextDisabled(targetSkel);
            ImGui.TextWrapped(entry.Notes);
            ImGui.Spacing();

            if (ImGui.Button($"Inject Human Bones Live ({entry.HumanConversionRules.Count})"))
            {
                if (_overwriteOnImport)
                    ReplaceInActiveContext(ctx, entry.HumanConversionRules);
                else
                    AddOrMergeToActiveContext(ctx, entry.HumanConversionRules, true);

                _injectedBoneContextKeys.Add(ctx.ContextKey);
                ApplyBodyModAndReflect(
                    ctx,
                    liveObj,
                    "Human Bones + Smallclothes",
                    _modelViewer.BodyModPreset == BodyModProportionPreset.Native ? BodyModProportionPreset.Gen3 : _modelViewer.BodyModPreset,
                    entry.HumanConversionRules.Count,
                    _activeBodyModPayloads.GetValueOrDefault(ctx.ContextKey),
                    runPenumbraSwap: liveObj is not null);
            }

            if (ImGui.Button("Convert Demi-Human -> Human (Penumbra + Glamourer)"))
            {
                if (liveObj is null)
                {
                    _statusMessage = "Target an actor in-game to apply Penumbra + Glamourer Human conversion.";
                }
                else
                {
                    AddOrMergeToActiveContext(ctx, entry.HumanConversionRules, false);
                    var (pOk, gOk, collName, summary) = _penumbraGlamourerIpc.ApplyFullDemiHumanAsHuman(
                        liveObj.ObjectIndex,
                        liveObj.Name.TextValue,
                        targetAsset,
                        targetSkel,
                        humanBase.Code,
                        humanBase.Race,
                        humanBase.Gender,
                        activePayloadFiles);

                    var prevStatus = _activeBodyModStatuses.GetValueOrDefault(ctx.ContextKey);
                    var updated = new ActiveBodyModStatus(
                        ctx.ContextKey,
                        ctx.DisplayName,
                        prevStatus?.BodyModName ?? $"{humanBase.Race} {humanBase.Gender} Human Base",
                        prevStatus?.Preset ?? _modelViewer.BodyModPreset,
                        true,
                        humanBase.Code,
                        collName,
                        pOk,
                        gOk,
                        ctx.Rules.Count,
                        DateTimeOffset.UtcNow);
                    _activeBodyModStatuses[ctx.ContextKey] = updated;
                    _assetLoader.InvalidateCache();
                    _statusMessage = summary;
                }
            }

            ImGui.SameLine();
            if (ImGui.Button("Revert to Native"))
            {
                if (liveObj is null)
                {
                    _statusMessage = "Target an actor in-game to revert Penumbra & Glamourer state.";
                }
                else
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

            if (ImGui.SmallButton("Penumbra Skeleton Only"))
            {
                if (liveObj is null)
                    _statusMessage = "Target an actor in-game for live Penumbra IPC redraw.";
                else
                {
                    var (ok, collName, msg) = _penumbraGlamourerIpc.ApplyPenumbraHumanSkeletonSwap(
                        liveObj.ObjectIndex,
                        liveObj.Name.TextValue,
                        targetAsset,
                        targetSkel,
                        humanBase.Code,
                        activePayloadFiles);
                    if (_activeBodyModStatuses.TryGetValue(ctx.ContextKey, out var prev))
                    {
                        _activeBodyModStatuses[ctx.ContextKey] = prev with
                        {
                            PenumbraRecognizedAsHuman = ok,
                            CollectionName = collName,
                        };
                    }
                    _statusMessage = msg;
                }
            }

            ImGui.SameLine();
            if (ImGui.SmallButton("Glamourer Race Only"))
            {
                if (liveObj is null)
                    _statusMessage = "Target an actor in-game to apply via Glamourer IPC.";
                else
                {
                    var (ok, msg) = _penumbraGlamourerIpc.ApplyGlamourerHumanRaceSwap(
                        liveObj.ObjectIndex,
                        liveObj.Name.TextValue,
                        humanBase.Race,
                        humanBase.Gender,
                        humanBase.Code);
                    if (_activeBodyModStatuses.TryGetValue(ctx.ContextKey, out var prev))
                        _activeBodyModStatuses[ctx.ContextKey] = prev with { GlamourerHumanActive = ok };
                    _statusMessage = msg;
                }
            }

            ImGui.EndChild();
        }
    }

    private void EnsureSavedGlamourerDesignsLoaded()
    {
        if (_savedGlamourDesignsLoaded)
            return;
        _savedGlamourDesignsLoaded = true;
        _savedGlamourerDesigns = _penumbraGlamourerIpc.ScanSavedGlamourerDesigns();
        _penumbraModDir = _penumbraGlamourerIpc.GetPenumbraModDirectory();
    }

    private void DrawGlamourerProfilesTab(InspectionContext ctx, IGameObject? liveObj)
    {
        EnsureSavedGlamourerDesignsLoaded();
        var avail = ImGui.GetContentRegionAvail();
        var leftWidth = MathF.Max(420f, avail.X * 0.56f);

        if (ImGui.BeginChild("GlamourerNpcEditorPane", new Vector2(leftWidth, -1), true))
        {
            ImGui.TextColored(new Vector4(0.55f, 0.82f, 1f, 1f), "Glamourer NPC Profile Injector");
            DrawHelpTooltip(
                "Glamourer NPC Profiles",
                "Auto-populates saved Glamourer designs so you can pick directly instead of copying strings. Injects onto any NPC (even Demi-Humans) while preserving bones and cutscenes, and reflects live inside the 3D Model Viewer.");

            ImGui.TextUnformatted(
                $"Glamourer: {(_penumbraGlamourerIpc.IsGlamourerAvailable ? _penumbraGlamourerIpc.GlamourerVersionText : "Unavailable")}  |  Saved Designs: {_savedGlamourerDesigns.Count}");
            ImGui.SameLine();
            if (ImGui.SmallButton("Refresh IPC & Designs##glam_ref"))
            {
                _penumbraGlamourerIpc.RefreshAvailability();
                _savedGlamourerDesigns = _penumbraGlamourerIpc.ScanSavedGlamourerDesigns();
                _penumbraModDir = _penumbraGlamourerIpc.GetPenumbraModDirectory();
            }

            if (!string.IsNullOrWhiteSpace(_penumbraModDir))
                ImGui.TextDisabled($"Penumbra Mod Root: {_penumbraModDir}");

            ImGui.Separator();

            if (ImGui.SmallButton($"Target Active Subject ({ctx.DisplayName})##glam_use_ctx"))
            {
                var paren = ctx.DisplayName.IndexOf('(');
                var cleanName = (paren > 0 ? ctx.DisplayName[..paren] : ctx.DisplayName).Trim();
                _glamourEditingId = string.Empty;
                _glamourProfileName = cleanName;
                _glamourActorPattern = cleanName;
                _glamourModelId = (int)ctx.ModelId;
                LoadMatchingSavedGlamourerProfileIfAny(cleanName, ctx.ModelId);
            }

            if (liveObj is not null)
            {
                ImGui.SameLine();
                if (ImGui.SmallButton($"Use Live Target ({liveObj.Name.TextValue})##glam_use_live"))
                {
                    var liveName = liveObj.Name.TextValue.Trim();
                    var liveModelId = ctx.IsCatalogModel ? 0u : ctx.ModelId;
                    _glamourEditingId = string.Empty;
                    _glamourProfileName = liveName;
                    _glamourActorPattern = liveName;
                    _glamourModelId = (int)liveModelId;
                    LoadMatchingSavedGlamourerProfileIfAny(liveName, liveModelId);
                }
            }

            ImGui.SetNextItemWidth(260);
            ImGui.InputText("Profile Name##glam_pname", ref _glamourProfileName, 80);

            ImGui.SetNextItemWidth(260);
            ImGui.InputText("NPC Name Match##glam_nmatch", ref _glamourActorPattern, 80);
            DrawHelpTooltip("NPC Name Match", "Matches any in-game zone, GPose, or cutscene NPC (including Demi-Humans like Meteion, Gaia, Feo Ul, Pixies) whose name contains this text.");

            ImGui.SetNextItemWidth(160);
            if (ImGui.InputInt("ModelChara ID (0 = name)##glam_mid", ref _glamourModelId))
                _glamourModelId = Math.Max(0, _glamourModelId);

            ImGui.Separator();
            ImGui.TextColored(new Vector4(0.86f, 0.72f, 1f, 1f), "Pick Saved Glamourer Design (Auto-Populated)");
            ImGui.SetNextItemWidth(-1);
            ImGui.InputTextWithHint("##saved_glam_filter", "Filter Glamourer saved designs by name, tag, or mod...", ref _savedGlamourSearch, 64);

            if (ImGui.BeginChild("SavedGlamourDesignPicker", new Vector2(-1, 128), true))
            {
                if (_savedGlamourerDesigns.Count == 0)
                {
                    ImGui.TextDisabled("No JSON design files found in PluginConfigs/Glamourer/designs.\nSave designs in Glamourer or paste/capture a design below.");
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
                            _glamourProfileName = gd.Name;
                            if (string.IsNullOrWhiteSpace(_glamourActorPattern))
                            {
                                var paren = ctx.DisplayName.IndexOf('(');
                                _glamourActorPattern = (paren > 0 ? ctx.DisplayName[..paren] : ctx.DisplayName).Trim();
                                _glamourModelId = (int)ctx.ModelId;
                            }
                            _statusMessage = $"Loaded & linked Glamourer design '{gd.Name}' ({gd.Summary}) — click Save / Overwrite to reflect & auto-sync.";
                        }
                    }
                }
                ImGui.EndChild();
            }

            if (ImGui.CollapsingHeader("Manual / Captured Design Payload (Optional Override)"))
            {
                if (liveObj is not null)
                {
                    if (ImGui.SmallButton($"Capture from {liveObj.Name.TextValue}##glam_cap"))
                    {
                        var captured = _penumbraGlamourerIpc.CaptureCurrentGlamourerBase64(liveObj.ObjectIndex);
                        if (!string.IsNullOrWhiteSpace(captured))
                        {
                            _glamourDesignData = captured;
                            _statusMessage = $"Captured current Glamourer Base64 design from {liveObj.Name.TextValue}.";
                        }
                        else
                        {
                            _statusMessage = "Failed to capture Glamourer design from live target (verify Glamourer IPC is active).";
                        }
                    }
                    ImGui.SameLine();
                }

                if (ImGui.SmallButton("Paste Clipboard##glam_paste"))
                {
                    var clip = ImGui.GetClipboardText();
                    if (!string.IsNullOrWhiteSpace(clip))
                        _glamourDesignData = clip.Trim();
                }

                ImGui.SameLine();
                if (ImGui.SmallButton("Clear##glam_clr"))
                    _glamourDesignData = string.Empty;

                ImGui.InputTextMultiline("##glam_design_box", ref _glamourDesignData, 65536, new Vector2(-1, 90));
            }

            var (designValid, designSummary) = _penumbraGlamourerIpc.ValidateGlamourerDesign(_glamourDesignData);
            ImGui.TextColored(
                designValid ? new Vector4(0.42f, 0.90f, 0.55f, 1f) : new Vector4(0.95f, 0.72f, 0.35f, 1f),
                designSummary);

            ImGui.Separator();
            ImGui.Checkbox("Auto-Apply on Spawn / Cutscene##glam_auto", ref _glamourAutoApply);
            ImGui.SameLine();
            ImGui.Checkbox("Apply Equipment##glam_eq", ref _glamourApplyEquip);
            ImGui.SameLine();
            ImGui.Checkbox("Apply Customization##glam_cu", ref _glamourApplyCust);

            ImGui.Checkbox("Preserve Bones & Animations (Strip Parameters)##glam_pbone", ref _glamourPreserveBones);
            ImGui.Checkbox("Cutscene-Safe Mode (No Redraw Interrupt)##glam_csafe", ref _glamourCutsceneSafe);
            ImGui.Checkbox("Force Human ModelId = 0 (Demi-Human Support)##glam_fhuman", ref _glamourForceHumanModelId);
            ImGui.Checkbox("Live-Sync with Glamourer Design (Name & Appearance)##glam_livesync", ref _glamourSyncWithDesign);
            DrawHelpTooltip("Live Glamourer Sync", "Monitors PluginConfigs/Glamourer/designs for edits or renames to this design and automatically updates this saved NPC profile and live actors.");

            ImGui.Spacing();
            ImGui.Separator();

            if (ImGui.Button("Save / Overwrite NPC Profile##glam_save"))
            {
                var saved = SaveOrOverwriteCurrentGlamourerProfile();
                if (saved is not null && liveObj is not null && saved.AutoApply &&
                    MatchesActorForProfile(liveObj.Name.TextValue, ctx.IsCatalogModel ? 0u : ctx.ModelId, saved))
                {
                    var (_, msg) = _penumbraGlamourerIpc.ApplyGlamourerDesignToNpc(liveObj.ObjectIndex, liveObj.Name.TextValue, saved);
                    _statusMessage = $"Saved/overwrote profile '{saved.ProfileName}' — {msg}";
                }
            }

            ImGui.SameLine();
            if (ImGui.Button("Inject Now onto Live Target##glam_inject"))
            {
                if (liveObj is null)
                {
                    _statusMessage = "Target an NPC or Demi-Human in-game (or in GPose/Cutscene) to inject the Glamourer design.";
                }
                else
                {
                    var previewProfile = BuildGlamourerProfileFromEditor();
                    var (_, msg) = _penumbraGlamourerIpc.ApplyGlamourerDesignToNpc(liveObj.ObjectIndex, liveObj.Name.TextValue, previewProfile);
                    _statusMessage = msg;
                }
            }

            if (liveObj is not null)
            {
                ImGui.SameLine();
                if (ImGui.Button("Revert Target##glam_rev"))
                {
                    var (_, msg) = _penumbraGlamourerIpc.RevertNpcGlamourerDesign(liveObj.ObjectIndex, _glamourCutsceneSafe);
                    _statusMessage = msg;
                }
            }

            ImGui.EndChild();
        }

        ImGui.SameLine();

        if (ImGui.BeginChild("GlamourerNpcSavedPane", new Vector2(0, -1), true))
        {
            ImGui.TextColored(new Vector4(0.55f, 0.82f, 1f, 1f), $"Saved NPC Profiles ({_config.GlamourerProfiles.Count})");
            ImGui.SetNextItemWidth(-1);
            ImGui.InputTextWithHint("##glam_search", "Filter saved profiles by NPC or profile name...", ref _glamourProfileSearch, 64);
            ImGui.Separator();

            if (_config.GlamourerProfiles.Count == 0)
            {
                ImGui.TextDisabled("No saved Glamourer NPC profiles yet.\n\nPick an NPC on the left, paste a Glamourer Base64/JSON design, and click Save / Overwrite NPC Profile.");
            }
            else if (ImGui.BeginChild("GlamourerSavedScroll", new Vector2(0, -1), false))
            {
                string? deleteId = null;

                foreach (var profile in _config.GlamourerProfiles)
                {
                    if (!string.IsNullOrWhiteSpace(_glamourProfileSearch) &&
                        !profile.ProfileName.Contains(_glamourProfileSearch, StringComparison.OrdinalIgnoreCase) &&
                        !profile.ActorNamePattern.Contains(_glamourProfileSearch, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    ImGui.PushID($"gprof_{profile.Id}");

                    var auto = profile.AutoApply;
                    if (ImGui.Checkbox("##auto", ref auto))
                    {
                        profile.AutoApply = auto;
                        profile.UpdatedAt = DateTimeOffset.UtcNow;
                        _pluginInterface.SavePluginConfig(_config);
                        _penumbraGlamourerIpc.InvalidateGlamourerProfileCache();
                    }
                    if (ImGui.IsItemHovered())
                        ImGui.SetTooltip("Auto-Apply when this NPC spawns or enters a cutscene.");

                    ImGui.SameLine();
                    var title = string.IsNullOrWhiteSpace(profile.ProfileName) ? profile.ActorNamePattern : profile.ProfileName;
                    var isEditing = string.Equals(_glamourEditingId, profile.Id, StringComparison.OrdinalIgnoreCase);
                    if (ImGui.Selectable($"{title}##sel", isEditing))
                        LoadGlamourerProfileIntoEditor(profile);

                    var flagsSummary =
                        $"Match: {(string.IsNullOrWhiteSpace(profile.ActorNamePattern) ? $"ModelId #{profile.ModelId}" : profile.ActorNamePattern)}" +
                        (profile.ModelId > 0 ? $" · ID {profile.ModelId}" : string.Empty) +
                        $" · {(profile.PreserveBonesAndAnimations ? "Bones Safe" : "Full Params")}" +
                        $" · {(profile.CutsceneSafeMode ? "Cutscene Safe" : "Redraw")}" +
                        (profile.SyncWithGlamourerDesign && !string.IsNullOrWhiteSpace(profile.SourceDesignIdentifier) ? " · Live Synced" : string.Empty);
                    ImGui.TextDisabled(flagsSummary);

                    if (ImGui.SmallButton("Edit##ed"))
                        LoadGlamourerProfileIntoEditor(profile);

                    if (liveObj is not null)
                    {
                        ImGui.SameLine();
                        if (ImGui.SmallButton("Inject##inj"))
                        {
                            var (_, msg) = _penumbraGlamourerIpc.ApplyGlamourerDesignToNpc(liveObj.ObjectIndex, liveObj.Name.TextValue, profile);
                            _statusMessage = msg;
                        }
                    }

                    ImGui.SameLine();
                    if (ImGui.SmallButton("Delete##del"))
                        deleteId = profile.Id;

                    ImGui.Separator();
                    ImGui.PopID();
                }

                if (!string.IsNullOrEmpty(deleteId))
                {
                    _config.GlamourerProfiles.RemoveAll(p => string.Equals(p.Id, deleteId, StringComparison.OrdinalIgnoreCase));
                    if (string.Equals(_glamourEditingId, deleteId, StringComparison.OrdinalIgnoreCase))
                        _glamourEditingId = string.Empty;
                    _pluginInterface.SavePluginConfig(_config);
                    _penumbraGlamourerIpc.InvalidateGlamourerProfileCache();
                    _statusMessage = "Deleted Glamourer NPC profile.";
                }

                ImGui.EndChild();
            }

            ImGui.EndChild();
        }
    }

    private GlamourerNpcProfile BuildGlamourerProfileFromEditor() => new()
    {
        Id = string.IsNullOrWhiteSpace(_glamourEditingId) ? Guid.NewGuid().ToString("N")[..8] : _glamourEditingId,
        ProfileName = string.IsNullOrWhiteSpace(_glamourProfileName)
            ? (_glamourActorPattern.Trim().Length > 0 ? _glamourActorPattern.Trim() : $"NPC_{_glamourModelId}")
            : _glamourProfileName.Trim(),
        ActorNamePattern = _glamourActorPattern.Trim(),
        ModelId = (uint)Math.Max(0, _glamourModelId),
        DesignData = _glamourDesignData.Trim(),
        AutoApply = _glamourAutoApply,
        ApplyEquipment = _glamourApplyEquip,
        ApplyCustomization = _glamourApplyCust,
        PreserveBonesAndAnimations = _glamourPreserveBones,
        CutsceneSafeMode = _glamourCutsceneSafe,
        ForceHumanModelIdForDemiHuman = _glamourForceHumanModelId,
        SourceDesignIdentifier = _glamourSourceDesignId,
        SourceDesignFilePath = _glamourSourceDesignPath,
        SyncWithGlamourerDesign = _glamourSyncWithDesign,
        UpdatedAt = DateTimeOffset.UtcNow,
    };

    private GlamourerNpcProfile? SaveOrOverwriteCurrentGlamourerProfile()
    {
        if (string.IsNullOrWhiteSpace(_glamourActorPattern) && _glamourModelId <= 0)
        {
            _statusMessage = "Enter an NPC Name Match or ModelChara ID before saving.";
            return null;
        }

        if (!_penumbraGlamourerIpc.ValidateGlamourerDesign(_glamourDesignData).Valid)
        {
            _statusMessage = "Cannot save: paste a valid Glamourer Base64 design string or JSON first.";
            return null;
        }

        var next = BuildGlamourerProfileFromEditor();
        var existingIdx = _config.GlamourerProfiles.FindIndex(p =>
            (!string.IsNullOrWhiteSpace(_glamourEditingId) && string.Equals(p.Id, _glamourEditingId, StringComparison.OrdinalIgnoreCase)) ||
            (!string.IsNullOrWhiteSpace(next.ActorNamePattern) && string.Equals(p.ActorNamePattern, next.ActorNamePattern, StringComparison.OrdinalIgnoreCase)) ||
            (next.ModelId > 0 && p.ModelId == next.ModelId));

        if (existingIdx >= 0)
        {
            next.Id = _config.GlamourerProfiles[existingIdx].Id;
            _config.GlamourerProfiles[existingIdx] = next;
            _statusMessage = $"Overwrote Glamourer profile for '{next.ProfileName}'.";
        }
        else
        {
            _config.GlamourerProfiles.Add(next);
            _statusMessage = $"Saved new Glamourer profile for '{next.ProfileName}'.";
        }

        _glamourEditingId = next.Id;
        _pluginInterface.SavePluginConfig(_config);
        _penumbraGlamourerIpc.InvalidateGlamourerProfileCache();
        return next;
    }

    private void LoadMatchingSavedGlamourerProfileIfAny(string actorName, uint modelId)
    {
        var match = _config.GlamourerProfiles.FirstOrDefault(p => MatchesActorForProfile(actorName, modelId, p));
        if (match is not null)
            LoadGlamourerProfileIntoEditor(match);
    }

    private void LoadGlamourerProfileIntoEditor(GlamourerNpcProfile profile)
    {
        _glamourEditingId = profile.Id;
        _glamourProfileName = profile.ProfileName;
        _glamourActorPattern = profile.ActorNamePattern;
        _glamourModelId = (int)profile.ModelId;
        _glamourDesignData = profile.DesignData;
        _glamourSourceDesignId = profile.SourceDesignIdentifier;
        _glamourSourceDesignPath = profile.SourceDesignFilePath;
        _glamourSyncWithDesign = profile.SyncWithGlamourerDesign;
        _glamourAutoApply = profile.AutoApply;
        _glamourApplyEquip = profile.ApplyEquipment;
        _glamourApplyCust = profile.ApplyCustomization;
        _glamourPreserveBones = profile.PreserveBonesAndAnimations;
        _glamourCutsceneSafe = profile.CutsceneSafeMode;
        _glamourForceHumanModelId = profile.ForceHumanModelIdForDemiHuman;
    }

    private void DrawPenumbraDiagnosticsTab(IGameObject? liveObj)
    {
        var targetObjIdx = liveObj?.ObjectIndex ?? 0;
        if (_diagReport is null)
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

    private static bool MatchesActorForProfile(string actorName, uint modelId, GlamourerNpcProfile profile)
        => (profile.ModelId > 0 && profile.ModelId == modelId) ||
           (!string.IsNullOrWhiteSpace(profile.ActorNamePattern) &&
            actorName.Contains(profile.ActorNamePattern, StringComparison.OrdinalIgnoreCase));

    private static bool IsDemiHumanOrNonHumanContext(InspectionContext ctx)
        => ctx.DemihumanEntry is not null
        || ctx.AssetCode.StartsWith("d", StringComparison.OrdinalIgnoreCase)
        || (!ctx.IsCatalogModel && ctx.ModelId > 0);

    private (string Code, string Label, string Race, string Gender) ResolveTargetHumanBase(InspectionContext ctx)
        => HumanBases[Math.Clamp(_selectedHumanBaseIndex, 0, HumanBases.Length - 1)];

    private List<BoneInjectionRule> BuildCombinedBodyModRules(
        InspectionContext ctx,
        IEnumerable<BoneInjectionRule> bodyModRules)
    {
        var list = bodyModRules.Select(r => r.Clone()).ToList();
        if (IsDemiHumanOrNonHumanContext(ctx))
        {
            var humanParity = ctx.DemihumanEntry?.HumanConversionRules
                ?? DemihumanCatalog.CreateDefaultHumanConversionRules(ctx.DisplayName);
            foreach (var hr in humanParity)
            {
                if (!list.Any(b => string.Equals(b.BoneName, hr.BoneName, StringComparison.OrdinalIgnoreCase)))
                    list.Add(hr.Clone());
            }
        }
        return list;
    }

    private void HandleViewerBodyModDropdownChange(InspectionContext ctx, IGameObject? liveObj)
    {
        var selectedPreset = _modelViewer.BodyModPreset;
        if (selectedPreset == BodyModProportionPreset.Native)
        {
            _activeBodyModPayloads.Remove(ctx.ContextKey);
            _activeBodyModStatuses.Remove(ctx.ContextKey);
            _assetLoader.InvalidateCache();
            _statusMessage = $"Reset {ctx.DisplayName} to native skeleton & skin.";
            return;
        }

        var packId = selectedPreset switch
        {
            BodyModProportionPreset.BiboPlus => "bibo_plus",
            BodyModProportionPreset.Yas => "yas_skeleton",
            BodyModProportionPreset.Ivcs2 => "ivcs2",
            BodyModProportionPreset.Tbse => "tbse",
            BodyModProportionPreset.Gen3 => "gen3",
            _ => "bibo_plus",
        };
        var result = _importer.ImportFromModPack(packId);
        if (result.Success)
        {
            var combined = BuildCombinedBodyModRules(ctx, result.ImportedRules);
            ReplaceInActiveContext(ctx, combined);
            if (result.AssetPayload is not null)
                _activeBodyModPayloads[ctx.ContextKey] = result.AssetPayload;
            ApplyBodyModAndReflect(ctx, liveObj, result.SourceLabel, selectedPreset, combined.Count, result.AssetPayload);
        }
    }

    private static BodyModProportionPreset ResolveBodyModPresetFromName(string textA, string textB)
    {
        var lower = $"{textA} {textB}".ToLowerInvariant();
        if (lower.Contains("bibo")) return BodyModProportionPreset.BiboPlus;
        if (lower.Contains("yas")) return BodyModProportionPreset.Yas;
        if (lower.Contains("ivcs")) return BodyModProportionPreset.Ivcs2;
        if (lower.Contains("tbse")) return BodyModProportionPreset.Tbse;
        if (lower.Contains("gen3")) return BodyModProportionPreset.Gen3;
        return BodyModProportionPreset.BiboPlus;
    }

    private void ApplyBodyModAndReflect(
        InspectionContext ctx,
        IGameObject? liveObj,
        string bodyModName,
        BodyModProportionPreset preset,
        int importedBoneCount,
        BodyModAssetPayload? payload = null,
        bool runPenumbraSwap = true)
    {
        _modelViewer.BodyModPreset = preset;

        var isDemi = IsDemiHumanOrNonHumanContext(ctx);
        var humanBase = ResolveTargetHumanBase(ctx);
        for (var h = 0; h < HumanBases.Length; h++)
        {
            if (string.Equals(HumanBases[h].Code, humanBase.Code, StringComparison.OrdinalIgnoreCase))
            {
                _selectedHumanBaseIndex = h;
                break;
            }
        }

        var penumbraOk = false;
        var glamourerOk = false;
        var collectionName = isDemi ? $"Human ({humanBase.Code})" : "Live";
        var ipcNote = string.Empty;

        if (runPenumbraSwap && liveObj is not null && (isDemi || payload?.ExtractedFilePathsByGamePath.Count > 0))
        {
            var (pOk, gOk, collName, summary) = _penumbraGlamourerIpc.ApplyFullDemiHumanAsHuman(
                liveObj.ObjectIndex,
                liveObj.Name.TextValue,
                ctx.AssetCode,
                ctx.SkeletonPath,
                humanBase.Code,
                humanBase.Race,
                humanBase.Gender,
                payload?.ExtractedFilePathsByGamePath);
            penumbraOk = pOk;
            glamourerOk = gOk;
            collectionName = collName;
            ipcNote = $" | {summary}";
        }

        _assetLoader.InvalidateCache();

        _activeBodyModStatuses[ctx.ContextKey] = new ActiveBodyModStatus(
            ctx.ContextKey,
            ctx.DisplayName,
            bodyModName,
            preset,
            isDemi,
            humanBase.Code,
            collectionName,
            penumbraOk,
            glamourerOk,
            importedBoneCount,
            DateTimeOffset.UtcNow);

        _statusMessage = runPenumbraSwap
            ? (isDemi && liveObj is null
                ? $"Applied {bodyModName} on {ctx.DisplayName} ({humanBase.Code}) in Viewer. Target in-game to apply live Penumbra IPC."
                : $"Applied {bodyModName} live onto {ctx.DisplayName}{ipcNote}")
            : $"Loaded {bodyModName} assets & textures onto {ctx.DisplayName} in Viewer (use 'Convert Demi-Human -> Human' when ready for live Penumbra swap).";
    }

    private void DrawDatabaseReloadModal()
    {
        var center = ImGui.GetMainViewport().GetCenter();
        ImGui.SetNextWindowPos(center, ImGuiCond.Appearing, new Vector2(0.5f, 0.5f));
        var open = true;
        if (ImGui.BeginPopupModal("Confirm Database Reload##reload_db", ref open, ImGuiWindowFlags.AlwaysAutoResize))
        {
            ImGui.TextColored(new Vector4(1.0f, 0.72f, 0.32f, 1.0f), "Warning: Clear & Re-Import Model Database");
            ImGui.Separator();
            ImGui.PushTextWrapPos(445f);
            ImGui.TextWrapped(
                "This will clear the entire Demi-Human directory and invalidate all cached 3D models/textures, then re-import every entry fresh from FFXIV game sheets.");
            ImGui.Spacing();
            ImGui.TextColored(new Vector4(0.62f, 0.85f, 1.0f, 1.0f),
                "Filter rule applied during import:\n" +
                "• Populates all Type-2 Demi-Humans and sizes their Human Body base structurally from geometry height & skeleton (e.g. Child vs Adult Midlander).\n" +
                "• Ignores playable human-body custom NPCs (e.g. Ryne, Visna) that already use human models.");
            ImGui.PopTextWrapPos();
            ImGui.Spacing();
            ImGui.Separator();

            if (ImGui.Button("Clear & Reload Database", new Vector2(195f, 0f)))
            {
                _demihumanDatabase.Clear();
                _cachedGameNpcMatches.Clear();
                _lastGameNpcQuery = string.Empty;
                _activeBodyModStatuses.Clear();
                _activeBodyModPayloads.Clear();
                _assetLoader.InvalidateCache();

                ReloadDemiHumanDatabase(selectFirstIfMissing: true);
                _statusMessage =
                    $"Database cleared & reloaded: {_demihumanDatabase.Count} Demi-Human entries populated as Humans " +
                    $"({_ignoredHumanBodyCount} custom human-body entries skipped).";
                ImGui.CloseCurrentPopup();
            }

            ImGui.SameLine();
            if (ImGui.Button("Cancel", new Vector2(110f, 0f)))
                ImGui.CloseCurrentPopup();

            ImGui.EndPopup();
        }
    }

    public void Dispose() => _modelViewer.Dispose();
}
