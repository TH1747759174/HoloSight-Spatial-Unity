using System;
using System.Collections.Generic;
using Holosight.Vision.Targets;
using UnityEngine;

namespace Holosight.Vision
{
    public readonly struct RgbView
    {
        public readonly int Width;
        public readonly int Height;
        public readonly float Fx;
        public readonly float Fy;
        public readonly float Cx;
        public readonly float Cy;
        public readonly Matrix4x4 ViewFromLeft;
        public readonly Color32[] Pixels;

        public bool IsValid =>
            Pixels != null &&
            Width > 0 &&
            Height > 0 &&
            Pixels.Length == Width * Height &&
            Fx > 1f &&
            Fy > 1f;

        public RgbView(
            int width,
            int height,
            float fx,
            float fy,
            float cx,
            float cy,
            Matrix4x4 viewFromLeft,
            Color32[] pixels)
        {
            Width = width;
            Height = height;
            Fx = fx;
            Fy = fy;
            Cx = cx;
            Cy = cy;
            ViewFromLeft = viewFromLeft;
            Pixels = pixels;
        }
    }

    public struct RgbdTrackResult
    {
        public bool Accepted;
        public Vector3 Position;
        public Quaternion Rotation;
        public float Cost;
        public float ObservationCost;
        public bool Reacquired;
        public int PatchInliers;
        public float PatchSpanPx;
        public float PatchErrorPx;
        public int SurfaceInliers;
        public int SurfaceDarkInliers;
        public float SurfaceSpanPx;
        public float SilhouetteErrorPx;
        public float DetailErrorPx;
        public float SignatureError;
        public float DepthMedianMeters;
        public float DepthInlierRatio;
        public int DepthSupportedCount;
        public int OccludedSamples;
        public int ActiveSamples;
        public float OccludedFraction;
        public bool ShellSupported;
        public bool TrustedDetector;
        public bool RejectedDetector;
        public float DetectorConfidence;
        public Quaternion PatchRotation;
        public float PatchMotionConfidence;
        public bool DetectorGeometrySupported;
        public float DirectionMargin;
    }

    // Joint 6DoF Stereo RGB + Depth pose refiner.
    // Optimizes pose over bidirectional 3x3-px Z-buffered silhouette & dark-feature IoU,
    // Chamfer rim contour, calibrated interior depth surface residuals, and gated VIO + detector fusion.
    public sealed class RgbdPoseRefiner
    {
        struct SurfaceSample
        {
            public Vector3 Position;
            public Vector3 Normal;
            public byte AppearanceClass; // 1 = white shell/rail keys, 2 = dark rail/ZR/IR/keys/stick
            public bool IsDetailEdge;
        }

        sealed class ViewFields
        {
            public const int CellSize = 3;
            public int FullWidth;
            public int FullHeight;
            public int RoiX0;
            public int RoiY0;
            public int RoiW;
            public int RoiH;
            public int CellW;
            public int CellH;
            public byte[] Labels = Array.Empty<byte>();
            public float[] SilhouetteDist = Array.Empty<float>();
            public float[] DetailDist = Array.Empty<float>();
            public byte[] ObsCells = Array.Empty<byte>();
            public byte[] ModCells = Array.Empty<byte>();
            public byte[] ModCellsFilled = Array.Empty<byte>();
            public float[] ModCellZ = Array.Empty<float>();
            public int[] TouchedModCells = Array.Empty<int>();
            public int TouchedModCount;
            public bool Ready;
        }

        const float MaxChamferDist = 14f;

        readonly DepthPoseRefiner depthRefiner = new DepthPoseRefiner();
        readonly ViewFields leftFields = new ViewFields();
        readonly ViewFields rightFields = new ViewFields();
        readonly VisiblePatchTracker patchTracker = new VisiblePatchTracker();
        readonly VisiblePatchTracker rightPatchTracker = new VisiblePatchTracker();
        TrackingTargetProfile targetProfile;
        readonly List<(Vector3 position, Quaternion rotation, float cost)> seedTrials = new(56);

        public RgbdPoseRefiner(TrackingTargetProfile profile = null)
        {
            SetTargetProfile(profile);
        }

        public TrackingTargetProfile TargetProfile => targetProfile;

        public void SetTargetProfile(TrackingTargetProfile profile)
        {
            targetProfile = profile ?? Hac016TargetProfile.Create();
            if (targetProfile.PixelClassifier == null)
                targetProfile.PixelClassifier = new GenericNeutralPixelClassifier();
        }

        SurfaceSample[] samples = Array.Empty<SurfaceSample>();
        float[] depthDeltaScratch = Array.Empty<float>();
        float[] depthMinRange = Array.Empty<float>();
        int[] depthBestSample = Array.Empty<int>();
        int[] depthTouched = Array.Empty<int>();
        bool[] depthHandMask = Array.Empty<bool>();
        bool hasActiveShellAxis;
        bool hasActiveShellPlane;
        ShellObservationEstimate activeShell;
        readonly int[] axisPreferredSign = { 1, 1, 1, 1, 1, 1 };
        readonly float[,] gnH = new float[6, 6];
        readonly float[] gnB = new float[6];
        readonly float[] gnDelta = new float[6];
        readonly float[,] gnAug = new float[6, 7];
        readonly List<(Vector3 model, Vector2 pixel)> patchMatchScratch = new(32);
        readonly List<(Vector3 model, Vector2 pixel)> rightPatchMatchScratch = new(32);
        byte[] extMask;
        int extMaskOffset, extMaskW, extMaskH;

        public void SetExternalSegmentationMask(byte[] buf, int offset, int w, int h)
        {
            extMask = buf;
            extMaskOffset = offset;
            extMaskW = w;
            extMaskH = h;
        }

        public float[] LastPredictedRange => depthRefiner.LastPredictedRange;

        public void ComputeDisplayRange(in DepthFrame depth, Vector3 position, Quaternion rotation)
        {
            depthRefiner.ComputePredictedRange(depth, position, rotation);
        }
        public bool HasModel => samples.Length > 0;

        public bool TryAssistRearDisplay(in RgbView left, in RgbView right, in DepthFrame depth,
            Vector3 position, ref Quaternion rotation) =>
            targetProfile.ShellObserver != null &&
            targetProfile.ShellObserver.TryAssistRearDisplay(left, right, depth, position, ref rotation);

        float detectorConfidenceHistory;

        internal void ResetTracking()
        {
            detectorConfidenceHistory = 0f;
            pendingAlternative = false;
            patchTracker.Remember(default, default, default);
            rightPatchTracker.Remember(default, default, default);
        }

        internal void LoadCadAppearance(CadAppearanceCheck cad, float scale)
        {
            var dark = new List<int>();
            var light = new List<int>();
            for (int i = 0; i < cad.TriangleClasses.Length; i++)
            {
                var list = cad.TriangleClasses[i] == 2 ? dark : light;
                for (int j = 0; j < 3; j++) list.Add(cad.Indices[i * 3 + j]);
            }
            Mesh lightMesh = new Mesh { vertices = cad.Vertices };
            Mesh darkMesh = new Mesh { vertices = cad.Vertices };
            try
            {
                lightMesh.SetTriangles(light, 0, false);
                darkMesh.SetTriangles(dark, 0, false);
                LoadExteriorMeshes(new (Mesh, Vector3, byte)[]
                {
                    (lightMesh, Vector3.zero, 1), (darkMesh, Vector3.zero, 2)
                }, scale);
            }
            finally
            {
                if (Application.isPlaying)
                {
                    UnityEngine.Object.Destroy(lightMesh);
                    UnityEngine.Object.Destroy(darkMesh);
                }
                else
                {
                    UnityEngine.Object.DestroyImmediate(lightMesh);
                    UnityEngine.Object.DestroyImmediate(darkMesh);
                }
            }
        }

