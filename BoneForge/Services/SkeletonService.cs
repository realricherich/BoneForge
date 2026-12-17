using System.Numerics;
using BoneForge.Models;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.Havok.Animation.Rig;
using FFXIVClientStructs.Havok.Common.Base.Math.QsTransform;
using FFXIVClientStructs.Havok.Common.Base.Math.Quaternion;
using FFXIVClientStructs.Havok.Common.Base.Math.Vector;

namespace BoneForge.Services;

public sealed record NativeBoneInfo(
    int PartialSkeletonIndex,
    int BoneIndex,
    string Name,
    short ParentIndex,
    string ParentName,
    Vector3 LocalTranslation,
    bool IsInjected,
    Vector3? ModelPosition = null);

public sealed record ActorSkeletonSnapshot(
    uint ObjectIndex,
    nint Address,
    string ActorName,
    uint ModelId,
    int PartialSkeletonCount,
    List<NativeBoneInfo> Bones);

/// <summary>
/// Interfaces with FFXIVClientStructs CharacterBase / Skeleton / PartialSkeleton / hkaSkeleton / hkaPose
/// to inspect native Havok bones, build catalog preview snapshots, and apply virtual/proxy rules.
/// </summary>
public sealed unsafe class SkeletonService(IPluginLog log) : IDisposable
{
    private sealed class ActorVirtualState
    {
        public Dictionary<string, (int PartialIdx, int BoneIdx)> NativePartialMap { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, Matrix4x4> VirtualModelTransforms { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<NativeBoneInfo> InjectedBoneSnapshots { get; } = [];
        public nint LastDrawObjPtr;
        public int LastRulesHash;
    }

    private readonly Dictionary<nint, ActorVirtualState> _actorStates = [];

    private static readonly Dictionary<string, (string? Parent, Vector3 LocalTrans, int Slot)> StandardBoneLayout =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["n_root"] = (null, new(0f, 0f, 0f), 0),
            ["n_hara"] = ("n_root", new(0f, 0.88f, 0f), 0),
            ["j_kosi"] = ("n_hara", new(0f, 0.04f, 0f), 0),
            ["j_sebo_a"] = ("n_hara", new(0f, 0.14f, 0f), 0),
            ["j_sebo_b"] = ("j_sebo_a", new(0f, 0.14f, 0f), 0),
            ["j_sebo_c"] = ("j_sebo_b", new(0f, 0.15f, 0f), 0),
            ["j_kubi"] = ("j_sebo_c", new(0f, 0.16f, 0f), 0),
            ["j_kao"] = ("j_kubi", new(0f, 0.13f, 0f), 1),
            ["j_ude_a_l"] = ("j_sebo_c", new(0.17f, 0.06f, 0f), 0),
            ["j_ude_b_l"] = ("j_ude_a_l", new(0.22f, -0.14f, 0f), 0),
            ["j_te_l"] = ("j_ude_b_l", new(0.18f, -0.18f, 0f), 0),
            ["j_ude_a_r"] = ("j_sebo_c", new(-0.17f, 0.06f, 0f), 0),
            ["j_ude_b_r"] = ("j_ude_a_r", new(-0.22f, -0.14f, 0f), 0),
            ["j_te_r"] = ("j_ude_b_r", new(-0.18f, -0.18f, 0f), 0),
            ["j_asi_a_l"] = ("j_kosi", new(0.095f, -0.05f, 0f), 0),
            ["j_asi_b_l"] = ("j_asi_a_l", new(0.01f, -0.39f, 0.02f), 0),
            ["j_asi_c_l"] = ("j_asi_b_l", new(0f, -0.40f, -0.02f), 0),
            ["j_asi_a_r"] = ("j_kosi", new(-0.095f, -0.05f, 0f), 0),
            ["j_asi_b_r"] = ("j_asi_a_r", new(-0.01f, -0.39f, 0.02f), 0),
            ["j_asi_c_r"] = ("j_asi_b_r", new(0f, -0.40f, -0.02f), 0),
            ["j_ex_wing_a_l"] = ("j_sebo_c", new(0.14f, 0.12f, -0.14f), 0),
            ["j_ex_wing_b_l"] = ("j_ex_wing_a_l", new(0.32f, 0.18f, -0.08f), 0),
            ["j_ex_wing_a_r"] = ("j_sebo_c", new(-0.14f, 0.12f, -0.14f), 0),
            ["j_ex_wing_b_r"] = ("j_ex_wing_a_r", new(-0.32f, 0.18f, -0.08f), 0),
            ["j_ex_wing_u_l"] = ("j_sebo_c", new(0.24f, 0.22f, -0.16f), 0),
            ["j_ex_wing_u_r"] = ("j_sebo_c", new(-0.24f, 0.22f, -0.16f), 0),
            ["j_ex_wing_d_l"] = ("j_sebo_b", new(0.28f, -0.06f, -0.18f), 0),
            ["j_ex_wing_d_r"] = ("j_sebo_b", new(-0.28f, -0.06f, -0.18f), 0),
            ["j_ex_halo_root"] = ("j_sebo_c", new(0f, 0.44f, -0.22f), 0),
            ["j_ex_cloth_l"] = ("j_sebo_c", new(0.22f, -0.16f, -0.10f), 0),
            ["j_ex_cloth_r"] = ("j_sebo_c", new(-0.22f, -0.16f, -0.10f), 0),
            ["j_ex_robe_f"] = ("j_kosi", new(0f, -0.20f, 0.12f), 0),
            ["j_ex_robe_b"] = ("j_kosi", new(0f, -0.22f, -0.14f), 0),
            ["j_ex_skirt_f"] = ("j_kosi", new(0f, -0.16f, 0.11f), 0),
            ["j_ex_skirt_b"] = ("j_kosi", new(0f, -0.18f, -0.12f), 0),
            ["j_ex_coat_l"] = ("j_kosi", new(0.14f, -0.16f, -0.08f), 0),
            ["j_ex_coat_r"] = ("j_kosi", new(-0.14f, -0.16f, -0.08f), 0),
            ["j_ex_dress_l"] = ("j_kosi", new(0.16f, -0.20f, -0.04f), 0),
            ["j_ex_dress_r"] = ("j_kosi", new(-0.16f, -0.20f, -0.04f), 0),
            ["j_ex_mantle_l"] = ("j_sebo_c", new(0.18f, 0.02f, -0.12f), 0),
            ["j_ex_mantle_r"] = ("j_sebo_c", new(-0.18f, 0.02f, -0.12f), 0),
            ["j_ex_mimi_a_l"] = ("j_kao", new(0.11f, 0.05f, -0.02f), 1),
            ["j_ex_mimi_a_r"] = ("j_kao", new(-0.11f, 0.05f, -0.02f), 1),
            ["j_ex_hair_l"] = ("j_kao", new(0.09f, -0.08f, -0.04f), 1),
            ["j_ex_hair_r"] = ("j_kao", new(-0.09f, -0.08f, -0.04f), 1),
            ["j_mimi_l"] = ("j_kao", new(0.06f, 0.16f, -0.01f), 1),
            ["j_mimi_r"] = ("j_kao", new(-0.06f, 0.16f, -0.01f), 1),
            ["j_sippo_a"] = ("j_kosi", new(0f, -0.22f, -0.14f), 0),
            ["j_sippo_b"] = ("j_sippo_a", new(0.06f, -0.26f, -0.16f), 0),
            ["j_sippo_c"] = ("j_sippo_b", new(0.14f, -0.20f, -0.14f), 0),
        };

