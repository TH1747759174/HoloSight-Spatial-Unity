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
                float area = TrackingPolicy.AreaZ(203.5f,203.5f,blob);
                Require(Mathf.Abs(area-float.Parse(cols[9])) < .0051f, "area "+line);
                if (cols[0]=="58") { v58++; continue; } // no useDep in 5.8
                float depthZ = float.Parse(cols[8]), mono = float.Parse(cols[7]);
                bool valid = TrackingPolicy.ValidBlob(blob,int.Parse(cols[5]),float.Parse(cols[6])) &&
                    mono > .025f && mono < 2.2f;
                bool use = valid && TrackingPolicy.PlausibleDepth(depthZ, area);
                float value = valid ? TrackingPolicy.BlendZ(area, depthZ, use) : mono;
                Require(use == bool.Parse(cols[11]), "useDep "+line);
                // Both reported depth and output were rounded to centimetres.
                Require(Mathf.Abs(value-float.Parse(cols[10])) <= (use ? .00861f : .0051f), "Z "+line);
                if (use) fused++; else if (valid) areaOnly++;
                v59++;
            }
            Require(v58==40 && v59==26 && fused==4 && areaOnly==8, "Incomplete log fixtures");
            long id = 0;
            Require(TrackingPolicy.Consume(1,1,1.04,ref id) && !TrackingPolicy.Consume(1,1,1.08,ref id) &&
                !TrackingPolicy.Consume(2,1,1.3,ref id), "Duplicate or stale VST");
            Require(TrackingPolicy.DepthFresh(1.1,1.04,1.03) && !TrackingPolicy.DepthFresh(1.1,1.04,.96) &&
                !TrackingPolicy.DepthFresh(1.5,1.04,1.04), "Stale depth");
            Require(!TrackingPolicy.HeadReady(Pose.identity,false) &&
                TrackingPolicy.HeadReady(new Pose(Vector3.zero,Quaternion.Euler(0,15,0)),false), "HMD gate");
            var mat = new float[16];
            Require(!SpatialMlSensorBridge.TryConvertRhRowMajorToUnityPose(mat,out _), "Zero extrinsic");
            mat[0]=mat[5]=mat[10]=mat[15]=1;
            mat[3]=-.032f; mat[11]=-.04f;
            Require(SpatialMlSensorBridge.TryConvertRhRowMajorToUnityPose(mat,out var e) &&
                Vector3.Distance(e.position,new Vector3(-.032f,0,.04f))<1e-5f,"Optical basis");
            mat[0]=-1;
            Require(!SpatialMlSensorBridge.TryConvertRhRowMajorToUnityPose(mat,out _), "Reflection");
            var gate = new ObservationGate();
            Pose a = new Pose(Vector3.forward,Quaternion.identity), spike = new Pose(Vector3.right,Quaternion.identity);
            Require(gate.Accept(0,a,a,Vector3.zero,.04f,false,out _), "First");
            Require(!gate.Accept(.04,spike,a,Vector3.zero,.04f,true,out _) && gate.LastAccepted==0, "Spike");
            Require(gate.Accept(.08,a,a,Vector3.zero,.04f,true,out _), "Recovery");
            Require(!gate.Accept(.12,spike,a,Vector3.zero,.04f,true,out _) &&
                gate.Accept(.16,spike,a,Vector3.zero,.04f,true,out bool reset) && reset, "Confirmed jump");
            Require(gate.Expired(.7), "No-seed timeout");
            foreach (int n in new[] { 601, 700, 1000, 1199, 5400 })
            {
                int last = -1;
                for (int i=0; i<600; i++)
                {
                    int sample = TrackingPolicy.SampleIndex(i,n,600);
                    Require(sample>last && sample<n, "Repeated or invalid sample");
                    last=sample;
                }
                Require(last>=n-5, "Truncated rows");
            }
            Debug.Log("[TrackingPolicy] 66 area checks, 26 device branch checks and state/geometry checks passed");
        }

        public static void Run()
        {
            Require(Application.isBatchMode, "Run in a disposable batch-mode scene.");
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            Unity.Collections.NativeLeakDetection.Mode = Unity.Collections.NativeLeakDetectionMode.EnabledWithStackTrace;
            CheckPolicy();
            SpatialDemoBuilder.RunV5AutomatedTests();
            EditorSceneManager.OpenScene("Assets/SpatialDemo/Scenes/SpatialTestDemo.unity");
            var ctrl = Object.FindFirstObjectByType<SpatialWeekendController>();
            var estimator = ctrl.onnxEstimator;
            estimator.simulateDevice = true;
            Require(estimator.TryInitialize(), estimator.ActiveBackendName);
            foreach (float scale in new[] { 1f, .6f, .5f, .4f })
            {
                float plain = estimator.ProbeDepth(.5f, scale, .5f, false);
                float joint = estimator.ProbeDepth(.5f, scale, .5f, true);
                Debug.Log($"[GN] scale={scale} mono={plain:F5} joint={joint:F5}");
                Require(Mathf.Abs(plain - scale * .5f) < .01f && Mathf.Abs(joint-.5f)<.005f, "Scale probe failed");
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
            using var depth = new SimulatedDepthCamera(cam.transform) { SimulateNoise = false };
            using var csv = new StreamWriter("Library/TrackingRegression.csv");
            csv.WriteLine("sample,distance,yaw,white,scale,scenario,ok,fg,blob,inliers,monoZ,depZ,outZ,positionMm,rotationDeg,guarded,refined,refineMs");
            int valid = 0;
            int acceptedWall = 0;
            for (int i = 0; i < 72; i++)
            {
                int step = i % 12;
                ctrl.editorHandRig.leftHandRoot.gameObject.SetActive(i < 36);
                float z = new[] { .25f, .45f, .65f }[(i / 12) % 3];
                bool white = step >= 6;
                float yaw = (step % 6) * 60f;
                cam.backgroundColor = white ? new Color(.91f,.91f,.91f) : new Color(.22f,.26f,.32f);
                cam.transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity);
                prop.SetPositionAndRotation(new Vector3(.012f, .005f, z), Quaternion.Euler(8f,yaw,-6f));
                var old = RenderTexture.active;
                cam.Render();
                RenderTexture.active = target;
                tex.ReadPixels(new Rect(0,0,640,480),0,0,false);
                RenderTexture.active = old;
                if (step == 0 || step == 6)
                    File.WriteAllBytes($"Library/Tracking-{i}.png",tex.EncodeToPNG());
                var pixels = tex.GetPixels32();
                var view = new RgbView(640,480,407,407,319.5f,239.5f,Matrix4x4.identity,pixels);
                var frame = depth.Capture();
                foreach (var mode in new[] { "clean", "contract", "wall", "dropout" })
                {
                    if (mode == "wall")
                        for (int y=0;y<frame.Height;y++)
                        for (int x=0;x<frame.Width;x++)
                            frame.RangeMeters[y*frame.Width+x] = 1.25f * new Vector3(
                                (x-frame.Cx)/frame.Fx,(y-frame.Cy)/frame.Fy,1f).magnitude;
                    foreach (bool guarded in new[] { false, true })
                    {
                        estimator.guardedPose = guarded;
                        estimator.ResetBenchmarkSeed();
                        float scale = mode == "clean" ? 1f : .4f + .1f * (i%3);
                        estimator.simulatedNocsScale = scale;
                        bool ok = estimator.EstimatePose(view,frame,mode != "dropout",out var pos,out var rot,out _);
                        if (guarded && ok && mode=="clean") valid++;
                        if (guarded && mode=="wall" && estimator.LastDepthUsedForZ) acceptedWall++;
                        float mm = ok ? 1000f*Vector3.Distance(pos,prop.position) : float.NaN;
                        float angle = ok ? Quaternion.Angle(rot,prop.rotation) : float.NaN;
                        csv.WriteLine($"{i},{z},{yaw},{white},{scale},{mode},{ok},{estimator.LastForegroundPixels},{estimator.LastBlobPixels},{estimator.LastInliers},{estimator.LastMonocularZ:F4},{estimator.LastBlobDepthZ:F4},{estimator.LastCandidateZ:F4},{mm:F2},{angle:F2},{guarded},{estimator.LastRefined},{estimator.LastRefineMs:F3}");
                    }
                }
            }
            Require(acceptedWall == 0, "Background depth accepted");
            Debug.Log($"[TrackingRegression] clean={valid}/72 backend={estimator.ActiveBackendName}");
            // Run the real controller continuously at simulated 25 Hz. Image formation
            // alone uses the prop transform. The estimator sees RGB, depth and camera pose.
            using var motion = new StreamWriter("Library/TrackingMotion.csv");
            motion.WriteLine("tick,phase,lock,positionMm,rotationDeg");
            ctrl.editorHandRig.leftHandRoot.gameObject.SetActive(false);
            estimator.simulatedNocsScale = 1;
            estimator.guardedPose = true;
            cam.backgroundColor = new Color(.22f,.26f,.32f);
            int locks = 0, recovered = 0;
            for (int i=0; i<100; i++)
            {
                double now = 1 + i * .04;
                bool gap = i >= 60 && i < 80;
                float theta = i * .12f;
                cam.transform.SetPositionAndRotation(new Vector3(.016f*Mathf.Sin(theta),0,0),
                    Quaternion.Euler(0,4*Mathf.Cos(theta),0));
                prop.SetPositionAndRotation(new Vector3(i<30 ? 0 : .035f*Mathf.Sin(theta),0,.27f),
                    Quaternion.Euler(5, i<30 ? 0 : 24*Mathf.Sin(theta), -5));
                if (!gap)
                {
                    var previous = RenderTexture.active;
                    cam.Render();
                    RenderTexture.active = target;
                    tex.ReadPixels(new Rect(0,0,640,480),0,0,false);
                    RenderTexture.active = previous;
                    var view = new RgbView(640,480,407,407,319.5f,239.5f,Matrix4x4.identity,tex.GetPixels32());
                    ctrl.sensorBridge.PublishTestFrame(view,depth.Capture(),now-.035,
                        new Pose(cam.transform.position,cam.transform.rotation));
                }
                bool locked = ctrl.ReplayDeviceStep(now,out var result);
                if (i>=72 && gap) Require(!locked, "Frozen pose after RGB stream stopped");
                if (i<60 && locked) locks++;
                if (i>=80 && locked) recovered++;
                float mm = locked ? 1000f*Vector3.Distance(result.position,prop.position) : float.NaN;
                float degrees = locked ? Quaternion.Angle(result.rotation,prop.rotation) : float.NaN;
                string phase = i<30 ? "head" : i<60 ? "moving" : gap ? "noRGB" : "reacquire";
                motion.WriteLine($"{i},{phase},{locked},{mm:F2},{degrees:F2}");
            }
            Debug.Log($"[TrackingMotion] tracked={locks}/60 reacquired={recovered}/20");
            Require(locks >= 45 && recovered >= 15, "Cannot acquire or recover");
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
