using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using BoneForge.Api;
using BoneForge.Models;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.Havok.Animation.Rig;
using FFXIVClientStructs.Havok.Common.Base.Math.QsTransform;
using ControlCameraManager = FFXIVClientStructs.FFXIV.Client.Game.Control.CameraManager;
using CSGameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;
using CSGameObjectManager = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObjectManager;
using RenderCamera = FFXIVClientStructs.FFXIV.Client.Graphics.Render.Camera;
using SceneCamera = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Camera;
using SceneCameraManager = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CameraManager;

namespace BoneForge.Runtime;

/// <summary>
/// Miscellaneous cutscene fix runtime:
/// Automatically focuses static cutscene camera frames onto the speaking actor's live scaled face
/// (accounting for Penumbra height mods, Customize+ profiles/bones/n_root, and BoneForge scaling)
/// while smoothing the pan from Point A to Point B over the configured duration.
/// Automatically yields whenever the camera itself is moving/panning/zooming.
/// </summary>
public sealed unsafe class CutsceneCameraFaceFocusRuntime : IDisposable
{
    private const string CameraSceneUpdateSignature =
        "48 ?? ?? ?? ?? ?? 48 81 EC ?? ?? ?? ?? F6 81 F0 ?? ?? ?? ?? 48 8B ??";

    private const string CameraMatrixLoadSignature =
        "E8 ?? ?? ?? ?? 48 8B 93 90 02 ?? ?? 48 8D 4C 24 40";

    [UnmanagedFunctionPointer(CallingConvention.ThisCall)]
    private delegate nint CameraSceneUpdateDelegate(SceneCamera* gsc);

    [UnmanagedFunctionPointer(CallingConvention.ThisCall)]
    private delegate void CameraMatrixLoadDelegate(RenderCamera* camera, nint viewMatrixPtr);

    private enum CameraShotState
    {
        HardCut,
        Moving,
        StaticOrSlowZoom,
    }

    private struct SimTransform
    {
        public Vector3 Pos;
        public Quaternion Rot;
        public Vector3 Scale;
    }

    private readonly record struct ActorScaledBounds(
        Vector3 BottomWorld,
        Vector3 WaistWorld,
        Vector3 ChestWorld,
        Vector3 FaceWorld,
        Vector3 TopWorld,
        float ScaleX);

    private sealed class RenderedFaceCalibration
    {
        public nint ActorAddress;
        public Vector3 BaseWorldBottom;
        public Vector3 RenderedWorldBottom;
        public Vector3 BaseWorldWaist;
        public Vector3 RenderedWorldWaist;
        public Vector3 BaseWorldChest;
        public Vector3 RenderedWorldChest;
        public Vector3 BaseWorldFace;
        public Vector3 RenderedWorldFace;
        public Vector3 BaseWorldTop;
        public Vector3 RenderedWorldTop;
        public Vector3 WorldScaleOffset;
        public long CapturedTickMs;
    }

    private sealed class ActorBoneMapCacheEntry
    {
        public long TimestampMs;
        public long ProfilesRevision;
        public IReadOnlyDictionary<string, CustomizePlusBoneTransform>? Bones;
    }

    private readonly Configuration _config;
    private readonly IClientState _clientState;
    private readonly ICondition _condition;
    private readonly IObjectTable _objectTable;
    private readonly ISigScanner _sigScanner;
    private readonly IGameInteropProvider _gameInterop;
    private readonly SkeletonService _skeletonService;
    private readonly CustomizePlusIpc _cplusIpc;
    private readonly CustomizePlusAssignmentRuntime _customizePlusRuntime;
    private readonly PenumbraGlamourerIpc _penumbraGlamourerIpc;
    private readonly IPluginLog _log;

    private Hook<CameraSceneUpdateDelegate>? _cameraSceneUpdateHook;
    private CameraMatrixLoadDelegate? _cameraMatrixLoad;
    private bool _disposed;

    // Frame timing & camera motion detection (evaluated exclusively against untouched vanilla camera values)
    private long _lastTimestamp;
    private bool _hasPrevRaw;
    private Vector3 _prevRawPos;
    private Vector3 _prevRawForward;
    private float _prevRawFoV;
    private Vector3 _anchorRawPos;
    private Vector3 _anchorRawForward;
    private float _anchorRawFoV;
    private bool _isCameraMoving;
    private int _consecutiveMovingFrames;
    private float _staticStableSeconds;

    private float _lastFrameDefaultFocusDist = 3.0f;

    // Speaker & continuous critically-damped angular spring state
    private string _activeSpeakerKey = string.Empty;
    private nint _activeSpeakerActorAddress;
    private nint _activeSpeakerDrawPtr;
    private float _lingerMissingSeconds;
    private int _lastDialogueCharCount;
    private bool _hasSettledOnActiveSpeaker;

    private bool _hasCurrentAim;
    private bool _returningToVanilla;
    private Vector3 _currentSmoothedDir = Vector3.UnitZ;
    private Vector3 _angularVelocity;
    private bool _hasLockedTarget;
    private Vector3 _lockedTargetDir = Vector3.UnitZ;
    private float _lockedDesiredDist = 3.0f;
    private Vector3 _lockedCamPos;
    private float _lockedTanHalfV;
    private bool _lockedHasCalib;
    private bool _hasLastWrittenView;
    private Matrix4x4 _lastWrittenViewMatrix;
    private Matrix4x4 _lastVanillaViewMatrix;

    // Ground-truth post-render calibration, Step 1 Penumbra base snapshot, & short-lived Customize+ bone map cache
    private readonly Dictionary<nint, RenderedFaceCalibration> _renderedCalibByDrawPtr = [];
    private readonly Dictionary<nint, (Vector3 DrawPos, Vector3 DrawScale)> _penumbraBaseTransformByDrawPtr = [];
    private readonly Dictionary<nint, ActorBoneMapCacheEntry> _actorBoneCacheByDrawPtr = [];

    // Cinematic camera scene tracking & hysteresis (main render thread only)
    private readonly HashSet<string> _cinematicIncludedKeys = new(StringComparer.Ordinal);
    private readonly List<SpeakerCandidate> _cinematicSceneSubjects = [];
    private readonly List<(ushort ObjIdx, SpeakerCandidate Candidate)> _cinematicRawSubjects = [];
    private readonly HashSet<ushort> _cinematicHiddenParents = [];
    private readonly List<CinematicSubjectBox> _cinematicCandidateBoxes = [];
    private readonly List<float> _cinematicYawSamples = [];
    private readonly List<float> _cinematicPitchSamples = [];

    // Reusable simulation buffers (zero per-frame heap allocation on main render thread)
    private SimTransform[] _simBase0 = [];
    private SimTransform[] _simEdited0 = [];
    private bool[] _simHasEdit0 = [];
    private CustomizePlusBoneTransform[] _simEdits0 = [];
    private List<int>[] _simChildren0 = [];
    private readonly List<int> _simTopoOrder0 = [];
    private readonly Queue<int> _simBfsQueue = new();
    private readonly Queue<int> _simPropQueue = new();

    private SimTransform[] _simBase1 = [];
    private SimTransform[] _simEdited1 = [];
    private bool[] _simHasEdit1 = [];
    private CustomizePlusBoneTransform[] _simEdits1 = [];
    private List<int>[] _simChildren1 = [];
    private readonly List<int> _simTopoOrder1 = [];

    private static readonly string[] LeftEyeBoneCandidates = ["j_f_eye_l", "j_f_dm_eye_l", "j_f_hitomi_l"];
    private static readonly string[] RightEyeBoneCandidates = ["j_f_eye_r", "j_f_dm_eye_r", "j_f_hitomi_r"];
    private static readonly string[] NoseBoneCandidates = ["j_f_hana", "j_f_dm_hana"];
    private static readonly string[] HeadBoneCandidates = ["j_kao"];
    private static readonly string[] NeckBoneCandidates = ["j_kubi"];
    private static readonly string[] ChestBoneCandidates = ["j_sebo_b", "j_sebo_a", "j_sebo_c", "j_kosi"];
    private static readonly string[] WaistBoneCandidates = ["j_kosi", "n_hara", "j_sebo_a"];
    private static readonly string[] FootBoneCandidates =
        ["j_asi_e_l", "j_asi_e_r", "j_asi_d_l", "j_asi_d_r", "j_asi_c_l", "j_asi_c_r", "j_asi_b_l", "j_asi_b_r"];
    private static readonly string[] EarCrownBoneCandidates =
        ["j_mimi_l", "j_mimi_r", "j_zerc_a_l", "j_zerc_a_r", "j_kami_a", "j_kami_b"];

    public CutsceneCameraFaceFocusRuntime(
        Configuration config,
        IClientState clientState,
        ICondition condition,
        IObjectTable objectTable,
        ISigScanner sigScanner,
        IGameInteropProvider gameInterop,
        SkeletonService skeletonService,
        CustomizePlusIpc cplusIpc,
        CustomizePlusAssignmentRuntime customizePlusRuntime,
        PenumbraGlamourerIpc penumbraGlamourerIpc,
        IPluginLog log)
    {
        _config = config;
        _clientState = clientState;
        _condition = condition;
        _objectTable = objectTable;
        _sigScanner = sigScanner;
        _gameInterop = gameInterop;
        _skeletonService = skeletonService;
        _cplusIpc = cplusIpc;
        _customizePlusRuntime = customizePlusRuntime;
        _penumbraGlamourerIpc = penumbraGlamourerIpc;
        _log = log;

        _cplusIpc.LiveProfilesChanged += OnLiveProfilesChanged;
        TryInitializeHooks();
    }

    private void OnLiveProfilesChanged(Guid? _) => _actorBoneCacheByDrawPtr.Clear();

    private void TryInitializeHooks()
    {
        try
        {
            if (!_sigScanner.TryScanText(CameraSceneUpdateSignature, out var sceneUpdateAddr) || sceneUpdateAddr == nint.Zero)
            {
                _log.Warning("CutsceneCameraFaceFocusRuntime: CameraSceneUpdate signature not found; cutscene face focus disabled.");
                return;
            }

            if (_sigScanner.TryScanText(CameraMatrixLoadSignature, out var matrixLoadAddr) && matrixLoadAddr != nint.Zero)
                _cameraMatrixLoad = Marshal.GetDelegateForFunctionPointer<CameraMatrixLoadDelegate>(matrixLoadAddr);

            _cameraSceneUpdateHook = _gameInterop.HookFromAddress<CameraSceneUpdateDelegate>(sceneUpdateAddr, CameraSceneUpdateDetour);
            _cameraSceneUpdateHook.Enable();
        }
        catch (Exception ex)
        {
            _log.Warning($"CutsceneCameraFaceFocusRuntime: Failed to initialize camera hooks ({ex.Message}).");
        }
    }

    private nint CameraSceneUpdateDetour(SceneCamera* gsc)
    {
        var ret = _cameraSceneUpdateHook!.Original(gsc);
        if (_disposed || gsc == null || !_config.EnableCutsceneSpeakerFaceFocus)
        {
            if (_hasPrevRaw || _hasCurrentAim)
                ResetState();
            return ret;
        }

        try
        {
            var sceneCamMgr = SceneCameraManager.Instance();
            if (sceneCamMgr == null || sceneCamMgr->CurrentCamera != gsc || gsc->RenderCamera == null)
                return ret;

            if (!IsCutsceneActive())
            {
                if (_hasPrevRaw || _hasCurrentAim)
                    ResetState();
                return ret;
            }

            var rawView = (Matrix4x4)gsc->ViewMatrix;
            if (_hasLastWrittenView && MatricesNearlyEqual(rawView, _lastWrittenViewMatrix))
            {
                rawView = _lastVanillaViewMatrix;
            }
            else
            {
                _lastVanillaViewMatrix = rawView;
                _hasLastWrittenView = false;
            }

            rawView.M44 = 1f;
            if (!TryExtractCameraBasis(gsc, rawView, out var rawPos, out var rawForward, out var rawUp, out var defaultFocusDist))
            {
                ResetState();
                return ret;
            }

            ExtractVanillaFrustum(gsc, rawForward, rawUp, out var rawRight, out var rawTrueUp, out var tanHalfV, out var tanHalfH);

            var rawFoV = gsc->RenderCamera->FoV;
            var dt = ComputeDeltaSeconds();

            var shotState = UpdateStaticFrameDetector(rawPos, rawForward, rawFoV, dt);
            _lastFrameDefaultFocusDist = defaultFocusDist;

            if (shotState == CameraShotState.HardCut)
                return ret;

            // When the camera starts moving/panning on the same shot without a hard cut, smoothly pan
            // back to vanilla instead of snapping/cutting back to default position.
            if (shotState == CameraShotState.Moving)
            {
                ClearActiveSpeakerOnly();
                if (!_hasCurrentAim)
                    return ret;

                _returningToVanilla = true;

                var returnDir = AdvanceSmoothPan(rawForward, rawForward, dt, forceSmoothReturn: true);
                if (IsNearlyAligned(returnDir, rawForward, 0.0009f) && _angularVelocity.LengthSquared() < 0.002f)
                {
                    _hasCurrentAim = false;
                    _angularVelocity = Vector3.Zero;
                    _returningToVanilla = false;
                    RestoreVanillaViewMatrixIfLeftDirty(gsc);
                    return ret;
                }

                ApplyLookDirectionToSceneCamera(gsc, rawPos, returnDir, rawUp, defaultFocusDist);
                return ret;
            }

            // Static or slow-zoom frame: resolve speaking humanoid or linger smoothly once they stop speaking.
            var resolved = false;
            var desiredDir = rawForward;
            var desiredDist = defaultFocusDist;

            if (_staticStableSeconds >= 0.04f)
            {
                resolved = TryResolveSpeakingFrameDirection(
                    rawPos, rawForward, rawUp, rawRight, rawTrueUp, tanHalfV, tanHalfH, dt,
                    out desiredDir, out desiredDist);
            }

            if (!resolved && !_hasCurrentAim)
                return ret;

            if (!resolved)
            {
                _returningToVanilla = true;
                desiredDir = rawForward;
                desiredDist = defaultFocusDist;
            }
            else
            {
                _returningToVanilla = false;
            }

            var smoothedDir = AdvanceSmoothPan(
                desiredDir,
                rawForward,
                dt,
                forceSmoothReturn: _returningToVanilla);

            if (!resolved && IsNearlyAligned(smoothedDir, rawForward, 0.0008f) && _angularVelocity.LengthSquared() < 0.002f)
            {
                _hasCurrentAim = false;
                _angularVelocity = Vector3.Zero;
                _returningToVanilla = false;
                RestoreVanillaViewMatrixIfLeftDirty(gsc);
                return ret;
            }

            ApplyLookDirectionToSceneCamera(gsc, rawPos, smoothedDir, rawUp, desiredDist);
        }
        catch
        {
            // Never disrupt native camera updates.
        }

        return ret;
    }

    /// <summary>
    /// Captures the true rendered speaker bounds at the end of RenderManager.Render
    /// (after Customize+ OnRender AND BoneForge BeforeRender have both run, BEFORE AfterRender restores
    /// DirectFallback transforms). This provides an exact ground-truth calibration even when unsaved
    /// Customize+ Template Editor sliders or external posers alter the skeleton after CameraSceneUpdate.
    /// </summary>
    public void CaptureRenderedFacesAfterRender()
    {
        if (_disposed || !_config.EnableCutsceneSpeakerFaceFocus || _activeSpeakerActorAddress == nint.Zero)
            return;

        try
        {
            var gom = CSGameObjectManager.Instance();
            if (gom == null)
                return;

            var sorted = gom->Objects.IndexSorted;
            CSGameObject* matchedObj = null;
            for (var i = 0; i < sorted.Length; i++)
            {
                var candidate = sorted[i].Value;
                if (candidate != null && (nint)candidate == _activeSpeakerActorAddress)
                {
                    matchedObj = candidate;
                    break;
                }
            }

            if (matchedObj == null || matchedObj->RenderFlags != 0 || !matchedObj->IsCharacter())
                return;

            var drawObj = matchedObj->DrawObject;
            if (drawObj == null || drawObj->GetObjectType() != ObjectType.CharacterBase)
                return;

            var charaBase = (CharacterBase*)drawObj;
            if (!IsActorHumanForCameraFocus(matchedObj, charaBase))
                return;

            var cbPtr = (nint)charaBase;
            if (!TryReadLiveRenderedBounds(matchedObj, charaBase, out var renderedBounds))
                return;

            var penumbraBaseOverride = _penumbraBaseTransformByDrawPtr.TryGetValue(cbPtr, out var preRec)
                ? preRec
                : ((Vector3 DrawPos, Vector3 DrawScale)?)null;
            var activeBones = ResolveActiveBoneMapForActor(matchedObj, charaBase);

            if (!TryComputeBaseBoundsFromLocalPoseOnly(matchedObj, charaBase, activeBones, out var baseBounds, penumbraBaseOverride))
                return;

            var now = Environment.TickCount64;
            if (_renderedCalibByDrawPtr.Count > 32)
                _renderedCalibByDrawPtr.Clear();

            _renderedCalibByDrawPtr[cbPtr] = new RenderedFaceCalibration
            {
                ActorAddress = (nint)matchedObj,
                BaseWorldBottom = baseBounds.BottomWorld,
                RenderedWorldBottom = renderedBounds.BottomWorld,
                BaseWorldWaist = baseBounds.WaistWorld,
                RenderedWorldWaist = renderedBounds.WaistWorld,
                BaseWorldChest = baseBounds.ChestWorld,
                RenderedWorldChest = renderedBounds.ChestWorld,
                BaseWorldFace = baseBounds.FaceWorld,
                RenderedWorldFace = renderedBounds.FaceWorld,
                BaseWorldTop = baseBounds.TopWorld,
                RenderedWorldTop = renderedBounds.TopWorld,
                WorldScaleOffset = renderedBounds.FaceWorld - baseBounds.FaceWorld,
                CapturedTickMs = now,
            };
        }
        catch
        {
            // Never disrupt post-render restoration.
        }
    }

