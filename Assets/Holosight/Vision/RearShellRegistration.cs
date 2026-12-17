using System;
using System.IO;
using UnityEngine;

namespace Holosight.Vision
{
    // The back has few separated dark marks. Its continuous white housing is a better
    // registration target, provided it can be separated from the background in both eyes.
    internal sealed class RearShellRegistration
    {
        const int Directions = 16;
        readonly Vector2[] axes = new Vector2[Directions];
        readonly float[] leftProfile = new float[Directions];
        readonly float[] rightProfile = new float[Directions];
        readonly float[] projection = new float[Directions];
        readonly Vector2[] projectedExtrema = new Vector2[Directions];
        readonly bool[] leftOccluded = new bool[Directions];
        readonly bool[] rightOccluded = new bool[Directions];
        byte[] labels = Array.Empty<byte>();
        byte[] rawLabels = Array.Empty<byte>();
        int[] queue = Array.Empty<int>();
        Vector3[] rim, shellRim, exteriorRim;
        bool fullSilhouette;
        public float Confidence { get; private set; }

        public RearShellRegistration()
        {
            for (int i=0;i<axes.Length;i++)
            {
                float a=i*(2*Mathf.PI/Directions);
                axes[i]=new Vector2(Mathf.Cos(a),Mathf.Sin(a));
            }
        }

        static Vector3[] LoadRim(string resource)
        {
            var asset = Resources.Load<TextAsset>(resource);
            if (!asset) return Array.Empty<Vector3>();
            using var reader = new BinaryReader(new MemoryStream(asset.bytes, false));
            var points = new Vector3[reader.ReadInt32()];
            for (int i = 0; i < points.Length; i++)
                points[i] = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle()) * .001f;
            return points;
        }

        public bool Refine(in RgbView left,in RgbView right,float scale,
            ref Vector3 position,ref Quaternion rotation,out float residual,
            ArraySegment<byte> leftMask = default, ArraySegment<byte> rightMask = default,
            int maskWidth = 0, int maskHeight = 0)
        {
            residual=0f;
            Confidence = 0f;
            if (!right.IsValid) return false;
            fullSilhouette = maskWidth > 0 && maskHeight > 0 && leftMask.Count == maskWidth * maskHeight &&
                rightMask.Count == leftMask.Count;
            rim = fullSilhouette
                ? (exteriorRim ??= LoadRim("HAC016ExteriorRim"))
                : (shellRim ??= LoadRim("HAC016RearRim"));
            if (rim.Length == 0) return false;
            var rig=Matrix4x4.TRS(position,rotation,Vector3.one);
            if (!Observe(left,rig,scale,leftProfile,leftOccluded,leftMask,maskWidth,maskHeight) ||
                !Observe(right,right.ViewFromLeft*rig,scale,rightProfile,rightOccluded,rightMask,maskWidth,maskHeight)) return false;
            Vector3 start=position;Quaternion startRot=rotation;
            var p=start;var rot=startRot;
            float first=Energy(left,right,scale,p,rot,start,startRot), best=first;
            for (int level=0;level<4;level++)
            {
                float k=1f/(1<<level);
                for (int pass=0;pass<3;pass++)
                {
                    bool changed=false;
                    for (int axis=0;axis<6;axis++)
                    {
                        Vector3 vector=axis%3==0?Vector3.right:axis%3==1?Vector3.up:Vector3.forward;
                        var priorP=p;var priorRot=rot;
                        for (int sign=-1;sign<=1;sign+=2)
                        {
                            var t=axis<3 ? priorP+vector*(.0026f*scale*k*sign) : priorP;
                            var q=axis>=3 ? Quaternion.AngleAxis(4f*k*sign,vector)*priorRot : priorRot;
                            if(Vector3.Distance(t,start)>.016f*scale ||
                                Mathf.Abs(t.z-start.z)>.011f*scale || Quaternion.Angle(q,startRot)>18f)continue;
                            float score=Energy(left,right,scale,t,q,start,startRot);
                            if(score+.001f>=best)continue;
                            p=t;rot=q;best=score;changed=true;
                        }
                    }
                    if(!changed)break;
                }
            }
            float initialL=ViewCost(left,rig,scale,leftProfile,leftOccluded);
            float initialR=ViewCost(right,right.ViewFromLeft*rig,scale,rightProfile,rightOccluded);
            var finalRig=Matrix4x4.TRS(p,rot,Vector3.one);
            float finalL=ViewCost(left,finalRig,scale,leftProfile,leftOccluded);
            float finalR=ViewCost(right,right.ViewFromLeft*finalRig,scale,rightProfile,rightOccluded);
            float coverage = Mathf.InverseLerp(5f, 12f,
                Mathf.Min(VisibleDirections(leftOccluded), VisibleDirections(rightOccluded)));
            float fit = Mathf.InverseLerp(fullSilhouette ? 6.5f : 3.5f, .8f, Mathf.Max(finalL, finalR));
            float stereoAgreement = Mathf.InverseLerp(.28f, -.05f, Mathf.Max(finalL - initialL, finalR - initialR));
            float evidence = Mathf.Max(Mathf.InverseLerp(.06f, .36f, first - best),
                Mathf.InverseLerp(1.9f, .7f, best));
            Confidence = coverage * fit * stereoAgreement * evidence;
            if (Confidence <= 0f) return false;
            position=p;rotation=rot;residual=.5f*(finalL+finalR);
            return true;
        }