    public ActorSkeletonSnapshot BuildCatalogSnapshot(
        string displayName,
        uint modelId,
        IReadOnlyList<string> nativeBoneNames,
        IReadOnlyList<BoneInjectionRule> activeRules)
    {
        var bones = new List<NativeBoneInfo>();
        var indexByName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < nativeBoneNames.Count; i++)
        {
            var name = nativeBoneNames[i];
            indexByName.TryAdd(name, i);
        }

        for (var i = 0; i < nativeBoneNames.Count; i++)
        {
            var name = nativeBoneNames[i];
            string? parentName = null;
            var localTrans = Vector3.Zero;
            var slot = 0;

            if (StandardBoneLayout.TryGetValue(name, out var layout))
            {
                parentName = layout.Parent;
                localTrans = layout.LocalTrans;
                slot = layout.Slot;
            }
            else if (i > 0)
            {
                parentName = SkinnedPreviewMesh.InferCanonicalParent(name) ?? nativeBoneNames[0];
            }

            short parentIdx = -1;
            if (!string.IsNullOrEmpty(parentName) && indexByName.TryGetValue(parentName, out var resolvedIdx))
                parentIdx = (short)resolvedIdx;
            else if (i > 0 && string.IsNullOrEmpty(parentName))
            {
                parentName = "n_root";
                parentIdx = indexByName.TryGetValue("n_root", out var rootIdx) ? (short)rootIdx : (short)0;
            }

            bones.Add(new NativeBoneInfo(
                slot,
                i,
                name,
                parentIdx,
                parentName ?? string.Empty,
                localTrans,
                false));
        }

