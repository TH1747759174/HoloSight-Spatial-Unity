using System;
using UnityEngine;

namespace Holosight.Vision
{
    // The existing CAD atlas stores 48x88 class patches normalized by principal axis
    // and spread. Compare both axis signs; the rail and controls break the symmetry.
    internal sealed partial class Hac016Orientation
    {
        const int W = JoyConImageMatcher.W, Rows = JoyConImageMatcher.H / 2;
        const float Pitch = JoyConImageMatcher.SamplePitch / 34f;
        readonly JoyConImageMatcher.View[] views;
        readonly ulong[] shapes, accents;
        readonly int[] area;
        readonly ulong[] occlusion = new ulong[Rows];
        readonly ulong[] mask = new ulong[Rows], dark = new ulong[Rows];
        readonly byte[] region = new byte[320 * 240];
        readonly int[] queue = new int[320 * 240];
        readonly int[] histogram = new int[32];
        readonly int[] red = new int[32], green = new int[32], blue = new int[32];
        Color32 background;
        int margin;

        internal Hac016Orientation(JoyConImageMatcher atlas)
        {
            views = atlas.ReferenceViews;
            shapes = new ulong[views.Length * Rows * 2];
            accents = new ulong[shapes.Length];
            area = new int[views.Length];
            for (int i = 0; i < views.Length; i++)
                for (int y = 0; y < Rows; y++)
                    for (int x = 0; x < W; x++)
                    {
                        var patch = views[i].patch;
                        int p = 2 * y * W + x;
                        bool a = patch[p] != 0 || patch[p + W] != 0;
                        bool d = patch[p] == 2 || patch[p + W] == 2;
                        if (a) area[i]++;
                        for (int flip = 0; flip < 2; flip++)
                        {
                            int k = (2 * i + flip) * Rows + (flip == 0 ? y : Rows - 1 - y);
                            ulong bit = 1UL << (flip == 0 ? x : W - 1 - x);
                            if (a) shapes[k] |= bit;
                            if (d) accents[k] |= bit;
                        }
                    }
        }

        // Portable popcount for the IL2CPP profile. Each scanline fits in one word.
        static int Count(ulong v)
        {
            v -= (v >> 1) & 0x5555555555555555UL;
            v = (v & 0x3333333333333333UL) + ((v >> 2) & 0x3333333333333333UL);
            return (int)(unchecked((((v + (v >> 4)) & 0x0F0F0F0F0F0F0F0FUL) * 0x0101010101010101UL)) >> 56);
        }

        static int Light(Color32 c) => (c.r + c.g * 2 + c.b) >> 2;
        byte Class(Color32 c)
        {
            int dr = c.r - background.r, dg = c.g - background.g, db = c.b - background.b;
            if (dr * dr + dg * dg + db * db <= margin || c.r - c.b > 17 || c.b - c.r > 46 ||
                Math.Abs(c.g - c.r) > 30) return 0;
            int light = Light(c);
            if (light < 101 && c.b - c.r > 22) return 0;
            return light < 101 ? (byte)2 : (byte)1;
        }

        void Add(int p, ref int end)
        {
            if (region[p] == 0) return;
            region[p] = 0;
            queue[end++] = p;
        }

        // A plain panel with a painted strip is particularly close to a rear
        // silhouette. A completely filled oriented rectangle has no shoulder,
        // stick, corner cut or finger notch. Check before accepting either route.
        bool FlatPanel(int n, double x, double y, float axis)
        {
            float co = Mathf.Cos(axis), si = Mathf.Sin(axis);
            float u0 = float.MaxValue, u1 = float.MinValue, v0 = float.MaxValue, v1 = float.MinValue;
            for (int i = 0; i < n; i++)
            {
                float dx = queue[i] % 320 - (float)x, dy = queue[i] / 320 - (float)y;
                float u = co * dx + si * dy, v = co * dy - si * dx;
                u0 = Mathf.Min(u0, u); u1 = Mathf.Max(u1, u);
                v0 = Mathf.Min(v0, v); v1 = Mathf.Max(v1, v);
            }
            return n > .974f * (1 + u1 - u0) * (1 + v1 - v0);
        }

