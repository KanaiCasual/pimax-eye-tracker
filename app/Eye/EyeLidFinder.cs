// Eye tracking engine, eyelid finding in the IR eye image: the upper and lower lid margins around the iris. Per column the strongest
// few vertical brightness steps are kept as candidates, and a robust quadratic per lid (RANSAC over the candidates, then a weighted
// least-squares refit) picks the curve the candidates agree on, within limits taken from the iris (where a lid can lie, how it
// can bow). Classical image measurement, not the model: the live view draws it and the trainer's auto labels use it.
using System;

namespace DreamAirEye.Eye
{
    /// <summary>The lids found in an image (<see cref="EyeLids.Find"/>), in that image's pixels (pixel centre 0.5, 0.5).</summary>
    public sealed class EyeLidFix
    {
        /// <summary>Polyline points along each fitted lid margin, sorted by x.</summary>
        public double[] UpperX, UpperY, LowerX, LowerY;
        /// <summary>The lid gap at the iris/pupil centre column (lower curve minus upper curve, 0 when they meet or cross), px.</summary>
        public double Gap;
        /// <summary>0..1: edge strength, support and plausibility (upper above lower, each lid bowed the right way).</summary>
        public double Confidence;
        /// <summary>The cues, each 0..1: the edges' strength, the support (the lesser lid's share of columns with an edge on the curve), the plausibility.</summary>
        public double EdgeScore, InlierScore, Plausibility;
        /// <summary>Each fitted lid as y = A·(x − Cx)² + B·(x − Cx) + C.</summary>
        public double Cx, UpperA, UpperB, UpperC, LowerA, LowerB, LowerC;
        public bool Confident => Confidence >= EyeLids.ConfidentAt;

        public double UpperAt(double x) { double d = x - Cx; return (UpperA * d + UpperB) * d + UpperC; }
        public double LowerAt(double x) { double d = x - Cx; return (LowerA * d + LowerB) * d + LowerC; }
    }

    /// <summary>
    /// Eyelid margins in an 8-bit grey eye image (<see cref="Find"/>). The eye between the lids is dark, the lid skin bright (the
    /// LEDs light the skin; the eye and the lash line take the light in). The camera looks from the side and below, so the lids are
    /// slanted and the lower one often runs along the cheek, and a single best edge per column is as often a lash line or the cheek's
    /// edge as the lid. So each column keeps up to <see cref="Candidates"/> edges (upper lid: bright above, dark below; lower lid: the
    /// other way round) and the lids are the curves that most columns have an edge on, within the limits of <see cref="FitLid"/>.
    /// </summary>
    public static class EyeLids
    {
        /// <summary>A fix this confident is drawn as the lids.</summary>
        public const double ConfidentAt = 0.4;
        /// <summary>The band searched: ±this × iris radius across; from this far above the centre ...</summary>
        public const double HalfWidthR = 1.6, AboveR = 2.6, BelowR = 2.2;
        /// <summary>Points drawn per lid.</summary>
        public const int PolylinePoints = 9;
        /// <summary>Edge candidates kept per column and lid; a step must be over <see cref="MinStep"/> of the skin's brightness, and counts fully from <see cref="FullStep"/>.</summary>
        public const int Candidates = 3;
        public const double MinStep = 0.03, FullStep = 0.08;
        const int Hypotheses = 250;
        /// <summary>
        /// Of two curves the edges support equally (a step counts fully from <see cref="FullStep"/>), the one nearer the iris wins: each
        /// radius from the centre costs this much of a column's support.
        /// </summary>
        const double NearBias = 0.02;

        static double Ramp(double v, double lo, double hi) => hi > lo ? Math.Max(0, Math.Min(1, (v - lo) / (hi - lo))) : Math.Max(0, Math.Min(1, (lo - v) / (lo - hi)));

        /// <summary>One lid's fitted curve (<c>y = A·t² + B·t + C</c>, t = x − cx px) with how well the columns' edges lie on it.</summary>
        sealed class Curve
        {
            public double A, B, C, Cover, Edge, Support, X0, X1;
        }

