using System;
using Unity.Collections;
using UnityEngine;

namespace Holosight.Vision
{
    public readonly struct DepthFrame
    {
        public readonly int Width;
        public readonly int Height;
        public readonly float Fx;
        public readonly float Fy;
        public readonly float Cx;
        public readonly float Cy;
        public readonly Matrix4x4 DepthToRgb;
        public readonly float[] RangeMeters;

        public bool IsValid =>
            RangeMeters != null &&
            Width > 0 &&
            Height > 0 &&
            RangeMeters.Length == Width * Height;

        public DepthFrame(
            int width,
            int height,
            float fx,
            float fy,
            float cx,
            float cy,
            Matrix4x4 depthToRgb,
            float[] rangeMeters)
        {
            Width = width;
            Height = height;
            Fx = fx;
            Fy = fy;
            Cx = cx;
            Cy = cy;
            DepthToRgb = depthToRgb;
            RangeMeters = rangeMeters;
        }
    }

    public interface IDepthSensor : IDisposable
    {
        DepthFrame Capture();
    }

    // Simulated calibrated PICO ToF depth sensor mounted alongside SimulatedRgbCamera.
    // Reads only opaque SceneLayer geometry, never ground-truth transforms or tracker state.
    public sealed class SimulatedDepthCamera : IDepthSensor
    {
        public const int Width = 160;
        public const int Height = 128;
        public const float HorizontalFov = 109f;
        public const float VerticalFov = 90f;
        public const float NearClip = 0.08f;
        public const float FarClip = 2.5f;

        public static readonly Vector3 SensorOffset = new Vector3(0.012f, -0.005f, 0.008f);

        static readonly int CustomZParamsId = Shader.PropertyToID("_CustomZParams");
        static readonly int TanHalfFovId = Shader.PropertyToID("_TanHalfFov");
        static readonly int FarLimitId = Shader.PropertyToID("_FarLimit");

        public bool SimulateNoise { get; set; } = true;
        public float NoiseStdMeters { get; set; } = 0.0045f;
        public float EdgeMixProbability { get; set; } = 0.19f;
        public float FlatDropoutProbability { get; set; } = 0.023f;
        public float EdgeDropoutProbability { get; set; } = 0.14f;

        readonly Camera camera;
        readonly RenderTexture depthTarget;
        readonly RenderTexture encodedTarget;
        readonly Texture2D readback;
        readonly Material rangeMaterial;
        readonly float[] rawRanges = new float[Width * Height];
        readonly float[] ranges = new float[Width * Height];
        readonly bool[] edgeFlags = new bool[Width * Height];
        readonly float fx;
        readonly float fy;
        readonly float cx;
        readonly float cy;
        readonly float tanHalfH;
        readonly float tanHalfV;
        readonly Matrix4x4 depthToRgb;
        uint rngState = 0x5A17C3E9u;

