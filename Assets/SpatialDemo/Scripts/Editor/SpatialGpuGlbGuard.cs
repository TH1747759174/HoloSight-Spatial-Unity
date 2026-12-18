using System;
using System.IO;
using SpatialDemo.Runtime;
using UnityEditor;
using UnityEditor.Android;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.SceneManagement;

namespace SpatialDemo.Editor
{
    /// <summary>
    /// Ensures headless (-nographics) Gradle exports (such as VibeLab Method B) produce the EXACT same
    /// clean SpatialAdapter scene AND GPU-blitted RGBA/SDF font/material GLBs as interactive GPU builds:
    ///   1) Before SpatialAdapterExporterSceneProcessor (order -100): strips Editor-only preview bench/camera
    ///      and keeps all SpatialAdapter collider subtrees active (prevents UpdateCollisionComponent SIGSEGV).
    ///   2) After SpatialAdapter & Gradle project generation (order +10000): when Unity ran with -nographics
    ///      (GraphicsDeviceType.Null, where Plattar.UnityGLTF Graphics.Blit writes 0xCD solid-grey pixels into
    ///      TMP CJK/ASCII SDF font atlases, particles, and scene textures!), restores the ENTIRE frozen
    ///      GPU-verified SpatialAdapterExport/ directory into StreamingAssets & unityLibrary/src/main/assets.
    /// </summary>
    public class SpatialGpuGlbGuardPreScene : IProcessSceneWithReport
    {
        public int callbackOrder => -100;

