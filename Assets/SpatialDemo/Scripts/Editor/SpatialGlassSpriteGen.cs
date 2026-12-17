using System.IO;
using UnityEditor;
using UnityEngine;

namespace SpatialDemo.Editor
{
    /// <summary>
    /// V4 Apple VisionOS x PICO OS 6 Precision Retina Glass Sprite Generator:
    ///   - Every sprite's 9-slice border radius is strictly matched to its exact 2x-DPI UI element height
    ///     (ZERO 9-slice aspect squashing / ZERO pointy football distortion!)
    ///   - Restraint-first optical smoked glass: subtle top sky-light gradient, ultra-fine micro-grain,
    ///     razor-crisp 1.5px grazing specular rim, soft wide ambient shadow, and pearl circular knobs.
    ///   - 100% PICO Spatial Engine native (uncompressed RGBA32 UGUI sprites, ZERO custom UI shaders!).
    /// </summary>
    public static class SpatialGlassSpriteGen
    {
        public const string UiDir = "Assets/SpatialDemo/UI";

        public struct GlassSpriteSet
        {
            // Large Cards (H >= 120, R=36 -> border=40, 2*40=80 <= 120: ZERO stretch!)
            public Sprite cardBody;
            public Sprite cardRim;
            public Sprite cardShadow;

            // Dock & Top Island Capsules (exact semicircle R=54 for H=108..116, border=58; scaled via PPU multiplier for exact H!)
            public Sprite dockPillBody;
            public Sprite dockPillRim;

            // Medium Rounded Chips & Frames (H >= 64, R=24 -> border=28, 2*28=56 <= 64: ZERO stretch!)
            public Sprite chipBody;
            public Sprite chipRim;

            // Small Full-Capsule Pills (H = 48..56, R=24 -> border=26, 2*26=52: TRUE circular ends!)
            public Sprite pillSmBody;
            public Sprite pillSmRim;

            // Thin Capsule Bars (GrabHandle & Slider Track/Fill, H = 12..18, R=7 -> border=8, 2*8=16: ZERO stretch!)
            public Sprite barBody;

            // Crisp Anti-Aliased Pearl Circle (status dots & slider thumb)
            public Sprite knobCircle;

            // Solid 1px Divider / Fill Helper
            public Sprite solidWhite;

            // Valid readable RGBA32 placeholder Texture2D for RawImage slots
            public Texture2D rawPlaceholder;
        }

        public static GlassSpriteSet EnsureAllSprites()
        {
            Directory.CreateDirectory(Path.GetFullPath(UiDir));

            var set = new GlassSpriteSet
            {
                cardBody       = BakeGlassFill  ("V4_CardBody.png",      128, 128, 36f, new Vector4(40, 40, 40, 40), topSheen: 0.14f, diagSheen: 0.06f, grainAmp: 0.014f, bottomDarken: 0.06f),
                cardRim        = BakeHairlineRim("V4_CardRim.png",       128, 128, 36f, 2.0f, new Vector4(40, 40, 40, 40), topBoost: 1.45f),
                cardShadow     = BakeSoftShadow ("V4_CardShadow.png",    160, 160, 36f, 28f,  new Vector4(66, 66, 66, 66)),

                dockPillBody   = BakeGlassFill  ("V4_DockPillBody.png",  128, 128, 56f, new Vector4(58, 58, 58, 58), topSheen: 0.14f, diagSheen: 0.04f, grainAmp: 0.010f, bottomDarken: 0.05f),
                dockPillRim    = BakeHairlineRim("V4_DockPillRim.png",   128, 128, 56f, 2.0f, new Vector4(58, 58, 58, 58), topBoost: 1.50f),

                chipBody       = BakeGlassFill  ("V4_ChipBody.png",       96,  96, 24f, new Vector4(28, 28, 28, 28), topSheen: 0.12f, diagSheen: 0.03f, grainAmp: 0.008f, bottomDarken: 0.04f),
                chipRim        = BakeHairlineRim("V4_ChipRim.png",        96,  96, 24f, 1.8f, new Vector4(28, 28, 28, 28), topBoost: 1.35f),

                pillSmBody     = BakeGlassFill  ("V4_PillSmBody.png",     64,  64, 24f, new Vector4(26, 26, 26, 26), topSheen: 0.12f, diagSheen: 0.03f, grainAmp: 0.006f, bottomDarken: 0.04f),
                pillSmRim      = BakeHairlineRim("V4_PillSmRim.png",      64,  64, 24f, 1.6f, new Vector4(26, 26, 26, 26), topBoost: 1.35f),

                barBody        = BakeGlassFill  ("V4_BarBody.png",        32,  32,  7f, new Vector4( 9,  9,  9,  9), topSheen: 0.10f, diagSheen: 0.00f, grainAmp: 0.000f, bottomDarken: 0.03f),
                knobCircle     = BakePearlCircle("V4_KnobCircle.png",     96),
                solidWhite     = BakeSolidWhite ("V4_SolidWhite.png"),
                rawPlaceholder = BakeRawPlaceholder("RawPreviewPlaceholder.png"),
            };
            AssetDatabase.Refresh();
            return set;
        }

