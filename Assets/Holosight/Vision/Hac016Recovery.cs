using UnityEngine;
using System;

namespace Holosight.Vision
{
    internal sealed partial class Hac016Orientation
    {
        // One word per horizontal scanline. Unknown pixels must not vote as shell
        // or background. The centre and roll come from the last accepted pose.
        readonly ulong[] visible = new ulong[Rows + 8], shell = new ulong[Rows + 8], keys = new ulong[Rows + 8];
        readonly ulong[] selected = new ulong[Rows + 8];
        readonly int[] ranges = new int[96];
        const ulong Columns = (1UL << W) - 1;

        internal bool Recover(in RgbView rgb, in DepthFrame depth, Pose prior,
            out Pose pose, out float cost, out float covered, out bool blocked, out bool measuredZ)
        {
            pose = Pose.identity;
            cost = 2f;
            covered = 0;
            blocked = measuredZ = false;
            float z = prior.position.z;
            if (!(z >= .16f && z <= .6f) || rgb.Width != 640 || rgb.Height != 480) return false;
            Vector3 axis = prior.rotation * Vector3.up;
            if (Mathf.Abs(axis.z) > .76f) return false;
            float cx = rgb.Cx + prior.position.x * rgb.Fx / z;
            float cy = rgb.Cy + prior.position.y * rgb.Fy / z;
            if (cx < 12 || cx > 628 || cy < 12 || cy > 468) return false;
            float angle = Mathf.Atan2(-axis.x, axis.y);
            float span = .029f * rgb.Fy / z * Mathf.Sqrt(1 - axis.z * axis.z);
            float du = Mathf.Cos(angle) * Pitch * span, dv = Mathf.Sin(angle) * Pitch * span;
            // Estimate local background at the two sides, outside the projected body.
            Array.Clear(histogram, 0, 32);
            Array.Clear(red, 0, 32);
            Array.Clear(green, 0, 32);
            Array.Clear(blue, 0, 32);
            int bg = 0, peak = 0, n = 0;
            for (int y = -42; y <= 42; y += 3)
                for (int x = -28; x <= 28; x += 56)
                {
                    int u = (int)(cx + du * x - dv * y), v = (int)(cy + dv * x + du * y);
                    if ((uint)u >= 640 || (uint)v >= 480) continue;
                    Color32 c = rgb.Pixels[v * 640 + u];
                    int bin = Light(c) >> 3;
                    red[bin] += c.r; green[bin] += c.g; blue[bin] += c.b;
                    n++;
                    if (++histogram[bin] > peak) { peak = histogram[bin]; bg = bin; }
                }
            if (peak == 0) return false;
            background = new Color32((byte)(red[bg] / peak), (byte)(green[bg] / peak), (byte)(blue[bg] / peak), 255);
            margin = peak > n * .70f ? 8 : 150;
            // Skip dense comparison when there are no fingers or crossing dark
            // bands in the projected window. A uniform dark background is not a cuff.
            int cues = 0;
            for (int y = -32; y <= 32 && cues < 3; y += 4)
                for (int x = -10; x <= 10 && cues < 3; x += 2)
                {
                    int u = (int)(cx + du * x - dv * y), v = (int)(cy + dv * x + du * y);
                    if ((uint)u >= 640 || (uint)v >= 480) continue;
                    var color = rgb.Pixels[v * 640 + u];
                    if ((color.r - color.b > 17 && color.r - color.g > 4) ||
                        (Light(color) < 110 && (Math.Abs(color.r - background.r) > 2 ||
                         Math.Abs(color.g - background.g) > 2 || Math.Abs(color.b - background.b) > 2))) cues++;
                }
            if (cues < 3) return false;
            float best = .46f;
            int winner = -1, sx = 0, sy = 0;
            float bestAngle = angle;
            for (int pass = 0; pass < 3; pass++)
            {
                float trial = angle + (pass == 0 ? 0 : pass == 1 ? -.14f : .14f);
                du = Mathf.Cos(trial) * Pitch * span;
                dv = Mathf.Sin(trial) * Pitch * span;
                int hidden = 0;
                float prevBest = best;
                int white = 0;
                for (int j = 0; j < Rows + 8; j++)
                {
                    float yy = 2 * j - 51;
                    float x = cx - 31.5f * du - yy * dv, y = cy - 31.5f * dv + yy * du;
                    ulong known = 0, bright = 0, ink = 0, band = 0;
                    for (int i = 0; i < 64; i++, x += du, y += dv)
                    {
                        int u = (int)(x + .5f), v = (int)(y + .5f);
                        if ((uint)u >= 640 || (uint)v >= 480) continue;
                        Color32 c = rgb.Pixels[v * 640 + u];
                        int dr = c.r - background.r, dg = c.g - background.g, db = c.b - background.b;
                        bool contrast = dr * dr + dg * dg + db * db > 12;
                        if (Light(c) < 110 && contrast) band |= 1UL << i;
                        bool center = i >= 21 && i < 43 && j >= 9 && j < 43;
                        if ((c.r - c.b > 17 && c.r - c.g > 4) ||
                            (Light(c) < 108 && c.b - c.r > 20 && Math.Abs(Light(c) - Light(background)) > 10))
                        {
                            if (center) hidden++;
                            continue;
                        }
                        ulong bit = 1UL << i;
                        known |= bit;
                        byte label = Class(c);
                        if (label == 1) { bright |= bit; if (center) white++; }
                        else if (label == 2) ink |= bit;
                    }
                    // A wide dark band crossing the silhouette is a sleeve, not a rail.
                    if (Count(band) > 31 && (band & 0xFF000000000000FFUL) != 0)
                    {
                        if (j >= 9 && j < 43) hidden += Count(((known & band) >> 21) & 0x3fffffUL);
                        known &= ~band;
                        ink = 0;
                    }
                    visible[j] = known;
                    shell[j] = bright | ink;
                    keys[j] = ink;
                }

                if (pass == 0)
                {
                    covered = hidden / (22f * 34f);
                    if (covered < .055f) return false;
                    blocked = covered > .30f;
                    if (white < 34 || covered > .93f) return false;
                }
                // Only test views in the local angular neighbourhood. Search for a
                // translation of the surviving pieces, rather than their centre of mass.
                for (int i = 0; i < views.Length * 2; i++)
                {
                    float delta = Quaternion.Angle(prior.rotation, Orientation(i, trial));
                    if (delta > 44f) continue;
                    for (int dy = -3; dy <= 3; dy++)
                        for (int dx = -4; dx <= 4; dx += 2)
                        {
                            int mismatch = 0, overlap = 0, unmasked = 0;
                            for (int row = 0, k = i * Rows; row < Rows; row++, k++)
                            {
                                int j = row + 4 + dy, shift = 8 + dx;
                                ulong expected = shapes[k];
                                ulong known = (visible[j] >> shift) & Columns;
                                ulong seen = (shell[j] >> shift) & Columns;
                                ulong ink = keys[j] >> shift;
                                overlap += Count(expected & seen);
                                unmasked += Count(expected & known);
                                mismatch += Count((expected ^ seen) & known) + Count((accents[k] ^ ink) & known);
                            }
                            if (overlap < 54 || overlap < area[i / 2] * .13f || unmasked < 72) continue;
                            float e = mismatch / (2f * unmasked);
                            float score = e + .0015f * delta + .004f * (Math.Abs(dx) + Math.Abs(dy)) + (pass == 0 ? 0 : .012f);
                            if (score >= best) continue;
                            best = score;
                            cost = e;
                            winner = i; sx = dx; sy = dy; bestAngle = trial;
                        }
                }
                if (best < prevBest)
                    for (int j = 0; j < selected.Length; j++) selected[j] = shell[j] & ~keys[j];
                if (pass == 0 && best < .23f) break;
            }
            if (winner < 0 || cost > .327f) return false;
            angle = bestAngle;
            du = Mathf.Cos(angle) * Pitch * span;
            dv = Mathf.Sin(angle) * Pitch * span;
            var view = views[winner / 2];
            var rot = Orientation(winner, angle);
            float roll = Roll(winner, angle);
            var offset = Quaternion.AngleAxis(roll, Vector3.forward) * (Vector3)view.offset * (span / view.scale);
            // Reproject only matched, light shell pixels into the depth sensor.
            // The cuff is often much closer than the shell and must not set its Z.
            float newZ = z;
            if (depth.IsValid)
            {
                int count = 0;
                Array.Clear(ranges, 0, ranges.Length);
                var toDepth = depth.DepthToRgb.inverse;
                for (int j = 0; j < Rows; j += 2)
                {
                    int row = j + 4 + sy;
                    ulong hits = shapes[winner * Rows + j] & (selected[row] >> (8 + sx));
                    for (int i = 0; i < W; i += 3)
                    {
                        if ((hits & (1UL << i)) == 0) continue;
                        float x = i - 23.5f + sx, y = j * 2 - 43 + 2 * sy;
                        var p = toDepth.MultiplyPoint3x4(new Vector3((cx + x * du - y * dv - rgb.Cx) * z / rgb.Fx,
                            (cy + x * dv + y * du - rgb.Cy) * z / rgb.Fy, z));
                        if (p.z < .1f) continue;
                        int u = Mathf.RoundToInt(depth.Cx + depth.Fx * p.x / p.z);
                        int v = Mathf.RoundToInt(depth.Cy + depth.Fy * p.y / p.z);
                        if ((uint)u >= depth.Width || (uint)v >= depth.Height) continue;
                        float d = depth.RangeMeters[v * depth.Width + u];
                        if (!(d > .08f && d < 1f)) continue;
                        float sample = depth.DepthToRgb.MultiplyPoint3x4(p.normalized * d).z;
                        int bin = Mathf.RoundToInt((sample + .014f - z) * 1000f) + 48;
                        if ((uint)bin < 96) { ranges[bin]++; count++; }
                    }
                }
                if (count >= 6)
                {
                    int acc = 0, bin = 0;
                    for (; bin < 96; bin++) { acc += ranges[bin]; if (acc * 2 >= count) break; }
                    newZ += Mathf.Clamp((bin - 48) * .0006f, -.012f, .012f);
                    measuredZ = true;
                }
            }
            float rx = (cx + sx * du - 2 * sy * dv - offset.x - rgb.Cx) / rgb.Fx;
            float ry = (cy + sx * dv + 2 * sy * du - offset.y - rgb.Cy) / rgb.Fy;
            pose = new Pose(new Vector3(rx * newZ, ry * newZ, newZ), rot);
            return measuredZ || (cost < .22f && covered < .72f);
        }
    }
}