        public void LoadExteriorMeshes(IReadOnlyList<(Mesh mesh, Vector3 offset, byte appearanceClass)> parts, float scale)
        {
            var vertList = new List<Vector3>(8192);
            var idxList = new List<int>(24576);

            Vector3 bboxMin = new Vector3(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
            Vector3 bboxMax = new Vector3(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);

            for (int p = 0; p < parts.Count; p++)
            {
                var (mesh, offset, _) = parts[p];
                if (!mesh) continue;

                var mVerts = mesh.vertices;
                var mTris = mesh.triangles;
                int baseIdx = vertList.Count;

                for (int i = 0; i < mVerts.Length; i++)
                {
                    Vector3 v = (offset + mVerts[i]) * scale;
                    vertList.Add(v);
                    bboxMin = Vector3.Min(bboxMin, v);
                    bboxMax = Vector3.Max(bboxMax, v);
                }

                for (int t = 0; t + 2 < mTris.Length; t += 3)
                {
                    idxList.Add(baseIdx + mTris[t]);
                    idxList.Add(baseIdx + mTris[t + 1]);
                    idxList.Add(baseIdx + mTris[t + 2]);
                }
            }

            if (vertList.Count == 0 || idxList.Count < 3)
            {
                samples = Array.Empty<SurfaceSample>();
                return;
            }

            depthRefiner.LoadMesh(vertList.ToArray(), idxList.ToArray());

            Vector3 bboxCenter = 0.5f * (bboxMin + bboxMax);
            float diag = Vector3.Distance(bboxMin, bboxMax);

            // Sample dense exterior surface points into separate white/dark grids (~1500-2000 samples)
            float gridStep = Mathf.Max(0.0016f, diag / 58f);
            List<SurfaceSample> collected = CollectGridSamples(vertList, parts, gridStep);
            if (collected.Count > 2200)
            {
                gridStep *= Mathf.Sqrt((float)collected.Count / 1850f);
                collected = CollectGridSamples(vertList, parts, gridStep);
            }
            else if (collected.Count < 1100)
            {
                gridStep *= 0.78f;
                collected = CollectGridSamples(vertList, parts, gridStep);
            }

            // Ensure outward-facing normals relative to exterior shell centroid
            float dotSum = 0f;
            for (int i = 0; i < collected.Count; i++)
            {
                dotSum += Vector3.Dot(collected[i].Normal, collected[i].Position - bboxCenter);
            }
            if (dotSum < 0f)
            {
                for (int i = 0; i < collected.Count; i++)
                {
                    var s = collected[i];
                    s.Normal = -s.Normal;
                    collected[i] = s;
                }
            }

            float edgeRadiusSq = (gridStep * 1.85f) * (gridStep * 1.85f);
            for (int i = 0; i < collected.Count; i++)
            {
                var si = collected[i];
                bool nearOpposite = false;
                for (int j = 0; j < collected.Count; j++)
                {
                    if (collected[j].AppearanceClass == si.AppearanceClass) continue;
                    if ((collected[j].Position - si.Position).sqrMagnitude <= edgeRadiusSq)
                    {
                        nearOpposite = true;
                        break;
                    }
                }
                si.IsDetailEdge = nearOpposite;
                collected[i] = si;
            }

            samples = collected.ToArray();
            depthDeltaScratch = new float[samples.Length];
        }

        static List<SurfaceSample> CollectGridSamples(
            List<Vector3> vertList,
            IReadOnlyList<(Mesh mesh, Vector3 offset, byte appearanceClass)> parts,
            float gridStep)
        {
            var uniqueWhite = new HashSet<Vector3Int>();
            var uniqueDark = new HashSet<Vector3Int>();
            var list = new List<SurfaceSample>(2048);

            float darkGridStep = gridStep * 0.68f;

            int vertCursor = 0;
            for (int p = 0; p < parts.Count; p++)
            {
                var (mesh, _, appClass) = parts[p];
                if (!mesh) continue;
                int mVertCount = mesh.vertexCount;
                var mTris = mesh.triangles;
                int baseIdx = vertCursor;
                vertCursor += mVertCount;

                bool isWhite = appClass == 1;
                float partGrid = isWhite ? gridStep : darkGridStep;
                float sampleStep = partGrid * 0.85f;
                var unique = isWhite ? uniqueWhite : uniqueDark;

                for (int t = 0; t + 2 < mTris.Length; t += 3)
                {
                    Vector3 a = vertList[baseIdx + mTris[t]];
                    Vector3 b = vertList[baseIdx + mTris[t + 1]];
                    Vector3 c = vertList[baseIdx + mTris[t + 2]];
                    Vector3 cross = Vector3.Cross(b - a, c - a);
                    float sq = cross.sqrMagnitude;
                    if (sq < 1e-12f) continue;
                    Vector3 n = cross / Mathf.Sqrt(sq);

                    float maxEdge = Mathf.Max(
                        Vector3.Distance(a, b),
                        Mathf.Max(Vector3.Distance(b, c), Vector3.Distance(c, a)));
                    int steps = Mathf.Clamp(Mathf.CeilToInt(maxEdge / sampleStep), 1, 24);

                    for (int iu = 0; iu <= steps; iu++)
                    {
                        float u = (float)iu / steps;
                        for (int iv = 0; iu + iv <= steps; iv++)
                        {
                            float v = (float)iv / steps;
                            Vector3 pos = a + u * (b - a) + v * (c - a);
                            var cell = new Vector3Int(
                                Mathf.RoundToInt(pos.x / partGrid),
                                Mathf.RoundToInt(pos.y / partGrid),
                                Mathf.RoundToInt(pos.z / partGrid));
                            if (unique.Add(cell))
                            {
                                list.Add(new SurfaceSample
                                {
                                    Position = pos,
                                    Normal = n,
                                    AppearanceClass = appClass,
                                    IsDetailEdge = false
                                });
                            }
                        }
                    }
                }
            }

            return list;
        }

        public RgbdTrackResult Refine6DoF(
            Vector3 initPos,
            Quaternion initRot,
            in RgbView left,
            in RgbView right,
            in DepthFrame depth,
            bool initialInit)
        {
            hasActiveShellAxis = false;
            hasActiveShellPlane = false;
            var res = Refine6DoFInternal(
                initPos, initRot, left, right, depth, initialInit,
                disablePrior: false, customPriorWeight: -1f);
            if (depth.IsValid)
            {
                depthRefiner.ComputePredictedRange(depth, res.Position, res.Rotation);
            }
            return res;
        }

        bool pendingAlternative;
        Vector3 pendingPosition;
        Quaternion pendingRotation;

        public RgbdTrackResult Refine6DoFWithDetector(
            Vector3 predPos, Quaternion predRot, bool hasPred,
            Vector3 detectorPos, Quaternion detectorRot, bool hasDetector,
            in RgbView left, in RgbView right, in DepthFrame depth, bool allowShellRecovery = true,
            bool trustDetector = false, int detectorInliers = 0)
        {
            // Once a lost track has no predictor, the detector may seed reacquisition.
            float detectorAngle = hasPred ? Quaternion.Angle(detectorRot, predRot) : 0f;
            float predictedFacing = Vector3.Dot(predRot * Vector3.forward, predPos.normalized);
            float weakView = 1f - Mathf.InverseLerp(.10f, .63f, predictedFacing);
            // High-support detections can still follow a turn when a weak-view predictor falls behind.
            float detectorLimit = 20f + 12f * weakView * Mathf.InverseLerp(390f, 520f, detectorInliers);
            bool softTrack = hasPred && trustDetector && hasDetector && weakView > 0f;
            float detectorConfidence = softTrack
                ? Mathf.Lerp(1f, Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(240f, 460f, detectorInliers)), weakView) *
                  Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(detectorLimit + 10f, detectorLimit - 8f, detectorAngle))
                : 1f;
            float instantaneousConfidence = detectorConfidence;
            if (softTrack)
            {
                detectorConfidence = Mathf.Lerp(detectorConfidenceHistory, instantaneousConfidence,
                    instantaneousConfidence < detectorConfidenceHistory ? .72f : .88f);
                // Preserve a small observation weight during a confidence drop, with bounded innovation.
                // A mismatched proposal cannot pull the anchor toward its unobserved orientation or depth.
                if (instantaneousConfidence < .95f)
                {
                    float angularLimit = Mathf.Lerp(4f, 44f, instantaneousConfidence);
                    detectorRot = Quaternion.RotateTowards(predRot, detectorRot, angularLimit);
                    float positionLimit = Mathf.Lerp(.005f, .04f, instantaneousConfidence);
                    detectorPos = Vector3.MoveTowards(predPos, detectorPos, positionLimit);
                }
            }
            detectorConfidenceHistory = hasDetector && trustDetector ? detectorConfidence : 0f;
            bool rejectedDetector = trustDetector && hasDetector && hasPred &&
                (softTrack ? instantaneousConfidence <= .1f : detectorAngle > detectorLimit);
            if (rejectedDetector && !softTrack)
            {
                trustDetector = false;
                hasDetector = false;
            }
            bool fusedDetector = trustDetector && hasDetector && instantaneousConfidence > .1f;
            patchTracker.Begin();
            rightPatchTracker.Begin();
            bool stereoMotion = trustDetector && right.IsValid && depth.IsValid;
            DepthFrame rightDepth = stereoMotion
                ? new DepthFrame(depth.Width, depth.Height, depth.Fx, depth.Fy, depth.Cx, depth.Cy,
                    right.ViewFromLeft * depth.DepthToRgb, depth.RangeMeters)
                : default;
            if (stereoMotion && softTrack && rightPatchTracker.Ready)
            {
                foreach (var sample in samples)
                    if (sample.IsDetailEdge || sample.AppearanceClass == 2)
                        rightPatchTracker.Consider(sample.Position, sample.Normal);
                rightPatchTracker.Match(right, rightDepth, right.ViewFromLeft * Matrix4x4.TRS(predPos, predRot, Vector3.one));
            }
            if (hasPred && left.IsValid && depth.IsValid && patchTracker.Ready)
            {
                foreach (var sample in samples)
                    if (sample.IsDetailEdge || sample.AppearanceClass == 2)
                        patchTracker.Consider(sample.Position, sample.Normal);
                patchTracker.Match(left, depth, Matrix4x4.TRS(predPos, predRot, Vector3.one));
            }
            Quaternion motionRotation = predRot;
            float motionConfidence = softTrack && patchTracker.Count >= 6
                ? FitPatchMotion(left, right, predPos, predRot, out motionRotation) * weakView : 0f;
            ShellObservationEstimate shell = default;
            bool hasShell = targetProfile.ShellObserver != null &&
                targetProfile.ShellObserver.Measure(left, depth, out shell);
            if (targetProfile.ShellObserver != null &&
                (!hasShell || shell.VisibleLength < targetProfile.ShellSecondViewMinLengthMeters) && right.IsValid &&
                targetProfile.ShellObserver.Measure(right, depth, out var secondShell) &&
                (!hasShell || secondShell.VisibleLength > shell.VisibleLength + .010f))
            {
                hasShell = true;
                shell = secondShell;
            }
            hasActiveShellAxis = hasShell &&
                shell.Samples >= targetProfile.ShellMinAxisSamples &&
                shell.VisibleLength >= targetProfile.ShellMinAxisLengthMeters;
            hasActiveShellPlane = hasShell &&
                shell.Samples >= targetProfile.ShellMinPlaneSamples &&
                shell.VisibleWidth >= targetProfile.ShellMinPlaneWidthMeters &&
                shell.VisibleLength >= targetProfile.ShellMinPlaneLengthMeters &&
                shell.PlaneRms < targetProfile.ShellMaxPlaneRmsMeters;
            activeShell = shell;
            if (hasPred && !softTrack && !fusedDetector && !rejectedDetector &&
                patchTracker.Fit(left, predPos, predRot, out var patchPosition, out var patchRotation))
            {
                predPos = patchPosition;
                predRot = patchRotation;
            }
            if (!softTrack && !fusedDetector && !rejectedDetector && hasPred && hasShell && TryTrackFace(left, right, depth, shell, predPos, predRot, out var trackedFace))
            {
                patchTracker.Remember(left, depth, trackedFace);
                RememberRightPatches(right, rightDepth, trackedFace);
                return trackedFace;
            }
            // With an observed shell or an existing track, keep the local solution intact.
            // Unverified half-turn alternatives belong to the independent recovery path.
            RgbdTrackResult local = hasPred && !hasDetector
                ? Refine6DoFInternal(predPos, predRot, left, right, depth, false, false, -1f)
                : SolveWithDetector(predPos, predRot, hasPred, detectorPos, detectorRot, hasDetector, left, right, depth, trustDetector, detectorConfidence, softTrack, motionRotation, motionConfidence);
            bool localCredible = CheckEvidence(ref local, shell, hasShell, depth.IsValid, hasPred,
                fusedDetector && detectorInliers >= 400) &&
                (!hasPred || fusedDetector || PlausibleDirection(local.Rotation, predRot));
            RgbdTrackResult result = local;
            result.Accepted = localCredible;
            if (allowShellRecovery && !trustDetector && !rejectedDetector && hasShell && (!localCredible ||
                !StrongLocalEvidence(local, shell, hasPred)))
            {
                var recovered = RecoverFromShell(shell, left, right, depth, local, localCredible, predRot, hasPred);
                if (recovered.Accepted) result = recovered;
            }
            result.TrustedDetector = fusedDetector;
            result.RejectedDetector = rejectedDetector;
            result.DetectorConfidence = trustDetector && hasDetector ? detectorConfidence : 0f;
            result.PatchRotation = motionRotation;
            result.PatchMotionConfidence = motionConfidence;
            patchTracker.Remember(left, depth, result);
            RememberRightPatches(right, rightDepth, result);
            return result;
        }

        bool TryTrackFace(in RgbView left, in RgbView right, in DepthFrame depth,
            in ShellObservationEstimate shell, Vector3 position, Quaternion rotation, out RgbdTrackResult result)
        {
            result = default;
            if (targetProfile.FeatureRefiner == null) return false;
            Quaternion predictedRotation = rotation;
            float facing = Vector3.Dot(rotation * Vector3.forward, position.normalized);
            if (facing < .60f || !right.IsValid ||
                !targetProfile.FeatureRefiner.Refine(left, right, 1f, ref position, ref rotation, out int count, out float error, true) ||
                count < 8 || error > 2.75f || !shell.Agrees(position, rotation, targetProfile.NominalLengthMeters) ||
                !PlausibleDirection(rotation, predictedRotation))
                return false;

            bool hasDepthHandMask = BuildStaticDepthHandMask(depth, position, rotation);
            PrepareViewFields(leftFields, left, depth, hasDepthHandMask, position, rotation, 20);
            PrepareViewFields(rightFields, right, depth, hasDepthHandMask, position, rotation, 20);
            float cost = EvaluatePose(position, rotation, position, rotation, 0f, left, right, depth,
                hasDepthHandMask, out var stats);
            result = BuildResult(position, rotation, cost, stats);
            return CheckEvidence(ref result, shell, true, true, true) && result.SilhouetteErrorPx <= 4.5f;
        }

        bool CheckEvidence(ref RgbdTrackResult pose, in ShellObservationEstimate shell,
            bool hasShell, bool hasDepth, bool hasPrior, bool strongDetector = false)
        {
            if (!pose.Accepted || pose.ActiveSamples < 20 || pose.OccludedFraction >= .84f ||
                pose.ObservationCost > 12f || pose.SilhouetteErrorPx > 7f || pose.SignatureError > .66f) return false;
            bool localPatch = hasPrior && pose.PatchInliers >= 6 && pose.PatchSpanPx >= 25f &&
                pose.PatchErrorPx <= 4f;
            pose.ShellSupported = hasShell && shell.Agrees(pose.Position, pose.Rotation, targetProfile.NominalLengthMeters);
            if (hasDepth && (pose.DepthSupportedCount < 6 || pose.DepthMedianMeters > .012f))
                return false;
            float facing = Mathf.Abs(Vector3.Dot(pose.Rotation * Vector3.forward, pose.Position.normalized));
            pose.DetectorGeometrySupported = strongDetector && hasDepth && pose.OccludedFraction < .55f &&
                pose.DepthMedianMeters < .008f && pose.SilhouetteErrorPx < (facing < .57f ? 6f : 2.8f);
            bool requireShellOrDetector = targetProfile.ShellObserver != null;
            if (hasDepth && requireShellOrDetector && !pose.ShellSupported && !pose.DetectorGeometrySupported &&
                !(localPatch && pose.OccludedFraction < .7f))
                return false;
            bool depthShellAnchor = pose.ShellSupported && pose.DepthSupportedCount >= 10 &&
                pose.DepthMedianMeters <= .0075f && pose.SilhouetteErrorPx <= 4.6f;
            return !hasPrior || facing >= .48f || pose.SilhouetteErrorPx <= 3.25f ||
                localPatch || depthShellAnchor || pose.DetectorGeometrySupported;
        }

        static bool StrongLocalEvidence(in RgbdTrackResult pose, in ShellObservationEstimate shell, bool hasPrior)
        {
            if (!hasPrior || pose.OccludedFraction > .55f) return false;
            float alignment = Mathf.Abs(Vector3.Dot(pose.Rotation * Vector3.up, shell.LongAxis));
            if (alignment < .93f) return false;
            if (pose.ObservationCost <= 6.2f && pose.SilhouetteErrorPx <= 3.6f && pose.DepthMedianMeters <= 0.0085f)
                return true;
            if (pose.SilhouetteErrorPx > 3.7f) return false;
            return alignment > .975f && (pose.PatchInliers >= 7 && pose.PatchSpanPx >= 33f ||
                Vector3.Distance(pose.Position, shell.Center) < .012f && pose.SilhouetteErrorPx < 2.4f &&
                pose.SignatureError < .64f);
        }

        static bool PlausibleDirection(Quaternion rotation, Quaternion prior) =>
            Quaternion.Angle(rotation, prior) <= 76f &&
            Vector3.Dot(rotation * Vector3.up, prior * Vector3.up) > .28f;

        static float Rank(float observation, float silhouette, float detail) =>
            observation + .42f * silhouette + .28f * detail;

