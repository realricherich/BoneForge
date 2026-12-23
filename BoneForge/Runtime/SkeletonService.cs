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

namespace BoneForge.Runtime;

public readonly record struct CustomizePlusBoneTransform(
    Vector3 Translation,
    Vector3 RotationDeg,
    Vector3 Scaling,
    Vector3 ChildScaling);

/// <summary>
/// Interfaces with FFXIVClientStructs CharacterBase / Skeleton / PartialSkeleton / hkaSkeleton / hkaPose
/// to inspect native Havok bones, build catalog preview snapshots, and apply virtual/proxy rules.
/// </summary>
public sealed unsafe class SkeletonService(IPluginLog log) : IDisposable
{
    private sealed class ActorVirtualState
    {
        public Dictionary<string, int> NativeIndexMap { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, Matrix4x4> VirtualModelTransforms { get; } = new(StringComparer.Ordinal);
        public List<NativeBoneInfo> InjectedBoneSnapshots { get; } = [];
    }

    private struct LastWrittenBoneState
    {
        public Vector3 WrittenTrans;
        public Quaternion WrittenRot;
        public Vector3 WrittenScale;
        public Vector3 AppliedTrans;
        public Quaternion AppliedRot;
        public Vector3 AppliedScale;
    }

    private readonly Dictionary<nint, ActorVirtualState> _actorStates = [];
    private readonly object _poseWriteLock = new();
    private readonly Dictionary<(nint PosePtr, int BoneIdx), LastWrittenBoneState> _lastWrittenPoseBones = [];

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
            else if (i > 0)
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

