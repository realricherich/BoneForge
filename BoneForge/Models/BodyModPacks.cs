using System.Numerics;

namespace BoneForge.Models;

public sealed record BodyModBonePack(
    string Id,
    string Name,
    string Version,
    string Description,
    IReadOnlyList<BoneInjectionRule> Bones);

public sealed record BossSkeletonPreset(
    string Id,
    string DisplayName,
    string ModelCode,
    uint DefaultModelId,
    string Notes,
    IReadOnlyList<string> NativeBones,
    IReadOnlyList<BoneInjectionRule> RecommendedRules,
    string Expansion = "SHB");

/// <summary>
/// Built-in bone packs from popular FFXIV body mods (Bibo+, YAS, IVCS2, TBSE, Gen3)
/// and curated boss/NPC presets (Titania, Hydaelyn, Venat, Emet-Selch, Athena).
/// </summary>
public static class BodyModPacks
{
    private static BoneInjectionRule Rule(
        string boneName,
        string sourceMod,
        string category,
        string parent,
        string[] fallbacks,
        Vector3 translation,
        string[]? proxies = null,
        float proxyWeight = 0.65f,
        int partialSlot = 0) => new()
    {
        BoneName = boneName,
        SourceMod = sourceMod,
        Category = category,
        ParentBoneName = parent,
        FallbackParents = [.. fallbacks],
        PartialSkeletonIndex = partialSlot,
        ReferenceTranslation = translation,
        ProxyNativeBones = proxies is null ? [] : [.. proxies],
        ProxyWeight = proxyWeight,
        PropagateToChildren = true,
        SyncWithCustomizePlus = true,
        Enabled = true,
    };

