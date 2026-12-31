// Eye tracking engine, preprocessing.
// The whole-frame resize, mirror and normalisation are ported from Dream Air Eye Tracking (eyetrack/dataset.py prep_u8,
// normalize, to_input), Copyright (C) 2026 Venti FBT LLC, used with the copyright holder's permission. See ATTRIBUTION.txt.
// The app's own models (model_meta "format": "dae-eye", version 3; tools\dae_eye\data.py) crop each eye first.
// The resize reproduces OpenCV's cv::resize(INTER_AREA) for 8-bit single-channel images (imgproc/src/resize.cpp,
// computeResizeAreaTab and ResizeArea_Invoker; Apache-2.0) so the network sees what it was trained on.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace DreamAirEye.Eye
{
    /// <summary>A decoded 8-bit grey camera frame, row-major, Width*Height bytes.</summary>
    public sealed class GrayFrame
    {
        public readonly int Width, Height;
        public readonly byte[] Pixels;
        /// <summary>Sequence number of the camera frame this was made from.</summary>
        public long Seq;
        /// <summary>Receive time of the source JPEG, Stopwatch seconds.</summary>
        public double T;

        public GrayFrame(int width, int height, byte[] pixels)
        {
            if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width));
            if (pixels == null || pixels.Length < width * height) throw new ArgumentException("pixels shorter than width*height", nameof(pixels));
            Width = width; Height = height; Pixels = pixels;
        }
    }

    /// <summary>
    /// How a model wants its input made, from its model_meta.json. v2 (no "format"; Dream Air Eye Tracking's train.py): the whole
    /// frame. v3 ("format": "dae-eye", the app's trainer): each eye's crop rectangle first. Then both: INTER_AREA to
    /// <see cref="Size"/>², the right eye mirrored, <see cref="EyePreprocess.ToInput"/>.
    /// </summary>
    public sealed class EyeInputSpec
    {
        public const string Format = "dae-eye";
        public const int Version = 3;
        public readonly int Size;
        public readonly bool MirrorRight;
        /// <summary>v3: per eye (0 left, 1 right) [x0, y0, x1, y1] normalised to the raw (unmirrored) camera frame; null for v2.</summary>
        readonly double[][] crop;
        /// <summary>v3: the frame size the model was trained on and the crops in its pixels [x, y, w, h]; null when the meta has none.</summary>
        readonly int[] cropFrame;
        readonly int[][] cropPx;

        EyeInputSpec(int size, bool mirrorRight, double[][] crop, int[] cropFrame, int[][] cropPx)
        {
            Size = size; MirrorRight = mirrorRight; this.crop = crop; this.cropFrame = cropFrame; this.cropPx = cropPx;
        }

        /// <summary>The v2 input: the whole frame at <paramref name="size"/>², the right eye mirrored.</summary>
        public static EyeInputSpec WholeFrame(int size = 112) => new EyeInputSpec(size, true, null, null, null);

        /// <summary>A v3 model (The app's trainer); false for v2.</summary>
        public bool V3Model => crop != null;

        /// <summary>
        /// The spec of a model_meta.json; null with <paramref name="refusal"/> (what to tell the user) when the app can't run the model:
        /// a newer dae-eye version, another format, or preprocessing it doesn't know.
        /// </summary>
        public static EyeInputSpec FromMeta(IReadOnlyDictionary<string, object> meta, out string refusal)
        {
            refusal = null;
            meta = meta ?? new Dictionary<string, object>();
            int size = Num(meta, "input_size") is double s && s >= 8 && s <= 1024 && s == Math.Floor(s) ? (int)s : 112;
            bool mirror = !(meta.TryGetValue("right_eye_mirrored", out var m) && m is bool mb) || mb;
            if (!meta.TryGetValue("format", out var f) || f == null) return new EyeInputSpec(size, mirror, null, null, null);
            if (!(f is string format) || format != Format) { refusal = "This eye model's format (" + f + ") is not one this app knows."; return null; }
            double version = Num(meta, "version") ?? 0;
            // 3.x: v3 with optional additions (3.1's pupil output is found by its name); the preprocessing is v3's
            if (Math.Floor(version) > Version) { refusal = "This eye model needs a newer version of the app."; return null; }
            if (Math.Floor(version) != Version) { refusal = "This eye model's version (" + version.ToString(CultureInfo.InvariantCulture) + ") is not one this app knows."; return null; }
            string Text(string key) => meta.TryGetValue(key, out var v) ? v as string : null;
            if (Text("resize") != "area" || Text("normalise") != "per_image_std4")
            {
                refusal = "This eye model's preprocessing (" + (Text("resize") ?? "?") + ", " + (Text("normalise") ?? "?") + ") is not one this app knows.";
                return null;
            }
            if (meta.TryGetValue("input", out var io) && io is Dictionary<string, object> input && input.TryGetValue("channels", out var ch)
                && !(ch is object[] chs && chs.Length == 2 && chs[0] as string == "image" && chs[1] as string == "eye_id"))
            {
                refusal = "This eye model's input channels are not the ones this app makes.";
                return null;
            }
            var crops = new double[2][];
            var px = new int[2][];
            var cd = meta.TryGetValue("crop", out var c) ? c as Dictionary<string, object> : null;
            var pd = meta.TryGetValue("crop_px", out var p) ? p as Dictionary<string, object> : null;
            for (int e = 0; e < 2; e++)
            {
                string side = e == 0 ? "left" : "right";
                var r = Numbers(cd, side, 4);
                if (r == null || r.Any(v => v < 0 || v > 1) || r[2] <= r[0] || r[3] <= r[1]) { refusal = "This eye model's " + side + " eye crop is missing or not a rectangle."; return null; }
                crops[e] = r;
                var q = Numbers(pd, side, 4);
                px[e] = q != null && q.All(v => v == Math.Floor(v)) && q[2] >= 1 && q[3] >= 1 ? q.Select(v => (int)v).ToArray() : null;
            }
            var frame = meta.TryGetValue("crop_frame", out var fr) ? Numbers(new Dictionary<string, object> { ["f"] = fr }, "f", 2) : null;
            int[] cropFrame = frame != null && frame.All(v => v >= 1 && v == Math.Floor(v)) && px[0] != null && px[1] != null ? frame.Select(v => (int)v).ToArray() : null;
            return new EyeInputSpec(size, mirror, crops, cropFrame, cropFrame != null ? px : null);
        }

        static double? Num(IReadOnlyDictionary<string, object> d, string key)
        {
            if (d == null || !d.TryGetValue(key, out var v) || v == null || v is bool || v is string) return null;
            try { return Convert.ToDouble(v, CultureInfo.InvariantCulture); } catch (Exception) { return null; }
        }

        static double[] Numbers(Dictionary<string, object> d, string key, int n)
        {
            if (d == null || !d.TryGetValue(key, out var v) || !(v is object[] a) || a.Length != n) return null;
            var r = new double[n];
            for (int i = 0; i < n; i++)
            {
                if (a[i] == null || a[i] is bool || a[i] is string) return null;
                try { r[i] = Convert.ToDouble(a[i], CultureInfo.InvariantCulture); } catch (Exception) { return null; }
                if (double.IsNaN(r[i]) || double.IsInfinity(r[i])) return null;
            }
            return r;
        }

        /// <summary>
        /// The eye's crop in a <paramref name="w"/>×<paramref name="h"/> frame in pixels (data.py crop_px): the meta's crop_px when the
        /// frame is the size it was trained on, else the normalised rectangle with each edge at floor(v·n + 0.5), kept inside the
        /// frame and at least one pixel wide. The whole frame for v2.
        /// </summary>
        public void CropRect(bool right, int w, int h, out int x, out int y, out int cw, out int ch)
        {
            int e = right ? 1 : 0;
            if (crop == null) { x = 0; y = 0; cw = w; ch = h; return; }
            if (cropFrame != null && cropFrame[0] == w && cropFrame[1] == h)
            {
                var p = cropPx[e];
                x = p[0]; y = p[1]; cw = p[2]; ch = p[3];
                if (x >= 0 && y >= 0 && x + cw <= w && y + ch <= h) return;
            }
            int Edge(double v, int n) => (int)Math.Max(0, Math.Min(n, Math.Floor(v * n + 0.5)));
            var r = crop[e];
            x = Math.Min(Edge(r[0], w), w - 1); y = Math.Min(Edge(r[1], h), h - 1);
            cw = Math.Max(Edge(r[2], w), x + 1) - x; ch = Math.Max(Edge(r[3], h), y + 1) - y;
        }

        /// <summary>
        /// The eye's crop moved by a headset slip (<see cref="EyeSlipFollower"/>, whole camera pixels; data.py crop_rect): where the move
        /// would reach past the frame's edges it is slid back inside, the same size, so the input never holds repeated edge pixels. A v2
        /// model's input is the whole frame and is never moved.
        /// </summary>
        public void CropRect(bool right, int w, int h, EyeSlipOffset offset, out int x, out int y, out int cw, out int ch)
        {
            CropRect(right, w, h, out x, out y, out cw, out ch);
            if (crop == null) return;
            x = Math.Min(Math.Max(x + offset.X, 0), w - cw);
            y = Math.Min(Math.Max(y + offset.Y, 0), h - ch);
        }

        /// <summary>
        /// A point in the model's input as displayed (the right eye unmirrored), 0..1 each way with 0 the left or top edge, to the camera
        /// frame's pixels (unmirrored; continuous: pixel (0, 0)'s centre is (0.5, 0.5)): the eye's crop (<see cref="CropRect"/>) scaled
        /// back. The model contract's v3.1 pupil output and the live view's heatmap cells map this way.
        /// </summary>
        public void InputToCamera(bool right, double u, double v, int w, int h, out double x, out double y) =>
            InputToCamera(right, u, v, w, h, default, out x, out y);

        /// <summary><see cref="InputToCamera(bool, double, double, int, int, out double, out double)"/> for an input made with the crop moved by <paramref name="offset"/>.</summary>
        public void InputToCamera(bool right, double u, double v, int w, int h, EyeSlipOffset offset, out double x, out double y)
        {
            CropRect(right, w, h, offset, out int cx, out int cy, out int cw, out int ch);
            x = cx + u * cw; y = cy + v * ch;
        }

        /// <summary>The reverse of <see cref="InputToCamera(bool, double, double, int, int, out double, out double)"/>: camera pixels to the displayed model input, 0..1 inside the crop.</summary>
        public void CameraToInput(bool right, double x, double y, int w, int h, out double u, out double v) =>
            CameraToInput(right, x, y, w, h, default, out u, out v);

        /// <summary>The reverse of <see cref="InputToCamera(bool, double, double, int, int, EyeSlipOffset, out double, out double)"/>.</summary>
        public void CameraToInput(bool right, double x, double y, int w, int h, EyeSlipOffset offset, out double u, out double v)
        {
            CropRect(right, w, h, offset, out int cx, out int cy, out int cw, out int ch);
            u = (x - cx) / cw; v = (y - cy) / ch;
        }

        /// <summary>
        /// The model's own pupil output (u, v as the network gives them: the right eye mirrored when <see cref="MirrorRight"/>) to camera
        /// pixels: the mirror undone (u → 1 − u), then <see cref="InputToCamera(bool, double, double, int, int, EyeSlipOffset, out double, out double)"/>.
        /// </summary>
        public void ModelToCamera(bool right, double u, double v, int w, int h, out double x, out double y) =>
            ModelToCamera(right, u, v, w, h, default, out x, out y);

        public void ModelToCamera(bool right, double u, double v, int w, int h, EyeSlipOffset offset, out double x, out double y) =>
            InputToCamera(right, right && MirrorRight ? 1 - u : u, v, w, h, offset, out x, out y);

        /// <summary>The model's 8-bit input for one camera frame as displayed: <see cref="Prep"/> with the right eye mirrored back.</summary>
        public byte[] PrepShown(GrayFrame gray, bool right, EyeSlipOffset offset = default)
        {
            var px = Prep(gray, right, offset);
            if (right && MirrorRight) EyePreprocess.MirrorRows(px, Size, Size);
            return px;
        }

        /// <summary>
        /// The model's 8-bit input for one camera frame: crop (v3; moved by <paramref name="offset"/> and kept inside the frame,
        /// <see cref="CropRect(bool, int, int, EyeSlipOffset, out int, out int, out int, out int)"/>), INTER_AREA to Size² (a crop that
        /// is not square is stretched), the right eye mirrored. Size*Size bytes.
        /// </summary>
        public byte[] Prep(GrayFrame gray, bool right, EyeSlipOffset offset = default)
        {
            int fw = gray.Width, fh = gray.Height;
            CropRect(right, fw, fh, offset, out int x, out int y, out int cw, out int ch);
            byte[] src = gray.Pixels;
            if (x != 0 || y != 0 || cw != fw || ch != fh)
            {
                src = new byte[cw * ch];
                for (int r = 0; r < ch; r++) Buffer.BlockCopy(gray.Pixels, (y + r) * fw + x, src, r * cw, cw);
            }
            var dst = new byte[Size * Size];
            EyePreprocess.ResizeArea(src, cw, ch, dst, Size, Size);
            if (right && MirrorRight) EyePreprocess.MirrorRows(dst, Size, Size);
            return dst;
        }
    }

    /// <summary>
    /// Camera JPEG to network input: decode to grey, then <see cref="EyeInputSpec.Prep"/> (for a v2 model prep_u8: the whole frame
    /// resized to size x size with INTER_AREA, stretched, the right eye mirrored), then per image (x - mean) / max(std, 4) in
    /// float32 with a second constant channel (0 left, 1 right).
    /// </summary>
    public static class EyePreprocess
    {
        /// <summary>Decodes a JPEG to 8-bit grey (GDI+; no WPF). Null when it cannot be decoded.</summary>
        public static GrayFrame Decode(byte[] jpeg)
        {
            if (jpeg == null || jpeg.Length < 4) return null;
            try
            {
                using (var ms = new MemoryStream(jpeg, false))
                using (var img = Image.FromStream(ms, false, false))
                {
                    var bmp = img as Bitmap;
                    if (bmp == null) return null;
                    int w = bmp.Width, h = bmp.Height;
                    var pixels = new byte[w * h];
                    var rect = new Rectangle(0, 0, w, h);
                    if (bmp.PixelFormat == PixelFormat.Format8bppIndexed)
                    {
                        var data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format8bppIndexed);
                        try { for (int y = 0; y < h; y++) Marshal.Copy(data.Scan0 + y * data.Stride, pixels, y * w, w); }
                        finally { bmp.UnlockBits(data); }
                        var entries = bmp.Palette.Entries;
                        bool identity = entries.Length == 256;
                        for (int i = 0; identity && i < 256; i++) identity = entries[i].R == i && entries[i].G == i && entries[i].B == i;
                        if (!identity)
                        {
                            var map = new byte[256];
                            for (int i = 0; i < entries.Length && i < 256; i++) map[i] = Luma(entries[i].R, entries[i].G, entries[i].B);
                            for (int i = 0; i < pixels.Length; i++) pixels[i] = map[pixels[i]];
                        }
                    }
                    else
                    {
                        var data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
                        try
                        {
                            var row = new byte[w * 3];
                            for (int y = 0; y < h; y++)
                            {
                                Marshal.Copy(data.Scan0 + y * data.Stride, row, 0, row.Length);
                                for (int x = 0, o = y * w; x < w; x++) pixels[o + x] = Luma(row[x * 3 + 2], row[x * 3 + 1], row[x * 3]);
                            }
                        }
                        finally { bmp.UnlockBits(data); }
                    }
                    return new GrayFrame(w, h, pixels);
                }
            }
            catch (ArgumentException) { return null; }
            catch (ExternalException) { return null; }
            catch (OutOfMemoryException) { return null; } // GDI+ reports some corrupt images this way
        }

        /// <summary>OpenCV's RGB to grey (fixed point, 14 bits).</summary>
        static byte Luma(int r, int g, int b) => (byte)((r * 4899 + g * 9617 + b * 1868 + 8192) >> 14);

        /// <summary>prep_u8, a v2 model's input: resize to size x size (INTER_AREA), right eye mirrored. Returns size*size bytes.</summary>
        public static byte[] PrepU8(GrayFrame gray, bool right, int size) => EyeInputSpec.WholeFrame(size).Prep(gray, right);

        public static void MirrorRows(byte[] img, int width, int height)
        {
            for (int y = 0; y < height; y++) Array.Reverse(img, y * width, width);
        }

        /// <summary>
        /// to_input for one image: writes 2*n*n floats at offset (channel 0 the normalised image, channel 1 the eye id).
        /// The float32 arithmetic is numpy's (one pairwise sum over the image), so the tensor is bit-identical.
        /// </summary>
        public static void ToInput(byte[] u8, int count, bool right, float[] dst, int offset)
        {
            Normalize(u8, count, dst, offset, out _, out _);
            float id = right ? 1f : 0f;
            for (int i = 0; i < count; i++) dst[offset + count + i] = id;
        }

        [ThreadStatic] static float[] squares;

        /// <summary>normalize for one image: (x - mean) / max(std, 4), numpy's float32 mean and population std.</summary>
        public static void Normalize(byte[] u8, int count, float[] dst, int offset, out float mean, out float std)
        {
            // numpy's float32 sum of the pixels is exact (every partial sum is an integer below 2^24), so an integer sum is the same
            int total = 0;
            for (int i = 0; i < count; i++) total += u8[i];
            mean = (float)total / count;
            var d = squares != null && squares.Length >= count ? squares : (squares = new float[count]);
            for (int i = 0; i < count; i++) { float v = u8[i] - mean; d[i] = v * v; }
            // np.add.reduce over the whole contiguous image: one pairwise sum (checked bit for bit against numpy 2.5)
            float variance = PairwiseSum(d, 0, count) / count;
            std = (float)Math.Sqrt(variance);
            float div = Math.Max(std, 4f);
            for (int i = 0; i < count; i++) dst[offset + i] = (u8[i] - mean) / div;
        }

        /// <summary>numpy's pairwise_sum for float32 (loops_utils.h), unroll 8, block 128.</summary>
        static float PairwiseSum(float[] a, int start, int n)
        {
            if (n < 8)
            {
                float res = 0f; // numpy starts from -0.0 here; identical for any non-empty sum of these values
                for (int i = 0; i < n; i++) res += a[start + i];
                return res;
            }
            if (n <= 128)
            {
                float r0 = a[start], r1 = a[start + 1], r2 = a[start + 2], r3 = a[start + 3], r4 = a[start + 4], r5 = a[start + 5], r6 = a[start + 6], r7 = a[start + 7];
                int i;
                for (i = 8; i < n - (n % 8); i += 8)
                {
                    int j = start + i;
                    r0 += a[j]; r1 += a[j + 1]; r2 += a[j + 2]; r3 += a[j + 3]; r4 += a[j + 4]; r5 += a[j + 5]; r6 += a[j + 6]; r7 += a[j + 7];
                }
                float res = ((r0 + r1) + (r2 + r3)) + ((r4 + r5) + (r6 + r7));
                for (; i < n; i++) res += a[start + i];
                return res;
            }
            int n2 = n / 2;
            n2 -= n2 % 8;
            return PairwiseSum(a, start, n2) + PairwiseSum(a, start + n2, n - n2);
        }

        // ------------------------------------------------------------------ cv::resize(INTER_AREA), 8-bit, 1 channel

        struct Alpha { public int Di, Si; public float A; }

        /// <summary>
        /// cv::resize(src, dst, (dw, dh), interpolation=INTER_AREA) for 8-bit grey. Exact for any downscale (the case
        /// for camera frames); an upscale uses OpenCV's area-mode bilinear weights in float and can differ by 1.
        /// </summary>
        public static void ResizeArea(byte[] src, int sw, int sh, byte[] dst, int dw, int dh)
        {
            if (sw == dw && sh == dh) { Buffer.BlockCopy(src, 0, dst, 0, dw * dh); return; }
            double invX = (double)dw / sw, invY = (double)dh / sh;
            double scaleX = 1.0 / invX, scaleY = 1.0 / invY;
            if (scaleX >= 1 && scaleY >= 1)
            {
                int iscaleX = (int)Math.Round(scaleX, MidpointRounding.ToEven), iscaleY = (int)Math.Round(scaleY, MidpointRounding.ToEven);
                if (Fast(scaleX, iscaleX) && Fast(scaleY, iscaleY))
                    AreaFast(src, sw, sh, dst, dw, dh, iscaleX, iscaleY);
                else AreaGeneral(src, sw, sh, dst, dw, dh, scaleX, scaleY);
            }
            else AreaUp(src, sw, sh, dst, dw, dh, scaleX, scaleY, invX, invY);
        }

        // OpenCV: std::abs(scale_x - iscale_x) < DBL_EPSILON (DBL_EPSILON is 2.2e-16, not double.Epsilon).
        static bool Fast(double scale, int iscale) => Math.Abs(scale - iscale) < 2.220446049250313e-16;

        static Alpha[] AreaTab(int ssize, int dsize, double scale)
        {
            var tab = new Alpha[ssize * 2];
            int k = 0;
            for (int dx = 0; dx < dsize; dx++)
            {
                double fsx1 = dx * scale, fsx2 = fsx1 + scale;
                double cellWidth = Math.Min(scale, ssize - fsx1);
                int sx1 = (int)Math.Ceiling(fsx1), sx2 = (int)Math.Floor(fsx2);
                sx2 = Math.Min(sx2, ssize - 1);
                sx1 = Math.Min(sx1, sx2);
                if (sx1 - fsx1 > 1e-3) tab[k++] = new Alpha { Di = dx, Si = sx1 - 1, A = (float)((sx1 - fsx1) / cellWidth) };
                for (int sx = sx1; sx < sx2; sx++) tab[k++] = new Alpha { Di = dx, Si = sx, A = (float)(1.0 / cellWidth) };
                if (fsx2 - sx2 > 1e-3) tab[k++] = new Alpha { Di = dx, Si = sx2, A = (float)(Math.Min(Math.Min(fsx2 - sx2, 1.0), cellWidth) / cellWidth) };
            }
            Array.Resize(ref tab, k);
            return tab;
        }

        [ThreadStatic] static Alpha[] cacheX, cacheY;
        [ThreadStatic] static long cacheKey;

        static void AreaGeneral(byte[] src, int sw, int sh, byte[] dst, int dw, int dh, double scaleX, double scaleY)
        {
            long key = ((long)sw << 48) | ((long)sh << 32) | ((long)dw << 16) | (uint)dh;
            if (cacheX == null || cacheKey != key) { cacheX = AreaTab(sw, dw, scaleX); cacheY = AreaTab(sh, dh, scaleY); cacheKey = key; }
            Alpha[] xtab = cacheX, ytab = cacheY;
            var buf = new float[dw];
            var sum = new float[dw];
            int prevDy = ytab[0].Di;
            for (int j = 0; j < ytab.Length; j++)
            {
                float beta = ytab[j].A;
                int dy = ytab[j].Di, row = ytab[j].Si * sw;
                Array.Clear(buf, 0, dw);
                for (int k = 0; k < xtab.Length; k++) buf[xtab[k].Di] += src[row + xtab[k].Si] * xtab[k].A;
                if (dy != prevDy)
                {
                    int o = prevDy * dw;
                    for (int dx = 0; dx < dw; dx++) { dst[o + dx] = SatU8(sum[dx]); sum[dx] = beta * buf[dx]; }
                    prevDy = dy;
                }
                else for (int dx = 0; dx < dw; dx++) sum[dx] += beta * buf[dx];
            }
            int last = prevDy * dw;
            for (int dx = 0; dx < dw; dx++) dst[last + dx] = SatU8(sum[dx]);
        }

        /// <summary>Integer ratios (resizeAreaFast_). OpenCV's 2x2 SIMD path rounds (a+b+c+d+2)>>2; others round sum/area to even.</summary>
        static void AreaFast(byte[] src, int sw, int sh, byte[] dst, int dw, int dh, int sx, int sy)
        {
            int area = sx * sy;
            float scale = 1f / area;
            for (int dy = 0; dy < dh; dy++)
                for (int dx = 0; dx < dw; dx++)
                {
                    int sum = 0, count = 0;
                    for (int y = dy * sy; y < dy * sy + sy && y < sh; y++)
                        for (int x = dx * sx; x < dx * sx + sx && x < sw; x++) { sum += src[y * sw + x]; count++; }
                    if (count == 0) { dst[dy * dw + dx] = 0; continue; }
                    dst[dy * dw + dx] = count != area ? SatU8((float)sum / count) : area == 4 ? (byte)((sum + 2) >> 2) : SatU8(sum * scale);
                }
        }

        /// <summary>INTER_AREA when enlarging: bilinear with OpenCV's area-mode weights (float, not OpenCV's fixed point).</summary>
        static void AreaUp(byte[] src, int sw, int sh, byte[] dst, int dw, int dh, double scaleX, double scaleY, double invX, double invY)
        {
            var xs = new int[dw]; var xf = new float[dw];
            for (int dx = 0; dx < dw; dx++) UpWeight(dx, scaleX, invX, sw, out xs[dx], out xf[dx]);
            for (int dy = 0; dy < dh; dy++)
            {
                UpWeight(dy, scaleY, invY, sh, out int y0, out float fy);
                int y1 = Math.Min(y0 + 1, sh - 1);
                for (int dx = 0; dx < dw; dx++)
                {
                    int x0 = xs[dx], x1 = Math.Min(x0 + 1, sw - 1);
                    float fx = xf[dx];
                    float top = src[y0 * sw + x0] * (1 - fx) + src[y0 * sw + x1] * fx;
                    float bottom = src[y1 * sw + x0] * (1 - fx) + src[y1 * sw + x1] * fx;
                    dst[dy * dw + dx] = SatU8(top * (1 - fy) + bottom * fy);
                }
            }
        }

        /// <summary>OpenCV's area-mode linear source index and weight (used on both axes, shrinking or not).</summary>
        static void UpWeight(int d, double scale, double inv, int ssize, out int s, out float f)
        {
            s = (int)Math.Floor(d * scale);
            f = (float)((d + 1) - (s + 1) * inv);
            f = f <= 0 ? 0f : f - (float)Math.Floor(f);
            if (s < 0) { f = 0; s = 0; }
            if (s >= ssize - 1) { f = 0; s = ssize - 1; }
        }

        /// <summary>saturate_cast&lt;uchar&gt;(float): round half to even, clamp.</summary>
        static byte SatU8(float v)
        {
            double r = Math.Round((double)v, MidpointRounding.ToEven);
            return r <= 0 ? (byte)0 : r >= 255 ? (byte)255 : (byte)r;
        }
    }
}