        var nextIdx = nativeBoneNames.Count;
        var resolvedMap = new Dictionary<string, int>(indexByName, StringComparer.OrdinalIgnoreCase);

        void AppendCatalogRule(BoneInjectionRule rule)
        {
            if (!rule.Enabled || indexByName.ContainsKey(rule.BoneName) || resolvedMap.ContainsKey(rule.BoneName))
                return;

            var parentName = ResolveCatalogParent(rule, resolvedMap);
            rule.ResolvedParentBone = parentName;
            var parentIdx = !string.IsNullOrEmpty(parentName) && resolvedMap.TryGetValue(parentName, out var idx)
                ? (short)idx
                : (short)-1;

            resolvedMap[rule.BoneName] = nextIdx;
            bones.Add(new NativeBoneInfo(
                rule.PartialSkeletonIndex,
                nextIdx++,
                rule.BoneName,
                parentIdx,
                parentName,
                rule.ReferenceTranslation + rule.LiveTranslation,
                true));
        }

        foreach (var rule in activeRules)
            AppendCatalogRule(rule);

        foreach (var facialRule in BodyModPacks.UniversalFacialBones)
            AppendCatalogRule(facialRule);

        var maxSlot = bones.Count > 0 ? bones.Max(b => b.PartialSkeletonIndex) + 1 : 1;
        return new ActorSkeletonSnapshot(
            0,
            nint.Zero,
            displayName,
            modelId,
            Math.Max(1, maxSlot),
            bones);
    }

    private static string ResolveCatalogParent(BoneInjectionRule rule, Dictionary<string, int> known)
    {
        if (known.ContainsKey(rule.ParentBoneName))
            return rule.ParentBoneName;

        foreach (var fb in rule.FallbackParents)
        {
            if (known.ContainsKey(fb))
                return fb;
        }

        return known.ContainsKey("n_root") ? "n_root" : known.Keys.FirstOrDefault() ?? string.Empty;
    }