        internal bool Match(in RgbView rgb, byte[] seg, int x0, int y0, int x1, int y1,
            bool hasPrior, Vector3 priorPosition, Quaternion prior, out Pose pose, out float cost, out bool panel)
        {
            pose = Pose.identity;
            panel = false;
            cost = 2f;
            if (rgb.Width != 640 || rgb.Height != 480 || seg.Length != 320 * 240) return false;
            int pad = Mathf.Clamp(Math.Max(x1 - x0, y1 - y0) / 2, 18, 62);
            int l = Math.Max(1, x0 - pad), r = Math.Min(318, x1 + pad);
            int b = Math.Max(1, 239 - y1 - pad), t = Math.Min(238, 239 - y0 + pad);
            var pixels = rgb.Pixels;
            Array.Clear(histogram, 0, histogram.Length);
            Array.Clear(red, 0, 32); Array.Clear(green, 0, 32); Array.Clear(blue, 0, 32);
            int bg = 0, peaks = 0, total = 0;
            for (int y = b; y <= t; y += 3)
                for (int x = l; x <= r; x += 3)
                {
                    if (x > l + 2 && x < r - 2 && y > b + 2 && y < t - 2) continue;
                    var color = pixels[1280 * y + x * 2];
                    int bin = Light(color) >> 3;
                    red[bin] += color.r; green[bin] += color.g; blue[bin] += color.b;
                    total++;
                    if (++histogram[bin] > peaks) { bg = bin; peaks = histogram[bin]; }
                }
            background = new Color32((byte)(red[bg] / peaks), (byte)(green[bg] / peaks), (byte)(blue[bg] / peaks), 255);
            margin = peaks > total * .85f ? 8 : 225;
            for (int y = b; y <= t; y++)
                for (int x = l; x <= r; x++)
                    region[y * 320 + x] = Class(pixels[1280 * y + x * 2]);

            double bestSupport = 0;
            float mx = 0, my = 0, angle = 0, spread = 0;
            for (int y = b; y <= t; y++)
                for (int x = l; x <= r; x++)
                {
                    if (region[y * 320 + x] == 0) continue;
                    int tail = 0, support = 0;
                    Add(y * 320 + x, ref tail);
                    double ax = 0, ay = 0, xx = 0, xy = 0, yy = 0;
                    for (int j = 0; j < tail; j++)
                    {
                        int p = queue[j], u = p % 320, v = p / 320;
                        byte cls = seg[(239 - v) * 320 + u];
                        if (cls == 1 || cls == 2) support++;
                        ax += u; ay += v; xx += u * u; xy += u * v; yy += v * v;
                        if (u > l) Add(p - 1, ref tail);
                        if (u < r) Add(p + 1, ref tail);
                        if (v > b) Add(p - 320, ref tail);
                        if (v < t) Add(p + 320, ref tail);
                    }
                    if (support <= bestSupport || support < 45 || tail < 130 || tail > 6800 || support < tail * .18) continue;
                    ax /= tail; ay /= tail; xx = xx / tail - ax * ax; xy = xy / tail - ax * ay; yy = yy / tail - ay * ay;
                    double delta = Math.Sqrt((xx - yy) * (xx - yy) + 4 * xy * xy);
                    if (delta < .35 * (xx + yy)) continue;
                    float s = (float)Math.Sqrt(.5 * (xx + yy + delta));
                    if (s < 9 || s > 41) continue;
                    mx = (float)ax * 2; my = (float)ay * 2; spread = s * 2;
                    angle = (float)(.5 * Math.Atan2(2 * xy, xx - yy) - Math.PI * .5);
                    bestSupport = support;
                    panel = FlatPanel(tail, ax, ay, angle);
                }
            if (panel) return false;
            float hidden = 0;
            if (bestSupport > 0)
                cost = Evaluate(rgb, hasPrior, prior, mx, my, angle, spread, out pose, out hidden);
            if (cost > .125f && Mathf.Abs(hidden) > .035f)
            {
                // Keep the visible end fixed when a hand occludes the opposite end.
                for (int n = 1; n <= 2; n++)
                {
                    float scale = spread * (1f + n * .14f);
                    float shift = Mathf.Sign(hidden) * (scale - spread) * 1.68f;
                    float e = Evaluate(rgb, hasPrior, prior, mx - Mathf.Sin(angle) * shift,
                        my + Mathf.Cos(angle) * shift, angle, scale, out var candidate, out _);
                    if (e + .015f < cost) { pose = candidate; cost = e + .015f; }
                }
            }
            if (hasPrior && cost > .12f && priorPosition.z > .16f && priorPosition.z < .60f)
            {
                // Partial silhouettes can shift the PCA centre towards the exposed end.
                // Compare the same live pixels around the reprojected last accepted centre.
                float px = rgb.Cx + rgb.Fx * priorPosition.x / priorPosition.z;
                float py = rgb.Cy + rgb.Fy * priorPosition.y / priorPosition.z;
                var axis = prior * Vector3.up;
                float expected = .029f * rgb.Fy / priorPosition.z;
                if ((bestSupport == 0 || Mathf.Abs(px - mx) + Mathf.Abs(py - my) < expected * 2.5f) &&
                    px >= l * 2 && px <= r * 2 && py >= b * 2 && py <= t * 2 && Mathf.Abs(axis.z) < .65f)
                {
                    float a = Mathf.Atan2(-axis.x, axis.y);
                    float span = expected * Mathf.Sqrt(1f - axis.z * axis.z);
                    // Search a small cross around the projected center. Only use live
                    // evidence for the direction; the depth comes from a new sample.
                    for (int k = 0; k < 5; k++)
                    {
                        float dx = k == 1 ? .17f : k == 2 ? -.17f : 0;
                        float dy = k == 3 ? .20f : k == 4 ? -.20f : 0;
                        float e = Evaluate(rgb, true, prior, px + dx * span, py + dy * span, a, span, out var candidate, out _);
                        if (e + .012f < cost && e < .196f && Quaternion.Angle(candidate.rotation, prior) < 36)
                        {
                            pose = candidate;
                            cost = Mathf.Max(.181f, e + .012f);
                        }
                        if (cost <= .181f) break;
                    }
                }
            }
            return cost <= .21f && pose.position.z >= .16f && pose.position.z <= .60f;
        }

