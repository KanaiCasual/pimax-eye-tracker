// Eye tracking: the iris in the IR eye image, a circle found without the model. The iris is larger than the pupil and glints hurt it
// less, so it still places the eye when the pupil can't be found (a glint over it, the lid half over it): its centre is the eye's
// position then. Rays from the pupil (or from the darkest part of the image) look for the dark-to-bright step of the iris edge; a
// circle through those steps is fitted robustly (RANSAC), ignoring the rays the lids cover and steps off the circle.
using System;
using System.Collections.Generic;

namespace DreamAirEye.Eye
{
    /// <summary>The iris as a circle: centre and radius in pixels of the image it was found in (pixel (0, 0)'s centre is (0.5, 0.5)).</summary>
    public struct EyeIrisFix
    {
        public double X, Y, R;
        /// <summary>0..1: how many rays found a step on the circle, how strong those steps are, whether both sides of the iris have them, and how much darker inside it is than around it.</summary>
        public double Confidence;
        public bool Confident => Confidence >= EyeIris.ConfidentAt;
    }

    public static class EyeIris
    {
        /// <summary>
        /// An iris this confident places the eye. On the user's recordings (model input, open-eye prompts, every 4th frame) 49 to 62 % of
        /// the frames have one, centre median 3.6 to 4.0 px from the model's pupil (the iris and pupil centres differ by a few px as the
        /// eye turns), radius spread 2 to 4 % between frames of the same dot; none on closed-eye frames. Without the pupil (every 2nd
        /// frame of three recordings, all prompts, searched as if the pupil finder had missed it) 29 to 36 % of the frames, centre
        /// median 2.1 to 2.4 px from the finder's pupil. About 0.2 ms at 112² (release).
        /// </summary>
        public const double ConfidentAt = 0.5;
        /// <summary>
        /// The iris radius, as a share of the image's smaller side, the search allows: the user's irises are about 0.15 of the model's
        /// crop (median 16 to 17 px at 112, 20 camera px; 0.11 to 0.22 as the eye turns), and a crop framed wider ("full") shows them smaller.
        /// </summary>
        public const double MinR = 0.1, MaxR = 0.32;
        /// <summary>Rays every 360/Rays degrees; those more than UpDeg above or DownDeg below the horizontal are left out (the lids cover the iris there).</summary>
        const int Rays = 72;
        /// <summary>How far the pupil's centre may sit from the iris's, in iris radii (the pupil sits near the middle of the iris; a circle
        /// pulled off it is the lid's edge).</summary>
        const double MaxOffset = 0.3;
        const double UpDeg = 35, DownDeg = 45;
        /// <summary>
        /// Without a sure pupil, the iris's inner ring (<see cref="Darker"/>) is at most this share of the brightness around it (an iris
        /// is mid-grey against the white and the skin; a circle through a closed eye's crease and lashes is mostly skin inside). On the
        /// user's recordings it halves the circles found far (over 8 px) from the pupil, for a sixth fewer circles.
        /// </summary>
        const double AloneDark = 0.8;