    public ActorSkeletonSnapshot? InspectActor(IGameObject? gameObject)
    {
        if (gameObject is null || gameObject.Address == nint.Zero)
            return null;

        var chara = (Character*)gameObject.Address;
        var drawObj = chara->GameObject.DrawObject;
        if (drawObj is null || drawObj->GetObjectType() != ObjectType.CharacterBase)
            return null;

        var charaBase = (CharacterBase*)drawObj;
        var skeleton = charaBase->Skeleton;
        if (skeleton is null || skeleton->PartialSkeletons is null)
            return null;

        var bones = new List<NativeBoneInfo>();
        var partialCount = skeleton->PartialSkeletonCount;
        var worldMatricesByName = new Dictionary<string, Matrix4x4>(StringComparer.OrdinalIgnoreCase);

        for (var p = 0; p < partialCount; p++)
        {
            var partial = &skeleton->PartialSkeletons[p];
            var pose = partial->GetHavokPose(0);
            if (pose is null || pose->Skeleton is null)
                continue;

            var hkaSkel = pose->Skeleton;
            var boneCount = hkaSkel->Bones.Length;
            var localPose = pose->LocalPose;
            var modelPose = pose->ModelPose;
            var refPose = hkaSkel->ReferencePose;
            var useRefPose = refPose.Length >= boneCount && boneCount > 0;

            var worldMats = new Matrix4x4[boneCount];
            var computed = new byte[boneCount]; // 0 = unvisited, 1 = visiting, 2 = done

            Matrix4x4 EvalBindWorld(int idx)
            {
                if (idx < 0 || idx >= boneCount)
                    return Matrix4x4.Identity;
                if (computed[idx] == 2)
                    return worldMats[idx];
                if (computed[idx] == 1)
                    return Matrix4x4.Identity;
                computed[idx] = 1;

                var bn = hkaSkel->Bones[idx].Name.String;
                var pIdx = idx < hkaSkel->ParentIndices.Length ? hkaSkel->ParentIndices[idx] : (short)-1;

                // Shared partial-skeleton root (e.g. j_kao on Face/Hair PartialSkeleton[1]/[2])
                // inherits the full parent skeleton matrix (both position & orientation) cleanly.
                if ((pIdx < 0 || pIdx >= boneCount || pIdx == idx) &&
                    !string.IsNullOrEmpty(bn) &&
                    worldMatricesByName.TryGetValue(bn, out var sharedRootMat))
                {
                    worldMats[idx] = sharedRootMat;
                    computed[idx] = 2;
                    return sharedRootMat;
                }

                if (!useRefPose && idx < modelPose.Length)
                {
                    var mp = modelPose[idx];
                    var matMp = QsTransformToMatrix(mp);
                    if (p > 0 && pIdx < 0 && !string.IsNullOrEmpty(bn))
                    {
                        var canonParent = SkinnedPreviewMesh.InferCanonicalParent(bn);
                        if (!string.IsNullOrEmpty(canonParent) && worldMatricesByName.TryGetValue(canonParent, out var anchor))
                            matMp *= anchor;
                    }
                    worldMats[idx] = matMp;
                    computed[idx] = 2;
                    return matMp;
                }

                var parentMat = Matrix4x4.Identity;
                if (pIdx >= 0 && pIdx < boneCount && pIdx != idx)
                {
                    parentMat = EvalBindWorld(pIdx);
                }
                else if (p > 0 && !string.IsNullOrEmpty(bn))
                {
                    var canonParent = SkinnedPreviewMesh.InferCanonicalParent(bn);
                    if (!string.IsNullOrEmpty(canonParent) && worldMatricesByName.TryGetValue(canonParent, out var anchor))
                        parentMat = anchor;
                }

                var src = useRefPose
                    ? refPose[idx]
                    : (idx < localPose.Length ? localPose[idx] : default);
                var q = new Quaternion(src.Rotation.X, src.Rotation.Y, src.Rotation.Z, src.Rotation.W);
                q = q.LengthSquared() < 0.0001f || !IsFinite(q) ? Quaternion.Identity : Quaternion.Normalize(q);
                var sx = float.IsFinite(src.Scale.X) && MathF.Abs(src.Scale.X) > 0.0001f ? src.Scale.X : 1f;
                var sy = float.IsFinite(src.Scale.Y) && MathF.Abs(src.Scale.Y) > 0.0001f ? src.Scale.Y : 1f;
                var sz = float.IsFinite(src.Scale.Z) && MathF.Abs(src.Scale.Z) > 0.0001f ? src.Scale.Z : 1f;
                var tx = float.IsFinite(src.Translation.X) ? src.Translation.X : 0f;
                var ty = float.IsFinite(src.Translation.Y) ? src.Translation.Y : 0f;
                var tz = float.IsFinite(src.Translation.Z) ? src.Translation.Z : 0f;

                var localMat =
                    Matrix4x4.CreateScale(sx, sy, sz) *
                    Matrix4x4.CreateFromQuaternion(q) *
                    Matrix4x4.CreateTranslation(tx, ty, tz);

                var res = localMat * parentMat;
                worldMats[idx] = res;
                computed[idx] = 2;
                return res;
            }

            for (var i = 0; i < boneCount; i++)
            {
                var name = hkaSkel->Bones[i].Name.String ?? $"bone_{i}";
                var parentIdx = i < hkaSkel->ParentIndices.Length ? hkaSkel->ParentIndices[i] : (short)-1;
                var parentName = parentIdx >= 0 && parentIdx < boneCount
                    ? hkaSkel->Bones[parentIdx].Name.String ?? string.Empty
                    : string.Empty;

                var localPos = Vector3.Zero;
                if (i < localPose.Length)
                {
                    var t = localPose[i].Translation;
                    localPos = new Vector3(t.X, t.Y, t.Z);
                }

                var modelMat = EvalBindWorld(i);
                if (!string.IsNullOrWhiteSpace(name))
                    worldMatricesByName.TryAdd(name, modelMat);

                var modelPos = IsFinite(modelMat.Translation) ? modelMat.Translation : (Vector3?)null;
                bones.Add(new NativeBoneInfo(p, i, name, parentIdx, parentName, localPos, false, modelPos));
            }
        }

        if (_actorStates.TryGetValue(gameObject.Address, out var virtualState))
            bones.AddRange(virtualState.InjectedBoneSnapshots);

        var modelId = chara->ModelContainer.ModelCharaId > 0
            ? (uint)chara->ModelContainer.ModelCharaId
            : 0u;

        return new ActorSkeletonSnapshot(
            (uint)gameObject.ObjectIndex,
            gameObject.Address,
            gameObject.Name.TextValue,
            modelId,
            partialCount,
            bones);
    }

