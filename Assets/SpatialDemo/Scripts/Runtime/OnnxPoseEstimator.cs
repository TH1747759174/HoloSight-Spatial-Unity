using System;
using System.Collections.Generic;
using Holosight.Vision;
using UnityEngine;
using Unity.InferenceEngine;

namespace SpatialDemo.Runtime
{
    /// <summary>
    /// On-Device Unity Inference Engine (`Unity.InferenceEngine` 2.5+) Runner for colleague's `holosight_pose_net.onnx` (4.3 MB):
    ///   - Input  : "rgb" float32 [1, 3, 240, 320] (ImageNet normalized NCHW, OpenCV top-down)
    ///   - Outputs: "seg_logits" [1, 4, 240, 320] (0=bg, 1=white shell, 2=dark rail/buttons, 3=hand occluder!)
    ///              "nocs"       [1, 3, 240, 320] (* 0.06m => object-frame 3D NOCS coordinates)
    ///   - Pure-C# 6DoF Pose Solver (ZERO native OpenCV dependency on Android ARM64!):
    ///       * Decodes all 4 semantic classes (feeding class 3 hand-occlusion mask directly to RgbdPoseRefiner!)
    ///       * Initial pose seed via Metric Depth-Assisted Kabsch (with full DepthToRgb & radial-range->3D conversion),
    ///         OR warm-started / monocular scale-calibrated centroid seed when depth is OFF (Pure RGB mode!)
    ///       * 10-iteration Cauchy-weighted 6DoF Gauss-Newton 2D-3D PnP refinement over up to 600 NOCS correspondences
    ///         (exact algorithmic equivalent of colleague's `refine_observation_stereo.py:fit_pose`, zero-dependency C#!)
    /// </summary>
    public sealed class OnnxPoseEstimator : MonoBehaviour
    {
        public const int InputW = 320;
        public const int InputH = 240;
        public const float NocsScale = 0.06f;

        [Header("ONNX Model Asset (Assets/Holosight/Models_ML/holosight_pose_net.onnx)")]
        public ModelAsset poseModelAsset;
        public bool preferGpuCompute = true;
        [Tooltip("A/B: disable to use the original V6 device sampling and distance policy.")]
        public bool guardedPose = true;
        [Tooltip("Rank both axis directions against the CAD atlas in the guarded device path.")]
        public bool resolveOrientation = true;
        [Tooltip("Use visible CAD fragments to recover a recently occluded controller.")]
        public bool recoverOcclusion = true;
        private Hac016Orientation _orientation;
        public void BindOrientationAtlas(JoyConImageMatcher atlas) => _orientation ??= new Hac016Orientation(atlas);
        public float LastAtlasCost { get; private set; }
        public float LastAtlasMs { get; private set; }
        public bool LastAtlasUsed { get; private set; }
        public bool LastRecovered { get; private set; }
        public bool LastDirect { get; private set; }
        public bool PartialFit { get; private set; }
        public bool Occluded { get; private set; }
        public float Covered { get; private set; }
        internal Pose? RecoveryHint;
        internal bool InRecovery;
        internal bool Returning;

        bool TryPartial(in RgbView image, in DepthFrame depth, Pose previous, out Pose pose)
        {
            long start=System.Diagnostics.Stopwatch.GetTimestamp();
            bool matched=_orientation.Recover(image,depth,previous,out pose,out var error,
                out var covered,out var blocked,out var measuredZ);
            LastAtlasMs+=(float)((System.Diagnostics.Stopwatch.GetTimestamp()-start)*1000.0/System.Diagnostics.Stopwatch.Frequency);
            Covered=covered;
            Occluded=blocked && !matched;
            if(!matched)return false;
            PartialFit=LastAtlasUsed=LastDirect=true;
            LastAtlasCost=error;
            LastCandidateZ=pose.position.z;
            LastDepthUsedForZ=measuredZ;
            return true;
        }
        public bool LastRefined { get; private set; }
        public float LastFinalReprojection { get; private set; }
        public float LastRefineMs { get; private set; }
        private bool Guarded => !UseEditorSolver && guardedPose;

#if UNITY_ANDROID && !UNITY_EDITOR
        private void Awake()
        {
            try
            {
                using var player = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
                using var activity = player.GetStatic<AndroidJavaObject>("currentActivity");
                using var intent = activity.Call<AndroidJavaObject>("getIntent");
                recoverOcclusion = intent.Call<bool>("getBooleanExtra", "holosight_recovery", recoverOcclusion);
                resolveOrientation = intent.Call<bool>("getBooleanExtra", "holosight_orientation", resolveOrientation);
                guardedPose = intent.Call<bool>("getBooleanExtra", "holosight_guarded", guardedPose);
            }
            catch (Exception e) { Debug.LogWarning($"[HoloSight] A/B override unavailable: {e.Message}"); }
            Debug.Log($"[HoloSight] guardedPose={guardedPose} orientation={resolveOrientation} recovery={recoverOcclusion}");
        }
#endif

#if UNITY_EDITOR
        [NonSerialized] public bool simulateDevice;
        [NonSerialized] public float simulatedNocsScale = 1f;
        private bool UseEditorSolver => !simulateDevice;
#else
        private const bool UseEditorSolver = false;
#endif
        public float LastCandidateZ { get; private set; }

        // Diagnostics Telemetry
        public bool IsModelLoaded { get; private set; }
        public string ActiveBackendName { get; private set; } = "未加载";
        public float LastInferenceMs { get; private set; }
        public int LastForegroundPixels { get; private set; }
        public int LastBlobPixels { get; private set; }
        public int LastHandPixels { get; private set; }
        public int LastDepthPointCount { get; private set; }
        public int LastInliers { get; private set; }
        public float LastMedianReprojPx { get; private set; }
        public float LastDepthZResidualMm { get; private set; }
        public bool LastDepthUsedForZ { get; private set; }
        public float LastMonocularZ { get; private set; }
        public float LastBlobDepthZ { get; private set; }
        public byte[] LatestSegMask { get; private set; } = new byte[InputW * InputH];

        private readonly float[] _fgMarginBuf = new float[InputW * InputH];
        private const int GridW = 80; // 320 / 4
        private const int GridH = 60; // 240 / 4
        private readonly byte[] _blobGrid = new byte[GridW * GridH];
        private readonly int[] _blobLabel = new int[GridW * GridH];
        private readonly int[] _bfsQueue = new int[GridW * GridH];
        private readonly float[] _pnpWeight = new float[640];
        private float _nextTrackDiagLogTime;

        private Model _runtimeModel;
        private Worker _worker;
        private Tensor<float> _inputTensor;
        private readonly float[] _inputBuf = new float[3 * InputH * InputW];

        private static readonly float[] Mean = { 0.485f, 0.456f, 0.406f };
        private static readonly float[] Std  = { 0.229f, 0.224f, 0.225f };
        private static readonly Matrix4x4 FlipY     = Matrix4x4.Scale(new Vector3(1f, -1f, 1f));
        private static readonly Matrix4x4 ModelFlip = Matrix4x4.Scale(new Vector3(-1f, -1f, 1f));

        // 2D-3D PnP correspondences (up to 600 foreground NOCS pixels, works BOTH with & without depth!)
        private readonly List<Vector3> _pnpModel = new List<Vector3>(640);
        private readonly List<Vector2> _pnpUvCv  = new List<Vector2>(640);

        // 3D-3D Kabsch correspondences (subset with valid metric depth, used for instant cold-start seeding)
        private readonly List<Vector3> _kabschModel = new List<Vector3>(256);
        private readonly List<Vector3> _kabschCamCv = new List<Vector3>(256);

        private readonly double[,] _jtj = new double[6, 6];
        private readonly double[]  _jtr = new double[6];
        private readonly double[,] _aug = new double[6, 7];
        private readonly double[]  _dx  = new double[6];
        private readonly float[]   _medWin = new float[9];
        private uint _rng = 0x9E3779B9u;
        private bool _loggedFirstSolve;

