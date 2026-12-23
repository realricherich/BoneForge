using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;
using BoneForge.Externals;
using BoneForge.Models;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;
using FFXIVClientStructs.Interop;
using Lumina.Data;
using Lumina.Data.Files;
using Lumina.Excel.Sheets;
using Lumina.Models.Materials;
using Lumina.Models.Models;
using BcDecoder = BCnEncoder.Decoder.BcDecoder;
using CompressionFormat = BCnEncoder.Shared.CompressionFormat;
using Newtonsoft.Json.Linq;

namespace BoneForge.GameData;

public sealed unsafe partial class GameModelAssetLoader
{
    public sealed record GameNpcMatch(
        uint RowId,
        string Name,
        uint ModelCharaId,
        string AssetCode,
        IReadOnlyList<uint>? MergedEnpcRowIds = null,
        IReadOnlyList<uint>? MergedModelCharaIds = null);

    public sealed record DemiHumanScanResult(List<DemihumanEntry> Entries, int IgnoredHumanBodyCount);

    private sealed class MergedDemiAccumulator(DemihumanEntry seed, bool isCurated)
    {
        public DemihumanEntry Entry = seed;
        public readonly bool IsCurated = isCurated;
        public readonly List<uint> RowIds = seed.EnpcRowId > 0 ? [seed.EnpcRowId] : [];
        public readonly List<uint> ModelCharaIds = seed.ModelCharaId > 0 ? [seed.ModelCharaId] : [];
        public readonly List<string> Codes = [.. seed.AssetCode.Split('/', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)];

        public void Merge(uint rowId, uint mcId, string dCode, string bCode, DemihumanEntry? preferredCurated = null)
        {
            if (preferredCurated is not null && !IsCurated)
                Entry = preferredCurated;
            if (rowId > 0 && !RowIds.Contains(rowId))
                RowIds.Add(rowId);
            if (mcId > 0 && !ModelCharaIds.Contains(mcId))
                ModelCharaIds.Add(mcId);
            if (!Codes.Contains(dCode, StringComparer.OrdinalIgnoreCase))
                Codes.Add(dCode);
            if (!Codes.Contains(bCode, StringComparer.OrdinalIgnoreCase))
                Codes.Add(bCode);
        }

        public DemihumanEntry Build()
        {
            var primaryRow = Entry.EnpcRowId > 0 ? Entry.EnpcRowId : RowIds.FirstOrDefault();
            var mergedAssetCode = Codes.Count > 0 ? string.Join(" / ", Codes.Take(4)) : Entry.AssetCode;
            return Entry with
            {
                EnpcRowId = primaryRow,
                AssetCode = mergedAssetCode,
                MergedEnpcRowIds = RowIds.Count > 0 ? RowIds.ToArray() : null,
                MergedModelCharaIds = ModelCharaIds.Count > 0 ? ModelCharaIds.ToArray() : null,
            };
        }
    }

    /// <summary>
    /// Clears and rebuilds the NPC + Demi-Human database directly from FFXIV Excel sheets
    /// (ENpcResident + ENpcBase + ModelChara) using cached sqpack FileExists lookups ONLY,
    /// populating Demi-Humans AND Normal Story/World NPCs across every expansion, while merging same-named models.
    /// </summary>
    public DemiHumanScanResult ScanDemiHumanDatabase()
    {
        var results = new List<DemihumanEntry>();
        var ignoredHumanCount = 0;

        try
        {
            var curatedByMcId = new Dictionary<uint, DemihumanEntry>();
            var curatedByCleanName = new Dictionary<string, DemihumanEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in DemihumanCatalog.Entries)
            {
                curatedByMcId.TryAdd(c.ModelCharaId, c);
                curatedByCleanName.TryAdd(CleanNpcSearchName(c.Name), c);
            }

            var normalByCleanName = new Dictionary<string, DemihumanEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var n in DemihumanCatalog.NormalNpcs)
            {
                var nEntry = new DemihumanEntry(
                    n.Id,
                    n.Name,
                    "Normal NPC",
                    n.AssetCode,
                    n.ModelCharaId,
                    n.HumanBaseCode,
                    $"chara/human/{n.HumanBaseCode}/skeleton/base/b0001/skl_{n.HumanBaseCode}b0001.sklb",
                    n.Notes,
                    ["n_root", "n_hara", "j_kosi", "j_sebo_a", "j_sebo_b", "j_sebo_c", "j_kubi", "j_kao", "j_mune_l", "j_mune_r", "j_siri_l", "j_siri_r"],
                    DemihumanCatalog.CreateDefaultHumanConversionRules(n.Name),
                    n.EnpcRowId,
                    null,
                    null,
                    n.Expansion);
                normalByCleanName.TryAdd(CleanNpcSearchName(n.Name), nEntry);
            }

            var mergedByName = new Dictionary<string, MergedDemiAccumulator>(StringComparer.OrdinalIgnoreCase);
            var sharedDefaultBones = new[] { "n_root", "n_hara", "j_kosi", "j_sebo_a", "j_sebo_b", "j_sebo_c", "j_kubi", "j_kao" };

            // Pre-seed curated Demi-Humans & Story NPCs so alternate ENpc rows merge cleanly into them
            foreach (var c in DemihumanCatalog.Entries)
            {
                if (DemihumanCatalog.IsHumanBodyExcludedName(c.Name))
                    continue;
                var normKey = CleanNpcSearchName(c.Name);
                mergedByName.TryAdd(normKey, new MergedDemiAccumulator(c, isCurated: true));
            }

            foreach (var kv in normalByCleanName)
                mergedByName.TryAdd(kv.Key, new MergedDemiAccumulator(kv.Value, isCurated: true));

            var resSheet = dataManager.GetExcelSheet<ENpcResident>();
            var baseSheet = dataManager.GetExcelSheet<ENpcBase>();
            var addedNormalSheetCount = 0;

