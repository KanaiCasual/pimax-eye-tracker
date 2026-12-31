// Eye tracking engine, headset slip: where the face sits in each eye camera's picture compared with where it sat in training,
// so the eye crop can follow it. A port of the app's tools\dae_eye\slip.py (the reference implementation; same
// constants, same measure, same follower). OpenCV's GaussianBlur (float, sigma 1.5: a 13-tap kernel, reflect-101 border),
// Sobel 3x3 (reflect-101), dilate and matchTemplate(TM_CCOEFF_NORMED) (imgproc/src/templmatch.cpp; Apache-2.0) are
// reimplemented here; the correlation's numerator goes through an FFT, as OpenCV's does for templates this large.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;

namespace DreamAirEye.Eye
{
    /// <summary>Where an eye's crop is moved to follow a headset slip, whole camera pixels (+x right, +y down).</summary>
    public readonly struct EyeSlipOffset : IEquatable<EyeSlipOffset>
    {
        public readonly int X, Y;
        public EyeSlipOffset(int x, int y) { X = x; Y = y; }
        public bool IsZero => X == 0 && Y == 0;
        public bool Equals(EyeSlipOffset o) => X == o.X && Y == o.Y;
        public override bool Equals(object o) => o is EyeSlipOffset s && Equals(s);
        public override int GetHashCode() => X * 397 ^ Y;
        public override string ToString() => X.ToString(CultureInfo.InvariantCulture) + ", " + Y.ToString(CultureInfo.InvariantCulture);
    }

    public enum EyeSlipState { NoReference, Capturing, Following }

    /// <summary>
    /// What a slip follower is doing, as the Eye page and the live view say it: no reference yet, measuring (taking a live reference,
    /// or no good measure since the last start), following, held at the camera edge (the face sits further than the largest offset),
    /// or the eye hidden (the last measure did not match: lids shut, the headset off).
    /// </summary>
    public enum EyeSlipCondition { NoReference, Measuring, Following, AtEdge, EyeHidden }

    /// <summary>One measure: how far the face sits from the reference (camera px, +x right, +y down) and how well it matched (1 = the same picture).</summary>
    public struct EyeSlipMeasure
    {
        public double Dx, Dy, Peak;
    }

    /// <summary>One eye's slip follower as the engine publishes it.</summary>
    public struct EyeSlipStatus
    {
        /// <summary>Following runs for this eye: the switch is on and the model crops each eye (a v3 model).</summary>
        public bool Active;
        public EyeSlipState State;
        /// <summary>The offset the model's input is made with.</summary>
        public EyeSlipOffset Offset;
        /// <summary>The reference is the trainer's (model_meta.json), not one taken live.</summary>
        public bool Trained;
        /// <summary>The last measure's match (NaN before the first).</summary>
        public double Peak;
        /// <summary>What the follower is doing (<see cref="EyeSlipCondition"/>).</summary>
        public EyeSlipCondition Condition;
    }

    /// <summary>
    /// How much one camera picture looks like the eye of a slip reference (<see cref="EyeSlipReference.Score"/>): the match
    /// (<see cref="EyeSlipMeasure.Peak"/> of the picture as it is), its mean brightness and its mean gradient (outside the camera-fixed
    /// bright spots), each as a fraction of the reference's.
    /// </summary>
    public struct EyePresenceScore
    {
        public double Peak, Bright, Grad;
    }

    /// <summary>One eye's presence detector as the engine publishes it.</summary>
    public struct EyePresenceStatus
    {
        /// <summary>The detector has a reference of the user's eye (the trainer's, or one taken at a calibration); without one the eye counts as present.</summary>
        public bool Known;
        /// <summary>An eye is in front of the camera (true while not <see cref="Known"/>). Closed eyes and blinks are present.</summary>
        public bool Present;
        /// <summary>The last score against the user's eye (of the last frame without a pupil or iris found); NaN before the first.</summary>
        public double Peak, Bright, Grad;
        /// <summary>The pupil or iris finder was confident on the last frame looked at: an eye, whoever's it is.</summary>
        public bool Found;
    }

    /// <summary>A model that may carry the trainer's slip references (model_meta.json "slip_reference").</summary>
    public interface IEyeSlipSource
    {
        /// <summary>Changes with every model load.</summary>
        int Version { get; }
        /// <summary>The running model's reference for one eye; null when it has none (an older model, or an eye left out).</summary>
        EyeSlipReference SlipReference(bool right);
    }

    /// <summary>
    /// Where the face sat: one eye's mean open-eye picture (8-bit), its camera-fixed bright spots and the central patch of its
    /// gradient the measure searches for (slip.py Reference).
    /// </summary>
    public sealed class EyeSlipReference
    {
        public const string Format = "dae-slip-ref-1";
        /// <summary>A mean brightness above this is a camera-fixed bright spot (the LED reflections): left out ...</summary>
        public const float Sat = 200f;
        /// <summary>... and this many pixels around it (dilation kernel size).</summary>
        public const int SatGrow = 5;
        /// <summary>The patch leaves out this much of each side: the largest slip that can be measured.</summary>
        public const double BorderFrac = 0.2;

        public readonly int Width, Height, Border;
        readonly byte[] gray;
        readonly bool[] mask;
        // the patch's FFT (zero-mean, zero-padded to fftH x fftW) and its norm: the numerator and half the denominator
        readonly int patchW, patchH, fftW, fftH;
        readonly double[] patchRe, patchIm;
        readonly double patchNorm;
        readonly bool flat;
        // the reference's own mean brightness and mean gradient outside the bright spots, for Score
        readonly double meanGray, meanGrad;

        /// <summary>The reference's 8-bit picture, row-major (a copy).</summary>
        public byte[] Gray => (byte[])gray.Clone();

        public static int BorderOf(int width, int height) => (int)Math.Round(BorderFrac * Math.Min(width, height), MidpointRounding.ToEven);