        /// <summary>
        /// The lids around (<paramref name="cx"/>, <paramref name="cy"/>) (the iris or pupil centre, or the image centre without one)
        /// for an iris of radius <paramref name="irisR"/> px (NaN or out of range: 12 % of the image width). Null only when the image
        /// is too small or the centre is off the image.
        /// </summary>
        public static EyeLidFix Find(byte[] gray, int w, int h, double cx, double cy, double irisR)
        {
            if (gray == null || w < 24 || h < 24 || gray.Length < w * h) return null;
            if (double.IsNaN(cx) || double.IsNaN(cy) || cx < 0 || cx > w || cy < 0 || cy > h) return null;
            double R = double.IsNaN(irisR) || double.IsInfinity(irisR) ? 0.12 * w : Math.Max(0.06 * w, Math.Min(0.25 * w, irisR));
            int step = Math.Max(1, (int)Math.Round(R / 7));
            int xa = Math.Max(3, (int)Math.Floor(cx - HalfWidthR * R)), xb = Math.Min(w - 4, (int)Math.Ceiling(cx + HalfWidthR * R));
            int ya = Math.Max(3, (int)Math.Floor(cy - AboveR * R)), yb = Math.Min(h - 4, (int)Math.Ceiling(cy + BelowR * R));
            if (xb - xa < 4 * step || yb - ya < 8) return null;

            // the skin's brightness: the band's 90th percentile
            var hist = new int[256]; int n = 0;
            for (int y = ya; y <= yb; y++) for (int x = xa; x <= xb; x++) { hist[gray[y * w + x]]++; n++; }
            int skin = 255;
            for (int v = 0, acc = 0; v < 256; v++) { acc += hist[v]; if (acc >= 0.9 * n) { skin = Math.Max(1, v); break; } }

            // vertically smoothed columns xa-2..xb+2, rows ya-2..yb+2 (glints clipped to the skin level)
            int c0 = xa - 2, cw = xb - xa + 5, r0 = ya - 2, rh = yb - ya + 5;
            var vs = new float[cw * rh];
            for (int r = 0; r < rh; r++)
                for (int c = 0; c < cw; c++)
                {
                    int x = c0 + c, y = r0 + r, s = 0;
                    for (int k = -2; k <= 2; k++)
                    {
                        int yy = Math.Max(0, Math.Min(h - 1, y + k));
                        s += Math.Min(skin, (int)gray[yy * w + x]) * (k == 0 ? 6 : k == 1 || k == -1 ? 4 : 1);
                    }
                    vs[r * cw + c] = s / 16f;
                }

            // per column: the step down the column at each row, and its strongest few peaks for each lid
            int cols = (xb - xa) / step + 1, rows = yb - ya + 1;
            var colX = new double[cols];
            var upY = new double[cols * Candidates]; var upW = new double[cols * Candidates]; var upN = new int[cols];
            var loY = new double[cols * Candidates]; var loW = new double[cols * Candidates]; var loN = new int[cols];
            var g = new double[rh]; var d = new double[rows];
            double minStep = MinStep * skin, full = FullStep * skin;
            for (int i = 0; i < cols; i++)
            {
                int x = xa + i * step, c = x - c0;
                colX[i] = x + 0.5;
                for (int r = 0; r < rh; r++) g[r] = (vs[r * cw + c - 2] + vs[r * cw + c - 1] + vs[r * cw + c] + vs[r * cw + c + 1] + vs[r * cw + c + 2]) / 5.0;
                for (int j = 0; j < rows; j++)
                {
                    int r = j + 2;
                    d[j] = ((r + 2 < rh ? g[r + 2] : g[rh - 1]) + (r + 1 < rh ? g[r + 1] : g[rh - 1]) - g[r - 1] - g[r - 2]) / 4.0;
                }
                Peaks(d, ya, -1, minStep, full, upY, upW, upN, i);
                Peaks(d, ya, 1, minStep, full, loY, loW, loN, i);
            }

            double tol = Math.Max(1.5, 0.08 * R);
            var up = FitLid(colX, upY, upW, upN, cx, cy, R, tol, true);
            var lo = FitLid(colX, loY, loW, loN, cx, cy, R, tol, false);
            var fit = new EyeLidFix { Cx = cx };
            if (up == null || lo == null) return fit; // no lids worth drawing: confidence 0
            fit.UpperA = up.A; fit.UpperB = up.B; fit.UpperC = up.C; fit.LowerA = lo.A; fit.LowerB = lo.B; fit.LowerC = lo.C;
            fit.Gap = Math.Max(0, Math.Min(h, fit.LowerAt(cx) - fit.UpperAt(cx)));
            fit.UpperX = new double[PolylinePoints]; fit.UpperY = new double[PolylinePoints];
            fit.LowerX = new double[PolylinePoints]; fit.LowerY = new double[PolylinePoints];
            for (int k = 0; k < PolylinePoints; k++)
            {
                double u = k / (double)(PolylinePoints - 1), xu = up.X0 + (up.X1 - up.X0) * u, xl = lo.X0 + (lo.X1 - lo.X0) * u;
                fit.UpperX[k] = xu; fit.UpperY[k] = Math.Max(0, Math.Min(h, fit.UpperAt(xu)));
                fit.LowerX[k] = xl; fit.LowerY[k] = Math.Max(0, Math.Min(h, fit.LowerAt(xl)));
            }

            // plausibility, over the middle (|x - cx| <= R) where the lids are both seen: the lids apart somewhere (a shut eye's meet: a
            // few hundredths of R is enough) and the upper lid not far below the lower; that each lid bows the right way is a limit on
            // the hypotheses (FitLid)
            double gapMax = double.NegativeInfinity, cross = double.NegativeInfinity;
            for (int k = 0; k <= 20; k++)
            {
                double x = cx + R * (k / 10.0 - 1), diff = fit.LowerAt(x) - fit.UpperAt(x);
                gapMax = Math.Max(gapMax, diff); cross = Math.Max(cross, -diff);
            }
            double plaus = Ramp(gapMax / R, 0.02, 0.12) * Ramp(cross / R, 0.25, 0.05);
            double edges = Ramp(Math.Min(up.Edge, lo.Edge), 0.2, 0.7);
            double support = Ramp(Math.Min(up.Cover, lo.Cover), 0.3, 0.65);
            fit.EdgeScore = edges; fit.InlierScore = support; fit.Plausibility = plaus;
            fit.Confidence = edges * support * plaus;
            return fit;
        }