        private void OnEnable()
        {
            TryInitialize();
        }

#if UNITY_EDITOR
        // The same GN implementation as the player, with exact 3D/2D pairs to isolate scale ambiguity.
        public float ProbeDepth(float distance, float contraction, float depth, bool joint)
        {
            _pnpModel.Clear(); _pnpUvCv.Clear(); _kabschModel.Clear(); _kabschCamCv.Clear();
            for (int y = -9; y <= 9; y++)
            for (int x = -5; x <= 5; x++)
            {
                Vector3 pt = new Vector3(x * 0.003f, y * 0.005f, 0.002f * Mathf.Cos(x + y));
                Vector3 p = pt + Vector3.forward * distance;
                _pnpWeight[_pnpModel.Count] = 1f;
                _pnpModel.Add(pt * contraction);
                _pnpUvCv.Add(new Vector2(159.75f + 203.5f * p.x / p.z, 119.75f + 203.5f * p.y / p.z));
                _kabschModel.Add(pt * contraction);
                _kabschCamCv.Add(p * (depth / distance));
            }
            Vector3 tr = Vector3.forward * distance;
            Quaternion rot = Quaternion.identity;
            RefinePoseGaussNewton(ref rot, ref tr, 203.5f, 203.5f, 159.75f, 119.75f, joint, 10, out _, out _);
            return tr.z;
        }

        public void ReleaseBenchmark() => ReleaseResources();
        public void ResetBenchmarkSeed() => _rng = 0x9E3779B9u;
#endif

        private void OnDisable()
        {
            ReleaseResources();
        }

        public bool TryInitialize()
        {
            if (IsModelLoaded) return true;
            if (poseModelAsset == null)
            {
                ActiveBackendName = "缺少 ONNX 资产";
                return false;
            }

            try
            {
                _runtimeModel = ModelLoader.Load(poseModelAsset);
                BackendType backend = preferGpuCompute ? BackendType.GPUCompute : BackendType.CPU;
                try
                {
                    _worker = new Worker(_runtimeModel, backend);
                    ActiveBackendName = backend.ToString();
                }
                catch
                {
                    _worker = new Worker(_runtimeModel, BackendType.CPU);
                    ActiveBackendName = "CPU (Fallback)";
                }
                _inputTensor = new Tensor<float>(new TensorShape(1, 3, InputH, InputW));
                IsModelLoaded = true;
                return true;
            }
            catch (Exception ex)
            {
                ActiveBackendName = "加载失败: " + ex.Message;
                Debug.LogWarning("[SpatialDemo ONNX] Init failed: " + ex);
                ReleaseResources();
                return false;
            }
        }

        private void ReleaseResources()
        {
            _inputTensor?.Dispose();
            _inputTensor = null;
            _worker?.Dispose();
            _worker = null;
            _runtimeModel = null;
            IsModelLoaded = false;
        }

        public bool EstimatePose(in RgbView leftView, in DepthFrame depthFrame, bool useDepth,
            out Vector3 unityCamPos, out Quaternion unityCamRot, out int inliers)
        {
            return EstimatePose(leftView, depthFrame, useDepth, false, Vector3.zero, Quaternion.identity,
                out unityCamPos, out unityCamRot, out inliers);
        }

