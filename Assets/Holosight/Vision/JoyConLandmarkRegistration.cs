using System;
using System.Collections.Generic;
using UnityEngine;

namespace Holosight.Vision
{
    // Fit consistently identified physical fiducials at full RGB resolution.
    // Centres and extents were read from the white HAC-016 exterior; units below are mm.
    public sealed class JoyConLandmarkRegistration
    {
        static readonly Vector4[] Front = {
            new(-1.2f,33.8f,-8.43f,3.34f), new(6.2f,26.6f,-8.43f,3.34f),
            new(-1.2f,19.4f,-8.43f,3.34f), new(-8.6f,26.6f,-8.43f,3.34f),
            new(-9.4f,-22f,-7.68f,3.13f), new(-.75f,-3.9f,-13.24f,7.32f),
            new(-11.6f,40.4f,-7.94f,2.6f)
        };
        static readonly Vector4[] Back = {
            new(11f,-39.65f,5.75f,1.46f), new(-11.25f,-40.6f,5.75f,1.45f),
            new(11.38f,33.45f,5.75f,1.46f), new(-13.18f,44.53f,5.75f,1.46f),
            new(-11.78f,37.1f,8.12f,2.0f)
        };

        // The back is mostly white at the positions occupied by the face buttons and stick.
        // Comparing both patterns helps to distinguish poses whose silhouettes are nearly identical.
        internal static float SignatureError(in RgbView view, in Matrix4x4 rig)
        {
            Vector3 center = rig.GetColumn(3);
            float facing = Vector3.Dot((Vector3)rig.GetColumn(2), center.normalized);
            float faceWeight = Mathf.InverseLerp(.46f, .75f, Mathf.Abs(facing));
            if (faceWeight <= 0f) return .40f;
            float correct = 0f, samples = 0f;
            for (int i = 0; i < 6; i++)
            {
                Vector4 key = Front[i];
                ScoreDisk(view, rig, key.x, key.y, facing > 0 ? key.z : 5.6f,
                    key.w, facing > 0, ref correct, ref samples);
            }
            if (facing < 0)
            {
                foreach (var screw in Back)
                    ScoreDisk(view, rig, screw.x, screw.y, screw.z, screw.w * .85f, true,
                        ref correct, ref samples);
            }
            float observed = samples >= 7f ? 1f - correct / samples : .55f;
            return Mathf.Lerp(.40f, observed, faceWeight);
        }

        static void ScoreDisk(in RgbView view, in Matrix4x4 rig, float x, float y, float z,
            float radius, bool dark, ref float correct, ref float samples)
        {
            for (int sample = 0; sample < 5; sample++)
            {
                float u = sample == 1 ? -.57f : sample == 2 ? .57f : 0f;
                float v = sample == 3 ? -.57f : sample == 4 ? .57f : 0f;
                var p = rig.MultiplyPoint3x4(new Vector3(x + u * radius, y + v * radius, z) * .001f);
                if (p.z <= .08f) continue;
                Vector2 uv = Project(p, view);
                int px = Mathf.RoundToInt(uv.x), py = Mathf.RoundToInt(uv.y);
                if ((uint)px >= view.Width || (uint)py >= view.Height) continue;
                Color32 c = view.Pixels[py * view.Width + px];
                if (RgbdPoseRefiner.IsForegroundOccluder(c)) continue;
                int high = Math.Max(c.r, Math.Max(c.g, c.b));
                int low = Math.Min(c.r, Math.Min(c.g, c.b));
                float light = (c.r + 2 * c.g + c.b) * .25f;
                float likeness = high - low > 22 ? 0f : dark
                    ? 1f - Mathf.InverseLerp(57f, 112f, light)
                    : Mathf.InverseLerp(85f, 134f, light);
                correct += likeness;
                samples++;
            }
        }

        struct Observation
        {
            public int Id;
            public bool Right;
            public Vector3 Model;
            public Vector2 Pixel;
        }

        readonly List<Observation> matches = new(14);
        readonly RearShellRegistration rearOutline = new();
        System.ArraySegment<byte> leftSilhouette, rightSilhouette;
        int maskWidth, maskHeight;