        /// <summary>
        /// The strongest few peaks of the step down a column (<paramref name="sign"/> −1: bright above, dark below, the upper lid's edge;
        /// +1: dark above, bright below, the lower lid's) as rows (sub-row refined) and weights 0..1, kept at slot <paramref name="col"/>.
        /// </summary>
        static void Peaks(double[] d, int ya, int sign, double minStep, double full, double[] ys, double[] ws, int[] counts, int col)
        {
            int n = 0, at = col * Candidates;
            for (int j = 1; j < d.Length - 1; j++)
            {
                double s = sign * d[j];
                if (!(s > sign * d[j - 1] && s >= sign * d[j + 1]) || s <= minStep) continue;
                double wgt = Math.Min(1.0, s / full);
                // keep the strongest Candidates, sorted by strength
                int pos = n < Candidates ? n : Candidates - 1;
                if (n >= Candidates && wgt <= ws[at + pos]) continue;
                while (pos > 0 && ws[at + pos - 1] < wgt) { ws[at + pos] = ws[at + pos - 1]; ys[at + pos] = ys[at + pos - 1]; pos--; }
                ws[at + pos] = wgt; ys[at + pos] = ya + Edge(d, j, sign);
                if (n < Candidates) n++;
            }
            counts[col] = n;
        }

        /// <summary>The edge's row with a parabolic sub-row refinement of the step's peak, as a pixel coordinate (row j spans j..j+1).</summary>
        static double Edge(double[] d, int j, int sign)
        {
            double off = 0;
            if (j > 0 && j < d.Length - 1)
            {
                double a = sign * d[j - 1], b = sign * d[j], c = sign * d[j + 1], den = a - 2 * b + c;
                if (den < 0) off = Math.Max(-0.5, Math.Min(0.5, 0.5 * (a - c) / den));
            }
            return j + 0.5 + off; // d[j] steps from rows j-2, j-1 to rows j+1, j+2: it peaks equally at j = k - 1 and k for a step at k
        }

