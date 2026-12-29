using System.Collections.Concurrent;
using System.Text;
using BoneForge.Models;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using Lumina.Excel.Sheets;
using CSGameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;
using CSObjectKind = FFXIVClientStructs.FFXIV.Client.Game.Object.ObjectKind;

namespace BoneForge.GameData;

public enum SpecialScreenKind : byte
{
    None = 0,
    Lobby = 1,
    CharacterWindow = 2,
    TryOn = 3,
    Inspect = 4,
    Cards = 5,
}

public sealed record CatalogEntityEntry(
    string Category,
    string Name,
    uint ModelCharaId,
    string SuggestedRaceGroupKey);

public sealed record LiveActorClassification(
    ushort ObjectIndex,
    uint EntityId,
    string Name,
    ObjectKind ObjectKind,
    bool IsLocalPlayer,
    bool IsPlayerCharacter,
    bool IsNpc,
    bool IsMinion,
    bool IsMount,
    bool IsFashionAccessory,
    bool IsUntargetable,
    uint ModelCharaId,
    byte RaceId,
    byte ClanId,
    byte Gender,
    bool IsChild,
    bool IsElderly,
    IReadOnlyList<string> CandidateGroupKeys,
    string SummaryLabel,
    bool WasAppearanceSwapped = false,
    SpecialScreenKind SpecialScreen = SpecialScreenKind.None,
    bool IsClientObject = false);

/// <summary>
/// Complete FFXIV Race / Clan / Gender / Age (Children & Elderly) / PC & NPC / Minion / Mount /
/// Fashion Accessory / Others model taxonomy & Lumina sheet catalog.
/// </summary>
public static unsafe class RaceGenderCatalog
{
    private readonly record struct OriginalPcIdentity(byte RaceId, byte ClanId, byte Gender, bool IsChild, bool IsElderly);

    private static readonly ConcurrentDictionary<uint, OriginalPcIdentity> OriginalPcIdentityByEntityId = new();
    private static readonly ConcurrentDictionary<ulong, OriginalPcIdentity> OriginalPcIdentityByContentId = new();
    private const uint NonUniqueCutsceneEntityId = 0xE0000000u;

    public static readonly (int ClanId, string ClanName, string RaceName)[] Clans =
    [
        (1, "Midlander", "Hyur"),
        (2, "Highlander", "Hyur"),
        (3, "Wildwood", "Elezen"),
        (4, "Duskwight", "Elezen"),
        (5, "Plainsfolk", "Lalafell"),
        (6, "Dunesfolk", "Lalafell"),
        (7, "Seeker of the Sun", "Miqo'te"),
        (8, "Keeper of the Moon", "Miqo'te"),
        (9, "Sea Wolf", "Roegadyn"),
        (10, "Hellsguard", "Roegadyn"),
        (11, "Raen", "Au Ra"),
        (12, "Xaela", "Au Ra"),
        (13, "Helions", "Hrothgar"),
        (14, "The Lost", "Hrothgar"),
        (15, "Rava", "Viera"),
        (16, "Veena", "Viera"),
    ];

    public static readonly IReadOnlyList<CustomizePlusGroupDefinition> AllGroups = BuildAllGroups();
    public static readonly IReadOnlyDictionary<string, CustomizePlusGroupDefinition> GroupByKey =
        AllGroups.ToDictionary(g => g.Key, StringComparer.OrdinalIgnoreCase);

