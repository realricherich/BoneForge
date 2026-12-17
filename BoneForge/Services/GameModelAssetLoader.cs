using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;
using BoneForge.Ipc;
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

namespace BoneForge.Services;

public sealed record BodyModLiveOverride(
    BodyModProportionPreset Preset,
    string BodyModName,
    string HumanBaseCode,
    BodyModAssetPayload? Payload = null,
    bool ForceSmallclothesAndBodyTex = false);

/// <summary>
/// Proteus-style authentic FFXIV in-game model loader.
/// Loads Body, Face, Hair, Clothes, Accessories, and Weapons cleanly via live CharacterBase
/// DrawObjects or Lumina Excel + Penumbra paths. Decodes Dawntrail 32-row ColorSet _id.tex,
/// DX11 Samplers, BC1-BC7 textures, and Havok ReferencePose bind skeletons without fake meshes,
/// and supports live Body Mod skin/section replacement + Human base conversion.
/// </summary>
public sealed unsafe partial class GameModelAssetLoader(
    IDataManager dataManager,
    PenumbraGlamourerIpc penumbraIpc,
    IPluginLog log)
{
    private const uint SamplerTableId = 0x2005679Fu;
    private const uint SamplerNormalId = 0x0C5EC1F1u;
    private const uint SamplerNormalMap0Id = 0xAAB4D9E9u;
    private const uint SamplerNormalMap1Id = 0xDDB3E97Fu;
    private const uint SamplerIndexId = 0x565F8FD8u;
    private const uint SamplerSpecularId = 0x2B99E025u;
    private const uint SamplerSpecular0Id = 0x1BBC2F12u;
    private const uint SamplerSpecular1Id = 0x6CBB1F84u;
    private const uint SamplerDiffuseId = 0x115306BEu;
    private const uint SamplerColorMap0Id = 0x1E6FEF9Cu;
    private const uint SamplerColorMap1Id = 0x6968DF0Au;
    private const uint SamplerMaskId = 0x8A4E82B6u;
    private const uint SamplerEnvId = 0xF8D7957Au;
    private const uint SamplerReflId = 0x87F6474Du;
    private const uint SamplerCatchId = 0xFEA0F3D2u;

    private const int MaxCachedModels = 8;
    private readonly Dictionary<string, RenderableSkinnedModel?> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _cacheOrder = [];
    private readonly Dictionary<string, bool> _demiExistCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly BcDecoder _bcDecoder = new();
    private BodyModAssetPayload? _activeOverridePayload;

    [GeneratedRegex(@"([dmbcefh])(\d{4})", RegexOptions.IgnoreCase)]
    private static partial Regex AssetTokenRegex();

    [GeneratedRegex(@"[a-z0-9_/\-\.]+\.tex", RegexOptions.IgnoreCase)]
    private static partial Regex RawTexPathRegex();

    public string LastLoadDiagnostic { get; private set; } = string.Empty;

    public void InvalidateCache(string? cacheKeyPrefix = null)
    {
        if (string.IsNullOrEmpty(cacheKeyPrefix))
        {
            _cache.Clear();
            _cacheOrder.Clear();
            return;
        }

        var keys = _cache.Keys.Where(k => k.StartsWith(cacheKeyPrefix, StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var k in keys)
        {
            _cache.Remove(k);
            _cacheOrder.RemoveAll(o => string.Equals(o, k, StringComparison.OrdinalIgnoreCase));
        }
    }

    public RenderableSkinnedModel? TryLoadOrGetCached(
        string modelKey,
        string displayName,
        uint modelCharaId,
        string assetCode,
        IGameObject? liveTarget,
        IReadOnlyList<NativeBoneInfo> fallbackBones,
        uint enpcRowId = 0,
        BodyModLiveOverride? bodyModOverride = null,
        string? fallbackHumanBase = null,
        IReadOnlyList<uint>? mergedEnpcRowIds = null,
        IReadOnlyList<uint>? mergedModelCharaIds = null,
        GlamourerNpcProfile? glamourerProfile = null)
    {
        var hasBodyMod = bodyModOverride is { Preset: not BodyModProportionPreset.Native } ||
                         bodyModOverride is { ForceSmallclothesAndBodyTex: true } ||
                         bodyModOverride?.Payload is not null;
        var modPart = hasBodyMod
            ? $"|bm:{(int)bodyModOverride!.Preset}:{bodyModOverride.BodyModName}:{bodyModOverride.HumanBaseCode}:{bodyModOverride.ForceSmallclothesAndBodyTex}:{bodyModOverride.Payload?.RawSkinTexSourceName ?? "kit"}:{bodyModOverride.Payload?.SectionMdlBytes.Count ?? 0}:{bodyModOverride.Payload?.EquipmentMdlBytes?.Count ?? 0}:{bodyModOverride.Payload?.ExtractedFilePathsByGamePath.Count ?? 0}"
            : $"|bm:native:{fallbackHumanBase ?? "auto"}";

        var glamPart = glamourerProfile is not null && !string.IsNullOrWhiteSpace(glamourerProfile.DesignData)
            ? $"|glam:{glamourerProfile.Id}:{glamourerProfile.UpdatedAt.UtcTicks}:{glamourerProfile.ApplyEquipment}:{glamourerProfile.ApplyCustomization}"
            : string.Empty;

        var mergedSig = mergedEnpcRowIds is { Count: > 1 }
            ? $"|m:{string.Join(",", mergedEnpcRowIds)}"
            : string.Empty;

        var cacheKey = liveTarget is not null
            ? $"live|{liveTarget.Address}|{modelCharaId}|{modelKey}{modPart}{glamPart}"
            : $"cat|{modelKey}|{enpcRowId}|{displayName}|{modelCharaId}|{assetCode}{mergedSig}{modPart}{glamPart}";

        if (_cache.TryGetValue(cacheKey, out var cached) && cached is not null)
        {
            _cacheOrder.RemoveAll(k => string.Equals(k, cacheKey, StringComparison.OrdinalIgnoreCase));
            _cacheOrder.Add(cacheKey);
            return cached;
        }

        LastLoadDiagnostic = string.Empty;
        RenderableSkinnedModel? loaded = null;
        var prevPayload = _activeOverridePayload;
        _activeOverridePayload = bodyModOverride?.Payload;
        try
        {
            if (liveTarget is not null)
                loaded = TryLoadFromLiveActor(liveTarget, modelKey, displayName, modelCharaId, assetCode, bodyModOverride, fallbackHumanBase, glamourerProfile);

            loaded ??= TryLoadFromCatalogAndExcel(
                modelKey,
                displayName,
                modelCharaId,
                assetCode,
                fallbackBones,
                enpcRowId,
                bodyModOverride,
                fallbackHumanBase,
                mergedEnpcRowIds,
                mergedModelCharaIds,
                glamourerProfile);
        }
        catch (Exception ex)
        {
            LastLoadDiagnostic = $"Asset resolution error: {ex.Message}";
            log.Warning(ex, $"GameModelAssetLoader failed to resolve in-game assets for {displayName} ({assetCode})");
        }
        finally
        {
            _activeOverridePayload = prevPayload;
        }

        if (loaded is not null)
        {
            _cache[cacheKey] = loaded;
            _cacheOrder.RemoveAll(k => string.Equals(k, cacheKey, StringComparison.OrdinalIgnoreCase));
            _cacheOrder.Add(cacheKey);
            while (_cacheOrder.Count > MaxCachedModels)
            {
                var oldest = _cacheOrder[0];
                _cacheOrder.RemoveAt(0);
                _cache.Remove(oldest);
            }
        }

        return loaded;
    }

    private RenderableSkinnedModel? TryLoadFromLiveActor(
        IGameObject liveTarget,
        string modelKey,
        string displayName,
        uint modelCharaId,
        string assetCode,
        BodyModLiveOverride? bodyModOverride = null,
        string? fallbackHumanBase = null,
        GlamourerNpcProfile? glamourerProfile = null)
    {
        if (liveTarget.Address == nint.Zero)
        {
            LastLoadDiagnostic = "Target actor has no active memory address.";
            return null;
        }

        var chara = (Character*)liveTarget.Address;
        var drawObj = chara->GameObject.DrawObject;
        if (drawObj is null || drawObj->GetObjectType() != ObjectType.CharacterBase)
        {
            LastLoadDiagnostic = "Target DrawObject is not a CharacterBase yet.";
            return null;
        }

        var charaBase = (CharacterBase*)drawObj;
        var restBoneWorld = new Dictionary<string, Vector3>(StringComparer.OrdinalIgnoreCase);
        var boneParents = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        try
        {
            ExtractLiveHavokReferenceBones(charaBase, restBoneWorld, boneParents);
        }
        catch (Exception ex)
        {
            log.Debug($"ExtractLiveHavokReferenceBones warning: {ex.Message}");
        }

        var boneNames = new List<string>();
        var boneMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int EnsureBone(string name)
        {
            if (boneMap.TryGetValue(name, out var idx)) return idx;
            var i = boneNames.Count;
            boneNames.Add(name);
            boneMap[name] = i;
            return i;
        }

        var submeshes = new List<SkinnedSubmesh>();
        var seenLivePaths = 0;
        var loadedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var objectIdx = liveTarget.ObjectIndex;

        void ProcessCharacterBase(CharacterBase* cb, bool isChildWeapon)
        {
            if (cb is null) return;
            var modelsSpan = cb->ModelsSpan;
            for (var mIdx = 0; mIdx < modelsSpan.Length; mIdx++)
            {
                try
                {
                    var rModel = modelsSpan[mIdx].Value;
                    if (rModel is null)
                        continue;

                    var mdlHandle = rModel->ModelResourceHandle;
                    if (mdlHandle is null)
                        continue;

                    var rawPath = mdlHandle->FileName.ToString().TrimEnd('\0');
                    var mdlPath = NormalizeAssetPath(rawPath);
                    if (string.IsNullOrWhiteSpace(mdlPath))
                        mdlPath = $"slot_{rModel->SlotIndex}.mdl";
                    seenLivePaths++;
                    loadedPaths.Add(mdlPath);

                    var slotKind = isChildWeapon ? ClothSlotKind.Weapon : InferClothSlotFromPath(mdlPath, rModel->SlotIndex);
                    var liveMaterials = rModel->MaterialsSpan;
                    var loadedFromSlot = false;

                    var mdlFile = LoadMdlFromHandleOrPath(mdlHandle, mdlPath, objectIdx);
                    if (mdlFile is not null)
                    {
                        try
                        {
                            var luminaModel = new Model(mdlFile, Model.ModelLod.High, 1);
                            var mdlBoneNames = ReadMdlBoneNames(mdlFile);
                            for (var meshIdx = 0; meshIdx < luminaModel.Meshes.Length; meshIdx++)
                            {
                                var mesh = luminaModel.Meshes[meshIdx];
                                if (mesh.Vertices is null || mesh.Indices is null || mesh.Vertices.Length == 0 || mesh.Indices.Length == 0)
                                    continue;
                                if (IsShadowOnlyMesh(mesh))
                                    continue;

                                var (tex, mtrlName, texSource, shaderPack) = SafeResolveLiveMeshTexture(
                                    mesh.Material, mdlFile, mdlPath, mdlHandle, liveMaterials, meshIdx, objectIdx, slotKind);

                                AddSkinnedSubmesh(
                                    submeshes,
                                    mesh,
                                    Path.GetFileNameWithoutExtension(mdlPath),
                                    slotKind,
                                    mtrlName,
                                    texSource,
                                    shaderPack,
                                    tex,
                                    mdlBoneNames,
                                    EnsureBone);
                                loadedFromSlot = true;
                            }
                        }
                        catch (Exception ex)
                        {
                            log.Debug($"Lumina Model ctor failed for live '{mdlPath}', using binary fallback: {ex.Message}");
                        }
                    }

                    if (!loadedFromSlot)
                    {
                        byte[]? rawBytes = null;
                        if (mdlFile is not null && mdlFile.DataSpan.Length >= 68)
                            rawBytes = mdlFile.DataSpan.ToArray();
                        else
                        {
                            var handleSpan = mdlHandle->GetDataSpan();
                            if (handleSpan.Length >= 68)
                                rawBytes = handleSpan.ToArray();
                            else
                                rawBytes = ReadRawAssetBytes(mdlPath, objectIdx);
                        }

                        if (rawBytes is not null && rawBytes.Length >= 68)
                        {
                            AddSubmeshesFromBinaryMdl(
                                submeshes,
                                rawBytes,
                                mdlPath,
                                slotKind,
                                1,
                                objectIdx,
                                mdlHandle,
                                liveMaterials,
                                EnsureBone,
                                mdlFile);
                        }
                    }
                }
                catch (Exception ex)
                {
                    log.Debug($"Skipping live render model slot {mIdx}: {ex.Message}");
                }
            }
        }

        ProcessCharacterBase(charaBase, false);

        // Walk attached child objects (MainHand, OffHand, Glasses/Props)
        try
        {
            var child = charaBase->DrawObject.Object.ChildObject;
            var guard = 0;
            while (child is not null && guard++ < 16)
            {
                if (child->GetObjectType() == ObjectType.CharacterBase)
                    ProcessCharacterBase((CharacterBase*)child, true);
                child = child->NextSiblingObject;
            }
        }
        catch (Exception ex)
        {
            log.Debug($"ChildObject walk warning: {ex.Message}");
        }

        // If this is a Human wearing clothes, also load underlying b0001 body parts (if missing)
        // so hiding clothes in the Proteus part list reveals the body underneath
        try
        {
            if (charaBase->GetModelType() == CharacterBase.ModelType.Human)
            {
                var human = (Human*)charaBase;
                var raceSex = human->RaceSexId;
                if (raceSex > 0)
                {
                    var raceCode = $"c{raceSex:D4}";
                    AppendUnderlyingHumanBodySlots(submeshes, loadedPaths, raceCode, objectIdx, EnsureBone);
                }
            }
        }
        catch (Exception ex)
        {
            log.Debug($"Underlying Human body check warning: {ex.Message}");
        }

        if (submeshes.Count == 0)
        {
            LastLoadDiagnostic = seenLivePaths == 0
                ? $"Live DrawObject for '{liveTarget.Name.TextValue}' has 0 loaded ModelResourceHandles yet."
                : $"Found {seenLivePaths} live .mdl handle(s) for '{liveTarget.Name.TextValue}', trying catalog/Excel fallback.";
            return null;
        }

        PopulateSklbRestBonesForPaths(loadedPaths, assetCode, null, restBoneWorld, boneParents, objectIdx);

        var bodyModAppliedLabel = string.Empty;
        var hasTorsoOrLegs = submeshes.Any(s =>
            s.ClothSlot is ClothSlotKind.Body or ClothSlotKind.Top or ClothSlotKind.Bottoms);
        var isDemiSubject = assetCode.StartsWith("d", StringComparison.OrdinalIgnoreCase) ||
                            modelKey.StartsWith("demi", StringComparison.OrdinalIgnoreCase) ||
                            modelKey.StartsWith("db_enpc_", StringComparison.OrdinalIgnoreCase);

        if (bodyModOverride is { Preset: not BodyModProportionPreset.Native } ||
            bodyModOverride is { ForceSmallclothesAndBodyTex: true } ||
            bodyModOverride?.Payload is not null)
        {
            ApplyLiveBodyModToSubmeshes(submeshes, restBoneWorld, boneParents, bodyModOverride!, objectIdx, EnsureBone);
            bodyModAppliedLabel = $" + Body Mod: {bodyModOverride.BodyModName} -> Human ({bodyModOverride.HumanBaseCode})";
        }
        else if (!hasTorsoOrLegs || isDemiSubject)
        {
            var autoHumanBase = !string.IsNullOrWhiteSpace(bodyModOverride?.HumanBaseCode)
                ? bodyModOverride!.HumanBaseCode
                : (!string.IsNullOrWhiteSpace(fallbackHumanBase) ? fallbackHumanBase! : assetCode);
            AppendFallbackBodyForHeadOnlyModel(submeshes, loadedPaths, autoHumanBase, EnsureBone, restBoneWorld, boneParents, objectIdx);
        }

        if (glamourerProfile is not null && !string.IsNullOrWhiteSpace(glamourerProfile.DesignData))
        {
            var glamBase = !string.IsNullOrWhiteSpace(bodyModOverride?.HumanBaseCode)
                ? bodyModOverride!.HumanBaseCode
                : (!string.IsNullOrWhiteSpace(fallbackHumanBase) ? fallbackHumanBase! : "c0201");
            if (ApplyGlamourerProfileToModel(submeshes, glamourerProfile, MeasureSubjectLandmarks(submeshes, restBoneWorld), glamBase, objectIdx, EnsureBone, restBoneWorld, boneParents))
                bodyModAppliedLabel += $" + Glamourer: {glamourerProfile.ProfileName}";
        }

        FinalizeSubmeshes(submeshes, boneNames);
        PopulateBoneCentroids(submeshes, boneNames, restBoneWorld, boneParents);
        var (boundsCenter, boundsRadius, boundsMin, boundsMax) = ComputeBounds(submeshes);
        return new RenderableSkinnedModel
        {
            ModelKey = modelKey,
            SourceLabel = $"Live In-Game DrawObject ({liveTarget.Name.TextValue}){bodyModAppliedLabel}",
            BoneNames = boneNames,
            RestBoneWorldPositions = restBoneWorld,
            BoneParents = boneParents,
            Submeshes = submeshes,
            BoundsCenter = boundsCenter,
            BoundsRadius = boundsRadius,
            BoundsMin = boundsMin,
            BoundsMax = boundsMax,
        };
    }

    private void AppendUnderlyingHumanBodySlots(
        List<SkinnedSubmesh> submeshes,
        HashSet<string> loadedPaths,
        string raceCode,
        int objectIdx,
        Func<string, int> ensureBone)
    {
        var hasTop = submeshes.Any(s => s.ClothSlot == ClothSlotKind.Top);
        var hasGloves = submeshes.Any(s => s.ClothSlot == ClothSlotKind.Gloves);
        var hasBottoms = submeshes.Any(s => s.ClothSlot == ClothSlotKind.Bottoms);
        var hasShoes = submeshes.Any(s => s.ClothSlot == ClothSlotKind.Shoes);

        var bodyCands = new List<(string Path, string Label)>();
        if (hasTop) bodyCands.Add(($"chara/human/{raceCode}/obj/body/b0001/model/{raceCode}b0001_top.mdl", "Body (Torso)"));
        if (hasGloves) bodyCands.Add(($"chara/human/{raceCode}/obj/body/b0001/model/{raceCode}b0001_glv.mdl", "Body (Hands)"));
        if (hasBottoms) bodyCands.Add(($"chara/human/{raceCode}/obj/body/b0001/model/{raceCode}b0001_dwn.mdl", "Body (Legs)"));
        if (hasShoes) bodyCands.Add(($"chara/human/{raceCode}/obj/body/b0001/model/{raceCode}b0001_sho.mdl", "Body (Feet)"));

        foreach (var (mdlPath, partLabel) in bodyCands)
        {
            if (!loadedPaths.Add(mdlPath))
                continue;
            LoadSingleCatalogMdlInto(submeshes, new CandidateMdl(mdlPath, ClothSlotKind.Body, 1, partLabel), objectIdx, ensureBone);
        }
    }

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

    private RenderableSkinnedModel? TryLoadFromCatalogAndExcel(
        string modelKey,
        string displayName,
        uint modelCharaId,
        string assetCode,
        IReadOnlyList<NativeBoneInfo> fallbackBones,
        uint enpcRowId = 0,
        BodyModLiveOverride? bodyModOverride = null,
        string? fallbackHumanBase = null,
        IReadOnlyList<uint>? mergedEnpcRowIds = null,
        IReadOnlyList<uint>? mergedModelCharaIds = null,
        GlamourerNpcProfile? glamourerProfile = null)
    {
        var candidates = BuildCandidateMdlPaths(displayName, modelCharaId, assetCode, enpcRowId, mergedEnpcRowIds, mergedModelCharaIds);
        if (candidates.Count == 0)
        {
            LastLoadDiagnostic = $"No candidate .mdl paths matched '{displayName}' ({assetCode}).";
            return null;
        }

        var boneNames = new List<string>();
        var boneMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int EnsureBone(string name)
        {
            if (boneMap.TryGetValue(name, out var idx)) return idx;
            var i = boneNames.Count;
            boneNames.Add(name);
            boneMap[name] = i;
            return i;
        }

        var submeshes = new List<SkinnedSubmesh>();
        var loadedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var cand in candidates)
        {
            if (!loadedPaths.Add(cand.MdlPath))
                continue;
            LoadSingleCatalogMdlInto(submeshes, cand, -1, EnsureBone);
        }

        if (submeshes.Count == 0)
        {
            LastLoadDiagnostic = $"Checked {candidates.Count} .mdl path(s) (first: {candidates[0].MdlPath}) for '{displayName}' but could not decode any meshes.";
            return null;
        }

        // Ensure every Demi-Human renders with a complete cohesive Human body + smallclothes underneath when head/wings/partial only,
        // AND apply active Body Mod sections/textures cleanly with landmark retargeting.
        var hasTorsoOrLegs = HasAnyTorsoCoverage(submeshes) && HasAnyLegCoverage(submeshes);
        var isDemiSubject = assetCode.StartsWith("d", StringComparison.OrdinalIgnoreCase) ||
                            modelKey.StartsWith("demi", StringComparison.OrdinalIgnoreCase) ||
                            modelKey.StartsWith("db_enpc_", StringComparison.OrdinalIgnoreCase);

        var restWorld = new Dictionary<string, Vector3>(StringComparer.OrdinalIgnoreCase);
        var boneParents = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        PopulateSklbRestBonesForPaths(loadedPaths, assetCode, null, restWorld, boneParents, -1);

        var bodyModAppliedLabel = string.Empty;
        if (bodyModOverride is { Preset: not BodyModProportionPreset.Native } ||
            bodyModOverride is { ForceSmallclothesAndBodyTex: true } ||
            bodyModOverride?.Payload is not null)
        {
            ApplyLiveBodyModToSubmeshes(submeshes, restWorld, boneParents, bodyModOverride!, -1, EnsureBone);
            bodyModAppliedLabel = $" + Body Mod: {bodyModOverride.BodyModName} -> Human ({bodyModOverride.HumanBaseCode})";
        }
        else if (!hasTorsoOrLegs || isDemiSubject)
        {
            var autoHumanBase = !string.IsNullOrWhiteSpace(bodyModOverride?.HumanBaseCode)
                ? bodyModOverride!.HumanBaseCode
                : (!string.IsNullOrWhiteSpace(fallbackHumanBase) ? fallbackHumanBase! : "c0204");
            AppendFallbackBodyForHeadOnlyModel(submeshes, loadedPaths, autoHumanBase, EnsureBone, restWorld, boneParents, -1);
        }

        if (glamourerProfile is not null && !string.IsNullOrWhiteSpace(glamourerProfile.DesignData))
        {
            var glamBase = !string.IsNullOrWhiteSpace(bodyModOverride?.HumanBaseCode)
                ? bodyModOverride!.HumanBaseCode
                : (!string.IsNullOrWhiteSpace(fallbackHumanBase) ? fallbackHumanBase! : "c0201");
            if (ApplyGlamourerProfileToModel(submeshes, glamourerProfile, MeasureSubjectLandmarks(submeshes, restWorld), glamBase, -1, EnsureBone, restWorld, boneParents))
                bodyModAppliedLabel += $" + Glamourer: {glamourerProfile.ProfileName}";
        }

        FinalizeSubmeshes(submeshes, boneNames);

        // CRITICAL: Compute ACTUAL .mdl weighted bone centroids FIRST before filling any missing injected/fallback bones!
        PopulateBoneCentroids(submeshes, boneNames, restWorld, boneParents);
        var (boundsCenter, boundsRadius, boundsMin, boundsMax) = ComputeBounds(submeshes);
        AccumulateFallbackBones(fallbackBones, restWorld, boneParents, Math.Max(0.45f, boundsMax.Y - boundsMin.Y));

        return new RenderableSkinnedModel
        {
            ModelKey = modelKey,
            SourceLabel = $"In-Game .mdl / .tex ({loadedPaths.Count} parts){bodyModAppliedLabel}",
            BoneNames = boneNames,
            RestBoneWorldPositions = restWorld,
            BoneParents = boneParents,
            Submeshes = submeshes,
            BoundsCenter = boundsCenter,
            BoundsRadius = boundsRadius,
            BoundsMin = boundsMin,
            BoundsMax = boundsMax,
        };
    }

    private void LoadSingleCatalogMdlInto(
        List<SkinnedSubmesh> submeshes,
        CandidateMdl cand,
        int objectIdx,
        Func<string, int> ensureBone)
    {
        var mdlFile = LoadFileWithPenumbra<MdlFile>(cand.MdlPath, objectIdx);
        var loadedFromCand = false;

        if (mdlFile is not null)
        {
            try
            {
                var model = new Model(mdlFile, Model.ModelLod.High, Math.Max(1, cand.VariantId));
                var mdlBoneNames = ReadMdlBoneNames(mdlFile);
                for (var meshIdx = 0; meshIdx < model.Meshes.Length; meshIdx++)
                {
                    var mesh = model.Meshes[meshIdx];
                    if (mesh.Vertices is null || mesh.Indices is null || mesh.Vertices.Length == 0 || mesh.Indices.Length == 0)
                        continue;
                    if (IsShadowOnlyMesh(mesh))
                        continue;

                    var (tex, mtrlName, texSource, shaderPack) = SafeResolveCatalogMeshTexture(
                        mdlFile, cand.MdlPath, meshIdx, cand.VariantId, objectIdx, slotKind: cand.Slot);

                    AddSkinnedSubmesh(
                        submeshes,
                        mesh,
                        Path.GetFileNameWithoutExtension(cand.MdlPath),
                        cand.Slot,
                        mtrlName,
                        texSource,
                        shaderPack,
                        tex,
                        mdlBoneNames,
                        ensureBone,
                        cand.LabelOverride);
                    loadedFromCand = true;
                }
            }
            catch (Exception ex)
            {
                log.Debug($"Lumina Model ctor failed for '{cand.MdlPath}', falling back to binary .mdl parser: {ex.Message}");
            }
        }

        if (!loadedFromCand)
        {
            var rawBytes = mdlFile is not null && mdlFile.DataSpan.Length >= 68
                ? mdlFile.DataSpan.ToArray()
                : ReadRawAssetBytes(cand.MdlPath, objectIdx);

            if (rawBytes is not null && rawBytes.Length >= 68)
            {
                AddSubmeshesFromBinaryMdl(
                    submeshes,
                    rawBytes,
                    cand.MdlPath,
                    cand.Slot,
                    cand.VariantId,
                    objectIdx,
                    null,
                    default,
                    ensureBone,
                    mdlFile,
                    cand.LabelOverride);
            }
        }
    }

    private static bool IsShadowOnlyMesh(Mesh mesh)
    {
        if (mesh.Types is null || mesh.Types.Length == 0)
            return false;
        return mesh.Types.All(t => t is Mesh.MeshType.Shadow or Mesh.MeshType.TerrainShadow);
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
        Func<string, int> ensureBone,
        Dictionary<string, Vector3>? restBoneWorld = null,
        Dictionary<string, string?>? boneParents = null,
        int objectIdx = -1)
    {
        var needTop = !HasAnyTorsoCoverage(submeshes);
        var needGlv = !HasAnyHandCoverage(submeshes);
        var needDwn = !HasAnyLegCoverage(submeshes);
        var needSho = !HasAnyFootCoverage(submeshes);
        if (!needTop && !needGlv && !needDwn && !needSho)
            return;

        var lm = MeasureSubjectLandmarks(submeshes, restBoneWorld);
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
                if (AssetExists(candPath, objectIdx))
                {
                    resolvedPath = candPath;
                    break;
                }
            }
            if (resolvedPath is null || !loadedPaths.Add(resolvedPath))
                continue;
            LoadSingleCatalogMdlInto(added, new CandidateMdl(resolvedPath, ClothSlotKind.Body, 1, label), objectIdx, ensureBone);
        }

        if (added.Count == 0)
            return;

        var (skinR, skinG, skinB) = SampleExistingSkinToneRgb(submeshes);
        var skinTex = GenerateBodyModSkinTexture(skinR, skinG, skinB, BodyModProportionPreset.Gen3);
        var xform = RetargetSubmeshesToSubjectLandmarks(added, lm);

        if (restBoneWorld is not null && boneParents is not null)
        {
            PopulateSklbRestBonesForPaths([], null, raceCode, restBoneWorld, boneParents, objectIdx, lm, overwriteExisting: true, exactTransform: xform);
        }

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
        => SkinnedPreviewMesh.InferCanonicalParent(boneName);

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

    private MdlFile? LoadMdlFromHandleOrPath(ModelResourceHandle* mdlHandle, string gamePath, int objectIdx)
    {
        var loaded = LoadFileWithPenumbra<MdlFile>(gamePath, objectIdx);
        if (loaded is not null)
            return loaded;

        var span = mdlHandle->GetDataSpan();
        if (span.Length < 64)
            return null;

        var safeVirtualPath = gamePath.Contains('/', StringComparison.Ordinal)
            ? gamePath
            : "chara/human/c0201/obj/body/b0001/model/c0201b0001_top.mdl";

        var tempFile = Path.Combine(Path.GetTempPath(), $"boneforge_{Guid.NewGuid():N}.mdl");
        try
        {
            File.WriteAllBytes(tempFile, span.ToArray());
            return dataManager.GameData.GetFileFromDisk<MdlFile>(tempFile, safeVirtualPath);
        }
        catch (Exception ex)
        {
            log.Debug($"LoadMdlFromHandleOrPath GetFileFromDisk failed for '{gamePath}': {ex.Message}");
            return null;
        }
        finally
        {
            try { File.Delete(tempFile); } catch { /* ignore */ }
        }
    }

    private T? LoadFileWithPenumbra<T>(string gamePath, int objectIndex) where T : FileResource
    {
        var norm = NormalizeAssetPath(gamePath);
        if (string.IsNullOrWhiteSpace(norm))
            return null;

        var virtualPath = norm.Contains('/', StringComparison.Ordinal) ? norm : $"chara/{norm}";

        if (TryResolveActivePayloadPath(norm, out var modDiskPath))
        {
            try
            {
                return dataManager.GameData.GetFileFromDisk<T>(modDiskPath, virtualPath);
            }
            catch (Exception ex)
            {
                log.Debug($"Imported mod disk load failed for '{norm}' ({modDiskPath}): {ex.Message}");
            }
        }

        try
        {
            var resolved = penumbraIpc.ResolvePenumbraPath(norm, objectIndex);
            if (!string.IsNullOrWhiteSpace(resolved) && Path.IsPathRooted(resolved) && File.Exists(resolved))
                return dataManager.GameData.GetFileFromDisk<T>(resolved, virtualPath);
        }
        catch (Exception ex)
        {
            log.Debug($"Penumbra disk load failed for '{norm}': {ex.Message}");
        }

        try
        {
            if (dataManager.FileExists(norm))
                return dataManager.GetFile<T>(norm);
        }
        catch (Exception ex)
        {
            log.Debug($"DataManager load failed for '{norm}': {ex.Message}");
        }

        return null;
    }

    private byte[]? ReadRawAssetBytes(string gamePath, int objectIndex)
    {
        var norm = NormalizeAssetPath(gamePath);
        if (string.IsNullOrWhiteSpace(norm))
            return null;

        if (TryResolveActivePayloadPath(norm, out var modDiskPath))
        {
            try { return File.ReadAllBytes(modDiskPath); }
            catch { /* ignore */ }
        }

        try
        {
            var resolved = penumbraIpc.ResolvePenumbraPath(norm, objectIndex);
            if (!string.IsNullOrWhiteSpace(resolved) && Path.IsPathRooted(resolved) && File.Exists(resolved))
                return File.ReadAllBytes(resolved);
        }
        catch
        {
            // ignore
        }

        try
        {
            if (dataManager.FileExists(norm))
            {
                var file = dataManager.GetFile(norm);
                if (file is not null)
                    return file.DataSpan.ToArray();
            }
        }
        catch
        {
            // ignore
        }

        return null;
    }

    private (TextureBitmap Bitmap, string MaterialName, string TextureSource, string ShaderPack) SafeResolveLiveMeshTexture(
        Material? material,
        MdlFile? mdlFile,
        string mdlPath,
        ModelResourceHandle* mdlHandle,
        ReadOnlySpan<Pointer<FFXIVClientStructs.FFXIV.Client.Graphics.Render.Material>> liveMaterials,
        int meshIdx,
        int objectIdx,
        ClothSlotKind slotKind = ClothSlotKind.Body)
    {
        try
        {
            return ResolveLiveMeshTexture(material, mdlFile, mdlPath, mdlHandle, liveMaterials, meshIdx, objectIdx, slotKind);
        }
        catch (Exception ex)
        {
            log.Debug($"SafeResolveLiveMeshTexture fallback for '{mdlPath}' mesh {meshIdx}: {ex.Message}");
            return (CreateClayTexture(), $"mat_{meshIdx}", "(Clay fallback)", string.Empty);
        }
    }

    private (TextureBitmap Bitmap, string MaterialName, string TextureSource, string ShaderPack) SafeResolveCatalogMeshTexture(
        MdlFile? mdlFile,
        string mdlPath,
        int meshIdx,
        int variantId,
        int objectIdx = -1,
        string? explicitMtrlName = null,
        ClothSlotKind slotKind = ClothSlotKind.Body)
    {
        try
        {
            return ResolveMaterialTexture(null, mdlFile, mdlPath, meshIdx, variantId, objectIdx, explicitMtrlName, slotKind);
        }
        catch (Exception ex)
        {
            log.Debug($"SafeResolveCatalogMeshTexture fallback for '{mdlPath}' mesh {meshIdx}: {ex.Message}");
            return (CreateClayTexture(), $"mat_{meshIdx}", "(Clay fallback)", string.Empty);
        }
    }

    private static TextureBitmap CreateClayTexture()
    {
        var clay = new byte[4 * 4 * 4];
        for (var i = 0; i < clay.Length; i += 4)
        {
            clay[i] = 198;
            clay[i + 1] = 204;
            clay[i + 2] = 214;
            clay[i + 3] = 255;
        }
        return new TextureBitmap(4, 4, clay);
    }

    private static bool IsNonDiffuseTexturePath(string path)
    {
        var lower = path.ToLowerInvariant();
        if (lower.Contains("/dummy", StringComparison.Ordinal) || lower.StartsWith("bgcommon/texture/dummy", StringComparison.Ordinal))
            return true;
        return lower.EndsWith("_n.tex", StringComparison.Ordinal) ||
               lower.EndsWith("_norm.tex", StringComparison.Ordinal) ||
               lower.EndsWith("_m.tex", StringComparison.Ordinal) ||
               lower.EndsWith("_mask.tex", StringComparison.Ordinal) ||
               lower.EndsWith("_mult.tex", StringComparison.Ordinal) ||
               lower.EndsWith("_s.tex", StringComparison.Ordinal) ||
               lower.EndsWith("_spec.tex", StringComparison.Ordinal) ||
               lower.EndsWith("_o.tex", StringComparison.Ordinal) ||
               lower.EndsWith("_id.tex", StringComparison.Ordinal) ||
               lower.Contains("catchlight", StringComparison.Ordinal) ||
               lower.Contains("_env", StringComparison.Ordinal);
    }

    private static bool IsExplicitDiffusePath(string path)
    {
        var lower = path.ToLowerInvariant();
        if (lower.Contains("/dummy", StringComparison.Ordinal))
            return false;
        return lower.EndsWith("_d.tex", StringComparison.Ordinal) ||
               lower.EndsWith("_base.tex", StringComparison.Ordinal) ||
               lower.EndsWith("_diff.tex", StringComparison.Ordinal) ||
               lower.EndsWith("_albedo.tex", StringComparison.Ordinal);
    }

    private static bool IsNonDiffuseSampler(uint samplerId) => samplerId is
        SamplerNormalId or SamplerNormalMap0Id or SamplerNormalMap1Id or
        SamplerMaskId or SamplerSpecularId or SamplerSpecular0Id or SamplerSpecular1Id or
        SamplerEnvId or SamplerReflId or SamplerCatchId or SamplerTableId;

    private (TextureBitmap Bitmap, string MaterialName, string TextureSource, string ShaderPack) ResolveLiveMeshTexture(
        Material? material,
        MdlFile? mdlFile,
        string mdlPath,
        ModelResourceHandle* mdlHandle,
        ReadOnlySpan<Pointer<FFXIVClientStructs.FFXIV.Client.Graphics.Render.Material>> liveMaterials,
        int meshIdx,
        int objectIdx,
        ClothSlotKind slotKind = ClothSlotKind.Body)
    {
        var matIdx = GetMaterialIndex(mdlFile, meshIdx);
        MaterialResourceHandle* matHandle = null;
        if (matIdx >= 0 && matIdx < liveMaterials.Length && liveMaterials[matIdx].Value is not null)
            matHandle = liveMaterials[matIdx].Value->MaterialResourceHandle;
        else if (meshIdx < liveMaterials.Length && liveMaterials[meshIdx].Value is not null)
            matHandle = liveMaterials[meshIdx].Value->MaterialResourceHandle;

        if (matHandle is not null)
        {
            var mtrlPath = matHandle->FileName.ToString().TrimEnd('\0');
            if (string.IsNullOrEmpty(mtrlPath) && mdlHandle is not null)
                mtrlPath = mdlHandle->GetMaterialFileNameBySlot((uint)Math.Max(0, matIdx)).ToString();

            var shortMatName = string.IsNullOrEmpty(mtrlPath) ? $"mat_{meshIdx}" : Path.GetFileName(mtrlPath);
            var preserveBc1Alpha = IsEyeBrowOrLashMaterial(shortMatName, string.Empty);
            var texSpan = matHandle->TexturesSpan;
            string? diffusePath = null;
            string? idPath = null;
            string? maskPath = null;
            string? normalPath = null;
            string? fallbackPath = null;

            for (var t = 0; t < texSpan.Length; t++)
            {
                var p = NormalizeAssetPath(matHandle->TexturePath(t).ToString());
                if (string.IsNullOrWhiteSpace(p))
                    continue;
                if (IsExplicitDiffusePath(p))
                    diffusePath ??= p;
                else if (p.EndsWith("_id.tex", StringComparison.OrdinalIgnoreCase))
                    idPath ??= p;
                else if (p.EndsWith("_m.tex", StringComparison.OrdinalIgnoreCase) || p.EndsWith("_mask.tex", StringComparison.OrdinalIgnoreCase))
                    maskPath ??= p;
                else if (p.EndsWith("_n.tex", StringComparison.OrdinalIgnoreCase) || p.EndsWith("_norm.tex", StringComparison.OrdinalIgnoreCase))
                    normalPath ??= p;
                else if (!IsNonDiffuseTexturePath(p))
                    fallbackPath ??= p;
            }

            // Priority 1: Explicit Diffuse (_d / _base)
            if (!string.IsNullOrEmpty(diffusePath))
            {
                var texFile = LoadFileWithPenumbra<TexFile>(diffusePath, objectIdx);
                if (texFile is not null && TryDecodeTex(texFile, out var bmp, preserveBc1Alpha))
                {
                    bmp = PostProcessMaterialBitmap(bmp, shortMatName, string.Empty, isFromMask: false, slotKind);
                    return (bmp, shortMatName, Path.GetFileName(diffusePath), string.Empty);
                }
            }

            // Priority 2: Dawntrail ColorSet (_id.tex + ColorTableSpan) BEFORE normal/mask fallbacks!
            if (!string.IsNullOrEmpty(idPath) && matHandle->HasColorTable && matHandle->ColorTableSpan.Length >= 64)
            {
                var idTex = LoadFileWithPenumbra<TexFile>(idPath, objectIdx);
                if (idTex is not null && TryDecodeIdWithColorTable(idTex, matHandle->ColorTableSpan, shortMatName, string.Empty, out var bmp))
                    return (bmp, shortMatName, $"{Path.GetFileName(idPath)} + ColorSet", string.Empty);
            }

            // Priority 3: Try reading full MtrlFile via Penumbra/DataManager (gets Samplers + ShaderPack + full ColorSet)
            if (!string.IsNullOrEmpty(mtrlPath))
            {
                var mtrlFile = LoadMtrlCandidates(mtrlPath, mdlPath, 1, objectIdx);
                if (mtrlFile is not null)
                    return DecodeFromMtrlFile(mtrlFile, shortMatName, objectIdx, slotKind);
            }

            // Priority 4: Non-normal/non-mask fallback (e.g. custom mod texture name)
            if (!string.IsNullOrEmpty(fallbackPath))
            {
                var texFile = LoadFileWithPenumbra<TexFile>(fallbackPath, objectIdx);
                if (texFile is not null && TryDecodeTex(texFile, out var bmp, preserveBc1Alpha))
                {
                    bmp = PostProcessMaterialBitmap(bmp, shortMatName, string.Empty, isFromMask: false, slotKind);
                    return (bmp, shortMatName, Path.GetFileName(fallbackPath), string.Empty);
                }
            }

            // Priority 5: Eyebrow/Eyelash _etc or Hair _m mask material
            var isHairMat = slotKind == ClothSlotKind.Hair || shortMatName.Contains("hir", StringComparison.OrdinalIgnoreCase);
            if (!string.IsNullOrEmpty(maskPath) && (IsEyeBrowOrLashMaterial(shortMatName, string.Empty) || isHairMat))
            {
                var texFile = LoadFileWithPenumbra<TexFile>(maskPath, objectIdx);
                if (texFile is not null && TryDecodeTex(texFile, out var bmp, preserveBc1Alpha: IsEyeBrowOrLashMaterial(shortMatName, string.Empty)))
                {
                    bmp = PostProcessMaterialBitmap(bmp, shortMatName, string.Empty, isFromMask: true, slotKind);
                    return (bmp, shortMatName, Path.GetFileName(maskPath), string.Empty);
                }
            }

            // Priority 6: Pre-Dawntrail Hair materials often carry strand depth & alpha only in _n.tex
            if (isHairMat && !string.IsNullOrEmpty(normalPath))
            {
                var normTex = LoadFileWithPenumbra<TexFile>(normalPath, objectIdx);
                if (normTex is not null && TryDecodeTex(normTex, out var nBmp, preserveBc1Alpha: false))
                {
                    nBmp = BuildHairAlbedoFromNormalMap(nBmp);
                    return (nBmp, shortMatName, $"{Path.GetFileName(normalPath)} (Hair Strands)", string.Empty);
                }
            }
        }

        return ResolveMaterialTexture(material, mdlFile, mdlPath, meshIdx, 1, objectIdx, null, slotKind);
    }

    private (TextureBitmap Bitmap, string MaterialName, string TextureSource, string ShaderPack) ResolveMaterialTexture(
        Material? material,
        MdlFile? mdlFile,
        string mdlPath,
        int meshIdx,
        int variantId,
        int objectIdx = -1,
        string? explicitMtrlName = null,
        ClothSlotKind slotKind = ClothSlotKind.Body)
    {
        var mtrlName = explicitMtrlName ?? material?.MaterialPath ?? string.Empty;
        if (string.IsNullOrEmpty(mtrlName) && mdlFile is not null)
        {
            var matIdx = meshIdx < mdlFile.Meshes.Length ? mdlFile.Meshes[meshIdx].MaterialIndex : (ushort)0;
            if (matIdx < mdlFile.MaterialNameOffsets.Length)
                mtrlName = ReadNullTerminated(mdlFile.Strings, (int)mdlFile.MaterialNameOffsets[matIdx]);
        }

        var shortMatName = string.IsNullOrEmpty(mtrlName) ? $"mat_{meshIdx}" : Path.GetFileName(mtrlName);
        var mtrlFile = LoadMtrlCandidates(mtrlName, mdlPath, variantId, objectIdx) ?? material?.File;

        if (mtrlFile is not null)
            return DecodeFromMtrlFile(mtrlFile, shortMatName, objectIdx, slotKind);

        // Fallback for custom mod/game .mtrl bytes that Lumina couldn't load cleanly: scan UTF-8 .tex strings
        if (!string.IsNullOrEmpty(mtrlName))
        {
            var candidateRawPaths = BuildMtrlCandidatePaths(mtrlName, mdlPath, variantId);
            byte[]? rawMtrlBytes = null;
            foreach (var cp in candidateRawPaths)
            {
                rawMtrlBytes = ReadRawAssetBytes(cp, objectIdx);
                if (rawMtrlBytes is { Length: > 24 })
                    break;
            }

            if (rawMtrlBytes is { Length: > 24 })
            {
                try
                {
                    var mtrlText = Encoding.Latin1.GetString(rawMtrlBytes);
                    var candidates = RawTexPathRegex().Matches(mtrlText).Select(m => m.Value).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    var diffuse = candidates.FirstOrDefault(p => IsExplicitDiffusePath(p))
                                  ?? candidates.FirstOrDefault(p => !IsNonDiffuseTexturePath(p));
                    if (!string.IsNullOrEmpty(diffuse))
                    {
                        var rawTexBytes = ReadRawAssetBytes(diffuse, objectIdx);
                        if (rawTexBytes is { Length: >= 80 } && TryDecodeRawTexBytes(rawTexBytes, out var bmp, IsEyeBrowOrLashMaterial(shortMatName, string.Empty)))
                        {
                            bmp = PostProcessMaterialBitmap(bmp, shortMatName, string.Empty, isFromMask: false, slotKind);
                            return (bmp, shortMatName, Path.GetFileName(diffuse), string.Empty);
                        }
                    }
                }
                catch
                {
                    // ignore malformed raw mtrl fallback
                }
            }
        }

        return (CreateClayTexture(), shortMatName, "(No .mtrl resolved)", string.Empty);
    }

    private static List<string> BuildMtrlCandidatePaths(string mtrlName, string mdlPath, int variantId)
    {
        var candidates = new List<string>();
        if (string.IsNullOrWhiteSpace(mtrlName))
            return candidates;

        var normMtrl = NormalizeAssetPath(mtrlName);
        var cleanFile = mtrlName.Trim().TrimStart('/');
        var fileWithExt = cleanFile.EndsWith(".mtrl", StringComparison.OrdinalIgnoreCase) ? cleanFile : $"{cleanFile}.mtrl";
        var fileNameOnly = Path.GetFileName(fileWithExt);

        if (!string.IsNullOrWhiteSpace(normMtrl))
        {
            candidates.Add(normMtrl.EndsWith(".mtrl", StringComparison.OrdinalIgnoreCase) ? normMtrl : $"{normMtrl}.mtrl");
        }

        var relSlash = fileWithExt.StartsWith("mt_", StringComparison.OrdinalIgnoreCase) ? "/" + fileWithExt : fileWithExt;

        // 1. Lumina standard FFXIV relative material resolver (handles ca/cb/ce/cf/ch/ct/cz/de/mb/wb)
        if (relSlash.StartsWith("/mt_", StringComparison.OrdinalIgnoreCase) && relSlash.Length >= 14)
        {
            var rVar = Material.ResolveRelativeMaterialPath(relSlash, Math.Max(1, variantId));
            if (!string.IsNullOrEmpty(rVar)) candidates.Add(rVar);
            if (variantId != 1)
            {
                var r1 = Material.ResolveRelativeMaterialPath(relSlash, 1);
                if (!string.IsNullOrEmpty(r1)) candidates.Add(r1);
            }
        }

        // 2. Folder relative to .mdl path — check BOTH material/vXXXX/ AND material/ regardless of variantId!
        if (!string.IsNullOrEmpty(mdlPath))
        {
            var dir = Path.GetDirectoryName(mdlPath)?.Replace('\\', '/') ?? string.Empty;
            var root = dir.EndsWith("/model", StringComparison.OrdinalIgnoreCase) ? dir[..^6] : dir;
            if (!string.IsNullOrEmpty(root))
            {
                candidates.Add($"{root}/material/v{Math.Max(1, variantId):D4}/{fileNameOnly}");
                if (variantId != 1)
                    candidates.Add($"{root}/material/v0001/{fileNameOnly}");
                candidates.Add($"{root}/material/{fileNameOnly}");
            }
        }

        // 3. Shared human body/face/hair fallback if an equip/hair uses c0201/c0101 material
        if (fileNameOnly.StartsWith("mt_c", StringComparison.OrdinalIgnoreCase) && fileNameOnly.Length >= 14)
        {
            var cCode = fileNameOnly.Substring(3, 5);
            var subType = fileNameOnly[8];
            var subId = fileNameOnly.Substring(9, 4);
            switch (subType)
            {
                case 'b':
                    candidates.Add($"chara/human/{cCode}/obj/body/b{subId}/material/v{Math.Max(1, variantId):D4}/{fileNameOnly}");
                    candidates.Add($"chara/human/{cCode}/obj/body/b{subId}/material/{fileNameOnly}");
                    break;
                case 'h':
                    candidates.Add($"chara/human/{cCode}/obj/hair/h{subId}/material/v{Math.Max(1, variantId):D4}/{fileNameOnly}");
                    candidates.Add($"chara/human/{cCode}/obj/hair/h{subId}/material/{fileNameOnly}");
                    break;
                case 'f':
                    candidates.Add($"chara/human/{cCode}/obj/face/f{subId}/material/{fileNameOnly}");
                    candidates.Add($"chara/human/{cCode}/obj/face/f{subId}/material/v0001/{fileNameOnly}");
                    break;
            }
        }

        // 4. Bare basename fallback for imported custom mods that don't follow standard mt_ paths
        candidates.Add(fileNameOnly);
        return candidates.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private MtrlFile? LoadMtrlCandidates(string mtrlName, string mdlPath, int variantId, int objectIdx)
    {
        foreach (var cand in BuildMtrlCandidatePaths(mtrlName, mdlPath, variantId))
        {
            var file = LoadFileWithPenumbra<MtrlFile>(cand, objectIdx);
            if (file is not null)
                return file;
        }

        return null;
    }

    private (TextureBitmap Bitmap, string MaterialName, string TextureSource, string ShaderPack) DecodeFromMtrlFile(
        MtrlFile mtrlFile,
        string shortMatName,
        int objectIdx,
        ClothSlotKind slotKind = ClothSlotKind.Body)
    {
        var shaderPack = ReadNullTerminated(mtrlFile.Strings, mtrlFile.FileHeader.ShaderPackageNameOffset);
        var texPaths = ReadMtrlTexturePaths(mtrlFile);
        var preserveBc1Alpha = IsEyeBrowOrLashMaterial(shortMatName, shaderPack);

        string? diffusePath = null;
        string? samplerDiffusePath = null;
        string? idPath = null;
        string? maskPath = null;
        string? normalPath = null;
        string? fallbackPath = null;

        // Pass 1: Use explicit DX11 Samplers when present
        if (mtrlFile.Samplers is not null)
        {
            foreach (var s in mtrlFile.Samplers)
            {
                if (s.TextureIndex >= texPaths.Count)
                    continue;
                var p = NormalizeAssetPath(texPaths[s.TextureIndex]);
                if (string.IsNullOrWhiteSpace(p) || p.Contains("/dummy", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (s.SamplerId is SamplerDiffuseId or SamplerColorMap0Id or SamplerColorMap1Id && !IsNonDiffuseTexturePath(p))
                {
                    diffusePath ??= p;
                    samplerDiffusePath ??= p;
                }
                else if (s.SamplerId == SamplerIndexId || p.EndsWith("_id.tex", StringComparison.OrdinalIgnoreCase))
                    idPath ??= p;
                else if (s.SamplerId == SamplerMaskId || p.EndsWith("_m.tex", StringComparison.OrdinalIgnoreCase) || p.EndsWith("_mask.tex", StringComparison.OrdinalIgnoreCase))
                    maskPath ??= p;
                else if (p.EndsWith("_n.tex", StringComparison.OrdinalIgnoreCase) || p.EndsWith("_norm.tex", StringComparison.OrdinalIgnoreCase))
                    normalPath ??= p;
                else if (!IsNonDiffuseSampler(s.SamplerId) && !IsNonDiffuseTexturePath(p))
                    fallbackPath ??= p;
            }
        }

        // Pass 2: Check texture filename conventions across all TextureOffsets
        foreach (var raw in texPaths)
        {
            var p = NormalizeAssetPath(raw);
            if (string.IsNullOrWhiteSpace(p) || p.Contains("/dummy", StringComparison.OrdinalIgnoreCase))
                continue;
            if (IsExplicitDiffusePath(p))
                diffusePath ??= p;
            else if (p.EndsWith("_id.tex", StringComparison.OrdinalIgnoreCase))
                idPath ??= p;
            else if (p.EndsWith("_m.tex", StringComparison.OrdinalIgnoreCase) || p.EndsWith("_mask.tex", StringComparison.OrdinalIgnoreCase))
                maskPath ??= p;
            else if (p.EndsWith("_n.tex", StringComparison.OrdinalIgnoreCase) || p.EndsWith("_norm.tex", StringComparison.OrdinalIgnoreCase))
                normalPath ??= p;
            else if (!IsNonDiffuseTexturePath(p))
                fallbackPath ??= p;
        }

        if (!string.IsNullOrEmpty(diffusePath))
        {
            var texFile = LoadFileWithPenumbra<TexFile>(diffusePath, objectIdx);
            if (texFile is not null && TryDecodeTex(texFile, out var bmp, preserveBc1Alpha))
            {
                bmp = PostProcessMaterialBitmap(bmp, shortMatName, shaderPack, isFromMask: false, slotKind);
                return (bmp, shortMatName, Path.GetFileName(diffusePath), shaderPack);
            }
        }

        // If an active mod payload supplies a direct diffuse/albedo texture mapped into fallbackPath (without _d suffix), prefer it before vanilla _id.tex
        var fallbackIsFromPayload = !string.IsNullOrEmpty(fallbackPath) && TryResolveActivePayloadPath(fallbackPath, out _);
        if (fallbackIsFromPayload || (!string.IsNullOrEmpty(samplerDiffusePath) && string.IsNullOrEmpty(idPath)))
        {
            var customPath = fallbackIsFromPayload ? fallbackPath! : samplerDiffusePath!;
            var texFile = LoadFileWithPenumbra<TexFile>(customPath, objectIdx);
            if (texFile is not null && TryDecodeTex(texFile, out var bmp, preserveBc1Alpha))
            {
                bmp = PostProcessMaterialBitmap(bmp, shortMatName, shaderPack, isFromMask: false, slotKind);
                return (bmp, shortMatName, Path.GetFileName(customPath), shaderPack);
            }
        }

        if (!string.IsNullOrEmpty(idPath))
        {
            var idTex = LoadFileWithPenumbra<TexFile>(idPath, objectIdx);
            if (idTex is not null && TryDecodeIdWithMtrlColorSet(idTex, mtrlFile, shortMatName, shaderPack, out var bmp))
                return (bmp, shortMatName, $"{Path.GetFileName(idPath)} + ColorSet", shaderPack);
        }

        if (!string.IsNullOrEmpty(fallbackPath))
        {
            var texFile = LoadFileWithPenumbra<TexFile>(fallbackPath, objectIdx);
            if (texFile is not null && TryDecodeTex(texFile, out var bmp, preserveBc1Alpha))
            {
                bmp = PostProcessMaterialBitmap(bmp, shortMatName, shaderPack, isFromMask: false, slotKind);
                return (bmp, shortMatName, Path.GetFileName(fallbackPath), shaderPack);
            }
        }

        var isHairMat = slotKind == ClothSlotKind.Hair ||
                        shaderPack.StartsWith("hair", StringComparison.OrdinalIgnoreCase) ||
                        shortMatName.Contains("hir", StringComparison.OrdinalIgnoreCase);

        if (!string.IsNullOrEmpty(maskPath) && (IsEyeBrowOrLashMaterial(shortMatName, shaderPack) || isHairMat))
        {
            var texFile = LoadFileWithPenumbra<TexFile>(maskPath, objectIdx);
            if (texFile is not null && TryDecodeTex(texFile, out var bmp, preserveBc1Alpha: IsEyeBrowOrLashMaterial(shortMatName, shaderPack)))
            {
                bmp = PostProcessMaterialBitmap(bmp, shortMatName, shaderPack, isFromMask: true, slotKind);
                return (bmp, shortMatName, Path.GetFileName(maskPath), shaderPack);
            }
        }

        if (isHairMat && !string.IsNullOrEmpty(normalPath))
        {
            var normTex = LoadFileWithPenumbra<TexFile>(normalPath, objectIdx);
            if (normTex is not null && TryDecodeTex(normTex, out var nBmp, preserveBc1Alpha: false))
            {
                nBmp = BuildHairAlbedoFromNormalMap(nBmp);
                return (nBmp, shortMatName, $"{Path.GetFileName(normalPath)} (Hair Strands)", shaderPack);
            }
        }

        return (CreateClayTexture(), shortMatName, "(No diffuse .tex)", shaderPack);
    }

    private static TextureBitmap BuildHairAlbedoFromNormalMap(TextureBitmap nBmp)
    {
        var rgba = new byte[nBmp.Rgba.Length];
        for (var i = 0; i < nBmp.Rgba.Length; i += 4)
        {
            var nx = nBmp.Rgba[i] / 255f;
            var ny = nBmp.Rgba[i + 1] / 255f;
            var nz = nBmp.Rgba[i + 2] / 255f;
            var a = nBmp.Rgba[i + 3];
            var strand = Math.Clamp(0.50f + 0.35f * nz + 0.15f * (nx - ny), 0.28f, 1.15f);
            rgba[i] = (byte)Math.Clamp((int)(88 * strand), 0, 255);
            rgba[i + 1] = (byte)Math.Clamp((int)(70 * strand), 0, 255);
            rgba[i + 2] = (byte)Math.Clamp((int)(64 * strand), 0, 255);
            rgba[i + 3] = a;
        }
        return new TextureBitmap(nBmp.Width, nBmp.Height, rgba);
    }

    private static bool IsEyeBrowOrLashMaterial(string mtrlName, string shaderPack) =>
        mtrlName.Contains("etc", StringComparison.OrdinalIgnoreCase) ||
        mtrlName.Contains("_fac_b", StringComparison.OrdinalIgnoreCase) ||
        mtrlName.Contains("_fac_c", StringComparison.OrdinalIgnoreCase) ||
        shaderPack.Contains("tattoo", StringComparison.OrdinalIgnoreCase);

    private static bool IsSkinMaterial(string mtrlName, string shaderPack) =>
        shaderPack.StartsWith("skin", StringComparison.OrdinalIgnoreCase) ||
        mtrlName.Contains("_fac_a", StringComparison.OrdinalIgnoreCase) ||
        (mtrlName.Contains("b0001", StringComparison.OrdinalIgnoreCase) && !mtrlName.Contains("bibo", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Cleans up FFXIV shader-packed facial cards (_etc eyebrows/eyelashes which store salmon/cyan channel weights
    /// rather than finished albedo), preserves hair mask readability, and keeps closed skin opaque.
    /// </summary>
    private static TextureBitmap PostProcessMaterialBitmap(
        TextureBitmap src,
        string mtrlName,
        string shaderPack,
        bool isFromMask,
        ClothSlotKind slotKind = ClothSlotKind.Body)
    {
        var isEyeOrBrow = IsEyeBrowOrLashMaterial(mtrlName, shaderPack);
        var isIriOrEye = mtrlName.Contains("iri", StringComparison.OrdinalIgnoreCase) ||
                         mtrlName.Contains("eye", StringComparison.OrdinalIgnoreCase);

        if (slotKind == ClothSlotKind.Face && !isEyeOrBrow && !isIriOrEye)
        {
            // Face skin textures never use alpha cutout in our preview; force opaque alpha=255
            var faceRgba = new byte[src.Rgba.Length];
            Buffer.BlockCopy(src.Rgba, 0, faceRgba, 0, src.Rgba.Length);
            for (var i = 3; i < faceRgba.Length; i += 4)
                faceRgba[i] = 255;
            return new TextureBitmap(src.Width, src.Height, faceRgba);
        }

        var isHair = slotKind == ClothSlotKind.Hair ||
                     shaderPack.StartsWith("hair", StringComparison.OrdinalIgnoreCase) ||
                     mtrlName.Contains("hir", StringComparison.OrdinalIgnoreCase);

        if (isHair && isFromMask)
        {
            var hairRgba = new byte[src.Rgba.Length];
            for (var i = 0; i < src.Rgba.Length; i += 4)
            {
                var r = src.Rgba[i];
                var g = src.Rgba[i + 1];
                var b = src.Rgba[i + 2];
                var shade = 0.45f + (r / 255f) * 0.55f;
                hairRgba[i] = (byte)Math.Clamp((int)(84 * shade), 0, 255);
                hairRgba[i + 1] = (byte)Math.Clamp((int)(68 * shade), 0, 255);
                hairRgba[i + 2] = (byte)Math.Clamp((int)(62 * shade), 0, 255);
                hairRgba[i + 3] = Math.Max(g, Math.Max(b, src.Rgba[i + 3]));
            }
            return new TextureBitmap(src.Width, src.Height, hairRgba);
        }

        var isEtc = isEyeOrBrow && !isIriOrEye;
        if (!isEtc)
            return src;

        var rgba = new byte[src.Rgba.Length];
        for (var i = 0; i < src.Rgba.Length; i += 4)
        {
            var r = src.Rgba[i];
            var g = src.Rgba[i + 1];
            var b = src.Rgba[i + 2];
            var a = src.Rgba[i + 3];

            if (isFromMask)
            {
                var luma = Math.Max(r, Math.Max(g, b));
                rgba[i] = 44;
                rgba[i + 1] = 34;
                rgba[i + 2] = 30;
                rgba[i + 3] = a < 250 ? a : luma;
                continue;
            }

            // Remap salmon/pink eyebrow channel masks & cyan/teal eyelash channel masks into natural hair/lash colors
            if (r > g + 35 && r > b + 35)
            {
                rgba[i] = 92;
                rgba[i + 1] = 66;
                rgba[i + 2] = 52;
                rgba[i + 3] = a;
            }
            else if (g > r + 35 && b > r + 35)
            {
                rgba[i] = 34;
                rgba[i + 1] = 28;
                rgba[i + 2] = 28;
                rgba[i + 3] = a;
            }
            else
            {
                rgba[i] = r;
                rgba[i + 1] = g;
                rgba[i + 2] = b;
                rgba[i + 3] = a;
            }
        }

        return new TextureBitmap(src.Width, src.Height, rgba);
    }

    private static List<string> ReadMtrlTexturePaths(MtrlFile mtrl)
    {
        var list = new List<string>();
        foreach (var off in mtrl.TextureOffsets)
        {
            var s = ReadNullTerminated(mtrl.Strings, off.Offset);
            list.Add(s);
        }
        return list;
    }

    private bool TryDecodeIdWithMtrlColorSet(
        TexFile idTex,
        MtrlFile mtrl,
        string mtrlName,
        string shaderPack,
        out TextureBitmap bitmap)
    {
        var dataSize = (int)mtrl.FileHeader.DataSetSize;
        if (dataSize <= 0)
        {
            bitmap = null!;
            return false;
        }

        var colorTableOffset = 16 +
            (mtrl.FileHeader.TextureCount + mtrl.FileHeader.UvSetCount + mtrl.FileHeader.ColorSetCount) * 4 +
            mtrl.FileHeader.StringTableSize +
            mtrl.FileHeader.AdditionalDataSize;

        Half[] halfs;
        if (colorTableOffset >= 16 && colorTableOffset + dataSize <= mtrl.DataSpan.Length)
        {
            var halfCount = dataSize / 2;
            halfs = new Half[halfCount];
            var csSpan = mtrl.DataSpan.Slice(colorTableOffset, halfCount * 2);
            for (var i = 0; i < halfCount; i++)
                halfs[i] = BitConverter.UInt16BitsToHalf(System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(csSpan.Slice(i * 2, 2)));
        }
        else
        {
            var count = Math.Min(256, dataSize / 2);
            halfs = new Half[count];
            fixed (ushort* p = mtrl.ColorSetInfo.Data)
            {
                for (var i = 0; i < count; i++)
                    halfs[i] = BitConverter.UInt16BitsToHalf(p[i]);
            }
        }

        return TryDecodeIdWithColorTable(idTex, halfs, mtrlName, shaderPack, out bitmap);
    }

    private bool TryDecodeIdWithColorTable(
        TexFile idTex,
        ReadOnlySpan<Half> colorTable,
        string mtrlName,
        string shaderPack,
        out TextureBitmap bitmap)
    {
        bitmap = null!;
        if (!TryDecodeTex(idTex, out var idBmp))
            return false;

        var rows = colorTable.Length >= 512 ? 32 : 16;
        var stride = colorTable.Length >= 1024 ? 32 : 16;
        var isSkin = IsSkinMaterial(mtrlName, shaderPack);
        var isHair = shaderPack.StartsWith("hair", StringComparison.OrdinalIgnoreCase) || mtrlName.Contains("hir", StringComparison.OrdinalIgnoreCase);

        var rowRgb = new (byte R, byte G, byte B)[rows];
        for (var r = 0; r < rows; r++)
        {
            var baseIdx = r * stride;
            if (baseIdx + 2 < colorTable.Length)
            {
                var cr = Math.Clamp((float)colorTable[baseIdx], 0f, 1f);
                var cg = Math.Clamp((float)colorTable[baseIdx + 1], 0f, 1f);
                var cb = Math.Clamp((float)colorTable[baseIdx + 2], 0f, 1f);

                // Skin / hair materials sometimes leave ColorSet Diffuse at 0 because game shader supplies Customize skin/hair color
                if (cr + cg + cb < 0.015f)
                {
                    if (isSkin) { cr = 0.78f; cg = 0.54f; cb = 0.44f; }
                    else if (isHair) { cr = 0.24f; cg = 0.16f; cb = 0.12f; }
                }

                rowRgb[r] = (
                    (byte)(MathF.Pow(cr, 1f / 2.2f) * 255f),
                    (byte)(MathF.Pow(cg, 1f / 2.2f) * 255f),
                    (byte)(MathF.Pow(cb, 1f / 2.2f) * 255f)
                );
            }
            else
            {
                rowRgb[r] = (200, 205, 212);
            }
        }

        var w = idBmp.Width;
        var h = idBmp.Height;
        var rgba = new byte[w * h * 4];
        for (var i = 0; i < w * h * 4; i += 4)
        {
            var rawR = idBmp.Rgba[i];
            var rowIdx = rows == 32
                ? Math.Clamp((rawR * 31 + 127) / 255, 0, 31)
                : Math.Clamp((rawR * 15 + 127) / 255, 0, 15);
            var (rr, gg, bb) = rowRgb[rowIdx];
            rgba[i] = rr;
            rgba[i + 1] = gg;
            rgba[i + 2] = bb;
            rgba[i + 3] = 255;
        }
        bitmap = new TextureBitmap(w, h, rgba);
        return true;
    }

    public static bool TryDecodeRawTexBytes(byte[] rawBytes, out TextureBitmap bitmap, bool preserveBc1Alpha = false)
    {
        bitmap = null!;
        if (rawBytes.Length < 80)
            return false;

        var fmt = (TexFile.TextureFormat)System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(rawBytes.AsSpan(4, 4));
        var w = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(rawBytes.AsSpan(8, 2));
        var h = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(rawBytes.AsSpan(10, 2));
        var depth = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(rawBytes.AsSpan(12, 2));
        var mipCount = rawBytes[14];
        if (w <= 0 || h <= 0)
            return false;

        var selectedMip = 0;
        var mipW = w;
        var mipH = h;
        var start = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(rawBytes.AsSpan(0x1C, 4));
        var end = rawBytes.Length;

        if (depth <= 1 && mipCount is > 1 and <= 13 && (w > 512 || h > 512))
        {
            for (var m = 1; m < mipCount; m++)
            {
                var mw = Math.Max(1, w >> m);
                var mh = Math.Max(1, h >> m);
                var mOff = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(rawBytes.AsSpan(0x1C + m * 4, 4));
                if (mOff < 80 || mOff >= rawBytes.Length)
                    break;
                if (mw <= 512 && mh <= 512 && mw >= 64 && mh >= 64)
                {
                    selectedMip = m;
                    mipW = mw;
                    mipH = mh;
                    start = mOff;
                    if (m + 1 < mipCount)
                    {
                        var nextOff = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(rawBytes.AsSpan(0x1C + (m + 1) * 4, 4));
                        if (nextOff > start && nextOff <= rawBytes.Length)
                            end = nextOff;
                    }
                    break;
                }
            }
        }

        if (start < 80 || start >= rawBytes.Length)
            start = 80;
        if (end <= start)
            end = rawBytes.Length;

        var surfaceData = rawBytes.AsSpan(start, end - start);
        if (selectedMip > 0 && surfaceData.Length < EstimateMinMipBytes(fmt, mipW, mipH))
        {
            var off0 = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(rawBytes.AsSpan(0x1C, 4));
            start = off0 >= 80 && off0 < rawBytes.Length ? off0 : 80;
            surfaceData = rawBytes.AsSpan(start);
            mipW = w;
            mipH = h;
        }

        return TryDecodeTexPixels(fmt, mipW, mipH, surfaceData, out bitmap, preserveBc1Alpha);
    }

    private bool TryDecodeTex(TexFile texFile, out TextureBitmap bitmap, bool preserveBc1Alpha = false)
    {
        var w = (int)texFile.Header.Width;
        var h = (int)texFile.Header.Height;
        if (w <= 0 || h <= 0)
        {
            bitmap = null!;
            return false;
        }

        var (mipW, mipH, surfaceData) = GetOptimalMipBytes(texFile, w, h);
        return TryDecodeTexPixels(texFile.Header.Format, mipW, mipH, surfaceData, out bitmap, preserveBc1Alpha, _bcDecoder);
    }

    private static int EstimateMinMipBytes(TexFile.TextureFormat fmt, int w, int h)
    {
        var bw = Math.Max(1, (w + 3) / 4);
        var bh = Math.Max(1, (h + 3) / 4);
        return fmt switch
        {
            TexFile.TextureFormat.B8G8R8A8 or TexFile.TextureFormat.B8G8R8X8 => w * h * 4,
            TexFile.TextureFormat.B4G4R4A4 or TexFile.TextureFormat.B5G5R5A1 => w * h * 2,
            TexFile.TextureFormat.L8 or TexFile.TextureFormat.A8 => w * h,
            TexFile.TextureFormat.BC1 or TexFile.TextureFormat.DXT1 or TexFile.TextureFormat.BC4 => bw * bh * 8,
            TexFile.TextureFormat.BC2 or TexFile.TextureFormat.DXT3 or TexFile.TextureFormat.BC3 or TexFile.TextureFormat.DXT5 or TexFile.TextureFormat.BC5 or TexFile.TextureFormat.ATI2 or TexFile.TextureFormat.BC7 => bw * bh * 16,
            _ => 4,
        };
    }

    private static bool TryDecodeTexPixels(
        TexFile.TextureFormat fmt,
        int w,
        int h,
        ReadOnlySpan<byte> surfaceData,
        out TextureBitmap bitmap,
        bool preserveBc1Alpha,
        BcDecoder? sharedDecoder = null)
    {
        bitmap = null!;
        if (w <= 0 || h <= 0 || surfaceData.Length == 0)
            return false;

        byte[]? rgba = null;

        switch (fmt)
        {
            case TexFile.TextureFormat.B8G8R8A8:
            case TexFile.TextureFormat.B8G8R8X8:
            {
                if (surfaceData.Length >= w * h * 4)
                {
                    rgba = new byte[w * h * 4];
                    for (var i = 0; i < w * h * 4; i += 4)
                    {
                        rgba[i] = surfaceData[i + 2];
                        rgba[i + 1] = surfaceData[i + 1];
                        rgba[i + 2] = surfaceData[i];
                        rgba[i + 3] = fmt == TexFile.TextureFormat.B8G8R8X8 ? (byte)255 : surfaceData[i + 3];
                    }
                }
                break;
            }
            case TexFile.TextureFormat.B4G4R4A4:
            {
                if (surfaceData.Length >= w * h * 2)
                {
                    rgba = new byte[w * h * 4];
                    for (int p = 0, s = 0; p < w * h * 4; p += 4, s += 2)
                    {
                        ushort v = (ushort)(surfaceData[s] | (surfaceData[s + 1] << 8));
                        rgba[p] = (byte)(((v >> 8) & 0xF) * 17);
                        rgba[p + 1] = (byte)(((v >> 4) & 0xF) * 17);
                        rgba[p + 2] = (byte)((v & 0xF) * 17);
                        rgba[p + 3] = (byte)(((v >> 12) & 0xF) * 17);
                    }
                }
                break;
            }
            case TexFile.TextureFormat.B5G5R5A1:
            {
                if (surfaceData.Length >= w * h * 2)
                {
                    rgba = new byte[w * h * 4];
                    for (int p = 0, s = 0; p < w * h * 4; p += 4, s += 2)
                    {
                        ushort v = (ushort)(surfaceData[s] | (surfaceData[s + 1] << 8));
                        rgba[p] = (byte)(((v >> 10) & 0x1F) * 255 / 31);
                        rgba[p + 1] = (byte)(((v >> 5) & 0x1F) * 255 / 31);
                        rgba[p + 2] = (byte)((v & 0x1F) * 255 / 31);
                        rgba[p + 3] = (byte)((v & 0x8000) != 0 ? 255 : 0);
                    }
                }
                break;
            }
            case TexFile.TextureFormat.L8:
            case TexFile.TextureFormat.A8:
            {
                if (surfaceData.Length >= w * h)
                {
                    rgba = new byte[w * h * 4];
                    for (var i = 0; i < w * h; i++)
                    {
                        var val = surfaceData[i];
                        var o = i * 4;
                        rgba[o] = val;
                        rgba[o + 1] = val;
                        rgba[o + 2] = val;
                        rgba[o + 3] = fmt == TexFile.TextureFormat.A8 ? val : (byte)255;
                    }
                }
                break;
            }
            default:
            {
                var bcFmt = fmt switch
                {
                    TexFile.TextureFormat.BC1 or TexFile.TextureFormat.DXT1 =>
                        preserveBc1Alpha ? CompressionFormat.Bc1WithAlpha : CompressionFormat.Bc1,
                    TexFile.TextureFormat.BC2 or TexFile.TextureFormat.DXT3 => CompressionFormat.Bc2,
                    TexFile.TextureFormat.BC3 or TexFile.TextureFormat.DXT5 => CompressionFormat.Bc3,
                    TexFile.TextureFormat.BC4 => CompressionFormat.Bc4,
                    TexFile.TextureFormat.BC5 or TexFile.TextureFormat.ATI2 => CompressionFormat.Bc5,
                    TexFile.TextureFormat.BC7 => CompressionFormat.Bc7,
                    _ => CompressionFormat.Unknown,
                };

                if (bcFmt != CompressionFormat.Unknown)
                {
                    var decoder = sharedDecoder ?? new BcDecoder();
                    var decoded = decoder.DecodeRaw(surfaceData.ToArray(), w, h, bcFmt);
                    rgba = new byte[decoded.Length * 4];
                    for (var i = 0; i < decoded.Length; i++)
                    {
                        var o = i * 4;
                        rgba[o] = decoded[i].r;
                        rgba[o + 1] = decoded[i].g;
                        rgba[o + 2] = decoded[i].b;
                        rgba[o + 3] = bcFmt == CompressionFormat.Bc4 ? decoded[i].r : decoded[i].a;
                    }
                }
                break;
            }
        }

        if (rgba is null)
            return false;

        while (w > 512 || h > 512)
        {
            var nw = Math.Max(1, w / 2);
            var nh = Math.Max(1, h / 2);
            var next = new byte[nw * nh * 4];
            for (var y = 0; y < nh; y++)
            {
                for (var x = 0; x < nw; x++)
                {
                    var sx = Math.Min(w - 1, x * 2);
                    var sy = Math.Min(h - 1, y * 2);
                    var s0 = (sy * w + sx) * 4;
                    var s1 = (sy * w + Math.Min(w - 1, sx + 1)) * 4;
                    var s2 = (Math.Min(h - 1, sy + 1) * w + sx) * 4;
                    var s3 = (Math.Min(h - 1, sy + 1) * w + Math.Min(w - 1, sx + 1)) * 4;
                    var d = (y * nw + x) * 4;
                    for (var c = 0; c < 4; c++)
                        next[d + c] = (byte)((rgba[s0 + c] + rgba[s1 + c] + rgba[s2 + c] + rgba[s3 + c]) >> 2);
                }
            }
            rgba = next;
            w = nw;
            h = nh;
        }

        bitmap = new TextureBitmap(w, h, rgba);
        return true;
    }

    private static (int MipW, int MipH, byte[] Bytes) GetOptimalMipBytes(TexFile texFile, int w, int h)
    {
        var full = texFile.DataSpan;
        var mipCount = Math.Clamp((int)texFile.Header.MipCount, 1, 13);
        var fmt = texFile.Header.Format;
        uint offset0;
        var mipW = w;
        var mipH = h;
        uint selectedOff;

        fixed (uint* ptr = texFile.Header.OffsetToSurface)
        {
            offset0 = ptr[0];
            selectedOff = offset0;
            var endOff = (uint)full.Length;

            if (texFile.Header.Depth <= 1 && mipCount > 1 && (w > 512 || h > 512))
            {
                for (var m = 1; m < mipCount; m++)
                {
                    var mw = Math.Max(1, w >> m);
                    var mh = Math.Max(1, h >> m);
                    var off = ptr[m];
                    if (off < 80 || off >= full.Length)
                        break;
                    if (mw <= 512 && mh <= 512 && mw >= 64 && mh >= 64)
                    {
                        var nextOff = m + 1 < mipCount ? ptr[m + 1] : (uint)full.Length;
                        var sliceLen = nextOff > off && nextOff <= full.Length ? (int)(nextOff - off) : full.Length - (int)off;
                        if (sliceLen >= EstimateMinMipBytes(fmt, mw, mh))
                        {
                            mipW = mw;
                            mipH = mh;
                            selectedOff = off;
                            endOff = nextOff > off && nextOff <= full.Length ? nextOff : (uint)full.Length;
                            return (mipW, mipH, full[(int)selectedOff..(int)endOff].ToArray());
                        }
                        break;
                    }
                }
            }
        }

        if (offset0 >= 80 && offset0 < full.Length)
            return (w, h, full[(int)offset0..].ToArray());

        return (w, h, texFile.ImageData);
    }

    private sealed record SubjectLandmarks(
        float TargetGroundY,
        float TargetNeckY,
        Vector3 TargetNeckCenter,
        float TargetShoulderHalfX);

    private readonly record struct RetargetTransform(
        float SrcGroundY,
        float SrcSpanY,
        float TargetGroundY,
        float ScaleX,
        float ScaleY,
        float ScaleZ,
        float NeckShiftX,
        float NeckShiftZ)
    {
        public Vector3 Apply(Vector3 p)
        {
            var t = Math.Clamp((p.Y - SrcGroundY) / SrcSpanY, 0f, 1.15f);
            return new Vector3(
                p.X * ScaleX + NeckShiftX * t,
                TargetGroundY + (p.Y - SrcGroundY) * ScaleY,
                p.Z * ScaleZ + NeckShiftZ * t);
        }
    }

    private static bool IsAppendageOrWingMesh(SkinnedSubmesh sub)
    {
        var n = $"{sub.Name} {sub.MaterialName} {sub.DisplayPartTag}".ToLowerInvariant();
        return n.Contains("wing") || n.Contains("hane") || n.Contains("tail") || n.Contains("sippo") || n.Contains("halo");
    }

    private static SubjectLandmarks MeasureSubjectLandmarks(
        List<SkinnedSubmesh> submeshes,
        Dictionary<string, Vector3>? restBoneWorld)
    {
        var faceMinY = float.MaxValue;
        var faceMaxY = float.MinValue;
        var faceMinX = float.MaxValue;
        var faceMaxX = float.MinValue;
        var neckSum = Vector3.Zero;
        var neckCount = 0;

        var headMinY = float.MaxValue;
        var headMaxY = float.MinValue;

        var groundMinY = float.MaxValue;
        var hasShoeOrLower = false;

        foreach (var sub in submeshes)
        {
            if (IsAppendageOrWingMesh(sub))
                continue;

            var isFaceSkin = sub.ClothSlot == ClothSlotKind.Face && !IsEyeBrowOrLashMaterial(sub.MaterialName, string.Empty);
            if (isFaceSkin)
            {
                foreach (ref readonly var v in sub.Vertices.AsSpan())
                {
                    if (v.Position.Y < faceMinY) faceMinY = v.Position.Y;
                    if (v.Position.Y > faceMaxY) faceMaxY = v.Position.Y;
                    if (v.Position.X < faceMinX) faceMinX = v.Position.X;
                    if (v.Position.X > faceMaxX) faceMaxX = v.Position.X;
                }
            }
            else if (sub.ClothSlot == ClothSlotKind.Head)
            {
                foreach (ref readonly var v in sub.Vertices.AsSpan())
                {
                    if (v.Position.Y < headMinY) headMinY = v.Position.Y;
                    if (v.Position.Y > headMaxY) headMaxY = v.Position.Y;
                }
            }

            if (sub.ClothSlot is ClothSlotKind.Shoes or ClothSlotKind.Bottoms or ClothSlotKind.Body)
            {
                foreach (ref readonly var v in sub.Vertices.AsSpan())
                {
                    if (v.Position.Y < groundMinY) groundMinY = v.Position.Y;
                    hasShoeOrLower = true;
                }
            }
        }

        // Compute neck ring XZ centroid from the lowest ~14% of Face skin vertices
        if (faceMinY < faceMaxY)
        {
            var neckBandTop = faceMinY + MathF.Max(0.02f, (faceMaxY - faceMinY) * 0.14f);
            foreach (var sub in submeshes)
            {
                if (sub.ClothSlot != ClothSlotKind.Face || IsEyeBrowOrLashMaterial(sub.MaterialName, string.Empty))
                    continue;
                foreach (ref readonly var v in sub.Vertices.AsSpan())
                {
                    if (v.Position.Y <= neckBandTop)
                    {
                        neckSum += v.Position;
                        neckCount++;
                    }
                }
            }
        }

        var targetGroundY = hasShoeOrLower && groundMinY < 0.45f ? groundMinY : 0f;
        if (restBoneWorld is not null &&
            restBoneWorld.TryGetValue("j_asi_c_l", out var ankleBone) &&
            ankleBone.Y < 0.35f)
        {
            targetGroundY = MathF.Max(-0.02f, ankleBone.Y - 0.065f);
        }

        float targetNeckY;
        var targetNeckCenter = Vector3.Zero;
        if (faceMinY < faceMaxY)
        {
            targetNeckY = faceMinY + 0.012f;
            targetNeckCenter = neckCount > 0 ? neckSum / neckCount : new Vector3(0f, targetNeckY, 0f);
            targetNeckCenter.Y = targetNeckY;
        }
        else if (restBoneWorld is not null && restBoneWorld.TryGetValue("j_kubi", out var kubiBone) && kubiBone.Y > targetGroundY + 0.35f)
        {
            targetNeckY = kubiBone.Y;
            targetNeckCenter = kubiBone;
        }
        else if (headMinY < headMaxY && headMinY > targetGroundY + 0.45f)
        {
            // Demihumans (e.g. Meteion) store head/circlet in Head slot without a separate Face mesh
            targetNeckY = MathF.Max(targetGroundY + 0.45f, headMinY - 0.10f);
            targetNeckCenter = new Vector3(0f, targetNeckY, 0f);
        }
        else
        {
            targetNeckY = targetGroundY + 1.36f;
            targetNeckCenter = new Vector3(0f, targetNeckY, 0f);
        }

        // Derive cohesive shoulder half-width: prefer skeleton clavicle/shoulder bone span, then face proportions
        float shoulderHalfX;
        if (restBoneWorld is not null &&
            restBoneWorld.TryGetValue("j_ude_a_l", out var armL) &&
            restBoneWorld.TryGetValue("j_ude_a_r", out var armR) &&
            MathF.Abs(armL.X - armR.X) > 0.14f)
        {
            shoulderHalfX = MathF.Abs(armL.X - armR.X) * 0.5f;
        }
        else
        {
            var spanY = MathF.Max(0.45f, targetNeckY - targetGroundY);
            var hRatio = spanY / 1.40f;
            var faceHalfW = faceMinX < faceMaxX ? (faceMaxX - faceMinX) * 0.5f : 0.07f;
            shoulderHalfX = Math.Clamp(MathF.Max(faceHalfW * 1.65f, 0.155f * hRatio), 0.11f, 0.24f);
        }

        return new SubjectLandmarks(targetGroundY, targetNeckY, targetNeckCenter, shoulderHalfX);
    }

    private static RetargetTransform? RetargetSubmeshesToSubjectLandmarks(List<SkinnedSubmesh> pieces, SubjectLandmarks lm)
    {
        if (pieces.Count == 0)
            return null;

        var srcMinY = float.MaxValue;
        var srcMaxY = float.MinValue;
        var srcTorsoMinY = float.MaxValue;
        var srcTorsoMaxY = float.MinValue;

        foreach (var sub in pieces)
        {
            foreach (ref readonly var v in sub.Vertices.AsSpan())
            {
                if (v.Position.Y < srcMinY) srcMinY = v.Position.Y;
                if (v.Position.Y > srcMaxY) srcMaxY = v.Position.Y;
                if (sub.ClothSlot is ClothSlotKind.Body or ClothSlotKind.Top)
                {
                    if (v.Position.Y < srcTorsoMinY) srcTorsoMinY = v.Position.Y;
                    if (v.Position.Y > srcTorsoMaxY) srcTorsoMaxY = v.Position.Y;
                }
            }
        }

        if (srcMinY >= srcMaxY)
            return null;

        // If only a top/chest/gloves were imported (not down to feet), keep source ground baseline at 0
        var effSrcMinY = srcMinY < 0.35f ? srcMinY : 0f;
        var effSrcNeckY = srcTorsoMaxY > effSrcMinY + 0.35f ? srcTorsoMaxY : srcMaxY;

        // Measure source neck ring center & source shoulder half-width at ~80-95% of neck height
        var neckBandLow = effSrcNeckY - 0.05f;
        var shoulderBandLow = effSrcMinY + (effSrcNeckY - effSrcMinY) * 0.78f;
        var shoulderBandHigh = effSrcMinY + (effSrcNeckY - effSrcMinY) * 0.94f;
        var srcNeckSum = Vector3.Zero;
        var srcNeckCount = 0;
        var srcShoulderMaxX = 0f;

        foreach (var sub in pieces)
        {
            foreach (ref readonly var v in sub.Vertices.AsSpan())
            {
                if (v.Position.Y >= neckBandLow && v.Position.Y <= effSrcNeckY + 0.05f)
                {
                    srcNeckSum += v.Position;
                    srcNeckCount++;
                }
                if (v.Position.Y >= shoulderBandLow && v.Position.Y <= shoulderBandHigh)
                {
                    var ax = MathF.Abs(v.Position.X);
                    if (ax > srcShoulderMaxX && ax < 0.34f)
                        srcShoulderMaxX = ax;
                }
            }
        }

        var srcNeckCenter = srcNeckCount > 0 ? srcNeckSum / srcNeckCount : new Vector3(0f, effSrcNeckY, 0f);
        var srcShoulderHalfX = srcShoulderMaxX > 0.08f ? srcShoulderMaxX * 0.86f : 0.16f;

        var targetSpanY = MathF.Max(0.42f, lm.TargetNeckY - lm.TargetGroundY);
        var srcSpanY = MathF.Max(0.42f, effSrcNeckY - effSrcMinY);
        var scaleY = Math.Clamp(targetSpanY / srcSpanY, 0.48f, 1.85f);
        var rawScaleX = Math.Clamp(lm.TargetShoulderHalfX / srcShoulderHalfX, 0.45f, 1.85f);
        var scaleX = Math.Clamp(rawScaleX, scaleY * 0.82f, scaleY * 1.12f);
        var scaleZ = (scaleX + scaleY) * 0.5f;

        var neckShiftX = lm.TargetNeckCenter.X - srcNeckCenter.X * scaleX;
        var neckShiftZ = lm.TargetNeckCenter.Z - srcNeckCenter.Z * scaleZ;

        var xform = new RetargetTransform(effSrcMinY, srcSpanY, lm.TargetGroundY, scaleX, scaleY, scaleZ, neckShiftX, neckShiftZ);

        foreach (var sub in pieces)
        {
            var verts = sub.Vertices;
            for (var vi = 0; vi < verts.Length; vi++)
                verts[vi].Position = xform.Apply(verts[vi].Position);
        }

        return xform;
    }

    private void DecodeImportedMdlBytesInto(
        List<SkinnedSubmesh> targetList,
        byte[] rawBytes,
        string virtualPath,
        ClothSlotKind fallbackSlot,
        int objectIdx,
        Func<string, int> ensureBone,
        string? labelOverride = null)
    {
        MdlFile? parsedMdl = null;
        var safeVirt = virtualPath.Contains('/', StringComparison.Ordinal)
            ? virtualPath
            : $"chara/human/c0201/obj/body/b0001/model/{Path.GetFileName(virtualPath)}";
        var tempFile = Path.Combine(Path.GetTempPath(), $"boneforge_imp_{Guid.NewGuid():N}.mdl");
        try
        {
            File.WriteAllBytes(tempFile, rawBytes);
            parsedMdl = dataManager.GameData.GetFileFromDisk<MdlFile>(tempFile, safeVirt);
        }
        catch
        {
            parsedMdl = null;
        }
        finally
        {
            try { File.Delete(tempFile); } catch { /* ignore */ }
        }

        if (parsedMdl is not null)
        {
            try
            {
                var model = new Model(parsedMdl, Model.ModelLod.High, 1);
                var mdlBoneNames = ReadMdlBoneNames(parsedMdl);
                var countBefore = targetList.Count;
                for (var meshIdx = 0; meshIdx < model.Meshes.Length; meshIdx++)
                {
                    var mesh = model.Meshes[meshIdx];
                    if (mesh.Vertices is null || mesh.Indices is null || mesh.Vertices.Length == 0 || mesh.Indices.Length == 0)
                        continue;
                    if (IsShadowOnlyMesh(mesh))
                        continue;

                    var (tex, mtrlName, texSource, shaderPack) = SafeResolveCatalogMeshTexture(
                        parsedMdl, safeVirt, meshIdx, 1, objectIdx, slotKind: fallbackSlot);

                    AddSkinnedSubmesh(
                        targetList,
                        mesh,
                        Path.GetFileNameWithoutExtension(safeVirt),
                        fallbackSlot,
                        mtrlName,
                        texSource,
                        shaderPack,
                        tex,
                        mdlBoneNames,
                        ensureBone,
                        labelOverride);
                }
                if (targetList.Count > countBefore)
                    return;
            }
            catch
            {
                // Fall back to direct binary decoder
            }
        }

        AddSubmeshesFromBinaryMdl(
            targetList,
            rawBytes,
            safeVirt,
            fallbackSlot,
            1,
            objectIdx,
            null,
            default,
            ensureBone,
            parsedMdl,
            labelOverride);
    }

    private void ApplyLiveBodyModToSubmeshes(
        List<SkinnedSubmesh> submeshes,
        Dictionary<string, Vector3>? restBoneWorld,
        Dictionary<string, string?>? boneParents,
        BodyModLiveOverride bodyMod,
        int objectIdx,
        Func<string, int> ensureBone)
    {
        if (submeshes.Count == 0)
            return;

        // 1. Sample skin tone & measure subject anatomical landmarks (excluding wings/tails) BEFORE replacing body meshes
        var (skinR, skinG, skinB) = SampleExistingSkinToneRgb(submeshes);
        var subjectLandmarks = MeasureSubjectLandmarks(submeshes, restBoneWorld);

        // 2. Decode Body Mod skin texture (imported .pmp .tex -> Penumbra/game human skin -> shaded fallback)
        var baseCode = string.IsNullOrWhiteSpace(bodyMod.HumanBaseCode) ? "c0201" : bodyMod.HumanBaseCode;
        var (skinTex, skinSource) = ResolveBodyModSkinTexture(bodyMod, baseCode, skinR, skinG, skinB, objectIdx);

        // 3. Decode any imported "Top"/equipment .mdl first so we know if the mod itself brings a complete Top/Body mesh
        var importedEquipLoaded = new List<SkinnedSubmesh>();
        if (bodyMod.Payload?.EquipmentMdlBytes is { Count: > 0 } equipMdls)
        {
            foreach (var kv in equipMdls)
            {
                var eqSlot = InferClothSlotFromPath(kv.Key, 1);
                DecodeImportedMdlBytesInto(importedEquipLoaded, kv.Value, kv.Key, eqSlot, objectIdx, ensureBone);
            }
        }

        // Also decode monolithic "body" key if present
        if (bodyMod.Payload?.SectionMdlBytes.TryGetValue("body", out var monoBodyBytes) == true && monoBodyBytes.Length >= 68)
        {
            DecodeImportedMdlBytesInto(
                importedEquipLoaded,
                monoBodyBytes,
                $"chara/human/{baseCode}/obj/body/b0001/model/{baseCode}b0001.mdl",
                ClothSlotKind.Body,
                objectIdx,
                ensureBone);
        }

        // 4. Load missing segmented Human body sections (Chest & Torso, Arms & Hands, Pelvis & Legs, Feet)
        var raceChain = GetRaceFallbackChain(baseCode, IsMaleHumanCode(baseCode) ? (byte)0 : (byte)1);

        var sectionDefs = new (string Key, string Label)[]
        {
            ("top", "Chest & Torso [b0001_top]"),
            ("glv", "Arms & Hands [b0001_glv]"),
            ("dwn", "Pelvis & Legs [b0001_dwn]"),
            ("sho", "Feet [b0001_sho]"),
        };

        var injectedSections = new List<SkinnedSubmesh>();
        var modHasEmbeddedTorso = importedEquipLoaded.Any(s =>
            s.ClothSlot == ClothSlotKind.Body &&
            s.Vertices.Any(v => v.Position.Y > 0.85f));

        foreach (var (secKey, secLabel) in sectionDefs)
        {
            var beforeCount = injectedSections.Count;
            if (bodyMod.Payload?.SectionMdlBytes.TryGetValue(secKey, out var customMdlBytes) == true &&
                customMdlBytes.Length >= 68)
            {
                var secPath = $"chara/human/{baseCode}/obj/body/b0001/model/{baseCode}b0001_{secKey}.mdl";
                DecodeImportedMdlBytesInto(injectedSections, customMdlBytes, secPath, ClothSlotKind.Body, objectIdx, ensureBone, secLabel);
            }

            if (injectedSections.Count == beforeCount && !(secKey == "top" && modHasEmbeddedTorso))
            {
                foreach (var rc in raceChain)
                {
                    var mdlPath = $"chara/human/{rc}/obj/body/b0001/model/{rc}b0001_{secKey}.mdl";
                    if (!AssetExists(mdlPath, objectIdx))
                        continue;
                    LoadSingleCatalogMdlInto(
                        injectedSections,
                        new CandidateMdl(mdlPath, ClothSlotKind.Body, 1, secLabel),
                        objectIdx,
                        ensureBone);
                    if (injectedSections.Count > beforeCount)
                        break;
                }
            }
        }

        // 5. Cohesively proportion ALL injected sections + ALL imported equipment ("Top", clothes, gloves)
        //    to match subject neck, shoulder width, and ground stature.
        var allToRetarget = new List<SkinnedSubmesh>(injectedSections.Count + importedEquipLoaded.Count);
        allToRetarget.AddRange(injectedSections);
        allToRetarget.AddRange(importedEquipLoaded);

        if (allToRetarget.Count == 0)
        {
            for (var i = 0; i < submeshes.Count; i++)
            {
                if (submeshes[i].ClothSlot != ClothSlotKind.Body ||
                    submeshes[i].DisplayPartTag is "Tail" or "Racial Ears")
                    continue;

                var old = submeshes[i];
                submeshes[i] = new SkinnedSubmesh
                {
                    Name = $"{old.Name} [{bodyMod.BodyModName}]",
                    DisplayPartTag = string.IsNullOrEmpty(old.DisplayPartTag) ? $"Body [{bodyMod.BodyModName}]" : old.DisplayPartTag,
                    ClothSlot = ClothSlotKind.Body,
                    MaterialName = $"mt_{baseCode}b0001 ({bodyMod.BodyModName})",
                    TextureSource = $"{skinSource} (Overwritten)",
                    Vertices = old.Vertices,
                    Indices = old.Indices,
                    Texture = skinTex,
                    DoubleSided = true,
                    AlphaClip = false,
                    AlphaBlend = false,
                };
            }
            return;
        }

        var bodyXform = RetargetSubmeshesToSubjectLandmarks(allToRetarget, subjectLandmarks);

        // 6. Replace/overwrite old vanilla ClothSlotKind.Body submeshes (preserving optional Tail / Racial Ears)
        submeshes.RemoveAll(s => s.ClothSlot == ClothSlotKind.Body && s.DisplayPartTag is not ("Tail" or "Racial Ears"));

        // Keep imported body/skin textures decoded from custom mod payloads, otherwise apply resolved Body Mod skin texture
        var hasPayloadCustomSkin = bodyMod.Payload?.ExtractedFilePathsByGamePath.Count > 0 &&
                                   (bodyMod.Payload.ExtractedFilePathsByGamePath.Keys.Any(k =>
                                       k.Contains(".tex", StringComparison.OrdinalIgnoreCase) ||
                                       k.Contains(".mtrl", StringComparison.OrdinalIgnoreCase)) ||
                                    bodyMod.Payload.SectionMdlBytes.Count > 0);
        for (var i = 0; i < injectedSections.Count; i++)
        {
            var sec = injectedSections[i];
            var isClothSub = sec.ClothSlot is not ClothSlotKind.Body;
            var hasImportedMatTex = hasPayloadCustomSkin &&
                                    !sec.TextureSource.StartsWith("(No ", StringComparison.OrdinalIgnoreCase) &&
                                    !sec.TextureSource.Contains("b0001_id.tex", StringComparison.OrdinalIgnoreCase);

            var partTag = !string.IsNullOrWhiteSpace(sec.DisplayPartTag) ? sec.DisplayPartTag : sec.Name;
            var replaced = new SkinnedSubmesh
            {
                Name = isClothSub ? sec.Name : $"{partTag} ({bodyMod.BodyModName})",
                DisplayPartTag = partTag,
                ClothSlot = sec.ClothSlot,
                MaterialName = isClothSub ? sec.MaterialName : $"{partTag} · {bodyMod.BodyModName}",
                TextureSource = isClothSub || hasImportedMatTex ? sec.TextureSource : $"{skinSource} (Overwritten)",
                Vertices = sec.Vertices,
                Indices = sec.Indices,
                Texture = isClothSub || hasImportedMatTex ? sec.Texture : skinTex,
                DoubleSided = true,
                AlphaClip = sec.AlphaClip,
                AlphaBlend = sec.AlphaBlend,
            };
            submeshes.Insert(Math.Min(i, submeshes.Count), replaced);
        }

        if (importedEquipLoaded.Count > 0)
        {
            var replacedSlots = importedEquipLoaded
                .Select(e => e.ClothSlot)
                .Where(sl => sl is ClothSlotKind.Top or ClothSlotKind.Gloves or ClothSlotKind.Bottoms or ClothSlotKind.Shoes
                                or ClothSlotKind.Head or ClothSlotKind.Face or ClothSlotKind.Hair or ClothSlotKind.Accessories or ClothSlotKind.Weapon)
                .Distinct()
                .ToHashSet();

            foreach (var sl in replacedSlots)
                submeshes.RemoveAll(s => s.ClothSlot == sl);

            foreach (var eq in importedEquipLoaded)
            {
                var useSkinFallback = eq.ClothSlot == ClothSlotKind.Body &&
                                      (eq.TextureSource.StartsWith("(No ", StringComparison.OrdinalIgnoreCase) ||
                                       eq.TextureSource.Contains("b0001_id.tex", StringComparison.OrdinalIgnoreCase));
                submeshes.Add(new SkinnedSubmesh
                {
                    Name = eq.Name,
                    DisplayPartTag = eq.DisplayPartTag,
                    ClothSlot = eq.ClothSlot,
                    MaterialName = eq.MaterialName,
                    TextureSource = useSkinFallback ? $"{skinSource} (Overwritten)" : eq.TextureSource,
                    Vertices = eq.Vertices,
                    Indices = eq.Indices,
                    Texture = useSkinFallback ? skinTex : eq.Texture,
                    DoubleSided = true,
                    AlphaClip = eq.AlphaClip,
                    AlphaBlend = eq.AlphaBlend,
                });
            }
        }

        // 7. Automatically ensure Smallclothes (e0000) outfit any unequipped Torso/Hands/Legs/Feet slots
        AppendHumanSmallclothesSlots(submeshes, subjectLandmarks, baseCode, objectIdx, ensureBone);

        // Overwrite core Human structural bones with the retargeted Human base .sklb using the exact same
        // transform applied to the Human body meshes, while keeping Demihuman-only appendage bones anchored cleanly.
        if (restBoneWorld is not null)
        {
            PopulateSklbRestBonesForPaths(
                [],
                null,
                baseCode,
                restBoneWorld,
                boneParents ?? new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase),
                objectIdx,
                subjectLandmarks,
                overwriteExisting: true,
                exactTransform: bodyXform);
        }
    }

    private void AppendHumanSmallclothesSlots(
        List<SkinnedSubmesh> submeshes,
        SubjectLandmarks lm,
        string baseCode,
        int objectIdx,
        Func<string, int> ensureBone)
    {
        var raceChain = GetRaceFallbackChain(baseCode, IsMaleHumanCode(baseCode) ? (byte)0 : (byte)1);
        var smallSlots = new (string Suffix, ClothSlotKind Slot, string Label)[]
        {
            ("top", ClothSlotKind.Top, "Smallclothes Top [e0000_top]"),
            ("glv", ClothSlotKind.Gloves, "Smallclothes Hands [e0000_glv]"),
            ("dwn", ClothSlotKind.Bottoms, "Smallclothes Legs [e0000_dwn]"),
            ("sho", ClothSlotKind.Shoes, "Smallclothes Feet [e0000_sho]"),
        };

        var loadedSmall = new List<SkinnedSubmesh>();
        foreach (var (suffix, slotKind, label) in smallSlots)
        {
            if (submeshes.Any(s => s.ClothSlot == slotKind))
                continue;

            foreach (var rc in raceChain)
            {
                var mdlPath = $"chara/equipment/e0000/model/{rc}e0000_{suffix}.mdl";
                if (!AssetExists(mdlPath, objectIdx))
                    continue;
                var before = loadedSmall.Count;
                LoadSingleCatalogMdlInto(loadedSmall, new CandidateMdl(mdlPath, slotKind, 1, label), objectIdx, ensureBone);
                if (loadedSmall.Count > before)
                    break;
            }
        }

        if (loadedSmall.Count == 0)
            return;

        RetargetSubmeshesToSubjectLandmarks(loadedSmall, lm);
        submeshes.AddRange(loadedSmall);
    }

    private bool ApplyGlamourerProfileToModel(
        List<SkinnedSubmesh> submeshes,
        GlamourerNpcProfile profile,
        SubjectLandmarks lm,
        string defaultHumanBase,
        int objectIdx,
        Func<string, int> ensureBone,
        Dictionary<string, Vector3>? restBoneWorld = null,
        Dictionary<string, string?>? boneParents = null)
    {
        if (!PenumbraGlamourerIpc.TryDecodeGlamourerDesign(profile.DesignData, out var designObj, out _) || designObj is null)
            return false;

        var appliedAny = false;
        var glamLoadedPaths = new List<string>();
        RetargetTransform? glamBodyTransform = null;
        var raceCode = string.IsNullOrWhiteSpace(defaultHumanBase) ? "c0201" : defaultHumanBase[..Math.Min(5, defaultHumanBase.Length)].ToLowerInvariant();
        if (!raceCode.StartsWith("c", StringComparison.OrdinalIgnoreCase))
            raceCode = "c0201";

        if (profile.ApplyCustomization && designObj["Customize"] is JObject cust)
        {
            static uint ReadCustUint(JObject obj, string key, uint fallback = 0)
            {
                var tok = obj[key];
                if (tok is JObject nested && nested["Value"] is { } vTok)
                    return vTok.Value<uint>();
                return tok is JValue jv && uint.TryParse(jv.ToString(), out var parsed) ? parsed : fallback;
            }

            var raceVal = ReadCustUint(cust, "Race");
            var clanVal = ReadCustUint(cust, "Clan");
            var genderVal = (byte)ReadCustUint(cust, "Gender", 1);
            var bodyTypeVal = (byte)ReadCustUint(cust, "BodyType", 1);
            if (raceVal > 0)
                raceCode = ResolveHumanRaceCode(raceVal, genderVal, clanVal, bodyTypeVal);

            var faceId = (byte)ReadCustUint(cust, "Face");
            var hairId = (byte)Math.Max(ReadCustUint(cust, "Hairstyle"), ReadCustUint(cust, "HairStyle"));
            var raceChain = GetRaceFallbackChain(raceCode, IsMaleHumanCode(raceCode) ? (byte)0 : (byte)1);

            if (faceId > 0)
            {
                var newFace = new List<SkinnedSubmesh>();
                foreach (var rc in raceChain)
                {
                    var p = $"chara/human/{rc}/obj/face/f{faceId:D4}/model/{rc}f{faceId:D4}_fac.mdl";
                    if (!AssetExists(p, objectIdx)) continue;
                    LoadSingleCatalogMdlInto(newFace, new CandidateMdl(p, ClothSlotKind.Face, 1, $"Glamourer Face f{faceId:D4}"), objectIdx, ensureBone);
                    if (newFace.Count > 0)
                    {
                        glamLoadedPaths.Add(p);
                        break;
                    }
                }
                if (newFace.Count > 0)
                {
                    RetargetSubmeshesToSubjectLandmarks(newFace, lm);
                    submeshes.RemoveAll(s => s.ClothSlot == ClothSlotKind.Face);
                    submeshes.AddRange(newFace);
                    appliedAny = true;
                }
            }

            if (hairId > 0)
            {
                var newHair = new List<SkinnedSubmesh>();
                foreach (var rc in raceChain)
                {
                    var p = $"chara/human/{rc}/obj/hair/h{hairId:D4}/model/{rc}h{hairId:D4}_hir.mdl";
                    if (!AssetExists(p, objectIdx)) continue;
                    LoadSingleCatalogMdlInto(newHair, new CandidateMdl(p, ClothSlotKind.Hair, 1, $"Glamourer Hair h{hairId:D4}"), objectIdx, ensureBone);
                    if (newHair.Count > 0)
                    {
                        glamLoadedPaths.Add(p);
                        break;
                    }
                }
                if (newHair.Count > 0)
                {
                    RetargetSubmeshesToSubjectLandmarks(newHair, lm);
                    submeshes.RemoveAll(s => s.ClothSlot == ClothSlotKind.Hair);
                    submeshes.AddRange(newHair);
                    appliedAny = true;
                }
            }
        }

        if (profile.ApplyEquipment && designObj["Equipment"] is JObject equip)
        {
            var slotDefs = new (string JsonKey, string Suffix, ClothSlotKind Slot, bool IsAcc, string Label)[]
            {
                ("Head", "met", ClothSlotKind.Head, false, "Glamourer Head"),
                ("Body", "top", ClothSlotKind.Top, false, "Glamourer Top"),
                ("Hands", "glv", ClothSlotKind.Gloves, false, "Glamourer Gloves"),
                ("Legs", "dwn", ClothSlotKind.Bottoms, false, "Glamourer Legs"),
                ("Feet", "sho", ClothSlotKind.Shoes, false, "Glamourer Feet"),
                ("Ears", "ear", ClothSlotKind.Accessories, true, "Glamourer Earrings"),
                ("Neck", "nek", ClothSlotKind.Accessories, true, "Glamourer Necklace"),
                ("Wrists", "wrs", ClothSlotKind.Accessories, true, "Glamourer Wrists"),
                ("RFinger", "rir", ClothSlotKind.Accessories, true, "Glamourer Right Ring"),
                ("LFinger", "ril", ClothSlotKind.Accessories, true, "Glamourer Left Ring"),
            };

            var itemSheet = dataManager.GetExcelSheet<Item>();
            var stainSheet = dataManager.GetExcelSheet<Stain>();
            var raceChain = GetRaceFallbackChain(raceCode, IsMaleHumanCode(raceCode) ? (byte)0 : (byte)1);
            var glamPieces = new List<SkinnedSubmesh>();
            var replacedSlots = new HashSet<ClothSlotKind>();

            foreach (var (jsonKey, suffix, slotKind, isAcc, label) in slotDefs)
            {
                if (equip[jsonKey] is not JObject slotObj)
                    continue;
                if (slotObj["Apply"]?.Value<bool>() == false)
                    continue;

                var itemId = slotObj["ItemId"]?.Value<uint>() ?? 0u;
                var stainId = slotObj["Stain"]?.Value<uint>() ?? slotObj["Stain1"]?.Value<uint>() ?? 0u;

                uint modelId = 0;
                var variant = 1;
                string itemLabel = label;

                if (itemId == 0 && !isAcc && slotKind != ClothSlotKind.Head)
                {
                    modelId = 0; // e0000 Smallclothes
                    variant = 1;
                    itemLabel = $"Smallclothes ({suffix})";
                }
                else if (itemId > 0 && itemSheet is not null && itemSheet.TryGetRow(itemId, out var itemRow))
                {
                    var packed = itemRow.ModelMain;
                    modelId = (uint)(packed & 0xFFFF);
                    variant = Math.Max(1, (int)((packed >> 16) & 0xFF));
                    var itemName = itemRow.Name.ExtractText();
                    if (!string.IsNullOrWhiteSpace(itemName))
                        itemLabel = itemName.Trim();
                }
                else
                {
                    continue;
                }

                var slotLoaded = new List<SkinnedSubmesh>();
                foreach (var rc in raceChain)
                {
                    var mdlPath = isAcc
                        ? $"chara/accessory/a{modelId:D4}/model/{rc}a{modelId:D4}_{suffix}.mdl"
                        : $"chara/equipment/e{modelId:D4}/model/{rc}e{modelId:D4}_{suffix}.mdl";
                    if (!AssetExists(mdlPath, objectIdx))
                        continue;
                    LoadSingleCatalogMdlInto(slotLoaded, new CandidateMdl(mdlPath, slotKind, variant, itemLabel), objectIdx, ensureBone);
                    if (slotLoaded.Count > 0)
                        break;
                }

                if (slotLoaded.Count > 0)
                {
                    if (stainId > 0 && stainSheet is not null && stainSheet.TryGetRow(stainId, out var stainRow))
                    {
                        var col = stainRow.Color;
                        var sr = ((col >> 16) & 0xFF) / 255f;
                        var sg = ((col >> 8) & 0xFF) / 255f;
                        var sb = (col & 0xFF) / 255f;
                        for (var k = 0; k < slotLoaded.Count; k++)
                        {
                            var piece = slotLoaded[k];
                            var tinted = MultiplyTintBitmap(piece.Texture, sr, sg, sb);
                            slotLoaded[k] = new SkinnedSubmesh
                            {
                                Name = piece.Name,
                                DisplayPartTag = $"{itemLabel} ({stainRow.Name.ExtractText()})",
                                ClothSlot = piece.ClothSlot,
                                MaterialName = piece.MaterialName,
                                TextureSource = $"{piece.TextureSource} + Dye",
                                Vertices = piece.Vertices,
                                Indices = piece.Indices,
                                Texture = tinted,
                                DoubleSided = piece.DoubleSided,
                                AlphaClip = piece.AlphaClip,
                                AlphaBlend = piece.AlphaBlend,
                            };
                        }
                    }

                    replacedSlots.Add(slotKind);
                    glamPieces.AddRange(slotLoaded);
                }
            }

            if (glamPieces.Count > 0)
            {
                glamBodyTransform = RetargetSubmeshesToSubjectLandmarks(glamPieces, lm);
                foreach (var sl in replacedSlots)
                {
                    if (sl != ClothSlotKind.Accessories)
                        submeshes.RemoveAll(s => s.ClothSlot == sl);
                }
                submeshes.AddRange(glamPieces);
                appliedAny = true;
            }
        }

        if (appliedAny && restBoneWorld is not null && boneParents is not null)
        {
            PopulateSklbRestBonesForPaths(
                glamLoadedPaths,
                null,
                raceCode,
                restBoneWorld,
                boneParents,
                objectIdx,
                lm,
                overwriteExisting: true,
                exactTransform: glamBodyTransform);
        }

        return appliedAny;
    }

    private static TextureBitmap MultiplyTintBitmap(TextureBitmap src, float tr, float tg, float tb)
    {
        var rgba = new byte[src.Rgba.Length];
        for (var i = 0; i < src.Rgba.Length; i += 4)
        {
            var r = src.Rgba[i];
            var g = src.Rgba[i + 1];
            var b = src.Rgba[i + 2];
            var lum = Math.Clamp((r * 0.299f + g * 0.587f + b * 0.114f) / 255f, 0.25f, 1.15f);
            rgba[i] = (byte)Math.Clamp((int)((r * 0.35f + lum * 255f * tr * 0.85f)), 0, 255);
            rgba[i + 1] = (byte)Math.Clamp((int)((g * 0.35f + lum * 255f * tg * 0.85f)), 0, 255);
            rgba[i + 2] = (byte)Math.Clamp((int)((b * 0.35f + lum * 255f * tb * 0.85f)), 0, 255);
            rgba[i + 3] = src.Rgba[i + 3];
        }
        return new TextureBitmap(src.Width, src.Height, rgba);
    }

    private (TextureBitmap Bitmap, string Source) ResolveBodyModSkinTexture(
        BodyModLiveOverride bodyMod,
        string baseCode,
        byte skinR,
        byte skinG,
        byte skinB,
        int objectIdx)
    {
        if (bodyMod.Payload?.RawSkinTexBytes is { Length: >= 80 } rawTex &&
            TryDecodeRawTexBytes(rawTex, out var importedBmp))
        {
            return (importedBmp, bodyMod.Payload.RawSkinTexSourceName ?? "Imported .tex");
        }

        // Check Penumbra or game human body materials to pull active installed Bibo+/Gen3/TBSE/YAS skin if available
        var mtrlCandidates = new[]
        {
            $"chara/human/{baseCode}/obj/body/b0001/material/v0001/mt_{baseCode}b0001_bibo.mtrl",
            $"chara/human/{baseCode}/obj/body/b0001/material/v0001/mt_{baseCode}b0001_a.mtrl",
            $"chara/human/c0201/obj/body/b0001/material/v0001/mt_c0201b0001_bibo.mtrl",
            $"chara/human/c0201/obj/body/b0001/material/v0001/mt_c0201b0001_a.mtrl",
        };

        foreach (var mPath in mtrlCandidates)
        {
            var mtrl = LoadFileWithPenumbra<MtrlFile>(mPath, objectIdx);
            if (mtrl is null) continue;
            var (bmp, _, texSrc, _) = DecodeFromMtrlFile(mtrl, Path.GetFileName(mPath), objectIdx, ClothSlotKind.Body);
            if (bmp.Width >= 32 && !texSrc.StartsWith("(No ", StringComparison.OrdinalIgnoreCase))
            {
                var tinted = TintAndSculptSkinTexture(bmp, skinR, skinG, skinB, bodyMod.Preset);
                return (tinted, $"{texSrc} ({bodyMod.BodyModName})");
            }
        }

        var sculpted = GenerateBodyModSkinTexture(skinR, skinG, skinB, bodyMod.Preset);
        return (sculpted, $"{bodyMod.BodyModName} Generated Skin");
    }

    private static (byte R, byte G, byte B) SampleExistingSkinToneRgb(List<SkinnedSubmesh> submeshes)
    {
        foreach (var targetSlot in new[] { ClothSlotKind.Face, ClothSlotKind.Body })
        {
            foreach (var sub in submeshes)
            {
                if (sub.ClothSlot != targetSlot) continue;
                if (IsEyeBrowOrLashMaterial(sub.MaterialName, string.Empty) ||
                    sub.MaterialName.Contains("iri", StringComparison.OrdinalIgnoreCase) ||
                    sub.MaterialName.Contains("eye", StringComparison.OrdinalIgnoreCase))
                    continue;

                var tex = sub.Texture;
                if (tex.Rgba.Length < 4 || tex.Width <= 4) continue;
                long rS = 0, gS = 0, bS = 0, n = 0;
                var total = tex.Rgba.Length / 4;
                var step = Math.Max(1, total / 256);
                for (var p = 0; p < total; p += step)
                {
                    var idx = p * 4;
                    if (tex.Rgba[idx + 3] < 128) continue;
                    var r = tex.Rgba[idx];
                    var g = tex.Rgba[idx + 1];
                    var b = tex.Rgba[idx + 2];
                    if (r + g + b < 60) continue;
                    rS += r; gS += g; bS += b; n++;
                }
                if (n > 0)
                    return ((byte)(rS / n), (byte)(gS / n), (byte)(bS / n));
            }
        }
        return (226, 184, 166);
    }

    private static TextureBitmap TintAndSculptSkinTexture(
        TextureBitmap src,
        byte skinR,
        byte skinG,
        byte skinB,
        BodyModProportionPreset preset)
    {
        // Measure average brightness of src and tint cleanly toward sampled complexion + subtle anatomical contour
        var w = src.Width;
        var h = src.Height;
        var rgba = new byte[src.Rgba.Length];
        var contour = preset switch
        {
            BodyModProportionPreset.Tbse => 0.14f,
            BodyModProportionPreset.Yas => 0.12f,
            BodyModProportionPreset.BiboPlus => 0.10f,
            _ => 0.08f,
        };

        for (var y = 0; y < h; y++)
        {
            var ny = y / (float)Math.Max(1, h - 1);
            for (var x = 0; x < w; x++)
            {
                var i = (y * w + x) * 4;
                var luma = (src.Rgba[i] * 0.299f + src.Rgba[i + 1] * 0.587f + src.Rgba[i + 2] * 0.114f) / 255f;
                var nx = (x / (float)Math.Max(1, w - 1) - 0.5f) * 2f;
                var modShade = Math.Clamp(0.84f + luma * 0.28f - MathF.Abs(nx) * contour + MathF.Sin(ny * MathF.PI) * contour * 0.5f, 0.55f, 1.15f);
                rgba[i] = (byte)Math.Clamp((int)(skinR * modShade), 0, 255);
                rgba[i + 1] = (byte)Math.Clamp((int)(skinG * modShade), 0, 255);
                rgba[i + 2] = (byte)Math.Clamp((int)(skinB * modShade), 0, 255);
                rgba[i + 3] = 255;
            }
        }
        return new TextureBitmap(w, h, rgba);
    }

    private static TextureBitmap GenerateBodyModSkinTexture(
        byte skinR,
        byte skinG,
        byte skinB,
        BodyModProportionPreset preset)
    {
        const int size = 128;
        var rgba = new byte[size * size * 4];
        var (warmShift, defStrength) = preset switch
        {
            BodyModProportionPreset.BiboPlus => (1.03f, 0.10f),
            BodyModProportionPreset.Yas => (1.01f, 0.12f),
            BodyModProportionPreset.Tbse => (0.98f, 0.15f),
            BodyModProportionPreset.Ivcs2 => (1.00f, 0.09f),
            _ => (1.02f, 0.08f),
        };

        for (var y = 0; y < size; y++)
        {
            var v = y / (float)(size - 1);
            for (var x = 0; x < size; x++)
            {
                var u = x / (float)(size - 1);
                var collar = MathF.Exp(-MathF.Pow((v - 0.22f) * 9f, 2f)) * 0.05f;
                var centerLine = MathF.Exp(-MathF.Pow((u - 0.5f) * 14f, 2f)) * defStrength * 0.45f;
                var sideAo = MathF.Pow(MathF.Abs(u - 0.5f) * 2f, 1.8f) * defStrength;
                var shade = Math.Clamp(1.02f + collar - centerLine - sideAo, 0.72f, 1.12f);

                var i = (y * size + x) * 4;
                rgba[i] = (byte)Math.Clamp((int)(skinR * shade * warmShift), 0, 255);
                rgba[i + 1] = (byte)Math.Clamp((int)(skinG * shade), 0, 255);
                rgba[i + 2] = (byte)Math.Clamp((int)(skinB * shade / warmShift), 0, 255);
                rgba[i + 3] = 255;
            }
        }
        return new TextureBitmap(size, size, rgba);
    }

    private static string[] ReadMdlBoneNames(MdlFile mdlFile)
    {
        var names = new string[mdlFile.BoneNameOffsets.Length];
        for (var i = 0; i < mdlFile.BoneNameOffsets.Length; i++)
            names[i] = ReadNullTerminated(mdlFile.Strings, (int)mdlFile.BoneNameOffsets[i]);
        return names;
    }

    private static (bool AlphaClip, bool AlphaBlend, bool DoubleSided) ComputeMaterialRenderFlags(
        ClothSlotKind slotKind,
        string mtrlName,
        string shaderPack,
        TextureBitmap tex)
    {
        var isEyeBrowOrLash = IsEyeBrowOrLashMaterial(mtrlName, shaderPack);
        var isEyeBall = mtrlName.Contains("iri", StringComparison.OrdinalIgnoreCase) ||
                        mtrlName.Contains("eye", StringComparison.OrdinalIgnoreCase);
        var isHair = slotKind == ClothSlotKind.Hair || mtrlName.Contains("hir", StringComparison.OrdinalIgnoreCase);
        var isClosedSkin = (slotKind == ClothSlotKind.Face && !isEyeBrowOrLash && !isEyeBall) ||
                           (slotKind == ClothSlotKind.Body &&
                            (mtrlName.Contains("b0001", StringComparison.OrdinalIgnoreCase) ||
                             shaderPack.StartsWith("skin", StringComparison.OrdinalIgnoreCase)));

        if (isClosedSkin)
        {
            // Keep face skin & body skin solid opaque and double-sided (z-buffer handles occlusion)
            // so custom Body Mod or NPC normals can never get backface-culled into floating parts.
            return (false, false, true);
        }

        // Sample texture alpha distribution to tell real cutout masks apart from unused zeroed/stray alpha
        var total = Math.Max(1, tex.Rgba.Length / 4);
        var step = Math.Max(1, total / 256);
        var sampled = 0;
        var transparentSamples = 0;
        var opaqueSamples = 0;
        for (var p = 0; p < total; p += step)
        {
            sampled++;
            var a = tex.Rgba[p * 4 + 3];
            if (a < 40) transparentSamples++;
            else if (a >= 160) opaqueSamples++;
        }

        var hasGenuineCutoutMask = transparentSamples >= Math.Max(6, sampled * 0.08f) &&
                                   opaqueSamples >= Math.Max(6, sampled * 0.12f);

        if (isEyeBrowOrLash)
        {
            // Only alpha-clip brows/lashes if the texture has visible opaque strokes; otherwise render solid
            var hasVisibleAlpha = opaqueSamples >= 3 || sampled - transparentSamples >= 4;
            return (hasVisibleAlpha && transparentSamples > 2, hasVisibleAlpha && transparentSamples > 2, true);
        }

        if (isHair)
            return (hasGenuineCutoutMask, hasGenuineCutoutMask, true);

        return (hasGenuineCutoutMask, false, true);
    }

    private static void AddSkinnedSubmesh(
        List<SkinnedSubmesh> submeshes,
        Mesh mesh,
        string baseName,
        ClothSlotKind slotKind,
        string mtrlName,
        string texSource,
        string shaderPack,
        TextureBitmap tex,
        string[] mdlBoneNames,
        Func<string, int> ensureBone,
        string? labelOverride = null)
    {
        var table = mesh.BoneTable ?? [];
        var skinnedVerts = new SkinnedVertex[mesh.Vertices.Length];

        for (var vi = 0; vi < mesh.Vertices.Length; vi++)
        {
            var mv = mesh.Vertices[vi];
            var pos = mv.Position.HasValue
                ? new Vector3(mv.Position.Value.X, mv.Position.Value.Y, mv.Position.Value.Z)
                : Vector3.Zero;
            var norm = mv.Normal ?? Vector3.UnitY;
            var uv = mv.UV.HasValue ? new Vector2(mv.UV.Value.X, mv.UV.Value.Y) : Vector2.Zero;
            var bw = mv.BlendWeights ?? new Vector4(1f, 0f, 0f, 0f);
            var bi = mv.BlendIndices ?? [0, 0, 0, 0];

            var wSum = bw.X + bw.Y + bw.Z + bw.W;
            if (wSum > 0.0001f)
                bw /= wSum;
            else
                bw = new Vector4(1f, 0f, 0f, 0f);

            int TryResolveBone(byte localIdx)
            {
                if (localIdx < table.Length)
                {
                    var globalBoneIdx = table[localIdx];
                    if (globalBoneIdx < mdlBoneNames.Length && !string.IsNullOrEmpty(mdlBoneNames[globalBoneIdx]))
                        return ensureBone(mdlBoneNames[globalBoneIdx]);
                }
                return -1;
            }

            var b0 = TryResolveBone(bi.Length > 0 ? bi[0] : (byte)0);
            var b1 = TryResolveBone(bi.Length > 1 ? bi[1] : (byte)0);
            var b2 = TryResolveBone(bi.Length > 2 ? bi[2] : (byte)0);
            var b3 = TryResolveBone(bi.Length > 3 ? bi[3] : (byte)0);
            var w0 = b0 >= 0 ? bw.X : 0f;
            var w1 = b1 >= 0 ? bw.Y : 0f;
            var w2 = b2 >= 0 ? bw.Z : 0f;
            var w3 = b3 >= 0 ? bw.W : 0f;
            var validSum = w0 + w1 + w2 + w3;
            if (validSum > 0.0001f)
            {
                var inv = 1f / validSum;
                w0 *= inv; w1 *= inv; w2 *= inv; w3 *= inv;
                var fallbackIdx = b0 >= 0 ? b0 : (b1 >= 0 ? b1 : (b2 >= 0 ? b2 : b3));
                if (b0 < 0) b0 = fallbackIdx;
                if (b1 < 0) b1 = fallbackIdx;
                if (b2 < 0) b2 = fallbackIdx;
                if (b3 < 0) b3 = fallbackIdx;
            }
            else
            {
                var rootIdx = ensureBone("n_root");
                b0 = b1 = b2 = b3 = rootIdx;
                w0 = 1f; w1 = w2 = w3 = 0f;
            }

            skinnedVerts[vi] = new SkinnedVertex
            {
                Position = pos,
                Normal = norm.LengthSquared() > 0.0001f ? Vector3.Normalize(norm) : Vector3.UnitY,
                UV = uv,
                Bone0 = b0,
                Bone1 = b1,
                Bone2 = b2,
                Bone3 = b3,
                Weight0 = w0,
                Weight1 = w1,
                Weight2 = w2,
                Weight3 = w3,
            };
        }

        var effectiveSlot = ClassifySubmeshSlot(slotKind, mtrlName, shaderPack, baseName);
        var (alphaClip, alphaBlend, doubleSided) = ComputeMaterialRenderFlags(effectiveSlot, mtrlName, shaderPack, tex);
        submeshes.Add(new SkinnedSubmesh
        {
            Name = $"{baseName} [Mesh {mesh.MeshIndex}]",
            DisplayPartTag = labelOverride ?? string.Empty,
            ClothSlot = effectiveSlot,
            MaterialName = string.IsNullOrEmpty(mtrlName) ? $"material_{mesh.MeshIndex}" : mtrlName,
            TextureSource = texSource,
            Vertices = skinnedVerts,
            Indices = mesh.Indices,
            Texture = tex,
            DoubleSided = doubleSided,
            AlphaClip = alphaClip,
            AlphaBlend = alphaBlend,
        });
    }

    private void AddSubmeshesFromBinaryMdl(
        List<SkinnedSubmesh> submeshes,
        byte[] rawBytes,
        string mdlPath,
        ClothSlotKind slotKind,
        int variantId,
        int objectIdx,
        ModelResourceHandle* mdlHandle,
        ReadOnlySpan<Pointer<FFXIVClientStructs.FFXIV.Client.Graphics.Render.Material>> liveMaterials,
        Func<string, int> ensureBone,
        MdlFile? preParsedMdl = null,
        string? labelOverride = null)
    {
        if (rawBytes.Length < 68)
            return;

        try
        {
            var span = rawBytes.AsSpan();
            var baseName = Path.GetFileNameWithoutExtension(mdlPath);

            if (preParsedMdl is not null && preParsedMdl.Lods.Length > 0 && preParsedMdl.Meshes.Length > 0)
            {
                var mdlBoneNames = ReadMdlBoneNames(preParsedMdl);
                var lod0 = preParsedMdl.Lods[0];
                var vtxBase = (int)(lod0.VertexDataOffset > 0 ? lod0.VertexDataOffset : preParsedMdl.FileHeader.VertexOffset[0]);
                var idxBase = (int)(lod0.IndexDataOffset > 0 ? lod0.IndexDataOffset : preParsedMdl.FileHeader.IndexOffset[0]);

                for (var mOff = 0; mOff < lod0.MeshCount; mOff++)
                {
                    var meshIdx = lod0.MeshIndex + mOff;
                    if (meshIdx < 0 || meshIdx >= preParsedMdl.Meshes.Length)
                        continue;

                    var mStruct = preParsedMdl.Meshes[meshIdx];
                    if (mStruct.VertexCount == 0 || mStruct.IndexCount == 0)
                        continue;

                    var decl = meshIdx < preParsedMdl.VertexDeclarations.Length
                        ? preParsedMdl.VertexDeclarations[meshIdx].VertexElements
                        : [];

                    var boneTable = mStruct.BoneTableIndex < preParsedMdl.BoneTables.Length
                        ? preParsedMdl.BoneTables[mStruct.BoneTableIndex].BoneIndex
                        : [];

                    var skinnedVerts = DecodeVerticesFromSpan(
                        span,
                        vtxBase,
                        mStruct.VertexCount,
                        mStruct.VertexBufferOffset,
                        mStruct.VertexBufferStride,
                        decl,
                        boneTable,
                        mdlBoneNames,
                        ensureBone);

                    var indices = DecodeIndicesFromSpan(span, idxBase, (int)mStruct.StartIndex, (int)mStruct.IndexCount);
                    var (tex, mtrlName, texSource, shaderPack) = objectIdx >= 0 && mdlHandle is not null
                        ? SafeResolveLiveMeshTexture(null, preParsedMdl, mdlPath, mdlHandle, liveMaterials, meshIdx, objectIdx, slotKind)
                        : SafeResolveCatalogMeshTexture(preParsedMdl, mdlPath, meshIdx, variantId, objectIdx, slotKind: slotKind);

                    var finalMat = string.IsNullOrEmpty(mtrlName) ? $"material_{meshIdx}" : mtrlName;
                    var effectiveSlot = ClassifySubmeshSlot(slotKind, finalMat, shaderPack, baseName);
                    var (alphaClip, alphaBlend, doubleSided) = ComputeMaterialRenderFlags(effectiveSlot, finalMat, shaderPack, tex);
                    submeshes.Add(new SkinnedSubmesh
                    {
                        Name = $"{baseName} [Mesh {meshIdx}]",
                        DisplayPartTag = labelOverride ?? string.Empty,
                        ClothSlot = effectiveSlot,
                        MaterialName = finalMat,
                        TextureSource = texSource,
                        Vertices = skinnedVerts,
                        Indices = indices,
                        Texture = tex,
                        DoubleSided = doubleSided,
                        AlphaClip = alphaClip,
                        AlphaBlend = alphaBlend,
                    });
                }
                return;
            }

            // Pure binary fallback when MdlFile itself couldn't be constructed by Lumina
            var pos = 0;
            uint ReadU32() { var v = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(rawBytes.AsSpan(pos)); pos += 4; return v; }
            ushort ReadU16() { var v = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(rawBytes.AsSpan(pos)); pos += 2; return v; }
            byte ReadU8() => rawBytes[pos++];

            _ = ReadU32();
            _ = ReadU32();
            _ = ReadU32();
            var vtxDeclCount = ReadU16();
            _ = ReadU16();
            var vtxOffsets = new[] { ReadU32(), ReadU32(), ReadU32() };
            var idxOffsets = new[] { ReadU32(), ReadU32(), ReadU32() };
            pos += 28;

            var decls = new List<(byte Stream, byte Offset, byte Type, byte Usage, byte UsageIndex)>[vtxDeclCount];
            for (var d = 0; d < vtxDeclCount; d++)
            {
                var list = new List<(byte, byte, byte, byte, byte)>();
                for (var e = 0; e < 17; e++)
                {
                    if (pos + 8 > span.Length) break;
                    var s = ReadU8();
                    var o = ReadU8();
                    var t = ReadU8();
                    var u = ReadU8();
                    var ui = ReadU8();
                    pos += 3;
                    if (s != 255)
                        list.Add((s, o, t, u, ui));
                }
                decls[d] = list;
            }

            if (pos + 8 > span.Length) return;
            _ = ReadU16();
            pos += 2;
            var stringSize = (int)ReadU32();
            if (pos + stringSize + 56 > span.Length) return;
            var stringsBuf = rawBytes[pos..(pos + stringSize)];
            pos += stringSize;

            pos += 4;
            var meshCount = ReadU16();
            var attrCount = ReadU16();
            var submeshCount = ReadU16();
            var materialCount = ReadU16();
            var boneCount = ReadU16();
            var boneTableCount = ReadU16();
            pos += 6;
            pos += 2;
            var elementIdCount = ReadU16();
            var terrainShadowMeshCount = ReadU8();
            var flags2 = ReadU8();
            pos += 10;
            var terrainShadowSubmeshCount = ReadU16();
            pos += 16;

            pos += elementIdCount * 32;
            var lodMeshIdx = 0;
            var lodMeshCount = (int)meshCount;
            var vtxBaseRaw = (int)vtxOffsets[0];
            var idxBaseRaw = (int)idxOffsets[0];
            for (var l = 0; l < 3; l++)
            {
                if (pos + 60 > span.Length) break;
                var mi = ReadU16();
                var mc = ReadU16();
                pos += 48;
                var lVtxOff = ReadU32();
                var lIdxOff = ReadU32();
                if (l == 0)
                {
                    lodMeshIdx = mi;
                    lodMeshCount = mc > 0 ? mc : meshCount;
                    if (lVtxOff > 0) vtxBaseRaw = (int)lVtxOff;
                    if (lIdxOff > 0) idxBaseRaw = (int)lIdxOff;
                }
            }

            if ((flags2 & 0x10) != 0)
                pos += 3 * 40;

            var rawMeshes = new (ushort VCount, uint ICount, ushort MatIdx, ushort BtIdx, uint StartIdx, uint[] Vbo, byte[] Stride)[meshCount];
            for (var m = 0; m < meshCount; m++)
            {
                if (pos + 36 > span.Length) break;
                var vc = ReadU16();
                pos += 2;
                var ic = ReadU32();
                var mat = ReadU16();
                pos += 4;
                var bt = ReadU16();
                var si = ReadU32();
                var vbo = new[] { ReadU32(), ReadU32(), ReadU32() };
                var st = new[] { ReadU8(), ReadU8(), ReadU8() };
                _ = ReadU8();
                rawMeshes[m] = (vc, ic, mat, bt, si, vbo, st);
            }

            pos += attrCount * 4;
            pos += terrainShadowMeshCount * 20;
            pos += submeshCount * 16;
            pos += terrainShadowSubmeshCount * 8;

            var matNames = new string[materialCount];
            for (var i = 0; i < materialCount && pos + 4 <= span.Length; i++)
                matNames[i] = ReadNullTerminated(stringsBuf, (int)ReadU32());

            var bNames = new string[boneCount];
            for (var i = 0; i < boneCount && pos + 4 <= span.Length; i++)
                bNames[i] = ReadNullTerminated(stringsBuf, (int)ReadU32());

            var boneTables = new ushort[boneTableCount][];
            for (var bt = 0; bt < boneTableCount; bt++)
            {
                if (pos + 132 > span.Length)
                {
                    boneTables[bt] = [];
                    continue;
                }
                var arr = new ushort[64];
                for (var k = 0; k < 64; k++) arr[k] = ReadU16();
                var bc = Math.Min((int)ReadU8(), 64);
                pos += 3;
                boneTables[bt] = arr[..bc];
            }

            for (var mOff = 0; mOff < lodMeshCount; mOff++)
            {
                var meshIdx = lodMeshIdx + mOff;
                if (meshIdx < 0 || meshIdx >= rawMeshes.Length) continue;
                var rm = rawMeshes[meshIdx];
                if (rm.VCount == 0 || rm.ICount == 0) continue;

                var elements = meshIdx < decls.Length
                    ? decls[meshIdx].Select(x => new Lumina.Data.Parsing.MdlStructs.VertexElement
                    {
                        Stream = x.Stream,
                        Offset = x.Offset,
                        Type = x.Type,
                        Usage = x.Usage,
                        UsageIndex = x.UsageIndex,
                    }).ToArray()
                    : [];

                var bt = rm.BtIdx < boneTables.Length ? boneTables[rm.BtIdx] : [];
                var verts = DecodeVerticesFromSpan(span, vtxBaseRaw, rm.VCount, rm.Vbo, rm.Stride, elements, bt, bNames, ensureBone);
                var indices = DecodeIndicesFromSpan(span, idxBaseRaw, (int)rm.StartIdx, (int)rm.ICount);
                var rawMtrlName = rm.MatIdx < matNames.Length ? matNames[rm.MatIdx] : $"material_{meshIdx}";

                var (tex, resolvedMatName, texSource, shaderPack) = objectIdx >= 0 && mdlHandle is not null
                    ? SafeResolveLiveMeshTexture(null, null, mdlPath, mdlHandle, liveMaterials, meshIdx, objectIdx, slotKind)
                    : SafeResolveCatalogMeshTexture(null, mdlPath, meshIdx, variantId, objectIdx, rawMtrlName, slotKind);

                if (string.IsNullOrEmpty(resolvedMatName) && !string.IsNullOrEmpty(rawMtrlName))
                    resolvedMatName = Path.GetFileName(rawMtrlName);

                var finalMat = string.IsNullOrEmpty(resolvedMatName) ? $"material_{meshIdx}" : resolvedMatName;
                var effectiveSlot = ClassifySubmeshSlot(slotKind, finalMat, shaderPack, baseName);
                var (alphaClip, alphaBlend, doubleSided) = ComputeMaterialRenderFlags(effectiveSlot, finalMat, shaderPack, tex);

                submeshes.Add(new SkinnedSubmesh
                {
                    Name = $"{baseName} [Mesh {meshIdx}]",
                    DisplayPartTag = labelOverride ?? string.Empty,
                    ClothSlot = effectiveSlot,
                    MaterialName = finalMat,
                    TextureSource = texSource,
                    Vertices = verts,
                    Indices = indices,
                    Texture = tex,
                    DoubleSided = doubleSided,
                    AlphaClip = alphaClip,
                    AlphaBlend = alphaBlend,
                });
            }
        }
        catch (Exception ex)
        {
            log.Debug($"AddSubmeshesFromBinaryMdl failed for '{mdlPath}': {ex.Message}");
        }
    }

    private static SkinnedVertex[] DecodeVerticesFromSpan(
        ReadOnlySpan<byte> span,
        int vtxBase,
        int vertexCount,
        uint[] vertexBufferOffset,
        byte[] vertexBufferStride,
        Lumina.Data.Parsing.MdlStructs.VertexElement[] decl,
        ushort[] boneTable,
        string[] mdlBoneNames,
        Func<string, int> ensureBone)
    {
        var verts = new SkinnedVertex[vertexCount];
        for (var vi = 0; vi < vertexCount; vi++)
        {
            var pos = Vector3.Zero;
            var norm = Vector3.UnitY;
            var uv = Vector2.Zero;
            var bw = new Vector4(1f, 0f, 0f, 0f);
            byte b0 = 0, b1 = 0, b2 = 0, b3 = 0;

            foreach (var el in decl)
            {
                if (el.Stream == 255 || el.Stream >= vertexBufferOffset.Length || el.Stream >= vertexBufferStride.Length)
                    continue;
                var stride = vertexBufferStride[el.Stream];
                if (stride == 0) continue;
                var off = vtxBase + (int)vertexBufferOffset[el.Stream] + vi * stride + el.Offset;
                if (off < 0 || off + 4 > span.Length) continue;

                var val = ReadVertexElement(span, off, el.Type);
                switch (el.Usage)
                {
                    case 0:
                        pos = new Vector3(val.X, val.Y, val.Z);
                        break;
                    case 1:
                    {
                        var sum = val.X + val.Y + val.Z + val.W;
                        bw = sum > 0.0001f ? val / sum : new Vector4(1f, 0f, 0f, 0f);
                        break;
                    }
                    case 2:
                        b0 = span[off];
                        b1 = off + 1 < span.Length ? span[off + 1] : (byte)0;
                        b2 = off + 2 < span.Length ? span[off + 2] : (byte)0;
                        b3 = off + 3 < span.Length ? span[off + 3] : (byte)0;
                        break;
                    case 3:
                    {
                        var n = new Vector3(val.X, val.Y, val.Z);
                        norm = n.LengthSquared() > 0.0001f ? Vector3.Normalize(n) : Vector3.UnitY;
                        break;
                    }
                    case 4 when el.UsageIndex == 0:
                        uv = new Vector2(val.X, val.Y);
                        break;
                }
            }

            int TryResolveBone(byte localIdx)
            {
                if (localIdx < boneTable.Length)
                {
                    var globalIdx = boneTable[localIdx];
                    if (globalIdx < mdlBoneNames.Length && !string.IsNullOrEmpty(mdlBoneNames[globalIdx]))
                        return ensureBone(mdlBoneNames[globalIdx]);
                }
                return -1;
            }

            var rb0 = TryResolveBone(b0);
            var rb1 = TryResolveBone(b1);
            var rb2 = TryResolveBone(b2);
            var rb3 = TryResolveBone(b3);
            var w0 = rb0 >= 0 ? bw.X : 0f;
            var w1 = rb1 >= 0 ? bw.Y : 0f;
            var w2 = rb2 >= 0 ? bw.Z : 0f;
            var w3 = rb3 >= 0 ? bw.W : 0f;
            var validSum = w0 + w1 + w2 + w3;
            if (validSum > 0.0001f)
            {
                var inv = 1f / validSum;
                w0 *= inv; w1 *= inv; w2 *= inv; w3 *= inv;
                var fallbackIdx = rb0 >= 0 ? rb0 : (rb1 >= 0 ? rb1 : (rb2 >= 0 ? rb2 : rb3));
                if (rb0 < 0) rb0 = fallbackIdx;
                if (rb1 < 0) rb1 = fallbackIdx;
                if (rb2 < 0) rb2 = fallbackIdx;
                if (rb3 < 0) rb3 = fallbackIdx;
            }
            else
            {
                var rootIdx = ensureBone("n_root");
                rb0 = rb1 = rb2 = rb3 = rootIdx;
                w0 = 1f; w1 = w2 = w3 = 0f;
            }

            verts[vi] = new SkinnedVertex
            {
                Position = pos,
                Normal = norm,
                UV = uv,
                Bone0 = rb0,
                Bone1 = rb1,
                Bone2 = rb2,
                Bone3 = rb3,
                Weight0 = w0,
                Weight1 = w1,
                Weight2 = w2,
                Weight3 = w3,
            };
        }
        return verts;
    }

    private static Vector4 ReadVertexElement(ReadOnlySpan<byte> span, int off, byte type)
    {
        switch (type)
        {
            case 2 when off + 12 <= span.Length:
                return new Vector4(
                    System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(span[off..]),
                    System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(span[(off + 4)..]),
                    System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(span[(off + 8)..]),
                    1f);
            case 3 when off + 16 <= span.Length:
                return new Vector4(
                    System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(span[off..]),
                    System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(span[(off + 4)..]),
                    System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(span[(off + 8)..]),
                    System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(span[(off + 12)..]));
            case 5 when off + 4 <= span.Length:
                return new Vector4(span[off], span[off + 1], span[off + 2], span[off + 3]);
            case 8 when off + 4 <= span.Length:
                return new Vector4(span[off] / 255f, span[off + 1] / 255f, span[off + 2] / 255f, span[off + 3] / 255f);
            case 13 when off + 4 <= span.Length:
                return new Vector4(
                    (float)BitConverter.UInt16BitsToHalf(System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(span[off..])),
                    (float)BitConverter.UInt16BitsToHalf(System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(span[(off + 2)..])),
                    0f, 0f);
            case 14 when off + 8 <= span.Length:
                return new Vector4(
                    (float)BitConverter.UInt16BitsToHalf(System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(span[off..])),
                    (float)BitConverter.UInt16BitsToHalf(System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(span[(off + 2)..])),
                    (float)BitConverter.UInt16BitsToHalf(System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(span[(off + 4)..])),
                    (float)BitConverter.UInt16BitsToHalf(System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(span[(off + 6)..])));
            default:
                return Vector4.Zero;
        }
    }

    private static ushort[] DecodeIndicesFromSpan(ReadOnlySpan<byte> span, int idxBase, int startIndex, int indexCount)
    {
        var indices = new ushort[indexCount];
        var startByte = idxBase + startIndex * 2;
        for (var i = 0; i < indexCount; i++)
        {
            var b = startByte + i * 2;
            indices[i] = b >= 0 && b + 2 <= span.Length
                ? System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(span[b..])
                : (ushort)0;
        }
        return indices;
    }

    private static ClothSlotKind ClassifySubmeshSlot(
        ClothSlotKind pathSlot,
        string mtrlName,
        string shaderPack,
        string baseName)
    {
        // Faces, Hair, Headpieces, Weapons, and Accessories must never be reclassified as Body skin meshes
        // just because FFXIV faces use skin.shpk or bibo face materials!
        if (pathSlot is ClothSlotKind.Face or ClothSlotKind.Hair or ClothSlotKind.Head or ClothSlotKind.Weapon or ClothSlotKind.Accessories)
            return pathSlot;

        var ml = mtrlName.ToLowerInvariant();
        var sl = shaderPack.ToLowerInvariant();

        // Separate skin / anatomical body materials from outer clothing meshes, even when embedded inside _top.mdl
        var isExplicitGarmentMat =
            ml.Contains("_top_", StringComparison.Ordinal) ||
            ml.Contains("_glv_", StringComparison.Ordinal) ||
            ml.Contains("_dwn_", StringComparison.Ordinal) ||
            ml.Contains("_sho_", StringComparison.Ordinal) ||
            ml.Contains("_met_", StringComparison.Ordinal) ||
            ml.Contains("dress", StringComparison.Ordinal) ||
            ml.Contains("bodysuit", StringComparison.Ordinal);

        if (!isExplicitGarmentMat &&
            !IsEyeBrowOrLashMaterial(mtrlName, shaderPack) &&
            !ml.Contains("iri", StringComparison.Ordinal) &&
            !ml.Contains("eye", StringComparison.Ordinal) &&
            !ml.Contains("_fac", StringComparison.Ordinal) &&
            !ml.Contains("_hir", StringComparison.Ordinal) &&
            (sl.StartsWith("skin", StringComparison.Ordinal) ||
             ml.Contains("b0001", StringComparison.Ordinal) ||
             ml.Contains("bibo", StringComparison.Ordinal) ||
             ml.Contains("gen3", StringComparison.Ordinal) ||
             ml.Contains("tbse", StringComparison.Ordinal) ||
             ml.Contains("yas", StringComparison.Ordinal) ||
             ml.Contains("ivcs", StringComparison.Ordinal) ||
             ml.Contains("_body", StringComparison.Ordinal) ||
             ml.Contains("_skin", StringComparison.Ordinal) ||
             ml.StartsWith("skin", StringComparison.Ordinal)))
        {
            return ClothSlotKind.Body;
        }

        if (ml.Contains("_glv", StringComparison.Ordinal) || ml.Contains("glove", StringComparison.Ordinal))
            return ClothSlotKind.Gloves;
        if (ml.Contains("_dwn", StringComparison.Ordinal) || ml.Contains("skirt", StringComparison.Ordinal))
            return ClothSlotKind.Bottoms;
        if (ml.Contains("_sho", StringComparison.Ordinal) || ml.Contains("boot", StringComparison.Ordinal) || ml.Contains("shoe", StringComparison.Ordinal))
            return ClothSlotKind.Shoes;
        if (ml.Contains("_met", StringComparison.Ordinal))
            return ClothSlotKind.Head;
        if (ml.Contains("_ear", StringComparison.Ordinal) || ml.Contains("_nek", StringComparison.Ordinal) || ml.Contains("_wrs", StringComparison.Ordinal))
            return ClothSlotKind.Accessories;

        return pathSlot;
    }

    private static void FinalizeSubmeshes(List<SkinnedSubmesh> submeshes, List<string> boneNames)
    {
        if (submeshes.Count == 0)
            return;

        // 1. Split large multi-part cloth meshes (e.g. a combined _top dress + sleeves + collar mesh)
        //    into cleanly selectable separate parts so pieces with matching material names still differentiate.
        var expanded = new List<SkinnedSubmesh>(submeshes.Count * 2);
        foreach (var sub in submeshes)
        {
            if (sub.ClothSlot is ClothSlotKind.Top or ClothSlotKind.Bottoms or ClothSlotKind.Gloves or ClothSlotKind.Accessories &&
                sub.Indices.Length >= 180)
            {
                expanded.AddRange(SplitDisconnectedMeshIslands(sub, maxIslands: 6));
            }
            else
            {
                expanded.Add(sub);
            }
        }

        submeshes.Clear();
        submeshes.AddRange(expanded);

        // 2. Measure overall character vertical bounds for spatial anatomy naming
        var minY = float.MaxValue;
        var maxY = float.MinValue;
        foreach (var s in submeshes)
        {
            foreach (ref readonly var v in s.Vertices.AsSpan())
            {
                if (v.Position.Y < minY) minY = v.Position.Y;
                if (v.Position.Y > maxY) maxY = v.Position.Y;
            }
        }
        var totalHeight = MathF.Max(0.45f, maxY - minY);

        // 3. Populate BoundBoneNames and assign descriptive differentiated part tags
        var slotCount = new Dictionary<ClothSlotKind, int>();
        foreach (var s in submeshes)
            slotCount[s.ClothSlot] = slotCount.GetValueOrDefault(s.ClothSlot) + 1;

        var slotIndexCounter = new Dictionary<ClothSlotKind, int>();
        var finalTagCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < submeshes.Count; i++)
        {
            var sub = submeshes[i];
            var bound = CollectBoundBoneNames(sub.Vertices, boneNames);
            var anatomyTag = InferPartAnatomyTag(sub, bound, minY, totalHeight);

            var idxInSlot = slotIndexCounter.GetValueOrDefault(sub.ClothSlot) + 1;
            slotIndexCounter[sub.ClothSlot] = idxInSlot;
            var totalInSlot = slotCount[sub.ClothSlot];

            var displayTag = !string.IsNullOrWhiteSpace(sub.DisplayPartTag) && !sub.DisplayPartTag.Contains("Top (", StringComparison.Ordinal)
                ? sub.DisplayPartTag
                : anatomyTag;

            if (totalInSlot > 1 && finalTagCounts.ContainsKey($"{sub.ClothSlot}:{displayTag}"))
                displayTag = $"{displayTag} #{idxInSlot}";
            else
                finalTagCounts[$"{sub.ClothSlot}:{displayTag}"] = 1;

            submeshes[i] = new SkinnedSubmesh
            {
                Name = totalInSlot > 1 ? $"{displayTag} · {sub.MaterialName}" : sub.Name,
                DisplayPartTag = displayTag,
                ClothSlot = sub.ClothSlot,
                MaterialName = sub.MaterialName,
                TextureSource = sub.TextureSource,
                Vertices = sub.Vertices,
                Indices = sub.Indices,
                Texture = sub.Texture,
                DoubleSided = sub.DoubleSided,
                AlphaClip = sub.AlphaClip,
                AlphaBlend = sub.AlphaBlend,
                BoundBoneNames = bound,
            };
        }
    }

    private static HashSet<string> CollectBoundBoneNames(SkinnedVertex[] verts, List<string> boneNames)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (ref readonly var v in verts.AsSpan())
        {
            if (v.Weight0 > 0.04f && (uint)v.Bone0 < (uint)boneNames.Count) set.Add(boneNames[v.Bone0]);
            if (v.Weight1 > 0.04f && (uint)v.Bone1 < (uint)boneNames.Count) set.Add(boneNames[v.Bone1]);
            if (v.Weight2 > 0.04f && (uint)v.Bone2 < (uint)boneNames.Count) set.Add(boneNames[v.Bone2]);
            if (v.Weight3 > 0.04f && (uint)v.Bone3 < (uint)boneNames.Count) set.Add(boneNames[v.Bone3]);
        }
        return set;
    }

    private static string InferPartAnatomyTag(
        SkinnedSubmesh sub,
        HashSet<string> boundBones,
        float globalMinY,
        float totalHeight)
    {
        var verts = sub.Vertices;
        if (verts.Length == 0)
            return sub.ClothSlot.ToString();

        var sumPos = Vector3.Zero;
        var minP = new Vector3(float.MaxValue);
        var maxP = new Vector3(float.MinValue);
        var step = Math.Max(1, verts.Length / 256);
        var count = 0;
        for (var i = 0; i < verts.Length; i += step)
        {
            var p = verts[i].Position;
            sumPos += p;
            minP = Vector3.Min(minP, p);
            maxP = Vector3.Max(maxP, p);
            count++;
        }
        var avg = sumPos / Math.Max(1, count);
        var relY = (avg.Y - globalMinY) / totalHeight;
        var relMinY = (minP.Y - globalMinY) / totalHeight;
        var spanX = maxP.X - minP.X;
        var spanY = maxP.Y - minP.Y;

        var hasArmBones = boundBones.Any(b => b.Contains("ude_", StringComparison.OrdinalIgnoreCase) || b.Contains("_te_", StringComparison.OrdinalIgnoreCase));
        var hasChestBones = boundBones.Any(b => b.Contains("sebo_c", StringComparison.OrdinalIgnoreCase) || b.Contains("mune", StringComparison.OrdinalIgnoreCase));
        var hasLegBones = boundBones.Any(b => b.Contains("asi_", StringComparison.OrdinalIgnoreCase) || b.Contains("kosi", StringComparison.OrdinalIgnoreCase));
        var isOneSideLeft = minP.X > 0.04f;
        var isOneSideRight = maxP.X < -0.04f;
        var sidePrefix = isOneSideLeft ? "Left " : isOneSideRight ? "Right " : string.Empty;

        switch (sub.ClothSlot)
        {
            case ClothSlotKind.Body:
                if (relY < 0.14f) return "Body · Feet";
                if (relY < 0.49f) return "Body · Pelvis & Legs";
                if (hasArmBones && !hasChestBones && spanX > 0.28f) return "Body · Arms & Hands";
                if (avg.Y > globalMinY + totalHeight * 0.56f) return "Body · Chest & Torso";
                return relY < 0.55f ? "Body · Pelvis & Legs" : "Body · Chest & Torso";

            case ClothSlotKind.Face:
                if (IsEyeBrowOrLashMaterial(sub.MaterialName, string.Empty)) return "Brows & Lashes";
                if (sub.MaterialName.Contains("iri", StringComparison.OrdinalIgnoreCase)) return "Eyes / Irises";
                return "Face Skin";

            case ClothSlotKind.Hair:
                return sub.Indices.Length / 3 < 350 ? "Hair Strands / Accents" : "Hair Main";

            case ClothSlotKind.Top:
                if (!string.IsNullOrWhiteSpace(sub.DisplayPartTag))
                    return sub.DisplayPartTag;
                if (hasArmBones && !hasChestBones && spanY < totalHeight * 0.35f)
                    return $"{sidePrefix}Sleeves & Cuffs";
                if (isOneSideLeft || isOneSideRight)
                    return hasArmBones ? $"{sidePrefix}Sleeve" : $"{sidePrefix}Top Ornament";
                if (relMinY < 0.42f && spanY > totalHeight * 0.32f)
                    return "Dress / Full Gown";
                if (relY > 0.78f && spanY < totalHeight * 0.18f)
                    return "Collar & Mantle";
                if (sub.Indices.Length / 3 < 280 && avg.Z > 0.02f)
                    return "Brooch & Front Trim";
                if (hasChestBones || relY > 0.62f)
                    return "Bodice / Upper Top";
                return hasLegBones ? "Lower Coat / Hem" : "Garment Layer";

            case ClothSlotKind.Gloves:
                return string.IsNullOrEmpty(sidePrefix) ? "Gloves / Gauntlets" : $"{sidePrefix}Glove / Bracer";

            case ClothSlotKind.Bottoms:
                if (sub.Indices.Length / 3 < 260 && relY > 0.45f) return "Waist Sash / Belt";
                return spanX > 0.25f ? "Skirt / Lower Robe" : "Legwear / Trousers";

            case ClothSlotKind.Shoes:
                return string.IsNullOrEmpty(sidePrefix) ? "Boots & Footwear" : $"{sidePrefix}Boot";

            case ClothSlotKind.Head:
                return "Headpiece / Circlet";

            case ClothSlotKind.Accessories:
                return !string.IsNullOrWhiteSpace(sub.DisplayPartTag) ? sub.DisplayPartTag : "Accessory Piece";

            case ClothSlotKind.Weapon:
                return "Weapon";

            default:
                return sub.Name;
        }
    }

    private static List<SkinnedSubmesh> SplitDisconnectedMeshIslands(SkinnedSubmesh sub, int maxIslands)
    {
        var verts = sub.Vertices;
        var indices = sub.Indices;
        var triCount = indices.Length / 3;
        if (triCount < 60 || verts.Length == 0)
            return [sub];

        // Union vertices with identical quantized positions so UV seams stay welded as one physical garment piece
        var parent = new int[verts.Length];
        for (var i = 0; i < verts.Length; i++) parent[i] = i;

        int Find(int x)
        {
            while (parent[x] != x)
            {
                parent[x] = parent[parent[x]];
                x = parent[x];
            }
            return x;
        }
        void Union(int a, int b)
        {
            var ra = Find(a);
            var rb = Find(b);
            if (ra != rb) parent[rb] = ra;
        }

        var posCanonical = new Dictionary<(int, int, int), int>(verts.Length);
        for (var i = 0; i < verts.Length; i++)
        {
            var p = verts[i].Position;
            var key = ((int)MathF.Round(p.X * 1000f), (int)MathF.Round(p.Y * 1000f), (int)MathF.Round(p.Z * 1000f));
            if (posCanonical.TryGetValue(key, out var firstIdx))
                Union(firstIdx, i);
            else
                posCanonical[key] = i;
        }

        for (var t = 0; t + 2 < indices.Length; t += 3)
        {
            var i0 = indices[t];
            var i1 = indices[t + 1];
            var i2 = indices[t + 2];
            if (i0 < verts.Length && i1 < verts.Length) Union(i0, i1);
            if (i1 < verts.Length && i2 < verts.Length) Union(i1, i2);
        }

        var trisByRoot = new Dictionary<int, List<(ushort A, ushort B, ushort C)>>();
        for (var t = 0; t + 2 < indices.Length; t += 3)
        {
            var i0 = indices[t];
            var i1 = indices[t + 1];
            var i2 = indices[t + 2];
            if (i0 >= verts.Length || i1 >= verts.Length || i2 >= verts.Length) continue;
            var root = Find(i0);
            if (!trisByRoot.TryGetValue(root, out var list))
            {
                list = [];
                trisByRoot[root] = list;
            }
            list.Add((i0, i1, i2));
        }

        var orderedComponents = trisByRoot.Values
            .OrderByDescending(l => l.Count)
            .ToList();

        // Keep significant islands (>= 24 tris) up to maxIslands, merging remaining small stitching details into nearest major piece
        var minMajorTris = Math.Max(24, triCount / 25);
        var major = new List<List<(ushort A, ushort B, ushort C)>>();
        var remainder = new List<List<(ushort A, ushort B, ushort C)>>();

        foreach (var comp in orderedComponents)
        {
            if (major.Count < maxIslands && comp.Count >= minMajorTris)
                major.Add(comp);
            else
                remainder.Add(comp);
        }

        if (major.Count <= 1)
            return [sub];

        Vector3 CentroidOf(List<(ushort A, ushort B, ushort C)> tris)
        {
            var sum = Vector3.Zero;
            var n = 0;
            foreach (var (a, _, _) in tris)
            {
                sum += verts[a].Position;
                n++;
            }
            return sum / Math.Max(1, n);
        }

        var majorCentroids = major.Select(CentroidOf).ToArray();
        foreach (var rem in remainder)
        {
            var c = CentroidOf(rem);
            var bestIdx = 0;
            var bestDist = float.MaxValue;
            for (var k = 0; k < majorCentroids.Length; k++)
            {
                var d = Vector3.DistanceSquared(c, majorCentroids[k]);
                if (d < bestDist) { bestDist = d; bestIdx = k; }
            }
            major[bestIdx].AddRange(rem);
        }

        var splitResult = new List<SkinnedSubmesh>(major.Count);
        for (var k = 0; k < major.Count; k++)
        {
            var tris = major[k];
            var remap = new Dictionary<ushort, ushort>();
            var newVerts = new List<SkinnedVertex>();
            var newIdx = new ushort[tris.Count * 3];

            ushort RemapV(ushort oldV)
            {
                if (remap.TryGetValue(oldV, out var nv)) return nv;
                nv = (ushort)newVerts.Count;
                remap[oldV] = nv;
                newVerts.Add(verts[oldV]);
                return nv;
            }

            for (var ti = 0; ti < tris.Count; ti++)
            {
                var (a, b, c) = tris[ti];
                newIdx[ti * 3] = RemapV(a);
                newIdx[ti * 3 + 1] = RemapV(b);
                newIdx[ti * 3 + 2] = RemapV(c);
            }

            splitResult.Add(new SkinnedSubmesh
            {
                Name = $"{sub.Name} (Part {k + 1})",
                DisplayPartTag = string.Empty,
                ClothSlot = sub.ClothSlot,
                MaterialName = sub.MaterialName,
                TextureSource = sub.TextureSource,
                Vertices = [.. newVerts],
                Indices = newIdx,
                Texture = sub.Texture,
                DoubleSided = sub.DoubleSided,
                AlphaClip = sub.AlphaClip,
                AlphaBlend = sub.AlphaBlend,
            });
        }

        return splitResult;
    }

    private static ClothSlotKind InferClothSlotFromPath(string mdlPath, uint slotIndex)
    {
        if (mdlPath.Contains("_met.mdl", StringComparison.OrdinalIgnoreCase)) return ClothSlotKind.Head;
        if (mdlPath.Contains("_top.mdl", StringComparison.OrdinalIgnoreCase)) return ClothSlotKind.Top;
        if (mdlPath.Contains("_glv.mdl", StringComparison.OrdinalIgnoreCase)) return ClothSlotKind.Gloves;
        if (mdlPath.Contains("_dwn.mdl", StringComparison.OrdinalIgnoreCase)) return ClothSlotKind.Bottoms;
        if (mdlPath.Contains("_sho.mdl", StringComparison.OrdinalIgnoreCase)) return ClothSlotKind.Shoes;
        if (mdlPath.Contains("_fac.mdl", StringComparison.OrdinalIgnoreCase)) return ClothSlotKind.Face;
        if (mdlPath.Contains("_hir.mdl", StringComparison.OrdinalIgnoreCase)) return ClothSlotKind.Hair;
        if (mdlPath.Contains("/weapon/", StringComparison.OrdinalIgnoreCase)) return ClothSlotKind.Weapon;
        if (mdlPath.Contains("_ear.mdl", StringComparison.OrdinalIgnoreCase) ||
            mdlPath.Contains("_nek.mdl", StringComparison.OrdinalIgnoreCase) ||
            mdlPath.Contains("_wrs.mdl", StringComparison.OrdinalIgnoreCase) ||
            mdlPath.Contains("_rir.mdl", StringComparison.OrdinalIgnoreCase) ||
            mdlPath.Contains("_ril.mdl", StringComparison.OrdinalIgnoreCase) ||
            mdlPath.Contains("/accessory/", StringComparison.OrdinalIgnoreCase))
            return ClothSlotKind.Accessories;

        return slotIndex switch
        {
            0 => ClothSlotKind.Head,
            1 => ClothSlotKind.Top,
            2 => ClothSlotKind.Gloves,
            3 => ClothSlotKind.Bottoms,
            4 => ClothSlotKind.Shoes,
            5 or 6 or 7 or 8 or 9 => ClothSlotKind.Accessories,
            10 => ClothSlotKind.Hair,
            11 => ClothSlotKind.Face,
            _ => ClothSlotKind.Body,
        };
    }

    /// <summary>
    /// Extracts true BIND-POSE bone positions by composing hkaSkeleton.ReferencePose
    /// (falling back to ModelPose only when ReferencePose is absent), sharing full
    /// world matrices across PartialSkeletons so face/hair/appendage trees inherit parent rotation + position.
    /// </summary>
    private static void ExtractLiveHavokReferenceBones(
        CharacterBase* charaBase,
        Dictionary<string, Vector3> restBoneWorld,
        Dictionary<string, string?> boneParents)
    {
        var skeleton = charaBase->Skeleton;
        if (skeleton is null || skeleton->PartialSkeletons is null)
            return;

        var worldMatricesByName = new Dictionary<string, Matrix4x4>(StringComparer.OrdinalIgnoreCase);

        for (var p = 0; p < skeleton->PartialSkeletonCount; p++)
        {
            var pose = skeleton->PartialSkeletons[p].GetHavokPose(0);
            if (pose is null || pose->Skeleton is null)
                continue;

            var hkaSkel = pose->Skeleton;
            var boneCount = hkaSkel->Bones.Length;
            var refPose = hkaSkel->ReferencePose;
            var modelPose = pose->ModelPose;
            var useRefPose = refPose.Length >= boneCount && boneCount > 0;
            if (!useRefPose && modelPose.Length < boneCount)
                continue;

            var worldMats = new Matrix4x4[boneCount];
            var computed = new byte[boneCount]; // 0=unvisited, 1=visiting, 2=done

            Matrix4x4 EvalRef(int i)
            {
                if (i < 0 || i >= boneCount)
                    return Matrix4x4.Identity;
                if (computed[i] == 2)
                    return worldMats[i];
                if (computed[i] == 1)
                    return Matrix4x4.Identity;
                computed[i] = 1;

                var bn = hkaSkel->Bones[i].Name.String;
                var pIdx = i < hkaSkel->ParentIndices.Length ? hkaSkel->ParentIndices[i] : (short)-1;

                // Shared partial-skeleton root (e.g. j_kao in PartialSkeleton[1]/[2]) keeps full orientation + position from PartialSkeleton[0]
                if ((pIdx < 0 || pIdx >= boneCount || pIdx == i) &&
                    !string.IsNullOrEmpty(bn) &&
                    worldMatricesByName.TryGetValue(bn, out var sharedRootMat))
                {
                    worldMats[i] = sharedRootMat;
                    computed[i] = 2;
                    return sharedRootMat;
                }

                if (!useRefPose)
                {
                    var mp = modelPose[i];
                    var mq = new Quaternion(mp.Rotation.X, mp.Rotation.Y, mp.Rotation.Z, mp.Rotation.W);
                    mq = mq.LengthSquared() < 0.0001f ? Quaternion.Identity : Quaternion.Normalize(mq);
                    var msx = float.IsFinite(mp.Scale.X) && MathF.Abs(mp.Scale.X) > 0.0001f ? mp.Scale.X : 1f;
                    var msy = float.IsFinite(mp.Scale.Y) && MathF.Abs(mp.Scale.Y) > 0.0001f ? mp.Scale.Y : 1f;
                    var msz = float.IsFinite(mp.Scale.Z) && MathF.Abs(mp.Scale.Z) > 0.0001f ? mp.Scale.Z : 1f;
                    var mtx = float.IsFinite(mp.Translation.X) ? mp.Translation.X : 0f;
                    var mty = float.IsFinite(mp.Translation.Y) ? mp.Translation.Y : 0f;
                    var mtz = float.IsFinite(mp.Translation.Z) ? mp.Translation.Z : 0f;
                    var matMp =
                        Matrix4x4.CreateScale(msx, msy, msz) *
                        Matrix4x4.CreateFromQuaternion(mq) *
                        Matrix4x4.CreateTranslation(mtx, mty, mtz);

                    if (p > 0 && pIdx < 0 && !string.IsNullOrEmpty(bn))
                    {
                        var canonParent = InferBoneParentFromName(bn);
                        if (!string.IsNullOrEmpty(canonParent) && worldMatricesByName.TryGetValue(canonParent, out var anchor))
                            matMp *= anchor;
                    }

                    worldMats[i] = matMp;
                    computed[i] = 2;
                    return matMp;
                }

                var parentMat = Matrix4x4.Identity;
                if (pIdx >= 0 && pIdx < boneCount && pIdx != i)
                {
                    parentMat = EvalRef(pIdx);
                }
                else if (p > 0 && !string.IsNullOrEmpty(bn))
                {
                    var canonParent = InferBoneParentFromName(bn);
                    if (!string.IsNullOrEmpty(canonParent) && worldMatricesByName.TryGetValue(canonParent, out var anchor))
                        parentMat = anchor;
                }

                var rp = refPose[i];
                var q = new Quaternion(rp.Rotation.X, rp.Rotation.Y, rp.Rotation.Z, rp.Rotation.W);
                if (q.LengthSquared() < 0.0001f || !float.IsFinite(q.X) || !float.IsFinite(q.Y) || !float.IsFinite(q.Z) || !float.IsFinite(q.W))
                    q = Quaternion.Identity;
                else
                    q = Quaternion.Normalize(q);

                var sx = float.IsFinite(rp.Scale.X) && MathF.Abs(rp.Scale.X) > 0.0001f ? rp.Scale.X : 1f;
                var sy = float.IsFinite(rp.Scale.Y) && MathF.Abs(rp.Scale.Y) > 0.0001f ? rp.Scale.Y : 1f;
                var sz = float.IsFinite(rp.Scale.Z) && MathF.Abs(rp.Scale.Z) > 0.0001f ? rp.Scale.Z : 1f;
                var tx = float.IsFinite(rp.Translation.X) ? rp.Translation.X : 0f;
                var ty = float.IsFinite(rp.Translation.Y) ? rp.Translation.Y : 0f;
                var tz = float.IsFinite(rp.Translation.Z) ? rp.Translation.Z : 0f;

                var localMat =
                    Matrix4x4.CreateScale(sx, sy, sz) *
                    Matrix4x4.CreateFromQuaternion(q) *
                    Matrix4x4.CreateTranslation(tx, ty, tz);

                var res = localMat * parentMat;
                worldMats[i] = res;
                computed[i] = 2;
                return res;
            }

            for (var i = 0; i < boneCount; i++)
            {
                var name = hkaSkel->Bones[i].Name.String;
                if (string.IsNullOrEmpty(name))
                    continue;

                var m = EvalRef(i);
                worldMatricesByName.TryAdd(name, m);
                restBoneWorld.TryAdd(name, m.Translation);

                var pIdx = i < hkaSkel->ParentIndices.Length ? hkaSkel->ParentIndices[i] : (short)-1;
                var pName = pIdx >= 0 && pIdx < hkaSkel->Bones.Length && pIdx != i
                    ? hkaSkel->Bones[pIdx].Name.String
                    : InferBoneParentFromName(name);
                if (!string.Equals(pName, name, StringComparison.OrdinalIgnoreCase))
                    boneParents.TryAdd(name, pName);
            }
        }
    }

    private void PopulateSklbRestBonesForPaths(
        IEnumerable<string> mdlPaths,
        string? assetCode,
        string? humanBase,
        Dictionary<string, Vector3> restWorld,
        Dictionary<string, string?> boneParents,
        int objectIdx = -1,
        SubjectLandmarks? retargetTo = null,
        bool overwriteExisting = false,
        RetargetTransform? exactTransform = null)
    {
        var oldRestWorld = overwriteExisting && restWorld.Count > 0
            ? new Dictionary<string, Vector3>(restWorld, StringComparer.OrdinalIgnoreCase)
            : null;
        var updatedBones = overwriteExisting
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : null;
        var baseCandidates = new List<string>();
        var extraCandidates = new List<string>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddBase(string path)
        {
            if (seenPaths.Add(path))
                baseCandidates.Add(path);
        }

        void AddExtra(string path)
        {
            if (seenPaths.Add(path))
                extraCandidates.Add(path);
        }

        if (!string.IsNullOrWhiteSpace(humanBase))
        {
            var hm = Regex.Match(humanBase, @"\b(c\d{4})\b", RegexOptions.IgnoreCase);
            if (hm.Success)
            {
                var c = hm.Groups[1].Value.ToLowerInvariant();
                foreach (var rc in GetRaceFallbackChain(c, IsMaleHumanCode(c) ? (byte)0 : (byte)1))
                    AddBase($"chara/human/{rc}/skeleton/base/b0001/skl_{rc}b0001.sklb");
            }
        }

        if (!string.IsNullOrWhiteSpace(assetCode))
        {
            var dm = Regex.Match(assetCode, @"\b(d\d{4})\b", RegexOptions.IgnoreCase);
            if (dm.Success)
            {
                var d = dm.Groups[1].Value.ToLowerInvariant();
                AddBase($"chara/demihuman/{d}/skeleton/base/b0001/skl_{d}b0001.sklb");
            }

            var mm = Regex.Match(assetCode, @"\b(m\d{4})\b", RegexOptions.IgnoreCase);
            if (mm.Success)
            {
                var m = mm.Groups[1].Value.ToLowerInvariant();
                AddBase($"chara/monster/{m}/skeleton/base/b0001/skl_{m}b0001.sklb");
            }

            var cm = Regex.Match(assetCode, @"\b(c\d{4})\b", RegexOptions.IgnoreCase);
            if (cm.Success)
            {
                var c = cm.Groups[1].Value.ToLowerInvariant();
                AddBase($"chara/human/{c}/skeleton/base/b0001/skl_{c}b0001.sklb");
            }
        }

        foreach (var raw in mdlPaths)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;
            var norm = NormalizeAssetPath(raw).ToLowerInvariant();

            var demiMatch = Regex.Match(norm, @"chara/demihuman/(d\d{4})/", RegexOptions.IgnoreCase);
            if (demiMatch.Success)
            {
                var d = demiMatch.Groups[1].Value;
                var bMatch = Regex.Match(norm, @"/obj/body/(b\d{4})/", RegexOptions.IgnoreCase);
                if (bMatch.Success)
                    AddBase($"chara/demihuman/{d}/skeleton/base/{bMatch.Groups[1].Value}/skl_{d}{bMatch.Groups[1].Value}.sklb");
                AddBase($"chara/demihuman/{d}/skeleton/base/b0001/skl_{d}b0001.sklb");
            }

            var monMatch = Regex.Match(norm, @"chara/monster/(m\d{4})/", RegexOptions.IgnoreCase);
            if (monMatch.Success)
            {
                var m = monMatch.Groups[1].Value;
                var bMatch = Regex.Match(norm, @"/obj/body/(b\d{4})/", RegexOptions.IgnoreCase);
                if (bMatch.Success)
                    AddBase($"chara/monster/{m}/skeleton/base/{bMatch.Groups[1].Value}/skl_{m}{bMatch.Groups[1].Value}.sklb");
                AddBase($"chara/monster/{m}/skeleton/base/b0001/skl_{m}b0001.sklb");
            }

            var humFace = Regex.Match(norm, @"chara/human/(c\d{4})/obj/face/(f\d{4})/", RegexOptions.IgnoreCase);
            if (humFace.Success)
            {
                var c = humFace.Groups[1].Value;
                var f = humFace.Groups[2].Value;
                AddBase($"chara/human/{c}/skeleton/base/b0001/skl_{c}b0001.sklb");
                AddExtra($"chara/human/{c}/skeleton/face/{f}/skl_{c}{f}.sklb");
            }

            var humHair = Regex.Match(norm, @"chara/human/(c\d{4})/obj/hair/(h\d{4})/", RegexOptions.IgnoreCase);
            if (humHair.Success)
            {
                var c = humHair.Groups[1].Value;
                var h = humHair.Groups[2].Value;
                AddBase($"chara/human/{c}/skeleton/base/b0001/skl_{c}b0001.sklb");
                AddExtra($"chara/human/{c}/skeleton/hair/{h}/skl_{c}{h}.sklb");
            }

            var humBody = Regex.Match(norm, @"chara/human/(c\d{4})/obj/", RegexOptions.IgnoreCase);
            if (humBody.Success)
            {
                var c = humBody.Groups[1].Value;
                AddBase($"chara/human/{c}/skeleton/base/b0001/skl_{c}b0001.sklb");
            }
        }

        var worldMatsByName = new Dictionary<string, Matrix4x4>(StringComparer.OrdinalIgnoreCase);

        void ProcessSklbCandidate(string sklbPath, bool stopAfterFirstSuccess)
        {
            var bytes = ReadRawAssetBytes(sklbPath, objectIdx);
            if (bytes is null || bytes.Length < 0x50)
                return;

            var sklb = HavokBinaryReader.ParseSklb(bytes);
            if (sklb is null || sklb.BoneNames.Length == 0)
                return;

            var boneCount = sklb.BoneNames.Length;
            var worldMats = new Matrix4x4[boneCount];
            var computed = new byte[boneCount];

            Matrix4x4 EvalSklbBone(int i)
            {
                if (i < 0 || i >= boneCount)
                    return Matrix4x4.Identity;
                if (computed[i] == 2)
                    return worldMats[i];
                if (computed[i] == 1)
                    return Matrix4x4.Identity;
                computed[i] = 1;

                var bn = sklb.BoneNames[i];
                var pIdx = i < sklb.ParentIndices.Length ? sklb.ParentIndices[i] : (short)-1;

                if ((pIdx < 0 || pIdx >= boneCount || pIdx == i) &&
                    !string.IsNullOrEmpty(bn) &&
                    worldMatsByName.TryGetValue(bn, out var sharedRootMat))
                {
                    worldMats[i] = sharedRootMat;
                    computed[i] = 2;
                    return sharedRootMat;
                }

                var parentMat = Matrix4x4.Identity;
                if (pIdx >= 0 && pIdx < boneCount && pIdx != i)
                {
                    parentMat = EvalSklbBone(pIdx);
                }
                else if (!string.IsNullOrEmpty(bn))
                {
                    var inferred = InferBoneParentFromName(bn);
                    if (!string.IsNullOrEmpty(inferred) && worldMatsByName.TryGetValue(inferred, out var anchorMat))
                        parentMat = anchorMat;
                }

                var tr = i < sklb.RefTranslations.Length ? sklb.RefTranslations[i] : Vector3.Zero;
                var q = i < sklb.RefRotations.Length ? sklb.RefRotations[i] : Quaternion.Identity;
                if (q.LengthSquared() < 0.0001f || !float.IsFinite(q.X) || !float.IsFinite(q.Y) || !float.IsFinite(q.Z) || !float.IsFinite(q.W))
                    q = Quaternion.Identity;
                else
                    q = Quaternion.Normalize(q);

                var sc = i < sklb.RefScales.Length ? sklb.RefScales[i] : Vector3.One;
                var sx = float.IsFinite(sc.X) && MathF.Abs(sc.X) > 0.0001f ? sc.X : 1f;
                var sy = float.IsFinite(sc.Y) && MathF.Abs(sc.Y) > 0.0001f ? sc.Y : 1f;
                var sz = float.IsFinite(sc.Z) && MathF.Abs(sc.Z) > 0.0001f ? sc.Z : 1f;

                var localMat =
                    Matrix4x4.CreateScale(sx, sy, sz) *
                    Matrix4x4.CreateFromQuaternion(q) *
                    Matrix4x4.CreateTranslation(
                        float.IsFinite(tr.X) ? tr.X : 0f,
                        float.IsFinite(tr.Y) ? tr.Y : 0f,
                        float.IsFinite(tr.Z) ? tr.Z : 0f);

                var res = localMat * parentMat;
                worldMats[i] = res;
                computed[i] = 2;
                return res;
            }

            var localPositions = new Dictionary<string, Vector3>(boneCount, StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < boneCount; i++)
            {
                var name = sklb.BoneNames[i];
                if (string.IsNullOrEmpty(name))
                    continue;
                var m = EvalSklbBone(i);
                if (retargetTo is null)
                    worldMatsByName.TryAdd(name, m);
                localPositions.TryAdd(name, m.Translation);
            }

            var srcGroundY = 0f;
            var srcNeckY = 1.43f;
            var srcNeckCenter = new Vector3(0f, 1.43f, 0f);
            var srcShoulderHalfX = 0.155f;
            var scaleX = 1f;
            var scaleY = 1f;
            var scaleZ = 1f;
            var neckShiftX = 0f;
            var neckShiftZ = 0f;
            var srcSpanY = 1.43f;

            if (retargetTo is not null)
            {
                if (localPositions.TryGetValue("j_asi_c_l", out var anklePos) && anklePos.Y < 0.35f)
                    srcGroundY = MathF.Max(-0.02f, anklePos.Y - 0.065f);
                if (localPositions.TryGetValue("j_kubi", out var kubiPos))
                {
                    srcNeckY = kubiPos.Y;
                    srcNeckCenter = kubiPos;
                }
                if (localPositions.TryGetValue("j_ude_a_l", out var armL) &&
                    localPositions.TryGetValue("j_ude_a_r", out var armR) &&
                    MathF.Abs(armL.X - armR.X) > 0.14f)
                {
                    srcShoulderHalfX = MathF.Abs(armL.X - armR.X) * 0.5f;
                }

                var targetSpanY = MathF.Max(0.42f, retargetTo.TargetNeckY - retargetTo.TargetGroundY);
                srcSpanY = MathF.Max(0.42f, srcNeckY - srcGroundY);
                scaleY = Math.Clamp(targetSpanY / srcSpanY, 0.48f, 1.85f);
                var rawScaleX = Math.Clamp(retargetTo.TargetShoulderHalfX / MathF.Max(0.08f, srcShoulderHalfX), 0.45f, 1.85f);
                scaleX = Math.Clamp(rawScaleX, scaleY * 0.82f, scaleY * 1.12f);
                scaleZ = (scaleX + scaleY) * 0.5f;
                neckShiftX = retargetTo.TargetNeckCenter.X - srcNeckCenter.X * scaleX;
                neckShiftZ = retargetTo.TargetNeckCenter.Z - srcNeckCenter.Z * scaleZ;
            }

            for (var i = 0; i < boneCount; i++)
            {
                var name = sklb.BoneNames[i];
                if (string.IsNullOrEmpty(name))
                    continue;

                var pos = localPositions[name];
                if (exactTransform.HasValue)
                {
                    pos = exactTransform.Value.Apply(pos);
                }
                else if (retargetTo is not null)
                {
                    var t = Math.Clamp((pos.Y - srcGroundY) / srcSpanY, 0f, 1.15f);
                    pos = new Vector3(
                        pos.X * scaleX + neckShiftX * t,
                        retargetTo.TargetGroundY + (pos.Y - srcGroundY) * scaleY,
                        pos.Z * scaleZ + neckShiftZ * t);
                }

                if (overwriteExisting)
                {
                    restWorld[name] = pos;
                    updatedBones?.Add(name);
                }
                else
                {
                    restWorld.TryAdd(name, pos);
                }

                var pIdx = i < sklb.ParentIndices.Length ? sklb.ParentIndices[i] : (short)-1;
                var pName = pIdx >= 0 && pIdx < boneCount && pIdx != i
                    ? sklb.BoneNames[pIdx]
                    : InferBoneParentFromName(name);
                if (!string.Equals(pName, name, StringComparison.OrdinalIgnoreCase))
                {
                    if (overwriteExisting)
                        boneParents[name] = pName;
                    else
                        boneParents.TryAdd(name, pName);
                }
            }

            if (stopAfterFirstSuccess)
                worldMatsByName.TryAdd("__done_human_base__", Matrix4x4.Identity);
        }

        // If supplementing a humanBase fallback chain, stop once the first valid fallback .sklb loads
        var isHumanFallbackSupplement = !string.IsNullOrWhiteSpace(humanBase) && extraCandidates.Count == 0;
        foreach (var path in baseCandidates)
        {
            ProcessSklbCandidate(path, isHumanFallbackSupplement);
            if (isHumanFallbackSupplement && worldMatsByName.ContainsKey("__done_human_base__"))
                break;
        }

        foreach (var path in extraCandidates)
            ProcessSklbCandidate(path, false);

        // When translating a Demihuman skeleton to a Human rig, keep Demihuman-only appendage bones
        // (wings, feathers, ears, skirts) anchored cleanly onto their updated Human parent joints.
        if (overwriteExisting && oldRestWorld is not null && updatedBones is { Count: > 0 })
        {
            foreach (var kv in oldRestWorld)
            {
                var bn = kv.Key;
                if (updatedBones.Contains(bn))
                    continue;

                var cur = boneParents.TryGetValue(bn, out var p) ? p : InferBoneParentFromName(bn);
                var guard = 0;
                while (!string.IsNullOrWhiteSpace(cur) && guard++ < 24)
                {
                    if (updatedBones.Contains(cur) &&
                        oldRestWorld.TryGetValue(cur, out var oldAnchor) &&
                        restWorld.TryGetValue(cur, out var newAnchor))
                    {
                        restWorld[bn] = kv.Value + (newAnchor - oldAnchor);
                        break;
                    }
                    cur = boneParents.TryGetValue(cur, out var nextP) ? nextP : InferBoneParentFromName(cur);
                }
            }
        }
    }

    private static void AccumulateFallbackBones(
        IReadOnlyList<NativeBoneInfo> fallbackBones,
        Dictionary<string, Vector3> restWorld,
        Dictionary<string, string?> boneParents,
        float modelHeight)
    {
        var heightRatio = Math.Clamp(modelHeight / 1.72f, 0.35f, 2.5f);
        var byName = fallbackBones
            .GroupBy(b => b.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        Vector3 Resolve(string name, int depth = 0)
        {
            if (restWorld.TryGetValue(name, out var cached))
                return cached;
            if (depth > 24 || !byName.TryGetValue(name, out var b))
                return Vector3.Zero;
            var pw = !string.IsNullOrEmpty(b.ParentName) ? Resolve(b.ParentName, depth + 1) : Vector3.Zero;
            var world = pw + b.LocalTranslation * heightRatio;
            restWorld[name] = world;
            boneParents.TryAdd(name, string.IsNullOrEmpty(b.ParentName) ? null : b.ParentName);
            return world;
        }

        foreach (var b in fallbackBones)
            Resolve(b.Name);
    }

    private static (Vector3 Center, float Radius, Vector3 Min, Vector3 Max) ComputeBounds(List<SkinnedSubmesh> submeshes)
    {
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        var hasAny = false;

        foreach (var sub in submeshes)
        {
            foreach (ref readonly var v in sub.Vertices.AsSpan())
            {
                min = Vector3.Min(min, v.Position);
                max = Vector3.Max(max, v.Position);
                hasAny = true;
            }
        }

        if (!hasAny)
            return (new Vector3(0f, 0.9f, 0f), 1.0f, new Vector3(-0.35f, 0f, -0.25f), new Vector3(0.35f, 1.75f, 0.25f));

        var center = (min + max) * 0.5f;
        var extent = (max - min) * 0.5f;
        var radius = MathF.Max(0.45f, extent.Length());
        return (center, radius, min, max);
    }

    private static int GetMaterialIndex(MdlFile? mdlFile, int meshIdx)
    {
        if (mdlFile?.Meshes is null || meshIdx < 0 || meshIdx >= mdlFile.Meshes.Length)
            return meshIdx;
        return mdlFile.Meshes[meshIdx].MaterialIndex;
    }

    private static string ReadNullTerminated(byte[] buffer, int offset)
    {
        if (offset < 0 || offset >= buffer.Length)
            return string.Empty;
        var end = offset;
        while (end < buffer.Length && buffer[end] != 0)
            end++;
        return Encoding.UTF8.GetString(buffer, offset, end - offset);
    }
}