        RgbdTrackResult RecoverFromShell(in ShellObservationEstimate shell,
            in RgbView left, in RgbView right, in DepthFrame depth, in RgbdTrackResult local, bool localCredible,
            Quaternion previousRotation, bool hasPrior)
        {
            Quaternion basis = Quaternion.LookRotation(shell.Normal, shell.LongAxis);
            int pad = Mathf.CeilToInt(targetProfile.ShellCenterAgreementMeters * left.Fx / shell.Center.z);
            PrepareViewFields(leftFields, left, depth, false, shell.Center, basis, pad);
            if (right.IsValid)
                PrepareViewFields(rightFields, right, depth, false, shell.Center, basis, pad);
            else
                rightFields.Ready = false;
            seedTrials.Clear();
            float missing = Mathf.Clamp((targetProfile.NominalLengthMeters - 0.010f - shell.VisibleLength) * .44f, 0f, .028f);
            int centerSteps = missing > .009f ? 1 : 0;
            for (int offset = -centerSteps; offset <= centerSteps; offset++)
            {
                Vector3 center = shell.Center + shell.LongAxis * (missing * offset);
                for (int angle = 0; angle < 360; angle += 30)
                {
                    Quaternion rotation = Quaternion.AngleAxis(angle, shell.LongAxis) * basis;
                    for (int end = 0; end < 2; end++)
                    {
                        Quaternion candidate = end == 0 ? rotation : rotation * Quaternion.AngleAxis(180f, Vector3.forward);
                        if (hasPrior && !PlausibleDirection(candidate, previousRotation)) continue;
                        EvaluatePose(center, candidate, center, candidate, 0f, left, default, depth, false, out var stats, sampleStride: 2);
                        if (stats.ActiveSamples >= 8 && stats.OccludedFraction < .83f && stats.DepthSupportedCount >= 3)
                            seedTrials.Add((center, candidate, Rank(stats.ObservationCost, stats.SilhouetteErrorPx, stats.DetailErrorPx)));
                    }
                }
            }
            if (hasPrior)
            {
                for (int k = -2; k <= 2; k++)
                {
                    if (k == 0) continue;
                    Quaternion candidate = (Quaternion.AngleAxis(18f * k, shell.LongAxis) * previousRotation).normalized;
                    if (!PlausibleDirection(candidate, previousRotation)) continue;
                    EvaluatePose(shell.Center, candidate, shell.Center, candidate, 0f, left, default, depth, false, out var stats, sampleStride: 2);
                    if (stats.ActiveSamples >= 8 && stats.OccludedFraction < .83f && stats.DepthSupportedCount >= 3)
                        seedTrials.Add((shell.Center, candidate, Rank(stats.ObservationCost, stats.SilhouetteErrorPx, stats.DetailErrorPx)));
                }
            }
            seedTrials.Sort((a, b) => a.cost.CompareTo(b.cost));
            float bestCost = localCredible ? Rank(local.ObservationCost, local.SilhouetteErrorPx, local.DetailErrorPx) - .35f
                : float.PositiveInfinity;
            RgbdTrackResult best = default;
            int refinements = 0;
            Quaternion first = seedTrials.Count > 0 ? seedTrials[0].rotation : Quaternion.identity;
            foreach (var trial in seedTrials)
            {
                if (refinements > 0 && Quaternion.Angle(first, trial.rotation) < 24f) continue;
                var fit = Refine6DoFInternal(trial.position, trial.rotation, left, right, depth,
                    initialInit: !hasPrior, disablePrior: true, customPriorWeight: 0f, reuseFields: true);
                if (CheckEvidence(ref fit, shell, true, true, false) && fit.SilhouetteErrorPx <= 5.8f &&
                    (!hasPrior || PlausibleDirection(fit.Rotation, previousRotation)) &&
                    (hasPrior && Quaternion.Angle(fit.Rotation, previousRotation) < 39f ||
                     VerifyRecoveredDirection(ref fit, shell, left, right, depth)))
                {
                    float cost = Rank(fit.ObservationCost, fit.SilhouetteErrorPx, fit.DetailErrorPx);
                    if (cost < bestCost)
                    {
                        bestCost = cost;
                        best = fit;
                    }
                }
                if (++refinements == 2 || (best.Accepted && best.ObservationCost < 4.5f && best.SilhouetteErrorPx < 2.2f)) break;
            }
            if (best.Accepted)
            {
                best.Reacquired = !localCredible || Quaternion.Angle(best.Rotation, local.Rotation) > 27f ||
                    Vector3.Distance(best.Position, local.Position) > .024f;
            }
            return best;
        }

        bool VerifyRecoveredDirection(ref RgbdTrackResult fit, in ShellObservationEstimate shell,
            in RgbView left, in RgbView right, in DepthFrame depth)
        {
            float facing = Vector3.Dot(fit.Rotation * Vector3.forward, fit.Position.normalized);
            if (Mathf.Abs(facing) < .54f) return false;
            Vector3 position = fit.Position;
            Quaternion rotation = fit.Rotation;
            bool frontLandmarks = facing > 0f && targetProfile.FeatureRefiner != null &&
                targetProfile.FeatureRefiner.Refine(left, right, 1f, ref position, ref rotation, out int count, out float error) &&
                count >= 7 && error < 3.2f && shell.Agrees(position, rotation, targetProfile.NominalLengthMeters);
            if (!frontLandmarks && fit.SignatureError > (facing > 0f ? .32f : .28f)) return false;
            fit.DirectionMargin = MeasureDirectionMargin(position, rotation, left, right, depth);
            if (fit.DirectionMargin < .30f && !frontLandmarks) return false;
            if (frontLandmarks)
            {
                fit.Position = position;
                fit.Rotation = rotation;
            }
            return true;
        }

        float MeasureDirectionMargin(Vector3 position, Quaternion rotation,
            in RgbView left, in RgbView right, in DepthFrame depth)
        {
            EvaluatePose(position, rotation, position, rotation, 0f, left, right, depth, false, out var measured);
            float own = Rank(measured.ObservationCost, measured.SilhouetteErrorPx, measured.DetailErrorPx);
            float other = float.PositiveInfinity;
            for (int i = 0; i < 3; i++)
            {
                Vector3 axis = i == 0 ? Vector3.right : i == 1 ? Vector3.up : Vector3.forward;
                Quaternion opposite = rotation * Quaternion.AngleAxis(180f, axis);
                EvaluatePose(position, opposite, position, opposite, 0f, left, right, depth, false, out var trial);
                if (trial.ActiveSamples >= 20)
                    other = Mathf.Min(other, Rank(trial.ObservationCost, trial.SilhouetteErrorPx, trial.DetailErrorPx));
            }
            return Mathf.Clamp(other - own, -20f, 20f);
        }

        RgbdTrackResult SolveWithDetector(
            Vector3 predPos,
            Quaternion predRot,
            bool hasPred,
            Vector3 detectorPos,
            Quaternion detectorRot,
            bool hasDetector,
            in RgbView left,
            in RgbView right,
            in DepthFrame depth,
            bool trustDetector = false, float detectorConfidence = 1f, bool softTrack = false,
            Quaternion motionRotation = default, float motionConfidence = 0f)
        {
            if (samples.Length == 0 || !left.IsValid)
            {
                return default;
            }

            if (trustDetector && hasDetector)
            {
                var depthSeed = depth.IsValid ? depthRefiner.Refine(depth, detectorPos, detectorRot,
                    fullDepthZCorrection: true) : default;
                Vector3 seed = depthSeed.Accepted ? depthSeed.Position : detectorPos;
                if (!depthSeed.Accepted && hasPred && detectorPos.z > .05f)
                    seed = detectorPos * (predPos.z / detectorPos.z);
                // The blended rotation is also the linearization point for the polish prior.
                float detectorWeight = .68f * detectorConfidence;
                Vector3 fusedPos = hasPred ? Vector3.Lerp(predPos, seed, .75f * Mathf.Sqrt(detectorConfidence)) : seed;
                Quaternion fusedRot = hasPred ? Quaternion.Slerp(predRot, detectorRot, detectorWeight) : detectorRot;
                float facing = Vector3.Dot(fusedRot * Vector3.forward, fusedPos.normalized);
                float rear = Mathf.InverseLerp(-.20f, -.75f, facing);
                float weak = 1f - Mathf.InverseLerp(.12f, .65f, facing);
                float priorWeight = Mathf.Lerp(1.4f, 3.2f, Mathf.InverseLerp(-.54f, -.77f, facing));
                Vector3 axialPrior = softTrack
                    ? new Vector3(.13f * weak, weak * Mathf.Lerp(.66f, .21f, rear), weak * Mathf.Lerp(.27f, .78f, rear))
                    : Vector3.zero;
                // The polish step already uses patch gradients. Score the same correspondences
                // when comparing trial poses so a consistent subpixel step can survive ranking.
                float patchWeight = .32f * (1f - Mathf.InverseLerp(.10f, .60f, facing)) *
                    Mathf.InverseLerp(4f, 12f, patchTracker.Count);
                pendingAlternative = false;
                return Refine6DoFInternal(
                    fusedPos, fusedRot, left, right, depth,
                    initialInit: false, disablePrior: false, customPriorWeight: priorWeight,
                    maxRotAngleOverride: Mathf.Lerp(13f, 6.5f, detectorConfidence),
                    rotationAnchors: new RotationAnchors(
                        hasPred ? (motionConfidence > 0f ? Quaternion.Slerp(predRot, motionRotation, .65f * motionConfidence) : predRot) : detectorRot,
                        detectorRot, detectorWeight, patchWeight, axialPrior));
            }

            if (!hasPred && !pendingAlternative)
            {
                return hasDetector ? Refine6DoF(detectorPos, detectorRot, left, right, depth, initialInit: true) : default;
            }

            var local = hasPred ? Refine6DoFInternal(
                predPos, predRot, left, right, depth,
                initialInit: false, disablePrior: false, customPriorWeight: -1f) : default;

            // A good local solution owns the track. Evaluate an alternative only when
            // vision disagrees, and compare sensor evidence without each seed's prior.
            if (local.Accepted && local.ObservationCost < 1.25f)
            {
                pendingAlternative = false;
                return local;
            }

            RgbdTrackResult alternative = default;
            bool heavilyOccluded = local.Accepted && local.OccludedFraction >= .65f;
            if (hasDetector && (!heavilyOccluded || Quaternion.Angle(detectorRot, predRot) < 30f))
            {
                var depthSeed = depth.IsValid ? depthRefiner.Refine(depth, detectorPos, detectorRot,
                    fullDepthZCorrection: true) : default;
                Vector3 seed = depthSeed.Accepted ? depthSeed.Position : detectorPos;
                if (!depthSeed.Accepted && hasPred && detectorPos.z > .05f)
                    seed = detectorPos * (predPos.z / detectorPos.z);
                alternative = Refine6DoFInternal(
                    seed, detectorRot, left, right, depth, initialInit: !hasPred,
                    disablePrior: !heavilyOccluded, customPriorWeight: .38f);
            }
            else if (local.Accepted && local.OccludedFraction < .3f && local.ObservationCost > 3.2f)
            {
                alternative = Refine6DoFInternal(
                    local.Position, local.Rotation * Quaternion.AngleAxis(180f, Vector3.up), left, right, depth,
                    initialInit: false, disablePrior: true, customPriorWeight: 0f);
            }

            if (alternative.Accepted)
            {
                float angle = local.Accepted ? Quaternion.Angle(alternative.Rotation, local.Rotation) : 0f;
                float distance = local.Accepted ? Vector3.Distance(alternative.Position, local.Position) : 0f;
                bool nearby = local.Accepted && angle < 14f && distance < .022f;
                bool better = !local.Accepted ||
                    alternative.ObservationCost + (nearby ? -.10f : .12f + .012f * angle + 3f * distance)
                        < local.ObservationCost;
                if (better && alternative.ActiveSamples >= 20 &&
                    (!depth.IsValid || alternative.DepthSupportedCount >= (nearby ? 4 : 6)) &&
                    alternative.OccludedFraction < (nearby ? .86f : .68f))
                {
                    if (nearby)
                    {
                        pendingAlternative = false;
                        return alternative;
                    }

                    if (pendingAlternative && Vector3.Distance(alternative.Position, pendingPosition) < .035f &&
                        Quaternion.Angle(alternative.Rotation, pendingRotation) < 20f)
                    {
                        pendingAlternative = false;
                        alternative.Reacquired = true;
                        return alternative;
                    }

                    pendingAlternative = true;
                    pendingPosition = alternative.Position;
                    pendingRotation = alternative.Rotation;
                    return angle > 35f ? default : local;
                }
            }

            pendingAlternative = false;
            return local;
        }
        readonly struct RotationAnchors
        {
            public readonly Quaternion Previous;
            public readonly Quaternion Detector;
            public readonly float DetectorWeight;
            public readonly float PatchWeight;
            public readonly Vector3 AxialPrior;
            public bool Active => DetectorWeight > 0f || AxialPrior.sqrMagnitude > 0f;

            public RotationAnchors(Quaternion previous, Quaternion detector, float detectorWeight, float patchWeight, Vector3 axialPrior)
            {
                Previous = previous;
                Detector = detector;
                DetectorWeight = detectorWeight;
                PatchWeight = patchWeight;
                AxialPrior = axialPrior;
            }

            public float SquaredAngle(Quaternion rotation)
            {
                float temporalAngle = Quaternion.Angle(rotation, Previous);
                float detectorAngle = Quaternion.Angle(rotation, Detector);
                Vector3 localError = Quaternion.Inverse(Previous) * RotationError(rotation, Previous) * Mathf.Rad2Deg;
                return Mathf.Lerp(temporalAngle * temporalAngle, detectorAngle * detectorAngle, DetectorWeight) +
                    Vector3.Dot(AxialPrior, Vector3.Scale(localError, localError));
            }
        }

