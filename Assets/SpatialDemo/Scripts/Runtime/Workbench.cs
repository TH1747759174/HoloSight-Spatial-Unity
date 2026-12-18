using UnityEngine;
using UnityEngine.UI;
using TMPro;

namespace SpatialDemo.Runtime
{
    public sealed partial class SpatialWeekendController
    {
        [System.Serializable]
        public sealed class BenchUi
        {
            public Transform library, guide, points, shell, noCamera;
            public Image start, preview, quit, home, inspect, assist, inspectChoice, assistChoice, confirm, reset;
            public Image[] locations;
            public Transform[] anchors, targets, completed, remaining;
            public TextMeshProUGUI progress, task, hint, action, device, guideState, scanLabel;
            public Image[] dockIcons;
            public Transform[] focus;
            public Image deviceCard, selectedRim;
            public TextMeshProUGUI selectLabel, primaryLabel;
        }

        public BenchUi bench;
        public bool PickingDevice => bench?.library != null && !_entered;
        public bool GuideOpen => _entered && _guide;
        public bool Previewing => _entered && _demo;
        public int SelectedFastener => _selected;
        public int RemovedMask => _removed;
        public bool GuideVisible { get; private set; }
        public int VerifiedScrews { get; private set; }
        readonly Vector3[] _cadHoles = new Vector3[4];
        readonly Vector3[] _measuredHoles = new Vector3[4];
        readonly float[] _holeDepths = new float[25];
        long _screwFrame = -1;
        bool _entered, _guide, _demo, _selectedDevice;
        int _selected, _removed;
        float _turn;
        static readonly string[] FastenerNames = { "左上", "右上", "左下", "右下" };
        static readonly Color Ice = new Color32(97, 235, 217, 255);
        static readonly Color Amber = new Color32(255, 196, 100, 255);
        static readonly Color Ink = new Color32(12, 31, 43, 255);
        static readonly Color Slate = new Color32(45, 62, 80, 255);
        static readonly Color Mist = new Color32(200, 216, 233, 255);

        void InitWorkbench()
        {
            if (bench?.library == null) return;
            for (int i = 0; i < 4; i++) _cadHoles[i] = bench.anchors[i].localPosition;
            LayoutWorkbench();
            BindBtn(bench.deviceCard, () =>
            {
                _selectedDevice = true;
                PlaySfx(uiTapClip);
                RefreshWorkbench();
            });
            BindBtn(bench.quit, OnClickExitApp);
            BindBtn(bench.start, () => EnterDevice(false));
            BindBtn(bench.preview, () => EnterDevice(true));
            BindBtn(bench.home, ReturnToLibrary);
            BindBtn(bench.inspectChoice, () => SelectMode(false));
            BindBtn(bench.assistChoice, () => SelectMode(true));
            BindBtn(bench.inspect, () => SelectMode(false));
            BindBtn(bench.assist, () => SelectMode(true));
            for (int i = 0; i < 4; i++)
            {
                int index = i;
                BindBtn(bench.locations[i], () => { _selected = index; _turn = 0; RefreshWorkbench(); });
            }
            BindBtn(bench.confirm, ToggleFastener);
            BindBtn(bench.reset, () => { _removed = _selected = 0; _turn = 0; RefreshWorkbench(); });
            ReturnToLibrary();
        }

        void ReturnToLibrary()
        {
            _entered = _demo = _selectedDevice = false;
            VerifiedScrews = 0;
            if (!Application.isEditor && _hmdUiAnchored) uiStageRoot.position = _baseUiAnchorPos;
            _removed = _selected = 0;
            _turn = 0;
            GuideVisible = false;
            _rebuildCooldownUntil = -1;
            ResetDeviceTrack();
            _isScanningVisual = false;
            _isDraggingCalibOrb = _isDraggingOpacitySlider = _isPullingPartFromUi = _isDraggingSpecimenInAir = false;
            _activeDragPanel = null;
            _lockVisualAlpha = 0;
            if (sensorBridge) sensorBridge.SetCaptureActive(false);
            if (voiceController) voiceController.StopListening();
            if (specimenManager) specimenManager.HideAllImmediate();
            if (commandBus) commandBus.ClearBanner();
            if (editorTestBenchGroup && Application.isEditor) editorTestBenchGroup.gameObject.SetActive(false);
            foreach (var item in new[]{topIslandRoot,bottomDockRoot,inspectorCardRoot,depthDiagHudRoot,calibrationOrbRoot,
                superimposedInternalsRoot,sideBySideExplodedRoot,trackingBracketCage,headFocusReticleRing,scanSweepBeamBar,
                calloutRoot,calloutAnchorDot,calloutElbowDot,calloutDiagBar,calloutHorizBar,hologramPedestalRoot,
                bench.guide,bench.points,bench.shell})
                SetSpatialNodeVisible(item, false, Vector3.one);
            if (gestureController) gestureController.ShowPreviewChargeRing(false, Vector3.zero, Quaternion.identity, 0, Color.clear);
            SetSpatialNodeVisible(bench.library, true, Vector3.one);
            SelectMode(_guide);
        }

