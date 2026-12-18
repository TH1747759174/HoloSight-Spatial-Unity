using System;
using System.IO;
using System.Collections.Generic;
using UnityEditor;
using Holosight.Vision;
using SpatialDemo.Runtime;
using UnityEngine;

namespace SpatialDemo.Editor
{
    // Rendering and scoring only. Both controllers consume the same immutable RGB-D frames.
    internal static class OcclusionRegression
    {
        sealed class Frame
        {
            public RgbView image;
            public DepthFrame depth;
            public Pose truth, camera;
            public float hidden;
        }

        const int Count = 76;
        const int CoverStart = 16, Release = 47;
        static readonly string[] Grips = { "pinch", "fingers", "cuff", "palm", "turn", "absent", "reverse", "swap", "emptyHand", "clearTurn", "return" };

        static Transform Part(Transform root, Material material, string name, Vector3 scale)
        {
            var part = GameObject.CreatePrimitive(PrimitiveType.Capsule);
            part.name = name;
            part.layer = SimulatedRgbCamera.SceneLayer;
            part.transform.SetParent(root, false);
            part.transform.localScale = scale;
            part.GetComponent<MeshRenderer>().sharedMaterial = material;
            return part.transform;
        }

        // Additional grasp geometries in metres. The palm and finger surfaces are
        // closer to the camera than the prop, hence present in depth as well as RGB.
        sealed class GripRig
        {
            readonly Transform root = new GameObject("Grip fixture").transform;
            readonly Transform thumb, sleeve, palm;
            readonly Transform[] fingers = new Transform[4];

            public GripRig(Transform source)
            {
                Material skin = source.Find("Palm").GetComponent<MeshRenderer>().sharedMaterial;
                Material cuff = source.Find("WristSleeve").GetComponent<MeshRenderer>().sharedMaterial;
                for (int i = 0; i < 4; i++)
                    fingers[i] = Part(root, skin, "Finger" + i, new Vector3(.013f, .032f, .013f));
                thumb = Part(root, skin, "Thumb", new Vector3(.018f, .026f, .016f));
                sleeve = Part(root, cuff, "Cuff", new Vector3(.063f, .078f, .043f));
                palm = Part(root, skin, "Palm", new Vector3(.067f, .052f, .025f));
            }

            public void Place(int grip, int level, float f, Pose pose)
            {
                root.gameObject.SetActive(f > 0);
                if (f <= 0) return;
                root.SetPositionAndRotation(pose.position, Quaternion.Euler(0, 0, pose.rotation.eulerAngles.z));
                float pressure = f * (.5f + .25f * level);
                int active = grip == 0 ? level + 1 : grip == 1 ? 4 : grip == 2 ? 2 : 0;
                for (int j = 0; j < 4; j++)
                {
                    var finger = fingers[j];
                    finger.gameObject.SetActive(j < active);
                    float dir = grip == 0 ? -1 : 1;
                    finger.localPosition = new Vector3(dir * (.059f - .064f * pressure),
                        (grip == 0 ? .018f : -.032f) + j * .014f, -.025f);
                    finger.localRotation = Quaternion.Euler(0, 0, grip == 0 ? -72 + 4 * j : 79 + 3 * j);
                }
                thumb.gameObject.SetActive(grip == 0);
                thumb.localPosition = new Vector3(.05f - .05f * pressure, -.016f, -.026f);
                thumb.localRotation = Quaternion.Euler(0, 0, -38);
                sleeve.gameObject.SetActive(grip == 2 || grip == 3);
                sleeve.localPosition = new Vector3(.02f, -.114f + .1f * pressure, -.055f);
                sleeve.localRotation = Quaternion.Euler(0, 0, grip == 2 ? 71 : 46);
                palm.gameObject.SetActive(grip == 3);
                palm.localPosition = new Vector3(-.095f + .093f * pressure, .002f, -.036f);
                palm.localRotation = Quaternion.Euler(0, 0, -10);
            }
        }