    public static readonly IReadOnlyList<BodyModBonePack> ModPacks =
    [
        new BodyModBonePack(
            "bibo_plus",
            "Bibo+ (v2.x / IVCS Bridge)",
            "2.6+",
            "Standard Bibo+ breast, glute, waist, thigh, and IVCS anatomy bones.",
            [
                Rule("j_mune_l", "Bibo+", "Chest", "j_sebo_c", ["j_sebo_b", "j_hara", "n_root"], new(0.085f, 0.045f, 0.115f)),
                Rule("j_mune_r", "Bibo+", "Chest", "j_sebo_c", ["j_sebo_b", "j_hara", "n_root"], new(-0.085f, 0.045f, 0.115f)),
                Rule("iv_chichi_l", "Bibo+", "Chest", "j_mune_l", ["j_sebo_c", "j_sebo_b"], new(0.012f, -0.015f, 0.055f)),
                Rule("iv_chichi_r", "Bibo+", "Chest", "j_mune_r", ["j_sebo_c", "j_sebo_b"], new(-0.012f, -0.015f, 0.055f)),
                Rule("j_siri_l", "Bibo+", "Pelvis & Glutes", "j_kosi", ["j_hara", "n_root"], new(0.082f, -0.045f, -0.078f)),
                Rule("j_siri_r", "Bibo+", "Pelvis & Glutes", "j_kosi", ["j_hara", "n_root"], new(-0.082f, -0.045f, -0.078f)),
                Rule("iv_oshiri_l", "Bibo+", "Pelvis & Glutes", "j_siri_l", ["j_kosi", "j_hara"], new(0.015f, -0.02f, -0.03f)),
                Rule("iv_oshiri_r", "Bibo+", "Pelvis & Glutes", "j_siri_r", ["j_kosi", "j_hara"], new(-0.015f, -0.02f, -0.03f)),
                Rule("iv_hara", "Bibo+", "Torso", "j_sebo_a", ["j_hara", "j_kosi"], new(0.0f, 0.02f, 0.075f)),
                Rule("iv_kosi", "Bibo+", "Pelvis & Glutes", "j_kosi", ["j_hara", "n_root"], new(0.0f, 0.01f, 0.02f)),
                Rule("iv_futo_l", "Bibo+", "Limbs", "j_asi_a_l", ["j_kosi", "n_root"], new(0.02f, -0.14f, 0.01f)),
                Rule("iv_futo_r", "Bibo+", "Limbs", "j_asi_a_r", ["j_kosi", "n_root"], new(-0.02f, -0.14f, 0.01f)),
                Rule("iv_koumon", "Bibo+", "Pelvis & Glutes", "j_kosi", ["j_hara", "n_root"], new(0.0f, -0.075f, -0.015f)),
            ]),

        new BodyModBonePack(
            "yas_skeleton",
            "YAS (Yet Another Skeleton)",
            "3.x",
            "Full Yet Another Skeleton rig with ribcage, clavicle, hip, thigh, and upper/lower limb articulation bones.",
            [
                Rule("j_mune_l", "YAS", "Chest", "j_sebo_c", ["j_sebo_b", "j_hara"], new(0.088f, 0.042f, 0.118f)),
                Rule("j_mune_r", "YAS", "Chest", "j_sebo_c", ["j_sebo_b", "j_hara"], new(-0.088f, 0.042f, 0.118f)),
                Rule("iv_c_rib_l", "YAS", "Torso", "j_sebo_b", ["j_sebo_c", "j_hara"], new(0.075f, 0.01f, 0.045f)),
                Rule("iv_c_rib_r", "YAS", "Torso", "j_sebo_b", ["j_sebo_c", "j_hara"], new(-0.075f, 0.01f, 0.045f)),
                Rule("iv_c_waist", "YAS", "Torso", "j_sebo_a", ["j_hara", "j_kosi"], new(0.0f, 0.03f, 0.02f)),
                Rule("j_siri_l", "YAS", "Pelvis & Glutes", "j_kosi", ["j_hara", "n_root"], new(0.085f, -0.048f, -0.082f)),
                Rule("j_siri_r", "YAS", "Pelvis & Glutes", "j_kosi", ["j_hara", "n_root"], new(-0.085f, -0.048f, -0.082f)),
                Rule("iv_c_hip_l", "YAS", "Pelvis & Glutes", "j_kosi", ["j_hara"], new(0.11f, -0.02f, 0.0f)),
                Rule("iv_c_hip_r", "YAS", "Pelvis & Glutes", "j_kosi", ["j_hara"], new(-0.11f, -0.02f, 0.0f)),
                Rule("iv_c_thigh_l", "YAS", "Limbs", "j_asi_a_l", ["j_kosi"], new(0.015f, -0.16f, 0.01f)),
                Rule("iv_c_thigh_r", "YAS", "Limbs", "j_asi_a_r", ["j_kosi"], new(-0.015f, -0.16f, 0.01f)),
                Rule("iv_c_calf_l", "YAS", "Limbs", "j_asi_b_l", ["j_asi_a_l"], new(0.0f, -0.18f, -0.02f)),
                Rule("iv_c_calf_r", "YAS", "Limbs", "j_asi_b_r", ["j_asi_a_r"], new(0.0f, -0.18f, -0.02f)),
                Rule("iv_c_bicep_l", "YAS", "Limbs", "j_ude_a_l", ["j_sako_l", "j_sebo_c"], new(0.0f, -0.12f, 0.0f)),
                Rule("iv_c_bicep_r", "YAS", "Limbs", "j_ude_a_r", ["j_sako_r", "j_sebo_c"], new(0.0f, -0.12f, 0.0f)),
                Rule("iv_c_forearm_l", "YAS", "Limbs", "j_ude_b_l", ["j_ude_a_l"], new(0.0f, -0.11f, 0.0f)),
                Rule("iv_c_forearm_r", "YAS", "Limbs", "j_ude_b_r", ["j_ude_a_r"], new(0.0f, -0.11f, 0.0f)),
            ]),

        new BodyModBonePack(
            "ivcs2",
            "IVCS2 (Ilusio Vitae Custom Skeleton)",
            "2.1",
            "Core IVCS2 anatomical & secondary deformation bones compatible with Ktisis, Anamnesis, and CustomizePlus.",
            [
                Rule("iv_nitoukin_l", "IVCS2", "Limbs", "j_ude_a_l", ["j_sebo_c"], new(0.02f, -0.09f, 0.01f)),
                Rule("iv_nitoukin_r", "IVCS2", "Limbs", "j_ude_a_r", ["j_sebo_c"], new(-0.02f, -0.09f, 0.01f)),
                Rule("iv_shiri_l", "IVCS2", "Pelvis & Glutes", "j_siri_l", ["j_kosi", "j_hara"], new(0.02f, -0.02f, -0.02f)),
                Rule("iv_shiri_r", "IVCS2", "Pelvis & Glutes", "j_siri_r", ["j_kosi", "j_hara"], new(-0.02f, -0.02f, -0.02f)),
                Rule("iv_kintama", "IVCS2", "Pelvis & Glutes", "j_kosi", ["j_hara", "n_root"], new(0.0f, -0.06f, 0.04f)),
                Rule("iv_ochinko_a", "IVCS2", "Pelvis & Glutes", "j_kosi", ["j_hara", "n_root"], new(0.0f, -0.05f, 0.06f)),
                Rule("iv_ochinko_b", "IVCS2", "Pelvis & Glutes", "iv_ochinko_a", ["j_kosi"], new(0.0f, 0.0f, 0.04f)),
                Rule("iv_omanko", "IVCS2", "Pelvis & Glutes", "j_kosi", ["j_hara", "n_root"], new(0.0f, -0.065f, 0.02f)),
                Rule("iv_kuritorisu", "IVCS2", "Pelvis & Glutes", "iv_omanko", ["j_kosi"], new(0.0f, 0.012f, 0.025f)),
            ]),

        new BodyModBonePack(
            "tbse",
            "TBSE (The Body SE)",
            "2.x",
            "Masculine chest, shoulder, core, and glute bones for boss/NPC rigs lacking standard male proportions.",
            [
                Rule("j_mune_l", "TBSE", "Chest", "j_sebo_c", ["j_sebo_b", "j_hara"], new(0.095f, 0.05f, 0.105f)),
                Rule("j_mune_r", "TBSE", "Chest", "j_sebo_c", ["j_sebo_b", "j_hara"], new(-0.095f, 0.05f, 0.105f)),
                Rule("iv_pectoral_l", "TBSE", "Chest", "j_mune_l", ["j_sebo_c"], new(0.015f, 0.0f, 0.03f)),
                Rule("iv_pectoral_r", "TBSE", "Chest", "j_mune_r", ["j_sebo_c"], new(-0.015f, 0.0f, 0.03f)),
                Rule("j_siri_l", "TBSE", "Pelvis & Glutes", "j_kosi", ["j_hara"], new(0.08f, -0.04f, -0.07f)),
                Rule("j_siri_r", "TBSE", "Pelvis & Glutes", "j_kosi", ["j_hara"], new(-0.08f, -0.04f, -0.07f)),
                Rule("iv_abs_upper", "TBSE", "Torso", "j_sebo_b", ["j_hara"], new(0.0f, 0.02f, 0.09f)),
                Rule("iv_abs_lower", "TBSE", "Torso", "j_sebo_a", ["j_hara", "j_kosi"], new(0.0f, 0.0f, 0.085f)),
            ]),

        new BodyModBonePack(
            "gen3",
            "Gen3 (TF Gen3 / Standard Playable Parity)",
            "3.0",
            "Restores baseline playable Hyur/Aura/Viera bone parity onto unique NPC and boss skeletons.",
            [
                Rule("j_mune_l", "Gen3", "Chest", "j_sebo_c", ["j_sebo_b", "j_hara"], new(0.08f, 0.04f, 0.11f)),
                Rule("j_mune_r", "Gen3", "Chest", "j_sebo_c", ["j_sebo_b", "j_hara"], new(-0.08f, 0.04f, 0.11f)),
                Rule("j_siri_l", "Gen3", "Pelvis & Glutes", "j_kosi", ["j_hara", "n_root"], new(0.08f, -0.045f, -0.075f)),
                Rule("j_siri_r", "Gen3", "Pelvis & Glutes", "j_kosi", ["j_hara", "n_root"], new(-0.08f, -0.045f, -0.075f)),
                Rule("j_sako_l", "Gen3", "Torso", "j_sebo_c", ["j_sebo_b"], new(0.06f, 0.11f, 0.02f)),
                Rule("j_sako_r", "Gen3", "Torso", "j_sebo_c", ["j_sebo_b"], new(-0.06f, 0.11f, 0.02f)),
                Rule("j_mimi_l", "Gen3", "Head & Face", "j_kao", ["j_kubi"], new(0.085f, 0.04f, -0.01f), null, 0.65f, 1),
                Rule("j_mimi_r", "Gen3", "Head & Face", "j_kao", ["j_kubi"], new(-0.085f, 0.04f, -0.01f), null, 0.65f, 1),
            ]),
    ];