        void EnterDevice(bool demo)
        {
            if (!PickingDevice || !_selectedDevice) return;
            _entered = true;
            if (!Application.isEditor && _hmdUiAnchored) ApplyGlobalCalibrationToUiStage();
            _demo = demo || _isPicoEmulator;
            hologramPreviewEnabled = false;
            trackingMode = SpatialTrackingMode.SpatialMlRgbDepth;
            _lastFrameId = sensorBridge != null ? sensorBridge.FrameId : 0;
            if (sensorBridge) sensorBridge.SetCaptureActive(!_demo);
            if (!_demo && voiceController) voiceController.EnsureReady();
            if (editorTestBenchGroup && Application.isEditor)
            {
                editorTestBenchGroup.gameObject.SetActive(true);
                editorSimulatedPhysicalProp.gameObject.SetActive(!demo);
            }
            SetSpatialNodeVisible(bench.library, false, Vector3.one);
            SetSpatialNodeVisible(topIslandRoot, true, Vector3.one);
            SelectMode(_guide);
        }

        void SelectMode(bool guide)
        {
            _guide = guide;
            _turn = 0;
            if (_entered)
            {
                GuideVisible = false;
                VerifiedScrews = 0;
                _screwFrame = -1;
                if (specimenManager) specimenManager.HideAllImmediate();
                if (commandBus) commandBus.ClearBanner();
                showInspectorCard = showDepthDiagnostics = highRiskRibbonsOn = false;
                _inspectorScaleAnim = _diagScaleAnim = _calloutScaleAnim = _explodeBlend = 0;
                _customExplodeSpread = -1;
                selectedPartHighlight = _selectedExplodedGroup = -1;
                depthLayerFilter = inspectorTabIndex = 0;
                viewMode = SpatialXRayViewMode.FullBodyFusion;
                if (guide && trackingMode == SpatialTrackingMode.XrHandsFallback) trackingMode = SpatialTrackingMode.SpatialMlRgbDepth;
                SetSpatialNodeVisible(bottomDockRoot, !guide, Vector3.one);
                SetSpatialNodeVisible(bench.guide, guide, Vector3.one);
                SetSpatialNodeVisible(bench.points, false, Vector3.one);
                SetSpatialNodeVisible(bench.shell, false, Vector3.one);
                if (_demo) SetPracticePose();
            }
            RefreshAllUI();
            if (_entered) StepHeadGazeAndRenderOverlay(.04f);
        }

        void EnterPhysical()
        {
            if (_isPicoEmulator) { ReturnToLibrary(); return; }
            _demo = false;
            if (editorTestBenchGroup && Application.isEditor) editorSimulatedPhysicalProp.gameObject.SetActive(true);
            sensorBridge.SetCaptureActive(true);
            if (voiceController) voiceController.EnsureReady();
            ResetDeviceTrack();
            _lockVisualAlpha = 0;
            SelectMode(_guide);
        }

