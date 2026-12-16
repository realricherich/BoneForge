using System.Text.RegularExpressions;
using BoneForge.Ipc;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Newtonsoft.Json.Linq;

namespace BoneForge.Services;

public enum DiagnosticSeverity
{
    Error = 0,
    Warning = 1,
    Info = 2,
}

public sealed record PenumbraAnimDiagnosticItem(
    DiagnosticSeverity Severity,
    string Category,
    string ModName,
    string ModDirectory,
    int Priority,
    string CollectionName,
    string GamePath,
    string Title,
    string Details,
    string Mitigation);

public sealed record PenumbraCollectionSummary(
    Guid Id,
    string Name,
    int EnabledModCount,
    int AnimModCount);

public sealed record PenumbraDiagnosticsReport(
    DateTimeOffset ScannedAt,
    bool IsPenumbraRunning,
    string PenumbraVersionText,
    string ActiveCollectionName,
    Guid ActiveCollectionId,
    string PenumbraModRoot,
    List<PenumbraCollectionSummary> AvailableCollections,
    int TotalEnabledMods,
    int AnimAffectingModCount,
    int ErrorCount,
    int WarningCount,
    int InfoCount,
    string? PluginIssueTitle,
    string? PluginIssueDetails,
    string? PluginIssueMitigation,
    List<PenumbraAnimDiagnosticItem> Items);

/// <summary>
/// Inspects Penumbra active/selected collections (via live Penumbra IPC + disk fallback)
/// and BoneForge live IPC overrides to detect any enabled mods modifying
/// .pap, .sklb, .skp, .tmb, .phyb, .eid, or .avfx files that may cause animation distortion,
/// skeleton mismatches, or FFXIV crashes.
/// </summary>
public sealed class PenumbraAnimationDiagnostics
{
    private static readonly string[] AnimationExtensions =
        [".pap", ".sklb", ".skp", ".tmb", ".phyb", ".eid", ".avfx"];

