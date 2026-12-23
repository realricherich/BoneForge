using System.Numerics;
using BoneForge.Models;

namespace BoneForge.GameData;

public sealed record DemihumanEntry(
    string Id,
    string Name,
    string Category,
    string AssetCode,
    uint ModelCharaId,
    string TargetHumanBase,
    string SkeletonPath,
    string Notes,
    IReadOnlyList<string> UniqueNativeBones,
    IReadOnlyList<BoneInjectionRule> HumanConversionRules,
    uint EnpcRowId = 0,
    IReadOnlyList<uint>? MergedEnpcRowIds = null,
    IReadOnlyList<uint>? MergedModelCharaIds = null,
    string Expansion = "SHB");

public sealed record NormalNpcPreset(
    string Id,
    string Name,
    string Expansion,
    string AssetCode,
    uint EnpcRowId,
    uint ModelCharaId,
    string HumanBaseCode,
    string Notes);

/// <summary>
/// Curated catalog and helper rules for converting FFXIV Demi-Humans (dXXXX / ModelChara.Type == 2)
/// cleanly into cohesive playable Humans (c0204/c0104 Child or c0201/c0101 Adult) in the Model Viewer
/// and Penumbra/Glamourer IPC, plus curated Story/Normal NPCs across every FFXIV expansion.
/// </summary>
public static class DemihumanCatalog
{
    public static readonly (string Code, string Label)[] Expansions =
    [
        ("ALL", "All Expansions"),
        ("ARR", "A Realm Reborn (2.x)"),
        ("HW", "Heavensward (3.x)"),
        ("SB", "Stormblood (4.x)"),
        ("SHB", "Shadowbringers (5.x)"),
        ("EW", "Endwalker (6.x)"),
        ("DT", "Dawntrail (7.x)"),
    ];

    public static string InferExpansionFromEnpcRowId(uint rowId) => rowId switch
    {
        0 => "ARR",
        < 1011200 => "ARR",
        < 1018000 => "HW",
        < 1026000 => "SB",
        < 1037000 => "SHB",
        < 1047000 => "EW",
        _ => "DT",
    };

    public static bool IsHumanBodyExcludedName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;