        public void LayoutWorkbench()
        {
            if (bench?.library == null) return;
            if (Application.isEditor)
            {
                // Keep the dock in front of the editor desk while preserving its visual angle.
                uiStageRoot.SetPositionAndRotation(mainCamera.transform.position + mainCamera.transform.forward * .19712f, mainCamera.transform.rotation);
                uiStageRoot.localScale = Vector3.one * .64f;
            }
            topIslandRoot.localPosition = new Vector3(0, .137f, 0);
            topIslandRoot.localRotation = Quaternion.Euler(-8, 0, 0);
            bottomDockRoot.localPosition = new Vector3(0, -.125f, 0);
            bottomDockRoot.localRotation = Quaternion.Euler(8, 0, 0);
            _inspectorDefaultPos = new Vector3(.18f, 0, 0);
            _inspectorDefaultRot = Quaternion.Euler(0, 12, 0);
            _diagDefaultPos = new Vector3(-.18f, 0, 0);
            _diagDefaultRot = Quaternion.Euler(0, -12, 0);
            inspectorCardRoot.localPosition = bench.guide.localPosition = _inspectorDefaultPos;
            inspectorCardRoot.localRotation = bench.guide.localRotation = _inspectorDefaultRot;
            depthDiagHudRoot.localPosition = _diagDefaultPos;
            depthDiagHudRoot.localRotation = _diagDefaultRot;
            calibrationOrbRoot.localPosition = new Vector3(0, -.174f, 0);
        }

        void RefreshTools()
        {
            RefreshWorkbench();
            SetHeader();
            bench.scanLabel.text = _demo ? "识别实物" : "重新扫描";
            topLockFollowBtnLabel.text = "校准归零";
            SetSpatialNodeVisible(bench.noCamera, Previewing, Vector3.one);
            SetSpatialNodeVisible(depthPreviewRawImage.transform, !Previewing, Vector3.one);
            SetSpatialNodeVisible(rgbPreviewRawImage.transform, !Previewing, Vector3.one);
            foreach (var source in trackingSourceBtnBgs) source.GetComponent<Button>().interactable = !Previewing;
            onnxToggleBtnBg.GetComponent<Button>().interactable = !Previewing;
            rescanBtnBg.GetComponentInChildren<TextMeshProUGUI>(true).text = Previewing ? "切换到实物" : "重新扫描";
            inspectorTitleText.text = inspectorTabIndex == 0 ? "透视与零件" : "当前设备";
            inspectorPinLabel.text = isInspectorPinned ? "已固定" : "可拖动";
            Tint(inspectorTabPartsBg, inspectorTabIndex == 0, Ice);
            Tint(inspectorTabLibraryBg, inspectorTabIndex == 1, Ice);
            SetSpatialNodeVisible(inspectorPartsPage, inspectorTabIndex == 0, Vector3.one);
            SetSpatialNodeVisible(inspectorLibraryPage, inspectorTabIndex != 0, Vector3.one);
            libraryModelStateLabel.text = _demo ? "模型演练" : _isRealPhysicalLock ? "已锁定" : "等待手柄";
            libraryHologramBtnLabel.text = hologramToggleBtnLabel.text = _demo ? "切换到实物" : hologramPreviewEnabled ? "演练回退 · 开" : "演练回退 · 关";
            onnxToggleBtnLabel.text = useOnnxFrontend ? "ONNX 已启用" : "ONNX 已关闭";
            for (int i = 0; i < 3; i++) Tint(trackingSourceBtnBgs[i], (int)trackingMode == i, Ice);
            float ratio = Mathf.Clamp01((fusionOpacity - .08f) / .92f);
            opacityValueLabel.text = $"{Mathf.RoundToInt(fusionOpacity * 100)}%";
            opacityFillRect.localScale = new Vector3(Mathf.Max(.02f, ratio), 1, 1);
            opacityKnobRect.localPosition = new Vector3(Mathf.Lerp(-174, 174, ratio), 0, -2);
            for (int i = 0; i < 4; i++)
            {
                bool detached = specimenManager && specimenManager.IsSpecimenActive && specimenManager.ActivePartIndex == i;
                bool selected = selectedPartHighlight == i || detached;
                Tint(focusPartBtnBgs[i], selected, Ice);
                focusPartBadgeTexts[i].text = detached ? "取出" : "3D";
                focusPartBadgeTexts[i].color = selected ? Ink : Ice;
            }
            for (int i = 0; i < 5; i++)
            {
                bool active = i == 0 || i == 1 && highRiskRibbonsOn || i == 2 && depthLayerFilter != 0 ||
                    i == 3 && showInspectorCard || i == 4 && showDepthDiagnostics;
                bool primary = i == 0 || i == 1;
                dockBtnBgs[i].color = active ? (primary ? (i == 1 ? Amber : Ice) : new Color32(21, 73, 79, 255)) : Color.clear;
                dockBtnTitles[i].color = bench.dockIcons[i].color = active ? (primary ? Ink : Ice) : Mist;
                dockBtnRims[i].color = Color.clear;
            }
            dockBtnTitles[0].text = viewMode == SpatialXRayViewMode.HeadGazeFocus ? "焦点透视" :
                viewMode == SpatialXRayViewMode.FullBodyFusion ? "全身透视" : "爆炸拆解";
            dockBtnTitles[2].text = depthLayerFilter == 0 ? "结构分层" : depthLayerFilter == 1 ? "电池排线" : "主板摇杆";
        }

