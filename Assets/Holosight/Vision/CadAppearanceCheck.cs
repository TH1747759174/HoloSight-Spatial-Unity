using System;
using System.IO;
using UnityEngine;

namespace Holosight.Vision
{
    // Rasterize the independently calibrated reference object at an image-derived candidate pose.
    // Verification includes both the silhouette and the appearance inside it.
    internal sealed class CadAppearanceCheck
    {
        const int N=JoyConImageMatcher.Size/2;
        Vector3[] vertices,projected;
        int[] indices;
        byte[] colors;
        internal Vector3[] Vertices => vertices;
        internal int[] Indices => indices;
        internal byte[] TriangleClasses => colors;
        readonly byte[] predicted=new byte[N*N];
        readonly float[] depths=new float[N*N];
        public void Load(BinaryReader r){
            int count=r.ReadInt32();vertices=new Vector3[count];projected=new Vector3[count];
            for(int i=0;i<count;i++)vertices[i]=new Vector3(r.ReadSingle(),r.ReadSingle(),r.ReadSingle());
            int faces=r.ReadInt32();indices=new int[3*faces];colors=new byte[faces];
            for(int i=0;i<faces;i++){colors[i]=r.ReadByte();for(int j=0;j<3;j++)indices[3*i+j]=r.ReadInt32();}
        }
        static float Cross(float ax,float ay,float bx,float by)=>ax*by-ay*bx;
        public float Error(byte[] observed,Vector3 position,Quaternion rotation,bool right=false)
        {
            Array.Clear(predicted,0,predicted.Length);Array.Fill(depths,float.PositiveInfinity);
            var matrix=Matrix4x4.TRS(position,rotation,Vector3.one);
            for(int i=0;i<vertices.Length;i++){
                var p=matrix.MultiplyPoint3x4(vertices[i]);float f=JoyConImageMatcher.Focal*.5f/p.z;
                float x=f*p.x;
                if(right)x+=SimulatedRgbCamera.Baseline*(JoyConImageMatcher.Focal*.5f/SimulatedRgbCamera.Convergence-f);
                projected[i]=new Vector3(x+N*.5f-.25f,f*p.y+N*.5f-.25f,p.z);
            }
            for(int i=0;i<colors.Length;i++){
                var a=projected[indices[i*3]];var b=projected[indices[i*3+1]];var c=projected[indices[i*3+2]];
                float dx=b.x-a.x,dy=b.y-a.y,ex=c.x-a.x,ey=c.y-a.y,area=Cross(dx,dy,ex,ey);
                if(area>=-.0001f)continue;
                int x0=Math.Max(0,Mathf.CeilToInt(Math.Min(a.x,Math.Min(b.x,c.x))));
                int x1=Math.Min(N-1,Mathf.FloorToInt(Math.Max(a.x,Math.Max(b.x,c.x))));
                int y0=Math.Max(0,Mathf.CeilToInt(Math.Min(a.y,Math.Min(b.y,c.y))));
                int y1=Math.Min(N-1,Mathf.FloorToInt(Math.Max(a.y,Math.Max(b.y,c.y))));
                for(int y=y0;y<=y1;y++)for(int x=x0;x<=x1;x++){
                    float u=Cross(x-a.x,y-a.y,ex,ey)/area,v=Cross(dx,dy,x-a.x,y-a.y)/area;
                    if(u<0 || v<0 || u+v>1)continue;
                    float z=a.z+u*(b.z-a.z)+v*(c.z-a.z);int p=y*N+x;
                    if(z<depths[p]){depths[p]=z;predicted[p]=colors[i];}
                }
            }
            int overlap=0,union=0,details=0,agree=0,signature=0,matches=0;
            for(int y=0;y<N;y++)for(int x=0;x<N;x++){
                byte seen=observed[2*y*JoyConImageMatcher.Size+2*x],model=predicted[y*N+x];
                if(model==0 || seen==0){if(model!=seen)union++;continue;}
                union++;overlap++;
                if(model>=2 || seen>=2){details++;if(model==seen)agree++;}
                if(seen==model)matches++;signature++;
            }
            if(overlap<=.86f*union||matches<=.83f*signature||details<=12||agree<=.65f*details)return float.PositiveInfinity;
            return .5f*(1-(float)overlap/union)+.3f*(1-(float)matches/signature)+.2f*(1-(float)agree/details);
        }
    }
}