        RgbdTrackResult Refine6DoFInternal(
            Vector3 initPos,
            Quaternion initRot,
            in RgbView left,
            in RgbView right,
            in DepthFrame depth,
            bool initialInit,
            bool disablePrior,
            float customPriorWeight,
            bool reuseFields = false,
            float maxRotAngleOverride = -1f,
            RotationAnchors rotationAnchors = default)
        {
            if (samples.Length == 0 || !left.IsValid)
            {
                return default;
            }

            Vector3 bestPos = initPos;
            Quaternion bestRot = initRot.normalized;

            if ((initialInit || disablePrior) && depth.IsValid)
            {
                var zFit = depthRefiner.Refine(depth, bestPos, bestRot, fullDepthZCorrection: true);
                if (zFit.Accepted)
                {
                    bestPos = zFit.Position;
                    bestRot = zFit.Rotation;
                }
            }

            bool hasDepthHandMask = !reuseFields && BuildStaticDepthHandMask(depth, bestPos, bestRot);
            if (!reuseFields)
            {
                PrepareViewFields(leftFields, left, depth, hasDepthHandMask, bestPos, bestRot, padPx: initialInit ? 48 : 28);
                if (right.IsValid)
                    PrepareViewFields(rightFields, right, depth, hasDepthHandMask, bestPos, bestRot, padPx: initialInit ? 48 : 28);
                else
                    rightFields.Ready = false;
            }

            Vector3 priorPos = bestPos;
            Quaternion priorRot = bestRot;

            EvaluatePose(bestPos, bestRot, priorPos, priorRot, 0f, left, right, depth, hasDepthHandMask, out var initStats, rotationAnchors: rotationAnchors);
            float initFaceDot = Vector3.Dot(bestRot * Vector3.forward, bestPos.normalized);
            float priorWeight = 0f;
            if (!initialInit && !disablePrior)
            {
                if (customPriorWeight >= 0f)
                {
                    priorWeight = customPriorWeight;
                }
                else
                {
                    float occ = initStats.OccludedFraction;
                    priorWeight = 0.035f + 2.0f * occ * occ;
                }
            }

            // At the seed the positional prior is zero. Reuse the sensor evaluation.
            var bestStats = initStats;
            float bestCost = rotationAnchors.Active
                ? initStats.ObservationCost + priorWeight * rotationAnchors.SquaredAngle(bestRot) / 36f +
                    rotationAnchors.PatchWeight * initStats.PatchErrorPx
                : EvaluatePose(bestPos, bestRot, priorPos, priorRot, priorWeight, left, right, depth,
                    hasDepthHandMask, out bestStats);

            bool heavyOcc = !initialInit && !disablePrior && initStats.OccludedFraction >= 0.35f;
            float[] posSteps = initialInit
                ? new[] { 0.012f, 0.0045f, 0.0016f }
                : (heavyOcc
                    ? new[] { 0.004f, 0.0016f, 0.0007f }
                    : new[] { 0.006f, 0.0022f, 0.0008f });
            float[] rotSteps = initialInit
                ? new[] { 12f, 4.5f, 1.5f }
                : (heavyOcc
                    ? new[] { 3.5f, 1.4f, 0.5f }
                    : new[] { 6f, 2.2f, 0.8f });

            for (int k = 0; k < 6; k++) axisPreferredSign[k] = 1;
            float maxRotAngle = maxRotAngleOverride > 0f
                ? maxRotAngleOverride
                : (initialInit ? (disablePrior ? 28f : 18f) : (heavyOcc ? 14f : (initFaceDot < 0.50f ? 15f : 22f)));

            for (int level = 0; level < posSteps.Length; level++)
            {
                float dp = posSteps[level];
                float dr = rotSteps[level];
                int stride = level == 0 ? 2 : 1;

                for (int pass = 0; pass < 2; pass++)
                {
                    bool improved = false;

                    for (int axis = 0; axis < 3; axis++)
                    {
                        Vector3 dir = axis == 0 ? Vector3.right : (axis == 1 ? Vector3.up : Vector3.forward);
                        int pref = axisPreferredSign[axis];
                        for (int sIdx = 0; sIdx < 2; sIdx++)
                        {
                            int sign = sIdx == 0 ? pref : -pref;
                            Vector3 candPos = bestPos + dir * (sign * dp);
                            float cost = EvaluatePose(candPos, bestRot, priorPos, priorRot, priorWeight, left, right, depth, hasDepthHandMask, out var stats, stride, rotationAnchors);
                            if (cost < bestCost)
                            {
                                bestCost = cost;
                                bestPos = candPos;
                                bestStats = stats;
                                axisPreferredSign[axis] = sign;
                                improved = true;
                                break;
                            }
                        }
                    }

                    for (int axis = 0; axis < 3; axis++)
                    {
                        Vector3 localAxis = axis == 0 ? Vector3.right : (axis == 1 ? Vector3.up : Vector3.forward);
                        int pref = axisPreferredSign[3 + axis];
                        for (int sIdx = 0; sIdx < 2; sIdx++)
                        {
                            int sign = sIdx == 0 ? pref : -pref;
                            Quaternion candRot = (bestRot * Quaternion.AngleAxis(sign * dr, localAxis)).normalized;
                            if (Quaternion.Angle(priorRot, candRot) > maxRotAngle) continue;
                            float cost = EvaluatePose(bestPos, candRot, priorPos, priorRot, priorWeight, left, right, depth, hasDepthHandMask, out var stats, stride, rotationAnchors);
                            if (cost < bestCost)
                            {
                                bestCost = cost;
                                bestRot = candRot;
                                bestStats = stats;
                                axisPreferredSign[3 + axis] = sign;
                                improved = true;
                                break;
                            }
                        }
                    }

                    if (!improved) break;
                }
            }

            if (bestStats.ActiveSamples >= 12)
            {
                PolishContinuous6DoF(
                    ref bestPos, ref bestRot, priorPos, priorRot, priorWeight,
                    maxRotAngle, left, right, depth, hasDepthHandMask, ref bestCost, ref bestStats, rotationAnchors);
            }

            if (rotationAnchors.Active)
                bestStats.PatchErrorPx = patchTracker.Evaluate(left, Matrix4x4.TRS(bestPos, bestRot, Vector3.one),
                    out bestStats.PatchInliers, out bestStats.PatchSpanPx);
            return BuildResult(bestPos, bestRot, bestCost, bestStats);
        }

        void RememberRightPatches(in RgbView right, in DepthFrame depth, RgbdTrackResult result)
        {
            if (result.Accepted && right.IsValid && depth.IsValid)
            {
                var rig = right.ViewFromLeft * Matrix4x4.TRS(result.Position, result.Rotation, Vector3.one);
                result.Position = rig.GetColumn(3);
                result.Rotation = Quaternion.LookRotation(rig.GetColumn(2), rig.GetColumn(1));
            }
            rightPatchTracker.Remember(right, depth, result);
        }

        float FitPatchMotion(in RgbView view, in RgbView right, Vector3 origin, Quaternion anchor, out Quaternion rotation)
        {
            patchTracker.CopyMatches(patchMatchScratch);
            rightPatchTracker.CopyMatches(rightPatchMatchScratch);
            Matrix4x4 rightFromLeft = right.IsValid ? right.ViewFromLeft : Matrix4x4.identity;
            Matrix4x4 leftFromRight = rightFromLeft.inverse;
            Vector3 position = origin;
            rotation = anchor;
            for (int iteration = 0; iteration < 5; iteration++)
            {
                Array.Clear(gnH, 0, gnH.Length);
                Array.Clear(gnB, 0, gnB.Length);
                AccumulatePatchMotion(view, patchMatchScratch, position, rotation,
                    Matrix4x4.identity, Matrix4x4.identity, 1f);
                AccumulatePatchMotion(right, rightPatchMatchScratch, position, rotation,
                    rightFromLeft, leftFromRight, .7f);
                Vector3 positionError = position - origin;
                for (int i = 0; i < 3; i++)
                {
                    gnH[i, i] += 44000f;
                    gnB[i] -= 44000f * positionError[i];
                    Vector3 axis = i == 0 ? Vector3.right : i == 1 ? Vector3.up : Vector3.forward;
                    AddAngularPrior(axis, RotationError(rotation, anchor), 110f);
                }
                if (!Solve6x6(gnH, gnB, gnDelta)) break;
                position += Vector3.ClampMagnitude(new Vector3(gnDelta[0], gnDelta[1], gnDelta[2]), .004f);
                Vector3 turn = new Vector3(gnDelta[3], gnDelta[4], gnDelta[5]);
                float angle = Mathf.Min(turn.magnitude * Mathf.Rad2Deg, 5f);
                if (angle > .01f) rotation = Quaternion.AngleAxis(angle, turn.normalized) * rotation;
            }
            float residual = patchTracker.Evaluate(view, Matrix4x4.TRS(position, rotation, Vector3.one),
                out int count, out float span);
            return Mathf.InverseLerp(6f, 17f, count) * Mathf.InverseLerp(36f, 110f, span) *
                Mathf.InverseLerp(6.8f, 2.4f, residual) *
                Mathf.InverseLerp(19f, 6f, Quaternion.Angle(anchor, rotation));
        }

        void AccumulatePatchMotion(in RgbView view, List<(Vector3 model, Vector2 pixel)> matches,
            Vector3 position, Quaternion rotation, in Matrix4x4 viewFromLeft, in Matrix4x4 leftFromView, float viewWeight)
        {
            foreach (var (model, pixel) in matches)
            {
                Vector3 point = rotation * model;
                Vector3 p = viewFromLeft.MultiplyPoint3x4(point + position);
                if (p.z < .08f) continue;
                float invZ = 1f / p.z;
                float ru = p.x * view.Fx * invZ + view.Cx - pixel.x;
                float rv = p.y * view.Fy * invZ + view.Cy - pixel.y;
                float weight = viewWeight / (1f + (ru * ru + rv * rv) / 12.25f);
                Vector3 gu = new Vector3(view.Fx * invZ, 0f, -view.Fx * p.x * invZ * invZ);
                Vector3 gv = new Vector3(0f, view.Fy * invZ, -view.Fy * p.y * invZ * invZ);
                AccumulateScalarEq(leftFromView.MultiplyVector(gu), point, ru, weight);
                AccumulateScalarEq(leftFromView.MultiplyVector(gv), point, rv, weight);
            }
        }

        static Vector3 RotationError(Quaternion rotation, Quaternion anchor)
        {
            (rotation * Quaternion.Inverse(anchor)).normalized.ToAngleAxis(out float degrees, out Vector3 axis);
            if (degrees > 180f) degrees -= 360f;
            return axis * (degrees * Mathf.Deg2Rad);
        }

        void AddAngularPrior(Vector3 axis, Vector3 error, float weight)
        {
            float projectedError = Vector3.Dot(error, axis);
            for (int i = 0; i < 3; i++)
            {
                gnB[3 + i] -= weight * axis[i] * projectedError;
                for (int j = 0; j < 3; j++)
                    gnH[3 + i, 3 + j] += weight * axis[i] * axis[j];
            }
        }