        void SetPracticePose()
        {
            _isRealPhysicalLock = false;
            _hasLock = true;
            _isScanningVisual = false;
            _lockedWorldPos = uiStageRoot.TransformPoint(new Vector3(_guide ? -.042f : 0, 0, -.01f));
            _lockedWorldRot = uiStageRoot.rotation * Quaternion.Euler(0, _guide ? 180 : -18, -6);
        }

        void ToggleFastener()
        {
            if (!GuideOpen) return;
            bool undo = (_removed & (1 << _selected)) != 0;
            if (!undo && (!GuideVisible || (!_demo && Time.realtimeSinceStartupAsDouble - _gate.LastAccepted >= TrackingPolicy.MaxAge))) return;
            _removed ^= 1 << _selected;
            if (_removed != 15 && (_removed & (1 << _selected)) != 0)
                for (int i = 1; i < 4; i++)
                {
                    int next = (_selected + i) % 4;
                    if ((_removed & (1 << next)) == 0) { _selected = next; break; }
                }
            _turn = 0;
            PlaySfx(uiTapClip);
            RefreshWorkbench();
        }

        static void Tint(Image bg, bool active, Color accent)
        {
            bg.color = active ? accent : Slate;
            var label = bg.GetComponentInChildren<TextMeshProUGUI>(true);
            if (label) label.color = active ? Ink : Color.white;
        }

        void RefreshWorkbench()
        {
            if (bench?.library == null) return;
            bench.start.GetComponent<Button>().interactable = _selectedDevice;
            bench.preview.GetComponent<Button>().interactable = _selectedDevice;
            bench.selectLabel.text = _selectedDevice ? "● 已选择" : "点击选择";
            bench.selectedRim.color = _selectedDevice ? Ice : new Color(.5f, .8f, 1, .2f);
            bench.primaryLabel.text = _selectedDevice ? "开始识别   →" : "请先选择设备";
            Tint(bench.inspectChoice, !_guide, Ice);
            Tint(bench.assistChoice, _guide, Ice);
            Tint(bench.inspect, !_guide, Ice);
            Tint(bench.assist, _guide, Ice);
            bench.device.text = _demo ? "模型演练" : "实物识别";
            int count = 0;
            for (int i = 0; i < 4; i++)
            {
                bool done = (_removed & (1 << i)) != 0;
                if (done) count++;
                var slot = bench.locations[i];
                Tint(slot, i == _selected, done ? Ice : Amber);
                var txt = slot.GetComponentInChildren<TextMeshProUGUI>(true);
                txt.text = (done ? "已拆  " : "0" + (i + 1) + "  ") + FastenerNames[i];
                if (done && i != _selected) txt.color = Ice;
                SetSpatialNodeVisible(bench.focus[i], !done && i == _selected, Vector3.one);
                SetSpatialNodeVisible(bench.targets[i], !done && i == _selected, Vector3.one);
                SetSpatialNodeVisible(bench.completed[i], done, Vector3.one);
                SetSpatialNodeVisible(bench.remaining[i], !done && i != _selected, Vector3.one);
            }
            bool cleared = (_removed & (1 << _selected)) != 0;
            bench.progress.text = $"{count} / 4";
            bench.task.text = _removed == 15 ? "后盖螺丝已标记完成" : $"0{_selected + 1}   {FastenerNames[_selected]}螺丝";
            bench.hint.text = _removed == 15 ? "本段结束，后盖仍有排线连接" : cleared ? "已手动标记，可撤销" : "正对后盖，逆时针拧松";
            bench.action.text = cleared ? "撤销此标记" : "标记已拆下";
            bench.confirm.color = cleared ? Ice : Amber;
            bench.confirm.GetComponent<Button>().interactable = cleared || GuideVisible;
            bench.action.color = Ink;
        }

