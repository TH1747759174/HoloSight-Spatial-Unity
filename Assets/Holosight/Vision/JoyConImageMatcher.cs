using System;
using System.IO;
using UnityEngine;

namespace Holosight.Vision
{
    // The estimator receives image/depth samples and pose estimates, without references to the observed scene objects.
    // Templates and live captures use the same calibrated square RGB sensor.
    public sealed class JoyConImageMatcher
    {
        public const int Size = 256;
        internal const int W = 48, H = 88;
        const int Cells = W*H;
        internal const float SamplePitch = 1.64f;
        internal const float ReferenceDepth = .90f;
        public const float VerticalFov = 40f;
        public static readonly float Focal = Size * .5f / Mathf.Tan(VerticalFov * .5f * Mathf.Deg2Rad);

        struct Region
        {
            public Vector2 center;
            public float angle, scale;
            public int area;
        }
        internal sealed class View
        {
            public float yaw,pitch;
            public Vector2 offset;
            public float angle, scale;
            public int area;
            public byte[] patch;
            public RgbEdgeFit.Edge[] edges;
        }
        public struct Estimate
        {
            public Vector3 position;
            public Quaternion rotation;
            public float mismatch;
        }
        readonly byte[] classes = new byte[Size*Size], secondaryClasses = new byte[Size*Size];
        readonly int[] queue = new int[Size*Size];
        readonly bool[] visited = new bool[Size*Size];
        readonly byte[] sample = new byte[Cells];
        View[] bank;
        internal View[] ReferenceViews => bank;
        readonly RgbEdgeFit edgeFit=new();
        readonly CadAppearanceCheck verifier=new();
        internal CadAppearanceCheck Verifier => verifier;
        public float EdgeError {get; private set;}
        public float BestMismatch {get;private set;}
        readonly View[] candidates=new View[3];
        readonly Region[] candidateRegions=new Region[3];
        readonly float[] candidateAngles=new float[3],costs=new float[3];

        // Ordinary RGB brightness bands preserve the warm-white shell, black keys/rail and grey printing.
        public static byte Bucket(Color32 c)
        {
            int light=(c.r+2*c.g+c.b)/4;
            if(light>=230 && Math.Max(c.r,Math.Max(c.g,c.b))-Math.Min(c.r,Math.Min(c.g,c.b))<35)return 1;
            if(light<76)return 2;
            return (byte)(light>=172 ? 3 : 0);
        }
        void Prepare(Color32[] rgb)
        {
            if(rgb.Length!=classes.Length)throw new ArgumentException("Unexpected camera dimensions");
            for(int i=0;i<rgb.Length;i++) classes[i]=Bucket(rgb[i]);
            Array.Clear(visited,0,visited.Length);
        }
        bool NextRegion(ref int cursor,out Region region)
        {
            region=default;
            for(;cursor<classes.Length;cursor++)
            {
                if(classes[cursor]==0 || visited[cursor]) continue;
                int start=0,end=1;queue[0]=cursor;visited[cursor]=true;
                double x=0,y=0,xx=0,xy=0,yy=0;
                while(start<end)
                {
                    int p=queue[start++],u=p%Size,v=p/Size;
                    x+=u;y+=v;xx+=u*u;xy+=u*v;yy+=v*v;
                    if(u>0) Enqueue(p-1,ref end);
                    if(u<Size-1) Enqueue(p+1,ref end);
                    if(v>0) Enqueue(p-Size,ref end);
                    if(v<Size-1) Enqueue(p+Size,ref end);
                }
                if(end<55) continue;
                x/=end;y/=end;xx=xx/end-x*x;xy=xy/end-x*y;yy=yy/end-y*y;
                double delta=Math.Sqrt((xx-yy)*(xx-yy)+4*xy*xy);
                float spread=(float)Math.Sqrt((xx+yy+delta)*.5);
                if(spread<15 || spread>68)continue;
                region=new Region{center=new Vector2((float)x,(float)y),area=end,
                    angle=(float)(.5*Math.Atan2(2*xy,xx-yy)-Math.PI*.5),scale=spread};
                ++cursor;return true;
            }
            return false;
        }
        void Enqueue(int p,ref int end)
        {
            if(visited[p]||classes[p]==0)return;
            visited[p]=true;queue[end++]=p;
        }
        void Patch(Region r)
        {
            // Normalize scale and in-plane rotation before comparing the two face hypotheses.
            float step=SamplePitch*r.scale/34f;
            float cos=Mathf.Cos(r.angle)*step,sin=Mathf.Sin(r.angle)*step;
            int k=0;
            for(int y=0;y<H;y++)
                for(int x=0;x<W;x++)
                {
                    float dx=x-(W-1)*.5f,dy=y-(H-1)*.5f;
                    int u=Mathf.RoundToInt(r.center.x+cos*dx-sin*dy);
                    int v=Mathf.RoundToInt(r.center.y+sin*dx+cos*dy);
                    sample[k++]=(u>=0&&v>=0&&u<Size&&v<Size)?classes[v*Size+u]:(byte)0;
                }
        }

