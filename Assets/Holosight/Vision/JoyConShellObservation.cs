using System;
using UnityEngine;

namespace Holosight.Vision
{
    // A mask of the white exterior localizes the controller in the depth cloud.
    // Its principal axes constrain orientation without assigning either end or face an identity.
    internal sealed class JoyConShellObservation
    {
        public struct Estimate
        {
            public Vector3 Center;
            public Vector3 LongAxis;
            public Vector3 Normal;
            public float VisibleLength;
            public float VisibleWidth;
            public float PlaneRms;
            public int Samples;

            public bool Agrees(Vector3 position, Quaternion rotation)
            {
                Vector3 offset = position - Center;
                float along = Vector3.Dot(offset, LongAxis);
                float transverse = (offset - LongAxis * along).magnitude;
                float alongTolerance = Mathf.Max(.016f, (.108f - VisibleLength) * .58f + .008f);
                return transverse < .020f && Mathf.Abs(along) < alongTolerance &&
                    Mathf.Abs(Vector3.Dot(rotation * Vector3.up, LongAxis)) > .86f;
            }
        }

        int[] labels = Array.Empty<int>();
        int[] queue = Array.Empty<int>();
        Vector3[] points = Array.Empty<Vector3>();
        float[] distances = Array.Empty<float>();
        int[] sizes = Array.Empty<int>();

        public bool TryAssistRearDisplay(in RgbView left, in RgbView right, in DepthFrame depth,
            Vector3 position, ref Quaternion rotation)
        {
            Vector3 face = rotation * Vector3.forward;
            if (Vector3.Dot(face, position.normalized) > -.58f) return false;
            bool first = Measure(left, depth, out var shell) && ReliablePlane(shell);
            Estimate other = default;
            bool second = right.IsValid && Measure(right, depth, out other) && ReliablePlane(other);
            if (!first && !second) return false;
            if (second && (!first || other.PlaneRms + .00065f < shell.PlaneRms &&
                other.VisibleLength > shell.VisibleLength - .012f))
                shell = other;
            if (!shell.Agrees(position, rotation)) return false;

            Vector3 normal = Vector3.Dot(face, shell.Normal) >= 0 ? shell.Normal : -shell.Normal;
            float turn = Vector3.Angle(face, normal);
            if (turn < 1.2f || turn > 30f) return false;
            Vector3 up = rotation * Vector3.up;
            Vector3 axis = Vector3.Dot(up, shell.LongAxis) >= 0 ? shell.LongAxis : -shell.LongAxis;
            Quaternion aligned = Quaternion.LookRotation(normal, Vector3.Lerp(up, axis, .26f));
            float gain = Mathf.InverseLerp(1.2f, 12f, turn) * 0.48f;
            Quaternion candidate = Quaternion.RotateTowards(rotation, aligned, Mathf.Min(7.5f, gain * turn));

            var before = Matrix4x4.TRS(position, rotation, Vector3.one);
            var after = Matrix4x4.TRS(position, candidate, Vector3.one);
            if (JoyConLandmarkRegistration.SignatureError(left, after) >
                    JoyConLandmarkRegistration.SignatureError(left, before) + .09f ||
                right.IsValid && JoyConLandmarkRegistration.SignatureError(right, right.ViewFromLeft * after) >
                    JoyConLandmarkRegistration.SignatureError(right, right.ViewFromLeft * before) + .09f)
                return false;
            rotation = candidate;
            return true;
        }

        static bool ReliablePlane(in Estimate shell) => shell.Samples >= 28 &&
            shell.VisibleWidth >= .023f && shell.VisibleLength >= .065f && shell.PlaneRms < .0062f;

        public bool Measure(in RgbView view, in DepthFrame depth, out Estimate estimate)
        {
            estimate = default;
            if (!view.IsValid || !depth.IsValid) return false;
            int step = view.Width >= 480 ? 2 : 1;
            int width = view.Width / step, height = view.Height / step;
            int cells = width * height;
            if (labels.Length < cells)
            {
                labels = new int[cells];
                queue = new int[cells];
                sizes = new int[cells + 1];
            }
            for (int y = 0; y < height; y++)
            {
                int row = y * step * view.Width;
                for (int x = 0; x < width; x++)
                {
                    Color32 c = view.Pixels[row + x * step];
                    int high = Math.Max(c.r, Math.Max(c.g, c.b));
                    int low = Math.Min(c.r, Math.Min(c.g, c.b));
                    labels[y * width + x] = (c.r + 2 * c.g + c.b >= 448 && high - low <= 18) ? -1 : 0;
                }
            }

            int regions = 0;
            for (int i = 0; i < cells; i++)
            {
                if (labels[i] != -1) continue;
                int id = ++regions;
                queue[0] = i;
                labels[i] = id;
                int end = 1;
                for (int begin = 0; begin < end; begin++)
                {
                    int v = queue[begin], x = v % width;
                    if (x != 0) Enqueue(v - 1, id, ref end);
                    if (x + 1 != width) Enqueue(v + 1, id, ref end);
                    if (v >= width) Enqueue(v - width, id, ref end);
                    if (v + width < cells) Enqueue(v + width, id, ref end);
                }
                sizes[id] = end;
            }

            int depthCount = depth.Width * depth.Height;
            if (points.Length < depthCount)
            {
                points = new Vector3[depthCount];
                distances = new float[depthCount];
            }
            int minArea = Math.Max(42, cells / 800);
            for (int attempt = 0; attempt < 3; attempt++)
            {
                int region = 0, bestArea = minArea;
                for (int id = 1; id <= regions; id++)
                {
                    int area = sizes[id];
                    if (area > bestArea && area < cells / 4)
                    {
                        region = id;
                        bestArea = area;
                    }
                }
                if (region == 0) return false;
                sizes[region] = 0;
                if (FitRegion(view, depth, width, height, step, region, out estimate)) return true;
            }
            return false;
        }