            if (resSheet is not null && baseSheet is not null)
            {
                foreach (var res in resSheet)
                {
                    var name = res.Singular.ExtractText();
                    if (string.IsNullOrWhiteSpace(name))
                        continue;

                    if (!baseSheet.TryGetRow(res.RowId, out var enpc))
                        continue;

                    var trimmedName = name.Trim();
                    var normName = CleanNpcSearchName(trimmedName);
                    var exp = DemihumanCatalog.InferExpansionFromEnpcRowId(res.RowId);

                    // 1. Handle Normal Human NPCs (Race > 0 or ModelChara.Type == 1)
                    var mcOpt = enpc.ModelChara.RowId > 0 ? enpc.ModelChara.ValueNullable : null;
                    var isHumanNpc = enpc.Race.RowId > 0 || (mcOpt is { Type: 1, Model: > 0 });
                    if (isHumanNpc)
                    {
                        var humanCode = enpc.Race.RowId > 0
                            ? ResolveHumanRaceCode(enpc.Race.RowId, enpc.Gender, enpc.Tribe.RowId, enpc.BodyType)
                            : $"c{mcOpt!.Value.Model:D4}";
                        var mcModelId = mcOpt?.Model ?? 0u;

                        if (normalByCleanName.TryGetValue(normName, out var curatedHuman))
                        {
                            if (!mergedByName.TryGetValue(normName, out var accH))
                            {
                                accH = new MergedDemiAccumulator(curatedHuman, isCurated: true);
                                mergedByName[normName] = accH;
                            }
                            accH.Merge(res.RowId, mcModelId, humanCode, "b0001", curatedHuman);
                            continue;
                        }

                        if (mergedByName.TryGetValue(normName, out var existingHumanAcc))
                        {
                            existingHumanAcc.Merge(res.RowId, mcModelId, humanCode, "b0001");
                            continue;
                        }

                        if (addedNormalSheetCount < 240 && trimmedName.Length >= 3 && !trimmedName.Contains("??", StringComparison.Ordinal))
                        {
                            addedNormalSheetCount++;
                            var nEntry = new DemihumanEntry(
                                $"db_npc_{res.RowId}",
                                trimmedName,
                                "Normal NPC",
                                humanCode,
                                mcModelId,
                                humanCode,
                                $"chara/human/{humanCode}/skeleton/base/b0001/skl_{humanCode}b0001.sklb",
                                $"ENpcResident #{res.RowId} ({humanCode}) story/world NPC across {exp}.",
                                sharedDefaultBones,
                                DemihumanCatalog.CreateDefaultHumanConversionRules(trimmedName),
                                res.RowId,
                                null,
                                null,
                                exp);
                            mergedByName[normName] = new MergedDemiAccumulator(nEntry, isCurated: false);
                        }
                        ignoredHumanCount++;
                        continue;
                    }

                    // 2. Skip Demi-Human body exclusion names ONLY when processing Type-2 Demi-Human body conversion
                    if (DemihumanCatalog.IsHumanBodyExcludedName(name))
                    {
                        ignoredHumanCount++;
                        continue;
                    }

                    if (mcOpt is not { } mc || mc.Type != 2 || mc.Model == 0)
                        continue;

                    var dCode = $"d{mc.Model:D4}";
                    var bCode = mc.Base > 0 ? $"b{mc.Base:D4}" : "b0001";

                    curatedByMcId.TryGetValue(mc.Model, out var curatedById);
                    curatedByCleanName.TryGetValue(normName, out var curatedByNm);
                    var matchedCurated = curatedById ?? curatedByNm;

                    if (matchedCurated is not null)
                    {
                        var key = CleanNpcSearchName(matchedCurated.Name);
                        if (!mergedByName.TryGetValue(key, out var acc))
                        {
                            acc = new MergedDemiAccumulator(matchedCurated with { EnpcRowId = res.RowId }, isCurated: true);
                            mergedByName[key] = acc;
                        }
                        acc.Merge(res.RowId, mc.Model, dCode, bCode, matchedCurated);
                        continue;
                    }

                    if (!IsConvertibleDemiHumanFast(dCode, bCode, enpc.Gender, enpc.BodyType, out var inferredHumanBase))
                    {
                        ignoredHumanCount++;
                        continue;
                    }

                    if (mergedByName.TryGetValue(normName, out var existingAcc))
                    {
                        existingAcc.Merge(res.RowId, mc.Model, dCode, bCode);
                        continue;
                    }

                    var assetCode = $"{dCode} / {bCode}";
                    var cleanId = $"db_enpc_{res.RowId}_d{mc.Model}";
                    var skelPath = $"chara/demihuman/{dCode}/skeleton/base/{bCode}/skl_{dCode}{bCode}.sklb";
                    var entry = new DemihumanEntry(
                        cleanId,
                        trimmedName,
                        inferredHumanBase.Contains("Child", StringComparison.OrdinalIgnoreCase)
                            ? "Demi-Human (Child -> Human)"
                            : "Demi-Human (Adult -> Human)",
                        assetCode,
                        mc.Model,
                        inferredHumanBase,
                        skelPath,
                        $"ENpcResident #{res.RowId} ({assetCode}) converted to cohesive {inferredHumanBase} proportions.",
                        sharedDefaultBones,
                        DemihumanCatalog.CreateDefaultHumanConversionRules(trimmedName),
                        res.RowId,
                        null,
                        null,
                        exp);
                    mergedByName[normName] = new MergedDemiAccumulator(entry, isCurated: false);
                }
            }

