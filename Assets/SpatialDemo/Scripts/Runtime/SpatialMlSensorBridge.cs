using System;
using System.Threading.Tasks;
using Holosight.Vision;
using UnityEngine;
using UnityEngine.Android;
#if !ENABLE_PICO_OPENXR_SDK
using ByteDance.PICO.SecureMR;
using ByteDance.PICO.XR;
#endif
#if PICO_MS_SDK
using ByteDance.PICO.SpatialAdapter;
#endif

namespace SpatialDemo.Runtime
{
    /// <summary>
    /// Official PICO OS 6.3 PICO Spatial Mode (`isSpatialAdapter=true`, `PICO_MS_SDK`) Sensor Bridge:
    ///   - Uses `ByteDance.PICO.SecureMR` (`SpatialML`) -> automatically routed via `SecureMRBackendRouter` to `SecureMRBackendSpatial`!
    ///   - Pipeline A (Rectified VST Stereo RGB + Intrinsics + Camera-to-World):
    ///       * `RectifiedVstAccessOperator` -> "left image", "right image", "timestamp", "camera matrix"
    ///       * `CameraSpaceToWorldOperator` -> "timestamp" => "left" 4x4 matrix
    ///       * Controlled readback via `ReadbackBufferAsync` into Unity `RgbView` + RGBA32 `LeftPreviewTexture`
    ///   - Pipeline B (Isolated Fault-Tolerant Depth Probe):
    ///       * `DepthOperator` -> SetResult("depth map", depthLocalRef) => global float32 [128, 160] tensor
    ///       * Auto-detects ROM depth unit (meters vs millimeters), logs exact raw min/max range & valid pixel ratio
    ///       * Populates colleague's `IDepthSensor` (`DepthFrame`) + live Turbo pseudo-color RGBA32 `DepthPreviewTexture`
    ///   - Strictly avoids GameObject/Asset instantiation in `Awake()` per PICO Spatial Known Issues!
    ///   - In Unity Editor: runs clean SimulatedDepthCamera + SceneLayer RGB camera for full offline verification.
    /// </summary>
    public sealed class SpatialMlSensorBridge : MonoBehaviour, IDepthSensor
    {
        public const int VstWidth    = 640;
        public const int VstHeight   = 480;
        public const int DepthWidth  = 160;
        public const int DepthHeight = 128;

        [Header("Editor Simulation Mount")]
        public Transform editorSensorMount;
        public float captureHz = 30f;
        public bool simulateNoiseInEditor = true;

        // Live Diagnostics Telemetry (displayed on collapsible Space Pro SpatialML Diagnostics HUD!)
        public bool IsHardwareMode { get; private set; }
        public bool IsVstReady { get; private set; }
        public bool IsDepthReady { get; private set; }
        public bool HasRightEye { get; private set; }
        public float VstFps { get; private set; }
        public float DepthFps { get; private set; }
        public float ValidDepthRatio { get; private set; }
        public float CenterDepthMeters { get; private set; } = float.NaN;
        public float RawDepthMin { get; private set; }
        public float RawDepthMax { get; private set; }
        public string DetectedDepthUnit { get; private set; } = "m";
        public string BackendTag { get; private set; } = "SpatialML (SpatialAdapter)";
        public string VstStatus { get; private set; } = "等待初始化...";
        public string DepthStatus { get; private set; } = "等待初始化...";

        public RgbView LatestLeftView { get; private set; }
        public RgbView LatestRightView { get; private set; }
        public Pose LatestLeftCamWorldPose { get; private set; } = Pose.identity;
        public bool HasCameraWorldPose { get; private set; }
        public float IntrinsicsFx => _fx;
        public float IntrinsicsFy => _fy;
        public float IntrinsicsCx => _cx;
        public float IntrinsicsCy => _cy;
        public string ExtrinsicModeTag { get; private set; } = "HMD";

        public Texture2D LeftPreviewTexture { get; private set; }
        public Texture2D DepthPreviewTexture { get; private set; }
        public bool PreviewUploadEnabled { get; set; } = true;

        private Texture2D _leftTexA, _leftTexB;
        private Texture2D _depthTexA, _depthTexB;
        private bool _leftUseB, _depthUseB;
        private float _nextLeftPreviewTime, _nextDepthPreviewTime;
        private bool _loggedHwVstCalib, _loggedHwDepthCalib;
        // Local submission times only. DepthOperator has no exposure timestamp.
        public long FrameId { get; private set; }
        public double FrameSubmittedAt { get; private set; }
        public double DepthSubmittedAt { get; private set; }
        public bool FreshDepth => IsDepthReady && (!IsHardwareMode ||
            TrackingPolicy.DepthFresh(Time.realtimeSinceStartupAsDouble, FrameSubmittedAt, DepthSubmittedAt));
        private bool _intrinsicsReady;
        private bool _hwHasValidLeftOp;
        private Pose _hwCachedLeftOpPose = Pose.identity;
        private bool _handPermRequested;

        private Color32[] _leftPixels;
        private Color32[] _rightPixels;
        private readonly float[] _depthMeters = new float[DepthWidth * DepthHeight];
        private Color32[] _depthPreviewColors;
        private DepthFrame _latestDepthFrame;

        private float _fx = 260f, _fy = 260f, _cx = 159.5f, _cy = 119.5f;
        private float _dfx = 60f, _dfy = 64f, _dcx = 79.5f, _dcy = 63.5f;

        private bool _started;
        private bool _captureActive;

        public void SetCaptureActive(bool active)
        {
            if(_captureActive==active)return;
            _captureActive=active;
            if(!_started)return;
            if(!active)
            {
                IsVstReady=IsDepthReady=HasRightEye=HasCameraWorldPose=false;
                if(IsHardwareMode)ShutdownAll();
            }
            else if(IsHardwareMode)TryRequestPermissionsAndInitSpatialMl();
        }
        private bool _permRequested;
        private bool _vstBusy;
        private bool _depthBusy;
        private float _nextTick;
        private int _vstCnt, _depCnt;
        private float _vstWin, _depWin;

