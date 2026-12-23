using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;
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

using BoneForge.Externals;
namespace BoneForge.GameData;

/// <summary>
/// Proteus-style authentic FFXIV in-game model loader.
/// Loads Body, Face, Hair, Clothes, Accessories, and Weapons cleanly via live CharacterBase
/// DrawObjects or Lumina Excel + Penumbra paths. Decodes Dawntrail 32-row ColorSet _id.tex,
/// DX11 Samplers, BC1-BC7 textures, and Havok ReferencePose bind skeletons without fake meshes,
/// and supports live Body Mod skin/section replacement + Human base conversion.
/// </summary>
public sealed unsafe partial class GameModelAssetLoader(
    IDataManager dataManager,
    IPenumbraPathResolver penumbraIpc,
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
            ApplyLiveBodyModToSubmeshes(submeshes, restBoneWorld, bodyModOverride!, objectIdx, EnsureBone);
            bodyModAppliedLabel = $" + Body Mod: {bodyModOverride.BodyModName} -> Human ({bodyModOverride.HumanBaseCode})";
        }
        else if (!hasTorsoOrLegs || isDemiSubject)
        {
            var autoHumanBase = !string.IsNullOrWhiteSpace(bodyModOverride?.HumanBaseCode)
                ? bodyModOverride!.HumanBaseCode
                : (!string.IsNullOrWhiteSpace(fallbackHumanBase) ? fallbackHumanBase! : assetCode);
            AppendFallbackBodyForHeadOnlyModel(submeshes, loadedPaths, autoHumanBase, EnsureBone);
        }

        if (glamourerProfile is not null && !string.IsNullOrWhiteSpace(glamourerProfile.DesignData))
        {
            var glamBase = !string.IsNullOrWhiteSpace(bodyModOverride?.HumanBaseCode)
                ? bodyModOverride!.HumanBaseCode
                : (!string.IsNullOrWhiteSpace(fallbackHumanBase) ? fallbackHumanBase! : "c0201");
            if (ApplyGlamourerProfileToModel(submeshes, glamourerProfile, MeasureSubjectLandmarks(submeshes, restBoneWorld), glamBase, objectIdx, EnsureBone))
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

        var bodyModAppliedLabel = string.Empty;
        if (bodyModOverride is { Preset: not BodyModProportionPreset.Native } ||
            bodyModOverride is { ForceSmallclothesAndBodyTex: true } ||
            bodyModOverride?.Payload is not null)
        {
            ApplyLiveBodyModToSubmeshes(submeshes, restWorld, bodyModOverride!, -1, EnsureBone);
            bodyModAppliedLabel = $" + Body Mod: {bodyModOverride.BodyModName} -> Human ({bodyModOverride.HumanBaseCode})";
        }
        else if (!hasTorsoOrLegs || isDemiSubject)
        {
            var autoHumanBase = !string.IsNullOrWhiteSpace(bodyModOverride?.HumanBaseCode)
                ? bodyModOverride!.HumanBaseCode
                : (!string.IsNullOrWhiteSpace(fallbackHumanBase) ? fallbackHumanBase! : "c0204");
            AppendFallbackBodyForHeadOnlyModel(submeshes, loadedPaths, autoHumanBase, EnsureBone);
        }

        if (glamourerProfile is not null && !string.IsNullOrWhiteSpace(glamourerProfile.DesignData))
        {
            var glamBase = !string.IsNullOrWhiteSpace(bodyModOverride?.HumanBaseCode)
                ? bodyModOverride!.HumanBaseCode
                : (!string.IsNullOrWhiteSpace(fallbackHumanBase) ? fallbackHumanBase! : "c0201");
            if (ApplyGlamourerProfileToModel(submeshes, glamourerProfile, MeasureSubjectLandmarks(submeshes, restWorld), glamBase, -1, EnsureBone))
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

}