        // Called by the Editor baker on an independent reference assembled from fixed CAD assets.
        public void WriteView(BinaryWriter stream,Color32[] rgb,float yaw,float pitch)
        {
            Prepare(rgb);int cursor=0;Region best=default;
            while(NextRegion(ref cursor,out var r))if(r.area>best.area)best=r;
            if(best.area==0)throw new InvalidDataException("Reference has no controller silhouette at "+yaw);
            Patch(best);
            stream.Write(yaw);stream.Write(pitch);stream.Write(best.center.x-(Size-1)*.5f);
            stream.Write(best.center.y-(Size-1)*.5f);stream.Write(best.angle);
            stream.Write(best.scale);stream.Write(best.area);stream.Write(sample);
        }
        public void Load(byte[] bytes)
        {
            using var reader=new BinaryReader(new MemoryStream(bytes,false));
            int count=reader.ReadInt32();bank=new View[count];
            for(int i=0;i<count;i++){
                var view=new View{yaw=reader.ReadSingle(),pitch=reader.ReadSingle(),
                offset=new Vector2(reader.ReadSingle(),reader.ReadSingle()),angle=reader.ReadSingle(),
                scale=reader.ReadSingle(),area=reader.ReadInt32(),patch=reader.ReadBytes(Cells)};
                view.edges=new RgbEdgeFit.Edge[reader.ReadInt32()];
                for(int j=0;j<view.edges.Length;j++)view.edges[j]=new RgbEdgeFit.Edge{point=new Vector3(reader.ReadSingle(),reader.ReadSingle(),reader.ReadSingle()),kind=reader.ReadByte()};
                bank[i]=view;
            }
            verifier.Load(reader);
        }

        public bool EstimatePose(Color32[] rgb,out Estimate pose,Color32[] secondary=null)
        {
            return EstimatePoseCore(rgb,out pose,secondary,default,null,out _);
        }

        #if UNITY_EDITOR
        // For calibrated offline replay only. RGB-D must independently verify this proposal.
        public bool ProposeReplayPose(Color32[] rgb,out Estimate pose,out bool weak)
        {
            if(EstimatePose(rgb,out pose)){
                weak=false;
                return true;
            }
            weak=true;
            int winner=0;
            for(int i=1;i<costs.Length;i++)if(costs[i]<costs[winner])winner=i;
            if(costs[winner]>.62f)return false;
            var view=candidates[winner];
            var region=candidateRegions[winner];
            float roll=candidateAngles[winner];
            pose=new Estimate{
                position=CandidatePosition(view,region,roll),
                rotation=RgbEdgeFit.Rotation(roll,view.yaw,view.pitch),mismatch=costs[winner]};
            return true;
        }
        #endif

        static Vector3 CandidatePosition(View view,Region region,float roll)
        {
            float ratio=region.scale/view.scale;
            var offset=Quaternion.AngleAxis(roll,Vector3.forward)*(Vector3)view.offset*ratio;
            float z=ReferenceDepth/ratio;
            return new Vector3((region.center.x-offset.x-(Size-1)*.5f)*z/Focal,
                (region.center.y-offset.y-(Size-1)*.5f)*z/Focal,z);
        }

        public bool EstimatePose(
            Color32[] rgb,
            out Estimate pose,
            Color32[] secondary,
            in DepthFrame depth,
            DepthPoseRefiner depthRefiner,
            out DepthPoseRefiner.DepthFitResult depthFit)
        {
            return EstimatePoseCore(rgb,out pose,secondary,depth,depthRefiner,out depthFit);
        }