        static Frame Render(int grip, int level, int tick, SpatialWeekendController ctrl, Camera cam, RenderTexture rt,
            Texture2D tex, Transform prop, SimulatedDepthCamera depth, GripRig rig)
        {
            bool old = grip == 4 || grip == 9 || grip == 10;
            float a = tick * .09f;
            float f = Mathf.SmoothStep(0, 1, Mathf.Min((tick - CoverStart) / 7f, (Release - tick) / 7f));
            float angle = old ? 180 - 3f * tick : (grip == 0 ? 15 : grip == 1 ? 82 : grip == 2 ? 161 : 22)
                + (level == 1 ? -1 : 1) * (tick - 32) * .95f;
            float distance = old ? .39f + .018f * Mathf.Sin(.075f * tick) : .265f + .079f * level + .009f * Mathf.Sin(a);
            if (grip >= 6)
            {
                distance = .34f + .013f * Mathf.Cos(a);
                if (grip == 6) angle = 212f - 1.3f * tick;
                if (grip == 7) angle = 6f + 180f * Mathf.SmoothStep(0, 1, (tick - 25) / 12f);
            }
            var pose = new Pose(new Vector3(.012f * Mathf.Sin(a), .008f * Mathf.Cos(a), distance),
                Quaternion.Euler(8 * Mathf.Cos(a), angle, 11 * Mathf.Sin(.55f * a)));
            if (old)
            {
                float phase = tick * .075f;
                angle = grip == 4 ? 180f - 3f * tick : grip == 9 ? 3f * tick : 3f + 5.7f * (60 - Mathf.Abs(60 - tick));
                distance = (grip == 4 ? .39f : grip == 9 ? .28f : .335f) + .018f * Mathf.Sin(phase);
                pose = new Pose(new Vector3(.016f * Mathf.Sin(phase), .012f * Mathf.Cos(phase), distance),
                    Quaternion.Euler(12 * Mathf.Cos(phase), angle, 17 * Mathf.Sin(.6f * phase)));
            }
            prop.gameObject.SetActive(true);
            prop.SetPositionAndRotation(pose.position, pose.rotation);
            cam.transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity);
            cam.backgroundColor = grip == 4 || (!old && (grip + level) % 2 == 0) ? new Color(.88f, .89f, .90f) : new Color(.27f, .32f, .38f);
            var hand = ctrl.editorHandRig.leftHandRoot.gameObject;
            hand.SetActive(false);
            rig.Place(grip, level, 0, pose);
            // Measure the fraction of actual prop depth pixels hidden by foreground geometry.
            float[] clear = (float[])depth.Capture().RangeMeters.Clone();
            hand.SetActive(old && grip != 9);
            if (grip < 4) rig.Place(grip, level, f, pose);
            if (grip == 6) rig.Place(2, 1, f, pose);
            if (grip == 7) rig.Place(3, 2, f, pose);
            if (grip == 8 && tick >= CoverStart && tick < Release) rig.Place(1, 2, 1, pose);
            bool absent = (grip == 5 || grip == 8) && tick >= CoverStart && tick < Release;
            if (absent) prop.gameObject.SetActive(false);
            var prev = RenderTexture.active;
            cam.Render();
            RenderTexture.active = rt;
            tex.ReadPixels(new Rect(0, 0, 640, 480), 0, 0, false);
            RenderTexture.active = prev;
            if (tick == 12 || tick == 30 || tick == Release || tick == 41 || tick == 44 || (old && tick >= 95 && tick % 3 == 0))
                File.WriteAllBytes($"Library/Grip-{grip}-{level}-{tick}.png", tex.EncodeToPNG());
            var d = depth.Capture();
            int total = 0, hidden = 0;
            for (int j = 0; j < clear.Length; j++)
                if (clear[j] > .08f && clear[j] < .8f)
                {
                    total++;
                    if (d.RangeMeters[j] < clear[j] - .002f) hidden++;
                }
            if (total == 0) throw new InvalidOperationException("No target depth for scoring");
            return new Frame
            {
                image = new RgbView(640, 480, 407, 407, 319.5f, 239.5f, Matrix4x4.identity, tex.GetPixels32()),
                depth = new DepthFrame(d.Width, d.Height, d.Fx, d.Fy, d.Cx, d.Cy, d.DepthToRgb, (float[])d.RangeMeters.Clone()),
                camera = Pose.identity,
                truth = pose,
                hidden = absent ? 1f : hidden / (float)total
            };
        }

        // Run without -quit. Let Unity release its per-frame Temp allocations
        // between small batches, without adding editor idle time to the solve timer.
        internal static void Schedule(SpatialWeekendController ctrl, Camera cam, RenderTexture rt, Texture2D tex,
            Transform prop, SimulatedDepthCamera depth)
        {
            var test = Run(ctrl, cam, rt, tex, prop, depth);
            EditorApplication.LockReloadAssemblies();
            AssetDatabase.DisallowAutoRefresh();
            EditorApplication.update += Next;
            void Next()
            {
                int code = 0;
                try { if (test.MoveNext()) return; }
                catch (Exception ex) { Debug.LogException(ex); code = 1; }
                EditorApplication.update -= Next;
                try
                {
                    test.Dispose();
                    ctrl.onnxEstimator.ReleaseBenchmark();
                    depth.Dispose();
                    cam.targetTexture = null;
                    rt.Release();
                    UnityEngine.Object.DestroyImmediate(rt);
                    UnityEngine.Object.DestroyImmediate(tex);
                    UnityEngine.Object.DestroyImmediate(cam.gameObject);
                }
                catch (Exception ex) { Debug.LogException(ex); code = 1; }
                finally
                {
                    AssetDatabase.AllowAutoRefresh();
                    EditorApplication.UnlockReloadAssemblies();
                }
                Debug.Log($"[Grip] completed code={code}");
                EditorApplication.Exit(code);
            }
        }

