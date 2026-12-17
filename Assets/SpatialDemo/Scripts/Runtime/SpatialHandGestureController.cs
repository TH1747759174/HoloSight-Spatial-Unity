using System.Collections.Generic;
using UnityEngine;
#if XR_HANDS
using UnityEngine.XR.Hands;
#endif

namespace SpatialDemo.Runtime
{
    /// <summary>
    /// 26-Joint Bare-Hand Custom Gesture Recognizer for PICO OS 6.3 Spatial Mode (XR_HANDS):
    /// Strictly orthogonal to PICO OS system Index-Pinch and holding a Joy-Con/screwdriver:
    ///   1) Two-Hand Pinch-Spread (when not grabbing a UI card or 3D specimen) -> Continuous 7-Layer CAD Exploded Spread
    ///   2) Open Palm Facing HMD hold (0.40s + 3D charge ring) -> Wake Voice Listening (hands-free!)
    ///   3) Middle-Finger + Thumb Pinch hold (0.35s, Index extended!) -> Toggle High-Risk SL/SR Ribbon Shield
    /// </summary>
    public class SpatialHandGestureController : MonoBehaviour
    {
        [Header("Wiring")]
        public SpatialCommandBus commandBus;
        public Transform gestureChargeRing;
        public Renderer gestureChargeRingRenderer;

        [Header("Anti-Misfire Thresholds")]
        public float palmHoldSeconds = 0.40f;
        public float middlePinchHoldSeconds = 0.35f;
        public float gestureCooldownSeconds = 1.20f;
        public float spreadMinHandDist = 0.14f;
        public float spreadMaxHandDist = 0.44f;

        public bool IsTwoHandSpreading { get; private set; }
        public float ActiveCharge01 { get; private set; }
        public string ActiveGestureHint { get; private set; } = string.Empty;

#if XR_HANDS
        private XRHandSubsystem _xrHands;
#endif
        private float _palmHoldTimer;
        private float _middlePinchTimer;
        private float _cooldownUntil;
        private bool _spreadLatched;
        private float _lastSentSpread = -1f;
        private Material _ringMat;

        private void Awake()
        {
            if (gestureChargeRingRenderer != null)
                _ringMat = gestureChargeRingRenderer.sharedMaterial;
            SetRingVisible(false, Vector3.zero, Quaternion.identity, 0f, Color.cyan);
        }

