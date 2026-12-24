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

public readonly record struct CustomizePlusBoneConstraint(
    Vector3? MinTranslation = null,
    Vector3? MaxTranslation = null,
    Vector3? MinRotationDeg = null,
    Vector3? MaxRotationDeg = null,
    Vector3? MinScaling = null,
    Vector3? MaxScaling = null);

public readonly record struct CustomizePlusBoneTransform(
    Vector3 Translation,
    Vector3 RotationDeg,
    Vector3 Scaling,
    Vector3 ChildScaling,
    bool PropagateTranslation = false,
    bool PropagateRotation = false,
    bool PropagateScale = false,
    bool ChildScalingIndependent = false,
    bool RigFixEnabled = true,
    CustomizePlusBoneConstraint? Constraint = null);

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
        public Vector3 BaseTrans;
        public Quaternion BaseRot;
        public Vector3 BaseScale;
        public Vector3 WrittenTrans;
        public Quaternion WrittenRot;
        public Vector3 WrittenScale;
        public long LastSeenFrame;
    }

    private struct LastWrittenDrawScaleState
    {
        public Vector3 BaseScale;
        public Vector3 WrittenScale;
        public long LastSeenFrame;
    }

    private readonly Dictionary<nint, ActorVirtualState> _actorStates = [];
    private readonly object _poseWriteLock = new();
    private readonly Dictionary<(nint PosePtr, int BoneIdx), LastWrittenBoneState> _lastWrittenPoseBones = [];
    private readonly Dictionary<nint, LastWrittenDrawScaleState> _lastWrittenDrawObjScales = [];

    private Vector3[] _cpBaseTrans = [];
    private Quaternion[] _cpBaseRot = [];
    private Vector3[] _cpBaseScale = [];
    private Vector3[] _cpWorkTrans = [];
    private Quaternion[] _cpWorkRot = [];
    private Vector3[] _cpWorkScale = [];
    private bool[] _cpDirty = [];
    private bool[] _cpHasEdit = [];
    private CustomizePlusBoneTransform[] _cpEdits = [];
    private List<int>[] _cpChildLists = [];
    private readonly List<int> _cpTopoOrder = [];
    private readonly Queue<int> _cpBfsQueue = new();
    private readonly Stack<int> _cpPropStack = new();
    private long _poseFrameCounter;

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
    /// Applies Customize+ bone transforms post-FinishAnimation directly onto ModelPose (mirroring Customize+
    /// ArmatureManager / ModelBone / BoneTransform behavior identically) for untargetable/invalid actors.
    /// </summary>
    public bool ApplyCustomizePlusTransformsToObject(
        IGameObject gameObject,
        IReadOnlyDictionary<string, CustomizePlusBoneTransform> boneTransforms,
        bool applyBaseTransforms = true,
        bool applyForkExtensions = true)
    {
        if (gameObject.Address == nint.Zero || boneTransforms.Count == 0)
            return false;

        var csObj = (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)gameObject.Address;
        var drawObj = csObj->DrawObject;
        if (drawObj is null || drawObj->GetObjectType() != ObjectType.CharacterBase)
            return false;

        return ApplyCustomizePlusTransformsToCharacterBase(
            (CharacterBase*)drawObj,
            boneTransforms,
            applyBaseTransforms,
            applyForkExtensions);
    }

    public bool ApplyCustomizePlusTransformsToCharacterBase(
        CharacterBase* charaBase,
        IReadOnlyDictionary<string, CustomizePlusBoneTransform> boneTransforms,
        bool applyBaseTransforms = true,
        bool applyForkExtensions = true)
    {
        if (charaBase is null || boneTransforms.Count == 0)
            return false;

        var skeleton = charaBase->Skeleton;
        if (skeleton is null || skeleton->PartialSkeletons is null || skeleton->PartialSkeletonCount <= 0)
            return false;

        lock (_poseWriteLock)
        {
            _poseFrameCounter++;

            if (_lastWrittenPoseBones.Count > 8192)
            {
                var cutoff = _poseFrameCounter - 600;
                foreach (var k in _lastWrittenPoseBones.Where(kv => kv.Value.LastSeenFrame < cutoff).Select(kv => kv.Key).ToList())
                    _lastWrittenPoseBones.Remove(k);
            }
            if (_lastWrittenDrawObjScales.Count > 1024)
            {
                var cutoff = _poseFrameCounter - 600;
                foreach (var k in _lastWrittenDrawObjScales.Where(kv => kv.Value.LastSeenFrame < cutoff).Select(kv => kv.Key).ToList())
                    _lastWrittenDrawObjScales.Remove(k);
            }

            var applied = false;
            var rootScaleApplied = false;
            var partialCount = skeleton->PartialSkeletonCount;

            for (var p = 0; p < partialCount; p++)
            {
                var pose = skeleton->PartialSkeletons[p].GetHavokPose(0);
                if (pose is null || pose->Skeleton is null || pose->LocalPose.Length <= 0 || pose->ModelPose.Length <= 0)
                    continue;

                if (pose->ModelInSync == 0)
                    pose->SyncModelSpace();

                if (pose->ModelInSync == 0)
                    continue;

                var hkaSkel = pose->Skeleton;
                var boneCount = Math.Min(hkaSkel->Bones.Length, pose->ModelPose.Length);
                if (boneCount <= 0)
                    continue;

                EnsureCpScratchCapacity(boneCount);

                var anyMatch = false;
                var anyPropagation = false;
                for (var i = 0; i < boneCount; i++)
                {
                    _cpDirty[i] = false;
                    var boneName = hkaSkel->Bones[i].Name.String;
                    if (!string.IsNullOrEmpty(boneName) && boneTransforms.TryGetValue(boneName, out var tr))
                    {
                        _cpHasEdit[i] = true;
                        _cpEdits[i] = tr;
                        anyMatch = true;

                        if (applyForkExtensions &&
                            (tr.PropagateTranslation ||
                             tr.PropagateRotation ||
                             tr.PropagateScale ||
                             (tr.ChildScalingIndependent && Vector3.DistanceSquared(tr.ChildScaling, Vector3.One) >= 1e-6f)))
                        {
                            anyPropagation = true;
                        }
                    }
                    else
                    {
                        _cpHasEdit[i] = false;
                    }
                }

                // Customize+ MainRootBone: n_root (partial == 0 && bone == 0) drives DrawObject.Object.Scale
                if (p == 0 && _cpHasEdit[0] && applyBaseTransforms)
                {
                    var rootTr = _cpEdits[0];
                    var rootScale = SanitizeScale(rootTr.Scaling, !applyForkExtensions || rootTr.RigFixEnabled);
                    if (applyForkExtensions && rootTr.Constraint is { } rc)
                    {
                        if (rc.MinScaling is { } minS) rootScale = Vector3.Max(rootScale, minS);
                        if (rc.MaxScaling is { } maxS) rootScale = Vector3.Min(rootScale, maxS);
                        if (rootTr.RigFixEnabled) rootScale = ClampRigFixScale(rootScale);
                    }

                    if (Vector3.DistanceSquared(rootScale, Vector3.One) >= 1e-6f)
                    {
                        var cbPtr = (nint)charaBase;
                        var curDrawScale = new Vector3(
                            charaBase->DrawObject.Object.Scale.X,
                            charaBase->DrawObject.Object.Scale.Y,
                            charaBase->DrawObject.Object.Scale.Z);
                        if (!IsFinite(curDrawScale))
                            curDrawScale = Vector3.One;

                        var baseDrawScale = curDrawScale;
                        if (_lastWrittenDrawObjScales.TryGetValue(cbPtr, out var prevDraw) &&
                            Vector3.DistanceSquared(curDrawScale, prevDraw.WrittenScale) < 1e-5f)
                        {
                            baseDrawScale = prevDraw.BaseScale;
                        }

                        var targetDrawScale = baseDrawScale * rootScale;
                        if (applyForkExtensions && rootTr.RigFixEnabled)
                            targetDrawScale = ClampRigFixScale(targetDrawScale);

                        charaBase->DrawObject.Object.Scale.X = targetDrawScale.X;
                        charaBase->DrawObject.Object.Scale.Y = targetDrawScale.Y;
                        charaBase->DrawObject.Object.Scale.Z = targetDrawScale.Z;

                        _lastWrittenDrawObjScales[cbPtr] = new LastWrittenDrawScaleState
                        {
                            BaseScale = baseDrawScale,
                            WrittenScale = targetDrawScale,
                            LastSeenFrame = _poseFrameCounter,
                        };
                        rootScaleApplied = true;
                        applied = true;
                    }
                }

                if (!anyMatch)
                {
                    // Revert any stale ModelPose edits on this partial if user cleared all bone edits live
                    var posePtrStale = (nint)pose;
                    for (var i = 0; i < boneCount; i++)
                    {
                        if (_lastWrittenPoseBones.Remove((posePtrStale, i), out var stale))
                            RestoreModelPoseIfWritten(pose, i, stale);
                    }
                    continue;
                }

                // Build base & working ModelPose snapshots (restoring base on paused frames so edits never compound)
                var posePtr = (nint)pose;
                for (var i = 0; i < boneCount; i++)
                {
                    var mp = pose->ModelPose[i];
                    var curT = new Vector3(mp.Translation.X, mp.Translation.Y, mp.Translation.Z);
                    var curR = SafeNormalize(new Quaternion(mp.Rotation.X, mp.Rotation.Y, mp.Rotation.Z, mp.Rotation.W));
                    var curS = new Vector3(mp.Scale.X, mp.Scale.Y, mp.Scale.Z);

                    if (!IsFinite(curT)) curT = Vector3.Zero;
                    if (!IsFinite(curS)) curS = Vector3.One;

                    var baseT = curT;
                    var baseR = curR;
                    var baseS = curS;

                    if (_lastWrittenPoseBones.TryGetValue((posePtr, i), out var prev))
                    {
                        if (Vector3.DistanceSquared(curT, prev.WrittenTrans) < 1e-5f)
                            baseT = prev.BaseTrans;
                        if (MathF.Abs(Quaternion.Dot(curR, prev.WrittenRot)) > 0.99998f)
                            baseR = prev.BaseRot;
                        if (Vector3.DistanceSquared(curS, prev.WrittenScale) < 1e-5f)
                            baseS = prev.BaseScale;
                    }

                    _cpBaseTrans[i] = baseT;
                    _cpBaseRot[i] = baseR;
                    _cpBaseScale[i] = baseS;
                    _cpWorkTrans[i] = baseT;
                    _cpWorkRot[i] = baseR;
                    _cpWorkScale[i] = baseS;
                }

                // Traverse bones in strict parent-before-child topological order when propagation is used
                BuildTopologicalOrder(hkaSkel, boneCount, anyPropagation);

                for (var tIdx = 0; tIdx < _cpTopoOrder.Count; tIdx++)
                {
                    var i = _cpTopoOrder[tIdx];
                    if (!_cpHasEdit[i])
                        continue;

                    var tr = _cpEdits[i];
                    var isMainRoot = p == 0 && i == 0;
                    var rigFix = !applyForkExtensions || tr.RigFixEnabled;
                    var constraint = applyForkExtensions ? tr.Constraint : null;

                    var beforePos = _cpWorkTrans[i];
                    var beforeRot = _cpWorkRot[i];
                    var beforeScale = _cpWorkScale[i];

                    var afterPos = beforePos;
                    var afterRot = beforeRot;
                    var afterScale = beforeScale;

                    if (applyBaseTransforms)
                    {
                        // Customize+ BoneTransform.ModifyExistingTransform order:
                        // 1) Scale *= Scaling (skipped on MainRootBone ModelPose[0]; handled via DrawObject.Scale)
                        // 2) Rotation = Rotation * ToQuaternion(RotationDeg)  [(X,Y,Z) YawPitchRoll]
                        // 3) Translation += Vector3.Transform(TranslationOffset, NEW Rotation)
                        if (!isMainRoot && Vector3.DistanceSquared(tr.Scaling, Vector3.One) >= 1e-6f)
                        {
                            var safeScale = SanitizeScale(tr.Scaling, rigFix);
                            afterScale = new Vector3(
                                afterScale.X * safeScale.X,
                                afterScale.Y * safeScale.Y,
                                afterScale.Z * safeScale.Z);
                        }

                        if (IsFinite(tr.RotationDeg) && tr.RotationDeg.LengthSquared() >= 1e-6f)
                        {
                            var qDelta = CustomizePlusEulerToQuaternion(tr.RotationDeg);
                            afterRot = SafeNormalize(Quaternion.Multiply(afterRot, qDelta));
                        }

                        if (IsFinite(tr.Translation) && tr.Translation.LengthSquared() >= 1e-6f)
                        {
                            afterPos += Vector3.Transform(tr.Translation, afterRot);
                        }

                        if (constraint is { } c)
                        {
                            if (c.MinTranslation is { } minT)
                                afterPos = Vector3.Max(afterPos, beforePos + minT);
                            if (c.MaxTranslation is { } maxT)
                                afterPos = Vector3.Min(afterPos, beforePos + maxT);
                            if (!isMainRoot && c.MinScaling is { } minS)
                                afterScale = Vector3.Max(afterScale, minS);
                            if (!isMainRoot && c.MaxScaling is { } maxS)
                                afterScale = Vector3.Min(afterScale, maxS);
                        }

                        if (rigFix && !isMainRoot)
                            afterScale = ClampRigFixScale(afterScale);
                    }

                    var selfChanged =
                        Vector3.DistanceSquared(afterPos, beforePos) >= 1e-8f ||
                        MathF.Abs(Quaternion.Dot(afterRot, beforeRot)) < 0.999998f ||
                        Vector3.DistanceSquared(afterScale, beforeScale) >= 1e-8f;

                    if (selfChanged)
                    {
                        _cpWorkTrans[i] = afterPos;
                        _cpWorkRot[i] = afterRot;
                        _cpWorkScale[i] = afterScale;
                        _cpDirty[i] = true;
                        applied = true;
                    }

                    if (anyPropagation && applyForkExtensions)
                    {
                        var propTrans = tr.PropagateTranslation && Vector3.DistanceSquared(afterPos, beforePos) >= 1e-8f;
                        var propRot = tr.PropagateRotation && MathF.Abs(Quaternion.Dot(afterRot, beforeRot)) < 0.999998f;

                        Vector3 deltaScale;
                        bool propScale;
                        if (tr.ChildScalingIndependent)
                        {
                            deltaScale = SanitizeScale(tr.ChildScaling, rigFix);
                            propScale = Vector3.DistanceSquared(deltaScale, Vector3.One) >= 1e-6f;
                        }
                        else if (tr.PropagateScale && !isMainRoot)
                        {
                            deltaScale = new Vector3(
                                MathF.Abs(beforeScale.X) > 1e-4f ? afterScale.X / beforeScale.X : 1f,
                                MathF.Abs(beforeScale.Y) > 1e-4f ? afterScale.Y / beforeScale.Y : 1f,
                                MathF.Abs(beforeScale.Z) > 1e-4f ? afterScale.Z / beforeScale.Z : 1f);
                            if (rigFix) deltaScale = ClampRigFixScale(deltaScale);
                            propScale = Vector3.DistanceSquared(deltaScale, Vector3.One) >= 1e-6f;
                        }
                        else
                        {
                            deltaScale = Vector3.One;
                            propScale = false;
                        }

                        if (propTrans || propRot || propScale)
                        {
                            PropagateSubtreeModelPose(
                                i,
                                boneCount,
                                beforePos,
                                beforeRot,
                                afterPos,
                                afterRot,
                                deltaScale,
                                propTrans,
                                propRot,
                                propScale,
                                rigFix);
                            applied = true;
                        }
                    }
                }

                // Write dirty bones into ModelPose and clean up any previously written bones that are no longer edited
                for (var i = 0; i < boneCount; i++)
                {
                    if (_cpDirty[i])
                    {
                        var mp = pose->ModelPose[i];
                        var wt = _cpWorkTrans[i];
                        var wr = _cpWorkRot[i];
                        var ws = _cpWorkScale[i];

                        mp.Translation = new hkVector4f { X = wt.X, Y = wt.Y, Z = wt.Z, W = mp.Translation.W };
                        mp.Rotation = new hkQuaternionf { X = wr.X, Y = wr.Y, Z = wr.Z, W = wr.W };
                        mp.Scale = new hkVector4f { X = ws.X, Y = ws.Y, Z = ws.Z, W = mp.Scale.W };
                        pose->ModelPose[i] = mp;

                        _lastWrittenPoseBones[(posePtr, i)] = new LastWrittenBoneState
                        {
                            BaseTrans = _cpBaseTrans[i],
                            BaseRot = _cpBaseRot[i],
                            BaseScale = _cpBaseScale[i],
                            WrittenTrans = wt,
                            WrittenRot = wr,
                            WrittenScale = ws,
                            LastSeenFrame = _poseFrameCounter,
                        };
                    }
                    else if (_lastWrittenPoseBones.Remove((posePtr, i), out var prevUnedited))
                    {
                        RestoreModelPoseIfWritten(pose, i, prevUnedited);
                    }
                }
            }

            if (!rootScaleApplied && _lastWrittenDrawObjScales.Remove((nint)charaBase, out var oldDraw))
                RestoreDrawObjectScaleIfWritten(charaBase, oldDraw);

            return applied;
        }
    }

    public void RevertCustomizePlusPoseOnCharacterBase(CharacterBase* charaBase)
    {
        if (charaBase is null)
            return;

        lock (_poseWriteLock)
        {
            if (_lastWrittenDrawObjScales.Remove((nint)charaBase, out var prevDraw))
                RestoreDrawObjectScaleIfWritten(charaBase, prevDraw);

            var skeleton = charaBase->Skeleton;
            if (skeleton is null || skeleton->PartialSkeletons is null || skeleton->PartialSkeletonCount <= 0)
                return;

            for (var p = 0; p < skeleton->PartialSkeletonCount; p++)
            {
                var pose = skeleton->PartialSkeletons[p].GetHavokPose(0);
                if (pose is null || pose->Skeleton is null)
                    continue;

                var posePtr = (nint)pose;
                var boneCount = Math.Min(pose->Skeleton->Bones.Length, pose->ModelPose.Length);
                for (var i = 0; i < boneCount; i++)
                {
                    if (_lastWrittenPoseBones.Remove((posePtr, i), out var prev))
                        RestoreModelPoseIfWritten(pose, i, prev);
                }
            }
        }
    }

    public void ClearActorState(nint address) => _actorStates.Remove(address);

    public void ForgetDrawObject(CharacterBase* charaBase)
    {
        if (charaBase is null)
            return;

        lock (_poseWriteLock)
        {
            _lastWrittenDrawObjScales.Remove((nint)charaBase);
            var skeleton = charaBase->Skeleton;
            if (skeleton is null || skeleton->PartialSkeletons is null || skeleton->PartialSkeletonCount <= 0)
                return;

            for (var p = 0; p < skeleton->PartialSkeletonCount; p++)
            {
                var pose = skeleton->PartialSkeletons[p].GetHavokPose(0);
                if (pose is null || pose->Skeleton is null)
                    continue;
                var posePtr = (nint)pose;
                var boneCount = Math.Min(pose->Skeleton->Bones.Length, pose->ModelPose.Length);
                for (var i = 0; i < boneCount; i++)
                    _lastWrittenPoseBones.Remove((posePtr, i));
            }
        }
    }

    public void ClearCustomizePlusPoseCache()
    {
        lock (_poseWriteLock)
        {
            _lastWrittenPoseBones.Clear();
            _lastWrittenDrawObjScales.Clear();
        }
    }

    private void EnsureCpScratchCapacity(int boneCount)
    {
        if (_cpBaseTrans.Length >= boneCount)
            return;

        var newLen = Math.Max(boneCount, 128);
        _cpBaseTrans = new Vector3[newLen];
        _cpBaseRot = new Quaternion[newLen];
        _cpBaseScale = new Vector3[newLen];
        _cpWorkTrans = new Vector3[newLen];
        _cpWorkRot = new Quaternion[newLen];
        _cpWorkScale = new Vector3[newLen];
        _cpDirty = new bool[newLen];
        _cpHasEdit = new bool[newLen];
        _cpEdits = new CustomizePlusBoneTransform[newLen];

        var oldListsLen = _cpChildLists.Length;
        Array.Resize(ref _cpChildLists, newLen);
        for (var i = oldListsLen; i < newLen; i++)
            _cpChildLists[i] = [];
    }

    private void BuildTopologicalOrder(hkaSkeleton* skel, int boneCount, bool buildChildren)
    {
        _cpTopoOrder.Clear();
        if (!buildChildren)
        {
            for (var i = 0; i < boneCount; i++)
                _cpTopoOrder.Add(i);
            return;
        }

        for (var i = 0; i < boneCount; i++)
            _cpChildLists[i].Clear();

        _cpBfsQueue.Clear();
        var parentLen = skel->ParentIndices.Length;
        for (var i = 0; i < boneCount; i++)
        {
            var p = i < parentLen ? skel->ParentIndices[i] : (short)-1;
            if (p >= 0 && p < boneCount && p != i)
                _cpChildLists[p].Add(i);
            else
                _cpBfsQueue.Enqueue(i);
        }

        while (_cpBfsQueue.Count > 0)
        {
            var cur = _cpBfsQueue.Dequeue();
            _cpTopoOrder.Add(cur);
            var children = _cpChildLists[cur];
            for (var c = 0; c < children.Count; c++)
                _cpBfsQueue.Enqueue(children[c]);
        }

        // Guard against malformed cycles in custom skeletons
        if (_cpTopoOrder.Count < boneCount)
        {
            for (var i = 0; i < boneCount; i++)
            {
                if (!_cpTopoOrder.Contains(i))
                    _cpTopoOrder.Add(i);
            }
        }
    }

    private void PropagateSubtreeModelPose(
        int rootBoneIdx,
        int boneCount,
        Vector3 initialPos,
        Quaternion initialRot,
        Vector3 finalPos,
        Quaternion finalRot,
        Vector3 deltaScale,
        bool propTrans,
        bool propRot,
        bool propScale,
        bool rigFix)
    {
        var deltaPos = finalPos - initialPos;
        var deltaRot = propRot ? SafeNormalize(finalRot * Quaternion.Inverse(initialRot)) : Quaternion.Identity;
        var targetFrameRot = propRot ? finalRot : initialRot;
        var pivotPos = propTrans ? finalPos : initialPos;

        Matrix4x4 scaleSpaceMatrix = default;
        if (propScale)
        {
            scaleSpaceMatrix =
                Matrix4x4.CreateFromQuaternion(Quaternion.Inverse(initialRot)) *
                Matrix4x4.CreateScale(deltaScale) *
                Matrix4x4.CreateFromQuaternion(targetFrameRot);
        }

        _cpPropStack.Clear();
        var rootChildren = _cpChildLists[rootBoneIdx];
        for (var i = 0; i < rootChildren.Count; i++)
            _cpPropStack.Push(rootChildren[i]);

        while (_cpPropStack.Count > 0)
        {
            var c = _cpPropStack.Pop();
            if (c < 0 || c >= boneCount)
                continue;

            var childPos = _cpWorkTrans[c];
            var childRot = _cpWorkRot[c];
            var childScale = _cpWorkScale[c];

            var offset = childPos - initialPos;
            if (propScale)
            {
                childPos = pivotPos + Vector3.Transform(offset, scaleSpaceMatrix);
                var childMat = Matrix4x4.CreateScale(childScale) * Matrix4x4.CreateFromQuaternion(childRot) * scaleSpaceMatrix;
                if (Matrix4x4.Decompose(childMat, out var decScale, out var decRot, out _) &&
                    IsFinite(decScale) &&
                    decScale.X > 1e-4f && decScale.Y > 1e-4f && decScale.Z > 1e-4f)
                {
                    childScale = rigFix ? ClampRigFixScale(decScale) : decScale;
                    if (propRot)
                        childRot = SafeNormalize(decRot);
                }
                else
                {
                    childScale = new Vector3(
                        childScale.X * deltaScale.X,
                        childScale.Y * deltaScale.Y,
                        childScale.Z * deltaScale.Z);
                    if (rigFix)
                        childScale = ClampRigFixScale(childScale);
                    if (propRot)
                        childRot = SafeNormalize(deltaRot * childRot);
                }
            }
            else if (propRot)
            {
                childPos = pivotPos + Vector3.Transform(offset, deltaRot);
                childRot = SafeNormalize(deltaRot * childRot);
            }
            else if (propTrans)
            {
                childPos += deltaPos;
            }

            _cpWorkTrans[c] = childPos;
            _cpWorkRot[c] = childRot;
            _cpWorkScale[c] = childScale;
            _cpDirty[c] = true;

            var grandChildren = _cpChildLists[c];
            for (var g = 0; g < grandChildren.Count; g++)
                _cpPropStack.Push(grandChildren[g]);
        }
    }

    private static void RestoreModelPoseIfWritten(hkaPose* pose, int boneIdx, in LastWrittenBoneState prev)
    {
        var mp = pose->ModelPose[boneIdx];
        var curT = new Vector3(mp.Translation.X, mp.Translation.Y, mp.Translation.Z);
        var curR = SafeNormalize(new Quaternion(mp.Rotation.X, mp.Rotation.Y, mp.Rotation.Z, mp.Rotation.W));
        var curS = new Vector3(mp.Scale.X, mp.Scale.Y, mp.Scale.Z);
        var changed = false;

        if (Vector3.DistanceSquared(curT, prev.WrittenTrans) < 1e-5f)
        {
            mp.Translation = new hkVector4f { X = prev.BaseTrans.X, Y = prev.BaseTrans.Y, Z = prev.BaseTrans.Z, W = mp.Translation.W };
            changed = true;
        }
        if (MathF.Abs(Quaternion.Dot(curR, prev.WrittenRot)) > 0.99998f)
        {
            mp.Rotation = new hkQuaternionf { X = prev.BaseRot.X, Y = prev.BaseRot.Y, Z = prev.BaseRot.Z, W = prev.BaseRot.W };
            changed = true;
        }
        if (Vector3.DistanceSquared(curS, prev.WrittenScale) < 1e-5f)
        {
            mp.Scale = new hkVector4f { X = prev.BaseScale.X, Y = prev.BaseScale.Y, Z = prev.BaseScale.Z, W = mp.Scale.W };
            changed = true;
        }

        if (changed)
            pose->ModelPose[boneIdx] = mp;
    }

    private static void RestoreDrawObjectScaleIfWritten(CharacterBase* charaBase, in LastWrittenDrawScaleState prev)
    {
        var cur = new Vector3(
            charaBase->DrawObject.Object.Scale.X,
            charaBase->DrawObject.Object.Scale.Y,
            charaBase->DrawObject.Object.Scale.Z);
        if (Vector3.DistanceSquared(cur, prev.WrittenScale) < 1e-5f)
        {
            charaBase->DrawObject.Object.Scale.X = prev.BaseScale.X;
            charaBase->DrawObject.Object.Scale.Y = prev.BaseScale.Y;
            charaBase->DrawObject.Object.Scale.Z = prev.BaseScale.Z;
        }
    }

    private static Quaternion CustomizePlusEulerToQuaternion(Vector3 rotDeg) =>
        Quaternion.CreateFromYawPitchRoll(
            DegreesToRadians(rotDeg.X),
            DegreesToRadians(rotDeg.Y),
            DegreesToRadians(rotDeg.Z));

    private static Vector3 SanitizeScale(Vector3 s, bool rigFixEnabled)
    {
        if (!IsFinite(s))
            return Vector3.One;
        return rigFixEnabled ? ClampRigFixScale(s) : s;
    }

    private static Vector3 ClampRigFixScale(Vector3 s) =>
        new(
            Math.Clamp(s.X, 0.01f, 12.0f),
            Math.Clamp(s.Y, 0.01f, 12.0f),
            Math.Clamp(s.Z, 0.01f, 12.0f));

    private static bool IsFinite(Vector3 v) =>
        float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    private static Quaternion SafeNormalize(Quaternion q)
    {
        if (!float.IsFinite(q.X) || !float.IsFinite(q.Y) || !float.IsFinite(q.Z) || !float.IsFinite(q.W))
            return Quaternion.Identity;
        var lenSq = q.LengthSquared();
        return lenSq > 1e-6f ? Quaternion.Normalize(q) : Quaternion.Identity;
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
        {
            _lastWrittenPoseBones.Clear();
            _lastWrittenDrawObjScales.Clear();
        }
        log.Debug("SkeletonService disposed.");
    }
}