        // Editor simulation objects (created ONLY in Start(), never Awake()!)
        private SimulatedDepthCamera _edDepth;
        private Camera _edRgbCam;
        private Camera _edRightRgbCam;
        private RenderTexture _edRgbRt;
        private RenderTexture _edRightRgbRt;
        private Texture2D _edRgbReadback;
        private const float EditorStereoBaseline = 0.064f; // Matches PICO Space Pro 64mm IPD!

#if !ENABLE_PICO_OPENXR_SDK && UNITY_ANDROID && !UNITY_EDITOR
        private Provider _smrProvider;
        private Pipeline _vstPipeline;
        private TensorMapping _vstMap;
        private Tensor _gLeftImg, _gCamMat, _gLeftWorldMat, _gRightWorldMat;

        private Pipeline _depthPipeline;
        private TensorMapping _depthMap;
        private Tensor _gDepth;
        private bool _vstPipelineOk;
        private bool _depthPipelineOk;
        private bool _vstSubmitted;
        private bool _depthSubmitted;
        private double _vstSubmitTime, _depthSubmitTime, _retryCalibrationAt;
        private int _generation;
        private bool _headReady;
        private bool _focused = true;
        private Pose _pendingVstHmdPose = Pose.identity;
        private float _hardwareStereoBaseline = 0.064f;
        private float _permRetryTimer;
        private float _smrNextRetryTime;
        private int _smrRetryCount;
        private bool _isEmulatorHost;
#endif

        private void Start()
        {
            IsHardwareMode = !Application.isEditor;
            var flow=GetComponent<SpatialWeekendController>();
            _captureActive=flow==null || !flow.PickingDevice && !flow.Previewing;
#if !ENABLE_PICO_OPENXR_SDK && UNITY_ANDROID && !UNITY_EDITOR
            string dm = (SystemInfo.deviceModel ?? "").ToLowerInvariant();
            _isEmulatorHost = dm.Contains("swan_x86_64") || dm.Contains("emulator");
#endif
            _leftPixels = new Color32[VstWidth * VstHeight];
            _rightPixels = new Color32[VstWidth * VstHeight];
            _depthPreviewColors = new Color32[DepthWidth * DepthHeight];

            // Spatial Engine supports RGBA32 dynamic texture upload cleanly (double-buffered for reliable RawImageManager refresh!)
            _leftTexA  = new Texture2D(VstWidth, VstHeight, TextureFormat.RGBA32, false);
            _leftTexB  = new Texture2D(VstWidth, VstHeight, TextureFormat.RGBA32, false);
            _depthTexA = new Texture2D(DepthWidth, DepthHeight, TextureFormat.RGBA32, false);
            _depthTexB = new Texture2D(DepthWidth, DepthHeight, TextureFormat.RGBA32, false);
            LeftPreviewTexture = _leftTexA;
            DepthPreviewTexture = _depthTexA;
            FillBlankPreviews();

            _vstWin = Time.unscaledTime;
            _depWin = Time.unscaledTime;

            if (IsHardwareMode)
            {
                BackendTag = "SpatialML (SpatialAdapter)";
                if (_captureActive) TryRequestPermissionsAndInitSpatialMl();
            }
            else
            {
                BackendTag = "Editor 仿真 (SpatialML 协议)";
                InitEditorSimulation();
            }
            _started = true;
        }

        private void OnEnable()
        {
            if (_started && !IsHardwareMode) InitEditorSimulation();
        }

        private void OnDisable()
        {
            ShutdownAll();
        }

        private void OnDestroy()
        {
            Dispose();
        }

