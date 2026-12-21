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
    private string _importFilePath = string.Empty;
    private string _statusMessage = string.Empty;
    private bool _overwriteOnImport = true;
    private bool _autoFollowGameTarget = true;
    private uint _lastObservedTargetId = 0;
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

    // NPC Profiles tab state (unified Body Mod Kit, Bones, Textures, Native DataPath & optional Appearance Designs)
    private string _glamourEditingId = string.Empty;
    private string _glamourProfileName = string.Empty;
    private string _glamourActorPattern = string.Empty;
    private int _glamourModelId = 0;
    private int _glamourHumanBaseIndex = 0;
    private string _glamourNativeDataPath = string.Empty;
    private string _glamourNativeSkeletonPath = string.Empty;
    private string _glamourBodyModSourcePath = string.Empty;
    private string _glamourBodyModSourceLabel = string.Empty;
    private string _glamourCustomSkinTexPath = string.Empty;
    private Dictionary<string, string> _glamourCustomModFiles = new(StringComparer.OrdinalIgnoreCase);
    private List<BoneInjectionRule> _glamourMergedBones = [];
    private List<ParentBoneDatapathSwap> _glamourParentBoneDatapathSwaps = [];
    private static readonly string[] CanonicalParentBones =
    [
        "n_root", "n_throw", "n_hara",
        "j_kosi", "j_sebo_a", "j_sebo_b", "j_sebo_c",
        "j_kubi", "j_kao", "j_ago",
        "j_sako_l", "j_ude_a_l", "j_ude_b_l", "j_te_l",
        "j_sako_r", "j_ude_a_r", "j_ude_b_r", "j_te_r",
        "j_asi_a_l", "j_asi_b_l", "j_asi_c_l", "j_asi_d_l",
        "j_asi_a_r", "j_asi_b_r", "j_asi_c_r", "j_asi_d_r",
        "j_siri_l", "j_siri_r", "j_mune_l", "j_mune_r",
        "j_sippo_a", "j_mimi_l", "j_mimi_r",
    ];
    private BodyModAssetPayload? _glamourActivePayload;
    private string _glamourDesignData = string.Empty;
    private string _glamourSourceDesignId = string.Empty;
    private string _glamourSourceDesignPath = string.Empty;
    private bool _glamourAutoApply = true;
    private bool _glamourApplyEquip = true;
    private bool _glamourApplyCust = true;
    private bool _glamourTranslateNativeMotions = true;
    private int _glamourBodyKitIndex = 0;
    private string _glamourDetectedBodyKit = "Bibo+";
    private string _glamourDetectedBodySource = "Default (Female -> Bibo+)";
    private static readonly string[] ProfileBodyKitKeys = ["Auto", "YAS", "TBSE", "Bibo+", "IVCS2", "Gen3", "Vanilla"];
    private string _glamourProfileSearch = string.Empty;
    private string _savedGlamourSearch = string.Empty;
    private string _expandedSavedProfileKey = string.Empty;
    private List<SavedGlamourerDesign> _savedGlamourerDesigns = [];
    private bool _savedGlamourDesignsLoaded;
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

    private sealed record MergedNpcProfileEntry(
        string Key,
        string DisplayName,
        string ActorPattern,
        uint ModelId,
        GlamourerNpcProfile? DesignProfile,
        ActorBoneProfile? BoneProfile);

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

    private static readonly string[] SwapRaceLabels = HumanBases
        .Select(h => h.Race.EndsWith(" Child", StringComparison.OrdinalIgnoreCase)
            ? $"{h.Race[..^6]} {h.Gender} Child ({h.Code})"
            : $"{h.Race} {h.Gender} ({h.Code})")
        .ToArray();

    private static readonly string[] SwapRaceDropdownLabels = ["None (Default)", .. SwapRaceLabels];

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
        : base("Boneforge###BoneForgeMain")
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

        _overwriteOnImport = config.OverwriteOnImport;
        _autoFollowGameTarget = config.AutoFollowGameTarget;
        _glamourApplyEquip = config.DefaultApplyEquipment;
        _glamourApplyCust = config.DefaultApplyCustomization;
        _modelViewer.ShowBones = config.ShowInjectedBonesInOverlay;

        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(1040, 660),
            MaximumSize = new Vector2(1800, 1140),
        };
    }

    public void OpenSettings()
    {
        IsOpen = true;
        _requestedTab = "settings";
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

        if (selectFirstIfMissing && _demihumanDatabase.Count > 0)
        {
            var first = _demihumanDatabase[0];
            _selectedCatalogId = first.Id;
            _selectedGameNpc = null;
            _selectedLiveObjectId = null;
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
            _statusMessage = "Synced updated design(s) live to NPC profiles.";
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
        var npcTarget = ResolveEffectiveNpcTarget(ctx, liveObj);
        if (ctx.IsCatalogModel)
            ctx = ctx with { LiveObject = npcTarget };

        if (!string.IsNullOrEmpty(_statusMessage))
        {
            ImGui.TextColored(new Vector4(0.45f, 0.85f, 0.55f, 1f), _statusMessage);
            ImGui.Separator();
        }

        if (ImGui.BeginTabBar("BoneForgeTabs"))
        {
            var glamFlags = string.Equals(_requestedTab, "glamourer", StringComparison.Ordinal)
                ? ImGuiTabItemFlags.SetSelected
                : ImGuiTabItemFlags.None;
            if (ImGui.BeginTabItem("NPC Profiles", glamFlags))
            {
                if (string.Equals(_requestedTab, "glamourer", StringComparison.Ordinal))
                    _requestedTab = null;
                DrawGlamourerProfilesTab(ctx, npcTarget);
                ImGui.EndTabItem();
            }

            var viewerFlags = string.Equals(_requestedTab, "viewer", StringComparison.Ordinal)
                ? ImGuiTabItemFlags.SetSelected
                : ImGuiTabItemFlags.None;
            if (ImGui.BeginTabItem("Model Viewer", viewerFlags))
            {
                if (string.Equals(_requestedTab, "viewer", StringComparison.Ordinal))
                    _requestedTab = null;
                DrawModelViewerAndNpcListTab(ctx, npcTarget);
                ImGui.EndTabItem();
            }

            var diagLabel = _diagReport is { ErrorCount: > 0 }
                ? $"Mod & Anim Diagnostics ({_diagReport.ErrorCount} err)###DiagTab"
                : _diagReport is { WarningCount: > 0 }
                    ? $"Mod & Anim Diagnostics ({_diagReport.WarningCount} warn)###DiagTab"
                    : "Mod & Anim Diagnostics###DiagTab";
            if (ImGui.BeginTabItem(diagLabel))
            {
                DrawPenumbraDiagnosticsTab(npcTarget ?? _objectTable.LocalPlayer);
                ImGui.EndTabItem();
            }

            var settingsFlags = string.Equals(_requestedTab, "settings", StringComparison.Ordinal)
                ? ImGuiTabItemFlags.SetSelected
                : ImGuiTabItemFlags.None;
            if (ImGui.BeginTabItem("Settings###SettingsTab", settingsFlags))
            {
                if (string.Equals(_requestedTab, "settings", StringComparison.Ordinal))
                    _requestedTab = null;
                DrawSettingsTab(npcTarget ?? _objectTable.LocalPlayer);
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

        return _targetManager.Target ?? _targetManager.GPoseTarget;
    }

    private IGameObject? ResolveEffectiveNpcTarget(InspectionContext ctx, IGameObject? liveObj)
    {
        if (!ctx.IsCatalogModel)
            return liveObj;

        return FindLiveNpcForCatalogContext(ctx);
    }

    private IGameObject? FindLiveNpcForCatalogContext(InspectionContext ctx)
    {
        var cleanTargetName = NormalizeProfileKeyName(ctx.DisplayName);
        var modelIds = new HashSet<uint>();
        if (ctx.ModelId > 0)
            modelIds.Add(ctx.ModelId);
        if (ctx.MergedModelCharaIds is not null)
        {
            foreach (var id in ctx.MergedModelCharaIds)
            {
                if (id > 0)
                    modelIds.Add(id);
            }
        }

        bool MatchesCatalogActor(IGameObject obj, bool allowPlayer)
        {
            if (obj is null || obj.Address == nint.Zero)
                return false;
            if (!allowPlayer && obj.ObjectIndex == 0)
                return false;

            var (actorName, liveMc) = _penumbraGlamourerIpc.GetLiveActorIdentity(obj);
            var cleanLive = NormalizeProfileKeyName(actorName);
            if (!string.IsNullOrWhiteSpace(cleanTargetName) &&
                !string.IsNullOrWhiteSpace(cleanLive) &&
                (string.Equals(cleanLive, cleanTargetName, StringComparison.OrdinalIgnoreCase) ||
                 cleanLive.Contains(cleanTargetName, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            return liveMc > 0 && modelIds.Contains(liveMc);
        }

        var directTarget = _targetManager.Target ?? _targetManager.GPoseTarget;
        if (directTarget is not null && MatchesCatalogActor(directTarget, allowPlayer: false))
            return directTarget;

        // Prioritize cutscene / GPose actors (ObjectIndex >= 200), then live world NPCs; never fall back to LocalPlayer
        IGameObject? worldMatch = null;
        foreach (var obj in _objectTable)
        {
            if (obj.ObjectIndex == 0)
                continue;
            if (obj is not ICharacter && obj.ObjectKind is not (ObjectKind.BattleNpc or ObjectKind.EventNpc or ObjectKind.Companion))
                continue;
            if (!MatchesCatalogActor(obj, allowPlayer: false))
                continue;

            if (obj.ObjectIndex >= 200)
                return obj;
            worldMatch ??= obj;
        }

        return worldMatch;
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
            var defaultNpcPack = BodyModPacks.GetDefaultPackForHumanCode(_selectedGameNpc.AssetCode);
            var rules = _boneInjector.GetRulesForCatalogModel(npcKey, defaultNpcPack.Bones);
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

    private static readonly string[] NpcExpansionLabels =
        DemihumanCatalog.Expansions.Select(e => e.Label).ToArray();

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

            if (!matched)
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
        ImGui.SameLine();
        if (ImGui.SmallButton("Reset Settings to Defaults##set_reset"))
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

            _autoFollowGameTarget = _config.AutoFollowGameTarget;
            _overwriteOnImport = _config.OverwriteOnImport;
            _modelViewer.ShowBones = _config.ShowInjectedBonesInOverlay;
            _glamourApplyEquip = _config.DefaultApplyEquipment;
            _glamourApplyCust = _config.DefaultApplyCustomization;

            _pluginInterface.SavePluginConfig(_config);
            _penumbraGlamourerIpc.InvalidateGlamourerProfileCache();
            _cplusIpc.RefreshAvailability();
            _statusMessage = "Reset general plugin settings to defaults (saved NPC profiles preserved).";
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

                ImGui.EndChild();
            }

            ImGui.SameLine(0, 10f);

            // Right Column: Glamourer + Penumbra + Customize+ Integrations
            if (ImGui.BeginChild("SettingsRightCol", new Vector2(0, 0), true))
            {
                // Glamourer section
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

                // Penumbra & Customize+ section
                var penColor = _penumbraGlamourerIpc.IsPenumbraAvailable
                    ? new Vector4(0.42f, 0.90f, 0.56f, 1f)
                    : new Vector4(0.95f, 0.55f, 0.38f, 1f);
                ImGui.TextColored(new Vector4(0.96f, 0.78f, 0.38f, 1f), "Penumbra & Customize+ Integration");
                ImGui.SameLine();
                ImGui.TextColored(penColor,
                    _penumbraGlamourerIpc.IsPenumbraAvailable
                        ? $"(Penumbra {_penumbraGlamourerIpc.PenumbraVersionText} · Engine {(_penumbraGlamourerIpc.IsPenumbraModEngineEnabled ? "On" : "Off")})"
                        : $"(Penumbra {_penumbraGlamourerIpc.PenumbraVersionText})");
                ImGui.Separator();

                var enableTempMods = _config.EnablePenumbraTempMods;
                if (ImGui.Checkbox("Enable Penumbra Temporary Mod Redirects##set_pen_temp", ref enableTempMods))
                {
                    _config.EnablePenumbraTempMods = enableTempMods;
                    if (!enableTempMods)
                        _penumbraGlamourerIpc.ClearAllBoneForgeTempMods();
                    changed = true;
                }
                DrawHelpTooltip("Penumbra Temp Mods", "Allows Boneforge to push temporary skeleton, datapath, and custom mod file redirects to Penumbra collections.");

                var enableAnimRouting = _config.EnablePenumbraAnimPathRouting;
                if (ImGui.Checkbox("Enable Penumbra .pap / .tmb Animation Routing##set_pen_anim", ref enableAnimRouting))
                {
                    _config.EnablePenumbraAnimPathRouting = enableAnimRouting;
                    changed = true;
                }
                DrawHelpTooltip("Animation Path Routing", "Routes missing Human/Demi-Human animation (.pap) and timeline (.tmb) paths back to native files or Race Swapper overrides.");

                var enableDesignMods = _config.EnableDesignModOverrides;
                if (ImGui.Checkbox("Apply Design Penumbra Mod Settings to Collection##set_pen_mods", ref enableDesignMods))
                {
                    _config.EnableDesignModOverrides = enableDesignMods;
                    changed = true;
                }

                var enableCplus = _config.EnableCustomizePlusIntegration;
                if (ImGui.Checkbox("Enable Customize+ IPC Integration##set_cplus_enable", ref enableCplus))
                {
                    _config.EnableCustomizePlusIntegration = enableCplus;
                    _cplusIpc.RefreshAvailability();
                    changed = true;
                }
                ImGui.SameLine();
                ImGui.TextDisabled($"[{_cplusIpc.ApiVersionText}]");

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
