using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ByteDance.PICO.XR;
using Holosight.Vision;
using SpatialDemo.Runtime;
using TMPro;
using Unity.InferenceEngine;
using UnityEditor;
using UnityEditor.Build.Player;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem.UI;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.TextCore.LowLevel;
using UnityEngine.UI;

namespace SpatialDemo.Editor
{
    /// <summary>
    /// V2 VisionOS-Grade 《HoloSight Spatial Weekend Test Demo》 Builder, Stills Verifier & 1080p 6-Act Video Recorder:
    ///   - 100% PICO Unity SDK Spatial Mode (`isSpatialAdapter=true`, `PICO_MS_SDK`, `XR_HANDS`)
    ///   - Frosted-Glass 9-sliced VisionOS UI (soft shadows + top specular glass sheen + luminous rounded rims — ZERO custom UI shaders!)
    ///   - Streamlined 5-Key Bottom VisionOS Dock + Top Dynamic Island + Collapsible Pinch-Draggable Inspector + SpatialML Depth Lab + 3D Part Callout
    ///   - Articulated Editor-only 3D Left & Right Bare Human Hands for real-feel 6-Act flow showcase video (auto-hidden on headset!)
    /// </summary>
    public static class SpatialDemoBuilder
    {
        private const string ScenePath   = "Assets/SpatialDemo/Scenes/SpatialTestDemo.unity";
        private const string FontTtfPath = "Assets/WeekendDemo/Fonts/DengXian_Temp.ttf";
        private const string FontSdfPath = "Assets/SpatialDemo/SpatialDemo_CJK_SDF.asset";
        private const string MatDir      = "Assets/SpatialDemo/Materials";
        private const string StillsOut      = @"C:\Users\JingwenZhang\.gemini\antigravity\brain\fc5eb567-cbed-4ecd-bcbc-46f4b9b68072\scratch\spatial_demo_v2_stills";
        private const string VideoFrames    = @"C:\Users\JingwenZhang\.gemini\antigravity\brain\fc5eb567-cbed-4ecd-bcbc-46f4b9b68072\scratch\spatial_mvp_frames";
        private const string VideoFrames2K  = @"C:\Users\JingwenZhang\.gemini\antigravity\brain\fc5eb567-cbed-4ecd-bcbc-46f4b9b68072\scratch\spatial_mvp_2k_frames";
        private const string MvpMetricsCsv  = @"C:\Users\JingwenZhang\.gemini\antigravity\brain\fc5eb567-cbed-4ecd-bcbc-46f4b9b68072\scratch\mvp_showcase_metrics.csv";
        private const string ZeroCheatFrames = @"C:\Users\JingwenZhang\.gemini\antigravity\brain\fc5eb567-cbed-4ecd-bcbc-46f4b9b68072\scratch\spatial_zerocheat_frames";
        private const string ZeroCheatCsv    = @"C:\Users\JingwenZhang\.gemini\antigravity\brain\fc5eb567-cbed-4ecd-bcbc-46f4b9b68072\scratch\zero_cheat_metrics.csv";

        private static readonly string[] GroupKeys = { "case", "cell", "mid", "rail", "board", "stick", "front" };
        // Back-to-front holographic X-Ray queue ordering: case/cell/mid -> front -> PCB -> 6HLa stick -> SL/SR ribbons on top!
        private static readonly int[] GroupQueues  = { 3012, 3018, 3022, 3038, 3028, 3034, 3025 };
        private static readonly float[] ExplodedZOffsets = { 0.032f, 0.021f, 0.011f, 0.003f, -0.006f, -0.017f, -0.028f };
        private static readonly Matrix4x4 CanonicalMetersFromFbx =
            Matrix4x4.Translate(new Vector3(0f, -0.051f, 0f)) * Matrix4x4.Rotate(Quaternion.Euler(0f, 180f, 0f));

        [MenuItem("HoloSight Spatial/2. Verify Android Spatial Player Scripts (Dry-Run)")]
        public static void VerifyAndroidSpatialPlayerScripts()
        {
            var settings = new ScriptCompilationSettings
            {
                group = BuildTargetGroup.Android,
                target = BuildTarget.Android,
                options = ScriptCompilationOptions.None
            };
            string outDir = Path.GetFullPath("Temp/AndroidSpatialScriptVerify");
            if (Directory.Exists(outDir)) Directory.Delete(outDir, true);
            Directory.CreateDirectory(outDir);
            var res = PlayerBuildInterface.CompilePlayerScripts(settings, outDir);
            int asmCount = res.assemblies != null ? res.assemblies.Count : 0;
            Debug.Log($"[SpatialDemoBuilder] Android Spatial Player Script Verification COMPLETE: assemblies={asmCount}");
            if (asmCount == 0) throw new InvalidOperationException("Android spatial player script compilation returned 0 assemblies!");
        }

        [MenuItem("HoloSight Spatial/3. Run Automated Tests")]
        public static void RunV5AutomatedTests()
        {
            int pass = 0, fail = 0;
            void Check(string name, bool ok, string detail = "")
            {
                if (ok) { pass++; Debug.Log($"[V5-TEST PASS] {name}{(string.IsNullOrEmpty(detail) ? "" : " | " + detail)}"); }
                else { fail++; Debug.LogError($"[V5-TEST FAIL] {name}{(string.IsNullOrEmpty(detail) ? "" : " | " + detail)}"); }
            }

            // 1. Voice Intent Parser 16-Case Matrix
            var cases = new (string text, SpatialCommandKind kind, int intArg)[]
            {
                ("把主板拿出来", SpatialCommandKind.PullOutPart, 2),
                ("取出摇杆", SpatialCommandKind.PullOutPart, 3),
                ("揪出电池", SpatialCommandKind.PullOutPart, 1),
                ("把排线拖出来", SpatialCommandKind.PullOutPart, 0),
                ("放回去", SpatialCommandKind.ReturnPulledPart, 0),
                ("归位", SpatialCommandKind.ReturnPulledPart, 0),
                ("放大一点", SpatialCommandKind.ScalePulledPart, 0),
                ("缩小", SpatialCommandKind.ScalePulledPart, 0),
                ("高危排线", SpatialCommandKind.ToggleHighRiskRibbons, 0),
                ("并排拆解", SpatialCommandKind.SetViewMode, (int)SpatialXRayViewMode.SideBySideExploded),
                ("合拢", SpatialCommandKind.SetViewMode, (int)SpatialXRayViewMode.FullBodyFusion),
                ("头瞄焦点", SpatialCommandKind.SetViewMode, (int)SpatialXRayViewMode.HeadGazeFocus),
                ("看主板", SpatialCommandKind.FocusPart, 2),
                ("下一层", SpatialCommandKind.CycleLayerPeel, -1),
                ("打开面板", SpatialCommandKind.SetInspectorVisible, 0),
                ("重新扫描", SpatialCommandKind.RescanCalibration, 0),
            };
            int voiceOk = 0;
            foreach (var c in cases)
            {
                bool matched = SpatialVoiceController.TryParseChineseIntent(c.text, out var cmd);
                bool exact = matched && cmd.kind == c.kind && (c.kind != SpatialCommandKind.PullOutPart && c.kind != SpatialCommandKind.FocusPart && c.kind != SpatialCommandKind.SetViewMode || cmd.intArg == c.intArg);
                if (exact) voiceOk++;
                else Debug.LogError($"[V5-TEST] Voice mismatch for '{c.text}': matched={matched} kind={cmd.kind} arg={cmd.intArg}");
            }
            Check("Voice Intent Parser (16 Chinese utterances)", voiceOk == cases.Length, $"{voiceOk}/{cases.Length}");

            // 2. Scene Graph & Pre-Built 3D Specimen Pool Integrity
            var sc = EditorSceneManager.OpenScene(ScenePath, OpenSceneMode.Single);
            var ctrl = UnityEngine.Object.FindFirstObjectByType<SpatialWeekendController>();
            Check("SpatialWeekendController present", ctrl != null);
            Check("CommandBus / SpecimenManager / GestureController / VoiceController wired",
                ctrl != null && ctrl.commandBus != null && ctrl.specimenManager != null && ctrl.gestureController != null && ctrl.voiceController != null);
            if (ctrl != null && ctrl.specimenManager != null)
            {
                int validSpecs = 0;
                for (int i = 0; i < 4; i++)
                {
                    var rt = ctrl.specimenManager.specimenRoots != null && i < ctrl.specimenManager.specimenRoots.Length ? ctrl.specimenManager.specimenRoots[i] : null;
                    var col = ctrl.specimenManager.specimenColliders != null && i < ctrl.specimenManager.specimenColliders.Length ? ctrl.specimenManager.specimenColliders[i] : null;
                    int meshes = rt != null ? rt.GetComponentsInChildren<MeshFilter>(true).Length : 0;
                    if (rt != null && col != null && meshes > 0) validSpecs++;
                }
                Check("4 Pre-Built 3D CAD Specimen Sub-Assemblies + Colliders", validSpecs == 4, $"{validSpecs}/4");
                Check("Specimen Plaque / ReturnBtn / Tether / SnapHalo wired",
                    ctrl.specimenManager.plaqueRoot != null && ctrl.specimenManager.returnBtnRoot != null &&
                    ctrl.specimenManager.tetherBar != null && ctrl.specimenManager.snapHaloRing != null);
                Check("Top Calib Button + 3D Calibration Orb + 4 Part Buttons with Colliders",
                    ctrl.topLockFollowBtnBg != null && ctrl.topLockFollowBtnBg.GetComponent<BoxCollider>() != null &&
                    ctrl.topLockFollowBtnLabel != null && ctrl.calibrationOrbRoot != null &&
                    ctrl.calibrationOrbCollider != null &&
                    ctrl.focusPartBtnBgs != null && ctrl.focusPartBtnBgs.Length == 4 &&
                    ctrl.focusPartBtnBgs[2].GetComponent<BoxCollider>() != null &&
                    ctrl.focusPartBadgeTexts != null && ctrl.focusPartBadgeTexts.Length == 4 &&
                    ctrl.focusPartBadgeTexts[2] != null);
                Check("V5.1 Ergonomics: TopIsland Ellipsis + Chime SFX + Enlarged ReturnPill",
                    ctrl.topStatusLineText != null && ctrl.topStatusLineText.overflowMode == TextOverflowModes.Ellipsis &&
                    ctrl.completeChimeClip != null &&
                    ctrl.specimenManager.returnBtnBg != null &&
                    ctrl.specimenManager.returnBtnBg.rectTransform.sizeDelta.x >= 280f);
            }

            // 3. PICO Spatial Engine Compliance & Manifest Permissions
            string manifest = File.ReadAllText(Path.GetFullPath("Assets/Plugins/Android/AndroidManifest.xml"));
            bool permsOk = manifest.Contains("android.permission.CAMERA") &&
                           manifest.Contains("android.permission.RECORD_AUDIO") &&
                           manifest.Contains("android.permission.INTERNET") &&
                           manifest.Contains("com.picovr.permission.SPATIAL_DATA") &&
                           manifest.Contains("com.picovr.permission.HAND_TRACKING");
            Check("AndroidManifest 5 Required Permissions", permsOk);

            var saSettings = AssetDatabase.LoadAssetAtPath<ScriptableObject>("Assets/Settings/SpatialAdapterRuntimeSettings.asset");
            if (saSettings != null)
            {
                var so = new SerializedObject(saSettings);
                bool saOk = so.FindProperty("m_enableSpatialAdapter").boolValue &&
                            !so.FindProperty("m_enableDynamicLights").boolValue &&
                            so.FindProperty("m_disableUnlitTonemapping").boolValue;
                Check("SpatialAdapterRuntimeSettings (IBL-only, SpatialAdapter=1, UnlitNoTonemap=1)", saOk);
            }

            string voiceCfgPath = Path.GetFullPath("Assets/Resources/HoloSightVoiceConfig.json");
            Check("HoloSightVoiceConfig.json exists & valid JSON",
                File.Exists(voiceCfgPath) && JsonUtility.FromJson<HoloSightVoiceConfigData>(File.ReadAllText(voiceCfgPath)) != null);
            Check("Hologram preview toggle wired & enabled by default",
                ctrl != null && ctrl.hologramToggleBtnBg != null && ctrl.hologramToggleBtnLabel != null && ctrl.hologramPreviewEnabled);
            Check("Model Library tab & Digital Twin pedestal wired",
                ctrl != null && ctrl.inspectorTabPartsBg != null && ctrl.inspectorTabLibraryBg != null &&
                ctrl.inspectorPartsPage != null && ctrl.inspectorLibraryPage != null &&
                ctrl.libraryHologramBtnBg != null && ctrl.hologramPedestalRoot != null);
            Check("V5.8 Top Island Lock/Rebuild/Exit + Left-Pinned Opacity Slider wired",
                ctrl != null && ctrl.topLockFollowBtnBg != null && ctrl.topLockFollowBtnBg.GetComponent<BoxCollider>() != null &&
                ctrl.topRebuildBtnBg != null && ctrl.topRebuildBtnBg.GetComponent<BoxCollider>() != null &&
                ctrl.topExitBtnBg != null && ctrl.topExitBtnBg.GetComponent<BoxCollider>() != null &&
                ctrl.opacityFillRect != null && ctrl.opacityFillRect.pivot.x < 0.01f);

            Debug.Log($"[V5-TEST SUMMARY] PASS={pass} FAIL={fail}");
            if (fail > 0) throw new InvalidOperationException($"V5 Automated Tests failed: {fail} failures!");
        }

        [MenuItem("HoloSight Spatial/4. Build PICO Spatial APK")]
        public static void BuildSpatialAndroidApk()
        {
            EnsurePicoSpatialModeConfig();
            EditorUserBuildSettings.exportAsGoogleAndroidProject = false;
            // Back up the full Editor scene byte-for-byte before stripping Editor-only preview bench/camera for real PICO Space Pro!
            string absScene = Path.GetFullPath(ScenePath);
            string bakScene = Path.GetFullPath("Temp/SpatialTestDemo.unity.editor_bak");
            Directory.CreateDirectory(Path.GetDirectoryName(bakScene));
            File.Copy(absScene, bakScene, true);

            var opened = EditorSceneManager.OpenScene(ScenePath, OpenSceneMode.Single);
            var ctrl = UnityEngine.Object.FindFirstObjectByType<SpatialWeekendController>();
            if (ctrl != null)
            {
                // 1. DESTROY Editor-only overlay camera & sub-mm Blender physical bench so AssimpLoader NEVER hits empty-bbox warnings or 16s load delay!
                if (ctrl.editorOverlayCamera != null)
                {
                    if (ctrl.mainCamera != null)
                    {
                        ctrl.mainCamera.GetUniversalAdditionalCameraData()?.cameraStack?.Remove(ctrl.editorOverlayCamera);
                        ctrl.mainCamera.cullingMask = ~0;
                    }
                    UnityEngine.Object.DestroyImmediate(ctrl.editorOverlayCamera.gameObject);
                    ctrl.editorOverlayCamera = null;
                }
                if (ctrl.editorTestBenchGroup != null)
                {
                    UnityEngine.Object.DestroyImmediate(ctrl.editorTestBenchGroup.gameObject);
                    ctrl.editorTestBenchGroup = null;
                }

                // 2. Keep ALL SpatialAdapter roots ACTIVE at export time (prevents libspatialadapter_backend.so UpdateCollisionComponent SIGSEGV on inactive UidManager nodes!)
                //    Runtime hides closed panels cleanly via localScale = Vector3.zero without destroying native SceneEntities.
                Transform[] forceActive =
                {
                    ctrl.superimposedInternalsRoot,
                    ctrl.sideBySideExplodedRoot,
                    ctrl.inspectorCardRoot,
                    ctrl.depthDiagHudRoot,
                    ctrl.calloutRoot,
                    ctrl.scanSweepBeamBar,
                    ctrl.headFocusReticleRing,
                    ctrl.trackingBracketCage,
                    ctrl.hologramPedestalRoot,
                    ctrl.calibrationOrbRoot,
                    ctrl.specimenManager != null ? ctrl.specimenManager.specimensContainerRoot : null,
                    ctrl.gestureController != null ? ctrl.gestureController.gestureChargeRing : null
                };
                foreach (var tf in forceActive)
                {
                    if (tf != null)
                    {
                        foreach (var child in tf.GetComponentsInChildren<Transform>(true))
                            child.gameObject.SetActive(true);
                    }
                }
                // Place UI stage at natural seated/standing eye height in Stage Space before first HMD frame arrives (never down at y=0 floor!)
                if (ctrl.uiStageRoot != null)
                {
                    ctrl.uiStageRoot.SetPositionAndRotation(new Vector3(0f, 1.30f, 1.14f), Quaternion.identity);
                    ctrl.uiStageRoot.localScale = Vector3.one * 2.42f;
                }
                EditorUtility.SetDirty(ctrl);
                EditorSceneManager.SaveScene(opened);
            }

            string outPath = Environment.GetEnvironmentVariable("HOLOSIGHT_APK_PATH");
            if (string.IsNullOrWhiteSpace(outPath))
                outPath = @"E:\XRayBench_Deliverables\HoloSight_SpatialWeekendDemo.apk";
            outPath = Path.GetFullPath(outPath);
            Directory.CreateDirectory(Path.GetDirectoryName(outPath));
            var opts = new BuildPlayerOptions
            {
                scenes = new[] { ScenePath },
                locationPathName = outPath,
                target = BuildTarget.Android,
                options = BuildOptions.None
            };
            BuildReport rep;
            try { rep = BuildPipeline.BuildPlayer(opts); }
            finally
            {
                // Restore the exact original Editor scene byte-for-byte so Editor preview bench & overlay camera remain 100% intact!
                if (File.Exists(bakScene))
                {
                    File.Copy(bakScene, absScene, true);
                    AssetDatabase.ImportAsset(ScenePath, ImportAssetOptions.ForceSynchronousImport);
                    EditorSceneManager.OpenScene(ScenePath, OpenSceneMode.Single);
                }
            }
            if (rep.summary.result != BuildResult.Succeeded)
                throw new InvalidOperationException($"Spatial APK Build failed: {rep.summary.result}, errors={rep.summary.totalErrors}");
            Debug.Log($"[SpatialDemoBuilder] Spatial APK Build SUCCEEDED: {outPath} ({rep.summary.totalSize / (1024f * 1024f):F1} MB)");
        }

        [MenuItem("HoloSight Spatial/5. Rebuild Scene, Test, Build and Freeze GPU Export")]
        public static void RebuildTestBuildGpuAndFreeze()
        {
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
                throw new InvalidOperationException("RebuildTestBuildGpuAndFreeze MUST run with a real GPU (no -nographics)!");
            BuildSpatialTestScene();
            RunV5AutomatedTests();
            BuildSpatialAndroidApk();
            SpatialGpuGlbGuardPostScene.FreezeCurrentGpuSpatialExport();
            Debug.Log("[SpatialDemoBuilder] RebuildTestBuildGpuAndFreeze COMPLETE 100%!");
        }

        public static void RenderAppIconLayers1024()
        {
            string outDir = @"E:\XRayBench_Deliverables\VibeLab_Assets_Staging\icon_layers";
            Directory.CreateDirectory(outDir);
            string bgSrc = @"C:\Users\JingwenZhang\.gemini\antigravity\brain\fc5eb567-cbed-4ecd-bcbc-46f4b9b68072\holosight_icon_bg_1796807324746.jpg";

            // Build a clean isolated studio scene to render our EXACT 77-part White OLED Joy-Con + Emerald PCB + Amber Flex + Cyan X-Ray Ring with TRUE RGBA alpha!
            var prevScene = EditorSceneManager.GetActiveScene().path;
            var sc = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            RenderSettings.ambientMode = AmbientMode.Trilight;
            RenderSettings.ambientSkyColor = new Color(0.88f, 0.94f, 1.00f);
            RenderSettings.ambientEquatorColor = new Color(0.44f, 0.56f, 0.68f);
            RenderSettings.ambientGroundColor = new Color(0.14f, 0.20f, 0.28f);

            MakeStudioLight("IconKey", new Color(1.00f, 0.99f, 0.97f), 1.45f, Quaternion.Euler(32f, -36f, 0f));
            MakeStudioLight("IconRim", new Color(0.28f, 0.88f, 1.00f), 1.15f, Quaternion.Euler(-16f, 145f, 0f));
            MakeStudioLight("IconFill", new Color(0.76f, 0.90f, 1.00f), 0.72f, Quaternion.Euler(14f, 52f, 0f));

            GameObject heroRoot = new GameObject("IconHero");
            heroRoot.transform.rotation = Quaternion.Euler(12f, -20f, -15f);

            // 1. Mount real 77-part internal CAD assembly in high-contrast X-Ray jewel materials
            GameObject intFbx = AssetDatabase.LoadAssetAtPath<GameObject>("Assets/Holosight/Models/RightJoyConInternals.fbx");
            if (intFbx != null)
            {
                GameObject tmp = (GameObject)PrefabUtility.InstantiatePrefab(intFbx);
                tmp.transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity);
                foreach (var mf in tmp.GetComponentsInChildren<MeshFilter>(true))
                {
                    if (mf.sharedMesh == null) continue;
                    string lower = mf.name.ToLowerInvariant();
                    if (lower.Contains("hollow")) continue;
                    int g = ResolveGroupIndex(lower);
                    string k = ResolveColorKey(lower);
                    Color c = ResolveSolidColor(g, k);
                    if (k == "mask") c = new Color(0.04f, 0.86f, 0.52f, 1f);
                    else if (k == "trace") c = new Color(0.22f, 1.00f, 0.68f, 1f);
                    else if (k == "amber") c = new Color(1.00f, 0.54f, 0.08f, 1f);
                    else if (k == "blueflex") c = new Color(0.14f, 0.84f, 1.00f, 1f);
                    else if (k == "pouch") c = new Color(0.14f, 0.38f, 0.68f, 1f);
                    else if (k == "plastic" && g == 0) continue; // Keep crystal cutaway open so emerald PCB & amber flex shine!
                    else if (k == "carrier") c = new Color(0.18f, 0.24f, 0.32f, 0.55f);

                    Material m = new Material(Shader.Find("Universal Render Pipeline/Lit"));
                    m.SetColor("_BaseColor", c);
                    bool metal = (k == "steel" || k == "gold" || k == "copper" || k == "tin");
                    m.SetFloat("_Metallic", metal ? 0.82f : 0.16f);
                    m.SetFloat("_Smoothness", metal ? 0.78f : 0.54f);
                    if (k == "mask" || k == "trace" || k == "amber" || k == "blueflex" || k == "gold" || k == "redwire")
                    {
                        m.EnableKeyword("_EMISSION");
                        m.SetColor("_EmissionColor", c * 0.68f);
                    }
                    Matrix4x4 rel = CanonicalMetersFromFbx * tmp.transform.worldToLocalMatrix * mf.transform.localToWorldMatrix;
                    CreateMeshNode(heroRoot.transform, mf.name, mf.sharedMesh, m, rel.GetColumn(3), rel.rotation, rel.lossyScale);
                }
                UnityEngine.Object.DestroyImmediate(tmp);
            }