        var trimmed = name.Trim();
        return string.Equals(trimmed, "Ryne", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("Ryne ", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(trimmed, "Visna", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("Visna ", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(trimmed, "Minfilia", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("Minfilia ", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsExcludedNonHumanModelId(uint modelId) => false;

    public static bool IsNonHumanCreatureOrTribeName(string? name) => false;

    private static BoneInjectionRule MakeHumanRule(
        string boneName,
        string sourceTag,
        string category,
        string parent,
        string[] fallbacks,
        Vector3 refTrans,
        Vector3 liveScale,
        string[]? proxies = null,
        float proxyWeight = 0.7f,
        int partialSlot = 0) => new()
    {
        BoneName = boneName,
        SourceMod = sourceTag,
        Category = category,
        ParentBoneName = parent,
        FallbackParents = [.. fallbacks],
        PartialSkeletonIndex = partialSlot,
        ReferenceTranslation = refTrans,
        LiveScale = liveScale,
        ProxyNativeBones = proxies is null ? [] : [.. proxies],
        ProxyWeight = proxyWeight,
        PropagateToChildren = true,
        SyncWithCustomizePlus = true,
        Enabled = true,
    };

    private static List<BoneInjectionRule> StandardHumanConversionKit(
        string tag,
        Vector3 torsoScale,
        Vector3 limbScale,
        params BoneInjectionRule[] extraRules)
    {
        var list = new List<BoneInjectionRule>
        {
            MakeHumanRule("n_hara", tag, "Torso", "n_root", [], new(0, 0.92f, 0), Vector3.One),
            MakeHumanRule("j_mune_l", tag, "Chest", "j_sebo_c", ["j_sebo_b", "n_hara"], new(0.082f, 0.045f, 0.112f), Vector3.One),
            MakeHumanRule("j_mune_r", tag, "Chest", "j_sebo_c", ["j_sebo_b", "n_hara"], new(-0.082f, 0.045f, 0.112f), Vector3.One),
            MakeHumanRule("j_siri_l", tag, "Pelvis & Glutes", "j_kosi", ["n_hara", "n_root"], new(0.08f, -0.045f, -0.075f), Vector3.One),
            MakeHumanRule("j_siri_r", tag, "Pelvis & Glutes", "j_kosi", ["n_hara", "n_root"], new(-0.08f, -0.045f, -0.075f), Vector3.One),
            MakeHumanRule("j_sako_l", tag, "Torso", "j_sebo_c", ["j_sebo_b"], new(0.06f, 0.11f, 0.02f), Vector3.One),
            MakeHumanRule("j_sako_r", tag, "Torso", "j_sebo_c", ["j_sebo_b"], new(-0.06f, 0.11f, 0.02f), Vector3.One),
            MakeHumanRule("j_ude_a_l", tag, "Limbs", "j_sebo_c", ["j_sebo_b"], new(0.17f, 0.06f, 0), Vector3.One),
            MakeHumanRule("j_ude_a_r", tag, "Limbs", "j_sebo_c", ["j_sebo_b"], new(-0.17f, 0.06f, 0), Vector3.One),
            MakeHumanRule("j_asi_a_l", tag, "Limbs", "j_kosi", ["n_hara"], new(0.09f, -0.05f, 0), Vector3.One),
            MakeHumanRule("j_asi_a_r", tag, "Limbs", "j_kosi", ["n_hara"], new(-0.09f, -0.05f, 0), Vector3.One),
            MakeHumanRule("j_mimi_l", tag, "Head & Face", "j_kao", ["j_kubi"], new(0.08f, 0.03f, -0.01f), Vector3.One, null, 0.65f, 1),
            MakeHumanRule("j_mimi_r", tag, "Head & Face", "j_kao", ["j_kubi"], new(-0.08f, 0.03f, -0.01f), Vector3.One, null, 0.65f, 1),
        };
        list[0].ReferenceScale = torsoScale;
        list[7].ReferenceScale = limbScale;
        list[8].ReferenceScale = limbScale;
        list[9].ReferenceScale = limbScale;
        list[10].ReferenceScale = limbScale;
        list.AddRange(extraRules);
        return list;
    }

    private static readonly IReadOnlyList<BoneInjectionRule> SharedDefaultHumanRules =
        StandardHumanConversionKit("Demi-Human -> Human", Vector3.One, Vector3.One);

    public static IReadOnlyList<BoneInjectionRule> CreateDefaultHumanConversionRules(string tag)
        => SharedDefaultHumanRules;

    public static readonly IReadOnlyList<NormalNpcPreset> NormalNpcs =
    [
        // A Realm Reborn (2.x)
        new("npc_yshtola", "Y'shtola Rhul", "ARR", "c0801", 1003538, 0, "c0801", "Miqo'te Seeker of the Sun Scion scholar (ARR–DT). Supports Body Mod skin & smallclothes parity."),
        new("npc_thancred", "Thancred Waters", "ARR", "c0101", 1003539, 0, "c0101", "Midlander Hyur Scion rogue/gunbreaker."),
        new("npc_alphinaud", "Alphinaud Leveilleur", "ARR", "c0504", 1004338, 0, "c0504", "Child Elezen Scion twin."),
        new("npc_alisaie", "Alisaie Leveilleur", "ARR", "c0604", 1004339, 0, "c0604", "Child Elezen Scion red mage."),
        new("npc_urianger", "Urianger Augurelt", "ARR", "c0501", 1001247, 0, "c0501", "Adult Elezen Scion archon."),
        new("npc_minfilia", "Minfilia Warde", "ARR", "c0201", 1001256, 0, "c0201", "Midlander Hyur leader of the Scions of the Seventh Dawn."),
        new("npc_kane_senna", "Kan-E-Senna", "ARR", "c0201", 1001200, 0, "c0201", "Elder Seedseer of Gridania (Padjal Midlander)."),
        new("npc_raubahn", "Raubahn Aldynn", "ARR", "c0301", 1001800, 0, "c0301", "Highlander Hyur General of the Immortal Flames."),

        // Heavensward (3.x)
        new("npc_haurchefant", "Haurchefant Greystone", "HW", "c0501", 1011221, 0, "c0501", "House Fortemps Elezen knight of Ishgard."),
        new("npc_aymeric", "Aymeric de Borel", "HW", "c0501", 1011216, 0, "c0501", "Lord Commander of the Temple Knights of Ishgard."),
        new("npc_ysayle", "Ysayle Dangoulain", "HW", "c0601", 1012405, 0, "c0601", "Lady Iceheart; Ishgardian Elezen."),
        new("npc_estinien", "Estinien Varlineau", "HW", "c0501", 1011205, 0, "c0501", "Azure Dragoon of Ishgard (Elezen male)."),
        new("npc_krile", "Krile Mayer Baldesion", "HW", "c1201", 1016289, 0, "c1201", "Lalafell Students of Baldesion archon."),

        // Stormblood (4.x)
        new("npc_hien", "Hien Rijin", "SB", "c0101", 1020500, 0, "c0101", "Lord of Doma (Midlander male)."),
        new("npc_yugiri", "Yugiri Mistwalker", "SB", "c1401", 1018500, 0, "c1401", "Doman Au Ra shinobi."),
        new("npc_gosetsu", "Gosetsu Daito", "SB", "c0901", 1018520, 0, "c0901", "Doman Roegadyn samurai."),
        new("npc_lyse", "Lyse Hext", "SB", "c0401", 1018415, 0, "c0401", "Ala Mhigan Highlander monk."),
        new("npc_fordola", "Fordola rem Lupis", "SB", "c0401", 1020600, 0, "c0401", "Ala Mhigan Highlander Resonant."),

        // Shadowbringers (5.x)
        new("npc_ryne", "Ryne Waters", "SHB", "c0204", 1029072, 0, "c0204", "Oracle of Light (Child Midlander c0204)."),
        new("npc_ardbert", "Ardbert", "SHB", "c0301", 1029000, 0, "c0301", "Warrior of Darkness of the First."),
        new("npc_runar", "Runar", "SHB", "c1501", 1029200, 0, "c1501", "Hrothgar elder of the Night's Blessed."),
        new("npc_graha", "G'raha Tia", "SHB", "c0701", 1028900, 0, "c0701", "Miqo'te Crystal Exarch / Scion archon."),

        // Endwalker (6.x)
        new("npc_varshahn", "Varshahn", "EW", "c0104", 1037900, 0, "c0104", "Thavnairian child vessel (Midlander child c0104)."),
        new("npc_chai_nuzz", "Chai-Nuzz", "EW", "c0701", 1037500, 0, "c0701", "Eulmore Miqo'te engineer."),

        // Dawntrail (7.x)
        new("npc_wuk_lamat", "Wuk Lamat", "DT", "c1601", 1047400, 0, "c1601", "Hrothgar Female Dawnservant claimant."),
        new("npc_koana", "Koana", "DT", "c0701", 1047405, 0, "c0701", "Miqo'te Sharlayan-educated Dawnservant claimant."),
        new("npc_otis", "Otis", "DT", "c0101", 1047800, 0, "c0101", "Alexandrian knight captain."),
    ];

    public static readonly IReadOnlyList<DemihumanEntry> Entries =
    [
        new DemihumanEntry(
            "meteion",
            "Meteion",
            "Demi-Human (Child)",
            "d1074 / n4840",
            1074,
            "c0204 (Midlander Child Female)",
            "chara/demihuman/d1074/skeleton/base/b0001/skl_d1074b0001.sklb",
            "Entelechy demi-human (Child Midlander c0204 proportions) with head-wing ears. Auto-proportioned into a cohesive Child Midlander with live Body Mod skin and smallclothes.",
            ["n_root", "n_hara", "j_kosi", "j_sebo_a", "j_sebo_b", "j_sebo_c", "j_kubi", "j_kao", "j_ex_mimi_a_l", "j_ex_mimi_a_r", "j_ex_wing_a_l", "j_ex_wing_a_r"],
            StandardHumanConversionKit(
                "Meteion -> Child Midlander",
                Vector3.One,
                Vector3.One,
                MakeHumanRule("j_kami_a", "Meteion -> Child Midlander", "Head & Face", "j_kao", ["j_kubi"], new(0, 0.14f, -0.04f), Vector3.One, ["j_ex_mimi_a_l", "j_ex_mimi_a_r"], 0.5f, 1),
                MakeHumanRule("j_wing_l", "Meteion -> Child Midlander", "Appendages", "j_ex_wing_a_l", ["j_sebo_c"], Vector3.Zero, Vector3.One, ["j_ex_wing_a_l"], 0.85f),
                MakeHumanRule("j_wing_r", "Meteion -> Child Midlander", "Appendages", "j_ex_wing_a_r", ["j_sebo_c"], Vector3.Zero, Vector3.One, ["j_ex_wing_a_r"], 0.85f)),
            Expansion: "EW"),

        new DemihumanEntry(
            "gaia",
            "Gaia (Oracle of Darkness)",
            "Demi-Human (Adult)",
            "d1048 / n4421",
            1048,
            "c0201 (Midlander Adult Female)",
            "chara/demihuman/d1048/skeleton/base/b0001/skl_d1048b0001.sklb",
            "Eden demi-human (Adult Midlander c0201 proportions). Auto-proportioned into a cohesive Adult Midlander with live Body Mod chest, torso, pelvis, smallclothes, and skin textures.",
            ["n_root", "n_hara", "j_kosi", "j_sebo_a", "j_sebo_b", "j_sebo_c", "j_kubi", "j_kao", "j_ex_skirt_f", "j_ex_skirt_b", "j_ex_hair_l", "j_ex_hair_r"],
            StandardHumanConversionKit(
                "Gaia -> Adult Midlander",
                Vector3.One,
                new(1.0f, 0.96f, 1.0f),
                MakeHumanRule("j_ex_skirt_proxy", "Gaia -> Adult Midlander", "Appendages", "j_kosi", ["n_hara"], new(0, -0.1f, 0), Vector3.One, ["j_ex_skirt_f", "j_ex_skirt_b"], 0.8f)),
            Expansion: "SHB"),

        new DemihumanEntry(
            "pixie",
            "Pixie (Il Mheg)",
            "Demi-Human (Child / Winged)",
            "d1034 / b0001",
            1034,
            "c0204 (Midlander Child Female)",
            "chara/demihuman/d1034/skeleton/base/b0001/skl_d1034b0001.sklb",
            "Fae demi-human with head and dorsal butterfly wings. Auto-proportioned onto a cohesive Child Midlander (c0204) body with aligned shoulders, smallclothes, and wings.",
            ["n_root", "n_hara", "j_kosi", "j_sebo_a", "j_sebo_b", "j_sebo_c", "j_kubi", "j_kao", "j_ex_wing_a_l", "j_ex_wing_b_l", "j_ex_wing_a_r", "j_ex_wing_b_r"],
            StandardHumanConversionKit(
                "Pixie -> Child Midlander",
                Vector3.One,
                Vector3.One,
                MakeHumanRule("j_wing_l", "Pixie -> Child Midlander", "Appendages", "j_ex_wing_a_l", ["j_sebo_c"], Vector3.Zero, Vector3.One, ["j_ex_wing_a_l", "j_ex_wing_b_l"], 0.9f),
                MakeHumanRule("j_wing_r", "Pixie -> Child Midlander", "Appendages", "j_ex_wing_a_r", ["j_sebo_c"], Vector3.Zero, Vector3.One, ["j_ex_wing_a_r", "j_ex_wing_b_r"], 0.9f)),
            Expansion: "SHB"),

        new DemihumanEntry(
            "feo_ul",
            "Feo Ul (Titania / Fae)",
            "Demi-Human (Child / Winged)",
            "d1035 / b0001",
            1035,
            "c0204 (Midlander Child Female)",
            "chara/demihuman/d1035/skeleton/base/b0001/skl_d1035b0001.sklb",
            "Royal Fae demi-human with iridescent butterfly wings and foliage hair. Cohesively fitted onto a c0204 Human body with proportioned torso, smallclothes, and live Body Mod support.",
            ["n_root", "n_hara", "j_kosi", "j_sebo_a", "j_sebo_b", "j_sebo_c", "j_kubi", "j_kao", "j_ex_wing_a_l", "j_ex_wing_b_l", "j_ex_wing_a_r", "j_ex_wing_b_r"],
            StandardHumanConversionKit(
                "Feo Ul -> Child Midlander",
                Vector3.One,
                Vector3.One,
                MakeHumanRule("j_wing_l", "Feo Ul -> Child Midlander", "Appendages", "j_ex_wing_a_l", ["j_sebo_c"], Vector3.Zero, Vector3.One, ["j_ex_wing_a_l", "j_ex_wing_b_l"], 0.9f),
                MakeHumanRule("j_wing_r", "Feo Ul -> Child Midlander", "Appendages", "j_ex_wing_a_r", ["j_sebo_c"], Vector3.Zero, Vector3.One, ["j_ex_wing_a_r", "j_ex_wing_b_r"], 0.9f)),
            Expansion: "SHB"),

        new DemihumanEntry(
            "zero",
            "Zero (Voidsent / Reaper)",
            "Demi-Human (Adult)",
            "d1078 / n5001",
            1078,
            "c0201 (Midlander Adult Female)",
            "chara/demihuman/d1078/skeleton/base/b0001/skl_d1078b0001.sklb",
            "Half-Voidsent demi-human (Adult Midlander c0201 proportions); maps Body Mod chest, glutes, torso, and skin sections live.",
            ["n_root", "n_hara", "j_kosi", "j_sebo_a", "j_sebo_b", "j_sebo_c", "j_kubi", "j_kao", "j_ex_coat_l", "j_ex_coat_r"],
            StandardHumanConversionKit("Zero -> Adult Midlander", Vector3.One, Vector3.One),
            Expansion: "EW"),

        new DemihumanEntry(
            "sphene",
            "Sphene (Alexandria)",
            "Demi-Human (Adult)",
            "d1088 / n5612",
            1088,
            "c0201 (Midlander Adult Female)",
            "chara/demihuman/d1088/skeleton/base/b0001/skl_d1088b0001.sklb",
            "Dawntrail demi-human (Adult Midlander c0201 proportions); maps Body Mod chest, glutes, torso, and skin sections live.",
            ["n_root", "n_hara", "j_kosi", "j_sebo_a", "j_sebo_b", "j_sebo_c", "j_kubi", "j_kao", "j_ex_dress_l", "j_ex_dress_r"],
            StandardHumanConversionKit("Sphene -> Adult Midlander", Vector3.One, Vector3.One),
            Expansion: "DT"),

        new DemihumanEntry(
            "yotsuyu",
            "Yotsuyu / Tsuyu",
            "Demi-Human (Adult)",
            "d1024 / n3720",
            1024,
            "c0201 (Midlander Adult Female)",
            "chara/demihuman/d1024/skeleton/base/b0001/skl_d1024b0001.sklb",
            "Far Eastern demi-human (Adult Midlander c0201 proportions); maps Body Mod chest, glutes, torso, and skin sections live.",
            ["n_root", "n_hara", "j_kosi", "j_sebo_a", "j_sebo_b", "j_sebo_c", "j_kubi", "j_kao"],
            StandardHumanConversionKit("Yotsuyu -> Adult Midlander", Vector3.One, Vector3.One),
            Expansion: "SB"),

        new DemihumanEntry(
            "ananta",
            "Ananta (Gyr Abania)",
            "Demi-Human (Adult / Serpentine)",
            "d1019 / b0001",
            1019,
            "c0201 (Midlander Adult Female)",
            "chara/demihuman/d1019/skeleton/base/b0001/skl_d1019b0001.sklb",
            "Ananta demi-human automatically fitted onto a cohesive Adult Midlander (c0201) human body while keeping native tail/accessory alignment.",
            ["n_root", "n_hara", "j_kosi", "j_sebo_a", "j_sebo_b", "j_sebo_c", "j_kubi", "j_kao", "j_sippo_a", "j_sippo_b"],
            StandardHumanConversionKit(
                "Ananta -> Adult Midlander",
                Vector3.One,
                Vector3.One,
                MakeHumanRule("j_sippo_proxy", "Ananta -> Adult Midlander", "Appendages", "j_kosi", ["n_hara"], new(0, -0.05f, -0.14f), Vector3.One, ["j_sippo_a", "j_sippo_b"], 0.85f)),
            Expansion: "SB"),

        new DemihumanEntry(
            "loporrit",
            "Loporrit (Mare Lamentorum)",
            "Demi-Human (Child / Eared)",
            "d1069 / b0001",
            1069,
            "c0204 (Midlander Child Female)",
            "chara/demihuman/d1069/skeleton/base/b0001/skl_d1069b0001.sklb",
            "Loporrit demi-human fitted cleanly onto a Child Midlander (c0204) human frame with proportioned limbs and upright ears.",
            ["n_root", "n_hara", "j_kosi", "j_sebo_a", "j_sebo_b", "j_sebo_c", "j_kubi", "j_kao", "j_ex_mimi_a_l", "j_ex_mimi_a_r"],
            StandardHumanConversionKit("Loporrit -> Child Midlander", Vector3.One, Vector3.One),
            Expansion: "EW"),
    ];
}