    private static List<CustomizePlusGroupDefinition> BuildAllGroups()
    {
        var list = new List<CustomizePlusGroupDefinition>
        {
            // Row 1: Special
            new("base", "Base", "Fallback", CustomizePlusGroupCategory.Special),
            new("yourself", "Yourself", "Local PC", CustomizePlusGroupCategory.Special),
            new("children_npc", "Children (NPC)", "All Children", CustomizePlusGroupCategory.Special, IsNpc: true, IsChild: true),
            new("elderly_npc", "Elderly (NPC)", "All Elderly", CustomizePlusGroupCategory.Special, IsNpc: true, IsElderly: true),

            // Row 2: Generic PC / NPC
            new("player_m", "[M] Player", "Male PC", CustomizePlusGroupCategory.Generic, Gender: 0),
            new("player_f", "[F] Player", "Female PC", CustomizePlusGroupCategory.Generic, Gender: 1),
            new("npc_m", "[M] NPC", "Male NPC", CustomizePlusGroupCategory.Generic, Gender: 0, IsNpc: true),
            new("npc_f", "[F] NPC", "Female NPC", CustomizePlusGroupCategory.Generic, Gender: 1, IsNpc: true),

            // Row 3: Entities & Others
            new("minions", "Minions", "Companions", CustomizePlusGroupCategory.Entities),
            new("mounts", "Mounts", "All Mounts", CustomizePlusGroupCategory.Entities),
            new("ornaments", "Fashion Accessories", "Ornaments", CustomizePlusGroupCategory.Entities),
            new("untargetable", "Others", "Lowest Fallback", CustomizePlusGroupCategory.Entities),

            // Row 4: Children & Elderly by Gender
            new("children_m_npc", "[M] Children (NPC)", "Child Male", CustomizePlusGroupCategory.AgeGender, Gender: 0, IsNpc: true, IsChild: true),
            new("children_f_npc", "[F] Children (NPC)", "Child Female", CustomizePlusGroupCategory.AgeGender, Gender: 1, IsNpc: true, IsChild: true),
            new("elderly_m_npc", "[M] Elderly (NPC)", "Elderly Male", CustomizePlusGroupCategory.AgeGender, Gender: 0, IsNpc: true, IsElderly: true),
            new("elderly_f_npc", "[F] Elderly (NPC)", "Elderly Female", CustomizePlusGroupCategory.AgeGender, Gender: 1, IsNpc: true, IsElderly: true),
        };

        // Rows 5..20: Every Clan x 4 columns ([M] Clan, [F] Clan, [M] Clan (NPC), [F] Clan (NPC))
        foreach (var (clanId, clanName, _) in Clans)
        {
            list.Add(new($"clan_{clanId}_m_pc", $"[M] {clanName}", clanName, CustomizePlusGroupCategory.RaceClan, clanId, 0, IsNpc: false));
            list.Add(new($"clan_{clanId}_f_pc", $"[F] {clanName}", clanName, CustomizePlusGroupCategory.RaceClan, clanId, 1, IsNpc: false));
            list.Add(new($"clan_{clanId}_m_npc", $"[M] {clanName} (NPC)", $"{clanName} NPC", CustomizePlusGroupCategory.RaceClan, clanId, 0, IsNpc: true));
            list.Add(new($"clan_{clanId}_f_npc", $"[F] {clanName} (NPC)", $"{clanName} NPC", CustomizePlusGroupCategory.RaceClan, clanId, 1, IsNpc: true));
        }

        return list;
    }