    private static readonly Regex CodeFromPathRegex =
        new(@"chara/(human|demihuman|monster)/([cdm]\d{4})/", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SklbFileCodeRegex =
        new(@"([cdm]\d{4})([bfhwte]\d{4})", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly string[] CoreBodySkeletonBones =
        ["n_root", "n_hara", "j_kosi", "j_sebo_a", "j_kubi", "j_kao"];

    private readonly string _pluginConfigsDir;
    private readonly IDataManager _dataManager;
    private readonly PenumbraGlamourerIpc _ipc;
    private readonly IPluginLog _log;

    public PenumbraAnimationDiagnostics(
        IDalamudPluginInterface pluginInterface,
        IDataManager dataManager,
        PenumbraGlamourerIpc ipc,
        IPluginLog log)
    {
        _pluginConfigsDir = pluginInterface.ConfigDirectory.Parent?.FullName ?? string.Empty;
        _dataManager = dataManager;
        _ipc = ipc;
        _log = log;
    }

    private sealed class ResolvedModSetting
    {
        public bool Enabled;
        public int Priority;
        public Dictionary<string, List<string>>? OptionNames;
        public Dictionary<string, long>? OptionMasks;
    }

    private sealed class CollectionDef
    {
        public Guid Id;
        public string Name = string.Empty;
        public List<Guid> Inheritance = [];
        public Dictionary<string, ResolvedModSetting> ModSettings =
            new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class ModAssetContribution
    {
        public required string ModName;
        public required string ModDirectory;
        public required int Priority;
        public required string SourceLabel;
        public required string GamePath;
        public required string TargetPath; // local file path or swap game path
        public required bool IsFileSwap;
        public bool IsTempBoneForgeOverride;
    }

    public PenumbraDiagnosticsReport RunScan(
        Guid? requestedCollectionId = null,
        int targetObjectIndex = 0,
        bool includeCleanInfoEntries = true,
        CancellationToken ct = default)
    {
        _ipc.RefreshAvailability();

        var items = new List<PenumbraAnimDiagnosticItem>();
        var modRoot = _ipc.GetPenumbraModDirectory();
        var penDir = string.IsNullOrWhiteSpace(_pluginConfigsDir)
            ? string.Empty
            : Path.Combine(_pluginConfigsDir, "Penumbra");
        var penConfigJson = string.IsNullOrWhiteSpace(_pluginConfigsDir)
            ? string.Empty
            : Path.Combine(_pluginConfigsDir, "Penumbra.json");

        var isPenumbraRunning = _ipc.IsPenumbraAvailable;
        var hasPenumbraDiskConfig = (!string.IsNullOrEmpty(penConfigJson) && File.Exists(penConfigJson))
                                    || (!string.IsNullOrEmpty(penDir) && Directory.Exists(penDir));

        // Load collections from disk and merge with live collections from Penumbra IPC
        var collections = LoadCollections(penDir);
        var ipcCollections = _ipc.GetPenumbraCollectionsViaIpc();
        foreach (var (cid, cname) in ipcCollections)
        {
            if (cid == Guid.Empty)
                continue;
            if (collections.TryGetValue(cid, out var existing))
            {
                if (!string.IsNullOrWhiteSpace(cname))
                    existing.Name = cname;
            }
            else
            {
                collections[cid] = new CollectionDef
                {
                    Id = cid,
                    Name = string.IsNullOrWhiteSpace(cname) ? cid.ToString("N")[..8] : cname,
                };
            }
        }

        var (liveCollId, liveCollName) = _ipc.GetActiveCollectionForDiagnostics(targetObjectIndex);

        var targetCollId = requestedCollectionId is { } rid && rid != Guid.Empty
            ? rid
            : liveCollId != Guid.Empty
                ? liveCollId
                : ResolveDefaultCollectionId(penDir, penConfigJson, collections);

        var activeCollName = collections.TryGetValue(targetCollId, out var activeCollDef)
            ? activeCollDef.Name
            : (!string.IsNullOrWhiteSpace(liveCollName) ? liveCollName : "Default");

        var availableColls = collections.Values
            .Select(c => new PenumbraCollectionSummary(
                c.Id,
                string.IsNullOrWhiteSpace(c.Name) ? c.Id.ToString("N")[..8] : c.Name,
                c.ModSettings.Values.Count(v => v.Enabled),
                0))
            .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Check plugin/mod-directory availability as a plugin status banner — NEVER as a fake mod row!
        if (!isPenumbraRunning && !hasPenumbraDiskConfig)
        {
            return BuildReport(
                isPenumbraRunning,
                _ipc.PenumbraVersionText,
                activeCollName,
                targetCollId,
                modRoot,
                availableColls,
                0,
                0,
                "Penumbra plugin not detected",
                $"Penumbra IPC is not active and no Penumbra configuration was found in '{_pluginConfigsDir}'.",
                "Install and enable the Penumbra plugin in Dalamud, then click Scan Collection.",
                items);
        }

        var hasModRoot = !string.IsNullOrWhiteSpace(modRoot) && Directory.Exists(modRoot);
        if (!hasModRoot && !isPenumbraRunning)
        {
            return BuildReport(
                isPenumbraRunning,
                _ipc.PenumbraVersionText,
                activeCollName,
                targetCollId,
                modRoot,
                availableColls,
                0,
                0,
                "Penumbra Mod Root Directory is unset or missing",
                string.IsNullOrWhiteSpace(modRoot)
                    ? "Penumbra is not running and its configured Root Mod Directory is empty."
                    : $"Penumbra's configured Mod Directory does not exist on disk: '{modRoot}'.",
                "Open Penumbra Settings -> General and verify your Root Directory path.",
                items);
        }

        // Resolve effective enabled mods: prefer authoritative live Penumbra IPC first, then fall back to disk inheritance
        var ipcModNames = _ipc.GetPenumbraModListViaIpc();
        var effectiveModSettings = ResolveEffectiveModSettings(targetCollId, collections);
        var totalEnabledMods = effectiveModSettings.Values.Count(m => m.Enabled);

        // Update enabled mod count in the collection dropdown entry for the scanned collection
        for (var i = 0; i < availableColls.Count; i++)
        {
            if (availableColls[i].Id == targetCollId)
                availableColls[i] = availableColls[i] with { EnabledModCount = totalEnabledMods };
        }

        var contributions = new List<ModAssetContribution>();
        var animModDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (modDir, setting) in effectiveModSettings)
        {
            if (ct.IsCancellationRequested)
                break;

            if (!setting.Enabled)
                continue;

            var ipcModName = ipcModNames.TryGetValue(modDir, out var foundName) && !string.IsNullOrWhiteSpace(foundName)
                ? foundName.Trim()
                : string.Empty;

            var modFolder = hasModRoot ? Path.Combine(modRoot, modDir) : string.Empty;
            if (string.IsNullOrWhiteSpace(modFolder) || !Directory.Exists(modFolder))
            {
                var ipcFolder = _ipc.GetPenumbraModPathViaIpc(modDir, ipcModName);
                if (!string.IsNullOrWhiteSpace(ipcFolder) && Directory.Exists(ipcFolder))
                    modFolder = ipcFolder;
                else if (Path.IsPathRooted(modDir) && Directory.Exists(modDir))
                    modFolder = modDir;
                else
                    continue;
            }

            var modName = !string.IsNullOrWhiteSpace(ipcModName)
                ? ipcModName
                : ReadModName(modFolder, modDir);

            var modContribs = ExtractModAnimContributions(modFolder, modDir, modName, setting);
            if (modContribs.Count > 0)
            {
                animModDirs.Add(modDir);
                contributions.AddRange(modContribs);
            }
        }

        // Also inspect active BoneForge temporary Penumbra swaps applied onto the target collection or All
        foreach (var temp in _ipc.GetAppliedTempModsSnapshot())
        {
            if (temp.CollectionId != Guid.Empty && targetCollId != Guid.Empty && temp.CollectionId != targetCollId)
                continue;

            animModDirs.Add(temp.Tag);
            foreach (var (gamePath, targetPath) in temp.Swaps)
            {
                if (!IsAnimationAssetPath(gamePath) && !IsAnimationAssetPath(targetPath))
                    continue;
                contributions.Add(new ModAssetContribution
                {
                    ModName = temp.Tag,
                    ModDirectory = "(BoneForge Temp IPC)",
                    Priority = temp.Priority,
                    SourceLabel = "BoneForge Temp Swap",
                    GamePath = NormalizeGamePath(gamePath),
                    TargetPath = targetPath,
                    IsFileSwap = !Path.IsPathRooted(targetPath),
                    IsTempBoneForgeOverride = true,
                });
            }
        }

        for (var i = 0; i < availableColls.Count; i++)
        {
            if (availableColls[i].Id == targetCollId)
                availableColls[i] = availableColls[i] with { AnimModCount = animModDirs.Count };
        }

        // Group contributions by normalized GamePath to detect effective winner & multi-mod priority conflicts
        var byGamePath = contributions
            .GroupBy(c => c.GamePath, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => g.OrderByDescending(x => x.Priority).ThenBy(x => x.ModName, StringComparer.OrdinalIgnoreCase).ToList(),
                StringComparer.OrdinalIgnoreCase);

        // Cache parsed .sklb files so we only parse each skeleton once
        var sklbCache = new Dictionary<string, HavokBinaryReader.ParsedSklbData?>(StringComparer.OrdinalIgnoreCase);

        HavokBinaryReader.ParsedSklbData? ResolveEffectiveSklb(string sklbGamePath)
        {
            var norm = NormalizeGamePath(sklbGamePath);
            if (sklbCache.TryGetValue(norm, out var cached))
                return cached;

            HavokBinaryReader.ParsedSklbData? parsed = null;
            if (byGamePath.TryGetValue(norm, out var sklbMods) && sklbMods.Count > 0)
            {
                var top = sklbMods[0];
                if (!top.IsFileSwap && File.Exists(top.TargetPath))
                {
                    try { parsed = HavokBinaryReader.ParseSklb(File.ReadAllBytes(top.TargetPath)); }
                    catch { /* recorded below when inspecting SKLB itself */ }
                }
                else if (top.IsFileSwap)
                {
                    var swapNorm = NormalizeGamePath(top.TargetPath);
                    if (!string.Equals(swapNorm, norm, StringComparison.OrdinalIgnoreCase))
                        parsed = ResolveEffectiveSklb(swapNorm);
                }
            }

            if (parsed is null)
            {
                try
                {
                    var f = _dataManager.GetFile(norm);
                    if (f is not null && f.Data.Length > 0)
                        parsed = HavokBinaryReader.ParseSklb(f.Data);
                }
                catch
                {
                    // Missing vanilla file
                }
            }

            sklbCache[norm] = parsed;
            return parsed;
        }

        foreach (var (gamePath, list) in byGamePath.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (ct.IsCancellationRequested)
                break;

            var ext = Path.GetExtension(gamePath).ToLowerInvariant();
            var winner = list[0];

            // 1. Multi-mod priority conflicts on the same animation/skeleton path
            if (list.Count > 1)
            {
                var modSummary = string.Join(" > ", list.Select(x => $"{x.ModName} (P{x.Priority})"));
                var samePriorityTie = list.Count(x => x.Priority == winner.Priority) > 1;
                items.Add(new PenumbraAnimDiagnosticItem(
                    samePriorityTie ? DiagnosticSeverity.Error : DiagnosticSeverity.Warning,
                    "Mod Conflict",
                    winner.ModName,
                    winner.ModDirectory,
                    winner.Priority,
                    activeCollName,
                    gamePath,
                    samePriorityTie
                        ? $"Priority tie ({list.Count} mods modify {Path.GetFileName(gamePath)})"
                        : $"Multiple mods overwrite {Path.GetFileName(gamePath)} ({list.Count} mods)",
                    $"Overlapping mods in '{activeCollName}': {modSummary}. Mixing custom skeletons/animations between mods frequently breaks pose playback or causes out-of-bounds Havok crashes.",
                    samePriorityTie
                        ? "Adjust mod priorities in Penumbra or disable the conflicting animation/skeleton option."
                        : $"Active winner is '{winner.ModName}' (P{winner.Priority}); verify lower-priority mods don't depend on their own copy of this asset."));
            }

            // 2. Inspect effective winner file (or each mod file if it has structural errors)
            foreach (var c in list)
            {
                if (!c.IsFileSwap)
                {
                    if (!File.Exists(c.TargetPath))
                    {
                        items.Add(new PenumbraAnimDiagnosticItem(
                            DiagnosticSeverity.Error,
                            "Missing Asset",
                            c.ModName,
                            c.ModDirectory,
                            c.Priority,
                            activeCollName,
                            gamePath,
                            "Missing modded animation/skeleton file on disk",
                            $"Mod option '{c.SourceLabel}' maps '{gamePath}' to '{c.TargetPath}', which does not exist.",
                            "Reinstall or repair the mod in Penumbra."));
                        continue;
                    }
                }
                else
                {
                    AnalyzeFileSwap(c, activeCollName, ResolveEffectiveSklb, items);
                    continue;
                }

                try
                {
                    if (ext == ".sklb")
                    {
                        var bytes = File.ReadAllBytes(c.TargetPath);
                        AnalyzeSklbMod(c, bytes, activeCollName, items, includeCleanInfoEntries && ReferenceEquals(c, winner));
                    }
                    else if (ext == ".pap")
                    {
                        var bytes = File.ReadAllBytes(c.TargetPath);
                        AnalyzePapMod(c, bytes, activeCollName, ResolveEffectiveSklb, items, includeCleanInfoEntries && ReferenceEquals(c, winner));
                    }
                    else if (ext is ".tmb" or ".phyb" or ".eid" or ".avfx" or ".skp")
                    {
                        var bytes = File.ReadAllBytes(c.TargetPath);
                        var structuralError = ValidateAuxiliaryAnimAsset(ext, bytes);
                        if (!string.IsNullOrEmpty(structuralError))
                        {
                            items.Add(new PenumbraAnimDiagnosticItem(
                                DiagnosticSeverity.Error,
                                $"Corrupt {ext.TrimStart('.').ToUpperInvariant()}",
                                c.ModName,
                                c.ModDirectory,
                                c.Priority,
                                activeCollName,
                                gamePath,
                                $"Invalid or truncated {ext} asset ({c.SourceLabel})",
                                $"{structuralError} File: '{c.TargetPath}' ({bytes.Length:N0} bytes).",
                                "Disable or re-export this mod file in Penumbra."));
                        }
                        else if (includeCleanInfoEntries && ReferenceEquals(c, winner) && list.Count == 1)
                        {
                            items.Add(new PenumbraAnimDiagnosticItem(
                                DiagnosticSeverity.Info,
                                $"{ext.TrimStart('.').ToUpperInvariant()} Override",
                                c.ModName,
                                c.ModDirectory,
                                c.Priority,
                                activeCollName,
                                gamePath,
                                $"Active {ext} animation/physics mod ({c.SourceLabel})",
                                $"Mod '{c.ModName}' replaces '{gamePath}' (file size {bytes.Length:N0} bytes).",
                                "Active override (header valid)."));
                        }
                    }
                }
                catch (Exception ex)
                {
                    items.Add(new PenumbraAnimDiagnosticItem(
                        DiagnosticSeverity.Error,
                        "Parse Failure",
                        c.ModName,
                        c.ModDirectory,
                        c.Priority,
                        activeCollName,
                        gamePath,
                        $"Failed to inspect modded {ext} file",
                        $"Error reading '{c.TargetPath}': {ex.Message}",
                        "Verify the file is not corrupted or packed in an invalid format."));
                }
            }
        }

        // Order Errors first, then Warnings, then Info
        items = items
            .OrderBy(i => (int)i.Severity)
            .ThenByDescending(i => i.Priority)
            .ThenBy(i => i.ModName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(i => i.GamePath, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return BuildReport(
            isPenumbraRunning,
            _ipc.PenumbraVersionText,
            activeCollName,
            targetCollId,
            modRoot,
            availableColls,
            totalEnabledMods,
            animModDirs.Count,
            null,
            null,
            null,
            items);
    }

    private static PenumbraDiagnosticsReport BuildReport(
        bool isPenumbraRunning,
        string penumbraVersionText,
        string collName,
        Guid collId,
        string modRoot,
        List<PenumbraCollectionSummary> availableColls,
        int totalEnabledMods,
        int animAffectingModCount,
        string? pluginIssueTitle,
        string? pluginIssueDetails,
        string? pluginIssueMitigation,
        List<PenumbraAnimDiagnosticItem> items)
    {
        return new PenumbraDiagnosticsReport(
            DateTimeOffset.UtcNow,
            isPenumbraRunning,
            penumbraVersionText,
            collName,
            collId,
            modRoot,
            availableColls,
            totalEnabledMods,
            animAffectingModCount,
            items.Count(i => i.Severity == DiagnosticSeverity.Error),
            items.Count(i => i.Severity == DiagnosticSeverity.Warning),
            items.Count(i => i.Severity == DiagnosticSeverity.Info),
            pluginIssueTitle,
            pluginIssueDetails,
            pluginIssueMitigation,
            items);
    }

    private Dictionary<string, ResolvedModSetting> ResolveEffectiveModSettings(
        Guid targetCollId,
        Dictionary<Guid, CollectionDef> diskCollections)
    {
        // Prefer live Penumbra IPC (handles all collection inheritance, temporary settings, and option names directly)
        if (_ipc.IsPenumbraAvailable && targetCollId != Guid.Empty)
        {
            var ipcAll = _ipc.GetPenumbraAllModSettingsViaIpc(targetCollId);
            if (ipcAll is not null)
            {
                var map = new Dictionary<string, ResolvedModSetting>(StringComparer.OrdinalIgnoreCase);
                foreach (var (modDir, tuple) in ipcAll)
                {
                    map[modDir] = new ResolvedModSetting
                    {
                        Enabled = tuple.Enabled,
                        Priority = tuple.Priority,
                        OptionNames = tuple.Options,
                    };
                }
                return map;
            }
        }

        // Fallback: resolve inheritance from disk collections/*.json
        return ResolveInheritedModSettingsFromDisk(targetCollId, diskCollections);
    }

    private void AnalyzeSklbMod(
        ModAssetContribution c,
        byte[] bytes,
        string collName,
        List<PenumbraAnimDiagnosticItem> items,
        bool emitCleanInfo)
    {
        var parsed = HavokBinaryReader.ParseSklb(bytes);
        if (parsed is null)
        {
            items.Add(new PenumbraAnimDiagnosticItem(
                DiagnosticSeverity.Error,
                "Invalid SKLB",
                c.ModName,
                c.ModDirectory,
                c.Priority,
                collName,
                c.GamePath,
                "Corrupt or unrecognized SKLB Havok header",
                $"Could not find a valid Havok packfile inside '{c.TargetPath}'. Game will crash when loading actors using '{c.GamePath}'.",
                "Disable this skeleton option or replace it with a valid Dawntrail-compatible .sklb."));
            return;
        }

        if (parsed.HavokPointerSize != 8)
        {
            items.Add(new PenumbraAnimDiagnosticItem(
                DiagnosticSeverity.Error,
                "Legacy 32-Bit SKLB",
                c.ModName,
                c.ModDirectory,
                c.Priority,
                collName,
                c.GamePath,
                $"32-bit Havok SKLB packfile (pointer size {parsed.HavokPointerSize}B) — CRASH RISK",
                $"'{c.TargetPath}' uses a legacy {parsed.HavokPointerSize * 8}-bit Havok layout instead of Dawntrail 64-bit Havok. Loading this skeleton crashes the game.",
                "Update or disable this pre-Dawntrail skeleton mod in Penumbra."));
        }

        foreach (var err in parsed.StructuralErrors)
        {
            items.Add(new PenumbraAnimDiagnosticItem(
                DiagnosticSeverity.Error,
                "Corrupt Skeleton",
                c.ModName,
                c.ModDirectory,
                c.Priority,
                collName,
                c.GamePath,
                "Invalid SKLB bone hierarchy (crash risk)",
                $"{err} (Mod: '{c.ModName}', Option: '{c.SourceLabel}').",
                "Fix or disable this skeleton mod in Penumbra."));
        }

        // Check core body bones when modifying a base body skeleton (b0001)
        if (c.GamePath.Contains("/skeleton/base/b0001/", StringComparison.OrdinalIgnoreCase))
        {
            var missingCore = CoreBodySkeletonBones.Where(b => !parsed.IndexByName.ContainsKey(b)).ToArray();
            if (missingCore.Length > 0)
            {
                items.Add(new PenumbraAnimDiagnosticItem(
                    DiagnosticSeverity.Error,
                    "Missing Core Bones",
                    c.ModName,
                    c.ModDirectory,
                    c.Priority,
                    collName,
                    c.GamePath,
                    $"Modded base skeleton missing core bones ({string.Join(", ", missingCore)})",
                    $"'{c.GamePath}' in '{c.ModName}' has {parsed.BoneNames.Length} bones but omits required FFXIV bones: {string.Join(", ", missingCore)}. Animations targeting these bones will distort or fail.",
                    "Disable incompatible custom skeleton or verify race match."));
            }
        }

        // Compare bone count, index ordering, parent hierarchy & missing vanilla bones against game base file
        try
        {
            var vanillaFile = _dataManager.GetFile(c.GamePath);
            if (vanillaFile is not null && vanillaFile.Data.Length > 0)
            {
                var vanillaSklb = HavokBinaryReader.ParseSklb(vanillaFile.Data);
                if (vanillaSklb is not null && vanillaSklb.BoneNames.Length > 0)
                {
                    var droppedVanilla = vanillaSklb.BoneNames
                        .Where(bn => !parsed.IndexByName.ContainsKey(bn))
                        .ToArray();

                    var reordered = new List<string>();
                    var reparented = new List<string>();
                    var sharedLen = Math.Min(vanillaSklb.BoneNames.Length, parsed.BoneNames.Length);
                    for (var i = 0; i < sharedLen; i++)
                    {
                        var vName = vanillaSklb.BoneNames[i];
                        var mName = parsed.BoneNames[i];
                        if (!string.Equals(vName, mName, StringComparison.OrdinalIgnoreCase))
                        {
                            if (reordered.Count < 8)
                                reordered.Add($"#{i}: {vName} -> {mName}");
                            continue;
                        }

                        if (i < vanillaSklb.ParentIndices.Length && i < parsed.ParentIndices.Length)
                        {
                            var vParIdx = vanillaSklb.ParentIndices[i];
                            var mParIdx = parsed.ParentIndices[i];
                            var vParName = vParIdx >= 0 && vParIdx < vanillaSklb.BoneNames.Length ? vanillaSklb.BoneNames[vParIdx] : "<root>";
                            var mParName = mParIdx >= 0 && mParIdx < parsed.BoneNames.Length ? parsed.BoneNames[mParIdx] : "<root>";
                            if (!string.Equals(vParName, mParName, StringComparison.OrdinalIgnoreCase) && reparented.Count < 8)
                                reparented.Add($"{mName}: {vParName} -> {mParName}");
                        }
                    }

                    if (parsed.BoneNames.Length < vanillaSklb.BoneNames.Length)
                    {
                        items.Add(new PenumbraAnimDiagnosticItem(
                            DiagnosticSeverity.Error,
                            "Shrunk Skeleton",
                            c.ModName,
                            c.ModDirectory,
                            c.Priority,
                            collName,
                            c.GamePath,
                            $"Skeleton has fewer bones than vanilla ({parsed.BoneNames.Length} vs {vanillaSklb.BoneNames.Length})",
                            $"Vanilla '{c.GamePath}' has {vanillaSklb.BoneNames.Length} bones, while '{c.ModName}' only defines {parsed.BoneNames.Length} bones (missing: {string.Join(", ", droppedVanilla.Take(8))}{(droppedVanilla.Length > 8 ? "..." : "")}). Vanilla/modded animations indexing higher bones will out-of-bounds crash!",
                            "Re-export skeleton from current Dawntrail vanilla skeleton preserving all indices, or rely on BoneForge crash-guard bounds clamping."));
                    }

                    if (reordered.Count > 0)
                    {
                        items.Add(new PenumbraAnimDiagnosticItem(
                            DiagnosticSeverity.Error,
                            "Reordered Skeleton Indices",
                            c.ModName,
                            c.ModDirectory,
                            c.Priority,
                            collName,
                            c.GamePath,
                            $"Skeleton shifts vanilla bone indices ({reordered.Count}+ mismatched)",
                            $"Vanilla bone order in '{c.GamePath}' was changed by '{c.ModName}' ({string.Join(", ", reordered)}). Animations targeting original indices will drive wrong bones or skew violently.",
                            "Replace with a skeleton that appends extra bones strictly after all vanilla indices."));
                    }
                    else if (droppedVanilla.Length > 0)
                    {
                        items.Add(new PenumbraAnimDiagnosticItem(
                            DiagnosticSeverity.Warning,
                            "Renamed/Missing Bones",
                            c.ModName,
                            c.ModDirectory,
                            c.Priority,
                            collName,
                            c.GamePath,
                            $"Skeleton removed or renamed {droppedVanilla.Length} vanilla bones",
                            $"Missing vanilla bones: {string.Join(", ", droppedVanilla.Take(8))}{(droppedVanilla.Length > 8 ? "..." : "")}. Animations driving those bones may deform.",
                            "Verify custom skeleton compatibility."));
                    }

                    if (reparented.Count > 0)
                    {
                        items.Add(new PenumbraAnimDiagnosticItem(
                            DiagnosticSeverity.Warning,
                            "Modified Bone Hierarchy",
                            c.ModName,
                            c.ModDirectory,
                            c.Priority,
                            collName,
                            c.GamePath,
                            $"Skeleton reparented vanilla bones ({reparented.Count}+ changed)",
                            $"Parent bones differ from vanilla in '{c.ModName}': {string.Join(", ", reparented)}. Cutscenes and custom animations may twist or distort affected limbs.",
                            "Verify custom skeleton compatibility with vanilla animations."));
                    }

                    if (emitCleanInfo &&
                        parsed.HavokPointerSize == 8 &&
                        parsed.StructuralErrors.Count == 0 &&
                        parsed.BoneNames.Length >= vanillaSklb.BoneNames.Length &&
                        reordered.Count == 0 &&
                        droppedVanilla.Length == 0 &&
                        reparented.Count == 0)
                    {
                        items.Add(new PenumbraAnimDiagnosticItem(
                            DiagnosticSeverity.Info,
                            "SKLB Override",
                            c.ModName,
                            c.ModDirectory,
                            c.Priority,
                            collName,
                            c.GamePath,
                            $"Valid SKLB override ({parsed.BoneNames.Length} bones vs vanilla {vanillaSklb.BoneNames.Length})",
                            $"Mod '{c.ModName}' adds {Math.Max(0, parsed.BoneNames.Length - vanillaSklb.BoneNames.Length)} extra bones while preserving all vanilla indices.",
                            "Safe skeleton extension."));
                    }
                }
            }
        }
        catch
        {
            // Ignore vanilla comparison failure
        }
    }

    private void AnalyzePapMod(
        ModAssetContribution c,
        byte[] bytes,
        string collName,
        Func<string, HavokBinaryReader.ParsedSklbData?> resolveSklb,
        List<PenumbraAnimDiagnosticItem> items,
        bool emitCleanInfo)
    {
        var pap = HavokBinaryReader.ParsePap(bytes, decodeAnimations: false);
        if (pap is null)
        {
            items.Add(new PenumbraAnimDiagnosticItem(
                DiagnosticSeverity.Error,
                "Invalid PAP",
                c.ModName,
                c.ModDirectory,
                c.Priority,
                collName,
                c.GamePath,
                "Unreadable PAP packfile",
                $"'{c.TargetPath}' could not be parsed as a valid FFXIV .pap animation pack.",
                "Disable or replace this animation mod."));
            return;
        }

        if (pap.HavokPointerSize != 8)
        {
            items.Add(new PenumbraAnimDiagnosticItem(
                DiagnosticSeverity.Error,
                "Legacy 32-Bit PAP",
                c.ModName,
                c.ModDirectory,
                c.Priority,
                collName,
                c.GamePath,
                $"32-bit Havok PAP packfile (pointer size {pap.HavokPointerSize}B) — CRASH RISK",
                $"'{c.TargetPath}' uses legacy {pap.HavokPointerSize * 8}-bit Havok encoding instead of Dawntrail 64-bit Havok.",
                "Disable or re-pack this animation mod for Dawntrail."));
        }

        foreach (var err in pap.ParseErrors)
        {
            items.Add(new PenumbraAnimDiagnosticItem(
                DiagnosticSeverity.Error,
                "Corrupt PAP",
                c.ModName,
                c.ModDirectory,
                c.Priority,
                collName,
                c.GamePath,
                "PAP header or Havok packfile error",
                $"{err} (Mod: '{c.ModName}').",
                "Check or disable this animation mod in Penumbra."));
        }

        var firstOrigSkel = pap.Animations
            .Select(a => a.OriginalSkeletonName)
            .FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));
        var expectedSklbPath = InferSklbPathFromGamePath(c.GamePath)
                               ?? InferSklbPathFromPapHeader(pap.PapModelType, pap.PapModelId)
                               ?? InferSklbPathFromOriginalSkeletonName(firstOrigSkel);
        var effectivePathForCompare = expectedSklbPath ?? "chara/human/c0201/skeleton/base/b0001/skl_c0201b0001.sklb";
        var targetSklb = resolveSklb(effectivePathForCompare);

        HavokBinaryReader.ParsedSklbData? vanillaSklb = null;
        try
        {
            var vf = _dataManager.GetFile(effectivePathForCompare);
            if (vf is not null && vf.Data.Length > 0)
                vanillaSklb = HavokBinaryReader.ParseSklb(vf.Data);
        }
        catch
        {
            // Ignore missing vanilla file
        }

        var pathCodeMatch = CodeFromPathRegex.Match(c.GamePath);
        var pathRaceCode = pathCodeMatch.Success ? pathCodeMatch.Groups[2].Value.ToLowerInvariant() : string.Empty;

        var embeddedOobCount = 0;
        var embeddedOobDetail = string.Empty;
        var oobCount = 0;
        var oobDetail = string.Empty;
        var vanillaExceedCount = 0;
        var vanillaExceedDetail = string.Empty;
        var mismatchCount = 0;
        var mismatchDetail = string.Empty;
        var hasEmbeddedSkel = pap.EmbeddedSkeletons.Count > 0 && pap.EmbeddedSkeletons[0].BoneNames.Length > 0;
        var embeddedCount = hasEmbeddedSkel ? pap.EmbeddedSkeletons[0].BoneNames.Length : 0;

        foreach (var anim in pap.Animations)
        {
            if (hasEmbeddedSkel && anim.MaxBoneIndex >= embeddedCount)
            {
                embeddedOobCount++;
                if (string.IsNullOrEmpty(embeddedOobDetail))
                {
                    embeddedOobDetail =
                        $"Animation '{anim.Name}' references bone #{anim.MaxBoneIndex}, exceeding its own embedded mapper skeleton ({embeddedCount} bones).";
                }
            }

            if (targetSklb is not null && anim.MaxBoneIndex >= targetSklb.BoneNames.Length)
            {
                oobCount++;
                if (string.IsNullOrEmpty(oobDetail))
                {
                    oobDetail =
                        $"Animation '{anim.Name}' indexes bone #{anim.MaxBoneIndex} while active skeleton " +
                        $"'{effectivePathForCompare}' in '{collName}' only has {targetSklb.BoneNames.Length} bones " +
                        $"(Origin='{anim.OriginalSkeletonName}', EmbeddedSkel={(hasEmbeddedSkel ? $"{embeddedCount} bones" : "None")}).";
                }
            }
            else if (vanillaSklb is not null && anim.MaxBoneIndex >= vanillaSklb.BoneNames.Length)
            {
                vanillaExceedCount++;
                if (string.IsNullOrEmpty(vanillaExceedDetail))
                {
                    vanillaExceedDetail =
                        $"Animation '{anim.Name}' indexes custom bone #{anim.MaxBoneIndex} (vanilla '{effectivePathForCompare}' only has {vanillaSklb.BoneNames.Length} bones; active collection has {targetSklb?.BoneNames.Length ?? 0}). " +
                        "Switching to a collection, race, or Glamourer design without that expanded custom skeleton will crash when this animation plays.";
                }
            }

            var declaredRaceCode = string.Empty;
            if (!string.IsNullOrEmpty(anim.OriginalSkeletonName))
            {
                var origCodeMatch = SklbFileCodeRegex.Match(anim.OriginalSkeletonName);
                if (origCodeMatch.Success)
                    declaredRaceCode = origCodeMatch.Groups[1].Value.ToLowerInvariant();
            }
            if (string.IsNullOrEmpty(declaredRaceCode) && pap.PapModelId > 0)
            {
                declaredRaceCode = pap.PapModelType switch
                {
                    0 => $"c{pap.PapModelId:D4}",
                    1 => $"m{pap.PapModelId:D4}",
                    2 => $"d{pap.PapModelId:D4}",
                    _ => string.Empty,
                };
            }

            if (!string.IsNullOrEmpty(pathRaceCode) &&
                !string.IsNullOrEmpty(declaredRaceCode) &&
                !string.Equals(declaredRaceCode, pathRaceCode, StringComparison.OrdinalIgnoreCase))
            {
                mismatchCount++;
                if (string.IsNullOrEmpty(mismatchDetail))
                {
                    mismatchDetail =
                        $"Animation '{anim.Name}' was authored for '{declaredRaceCode}' (Origin='{anim.OriginalSkeletonName}') " +
                        $"but is placed at '{c.GamePath}' ({pathRaceCode})" +
                        (hasEmbeddedSkel
                            ? " (has embedded Havok mapper skeleton)."
                            : " without an embedded mapper skeleton — bone indices will map to wrong bones or crash!");
                }
            }
        }

        if (embeddedOobCount > 0)
        {
            items.Add(new PenumbraAnimDiagnosticItem(
                DiagnosticSeverity.Error,
                "Embedded Skeleton OOB",
                c.ModName,
                c.ModDirectory,
                c.Priority,
                collName,
                c.GamePath,
                $"PAP track exceeds embedded mapper skeleton ({embeddedOobCount} anims) — CRASH RISK",
                embeddedOobDetail,
                "Disable or re-export this .pap mod; its internal track-to-bone mapping is corrupted."));
        }

        if (oobCount > 0)
        {
            items.Add(new PenumbraAnimDiagnosticItem(
                DiagnosticSeverity.Error,
                "Bone Index Out-of-Bounds",
                c.ModName,
                c.ModDirectory,
                c.Priority,
                collName,
                c.GamePath,
                $"Custom animation exceeds skeleton bone count ({oobCount} anims) — CRASH RISK",
                oobDetail,
                "Enable the matching IVCS/custom skeleton mod in this collection, or keep BoneForge running so its Havok bounds sanitizer clamps/remaps tracks before playback."));
        }
        else if (vanillaExceedCount > 0)
        {
            items.Add(new PenumbraAnimDiagnosticItem(
                DiagnosticSeverity.Warning,
                "Extended Skeleton Dependency",
                c.ModName,
                c.ModDirectory,
                c.Priority,
                collName,
                c.GamePath,
                $"Requires expanded custom skeleton ({vanillaExceedCount} anims exceed vanilla bones)",
                vanillaExceedDetail,
                "Keep the matching custom skeleton mod enabled (and avoid switching to a collection/race without it while playing this animation), or keep BoneForge running."));
        }

        if (mismatchCount > 0)
        {
            var sev = hasEmbeddedSkel ? DiagnosticSeverity.Warning : DiagnosticSeverity.Error;
            items.Add(new PenumbraAnimDiagnosticItem(
                sev,
                "Race / Skeleton Mismatch",
                c.ModName,
                c.ModDirectory,
                c.Priority,
                collName,
                c.GamePath,
                hasEmbeddedSkel
                    ? $"Cross-race PAP ({mismatchCount} anims rely on Havok retargeting)"
                    : $"Unmapped cross-race PAP ({mismatchCount} anims lack mapper skeleton!)",
                mismatchDetail,
                hasEmbeddedSkel
                    ? "Havok will retarget via embedded skeleton, though posture/proportion skew can still occur across skeletons."
                    : "Do not swap .pap files across races/Demi-Humans without an embedded hkaSkeleton; this causes severe skew or crashes."));
        }

        if (emitCleanInfo &&
            pap.HavokPointerSize == 8 &&
            pap.ParseErrors.Count == 0 &&
            embeddedOobCount == 0 &&
            oobCount == 0 &&
            vanillaExceedCount == 0 &&
            mismatchCount == 0)
        {
            var maxBoneIdx = pap.Animations.Count > 0 ? pap.Animations.Max(a => a.MaxBoneIndex) : -1;
            var tgtCountText = targetSklb is not null ? $" / {targetSklb.BoneNames.Length} target bones" : string.Empty;
            items.Add(new PenumbraAnimDiagnosticItem(
                DiagnosticSeverity.Info,
                "PAP Animation Mod",
                c.ModName,
                c.ModDirectory,
                c.Priority,
                collName,
                c.GamePath,
                $"Modifies {pap.Animations.Count} animations (max bone #{maxBoneIdx}{tgtCountText})",
                $"Mod '{c.ModName}' overrides '{c.GamePath}' ({c.SourceLabel}).",
                "Track indices are within target skeleton bounds."));
        }
    }

    private void AnalyzeFileSwap(
        ModAssetContribution c,
        string collName,
        Func<string, HavokBinaryReader.ParsedSklbData?> resolveSklb,
        List<PenumbraAnimDiagnosticItem> items)
    {
        var ext = Path.GetExtension(c.GamePath).ToLowerInvariant();
        var srcMatch = CodeFromPathRegex.Match(c.GamePath);
        var dstMatch = CodeFromPathRegex.Match(c.TargetPath);

        if (srcMatch.Success && dstMatch.Success)
        {
            var srcFolder = srcMatch.Groups[1].Value.ToLowerInvariant();
            var srcCode = srcMatch.Groups[2].Value.ToLowerInvariant();
            var dstFolder = dstMatch.Groups[1].Value.ToLowerInvariant();
            var dstCode = dstMatch.Groups[2].Value.ToLowerInvariant();

            if (!string.Equals(srcFolder, dstFolder, StringComparison.OrdinalIgnoreCase) && !c.IsTempBoneForgeOverride)
            {
                items.Add(new PenumbraAnimDiagnosticItem(
                    DiagnosticSeverity.Error,
                    "Cross-Category FileSwap",
                    c.ModName,
                    c.ModDirectory,
                    c.Priority,
                    collName,
                    c.GamePath,
                    $"Swaps {srcFolder} ({srcCode}) {ext} -> {dstFolder} ({dstCode})",
                    $"Swapping animation/skeleton paths across {srcFolder} and {dstFolder} causes mismatched bone indices and crashes on custom animations.",
                    "Remove this cross-category FileSwap or let BoneForge handle Demi-Human -> Human conversion safely."));
                return;
            }

            if (ext == ".sklb")
            {
                var srcSkel = resolveSklb(c.GamePath);
                var dstSkel = resolveSklb(c.TargetPath);
                if (srcSkel is not null && dstSkel is not null && dstSkel.BoneNames.Length < srcSkel.BoneNames.Length)
                {
                    items.Add(new PenumbraAnimDiagnosticItem(
                        DiagnosticSeverity.Error,
                        "Skeleton FileSwap Shrink",
                        c.ModName,
                        c.ModDirectory,
                        c.Priority,
                        collName,
                        c.GamePath,
                        $"Skeleton swap reduces bone count ({srcSkel.BoneNames.Length} -> {dstSkel.BoneNames.Length})",
                        $"Replacing '{c.GamePath}' ({srcSkel.BoneNames.Length} bones) with '{c.TargetPath}' ({dstSkel.BoneNames.Length} bones) will crash animations indexing bones >= {dstSkel.BoneNames.Length}.",
                        "Choose a target skeleton with >= bone count."));
                    return;
                }
            }

            if (!string.Equals(srcCode, dstCode, StringComparison.OrdinalIgnoreCase) && !c.IsTempBoneForgeOverride)
            {
                items.Add(new PenumbraAnimDiagnosticItem(
                    DiagnosticSeverity.Warning,
                    "Cross-Race Animation Swap",
                    c.ModName,
                    c.ModDirectory,
                    c.Priority,
                    collName,
                    c.GamePath,
                    $"Redirects {srcCode} {ext} -> {dstCode}",
                    $"FileSwap from '{c.GamePath}' to '{c.TargetPath}' in '{c.ModName}' can skew proportions or facial expressions when bones differ.",
                    "Confirm animation/skeleton compatibility across races."));
                return;
            }
        }

        if (!c.IsTempBoneForgeOverride)
        {
            items.Add(new PenumbraAnimDiagnosticItem(
                DiagnosticSeverity.Info,
                "Animation FileSwap",
                c.ModName,
                c.ModDirectory,
                c.Priority,
                collName,
                c.GamePath,
                $"Redirects {Path.GetFileName(c.GamePath)} -> {c.TargetPath}",
                $"FileSwap defined in '{c.ModName}' ({c.SourceLabel}).",
                "Monitor if animations appear offset."));
        }
    }

    private static string? ValidateAuxiliaryAnimAsset(string ext, byte[] bytes)
    {
        if (bytes.Length < 16)
            return $"File is only {bytes.Length} bytes long (expected valid {ext} header).";

        if (ext == ".tmb")
        {
            if (bytes[0] != (byte)'T' || bytes[1] != (byte)'M' || bytes[2] != (byte)'L' || bytes[3] != (byte)'B')
                return "Missing 'TMLB' magic signature in timeline (.tmb) file.";
        }
        else if (ext == ".phyb")
        {
            var hasHavokMagic = false;
            var scanEnd = Math.Min(bytes.Length - 4, 256);
            for (var i = 0; i <= scanEnd; i++)
            {
                if (bytes[i] == 0x57 && bytes[i + 1] == 0xE0 && bytes[i + 2] == 0xE0 && bytes[i + 3] == 0x57)
                {
                    hasHavokMagic = true;
                    break;
                }
            }
            if (!hasHavokMagic)
                return "Missing Havok physics packfile signature inside .phyb file.";
        }

        return null;
    }

    private static string? InferSklbPathFromGamePath(string gamePath)
    {
        var norm = NormalizeGamePath(gamePath);
        var parts = norm.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 5 || !string.Equals(parts[0], "chara", StringComparison.OrdinalIgnoreCase))
            return null;

        var folder = parts[1].ToLowerInvariant();
        var code = parts[2].ToLowerInvariant();
        var slot = parts[4].ToLowerInvariant();

        if (folder == "human" && slot.StartsWith("f", StringComparison.Ordinal))
            return $"chara/human/{code}/skeleton/face/{slot}/skl_{code}{slot}.sklb";

        return folder switch
        {
            "human" => $"chara/human/{code}/skeleton/base/b0001/skl_{code}b0001.sklb",
            "demihuman" => $"chara/demihuman/{code}/skeleton/base/b0001/skl_{code}b0001.sklb",
            "monster" => $"chara/monster/{code}/skeleton/base/b0001/skl_{code}b0001.sklb",
            _ => null,
        };
    }

    private static string? InferSklbPathFromPapHeader(byte modelType, short modelId)
    {
        if (modelId <= 0)
            return null;

        return modelType switch
        {
            0 => $"chara/human/c{modelId:D4}/skeleton/base/b0001/skl_c{modelId:D4}b0001.sklb",
            1 => $"chara/monster/m{modelId:D4}/skeleton/base/b0001/skl_m{modelId:D4}b0001.sklb",
            2 => $"chara/demihuman/d{modelId:D4}/skeleton/base/b0001/skl_d{modelId:D4}b0001.sklb",
            _ => null,
        };
    }

    private static string? InferSklbPathFromOriginalSkeletonName(string? skelName)
    {
        if (string.IsNullOrWhiteSpace(skelName))
            return null;

        var m = SklbFileCodeRegex.Match(skelName);
        if (!m.Success)
            return null;

        var rootCode = m.Groups[1].Value.ToLowerInvariant();
        var subCode = m.Groups[2].Value.ToLowerInvariant();
        var folder = rootCode[0] switch
        {
            'c' => "human",
            'd' => "demihuman",
            'm' => "monster",
            _ => null,
        };
        if (folder is null)
            return null;

        var category = subCode[0] switch
        {
            'f' => "face",
            'h' => "hair",
            't' => "tail",
            _ => "base",
        };
        return $"chara/{folder}/{rootCode}/skeleton/{category}/{subCode}/skl_{rootCode}{subCode}.sklb";
    }

    private Dictionary<Guid, CollectionDef> LoadCollections(string penDir)
    {
        var map = new Dictionary<Guid, CollectionDef>();
        var collsDir = Path.Combine(penDir, "collections");
        if (!Directory.Exists(collsDir))
            return map;

        foreach (var file in Directory.EnumerateFiles(collsDir, "*.json", SearchOption.TopDirectoryOnly))
        {
            try
            {
                var obj = JObject.Parse(File.ReadAllText(file));
                var idStr = obj["Id"]?.ToString() ?? Path.GetFileNameWithoutExtension(file);
                if (!Guid.TryParse(idStr, out var id))
                    continue;

                var def = new CollectionDef
                {
                    Id = id,
                    Name = obj["Name"]?.ToString() ?? id.ToString("N")[..8],
                };

                if (obj["Inheritance"] is JArray inhArr)
                {
                    foreach (var tok in inhArr)
                    {
                        if (Guid.TryParse(tok.ToString(), out var parentId))
                            def.Inheritance.Add(parentId);
                    }
                }

                if (obj["Settings"] is JObject settingsObj)
                {
                    foreach (var prop in settingsObj.Properties())
                    {
                        if (prop.Value is not JObject modSet)
                            continue;

                        var enabled = modSet["Enabled"]?.Value<bool>() ?? false;
                        var priority = modSet["Priority"]?.Value<int>() ?? 0;
                        var groupMasks = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                        var groupNames = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

                        if (modSet["Settings"] is JObject grpObj)
                        {
                            foreach (var gProp in grpObj.Properties())
                            {
                                if (gProp.Value is JArray nameArr)
                                {
                                    groupNames[gProp.Name] = nameArr
                                        .Select(t => t.ToString())
                                        .Where(s => !string.IsNullOrEmpty(s))
                                        .ToList();
                                }
                                else if (long.TryParse(gProp.Value?.ToString(), out var mask))
                                {
                                    groupMasks[gProp.Name] = mask;
                                }
                            }
                        }

                        def.ModSettings[prop.Name] = new ResolvedModSetting
                        {
                            Enabled = enabled,
                            Priority = priority,
                            OptionNames = groupNames.Count > 0 ? groupNames : null,
                            OptionMasks = groupMasks.Count > 0 ? groupMasks : null,
                        };
                    }
                }

                map[id] = def;
            }
            catch (Exception ex)
            {
                _log.Debug($"Skipping malformed Penumbra collection '{file}': {ex.Message}");
            }
        }

        return map;
    }

    private Guid ResolveDefaultCollectionId(
        string penDir,
        string penConfigJson,
        Dictionary<Guid, CollectionDef> collections)
    {
        // Try Penumbra IPC Current (0xE2) and Default (0xE0)
        foreach (var cType in new byte[] { 0xE2, 0xE0 })
        {
            var col = _ipc.GetPenumbraCollectionByTypeViaIpc(cType);
            if (col is { Id: var id } && id != Guid.Empty)
                return id;
        }

        // Fall back to Penumbra JSON config files on disk
        var candidateFiles = new[]
        {
            Path.Combine(penDir, "active_collections.json"),
            Path.Combine(penDir, "collection_by_type.json"),
            penConfigJson,
        };

        foreach (var file in candidateFiles)
        {
            try
            {
                if (string.IsNullOrEmpty(file) || !File.Exists(file))
                    continue;
                var obj = JObject.Parse(File.ReadAllText(file));
                foreach (var key in new[] { "Current", "Default", "CurrentCollection" })
                {
                    var idStr = obj[key]?.ToString();
                    if (Guid.TryParse(idStr, out var id) && collections.ContainsKey(id))
                        return id;
                }
            }
            catch
            {
                // Try next file
            }
        }

        return collections.Keys.FirstOrDefault();
    }

    private static Dictionary<string, ResolvedModSetting> ResolveInheritedModSettingsFromDisk(
        Guid rootId,
        Dictionary<Guid, CollectionDef> collections)
    {
        var result = new Dictionary<string, ResolvedModSetting>(StringComparer.OrdinalIgnoreCase);
        var visited = new HashSet<Guid>();

        void Visit(Guid id)
        {
            if (!visited.Add(id) || !collections.TryGetValue(id, out var col))
                return;

            foreach (var modKv in col.ModSettings)
                result.TryAdd(modKv.Key, modKv.Value);

            foreach (var parentId in col.Inheritance)
                Visit(parentId);
        }

        Visit(rootId);
        return result;
    }

    private static string ReadModName(string modFolder, string fallbackDir)
    {
        try
        {
            var metaPath = Path.Combine(modFolder, "meta.json");
            if (File.Exists(metaPath))
            {
                var obj = JObject.Parse(File.ReadAllText(metaPath));
                var name = obj["Name"]?.ToString();
                if (!string.IsNullOrWhiteSpace(name))
                    return name.Trim();
            }
        }
        catch
        {
            // Fall back to folder name
        }
        return fallbackDir;
    }

    private static List<ModAssetContribution> ExtractModAnimContributions(
        string modFolder,
        string modDir,
        string modName,
        ResolvedModSetting setting)
    {
        var results = new List<ModAssetContribution>();

        void CollectFromOptionObj(JObject obj, string sourceLabel)
        {
            if (obj["Files"] is JObject filesObj)
            {
                foreach (var prop in filesObj.Properties())
                {
                    var gPath = NormalizeGamePath(prop.Name);
                    if (!IsAnimationAssetPath(gPath))
                        continue;

                    var relLocal = prop.Value?.ToString() ?? string.Empty;
                    var fullLocal = Path.IsPathRooted(relLocal)
                        ? relLocal
                        : Path.GetFullPath(Path.Combine(modFolder, relLocal));

                    results.Add(new ModAssetContribution
                    {
                        ModName = modName,
                        ModDirectory = modDir,
                        Priority = setting.Priority,
                        SourceLabel = sourceLabel,
                        GamePath = gPath,
                        TargetPath = fullLocal,
                        IsFileSwap = false,
                    });
                }
            }

            if (obj["FileSwaps"] is JObject swapsObj)
            {
                foreach (var prop in swapsObj.Properties())
                {
                    var gPath = NormalizeGamePath(prop.Name);
                    var targetGPath = NormalizeGamePath(prop.Value?.ToString() ?? string.Empty);
                    if (!IsAnimationAssetPath(gPath) && !IsAnimationAssetPath(targetGPath))
                        continue;

                    results.Add(new ModAssetContribution
                    {
                        ModName = modName,
                        ModDirectory = modDir,
                        Priority = setting.Priority,
                        SourceLabel = $"{sourceLabel} [Swap]",
                        GamePath = gPath,
                        TargetPath = targetGPath,
                        IsFileSwap = true,
                    });
                }
            }
        }

        try
        {
            var defFile = Path.Combine(modFolder, "default_mod.json");
            if (File.Exists(defFile))
                CollectFromOptionObj(JObject.Parse(File.ReadAllText(defFile)), "Default");

            foreach (var grpFile in Directory.EnumerateFiles(modFolder, "group_*.json", SearchOption.TopDirectoryOnly)
                         .OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    var grp = JObject.Parse(File.ReadAllText(grpFile));
                    var grpName = grp["Name"]?.ToString() ?? string.Empty;
                    var grpType = grp["Type"]?.ToString() ?? "Single";
                    var defaultSettings = grp["DefaultSettings"]?.Value<long>() ?? 0L;

                    if (grp["Options"] is not JArray opts || opts.Count == 0)
                        continue;

                    if (string.Equals(grpType, "Combining", StringComparison.OrdinalIgnoreCase))
                    {
                        long effectiveMask;
                        var activeLabels = new List<string>();
                        if (setting.OptionNames is not null && setting.OptionNames.TryGetValue(grpName, out var selectedNames))
                        {
                            var selectedSet = new HashSet<string>(selectedNames, StringComparer.OrdinalIgnoreCase);
                            effectiveMask = 0L;
                            for (var i = 0; i < Math.Min(opts.Count, 62); i++)
                            {
                                var optName = opts[i]?["Name"]?.ToString() ?? string.Empty;
                                if (!string.IsNullOrEmpty(optName) && selectedSet.Contains(optName))
                                {
                                    effectiveMask |= 1L << i;
                                    activeLabels.Add(optName);
                                }
                            }
                        }
                        else
                        {
                            effectiveMask = setting.OptionMasks is not null && setting.OptionMasks.TryGetValue(grpName, out var mask)
                                ? mask
                                : defaultSettings;
                            for (var i = 0; i < Math.Min(opts.Count, 62); i++)
                            {
                                if ((effectiveMask & (1L << i)) != 0)
                                    activeLabels.Add(opts[i]?["Name"]?.ToString() ?? $"Option {i}");
                            }
                        }

                        var label = activeLabels.Count > 0 ? string.Join(" + ", activeLabels) : $"Combination {effectiveMask}";
                        JObject? dataObj = null;
                        if (grp["Data"] is JArray dataArr && effectiveMask >= 0 && effectiveMask < dataArr.Count)
                            dataObj = dataArr[(int)effectiveMask] as JObject;
                        else if (grp["Data"] is JObject dataMap)
                            dataObj = dataMap[effectiveMask.ToString()] as JObject;

                        if (dataObj is not null)
                            CollectFromOptionObj(dataObj, $"{grpName}: {label}");

                        continue;
                    }

                    if (setting.OptionNames is not null && setting.OptionNames.TryGetValue(grpName, out var selectedStdNames))
                    {
                        var selectedSet = new HashSet<string>(selectedStdNames, StringComparer.OrdinalIgnoreCase);
                        for (var i = 0; i < opts.Count; i++)
                        {
                            if (opts[i] is not JObject optObj)
                                continue;
                            var optName = optObj["Name"]?.ToString() ?? string.Empty;
                            if (!selectedSet.Contains(optName))
                                continue;
                            CollectFromOptionObj(optObj, $"{grpName}: {optName}");
                        }
                        continue;
                    }

                    var stdMask = setting.OptionMasks is not null && setting.OptionMasks.TryGetValue(grpName, out var sMask)
                        ? sMask
                        : defaultSettings;

                    if (string.Equals(grpType, "Multi", StringComparison.OrdinalIgnoreCase))
                    {
                        for (var i = 0; i < Math.Min(opts.Count, 62); i++)
                        {
                            if ((stdMask & (1L << i)) == 0)
                                continue;
                            if (opts[i] is JObject optObj)
                            {
                                var optName = optObj["Name"]?.ToString() ?? $"Option {i}";
                                CollectFromOptionObj(optObj, $"{grpName}: {optName}");
                            }
                        }
                    }
                    else
                    {
                        var idx = (int)stdMask;
                        if (idx >= 0 && idx < opts.Count && opts[idx] is JObject optObj)
                        {
                            var optName = optObj["Name"]?.ToString() ?? $"Option {idx}";
                            CollectFromOptionObj(optObj, $"{grpName}: {optName}");
                        }
                    }
                }
                catch
                {
                    // Skip unreadable option group
                }
            }
        }
        catch
        {
            // Ignore malformed mod files
        }

        return results;
    }

    private static bool IsAnimationAssetPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        foreach (var ext in AnimationExtensions)
        {
            if (path.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static string NormalizeGamePath(string path) =>
        path.Trim().Replace('\\', '/').TrimStart('/');
}
