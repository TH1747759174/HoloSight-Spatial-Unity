using System;
using System.Collections.Generic;
using UnityEngine;

namespace Holosight.Vision
{
    // Refines and verifies a candidate RGB pose against a calibrated depth frame
    // using the offline CAD exterior surface cloud. Never touches scene objects.
    public sealed class DepthPoseRefiner
    {
        public struct DepthFitResult
        {
            public bool Accepted;
            public Vector3 Position;
            public Quaternion Rotation;
            public float AdjustmentMeters;
            public int SupportedCount;
            public int InlierCount;
            public int OccludedCount;
            public float InlierRatio;
            public float EmptyRejectionRatio;
            public float OccludedRatio;
            public float MedianResidualMeters;
            public float Score;
        }

        public float InlierToleranceMeters = 0.012f;
        public float EmptyToleranceMeters = 0.024f;
        public float MedianLimitMeters = 0.008f;
        public float OcclusionMarginMeters = 0.010f;
        public int MinSupportedPixels = 12;
        public int MinInliers = 9;
        public float MinInlierRatio = 0.43f;
        public float MaxEmptyRejection = 0.32f;

        Vector3[] cloud = Array.Empty<Vector3>();
        Vector3[] depthSpaceCloud = Array.Empty<Vector3>();
        float[] projectedRange = Array.Empty<float>();
        float[] bestPredictedRange = Array.Empty<float>();
        float[] absInlierDeltas = Array.Empty<float>();
        float[] signedInlierDeltas = Array.Empty<float>();
        int[] touchedPixels = Array.Empty<int>();
        int touchedCount;

        public float[] LastPredictedRange => bestPredictedRange;

        public void LoadMesh(Vector3[] vertices, int[] indices)
        {
            if (vertices == null || indices == null || vertices.Length == 0 || indices.Length < 3)
            {
                cloud = Array.Empty<Vector3>();
                depthSpaceCloud = Array.Empty<Vector3>();
                return;
            }

            Vector3 min = vertices[0];
            Vector3 max = vertices[0];
            for (int i = 1; i < vertices.Length; i++)
            {
                min = Vector3.Min(min, vertices[i]);
                max = Vector3.Max(max, vertices[i]);
            }

            float diag = Vector3.Distance(min, max);
            float sampleStep = Mathf.Max(0.0009f, diag / 72f);
            float gridStep = sampleStep * 0.62f;

            var unique = new HashSet<Vector3Int>();
            var points = new List<Vector3>(2560);

            for (int t = 0; t + 2 < indices.Length; t += 3)
            {
                Vector3 a = vertices[indices[t]];
                Vector3 b = vertices[indices[t + 1]];
                Vector3 c = vertices[indices[t + 2]];

                float maxEdge = Mathf.Max(
                    Vector3.Distance(a, b),
                    Mathf.Max(Vector3.Distance(b, c), Vector3.Distance(c, a)));
                int n = Mathf.Clamp(Mathf.CeilToInt(maxEdge / sampleStep), 1, 72);

                for (int i = 0; i <= n; i++)
                {
                    float u = (float)i / n;
                    for (int j = 0; i + j <= n; j++)
                    {
                        float v = (float)j / n;
                        Vector3 p = a + u * (b - a) + v * (c - a);
                        var cell = new Vector3Int(
                            Mathf.RoundToInt(p.x / gridStep),
                            Mathf.RoundToInt(p.y / gridStep),
                            Mathf.RoundToInt(p.z / gridStep));
                        if (unique.Add(cell))
                        {
                            points.Add(p);
                        }
                    }
                }
            }

            cloud = points.ToArray();
            depthSpaceCloud = new Vector3[cloud.Length];
        }

        public DepthFitResult Refine(in DepthFrame depth, Vector3 rgbPosition, Quaternion rgbRotation, bool fullDepthZCorrection = false, float maxAdjustmentMeters = 0.042f)
        {
            return SweepZ(
                depth,
                rgbPosition,
                rgbRotation,
                minDeltaMeters: -maxAdjustmentMeters,
                maxDeltaMeters: maxAdjustmentMeters,
                coarseStepMeters: 0.003f,
                minInliers: MinInliers,
                minInlierRatio: MinInlierRatio,
                minVisibleInlierRatio: 0f,
                maxEmptyRejection: MaxEmptyRejection,
                maxOccludedRatio: 1f,
                fuseWithRgb: !fullDepthZCorrection);
        }