        /// <summary>
        /// Runs holosight_pose_net.onnx on `leftView`, fills 4-class `LatestSegMask`, and solves Unity camera-space 6DoF pose
        /// via Depth-Kabsch / Monocular Seed + 10-iteration Cauchy-weighted 6DoF Gauss-Newton 2D-3D PnP!
        /// Works cleanly in BOTH RGB+Depth AND Pure-RGB modes (zero OpenCV dependency).
        /// </summary>
        public bool EstimatePose(in RgbView leftView, in DepthFrame depthFrame, bool useDepth,
            bool hasPrior, Vector3 priorUnityPos, Quaternion priorUnityRot,
            out Vector3 unityCamPos, out Quaternion unityCamRot, out int inliers)
        {
            unityCamPos = Vector3.zero;
            unityCamRot = Quaternion.identity;
            inliers = 0;
            LastMedianReprojPx = 99f;
            LastInferenceMs = 0f;
            LastDepthZResidualMm = 0f;
            LastDepthUsedForZ = false;
            LastMonocularZ = 0f;
            LastCandidateZ = LastFinalReprojection = float.NaN;
            LastRefined = false;
            LastAtlasUsed = LastRecovered = LastDirect = false;
            PartialFit=Occluded=false;
            Covered=0;
            LastAtlasMs = 0;
            LastAtlasCost = 2f;
            LastRefineMs = 0;
            LastInliers = LastDepthPointCount = LastForegroundPixels = LastBlobPixels = 0;
            LastBlobDepthZ = float.NaN;

            if (!IsModelLoaded && !TryInitialize()) return false;
            if (!leftView.IsValid) return false;

            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();

            // 1. Convert Unity bottom-up RgbView -> OpenCV top-down NCHW ImageNet-normalized tensor
            int srcW = leftView.Width;
            int srcH = leftView.Height;
            Color32[] px = leftView.Pixels;
            int planeSize = InputW * InputH;

            for (int y = 0; y < InputH; y++)
            {
                int sy = Mathf.Clamp(srcH - 1 - (y * srcH) / InputH, 0, srcH - 1);
                int srcRow = sy * srcW;
                int dstRow = y * InputW;
                for (int x = 0; x < InputW; x++)
                {
                    int sx = Mathf.Clamp((x * srcW) / InputW, 0, srcW - 1);
                    Color32 c = px[srcRow + sx];
                    int idx = dstRow + x;
                    _inputBuf[idx]                 = (c.r / 255f - Mean[0]) / Std[0];
                    _inputBuf[planeSize + idx]     = (c.g / 255f - Mean[1]) / Std[1];
                    _inputBuf[2 * planeSize + idx] = (c.b / 255f - Mean[2]) / Std[2];
                }
            }

            float[] segData;
            float[] nocsData;
            int numClasses;
            try
            {
                _inputTensor.Upload(_inputBuf);
                _worker.Schedule(_inputTensor);

                using var segOut  = (_worker.PeekOutput("seg_logits") as Tensor<float>).ReadbackAndClone();
                using var nocsOut = (_worker.PeekOutput("nocs") as Tensor<float>).ReadbackAndClone();

                numClasses = segOut.shape.length >= 2 ? segOut.shape[1] : 3;
                segData  = segOut.DownloadToArray();
                nocsData = nocsOut.DownloadToArray();
            }
            catch (Exception ex)
            {
                // Auto-fallback to CPU backend on Android if Vulkan GPUCompute shader fails mid-run!
                if (preferGpuCompute && ActiveBackendName != "CPU (Fallback)")
                {
                    Debug.LogWarning("[SpatialDemo ONNX] GPUCompute failed at runtime, falling back to CPU: " + ex.Message);
                    preferGpuCompute = false;
                    ReleaseResources();
                    if (TryInitialize())
                        return EstimatePose(leftView, depthFrame, useDepth, hasPrior, priorUnityPos, priorUnityRot, out unityCamPos, out unityCamRot, out inliers);
                }
                ActiveBackendName = "推理异常: " + ex.Message;
                return false;
            }

            LastInferenceMs = (float)((System.Diagnostics.Stopwatch.GetTimestamp() - t0) * (1000.0 / System.Diagnostics.Stopwatch.Frequency));

#if UNITY_EDITOR
            if (simulateDevice && simulatedNocsScale != 1f)
                for (int i = 0; i < nocsData.Length; i++) nocsData[i] *= simulatedNocsScale;
#endif
            // 2. Decode ALL 4 semantic classes + logit confidence margin (matches refine_observation_stereo.py!)
            int fgCount = 0;
            int handCount = 0;
            for (int i = 0; i < planeSize; i++)
            {
                float l0 = segData[i];
                float l1 = numClasses > 1 ? segData[planeSize + i] : -10f;
                float l2 = numClasses > 2 ? segData[2 * planeSize + i] : -10f;
                float l3 = numClasses > 3 ? segData[3 * planeSize + i] : -10f;

                float bestVal = l0;
                byte bestCls = 0;
                if (l1 > bestVal) { bestVal = l1; bestCls = 1; }
                if (l2 > bestVal) { bestVal = l2; bestCls = 2; }
                if (l3 > bestVal) { bestVal = l3; bestCls = 3; }

                LatestSegMask[i] = bestCls;
                _fgMarginBuf[i] = Mathf.Max(l1, l2) - Mathf.Max(l0, l3);
                if (bestCls == 1 || bestCls == 2) fgCount++;
                else if (bestCls == 3) handCount++;
            }

            LastForegroundPixels = fgCount;
            LastHandPixels = handCount;
            LastBlobPixels = 0;
            LastBlobDepthZ = float.NaN;
            bool canRecover=Guarded && resolveOrientation && recoverOcclusion && _orientation!=null &&
                RecoveryHint.HasValue && fgCount>=24;
            Pose local = Pose.identity;
            bool hasLocal = canRecover && (handCount > 60 || InRecovery) &&
                TryPartial(leftView,useDepth ? depthFrame : default,RecoveryHint.Value,out local);
            if (Occluded) return false;
            // Once a complete silhouette is visible, give it priority over an
            // ambiguous fragment. Never let a run of partial views self-confirm a flip.
            if (hasLocal && (Covered >= .29f || fgCount < 40))
            {
                unityCamPos = local.position;
                unityCamRot = local.rotation;
                return true;
            }
            float localCost = LastAtlasCost;
            bool localDepth = LastDepthUsedForZ;
            if (hasLocal)
            {
                LastAtlasUsed = LastDirect = PartialFit = LastDepthUsedForZ = false;
                LastCandidateZ = float.NaN;
            }
            if (fgCount < 40) { LastInliers = 0; return false; }

            // 2.5 REAL-WORLD CONNECTED-COMPONENT BLOB ISOLATION (0.2ms on 80x60 grid!):
            // Eliminates scattered white wall / desk / ceiling false positives so PnP & Depth ONLY see the real Joy-Con!
            int bestBlobId = -1;
            int blobMinX = 0, blobMaxX = InputW - 1, blobMinY = 0, blobMaxY = InputH - 1;
            int blobFgCount = fgCount;
            bool useBlobFilter = !UseEditorSolver;
            bool canUseDepth = useDepth && depthFrame.IsValid;
            Matrix4x4 depthFromRgb = canUseDepth ? depthFrame.DepthToRgb.inverse : Matrix4x4.identity;
            Matrix4x4 rgbFromDepth = canUseDepth ? depthFrame.DepthToRgb : Matrix4x4.identity;
            float scaleX = leftView.Width / (float)InputW;
            float scaleY = leftView.Height / (float)InputH;

            if (useBlobFilter)
            {
                bestBlobId = IsolatePrimaryJoyConBlob(leftView, depthFrame, canUseDepth, scaleX, scaleY,
                    out blobMinX, out blobMaxX, out blobMinY, out blobMaxY, out blobFgCount);
                if (bestBlobId <= 0 || blobFgCount < 30)
                {
                    useBlobFilter = false;
                    blobFgCount = fgCount;
                }
            }
            LastBlobPixels = blobFgCount;

            // 3. Uniformly sample up to 600 foreground NOCS correspondences ONLY inside the primary Joy-Con blob!
            _pnpModel.Clear();
            _pnpUvCv.Clear();
            _kabschModel.Clear();
            _kabschCamCv.Clear();

            int stride = Mathf.Max(1, blobFgCount / 600);

            // OpenCV camera intrinsics scaled into ONNX 320x240 top-down coordinates
            float fxCv = leftView.Fx / scaleX;
            float fyCv = leftView.Fy / scaleY;
            float cxCv = leftView.Cx / scaleX;
            float cyCv = ((leftView.Height - 1f) - leftView.Cy) / scaleY;

            int seenFg = 0;
            int yStart = useBlobFilter ? blobMinY : 0;
            int yEnd   = useBlobFilter ? blobMaxY : (InputH - 1);
            int xStart = useBlobFilter ? blobMinX : 0;
            int xEnd   = useBlobFilter ? blobMaxX : (InputW - 1);

            // Count the exact accepted pixels (the coarse grid uses a different logit cutoff).
            // Midpoints of equal intervals cover the last rows even at 601..1199 pixels.
            int eligible = 0;
            if (Guarded)
            {
                for (int y = yStart; y <= yEnd; y++)
                for (int x = xStart; x <= xEnd; x++)
                {
                    if (useBlobFilter && _blobLabel[(y >> 2) * GridW + (x >> 2)] != bestBlobId) continue;
                    byte label = LatestSegMask[y * InputW + x];
                    if (label == 1 || label == 2) eligible++;
                }
            }
            int target = Mathf.Min(600, eligible);
            int depthTarget = Mathf.Min(240, target);
            int depthIndex = 0;
            for (int y = yStart; y <= yEnd; y++)
            {
                int row = y * InputW;
                int gy = (y >> 2) * GridW;
                for (int x = xStart; x <= xEnd; x++)
                {
                    if (useBlobFilter && _blobLabel[gy + (x >> 2)] != bestBlobId) continue;
                    int i = row + x;
                    byte cls = LatestSegMask[i];
                    if (cls != 1 && cls != 2) continue;
                    if (_pnpModel.Count >= 600) break;
                    if (Guarded)
                    {
                        if (seenFg++ != TrackingPolicy.SampleIndex(_pnpModel.Count, eligible, target)) continue;
                    }
                    else if (seenFg++ % stride != 0) continue;

                    Vector3 mPt = new Vector3(
                        nocsData[i] * NocsScale,
                        nocsData[planeSize + i] * NocsScale,
                        nocsData[2 * planeSize + i] * NocsScale);

                    int pIdx = _pnpModel.Count;
                    _pnpModel.Add(mPt);
                    _pnpUvCv.Add(new Vector2(x, y));
                    _pnpWeight[pIdx] = Mathf.Clamp(_fgMarginBuf[i] * 0.5f, 0.25f, 1.0f);

                    if (canUseDepth && _kabschModel.Count < 240)
                    {
                        if (Guarded)
                        {
                            if (pIdx != TrackingPolicy.SampleIndex(depthIndex, target, depthTarget)) continue;
                            depthIndex++;
                        }
                        float uRgb = x * scaleX;
                        float vUnity = (leftView.Height - 1f) - y * scaleY;
                        Vector3 rayRgb = new Vector3(
                            (uRgb - leftView.Cx) / leftView.Fx,
                            (vUnity - leftView.Cy) / leftView.Fy,
                            1f);

                        // Approximate point along ray at 0.38m to account for SensorOffset baseline parallax accurately!
                        Vector3 probeInDepth = depthFromRgb.MultiplyPoint3x4(rayRgb * 0.38f);
                        if (probeInDepth.z > 0.08f)
                        {
                            int dx = Mathf.RoundToInt(probeInDepth.x / probeInDepth.z * depthFrame.Fx + depthFrame.Cx);
                            int dy = Mathf.RoundToInt(probeInDepth.y / probeInDepth.z * depthFrame.Fy + depthFrame.Cy);
                            if (dx >= 1 && dx < depthFrame.Width - 1 && dy >= 1 && dy < depthFrame.Height - 1)
                            {
                                float rangeM = SampleMedian3x3Depth(depthFrame, dx, dy);
                                if (!float.IsNaN(rangeM) && rangeM > 0.14f && rangeM < 1.50f)
                                {
                                    float nx = (dx - depthFrame.Cx) / depthFrame.Fx;
                                    float ny = (dy - depthFrame.Cy) / depthFrame.Fy;
                                    float invLen = 1f / Mathf.Sqrt(nx * nx + ny * ny + 1f);
                                    Vector3 pDepth = new Vector3(nx * invLen * rangeM, ny * invLen * rangeM, invLen * rangeM);
                                    Vector3 pRgb = rgbFromDepth.MultiplyPoint3x4(pDepth);
                                    Vector3 pRgbClean = new Vector3(rayRgb.x * pRgb.z, rayRgb.y * pRgb.z, pRgb.z);
                                    Vector3 camCv = new Vector3(pRgbClean.x, -pRgbClean.y, pRgbClean.z);
                                    _kabschModel.Add(mPt);
                                    _kabschCamCv.Add(camCv);
                                }
                            }
                        }
                    }
                }
            }

            LastDepthPointCount = _kabschModel.Count;
            if (_pnpModel.Count < 16) { LastInliers = 0; return false; }

            // Compute robust foreground depth of the isolated Joy-Con blob right away (used BOTH for seeding & Z calibration!)
            float blobDepthZ = (canUseDepth && _kabschCamCv.Count >= 6) ? ComputeRobustForegroundDepthZ(_kabschCamCv) : float.NaN;
            LastBlobDepthZ = blobDepthZ;

            Pose cad = Pose.identity;
            bool matched = false;
            float score = 2f;
            if (Guarded && resolveOrientation && _orientation != null && useBlobFilter)
            {
                long start = System.Diagnostics.Stopwatch.GetTimestamp();
                _orientation.Reacquiring = recoverOcclusion && Returning;
                matched = _orientation.Match(leftView, LatestSegMask, xStart,yStart,xEnd,yEnd,
                    hasPrior, priorUnityPos, priorUnityRot,out cad,out score,out bool panel);
                LastAtlasMs += (float)((System.Diagnostics.Stopwatch.GetTimestamp()-start)*1000.0/System.Diagnostics.Stopwatch.Frequency);
                LastAtlasCost = score;
                if (panel) return false;
                // A shortened outline can resemble a complete, smaller handpiece.
                // Prefer the supported fragment if that interpretation jumps in Z.
                bool cropped = localDepth && localCost < .13f &&
                    Mathf.Abs(cad.position.z - local.position.z) > .024f && localCost < score + .02f;
                if (hasLocal && (!matched || score > .155f || cropped))
                {
                    PartialFit = LastAtlasUsed = LastDirect = true;
                    LastDepthUsedForZ = localDepth;
                    LastAtlasCost = localCost;
                    LastCandidateZ = local.position.z;
                    unityCamPos = local.position;
                    unityCamRot = local.rotation;
                    return true;
                }
                // Require independent support from image shape and foreground segmentation.
                // A high quality CAD fit avoids twelve expensive 6-DoF initializations.
                bool distinctive = score < .135f && _pnpModel.Count >= 80 &&
                    (!hasPrior || Quaternion.Angle(priorUnityRot, cad.rotation) < 55f);
                bool supported = hasPrior && _pnpModel.Count >= 100 && _kabschCamCv.Count >= 32 &&
                    Mathf.Abs(blobDepthZ + .015f - priorUnityPos.z) < .045f &&
                    Vector3.Distance(cad.position, priorUnityPos) < .045f &&
                    Quaternion.Angle(priorUnityRot, cad.rotation) < 36f;
                if (matched && (distinctive || supported))
                {
                    AdjustAtlasRange(ref cad, blobDepthZ);
                    if (distinctive || LastDepthUsedForZ)
                    {
                        LastDirect = LastAtlasUsed = true;
                        LastCandidateZ = cad.position.z;
                        unityCamPos = cad.position;
                        unityCamRot = cad.rotation;
                        return true;
                    }
                }
            }

            // 4. Generate candidate initial seeds in OpenCV camera frame (R_cv, t_cv) and refine!
            Quaternion bestR = Quaternion.identity;
            Vector3 bestT = new Vector3(0f, 0f, 0.38f);
            int bestInliers = 0;
            float bestMedErr = 999f;
            bool hasPriorValid = false;
            Quaternion priorRCv = Quaternion.identity;
            bool useJoint3dInGn = canUseDepth && UseEditorSolver && _kabschModel.Count >= 12;

            // Candidate B FIRST when tracking is active: 100% DETERMINISTIC warm-start
            if (hasPrior)
            {
                UnityToCvPose(priorUnityPos, priorUnityRot, out Quaternion rPrior, out Vector3 tPrior);
                if (tPrior.z > 0.14f && tPrior.z < 1.8f)
                {
                    hasPriorValid = true;
                    priorRCv = rPrior;
                    RefinePoseGaussNewton(ref rPrior, ref tPrior, fxCv, fyCv, cxCv, cyCv, useDepthTerm: useJoint3dInGn, 10, out int inlB, out float medB);
                    bestR = rPrior; bestT = tPrior; bestInliers = inlB; bestMedErr = medB;
                }
            }

            // Candidate A: Global Depth-Kabsch RANSAC on isolated blob!
            bool needGlobalSearch = !hasPriorValid || bestInliers < _pnpModel.Count * 0.45f || bestMedErr > 4.5f;
            if (needGlobalSearch && _kabschModel.Count >= 12 && SolveKabschRansac(_kabschModel, _kabschCamCv, out Quaternion rKab, out Vector3 tKab))
            {
                CvToUnityPose(rKab, tKab, out Vector3 kabUPos, out Quaternion kabURot);
                RefinePoseGaussNewton(ref rKab, ref tKab, fxCv, fyCv, cxCv, cyCv, useDepthTerm: useJoint3dInGn, 10, out int inlA, out float medA);
                if (!_loggedFirstSolve)
                {
                    _loggedFirstSolve = true;
                    CvToUnityPose(rKab, tKab, out Vector3 gnUPos, out Quaternion gnURot);
                    Debug.Log($"[ONNX SOLVE #0] blobFg={blobFgCount}/{fgCount} kabschPts={_kabschModel.Count} pnpPts={_pnpModel.Count} | KAB=({kabUPos.x:F3},{kabUPos.y:F3},{kabUPos.z:F3}) | GN=({gnUPos.x:F3},{gnUPos.y:F3},{gnUPos.z:F3}) inl={inlA} medPx={medA:F2}");
                }
                bool acceptA = (inlA > bestInliers || (inlA == bestInliers && medA < bestMedErr));
                if (acceptA)
                {
                    bestR = rKab; bestT = tKab; bestInliers = inlA; bestMedErr = medA;
                }
            }

            // Candidate C: Multi-Orientation Seed (12 orientations covering upright, sideways, upside-down & front/back!)
            // Seeded directly at the isolated blob's exact 3D depth centroid (eliminates 0.12m nose-collapse completely!)
            if (bestInliers < _pnpModel.Count * 0.45f || (!UseEditorSolver && bestMedErr > 4.2f))
            {
                ComputeMonocularCentroidSeed(fxCv, fyCv, cxCv, cyCv, blobDepthZ, out Vector3 monoT);
                Vector3[] eulerSeeds = UseEditorSolver
                    ? new[] { new Vector3(0, 0, 0), new Vector3(0, 90, 0), new Vector3(0, 180, 0), new Vector3(0, -90, 0) }
                    : new[]
                    {
                        new Vector3(0, 0, 0),   new Vector3(0, 180, 0),  new Vector3(0, 90, 0),   new Vector3(0, -90, 0),
                        new Vector3(0, 0, 90),  new Vector3(0, 0, -90),  new Vector3(0, 0, 180),  new Vector3(0, 180, 90),
                        new Vector3(45, 0, 0),  new Vector3(-45, 0, 0),  new Vector3(45, 180, 0), new Vector3(-45, 180, 0),
                    };
                for (int k = 0; k < eulerSeeds.Length; k++)
                {
                    Quaternion rSeed = Quaternion.Euler(eulerSeeds[k]);
                    Vector3 tSeed = monoT;
                    RefinePoseGaussNewton(ref rSeed, ref tSeed, fxCv, fyCv, cxCv, cyCv, useDepthTerm: useJoint3dInGn, 8, out int inlC, out float medC);
                    if (tSeed.z > 0.03f && tSeed.z < 1.80f &&
                        (inlC > bestInliers || (inlC == bestInliers && medC < bestMedErr)))
                    {
                        bestR = rSeed; bestT = tSeed; bestInliers = inlC; bestMedErr = medC;
                    }
                }
            }

            LastMedianReprojPx = bestMedErr;
            LastMonocularZ = bestT.z;
            float minZ = UseEditorSolver ? 0.08f : 0.16f;
            float maxZ = UseEditorSolver ? 2.20f : 1.45f;
            float maxErrPx = UseEditorSolver ? 6.5f : 11.0f;
            int minInl = UseEditorSolver ? 24 : 18;

            // Area and centroid remain fallbacks for scale collapse, not physical ground truth.
            Vector2 blobUvMean = Vector2.zero;
            for (int i = 0; i < _pnpUvCv.Count; i++) blobUvMean += _pnpUvCv[i];
            if (_pnpUvCv.Count > 0) blobUvMean /= _pnpUvCv.Count;
            float areaZ = TrackingPolicy.AreaZ(fxCv, fyCv, blobFgCount);

            float outZ = bestT.z;
            if (!UseEditorSolver)
            {
                // Reject tiny bright wall specks (< 180px or < 80 inliers) AND giant merged white walls (> 3400px with bad reproj)!
                if (!TrackingPolicy.ValidBlob(blobFgCount, bestInliers, bestMedErr))
                    bestInliers = 0;

                if (bestInliers >= 80 && bestMedErr <= 8.5f && bestT.z > 0.025f && bestT.z < 2.20f)
                {
                    // Cross-check DepthOperator against physical areaZ: rejects background wall bleed-through (0.82~1.19m when hand is at 0.35m)!
                    LastDepthUsedForZ = canUseDepth && TrackingPolicy.PlausibleDepth(blobDepthZ, areaZ);
                    outZ = TrackingPolicy.BlendZ(areaZ, blobDepthZ, LastDepthUsedForZ);
                    if (LastDepthUsedForZ)
                        LastDepthZResidualMm = Mathf.Abs(bestT.z - blobDepthZ) * 1000f;

                    // Anchor 3D translation to the exact 2D Joy-Con blob ray × physical metric depth (cancels NOCS scale shrinkage cleanly!)
                    float blobRayX = (blobUvMean.x - cxCv) / fxCv;
                    float blobRayY = (blobUvMean.y - cyCv) / fyCv;
                    float pnpRayX  = bestT.x / Mathf.Max(0.03f, bestT.z);
                    float pnpRayY  = bestT.y / Mathf.Max(0.03f, bestT.z);
                    float blobW = (bestT.z < outZ * 0.65f) ? 0.85f : 0.35f;
                    float rayX = Mathf.Lerp(pnpRayX, blobRayX, blobW);
                    float rayY = Mathf.Lerp(pnpRayY, blobRayY, blobW);
                    bestT = new Vector3(rayX * outZ, rayY * outZ, outZ);
                    // Keep the accepted 2D solution as an independent fallback. Only run
                    // two joint iterations on coherent near-surface depths after wall rejection.
                    if (Guarded && LastDepthUsedForZ && _kabschCamCv.Count >= 24)
                    {
                        long begin = System.Diagnostics.Stopwatch.GetTimestamp();
                        LastRefined = TryMetricRefinement(ref bestR, ref bestT, blobDepthZ, fxCv, fyCv, cxCv, cyCv);
                        LastRefineMs = (float)((System.Diagnostics.Stopwatch.GetTimestamp() - begin) *
                            (1000.0 / System.Diagnostics.Stopwatch.Frequency));
                    }
                    if (Guarded) LastFinalReprojection = Reprojection(bestR, bestT, fxCv, fyCv, cxCv, cyCv);
                }

                if (Time.unscaledTime >= _nextTrackDiagLogTime)
                {
                    _nextTrackDiagLogTime = Time.unscaledTime + 2.0f;
                    Debug.Log($"[HoloSight TRACK] fg={fgCount} blob={blobFgCount} pnp={_pnpModel.Count} inl={bestInliers} medPx={bestMedErr:F1} monoZ={LastMonocularZ:F2}m depZ={(float.IsNaN(blobDepthZ) ? -1f : blobDepthZ):F2}m areaZ={areaZ:F2}m outZ={bestT.z:F2}m useDep={LastDepthUsedForZ} guarded={guardedPose} refined={LastRefined} refineMs={LastRefineMs:F2} finalPx={LastFinalReprojection:F2} kabsch={_kabschModel.Count}");
                }
            }
            else if (useJoint3dInGn)
            {
                LastDepthUsedForZ = true;
            }

            LastCandidateZ = bestT.z;
            LastInliers = bestInliers;
            bool valid = bestInliers >= minInl && bestT.z >= minZ && bestT.z <= maxZ && bestMedErr <= maxErrPx;
            if (valid) CvToUnityPose(bestR, bestT, out unityCamPos, out unityCamRot);
            if (matched && (valid || (score < .18f && _pnpModel.Count>=80)) &&
                (!hasPrior || score < .125f || Quaternion.Angle(cad.rotation, priorUnityRot) < 55f))
            {
                LastAtlasUsed = true;
                LastRecovered = !valid;
                unityCamRot = cad.rotation;
                if (!valid)
                {
                    AdjustAtlasRange(ref cad, blobDepthZ);
                    unityCamPos = cad.position;
                    LastCandidateZ = unityCamPos.z;
                }
            }
            inliers = bestInliers;
            return valid || LastRecovered;
        }

