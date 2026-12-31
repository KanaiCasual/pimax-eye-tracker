// Eye tracking engine, the live view's overlays on the model's input image: where the image shows the pupil (The app's dark-blob search
// and confidence, grown from Dream Air Eye Tracking's eyetrack/pupil.py measure_pupil, Copyright (C) 2026 Venti FBT LLC, used with the
// copyright holder's permission; see ATTRIBUTION.txt; pupil.py's own search is kept as EyePupil.Measure), the model's gaze as an arrow and its openness as lid lines, and an
// occlusion-sensitivity heatmap (which parts of the image move the model's answer). The model does not locate eye parts: it maps
// the image straight to angles.
// The blur, threshold, opening and connected components reproduce OpenCV's for 8-bit images (GaussianBlur 5×5 with sigma 0 is the
// bit-exact [1 4 6 4 1]/16 kernel, BORDER_REFLECT_101; threshold floors the level; MORPH_OPEN ignores the border; 8-connectivity).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace DreamAirEye.Eye
{
    /// <summary>A pupil found in an image: its diameter and centre in pixels, how sure the finder is, and the cues that say so.</summary>
    public struct EyePupilFix
    {
        /// <summary>The diameter of the circle of the blob's area; the centre in pixel indices (pixel (0, 0)'s centre is (0, 0)).</summary>
        public double Diameter, X, Y;
        /// <summary>0..1, <see cref="EyePupil.Confidence"/> of the cues below; show the pupil only when <see cref="Confident"/>. 0 for <see cref="EyePupil.Measure"/>.</summary>
        public double Confidence;
        /// <summary>
        /// The cues: the blob's area in pixels; its circularity (how well the ellipse of its moments covers it: overlap over union, 1 for
        /// a clean disc or ellipse, low for lash strands and ragged shadows); its contrast against the ring around it (the iris, grey
        /// levels); the share of its surround (1.3 to 2.2 times its ellipse) as dark as the blob (lashes, the dark housing); the
        /// surround's texture (mean |dx| + |dy|: lash strands are busy, the iris is smooth); the nearest glint (a pixel of 200 or more)
        /// in radii, for information only (glints are filled in before the search, so one on the pupil no longer cuts it).
        /// </summary>
        public double Area, Circularity, Contrast, DarkSurround, Texture, GlintDistance;
        /// <summary>The blob's ellipse (from its moments): the minor over the major axis, 1 for a circle; a pupil seen from the side is narrower.</summary>
        public double Elongation;
        public bool Confident => Confidence >= EyePupil.ConfidentAt;
    }

    /// <summary>
    /// Pupil finding in the IR eye image (<see cref="Find"/>): glints filled in, then dark compact blobs under three levels over the
    /// darkest pixels, each scored on its shape, its contrast and how clear of lashes it is. <see cref="Measure"/> is pupil.py's own
    /// search, kept to check the port against it.
    /// </summary>
    public static class EyePupil
    {
        /// <summary>
        /// A pupil this confident is shown. Measured on the model input of three of the user's recordings (every 4th frame of the open-eye
        /// prompts; the installed model's own pupil output, visible above 0.9, as the reference): confident in 94 to 99 % of the frames
        /// where the model sees the pupil (the 160/320 px area limit and the glint rule of before: 28 to 34 %), median 1.7 to 2.9 px
        /// from the model's pupil at 112 (about the model's own error); on none of the closed-eye frames (closed and closed_tight
        /// prompts where the model's openness is under 0.15).
        /// </summary>
        public const double ConfidentAt = 0.5;
        /// <summary>
        /// Areas, as a share of the image, up to which a blob is pupil-sized, and from which it is too big (600 and 1000 px at 112²: the
        /// user's pupils reach 450 px, about 24 px across, in the dark headset; the old 160/320 px limits turned most of them down).
        /// </summary>
        public const double AreaFull = 600.0 / (112 * 112), AreaNone = 1000.0 / (112 * 112);
        /// <summary>The glint level, and the texture above which the surround is lashes.</summary>
        public const int GlintLevel = 200;
        public const double TextureFull = 22, TextureNone = 28;
        /// <summary>Narrower blobs than this (minor over major axis) are lash strands or lid creases, not a pupil (one seen from the side is about 0.4).</summary>
        public const double MinElongation = 0.3;

        static readonly int[] K = { 1, 4, 6, 4, 1 };

        static int Reflect101(int i, int n) { if (n == 1) return 0; while (i < 0 || i >= n) i = i < 0 ? -i : 2 * n - 2 - i; return i; }

        /// <summary>cv2.GaussianBlur(gray, (5, 5), 0) for 8-bit: (Σ src·[1 4 6 4 1]ᵀ[1 4 6 4 1] + 128) >> 8, borders reflected (101).</summary>
        public static byte[] Blur5(byte[] src, int w, int h)
        {
            var rows = new int[w * h];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int s = 0;
                    if (x >= 2 && x < w - 2) { int o = y * w + x; s = src[o - 2] + 4 * src[o - 1] + 6 * src[o] + 4 * src[o + 1] + src[o + 2]; }
                    else for (int k = -2; k <= 2; k++) s += K[k + 2] * src[y * w + Reflect101(x + k, w)];
                    rows[y * w + x] = s;
                }
            var dst = new byte[w * h];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int s = 0;
                    if (y >= 2 && y < h - 2) { int o = y * w + x; s = rows[o - 2 * w] + 4 * rows[o - w] + 6 * rows[o] + 4 * rows[o + w] + rows[o + 2 * w]; }
                    else for (int k = -2; k <= 2; k++) s += K[k + 2] * rows[Reflect101(y + k, h) * w + x];
                    dst[y * w + x] = (byte)Math.Min(255, (s + 128) >> 8);
                }
            return dst;
        }

        /// <summary>numpy.percentile (linear) of 8-bit values, from their histogram.</summary>
        static double Percentile(byte[] v, double q)
        {
            var hist = new int[256];
            foreach (var px in v) hist[px]++;
            double pos = q / 100.0 * (v.Length - 1);
            long lo = (long)Math.Floor(pos), hi = Math.Min(lo + 1, v.Length - 1);
            int At(long rank) { long c = 0; for (int i = 0; i < 256; i++) { c += hist[i]; if (rank < c) return i; } return 255; }
            double a = At(lo), b = At(hi), f = pos - lo;
            return f >= 0.5 ? b - (b - a) * (1 - f) : a + (b - a) * f;
        }

        /// <summary>3×3 erosion (min) or dilation (max), pixels outside the image ignored (OpenCV's default morphology border).</summary>
        static byte[] Morph3(byte[] m, int w, int h, bool erode)
        {
            var o = new byte[m.Length];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int v = erode ? 255 : 0;
                    for (int dy = -1; dy <= 1; dy++)
                    {
                        int yy = y + dy; if (yy < 0 || yy >= h) continue;
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int xx = x + dx; if (xx < 0 || xx >= w) continue;
                            int p = m[yy * w + xx];
                            v = erode ? Math.Min(v, p) : Math.Max(v, p);
                        }
                    }
                    o[y * w + x] = (byte)v;
                }
            return o;
        }

        internal static double Ramp(double v, double zero, double one) => Math.Max(0, Math.Min(1, (v - zero) / (one - zero)));

        /// <summary>
        /// The image with its glints filled in: every patch of pixels of <see cref="GlintLevel"/> or more up to 0.6 % of the image
        /// (75 px at 112², larger bright areas are skin), grown by a pixel for its halo, is filled from its edge inwards with the mean
        /// of the pixels around it. A glint on the pupil becomes pupil, one on its edge leaves a blurred edge instead of a notch. The
        /// image itself when it has none.
        /// </summary>
        public static byte[] FillGlints(byte[] gray, int w, int h)
        {
            int n = w * h, maxPatch = Math.Max(4, (int)(0.006 * n));
            byte[] hole = null;
            var seen = new bool[n];
            var stack = new Stack<int>();
            var patch = new List<int>();
            for (int start = 0; start < n; start++)
            {
                if (seen[start] || gray[start] < GlintLevel) continue;
                patch.Clear(); seen[start] = true; stack.Push(start);
                while (stack.Count > 0)
                {
                    int p = stack.Pop(); patch.Add(p);
                    int px = p % w, py = p / w;
                    for (int dy = -1; dy <= 1; dy++)
                    {
                        int yy = py + dy; if (yy < 0 || yy >= h) continue;
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int xx = px + dx; if (xx < 0 || xx >= w) continue;
                            int q = yy * w + xx;
                            if (!seen[q] && gray[q] >= GlintLevel) { seen[q] = true; stack.Push(q); }
                        }
                    }
                }
                if (patch.Count > maxPatch) continue;
                if (hole == null) hole = new byte[n];
                foreach (int p in patch)
                {
                    int px = p % w, py = p / w;
                    for (int yy = Math.Max(0, py - 1); yy <= Math.Min(h - 1, py + 1); yy++)
                        for (int xx = Math.Max(0, px - 1); xx <= Math.Min(w - 1, px + 1); xx++) hole[yy * w + xx] = 1;
                }
            }
            if (hole == null) return gray;
            var dst = (byte[])gray.Clone();
            var todo = new List<int>();
            for (int i = 0; i < n; i++) if (hole[i] != 0) todo.Add(i);
            var fill = new List<KeyValuePair<int, byte>>();
            while (todo.Count > 0)
            {
                fill.Clear();
                foreach (int p in todo)
                {
                    int px = p % w, py = p / w, s = 0, k = 0;
                    for (int yy = Math.Max(0, py - 1); yy <= Math.Min(h - 1, py + 1); yy++)
                        for (int xx = Math.Max(0, px - 1); xx <= Math.Min(w - 1, px + 1); xx++)
                            if (hole[yy * w + xx] == 0) { s += dst[yy * w + xx]; k++; }
                    if (k > 0) fill.Add(new KeyValuePair<int, byte>(p, (byte)((s + k / 2) / k)));
                }
                if (fill.Count == 0) break; // a whole image of glint: nothing to fill from
                foreach (var f in fill) { dst[f.Key] = f.Value; hole[f.Key] = 0; }
                todo.RemoveAll(p => hole[p] == 0);
            }
            return dst;
        }

        /// <summary>
        /// How sure a blob is the pupil, 0..1, from its cues (each a 0..1 ramp, multiplied): pupil-sized (area up to <see cref="AreaFull"/>
        /// of the image, none from <see cref="AreaNone"/>); round or a clean ellipse (circularity <see cref="CircNone"/> to
        /// <see cref="CircFull"/>); dark against the iris (contrast <see cref="ContrastNone"/> to <see cref="ContrastFull"/>); clear of
        /// lashes (the lesser of: a dark surround share <see cref="DarkNone"/> to <see cref="DarkFull"/>, a texture <see cref="TextureNone"/>
        /// to <see cref="TextureFull"/>). The ramps were chosen on the recordings' candidates: blobs on the model's pupil have circularity
        /// 0.78 or more, contrast 24 or more and a dark surround under 0.07 (95 %); the others (lashes, the housing, glint shadows) have
        /// a median contrast of 15 and dark surround of 0.09.
        /// </summary>
        public static double Confidence(EyePupilFix f, int w, int h) =>
            Ramp(f.Area, AreaNone * w * h, AreaFull * w * h) * Ramp(f.Circularity, CircNone, CircFull) * Ramp(f.Contrast, ContrastNone, ContrastFull)
            * Math.Min(Ramp(f.DarkSurround, DarkNone, DarkFull), Ramp(f.Texture, TextureNone, TextureFull));

        public const double CircNone = 0.6, CircFull = 0.75, ContrastNone = 12, ContrastFull = 24, DarkNone = 0.2, DarkFull = 0.05;

        /// <summary>
        /// The search: glints filled in (<see cref="FillGlints"/>), blurred (5×5), then at each level (the darkest 0.5 % + 12, 20, 30) the
        /// blobs (after a 3×3 opening, 8-connected) of 25 px to 10 % of the image, off the edge, no narrower than <see cref="MinElongation"/>,
        /// at least 8 darker than the ring around them; each with its cues and confidence.
        /// </summary>
        static List<EyePupilFix> Search(byte[] gray, int w, int h)
        {
            var found = new List<EyePupilFix>();
            var src = FillGlints(gray, w, h);
            var g = Blur5(src, w, h);
            double lo = Percentile(g, 0.5);
            var labels = new int[w * h];
            var stack = new Stack<int>();
            var comp = new List<int>();
            var near = new List<int>();
            int[] mark = new int[w * h]; int markId = 0;
            List<int> glints = null;
            foreach (int extra in new[] { 12, 20, 30 })
            {
                int ith = (int)Math.Floor(lo + extra);
                var mask = new byte[w * h];
                for (int i = 0; i < mask.Length; i++) mask[i] = g[i] > ith ? (byte)0 : (byte)255;
                mask = Morph3(Morph3(mask, w, h, true), w, h, false);
                Array.Clear(labels, 0, labels.Length);
                int next = 0;
                for (int start = 0; start < mask.Length; start++)
                {
                    if (mask[start] == 0 || labels[start] != 0) continue;
                    int id = ++next;
                    comp.Clear();
                    labels[start] = id; stack.Push(start);
                    int x0 = w, y0 = h, x1 = -1, y1 = -1;
                    long sx = 0, sy = 0, sg = 0;
                    while (stack.Count > 0)
                    {
                        int p = stack.Pop(); comp.Add(p);
                        int px = p % w, py = p / w;
                        if (px < x0) x0 = px; if (px > x1) x1 = px; if (py < y0) y0 = py; if (py > y1) y1 = py;
                        sx += px; sy += py; sg += g[p];
                        for (int dy = -1; dy <= 1; dy++)
                        {
                            int yy = py + dy; if (yy < 0 || yy >= h) continue;
                            for (int dx = -1; dx <= 1; dx++)
                            {
                                int xx = px + dx; if (xx < 0 || xx >= w) continue;
                                int q = yy * w + xx;
                                if (mask[q] != 0 && labels[q] == 0) { labels[q] = id; stack.Push(q); }
                            }
                        }
                    }
                    int area = comp.Count;
                    if (area < 25 || area > 0.1 * h * w) continue;
                    if (x0 <= 1 || y0 <= 1 || x1 >= w - 2 || y1 >= h - 2) continue; // shadows at the image edge
                    double cx = sx / (double)area, cy = sy / (double)area;
                    // the ellipse of the blob's moments: a uniform ellipse with semi-axes A ≥ B has variances A²/4 and B²/4 along them
                    double mxx = 0, myy = 0, mxy = 0;
                    foreach (int p in comp) { double dx = p % w - cx, dy = p / w - cy; mxx += dx * dx; myy += dy * dy; mxy += dx * dy; }
                    mxx = mxx / area + 1.0 / 12; myy = myy / area + 1.0 / 12; mxy /= area; // + a pixel's own spread
                    double tr = (mxx + myy) / 2, det = Math.Sqrt((mxx - myy) * (mxx - myy) / 4 + mxy * mxy);
                    double ea = 2 * Math.Sqrt(tr + det), eb = 2 * Math.Sqrt(Math.Max(1e-9, tr - det)), th = 0.5 * Math.Atan2(2 * mxy, mxx - myy);
                    double elong = eb / ea;
                    if (elong < MinElongation) continue;
                    double ct = Math.Cos(th), st = Math.Sin(th);
                    // its overlap with that ellipse, and the ring: within 4 px of the blob (a 9×9 square), not in it
                    int bx0 = Math.Max(0, x0 - 4), by0 = Math.Max(0, y0 - 4), bx1 = Math.Min(w - 1, x1 + 4), by1 = Math.Min(h - 1, y1 + 4);
                    int inter = 0, union = 0;
                    long rs = 0, rn = 0;
                    markId++;
                    near.Clear();
                    foreach (int p in comp)
                    {
                        int px = p % w, py = p / w;
                        for (int yy = Math.Max(by0, py - 4); yy <= Math.Min(by1, py + 4); yy++)
                            for (int xx = Math.Max(bx0, px - 4); xx <= Math.Min(bx1, px + 4); xx++)
                            {
                                int q = yy * w + xx;
                                if (mark[q] == markId || labels[q] == id) continue;
                                mark[q] = markId; rs += g[q]; rn++;
                            }
                    }
                    for (int yy = by0; yy <= by1; yy++)
                        for (int xx = bx0; xx <= bx1; xx++)
                        {
                            double dx = xx - cx, dy = yy - cy, u = (dx * ct + dy * st) / ea, v = (-dx * st + dy * ct) / eb;
                            bool inE = u * u + v * v <= 1, inB = labels[yy * w + xx] == id;
                            if (inE && inB) inter++;
                            if (inE || inB) union++;
                        }
                    double inner = sg / (double)area, outer = rn > 0 ? rs / (double)rn : inner, contrast = outer - inner;
                    if (contrast < 8) continue;
                    // the surround, 1.3 to 2.2 times the ellipse: its dark share and its texture
                    double r1 = 2.2 * ea;
                    long an = 0, dark = 0; double tex = 0;
                    for (int yy = Math.Max(0, (int)Math.Floor(cy - r1)); yy <= Math.Min(h - 2, (int)Math.Ceiling(cy + r1)); yy++)
                        for (int xx = Math.Max(0, (int)Math.Floor(cx - r1)); xx <= Math.Min(w - 2, (int)Math.Ceiling(cx + r1)); xx++)
                        {
                            double dx = xx - cx, dy = yy - cy, u = (dx * ct + dy * st) / (ea + 1), v = (-dx * st + dy * ct) / (eb + 1), d2 = u * u + v * v;
                            if (d2 < 1.3 * 1.3 || d2 > 2.2 * 2.2) continue;
                            int q = yy * w + xx;
                            an++;
                            if (g[q] <= ith) dark++;
                            tex += Math.Abs(src[q + 1] - src[q]) + Math.Abs(src[q + w] - src[q]);
                        }
                    if (glints == null)
                    {
                        glints = new List<int>();
                        for (int i = 0; i < w * h; i++) if (gray[i] >= GlintLevel) glints.Add(i);
                    }
                    double r = Math.Sqrt(area / Math.PI), nearest2 = double.PositiveInfinity;
                    foreach (int q in glints)
                    {
                        double ddx = q % w - cx, ddy = q / w - cy, d2 = ddx * ddx + ddy * ddy;
                        if (d2 < nearest2) nearest2 = d2;
                    }
                    var fix = new EyePupilFix
                    {
                        Diameter = 2.0 * r, X = cx, Y = cy,
                        Area = area, Circularity = union > 0 ? inter / (double)union : 0, Contrast = contrast, Elongation = elong,
                        DarkSurround = an > 0 ? dark / (double)an : 0, Texture = an > 0 ? tex / an : 0, GlintDistance = Math.Sqrt(nearest2) / r,
                    };
                    fix.Confidence = Confidence(fix, w, h);
                    found.Add(fix);
                }
            }
            return found;
        }

        /// <summary>
        /// The most confident pupil candidate in an 8-bit grey image over all three levels (the first on a tie), or null when the
        /// image has none; check <see cref="EyePupilFix.Confident"/> before showing it.
        /// </summary>
        public static EyePupilFix? Find(byte[] gray, int w, int h)
        {
            EyePupilFix? best = null;
            foreach (var f in Search(gray, w, h))
                if (best == null || f.Confidence > best.Value.Confidence) best = f;
            return best;
        }

        /// <summary>
        /// pupil.py's own search, to check the port against it: at the first level (the darkest 0.5 % + 12, 20, 30) with any, the blobs
        /// of 25 px to 5 % of the image, off the edge, aspect and fill of their box 0.55 or more, at least 15 darker than the ring around
        /// them; the one with the highest contrast × aspect × fill × √area. Not scored (<see cref="EyePupilFix.Confidence"/> 0); its area,
        /// circularity (fill × aspect) and contrast are pupil.py's.
        /// </summary>
        public static EyePupilFix? Measure(byte[] gray, int w, int h)
        {
            EyePupilFix? best = null; double bestScore = 0;
            var g = Blur5(gray, w, h);
            double lo = Percentile(g, 0.5);
            var labels = new int[w * h];
            var stack = new Stack<int>();
            var comp = new List<int>();
            foreach (int extra in new[] { 12, 20, 30 })
            {
                int ith = (int)Math.Floor(lo + extra);
                var mask = new byte[w * h];
                for (int i = 0; i < mask.Length; i++) mask[i] = g[i] > ith ? (byte)0 : (byte)255;
                mask = Morph3(Morph3(mask, w, h, true), w, h, false);
                Array.Clear(labels, 0, labels.Length);
                int next = 0;
                for (int start = 0; start < mask.Length; start++)
                {
                    if (mask[start] == 0 || labels[start] != 0) continue;
                    int id = ++next;
                    comp.Clear();
                    labels[start] = id; stack.Push(start);
                    int x0 = w, y0 = h, x1 = -1, y1 = -1;
                    long sx = 0, sy = 0, sg = 0;
                    while (stack.Count > 0)
                    {
                        int p = stack.Pop(); comp.Add(p);
                        int px = p % w, py = p / w;
                        if (px < x0) x0 = px; if (px > x1) x1 = px; if (py < y0) y0 = py; if (py > y1) y1 = py;
                        sx += px; sy += py; sg += g[p];
                        for (int dy = -1; dy <= 1; dy++)
                        {
                            int yy = py + dy; if (yy < 0 || yy >= h) continue;
                            for (int dx = -1; dx <= 1; dx++)
                            {
                                int xx = px + dx; if (xx < 0 || xx >= w) continue;
                                int q = yy * w + xx;
                                if (mask[q] != 0 && labels[q] == 0) { labels[q] = id; stack.Push(q); }
                            }
                        }
                    }
                    int area = comp.Count, bw = x1 - x0 + 1, bh = y1 - y0 + 1;
                    if (area < 25 || area > 0.05 * h * w) continue;
                    if (x0 <= 1 || y0 <= 1 || x0 + bw >= w - 1 || y0 + bh >= h - 1) continue; // shadows at the image edge
                    double aspect = Math.Min(bw, bh) / (double)Math.Max(bw, bh), fill = area / (double)(bw * bh);
                    if (aspect < 0.55 || fill < 0.55) continue;
                    double inner = sg / (double)area;
                    // the ring: within 4 px (a 9×9 dilation) of the blob, not in it
                    long rs = 0, rn = 0;
                    for (int yy = Math.Max(0, y0 - 4); yy <= Math.Min(h - 1, y1 + 4); yy++)
                        for (int xx = Math.Max(0, x0 - 4); xx <= Math.Min(w - 1, x1 + 4); xx++)
                        {
                            int q = yy * w + xx;
                            if (labels[q] == id) continue;
                            bool isNear = false;
                            for (int ny = Math.Max(y0, yy - 4); ny <= Math.Min(y1, yy + 4) && !isNear; ny++)
                                for (int nx = Math.Max(x0, xx - 4); nx <= Math.Min(x1, xx + 4); nx++)
                                    if (labels[ny * w + nx] == id) { isNear = true; break; }
                            if (isNear) { rs += g[q]; rn++; }
                        }
                    double outer = rn > 0 ? rs / (double)rn : inner;
                    double contrast = outer - inner;
                    if (contrast < 15) continue;
                    double score = contrast * aspect * fill * Math.Sqrt(area);
                    if (best != null && score <= bestScore) continue;
                    best = new EyePupilFix { Diameter = 2.0 * Math.Sqrt(area / Math.PI), X = sx / (double)area, Y = sy / (double)area, Area = area, Circularity = fill * aspect, Contrast = contrast };
                    bestScore = score;
                }
                if (best != null) break;
            }
            return best;
        }
    }

    /// <summary>Where the overlays' lines go, in image pixels (x right, y down) of the unmirrored model input.</summary>
    public static class EyeOverlayGeometry
    {
        /// <summary>
        /// The image moves against the gaze sideways: the cameras face the eyes, so looking right moves the pupil left in both
        /// (unmirrored) eye images. Measured on the user's recording (grid phase, pupil found in 528 of 1200 frames): pupil x against
        /// target yaw −0.47 px/° (left) and −0.92 px/° (right) at 112 px; pupil y against target pitch −0.06 and −0.30 px/° (up is up).
        /// </summary>
        public const double ImageXPerYaw = -1, ImageYPerPitch = -1;
        /// <summary>An arrow for a 30° gaze is this fraction of the image wide.</summary>
        public const double ArrowAt30 = 0.4;

        /// <summary>The gaze arrow's tip from its start: along the gaze as the image shows it, |angle| / 30° × 0.4 × size long, capped at half the image.</summary>
        public static void Arrow(double x0, double y0, double yawDeg, double pitchDeg, double size, out double x1, out double y1)
        {
            double k = ArrowAt30 * size / 30.0;
            double dx = ImageXPerYaw * yawDeg * k, dy = ImageYPerPitch * pitchDeg * k;
            double len = Math.Sqrt(dx * dx + dy * dy), max = size / 2;
            if (len > max) { dx *= max / len; dy *= max / len; }
            x1 = x0 + dx; y1 = y0 + dy;
        }

        /// <summary>
        /// Eyelid hint lines from the model's openness (a hint, not a contour): the upper lid from <paramref name="cy"/> − r·(0.15 + 0.85·open)
        /// (r = 0.3·size), the lower lid fixed at cy + 0.6·r.
        /// </summary>
        public static void LidLines(double cy, double open, double size, out double upperY, out double lowerY)
        {
            double r = 0.3 * size, o = Math.Max(0, Math.Min(1.2, double.IsNaN(open) ? 1 : open));
            upperY = cy - r * (0.15 + 0.85 * o); lowerY = cy + 0.6 * r;
        }

        /// <summary>
        /// The wide line: the neutral upper-lid line (<see cref="LidLines"/> at fully open) and, above it, a line that rises with the model's
        /// wide output (0 relaxed .. 1 as wide as the user goes) by up to 0.1·size, so a widening eye can be seen to be read as wide.
        /// </summary>
        public static void WideLine(double cy, double wide, double size, out double neutralY, out double wideY)
        {
            LidLines(cy, 1.0, size, out neutralY, out _);
            double w = double.IsNaN(wide) ? 0 : Math.Max(0, Math.Min(1, wide));
            wideY = neutralY - w * 0.1 * size;
        }
    }

    /// <summary>An occlusion-sensitivity map per eye: how far the model's answer moves when each cell of the image is greyed out.</summary>
    public sealed class EyeHeatmap
    {
        public const int Grid = 7;
        /// <summary>The live view snapshot it explains.</summary>
        public long Seq;
        /// <summary>Per eye (null without that eye), Grid×Grid row-major in the displayed (unmirrored) image: gaze change in degrees, openness change.</summary>
        public float[][] Gaze = new float[2][], Open = new float[2][];
        /// <summary>The model's output for the whole image (yaw, pitch in degrees as the model gives them, openness), per eye.</summary>
        public float[][] Base = new float[2][];
        /// <summary>How long computing it took, milliseconds, and the batch size.</summary>
        public double Ms;
        public int Batch;
    }

    public static class EyeOcclusion
    {
        /// <summary>
        /// The heatmaps for the model inputs as the model sees them (prep_u8: the right eye mirrored; null = no eye), in one batch: per eye
        /// the whole image and Grid² copies with one cell set to the image mean (0 after normalisation).
        /// </summary>
        public static EyeHeatmap Compute(IEyeProbe probe, byte[] inputL, byte[] inputR)
        {
            long t0 = Stopwatch.GetTimestamp();
            int size = probe.Size, count = size * size, per = 2 * count, cells = EyeHeatmap.Grid * EyeHeatmap.Grid, cell = size / EyeHeatmap.Grid;
            var inputs = new[] { inputL, inputR };
            int eyes = (inputL != null ? 1 : 0) + (inputR != null ? 1 : 0);
            var hm = new EyeHeatmap();
            if (eyes == 0) return hm;
            int n = eyes * (cells + 1);
            var tensor = new float[n * per];
            int slot = 0;
            for (int e = 0; e < 2; e++)
            {
                if (inputs[e] == null) continue;
                int b = slot * per;
                EyePreprocess.ToInput(inputs[e], count, e == 1, tensor, b);
                for (int c = 0; c < cells; c++)
                {
                    int o = (slot + 1 + c) * per;
                    Array.Copy(tensor, b, tensor, o, per);
                    int cx = c % EyeHeatmap.Grid * cell, cy = c / EyeHeatmap.Grid * cell;
                    for (int y = cy; y < cy + cell; y++) Array.Clear(tensor, o + y * size + cx, cell);
                }
                slot += cells + 1;
            }
            var outs = probe.Run(tensor, n);
            double scale = probe.GazeScaleDeg;
            slot = 0;
            for (int e = 0; e < 2; e++)
            {
                if (inputs[e] == null) continue;
                int b = slot;
                double by = outs[0][b * 2] * scale, bp = outs[0][b * 2 + 1] * scale, bo = outs[2][b];
                hm.Base[e] = new[] { (float)(e == 1 ? -by : by), (float)bp, (float)bo };
                var g = new float[cells]; var op = new float[cells];
                for (int c = 0; c < cells; c++)
                {
                    int i = b + 1 + c;
                    double dy = outs[0][i * 2] * scale - by, dp = outs[0][i * 2 + 1] * scale - bp;
                    int col = c % EyeHeatmap.Grid, row = c / EyeHeatmap.Grid;
                    int shown = row * EyeHeatmap.Grid + (e == 1 ? EyeHeatmap.Grid - 1 - col : col); // the right eye is shown unmirrored
                    g[shown] = (float)Math.Sqrt(dy * dy + dp * dp);
                    op[shown] = (float)Math.Abs(outs[2][i] - bo);
                }
                hm.Gaze[e] = g; hm.Open[e] = op;
                slot += cells + 1;
            }
            hm.Batch = n;
            hm.Ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
            return hm;
        }
    }

    /// <summary>
    /// Computes heatmaps for the live view on its own below-normal thread, at most <see cref="Hz"/> a second and only for a new
    /// snapshot, with its own session (<see cref="IEyeProbeSource.CreateProbe"/>, rebuilt when the engine loads another model), so the
    /// engine never waits for it. Exists only while the overlays are shown; disposing it stops the thread and closes the session.
    /// </summary>
    public sealed class EyeOverlayWorker : IDisposable
    {
        public readonly double Hz;
        readonly Func<EyeLiveSnapshot> source;
        readonly IEyeProbeSource probes;
        readonly Thread thread;
        readonly ManualResetEventSlim stop = new ManualResetEventSlim();
        EyeHeatmap latest;
        long runs;
        int probeBuilds;

        public EyeOverlayWorker(Func<EyeLiveSnapshot> source, IEyeProbeSource probes, double hz = 3)
        {
            this.source = source; this.probes = probes; Hz = hz;
            thread = new Thread(Run) { IsBackground = true, Name = "Eye live view heatmap", Priority = ThreadPriority.BelowNormal };
            thread.Start();
        }

        /// <summary>The newest heatmap; null before the first.</summary>
        public EyeHeatmap Latest => Volatile.Read(ref latest);
        /// <summary>Heatmaps computed so far.</summary>
        public long Runs => Interlocked.Read(ref runs);
        /// <summary>Probe sessions opened so far (one per model the engine ran while the overlays were on).</summary>
        public int ProbeBuilds => Volatile.Read(ref probeBuilds);
        /// <summary>The last error, or null.</summary>
        public volatile string Error;

        void Run()
        {
            IEyeProbe probe = null;
            int version = int.MinValue;
            long lastSeq = -1;
            double interval = 1.0 / Hz, next = 0;
            try
            {
                while (!stop.IsSet)
                {
                    double now = EyeEngine.Now;
                    if (now < next) { stop.Wait(TimeSpan.FromSeconds(Math.Min(0.2, next - now))); continue; }
                    var s = source();
                    if (s == null || s.Seq == lastSeq || (s.InputL == null && s.InputR == null)) { stop.Wait(30); continue; }
                    next = now + interval;
                    int v = probes.Version;
                    if (probe == null || v != version)
                    {
                        probe?.Dispose(); probe = null;
                        probe = probes.CreateProbe();
                        version = v;
                        if (probe != null) Interlocked.Increment(ref probeBuilds);
                    }
                    if (probe == null) continue;
                    lastSeq = s.Seq;
                    try
                    {
                        var hm = EyeOcclusion.Compute(probe, s.InputL, s.InputR);
                        hm.Seq = s.Seq;
                        Volatile.Write(ref latest, hm);
                        Interlocked.Increment(ref runs);
                        Error = null;
                    }
                    catch (Exception e) when (!(e is OutOfMemoryException)) { Error = e.Message; }
                }
            }
            finally { probe?.Dispose(); }
        }

        public void Dispose()
        {
            stop.Set();
            thread.Join(5000);
        }
    }
}
