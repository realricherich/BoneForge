using System.Numerics;
using System.Text;
using BoneForge.Models;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Plugin.Services;

using BoneForge.Api;
using BoneForge.Externals;
using BoneForge.GameData;
using BoneForge.Runtime;
namespace BoneForge.Windows;

/// <summary>
/// Proteus-style 2-pane 3D Model &amp; Part Viewer inside Dalamud.
/// Loads authentic FFXIV in-game .mdl / .mtrl / .tex assets (body, face, hair, clothes, accessories, weapons),
/// reflects Body Mod presets and Demi-Human -> Human Penumbra status directly inside the viewer,
/// and lets users toggle parts or click bones directly in 3D.
/// </summary>
public sealed class ModelViewerWidget(ITextureProvider textureProvider, GameModelAssetLoader assetLoader) : IDisposable
{
    private sealed class ViewerRenderSlot : IDisposable
    {
        public IDalamudTextureWrap? Texture;
        public string LastRenderHash = string.Empty;
        public string LastModelHash = string.Empty;
        public string LastPoseHash = string.Empty;
        public string LastConnectedKey = string.Empty;
        public string LastOrderedModelHash = string.Empty;
        public RenderableSkinnedModel? Model;
        public SkinnedPreviewMesh.DeformedModelPose? CachedPose;
        public Dictionary<string, Vector3> WorldBones = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> CachedSyncedChildren = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<int> CachedConnectedSubmeshes = [];
        public List<(SkinnedSubmesh Sub, int OrigIdx)> CachedOrderedParts = [];
        public HashSet<int> HiddenSubmeshIndices = [];
        public int SelectedSubmeshIdx = -1;
        public long LastCameraInteractTick;
        public byte[] RgbaBuffer = [];
        public float[] ZBuffer = [];
        public int[] HitSubmeshBuffer = [];
        public int BufferWidth;
        public int BufferHeight;

        public void EnsureBuffers(int width, int height)
        {
            if (BufferWidth == width && BufferHeight == height && RgbaBuffer.Length == width * height * 4)
                return;
            BufferWidth = width;
            BufferHeight = height;
            RgbaBuffer = new byte[width * height * 4];
            ZBuffer = new float[width * height];
            HitSubmeshBuffer = new int[width * height];
        }

        public void Dispose()
        {
            Texture?.Dispose();
            Texture = null;
        }
    }

    private readonly Dictionary<string, ViewerRenderSlot> _slots = new(StringComparer.Ordinal);

    private float _yawDeg = 22f;
    private float _pitchDeg = 8f;
    private float _zoom = 1.0f;
    private Vector2 _panOffset = Vector2.Zero;

    private bool _showBones = false;
    private bool _showLabels = false;
    private bool _showNativeBones = true;

    private readonly Dictionary<ClothSlotKind, bool> _slotVisibility = new()
    {
        [ClothSlotKind.Body] = true,
        [ClothSlotKind.Face] = true,
        [ClothSlotKind.Hair] = true,
        [ClothSlotKind.Head] = true,
        [ClothSlotKind.Top] = true,
        [ClothSlotKind.Gloves] = true,
        [ClothSlotKind.Bottoms] = true,
        [ClothSlotKind.Shoes] = true,
        [ClothSlotKind.Weapon] = true,
        [ClothSlotKind.Accessories] = true,
    };

    public bool ShowBones { get => _showBones; set => _showBones = value; }
    public BodyModProportionPreset BodyModPreset { get; set; } = BodyModProportionPreset.Native;
    public ViewerRenderMode RenderMode { get; set; } = ViewerRenderMode.InGameTextured;
    public bool BodyModChangedThisFrame { get; private set; }

    public (List<(int Index, string Label)> ConnectedParts, List<string> SyncedChildren, List<string> AllChildren) GetConnectedInfo(
        string id,
        ActorSkeletonSnapshot? snapshot,
        IReadOnlyList<BoneInjectionRule> rules,
        string? boneName)
    {
        var model = _slots.TryGetValue(id, out var slot) ? slot.Model : null;
        var (syncedChildren, allChildren, connectedSubmeshes) =
            SkinnedPreviewMesh.ResolveConnectedBonesAndParts(model, snapshot, rules, boneName);

        var parts = new List<(int Index, string Label)>();
        if (model is not null)
        {
            foreach (var idx in connectedSubmeshes.OrderBy(i => i))
            {
                if (idx >= 0 && idx < model.Submeshes.Count)
                {
                    var s = model.Submeshes[idx];
                    var tag = !string.IsNullOrWhiteSpace(s.DisplayPartTag) ? s.DisplayPartTag : s.Name;
                    parts.Add((idx, $"[{SlotShortLabel(s.ClothSlot)}] {tag}"));
                }
            }
        }

        return (parts, [.. syncedChildren.OrderBy(x => x)], [.. allChildren.OrderBy(x => x)]);
    }

    public void SelectSubmesh(string id, int submeshIndex)
    {
        if (_slots.TryGetValue(id, out var slot))
            slot.SelectedSubmeshIdx = submeshIndex;
    }

    public static readonly string[] BodyModNames =
    [
        "Native / Vanilla",
        "Bibo+ (Curvy)",
        "YAS (Sculpted)",
        "IVCS2 (Anatomical)",
        "TBSE (Athletic)",
        "Gen3 (Playable)",
    ];

    private static readonly string[] RenderModeNames =
    [
        "Model (Textured)",
        "Skin Weights",
        "Wireframe",
        "Matcap / Clay",
    ];