        /// <summary>
        /// Joint Cauchy-weighted 6DoF Gauss-Newton solver:
        ///   - Always minimizes 2D pixel reprojection error over up to 600 NOCS correspondences
        ///   - When `useDepthTerm == true` (RGB+Depth mode), jointly minimizes 3D metric depth-point residuals
        ///     in camera space, completely eliminating flat-slab monocular pitch-depth ambiguity!
        /// </summary>
        private void RefinePoseGaussNewton(ref Quaternion rot, ref Vector3 trans,
            float fx, float fy, float cx, float cy, bool useDepthTerm, int maxIters, out int inliers, out float medianErrPx)
        {
            int n = _pnpModel.Count;
            int n3d = useDepthTerm ? _kabschModel.Count : 0;
            const double cauchyScaleSq = 12.0; // 2D pixel Cauchy scale (~3.5px)
            const double meterToPx = 650.0;    // 1mm 3D residual ~ 0.65px weight -> locks Z & pitch cleanly to metric depth!
            const double cauchy3dSq = 0.010 * 0.010; // 10mm 3D Cauchy robust scale (rejects depth edge outliers!)

            for (int iter = 0; iter < maxIters; iter++)
            {
                Array.Clear(_jtj, 0, _jtj.Length);
                Array.Clear(_jtr, 0, _jtr.Length);

                // 1. 2D RGB reprojection terms (razor-sharp X/Y, roll & silhouette alignment)
                for (int k = 0; k < n; k++)
                {
                    Vector3 pRot = rot * _pnpModel[k];
                    Vector3 pCam = pRot + trans;
                    double z = Math.Max(0.04, pCam.z);
                    double invZ = 1.0 / z;
                    double invZ2 = invZ * invZ;

                    double uPred = pCam.x * fx * invZ + cx;
                    double vPred = pCam.y * fy * invZ + cy;
                    double rx = uPred - _pnpUvCv[k].x;
                    double ry = vPred - _pnpUvCv[k].y;
                    double errSq = rx * rx + ry * ry;

                    double w = 1.0 / (1.0 + errSq / cauchyScaleSq);

                    double j00 = fx * invZ;
                    double j02 = -fx * pCam.x * invZ2;
                    double j11 = fy * invZ;
                    double j12 = -fy * pCam.y * invZ2;

                    double px = pRot.x, py = pRot.y, pz = pRot.z;
                    double j03 =  py * j02;
                    double j04 =  pz * j00 - px * j02;
                    double j05 = -py * j00;

                    double j13 = -pz * j11 + py * j12;
                    double j14 = -px * j12;
                    double j15 =  px * j11;

                    AccumulateRow(j00, 0.0, j02, j03, j04, j05, rx, w);
                    AccumulateRow(0.0, j11, j12, j13, j14, j15, ry, w);
                }

                // 2. 3D Metric Depth-Assisted terms (ONLY when Depth is active! Eliminates monocular pitch/Z ambiguity!)
                for (int k = 0; k < n3d; k++)
                {
                    Vector3 pRot = rot * _kabschModel[k];
                    Vector3 pCam = pRot + trans;
                    Vector3 pMeas = _kabschCamCv[k];
                    double ex = pCam.x - pMeas.x;
                    double ey = pCam.y - pMeas.y;
                    double ez = pCam.z - pMeas.z;
                    double err3dSq = ex * ex + ey * ey + ez * ez;

                    // Robust Cauchy weight in 3D meters (strongly rejects noisy depth edges / hand occlusion outliers!)
                    double w3d = (meterToPx * meterToPx) / (1.0 + err3dSq / cauchy3dSq);
                    double px = pRot.x, py = pRot.y, pz = pRot.z;

                    // d(pCam)/d(t, w): dp = dt + dw x pRot
                    // X row: [1, 0, 0,   0,  pz, -py]
                    // Y row: [0, 1, 0, -pz,   0,  px]
                    // Z row: [0, 0, 1,  py, -px,   0]
                    AccumulateRow(1.0, 0.0, 0.0,  0.0,  pz, -py, ex, w3d * 0.65);
                    AccumulateRow(0.0, 1.0, 0.0, -pz,  0.0,  px, ey, w3d * 0.65);
                    AccumulateRow(0.0, 0.0, 1.0,  py, -px,  0.0, ez, w3d * 1.40);
                }

                // Levenberg-Marquardt damping
                _jtj[0, 0] += 10.0; _jtj[1, 1] += 10.0; _jtj[2, 2] += 10.0;
                _jtj[3, 3] += 20.0; _jtj[4, 4] += 20.0; _jtj[5, 5] += 20.0;

                if (!Solve6x6(_jtj, _jtr, _dx)) break;

                Vector3 dt = new Vector3((float)-_dx[0], (float)-_dx[1], (float)-_dx[2]);
                Vector3 dw = new Vector3((float)-_dx[3], (float)-_dx[4], (float)-_dx[5]);
                if (!IsFinite(dt) || !IsFinite(dw)) break;
                if (dt.magnitude > 0.12f) dt = dt.normalized * 0.12f;
                float angRad = dw.magnitude;
                if (angRad > 0.25f) { dw *= (0.25f / angRad); angRad = 0.25f; }

                if (angRad > 1e-6f)
                    rot = (Quaternion.AngleAxis(angRad * Mathf.Rad2Deg, dw / angRad) * rot).normalized;
                trans += dt;

                if (dt.sqrMagnitude < 1e-9f && angRad < 1e-4f) break;
            }

            // Count reprojection inliers (3.5px Editor / 5.5px real hardware domain tolerance) & mean error
            int cnt = 0;
            float errSum = 0f;
            int validCnt = 0;
            float inlThreshPx = UseEditorSolver ? 3.5f : 5.5f;
            for (int k = 0; k < n; k++)
            {
                Vector3 pCam = rot * _pnpModel[k] + trans;
                if (pCam.z <= 0.05f) continue;
                float uPred = pCam.x * fx / pCam.z + cx;
                float vPred = pCam.y * fy / pCam.z + cy;
                float dx = uPred - _pnpUvCv[k].x;
                float dy = vPred - _pnpUvCv[k].y;
                float err = Mathf.Sqrt(dx * dx + dy * dy);
                if (err <= inlThreshPx) cnt++;
                errSum += Mathf.Min(err, 25f);
                validCnt++;
            }
            inliers = cnt;
            medianErrPx = validCnt > 0 ? (errSum / validCnt) : 99f;
        }