        float Energy(in RgbView l,in RgbView r,float scale,Vector3 p,Quaternion rot,Vector3 start,Quaternion startRot)
        {
            var transform=Matrix4x4.TRS(p,rot,Vector3.one);
            float cost=.5f*ViewCost(l,transform,scale,leftProfile,leftOccluded)+.5f*ViewCost(r,r.ViewFromLeft*transform,scale,rightProfile,rightOccluded);
            // A weak prior prevents the silhouette of a very thin, nearly planar object
            // from guessing a different tilt or throwing away a valid depth estimate.
            return cost+12f*Mathf.Abs(p.z-start.z)/scale+.018f*Quaternion.Angle(startRot,rot);
        }

        float ViewCost(in RgbView view,in Matrix4x4 rig,float scale,float[] observed,bool[] occluded)
        {
            Project(view,rig,scale);
            float sum=0f;
            int valid=0;
            for(int a=0;a<Directions;a++){
                float e=projection[a]-observed[a];
                // An interrupted contour is only a lower bound on the extent.
                if (occluded[a])
                {
                    if (e < -1f) sum += Mathf.Min(8f, -e - 1f);
                    continue;
                }
                // The real white shell ends at a dark shoulder cap in some directions.
                if (!fullSilhouette && e > 2f) e = 2f + .60f * (e - 2f);
                e=Mathf.Abs(e);
                sum+=e<=2f?.5f*e*e:2f*e-2f;
                valid++;
            }
            return valid>=6 ? sum/valid : 10f;
        }

        void Project(in RgbView view,in Matrix4x4 rig,float scale)
        {
            Array.Fill(projection,float.NegativeInfinity);
            foreach(var v in rim)
            {
                Vector3 p=rig.MultiplyPoint3x4(scale*v);
                if(p.z<.06f)continue;
                var uv=new Vector2(p.x*view.Fx/p.z+view.Cx,p.y*view.Fy/p.z+view.Cy);
                for (int i = 0; i < Directions; i++)
                {
                    float extent = Vector2.Dot(axes[i], uv);
                    if (extent <= projection[i]) continue;
                    projection[i] = extent;
                    projectedExtrema[i] = uv;
                }
            }
        }

