using UnityEngine;

namespace Holosight.Vision
{
    /// <summary>
    /// Encapsulates all target-specific physical scales, geometric thresholds, and optional
    /// appearance/landmark plugins so core RGB-D trackers remain target-agnostic.
    /// </summary>
    public sealed class TrackingTargetProfile
    {
        public string TargetId = "Generic";

        /// <summary>Scale multiplier converting scene/workbench units to metric metres (1.0 if already metric).</summary>
        public float ScaleToMeters = 1f;

        /// <summary>Approximate longest physical dimension of the target in metres.</summary>
        public float NominalLengthMeters = 0.10f;

        /// <summary>Approximate transverse width of the target in metres.</summary>
        public float NominalWidthMeters = 0.035f;

        /// <summary>Normalization radius in metres used by NOCS neural models.</summary>
        public float NocsScaleMeters = 0.06f;

        // Optional shell PCA thresholds (only used when ShellObserver != null)
        public int ShellMinAxisSamples = 14;
        public float ShellMinAxisLengthMeters = 0.050f;
        public int ShellMinPlaneSamples = 28;
        public float ShellMinPlaneWidthMeters = 0.023f;
        public float ShellMinPlaneLengthMeters = 0.065f;
        public float ShellMaxPlaneRmsMeters = 0.0062f;
        public float ShellCenterAgreementMeters = 0.045f;
        public float ShellSecondViewMinLengthMeters = 0.086f;

        public ITargetPixelClassifier PixelClassifier = new GenericNeutralPixelClassifier();
        public ITargetFeatureRefiner FeatureRefiner;
        public ITargetShellObserver ShellObserver;

        public float MetersToSceneScale => ScaleToMeters > 1e-6f ? 1f / ScaleToMeters : 1f;

        /// <summary>
        /// Creates a clean target-agnostic profile for any new rigid CAD object.
        /// Uses NN masks + depth + CAD silhouette refinement without any Joy-Con specific logic.
        /// </summary>
        public static TrackingTargetProfile CreateGeneric(
            string targetId,
            float nominalLengthMeters,
            float nominalWidthMeters,
            float scaleToMeters = 1f,
            ITargetPixelClassifier pixelClassifier = null)
        {
            float length = Mathf.Max(0.01f, nominalLengthMeters);
            float width = Mathf.Max(0.005f, nominalWidthMeters);
            return new TrackingTargetProfile
            {
                TargetId = string.IsNullOrEmpty(targetId) ? "Generic" : targetId,
                ScaleToMeters = scaleToMeters > 1e-6f ? scaleToMeters : 1f,
                NominalLengthMeters = length,
                NominalWidthMeters = width,
                NocsScaleMeters = length * 0.55f,
                ShellMinAxisLengthMeters = length * 0.46f,
                ShellMinPlaneWidthMeters = width * 0.65f,
                ShellMinPlaneLengthMeters = length * 0.60f,
                ShellCenterAgreementMeters = length * 0.42f,
                ShellSecondViewMinLengthMeters = length * 0.80f,
                PixelClassifier = pixelClassifier ?? new GenericNeutralPixelClassifier(),
                FeatureRefiner = null,
                ShellObserver = null,
            };
        }
    }
}
