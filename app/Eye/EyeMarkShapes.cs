// Eye tracking: the shapes the user draws in Mark your pupils (PupilMarkerWindow): the iris fitted to points clicked on its visible
// edge (a circle from 3 points, a least-squares ellipse from 5), and the eye opening as an outline. Camera pixels, unmirrored.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace DreamAirEye.Eye
{
    /// <summary>
    /// The iris as fitted: centre, the semi-axis along <see cref="AngleDeg"/> (<see cref="Rx"/>) and across it (<see cref="Ry"/>), in
    /// camera pixels; the angle from +x towards +y (image y points down). A circle has Rx = Ry and angle 0.
    /// </summary>
    public sealed class EyeIrisFit
    {
        public double Cx, Cy, Rx, Ry, AngleDeg;
        /// <summary>Fitted as an ellipse (5 points or more and clearly better than a circle); else a circle.</summary>
        public bool Ellipse;
        /// <summary>The radius the trainer reads as iris_r: the mean of the two.</summary>
        public double MeanR => (Rx + Ry) / 2;

        public EyeIrisFit Clone() => (EyeIrisFit)MemberwiseClone();

        /// <summary>The point at parameter <paramref name="t"/> (radians) on the outline.</summary>
        public void At(double t, out double x, out double y)
        {
            double a = AngleDeg * Math.PI / 180, ca = Math.Cos(a), sa = Math.Sin(a), u = Rx * Math.Cos(t), v = Ry * Math.Sin(t);
            x = Cx + u * ca - v * sa; y = Cy + u * sa + v * ca;
        }

        /// <summary>The radial distance of a point from the outline (positive outside), pixels.</summary>
        public double Distance(double x, double y)
        {
            double a = AngleDeg * Math.PI / 180, ca = Math.Cos(a), sa = Math.Sin(a), dx = x - Cx, dy = y - Cy;
            double u = dx * ca + dy * sa, v = -dx * sa + dy * ca, k = Math.Sqrt(u * u / (Rx * Rx) + v * v / (Ry * Ry)), d = Math.Sqrt(u * u + v * v);
            return k < 1e-12 ? -Math.Min(Rx, Ry) : (k - 1) * d / k;
        }

        static double R2(double v) => Math.Round(v, 2, MidpointRounding.AwayFromZero);

        public Dictionary<string, object> ToJson() => new Dictionary<string, object>
        {
            ["cx"] = R2(Cx), ["cy"] = R2(Cy), ["rx"] = R2(Rx), ["ry"] = R2(Ry), ["angle_deg"] = R2(AngleDeg),
        };

        /// <summary>A fit from labels_manual.json's "iris"; null unless every value is a finite number and both radii are positive.</summary>
        public static EyeIrisFit FromJson(object o)
        {
            if (!(o is Dictionary<string, object> d)) return null;
            double? N(string k)
            {
                if (!d.TryGetValue(k, out var v) || v == null || v is bool || v is string) return null;
                try { double x = Convert.ToDouble(v, CultureInfo.InvariantCulture); return double.IsNaN(x) || double.IsInfinity(x) ? (double?)null : x; } catch (Exception) { return null; }
            }
            if (!(N("cx") is double cx && N("cy") is double cy && N("rx") is double rx && N("ry") is double ry && rx > 0 && ry > 0)) return null;
            double ang = N("angle_deg") ?? 0;
            return new EyeIrisFit { Cx = cx, Cy = cy, Rx = rx, Ry = ry, AngleDeg = ang, Ellipse = Math.Abs(rx - ry) > 0.005 };
        }
    }

    public static class EyeShapes
    {
        /// <summary>Points from 3 on fit a circle, from 5 an ellipse.</summary>
        public const int CirclePoints = 3, EllipsePoints = 5;
        /// <summary>The smallest iris radius taken, pixels; the largest is half the image's smaller side.</summary>
        public const double MinRadius = 2;
        /// <summary>
        /// An ellipse is used instead of the circle only when the circle misses the points by more than this (RMS, pixels), the
        /// ellipse misses them by less than <see cref="EllipseGain"/> of that, and it stays near the circle (centre within
        /// <see cref="EllipseNear"/> of its radius, both radii within <see cref="EllipseRadii"/> of it): with a few clicks on a short
        /// arc an ellipse follows the clicking error, not the iris.
        /// </summary>
        public const double CircleGoodRms = 0.5, EllipseGain = 0.6, MinAxisRatio = 0.5, EllipseNear = 0.3, EllipseRadii = 0.4;

        /// <summary>
        /// The iris from points on its visible edge (camera pixels), or null when they don't fit one yet: fewer than 3, all on a line,
        /// or a radius below <see cref="MinRadius"/> or above half the image's smaller side (<paramref name="w"/>, <paramref name="h"/>;
        /// 0 for no limit). From 5 points an ellipse when it fits clearly better than the circle.
        /// </summary>
        public static EyeIrisFit FitIris(IReadOnlyList<double[]> p, int w, int h)
        {
            if (p == null || p.Count < CirclePoints || Collinear(p)) return null;
            double maxR = w > 0 && h > 0 ? Math.Min(w, h) / 2.0 : double.PositiveInfinity;
            bool Valid(EyeIrisFit f) => f != null && Finite(f.Cx) && Finite(f.Cy) && Finite(f.Rx) && Finite(f.Ry) && Finite(f.AngleDeg)
                                        && Math.Min(f.Rx, f.Ry) >= MinRadius && Math.Max(f.Rx, f.Ry) <= maxR;
            var c = FitCircle(p);
            if (!Valid(c)) c = null;
            if (p.Count >= EllipsePoints)
            {
                var e = FitEllipse(p);
                if (Valid(e) && Math.Min(e.Rx, e.Ry) / Math.Max(e.Rx, e.Ry) >= MinAxisRatio)
                {
                    if (c == null) return e;
                    double cr = Rms(c, p), r = c.Rx, dx = e.Cx - c.Cx, dy = e.Cy - c.Cy;
                    bool near = Math.Sqrt(dx * dx + dy * dy) <= EllipseNear * r && Math.Abs(e.Rx - r) <= EllipseRadii * r && Math.Abs(e.Ry - r) <= EllipseRadii * r;
                    if (near && cr > CircleGoodRms && Rms(e, p) < EllipseGain * cr) return e;
                }
            }
            return c;
        }

        static bool Finite(double v) => !double.IsNaN(v) && !double.IsInfinity(v);

        /// <summary>The root mean square distance of the points from the fit's outline, pixels.</summary>
        public static double Rms(EyeIrisFit f, IReadOnlyList<double[]> p) => Math.Sqrt(p.Average(q => { double d = f.Distance(q[0], q[1]); return d * d; }));

        /// <summary>The points span less than a line's width: the smaller spread is under 1e-6 of the larger (or under 0.01 px).</summary>
        public static bool Collinear(IReadOnlyList<double[]> p)
        {
            double mx = p.Average(q => q[0]), my = p.Average(q => q[1]), sxx = 0, syy = 0, sxy = 0;
            foreach (var q in p) { double dx = q[0] - mx, dy = q[1] - my; sxx += dx * dx; syy += dy * dy; sxy += dx * dy; }
            double tr = sxx + syy, det = sxx * syy - sxy * sxy, disc = Math.Sqrt(Math.Max(0, tr * tr / 4 - det));
            double big = tr / 2 + disc, small = tr / 2 - disc;
            return big <= 0 || small <= 1e-6 * big || small / p.Count < 1e-4;
        }

        /// <summary>The least-squares circle: the algebraic fit (Kåsa) on centred, scaled points, refined geometrically (Gauss–Newton on the distances); null when it can't be solved.</summary>
        public static EyeIrisFit FitCircle(IReadOnlyList<double[]> p)
        {
            if (p.Count < 3) return null;
            Normalise(p, out double mx, out double my, out double s);
            var n = new double[3, 3]; var b = new double[3];
            foreach (var q in p)
            {
                double x = (q[0] - mx) / s, y = (q[1] - my) / s, z = -(x * x + y * y);
                double[] r = { x, y, 1 };
                for (int i = 0; i < 3; i++) { b[i] += r[i] * z; for (int j = 0; j < 3; j++) n[i, j] += r[i] * r[j]; }
            }
            var sol = Solve3(n, b);
            if (sol == null) return null;
            double cx = -sol[0] / 2, cy = -sol[1] / 2, r2 = cx * cx + cy * cy - sol[2];
            if (!(r2 > 0)) return null;
            double a = mx + cx * s, c = my + cy * s, rad = Math.Sqrt(r2) * s;
            for (int it = 0; it < 50; it++)
            {
                var jt = new double[3, 3]; var g = new double[3];
                foreach (var q in p)
                {
                    double dx = q[0] - a, dy = q[1] - c, d = Math.Sqrt(dx * dx + dy * dy);
                    if (d < 1e-12) continue;
                    double[] j = { -dx / d, -dy / d, -1 };
                    double res = d - rad;
                    for (int i = 0; i < 3; i++) { g[i] -= j[i] * res; for (int k = 0; k < 3; k++) jt[i, k] += j[i] * j[k]; }
                }
                var step = Solve3(jt, g);
                if (step == null || !Finite(step[0]) || !Finite(step[1]) || !Finite(step[2])) break;
                a += step[0]; c += step[1]; rad += step[2];
                if (Math.Abs(step[0]) + Math.Abs(step[1]) + Math.Abs(step[2]) < 1e-10) break;
            }
            if (!(rad > 0) || !Finite(a) || !Finite(c)) return null;
            return new EyeIrisFit { Cx = a, Cy = c, Rx = rad, Ry = rad, AngleDeg = 0 };
        }

        /// <summary>
        /// The direct least-squares ellipse (Fitzgibbon, Pilu and Fisher 1999, in the numerically stable form of Halíř and Flusser 1998)
        /// on centred, scaled points; null when it can't be solved or isn't an ellipse.
        /// </summary>
        public static EyeIrisFit FitEllipse(IReadOnlyList<double[]> p)
        {
            if (p.Count < 5) return null;
            Normalise(p, out double mx, out double my, out double s);
            var s1 = new double[3, 3]; var s2 = new double[3, 3]; var s3 = new double[3, 3];
            foreach (var q in p)
            {
                double x = (q[0] - mx) / s, y = (q[1] - my) / s;
                double[] d1 = { x * x, x * y, y * y }, d2 = { x, y, 1 };
                for (int i = 0; i < 3; i++)
                    for (int j = 0; j < 3; j++) { s1[i, j] += d1[i] * d1[j]; s2[i, j] += d1[i] * d2[j]; s3[i, j] += d2[i] * d2[j]; }
            }
            var s3i = Inverse3(s3);
            if (s3i == null) return null;
            // T = -S3⁻¹ S2ᵀ; M = S1 + S2 T; then C1⁻¹ M
            var t = new double[3, 3];
            for (int i = 0; i < 3; i++) for (int j = 0; j < 3; j++) { double v = 0; for (int k = 0; k < 3; k++) v += s3i[i, k] * s2[j, k]; t[i, j] = -v; }
            var m = new double[3, 3];
            for (int i = 0; i < 3; i++) for (int j = 0; j < 3; j++) { double v = s1[i, j]; for (int k = 0; k < 3; k++) v += s2[i, k] * t[k, j]; m[i, j] = v; }
            var mm = new double[3, 3];
            for (int j = 0; j < 3; j++) { mm[0, j] = m[2, j] / 2; mm[1, j] = -m[1, j]; mm[2, j] = m[0, j] / 2; }
            double[] best = null; double bestCond = 0;
            foreach (double lambda in Eigenvalues3(mm))
            {
                var v = NullVector(mm, lambda);
                if (v == null) continue;
                double norm = v[0] * v[0] + v[1] * v[1] + v[2] * v[2], cond = (4 * v[0] * v[2] - v[1] * v[1]) / norm;
                if (cond > bestCond) { bestCond = cond; best = v; }
            }
            if (best == null) return null;
            double A = best[0], B = best[1], C = best[2];
            double D = t[0, 0] * A + t[0, 1] * B + t[0, 2] * C, E = t[1, 0] * A + t[1, 1] * B + t[1, 2] * C, F = t[2, 0] * A + t[2, 1] * B + t[2, 2] * C;
            if (A + C < 0) { A = -A; B = -B; C = -C; D = -D; E = -E; F = -F; }
            double den = B * B - 4 * A * C;
            if (!(den < 0)) return null;
            double u0 = (2 * C * D - B * E) / den, v0 = (2 * A * E - B * D) / den;
            double f0 = A * u0 * u0 + B * u0 * v0 + C * v0 * v0 + D * u0 + E * v0 + F;
            double th = 0.5 * Math.Atan2(B, A - C), ct = Math.Cos(th), st = Math.Sin(th);
            double la = A * ct * ct + B * ct * st + C * st * st, lb = A * st * st - B * ct * st + C * ct * ct;
            if (!(-f0 / la > 0) || !(-f0 / lb > 0)) return null;
            return new EyeIrisFit
            {
                Cx = mx + u0 * s, Cy = my + v0 * s, Rx = Math.Sqrt(-f0 / la) * s, Ry = Math.Sqrt(-f0 / lb) * s, AngleDeg = th * 180 / Math.PI, Ellipse = true,
            };
        }

        static void Normalise(IReadOnlyList<double[]> p, out double mx, out double my, out double s)
        {
            mx = p.Average(q => q[0]); my = p.Average(q => q[1]);
            double ax = mx, ay = my;
            s = p.Average(q => Math.Sqrt((q[0] - ax) * (q[0] - ax) + (q[1] - ay) * (q[1] - ay)));
            if (!(s > 1e-9)) s = 1;
        }

        static double Det3(double[,] a) =>
            a[0, 0] * (a[1, 1] * a[2, 2] - a[1, 2] * a[2, 1]) - a[0, 1] * (a[1, 0] * a[2, 2] - a[1, 2] * a[2, 0]) + a[0, 2] * (a[1, 0] * a[2, 1] - a[1, 1] * a[2, 0]);

        static double[,] Inverse3(double[,] a)
        {
            double det = Det3(a), scale = 0;
            foreach (double v in a) scale = Math.Max(scale, Math.Abs(v));
            if (!(Math.Abs(det) > 1e-14 * scale * scale * scale)) return null;
            var r = new double[3, 3];
            for (int i = 0; i < 3; i++)
                for (int j = 0; j < 3; j++)
                {
                    int i1 = (j + 1) % 3, i2 = (j + 2) % 3, j1 = (i + 1) % 3, j2 = (i + 2) % 3;
                    r[i, j] = (a[i1, j1] * a[i2, j2] - a[i1, j2] * a[i2, j1]) / det;
                }
            return r;
        }

        /// <summary>Solves a·x = b (3×3, partial pivoting); null when singular.</summary>
        static double[] Solve3(double[,] a, double[] b)
        {
            var m = new double[3, 4];
            double scale = 0;
            for (int i = 0; i < 3; i++) { for (int j = 0; j < 3; j++) { m[i, j] = a[i, j]; scale = Math.Max(scale, Math.Abs(a[i, j])); } m[i, 3] = b[i]; }
            for (int c = 0; c < 3; c++)
            {
                int piv = c;
                for (int r = c + 1; r < 3; r++) if (Math.Abs(m[r, c]) > Math.Abs(m[piv, c])) piv = r;
                if (!(Math.Abs(m[piv, c]) > 1e-13 * scale)) return null;
                if (piv != c) for (int k = 0; k < 4; k++) { double tmp = m[c, k]; m[c, k] = m[piv, k]; m[piv, k] = tmp; }
                for (int r = 0; r < 3; r++)
                {
                    if (r == c) continue;
                    double f = m[r, c] / m[c, c];
                    for (int k = c; k < 4; k++) m[r, k] -= f * m[c, k];
                }
            }
            return new[] { m[0, 3] / m[0, 0], m[1, 3] / m[1, 1], m[2, 3] / m[2, 2] };
        }

        /// <summary>The real eigenvalues of a 3×3 matrix: the real roots of its characteristic cubic, each polished by Newton steps.</summary>
        static List<double> Eigenvalues3(double[,] a)
        {
            double tr = a[0, 0] + a[1, 1] + a[2, 2];
            double c2 = a[0, 0] * a[1, 1] - a[0, 1] * a[1, 0] + a[0, 0] * a[2, 2] - a[0, 2] * a[2, 0] + a[1, 1] * a[2, 2] - a[1, 2] * a[2, 1];
            double det = Det3(a);
            // λ³ + pa λ² + pb λ + pc = 0
            double pa = -tr, pb = c2, pc = -det;
            double q = (3 * pb - pa * pa) / 9, r = (9 * pa * pb - 27 * pc - 2 * pa * pa * pa) / 54, disc = q * q * q + r * r;
            var roots = new List<double>();
            if (disc > 0)
            {
                double sq = Math.Sqrt(disc), s1 = Math.Sign(r + sq) * Math.Pow(Math.Abs(r + sq), 1 / 3.0), s2 = Math.Sign(r - sq) * Math.Pow(Math.Abs(r - sq), 1 / 3.0);
                roots.Add(s1 + s2 - pa / 3);
            }
            else
            {
                double th = q < 0 ? Math.Acos(Math.Max(-1, Math.Min(1, r / Math.Sqrt(-q * q * q)))) : 0, m2 = 2 * Math.Sqrt(Math.Max(0, -q));
                for (int k = 0; k < 3; k++) roots.Add(m2 * Math.Cos((th + 2 * Math.PI * k) / 3) - pa / 3);
            }
            for (int i = 0; i < roots.Count; i++)
            {
                double x = roots[i];
                for (int k = 0; k < 4; k++)
                {
                    double f = ((x + pa) * x + pb) * x + pc, df = (3 * x + 2 * pa) * x + pb;
                    if (Math.Abs(df) < 1e-300) break;
                    x -= f / df;
                }
                if (Finite(x)) roots[i] = x;
            }
            return roots;
        }

        /// <summary>A vector v with (a − λI)·v ≈ 0: the largest cross product of two of its rows; null when all vanish.</summary>
        static double[] NullVector(double[,] a, double lambda)
        {
            var rows = new double[3][];
            for (int i = 0; i < 3; i++) rows[i] = new[] { a[i, 0] - (i == 0 ? lambda : 0), a[i, 1] - (i == 1 ? lambda : 0), a[i, 2] - (i == 2 ? lambda : 0) };
            double[] best = null; double bestN = 0;
            foreach (var (i, j) in new[] { (0, 1), (0, 2), (1, 2) })
            {
                var u = rows[i]; var w = rows[j];
                double[] c = { u[1] * w[2] - u[2] * w[1], u[2] * w[0] - u[0] * w[2], u[0] * w[1] - u[1] * w[0] };
                double n = c[0] * c[0] + c[1] * c[1] + c[2] * c[2];
                if (n > bestN) { bestN = n; best = c; }
            }
            return bestN > 0 ? best : null;
        }

        /// <summary>Whether a point lies inside a polygon (even-odd rule); false for fewer than 3 points.</summary>
        public static bool Inside(IReadOnlyList<double[]> poly, double x, double y)
        {
            if (poly == null || poly.Count < 3) return false;
            bool inside = false;
            for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
            {
                double xi = poly[i][0], yi = poly[i][1], xj = poly[j][0], yj = poly[j][1];
                if ((yi > y) != (yj > y) && x < (xj - xi) * (y - yi) / (yj - yi) + xi) inside = !inside;
            }
            return inside;
        }
    }
}
