using System.Numerics;
using System.Runtime.InteropServices;
using BoneForge.Models;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.Havok.Animation.Rig;
using FFXIVClientStructs.Havok.Common.Base.Math.Matrix;
using FFXIVClientStructs.Havok.Common.Base.Math.QsTransform;
using FFXIVClientStructs.Havok.Common.Base.Math.Quaternion;
using FFXIVClientStructs.Havok.Common.Base.Math.Vector;

namespace BoneForge.Runtime;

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

    private struct LastWrittenDrawScaleState
    {
        public Vector3 BaseScale;
        public Vector3 WrittenScale;
        public long LastSeenFrame;
    }

    private struct LastWrittenDrawPositionState
    {
        public Vector3 BasePos;
        public Vector3 WrittenPos;
        public long LastSeenFrame;
    }

    private struct PendingPoseRestore
    {
        public nint CharaBasePtr;
        public int PartialIdx;
        public nint PosePtr;
        public int BoneIdx;
        public hkQsTransformf OriginalTransform;
    }

    private struct PendingPositionRestore
    {
        public nint CharaBasePtr;
        public Vector3 OriginalPosition;
    }

    private struct PendingScaleRestore
    {
        public nint CharaBasePtr;
        public Vector3 OriginalScale;
    }

    private readonly Dictionary<nint, ActorVirtualState> _actorStates = [];
    private readonly object _poseWriteLock = new();
    private readonly Dictionary<nint, LastWrittenDrawScaleState> _lastWrittenDrawObjScales = [];
    private readonly Dictionary<nint, LastWrittenDrawPositionState> _lastWrittenDrawObjPositions = [];
    private readonly Dictionary<nint, Vector3> _preYieldEditorBaseScales = [];
    private readonly HashSet<nint> _scaledCharaBasesThisFrame = [];
    private readonly List<PendingPoseRestore> _pendingPoseRestores = [];
    private readonly List<PendingPositionRestore> _pendingPositionRestores = [];
    private readonly List<PendingScaleRestore> _pendingScaleRestores = [];

    private bool[] _cpHasEdit = [];
    private bool[] _cpSavedOrig = [];
    private CustomizePlusBoneTransform[] _cpEdits = [];
    private List<int>[] _cpChildLists = [];
    private readonly List<int> _cpTopoOrder = [];
    private readonly Queue<int> _cpBfsQueue = new();
    private readonly Queue<int> _cpPropQueue = new();
    private Matrix4x4* _alignedMatrix = (Matrix4x4*)NativeMemory.AlignedAlloc((nuint)sizeof(Matrix4x4), 16);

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
        if (skeleton is null || skeleton->PartialSkeletons is null || skeleton->PartialSkeletonCount <= 0)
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
    /// Applies Customize+ saved template transforms directly onto CharacterBase (mirroring Customize+
    /// ArmatureManager / ModelBone / BoneTransform / InteropAlloc 1:1).
    /// </summary>
    public bool ApplyCustomizePlusTransformsToObject(
        IGameObject gameObject,
        IReadOnlyDictionary<string, CustomizePlusBoneTransform> boneTransforms,
        bool recordForPostRenderRestore = false)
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
            recordForPostRenderRestore);
    }

    public void BeginDirectFallbackRenderFrame(HashSet<nint>? liveDrawObjs = null)
    {
        lock (_poseWriteLock)
        {
            _scaledCharaBasesThisFrame.Clear();
        }
        RestorePendingDirectFallbackPoses(liveDrawObjs);
    }

    public void RestoreAllDirectFallbackScales(HashSet<nint>? liveDrawObjs = null)
    {
        lock (_poseWriteLock)
        {
            _scaledCharaBasesThisFrame.Clear();
            foreach (var kv in _lastWrittenDrawObjScales)
            {
                if (kv.Key == nint.Zero)
                    continue;
                if (liveDrawObjs is null || liveDrawObjs.Contains(kv.Key))
                    RestoreDrawObjectScaleIfWritten((CharacterBase*)kv.Key, kv.Value);
            }
            _lastWrittenDrawObjScales.Clear();
        }
    }

    public void RestorePendingDirectFallbackPoses(HashSet<nint>? liveDrawObjs = null)
    {
        lock (_poseWriteLock)
        {
            for (var i = _pendingPoseRestores.Count - 1; i >= 0; i--)
            {
                var entry = _pendingPoseRestores[i];
                if (entry.CharaBasePtr == nint.Zero || entry.PosePtr == nint.Zero)
                    continue;
                if (liveDrawObjs is not null && !liveDrawObjs.Contains(entry.CharaBasePtr))
                    continue;

                var cb = (CharacterBase*)entry.CharaBasePtr;
                var skel = cb->Skeleton;
                if (skel is null || skel->PartialSkeletons is null || entry.PartialIdx < 0 || entry.PartialIdx >= skel->PartialSkeletonCount)
                    continue;

                var livePose = skel->PartialSkeletons[entry.PartialIdx].GetHavokPose(0);
                if (livePose is null || (nint)livePose != entry.PosePtr)
                    continue;

                if (entry.BoneIdx >= 0 && entry.BoneIdx < livePose->ModelPose.Length)
                    livePose->ModelPose[entry.BoneIdx] = entry.OriginalTransform;
            }
            _pendingPoseRestores.Clear();

            for (var i = _pendingPositionRestores.Count - 1; i >= 0; i--)
            {
                var entry = _pendingPositionRestores[i];
                if (entry.CharaBasePtr == nint.Zero)
                    continue;
                if (liveDrawObjs is not null && !liveDrawObjs.Contains(entry.CharaBasePtr))
                    continue;
                var cb = (CharacterBase*)entry.CharaBasePtr;
                cb->DrawObject.Object.Position.X = entry.OriginalPosition.X;
                cb->DrawObject.Object.Position.Y = entry.OriginalPosition.Y;
                cb->DrawObject.Object.Position.Z = entry.OriginalPosition.Z;
            }
            _pendingPositionRestores.Clear();

            for (var i = _pendingScaleRestores.Count - 1; i >= 0; i--)
            {
                var entry = _pendingScaleRestores[i];
                if (entry.CharaBasePtr == nint.Zero)
                    continue;
                if (liveDrawObjs is not null && !liveDrawObjs.Contains(entry.CharaBasePtr))
                    continue;
                var cb = (CharacterBase*)entry.CharaBasePtr;
                cb->DrawObject.Object.Scale.X = entry.OriginalScale.X;
                cb->DrawObject.Object.Scale.Y = entry.OriginalScale.Y;
                cb->DrawObject.Object.Scale.Z = entry.OriginalScale.Z;
            }
            _pendingScaleRestores.Clear();
        }
    }

    public void RecordBaseScaleForEditorYield(CharacterBase* charaBase)
    {
        if (charaBase is null)
            return;

        lock (_poseWriteLock)
        {
            var cbPtr = (nint)charaBase;
            if (_lastWrittenDrawObjScales.TryGetValue(cbPtr, out var prev))
            {
                _preYieldEditorBaseScales[cbPtr] = prev.BaseScale;
                return;
            }

            if (!_preYieldEditorBaseScales.ContainsKey(cbPtr))
            {
                _preYieldEditorBaseScales[cbPtr] = new Vector3(
                    SanitizeScaleComponent(charaBase->DrawObject.Object.Scale.X),
                    SanitizeScaleComponent(charaBase->DrawObject.Object.Scale.Y),
                    SanitizeScaleComponent(charaBase->DrawObject.Object.Scale.Z));
            }
        }
    }

    public void RestoreBaseScaleAfterEditorExit(CharacterBase* charaBase)
    {
        if (charaBase is null)
            return;

        lock (_poseWriteLock)
        {
            var cbPtr = (nint)charaBase;
            _lastWrittenDrawObjScales.Remove(cbPtr);
            if (_preYieldEditorBaseScales.Remove(cbPtr, out var baseScale))
            {
                charaBase->DrawObject.Object.Scale.X = baseScale.X;
                charaBase->DrawObject.Object.Scale.Y = baseScale.Y;
                charaBase->DrawObject.Object.Scale.Z = baseScale.Z;
            }
        }
    }

    public bool ApplyCustomizePlusTransformsToCharacterBase(
        CharacterBase* charaBase,
        IReadOnlyDictionary<string, CustomizePlusBoneTransform> boneTransforms,
        bool recordForPostRenderRestore = false)
    {
        if (charaBase is null || boneTransforms.Count == 0)
            return false;

        var skeleton = charaBase->Skeleton;
        if (skeleton is null || skeleton->PartialSkeletons is null || skeleton->PartialSkeletonCount <= 0)
            return false;

        lock (_poseWriteLock)
        {
            _poseFrameCounter++;

            if (_lastWrittenDrawObjScales.Count > 1024)
            {
                var cutoff = _poseFrameCounter - 600;
                foreach (var k in _lastWrittenDrawObjScales.Where(kv => kv.Value.LastSeenFrame < cutoff).Select(kv => kv.Key).ToList())
                    _lastWrittenDrawObjScales.Remove(k);
            }

            if (!recordForPostRenderRestore)
            {
                if (_lastWrittenDrawObjPositions.Count > 1024)
                {
                    var cutoff = _poseFrameCounter - 600;
                    foreach (var k in _lastWrittenDrawObjPositions.Where(kv => kv.Value.LastSeenFrame < cutoff).Select(kv => kv.Key).ToList())
                        _lastWrittenDrawObjPositions.Remove(k);
                }
            }

            var applied = false;
            var rootScaleApplied = false;
            var rootPosApplied = false;
            var hasRootEdit = false;
            CustomizePlusBoneTransform pendingRootTr = default;
            var cbPtr = (nint)charaBase;
            var partialCount = skeleton->PartialSkeletonCount;

            // Step 1: Apply all non-root bone transforms from the merged priority bone map first.
            for (var p = 0; p < partialCount; p++)
            {
                var partial = &skeleton->PartialSkeletons[p];
                var pose = partial->GetHavokPose(0);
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
                    _cpSavedOrig[i] = false;
                    var boneName = hkaSkel->Bones[i].Name.String;
                    if (!string.IsNullOrEmpty(boneName) && boneTransforms.TryGetValue(boneName, out var tr))
                    {
                        _cpHasEdit[i] = true;
                        _cpEdits[i] = tr;
                        anyMatch = true;

                        if (p == 0 && i == 0)
                        {
                            hasRootEdit = true;
                            pendingRootTr = SanitizeBoneTransform(tr);
                        }
                        else if (tr.PropagateTranslation || tr.PropagateRotation || tr.PropagateScale)
                        {
                            anyPropagation = true;
                        }
                    }
                    else
                    {
                        _cpHasEdit[i] = false;
                    }
                }

                if (!anyMatch)
                    continue;

                BuildExecutionOrder(hkaSkel, boneCount, anyPropagation);

                for (var tIdx = 0; tIdx < _cpTopoOrder.Count; tIdx++)
                {
                    var i = _cpTopoOrder[tIdx];

                    if ((p == 0 && i == 0) || !_cpHasEdit[i])
                        continue;

                    var tr = SanitizeBoneTransform(_cpEdits[i]);
                    if (!IsCustomizePlusTransformEdited(tr))
                        continue;

                    SaveOriginalBoneIfNeeded(cbPtr, p, pose, i, recordForPostRenderRestore);

                    var trPtr = &pose->ModelPose.Data[i];
                    var initialPos = new Vector3(trPtr->Translation.X, trPtr->Translation.Y, trPtr->Translation.Z);
                    var initialRot = new Quaternion(trPtr->Rotation.X, trPtr->Rotation.Y, trPtr->Rotation.Z, trPtr->Rotation.W);
                    var initialScale = new Vector3(trPtr->Scale.X, trPtr->Scale.Y, trPtr->Scale.Z);

                    if (!IsFinite(initialPos) || !IsFinite(initialScale))
                        continue;

                    if (tr.Scaling != Vector3.One)
                    {
                        trPtr->Scale.X *= tr.Scaling.X;
                        trPtr->Scale.Y *= tr.Scaling.Y;
                        trPtr->Scale.Z *= tr.Scaling.Z;
                    }

                    if (tr.RotationDeg != Vector3.Zero)
                    {
                        var qDelta = CustomizePlusEulerToQuaternion(tr.RotationDeg);
                        var newRot = Quaternion.Multiply(initialRot, qDelta);
                        if (!float.IsFinite(newRot.X) || !float.IsFinite(newRot.Y) || !float.IsFinite(newRot.Z) || !float.IsFinite(newRot.W))
                            newRot = initialRot;
                        trPtr->Rotation = new hkQuaternionf { X = newRot.X, Y = newRot.Y, Z = newRot.Z, W = newRot.W };
                    }

                    if (tr.Translation != Vector3.Zero)
                    {
                        var curRot = new Quaternion(trPtr->Rotation.X, trPtr->Rotation.Y, trPtr->Rotation.Z, trPtr->Rotation.W);
                        var adjTrans = Vector4.Transform(tr.Translation, curRot);
                        trPtr->Translation.X += adjTrans.X;
                        trPtr->Translation.Y += adjTrans.Y;
                        trPtr->Translation.Z += adjTrans.Z;
                    }

                    applied = true;

                    if (anyPropagation && (tr.PropagateTranslation || tr.PropagateRotation || tr.PropagateScale))
                    {
                        var sourcePos = new Vector3(trPtr->Translation.X, trPtr->Translation.Y, trPtr->Translation.Z);
                        var afterRot = SafeNormalize(new Quaternion(trPtr->Rotation.X, trPtr->Rotation.Y, trPtr->Rotation.Z, trPtr->Rotation.W));
                        var afterScale = new Vector3(trPtr->Scale.X, trPtr->Scale.Y, trPtr->Scale.Z);

                        var childScaleToUse = tr.ChildScalingIndependent
                            ? new Vector3(
                                initialScale.X * tr.ChildScaling.X,
                                initialScale.Y * tr.ChildScaling.Y,
                                initialScale.Z * tr.ChildScaling.Z)
                            : afterScale;

                        var propRot = tr.PropagateRotation && tr.RotationDeg != Vector3.Zero;
                        var propScale = tr.PropagateScale &&
                            (tr.Scaling != Vector3.One || (tr.ChildScalingIndependent && tr.ChildScaling != Vector3.One));

                        var safeInitRot = SafeNormalize(initialRot);
                        var deltaPos = sourcePos - initialPos;
                        var deltaRot = propRot
                            ? SafeNormalize(afterRot * Quaternion.Inverse(safeInitRot))
                            : Quaternion.Identity;
                        var deltaScale = propScale
                            ? new Vector3(
                                MathF.Abs(initialScale.X) > 1e-6f ? childScaleToUse.X / initialScale.X : 1f,
                                MathF.Abs(initialScale.Y) > 1e-6f ? childScaleToUse.Y / initialScale.Y : 1f,
                                MathF.Abs(initialScale.Z) > 1e-6f ? childScaleToUse.Z / initialScale.Z : 1f)
                            : Vector3.One;

                        PropagateSubtreeModelPose(
                            cbPtr,
                            p,
                            pose,
                            i,
                            boneCount,
                            sourcePos,
                            deltaPos,
                            deltaRot,
                            deltaScale,
                            propRot,
                            propScale,
                            recordForPostRenderRestore);
                    }
                }
            }

            // Step 2: Apply final root transform & Penumbra racial (.cmp RSP) DrawObject scaling AT THE VERY LAST.
            if (hasRootEdit)
            {
                var rootScale = pendingRootTr.Scaling;
                var rootTrans = pendingRootTr.Translation;

                if (rootTrans != Vector3.Zero)
                {
                    var curDrawPos = new Vector3(
                        charaBase->DrawObject.Object.Position.X,
                        charaBase->DrawObject.Object.Position.Y,
                        charaBase->DrawObject.Object.Position.Z);
                    if (IsFinite(curDrawPos))
                    {
                        var baseDrawPos = curDrawPos;
                        if (!recordForPostRenderRestore &&
                            _lastWrittenDrawObjPositions.TryGetValue(cbPtr, out var prevPos) &&
                            Vector3.DistanceSquared(curDrawPos, prevPos.WrittenPos) < 1e-5f)
                        {
                            baseDrawPos = prevPos.BasePos;
                        }

                        var targetDrawPos = baseDrawPos + rootTrans;
                        if (recordForPostRenderRestore)
                        {
                            _pendingPositionRestores.Add(new PendingPositionRestore
                            {
                                CharaBasePtr = cbPtr,
                                OriginalPosition = baseDrawPos,
                            });
                        }
                        else
                        {
                            _lastWrittenDrawObjPositions[cbPtr] = new LastWrittenDrawPositionState
                            {
                                BasePos = baseDrawPos,
                                WrittenPos = targetDrawPos,
                                LastSeenFrame = _poseFrameCounter,
                            };
                        }

                        charaBase->DrawObject.Object.Position.X = targetDrawPos.X;
                        charaBase->DrawObject.Object.Position.Y = targetDrawPos.Y;
                        charaBase->DrawObject.Object.Position.Z = targetDrawPos.Z;

                        rootPosApplied = true;
                        applied = true;
                    }
                }

                if (IsModifiedScale(rootScale))
                {
                    var sanitizedCurScale = new Vector3(
                        SanitizeScaleComponent(charaBase->DrawObject.Object.Scale.X),
                        SanitizeScaleComponent(charaBase->DrawObject.Object.Scale.Y),
                        SanitizeScaleComponent(charaBase->DrawObject.Object.Scale.Z));

                    // Penumbra (.cmp RSP) / game racial scaling lives in DrawObject.Object.Scale;
                    // layer it at the very end on top of the winning n_root scale and restore cleanly after render.
                    var baseDrawScale = _lastWrittenDrawObjScales.TryGetValue(cbPtr, out var prevDraw) &&
                                        Vector3.DistanceSquared(sanitizedCurScale, prevDraw.WrittenScale) < 1e-5f
                        ? prevDraw.BaseScale
                        : sanitizedCurScale;

                    var targetDrawScale = ClampVector(rootScale * baseDrawScale);

                    if (recordForPostRenderRestore)
                    {
                        _pendingScaleRestores.Add(new PendingScaleRestore
                        {
                            CharaBasePtr = cbPtr,
                            OriginalScale = baseDrawScale,
                        });
                    }

                    _lastWrittenDrawObjScales[cbPtr] = new LastWrittenDrawScaleState
                    {
                        BaseScale = baseDrawScale,
                        WrittenScale = targetDrawScale,
                        LastSeenFrame = _poseFrameCounter,
                    };
                    _scaledCharaBasesThisFrame.Add(cbPtr);

                    charaBase->DrawObject.Object.Scale.X = targetDrawScale.X;
                    charaBase->DrawObject.Object.Scale.Y = targetDrawScale.Y;
                    charaBase->DrawObject.Object.Scale.Z = targetDrawScale.Z;

                    rootScaleApplied = true;
                    applied = true;
                }
            }

            if (!rootScaleApplied && _lastWrittenDrawObjScales.Remove(cbPtr, out var oldDraw))
                RestoreDrawObjectScaleIfWritten(charaBase, oldDraw);

            if (!recordForPostRenderRestore && !rootPosApplied && _lastWrittenDrawObjPositions.Remove(cbPtr, out var oldPos))
                RestoreDrawObjectPositionIfWritten(charaBase, oldPos);

            return applied;
        }
    }

    public void CompensateMountRiderScale(CharacterBase* mountCharaBase, IReadOnlyDictionary<string, CustomizePlusBoneTransform> mountBones)
    {
        if (mountCharaBase is null ||
            !mountBones.TryGetValue("n_root", out var rootRaw))
        {
            return;
        }

        var rootTr = SanitizeBoneTransform(rootRaw);
        if (!IsModifiedScale(rootTr.Scaling))
            return;

        var child = mountCharaBase->DrawObject.Object.ChildObject;
        if (child is null || child->GetObjectType() != ObjectType.CharacterBase)
            return;

        var childPtr = (nint)child;
        lock (_poseWriteLock)
        {
            // Match Customize+ ArmatureManager: only compensate rider scale when the rider also has a modified n_root scale.
            if (!_scaledCharaBasesThisFrame.Contains(childPtr))
                return;

            var mx = mountCharaBase->DrawObject.Object.Scale.X;
            var my = mountCharaBase->DrawObject.Object.Scale.Y;
            var mz = mountCharaBase->DrawObject.Object.Scale.Z;
            if (MathF.Abs(mx) > 1e-5f) child->Scale.X = MathF.Abs(child->Scale.X / mx);
            if (MathF.Abs(my) > 1e-5f) child->Scale.Y = MathF.Abs(child->Scale.Y / my);
            if (MathF.Abs(mz) > 1e-5f) child->Scale.Z = MathF.Abs(child->Scale.Z / mz);

            if (_lastWrittenDrawObjScales.TryGetValue(childPtr, out var riderDraw))
            {
                riderDraw.WrittenScale = new Vector3(child->Scale.X, child->Scale.Y, child->Scale.Z);
                _lastWrittenDrawObjScales[childPtr] = riderDraw;
            }
        }
    }

    private void SaveOriginalBoneIfNeeded(nint cbPtr, int partialIdx, hkaPose* pose, int boneIdx, bool recordForPostRenderRestore)
    {
        if (!recordForPostRenderRestore || _cpSavedOrig[boneIdx])
            return;

        _cpSavedOrig[boneIdx] = true;
        _pendingPoseRestores.Add(new PendingPoseRestore
        {
            CharaBasePtr = cbPtr,
            PartialIdx = partialIdx,
            PosePtr = (nint)pose,
            BoneIdx = boneIdx,
            OriginalTransform = pose->ModelPose[boneIdx],
        });
    }

    public void RevertCustomizePlusPoseOnCharacterBase(CharacterBase* charaBase)
    {
        if (charaBase is null)
            return;

        lock (_poseWriteLock)
        {
            var cbPtr = (nint)charaBase;
            var skeleton = charaBase->Skeleton;
            for (var i = _pendingPoseRestores.Count - 1; i >= 0; i--)
            {
                if (_pendingPoseRestores[i].CharaBasePtr != cbPtr)
                    continue;
                var entry = _pendingPoseRestores[i];
                if (entry.PosePtr != nint.Zero &&
                    skeleton is not null &&
                    skeleton->PartialSkeletons is not null &&
                    entry.PartialIdx >= 0 &&
                    entry.PartialIdx < skeleton->PartialSkeletonCount)
                {
                    var livePose = skeleton->PartialSkeletons[entry.PartialIdx].GetHavokPose(0);
                    if (livePose is not null &&
                        (nint)livePose == entry.PosePtr &&
                        entry.BoneIdx >= 0 &&
                        entry.BoneIdx < livePose->ModelPose.Length)
                    {
                        livePose->ModelPose[entry.BoneIdx] = entry.OriginalTransform;
                    }
                }
                _pendingPoseRestores.RemoveAt(i);
            }
            for (var i = _pendingPositionRestores.Count - 1; i >= 0; i--)
            {
                if (_pendingPositionRestores[i].CharaBasePtr != cbPtr)
                    continue;
                var entry = _pendingPositionRestores[i];
                charaBase->DrawObject.Object.Position.X = entry.OriginalPosition.X;
                charaBase->DrawObject.Object.Position.Y = entry.OriginalPosition.Y;
                charaBase->DrawObject.Object.Position.Z = entry.OriginalPosition.Z;
                _pendingPositionRestores.RemoveAt(i);
            }

            for (var i = _pendingScaleRestores.Count - 1; i >= 0; i--)
            {
                if (_pendingScaleRestores[i].CharaBasePtr != cbPtr)
                    continue;
                var entry = _pendingScaleRestores[i];
                charaBase->DrawObject.Object.Scale.X = entry.OriginalScale.X;
                charaBase->DrawObject.Object.Scale.Y = entry.OriginalScale.Y;
                charaBase->DrawObject.Object.Scale.Z = entry.OriginalScale.Z;
                _pendingScaleRestores.RemoveAt(i);
            }

            if (_lastWrittenDrawObjScales.Remove(cbPtr, out var prevDraw))
                RestoreDrawObjectScaleIfWritten(charaBase, prevDraw);
            if (_lastWrittenDrawObjPositions.Remove(cbPtr, out var prevPos))
                RestoreDrawObjectPositionIfWritten(charaBase, prevPos);
        }
    }

    public void ClearActorState(nint address) => _actorStates.Remove(address);

    public void ForgetDrawObject(CharacterBase* charaBase)
    {
        if (charaBase is null)
            return;

        lock (_poseWriteLock)
        {
            var cbPtr = (nint)charaBase;
            _scaledCharaBasesThisFrame.Remove(cbPtr);
            _pendingPoseRestores.RemoveAll(r => r.CharaBasePtr == cbPtr);
            _pendingPositionRestores.RemoveAll(r => r.CharaBasePtr == cbPtr);
            _pendingScaleRestores.RemoveAll(r => r.CharaBasePtr == cbPtr);
            _lastWrittenDrawObjScales.Remove(cbPtr);
            _lastWrittenDrawObjPositions.Remove(cbPtr);
            _preYieldEditorBaseScales.Remove(cbPtr);
        }
    }

    public void ClearCustomizePlusPoseCache(HashSet<nint>? liveDrawObjs = null)
    {
        RestorePendingDirectFallbackPoses(liveDrawObjs);
        RestoreAllDirectFallbackScales(liveDrawObjs);
        lock (_poseWriteLock)
        {
            _lastWrittenDrawObjPositions.Clear();
            if (liveDrawObjs is null)
            {
                _preYieldEditorBaseScales.Clear();
            }
            else
            {
                foreach (var k in _preYieldEditorBaseScales.Keys.Where(k => !liveDrawObjs.Contains(k)).ToList())
                    _preYieldEditorBaseScales.Remove(k);
            }
        }
    }

    private void EnsureCpScratchCapacity(int boneCount)
    {
        if (_cpHasEdit.Length >= boneCount)
            return;

        var newLen = Math.Max(boneCount, 128);
        _cpHasEdit = new bool[newLen];
        _cpSavedOrig = new bool[newLen];
        _cpEdits = new CustomizePlusBoneTransform[newLen];

        var oldListsLen = _cpChildLists.Length;
        Array.Resize(ref _cpChildLists, newLen);
        for (var i = oldListsLen; i < newLen; i++)
            _cpChildLists[i] = [];
    }

    private void BuildExecutionOrder(hkaSkeleton* skel, int boneCount, bool buildChildren)
    {
        _cpTopoOrder.Clear();
        var parentLen = skel->ParentIndices.Length;
        var hasOutOfOrderParent = false;

        if (buildChildren)
        {
            for (var i = 0; i < boneCount; i++)
                _cpChildLists[i].Clear();
        }

        for (var i = 0; i < boneCount; i++)
        {
            var p = i < parentLen ? skel->ParentIndices[i] : (short)-1;
            if (p >= i && p < boneCount)
                hasOutOfOrderParent = true;
            if (buildChildren && p >= 0 && p < boneCount && p != i)
                _cpChildLists[p].Add(i);
        }

        if (!hasOutOfOrderParent)
        {
            for (var i = 0; i < boneCount; i++)
                _cpTopoOrder.Add(i);
            return;
        }

        // Only build child lists for BFS if we didn't already
        if (!buildChildren)
        {
            for (var i = 0; i < boneCount; i++)
                _cpChildLists[i].Clear();
            for (var i = 0; i < boneCount; i++)
            {
                var p = i < parentLen ? skel->ParentIndices[i] : (short)-1;
                if (p >= 0 && p < boneCount && p != i)
                    _cpChildLists[p].Add(i);
            }
        }

        _cpBfsQueue.Clear();
        for (var i = 0; i < boneCount; i++)
        {
            var p = i < parentLen ? skel->ParentIndices[i] : (short)-1;
            if (p < 0 || p >= boneCount || p == i)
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
        nint cbPtr,
        int partialIdx,
        hkaPose* pose,
        int rootBoneIdx,
        int boneCount,
        Vector3 sourcePos,
        Vector3 deltaPos,
        Quaternion deltaRot,
        Vector3 deltaScale,
        bool propRot,
        bool propScale,
        bool recordForPostRenderRestore)
    {
        _cpPropQueue.Clear();
        var rootChildren = _cpChildLists[rootBoneIdx];
        for (var i = 0; i < rootChildren.Count; i++)
            _cpPropQueue.Enqueue(rootChildren[i]);

        var scaleMatrix = propScale ? Matrix4x4.CreateScale(deltaScale, Vector3.Zero) : Matrix4x4.Identity;
        var rotMatrix = propRot ? Matrix4x4.CreateFromQuaternion(deltaRot) : Matrix4x4.Identity;

        while (_cpPropQueue.Count > 0)
        {
            var c = _cpPropQueue.Dequeue();
            if (c < 0 || c >= boneCount)
                continue;

            SaveOriginalBoneIfNeeded(cbPtr, partialIdx, pose, c, recordForPostRenderRestore);
            var access = &pose->ModelPose.Data[c];

            var offset = new Vector3(access->Translation.X, access->Translation.Y, access->Translation.Z) - sourcePos;
            var matrix = GetHavokMatrix(access);

            if (propScale)
            {
                matrix *= scaleMatrix;
                offset = Vector3.Transform(offset, scaleMatrix);
            }

            if (propRot)
            {
                matrix *= rotMatrix;
                offset = Vector3.Transform(offset, deltaRot);
            }

            matrix.Translation = deltaPos + sourcePos + offset;
            if (IsFinite(matrix.Translation) &&
                float.IsFinite(matrix.M11) &&
                float.IsFinite(matrix.M22) &&
                float.IsFinite(matrix.M33))
            {
                SetHavokMatrix(access, matrix);
            }

            var grandChildren = _cpChildLists[c];
            for (var g = 0; g < grandChildren.Count; g++)
                _cpPropQueue.Enqueue(grandChildren[g]);
        }
    }

    private Matrix4x4 GetHavokMatrix(hkQsTransformf* transform)
    {
        transform->get4x4ColumnMajor((float*)_alignedMatrix);
        return *_alignedMatrix;
    }

    private void SetHavokMatrix(hkQsTransformf* transform, Matrix4x4 matrix)
    {
        *_alignedMatrix = matrix;
        transform->set((hkMatrix4f*)_alignedMatrix);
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

    private static void RestoreDrawObjectPositionIfWritten(CharacterBase* charaBase, in LastWrittenDrawPositionState prev)
    {
        var cur = new Vector3(
            charaBase->DrawObject.Object.Position.X,
            charaBase->DrawObject.Object.Position.Y,
            charaBase->DrawObject.Object.Position.Z);
        if (Vector3.DistanceSquared(cur, prev.WrittenPos) < 1e-5f)
        {
            charaBase->DrawObject.Object.Position.X = prev.BasePos.X;
            charaBase->DrawObject.Object.Position.Y = prev.BasePos.Y;
            charaBase->DrawObject.Object.Position.Z = prev.BasePos.Z;
        }
    }

    private static Quaternion CustomizePlusEulerToQuaternion(Vector3 rotDeg) =>
        Quaternion.CreateFromYawPitchRoll(
            DegreesToRadians(rotDeg.X),
            DegreesToRadians(rotDeg.Y),
            DegreesToRadians(rotDeg.Z));

    private static CustomizePlusBoneTransform SanitizeBoneTransform(CustomizePlusBoneTransform tr)
    {
        var trans = ClampVector(IsFinite(tr.Translation) ? tr.Translation : Vector3.Zero);
        var rot = ClampAngles(IsFinite(tr.RotationDeg) ? tr.RotationDeg : Vector3.Zero);
        var scale = !IsFinite(tr.Scaling) || tr.Scaling == Vector3.Zero ? Vector3.One : ClampVector(tr.Scaling);
        var childScale = !IsFinite(tr.ChildScaling) || tr.ChildScaling == Vector3.Zero ? Vector3.One : ClampVector(tr.ChildScaling);
        return tr with
        {
            Translation = trans,
            RotationDeg = rot,
            Scaling = scale,
            ChildScaling = childScale,
        };
    }

    private static bool IsCustomizePlusTransformEdited(in CustomizePlusBoneTransform tr) =>
        tr.Translation != Vector3.Zero ||
        tr.RotationDeg != Vector3.Zero ||
        tr.Scaling != Vector3.One ||
        (tr.ChildScalingIndependent && tr.ChildScaling != Vector3.One);

    private static bool IsModifiedScale(Vector3 s) =>
        (s.X != 0f && s.X != 1f) ||
        (s.Y != 0f && s.Y != 1f) ||
        (s.Z != 0f && s.Z != 1f);

    private static Vector3 ClampVector(Vector3 v) =>
        new(
            Math.Clamp(v.X, -512f, 512f),
            Math.Clamp(v.Y, -512f, 512f),
            Math.Clamp(v.Z, -512f, 512f));

    private static Vector3 ClampAngles(Vector3 rotVec)
    {
        static float ClampAngle(float angle)
        {
            if (angle > 180f) angle -= 360f;
            else if (angle < -180f) angle += 360f;
            return Math.Clamp(angle, -180f, 180f);
        }

        return new Vector3(ClampAngle(rotVec.X), ClampAngle(rotVec.Y), ClampAngle(rotVec.Z));
    }

    private static float SanitizeScaleComponent(float v) =>
        float.IsFinite(v) && MathF.Abs(v) > 1e-5f ? v : 1f;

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
            var qCombined = SafeNormalize(qOrig * qDelta);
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

    public bool TryGetTrackedDrawScale(nint charaBasePtr, out Vector3 baseScale, out Vector3 writtenScale)
    {
        lock (_poseWriteLock)
        {
            if (charaBasePtr != nint.Zero && _lastWrittenDrawObjScales.TryGetValue(charaBasePtr, out var state))
            {
                baseScale = state.BaseScale;
                writtenScale = state.WrittenScale;
                return true;
            }
        }

        baseScale = Vector3.One;
        writtenScale = Vector3.One;
        return false;
    }

    public bool TryGetTrackedDrawPosition(nint charaBasePtr, out Vector3 basePos, out Vector3 writtenPos)
    {
        lock (_poseWriteLock)
        {
            if (charaBasePtr != nint.Zero && _lastWrittenDrawObjPositions.TryGetValue(charaBasePtr, out var state))
            {
                basePos = state.BasePos;
                writtenPos = state.WrittenPos;
                return true;
            }
        }

        basePos = Vector3.Zero;
        writtenPos = Vector3.Zero;
        return false;
    }

    public void Dispose()
    {
        _actorStates.Clear();
        lock (_poseWriteLock)
        {
            _lastWrittenDrawObjScales.Clear();
            _lastWrittenDrawObjPositions.Clear();
            if (_alignedMatrix is not null)
            {
                NativeMemory.AlignedFree(_alignedMatrix);
                _alignedMatrix = null;
            }
        }
        log.Debug("SkeletonService disposed.");
    }
}
