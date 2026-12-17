using System.Numerics;
using BoneForge.Models;

namespace BoneForge.Services;

public enum BodyModProportionPreset
{
    Native = 0,
    BiboPlus = 1,
    Yas = 2,
    Ivcs2 = 3,
    Tbse = 4,
    Gen3 = 5,
}

public enum ViewerRenderMode
{
    InGameTextured = 0,
    SkinWeights = 1,
    Wireframe = 2,
    MatcapNormals = 3,
}

public enum ClothSlotKind
{
    Body = 0,
    Face = 1,
    Hair = 2,
    Head = 3,
    Top = 4,
    Gloves = 5,
    Bottoms = 6,
    Shoes = 7,
    Weapon = 8,
    Accessories = 9,
}

public struct SkinnedVertex
{
    public Vector3 Position;
    public Vector3 Normal;
    public Vector2 UV;
    public int Bone0, Bone1, Bone2, Bone3;
    public float Weight0, Weight1, Weight2, Weight3;
}

public sealed class TextureBitmap(int width, int height, byte[] rgba)
{
    public int Width { get; } = width;
    public int Height { get; } = height;
    public byte[] Rgba { get; } = rgba;
    internal uint CachedSwatchAbgr { get; set; }
}

public sealed class SkinnedSubmesh
{
    public required string Name { get; init; }
    public string DisplayPartTag { get; set; } = string.Empty;
    public required ClothSlotKind ClothSlot { get; init; }
    public required string MaterialName { get; init; }
    public required string TextureSource { get; init; }
    public required SkinnedVertex[] Vertices { get; init; }
    public required ushort[] Indices { get; init; }
    public required TextureBitmap Texture { get; init; }
    public bool DoubleSided { get; init; } = true;
    public bool AlphaClip { get; init; }
    public bool AlphaBlend { get; init; }
    public IReadOnlySet<string> BoundBoneNames { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
}

public sealed class RenderableSkinnedModel
{
    public required string ModelKey { get; init; }
    public required string SourceLabel { get; init; }
    public required List<string> BoneNames { get; init; }
    public required Dictionary<string, Vector3> RestBoneWorldPositions { get; init; }
    public required Dictionary<string, string?> BoneParents { get; init; }
    public required List<SkinnedSubmesh> Submeshes { get; init; }
    public required Vector3 BoundsCenter { get; init; }
    public required float BoundsRadius { get; init; }
    public required Vector3 BoundsMin { get; init; }
    public required Vector3 BoundsMax { get; init; }
}

/// <summary>
/// Proteus-style 3D skin-weighted, Z-buffered viewport renderer for authentic FFXIV
/// in-game .mdl / .mtrl / .tex meshes. Reflects Body Mod proportions and Bone Editor edits live
/// directly on loaded game geometry (body, face, hair, clothes, accessories, weapons) without exporting.
/// </summary>
public static class SkinnedPreviewMesh
{
    private static readonly Dictionary<string, string?> CanonicalParentMap =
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
            ["j_ude_a_l"] = "j_sako_l",
            ["j_ude_b_l"] = "j_ude_a_l",
            ["j_te_l"] = "j_ude_b_l",
            ["n_hkata_l"] = "j_ude_a_l",
            ["n_hhiji_l"] = "j_ude_b_l",
            ["n_hte_l"] = "j_te_l",
            ["j_ude_a_r"] = "j_sako_r",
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

        // Fingers -> wrist/hand
        if (lower.Contains("oya_", StringComparison.Ordinal) ||
            lower.Contains("hito_", StringComparison.Ordinal) ||
            lower.Contains("naka_", StringComparison.Ordinal) ||
            lower.Contains("kusuri_", StringComparison.Ordinal) ||
            lower.Contains("koyu_", StringComparison.Ordinal) ||
            lower.Contains("yubi", StringComparison.Ordinal))
        {
            return $"j_te{side}";
        }

        // FFXIV limb twist / helper bones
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

        // Legs / knees / feet twist helpers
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

        // Torso / chest / pelvis
        if (lower.Contains("mune", StringComparison.Ordinal) || lower.Contains("chichi", StringComparison.Ordinal) || lower.Contains("bust", StringComparison.Ordinal) || lower.Contains("rib", StringComparison.Ordinal))
            return "j_sebo_c";
        if (lower.Contains("siri", StringComparison.Ordinal) || lower.Contains("oshiri", StringComparison.Ordinal) || lower.Contains("skirt", StringComparison.Ordinal) || lower.Contains("sk_", StringComparison.Ordinal) || lower.Contains("dress", StringComparison.Ordinal) || lower.Contains("robe", StringComparison.Ordinal) || lower.Contains("coat", StringComparison.Ordinal) || lower.Contains("sippo", StringComparison.Ordinal))
            return "j_kosi";
        if (lower.Contains("hara", StringComparison.Ordinal) || lower.Contains("waist", StringComparison.Ordinal) || lower.Contains("spine", StringComparison.Ordinal))
            return "j_sebo_a";

        // Head / neck / face / hair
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

    private static readonly Dictionary<string, Vector3> CanonicalRestWorld =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["n_root"] = Vector3.Zero,
            ["n_hara"] = new(0f, 0.88f, 0f),
            ["j_kosi"] = new(0f, 0.90f, 0f),
            ["j_sebo_a"] = new(0f, 1.01f, 0f),
            ["j_sebo_b"] = new(0f, 1.15f, 0f),
            ["j_sebo_c"] = new(0f, 1.29f, 0f),
            ["j_kubi"] = new(0f, 1.43f, 0f),
            ["j_kao"] = new(0f, 1.56f, 0f),
            ["j_sako_l"] = new(0.06f, 1.38f, 0.02f),
            ["j_sako_r"] = new(-0.06f, 1.38f, 0.02f),
            ["j_ude_a_l"] = new(0.155f, 1.33f, -0.01f),
            ["j_ude_b_l"] = new(0.31f, 1.13f, 0.0f),
            ["j_te_l"] = new(0.41f, 0.92f, 0.035f),
            ["j_ude_a_r"] = new(-0.155f, 1.33f, -0.01f),
            ["j_ude_b_r"] = new(-0.31f, 1.13f, 0.0f),
            ["j_te_r"] = new(-0.41f, 0.92f, 0.035f),
            ["j_asi_a_l"] = new(0.088f, 0.85f, 0f),
            ["j_asi_b_l"] = new(0.096f, 0.47f, 0.015f),
            ["j_asi_c_l"] = new(0.096f, 0.08f, 0f),
            ["j_asi_a_r"] = new(-0.088f, 0.85f, 0f),
            ["j_asi_b_r"] = new(-0.096f, 0.47f, 0.015f),
            ["j_asi_c_r"] = new(-0.096f, 0.08f, 0f),
            ["j_mune_l"] = new(0.068f, 1.245f, 0.085f),
            ["j_mune_r"] = new(-0.068f, 1.245f, 0.085f),
            ["j_siri_l"] = new(0.072f, 0.88f, -0.068f),
            ["j_siri_r"] = new(-0.072f, 0.88f, -0.068f),
            ["iv_hara"] = new(0f, 1.03f, 0f),
            ["iv_futo_l"] = new(0.092f, 0.69f, 0.008f),
            ["iv_futo_r"] = new(-0.092f, 0.69f, 0.008f),
        };