        foreach (var rule in activeRules)
        {
            if (!rule.Enabled)
                continue;

            if (indexByName.ContainsKey(rule.BoneName))
                continue;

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

        for (var p = 0; p < partialCount; p++)
        {
            var partial = &skeleton->PartialSkeletons[p];
            var pose = partial->GetHavokPose(0);
            if (pose is null || pose->Skeleton is null)
                continue;

            var hkaSkel = pose->Skeleton;
            var boneCount = hkaSkel->Bones.Length;
            var localPose = pose->LocalPose;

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

                bones.Add(new NativeBoneInfo(p, i, name, parentIdx, parentName, localPos, false));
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
    /// Resolves parent bone anchors, evaluates local/model-space transforms for all active BoneInjectionRules,
    /// and drives any mapped proxy native bones directly inside Havok LocalPose memory.
    /// </summary>
    public void ApplyRulesToActor(
        IGameObject gameObject,
        IReadOnlyList<BoneInjectionRule> rules)
    {
        if (gameObject.Address == nint.Zero)
            return;

        var hasAnyLiveDelta = false;
        for (var i = 0; i < rules.Count; i++)
        {
            var r = rules[i];
            if (!r.Enabled)
                continue;
            if (r.LiveTranslation != Vector3.Zero ||
                r.LiveRotationDeg != Vector3.Zero ||
                Vector3.DistanceSquared(r.LiveScale, Vector3.One) >= 0.00001f)
            {
                hasAnyLiveDelta = true;
                break;
            }
        }

        if (!hasAnyLiveDelta)
            return;

        var chara = (Character*)gameObject.Address;
        var drawObj = chara->GameObject.DrawObject;
        if (drawObj is null || drawObj->GetObjectType() != ObjectType.CharacterBase)
            return;

        var charaBase = (CharacterBase*)drawObj;
        var skeleton = charaBase->Skeleton;
        if (skeleton is null || skeleton->PartialSkeletons is null || skeleton->PartialSkeletonCount <= 0)
            return;

        if (!_actorStates.TryGetValue(gameObject.Address, out var state))
        {
            state = new ActorVirtualState();
            _actorStates[gameObject.Address] = state;
        }

        state.NativeIndexMap.Clear();
        state.InjectedBoneSnapshots.Clear();

        var mainPose = skeleton->PartialSkeletons[0].GetHavokPose(0);
        if (mainPose is null || mainPose->Skeleton is null)
            return;

        var mainSkel = mainPose->Skeleton;
        var nativeChildrenByIdx = new Dictionary<int, List<int>>();
        for (var i = 0; i < mainSkel->Bones.Length; i++)
        {
            var name = mainSkel->Bones[i].Name.String;
            if (!string.IsNullOrEmpty(name))
                state.NativeIndexMap.TryAdd(name, i);

            var pIdx = i < mainSkel->ParentIndices.Length ? mainSkel->ParentIndices[i] : (short)-1;
            if (pIdx >= 0 && pIdx != i)
            {
                if (!nativeChildrenByIdx.TryGetValue(pIdx, out var list))
                {
                    list = [];
                    nativeChildrenByIdx[pIdx] = list;
                }
                list.Add(i);
            }
        }

        var activeRuleBones = rules
            .Where(r => r.Enabled)
            .Select(r => r.BoneName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var virtualIdxBase = mainSkel->Bones.Length;

        foreach (var rule in rules)
        {
            if (!rule.Enabled)
            {
                rule.IsAppliedInMemory = false;
                continue;
            }

            var nativeAlreadyExists = state.NativeIndexMap.ContainsKey(rule.BoneName);

            var resolvedParent = ResolveParentBoneName(rule, state.NativeIndexMap, state.VirtualModelTransforms);
            rule.ResolvedParentBone = resolvedParent;

            if (string.IsNullOrEmpty(resolvedParent))
            {
                rule.IsAppliedInMemory = false;
                continue;
            }

            var parentMatrix = Matrix4x4.Identity;
            if (state.NativeIndexMap.TryGetValue(resolvedParent, out var parentIdx) &&
                parentIdx < mainPose->ModelPose.Length)
            {
                parentMatrix = QsTransformToMatrix(mainPose->ModelPose[parentIdx]);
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

            if (nativeAlreadyExists && state.NativeIndexMap.TryGetValue(rule.BoneName, out var selfIdx))
            {
                ApplyDeltaToPoseBone(mainPose, selfIdx, rule.LiveTranslation, rule.LiveRotationDeg, rule.LiveScale, 1.0f);

                // When Sync is ON, Havok parent-child hierarchy inherits 1:1 proportional translation,
                // rotation, and scale across all descendants cleanly. When Sync is OFF, isolate direct children.
                if (!rule.SyncChildren && nativeChildrenByIdx.TryGetValue(selfIdx, out var directChildren))
                {
                    var childTrans = -rule.LiveTranslation;
                    var childRot = -rule.LiveRotationDeg;
                    var childScale = new Vector3(
                        MathF.Abs(rule.LiveScale.X) > 0.01f ? 1f / rule.LiveScale.X : 1f,
                        MathF.Abs(rule.LiveScale.Y) > 0.01f ? 1f / rule.LiveScale.Y : 1f,
                        MathF.Abs(rule.LiveScale.Z) > 0.01f ? 1f / rule.LiveScale.Z : 1f);

                    foreach (var childIdx in directChildren)
                    {
                        var cName = childIdx < mainSkel->Bones.Length ? mainSkel->Bones[childIdx].Name.String : null;
                        if (!string.IsNullOrEmpty(cName) && activeRuleBones.Contains(cName))
                            continue;
                        ApplyDeltaToPoseBone(mainPose, childIdx, childTrans, childRot, childScale, 1.0f);
                    }
                }
            }
            else if (rule.SyncChildren)
            {
                foreach (var proxyName in rule.ProxyNativeBones)
                {
                    if (IsSafeAppendageProxy(rule.BoneName, proxyName, resolvedParent) &&
                        state.NativeIndexMap.TryGetValue(proxyName, out var proxyIdx))
                    {
                        ApplyDeltaToPoseBone(
                            mainPose,
                            proxyIdx,
                            rule.LiveTranslation,
                            rule.LiveRotationDeg,
                            rule.LiveScale,
                            Math.Clamp(rule.ProxyWeight, 0.05f, 1f));
                    }
                }
            }

            rule.IsAppliedInMemory = true;
            if (!nativeAlreadyExists)
            {
                var pIndex = state.NativeIndexMap.TryGetValue(resolvedParent, out var idx) ? (short)idx : (short)-1;
                state.InjectedBoneSnapshots.Add(new NativeBoneInfo(
                    rule.PartialSkeletonIndex,
                    virtualIdxBase++,
                    rule.BoneName,
                    pIndex,
                    resolvedParent,
                    totalTrans,
                    true));
            }
        }
    }

    /// <summary>
    /// Applies Customize+ bone transforms directly to any GameObject's CharacterBase Havok pose
    /// when Customize+ IPC declines non-ICharacter or untargetable models.
    /// </summary>
    public bool ApplyCustomizePlusTransformsToObject(
        IGameObject gameObject,
        IReadOnlyDictionary<string, CustomizePlusBoneTransform> boneTransforms)
    {
        if (gameObject.Address == nint.Zero || boneTransforms.Count == 0)
            return false;

        var csObj = (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)gameObject.Address;
        var drawObj = csObj->DrawObject;
        if (drawObj is null || drawObj->GetObjectType() != ObjectType.CharacterBase)
            return false;

        return ApplyCustomizePlusTransformsToCharacterBase((CharacterBase*)drawObj, boneTransforms);
    }

    public bool ApplyCustomizePlusTransformsToCharacterBase(
        CharacterBase* charaBase,
        IReadOnlyDictionary<string, CustomizePlusBoneTransform> boneTransforms)
    {
        if (charaBase is null || boneTransforms.Count == 0)
            return false;

        var skeleton = charaBase->Skeleton;
        if (skeleton is null || skeleton->PartialSkeletons is null || skeleton->PartialSkeletonCount <= 0)
            return false;

        lock (_poseWriteLock)
        {
            if (_lastWrittenPoseBones.Count > 4096)
                _lastWrittenPoseBones.Clear();

            var applied = false;
            for (var p = 0; p < skeleton->PartialSkeletonCount; p++)
            {
                var pose = skeleton->PartialSkeletons[p].GetHavokPose(0);
                if (pose is null || pose->Skeleton is null)
                    continue;

                var hkaSkel = pose->Skeleton;
                var boneCount = Math.Min(hkaSkel->Bones.Length, pose->LocalPose.Length);
                var partialModified = false;

                for (var i = 0; i < boneCount; i++)
                {
                    var boneName = hkaSkel->Bones[i].Name.String;
                    if (string.IsNullOrEmpty(boneName))
                        continue;
                    if (!boneTransforms.TryGetValue(boneName, out var tr))
                        continue;

                    if (ApplyNonCompoundingBoneTransform(pose, i, tr.Translation, tr.RotationDeg, tr.Scaling, out var boneModified))
                    {
                        applied = true;
                        if (boneModified)
                            partialModified = true;
                    }
                }

                if (partialModified)
                {
                    pose->LocalInSync = 1;
                    pose->ModelInSync = 0;
                }
            }

            return applied;
        }
    }

    public void ClearActorState(nint address) => _actorStates.Remove(address);

    public void ClearCustomizePlusPoseCache()
    {
        lock (_poseWriteLock)
            _lastWrittenPoseBones.Clear();
    }

    private bool ApplyNonCompoundingBoneTransform(
        hkaPose* pose,
        int boneIdx,
        Vector3 deltaTrans,
        Vector3 deltaRotDeg,
        Vector3 targetScale,
        out bool modified)
    {
        modified = false;
        if (boneIdx < 0 || boneIdx >= pose->LocalPose.Length)
            return false;

        var hasTrans = deltaTrans.LengthSquared() >= 0.000001f;
        var hasRot = deltaRotDeg.LengthSquared() >= 0.000001f;
        var hasScale = Vector3.DistanceSquared(targetScale, Vector3.One) >= 0.000001f;
        if (!hasTrans && !hasRot && !hasScale)
            return false;

        var local = pose->LocalPose[boneIdx];
        var curTrans = new Vector3(local.Translation.X, local.Translation.Y, local.Translation.Z);
        var curRot = new Quaternion(local.Rotation.X, local.Rotation.Y, local.Rotation.Z, local.Rotation.W);
        var curScale = new Vector3(local.Scale.X, local.Scale.Y, local.Scale.Z);

        var key = ((nint)pose, boneIdx);
        var deltaQuat = hasRot
            ? Quaternion.CreateFromYawPitchRoll(
                DegreesToRadians(deltaRotDeg.Y),
                DegreesToRadians(deltaRotDeg.X),
                DegreesToRadians(deltaRotDeg.Z))
            : Quaternion.Identity;

        if (_lastWrittenPoseBones.TryGetValue(key, out var prev))
        {
            var untouchedByHavok =
                Vector3.DistanceSquared(curTrans, prev.WrittenTrans) < 0.000001f &&
                Quaternion.Dot(curRot, prev.WrittenRot) > 0.99999f &&
                Vector3.DistanceSquared(curScale, prev.WrittenScale) < 0.000001f;

            if (untouchedByHavok)
            {
                var sameTarget =
                    Vector3.DistanceSquared(deltaTrans, prev.AppliedTrans) < 0.000001f &&
                    Quaternion.Dot(deltaQuat, prev.AppliedRot) > 0.99999f &&
                    Vector3.DistanceSquared(targetScale, prev.AppliedScale) < 0.000001f;

                if (sameTarget)
                    return true;

                // Undo previous bone delta before re-applying updated sliders
                curTrans -= prev.AppliedTrans;
                curRot = Quaternion.Normalize(curRot * Quaternion.Inverse(prev.AppliedRot));
                curScale = new Vector3(
                    MathF.Abs(prev.AppliedScale.X) > 0.0001f ? curScale.X / prev.AppliedScale.X : curScale.X,
                    MathF.Abs(prev.AppliedScale.Y) > 0.0001f ? curScale.Y / prev.AppliedScale.Y : curScale.Y,
                    MathF.Abs(prev.AppliedScale.Z) > 0.0001f ? curScale.Z / prev.AppliedScale.Z : curScale.Z);
            }
        }

        var finalTrans = curTrans + deltaTrans;
        var finalRot = hasRot ? Quaternion.Normalize(curRot * deltaQuat) : curRot;
        var finalScale = new Vector3(
            curScale.X * targetScale.X,
            curScale.Y * targetScale.Y,
            curScale.Z * targetScale.Z);

        local.Translation = new hkVector4f
        {
            X = finalTrans.X,
            Y = finalTrans.Y,
            Z = finalTrans.Z,
            W = local.Translation.W,
        };
        local.Rotation = new hkQuaternionf
        {
            X = finalRot.X,
            Y = finalRot.Y,
            Z = finalRot.Z,
            W = finalRot.W,
        };
        local.Scale = new hkVector4f
        {
            X = finalScale.X,
            Y = finalScale.Y,
            Z = finalScale.Z,
            W = local.Scale.W,
        };

        pose->LocalPose[boneIdx] = local;
        _lastWrittenPoseBones[key] = new LastWrittenBoneState
        {
            WrittenTrans = finalTrans,
            WrittenRot = finalRot,
            WrittenScale = finalScale,
            AppliedTrans = deltaTrans,
            AppliedRot = deltaQuat,
            AppliedScale = targetScale,
        };
        modified = true;
        return true;
    }

    private static string ResolveParentBoneName(
        BoneInjectionRule rule,
        Dictionary<string, int> nativeMap,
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
            var qDelta = Quaternion.CreateFromYawPitchRoll(
                DegreesToRadians(deltaRotDeg.Y * weight),
                DegreesToRadians(deltaRotDeg.X * weight),
                DegreesToRadians(deltaRotDeg.Z * weight));
            var qCombined = Quaternion.Normalize(qOrig * qDelta);
            local.Rotation = new hkQuaternionf
            {
                X = qCombined.X,
                Y = qCombined.Y,
                Z = qCombined.Z,
                W = qCombined.W,
            };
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
        lock (_poseWriteLock)
            _lastWrittenPoseBones.Clear();
        log.Debug("SkeletonService disposed.");
    }
}