        public SimulatedDepthCamera(Transform rgbMount)
        {
            tanHalfV = Mathf.Tan(VerticalFov * 0.5f * Mathf.Deg2Rad);
            tanHalfH = Mathf.Tan(HorizontalFov * 0.5f * Mathf.Deg2Rad);
            fy = Height * 0.5f / tanHalfV;
            fx = Width * 0.5f / tanHalfH;
            cx = (Width - 1) * 0.5f;
            cy = (Height - 1) * 0.5f;
            depthToRgb = Matrix4x4.TRS(SensorOffset, Quaternion.identity, Vector3.one);

            var node = new GameObject("Simulated Depth sensor");
            node.hideFlags = HideFlags.DontSave;
            node.transform.SetParent(rgbMount, false);
            node.transform.localPosition = SensorOffset;
            node.transform.localRotation = Quaternion.identity;

            camera = node.AddComponent<Camera>();
            camera.enabled = false;
            camera.cullingMask = 1 << SimulatedRgbCamera.SceneLayer;
            camera.clearFlags = CameraClearFlags.Depth;
            camera.nearClipPlane = NearClip;
            camera.farClipPlane = FarClip;
            camera.aspect = (float)Width / Height;
            camera.fieldOfView = VerticalFov;
            camera.projectionMatrix = Matrix4x4.Perspective(VerticalFov, tanHalfH / tanHalfV, NearClip, FarClip);
            camera.allowHDR = false;
            camera.allowMSAA = false;

            depthTarget = new RenderTexture(Width, Height, 24, RenderTextureFormat.Depth);
            depthTarget.filterMode = FilterMode.Point;
            depthTarget.Create();
            camera.targetTexture = depthTarget;

            encodedTarget = new RenderTexture(Width, Height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
            encodedTarget.filterMode = FilterMode.Point;
            encodedTarget.Create();

            readback = new Texture2D(Width, Height, TextureFormat.RGBA32, false, true);

            var shader = Resources.Load<Shader>("HolosightDepthRange");
            if (!shader) shader = Shader.Find("Hidden/Holosight/DepthRange");
            if (!shader) throw new InvalidOperationException("Missing shader Hidden/Holosight/DepthRange");
            rangeMaterial = new Material(shader) { hideFlags = HideFlags.DontSave };
        }

        public DepthFrame Capture()
        {
            var previous = RenderTexture.active;
            try
            {
                camera.Render();

                float z, w;
                if (SystemInfo.usesReversedZBuffer)
                {
                    z = (1f / NearClip) - (1f / FarClip);
                    w = 1f / FarClip;
                }
                else
                {
                    z = (1f / FarClip) - (1f / NearClip);
                    w = 1f / NearClip;
                }

                rangeMaterial.SetVector(CustomZParamsId, new Vector4(0f, 0f, z, w));
                rangeMaterial.SetVector(TanHalfFovId, new Vector2(tanHalfH, tanHalfV));
                rangeMaterial.SetFloat(FarLimitId, FarClip * 0.995f);

                Graphics.Blit(depthTarget, encodedTarget, rangeMaterial);
                RenderTexture.active = encodedTarget;
                readback.ReadPixels(new Rect(0, 0, Width, Height), 0, 0, false);
                NativeArray<Color32> pixels = readback.GetRawTextureData<Color32>();

                for (int i = 0; i < pixels.Length; i++)
                {
                    Color32 c = pixels[i];
                    int mm10 = (c.r << 8) | c.g;
                    rawRanges[i] = mm10 >= 65535 ? float.NaN : mm10 * 0.0001f;
                }
            }
            finally
            {
                RenderTexture.active = previous;
            }

            if (SimulateNoise)
            {
                ApplySensorNoise();
            }
            else
            {
                Array.Copy(rawRanges, ranges, rawRanges.Length);
            }

            return new DepthFrame(Width, Height, fx, fy, cx, cy, depthToRgb, ranges);
        }

        void ApplySensorNoise()
        {
            Array.Clear(edgeFlags, 0, edgeFlags.Length);
            for (int y = 0; y < Height; y++)
            {
                int row = y * Width;
                for (int x = 0; x < Width; x++)
                {
                    int i = row + x;
                    float d = rawRanges[i];
                    if (x > 0 && IsDiscontinuity(d, rawRanges[i - 1]))
                    {
                        edgeFlags[i] = true;
                        edgeFlags[i - 1] = true;
                    }
                    if (y > 0 && IsDiscontinuity(d, rawRanges[i - Width]))
                    {
                        edgeFlags[i] = true;
                        edgeFlags[i - Width] = true;
                    }
                }
            }

            for (int y = 0; y < Height; y++)
            {
                int row = y * Width;
                for (int x = 0; x < Width; x++)
                {
                    int i = row + x;
                    float d = rawRanges[i];
                    if (float.IsNaN(d))
                    {
                        ranges[i] = float.NaN;
                        continue;
                    }

                    bool isEdge = edgeFlags[i];
                    float dropout = isEdge ? EdgeDropoutProbability : FlatDropoutProbability;
                    if (NextFloat01() < dropout)
                    {
                        ranges[i] = float.NaN;
                        continue;
                    }

                    float value = d;
                    if (isEdge && NextFloat01() < EdgeMixProbability)
                    {
                        int nx = Mathf.Clamp(x + (NextFloat01() < 0.5f ? -1 : 1), 0, Width - 1);
                        int ny = Mathf.Clamp(y + (NextFloat01() < 0.5f ? -1 : 1), 0, Height - 1);
                        float neighbor = rawRanges[ny * Width + nx];
                        if (!float.IsNaN(neighbor))
                        {
                            value = Mathf.Lerp(d, neighbor, NextFloat01());
                        }
                    }

                    value += NextGaussian() * NoiseStdMeters;
                    ranges[i] = Mathf.Max(NearClip, value);
                }
            }
        }

        static bool IsDiscontinuity(float a, float b)
        {
            bool aValid = !float.IsNaN(a);
            bool bValid = !float.IsNaN(b);
            if (aValid != bValid) return true;
            return aValid && Mathf.Abs(a - b) > 0.025f;
        }

        float NextFloat01()
        {
            uint x = rngState;
            x ^= x << 13;
            x ^= x >> 17;
            x ^= x << 5;
            rngState = x;
            return (x & 0x00FFFFFFu) * (1f / 16777216f);
        }

        float NextGaussian()
        {
            float u1 = Mathf.Max(1e-6f, NextFloat01());
            float u2 = NextFloat01();
            return Mathf.Sqrt(-2f * Mathf.Log(u1)) * Mathf.Cos(2f * Mathf.PI * u2);
        }

        public void Dispose()
        {
            if (camera) camera.targetTexture = null;
            if (RenderTexture.active == depthTarget || RenderTexture.active == encodedTarget)
            {
                RenderTexture.active = null;
            }
            if (depthTarget) depthTarget.Release();
            if (encodedTarget) encodedTarget.Release();
            if (Application.isPlaying)
            {
                if (camera) UnityEngine.Object.Destroy(camera.gameObject);
                if (readback) UnityEngine.Object.Destroy(readback);
                if (depthTarget) UnityEngine.Object.Destroy(depthTarget);
                if (encodedTarget) UnityEngine.Object.Destroy(encodedTarget);
                if (rangeMaterial) UnityEngine.Object.Destroy(rangeMaterial);
            }
            else
            {
                if (camera) UnityEngine.Object.DestroyImmediate(camera.gameObject);
                if (readback) UnityEngine.Object.DestroyImmediate(readback);
                if (depthTarget) UnityEngine.Object.DestroyImmediate(depthTarget);
                if (encodedTarget) UnityEngine.Object.DestroyImmediate(encodedTarget);
                if (rangeMaterial) UnityEngine.Object.DestroyImmediate(rangeMaterial);
            }
        }
    }
}