        static IEnumerator<int> Run(SpatialWeekendController ctrl, Camera cam, RenderTexture rt, Texture2D tex,
            Transform prop, SimulatedDepthCamera depth)
        {
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
            var estimator = ctrl.onnxEstimator;
            estimator.guardedPose = estimator.resolveOrientation = true;
            var rig = new GripRig(ctrl.editorHandRig.leftHandRoot);
            bool reverse = Environment.GetEnvironmentVariable("HS_REVERSE_AB") == "1";
            using var file = new StreamWriter("Library/Grips.csv");
            file.WriteLine("grip,level,tick,hidden,B,lock,accepted,mm,deg,jump,ms,used,cost,fg,blob,hand,depZ,candidateZ,fragment,blocked,covered,inferenceMs,matchingMs");
            int[] lost = new int[2], flips = new int[2], fresh = new int[2], falseLocks = new int[2];
            int[] after = new int[2], transient = new int[2];
            for (int grip = 0; grip < Grips.Length; grip++)
                for (int level = 0; level < (grip < 4 ? 3 : 1); level++)
                {
                    var frames = new Frame[grip == 4 || grip >= 9 ? 121 : Count];
                    for (int i = 0; i < frames.Length; i++)
                    {
                        frames[i] = Render(grip, level, i, ctrl, cam, rt, tex, prop, depth, rig);
                        if (i % 24 == 23) yield return i;
                    }
                    if (grip == 0 && level == 0)
                        for (int w = 0; w < 4; w++)
                            estimator.EstimatePose(frames[0].image, frames[0].depth, true, out _, out _, out _);
                    bool first = ((grip + level) % 2 == 0) ^ reverse;
                    foreach (bool variant in new[] { first, !first })
                    {
                        ctrl.RestartReplay();
                        estimator.ResetBenchmarkSeed();
                        estimator.recoverOcclusion = variant;
                        int v = variant ? 1 : 0;
                        bool previous = false;
                        Quaternion prev = Quaternion.identity;
                        for (int i = 0; i < frames.Length; i++)
                        {
                            var row = frames[i];
                            double now = 10 + i * .04;
                            ctrl.sensorBridge.PublishTestFrame(row.image, row.depth, now - .035, row.camera);
                            long start = System.Diagnostics.Stopwatch.GetTimestamp();
                            bool locked = ctrl.ReplayDeviceStep(now, out var result);
                            double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - start) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                            float mm = locked ? 1000f * Vector3.Distance(row.truth.position, result.position) : float.NaN;
                            float angle = locked ? Quaternion.Angle(row.truth.rotation, result.rotation) : float.NaN;
                            float jump = previous && locked ? Quaternion.Angle(prev, result.rotation) : float.NaN;
                            file.WriteLine($"{Grips[grip]},{level},{i},{row.hidden:F4},{variant},{locked},{ctrl.ReplayAccepted},{mm:F2},{angle:F2},{jump:F2},{ms:F3},{estimator.LastAtlasUsed},{estimator.LastAtlasCost:F3},{estimator.LastForegroundPixels},{estimator.LastBlobPixels},{estimator.LastHandPixels},{estimator.LastBlobDepthZ:F3},{estimator.LastCandidateZ:F3},{estimator.PartialFit},{estimator.Occluded},{estimator.Covered:F3},{estimator.LastInferenceMs:F3},{estimator.LastAtlasMs:F3}");
                            // The depth masks and known motion are used only after inference.
                            if (row.hidden >= .90f)
                            {
                                if (ctrl.ReplayAccepted) falseLocks[v]++;
                            }
                            else
                            {
                                if (angle > 90f) flips[v]++;
                                if (!locked) lost[v]++;
                                if (ctrl.ReplayAccepted) fresh[v]++;
                                if (frames.Length == Count && i >= Release && i < Release + 13)
                                {
                                    if (angle > 90f) transient[v]++;
                                    if (mm <= 20f && angle <= 25f) after[v]++;
                                }
                            }
                            previous = locked;
                            prev = result.rotation;
                            if (i % 12 == 11) yield return i;
                        }
                    }
                    file.Flush();
                    yield return 0;
                    Debug.Log($"[Grip] {Grips[grip]} {level} complete");
                }
            Debug.Log($"[Grip AB] visibleLost={lost[0]}->{lost[1]} visibleFlips={flips[0]}->{flips[1]} " +
                $"fresh={fresh[0]}->{fresh[1]} blindAccept={falseLocks[0]}->{falseLocks[1]} " +
                $"postReleaseGood={after[0]}->{after[1]} postReleaseFlips={transient[0]}->{transient[1]}");
            if (lost[1] > lost[0] || flips[1] >= flips[0] || fresh[1] < fresh[0] ||
                falseLocks[1] > falseLocks[0] || transient[1] > transient[0] || after[1] < after[0])
                throw new InvalidOperationException("Occlusion or recovery regression");
        }
    }
}
