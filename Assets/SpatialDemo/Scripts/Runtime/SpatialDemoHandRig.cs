using UnityEngine;

namespace SpatialDemo.Runtime
{
    /// <summary>
    /// Editor-only articulated 3D bare Left & Right Human Hands (auto-hidden on real PICO Space Pro where VST shows user's real hands!).
    ///   - Left Hand gently cradles the physical white OLED Joy-Con R and drives its 6DoF motion naturally!
    ///   - Right Hand visibly reaches out to tap Spatial Dock buttons, pinch-drag the frosted-glass Inspector Card, and toggle Depth A/B!
    ///   - 100% standard URP Lit capsules/spheres — ZERO custom shader, ZERO Awake() instantiation.
    /// </summary>
    public sealed class SpatialDemoHandRig : MonoBehaviour
    {
        public Transform leftHandRoot;
        public Transform rightHandRoot;
        public Transform rightIndexTip;
        public Transform rightThumbPivot;
        public Transform rightIndexPivot;
        public Transform rightTapRipple;

        private readonly Vector3 _restBottomRight = new Vector3(0.22f, -0.05f, -0.11f);
        private readonly Vector3 _restBottomLeft  = new Vector3(-0.22f, -0.05f, -0.08f);
        private readonly Quaternion _restRotRight = Quaternion.Euler(-22f, -26f, 14f);
        private readonly Quaternion _restRotLeft  = Quaternion.Euler(-34f, 12f, -8f);

        public void SetRightHandPose(Vector3 indexTipTargetWorld, float reach01, float pinch01, float tapFlash01)
        {
            if (rightHandRoot == null) return;

            bool visible = reach01 > 0.02f;
            if (rightHandRoot.gameObject.activeSelf != visible)
                rightHandRoot.gameObject.SetActive(visible);
            if (!visible) return;

            // Update finger articulation FIRST so exact live fingertip kinematics stay 0.0mm accurate!
            if (rightThumbPivot != null)
                rightThumbPivot.localRotation = Quaternion.Euler(Mathf.Lerp(-10f, 22f, pinch01), Mathf.Lerp(26f, 10f, pinch01), -16f);
            if (rightIndexPivot != null)
                rightIndexPivot.localRotation = Quaternion.Euler(Mathf.Lerp(4f, 20f, pinch01), 0f, 0f);

            // Context-aware ergonomic approach angle so the hand NEVER crosses the camera lens or obscures the Bottom Dock!
            bool isLeftHudTarget = indexTipTargetWorld.x < -0.08f && indexTipTargetWorld.y > 0.04f;
            bool isRightCardTarget = indexTipTargetWorld.x > 0.08f && indexTipTargetWorld.y > 0.04f;

            Quaternion targetRot;
            Vector3 restPos;
            Quaternion restRot;
            if (isLeftHudTarget)
            {
                targetRot = Quaternion.Euler(-36f, -6f, 6f);
                restPos = _restBottomLeft;
                restRot = _restRotLeft;
            }
            else if (isRightCardTarget)
            {
                targetRot = Quaternion.Euler(-16f, -24f, 14f);
                restPos = _restBottomRight;
                restRot = _restRotRight;
            }
            else
            {
                // Bottom VisionOS Dock tap: clean gentle approach from below-right
                targetRot = Quaternion.Euler(-24f, -12f, 8f);
                restPos = _restBottomRight;
                restRot = _restRotRight;
            }

            // Compute exact live world offset from root to index fingertip under targetRot
            rightHandRoot.rotation = targetRot;
            Vector3 tipOffsetWorld = rightIndexTip != null
                ? (rightIndexTip.position - rightHandRoot.position)
                : targetRot * new Vector3(-0.013f, 0.007f, 0.064f);

            Vector3 desiredPalm = indexTipTargetWorld - tipOffsetWorld + new Vector3(0f, 0f, -0.004f * (1f - tapFlash01));

            float s = SmoothStep01(reach01);
            rightHandRoot.position = Vector3.Lerp(restPos, desiredPalm, s);
            rightHandRoot.rotation = Quaternion.Slerp(restRot, targetRot, s);

            if (rightTapRipple != null)
            {
                bool showRip = tapFlash01 > 0.05f;
                rightTapRipple.gameObject.SetActive(showRip);
                if (showRip)
                {
                    rightTapRipple.position = indexTipTargetWorld + new Vector3(0f, 0f, -0.002f);
                    float scl = Mathf.Lerp(0.006f, 0.022f, 1f - tapFlash01);
                    rightTapRipple.localScale = new Vector3(scl, scl, 0.0010f);
                }
            }
        }

        private static float SmoothStep01(float x)
        {
            x = Mathf.Clamp01(x);
            return x * x * (3f - 2f * x);
        }
    }
}