        public void TickGestures(float dt, Pose hmdPose, bool suppressCustomGestures)
        {
            if (suppressCustomGestures)
            {
                ResetChargeState();
                return;
            }

#if XR_HANDS
            if (_xrHands == null)
            {
                var list = new List<XRHandSubsystem>(1);
                SubsystemManager.GetSubsystems(list);
                if (list.Count > 0) _xrHands = list[0];
            }

            if (_xrHands == null || !_xrHands.running)
            {
                ResetChargeState();
                return;
            }

            bool leftOk  = _xrHands.leftHand.isTracked;
            bool rightOk = _xrHands.rightHand.isTracked;

            // =========================================================================
            // GESTURE 1: Two-Hand Index+Thumb Pinch-Spread -> Continuous 7-Layer CAD Exploded View!
            // =========================================================================
            if (leftOk && rightOk &&
                TryGetPinchDist(_xrHands.leftHand, XRHandJointID.IndexTip, out float lPinch, out Vector3 lPos) &&
                TryGetPinchDist(_xrHands.rightHand, XRHandJointID.IndexTip, out float rPinch, out Vector3 rPos))
            {
                bool bothPinching = lPinch < 0.028f && rPinch < 0.028f;
                if (bothPinching)
                {
                    float handSpan = Vector3.Distance(lPos, rPos);
                    if (!_spreadLatched && handSpan > 0.11f && handSpan < 0.55f)
                        _spreadLatched = true;

                    if (_spreadLatched)
                    {
                        IsTwoHandSpreading = true;
                        float spread01 = Mathf.Clamp01(Mathf.InverseLerp(spreadMinHandDist, spreadMaxHandDist, handSpan));
                        if (Mathf.Abs(spread01 - _lastSentSpread) > 0.015f)
                        {
                            _lastSentSpread = spread01;
                            int pct = Mathf.RoundToInt(spread01 * 100f);
                            commandBus?.Dispatch(new SpatialCommand
                            {
                                kind = SpatialCommandKind.SetExplodedSpread,
                                source = SpatialCommandSource.HandGesture,
                                floatArg = spread01,
                                label = spread01 > 0.14f
                                    ? $"双手平拉手势 · 7 层工业拆解 ({pct}%)"
                                    : "双手合拢手势 · 回归原位透视"
                            });
                        }
                        Vector3 mid = (lPos + rPos) * 0.5f;
                        SetRingVisible(true, mid, hmdPose.rotation, Mathf.Max(0.25f, spread01), new Color(0.22f, 0.94f, 0.80f, 0.88f));
                        ActiveCharge01 = spread01;
                        ActiveGestureHint = "双手平拉拆解";
                        _palmHoldTimer = 0f;
                        _middlePinchTimer = 0f;
                        return;
                    }
                }
                else
                {
                    _spreadLatched = false;
                    IsTwoHandSpreading = false;
                }
            }
            else
            {
                _spreadLatched = false;
                IsTwoHandSpreading = false;
            }

            if (Time.unscaledTime < _cooldownUntil)
            {
                SetRingVisible(false, Vector3.zero, Quaternion.identity, 0f, Color.cyan);
                ActiveCharge01 = 0f;
                return;
            }

            // =========================================================================
            // GESTURE 2: Open Palm Facing HMD (0.40s hold) -> Wake Hands-Free Voice Listening!
            // =========================================================================
            bool palmTriggered = false;
            Vector3 palmRingPos = Vector3.zero;
            if ((rightOk && IsOpenPalmFacingHmd(_xrHands.rightHand, hmdPose, out palmRingPos)) ||
                (leftOk  && IsOpenPalmFacingHmd(_xrHands.leftHand,  hmdPose, out palmRingPos)))
            {
                _palmHoldTimer += dt;
                _middlePinchTimer = 0f;
                float u = Mathf.Clamp01(_palmHoldTimer / Mathf.Max(0.1f, palmHoldSeconds));
                ActiveCharge01 = u;
                ActiveGestureHint = "翻掌唤醒语音";
                SetRingVisible(true, palmRingPos, hmdPose.rotation, u, new Color(0.32f, 0.78f, 1.00f, 0.92f));
                if (_palmHoldTimer >= palmHoldSeconds)
                {
                    _palmHoldTimer = 0f;
                    _cooldownUntil = Time.unscaledTime + gestureCooldownSeconds;
                    SetRingVisible(false, Vector3.zero, Quaternion.identity, 0f, Color.cyan);
                    commandBus?.Dispatch(new SpatialCommand
                    {
                        kind = SpatialCommandKind.ToggleVoiceListening,
                        source = SpatialCommandSource.HandGesture,
                        boolArg = 1,
                        label = "翻掌手势确认 · 开启语音聆听 (6秒)"
                    });
                    palmTriggered = true;
                }
                if (!palmTriggered) return;
            }
            else
            {
                _palmHoldTimer = Mathf.Max(0f, _palmHoldTimer - dt * 2.5f);
            }

            // =========================================================================
            // GESTURE 3: Middle-Finger + Thumb Pinch (Index open! 0.35s) -> Toggle High-Risk Ribbon Shield!
            // =========================================================================
            Vector3 midPos = Vector3.zero;
            if ((rightOk && IsMiddlePinchExclusive(_xrHands.rightHand, out midPos)) ||
                (leftOk  && IsMiddlePinchExclusive(_xrHands.leftHand,  out midPos)))
            {
                _middlePinchTimer += dt;
                float u = Mathf.Clamp01(_middlePinchTimer / Mathf.Max(0.1f, middlePinchHoldSeconds));
                ActiveCharge01 = u;
                ActiveGestureHint = "中指捏合 · 高危预警";
                SetRingVisible(true, midPos + Vector3.up * 0.025f, hmdPose.rotation, u, new Color(1.00f, 0.38f, 0.24f, 0.94f));
                if (_middlePinchTimer >= middlePinchHoldSeconds)
                {
                    _middlePinchTimer = 0f;
                    _cooldownUntil = Time.unscaledTime + gestureCooldownSeconds;
                    SetRingVisible(false, Vector3.zero, Quaternion.identity, 0f, Color.cyan);
                    commandBus?.Dispatch(new SpatialCommand
                    {
                        kind = SpatialCommandKind.ToggleHighRiskRibbons,
                        source = SpatialCommandSource.HandGesture,
                        boolArg = -1,
                        label = "中指捏合手势 · 切换高危排线防护"
                    });
                }
                return;
            }
            else
            {
                _middlePinchTimer = Mathf.Max(0f, _middlePinchTimer - dt * 2.5f);
            }
#endif
            ResetChargeState();
        }