        bool Observe(in RgbView view,in Matrix4x4 rig,float scale,float[] observed,bool[] occluded, ArraySegment<byte> mask, int maskWidth, int maskHeight)
        {
            Project(view,rig,scale);
            if(float.IsInfinity(projection[0]))return false;
            const int pad=17;
            int x0=Mathf.FloorToInt(-projection[8])-pad,x1=Mathf.CeilToInt(projection[0])+pad,
                y0=Mathf.FloorToInt(-projection[12])-pad,y1=Mathf.CeilToInt(projection[4])+pad;
            if(x0<0 || y0<0 || x1>=view.Width || y1>=view.Height)return false;
            int width=x1-x0+1,height=y1-y0+1,length=width*height;
            if(length>180000)return false;
            if(labels.Length<length){labels=new byte[length];rawLabels=new byte[length];queue=new int[length];}
            float spanX=projection[0]+projection[8],spanY=projection[4]+projection[12];
            for(int y=0;y<height;y++)for(int x=0;x<width;x++){
                var c=view.Pixels[(y+y0)*view.Width+x+x0];
                int lo=Math.Min(c.r,Math.Min(c.g,c.b)),hi=Math.Max(c.r,Math.Max(c.g,c.b));
                int light=c.r+2*c.g+c.b;
                int label = fullSilhouette
                    ? mask[(view.Height - 1 - y - y0) * maskHeight / view.Height * maskWidth +
                           (x + x0) * maskWidth / view.Width] : 0;
                bool hand = label == 3 || RgbdPoseRefiner.IsForegroundOccluder(c);
                bool foreground = fullSilhouette ? label == 1 || label == 2 : light >= 340 && hi - lo < 24;
                byte lb = hand ? (byte)2 : foreground ? (byte)1 : (byte)0;
                int idx=y*width+x;
                labels[idx]=lb;
                rawLabels[idx]=lb;
            }
            int best=0;
            for(int i=0;i<length;i++){
                if(labels[i]!=1)continue;
                labels[i]=0;queue[0]=i;int head=0,tail=1;bool edge=false;
                int minX=width,maxX=0,minY=height,maxY=0;
                while(head<tail){
                    int n=queue[head++],x=n%width,y=n/width;
                    minX=Mathf.Min(minX,x);maxX=Mathf.Max(maxX,x);minY=Mathf.Min(minY,y);maxY=Mathf.Max(maxY,y);
                    if(x==0||x==width-1||y==0||y==height-1)edge=true;
                    if(x>0)Add(n-1,ref tail);
                    if(x+1<width)Add(n+1,ref tail);
                    if(y>0)Add(n-width,ref tail);
                    if(y+1<height)Add(n+width,ref tail);
                }
                float sx=(maxX-minX+1)/spanX,sy=(maxY-minY+1)/spanY;
                if(edge||tail<=best||tail<.16f*spanX*spanY||sx<.72f||sx>1.24f||sy<.54f||sy>1.24f)continue;
                best=tail;Array.Fill(observed,float.NegativeInfinity);
                for(int j=0;j<tail;j++){
                    int n=queue[j];var px=new Vector2(x0+n%width,y0+n/width);
                    for(int a=0;a<Directions;a++)observed[a]=Mathf.Max(observed[a],Vector2.Dot(axes[a],px));
                }
            }
            if(best<=0)return false;
            Array.Clear(occluded,0,Directions);
            for(int y=0;y<height;y++)for(int x=0;x<width;x++){
                if(rawLabels[y*width+x]!=2)continue;
                var px=new Vector2(x0+x,y0+y);
                for(int a=0;a<Directions;a++){
                    float d=Vector2.Dot(axes[a],px);
                    if (d >= observed[a] - 3f && (px - projectedExtrema[a]).sqrMagnitude <= 9f * 9f)
                        occluded[a] = true;
                }
            }
            if (fullSilhouette)
                for (int a = 0; a < Directions; a++)
                    occluded[a] |= Mathf.Abs(projection[a] - observed[a]) > 12f;
            return VisibleDirections(occluded) >= 6;
        }

        static int VisibleDirections(bool[] occluded)
        {
            int count = 0;
            for (int i = 0; i < occluded.Length; i++)
                if (!occluded[i]) count++;
            return count;
        }

        void Add(int i,ref int tail)
        {
            if(labels[i]!=1)return;
            labels[i]=0;queue[tail++]=i;
        }
    }
}
