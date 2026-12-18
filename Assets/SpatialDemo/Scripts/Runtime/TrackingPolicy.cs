using UnityEngine;

namespace SpatialDemo.Runtime
{
    public static class TrackingPolicy
    {
        public const double MaxAge = .18;
        public const double LossTimeout = .45;
        public static bool DepthFresh(double now, double rgb, double depth) =>
            depth > 0 && now >= depth && now - depth <= MaxAge && System.Math.Abs(rgb - depth) <= .06;

        public static bool HeadReady(Pose head, bool initialized)
        {
            float norm = Quaternion.Dot(head.rotation, head.rotation);
            return norm > .98f && norm < 1.02f && head.position.sqrMagnitude < float.MaxValue &&
                (initialized || head.position.sqrMagnitude > 1e-8f ||
                 Quaternion.Angle(head.rotation, Quaternion.identity) > .01f);
        }

        public static bool Consume(long id, double submitted, double now, ref long previous)
        {
            if (id <= previous || now < submitted || now - submitted > MaxAge) return false;
            previous = id;
            return true;
        }

        public static int SampleIndex(int i, int total, int target) =>
            (2 * i + 1) * total / (2 * target);

        public static float AreaZ(float fx, float fy, int pixels) =>
            Mathf.Clamp(Mathf.Sqrt(fx * fy * .0036f / Mathf.Max(40f, pixels)), .18f, 1.15f);

        public static bool PlausibleDepth(float z, float area) =>
            z >= .16f && z <= 1.45f && z >= area * .62f && z <= area * 1.48f;

        public static bool ValidBlob(int count, int inliers, float error) =>
            count >= 180 && inliers >= 80 && error <= 8.5f && (count <= 3400 || error <= 7.5f);

        public static float BlendZ(float area, float depth, bool useDepth) =>
            useDepth ? Mathf.Lerp(area, depth, .72f) : area;
    }

    // A rejected observation is never used as a warm-start. A second independent
    // exposure can confirm a fast move even when the original prediction is far away.
    public sealed class ObservationGate
    {
        private bool _pending;
        private Pose _suspect;
        private double _pendingAt;
        public double LastAccepted { get; private set; } = double.NegativeInfinity;
        public bool Expired(double now) => now - LastAccepted > TrackingPolicy.LossTimeout;

        public void Reset()
        {
            LastAccepted = double.NegativeInfinity;
            _pending = false;
        }

        public bool Accept(double now, Pose observed, Pose previous, Vector3 lastStep,
            float dt, bool hasPrior, out bool relocalized)
        {
            relocalized = false;
            if (!TrackingPolicy.HeadReady(observed, true)) return false;
            if (hasPrior)
            {
                float limit = Mathf.Clamp(.035f + lastStep.magnitude * .7f + Mathf.Max(0, dt - .04f) * .25f, .035f, .060f);
                if (Vector3.Distance(previous.position, observed.position) > limit ||
                    Quaternion.Angle(previous.rotation, observed.rotation) > 45f)
                {
                    if (!_pending || now - _pendingAt > .20 ||
                        Vector3.Distance(observed.position, _suspect.position) > .12f ||
                        Quaternion.Angle(observed.rotation, _suspect.rotation) > 55f)
                    {
                        _pending = true;
                        _pendingAt = now;
                        _suspect = observed;
                        return false;
                    }
                    relocalized = true;
                }
            }
            LastAccepted = now;
            _pending = false;
            return true;
        }
    }
}