        /// <summary>
        /// One lid: the quadratic y = A·t² + B·t + C (t = x − cx) the columns' candidate edges agree on most. Hypotheses come from three
        /// candidates in well-spread columns, kept inside the limits of a lid (bowed the right way, up to 1.5/R of curvature and 1.6 of
        /// slope, crossing the iris's vertical axis between 2.6 R above and 0.6 R below the centre for the upper lid, 0.6 R above to
        /// 2.2 R below for the lower); a hypothesis scores the sum, over the columns, of the strongest candidate within
        /// <paramref name="tol"/> px of it. The best few are refitted (weighted least squares on the nearest candidate of each column).
        /// Null without enough columns with an edge. The seed is fixed, so one image gives one answer.
        /// </summary>
        static Curve FitLid(double[] colX, double[] ys, double[] ws, int[] counts, double cx, double cy, double R, double tol, bool upper)
        {
            int cols = colX.Length;
            var usable = new System.Collections.Generic.List<int>();
            for (int i = 0; i < cols; i++) if (counts[i] > 0) usable.Add(i);
            if (usable.Count < 5) return null;
            uint seed = upper ? 2463534242u : 1812433253u;
            uint Next() { seed ^= seed << 13; seed ^= seed >> 17; seed ^= seed << 5; return seed; }
            const int Keep = 3;
            var top = new Curve[Keep]; var topScore = new double[Keep];
            for (int k = 0; k < Keep; k++) topScore[k] = double.NegativeInfinity;
            var tx = new double[3]; var ty = new double[3];
            for (int it = 0; it < Hypotheses; it++)
            {
                int c1 = usable[(int)(Next() % (uint)usable.Count)], c2 = usable[(int)(Next() % (uint)usable.Count)], c3 = usable[(int)(Next() % (uint)usable.Count)];
                if (c1 == c2 || c2 == c3 || c1 == c3) continue;
                tx[0] = colX[c1] - cx; tx[1] = colX[c2] - cx; tx[2] = colX[c3] - cx;
                if (Math.Max(tx[0], Math.Max(tx[1], tx[2])) - Math.Min(tx[0], Math.Min(tx[1], tx[2])) < 0.6 * R) continue;
                ty[0] = Pick(ys, ws, counts, c1, ref seed); ty[1] = Pick(ys, ws, counts, c2, ref seed); ty[2] = Pick(ys, ws, counts, c3, ref seed);
                if (!SolveQuadratic(tx, ty, null, 3, R, out double a, out double b, out double c) || !InLimits(a, b, c, cy, R, upper)) continue;
                double score = Support(colX, ys, ws, counts, cx, a, b, c, tol, out _) - NearBias * Math.Abs((c - cy) / R);
                for (int k = 0; k < Keep; k++)
                    if (score > topScore[k])
                    {
                        for (int m = Keep - 1; m > k; m--) { top[m] = top[m - 1]; topScore[m] = topScore[m - 1]; }
                        top[k] = new Curve { A = a, B = b, C = c }; topScore[k] = score;
                        break;
                    }
            }
            Curve best = null;
            var px = new double[cols]; var py = new double[cols]; var pw = new double[cols];
            for (int k = 0; k < Keep; k++)
            {
                var cur = top[k];
                if (cur == null) continue;
                for (int pass = 0; pass < 3; pass++)
                {
                    int m = 0;
                    for (int i = 0; i < cols; i++)
                    {
                        double t = colX[i] - cx, pred = (cur.A * t + cur.B) * t + cur.C, bestE = double.PositiveInfinity; int bk = -1;
                        for (int q = 0; q < counts[i]; q++) { double e = Math.Abs(ys[i * Candidates + q] - pred); if (e < bestE) { bestE = e; bk = q; } }
                        if (bk >= 0 && bestE <= tol * 1.3) { px[m] = t; py[m] = ys[i * Candidates + bk]; pw[m] = ws[i * Candidates + bk]; m++; }
                    }
                    if (m < 5) break;
                    if (SolveQuadratic(px, py, pw, m, R, out double a, out double b, out double c) && Math.Abs(a) <= 1.5 / R && Math.Abs(b) <= 1.6) { cur.A = a; cur.B = b; cur.C = c; }
                }
                cur.Support = Support(colX, ys, ws, counts, cx, cur.A, cur.B, cur.C, tol, out var inl);
                int nIn = 0; double eSum = 0; cur.X0 = double.PositiveInfinity; cur.X1 = double.NegativeInfinity;
                for (int i = 0; i < cols; i++) if (inl[i] >= 0)
                    {
                        nIn++; eSum += ws[i * Candidates + inl[i]];
                        cur.X0 = Math.Min(cur.X0, colX[i]); cur.X1 = Math.Max(cur.X1, colX[i]);
                    }
                if (nIn == 0) continue;
                cur.Cover = nIn / (double)cols; cur.Edge = eSum / nIn;
                cur.Support -= NearBias * Math.Abs((cur.C - cy) / R);
                if (best == null || cur.Support > best.Support) best = cur;
            }
            return best;
        }