    /// <summary>
    /// Resolves parent bone anchors across all PartialSkeletons (body + face + hair), evaluates
    /// virtual/missing bones automatically, and drives any mapped proxy or native bones in Havok LocalPose memory.
    /// </summary>
    public void ApplyRulesToActor(
        IGameObject gameObject,
        IReadOnlyList<BoneInjectionRule> rules)
    {
        if (gameObject.Address == nint.Zero || rules.Count == 0)
            return;

        var hasAnyLiveDelta = false;
        var rulesHash = rules.Count * 397;
        for (var i = 0; i < rules.Count; i++)
        {
            var r = rules[i];
            rulesHash = unchecked(rulesHash * 31 + (r.Enabled ? 1 : 0) + StringComparer.OrdinalIgnoreCase.GetHashCode(r.BoneName));
            if (!r.Enabled)
                continue;
            if (r.LiveTranslation != Vector3.Zero ||
                r.LiveRotationDeg != Vector3.Zero ||
                Vector3.DistanceSquared(r.LiveScale, Vector3.One) >= 0.00001f)
            {
                hasAnyLiveDelta = true;
            }
        }

        var chara = (Character*)gameObject.Address;
        var drawObj = chara->GameObject.DrawObject;
        if (drawObj is null || drawObj->GetObjectType() != ObjectType.CharacterBase)
            return;

        var charaBase = (CharacterBase*)drawObj;
        var skeleton = charaBase->Skeleton;
        if (skeleton is null || skeleton->PartialSkeletons is null || skeleton->PartialSkeletonCount <= 0)
            return;

        var drawPtr = (nint)drawObj;
        if (!_actorStates.TryGetValue(gameObject.Address, out var state))
        {
            state = new ActorVirtualState();
            _actorStates[gameObject.Address] = state;
        }

        if (!hasAnyLiveDelta &&
            state.LastDrawObjPtr == drawPtr &&
            state.LastRulesHash == rulesHash &&
            state.InjectedBoneSnapshots.Count > 0)
        {
            return;
        }

        state.LastDrawObjPtr = drawPtr;
        state.LastRulesHash = rulesHash;
        state.NativePartialMap.Clear();
        state.VirtualModelTransforms.Clear();
        state.InjectedBoneSnapshots.Clear();

        var partialCount = skeleton->PartialSkeletonCount;
        var poses = new hkaPose*[partialCount];
        var nativeChildrenByPartialIdx = new Dictionary<(int PartialIdx, int BoneIdx), List<int>>();
        var totalNativeBones = 0;

        for (var p = 0; p < partialCount; p++)
        {
            var pose = skeleton->PartialSkeletons[p].GetHavokPose(0);
            if (pose is null || pose->Skeleton is null || pose->Skeleton->Bones.Length <= 0)
                continue;

            poses[p] = pose;
            var skel = pose->Skeleton;
            totalNativeBones += skel->Bones.Length;

            for (var i = 0; i < skel->Bones.Length; i++)
            {
                var name = skel->Bones[i].Name.String;
                if (!string.IsNullOrEmpty(name))
                    state.NativePartialMap.TryAdd(name, (p, i));

                var pIdx = i < skel->ParentIndices.Length ? skel->ParentIndices[i] : (short)-1;
                if (pIdx >= 0 && pIdx < skel->Bones.Length && pIdx != i)
                {
                    var key = (p, (int)pIdx);
                    if (!nativeChildrenByPartialIdx.TryGetValue(key, out var list))
                    {
                        list = [];
                        nativeChildrenByPartialIdx[key] = list;
                    }
                    list.Add(i);
                }
            }
        }

        if (poses[0] is null)
            return;

        var activeRuleBones = rules
            .Where(r => r.Enabled)
            .Select(r => r.BoneName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var virtualIdxBase = totalNativeBones;

        foreach (var rule in rules)
        {
            if (!rule.Enabled)
            {
                rule.IsAppliedInMemory = false;
                continue;
            }

            var nativeAlreadyExists = state.NativePartialMap.TryGetValue(rule.BoneName, out var selfLoc);

            var resolvedParent = ResolveParentBoneName(rule, state.NativePartialMap, state.VirtualModelTransforms);
            rule.ResolvedParentBone = resolvedParent;

            if (string.IsNullOrEmpty(resolvedParent))
            {
                rule.IsAppliedInMemory = false;
                continue;
            }

            var parentMatrix = Matrix4x4.Identity;
            if (state.NativePartialMap.TryGetValue(resolvedParent, out var parentLoc) &&
                parentLoc.PartialIdx >= 0 && parentLoc.PartialIdx < partialCount &&
                poses[parentLoc.PartialIdx] is not null &&
                parentLoc.BoneIdx >= 0 &&
                parentLoc.BoneIdx < poses[parentLoc.PartialIdx]->ModelPose.Length)
            {
                parentMatrix = QsTransformToMatrix(poses[parentLoc.PartialIdx]->ModelPose[parentLoc.BoneIdx]);
            }
            else if (state.VirtualModelTransforms.TryGetValue(resolvedParent, out var vParent))
            {
                parentMatrix = vParent;
            }

            var totalTrans = rule.ReferenceTranslation + rule.LiveTranslation;
            var totalRot = rule.ReferenceRotationDeg + rule.LiveRotationDeg;
            var totalScale = rule.ReferenceScale * rule.LiveScale;

            var localMatrix =
                Matrix4x4.CreateScale(totalScale) *
                Matrix4x4.CreateFromYawPitchRoll(
                    DegreesToRadians(totalRot.Y),
                    DegreesToRadians(totalRot.X),
                    DegreesToRadians(totalRot.Z)) *
                Matrix4x4.CreateTranslation(totalTrans);

            var modelMatrix = localMatrix * parentMatrix;
            state.VirtualModelTransforms[rule.BoneName] = modelMatrix;

            if (hasAnyLiveDelta)
            {
                if (nativeAlreadyExists && selfLoc.PartialIdx < partialCount && poses[selfLoc.PartialIdx] is not null)
                {
                    var selfPose = poses[selfLoc.PartialIdx];
                    var selfSkel = selfPose->Skeleton;
                    ApplyDeltaToPoseBone(selfPose, selfLoc.BoneIdx, rule.LiveTranslation, rule.LiveRotationDeg, rule.LiveScale, 1.0f);

                    if (!rule.SyncChildren && nativeChildrenByPartialIdx.TryGetValue(selfLoc, out var directChildren))
                    {
                        var childTrans = -rule.LiveTranslation;
                        var childRot = -rule.LiveRotationDeg;
                        var childScale = new Vector3(
                            MathF.Abs(rule.LiveScale.X) > 0.01f ? 1f / rule.LiveScale.X : 1f,
                            MathF.Abs(rule.LiveScale.Y) > 0.01f ? 1f / rule.LiveScale.Y : 1f,
                            MathF.Abs(rule.LiveScale.Z) > 0.01f ? 1f / rule.LiveScale.Z : 1f);

                        foreach (var childIdx in directChildren)
                        {
                            var cName = childIdx < selfSkel->Bones.Length ? selfSkel->Bones[childIdx].Name.String : null;
                            if (!string.IsNullOrEmpty(cName) && activeRuleBones.Contains(cName))
                                continue;
                            ApplyDeltaToPoseBone(selfPose, childIdx, childTrans, childRot, childScale, 1.0f);
                        }
                    }
                }
                else if (rule.SyncChildren)
                {
                    foreach (var proxyName in rule.ProxyNativeBones)
                    {
                        if (IsSafeAppendageProxy(rule.BoneName, proxyName, resolvedParent) &&
                            state.NativePartialMap.TryGetValue(proxyName, out var proxyLoc) &&
                            proxyLoc.PartialIdx < partialCount &&
                            poses[proxyLoc.PartialIdx] is not null)
                        {
                            ApplyDeltaToPoseBone(
                                poses[proxyLoc.PartialIdx],
                                proxyLoc.BoneIdx,
                                rule.LiveTranslation,
                                rule.LiveRotationDeg,
                                rule.LiveScale,
                                Math.Clamp(rule.ProxyWeight, 0.05f, 1f));
                        }
                    }
                }
            }

            rule.IsAppliedInMemory = true;
            if (!nativeAlreadyExists)
            {
                var pIndex = state.NativePartialMap.TryGetValue(resolvedParent, out var pLoc) ? (short)pLoc.BoneIdx : (short)-1;
                var slot = rule.PartialSkeletonIndex >= 0 && rule.PartialSkeletonIndex < partialCount
                    ? rule.PartialSkeletonIndex
                    : (state.NativePartialMap.TryGetValue(resolvedParent, out var resolvedLoc) ? resolvedLoc.PartialIdx : 0);

                state.InjectedBoneSnapshots.Add(new NativeBoneInfo(
                    slot,
                    virtualIdxBase++,
                    rule.BoneName,
                    pIndex,
                    resolvedParent,
                    totalTrans,
                    true));
            }
        }
    }

    public void ClearActorState(nint address) => _actorStates.Remove(address);

    private static string ResolveParentBoneName(
        BoneInjectionRule rule,
        Dictionary<string, (int PartialIdx, int BoneIdx)> nativeMap,
        Dictionary<string, Matrix4x4> virtualMap)
    {
        if (nativeMap.ContainsKey(rule.ParentBoneName) || virtualMap.ContainsKey(rule.ParentBoneName))
            return rule.ParentBoneName;

        foreach (var fb in rule.FallbackParents)
        {
            if (nativeMap.ContainsKey(fb) || virtualMap.ContainsKey(fb))
                return fb;
        }

        return nativeMap.ContainsKey("n_root") ? "n_root" : nativeMap.Keys.FirstOrDefault() ?? string.Empty;
    }

    public static bool IsSafeAppendageProxy(string sourceBoneName, string? proxyName, string? parentBoneName = null)
    {
        if (string.IsNullOrWhiteSpace(proxyName))
            return false;

        if (string.Equals(proxyName, sourceBoneName, StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrEmpty(parentBoneName) && string.Equals(proxyName, parentBoneName, StringComparison.OrdinalIgnoreCase)))
            return false;

        var p = proxyName.ToLowerInvariant();

        // Core structural spine, pelvis, collarbones, arms, hands, legs, feet, neck, and head must NEVER
        // be mutated as a proxy by another bone (otherwise scaling j_mune_l warps forearms, head, or toes).
        if (p is "n_root" or "n_hara" or "j_kosi" or "j_kubi" or "j_kao" ||
            p.StartsWith("j_sebo_", StringComparison.Ordinal) ||
            p.StartsWith("j_sako_", StringComparison.Ordinal) ||
            p.StartsWith("j_ude_", StringComparison.Ordinal) ||
            p.StartsWith("j_te_", StringComparison.Ordinal) ||
            p.StartsWith("n_hkata_", StringComparison.Ordinal) ||
            p.StartsWith("n_hhiji_", StringComparison.Ordinal) ||
            p.StartsWith("n_hte_", StringComparison.Ordinal) ||
            p.StartsWith("j_asi_", StringComparison.Ordinal) ||
            p.StartsWith("n_hiza", StringComparison.Ordinal) ||
            p.StartsWith("j_mune_", StringComparison.Ordinal) ||
            p.StartsWith("j_siri_", StringComparison.Ordinal))
        {
            return false;
        }

        // Allow genuine custom appendage proxies (wings, halo, tails, ears, skirts/drapes)
        return p.StartsWith("j_ex_", StringComparison.Ordinal) ||
               p.StartsWith("j_sippo", StringComparison.Ordinal) ||
               p.Contains("wing", StringComparison.Ordinal) ||
               p.Contains("halo", StringComparison.Ordinal) ||
               p.Contains("skirt", StringComparison.Ordinal) ||
               p.Contains("mimi", StringComparison.Ordinal);
    }

    private static void ApplyDeltaToPoseBone(
        hkaPose* pose,
        int boneIdx,
        Vector3 deltaTrans,
        Vector3 deltaRotDeg,
        Vector3 targetScale,
        float weight)
    {
        if (boneIdx < 0 || boneIdx >= pose->LocalPose.Length)
            return;

        if (deltaTrans == Vector3.Zero &&
            deltaRotDeg == Vector3.Zero &&
            Vector3.DistanceSquared(targetScale, Vector3.One) < 0.00001f)
            return;

        if (!float.IsFinite(weight) || weight <= 0f)
            return;

        if (!IsFinite(deltaTrans) || !IsFinite(deltaRotDeg) || !IsFinite(targetScale))
            return;

        var local = pose->LocalPose[boneIdx];

        var weightedTrans = deltaTrans * weight;
        local.Translation = new hkVector4f
        {
            X = local.Translation.X + weightedTrans.X,
            Y = local.Translation.Y + weightedTrans.Y,
            Z = local.Translation.Z + weightedTrans.Z,
            W = local.Translation.W,
        };

        if (deltaRotDeg != Vector3.Zero)
        {
            var qOrig = new Quaternion(
                local.Rotation.X,
                local.Rotation.Y,
                local.Rotation.Z,
                local.Rotation.W);
            qOrig = qOrig.LengthSquared() < 0.0001f || !IsFinite(qOrig)
                ? Quaternion.Identity
                : Quaternion.Normalize(qOrig);

            var qDelta = Quaternion.CreateFromYawPitchRoll(
                DegreesToRadians(deltaRotDeg.Y * weight),
                DegreesToRadians(deltaRotDeg.X * weight),
                DegreesToRadians(deltaRotDeg.Z * weight));
            var qCombined = Quaternion.Normalize(qOrig * qDelta);
            if (IsFinite(qCombined))
            {
                local.Rotation = new hkQuaternionf
                {
                    X = qCombined.X,
                    Y = qCombined.Y,
                    Z = qCombined.Z,
                    W = qCombined.W,
                };
            }
        }

        var weightedScale = Vector3.Lerp(Vector3.One, targetScale, weight);
        local.Scale = new hkVector4f
        {
            X = local.Scale.X * weightedScale.X,
            Y = local.Scale.Y * weightedScale.Y,
            Z = local.Scale.Z * weightedScale.Z,
            W = local.Scale.W,
        };

        pose->LocalPose[boneIdx] = local;
    }

    private static bool IsFinite(Vector3 v) =>
        float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    private static bool IsFinite(Quaternion q) =>
        float.IsFinite(q.X) && float.IsFinite(q.Y) && float.IsFinite(q.Z) && float.IsFinite(q.W);

    private static Matrix4x4 QsTransformToMatrix(hkQsTransformf t)
    {
        var scale = Matrix4x4.CreateScale(t.Scale.X, t.Scale.Y, t.Scale.Z);
        var rot = Matrix4x4.CreateFromQuaternion(new Quaternion(t.Rotation.X, t.Rotation.Y, t.Rotation.Z, t.Rotation.W));
        var trans = Matrix4x4.CreateTranslation(t.Translation.X, t.Translation.Y, t.Translation.Z);
        return scale * rot * trans;
    }

    private static float DegreesToRadians(float deg) => deg * (MathF.PI / 180f);

    public void Dispose()
    {
        _actorStates.Clear();
        log.Debug("SkeletonService disposed.");
    }
}
