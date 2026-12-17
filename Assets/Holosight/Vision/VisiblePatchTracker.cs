using System;
using System;
using System.Collections.Generic;
using UnityEngine;

namespace Holosight.Vision
{
    // Sparse frame-to-frame RGB correspondences anchored to visible CAD points.
    // Previous depth is copied because the capture buffer is reused on the next frame.
    internal sealed class VisiblePatchTracker
    {
        const int Radius = 3;
        const int Pixels = (2 * Radius + 1) * (2 * Radius + 1);
        const int MaxMatches = 32;
        struct Landmark
        {
            public Vector3 Model;
            public Vector2 Pixel;
            public float Texture;
        }

        readonly List<Landmark> landmarks = new(256);
        readonly List<Landmark> matches = new(MaxMatches);
        readonly List<Vector2> picked = new(MaxMatches);
        RgbView previous;
        DepthFrame previousDepth;
        float[] ranges;
        Color32[] previousPixels;
        Matrix4x4 previousRig;
        Matrix4x4 previousDepthRig;

        public int Count => matches.Count;
        public bool Ready => previous.IsValid;

        internal void CopyMatches(List<(Vector3 model, Vector2 pixel)> dst)
        {
            dst.Clear();
            for (int i = 0; i < matches.Count; i++)
            {
                dst.Add((matches[i].Model, matches[i].Pixel));
            }
        }

        public void Begin() { matches.Clear(); landmarks.Clear(); picked.Clear(); }
        public void Remember(in RgbView image, in DepthFrame depth, RgbdTrackResult result)
        {
            if (!result.Accepted || !image.IsValid || !depth.IsValid)
            {
                previous = default;
                return;
            }
            if (previousPixels == null || previousPixels.Length != image.Pixels.Length)
                previousPixels = new Color32[image.Pixels.Length];
            Array.Copy(image.Pixels,previousPixels,previousPixels.Length);
            previous = new RgbView(image.Width,image.Height,image.Fx,image.Fy,image.Cx,image.Cy,image.ViewFromLeft,previousPixels);
            previousRig = Matrix4x4.TRS(result.Position, result.Rotation, Vector3.one);
            previousDepthRig = depth.DepthToRgb.inverse * previousRig;
            if (ranges == null || ranges.Length != depth.RangeMeters.Length) ranges = new float[depth.RangeMeters.Length];
            System.Array.Copy(depth.RangeMeters, ranges, ranges.Length);
            previousDepth = depth;
        }

        public void Consider(Vector3 model, Vector3 normal)
        {
            Vector3 p = previousRig.MultiplyPoint3x4(model);
            if (p.z < .08f || (normal != Vector3.zero && Vector3.Dot(previousRig.MultiplyVector(normal),p.normalized) > -.12f)) return;
            if (!DepthAgrees(model, previousDepthRig, previousDepth, ranges)) return;
            var uv = Project(p, previous);
            int x = Mathf.RoundToInt(uv.x), y = Mathf.RoundToInt(uv.y);
            if (!Inside(previous,x,y,Radius+1) || Hand(previous.Pixels[y*previous.Width+x])) return;
            float texture = Texture(previous,x,y);
            if (texture >= 48f) landmarks.Add(new Landmark {Model=model,Pixel=uv,Texture=texture});
        }

        public void Match(in RgbView current, in DepthFrame depth, in Matrix4x4 prediction)
        {
            if (!Ready || !depth.IsValid) return;
            landmarks.Sort((a,b)=>b.Texture.CompareTo(a.Texture));
            foreach (var a in landmarks)
            {
                if (picked.Exists(p=>(p-a.Pixel).sqrMagnitude < 11f*11f)) continue;
                picked.Add(a.Pixel);
                if (picked.Count > 42) break;
                Vector3 predictedPoint = prediction.MultiplyPoint3x4(a.Model);
                if (predictedPoint.z <= .08f) continue;
                var predicted = Project(predictedPoint, current);
                int px = Mathf.RoundToInt(a.Pixel.x), py = Mathf.RoundToInt(a.Pixel.y);
                bool tracked = Search(previous, px, py, current, predicted, 11, out Vector2 observed) &&
                    CheckBack(current, observed, a.Pixel, 4);
                if (!tracked && Search(previous, px, py, current, predicted, 35, out Vector2 coarse, 2, 3))
                    tracked = Search(previous, px, py, current, coarse, 5, out observed) &&
                        CheckBack(current, observed, a.Pixel, 6);
                if (!tracked) continue;
                // Transfer the original CAD point relative to the rounded template center.
                Vector2 templateOffset = a.Pixel - new Vector2(px, py);
                matches.Add(new Landmark {Model=a.Model,Pixel=observed + templateOffset});
                if (matches.Count>=MaxMatches) break;
            }
        }