        /// <summary>
        /// The iris in an 8-bit grey image framed like the model's crop (the eye about a third of its width), or null when no circle has
        /// support. <paramref name="pupil"/>: <see cref="EyePupil.Find"/>'s fix on the same image; when confident the rays start there
        /// and the iris must hold it, else it is one of the guesses the search starts from (see below).
        /// </summary>
        public static EyeIrisFix? Find(byte[] gray, int w, int h, EyePupilFix? pupil)
        {
            if (gray == null || w < 16 || h < 16 || gray.Length < w * h) return null;
            var g = EyePupil.Blur5(EyePupil.FillGlints(gray, w, h), w, h);
            int s = Math.Min(w, h);
            double rMin = MinR * s, rMax = MaxR * s;
            if (pupil is EyePupilFix p && p.Confident)
            {
                double px = p.X + 0.5, py = p.Y + 0.5;
                rMin = Math.Max(rMin, 1.3 * p.Diameter / 2 + 1);
                return rMin < rMax ? Search(g, w, h, px, py, rMin, rMax, px, py) : null;
            }
            // Without a sure pupil the search starts from a guess at it and must hold that guess as it would a found pupil (circles
            // pulled away from it are lids): the pupil finder's unsure best, and the dark blob in the darkest part of the image (the
            // pupil when the finder missed it, the iris when the pupil is hidden). The better circle wins; alone it must lie wholly in
            // the image (its centre a radius from every edge, less a fifth): the dark housing in the image's corners makes circles there;
            // and it must be clearly darker than around it (<see cref="AloneDark"/>).
            var seeds = new List<double[]>();
            if (pupil is EyePupilFix q) seeds.Add(new[] { q.X + 0.5, q.Y + 0.5, q.Diameter / 2 });
            seeds.Add(DarkBlob(g, w, h, s));
            EyeIrisFix? best = null;
            foreach (var seed in seeds)
            {
                double from = Math.Max(rMin, 1.3 * seed[2] + 1);
                if (from >= rMax || !(Search(g, w, h, seed[0], seed[1], from, rMax, seed[0], seed[1]) is EyeIrisFix f)) continue;
                if (f.X < 0.8 * f.R || f.Y < 0.8 * f.R || f.X > w - 0.8 * f.R || f.Y > h - 0.8 * f.R) continue;
                Rings(g, w, h, f.X, f.Y, f.R, out double inside, out double outside);
                if (inside > AloneDark * outside) continue;
                if (best == null || f.Confidence > best.Value.Confidence) best = f;
            }
            return best;
        }

        /// <summary>Rays from (<paramref name="sx"/>, <paramref name="sy"/>) and the circle through their steps, holding (<paramref name="px"/>, <paramref name="py"/>).</summary>
        static EyeIrisFix? Search(byte[] g, int w, int h, double sx, double sy, double rMin, double rMax, double px, double py) =>
            Ransac(g, w, h, Edges(g, w, h, sx, sy, rMin, rMax), rMin, rMax, px, py);

        /// <summary>
        /// A guess at the pupil without the pupil finder: from the darkest box (<see cref="DarkSeed"/>) the pixels no more than 30 grey
        /// levels over the image's darkest 0.5 % (the pupil finder's deepest level) connected to its darkest pixel, within 0.15 of the
        /// image around it: their centre and the radius of their area. When there are none (a glint or the lid over the pupil) or they
        /// fill the window (the dark housing), the box's centre and radius 0. [x, y, r] in continuous pixels.
        /// </summary>
        static double[] DarkBlob(byte[] g, int w, int h, int s)
        {
            int box = (int)Math.Round(0.08 * s);
            DarkSeed(g, w, h, box, out double sx, out double sy);
            var hist = new int[256];
            foreach (var v in g) hist[v]++;
            int lo = 0;
            for (int acc = 0; lo < 255; lo++) { acc += hist[lo]; if (acc >= 0.005 * g.Length) break; }
            int half = (int)Math.Round(0.15 * s), cx = (int)sx, cy = (int)sy;
            int x0 = Math.Max(0, cx - half), y0 = Math.Max(0, cy - half), x1 = Math.Min(w - 1, cx + half), y1 = Math.Min(h - 1, cy + half);
            int start = -1;
            for (int y = Math.Max(y0, cy - box); y <= Math.Min(y1, cy + box); y++)
                for (int x = Math.Max(x0, cx - box); x <= Math.Min(x1, cx + box); x++)
                    if (start < 0 || g[y * w + x] < g[start]) start = y * w + x;
            if (start < 0 || g[start] > lo + 30) return new[] { sx, sy, 0.0 };
            var seen = new HashSet<int> { start };
            var stack = new Stack<int>();
            stack.Push(start);
            long ax = 0, ay = 0;
            while (stack.Count > 0)
            {
                int p = stack.Pop(), px = p % w, py = p / w;
                ax += px; ay += py;
                for (int dy = -1; dy <= 1; dy++)
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int xx = px + dx, yy = py + dy;
                        if (xx < x0 || xx > x1 || yy < y0 || yy > y1) continue;
                        int q = yy * w + xx;
                        if (g[q] <= lo + 30 && seen.Add(q)) stack.Push(q);
                    }
            }
            int area = seen.Count;
            if (area < 10 || area > 0.6 * (x1 - x0 + 1) * (y1 - y0 + 1)) return new[] { sx, sy, 0.0 };
            return new[] { ax / (double)area + 0.5, ay / (double)area + 0.5, Math.Sqrt(area / Math.PI) };
        }