    /// <summary>
    /// Resolves all child/descendant bones of <paramref name="selectedBoneName"/> and the indices
    /// of every submesh whose vertices are weighted to the selected bone or its synced children.
    /// </summary>
    public static (HashSet<string> SyncedChildBones, HashSet<string> AllChildBones, HashSet<int> ConnectedSubmeshIndices) ResolveConnectedBonesAndParts(
        RenderableSkinnedModel? model,
        ActorSkeletonSnapshot? snapshot,
        IReadOnlyList<BoneInjectionRule> rules,
        string? selectedBoneName)
    {
        var syncedChildren = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var allChildren = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var connectedSubmeshes = new HashSet<int>();

        if (string.IsNullOrWhiteSpace(selectedBoneName))
            return (syncedChildren, allChildren, connectedSubmeshes);

        var parentByName = new Dictionary<string, string?>(CanonicalParentMap, StringComparer.OrdinalIgnoreCase);
        if (model is not null)
        {
            foreach (var kv in model.BoneParents)
            {
                if (!string.Equals(kv.Key, kv.Value, StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(kv.Value) &&
                    (!string.Equals(kv.Value, "n_root", StringComparison.OrdinalIgnoreCase) || !parentByName.ContainsKey(kv.Key)))
                    parentByName[kv.Key] = kv.Value;
            }
            foreach (var bn in model.BoneNames)
            {
                if (!parentByName.ContainsKey(bn))
                    parentByName[bn] = InferCanonicalParent(bn);
            }
        }
        if (snapshot is not null)
        {
            foreach (var b in snapshot.Bones)
            {
                if (!string.IsNullOrWhiteSpace(b.ParentName) &&
                    !string.Equals(b.Name, b.ParentName, StringComparison.OrdinalIgnoreCase))
                    parentByName[b.Name] = b.ParentName;
                else if (!parentByName.ContainsKey(b.Name))
                    parentByName[b.Name] = InferCanonicalParent(b.Name);
            }
        }
        foreach (var r in rules)
        {
            var p = !string.IsNullOrEmpty(r.ResolvedParentBone) ? r.ResolvedParentBone : r.ParentBoneName;
            if (!string.IsNullOrWhiteSpace(p) &&
                !string.Equals(r.BoneName, p, StringComparison.OrdinalIgnoreCase))
                parentByName[r.BoneName] = p;
        }

        var childrenByParent = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in parentByName)
        {
            if (string.IsNullOrWhiteSpace(kv.Value)) continue;
            if (!childrenByParent.TryGetValue(kv.Value, out var list))
            {
                list = [];
                childrenByParent[kv.Value] = list;
            }
            list.Add(kv.Key);
        }

        // Collect ancestors so we never accidentally treat an ancestor proxy as a child
        var ancestors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ancCur = parentByName.GetValueOrDefault(selectedBoneName);
        var ancGuard = 0;
        while (!string.IsNullOrWhiteSpace(ancCur) && ancGuard++ < 32 && ancestors.Add(ancCur))
            ancCur = parentByName.GetValueOrDefault(ancCur);

        // BFS descendants of selectedBoneName
        var queue = new Queue<string>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { selectedBoneName };
        queue.Enqueue(selectedBoneName);
        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (!childrenByParent.TryGetValue(cur, out var kids)) continue;
            foreach (var k in kids)
            {
                if (visited.Add(k))
                {
                    allChildren.Add(k);
                    queue.Enqueue(k);
                }
            }
        }

        var selectedRule = rules.FirstOrDefault(r => string.Equals(r.BoneName, selectedBoneName, StringComparison.OrdinalIgnoreCase));
        var syncActive = selectedRule is null || selectedRule.SyncChildren;
        if (syncActive)
        {
            foreach (var c in allChildren)
                syncedChildren.Add(c);
            if (selectedRule is not null)
            {
                foreach (var p in selectedRule.ProxyNativeBones)
                {
                    if (SkeletonService.IsSafeAppendageProxy(selectedBoneName, p, selectedRule.ParentBoneName) &&
                        !ancestors.Contains(p))
                        syncedChildren.Add(p);
                }
            }
        }

        if (model is not null)
        {
            var boneQuerySet = new HashSet<string>(syncedChildren, StringComparer.OrdinalIgnoreCase)
            {
                selectedBoneName,
            };
            var boneIdxLookup = new HashSet<int>();
            for (var i = 0; i < model.BoneNames.Count; i++)
            {
                if (boneQuerySet.Contains(model.BoneNames[i]))
                    boneIdxLookup.Add(i);
            }

            for (var subIdx = 0; subIdx < model.Submeshes.Count; subIdx++)
            {
                var sub = model.Submeshes[subIdx];
                var matched = false;
                if (sub.BoundBoneNames.Count > 0)
                {
                    foreach (var bn in sub.BoundBoneNames)
                    {
                        if (boneQuerySet.Contains(bn))
                        {
                            matched = true;
                            break;
                        }
                    }
                }
                else if (boneIdxLookup.Count > 0)
                {
                    foreach (ref readonly var v in sub.Vertices.AsSpan())
                    {
                        if ((v.Weight0 > 0.04f && boneIdxLookup.Contains(v.Bone0)) ||
                            (v.Weight1 > 0.04f && boneIdxLookup.Contains(v.Bone1)) ||
                            (v.Weight2 > 0.04f && boneIdxLookup.Contains(v.Bone2)) ||
                            (v.Weight3 > 0.04f && boneIdxLookup.Contains(v.Bone3)))
                        {
                            matched = true;
                            break;
                        }
                    }
                }

                if (matched)
                    connectedSubmeshes.Add(subIdx);
            }
        }