        public EyeSlipReference(byte[] gray, int width, int height)
        {
            if (gray == null || width < 1 || height < 1 || gray.Length != width * height) throw new ArgumentException("gray must be width x height bytes");
            Width = width; Height = height;
            this.gray = (byte[])gray.Clone();
            Border = BorderOf(width, height);
            mask = BrightMask(this.gray, width, height);
            var g = new float[width * height];
            for (int i = 0; i < g.Length; i++) g[i] = this.gray[i];
            var scratch = new EyeSlipScratch();
            var grad = new float[g.Length];
            Prep(g, mask, width, height, grad, scratch);
            patchW = width - 2 * Border; patchH = height - 2 * Border;
            fftW = Fft.Pow2(width); fftH = Fft.Pow2(height);
            double sum = 0;
            for (int y = 0; y < patchH; y++)
                for (int x = 0; x < patchW; x++) sum += grad[(y + Border) * width + x + Border];
            double mean = sum / (patchW * patchH), sq = 0;
            patchRe = new double[fftW * fftH]; patchIm = new double[fftW * fftH];
            for (int y = 0; y < patchH; y++)
                for (int x = 0; x < patchW; x++)
                {
                    double v = grad[(y + Border) * width + x + Border] - mean;
                    patchRe[y * fftW + x] = v; sq += v * v;
                }
            // OpenCV: a flat template matches everywhere equally (TM_CCOEFF_NORMED gives 1)
            flat = sq < double.Epsilon;
            patchNorm = Math.Sqrt(sq);
            Fft.Forward2D(patchRe, patchIm, fftW, fftH, patchH, scratch);
            meanGray = MeanOf(g, grad, mask, out meanGrad);
        }

        /// <summary>A picture's mean brightness, and the mean of its gradient <paramref name="grad"/> outside the bright spots.</summary>
        static double MeanOf(float[] picture, float[] grad, bool[] mask, out double gradMean)
        {
            double sb = 0, sg = 0;
            int k = 0;
            for (int i = 0; i < picture.Length; i++)
            {
                sb += picture[i];
                if (!mask[i]) { sg += grad[i]; k++; }
            }
            gradMean = k > 0 ? sg / k : 0;
            return sb / picture.Length;
        }

        /// <summary>
        /// How much <paramref name="picture"/> (one camera frame of this size, float) looks like this eye: the match wherever the face
        /// sits within the border, and its brightness and gradient as fractions of the reference's (1 when the reference has none).
        /// <see cref="EyePresence"/> tells an eye from an empty view with it.
        /// </summary>
        public EyePresenceScore Score(float[] picture, EyeSlipScratch scratch = null)
        {
            scratch = scratch ?? new EyeSlipScratch();
            var m = Measure(picture, scratch);
            double bright = MeanOf(picture, scratch.Floats(0, Width * Height), mask, out double grad); // Measure leaves the picture's gradient in slot 0
            return new EyePresenceScore { Peak = m.Peak, Bright = meanGray > 1e-6 ? bright / meanGray : 1.0, Grad = meanGrad > 1e-9 ? grad / meanGrad : 1.0 };
        }

        /// <summary>A live reference from a mean picture (float, as summed): rounded to 8 bits as slip.py does (clip(mean + 0.5) truncated).</summary>
        public static EyeSlipReference FromMean(float[] mean, int width, int height)
        {
            var g = new byte[width * height];
            for (int i = 0; i < g.Length; i++)
            {
                float v = mean[i] + 0.5f;
                g[i] = v <= 0f ? (byte)0 : v >= 255f ? (byte)255 : (byte)(int)v;
            }
            return new EyeSlipReference(g, width, height);
        }

        /// <summary>One eye's reference as model_meta.json carries it ({"format", "width", "height", "gray": base64}); null when it isn't one this code reads.</summary>
        public static EyeSlipReference FromJson(object o)
        {
            if (!(o is IDictionary<string, object> d)) return null;
            try
            {
                if (!d.TryGetValue("format", out var f) || f as string != Format) return null;
                if (!d.TryGetValue("width", out var wo) || !d.TryGetValue("height", out var ho) || !d.TryGetValue("gray", out var go) || !(go is string b64)) return null;
                if (wo == null || ho == null || wo is bool || ho is bool || wo is string || ho is string) return null;
                double wd = EyeConfig.Number(wo), hd = EyeConfig.Number(ho);
                if (wd != Math.Floor(wd) || hd != Math.Floor(hd) || wd < 20 || hd < 20 || wd > 4096 || hd > 4096) return null;
                int w = (int)wd, h = (int)hd;
                var px = Convert.FromBase64String(b64);
                return px.Length == w * h ? new EyeSlipReference(px, w, h) : null;
            }
            catch (FormatException) { return null; }
            catch (InvalidCastException) { return null; }
            catch (OverflowException) { return null; }
        }

        /// <summary>The trainer's reference for one eye from a model_meta.json; null for an older model or an eye it left out.</summary>
        public static EyeSlipReference FromMeta(IReadOnlyDictionary<string, object> meta, bool right)
        {
            if (meta == null || !meta.TryGetValue("slip_reference", out var s) || !(s is IDictionary<string, object> refs)) return null;
            return refs.TryGetValue(right ? "right" : "left", out var r) ? FromJson(r) : null;
        }

