namespace BoneForge.Models;

public static class CanonicalBoneLayout
{
    public static readonly Dictionary<string, string?> CanonicalParentMap =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["n_root"] = null,
            ["n_hara"] = "n_root",
            ["j_kosi"] = "n_hara",
            ["j_sebo_a"] = "n_hara",
            ["j_sebo_b"] = "j_sebo_a",
            ["j_sebo_c"] = "j_sebo_b",
            ["j_kubi"] = "j_sebo_c",
            ["j_kao"] = "j_kubi",
            ["j_sako_l"] = "j_sebo_c",
            ["j_sako_r"] = "j_sebo_c",
            ["j_ude_a_l"] = "j_sebo_c",
            ["j_ude_b_l"] = "j_ude_a_l",
            ["j_te_l"] = "j_ude_b_l",
            ["n_hkata_l"] = "j_ude_a_l",
            ["n_hhiji_l"] = "j_ude_b_l",
            ["n_hte_l"] = "j_te_l",
            ["j_ude_a_r"] = "j_sebo_c",
            ["j_ude_b_r"] = "j_ude_a_r",
            ["j_te_r"] = "j_ude_b_r",
            ["n_hkata_r"] = "j_ude_a_r",
            ["n_hhiji_r"] = "j_ude_b_r",
            ["n_hte_r"] = "j_te_r",
            ["j_asi_a_l"] = "j_kosi",
            ["j_asi_b_l"] = "j_asi_a_l",
            ["j_asi_c_l"] = "j_asi_b_l",
            ["j_asi_d_l"] = "j_asi_c_l",
            ["n_hiza_l"] = "j_asi_b_l",
            ["n_hizasita_l"] = "j_asi_b_l",
            ["j_asi_a_r"] = "j_kosi",
            ["j_asi_b_r"] = "j_asi_a_r",
            ["j_asi_c_r"] = "j_asi_b_r",
            ["j_asi_d_r"] = "j_asi_c_r",
            ["n_hiza_r"] = "j_asi_b_r",
            ["n_hizasita_r"] = "j_asi_b_r",
            ["j_mune_l"] = "j_sebo_c",
            ["j_mune_r"] = "j_sebo_c",
            ["j_siri_l"] = "j_kosi",
            ["j_siri_r"] = "j_kosi",
            ["iv_hara"] = "j_sebo_a",
            ["iv_futo_l"] = "j_asi_a_l",
            ["iv_futo_r"] = "j_asi_a_r",
            ["j_ex_wing_a_l"] = "j_sebo_c",
            ["j_ex_wing_b_l"] = "j_ex_wing_a_l",
            ["j_ex_wing_a_r"] = "j_sebo_c",
            ["j_ex_wing_b_r"] = "j_ex_wing_a_r",
            ["j_ex_halo_root"] = "j_sebo_c",
            ["j_ex_mantle_l"] = "j_sebo_c",
            ["j_ex_mantle_r"] = "j_sebo_c",
            ["j_ex_hair_l"] = "j_kao",
            ["j_ex_hair_r"] = "j_kao",
            ["j_mimi_l"] = "j_kao",
            ["j_mimi_r"] = "j_kao",
            ["j_sippo_a"] = "j_kosi",
            ["j_sippo_b"] = "j_sippo_a",
            ["j_sippo_c"] = "j_sippo_b",
        };

    public static string? InferCanonicalParent(string boneName)
    {
        if (string.IsNullOrWhiteSpace(boneName))
            return "n_root";

        if (CanonicalParentMap.TryGetValue(boneName, out var exact))
            return exact;

        var lower = boneName.ToLowerInvariant();
        var isRight = lower.EndsWith("_r", StringComparison.Ordinal) || lower.Contains("_r_", StringComparison.Ordinal);
        var side = isRight ? "_r" : "_l";

        if (lower.Contains("oya_", StringComparison.Ordinal) ||
            lower.Contains("hito_", StringComparison.Ordinal) ||
            lower.Contains("naka_", StringComparison.Ordinal) ||
            lower.Contains("kusuri_", StringComparison.Ordinal) ||
            lower.Contains("koyu_", StringComparison.Ordinal) ||
            lower.Contains("yubi", StringComparison.Ordinal))
        {
            return $"j_te{side}";
        }

        if (lower.Contains("hkata", StringComparison.Ordinal) || lower.Contains("bicep", StringComparison.Ordinal))
            return $"j_ude_a{side}";
        if (lower.Contains("hhiji", StringComparison.Ordinal) || lower.Contains("hiji", StringComparison.Ordinal) || lower.Contains("elbow", StringComparison.Ordinal))
            return $"j_ude_b{side}";
        if (lower.Contains("hte", StringComparison.Ordinal) || lower.Contains("wrist", StringComparison.Ordinal) || lower.Contains("te_", StringComparison.Ordinal) || lower.Contains("hand", StringComparison.Ordinal))
            return lower.Contains("hte", StringComparison.Ordinal) ? $"j_te{side}" : $"j_ude_b{side}";
        if (lower.Contains("ude_b", StringComparison.Ordinal) || lower.Contains("forearm", StringComparison.Ordinal))
            return $"j_ude_a{side}";
        if (lower.Contains("ude_a", StringComparison.Ordinal) || lower.Contains("sako", StringComparison.Ordinal))
            return "j_sebo_c";

        if (lower.Contains("futo", StringComparison.Ordinal))
            return $"j_asi_a{side}";
        if (lower.Contains("hiza", StringComparison.Ordinal) || lower.Contains("knee", StringComparison.Ordinal) || lower.Contains("calf", StringComparison.Ordinal))
            return $"j_asi_b{side}";
        if (lower.Contains("tumasaki", StringComparison.Ordinal) || lower.Contains("toe", StringComparison.Ordinal) || lower.Contains("asi_d", StringComparison.Ordinal) || lower.Contains("asi_e", StringComparison.Ordinal))
            return $"j_asi_c{side}";
        if (lower.Contains("asi_c", StringComparison.Ordinal) || lower.Contains("foot", StringComparison.Ordinal) || lower.Contains("ankle", StringComparison.Ordinal))
            return $"j_asi_b{side}";
        if (lower.Contains("asi_b", StringComparison.Ordinal))
            return $"j_asi_a{side}";
        if (lower.Contains("asi_a", StringComparison.Ordinal))
            return "j_kosi";

        if (lower.Contains("mune", StringComparison.Ordinal) || lower.Contains("chichi", StringComparison.Ordinal) || lower.Contains("bust", StringComparison.Ordinal) || lower.Contains("rib", StringComparison.Ordinal))
            return "j_sebo_c";
        if (lower.Contains("siri", StringComparison.Ordinal) || lower.Contains("oshiri", StringComparison.Ordinal) || lower.Contains("skirt", StringComparison.Ordinal) || lower.Contains("sk_", StringComparison.Ordinal) || lower.Contains("dress", StringComparison.Ordinal) || lower.Contains("robe", StringComparison.Ordinal) || lower.Contains("coat", StringComparison.Ordinal) || lower.Contains("sippo", StringComparison.Ordinal))
            return "j_kosi";
        if (lower.Contains("hara", StringComparison.Ordinal) || lower.Contains("waist", StringComparison.Ordinal) || lower.Contains("spine", StringComparison.Ordinal))
            return "j_sebo_a";

        if (lower.Contains("kubi", StringComparison.Ordinal))
            return "j_kubi";
        if (lower.Contains("mimi", StringComparison.Ordinal) ||
            lower.Contains("kami", StringComparison.Ordinal) ||
            lower.Contains("hair", StringComparison.Ordinal) ||
            lower.Contains("eye", StringComparison.Ordinal) ||
            lower.Contains("face", StringComparison.Ordinal) ||
            lower.Contains("ago", StringComparison.Ordinal) ||
            lower.StartsWith("j_f_", StringComparison.Ordinal) ||
            lower.StartsWith("n_ear", StringComparison.Ordinal))
            return "j_kao";

        if (lower.Contains("wing", StringComparison.Ordinal) || lower.Contains("mantle", StringComparison.Ordinal) || lower.Contains("halo", StringComparison.Ordinal))
            return "j_sebo_c";

        return "n_root";
    }
}