            // 2. Translucent sculpted ceramic-white outer glass shell silhouette (clean half-ghost cutaway!)
            GameObject physFbx = AssetDatabase.LoadAssetAtPath<GameObject>("Assets/Holosight/Models/RightJoyCon.fbx");
            if (physFbx != null)
            {
                GameObject shell = (GameObject)PrefabUtility.InstantiatePrefab(physFbx);
                shell.transform.SetParent(heroRoot.transform, false);
                shell.transform.localPosition = new Vector3(0.000f, -0.051f, 0.000f);
                shell.transform.localRotation = Quaternion.Euler(0f, 180f, 0f);
                shell.transform.localScale = Vector3.one;
                Material glassShell = new Material(Shader.Find("Universal Render Pipeline/Lit"));
                glassShell.SetColor("_BaseColor", new Color(0.92f, 0.96f, 1.00f, 0.20f));
                glassShell.SetColor("_EmissionColor", new Color(0.08f, 0.24f, 0.38f));
                glassShell.EnableKeyword("_EMISSION");
                glassShell.SetFloat("_Metallic", 0.08f);
                glassShell.SetFloat("_Smoothness", 0.92f);
                glassShell.SetFloat("_Surface", 1f);
                glassShell.SetInt("_SrcBlend", (int)BlendMode.SrcAlpha);
                glassShell.SetInt("_DstBlend", (int)BlendMode.OneMinusSrcAlpha);
                glassShell.SetInt("_ZWrite", 0);
                glassShell.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
                glassShell.SetOverrideTag("RenderType", "Transparent");
                glassShell.renderQueue = 3100;
                foreach (var mr in shell.GetComponentsInChildren<MeshRenderer>(true))
                {
                    string ln = mr.name.ToLowerInvariant();
                    if (ln.Contains("key") || ln.Contains("stick") || ln.Contains("home") || ln.Contains("rail"))
                    {
                        Material dm = new Material(Shader.Find("Universal Render Pipeline/Lit"));
                        dm.SetColor("_BaseColor", new Color(0.14f, 0.17f, 0.22f, 0.88f));
                        dm.SetFloat("_Smoothness", 0.62f);
                        mr.sharedMaterial = dm;
                    }
                    else mr.sharedMaterial = glassShell;
                }
            }

            // 3. Signature luminous ice-cyan X-Ray optical scan ring & precision framing arc (compact inside 66% safe circle!)
            Material ringMat = new Material(Shader.Find("Universal Render Pipeline/Unlit"));
            ringMat.SetColor("_BaseColor", new Color(0.24f, 0.94f, 1.00f, 0.96f));
            GameObject ringRoot = new GameObject("OpticalScanRing");
            ringRoot.transform.SetParent(heroRoot.transform, false);
            ringRoot.transform.localRotation = Quaternion.Euler(68f, 8f, 18f);
            const int segs = 48;
            float rRing = 0.041f;
            for (int i = 0; i < segs; i++)
            {
                float a = (i / (float)segs) * Mathf.PI * 2f;
                GameObject s = GameObject.CreatePrimitive(PrimitiveType.Cube);
                UnityEngine.Object.DestroyImmediate(s.GetComponent<Collider>());
                s.transform.SetParent(ringRoot.transform, false);
                s.transform.localPosition = new Vector3(Mathf.Cos(a) * rRing, Mathf.Sin(a) * rRing, 0f);
                s.transform.localRotation = Quaternion.Euler(0f, 0f, a * Mathf.Rad2Deg + 90f);
                s.transform.localScale = new Vector3(2f * Mathf.PI * rRing / segs * 1.15f, 0.0024f, 0.0024f);
                s.GetComponent<MeshRenderer>().sharedMaterial = ringMat;
            }

            // Orthographic/telephoto studio camera sized so ENTIRE hero + ring fits comfortably inside inner 74% circular safe zone!
            GameObject cGo = new GameObject("IconCam");
            var cam = cGo.AddComponent<Camera>();
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = new Color(0f, 0f, 0f, 0f); // TRUE RGBA alpha = 0!
            cam.orthographic = false;
            cam.fieldOfView = 24f;
            cam.nearClipPlane = 0.05f;
            cam.farClipPlane = 5f;
            cam.allowHDR = false;
            cam.allowMSAA = true;
            cGo.transform.position = new Vector3(0f, 0.002f, -0.375f);
            cGo.transform.LookAt(new Vector3(0f, 0.002f, 0f));

            var rt = new RenderTexture(1024, 1024, 24, RenderTextureFormat.ARGB32) { antiAliasing = 8 };
            rt.Create();
            cam.targetTexture = rt;
            cam.Render();

            RenderTexture prevRt = RenderTexture.active;
            RenderTexture.active = rt;
            var fgTex = new Texture2D(1024, 1024, TextureFormat.RGBA32, false);
            fgTex.ReadPixels(new Rect(0, 0, 1024, 1024), 0, 0);
            fgTex.Apply();
            RenderTexture.active = prevRt;
            cam.targetTexture = null;
            rt.Release();

            string fgPath = Path.Combine(outDir, "holosight_icon_fg.png");
            File.WriteAllBytes(fgPath, fgTex.EncodeToPNG());

            // Load generated obsidian-cyan radial background, normalize to 1024x1024 PNG + alpha-composite 1024x1024 JPEG!
            var bgTex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            if (File.Exists(bgSrc)) bgTex.LoadImage(File.ReadAllBytes(bgSrc));
            var bg1024 = ResizeTexture2D(bgTex, 1024, 1024);
            string bgPngPath = Path.Combine(outDir, "holosight_icon_bg.png");
            File.WriteAllBytes(bgPngPath, bg1024.EncodeToPNG());

            var compTex = new Texture2D(1024, 1024, TextureFormat.RGB24, false);
            Color[] bgPx = bg1024.GetPixels();
            Color[] fgPx = fgTex.GetPixels();
            Color[] outPx = new Color[bgPx.Length];
            for (int i = 0; i < outPx.Length; i++)
            {
                float a = Mathf.Clamp01(fgPx[i].a);
                outPx[i] = new Color(
                    Mathf.Lerp(bgPx[i].r, fgPx[i].r, a),
                    Mathf.Lerp(bgPx[i].g, fgPx[i].g, a),
                    Mathf.Lerp(bgPx[i].b, fgPx[i].b, a),
                    1f);
            }
            compTex.SetPixels(outPx);
            compTex.Apply();

            string jpgPath = Path.Combine(outDir, "icon.jpg");
            File.WriteAllBytes(jpgPath, compTex.EncodeToJPG(95));
            Debug.Log($"[SpatialDemoBuilder] Rendered 1024x1024 App Icon Layers + JPEG: bg={bgPngPath}, fg={fgPath}, jpg={jpgPath}");

            if (!string.IsNullOrEmpty(prevScene) && File.Exists(Path.GetFullPath(prevScene)))
                EditorSceneManager.OpenScene(prevScene, OpenSceneMode.Single);
        }

