using System;
using System.Collections.Generic;
using UnityEngine;

namespace Holosight.Vision
{
    // Writes depth-detected foreground occluders (hands/tools closer than the predicted model shell)
    // into the Z-buffer just before Transparent X-ray overlays render, without touching SceneLayer.
    public sealed class DepthOcclusionMask : IDisposable
    {
        readonly GameObject maskObject;
        readonly MeshFilter meshFilter;
        readonly MeshRenderer meshRenderer;
        readonly Material occluderMaterial;
        readonly Mesh mesh;
        readonly List<Vector3> vertices = new(2048);
        readonly List<int> triangles = new(3072);

        bool[] frontFlags = Array.Empty<bool>();
        bool[] maskCells = Array.Empty<bool>();

        public bool[] MaskCells => maskCells;
        public int OccludedCellCount { get; private set; }

        public DepthOcclusionMask(Transform rgbMount, int renderLayer = 0, int renderQueue = 2950)
        {
            var shader = Resources.Load<Shader>("HolosightDepthOccluder");
            if (!shader) shader = Shader.Find("Hidden/Holosight/DepthOccluder");
            if (!shader) throw new InvalidOperationException("Missing shader Hidden/Holosight/DepthOccluder");

            occluderMaterial = new Material(shader) { hideFlags = HideFlags.DontSave };
            occluderMaterial.renderQueue = renderQueue;
            mesh = new Mesh { name = "DepthOcclusionMask" };
            mesh.hideFlags = HideFlags.DontSave;
            mesh.MarkDynamic();

            maskObject = new GameObject("Depth foreground occluder");
            maskObject.hideFlags = HideFlags.DontSave;
            maskObject.layer = renderLayer; // Default layer 0 never enters SceneLayer.
            maskObject.transform.SetParent(rgbMount, false);
            maskObject.transform.localPosition = SimulatedDepthCamera.SensorOffset;
            maskObject.transform.localRotation = Quaternion.identity;

            meshFilter = maskObject.AddComponent<MeshFilter>();
            meshFilter.sharedMesh = mesh;

            meshRenderer = maskObject.AddComponent<MeshRenderer>();
            meshRenderer.sharedMaterial = occluderMaterial;
            meshRenderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            meshRenderer.receiveShadows = false;
            meshRenderer.enabled = false;
        }

        public int UpdateMask(
            in DepthFrame depth,
            float[] predictedRange,
            float marginMeters,
            bool visible,
            int minNeighbors = 3,
            float quadHalfScale = 0.62f)
        {
            if (!depth.IsValid || predictedRange == null || predictedRange.Length != depth.RangeMeters.Length)
            {
                Clear();
                return 0;
            }

            int w = depth.Width;
            int h = depth.Height;
            int total = w * h;
            if (frontFlags.Length != total)
            {
                frontFlags = new bool[total];
                maskCells = new bool[total];
            }

            float[] measured = depth.RangeMeters;
            for (int i = 0; i < total; i++)
            {
                float meas = measured[i];
                float pred = predictedRange[i];
                frontFlags[i] = !float.IsNaN(meas) && !float.IsInfinity(pred) && (meas + marginMeters < pred);
            }

            maskObject.transform.localPosition = depth.DepthToRgb.GetColumn(3);
            maskObject.transform.localRotation = depth.DepthToRgb.rotation;

            vertices.Clear();
            triangles.Clear();
            int kept = 0;

            for (int y = 0; y < h; y++)
            {
                int row = y * w;
                for (int x = 0; x < w; x++)
                {
                    int idx = row + x;
                    if (!frontFlags[idx])
                    {
                        maskCells[idx] = false;
                        continue;
                    }

                    int neighbors = 0;
                    int y0 = Mathf.Max(0, y - 1);
                    int y1 = Mathf.Min(h - 1, y + 1);
                    int x0 = Mathf.Max(0, x - 1);
                    int x1 = Mathf.Min(w - 1, x + 1);
                    for (int ny = y0; ny <= y1; ny++)
                    {
                        int nrow = ny * w;
                        for (int nx = x0; nx <= x1; nx++)
                        {
                            if (frontFlags[nrow + nx]) neighbors++;
                        }
                    }

                    if (neighbors < minNeighbors)
                    {
                        maskCells[idx] = false;
                        continue;
                    }

                    maskCells[idx] = true;
                    kept++;

                    Vector3 ray = new Vector3((x - depth.Cx) / depth.Fx, (y - depth.Cy) / depth.Fy, 1f).normalized;
                    float dist = Mathf.Max(0.05f, measured[idx] - 0.002f);
                    Vector3 center = ray * dist;
                    float hx = quadHalfScale * center.z / depth.Fx;
                    float hy = quadHalfScale * center.z / depth.Fy;

                    int vBase = vertices.Count;
                    vertices.Add(new Vector3(center.x - hx, center.y - hy, center.z));
                    vertices.Add(new Vector3(center.x + hx, center.y - hy, center.z));
                    vertices.Add(new Vector3(center.x + hx, center.y + hy, center.z));
                    vertices.Add(new Vector3(center.x - hx, center.y + hy, center.z));

                    triangles.Add(vBase);
                    triangles.Add(vBase + 2);
                    triangles.Add(vBase + 1);
                    triangles.Add(vBase);
                    triangles.Add(vBase + 3);
                    triangles.Add(vBase + 2);
                }
            }

            OccludedCellCount = kept;

            if (kept == 0)
            {
                mesh.Clear();
                meshRenderer.enabled = false;
                return 0;
            }

            mesh.Clear();
            mesh.SetVertices(vertices);
            mesh.SetTriangles(triangles, 0);
            mesh.RecalculateBounds();
            meshRenderer.enabled = visible;
            return kept;
        }

        public void Clear()
        {
            OccludedCellCount = 0;
            Array.Clear(maskCells, 0, maskCells.Length);
            if (mesh) mesh.Clear();
            if (meshRenderer) meshRenderer.enabled = false;
        }

        public void Dispose()
        {
            if (Application.isPlaying)
            {
                if (mesh) UnityEngine.Object.Destroy(mesh);
                if (occluderMaterial) UnityEngine.Object.Destroy(occluderMaterial);
                if (maskObject) UnityEngine.Object.Destroy(maskObject);
            }
            else
            {
                if (mesh) UnityEngine.Object.DestroyImmediate(mesh);
                if (occluderMaterial) UnityEngine.Object.DestroyImmediate(occluderMaterial);
                if (maskObject) UnityEngine.Object.DestroyImmediate(maskObject);
            }
        }
    }
}