        private static float SdfRoundedBox(Vector2 p, Vector2 halfSize, float radius)
        {
            Vector2 q = new Vector2(Mathf.Abs(p.x), Mathf.Abs(p.y)) - (halfSize - new Vector2(radius, radius));
            Vector2 qMax = new Vector2(Mathf.Max(q.x, 0f), Mathf.Max(q.y, 0f));
            return qMax.magnitude + Mathf.Min(Mathf.Max(q.x, q.y), 0f) - radius;
        }

        private static float SubtleGrain(int x, int y)
        {
            uint h = (uint)(x * 374761393 + y * 668265263);
            h = (h ^ (h >> 13)) * 1274126177u;
            h ^= h >> 16;
            return (h & 0xFFFFu) / 65535f - 0.5f;
        }

        private static Sprite BakeGlassFill(
            string fileName, int w, int h, float rad, Vector4 border,
            float topSheen, float diagSheen, float grainAmp, float bottomDarken)
        {
            var tex = new Texture2D(w, h, TextureFormat.RGBA32, false);
            var cols = new Color[w * h];
            Vector2 center = new Vector2((w - 1) * 0.5f, (h - 1) * 0.5f);
            Vector2 half = new Vector2(w * 0.5f - 1.5f, h * 0.5f - 1.5f);

            for (int y = 0; y < h; y++)
            {
                float ny = y / (float)(h - 1);
                for (int x = 0; x < w; x++)
                {
                    float nx = x / (float)(w - 1);
                    float d = SdfRoundedBox(new Vector2(x, y) - center, half, rad);
                    float alpha = Mathf.Clamp01(0.5f - d);

                    // Clean VisionOS optical luminance: gentle top sky catch + subtle diagonal sheen + crisp 2px inner upper bevel
                    float vGrad = Mathf.Pow(ny, 2.2f) * topSheen - Mathf.Pow(1f - ny, 1.8f) * bottomDarken;
                    float diag = Mathf.Exp(-Mathf.Pow((nx * 0.55f + (1f - ny) * 0.90f) - 0.30f, 2f) * 12f) * diagSheen;
                    float innerTop = (d < -0.5f && d > -3.2f && ny > 0.72f)
                        ? 0.14f * Mathf.InverseLerp(0.72f, 1f, ny)
                        : 0f;
                    float grain = (d < -2.0f && grainAmp > 0f) ? SubtleGrain(x, y) * grainAmp : 0f;

                    float lum = Mathf.Clamp01(0.92f + vGrad + diag + innerTop + grain);
                    cols[y * w + x] = new Color(lum, lum, Mathf.Clamp01(lum * 1.015f), alpha);
                }
            }
            tex.SetPixels(cols);
            tex.Apply(false, false);
            return SaveAsNineSliceSprite(fileName, tex, border);
        }

        private static Sprite BakeHairlineRim(string fileName, int w, int h, float rad, float thickness, Vector4 border, float topBoost)
        {
            var tex = new Texture2D(w, h, TextureFormat.RGBA32, false);
            var cols = new Color[w * h];
            Vector2 center = new Vector2((w - 1) * 0.5f, (h - 1) * 0.5f);
            Vector2 half = new Vector2(w * 0.5f - 1.5f, h * 0.5f - 1.5f);

            for (int y = 0; y < h; y++)
            {
                float ny = y / (float)(h - 1);
                for (int x = 0; x < w; x++)
                {
                    float nx = x / (float)(w - 1);
                    float d = SdfRoundedBox(new Vector2(x, y) - center, half, rad);
                    float outer = Mathf.Clamp01(0.5f - d);
                    float inner = Mathf.Clamp01(0.5f - (d + thickness));
                    float rimA = Mathf.Clamp01(outer - inner);

                    // Apple VisionOS specular rim: brighter along top-left glass edge, whispers softly along sides & bottom
                    float topCatch = Mathf.Clamp01(ny * 0.85f + (1f - nx) * 0.25f);
                    float botGlint = Mathf.Pow(Mathf.Clamp01((1f - ny) * 0.55f + nx * 0.45f), 2.8f) * 0.35f;
                    float weight = Mathf.Lerp(0.32f, topBoost, topCatch) + botGlint;
                    cols[y * w + x] = new Color(1f, 1f, 1f, rimA * Mathf.Clamp01(weight));
                }
            }
            tex.SetPixels(cols);
            tex.Apply(false, false);
            return SaveAsNineSliceSprite(fileName, tex, border);
        }

