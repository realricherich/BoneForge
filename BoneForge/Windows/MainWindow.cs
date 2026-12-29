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

public sealed partial class MainWindow : Window, IDisposable
{
    private readonly Configuration _config;
    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly ITargetManager _targetManager;
    private readonly IObjectTable _objectTable;
    private readonly IDataManager _dataManager;
    private readonly SkeletonService _skeletonService;
    private readonly BoneInjector _boneInjector;
    private readonly ModBoneImporter _importer;
    private readonly CustomizePlusIpc _cplusIpc;
    private readonly CustomizePlusAssignmentRuntime _customizePlusRuntime;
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
    private nint _lastObservedTargetAddress = nint.Zero;
    private int _selectedHumanBaseIndex = 0;

    // Direct Catalog / Live / ENpc Model Inspection state
    private string? _selectedCatalogId = "titania";
    private nint _selectedLiveObjectAddress = nint.Zero;
    private ushort _selectedLiveObjectIndex = 0;
    private bool _liveSelectionFromAutoFollow = false;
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
    private bool _glamourApplyEventNpcs = true;
    private bool _glamourApplyBattleNpcs = true;
    private bool _glamourApplyCutsceneActors = true;
    private bool _glamourApplyPlayers = true;
    private int _glamourFormScopeIdx = 0;
    private static readonly string[] GlamourerFormScopeLabels = ["All Forms", "Humanoid Only", "Non-Humanoid Only"];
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

    // Customize+ Assignments tab state
    private string _cpSelectedProfileKey = "Unassigned"; // "Unassigned", "Disable", or profile Guid.ToString("N")
    private string _cpProfileSearch = string.Empty;
    private string _cpGroupSearch = string.Empty;
    private string _cpPopupGroupKey = string.Empty;
    private string _cpPopupProfileSearch = string.Empty;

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
        IDataManager dataManager,
        SkeletonService skeletonService,
        BoneInjector boneInjector,
        ModBoneImporter importer,
        CustomizePlusIpc cplusIpc,
        CustomizePlusAssignmentRuntime customizePlusRuntime,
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
        _dataManager = dataManager;
        _skeletonService = skeletonService;
        _boneInjector = boneInjector;
        _importer = importer;
        _cplusIpc = cplusIpc;
        _customizePlusRuntime = customizePlusRuntime;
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
            ClearLiveActorSelection();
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

        var explicitTarget = _targetManager.GPoseTarget ?? _targetManager.Target;
        var explicitTargetAddr = explicitTarget?.Address ?? nint.Zero;
        if (_autoFollowGameTarget)
        {
            if (explicitTarget is not null)
            {
                if (explicitTargetAddr != _lastObservedTargetAddress)
                {
                    _lastObservedTargetAddress = explicitTargetAddr;
                    SelectLiveActor(explicitTarget, fromAutoFollow: true);
                }
            }
            else
            {
                _lastObservedTargetAddress = nint.Zero;
                if (_liveSelectionFromAutoFollow)
                    ClearLiveActorSelection();
            }
        }
        else
        {
            _lastObservedTargetAddress = nint.Zero;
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

            var cplusFlags = string.Equals(_requestedTab, "customizeplus", StringComparison.Ordinal)
                ? ImGuiTabItemFlags.SetSelected
                : ImGuiTabItemFlags.None;
            if (ImGui.BeginTabItem("Customize+ Assignments###CustomizePlusTab", cplusFlags))
            {
                if (string.Equals(_requestedTab, "customizeplus", StringComparison.Ordinal))
                    _requestedTab = null;
                DrawCustomizePlusAssignmentsTab(npcTarget ?? _objectTable.LocalPlayer);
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

    private void SelectLiveActor(IGameObject actor, bool fromAutoFollow = false)
    {
        _selectedCatalogId = null;
        _selectedGameNpc = null;
        _selectedLiveObjectAddress = actor.Address;
        _selectedLiveObjectIndex = (ushort)actor.ObjectIndex;
        _liveSelectionFromAutoFollow = fromAutoFollow;
    }

    private void ClearLiveActorSelection()
    {
        _selectedLiveObjectAddress = nint.Zero;
        _selectedLiveObjectIndex = 0;
        _liveSelectionFromAutoFollow = false;
    }

    private IGameObject? ResolveLiveTarget()
    {
        var explicitTarget = _targetManager.GPoseTarget ?? _targetManager.Target;
        if (_selectedLiveObjectAddress != nint.Zero)
        {
            if (explicitTarget is not null && explicitTarget.Address == _selectedLiveObjectAddress)
                return explicitTarget;

            if (_selectedLiveObjectIndex < _objectTable.Length)
            {
                var byIdx = _objectTable[_selectedLiveObjectIndex];
                if (byIdx is not null && byIdx.Address == _selectedLiveObjectAddress)
                    return byIdx;
            }

            foreach (var obj in _objectTable)
            {
                if (obj is not null && obj.Address == _selectedLiveObjectAddress)
                {
                    _selectedLiveObjectIndex = (ushort)obj.ObjectIndex;
                    return obj;
                }
            }

            ClearLiveActorSelection();
        }

        return explicitTarget;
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

        var directTarget = _targetManager.GPoseTarget ?? _targetManager.Target;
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
            var liveKey = $"live_{liveObj.ObjectIndex}_{liveObj.Address}";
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
                $"{liveObj.EntityId}_{liveObj.ObjectIndex}",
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
        ClearLiveActorSelection();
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

    private static bool MatchesActorForProfile(string actorName, uint modelId, GlamourerNpcProfile profile)
        => (profile.ModelId > 0 && profile.ModelId == modelId) ||
           (!string.IsNullOrWhiteSpace(profile.ActorNamePattern) &&
            actorName.Contains(profile.ActorNamePattern, StringComparison.OrdinalIgnoreCase));

    private bool IsLiveObjectAllowedByGlamourerScope(IGameObject obj, uint modelCharaId, GlamourerNpcProfile profile)
    {
        if (obj.ObjectIndex >= 200 && !profile.ApplyToCutsceneActors)
            return false;

        switch (obj.ObjectKind)
        {
            case ObjectKind.EventNpc:
            case ObjectKind.Retainer:
                if (!profile.ApplyToEventNpcs)
                    return false;
                break;
            case ObjectKind.BattleNpc:
                if (!profile.ApplyToBattleNpcs)
                    return false;
                break;
            case ObjectKind.Pc:
                if (!profile.ApplyToPlayers)
                    return false;
                break;
            case ObjectKind.Cutscene:
                if (!profile.ApplyToCutsceneActors)
                    return false;
                break;
        }

        if (profile.FormScope != GlamourerFormScope.AllForms)
        {
            var isHumanoid = true;
            if (modelCharaId > 0)
            {
                var mcSheet = _dataManager.GetExcelSheet<Lumina.Excel.Sheets.ModelChara>();
                if (mcSheet is not null && mcSheet.TryGetRow(modelCharaId, out var row))
                    isHumanoid = row.Type is 1 or 2;
            }

            if (profile.FormScope == GlamourerFormScope.HumanoidOnly && !isHumanoid)
                return false;
            if (profile.FormScope == GlamourerFormScope.NonHumanoidOnly && isHumanoid)
                return false;
        }

        return true;
    }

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