        void PolishContinuous6DoF(
            ref Vector3 pos,
            ref Quaternion rot,
            Vector3 priorPos,
            Quaternion priorRot,
            float priorWeight,
            float maxRotAngle,
            in RgbView left,
            in RgbView right,
            in DepthFrame depth,
            bool hasDepthHandMask,
            ref float bestCost,
            ref EvalStats bestStats,
            RotationAnchors rotationAnchors)
        {
            Vector3 startPos = pos;
            Quaternion startRot = rot;
            Vector3 candPos = pos;
            Quaternion candRot = rot;

            bool hasPatches = patchTracker.Count >= 4;
            if (hasPatches)
            {
                patchTracker.CopyMatches(patchMatchScratch);
            }

            Matrix4x4 depthFromLeft = depth.IsValid ? depth.DepthToRgb.inverse : Matrix4x4.identity;
            Matrix4x4 leftFromDepth = depth.IsValid ? depth.DepthToRgb : Matrix4x4.identity;
            Matrix4x4 rightFromLeft = right.IsValid ? right.ViewFromLeft : Matrix4x4.identity;
            Matrix4x4 leftFromRight = right.IsValid ? right.ViewFromLeft.inverse : Matrix4x4.identity;

            const float lambda = 1e-3f;
            const float invDepthVar = 1f / (0.0025f * 0.0025f);

            for (int iter = 0; iter < 4; iter++)
            {
                for (int r = 0; r < 6; r++)
                {
                    gnB[r] = 0f;
                    for (int c = 0; c < 6; c++) gnH[r, c] = 0f;
                }

                Matrix4x4 leftRig = Matrix4x4.TRS(candPos, candRot, Vector3.one);
                int eqCount = 0;

                // 1) Depth surface residuals (Z-buffered interior samples)
                if (depth.IsValid)
                {
                    int dW = depth.Width;
                    int dH = depth.Height;
                    int dPixels = dW * dH;
                    if (depthMinRange.Length != dPixels)
                    {
                        depthMinRange = new float[dPixels];
                        Array.Fill(depthMinRange, float.PositiveInfinity);
                        depthBestSample = new int[dPixels];
                        depthTouched = new int[dPixels];
                    }

                    Matrix4x4 depthRig = depthFromLeft * leftRig;
                    int touchedCount = 0;
                    for (int i = 0; i < samples.Length; i++)
                    {
                        ref readonly var s = ref samples[i];
                        Vector3 pd = depthRig.MultiplyPoint3x4(s.Position);
                        if (pd.z <= 0.08f) continue;

                        Vector3 nd = depthRig.MultiplyVector(s.Normal);
                        float ndotp = Vector3.Dot(nd, pd);
                        if (ndotp >= 0f || ndotp * ndotp <= 0.1024f * pd.sqrMagnitude) continue;

                        float fu = pd.x * depth.Fx / pd.z + depth.Cx;
                        int du = Mathf.RoundToInt(fu);
                        if ((uint)du >= (uint)dW) continue;

                        float fv = pd.y * depth.Fy / pd.z + depth.Cy;
                        int dv = Mathf.RoundToInt(fv);
                        if ((uint)dv >= (uint)dH) continue;

                        if (Mathf.Abs(fu - du) > 0.42f || Mathf.Abs(fv - dv) > 0.42f) continue;

                        float predRange = pd.magnitude;
                        int dIdx = dv * dW + du;
                        if (float.IsInfinity(depthMinRange[dIdx]))
                        {
                            depthTouched[touchedCount++] = dIdx;
                            depthMinRange[dIdx] = predRange;
                            depthBestSample[dIdx] = i;
                        }
                        else if (predRange < depthMinRange[dIdx])
                        {
                            depthMinRange[dIdx] = predRange;
                            depthBestSample[dIdx] = i;
                        }
                    }

                    for (int k = 0; k < touchedCount; k++)
                    {
                        int dIdx = depthTouched[k];
                        float predRange = depthMinRange[dIdx];
                        depthMinRange[dIdx] = float.PositiveInfinity;

                        if (hasDepthHandMask && depthHandMask[dIdx]) continue;
                        float meas = depth.RangeMeters[dIdx];
                        if (float.IsNaN(meas) || meas <= 0.08f || meas >= 1.5f) continue;

                        float err = predRange - meas;
                        if (Mathf.Abs(err) > 0.012f) continue;

                        Vector3 q = candRot * samples[depthBestSample[dIdx]].Position;
                        Vector3 pCam = candPos + q;
                        Vector3 pd = depthFromLeft.MultiplyPoint3x4(pCam);
                        if (pd.magnitude <= 0.05f) continue;

                        Vector3 gLeft = leftFromDepth.MultiplyVector(pd.normalized);
                        float absE = Mathf.Abs(err);
                        float w = invDepthVar * (absE > 0.005f ? 0.005f / absE : 1f);
                        AccumulateScalarEq(gLeft, q, err, w);
                        eqCount++;
                    }
                }

                // 2) VisiblePatchTracker 2D correspondences
                if (hasPatches && patchMatchScratch.Count >= 4)
                {
                    for (int i = 0; i < patchMatchScratch.Count; i++)
                    {
                        var (model, targetPx) = patchMatchScratch[i];
                        Vector3 q = candRot * model;
                        Vector3 pCam = candPos + q;
                        if (pCam.z <= 0.08f) continue;

                        float invZ = 1f / pCam.z;
                        float ru = (pCam.x * left.Fx * invZ + left.Cx) - targetPx.x;
                        float rv = (pCam.y * left.Fy * invZ + left.Cy) - targetPx.y;
                        float err = Mathf.Sqrt(ru * ru + rv * rv);
                        if (err > 12f) continue;

                        float w = (err > 3f ? 3f / err : 1f) * 0.35f;
                        Vector3 gu = new Vector3(left.Fx * invZ, 0f, -left.Fx * pCam.x * invZ * invZ);
                        Vector3 gv = new Vector3(0f, left.Fy * invZ, -left.Fy * pCam.y * invZ * invZ);
                        AccumulateScalarEq(gu, q, ru, w);
                        AccumulateScalarEq(gv, q, rv, w);
                        eqCount += 2;
                    }
                }

                // 3) Left + Right rim & internal-detail Chamfer gradients
                AccumulateChamfer(leftFields, left, candPos, candRot, Matrix4x4.identity, Matrix4x4.identity, 0.28f, ref eqCount);
                if (right.IsValid && rightFields.Ready)
                {
                    AccumulateChamfer(rightFields, right, candPos, candRot, rightFromLeft, leftFromRight, 0.20f, ref eqCount);
                }

                if (eqCount < 8) break;

                // 4) Temporal prior regularization (with extra long-axis roll damping on side/rear views)
                if (priorWeight > 0f)
                {
                    Vector3 dp = candPos - priorPos;
                    float wPos = priorWeight * 1500f;
                    gnH[0, 0] += wPos; gnB[0] -= wPos * dp.x;
                    gnH[1, 1] += wPos; gnB[1] -= wPos * dp.y;
                    gnH[2, 2] += wPos; gnB[2] -= wPos * dp.z;

                    if (rotationAnchors.AxialPrior.sqrMagnitude > 0f)
                    {
                        float weight = priorWeight * 60f;
                        Vector3 temporalError = RotationError(candRot, rotationAnchors.Previous);
                        Vector3 detectorError = RotationError(candRot, rotationAnchors.Detector);
                        Vector3 meanError = Vector3.Lerp(temporalError, detectorError, rotationAnchors.DetectorWeight);
                        for (int i = 0; i < 3; i++)
                        {
                            gnH[3 + i, 3 + i] += weight;
                            gnB[3 + i] -= weight * meanError[i];
                            Vector3 direction = i == 0 ? Vector3.right : i == 1 ? Vector3.up : Vector3.forward;
                            AddAngularPrior(rotationAnchors.Previous * direction, temporalError,
                                weight * rotationAnchors.AxialPrior[i]);
                        }
                    }
                    else
                    {
                        Quaternion dq = (candRot * Quaternion.Inverse(priorRot)).normalized;
                        dq.ToAngleAxis(out float angDeg, out Vector3 ax);
                        if (angDeg > 180f) angDeg -= 360f;
                        if (Mathf.Abs(angDeg) > 0.02f)
                        {
                            Vector3 rotErr = ax * (angDeg * Mathf.Deg2Rad);
                            float wRot = priorWeight * 12f;
                            gnH[3, 3] += wRot; gnB[3] -= wRot * rotErr.x;
                            gnH[4, 4] += wRot; gnB[4] -= wRot * rotErr.y;
                            gnH[5, 5] += wRot; gnB[5] -= wRot * rotErr.z;

                            float candFaceDot = Vector3.Dot(candRot * Vector3.forward, candPos.normalized);
                            if (Mathf.Abs(candFaceDot) < 0.55f || candFaceDot < -0.50f)
                            {
                                Vector3 up = (priorRot * Vector3.up).normalized;
                                float along = Vector3.Dot(rotErr, up);
                                float wLong = Mathf.Max(wRot * 3.2f, 2.2f);
                                gnB[3] -= wLong * along * up.x;
                                gnB[4] -= wLong * along * up.y;
                                gnB[5] -= wLong * along * up.z;
                                gnH[3, 3] += wLong * up.x * up.x; gnH[3, 4] += wLong * up.x * up.y; gnH[3, 5] += wLong * up.x * up.z;
                                gnH[4, 4] += wLong * up.y * up.y; gnH[4, 5] += wLong * up.y * up.z;
                                gnH[5, 5] += wLong * up.z * up.z;
                            }
                        }
                    }
                }

                // Add Marquardt damping
                for (int i = 0; i < 6; i++)
                {
                    gnH[i, i] += gnH[i, i] * 0.02f + (i < 3 ? lambda * 100f : lambda);
                }

                if (!Solve6x6(gnH, gnB, gnDelta)) break;

                Vector3 stepPos = new Vector3(gnDelta[0], gnDelta[1], gnDelta[2]);
                Vector3 stepRot = new Vector3(gnDelta[3], gnDelta[4], gnDelta[5]);
                float stepRad = stepRot.magnitude;
                if (stepPos.magnitude > 0.005f || stepRad > 0.10f)
                {
                    float scale = Mathf.Min(
                        stepPos.magnitude > 0.005f ? 0.005f / stepPos.magnitude : 1f,
                        stepRad > 0.10f ? 0.10f / stepRad : 1f);
                    stepPos *= scale;
                    stepRot *= scale;
                    stepRad *= scale;
                }

                Vector3 nextPos = candPos + stepPos;
                Quaternion nextRot = stepRad > 1e-6f
                    ? (Quaternion.AngleAxis(stepRad * Mathf.Rad2Deg, stepRot / stepRad) * candRot).normalized
                    : candRot;

                if (Vector3.Distance(nextPos, startPos) > 0.010f ||
                    Quaternion.Angle(nextRot, startRot) > 8f ||
                    Quaternion.Angle(priorRot, nextRot) > maxRotAngle)
                {
                    break;
                }

                candPos = nextPos;
                candRot = nextRot;
                if (stepPos.magnitude < 0.00015f && stepRad < 0.002f) break;
            }

            if (Vector3.Distance(candPos, startPos) < 0.0001f && Quaternion.Angle(candRot, startRot) < 0.05f)
            {
                return;
            }

            float candCost = EvaluatePose(candPos, candRot, priorPos, priorRot, priorWeight, left, right, depth, hasDepthHandMask, out var candStats, sampleStride: 1, rotationAnchors: rotationAnchors);
            if (candCost < bestCost ||
                (candCost <= bestCost + 0.03f &&
                 (candStats.DepthMedianMeters < bestStats.DepthMedianMeters || candStats.SilhouetteErrorPx < bestStats.SilhouetteErrorPx)))
            {
                bestCost = candCost;
                pos = candPos;
                rot = candRot;
                bestStats = candStats;
            }
        }

        void AccumulateScalarEq(Vector3 gLeft, Vector3 q, float residual, float weight)
        {
            Vector3 qxg = Vector3.Cross(q, gLeft);
            float j0 = gLeft.x, j1 = gLeft.y, j2 = gLeft.z;
            float j3 = qxg.x, j4 = qxg.y, j5 = qxg.z;

            gnB[0] -= weight * j0 * residual;
            gnB[1] -= weight * j1 * residual;
            gnB[2] -= weight * j2 * residual;
            gnB[3] -= weight * j3 * residual;
            gnB[4] -= weight * j4 * residual;
            gnB[5] -= weight * j5 * residual;

            gnH[0, 0] += weight * j0 * j0; gnH[0, 1] += weight * j0 * j1; gnH[0, 2] += weight * j0 * j2;
            gnH[0, 3] += weight * j0 * j3; gnH[0, 4] += weight * j0 * j4; gnH[0, 5] += weight * j0 * j5;

            gnH[1, 1] += weight * j1 * j1; gnH[1, 2] += weight * j1 * j2;
            gnH[1, 3] += weight * j1 * j3; gnH[1, 4] += weight * j1 * j4; gnH[1, 5] += weight * j1 * j5;

            gnH[2, 2] += weight * j2 * j2;
            gnH[2, 3] += weight * j2 * j3; gnH[2, 4] += weight * j2 * j4; gnH[2, 5] += weight * j2 * j5;

            gnH[3, 3] += weight * j3 * j3; gnH[3, 4] += weight * j3 * j4; gnH[3, 5] += weight * j3 * j5;
            gnH[4, 4] += weight * j4 * j4; gnH[4, 5] += weight * j4 * j5;
            gnH[5, 5] += weight * j5 * j5;
        }