        public void SetSilhouetteMasks(System.ArraySegment<byte> left, System.ArraySegment<byte> right, int width, int height)
        {
            leftSilhouette = left;
            rightSilhouette = right;
            maskWidth = width;
            maskHeight = height;
        }
        public bool UsedRearOutline { get; private set; }
        public float ImageSupport { get; private set; }
        public float OutlineConfidence => UsedRearOutline ? rearOutline.Confidence : 0f;
        readonly int[] queue = new int[128*128];
        readonly byte[] region = new byte[128*128];
        readonly float[] residual = new float[32];
        readonly float[,] jacobian = new float[32,6];
        readonly float[,] system = new float[6,7];
        readonly float[] delta = new float[6];

        public bool Refine(in RgbView left, in RgbView right, float scale, ref Vector3 position,
            ref Quaternion rotation, out int landmarkCount, out float reprojection, bool acceptAlreadyAligned = false)
        {
            landmarkCount=0;reprojection=0f;UsedRearOutline=false;ImageSupport=0f;
            if (!left.IsValid || position.z<.08f) return false;
            float projectedLength = left.Fy*.102f*scale/position.z;
            var rig = Matrix4x4.TRS(position,rotation,Vector3.one);
            float facing = Vector3.Dot(rotation*Vector3.forward,position.normalized);
            bool full = facing < .58f && facing > -.60f && leftSilhouette.Count > 0 &&
                rearOutline.Refine(left, right, scale, ref position, ref rotation, out reprojection,
                    leftSilhouette, rightSilhouette, maskWidth, maskHeight);
            if (full || facing < .15f && rearOutline.Refine(left, right, scale, ref position, ref rotation, out reprojection))
            {
                UsedRearOutline=true;
                ImageSupport = .40f * OutlineConfidence;
                return true;
            }
            if (Mathf.Abs(facing) < .47f) return false;
            var layout = facing>0 ? Front : Back;
            matches.Clear();
            Collect(left,rig,layout,scale,projectedLength,false);
            if (right.IsValid) Collect(right,right.ViewFromLeft*rig,layout,scale,projectedLength,true);
            int unique = 0, sideCount = 0;
            var lo = new Vector2(float.PositiveInfinity,float.PositiveInfinity); var hi=-lo;
            foreach (var m in matches)
            {
                unique |= 1<<m.Id;
                if (!m.Right) { sideCount++;lo=Vector2.Min(lo,m.Pixel);hi=Vector2.Max(hi,m.Pixel); }
            }
            int seen=0;for (int i=0;i<layout.Length;i++) if ((unique&(1<<i))!=0) seen++;
            // One compact button cluster cannot constrain a full transform. With a monocular
            // view, require more points and a wider span than with independent stereo samples.
            if (seen<4 || sideCount<3 || Vector2.Distance(lo,hi)<projectedLength*.28f || matches.Count<5) return false;
            if (facing>0 && (unique & ((1<<4)|(1<<5))) == 0) return false;

            var originPos=position;var originRot=rotation;
            var p=position;var q=rotation;
            float first=Measure(left,right,p,q),best=first;
            for(int i=0;i<5;i++)
            {
                BuildSystem(left,right,p,q,scale);
                if(!Solve())break;
                Vector3 offset=new Vector3(delta[0],delta[1],delta[2])*.001f*scale;
                Vector3 angles=new Vector3(delta[3],delta[4],delta[5]);
                offset=Vector3.ClampMagnitude(offset,.005f*scale);
                angles=Vector3.ClampMagnitude(angles,5f);
                var np=p+offset;var nq=Quaternion.Euler(angles)*q;
                if(Vector3.Distance(np,originPos)>.018f*scale || Quaternion.Angle(nq,originRot)>19f)break;
                float cost=Measure(left,right,np,nq);
                if(cost>=best)break;
                best=cost;p=np;q=nq;
            }
            float normalized = Mathf.Clamp(projectedLength/153f,.6f,2.2f);
            bool convincing = first-best >= .30f && best <= first*.88f;
            if (best > 3.6f * normalized || (!convincing && !(acceptAlreadyAligned && best < 2.7f * normalized)))
                return false;
            float good=0;
            foreach(var m in matches)
                if(Vector2.Distance(Pixel(m,left,right,p,q),m.Pixel)<3.7f*normalized)good++;
            if(good < .68f*matches.Count) return false;
            position=p;rotation=q;landmarkCount=(int)good;reprojection=best;
            ImageSupport=right.IsValid && good>=8 ? Mathf.Clamp01((2.15f*normalized-best)/(normalized*1.45f)) : 0f;
            return true;
        }