        internal bool TrackNear(Color32[] rgb, Color32[] secondary, in DepthFrame depth, DepthPoseRefiner refiner,
            Vector3 position, Quaternion rotation, out Estimate estimate, out DepthPoseRefiner.DepthFitResult depthFit)
        {
            estimate=default;depthFit=default;
            // Invert the Rz * Rx * Ry convention used by the atlas. The atlas edges represent
            // visible surfaces, so choose their view from the last estimate, not the detector.
            // Unity evaluates this Euler pair as Ry * Rx before the explicit Rz.
            Vector3 rightAxis=rotation*Vector3.right;
            float roll=Mathf.Atan2(rightAxis.y,rightAxis.x)*Mathf.Rad2Deg;
            float yaw=Mathf.Asin(Mathf.Clamp(-rightAxis.z,-1f,1f))*Mathf.Rad2Deg;
            Vector3 up=Quaternion.Inverse(RgbEdgeFit.Rotation(roll,yaw,0))*rotation*Vector3.up;
            float pitch=Mathf.Atan2(up.z,up.y)*Mathf.Rad2Deg;
            if(Mathf.Abs(pitch)>90f){
                roll+=180f;yaw=180f-yaw;
                up=Quaternion.Inverse(RgbEdgeFit.Rotation(roll,yaw,0))*rotation*Vector3.up;
                pitch=Mathf.Atan2(up.z,up.y)*Mathf.Rad2Deg;
            }
            if(Mathf.Abs(pitch)>44f)return false;
            View view=null;float difference=float.PositiveInfinity;
            foreach(var candidate in bank){
                float value=Mathf.Abs(Mathf.DeltaAngle(yaw,candidate.yaw))+Mathf.Abs(pitch-candidate.pitch);
                if(value<difference){view=candidate;difference=value;}
            }
            if(view==null)return false;
            Prepare(rgb);
            for(int i=0;i<classes.Length;i++)secondaryClasses[i]=Bucket(secondary[i]);
            edgeFit.Measure(classes,secondaryClasses);
            float edge=edgeFit.Refine(view.edges,ref position,ref roll,ref yaw,ref pitch,local:true);
            View updated=null;float bestDiff=float.PositiveInfinity;
            foreach(var candidate in bank){
                float value=Mathf.Abs(Mathf.DeltaAngle(yaw,candidate.yaw))+Mathf.Abs(pitch-candidate.pitch);
                if(value<bestDiff){updated=candidate;bestDiff=value;}
            }
            if(updated!=null && updated!=view){
                Vector3 uPos=position;float uRoll=roll,uYaw=yaw,uPitch=pitch;
                float uEdge=edgeFit.Refine(updated.edges,ref uPos,ref uRoll,ref uYaw,ref uPitch,local:true);
                if(uEdge<edge){position=uPos;roll=uRoll;yaw=uYaw;pitch=uPitch;edge=uEdge;}
            }
            if(edge>3.6f)return false;
            rotation=RgbEdgeFit.Rotation(roll,yaw,pitch);
            float left=verifier.Error(classes,position,rotation);
            float right=verifier.Error(secondaryClasses,position,rotation,true);
            float facing=Mathf.Abs(Vector3.Dot(rotation*Vector3.forward,position.normalized));
            float leftLimit=facing<.55f?.16f:.12f;
            float blendLimit=facing<.55f?.18f:.15f;
            if(left>leftLimit || (.65f*left+.35f*Mathf.Min(right,.22f))>blendLimit)return false;
            if(depth.IsValid){
                depthFit=refiner.RefineLocal6DoF(depth,position,rotation,maxAdjustmentMeters:.018f);
                if(!depthFit.Accepted)return false;
                position=depthFit.Position;
                if(Quaternion.Angle(rotation,depthFit.Rotation)>0.05f){
                    float dLeft=verifier.Error(classes,position,depthFit.Rotation);
                    float dRight=verifier.Error(secondaryClasses,position,depthFit.Rotation,true);
                    if(dLeft<=leftLimit && (.65f*dLeft+.35f*Mathf.Min(dRight,.22f))<=blendLimit){
                        rotation=depthFit.Rotation;
                    }
                }
            }
            EdgeError=edge;BestMismatch=left;
            estimate=new Estimate{position=position,rotation=rotation,mismatch=left};
            return true;
        }

        // Independent full-object RGB check of a proposed display adjustment.
        // The just-completed RGB solve has already classified both images.
        internal bool ImprovesDisplayPose(Vector3 position,Quaternion rotation,Vector3 proposed,Quaternion proposedRotation)
        {
            float oldLeft=verifier.Error(classes,position,rotation);
            float oldRight=verifier.Error(secondaryClasses,position,rotation,true);
            float newLeft=verifier.Error(classes,proposed,proposedRotation);
            float newRight=verifier.Error(secondaryClasses,proposed,proposedRotation,true);
            if (float.IsInfinity(newLeft) || float.IsInfinity(newRight)) return false;
            if (newLeft>oldLeft+.012f || newRight>oldRight+.012f) return false;
            return (newLeft+newRight)<(Mathf.Min(.25f,oldLeft)+Mathf.Min(.25f,oldRight))-.012f;
        }