        /// <summary>The centre of the darkest (2r+1)² box of the image away from its edges (an eighth of each side), in continuous pixels.</summary>
        static void DarkSeed(byte[] g, int w, int h, int r, out double x, out double y)
        {
            r = Math.Max(1, r);
            var integral = new long[(w + 1) * (h + 1)];
            for (int yy = 0; yy < h; yy++)
            {
                long row = 0;
                for (int xx = 0; xx < w; xx++) { row += g[yy * w + xx]; integral[(yy + 1) * (w + 1) + xx + 1] = integral[yy * (w + 1) + xx + 1] + row; }
            }
            long bestSum = long.MaxValue; int bx = w / 2, by = h / 2;
            int mx = Math.Max(r, w / 8), my = Math.Max(r, h / 8);
            for (int yy = my; yy < h - my; yy++)
                for (int xx = mx; xx < w - mx; xx++)
                {
                    int x0 = Math.Max(0, xx - r), y0 = Math.Max(0, yy - r), x1 = Math.Min(w, xx + r + 1), y1 = Math.Min(h, yy + r + 1);
                    long sum = integral[y1 * (w + 1) + x1] - integral[y0 * (w + 1) + x1] - integral[y1 * (w + 1) + x0] + integral[y0 * (w + 1) + x0];
                    if (sum < bestSum) { bestSum = sum; bx = xx; by = yy; }
                }
            x = bx + 0.5; y = by + 0.5;
        }

        struct Edge { public double X, Y, Strength; }

        static double Sample(byte[] g, int w, int h, double x, double y)
        {
            x -= 0.5; y -= 0.5;
            if (x < 0 || y < 0 || x > w - 1.001 || y > h - 1.001) return double.NaN;
            int x0 = (int)x, y0 = (int)y; double fx = x - x0, fy = y - y0;
            int o = y0 * w + x0;
            return (g[o] * (1 - fx) + g[o + 1] * fx) * (1 - fy) + (g[o + w] * (1 - fx) + g[o + w + 1] * fx) * fy;
        }

        /// <summary>
        /// Per ray (the lid-covered ones left out) the innermost clear dark-to-bright step between <paramref name="rMin"/> and <paramref name="rMax"/>
        /// (the rise over two pixels, at least 6 grey levels, the inside darker than 150: not a bright patch's edge), refined to a fraction of a pixel.
        /// </summary>
        static List<Edge> Edges(byte[] g, int w, int h, double cx, double cy, double rMin, double rMax)
        {
            var pts = new List<Edge>(Rays);
            int n = (int)Math.Ceiling(rMax) + 3;
            var v = new double[n + 1];
            var peaks = new List<int>();
            for (int k = 0; k < Rays; k++)
            {
                double a = 2 * Math.PI * k / Rays, dx = Math.Cos(a), dy = Math.Sin(a);
                double el = -Math.Asin(dy) * 180 / Math.PI; // above the horizontal (y grows down)
                if (el > UpDeg || el < -DownDeg) continue;
                for (int i = 0; i <= n; i++) v[i] = Sample(g, w, h, cx + i * dx, cy + i * dy);
                // the steps: peaks of the rise (so the tail of the pupil's edge reaching past rMin isn't one), of 6 or more, dark inside
                int i0 = Math.Max(2, (int)Math.Ceiling(rMin)), i1 = Math.Min(n - 2, (int)Math.Floor(rMax));
                peaks.Clear();
                double maxD = 0;
                for (int i = i0; i <= i1; i++)
                {
                    double d = v[i + 1] - v[i - 1];
                    if (double.IsNaN(d) || d < 6 || v[i - 1] > 150 || !(d >= v[i] - v[i - 2]) || !(d >= v[i + 2] - v[i])) continue;
                    peaks.Add(i);
                    maxD = Math.Max(maxD, d);
                }
                // the innermost clear one (at least 45 % of the ray's largest): the iris edge comes before the lid's and the lashes'
                int bi = -1;
                foreach (int i in peaks) if (v[i + 1] - v[i - 1] >= 0.45 * maxD) { bi = i; break; }
                if (bi < 0) continue;
                double bestD = v[bi + 1] - v[bi - 1];
                // the peak's position from a parabola through the rises around it
                double dm = bi - 2 >= 0 && !double.IsNaN(v[bi]) ? v[bi] - v[bi - 2] : bestD, dp = bi + 2 <= n && !double.IsNaN(v[bi + 2]) ? v[bi + 2] - v[bi] : bestD;
                double den = dm - 2 * bestD + dp, off = den < 0 ? Math.Max(-0.5, Math.Min(0.5, 0.5 * (dm - dp) / den)) : 0;
                double r = bi + off;
                pts.Add(new Edge { X = cx + r * dx, Y = cy + r * dy, Strength = bestD });
            }
            return pts;
        }

