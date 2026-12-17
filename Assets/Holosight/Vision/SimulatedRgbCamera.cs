using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace Holosight.Vision
{
    // This camera renders the ordinary, opaque tabletop, prop and occluders, before any MR overlays.
    public sealed class SimulatedRgbCamera : IDisposable
    {
        public const int SceneLayer=8;
        public const float Baseline=.15f;
        public const float Convergence=.90f;
        readonly Camera camera;
        readonly RenderTexture target;
        readonly Texture2D readback;
        readonly Color32[] pixels=new Color32[JoyConImageMatcher.Size*JoyConImageMatcher.Size];
        readonly List<ScriptableRendererFeature> suspendedFeatures=new();
        public SimulatedRgbCamera(Transform mount,bool secondary=false)
        {
            var node=new GameObject("Simulated RGB sensor");
            node.hideFlags=HideFlags.DontSave;
            node.transform.SetParent(mount,false);
            camera=node.AddComponent<Camera>();camera.enabled=false;
            camera.cullingMask=1<<SceneLayer;camera.clearFlags=CameraClearFlags.SolidColor;
            camera.backgroundColor=new Color(.45f,.46f,.48f);
            camera.nearClipPlane=.1f;camera.farClipPlane=2;camera.aspect=1;
            camera.fieldOfView=JoyConImageMatcher.VerticalFov;
            camera.allowHDR=false;camera.allowMSAA=false;
            var urpCam=camera.GetUniversalAdditionalCameraData();
            urpCam.renderPostProcessing=false;
            urpCam.renderShadows=false;
            int size=JoyConImageMatcher.Size;
            target=new RenderTexture(size,size,24,RenderTextureFormat.ARGB32,RenderTextureReadWrite.sRGB);
            target.Create();camera.targetTexture=target;
            if(secondary){
                node.transform.localPosition=Vector3.right*Baseline;
                var projection=camera.projectionMatrix;
                projection[0,2]=-projection[0,0]*Baseline/Convergence;
                camera.projectionMatrix=projection;
            }
            readback=new Texture2D(size,size,TextureFormat.RGBA32,false);
        }
        public Color32[] Capture()
        {
            var previous=RenderTexture.active;
            suspendedFeatures.Clear();
            if(GraphicsSettings.currentRenderPipeline is UniversalRenderPipelineAsset urp){
                foreach(var data in urp.rendererDataList){
                    if(!data)continue;
                    foreach(var feature in data.rendererFeatures){
                        if(feature!=null && feature.isActive){
                            feature.SetActive(false);
                            suspendedFeatures.Add(feature);
                        }
                    }
                }
            }
            try{
                camera.Render();RenderTexture.active=target;
                readback.ReadPixels(new Rect(0,0,target.width,target.height),0,0,false);
                readback.GetRawTextureData<Color32>().CopyTo(pixels);
                return pixels;
            }
            finally {
                for(int i=0;i<suspendedFeatures.Count;i++)suspendedFeatures[i].SetActive(true);
                suspendedFeatures.Clear();
                RenderTexture.active=previous;
            }
        }
        public void Dispose()
        {
            camera.targetTexture=null;target.Release();
            if(Application.isPlaying){UnityEngine.Object.Destroy(camera.gameObject);UnityEngine.Object.Destroy(readback);UnityEngine.Object.Destroy(target);}
            else{UnityEngine.Object.DestroyImmediate(camera.gameObject);UnityEngine.Object.DestroyImmediate(readback);UnityEngine.Object.DestroyImmediate(target);}
        }
    }
}
