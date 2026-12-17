using UnityEngine;

namespace Holosight.Vision.Targets
{
    /// <summary>
    /// HAC-016 (Right Joy-Con) specific pixel classifier: warm white housing (1),
    /// dark rail/buttons/trigger (2), and warm-tone foreground hand/board occluder (3).
    /// </summary>
    public sealed class Hac016PixelClassifier : ITargetPixelClassifier
    {
        public static bool IsSkinOccluder(Color32 c) =>
            c.r - c.b >= 14 && c.r > c.g + 5 && ((c.r + 2 * c.g + c.b) >> 2) >= 55;

        public bool IsForegroundOccluder(Color32 c) => IsSkinOccluder(c);

        public byte ClassifyRgb(Color32 c)
        {
            int max = c.r > c.g ? (c.r > c.b ? c.r : c.b) : (c.g > c.b ? c.g : c.b);
            int min = c.r < c.g ? (c.r < c.b ? c.r : c.b) : (c.g < c.b ? c.g : c.b);
            int chroma = max - min;
            int light = (c.r + (c.g << 1) + c.b) >> 2;

            if (c.b - c.r >= 7 && c.g > c.r + 2)
                return 0;
            if (IsSkinOccluder(c))
                return 3;
            if (light >= 78 && chroma <= 16)
                return 1;
            if (light <= 60 && chroma <= 13)
                return 2;
            return 0;
        }
    }

    internal sealed class Hac016FeatureRefiner : ITargetFeatureRefiner
    {
        readonly JoyConLandmarkRegistration landmarks = new();

        public bool UsedRearOutline => landmarks.UsedRearOutline;
        public float ImageSupport => landmarks.ImageSupport;

        public float SignatureError(in RgbView view, in Matrix4x4 rig) =>
            JoyConLandmarkRegistration.SignatureError(view, rig);

        public bool Refine(in RgbView left, in RgbView right, float scale, ref Vector3 position,
            ref Quaternion rotation, out int landmarkCount, out float reprojection, bool acceptAlreadyAligned = false) =>
            landmarks.Refine(left, right, scale, ref position, ref rotation, out landmarkCount, out reprojection, acceptAlreadyAligned);
    }

    internal sealed class Hac016ShellObserver : ITargetShellObserver
    {
        readonly JoyConShellObservation shell = new();

        public bool Measure(in RgbView view, in DepthFrame depth, out ShellObservationEstimate estimate)
        {
            if (!shell.Measure(view, depth, out var raw))
            {
                estimate = default;
                return false;
            }
            estimate = new ShellObservationEstimate
            {
                Center = raw.Center,
                LongAxis = raw.LongAxis,
                Normal = raw.Normal,
                VisibleLength = raw.VisibleLength,
                VisibleWidth = raw.VisibleWidth,
                PlaneRms = raw.PlaneRms,
                Samples = raw.Samples,
            };
            return true;
        }

        public bool TryAssistRearDisplay(in RgbView left, in RgbView right, in DepthFrame depth,
            Vector3 position, ref Quaternion rotation) =>
            shell.TryAssistRearDisplay(left, right, depth, position, ref rotation);
    }

    /// <summary>
    /// Factory for the HAC-016 Right Joy-Con target profile.
    /// Keeps all Joy-Con specific dimensions, colors, landmarks, and white-shell PCA isolated here.
    /// </summary>
    public static class Hac016TargetProfile
    {
        public const float WorkbenchScale = 3.2f;

        public static TrackingTargetProfile Create() => new()
        {
            TargetId = "HAC-016",
            ScaleToMeters = 1f / WorkbenchScale,
            NominalLengthMeters = 0.108f,
            NominalWidthMeters = 0.035f,
            NocsScaleMeters = 0.06f,
            ShellMinAxisSamples = 14,
            ShellMinAxisLengthMeters = 0.050f,
            ShellMinPlaneSamples = 28,
            ShellMinPlaneWidthMeters = 0.023f,
            ShellMinPlaneLengthMeters = 0.065f,
            ShellMaxPlaneRmsMeters = 0.0062f,
            ShellCenterAgreementMeters = 0.045f,
            ShellSecondViewMinLengthMeters = 0.086f,
            PixelClassifier = new Hac016PixelClassifier(),
            FeatureRefiner = new Hac016FeatureRefiner(),
            ShellObserver = new Hac016ShellObserver(),
        };
    }
}