        bool CheckBack(in RgbView current, Vector2 observed, Vector2 original, int radius) =>
            Search(current, Mathf.RoundToInt(observed.x), Mathf.RoundToInt(observed.y), previous, original, radius, out Vector2 back) &&
            (back - original).sqrMagnitude <= 4f;

        public float Evaluate(in RgbView view, in Matrix4x4 rig, out int inliers, out float span)
        {
            inliers=0; span=0;
            if (matches.Count<4) return 0f;
            Vector2 lo=new Vector2(float.PositiveInfinity,float.PositiveInfinity), hi=-lo;
            float error=0f;
            foreach(var a in matches)
            {
                Vector3 p=rig.MultiplyPoint3x4(a.Model);
                float delta=p.z>.08f?Vector2.Distance(Project(p,view),a.Pixel):14f;
                error+=Mathf.Min(24f,delta);
                if(delta>4.5f) continue;
                inliers++; lo=Vector2.Min(lo,a.Pixel);hi=Vector2.Max(hi,a.Pixel);
            }
            if(inliers>=2)span=Vector2.Distance(hi,lo);
            return error/matches.Count;
        }

        public bool Fit(in RgbView view, Vector3 initialPosition, Quaternion initialRotation,
            out Vector3 position, out Quaternion rotation)
        {
            position = initialPosition;
            rotation = initialRotation;
            if (Count < 5) return false;
            float start = Evaluate(view,Matrix4x4.TRS(position,rotation,Vector3.one),out _,out _);
            float best = start;
            for (int level = 0; level < 3; level++)
            {
                float move = level==0 ? .006f : level==1 ? .002f : .0008f;
                float angle = level==0 ? 9f : level==1 ? 3f : 1.2f;
                for (int axis = 0; axis < 6; axis++)
                {
                    Vector3 dir = axis%3==0 ? Vector3.right : axis%3==1 ? Vector3.up : Vector3.forward;
                    Vector3 from = position;Quaternion basis = rotation;
                    for (int sign=-1;sign<=1;sign+=2)
                    {
                        Vector3 trialPos = axis<3 ? from+sign*move*dir : from;
                        Quaternion trialRot = axis>=3 ? Quaternion.AngleAxis(sign*angle,dir)*basis : basis;
                        if (Quaternion.Angle(initialRotation,trialRot)>23f) continue;
                        float score = Evaluate(view,Matrix4x4.TRS(trialPos,trialRot,Vector3.one),out _,out _);
                        if (score>=best) continue;
                        position=trialPos;rotation=trialRot;best=score;
                    }
                }
            }
            Evaluate(view,Matrix4x4.TRS(position,rotation,Vector3.one),out int inliers,out float span);
            return inliers>=5 && span>=16f && best<3.8f && start-best>.18f;
        }

        static bool DepthAgrees(Vector3 model,in Matrix4x4 rig,in DepthFrame depth,float[] samples,float tolerance=.013f)
        {
            Vector3 p=rig.MultiplyPoint3x4(model);
            if(p.z<=.08f)return false;
            int u=Mathf.RoundToInt(p.x*depth.Fx/p.z+depth.Cx);
            int v=Mathf.RoundToInt(p.y*depth.Fy/p.z+depth.Cy);
            if((uint)u>=(uint)depth.Width || (uint)v>=(uint)depth.Height)return false;
            return Mathf.Abs(samples[v*depth.Width+u]-p.magnitude)<tolerance;
        }

