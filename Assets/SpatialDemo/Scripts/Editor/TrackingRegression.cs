using System;
using System.Globalization;
using System.IO;
using Holosight.Vision;
using SpatialDemo.Runtime;
using UnityEditor.SceneManagement;
using UnityEngine;
using Object = UnityEngine.Object;

namespace SpatialDemo.Editor
{
    // Batch only: poses are ground truth for scoring, never passed to EstimatePose.
    public static class TrackingRegression
    {
        static void Require(bool ok, string reason)
        {
            if (!ok) throw new InvalidOperationException(reason);
        }

        static void CheckPolicy()
        {
            int v58 = 0, v59 = 0, fused = 0, areaOnly = 0;
            foreach (var line in File.ReadLines("Docs/TrackingSamples.csv"))
            {
                if (line.StartsWith("version,")) continue;
                var cols = line.Split(',');
                int blob = int.Parse(cols[3]);
                float area = TrackingPolicy.AreaZ(203.5f, 203.5f, blob);
                Require(Mathf.Abs(area - float.Parse(cols[9])) < .0051f, "area " + line);
                if (cols[0] == "58") { v58++; continue; } // no useDep in 5.8
                float depthZ = float.Parse(cols[8]), mono = float.Parse(cols[7]);
                bool valid = TrackingPolicy.ValidBlob(blob, int.Parse(cols[5]), float.Parse(cols[6])) &&
                    mono > .025f && mono < 2.2f;
                bool use = valid && TrackingPolicy.PlausibleDepth(depthZ, area);
                float value = valid ? TrackingPolicy.BlendZ(area, depthZ, use) : mono;
                Require(use == bool.Parse(cols[11]), "useDep " + line);
                // Both reported depth and output were rounded to centimetres.
                Require(Mathf.Abs(value - float.Parse(cols[10])) <= (use ? .00861f : .0051f), "Z " + line);
                if (use) fused++; else if (valid) areaOnly++;
                v59++;
            }
            Require(v58 == 40 && v59 == 26 && fused == 4 && areaOnly == 8, "Incomplete log fixtures");
            long id = 0;
            Require(TrackingPolicy.Consume(1, 1, 1.04, ref id) && !TrackingPolicy.Consume(1, 1, 1.08, ref id) &&
                !TrackingPolicy.Consume(2, 1, 1.3, ref id), "Duplicate or stale VST");
            Require(TrackingPolicy.DepthFresh(1.1, 1.04, 1.03) && !TrackingPolicy.DepthFresh(1.1, 1.04, .96) &&
                !TrackingPolicy.DepthFresh(1.5, 1.04, 1.04), "Stale depth");
            Require(!TrackingPolicy.HeadReady(Pose.identity, false) &&
                TrackingPolicy.HeadReady(new Pose(Vector3.zero, Quaternion.Euler(0, 15, 0)), false), "HMD gate");
            var mat = new float[16];
            Require(!SpatialMlSensorBridge.TryConvertRhRowMajorToUnityPose(mat, out _), "Zero extrinsic");
            mat[0] = mat[5] = mat[10] = mat[15] = 1;
            mat[3] = -.032f; mat[11] = -.04f;
            Require(SpatialMlSensorBridge.TryConvertRhRowMajorToUnityPose(mat, out var e) &&
                Vector3.Distance(e.position, new Vector3(-.032f, 0, .04f)) < 1e-5f, "Optical basis");
            mat[0] = -1;
            Require(!SpatialMlSensorBridge.TryConvertRhRowMajorToUnityPose(mat, out _), "Reflection");
            var gate = new ObservationGate();
            Pose a = new Pose(Vector3.forward, Quaternion.identity), spike = new Pose(Vector3.right, Quaternion.identity);
            Require(gate.Accept(0, a, a, Vector3.zero, .04f, false, out _), "First");
            Require(!gate.Accept(.04, spike, a, Vector3.zero, .04f, true, out _) && gate.LastAccepted == 0, "Spike");
            Require(gate.Accept(.08, a, a, Vector3.zero, .04f, true, out _), "Recovery");
            Require(!gate.Accept(.12, spike, a, Vector3.zero, .04f, true, out _) &&
                gate.Accept(.16, spike, a, Vector3.zero, .04f, true, out bool reset) && reset, "Confirmed jump");
            Require(gate.Expired(.7), "No-seed timeout");
            foreach (int n in new[] { 601, 700, 1000, 1199, 5400 })
            {
                int last = -1;
                for (int i = 0; i < 600; i++)
                {
                    int sample = TrackingPolicy.SampleIndex(i, n, 600);
                    Require(sample > last && sample < n, "Repeated or invalid sample");
                    last = sample;
                }
                Require(last >= n - 5, "Truncated rows");
            }
            Debug.Log("[TrackingPolicy] 66 area checks, 26 device branch checks and state/geometry checks passed");
        }