        /// <summary>
        /// How far the face in <paramref name="mean"/> (a picture of this size, float) sits from the reference, camera px; the
        /// camera-fixed spots stay where the reference has them. <paramref name="scratch"/>: buffers of one caller at a time.
        /// </summary>
        public EyeSlipMeasure Measure(float[] mean, EyeSlipScratch scratch = null)
        {
            if (mean == null || mean.Length != Width * Height) throw new ArgumentException("mean must be a picture of the reference's size");
            scratch = scratch ?? new EyeSlipScratch();
            int w = Width, h = Height, rw = w - patchW + 1, rh = h - patchH + 1, n = fftW * fftH;
            var g = scratch.Floats(0, w * h);
            Prep(mean, mask, w, h, g, scratch);
            // numerator: the gradient cross-correlated with the zero-mean patch, through the FFT
            var re = scratch.Doubles(0, n); var im = scratch.Doubles(1, n);
            Array.Clear(re, 0, n); Array.Clear(im, 0, n);
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++) re[y * fftW + x] = g[y * w + x];
            Fft.Forward2D(re, im, fftW, fftH, h, scratch);
            for (int i = 0; i < n; i++)
            {
                double a = re[i], b = im[i], c = patchRe[i], d = patchIm[i];
                re[i] = a * c + b * d; im[i] = b * c - a * d;
            }
            Fft.Inverse2D(re, im, fftW, fftH, rh, scratch);
            // denominator: each window's sum and sum of squares from integral images (double, as OpenCV)
            int iw = w + 1;
            var s1 = scratch.Doubles(2, iw * (h + 1)); var s2 = scratch.Doubles(3, iw * (h + 1));
            for (int x = 0; x < iw; x++) { s1[x] = 0; s2[x] = 0; }
            for (int y = 0; y < h; y++)
            {
                double r1 = 0, r2 = 0;
                int o = (y + 1) * iw, p = y * iw;
                s1[o] = 0; s2[o] = 0;
                for (int x = 0; x < w; x++)
                {
                    double v = g[y * w + x];
                    r1 += v; r2 += v * v;
                    s1[o + x + 1] = s1[p + x + 1] + r1; s2[o + x + 1] = s2[p + x + 1] + r2;
                }
            }
            double area = patchW * patchH, invArea = 1.0 / area, scale = 1.0 / n;
            var res = scratch.Floats(1, rw * rh);
            for (int y = 0; y < rh; y++)
                for (int x = 0; x < rw; x++)
                {
                    if (flat) { res[y * rw + x] = 1f; continue; }
                    int a0 = y * iw + x, a1 = y * iw + x + patchW, b0 = (y + patchH) * iw + x, b1 = (y + patchH) * iw + x + patchW;
                    double sum = s1[b1] - s1[b0] - s1[a1] + s1[a0];
                    double sum2 = s2[b1] - s2[b0] - s2[a1] + s2[a0];
                    double num = re[y * fftW + x] * scale;
                    double t = Math.Sqrt(Math.Max(sum2 - sum * sum * invArea, 0)) * patchNorm;
                    if (Math.Abs(num) < t) num /= t;
                    else if (Math.Abs(num) < t * 1.125) num = num > 0 ? 1 : -1;
                    else num = 0;
                    res[y * rw + x] = (float)num;
                }
            // the best match (the first of equals, as minMaxLoc), then a parabola through it and its neighbours per axis
            int bx = 0, by = 0; float best = float.NegativeInfinity;
            for (int y = 0; y < rh; y++)
                for (int x = 0; x < rw; x++)
                    if (res[y * rw + x] > best) { best = res[y * rw + x]; bx = x; by = y; }
            double dx = bx > 0 && bx < rw - 1 ? Parabola(res[by * rw + bx - 1], res[by * rw + bx], res[by * rw + bx + 1]) : 0.0;
            double dy = by > 0 && by < rh - 1 ? Parabola(res[(by - 1) * rw + bx], res[by * rw + bx], res[(by + 1) * rw + bx]) : 0.0;
            return new EyeSlipMeasure { Dx = bx + dx - Border, Dy = by + dy - Border, Peak = best };
        }

        static double Parabola(double a, double b, double c)
        {
            double d = a - 2.0 * b + c;
            return Math.Abs(d) < 1e-9 ? 0.0 : Math.Max(-0.5, Math.Min(0.5, 0.5 * (a - c) / d));
        }