        bool EstimatePoseCore(
            Color32[] rgb,
            out Estimate pose,
            Color32[] secondary,
            in DepthFrame depth,
            DepthPoseRefiner depthRefiner,
            out DepthPoseRefiner.DepthFitResult depthFit)
        {
            Prepare(rgb);int cursor=0;pose=default;depthFit=default;
            Array.Fill(costs,float.PositiveInfinity);
            while(NextRegion(ref cursor,out var r))
            {
                Patch(r);
                foreach(var view in bank)
                {
                    float ratio=r.scale/view.scale;
                    if(ratio<.68f||ratio>1.48f)continue;
                    float fill=r.area/(view.area*ratio*ratio);
                    if(fill<.68f||fill>1.42f)continue;
                    for(int reverse=0;reverse<=1;reverse++)
                    {
                        int diff=0,count=0,featureDiff=0,featureCount=0;
                        for(int k=0;k<Cells;k+=2){
                            byte predicted=view.patch[k],seen=sample[reverse==0?k:Cells-1-k];
                            if(predicted==0 && seen==0)continue;
                            ++count;if(seen!=predicted)++diff;
                            if(predicted>=2||seen>=2){++featureCount;if(seen!=predicted)++featureDiff;}
                        }
                        float cost=.65f*diff/Math.Max(1,count)+.27f*featureDiff/Math.Max(1,featureCount)
                            +.08f*Mathf.Abs(1-fill);
                        int group=view.pitch<0?1:view.pitch>0?2:0;
                        if(cost>=costs[group])continue;
                        costs[group]=cost;candidates[group]=view;candidateRegions[group]=r;
                        candidateAngles[group]=(r.angle-view.angle+reverse*Mathf.PI)*Mathf.Rad2Deg;
                    }
                }
            }
            int winner=0;
            for(int i=1;i<costs.Length;i++)if(costs[i]<costs[winner])winner=i;
            BestMismatch=costs[winner];
            EdgeError=float.PositiveInfinity;
            if(BestMismatch>.43f)return false;
            if(secondary!=null){
                if(secondary.Length!=classes.Length)throw new ArgumentException("Unexpected stereo dimensions");
                for(int i=0;i<secondary.Length;i++)secondaryClasses[i]=Bucket(secondary[i]);
            }
            edgeFit.Measure(classes,secondary!=null?secondaryClasses:null);
            var solution=default(Estimate);
            var bestFit=default(DepthPoseRefiner.DepthFitResult);
            bool useDepth=depthRefiner!=null && depth.IsValid;
            float best=float.PositiveInfinity;
            float fittedPitch=0;
            DepthFrame activeDepth=depth;
            void Try(View view,int group,bool allowPitch=true)
            {
                var r=candidateRegions[group];float roll=candidateAngles[group];
                var position=CandidatePosition(view,r,roll);
                float yaw=view.yaw,pitch=view.pitch;
                float edge=edgeFit.Refine(view.edges,ref position,ref roll,ref yaw,ref pitch,allowPitch);
                if(edge>=5)return;
                var rotation=RgbEdgeFit.Rotation(roll,yaw,pitch);
                float cost=verifier.Error(classes,position,rotation);
                if(float.IsPositiveInfinity(cost))return;
                if(secondary!=null){
                    float second=verifier.Error(secondaryClasses,position,rotation,true);
                    // Allow natural stereo self-occlusion, while preferring poses that agree with both images.
                    cost=.58f*cost+.42f*Mathf.Min(second,.25f);
                }
                cost+=.010f*edge+.00085f*Mathf.Abs(pitch);
                if(cost>=best)return;
                DepthPoseRefiner.DepthFitResult fit=default;
                if(useDepth){
                    fit=depthRefiner.Refine(activeDepth,position,rotation);
                    if(!fit.Accepted)return;
                    position=fit.Position;
                    rotation=fit.Rotation;
                    cost+=.35f*fit.EmptyRejectionRatio+2.5f*fit.MedianResidualMeters;
                    if(cost>=best)return;
                }
                best=cost;EdgeError=edge;fittedPitch=pitch;bestFit=fit;
                solution=new Estimate{position=position,rotation=rotation,mismatch=costs[group]};
            }
            // Verify the common flat view first when its appearance is competitive.
            int first=costs[0]<BestMismatch+.055f?0:winner;
            Try(candidates[first],first);
            if(best>.074f || first!=0 || Mathf.Abs(fittedPitch)>5){
                for(int i=0;i<costs.Length;i++)
                    if(i!=first && costs[i]<Mathf.Min(.43f,BestMismatch+.12f))Try(candidates[i],i);
            }
            if(costs[0]<.43f && best>.06f && Mathf.Abs(fittedPitch)>4)Try(candidates[0],0,false);
            if(float.IsPositiveInfinity(best)){
                for(int i=0;i<costs.Length;i++){
                    if(costs[i]>.43f)continue;
                    var view=candidates[i];int idx=Array.IndexOf(bank,view);
                    for(int offset=-1;offset<=1;offset+=2){
                        var neighbor=bank[(idx+offset+bank.Length)%bank.Length];
                        if(neighbor.pitch==view.pitch && Mathf.Abs(Mathf.DeltaAngle(neighbor.yaw,view.yaw))<=11)Try(neighbor,i);
                    }
                }
            }
            if(!float.IsPositiveInfinity(best)){
                pose=solution;
                depthFit=bestFit;
                return true;
            }
            return false;
        }
    }
}