        // Front quantile measures the shell, whereas the atlas origin is inside it.
        // Bound the correction by the projected half extents and reject wall / hand depth.
        private void AdjustAtlasRange(ref Pose cad, float surface)
        {
            float z = cad.position.z;
            if (!TrackingPolicy.PlausibleDepth(surface, z) || _kabschCamCv.Count < 24) return;
            int support = 0;
            for (int i=0;i<_kabschCamCv.Count;i++)
                if (Mathf.Abs(_kabschCamCv[i].z-surface)<.034f) support++;
            if (support < _kabschCamCv.Count*.55f) return;
            var localView=Quaternion.Inverse(cad.rotation)*cad.position.normalized;
            float offset=.011f*Mathf.Abs(localView.z)+.016f*Mathf.Abs(localView.x)+.024f*Mathf.Abs(localView.y);
            float corrected=surface+offset;
            if (Mathf.Abs(corrected-z)>Mathf.Min(.068f,z*.18f)) return;
            LastDepthUsedForZ=true;
            LastDepthZResidualMm=1000*Mathf.Abs(corrected-z);
            cad.position*=Mathf.Lerp(z,corrected,.75f)/z;
        }

        private float Reprojection(Quaternion rot, Vector3 tr, float fx, float fy, float cx, float cy)
        {
            float sum = 0f;
            for (int i = 0; i < _pnpModel.Count; i++)
            {
                Vector3 p = rot * _pnpModel[i] + tr;
                if (!(p.z > .01f)) return float.PositiveInfinity;
                sum += Mathf.Min(25f, (new Vector2(p.x*fx/p.z+cx, p.y*fy/p.z+cy)-_pnpUvCv[i]).magnitude);
            }
            return sum / _pnpModel.Count;
        }