        // Lightweight local rotational polish on top of Z refinement so side and rear
        // surfaces use true 3D depth tilt instead of relying solely on 2D RGB silhouettes.
        public DepthFitResult RefineLocal6DoF(in DepthFrame depth, Vector3 rgbPosition, Quaternion rgbRotation, float maxAdjustmentMeters = 0.018f, float maxRotDeg = 5.5f)
        {
            DepthFitResult best = Refine(depth, rgbPosition, rgbRotation, maxAdjustmentMeters: maxAdjustmentMeters);
            if (!best.Accepted || best.InlierCount < 20 || !depth.IsValid || cloud.Length == 0)
                return best;

            Matrix4x4 depthFromRgb = depth.DepthToRgb.inverse;
            Vector3 bestPos = best.Position;
            Quaternion bestRot = best.Rotation;
            float bestScore = best.Score;
            float[] rotSteps = { 2.4f, 1.0f };

            for (int level = 0; level < rotSteps.Length; level++)
            {
                float stepDeg = rotSteps[level];
                for (int axis = 0; axis < 3; axis++)
                {
                    Vector3 localAxis = axis == 0 ? Vector3.right : (axis == 1 ? Vector3.up : Vector3.forward);
                    for (int sign = -1; sign <= 1; sign += 2)
                    {
                        Quaternion candRot = (bestRot * Quaternion.AngleAxis(sign * stepDeg, localAxis)).normalized;
                        float driftDeg = Quaternion.Angle(rgbRotation, candRot);
                        if (driftDeg > maxRotDeg) continue;

                        Matrix4x4 rig = depthFromRgb * Matrix4x4.TRS(bestPos, candRot, Vector3.one);
                        for (int i = 0; i < cloud.Length; i++)
                            depthSpaceCloud[i] = rig.MultiplyPoint3x4(cloud[i]);

                        if (EvaluateCandidate(
                                depth,
                                bestPos,
                                candRot,
                                Vector3.zero,
                                0f,
                                MinInliers,
                                MinInlierRatio,
                                0f,
                                MaxEmptyRejection,
                                1f,
                                out var cand,
                                out _) &&
                            cand.Score - 0.004f * driftDeg > bestScore + 0.002f)
                        {
                            cand.Position = bestPos;
                            cand.AdjustmentMeters = best.AdjustmentMeters;
                            best = cand;
                            bestRot = candRot;
                            bestScore = cand.Score - 0.004f * driftDeg;
                            break;
                        }
                    }
                }
            }

            if (Quaternion.Angle(rgbRotation, best.Rotation) > 0.05f)
            {
                Matrix4x4 finalRig = depthFromRgb * Matrix4x4.TRS(best.Position, best.Rotation, Vector3.one);
                for (int i = 0; i < cloud.Length; i++)
                    depthSpaceCloud[i] = finalRig.MultiplyPoint3x4(cloud[i]);
                ProjectCloud(depth, Vector3.zero, 0.48f);
                CopyProjectedToBestPredicted();
            }
            return best;
        }

        public DepthFitResult RefinePriorForHold(in DepthFrame depth, Vector3 priorPosition, Quaternion priorRotation)
        {
            return SweepZ(
                depth,
                priorPosition,
                priorRotation,
                minDeltaMeters: -0.018f,
                maxDeltaMeters: 0.018f,
                coarseStepMeters: 0.003f,
                minInliers: 14,
                minInlierRatio: 0.18f,
                minVisibleInlierRatio: 0.55f,
                maxEmptyRejection: 0.22f,
                maxOccludedRatio: 0.80f,
                fuseWithRgb: false);
        }

        public void ComputePredictedRange(in DepthFrame depth, Vector3 rgbPosition, Quaternion rgbRotation)
        {
            if (!depth.IsValid || cloud.Length == 0) return;
            EnsureScratchBuffers(depth.Width * depth.Height);
            Matrix4x4 depthFromRgb = depth.DepthToRgb.inverse;
            Matrix4x4 rig = depthFromRgb * Matrix4x4.TRS(rgbPosition, rgbRotation, Vector3.one);
            for (int i = 0; i < cloud.Length; i++)
            {
                depthSpaceCloud[i] = rig.MultiplyPoint3x4(cloud[i]);
            }
            ProjectCloud(depth, Vector3.zero, 0.48f);
            CopyProjectedToBestPredicted();
        }

