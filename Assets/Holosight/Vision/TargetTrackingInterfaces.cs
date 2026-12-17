using UnityEngine;

namespace Holosight.Vision
{
    /// <summary>
    /// Target-agnostic geometric summary of an observed exterior shell in camera metric space.
    /// </summary>
    public struct ShellObservationEstimate
    {
        public Vector3 Center;
        public Vector3 LongAxis;
        public Vector3 Normal;
        public float VisibleLength;
        public float VisibleWidth;
        public float PlaneRms;
        public int Samples;

        public bool Agrees(Vector3 position, Quaternion rotation, float nominalLengthMeters = 0.108f)
        {
            Vector3 offset = position - Center;
            float along = Vector3.Dot(offset, LongAxis);
            float transverse = (offset - LongAxis * along).magnitude;
            float alongTolerance = Mathf.Max(0.016f, (nominalLengthMeters - VisibleLength) * 0.58f + 0.008f);
            return transverse < 0.020f && Mathf.Abs(along) < alongTolerance &&
                Mathf.Abs(Vector3.Dot(rotation * Vector3.up, LongAxis)) > 0.86f;
        }
    }

    /// <summary>
    /// Classifies RGB pixels into semantic labels: 0=background, 1=primary shell, 2=detail/dark feature, 3=foreground occluder.
    /// When an external NN segmentation mask is supplied, this serves only as a fallback.
    /// </summary>
    public interface ITargetPixelClassifier
    {
        byte ClassifyRgb(Color32 c);
        bool IsForegroundOccluder(Color32 c);
    }

    /// <summary>
    /// Optional target-specific 2D/3D fiducial or contour refinement (e.g. buttons, screws, known shell rims).
    /// Generic objects using NN + depth + silhouette refinement can omit this (null).
    /// </summary>
    public interface ITargetFeatureRefiner
    {
        bool UsedRearOutline { get; }
        float ImageSupport { get; }
        float SignatureError(in RgbView view, in Matrix4x4 rig);
        bool Refine(in RgbView left, in RgbView right, float scale, ref Vector3 position,
            ref Quaternion rotation, out int landmarkCount, out float reprojection, bool acceptAlreadyAligned = false);
    }

    /// <summary>
    /// Optional target-specific exterior shell PCA observer for blind geometric recovery.
    /// Generic objects relying on NN initialization + depth refinement can omit this (null).
    /// </summary>
    public interface ITargetShellObserver
    {
        bool Measure(in RgbView view, in DepthFrame depth, out ShellObservationEstimate estimate);
        bool TryAssistRearDisplay(in RgbView left, in RgbView right, in DepthFrame depth,
            Vector3 position, ref Quaternion rotation);
    }

    /// <summary>
    /// Fallback neutral pixel classifier for generic targets when no external NN segmentation mask is active.
    /// </summary>
    public sealed class GenericNeutralPixelClassifier : ITargetPixelClassifier
    {
        public bool IsForegroundOccluder(Color32 c) => false;

        public byte ClassifyRgb(Color32 c)
        {
            int max = c.r > c.g ? (c.r > c.b ? c.r : c.b) : (c.g > c.b ? c.g : c.b);
            int min = c.r < c.g ? (c.r < c.b ? c.r : c.b) : (c.g < c.b ? c.g : c.b);
            int light = (c.r + (c.g << 1) + c.b) >> 2;
            if (max - min <= 20 && light >= 90) return 1;
            if (light <= 55) return 2;
            return 0;
        }
    }
}
