using System;
using UnityEngine;

namespace SpatialDemo.Runtime
{
    public enum SpatialCommandSource
    {
        UiButton,
        UiPullOut,
        HandGesture,
        VoiceAsr,
        KeyboardOrSim
    }

    public enum SpatialCommandKind
    {
        None = 0,
        PullOutPart,
        ReturnPulledPart,
        ScalePulledPart,
        FocusPart,
        SetViewMode,
        SetExplodedSpread,
        ToggleHighRiskRibbons,
        CycleLayerPeel,
        AdjustOpacity,
        SetInspectorVisible,
        SetDepthLabVisible,
        RescanCalibration,
        ToggleVoiceListening
    }

    public struct SpatialCommand
    {
        public SpatialCommandKind kind;
        public SpatialCommandSource source;
        public int intArg;          // partIdx (0..3) or viewMode or explicit layer
        public float floatArg;      // spread (0..1) or opacity/scale delta
        public int boolArg;         // -1 = toggle, 0 = false, 1 = true
        public Vector3 worldPos;    // pull-out origin position
        public string label;        // human-readable toast for Top Dynamic Island
    }

    /// <summary>
    /// Unified Spatial Command Bus decoupling VisionOS UI, 2D->3D Pull-Out Specimens,
    /// 26-joint Bare-Hand Gestures, and Multi-Backend Voice ASR into one clean deterministic entry point.
    /// </summary>
    public class SpatialCommandBus : MonoBehaviour
    {
        public event Action<SpatialCommand> OnCommandDispatched;

        public string ActiveBannerText { get; private set; }
        public Color ActiveBannerAccent { get; private set; } = new Color(0.24f, 0.88f, 1.00f, 1f);
        public bool HasActiveBanner => Time.unscaledTime < _bannerExpireTime && !string.IsNullOrEmpty(ActiveBannerText);

        private float _bannerExpireTime;
        private SpatialCommandKind _lastDiscreteKind;
        private float _lastDiscreteTime = -10f;

        public void Dispatch(SpatialCommand cmd)
        {
            // Light debounce on discrete triggers (continuous spread / drag bypass debounce)
            bool isContinuous = cmd.kind == SpatialCommandKind.SetExplodedSpread;
            if (!isContinuous && cmd.kind == _lastDiscreteKind && Time.unscaledTime - _lastDiscreteTime < 0.18f)
                return;

            if (!isContinuous)
            {
                _lastDiscreteKind = cmd.kind;
                _lastDiscreteTime = Time.unscaledTime;
            }

            if (!string.IsNullOrEmpty(cmd.label))
            {
                Color accent = cmd.source switch
                {
                    SpatialCommandSource.VoiceAsr    => new Color(0.32f, 0.78f, 1.00f, 1f),
                    SpatialCommandSource.HandGesture => new Color(0.38f, 0.96f, 0.78f, 1f),
                    SpatialCommandSource.UiPullOut   => new Color(0.22f, 0.94f, 0.74f, 1f),
                    _                                => new Color(0.24f, 0.88f, 1.00f, 1f)
                };
                ShowBanner(cmd.label, accent, isContinuous ? 1.2f : 3.0f);
            }

            OnCommandDispatched?.Invoke(cmd);
        }

        public void ShowBanner(string text, Color accent, float durationSec = 2.6f)
        {
            ActiveBannerText = text;
            ActiveBannerAccent = accent;
            _bannerExpireTime = Time.unscaledTime + Mathf.Max(0.4f, durationSec);
        }

        public void ClearBanner()
        {
            _bannerExpireTime = -1f;
            ActiveBannerText = null;
            _lastDiscreteTime = -10f;
        }
    }
}