        internal bool Reacquiring;

        float Evaluate(in RgbView rgb, bool hasPrior, Quaternion prior, float mx, float my,
            float angle, float spread, out Pose pose, out float hidden)
        {
            pose = Pose.identity;
            var pixels = rgb.Pixels;
            float cost = 2f;
            float co = Mathf.Cos(angle) * Pitch * spread, si = Mathf.Sin(angle) * Pitch * spread;
            int sides = 0, features = 0;
            int size = 0;
            for (int j = 0; j < Rows; j++)
            {
                float yy = j * 2 - 43f;
                float u = mx - 23.5f * co - yy * si, v = my - 23.5f * si + yy * co;
                ulong a = 0, d = 0, occ = 0;
                for (int i = 0; i < W; i++, u += co, v += si)
                {
                    int px = (int)(u + .5f), py = (int)(v + .5f);
                    if ((uint)px >= 640 || (uint)py >= 480) continue;
                    var color = pixels[py * 640 + px];
                    if ((color.r - color.b > 17 && color.r > color.g + 5) || (Light(color) < 101 && color.b - color.r > 22 && Math.Abs(Light(color) - Light(background)) > 12))
                    {
                        occ |= 1UL << i;
                        if (i >= 10 && i < 38) sides += j >= Rows / 2 ? 1 : -1;
                        continue;
                    }
                    byte part = Class(color);
                    if (part != 0) a |= 1UL << i;
                    if (part == 2) d |= 1UL << i;
                }
                mask[j] = a; dark[j] = d; size += Count(a); features += Count(d); occlusion[j] = occ;
            }
            hidden = sides / (float)(Rows * 28);
            if (features < 14 || size - features < 55 || features > .82f * size) return 2;
            float minArea = Mathf.Abs(hidden) > .04f ? .52f : .65f;
            int winner = -1;
            float best = 10f;
            for (int i = 0; i < views.Length * 2; i++)
            {
                int count = area[i / 2];
                if (size < count * minArea || size > count * 1.45f) continue;
                int diff = 0, feature = 0;
                for (int j = 0, k = i * Rows; j < Rows; j++, k++)
                {
                    diff += Count((shapes[k] ^ mask[j]) & ~occlusion[j]);
                    feature += Count((accents[k] ^ dark[j]) & ~occlusion[j]);
                }
                float error = (diff + 1.25f * feature) / (size + count);
                float score = error;
                if (hasPrior && score < best)
                {
                    float delta = Quaternion.Angle(prior, Orientation(i, angle));
                    // A fragment can bias nearby pitch/yaw bins. Once the full shape
                    // returns allow a better local view, preserving the opposite-side penalty.
                    float weight = Reacquiring ? Mathf.Lerp(.018f,.09f,Mathf.InverseLerp(25f,60f,delta)) : .09f;
                    score += weight * Mathf.Min(1f,delta/60f);
                }
                if (score < best) { best = score; cost = error; winner = i; }
            }
            if (winner < 0) return 2f;
            var view = views[winner / 2];
            float ratio = spread / view.scale;
            float roll = Roll(winner, angle);
            Vector3 offset = Quaternion.AngleAxis(roll, Vector3.forward) * (Vector3)view.offset * ratio;
            float z = JoyConImageMatcher.ReferenceDepth * rgb.Fy / (Targets.Hac016TargetProfile.WorkbenchScale * JoyConImageMatcher.Focal * ratio);
            pose = new Pose(new Vector3((mx - offset.x - rgb.Cx) * z / rgb.Fx,
                (my - offset.y - rgb.Cy) * z / rgb.Fy, z), Orientation(winner, angle));
            return cost;
        }

        float Roll(int i, float theta) => (theta - views[i / 2].angle) * Mathf.Rad2Deg + 180f * (i % 2);
        Quaternion Orientation(int i, float theta)
        {
            var v = views[i / 2];
            return RgbEdgeFit.Rotation(Roll(i, theta), v.yaw, v.pitch);
        }
    }
}