        private static Sprite BakeSoftShadow(string fileName, int w, int h, float rad, float spread, Vector4 border)
        {
            var tex = new Texture2D(w, h, TextureFormat.RGBA32, false);
            var cols = new Color[w * h];
            Vector2 center = new Vector2((w - 1) * 0.5f, (h - 1) * 0.5f);
            Vector2 half = new Vector2(w * 0.5f - spread, h * 0.5f - spread);

            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    float d = SdfRoundedBox(new Vector2(x, y) - center, half, rad);
                    float t = Mathf.Clamp01(1f - Mathf.Max(0f, d) / spread);
                    float a = t * t * t * 0.46f;
                    cols[y * w + x] = new Color(0.01f, 0.02f, 0.04f, a);
                }
            }
            tex.SetPixels(cols);
            tex.Apply(false, false);
            return SaveAsNineSliceSprite(fileName, tex, border);
        }

        private static Sprite BakePearlCircle(string fileName, int size)
        {
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
            var cols = new Color[size * size];
            float c = (size - 1) * 0.5f;
            float rSolid = size * 0.34f;
            float rOuter = size * 0.48f;

            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    Vector2 dp = new Vector2(x - c, y - c);
                    float dist = dp.magnitude;
                    float core = Mathf.Clamp01(1f - (dist - rSolid) * 0.90f);
                    float halo = Mathf.Pow(Mathf.Clamp01(1f - dist / rOuter), 2.4f) * 0.36f;
                    float a = Mathf.Clamp01(Mathf.Max(core, halo));
                    float lum = Mathf.Clamp01(0.96f - (dist / rOuter) * 0.06f);
                    cols[y * size + x] = new Color(lum, lum, 1f, a);
                }
            }
            tex.SetPixels(cols);
            tex.Apply(false, false);
            return SaveAsNineSliceSprite(fileName, tex, Vector4.zero);
        }

        private static Sprite BakeSolidWhite(string fileName)
        {
            var tex = new Texture2D(8, 8, TextureFormat.RGBA32, false);
            var cols = new Color[64];
            for (int i = 0; i < cols.Length; i++) cols[i] = Color.white;
            tex.SetPixels(cols);
            tex.Apply(false, false);
            return SaveAsNineSliceSprite(fileName, tex, Vector4.zero);
        }

        private static Texture2D BakeRawPlaceholder(string fileName)
        {
            string assetPath = $"{UiDir}/{fileName}";
            string absPath = Path.GetFullPath(assetPath);
            var tex = new Texture2D(8, 8, TextureFormat.RGBA32, false);
            var cols = new Color32[64];
            for (int i = 0; i < cols.Length; i++) cols[i] = new Color32(14, 18, 26, 255);
            tex.SetPixels32(cols);
            tex.Apply(false, false);
            File.WriteAllBytes(absPath, tex.EncodeToPNG());
            Object.DestroyImmediate(tex);

            AssetDatabase.ImportAsset(assetPath, ImportAssetOptions.ForceSynchronousImport);
            var ti = AssetImporter.GetAtPath(assetPath) as TextureImporter;
            if (ti != null)
            {
                ti.textureType = TextureImporterType.Default;
                ti.isReadable = true;
                ti.mipmapEnabled = false;
                ti.textureCompression = TextureImporterCompression.Uncompressed;
                ti.SaveAndReimport();
            }
            return AssetDatabase.LoadAssetAtPath<Texture2D>(assetPath);
        }

        private static Sprite SaveAsNineSliceSprite(string fileName, Texture2D tex, Vector4 border)
        {
            string assetPath = $"{UiDir}/{fileName}";
            string absPath = Path.GetFullPath(assetPath);
            File.WriteAllBytes(absPath, tex.EncodeToPNG());
            Object.DestroyImmediate(tex);

            AssetDatabase.ImportAsset(assetPath, ImportAssetOptions.ForceSynchronousImport);
            var ti = AssetImporter.GetAtPath(assetPath) as TextureImporter;
            if (ti != null)
            {
                ti.textureType = TextureImporterType.Sprite;
                ti.spriteImportMode = SpriteImportMode.Single;
                ti.spriteBorder = border;
                ti.spritePixelsPerUnit = 100f;
                ti.mipmapEnabled = false;
                ti.alphaIsTransparency = true;
                ti.filterMode = FilterMode.Bilinear;
                ti.wrapMode = TextureWrapMode.Clamp;
                ti.textureCompression = TextureImporterCompression.Uncompressed;
                var settings = new TextureImporterSettings();
                ti.ReadTextureSettings(settings);
                settings.spriteMeshType = SpriteMeshType.FullRect;
                ti.SetTextureSettings(settings);
                ti.SaveAndReimport();
            }
            return AssetDatabase.LoadAssetAtPath<Sprite>(assetPath);
        }
    }
}