        // Measure tapped-hole centres in the same rectified image as the pose.
        // Reject isolated dark spots, e.g. the round rail-release button.
        int VerifyFasteners(Vector3 center, Quaternion rotation, Pose camera, float facing)
        {
            var view = sensorBridge.LatestLeftView;
            int mask = 0;
            Quaternion inv = Quaternion.Inverse(camera.rotation);
            var depth = sensorBridge.Capture();
            bool canUseDepth = trackingMode == SpatialTrackingMode.SpatialMlRgbDepth && sensorBridge.FreshDepth && depth.IsValid;
            var toDepth = canUseDepth ? depth.DepthToRgb.inverse : Matrix4x4.identity;
            for (int i = 0; i < 4; i++)
            {
                Vector3 p = inv * (center + rotation * _cadHoles[i] - camera.position);
                if (!_landmarkReg.TryRearFastener(view, p, facing, out var uv)) continue;
                Vector3 ray = new Vector3((uv.x - view.Cx) / view.Fx, (uv.y - view.Cy) / view.Fy, 1f);
                float z = p.z;
                if (canUseDepth)
                {
                    // Probe a little inward from the edge of the shell. Border depths
                    // often sample the wall. Use only a coherent cluster close to the prior.
                    Vector3 inside = toDepth.MultiplyPoint3x4(ray * z * .88f + inv * (center - camera.position) * .12f);
                    if (inside.z <= .08f) continue;
                    int x = Mathf.RoundToInt(depth.Cx + depth.Fx * inside.x / inside.z);
                    int y = Mathf.RoundToInt(depth.Cy + depth.Fy * inside.y / inside.z);
                    int n = 0;
                    for (int v = y - 2; v <= y + 2; v++)
                        for (int u = x - 2; u <= x + 2; u++)
                        {
                            if ((uint)u >= depth.Width || (uint)v >= depth.Height) continue;
                            float range = depth.RangeMeters[v * depth.Width + u];
                            if (!(range > .08f && range < .85f)) continue;
                            Vector3 d = new Vector3((u - depth.Cx) / depth.Fx, (v - depth.Cy) / depth.Fy, 1);
                            float sample = depth.DepthToRgb.MultiplyPoint3x4(d.normalized * range).z;
                            if (Mathf.Abs(sample - z) < .037f) _holeDepths[n++] = sample;
                        }
                    if (n >= 5)
                    {
                        System.Array.Sort(_holeDepths, 0, n);
                        if (_holeDepths[n * 3 / 4] - _holeDepths[n / 4] < .015f)
                            z = _holeDepths[n / 2] + .00175f;
                    }
                }
                _measuredHoles[i] = camera.position + camera.rotation * (ray * z);
                mask |= 1 << i;
            }
            // The upper right head sits alongside ZR and is often merged into the
            // trigger in the image. Fit the rear plane from the three separated heads
            // before projecting that fourth CAD point. Never snap to the release button.
            if ((mask & 13) != 13) return 0;
            Vector3 top = _measuredHoles[0], left = _measuredHoles[2], right = _measuredHoles[3];
            Vector3 along = top - left, across = left - right;
            Vector3 uy = along.normalized, ux = across.normalized;
            if (Mathf.Abs(along.magnitude - (_cadHoles[0] - _cadHoles[2]).magnitude) > .004f ||
                Mathf.Abs(across.magnitude - (_cadHoles[2] - _cadHoles[3]).magnitude) > .0035f ||
                Mathf.Abs(Vector3.Dot(uy, ux)) > .145f ||
                Vector3.Angle(rotation * Vector3.up, uy) > 32 ||
                Vector3.Angle(rotation * Vector3.right, ux) > 32) return 0;
            // Convert the measured basis into a metric tangent plane, accounting
            // for the fact that the three fasteners do not form a perfect right angle.
            var localY = (_cadHoles[0] - _cadHoles[2]).normalized;
            var localX = Vector3.Cross(localY, Vector3.forward);
            var offset = _cadHoles[1] - _cadHoles[0];
            var xAxis = (ux - Vector3.Dot(ux, uy) * uy).normalized;
            _measuredHoles[1] = top + uy * Vector3.Dot(offset, localY) + xAxis * Vector3.Dot(offset, localX);
            return 15;
        }