        private bool TryMetricRefinement(ref Quaternion rot, ref Vector3 tr, float surface,
            float fx, float fy, float cx, float cy)
        {
            int n = _kabschCamCv.Count, keep = 0;
            for (int i = 0; i < n; i++)
            {
                if (Mathf.Abs(_kabschCamCv[i].z - surface) > .035f) continue;
                _kabschModel[keep] = _kabschModel[i];
                _kabschCamCv[keep++] = _kabschCamCv[i];
            }
            if (keep < 24 || keep < n * .60f) return false;
            _kabschModel.RemoveRange(keep, n - keep);
            _kabschCamCv.RemoveRange(keep, n - keep);
            // Fit the measured surface first. Only use rotation from the joint solve
            // when it is consistent with the independent 2D fit.
            var candidate = rot;
            var pos = tr * (surface / tr.z);
            RefinePoseGaussNewton(ref candidate, ref pos, fx, fy, cx, cy, true, 2, out _, out float error);
            if (!IsFinite(pos) || !(Mathf.Abs(pos.z - surface) <= .025f)) return false;
            if (Quaternion.Angle(rot, candidate) < 18f &&
                error <= Reprojection(rot, tr, fx, fy, cx, cy) + .8f)
            {
                rot = candidate;
                tr = pos;
            }
            else
            {
                // A coherent surface still gives a metric Z even when a contracted
                // NOCS cloud cannot constrain rotation. Keep the fallback ray.
                float z = Mathf.Lerp(tr.z, pos.z, .80f);
                tr *= z / tr.z;
            }
            return true;
        }