        void Collect(in RgbView view,in Matrix4x4 rig,Vector4[] layout,float scale,float screenLength,bool isRight)
        {
            int start=matches.Count;
            for(int i=0;i<layout.Length;i++){
                Vector4 source=layout[i];
                var model=new Vector3(source.x,source.y,source.z)*(.001f*scale);
                var point=rig.MultiplyPoint3x4(model);
                if(point.z<.08f)continue;
                var center=Project(point,view);
                float radius=source.w*.001f*scale*view.Fx/point.z;
                float window=source.w>5f?radius*.6f:radius*.55f;
                window+=Mathf.Clamp(screenLength*.046f,5f,15f);
                float cos=Mathf.Abs(Vector3.Dot(rig.GetColumn(2),point.normalized));
                if(!FindDark(view,center,radius,window,cos,out var observation))continue;
                bool duplicate=false;
                for(int k=start;k<matches.Count;k++)
                    if((matches[k].Pixel-observation).sqrMagnitude<11f){duplicate=true;break;}
                if(!duplicate)matches.Add(new Observation{Id=i,Right=isRight,Model=model,Pixel=observation});
            }
        }

        internal bool TryRearFastener(in RgbView image, Vector3 estimate, float facing, out Vector2 pixel)
        {
            pixel=default;
            if (!image.IsValid || !(estimate.z>.14f && estimate.z<.7f)) return false;
            float density=image.Fx/estimate.z;
            return FindDark(image, Project(estimate,image),density*.00135f,
                Mathf.Clamp(density*.012f,6f,26f),facing,out pixel,true);
        }

        bool FindDark(in RgbView image,Vector2 center,float radius,float window,float cos,out Vector2 observed,bool screw=false)
        {
            observed=default;
            int pad=Mathf.Clamp(Mathf.CeilToInt(radius+window+3),6,60);
            int px=Mathf.RoundToInt(center.x),py=Mathf.RoundToInt(center.y);
            if(px-pad<0 || py-pad<0 || px+pad>=image.Width || py+pad>=image.Height)return false;
            int size=2*pad+1, count=size*size;
            int lumMax=0;
            for(int y=1;y<size-1;y+=2)
                for(int x=1;x<size-1;x+=2){
                    var c=image.Pixels[(py-pad+y)*image.Width+(px-pad+x)];
                    if(!RgbdPoseRefiner.IsForegroundOccluder(c))
                        lumMax=Mathf.Max(lumMax,(c.r+2*c.g+c.b)/4);
                }
            if(lumMax<109)return false;
            float threshold=screw?Mathf.Clamp(lumMax*.70f,75f,175f):Mathf.Clamp(lumMax*.51f,55f,125f);
            for(int y=0;y<size;y++)for(int x=0;x<size;x++){
                var c=image.Pixels[(py-pad+y)*image.Width+(px-pad+x)];
                int light=(c.r+2*c.g+c.b)/4;
                region[y*size+x]=(byte)(light<threshold&&!RgbdPoseRefiner.IsForegroundOccluder(c)?1:0);
            }
            float best=10f;
            bool found=false;
            float expected=Mathf.PI*radius*radius*Mathf.Max(.32f,cos);
            for(int idx=0;idx<count;idx++){
                if(region[idx]!=1)continue;
                int head=0,tail=1;
                queue[0]=idx;region[idx]=0;
                int sx=0,sy=0,minX=size,minY=size,maxX=0,maxY=0;
                while(head<tail){
                    int n=queue[head++],x=n%size,y=n/size;
                    sx+=x;sy+=y;
                    minX=Mathf.Min(minX,x);maxX=Mathf.Max(maxX,x);
                    minY=Mathf.Min(minY,y);maxY=Mathf.Max(maxY,y);
                    if(x>0)Enqueue(n-1,ref tail);
                    if(x+1<size)Enqueue(n+1,ref tail);
                    if(y>0)Enqueue(n-size,ref tail);
                    if(y+1<size)Enqueue(n+size,ref tail);
                }
                if(minX==0||minY==0||maxX==size-1||maxY==size-1||tail<(screw?2:4))continue;
                float factor=tail/Mathf.Max(1f,expected);
                if(factor<.24f||factor>(screw?2.2f:2.85f))continue;
                float shortSide=Mathf.Min(maxY-minY+1,maxX-minX+1);
                float longSide=Mathf.Max(maxY-minY+1,maxX-minX+1);
                if(shortSide/longSide<.40f)continue;
                var target=new Vector2(px-pad+(float)sx/tail,py-pad+(float)sy/tail);
                float displacement=Vector2.Distance(target,center);
                if(displacement>window)continue;
                if(screw)
                {
                    int light=0;
                    for(int j=0;j<8;j++)
                    {
                        float a=j*(Mathf.PI/4);
                        int x=Mathf.RoundToInt(target.x+Mathf.Cos(a)*radius*1.75f);
                        int y=Mathf.RoundToInt(target.y+Mathf.Sin(a)*radius*1.75f);
                        if((uint)x>=image.Width||(uint)y>=image.Height)continue;
                        Color32 c=image.Pixels[y*image.Width+x];
                        if((c.r+2*c.g+c.b)/4>threshold && !RgbdPoseRefiner.IsForegroundOccluder(c)) light++;
                    }
                    if(light<5)continue;
                }
                float score=displacement/Mathf.Max(4f,radius)+.63f*Mathf.Abs(Mathf.Log(factor));
                if(score>=best)continue;
                best=score;observed=target;found=true;
            }
            return found;
        }