            results.AddRange(mergedByName.Values.Select(v => v.Build()));
        }
        catch (Exception ex)
        {
            log.Warning($"ScanDemiHumanDatabase failed: {ex.Message}");
            if (results.Count == 0)
                results.AddRange(DemihumanCatalog.Entries);
        }

        var curatedOrder = DemihumanCatalog.Entries
            .Select((e, idx) => (e.Id, Order: idx))
            .Concat(DemihumanCatalog.NormalNpcs.Select((n, idx) => (n.Id, Order: 100 + idx)))
            .ToDictionary(x => x.Id, x => x.Order, StringComparer.OrdinalIgnoreCase);

        results = results
            .OrderBy(e => curatedOrder.TryGetValue(e.Id, out _) ? 0 : 1)
            .ThenBy(e => curatedOrder.TryGetValue(e.Id, out var ord) ? ord : int.MaxValue)
            .ThenBy(e => e.Category == "Normal NPC" ? 1 : 0)
            .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new DemiHumanScanResult(results, ignoredHumanCount);
    }

    private bool IsConvertibleDemiHumanFast(
        string dCode,
        string bCode,
        byte gender,
        byte bodyType,
        out string inferredHumanBase)
    {
        var female = gender == 1;
        var isChild = bodyType == 4;
        inferredHumanBase = isChild
            ? (female ? "c0204 (Midlander Child Female)" : "c0104 (Midlander Child Male)")
            : (female ? "c0201 (Midlander Adult Female)" : "c0101 (Midlander Adult Male)");

        var key = $"{dCode}|{bCode}";
        if (_demiExistCache.TryGetValue(key, out var exists))
            return exists;

        try
        {
            exists = dataManager.FileExists($"chara/demihuman/{dCode}/skeleton/base/{bCode}/skl_{dCode}{bCode}.sklb") ||
                     dataManager.FileExists($"chara/demihuman/{dCode}/skeleton/base/b0001/skl_{dCode}b0001.sklb") ||
                     dataManager.FileExists($"chara/demihuman/{dCode}/obj/equipment/e0001/model/{dCode}e0001_top.mdl") ||
                     dataManager.FileExists($"chara/demihuman/{dCode}/obj/body/{bCode}/model/{dCode}{bCode}.mdl") ||
                     dataManager.FileExists($"chara/demihuman/{dCode}/obj/face/f0001/model/{dCode}f0001_fac.mdl");
        }
        catch
        {
            exists = false;
        }

        _demiExistCache[key] = exists;
        return exists;
    }

    public List<GameNpcMatch> SearchGameNpcs(string query, int maxResults = 40, bool demiHumansOnly = false)
    {
        var matches = new List<GameNpcMatch>();
        if (string.IsNullOrWhiteSpace(query) || query.Trim().Length < 2)
            return matches;

        try
        {
            var q = query.Trim();
            var resSheet = dataManager.GetExcelSheet<ENpcResident>();
            var baseSheet = dataManager.GetExcelSheet<ENpcBase>();
            if (resSheet is null || baseSheet is null)
                return matches;

            var byName = new Dictionary<string, (uint FirstRow, string Name, List<uint> RowIds, List<uint> McIds, List<string> Codes)>(StringComparer.OrdinalIgnoreCase);
            foreach (var res in resSheet)
            {
                var name = res.Singular.ExtractText();
                if (string.IsNullOrWhiteSpace(name) || !name.Contains(q, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (demiHumansOnly && DemihumanCatalog.IsHumanBodyExcludedName(name))
                    continue;
                if (!baseSheet.TryGetRow(res.RowId, out var enpc))
                    continue;
                if (enpc.ModelChara.RowId == 0 && enpc.Race.RowId == 0 && enpc.ModelBody == 0)
                    continue;

                if (demiHumansOnly)
                {
                    if (enpc.Race.RowId > 0)
                        continue;
                    if (enpc.ModelChara.ValueNullable is not { } dmc || dmc.Type != 2 || dmc.Model == 0)
                        continue;

                    var isCurated = DemihumanCatalog.Entries.Any(e => e.ModelCharaId == dmc.Model);
                    if (!isCurated)
                    {
                        var dStr = $"d{dmc.Model:D4}";
                        var bStr = dmc.Base > 0 ? $"b{dmc.Base:D4}" : "b0001";
                        if (!IsConvertibleDemiHumanFast(dStr, bStr, enpc.Gender, enpc.BodyType, out _))
                            continue;
                    }
                }

                var mcId = enpc.ModelChara.ValueNullable is { } mc && mc.Model > 0 ? mc.Model : enpc.ModelChara.RowId;
                var code = enpc.ModelChara.ValueNullable is { } mc2 && mc2.Model > 0
                    ? mc2.Type switch
                    {
                        2 => $"d{mc2.Model:D4}",
                        3 => $"m{mc2.Model:D4}",
                        1 => $"c{mc2.Model:D4}",
                        _ => $"mc{enpc.ModelChara.RowId}",
                    }
                    : ResolveHumanRaceCode(enpc.Race.RowId, enpc.Gender, enpc.Tribe.RowId, enpc.BodyType);

                var normName = CleanNpcSearchName(name);
                if (!byName.TryGetValue(normName, out var bucket))
                {
                    if (byName.Count >= maxResults)
                        continue;
                    bucket = (res.RowId, name.Trim(), [], [], []);
                    byName[normName] = bucket;
                }

                if (!bucket.RowIds.Contains(res.RowId)) bucket.RowIds.Add(res.RowId);
                if (mcId > 0 && !bucket.McIds.Contains(mcId)) bucket.McIds.Add(mcId);
                if (!bucket.Codes.Contains(code, StringComparer.OrdinalIgnoreCase)) bucket.Codes.Add(code);
            }

            foreach (var b in byName.Values)
            {
                var joinedCode = string.Join(" / ", b.Codes.Take(3));
                matches.Add(new GameNpcMatch(
                    b.FirstRow,
                    b.Name,
                    b.McIds.FirstOrDefault(),
                    joinedCode,
                    b.RowIds.Count > 1 ? b.RowIds : null,
                    b.McIds.Count > 1 ? b.McIds : null));
            }
        }
        catch (Exception ex)
        {
            log.Debug($"SearchGameNpcs failed: {ex.Message}");
        }

        return matches;
    }

    private sealed record CandidateMdl(string MdlPath, ClothSlotKind Slot, int VariantId = 1, string? LabelOverride = null);

    private bool TryResolveActivePayloadPath(string gamePathOrName, out string diskPath)
    {
        diskPath = string.Empty;
        var map = _activeOverridePayload?.ExtractedFilePathsByGamePath;
        if (map is null || map.Count == 0 || string.IsNullOrWhiteSpace(gamePathOrName))
            return false;

        var norm = NormalizeAssetPath(gamePathOrName);
        if (map.TryGetValue(norm, out var exact) && File.Exists(exact))
        {
            diskPath = exact;
            return true;
        }

        var fileName = Path.GetFileName(norm).ToLowerInvariant();
        if (!string.IsNullOrEmpty(fileName) &&
            map.TryGetValue($"basename::{fileName}", out var byBase) &&
            File.Exists(byBase))
        {
            diskPath = byBase;
            return true;
        }

        foreach (var kv in map)
        {
            if (kv.Key.EndsWith(norm, StringComparison.OrdinalIgnoreCase) && File.Exists(kv.Value))
            {
                diskPath = kv.Value;
                return true;
            }
        }

        return false;
    }

    private bool AssetExists(string gamePath, int objectIndex = -1)
    {
        var norm = NormalizeAssetPath(gamePath);
        if (string.IsNullOrWhiteSpace(norm))
            return false;

        if (TryResolveActivePayloadPath(norm, out _))
            return true;

        var resolved = penumbraIpc.ResolvePenumbraPath(norm, objectIndex);
        if (!string.IsNullOrWhiteSpace(resolved) && Path.IsPathRooted(resolved) && File.Exists(resolved))
            return true;

        try
        {
            return dataManager.FileExists(norm);
        }
        catch
        {
            return false;
        }
    }

    private bool AddIfExists(List<CandidateMdl> list, string mdlPath, ClothSlotKind slot, int variant = 1, string? labelOverride = null)
    {
        var norm = NormalizeAssetPath(mdlPath);
        if (AssetExists(norm))
        {
            list.Add(new CandidateMdl(norm, slot, Math.Max(1, variant), labelOverride));
            return true;
        }
        return false;
    }

    private static bool HasAnyTorsoCoverage(List<SkinnedSubmesh> submeshes)
    {
        foreach (var s in submeshes)
        {
            if (s.ClothSlot is ClothSlotKind.Face or ClothSlotKind.Hair or ClothSlotKind.Head or ClothSlotKind.Accessories or ClothSlotKind.Weapon)
                continue;
            var hits = 0;
            foreach (ref readonly var v in s.Vertices.AsSpan())
            {
                if (v.Position.Y >= 0.78f && v.Position.Y <= 1.38f && MathF.Abs(v.Position.X) < 0.28f)
                {
                    if (++hits >= 16) return true;
                }
            }
        }
        return false;
    }

    private static bool HasAnyLegCoverage(List<SkinnedSubmesh> submeshes)
    {
        foreach (var s in submeshes)
        {
            if (s.ClothSlot is ClothSlotKind.Face or ClothSlotKind.Hair or ClothSlotKind.Head or ClothSlotKind.Accessories or ClothSlotKind.Weapon)
                continue;
            var hits = 0;
            foreach (ref readonly var v in s.Vertices.AsSpan())
            {
                if (v.Position.Y >= 0.14f && v.Position.Y <= 0.78f && MathF.Abs(v.Position.X) < 0.36f)
                {
                    if (++hits >= 16) return true;
                }
            }
        }
        return false;
    }

    private static bool HasAnyHandCoverage(List<SkinnedSubmesh> submeshes)
    {
        foreach (var s in submeshes)
        {
            if (s.ClothSlot is ClothSlotKind.Face or ClothSlotKind.Hair or ClothSlotKind.Head or ClothSlotKind.Accessories or ClothSlotKind.Weapon)
                continue;
            var hits = 0;
            foreach (ref readonly var v in s.Vertices.AsSpan())
            {
                if (MathF.Abs(v.Position.X) >= 0.28f && v.Position.Y >= 0.50f && v.Position.Y <= 1.35f)
                {
                    if (++hits >= 12) return true;
                }
            }
        }
        return false;
    }

    private static bool HasAnyFootCoverage(List<SkinnedSubmesh> submeshes)
    {
        foreach (var s in submeshes)
        {
            if (s.ClothSlot is ClothSlotKind.Face or ClothSlotKind.Hair or ClothSlotKind.Head or ClothSlotKind.Accessories or ClothSlotKind.Weapon)
                continue;
            var hits = 0;
            foreach (ref readonly var v in s.Vertices.AsSpan())
            {
                if (v.Position.Y < 0.18f && MathF.Abs(v.Position.X) < 0.36f)
                {
                    if (++hits >= 10) return true;
                }
            }
        }
        return false;
    }

    private void AppendFallbackBodyForHeadOnlyModel(
        List<SkinnedSubmesh> submeshes,
        HashSet<string> loadedPaths,
        string assetCodeOrHumanBase,
        Func<string, int> ensureBone)
    {
        var needTop = !HasAnyTorsoCoverage(submeshes);
        var needGlv = !HasAnyHandCoverage(submeshes);
        var needDwn = !HasAnyLegCoverage(submeshes);
        var needSho = !HasAnyFootCoverage(submeshes);
        if (!needTop && !needGlv && !needDwn && !needSho)
            return;

        var lm = MeasureSubjectLandmarks(submeshes, null);
        var raceCode = assetCodeOrHumanBase.StartsWith("c", StringComparison.OrdinalIgnoreCase) && assetCodeOrHumanBase.Length >= 5
            ? assetCodeOrHumanBase[..5].ToLowerInvariant()
            : lm.TargetNeckY < 1.15f ? "c0204" : "c0201";

        var bodyParts = new List<(string Suffix, string Label)>();
        if (needTop) bodyParts.Add(("top", "Chest & Torso [b0001_top]"));
        if (needGlv) bodyParts.Add(("glv", "Arms & Hands [b0001_glv]"));
        if (needDwn) bodyParts.Add(("dwn", "Pelvis & Legs [b0001_dwn]"));
        if (needSho) bodyParts.Add(("sho", "Feet [b0001_sho]"));

        var raceChain = GetRaceFallbackChain(raceCode, IsMaleHumanCode(raceCode) ? (byte)0 : (byte)1);
        var added = new List<SkinnedSubmesh>();
        foreach (var (suffix, label) in bodyParts)
        {
            string? resolvedPath = null;
            foreach (var rc in raceChain)
            {
                var candPath = $"chara/human/{rc}/obj/body/b0001/model/{rc}b0001_{suffix}.mdl";
                if (AssetExists(candPath))
                {
                    resolvedPath = candPath;
                    break;
                }
            }
            if (resolvedPath is null || !loadedPaths.Add(resolvedPath))
                continue;
            LoadSingleCatalogMdlInto(added, new CandidateMdl(resolvedPath, ClothSlotKind.Body, 1, label), -1, ensureBone);
        }

        if (added.Count == 0)
            return;

        var (skinR, skinG, skinB) = SampleExistingSkinToneRgb(submeshes);
        var skinTex = GenerateBodyModSkinTexture(skinR, skinG, skinB, BodyModProportionPreset.Gen3);
        RetargetSubmeshesToSubjectLandmarks(added, lm);

        foreach (var sec in added)
        {
            submeshes.Add(new SkinnedSubmesh
            {
                Name = sec.Name,
                DisplayPartTag = sec.DisplayPartTag,
                ClothSlot = sec.ClothSlot,
                MaterialName = sec.MaterialName,
                TextureSource = sec.TextureSource.StartsWith("(No ", StringComparison.OrdinalIgnoreCase)
                    ? "Human Body Skin"
                    : sec.TextureSource,
                Vertices = sec.Vertices,
                Indices = sec.Indices,
                Texture = sec.TextureSource.StartsWith("(No ", StringComparison.OrdinalIgnoreCase) ? skinTex : sec.Texture,
                DoubleSided = true,
                AlphaClip = false,
                AlphaBlend = false,
            });
        }

        // Also outfit smallclothes (e0000) on unequipped torso/hands/legs/feet slots when converting head-only Demi-Humans
        AppendHumanSmallclothesSlots(submeshes, lm, raceCode, -1, ensureBone);
    }

    private List<CandidateMdl> BuildCandidateMdlPaths(
        string displayName,
        uint modelCharaId,
        string assetCode,
        uint enpcRowId = 0,
        IReadOnlyList<uint>? mergedEnpcRowIds = null,
        IReadOnlyList<uint>? mergedModelCharaIds = null)
    {
        var result = new List<CandidateMdl>();
        var seenMdlPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void MergeMissingCandidates(IEnumerable<CandidateMdl> incoming)
        {
            foreach (var c in incoming)
            {
                if (seenMdlPaths.Add(c.MdlPath))
                    result.Add(c);
            }
        }

        try
        {
            var enpcBaseSheet = dataManager.GetExcelSheet<ENpcBase>();
            if (enpcBaseSheet is not null)
            {
                var rowIdsToCheck = new List<uint>();
                if (enpcRowId > 0) rowIdsToCheck.Add(enpcRowId);
                if (mergedEnpcRowIds is not null)
                {
                    foreach (var r in mergedEnpcRowIds)
                    {
                        if (r > 0 && !rowIdsToCheck.Contains(r))
                            rowIdsToCheck.Add(r);
                    }
                }

                foreach (var rid in rowIdsToCheck)
                {
                    if (enpcBaseSheet.TryGetRow(rid, out var directEnpc))
                    {
                        var tmp = new List<CandidateMdl>();
                        AppendFromENpcBase(directEnpc, tmp);
                        MergeMissingCandidates(tmp);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            log.Debug($"Direct/merged ENpcBase lookup failed: {ex.Message}");
        }

        if ((result.Count == 0 || !HasFullBodyOrGarmentCandidate(result)) && !string.IsNullOrWhiteSpace(displayName))
        {
            try
            {
                var enpcResSheet = dataManager.GetExcelSheet<ENpcResident>();
                var enpcBaseSheet = dataManager.GetExcelSheet<ENpcBase>();
                if (enpcResSheet is not null && enpcBaseSheet is not null)
                {
                    var cleanName = CleanNpcSearchName(displayName);
                    var enpcCandidates = new List<(bool Exact, ENpcBase Base)>();

                    foreach (var res in enpcResSheet)
                    {
                        var name = res.Singular.ExtractText();
                        if (string.IsNullOrWhiteSpace(name))
                            continue;

                        var exact = string.Equals(name, cleanName, StringComparison.OrdinalIgnoreCase);
                        if (!exact && !name.Contains(cleanName, StringComparison.OrdinalIgnoreCase))
                            continue;

                        if (!enpcBaseSheet.TryGetRow(res.RowId, out var enpc))
                            continue;

                        enpcCandidates.Add((exact, enpc));
                    }

                    // Merge missing body/garment slots across ALL matching ENpcBase rows (never let a head-only cutscene row mask the full body row!)
                    var scoredRows = new List<(int Score, List<CandidateMdl> List)>();
                    var checkedCount = 0;

                    foreach (var item in enpcCandidates.OrderByDescending(c => c.Exact))
                    {
                        if (checkedCount++ >= 32)
                            break;

                        var temp = new List<CandidateMdl>();
                        AppendFromENpcBase(item.Base, temp);
                        if (temp.Count == 0)
                            continue;

                        scoredRows.Add((ScoreCandidateSet(temp, item.Exact), temp));
                    }

                    foreach (var sr in scoredRows.OrderByDescending(x => x.Score))
                        MergeMissingCandidates(sr.List);
                }
            }
            catch (Exception ex)
            {
                log.Debug($"ENpc Excel resolution skipped for {displayName}: {ex.Message}");
            }
        }

        var mcIdsToCheck = new List<uint>();
        if (modelCharaId > 0) mcIdsToCheck.Add(modelCharaId);
        if (mergedModelCharaIds is not null)
        {
            foreach (var id in mergedModelCharaIds)
            {
                if (id > 0 && !mcIdsToCheck.Contains(id))
                    mcIdsToCheck.Add(id);
            }
        }

        if ((result.Count == 0 || !HasFullBodyOrGarmentCandidate(result)) && mcIdsToCheck.Count > 0)
        {
            try
            {
                var mcSheet = dataManager.GetExcelSheet<ModelChara>();
                if (mcSheet is not null)
                {
                    byte expectedType = assetCode.StartsWith("d", StringComparison.OrdinalIgnoreCase) ? (byte)2
                        : assetCode.StartsWith("m", StringComparison.OrdinalIgnoreCase) ? (byte)3
                        : assetCode.StartsWith("c", StringComparison.OrdinalIgnoreCase) ? (byte)1
                        : (byte)0;

                    var mcCandidates = new List<CandidateMdl>();
                    foreach (var mcId in mcIdsToCheck)
                    {
                        foreach (var mc in mcSheet)
                        {
                            if (mc.Model != mcId || mc.Type is not (1 or 2 or 3))
                                continue;
                            if (expectedType != 0 && mc.Type != expectedType)
                                continue;

                            var temp = new List<CandidateMdl>();
                            AppendFromModelChara(mc, temp);
                            if (ScoreCandidateSet(temp, true) > ScoreCandidateSet(mcCandidates, true))
                                mcCandidates = temp;
                        }

                        if (mcCandidates.Count == 0 && mcSheet.TryGetRow(mcId, out var exactRow))
                            AppendFromModelChara(exactRow, mcCandidates);

                        MergeMissingCandidates(mcCandidates);
                    }
                }
            }
            catch (Exception ex)
            {
                log.Debug($"ModelChara resolution skipped for {modelCharaId}: {ex.Message}");
            }
        }

        if (result.Count == 0 || !HasFullBodyOrGarmentCandidate(result))
        {
            var demiCodes = new List<string>();
            var equipCodes = new List<string>();
            var monsterCodes = new List<string>();
            var bodyCodes = new List<string>();
            var humanCodes = new List<string>();

            foreach (Match m in AssetTokenRegex().Matches(assetCode ?? string.Empty))
            {
                var prefix = char.ToLowerInvariant(m.Groups[1].Value[0]);
                var digits = m.Groups[2].Value;
                switch (prefix)
                {
                    case 'd': demiCodes.Add($"d{digits}"); break;
                    case 'e': equipCodes.Add($"e{digits}"); break;
                    case 'm': monsterCodes.Add($"m{digits}"); break;
                    case 'b': bodyCodes.Add($"b{digits}"); break;
                    case 'c': humanCodes.Add($"c{digits}"); break;
                }
            }

            foreach (var mcId in mcIdsToCheck)
            {
                var mToken = $"m{mcId:D4}";
                var dToken = $"d{mcId:D4}";
                if (!monsterCodes.Contains(mToken, StringComparer.OrdinalIgnoreCase))
                    monsterCodes.Add(mToken);
                if (!demiCodes.Contains(dToken, StringComparer.OrdinalIgnoreCase))
                    demiCodes.Add(dToken);
            }

            var extra = new List<CandidateMdl>();
            foreach (var d in demiCodes)
                ProbeDemiHumanPaths(d, equipCodes, bodyCodes, 1, extra);

            foreach (var mc in monsterCodes)
            {
                foreach (var b in bodyCodes.Concat(["b0001", "b0002", "b0003", "b0004", "b0005"]).Distinct(StringComparer.OrdinalIgnoreCase))
                    AddIfExists(extra, $"chara/monster/{mc}/obj/body/{b}/model/{mc}{b}.mdl", ClothSlotKind.Body);
            }

            foreach (var c in humanCodes)
            {
                AddIfExists(extra, $"chara/human/{c}/obj/face/f0001/model/{c}f0001_fac.mdl", ClothSlotKind.Face);
                AddIfExists(extra, $"chara/human/{c}/obj/hair/h0001/model/{c}h0001_hir.mdl", ClothSlotKind.Hair);
                AddIfExists(extra, $"chara/human/{c}/obj/body/b0001/model/{c}b0001_top.mdl", ClothSlotKind.Body);
                AddIfExists(extra, $"chara/human/{c}/obj/body/b0001/model/{c}b0001_glv.mdl", ClothSlotKind.Body);
                AddIfExists(extra, $"chara/human/{c}/obj/body/b0001/model/{c}b0001_dwn.mdl", ClothSlotKind.Body);
                AddIfExists(extra, $"chara/human/{c}/obj/body/b0001/model/{c}b0001_sho.mdl", ClothSlotKind.Body);
            }

            MergeMissingCandidates(extra);
        }

        return result;
    }

    private static bool HasFullBodyOrGarmentCandidate(List<CandidateMdl> list)
        => list.Any(c => c.Slot is ClothSlotKind.Body or ClothSlotKind.Top or ClothSlotKind.Bottoms);

    private static int ScoreCandidateSet(List<CandidateMdl> list, bool exactName)
    {
        if (list.Count == 0)
            return int.MinValue;
        var score = exactName ? 25 : 0;
        if (list.Any(c => c.Slot == ClothSlotKind.Body)) score += 14;
        if (list.Any(c => c.Slot == ClothSlotKind.Top)) score += 14;
        if (list.Any(c => c.Slot == ClothSlotKind.Bottoms)) score += 6;
        if (list.Any(c => c.Slot == ClothSlotKind.Gloves)) score += 4;
        if (list.Any(c => c.Slot == ClothSlotKind.Shoes)) score += 4;
        if (list.Any(c => c.Slot == ClothSlotKind.Head)) score += 3;
        if (list.Any(c => c.Slot == ClothSlotKind.Face)) score += 3;
        if (list.Any(c => c.Slot == ClothSlotKind.Hair)) score += 2;
        score += Math.Min(list.Count, 12);
        return score;
    }

    private void ProbeDemiHumanPaths(
        string d,
        IEnumerable<string> equipCodes,
        IEnumerable<string> bodyCodes,
        int variant,
        List<CandidateMdl> result)
    {
        var defaultEquips = Enumerable.Range(0, 21).Select(i => $"e{i:D4}");
        var eList = equipCodes
            .Concat(defaultEquips)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var hasMet = result.Any(r => r.Slot == ClothSlotKind.Head);
        var hasTop = result.Any(r => r.Slot == ClothSlotKind.Top);
        var hasGlv = result.Any(r => r.Slot == ClothSlotKind.Gloves);
        var hasDwn = result.Any(r => r.Slot == ClothSlotKind.Bottoms);
        var hasSho = result.Any(r => r.Slot == ClothSlotKind.Shoes);

        // Probe every equipment code individually per missing slot so finding _met (head+wings)
        // never prevents discovering _top / _glv / _dwn / _sho stored in another eXXXX slot!
        foreach (var e in eList)
        {
            if (!hasMet) hasMet |= AddIfExists(result, $"chara/demihuman/{d}/obj/equipment/{e}/model/{d}{e}_met.mdl", ClothSlotKind.Head, variant);
            if (!hasTop) hasTop |= AddIfExists(result, $"chara/demihuman/{d}/obj/equipment/{e}/model/{d}{e}_top.mdl", ClothSlotKind.Top, variant);
            if (!hasGlv) hasGlv |= AddIfExists(result, $"chara/demihuman/{d}/obj/equipment/{e}/model/{d}{e}_glv.mdl", ClothSlotKind.Gloves, variant);
            if (!hasDwn) hasDwn |= AddIfExists(result, $"chara/demihuman/{d}/obj/equipment/{e}/model/{d}{e}_dwn.mdl", ClothSlotKind.Bottoms, variant);
            if (!hasSho) hasSho |= AddIfExists(result, $"chara/demihuman/{d}/obj/equipment/{e}/model/{d}{e}_sho.mdl", ClothSlotKind.Shoes, variant);
            AddIfExists(result, $"chara/demihuman/{d}/obj/equipment/{e}/model/{d}{e}_ear.mdl", ClothSlotKind.Accessories, variant);
            AddIfExists(result, $"chara/demihuman/{d}/obj/equipment/{e}/model/{d}{e}_nek.mdl", ClothSlotKind.Accessories, variant);
            AddIfExists(result, $"chara/demihuman/{d}/obj/equipment/{e}/model/{d}{e}_wrs.mdl", ClothSlotKind.Accessories, variant);

            if (hasMet && hasTop && hasGlv && hasDwn && hasSho)
                break;
        }

        // Probe both monolithic {d}{b}.mdl and slotted {d}{b}_{top,glv,dwn,sho}.mdl body models
        foreach (var b in bodyCodes.Concat(["b0001", "b0000", "b0002", "b0003", "b0004", "b0005"]).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            AddIfExists(result, $"chara/demihuman/{d}/obj/body/{b}/model/{d}{b}.mdl", ClothSlotKind.Body, variant);
            AddIfExists(result, $"chara/demihuman/{d}/obj/body/{b}/model/{d}{b}_top.mdl", ClothSlotKind.Body, variant, "Body (Torso)");
            AddIfExists(result, $"chara/demihuman/{d}/obj/body/{b}/model/{d}{b}_glv.mdl", ClothSlotKind.Body, variant, "Body (Hands)");
            AddIfExists(result, $"chara/demihuman/{d}/obj/body/{b}/model/{d}{b}_dwn.mdl", ClothSlotKind.Body, variant, "Body (Legs)");
            AddIfExists(result, $"chara/demihuman/{d}/obj/body/{b}/model/{d}{b}_sho.mdl", ClothSlotKind.Body, variant, "Body (Feet)");
        }

        foreach (var f in new[] { "f0001", "f0002", "f0003", "f0004" })
            AddIfExists(result, $"chara/demihuman/{d}/obj/face/{f}/model/{d}{f}_fac.mdl", ClothSlotKind.Face, variant);
        foreach (var h in new[] { "h0001", "h0002", "h0003", "h0004" })
            AddIfExists(result, $"chara/demihuman/{d}/obj/hair/{h}/model/{d}{h}_hir.mdl", ClothSlotKind.Hair, variant);
    }

    private void AppendFromENpcBase(ENpcBase enpc, List<CandidateMdl> result)
    {
        var npcEquip = enpc.NpcEquip.ValueNullable;
        var headVal = enpc.ModelHead != 0 ? enpc.ModelHead : (npcEquip?.ModelHead ?? 0);
        var bodyVal = enpc.ModelBody != 0 ? enpc.ModelBody : (npcEquip?.ModelBody ?? 0);
        var handVal = enpc.ModelHands != 0 ? enpc.ModelHands : (npcEquip?.ModelHands ?? 0);
        var legsVal = enpc.ModelLegs != 0 ? enpc.ModelLegs : (npcEquip?.ModelLegs ?? 0);
        var feetVal = enpc.ModelFeet != 0 ? enpc.ModelFeet : (npcEquip?.ModelFeet ?? 0);

        var earVal = enpc.ModelEars != 0 ? enpc.ModelEars : (npcEquip?.ModelEars ?? 0);
        var neckVal = enpc.ModelNeck != 0 ? enpc.ModelNeck : (npcEquip?.ModelNeck ?? 0);
        var wristVal = enpc.ModelWrists != 0 ? enpc.ModelWrists : (npcEquip?.ModelWrists ?? 0);
        var rRingVal = enpc.ModelRightRing != 0 ? enpc.ModelRightRing : (npcEquip?.ModelRightRing ?? 0);
        var lRingVal = enpc.ModelLeftRing != 0 ? enpc.ModelLeftRing : (npcEquip?.ModelLeftRing ?? 0);

        if (enpc.ModelChara.RowId > 0 && enpc.ModelChara.ValueNullable is { } mc)
        {
            if (mc.Type == 2 && mc.Model > 0)
            {
                var d = $"d{mc.Model:D4}";
                var b = mc.Base > 0 ? mc.Base : (byte)1;
                var demiEquipCodes = new List<string>();
                static void AddPackedId(List<string> list, ulong packed)
                {
                    var id = (uint)(packed & 0xFFFF);
                    if (id > 0)
                        list.Add($"e{id:D4}");
                }
                AddPackedId(demiEquipCodes, headVal);
                AddPackedId(demiEquipCodes, bodyVal);
                AddPackedId(demiEquipCodes, handVal);
                AddPackedId(demiEquipCodes, legsVal);
                AddPackedId(demiEquipCodes, feetVal);
                demiEquipCodes.Add($"e{b:D4}");

                ProbeDemiHumanPaths(d, demiEquipCodes, [$"b{b:D4}", "b0001"], Math.Max(1, (int)mc.Variant), result);

                // Some humanoid Demi-Humans also wear shared human equipment pieces
                var fallbackRace = GetRaceFallbackChain("c0201", enpc.Gender);
                if (!result.Any(r => r.Slot == ClothSlotKind.Top))
                    AppendEquipSlot(bodyVal, fallbackRace, "top", ClothSlotKind.Top, result);
                if (!result.Any(r => r.Slot == ClothSlotKind.Gloves))
                    AppendEquipSlot(handVal, fallbackRace, "glv", ClothSlotKind.Gloves, result);
                if (!result.Any(r => r.Slot == ClothSlotKind.Bottoms))
                    AppendEquipSlot(legsVal, fallbackRace, "dwn", ClothSlotKind.Bottoms, result);
                if (!result.Any(r => r.Slot == ClothSlotKind.Shoes))
                    AppendEquipSlot(feetVal, fallbackRace, "sho", ClothSlotKind.Shoes, result);
            }
            else
            {
                AppendFromModelChara(mc, result);
            }
        }

        if (enpc.Race.RowId > 0)
        {
            var raceCode = ResolveHumanRaceCode(enpc.Race.RowId, enpc.Gender, enpc.Tribe.RowId, enpc.BodyType);
            var raceFallbacks = GetRaceFallbackChain(raceCode, enpc.Gender);
            var faceId = enpc.Face > 0 ? enpc.Face : (byte)1;
            var hairId = enpc.HairStyle > 0 ? enpc.HairStyle : (byte)1;

            // Face (+ fallback f0001 & race fallback)
            if (!AddWithRaceFallback($"obj/face/f{faceId:D4}/model/{{0}}f{faceId:D4}_fac.mdl", raceFallbacks, ClothSlotKind.Face, 1, result))
                AddWithRaceFallback("obj/face/f0001/model/{0}f0001_fac.mdl", raceFallbacks, ClothSlotKind.Face, 1, result);

            // Hair (+ fallback h0001 & race fallback for shared modern hairs)
            if (!AddWithRaceFallback($"obj/hair/h{hairId:D4}/model/{{0}}h{hairId:D4}_hir.mdl", raceFallbacks, ClothSlotKind.Hair, 1, result))
                AddWithRaceFallback("obj/hair/h0001/model/{0}h0001_hir.mdl", raceFallbacks, ClothSlotKind.Hair, 1, result);

            // Miqo'te / Au Ra / Hrothgar tail or Viera ears
            if (enpc.Race.RowId is 4 or 6 or 7)
                AddWithRaceFallback("obj/tail/t0001/model/{0}t0001_til.mdl", raceFallbacks, ClothSlotKind.Body, 1, result, "Tail");
            else if (enpc.Race.RowId == 8)
                AddWithRaceFallback("obj/zear/z0001/model/{0}z0001_zer.mdl", raceFallbacks, ClothSlotKind.Body, 1, result, "Racial Ears");

            AppendEquipSlot(headVal, raceFallbacks, "met", ClothSlotKind.Head, result);
            var hasBodyGear = AppendEquipSlot(bodyVal, raceFallbacks, "top", ClothSlotKind.Top, result);
            var hasHandGear = AppendEquipSlot(handVal, raceFallbacks, "glv", ClothSlotKind.Gloves, result);
            var hasLegsGear = AppendEquipSlot(legsVal, raceFallbacks, "dwn", ClothSlotKind.Bottoms, result);
            var hasFeetGear = AppendEquipSlot(feetVal, raceFallbacks, "sho", ClothSlotKind.Shoes, result);

            // Always ensure underlying smallclothes body parts exist (either as visible slots if unequipped, or Body underneath!)
            AddWithRaceFallback("obj/body/b0001/model/{0}b0001_top.mdl", raceFallbacks, hasBodyGear ? ClothSlotKind.Body : ClothSlotKind.Top, 1, result, hasBodyGear ? "Body (Torso)" : null);
            AddWithRaceFallback("obj/body/b0001/model/{0}b0001_glv.mdl", raceFallbacks, hasHandGear ? ClothSlotKind.Body : ClothSlotKind.Gloves, 1, result, hasHandGear ? "Body (Hands)" : null);
            AddWithRaceFallback("obj/body/b0001/model/{0}b0001_dwn.mdl", raceFallbacks, hasLegsGear ? ClothSlotKind.Body : ClothSlotKind.Bottoms, 1, result, hasLegsGear ? "Body (Legs)" : null);
            AddWithRaceFallback("obj/body/b0001/model/{0}b0001_sho.mdl", raceFallbacks, hasFeetGear ? ClothSlotKind.Body : ClothSlotKind.Shoes, 1, result, hasFeetGear ? "Body (Feet)" : null);

            // All 5 accessory slots
            AppendAccessorySlot(earVal, raceFallbacks, "ear", ClothSlotKind.Accessories, result, "Earrings");
            AppendAccessorySlot(neckVal, raceFallbacks, "nek", ClothSlotKind.Accessories, result, "Necklace");
            AppendAccessorySlot(wristVal, raceFallbacks, "wrs", ClothSlotKind.Accessories, result, "Bracelets");
            AppendAccessorySlot(rRingVal, raceFallbacks, "rir", ClothSlotKind.Accessories, result, "Right Ring");
            AppendAccessorySlot(lRingVal, raceFallbacks, "ril", ClothSlotKind.Accessories, result, "Left Ring");
        }
    }

    private bool AddWithRaceFallback(
        string relativeFormat,
        IReadOnlyList<string> raceFallbacks,
        ClothSlotKind slot,
        int variant,
        List<CandidateMdl> result,
        string? labelOverride = null)
    {
        foreach (var rc in raceFallbacks)
        {
            var path = $"chara/human/{rc}/{string.Format(relativeFormat, rc)}";
            if (AddIfExists(result, path, slot, variant, labelOverride))
                return true;
        }
        return false;
    }

    private bool AppendEquipSlot(uint packedEquip, IReadOnlyList<string> raceFallbacks, string suffix, ClothSlotKind slot, List<CandidateMdl> result)
    {
        if (packedEquip == 0)
            return false;
        var id = packedEquip & 0xFFFF;
        var variant = Math.Max(1, (int)((packedEquip >> 16) & 0xFF));
        if (id == 0)
            return false;

        foreach (var rc in raceFallbacks)
        {
            var path = $"chara/equipment/e{id:D4}/model/{rc}e{id:D4}_{suffix}.mdl";
            if (AddIfExists(result, path, slot, variant))
                return true;
        }
        return false;
    }

    private void AppendAccessorySlot(uint packedAcc, IReadOnlyList<string> raceFallbacks, string suffix, ClothSlotKind slot, List<CandidateMdl> result, string label)
    {
        if (packedAcc == 0)
            return;
        var id = packedAcc & 0xFFFF;
        var variant = Math.Max(1, (int)((packedAcc >> 16) & 0xFF));
        if (id == 0)
            return;

        foreach (var rc in raceFallbacks)
        {
            var path = $"chara/accessory/a{id:D4}/model/{rc}a{id:D4}_{suffix}.mdl";
            if (AddIfExists(result, path, slot, variant, label))
                return;
        }
    }

    private static bool IsMaleHumanCode(string code)
        => code.ToLowerInvariant() is "c0101" or "c0104" or "c0301" or "c0501" or "c0504" or "c0701" or "c0704" or "c0901" or "c1101" or "c1301" or "c1304" or "c1501" or "c1701";

    private static List<string> GetRaceFallbackChain(string primaryRaceCode, byte gender)
    {
        var lower = primaryRaceCode.ToLowerInvariant();
        var male = IsMaleHumanCode(lower) || gender == 0;
        var baseAdult = male ? "c0101" : "c0201";
        var altAdult = male ? "c0201" : "c0101";
        var chain = new List<string> { lower };

        if (lower.EndsWith("04", StringComparison.Ordinal))
        {
            // Try matching adult race first (e.g. c0804 -> c0801), plus Midlander child body (c0204/c0104)
            var prefix = lower[..3];
            if (prefix != "c01" && prefix != "c02")
                chain.Add($"{prefix}01");
            chain.Add(male ? "c0104" : "c0204");
        }

        if (lower is "c1201") chain.Add("c1101"); // Lalafell F -> Lalafell M
        if (lower is "c1601") chain.Add("c1501"); // Hrothgar F -> Hrothgar M
        if (lower is "c1501") chain.Add("c0901"); // Hrothgar M -> Roe M
        if (lower is "c1001") chain.Add("c0401"); // Roe F -> Highlander F

        chain.Add(baseAdult);
        chain.Add(altAdult);
        return chain.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private void AppendFromModelChara(ModelChara mc, List<CandidateMdl> result)
    {
        if (mc.Model == 0)
            return;

        var variant = Math.Max(1, (int)mc.Variant);
        var b = mc.Base > 0 ? mc.Base : (byte)1;

        switch (mc.Type)
        {
            case 2: // DemiHuman
            {
                var d = $"d{mc.Model:D4}";
                ProbeDemiHumanPaths(d, [$"e{b:D4}", "e0001", "e0000"], [$"b{b:D4}", "b0001"], variant, result);
                break;
            }
            case 3: // Monster
            {
                var m = $"m{mc.Model:D4}";
                foreach (var body in new[] { $"b{b:D4}", "b0001", "b0002", "b0003" }.Distinct(StringComparer.OrdinalIgnoreCase))
                    AddIfExists(result, $"chara/monster/{m}/obj/body/{body}/model/{m}{body}.mdl", ClothSlotKind.Body, variant);
                break;
            }
            case 1: // Human
            {
                var c = $"c{mc.Model:D4}";
                var body = $"b{b:D4}";
                AddIfExists(result, $"chara/human/{c}/obj/face/f0001/model/{c}f0001_fac.mdl", ClothSlotKind.Face, variant);
                AddIfExists(result, $"chara/human/{c}/obj/hair/h0001/model/{c}h0001_hir.mdl", ClothSlotKind.Hair, variant);
                AddIfExists(result, $"chara/human/{c}/obj/body/{body}/model/{c}{body}_top.mdl", ClothSlotKind.Body, variant);
                AddIfExists(result, $"chara/human/{c}/obj/body/{body}/model/{c}{body}_glv.mdl", ClothSlotKind.Body, variant);
                AddIfExists(result, $"chara/human/{c}/obj/body/{body}/model/{c}{body}_dwn.mdl", ClothSlotKind.Body, variant);
                AddIfExists(result, $"chara/human/{c}/obj/body/{body}/model/{c}{body}_sho.mdl", ClothSlotKind.Body, variant);
                break;
            }
        }
    }

    private static void PopulateBoneCentroids(
        List<SkinnedSubmesh> submeshes,
        List<string> boneNames,
        Dictionary<string, Vector3> restWorld,
        Dictionary<string, string?> boneParents)
    {
        var accumPos = new Vector3[boneNames.Count];
        var accumWt = new float[boneNames.Count];

        foreach (var sub in submeshes)
        {
            foreach (ref readonly var v in sub.Vertices.AsSpan())
            {
                static void Accum(Vector3[] posArr, float[] wtArr, int maxBones, int bIdx, float w, Vector3 p)
                {
                    if (w > 0.05f && bIdx >= 0 && bIdx < maxBones)
                    {
                        posArr[bIdx] += p * w;
                        wtArr[bIdx] += w;
                    }
                }
                Accum(accumPos, accumWt, boneNames.Count, v.Bone0, v.Weight0, v.Position);
                Accum(accumPos, accumWt, boneNames.Count, v.Bone1, v.Weight1, v.Position);
                Accum(accumPos, accumWt, boneNames.Count, v.Bone2, v.Weight2, v.Position);
                Accum(accumPos, accumWt, boneNames.Count, v.Bone3, v.Weight3, v.Position);
            }
        }

        for (var i = 0; i < boneNames.Count; i++)
        {
            var bn = boneNames[i];
            if (!boneParents.ContainsKey(bn))
            {
                var inferred = InferBoneParentFromName(bn);
                if (!string.Equals(inferred, bn, StringComparison.OrdinalIgnoreCase))
                    boneParents[bn] = inferred;
            }

            if (restWorld.ContainsKey(bn))
                continue;

            if (accumWt[i] > 0.01f)
                restWorld[bn] = accumPos[i] / accumWt[i];
        }
    }

    private static string? InferBoneParentFromName(string boneName)
        => CanonicalBoneLayout.InferCanonicalParent(boneName);

    private static string ResolveHumanRaceCode(uint raceId, byte gender, uint tribeId = 0, byte bodyType = 0)
    {
        var female = gender == 1;
        if (bodyType == 4)
        {
            return raceId switch
            {
                2 => female ? "c0604" : "c0504",
                4 => female ? "c0804" : "c0704",
                6 => female ? "c1404" : "c1304",
                _ => female ? "c0204" : "c0104",
            };
        }

        if (raceId == 1 && tribeId == 2)
            return female ? "c0401" : "c0301";

        return raceId switch
        {
            1 => female ? "c0201" : "c0101",
            2 => female ? "c0601" : "c0501",
            3 => female ? "c1201" : "c1101",
            4 => female ? "c0801" : "c0701",
            5 => female ? "c1001" : "c0901",
            6 => female ? "c1401" : "c1301",
            7 => female ? "c1601" : "c1501",
            8 => female ? "c1801" : "c1701",
            _ => female ? "c0201" : "c0101",
        };
    }

    private static string CleanNpcSearchName(string displayName)
    {
        var idx = displayName.IndexOf('(');
        return (idx > 0 ? displayName[..idx] : displayName).Trim();
    }

    private static string NormalizeAssetPath(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
            return string.Empty;

        var s = rawPath.Trim().Trim('\0', '"').Replace('\\', '/');
        var charaIdx = s.IndexOf("chara/", StringComparison.OrdinalIgnoreCase);
        if (charaIdx >= 0)
            return s[charaIdx..];

        return s.TrimStart('/');
    }

}