        void AccumulateChamfer(
            ViewFields vf,
            in RgbView view,
            Vector3 leftPos,
            Quaternion leftRot,
            in Matrix4x4 viewFromLeft,
            in Matrix4x4 leftFromView,
            float baseWeight,
            ref int eqCount)
        {
            if (!vf.Ready || vf.RoiW < 3 || vf.RoiH < 3) return;
            int w = view.Width;
            int h = view.Height;
            int rxMax = vf.RoiW - 2;
            int ryMax = vf.RoiH - 2;
            int rw = vf.RoiW;
            var sil = vf.SilhouetteDist;
            var det = vf.DetailDist;
            Matrix4x4 viewRig = viewFromLeft * Matrix4x4.TRS(leftPos, leftRot, Vector3.one);

            for (int i = 0; i < samples.Length; i += 2)
            {
                ref readonly var s = ref samples[i];
                Vector3 pv = viewRig.MultiplyPoint3x4(s.Position);
                if (pv.z <= 0.08f) continue;

                Vector3 nv = viewRig.MultiplyVector(s.Normal);
                float ndotp = Vector3.Dot(nv, pv);
                float pSq = pv.sqrMagnitude;
                bool isRim = !(ndotp > 0f && ndotp * ndotp > 0.0196f * pSq) &&
                             !(ndotp < 0f && ndotp * ndotp > 0.1936f * pSq);
                bool isDetail = s.IsDetailEdge && ndotp < -0.15f * Mathf.Sqrt(pSq);
                if (!isRim && !isDetail) continue;

                float invZ = 1f / pv.z;
                int u = Mathf.RoundToInt(pv.x * view.Fx * invZ + view.Cx);
                int v = Mathf.RoundToInt(pv.y * view.Fy * invZ + view.Cy);
                if ((uint)u >= (uint)w || (uint)v >= (uint)h) continue;
                if (vf.Labels[v * w + u] == 3) continue;

                int rx = u - vf.RoiX0;
                int ry = v - vf.RoiY0;
                if (rx < 1 || rx > rxMax || ry < 1 || ry > ryMax) continue;

                int rIdx = ry * rw + rx;
                float[] field = isRim ? sil : det;
                float d = field[rIdx];
                if (d <= 0.5f || d >= 8f) continue;

                float gx = 0.5f * (field[rIdx + 1] - field[rIdx - 1]);
                float gy = 0.5f * (field[rIdx + rw] - field[rIdx - rw]);
                float gSq = gx * gx + gy * gy;
                if (gSq < 1e-4f || gSq > 4.5f) continue;

                Vector3 guView = new Vector3(view.Fx * invZ, 0f, -view.Fx * pv.x * invZ * invZ);
                Vector3 gvView = new Vector3(0f, view.Fy * invZ, -view.Fy * pv.y * invZ * invZ);
                Vector3 gView = gx * guView + gy * gvView;
                Vector3 gLeft = leftFromView.MultiplyVector(gView);
                Vector3 q = leftRot * s.Position;
                float scaleW = isRim ? baseWeight : baseWeight * 0.65f;
                float weight = scaleW * (d > 3f ? 3f / d : 1f);
                AccumulateScalarEq(gLeft, q, d, weight);
                eqCount++;
            }
        }

        bool Solve6x6(float[,] hSym, float[] b, float[] x)
        {
            for (int r = 0; r < 6; r++)
            {
                for (int c = r; c < 6; c++)
                {
                    gnAug[r, c] = hSym[r, c];
                    gnAug[c, r] = hSym[r, c];
                }
                gnAug[r, 6] = b[r];
            }

            for (int col = 0; col < 6; col++)
            {
                int pivot = col;
                float maxVal = Mathf.Abs(gnAug[col, col]);
                for (int row = col + 1; row < 6; row++)
                {
                    float v = Mathf.Abs(gnAug[row, col]);
                    if (v > maxVal)
                    {
                        maxVal = v;
                        pivot = row;
                    }
                }
                if (maxVal < 1e-10f) return false;

                if (pivot != col)
                {
                    for (int k = col; k < 7; k++)
                    {
                        float tmp = gnAug[col, k];
                        gnAug[col, k] = gnAug[pivot, k];
                        gnAug[pivot, k] = tmp;
                    }
                }

                float invDiag = 1f / gnAug[col, col];
                for (int row = col + 1; row < 6; row++)
                {
                    float factor = gnAug[row, col] * invDiag;
                    if (factor == 0f) continue;
                    for (int k = col; k < 7; k++)
                    {
                        gnAug[row, k] -= factor * gnAug[col, k];
                    }
                }
            }

            for (int row = 5; row >= 0; row--)
            {
                float sum = gnAug[row, 6];
                for (int k = row + 1; k < 6; k++)
                {
                    sum -= gnAug[row, k] * x[k];
                }
                x[row] = sum / gnAug[row, row];
                if (float.IsNaN(x[row]) || float.IsInfinity(x[row])) return false;
            }
            return true;
        }

        static RgbdTrackResult BuildResult(Vector3 position, Quaternion rotation, float cost, in EvalStats stats)
        {
            return new RgbdTrackResult
            {
                Accepted = stats.ActiveSamples >= 12 && cost < 28f,
                Position = position,
                Rotation = rotation,
                Cost = cost,
                ObservationCost = stats.ObservationCost,
                PatchInliers = stats.PatchInliers,
                PatchSpanPx = stats.PatchSpanPx,
                PatchErrorPx = stats.PatchErrorPx,
                SurfaceInliers = stats.SurfaceInliers,
                SurfaceDarkInliers = stats.SurfaceDarkInliers,
                SurfaceSpanPx = stats.SurfaceSpanPx,
                SilhouetteErrorPx = stats.SilhouetteErrorPx,
                DetailErrorPx = stats.DetailErrorPx,
                SignatureError = stats.SignatureError,
                DepthMedianMeters = stats.DepthMedianMeters,
                DepthInlierRatio = stats.DepthInlierRatio,
                DepthSupportedCount = stats.DepthSupportedCount,
                OccludedSamples = stats.OccludedSamples,
                ActiveSamples = stats.ActiveSamples,
                OccludedFraction = stats.OccludedFraction
            };
        }

        bool BuildStaticDepthHandMask(in DepthFrame depth, Vector3 initPos, Quaternion initRot)
        {
            if (!depth.IsValid) return false;
            int n = depth.Width * depth.Height;
            if (depthHandMask.Length != n)
            {
                depthHandMask = new bool[n];
            }
            Array.Clear(depthHandMask, 0, n);

            depthRefiner.ComputePredictedRange(depth, initPos, initRot);
            float[] pred = depthRefiner.LastPredictedRange;
            if (pred == null || pred.Length != n) return false;

            int w = depth.Width;
            int h = depth.Height;
            int count = 0;
            for (int y = 0; y < h; y++)
            {
                int row = y * w;
                for (int x = 0; x < w; x++)
                {
                    int idx = row + x;
                    float pr = pred[idx];
                    if (float.IsInfinity(pr)) continue;
                    float meas = depth.RangeMeters[idx];
                    if (float.IsNaN(meas) || meas <= 0.08f) continue;
                    if (pr - meas > 0.014f)
                    {
                        depthHandMask[idx] = true;
                        count++;
                    }
                }
            }
            return count > 0;
        }

        struct EvalStats
        {
            public float ObservationCost;
            public int PatchInliers;
            public float PatchSpanPx;
            public float PatchErrorPx;
            public int SurfaceInliers;
            public int SurfaceDarkInliers;
            public float SurfaceSpanPx;
            public float SilhouetteErrorPx;
            public float DetailErrorPx;
            public float SignatureError;
            public float DepthMedianMeters;
            public float DepthInlierRatio;
            public int DepthSupportedCount;
            public int OccludedSamples;
            public int ActiveSamples;
            public float OccludedFraction;
        }

        float EvaluatePose(
            Vector3 leftPos,
            Quaternion leftRot,
            Vector3 priorPos,
            Quaternion priorRot,
            float priorWeight,
            in RgbView left,
            in RgbView right,
            in DepthFrame depth,
            bool hasDepthHandMask,
            out EvalStats stats,
            int sampleStride = 1,
            RotationAnchors rotationAnchors = default)
        {
            stats = default;

            Matrix4x4 leftRig = Matrix4x4.TRS(leftPos, leftRot, Vector3.one);
            float totalCost = 0f;
            float totalWeight = 0f;

            float leftRgbCost = EvaluateViewRgb(
                leftFields, left, leftRig, sampleStride,
                out float silErrL, out float detErrL, out int occRgbL, out int actRgbL);
            if (actRgbL > 0)
            {
                stats.SignatureError = targetProfile.FeatureRefiner != null
                    ? targetProfile.FeatureRefiner.SignatureError(left, leftRig) : 0f;
                leftRgbCost += 4f * stats.SignatureError;
                totalCost += 1.0f * leftRgbCost;
                totalWeight += 1.0f;
            }

            int occRgbR = 0;
            int actRgbR = 0;
            float silErrR = 0f;
            float detErrR = 0f;
            if (right.IsValid && rightFields.Ready)
            {
                Matrix4x4 rightRig = right.ViewFromLeft * leftRig;
                float rightRgbCost = EvaluateViewRgb(
                    rightFields, right, rightRig, sampleStride,
                    out silErrR, out detErrR, out occRgbR, out actRgbR);
                if (actRgbR > 0)
                {
                    float signature = targetProfile.FeatureRefiner != null
                        ? targetProfile.FeatureRefiner.SignatureError(right, rightRig) : 0f;
                    rightRgbCost += 4f * signature;
                    stats.SignatureError = actRgbL > 0 ? .6f * stats.SignatureError + .4f * signature : signature;
                    totalCost += 0.70f * rightRgbCost;
                    totalWeight += 0.70f;
                }
            }

            int totalActRgb = actRgbL + actRgbR;
            int totalOccRgb = occRgbL + occRgbR;
            int totalSeen = totalActRgb + totalOccRgb;
            float occFrac = totalSeen > 0 ? (float)totalOccRgb / totalSeen : 0f;

            float depthMedian = 0f;
            float depthInlierRatio = 0f;
            int depthSupported = 0;
            if (depth.IsValid)
            {
                Matrix4x4 depthRig = depth.DepthToRgb.inverse * leftRig;
                float depthCost = EvaluateDepth(
                    depth, left, depthRig, leftRig, hasDepthHandMask, sampleStride,
                    out depthMedian, out depthInlierRatio, out depthSupported,
                    out stats.SurfaceInliers, out stats.SurfaceDarkInliers, out stats.SurfaceSpanPx);
                int fullReq = sampleStride == 1 ? 6 : 3;
                int minReq = sampleStride == 1 ? 3 : 2;
                if (depthSupported >= fullReq)
                {
                    totalCost += 1.6f * depthCost;
                    totalWeight += 1.6f;
                }
                else if (depthSupported >= minReq)
                {
                    totalCost += 0.8f * depthCost;
                    totalWeight += 0.8f;
                }
            }

            float normCost = totalWeight > 0f ? totalCost / totalWeight : 999f;

            if ((hasActiveShellAxis || hasActiveShellPlane) &&
                Vector3.Distance(leftPos, activeShell.Center) < targetProfile.ShellCenterAgreementMeters)
            {
                Vector3 modelFwd = new Vector3(leftRig.m02, leftRig.m12, leftRig.m22);
                Vector3 modelUp = new Vector3(leftRig.m01, leftRig.m11, leftRig.m21);
                float faceDot = Vector3.Dot(modelFwd, leftPos.normalized);
                if (hasActiveShellAxis)
                {
                    float axisWeight = faceDot < -0.45f ? 3.2f : (Mathf.Abs(faceDot) < 0.55f ? 2.8f : 1.2f);
                    float axisErr = 1f - Mathf.Abs(Vector3.Dot(modelUp, activeShell.LongAxis));
                    normCost += axisWeight * axisErr;
                }
                if (hasActiveShellPlane)
                {
                    float rearFacing = Mathf.InverseLerp(-0.55f, -0.78f, faceDot);
                    float frontFacing = Mathf.InverseLerp(0.72f, 0.88f, faceDot);
                    float normWeight = 4.8f * rearFacing + 1.2f * frontFacing;
                    if (normWeight > 0.01f)
                    {
                        float normErr = 1f - Mathf.Abs(Vector3.Dot(modelFwd, activeShell.Normal));
                        normCost += normWeight * normErr;
                    }
                }
            }

            float priorPenalty = 0f;
            if (priorWeight > 0f)
            {
                float dp = Vector3.Distance(leftPos, priorPos) / 0.008f;
                float dzExtra = depthSupported < 6 ? ((leftPos.z - priorPos.z) / 0.004f) : 0f;
                float dr = Quaternion.Angle(leftRot, priorRot) / 6.0f;
                float rotationPenalty = rotationAnchors.Active
                    ? rotationAnchors.SquaredAngle(leftRot) / 36f
                    : dr * dr;
                priorPenalty = priorWeight * (dp * dp + dzExtra * dzExtra * 3.0f + rotationPenalty);
            }

            int minAct = sampleStride == 1 ? 15 : (sampleStride == 2 ? 8 : 5);
            if (totalActRgb < minAct)
            {
                normCost += 30f;
            }
            else if (occFrac > 0.88f)
            {
                normCost += (occFrac - 0.88f) * 20f;
            }

            if (!rotationAnchors.Active || rotationAnchors.PatchWeight > 0f)
                stats.PatchErrorPx = patchTracker.Evaluate(left, leftRig, out stats.PatchInliers, out stats.PatchSpanPx);
            stats.ObservationCost = normCost;
            stats.SilhouetteErrorPx = actRgbR > 0 ? 0.6f * silErrL + 0.4f * silErrR : silErrL;
            stats.DetailErrorPx = actRgbR > 0 ? 0.6f * detErrL + 0.4f * detErrR : detErrL;
            stats.DepthMedianMeters = depthMedian;
            stats.DepthInlierRatio = depthInlierRatio;
            stats.DepthSupportedCount = depthSupported;
            stats.OccludedSamples = totalOccRgb;
            stats.ActiveSamples = totalActRgb;
            stats.OccludedFraction = occFrac;

            return normCost + priorPenalty + rotationAnchors.PatchWeight * stats.PatchErrorPx;
        }