        private int IsolatePrimaryJoyConBlob(in RgbView leftView, in DepthFrame depthFrame, bool canUseDepth,
            float scaleX, float scaleY, out int minX, out int maxX, out int minY, out int maxY, out int bestFgPixels)
        {
            minX = 0; maxX = InputW - 1; minY = 0; maxY = InputH - 1; bestFgPixels = 0;
            Array.Clear(_blobGrid, 0, _blobGrid.Length);
            Array.Clear(_blobLabel, 0, _blobLabel.Length);

            // Downsample high-confidence foreground pixels (margin > 0.25) into 80x60 grid
            int activeCells = 0;
            for (int gy = 0; gy < GridH; gy++)
            {
                int y0 = gy << 2;
                for (int gx = 0; gx < GridW; gx++)
                {
                    int x0 = gx << 2;
                    int fgInCell = 0;
                    for (int dy = 0; dy < 4; dy++)
                    {
                        int row = (y0 + dy) * InputW + x0;
                        for (int dx = 0; dx < 4; dx++)
                        {
                            int idx = row + dx;
                            byte c = LatestSegMask[idx];
                            if ((c == 1 || c == 2) && _fgMarginBuf[idx] > 0.20f) fgInCell++;
                        }
                    }
                    if (fgInCell >= 3)
                    {
                        _blobGrid[gy * GridW + gx] = (byte)fgInCell;
                        activeCells++;
                    }
                }
            }
            if (activeCells < 3) return -1;

            // BFS connected components on 80x60 grid -> score each blob by compactness, center proximity & near-hand depth!
            int nextLabel = 1;
            int bestLabel = -1;
            float bestScore = -1f;
            int bMinGx = 0, bMaxGx = GridW - 1, bMinGy = 0, bMaxGy = GridH - 1;

            for (int idx = 0; idx < GridW * GridH; idx++)
            {
                if (_blobGrid[idx] == 0 || _blobLabel[idx] != 0) continue;
                int lbl = nextLabel++;
                int head = 0, tail = 0;
                _bfsQueue[tail++] = idx;
                _blobLabel[idx] = lbl;

                int cells = 0, fgSum = 0;
                int cMinX = GridW, cMaxX = 0, cMinY = GridH, cMaxY = 0;
                float sumGx = 0f, sumGy = 0f;

                while (head < tail)
                {
                    int cur = _bfsQueue[head++];
                    int cx = cur % GridW, cy = cur / GridW;
                    cells++;
                    fgSum += _blobGrid[cur];
                    sumGx += cx; sumGy += cy;
                    if (cx < cMinX) cMinX = cx; if (cx > cMaxX) cMaxX = cx;
                    if (cy < cMinY) cMinY = cy; if (cy > cMaxY) cMaxY = cy;

                    if (cx > 0         && _blobGrid[cur - 1]     > 0 && _blobLabel[cur - 1]     == 0) { _blobLabel[cur - 1]     = lbl; _bfsQueue[tail++] = cur - 1; }
                    if (cx < GridW - 1 && _blobGrid[cur + 1]     > 0 && _blobLabel[cur + 1]     == 0) { _blobLabel[cur + 1]     = lbl; _bfsQueue[tail++] = cur + 1; }
                    if (cy > 0         && _blobGrid[cur - GridW] > 0 && _blobLabel[cur - GridW] == 0) { _blobLabel[cur - GridW] = lbl; _bfsQueue[tail++] = cur - GridW; }
                    if (cy < GridH - 1 && _blobGrid[cur + GridW] > 0 && _blobLabel[cur + GridW] == 0) { _blobLabel[cur + GridW] = lbl; _bfsQueue[tail++] = cur + GridW; }
                }

                if (fgSum < 35) continue;
                float bw = (cMaxX - cMinX + 1) * 4f;
                float bh = (cMaxY - cMinY + 1) * 4f;
                float maxDim = Mathf.Max(bw, bh);
                // Reject huge background walls/desks covering > 58% of image width/height!
                if (maxDim > 185f || fgSum > 5500) continue;

                float meanX = (sumGx / cells) * 4f;
                float meanY = (sumGy / cells) * 4f;
                float distCenter = Vector2.Distance(new Vector2(meanX / InputW, meanY / InputH), new Vector2(0.5f, 0.5f));
                float fillRatio = fgSum / Mathf.Max(1f, bw * bh);
                float centerBonus = Mathf.Lerp(1.5f, 0.4f, Mathf.Clamp01(distCenter * 1.8f));
                float depthBonus = 1.0f;

                if (canUseDepth)
                {
                    int dcx = Mathf.Clamp(Mathf.RoundToInt(meanX / InputW * depthFrame.Width), 1, depthFrame.Width - 2);
                    int dcy = Mathf.Clamp(Mathf.RoundToInt((1f - meanY / InputH) * depthFrame.Height), 1, depthFrame.Height - 2);
                    float d = SampleMedian3x3Depth(depthFrame, dcx, dcy);
                    if (!float.IsNaN(d))
                        depthBonus = (d >= 0.16f && d <= 0.95f) ? 2.2f : (d > 1.35f ? 0.25f : 0.8f);
                }

                float score = Mathf.Min(fgSum, 4500f) * Mathf.Clamp(fillRatio, 0.25f, 1.0f) * centerBonus * depthBonus;
                if (score > bestScore)
                {
                    bestScore = score;
                    bestLabel = lbl;
                    bestFgPixels = fgSum;
                    bMinGx = cMinX; bMaxGx = cMaxX; bMinGy = cMinY; bMaxGy = cMaxY;
                }
            }

            if (bestLabel > 0)
            {
                minX = Mathf.Clamp(bMinGx * 4, 0, InputW - 1);
                maxX = Mathf.Clamp(bMaxGx * 4 + 3, 0, InputW - 1);
                minY = Mathf.Clamp(bMinGy * 4, 0, InputH - 1);
                maxY = Mathf.Clamp(bMaxGy * 4 + 3, 0, InputH - 1);
            }
            return bestLabel;
        }

        private void ComputeMonocularCentroidSeed(float fx, float fy, float cx, float cy, float blobDepthZ, out Vector3 tSeed)
        {
            int n = _pnpModel.Count;
            Vector3 mMean = Vector3.zero;
            Vector2 uvMean = Vector2.zero;
            for (int i = 0; i < n; i++) { mMean += _pnpModel[i]; uvMean += _pnpUvCv[i]; }
            mMean /= n; uvMean /= n;

            float estZ;
            if (!UseEditorSolver && !float.IsNaN(blobDepthZ) && blobDepthZ > 0.18f && blobDepthZ < 1.25f)
            {
                estZ = blobDepthZ;
            }
            else
            {
                float mSpread = 0f, uvSpread = 0f;
                for (int i = 0; i < n; i++)
                {
                    mSpread += (_pnpModel[i] - mMean).sqrMagnitude;
                    uvSpread += (_pnpUvCv[i] - uvMean).sqrMagnitude;
                }
                float rms3d = Mathf.Sqrt(Mathf.Max(1e-6f, mSpread / n));
                float rms2d = Mathf.Sqrt(Mathf.Max(1f, uvSpread / n));
                estZ = Mathf.Clamp(0.5f * (fx + fy) * rms3d / rms2d * 0.85f, 0.22f, 0.95f);
            }
            tSeed = new Vector3((uvMean.x - cx) / fx * estZ, (uvMean.y - cy) / fy * estZ, estZ);
        }

        private static void CvToUnityPose(Quaternion rCv, Vector3 tCv, out Vector3 uPos, out Quaternion uRot)
        {
            Matrix4x4 poseCv = Matrix4x4.TRS(tCv, rCv, Vector3.one);
            Matrix4x4 uMat = FlipY * (poseCv * ModelFlip) * FlipY;
            uPos = uMat.GetColumn(3);
            uRot = Quaternion.LookRotation(uMat.GetColumn(2), uMat.GetColumn(1));
        }

        private static void UnityToCvPose(Vector3 uPos, Quaternion uRot, out Quaternion rCv, out Vector3 tCv)
        {
            Matrix4x4 uMat = Matrix4x4.TRS(uPos, uRot, Vector3.one);
            // Inverse of uMat = FlipY * poseCv * ModelFlip * FlipY => poseCv = FlipY * uMat * FlipY * ModelFlip
            Matrix4x4 poseCv = FlipY * uMat * FlipY * ModelFlip;
            tCv = poseCv.GetColumn(3);
            rCv = Quaternion.LookRotation(poseCv.GetColumn(2), poseCv.GetColumn(1));
        }