        return (syncedChildren, allChildren, connectedSubmeshes);
    }

    /// <summary>
    /// Computes bone world positions and Linear-Blend-Skinning matrices (InvBind * DeformedWorld)
    /// using the ACTUAL loaded .mdl / Havok bind-pose bone positions.
    /// When Sync is ON, child and descendant bones inherit full 1:1 proportional move, rotate,
    /// and scale through the hierarchy without kinking or partial falloff distortion.
    /// When Sync is OFF, descendants stay anchored cleanly at the parent's un-delta'd base transform.
    /// </summary>
    public static Matrix4x4[] EvaluateSkinMatrices(
        RenderableSkinnedModel? model,
        ActorSkeletonSnapshot snapshot,
        BodyModProportionPreset modPreset,
        IReadOnlyList<BoneInjectionRule> rules,
        out Dictionary<string, Vector3> worldBonePositions)
    {
        var parentByName = new Dictionary<string, string?>(CanonicalParentMap, StringComparer.OrdinalIgnoreCase);
        var restWorld = new Dictionary<string, Vector3>(StringComparer.OrdinalIgnoreCase);

        if (model is not null)
        {
            foreach (var kv in model.BoneParents)
            {
                if (!string.Equals(kv.Key, kv.Value, StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(kv.Value) &&
                    (!string.Equals(kv.Value, "n_root", StringComparison.OrdinalIgnoreCase) || !CanonicalParentMap.ContainsKey(kv.Key)))
                    parentByName[kv.Key] = kv.Value;
            }
            foreach (var bn in model.BoneNames)
            {
                if (!parentByName.ContainsKey(bn))
                    parentByName[bn] = InferCanonicalParent(bn);
            }
            foreach (var kv in model.RestBoneWorldPositions)
                restWorld[kv.Key] = kv.Value;
        }
        else
        {
            foreach (var kv in CanonicalRestWorld)
                restWorld[kv.Key] = kv.Value;
        }

        var snapLookup = snapshot.Bones
            .GroupBy(b => b.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var modelHeight = model is not null
            ? MathF.Max(0.4f, model.BoundsMax.Y - model.BoundsMin.Y)
            : 1.72f;
        var heightRatio = modelHeight / 1.72f;
        var relOffsetScale = model is not null ? Math.Clamp(heightRatio, 0.72f, 1.25f) : 1f;
        var visitingSnap = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        Vector3 ResolveSnapshotWorld(string name, int depth = 0)
        {
            if (restWorld.TryGetValue(name, out var existing))
                return existing;
            if (depth > 24 || !visitingSnap.Add(name))
                return Vector3.Zero;

            try
            {
                if (snapLookup.TryGetValue(name, out var b))
                {
                    var pName = string.IsNullOrEmpty(b.ParentName) ||
                                string.Equals(b.ParentName, name, StringComparison.OrdinalIgnoreCase)
                        ? InferCanonicalParent(name)
                        : b.ParentName;
                    if (!parentByName.ContainsKey(name))
                        parentByName[name] = pName;

                    if (b.ModelPosition.HasValue)
                    {
                        restWorld[name] = b.ModelPosition.Value;
                        return b.ModelPosition.Value;
                    }

                    var pw = !string.IsNullOrEmpty(pName) ? ResolveSnapshotWorld(pName, depth + 1) : Vector3.Zero;
                    var offsetScale = model is null
                        ? 1f
                        : (b.IsInjected ? relOffsetScale : heightRatio);
                    var pos = pw + b.LocalTranslation * offsetScale;
                    restWorld[name] = pos;
                    return pos;
                }

                if (CanonicalRestWorld.TryGetValue(name, out var canon))
                {
                    var scaled = model is not null ? canon * heightRatio : canon;
                    restWorld[name] = scaled;
                    return scaled;
                }

                var inferredP = parentByName.GetValueOrDefault(name) ?? InferCanonicalParent(name);
                if (!string.IsNullOrEmpty(inferredP))
                {
                    var pw = ResolveSnapshotWorld(inferredP, depth + 1);
                    restWorld[name] = pw;
                    return pw;
                }

                return Vector3.Zero;
            }
            finally
            {
                visitingSnap.Remove(name);
            }
        }

        foreach (var b in snapshot.Bones)
            ResolveSnapshotWorld(b.Name);
        if (model is not null)
        {
            foreach (var bn in model.BoneNames)
                ResolveSnapshotWorld(bn);
        }

        foreach (var r in rules)
        {
            if (!parentByName.ContainsKey(r.BoneName))
            {
                var pName = !string.IsNullOrWhiteSpace(r.ParentBoneName) ? r.ParentBoneName : InferCanonicalParent(r.BoneName) ?? "n_root";
                if (string.Equals(pName, r.BoneName, StringComparison.OrdinalIgnoreCase))
                    pName = "n_root";
                parentByName[r.BoneName] = pName;
                var pPos = ResolveSnapshotWorld(pName);
                restWorld[r.BoneName] = pPos + r.ReferenceTranslation * relOffsetScale;
            }
        }

        var localScales = new Dictionary<string, Vector3>(StringComparer.OrdinalIgnoreCase);
        var localRotDeg = new Dictionary<string, Vector3>(StringComparer.OrdinalIgnoreCase);
        var localDelta = new Dictionary<string, Vector3>(StringComparer.OrdinalIgnoreCase);
        var ruleByBone = new Dictionary<string, BoneInjectionRule>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in rules)
        {
            if (r.Enabled)
                ruleByBone.TryAdd(r.BoneName, r);
        }

        void Accumulate(string name, Vector3 delta, Vector3 rotDeg, Vector3 scale, float weight = 1f)
        {
            if (delta.LengthSquared() < 1e-8f && rotDeg.LengthSquared() < 1e-8f &&
                (scale - Vector3.One).LengthSquared() < 1e-8f)
                return;

            localDelta[name] = (localDelta.TryGetValue(name, out var d) ? d : Vector3.Zero) + delta * weight;
            localRotDeg[name] = (localRotDeg.TryGetValue(name, out var r) ? r : Vector3.Zero) + rotDeg * weight;
            var curS = localScales.TryGetValue(name, out var s) ? s : Vector3.One;
            localScales[name] = curS * Vector3.Lerp(Vector3.One, scale, weight);
        }

        foreach (var r in rules)
        {
            if (!r.Enabled) continue;
            Accumulate(r.BoneName, r.LiveTranslation, r.LiveRotationDeg, r.LiveScale, 1f);

            // Forward synced appendage transforms ONLY to genuine non-ancestor appendage proxies
            if (r.SyncChildren && string.Equals(r.Category, "Appendages", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var p in r.ProxyNativeBones)
                {
                    if (SkeletonService.IsSafeAppendageProxy(r.BoneName, p, r.ParentBoneName))
                    {
                        Accumulate(p, r.LiveTranslation, r.LiveRotationDeg, r.LiveScale, Math.Clamp(r.ProxyWeight, 0.05f, 1f) * 0.45f);
                    }
                }
            }
        }

        var hasAnyDeform = localDelta.Count > 0 || localRotDeg.Count > 0 || localScales.Count > 0;
        var worldMap = new Dictionary<string, (Matrix4x4 SelfWorld, Matrix4x4 ChildBaseWorld)>(StringComparer.OrdinalIgnoreCase);
        worldBonePositions = new Dictionary<string, Vector3>(StringComparer.OrdinalIgnoreCase);

        if (!hasAnyDeform)
        {
            foreach (var kv in restWorld)
                worldBonePositions[kv.Key] = kv.Value;

            if (model is null)
                return [];

            var idMats = new Matrix4x4[model.BoneNames.Count];
            Array.Fill(idMats, Matrix4x4.Identity);
            for (var i = 0; i < model.BoneNames.Count; i++)
            {
                var bn = model.BoneNames[i];
                if (!worldBonePositions.ContainsKey(bn) && restWorld.TryGetValue(bn, out var rw))
                    worldBonePositions[bn] = rw;
            }
            return idMats;
        }

        var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        (Matrix4x4 SelfWorld, Matrix4x4 ChildBaseWorld) EvalWorld(string name, int depth = 0)
        {
            if (worldMap.TryGetValue(name, out var cached)) return cached;
            if (depth > 28 || !visiting.Add(name)) return (Matrix4x4.Identity, Matrix4x4.Identity);

            try
            {
                var pName = parentByName.TryGetValue(name, out var pn) ? pn : InferCanonicalParent(name);
                if (string.Equals(pName, name, StringComparison.OrdinalIgnoreCase))
                    pName = null;

                var pBase = !string.IsNullOrEmpty(pName) ? EvalWorld(pName, depth + 1).ChildBaseWorld : Matrix4x4.Identity;

                var prw = !string.IsNullOrEmpty(pName) && restWorld.TryGetValue(pName, out var pw) ? pw : Vector3.Zero;
                var rw = restWorld.TryGetValue(name, out var w) ? w : prw;
                var restLocal = rw - prw;

                var d = localDelta.TryGetValue(name, out var dv) ? dv : Vector3.Zero;
                var rot = localRotDeg.TryGetValue(name, out var rv) ? rv : Vector3.Zero;
                var sc = localScales.TryGetValue(name, out var sv) ? sv : Vector3.One;

                var localMat =
                    Matrix4x4.CreateScale(sc) *
                    Matrix4x4.CreateFromYawPitchRoll(
                        rot.Y * MathF.PI / 180f,
                        rot.X * MathF.PI / 180f,
                        rot.Z * MathF.PI / 180f) *
                    Matrix4x4.CreateTranslation(restLocal + d);

                var selfWorld = localMat * pBase;

                // When Sync is ON: children inherit 1:1 proportional move, rotate & scale from selfWorld.
                // When Sync is OFF: children stay isolated at unmodified local translation on top of pBase.
                var mySync = !ruleByBone.TryGetValue(name, out var myRule) || myRule.SyncChildren;
                var childBaseWorld = mySync
                    ? selfWorld
                    : Matrix4x4.CreateTranslation(restLocal) * pBase;

                var res = (selfWorld, childBaseWorld);
                worldMap[name] = res;
                return res;
            }
            finally
            {
                visiting.Remove(name);
            }
        }

        foreach (var b in snapshot.Bones)
        {
            var m = EvalWorld(b.Name).SelfWorld;
            worldBonePositions[b.Name] = m.Translation;
        }

        if (model is null)
            return [];

        var boneMatrices = new Matrix4x4[model.BoneNames.Count];
        for (var i = 0; i < model.BoneNames.Count; i++)
        {
            var bn = model.BoneNames[i];
            if (!restWorld.TryGetValue(bn, out var rw))
            {
                boneMatrices[i] = Matrix4x4.Identity;
                continue;
            }
            var deformedWorld = EvalWorld(bn).SelfWorld;
            var invBind = Matrix4x4.CreateTranslation(-rw);
            boneMatrices[i] = invBind * deformedWorld;
            worldBonePositions[bn] = deformedWorld.Translation;
        }

        return boneMatrices;
    }

    private static (Vector3 BustScale, float BustOffZ, Vector3 GluteScale, float WaistX, float RibX, float HipX, float ThighX, float ShoulderX) GetBodyModProportions(
        BodyModProportionPreset modPreset) => modPreset switch
    {
        BodyModProportionPreset.BiboPlus => (new Vector3(1.26f, 1.22f, 1.34f), 0.016f, new Vector3(1.16f, 1.14f, 1.35f), 0.84f, 0.94f, 1.16f, 1.14f, 0.95f),
        BodyModProportionPreset.Yas => (new Vector3(1.18f, 1.16f, 1.24f), 0.010f, new Vector3(1.22f, 1.18f, 1.32f), 0.80f, 0.91f, 1.22f, 1.20f, 0.96f),
        BodyModProportionPreset.Ivcs2 => (new Vector3(1.12f, 1.10f, 1.14f), 0.006f, new Vector3(1.12f, 1.10f, 1.16f), 0.92f, 0.98f, 1.10f, 1.08f, 1.00f),
        BodyModProportionPreset.Tbse => (new Vector3(1.05f, 0.78f, 0.65f), -0.014f, new Vector3(0.95f, 0.95f, 0.92f), 1.08f, 1.18f, 0.95f, 1.10f, 1.18f),
        BodyModProportionPreset.Gen3 => (new Vector3(1.14f, 1.12f, 1.16f), 0.008f, new Vector3(1.12f, 1.10f, 1.18f), 0.89f, 0.96f, 1.12f, 1.10f, 0.98f),
        _ => (Vector3.One, 0f, Vector3.One, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f),
    };

    private static float SmoothFalloff(float t)
    {
        var x = Math.Clamp(1f - t, 0f, 1f);
        return x * x * (3f - 2f * x);
    }

    private sealed record TorsoLandmarks(
        float BustY, float BustX, float BustZ, float BustR,
        float GluteY, float GluteX, float GluteZ, float GluteR,
        float WaistY, float WaistHalfH,
        float RibY, float RibHalfH,
        float HipY, float HipHalfH,
        float ThighY, float ThighHalfH, float ThighCx,
        float ShoulderYMin, float ShoulderYMax, float ShoulderScale,
        float ScaleUnit);

    private static TorsoLandmarks ComputeTorsoLandmarks(RenderableSkinnedModel model)
    {
        var minY = model.BoundsMin.Y;
        var maxY = model.BoundsMax.Y;
        var height = MathF.Max(0.45f, maxY - minY);
        var u = Math.Clamp(height / 1.72f, 0.32f, 2.5f);

        float TryBoneY(string name, float fallbackRel) =>
            model.RestBoneWorldPositions.TryGetValue(name, out var p) && p.Y > minY + 0.05f && p.Y < maxY - 0.05f
                ? p.Y
                : minY + height * fallbackRel;

        var hipY = TryBoneY("j_kosi", 0.51f);
        var waistY = TryBoneY("j_sebo_a", 0.60f);
        var chestY = TryBoneY("j_sebo_c", 0.74f);
        var bustY = (chestY + waistY) * 0.52f + 0.04f * u;

        return new TorsoLandmarks(
            BustY: bustY,
            BustX: 0.072f * u,
            BustZ: 0.065f * u,
            BustR: 0.135f * u,
            GluteY: hipY - 0.02f * u,
            GluteX: 0.074f * u,
            GluteZ: 0.055f * u,
            GluteR: 0.175f * u,
            WaistY: waistY,
            WaistHalfH: 0.13f * u,
            RibY: chestY - 0.03f * u,
            RibHalfH: 0.11f * u,
            HipY: hipY,
            HipHalfH: 0.11f * u,
            ThighY: hipY - 0.20f * u,
            ThighHalfH: 0.17f * u,
            ThighCx: 0.09f * u,
            ShoulderYMin: chestY - 0.04f * u,
            ShoulderYMax: chestY + 0.14f * u,
            ShoulderScale: u,
            ScaleUnit: u);
    }

    private static bool HasActiveTorsoSculptRules(IReadOnlyList<BoneInjectionRule> rules)
    {
        foreach (var r in rules)
        {
            if (!r.Enabled) continue;
            if ((r.LiveScale - Vector3.One).LengthSquared() < 1e-6f && r.LiveTranslation.LengthSquared() < 1e-6f)
                continue;
            var n = r.BoneName.ToLowerInvariant();
            if (n.Contains("mune") || n.Contains("chichi") || n.Contains("siri") ||
                n.Contains("oshiri") || n.Contains("hara") || n.Contains("waist") ||
                n.Contains("futo") || n.Contains("thigh"))
                return true;
        }
        return false;
    }

    private static Vector3 ApplyLiveBodyModDeformation(
        Vector3 wp,
        in TorsoLandmarks lm,
        BodyModProportionPreset modPreset,
        IReadOnlyList<BoneInjectionRule> rules,
        bool hasDirectBustWeights,
        bool hasDirectGluteWeights)
    {
        var (bustScale, bustOffZ, gluteScale, waistX, ribX, hipX, thighX, shoulderX) = GetBodyModProportions(modPreset);

        var extraBustScale = Vector3.One;
        var extraBustDelta = Vector3.Zero;
        var extraGluteScale = Vector3.One;
        var extraWaistX = 1f;
        var extraThigh = 1f;

        foreach (var r in rules)
        {
            if (!r.Enabled) continue;
            var n = r.BoneName.ToLowerInvariant();
            if (!hasDirectBustWeights && (n.Contains("mune") || n.Contains("chichi")))
            {
                extraBustScale *= r.LiveScale;
                extraBustDelta += r.LiveTranslation;
            }
            else if (!hasDirectGluteWeights && (n.Contains("siri") || n.Contains("oshiri")))
            {
                extraGluteScale *= r.LiveScale;
            }
            else if (n.Contains("hara") || n.Contains("waist"))
            {
                extraWaistX *= r.LiveScale.X;
            }
            else if (n.Contains("futo") || n.Contains("thigh"))
            {
                extraThigh *= (r.LiveScale.X + r.LiveScale.Z) * 0.5f;
            }
        }

        var effBust = hasDirectBustWeights ? Vector3.One : bustScale * extraBustScale;
        var effBustOff = hasDirectBustWeights ? 0f : bustOffZ * lm.ScaleUnit + extraBustDelta.Z;
        var effGlute = hasDirectGluteWeights ? Vector3.One : gluteScale * extraGluteScale;
        var effWaistX = waistX * extraWaistX;
        var effThigh = thighX * extraThigh;

        var isLeft = wp.X >= 0f;
        var dpx = 0f;
        var dpy = 0f;
        var dpz = 0f;

        if (!hasDirectBustWeights && wp.Z > -0.015f * lm.ScaleUnit &&
            MathF.Abs(wp.X) < 0.155f * lm.ScaleUnit &&
            MathF.Abs(wp.Y - lm.BustY) < lm.BustR)
        {
            var cx = isLeft ? lm.BustX : -lm.BustX;
            var d = MathF.Sqrt((wp.X - cx) * (wp.X - cx) + (wp.Y - lm.BustY) * (wp.Y - lm.BustY) + (wp.Z - lm.BustZ) * (wp.Z - lm.BustZ));
            if (d < lm.BustR)
            {
                var w = SmoothFalloff(d / lm.BustR);
                dpx += (wp.X - cx) * (effBust.X - 1f) * w + extraBustDelta.X * w;
                dpy += (wp.Y - lm.BustY) * (effBust.Y - 1f) * w + extraBustDelta.Y * w;
                dpz += ((wp.Z - lm.BustZ) * (effBust.Z - 1f) + effBustOff) * w;
            }
        }

        if (!hasDirectGluteWeights && wp.Z < 0.03f * lm.ScaleUnit &&
            MathF.Abs(wp.Y - lm.GluteY) < lm.GluteR)
        {
            var cx = isLeft ? lm.GluteX : -lm.GluteX;
            var d = MathF.Sqrt((wp.X - cx) * (wp.X - cx) + (wp.Y - lm.GluteY) * (wp.Y - lm.GluteY) + (wp.Z + lm.GluteZ) * (wp.Z + lm.GluteZ));
            if (d < lm.GluteR)
            {
                var w = SmoothFalloff(d / lm.GluteR);
                dpx += (wp.X - cx) * (effGlute.X - 1f) * w;
                dpy += (wp.Y - lm.GluteY) * (effGlute.Y - 1f) * w;
                dpz += (wp.Z + lm.GluteZ) * (effGlute.Z - 1f) * w;
            }
        }

        if (MathF.Abs(wp.Y - lm.WaistY) < lm.WaistHalfH && MathF.Abs(wp.X) < 0.22f * lm.ScaleUnit)
        {
            var t = (wp.Y - lm.WaistY) / lm.WaistHalfH;
            var w = MathF.Max(0f, 1f - t * t);
            dpx += wp.X * (effWaistX - 1f) * w;
        }

        if (MathF.Abs(wp.Y - lm.RibY) < lm.RibHalfH && MathF.Abs(wp.X) < 0.22f * lm.ScaleUnit)
        {
            var t = (wp.Y - lm.RibY) / lm.RibHalfH;
            var w = MathF.Max(0f, 1f - t * t);
            dpx += wp.X * (ribX - 1f) * w;
        }

        if (MathF.Abs(wp.Y - lm.HipY) < lm.HipHalfH && MathF.Abs(wp.X) < 0.26f * lm.ScaleUnit)
        {
            var t = (wp.Y - lm.HipY) / lm.HipHalfH;
            var w = MathF.Max(0f, 1f - t * t);
            dpx += wp.X * (hipX - 1f) * w;
        }

        if (MathF.Abs(wp.Y - lm.ThighY) < lm.ThighHalfH && MathF.Abs(wp.X) < 0.25f * lm.ScaleUnit)
        {
            var t = (wp.Y - lm.ThighY) / lm.ThighHalfH;
            var w = MathF.Max(0f, 1f - t * t);
            var legCx = isLeft ? lm.ThighCx : -lm.ThighCx;
            dpx += (wp.X - legCx) * (effThigh - 1f) * w;
            dpz += wp.Z * (effThigh - 1f) * 0.75f * w;
        }

        if (wp.Y > lm.ShoulderYMin && wp.Y < lm.ShoulderYMax &&
            MathF.Abs(wp.X) > 0.12f * lm.ShoulderScale && MathF.Abs(wp.X) < 0.24f * lm.ShoulderScale)
        {
            var shT = (MathF.Abs(wp.X) - 0.18f * lm.ShoulderScale) / (0.06f * lm.ShoulderScale);
            var shW = MathF.Max(0f, 1f - shT * shT);
            dpx += (isLeft ? 0.14f : -0.14f) * lm.ShoulderScale * (shoulderX - 1f) * 0.35f * shW;
        }

        return new Vector3(wp.X + dpx, wp.Y + dpy, wp.Z + dpz);
    }

    public static uint SampleSwatchAbgr(TextureBitmap? tex)
    {
        if (tex is null || tex.Rgba.Length < 4)
            return 0xFFAC968Au;

        if (tex.CachedSwatchAbgr != 0)
            return tex.CachedSwatchAbgr;

        long rSum = 0, gSum = 0, bSum = 0, count = 0;
        var total = tex.Rgba.Length / 4;
        var step = Math.Max(1, total / 256);
        for (var p = 0; p < total; p += step)
        {
            var i = p * 4;
            if (tex.Rgba[i + 3] < 64) continue;
            var r = tex.Rgba[i];
            var g = tex.Rgba[i + 1];
            var b = tex.Rgba[i + 2];
            if (r + g + b < 24) continue;
            rSum += r;
            gSum += g;
            bSum += b;
            count++;
        }

        uint result = 0xFFAC968Au;
        if (count > 0)
        {
            var rr = (uint)Math.Clamp((int)(rSum / count), 0, 255);
            var gg = (uint)Math.Clamp((int)(gSum / count), 0, 255);
            var bb = (uint)Math.Clamp((int)(bSum / count), 0, 255);
            result = 0xFF000000u | (bb << 16) | (gg << 8) | rr;
        }

        tex.CachedSwatchAbgr = result;
        return result;
    }

    public sealed class DeformedSubmeshPose
    {
        public Vector3[] WorldPositions = [];
        public Vector3[] WorldNormals = [];
        public float[] HeatValues = [];
        public Vector3[] ProjNormScratch = [];
        public (float sx, float sy, float depth)[] ProjScratch = [];

        public void EnsureCapacity(int vertCount)
        {
            if (WorldPositions.Length < vertCount)
            {
                WorldPositions = new Vector3[vertCount];
                WorldNormals = new Vector3[vertCount];
                HeatValues = new float[vertCount];
                ProjNormScratch = new Vector3[vertCount];
                ProjScratch = new (float sx, float sy, float depth)[vertCount];
            }
        }
    }

    public sealed class DeformedModelPose
    {
        public RenderableSkinnedModel? Model;
        public Dictionary<string, Vector3> WorldBones = new(StringComparer.OrdinalIgnoreCase);
        public List<DeformedSubmeshPose> Submeshes = [];
    }

    private static (int W, int H, byte[] Bytes) _cachedVignette = (0, 0, []);
    private static readonly object VignetteLock = new();

    private static byte[] GetOrCreateVignette(int width, int height)
    {
        var cur = _cachedVignette;
        if (cur.W == width && cur.H == height && cur.Bytes.Length == width * height * 4)
            return cur.Bytes;

        lock (VignetteLock)
        {
            cur = _cachedVignette;
            if (cur.W == width && cur.H == height && cur.Bytes.Length == width * height * 4)
                return cur.Bytes;

            var buf = new byte[width * height * 4];
            for (var py = 0; py < height; py++)
            {
                var ny = (py / (float)height - 0.44f) * 2f;
                for (var px = 0; px < width; px++)
                {
                    var nx = (px / (float)width - 0.5f) * 2f;
                    var d = MathF.Min(1f, MathF.Sqrt(nx * nx + ny * ny) * 0.78f);
                    var idx = (py * width + px) * 4;
                    buf[idx] = (byte)(24 - d * 10);
                    buf[idx + 1] = (byte)(30 - d * 12);
                    buf[idx + 2] = (byte)(42 - d * 18);
                    buf[idx + 3] = 255;
                }
            }
            _cachedVignette = (width, height, buf);
            return buf;
        }
    }

    /// <summary>
    /// Computes skinned and Body-Mod sculpted world-space vertices/normals ONCE per pose change,
    /// so camera orbit, pan, and zoom can re-rasterize from this cache with zero bone/morph overhead.
    /// </summary>
    public static DeformedModelPose BuildDeformedPose(
        RenderableSkinnedModel? model,
        ActorSkeletonSnapshot snapshot,
        BodyModProportionPreset modPreset,
        string? selectedBoneName,
        bool computeSkinWeights,
        IReadOnlyList<BoneInjectionRule> rules,
        DeformedModelPose? reuse = null)
    {
        var pose = reuse ?? new DeformedModelPose();
        pose.Model = model;

        var skinMatrices = EvaluateSkinMatrices(
            model,
            snapshot,
            modPreset,
            rules,
            out var worldBones);
        pose.WorldBones = worldBones;

        if (model is null || model.Submeshes.Count == 0 || skinMatrices.Length == 0)
            return pose;

        while (pose.Submeshes.Count < model.Submeshes.Count)
            pose.Submeshes.Add(new DeformedSubmeshPose());

        var hasDirectBustWeights = model.BoneNames.Any(b =>
            b.Contains("mune", StringComparison.OrdinalIgnoreCase) ||
            b.Contains("chichi", StringComparison.OrdinalIgnoreCase));
        var hasDirectGluteWeights = model.BoneNames.Any(b =>
            b.Contains("siri", StringComparison.OrdinalIgnoreCase) ||
            b.Contains("oshiri", StringComparison.OrdinalIgnoreCase));
        var shouldSculptTorso = modPreset != BodyModProportionPreset.Native || HasActiveTorsoSculptRules(rules);
        var landmarks = shouldSculptTorso ? ComputeTorsoLandmarks(model) : default;

        Dictionary<int, float>? weightTargets = null;
        if (computeSkinWeights && !string.IsNullOrEmpty(selectedBoneName))
        {
            weightTargets = new Dictionary<int, float>();
            for (var bi = 0; bi < model.BoneNames.Count; bi++)
            {
                if (string.Equals(model.BoneNames[bi], selectedBoneName, StringComparison.OrdinalIgnoreCase))
                    weightTargets[bi] = 1.0f;
            }
            var activeRule = rules.FirstOrDefault(r => string.Equals(r.BoneName, selectedBoneName, StringComparison.OrdinalIgnoreCase));
            if (activeRule is not null)
            {
                foreach (var pName in activeRule.ProxyNativeBones)
                {
                    if (!SkeletonService.IsSafeAppendageProxy(selectedBoneName, pName, activeRule.ParentBoneName))
                        continue;
                    for (var bi = 0; bi < model.BoneNames.Count; bi++)
                    {
                        if (string.Equals(model.BoneNames[bi], pName, StringComparison.OrdinalIgnoreCase) && !weightTargets.ContainsKey(bi))
                            weightTargets[bi] = activeRule.ProxyWeight;
                    }
                }
            }
        }

        var boneExcludedFromTorsoSculpt = new bool[model.BoneNames.Count];
        if (shouldSculptTorso)
        {
            for (var bi = 0; bi < model.BoneNames.Count; bi++)
            {
                var bn = model.BoneNames[bi].ToLowerInvariant();
                // Never warp arm/forearm/hand, lower-leg/foot/toe, head/hair, or wing/tail appendage vertices during torso sculpts
                boneExcludedFromTorsoSculpt[bi] =
                    bn.Contains("ude_") || bn.Contains("te_") || bn.Contains("hkata") || bn.Contains("hhiji") || bn.Contains("hte_") ||
                    bn.Contains("bicep") || bn.Contains("forearm") || bn.Contains("nitoukin") || bn.Contains("yubi") ||
                    bn.Contains("oya_") || bn.Contains("hito_") || bn.Contains("naka_") || bn.Contains("kusuri_") || bn.Contains("koyu_") ||
                    bn.Contains("asi_b") || bn.Contains("asi_c") || bn.Contains("asi_d") || bn.Contains("asi_e") ||
                    bn.Contains("hiza") || bn.Contains("calf") || bn.Contains("tumasaki") || bn.Contains("toe") ||
                    bn.Contains("kubi") || bn.Contains("kao") || bn.Contains("kami") || bn.Contains("hair") || bn.Contains("mimi") ||
                    bn.Contains("wing") || bn.Contains("halo") || bn.Contains("sippo");
            }
        }

        var maxMatIdx = skinMatrices.Length - 1;
        for (var subIdx = 0; subIdx < model.Submeshes.Count; subIdx++)
        {
            var sub = model.Submeshes[subIdx];
            var subPose = pose.Submeshes[subIdx];
            var verts = sub.Vertices;
            subPose.EnsureCapacity(verts.Length);

            var allowTorsoSculpt = shouldSculptTorso &&
                                   sub.ClothSlot is ClothSlotKind.Body or ClothSlotKind.Top or ClothSlotKind.Bottoms;

            var outPos = subPose.WorldPositions;
            var outNorm = subPose.WorldNormals;
            var outHeat = subPose.HeatValues;

            for (var vi = 0; vi < verts.Length; vi++)
            {
                ref readonly var v = ref verts[vi];
                var m0 = skinMatrices[Math.Clamp(v.Bone0, 0, maxMatIdx)];
                var m1 = skinMatrices[Math.Clamp(v.Bone1, 0, maxMatIdx)];
                var m2 = skinMatrices[Math.Clamp(v.Bone2, 0, maxMatIdx)];
                var m3 = skinMatrices[Math.Clamp(v.Bone3, 0, maxMatIdx)];

                var wp =
                    Vector3.Transform(v.Position, m0) * v.Weight0 +
                    Vector3.Transform(v.Position, m1) * v.Weight1 +
                    Vector3.Transform(v.Position, m2) * v.Weight2 +
                    Vector3.Transform(v.Position, m3) * v.Weight3;

                if (allowTorsoSculpt)
                {
                    var exclWeight = 0f;
                    var b0 = Math.Clamp(v.Bone0, 0, boneExcludedFromTorsoSculpt.Length - 1);
                    var b1 = Math.Clamp(v.Bone1, 0, boneExcludedFromTorsoSculpt.Length - 1);
                    var b2 = Math.Clamp(v.Bone2, 0, boneExcludedFromTorsoSculpt.Length - 1);
                    var b3 = Math.Clamp(v.Bone3, 0, boneExcludedFromTorsoSculpt.Length - 1);
                    if (boneExcludedFromTorsoSculpt[b0]) exclWeight += v.Weight0;
                    if (boneExcludedFromTorsoSculpt[b1]) exclWeight += v.Weight1;
                    if (boneExcludedFromTorsoSculpt[b2]) exclWeight += v.Weight2;
                    if (boneExcludedFromTorsoSculpt[b3]) exclWeight += v.Weight3;
                    if (exclWeight < 0.35f)
                        wp = ApplyLiveBodyModDeformation(wp, landmarks!, modPreset, rules, hasDirectBustWeights, hasDirectGluteWeights);
                }

                var wn =
                    Vector3.TransformNormal(v.Normal, m0) * v.Weight0 +
                    Vector3.TransformNormal(v.Normal, m1) * v.Weight1 +
                    Vector3.TransformNormal(v.Normal, m2) * v.Weight2 +
                    Vector3.TransformNormal(v.Normal, m3) * v.Weight3;

                outPos[vi] = wp;
                outNorm[vi] = wn;

                if (weightTargets is not null)
                {
                    var h = 0f;
                    if (weightTargets.TryGetValue(v.Bone0, out var w0)) h += v.Weight0 * w0;
                    if (weightTargets.TryGetValue(v.Bone1, out var w1)) h += v.Weight1 * w1;
                    if (weightTargets.TryGetValue(v.Bone2, out var w2)) h += v.Weight2 * w2;
                    if (weightTargets.TryGetValue(v.Bone3, out var w3)) h += v.Weight3 * w3;
                    outHeat[vi] = Math.Clamp(h, 0f, 1f);
                }
            }
        }

        return pose;
    }

    public static void RenderToRgba(
        RenderableSkinnedModel? model,
        Matrix4x4[] skinMatrices,
        int width,
        int height,
        float yawDeg,
        float pitchDeg,
        float zoom,
        Vector2 panOffset,
        BodyModProportionPreset modPreset,
        ViewerRenderMode renderMode,
        string? selectedBoneName,
        IReadOnlyList<BoneInjectionRule> rules,
        IReadOnlySet<int> hiddenSubmeshIndices,
        IReadOnlyDictionary<ClothSlotKind, bool> slotVisibility,
        byte[] rgbaOut,
        float[] zBuffer,
        int[]? hitSubmeshBuffer = null,
        int selectedSubmeshIdx = -1,
        IReadOnlySet<int>? connectedSubmeshIndices = null)
    {
        var fallbackSnap = new ActorSkeletonSnapshot(0, nint.Zero, model?.SourceLabel ?? string.Empty, 0, 1, []);
        var pose = BuildDeformedPose(
            model,
            fallbackSnap,
            modPreset,
            selectedBoneName,
            renderMode == ViewerRenderMode.SkinWeights,
            rules);
        RenderDeformedPoseToRgba(
            pose,
            width,
            height,
            yawDeg,
            pitchDeg,
            zoom,
            panOffset,
            renderMode,
            hiddenSubmeshIndices,
            slotVisibility,
            rgbaOut,
            zBuffer,
            hitSubmeshBuffer,
            selectedSubmeshIdx,
            connectedSubmeshIndices);
    }

    /// <summary>
    /// Fast camera-only rasterizer over pre-skinned world vertices:
    /// uses cached vignette background, reusable projection buffers, incremental barycentrics,
    /// hardware reciprocal-sqrt normalization, and fast polynomial specular/rim approximations.
    /// </summary>
    public static void RenderDeformedPoseToRgba(
        DeformedModelPose pose,
        int width,
        int height,
        float yawDeg,
        float pitchDeg,
        float zoom,
        Vector2 panOffset,
        ViewerRenderMode renderMode,
        IReadOnlySet<int> hiddenSubmeshIndices,
        IReadOnlyDictionary<ClothSlotKind, bool> slotVisibility,
        byte[] rgbaOut,
        float[] zBuffer,
        int[]? hitSubmeshBuffer = null,
        int selectedSubmeshIdx = -1,
        IReadOnlySet<int>? connectedSubmeshIndices = null)
    {
        Array.Fill(zBuffer, float.MaxValue);
        if (hitSubmeshBuffer is not null)
            Array.Fill(hitSubmeshBuffer, -1);

        var bg = GetOrCreateVignette(width, height);
        Buffer.BlockCopy(bg, 0, rgbaOut, 0, width * height * 4);

        var model = pose.Model;
        if (model is null || model.Submeshes.Count == 0 || pose.Submeshes.Count < model.Submeshes.Count)
            return;

        var center = model.BoundsCenter + new Vector3(panOffset.X, panOffset.Y, 0f);
        var radius = MathF.Max(0.45f, model.BoundsRadius);
        var camDist = radius * 2.75f;
        var yawRad = yawDeg * (MathF.PI / 180f);
        var pitchRad = pitchDeg * (MathF.PI / 180f);
        var cosY = MathF.Cos(yawRad);
        var sinY = MathF.Sin(yawRad);
        var cosP = MathF.Cos(pitchRad);
        var sinP = MathF.Sin(pitchRad);
        var focal = MathF.Min(width, height) * 0.92f * zoom * (1.25f / MathF.Max(0.45f, radius)) * (camDist / 2.75f);
        var halfW = width * 0.5f;
        var halfH = height * 0.52f;

        var keyLight = Vector3.Normalize(new Vector3(0.55f, 0.72f, 0.85f));
        var rimLight = Vector3.Normalize(new Vector3(-0.35f, 0.45f, -0.80f));
        var halfV = Vector3.Normalize(keyLight + Vector3.UnitZ);

        // Pass 0 = Opaque geometry, Pass 1 = AlphaClip / AlphaBlend geometry (hair, lashes, brows, accessories)
        for (var pass = 0; pass < 2; pass++)
        {
            for (var subIdx = 0; subIdx < model.Submeshes.Count; subIdx++)
            {
                if (hiddenSubmeshIndices.Contains(subIdx))
                    continue;

                var sub = model.Submeshes[subIdx];
                if (slotVisibility.TryGetValue(sub.ClothSlot, out var slotShown) && !slotShown)
                    continue;

                var isAlphaPass = sub.AlphaClip || sub.AlphaBlend;
                if ((pass == 0 && isAlphaPass) || (pass == 1 && !isAlphaPass))
                    continue;

                var subPose = pose.Submeshes[subIdx];
                var verts = sub.Vertices;
                var worldPos = subPose.WorldPositions;
                var worldNorm = subPose.WorldNormals;
                var heatValues = subPose.HeatValues;
                var skinnedNorm = subPose.ProjNormScratch;
                var proj = subPose.ProjScratch;

                for (var vi = 0; vi < verts.Length; vi++)
                {
                    var p = worldPos[vi] - center;
                    var x1 = p.X * cosY - p.Z * sinY;
                    var z1 = p.X * sinY + p.Z * cosY;
                    var y2 = p.Y * cosP - z1 * sinP;
                    var z2 = p.Y * sinP + z1 * cosP;

                    var depth = MathF.Max(0.25f, camDist - z2);
                    var sc = focal / depth;
                    proj[vi] = (halfW + x1 * sc, halfH - y2 * sc, depth);

                    var dir = worldNorm[vi];
                    var nx1 = dir.X * cosY - dir.Z * sinY;
                    var nz1 = dir.X * sinY + dir.Z * cosY;
                    var ny2 = dir.Y * cosP - nz1 * sinP;
                    var nz2 = dir.Y * sinP + nz1 * cosP;
                    var lenSq = nx1 * nx1 + ny2 * ny2 + nz2 * nz2;
                    if (lenSq > 0.0001f)
                    {
                        var inv = MathF.ReciprocalSqrtEstimate(lenSq);
                        skinnedNorm[vi] = new Vector3(nx1 * inv, ny2 * inv, nz2 * inv);
                    }
                    else
                    {
                        skinnedNorm[vi] = Vector3.UnitZ;
                    }
                }

                var tex = sub.Texture;
                var texW = tex.Width;
                var texH = tex.Height;
                var texRgba = tex.Rgba;
                var indices = sub.Indices;
                var isSelectedSub = subIdx == selectedSubmeshIdx;
                var isConnectedSub = !isSelectedSub && connectedSubmeshIndices is not null && connectedSubmeshIndices.Contains(subIdx);
                var isWireMode = renderMode == ViewerRenderMode.Wireframe;
                var isWeightMode = renderMode == ViewerRenderMode.SkinWeights;
                var isMatcapMode = renderMode == ViewerRenderMode.MatcapNormals;
                var isTexturedMode = renderMode == ViewerRenderMode.InGameTextured;
                var isAlphaBlendTex = isTexturedMode && sub.AlphaBlend;

                for (var t = 0; t + 2 < indices.Length; t += 3)
                {
                    var i0 = indices[t];
                    var i1 = indices[t + 1];
                    var i2 = indices[t + 2];
                    if (i0 >= verts.Length || i1 >= verts.Length || i2 >= verts.Length) continue;

                    var n0 = skinnedNorm[i0];
                    var n1 = skinnedNorm[i1];
                    var n2 = skinnedNorm[i2];

                    // Backface culling for closed opaque body/face meshes to stop interior surfaces from z-fighting
                    if (!sub.DoubleSided && (n0.Z + n1.Z + n2.Z) < -0.35f)
                        continue;

                    var p0 = proj[i0];
                    var p1 = proj[i1];
                    var p2 = proj[i2];

                    var area = (p1.sx - p0.sx) * (p2.sy - p0.sy) - (p1.sy - p0.sy) * (p2.sx - p0.sx);
                    if (MathF.Abs(area) < 0.05f) continue;

                    var minX = Math.Max(0, (int)MathF.Floor(MathF.Min(p0.sx, MathF.Min(p1.sx, p2.sx))));
                    var maxX = Math.Min(width - 1, (int)MathF.Ceiling(MathF.Max(p0.sx, MathF.Max(p1.sx, p2.sx))));
                    var minY = Math.Max(0, (int)MathF.Floor(MathF.Min(p0.sy, MathF.Min(p1.sy, p2.sy))));
                    var maxY = Math.Min(height - 1, (int)MathF.Ceiling(MathF.Max(p0.sy, MathF.Max(p1.sy, p2.sy))));
                    if (minX > maxX || minY > maxY) continue;

                    var invArea = 1f / area;
                    var uv0 = verts[i0].UV;
                    var uv1 = verts[i1].UV;
                    var uv2 = verts[i2].UV;
                    var h0 = heatValues[i0];
                    var h1 = heatValues[i1];
                    var h2 = heatValues[i2];

                    // Incremental edge step constants (1 add per pixel instead of multiplies)
                    var db0dx = (p1.sy - p2.sy) * invArea;
                    var db0dy = (p2.sx - p1.sx) * invArea;
                    var db1dx = (p2.sy - p0.sy) * invArea;
                    var db1dy = (p0.sx - p2.sx) * invArea;

                    var startCx = minX + 0.5f;
                    var startCy = minY + 0.5f;
                    var b0Row = ((p1.sx - startCx) * (p2.sy - startCy) - (p1.sy - startCy) * (p2.sx - startCx)) * invArea;
                    var b1Row = ((p2.sx - startCx) * (p0.sy - startCy) - (p2.sy - startCy) * (p0.sx - startCx)) * invArea;

                    for (var py = minY; py <= maxY; py++, b0Row += db0dy, b1Row += db1dy)
                    {
                        var b0 = b0Row;
                        var b1 = b1Row;
                        var rowBase = py * width;

                        for (var px = minX; px <= maxX; px++, b0 += db0dx, b1 += db1dx)
                        {
                            var b2 = 1f - b0 - b1;
                            if (b0 < 0f || b1 < 0f || b2 < 0f) continue;

                            var z = b0 * p0.depth + b1 * p1.depth + b2 * p2.depth;
                            var bufIdx = rowBase + px;
                            if (z >= zBuffer[bufIdx]) continue;

                            var isEdge = isWireMode && (b0 < 0.045f || b1 < 0.045f || b2 < 0.045f);

                            var u = b0 * uv0.X + b1 * uv1.X + b2 * uv2.X;
                            var v = b0 * uv0.Y + b1 * uv1.Y + b2 * uv2.Y;
                            var tx = (int)(u * texW);
                            if ((uint)tx >= (uint)texW) tx = ((tx % texW) + texW) % texW;
                            var ty = (int)(v * texH);
                            if ((uint)ty >= (uint)texH) ty = ((ty % texH) + texH) % texH;
                            var tIdx = (ty * texW + tx) * 4;
                            var texAlpha = texRgba[tIdx + 3];

                            if (isTexturedMode && isAlphaPass && texAlpha < 24)
                                continue;

                            var nx = n0.X * b0 + n1.X * b1 + n2.X * b2;
                            var ny = n0.Y * b0 + n1.Y * b1 + n2.Y * b2;
                            var nz = n0.Z * b0 + n1.Z * b1 + n2.Z * b2;
                            var nLenSq = nx * nx + ny * ny + nz * nz;
                            if (nLenSq > 0.0001f)
                            {
                                var invN = MathF.ReciprocalSqrtEstimate(nLenSq);
                                nx *= invN;
                                ny *= invN;
                                nz *= invN;
                            }

                            var diff = MathF.Max(0.22f, nx * keyLight.X + ny * keyLight.Y + nz * keyLight.Z);
                            var absNz = nz >= 0f ? nz : -nz;
                            var rimTerm = 1f - absNz;
                            var rimDot = MathF.Max(0f, nx * rimLight.X + ny * rimLight.Y + nz * rimLight.Z);
                            var rim = rimTerm * rimTerm * rimDot * 0.42f;
                            var hDot = MathF.Max(0f, nx * halfV.X + ny * halfV.Y + nz * halfV.Z);
                            var h2s = hDot * hDot;
                            var h4s = h2s * h2s;
                            var spec = h4s * h4s * h4s * h4s * 0.16f;
                            var shade = MathF.Min(1.22f, 0.34f + diff * 0.70f + rim);

                            float rCol, gCol, bCol;
                            if (isEdge)
                            {
                                rCol = 0.45f; gCol = 0.78f; bCol = 1.0f;
                            }
                            else if (isWeightMode)
                            {
                                var hw = b0 * h0 + b1 * h1 + b2 * h2;
                                (rCol, gCol, bCol) = HeatColor(hw);
                                rCol *= shade; gCol *= shade; bCol *= shade;
                            }
                            else if (isMatcapMode)
                            {
                                var mDot = MathF.Max(0f, nx * 0.35f + ny * 0.55f + nz * 0.75f);
                                var m2 = mDot * mDot;
                                var m4 = m2 * m2;
                                var m8 = m4 * m4;
                                var matSpec = m8 * m8 * m8 * 0.55f;
                                var fresnel = rimTerm * rimTerm * 0.28f;
                                var tone = 0.25f + MathF.Max(0f, ny * 0.35f + nz * 0.65f) * 0.52f;
                                rCol = tone * 0.92f + matSpec + fresnel * 0.5f;
                                gCol = tone * 0.95f + matSpec + fresnel * 0.75f;
                                bCol = tone * 1.02f + matSpec + fresnel;
                            }
                            else
                            {
                                const float inv255 = 1f / 255f;
                                rCol = texRgba[tIdx] * inv255 * shade + spec;
                                gCol = texRgba[tIdx + 1] * inv255 * shade + spec;
                                bCol = texRgba[tIdx + 2] * inv255 * shade + spec;
                            }

                            if (isSelectedSub && !isEdge)
                            {
                                rCol = rCol * 0.85f + 0.10f;
                                gCol = gCol * 0.88f + 0.14f;
                                bCol = MathF.Min(1f, bCol * 0.92f + 0.24f);
                            }
                            else if (isConnectedSub && !isEdge)
                            {
                                rCol = MathF.Min(1f, rCol * 0.86f + 0.24f);
                                gCol = MathF.Min(1f, gCol * 0.86f + 0.16f);
                                bCol *= 0.72f;
                            }

                            var outIdx = bufIdx * 4;
                            if (isAlphaBlendTex && texAlpha < 240)
                            {
                                var srcA = texAlpha * (1f / 255f);
                                var invA = 1f - srcA;
                                rCol = rCol * srcA + rgbaOut[outIdx] * (1f / 255f) * invA;
                                gCol = gCol * srcA + rgbaOut[outIdx + 1] * (1f / 255f) * invA;
                                bCol = bCol * srcA + rgbaOut[outIdx + 2] * (1f / 255f) * invA;
                                if (srcA >= 0.45f)
                                {
                                    zBuffer[bufIdx] = z;
                                    if (hitSubmeshBuffer is not null)
                                        hitSubmeshBuffer[bufIdx] = subIdx;
                                }
                            }
                            else
                            {
                                zBuffer[bufIdx] = z;
                                if (hitSubmeshBuffer is not null)
                                    hitSubmeshBuffer[bufIdx] = subIdx;
                            }

                            rgbaOut[outIdx] = (byte)Math.Clamp((int)(rCol * 255f), 0, 255);
                            rgbaOut[outIdx + 1] = (byte)Math.Clamp((int)(gCol * 255f), 0, 255);
                            rgbaOut[outIdx + 2] = (byte)Math.Clamp((int)(bCol * 255f), 0, 255);
                            rgbaOut[outIdx + 3] = 255;
                        }
                    }
                }
            }
        }
    }

    private static (float R, float G, float B) HeatColor(float w)
    {
        var c = Math.Clamp(w, 0f, 1f);
        if (c < 0.01f) return (0.12f, 0.20f, 0.42f);
        if (c < 0.25f) { var t = c / 0.25f; return (0.12f, 0.20f + t * 0.60f, 0.42f + t * 0.55f); }
        if (c < 0.50f) { var t = (c - 0.25f) / 0.25f; return (0.12f + t * 0.10f, 0.80f, 0.97f - t * 0.60f); }
        if (c < 0.75f) { var t = (c - 0.50f) / 0.25f; return (0.22f + t * 0.76f, 0.80f + t * 0.05f, 0.37f - t * 0.30f); }
        var t2 = (c - 0.75f) / 0.25f;
        return (0.98f, 0.85f - t2 * 0.65f, 0.07f);
    }
}