    public string? Draw(
        string id,
        ActorSkeletonSnapshot snapshot,
        IReadOnlyList<BoneInjectionRule> activeRules,
        string? selectedBoneName,
        Vector2 size,
        string? modelKey = null,
        string? displayName = null,
        string? assetCode = null,
        IGameObject? liveTarget = null,
        uint enpcRowId = 0,
        ActiveBodyModStatus? bodyModStatus = null,
        BodyModAssetPayload? activeBodyModPayload = null,
        string? targetHumanBaseCode = null,
        IReadOnlyList<uint>? mergedEnpcRowIds = null,
        IReadOnlyList<uint>? mergedModelCharaIds = null,
        GlamourerNpcProfile? activeGlamourerProfile = null,
        bool hasInjectedHumanBones = false)
    {
        string? newlySelectedBone = null;
        BodyModChangedThisFrame = false;

        if (!_slots.TryGetValue(id, out var slot))
        {
            slot = new ViewerRenderSlot();
            _slots[id] = slot;
        }

        // Top 3D Viewport Toolbar (shading, skeleton overlay, camera presets, asset reload)
        ImGui.SetNextItemWidth(140);
        var modeIdx = (int)RenderMode;
        if (ImGui.Combo($"View##{id}", ref modeIdx, RenderModeNames, RenderModeNames.Length))
            RenderMode = (ViewerRenderMode)modeIdx;
        HoverTooltip("Switch between textured model, bone skin-weight heatmap, wireframe, or clay matcap.");

        ImGui.SameLine(0, 12f);
        ImGui.Checkbox($"Bones##{id}", ref _showBones);
        HoverTooltip("Show interactive skeleton bones over the 3D model.");
        if (_showBones)
        {
            ImGui.SameLine(0, 8f);
            ImGui.Checkbox($"Native##{id}", ref _showNativeBones);
            ImGui.SameLine(0, 8f);
            ImGui.Checkbox($"Labels##{id}", ref _showLabels);
        }

        ImGui.SameLine(0, 14f);
        if (ImGui.SmallButton($"3/4##{id}")) { _yawDeg = 22f; _pitchDeg = 8f; _zoom = 1.0f; _panOffset = Vector2.Zero; }
        ImGui.SameLine(0, 4f);
        if (ImGui.SmallButton($"Front##{id}")) { _yawDeg = 0f; _pitchDeg = 6f; _zoom = 1.0f; _panOffset = Vector2.Zero; }
        ImGui.SameLine(0, 4f);
        if (ImGui.SmallButton($"Side##{id}")) { _yawDeg = 90f; _pitchDeg = 6f; _zoom = 1.0f; _panOffset = Vector2.Zero; }
        ImGui.SameLine(0, 4f);
        if (ImGui.SmallButton($"Back##{id}")) { _yawDeg = 180f; _pitchDeg = 8f; _zoom = 1.0f; _panOffset = Vector2.Zero; }
        ImGui.SameLine(0, 10f);
        if (ImGui.SmallButton($"Reload##{id}"))
        {
            assetLoader.InvalidateCache();
            slot.LastModelHash = string.Empty;
            slot.LastRenderHash = string.Empty;
        }
        HoverTooltip("Reload in-game .mdl and .tex assets from disk or live DrawObject.");

        var resolvedKey = modelKey ?? snapshot.ActorName;
        var resolvedName = displayName ?? snapshot.ActorName;
        var resolvedAsset = assetCode ?? $"m{snapshot.ModelId:D4}";
        var liveAddr = liveTarget?.Address ?? nint.Zero;

        var profileForcesBody = activeGlamourerProfile is { InjectBodyModelAndBones: true }
            || activeGlamourerProfile is { CustomModFileOverrides.Count: > 0 }
            || (activeGlamourerProfile is not null && !string.IsNullOrWhiteSpace(activeGlamourerProfile.CustomSkinTexPath));
        BodyModLiveOverride? liveOverride = null;
        if (BodyModPreset != BodyModProportionPreset.Native || bodyModStatus is not null || activeBodyModPayload is not null || hasInjectedHumanBones || profileForcesBody)
        {
            var effBase = !string.IsNullOrWhiteSpace(targetHumanBaseCode)
                ? targetHumanBaseCode
                : !string.IsNullOrWhiteSpace(activeGlamourerProfile?.TargetHumanBaseCode)
                    ? activeGlamourerProfile!.TargetHumanBaseCode
                    : (bodyModStatus?.HumanBaseCode ?? "c0201");
            var isMaleBase = effBase.ToLowerInvariant() is "c0101" or "c0104" or "c0301" or "c0501" or "c0504" or "c0701" or "c0704" or "c0901" or "c1101" or "c1301" or "c1304" or "c1501" or "c1701";
            var defaultGenderPreset = isMaleBase ? BodyModProportionPreset.Tbse : BodyModProportionPreset.BiboPlus;

            var effPreset = BodyModPreset;
            if (effPreset == BodyModProportionPreset.Native)
            {
                effPreset = ResolveProfileKitPreset(activeGlamourerProfile?.BodyModKit)
                    ?? bodyModStatus?.Preset
                    ?? defaultGenderPreset;
            }
            var effName = bodyModStatus?.BodyModName
                ?? (BodyModPreset == BodyModProportionPreset.Native
                    ? (isMaleBase ? "TBSE (Male Default Body + Bones)" : "Bibo+ (Female Default Body + Bones)")
                    : BodyModNames[(int)effPreset]);
            liveOverride = new BodyModLiveOverride(effPreset, effName, effBase, activeBodyModPayload, hasInjectedHumanBones || profileForcesBody);
        }

        var mergedSig = mergedEnpcRowIds is { Count: > 1 } ? $"|m:{string.Join(",", mergedEnpcRowIds)}" : string.Empty;
        var overrideTag = liveOverride is not null
            ? $"{(int)liveOverride.Preset}:{liveOverride.BodyModName}:{liveOverride.HumanBaseCode}:{liveOverride.ForceSmallclothesAndBodyTex}:{liveOverride.Payload?.RawSkinTexSourceName ?? "kit"}:{liveOverride.Payload?.ExtractedFilePathsByGamePath.Count ?? 0}"
            : $"native:{targetHumanBaseCode ?? "auto"}";
        var glamSig = activeGlamourerProfile is not null && PenumbraGlamourerIpc.HasAnyProfileEffect(activeGlamourerProfile)
            ? $"|glam:{activeGlamourerProfile.Id}:{activeGlamourerProfile.UpdatedAt.UtcTicks}:{activeGlamourerProfile.ApplyEquipment}:{activeGlamourerProfile.ApplyCustomization}:{activeGlamourerProfile.InjectBodyModelAndBones}:{activeGlamourerProfile.BodyModKit}:{activeGlamourerProfile.TargetHumanBaseCode}:{activeGlamourerProfile.CustomSkinTexPath}:{activeGlamourerProfile.CustomModFileOverrides?.Count ?? 0}:{activeGlamourerProfile.BoneRules?.Count ?? 0}"
            : string.Empty;
        var modelHash = $"{resolvedKey}|{resolvedName}|{resolvedAsset}|{snapshot.ModelId}|{enpcRowId}{mergedSig}|{liveAddr}|{overrideTag}{glamSig}";

        // Show a single compact status line only when a Body Mod swap or saved NPC profile is active
        if (bodyModStatus is not null || BodyModPreset != BodyModProportionPreset.Native || hasInjectedHumanBones || activeGlamourerProfile is not null)
        {
            var parts = new List<string>(3);
            var badgeColor = new Vector4(0.55f, 0.85f, 1.0f, 1f);

            if (bodyModStatus is not null)
            {
                badgeColor = bodyModStatus.PenumbraRecognizedAsHuman
                    ? new Vector4(0.38f, 0.92f, 0.56f, 1f)
                    : bodyModStatus.GlamourerHumanActive
                        ? new Vector4(0.42f, 0.84f, 1.0f, 1f)
                        : new Vector4(0.98f, 0.78f, 0.34f, 1f);

                var stateTag = bodyModStatus.PenumbraRecognizedAsHuman
                    ? $"Penumbra Human ({bodyModStatus.HumanBaseCode} · {bodyModStatus.CollectionName})"
                    : bodyModStatus.GlamourerHumanActive
                        ? $"Human Swap ({bodyModStatus.HumanBaseCode})"
                        : bodyModStatus.IsDemiHuman
                            ? $"Viewer Human ({bodyModStatus.HumanBaseCode})"
                            : "Live in Viewer";
                parts.Add($"{bodyModStatus.BodyModName} · {stateTag}");
            }
            else if (BodyModPreset != BodyModProportionPreset.Native || hasInjectedHumanBones)
            {
                parts.Add($"{liveOverride?.BodyModName ?? BodyModNames[(int)BodyModPreset]} ({liveOverride?.HumanBaseCode ?? "c0201"})");
            }

            if (activeGlamourerProfile is not null)
                parts.Add($"Profile: {activeGlamourerProfile.ProfileName}");

            ImGui.TextColored(badgeColor, string.Join("   |   ", parts));
        }

        if (slot.LastModelHash != modelHash)
        {
            slot.Model = assetLoader.TryLoadOrGetCached(
                resolvedKey,
                resolvedName,
                snapshot.ModelId,
                resolvedAsset,
                liveTarget,
                snapshot.Bones,
                enpcRowId,
                liveOverride,
                targetHumanBaseCode,
                mergedEnpcRowIds,
                mergedModelCharaIds,
                activeGlamourerProfile);
            slot.HiddenSubmeshIndices.Clear();
            slot.SelectedSubmeshIdx = -1;
            slot.LastModelHash = modelHash;
            slot.LastPoseHash = string.Empty;
            slot.LastRenderHash = string.Empty;
            slot.LastConnectedKey = string.Empty;
            slot.LastOrderedModelHash = string.Empty;
        }

        var activeModel = slot.Model;
        var meshCount = activeModel?.Submeshes.Count ?? 0;

        var rulesDigest = ComputeRulesDigest(activeRules);
        var connectedKey = $"{modelHash}|{rulesDigest}|{selectedBoneName ?? string.Empty}|{snapshot.Bones.Count}";
        if (slot.LastConnectedKey != connectedKey)
        {
            var (synced, _, connSubs) = SkinnedPreviewMesh.ResolveConnectedBonesAndParts(
                activeModel,
                snapshot,
                activeRules,
                selectedBoneName);
            slot.CachedSyncedChildren = synced;
            slot.CachedConnectedSubmeshes = connSubs;
            slot.LastConnectedKey = connectedKey;
        }
        var syncedChildBones = slot.CachedSyncedChildren;
        var connectedSubmeshes = slot.CachedConnectedSubmeshes;

        var avail = ImGui.GetContentRegionAvail();
        var totalSize = new Vector2(
            size.X > 0 ? size.X : MathF.Max(300f, avail.X),
            size.Y > 0 ? size.Y : MathF.Max(300f, avail.Y));

        // Proteus 2-Pane Split: Left Part List (~36%) | Right 3D Canvas (~64%)
        var leftWidth = meshCount > 0 ? Math.Clamp(totalSize.X * 0.36f, 200f, 290f) : 0f;
        var canvasWidth = MathF.Max(180f, totalSize.X - leftWidth - (leftWidth > 0 ? 6f : 0f));
        var canvasSize = new Vector2(canvasWidth, totalSize.Y);

        if (leftWidth > 0f && activeModel is not null)
        {
            DrawProteusPartListPane(id, slot, activeModel, connectedSubmeshes, new Vector2(leftWidth, totalSize.Y));
            ImGui.SameLine();
        }

        var canvasPos = ImGui.GetCursorScreenPos();
        ImGui.InvisibleButton($"##viewer_canvas_{id}", canvasSize);
        var isHovered = ImGui.IsItemHovered();
        var isActive = ImGui.IsItemActive();

        var io = ImGui.GetIO();
        var isCameraDragging = isActive && (ImGui.IsMouseDragging(ImGuiMouseButton.Left) || ImGui.IsMouseDragging(ImGuiMouseButton.Middle));
        if (isActive && (ImGui.IsMouseDragging(ImGuiMouseButton.Middle) || (ImGui.IsMouseDragging(ImGuiMouseButton.Left) && io.KeyShift)))
        {
            var panScale = (activeModel?.BoundsRadius ?? 1.0f) * 0.004f / MathF.Max(0.4f, _zoom);
            _panOffset.X -= io.MouseDelta.X * panScale;
            _panOffset.Y += io.MouseDelta.Y * panScale;
        }
        else if (isActive && ImGui.IsMouseDragging(ImGuiMouseButton.Left))
        {
            _yawDeg += io.MouseDelta.X * 0.65f;
            _pitchDeg = Math.Clamp(_pitchDeg + io.MouseDelta.Y * 0.45f, -75f, 75f);
        }

        var isCameraScrolling = isHovered && MathF.Abs(io.MouseWheel) > 0.01f;
        if (isCameraScrolling)
            _zoom = Math.Clamp(_zoom + io.MouseWheel * 0.12f, 0.35f, 4.5f);

        var nowTick = Environment.TickCount64;
        if (isCameraDragging || isCameraScrolling)
            slot.LastCameraInteractTick = nowTick;

        // Render at ultra-responsive 256px during active orbit/zoom, then snap to crisp 420px when idle
        var baseDim = isCameraDragging || (nowTick - slot.LastCameraInteractTick < 140) ? 256 : 420;
        var aspect = canvasSize.X / MathF.Max(1f, canvasSize.Y);
        int rw, rh;
        if (aspect >= 1f)
        {
            rw = baseDim;
            rh = Math.Clamp((int)MathF.Round(baseDim / aspect / 4f) * 4, 160, 480);
        }
        else
        {
            rh = baseDim;
            rw = Math.Clamp((int)MathF.Round(baseDim * aspect / 4f) * 4, 160, 480);
        }

        var poseHash = $"{modelHash}|{(int)BodyModPreset}|{(RenderMode == ViewerRenderMode.SkinWeights ? selectedBoneName ?? string.Empty : string.Empty)}|{rulesDigest}|{snapshot.Bones.Count}";
        if (slot.CachedPose is null || slot.LastPoseHash != poseHash)
        {
            slot.CachedPose = SkinnedPreviewMesh.BuildDeformedPose(
                activeModel,
                snapshot,
                BodyModPreset,
                selectedBoneName,
                RenderMode == ViewerRenderMode.SkinWeights,
                activeRules,
                slot.CachedPose);
            slot.WorldBones = slot.CachedPose.WorldBones;
            slot.LastPoseHash = poseHash;
            slot.LastRenderHash = string.Empty;
        }

        var renderHash = BuildRenderHash(
            poseHash,
            rw,
            rh,
            slot.HiddenSubmeshIndices,
            slot.SelectedSubmeshIdx,
            connectedSubmeshes.Count);

        if (slot.Texture is null || slot.LastRenderHash != renderHash)
        {
            slot.EnsureBuffers(rw, rh);
            SkinnedPreviewMesh.RenderDeformedPoseToRgba(
                slot.CachedPose,
                rw,
                rh,
                _yawDeg,
                _pitchDeg,
                _zoom,
                _panOffset,
                RenderMode,
                slot.HiddenSubmeshIndices,
                _slotVisibility,
                slot.RgbaBuffer,
                slot.ZBuffer,
                slot.HitSubmeshBuffer,
                slot.SelectedSubmeshIdx,
                connectedSubmeshes);

            slot.Texture?.Dispose();
            slot.Texture = textureProvider.CreateFromRaw(RawImageSpecification.Rgba32(rw, rh), slot.RgbaBuffer);
            slot.LastRenderHash = renderHash;
        }

        var drawList = ImGui.GetWindowDrawList();
        var canvasEnd = canvasPos + canvasSize;
        drawList.PushClipRect(canvasPos, canvasEnd, true);

        if (slot.Texture is not null)
            drawList.AddImage(slot.Texture.Handle, canvasPos, canvasEnd);
        else
            drawList.AddRectFilled(canvasPos, canvasEnd, ImGui.GetColorU32(new Vector4(0.09f, 0.11f, 0.16f, 1f)), 4f);

        drawList.AddRect(canvasPos, canvasEnd, ImGui.GetColorU32(new Vector4(0.18f, 0.24f, 0.34f, 1f)), 4f);

        var boundsCenter = activeModel?.BoundsCenter ?? ComputeSnapshotBoundsCenter(slot.WorldBones);
        var boundsRadius = activeModel?.BoundsRadius ?? 1.0f;

        if (_showBones)
        {
            var ruleByName = activeRules
                .GroupBy(r => r.BoneName, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            var projectedBones = new List<(NativeBoneInfo Bone, Vector3 WorldPos, Vector2 Screen, float Depth, bool IsSelected)>();
            var seenProjected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            static bool IsValidOverlayPoint(string boneName, Vector3 p)
            {
                if (!float.IsFinite(p.X) || !float.IsFinite(p.Y) || !float.IsFinite(p.Z))
                    return false;
                if (boneName.Equals("n_root", StringComparison.OrdinalIgnoreCase))
                    return true;
                if (boneName.StartsWith("j_asi_c", StringComparison.OrdinalIgnoreCase) ||
                    boneName.StartsWith("j_asi_d", StringComparison.OrdinalIgnoreCase) ||
                    boneName.StartsWith("j_asi_e", StringComparison.OrdinalIgnoreCase))
                    return p.LengthSquared() >= 0.0009f;
                return p.LengthSquared() >= 0.0081f;
            }

            foreach (var bone in snapshot.Bones)
            {
                if (!bone.IsInjected && !_showNativeBones)
                    continue;
                if (!slot.WorldBones.TryGetValue(bone.Name, out var wp) || !IsValidOverlayPoint(bone.Name, wp))
                    continue;
                if (!seenProjected.Add(bone.Name))
                    continue;

                var proj = ProjectToCanvas(wp, boundsCenter, boundsRadius, canvasPos, canvasSize, rw, rh);
                var isSel = !string.IsNullOrEmpty(selectedBoneName) &&
                            string.Equals(bone.Name, selectedBoneName, StringComparison.OrdinalIgnoreCase);
                projectedBones.Add((bone, wp, proj.Screen, proj.Depth, isSel));
            }

            var maxSegmentDist = MathF.Max(1.15f, boundsRadius * 1.15f);
            foreach (var item in projectedBones)
            {
                var parentName = item.Bone.ParentName;
                if ((string.IsNullOrEmpty(parentName) ||
                     string.Equals(parentName, "n_root", StringComparison.OrdinalIgnoreCase)) &&
                    !string.Equals(item.Bone.Name, "n_hara", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(item.Bone.Name, "n_throw", StringComparison.OrdinalIgnoreCase))
                {
                    if (activeModel is not null &&
                        activeModel.BoneParents.TryGetValue(item.Bone.Name, out var modelParent) &&
                        !string.IsNullOrWhiteSpace(modelParent) &&
                        !string.Equals(modelParent, "n_root", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(modelParent, item.Bone.Name, StringComparison.OrdinalIgnoreCase) &&
                        slot.WorldBones.TryGetValue(modelParent, out var mpw) &&
                        IsValidOverlayPoint(modelParent, mpw))
                    {
                        parentName = modelParent;
                    }
                    else
                    {
                        var inferredParent = SkinnedPreviewMesh.InferCanonicalParent(item.Bone.Name);
                        if (!string.IsNullOrWhiteSpace(inferredParent) &&
                            !string.Equals(inferredParent, "n_root", StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(inferredParent, item.Bone.Name, StringComparison.OrdinalIgnoreCase) &&
                            slot.WorldBones.TryGetValue(inferredParent, out var ipw) &&
                            IsValidOverlayPoint(inferredParent, ipw))
                        {
                            parentName = inferredParent;
                        }
                    }
                }

                var isRootChild = string.Equals(item.Bone.Name, "n_hara", StringComparison.OrdinalIgnoreCase) ||
                                  string.Equals(item.Bone.Name, "j_kosi", StringComparison.OrdinalIgnoreCase);

                // Never draw stray spikes from non-root bones (circlet, fingers, limbs) straight down to origin (0,0,0)
                if (string.Equals(parentName, "n_root", StringComparison.OrdinalIgnoreCase) && !isRootChild)
                    continue;

                if (string.IsNullOrEmpty(parentName) ||
                    string.Equals(parentName, item.Bone.Name, StringComparison.OrdinalIgnoreCase) ||
                    !slot.WorldBones.TryGetValue(parentName, out var pw))
                    continue;

                if (!IsValidOverlayPoint(parentName, pw) && !isRootChild)
                    continue;

                if (!isRootChild && Vector3.Distance(pw, item.WorldPos) > maxSegmentDist)
                    continue;

                var pp = ProjectToCanvas(pw, boundsCenter, boundsRadius, canvasPos, canvasSize, rw, rh);
                var isSyncedLink = syncedChildBones.Contains(item.Bone.Name) ||
                                   (item.IsSelected && syncedChildBones.Count > 0);
                var lc = isSyncedLink
                    ? ImGui.GetColorU32(new Vector4(0.98f, 0.72f, 0.22f, 0.96f))
                    : item.Bone.IsInjected
                        ? ImGui.GetColorU32(new Vector4(0.28f, 0.65f, 1.0f, 0.90f))
                        : ImGui.GetColorU32(new Vector4(0.78f, 0.85f, 0.94f, _showNativeBones ? 0.50f : 0.34f));
                drawList.AddLine(pp.Screen, item.Screen, lc, isSyncedLink ? 2.6f : item.Bone.IsInjected ? 2.0f : 1.25f);
            }

            foreach (var item in projectedBones.OrderByDescending(x => x.Depth))
            {
                var bone = item.Bone;
                var isSyncedChild = syncedChildBones.Contains(bone.Name);
                var radius = bone.IsInjected ? 5.0f : isSyncedChild ? 4.4f : 3.2f;
                if (ruleByName.TryGetValue(bone.Name, out var r))
                    radius = Math.Clamp(radius * ((r.LiveScale.X + r.LiveScale.Y + r.LiveScale.Z) / 3f), 3f, 10f);

                if (isHovered && !io.KeyShift && ImGui.IsMouseClicked(ImGuiMouseButton.Left) &&
                    Vector2.Distance(io.MousePos, item.Screen) <= radius + 6f)
                    newlySelectedBone = bone.Name;

                var fill = item.IsSelected
                    ? ImGui.GetColorU32(new Vector4(0.98f, 0.80f, 0.25f, 1f))
                    : isSyncedChild
                        ? ImGui.GetColorU32(new Vector4(0.98f, 0.65f, 0.18f, 1f))
                        : bone.IsInjected
                            ? ImGui.GetColorU32(new Vector4(0.24f, 0.56f, 0.98f, 1f))
                            : ImGui.GetColorU32(new Vector4(0.45f, 0.54f, 0.66f, 1f));

                if (item.IsSelected)
                    drawList.AddCircle(item.Screen, radius + 4f, ImGui.GetColorU32(new Vector4(0.98f, 0.80f, 0.25f, 0.92f)), 14, 1.5f);
                else if (isSyncedChild)
                    drawList.AddCircle(item.Screen, radius + 3f, ImGui.GetColorU32(new Vector4(0.98f, 0.65f, 0.18f, 0.78f)), 14, 1.25f);

                drawList.AddCircleFilled(item.Screen, radius, fill, 12);
                drawList.AddCircle(item.Screen, radius, ImGui.GetColorU32(new Vector4(0.05f, 0.08f, 0.14f, 1f)), 12, 1f);

                if (_showLabels && (bone.IsInjected || item.IsSelected || isSyncedChild || bone.Name.StartsWith("j_ex_", StringComparison.OrdinalIgnoreCase) || bone.Name is "j_kao" or "j_kosi"))
                {
                    var labelCol = item.IsSelected
                        ? ImGui.GetColorU32(new Vector4(1f, 0.90f, 0.55f, 1f))
                        : isSyncedChild
                            ? ImGui.GetColorU32(new Vector4(1f, 0.76f, 0.38f, 1f))
                            : bone.IsInjected
                                ? ImGui.GetColorU32(new Vector4(0.65f, 0.86f, 1f, 1f))
                                : ImGui.GetColorU32(new Vector4(0.72f, 0.78f, 0.88f, 0.85f));
                    drawList.AddText(item.Screen + new Vector2(radius + 4f, -6f), labelCol, bone.Name);
                }
            }
        }

        // Click directly on 3D mesh piece to select it in the left part list
        if (newlySelectedBone is null &&
            isHovered &&
            !io.KeyShift &&
            ImGui.IsMouseReleased(ImGuiMouseButton.Left) &&
            Vector2.Distance(io.MouseClickedPos[(int)ImGuiMouseButton.Left], io.MousePos) <= 4f &&
            slot.HitSubmeshBuffer.Length == rw * rh)
        {
            var relX = (io.MousePos.X - canvasPos.X) / MathF.Max(1f, canvasSize.X);
            var relY = (io.MousePos.Y - canvasPos.Y) / MathF.Max(1f, canvasSize.Y);
            var px = Math.Clamp((int)(relX * rw), 0, rw - 1);
            var py = Math.Clamp((int)(relY * rh), 0, rh - 1);
            var hitSub = slot.HitSubmeshBuffer[py * rw + px];
            if (hitSub >= 0)
                slot.SelectedSubmeshIdx = hitSub;
        }

        if (activeModel is null)
        {
            var diag = string.IsNullOrWhiteSpace(assetLoader.LastLoadDiagnostic)
                ? $"No in-game .mdl resolved for '{resolvedAsset}'. Click Reload or select a target in-game."
                : assetLoader.LastLoadDiagnostic;
            drawList.AddText(
                canvasPos + new Vector2(12f, 12f),
                ImGui.GetColorU32(new Vector4(0.95f, 0.78f, 0.38f, 0.95f)),
                diag);
        }

        string? selectedLabel = null;
        if (activeModel is not null &&
            slot.SelectedSubmeshIdx >= 0 &&
            slot.SelectedSubmeshIdx < activeModel.Submeshes.Count)
        {
            var selSub = activeModel.Submeshes[slot.SelectedSubmeshIdx];
            selectedLabel = !string.IsNullOrWhiteSpace(selSub.DisplayPartTag) ? selSub.DisplayPartTag : selSub.Name;
        }

        var footerText = !string.IsNullOrEmpty(selectedLabel)
            ? $"Selected: {selectedLabel}  |  Bone: {selectedBoneName ?? "None"} ({connectedSubmeshes.Count} linked parts)  |  Zoom ({_zoom:0.0}x)"
            : !string.IsNullOrEmpty(selectedBoneName)
                ? $"Bone: {selectedBoneName}  |  Synced Children: {syncedChildBones.Count}  |  Connected Parts: {connectedSubmeshes.Count}  |  Zoom ({_zoom:0.0}x)"
                : $"Click a part or bone to inspect  |  Drag: Orbit  |  Wheel: Zoom ({_zoom:0.0}x)";

        drawList.AddText(
            canvasPos + new Vector2(10f, canvasSize.Y - 20f),
            ImGui.GetColorU32(new Vector4(0.70f, 0.78f, 0.88f, 0.92f)),
            footerText);

        drawList.PopClipRect();

        return newlySelectedBone;
    }

    private void DrawProteusPartListPane(
        string id,
        ViewerRenderSlot slot,
        RenderableSkinnedModel model,
        IReadOnlySet<int> connectedSubmeshes,
        Vector2 paneSize)
    {
        if (!ImGui.BeginChild($"ProteusParts_{id}", paneSize, true))
        {
            ImGui.EndChild();
            return;
        }

        var anyClothHidden = false;
        for (var i = 0; i < model.Submeshes.Count; i++)
        {
            var s = model.Submeshes[i];
            if (s.ClothSlot is not (ClothSlotKind.Body or ClothSlotKind.Face or ClothSlotKind.Hair) &&
                (slot.HiddenSubmeshIndices.Contains(i) || !_slotVisibility.GetValueOrDefault(s.ClothSlot, true)))
            {
                anyClothHidden = true;
                break;
            }
        }

        var toggleBtnText = anyClothHidden || _slotVisibility.Values.Any(v => !v)
            ? $"Show All ({model.Submeshes.Count})"
            : "Hide Clothes";
        ImGui.TextColored(new Vector4(0.68f, 0.84f, 1f, 1f), $"Parts ({model.Submeshes.Count})");
        var btnWidth = ImGui.CalcTextSize(toggleBtnText).X + ImGui.GetStyle().FramePadding.X * 2f;
        ImGui.SameLine();
        ImGui.SetCursorPosX(MathF.Max(ImGui.GetCursorPosX() + 6f, paneSize.X - btnWidth - 10f));

        if (ImGui.SmallButton($"{toggleBtnText}##toggle_{id}"))
        {
            if (anyClothHidden || _slotVisibility.Values.Any(v => !v))
            {
                slot.HiddenSubmeshIndices.Clear();
                foreach (var k in _slotVisibility.Keys.ToList())
                    _slotVisibility[k] = true;
            }
            else
            {
                for (var i = 0; i < model.Submeshes.Count; i++)
                {
                    var s = model.Submeshes[i];
                    if (s.ClothSlot is not (ClothSlotKind.Body or ClothSlotKind.Face or ClothSlotKind.Hair))
                        slot.HiddenSubmeshIndices.Add(i);
                }
            }
        }

        // Quick Category Toggles (Body / Face / Hair / Clothes / Accessories / Weapon)
        var hasBody = model.Submeshes.Any(s => s.ClothSlot == ClothSlotKind.Body);
        var hasFace = model.Submeshes.Any(s => s.ClothSlot == ClothSlotKind.Face);
        var hasHair = model.Submeshes.Any(s => s.ClothSlot == ClothSlotKind.Hair);
        var hasClothes = model.Submeshes.Any(s => s.ClothSlot is ClothSlotKind.Head or ClothSlotKind.Top or ClothSlotKind.Gloves or ClothSlotKind.Bottoms or ClothSlotKind.Shoes);
        var hasAcc = model.Submeshes.Any(s => s.ClothSlot == ClothSlotKind.Accessories);
        var hasWpn = model.Submeshes.Any(s => s.ClothSlot == ClothSlotKind.Weapon);

        var placed = false;
        void DrawSlotToggle(string label, ClothSlotKind[] kinds)
        {
            if (placed) ImGui.SameLine(0, 6f);
            placed = true;
            var vis = kinds.Any(k => _slotVisibility.GetValueOrDefault(k, true));
            if (ImGui.Checkbox($"{label}##grp_{id}_{label}", ref vis))
            {
                foreach (var k in kinds)
                    _slotVisibility[k] = vis;
            }
        }

        if (hasBody) DrawSlotToggle("Body", [ClothSlotKind.Body]);
        if (hasFace) DrawSlotToggle("Face", [ClothSlotKind.Face]);
        if (hasHair) DrawSlotToggle("Hair", [ClothSlotKind.Hair]);
        if (hasClothes || hasAcc || hasWpn)
        {
            placed = false;
            if (hasClothes) DrawSlotToggle("Clothes", [ClothSlotKind.Head, ClothSlotKind.Top, ClothSlotKind.Gloves, ClothSlotKind.Bottoms, ClothSlotKind.Shoes]);
            if (hasAcc) DrawSlotToggle("Acc", [ClothSlotKind.Accessories]);
            if (hasWpn) DrawSlotToggle("Wpn", [ClothSlotKind.Weapon]);
        }

        ImGui.Separator();

        // Group submeshes by Body Anatomy vs Clothes & Gear for Proteus numbering (1.1, 1.2, 2.1, ...)
        if (slot.LastOrderedModelHash != slot.LastModelHash)
        {
            slot.CachedOrderedParts = model.Submeshes
                .Select((sub, origIdx) => (sub, origIdx))
                .OrderBy(x => SlotGroupOrder(x.sub.ClothSlot))
                .ThenBy(x => x.origIdx)
                .ToList();
            slot.LastOrderedModelHash = slot.LastModelHash;
        }
        var ordered = slot.CachedOrderedParts;

        var groupMap = new Dictionary<ClothSlotKind, int>();
        var countInGroup = new Dictionary<int, int>();
        var nextGroup = 1;
        var drawList = ImGui.GetWindowDrawList();
        var drawnBodyHeader = false;
        var drawnClothesHeader = false;

        foreach (var (sub, origIdx) in ordered)
        {
            var isBodySection = sub.ClothSlot is ClothSlotKind.Body or ClothSlotKind.Face or ClothSlotKind.Hair;
            if (isBodySection && !drawnBodyHeader)
            {
                drawnBodyHeader = true;
                ImGui.TextColored(new Vector4(0.55f, 0.85f, 1f, 1f), "BODY");
            }
            else if (!isBodySection && !drawnClothesHeader)
            {
                drawnClothesHeader = true;
                if (drawnBodyHeader) ImGui.Separator();
                ImGui.TextColored(new Vector4(0.98f, 0.78f, 0.38f, 1f), "GEAR & CLOTHES");
            }

            if (!groupMap.TryGetValue(sub.ClothSlot, out var gNum))
            {
                gNum = nextGroup++;
                groupMap[sub.ClothSlot] = gNum;
            }
            var subNum = countInGroup.TryGetValue(gNum, out var cur) ? cur + 1 : 1;
            countInGroup[gNum] = subNum;
            var code = $"{gNum}.{subNum}";

            var slotEnabled = _slotVisibility.GetValueOrDefault(sub.ClothSlot, true);
            var visible = slotEnabled && !slot.HiddenSubmeshIndices.Contains(origIdx);
            if (ImGui.Checkbox($"##vis_{id}_{origIdx}", ref visible))
            {
                if (visible)
                {
                    _slotVisibility[sub.ClothSlot] = true;
                    slot.HiddenSubmeshIndices.Remove(origIdx);
                }
                else
                {
                    slot.HiddenSubmeshIndices.Add(origIdx);
                }
            }

            var isBoneLinked = connectedSubmeshes.Contains(origIdx);
            var isSelected = slot.SelectedSubmeshIdx == origIdx;

            ImGui.SameLine(0, 6f);
            var swatchPos = ImGui.GetCursorScreenPos();
            var radius = 6.0f;
            var center = swatchPos + new Vector2(radius, ImGui.GetFrameHeight() * 0.5f);
            var abgr = SkinnedPreviewMesh.SampleSwatchAbgr(sub.Texture);
            drawList.AddCircleFilled(center, radius, abgr, 16);
            drawList.AddCircle(center, radius, isBoneLinked ? 0xFF38A5F8u : 0x66FFFFFFu, 16, isBoneLinked ? 1.8f : 1f);
            ImGui.Dummy(new Vector2(radius * 2f + 4f, ImGui.GetFrameHeight()));

            ImGui.SameLine(0, 4f);
            var slotTag = SlotShortLabel(sub.ClothSlot);
            var matShort = !string.IsNullOrWhiteSpace(sub.MaterialName) && !sub.MaterialName.StartsWith("material_", StringComparison.OrdinalIgnoreCase)
                ? sub.MaterialName
                : sub.Name;
            var displayName = !string.IsNullOrWhiteSpace(sub.DisplayPartTag) &&
                              !string.Equals(sub.DisplayPartTag, matShort, StringComparison.OrdinalIgnoreCase)
                ? $"{sub.DisplayPartTag} · {matShort}"
                : matShort;
            var linkTag = isBoneLinked ? " *" : string.Empty;
            var rowLabel = $"{code} [{slotTag}] {displayName}{linkTag}";

            if (!visible)
                ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(0.52f, 0.56f, 0.64f, 1f));
            else if (isBoneLinked)
                ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(1.0f, 0.80f, 0.34f, 1f));

            if (ImGui.Selectable($"{rowLabel}##sel_{id}_{origIdx}", isSelected))
                slot.SelectedSubmeshIdx = origIdx;

            if (!visible || isBoneLinked)
                ImGui.PopStyleColor();

            if (ImGui.IsItemHovered())
                ImGui.SetTooltip($"{displayName}\nSlot: {slotTag}  |  Triangles: {sub.Indices.Length / 3:N0}{(isBoneLinked ? "\nLinked to selected bone" : string.Empty)}");
        }

        ImGui.EndChild();
    }

    private static string SlotShortLabel(ClothSlotKind slot) => slot switch
    {
        ClothSlotKind.Body => "Body",
        ClothSlotKind.Face => "Face",
        ClothSlotKind.Hair => "Hair",
        ClothSlotKind.Head => "Head",
        ClothSlotKind.Top => "Top",
        ClothSlotKind.Gloves => "Hands",
        ClothSlotKind.Bottoms => "Legs",
        ClothSlotKind.Shoes => "Feet",
        ClothSlotKind.Weapon => "Wpn",
        ClothSlotKind.Accessories => "Acc",
        _ => "Part",
    };

    private static int SlotGroupOrder(ClothSlotKind slot) => slot switch
    {
        ClothSlotKind.Body => 1,
        ClothSlotKind.Face => 2,
        ClothSlotKind.Hair => 3,
        ClothSlotKind.Head => 4,
        ClothSlotKind.Top => 5,
        ClothSlotKind.Gloves => 6,
        ClothSlotKind.Bottoms => 7,
        ClothSlotKind.Shoes => 8,
        ClothSlotKind.Accessories => 9,
        ClothSlotKind.Weapon => 10,
        _ => 11,
    };

    private static void HoverTooltip(string text)
    {
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(text);
    }

    private static Vector3 ComputeSnapshotBoundsCenter(Dictionary<string, Vector3> worldBones)
    {
        if (worldBones.Count == 0)
            return new Vector3(0f, 0.92f, 0f);
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        foreach (var p in worldBones.Values)
        {
            min = Vector3.Min(min, p);
            max = Vector3.Max(max, p);
        }
        return (min + max) * 0.5f;
    }

    private static long ComputeRulesDigest(IReadOnlyList<BoneInjectionRule> rules)
    {
        unchecked
        {
            long h = 19 + rules.Count * 401L;
            for (var i = 0; i < rules.Count; i++)
            {
                var r = rules[i];
                h = h * 31 + StringComparer.OrdinalIgnoreCase.GetHashCode(r.BoneName);
                h = h * 31 + (r.Enabled ? 1 : 0);
                h = h * 31 + (r.SyncChildren ? 1 : 0);
                h = h * 31 + r.LiveTranslation.GetHashCode();
                h = h * 31 + r.LiveRotationDeg.GetHashCode();
                h = h * 31 + r.LiveScale.GetHashCode();
                h = h * 31 + r.ProxyWeight.GetHashCode();
            }
            return h;
        }
    }

    private string BuildRenderHash(
        string poseHash,
        int rw,
        int rh,
        HashSet<int> hiddenSubmeshes,
        int selectedSubmeshIdx,
        int connectedCount)
    {
        var sb = new StringBuilder(192);
        sb.Append(poseHash).Append('|')
          .Append(rw).Append('x').Append(rh).Append('|')
          .Append((int)RenderMode).Append('|')
          .Append(selectedSubmeshIdx).Append('|')
          .Append(connectedCount).Append('|')
          .Append(_yawDeg.ToString("F2")).Append(',')
          .Append(_pitchDeg.ToString("F2")).Append(',')
          .Append(_zoom.ToString("F2")).Append(',')
          .Append(_panOffset.X.ToString("F3")).Append(',')
          .Append(_panOffset.Y.ToString("F3")).Append('|');

        foreach (var kv in _slotVisibility)
            sb.Append(kv.Value ? '1' : '0');

        sb.Append('|');
        foreach (var idx in hiddenSubmeshes.OrderBy(x => x))
            sb.Append(idx).Append(',');

        return sb.ToString();
    }

    private (Vector2 Screen, float Depth) ProjectToCanvas(
        Vector3 worldPos,
        Vector3 boundsCenter,
        float boundsRadius,
        Vector2 canvasPos,
        Vector2 canvasSize,
        int rw,
        int rh)
    {
        var center = boundsCenter + new Vector3(_panOffset.X, _panOffset.Y, 0f);
        var radius = MathF.Max(0.45f, boundsRadius);
        var camDist = radius * 2.75f;
        var focal = MathF.Min(rw, rh) * 0.92f * _zoom * (1.25f / MathF.Max(0.45f, radius)) * (camDist / 2.75f);

        var p = worldPos - center;
        var yawRad = _yawDeg * (MathF.PI / 180f);
        var pitchRad = _pitchDeg * (MathF.PI / 180f);

        var cosY = MathF.Cos(yawRad);
        var sinY = MathF.Sin(yawRad);
        var x1 = p.X * cosY - p.Z * sinY;
        var z1 = p.X * sinY + p.Z * cosY;

        var cosP = MathF.Cos(pitchRad);
        var sinP = MathF.Sin(pitchRad);
        var y2 = p.Y * cosP - z1 * sinP;
        var z2 = p.Y * sinP + z1 * cosP;

        var depth = MathF.Max(0.25f, camDist - z2);
        var scale = focal / depth;

        var tx = rw * 0.5f + x1 * scale;
        var ty = rh * 0.52f - y2 * scale;

        var sx = canvasPos.X + (tx / rw) * canvasSize.X;
        var sy = canvasPos.Y + (ty / rh) * canvasSize.Y;
        return (new Vector2(sx, sy), depth);
    }

    private static BodyModProportionPreset? ResolveProfileKitPreset(string? kitName)
    {
        if (string.IsNullOrWhiteSpace(kitName) || string.Equals(kitName, "Auto", StringComparison.OrdinalIgnoreCase))
            return null;
        return kitName.Trim().ToLowerInvariant() switch
        {
            "yas" or "yas (female)" => BodyModProportionPreset.Yas,
            "tbse" or "tbse (male)" => BodyModProportionPreset.Tbse,
            "bibo+" or "bibo" => BodyModProportionPreset.BiboPlus,
            "ivcs2" or "ivcs" => BodyModProportionPreset.Ivcs2,
            "gen3" => BodyModProportionPreset.Gen3,
            "vanilla" or "native" => BodyModProportionPreset.Native,
            _ => null,
        };
    }

    public void Dispose()
    {
        foreach (var slot in _slots.Values)
            slot.Dispose();
        _slots.Clear();
    }
}