    private bool IsCutsceneActive()
    {
        if (!_clientState.IsLoggedIn || _clientState.IsGPosing || _condition[ConditionFlag.CreatingCharacter])
            return false;

        if (_condition[ConditionFlag.OccupiedInCutSceneEvent] ||
            _condition[ConditionFlag.WatchingCutscene] ||
            _condition[ConditionFlag.WatchingCutscene78])
        {
            return true;
        }

        var controlCam = ControlCameraManager.Instance();
        return controlCam != null && controlCam->ActiveCameraIndex == 1;
    }

    private float ComputeDeltaSeconds()
    {
        var now = Stopwatch.GetTimestamp();
        if (_lastTimestamp == 0)
        {
            _lastTimestamp = now;
            return 1f / 60f;
        }

        var dt = (float)(now - _lastTimestamp) / Stopwatch.Frequency;
        _lastTimestamp = now;
        return Math.Clamp(dt, 0.0001f, 0.1f);
    }

    private CameraShotState UpdateStaticFrameDetector(Vector3 rawPos, Vector3 rawForward, float rawFoV, float dt)
    {
        if (!_hasPrevRaw)
        {
            _hasPrevRaw = true;
            _prevRawPos = rawPos;
            _prevRawForward = rawForward;
            _prevRawFoV = rawFoV;
            _anchorRawPos = rawPos;
            _anchorRawForward = rawForward;
            _anchorRawFoV = rawFoV;
            _isCameraMoving = false;
            _consecutiveMovingFrames = 0;
            _staticStableSeconds = 0f;
            return CameraShotState.StaticOrSlowZoom;
        }

        var stepDelta = rawPos - _prevRawPos;
        var posDelta = stepDelta.Length();
        var angleDelta = AngleBetweenDirections(rawForward, _prevRawForward);
        var fovDelta = MathF.Abs(rawFoV - _prevRawFoV);

        _prevRawPos = rawPos;
        _prevRawForward = rawForward;
        _prevRawFoV = rawFoV;

        // Hard camera cut: discard previous shot state so the new shot starts cleanly from vanilla framing.
        if (posDelta > 0.16f || angleDelta > 0.12f || fovDelta > 0.05f)
        {
            _anchorRawPos = rawPos;
            _anchorRawForward = rawForward;
            _anchorRawFoV = rawFoV;
            _isCameraMoving = false;
            _consecutiveMovingFrames = 0;
            _staticStableSeconds = 0f;
            _lastDialogueCharCount = 0;
            ClearPanAndSpeakerState();
            return CameraShotState.HardCut;
        }

        var invDt = 1f / MathF.Max(dt, 1e-3f);
        var dollyDelta = MathF.Abs(Vector3.Dot(stepDelta, rawForward));
        var lateralDelta = (stepDelta - rawForward * Vector3.Dot(stepDelta, rawForward)).Length();
        var angSpeed = angleDelta * invDt;
        var latSpeed = lateralDelta * invDt;
        var dollySpeed = dollyDelta * invDt;
        var fovSpeed = fovDelta * invDt;

        // Once a moving/panning camera is confirmed, keep yielding cleanly until the camera settles for 0.15s.
        if (_isCameraMoving)
        {
            _anchorRawPos = rawPos;
            _anchorRawForward = rawForward;
            _anchorRawFoV = rawFoV;

            var stillMoving =
                angSpeed > 0.045f ||
                latSpeed > 0.06f ||
                dollySpeed > 0.25f ||
                fovSpeed > 0.03f;

            if (stillMoving)
            {
                _staticStableSeconds = 0f;
                return CameraShotState.Moving;
            }

            _staticStableSeconds = MathF.Min(10f, _staticStableSeconds + dt);
            if (_staticStableSeconds < 0.15f)
                return CameraShotState.Moving;

            _isCameraMoving = false;
            _consecutiveMovingFrames = 0;
            return CameraShotState.StaticOrSlowZoom;
        }

        var anchorDelta = rawPos - _anchorRawPos;
        var anchorLateralDrift = (anchorDelta - _anchorRawForward * Vector3.Dot(anchorDelta, _anchorRawForward)).Length();
        var anchorAngleDrift = AngleBetweenDirections(rawForward, _anchorRawForward);

        // Decaying sliding-window thresholds allow slow cutscene dolly/FoV zoom-ins (even with slight
        // tracking curvature) to stay smooth without tripping Moving or snapping mid-zoom.
        var exceedsMoveThreshold =
            angSpeed > 0.22f ||
            latSpeed > 0.55f ||
            dollySpeed > 3.5f ||
            fovSpeed > 0.35f ||
            anchorAngleDrift > 0.18f ||
            anchorLateralDrift > 0.35f;

        if (exceedsMoveThreshold)
        {
            _consecutiveMovingFrames++;
            if (_consecutiveMovingFrames >= 6)
            {
                _isCameraMoving = true;
                _anchorRawPos = rawPos;
                _anchorRawForward = rawForward;
                _anchorRawFoV = rawFoV;
                _staticStableSeconds = 0f;
                return CameraShotState.Moving;
            }
        }
        else
        {
            _consecutiveMovingFrames = 0;

            var decayAlpha = 1f - MathF.Exp(-dt * 2.5f);
            _anchorRawPos = Vector3.Lerp(_anchorRawPos, rawPos, decayAlpha);
            var lerpedFwd = Vector3.Lerp(_anchorRawForward, rawForward, decayAlpha);
            if (lerpedFwd.LengthSquared() > 1e-6f)
                _anchorRawForward = Vector3.Normalize(lerpedFwd);
            _anchorRawFoV += (rawFoV - _anchorRawFoV) * decayAlpha;
        }

        _staticStableSeconds = MathF.Min(10f, _staticStableSeconds + dt);
        return CameraShotState.StaticOrSlowZoom;
    }

    private bool TryResolveSpeakingFrameDirection(
        Vector3 camPos,
        Vector3 rawForward,
        Vector3 rawUp,
        Vector3 rawRight,
        Vector3 rawTrueUp,
        float tanHalfV,
        float tanHalfH,
        float dt,
        out Vector3 desiredDir,
        out float desiredDist)
    {
        desiredDir = rawForward;
        desiredDist = _lastFrameDefaultFocusDist;

        ReadDialogueAddons(out var hasTalkBox, out var speakerName, out var hasSubtitle, out var dialogueCharCount);
        if (dialogueCharCount > 0)
            _lastDialogueCharCount = dialogueCharCount;

        var candidate = FindSpeakingActor(
            camPos, rawForward, rawUp, rawRight, rawTrueUp, tanHalfV, tanHalfH,
            hasTalkBox, speakerName, hasSubtitle, out var nonHumanSpeakerDetected);

        if (nonHumanSpeakerDetected)
        {
            _lingerMissingSeconds = 0f;
            ClearActiveSpeakerOnly();
            return false;
        }

        if (candidate is not null)
        {
            _lingerMissingSeconds = 0f;
            var matched = candidate.Value;
            if (!string.Equals(_activeSpeakerKey, matched.SpeakerKey, StringComparison.Ordinal))
            {
                _activeSpeakerKey = matched.SpeakerKey;
                _activeSpeakerActorAddress = matched.ActorAddress;
                _activeSpeakerDrawPtr = matched.DrawPtr;
                _hasLockedTarget = false;
                _lockedHasCalib = false;
                _hasSettledOnActiveSpeaker = false;
                EnsureSpringInitialized(rawForward);
            }
            else
            {
                _activeSpeakerActorAddress = matched.ActorAddress;
                _activeSpeakerDrawPtr = matched.DrawPtr;
            }

            var framed = _config.EnableCutsceneCinematicCamera
                ? ComputeCinematicFramingDirection(
                    camPos, rawForward, rawUp, rawRight, rawTrueUp, tanHalfV, tanHalfH,
                    in matched, _cinematicSceneSubjects, out desiredDir, out desiredDist)
                : ComputeOptimalFramingDirection(
                    camPos, rawForward, rawUp, tanHalfV, matched.Bounds, out desiredDir, out desiredDist);

            if (framed)
            {
                if (IsNearlyAligned(_currentSmoothedDir, desiredDir, 0.045f) && _angularVelocity.LengthSquared() < 0.05f)
                    _hasSettledOnActiveSpeaker = true;

                var hasCalib = _renderedCalibByDrawPtr.ContainsKey(matched.DrawPtr);
                StabilizeTargetDirection(camPos, tanHalfV, hasCalib, ref desiredDir, ref desiredDist);
                return true;
            }
        }

        // Linger smoothly on the last focused humanoid subject when they stop speaking (do not snap back to default).
        if (!string.IsNullOrEmpty(_activeSpeakerKey))
        {
            if (TryGetFreshSpeakerBounds(camPos, rawForward, rawUp, out var lingerBounds))
            {
                var lingerCandidate = new SpeakerCandidate(_activeSpeakerKey, _activeSpeakerActorAddress, _activeSpeakerDrawPtr, lingerBounds);
                if (_config.EnableCutsceneCinematicCamera)
                    CollectCinematicSceneSubjects(camPos, rawForward, rawUp, rawRight, rawTrueUp, tanHalfV, tanHalfH, _activeSpeakerKey, in lingerCandidate);

                var lingerFramed = _config.EnableCutsceneCinematicCamera
                    ? ComputeCinematicFramingDirection(
                        camPos, rawForward, rawUp, rawRight, rawTrueUp, tanHalfV, tanHalfH,
                        in lingerCandidate, _cinematicSceneSubjects, out desiredDir, out desiredDist)
                    : ComputeOptimalFramingDirection(
                        camPos, rawForward, rawUp, tanHalfV, lingerBounds, out desiredDir, out desiredDist);

                if (lingerFramed)
                {
                    _lingerMissingSeconds = 0f;
                    if (IsNearlyAligned(_currentSmoothedDir, desiredDir, 0.045f) && _angularVelocity.LengthSquared() < 0.05f)
                        _hasSettledOnActiveSpeaker = true;

                    var hasCalib = _activeSpeakerDrawPtr != nint.Zero && _renderedCalibByDrawPtr.ContainsKey(_activeSpeakerDrawPtr);
                    StabilizeTargetDirection(camPos, tanHalfV, hasCalib, ref desiredDir, ref desiredDist);
                    return true;
                }
            }

            if (_hasLockedTarget && _lingerMissingSeconds < 1.5f)
            {
                _lingerMissingSeconds += dt;
                desiredDir = _lockedTargetDir;
                desiredDist = _lockedDesiredDist;
                return true;
            }

            ClearActiveSpeakerOnly();
        }

        return false;
    }

    private void StabilizeTargetDirection(
        Vector3 camPos,
        float tanHalfV,
        bool hasCalib,
        ref Vector3 desiredDir,
        ref float desiredDist)
    {
        if (_config.EnableCutsceneCinematicCamera)
        {
            _hasLockedTarget = true;
            _lockedTargetDir = desiredDir;
            _lockedDesiredDist = desiredDist;
            _lockedCamPos = camPos;
            _lockedTanHalfV = tanHalfV;
            _lockedHasCalib = hasCalib;
            return;
        }

        var isActivelyZooming = Vector3.DistanceSquared(camPos, _lockedCamPos) > 0.00008f ||
                                MathF.Abs(tanHalfV - _lockedTanHalfV) > 0.001f;
        var newlyCalibrated = hasCalib && !_lockedHasCalib;

        if (!_hasLockedTarget ||
            isActivelyZooming ||
            newlyCalibrated ||
            AngleBetweenDirections(_lockedTargetDir, desiredDir) > 0.045f)
        {
            _hasLockedTarget = true;
            _lockedTargetDir = desiredDir;
            _lockedDesiredDist = desiredDist;
            _lockedCamPos = camPos;
            _lockedTanHalfV = tanHalfV;
            _lockedHasCalib = hasCalib;
            return;
        }

        desiredDir = _lockedTargetDir;
        desiredDist = _lockedDesiredDist;
    }

    private float GetEffectivePanSeconds(bool forceSmoothReturn)
    {
        float sec;
        if (_config.EnableCutsceneDynamicPanTime)
        {
            var t = Math.Clamp((_lastDialogueCharCount - 8) / 210f, 0f, 1f);
            sec = Math.Clamp(0.65f + t * (10.00f - 0.65f), 0.65f, 10.00f);
        }
        else
        {
            sec = Math.Clamp(_config.CutsceneSpeakerFaceFocusPanSeconds, 0f, 10f);
        }

        if (_config.EnableCutsceneCinematicCamera && _hasSettledOnActiveSpeaker && !forceSmoothReturn)
            sec = MathF.Min(sec, 1.35f);

        return forceSmoothReturn ? MathF.Max(sec, 0.75f) : sec;
    }

    private void EnsureSpringInitialized(Vector3 fromDirection)
    {
        if (_hasCurrentAim)
            return;

        _currentSmoothedDir = Vector3.Normalize(fromDirection);
        _angularVelocity = Vector3.Zero;
        _hasCurrentAim = true;
    }

    private Vector3 AdvanceSmoothPan(Vector3 desiredDir, Vector3 rawForward, float dt, bool forceSmoothReturn)
    {
        desiredDir = Vector3.Normalize(desiredDir);

        if (!_hasCurrentAim)
            EnsureSpringInitialized(rawForward);

        var activeDuration = GetEffectivePanSeconds(forceSmoothReturn);
        if (activeDuration <= 0.001f)
        {
            _currentSmoothedDir = desiredDir;
            _angularVelocity = Vector3.Zero;
            return desiredDir;
        }

        // Critically-damped 2nd-order spherical spring (C1 continuous across target switches, zero overshoot).
        var smoothDuration = Math.Clamp(activeDuration, 0.08f, 10.0f);
        var omega = 6.5f / smoothDuration;

        var current = Vector3.Normalize(_currentSmoothedDir);
        var angle = AngleBetweenDirections(current, desiredDir);
        if (angle < 0.0005f && (_angularVelocity.LengthSquared() < 0.001f || angle < 0.00015f))
        {
            _currentSmoothedDir = desiredDir;
            _angularVelocity = Vector3.Zero;
            return desiredDir;
        }

        _angularVelocity -= current * Vector3.Dot(_angularVelocity, current);

        Vector3 errVec;
        if (angle > 1e-6f)
        {
            var cross = Vector3.Cross(current, desiredDir);
            var crossLenSq = cross.LengthSquared();
            Vector3 tangentToTarget;
            if (crossLenSq > 1e-10f)
            {
                var rotAxis = cross / MathF.Sqrt(crossLenSq);
                tangentToTarget = Vector3.Normalize(Vector3.Cross(rotAxis, current));
            }
            else
            {
                tangentToTarget = MathF.Abs(current.Y) < 0.9f
                    ? Vector3.Normalize(Vector3.Cross(current, Vector3.UnitY))
                    : Vector3.Normalize(Vector3.Cross(current, Vector3.UnitX));
            }
            errVec = -angle * tangentToTarget;
        }
        else
        {
            errVec = Vector3.Zero;
        }

        var exp = MathF.Exp(-omega * dt);
        var temp = (_angularVelocity + omega * errVec) * dt;
        var nextVel = (_angularVelocity - omega * temp) * exp;
        var nextErr = (errVec + temp) * exp;
        var deltaTangent = nextErr - errVec;

        var stepAngle = deltaTangent.Length();
        var nextDir = current;
        if (stepAngle > 1e-6f)
        {
            var stepAxis = Vector3.Cross(current, deltaTangent / stepAngle);
            var stepAxisLenSq = stepAxis.LengthSquared();
            if (stepAxisLenSq > 1e-10f)
            {
                var q = Quaternion.CreateFromAxisAngle(stepAxis / MathF.Sqrt(stepAxisLenSq), stepAngle);
                nextDir = Vector3.Normalize(Vector3.Transform(current, q));
                nextVel = Vector3.Transform(nextVel, q);
            }
        }

        nextVel -= nextDir * Vector3.Dot(nextVel, nextDir);
        _currentSmoothedDir = nextDir;
        _angularVelocity = nextVel;
        return nextDir;
    }

    private readonly record struct CinematicSubjectBox(
        string SpeakerKey,
        float RelYaw,
        float PitchMidBody,
        float YawMin,
        float YawMax,
        float PitchMin,
        float PitchMax,
        float ScoreWeight);