        float EvaluateViewRgb(
            ViewFields vf,
            in RgbView view,
            in Matrix4x4 rig,
            int sampleStride,
            out float silErrPx,
            out float detErrPx,
            out int occludedCount,
            out int activeCount)
        {
            silErrPx = MaxChamferDist;
            detErrPx = MaxChamferDist;
            occludedCount = 0;
            activeCount = 0;

            if (!vf.Ready) return 100f;

            int w = view.Width;
            int h = view.Height;
            float fx = view.Fx;
            float fy = view.Fy;
            float cx = view.Cx;
            float cy = view.Cy;
            int roiX0 = vf.RoiX0;
            int roiY0 = vf.RoiY0;
            int roiW = vf.RoiW;
            int roiH = vf.RoiH;
            int cellW = vf.CellW;
            int cellH = vf.CellH;
            var labels = vf.Labels;
            var silDist = vf.SilhouetteDist;
            var detDist = vf.DetailDist;
            var obsCells = vf.ObsCells;
            var modCells = vf.ModCells;
            var modCellsFilled = vf.ModCellsFilled;
            var modCellZ = vf.ModCellZ;
            var touched = vf.TouchedModCells;
            int touchedCount = vf.TouchedModCount;

            for (int k = 0; k < touchedCount; k++)
            {
                int idx = touched[k];
                modCells[idx] = 0;
                modCellZ[idx] = float.PositiveInfinity;
            }
            touchedCount = 0;

            float r00 = rig.m00, r01 = rig.m01, r02 = rig.m02, r03 = rig.m03;
            float r10 = rig.m10, r11 = rig.m11, r12 = rig.m12, r13 = rig.m13;
            float r20 = rig.m20, r21 = rig.m21, r22 = rig.m22, r23 = rig.m23;

            float silSum = 0f;
            int silCount = 0;
            float detEdgeSum = 0f;
            int detEdgeCount = 0;
            int minCX = cellW, maxCX = -1, minCY = cellH, maxCY = -1;

            // Pass 1: Z-buffered model rasterization into 3x3-px cells + rim Chamfer check
            int sampleCount = samples.Length;
            for (int i = 0; i < sampleCount; i += sampleStride)
            {
                ref readonly var s = ref samples[i];
                float sx = s.Position.x, sy = s.Position.y, sz = s.Position.z;
                float pz = r20 * sx + r21 * sy + r22 * sz + r23;
                if (pz <= 0.08f) continue;

                float px = r00 * sx + r01 * sy + r02 * sz + r03;
                float py = r10 * sx + r11 * sy + r12 * sz + r13;

                float snx = s.Normal.x, sny = s.Normal.y, snz = s.Normal.z;
                float nx = r00 * snx + r01 * sny + r02 * snz;
                float ny = r10 * snx + r11 * sny + r12 * snz;
                float nz = r20 * snx + r21 * sny + r22 * snz;

                float ndotp = nx * px + ny * py + nz * pz;
                float pSq = px * px + py * py + pz * pz;
                if (ndotp > 0f && ndotp * ndotp > 0.0196f * pSq) continue;

                float invZ = 1f / pz;
                int u = Mathf.RoundToInt(px * fx * invZ + cx);
                int v = Mathf.RoundToInt(py * fy * invZ + cy);
                byte label = ((uint)u < (uint)w && (uint)v < (uint)h)
                    ? labels[v * w + u]
                    : (byte)0;

                if (label == 3)
                {
                    occludedCount++;
                }
                else
                {
                    activeCount++;
                    int srx = u - roiX0;
                    int sry = v - roiY0;
                    bool inRoi = (uint)srx < (uint)roiW && (uint)sry < (uint)roiH;
                    if (ndotp >= 0f || ndotp * ndotp <= 0.1936f * pSq)
                    {
                        silSum += inRoi ? silDist[sry * roiW + srx] : MaxChamferDist;
                        silCount++;
                    }
                    else if (s.IsDetailEdge && ndotp < 0f)
                    {
                        detEdgeSum += inRoi ? detDist[sry * roiW + srx] : MaxChamferDist;
                        detEdgeCount++;
                    }
                }

                int rx = u - roiX0;
                int ry = v - roiY0;
                if ((uint)rx < (uint)roiW && (uint)ry < (uint)roiH)
                {
                    int cellX = rx / ViewFields.CellSize;
                    int cellY = ry / ViewFields.CellSize;
                    int cellIdx = cellY * cellW + cellX;
                    if (float.IsPositiveInfinity(modCellZ[cellIdx]))
                    {
                        touched[touchedCount++] = cellIdx;
                        modCellZ[cellIdx] = pz;
                        modCells[cellIdx] = s.AppearanceClass;
                    }
                    else if (pz < modCellZ[cellIdx])
                    {
                        modCellZ[cellIdx] = pz;
                        modCells[cellIdx] = s.AppearanceClass;
                    }
                    if (cellX < minCX) minCX = cellX;
                    if (cellX > maxCX) maxCX = cellX;
                    if (cellY < minCY) minCY = cellY;
                    if (cellY > maxCY) maxCY = cellY;
                }
            }
            vf.TouchedModCount = touchedCount;

            // Pass 2: 1-pass hole-fill + bidirectional 3x3-px IoU restricted to tight model bbox
            int interFg = 0, unionFg = 0;
            int interDark = 0, unionDark = 0;
            int interWhite = 0, unionWhite = 0;

            if (minCX <= maxCX)
            {
                int boxX0 = Mathf.Max(0, minCX - 3);
                int boxX1 = Mathf.Min(cellW - 1, maxCX + 3);
                int boxY0 = Mathf.Max(0, minCY - 3);
                int boxY1 = Mathf.Min(cellH - 1, maxCY + 3);

                for (int cyIdx = boxY0; cyIdx <= boxY1; cyIdx++)
                {
                    int row = cyIdx * cellW;
                    for (int cxIdx = boxX0; cxIdx <= boxX1; cxIdx++)
                    {
                        modCellsFilled[row + cxIdx] = 0;
                    }
                }

                for (int cyIdx = minCY; cyIdx <= maxCY; cyIdx++)
                {
                    int row = cyIdx * cellW;
                    for (int cxIdx = minCX; cxIdx <= maxCX; cxIdx++)
                    {
                        int k = row + cxIdx;
                        byte cur = modCells[k];
                        if (cur != 0)
                        {
                            modCellsFilled[k] = cur;
                            continue;
                        }

                        byte l = cxIdx > 0 ? modCells[k - 1] : (byte)0;
                        byte r = cxIdx + 1 < cellW ? modCells[k + 1] : (byte)0;
                        byte d = cyIdx > 0 ? modCells[k - cellW] : (byte)0;
                        byte u = cyIdx + 1 < cellH ? modCells[k + cellW] : (byte)0;
                        if ((l > 0 && r > 0) || (u > 0 && d > 0))
                        {
                            int n2 = (l == 2 ? 1 : 0) + (r == 2 ? 1 : 0) + (d == 2 ? 1 : 0) + (u == 2 ? 1 : 0);
                            modCellsFilled[k] = n2 >= 2 ? (byte)2 : (byte)1;
                        }
                    }
                }

                for (int cyIdx = boxY0; cyIdx <= boxY1; cyIdx++)
                {
                    int row = cyIdx * cellW;
                    for (int cxIdx = boxX0; cxIdx <= boxX1; cxIdx++)
                    {
                        int k = row + cxIdx;
                        byte obs = obsCells[k];
                        if (obs == 3) continue;

                        byte mod = modCellsFilled[k];
                        bool obsFg = obs == 1 || obs == 2;
                        bool modFg = mod == 1 || mod == 2;

                        if (obsFg || modFg)
                        {
                            unionFg++;
                            if (obsFg && modFg) interFg++;
                        }

                        if (obs == 2 || mod == 2)
                        {
                            unionDark++;
                            if (obs == 2 && mod == 2) interDark++;
                        }

                        if (obs == 1 || mod == 1)
                        {
                            unionWhite++;
                            if (obs == 1 && mod == 1) interWhite++;
                        }
                    }
                }
            }

            float silIouLoss = unionFg > 0 ? 1f - (float)interFg / unionFg : 1f;
            float darkIouLoss = unionDark >= 8 ? 1f - (float)interDark / unionDark : 0f;
            float whiteIouLoss = unionWhite >= 12 ? 1f - (float)interWhite / unionWhite : 0f;

            silErrPx = silCount > 0 ? silSum / silCount : MaxChamferDist;
            detErrPx = darkIouLoss * 10f;
            float detChamfer = detEdgeCount >= 4 ? (detEdgeSum / detEdgeCount) : 0f;

            return silIouLoss * 5.0f + darkIouLoss * 3.5f + whiteIouLoss * 1.5f + silErrPx * 0.22f + detChamfer * 0.16f;
        }

        float EvaluateDepth(
            in DepthFrame depth,
            in RgbView left,
            in Matrix4x4 depthRig,
            in Matrix4x4 leftRig,
            bool hasDepthHandMask,
            int sampleStride,
            out float medianMeters,
            out float inlierRatio,
            out int supportedCount,
            out int surfaceInliers,
            out int surfaceDarkInliers,
            out float surfaceSpanPx)
        {
            medianMeters = 0f;
            inlierRatio = 0f;
            supportedCount = surfaceInliers = surfaceDarkInliers = 0;
            surfaceSpanPx = 0f;
            Vector2 visibleMin = new Vector2(float.PositiveInfinity, float.PositiveInfinity), visibleMax = -visibleMin;

            int dW = depth.Width;
            int dH = depth.Height;
            int dPixels = dW * dH;
            if (depthMinRange.Length != dPixels)
            {
                depthMinRange = new float[dPixels];
                Array.Fill(depthMinRange, float.PositiveInfinity);
                depthBestSample = new int[dPixels];
                depthTouched = new int[dPixels];
            }
            if (depthDeltaScratch.Length < dPixels)
            {
                depthDeltaScratch = new float[dPixels];
            }

            float d00 = depthRig.m00, d01 = depthRig.m01, d02 = depthRig.m02, d03 = depthRig.m03;
            float d10 = depthRig.m10, d11 = depthRig.m11, d12 = depthRig.m12, d13 = depthRig.m13;
            float d20 = depthRig.m20, d21 = depthRig.m21, d22 = depthRig.m22, d23 = depthRig.m23;
            float dFx = depth.Fx, dFy = depth.Fy, dCx = depth.Cx, dCy = depth.Cy;

            int touchedCount = 0;

            // Pass 1: Z-buffered interior surface projection (avoids grazing mixed ToF edge pixels)
            for (int i = 0; i < samples.Length; i += sampleStride)
            {
                ref readonly var s = ref samples[i];
                float sx = s.Position.x, sy = s.Position.y, sz = s.Position.z;
                float pz = d20 * sx + d21 * sy + d22 * sz + d23;
                if (pz <= 0.08f) continue;

                float px = d00 * sx + d01 * sy + d02 * sz + d03;
                float py = d10 * sx + d11 * sy + d12 * sz + d13;

                float snx = s.Normal.x, sny = s.Normal.y, snz = s.Normal.z;
                float nx = d00 * snx + d01 * sny + d02 * snz;
                float ny = d10 * snx + d11 * sny + d12 * snz;
                float nz = d20 * snx + d21 * sny + d22 * snz;
                float ndotp = nx * px + ny * py + nz * pz;
                float pSq = px * px + py * py + pz * pz;
                if (ndotp >= 0f || ndotp * ndotp <= 0.1024f * pSq) continue;

                float invZ = 1f / pz;
                float fu = px * dFx * invZ + dCx;
                int du = Mathf.RoundToInt(fu);
                if ((uint)du >= (uint)dW) continue;

                float fv = py * dFy * invZ + dCy;
                int dv = Mathf.RoundToInt(fv);
                if ((uint)dv >= (uint)dH) continue;

                if (Mathf.Abs(fu - du) > 0.42f || Mathf.Abs(fv - dv) > 0.42f) continue;

                float predRange = Mathf.Sqrt(pSq);
                int dIdx = dv * dW + du;
                if (float.IsInfinity(depthMinRange[dIdx]))
                {
                    depthTouched[touchedCount++] = dIdx;
                    depthMinRange[dIdx] = predRange;
                    depthBestSample[dIdx] = i;
                }
                else if (predRange < depthMinRange[dIdx])
                {
                    depthMinRange[dIdx] = predRange;
                    depthBestSample[dIdx] = i;
                }
            }

            float lossSum = 0f;
            int inliers = 0;
            bool checkLeftSkin = left.IsValid && leftFields.Ready;

            // Pass 2: score front-most surface per touched depth cell and reset scratch inline
            for (int k = 0; k < touchedCount; k++)
            {
                int dIdx = depthTouched[k];
                float predRange = depthMinRange[dIdx];
                depthMinRange[dIdx] = float.PositiveInfinity;

                if (hasDepthHandMask && depthHandMask[dIdx]) continue;

                float meas = depth.RangeMeters[dIdx];
                if (float.IsNaN(meas) || meas <= 0.08f || meas >= 1.5f) continue;

                float delta = predRange - meas;
                if (delta > 0.012f && checkLeftSkin)
                {
                    int sampleIdx = depthBestSample[dIdx];
                    Vector3 pl = leftRig.MultiplyPoint3x4(samples[sampleIdx].Position);
                    if (pl.z > 0.08f)
                    {
                        int lu = Mathf.RoundToInt(pl.x * left.Fx / pl.z + left.Cx);
                        int lv = Mathf.RoundToInt(pl.y * left.Fy / pl.z + left.Cy);
                        if ((uint)lu < (uint)left.Width && (uint)lv < (uint)left.Height &&
                            leftFields.Labels[lv * left.Width + lu] == 3)
                        {
                            continue;
                        }
                    }
                }

                float absDelta = Mathf.Abs(delta);
                depthDeltaScratch[supportedCount++] = absDelta;
                if (absDelta <= 0.010f) inliers++;
                if (absDelta <= .0075f && checkLeftSkin)
                {
                    ref readonly var sample = ref samples[depthBestSample[dIdx]];
                    var pl = leftRig.MultiplyPoint3x4(sample.Position);
                    if (pl.z > .08f)
                    {
                        int u = Mathf.RoundToInt(pl.x * left.Fx / pl.z + left.Cx);
                        int v = Mathf.RoundToInt(pl.y * left.Fy / pl.z + left.Cy);
                        if ((uint)u < (uint)left.Width && (uint)v < (uint)left.Height &&
                            leftFields.Labels[v*left.Width+u] == sample.AppearanceClass)
                        {
                            surfaceInliers++;
                            if (sample.AppearanceClass == 2) surfaceDarkInliers++;
                            var px = new Vector2(u,v);
                            visibleMin = Vector2.Min(visibleMin,px);visibleMax = Vector2.Max(visibleMax,px);
                        }
                    }
                }

                float x = absDelta / 0.0025f;
                lossSum += x <= 3.0f ? 0.5f * x * x : 3.0f * (x - 1.5f);
            }

            if (supportedCount == 0) return 0f;

            Array.Sort(depthDeltaScratch, 0, supportedCount);
            int mid = supportedCount / 2;
            medianMeters = (supportedCount & 1) == 1
                ? depthDeltaScratch[mid]
                : 0.5f * (depthDeltaScratch[mid - 1] + depthDeltaScratch[mid]);
            if (surfaceInliers >= 2) surfaceSpanPx = Vector2.Distance(visibleMin,visibleMax);
            inlierRatio = (float)inliers / supportedCount;

            return lossSum / supportedCount;
        }