    public static readonly IReadOnlyList<BossSkeletonPreset> BossPresets =
    [
        new BossSkeletonPreset(
            "titania",
            "Titania (Dancing Plague)",
            "m0548 / d1033",
            548,
            "Titania uses a unique fae boss skeleton with wing chains (j_ex_wing_*) and crown/ribbon bones, but omits standard playable j_mune_l/r, j_siri_l/r, j_sako_l/r, and IVCS/Bibo+ sub-bones.",
            [
                "n_root", "n_hara", "j_kosi", "j_sebo_a", "j_sebo_b", "j_sebo_c",
                "j_kubi", "j_kao", "j_ude_a_l", "j_ude_b_l", "j_te_l",
                "j_ude_a_r", "j_ude_b_r", "j_te_r", "j_asi_a_l", "j_asi_b_l", "j_asi_c_l",
                "j_asi_a_r", "j_asi_b_r", "j_asi_c_r", "j_ex_wing_a_l", "j_ex_wing_b_l",
                "j_ex_wing_a_r", "j_ex_wing_b_r", "j_ex_skirt_f", "j_ex_skirt_b",
            ],
            [
                Rule("j_mune_l", "Titania Parity", "Chest", "j_sebo_c", ["j_sebo_b", "n_hara"], new(0.082f, 0.045f, 0.112f)),
                Rule("j_mune_r", "Titania Parity", "Chest", "j_sebo_c", ["j_sebo_b", "n_hara"], new(-0.082f, 0.045f, 0.112f)),
                Rule("j_siri_l", "Titania Parity", "Pelvis & Glutes", "j_kosi", ["n_hara", "n_root"], new(0.08f, -0.04f, -0.075f)),
                Rule("j_siri_r", "Titania Parity", "Pelvis & Glutes", "j_kosi", ["n_hara", "n_root"], new(-0.08f, -0.04f, -0.075f)),
                Rule("j_sako_l", "Titania Parity", "Torso", "j_sebo_c", ["j_sebo_b"], new(0.06f, 0.11f, 0.02f)),
                Rule("j_sako_r", "Titania Parity", "Torso", "j_sebo_c", ["j_sebo_b"], new(-0.06f, 0.11f, 0.02f)),
                Rule("j_wing_l", "Titania Wing Proxy", "Appendages", "j_ex_wing_a_l", ["j_sebo_c"], new(0.0f, 0.0f, 0.0f), ["j_ex_wing_a_l", "j_ex_wing_b_l"], 0.9f),
                Rule("j_wing_r", "Titania Wing Proxy", "Appendages", "j_ex_wing_a_r", ["j_sebo_c"], new(0.0f, 0.0f, 0.0f), ["j_ex_wing_a_r", "j_ex_wing_b_r"], 0.9f),
            ],
            "SHB"),

        new BossSkeletonPreset(
            "hydaelyn",
            "Hydaelyn (Mothercrystal)",
            "m0729",
            729,
            "Hydaelyn uses an oversized primal rig with crystal halo/robe bones (j_ex_cloth_*, j_ex_halo) and omits playable j_mune_l/r, j_siri_l/r, iv_hara, and standard shoulder/collarbone splits.",
            [
                "n_root", "n_hara", "j_kosi", "j_sebo_a", "j_sebo_b", "j_sebo_c",
                "j_kubi", "j_kao", "j_ude_a_l", "j_ude_b_l", "j_te_l",
                "j_ude_a_r", "j_ude_b_r", "j_te_r", "j_asi_a_l", "j_asi_b_l",
                "j_asi_a_r", "j_asi_b_r", "j_ex_halo_root", "j_ex_cloth_l", "j_ex_cloth_r",
            ],
            [
                Rule("j_mune_l", "Hydaelyn Parity", "Chest", "j_sebo_c", ["j_sebo_b", "n_hara"], new(0.115f, 0.065f, 0.145f)),
                Rule("j_mune_r", "Hydaelyn Parity", "Chest", "j_sebo_c", ["j_sebo_b", "n_hara"], new(-0.115f, 0.065f, 0.145f)),
                Rule("j_siri_l", "Hydaelyn Parity", "Pelvis & Glutes", "j_kosi", ["n_hara", "n_root"], new(0.105f, -0.06f, -0.095f)),
                Rule("j_siri_r", "Hydaelyn Parity", "Pelvis & Glutes", "j_kosi", ["n_hara", "n_root"], new(-0.105f, -0.06f, -0.095f)),
                Rule("iv_hara", "Hydaelyn Parity", "Torso", "j_sebo_a", ["n_hara", "j_kosi"], new(0.0f, 0.03f, 0.095f)),
                Rule("j_halo_offset", "Hydaelyn Halo", "Appendages", "j_ex_halo_root", ["j_sebo_c", "j_kubi"], new(0.0f, 0.25f, -0.18f), ["j_ex_halo_root"], 1.0f),
            ],
            "EW"),

        new BossSkeletonPreset(
            "venat",
            "Venat (Ancient / Elpis)",
            "d1066 / n4715",
            1066,
            "Unique Ancient NPC skeleton; taller proportions with robe drape bones and missing Bibo+/YAS/IVCS chest & glute bones.",
            [
                "n_root", "n_hara", "j_kosi", "j_sebo_a", "j_sebo_b", "j_sebo_c",
                "j_kubi", "j_kao", "j_ude_a_l", "j_ude_b_l", "j_te_l",
                "j_ude_a_r", "j_ude_b_r", "j_te_r", "j_asi_a_l", "j_asi_b_l",
                "j_asi_a_r", "j_asi_b_r", "j_ex_robe_f", "j_ex_robe_b",
            ],
            [
                Rule("j_mune_l", "Venat Parity", "Chest", "j_sebo_c", ["j_sebo_b"], new(0.095f, 0.05f, 0.125f)),
                Rule("j_mune_r", "Venat Parity", "Chest", "j_sebo_c", ["j_sebo_b"], new(-0.095f, 0.05f, 0.125f)),
                Rule("j_siri_l", "Venat Parity", "Pelvis & Glutes", "j_kosi", ["n_hara"], new(0.09f, -0.05f, -0.08f)),
                Rule("j_siri_r", "Venat Parity", "Pelvis & Glutes", "j_kosi", ["n_hara"], new(-0.09f, -0.05f, -0.08f)),
            ],
            "EW"),

        new BossSkeletonPreset(
            "emet_selch",
            "Emet-Selch (Hades / Ancient)",
            "m0559 / n4201",
            559,
            "Ancient / Ascian boss skeleton lacking playable chest, glute, and TBSE/YAS torso sub-bones.",
            [
                "n_root", "n_hara", "j_kosi", "j_sebo_a", "j_sebo_b", "j_sebo_c",
                "j_kubi", "j_kao", "j_ude_a_l", "j_ude_b_l", "j_te_l",
                "j_ude_a_r", "j_ude_b_r", "j_te_r", "j_asi_a_l", "j_asi_b_l",
                "j_asi_a_r", "j_asi_b_r", "j_ex_mantle_l", "j_ex_mantle_r",
            ],
            [
                Rule("j_mune_l", "Emet-Selch Parity", "Chest", "j_sebo_c", ["j_sebo_b"], new(0.10f, 0.05f, 0.11f)),
                Rule("j_mune_r", "Emet-Selch Parity", "Chest", "j_sebo_c", ["j_sebo_b"], new(-0.10f, 0.05f, 0.11f)),
                Rule("j_siri_l", "Emet-Selch Parity", "Pelvis & Glutes", "j_kosi", ["n_hara"], new(0.085f, -0.045f, -0.075f)),
                Rule("j_siri_r", "Emet-Selch Parity", "Pelvis & Glutes", "j_kosi", ["n_hara"], new(-0.085f, -0.045f, -0.075f)),
            ],
            "SHB"),

        new BossSkeletonPreset(
            "athena",
            "Athena (Pandaemonium P12S)",
            "m0844",
            844,
            "Seraphic boss rig with multi-wing appendages and trailing gown bones; omits standard playable chest, glute, and IVCS bones.",
            [
                "n_root", "n_hara", "j_kosi", "j_sebo_a", "j_sebo_b", "j_sebo_c",
                "j_kubi", "j_kao", "j_ude_a_l", "j_ude_b_l", "j_te_l",
                "j_ude_a_r", "j_ude_b_r", "j_te_r", "j_asi_a_l", "j_asi_b_l",
                "j_asi_a_r", "j_asi_b_r", "j_ex_wing_u_l", "j_ex_wing_u_r", "j_ex_wing_d_l", "j_ex_wing_d_r",
            ],
            [
                Rule("j_mune_l", "Athena Parity", "Chest", "j_sebo_c", ["j_sebo_b"], new(0.09f, 0.05f, 0.12f)),
                Rule("j_mune_r", "Athena Parity", "Chest", "j_sebo_c", ["j_sebo_b"], new(-0.09f, 0.05f, 0.12f)),
                Rule("j_siri_l", "Athena Parity", "Pelvis & Glutes", "j_kosi", ["n_hara"], new(0.085f, -0.048f, -0.08f)),
                Rule("j_siri_r", "Athena Parity", "Pelvis & Glutes", "j_kosi", ["n_hara"], new(-0.085f, -0.048f, -0.08f)),
                Rule("j_wing_l", "Athena Wing Proxy", "Appendages", "j_ex_wing_u_l", ["j_sebo_c"], Vector3.Zero, ["j_ex_wing_u_l", "j_ex_wing_d_l"], 0.85f),
                Rule("j_wing_r", "Athena Wing Proxy", "Appendages", "j_ex_wing_u_r", ["j_sebo_c"], Vector3.Zero, ["j_ex_wing_u_r", "j_ex_wing_d_r"], 0.85f),
            ],
            "EW"),
    ];