        static Vector2 Project(Vector3 p,in RgbView v) =>
            new Vector2(p.x*v.Fx/p.z+v.Cx,p.y*v.Fy/p.z+v.Cy);
        static int Light(Color32 c) => (c.r+2*c.g+c.b)>>2;
        static bool Hand(Color32 c) => RgbdPoseRefiner.IsForegroundOccluder(c);
        static bool Inside(in RgbView v,int x,int y,int pad) =>
            x>=pad && y>=pad && x<v.Width-pad && y<v.Height-pad;
        static float Texture(in RgbView image,int x,int y)
        {
            int lo=255,hi=0,hand=0;
            for(int v=y-Radius;v<=y+Radius;v++)for(int u=x-Radius;u<=x+Radius;u++){
                var c=image.Pixels[v*image.Width+u];
                if(Hand(c))hand++;
                int light=Light(c);lo=Mathf.Min(lo,light);hi=Mathf.Max(hi,light);
            }
            return hand<=3?hi-lo:0f;
        }

        static bool Search(in RgbView from,int x,int y,in RgbView to,Vector2 around,int radius,out Vector2 winner,
            int sampleStep = 1, int scanStep = 1)
        {
            winner=default;
            int pad = Radius * sampleStep;
            if(!Inside(from,x,y,pad))return false;
            int cx=Mathf.RoundToInt(around.x),cy=Mathf.RoundToInt(around.y);
            if(!Inside(to,cx,cy,pad))return false;
            Span<int> patch=stackalloc int[Pixels];
            int n=0,sumA=0,sqA=0;
            for(int v=-Radius;v<=Radius;v++)for(int u=-Radius;u<=Radius;u++){
                int value=Light(from.Pixels[(y+v*sampleStep)*from.Width+x+u*sampleStep]);
                patch[n++]=value;sumA+=value;sqA+=value*value;
            }
            int va=Pixels*sqA-sumA*sumA;
            if(va<Pixels*Pixels*52)return false;
            float best=.83f;
            for(int by=Mathf.Max(pad,cy-radius);by<=Mathf.Min(to.Height-pad-1,cy+radius);by+=scanStep)
                for(int bx=Mathf.Max(pad,cx-radius);bx<=Mathf.Min(to.Width-pad-1,cx+radius);bx+=scanStep){
                    if(Hand(to.Pixels[by*to.Width+bx]))continue;
                    float corr = Correlation(to, bx, by, patch, sampleStep, sumA, va);
                    corr-=(sampleStep==1?.0027f:.0012f)*Mathf.Sqrt((bx-cx)*(bx-cx)+(by-cy)*(by-cy));
                    if(corr>best){best=corr;winner=new Vector2(bx,by);}
                }
            if (best <= .83f || Texture(to, (int)winner.x, (int)winner.y) < 35f) return false;
            int wx = (int)winner.x, wy = (int)winner.y;
            if (sampleStep == 1 && scanStep == 1 && Inside(to, wx, wy, Radius + 1))
            {
                float center = Correlation(to, wx, wy, patch, 1, sumA, va);
                winner.x += PeakOffset(Correlation(to, wx - 1, wy, patch, 1, sumA, va), center,
                    Correlation(to, wx + 1, wy, patch, 1, sumA, va));
                winner.y += PeakOffset(Correlation(to, wx, wy - 1, patch, 1, sumA, va), center,
                    Correlation(to, wx, wy + 1, patch, 1, sumA, va));
            }
            return true;
        }

        static float PeakOffset(float before, float center, float after)
        {
            float curvature = before + after - 2f * center;
            return curvature < -.02f ? Mathf.Clamp(.5f * (before - after) / curvature, -.5f, .5f) : 0f;
        }

        static float Correlation(in RgbView view, int cx, int cy, ReadOnlySpan<int> patch,
            int sampleStep, int sumA, int varianceA)
        {
            int i = 0, sumB = 0, squareB = 0, cross = 0;
            for (int dy = -Radius; dy <= Radius; dy++)
            for (int dx = -Radius; dx <= Radius; dx++)
            {
                int value = Light(view.Pixels[(cy + dy * sampleStep) * view.Width + cx + dx * sampleStep]);
                sumB += value;
                squareB += value * value;
                cross += value * patch[i++];
            }
            int varianceB = Pixels * squareB - sumB * sumB;
            return varianceB >= Pixels * Pixels * 41
                ? (Pixels * cross - sumA * sumB) / Mathf.Sqrt((float)varianceA * varianceB) : 0f;
        }
    }
}