    public static IReadOnlyList<string> ExpandGroupChain(string groupKey)
    {
        if (string.IsNullOrWhiteSpace(groupKey))
            return [];

        if (string.Equals(groupKey, "untargetable", StringComparison.OrdinalIgnoreCase))
            return ["untargetable"];

        var chain = new List<string> { groupKey };
        if (GroupByKey.TryGetValue(groupKey, out var def))
        {
            if (def.IsChild)
            {
                chain.Add("children_npc");
                if (def.Gender == 0) chain.Add("npc_m");
                else if (def.Gender == 1) chain.Add("npc_f");
            }
            else if (def.IsElderly)
            {
                chain.Add("elderly_npc");
                if (def.Gender == 0) chain.Add("npc_m");
                else if (def.Gender == 1) chain.Add("npc_f");
            }
            else if (def.Category == CustomizePlusGroupCategory.RaceClan)
            {
                if (def.IsNpc)
                    chain.Add(def.Gender == 0 ? "npc_m" : "npc_f");
                else
                    chain.Add(def.Gender == 0 ? "player_m" : "player_f");
            }
        }
        chain.Add("base");
        return chain.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static LiveActorClassification ClassifyLiveActor(
        IGameObject obj,
        IDataManager? dataManager = null,
        bool preferOriginalAppearance = false,
        IGameObject? cutsceneParentObj = null,
        IGameObject? localPlayerObj = null)
    {
        return ClassifyNativeActor(
            (CSGameObject*)obj.Address,
            dataManager,
            preferOriginalAppearance,
            SpecialScreenKind.None,
            isClientObject: false,
            cutsceneParentObj is not null ? (CSGameObject*)cutsceneParentObj.Address : null,
            localPlayerObj: localPlayerObj is not null ? (CSGameObject*)localPlayerObj.Address : null,
            nameOverride: obj.Name.TextValue);
    }

    public static LiveActorClassification ClassifyNativeActor(
        CSGameObject* csObj,
        IDataManager? dataManager = null,
        bool preferOriginalAppearance = false,
        SpecialScreenKind specialScreen = SpecialScreenKind.None,
        bool isClientObject = false,
        CSGameObject* cutsceneParentCs = null,
        CSGameObject* localPlayerObj = null,
        bool treatAsLocalPlayer = false,
        string? nameOverride = null)
    {
        if (csObj == null)
        {
            return new LiveActorClassification(
                0, 0, nameOverride ?? string.Empty, ObjectKind.None,
                false, false, false, false, false, false, true,
                0, 0, 0, 255, false, false, ["base", "untargetable"], "Invalid", false, specialScreen, isClientObject);
        }

        var objIndex = csObj->ObjectIndex;
        var entityId = csObj->EntityId;
        var baseId = csObj->BaseId;
        var kind = (ObjectKind)(byte)csObj->ObjectKind;

        var isCutsceneCloneOfPc = !isClientObject &&
                                  objIndex >= 200 &&
                                  ((cutsceneParentCs != null &&
                                    (ObjectKind)(byte)cutsceneParentCs->ObjectKind == ObjectKind.Pc) ||
                                   (csObj->IsCharacter() && ((Character*)csObj)->ContentId != 0));

        var isSpecialPcScreen = specialScreen is SpecialScreenKind.Lobby
            or SpecialScreenKind.CharacterWindow
            or SpecialScreenKind.TryOn
            or SpecialScreenKind.Inspect
            or SpecialScreenKind.Cards;

        var isPc = kind == ObjectKind.Pc || isCutsceneCloneOfPc || isSpecialPcScreen;
        var matchesLocalIdentity = localPlayerObj != null &&
                                   ((entityId != 0 && entityId != NonUniqueCutsceneEntityId && entityId == localPlayerObj->EntityId) ||
                                    (csObj->IsCharacter() && localPlayerObj->IsCharacter() &&
                                     ((Character*)csObj)->ContentId != 0 &&
                                     ((Character*)csObj)->ContentId == ((Character*)localPlayerObj)->ContentId));
        var isLocalPlayer = treatAsLocalPlayer ||
                            (!isClientObject && objIndex == 0 && kind == ObjectKind.Pc) ||
                            specialScreen is SpecialScreenKind.Lobby or SpecialScreenKind.CharacterWindow or SpecialScreenKind.TryOn ||
                            (specialScreen == SpecialScreenKind.Cards && (objIndex == 244 || isClientObject)) ||
                            (cutsceneParentCs != null && cutsceneParentCs->ObjectIndex == 0 && (ObjectKind)(byte)cutsceneParentCs->ObjectKind == ObjectKind.Pc && isPc) ||
                            (isPc && matchesLocalIdentity);
        var isMinion = !isSpecialPcScreen && kind == ObjectKind.Companion;
        var isMount = !isSpecialPcScreen && kind is ObjectKind.Mount or ObjectKind.FollowMount;
        var isOrnament = !isSpecialPcScreen && kind == ObjectKind.Ornament;
        var isNpc = !isPc && !isMinion && !isMount && !isOrnament;

        var isUntargetable = isSpecialPcScreen || isClientObject || !csObj->GetIsTargetable();
        uint modelCharaId = 0;

        byte visualRaceId = 0;
        byte visualClanId = 0;
        byte visualGender = 255;
        var visualIsChild = false;
        var visualIsElderly = false;
        string? primarySkeletonPath = null;
        CharacterBase.ModelType? drawModelType = null;

        byte origRaceId = 0;
        byte origClanId = 0;
        byte origGender = 255;
        var origIsChild = false;
        var origIsElderly = false;
        var hasOrigHumanTruth = false;
        var isNativeNonHumanOrig = false;

        if (csObj->DrawObject != null &&
            csObj->DrawObject->GetObjectType() == FFXIVClientStructs.FFXIV.Client.Graphics.Scene.ObjectType.CharacterBase)
        {
            var cb = (CharacterBase*)csObj->DrawObject;
            drawModelType = cb->GetModelType();
            if (drawModelType == CharacterBase.ModelType.Human)
            {
                var human = (Human*)cb;
                visualRaceId = human->Customize.Race;
                visualClanId = human->Customize.Tribe;
                visualGender = human->Customize.Sex;
                if (human->Customize.BodyType == 4)
                    visualIsChild = true;
                else if (IsElderlyCustomize(human->Customize.Race, human->Customize.Sex, human->Customize.BodyType, human->Customize.Face))
                    visualIsElderly = true;
            }

            if (cb->Skeleton != null &&
                cb->Skeleton->PartialSkeletons != null &&
                cb->Skeleton->PartialSkeletonCount > 0 &&
                cb->Skeleton->PartialSkeletons[0].SkeletonResourceHandle != null)
            {
                primarySkeletonPath = cb->Skeleton->PartialSkeletons[0].SkeletonResourceHandle->FileName.ToString();
            }
        }

        if (csObj->IsCharacter())
        {
            var csCh = (Character*)csObj;
            if (csCh->ModelContainer.ModelCharaId_2 > 0)
                modelCharaId = (uint)csCh->ModelContainer.ModelCharaId_2;
            else if (csCh->ModelContainer.ModelCharaId > 0)
                modelCharaId = (uint)csCh->ModelContainer.ModelCharaId;

            if (visualRaceId == 0)
            {
                var rawRace = csCh->DrawData.CustomizeData.Race;
                if (rawRace is >= 1 and <= 8)
                {
                    visualRaceId = rawRace;
                    visualClanId = csCh->DrawData.CustomizeData.Tribe;
                    visualGender = csCh->DrawData.CustomizeData.Sex;
                    var bodyType = csCh->DrawData.CustomizeData.BodyType;
                    var faceType = csCh->DrawData.CustomizeData.Face;
                    if (bodyType == 4)
                        visualIsChild = true;
                    else if (!visualIsChild && IsElderlyCustomize(visualRaceId, visualGender, bodyType, faceType))
                        visualIsElderly = true;
                }
            }
        }

        if (modelCharaId == 0 && cutsceneParentCs != null && cutsceneParentCs->IsCharacter())
        {
            var parentCh = (Character*)cutsceneParentCs;
            if (parentCh->ModelContainer.ModelCharaId_2 > 0)
                modelCharaId = (uint)parentCh->ModelContainer.ModelCharaId_2;
            else if (parentCh->ModelContainer.ModelCharaId > 0)
                modelCharaId = (uint)parentCh->ModelContainer.ModelCharaId;
        }

        if (visualGender > 1 && csObj->Sex <= 1 && (isPc || visualRaceId is >= 1 and <= 8 || csObj->Sex == 1))
            visualGender = csObj->Sex;

        byte mcType = 0;
        ushort mcModel = 0;

        // Resolve original pre-Glamourer identity from authoritative game/Lumina state when requested
        if (preferOriginalAppearance)
        {
            var identityCs = !isClientObject && objIndex >= 200 && cutsceneParentCs != null ? cutsceneParentCs : csObj;
            var effectiveEntityId = identityCs->EntityId != 0 && identityCs->EntityId != NonUniqueCutsceneEntityId
                ? identityCs->EntityId
                : 0u;
            var effectiveContentId = identityCs->IsCharacter()
                ? ((Character*)identityCs)->ContentId
                : 0ul;
            var effectiveKind = (ObjectKind)(byte)identityCs->ObjectKind;
            var effectiveBaseId = identityCs->BaseId != 0 ? identityCs->BaseId : baseId;

            if (isLocalPlayer && specialScreen != SpecialScreenKind.Lobby)
            {
                var ps = PlayerState.Instance();
                if (ps != null && ps->Race is >= 1 and <= 8 && ps->Sex <= 1)
                {
                    origRaceId = ps->Race;
                    origClanId = ps->Tribe;
                    origGender = ps->Sex;
                    hasOrigHumanTruth = true;
                }
                else if (localPlayerObj != null && localPlayerObj->Sex <= 1)
                {
                    origGender = localPlayerObj->Sex;
                    hasOrigHumanTruth = true;
                }
            }
            else if (isPc || effectiveKind == ObjectKind.Retainer)
            {
                // GameObject.Sex holds the true server-synced sex when uncorrupted by GPose clones.
                // Never treat uninitialized/GPose clone Sex on 0xE0000000 objects without a resolved parent as authoritative if already cached.
                byte? serverSex = identityCs != null && identityCs->Sex <= 1 ? identityCs->Sex : null;

                var foundCached = false;
                OriginalPcIdentity cachedPc = default;
                if (effectiveContentId != 0 && OriginalPcIdentityByContentId.TryGetValue(effectiveContentId, out cachedPc))
                    foundCached = true;
                else if (effectiveEntityId != 0 && OriginalPcIdentityByEntityId.TryGetValue(effectiveEntityId, out cachedPc))
                    foundCached = true;

                if (foundCached)
                {
                    origRaceId = cachedPc.RaceId;
                    origClanId = cachedPc.ClanId;
                    origGender = cachedPc.Gender <= 1 ? cachedPc.Gender : (serverSex ?? 255);
                    origIsChild = cachedPc.IsChild;
                    origIsElderly = cachedPc.IsElderly;
                    hasOrigHumanTruth = origGender <= 1;
                }
                else if (serverSex is { } sx)
                {
                    origGender = sx;
                    if (visualGender == sx && visualRaceId is >= 1 and <= 8)
                    {
                        origRaceId = visualRaceId;
                        origClanId = visualClanId;
                        origIsChild = visualIsChild;
                        origIsElderly = visualIsElderly;
                        var snapshot = new OriginalPcIdentity(origRaceId, origClanId, origGender, origIsChild, origIsElderly);
                        if (effectiveContentId != 0)
                        {
                            if (OriginalPcIdentityByContentId.Count > 512)
                                OriginalPcIdentityByContentId.Clear();
                            OriginalPcIdentityByContentId[effectiveContentId] = snapshot;
                        }
                        if (effectiveEntityId != 0)
                        {
                            if (OriginalPcIdentityByEntityId.Count > 512)
                                OriginalPcIdentityByEntityId.Clear();
                            OriginalPcIdentityByEntityId[effectiveEntityId] = snapshot;
                        }
                    }
                    hasOrigHumanTruth = true;
                }
            }
            else if (isNpc && dataManager is not null && effectiveBaseId > 0)
            {
                if (effectiveKind is ObjectKind.EventNpc or ObjectKind.Cutscene)
                {
                    var enpcSheet = dataManager.GetExcelSheet<ENpcBase>();
                    if (enpcSheet is not null && enpcSheet.TryGetRow(effectiveBaseId, out var enpc))
                    {
                        if (enpc.Race.RowId is >= 1 and <= 8 && enpc.Gender <= 1)
                        {
                            origRaceId = (byte)enpc.Race.RowId;
                            origClanId = (byte)enpc.Tribe.RowId;
                            origGender = enpc.Gender;
                            origIsChild = enpc.BodyType == 4;
                            origIsElderly = !origIsChild && IsElderlyCustomize(origRaceId, origGender, enpc.BodyType, enpc.Face);
                            hasOrigHumanTruth = true;
                        }
                        else if (enpc.ModelChara.RowId > 0)
                        {
                            if (modelCharaId == 0)
                                modelCharaId = enpc.ModelChara.RowId;
                            var mc = enpc.ModelChara.ValueNullable;
                            if (mc is { } mcVal)
                            {
                                mcType = mcVal.Type;
                                mcModel = mcVal.Model;
                                if (mcVal.Type == 1 && mcVal.Model > 0)
                                {
                                    origIsChild = enpc.BodyType == 4;
                                    if (enpc.Gender == 1 || (enpc.Gender == 0 && visualRaceId > 0 && visualGender == 0))
                                    {
                                        origGender = enpc.Gender;
                                        hasOrigHumanTruth = true;
                                    }
                                }
                                else if (mcVal.Type > 1 && visualRaceId > 0 && (modelCharaId == 0 || modelCharaId != enpc.ModelChara.RowId))
                                {
                                    isNativeNonHumanOrig = true;
                                }
                            }
                        }
                    }
                }
                else if (effectiveKind == ObjectKind.BattleNpc)
                {
                    var bnpcSheet = dataManager.GetExcelSheet<BNpcBase>();
                    if (bnpcSheet is not null && bnpcSheet.TryGetRow(effectiveBaseId, out var bnpc))
                    {
                        if (bnpc.BNpcCustomize.RowId > 0 &&
                            bnpc.BNpcCustomize.ValueNullable is { } bCust &&
                            bCust.Race.RowId is >= 1 and <= 8 &&
                            bCust.Gender <= 1)
                        {
                            origRaceId = (byte)bCust.Race.RowId;
                            origClanId = (byte)bCust.Tribe.RowId;
                            origGender = bCust.Gender;
                            origIsChild = bCust.BodyType == 4;
                            origIsElderly = !origIsChild && IsElderlyCustomize(origRaceId, origGender, bCust.BodyType, bCust.Face);
                            hasOrigHumanTruth = true;
                        }
                        else if (bnpc.ModelChara.RowId > 0 && bnpc.ModelChara.ValueNullable is { } mc)
                        {
                            if (modelCharaId == 0)
                                modelCharaId = bnpc.ModelChara.RowId;
                            mcType = mc.Type;
                            mcModel = mc.Model;
                            if (mc.Type == 1 && identityCs != null &&
                                (identityCs->Sex == 1 || (identityCs->Sex == 0 && visualRaceId > 0 && visualGender == 0)))
                            {
                                origGender = identityCs->Sex;
                                hasOrigHumanTruth = true;
                            }
                            else if (mc.Type > 1 && visualRaceId > 0 && (modelCharaId == 0 || modelCharaId != bnpc.ModelChara.RowId))
                            {
                                isNativeNonHumanOrig = true;
                            }
                        }
                    }
                }
            }
        }

        if (modelCharaId > 0 && mcType == 0 && dataManager is not null)
        {
            var mcSheet = dataManager.GetExcelSheet<ModelChara>();
            if (mcSheet is not null && mcSheet.TryGetRow(modelCharaId, out var mcRow))
            {
                mcType = mcRow.Type;
                mcModel = mcRow.Model;
            }
        }

        byte raceId;
        byte clanId;
        byte gender;
        bool isChild;
        bool isElderly;
        var wasAppearanceSwapped = false;

        if (preferOriginalAppearance && isNativeNonHumanOrig && visualRaceId > 0)
        {
            raceId = 0;
            clanId = 0;
            gender = 255;
            isChild = false;
            isElderly = false;
            wasAppearanceSwapped = true;
        }
        else if (preferOriginalAppearance && hasOrigHumanTruth)
        {
            gender = origGender;
            if (visualGender <= 1 && origGender <= 1 && visualGender != origGender)
            {
                raceId = origRaceId;
                clanId = origClanId;
                isChild = origIsChild;
                isElderly = origIsElderly;
                wasAppearanceSwapped = true;
            }
            else
            {
                raceId = origRaceId != 0 ? origRaceId : visualRaceId;
                clanId = origClanId != 0 ? origClanId : visualClanId;
                isChild = origIsChild || visualIsChild;
                isElderly = origIsElderly || visualIsElderly;
                if (origRaceId != 0 && visualRaceId != 0 && origRaceId != visualRaceId)
                    wasAppearanceSwapped = true;
            }
        }
        else
        {
            raceId = visualRaceId;
            clanId = visualClanId;
            gender = visualGender;
            isChild = visualIsChild;
            isElderly = visualIsElderly;
        }

        var actorName = !string.IsNullOrWhiteSpace(nameOverride) ? nameOverride.Trim() : ReadGameObjectName(csObj);
        if (string.IsNullOrWhiteSpace(actorName) && cutsceneParentCs != null)
            actorName = ReadGameObjectName(cutsceneParentCs);
        if (string.IsNullOrWhiteSpace(actorName) && isLocalPlayer && localPlayerObj != null)
            actorName = ReadGameObjectName(localPlayerObj);
        if (string.IsNullOrWhiteSpace(actorName) && dataManager is not null)
        {
            var lookupBaseId = baseId != 0
                ? baseId
                : (cutsceneParentCs != null ? cutsceneParentCs->BaseId : 0u);
            if (lookupBaseId > 0 && (isNpc || kind is ObjectKind.EventNpc or ObjectKind.Cutscene))
            {
                var residentSheet = dataManager.GetExcelSheet<ENpcResident>();
                if (residentSheet is not null && residentSheet.TryGetRow(lookupBaseId, out var resRow))
                {
                    var resName = resRow.Singular.ExtractText().Trim();
                    if (!string.IsNullOrWhiteSpace(resName))
                        actorName = resName;
                }
            }
        }

        if ((raceId == 0 || gender > 1) && !isMinion && !isMount && !isOrnament)
        {
            if (TryInferFromNameAndDatabase(
                    actorName,
                    modelCharaId,
                    mcType,
                    mcModel,
                    primarySkeletonPath,
                    out var infRace,
                    out var infClan,
                    out var infGender,
                    out var infChild,
                    out var infElderly))
            {
                if (raceId == 0 && infRace != 0) raceId = infRace;
                if (clanId == 0 && infClan != 0) clanId = infClan;
                if (infGender <= 1 && (gender > 1 || (!hasOrigHumanTruth && visualRaceId == 0)))
                    gender = infGender;
                isChild |= infChild;
                isElderly |= infElderly;
            }
        }

        if (gender > 1 && csObj->Sex <= 1 && (drawModelType is null or CharacterBase.ModelType.Human || mcType == 1))
            gender = csObj->Sex;

        if (clanId == 0 && raceId is >= 1 and <= 8)
            clanId = (byte)((raceId - 1) * 2 + 1);

        var chain = new List<string>();
        if (isLocalPlayer)
            chain.Add("yourself");

        if (isMinion)
        {
            chain.Add("minions");
        }
        else if (isMount)
        {
            chain.Add("mounts");
        }
        else if (isOrnament)
        {
            chain.Add("ornaments");
        }
        else if (isPc)
        {
            if (clanId is >= 1 and <= 16 && gender <= 1)
                chain.Add($"clan_{clanId}_{(gender == 0 ? "m" : "f")}_pc");
            if (gender <= 1)
                chain.Add(gender == 0 ? "player_m" : "player_f");
        }
        else
        {
            if (isChild)
            {
                if (gender <= 1)
                    chain.Add(gender == 0 ? "children_m_npc" : "children_f_npc");
                chain.Add("children_npc");
            }
            else if (isElderly)
            {
                if (gender <= 1)
                    chain.Add(gender == 0 ? "elderly_m_npc" : "elderly_f_npc");
                chain.Add("elderly_npc");
            }

            if (clanId is >= 1 and <= 16 && gender <= 1)
                chain.Add($"clan_{clanId}_{(gender == 0 ? "m" : "f")}_npc");

            if (gender <= 1)
                chain.Add(gender == 0 ? "npc_m" : "npc_f");
        }

        chain.Add("base");

        if (isUntargetable || (raceId == 0 && !isPc && !isMinion && !isMount && !isOrnament))
            chain.Add("untargetable");

        var summaryParts = new List<string>();
        if (specialScreen != SpecialScreenKind.None)
            summaryParts.Add(specialScreen.ToString());
        if (isLocalPlayer) summaryParts.Add("Yourself");
        else if (isPc) summaryParts.Add("Player");
        else if (isMinion) summaryParts.Add("Minion");
        else if (isMount) summaryParts.Add("Mount");
        else if (isOrnament) summaryParts.Add("Fashion Accessory");
        else summaryParts.Add("NPC");

        if (gender == 0) summaryParts.Add("Male");
        else if (gender == 1) summaryParts.Add("Female");

        if (clanId is >= 1 and <= 16)
        {
            var clan = Clans[clanId - 1];
            summaryParts.Add($"{clan.RaceName} ({clan.ClanName})");
        }
        if (isChild) summaryParts.Add("Child");
        if (isElderly) summaryParts.Add("Elderly");
        if (isUntargetable && specialScreen == SpecialScreenKind.None) summaryParts.Add("Others");
        if (wasAppearanceSwapped) summaryParts.Add("Orig Gender/Race");

        return new LiveActorClassification(
            objIndex,
            entityId,
            string.IsNullOrWhiteSpace(actorName) ? $"Object #{objIndex}" : actorName,
            kind,
            isLocalPlayer,
            isPc,
            isNpc,
            isMinion,
            isMount,
            isOrnament,
            isUntargetable,
            modelCharaId,
            raceId,
            clanId,
            gender,
            isChild,
            isElderly,
            chain.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            string.Join(" · ", summaryParts),
            wasAppearanceSwapped,
            specialScreen,
            isClientObject);
    }

    public static string ReadGameObjectName(CSGameObject* csObj)
    {
        if (csObj == null)
            return string.Empty;
        var span = csObj->Name;
        var nullIdx = span.IndexOf((byte)0);
        var slice = nullIdx >= 0 ? span[..nullIdx] : span;
        return slice.Length > 0 ? Encoding.UTF8.GetString(slice).Trim() : string.Empty;
    }

    private static bool IsElderlyCustomize(byte raceId, byte gender, byte bodyType, byte faceType)
    {
        // Only BodyType == 2 denotes an elderly FFXIV body rig; adult custom NPC faces frequently use IDs 150-240.
        return bodyType == 2;
    }

    private static bool TryInferFromNameAndDatabase(
        string name,
        uint modelCharaId,
        byte mcType,
        ushort mcModel,
        string? skeletonPath,
        out byte raceId,
        out byte clanId,
        out byte gender,
        out bool isChild,
        out bool isElderly)
    {
        raceId = 0;
        clanId = 0;
        gender = 255;
        isChild = false;
        isElderly = false;

        var skel = skeletonPath ?? string.Empty;
        var demiModel = mcType == 2 && mcModel > 0
            ? mcModel
            : (modelCharaId is >= 1000 and <= 1999 ? (ushort)modelCharaId : (ushort)0);

        if (demiModel == 1074 ||
            skel.Contains("/d1074/", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Meteion", StringComparison.OrdinalIgnoreCase))
        {
            raceId = 1; clanId = 1; gender = 1; isChild = true;
            return true;
        }
        if (demiModel == 1048 ||
            skel.Contains("/d1048/", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Gaia", StringComparison.OrdinalIgnoreCase))
        {
            raceId = 1; clanId = 1; gender = 1;
            return true;
        }
        if (demiModel == 1078 ||
            skel.Contains("/d1078/", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("Zero", StringComparison.OrdinalIgnoreCase))
        {
            raceId = 1; clanId = 1; gender = 1;
            return true;
        }
        if (demiModel == 1088 ||
            skel.Contains("/d1088/", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Sphene", StringComparison.OrdinalIgnoreCase))
        {
            raceId = 1; clanId = 1; gender = 1;
            return true;
        }
        if (demiModel == 1024 ||
            skel.Contains("/d1024/", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Yotsuyu", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Tsuyu", StringComparison.OrdinalIgnoreCase))
        {
            raceId = 1; clanId = 1; gender = 1;
            return true;
        }
        if (demiModel is 1034 or 1035 ||
            skel.Contains("/d1034/", StringComparison.OrdinalIgnoreCase) ||
            skel.Contains("/d1035/", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Feo Ul", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Titania", StringComparison.OrdinalIgnoreCase))
        {
            raceId = 1; clanId = 1; gender = 1; isChild = true;
            return true;
        }
        if (demiModel == 1069 ||
            skel.Contains("/d1069/", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Loporrit", StringComparison.OrdinalIgnoreCase))
        {
            raceId = 1; clanId = 1; gender = 1; isChild = true;
            return true;
        }
        if (demiModel == 1019 ||
            skel.Contains("/d1019/", StringComparison.OrdinalIgnoreCase))
        {
            raceId = 1; clanId = 1; gender = 1;
            return true;
        }
        if (name.Contains("Emet-Selch", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Solus", StringComparison.OrdinalIgnoreCase))
        {
            raceId = 1; clanId = 1; gender = 0;
            return true;
        }

        // Infer Human race/gender/child from primary skeleton path (e.g. chara/human/c0201/... or c0104)
        var humanIdx = skel.IndexOf("chara/human/c", StringComparison.OrdinalIgnoreCase);
        if (humanIdx >= 0 && humanIdx + 17 <= skel.Length)
        {
            var codeSpan = skel.AsSpan(humanIdx + 13, 4);
            if (int.TryParse(codeSpan, out var cCode))
            {
                var body = cCode % 100;
                var typeCode = cCode / 100;
                isChild = body == 4;
                switch (typeCode)
                {
                    case 1: raceId = 1; clanId = 1; gender = 0; return true;
                    case 2: raceId = 1; clanId = 1; gender = 1; return true;
                    case 3: raceId = 1; clanId = 2; gender = 0; return true;
                    case 4: raceId = 1; clanId = 2; gender = 1; return true;
                    case 5: raceId = 2; clanId = 3; gender = 0; return true;
                    case 6: raceId = 2; clanId = 3; gender = 1; return true;
                    case 7: raceId = 4; clanId = 7; gender = 0; return true;
                    case 8: raceId = 4; clanId = 7; gender = 1; return true;
                    case 9: raceId = 5; clanId = 9; gender = 0; return true;
                    case 10: raceId = 5; clanId = 9; gender = 1; return true;
                    case 11: raceId = 3; clanId = 5; gender = 0; return true;
                    case 12: raceId = 3; clanId = 5; gender = 1; return true;
                    case 13: raceId = 6; clanId = 11; gender = 0; return true;
                    case 14: raceId = 6; clanId = 11; gender = 1; return true;
                    case 15: raceId = 7; clanId = 13; gender = 0; return true;
                    case 16: raceId = 7; clanId = 13; gender = 1; return true;
                    case 17: raceId = 8; clanId = 15; gender = 0; return true;
                    case 18: raceId = 8; clanId = 15; gender = 1; return true;
                }
            }
        }

        if (name.Contains("Elder ", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Louisoix", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Matoya", StringComparison.OrdinalIgnoreCase))
        {
            isElderly = true;
            return true;
        }

        return false;
    }

    public static List<CatalogEntityEntry> LoadCatalogEntities(IDataManager dataManager, string categoryFilter, string query, int maxResults = 80)
    {
        var results = new List<CatalogEntityEntry>();
        var q = (query ?? string.Empty).Trim();

        if (categoryFilter is "All" or "Minion")
        {
            var sheet = dataManager.GetExcelSheet<Lumina.Excel.Sheets.Companion>();
            if (sheet is not null)
            {
                foreach (var row in sheet)
                {
                    var name = row.Singular.ExtractText().Trim();
                    if (string.IsNullOrWhiteSpace(name))
                        continue;
                    if (!string.IsNullOrEmpty(q) && !name.Contains(q, StringComparison.OrdinalIgnoreCase))
                        continue;
                    results.Add(new("Minion", name, row.Model.RowId, InferSuggestedRaceGroupForEntity(name, "Minion")));
                    if (results.Count >= maxResults)
                        return results;
                }
            }
        }

        if (categoryFilter is "All" or "Mount")
        {
            var sheet = dataManager.GetExcelSheet<Lumina.Excel.Sheets.Mount>();
            if (sheet is not null)
            {
                foreach (var row in sheet)
                {
                    var name = row.Singular.ExtractText().Trim();
                    if (string.IsNullOrWhiteSpace(name))
                        continue;
                    if (!string.IsNullOrEmpty(q) && !name.Contains(q, StringComparison.OrdinalIgnoreCase))
                        continue;
                    results.Add(new("Mount", name, row.ModelChara.RowId, "mounts"));
                    if (results.Count >= maxResults)
                        return results;
                }
            }
        }

        if (categoryFilter is "All" or "Fashion Accessory")
        {
            var sheet = dataManager.GetExcelSheet<Lumina.Excel.Sheets.Ornament>();
            if (sheet is not null)
            {
                foreach (var row in sheet)
                {
                    var name = row.Singular.ExtractText().Trim();
                    if (string.IsNullOrWhiteSpace(name))
                        continue;
                    if (!string.IsNullOrEmpty(q) && !name.Contains(q, StringComparison.OrdinalIgnoreCase))
                        continue;
                    results.Add(new("Fashion Accessory", name, row.Model, "ornaments"));
                    if (results.Count >= maxResults)
                        return results;
                }
            }
        }

        return results;
    }

    private static string InferSuggestedRaceGroupForEntity(string name, string category)
    {
        if (name.Contains("Y'shtola", StringComparison.OrdinalIgnoreCase)) return "clan_7_f_npc";
        if (name.Contains("Alphinaud", StringComparison.OrdinalIgnoreCase)) return "children_m_npc";
        if (name.Contains("Alisaie", StringComparison.OrdinalIgnoreCase)) return "children_f_npc";
        if (name.Contains("Ryne", StringComparison.OrdinalIgnoreCase) || name.Contains("Meteion", StringComparison.OrdinalIgnoreCase)) return "children_f_npc";
        if (name.Contains("Krile", StringComparison.OrdinalIgnoreCase) || name.Contains("Nanamo", StringComparison.OrdinalIgnoreCase)) return "clan_6_f_npc";
        if (name.Contains("G'raha", StringComparison.OrdinalIgnoreCase)) return "clan_7_m_npc";
        if (name.Contains("Gaia", StringComparison.OrdinalIgnoreCase) || name.Contains("Minfilia", StringComparison.OrdinalIgnoreCase)) return "clan_1_f_npc";
        if (name.Contains("Thancred", StringComparison.OrdinalIgnoreCase)) return "clan_1_m_npc";
        if (name.Contains("Urianger", StringComparison.OrdinalIgnoreCase) || name.Contains("Estinien", StringComparison.OrdinalIgnoreCase) || name.Contains("Aymeric", StringComparison.OrdinalIgnoreCase)) return "clan_3_m_npc";
        if (name.Contains("Wuk Lamat", StringComparison.OrdinalIgnoreCase)) return "clan_13_f_npc";
        return category == "Minion" ? "minions" : category == "Mount" ? "mounts" : "ornaments";
    }
}
