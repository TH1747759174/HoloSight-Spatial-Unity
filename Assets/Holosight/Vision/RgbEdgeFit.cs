using System;
using UnityEngine;

namespace Holosight.Vision
{
    // Model edges are calibrated offline. The live distance fields come solely from RGB values.
    public sealed class RgbEdgeFit
    {
        internal struct Edge { public Vector3 point; public byte kind; }
        const int N=JoyConImageMatcher.Size, Max=10;
        readonly byte[][] left=new byte[6][], right=new byte[6][];
        bool stereo;
        public RgbEdgeFit(){for(int k=0;k<6;k++){left[k]=new byte[N*N];right[k]=new byte[N*N];}}
        public static int Kind(int a,int b)
        {
            if(a==b)return -1;
            if(a>b){int t=a;a=b;b=t;}
            return a==0?b-1:a==1?b+1:5;
        }
        public void Measure(byte[] primary,byte[] secondary){stereo=secondary!=null;MeasureFields(primary,left);if(stereo)MeasureFields(secondary,right);}
        static void MeasureFields(byte[] labels,byte[][] fields)
        {
            foreach(var f in fields)Array.Fill(f,(byte)Max);
            for(int y=0;y<N-1;y++)for(int x=0;x<N-1;x++){
                int p=y*N+x;
                Mark(labels,p,p+1,fields);Mark(labels,p,p+N,fields);
            }
            foreach(var f in fields){
                for(int y=1;y<N;y++)for(int x=1;x<N;x++){
                    int p=y*N+x, v=Math.Min(f[p-1],f[p-N])+1;if(v<f[p])f[p]=(byte)v;
                }
                for(int y=N-2;y>=0;y--)for(int x=N-2;x>=0;x--){
                    int p=y*N+x,v=Math.Min(f[p+1],f[p+N])+1;if(v<f[p])f[p]=(byte)v;
                }
            }
        }
        static void Mark(byte[] labels,int a,int b,byte[][] fields){
            int kind=Kind(labels[a],labels[b]);if(kind>=0){fields[kind][a]=0;fields[kind][b]=0;}
        }
        static float Distance(byte[] field,float u,float v){
            int x=Mathf.FloorToInt(u),y=Mathf.FloorToInt(v);
            if(x<0||y<0||x>=N-1||y>=N-1)return Max;
            int i=y*N+x;
            float a=Mathf.LerpUnclamped(field[i],field[i+1],u-x);
            float b=Mathf.LerpUnclamped(field[i+N],field[i+N+1],u-x);
            return Mathf.LerpUnclamped(a,b,v-y);
        }
        float Error(Edge[] edges,Vector3 position,float roll,float yaw,float pitch)
        {
            var r=Matrix4x4.Rotate(Rotation(roll,yaw,pitch));
            float total=0;
            foreach(var e in edges){
                var p=r.MultiplyPoint3x4(e.point)+position;
                float f=JoyConImageMatcher.Focal/p.z;
                float u=p.x*f+(N-1)*.5f, v=p.y*f+(N-1)*.5f;
                float residual=Distance(left[e.kind],u,v);
                if(stereo){
                    float ur=u+SimulatedRgbCamera.Baseline*(JoyConImageMatcher.Focal/SimulatedRgbCamera.Convergence-f);
                    // Some silhouette edges in the left image are self-occluded in the other view.
                    residual=.56f*residual+.44f*Mathf.Min(5,Distance(right[e.kind],ur,v));
                }
                total+=residual;
            }
            return total/Math.Max(1,edges.Length);
        }
        internal static Quaternion Rotation(float roll,float yaw,float pitch) =>
            Quaternion.AngleAxis(roll,Vector3.forward)*Quaternion.Euler(pitch,yaw,0);

        internal float Refine(Edge[] edges,ref Vector3 pos,ref float roll,ref float yaw,ref float pitch,bool allowPitch=true,bool local=false)
        {
            float best=Error(edges,pos,roll,yaw,pitch);
            Vector3 seedPos=pos;
            Quaternion seedRot=Rotation(roll,yaw,pitch);
            for(int level=local?0:-1;level<4;level++){
                float step=local?.75f/(1<<level):(level<0?2f:1f/(1<<level));
                int passes=level<0?6:3;
                for(int pass=0;pass<passes;pass++){
                    bool changed=false;
                    int axes=level<0?3:(allowPitch?6:5);
                    for(int axis=0;axis<axes;axis++){
                        var start=pos;float a=roll,b=yaw,c=pitch;
                        for(int sign=-1;sign<=1;sign+=2){
                            float d=sign*step;var trial=start;
                            float u=a,v=b,w=c;
                            switch(axis){
                                case 0:trial.x+=.0024f*d;break;
                                case 1:trial.y+=.0024f*d;break;
                                case 2:trial.z+=.006f*d;break;
                                case 3:u+=2*d;break;
                                case 4:v+=4*d;break;
                                case 5:w=Mathf.Clamp(c+6*d,-45,45);break;
                            }
                            if(local && ((trial-seedPos).sqrMagnitude>.045f*.045f ||
                                Quaternion.Angle(seedRot,Rotation(u,v,w))>22f))continue;
                            float cost=Error(edges,trial,u,v,w);
                            if(cost+.0001f<best){pos=trial;roll=u;yaw=v;pitch=w;best=cost;changed=true;}
                        }
                    }
                    if(!changed)break;
                }
            }
            return best;
        }
    }
}