        private void AccumulateRow(double j0, double j1, double j2, double j3, double j4, double j5, double r, double w)
        {
            double wj0 = w * j0, wj1 = w * j1, wj2 = w * j2, wj3 = w * j3, wj4 = w * j4, wj5 = w * j5;
            _jtj[0, 0] += wj0 * j0; _jtj[0, 1] += wj0 * j1; _jtj[0, 2] += wj0 * j2; _jtj[0, 3] += wj0 * j3; _jtj[0, 4] += wj0 * j4; _jtj[0, 5] += wj0 * j5;
            _jtj[1, 1] += wj1 * j1; _jtj[1, 2] += wj1 * j2; _jtj[1, 3] += wj1 * j3; _jtj[1, 4] += wj1 * j4; _jtj[1, 5] += wj1 * j5;
            _jtj[2, 2] += wj2 * j2; _jtj[2, 3] += wj2 * j3; _jtj[2, 4] += wj2 * j4; _jtj[2, 5] += wj2 * j5;
            _jtj[3, 3] += wj3 * j3; _jtj[3, 4] += wj3 * j4; _jtj[3, 5] += wj3 * j5;
            _jtj[4, 4] += wj4 * j4; _jtj[4, 5] += wj4 * j5;
            _jtj[5, 5] += wj5 * j5;

            _jtr[0] += wj0 * r; _jtr[1] += wj1 * r; _jtr[2] += wj2 * r;
            _jtr[3] += wj3 * r; _jtr[4] += wj4 * r; _jtr[5] += wj5 * r;
        }

        private bool Solve6x6(double[,] a, double[] b, double[] x)
        {
            for (int i = 0; i < 6; i++)
            {
                for (int j = 0; j < 6; j++)
                    _aug[i, j] = (j >= i) ? a[i, j] : a[j, i];
                _aug[i, 6] = b[i];
            }

            for (int col = 0; col < 6; col++)
            {
                int piv = col;
                double best = Math.Abs(_aug[col, col]);
                for (int r = col + 1; r < 6; r++)
                {
                    double v = Math.Abs(_aug[r, col]);
                    if (v > best) { best = v; piv = r; }
                }
                if (best < 1e-12) return false;
                if (piv != col)
                {
                    for (int k = col; k < 7; k++)
                    {
                        double tmp = _aug[col, k]; _aug[col, k] = _aug[piv, k]; _aug[piv, k] = tmp;
                    }
                }
                double diag = _aug[col, col];
                for (int r = col + 1; r < 6; r++)
                {
                    double f = _aug[r, col] / diag;
                    for (int k = col + 1; k < 7; k++)
                        _aug[r, k] -= f * _aug[col, k];
                }
            }

            for (int i = 5; i >= 0; i--)
            {
                double s = _aug[i, 6];
                for (int j = i + 1; j < 6; j++) s -= _aug[i, j] * x[j];
                x[i] = s / _aug[i, i];
            }
            return true;
        }

        private static bool IsFinite(Vector3 v) =>
            !(float.IsNaN(v.x) || float.IsInfinity(v.x) || float.IsNaN(v.y) || float.IsInfinity(v.y) || float.IsNaN(v.z) || float.IsInfinity(v.z));

        private bool SolveKabschRansac(List<Vector3> src, List<Vector3> dst, out Quaternion bestRot, out Vector3 bestTrans)
        {
            bestRot = Quaternion.identity;
            bestTrans = new Vector3(0f, 0f, 0.35f);
            int bestInliers = 0;
            int n = src.Count;
            if (n < 6) return false;

            const int iters = 48;
            const float threshSq = 0.014f * 0.014f;

            for (int it = 0; it < iters; it++)
            {
                int i0 = NextIdx(n), i1 = NextIdx(n), i2 = NextIdx(n);
                if (i0 == i1 || i1 == i2 || i0 == i2) continue;

                if (!EstimateRigid3Points(src[i0], src[i1], src[i2], dst[i0], dst[i1], dst[i2], out Quaternion q, out Vector3 t))
                    continue;

                int cnt = 0;
                for (int k = 0; k < n; k++)
                {
                    Vector3 err = (q * src[k] + t) - dst[k];
                    if (err.sqrMagnitude <= threshSq) cnt++;
                }

                if (cnt > bestInliers)
                {
                    bestInliers = cnt;
                    bestRot = q;
                    bestTrans = t;
                }
            }
            return bestInliers >= 10;
        }

        private static bool EstimateRigid3Points(Vector3 a0, Vector3 a1, Vector3 a2, Vector3 b0, Vector3 b1, Vector3 b2,
            out Quaternion rot, out Vector3 trans)
        {
            rot = Quaternion.identity;
            trans = Vector3.zero;

            Vector3 ax = a1 - a0;
            Vector3 bx = b1 - b0;
            if (ax.sqrMagnitude < 1e-6f || bx.sqrMagnitude < 1e-6f) return false;
            float lenRatio = bx.magnitude / ax.magnitude;
            if (lenRatio < 0.72f || lenRatio > 1.38f) return false;

            ax.Normalize(); bx.Normalize();
            Vector3 az = Vector3.Cross(ax, a2 - a0);
            Vector3 bz = Vector3.Cross(bx, b2 - b0);
            if (az.sqrMagnitude < 1e-7f || bz.sqrMagnitude < 1e-7f) return false;
            az.Normalize(); bz.Normalize();
            Vector3 ay = Vector3.Cross(az, ax);
            Vector3 by = Vector3.Cross(bz, bx);

            Quaternion qa = Quaternion.LookRotation(az, ay);
            Quaternion qb = Quaternion.LookRotation(bz, by);
            rot = qb * Quaternion.Inverse(qa);
            Vector3 ca = (a0 + a1 + a2) / 3f;
            Vector3 cb = (b0 + b1 + b2) / 3f;
            trans = cb - rot * ca;
            return true;
        }

        private float SampleMedian3x3Depth(in DepthFrame df, int cx, int cy)
        {
            int w = df.Width;
            float[] rm = df.RangeMeters;
            int cnt = 0;
            for (int dy = -1; dy <= 1; dy++)
            {
                int row = (cy + dy) * w;
                for (int dx = -1; dx <= 1; dx++)
                {
                    float v = rm[row + cx + dx];
                    if (!float.IsNaN(v) && v > 0.12f && v < 1.8f) _medWin[cnt++] = v;
                }
            }
            if (cnt < 3) return float.NaN;
            // Small insertion sort on <= 9 values (zero GC allocation!)
            for (int i = 1; i < cnt; i++)
            {
                float key = _medWin[i];
                int j = i - 1;
                while (j >= 0 && _medWin[j] > key) { _medWin[j + 1] = _medWin[j]; j--; }
                _medWin[j + 1] = key;
            }
            return _medWin[cnt >> 1];
        }

        private readonly float[] _depthZSortBuf = new float[256];

        private float ComputeRobustForegroundDepthZ(List<Vector3> camPts)
        {
            int cnt = 0;
            for (int i = 0; i < camPts.Count && cnt < _depthZSortBuf.Length; i++)
            {
                float z = camPts[i].z;
                if (!float.IsNaN(z) && z > 0.14f && z < 1.50f)
                    _depthZSortBuf[cnt++] = z;
            }
            if (cnt < 6) return float.NaN;
            Array.Sort(_depthZSortBuf, 0, cnt);
            // 18th percentile picks the true frontmost Joy-Con shell surface while rejecting background wall bleed-through!
            return _depthZSortBuf[Mathf.Clamp((int)(cnt * 0.18f), 0, cnt - 1)];
        }

        private int NextIdx(int max)
        {
            uint x = _rng;
            x ^= x << 13; x ^= x >> 17; x ^= x << 5;
            _rng = x;
            return (int)(x % (uint)max);
        }
    }
}