        private static Texture2D ResizeTexture2D(Texture2D src, int w, int h)
        {
            var rt = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32);
            Graphics.Blit(src, rt);
            RenderTexture prev = RenderTexture.active;
            RenderTexture.active = rt;
            var dst = new Texture2D(w, h, TextureFormat.RGBA32, false);
            dst.ReadPixels(new Rect(0, 0, w, h), 0, 0);
            dst.Apply();
            RenderTexture.active = prev;
            RenderTexture.ReleaseTemporary(rt);
            return dst;
        }

        [MenuItem("HoloSight Spatial/1. Build V2 VisionOS SpatialTestDemo Scene")]
        public static void BuildSpatialTestScene()
        {
            Directory.CreateDirectory(Path.GetFullPath(MatDir));
            Directory.CreateDirectory(Path.GetFullPath("Assets/SpatialDemo/Scenes"));

            EnsurePicoSpatialModeConfig();
            var glass = SpatialGlassSpriteGen.EnsureAllSprites();
            TMP_FontAsset cjkFont = BakeCjkSdfFont();

            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

            // Clean 3-Point Architectural Studio Lighting (Key + Cool Rim + Soft Fill)
            MakeStudioLight("Key Light",  new Color(1.00f, 0.99f, 0.97f), 1.35f, Quaternion.Euler(44f, -28f, 0f));
            MakeStudioLight("Fill Light", new Color(0.76f, 0.86f, 1.00f), 0.55f, Quaternion.Euler(26f, 138f, 0f));
            RenderSettings.ambientLight = new Color(0.58f, 0.62f, 0.68f);

            GameObject esGo = new GameObject("EventSystem");
            esGo.AddComponent<EventSystem>();
            esGo.AddComponent<InputSystemUIInputModule>();

            // 1. OFFICIAL PICO SPATIAL CAMERA (Unconstrained Stage Space -> 1:1 meters!)
            GameObject stageCamPrefab = AssetDatabase.LoadAssetAtPath<GameObject>("Packages/com.bytedance.pico.xr/BuildingBlocks/Prefabs/Spatial Camera For Stage Space.prefab");
            if (stageCamPrefab != null)
            {
                GameObject scInst = (GameObject)PrefabUtility.InstantiatePrefab(stageCamPrefab);
                scInst.name = "PICO Spatial Camera (Stage Unconstrained)";
                scInst.transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity);
            }

            // Editor Preview Camera Stack (100% faithful to PICO Space Pro hardware VST + Spatial MR pipeline!):
            //   - Base Camera    : Renders ONLY SceneLayer (simulated VST real-world desk, hand & physical white Joy-Con R)
            //   - Overlay Camera : Auto-clears depth buffer in URP & renders true 3D volumetric 77-part X-Ray + VisionOS UI cleanly ON TOP!
            //     -> ZERO shell Z-occlusion, ZERO Z-fighting, identical to real PICO Space Pro VST passthrough!
            GameObject camGo = new GameObject("Main Camera");
            camGo.tag = "MainCamera";
            camGo.transform.position = new Vector3(0.00f, 0.148f, -0.315f);
            camGo.transform.LookAt(new Vector3(0.00f, 0.082f, -0.025f));
            var cam = camGo.AddComponent<Camera>();
            int uiLayerBit = 1 << LayerMask.NameToLayer("UI");
            int sceneLayerBit = 1 << SimulatedRgbCamera.SceneLayer;

            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = new Color(0.84f, 0.87f, 0.91f, 1f); // Bright VisionOS architectural studio sky!
            cam.cullingMask = sceneLayerBit | uiLayerBit;
            cam.nearClipPlane = 0.05f;
            cam.farClipPlane = 50f;
            cam.allowHDR = false;
            cam.allowMSAA = true;
            camGo.AddComponent<AudioListener>();

            GameObject ovCamGo = new GameObject("SpatialMR_OverlayCamera");
            ovCamGo.transform.SetParent(camGo.transform, false);
            ovCamGo.transform.localPosition = Vector3.zero;
            ovCamGo.transform.localRotation = Quaternion.identity;
            var ovCam = ovCamGo.AddComponent<Camera>();
            ovCam.fieldOfView = cam.fieldOfView;
            ovCam.cullingMask = ~(sceneLayerBit | uiLayerBit);
            ovCam.nearClipPlane = 0.05f;
            ovCam.farClipPlane = 50f;
            ovCam.allowHDR = false;
            ovCam.allowMSAA = true;
            var ovUrp = ovCam.GetUniversalAdditionalCameraData();
            ovUrp.renderType = CameraRenderType.Overlay;
            var baseUrp = cam.GetUniversalAdditionalCameraData();
            baseUrp.renderType = CameraRenderType.Base;
            baseUrp.cameraStack.Add(ovCam);

            // 2. SPATIAL SYSTEM ROOT
            GameObject sysRoot = new GameObject("SpatialDemo_System");
            var ctrl = sysRoot.AddComponent<SpatialWeekendController>();
            var bridge = sysRoot.AddComponent<SpatialMlSensorBridge>();
            var onnx = sysRoot.AddComponent<OnnxPoseEstimator>();
            var cmdBus = sysRoot.AddComponent<SpatialCommandBus>();
            var specMgr = sysRoot.AddComponent<SpatialPartSpecimenManager>();
            var gestCtrl = sysRoot.AddComponent<SpatialHandGestureController>();
            var voiceCtrl = sysRoot.AddComponent<SpatialVoiceController>();
            var audioSrc = sysRoot.AddComponent<AudioSource>();
            audioSrc.playOnAwake = false;

            ctrl.mainCamera = cam;
            ctrl.editorOverlayCamera = ovCam;
            ctrl.sensorBridge = bridge;
            ctrl.onnxEstimator = onnx;
            ctrl.commandBus = cmdBus;
            ctrl.specimenManager = specMgr;
            ctrl.gestureController = gestCtrl;
            ctrl.voiceController = voiceCtrl;
            gestCtrl.commandBus = cmdBus;
            voiceCtrl.commandBus = cmdBus;
            ctrl.sfxSource = audioSrc;
            ctrl.explodedTargetZ = (float[])ExplodedZOffsets.Clone();
            ctrl.joyConAtlasAsset = AssetDatabase.LoadAssetAtPath<TextAsset>("Assets/Holosight/Vision/RightJoyConAtlas.bytes");
            ctrl.scanLockClip      = AssetDatabase.LoadAssetAtPath<AudioClip>("Assets/WeekendDemo/Audio/xray_laser_scan.wav");
            ctrl.uiTapClip         = AssetDatabase.LoadAssetAtPath<AudioClip>("Assets/WeekendDemo/Audio/ui_glass_tap.wav");
            ctrl.warnClip          = AssetDatabase.LoadAssetAtPath<AudioClip>("Assets/WeekendDemo/Audio/safety_warning_alert.wav");
            ctrl.completeChimeClip = AssetDatabase.LoadAssetAtPath<AudioClip>("Assets/WeekendDemo/Audio/step_complete_chime.wav");

            bridge.editorSensorMount = camGo.transform;
            onnx.poseModelAsset = AssetDatabase.LoadAssetAtPath<ModelAsset>("Assets/Holosight/Models_ML/holosight_pose_net.onnx");

            // 3. EDITOR-ONLY STUDIO BENCH + ARTICULATED 3D LEFT/RIGHT BARE HUMAN HANDS (Auto-hidden on headset!)
            BuildEditorStudioBenchAndHands(sysRoot.transform, ctrl);

            // 4. COLLEAGUE'S 77-MESH BLENDER 5.2 CAD (Dual Front/Rear Radiographic Projections + 7-Layer Exploded Twin!)
            Build77MeshSpatialRigs(sysRoot.transform, ctrl);

            // 5. SPATIAL RETICLE, SCAN LASER BEAM & TRACKING CAGE
            BuildReticleScanAndCage(sysRoot.transform, ctrl);

            // 6. V2 VISIONOS FROSTED-GLASS SPATIAL UI + 3D FLOATING PART CALLOUT!
            BuildVisionOsSpatialUI(sysRoot.transform, cam, ctrl, cjkFont, glass);

            // 7. V5 PRE-BUILT 3D PULL-OUT PART SPECIMENS + TETHER + MAGNETIC SNAP HALO + GESTURE CHARGE RING!
            BuildDetachedPartSpecimens(sysRoot.transform, ctrl, cam, cjkFont, glass);

            EditorUtility.SetDirty(ctrl);
            EditorSceneManager.SaveScene(scene, ScenePath);
            EditorBuildSettings.scenes = new[] { new EditorBuildSettingsScene(ScenePath, true) };
            AssetDatabase.SaveAssets();
            Debug.Log("[SpatialDemoBuilder] Built V2 VisionOS SpatialTestDemo.unity COMPLETE!");
        }

        private static void MakeStudioLight(string name, Color col, float intensity, Quaternion rot)
        {
            var go = new GameObject(name);
            var l = go.AddComponent<Light>();
            l.type = LightType.Directional;
            l.color = col;
            l.intensity = intensity;
            go.transform.rotation = rot;
        }

        private static void EnsurePicoSpatialModeConfig()
        {
            var settings = PXR_Settings.GetSettings();
            if (settings != null) { settings.appMode = PXR_Settings.AppMode.Spatial; EditorUtility.SetDirty(settings); }
            var pxrCfg = PXR_ProjectSetting.GetProjectConfig();
            if (pxrCfg != null)
            {
                pxrCfg.isSpatialAdapter = true;
                pxrCfg.secureMR = true;
                pxrCfg.handTracking = true;
                pxrCfg.spatialAnchor = true;
                pxrCfg.spatialMesh = true;
                pxrCfg.environmentDepth = false;
                pxrCfg.eyeTracking = false;
                pxrCfg.videoSeeThrough = false;
                EditorUtility.SetDirty(pxrCfg);
                PXR_ProjectSetting.SaveAssets();
            }
            PlayerSettings.SetApplicationIdentifier(UnityEditor.Build.NamedBuildTarget.Android, "com.holosight.spatialdemo");
            PlayerSettings.productName = "透视工坊 · HoloSight";
            PlayerSettings.bundleVersion = "V1.0.0";
            PlayerSettings.SetScriptingBackend(UnityEditor.Build.NamedBuildTarget.Android, ScriptingImplementation.IL2CPP);
            PlayerSettings.Android.minSdkVersion = AndroidSdkVersions.AndroidApiLevel29;
            PlayerSettings.SetUseDefaultGraphicsAPIs(BuildTarget.Android, false);
            PlayerSettings.SetGraphicsAPIs(BuildTarget.Android, new[] { GraphicsDeviceType.Vulkan });
            PlayerSettings.Android.targetArchitectures = AndroidArchitecture.ARM64;
            PlayerSettings.stripEngineCode = true;
            PlayerSettings.SetManagedStrippingLevel(UnityEditor.Build.NamedBuildTarget.Android, ManagedStrippingLevel.Low);
            PlayerSettings.SetIl2CppCodeGeneration(UnityEditor.Build.NamedBuildTarget.Android, UnityEditor.Build.Il2CppCodeGeneration.OptimizeSize);
            UnityEditor.Android.UserBuildSettings.DebugSymbols.level = Unity.Android.Types.DebugSymbolLevel.None;

            // Enable PICO OS 6.3 SpatialAdapter Runtime + Unconstrained Stage Space default + Native UI Hover Effect!
            var saSettings = AssetDatabase.LoadAssetAtPath<ScriptableObject>("Assets/Settings/SpatialAdapterRuntimeSettings.asset");
            if (saSettings != null)
            {
                var so = new SerializedObject(saSettings);
                var pEnable = so.FindProperty("m_enableSpatialAdapter");
                if (pEnable != null) pEnable.boolValue = true;
                var pHover = so.FindProperty("m_autoAddUIHoverEffect");
                if (pHover != null) pHover.boolValue = true;
                var pUnlit = so.FindProperty("m_disableUnlitTonemapping");
                if (pUnlit != null) pUnlit.boolValue = true;
                var pLights = so.FindProperty("m_enableDynamicLights");
                if (pLights != null) pLights.boolValue = false;
                var pIbl = so.FindProperty("m_globalImageBasedLightingScale");
                if (pIbl != null) pIbl.floatValue = 1.0f;
                var pSharedLumen = so.FindProperty("m_sharedSpaceLumenScale");
                if (pSharedLumen != null) pSharedLumen.floatValue = 350f;
                var pFullLumen = so.FindProperty("m_fullspaceLumenScale");
                if (pFullLumen != null) pFullLumen.floatValue = 350f;
                var uncCfg = AssetDatabase.LoadAssetAtPath<UnityEngine.Object>("Packages/com.bytedance.pico.spatialadapter/Resources/Default Unconstrained Spatial Camera Configuration.asset");
                var pCamCfg = so.FindProperty("m_defaultSpatialCameraConfiguration");
                if (uncCfg != null && pCamCfg != null) pCamCfg.objectReferenceValue = uncCfg;
                so.ApplyModifiedPropertiesWithoutUndo();
                EditorUtility.SetDirty(saSettings);
            }

            // Configure SpatialAdapterExporterSettings for clean GLB export (ZERO dependency on optional spatialbundle.exe!)
            var expSettings = AssetDatabase.LoadAssetAtPath<ScriptableObject>("Assets/Editor/SpatialAdapterExporterSettings.asset");
            if (expSettings != null)
            {
                var eso = new SerializedObject(expSettings);
                var pFmt = eso.FindProperty("m_Format");
                if (pFmt != null) pFmt.intValue = 0; // GLB
                var pMats = eso.FindProperty("m_exportMaterials");
                if (pMats != null) pMats.boolValue = true;
                var pSg = eso.FindProperty("m_exportShaderGraphs");
                if (pSg != null) pSg.boolValue = false;
                var pAb = eso.FindProperty("m_exportAssetBundle");
                if (pAb != null) pAb.boolValue = false;
                eso.ApplyModifiedPropertiesWithoutUndo();
                EditorUtility.SetDirty(expSettings);
            }

            AssetDatabase.SaveAssets();
            Debug.Log("[SpatialDemoBuilder] Fixed ALL PICO Spatial Build Configs (com.holosight.spatialdemo | IL2CPP ARM64 Vulkan | EnableSpatialAdapter=1 | Unconstrained Stage | GLB Export | AutoUIHover=1)!");
        }

        private static void BuildEditorStudioBenchAndHands(Transform parent, SpatialWeekendController ctrl)
        {
            GameObject bench = new GameObject("EditorOnly_PhysicalTestBench");
            bench.transform.SetParent(parent, false);
            ctrl.editorTestBenchGroup = bench.transform;

            // Bright refined studio workbench surface + anti-static dark slate work mat (clean Apple Keynote backdrop!)
            GameObject desk = GameObject.CreatePrimitive(PrimitiveType.Cube);
            desk.name = "StudioOakDesk";
            desk.layer = SimulatedRgbCamera.SceneLayer;
            UnityEngine.Object.DestroyImmediate(desk.GetComponent<Collider>());
            desk.transform.SetParent(bench.transform, false);
            desk.transform.position = new Vector3(0f, -0.014f, 0.05f);
            desk.transform.localScale = new Vector3(1.8f, 0.024f, 1.3f);
            // Cool slate-blue studio bench (Hac016PixelClassifier returns class 0 background: b-r >= 7 && g > r+2!)
            desk.GetComponent<MeshRenderer>().sharedMaterial = CreateUrpLitMat("SD_StudioDeskLight", new Color(0.24f, 0.29f, 0.36f), 0.04f, 0.30f);

            GameObject mat = GameObject.CreatePrimitive(PrimitiveType.Cube);
            mat.name = "StudioTechMat";
            mat.layer = SimulatedRgbCamera.SceneLayer;
            UnityEngine.Object.DestroyImmediate(mat.GetComponent<Collider>());
            mat.transform.SetParent(bench.transform, false);
            mat.transform.position = new Vector3(0f, -0.001f, -0.02f);
            mat.transform.localScale = new Vector3(0.56f, 0.002f, 0.34f);
            mat.GetComponent<MeshRenderer>().sharedMaterial = CreateUrpLitMat("SD_StudioMatSlate", new Color(0.26f, 0.30f, 0.36f), 0.08f, 0.28f);

            // Real-scale (1:1 metric) White OLED Right Joy-Con Exterior
            GameObject extFbx = AssetDatabase.LoadAssetAtPath<GameObject>("Assets/Holosight/Models/RightJoyCon.fbx");
            GameObject prop = new GameObject("EditorPhysical_WhiteJoyConR");
            prop.transform.SetParent(bench.transform, false);
            prop.transform.position = new Vector3(0.000f, 0.084f, -0.028f);
            prop.transform.rotation = Quaternion.Euler(16f, -14f, -8f);
            ctrl.editorSimulatedPhysicalProp = prop.transform;

            if (extFbx != null)
            {
                GameObject inst = (GameObject)PrefabUtility.InstantiatePrefab(extFbx, prop.transform);
                inst.name = "PhysicalWhiteShell";
                inst.transform.localPosition = new Vector3(0f, -0.051f, 0f);
                inst.transform.localRotation = Quaternion.Euler(0f, 180f, 0f);
                inst.transform.localScale    = Vector3.one;
                // Preserve exact authentic Blender materials from RightJoyCon.fbx (mirrors colleague's JoyConExterior.cs!)
                // Ensures A/B/X/Y buttons, thumbstick, +, HOME, rail, ZR, SL/SR, IR sensor have exact OLED dark charcoal vs white shell contrast!
                var matCache = new Dictionary<string, Material>();
                foreach (var mr in inst.GetComponentsInChildren<MeshRenderer>(true))
                {
                    mr.gameObject.layer = SimulatedRgbCamera.SceneLayer;
                    Material src = mr.sharedMaterial;
                    Color c = (src != null)
                        ? (src.HasProperty("_BaseColor") ? src.GetColor("_BaseColor") : src.color)
                        : new Color(0.95f, 0.96f, 0.97f);
                    string hex = ColorUtility.ToHtmlStringRGB(c);
                    if (!matCache.TryGetValue(hex, out Material urpMat))
                    {
                        float met = (src != null && src.HasProperty("_Metallic")) ? src.GetFloat("_Metallic") : 0.06f;
                        float smo = (src != null && src.HasProperty("_Smoothness")) ? src.GetFloat("_Smoothness") : 0.44f;
                        urpMat = CreateUrpLitMat("SD_Phys_" + hex, c, met, smo);
                        matCache[hex] = urpMat;
                    }
                    mr.sharedMaterial = urpMat;
                }
            }

            // Articulated 3D Left & Right Bare Human Hands (Editor showcase visual realism — auto-hidden on headset!)
            var handRig = bench.AddComponent<SpatialDemoHandRig>();
            ctrl.editorHandRig = handRig;

            Material skinMat = CreateUrpLitMat("SD_HumanHandSkin", new Color(0.89f, 0.72f, 0.61f), 0.02f, 0.30f);
            Material cuffMat = CreateUrpLitMat("SD_SleeveCharcoal", new Color(0.18f, 0.21f, 0.26f), 0.04f, 0.22f);

            // Sleek ergonomic Left Hand hovering cleanly above the desk cradling the lower-rear grip (ALWAYS in VST SceneLayer like a real hand!)
            GameObject leftHand = new GameObject("EditorLeftHand_Cradle");
            leftHand.transform.SetParent(prop.transform, false);
            leftHand.transform.localPosition = new Vector3(-0.020f, -0.036f, 0.024f);
            leftHand.transform.localRotation = Quaternion.Euler(-12f, 18f, -22f);
            BuildStylizedLeftCradleHand(leftHand.transform, skinMat, cuffMat);
            foreach (var tf in leftHand.GetComponentsInChildren<Transform>(true))
                tf.gameObject.layer = SimulatedRgbCamera.SceneLayer;
            handRig.leftHandRoot = leftHand.transform;

            // Right hand pointer/pinch rig for tapping Spatial Dock & pinch-dragging Right Glass Card!
            GameObject rightHand = new GameObject("EditorRightHand_Interactor");
            rightHand.transform.SetParent(bench.transform, false);
            BuildStylizedRightPointerHand(rightHand.transform, skinMat, cuffMat, out Transform idxPivot, out Transform thmPivot, out Transform idxTip);
            rightHand.SetActive(false);

            // Glowing cyan fingertip tap ripple disc
            GameObject rip = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            rip.name = "RightTapRipple";
            UnityEngine.Object.DestroyImmediate(rip.GetComponent<Collider>());
            rip.transform.SetParent(bench.transform, false);
            rip.transform.rotation = Quaternion.Euler(90f, 0f, 0f);
            rip.GetComponent<MeshRenderer>().sharedMaterial = CreateUrpUnlitTransparent("SD_TapRippleCyan", new Color(0.24f, 0.94f, 1.00f, 0.72f), 3080);
            rip.SetActive(false);

            handRig.rightHandRoot = rightHand.transform;
            handRig.rightIndexPivot = idxPivot;
            handRig.rightThumbPivot = thmPivot;
            handRig.rightIndexTip = idxTip;
            handRig.rightTapRipple = rip.transform;
        }

        private static void BuildStylizedLeftCradleHand(Transform root, Material skin, Material cuff)
        {
            // Refined ergonomic slim hand with natural diagonal forearm angle (zero desk clipping, zero shell poke-through!)
            MakePart(root, "WristSleeve", PrimitiveType.Capsule,  new Vector3(-0.044f, -0.046f, 0.036f), Quaternion.Euler(24f, 18f, -52f), new Vector3(0.028f, 0.056f, 0.022f), cuff);
            MakePart(root, "Palm",        PrimitiveType.Capsule,  new Vector3(-0.008f, -0.006f, 0.014f), Quaternion.Euler(22f, 10f, 24f), new Vector3(0.038f, 0.028f, 0.015f), skin);
            // Thumb resting neatly along lower-left rail outside shell bounds
            MakePart(root, "ThumbBase",   PrimitiveType.Capsule,  new Vector3(0.002f, 0.008f, 0.002f),   Quaternion.Euler(14f, 8f, -26f), new Vector3(0.0115f, 0.016f, 0.011f), skin);
            MakePart(root, "ThumbTip",    PrimitiveType.Capsule,  new Vector3(0.006f, 0.022f, -0.005f),  Quaternion.Euler(18f, 12f, -14f), new Vector3(0.0105f, 0.014f, 0.010f), skin);
            // Slender curled fingers cradling strictly behind the rear shell (+Z > 0.012m!)
            float[] fy = { 0.018f, 0.006f, -0.005f, -0.015f };
            for (int i = 0; i < 4; i++)
                MakePart(root, $"RearFinger_{i}", PrimitiveType.Capsule, new Vector3(0.018f, fy[i], 0.012f), Quaternion.Euler(8f, -14f, 78f), new Vector3(0.0098f, 0.020f, 0.0095f), skin);
        }

        private static void BuildStylizedRightPointerHand(Transform root, Material skin, Material cuff,
            out Transform idxPivot, out Transform thmPivot, out Transform idxTip)
        {
            // Sleek VisionOS-style compact ergonomic pointer hand (no bulky lens-blocking sleeve!)
            MakePart(root, "WristTaper", PrimitiveType.Capsule, new Vector3(0.005f, -0.006f, -0.024f), Quaternion.Euler(84f, -8f, -6f), new Vector3(0.022f, 0.016f, 0.012f), skin);
            MakePart(root, "Palm",       PrimitiveType.Capsule, new Vector3(0.002f, -0.003f,  0.000f), Quaternion.Euler(84f, -6f, -4f), new Vector3(0.036f, 0.026f, 0.013f), skin);

            // Slender articulated index finger pivot (extends accurately to tap or pinch!)
            var ipGo = new GameObject("IndexPivot");
            ipGo.transform.SetParent(root, false);
            ipGo.transform.localPosition = new Vector3(-0.013f, 0.006f, 0.020f);
            MakePart(ipGo.transform, "IdxSeg1", PrimitiveType.Capsule, new Vector3(0f, 0.001f, 0.015f), Quaternion.Euler(88f, 0f, 0f), new Vector3(0.0092f, 0.016f, 0.0088f), skin);
            MakePart(ipGo.transform, "IdxSeg2", PrimitiveType.Capsule, new Vector3(0f, 0.001f, 0.033f), Quaternion.Euler(88f, 0f, 0f), new Vector3(0.0080f, 0.014f, 0.0078f), skin);
            var tipGo = new GameObject("IndexTip");
            tipGo.transform.SetParent(ipGo.transform, false);
            tipGo.transform.localPosition = new Vector3(0f, 0.001f, 0.044f);
            idxPivot = ipGo.transform;
            idxTip = tipGo.transform;

            // Natural thumb pivot (pinches neatly toward index tip!)
            var tpGo = new GameObject("ThumbPivot");
            tpGo.transform.SetParent(root, false);
            tpGo.transform.localPosition = new Vector3(-0.019f, -0.008f, 0.010f);
            MakePart(tpGo.transform, "ThmSeg1", PrimitiveType.Capsule, new Vector3(0.003f, 0.003f, 0.015f), Quaternion.Euler(78f, 16f, 0f), new Vector3(0.0102f, 0.015f, 0.0095f), skin);
            thmPivot = tpGo.transform;

            // Relaxed slender curled middle / ring / pinky fingers
            for (int i = 0; i < 3; i++)
            {
                float fx = -0.002f + i * 0.0105f;
                MakePart(root, $"CurledFinger_{i}", PrimitiveType.Capsule, new Vector3(fx, -0.008f, 0.021f), Quaternion.Euler(126f, 0f, 0f), new Vector3(0.0086f, 0.015f, 0.0082f), skin);
            }
        }

        private static void MakePart(Transform parent, string name, PrimitiveType type, Vector3 pos, Quaternion rot, Vector3 scl, Material mat)
        {
            var g = GameObject.CreatePrimitive(type);
            g.name = name;
            UnityEngine.Object.DestroyImmediate(g.GetComponent<Collider>());
            g.transform.SetParent(parent, false);
            g.transform.localPosition = pos;
            g.transform.localRotation = rot;
            g.transform.localScale = scl;
            g.GetComponent<MeshRenderer>().sharedMaterial = mat;
        }

        private static void Build77MeshSpatialRigs(Transform parent, SpatialWeekendController ctrl)
        {
            GameObject fbx = AssetDatabase.LoadAssetAtPath<GameObject>("Assets/Holosight/Models/RightJoyConInternals.fbx");
            if (fbx == null) { Debug.LogError("[SpatialDemoBuilder] Missing RightJoyConInternals.fbx!"); return; }

            GameObject superRoot = new GameObject("SD_Superimposed_77Mesh_SpatialXRay");
            superRoot.transform.SetParent(parent, false);
            ctrl.superimposedInternalsRoot = superRoot.transform;
            ctrl.internalPartGroups = new Transform[GroupKeys.Length];

            GameObject expRoot = new GameObject("SD_SideBySide_7Layer_Exploded");
            expRoot.transform.SetParent(parent, false);
            ctrl.sideBySideExplodedRoot = expRoot.transform;
            ctrl.explodedPartGroups = new Transform[GroupKeys.Length];
            ctrl.explodedLayerColliders = new Collider[GroupKeys.Length];

            var xrayMats = new Dictionary<string, Material>();
            var solidMats = new Dictionary<string, Material>();
            var layerBounds = new Bounds[GroupKeys.Length];
            var layerHasBounds = new bool[GroupKeys.Length];
            Type hoverEffectType = Type.GetType("ByteDance.PICO.SpatialAdapter.Component.SpatialAdapterHoverEffect, ByteDance.PICO.SpatialAdapter.Runtime");

            for (int g = 0; g < GroupKeys.Length; g++)
            {
                // True 1:1 3D Volumetric Internal Assembly (NO flattened sticker hack — full 3D volumetric depth rendered cleanly over VST!)
                GameObject gSuper = new GameObject($"G{g}_{GroupKeys[g]}");
                gSuper.transform.SetParent(superRoot.transform, false);
                ctrl.internalPartGroups[g] = gSuper.transform;

                GameObject gExp = new GameObject($"Exp{g}_{GroupKeys[g]}");
                gExp.transform.SetParent(expRoot.transform, false);
                gExp.transform.localPosition = new Vector3(0f, 0f, ExplodedZOffsets[g]);
                ctrl.explodedPartGroups[g] = gExp.transform;
            }

            GameObject tempInst = (GameObject)PrefabUtility.InstantiatePrefab(fbx);
            tempInst.transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity);
            tempInst.transform.localScale = Vector3.one;

            int attached = 0;
            foreach (var mf in tempInst.GetComponentsInChildren<MeshFilter>(true))
            {
                if (mf.sharedMesh == null) continue;
                string lower = mf.name.ToLowerInvariant();
                if (lower.Contains("hollow")) continue;

                int groupIdx = ResolveGroupIndex(lower);
                string matKey = ResolveColorKey(lower);
                Color xrayCol  = ResolveXRayColor(groupIdx, matKey);
                Color xrayEm   = ResolveXRayEmission(groupIdx, matKey);
                Color solidCol = ResolveSolidColor(groupIdx, matKey);
                int q = GroupQueues[groupIdx];

                string xKey = $"{groupIdx}_{matKey}";
                if (!xrayMats.TryGetValue(xKey, out Material xMat))
                {
                    bool isMetal = matKey == "steel" || matKey == "gold" || matKey == "copper" || matKey == "tin";
                    xMat = CreateSpatialXRayUrpMat($"SD_XRay_{xKey}", xrayCol, xrayEm, q, isMetal ? 0.52f : 0.18f, isMetal ? 0.72f : 0.56f);
                    xrayMats[xKey] = xMat;
                }
                string sKey = $"{groupIdx}_{matKey}";
                if (!solidMats.TryGetValue(sKey, out Material sMat))
                {
                    bool isMetal = matKey == "steel" || matKey == "gold" || matKey == "copper" || matKey == "tin";
                    sMat = CreateUrpLitMat($"SD_Solid_{sKey}", solidCol, isMetal ? 0.76f : 0.14f, isMetal ? 0.68f : 0.44f);
                    if (matKey == "amber" || matKey == "blueflex" || matKey == "lightpipe" || matKey == "redwire" || matKey == "irglass")
                    {
                        sMat.EnableKeyword("_EMISSION");
                        sMat.SetColor("_EmissionColor", solidCol * 0.22f);
                    }
                    solidMats[sKey] = sMat;
                }

                Matrix4x4 rel = CanonicalMetersFromFbx * tempInst.transform.worldToLocalMatrix * mf.transform.localToWorldMatrix;
                Vector3 pos = rel.GetColumn(3);
                Quaternion rot = rel.rotation;
                Vector3 scl = rel.lossyScale;

                CreateMeshNode(ctrl.internalPartGroups[groupIdx], mf.name, mf.sharedMesh, xMat, pos, rot, scl);
                var expNode = CreateMeshNode(ctrl.explodedPartGroups[groupIdx], mf.name, mf.sharedMesh, sMat, pos, rot, scl);

                // Accumulate local bounds in exploded group space for crisp direct-tap colliders!
                Bounds mb = mf.sharedMesh.bounds;
                Vector3 c = pos + rot * Vector3.Scale(mb.center, scl);
                Vector3 ext = Vector3.Scale(mb.extents, new Vector3(Mathf.Abs(scl.x), Mathf.Abs(scl.y), Mathf.Abs(scl.z)));
                Bounds localB = new Bounds(c, ext * 2f);
                if (!layerHasBounds[groupIdx]) { layerBounds[groupIdx] = localB; layerHasBounds[groupIdx] = true; }
                else layerBounds[groupIdx].Encapsulate(localB);

                if (hoverEffectType != null && expNode.GetComponent(hoverEffectType) == null)
                    expNode.AddComponent(hoverEffectType);
                attached++;
            }

            // Attach direct-tap BoxCollider + PICO SpatialAdapterHoverEffect on each of the 7 exploded layers!
            for (int g = 0; g < GroupKeys.Length; g++)
            {
                var gGo = ctrl.explodedPartGroups[g].gameObject;
                var box = gGo.AddComponent<BoxCollider>();
                if (layerHasBounds[g])
                {
                    box.center = layerBounds[g].center;
                    box.size = Vector3.Max(layerBounds[g].size + new Vector3(0.006f, 0.006f, 0.008f), new Vector3(0.018f, 0.024f, 0.008f));
                }
                else
                {
                    box.center = Vector3.zero;
                    box.size = new Vector3(0.032f, 0.088f, 0.010f);
                }
                ctrl.explodedLayerColliders[g] = box;
                if (hoverEffectType != null && gGo.GetComponent(hoverEffectType) == null)
                    gGo.AddComponent(hoverEffectType);
            }

            UnityEngine.Object.DestroyImmediate(tempInst);
            expRoot.SetActive(false);
            Debug.Log($"[SpatialDemoBuilder] Mounted {attached} colleague Blender CAD meshes (V3 High-Contrast Industrial CAD + 7-Layer Direct-Tap Hover)!");
        }

        private static void BuildReticleScanAndCage(Transform parent, SpatialWeekendController ctrl)
        {
            // Refined segmented cyan-mint focus reticle ring
            GameObject reticle = new GameObject("SD_HeadFocusReticle");
            reticle.transform.SetParent(parent, false);
            Material ringMat = CreateUrpUnlitTransparent("SD_ReticleCyan", new Color(0.18f, 0.94f, 0.96f, 0.92f), 3052);
            Material dotMat  = CreateUrpUnlitTransparent("SD_ReticleCore", new Color(0.32f, 1.00f, 0.80f, 0.95f), 3053);

            const int segs = 24;
            const float rad = 0.024f;
            for (int i = 0; i < segs; i++)
            {
                if (i % 6 == 0) continue;
                float a = (i / (float)segs) * Mathf.PI * 2f;
                GameObject seg = GameObject.CreatePrimitive(PrimitiveType.Cube);
                seg.name = $"Arc_{i}";
                UnityEngine.Object.DestroyImmediate(seg.GetComponent<Collider>());
                seg.transform.SetParent(reticle.transform, false);
                seg.transform.localPosition = new Vector3(Mathf.Cos(a) * rad, Mathf.Sin(a) * rad, 0f);
                seg.transform.localRotation = Quaternion.Euler(0f, 0f, a * Mathf.Rad2Deg);
                seg.transform.localScale = new Vector3(0.0012f, 0.0056f, 0.0008f);
                var mr = seg.GetComponent<MeshRenderer>();
                mr.sharedMaterial = ringMat;
                mr.shadowCastingMode = ShadowCastingMode.Off;
            }
            MakeBar(reticle.transform, "TickH", Vector3.zero, new Vector3(0.007f, 0.0009f, 0.0007f), dotMat);
            MakeBar(reticle.transform, "TickV", Vector3.zero, new Vector3(0.0009f, 0.007f, 0.0007f), dotMat);
            ctrl.headFocusReticleRing = reticle.transform;

            // Sleek horizontal scan-lock beam bar + PICO-Spatial-native micro-spark ParticleSystem for Act 1 scan wave
            GameObject beam = new GameObject("SD_ScanSweepBeam");
            beam.transform.SetParent(parent, false);
            Material beamCore = CreateUrpUnlitTransparent("SD_ScanBeamCore", new Color(0.24f, 0.96f, 1.00f, 0.96f), 3060);
            Material beamGlow = CreateUrpUnlitTransparent("SD_ScanBeamGlow", new Color(0.42f, 0.36f, 1.00f, 0.42f), 3059);
            MakeBar(beam.transform, "Core", Vector3.zero, new Vector3(0.048f, 0.0020f, 0.0012f), beamCore);
            MakeBar(beam.transform, "Halo", Vector3.zero, new Vector3(0.054f, 0.0095f, 0.0008f), beamGlow);

            // Subtle PICO-Spatial-supported ParticleSystem (Main + Emission + Box Shape + Color/Size Over Lifetime, URP Particles/Unlit!)
            GameObject psGo = new GameObject("ScanShimmerParticles");
            psGo.transform.SetParent(beam.transform, false);
            var ps = psGo.AddComponent<ParticleSystem>();
            var mainM = ps.main;
            mainM.loop = true;
            mainM.playOnAwake = false;
            mainM.simulationSpace = ParticleSystemSimulationSpace.World;
            mainM.startLifetime = new ParticleSystem.MinMaxCurve(0.24f, 0.42f);
            mainM.startSpeed = new ParticleSystem.MinMaxCurve(0.008f, 0.024f);
            mainM.startSize = new ParticleSystem.MinMaxCurve(0.0016f, 0.0032f);
            mainM.startColor = new ParticleSystem.MinMaxGradient(new Color(0.24f, 0.98f, 1.00f, 0.92f), new Color(0.32f, 1.00f, 0.78f, 0.88f));
            mainM.maxParticles = 48;
            var emM = ps.emission;
            emM.enabled = true;
            emM.rateOverTime = 36f;
            var shpM = ps.shape;
            shpM.enabled = true;
            shpM.shapeType = ParticleSystemShapeType.Box;
            shpM.scale = new Vector3(0.042f, 0.002f, 0.006f);
            var colLife = ps.colorOverLifetime;
            colLife.enabled = true;
            var grad = new Gradient();
            grad.SetKeys(
                new[] { new GradientColorKey(new Color(0.30f, 0.98f, 1.00f), 0f), new GradientColorKey(new Color(0.50f, 0.48f, 1.00f), 1f) },
                new[] { new GradientAlphaKey(0f, 0f), new GradientAlphaKey(0.95f, 0.25f), new GradientAlphaKey(0f, 1f) });
            colLife.color = new ParticleSystem.MinMaxGradient(grad);
            var szLife = ps.sizeOverLifetime;
            szLife.enabled = true;
            szLife.size = new ParticleSystem.MinMaxCurve(1f, new AnimationCurve(new Keyframe(0f, 0.4f), new Keyframe(0.35f, 1f), new Keyframe(1f, 0f)));
            var psr = psGo.GetComponent<ParticleSystemRenderer>();
            psr.renderMode = ParticleSystemRenderMode.Billboard;
            Shader pSh = Shader.Find("Universal Render Pipeline/Particles/Unlit") ?? Shader.Find("Universal Render Pipeline/Unlit");
            string psMatPath = $"{MatDir}/SD_ScanSparkParticle.mat";
            Material psMat = AssetDatabase.LoadAssetAtPath<Material>(psMatPath) ?? new Material(pSh);
            if (!AssetDatabase.Contains(psMat)) AssetDatabase.CreateAsset(psMat, psMatPath); else psMat.shader = pSh;
            Texture2D dotTex = AssetDatabase.LoadAssetAtPath<Texture2D>($"{SpatialGlassSpriteGen.UiDir}/V4_KnobCircle.png");
            if (dotTex != null && psMat.HasProperty("_BaseMap")) psMat.SetTexture("_BaseMap", dotTex);
            psMat.SetColor("_BaseColor", new Color(0.45f, 0.98f, 1.00f, 0.95f));
            psMat.SetFloat("_Surface", 1f);
            psMat.SetInt("_SrcBlend", (int)BlendMode.SrcAlpha);
            psMat.SetInt("_DstBlend", (int)BlendMode.OneMinusSrcAlpha);
            psMat.SetInt("_ZWrite", 0);
            psMat.renderQueue = 3061;
            EditorUtility.SetDirty(psMat);
            psr.sharedMaterial = psMat;

            beam.SetActive(false);
            ctrl.scanSweepBeamBar = beam.transform;
            ctrl.scanParticles = ps;

            // Subtle refined corner tracking brackets
            GameObject cage = new GameObject("SD_TrackingCage");
            cage.transform.SetParent(parent, false);
            Material cageMat = CreateUrpUnlitTransparent("SD_CageCyan", new Color(0.22f, 0.90f, 1.00f, 0.85f), 3050);
            float hx = 0.022f, hy = 0.056f, hz = -0.010f, arm = 0.0085f, thk = 0.0012f;
            float[] sx = { -1, 1, -1, 1 };
            float[] sy = { -1, -1, 1, 1 };
            for (int i = 0; i < 4; i++)
            {
                Vector3 c = new Vector3(sx[i] * hx, sy[i] * hy, hz);
                MakeBar(cage.transform, $"CX_{i}", c + new Vector3(-sx[i] * arm * 0.5f, 0, 0), new Vector3(arm, thk, thk), cageMat);
                MakeBar(cage.transform, $"CY_{i}", c + new Vector3(0, -sy[i] * arm * 0.5f, 0), new Vector3(thk, arm, thk), cageMat);
            }
            ctrl.trackingBracketCage = cage.transform;
        }

        private static void BuildVisionOsSpatialUI(Transform parent, Camera cam, SpatialWeekendController ctrl, TMP_FontAsset font, SpatialGlassSpriteGen.GlassSpriteSet g)
        {
            Quaternion camRot = cam.transform.rotation;
            Vector3 camUp = cam.transform.up;

            // Dedicated Stage Root so on REAL PICO Space Pro (Unconstrained Stage Space, y=0 is floor!) all panels auto-anchor cleanly to HMD eye level!
            GameObject uiStage = new GameObject("SD_SpatialUiStageRoot");
            uiStage.transform.SetParent(parent, false);
            uiStage.transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity);
            ctrl.uiStageRoot = uiStage.transform;

            // Shared Apple VisionOS / PICO OS 6 Smoked Obsidian Glass Palette (Linear-tuned rich dark glass on PICO Spatial Engine!)
            Color glassSmoked  = new Color(0.032f, 0.042f, 0.064f, 0.88f);
            Color glassDark    = new Color(0.026f, 0.034f, 0.054f, 0.90f);
            Color rimPearl     = new Color(1.00f, 1.00f, 1.00f, 0.30f);
            Color dividerCol   = new Color(1.00f, 1.00f, 1.00f, 0.10f);
            Color labelMuted   = new Color(0.84f, 0.89f, 0.96f, 0.68f);

            // =========================================================================
            // 1. TOP DYNAMIC ISLAND (2x Retina 1080x72, Status + Spatial Lock/Follow + Destroy/Rebuild + Exit!)
            // =========================================================================
            GameObject topRoot = new GameObject("SD_TopDynamicIsland");
            topRoot.transform.SetParent(uiStage.transform, false);
            topRoot.transform.localPosition = new Vector3(0f, 0.184f, -0.015f);
            topRoot.transform.localRotation = camRot;
            ctrl.topIslandRoot = topRoot.transform;

            Canvas tc = CreateWorldCanvas("TopIslandCanvas", topRoot.transform, 1080f, 72f, 0.000176f);
            MakeVisionGlassPanel(tc.transform, new Vector2(1080f, 72f), glassSmoked, rimPearl,
                g.cardShadow, g.dockPillBody, g.dockPillRim, ppuMult: 58f / 36f, out ctrl.topIslandRim);
            ctrl.topStatusDot = MakeSpriteRect("Dot", tc.transform, new Vector2(-496f, 0f), new Vector2(18f, 18f),
                new Color(0.20f, 0.92f, 0.64f, 1f), g.knobCircle, false, -3f);
            ctrl.topStatusLineText = MakeTxt("StatusTxt", tc.transform, new Vector2(-194f, 0f), new Vector2(556f, 46f),
                "已锁定白色 Joy-Con R  ·  ONNX+深度Z (15ms)", 21.0f, Color.white, TextAlignmentOptions.MidlineLeft, font, true, -3f);
            ctrl.topStatusLineText.overflowMode = TextOverflowModes.Ellipsis;

            ctrl.topLockFollowBtnBg = MakeGlassButton("LockFollowBtn", tc.transform, new Vector2(186f, 0f), new Vector2(148f, 48f),
                new Color(0.10f, 0.48f, 0.72f, 0.56f), g.pillSmBody, out ctrl.topLockFollowBtnRim, g.pillSmRim, ppuMult: 26f / 24f);
            var lockCol = ctrl.topLockFollowBtnBg.GetComponent<BoxCollider>();
            if (lockCol != null) lockCol.size = new Vector3(154f, 62f, 28f);
            if (ctrl.topLockFollowBtnRim != null) ctrl.topLockFollowBtnRim.color = new Color(0.46f, 0.92f, 1.00f, 0.82f);
            ctrl.topLockFollowBtnLabel = MakeTxt("LockFollowLbl", ctrl.topLockFollowBtnBg.transform, Vector2.zero, new Vector2(138f, 34f),
                "● 校准归零", 19.0f, Color.white, TextAlignmentOptions.Center, font, true, -2f);

            ctrl.topRebuildBtnBg = MakeGlassButton("RebuildBtn", tc.transform, new Vector2(336f, 0f), new Vector2(128f, 48f),
                new Color(0.12f, 0.48f, 0.72f, 0.42f), g.pillSmBody, out ctrl.topRebuildBtnRim, g.pillSmRim, ppuMult: 26f / 24f);
            var rebuildCol = ctrl.topRebuildBtnBg.GetComponent<BoxCollider>();
            if (rebuildCol != null) rebuildCol.size = new Vector3(132f, 62f, 28f);
            if (ctrl.topRebuildBtnRim != null) ctrl.topRebuildBtnRim.color = new Color(0.40f, 0.90f, 1.00f, 0.62f);
            MakeTxt("RebuildLbl", ctrl.topRebuildBtnBg.transform, Vector2.zero, new Vector2(118f, 34f),
                "销毁重建", 19.5f, new Color(0.90f, 0.98f, 1f), TextAlignmentOptions.Center, font, true, -2f);

            ctrl.topExitBtnBg = MakeGlassButton("ExitBtn", tc.transform, new Vector2(464f, 0f), new Vector2(104f, 48f),
                new Color(0.76f, 0.18f, 0.18f, 0.56f), g.pillSmBody, out ctrl.topExitBtnRim, g.pillSmRim, ppuMult: 26f / 24f);
            var exitCol = ctrl.topExitBtnBg.GetComponent<BoxCollider>();
            if (exitCol != null) exitCol.size = new Vector3(110f, 62f, 28f);
            if (ctrl.topExitBtnRim != null) ctrl.topExitBtnRim.color = new Color(1.00f, 0.50f, 0.46f, 0.72f);
            MakeTxt("ExitLbl", ctrl.topExitBtnBg.transform, Vector2.zero, new Vector2(96f, 34f),
                "× 退出", 19.5f, Color.white, TextAlignmentOptions.Center, font, true, -2f);

            // =========================================================================
            // 2. BOTTOM 5-KEY VISIONOS DOCK (2x Retina 1140x112, Exact Semicircle Caps!)
            // =========================================================================
            GameObject dockRoot = new GameObject("SD_BottomVisionDock");
            dockRoot.transform.SetParent(uiStage.transform, false);
            dockRoot.transform.localPosition = new Vector3(0f, 0.022f, -0.146f);
            dockRoot.transform.localRotation = camRot;
            ctrl.bottomDockRoot = dockRoot.transform;

            Canvas bc = CreateWorldCanvas("DockCanvas", dockRoot.transform, 1140f, 112f, 0.000162f);
            MakeVisionGlassPanel(bc.transform, new Vector2(1140f, 112f), glassSmoked, rimPearl,
                g.cardShadow, g.dockPillBody, g.dockPillRim, ppuMult: 58f / 56f, out _);

            string[] dTitle = { "透视模式", "高危排线", "剥层检视", "参数面板", "深度实测" };
            string[] dSub   = { "头瞄焦点", "安全保护", "全层显示", "精简隐藏", "SpatialML" };
            ctrl.dockBtnBgs    = new Image[5];
            ctrl.dockBtnRims   = new Image[5];
            ctrl.dockBtnTitles = new TextMeshProUGUI[5];
            ctrl.dockBtnSubs   = new TextMeshProUGUI[5];

            for (int i = 0; i < 5; i++)
            {
                float x = -444f + i * 222f;
                Image bg = MakeGlassButton($"Dock_{i}", bc.transform, new Vector2(x, 0f), new Vector2(212f, 88f),
                    new Color(1f, 1f, 1f, 0.04f), g.dockPillBody, out Image rim, g.dockPillRim, ppuMult: 58f / 44f);
                var dockCol = bg.GetComponent<BoxCollider>();
                if (dockCol != null) dockCol.size = new Vector3(216f, 106f, 28f);
                ctrl.dockBtnBgs[i]  = bg;
                ctrl.dockBtnRims[i] = rim;
                ctrl.dockBtnTitles[i] = MakeTxt($"DT_{i}", bg.transform, new Vector2(0f, 14f),  new Vector2(194f, 36f), dTitle[i], 24.5f, Color.white, TextAlignmentOptions.Center, font, true, -0.8f);
                ctrl.dockBtnSubs[i]   = MakeTxt($"DS_{i}", bg.transform, new Vector2(0f, -17f), new Vector2(194f, 28f), dSub[i],   18.5f, new Color(1f, 1f, 1f, 0.58f), TextAlignmentOptions.Center, font, false, -0.8f);
            }

            // =========================================================================
            // 2.5 UNIFIED 3D SPATIAL CALIBRATION ORB (Drag to shift ALL UI + Scanned Joy-Con together!)
            // =========================================================================
            GameObject calibOrb = new GameObject("SD_CalibrationOrb");
            calibOrb.transform.SetParent(uiStage.transform, false);
            calibOrb.transform.localPosition = new Vector3(0f, -0.056f, -0.118f);
            calibOrb.transform.localRotation = Quaternion.identity;
            ctrl.calibrationOrbRoot = calibOrb.transform;

            GameObject orbCore = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            orbCore.name = "CalibOrbCore";
            orbCore.transform.SetParent(calibOrb.transform, false);
            orbCore.transform.localPosition = Vector3.zero;
            orbCore.transform.localScale = Vector3.one * 0.026f; // ~6.3cm glowing crystal sphere at 2.42x stage scale
            var orbCol = orbCore.GetComponent<SphereCollider>();
            orbCol.radius = 1.65f; // Generous ~10.4cm grab sphere for effortless far eye-hand pinch!
            var orbMr = orbCore.GetComponent<MeshRenderer>();
            orbMr.sharedMaterial = CreateSpatialXRayUrpMat(
                "SD_CalibOrbCore",
                new Color(0.24f, 0.92f, 1.00f, 0.90f),
                new Color(0.14f, 0.72f, 0.95f) * 0.85f,
                3072, met: 0.15f, smooth: 0.85f);
            orbMr.shadowCastingMode = ShadowCastingMode.Off;
            ctrl.calibrationOrbCollider = orbCol;
            ctrl.calibrationOrbCoreRenderer = orbMr;

            GameObject orbRing = new GameObject("CalibOrbHaloRing");
            orbRing.transform.SetParent(calibOrb.transform, false);
            orbRing.transform.localPosition = Vector3.zero;
            orbRing.transform.localRotation = Quaternion.Euler(62f, 0f, 0f);
            Material ringOrbMat = CreateUrpUnlitTransparent("SD_CalibOrbRing", new Color(1.00f, 0.84f, 0.30f, 0.92f), 3073);
            const int orbSegs = 24;
            const float orbRad = 0.020f;
            for (int i = 0; i < orbSegs; i++)
            {
                float a = (i / (float)orbSegs) * Mathf.PI * 2f;
                GameObject seg = GameObject.CreatePrimitive(PrimitiveType.Cube);
                UnityEngine.Object.DestroyImmediate(seg.GetComponent<Collider>());
                seg.name = $"OR_{i}";
                seg.transform.SetParent(orbRing.transform, false);
                seg.transform.localPosition = new Vector3(Mathf.Cos(a) * orbRad, Mathf.Sin(a) * orbRad, 0f);
                seg.transform.localRotation = Quaternion.Euler(0f, 0f, a * Mathf.Rad2Deg + 90f);
                seg.transform.localScale = new Vector3(2f * Mathf.PI * orbRad / orbSegs * 1.15f, 0.0014f, 0.0014f);
                var smr = seg.GetComponent<MeshRenderer>();
                smr.sharedMaterial = ringOrbMat;
                smr.shadowCastingMode = ShadowCastingMode.Off;
            }
            ctrl.calibrationOrbHaloRing = orbRing.transform;

            // =========================================================================
            // 3. RIGHT FROSTED-GLASS INSPECTOR & MODEL LIBRARY CARD (2x Retina 560x648)
            // =========================================================================
            GameObject inspRoot = new GameObject("SD_InspectorCard");
            inspRoot.transform.SetParent(uiStage.transform, false);
            inspRoot.transform.localPosition = new Vector3(0.156f, 0.098f, -0.024f);
            inspRoot.transform.localRotation = Quaternion.AngleAxis(-8f, camUp) * camRot;
            ctrl.inspectorCardRoot = inspRoot.transform;

            Canvas ic = CreateWorldCanvas("InspectorCanvas", inspRoot.transform, 560f, 648f, 0.000168f);
            MakeVisionGlassPanel(ic.transform, new Vector2(560f, 648f), glassSmoked, rimPearl,
                g.cardShadow, g.cardBody, g.cardRim, ppuMult: 1.0f, out ctrl.inspectorRim);

            // Top sleek VisionOS pill grab bar (barBody R=7, exact semicircle ends, ZERO stretch!)
            Image grab = MakeSpriteRect("GrabHandle", ic.transform, new Vector2(0f, 296f), new Vector2(164f, 12f),
                new Color(1f, 1f, 1f, 0.44f), g.barBody, true, -4f, ppuMult: 9f / 6f);
            var grabCol = grab.gameObject.AddComponent<BoxCollider>();
            grabCol.size = new Vector3(460f, 56f, 24f);
            ctrl.inspectorGrabCollider = grabCol;

            // Header row
            ctrl.inspectorTitleText = MakeTxt("Title", ic.transform, new Vector2(-120f, 250f), new Vector2(256f, 44f), "透视与零件", 28.5f, Color.white, TextAlignmentOptions.MidlineLeft, font, true, -4f);
            ctrl.inspectorPinBg = MakeGlassButton("PinBtn", ic.transform, new Vector2(162f, 250f), new Vector2(168f, 44f),
                new Color(1f, 1f, 1f, 0.10f), g.pillSmBody, out _, g.pillSmRim, ppuMult: 26f / 22f);
            ctrl.inspectorPinLabel = MakeTxt("PinLbl", ctrl.inspectorPinBg.transform, Vector2.zero, new Vector2(154f, 34f), "● 可随手拖", 20.0f, new Color(0.92f, 0.96f, 1f), TextAlignmentOptions.Center, font, true, -2f);

            // VisionOS Segmented Tab Switcher: [ 零件拆解 ] | [ 识别模型库 ]
            Image tabTray = MakeSpriteRect("TabTray", ic.transform, new Vector2(0f, 192f), new Vector2(496f, 50f),
                new Color(0.02f, 0.03f, 0.06f, 0.58f), g.pillSmBody, true, -3f, ppuMult: 26f / 25f);
            MakeSpriteRect("TabTrayRim", tabTray.transform, Vector2.zero, new Vector2(496f, 50f),
                new Color(1f, 1f, 1f, 0.12f), g.pillSmRim, true, -0.5f, ppuMult: 26f / 25f);

            ctrl.inspectorTabPartsBg = MakeGlassButton("TabPartsBtn", ic.transform, new Vector2(-122f, 192f), new Vector2(244f, 40f),
                new Color(0.16f, 0.56f, 0.78f, 0.94f), g.pillSmBody, out ctrl.inspectorTabPartsRim, g.pillSmRim, ppuMult: 26f / 20f);
            MakeTxt("TabPartsLbl", ctrl.inspectorTabPartsBg.transform, Vector2.zero, new Vector2(220f, 32f), "零件拆解", 20.5f, Color.white, TextAlignmentOptions.Center, font, true, -2f);

            ctrl.inspectorTabLibraryBg = MakeGlassButton("TabLibraryBtn", ic.transform, new Vector2(122f, 192f), new Vector2(244f, 40f),
                new Color(0f, 0f, 0f, 0f), g.pillSmBody, out ctrl.inspectorTabLibraryRim, g.pillSmRim, ppuMult: 26f / 20f);
            MakeTxt("TabLibraryLbl", ctrl.inspectorTabLibraryBg.transform, Vector2.zero, new Vector2(220f, 32f), "识别模型库", 20.5f, Color.white, TextAlignmentOptions.Center, font, true, -2f);

            MakeDivider(ic.transform, new Vector2(0f, 154f), 496f, new Color(1f, 1f, 1f, 0.14f), g.solidWhite);

            // ---- PAGE 0: PARTS & X-RAY CONTROLS ----
            GameObject partsPageGo = new GameObject("InspectorPartsPage", typeof(RectTransform));
            partsPageGo.transform.SetParent(ic.transform, false);
            var partsRt = partsPageGo.GetComponent<RectTransform>();
            partsRt.sizeDelta = new Vector2(560f, 460f);
            partsRt.anchoredPosition = Vector2.zero;
            ctrl.inspectorPartsPage = partsPageGo.transform;

            MakeTxt("S1Lbl", partsPageGo.transform, new Vector2(-120f, 120f), new Vector2(256f, 32f), "透视融合度", 22.0f, labelMuted, TextAlignmentOptions.MidlineLeft, font, false, -4f);
            ctrl.opacityValueLabel = MakeTxt("OpVal", partsPageGo.transform, new Vector2(176f, 120f), new Vector2(140f, 34f), "88%", 25.5f, Color.white, TextAlignmentOptions.MidlineRight, font, true, -4f);

            ctrl.opacityMinusBtn = MakeGlassButton("OpMinus", partsPageGo.transform, new Vector2(-218f, 64f), new Vector2(48f, 48f),
                new Color(1f, 1f, 1f, 0.10f), g.pillSmBody, out _, g.pillSmRim, ppuMult: 26f / 24f);
            MakeTxt("MLbl", ctrl.opacityMinusBtn.transform, Vector2.zero, new Vector2(40f, 40f), "-", 32f, Color.white, TextAlignmentOptions.Center, font, true, -2f);
            ctrl.opacityPlusBtn  = MakeGlassButton("OpPlus",  partsPageGo.transform, new Vector2( 218f, 64f), new Vector2(48f, 48f),
                new Color(1f, 1f, 1f, 0.10f), g.pillSmBody, out _, g.pillSmRim, ppuMult: 26f / 24f);
            MakeTxt("PLbl", ctrl.opacityPlusBtn.transform, Vector2.zero, new Vector2(40f, 40f), "+", 32f, Color.white, TextAlignmentOptions.Center, font, true, -2f);

            Image track = MakeSpriteRect("OpTrack", partsPageGo.transform, new Vector2(0f, 64f), new Vector2(348f, 14f),
                new Color(1f, 1f, 1f, 0.14f), g.barBody, true, -4f, ppuMult: 9f / 7f);
            var trackCol = track.gameObject.AddComponent<BoxCollider>();
            trackCol.size = new Vector3(376f, 64f, 28f);
            ctrl.opacitySliderTrackCollider = trackCol;
            // Full-width left-pinned bar (pivot x=0 at -174) so runtime localScale.x grows/shrinks cleanly in PICO SpatialEngine!
            Image fill  = MakeSpriteRect("OpFill",  track.transform, new Vector2(-174f, 0f), new Vector2(348f, 14f),
                new Color(0.32f, 0.84f, 1.00f, 0.96f), g.barBody, true, -1f, ppuMult: 9f / 7f);
            fill.rectTransform.pivot = new Vector2(0f, 0.5f);
            fill.rectTransform.anchoredPosition = new Vector2(-174f, 0f);
            fill.raycastTarget = false;
            Image knob  = MakeSpriteRect("OpKnob",  track.transform, new Vector2(126f, 0f), new Vector2(38f, 38f),
                Color.white, g.knobCircle, false, -2f);
            knob.raycastTarget = false;
            ctrl.opacityFillRect = fill.rectTransform;
            ctrl.opacityKnobRect = knob.rectTransform;

            MakeDivider(partsPageGo.transform, new Vector2(0f, 18f), 496f, new Color(1f, 1f, 1f, 0.14f), g.solidWhite);

            // Section 2: 2x2 Core Part Focus & 3D Pull-Out Grid
            MakeTxt("S2Lbl", partsPageGo.transform, new Vector2(0f, -18f), new Vector2(496f, 32f), "重点零件 · 轻点聚焦 / 捏住拖出 3D", 20.5f, labelMuted, TextAlignmentOptions.MidlineLeft, font, false, -4f);
            string[] pNames = { "SL/SR 排线", "525mAh 电池", "HAC 主板", "6HLa 摇杆" };
            Color[]  pDots  = { new Color(1.00f, 0.52f, 0.16f), new Color(0.34f, 0.68f, 1.00f), new Color(0.16f, 0.88f, 0.58f), new Color(0.68f, 0.88f, 1.00f) };
            ctrl.focusPartBtnBgs    = new Image[4];
            ctrl.focusPartBtnRims   = new Image[4];
            ctrl.focusPartBadgeBgs  = new Image[4];
            ctrl.focusPartBadgeTexts = new TextMeshProUGUI[4];
            for (int i = 0; i < 4; i++)
            {
                float px = (i % 2 == 0) ? -128f : 128f;
                float py = -78f - (i / 2) * 84f;
                Image b = MakeGlassButton($"Part_{i}", partsPageGo.transform, new Vector2(px, py), new Vector2(240f, 68f),
                    new Color(1f, 1f, 1f, 0.07f), g.chipBody, out Image rim, g.chipRim, ppuMult: 1.0f);
                ctrl.focusPartBtnBgs[i]  = b;
                ctrl.focusPartBtnRims[i] = rim;
                MakeSpriteRect($"PDot_{i}", b.transform, new Vector2(-96f, 0f), new Vector2(15f, 15f), pDots[i], g.knobCircle, false, -2f);
                MakeTxt($"PLbl_{i}", b.transform, new Vector2(-10f, 0f), new Vector2(142f, 38f), pNames[i], 20.5f, Color.white, TextAlignmentOptions.MidlineLeft, font, true, -2f);
                Image badge3d = MakeSpriteRect($"P3D_{i}", b.transform, new Vector2(84f, 0f), new Vector2(54f, 28f),
                    new Color(0.24f, 0.86f, 1.00f, 0.18f), g.pillSmBody, true, -2f, ppuMult: 26f / 14f);
                var badgeTxt = MakeTxt($"P3DTxt_{i}", badge3d.transform, Vector2.zero, new Vector2(50f, 24f), "3D", 14.0f, new Color(0.72f, 0.96f, 1.00f, 1.0f), TextAlignmentOptions.Center, font, true, -1f);
                ctrl.focusPartBadgeBgs[i]   = badge3d;
                ctrl.focusPartBadgeTexts[i] = badgeTxt;
            }

            // Bottom sleek Destroy/Rebuild & HMD Recenter pill
            ctrl.rescanBtnBg = MakeGlassButton("RescanBtn", partsPageGo.transform, new Vector2(0f, -254f), new Vector2(496f, 54f),
                new Color(0.12f, 0.48f, 0.72f, 0.34f), g.pillSmBody, out _, g.pillSmRim, ppuMult: 26f / 27f);
            MakeTxt("RescanLbl", ctrl.rescanBtnBg.transform, Vector2.zero, new Vector2(440f, 36f), "销毁当前模型 · 重新扫描重建", 21.5f, new Color(0.92f, 0.98f, 1f), TextAlignmentOptions.Center, font, true, -2f);

            // ---- PAGE 1: RECOGNITION MODEL LIBRARY (1 Built-in HAC-016 + 2 Honest Extension Slots) ----
            GameObject libPageGo = new GameObject("InspectorLibraryPage", typeof(RectTransform));
            libPageGo.transform.SetParent(ic.transform, false);
            var libRt = libPageGo.GetComponent<RectTransform>();
            libRt.sizeDelta = new Vector2(560f, 460f);
            libRt.anchoredPosition = Vector2.zero;
            ctrl.inspectorLibraryPage = libPageGo.transform;

            MakeTxt("LibSummary", libPageGo.transform, new Vector2(0f, 126f), new Vector2(496f, 30f), "已装载识别模型：1 款 · 支持 CAD + ONNX 扩展", 19.0f, labelMuted, TextAlignmentOptions.MidlineLeft, font, false, -4f);

            // Active Built-in Model Card: Nintendo Switch Joy-Con (R) · HAC-016
            Image heroCard = MakeSpriteRect("LibHeroCard", libPageGo.transform, new Vector2(0f, 10f), new Vector2(496f, 184f),
                new Color(0.06f, 0.18f, 0.24f, 0.72f), g.chipBody, true, -3f, ppuMult: 1.0f);
            MakeSpriteRect("LibHeroRim", heroCard.transform, Vector2.zero, new Vector2(496f, 184f),
                new Color(0.24f, 0.88f, 0.76f, 0.72f), g.chipRim, true, -0.5f, ppuMult: 1.0f);

            MakeTxt("LibHeroTitle", heroCard.transform, new Vector2(-56f, 60f), new Vector2(348f, 36f), "Switch Joy-Con (R) · HAC-016", 22.0f, Color.white, TextAlignmentOptions.MidlineLeft, font, true, -2f);
            Image readyPill = MakeSpriteRect("LibReadyPill", heroCard.transform, new Vector2(174f, 60f), new Vector2(114f, 32f),
                new Color(0.14f, 0.80f, 0.54f, 0.26f), g.pillSmBody, true, -2f, ppuMult: 26f / 16f);
            MakeTxt("LibReadyLbl", readyPill.transform, Vector2.zero, new Vector2(106f, 26f), "● 已就绪", 16.5f, new Color(0.56f, 1.00f, 0.80f, 1f), TextAlignmentOptions.Center, font, true, -1f);

            MakeTxt("LibHeroSpec1", heroCard.transform, new Vector2(0f, 18f), new Vector2(456f, 30f), "77 个工业级 CAD 零件 · 7 层爆炸拆解", 18.5f, new Color(0.88f, 0.96f, 1f, 0.92f), TextAlignmentOptions.MidlineLeft, font, false, -2f);
            MakeTxt("LibHeroSpec2", heroCard.transform, new Vector2(0f, -12f), new Vector2(456f, 28f), "端侧 ONNX 4.3MB · SpatialML 深度融合", 17.0f, new Color(0.74f, 0.84f, 0.94f, 0.82f), TextAlignmentOptions.MidlineLeft, font, false, -2f);

            Image statePill = MakeSpriteRect("LibStatePill", heroCard.transform, new Vector2(-116f, -56f), new Vector2(224f, 42f),
                new Color(0.02f, 0.05f, 0.08f, 0.56f), g.pillSmBody, true, -2f, ppuMult: 26f / 21f);
            ctrl.libraryModelStateLabel = MakeTxt("LibStateLbl", statePill.transform, Vector2.zero, new Vector2(210f, 30f), "◇ 演练标本展示中", 17.5f, new Color(0.42f, 0.92f, 1.00f, 1f), TextAlignmentOptions.Center, font, true, -1f);

            ctrl.libraryHologramBtnBg = MakeGlassButton("LibHoloToggleBtn", heroCard.transform, new Vector2(118f, -56f), new Vector2(220f, 42f),
                new Color(0.14f, 0.56f, 0.78f, 0.38f), g.pillSmBody, out _, g.pillSmRim, ppuMult: 26f / 21f);
            ctrl.libraryHologramBtnLabel = MakeTxt("LibHoloToggleLbl", ctrl.libraryHologramBtnBg.transform, Vector2.zero, new Vector2(204f, 30f), "演练标本：开启", 18.0f, new Color(0.86f, 0.98f, 1.00f, 1f), TextAlignmentOptions.Center, font, true, -1f);

            // Honest Coming-Soon Extension Slot 1
            ctrl.librarySlotComingSoon1Bg = MakeGlassButton("LibSlotSoon1", libPageGo.transform, new Vector2(0f, -128f), new Vector2(496f, 68f),
                new Color(1f, 1f, 1f, 0.045f), g.chipBody, out _, g.chipRim, ppuMult: 1.0f);
            MakeTxt("LibS1Title", ctrl.librarySlotComingSoon1Bg.transform, new Vector2(-62f, 12f), new Vector2(336f, 30f), "Switch Joy-Con (L) · HAC-015", 19.0f, new Color(0.82f, 0.87f, 0.94f, 0.78f), TextAlignmentOptions.MidlineLeft, font, true, -2f);
            MakeTxt("LibS1Sub", ctrl.librarySlotComingSoon1Bg.transform, new Vector2(-62f, -14f), new Vector2(336f, 24f), "待录入 74 零件 CAD 与 ONNX 权重", 15.5f, new Color(0.72f, 0.78f, 0.86f, 0.56f), TextAlignmentOptions.MidlineLeft, font, false, -2f);
            Image soonBadge1 = MakeSpriteRect("LibS1Badge", ctrl.librarySlotComingSoon1Bg.transform, new Vector2(174f, 0f), new Vector2(106f, 30f),
                new Color(1f, 1f, 1f, 0.08f), g.pillSmBody, true, -2f, ppuMult: 26f / 15f);
            MakeTxt("LibS1BadgeLbl", soonBadge1.transform, Vector2.zero, new Vector2(96f, 24f), "即将支持", 15.0f, new Color(0.80f, 0.85f, 0.92f, 0.72f), TextAlignmentOptions.Center, font, false, -1f);

            // Honest Coming-Soon Extension Slot 2
            ctrl.librarySlotComingSoon2Bg = MakeGlassButton("LibSlotSoon2", libPageGo.transform, new Vector2(0f, -210f), new Vector2(496f, 68f),
                new Color(1f, 1f, 1f, 0.045f), g.chipBody, out _, g.chipRim, ppuMult: 1.0f);
            MakeTxt("LibS2Title", ctrl.librarySlotComingSoon2Bg.transform, new Vector2(-62f, 12f), new Vector2(336f, 30f), "自定义精密硬件模型包", 19.0f, new Color(0.82f, 0.87f, 0.94f, 0.78f), TextAlignmentOptions.MidlineLeft, font, true, -2f);
            MakeTxt("LibS2Sub", ctrl.librarySlotComingSoon2Bg.transform, new Vector2(-62f, -14f), new Vector2(336f, 24f), "支持导入分层 GLB 模型与 ONNX 识别模型", 15.5f, new Color(0.72f, 0.78f, 0.86f, 0.56f), TextAlignmentOptions.MidlineLeft, font, false, -2f);
            Image soonBadge2 = MakeSpriteRect("LibS2Badge", ctrl.librarySlotComingSoon2Bg.transform, new Vector2(174f, 0f), new Vector2(106f, 30f),
                new Color(1f, 1f, 1f, 0.08f), g.pillSmBody, true, -2f, ppuMult: 26f / 15f);
            MakeTxt("LibS2BadgeLbl", soonBadge2.transform, Vector2.zero, new Vector2(96f, 24f), "敬请期待", 15.0f, new Color(0.80f, 0.85f, 0.92f, 0.72f), TextAlignmentOptions.Center, font, false, -1f);

            inspRoot.SetActive(false);

            // =========================================================================
            // 3B. HONEST DIGITAL TWIN HOLOGRAM PEDESTAL & FLOATING BADGE (Hidden on real lock!)
            // =========================================================================
            GameObject pedRoot = new GameObject("SD_HologramPedestalRoot");
            pedRoot.transform.SetParent(parent, false);
            ctrl.hologramPedestalRoot = pedRoot.transform;

            Material pedOuterMat = CreateUrpUnlitTransparent("SD_PedestalRingOuter", new Color(0.24f, 0.88f, 1.00f, 0.62f), 3055);
            Material pedInnerMat = CreateUrpUnlitTransparent("SD_PedestalRingInner", new Color(0.20f, 0.94f, 0.76f, 0.45f), 3056);
            Material pedDiscMat  = CreateUrpUnlitTransparent("SD_PedestalDisc",      new Color(0.14f, 0.62f, 0.82f, 0.14f), 3054);

            GameObject outerRingGo = CreateHologramRingObject("PedestalOuterRing", pedRoot.transform, 0.029f, 0.032f, 48, pedOuterMat);
            ctrl.hologramPedestalRingOuter = outerRingGo.transform;

            GameObject innerRingGo = CreateHologramRingObject("PedestalInnerRing", pedRoot.transform, 0.020f, 0.022f, 40, pedInnerMat);
            innerRingGo.transform.localPosition = new Vector3(0f, 0.0015f, 0f);
            ctrl.hologramPedestalRingInner = innerRingGo.transform;

            GameObject discGo = CreateHologramRingObject("PedestalDisc", pedRoot.transform, 0.001f, 0.029f, 40, pedDiscMat);
            discGo.transform.localPosition = new Vector3(0f, -0.001f, 0f);

            // Honest Floating Pill Badge snugly on front rim of projection base (cleanly ABOVE Bottom Dock!)
            GameObject badgeRoot = new GameObject("PedestalBadge");
            badgeRoot.transform.SetParent(pedRoot.transform, false);
            badgeRoot.transform.localPosition = new Vector3(0f, -0.007f, -0.033f);
            badgeRoot.transform.localRotation = Quaternion.Euler(12f, 0f, 0f);
            Canvas pedCanvas = CreateWorldCanvas("PedestalBadgeCanvas", badgeRoot.transform, 430f, 44f, 0.000138f);
            MakeVisionGlassPanel(pedCanvas.transform, new Vector2(430f, 44f), new Color(0.04f, 0.10f, 0.16f, 0.88f),
                new Color(0.26f, 0.86f, 1.00f, 0.78f), g.cardShadow, g.pillSmBody, g.pillSmRim, ppuMult: 26f / 22f, out _);
            ctrl.hologramPedestalBadgeText = MakeTxt("PedBadgeTxt", pedCanvas.transform, Vector2.zero, new Vector2(404f, 32f),
                "◇ 数字孪生演练标本 · 未检测到实物", 18.0f, new Color(0.76f, 0.96f, 1.00f, 1f), TextAlignmentOptions.Center, font, true, -2f);

            pedRoot.SetActive(false);

            // =========================================================================
            // 4. LEFT SPATIALML DEPTH LAB HUD (2x Retina 648x688, Gentle +8 deg Yaw!)
            // =========================================================================
            GameObject diagRoot = new GameObject("SD_SpatialMlDiagnosticsHUD");
            diagRoot.transform.SetParent(uiStage.transform, false);
            diagRoot.transform.localPosition = new Vector3(-0.162f, 0.098f, -0.024f);
            diagRoot.transform.localRotation = Quaternion.AngleAxis(8f, camUp) * camRot;
            ctrl.depthDiagHudRoot = diagRoot.transform;

            Canvas dc = CreateWorldCanvas("DiagCanvas", diagRoot.transform, 648f, 688f, 0.000168f);
            MakeVisionGlassPanel(dc.transform, new Vector2(648f, 688f), glassDark, rimPearl,
                g.cardShadow, g.cardBody, g.cardRim, ppuMult: 1.0f, out ctrl.diagRim);

            // Top sleek VisionOS pill grab bar
            Image diagGrab = MakeSpriteRect("DiagGrabHandle", dc.transform, new Vector2(0f, 316f), new Vector2(176f, 12f),
                new Color(1f, 1f, 1f, 0.44f), g.barBody, true, -4f, ppuMult: 9f / 6f);
            var diagGrabCol = diagGrab.gameObject.AddComponent<BoxCollider>();
            diagGrabCol.size = new Vector3(520f, 56f, 24f);
            ctrl.diagGrabCollider = diagGrabCol;

            // Clean architectural header (NO garish purple bar!)
            MakeTxt("DHdrTxt", dc.transform, new Vector2(-98f, 266f), new Vector2(388f, 44f), "SpatialML 深度实测", 29.0f, Color.white, TextAlignmentOptions.MidlineLeft, font, true, -4f);
            Image liveBadge = MakeSpriteRect("LiveBadge", dc.transform, new Vector2(214f, 266f), new Vector2(154f, 42f),
                new Color(0.16f, 0.84f, 0.58f, 0.16f), g.pillSmBody, true, -4f, ppuMult: 26f / 21f);
            MakeSpriteRect("LiveDot", liveBadge.transform, new Vector2(-50f, 0f), new Vector2(14f, 14f), new Color(0.20f, 0.94f, 0.66f, 1f), g.knobCircle, false, -1f);
            MakeTxt("LiveLbl", liveBadge.transform, new Vector2(12f, 0f), new Vector2(108f, 30f), "640×480", 20.0f, new Color(0.76f, 0.98f, 0.88f), TextAlignmentOptions.Center, font, true, -1f);

            MakeDivider(dc.transform, new Vector2(0f, 228f), 584f, new Color(1f, 1f, 1f, 0.14f), g.solidWhite);

            // Dual live sensor preview thumbnails with recessed precision bezels
            MakeTxt("DepLbl", dc.transform, new Vector2(-150f, 196f), new Vector2(276f, 30f), "DepthOperator 伪彩", 20.5f, labelMuted, TextAlignmentOptions.Center, font, false, -4f);
            MakeTxt("RgbLbl", dc.transform, new Vector2( 150f, 196f), new Vector2(276f, 30f), "RectifiedVST 左眼", 20.5f, labelMuted, TextAlignmentOptions.Center, font, false, -4f);

            Image depFr = MakeSpriteRect("DepFrame", dc.transform, new Vector2(-150f, 96f), new Vector2(284f, 168f),
                new Color(0.02f, 0.03f, 0.06f, 0.94f), g.chipBody, true, -3f, ppuMult: 1.4f);
            MakeSpriteRect("DepRim", depFr.transform, Vector2.zero, new Vector2(284f, 168f),
                new Color(1f, 1f, 1f, 0.14f), g.chipRim, true, -0.5f, ppuMult: 1.4f);
            Image rgbFr = MakeSpriteRect("RgbFrame", dc.transform, new Vector2( 150f, 96f), new Vector2(284f, 168f),
                new Color(0.02f, 0.03f, 0.06f, 0.94f), g.chipBody, true, -3f, ppuMult: 1.4f);
            MakeSpriteRect("RgbRim", rgbFr.transform, Vector2.zero, new Vector2(284f, 168f),
                new Color(1f, 1f, 1f, 0.14f), g.chipRim, true, -0.5f, ppuMult: 1.4f);
            ctrl.depthPreviewRawImage = MakeRawImg("DepthPreview", dc.transform, new Vector2(-150f, 96f), new Vector2(268f, 152f), g.rawPlaceholder, -4f);
            ctrl.rgbPreviewRawImage   = MakeRawImg("RgbPreview",   dc.transform, new Vector2( 150f, 96f), new Vector2(268f, 152f), g.rawPlaceholder, -4f);

            // Spacious recessed telemetry card with generous Retina typography!
            Image mBox = MakeSpriteRect("MetricsBox", dc.transform, new Vector2(0f, -74f), new Vector2(584f, 152f),
                new Color(0.03f, 0.04f, 0.07f, 0.56f), g.chipBody, true, -3f, ppuMult: 1.25f);
            MakeSpriteRect("MetricsRim", mBox.transform, Vector2.zero, new Vector2(584f, 152f),
                new Color(1f, 1f, 1f, 0.12f), g.chipRim, true, -0.5f, ppuMult: 1.25f);
            ctrl.diagMetricsText = MakeTxt("MetricsTxt", mBox.transform, Vector2.zero, new Vector2(544f, 132f),
                "等待 SpatialML 数据...", 21.0f, new Color(0.92f, 0.96f, 1.00f), TextAlignmentOptions.MidlineLeft, font, false, -2f);
            ctrl.diagMetricsText.textWrappingMode = TextWrappingModes.Normal;
            ctrl.diagMetricsText.lineSpacing = 12f;

            // VisionOS Recessed Segmented Source Switcher (RGB+Depth | Pure RGB | XR Hands)
            MakeTxt("SrcTitle", dc.transform, new Vector2(0f, -174f), new Vector2(584f, 30f), "追踪源热切 A/B 对比", 21.0f, labelMuted, TextAlignmentOptions.MidlineLeft, font, false, -4f);
            Image segTray = MakeSpriteRect("SrcTray", dc.transform, new Vector2(0f, -220f), new Vector2(584f, 60f),
                new Color(0.02f, 0.03f, 0.06f, 0.58f), g.pillSmBody, true, -3f, ppuMult: 26f / 30f);
            MakeSpriteRect("SrcTrayRim", segTray.transform, Vector2.zero, new Vector2(584f, 60f),
                new Color(1f, 1f, 1f, 0.12f), g.pillSmRim, true, -0.5f, ppuMult: 26f / 30f);

            string[] sNames = { "RGB+深度", "纯RGB", "XR Hands" };
            ctrl.trackingSourceBtnBgs  = new Image[3];
            ctrl.trackingSourceBtnRims = new Image[3];
            for (int i = 0; i < 3; i++)
            {
                Image b = MakeGlassButton($"SrcBtn_{i}", dc.transform, new Vector2(-190f + i * 190f, -220f), new Vector2(184f, 48f),
                    new Color(0f, 0f, 0f, 0f), g.pillSmBody, out Image rim, g.pillSmRim, ppuMult: 26f / 24f);
                ctrl.trackingSourceBtnBgs[i]  = b;
                ctrl.trackingSourceBtnRims[i] = rim;
                MakeTxt($"SL_{i}", b.transform, Vector2.zero, new Vector2(170f, 36f), sNames[i], 21.5f, Color.white, TextAlignmentOptions.Center, font, true, -2f);
            }

            // Bottom symmetric dual toggle pills: ONNX Frontend + Standalone Hologram Preview
            ctrl.onnxToggleBtnBg = MakeGlassButton("OnnxToggleBtn", dc.transform, new Vector2(-150f, -292f), new Vector2(284f, 52f),
                new Color(0.10f, 0.68f, 0.46f, 0.28f), g.pillSmBody, out _, g.pillSmRim, ppuMult: 26f / 26f);
            ctrl.onnxToggleBtnLabel = MakeTxt("OnnxLbl", ctrl.onnxToggleBtnBg.transform, Vector2.zero, new Vector2(260f, 36f),
                "端侧 ONNX：开启", 20.5f, new Color(0.84f, 1.00f, 0.92f), TextAlignmentOptions.Center, font, true, -2f);

            ctrl.hologramToggleBtnBg = MakeGlassButton("HologramToggleBtn", dc.transform, new Vector2(150f, -292f), new Vector2(284f, 52f),
                new Color(0.14f, 0.56f, 0.78f, 0.34f), g.pillSmBody, out _, g.pillSmRim, ppuMult: 26f / 26f);
            ctrl.hologramToggleBtnLabel = MakeTxt("HologramLbl", ctrl.hologramToggleBtnBg.transform, Vector2.zero, new Vector2(260f, 36f),
                "无实物全息：开启", 20.5f, new Color(0.84f, 0.96f, 1.00f), TextAlignmentOptions.Center, font, true, -2f);

            diagRoot.SetActive(false);

            // =========================================================================
            // 5. V4 RETINA TWO-SEGMENT INDUSTRIAL 3D FLOATING PART CALLOUT TAG!
            // =========================================================================
            GameObject callGo = new GameObject("SD_PartCalloutTag");
            callGo.transform.SetParent(parent, false);
            ctrl.calloutRoot = callGo.transform;

            Canvas cc = CreateWorldCanvas("CalloutCanvas", callGo.transform, 496f, 118f, 0.000166f);
            MakeVisionGlassPanel(cc.transform, new Vector2(496f, 118f), new Color(0.07f, 0.09f, 0.14f, 0.86f),
                new Color(1.00f, 0.40f, 0.28f, 0.78f), g.cardShadow, g.cardBody, g.cardRim, ppuMult: 40f / 28f, out ctrl.calloutRim);
            ctrl.calloutAccentDot = MakeSpriteRect("Dot", cc.transform, new Vector2(-212f, 22f), new Vector2(18f, 18f), new Color(1.00f, 0.34f, 0.24f, 1f), g.knobCircle, false, -4f);
            ctrl.calloutTitleText = MakeTxt("CTitle", cc.transform, new Vector2(18f, 22f),  new Vector2(422f, 38f), "高危排线 · SL/SR 与 2-Pin", 24.5f, Color.white, TextAlignmentOptions.MidlineLeft, font, true, -4f);
            ctrl.calloutSubText   = MakeTxt("CSub",   cc.transform, new Vector2(18f, -22f), new Vector2(422f, 34f), "翻盖角度 < 30° · 切勿生拉硬扯", 19.5f, new Color(0.84f, 0.90f, 0.98f, 0.78f), TextAlignmentOptions.MidlineLeft, font, false, -4f);

            Material ldrMat = CreateUrpUnlitTransparent("SD_CalloutLine", new Color(0.28f, 0.92f, 0.88f, 0.90f), 3062);
            var anchorGo = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            anchorGo.name = "CalloutAnchorDot";
            UnityEngine.Object.DestroyImmediate(anchorGo.GetComponent<Collider>());
            anchorGo.transform.SetParent(callGo.transform, false);
            anchorGo.transform.localScale = Vector3.one * 0.0034f;
            var anchorMr = anchorGo.GetComponent<MeshRenderer>();
            anchorMr.sharedMaterial = ldrMat;
            anchorMr.shadowCastingMode = ShadowCastingMode.Off;

            var elbowGo = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            elbowGo.name = "CalloutElbowDot";
            UnityEngine.Object.DestroyImmediate(elbowGo.GetComponent<Collider>());
            elbowGo.transform.SetParent(callGo.transform, false);
            elbowGo.transform.localScale = Vector3.one * 0.0020f;
            var elbowMr = elbowGo.GetComponent<MeshRenderer>();
            elbowMr.sharedMaterial = ldrMat;
            elbowMr.shadowCastingMode = ShadowCastingMode.Off;

            var diagGo = GameObject.CreatePrimitive(PrimitiveType.Cube);
            diagGo.name = "CalloutDiagBar";
            UnityEngine.Object.DestroyImmediate(diagGo.GetComponent<Collider>());
            diagGo.transform.SetParent(callGo.transform, false);
            var diagMr = diagGo.GetComponent<MeshRenderer>();
            diagMr.sharedMaterial = ldrMat;
            diagMr.shadowCastingMode = ShadowCastingMode.Off;

            var horizGo = GameObject.CreatePrimitive(PrimitiveType.Cube);
            horizGo.name = "CalloutHorizBar";
            UnityEngine.Object.DestroyImmediate(horizGo.GetComponent<Collider>());
            horizGo.transform.SetParent(callGo.transform, false);
            var horizMr = horizGo.GetComponent<MeshRenderer>();
            horizMr.sharedMaterial = ldrMat;
            horizMr.shadowCastingMode = ShadowCastingMode.Off;

            ctrl.calloutAnchorDot = anchorGo.transform;
            ctrl.calloutElbowDot  = elbowGo.transform;
            ctrl.calloutDiagBar   = diagGo.transform;
            ctrl.calloutHorizBar  = horizGo.transform;
            ctrl.calloutConnectorBar = horizGo.transform;
            ctrl.calloutLeaderRenderers = new[] { anchorMr, elbowMr, diagMr, horizMr };

            callGo.SetActive(false);
        }

        private static void BuildDetachedPartSpecimens(Transform parent, SpatialWeekendController ctrl, Camera cam, TMP_FontAsset font, SpatialGlassSpriteGen.GlassSpriteSet g)
        {
            var mgr = ctrl.specimenManager;
            if (mgr == null || ctrl.explodedPartGroups == null || ctrl.explodedPartGroups.Length < 6) return;

            GameObject root = new GameObject("SD_DetachedSpecimensPool");
            root.transform.SetParent(parent, false);
            mgr.specimensContainerRoot = root.transform;
            mgr.specimenRoots = new Transform[4];
            mgr.specimenColliders = new Collider[4];

            Type hoverEffectType = Type.GetType("ByteDance.PICO.SpatialAdapter.Component.SpatialAdapterHoverEffect, ByteDance.PICO.SpatialAdapter.Runtime");
            // Map 4 Inspector Part Slots -> Real 7-Layer CAD Groups: 0=SL/SR(g3), 1=Battery(g1), 2=HAC PCB(g4), 3=6HLa Stick(g5)
            int[] srcGroupIndices = { 3, 1, 4, 5 };
            string[] specNames = { "Specimen_0_SLSR_Rail", "Specimen_1_Battery525", "Specimen_2_HAC016_PCB", "Specimen_3_6HLa_Stick" };

            for (int i = 0; i < 4; i++)
            {
                Transform srcGroup = ctrl.explodedPartGroups[srcGroupIndices[i]];
                GameObject sGo = new GameObject(specNames[i]);
                sGo.transform.SetParent(root.transform, false);

                // Compute geometric center of source group meshes so 360° air inspection pivots around exact part center!
                Bounds grpBounds = new Bounds();
                bool hasBounds = false;
                var mfs = srcGroup.GetComponentsInChildren<MeshFilter>(true);
                foreach (var mf in mfs)
                {
                    if (mf.sharedMesh == null) continue;
                    Bounds mb = mf.sharedMesh.bounds;
                    Vector3 c = mf.transform.localPosition + mf.transform.localRotation * Vector3.Scale(mb.center, mf.transform.localScale);
                    Vector3 ext = Vector3.Scale(mb.extents, new Vector3(Mathf.Abs(mf.transform.localScale.x), Mathf.Abs(mf.transform.localScale.y), Mathf.Abs(mf.transform.localScale.z)));
                    Bounds b = new Bounds(c, ext * 2f);
                    if (!hasBounds) { grpBounds = b; hasBounds = true; } else grpBounds.Encapsulate(b);
                }
                Vector3 pivotOffset = hasBounds ? grpBounds.center : Vector3.zero;

                foreach (var mf in mfs)
                {
                    if (mf.sharedMesh == null) continue;
                    var mr = mf.GetComponent<MeshRenderer>();
                    Material mat = mr != null ? mr.sharedMaterial : null;
                    if (mat == null) continue;
                    var cloneNode = CreateMeshNode(sGo.transform, mf.name, mf.sharedMesh, mat,
                        mf.transform.localPosition - pivotOffset, mf.transform.localRotation, mf.transform.localScale);
                    if (hoverEffectType != null && cloneNode.GetComponent(hoverEffectType) == null)
                        cloneNode.AddComponent(hoverEffectType);
                }

                var box = sGo.AddComponent<BoxCollider>();
                box.center = Vector3.zero;
                box.size = hasBounds
                    ? Vector3.Max(grpBounds.size + new Vector3(0.012f, 0.012f, 0.014f), new Vector3(0.026f, 0.032f, 0.018f))
                    : new Vector3(0.036f, 0.068f, 0.020f);
                if (hoverEffectType != null && sGo.GetComponent(hoverEffectType) == null)
                    sGo.AddComponent(hoverEffectType);

                mgr.specimenRoots[i] = sGo.transform;
                mgr.specimenColliders[i] = box;
                sGo.SetActive(false);
            }

            // Shared Smoked-Glass 3D Info Plaque above active pulled-out specimen
            Color glassSmoked = new Color(0.032f, 0.042f, 0.064f, 0.90f);
            Color rimCyan = new Color(0.32f, 0.88f, 1.00f, 0.56f);

            GameObject plaqueGo = new GameObject("SD_SpecimenPlaque");
            plaqueGo.transform.SetParent(root.transform, false);
            Canvas pc = CreateWorldCanvas("SpecimenPlaqueCanvas", plaqueGo.transform, 496f, 102f, 0.000172f);
            MakeVisionGlassPanel(pc.transform, new Vector2(496f, 102f), glassSmoked, rimCyan,
                g.cardShadow, g.dockPillBody, g.dockPillRim, ppuMult: 58f / 51f, out _);
            mgr.plaqueAccentDot = MakeSpriteRect("SpDot", pc.transform, new Vector2(-214f, 20f), new Vector2(16f, 16f),
                new Color(0.18f, 0.92f, 0.62f, 1f), g.knobCircle, false, -4f);
            mgr.plaqueTitleText = MakeTxt("SpTitle", pc.transform, new Vector2(-46f, 20f), new Vector2(296f, 36f),
                "HAC-016 双面主控板", 23.0f, Color.white, TextAlignmentOptions.MidlineLeft, font, true, -4f);
            Image zoomPill = MakeSpriteRect("SpZoomBg", pc.transform, new Vector2(166f, 20f), new Vector2(124f, 32f),
                new Color(0.14f, 0.62f, 0.80f, 0.34f), g.pillSmBody, true, -4f, ppuMult: 26f / 16f);
            mgr.plaqueScaleText = MakeTxt("SpZoomTxt", zoomPill.transform, Vector2.zero, new Vector2(118f, 28f),
                "1.5x 3D 检视", 16.0f, new Color(0.84f, 0.98f, 1.00f, 1f), TextAlignmentOptions.Center, font, true, -2f);
            mgr.plaqueSubText = MakeTxt("SpSub", pc.transform, new Vector2(10f, -20f), new Vector2(436f, 32f),
                "集成 5×ZIF 卡扣 · 蓝牙/Wi-Fi 射频核心", 18.5f, new Color(0.88f, 0.94f, 1.00f, 0.90f), TextAlignmentOptions.MidlineLeft, font, false, -4f);
            mgr.plaqueRoot = plaqueGo.transform;
            plaqueGo.SetActive(false);

            // Shared Ergonomic Return Pill Button cleanly below active pulled-out specimen (>= 3.8 deg eye-hand hit target!)
            GameObject retGo = new GameObject("SD_SpecimenReturnBtn");
            retGo.transform.SetParent(root.transform, false);
            Canvas rc = CreateWorldCanvas("SpecimenReturnCanvas", retGo.transform, 296f, 68f, 0.000172f);
            mgr.returnBtnBg = MakeGlassButton("ReturnPillBtn", rc.transform, Vector2.zero, new Vector2(286f, 62f),
                new Color(0.05f, 0.16f, 0.24f, 0.94f), g.pillSmBody, out Image retRim, g.pillSmRim, ppuMult: 26f / 31f);
            if (retRim != null) retRim.color = new Color(0.42f, 0.92f, 1.00f, 0.78f);
            var retCol = mgr.returnBtnBg.GetComponent<BoxCollider>();
            if (retCol != null) retCol.size = new Vector3(304f, 76f, 28f);
            MakeTxt("ReturnPillLbl", mgr.returnBtnBg.transform, Vector2.zero, new Vector2(266f, 40f),
                "← 放回手柄原位", 22.5f, Color.white, TextAlignmentOptions.Center, font, true, -2f);
            mgr.returnBtnRoot = retGo.transform;
            retGo.SetActive(false);

            // Quantum Origin Tether (URP/Unlit thin glowing filament + origin/target dots)
            Material tetherMat = CreateUrpUnlitTransparent("SD_SpecimenTether", new Color(0.24f, 0.94f, 0.86f, 0.72f), 3058);
            var tBar = GameObject.CreatePrimitive(PrimitiveType.Cube);
            tBar.name = "SD_SpecimenTetherBar";
            UnityEngine.Object.DestroyImmediate(tBar.GetComponent<Collider>());
            tBar.transform.SetParent(root.transform, false);
            var tBarMr = tBar.GetComponent<MeshRenderer>();
            tBarMr.sharedMaterial = tetherMat;
            tBarMr.shadowCastingMode = ShadowCastingMode.Off;

            var tOrig = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            tOrig.name = "SD_SpecimenOriginDot";
            UnityEngine.Object.DestroyImmediate(tOrig.GetComponent<Collider>());
            tOrig.transform.SetParent(root.transform, false);
            var tOrigMr = tOrig.GetComponent<MeshRenderer>();
            tOrigMr.sharedMaterial = tetherMat;
            tOrigMr.shadowCastingMode = ShadowCastingMode.Off;

            var tTgt = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            tTgt.name = "SD_SpecimenTargetDot";
            UnityEngine.Object.DestroyImmediate(tTgt.GetComponent<Collider>());
            tTgt.transform.SetParent(root.transform, false);
            var tTgtMr = tTgt.GetComponent<MeshRenderer>();
            tTgtMr.sharedMaterial = tetherMat;
            tTgtMr.shadowCastingMode = ShadowCastingMode.Off;

            mgr.tetherBar = tBar.transform;
            mgr.tetherOriginDot = tOrig.transform;
            mgr.tetherTargetDot = tTgt.transform;
            mgr.tetherRenderers = new Renderer[] { tBarMr, tOrigMr, tTgtMr };
            tBar.SetActive(false); tOrig.SetActive(false); tTgt.SetActive(false);

            // Magnetic Snap-Back Halo Ring (16-segment pure URP/Unlit ring, ZERO custom HLSL!)
            Material snapMat = CreateUrpUnlitTransparent("SD_SnapHaloMat", new Color(0.20f, 0.98f, 0.72f, 0.85f), 3064);
            GameObject snapRing = BuildSegmentedUnlitRing("SD_SpecimenSnapHalo", root.transform, snapMat, 16, 0.5f, 0.045f, out Renderer snapFirstMr);
            mgr.snapHaloRing = snapRing.transform;
            mgr.snapHaloRenderer = snapFirstMr;
            snapRing.SetActive(false);

            // 3D Bare-Hand Gesture Charge Ring (16-segment pure URP/Unlit ring for Palm-Up / Middle-Pinch / Two-Hand Spread!)
            Material chargeMat = CreateUrpUnlitTransparent("SD_GestureChargeMat", new Color(0.30f, 0.82f, 1.00f, 0.90f), 3066);
            GameObject chargeRing = BuildSegmentedUnlitRing("SD_GestureChargeRing", parent, chargeMat, 16, 0.5f, 0.075f, out Renderer chargeFirstMr);
            if (ctrl.gestureController != null)
            {
                ctrl.gestureController.gestureChargeRing = chargeRing.transform;
                ctrl.gestureController.gestureChargeRingRenderer = chargeFirstMr;
            }
            chargeRing.SetActive(false);
        }

        private static GameObject BuildSegmentedUnlitRing(string name, Transform parent, Material mat, int segs, float radius, float thickness, out Renderer firstRenderer)
        {
            GameObject ring = new GameObject(name);
            ring.transform.SetParent(parent, false);
            firstRenderer = null;
            float segLen = (2f * Mathf.PI * radius / segs) * 0.82f;
            for (int i = 0; i < segs; i++)
            {
                float ang = (i / (float)segs) * Mathf.PI * 2f;
                var seg = GameObject.CreatePrimitive(PrimitiveType.Cube);
                seg.name = $"Seg_{i}";
                UnityEngine.Object.DestroyImmediate(seg.GetComponent<Collider>());
                seg.transform.SetParent(ring.transform, false);
                seg.transform.localPosition = new Vector3(Mathf.Cos(ang) * radius, Mathf.Sin(ang) * radius, 0f);
                seg.transform.localRotation = Quaternion.Euler(0f, 0f, ang * Mathf.Rad2Deg + 90f);
                seg.transform.localScale = new Vector3(segLen, thickness, thickness);
                var mr = seg.GetComponent<MeshRenderer>();
                mr.sharedMaterial = mat;
                mr.shadowCastingMode = ShadowCastingMode.Off;
                if (firstRenderer == null) firstRenderer = mr;
            }
            return ring;
        }

        // =========================================================================
        // 1080P 4x MSAA VERIFICATION STILLS + 28s 6-ACT FULL-FLOW VIDEO RECORDER!
        // =========================================================================
        private const string KeyMode = "SD_V2_CaptureMode"; // 0=none, 1=stills, 2=video
        private static int _idx, _warmup;
        private static bool _inited;
        private static Camera _cam;
        private static SpatialWeekendController _ctrl;
        private static RenderTexture _rt;
        private static Texture2D _tex;
        private const int VideoFps = 30;
        private const int VideoTotalFrames = 840; // 28.0 seconds @ 30fps!
        private const int ZeroCheatTotalFrames = 720; // 24.0 seconds @ 30fps!
        private static readonly List<SpatialWeekendController.ZeroCheatFrameMetrics> _zcLog = new List<SpatialWeekendController.ZeroCheatFrameMetrics>(768);

        private static readonly string[] StillNames =
        {
            "01_v2_visionos_clean_dock.png",
            "02_v2_highrisk_ribbon_callout.png",
            "03_v2_inspector_pcb_depth_lab.png",
            "04_v2_sidebyside_7layer_ab.png",
        };

        [InitializeOnLoadMethod]
        private static void HookCaptureReload()
        {
            if (SessionState.GetInt(KeyMode, 0) > 0)
            {
                EditorApplication.update -= OnCaptureUpdate;
                EditorApplication.update += OnCaptureUpdate;
            }
        }

        private static readonly string[] V5VerifyNames =
        {
            "v5_01_ui_voice_and_pullout_hint.png",
            "v5_02_pullout_pcb_from_ui.png",
            "v5_03_voice_summon_zoom_stick.png",
            "v5_04_twohand_spread_gesture.png",
            "v5_05_palm_wake_voice_and_hazard.png"
        };
        private const string V5VerifyOut = @"C:\Users\JingwenZhang\.gemini\antigravity\brain\fc5eb567-cbed-4ecd-bcbc-46f4b9b68072\v5_verify";
        private const string V5VideoFramesOut = @"C:\Users\JingwenZhang\.gemini\antigravity\brain\fc5eb567-cbed-4ecd-bcbc-46f4b9b68072\scratch\v5_video_frames";
        private const int V5VideoTotalFrames = 615; // 20.5 seconds @ 30fps!

        public static void RecordV5InteractiveVideoFrames()
        {
            Directory.CreateDirectory(V5VideoFramesOut);
            foreach (var f in Directory.GetFiles(V5VideoFramesOut, "*.png")) File.Delete(f);
            SessionState.SetInt(KeyMode, 7);
            _idx = 0; _warmup = 0; _inited = false;
            EditorSceneManager.OpenScene(ScenePath, OpenSceneMode.Single);
            EditorApplication.update -= OnCaptureUpdate;
            EditorApplication.update += OnCaptureUpdate;
            EditorApplication.isPlaying = true;
        }

        public static void CaptureV5InteractionStills()
        {
            Directory.CreateDirectory(V5VerifyOut);
            foreach (var f in Directory.GetFiles(V5VerifyOut, "*.png")) File.Delete(f);
            SessionState.SetInt(KeyMode, 6);
            _idx = 0; _warmup = 0; _inited = false;
            EditorSceneManager.OpenScene(ScenePath, OpenSceneMode.Single);
            EditorApplication.update -= OnCaptureUpdate;
            EditorApplication.update += OnCaptureUpdate;
            EditorApplication.isPlaying = true;
        }

        public static void CaptureVerificationStills()
        {
            Directory.CreateDirectory(StillsOut);
            foreach (var f in Directory.GetFiles(StillsOut, "*.png")) File.Delete(f);
            SessionState.SetInt(KeyMode, 1);
            _idx = 0; _warmup = 0; _inited = false;
            EditorSceneManager.OpenScene(ScenePath, OpenSceneMode.Single);
            EditorApplication.update -= OnCaptureUpdate;
            EditorApplication.update += OnCaptureUpdate;
            EditorApplication.isPlaying = true;
        }

        public static void RecordShowcaseVideoFrames()
        {
            Directory.CreateDirectory(VideoFrames);
            foreach (var f in Directory.GetFiles(VideoFrames, "*.png")) File.Delete(f);
            SessionState.SetInt(KeyMode, 2);
            _idx = 0; _warmup = 0; _inited = false;
            EditorSceneManager.OpenScene(ScenePath, OpenSceneMode.Single);
            EditorApplication.update -= OnCaptureUpdate;
            EditorApplication.update += OnCaptureUpdate;
            EditorApplication.isPlaying = true;
        }

        public static void RunZeroCheatMetricsOnly()
        {
            SessionState.SetInt(KeyMode, 3);
            _idx = 0; _warmup = 0; _inited = false; _zcLog.Clear();
            EditorSceneManager.OpenScene(ScenePath, OpenSceneMode.Single);
            EditorApplication.update -= OnCaptureUpdate;
            EditorApplication.update += OnCaptureUpdate;
            EditorApplication.isPlaying = true;
        }

        public static void RecordZeroCheatTrackingVideo()
        {
            Directory.CreateDirectory(ZeroCheatFrames);
            foreach (var f in Directory.GetFiles(ZeroCheatFrames, "*.png")) File.Delete(f);
            SessionState.SetInt(KeyMode, 4);
            _idx = 0; _warmup = 0; _inited = false; _zcLog.Clear();
            EditorSceneManager.OpenScene(ScenePath, OpenSceneMode.Single);
            EditorApplication.update -= OnCaptureUpdate;
            EditorApplication.update += OnCaptureUpdate;
            EditorApplication.isPlaying = true;
        }

        public static void RecordShowcaseVideoFrames2K()
        {
            Directory.CreateDirectory(VideoFrames2K);
            foreach (var f in Directory.GetFiles(VideoFrames2K, "*.png")) File.Delete(f);
            SessionState.SetInt(KeyMode, 5);
            _idx = 0; _warmup = 0; _inited = false; _zcLog.Clear();
            EditorSceneManager.OpenScene(ScenePath, OpenSceneMode.Single);
            EditorApplication.update -= OnCaptureUpdate;
            EditorApplication.update += OnCaptureUpdate;
            EditorApplication.isPlaying = true;
        }

        private static void OnCaptureUpdate()
        {
            int mode = SessionState.GetInt(KeyMode, 0);
            if (mode == 0 || !EditorApplication.isPlaying) return;

            if (!_inited)
            {
                _cam = Camera.main;
                _ctrl = UnityEngine.Object.FindFirstObjectByType<SpatialWeekendController>();
                if (_cam == null || _ctrl == null) return;
                int capW = (mode == 5) ? 2560 : 1920;
                int capH = (mode == 5) ? 1440 : 1080;
                _cam.clearFlags = CameraClearFlags.SolidColor;
                _cam.backgroundColor = new Color(0.84f, 0.87f, 0.91f, 1f);
                _cam.allowHDR = false;
                _cam.allowMSAA = true;
                _rt = new RenderTexture(capW, capH, 24, RenderTextureFormat.ARGB32) { antiAliasing = 4 };
                _rt.Create();
                _tex = new Texture2D(capW, capH, TextureFormat.RGB24, false);
                _inited = true;
                return;
            }

            if (mode == 1)
            {
                if (_idx >= StillNames.Length) { FinishCapture("[SpatialDemoBuilder] Captured 4 V2 stills cleanly!"); return; }
                _ctrl.ApplyEditorVerificationPreset(_idx);
                if (++_warmup < 5) return;
                GrabFrame(Path.Combine(StillsOut, StillNames[_idx]));
                _idx++; _warmup = 0;
            }
            else if (mode == 2 || mode == 5)
            {
                // Cold-start 100% zero-cheat MVP showcase on warmup frame 0 (ZERO pre-seeding or ground-truth copy!)
                if (_warmup == 0)
                {
                    _ctrl.BeginMvpShowcase();
                    _zcLog.Clear();
                    _warmup = 1;
                    return;
                }
                string outDir = (mode == 5) ? VideoFrames2K : VideoFrames;
                if (_idx >= VideoTotalFrames)
                {
                    DumpMvpZeroCheatSummaryCsv();
                    FinishCapture($"[SpatialDemoBuilder] Recorded {VideoTotalFrames} ZERO-CHEAT MVP {(mode == 5 ? "2K 2560x1440" : "1080p")} video frames (28s @ 30fps) cleanly!");
                    return;
                }

                float tSec = _idx / (float)VideoFps;
                var m = _ctrl.EvaluateShowcaseTimeline(tSec, 1f / VideoFps);
                _zcLog.Add(m);
                GrabFrame(Path.Combine(outDir, $"frame_{_idx:D4}.png"));
                _idx++;
                if (_idx % 120 == 0)
                    Debug.Log($"[SpatialDemoBuilder] MVP {(mode == 5 ? "2K" : "1080p")} Zero-Cheat progress: {_idx}/{VideoTotalFrames} | Act{m.phase} ({m.modeTag}) Lock={m.locked} PosErr={m.posErrMm:F1}mm RotErr={m.rotErrDeg:F1}deg Jit={m.jitterPosMm:F2}mm Solve={m.solveMs:F1}ms");
            }
            else if (mode == 7)
            {
                if (_warmup == 0)
                {
                    _ctrl.BeginV5InteractiveVideo();
                    _warmup = 1;
                    return;
                }
                if (_idx >= V5VideoTotalFrames)
                {
                    FinishCapture($"[SpatialDemoBuilder] Recorded {V5VideoTotalFrames} V5 Interactive 1080p video frames cleanly!");
                    return;
                }
                float tSec = _idx / (float)VideoFps;
                _ctrl.EvaluateV5InteractiveVideo(tSec, 1f / VideoFps);
                GrabFrame(Path.Combine(V5VideoFramesOut, $"frame_{_idx:D4}.png"));
                _idx++;
                if (_idx % 120 == 0)
                    Debug.Log($"[SpatialDemoBuilder] V5 Interactive Video progress: {_idx}/{V5VideoTotalFrames} (t={tSec:F1}s)");
            }
            else if (mode == 6)
            {
                if (_idx >= V5VerifyNames.Length) { FinishCapture("[SpatialDemoBuilder] Captured 5 V5 Interactive Verification stills cleanly!"); return; }
                _ctrl.ApplyV5VerificationPreset(_idx);
                if (++_warmup < 6) return;
                GrabFrame(Path.Combine(V5VerifyOut, V5VerifyNames[_idx]));
                _idx++; _warmup = 0;
            }
            else if (mode == 3 || mode == 4)
            {
                if (_warmup == 0)
                {
                    _ctrl.BeginZeroCheatBenchmark();
                    _zcLog.Clear();
                    _warmup = 1;
                    return;
                }
                if (_idx >= ZeroCheatTotalFrames)
                {
                    DumpZeroCheatSummaryCsv();
                    FinishCapture($"[SpatialDemoBuilder] Zero-Cheat Benchmark COMPLETE (mode={mode}, frames={_zcLog.Count})!");
                    return;
                }

                float tSec = _idx / (float)VideoFps;
                var m = _ctrl.EvaluateZeroCheatBenchmark(tSec, 1f / VideoFps);
                _zcLog.Add(m);
                if (mode == 4)
                    GrabFrame(Path.Combine(ZeroCheatFrames, $"frame_{_idx:D4}.png"));
                _idx++;
                if (_idx % 120 == 0)
                    Debug.Log($"[ZeroCheat] Frame {_idx}/{ZeroCheatTotalFrames} | P{m.phase} ({m.modeTag}) Lock={m.locked} PosErr={m.posErrMm:F1}mm ZErr={m.zErrMm:F1}mm RotErr={m.rotErrDeg:F1}deg Solve={m.solveMs:F1}ms Inl={m.inliers}");
            }
        }

        private static void DumpMvpZeroCheatSummaryCsv()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(MvpMetricsCsv));
            using (var sw = new StreamWriter(MvpMetricsCsv, false, new System.Text.UTF8Encoding(false)))
            {
                sw.WriteLine("frame,time_s,act,mode,locked,pos_err_mm,z_err_mm,rot_err_deg,jitter_mm,jitter_deg,onnx_ms,solve_ms,inliers,depth_resid_mm,depth_acc");
                for (int i = 0; i < _zcLog.Count; i++)
                {
                    var m = _zcLog[i];
                    sw.WriteLine($"{i},{m.timeSec:F3},{m.phase},{m.modeTag},{(m.locked ? 1 : 0)},{m.posErrMm:F2},{m.zErrMm:F2},{m.rotErrDeg:F2},{m.jitterPosMm:F2},{m.jitterRotDeg:F2},{m.onnxMs:F2},{m.solveMs:F2},{m.inliers},{m.depthResidMm:F2},{(m.depthAccepted ? 1 : 0)}");
                }
            }

            for (int a = 1; a <= 6; a++)
            {
                var rows = _zcLog.Where(r => r.phase == a).ToList();
                var lockedRows = rows.Where(r => r.locked).ToList();
                if (rows.Count == 0) continue;
                float lockPct = 100f * lockedRows.Count / rows.Count;
                float avgPos = lockedRows.Count > 0 ? lockedRows.Average(r => r.posErrMm) : 999f;
                float avgZ   = lockedRows.Count > 0 ? lockedRows.Average(r => r.zErrMm) : 999f;
                float avgRot = lockedRows.Count > 0 ? lockedRows.Average(r => r.rotErrDeg) : 180f;
                float avgJitMm  = lockedRows.Count > 1 ? lockedRows.Skip(1).Average(r => r.jitterPosMm) : 0f;
                float avgJitDeg = lockedRows.Count > 1 ? lockedRows.Skip(1).Average(r => r.jitterRotDeg) : 0f;
                float avgMs  = rows.Average(r => r.solveMs);
                float depAcc = 100f * rows.Count(r => r.depthAccepted) / rows.Count;
                Debug.Log($"[MVP ZeroCheat SUMMARY] Act {a}: Lock={lockPct:F0}% | AvgPos={avgPos:F1}mm | AvgZ={avgZ:F1}mm | AvgRot={avgRot:F1}deg | Jitter={avgJitMm:F2}mm/{avgJitDeg:F2}deg | Solve={avgMs:F1}ms | DepthAcc={depAcc:F0}%");
            }
        }

        private static void DumpZeroCheatSummaryCsv()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ZeroCheatCsv));
            using (var sw = new StreamWriter(ZeroCheatCsv, false, new System.Text.UTF8Encoding(false)))
            {
                sw.WriteLine("frame,time_s,phase,mode,hand_occ,locked,pos_err_mm,z_err_mm,rot_err_deg,jitter_mm,jitter_deg,onnx_ms,solve_ms,inliers,fg_px,depth_resid_mm,depth_acc");
                for (int i = 0; i < _zcLog.Count; i++)
                {
                    var m = _zcLog[i];
                    sw.WriteLine($"{i},{m.timeSec:F3},{m.phase},{m.modeTag},{(m.handOccludingSensor ? 1 : 0)},{(m.locked ? 1 : 0)},{m.posErrMm:F2},{m.zErrMm:F2},{m.rotErrDeg:F2},{m.jitterPosMm:F2},{m.jitterRotDeg:F2},{m.onnxMs:F2},{m.solveMs:F2},{m.inliers},{m.fgPixels},{m.depthResidMm:F2},{(m.depthAccepted ? 1 : 0)}");
                }
            }

            for (int p = 1; p <= 5; p++)
            {
                var rows = _zcLog.Where(r => r.phase == p).ToList();
                var lockedRows = rows.Where(r => r.locked).ToList();
                if (rows.Count == 0) continue;
                float lockPct = 100f * lockedRows.Count / rows.Count;
                float avgPos = lockedRows.Count > 0 ? lockedRows.Average(r => r.posErrMm) : 999f;
                float p95Pos = lockedRows.Count > 0 ? lockedRows.OrderBy(r => r.posErrMm).ElementAt(Mathf.Min(lockedRows.Count - 1, (int)(lockedRows.Count * 0.95f))).posErrMm : 999f;
                float avgZ   = lockedRows.Count > 0 ? lockedRows.Average(r => r.zErrMm) : 999f;
                float avgRot = lockedRows.Count > 0 ? lockedRows.Average(r => r.rotErrDeg) : 180f;
                float avgJitMm  = lockedRows.Count > 1 ? lockedRows.Skip(1).Average(r => r.jitterPosMm) : 0f;
                float avgJitDeg = lockedRows.Count > 1 ? lockedRows.Skip(1).Average(r => r.jitterRotDeg) : 0f;
                float avgMs  = rows.Average(r => r.solveMs);
                float depAcc = 100f * rows.Count(r => r.depthAccepted) / rows.Count;
                Debug.Log($"[ZeroCheat SUMMARY] Phase {p} ({rows[0].modeTag}): Lock={lockPct:F0}% | AvgPos={avgPos:F1}mm (P95={p95Pos:F1}mm) | AvgZ={avgZ:F1}mm | AvgRot={avgRot:F1}deg | Jitter={avgJitMm:F2}mm/{avgJitDeg:F2}deg | Solve={avgMs:F1}ms | DepthAcc={depAcc:F0}%");
            }
        }

        private static void GrabFrame(string outPath)
        {
            var prevT = _cam.targetTexture;
            var prevA = RenderTexture.active;
            _cam.targetTexture = _rt;
            _cam.Render();
            RenderTexture.active = _rt;
            _tex.ReadPixels(new Rect(0, 0, _rt.width, _rt.height), 0, 0);
            _tex.Apply(false, false);
            _cam.targetTexture = prevT;
            RenderTexture.active = prevA;
            File.WriteAllBytes(outPath, _tex.EncodeToPNG());
        }

        private static void FinishCapture(string msg)
        {
            SessionState.SetInt(KeyMode, 0);
            EditorApplication.update -= OnCaptureUpdate;
            if (_rt != null) { _rt.Release(); UnityEngine.Object.DestroyImmediate(_rt); }
            if (_tex != null) UnityEngine.Object.DestroyImmediate(_tex);
            Debug.Log(msg);
            EditorApplication.isPlaying = false;
            EditorApplication.Exit(0);
        }

        // =========================================================================
        // HELPERS
        // =========================================================================
        private static GameObject CreateHologramRingObject(string name, Transform parent, float innerRadius, float outerRadius, int segments, Material mat)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            var mf = go.AddComponent<MeshFilter>();
            var mr = go.AddComponent<MeshRenderer>();
            mr.sharedMaterial = mat;
            mr.shadowCastingMode = ShadowCastingMode.Off;
            mr.receiveShadows = false;

            var mesh = new Mesh { name = name + "_Mesh" };
            var verts = new Vector3[(segments + 1) * 2];
            var norms = new Vector3[verts.Length];
            var uvs = new Vector2[verts.Length];
            var tris = new int[segments * 12]; // double-sided so visible from above AND below!
            for (int i = 0; i <= segments; i++)
            {
                float a = (float)i / segments * Mathf.PI * 2f;
                float c = Mathf.Cos(a);
                float s = Mathf.Sin(a);
                verts[i * 2]     = new Vector3(c * innerRadius, 0f, s * innerRadius);
                verts[i * 2 + 1] = new Vector3(c * outerRadius, 0f, s * outerRadius);
                norms[i * 2]     = Vector3.up;
                norms[i * 2 + 1] = Vector3.up;
                uvs[i * 2]       = new Vector2((float)i / segments, 0f);
                uvs[i * 2 + 1]   = new Vector2((float)i / segments, 1f);
            }
            int ti = 0;
            for (int i = 0; i < segments; i++)
            {
                int i0 = i * 2, i1 = i0 + 1, i2 = i0 + 2, i3 = i0 + 3;
                // Top face
                tris[ti++] = i0; tris[ti++] = i2; tris[ti++] = i1;
                tris[ti++] = i1; tris[ti++] = i2; tris[ti++] = i3;
                // Bottom face
                tris[ti++] = i0; tris[ti++] = i1; tris[ti++] = i2;
                tris[ti++] = i1; tris[ti++] = i3; tris[ti++] = i2;
            }
            mesh.vertices = verts;
            mesh.normals = norms;
            mesh.uv = uvs;
            mesh.triangles = tris;
            mesh.RecalculateBounds();
            string meshDir = "Assets/SpatialDemo/Meshes";
            Directory.CreateDirectory(Path.GetFullPath(meshDir));
            string meshAssetPath = $"{meshDir}/{name}_Mesh.asset";
            if (File.Exists(Path.GetFullPath(meshAssetPath))) AssetDatabase.DeleteAsset(meshAssetPath);
            AssetDatabase.CreateAsset(mesh, meshAssetPath);
            mf.sharedMesh = AssetDatabase.LoadAssetAtPath<Mesh>(meshAssetPath);
            return go;
        }

        private static TMP_FontAsset BakeCjkSdfFont()
        {
            // Prefer DengXian Bold (Dengb.ttf) for crisp geometric stroke weight on both dark glass & bright pills!
            string winFont = File.Exists(@"C:\Windows\Fonts\Dengb.ttf") ? @"C:\Windows\Fonts\Dengb.ttf" : @"C:\Windows\Fonts\Deng.ttf";
            string boldAssetPath = "Assets/SpatialDemo/UI/Dengb.ttf";
            string absTtf = Path.GetFullPath(boldAssetPath);
            if (!File.Exists(absTtf) && File.Exists(winFont))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(absTtf));
                File.Copy(winFont, absTtf, true);
                AssetDatabase.ImportAsset(boldAssetPath, ImportAssetOptions.ForceSynchronousImport);
            }
            string useTtfPath = File.Exists(absTtf) ? boldAssetPath : FontTtfPath;

            var chars = new HashSet<char>(" !\"#$%&'()*+,-./0123456789:;<=>?@ABCDEFGHIJKLMNOPQRSTUVWXYZ[\\]^_`abcdefghijklmnopqrstuvwxyz{|}~●○▲◆·×→←—…");
            foreach (var cs in Directory.GetFiles(Path.GetFullPath("Assets/SpatialDemo"), "*.cs", SearchOption.AllDirectories))
            {
                foreach (char ch in File.ReadAllText(cs))
                    if (ch >= 0x20 && !char.IsControl(ch)) chars.Add(ch);
            }

            Font srcFont = AssetDatabase.LoadAssetAtPath<Font>(useTtfPath);
            TMP_FontAsset fa = TMP_FontAsset.CreateFontAsset(srcFont, 64, 5, GlyphRenderMode.SDFAA, 2048, 2048, AtlasPopulationMode.Dynamic);
            fa.TryAddCharacters(new string(chars.ToArray()), out string missing);
            fa.atlasPopulationMode = AtlasPopulationMode.Static;
            if (File.Exists(Path.GetFullPath(FontSdfPath))) AssetDatabase.DeleteAsset(FontSdfPath);
            AssetDatabase.CreateAsset(fa, FontSdfPath);
            if (fa.material != null) AssetDatabase.AddObjectToAsset(fa.material, fa);
            if (fa.atlasTextures != null)
                foreach (var at in fa.atlasTextures) if (at != null) AssetDatabase.AddObjectToAsset(at, fa);
            EditorUtility.SetDirty(fa);
            AssetDatabase.SaveAssets();
            Debug.Log($"[SpatialDemoBuilder] Baked V2 CJK SDF: ok={string.IsNullOrEmpty(missing)}, missing='{missing}', glyphs={chars.Count}");
            return fa;
        }

        private static int ResolveGroupIndex(string name)
        {
            for (int i = 0; i < GroupKeys.Length; i++)
                if (name.StartsWith(GroupKeys[i] + "_") || name.StartsWith(GroupKeys[i] + "-") || name.Contains("_" + GroupKeys[i])) return i;
            if (name.Contains("pcb") || name.Contains("board") || name.Contains("chip") || name.Contains("ic") || name.Contains("zif")) return 4;
            if (name.Contains("stick") || name.Contains("thumb") || name.Contains("6hla")) return 5;
            if (name.Contains("bat") || name.Contains("cell") || name.Contains("hac006")) return 1;
            if (name.Contains("rail") || name.Contains("sl") || name.Contains("sr") || name.Contains("flex")) return 3;
            if (name.Contains("mid") || name.Contains("frame") || name.Contains("cradle")) return 2;
            if (name.Contains("front") || name.Contains("button") || name.Contains("nfc") || name.Contains("rumble") || name.Contains("lra")) return 6;
            return 0;
        }

        private static string ResolveColorKey(string name)
        {
            // Exact physical material tags authored in colleague's 77-mesh RightJoyConInternals.fbx!
            if (name.Contains("__mask") || name.Contains("pcb")) return "mask";
            if (name.Contains("__trace")) return "trace";
            if (name.Contains("__blueflex")) return "blueflex";
            if (name.Contains("__amber")) return "amber";
            if (name.Contains("__gold")) return "gold";
            if (name.Contains("__copper") || name.Contains("coil") || name.Contains("nfc")) return "copper";
            if (name.Contains("__redwire")) return "redwire";
            if (name.Contains("__irglass")) return "irglass";
            if (name.Contains("__lightpipe")) return "lightpipe";
            if (name.Contains("__pouch")) return "pouch";
            if (name.Contains("__tin")) return "tin";
            if (name.Contains("__steel")) return "steel";
            if (name.Contains("__chip")) return "chip";
            if (name.Contains("__carbon")) return "carbon";
            if (name.Contains("__enamel")) return "enamel";
            if (name.Contains("__silicone") || name.Contains("__foam")) return "silicone";
            if (name.Contains("__paper") || name.Contains("__spacer")) return "paper";
            if (name.Contains("__carrier")) return "carrier";
            if (name.Contains("__plastic")) return "plastic";
            return "plastic";
        }

        private static Color ResolveXRayColor(int g, string k)
        {
            // Outer shell / midframe plastic stays whisper-clean translucent ghost outline (alpha=0.14~0.18) so internals POP!
            if (k == "plastic" || k == "carrier")
            {
                if (g == 0 || g == 2) return new Color(0.40f, 0.72f, 0.94f, 0.15f);
                if (g == 6) return new Color(0.36f, 0.64f, 0.86f, 0.22f);
                if (g == 3) return new Color(0.24f, 0.36f, 0.50f, 0.42f);
                return new Color(0.20f, 0.34f, 0.48f, 0.52f);
            }
            return k switch
            {
                "mask"      => new Color(0.04f, 0.70f, 0.44f, 0.92f), // Vivid industrial emerald PCB soldermask!
                "trace"     => new Color(0.16f, 0.94f, 0.62f, 0.94f), // Crisp luminous copper PCB traces!
                "amber"     => new Color(1.00f, 0.56f, 0.10f, 0.96f), // High-purity Kapton amber flex ribbons!
                "copper"    => new Color(0.98f, 0.52f, 0.16f, 0.95f), // Anodized copper flex / coils!
                "blueflex"  => new Color(0.14f, 0.78f, 1.00f, 0.95f), // Authentic cyan-blue 6HLa stick FPC!
                "gold"      => new Color(1.00f, 0.84f, 0.24f, 0.96f), // 24K gold ZIF pads & contacts!
                "tin"       => new Color(0.82f, 0.90f, 0.98f, 0.90f), // Silver solder & RF shield cans!
                "steel"     => new Color(0.76f, 0.88f, 0.98f, 0.88f), // Brushed titanium / stainless steel!
                "chip"      => new Color(0.10f, 0.15f, 0.24f, 0.94f), // Deep obsidian BGA SoC / IC packages!
                "carbon"    => new Color(0.14f, 0.18f, 0.26f, 0.86f), // Carbon contact pads
                "pouch"     => new Color(0.14f, 0.30f, 0.54f, 0.90f), // Aerospace cobalt-slate 525mAh battery cell!
                "redwire"   => new Color(1.00f, 0.22f, 0.18f, 0.98f), // Signal crimson +V battery wire!
                "irglass"   => new Color(0.88f, 0.14f, 0.34f, 0.92f), // Ruby-crimson IR motion camera lens!
                "lightpipe" => new Color(0.32f, 1.00f, 0.82f, 0.95f), // Player LED lightpipe!
                "enamel"    => new Color(0.86f, 0.44f, 0.18f, 0.90f), // Copper enamel HD Rumble coil!
                "silicone"  => new Color(0.54f, 0.68f, 0.82f, 0.42f), // Translucent silicone membrane
                "paper"     => new Color(0.88f, 0.86f, 0.78f, 0.62f), // Ceramic ivory ZIF / spacer
                _           => new Color(0.24f, 0.46f, 0.64f, 0.68f),
            };
        }

        private static Color ResolveXRayEmission(int g, string k)
        {
            if (k == "plastic" || k == "carrier") return new Color(0.03f, 0.12f, 0.20f);
            return k switch
            {
                "mask"      => new Color(0.03f, 0.34f, 0.20f),
                "trace"     => new Color(0.08f, 0.54f, 0.34f),
                "amber"     => new Color(0.56f, 0.24f, 0.02f),
                "copper"    => new Color(0.48f, 0.20f, 0.04f),
                "blueflex"  => new Color(0.06f, 0.44f, 0.64f),
                "gold"      => new Color(0.46f, 0.34f, 0.04f),
                "redwire"   => new Color(0.60f, 0.08f, 0.06f),
                "irglass"   => new Color(0.48f, 0.06f, 0.18f),
                "lightpipe" => new Color(0.16f, 0.64f, 0.50f),
                "pouch"     => new Color(0.05f, 0.16f, 0.34f),
                "steel"     => g == 5 ? new Color(0.08f, 0.34f, 0.48f) : new Color(0.06f, 0.16f, 0.24f),
                "tin"       => new Color(0.08f, 0.20f, 0.30f),
                "chip"      => new Color(0.04f, 0.12f, 0.20f),
                _           => new Color(0.04f, 0.16f, 0.24f),
            };
        }

        private static Color ResolveSolidColor(int g, string k)
        {
            // Vivid opaque industrial CAD PBR palette for the 7-layer exploded assembly!
            return k switch
            {
                "mask"      => new Color(0.07f, 0.48f, 0.30f, 1f), // Authentic emerald PCB green
                "trace"     => new Color(0.16f, 0.72f, 0.46f, 1f), // Lighter PCB trace green
                "amber"     => new Color(0.94f, 0.52f, 0.12f, 1f), // Warm Kapton amber flex
                "copper"    => new Color(0.88f, 0.46f, 0.18f, 1f), // Pure copper
                "blueflex"  => new Color(0.16f, 0.62f, 0.90f, 1f), // Blue Joy-Con stick FPC
                "gold"      => new Color(0.96f, 0.78f, 0.26f, 1f), // 24K gold contacts
                "tin"       => new Color(0.78f, 0.83f, 0.88f, 1f), // Satin tin / RF shield
                "steel"     => new Color(0.72f, 0.79f, 0.86f, 1f), // Brushed stainless steel
                "chip"      => new Color(0.13f, 0.15f, 0.19f, 1f), // Matte obsidian BGA IC
                "carbon"    => new Color(0.18f, 0.20f, 0.24f, 1f), // Carbon contacts
                "pouch"     => new Color(0.18f, 0.27f, 0.40f, 1f), // Aerospace slate battery pouch
                "redwire"   => new Color(0.92f, 0.20f, 0.18f, 1f), // Signal red wire
                "irglass"   => new Color(0.68f, 0.12f, 0.26f, 1f), // Dark ruby IR lens
                "lightpipe" => new Color(0.62f, 0.94f, 0.88f, 1f), // Frosted acrylic lightpipe
                "enamel"    => new Color(0.78f, 0.38f, 0.16f, 1f), // Enameled copper wire
                "silicone"  => new Color(0.62f, 0.68f, 0.74f, 1f), // Grey conductive rubber
                "paper"     => new Color(0.88f, 0.86f, 0.80f, 1f), // Ivory ZIF / insulator
                "carrier"   => new Color(0.24f, 0.30f, 0.38f, 1f), // Graphite midframe carrier
                "plastic"   => g == 0 ? new Color(0.84f, 0.87f, 0.91f, 1f) : new Color(0.24f, 0.29f, 0.36f, 1f),
                _           => new Color(0.28f, 0.34f, 0.42f, 1f),
            };
        }

        private static GameObject CreateMeshNode(Transform parent, string name, Mesh mesh, Material mat, Vector3 pos, Quaternion rot, Vector3 scl)
        {
            GameObject go = new GameObject(name);
            go.transform.SetParent(parent, false);
            go.transform.localPosition = pos;
            go.transform.localRotation = rot;
            go.transform.localScale = scl;
            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            var mr = go.AddComponent<MeshRenderer>();
            mr.sharedMaterial = mat;
            mr.shadowCastingMode = ShadowCastingMode.Off;
            return go;
        }

        private static Material CreateSpatialXRayUrpMat(string name, Color baseCol, Color emCol, int queue, float met = 0.25f, float smooth = 0.58f)
        {
            string p = $"{MatDir}/{name}.mat";
            Shader sh = Shader.Find("Universal Render Pipeline/Lit");
            Material m = AssetDatabase.LoadAssetAtPath<Material>(p) ?? new Material(sh);
            if (!AssetDatabase.Contains(m)) AssetDatabase.CreateAsset(m, p); else m.shader = sh;
            m.SetColor("_BaseColor", baseCol);
            m.SetColor("_EmissionColor", emCol);
            m.EnableKeyword("_EMISSION");
            m.SetFloat("_Metallic", met);
            m.SetFloat("_Smoothness", smooth);
            m.SetFloat("_Surface", 1f);
            m.SetInt("_SrcBlend", (int)BlendMode.SrcAlpha);
            m.SetInt("_DstBlend", (int)BlendMode.OneMinusSrcAlpha);
            m.SetInt("_ZWrite", 0);
            m.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
            m.SetOverrideTag("RenderType", "Transparent");
            m.renderQueue = queue;
            EditorUtility.SetDirty(m);
            return m;
        }

        private static Material CreateUrpLitMat(string name, Color col, float met, float smooth)
        {
            string p = $"{MatDir}/{name}.mat";
            Shader sh = Shader.Find("Universal Render Pipeline/Lit");
            Material m = AssetDatabase.LoadAssetAtPath<Material>(p) ?? new Material(sh);
            if (!AssetDatabase.Contains(m)) AssetDatabase.CreateAsset(m, p); else m.shader = sh;
            m.SetColor("_BaseColor", col);
            m.SetFloat("_Metallic", met);
            m.SetFloat("_Smoothness", smooth);
            EditorUtility.SetDirty(m);
            return m;
        }

        private static Material CreateUrpUnlitTransparent(string name, Color col, int queue)
        {
            string p = $"{MatDir}/{name}.mat";
            Shader sh = Shader.Find("Universal Render Pipeline/Unlit");
            Material m = AssetDatabase.LoadAssetAtPath<Material>(p) ?? new Material(sh);
            if (!AssetDatabase.Contains(m)) AssetDatabase.CreateAsset(m, p); else m.shader = sh;
            m.SetColor("_BaseColor", col);
            m.SetFloat("_Surface", 1f);
            m.SetInt("_SrcBlend", (int)BlendMode.SrcAlpha);
            m.SetInt("_DstBlend", (int)BlendMode.OneMinusSrcAlpha);
            m.SetInt("_ZWrite", 0);
            m.renderQueue = queue;
            m.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
            EditorUtility.SetDirty(m);
            return m;
        }

        private static void MakeBar(Transform parent, string name, Vector3 pos, Vector3 scl, Material mat)
        {
            GameObject g = GameObject.CreatePrimitive(PrimitiveType.Cube);
            g.name = name;
            UnityEngine.Object.DestroyImmediate(g.GetComponent<Collider>());
            g.transform.SetParent(parent, false);
            g.transform.localPosition = pos;
            g.transform.localScale = scl;
            var mr = g.GetComponent<MeshRenderer>();
            mr.sharedMaterial = mat;
            mr.shadowCastingMode = ShadowCastingMode.Off;
        }

        private static Canvas CreateWorldCanvas(string name, Transform parent, float w, float h, float scale)
        {
            GameObject go = new GameObject(name);
            go.layer = LayerMask.NameToLayer("UI");
            go.transform.SetParent(parent, false);
            go.transform.localScale = Vector3.one * scale;
            var c = go.AddComponent<Canvas>();
            c.renderMode = RenderMode.WorldSpace;
            go.AddComponent<CanvasScaler>();
            go.AddComponent<GraphicRaycaster>();
            go.GetComponent<RectTransform>().sizeDelta = new Vector2(w, h);
            return c;
        }

        private static void MakeVisionGlassPanel(
            Transform parent, Vector2 size, Color frontTint, Color rimCol,
            Sprite shadowSpr, Sprite frontSpr, Sprite rimSpr, float ppuMult, out Image rimOut)
        {
            // Wide soft ambient drop shadow cleanly aligned behind the glass (ZERO misaligned double-plate offset!)
            float shadowPad = Mathf.Min(size.x, size.y) >= 120f ? 58f : 44f;
            float shadowPpu = Mathf.Clamp(66f / (Mathf.Min(size.x, size.y) * 0.5f + shadowPad * 0.5f), 0.9f, 1.8f);
            MakeSpriteRect("Shadow", parent, new Vector2(0f, -8f), size + new Vector2(shadowPad, shadowPad), Color.white, shadowSpr, true, 6f, shadowPpu);
            // Primary optical smoked frosted glass surface
            MakeSpriteRect("Glass", parent, Vector2.zero, size, frontTint, frontSpr, true, 0f, ppuMult);
            // Razor-crisp 1.5px grazing specular pearl rim
            rimOut = MakeSpriteRect("Rim", parent, Vector2.zero, size, rimCol, rimSpr, true, -0.6f, ppuMult);
        }

        private static void MakeDivider(Transform parent, Vector2 pos, float width, Color col, Sprite solidWhite)
        {
            // 3.0 Retina units = solid 1.1px continuous hairline on angled 3D panels (ZERO subpixel dashing!)
            MakeSpriteRect("Divider", parent, pos, new Vector2(width, 3.0f), col, solidWhite, false, -3f);
        }

        private static Image MakeSpriteRect(string name, Transform parent, Vector2 pos, Vector2 size, Color col, Sprite sprite, bool sliced, float localZ = 0f, float ppuMult = 1f)
        {
            GameObject go = new GameObject(name);
            go.layer = LayerMask.NameToLayer("UI");
            go.transform.SetParent(parent, false);
            var rt = go.AddComponent<RectTransform>();
            rt.anchoredPosition = pos;
            rt.sizeDelta = size;
            rt.localPosition = new Vector3(pos.x, pos.y, localZ);
            var img = go.AddComponent<Image>();
            img.sprite = sprite;
            img.type = (sliced && sprite != null) ? Image.Type.Sliced : Image.Type.Simple;
            img.pixelsPerUnitMultiplier = Mathf.Max(0.1f, ppuMult);
            img.color = col;
            img.raycastTarget = false;
            return img;
        }

        private static Image MakeGlassButton(string name, Transform parent, Vector2 pos, Vector2 size, Color col, Sprite bodySprite, out Image rimOut, Sprite rimSprite, float ppuMult = 1f)
        {
            // Flush-crisp optical glass elevation (-1.6 Retina units = -0.6mm): zero Z-fighting AND zero off-axis vertical parallax shift!
            Image bg = MakeSpriteRect(name, parent, pos, size, col, bodySprite, true, -1.6f, ppuMult);
            bg.raycastTarget = true;
            var btn = bg.gameObject.AddComponent<Button>();
            btn.transition = Selectable.Transition.None;
            var colBox = bg.gameObject.AddComponent<BoxCollider>();
            colBox.size = new Vector3(size.x, size.y, 24f);
            rimOut = MakeSpriteRect("Rim", bg.transform, Vector2.zero, size, new Color(1f, 1f, 1f, 0.14f), rimSprite, true, -0.3f, ppuMult);
            return bg;
        }

        private static RawImage MakeRawImg(string name, Transform parent, Vector2 pos, Vector2 size, Texture2D placeholder = null, float localZ = 0f)
        {
            GameObject go = new GameObject(name);
            go.layer = LayerMask.NameToLayer("UI");
            go.transform.SetParent(parent, false);
            var rt = go.AddComponent<RectTransform>();
            rt.anchoredPosition = pos;
            rt.sizeDelta = size;
            rt.localPosition = new Vector3(pos.x, pos.y, localZ);
            var ri = go.AddComponent<RawImage>();
            if (placeholder != null) ri.texture = placeholder;
            ri.color = Color.white;
            ri.raycastTarget = false;
            return ri;
        }

        private static TextMeshProUGUI MakeTxt(string name, Transform parent, Vector2 pos, Vector2 size, string content, float fSize, Color col, TextAlignmentOptions align, TMP_FontAsset font, bool bold, float localZ = 0f)
        {
            GameObject go = new GameObject(name);
            go.layer = LayerMask.NameToLayer("UI");
            go.transform.SetParent(parent, false);
            var rt = go.AddComponent<RectTransform>();
            rt.anchoredPosition = pos;
            rt.sizeDelta = size;
            rt.localPosition = new Vector3(pos.x, pos.y, localZ);
            var t = go.AddComponent<TextMeshProUGUI>();
            if (font != null) t.font = font;
            t.text = content;
            t.fontSize = fSize;
            t.fontStyle = bold ? FontStyles.Bold : FontStyles.Normal;
            t.color = col;
            t.alignment = align;
            t.textWrappingMode = TextWrappingModes.NoWrap;
            t.overflowMode = TextOverflowModes.Overflow;
            t.raycastTarget = false;
            t.ForceMeshUpdate(true, true);
            return t;
        }
    }
}