    /// <summary>
    /// Cross-race universal facial bone parity rules targeting PartialSkeleton[1] (with fallback to PartialSkeleton[0]).
    /// Automatically injected whenever a race/Demi-Human skeleton lacks eyelid, brow, pupil, cheek, lip, jaw, or ear bones.
    /// </summary>
    public static readonly IReadOnlyList<BoneInjectionRule> UniversalFacialBones =
    [
        Rule("j_kao", "Universal Face Parity", "Head & Face", "j_kubi", ["j_sebo_c", "n_root"], new(0.0f, 0.13f, 0.0f), null, 0.65f, 1),
        Rule("j_f_ago", "Universal Face Parity", "Head & Face", "j_kao", ["j_kubi"], new(0.0f, -0.025f, 0.03f), null, 0.65f, 1),
        Rule("j_f_eye_l", "Universal Face Parity", "Head & Face", "j_kao", ["j_kubi"], new(0.031f, 0.068f, 0.072f), null, 0.65f, 1),
        Rule("j_f_eye_r", "Universal Face Parity", "Head & Face", "j_kao", ["j_kubi"], new(-0.031f, 0.068f, 0.072f), null, 0.65f, 1),
        Rule("j_f_hitomi_l", "Universal Face Parity", "Head & Face", "j_f_eye_l", ["j_kao"], new(0.0f, 0.0f, 0.012f), null, 0.65f, 1),
        Rule("j_f_hitomi_r", "Universal Face Parity", "Head & Face", "j_f_eye_r", ["j_kao"], new(0.0f, 0.0f, 0.012f), null, 0.65f, 1),
        Rule("j_f_mab_u_l", "Universal Face Parity", "Head & Face", "j_kao", ["j_f_eye_l"], new(0.031f, 0.078f, 0.076f), null, 0.65f, 1),
        Rule("j_f_mab_u_r", "Universal Face Parity", "Head & Face", "j_kao", ["j_f_eye_r"], new(-0.031f, 0.078f, 0.076f), null, 0.65f, 1),
        Rule("j_f_mab_l_l", "Universal Face Parity", "Head & Face", "j_kao", ["j_f_eye_l"], new(0.031f, 0.060f, 0.076f), null, 0.65f, 1),
        Rule("j_f_mab_l_r", "Universal Face Parity", "Head & Face", "j_kao", ["j_f_eye_r"], new(-0.031f, 0.060f, 0.076f), null, 0.65f, 1),
        Rule("j_f_dmab_u_in_l", "Universal Face Parity", "Head & Face", "j_f_mab_u_l", ["j_kao"], new(0.022f, 0.079f, 0.078f), null, 0.65f, 1),
        Rule("j_f_dmab_u_in_r", "Universal Face Parity", "Head & Face", "j_f_mab_u_r", ["j_kao"], new(-0.022f, 0.079f, 0.078f), null, 0.65f, 1),
        Rule("j_f_dmab_u_out_l", "Universal Face Parity", "Head & Face", "j_f_mab_u_l", ["j_kao"], new(0.042f, 0.076f, 0.072f), null, 0.65f, 1),
        Rule("j_f_dmab_u_out_r", "Universal Face Parity", "Head & Face", "j_f_mab_u_r", ["j_kao"], new(-0.042f, 0.076f, 0.072f), null, 0.65f, 1),
        Rule("j_f_dmab_l_in_l", "Universal Face Parity", "Head & Face", "j_f_mab_l_l", ["j_kao"], new(0.022f, 0.059f, 0.078f), null, 0.65f, 1),
        Rule("j_f_dmab_l_in_r", "Universal Face Parity", "Head & Face", "j_f_mab_l_r", ["j_kao"], new(-0.022f, 0.059f, 0.078f), null, 0.65f, 1),
        Rule("j_f_dmab_l_out_l", "Universal Face Parity", "Head & Face", "j_f_mab_l_l", ["j_kao"], new(0.042f, 0.061f, 0.072f), null, 0.65f, 1),
        Rule("j_f_dmab_l_out_r", "Universal Face Parity", "Head & Face", "j_f_mab_l_r", ["j_kao"], new(-0.042f, 0.061f, 0.072f), null, 0.65f, 1),
        Rule("j_f_mayu_l", "Universal Face Parity", "Head & Face", "j_kao", ["j_kubi"], new(0.024f, 0.095f, 0.084f), null, 0.65f, 1),
        Rule("j_f_mayu_r", "Universal Face Parity", "Head & Face", "j_kao", ["j_kubi"], new(-0.024f, 0.095f, 0.084f), null, 0.65f, 1),
        Rule("j_f_mmayu_l", "Universal Face Parity", "Head & Face", "j_kao", ["j_f_mayu_l"], new(0.044f, 0.094f, 0.074f), null, 0.65f, 1),
        Rule("j_f_mmayu_r", "Universal Face Parity", "Head & Face", "j_kao", ["j_f_mayu_r"], new(-0.044f, 0.094f, 0.074f), null, 0.65f, 1),
        Rule("j_f_miken_l", "Universal Face Parity", "Head & Face", "j_kao", ["j_f_mayu_l"], new(0.011f, 0.090f, 0.086f), null, 0.65f, 1),
        Rule("j_f_miken_r", "Universal Face Parity", "Head & Face", "j_kao", ["j_f_mayu_r"], new(-0.011f, 0.090f, 0.086f), null, 0.65f, 1),
        Rule("j_f_hoho_l", "Universal Face Parity", "Head & Face", "j_kao", ["j_kubi"], new(0.042f, 0.040f, 0.072f), null, 0.65f, 1),
        Rule("j_f_hoho_r", "Universal Face Parity", "Head & Face", "j_kao", ["j_kubi"], new(-0.042f, 0.040f, 0.072f), null, 0.65f, 1),
        Rule("j_f_hana", "Universal Face Parity", "Head & Face", "j_kao", ["j_kubi"], new(0.0f, 0.050f, 0.096f), null, 0.65f, 1),
        Rule("j_f_kuchi_u", "Universal Face Parity", "Head & Face", "j_kao", ["j_f_ago"], new(0.0f, 0.024f, 0.085f), null, 0.65f, 1),
        Rule("j_f_kuchi_l", "Universal Face Parity", "Head & Face", "j_f_ago", ["j_kao"], new(0.0f, 0.014f, 0.082f), null, 0.65f, 1),
        Rule("j_f_lip_u_l", "Universal Face Parity", "Head & Face", "j_kao", ["j_f_kuchi_u"], new(0.014f, 0.023f, 0.083f), null, 0.65f, 1),
        Rule("j_f_lip_u_r", "Universal Face Parity", "Head & Face", "j_kao", ["j_f_kuchi_u"], new(-0.014f, 0.023f, 0.083f), null, 0.65f, 1),
        Rule("j_f_lip_l_l", "Universal Face Parity", "Head & Face", "j_f_ago", ["j_f_kuchi_l", "j_kao"], new(0.014f, 0.014f, 0.080f), null, 0.65f, 1),
        Rule("j_f_lip_l_r", "Universal Face Parity", "Head & Face", "j_f_ago", ["j_f_kuchi_l", "j_kao"], new(-0.014f, 0.014f, 0.080f), null, 0.65f, 1),
        Rule("j_f_bero", "Universal Face Parity", "Head & Face", "j_f_ago", ["j_kao"], new(0.0f, 0.018f, 0.068f), null, 0.65f, 1),
        Rule("j_mimi_l", "Universal Face Parity", "Head & Face", "j_kao", ["j_kubi"], new(0.072f, 0.068f, -0.008f), ["j_ex_mimi_a_l"], 0.65f, 1),
        Rule("j_mimi_r", "Universal Face Parity", "Head & Face", "j_kao", ["j_kubi"], new(-0.072f, 0.068f, -0.008f), ["j_ex_mimi_a_r"], 0.65f, 1),
    ];