        private void InitEditorSimulation()
        {
            if (editorSensorMount == null) return;

            _edDepth = new SimulatedDepthCamera(editorSensorMount);
            _edDepth.SimulateNoise = simulateNoiseInEditor;

            var go = new GameObject("SpatialDemo_EditorRgbCam");
            go.hideFlags = HideFlags.DontSave;
            go.transform.SetParent(editorSensorMount, false);
            _edRgbCam = go.AddComponent<Camera>();
            _edRgbCam.enabled = false;
            _edRgbCam.cullingMask = 1 << SimulatedRgbCamera.SceneLayer;
            _edRgbCam.clearFlags = CameraClearFlags.SolidColor;
            // Realistic dark studio wall backdrop (so background is NEVER misclassified as white Joy-Con shell!)
            _edRgbCam.backgroundColor = new UnityEngine.Color(0.22f, 0.26f, 0.32f, 1f);
            _edRgbCam.nearClipPlane = 0.08f;
            _edRgbCam.farClipPlane = 2.5f;
            _edRgbCam.fieldOfView = 55f;
            _edRgbCam.aspect = (float)VstWidth / VstHeight;
            _edRgbCam.allowHDR = false;
            _edRgbCam.allowMSAA = false;

            // Matched Right-Eye Stereo VST Camera (64mm IPD, matching PICO Space Pro RectifiedVstAccessOperator!)
            var goR = new GameObject("SpatialDemo_EditorRightRgbCam");
            goR.hideFlags = HideFlags.DontSave;
            goR.transform.SetParent(editorSensorMount, false);
            goR.transform.localPosition = new Vector3(EditorStereoBaseline, 0f, 0f);
            goR.transform.localRotation = Quaternion.identity;
            _edRightRgbCam = goR.AddComponent<Camera>();
            _edRightRgbCam.enabled = false;
            _edRightRgbCam.cullingMask = 1 << SimulatedRgbCamera.SceneLayer;
            _edRightRgbCam.clearFlags = CameraClearFlags.SolidColor;
            _edRightRgbCam.backgroundColor = _edRgbCam.backgroundColor;
            _edRightRgbCam.nearClipPlane = 0.08f;
            _edRightRgbCam.farClipPlane = 2.5f;
            _edRightRgbCam.fieldOfView = 55f;
            _edRightRgbCam.aspect = (float)VstWidth / VstHeight;
            _edRightRgbCam.allowHDR = false;
            _edRightRgbCam.allowMSAA = false;

            float tanHalfV = Mathf.Tan(_edRgbCam.fieldOfView * 0.5f * Mathf.Deg2Rad);
            _fy = VstHeight * 0.5f / tanHalfV;
            _fx = _fy;
            _cx = (VstWidth - 1) * 0.5f;
            _cy = (VstHeight - 1) * 0.5f;

            _edRgbRt = new RenderTexture(VstWidth, VstHeight, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            _edRgbRt.Create();
            _edRgbCam.targetTexture = _edRgbRt;
            _edRightRgbRt = new RenderTexture(VstWidth, VstHeight, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            _edRightRgbRt.Create();
            _edRightRgbCam.targetTexture = _edRightRgbRt;
            _edRgbReadback = new Texture2D(VstWidth, VstHeight, TextureFormat.RGBA32, false);

            VstStatus = $"Editor 双目VST {VstWidth}x{VstHeight} 就绪";
            DepthStatus = $"Editor Depth {DepthWidth}x{DepthHeight} 就绪";
        }

        private void OnApplicationFocus(bool hasFocus)
        {
#if !ENABLE_PICO_OPENXR_SDK && UNITY_ANDROID && !UNITY_EDITOR
            _focused = hasFocus;
            InvalidateFrames();
            if (hasFocus && _started && IsHardwareMode && _smrProvider == null)
            {
                TryRequestPermissionsAndInitSpatialMl();
            }
#endif
        }

        private void TryRequestPermissionsAndInitSpatialMl()
        {
            if(!_captureActive)return;
#if !ENABLE_PICO_OPENXR_SDK && UNITY_ANDROID && !UNITY_EDITOR
            const string permSpatial = "com.picovr.permission.SPATIAL_DATA";
            const string permHand    = "com.picovr.permission.HAND_TRACKING";
            bool hasCam  = Permission.HasUserAuthorizedPermission(Permission.Camera);
            bool hasSpa  = Permission.HasUserAuthorizedPermission(permSpatial);
            bool hasHand = Permission.HasUserAuthorizedPermission(permHand);

            if (!hasCam || !hasSpa)
            {
                if (!_permRequested)
                {
                    _permRequested = true;
                    _handPermRequested = true;
                    VstStatus = "等待 CAMERA / SPATIAL_DATA / 手势权限...";
                    DepthStatus = "等待空间数据权限...";
                    var cb = new PermissionCallbacks();
                    cb.PermissionGranted += _ =>
                    {
                        if (Permission.HasUserAuthorizedPermission(Permission.Camera) &&
                            Permission.HasUserAuthorizedPermission(permSpatial))
                        {
                            TryInitSpatialMlProvider();
                        }
                    };
                    cb.PermissionDenied += permName =>
                    {
                        VstStatus = "权限提示: " + permName;
                        // If CAMERA is granted even when optional perms denied, still initialize VST cleanly!
                        if (Permission.HasUserAuthorizedPermission(Permission.Camera))
                            TryInitSpatialMlProvider();
                    };
                    Permission.RequestUserPermissions(new[] { Permission.Camera, permSpatial, permHand }, cb);
                }
                else if (hasCam)
                {
                    // After user dismissed dialog with CAMERA allowed, proceed cleanly without hanging forever!
                    _permRetryTimer += Time.unscaledDeltaTime;
                    if (_permRetryTimer > 1.5f) TryInitSpatialMlProvider();
                }
                return;
            }
            if (!hasHand && !_handPermRequested)
            {
                // Request PICO OS 6 runtime HAND_TRACKING permission non-blockingly so XR Hands & bare-hand gestures activate!
                _handPermRequested = true;
                Permission.RequestUserPermission(permHand);
            }
            TryInitSpatialMlProvider();
#endif
        }

        private void TryInitSpatialMlProvider()
        {
            if(!_captureActive)return;
#if !ENABLE_PICO_OPENXR_SDK && UNITY_ANDROID && !UNITY_EDITOR
            if (_smrProvider != null) return;
            if (_isEmulatorHost)
            {
                VstStatus = "PICO 6.3 模拟器 (无物理 VST 相机)";
                DepthStatus = "PICO 6.3 模拟器 (空间预览模式)";
                return;
            }
            if (_smrRetryCount >= 4 || Time.unscaledTime < _smrNextRetryTime) return;
            _smrRetryCount++;
            _smrNextRetryTime = Time.unscaledTime + 5.0f;
            try
            {
                // Explicitly disable SpatialML's floating rendering container (0,0,0) per PICO OS 6.3 Full Stage workflow!
                // Auto-routes to SecureMRBackendSpatial when PXR_ProjectSetting.isSpatialAdapter == true.
                _smrProvider = new Provider(VstWidth, VstHeight, 0, 0, 0);
                VstStatus = "SpatialML Provider 已建立 (无悬浮窗)";
            }
            catch (Exception ex)
            {
                VstStatus = "Provider 创建失败: " + ex.Message;
                DepthStatus = "依赖 Provider";
                Debug.LogWarning("[SpatialML] Provider init failed: " + ex);
                return;
            }

            // Pipeline A: RectifiedVstAccessOperator + CameraSpaceToWorldOperator (bind BOTH required "right" & "left"!)
            try
            {
                _vstPipeline = _smrProvider.CreatePipeline();
                var imgShape = new TensorShape(VstHeight, VstWidth);
                var mat3Shape = new TensorShape(3, 3);
                var mat4Shape = new TensorShape(4, 4);
                var tsShape = new TensorShape(1);

                _gLeftImg       = _smrProvider.CreateTensor<byte, Matrix>(3, imgShape);
                _gCamMat        = _smrProvider.CreateTensor<float, Matrix>(1, mat3Shape);
                _gLeftWorldMat  = _smrProvider.CreateTensor<float, Matrix>(1, mat4Shape);
                _gRightWorldMat = _smrProvider.CreateTensor<float, Matrix>(1, mat4Shape);

                var lLeftRef       = _vstPipeline.CreateTensorReference<byte, Matrix>(3, imgShape);
                var lCamRef        = _vstPipeline.CreateTensorReference<float, Matrix>(1, mat3Shape);
                var lTsLocal       = _vstPipeline.CreateTensor<int, TimeStamp>(4, tsShape);
                var lLeftWorldRef  = _vstPipeline.CreateTensorReference<float, Matrix>(1, mat4Shape);
                var lRightWorldRef = _vstPipeline.CreateTensorReference<float, Matrix>(1, mat4Shape);

                var vstOp = _vstPipeline.CreateOperator<RectifiedVstAccessOperator>();
                vstOp.SetResult("left image", lLeftRef);
                vstOp.SetResult("timestamp", lTsLocal);
                vstOp.SetResult("camera matrix", lCamRef);

                var c2wOp = _vstPipeline.CreateOperator<CameraSpaceToWorldOperator>();
                c2wOp.SetOperand("timestamp", lTsLocal);
                c2wOp.SetResult("right", lRightWorldRef);
                c2wOp.SetResult("left", lLeftWorldRef);

                _vstMap = _vstPipeline.CreateTensorMapping();
                _vstMap.Set(lLeftRef,       _gLeftImg);
                _vstMap.Set(lCamRef,        _gCamMat);
                _vstMap.Set(lLeftWorldRef,  _gLeftWorldMat);
                _vstMap.Set(lRightWorldRef, _gRightWorldMat);

                _vstSubmitted = false;
                _vstPipelineOk = true;
                VstStatus = "VST Pipeline 就绪, 等待首帧回读";
            }
            catch (Exception ex)
            {
                _vstPipelineOk = false;
                VstStatus = "VST Pipeline 失败: " + ex.Message;
                Debug.LogWarning("[SpatialML] VST Pipeline failed: " + ex);
            }

            // Pipeline B (Isolated): DepthOperator -> SetResult("depth map", ...)
            try
            {
                _depthPipeline = _smrProvider.CreatePipeline();
                var dShape = new TensorShape(DepthHeight, DepthWidth);
                _gDepth = _smrProvider.CreateTensor<float, Matrix>(1, dShape);
                var lDepthRef = _depthPipeline.CreateTensorReference<float, Matrix>(1, dShape);

                var depthOp = _depthPipeline.CreateOperator<DepthOperator>();
                depthOp.SetResult("depth map", lDepthRef);

                _depthMap = _depthPipeline.CreateTensorMapping();
                _depthMap.Set(lDepthRef, _gDepth);

                _depthSubmitted = false;
                _depthPipelineOk = true;
                DepthStatus = "DepthOperator 就绪, 等待首帧回读";
            }
            catch (Exception ex)
            {
                _depthPipelineOk = false;
                DepthStatus = "DepthOperator 不可用: " + ex.Message;
                Debug.LogWarning("[SpatialML] Depth Pipeline failed: " + ex);
            }
#endif
        }

        private void Update()
        {
            if (!_started || !_captureActive) return;
            if (Time.unscaledTime < _nextTick) return;
            _nextTick = Time.unscaledTime + (1f / Mathf.Max(5f, captureHz));

            if (IsHardwareMode)
            {
#if !ENABLE_PICO_OPENXR_SDK && UNITY_ANDROID && !UNITY_EDITOR
                if (!_focused) return;
                if (_smrProvider == null)
                {
                    TryRequestPermissionsAndInitSpatialMl();
                    return;
                }
                if (_vstPipelineOk && !_vstBusy) _ = PollVstFrameAsync();
                if (_depthPipelineOk && !_depthBusy) _ = PollDepthFrameAsync();
#endif
            }
            else
            {
                TickEditorSimulation();
            }
        }

#if UNITY_EDITOR
        public void PublishTestFrame(RgbView view, DepthFrame depth, double submitted, Pose camera)
        {
            LatestLeftView = view;
            LatestRightView = default;
            HasRightEye = false;
            IsVstReady = view.IsValid;
            IsDepthReady = depth.IsValid;
            _latestDepthFrame = depth;
            FrameSubmittedAt = DepthSubmittedAt = submitted;
            LatestLeftCamWorldPose = camera;
            HasCameraWorldPose = true;
            FrameId++;
        }
#endif

        /// <summary>
        /// Deterministic Editor-only sensor capture tick for zero-cheat closed-loop tracking benchmarks.
        /// Renders ONLY SimulatedRgbCamera.SceneLayer (never the virtual 77-part overlay!).
        /// </summary>
        public void ForceEditorCaptureTick()
        {
            if (!_started || IsHardwareMode) return;
            TickEditorSimulation();
        }

        private void TickEditorSimulation()
        {
            if (_edRgbCam != null && _edRgbRt != null && _edRgbReadback != null)
            {
                var prev = RenderTexture.active;
                try
                {
                    _edRgbCam.Render();
                    RenderTexture.active = _edRgbRt;
                    _edRgbReadback.ReadPixels(new Rect(0, 0, VstWidth, VstHeight), 0, 0, false);
                    _edRgbReadback.GetRawTextureData<Color32>().CopyTo(_leftPixels);
                    LeftPreviewTexture.SetPixels32(_leftPixels);
                    LeftPreviewTexture.Apply(false, false);

                    LatestLeftView = new RgbView(VstWidth, VstHeight, _fx, _fy, _cx, _cy, Matrix4x4.identity, _leftPixels);
                    IsVstReady = true;
                    RecordVstFps();

                    if (_edRightRgbCam != null && _edRightRgbRt != null)
                    {
                        _edRightRgbCam.Render();
                        RenderTexture.active = _edRightRgbRt;
                        _edRgbReadback.ReadPixels(new Rect(0, 0, VstWidth, VstHeight), 0, 0, false);
                        _edRgbReadback.GetRawTextureData<Color32>().CopyTo(_rightPixels);
                        Matrix4x4 rightFromLeft = Matrix4x4.Translate(new Vector3(-EditorStereoBaseline, 0f, 0f));
                        LatestRightView = new RgbView(VstWidth, VstHeight, _fx, _fy, _cx, _cy, rightFromLeft, _rightPixels);
                        HasRightEye = true;
                    }
                }
                finally
                {
                    RenderTexture.active = prev;
                }
            }

            if (_edDepth != null)
            {
                _edDepth.SimulateNoise = simulateNoiseInEditor;
                _latestDepthFrame = _edDepth.Capture();
                if (_latestDepthFrame.IsValid)
                {
                    int n = Mathf.Min(_depthMeters.Length, _latestDepthFrame.RangeMeters.Length);
                    Array.Copy(_latestDepthFrame.RangeMeters, _depthMeters, n);
                    RawDepthMin = 0.28f;
                    RawDepthMax = 1.45f;
                    DetectedDepthUnit = "m";
                    IsDepthReady = true;
                    UpdateDepthMetricsAndPreview();
                    DepthStatus = $"Editor 仿真 Depth ({DepthWidth}x{DepthHeight})";
                }
            }
        }

#if !ENABLE_PICO_OPENXR_SDK && UNITY_ANDROID && !UNITY_EDITOR
        public static Pose ReadCurrentHmdStagePose()
        {
#if PICO_MS_SDK
            Pose hmd = Pose.identity;
            SpatialAdapterRuntime.GetHMDPose(ref hmd);
            return hmd;
#else
            Camera c = Camera.main;
            return c != null ? new Pose(c.transform.position, c.transform.rotation) : default;
#endif
        }

#endif
        /// <summary>
        /// Converts a 4x4 row-major right-handed OpenGL matrix (+X right, +Y up, -Z forward) from SpatialML
        /// into a Unity left-handed rigid Pose (+X right, +Y up, +Z forward) via S * M_RH * S where S = diag(1,1,-1,1).
        /// </summary>
        public static bool TryConvertRhRowMajorToUnityPose(float[] wMat, out Pose unityPose)
        {
            unityPose = Pose.identity;
            if (wMat == null || wMat.Length < 16) return false;
            for (int i = 0; i < 16; i++)
                if (float.IsNaN(wMat[i]) || float.IsInfinity(wMat[i])) return false;

            // Reject all-zero or non-orthonormal degenerate buffers before Quaternion.LookRotation!
            float normSq = wMat[0] * wMat[0] + wMat[1] * wMat[1] + wMat[2] * wMat[2];
            if (normSq < 0.25f || normSq > 4.0f) return false;

            Matrix4x4 m = Matrix4x4.identity;
            // S * M_RH * S: negate (0,2), (1,2), (2,0), (2,1) and tz (2,3)
            m[0, 0] =  wMat[0];  m[0, 1] =  wMat[1];  m[0, 2] = -wMat[2];  m[0, 3] =  wMat[3];
            m[1, 0] =  wMat[4];  m[1, 1] =  wMat[5];  m[1, 2] = -wMat[6];  m[1, 3] =  wMat[7];
            m[2, 0] = -wMat[8];  m[2, 1] = -wMat[9];  m[2, 2] =  wMat[10]; m[2, 3] = -wMat[11];
            m[3, 0] =  0f;       m[3, 1] =  0f;       m[3, 2] =  0f;       m[3, 3] =  1f;

            Vector3 right   = new Vector3(m[0, 0], m[1, 0], m[2, 0]);
            Vector3 up      = new Vector3(m[0, 1], m[1, 1], m[2, 1]);
            Vector3 forward = new Vector3(m[0, 2], m[1, 2], m[2, 2]);
            float rSq = right.sqrMagnitude, uSq = up.sqrMagnitude, fSq = forward.sqrMagnitude;
            if (rSq < 0.25f || rSq > 4.0f || uSq < 0.25f || uSq > 4.0f || fSq < 0.25f || fSq > 4.0f) return false;
            Vector3 fNorm = forward / Mathf.Sqrt(fSq);
            Vector3 uNorm = up / Mathf.Sqrt(uSq);
            if (Mathf.Abs(rSq - 1f) > .04f || Mathf.Abs(uSq - 1f) > .04f || Mathf.Abs(fSq - 1f) > .04f ||
                Mathf.Abs(Vector3.Dot(uNorm, fNorm)) > .02f ||
                Vector3.Dot(Vector3.Cross(uNorm, fNorm), right.normalized) < .999f ||
                Mathf.Abs(wMat[15] - 1f) > .01f || Mathf.Abs(wMat[12]) + Mathf.Abs(wMat[13]) + Mathf.Abs(wMat[14]) > .01f)
                return false;

            unityPose = new Pose(new Vector3(m[0, 3], m[1, 3], m[2, 3]), Quaternion.LookRotation(fNorm, uNorm));
            return true;
        }

#if !ENABLE_PICO_OPENXR_SDK && UNITY_ANDROID && !UNITY_EDITOR
        private void InvalidateFrames()
        {
            _generation++;
            _vstSubmitted = _depthSubmitted = _headReady = false;
            HasRightEye = IsVstReady = IsDepthReady = HasCameraWorldPose = false;
        }

        private void SubmitVst()
        {
            Pose head = ReadCurrentHmdStagePose();
            _vstSubmitted = false;
            if (!TrackingPolicy.HeadReady(head, _headReady)) return;
            _headReady = true;
            _pendingVstHmdPose = head;
            _vstSubmitTime = Time.realtimeSinceStartupAsDouble;
            _vstPipeline.Execute(_vstMap);
            _vstSubmitted = true;
        }

        private async Task PollVstFrameAsync()
        {
            _vstBusy = true;
            try
            {
                if (!_vstSubmitted)
                {
                    SubmitVst();
                    return;
                }
                int generation = _generation;
                double submitted = _vstSubmitTime;
                Pose captureHmdPose = _pendingVstHmdPose;
                byte[] leftBytes = await _gLeftImg.ReadbackBufferAsync<byte>(5);
                if (generation != _generation) return;
                float[] kMat = _intrinsicsReady ? null : await _gCamMat.ReadbackBufferAsync<float>(5);
                if (generation != _generation) return;
                if (!_hwHasValidLeftOp && Time.realtimeSinceStartupAsDouble >= _retryCalibrationAt)
                {
                    _retryCalibrationAt = Time.realtimeSinceStartupAsDouble + 1.0;
                    float[] left = await _gLeftWorldMat.ReadbackBufferAsync<float>(5);
                    if (generation != _generation) return;
                    float[] right = await _gRightWorldMat.ReadbackBufferAsync<float>(5);
                    if (generation != _generation) return;
                    bool leftOk = TryConvertRhRowMajorToUnityPose(left, out Pose l);
                    bool rightOk = TryConvertRhRowMajorToUnityPose(right, out Pose r);
                    float baseline = Vector3.Distance(l.position, r.position);
                    if (leftOk && rightOk && baseline > .035f && baseline < .110f)
                        _hardwareStereoBaseline = baseline;
                    // Spatial mode returns a fixed camera-to-head pose, not a Stage pose.
                    _hwHasValidLeftOp = leftOk && l.position.sqrMagnitude > 1e-6f &&
                        l.position.magnitude < .22f && Quaternion.Angle(Quaternion.identity, l.rotation) < 35f;
                    if (_hwHasValidLeftOp) _hwCachedLeftOpPose = l;
                    Debug.Log($"[HoloSight CALIB] leftRigid={leftOk} rightRigid={rightOk} hasOp={_hwHasValidLeftOp} E={l.position:F4} rot={l.rotation.eulerAngles} measuredBaseline={baseline:F4} hmd={captureHmdPose.position}");
                }

                SubmitVst();
                if (kMat != null && kMat.Length >= 9 && kMat[0] > 10f && kMat[4] > 10f &&
                    kMat[0] < 10000f && kMat[4] < 10000f && kMat[2] > 0 && kMat[5] > 0 &&
                    kMat[2] < 10000f && kMat[5] < 10000f)
                {
                    float rawFx = kMat[0];
                    float rawFy = kMat[4];
                    float rawCx = kMat[2];
                    float rawCy = kMat[5];
                    // Auto-rescale if ROM returns native high-res sensor intrinsics instead of 640x480 rectified intrinsics!
                    if (rawCx > VstWidth * 0.85f || rawCy > VstHeight * 0.85f)
                    {
                        float sx = (VstWidth * 0.5f) / Mathf.Max(1f, rawCx);
                        float sy = (VstHeight * 0.5f) / Mathf.Max(1f, rawCy);
                        rawFx *= sx;
                        rawFy *= sy;
                        rawCx *= sx;
                        rawCy *= sy;
                    }
                    _fx = rawFx;
                    _fy = rawFy;
                    _cx = rawCx;
                    _cy = (VstHeight - 1) - rawCy;

                    _intrinsicsReady = true;
                }

                // Publish pixels and pose together. Never advance pose on a failed read.
                if (!_intrinsicsReady || Time.realtimeSinceStartupAsDouble - submitted > TrackingPolicy.MaxAge ||
                    !DecodeRgbTopDownToUnityBottomUp(leftBytes, _leftPixels, VstWidth, VstHeight)) return;
                HasRightEye = false;
                LatestRightView = default;
                FrameSubmittedAt = submitted;
                FrameId++;
                if (_hwHasValidLeftOp)
                {
                    LatestLeftCamWorldPose = new Pose(
                        captureHmdPose.position + captureHmdPose.rotation * _hwCachedLeftOpPose.position,
                        (captureHmdPose.rotation * _hwCachedLeftOpPose.rotation).normalized);
                    ExtrinsicModeTag = "HMD*E";
                    HasCameraWorldPose = true;
                }
                else
                {
                    LatestLeftCamWorldPose = new Pose(
                        captureHmdPose.position + captureHmdPose.rotation * new Vector3(-_hardwareStereoBaseline * 0.5f, 0f, 0f),
                        captureHmdPose.rotation);
                    ExtrinsicModeTag = "HMD-IPD";
                    HasCameraWorldPose = true;
                }

                LatestLeftView = new RgbView(VstWidth, VstHeight, _fx, _fy, _cx, _cy, Matrix4x4.identity, _leftPixels);
                IsVstReady = true;
                // Only upload RawImage preview when Diagnostics HUD is open (throttled to ~6Hz + double-buffered for PICO Spatial RawImageManager!)
                if (PreviewUploadEnabled && Time.unscaledTime >= _nextLeftPreviewTime)
                {
                    _nextLeftPreviewTime = Time.unscaledTime + 0.16f;
                    _leftUseB = !_leftUseB;
                    Texture2D dstTex = _leftUseB ? _leftTexB : _leftTexA;
                    dstTex.SetPixels32(_leftPixels);
                    dstTex.Apply(false, false);
                    LeftPreviewTexture = dstTex;
                }
                RecordVstFps();
                VstStatus = $"SpatialML VST 在线 ({VstWidth}x{VstHeight} · {_hardwareStereoBaseline * 1000f:F0}mm)";
                if (!_loggedHwVstCalib)
                {
                    _loggedHwVstCalib = true;
                    Debug.Log($"[HoloSight HW VST] K=({_fx:F1},{_fy:F1},{_cx:F1},{_cy:F1}) baseline={_hardwareStereoBaseline * 1000f:F1}mm hasOp={_hwHasValidLeftOp} hmd={captureHmdPose.position} hmdEuler={captureHmdPose.rotation.eulerAngles} leftCam={LatestLeftCamWorldPose.position}");
                }
            }
            catch (Exception ex)
            {
                _vstSubmitted = false;
                VstStatus = "VST 回读异常: " + ex.Message;
            }
            finally
            {
                _vstBusy = false;
            }
        }

        private async Task PollDepthFrameAsync()
        {
            _depthBusy = true;
            try
            {
                if (!_depthSubmitted)
                {
                    _depthSubmitTime = Time.realtimeSinceStartupAsDouble;
                    _depthPipeline.Execute(_depthMap);
                    _depthSubmitted = true;
                    return;
                }

                int generation = _generation;
                double submitted = _depthSubmitTime;
                float[] raw = await _gDepth.ReadbackBufferAsync<float>(5);
                if (generation != _generation) return;
                _depthSubmitTime = Time.realtimeSinceStartupAsDouble;
                _depthPipeline.Execute(_depthMap);
                IsDepthReady = false;
                if (!_intrinsicsReady || _depthSubmitTime - submitted > TrackingPolicy.MaxAge) return;
                if (raw == null || raw.Length != DepthWidth * DepthHeight)
                {
                    DepthStatus = "DepthOperator 回读为空 (检查权限/ROM)";
                    return;
                }

                // Auto-probe ROM depth unit (meters vs millimeters) and report exact raw min/max!
                float rMin = float.MaxValue, rMax = float.MinValue;
                int nonZero = 0;
                for (int i = 0; i < raw.Length; i++)
                {
                    float v = raw[i];
                    if (float.IsNaN(v) || float.IsInfinity(v) || v <= 0.001f) continue;
                    nonZero++;
                    if (v < rMin) rMin = v;
                    if (v > rMax) rMax = v;
                }

                if (nonZero == 0)
                {
                    RawDepthMin = 0f; RawDepthMax = 0f;
                    ValidDepthRatio = 0f;
                    DepthStatus = $"DepthOperator 全零 (len={raw.Length})";
                    return;
                }

                RawDepthMin = rMin;
                RawDepthMax = rMax;
                float scaleToMeters = (rMax > 20f) ? 0.001f : 1.0f;
                DetectedDepthUnit = (rMax > 20f) ? "mm→m" : "m";

                // Scale intrinsics proportionally from RGB camera matrix to depth grid FIRST so planar Z -> Euclidean radial range is exact!
                _dfx = _fx * (DepthWidth / (float)VstWidth);
                _dfy = _fy * (DepthHeight / (float)VstHeight);
                _dcx = _cx * (DepthWidth / (float)VstWidth);
                _dcy = _cy * (DepthHeight / (float)VstHeight);

                // Flip top-down depth tensor into Unity bottom-up DepthFrame order AND convert planar Z -> Euclidean radial range (matching DepthPoseRefiner!)
                int srcCount = raw.Length;
                for (int y = 0; y < DepthHeight; y++)
                {
                    int srcRow = (DepthHeight - 1 - y) * DepthWidth;
                    int dstRow = y * DepthWidth;
                    float ny = (y - _dcy) / Mathf.Max(1f, _dfy);
                    for (int x = 0; x < DepthWidth; x++)
                    {
                        int si = srcRow + x;
                        float d = (si >= 0 && si < srcCount) ? raw[si] * scaleToMeters : float.NaN;
                        if (!float.IsNaN(d) && d > 0.05f && d < 3.5f)
                        {
                            float nx = (x - _dcx) / Mathf.Max(1f, _dfx);
                            _depthMeters[dstRow + x] = d * Mathf.Sqrt(nx * nx + ny * ny + 1f);
                        }
                        else
                        {
                            _depthMeters[dstRow + x] = float.NaN;
                        }
                    }
                }

                _latestDepthFrame = new DepthFrame(DepthWidth, DepthHeight, _dfx, _dfy, _dcx, _dcy, Matrix4x4.identity, _depthMeters);
                DepthSubmittedAt = submitted;
                IsDepthReady = true;
                UpdateDepthMetricsAndPreview();
                DepthStatus = $"SpatialML Depth 在线 ({DepthWidth}x{DepthHeight}, {DetectedDepthUnit})";
                if (!_loggedHwDepthCalib)
                {
                    _loggedHwDepthCalib = true;
                    Debug.Log($"[HoloSight HW DEPTH] rawLen={raw.Length} unit={DetectedDepthUnit} rawMin={RawDepthMin:F3} rawMax={RawDepthMax:F3} valid={ValidDepthRatio * 100f:F0}% center={CenterDepthMeters:F2}m");
                }
            }
            catch (Exception ex)
            {
                IsDepthReady = _depthSubmitted = false;
                DepthStatus = "Depth 回读异常: " + ex.Message;
            }
            finally
            {
                _depthBusy = false;
            }
        }

        private static bool DecodeRgbTopDownToUnityBottomUp(byte[] src, Color32[] dst, int w, int h)
        {
            if (src == null) return false;
            int pxCount = w * h;
            int bpp = (src.Length >= pxCount * 4) ? 4 : ((src.Length >= pxCount * 3) ? 3 : 0);
            if (bpp == 0) return false;

            for (int y = 0; y < h; y++)
            {
                int srcRow = (h - 1 - y) * w * bpp;
                int dstRow = y * w;
                for (int x = 0; x < w; x++)
                {
                    int o = srcRow + x * bpp;
                    dst[dstRow + x] = new Color32(src[o], src[o + 1], src[o + 2], 255);
                }
            }
            return true;
        }
#endif

        private void UpdateDepthMetricsAndPreview()
        {
            _depCnt++;
            float now = Time.unscaledTime;
            if (now - _depWin >= 0.5f)
            {
                DepthFps = _depCnt / (now - _depWin);
                _depCnt = 0;
                _depWin = now;
            }

            int valid = 0;
            for (int i = 0; i < _depthMeters.Length; i++)
            {
                float d = _depthMeters[i];
                if (!float.IsNaN(d) && d > 0.05f && d < 3.0f)
                {
                    valid++;
                    _depthPreviewColors[i] = DepthToTurboColor(d);
                }
                else
                {
                    _depthPreviewColors[i] = new Color32(16, 22, 32, 255);
                }
            }
            ValidDepthRatio = valid / (float)_depthMeters.Length;
            CenterDepthMeters = SampleCenterAverage();

            if (PreviewUploadEnabled && (!IsHardwareMode || Time.unscaledTime >= _nextDepthPreviewTime))
            {
                _nextDepthPreviewTime = Time.unscaledTime + 0.16f;
                if (IsHardwareMode) _depthUseB = !_depthUseB;
                Texture2D dstTex = _depthUseB ? _depthTexB : _depthTexA;
                if (dstTex != null)
                {
                    dstTex.SetPixels32(_depthPreviewColors);
                    dstTex.Apply(false, false);
                    DepthPreviewTexture = dstTex;
                }
            }
        }

        private float SampleCenterAverage()
        {
            int cx = DepthWidth / 2;
            int cy = DepthHeight / 2;
            float sum = 0f;
            int cnt = 0;
            for (int dy = -3; dy <= 3; dy++)
            {
                for (int dx = -3; dx <= 3; dx++)
                {
                    float d = _depthMeters[(cy + dy) * DepthWidth + (cx + dx)];
                    if (!float.IsNaN(d) && d > 0.05f && d < 3.0f) { sum += d; cnt++; }
                }
            }
            return cnt > 0 ? sum / cnt : float.NaN;
        }

        private void RecordVstFps()
        {
            _vstCnt++;
            float now = Time.unscaledTime;
            if (now - _vstWin >= 0.5f)
            {
                VstFps = _vstCnt / (now - _vstWin);
                _vstCnt = 0;
                _vstWin = now;
            }
        }

        private static Color32 DepthToTurboColor(float meters)
        {
            float t = Mathf.Clamp01((meters - 0.20f) / 1.20f);
            float r, g, b;
            if (t < 0.33f)
            {
                float u = t / 0.33f;
                r = 1.0f; g = Mathf.Lerp(0.18f, 0.92f, u); b = 0.08f;
            }
            else if (t < 0.66f)
            {
                float u = (t - 0.33f) / 0.33f;
                r = Mathf.Lerp(1.0f, 0.08f, u); g = Mathf.Lerp(0.92f, 0.88f, u); b = Mathf.Lerp(0.08f, 0.96f, u);
            }
            else
            {
                float u = (t - 0.66f) / 0.34f;
                r = 0.08f; g = Mathf.Lerp(0.88f, 0.22f, u); b = Mathf.Lerp(0.96f, 0.72f, u);
            }
            return new Color32((byte)(r * 255), (byte)(g * 255), (byte)(b * 255), 255);
        }

        private void FillBlankPreviews()
        {
            var blank = new Color32(18, 24, 34, 255);
            for (int i = 0; i < _leftPixels.Length; i++) _leftPixels[i] = blank;
            for (int i = 0; i < _depthPreviewColors.Length; i++) _depthPreviewColors[i] = blank;
            if (_leftTexA != null) { _leftTexA.SetPixels32(_leftPixels); _leftTexA.Apply(false, false); }
            if (_leftTexB != null) { _leftTexB.SetPixels32(_leftPixels); _leftTexB.Apply(false, false); }
            if (_depthTexA != null) { _depthTexA.SetPixels32(_depthPreviewColors); _depthTexA.Apply(false, false); }
            if (_depthTexB != null) { _depthTexB.SetPixels32(_depthPreviewColors); _depthTexB.Apply(false, false); }
        }

        public DepthFrame Capture() => _latestDepthFrame;

        private void ShutdownAll()
        {
#if !ENABLE_PICO_OPENXR_SDK && UNITY_ANDROID && !UNITY_EDITOR
            InvalidateFrames();
            _intrinsicsReady = _hwHasValidLeftOp = false;
            _smrRetryCount = 0;
            _retryCalibrationAt = _smrNextRetryTime = 0;
            try { _depthPipeline?.Destroy(); } catch { }
            try { _vstPipeline?.Destroy(); } catch { }
            try { _gDepth?.Destroy(); } catch { }
            try { _gLeftImg?.Destroy(); } catch { }
            try { _gCamMat?.Destroy(); } catch { }
            try { _gLeftWorldMat?.Destroy(); } catch { }
            try { _gRightWorldMat?.Destroy(); } catch { }
            try { _smrProvider?.Destroy(); } catch { }
            _depthPipeline = null; _vstPipeline = null; _smrProvider = null;
            _vstPipelineOk = false; _depthPipelineOk = false;
            _vstSubmitted = false; _depthSubmitted = false;
#endif
            _edDepth?.Dispose();
            _edDepth = null;
            if (_edRgbCam != null) { _edRgbCam.targetTexture = null; Destroy(_edRgbCam.gameObject); _edRgbCam = null; }
            if (_edRightRgbCam != null) { _edRightRgbCam.targetTexture = null; Destroy(_edRightRgbCam.gameObject); _edRightRgbCam = null; }
            if (_edRgbRt != null) { _edRgbRt.Release(); Destroy(_edRgbRt); _edRgbRt = null; }
            if (_edRightRgbRt != null) { _edRightRgbRt.Release(); Destroy(_edRightRgbRt); _edRightRgbRt = null; }
            if (_edRgbReadback != null) { Destroy(_edRgbReadback); _edRgbReadback = null; }
        }

        public void Dispose()
        {
            ShutdownAll();
            if (_leftTexA != null) { Destroy(_leftTexA); _leftTexA = null; }
            if (_leftTexB != null) { Destroy(_leftTexB); _leftTexB = null; }
            if (_depthTexA != null) { Destroy(_depthTexA); _depthTexA = null; }
            if (_depthTexB != null) { Destroy(_depthTexB); _depthTexB = null; }
            LeftPreviewTexture = null;
            DepthPreviewTexture = null;
        }
    }
}