        // Independent continuous holdout. Changes of yaw, pitch, roll, distance
        // and occlusion never enter the solver; they are used for rendering and scoring.
        static void RunTurns(SpatialWeekendController ctrl, Camera cam, RenderTexture target, Texture2D tex,
            Transform prop, SimulatedDepthCamera depth)
        {
            using var csv = new StreamWriter("Library/Turns.csv");
            csv.WriteLine("path,orientation,tick,yaw,distance,locked,accepted,positionMm,rotationDeg,jumpDeg,atlas,cost,ms");
            var estimator = ctrl.onnxEstimator;
            cam.transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity);
            int[] flips = new int[2], accepted = new int[2], jumps = new int[2];
            for (int path = 0; path < 3; path++)
                foreach (bool useAtlas in new[] { path % 2 == 1, path % 2 == 0 })
                {
                    ctrl.RestartReplay();
                    estimator.ResetBenchmarkSeed();
                    estimator.resolveOrientation = useAtlas;
                    ctrl.editorHandRig.leftHandRoot.gameObject.SetActive(path != 0);
                    cam.backgroundColor = path == 1 ? new Color(.88f, .89f, .9f) : new Color(.27f, .32f, .38f);
                    bool prevValid = false;
                    Quaternion prev = Quaternion.identity;
                    for (int i = 0; i < 121; i++)
                    {
                        float yaw = path == 0 ? 3f * i : path == 1 ? 180f - 3f * i : 3f + 5.7f * (60 - Mathf.Abs(60 - i));
                        float a = i * .075f;
                        float z = (path == 0 ? .28f : path == 1 ? .39f : .335f) + .018f * Mathf.Sin(a);
                        prop.SetPositionAndRotation(new Vector3(.016f * Mathf.Sin(a), .012f * Mathf.Cos(a), z),
                            Quaternion.Euler(12 * Mathf.Cos(a), yaw, 17 * Mathf.Sin(.6f * a)));
                        var old = RenderTexture.active;
                        cam.Render();
                        RenderTexture.active = target;
                        tex.ReadPixels(new Rect(0, 0, 640, 480), 0, 0, false);
                        RenderTexture.active = old;
                        double now = 10 + i * .04;
                        if (useAtlas && (i % 10 == 0 || i == 107 || i == 56 || i == 96))
                            File.WriteAllBytes($"Library/Turn-{path}-{i}.png", tex.EncodeToPNG());
                        var image = new RgbView(640, 480, 407, 407, 319.5f, 239.5f, Matrix4x4.identity, tex.GetPixels32());
                        ctrl.sensorBridge.PublishTestFrame(image, depth.Capture(), now - .035, Pose.identity);
                        long begin = System.Diagnostics.Stopwatch.GetTimestamp();
                        bool locked = ctrl.ReplayDeviceStep(now, out var result);
                        float ms = (float)((System.Diagnostics.Stopwatch.GetTimestamp() - begin) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
                        float mm = locked ? 1000f * Vector3.Distance(prop.position, result.position) : float.NaN;
                        float angle = locked ? Quaternion.Angle(prop.rotation, result.rotation) : float.NaN;
                        float jump = locked && prevValid ? Quaternion.Angle(prev, result.rotation) : float.NaN;
                        int variant = useAtlas ? 1 : 0;
                        if (angle > 90) flips[variant]++;
                        if (jump > 60) jumps[variant]++;
                        if (ctrl.ReplayAccepted) accepted[variant]++;
                        csv.WriteLine($"{path},{useAtlas},{i},{yaw:F1},{z:F3},{locked},{ctrl.ReplayAccepted},{mm:F2},{angle:F2},{jump:F2},{estimator.LastAtlasUsed},{estimator.LastAtlasCost:F3},{ms:F3}");
                        prevValid = locked;
                        prev = result.rotation;
                    }
                }
            Debug.Log($"[Turns] accepted={accepted[0]}->{accepted[1]} flips={flips[0]}->{flips[1]} jumps={jumps[0]}->{jumps[1]}");
            Require(accepted[1] >= accepted[0] && flips[1] < flips[0] && jumps[1] <= jumps[0],
                "Turn acceptance, flips or jumps regressed");
        }

        public static void Run() => RunCore(false);
        public static void RunOrientation() => RunCore(true);
        public static void RunOcclusion() => RunCore(true, true);

