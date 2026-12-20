using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using TMPro;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.UI;
using SpatialDemo.Runtime;
using Holosight.Vision;
using Object = UnityEngine.Object;

namespace SpatialDemo.Editor
{
    public static partial class SpatialDemoBuilder
    {
        const string BenchArt = "Assets/SpatialDemo/UI/Workbench/";
        static readonly Color Aqua = new Color32(97, 235, 217, 255);
        static readonly Color Paper = new Color32(236, 244, 251, 255);
        static readonly Color Soft = new Color32(172, 194, 215, 255);
        static readonly Color Night = new Color32(16, 27, 43, 249);
        static readonly Color Tile = new Color32(45, 62, 80, 255);
        static readonly Color Gold = new Color32(255, 196, 100, 255);

        // Upgrade in place without replacing the optical calibration, CAD or inference assets.
        [MenuItem("HoloSight Spatial/6. Refresh workbench and guide")]
        public static void UpgradeWorkbench()
        {
            if (!Application.isBatchMode && !EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;
            var scene = EditorSceneManager.OpenScene(ScenePath);
            var c = Object.FindFirstObjectByType<SpatialWeekendController>();
            var f = c.topStatusLineText.font;
            var g = new SpatialGlassSpriteGen.GlassSpriteSet();
            Sprite Load(string n) => AssetDatabase.LoadAssetAtPath<Sprite>("Assets/SpatialDemo/UI/V4_" + n + ".png");
            g.cardBody = Load("CardBody"); g.cardRim = Load("CardRim"); g.cardShadow = Load("CardShadow");
            g.chipBody = Load("ChipBody"); g.chipRim = Load("ChipRim");
            g.pillSmBody = Load("PillSmBody"); g.pillSmRim = Load("PillSmRim");
            g.barBody = Load("BarBody"); g.knobCircle = Load("KnobCircle"); g.solidWhite = Load("SolidWhite");
            g.rawPlaceholder = AssetDatabase.LoadAssetAtPath<Texture2D>("Assets/SpatialDemo/UI/RawPreviewPlaceholder.png");
            if (!g.cardBody || !g.pillSmBody || !f) throw new InvalidDataException("UI assets missing");
            var chars = string.Concat(Directory.GetFiles("Assets/SpatialDemo/Scripts", "*.cs", SearchOption.AllDirectories)
                .Select(File.ReadAllText)).Where(ch => ch >= 0x4e00 && ch <= 0x9fff || "·×→←—…，。".Contains(ch)).Distinct().ToArray();
            chars = chars.Where(ch => !f.HasCharacter(ch)).ToArray();
            var so = new SerializedObject(f);
            so.FindProperty("m_SourceFontFile").objectReferenceValue = AssetDatabase.LoadAssetAtPath<Font>("Assets/SpatialDemo/UI/Dengb.ttf");
            so.ApplyModifiedPropertiesWithoutUndo();
            f.atlasPopulationMode = AtlasPopulationMode.Dynamic;
            if (chars.Length > 0 && !f.TryAddCharacters(new string(chars), out string missing)) Debug.LogWarning("[Bench] Missing: " + missing);
            f.atlasPopulationMode = AtlasPopulationMode.Static;
            EditorUtility.SetDirty(f);
            foreach (var tex in f.atlasTextures) if (tex) EditorUtility.SetDirty(tex);
            foreach (var root in new[]{c.topIslandRoot,c.bottomDockRoot,c.inspectorCardRoot,c.depthDiagHudRoot,
                c.bench?.library,c.bench?.guide,c.bench?.shell,c.bench?.points})
                if (root) Object.DestroyImmediate(root.gameObject);
            BuildWorkbench(c, f, g);
            EditorUtility.SetDirty(c);
            EditorSceneManager.SaveScene(scene);
            AssetDatabase.SaveAssets();
            Debug.Log("[Bench] Saved " + f.characterTable.Count + " glyphs");
        }

        static Sprite SaveGraphic(string name, Texture2D img)
        {
            string path = BenchArt + name + ".png";
            File.WriteAllBytes(path, img.EncodeToPNG());
            Object.DestroyImmediate(img);
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            var importer = (TextureImporter)AssetImporter.GetAtPath(path);
            importer.textureType = TextureImporterType.Sprite;
            importer.spriteImportMode = SpriteImportMode.Single;
            importer.textureCompression = TextureImporterCompression.Uncompressed;
            importer.mipmapEnabled = false;
            importer.alphaIsTransparency = true;
            importer.isReadable = true;
            importer.wrapMode = TextureWrapMode.Clamp;
            importer.SaveAndReimport();
            return AssetDatabase.LoadAssetAtPath<Sprite>(path);
        }

        static Sprite DeviceImage(Transform shell)
        {
            if (SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null)
                return AssetDatabase.LoadAssetAtPath<Sprite>(BenchArt + "JoyCon.png");
            var copy = Object.Instantiate(shell.gameObject);
            foreach (Transform child in copy.transform)
                if (child.name != "PhysicalWhiteShell") child.gameObject.SetActive(false);
            copy.transform.SetPositionAndRotation(new Vector3(12, 1, 0), Quaternion.Euler(16, -23, -22));
            foreach (var tf in copy.GetComponentsInChildren<Transform>(true)) tf.gameObject.layer = 29;
            var cam = new GameObject("Thumbnail camera").AddComponent<Camera>();
            cam.enabled = false; cam.transform.position = new Vector3(12, 1, -.3f);
            cam.orthographic = true; cam.orthographicSize = .064f;
            cam.cullingMask = 1 << 29;
            cam.nearClipPlane = .04f; cam.farClipPlane = .65f;
            cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = Color.clear;
            cam.allowHDR = false; cam.allowMSAA = true;
            var target = new RenderTexture(768, 768, 24, RenderTextureFormat.ARGB32) { antiAliasing = 4 };
            var tex = new Texture2D(768, 768, TextureFormat.RGBA32, false);
            var old = RenderTexture.active;
            try
            {
                cam.targetTexture = target;
                cam.Render();
                RenderTexture.active = target;
                tex.ReadPixels(new Rect(0, 0, 768, 768), 0, 0);
                tex.Apply();
            }
            finally
            {
                cam.targetTexture = null; RenderTexture.active = old; target.Release();
                Object.DestroyImmediate(target); Object.DestroyImmediate(cam.gameObject); Object.DestroyImmediate(copy);
            }
            return SaveGraphic("JoyCon", tex);
        }

        // Baked vector strokes remain ordinary URP/SpatialAdapter sprites at runtime.
        static Sprite Symbol(string name, params float[] lines)
        {
            var tex = new Texture2D(96, 96, TextureFormat.RGBA32, false);
            for (int y = 0; y < 96; y++) for (int x = 0; x < 96; x++)
            {
                Vector2 p = new Vector2((x + .5f) / 4, (95.5f - y) / 4);
                float dist = 999;
                for (int i = 0; i < lines.Length; i += 4)
                {
                    var a = new Vector2(lines[i], lines[i + 1]);
                    var b = new Vector2(lines[i + 2], lines[i + 3]) - a;
                    dist = Mathf.Min(dist, (p - a - b * Mathf.Clamp01(Vector2.Dot(b, p - a) / Mathf.Max(.001f, b.sqrMagnitude))).magnitude);
                }
                tex.SetPixel(x, y, new Color(1, 1, 1, Mathf.Clamp01((1.04f - dist) * 4)));
            }
            tex.Apply();
            return SaveGraphic(name, tex);
        }

        static Sprite Instrument()
        {
            const int size = 768;
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
            for (int y = 0; y < size; y++) for (int x = 0; x < size; x++)
            {
                float u = x - 383.5f, v = y - 383.5f;
                float r = Mathf.Sqrt(u * u + v * v);
                float a = Mathf.Atan2(v, u);
                float major = Mathf.Abs(Mathf.Cos(2 * a));
                float tick = Mathf.Repeat(a * 72 / Mathf.PI + .5f, 1f);
                float alpha = Mathf.Pow(Mathf.Clamp01(1 - r / 384), 2) * .57f;
                if (Mathf.Abs(r - 295) < 1.2f || Mathf.Abs(r - 229) < 1) alpha = .16f;
                if (r > 303 && r < (major > .998 ? 326 : 313) && Mathf.Abs(tick - .5f) < .09f) alpha = major > .998f ? .94f : .46f;
                if (Mathf.Abs(r - 294) < 3 && major > .979f) alpha = .8f;
                if (r < 350 && (Mathf.Abs(u) < 1 || Mathf.Abs(v) < 1)) alpha = .18f;
                tex.SetPixel(x, y, new Color(.28f, .91f, .89f, alpha));
            }
            tex.Apply();
            return SaveGraphic("Dial", tex);
        }

        sealed class PanelKit
        {
            public SpatialGlassSpriteGen.GlassSpriteSet g;
            public TMP_FontAsset font;
            public Transform Panel(string name, Transform parent, int w, int h, out Transform root, float scale = .00030f)
            {
                root = new GameObject(name).transform;
                root.SetParent(parent, false);
                var t = CreateWorldCanvas(name + "Canvas", root, w, h, scale).transform;
                MakeVisionGlassPanel(t, new Vector2(w, h), Night, new Color(.7f, .86f, 1f, .38f),
                    g.cardShadow, g.cardBody, g.cardRim, 1, out _);
                return t;
            }
            public Image Rect(Transform t, string id, float x, float y, float w, float h, Color color, Sprite spr = null)
                => MakeSpriteRect(id, t, new Vector2(x, y), new Vector2(w, h), color, spr ? spr : g.chipBody, !spr, -2);
            public void Line(Transform t, float x, float y, float w, float h = 2) =>
                Rect(t, "Rule", x, y, w, h, new Color(.75f, .86f, .99f, .18f), g.solidWhite);
            public TextMeshProUGUI Text(Transform t, string label, float x, float y, float w, float size, Color col, bool left = false)
            {
                var txt = MakeTxt("Label", t, new Vector2(x, y), new Vector2(w, size * 1.55f), label, size, col,
                    left ? TextAlignmentOptions.MidlineLeft : TextAlignmentOptions.Center, font, false, -4f);
                txt.overflowMode = TextOverflowModes.Ellipsis;
                return txt;
            }
            public Image Btn(Transform t, string name, string label, float x, float y, float w, float h, Color color, Color ink, float size = 23)
            {
                var img = MakeGlassButton(name, t, new Vector2(x, y), new Vector2(w, h), color, g.pillSmBody, out Image rim, g.pillSmRim, 52 / h);
                rim.color = new Color(.8f, .95f, 1, .14f);
                var btn = img.GetComponent<Button>();
                btn.targetGraphic = img; btn.transition = Selectable.Transition.ColorTint;
                var colors = btn.colors; colors.colorMultiplier = 1; colors.highlightedColor = new Color(.87f, .99f, 1);
                colors.pressedColor = new Color(.63f, .75f, .83f);
                colors.disabledColor = new Color(.7f, .75f, .8f, .48f);
                btn.colors = colors;
                if (label.Length > 0) Text(img.transform, label, 0, 0, w - 12, size, ink);
                return img;
            }
            public void Grip(Transform t, float y, out Collider collider)
            {
                var img = Rect(t, "Handle", 0, y, 94, 7, new Color(.78f, .9f, 1, .49f), g.barBody);
                var box = img.gameObject.AddComponent<BoxCollider>();
                box.size = new Vector3(168, 38, 10); collider = box;
            }
        }

        static void BuildWorkbench(SpatialWeekendController c, TMP_FontAsset font, SpatialGlassSpriteGen.GlassSpriteSet g)
        {
            Directory.CreateDirectory(BenchArt);
            var u = new SpatialWeekendController.BenchUi();
            c.bench = u;
            var k = new PanelKit { font = font, g = g };
            Transform stage = c.uiStageRoot;
            var logo = Symbol("Prism", 12, 2, 21, 7, 21, 7, 21, 17, 21, 17, 12, 22, 12, 22, 3, 17, 3, 17, 3, 7, 3, 7, 12, 2, 3, 7, 12, 12, 12, 12, 21, 7, 12, 12, 12, 22, 7, 5, 16, 10);
            var icons = new[]{
                Symbol("Scan",3,9,3,4,3,4,8,4,16,4,21,4,21,4,21,9,3,15,3,20,3,20,8,20,16,20,21,20,21,20,21,15,2,12,22,12,8,9,16,9,8,15,16,15),
                Symbol("Cable",4,3,4,13,4,13,9,18,9,18,20,18,9,3,9,11,9,11,12,14,12,14,20,14,2,4,11,4,20,12,20,20),
                Symbol("Layers",2,8,12,3,12,3,22,8,22,8,12,13,12,13,2,8,2,13,12,18,12,18,22,13,2,17,12,22,12,22,22,17),
                Symbol("Parts",3,3,9,3,9,3,9,9,9,9,3,9,3,9,3,3,15,3,21,3,21,3,21,9,21,9,15,9,15,9,15,3,3,15,9,15,9,15,9,21,9,21,3,21,3,21,3,15,15,18,21,18,18,15,18,21),
                Symbol("Signal",2,13,6,13,6,13,9,5,9,5,14,20,14,20,17,10,17,10,19,13,19,13,22,13)};
            var close = Symbol("Close", 6, 6, 18, 18, 18, 6, 6, 18);
            var hero = DeviceImage(c.editorSimulatedPhysicalProp);
            var dial = Instrument();
            var lib = k.Panel("DeviceLibrary", stage, 1180, 666, out u.library);
            k.Rect(lib, "Prism", -519, 263, 49, 49, Aqua, logo);
            k.Text(lib, "HoloSight", -399, 265, 156, 32, Paper);
            k.Line(lib, -292, 264, 2, 32);
            k.Text(lib, "识别资产库", -165, 264, 190, 29, Soft, true);
            u.quit = k.Btn(lib, "Quit", "", 516, 264, 64, 64, Tile, Paper);
            k.Rect(u.quit.transform, "Close", 0, 0, 32, 32, Paper, close);
            k.Line(lib, 0, 205, 1084);
            u.deviceCard = k.Rect(lib, "PreviewWell", -296, -52, 500, 458, new Color32(21, 43, 60, 255));
            var select = u.deviceCard.gameObject.AddComponent<Button>();
            select.targetGraphic = u.deviceCard;
            u.deviceCard.raycastTarget = true;
            u.deviceCard.gameObject.AddComponent<BoxCollider>().size = new Vector3(500, 458, 18);
            u.selectedRim = MakeSpriteRect("Selected", u.deviceCard.transform, Vector2.zero, new Vector2(500, 458), Aqua, g.chipRim, true, -1f);
            u.selectLabel = k.Text(lib, "点击选择", -443, -244, 150, 22, Aqua, true);
            k.Rect(lib, "Instrument", -296, -48, 460, 460, Color.white, dial);
            k.Rect(lib, "DeviceThumbnail", -296, -45, 413, 413, Color.white, hero);
            k.Text(lib, "01   /   01", -463, 140, 118, 19, Aqua, true);
            k.Text(lib, "HAC-016", -130, -246, 124, 19, Soft);
            k.Text(lib, "Nintendo Switch", 270, 145, 504, 26, Aqua, true);
            k.Text(lib, "Joy-Con 右手柄", 270, 75, 504, 52, Paper, true);
            k.Text(lib, "白色款    ·    77 个零件    ·    7 层结构", 270, 12, 504, 24, Soft, true);
            k.Text(lib, "选择工作模式", 270, -67, 504, 23, Paper, true);
            u.inspectChoice = k.Btn(lib, "ChooseXray", "透视结构", 140, -127, 244, 68, Aqua, Night, 26);
            u.assistChoice = k.Btn(lib, "ChooseGuide", "拆解指南", 402, -127, 244, 68, Tile, Paper, 26);
            u.start = k.Btn(lib, "StartPhysical", "开始识别   →", 163, -238, 290, 78, Paper, Night, 28);
            u.primaryLabel = u.start.GetComponentInChildren<TextMeshProUGUI>();
            u.preview = k.Btn(lib, "Practice", "模型演练", 429, -238, 192, 78, Tile, Paper, 24);

            var bar = k.Panel("ControlBar", stage, 1256, 100, out c.topIslandRoot);
            c.topIslandRim = bar.Find("Rim").GetComponent<Image>();
            u.home = k.Btn(bar, "Home", "资产库", -525, 0, 164, 66, Tile, Paper, 22);
            k.Rect(bar, "Identity", -392, 0, 38, 38, Aqua, logo);
            k.Text(bar, "NS 右手柄", -290, 12, 139, 25, Paper, true);
            u.device = k.Text(bar, "实物识别", -290, -16, 139, 18, Soft, true);
            u.inspect = k.Btn(bar, "XRay", "透视结构", -108, 0, 183, 66, Aqua, Night, 24);
            u.assist = k.Btn(bar, "Guide", "拆解指南", 86, 0, 183, 66, Tile, Paper, 24);
            c.topStatusDot = k.Rect(bar, "LED", 213, 0, 13, 13, Aqua, g.knobCircle);
            c.topStatusLineText = k.Text(bar, "寻找手柄", 289, 0, 119, 21, Paper, true);
            c.topRebuildBtnBg = k.Btn(bar, "ScanAgain", "重新扫描", 432, 0, 145, 62, Tile, Paper, 22);
            u.scanLabel = c.topRebuildBtnBg.GetComponentInChildren<TextMeshProUGUI>();
            c.topExitBtnBg = k.Btn(bar, "Exit", "", 565, 0, 62, 62, Tile, Paper);
            k.Rect(c.topExitBtnBg.transform, "Close", 0, 0, 31, 31, Paper, close);
            c.topLockFollowBtnBg = null;

            var dock = k.Panel("ToolBar", stage, 1060, 108, out c.bottomDockRoot);
            c.dockBtnBgs = new Image[5]; c.dockBtnTitles = new TextMeshProUGUI[5];
            c.dockBtnRims = new Image[5]; c.dockBtnSubs = Array.Empty<TextMeshProUGUI>();
            u.dockIcons = new Image[5];
            string[] names = { "全身透视", "排线保护", "结构分层", "零件面板", "追踪诊断" };
            for (int i = 0; i < 5; i++)
            {
                var btn = k.Btn(dock, "Tool" + i, "", 206 * (i - 2), 0, 198, 75, i == 0 ? Aqua : Color.clear, Paper);
                c.dockBtnBgs[i] = btn;
                c.dockBtnRims[i] = btn.transform.Find("Rim").GetComponent<Image>();
                u.dockIcons[i] = k.Rect(btn.transform, "Glyph", -61, 0, 33, 33, Paper, icons[i]);
                c.dockBtnTitles[i] = k.Text(btn.transform, names[i], 20, 0, 125, 24, Paper);
            }
            InspectPanel(c, k, hero);
            DiagnosticsPanel(c, k);
            GuidePanel(c, k);
            CreateFasteners(c);
            c.LayoutWorkbench();
            // Saved scene opens on the asset picker. The exporter enables the hidden
            // subtrees during conversion and the runtime switches them using scale.
            foreach (var root in new[]{c.topIslandRoot,c.bottomDockRoot,c.inspectorCardRoot,c.depthDiagHudRoot,c.calibrationOrbRoot,
                u.guide,u.shell,u.points,c.superimposedInternalsRoot,c.sideBySideExplodedRoot,c.trackingBracketCage,
                c.headFocusReticleRing,c.scanSweepBeamBar,c.calloutRoot,c.hologramPedestalRoot})
                if (root) root.gameObject.SetActive(false);
        }

        static Transform Page(Transform parent, string id)
        {
            var go = new GameObject(id, typeof(RectTransform));
            go.transform.SetParent(parent, false);
            return go.transform;
        }
        static void InspectPanel(SpatialWeekendController c, PanelKit k, Sprite hero)
        {
            var t = k.Panel("Inspector", c.uiStageRoot, 544, 672, out c.inspectorCardRoot, .000274f);
            c.inspectorRim = t.Find("Rim").GetComponent<Image>();
            k.Grip(t, 310, out c.inspectorGrabCollider);
            c.inspectorTitleText = k.Text(t, "透视与零件", -94, 256, 282, 34, Paper, true);
            c.inspectorPinBg = k.Btn(t, "Pin", "已固定", 170, 256, 137, 58, Tile, Paper, 22);
            c.inspectorPinLabel = c.inspectorPinBg.GetComponentInChildren<TextMeshProUGUI>();
            c.inspectorTabPartsBg = k.Btn(t, "Parts", "零件", -121, 174, 231, 60, Aqua, Night);
            c.inspectorTabLibraryBg = k.Btn(t, "Device", "当前设备", 121, 174, 231, 60, Tile, Paper);
            var page = c.inspectorPartsPage = Page(t, "PartsPage");
            k.Text(page, "透视强度", -99, 92, 276, 25, Paper, true);
            c.opacityValueLabel = k.Text(page, "88%", 189, 92, 95, 25, Aqua);
            c.opacityMinusBtn = k.Btn(page, "Minus", "-", -212, 36, 56, 56, Tile, Paper, 26);
            c.opacityPlusBtn = k.Btn(page, "Plus", "+", 212, 36, 56, 56, Tile, Paper, 26);
            var track = k.Rect(page, "Track", 0, 36, 348, 12, Tile, k.g.barBody);
            var box = track.gameObject.AddComponent<BoxCollider>();
            box.size = new Vector3(352, 56, 18); c.opacitySliderTrackCollider = box;
            c.opacityFillRect = k.Rect(track.transform, "Progress", 0, 0, 348, 12, Aqua, k.g.barBody).rectTransform;
            c.opacityFillRect.pivot = new Vector2(0, .5f);
            c.opacityFillRect.anchoredPosition = new Vector2(-174, 0);
            c.opacityKnobRect = k.Rect(track.transform, "Knob", 124, 0, 31, 31, Paper, k.g.knobCircle).rectTransform;
            k.Text(page, "轻点聚焦，再点取出零件", 0, -36, 475, 22, Soft, true);
            c.focusPartBtnBgs = new Image[4]; c.focusPartBtnRims = new Image[4];
            c.focusPartBadgeBgs = new Image[4]; c.focusPartBadgeTexts = new TextMeshProUGUI[4];
            string[] parts = { "SL/SR 排线", "电池", "主板", "摇杆" };
            for (int i = 0; i < 4; i++)
            {
                var tile = k.Btn(page, "Part" + i, "", i % 2 == 0 ? -122 : 122, i < 2 ? -103 : -182, 231, 67, Tile, Paper);
                k.Text(tile.transform, parts[i], -22, 0, 142, 23, Paper, true);
                c.focusPartBtnBgs[i] = tile; c.focusPartBtnRims[i] = tile.transform.Find("Rim").GetComponent<Image>();
                c.focusPartBadgeBgs[i] = k.Rect(tile.transform, "Badge", 72, 0, 62, 40, new Color(.1f, .74f, .73f, .18f));
                c.focusPartBadgeTexts[i] = k.Text(tile.transform, "3D", 72, 0, 60, 19, Aqua);
            }
            c.rescanBtnBg = k.Btn(page, "Reset", "重新扫描", 0, -270, 475, 60, Tile, Paper);
            var library = c.inspectorLibraryPage = Page(t, "DevicePage");
            k.Rect(library, "Preview", 0, -45, 472, 334, new Color32(23, 46, 62, 255));
            k.Rect(library, "Thumb", -126, -38, 204, 204, Color.white, hero);
            k.Text(library, "NS 右手柄", 95, 28, 218, 29, Paper, true);
            k.Text(library, "HAC-016", 95, -25, 218, 22, Soft, true);
            c.libraryModelStateLabel = k.Text(library, "等待手柄", 95, -94, 218, 22, Aqua, true);
            c.libraryHologramBtnBg = k.Btn(library, "PreviewToggle", "演练回退", 0, -268, 470, 62, Tile, Paper);
            c.libraryHologramBtnLabel = c.libraryHologramBtnBg.GetComponentInChildren<TextMeshProUGUI>();
        }

        static void DiagnosticsPanel(SpatialWeekendController c, PanelKit k)
        {
            var t = k.Panel("Tracking", c.uiStageRoot, 558, 672, out c.depthDiagHudRoot, .000274f);
            c.diagRim = t.Find("Rim").GetComponent<Image>();
            k.Grip(t, 310, out c.diagGrabCollider);
            k.Text(t, "追踪诊断", -105, 256, 269, 34, Paper, true);
            c.topLockFollowBtnBg = k.Btn(t, "Calibration", "校准归零", 158, 256, 164, 58, Tile, Paper);
            c.topLockFollowBtnLabel = c.topLockFollowBtnBg.GetComponentInChildren<TextMeshProUGUI>();
            c.depthPreviewRawImage = MakeRawImg("Depth", t, new Vector2(-125, 116), new Vector2(231, 170), k.g.rawPlaceholder, -3);
            c.rgbPreviewRawImage = MakeRawImg("RGB", t, new Vector2(125, 116), new Vector2(231, 170), k.g.rawPlaceholder, -3);
            var noCamera = c.bench.noCamera = k.Rect(t, "NoCamera", 0, 116, 486, 170, new Color32(24, 39, 54, 255)).transform;
            k.Text(noCamera, "模型演练", 0, 24, 385, 28, Aqua);
            k.Text(noCamera, "切换到实物后查看传感器", 0, -24, 414, 22, Soft);
            k.Text(t, "深度", -125, 4, 200, 22, Soft);
            k.Text(t, "左眼画面", 125, 4, 200, 22, Soft);
            k.Line(t, 0, -32, 480);
            c.diagMetricsText = k.Text(t, "等待画面", 0, -87, 482, 22, Paper, true);
            c.diagMetricsText.rectTransform.sizeDelta = new Vector2(482, 80);
            c.trackingSourceBtnBgs = new Image[3]; c.trackingSourceBtnRims = new Image[3];
            var labels = new[] { "RGB + 深度", "纯 RGB", "手掌托举" };
            for (int i = 0; i < 3; i++)
            {
                var button = k.Btn(t, "Source" + i, labels[i], (i - 1) * 164, -171, 154, 60, Tile, Paper, 21);
                c.trackingSourceBtnBgs[i] = button;
                c.trackingSourceBtnRims[i] = button.transform.Find("Rim").GetComponent<Image>();
            }
            c.onnxToggleBtnBg = k.Btn(t, "Inference", "ONNX", -123, -260, 232, 62, Tile, Paper, 22);
            c.onnxToggleBtnLabel = c.onnxToggleBtnBg.GetComponentInChildren<TextMeshProUGUI>();
            c.hologramToggleBtnBg = k.Btn(t, "Hologram", "演练回退", 123, -260, 232, 62, Tile, Paper, 22);
            c.hologramToggleBtnLabel = c.hologramToggleBtnBg.GetComponentInChildren<TextMeshProUGUI>();
        }

        static void GuidePanel(SpatialWeekendController c, PanelKit k)
        {
            var u = c.bench;
            var t = k.Panel("GuidePanel", c.uiStageRoot, 500, 694, out u.guide, .00028f);
            k.Text(t, "拆解指南", -100, 288, 220, 34, Paper, true);
            u.progress = k.Text(t, "0 / 4", 155, 287, 118, 27, Gold);
            k.Text(t, "后盖  /  三翼螺丝    Y00", 0, 232, 422, 23, Soft, true);
            k.Line(t, 0, 193, 422);
            u.task = k.Text(t, "01   左上螺丝", 0, 137, 422, 36, Gold, true);
            u.hint = k.Text(t, "正对后盖，逆时针拧松", 0, 84, 422, 25, Paper, true);
            u.guideState = k.Text(t, "请将后盖朝向自己", 0, 32, 422, 22, Aqua, true);
            u.locations = new Image[4];
            for (int i = 0; i < 4; i++)
                u.locations[i] = k.Btn(t, "Screw" + i, "0" + (i + 1), i % 2 == 0 ? -110 : 110, i < 2 ? -39 : -116, 206, 65, Tile, Paper, 23);
            u.confirm = k.Btn(t, "Confirm", "标记已拆下", 0, -206, 424, 72, Gold, Night, 26);
            u.action = u.confirm.GetComponentInChildren<TextMeshProUGUI>();
            u.reset = k.Btn(t, "Restart", "重置进度", 139, -290, 143, 56, Tile, Paper, 20);
            k.Text(t, "定位仅供参考，请核对实物", -77, -290, 274, 19, Soft, true);
        }

        static Mesh RingAsset(string name, float inner, float outer, bool arrow)
        {
            string path = BenchArt + name + ".asset";
            Mesh m = AssetDatabase.LoadAssetAtPath<Mesh>(path);
            if (!m) { m = new Mesh { name = name }; AssetDatabase.CreateAsset(m, path); }
            m.Clear();
            var pts = new List<Vector3>(); var ix = new List<int>();
            void Tri(int a, int b, int d) { ix.AddRange(new[] { a, b, d, d, b, a }); }
            const int N = 64;
            for (int i = 0; i <= N; i++)
            {
                float a = (arrow ? 1.55f : 2f) * Mathf.PI * i / N;
                var ray = new Vector3(-Mathf.Cos(a), Mathf.Sin(a), 0);
                pts.Add(ray * inner); pts.Add(ray * outer);
                if (i == 0) continue;
                int p = 2 * i;
                Tri(p - 2, p - 1, p); Tri(p, p - 1, p + 1);
            }
            if (arrow)
            {
                float a = 1.55f * Mathf.PI;
                var dir = new Vector3(-Mathf.Cos(a), Mathf.Sin(a), 0);
                var tan = new Vector3(Mathf.Sin(a), Mathf.Cos(a), 0);
                int start = pts.Count;
                pts.Add(dir * (inner - .0012f)); pts.Add(dir * (outer + .0012f));
                pts.Add(dir * ((inner + outer) * .5f) + tan * .0038f);
                Tri(start, start + 1, start + 2);
            }
            m.SetVertices(pts); m.SetTriangles(ix, 0); m.RecalculateNormals(); m.RecalculateBounds();
            EditorUtility.SetDirty(m);
            return m;
        }

        static void CreateFasteners(SpatialWeekendController c)
        {
            var u = c.bench;
            Transform Node(Transform parent, string name)
            {
                var n = new GameObject(name).transform; n.SetParent(parent, false); return n;
            }
            Transform Marker(Transform parent, string name, Mesh mesh, Material mat, float lift)
            {
                Transform t = Node(parent, name); t.localPosition = new Vector3(0, 0, lift);
                t.gameObject.AddComponent<MeshFilter>().sharedMesh = mesh;
                var r = t.gameObject.AddComponent<MeshRenderer>(); r.sharedMaterial = mat;
                r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off; r.receiveShadows = false;
                return t;
            }
            var rim = RingAsset("Locator", .0023f, .00325f, false);
            var dark = RingAsset("Contrast", .00185f, .00372f, false);
            var turn = RingAsset("Loosen", .0048f, .0062f, true);
            var bold = RingAsset("LoosenEdge", .00445f, .00655f, true);
            var outline = CreateUrpUnlitTransparent("SD_ScrewInk", new Color(.01f, .045f, .08f, 1), 3100);
            var cyan = CreateUrpUnlitTransparent("SD_ScrewCyan", Aqua, 3101);
            var amber = CreateUrpUnlitTransparent("SD_ScrewGold", Gold, 3103);
            var green = CreateUrpUnlitTransparent("SD_ScrewDone", new Color(.16f, .96f, .51f, .88f), 3101);
            u.points = Node(c.transform, "RearFasteners");
            u.focus = new Transform[4]; u.anchors = new Transform[4]; u.targets = new Transform[4]; u.remaining = new Transform[4]; u.completed = new Transform[4];
            Transform prop = c.editorSimulatedPhysicalProp;
            var meshes = prop.GetComponentsInChildren<MeshFilter>(true);
            int[] order = { 3, 4, 1, 2 }; // Looking at +Z from the rear reverses the model X axis.
            for (int i = 0; i < 4; i++)
            {
                var source = meshes.Single(x => x.name == "Screw " + order[i]);
                Vector3 head = prop.InverseTransformPoint(source.transform.TransformPoint(source.sharedMesh.bounds.center));
                head.z = .00575f;
                Transform anchor = u.anchors[i] = Node(u.points, "Screw" + order[i]);
                anchor.localPosition = head;
                Debug.Log($"[Guide] {source.name} {head:F6}");
                Marker(anchor, "Edge", dark, outline, .00252f);
                u.remaining[i] = Marker(anchor, "Locator", rim, cyan, .0026f);
                u.completed[i] = Marker(anchor, "Done", rim, green, .0026f);
                var arrow = u.targets[i] = Node(anchor, "Counterclockwise");
                Marker(arrow, "ArrowEdge", bold, outline, -.0001f);
                Marker(arrow, "Arrow", turn, amber, 0f);
                // A stationary bullseye and a moving annular arrow share the screw axis.
                Transform center = Marker(anchor, "Focus", rim, amber, .00265f);
                u.focus[i] = center;
            }
            // A separate prebuilt exterior is available in the stripped Android scene.
            // Bake the FBX 100x scale directly into combined meter-scale meshes per material
            // so PICO OS 6.3 AssimpLoader never rejects unscaled 1e-5m micro-meshes with Empty bounding box.
            u.shell = Node(c.transform, "PracticeShell");
            var src = prop.Find("PhysicalWhiteShell");
            var byMat = new Dictionary<Material, List<CombineInstance>>();
            foreach (var filter in src.GetComponentsInChildren<MeshFilter>(true))
            {
                var mesh = filter.sharedMesh;
                var mr = filter.GetComponent<MeshRenderer>();
                if (!mesh || !mr) continue;
                var mats = mr.sharedMaterials;
                Matrix4x4 mat = prop.worldToLocalMatrix * filter.transform.localToWorldMatrix;
                int subCount = Mathf.Min(mesh.subMeshCount, mats.Length);
                for (int s = 0; s < subCount; s++)
                {
                    var m = mats[s];
                    if (!m) continue;
                    if (!byMat.TryGetValue(m, out var list))
                    {
                        list = new List<CombineInstance>();
                        byMat[m] = list;
                    }
                    list.Add(new CombineInstance { mesh = mesh, subMeshIndex = s, transform = mat });
                }
            }
            int groupIdx = 0;
            foreach (var kv in byMat)
            {
                string safeName = "PracticeShell_" + groupIdx++;
                string path = BenchArt + safeName + ".asset";
                Mesh combined = AssetDatabase.LoadAssetAtPath<Mesh>(path);
                if (!combined) { combined = new Mesh { name = safeName }; AssetDatabase.CreateAsset(combined, path); }
                combined.Clear();
                combined.indexFormat = UnityEngine.Rendering.IndexFormat.UInt32;
                combined.CombineMeshes(kv.Value.ToArray(), true, true, false);
                combined.RecalculateNormals();
                combined.RecalculateBounds();
                var sz = combined.bounds.size;
                if (Mathf.Max(sz.x, Mathf.Max(sz.y, sz.z)) < 0.002f) continue;
                EditorUtility.SetDirty(combined);
                var tf = Node(u.shell, safeName);
                tf.gameObject.layer = SimulatedRgbCamera.SceneLayer;
                tf.gameObject.AddComponent<MeshFilter>().sharedMesh = combined;
                var r = tf.gameObject.AddComponent<MeshRenderer>();
                r.sharedMaterial = kv.Key;
            }
        }
    }
}