        /// <summary>A candidate of the column, drawn by strength.</summary>
        static double Pick(double[] ys, double[] ws, int[] counts, int col, ref uint seed)
        {
            seed ^= seed << 13; seed ^= seed >> 17; seed ^= seed << 5;
            int at = col * Candidates, n = counts[col]; double total = 0;
            for (int q = 0; q < n; q++) total += ws[at + q];
            double r = (seed >> 8) / (double)(1 << 24) * total;
            for (int q = 0; q < n; q++) { r -= ws[at + q]; if (r <= 0) return ys[at + q]; }
            return ys[at + n - 1];
        }

        static bool InLimits(double a, double b, double c, double cy, double R, bool upper)
        {
            if (Math.Abs(a) > 1.5 / R || Math.Abs(b) > 1.6) return false;
            double at = (c - cy) / R; // where the curve crosses the iris's vertical axis, in radii from the centre (down positive)
            return upper ? a >= -0.125 / R && at >= -2.6 && at <= 0.6 : a <= 0.125 / R && at >= -0.6 && at <= 2.2;
        }

        /// <summary>The sum, over the columns, of the strongest candidate within tol px of the curve; <paramref name="chosen"/> holds that candidate per column (−1: none).</summary>
        static double Support(double[] colX, double[] ys, double[] ws, int[] counts, double cx, double a, double b, double c, double tol, out int[] chosen)
        {
            chosen = new int[colX.Length]; double sum = 0;
            for (int i = 0; i < colX.Length; i++)
            {
                chosen[i] = -1; double best = 0, t = colX[i] - cx, pred = (a * t + b) * t + c;
                for (int q = 0; q < counts[i]; q++)
                    if (Math.Abs(ys[i * Candidates + q] - pred) <= tol && ws[i * Candidates + q] > best) { best = ws[i * Candidates + q]; chosen[i] = q; }
                sum += best;
            }
            return sum;
        }

        /// <summary>Weighted least-squares quadratic through the points (t scaled by R for conditioning); false when singular.</summary>
        static bool SolveQuadratic(double[] t, double[] y, double[] wgt, int n, double R, out double a, out double b, out double c)
        {
            double s0 = 0, s1 = 0, s2 = 0, s3 = 0, s4 = 0, y0 = 0, y1 = 0, y2 = 0;
            for (int i = 0; i < n; i++)
            {
                double u = t[i] / R, u2 = u * u, v = y[i], wi = wgt == null ? 1.0 : wgt[i];
                s0 += wi; s1 += wi * u; s2 += wi * u2; s3 += wi * u2 * u; s4 += wi * u2 * u2; y0 += wi * v; y1 += wi * u * v; y2 += wi * u2 * v;
            }
            // [s4 s3 s2; s3 s2 s1; s2 s1 s0] [A B C]' = [y2 y1 y0]'
            double det = s4 * (s2 * s0 - s1 * s1) - s3 * (s3 * s0 - s1 * s2) + s2 * (s3 * s1 - s2 * s2);
            a = b = c = 0;
            if (Math.Abs(det) < 1e-9) return false;
            double A = (y2 * (s2 * s0 - s1 * s1) - s3 * (y1 * s0 - s1 * y0) + s2 * (y1 * s1 - s2 * y0)) / det;
            double B = (s4 * (y1 * s0 - y0 * s1) - y2 * (s3 * s0 - s1 * s2) + s2 * (s3 * y0 - y1 * s2)) / det;
            double C = (s4 * (s2 * y0 - s1 * y1) - s3 * (s3 * y0 - s2 * y1) + y2 * (s3 * s1 - s2 * s2)) / det;
            a = A / (R * R); b = B / R; c = C;
            return true;
        }
    }
}
