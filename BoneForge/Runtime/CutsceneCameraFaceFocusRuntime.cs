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
        Vector3 FaceWorld,
        Vector3 TopWorld,
        float ScaleX);

    private sealed class RenderedFaceCalibration
    {
        public nint ActorAddress;
        public Vector3 BaseWorldBottom;
        public Vector3 RenderedWorldBottom;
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
    private float _staticStableSeconds;
    private float _postMoveCooldownSeconds;

    // Cached unmodified camera frame & frustum for post-BoneForge re-sync and in-frame subject checks
    private nint _lastActiveSceneCamPtr;
    private Vector3 _lastRawCamPos;
    private Vector3 _lastRawUp = Vector3.UnitY;
    private Vector3 _lastRawForward = Vector3.UnitZ;
    private Vector3 _lastRawRight = Vector3.UnitX;
    private Vector3 _lastRawTrueUp = Vector3.UnitY;
    private float _lastRawTanHalfV = 0.414f;
    private float _lastRawTanHalfH = 0.736f;
    private float _lastFrameDefaultFocusDist = 3.0f;

    // Speaker & Point A -> Point B smooth panning state
    private string _activeSpeakerKey = string.Empty;
    private nint _activeSpeakerActorAddress;
    private nint _activeSpeakerDrawPtr;
    private float _silenceGraceSeconds;
    private int _lastDialogueCharCount;

    private bool _hasCurrentAim;
    private bool _returningToVanilla;
    private Vector3 _currentSmoothedDir = Vector3.UnitZ;
    private bool _panActive;
    private Vector3 _panStartDir = Vector3.UnitZ;
    private float _panElapsedSeconds;
    private float _panDurationSeconds;
    private bool _lastFrameModifiedCamera;

    // Ground-truth post-render calibration & short-lived Customize+ bone map cache
    private readonly Dictionary<nint, RenderedFaceCalibration> _renderedCalibByDrawPtr = [];
    private readonly Dictionary<nint, ActorBoneMapCacheEntry> _actorBoneCacheByDrawPtr = [];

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
            _lastActiveSceneCamPtr = (nint)gsc;
            _lastRawCamPos = rawPos;
            _lastRawForward = rawForward;
            _lastRawUp = rawUp;
            _lastRawRight = rawRight;
            _lastRawTrueUp = rawTrueUp;
            _lastRawTanHalfV = tanHalfV;
            _lastRawTanHalfH = tanHalfH;
            _lastFrameDefaultFocusDist = defaultFocusDist;

            if (shotState == CameraShotState.HardCut)
            {
                _lastFrameModifiedCamera = false;
                return ret;
            }

            // When the camera starts moving/panning on the same shot without a hard cut, smoothly pan
            // back to vanilla instead of snapping/cutting back to default position.
            if (shotState == CameraShotState.Moving)
            {
                ClearActiveSpeakerOnly();
                if (!_hasCurrentAim)
                {
                    _lastFrameModifiedCamera = false;
                    return ret;
                }

                if (!_returningToVanilla)
                {
                    _returningToVanilla = true;
                    StartPanToNewTarget(_currentSmoothedDir, forceSmoothReturn: true);
                }

                var returnDir = AdvanceSmoothPan(rawForward, rawForward, dt, forceSmoothReturn: true);
                if (IsNearlyAligned(returnDir, rawForward, 0.0012f))
                {
                    _hasCurrentAim = false;
                    _panActive = false;
                    _returningToVanilla = false;
                    _lastFrameModifiedCamera = false;
                    return ret;
                }

                ApplyLookDirectionToSceneCamera(gsc, rawPos, returnDir, rawUp, defaultFocusDist);
                _lastFrameModifiedCamera = true;
                return ret;
            }

            // Static or slow-zoom frame: wait briefly before acquiring a speaker, while continuing
            // any in-progress return pan seamlessly so there is never a snap.
            var resolved = false;
            var desiredDir = rawForward;
            var desiredDist = defaultFocusDist;

            if (_staticStableSeconds >= 0.04f && _postMoveCooldownSeconds <= 0f)
            {
                resolved = TryResolveSpeakingFrameDirection(
                    rawPos, rawForward, rawUp, rawRight, rawTrueUp, tanHalfV, tanHalfH, dt,
                    out desiredDir, out desiredDist);
            }

            if (!resolved && !_hasCurrentAim)
            {
                _lastFrameModifiedCamera = false;
                return ret;
            }

            if (!resolved)
            {
                if (!_returningToVanilla)
                {
                    _returningToVanilla = true;
                    StartPanToNewTarget(_currentSmoothedDir, forceSmoothReturn: false);
                }

                desiredDir = rawForward;
                desiredDist = defaultFocusDist;
            }
            else
            {
                _returningToVanilla = false;
            }

            var smoothedDir = AdvanceSmoothPan(desiredDir, rawForward, dt, forceSmoothReturn: _returningToVanilla && _postMoveCooldownSeconds > 0f);

            if (!resolved && IsNearlyAligned(smoothedDir, rawForward, 0.0008f))
            {
                _hasCurrentAim = false;
                _panActive = false;
                _returningToVanilla = false;
                _lastFrameModifiedCamera = false;
                return ret;
            }

            ApplyLookDirectionToSceneCamera(gsc, rawPos, smoothedDir, rawUp, desiredDist);
            _lastFrameModifiedCamera = true;
        }
        catch
        {
            // Never disrupt native camera updates.
        }

        return ret;
    }

    /// <summary>
    /// Re-applies the active view matrix after BeforeRender has updated Customize+ / BoneForge
    /// draw scales and Havok poses without advancing the pan timer or motion state machine.
    /// </summary>
    public void RefreshAfterBoneUpdates()
    {
        if (_disposed || !_config.EnableCutsceneSpeakerFaceFocus || !_lastFrameModifiedCamera)
            return;

        try
        {
            var sceneCamMgr = SceneCameraManager.Instance();
            if (sceneCamMgr == null)
                return;

            var gsc = sceneCamMgr->CurrentCamera;
            if (gsc == null || (nint)gsc != _lastActiveSceneCamPtr || gsc->RenderCamera == null)
                return;

            if (!_hasCurrentAim)
                return;

            Vector3 dirToApply;
            var distToApply = _lastFrameDefaultFocusDist;

            if (!_returningToVanilla &&
                !string.IsNullOrEmpty(_activeSpeakerKey) &&
                TryGetFreshSpeakerBounds(_lastRawCamPos, _lastRawForward, out var freshBounds))
            {
                ComputeOptimalFramingDirection(
                    _lastRawCamPos,
                    _lastRawForward,
                    _lastRawUp,
                    _lastRawTanHalfV,
                    freshBounds,
                    out var freshDesiredDir,
                    out distToApply);

                if (_panActive && _panDurationSeconds > 0.001f)
                {
                    var u = Math.Clamp(_panElapsedSeconds / _panDurationSeconds, 0f, 1f);
                    var ease = u * u * (3f - 2f * u);
                    dirToApply = SlerpDirection(_panStartDir, freshDesiredDir, ease);
                    _currentSmoothedDir = dirToApply;
                }
                else
                {
                    dirToApply = freshDesiredDir;
                    _currentSmoothedDir = dirToApply;
                }
            }
            else
            {
                dirToApply = _currentSmoothedDir;
            }

            ApplyLookDirectionToSceneCamera(gsc, _lastRawCamPos, dirToApply, _lastRawUp, distToApply);
        }
        catch
        {
            // Ignore transient refresh failures.
        }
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
            var cbPtr = (nint)charaBase;
            if (!TryReadLiveRenderedBounds(matchedObj, charaBase, out var renderedBounds))
                return;

            if (!TryComputeBaseBoundsFromLocalPoseOnly(matchedObj, charaBase, out var baseBounds))
                return;

            var now = Environment.TickCount64;
            if (_renderedCalibByDrawPtr.Count > 32)
                _renderedCalibByDrawPtr.Clear();

            _renderedCalibByDrawPtr[cbPtr] = new RenderedFaceCalibration
            {
                ActorAddress = (nint)matchedObj,
                BaseWorldBottom = baseBounds.BottomWorld,
                RenderedWorldBottom = renderedBounds.BottomWorld,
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
            _staticStableSeconds = 0f;
            _postMoveCooldownSeconds = 0f;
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
        if (posDelta > 0.14f || angleDelta > 0.10f || fovDelta > 0.04f)
        {
            _anchorRawPos = rawPos;
            _anchorRawForward = rawForward;
            _anchorRawFoV = rawFoV;
            _staticStableSeconds = 0f;
            _postMoveCooldownSeconds = 0f;
            _lastDialogueCharCount = 0;
            ClearPanAndSpeakerState();
            return CameraShotState.HardCut;
        }

        // Decompose position movement into dolly (zoom push-in/pull-out along look axis) vs lateral motion.
        var dollyDelta = MathF.Abs(Vector3.Dot(stepDelta, rawForward));
        var lateralDelta = (stepDelta - rawForward * Vector3.Dot(stepDelta, rawForward)).Length();

        var anchorDelta = rawPos - _anchorRawPos;
        var anchorLateralDrift = (anchorDelta - _anchorRawForward * Vector3.Dot(anchorDelta, _anchorRawForward)).Length();
        var anchorAngleDrift = AngleBetweenDirections(rawForward, _anchorRawForward);

        // Moving camera detection (pans, orbits, cranes, shakes, or fast zooms):
        // Note: slow zooms along rawForward (small dollyDelta / slow FoV zoom without angle or lateral shift)
        // are allowed to remain locked so we never fight or constantly reset on slow cutscene zoom-ins!
        if (angleDelta > 0.0012f ||
            lateralDelta > 0.0015f ||
            dollyDelta > 0.012f ||
            fovDelta > 0.0018f ||
            anchorAngleDrift > 0.008f ||
            anchorLateralDrift > 0.012f)
        {
            _anchorRawPos = rawPos;
            _anchorRawForward = rawForward;
            _anchorRawFoV = rawFoV;
            _staticStableSeconds = 0f;
            _postMoveCooldownSeconds = 0.20f;
            return CameraShotState.Moving;
        }

        // Allow continuous slow zoom-in/out along the gaze axis or slow FoV zoom to glide without tripping anchor drift.
        if (dollyDelta > 0.0001f || fovDelta > 0.00005f)
        {
            var dollyProj = Vector3.Dot(rawPos - _anchorRawPos, _anchorRawForward);
            _anchorRawPos += _anchorRawForward * dollyProj;
            _anchorRawFoV = rawFoV;
        }

        _staticStableSeconds = MathF.Min(10f, _staticStableSeconds + dt);
        _postMoveCooldownSeconds = MathF.Max(0f, _postMoveCooldownSeconds - dt);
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
            camPos, rawForward, rawRight, rawTrueUp, tanHalfV, tanHalfH,
            hasTalkBox, speakerName, hasSubtitle);
        if (candidate is not null)
        {
            _silenceGraceSeconds = 0f;
            var matched = candidate.Value;
            if (!string.Equals(_activeSpeakerKey, matched.SpeakerKey, StringComparison.Ordinal))
            {
                _activeSpeakerKey = matched.SpeakerKey;
                _activeSpeakerActorAddress = matched.ActorAddress;
                _activeSpeakerDrawPtr = matched.DrawPtr;
                StartPanToNewTarget(_hasCurrentAim ? _currentSmoothedDir : rawForward, forceSmoothReturn: false);
            }
            else
            {
                _activeSpeakerActorAddress = matched.ActorAddress;
                _activeSpeakerDrawPtr = matched.DrawPtr;
            }

            if (ComputeOptimalFramingDirection(camPos, rawForward, rawUp, tanHalfV, matched.Bounds, out desiredDir, out desiredDist))
                return true;
        }

        // Keep focus steady while Talk / TalkSubtitle stays open for our previously matched speaker,
        // provided they remain inside the vanilla frame.
        if ((hasTalkBox || hasSubtitle) &&
            !string.IsNullOrEmpty(_activeSpeakerKey) &&
            (string.IsNullOrEmpty(speakerName) || IsUnknownSpeakerName(speakerName)) &&
            TryGetFreshSpeakerBounds(camPos, rawForward, out var heldBounds) &&
            IsActorBoundsInVanillaFrame(camPos, rawForward, rawRight, rawTrueUp, tanHalfV, tanHalfH, in heldBounds) &&
            ComputeOptimalFramingDirection(camPos, rawForward, rawUp, tanHalfV, heldBounds, out desiredDir, out desiredDist))
        {
            _silenceGraceSeconds = 0f;
            return true;
        }

        // Brief grace window between consecutive voiced lines so the camera doesn't bob needlessly.
        if (!string.IsNullOrEmpty(_activeSpeakerKey))
        {
            _silenceGraceSeconds += dt;
            if (_silenceGraceSeconds < 0.45f &&
                TryGetFreshSpeakerBounds(camPos, rawForward, out var graceBounds) &&
                IsActorBoundsInVanillaFrame(camPos, rawForward, rawRight, rawTrueUp, tanHalfV, tanHalfH, in graceBounds) &&
                ComputeOptimalFramingDirection(camPos, rawForward, rawUp, tanHalfV, graceBounds, out desiredDir, out desiredDist))
            {
                return true;
            }

            ClearActiveSpeakerOnly();
            if (_hasCurrentAim)
                StartPanToNewTarget(_currentSmoothedDir, forceSmoothReturn: false);
        }

        return false;
    }

    private float GetEffectivePanSeconds(bool forceSmoothReturn)
    {
        float sec;
        if (_config.EnableCutsceneDynamicPanTime)
        {
            var t = Math.Clamp((_lastDialogueCharCount - 8) / 210f, 0f, 1f);
            sec = Math.Clamp(0.45f + t * (5.00f - 0.45f), 0.45f, 5.00f);
        }
        else
        {
            sec = Math.Clamp(_config.CutsceneSpeakerFaceFocusPanSeconds, 0f, 5f);
        }

        return forceSmoothReturn ? MathF.Max(sec, 0.45f) : sec;
    }

    private void StartPanToNewTarget(Vector3 fromDirection, bool forceSmoothReturn)
    {
        var duration = GetEffectivePanSeconds(forceSmoothReturn);
        _panStartDir = Vector3.Normalize(fromDirection);
        _currentSmoothedDir = _panStartDir;
        _hasCurrentAim = true;
        _panElapsedSeconds = 0f;
        _panDurationSeconds = duration;
        _panActive = duration > 0.001f;
    }

    private Vector3 AdvanceSmoothPan(Vector3 desiredDir, Vector3 rawForward, float dt, bool forceSmoothReturn)
    {
        desiredDir = Vector3.Normalize(desiredDir);

        if (!_hasCurrentAim)
            StartPanToNewTarget(rawForward, forceSmoothReturn);

        // When Dynamic Pan Time is off, reflect slider adjustments immediately; when Dynamic Pan Time is on
        // (or when returning smoothly on camera movement), keep the duration selected when the pan began.
        var activeDuration = _config.EnableCutsceneDynamicPanTime || forceSmoothReturn
            ? Math.Clamp(_panDurationSeconds, 0f, 5f)
            : GetEffectivePanSeconds(false);

        if (activeDuration <= 0.001f)
        {
            _panActive = false;
            _currentSmoothedDir = desiredDir;
            return desiredDir;
        }

        _panDurationSeconds = activeDuration;

        if (_panActive)
        {
            _panElapsedSeconds += dt;
            var u = Math.Clamp(_panElapsedSeconds / _panDurationSeconds, 0f, 1f);
            var ease = u * u * (3f - 2f * u);
            var dir = SlerpDirection(_panStartDir, desiredDir, ease);
            _currentSmoothedDir = dir;

            if (u >= 1f)
                _panActive = false;

            return dir;
        }

        var deltaAngle = AngleBetweenDirections(_currentSmoothedDir, desiredDir);
        if (deltaAngle > 0.0002f)
        {
            var followRate = Math.Clamp(dt * 12f, 0.05f, 1f);
            _currentSmoothedDir = SlerpDirection(_currentSmoothedDir, desiredDir, followRate);
        }
        else
        {
            _currentSmoothedDir = desiredDir;
        }

        return _currentSmoothedDir;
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
        var toBottom = bounds.BottomWorld - camPos;
        var toTop = bounds.TopWorld - camPos;

        var faceDist = toFace.Length();
        if (faceDist <= 0.05f || !IsFinite(toFace) || !IsFinite(toBottom) || !IsFinite(toTop))
        {
            desiredDir = rawForward;
            desiredDist = 3.0f;
            return false;
        }

        var dirFace = toFace / faceDist;
        var dirBottom = toBottom.LengthSquared() > 1e-4f ? Vector3.Normalize(toBottom) : dirFace;
        var dirTop = toTop.LengthSquared() > 1e-4f ? Vector3.Normalize(toTop) : dirFace;

        // Keep horizontal azimuth centered on the speaking actor's live scaled face.
        var toFaceHoriz = toFace - horizonUp * Vector3.Dot(toFace, horizonUp);
        if (toFaceHoriz.LengthSquared() < 1e-5f)
            toFaceHoriz = rawForward - horizonUp * Vector3.Dot(rawForward, horizonUp);
        if (toFaceHoriz.LengthSquared() < 1e-5f)
        {
            desiredDir = dirFace;
            desiredDist = MathF.Max(0.5f, faceDist);
            return true;
        }

        var horizDir = Vector3.Normalize(toFaceHoriz);

        var elevFace = MathF.Asin(Math.Clamp(Vector3.Dot(dirFace, horizonUp), -0.999f, 0.999f));
        var elevBottom = MathF.Asin(Math.Clamp(Vector3.Dot(dirBottom, horizonUp), -0.999f, 0.999f));
        var elevTop = MathF.Asin(Math.Clamp(Vector3.Dot(dirTop, horizonUp), -0.999f, 0.999f));

        var minElev = MathF.Min(elevBottom, MathF.Min(elevFace, elevTop));
        var maxElev = MathF.Max(elevTop, elevFace);

        var safeTanHalfV = Math.Clamp(tanHalfV, 0.04f, 4.0f);
        var maxHalfSpanRad = MathF.Atan(0.86f * safeTanHalfV);
        var modelSpan = maxElev - minElev;

        float desiredPitch;
        if (modelSpan <= 2f * maxHalfSpanRad)
        {
            // Entire scaled model fits within the frame: center the full body vertically.
            desiredPitch = 0.5f * (minElev + maxElev);
        }
        else
        {
            // Full body exceeds the frame: tilt downward to fit as much of the body as possible,
            // using the head (crown & face) as the top stopping point inside the upper frame edge.
            var crownStopPitch = maxElev - MathF.Atan(0.90f * safeTanHalfV);
            var faceStopPitch = elevFace - MathF.Atan(0.76f * safeTanHalfV);
            desiredPitch = MathF.Min(elevFace, MathF.Max(crownStopPitch, faceStopPitch));
        }

        desiredPitch = Math.Clamp(desiredPitch, -1.42f, 1.42f);
        desiredDir = Vector3.Normalize(horizDir * MathF.Cos(desiredPitch) + horizonUp * MathF.Sin(desiredPitch));
        desiredDist = MathF.Max(0.5f, faceDist);
        return IsFinite(desiredDir);
    }

    private static bool IsActorBoundsInVanillaFrame(
        Vector3 camPos,
        Vector3 rawForward,
        Vector3 rawRight,
        Vector3 rawTrueUp,
        float tanHalfV,
        float tanHalfH,
        in ActorScaledBounds bounds)
    {
        var anyInFront = false;
        var minNdcX = float.PositiveInfinity;
        var maxNdcX = float.NegativeInfinity;
        var minNdcY = float.PositiveInfinity;
        var maxNdcY = float.NegativeInfinity;
        var closestDepth = float.PositiveInfinity;

        Span<Vector3> samples =
        [
            bounds.BottomWorld,
            Vector3.Lerp(bounds.BottomWorld, bounds.TopWorld, 0.25f),
            Vector3.Lerp(bounds.BottomWorld, bounds.TopWorld, 0.50f),
            Vector3.Lerp(bounds.BottomWorld, bounds.TopWorld, 0.75f),
            bounds.FaceWorld,
            bounds.TopWorld,
        ];

        for (var i = 0; i < samples.Length; i++)
        {
            var rel = samples[i] - camPos;
            var depth = Vector3.Dot(rel, rawForward);
            if (depth <= 0.15f)
                continue;

            anyInFront = true;
            if (depth < closestDepth)
                closestDepth = depth;

            var x = Vector3.Dot(rel, rawRight);
            var y = Vector3.Dot(rel, rawTrueUp);
            var ndcX = x / (depth * tanHalfH);
            var ndcY = y / (depth * tanHalfV);

            if (ndcX < minNdcX) minNdcX = ndcX;
            if (ndcX > maxNdcX) maxNdcX = ndcX;
            if (ndcY < minNdcY) minNdcY = ndcY;
            if (ndcY > maxNdcY) maxNdcY = ndcY;
        }

        if (!anyInFront)
            return false;

        // Allow subtle shoulder width at horizontal edges while rejecting any off-screen speaker left/right.
        var bodyPadX = MathF.Min(0.16f, (0.28f * MathF.Max(0.25f, MathF.Abs(bounds.ScaleX))) / (closestDepth * tanHalfH));
        var horizLimit = 0.98f + bodyPadX;
        if (maxNdcX < -horizLimit || minNdcX > horizLimit)
            return false;

        // Ensure face itself isn't far off-screen horizontally when face is in front.
        var faceRel = bounds.FaceWorld - camPos;
        var faceDepth = Vector3.Dot(faceRel, rawForward);
        if (faceDepth > 0.15f)
        {
            var faceNdcX = Vector3.Dot(faceRel, rawRight) / (faceDepth * tanHalfH);
            if (MathF.Abs(faceNdcX) > horizLimit)
                return false;
        }

        // Body vertical span must overlap the vanilla vertical viewport (tall scaled faces cropped above +1.0 still pass!).
        return maxNdcY >= -1.04f && minNdcY <= 1.04f;
    }

    private readonly record struct SpeakerCandidate(
        string SpeakerKey,
        nint ActorAddress,
        nint DrawPtr,
        ActorScaledBounds Bounds);

    private SpeakerCandidate? FindSpeakingActor(
        Vector3 camPos,
        Vector3 rawForward,
        Vector3 rawRight,
        Vector3 rawTrueUp,
        float tanHalfV,
        float tanHalfH,
        bool hasTalkBox,
        string speakerName,
        bool hasSubtitle)
    {
        var gom = CSGameObjectManager.Instance();
        if (gom == null)
            return null;

        var hasNamedSpeaker = hasTalkBox && !string.IsNullOrEmpty(speakerName) && !IsUnknownSpeakerName(speakerName);
        var requireActiveLips = !hasNamedSpeaker;

        if (!hasTalkBox && !hasSubtitle)
            requireActiveLips = true;

        SpeakerCandidate? best = null;
        var bestScore = float.NegativeInfinity;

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
            if (!TryResolveActualScaledBoundsWorld(csObj, charaBase, out var bounds))
                continue;

            if (!IsActorBoundsInVanillaFrame(camPos, rawForward, rawRight, rawTrueUp, tanHalfV, tanHalfH, in bounds))
                continue;

            var isLipsPlaying = IsCharacterLipSyncActive(chara);
            if (requireActiveLips && !isLipsPlaying)
                continue;

            var score = 0f;

            var objIdx = csObj->ObjectIndex;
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

            var candidateKey = $"0x{(nint)csObj:X}:{objIdx}:{(nint)charaBase->Skeleton:X}";
            if (string.Equals(candidateKey, _activeSpeakerKey, StringComparison.Ordinal))
                score += 250f;

            if (score > bestScore)
            {
                bestScore = score;
                best = new SpeakerCandidate(candidateKey, (nint)csObj, (nint)charaBase, bounds);
            }
        }

        if (hasNamedSpeaker && bestScore < 4000f)
            return null;

        return best;
    }

    private bool TryGetFreshSpeakerBounds(Vector3 camPos, Vector3 rawForward, out ActorScaledBounds bounds)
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
            if (!TryResolveActualScaledBoundsWorld(csObj, charaBase, out bounds))
                return false;

            return Vector3.Dot(bounds.FaceWorld - camPos, rawForward) > 0.05f ||
                   Vector3.Dot(bounds.BottomWorld - camPos, rawForward) > 0.05f;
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

            // If live rendering showed a meaningful extra scaling/offset not yet captured by the simulated map
            // (e.g. unsaved live edits in Customize+ editor, or an external posing tool like Brio/Ktisis),
            // apply the calibrated world deltas directly on top of the current frame's animated base bounds.
            if (Vector3.DistanceSquared(calibFaceDelta, simFaceDelta) > 0.00025f)
            {
                var calBottom = baseBounds.BottomWorld + (calib.RenderedWorldBottom - calib.BaseWorldBottom);
                var calFace = baseBounds.FaceWorld + calibFaceDelta;
                var calTop = baseBounds.TopWorld + (calib.RenderedWorldTop - calib.BaseWorldTop);
                if (IsFinite(calBottom) && IsFinite(calFace) && IsFinite(calTop))
                {
                    bounds = new ActorScaledBounds(calBottom, calFace, calTop, simBounds.ScaleX);
                    return true;
                }
            }
        }

        bounds = simBounds;
        return IsFinite(bounds.BottomWorld) && IsFinite(bounds.FaceWorld) && IsFinite(bounds.TopWorld);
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

    private bool TryComputeBaseBoundsFromLocalPoseOnly(CSGameObject* csObj, CharacterBase* charaBase, out ActorScaledBounds baseBounds)
        => TryComputeSimulatedActorBounds(csObj, charaBase, null, out baseBounds, out _);

    private bool TryComputeSimulatedActorBounds(
        CSGameObject* csObj,
        CharacterBase* charaBase,
        IReadOnlyDictionary<string, CustomizePlusBoneTransform>? boneTransforms,
        out ActorScaledBounds baseBounds,
        out ActorScaledBounds simBounds)
    {
        baseBounds = default;
        simBounds = default;

        if (!TryReadDrawTransform(charaBase, out var curDrawPos, out var curDrawRot, out var curDrawScale))
            return false;

        var cbPtr = (nint)charaBase;
        var baseDrawScale = _skeletonService.TryGetTrackedDrawScale(cbPtr, out var trackedBaseScale, out var trackedWrittenScale) &&
                            Vector3.DistanceSquared(curDrawScale, trackedWrittenScale) < 1e-4f
            ? trackedBaseScale
            : curDrawScale;

        var baseDrawPos = _skeletonService.TryGetTrackedDrawPosition(cbPtr, out var trackedBasePos, out var trackedWrittenPos) &&
                          Vector3.DistanceSquared(curDrawPos, trackedWrittenPos) < 1e-4f
            ? trackedBasePos
            : curDrawPos;

        var effectiveDrawScale = curDrawScale;
        var effectiveDrawPos = curDrawPos;

        if (boneTransforms is not null && boneTransforms.TryGetValue("n_root", out var rawRoot))
        {
            var rootTr = SanitizeBoneTransform(rawRoot);
            if (IsModifiedScale(rootTr.Scaling))
            {
                // If tracked by SkeletonService, curDrawScale already equals baseDrawScale * rootTr.Scaling.
                // Otherwise, if Customize+ ArmatureManager wrote DrawObject.Object.Scale = rootTr.Scaling, keep curDrawScale.
                // Only multiply on Frame 0 before OnRender() has ever initialized DrawObject.Object.Scale for this actor.
                if (_skeletonService.TryGetTrackedDrawScale(cbPtr, out _, out _))
                {
                    effectiveDrawScale = curDrawScale;
                }
                else if (Vector3.DistanceSquared(curDrawScale, rootTr.Scaling) < 1e-4f)
                {
                    effectiveDrawScale = curDrawScale;
                }
                else if (!_renderedCalibByDrawPtr.ContainsKey(cbPtr))
                {
                    effectiveDrawScale = curDrawScale * rootTr.Scaling;
                }
            }

            if (rootTr.Translation != Vector3.Zero)
            {
                var actorPos = new Vector3(csObj->Position.X, csObj->Position.Y, csObj->Position.Z);
                if (IsFinite(actorPos) &&
                    Vector3.DistanceSquared(curDrawPos, actorPos + rootTr.Translation) > 1e-4f &&
                    Vector3.DistanceSquared(curDrawPos, actorPos) < 1e-3f)
                {
                    effectiveDrawPos = curDrawPos + rootTr.Translation;
                }
            }
        }

        var skeleton = charaBase->Skeleton;
        if (skeleton == null || skeleton->PartialSkeletons == null || skeleton->PartialSkeletonCount <= 0)
        {
            var bf = baseDrawPos + Vector3.UnitY * (1.45f * MathF.Abs(baseDrawScale.Y));
            var sf = effectiveDrawPos + Vector3.UnitY * (1.45f * MathF.Abs(effectiveDrawScale.Y));
            var bt = baseDrawPos + Vector3.UnitY * (1.58f * MathF.Abs(baseDrawScale.Y));
            var st = effectiveDrawPos + Vector3.UnitY * (1.58f * MathF.Abs(effectiveDrawScale.Y));
            baseBounds = new ActorScaledBounds(baseDrawPos, bf, bt, baseDrawScale.X);
            simBounds = new ActorScaledBounds(effectiveDrawPos, sf, st, effectiveDrawScale.X);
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
                chosenBaseModelFace = baseFaceP;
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

                    var baseEarWorld = baseDrawPos + Vector3.Transform(_simBase1[bIdx].Pos * baseDrawScale, curDrawRot);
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

        var minBaseTopY = baseWorldFace.Y + 0.11f * MathF.Abs(baseDrawScale.Y);
        if (baseWorldTop.Y < minBaseTopY)
            baseWorldTop = new Vector3(baseWorldFace.X, minBaseTopY, baseWorldFace.Z);

        var minSimTopY = simWorldFace.Y + 0.11f * MathF.Abs(effectiveDrawScale.Y);
        if (simWorldTop.Y < minSimTopY)
            simWorldTop = new Vector3(simWorldFace.X, minSimTopY, simWorldFace.Z);

        baseBounds = new ActorScaledBounds(baseWorldBottom, baseWorldFace, baseWorldTop, baseDrawScale.X);
        simBounds = new ActorScaledBounds(simWorldBottom, simWorldFace, simWorldTop, effectiveDrawScale.X);
        return IsFinite(baseWorldBottom) && IsFinite(baseWorldFace) && IsFinite(baseWorldTop) &&
               IsFinite(simWorldBottom) && IsFinite(simWorldFace) && IsFinite(simWorldTop);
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
            var wf = drawPos + Vector3.UnitY * (1.45f * MathF.Abs(drawScale.Y));
            var wt = drawPos + Vector3.UnitY * (1.58f * MathF.Abs(drawScale.Y));
            bounds = new ActorScaledBounds(drawPos, wf, wt, drawScale.X);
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
        Vector3 topWorld = drawPos + Vector3.UnitY * (1.58f * MathF.Abs(drawScale.Y));
        if (liveKao0 is { } k0Head)
        {
            var crownModel = k0Head.Pos + Vector3.Transform(new Vector3(0f, 0.165f * k0Head.Scale.Y, 0.01f * k0Head.Scale.Z), k0Head.Rot);
            var cw = drawPos + Vector3.Transform(crownModel * drawScale, drawRot);
            if (IsFinite(cw))
                topWorld = cw;
        }
        else if (kubiIdx0 >= 0 && TryReadModelTransform(pose0->ModelPose.Data + kubiIdx0, out var nkp, out var nkr, out var nks))
        {
            var crownModel = nkp + Vector3.Transform(new Vector3(0f, 0.26f * nks.Y, 0.01f * nks.Z), nkr);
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
        var minTopY = resolvedFace.Y + 0.11f * MathF.Abs(drawScale.Y);
        if (topWorld.Y < minTopY)
            topWorld = new Vector3(resolvedFace.X, minTopY, resolvedFace.Z);

        bounds = new ActorScaledBounds(bottomWorld, resolvedFace, topWorld, drawScale.X);
        return IsFinite(bottomWorld) && IsFinite(resolvedFace) && IsFinite(topWorld);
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

                var propTrans = tr.PropagateTranslation && tr.Translation != Vector3.Zero;
                var propRot = tr.PropagateRotation && tr.RotationDeg != Vector3.Zero;
                var propScale = tr.PropagateScale &&
                    (tr.Scaling != Vector3.One || (tr.ChildScalingIndependent && tr.ChildScaling != Vector3.One));

                if (propTrans || propRot || propScale)
                {
                    var deltaPos = propTrans ? (newPos - initialPos) : Vector3.Zero;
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
                        var offset = child.Pos - initialPos;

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

                        child.Pos = initialPos + deltaPos + offset;

                        modelArray[c] = child;

                        var grand = childLists[c];
                        for (var g = 0; g < grand.Count; g++)
                            _simPropQueue.Enqueue(grand[g]);
                    }
                }
            }
        }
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
        var crown = new Vector3(0f, 1.58f, 0f);
        if (kaoIdx >= 0 && kaoIdx < count)
        {
            var h = sim[kaoIdx];
            crown = h.Pos + Vector3.Transform(new Vector3(0f, 0.165f * h.Scale.Y, 0.01f * h.Scale.Z), h.Rot);
        }
        else if (kubiIdx >= 0 && kubiIdx < count)
        {
            var nk = sim[kubiIdx];
            crown = nk.Pos + Vector3.Transform(new Vector3(0f, 0.26f * nk.Scale.Y, 0.01f * nk.Scale.Z), nk.Rot);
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
        (tr.PropagateScale && tr.ChildScalingIndependent && tr.ChildScaling != Vector3.One);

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

    private static float AngleBetweenDirections(Vector3 a, Vector3 b)
    {
        var dot = Math.Clamp(Vector3.Dot(a, b), -1f, 1f);
        return MathF.Acos(dot);
    }

    private static Vector3 SlerpDirection(Vector3 fromDir, Vector3 toDir, float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        var a = Vector3.Normalize(fromDir);
        var b = Vector3.Normalize(toDir);
        var dot = Math.Clamp(Vector3.Dot(a, b), -1f, 1f);

        if (dot > 0.9999f)
            return Vector3.Normalize(Vector3.Lerp(a, b, t));

        if (dot < -0.9995f)
        {
            var ortho = MathF.Abs(a.Y) < 0.9f
                ? Vector3.Normalize(Vector3.Cross(a, Vector3.UnitY))
                : Vector3.Normalize(Vector3.Cross(a, Vector3.UnitX));
            var rotHalf = Quaternion.CreateFromAxisAngle(ortho, MathF.PI * t);
            return Vector3.Normalize(Vector3.Transform(a, rotHalf));
        }

        var axis = Vector3.Cross(a, b);
        var axisLen = axis.Length();
        if (axisLen < 1e-6f)
            return Vector3.Normalize(Vector3.Lerp(a, b, t));

        var angle = MathF.Acos(dot);
        var rot = Quaternion.CreateFromAxisAngle(axis / axisLen, angle * t);
        return Vector3.Normalize(Vector3.Transform(a, rot));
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
        _silenceGraceSeconds = 0f;
    }

    private void ClearPanAndSpeakerState()
    {
        ClearActiveSpeakerOnly();
        _hasCurrentAim = false;
        _returningToVanilla = false;
        _panActive = false;
        _panElapsedSeconds = 0f;
        _lastFrameModifiedCamera = false;
    }

    private void ResetState()
    {
        _hasPrevRaw = false;
        _staticStableSeconds = 0f;
        _postMoveCooldownSeconds = 0f;
        _lastDialogueCharCount = 0;
        _lastActiveSceneCamPtr = nint.Zero;
        _renderedCalibByDrawPtr.Clear();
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