        static void CheckDistractors(OnnxPoseEstimator estimator)
        {
            int oldCount = 0, newCount = 0, extra = 0;
            using var file = new StreamWriter("Library/Distractors.csv");
            file.WriteLine("background,shape,orientation,ok,atlas,cost");
            foreach (var bg in new[] { new Color32(55, 69, 81, 255), new Color32(231, 231, 231, 255) })
                for (int shape = 0; shape < 5; shape++)
                {
                    var pixels = new Color32[640 * 480];
                    Array.Fill(pixels, bg);
                    if (shape != 0)
                    {
                        for (int j = 0; j < 120; j++)
                            for (int i = 0; i < 40; i++)
                            {
                                bool accent = (shape == 2 && i < 5) || (shape == 3 && j < 15) ||
                                    (shape == 4 && (i - 20) * (i - 20) + (j - 60) * (j - 60) < 81);
                                pixels[(j + 180) * 640 + i + 300] = accent ? new Color32(40, 40, 40, 255) : new Color32(255, 255, 255, 255);
                            }
                    }
                    var view = new RgbView(640, 480, 407, 407, 319.5f, 239.5f, Matrix4x4.identity, pixels);
                    bool old = false;
                    foreach (bool on in new[] { false, true })
                    {
                        estimator.resolveOrientation = on;
                        estimator.ResetBenchmarkSeed();
                        bool ok = estimator.EstimatePose(view, default, false, out _, out _, out _);
                        if (!on) { old = ok; if (ok) oldCount++; }
                        else if (ok) { newCount++; if (!old) extra++; }
                        file.WriteLine($"{bg.r},{shape},{on},{ok},{estimator.LastAtlasUsed},{estimator.LastAtlasCost:F3}");
                    }
                }
            Debug.Log($"[Distractors] previous={oldCount} current={newCount} extra={extra}");
            Require(extra == 0, "New false positive on background or distractor");
        }