        static bool Circle(Edge a, Edge b, Edge c, out double x, out double y, out double r)
        {
            double bx = b.X - a.X, by = b.Y - a.Y, cx = c.X - a.X, cy = c.Y - a.Y, d = 2 * (bx * cy - by * cx);
            x = y = r = 0;
            if (Math.Abs(d) < 1e-6) return false;
            double b2 = bx * bx + by * by, c2 = cx * cx + cy * cy;
            double ux = (cy * b2 - by * c2) / d, uy = (bx * c2 - cx * b2) / d;
            x = a.X + ux; y = a.Y + uy; r = Math.Sqrt(ux * ux + uy * uy);
            return true;
        }

        /// <summary>
        /// The circle with the most edge strength within <see cref="Tol"/> of it, over every triple of edges
        /// (deterministic), refitted to its inliers (least squares). It must hold the pupil's centre (<paramref name="px"/>, NaN without)
        /// within <see cref="MaxOffset"/> of its radius and lie mostly in the image (<see cref="Inside"/>). Confidence: the share of the rays on it, the mean strength of their steps, inliers on both sides, the iris darker than around it (<see cref="Darker"/>).
        /// </summary>
        static EyeIrisFix? Ransac(byte[] g, int w, int h, List<Edge> pts, double rMin, double rMax, double px, double py)
        {
            int n = pts.Count;
            if (n < 8) return null;
            double bestScore = 0, bx = 0, by = 0, br = 0;
            // up to 400 triples spread over the edges (a fixed sequence: the same image gives the same circle)
            var rng = new Random(n * 7919 + 17);
            for (int t = 0; t < 400; t++)
            {
                int i = rng.Next(n), j = rng.Next(n), k = rng.Next(n);
                if (i == j || j == k || i == k) continue;
                if (!Circle(pts[i], pts[j], pts[k], out double x, out double y, out double r) || r < rMin || r > rMax || !Inside(x, y, r, w, h)) continue;
                if (!double.IsNaN(px) && Math.Sqrt((x - px) * (x - px) + (y - py) * (y - py)) > MaxOffset * r) continue;
                double tol = Tol(r), score = 0;
                foreach (var e in pts) { double d = Math.Abs(Math.Sqrt((e.X - x) * (e.X - x) + (e.Y - y) * (e.Y - y)) - r); if (d <= tol) score += e.Strength; }
                if (score > bestScore) { bestScore = score; bx = x; by = y; br = r; }
            }
            if (bestScore <= 0) return null;
            // refit to the inliers (Kåsa's algebraic circle) while that keeps as many
            var inl = Inliers(pts, bx, by, br);
            for (int it = 0; it < 3; it++)
            {
                if (!Kasa(inl, out double fx, out double fy, out double fr) || fr < rMin || fr > rMax || !Inside(fx, fy, fr, w, h)) break;
                var next = Inliers(pts, fx, fy, fr);
                if (next.Count < inl.Count) break;
                bx = fx; by = fy; br = fr; inl = next;
            }
            if (inl.Count < 5) return null;
            if (!double.IsNaN(px) && Math.Sqrt((bx - px) * (bx - px) + (by - py) * (by - py)) > MaxOffset * br) return null;
            double strength = 0; int left = 0, right = 0;
            foreach (var e in inl) { strength += e.Strength; if (e.X < bx - 0.3 * br) left++; else if (e.X > bx + 0.3 * br) right++; }
            strength /= inl.Count;
            double share = inl.Count / (double)Rays * 360 / (2 * (UpDeg + DownDeg)); // of the rays that look for it
            double conf = EyePupil.Ramp(share, 0.15, 0.4) * EyePupil.Ramp(strength, 8, 16) * EyePupil.Ramp(Math.Min(left, right), 1, 4)
                * EyePupil.Ramp(Darker(g, w, h, bx, by, br), 6, 14);
            return new EyeIrisFix { X = bx, Y = by, R = br, Confidence = conf };
        }