        /// <summary>
        /// Allows Editor / Emulator showcase to visualize the 3D Gesture Charge Ring cleanly during verification.
        /// </summary>
        public void ShowPreviewChargeRing(bool visible, Vector3 worldPos, Quaternion rot, float charge01, Color col)
        {
            SetRingVisible(visible, worldPos, rot, charge01, col);
        }

        private void ResetChargeState()
        {
            IsTwoHandSpreading = false;
            _spreadLatched = false;
            _palmHoldTimer = 0f;
            _middlePinchTimer = 0f;
            ActiveCharge01 = 0f;
            ActiveGestureHint = string.Empty;
            SetRingVisible(false, Vector3.zero, Quaternion.identity, 0f, Color.cyan);
        }

        private void SetRingVisible(bool visible, Vector3 pos, Quaternion rot, float charge01, Color col)
        {
            if (gestureChargeRing == null) return;
            float scl = Mathf.Lerp(0.018f, 0.048f, Mathf.Clamp01(charge01));
            if (Application.isEditor)
            {
                if (gestureChargeRing.gameObject.activeSelf != visible) gestureChargeRing.gameObject.SetActive(visible);
                if (visible)
                {
                    gestureChargeRing.SetPositionAndRotation(pos, rot);
                    gestureChargeRing.localScale = Vector3.one * scl;
                }
            }
            else
            {
                if (!gestureChargeRing.gameObject.activeSelf) gestureChargeRing.gameObject.SetActive(true);
                if (visible) gestureChargeRing.SetPositionAndRotation(pos, rot);
                gestureChargeRing.localScale = visible ? (Vector3.one * scl) : Vector3.zero;
            }

            if (visible && _ringMat != null)
            {
                if (_ringMat.HasProperty("_BaseColor")) _ringMat.SetColor("_BaseColor", col);
                else _ringMat.color = col;
            }
        }

#if XR_HANDS
        private static bool TryGetPinchDist(XRHand hand, XRHandJointID fingerTip, out float dist, out Vector3 midPos)
        {
            dist = 999f;
            midPos = Vector3.zero;
            if (!hand.GetJoint(XRHandJointID.ThumbTip).TryGetPose(out Pose thumb)) return false;
            if (!hand.GetJoint(fingerTip).TryGetPose(out Pose tip)) return false;
            dist = Vector3.Distance(thumb.position, tip.position);
            midPos = (thumb.position + tip.position) * 0.5f;
            return true;
        }

        private static bool IsOpenPalmFacingHmd(XRHand hand, Pose hmd, out Vector3 ringPos)
        {
            ringPos = Vector3.zero;
            if (!hand.GetJoint(XRHandJointID.Palm).TryGetPose(out Pose palm)) return false;
            if (!hand.GetJoint(XRHandJointID.IndexTip).TryGetPose(out Pose idx)) return false;
            if (!hand.GetJoint(XRHandJointID.MiddleTip).TryGetPose(out Pose mid)) return false;
            if (!hand.GetJoint(XRHandJointID.RingTip).TryGetPose(out Pose ring)) return false;

            // Open hand check: fingers extended away from palm (>= 7.5cm)
            if (Vector3.Distance(palm.position, idx.position) < 0.075f) return false;
            if (Vector3.Distance(palm.position, mid.position) < 0.080f) return false;
            if (Vector3.Distance(palm.position, ring.position) < 0.070f) return false;

            // Palm normal (-up in OpenXR XRHand palm convention) facing HMD eyes
            Vector3 toHmd = (hmd.position - palm.position).normalized;
            Vector3 palmNormal = -(palm.rotation * Vector3.up);
            float facing = Vector3.Dot(palmNormal, toHmd);
            if (facing < 0.72f) return false;

            // Comfort distance gate (20cm..75cm in front of head)
            float d = Vector3.Distance(hmd.position, palm.position);
            if (d < 0.20f || d > 0.75f) return false;

            ringPos = palm.position + palmNormal * 0.045f;
            return true;
        }

        private static bool IsMiddlePinchExclusive(XRHand hand, out Vector3 midPos)
        {
            midPos = Vector3.zero;
            if (!TryGetPinchDist(hand, XRHandJointID.MiddleTip, out float mDist, out midPos)) return false;
            if (!TryGetPinchDist(hand, XRHandJointID.IndexTip, out float iDist, out _)) return false;
            // Strictly require MiddleTip touching ThumbTip (<2.2cm) WHILE IndexTip stays open (>4.2cm)!
            return mDist < 0.022f && iDist > 0.042f;
        }
#endif
    }
}