        /// <summary>Camera-fixed bright spots: above <see cref="Sat"/>, grown by a 5x5 dilation (pixels outside the frame add nothing).</summary>
        static bool[] BrightMask(byte[] g, int w, int h)
        {
            int r = SatGrow / 2;
            var rows = new bool[w * h];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    bool any = false;
                    for (int k = Math.Max(0, x - r), e = Math.Min(w - 1, x + r); k <= e && !any; k++) any = g[y * w + k] > Sat;
                    rows[y * w + x] = any;
                }
            var m = new bool[w * h];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    bool any = false;
                    for (int k = Math.Max(0, y - r), e = Math.Min(h - 1, y + r); k <= e && !any; k++) any = rows[k * w + x];
                    m[y * w + x] = any;
                }
            return m;
        }

        /// <summary>A mean picture to the gradient magnitude the match uses: Gaussian, Sobel magnitude, Gaussian; zero on the bright spots.</summary>
        static void Prep(float[] src, bool[] mask, int w, int h, float[] dst, EyeSlipScratch s)
        {
            int n = w * h;
            var a = s.Floats(2, n); var b = s.Floats(3, n); var gx = s.Floats(4, n); var gy = s.Floats(5, n);
            Filters.Gaussian(src, a, b, w, h);
            Filters.Sobel(a, gx, gy, b, w, h);
            for (int i = 0; i < n; i++) a[i] = (float)Math.Sqrt(gx[i] * gx[i] + gy[i] * gy[i]);
            Filters.Gaussian(a, dst, b, w, h);
            for (int i = 0; i < n; i++) if (mask[i]) dst[i] = 0f;
        }
    }

    /// <summary>Buffers for <see cref="EyeSlipReference.Measure"/>, kept between measures; one caller at a time.</summary>
    public sealed class EyeSlipScratch
    {
        readonly float[][] floats = new float[6][];
        readonly double[][] doubles = new double[6][];
        internal float[] Floats(int slot, int n) => floats[slot] != null && floats[slot].Length >= n ? floats[slot] : (floats[slot] = new float[n]);
        internal double[] Doubles(int slot, int n) => doubles[slot] != null && doubles[slot].Length >= n ? doubles[slot] : (doubles[slot] = new double[n]);
    }

    /// <summary>OpenCV's float GaussianBlur (sigma 1.5) and Sobel 3x3, both with the reflect-101 border.</summary>
    static class Filters
    {
        public const double Sigma = 1.5;
        /// <summary>OpenCV's size for a float image: round(sigma * 4 * 2 + 1) | 1 = 13.</summary>
        public static readonly int Size = (int)Math.Round(Sigma * 4 * 2 + 1, MidpointRounding.AwayFromZero) | 1;
        static readonly float[] kernel = Kernel(Size, Sigma);

        /// <summary>getGaussianKernel for CV_32F: exp(-x²/2σ²) in double, stored as float, then normalised.</summary>
        static float[] Kernel(int n, double sigma)
        {
            var k = new float[n];
            double s2 = -0.5 / (sigma * sigma), sum = 0;
            for (int i = 0; i < n; i++) { double x = i - (n - 1) * 0.5; k[i] = (float)Math.Exp(s2 * x * x); sum += k[i]; }
            sum = 1.0 / sum;
            for (int i = 0; i < n; i++) k[i] = (float)(k[i] * sum);
            return k;
        }

        /// <summary>BORDER_REFLECT_101: gfedcb|abcdefgh|gfedcba.</summary>
        public static int Reflect101(int p, int n)
        {
            if (n == 1) return 0;
            while ((uint)p >= (uint)n) p = p < 0 ? -p : 2 * n - 2 - p;
            return p;
        }

        static int[] Index(int n, int r)
        {
            var t = new int[n + 2 * r];
            for (int i = 0; i < t.Length; i++) t[i] = Reflect101(i - r, n);
            return t;
        }

        public static void Gaussian(float[] src, float[] dst, float[] tmp, int w, int h)
        {
            var k = kernel;
            int r = k.Length / 2, taps = k.Length;
            var xi = Index(w, r);
            for (int y = 0; y < h; y++)
            {
                int o = y * w;
                for (int x = 0; x < w; x++)
                {
                    float s = 0f;
                    for (int i = 0; i < taps; i++) s += k[i] * src[o + xi[x + i]];
                    tmp[o + x] = s;
                }
            }
            var yi = Index(h, r);
            for (int y = 0; y < h; y++)
            {
                int o = y * w;
                for (int x = 0; x < w; x++) dst[o + x] = 0f;
                for (int i = 0; i < taps; i++)
                {
                    int p = yi[y + i] * w;
                    float c = k[i];
                    for (int x = 0; x < w; x++) dst[o + x] += c * tmp[p + x];
                }
            }
        }

        /// <summary>Sobel 3x3, unscaled: gx = [-1 0 1] across, [1 2 1] down; gy the other way round.</summary>
        public static void Sobel(float[] src, float[] gx, float[] gy, float[] tmp, int w, int h)
        {
            var xi = Index(w, 1);
            var yi = Index(h, 1);
            // across: the difference (to gx's rows) and the smoothing (to tmp)
            for (int y = 0; y < h; y++)
            {
                int o = y * w;
                for (int x = 0; x < w; x++)
                {
                    float l = src[o + xi[x]], c = src[o + x], rr = src[o + xi[x + 2]];
                    gy[o + x] = rr - l;
                    tmp[o + x] = l + 2f * c + rr;
                }
            }
            for (int y = 0; y < h; y++)
            {
                int o = y * w, u = yi[y] * w, d = yi[y + 2] * w;
                for (int x = 0; x < w; x++)
                {
                    gx[o + x] = gy[u + x] + 2f * gy[o + x] + gy[d + x];
                }
            }
            for (int y = 0; y < h; y++)
            {
                int o = y * w, u = yi[y] * w, d = yi[y + 2] * w;
                for (int x = 0; x < w; x++) gy[o + x] = tmp[d + x] - tmp[u + x];
            }
        }
    }

    /// <summary>Radix-2 complex FFT on row-major double planes (rows of width w, a power of two; columns of height h, a power of two).</summary>
    sealed class Fft
    {
        readonly int n;
        readonly int[] rev;
        readonly double[] cos, sin;
        static readonly Dictionary<int, Fft> cache = new Dictionary<int, Fft>();

        public static int Pow2(int v) { int p = 1; while (p < v) p <<= 1; return p; }

        static Fft Of(int n)
        {
            lock (cache)
            {
                if (!cache.TryGetValue(n, out var f)) cache[n] = f = new Fft(n);
                return f;
            }
        }

        Fft(int n)
        {
            this.n = n;
            int bits = 0;
            while ((1 << bits) < n) bits++;
            rev = new int[n];
            for (int i = 0; i < n; i++)
            {
                int r = 0;
                for (int b = 0; b < bits; b++) if ((i & (1 << b)) != 0) r |= 1 << (bits - 1 - b);
                rev[i] = r;
            }
            cos = new double[Math.Max(1, n / 2)]; sin = new double[Math.Max(1, n / 2)];
            for (int k = 0; k < n / 2; k++) { cos[k] = Math.Cos(2 * Math.PI * k / n); sin[k] = Math.Sin(2 * Math.PI * k / n); }
        }

        /// <summary>One transform of n values at re[off..], im[off..]: forward e^(-2πi kn/N), inverse unscaled.</summary>
        void Run(double[] re, double[] im, int off, bool inverse)
        {
            for (int i = 0; i < n; i++)
            {
                int j = rev[i];
                if (j > i)
                {
                    double tr = re[off + i]; re[off + i] = re[off + j]; re[off + j] = tr;
                    double ti = im[off + i]; im[off + i] = im[off + j]; im[off + j] = ti;
                }
            }
            double sign = inverse ? 1 : -1;
            for (int size = 2; size <= n; size <<= 1)
            {
                int half = size >> 1, step = n / size;
                for (int s = 0; s < n; s += size)
                    for (int k = 0, t = 0; k < half; k++, t += step)
                    {
                        double wr = cos[t], wi = sign * sin[t];
                        int a = off + s + k, b = a + half;
                        double xr = re[b] * wr - im[b] * wi, xi = re[b] * wi + im[b] * wr;
                        re[b] = re[a] - xr; im[b] = im[a] - xi;
                        re[a] += xr; im[a] += xi;
                    }
            }
        }

        void Columns(double[] re, double[] im, int w, bool inverse, EyeSlipScratch s)
        {
            var cr = s.Doubles(4, n); var ci = s.Doubles(5, n);
            for (int x = 0; x < w; x++)
            {
                for (int y = 0; y < n; y++) { cr[y] = re[y * w + x]; ci[y] = im[y * w + x]; }
                Run(cr, ci, 0, inverse);
                for (int y = 0; y < n; y++) { re[y * w + x] = cr[y]; im[y * w + x] = ci[y]; }
            }
        }

        /// <summary>2-D forward transform of a w x h plane whose rows from <paramref name="rows"/> on are zero.</summary>
        public static void Forward2D(double[] re, double[] im, int w, int h, int rows, EyeSlipScratch s)
        {
            var fr = Of(w);
            for (int y = 0; y < rows; y++) fr.Run(re, im, y * w, false);
            Of(h).Columns(re, im, w, false, s);
        }

        /// <summary>2-D inverse transform (unscaled) of a w x h plane; only the first <paramref name="rows"/> rows of the result are made.</summary>
        public static void Inverse2D(double[] re, double[] im, int w, int h, int rows, EyeSlipScratch s)
        {
            Of(h).Columns(re, im, w, true, s);
            var fr = Of(w);
            for (int y = 0; y < rows; y++) fr.Run(re, im, y * w, true);
        }
    }

    /// <summary>
    /// One eye's slip follower (slip.py SlipFollower): fed every camera frame with the eye's openness; <see cref="Offset"/> is where
    /// the crop should move. Open frames are summed per half second; each window of at least 10 is measured against the reference,
    /// the median of the last 5 good measures is the target, and the offset moves toward it at a limited speed past a small
    /// deadband, never further than the reference's border. Without a reference it takes one live when asked (<see cref="Capture"/>).
    /// With <c>background</c> the measures and the live reference are made on the thread pool and taken at the next frame, so a
    /// frame never waits for one; without, they happen inside <see cref="Feed(byte[], int, int, double, double)"/> as in slip.py.
    /// </summary>
    public sealed class EyeSlipFollower
    {
        public const double OpenMin = 0.6, WindowS = 0.5, PeakMin = 0.5, DeadbandPx = 1.5, RatePxS = 15.0;
        public const int MinFrames = 10, Keep = 5, CaptureFrames = 120;
        /// <summary>After <see cref="Reacquire"/>: shorter windows of fewer frames and a faster offset, until this long after the first good measure.</summary>
        public const double ReacquireS = 2.0, ReacquireWindowS = 0.25, ReacquireRatePxS = 60.0;
        public const int ReacquireMinFrames = 5;

        readonly double maxPx;
        readonly bool background;
        readonly List<(double X, double Y)> measures = new List<(double, double)>();
        readonly EyeSlipScratch scratch = new EyeSlipScratch();
        EyeSlipReference reference;
        bool hasTarget;
        double targetX, targetY;
        float[] sum, mean;
        int count;
        double t0, tLast = double.NaN;
        bool capturing, capturePending, captureSure, sure, clamped, reacquiring;
        double fastUntil = double.PositiveInfinity;
        float[] capSum;
        int capN, capW, capH;
        // background work: one at a time; a result made for an older generation (a reset or a capture since) is dropped
        int measureGen, captureGen;
        volatile bool busy;
        Pending pending;

        sealed class Pending
        {
            public int Gen;
            public bool Capture;
            public EyeSlipMeasure Measure;
            public EyeSlipReference Reference;
        }

        /// <param name="maxPx">The largest offset either way; NaN for the reference's border (slip.py's default).</param>
        public EyeSlipFollower(EyeSlipReference reference = null, double maxPx = double.NaN, bool background = false)
        {
            this.reference = reference;
            this.maxPx = maxPx;
            this.background = background;
            Trained = reference != null;
        }

        public EyeSlipReference Reference => reference;
        /// <summary>The reference is the trainer's: it says where the model learned the eye and is never replaced by a live one.</summary>
        public bool Trained { get; }
        public double OffsetX { get; private set; }
        public double OffsetY { get; private set; }
        /// <summary>The crop's offset, rounded to whole pixels (half to even, as Python's round).</summary>
        public EyeSlipOffset Offset => new EyeSlipOffset((int)Math.Round(OffsetX, MidpointRounding.ToEven), (int)Math.Round(OffsetY, MidpointRounding.ToEven));
        /// <summary>The last measure's match; NaN before the first.</summary>
        public double Peak { get; private set; } = double.NaN;
        /// <summary>Where the offset is heading; null before the first good measure.</summary>
        public (double X, double Y)? Target => hasTarget ? (targetX, targetY) : ((double, double)?)null;
        /// <summary>Good measures kept for the target (at most <see cref="Keep"/>).</summary>
        public int Measures => measures.Count;
        public EyeSlipState State => capturing ? EyeSlipState.Capturing : reference != null ? EyeSlipState.Following : EyeSlipState.NoReference;

        /// <summary>
        /// The reference is surely of the user's eye: the trainer's, or a live one taken at a calibration (not the one taken by itself
        /// after tracking starts, which may be of an empty view). Only such a reference tells an eye from no eye (<see cref="EyePresence"/>).
        /// </summary>
        public bool Sure => Trained || (sure && reference != null);

        /// <summary>What the follower is doing now (<see cref="EyeSlipCondition"/>).</summary>
        public EyeSlipCondition Condition =>
            capturing ? EyeSlipCondition.Measuring
            : reference == null ? EyeSlipCondition.NoReference
            : Peak < PeakMin ? EyeSlipCondition.EyeHidden
            : !hasTarget ? EyeSlipCondition.Measuring
            : clamped ? EyeSlipCondition.AtEdge
            : EyeSlipCondition.Following;

        /// <summary>
        /// Takes a new live reference from the next open frames (a calibration: where the headset sits now is right). A trained
        /// reference is kept: it says where the model learned the eye. <paramref name="calibration"/>: asked at a calibration, so the
        /// reference is surely of the user's eye (<see cref="Sure"/>).
        /// </summary>
        public void Capture(bool calibration = false)
        {
            if (Trained) return;
            capturing = true; capturePending = false; captureSure = calibration;
            capSum = null; capN = 0;
            captureGen++; measureGen++;
        }

        public void Reset()
        {
            OffsetX = OffsetY = 0;
            hasTarget = false; clamped = false; reacquiring = false;
            Peak = double.NaN;
            measures.Clear();
            count = 0;
            measureGen++;
        }

        /// <summary>
        /// The headset was put back on (or the eye came back into view): the measures from before are dropped, and until
        /// <see cref="ReacquireS"/> after the first good measure from now the windows are <see cref="ReacquireWindowS"/> long and the
        /// offset moves at <see cref="ReacquireRatePxS"/>, so the crop finds the eye again within a second or two. The offset itself
        /// stays where it was until then.
        /// </summary>
        public void Reacquire()
        {
            hasTarget = false; clamped = false;
            measures.Clear();
            count = 0;
            measureGen++;
            reacquiring = true; fastUntil = double.PositiveInfinity;
        }

        bool Fast => reacquiring && !(tLast >= fastUntil);

        public void Feed(GrayFrame gray, double openness, double t) =>
            Feed(gray?.Pixels, gray?.Width ?? 0, gray?.Height ?? 0, openness, t);

        /// <summary>One camera frame (8-bit, row-major; null when none) with the eye's openness now (NaN when not known), at <paramref name="t"/> seconds.</summary>
        public void Feed(byte[] px, int w, int h, double openness, double t)
        {
            TakePending();
            double dt = double.IsNaN(tLast) ? 0.0 : Math.Max(0.0, Math.Min(0.5, t - tLast));
            tLast = t;
            if (reacquiring && t >= fastUntil) reacquiring = false;
            Step(dt);
            if (px == null || !(openness >= OpenMin)) return;
            if (capturing) { FeedCapture(px, w, h); return; }
            if (reference == null || w != reference.Width || h != reference.Height) return;
            int n = w * h;
            if (count == 0)
            {
                if (sum == null || sum.Length != n) sum = new float[n]; else Array.Clear(sum, 0, n);
                t0 = t;
            }
            for (int i = 0; i < n; i++) sum[i] += px[i];
            count++;
            bool fast = Fast;
            if (t - t0 >= (fast ? ReacquireWindowS : WindowS))
            {
                if (count >= (fast ? ReacquireMinFrames : MinFrames)) MeasureWindow(n);
                count = 0;
            }
        }

        void MeasureWindow(int n)
        {
            if (background && busy) return; // the last one still runs (it takes milliseconds; windows are half a second)
            if (mean == null || mean.Length != n) mean = new float[n];
            float c = count;
            for (int i = 0; i < n; i++) mean[i] = sum[i] / c;
            if (!background) { Apply(reference.Measure(mean, scratch)); return; }
            var r = reference; var m = mean; int gen = measureGen;
            busy = true;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { Volatile.Write(ref pending, new Pending { Gen = gen, Measure = r.Measure(m, scratch) }); }
                finally { busy = false; }
            });
        }

        void FeedCapture(byte[] px, int w, int h)
        {
            if (capturePending) return;
            int n = w * h;
            if (capSum == null || capW != w || capH != h) { capSum = new float[n]; capN = 0; capW = w; capH = h; }
            for (int i = 0; i < n; i++) capSum[i] += px[i];
            capN++;
            if (capN < CaptureFrames || (background && busy)) return; // busy: a measure from before still runs (milliseconds)
            var m = new float[n];
            float c = capN;
            for (int i = 0; i < n; i++) m[i] = capSum[i] / c;
            capSum = null;
            if (!background) { TakeReference(EyeSlipReference.FromMean(m, w, h)); return; }
            capturePending = true;
            int gen = captureGen;
            busy = true;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { Volatile.Write(ref pending, new Pending { Gen = gen, Capture = true, Reference = EyeSlipReference.FromMean(m, w, h) }); }
                finally { busy = false; }
            });
        }

        void TakePending()
        {
            if (!background || Volatile.Read(ref pending) == null) return;
            var p = Interlocked.Exchange(ref pending, null);
            if (p == null) return;
            if (p.Capture) { if (p.Gen == captureGen && capturing) TakeReference(p.Reference); }
            else if (p.Gen == measureGen && reference != null && !capturing) Apply(p.Measure);
        }

        void TakeReference(EyeSlipReference r)
        {
            reference = r;
            sure = captureSure;
            capturing = capturePending = false;
            Reset();
        }

        void Apply(EyeSlipMeasure m)
        {
            Peak = m.Peak;
            if (!(m.Peak >= PeakMin)) return;
            measures.Add((m.Dx, m.Dy));
            if (measures.Count > Keep) measures.RemoveRange(0, measures.Count - Keep);
            double tx = Median(0), ty = Median(1);
            double lim = double.IsNaN(maxPx) ? reference.Border : maxPx;
            targetX = Math.Max(-lim, Math.Min(lim, tx)); targetY = Math.Max(-lim, Math.Min(lim, ty));
            clamped = Math.Abs(tx) > lim || Math.Abs(ty) > lim;
            hasTarget = true;
            if (reacquiring && double.IsPositiveInfinity(fastUntil)) fastUntil = (double.IsNaN(tLast) ? 0 : tLast) + ReacquireS;
        }

        /// <summary>numpy's median of the kept measures on one axis (the mean of the middle two for an even count).</summary>
        double Median(int axis)
        {
            var v = new double[measures.Count];
            for (int i = 0; i < v.Length; i++) v[i] = axis == 0 ? measures[i].X : measures[i].Y;
            Array.Sort(v);
            int k = v.Length / 2;
            return v.Length % 2 == 1 ? v[k] : (v[k - 1] + v[k]) / 2.0;
        }

        void Step(double dt)
        {
            if (!hasTarget || dt <= 0) return;
            double ex = targetX - OffsetX, ey = targetY - OffsetY;
            double dist = Hypot(ex, ey);
            if (dist <= DeadbandPx) return;
            double k = Math.Min(1.0, (Fast ? ReacquireRatePxS : RatePxS) * dt / dist);
            OffsetX += ex * k;
            OffsetY += ey * k;
        }

        static double Hypot(double a, double b)
        {
            a = Math.Abs(a); b = Math.Abs(b);
            if (a < b) { var t = a; a = b; b = t; }
            if (a == 0) return 0;
            double r = b / a;
            return a * Math.Sqrt(1 + r * r);
        }

        /// <summary>An offset in words: "0 px", "3 px right, 1 px down".</summary>
        public static string Words(EyeSlipOffset o)
        {
            if (o.IsZero) return "0 px";
            var axes = new List<string>();
            if (o.X != 0) axes.Add(Math.Abs(o.X).ToString(CultureInfo.CurrentCulture) + " px " + (o.X > 0 ? "right" : "left"));
            if (o.Y != 0) axes.Add(Math.Abs(o.Y).ToString(CultureInfo.CurrentCulture) + " px " + (o.Y > 0 ? "down" : "up"));
            return string.Join(", ", axes);
        }

        /// <summary>A condition in words, as the Eye page, the live view and the log say it.</summary>
        public static string Words(EyeSlipCondition c)
        {
            switch (c)
            {
                case EyeSlipCondition.NoReference: return "no reference yet";
                case EyeSlipCondition.Measuring: return "measuring";
                case EyeSlipCondition.AtEdge: return "held at the camera edge";
                case EyeSlipCondition.EyeHidden: return "eye hidden";
                default: return "following";
            }
        }

        /// <summary>
        /// What the Eye page says about the followers: while an eye is followed, each followed eye's offset in camera pixels (0 px
        /// too) and, when not plainly following, what it is doing; else that a reference is being taken, or that there is none yet;
        /// null when following is off.
        /// </summary>
        public static string Describe(EyeSlipStatus left, EyeSlipStatus right)
        {
            if (!left.Active && !right.Active) return null;
            var parts = new List<string>();
            foreach (var (s, name) in new[] { (left, "left"), (right, "right") })
            {
                if (!s.Active || s.State != EyeSlipState.Following) continue;
                parts.Add(name + " " + Words(s.Offset) + (s.Condition == EyeSlipCondition.Following ? "" : " (" + Words(s.Condition) + ")"));
            }
            if (parts.Count > 0) return "Following a headset slip: " + string.Join("; ", parts) + ".";
            if ((left.Active && left.State == EyeSlipState.Capturing) || (right.Active && right.State == EyeSlipState.Capturing)) return "Headset slip: learning where your eyes sit…";
            if ((left.Active && left.State == EyeSlipState.NoReference) || (right.Active && right.State == EyeSlipState.NoReference)) return "Headset slip: no reference yet. It is taken at your next calibration.";
            return null;
        }

        /// <summary>The log's line about the followers: each eye's offset, what it is doing and the last match.</summary>
        public static string LogLine(EyeSlipStatus left, EyeSlipStatus right)
        {
            string Eye(EyeSlipStatus s, string name) => name + " " + Words(s.Offset) + ", " + Words(s.Condition)
                + (double.IsNaN(s.Peak) ? "" : " (match " + s.Peak.ToString("0.00", CultureInfo.InvariantCulture) + ")");
            return "headset slip: " + Eye(left, "left") + "; " + Eye(right, "right") + ".";
        }
    }

    /// <summary>
    /// One eye's presence detector: is an eye in front of the camera, or nothing (nobody has the headset on)? About every
    /// <see cref="IntervalS"/> the newest camera frame is looked at: first the pupil and iris finders on the model's input
    /// (<see cref="EyePupil.Find"/>, <see cref="EyeIris.Find"/>; anyone's open eye, about 1.2 ms), and only when neither is confident
    /// it is scored against the user's eye (<see cref="EyeSlipReference.Score"/>, whatever the lids do; about 3 to 5 ms). Nothing
    /// found and a <see cref="Dim"/> view for <see cref="OffS"/> makes the eye absent; nothing found and no match in a bright,
    /// detailed view (<see cref="Empty"/>) only after <see cref="OffBrightS"/> (someone else's closed or squinting eye looks like
    /// that); a frame with either for <see cref="OnS"/> makes it present again. Without a reference nothing is known and the eye is
    /// present. Frames missing for more than <see cref="GapS"/> are not counted either way: a run of scores starts again after them.
    /// <para>
    /// Measured on all 15 of the user's recordings (every phase, single frames): the match never went below 0.37 (looking far to
    /// the side), closed and tightly closed eyes 0.44, blinks, winks and squints 0.46; brightness never below 0.67 and gradient never
    /// below 0.75 of the reference. Empty views (synthetic: dark noise, the LED glints alone, a lit lens housing) match 0.14 to 0.32
    /// with brightness and gradient under 0.36; a different picture altogether (the other eye unmirrored, the eye upside down) 0.25 to
    /// 0.35. A shut eye still shows the lids, lashes and skin around it, which is most of the reference's gradient. Someone else's
    /// open eye is found by the finders whatever it matches; someone else's closed eye only by the match.
    /// </para>
    /// With <c>background</c> the looks are made on the thread pool and taken at the next frame.
    /// </summary>
    public sealed class EyePresence
    {
        public const double IntervalS = 0.1, OffS = 1.0, OnS = 0.3, GapS = 0.5;
        /// <summary>
        /// A bright, detailed view that matches nothing (<see cref="PeakNone"/>) and shows no pupil or iris is absent only after this
        /// long: it may be someone else's closed or squinting eye (their pictures are never dim), or a lit empty view.
        /// </summary>
        public const double OffBrightS = 5.0;
        /// <summary>No match at all: empty whatever the brightness (after <see cref="OffBrightS"/>) ...</summary>
        public const double PeakNone = 0.2;
        /// <summary>... or a weak match in a dim picture with little detail (brightness and gradient under <see cref="DimBelow"/> of the reference's; after <see cref="OffS"/>).</summary>
        public const double PeakDim = 0.35, DimBelow = 0.5;

        readonly bool background;
        readonly EyeSlipScratch scratch = new EyeSlipScratch();
        EyeSlipReference reference;
        float[] buf;
        double next = double.NegativeInfinity, lastT = double.NaN, emptySince = double.NaN, dimSince = double.NaN, seenSince = double.NaN;
        bool present = true;
        int gen;
        volatile bool busy;
        Result pending;

        sealed class Result
        {
            public int Gen;
            public double T;
            public bool Found;
            public EyePresenceScore Score;
        }

        public EyePresence(bool background = false) { this.background = background; }

        /// <summary>A score that says nobody is there: <see cref="Dim"/>, or no match at all.</summary>
        public static bool Empty(EyePresenceScore s) => s.Peak < PeakNone || Dim(s);

        /// <summary>The clear "nothing there": a weak match in a dim picture with little detail.</summary>
        public static bool Dim(EyePresenceScore s) => s.Peak < PeakDim && s.Bright < DimBelow && s.Grad < DimBelow;

        /// <summary>The user's eye to score against; null for none (the eye is then present). A different one starts again, present.</summary>
        public EyeSlipReference Reference
        {
            get => reference;
            set
            {
                if (ReferenceEquals(value, reference)) return;
                reference = value;
                present = true; Found = false; emptySince = dimSince = seenSince = lastT = double.NaN; next = double.NegativeInfinity;
                Score = new EyePresenceScore { Peak = double.NaN, Bright = double.NaN, Grad = double.NaN };
                gen++;
            }
        }

        public bool Known => reference != null;
        /// <summary>An eye is in front of the camera; true while nothing is known.</summary>
        public bool Present => present || reference == null;
        /// <summary>The last score; NaN before the first.</summary>
        public EyePresenceScore Score { get; private set; } = new EyePresenceScore { Peak = double.NaN, Bright = double.NaN, Grad = double.NaN };

        /// <summary>The pupil or iris finder was confident on the last frame looked at.</summary>
        public bool Found { get; private set; }

        public EyePresenceStatus Status => new EyePresenceStatus { Known = Known, Present = Present, Peak = Score.Peak, Bright = Score.Bright, Grad = Score.Grad, Found = Found };

        /// <summary>
        /// Each new camera frame of this eye (8-bit, row-major), at its time <paramref name="t"/> (seconds); looked at about every
        /// <see cref="IntervalS"/>. <paramref name="eye"/>: makes the model's input of this frame (<paramref name="eyeSize"/> square,
        /// as the live view shows it) for the pupil and iris finders, on the thread that looks; null for none.
        /// </summary>
        public void Feed(byte[] px, int w, int h, double t, Func<byte[]> eye = null, int eyeSize = 0)
        {
            Take();
            if (reference == null || px == null || w != reference.Width || h != reference.Height || t < next) return;
            if (background && busy) return; // the last one still runs (milliseconds)
            next = t + IntervalS;
            if (!background) { Look(reference, px, w * h, eye, eyeSize, out bool f, out var s); Apply(f, s, t); return; }
            var r = reference; int g = gen;
            busy = true;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    Look(r, px, w * h, eye, eyeSize, out bool f, out var s);
                    Volatile.Write(ref pending, new Result { Gen = g, T = t, Found = f, Score = s });
                }
                finally { busy = false; }
            });
        }

        /// <summary>
        /// A camera frame of this eye, its finders looking at the model's input made from it by <paramref name="input"/> (the right eye
        /// mirrored, the crop moved by <paramref name="offset"/>, as the live view shows it); null <paramref name="input"/>: the match only.
        /// </summary>
        public void Feed(GrayFrame g, EyeInputSpec input = null, bool right = false, EyeSlipOffset offset = default)
        {
            if (g == null) return;
            if (input == null || reference == null || g.T < next) { Feed(g.Pixels, g.Width, g.Height, g.T); return; } // not looked at: no input made
            Feed(g.Pixels, g.Width, g.Height, g.T, () => input.Prep(g, right, offset), input.Size);
        }

        /// <summary>The finders on the model's input; when neither is confident, the score against the user's eye (else a NaN score).</summary>
        void Look(EyeSlipReference r, byte[] px, int n, Func<byte[]> eye, int eyeSize, out bool found, out EyePresenceScore score)
        {
            found = false;
            var im = eye?.Invoke();
            if (im != null && eyeSize >= 16 && im.Length >= eyeSize * eyeSize)
            {
                var p = EyePupil.Find(im, eyeSize, eyeSize);
                found = (p.HasValue && p.Value.Confident) || EyeIris.Find(im, eyeSize, eyeSize, p) is EyeIrisFix i && i.Confident;
            }
            if (found) { score = new EyePresenceScore { Peak = double.NaN, Bright = double.NaN, Grad = double.NaN }; return; }
            if (buf == null || buf.Length != n) buf = new float[n];
            for (int k = 0; k < n; k++) buf[k] = px[k]; // camera frames are never written after decoding
            score = r.Score(buf, scratch);
        }

        void Take()
        {
            if (!background || Volatile.Read(ref pending) == null) return;
            var p = Interlocked.Exchange(ref pending, null);
            if (p != null && p.Gen == gen) Apply(p.Found, p.Score, p.T);
        }

        void Apply(bool found, EyePresenceScore s, double t)
        {
            Found = found;
            if (!found) Score = s;
            if (!double.IsNaN(lastT) && t - lastT > GapS) emptySince = dimSince = seenSince = double.NaN; // frames were missing: not counted
            lastT = t;
            if (!found && Empty(s))
            {
                // dim and no match all along OffS, or empty of either kind all along OffBrightS
                seenSince = double.NaN;
                if (double.IsNaN(emptySince)) emptySince = t;
                if (!Dim(s)) dimSince = double.NaN;
                else if (double.IsNaN(dimSince)) dimSince = t;
                if (present && (t - dimSince >= OffS || t - emptySince >= OffBrightS)) present = false;
            }
            else
            {
                emptySince = dimSince = double.NaN;
                if (double.IsNaN(seenSince)) seenSince = t;
                if (!present && t - seenSince >= OnS) present = true;
            }
        }
    }
}