        /// <summary>The centre at least 0.4 radii inside every edge of the image: the circle is mostly in it (about 3/4 of it at worst).</summary>
        static bool Inside(double x, double y, double r, int w, int h) => x >= 0.4 * r && y >= 0.4 * r && x <= w - 0.4 * r && y <= h - 0.4 * r;

        /// <summary>
        /// How much darker the iris is than what surrounds it: the mean of 0.75 to 0.95 radii from the centre against 1.1 to 1.3 radii,
        /// along the rays that look for the edge (the lids left out). An open eye's iris is darker than the white and the skin around
        /// it; on a closed eye a circle through creases and lashes has skin on both sides.
        /// </summary>
        static double Darker(byte[] g, int w, int h, double cx, double cy, double r)
        {
            Rings(g, w, h, cx, cy, r, out double inside, out double outside);
            return outside - inside;
        }

        /// <summary>The means of <see cref="Darker"/>'s inner and outer rings (0 when off the image).</summary>
        static void Rings(byte[] g, int w, int h, double cx, double cy, double r, out double inside, out double outside)
        {
            double sin = 0, sout = 0; int nin = 0, nout = 0;
            for (int k = 0; k < Rays; k++)
            {
                double a = 2 * Math.PI * k / Rays, dx = Math.Cos(a), dy = Math.Sin(a), el = -Math.Asin(dy) * 180 / Math.PI;
                if (el > UpDeg || el < -DownDeg) continue;
                foreach (double f in new[] { 0.75, 0.85, 0.95 }) { double v = Sample(g, w, h, cx + f * r * dx, cy + f * r * dy); if (!double.IsNaN(v)) { sin += v; nin++; } }
                foreach (double f in new[] { 1.1, 1.2, 1.3 }) { double v = Sample(g, w, h, cx + f * r * dx, cy + f * r * dy); if (!double.IsNaN(v)) { sout += v; nout++; } }
            }
            inside = nin > 0 ? sin / nin : 0; outside = nout > 0 ? sout / nout : 0;
        }

        /// <summary>How far off the circle an edge still counts for it: 1.5 px, 7 % of the radius when larger (the iris looks a little oval when the eye turns).</summary>
        static double Tol(double r) => Math.Max(1.5, 0.07 * r);

        static List<Edge> Inliers(List<Edge> pts, double x, double y, double r)
        {
            double tol = Tol(r);
            var inl = new List<Edge>();
            foreach (var e in pts) if (Math.Abs(Math.Sqrt((e.X - x) * (e.X - x) + (e.Y - y) * (e.Y - y)) - r) <= tol) inl.Add(e);
            return inl;
        }

        /// <summary>The least-squares circle x² + y² + Dx + Ey + F = 0 through the points (Kåsa).</summary>
        static bool Kasa(List<Edge> pts, out double x, out double y, out double r)
        {
            x = y = r = 0;
            double mx = 0, my = 0;
            foreach (var e in pts) { mx += e.X; my += e.Y; }
            mx /= pts.Count; my /= pts.Count;
            double suu = 0, svv = 0, suv = 0, suuu = 0, svvv = 0, suvv = 0, svuu = 0;
            foreach (var e in pts)
            {
                double u = e.X - mx, v = e.Y - my;
                suu += u * u; svv += v * v; suv += u * v; suuu += u * u * u; svvv += v * v * v; suvv += u * v * v; svuu += v * u * u;
            }
            double det = suu * svv - suv * suv;
            if (Math.Abs(det) < 1e-9) return false;
            double b1 = 0.5 * (suuu + suvv), b2 = 0.5 * (svvv + svuu);
            double uc = (b1 * svv - b2 * suv) / det, vc = (suu * b2 - suv * b1) / det;
            x = uc + mx; y = vc + my;
            r = Math.Sqrt(uc * uc + vc * vc + (suu + svv) / pts.Count);
            return true;
        }
    }
}