        // The mechanical axes are parented to the measured CAD pose. Viewed from
        // the rear (+Z), -Z angular velocity appears counterclockwise in Unity.
        void StepGuide(float dt)
        {
            if (bench?.points == null) return;
            bool active = GuideOpen;
            bool wasVisible = GuideVisible;
            GuideVisible = false;
            if (!active) { VerifiedScrews = 0; return; }
            var p = GetCalibratedWorldPos();
            var r = DisplayRotation;
            float scale = GetEffectiveRigScale();
            if (_demo)
            {
                bench.shell.SetPositionAndRotation(p, r);
                SetSpatialNodeVisible(bench.shell, true, Vector3.one * scale);
            }
            var camera = GetActiveCameraWorldPose();
            float facing = Vector3.Dot(r * Vector3.forward, (camera.position - p).normalized);
            bool rear = facing > .6f;
            double now = Time.realtimeSinceStartupAsDouble;
#if UNITY_EDITOR
            if(_testClock>0)now=_testClock;
#endif
            bool fresh = _isRealPhysicalLock && trackingMode != SpatialTrackingMode.XrHandsFallback &&
                _consecutiveMisses == 0 && !_isScanningVisual && now - _gate.LastAccepted < TrackingPolicy.MaxAge;
            bool occluded = fresh && onnxEstimator && useOnnxFrontend &&
                (onnxEstimator.Occluded || onnxEstimator.Covered > .55f);
            if (_demo) VerifiedScrews = 15;
            else if (!fresh || !rear || occluded) { VerifiedScrews = 0; _screwFrame = -1; }
            else if (sensorBridge.FrameId == _lastFrameId && _lastFrameId != _screwFrame)
            {
                VerifiedScrews = VerifyFasteners(p, r, camera, facing);
                _screwFrame = _lastFrameId;
            }
            GuideVisible = (VerifiedScrews & (1 << _selected)) != 0;
            bench.points.SetPositionAndRotation(p, r);
            SetSpatialNodeVisible(bench.points, VerifiedScrews != 0, Vector3.one * scale);
            for (int i = 0; i < 4; i++)
            {
                var anchor = bench.anchors[i];
                bool show = (VerifiedScrews & (1 << i)) != 0;
                SetSpatialNodeVisible(anchor, show, Vector3.one);
                if (_demo) anchor.localPosition = _cadHoles[i];
                else if (show) anchor.position = _measuredHoles[i];
            }
            bench.guideState.text = occluded ? "请移开遮挡" : !_demo && !fresh ? "等待稳定识别" : !rear ? "请将后盖朝向自己" :
                _demo ? "演练 · 后盖朝向正确" : GuideVisible ? "后盖已对齐 · 参考孔位" : "请正对后盖并移开手指";
            bench.guideState.color = GuideVisible ? Ice : Amber;
            if (wasVisible != GuideVisible) RefreshWorkbench();
            if (!GuideVisible) return;
            _turn = Mathf.Repeat(_turn + dt / 1.6f, 1);
            // Ease into each turn, lift 1.8 mm, then settle without reversing.
            float a = _turn - Mathf.Sin(_turn * 2 * Mathf.PI) * .065f;
            var tip = bench.targets[_selected];
            tip.localRotation = Quaternion.AngleAxis(-360 * a, Vector3.forward);
            tip.localPosition = Vector3.forward * (.0029f + .0018f * Mathf.Sin(_turn * Mathf.PI));
        }

        void SetHeader()
        {
            if (PickingDevice) return;
            bool real = _isRealPhysicalLock && trackingMode != SpatialTrackingMode.XrHandsFallback && _consecutiveMisses == 0;
            if (commandBus && commandBus.HasActiveBanner && !GuideOpen)
            {
                topStatusLineText.text = commandBus.ActiveBannerText.Length <= 5 ? commandBus.ActiveBannerText : "操作完成";
                topStatusDot.color = commandBus.ActiveBannerAccent;
                return;
            }
            string text = _demo ? "演练中" : _isScanningVisual ? "重新扫描" : trackingMode == SpatialTrackingMode.XrHandsFallback ?
                "手掌托举" : real ? "已锁定" : _hasLock && !_isRealPhysicalLock ? "演练中" : "寻找手柄";
            topStatusLineText.text = text;
            topStatusDot.color = real || _demo ? Ice : Amber;
        }
    }
}