        bool FitRegion(in RgbView view, in DepthFrame depth, int width, int height, int step, int region,
            out Estimate estimate)
        {
            estimate = default;
            int count = 0;
            for (int y = 0; y < depth.Height; y++)
            for (int x = 0; x < depth.Width; x++)
            {
                float range = depth.RangeMeters[y * depth.Width + x];
                if (!(range > .08f && range < 1.5f)) continue;
                Vector3 ray = new Vector3((x - depth.Cx) / depth.Fx, (y - depth.Cy) / depth.Fy, 1f);
                Vector3 p = depth.DepthToRgb.MultiplyPoint3x4(ray.normalized * range);
                Vector3 cameraPoint = view.ViewFromLeft.MultiplyPoint3x4(p);
                if (cameraPoint.z <= .08f) continue;
                int u = Mathf.RoundToInt((view.Fx * cameraPoint.x / cameraPoint.z + view.Cx) / step);
                int v = Mathf.RoundToInt((view.Fy * cameraPoint.y / cameraPoint.z + view.Cy) / step);
                if ((uint)u >= width || (uint)v >= height || labels[v * width + u] != region) continue;
                points[count] = p;
                distances[count++] = p.z;
            }
            if (count < 8) return false;
            Array.Sort(distances, 0, count);
            float median = distances[count / 2];
            Vector3 center = Vector3.zero;
            int kept = 0;
            for (int i = 0; i < count; i++)
            {
                Vector3 p = points[i];
                if (Mathf.Abs(p.z - median) > .052f) continue;
                points[kept++] = p;
                center += p;
            }
            if (kept < 8) return false;
            center /= kept;
            var covariance = Matrix4x4.zero;
            for (int i = 0; i < kept; i++)
            {
                Vector3 d = (points[i] - center) * 1000f;
                covariance.m00 += d.x * d.x;
                covariance.m01 += d.x * d.y;
                covariance.m02 += d.x * d.z;
                covariance.m11 += d.y * d.y;
                covariance.m12 += d.y * d.z;
                covariance.m22 += d.z * d.z;
            }
            covariance.m10 = covariance.m01;
            covariance.m20 = covariance.m02;
            covariance.m21 = covariance.m12;
            Vector3 axis = covariance.m00 >= covariance.m11 && covariance.m00 >= covariance.m22 ? Vector3.right
                : covariance.m11 >= covariance.m22 ? Vector3.up : Vector3.forward;
            for (int i = 0; i < 12; i++) axis = covariance.MultiplyVector(axis).normalized;
            Vector3 shortAxis = Vector3.Cross(axis, Mathf.Abs(axis.z) < .7f ? Vector3.forward : Vector3.right).normalized;
            for (int i = 0; i < 9; i++)
            {
                Vector3 v = covariance.MultiplyVector(shortAxis);
                shortAxis = (v - axis * Vector3.Dot(v, axis)).normalized;
            }
            Vector3 normal = Vector3.Cross(axis, shortAxis).normalized;
            if (normal.sqrMagnitude < .9f) return false;
            float min = float.PositiveInfinity, max = float.NegativeInfinity;
            float shortMin = min, shortMax = max;
            float planeError = 0f;
            for (int i = 0; i < kept; i++)
            {
                Vector3 d = points[i] - center;
                float along = Vector3.Dot(d, axis), across = Vector3.Dot(d, shortAxis);
                float perpendicular = Vector3.Dot(d, normal);
                planeError += perpendicular * perpendicular;
                min = Mathf.Min(min, along);
                max = Mathf.Max(max, along);
                shortMin = Mathf.Min(shortMin, across);
                shortMax = Mathf.Max(shortMax, across);
            }
            float length = max - min, width3D = shortMax - shortMin;
            if (length < .035f || length > .122f || width3D > .065f) return false;
            estimate = new Estimate
            {
                Center = center + axis * (.5f * (min + max)) + center.normalized * .005f,
                LongAxis = axis,
                Normal = normal,
                VisibleLength = length,
                VisibleWidth = width3D,
                PlaneRms = Mathf.Sqrt(planeError / kept),
                Samples = kept
            };
            return true;
        }

        void Enqueue(int index, int region, ref int end)
        {
            if (labels[index] != -1) return;
            labels[index] = region;
            queue[end++] = index;
        }
    }
}
