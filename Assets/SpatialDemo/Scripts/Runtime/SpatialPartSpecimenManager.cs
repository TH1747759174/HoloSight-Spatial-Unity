using System;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace SpatialDemo.Runtime
{
    /// <summary>
    /// 2D Window <-> 3D Volumetric Pull-Out Specimen System for PICO OS 6.3 Spatial Mode:
    ///   - All 4 real CAD hardware sub-assemblies (SL/SR Flex, 525mAh Battery, HAC-016 PCB, 6HLa Stick)
    ///     are pre-built at scene build time (ZERO runtime Instantiate, ZERO SetActive(false) collider crash!).
    ///   - Users can pinch-drag directly out of the Right Inspector part list (or summon by voice) to pull
    ///     a magnified 3D specimen into free air, spin 360°, two-hand pinch-scale (1.2x~3.6x), view its
    ///     quantum origin tether back to the Joy-Con slot, and magnetically snap or tap-return it home.
    /// </summary>
    public class SpatialPartSpecimenManager : MonoBehaviour
    {
        public enum SpecimenState
        {
            Hidden = 0,
            PullingFromUi,
            FloatingInspect,
            DraggingInAir,
            ReturningHome
        }

        [Header("Pre-Built 3D CAD Specimen Roots (0=SL/SR, 1=Battery, 2=HAC PCB, 3=6HLa Stick)")]
        public Transform specimensContainerRoot;
        public Transform[] specimenRoots;         // length 4
        public Collider[] specimenColliders;      // length 4 (direct 6DoF grab & two-hand zoom)

        [Header("Floating 3D Info Plaque & Return Button")]
        public Transform plaqueRoot;
        public TextMeshProUGUI plaqueTitleText;
        public TextMeshProUGUI plaqueSubText;
        public TextMeshProUGUI plaqueScaleText;
        public Image plaqueAccentDot;
        public Transform returnBtnRoot;
        public Image returnBtnBg;

        [Header("Quantum Origin Tether & Magnetic Snap-Back Halo")]
        public Transform tetherBar;
        public Transform tetherOriginDot;
        public Transform tetherTargetDot;
        public Transform snapHaloRing;
        public Renderer[] tetherRenderers;
        public Renderer snapHaloRenderer;

        [Header("Tuning")]
        public float defaultInspectScale = 1.48f;
        public float minInspectScale = 1.00f;
        public float maxInspectScale = 2.65f;
        public float magneticSnapDistance = 0.135f;

        public int ActivePartIndex { get; private set; } = -1;
        public SpecimenState State { get; private set; } = SpecimenState.Hidden;
        public float CurrentZoomScale => _inspectScale;
        public bool IsSpecimenActive => ActivePartIndex >= 0 && State != SpecimenState.Hidden;

        private static readonly string[] PartTitles =
        {
            "SL/SR 侧滑轨与双排线",
            "HAC-006 525mAh 锂电池",
            "HAC-016 双面主控板",
            "6HLa 高精密摇杆模组"
        };

        private static readonly string[] PartSubs =
        {
            "两条 90° 弯折软排线 · 开壳切勿生拉",
            "2-Pin 排插垂直向上撬起 · 禁用金属撬棒",
            "集成 5×ZIF 卡扣 · 蓝牙/Wi-Fi 射频核心",
            "2 颗十字螺丝 + 单 ZIF 软排即可无焊更换"
        };

        private static readonly Color[] PartAccents =
        {
            new Color(1.00f, 0.50f, 0.16f, 1f),
            new Color(0.32f, 0.68f, 1.00f, 1f),
            new Color(0.18f, 0.92f, 0.62f, 1f),
            new Color(0.68f, 0.88f, 1.00f, 1f)
        };

        // Approximate local anchor inside the Joy-Con for each of the 4 pulled parts
        private static readonly Vector3[] JoyConSlotLocalOffsets =
        {
            new Vector3(-0.015f,  0.002f,  0.000f), // 0: SL/SR rail
            new Vector3(-0.002f, -0.016f,  0.002f), // 1: Battery
            new Vector3( 0.002f,  0.008f, -0.002f), // 2: HAC PCB
            new Vector3( 0.004f, -0.002f, -0.004f)  // 3: 6HLa stick
        };

        // True CAD half-heights (meters at 1:1 scale) so Plaque & Return Pill NEVER clip any pulled part!
        private static readonly float[] PartHalfHeights = { 0.045f, 0.026f, 0.049f, 0.024f };

        private Vector3 _worldPos;
        private Quaternion _worldRot = Quaternion.identity;
        private Vector3 _targetHoverPos;
        private Quaternion _targetHoverRot = Quaternion.identity;
        private float _inspectScale = 1.48f;
        private float _popAnim;         // 0..1 spring scale
        private float _returnAnim;      // 0..1 return flight
        private Vector3 _returnStartPos;
        private Quaternion _returnStartRot;
        private float _returnStartScale;
        private bool _isInMagneticZone;
        private bool _autoGentleSpin = true;

        private Material _tetherMat;
        private Material _snapHaloMat;
        private Action _onReturnedCallback;

        public void Initialize(Action onReturnedCallback)
        {
            _onReturnedCallback = onReturnedCallback;
            if (tetherRenderers != null && tetherRenderers.Length > 0 && tetherRenderers[0] != null)
                _tetherMat = tetherRenderers[0].sharedMaterial;
            if (snapHaloRenderer != null)
                _snapHaloMat = snapHaloRenderer.sharedMaterial;

            HideAllImmediate();
        }

        private static void SetSpatialVisible(Transform tf, bool visible, Vector3 activeScale)
        {
            if (tf == null) return;
            if (Application.isEditor)
            {
                if (tf.gameObject.activeSelf != visible) tf.gameObject.SetActive(visible);
                if (visible) tf.localScale = activeScale;
            }
            else
            {
                // Keep all PICO SpatialAdapter collider roots active; collapse via scale=0 cleanly.
                if (!tf.gameObject.activeSelf) tf.gameObject.SetActive(true);
                tf.localScale = visible ? activeScale : Vector3.zero;
            }
        }

        public void HideAllImmediate()
        {
            ActivePartIndex = -1;
            State = SpecimenState.Hidden;
            _popAnim = 0f;
            _isInMagneticZone = false;
            if (specimenRoots != null)
            {
                for (int i = 0; i < specimenRoots.Length; i++)
                    SetSpatialVisible(specimenRoots[i], false, Vector3.one);
            }
            SetSpatialVisible(plaqueRoot, false, Vector3.one);
            SetSpatialVisible(returnBtnRoot, false, Vector3.one);
            SetSpatialVisible(tetherBar, false, Vector3.one);
            SetSpatialVisible(tetherOriginDot, false, Vector3.one);
            SetSpatialVisible(tetherTargetDot, false, Vector3.one);
            SetSpatialVisible(snapHaloRing, false, Vector3.one);
        }

        /// <summary>
        /// Triggered the instant the user pinches a part button on the Right Inspector UI and drags >= 2.5cm away!
        /// </summary>
        public void BeginPullOutFromUi(int partIdx, Vector3 startWorldPos, Quaternion camRot, float envScaleMul = 1f)
        {
            if (specimenRoots == null || partIdx < 0 || partIdx >= specimenRoots.Length || specimenRoots[partIdx] == null) return;

            HideUnusedSpecimens(partIdx);
            ActivePartIndex = partIdx;
            State = SpecimenState.PullingFromUi;
            _inspectScale = defaultInspectScale * envScaleMul;
            _popAnim = 0.22f;
            _worldPos = startWorldPos;
            _worldRot = camRot * Quaternion.Euler(8f, -18f, 0f);
            _targetHoverPos = startWorldPos;
            _targetHoverRot = _worldRot;
            _autoGentleSpin = false;
            _isInMagneticZone = false;
            ApplyPlaqueTexts(partIdx);
        }

        /// <summary>
        /// Triggered by Voice ("把主板拿出来") or Editor demo — smoothly flies the 3D specimen out of the UI button to eye-level inspection!
        /// </summary>
        public void SummonPartToUser(int partIdx, Vector3 fromButtonWorldPos, Vector3 targetWorldPos, Quaternion camRot, float envScaleMul = 1f)
        {
            if (specimenRoots == null || partIdx < 0 || partIdx >= specimenRoots.Length || specimenRoots[partIdx] == null) return;

            HideUnusedSpecimens(partIdx);
            ActivePartIndex = partIdx;
            State = SpecimenState.FloatingInspect;
            _inspectScale = defaultInspectScale * envScaleMul;
            _popAnim = 0.15f;
            _worldPos = fromButtonWorldPos;
            _targetHoverPos = targetWorldPos;
            _worldRot = camRot * Quaternion.Euler(12f, -22f, -4f);
            _targetHoverRot = _worldRot;
            _autoGentleSpin = true;
            _isInMagneticZone = false;
            ApplyPlaqueTexts(partIdx);
        }

        public void UpdatePullOrAirDrag(Vector3 targetWorldPos, Quaternion targetWorldRot, Vector3 joyConWorldPos, float rigScaleMul = 1f)
        {
            if (!IsSpecimenActive) return;
            _targetHoverPos = targetWorldPos;
            _targetHoverRot = targetWorldRot;
            _worldPos = Vector3.Lerp(_worldPos, targetWorldPos, 0.55f);
            _worldRot = Quaternion.Slerp(_worldRot, targetWorldRot, 0.45f);
            _autoGentleSpin = false;

            float distToHome = Vector3.Distance(_worldPos, joyConWorldPos);
            _isInMagneticZone = (State == SpecimenState.DraggingInAir) && (distToHome < magneticSnapDistance * rigScaleMul);
        }

        public void BeginAirDrag(int partIdx)
        {
            if (partIdx != ActivePartIndex || !IsSpecimenActive) return;
            State = SpecimenState.DraggingInAir;
            _autoGentleSpin = false;
        }

        public void EndPullOrAirDrag(Vector3 joyConWorldPos, float rigScaleMul = 1f)
        {
            if (!IsSpecimenActive) return;
            if (State == SpecimenState.DraggingInAir && Vector3.Distance(_worldPos, joyConWorldPos) < magneticSnapDistance * rigScaleMul)
            {
                ReturnActivePart();
                return;
            }
            State = SpecimenState.FloatingInspect;
            _targetHoverPos = _worldPos;
            _targetHoverRot = _worldRot;
            _isInMagneticZone = false;
        }

        public void ApplyPinchZoomFactor(float factor, float envScaleMul = 1f)
        {
            if (!IsSpecimenActive) return;
            float lo = minInspectScale * envScaleMul;
            float hi = maxInspectScale * envScaleMul;
            _inspectScale = Mathf.Clamp(_inspectScale * factor, lo, hi);
            UpdateScaleLabel(envScaleMul);
        }

        public void AdjustScaleByStep(float deltaNormalized, float envScaleMul = 1f)
        {
            if (!IsSpecimenActive) return;
            float lo = minInspectScale * envScaleMul;
            float hi = maxInspectScale * envScaleMul;
            _inspectScale = Mathf.Clamp(_inspectScale + deltaNormalized * envScaleMul, lo, hi);
            UpdateScaleLabel(envScaleMul);
        }

        public void ReturnActivePart()
        {
            if (!IsSpecimenActive || State == SpecimenState.ReturningHome) return;
            State = SpecimenState.ReturningHome;
            _returnAnim = 0f;
            _returnStartPos = _worldPos;
            _returnStartRot = _worldRot;
            _returnStartScale = _inspectScale;
            _isInMagneticZone = false;
        }

        public int HitTestSpecimenCollider(GameObject hitObj)
        {
            if (!IsSpecimenActive || hitObj == null || specimenColliders == null) return -1;
            int i = ActivePartIndex;
            if (i >= 0 && i < specimenColliders.Length && specimenColliders[i] != null)
            {
                if (hitObj == specimenColliders[i].gameObject || hitObj.transform.IsChildOf(specimenColliders[i].transform))
                    return i;
            }
            return -1;
        }

        public bool IsReturnButtonHit(GameObject hitObj)
        {
            if (!IsSpecimenActive || hitObj == null || returnBtnRoot == null) return false;
            return hitObj == returnBtnRoot.gameObject || hitObj.transform.IsChildOf(returnBtnRoot);
        }

        public void Tick(float dt, Vector3 joyConWorldPos, Quaternion joyConWorldRot, Pose camPose, float rigScaleMul = 1f, float uiScaleMul = -1f)
        {
            if (uiScaleMul <= 0f) uiScaleMul = rigScaleMul;
            if (State == SpecimenState.Hidden || ActivePartIndex < 0)
                return;

            Vector3 slotWorld = joyConWorldPos + joyConWorldRot * (JoyConSlotLocalOffsets[ActivePartIndex] * rigScaleMul);

            if (State == SpecimenState.ReturningHome)
            {
                _returnAnim = Mathf.MoveTowards(_returnAnim, 1f, Mathf.Max(0.02f, dt * 3.4f));
                float u = _returnAnim * _returnAnim * (3f - 2f * _returnAnim);
                _worldPos = Vector3.Lerp(_returnStartPos, slotWorld, u) + Vector3.up * (Mathf.Sin(u * Mathf.PI) * 0.032f * rigScaleMul);
                _worldRot = Quaternion.Slerp(_returnStartRot, joyConWorldRot, u);
                float curScale = Mathf.Lerp(_returnStartScale, 0.05f * rigScaleMul, u);

                Transform tf = specimenRoots[ActivePartIndex];
                tf.SetPositionAndRotation(_worldPos, _worldRot);
                SetSpatialVisible(tf, true, Vector3.one * curScale);
                SetSpatialVisible(plaqueRoot, false, Vector3.one);
                SetSpatialVisible(returnBtnRoot, false, Vector3.one);
                SetSpatialVisible(snapHaloRing, false, Vector3.one);
                UpdateTether(slotWorld, _worldPos, 1f - u, rigScaleMul);

                if (_returnAnim >= 0.999f)
                {
                    HideAllImmediate();
                    _onReturnedCallback?.Invoke();
                }
                return;
            }

            // Spring pop-out animation & gentle hover
            _popAnim = Mathf.MoveTowards(_popAnim, 1f, Mathf.Max(0.02f, dt * 5.2f));
            float spring = 1f - Mathf.Pow(1f - _popAnim, 3f);

            if (State == SpecimenState.FloatingInspect)
            {
                _worldPos = Vector3.Lerp(_worldPos, _targetHoverPos, Mathf.Clamp01(dt * 8.5f));
                if (_autoGentleSpin)
                {
                    _targetHoverRot = Quaternion.AngleAxis(dt * 24f, Vector3.up) * _targetHoverRot;
                }
                _worldRot = Quaternion.Slerp(_worldRot, _targetHoverRot, Mathf.Clamp01(dt * 10f));
            }

            // Subtle breathing levitation when floating
            float bobY = (State == SpecimenState.FloatingInspect) ? Mathf.Sin(Time.unscaledTime * 2.2f) * 0.003f * rigScaleMul : 0f;
            Vector3 renderPos = _worldPos + Vector3.up * bobY;
            float renderScale = _inspectScale * Mathf.Lerp(0.28f, 1.0f, spring);

            Transform activeTf = specimenRoots[ActivePartIndex];
            activeTf.SetPositionAndRotation(renderPos, _worldRot);
            SetSpatialVisible(activeTf, true, Vector3.one * renderScale);

            // Position 3D Mini Info Plaque above specimen & Return Pill cleanly below real CAD bottom (horizon-level, zero head-roll tilt!)
            float uiMul = uiScaleMul;
            float realHalfH = PartHalfHeights[ActivePartIndex] * renderScale;
            Quaternion billboardRot = GetHorizonBillboardRot(renderPos, camPose.position, camPose.rotation);

            if (plaqueRoot != null)
            {
                Vector3 plaquePos = renderPos + Vector3.up * (realHalfH + 0.017f * uiMul);
                float maxPlaqueY = camPose.position.y + (uiMul > 1.5f ? 0.194f : 0.210f);
                if (plaquePos.y > maxPlaqueY) plaquePos.y = maxPlaqueY;
                Vector3 local=Quaternion.Inverse(camPose.rotation)*(plaquePos-camPose.position);
                if(local.z>0 && local.y>local.z*.33f)
                    plaquePos-=camPose.rotation*Vector3.up*(local.y-local.z*.33f);
                plaqueRoot.SetPositionAndRotation(plaquePos, billboardRot);
                SetSpatialVisible(plaqueRoot, true, Vector3.one * (uiMul * spring));
                UpdateScaleLabel(rigScaleMul);
            }
            if (returnBtnRoot != null)
            {
                Vector3 retPos = renderPos + Vector3.down * (realHalfH + 0.015f * uiMul);
                returnBtnRoot.SetPositionAndRotation(retPos, billboardRot);
                SetSpatialVisible(returnBtnRoot, State == SpecimenState.FloatingInspect, Vector3.one * (uiMul * spring));
            }

            // Quantum origin tether filament back to the exact slot inside the Joy-Con
            UpdateTether(slotWorld, renderPos, spring, rigScaleMul);

            // Magnetic Snap-Back Halo around Joy-Con when user brings pulled specimen close
            if (snapHaloRing != null)
            {
                snapHaloRing.SetPositionAndRotation(slotWorld, GetHorizonBillboardRot(slotWorld, camPose.position, camPose.rotation));
                float pulse = 1f + 0.10f * Mathf.Sin(Time.unscaledTime * 9f);
                SetSpatialVisible(snapHaloRing, _isInMagneticZone, Vector3.one * (0.082f * rigScaleMul * pulse));
                if (_snapHaloMat != null && _isInMagneticZone)
                {
                    Color hc = new Color(0.20f, 0.98f, 0.72f, 0.85f);
                    if (_snapHaloMat.HasProperty("_BaseColor")) _snapHaloMat.SetColor("_BaseColor", hc);
                    else _snapHaloMat.color = hc;
                }
            }
        }

        private void UpdateTether(Vector3 a, Vector3 b, float alphaMul, float rigScaleMul)
        {
            Vector3 dir = b - a;
            float len = dir.magnitude;
            bool show = len > 0.015f * rigScaleMul && alphaMul > 0.05f;
            if (!show)
            {
                SetSpatialVisible(tetherBar, false, Vector3.one);
                SetSpatialVisible(tetherOriginDot, false, Vector3.one);
                SetSpatialVisible(tetherTargetDot, false, Vector3.one);
                return;
            }

            if (tetherOriginDot != null)
            {
                tetherOriginDot.position = a;
                SetSpatialVisible(tetherOriginDot, true, Vector3.one * (0.0052f * rigScaleMul));
            }
            if (tetherTargetDot != null)
            {
                tetherTargetDot.position = b;
                SetSpatialVisible(tetherTargetDot, true, Vector3.one * (0.0042f * rigScaleMul));
            }
            if (tetherBar != null)
            {
                tetherBar.position = (a + b) * 0.5f;
                tetherBar.rotation = Quaternion.LookRotation(dir.normalized);
                float thick = 0.0014f * rigScaleMul;
                SetSpatialVisible(tetherBar, true, new Vector3(thick, thick, len));
            }
            if (_tetherMat != null && ActivePartIndex >= 0)
            {
                Color c = _isInMagneticZone ? new Color(0.20f, 1.00f, 0.72f, 0.92f) : Color.Lerp(PartAccents[ActivePartIndex], Color.cyan, 0.45f);
                c.a = (_isInMagneticZone ? 0.92f : 0.62f) * alphaMul;
                if (_tetherMat.HasProperty("_BaseColor")) _tetherMat.SetColor("_BaseColor", c);
                else _tetherMat.color = c;
            }
        }

        private void HideUnusedSpecimens(int keepIdx)
        {
            if (specimenRoots == null) return;
            for (int i = 0; i < specimenRoots.Length; i++)
            {
                if (i != keepIdx) SetSpatialVisible(specimenRoots[i], false, Vector3.one);
            }
        }

        private void ApplyPlaqueTexts(int idx)
        {
            if (idx < 0 || idx >= PartTitles.Length) return;
            if (plaqueTitleText != null) plaqueTitleText.text = PartTitles[idx];
            if (plaqueSubText != null) plaqueSubText.text = PartSubs[idx];
            if (plaqueAccentDot != null) plaqueAccentDot.color = PartAccents[idx];
        }

        private void UpdateScaleLabel(float envScaleMul)
        {
            if (plaqueScaleText == null) return;
            float relZoom = _inspectScale / Mathf.Max(0.01f, envScaleMul);
            plaqueScaleText.text = $"{relZoom:F1}x 3D 检视";
        }

        private static Quaternion GetHorizonBillboardRot(Vector3 targetWorldPos, Vector3 camWorldPos, Quaternion fallbackRot)
        {
            Vector3 dir = targetWorldPos - camWorldPos;
            dir.y *= 0.35f; // gentle vertical follow while staying strictly gravity-level (ZERO head-roll tilt!)
            if (dir.sqrMagnitude < 0.0001f)
            {
                Vector3 f = fallbackRot * Vector3.forward;
                f.y = 0f;
                return f.sqrMagnitude > 0.0001f ? Quaternion.LookRotation(f.normalized, Vector3.up) : Quaternion.identity;
            }
            return Quaternion.LookRotation(dir.normalized, Vector3.up);
        }

        public Vector3 GetActiveWorldPosition() => _worldPos;
        public Quaternion GetActiveWorldRotation() => _worldRot;
    }
}