        public void OnProcessScene(Scene scene, BuildReport report)
        {
            if (report == null) return;
            var ctrl = UnityEngine.Object.FindFirstObjectByType<SpatialWeekendController>();
            if (ctrl == null) return;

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
                ctrl.calibrationOrbRoot, ctrl.topIslandRoot, ctrl.bottomDockRoot,
                    ctrl.bench?.library, ctrl.bench?.guide, ctrl.bench?.points, ctrl.bench?.shell,
                ctrl.specimenManager != null ? ctrl.specimenManager.specimensContainerRoot : null,
                ctrl.gestureController != null ? ctrl.gestureController.gestureChargeRing : null
            };
            foreach (var tf in forceActive)
            {
                if (tf == null) continue;
                foreach (var child in tf.GetComponentsInChildren<Transform>(true))
                    child.gameObject.SetActive(true);
            }
            if (ctrl.uiStageRoot != null)
            {
                ctrl.uiStageRoot.SetPositionAndRotation(new Vector3(0f, 1.30f, 1.14f), Quaternion.identity);
                ctrl.uiStageRoot.localScale = Vector3.one * 2.42f;
            }
            Debug.Log("[SpatialGpuGlbGuard] Cleaned Editor preview nodes & activated all SpatialAdapter collider roots for build.");
        }
    }

    public class SpatialGpuGlbGuardPostScene : IProcessSceneWithReport, IPostGenerateGradleAndroidProject
    {
        public int callbackOrder => 10000;

        private const string FrozenDirRelPath = "PrebuiltGpuSpatial/SpatialAdapterExport";
        private const string ExportDirName = "SpatialAdapterExport";
        private const string CjkFontRelPath = "Assets/SpatialDemo/SpatialDemo_CJK_SDF.asset.glb";
        private const string SceneGlbRelPath = "Assets/SpatialDemo/Scenes/SpatialTestDemo.unity.glb";

        public static string GetFrozenExportDir()
        {
            string projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            return Path.Combine(projectRoot, FrozenDirRelPath);
        }

        /// <summary>
        /// Called after a real GPU build (non-nographics) to freeze the ENTIRE valid SpatialAdapterExport tree
        /// (including SpatialDemo_CJK_SDF.asset.glb ~1MB, LiberationSans SDF ~363KB, particles, and 61MB scene GLB).
        /// </summary>
        public static void FreezeCurrentGpuSpatialExport()
        {
            string srcRoot = Path.Combine(Application.streamingAssetsPath, ExportDirName);
            if (!Directory.Exists(srcRoot))
                throw new InvalidOperationException($"[SpatialGpuGlbGuard] Missing GPU StreamingAssets export dir: {srcRoot}");

            string cjkSrc = Path.Combine(srcRoot, CjkFontRelPath);
            string sceneSrc = Path.Combine(srcRoot, SceneGlbRelPath);
            if (!File.Exists(cjkSrc) || new FileInfo(cjkSrc).Length < 200_000)
                throw new InvalidOperationException($"[SpatialGpuGlbGuard] Refusing to freeze corrupt/tiny CJK SDF GLB: {cjkSrc} ({(File.Exists(cjkSrc) ? new FileInfo(cjkSrc).Length : 0)} bytes)");
            if (!File.Exists(sceneSrc) || new FileInfo(sceneSrc).Length < 10_000_000)
                throw new InvalidOperationException($"[SpatialGpuGlbGuard] Refusing to freeze corrupt/tiny scene GLB: {sceneSrc}");

            string dstRoot = GetFrozenExportDir();
            if (Directory.Exists(dstRoot))
                Directory.Delete(dstRoot, true);
            Directory.CreateDirectory(dstRoot);

            int count = CopyDirectoryRecursive(srcRoot, dstRoot);
            Debug.Log($"[SpatialGpuGlbGuard] Froze FULL GPU SpatialAdapterExport ({count} files, CJK={new FileInfo(cjkSrc).Length}B, Scene={new FileInfo(sceneSrc).Length}B) -> {dstRoot}");
        }

        private static int CopyDirectoryRecursive(string srcDir, string dstDir)
        {
            int count = 0;
            foreach (string srcFile in Directory.GetFiles(srcDir, "*", SearchOption.AllDirectories))
            {
                if (srcFile.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)) continue;
                string rel = Path.GetRelativePath(srcDir, srcFile);
                string dstFile = Path.Combine(dstDir, rel);
                string parent = Path.GetDirectoryName(dstFile);
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                File.Copy(srcFile, dstFile, true);
                count++;
            }
            return count;
        }

        private static void RestoreFrozenDirectory(string dstExportDir, string stageLabel)
        {
            string frozenDir = GetFrozenExportDir();
            if (!Directory.Exists(frozenDir))
                throw new BuildFailedException($"[SpatialGpuGlbGuard] Missing frozen GPU SpatialAdapterExport at {frozenDir} during -nographics build!");

            if (Directory.Exists(dstExportDir))
            {
                // Replace every .glb (and clean stale -nographics dummy files) with exact GPU-verified tree!
                Directory.Delete(dstExportDir, true);
            }
            Directory.CreateDirectory(dstExportDir);
            int restored = CopyDirectoryRecursive(frozenDir, dstExportDir);

            string cjkDst = Path.Combine(dstExportDir, CjkFontRelPath);
            string sceneDst = Path.Combine(dstExportDir, SceneGlbRelPath);
            long cjkBytes = File.Exists(cjkDst) ? new FileInfo(cjkDst).Length : 0;
            long sceneBytes = File.Exists(sceneDst) ? new FileInfo(sceneDst).Length : 0;
            if (cjkBytes < 200_000 || sceneBytes < 10_000_000)
                throw new BuildFailedException($"[SpatialGpuGlbGuard] Post-restore verification FAILED at {stageLabel}: CJK={cjkBytes}B, Scene={sceneBytes}B");

            Debug.Log($"[SpatialGpuGlbGuard] Restored FULL GPU SpatialAdapterExport ({restored} files, CJK={cjkBytes}B, Scene={sceneBytes}B) into {stageLabel}.");
        }

        public void OnProcessScene(Scene scene, BuildReport report)
        {
            if (report == null) return;
            if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Null) return;
            RestoreFrozenDirectory(Path.Combine(Application.streamingAssetsPath, ExportDirName), "StreamingAssets");
        }

        public void OnPostGenerateGradleAndroidProject(string unityLibraryPath)
        {
            if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Null) return;
            RestoreFrozenDirectory(Path.Combine(unityLibraryPath, "src", "main", "assets", ExportDirName), "unityLibrary/src/main/assets");
        }
    }
}