    /// <summary>
    /// Cross-race and pre-Dawntrail/Dawntrail facial bone fallback alias map so facial animation tracks
    /// always find an equivalent target bone regardless of race or Demi-Human skeleton conventions.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string[]> FacialBoneAliases =
        new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["j_f_mab_u_l"] = ["j_f_dmab_u_in_l", "j_f_dmab_u_out_l", "j_f_umab_l"],
            ["j_f_mab_u_r"] = ["j_f_dmab_u_in_r", "j_f_dmab_u_out_r", "j_f_umab_r"],
            ["j_f_mab_l_l"] = ["j_f_dmab_l_in_l", "j_f_dmab_l_out_l", "j_f_lmab_l"],
            ["j_f_mab_l_r"] = ["j_f_dmab_l_in_r", "j_f_dmab_l_out_r", "j_f_lmab_r"],
            ["j_f_dmab_u_in_l"] = ["j_f_mab_u_l", "j_f_umab_l"],
            ["j_f_dmab_u_out_l"] = ["j_f_mab_u_l", "j_f_umab_l"],
            ["j_f_dmab_u_in_r"] = ["j_f_mab_u_r", "j_f_umab_r"],
            ["j_f_dmab_u_out_r"] = ["j_f_mab_u_r", "j_f_umab_r"],
            ["j_f_dmab_l_in_l"] = ["j_f_mab_l_l", "j_f_lmab_l"],
            ["j_f_dmab_l_out_l"] = ["j_f_mab_l_l", "j_f_lmab_l"],
            ["j_f_dmab_l_in_r"] = ["j_f_mab_l_r", "j_f_lmab_r"],
            ["j_f_dmab_l_out_r"] = ["j_f_mab_l_r", "j_f_lmab_r"],
            ["j_f_umab_l"] = ["j_f_mab_u_l", "j_f_dmab_u_in_l"],
            ["j_f_umab_r"] = ["j_f_mab_u_r", "j_f_dmab_u_in_r"],
            ["j_f_lmab_l"] = ["j_f_mab_l_l", "j_f_dmab_l_in_l"],
            ["j_f_lmab_r"] = ["j_f_mab_l_r", "j_f_dmab_l_in_r"],
            ["j_f_hitomi_l"] = ["j_f_eye_l"],
            ["j_f_hitomi_r"] = ["j_f_eye_r"],
            ["j_f_mmayu_l"] = ["j_f_mayu_l"],
            ["j_f_mmayu_r"] = ["j_f_mayu_r"],
            ["j_f_miken_l"] = ["j_f_mayu_l"],
            ["j_f_miken_r"] = ["j_f_mayu_r"],
            ["j_f_kuchi_u"] = ["j_f_lip_u_l", "j_f_lip_u_r", "j_f_dlip_u_c"],
            ["j_f_kuchi_l"] = ["j_f_lip_l_l", "j_f_lip_l_r", "j_f_dlip_l_c"],
            ["j_f_lip_u_l"] = ["j_f_kuchi_u", "j_f_dlip_u_l"],
            ["j_f_lip_u_r"] = ["j_f_kuchi_u", "j_f_dlip_u_r"],
            ["j_f_lip_l_l"] = ["j_f_kuchi_l", "j_f_dlip_l_l"],
            ["j_f_lip_l_r"] = ["j_f_kuchi_l", "j_f_dlip_l_r"],
            ["j_mimi_l"] = ["j_ex_mimi_a_l", "j_ex_mimi_l"],
            ["j_mimi_r"] = ["j_ex_mimi_a_r", "j_ex_mimi_r"],
            ["j_ex_mimi_a_l"] = ["j_mimi_l", "j_ex_mimi_l"],
            ["j_ex_mimi_a_r"] = ["j_mimi_r", "j_ex_mimi_r"],
        };
}