        DepthFitResult SweepZ(
            in DepthFrame depth,
            Vector3 rgbPosition,
            Quaternion rgbRotation,
            float minDeltaMeters,
            float maxDeltaMeters,
            float coarseStepMeters,
            int minInliers,
            float minInlierRatio,
            float minVisibleInlierRatio,
            float maxEmptyRejection,
            float maxOccludedRatio,
            bool fuseWithRgb)
        {
            if (!depth.IsValid || cloud.Length == 0)
            {
                return default;
            }

            int pixelCount = depth.Width * depth.Height;
            EnsureScratchBuffers(pixelCount);

            Matrix4x4 depthFromRgb = depth.DepthToRgb.inverse;
            Matrix4x4 rig = depthFromRgb * Matrix4x4.TRS(rgbPosition, rgbRotation, Vector3.one);
            for (int i = 0; i < cloud.Length; i++)
            {
                depthSpaceCloud[i] = rig.MultiplyPoint3x4(cloud[i]);
            }

            Vector3 depthAxis = depthFromRgb.MultiplyVector(Vector3.forward);
            DepthFitResult best = default;
            best.Score = float.NegativeInfinity;
            float bestSignedMedian = 0f;

            for (float dz = minDeltaMeters; dz <= maxDeltaMeters + 1e-5f; dz += coarseStepMeters)
            {
                if (EvaluateCandidate(
                        depth,
                        rgbPosition,
                        rgbRotation,
                        depthAxis,
                        dz,
                        minInliers,
                        minInlierRatio,
                        minVisibleInlierRatio,
                        maxEmptyRejection,
                        maxOccludedRatio,
                        out var candidate,
                        out float signedMedian) &&
                    candidate.Score > best.Score)
                {
                    best = candidate;
                    bestSignedMedian = signedMedian;
                }
            }

            if (best.Accepted)
            {
                for (int iter = 0; iter < 2; iter++)
                {
                    float stepZ = Mathf.Clamp(bestSignedMedian * 0.97f, -coarseStepMeters, coarseStepMeters);
                    if (Mathf.Abs(stepZ) < 0.00015f) break;

                    float nextDz = best.AdjustmentMeters + stepZ;
                    if (!EvaluateCandidate(
                            depth,
                            rgbPosition,
                            rgbRotation,
                            depthAxis,
                            nextDz,
                            minInliers,
                            minInlierRatio,
                            minVisibleInlierRatio,
                            maxEmptyRejection,
                            maxOccludedRatio,
                            out var polished,
                            out float polishedSignedMedian))
                    {
                        break;
                    }

                    if (polished.Score >= best.Score || polished.MedianResidualMeters <= best.MedianResidualMeters + 0.0005f)
                    {
                        best = polished;
                        bestSignedMedian = polishedSignedMedian;
                    }
                    else
                    {
                        break;
                    }
                }

                if (fuseWithRgb)
                {
                    float rawDz = best.AdjustmentMeters;
                    float confidence = Mathf.Clamp01(best.InlierCount / 140f);
                    float rawWeight = Mathf.Lerp(0.35f, 0.95f, Mathf.InverseLerp(0.001f, 0.010f, Mathf.Abs(rawDz)));
                    float weight = rawWeight * Mathf.Lerp(0.35f, 1.0f, confidence);
                    float appliedDz = rawDz * weight;
                    best.AdjustmentMeters = appliedDz;
                    best.Position = rgbPosition + Vector3.forward * appliedDz;
                }

                ProjectCloud(depth, depthAxis * best.AdjustmentMeters, 0.48f);
                CopyProjectedToBestPredicted();
            }

            return best;
        }