    private bool ComputeCinematicFramingDirection(
        Vector3 camPos,
        Vector3 rawForward,
        Vector3 rawUp,
        Vector3 rawRight,
        Vector3 rawTrueUp,
        float tanHalfV,
        float tanHalfH,
        in SpeakerCandidate primary,
        IReadOnlyList<SpeakerCandidate> allSubjects,
        out Vector3 desiredDir,
        out float desiredDist)
    {
        _ = rawTrueUp;
        if (!ComputeOptimalFramingDirection(camPos, rawForward, rawUp, tanHalfV, primary.Bounds, out var soloDir, out desiredDist))
        {
            desiredDir = rawForward;
            return false;
        }

        if (allSubjects.Count <= 1)
        {
            _cinematicIncludedKeys.Clear();
            _cinematicIncludedKeys.Add(primary.SpeakerKey);
            desiredDir = soloDir;
            return true;
        }

        var horizonUp = rawUp.LengthSquared() > 1e-6f ? Vector3.Normalize(rawUp) : Vector3.UnitY;
        var baseRightCandidate = rawRight.LengthSquared() > 1e-6f
            ? rawRight - horizonUp * Vector3.Dot(rawRight, horizonUp)
            : Vector3.Cross(rawForward, horizonUp);
        if (baseRightCandidate.LengthSquared() < 1e-6f)
            baseRightCandidate = Vector3.Cross(MathF.Abs(horizonUp.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitZ, horizonUp);
        var baseRight = Vector3.Normalize(baseRightCandidate);
        var baseFwd = Vector3.Cross(horizonUp, baseRight);
        if (Vector3.Dot(baseFwd, rawForward) < 0f)
            baseFwd = -baseFwd;
        baseFwd = Vector3.Normalize(baseFwd);

        float AngleDiff(float a, float b)
        {
            var d = a - b;
            while (d > MathF.PI) d -= 2f * MathF.PI;
            while (d < -MathF.PI) d += 2f * MathF.PI;
            return d;
        }

        void ProjectAngles(Vector3 worldPt, out float yaw, out float pitch, out float fwdDist)
        {
            var rel = worldPt - camPos;
            var x = Vector3.Dot(rel, baseRight);
            var z = Vector3.Dot(rel, baseFwd);
            var y = Vector3.Dot(rel, horizonUp);
            var horizLen = MathF.Sqrt(x * x + z * z);
            yaw = MathF.Atan2(x, z);
            pitch = MathF.Atan2(y, MathF.Max(0.05f, horizLen));
            fwdDist = z;
        }

        var soloSx = Vector3.Dot(soloDir, baseRight);
        var soloSz = Vector3.Dot(soloDir, baseFwd);
        var soloYaw = MathF.Atan2(soloSx, soloSz);
        var soloPitch = MathF.Atan2(Vector3.Dot(soloDir, horizonUp), MathF.Max(0.05f, MathF.Sqrt(soloSx * soloSx + soloSz * soloSz)));

        var safeTanHalfV = Math.Clamp(tanHalfV, 0.04f, 4.0f);
        var safeTanHalfH = Math.Clamp(tanHalfH, 0.04f, 6.0f);
        var halfFovH = MathF.Atan(0.88f * safeTanHalfH);
        var halfFovV = MathF.Atan(0.86f * safeTanHalfV);

        ProjectAngles(primary.Bounds.FaceWorld, out var pYaw, out var pPitchFace, out _);
        ProjectAngles(primary.Bounds.ChestWorld, out _, out var pPitchChest, out _);
        ProjectAngles(primary.Bounds.WaistWorld, out _, out var pPitchWaist, out var pWaistFwd);
        ProjectAngles(primary.Bounds.BottomWorld, out _, out var pPitchBottom, out var pBottomFwd);
        ProjectAngles(primary.Bounds.TopWorld, out _, out var pPitchTop, out _);

        var pFaceDist = MathF.Max(0.3f, Vector3.Distance(camPos, primary.Bounds.FaceWorld));
        var pHeadPadYaw = MathF.Min(0.20f, MathF.Atan((0.30f * MathF.Max(0.25f, MathF.Abs(primary.Bounds.ScaleX))) / pFaceDist));
        var maxYawShift = MathF.Max(0.04f, 0.84f * halfFovH - pHeadPadYaw);
        var pYawMin = -maxYawShift;
        var pYawMax = +maxYawShift;

        var pEffectiveTop = MathF.Min(MathF.Max(pPitchTop, pPitchFace), pPitchFace + halfFovV * 0.96f);
        pEffectiveTop = MathF.Max(pEffectiveTop, pPitchFace + 0.01f);

        var pBottomReachable = pBottomFwd > 0.08f && pPitchBottom >= -1.48f && pPitchBottom < pEffectiveTop;
        var pWaistReachable = pWaistFwd > 0.08f && pPitchWaist >= -1.48f && pPitchWaist < pEffectiveTop;

        float pLowAnchor;
        if (pBottomReachable && (pEffectiveTop - pPitchBottom) <= 2f * halfFovV)
            pLowAnchor = pPitchBottom;
        else if (pWaistReachable && (pEffectiveTop - pPitchWaist) <= 2f * halfFovV)
            pLowAnchor = pPitchWaist;
        else if ((pEffectiveTop - pPitchChest) <= 2f * halfFovV)
            pLowAnchor = pPitchChest;
        else
            pLowAnchor = pPitchFace;

        var pPitchMin = Math.Clamp(MathF.Min(pEffectiveTop - halfFovV, soloPitch), -1.45f, 1.45f);
        var pPitchMax = Math.Clamp(MathF.Max(pLowAnchor + halfFovV, soloPitch), pPitchMin, 1.45f);
        var pMidBodyPitch = 0.5f * (pEffectiveTop + (pWaistReachable ? pPitchWaist : pPitchChest));

        _cinematicCandidateBoxes.Clear();
        _cinematicYawSamples.Clear();
        _cinematicPitchSamples.Clear();

        _cinematicYawSamples.Add(0f);
        _cinematicPitchSamples.Add(soloPitch);

        for (var i = 0; i < allSubjects.Count; i++)
        {
            var s = allSubjects[i];
            if (string.Equals(s.SpeakerKey, primary.SpeakerKey, StringComparison.Ordinal))
                continue;

            var sDist = Vector3.Distance(camPos, s.Bounds.FaceWorld);
            if (!float.IsFinite(sDist) || sDist < 0.2f || sDist > 28f)
                continue;

            var interDist = Vector3.Distance(s.Bounds.FaceWorld, primary.Bounds.FaceWorld);
            if (!float.IsFinite(interDist) || interDist > MathF.Max(9.0f, pFaceDist * 1.45f))
                continue;

            ProjectAngles(s.Bounds.FaceWorld, out var sYaw, out var sPitchFace, out var sFaceFwd);
            if (sFaceFwd <= 0.08f)
                continue;

            var sRelYaw = AngleDiff(sYaw, pYaw);
            if (MathF.Abs(sRelYaw) > 1.85f * halfFovH || MathF.Abs(sPitchFace - soloPitch) > 1.75f * halfFovV)
                continue;

            ProjectAngles(s.Bounds.TopWorld, out _, out var sPitchTop, out _);
            ProjectAngles(s.Bounds.ChestWorld, out _, out var sPitchChest, out _);
            ProjectAngles(s.Bounds.WaistWorld, out _, out var sPitchWaist, out var sWaistFwd);

            var sPadYaw = MathF.Min(0.18f, MathF.Atan((0.26f * MathF.Max(0.25f, MathF.Abs(s.Bounds.ScaleX))) / sDist));
            var hyst = _cinematicIncludedKeys.Contains(s.SpeakerKey) ? 0.04f : 0f;

            var yawAllow = MathF.Max(0.04f, 0.85f * halfFovH - sPadYaw) + hyst;
            var syMin = MathF.Max(pYawMin, sRelYaw - yawAllow);
            var syMax = MathF.Min(pYawMax, sRelYaw + yawAllow);
            if (syMin > syMax)
                continue;

            // Scale vertical allowance gently by cos(relYaw) so subjects near left/right screen edges still fit top-to-bottom.
            var edgePerspectiveScale = Math.Clamp(MathF.Cos(MathF.Min(1.0f, MathF.Abs(sRelYaw) * 0.65f)), 0.78f, 1.0f);
            var sHalfV = halfFovV * edgePerspectiveScale + hyst * 0.5f;

            var sEffectiveTop = MathF.Min(MathF.Max(sPitchTop, sPitchFace), sPitchFace + sHalfV * 0.96f);
            sEffectiveTop = MathF.Max(sEffectiveTop, sPitchFace + 0.01f);

            var spTopBound = sEffectiveTop - sHalfV;
            float spMin;
            float spMax;
            var fitsFullTopHalf = false;

            var sWaistReachable = sWaistFwd > 0.08f && sPitchWaist >= -1.48f && sPitchWaist < sEffectiveTop;
            if (sWaistReachable && (sEffectiveTop - sPitchWaist) <= 2f * sHalfV)
            {
                var candMin = MathF.Max(pPitchMin, spTopBound);
                var candMax = MathF.Min(pPitchMax, sPitchWaist + sHalfV);
                if (candMin <= candMax)
                {
                    spMin = candMin;
                    spMax = candMax;
                    fitsFullTopHalf = true;
                }
                else
                {
                    // Fallback to fitting head + chest if waist cannot simultaneously overlap primary.
                    spMin = MathF.Max(pPitchMin, spTopBound);
                    spMax = MathF.Min(pPitchMax, MathF.Min(sPitchChest, sPitchFace - 0.01f) + sHalfV);
                }
            }
            else
            {
                var sChestAnchor = MathF.Min(sPitchChest, sPitchFace - 0.01f);
                spMin = MathF.Max(pPitchMin, spTopBound);
                spMax = MathF.Min(pPitchMax, sChestAnchor + sHalfV);
            }

            if (spMin > spMax)
                continue;

            var sMidBodyPitch = 0.5f * (sEffectiveTop + (fitsFullTopHalf ? sPitchWaist : sPitchChest));
            var weight = 100f +
                         (fitsFullTopHalf ? 22f : 0f) +
                         (hyst > 0f ? 18f : 0f) -
                         MathF.Abs(sRelYaw) * 8f -
                         MathF.Abs(sDist - pFaceDist) * 1.5f;

            _cinematicCandidateBoxes.Add(new CinematicSubjectBox(
                s.SpeakerKey, sRelYaw, sMidBodyPitch, syMin, syMax, spMin, spMax, MathF.Max(10f, weight)));

            _cinematicYawSamples.Add(syMin);
            _cinematicYawSamples.Add(syMax);
            _cinematicYawSamples.Add(0.5f * (syMin + syMax));

            _cinematicPitchSamples.Add(spMin);
            _cinematicPitchSamples.Add(spMax);
            _cinematicPitchSamples.Add(0.5f * (spMin + spMax));
        }

        if (_cinematicCandidateBoxes.Count == 0)
        {
            _cinematicIncludedKeys.Clear();
            _cinematicIncludedKeys.Add(primary.SpeakerKey);
            desiredDir = soloDir;
            return true;
        }

        var bestScore = float.NegativeInfinity;
        var bestGridYaw = 0f;
        var bestGridPitch = soloPitch;

        for (var yi = 0; yi < _cinematicYawSamples.Count; yi++)
        {
            var cy = Math.Clamp(_cinematicYawSamples[yi], pYawMin, pYawMax);
            for (var pi = 0; pi < _cinematicPitchSamples.Count; pi++)
            {
                var cp = Math.Clamp(_cinematicPitchSamples[pi], pPitchMin, pPitchMax);
                var score = 0f;
                for (var bi = 0; bi < _cinematicCandidateBoxes.Count; bi++)
                {
                    var box = _cinematicCandidateBoxes[bi];
                    if (cy >= box.YawMin - 1e-4f && cy <= box.YawMax + 1e-4f &&
                        cp >= box.PitchMin - 1e-4f && cp <= box.PitchMax + 1e-4f)
                    {
                        score += box.ScoreWeight;
                    }
                }

                // Prefer centering closely on the primary speaker when subject counts tie.
                score -= MathF.Abs(cy) * 0.8f + MathF.Abs(cp - soloPitch) * 0.8f;
                if (score > bestScore)
                {
                    bestScore = score;
                    bestGridYaw = cy;
                    bestGridPitch = cp;
                }
            }
        }

        var boxYawLo = pYawMin;
        var boxYawHi = pYawMax;
        var boxPitchLo = pPitchMin;
        var boxPitchHi = pPitchMax;
        var minIncludedYaw = 0f;
        var maxIncludedYaw = 0f;
        var pitchSum = pMidBodyPitch;
        var pitchCount = 1;

        _cinematicIncludedKeys.Clear();
        _cinematicIncludedKeys.Add(primary.SpeakerKey);

        for (var bi = 0; bi < _cinematicCandidateBoxes.Count; bi++)
        {
            var box = _cinematicCandidateBoxes[bi];
            if (bestGridYaw < box.YawMin - 1e-4f || bestGridYaw > box.YawMax + 1e-4f ||
                bestGridPitch < box.PitchMin - 1e-4f || bestGridPitch > box.PitchMax + 1e-4f)
            {
                continue;
            }

            _cinematicIncludedKeys.Add(box.SpeakerKey);
            boxYawLo = MathF.Max(boxYawLo, box.YawMin);
            boxYawHi = MathF.Min(boxYawHi, box.YawMax);
            boxPitchLo = MathF.Max(boxPitchLo, box.PitchMin);
            boxPitchHi = MathF.Min(boxPitchHi, box.PitchMax);

            if (box.RelYaw < minIncludedYaw) minIncludedYaw = box.RelYaw;
            if (box.RelYaw > maxIncludedYaw) maxIncludedYaw = box.RelYaw;
            pitchSum += box.PitchMidBody;
            pitchCount++;
        }

        var balancedYaw = 0.5f * (minIncludedYaw + maxIncludedYaw) * 0.78f;
        var finalRelYaw = boxYawLo <= boxYawHi ? Math.Clamp(balancedYaw, boxYawLo, boxYawHi) : bestGridYaw;

        var avgBodyPitch = pitchSum / pitchCount;
        var intervalMidPitch = 0.5f * (boxPitchLo + boxPitchHi);
        var blendedPitch = soloPitch * 0.55f + avgBodyPitch * 0.25f + intervalMidPitch * 0.20f;
        var finalPitch = boxPitchLo <= boxPitchHi ? Math.Clamp(blendedPitch, boxPitchLo, boxPitchHi) : bestGridPitch;
        finalPitch = Math.Clamp(finalPitch, -1.45f, 1.45f);

        var finalAbsYaw = soloYaw + finalRelYaw;
        var horizDir = baseFwd * MathF.Cos(finalAbsYaw) + baseRight * MathF.Sin(finalAbsYaw);
        desiredDir = Vector3.Normalize(horizDir * MathF.Cos(finalPitch) + horizonUp * MathF.Sin(finalPitch));
        return IsFinite(desiredDir);
    }

    private static bool ComputeOptimalFramingDirection(
        Vector3 camPos,
        Vector3 rawForward,
        Vector3 rawUp,
        float tanHalfV,
        in ActorScaledBounds bounds,
        out Vector3 desiredDir,
        out float desiredDist)
    {
        var horizonUp = rawUp.LengthSquared() > 1e-6f ? Vector3.Normalize(rawUp) : Vector3.UnitY;
        var toFace = bounds.FaceWorld - camPos;
        var toChest = bounds.ChestWorld - camPos;
        var toWaist = bounds.WaistWorld - camPos;
        var toBottom = bounds.BottomWorld - camPos;
        var toTop = bounds.TopWorld - camPos;

        var faceDist = toFace.Length();
        if (faceDist <= 0.05f ||
            !IsFinite(toFace) || !IsFinite(toChest) || !IsFinite(toWaist) || !IsFinite(toBottom) || !IsFinite(toTop))
        {
            desiredDir = rawForward;
            desiredDist = 3.0f;
            return false;
        }

        // Keep horizontal azimuth centered on the subject's live scaled face.
        var toFaceHoriz = toFace - horizonUp * Vector3.Dot(toFace, horizonUp);
        if (toFaceHoriz.LengthSquared() < 1e-5f)
            toFaceHoriz = rawForward - horizonUp * Vector3.Dot(rawForward, horizonUp);
        if (toFaceHoriz.LengthSquared() < 1e-5f)
        {
            desiredDir = toFace / faceDist;
            desiredDist = MathF.Max(0.5f, faceDist);
            return true;
        }

        var horizDir = Vector3.Normalize(toFaceHoriz);

        static float ComputeProjElev(Vector3 rel, Vector3 horiz, Vector3 up, float fallbackElev)
        {
            var fwd = Vector3.Dot(rel, horiz);
            var h = Vector3.Dot(rel, up);
            return fwd > 0.05f ? MathF.Atan2(h, fwd) : fallbackElev;
        }

        var faceFwd = MathF.Max(0.05f, Vector3.Dot(toFace, horizDir));
        var elevFace = MathF.Atan2(Vector3.Dot(toFace, horizonUp), faceFwd);
        var elevChest = ComputeProjElev(toChest, horizDir, horizonUp, elevFace - 0.35f);
        var elevWaist = ComputeProjElev(toWaist, horizDir, horizonUp, elevFace - 0.65f);
        var elevBottom = ComputeProjElev(toBottom, horizDir, horizonUp, elevFace - 1.48f);
        var elevTop = ComputeProjElev(toTop, horizDir, horizonUp, elevFace + 0.14f);

        var chestToFaceElev = MathF.Max(0.02f, elevFace - elevChest);
        var maxReasonableCrown = elevFace + MathF.Max(0.12f, chestToFaceElev * 1.15f);
        var elevHeadTop = Math.Clamp(MathF.Max(elevTop, elevFace), elevFace + 0.01f, maxReasonableCrown);

        var safeTanHalfV = Math.Clamp(tanHalfV, 0.04f, 4.0f);
        // Reserve ~7% breathing margin top/bottom so the crown/ears and chest/waist never clip the screen border
        // while keeping the entire top-half of the subject inside the frame (both looking up and looking down).
        var edgeMargin = MathF.Atan(0.86f * safeTanHalfV);
        var fitBudget = 2f * edgeMargin;

        // Only clamp crown height in extreme macro close-ups where head top exceeds nearly half the frame above eyes.
        var effectiveHeadTop = MathF.Min(elevHeadTop, elevFace + edgeMargin * 0.96f);
        effectiveHeadTop = MathF.Max(effectiveHeadTop, elevFace + 0.01f);

        var bottomReachable = Vector3.Dot(toBottom, horizDir) > 0.08f && elevBottom >= -1.48f && elevBottom < effectiveHeadTop;
        var waistReachable = Vector3.Dot(toWaist, horizDir) > 0.08f && elevWaist >= -1.48f && elevWaist < effectiveHeadTop;
        var chestReachable = Vector3.Dot(toChest, horizDir) > 0.08f && elevChest >= -1.48f && elevChest < effectiveHeadTop;

        var bodySpan = bottomReachable ? (effectiveHeadTop - elevBottom) : float.PositiveInfinity;
        var topHalfSpan = waistReachable ? (effectiveHeadTop - elevWaist) : float.PositiveInfinity;
        var headChestSpan = chestReachable ? (effectiveHeadTop - elevChest) : float.PositiveInfinity;

        float desiredPitch;
        if (bodySpan <= fitBudget)
        {
            // Whole scaled subject fits vertically: center feet-to-crown inside the frame.
            desiredPitch = 0.5f * (elevBottom + effectiveHeadTop);
        }
        else if (topHalfSpan <= fitBudget)
        {
            // Full top half (crown + face + chest + waist) fits inside safe margins:
            // keep pitch strictly inside [effectiveHeadTop - edgeMargin, elevWaist + edgeMargin] so neither clips.
            var minSafePitch = effectiveHeadTop - edgeMargin;
            var maxSafePitch = elevWaist + edgeMargin;
            var topHalfMid = 0.5f * (effectiveHeadTop + elevWaist);
            var blendedTopHalf = minSafePitch + (topHalfMid - minSafePitch) * 0.25f;
            desiredPitch = Math.Clamp(blendedTopHalf, minSafePitch, maxSafePitch);
        }
        else if (headChestSpan <= fitBudget)
        {
            // Medium close-up: keep both crown and chest strictly inside the vertical safe margins.
            var minSafePitch = effectiveHeadTop - edgeMargin;
            var maxSafePitch = elevChest + edgeMargin;
            desiredPitch = 0.5f * (minSafePitch + maxSafePitch);
        }
        else
        {
            // Tight macro shot where head + chest exceed full vertical FoV: center between chest and head top
            // while keeping the eyes cleanly visible inside the frame.
            var macroCenter = chestReachable ? 0.5f * (elevChest + effectiveHeadTop) : elevFace;
            desiredPitch = Math.Clamp(macroCenter, elevFace - edgeMargin * 0.85f, elevFace + edgeMargin * 0.85f);
        }

        desiredPitch = Math.Clamp(desiredPitch, -1.48f, 1.48f);
        desiredDir = Vector3.Normalize(horizDir * MathF.Cos(desiredPitch) + horizonUp * MathF.Sin(desiredPitch));
        desiredDist = MathF.Max(0.5f, faceDist);
        return IsFinite(desiredDir);
    }

    private static bool IsActorBoundsInVanillaFrame(
        Vector3 camPos,
        Vector3 rawForward,
        Vector3 rawUp,
        Vector3 rawRight,
        Vector3 rawTrueUp,
        float tanHalfV,
        float tanHalfH,
        in ActorScaledBounds bounds,
        out bool isVerticallyInVanillaFrame,
        bool extendedHorizFollow = false)
    {
        isVerticallyInVanillaFrame = false;

        var horizonUp = rawUp.LengthSquared() > 1e-6f ? Vector3.Normalize(rawUp) : Vector3.UnitY;
        var horizFwdRaw = Vector3.Cross(horizonUp, rawRight);
        var flatFwdFallback = new Vector3(rawForward.X, 0f, rawForward.Z);
        var horizFwd = horizFwdRaw.LengthSquared() > 1e-6f
            ? Vector3.Normalize(horizFwdRaw)
            : Vector3.Normalize(flatFwdFallback.LengthSquared() > 1e-6f ? flatFwdFallback : rawForward);
        if (Vector3.Dot(horizFwd, rawForward) < 0f)
            horizFwd = -horizFwd;

        var anyReachable = false;
        var minNdcX = float.PositiveInfinity;
        var maxNdcX = float.NegativeInfinity;
        var minNdcY = float.PositiveInfinity;
        var maxNdcY = float.NegativeInfinity;
        var hasVanillaDepth = false;
        var closestDepth = float.PositiveInfinity;

        Span<Vector3> samples =
        [
            bounds.BottomWorld,
            bounds.WaistWorld,
            bounds.ChestWorld,
            Vector3.Lerp(bounds.BottomWorld, bounds.TopWorld, 0.25f),
            Vector3.Lerp(bounds.BottomWorld, bounds.TopWorld, 0.50f),
            Vector3.Lerp(bounds.BottomWorld, bounds.TopWorld, 0.75f),
            bounds.FaceWorld,
            bounds.TopWorld,
        ];

        for (var i = 0; i < samples.Length; i++)
        {
            var rel = samples[i] - camPos;
            var horizDepth = Vector3.Dot(rel, horizFwd);
            var depthRaw = Vector3.Dot(rel, rawForward);
            if (horizDepth <= 0.10f)
                continue;

            var elevHeight = Vector3.Dot(rel, horizonUp);
            if (MathF.Abs(MathF.Atan2(elevHeight, horizDepth)) > 1.48f)
                continue;

            anyReachable = true;

            var pannedDepth = MathF.Sqrt(horizDepth * horizDepth + elevHeight * elevHeight);
            if (pannedDepth < closestDepth)
                closestDepth = pannedDepth;

            var x = Vector3.Dot(rel, rawRight);
            var ndcX = x / (pannedDepth * tanHalfH);
            if (ndcX < minNdcX) minNdcX = ndcX;
            if (ndcX > maxNdcX) maxNdcX = ndcX;

            if (depthRaw > 0.10f)
            {
                hasVanillaDepth = true;
                var yRaw = Vector3.Dot(rel, rawTrueUp);
                var ndcY = yRaw / (depthRaw * tanHalfV);
                if (ndcY < minNdcY) minNdcY = ndcY;
                if (ndcY > maxNdcY) maxNdcY = ndcY;
            }
        }

        if (!anyReachable)
            return false;

        // Allow subtle shoulder width at horizontal edges while rejecting off-screen actors far left/right.
        // In Cinematic mode, allow wider horizontal margin when tracking an already-active moving speaker.
        var bodyPadX = MathF.Min(0.16f, (0.28f * MathF.Max(0.25f, MathF.Abs(bounds.ScaleX))) / (closestDepth * tanHalfH));
        var horizLimit = (extendedHorizFollow ? 1.48f : 0.98f) + bodyPadX;
        if (maxNdcX < -horizLimit || minNdcX > horizLimit)
            return false;

        // Ensure face itself isn't far off-screen horizontally using pitch-invariant planar depth
        // so tall/short subjects far above or below vanilla gaze still pass for vertical up/down panning.
        var faceRel = bounds.FaceWorld - camPos;
        var faceHorizDepth = Vector3.Dot(faceRel, horizFwd);
        if (faceHorizDepth > 0.10f)
        {
            var faceElevHeight = Vector3.Dot(faceRel, horizonUp);
            if (MathF.Abs(MathF.Atan2(faceElevHeight, faceHorizDepth)) > 1.48f)
                return false;

            var facePannedDepth = MathF.Sqrt(faceHorizDepth * faceHorizDepth + faceElevHeight * faceElevHeight);
            var faceNdcX = Vector3.Dot(faceRel, rawRight) / (facePannedDepth * tanHalfH);
            if (MathF.Abs(faceNdcX) > horizLimit)
                return false;
        }

        isVerticallyInVanillaFrame = hasVanillaDepth && maxNdcY >= -1.04f && minNdcY <= 1.04f;
        return true;
    }

    private readonly record struct SpeakerCandidate(
        string SpeakerKey,
        nint ActorAddress,
        nint DrawPtr,
        ActorScaledBounds Bounds);

    private void CollectCinematicSceneSubjects(
        Vector3 camPos,
        Vector3 rawForward,
        Vector3 rawUp,
        Vector3 rawRight,
        Vector3 rawTrueUp,
        float tanHalfV,
        float tanHalfH,
        string primaryKey,
        in SpeakerCandidate primaryCandidate)
    {
        _cinematicSceneSubjects.Clear();
        _cinematicRawSubjects.Clear();
        _cinematicHiddenParents.Clear();

        var gom = CSGameObjectManager.Instance();
        if (gom == null)
        {
            _cinematicSceneSubjects.Add(primaryCandidate);
            return;
        }

        var sorted = gom->Objects.IndexSorted;
        for (var i = 0; i < sorted.Length; i++)
        {
            var csObj = sorted[i].Value;
            if (csObj == null || !csObj->IsCharacter() || csObj->RenderFlags != 0)
                continue;

            var drawObj = csObj->DrawObject;
            if (drawObj == null || drawObj->GetObjectType() != ObjectType.CharacterBase)
                continue;

            var charaBase = (CharacterBase*)drawObj;
            if (!IsActorHumanForCameraFocus(csObj, charaBase))
                continue;

            var objIdx = csObj->ObjectIndex;
            if (objIdx is >= 200 and < 240)
            {
                var pIdx = ResolveCutsceneParentIndex(objIdx);
                if (pIdx >= 0 && pIdx < 200)
                    _cinematicHiddenParents.Add((ushort)pIdx);
            }

            if (!TryResolveActualScaledBoundsWorld(csObj, charaBase, out var bounds))
                continue;

            var key = $"0x{(nint)csObj:X}:{objIdx}:{(nint)charaBase->Skeleton:X}";
            var isPrimary = string.Equals(key, primaryKey, StringComparison.Ordinal);
            if (!isPrimary && !IsActorBoundsInVanillaFrame(camPos, rawForward, rawUp, rawRight, rawTrueUp, tanHalfV, tanHalfH, in bounds, out _, extendedHorizFollow: true))
                continue;

            _cinematicRawSubjects.Add((objIdx, new SpeakerCandidate(key, (nint)csObj, (nint)charaBase, bounds)));
        }

        var hasPrimary = false;
        for (var i = 0; i < _cinematicRawSubjects.Count; i++)
        {
            var (objIdx, cand) = _cinematicRawSubjects[i];
            var isPrimary = string.Equals(cand.SpeakerKey, primaryKey, StringComparison.Ordinal);
            if (!isPrimary && objIdx < 200 && _cinematicHiddenParents.Contains(objIdx))
                continue;

            _cinematicSceneSubjects.Add(cand);
            if (isPrimary)
                hasPrimary = true;
        }

        if (!hasPrimary)
            _cinematicSceneSubjects.Add(primaryCandidate);
    }

    private SpeakerCandidate? FindSpeakingActor(
        Vector3 camPos,
        Vector3 rawForward,
        Vector3 rawUp,
        Vector3 rawRight,
        Vector3 rawTrueUp,
        float tanHalfV,
        float tanHalfH,
        bool hasTalkBox,
        string speakerName,
        bool hasSubtitle,
        out bool nonHumanSpeakerDetected)
    {
        nonHumanSpeakerDetected = false;
        _cinematicSceneSubjects.Clear();
        _cinematicRawSubjects.Clear();
        _cinematicHiddenParents.Clear();

        var gom = CSGameObjectManager.Instance();
        if (gom == null)
            return null;

        var hasNamedSpeaker = hasTalkBox && !string.IsNullOrEmpty(speakerName) && !IsUnknownSpeakerName(speakerName);
        var requireActiveLips = !hasNamedSpeaker;

        if (!hasTalkBox && !hasSubtitle)
            requireActiveLips = true;

        SpeakerCandidate? best = null;
        var bestScore = float.NegativeInfinity;
        var matchedNonHumanSpeaker = false;
        var anyHumanLipSync = false;
        var anyNonHumanLipSync = false;

        SpeakerCandidate? centerFallback = null;
        var bestCenterScore = float.PositiveInfinity;

        var sorted = gom->Objects.IndexSorted;
        for (var i = 0; i < sorted.Length; i++)
        {
            var csObj = sorted[i].Value;
            if (csObj == null || !csObj->IsCharacter())
                continue;

            if (csObj->RenderFlags != 0)
                continue;

            var drawObj = csObj->DrawObject;
            if (drawObj == null || drawObj->GetObjectType() != ObjectType.CharacterBase)
                continue;

            var chara = (Character*)csObj;
            var charaBase = (CharacterBase*)drawObj;
            var isLipsPlaying = IsCharacterLipSyncActive(chara);

            // Ignore camera panning when the speaking subject is a Demi-Human or Monster (non-regular NPC),
            // and never choose non-human models as an off-screen center fallback.
            if (!IsActorHumanForCameraFocus(csObj, charaBase))
            {
                if (isLipsPlaying)
                    anyNonHumanLipSync = true;

                if (hasNamedSpeaker)
                {
                    var nonHumanName = ReadActorNameWithParentFallbackSafe(csObj, gom);
                    if (!string.IsNullOrEmpty(nonHumanName) &&
                        (string.Equals(nonHumanName, speakerName, StringComparison.OrdinalIgnoreCase) ||
                         nonHumanName.Contains(speakerName, StringComparison.OrdinalIgnoreCase) ||
                         speakerName.Contains(nonHumanName, StringComparison.OrdinalIgnoreCase)))
                    {
                        matchedNonHumanSpeaker = true;
                    }
                }
                continue;
            }

            if (isLipsPlaying)
                anyHumanLipSync = true;

            var objIdx = csObj->ObjectIndex;
            if (objIdx is >= 200 and < 240)
            {
                var pIdx = ResolveCutsceneParentIndex(objIdx);
                if (pIdx >= 0 && pIdx < 200)
                    _cinematicHiddenParents.Add((ushort)pIdx);
            }

            if (!TryResolveActualScaledBoundsWorld(csObj, charaBase, out var bounds))
                continue;

            var candidateKey = $"0x{(nint)csObj:X}:{objIdx}:{(nint)charaBase->Skeleton:X}";
            var isActiveFollowTarget = _config.EnableCutsceneCinematicCamera &&
                                       string.Equals(candidateKey, _activeSpeakerKey, StringComparison.Ordinal);

            if (!IsActorBoundsInVanillaFrame(
                    camPos, rawForward, rawUp, rawRight, rawTrueUp, tanHalfV, tanHalfH,
                    in bounds, out var isVerticallyInFrame,
                    extendedHorizFollow: isActiveFollowTarget || _config.EnableCutsceneCinematicCamera))
            {
                continue;
            }

            var actorCandidate = new SpeakerCandidate(candidateKey, (nint)csObj, (nint)charaBase, bounds);
            if (_config.EnableCutsceneCinematicCamera)
                _cinematicRawSubjects.Add((objIdx, actorCandidate));

            // Strict vanilla check for choosing fallback / non-followed candidates when Cinematic mode widens horizontal sweep.
            var inStrictVanillaFrame = !isActiveFollowTarget && _config.EnableCutsceneCinematicCamera
                ? IsActorBoundsInVanillaFrame(camPos, rawForward, rawUp, rawRight, rawTrueUp, tanHalfV, tanHalfH, in bounds, out _)
                : true;

            // Track closest humanoid in frame (distance + screen-center proximity) for silent stationary shots
            // or fallback when the named speaker is off-screen.
            if (inStrictVanillaFrame)
            {
                var focusCenter = Vector3.Lerp(bounds.ChestWorld, bounds.FaceWorld, 0.5f);
                var relCenter = focusCenter - camPos;
                var depthRawCenter = Vector3.Dot(relCenter, rawForward);
                var upRawCenter = Vector3.Dot(relCenter, rawTrueUp);
                var pannedDepthCenter = MathF.Sqrt(MathF.Max(0.0225f, depthRawCenter * depthRawCenter + upRawCenter * upRawCenter));
                if (pannedDepthCenter > 0.12f)
                {
                    var ndcX = Vector3.Dot(relCenter, rawRight) / (pannedDepthCenter * tanHalfH);
                    var ndcY = upRawCenter / (MathF.Max(0.15f, depthRawCenter > 0.15f ? depthRawCenter : pannedDepthCenter) * tanHalfV);
                    var camDist = relCenter.Length();
                    var centerScore = ndcX * ndcX + 0.14f * ndcY * ndcY + MathF.Min(camDist, 25f) * 0.06f;
                    if (!isVerticallyInFrame)
                        centerScore += 0.25f;
                    if (objIdx is >= 200 and < 240)
                        centerScore -= 0.08f;
                    if (string.Equals(candidateKey, _activeSpeakerKey, StringComparison.Ordinal))
                        centerScore -= 0.06f;

                    if (centerScore < bestCenterScore)
                    {
                        bestCenterScore = centerScore;
                        centerFallback = actorCandidate;
                    }
                }
            }

            if (requireActiveLips && !isLipsPlaying)
                continue;

            var score = 0f;

            if (isVerticallyInFrame)
                score += 200f;

            if (objIdx is >= 200 and < 240)
                score += 1500f;

            if (isLipsPlaying)
                score += 2200f;

            var actorName = ReadActorNameWithParentFallbackSafe(csObj, gom);
            if (hasNamedSpeaker)
            {
                if (!string.IsNullOrEmpty(actorName))
                {
                    if (string.Equals(actorName, speakerName, StringComparison.OrdinalIgnoreCase))
                        score += 10000f;
                    else if (actorName.Contains(speakerName, StringComparison.OrdinalIgnoreCase) ||
                             speakerName.Contains(actorName, StringComparison.OrdinalIgnoreCase))
                        score += 4500f;
                    else
                        continue;
                }
                else
                {
                    if (!isLipsPlaying)
                        continue;
                }
            }
            else if (!inStrictVanillaFrame)
            {
                continue;
            }

            // Favor characters horizontally near the camera's vanilla XZ gaze axis so height scaling never penalizes.
            var toFace = bounds.FaceWorld - camPos;
            var flatCamToFace = new Vector2(toFace.X, toFace.Z);
            var flatRawFwd = new Vector2(rawForward.X, rawForward.Z);
            if (flatCamToFace.LengthSquared() > 1e-4f && flatRawFwd.LengthSquared() > 1e-4f)
            {
                var horizAlign = Vector2.Dot(Vector2.Normalize(flatCamToFace), Vector2.Normalize(flatRawFwd));
                score += horizAlign * 600f;
            }

            var dist = MathF.Max(0.25f, toFace.Length());
            score -= MathF.Min(dist, 40f) * 8f;

            if (string.Equals(candidateKey, _activeSpeakerKey, StringComparison.Ordinal))
                score += 250f;

            if (score > bestScore)
            {
                bestScore = score;
                best = actorCandidate;
            }
        }

        if (hasNamedSpeaker && bestScore < 4000f)
            best = null;

        // Ignore camera panning when the active speaker is a Demi-Human or Monster.
        if (best is null && (matchedNonHumanSpeaker || (anyNonHumanLipSync && !anyHumanLipSync)))
        {
            nonHumanSpeakerDetected = true;
            return null;
        }

        // When no specific humanoid speaker matched (including stationary shots where no one is talking),
        // focus the closest humanoid subject inside the frame.
        if (best is null)
            best = centerFallback;

        if (_config.EnableCutsceneCinematicCamera && best is { } chosen)
        {
            for (var i = 0; i < _cinematicRawSubjects.Count; i++)
            {
                var (objIdx, cand) = _cinematicRawSubjects[i];
                if (!string.Equals(cand.SpeakerKey, chosen.SpeakerKey, StringComparison.Ordinal) &&
                    objIdx < 200 &&
                    _cinematicHiddenParents.Contains(objIdx))
                {
                    continue;
                }

                _cinematicSceneSubjects.Add(cand);
            }
        }

        return best;
    }

    private static bool IsActorHumanForCameraFocus(CSGameObject* csObj, CharacterBase* charaBase)
    {
        if (csObj == null || charaBase == null)
            return false;

        if (charaBase->GetModelType() != CharacterBase.ModelType.Human)
            return false;

        var kind = (Dalamud.Game.ClientState.Objects.Enums.ObjectKind)(byte)csObj->ObjectKind;
        return kind is not (
            Dalamud.Game.ClientState.Objects.Enums.ObjectKind.Mount or
            Dalamud.Game.ClientState.Objects.Enums.ObjectKind.FollowMount or
            Dalamud.Game.ClientState.Objects.Enums.ObjectKind.Companion or
            Dalamud.Game.ClientState.Objects.Enums.ObjectKind.Ornament);
    }

    private bool TryGetFreshSpeakerBounds(Vector3 camPos, Vector3 rawForward, Vector3 rawUp, out ActorScaledBounds bounds)
    {
        bounds = default;
        if (_activeSpeakerActorAddress == nint.Zero)
            return false;

        var gom = CSGameObjectManager.Instance();
        if (gom == null)
            return false;

        var sorted = gom->Objects.IndexSorted;
        for (var i = 0; i < sorted.Length; i++)
        {
            var csObj = sorted[i].Value;
            if (csObj == null || (nint)csObj != _activeSpeakerActorAddress)
                continue;

            if (csObj->RenderFlags != 0 || !csObj->IsCharacter())
                return false;

            var drawObj = csObj->DrawObject;
            if (drawObj == null || drawObj->GetObjectType() != ObjectType.CharacterBase)
                return false;

            var charaBase = (CharacterBase*)drawObj;
            if (!IsActorHumanForCameraFocus(csObj, charaBase))
                return false;

            if (!TryResolveActualScaledBoundsWorld(csObj, charaBase, out bounds))
                return false;

            var horizonUp = rawUp.LengthSquared() > 1e-6f ? Vector3.Normalize(rawUp) : Vector3.UnitY;
            var toFace = bounds.FaceWorld - camPos;
            var toFaceHoriz = toFace - horizonUp * Vector3.Dot(toFace, horizonUp);
            var rawFwdHoriz = rawForward - horizonUp * Vector3.Dot(rawForward, horizonUp);

            if (_config.EnableCutsceneCinematicCamera && toFace.LengthSquared() < 900f)
            {
                if ((_hasCurrentAim && Vector3.Dot(toFace, _currentSmoothedDir) > 0.05f) ||
                    Vector3.Dot(toFace, rawForward) > -0.25f)
                {
                    return true;
                }
            }

            return Vector3.Dot(toFace, rawForward) > 0.05f ||
                   Vector3.Dot(bounds.BottomWorld - camPos, rawForward) > 0.05f ||
                   (rawFwdHoriz.LengthSquared() > 1e-5f && Vector3.Dot(toFaceHoriz, Vector3.Normalize(rawFwdHoriz)) > 0.10f) ||
                   (_hasCurrentAim && Vector3.Dot(toFace, _currentSmoothedDir) > 0.05f);
        }

        return false;
    }

    private string ReadActorNameWithParentFallbackSafe(CSGameObject* csObj, CSGameObjectManager* gom)
    {
        var name = ReadSingleActorNameSafe(csObj);
        if (!string.IsNullOrEmpty(name))
            return name;

        var objIdx = csObj->ObjectIndex;
        if (objIdx is >= 200 and < 240)
        {
            var parentIdx = ResolveCutsceneParentIndex(objIdx);
            if (parentIdx >= 0 && parentIdx < 200)
            {
                var sorted = gom->Objects.IndexSorted;
                for (var i = 0; i < sorted.Length; i++)
                {
                    var p = sorted[i].Value;
                    if (p != null && p->ObjectIndex == parentIdx)
                    {
                        var pName = ReadSingleActorNameSafe(p);
                        if (!string.IsNullOrEmpty(pName))
                            return pName;
                    }
                }
            }
        }

        return string.Empty;
    }

    private string ReadSingleActorNameSafe(CSGameObject* csObj)
    {
        try
        {
            var raw = csObj->NameString;
            if (!string.IsNullOrWhiteSpace(raw))
                return raw.Trim();
        }
        catch
        {
            // Ignore malformed string buffers.
        }

        var objIdx = csObj->ObjectIndex;
        if (objIdx < _objectTable.Length)
        {
            var obj = _objectTable[objIdx];
            if (obj is not null && obj.Address == (nint)csObj)
            {
                var t = obj.Name.TextValue;
                if (!string.IsNullOrWhiteSpace(t))
                    return t.Trim();
            }
        }

        return string.Empty;
    }

    private int ResolveCutsceneParentIndex(ushort objIndex)
    {
        if (objIndex < 200)
            return -1;

        var pIdx = _penumbraGlamourerIpc.GetCutsceneParentIndex(objIndex);
        if (pIdx >= 0)
            return pIdx;

        return _cplusIpc.TryGetCutsceneParentIndex(objIndex, out var cpIdx) && cpIdx >= 0
            ? cpIdx
            : -1;
    }

    private static bool IsCharacterLipSyncActive(Character* chara)
    {
        if (chara == null)
            return false;

        if (chara->Timeline.LipsOverride != 0)
            return true;

        var ids = chara->Timeline.TimelineSequencer.TimelineIds;
        return ids.Length > 7 && ids[7] != 0;
    }

    private static void ReadDialogueAddons(
        out bool hasTalkBox,
        out string speakerName,
        out bool hasSubtitle,
        out int dialogueCharCount)
    {
        hasTalkBox = false;
        speakerName = string.Empty;
        hasSubtitle = false;
        dialogueCharCount = 0;

        var mgr = RaptureAtkUnitManager.Instance();
        if (mgr == null)
            return;

        var talkUnit = mgr->GetAddonByName("Talk", 1);
        if (talkUnit != null && talkUnit->IsVisible)
        {
            var talk = (AddonTalk*)talkUnit;
            var nameVisible = talk->AtkTextNode220 != null && talk->AtkTextNode220->AtkResNode.IsVisible();
            var bodyVisible = talk->AtkTextNode228 != null && talk->AtkTextNode228->AtkResNode.IsVisible();
            if (nameVisible || bodyVisible)
            {
                hasTalkBox = true;
                if (nameVisible && talk->AtkTextNode220->NodeText.Length > 1)
                {
                    var span = talk->AtkTextNode220->NodeText.AsSpan();
                    speakerName = SeString.Parse(span).TextValue.Trim();
                }

                if (bodyVisible && talk->AtkTextNode228->NodeText.Length > 1)
                {
                    var bodySpan = talk->AtkTextNode228->NodeText.AsSpan();
                    var len = SeString.Parse(bodySpan).TextValue.Trim().Length;
                    if (len > dialogueCharCount)
                        dialogueCharCount = len;
                }
            }
        }

        var subUnit = mgr->GetAddonByName("TalkSubtitle", 1);
        if (subUnit != null && subUnit->IsVisible)
        {
            var sub = (AddonTalkSubtitle*)subUnit;
            if (!sub->IsShowSuppressed && sub->SubtitleText.Length > 1)
            {
                hasSubtitle = true;
                var subSpan = sub->SubtitleText.AsSpan();
                var len = SeString.Parse(subSpan).TextValue.Trim().Length;
                if (len > dialogueCharCount)
                    dialogueCharCount = len;
            }
        }
    }

    private static bool IsUnknownSpeakerName(string name)
        => string.IsNullOrWhiteSpace(name) ||
           name == "???" ||
           name == "？？？";

    /// <summary>
    /// Resolves the speaking actor's ACTUAL scaled world bounds (bottom of feet, live face, and crown),
    /// combining untouched LocalPose + active Customize+/BoneForge hierarchy simulation (0-frame lag)
    /// AND live post-render ModelPose calibration (handles unsaved Customize+ Template Editor / external posers).
    /// </summary>
    private bool TryResolveActualScaledBoundsWorld(
        CSGameObject* csObj,
        CharacterBase* charaBase,
        out ActorScaledBounds bounds)
    {
        bounds = default;
        if (csObj == null || charaBase == null)
            return false;

        var cbPtr = (nint)charaBase;
        var activeBones = ResolveActiveBoneMapForActor(csObj, charaBase);

        var hasSim = TryComputeSimulatedActorBounds(csObj, charaBase, activeBones, out var baseBounds, out var simBounds);
        if (!hasSim)
            return TryReadLiveRenderedBounds(csObj, charaBase, out bounds);

        // Cross-check with ground-truth post-render capture from the immediately preceding render pass.
        if (_renderedCalibByDrawPtr.TryGetValue(cbPtr, out var calib) &&
            calib.ActorAddress == (nint)csObj &&
            Environment.TickCount64 - calib.CapturedTickMs <= 250)
        {
            var simFaceDelta = simBounds.FaceWorld - baseBounds.FaceWorld;
            var calibFaceDelta = calib.WorldScaleOffset;
            var simTopDelta = simBounds.TopWorld - baseBounds.TopWorld;
            var calibTopDelta = calib.RenderedWorldTop - calib.BaseWorldTop;
            var simChestDelta = simBounds.ChestWorld - baseBounds.ChestWorld;
            var calibChestDelta = calib.RenderedWorldChest - calib.BaseWorldChest;
            var simWaistDelta = simBounds.WaistWorld - baseBounds.WaistWorld;
            var calibWaistDelta = calib.RenderedWorldWaist - calib.BaseWorldWaist;
            var simBottomDelta = simBounds.BottomWorld - baseBounds.BottomWorld;
            var calibBottomDelta = calib.RenderedWorldBottom - calib.BaseWorldBottom;

            var maxDeltaSq = MathF.Max(
                MathF.Max(Vector3.DistanceSquared(calibFaceDelta, simFaceDelta), Vector3.DistanceSquared(calibTopDelta, simTopDelta)),
                MathF.Max(
                    MathF.Max(Vector3.DistanceSquared(calibChestDelta, simChestDelta), Vector3.DistanceSquared(calibWaistDelta, simWaistDelta)),
                    Vector3.DistanceSquared(calibBottomDelta, simBottomDelta)));

            // If live rendering showed a meaningful extra scaling/offset not yet captured by the simulated map
            // (e.g. unsaved live edits in Customize+ editor, or an external posing tool like Brio/Ktisis),
            // apply the calibrated world deltas directly on top of the current frame's animated base bounds.
            if (maxDeltaSq > 0.00025f)
            {
                var calBottom = baseBounds.BottomWorld + calibBottomDelta;
                var calWaist = baseBounds.WaistWorld + calibWaistDelta;
                var calChest = baseBounds.ChestWorld + calibChestDelta;
                var calFace = baseBounds.FaceWorld + calibFaceDelta;
                var calTop = baseBounds.TopWorld + calibTopDelta;
                if (IsFinite(calBottom) && IsFinite(calWaist) && IsFinite(calChest) && IsFinite(calFace) && IsFinite(calTop))
                {
                    bounds = new ActorScaledBounds(calBottom, calWaist, calChest, calFace, calTop, simBounds.ScaleX);
                    return true;
                }
            }
        }

        bounds = simBounds;
        return IsFinite(bounds.BottomWorld) && IsFinite(bounds.WaistWorld) && IsFinite(bounds.ChestWorld) && IsFinite(bounds.FaceWorld) && IsFinite(bounds.TopWorld);
    }

    private IReadOnlyDictionary<string, CustomizePlusBoneTransform>? ResolveActiveBoneMapForActor(
        CSGameObject* csObj,
        CharacterBase* charaBase)
    {
        var cbPtr = (nint)charaBase;
        var objIdx = csObj->ObjectIndex;

        // 1. BoneForge active runtime assignment / direct Havok fallback (always up to date in memory)
        if (_customizePlusRuntime.TryGetAppliedBoneMapForActor(cbPtr, objIdx, out var bfBones) &&
            bfBones is not null && bfBones.Count > 0)
        {
            return bfBones;
        }

        // 2. Customize+ IPC active profile (cached briefly per DrawObject to avoid per-frame IPC chatter)
        if (!_cplusIpc.IsAvailable)
            return null;

        var now = Environment.TickCount64;
        var profRev = _cplusIpc.ProfilesRevision;
        if (_actorBoneCacheByDrawPtr.TryGetValue(cbPtr, out var cached) &&
            cached.ProfilesRevision == profRev &&
            now - cached.TimestampMs < 200)
        {
            return cached.Bones;
        }

        IReadOnlyDictionary<string, CustomizePlusBoneTransform>? resolved = null;
        var activePid = _cplusIpc.GetActiveProfileId(objIdx);
        if ((activePid is null || activePid.Value == Guid.Empty) && objIdx >= 200)
        {
            var parentIdx = ResolveCutsceneParentIndex(objIdx);
            if (parentIdx >= 0 && parentIdx < 200)
                activePid = _cplusIpc.GetActiveProfileId((ushort)parentIdx);
        }

        if (activePid is { } pid && pid != Guid.Empty)
            resolved = _cplusIpc.GetSavedProfileBoneMap(pid);

        if (_actorBoneCacheByDrawPtr.Count > 64)
            _actorBoneCacheByDrawPtr.Clear();

        _actorBoneCacheByDrawPtr[cbPtr] = new ActorBoneMapCacheEntry
        {
            TimestampMs = now,
            ProfilesRevision = profRev,
            Bones = resolved,
        };

        return resolved;
    }

    private bool TryComputeBaseBoundsFromLocalPoseOnly(
        CSGameObject* csObj,
        CharacterBase* charaBase,
        IReadOnlyDictionary<string, CustomizePlusBoneTransform>? boneTransforms,
        out ActorScaledBounds baseBounds,
        (Vector3 DrawPos, Vector3 DrawScale)? penumbraBaseOverride = null)
        => TryComputeSimulatedActorBounds(csObj, charaBase, boneTransforms, out baseBounds, out _, penumbraBaseOverride, recordBaseTransform: false);

    private static void ResolveAppliedAndOriginalCustomize(
        CSGameObject* csObj,
        CharacterBase* charaBase,
        out (byte Tribe, byte Sex, byte Height) applied,
        out (byte Tribe, byte Sex, byte Height) orig)
    {
        orig = (0, 255, 50);
        if (csObj != null && csObj->IsCharacter())
        {
            var ch = (Character*)csObj;
            orig = (ch->DrawData.CustomizeData.Tribe, ch->DrawData.CustomizeData.Sex, ch->DrawData.CustomizeData.Height);
        }

        applied = orig;
        if (charaBase != null && charaBase->GetModelType() == CharacterBase.ModelType.Human)
        {
            var human = (Human*)charaBase;
            if (human->Customize.Race != 0 || human->Customize.Tribe != 0)
                applied = (human->Customize.Tribe, human->Customize.Sex, human->Customize.Height);
        }
    }

    private void ResolvePenumbraBaseDrawTransform(
        CSGameObject* csObj,
        CharacterBase* charaBase,
        IReadOnlyDictionary<string, CustomizePlusBoneTransform>? boneTransforms,
        Vector3 curDrawPos,
        Vector3 curDrawScale,
        out Vector3 penumbraDrawPos,
        out Vector3 penumbraDrawScale)
    {
        var cbPtr = (nint)charaBase;
        penumbraDrawPos = curDrawPos;
        penumbraDrawScale = curDrawScale;

        // 1. Resolve Penumbra/game base position (strip BoneForge or native Customize+ n_root translation if already baked).
        if (_skeletonService.TryGetTrackedDrawPosition(cbPtr, out var trackedBasePos, out var trackedWrittenPos) &&
            Vector3.DistanceSquared(curDrawPos, trackedWrittenPos) < 1e-4f)
        {
            penumbraDrawPos = trackedBasePos;
        }
        else if (boneTransforms is not null && boneTransforms.TryGetValue("n_root", out var rawRootPosTr))
        {
            var rootTrans = SanitizeBoneTransform(rawRootPosTr).Translation;
            if (rootTrans != Vector3.Zero)
            {
                var actorPos = new Vector3(csObj->Position.X, csObj->Position.Y, csObj->Position.Z);
                if (IsFinite(actorPos) && Vector3.DistanceSquared(curDrawPos, actorPos + rootTrans) < 1e-3f)
                    penumbraDrawPos = curDrawPos - rootTrans;
            }
        }

        // 2. Step 1 FIRST: Determine Penumbra RSP height scale from human.cmp + MetaManipulations.V5 using APPLIED CustomizeData (Height 0..255).
        ResolveAppliedAndOriginalCustomize(csObj, charaBase, out var appliedCust, out var origCust);
        var objIdx = csObj->ObjectIndex;
        var hasAppliedRsp = _penumbraGlamourerIpc.TryGetPenumbraRacialHeightScale(
            objIdx, appliedCust.Tribe, appliedCust.Sex, appliedCust.Height, out var appliedRspScale);
        var hasOrigRsp = _penumbraGlamourerIpc.TryGetPenumbraRacialHeightScale(
            objIdx, origCust.Tribe, origCust.Sex, origCust.Height, out var origRspScale);

        var objModelScale = csObj->Scale > 0.05f && float.IsFinite(csObj->Scale) ? csObj->Scale : 1.0f;

        var hasRootScale = false;
        var rootScale = Vector3.One;
        if (boneTransforms is not null && boneTransforms.TryGetValue("n_root", out var rawRoot))
        {
            var sanitizedRoot = SanitizeBoneTransform(rawRoot);
            if (IsModifiedScale(sanitizedRoot.Scaling))
            {
                hasRootScale = true;
                rootScale = sanitizedRoot.Scaling;
            }
        }

        if (_skeletonService.TryGetTrackedDrawScale(cbPtr, out var trackedBaseScale, out var trackedWrittenScale) &&
            Vector3.DistanceSquared(curDrawScale, trackedWrittenScale) < 1e-4f)
        {
            penumbraDrawScale = trackedBaseScale;
        }
        else if (hasRootScale)
        {
            var divScale = SafeDivideScale(curDrawScale, rootScale);
            if (hasAppliedRsp)
            {
                var expectedPenumbraY = appliedRspScale * objModelScale;
                if (MathF.Abs(divScale.Y - expectedPenumbraY) <= MathF.Abs(curDrawScale.Y - expectedPenumbraY) + 0.002f)
                    penumbraDrawScale = divScale;
                else
                    penumbraDrawScale = curDrawScale;
            }
            else
            {
                if (MathF.Abs(divScale.Y - objModelScale) < MathF.Abs(curDrawScale.Y - objModelScale) - 0.002f ||
                    Vector3.DistanceSquared(curDrawScale, rootScale) < 1e-4f)
                {
                    penumbraDrawScale = divScale;
                }
                else
                {
                    penumbraDrawScale = curDrawScale;
                }
            }
        }

        // 3. Ensure Penumbra applied height (especially extended heights like 255 instead of original 100) is always reflected in Step 1.
        if (hasAppliedRsp)
        {
            var expectedPenumbraY = appliedRspScale * objModelScale;
            if (hasOrigRsp && MathF.Abs(appliedRspScale - origRspScale) > 0.015f)
            {
                var expectedOrigY = origRspScale * objModelScale;
                if (MathF.Abs(penumbraDrawScale.Y - expectedOrigY) < 0.02f * MathF.Max(1f, expectedOrigY))
                    penumbraDrawScale = ClampVector(penumbraDrawScale * (appliedRspScale / origRspScale));
            }
            else if (MathF.Abs(penumbraDrawScale.Y - objModelScale) < 0.015f && MathF.Abs(appliedRspScale - 1f) > 0.02f)
            {
                penumbraDrawScale = ClampVector(new Vector3(expectedPenumbraY));
            }
        }
    }

    private bool TryComputeSimulatedActorBounds(
        CSGameObject* csObj,
        CharacterBase* charaBase,
        IReadOnlyDictionary<string, CustomizePlusBoneTransform>? boneTransforms,
        out ActorScaledBounds baseBounds,
        out ActorScaledBounds simBounds,
        (Vector3 DrawPos, Vector3 DrawScale)? penumbraBaseOverride = null,
        bool recordBaseTransform = true)
    {
        baseBounds = default;
        simBounds = default;

        if (!TryReadDrawTransform(charaBase, out var curDrawPos, out var curDrawRot, out var curDrawScale))
            return false;

        var cbPtr = (nint)charaBase;

        // STEP 1: Determine Penumbra scalings (human.cmp + MetaManipulations RSP + applied CustomizeData height) FIRST.
        Vector3 baseDrawPos;
        Vector3 baseDrawScale;
        if (penumbraBaseOverride is { } ov)
        {
            baseDrawPos = ov.DrawPos;
            baseDrawScale = ov.DrawScale;
        }
        else
        {
            ResolvePenumbraBaseDrawTransform(csObj, charaBase, boneTransforms, curDrawPos, curDrawScale, out baseDrawPos, out baseDrawScale);
        }

        if (recordBaseTransform)
        {
            if (_penumbraBaseTransformByDrawPtr.Count > 64)
                _penumbraBaseTransformByDrawPtr.Clear();
            _penumbraBaseTransformByDrawPtr[cbPtr] = (baseDrawPos, baseDrawScale);
        }

        // STEP 2: Layer Customize+ n_root scale & translation ON TOP of Step 1's Penumbra base transform.
        var effectiveDrawScale = baseDrawScale;
        var effectiveDrawPos = baseDrawPos;

        if (boneTransforms is not null && boneTransforms.TryGetValue("n_root", out var rawRoot))
        {
            var rootTr = SanitizeBoneTransform(rawRoot);
            if (IsModifiedScale(rootTr.Scaling))
                effectiveDrawScale = ClampVector(baseDrawScale * rootTr.Scaling);

            if (rootTr.Translation != Vector3.Zero)
                effectiveDrawPos = baseDrawPos + rootTr.Translation;
        }

        var skeleton = charaBase->Skeleton;
        if (skeleton == null || skeleton->PartialSkeletons == null || skeleton->PartialSkeletonCount <= 0)
        {
            var bw = baseDrawPos + Vector3.UnitY * (0.86f * MathF.Abs(baseDrawScale.Y));
            var sw = effectiveDrawPos + Vector3.UnitY * (0.86f * MathF.Abs(effectiveDrawScale.Y));
            var bc = baseDrawPos + Vector3.UnitY * (1.12f * MathF.Abs(baseDrawScale.Y));
            var sc = effectiveDrawPos + Vector3.UnitY * (1.12f * MathF.Abs(effectiveDrawScale.Y));
            var bf = baseDrawPos + Vector3.UnitY * (1.45f * MathF.Abs(baseDrawScale.Y));
            var sf = effectiveDrawPos + Vector3.UnitY * (1.45f * MathF.Abs(effectiveDrawScale.Y));
            var bt = baseDrawPos + Vector3.UnitY * (1.62f * MathF.Abs(baseDrawScale.Y));
            var st = effectiveDrawPos + Vector3.UnitY * (1.62f * MathF.Abs(effectiveDrawScale.Y));
            baseBounds = new ActorScaledBounds(baseDrawPos, bw, bc, bf, bt, baseDrawScale.X);
            simBounds = new ActorScaledBounds(effectiveDrawPos, sw, sc, sf, st, effectiveDrawScale.X);
            return IsFinite(bf) && IsFinite(sf);
        }

        var pose0 = skeleton->PartialSkeletons[0].GetHavokPose(0);
        if (pose0 == null || pose0->Skeleton == null || pose0->LocalPose.Length <= 0)
            return false;

        var skel0 = pose0->Skeleton;
        var count0 = Math.Min(skel0->Bones.Length, pose0->LocalPose.Length);
        if (count0 <= 0)
            return false;

        EnsureSimCapacity0(count0);
        ComputeBaseModelFromLocalPose(skel0, pose0, count0, _simBase0);
        Array.Copy(_simBase0, _simEdited0, count0);

        if (boneTransforms is not null && boneTransforms.Count > 0)
            ApplyBoneTransformsToSim(skel0, count0, _simEdited0, _simHasEdit0, _simEdits0, _simChildren0, _simTopoOrder0, boneTransforms, skipRootBone: true);

        // Locate j_kao and j_kubi in PartialSkeleton[0]
        var kaoIdx0 = FindBoneIndex(skel0, count0, HeadBoneCandidates);
        var kubiIdx0 = FindBoneIndex(skel0, count0, NeckBoneCandidates);

        // Compute body face fallback & crown/foot bounds from PartialSkeleton[0]
        var baseModelFace0 = ComputeFallbackHeadPointFromSim(skel0, count0, _simBase0, kaoIdx0, kubiIdx0, baseDrawScale);
        var simModelFace0 = ComputeFallbackHeadPointFromSim(skel0, count0, _simEdited0, kaoIdx0, kubiIdx0, effectiveDrawScale);

        var chosenBaseModelFace = baseModelFace0;
        var chosenSimModelFace = simModelFace0;

        var baseWorldBottom = ComputeWorldFootBottomFromSim(skel0, count0, _simBase0, baseDrawPos, curDrawRot, baseDrawScale);
        var simWorldBottom = ComputeWorldFootBottomFromSim(skel0, count0, _simEdited0, effectiveDrawPos, curDrawRot, effectiveDrawScale);

        var baseCrownModel = ComputeFallbackCrownPointFromSim(skel0, count0, _simBase0, kaoIdx0, kubiIdx0);
        var simCrownModel = ComputeFallbackCrownPointFromSim(skel0, count0, _simEdited0, kaoIdx0, kubiIdx0);
        var baseWorldTop = baseDrawPos + Vector3.Transform(baseCrownModel * baseDrawScale, curDrawRot);
        var simWorldTop = effectiveDrawPos + Vector3.Transform(simCrownModel * effectiveDrawScale, curDrawRot);

        // Evaluate PartialSkeleton[1..N] face & ear bones AND anchor them cleanly onto PartialSkeleton[0]'s j_kao
        var foundFaceP = false;
        for (var p = 1; p < skeleton->PartialSkeletonCount; p++)
        {
            var poseP = skeleton->PartialSkeletons[p].GetHavokPose(0);
            if (poseP == null || poseP->Skeleton == null || poseP->LocalPose.Length <= 0)
                continue;

            var skelP = poseP->Skeleton;
            var countP = Math.Min(skelP->Bones.Length, poseP->LocalPose.Length);
            var eyeL = FindBoneIndex(skelP, countP, LeftEyeBoneCandidates);
            var eyeR = FindBoneIndex(skelP, countP, RightEyeBoneCandidates);
            var nose = FindBoneIndex(skelP, countP, NoseBoneCandidates);
            var hasEarCrown = HasAnyCandidateBone(skelP, countP, EarCrownBoneCandidates);
            if (eyeL < 0 && eyeR < 0 && nose < 0 && !hasEarCrown)
                continue;

            EnsureSimCapacity1(countP);
            ComputeBaseModelFromLocalPose(skelP, poseP, countP, _simBase1);
            Array.Copy(_simBase1, _simEdited1, countP);

            if (boneTransforms is not null && boneTransforms.Count > 0)
            {
                // Skip bone 0 (e.g. j_kao) in attached PartialSkeleton[p] so parent transforms aren't doubled when anchored onto PartialSkeleton[0].
                ApplyBoneTransformsToSim(skelP, countP, _simEdited1, _simHasEdit1, _simEdits1, _simChildren1, _simTopoOrder1, boneTransforms, skipRootBone: true);
            }

            if (!foundFaceP &&
                (eyeL >= 0 || eyeR >= 0 || nose >= 0) &&
                TrySelectFacialBoneMidpoint(_simBase1, eyeL, eyeR, nose, out var baseFaceP) &&
                TrySelectFacialBoneMidpoint(_simEdited1, eyeL, eyeR, nose, out var simFaceP))
            {
                chosenBaseModelFace = kaoIdx0 >= 0 && countP > 0
                    ? AnchorPointToParentBone(baseFaceP, _simBase1[0], _simBase0[kaoIdx0])
                    : baseFaceP;
                chosenSimModelFace = kaoIdx0 >= 0 && countP > 0
                    ? AnchorPointToParentBone(simFaceP, _simBase1[0], _simEdited0[kaoIdx0])
                    : simFaceP;
                foundFaceP = true;
            }

            if (hasEarCrown)
            {
                for (var c = 0; c < EarCrownBoneCandidates.Length; c++)
                {
                    var bIdx = FindSingleBoneIndex(skelP, countP, EarCrownBoneCandidates[c]);
                    if (bIdx < 0)
                        continue;

                    var baseEarModel = kaoIdx0 >= 0 && countP > 0
                        ? AnchorPointToParentBone(_simBase1[bIdx].Pos, _simBase1[0], _simBase0[kaoIdx0])
                        : _simBase1[bIdx].Pos;
                    var baseEarWorld = baseDrawPos + Vector3.Transform(baseEarModel * baseDrawScale, curDrawRot);
                    if (IsFinite(baseEarWorld) && baseEarWorld.Y > baseWorldTop.Y)
                        baseWorldTop = baseEarWorld;

                    var simEarModel = kaoIdx0 >= 0 && countP > 0
                        ? AnchorPointToParentBone(_simEdited1[bIdx].Pos, _simBase1[0], _simEdited0[kaoIdx0])
                        : _simEdited1[bIdx].Pos;
                    var simEarWorld = effectiveDrawPos + Vector3.Transform(simEarModel * effectiveDrawScale, curDrawRot);
                    if (IsFinite(simEarWorld) && simEarWorld.Y > simWorldTop.Y)
                        simWorldTop = simEarWorld;
                }
            }
        }

        // If eyes/nose were on PartialSkeleton[0] (single-skeleton Demi-Human or Monster rigs), prefer them over j_kao estimate.
        if (!foundFaceP)
        {
            var eyeL0 = FindBoneIndex(skel0, count0, LeftEyeBoneCandidates);
            var eyeR0 = FindBoneIndex(skel0, count0, RightEyeBoneCandidates);
            var nose0 = FindBoneIndex(skel0, count0, NoseBoneCandidates);
            if (TrySelectFacialBoneMidpoint(_simBase0, eyeL0, eyeR0, nose0, out var bf0) &&
                TrySelectFacialBoneMidpoint(_simEdited0, eyeL0, eyeR0, nose0, out var sf0))
            {
                chosenBaseModelFace = bf0;
                chosenSimModelFace = sf0;
                if (kaoIdx0 >= 0 &&
                    boneTransforms is not null &&
                    boneTransforms.TryGetValue("j_kao", out var rawKao) &&
                    !rawKao.PropagateScale &&
                    IsModifiedScale(SanitizeBoneTransform(rawKao).Scaling))
                {
                    var kaoSim0 = _simEdited0[kaoIdx0];
                    var kaoLocalScale = SanitizeBoneTransform(rawKao).Scaling;
                    var localOffset = Vector3.Transform(sf0 - kaoSim0.Pos, Quaternion.Inverse(kaoSim0.Rot));
                    chosenSimModelFace = kaoSim0.Pos + Vector3.Transform(localOffset * kaoLocalScale, kaoSim0.Rot);
                }
            }
        }

        var baseWorldFace = baseDrawPos + Vector3.Transform(chosenBaseModelFace * baseDrawScale, curDrawRot);
        var simWorldFace = effectiveDrawPos + Vector3.Transform(chosenSimModelFace * effectiveDrawScale, curDrawRot);

        var baseWorldChest = ComputeWorldChestPointFromSim(skel0, count0, _simBase0, baseDrawPos, curDrawRot, baseDrawScale, baseWorldBottom, baseWorldFace);
        var simWorldChest = ComputeWorldChestPointFromSim(skel0, count0, _simEdited0, effectiveDrawPos, curDrawRot, effectiveDrawScale, simWorldBottom, simWorldFace);

        var baseWorldWaist = ComputeWorldWaistPointFromSim(skel0, count0, _simBase0, baseDrawPos, curDrawRot, baseDrawScale, baseWorldBottom, baseWorldChest);
        var simWorldWaist = ComputeWorldWaistPointFromSim(skel0, count0, _simEdited0, effectiveDrawPos, curDrawRot, effectiveDrawScale, simWorldBottom, simWorldChest);

        var minBaseTopY = baseWorldFace.Y + MathF.Max(0.015f, MathF.Min(0.135f * MathF.Abs(baseDrawScale.Y), (baseWorldFace.Y - baseWorldChest.Y) * 0.42f));
        if (baseWorldTop.Y < minBaseTopY)
            baseWorldTop = new Vector3(baseWorldFace.X, minBaseTopY, baseWorldFace.Z);

        var minSimTopY = simWorldFace.Y + MathF.Max(0.015f, MathF.Min(0.135f * MathF.Abs(effectiveDrawScale.Y), (simWorldFace.Y - simWorldChest.Y) * 0.42f));
        if (simWorldTop.Y < minSimTopY)
            simWorldTop = new Vector3(simWorldFace.X, minSimTopY, simWorldFace.Z);

        baseBounds = new ActorScaledBounds(baseWorldBottom, baseWorldWaist, baseWorldChest, baseWorldFace, baseWorldTop, baseDrawScale.X);
        simBounds = new ActorScaledBounds(simWorldBottom, simWorldWaist, simWorldChest, simWorldFace, simWorldTop, effectiveDrawScale.X);
        return IsFinite(baseWorldBottom) && IsFinite(baseWorldWaist) && IsFinite(baseWorldChest) && IsFinite(baseWorldFace) && IsFinite(baseWorldTop) &&
               IsFinite(simWorldBottom) && IsFinite(simWorldWaist) && IsFinite(simWorldChest) && IsFinite(simWorldFace) && IsFinite(simWorldTop);
    }

    private static Vector3 AnchorPointToParentBone(Vector3 pointInPartial, SimTransform baseRootP, SimTransform editedParent0)
    {
        var relScale = SafeDivideScale(editedParent0.Scale, baseRootP.Scale);
        var invBaseRot = baseRootP.Rot.LengthSquared() > 1e-6f ? Quaternion.Inverse(baseRootP.Rot) : Quaternion.Identity;
        var localToParent = Vector3.Transform(pointInPartial - baseRootP.Pos, invBaseRot);
        return editedParent0.Pos + Vector3.Transform(localToParent * relScale, editedParent0.Rot);
    }

    private static bool TryReadLiveRenderedBounds(CSGameObject* csObj, CharacterBase* charaBase, out ActorScaledBounds bounds)
    {
        bounds = default;
        _ = csObj;
        if (!TryReadDrawTransform(charaBase, out var drawPos, out var drawRot, out var drawScale))
            return false;

        var skeleton = charaBase->Skeleton;
        if (skeleton == null || skeleton->PartialSkeletons == null || skeleton->PartialSkeletonCount <= 0)
        {
            var ww = drawPos + Vector3.UnitY * (0.86f * MathF.Abs(drawScale.Y));
            var wc = drawPos + Vector3.UnitY * (1.12f * MathF.Abs(drawScale.Y));
            var wf = drawPos + Vector3.UnitY * (1.45f * MathF.Abs(drawScale.Y));
            var wt = drawPos + Vector3.UnitY * (1.62f * MathF.Abs(drawScale.Y));
            bounds = new ActorScaledBounds(drawPos, ww, wc, wf, wt, drawScale.X);
            return IsFinite(wf);
        }

        // Collect PartialSkeleton[0] j_kao / j_kubi / foot / ear live transforms so we can anchor PartialSkeleton[1] onto it.
        var pose0 = skeleton->PartialSkeletons[0].GetHavokPose(0);
        if (pose0 == null || pose0->Skeleton == null)
            return false;

        if (pose0->ModelInSync == 0)
            pose0->SyncModelSpace();

        var skel0 = pose0->Skeleton;
        var count0 = Math.Min(skel0->Bones.Length, pose0->ModelPose.Length);
        var kaoIdx0 = FindBoneIndex(skel0, count0, HeadBoneCandidates);
        var kubiIdx0 = FindBoneIndex(skel0, count0, NeckBoneCandidates);

        SimTransform? liveKao0 = null;
        if (kaoIdx0 >= 0 && TryReadModelTransform(pose0->ModelPose.Data + kaoIdx0, out var kp, out var kr, out var ks))
            liveKao0 = new SimTransform { Pos = kp, Rot = kr, Scale = ks };

        // Bottom world point from foot bones in PartialSkeleton[0]
        var bottomWorld = drawPos;
        var minFootWorld = new Vector3(0f, float.PositiveInfinity, 0f);
        var hasFoot = false;
        for (var i = 0; i < FootBoneCandidates.Length; i++)
        {
            var fIdx = FindSingleBoneIndex(skel0, count0, FootBoneCandidates[i]);
            if (fIdx >= 0 && TryReadModelPos(pose0->ModelPose.Data + fIdx, out var fp))
            {
                var fw = drawPos + Vector3.Transform(fp * drawScale, drawRot);
                if (IsFinite(fw) && fw.Y < minFootWorld.Y)
                {
                    minFootWorld = fw;
                    hasFoot = true;
                }
            }
        }
        if (hasFoot)
        {
            minFootWorld.Y -= 0.03f * MathF.Abs(drawScale.Y);
            bottomWorld = drawPos.Y < minFootWorld.Y && minFootWorld.Y - drawPos.Y < 0.25f * MathF.Abs(drawScale.Y)
                ? drawPos
                : minFootWorld;
        }

        // Initial crown estimate from PartialSkeleton[0]
        Vector3 topWorld = drawPos + Vector3.UnitY * (1.62f * MathF.Abs(drawScale.Y));
        if (liveKao0 is { } k0Head)
        {
            var crownModel = k0Head.Pos + Vector3.Transform(new Vector3(0f, 0.195f * k0Head.Scale.Y, 0.01f * k0Head.Scale.Z), k0Head.Rot);
            var cw = drawPos + Vector3.Transform(crownModel * drawScale, drawRot);
            if (IsFinite(cw))
                topWorld = cw;
        }
        else if (kubiIdx0 >= 0 && TryReadModelTransform(pose0->ModelPose.Data + kubiIdx0, out var nkp, out var nkr, out var nks))
        {
            var crownModel = nkp + Vector3.Transform(new Vector3(0f, 0.285f * nks.Y, 0.01f * nks.Z), nkr);
            var cw = drawPos + Vector3.Transform(crownModel * drawScale, drawRot);
            if (IsFinite(cw))
                topWorld = cw;
        }

        Vector3? faceWorld = null;

        // Check PartialSkeleton[0+] for facial & ear bones anchored onto PartialSkeleton[0] j_kao
        for (var p = 0; p < skeleton->PartialSkeletonCount; p++)
        {
            var partial = &skeleton->PartialSkeletons[p];
            var pose = partial->GetHavokPose(0);
            if (pose == null || pose->Skeleton == null)
                continue;

            if (pose->ModelInSync == 0)
                pose->SyncModelSpace();

            var skel = pose->Skeleton;
            var count = Math.Min(skel->Bones.Length, pose->ModelPose.Length);

            for (var c = 0; c < EarCrownBoneCandidates.Length; c++)
            {
                var bIdx = FindSingleBoneIndex(skel, count, EarCrownBoneCandidates[c]);
                if (bIdx < 0 || !TryReadModelPos(pose->ModelPose.Data + bIdx, out var earPt))
                    continue;

                if (p > 0 && liveKao0 is { } k0 && count > 0 &&
                    TryReadModelTransform(pose->ModelPose.Data + 0, out var kpE, out var krE, out var ksE))
                {
                    earPt = AnchorPointToParentBone(earPt, new SimTransform { Pos = kpE, Rot = krE, Scale = ksE }, k0);
                }

                var ew = drawPos + Vector3.Transform(earPt * drawScale, drawRot);
                if (IsFinite(ew) && ew.Y > topWorld.Y)
                    topWorld = ew;
            }

            if (faceWorld is not null)
                continue;

            var eyeL = FindBoneIndex(skel, count, LeftEyeBoneCandidates);
            var eyeR = FindBoneIndex(skel, count, RightEyeBoneCandidates);
            var nose = FindBoneIndex(skel, count, NoseBoneCandidates);
            if (eyeL < 0 && eyeR < 0 && nose < 0)
                continue;

            Vector3? pEyeL = eyeL >= 0 && TryReadModelPos(pose->ModelPose.Data + eyeL, out var el) ? el : null;
            Vector3? pEyeR = eyeR >= 0 && TryReadModelPos(pose->ModelPose.Data + eyeR, out var er) ? er : null;
            Vector3? pNose = nose >= 0 && TryReadModelPos(pose->ModelPose.Data + nose, out var ns) ? ns : null;

            Vector3? chosen = null;
            if (pEyeL is { } l && pEyeR is { } r)
            {
                var eyeMid = (l + r) * 0.5f;
                chosen = pNose is { } n ? Vector3.Lerp(eyeMid, n, 0.25f) : eyeMid;
            }
            else if (pNose is { } n)
            {
                chosen = n;
            }
            else if (pEyeL is { } lOnly)
            {
                chosen = lOnly;
            }
            else if (pEyeR is { } rOnly)
            {
                chosen = rOnly;
            }

            if (chosen is { } facePt && IsFinite(facePt))
            {
                if (p > 0 && liveKao0 is { } k0 && count > 0 &&
                    TryReadModelTransform(pose->ModelPose.Data + 0, out var kpP, out var krP, out var ksP))
                {
                    facePt = AnchorPointToParentBone(facePt, new SimTransform { Pos = kpP, Rot = krP, Scale = ksP }, k0);
                }

                var fw = drawPos + Vector3.Transform(facePt * drawScale, drawRot);
                if (IsFinite(fw))
                    faceWorld = fw;
            }
        }

        if (faceWorld is null)
        {
            if (liveKao0 is { } head0)
            {
                var localFaceOffset = new Vector3(0f, 0.055f * head0.Scale.Y, 0.03f * head0.Scale.Z);
                var mp = head0.Pos + Vector3.Transform(localFaceOffset, head0.Rot);
                faceWorld = drawPos + Vector3.Transform(mp * drawScale, drawRot);
            }
            else if (kubiIdx0 >= 0 && TryReadModelTransform(pose0->ModelPose.Data + kubiIdx0, out var np, out var nr, out var nsc))
            {
                var localFaceOffset = new Vector3(0f, 0.14f * nsc.Y, 0.02f * nsc.Z);
                var mp = np + Vector3.Transform(localFaceOffset, nr);
                faceWorld = drawPos + Vector3.Transform(mp * drawScale, drawRot);
            }
            else
            {
                faceWorld = drawPos + Vector3.UnitY * (1.45f * MathF.Abs(drawScale.Y));
            }
        }

        var resolvedFace = faceWorld.Value;
        var chestIdx = FindBoneIndex(skel0, count0, ChestBoneCandidates);
        var chestWorld = chestIdx >= 0 && TryReadModelPos(pose0->ModelPose.Data + chestIdx, out var chestPt) && IsFinite(chestPt)
            ? drawPos + Vector3.Transform(chestPt * drawScale, drawRot)
            : Vector3.Lerp(bottomWorld, resolvedFace, 0.72f);
        if (!IsFinite(chestWorld))
            chestWorld = Vector3.Lerp(bottomWorld, resolvedFace, 0.72f);

        var waistIdx = FindBoneIndex(skel0, count0, WaistBoneCandidates);
        var waistWorld = waistIdx >= 0 && TryReadModelPos(pose0->ModelPose.Data + waistIdx, out var waistPt) && IsFinite(waistPt)
            ? drawPos + Vector3.Transform(waistPt * drawScale, drawRot)
            : Vector3.Lerp(bottomWorld, chestWorld, 0.72f);
        if (!IsFinite(waistWorld))
            waistWorld = Vector3.Lerp(bottomWorld, chestWorld, 0.72f);

        var minTopY = resolvedFace.Y + MathF.Max(0.015f, MathF.Min(0.135f * MathF.Abs(drawScale.Y), (resolvedFace.Y - chestWorld.Y) * 0.42f));
        if (topWorld.Y < minTopY)
            topWorld = new Vector3(resolvedFace.X, minTopY, resolvedFace.Z);

        bounds = new ActorScaledBounds(bottomWorld, waistWorld, chestWorld, resolvedFace, topWorld, drawScale.X);
        return IsFinite(bottomWorld) && IsFinite(waistWorld) && IsFinite(chestWorld) && IsFinite(resolvedFace) && IsFinite(topWorld);
    }

    private static void ComputeBaseModelFromLocalPose(
        hkaSkeleton* hkaSkel,
        hkaPose* pose,
        int boneCount,
        SimTransform[] output)
    {
        var localData = pose->LocalPose.Data;
        var parentIndices = hkaSkel->ParentIndices;

        for (var i = 0; i < boneCount; i++)
        {
            var lp = localData + i;
            var lt = new Vector3(lp->Translation.X, lp->Translation.Y, lp->Translation.Z);
            var lr = new Quaternion(lp->Rotation.X, lp->Rotation.Y, lp->Rotation.Z, lp->Rotation.W);
            var ls = new Vector3(lp->Scale.X, lp->Scale.Y, lp->Scale.Z);

            if (!IsFinite(lt)) lt = Vector3.Zero;
            if (!IsFinite(ls)) ls = Vector3.One;
            lr = lr.LengthSquared() > 1e-6f && float.IsFinite(lr.X) ? Quaternion.Normalize(lr) : Quaternion.Identity;

            var parentIdx = i < parentIndices.Length ? parentIndices[i] : (short)-1;
            if (parentIdx >= 0 && parentIdx < i)
            {
                var p = output[parentIdx];
                output[i] = new SimTransform
                {
                    Pos = p.Pos + Vector3.Transform(lt * p.Scale, p.Rot),
                    Rot = Quaternion.Normalize(p.Rot * lr),
                    Scale = p.Scale * ls,
                };
            }
            else
            {
                output[i] = new SimTransform { Pos = lt, Rot = lr, Scale = ls };
            }
        }
    }

    private void ApplyBoneTransformsToSim(
        hkaSkeleton* hkaSkel,
        int boneCount,
        SimTransform[] modelArray,
        bool[] hasEdit,
        CustomizePlusBoneTransform[] edits,
        List<int>[] childLists,
        List<int> topoOrder,
        IReadOnlyDictionary<string, CustomizePlusBoneTransform> boneTransforms,
        bool skipRootBone)
    {
        var anyMatch = false;
        for (var i = 0; i < boneCount; i++)
        {
            var boneName = hkaSkel->Bones[i].Name.String;
            if (!string.IsNullOrEmpty(boneName) && boneTransforms.TryGetValue(boneName, out var tr))
            {
                hasEdit[i] = true;
                edits[i] = tr;
                anyMatch = true;
            }
            else
            {
                hasEdit[i] = false;
            }
        }

        if (!anyMatch)
            return;

        // Build parent -> child adjacency and topological execution order matching SkeletonService / Customize+
        for (var i = 0; i < boneCount; i++)
            childLists[i].Clear();

        _simBfsQueue.Clear();
        for (var i = 0; i < boneCount; i++)
        {
            var parentIdx = i < hkaSkel->ParentIndices.Length ? hkaSkel->ParentIndices[i] : (short)-1;
            if (parentIdx >= 0 && parentIdx < boneCount)
                childLists[parentIdx].Add(i);
            else
                _simBfsQueue.Enqueue(i);
        }

        topoOrder.Clear();
        while (_simBfsQueue.Count > 0)
        {
            var cur = _simBfsQueue.Dequeue();
            topoOrder.Add(cur);
            var children = childLists[cur];
            for (var c = 0; c < children.Count; c++)
                _simBfsQueue.Enqueue(children[c]);
        }

        for (var i = 0; i < boneCount; i++)
        {
            if (!topoOrder.Contains(i))
                topoOrder.Add(i);
        }

        for (var tIdx = 0; tIdx < topoOrder.Count; tIdx++)
        {
            var i = topoOrder[tIdx];
            if ((skipRootBone && i == 0) || !hasEdit[i])
                continue;

            var tr = SanitizeBoneTransform(edits[i]);
            if (!IsCustomizePlusTransformEdited(tr))
                continue;

            var cur = modelArray[i];
            var initialPos = cur.Pos;
            var initialRot = cur.Rot;
            var initialScale = cur.Scale;

            var newScale = cur.Scale * tr.Scaling;
            var newRot = tr.RotationDeg != Vector3.Zero
                ? Quaternion.Normalize(Quaternion.Multiply(initialRot, CustomizePlusEulerToQuaternion(tr.RotationDeg)))
                : initialRot;
            var newPos = tr.Translation != Vector3.Zero
                ? initialPos + Vector3.Transform(tr.Translation, newRot)
                : initialPos;

            modelArray[i] = new SimTransform { Pos = newPos, Rot = newRot, Scale = newScale };

            if (tr.PropagateTranslation || tr.PropagateRotation || tr.PropagateScale)
            {
                var childScaleToUse = tr.ChildScalingIndependent
                    ? initialScale * tr.ChildScaling
                    : newScale;

                var propRot = tr.PropagateRotation && tr.RotationDeg != Vector3.Zero;
                var propScale = tr.PropagateScale &&
                    (tr.Scaling != Vector3.One || (tr.ChildScalingIndependent && tr.ChildScaling != Vector3.One));

                var deltaPos = newPos - initialPos;
                var deltaRot = propRot
                    ? newRot * Quaternion.Inverse(initialRot)
                    : Quaternion.Identity;
                var deltaScale = propScale
                    ? SafeDivideScale(childScaleToUse, initialScale)
                    : Vector3.One;

                _simPropQueue.Clear();
                var rootChildren = childLists[i];
                for (var r = 0; r < rootChildren.Count; r++)
                    _simPropQueue.Enqueue(rootChildren[r]);

                while (_simPropQueue.Count > 0)
                {
                    var c = _simPropQueue.Dequeue();
                    if (c < 0 || c >= boneCount)
                        continue;

                    var child = modelArray[c];
                    var offset = child.Pos - newPos;

                    if (propScale)
                    {
                        child.Scale *= deltaScale;
                        offset *= deltaScale;
                    }

                    if (propRot)
                    {
                        child.Rot = Quaternion.Normalize(deltaRot * child.Rot);
                        offset = Vector3.Transform(offset, deltaRot);
                    }

                    child.Pos = deltaPos + newPos + offset;

                    modelArray[c] = child;

                    var grand = childLists[c];
                    for (var g = 0; g < grand.Count; g++)
                        _simPropQueue.Enqueue(grand[g]);
                }
            }
        }
    }

    private static Vector3 ComputeWorldChestPointFromSim(
        hkaSkeleton* skel,
        int count,
        SimTransform[] sim,
        Vector3 drawPos,
        Quaternion drawRot,
        Vector3 drawScale,
        Vector3 worldBottomFallback,
        Vector3 worldFaceFallback)
    {
        var idx = FindBoneIndex(skel, count, ChestBoneCandidates);
        if (idx >= 0 && idx < count && IsFinite(sim[idx].Pos))
        {
            var cw = drawPos + Vector3.Transform(sim[idx].Pos * drawScale, drawRot);
            if (IsFinite(cw))
                return cw;
        }
        return Vector3.Lerp(worldBottomFallback, worldFaceFallback, 0.72f);
    }

    private static Vector3 ComputeWorldWaistPointFromSim(
        hkaSkeleton* skel,
        int count,
        SimTransform[] sim,
        Vector3 drawPos,
        Quaternion drawRot,
        Vector3 drawScale,
        Vector3 worldBottomFallback,
        Vector3 worldChestFallback)
    {
        var idx = FindBoneIndex(skel, count, WaistBoneCandidates);
        if (idx >= 0 && idx < count && IsFinite(sim[idx].Pos))
        {
            var ww = drawPos + Vector3.Transform(sim[idx].Pos * drawScale, drawRot);
            if (IsFinite(ww))
                return ww;
        }
        return Vector3.Lerp(worldBottomFallback, worldChestFallback, 0.72f);
    }

    private static Vector3 ComputeWorldFootBottomFromSim(
        hkaSkeleton* skel,
        int count,
        SimTransform[] sim,
        Vector3 drawPos,
        Quaternion drawRot,
        Vector3 drawScale)
    {
        var minWorld = new Vector3(0f, float.PositiveInfinity, 0f);
        var found = false;

        for (var i = 0; i < FootBoneCandidates.Length; i++)
        {
            var idx = FindSingleBoneIndex(skel, count, FootBoneCandidates[i]);
            if (idx < 0 || idx >= count)
                continue;

            var w = drawPos + Vector3.Transform(sim[idx].Pos * drawScale, drawRot);
            if (IsFinite(w) && w.Y < minWorld.Y)
            {
                minWorld = w;
                found = true;
            }
        }

        if (!found)
            return drawPos;

        minWorld.Y -= 0.03f * MathF.Abs(drawScale.Y);
        if (drawPos.Y < minWorld.Y && minWorld.Y - drawPos.Y < 0.25f * MathF.Abs(drawScale.Y))
            return drawPos;

        return minWorld;
    }

    private static Vector3 ComputeFallbackCrownPointFromSim(
        hkaSkeleton* skel,
        int count,
        SimTransform[] sim,
        int kaoIdx,
        int kubiIdx)
    {
        var crown = new Vector3(0f, 1.62f, 0f);
        if (kaoIdx >= 0 && kaoIdx < count)
        {
            var h = sim[kaoIdx];
            crown = h.Pos + Vector3.Transform(new Vector3(0f, 0.195f * h.Scale.Y, 0.01f * h.Scale.Z), h.Rot);
        }
        else if (kubiIdx >= 0 && kubiIdx < count)
        {
            var nk = sim[kubiIdx];
            crown = nk.Pos + Vector3.Transform(new Vector3(0f, 0.285f * nk.Scale.Y, 0.01f * nk.Scale.Z), nk.Rot);
        }

        for (var c = 0; c < EarCrownBoneCandidates.Length; c++)
        {
            var idx = FindSingleBoneIndex(skel, count, EarCrownBoneCandidates[c]);
            if (idx >= 0 && idx < count && sim[idx].Pos.Y > crown.Y)
                crown = sim[idx].Pos;
        }

        return crown;
    }

    private static Vector3 ComputeFallbackHeadPointFromSim(
        hkaSkeleton* skel,
        int count,
        SimTransform[] sim,
        int kaoIdx,
        int kubiIdx,
        Vector3 drawScale)
    {
        if (kaoIdx >= 0 && kaoIdx < count)
        {
            var h = sim[kaoIdx];
            var localFaceOffset = new Vector3(0f, 0.055f * h.Scale.Y, 0.03f * h.Scale.Z);
            return h.Pos + Vector3.Transform(localFaceOffset, h.Rot);
        }

        if (kubiIdx >= 0 && kubiIdx < count)
        {
            var nk = sim[kubiIdx];
            var localFaceOffset = new Vector3(0f, 0.14f * nk.Scale.Y, 0.02f * nk.Scale.Z);
            return nk.Pos + Vector3.Transform(localFaceOffset, nk.Rot);
        }

        _ = skel;
        _ = drawScale;
        return new Vector3(0f, 1.45f, 0f);
    }

    private static bool TrySelectFacialBoneMidpoint(
        SimTransform[] sim,
        int eyeL,
        int eyeR,
        int nose,
        out Vector3 modelPos)
    {
        if (eyeL >= 0 && eyeR >= 0)
        {
            var mid = (sim[eyeL].Pos + sim[eyeR].Pos) * 0.5f;
            modelPos = nose >= 0 ? Vector3.Lerp(mid, sim[nose].Pos, 0.25f) : mid;
            return IsFinite(modelPos);
        }

        if (nose >= 0)
        {
            modelPos = sim[nose].Pos;
            return IsFinite(modelPos);
        }

        if (eyeL >= 0)
        {
            modelPos = sim[eyeL].Pos;
            return IsFinite(modelPos);
        }

        if (eyeR >= 0)
        {
            modelPos = sim[eyeR].Pos;
            return IsFinite(modelPos);
        }

        modelPos = default;
        return false;
    }

    private static bool HasAnyCandidateBone(hkaSkeleton* skel, int count, string[] candidates)
    {
        for (var c = 0; c < candidates.Length; c++)
        {
            if (FindSingleBoneIndex(skel, count, candidates[c]) >= 0)
                return true;
        }
        return false;
    }

    private static int FindSingleBoneIndex(hkaSkeleton* skel, int count, string target)
    {
        for (var i = 0; i < count; i++)
        {
            var name = skel->Bones[i].Name.String;
            if (!string.IsNullOrEmpty(name) &&
                string.Equals(name, target, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }
        return -1;
    }

    private static int FindBoneIndex(hkaSkeleton* skel, int count, string[] candidates)
    {
        for (var c = 0; c < candidates.Length; c++)
        {
            var idx = FindSingleBoneIndex(skel, count, candidates[c]);
            if (idx >= 0)
                return idx;
        }
        return -1;
    }

    private static bool TryReadDrawTransform(
        CharacterBase* charaBase,
        out Vector3 drawPos,
        out Quaternion drawRot,
        out Vector3 drawScale)
    {
        drawPos = new Vector3(
            charaBase->DrawObject.Object.Position.X,
            charaBase->DrawObject.Object.Position.Y,
            charaBase->DrawObject.Object.Position.Z);
        drawScale = new Vector3(
            charaBase->DrawObject.Object.Scale.X,
            charaBase->DrawObject.Object.Scale.Y,
            charaBase->DrawObject.Object.Scale.Z);
        drawRot = new Quaternion(
            charaBase->DrawObject.Object.Rotation.X,
            charaBase->DrawObject.Object.Rotation.Y,
            charaBase->DrawObject.Object.Rotation.Z,
            charaBase->DrawObject.Object.Rotation.W);

        if (!IsFinite(drawPos) || !IsFinite(drawScale))
            return false;

        drawRot = drawRot.LengthSquared() > 1e-6f ? Quaternion.Normalize(drawRot) : Quaternion.Identity;
        return true;
    }

    private static Vector3 SafeDivideScale(Vector3 num, Vector3 den) => new(
        MathF.Abs(den.X) > 1e-5f ? num.X / den.X : 1f,
        MathF.Abs(den.Y) > 1e-5f ? num.Y / den.Y : 1f,
        MathF.Abs(den.Z) > 1e-5f ? num.Z / den.Z : 1f);

    private void EnsureSimCapacity0(int boneCount)
    {
        if (_simBase0.Length >= boneCount)
            return;

        var newLen = Math.Max(boneCount, 128);
        _simBase0 = new SimTransform[newLen];
        _simEdited0 = new SimTransform[newLen];
        _simHasEdit0 = new bool[newLen];
        _simEdits0 = new CustomizePlusBoneTransform[newLen];
        var oldLen = _simChildren0.Length;
        Array.Resize(ref _simChildren0, newLen);
        for (var i = oldLen; i < newLen; i++)
            _simChildren0[i] = new List<int>(4);
    }

    private void EnsureSimCapacity1(int boneCount)
    {
        if (_simBase1.Length >= boneCount)
            return;

        var newLen = Math.Max(boneCount, 128);
        _simBase1 = new SimTransform[newLen];
        _simEdited1 = new SimTransform[newLen];
        _simHasEdit1 = new bool[newLen];
        _simEdits1 = new CustomizePlusBoneTransform[newLen];
        var oldLen = _simChildren1.Length;
        Array.Resize(ref _simChildren1, newLen);
        for (var i = oldLen; i < newLen; i++)
            _simChildren1[i] = new List<int>(4);
    }

    private static Quaternion CustomizePlusEulerToQuaternion(Vector3 rotDeg) =>
        Quaternion.CreateFromYawPitchRoll(
            rotDeg.X * (MathF.PI / 180f),
            rotDeg.Y * (MathF.PI / 180f),
            rotDeg.Z * (MathF.PI / 180f));

    private static CustomizePlusBoneTransform SanitizeBoneTransform(CustomizePlusBoneTransform tr)
    {
        var trans = ClampVector(IsFinite(tr.Translation) ? tr.Translation : Vector3.Zero);
        var rot = IsFinite(tr.RotationDeg) ? tr.RotationDeg : Vector3.Zero;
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

    private static bool TryReadModelPos(hkQsTransformf* tr, out Vector3 pos)
    {
        pos = new Vector3(tr->Translation.X, tr->Translation.Y, tr->Translation.Z);
        return IsFinite(pos);
    }

    private static bool TryReadModelTransform(
        hkQsTransformf* tr,
        out Vector3 pos,
        out Quaternion rot,
        out Vector3 scale)
    {
        pos = new Vector3(tr->Translation.X, tr->Translation.Y, tr->Translation.Z);
        rot = new Quaternion(tr->Rotation.X, tr->Rotation.Y, tr->Rotation.Z, tr->Rotation.W);
        scale = new Vector3(tr->Scale.X, tr->Scale.Y, tr->Scale.Z);

        if (!IsFinite(pos) || !IsFinite(scale))
        {
            rot = Quaternion.Identity;
            return false;
        }

        rot = rot.LengthSquared() > 1e-6f ? Quaternion.Normalize(rot) : Quaternion.Identity;
        return true;
    }

    private static bool TryExtractCameraBasis(
        SceneCamera* gsc,
        Matrix4x4 rawView,
        out Vector3 rawPos,
        out Vector3 rawForward,
        out Vector3 rawUp,
        out float defaultFocusDist)
    {
        rawPos = new Vector3(gsc->Object.Position.X, gsc->Object.Position.Y, gsc->Object.Position.Z);
        if (Matrix4x4.Invert(rawView, out var invRawView) && IsFinite(invRawView.Translation))
            rawPos = invRawView.Translation;

        var rawLookAt = new Vector3(gsc->LookAtVector.X, gsc->LookAtVector.Y, gsc->LookAtVector.Z);
        defaultFocusDist = 3.0f;

        var colFwd = new Vector3(-rawView.M13, -rawView.M23, -rawView.M33);
        if (colFwd.LengthSquared() > 1e-6f && IsFinite(colFwd))
        {
            rawForward = Vector3.Normalize(colFwd);
            if (IsFinite(rawLookAt))
            {
                var d = Vector3.Distance(rawPos, rawLookAt);
                if (d > 0.25f && d < 200f)
                    defaultFocusDist = d;
            }
        }
        else if (IsFinite(rawLookAt) && Vector3.DistanceSquared(rawLookAt, rawPos) > 1e-4f)
        {
            var delta = rawLookAt - rawPos;
            defaultFocusDist = Math.Clamp(delta.Length(), 0.25f, 200f);
            rawForward = Vector3.Normalize(delta);
        }
        else
        {
            rawForward = Vector3.UnitZ;
            rawUp = Vector3.UnitY;
            return false;
        }

        // Prefer FFXIV's own camera up vector (Vector_1, usually UnitY) so tilting up/down keeps the horizon level.
        var nativeUp = new Vector3(gsc->Vector_1.X, gsc->Vector_1.Y, gsc->Vector_1.Z);
        var colUp = new Vector3(rawView.M12, rawView.M22, rawView.M32);
        if (nativeUp.LengthSquared() > 1e-4f && IsFinite(nativeUp))
            rawUp = Vector3.Normalize(nativeUp);
        else if (colUp.LengthSquared() > 1e-6f && IsFinite(colUp))
            rawUp = Vector3.Normalize(colUp);
        else
            rawUp = Vector3.UnitY;

        return IsFinite(rawPos) && IsFinite(rawForward) && IsFinite(rawUp);
    }

    private static void ExtractVanillaFrustum(
        SceneCamera* gsc,
        Vector3 rawForward,
        Vector3 rawUp,
        out Vector3 rawRight,
        out Vector3 rawTrueUp,
        out float tanHalfV,
        out float tanHalfH)
    {
        var rightCandidate = Vector3.Cross(rawForward, rawUp);
        if (rightCandidate.LengthSquared() < 1e-6f)
        {
            var altUp = MathF.Abs(rawForward.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitZ;
            rightCandidate = Vector3.Cross(rawForward, altUp);
        }
        rawRight = Vector3.Normalize(rightCandidate);
        rawTrueUp = Vector3.Normalize(Vector3.Cross(rawRight, rawForward));

        var proj = gsc->RenderCamera->ProjectionMatrix;
        var rawFov = Math.Clamp(gsc->RenderCamera->FoV, 0.05f, 2.5f);
        tanHalfV = float.IsFinite(proj.M22) && MathF.Abs(proj.M22) > 0.05f
            ? 1f / MathF.Abs(proj.M22)
            : MathF.Tan(rawFov * 0.5f);
        tanHalfH = float.IsFinite(proj.M11) && MathF.Abs(proj.M11) > 0.05f
            ? 1f / MathF.Abs(proj.M11)
            : tanHalfV * (16f / 9f);

        tanHalfV = Math.Clamp(tanHalfV, 0.04f, 4.0f);
        tanHalfH = Math.Clamp(tanHalfH, 0.04f, 6.0f);
    }

    private void ApplyLookDirectionToSceneCamera(
        SceneCamera* gsc,
        Vector3 camPos,
        Vector3 forwardDir,
        Vector3 camUp,
        float lookDistance)
    {
        if (gsc == null || gsc->RenderCamera == null)
            return;

        var fwd = Vector3.Normalize(forwardDir);
        var up = camUp.LengthSquared() > 1e-6f ? Vector3.Normalize(camUp) : Vector3.UnitY;
        if (MathF.Abs(Vector3.Dot(fwd, up)) > 0.995f)
            up = MathF.Abs(fwd.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitZ;

        var target = camPos + fwd * MathF.Max(0.5f, lookDistance);
        var customView = Matrix4x4.CreateLookAt(camPos, target, up);

        gsc->ViewMatrix = customView;
        _hasLastWrittenView = true;
        _lastWrittenViewMatrix = customView;

        if (_cameraMatrixLoad is not null)
        {
            _cameraMatrixLoad(gsc->RenderCamera, (nint)(&gsc->ViewMatrix));
        }
        else
        {
            gsc->RenderCamera->ViewMatrix = customView;
            gsc->RenderCamera->Origin = camPos;
        }
    }

    private void RestoreVanillaViewMatrixIfLeftDirty(SceneCamera* gsc)
    {
        if (gsc == null || gsc->RenderCamera == null || !_hasLastWrittenView)
            return;

        if (MatricesNearlyEqual((Matrix4x4)gsc->ViewMatrix, _lastWrittenViewMatrix))
        {
            gsc->ViewMatrix = _lastVanillaViewMatrix;
            if (_cameraMatrixLoad is not null)
                _cameraMatrixLoad(gsc->RenderCamera, (nint)(&gsc->ViewMatrix));
            else
                gsc->RenderCamera->ViewMatrix = _lastVanillaViewMatrix;
        }

        _hasLastWrittenView = false;
    }

    private static bool MatricesNearlyEqual(in Matrix4x4 a, in Matrix4x4 b)
    {
        const float eps = 1e-5f;
        return MathF.Abs(a.M11 - b.M11) < eps && MathF.Abs(a.M12 - b.M12) < eps && MathF.Abs(a.M13 - b.M13) < eps && MathF.Abs(a.M14 - b.M14) < eps &&
               MathF.Abs(a.M21 - b.M21) < eps && MathF.Abs(a.M22 - b.M22) < eps && MathF.Abs(a.M23 - b.M23) < eps && MathF.Abs(a.M24 - b.M24) < eps &&
               MathF.Abs(a.M31 - b.M31) < eps && MathF.Abs(a.M32 - b.M32) < eps && MathF.Abs(a.M33 - b.M33) < eps && MathF.Abs(a.M34 - b.M34) < eps &&
               MathF.Abs(a.M41 - b.M41) < eps && MathF.Abs(a.M42 - b.M42) < eps && MathF.Abs(a.M43 - b.M43) < eps && MathF.Abs(a.M44 - b.M44) < eps;
    }

    private static float AngleBetweenDirections(Vector3 a, Vector3 b)
    {
        var dot = Math.Clamp(Vector3.Dot(a, b), -1f, 1f);
        return MathF.Acos(dot);
    }

    private static bool IsNearlyAligned(Vector3 a, Vector3 b, float maxAngleRad)
        => AngleBetweenDirections(a, b) <= maxAngleRad;

    private static bool IsFinite(Vector3 v)
        => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    private void ClearActiveSpeakerOnly()
    {
        _activeSpeakerKey = string.Empty;
        _activeSpeakerActorAddress = nint.Zero;
        _activeSpeakerDrawPtr = nint.Zero;
        _lingerMissingSeconds = 0f;
        _hasSettledOnActiveSpeaker = false;
        _hasLockedTarget = false;
        _lockedHasCalib = false;
        _cinematicIncludedKeys.Clear();
    }

    private void ClearPanAndSpeakerState()
    {
        ClearActiveSpeakerOnly();
        _hasCurrentAim = false;
        _returningToVanilla = false;
        _angularVelocity = Vector3.Zero;
        _cinematicSceneSubjects.Clear();
    }

    private void ResetState()
    {
        _hasPrevRaw = false;
        _isCameraMoving = false;
        _consecutiveMovingFrames = 0;
        _staticStableSeconds = 0f;
        _lastDialogueCharCount = 0;
        _hasLastWrittenView = false;
        _renderedCalibByDrawPtr.Clear();
        _penumbraBaseTransformByDrawPtr.Clear();
        _actorBoneCacheByDrawPtr.Clear();
        ClearPanAndSpeakerState();
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _cplusIpc.LiveProfilesChanged -= OnLiveProfilesChanged;
        _cameraSceneUpdateHook?.Dispose();
        _cameraSceneUpdateHook = null;
        _cameraMatrixLoad = null;
        ResetState();
    }
}