        void PrepareViewFields(
            ViewFields vf,
            in RgbView view,
            in DepthFrame depth,
            bool hasDepthHandMask,
            Vector3 leftPos,
            Quaternion leftRot,
            int padPx)
        {
            int w = view.Width;
            int h = view.Height;
            int fullCount = w * h;
            if (vf.Labels.Length != fullCount || vf.FullWidth != w || vf.FullHeight != h)
            {
                vf.FullWidth = w;
                vf.FullHeight = h;
                vf.Labels = new byte[fullCount];
            }

            Matrix4x4 rig = view.ViewFromLeft * Matrix4x4.TRS(leftPos, leftRot, Vector3.one);
            int minU = w - 1;
            int maxU = 0;
            int minV = h - 1;
            int maxV = 0;
            bool anyProj = false;

            for (int i = 0; i < samples.Length; i++)
            {
                Vector3 p = rig.MultiplyPoint3x4(samples[i].Position);
                if (p.z <= 0.08f) continue;
                int u = Mathf.RoundToInt(p.x * view.Fx / p.z + view.Cx);
                int v = Mathf.RoundToInt(p.y * view.Fy / p.z + view.Cy);
                if (u < minU) minU = u;
                if (u > maxU) maxU = u;
                if (v < minV) minV = v;
                if (v > maxV) maxV = v;
                anyProj = true;
            }

            if (!anyProj)
            {
                vf.Ready = false;
                return;
            }

            int x0 = Mathf.Clamp(minU - padPx, 0, w - 1);
            int x1 = Mathf.Clamp(maxU + padPx, 0, w - 1);
            int y0 = Mathf.Clamp(minV - padPx, 0, h - 1);
            int y1 = Mathf.Clamp(maxV + padPx, 0, h - 1);
            int rw = x1 - x0 + 1;
            int rh = y1 - y0 + 1;
            if (rw < 4 || rh < 4)
            {
                vf.Ready = false;
                return;
            }

            vf.RoiX0 = x0;
            vf.RoiY0 = y0;
            vf.RoiW = rw;
            vf.RoiH = rh;
            vf.CellW = (rw + (ViewFields.CellSize - 1)) / ViewFields.CellSize;
            vf.CellH = (rh + (ViewFields.CellSize - 1)) / ViewFields.CellSize;

            int roiCount = rw * rh;
            if (vf.SilhouetteDist.Length < roiCount)
            {
                vf.SilhouetteDist = new float[roiCount];
                vf.DetailDist = new float[roiCount];
            }
            int cellCount = vf.CellW * vf.CellH;
            if (vf.ObsCells.Length < cellCount)
            {
                vf.ObsCells = new byte[cellCount];
                vf.ModCells = new byte[cellCount];
                vf.ModCellsFilled = new byte[cellCount];
                vf.ModCellZ = new float[cellCount];
                Array.Fill(vf.ModCellZ, float.PositiveInfinity);
                vf.TouchedModCells = new int[cellCount];
                vf.TouchedModCount = 0;
            }

            var pixels = view.Pixels;
            var labels = vf.Labels;
            bool useExtMask = extMask != null && view.ViewFromLeft == Matrix4x4.identity;
            for (int ry = 0; ry < rh; ry++)
            {
                int rowBase = (y0 + ry) * w + x0;
                if (useExtMask)
                {
                    int my = extMaskH - 1 - ((y0 + ry) * extMaskH / h);
                    int mRow = extMaskOffset + my * extMaskW;
                    for (int rx = 0; rx < rw; rx++)
                    {
                        int mx = (x0 + rx) * extMaskW / w;
                        byte nnLb = extMask[mRow + mx];
                        labels[rowBase + rx] = nnLb == 3 ? (byte)3 : ClassifyRgb(pixels[rowBase + rx]);
                    }
                }
                else
                {
                    for (int rx = 0; rx < rw; rx++)
                    {
                        labels[rowBase + rx] = ClassifyRgb(pixels[rowBase + rx]);
                    }
                }
            }

            if (hasDepthHandMask && depth.IsValid)
            {
                Matrix4x4 viewFromDepth = view.ViewFromLeft * depth.DepthToRgb;
                int dW = depth.Width;
                int dH = depth.Height;
                for (int dy = 0; dy < dH; dy++)
                {
                    int dRow = dy * dW;
                    for (int dx = 0; dx < dW; dx++)
                    {
                        int dIdx = dRow + dx;
                        if (!depthHandMask[dIdx]) continue;
                        float meas = depth.RangeMeters[dIdx];
                        if (float.IsNaN(meas) || meas <= 0.08f) continue;

                        float nx = (dx - depth.Cx) / depth.Fx;
                        float ny = (dy - depth.Cy) / depth.Fy;
                        float invLen = 1f / Mathf.Sqrt(nx * nx + ny * ny + 1f);
                        Vector3 pDepth = new Vector3(nx * invLen * meas, ny * invLen * meas, invLen * meas);
                        Vector3 pView = viewFromDepth.MultiplyPoint3x4(pDepth);
                        if (pView.z <= 0.08f) continue;

                        int u = Mathf.RoundToInt(pView.x * view.Fx / pView.z + view.Cx);
                        int v = Mathf.RoundToInt(pView.y * view.Fy / pView.z + view.Cy);
                        int uMin = Mathf.Max(x0, u - 5);
                        int uMax = Mathf.Min(x1, u + 5);
                        int vMin = Mathf.Max(y0, v - 5);
                        int vMax = Mathf.Min(y1, v + 5);
                        for (int py = vMin; py <= vMax; py++)
                        {
                            int pRow = py * w;
                            for (int px = uMin; px <= uMax; px++)
                            {
                                labels[pRow + px] = 3;
                            }
                        }
                    }
                }
            }

            var sil = vf.SilhouetteDist;
            var det = vf.DetailDist;
            for (int ry = 0; ry < rh; ry++)
            {
                int fy = y0 + ry;
                int fYm = ry > 0 ? fy - 1 : fy;
                int fYp = ry + 1 < rh ? fy + 1 : fy;
                int rowIdx = ry * rw;

                for (int rx = 0; rx < rw; rx++)
                {
                    int fx = x0 + rx;
                    int fXm = rx > 0 ? fx - 1 : fx;
                    int fXp = rx + 1 < rw ? fx + 1 : fx;

                    byte c = labels[fy * w + fx];
                    byte l = labels[fy * w + fXm];
                    byte r = labels[fy * w + fXp];
                    byte d = labels[fYm * w + fx];
                    byte u = labels[fYp * w + fx];

                    bool touchesHand = c == 3 || l == 3 || r == 3 || d == 3 || u == 3;
                    bool isSilEdge = false;
                    bool isDetEdge = false;

                    if (!touchesHand)
                    {
                        bool fg = c == 1 || c == 2;
                        if (fg)
                        {
                            isSilEdge = l == 0 || r == 0 || d == 0 || u == 0;
                            byte other = c == 1 ? (byte)2 : (byte)1;
                            isDetEdge = l == other || r == other || d == other || u == other;
                        }
                        else if (c == 0)
                        {
                            isSilEdge = l == 1 || l == 2 || r == 1 || r == 2 || d == 1 || d == 2 || u == 1 || u == 2;
                        }
                    }

                    sil[rowIdx + rx] = isSilEdge ? 0f : MaxChamferDist;
                    det[rowIdx + rx] = isDetEdge ? 0f : MaxChamferDist;
                }
            }

            Chamfer2D(sil, rw, rh);
            Chamfer2D(det, rw, rh);

            // Downsample 3x3-px observed label blocks inside the ROI for bidirectional IoU scoring
            int cW = vf.CellW;
            int cH = vf.CellH;
            var obsCells = vf.ObsCells;
            for (int cy = 0; cy < cH; cy++)
            {
                int by0 = y0 + cy * ViewFields.CellSize;
                int by1 = Mathf.Min(y1, by0 + ViewFields.CellSize - 1);
                for (int cx = 0; cx < cW; cx++)
                {
                    int bx0 = x0 + cx * ViewFields.CellSize;
                    int bx1 = Mathf.Min(x1, bx0 + ViewFields.CellSize - 1);
                    int c1 = 0, c2 = 0, c3 = 0;
                    for (int py = by0; py <= by1; py++)
                    {
                        int pRow = py * w;
                        for (int px = bx0; px <= bx1; px++)
                        {
                            byte lb = labels[pRow + px];
                            if (lb == 1) c1++;
                            else if (lb == 2) c2++;
                            else if (lb == 3) c3++;
                        }
                    }

                    byte cellLabel;
                    if (c3 >= 3) cellLabel = 3;
                    else if (c2 >= 4) cellLabel = 2;
                    else if (c1 >= 4 || (c1 + c2) >= 4) cellLabel = 1;
                    else cellLabel = 0;

                    obsCells[cy * cW + cx] = cellLabel;
                }
            }

            vf.Ready = true;
        }

        public static bool IsForegroundOccluder(Color32 c) =>
            Hac016PixelClassifier.IsSkinOccluder(c);

        byte ClassifyRgb(Color32 c) =>
            targetProfile.PixelClassifier.ClassifyRgb(c);

        static float SampleRoiDist(ViewFields vf, float[] dist, int u, int v)
        {
            int rx = u - vf.RoiX0;
            int ry = v - vf.RoiY0;
            if ((uint)rx >= (uint)vf.RoiW || (uint)ry >= (uint)vf.RoiH)
            {
                return MaxChamferDist;
            }
            return dist[ry * vf.RoiW + rx];
        }

        static void Chamfer2D(float[] dist, int w, int h)
        {
            const float diag = 1.41421356f;

            for (int y = 0; y < h; y++)
            {
                int row = y * w;
                for (int x = 0; x < w; x++)
                {
                    int idx = row + x;
                    float best = dist[idx];
                    if (best <= 0f) continue;

                    if (x > 0) best = Mathf.Min(best, dist[idx - 1] + 1f);
                    if (y > 0)
                    {
                        int prev = idx - w;
                        best = Mathf.Min(best, dist[prev] + 1f);
                        if (x > 0) best = Mathf.Min(best, dist[prev - 1] + diag);
                        if (x + 1 < w) best = Mathf.Min(best, dist[prev + 1] + diag);
                    }
                    dist[idx] = best;
                }
            }

            for (int y = h - 1; y >= 0; y--)
            {
                int row = y * w;
                for (int x = w - 1; x >= 0; x--)
                {
                    int idx = row + x;
                    float best = dist[idx];
                    if (best <= 0f) continue;

                    if (x + 1 < w) best = Mathf.Min(best, dist[idx + 1] + 1f);
                    if (y + 1 < h)
                    {
                        int next = idx + w;
                        best = Mathf.Min(best, dist[next] + 1f);
                        if (x + 1 < w) best = Mathf.Min(best, dist[next + 1] + diag);
                        if (x > 0) best = Mathf.Min(best, dist[next - 1] + diag);
                    }
                    dist[idx] = Mathf.Min(best, MaxChamferDist);
                }
            }
        }
    }
}