        bool EvaluateCandidate(
            in DepthFrame depth,
            Vector3 rgbPosition,
            Quaternion rgbRotation,
            Vector3 depthAxis,
            float dz,
            int minInliers,
            float minInlierRatio,
            float minVisibleInlierRatio,
            float maxEmptyRejection,
            float maxOccludedRatio,
            out DepthFitResult result,
            out float signedMedian)
        {
            result = default;
            signedMedian = 0f;
            ProjectCloud(depth, depthAxis * dz, 0.38f);

            float[] measured = depth.RangeMeters;
            int supported = 0;
            int inliers = 0;
            int empty = 0;
            int occluded = 0;

            for (int k = 0; k < touchedCount; k++)
            {
                int i = touchedPixels[k];
                float pred = projectedRange[i];
                float meas = measured[i];
                if (float.IsNaN(meas)) continue;

                float delta = meas - pred;
                float absDelta = Mathf.Abs(delta);
                supported++;

                if (absDelta < InlierToleranceMeters)
                {
                    absInlierDeltas[inliers] = absDelta;
                    signedInlierDeltas[inliers] = delta;
                    inliers++;
                }
                else if (delta > EmptyToleranceMeters)
                {
                    empty++;
                }
                else if (delta < -OcclusionMarginMeters)
                {
                    occluded++;
                }
            }

            int effMinInliers = supported < 35 ? Mathf.Min(minInliers, 7) : minInliers;
            if (supported < MinSupportedPixels || inliers < effMinInliers)
            {
                return false;
            }

            float inlierRatio = (float)inliers / supported;
            float emptyRejection = (float)empty / supported;
            float occludedRatio = (float)occluded / supported;
            int visibleSupported = Mathf.Max(1, supported - occluded);
            float visibleInlierRatio = (float)inliers / visibleSupported;
            float effMaxEmpty = supported < 35 ? Mathf.Max(maxEmptyRejection, 0.42f) : maxEmptyRejection;

            if (inlierRatio < minInlierRatio ||
                visibleInlierRatio < minVisibleInlierRatio ||
                emptyRejection >= effMaxEmpty ||
                occludedRatio >= maxOccludedRatio)
            {
                return false;
            }

            float medianResidual = ComputeMedian(absInlierDeltas, inliers);
            if (medianResidual >= MedianLimitMeters)
            {
                return false;
            }

            signedMedian = ComputeMedian(signedInlierDeltas, inliers);

            float score =
                inlierRatio -
                0.48f * emptyRejection -
                0.23f * (medianResidual / InlierToleranceMeters) -
                Mathf.Abs(dz) * 0.7f;

            result = new DepthFitResult
            {
                Accepted = true,
                Position = rgbPosition + Vector3.forward * dz,
                Rotation = rgbRotation,
                AdjustmentMeters = dz,
                SupportedCount = supported,
                InlierCount = inliers,
                OccludedCount = occluded,
                InlierRatio = inlierRatio,
                EmptyRejectionRatio = emptyRejection,
                OccludedRatio = occludedRatio,
                MedianResidualMeters = medianResidual,
                Score = score
            };
            return true;
        }

        void ProjectCloud(in DepthFrame depth, Vector3 offset, float maxSubpixelOffset = 0.38f)
        {
            for (int k = 0; k < touchedCount; k++)
            {
                projectedRange[touchedPixels[k]] = float.PositiveInfinity;
            }
            touchedCount = 0;

            int w = depth.Width;
            int h = depth.Height;
            float fx = depth.Fx;
            float fy = depth.Fy;
            float cx = depth.Cx;
            float cy = depth.Cy;

            for (int i = 0; i < depthSpaceCloud.Length; i++)
            {
                Vector3 p = depthSpaceCloud[i] + offset;
                if (p.z <= 0.05f) continue;

                float fu = p.x * fx / p.z + cx;
                int u = Mathf.RoundToInt(fu);
                if ((uint)u >= (uint)w) continue;

                float fv = p.y * fy / p.z + cy;
                int v = Mathf.RoundToInt(fv);
                if ((uint)v >= (uint)h) continue;

                if (Mathf.Abs(fu - u) > maxSubpixelOffset || Mathf.Abs(fv - v) > maxSubpixelOffset) continue;

                float range = p.magnitude;
                int idx = v * w + u;
                if (float.IsInfinity(projectedRange[idx]))
                {
                    touchedPixels[touchedCount++] = idx;
                    projectedRange[idx] = range;
                }
                else if (range < projectedRange[idx])
                {
                    projectedRange[idx] = range;
                }
            }
        }

        void CopyProjectedToBestPredicted()
        {
            Array.Fill(bestPredictedRange, float.PositiveInfinity);
            for (int k = 0; k < touchedCount; k++)
            {
                int idx = touchedPixels[k];
                bestPredictedRange[idx] = projectedRange[idx];
            }
        }

        void EnsureScratchBuffers(int pixelCount)
        {
            if (projectedRange.Length != pixelCount)
            {
                projectedRange = new float[pixelCount];
                Array.Fill(projectedRange, float.PositiveInfinity);
                bestPredictedRange = new float[pixelCount];
                Array.Fill(bestPredictedRange, float.PositiveInfinity);
                absInlierDeltas = new float[pixelCount];
                signedInlierDeltas = new float[pixelCount];
                touchedPixels = new int[pixelCount];
                touchedCount = 0;
            }
        }

        static float ComputeMedian(float[] values, int count)
        {
            if (count <= 0) return float.PositiveInfinity;
            Array.Sort(values, 0, count);
            int mid = count / 2;
            return (count & 1) == 1
                ? values[mid]
                : 0.5f * (values[mid - 1] + values[mid]);
        }
    }
}