        static void RunCore(bool orientation, bool occlusion = false)
        {
            Require(Application.isBatchMode, "Run in a disposable batch-mode scene.");
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            Unity.Collections.NativeLeakDetection.Mode = Unity.Collections.NativeLeakDetectionMode.EnabledWithStackTrace;
            CheckPolicy();
            SpatialDemoBuilder.RunV5AutomatedTests();
            EditorSceneManager.OpenScene("Assets/SpatialDemo/Scenes/SpatialTestDemo.unity");
            var ctrl = Object.FindFirstObjectByType<SpatialWeekendController>();
            var estimator = ctrl.onnxEstimator;
            var atlas = new JoyConImageMatcher();
            atlas.Load(ctrl.joyConAtlasAsset.bytes);
            estimator.BindOrientationAtlas(atlas);
            estimator.simulateDevice = true;
            Require(estimator.TryInitialize(), estimator.ActiveBackendName);
            foreach (float scale in new[] { 1f, .6f, .5f, .4f })
            {
                float plain = estimator.ProbeDepth(.5f, scale, .5f, false);
                float joint = estimator.ProbeDepth(.5f, scale, .5f, true);
                Debug.Log($"[GN] scale={scale} mono={plain:F5} joint={joint:F5}");
                Require(Mathf.Abs(plain - scale * .5f) < .01f && Mathf.Abs(joint - .5f) < .005f, "Scale probe failed");
            }

            var prop = ctrl.editorSimulatedPhysicalProp;
            prop.SetParent(null, true);
            prop.gameObject.SetActive(true);
            ctrl.editorTestBenchGroup.gameObject.SetActive(false);
            var cam = new GameObject("VST test").AddComponent<Camera>();
            cam.enabled = false;
            cam.fieldOfView = 2f * Mathf.Atan(240f / 407f) * Mathf.Rad2Deg;
            cam.aspect = 640f / 480f;
            cam.nearClipPlane = .08f;
            cam.farClipPlane = 3f;
            cam.cullingMask = 1 << SimulatedRgbCamera.SceneLayer;
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.allowHDR = cam.allowMSAA = false;
            var target = new RenderTexture(640, 480, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            cam.targetTexture = target;
            var tex = new Texture2D(640, 480, TextureFormat.RGBA32, false);
            var depth = new SimulatedDepthCamera(cam.transform) { SimulateNoise = false };
            if (occlusion)
            {
                OcclusionRegression.Schedule(ctrl, cam, target, tex, prop, depth);
                return;
            }
            using var ownedDepth = depth;
            using var csv = new StreamWriter(orientation ? "Library/Rotation.csv" : "Library/TrackingRegression.csv");
            if (!orientation)
                csv.WriteLine("sample,distance,yaw,white,scale,scenario,ok,fg,blob,inliers,monoZ,depZ,outZ,positionMm,rotationDeg,guarded,refined,refineMs");
            else
                csv.WriteLine("sample,distance,yaw,white,scale,scenario,ok,fg,blob,inliers,monoZ,depZ,outZ,positionMm,rotationDeg,orientation,matched,recovered,direct,cost,atlasMs,solveMs,inferenceMs,pitch,roll,estPitch,estYaw,estRoll");
            int valid = 0;
            int acceptedWall = 0;
            float[] angles = { 0, 60, 120, 180, 240, 300, 90, 270, 35, 78, 108, 152, 174, 195, 218, 254, 283, 322 };
            int count = orientation ? 8 * angles.Length : 72;
            int previousValid = 0;
            int[] flips = new int[2], usable = new int[2];
            for (int i = 0; i < count; i++)
            {
                int step = orientation ? i % angles.Length : i % 6;
                int group = orientation ? i / angles.Length : i / 6;
                ctrl.editorHandRig.leftHandRoot.gameObject.SetActive(i < count / 2);
                float z = orientation ? ((group % 4) < 2 ? .25f : .45f) : new[] { .25f, .45f, .65f }[(i / 12) % 3];
                bool white = group % 2 == 1;
                float yaw = angles[step];
                float pitch = step < 8 ? 8f : ((step * 19 + group * 7) % 49 - 24);
                float roll = step < 8 ? -6f : ((step * 37 + group * 23) % 140 - 70);
                cam.backgroundColor = white ? new Color(.91f, .91f, .91f) : new Color(.22f, .26f, .32f);
                cam.transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity);
                prop.SetPositionAndRotation(new Vector3(.012f, .005f, z), Quaternion.Euler(pitch, yaw, roll));
                var old = RenderTexture.active;
                cam.Render();
                RenderTexture.active = target;
                tex.ReadPixels(new Rect(0, 0, 640, 480), 0, 0, false);
                RenderTexture.active = old;
                if (orientation || step == 0)
                    File.WriteAllBytes(orientation ? $"Library/Rotation-{i}.png" : $"Library/Tracking-{i}.png", tex.EncodeToPNG());
                var pixels = tex.GetPixels32();
                var view = new RgbView(640, 480, 407, 407, 319.5f, 239.5f, Matrix4x4.identity, pixels);
                var frame = depth.Capture();
                foreach (var mode in new[] { "clean", "contract", "wall", "dropout" })
                {
                    if (mode == "wall")
                        for (int y = 0; y < frame.Height; y++)
                            for (int x = 0; x < frame.Width; x++)
                                frame.RangeMeters[y * frame.Width + x] = 1.25f * new Vector3(
                                    (x - frame.Cx) / frame.Fx, (y - frame.Cy) / frame.Fy, 1f).magnitude;
                    if (i == 0 && mode == "clean")
                        for (int k = 0; k < 6; k++)
                        {
                            estimator.resolveOrientation = orientation && (k % 2 == 0);
                            estimator.EstimatePose(view, frame, true, out _, out _, out _);
                        }
                    foreach (bool guarded in new[] { i % 2 == 0, i % 2 != 0 })
                    {
                        estimator.guardedPose = orientation || guarded;
                        estimator.resolveOrientation = orientation && guarded;
                        long begin = System.Diagnostics.Stopwatch.GetTimestamp();
                        estimator.ResetBenchmarkSeed();
                        float scale = mode == "clean" ? 1f : .4f + .1f * (i % 3);
                        estimator.simulatedNocsScale = scale;
                        bool ok = estimator.EstimatePose(view, frame, mode != "dropout", out var pos, out var rot, out _);
                        float ms = (float)((System.Diagnostics.Stopwatch.GetTimestamp() - begin) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
                        if (ok && mode == "clean") { if (guarded) valid++; else previousValid++; }
                        if (guarded && mode == "wall" && estimator.LastDepthUsedForZ) acceptedWall++;
                        float mm = ok ? 1000f * Vector3.Distance(pos, prop.position) : float.NaN;
                        float angle = ok ? Quaternion.Angle(rot, prop.rotation) : float.NaN;
                        if (orientation && ok && mode == "clean")
                        {
                            int variant = guarded ? 1 : 0;
                            if (angle > 90) flips[variant]++;
                            if (angle <= 15 && mm <= 20) usable[variant]++;
                        }
                        if (!orientation)
                            csv.WriteLine($"{i},{z},{yaw},{white},{scale},{mode},{ok},{estimator.LastForegroundPixels},{estimator.LastBlobPixels},{estimator.LastInliers},{estimator.LastMonocularZ:F4},{estimator.LastBlobDepthZ:F4},{estimator.LastCandidateZ:F4},{mm:F2},{angle:F2},{guarded},{estimator.LastRefined},{estimator.LastRefineMs:F3}");
                        else
                            csv.WriteLine($"{i},{z},{yaw},{white},{scale},{mode},{ok},{estimator.LastForegroundPixels},{estimator.LastBlobPixels},{estimator.LastInliers},{estimator.LastMonocularZ:F4},{estimator.LastBlobDepthZ:F4},{estimator.LastCandidateZ:F4},{mm:F2},{angle:F2},{guarded},{estimator.LastAtlasUsed},{estimator.LastRecovered},{estimator.LastDirect},{estimator.LastAtlasCost:F4},{estimator.LastAtlasMs:F4},{ms:F4},{estimator.LastInferenceMs:F4},{pitch},{roll},{rot.eulerAngles.x:F2},{rot.eulerAngles.y:F2},{rot.eulerAngles.z:F2}");
                    }
                }
            }
            Require(acceptedWall == 0, "Background depth accepted");
            Debug.Log($"[TrackingRegression] clean={valid}/{count} baseline={previousValid} backend={estimator.ActiveBackendName}");
            // Run the real controller continuously at simulated 25 Hz. Image formation
            // alone uses the prop transform. The estimator sees RGB, depth and camera pose.
            using var motion = new StreamWriter("Library/TrackingMotion.csv");
            motion.WriteLine("tick,phase,lock,positionMm,rotationDeg");
            ctrl.editorHandRig.leftHandRoot.gameObject.SetActive(false);
            estimator.simulatedNocsScale = 1;
            estimator.guardedPose = true;
            estimator.resolveOrientation = orientation;
            cam.backgroundColor = new Color(.22f, .26f, .32f);
            int locks = 0, recovered = 0;
            for (int i = 0; i < 100; i++)
            {
                double now = 1 + i * .04;
                bool gap = i >= 60 && i < 80;
                float theta = i * .12f;
                cam.transform.SetPositionAndRotation(new Vector3(.016f * Mathf.Sin(theta), 0, 0),
                    Quaternion.Euler(0, 4 * Mathf.Cos(theta), 0));
                prop.SetPositionAndRotation(new Vector3(i < 30 ? 0 : .035f * Mathf.Sin(theta), 0, .27f),
                    Quaternion.Euler(5, i < 30 ? 0 : 24 * Mathf.Sin(theta), -5));
                if (!gap)
                {
                    var previous = RenderTexture.active;
                    cam.Render();
                    RenderTexture.active = target;
                    tex.ReadPixels(new Rect(0, 0, 640, 480), 0, 0, false);
                    RenderTexture.active = previous;
                    var view = new RgbView(640, 480, 407, 407, 319.5f, 239.5f, Matrix4x4.identity, tex.GetPixels32());
                    ctrl.sensorBridge.PublishTestFrame(view, depth.Capture(), now - .035,
                        new Pose(cam.transform.position, cam.transform.rotation));
                }
                bool locked = ctrl.ReplayDeviceStep(now, out var result);
                if (i >= 72 && gap) Require(!locked, "Frozen pose after RGB stream stopped");
                if (i < 60 && locked) locks++;
                if (i >= 80 && locked) recovered++;
                float mm = locked ? 1000f * Vector3.Distance(result.position, prop.position) : float.NaN;
                float degrees = locked ? Quaternion.Angle(result.rotation, prop.rotation) : float.NaN;
                string phase = i < 30 ? "head" : i < 60 ? "moving" : gap ? "noRGB" : "reacquire";
                motion.WriteLine($"{i},{phase},{locked},{mm:F2},{degrees:F2}");
            }
            Debug.Log($"[TrackingMotion] tracked={locks}/60 reacquired={recovered}/20");
            Require(locks >= 45 && recovered >= 15, "Cannot acquire or recover");
            if (orientation)
            {
                RunTurns(ctrl, cam, target, tex, prop, depth);
                CheckDistractors(estimator);
                Debug.Log($"[Cold start] usable={usable[0]}->{usable[1]} flips={flips[0]}->{flips[1]}");
                Require(valid >= previousValid && flips[1] < flips[0] && usable[1] > usable[0],
                    "Clean recognition, pose accuracy or flip regression");
            }
            cam.targetTexture = null;
            target.Release();
            Object.DestroyImmediate(tex);
            Object.DestroyImmediate(target);
            Object.DestroyImmediate(cam.gameObject);
            estimator.ReleaseBenchmark();
            Require(valid >= 54, "Too few valid CAD observations");
        }
    }
}