        void Enqueue(int i,ref int tail)
        {
            if(region[i]!=1)return;
            region[i]=0;queue[tail++]=i;
        }

        static Vector2 Project(Vector3 p,in RgbView v) => new(p.x*v.Fx/p.z+v.Cx,p.y*v.Fy/p.z+v.Cy);
        static Vector2 Pixel(Observation m,in RgbView left,in RgbView right,Vector3 p,Quaternion q)
        {
            Vector3 v=q*m.Model+p;
            return m.Right ? Project(right.ViewFromLeft.MultiplyPoint3x4(v),right) : Project(v,left);
        }

        float Measure(in RgbView left,in RgbView right,Vector3 p,Quaternion q)
        {
            float sum=0;
            foreach(var m in matches){
                float e=Vector2.Distance(Pixel(m,left,right,p,q),m.Pixel);
                sum+=e<4f ? e*e : 8f*e-16f;
            }
            return Mathf.Sqrt(sum/matches.Count);
        }

        void BuildSystem(in RgbView left,in RgbView right,Vector3 p,Quaternion q,float scale)
        {
            for(int n=0;n<matches.Count;n++){
                var m=matches[n];var uv=Pixel(m,left,right,p,q);
                Vector2 diff=uv-m.Pixel;
                float weight=Mathf.Sqrt(1f/Mathf.Max(1f,diff.magnitude/4f));
                residual[2*n]=weight*diff.x;residual[2*n+1]=weight*diff.y;
                for(int a=0;a<6;a++){
                    Vector3 axis=a%3==0?Vector3.right:a%3==1?Vector3.up:Vector3.forward;
                    var t=a<3 ? p+axis*(.001f*scale) : p;
                    var r=a>=3 ? Quaternion.AngleAxis(1f,axis)*q : q;
                    Vector2 d=weight*(Pixel(m,left,right,t,r)-uv);
                    jacobian[2*n,a]=d.x;jacobian[2*n+1,a]=d.y;
                }
            }
            for(int i=0;i<6;i++){
                for(int j=0;j<6;j++){
                    float s=i==j?(i==2?.9f:.18f):0f;
                    for(int k=0;k<2*matches.Count;k++)s+=jacobian[k,i]*jacobian[k,j];
                    system[i,j]=s;
                }
                float rhs=0;
                for(int k=0;k<2*matches.Count;k++)rhs-=jacobian[k,i]*residual[k];
                system[i,6]=rhs;
            }
        }

        bool Solve()
        {
            for(int a=0;a<6;a++){
                int pivot=a;
                for(int i=a+1;i<6;i++)if(Mathf.Abs(system[i,a])>Mathf.Abs(system[pivot,a]))pivot=i;
                if(Mathf.Abs(system[pivot,a])<.00001f)return false;
                if(pivot!=a)for(int j=a;j<=6;j++) (system[a,j],system[pivot,j])=(system[pivot,j],system[a,j]);
                float divisor=system[a,a];
                for(int j=a;j<=6;j++)system[a,j]/=divisor;
                for(int i=0;i<6;i++){
                    if(i==a)continue;
                    float k=system[i,a];for(int j=a;j<=6;j++)system[i,j]-=k*system[a,j];
                }
            }
            for(int a=0;a<6;a++)delta[a]=system[a,6];
            return true;
        }
    }
}
