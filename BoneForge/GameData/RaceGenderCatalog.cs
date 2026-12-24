using System.Collections.Concurrent;
using BoneForge.Models;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using Lumina.Excel.Sheets;
using CSGameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace BoneForge.GameData;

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
    bool WasAppearanceSwapped = false);

/// <summary>
/// Complete FFXIV Race / Clan / Gender / Age (Children & Elderly) / PC & NPC / Minion / Mount /
/// Fashion Accessory / Others model taxonomy & Lumina sheet catalog.
/// </summary>
public static unsafe class RaceGenderCatalog
{
    private readonly record struct OriginalPcIdentity(byte RaceId, byte ClanId, byte Gender, bool IsChild, bool IsElderly);

    private static readonly ConcurrentDictionary<uint, OriginalPcIdentity> OriginalPcIdentityByEntityId = new();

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
        bool preferOriginalAppearance = false)
    {
        var kind = obj.ObjectKind;
        var isLocalPlayer = obj.ObjectIndex == 0 && kind == ObjectKind.Pc;
        var isPc = kind == ObjectKind.Pc;
        var isMinion = kind == ObjectKind.Companion;
        var isMount = kind is ObjectKind.Mount or ObjectKind.FollowMount;
        var isOrnament = kind == ObjectKind.Ornament;
        var isNpc = !isPc && !isMinion && !isMount && !isOrnament;

        var isUntargetable = !obj.IsTargetable;
        uint modelCharaId = 0;

        byte visualRaceId = 0;
        byte visualClanId = 0;
        byte visualGender = 255;
        var visualIsChild = false;
        var visualIsElderly = false;

        byte origRaceId = 0;
        byte origClanId = 0;
        byte origGender = 255;
        var origIsChild = false;
        var origIsElderly = false;
        var hasOrigHumanTruth = false;
        var isNativeNonHumanOrig = false;

        var csObj = (CSGameObject*)obj.Address;
        if (csObj != null)
        {
            if (!csObj->GetIsTargetable())
                isUntargetable = true;

            if (csObj->DrawObject != null &&
                csObj->DrawObject->GetObjectType() == FFXIVClientStructs.FFXIV.Client.Graphics.Scene.ObjectType.CharacterBase)
            {
                var cb = (CharacterBase*)csObj->DrawObject;
                if (cb->GetModelType() == CharacterBase.ModelType.Human)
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
            }
        }

        if (csObj != null && csObj->IsCharacter())
        {
            var csCh = (Character*)csObj;
            if (csCh->ModelContainer.ModelCharaId > 0)
                modelCharaId = (uint)csCh->ModelContainer.ModelCharaId;
        }

        if (obj is ICharacter ch)
        {
            var rawRace = ch.Customize[(int)CustomizeIndex.Race];
            if (rawRace is >= 1 and <= 8)
            {
                if (visualRaceId == 0)
                    visualRaceId = rawRace;
                if (visualClanId == 0)
                    visualClanId = ch.Customize[(int)CustomizeIndex.Tribe];
                if (visualGender == 255)
                    visualGender = ch.Customize[(int)CustomizeIndex.Gender];

                var bodyType = ch.Customize[(int)CustomizeIndex.ModelType];
                var faceType = ch.Customize[(int)CustomizeIndex.FaceType];
                if (bodyType == 4)
                    visualIsChild = true;
                else if (!visualIsChild && IsElderlyCustomize(visualRaceId, visualGender, bodyType, faceType))
                    visualIsElderly = true;
            }
        }

        // Resolve original pre-Glamourer identity from authoritative game/Lumina state when requested
        if (preferOriginalAppearance)
        {
            if (isLocalPlayer)
            {
                var ps = PlayerState.Instance();
                if (ps != null && ps->Race is >= 1 and <= 8 && ps->Sex <= 1)
                {
                    origRaceId = ps->Race;
                    origClanId = ps->Tribe;
                    origGender = ps->Sex;
                    hasOrigHumanTruth = true;
                }
            }
            else if (isPc)
            {
                // Character/GameObject.Sex holds the true server-synced sex even when Glamourer swaps DrawObject/DrawData
                byte? serverSex = csObj != null && csObj->Sex <= 1 ? csObj->Sex : null;

                if (obj.EntityId != 0 && OriginalPcIdentityByEntityId.TryGetValue(obj.EntityId, out var cachedPc))
                {
                    origRaceId = cachedPc.RaceId;
                    origClanId = cachedPc.ClanId;
                    origGender = serverSex ?? cachedPc.Gender;
                    origIsChild = cachedPc.IsChild;
                    origIsElderly = cachedPc.IsElderly;
                    hasOrigHumanTruth = origRaceId is >= 1 and <= 8 && origGender <= 1;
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
                        if (obj.EntityId != 0)
                        {
                            if (OriginalPcIdentityByEntityId.Count > 512)
                                OriginalPcIdentityByEntityId.Clear();
                            OriginalPcIdentityByEntityId[obj.EntityId] =
                                new OriginalPcIdentity(origRaceId, origClanId, origGender, origIsChild, origIsElderly);
                        }
                    }
                    hasOrigHumanTruth = true;
                }
            }
            else if (isNpc && dataManager is not null && obj.BaseId > 0)
            {
                if (kind == ObjectKind.EventNpc)
                {
                    var enpcSheet = dataManager.GetExcelSheet<ENpcBase>();
                    if (enpcSheet is not null && enpcSheet.TryGetRow(obj.BaseId, out var enpc))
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
                            var mc = enpc.ModelChara.ValueNullable;
                            if (mc is { Type: 1, Model: > 0 } && enpc.Gender <= 1)
                            {
                                origGender = enpc.Gender;
                                origIsChild = enpc.BodyType == 4;
                                hasOrigHumanTruth = true;
                            }
                            else if (mc is { Type: > 1 })
                            {
                                isNativeNonHumanOrig = true;
                            }
                        }
                    }
                }
                else if (kind == ObjectKind.BattleNpc)
                {
                    var bnpcSheet = dataManager.GetExcelSheet<BNpcBase>();
                    if (bnpcSheet is not null && bnpcSheet.TryGetRow(obj.BaseId, out var bnpc))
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
                        else if (bnpc.ModelChara.RowId > 0 && bnpc.ModelChara.ValueNullable is { Type: > 1 })
                        {
                            isNativeNonHumanOrig = true;
                        }
                    }
                }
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
            // Non-human model Glamourer/BoneForge-swapped into a Human rig: preserve non-human classification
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
                // Glamourer swapped gender: use original pre-swap Race/Clan if recorded, otherwise drop swapped cross-gender Clan
                // so a swapped Viera/Miqo/Hyur won't hit the wrong clan while original gender (e.g. [M] Player / [M] NPC) still applies cleanly.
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

        // Check known child/elderly Demi-Human or story ENpc entries if Customize bytes weren't populated
        var actorName = obj.Name.TextValue ?? string.Empty;
        if (raceId == 0 && !isPc && !isMinion && !isMount && !isOrnament && dataManager is not null && !string.IsNullOrWhiteSpace(actorName))
        {
            if (TryInferFromNameAndDatabase(actorName, modelCharaId, out var infRace, out var infClan, out var infGender, out var infChild, out var infElderly))
            {
                if (raceId == 0) raceId = infRace;
                if (clanId == 0) clanId = infClan;
                if (gender == 255) gender = infGender;
                isChild |= infChild;
                isElderly |= infElderly;
            }
        }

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
            // NPC / Retainer / Cutscene / Demi-Human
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

        // "Others" (key "untargetable") is placed at the lowest priority beneath all matching
        // entity, age, clan, and gender groups — only matching if nothing else matched above "base".
        if (isUntargetable || (raceId == 0 && !isPc && !isMinion && !isMount && !isOrnament))
            chain.Add("untargetable");

        chain.Add("base");

        var summaryParts = new List<string>();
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
        if (isUntargetable) summaryParts.Add("Others");
        if (wasAppearanceSwapped) summaryParts.Add("Orig Gender/Race");

        return new LiveActorClassification(
            obj.ObjectIndex,
            obj.EntityId,
            string.IsNullOrWhiteSpace(actorName) ? $"Object #{obj.ObjectIndex}" : actorName,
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
            wasAppearanceSwapped);
    }

    private static bool IsElderlyCustomize(byte raceId, byte gender, byte bodyType, byte faceType)
    {
        // FFXIV NPC elderly faces typically use high special face IDs or BodyType == 2
        if (bodyType == 2)
            return true;

        // Many ARR-DT elderly NPCs use face indices 100-109 or 120+ with wrinkled/bearded head slots
        // Keep conservative range so normal custom Scion faces (e.g., Y'shtola 101) aren't falsely tagged unless bodyType==2 or known range
        return faceType is >= 150 and <= 240;
    }

    private static bool TryInferFromNameAndDatabase(
        string name,
        uint modelCharaId,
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

        if (modelCharaId == 1074 || name.Contains("Meteion", StringComparison.OrdinalIgnoreCase))
        {
            raceId = 1; clanId = 1; gender = 1; isChild = true;
            return true;
        }
        if (modelCharaId == 1048 || name.Contains("Gaia", StringComparison.OrdinalIgnoreCase))
        {
            raceId = 1; clanId = 1; gender = 1;
            return true;
        }
        if (modelCharaId == 1078 || name.Equals("Zero", StringComparison.OrdinalIgnoreCase))
        {
            raceId = 1; clanId = 1; gender = 1;
            return true;
        }
        if (modelCharaId == 1088 || name.Contains("Sphene", StringComparison.OrdinalIgnoreCase))
        {
            raceId = 1; clanId = 1; gender = 1;
            return true;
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
