// The eye's outline from a small segmentation network (Assets\eye_outline.onnx): the lids where they meet the eyeball, as
// many points along each, and the whole iris as an ellipse. It only draws the live view; the gaze model and its outputs are not
// touched by it.
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using Microsoft.ML.OnnxRuntime;

namespace DreamAirEye.Eye
{
    /// <summary>One eye's outline in pixels of the image it was found in (the first pixel's centre is at 0.5).</summary>
    public sealed class EyeOutlineFix
    {
        /// <summary>The outline is drawn from this confidence on.</summary>
        public const double ConfidentAt = 0.6;
        /// <summary>The upper and the lower lid margin, left to right. Their first and last points are the eye's corners and the same on both.</summary>
        public double[] UpperX, UpperY, LowerX, LowerY;
        /// <summary>0..1: how decided the network is in and around the opening, times the opening's share of everything it marked as open.</summary>
        public double Confidence;
        public bool Confident => Confidence >= ConfidentAt;
        /// <summary>The whole iris as an ellipse (also the part behind the lids); false when it was not seen well enough to draw.</summary>
        public bool HasIris;
        /// <summary>The ellipse: centre, semi-major and semi-minor axis, and the major axis' angle in degrees (image coordinates, y down).</summary>
        public double IrisX, IrisY, IrisA, IrisB, IrisAngleDeg;
    }

    /// <summary>Finds the eye's outline (<see cref="Find"/>); the geometry from the network's mask is <see cref="FromMask"/>.</summary>
    public static class EyeOutline
    {
        public const string ResourceName = "eye_outline.onnx";
        /// <summary>The network's input and mask size.</summary>
        public const int Size = 112;
        const double Threshold = 0.5;

        static readonly object gate = new object();
        static IDisposable net;
        static volatile string error;

        /// <summary>Why there is no outline in this process (no network in the build, or it failed), or null.</summary>
        public static string Error => error;

        /// <summary>
        /// The outline in <paramref name="image"/> (8-bit grey, <paramref name="size"/> square, as shown: a right eye unmirrored,
        /// with <paramref name="right"/> true). Null without an open eye, and always once the network is missing or has failed
        /// (<see cref="Error"/>). Costs some milliseconds: call it off the UI thread. Never throws for the network's sake.
        /// </summary>
        public static EyeOutlineFix Find(byte[] image, int size, bool right)
        {
            if (error != null || image == null || size <= 0 || image.Length < size * size) return null;
            try
            {
                var px = image;
                if (size != Size) { px = new byte[Size * Size]; EyePreprocess.ResizeArea(image, size, size, px, Size, Size); }
                // the network knows left eyes: a right eye goes in mirrored and its outline is mirrored back
                var input = new float[Size * Size];
                for (int y = 0; y < Size; y++)
                    for (int x = 0; x < Size; x++) input[y * Size + x] = px[y * Size + (right ? Size - 1 - x : x)];
                var mask = Run(input);
                if (mask == null) return null;
                var fix = FromMask(mask, 0, Size);
                if (fix == null) return null;
                if (right) Mirror(fix, Size);
                if (size != Size) Scale(fix, size / (double)Size);
                return fix;
            }
            catch (Exception e) when (!(e is OutOfMemoryException))
            {
                error = e.Message;
                return null;
            }
        }

        static float[] Run(float[] input)
        {
            lock (gate)
            {
                if (net == null)
                {
                    byte[] model;
                    using (var stream = typeof(EyeOutline).Assembly.GetManifestResourceStream(ResourceName))
                    {
                        if (stream == null) { error = "The eye outline network (" + ResourceName + ") is not in this build."; return null; }
                        using (var memory = new MemoryStream()) { stream.CopyTo(memory); model = memory.ToArray(); }
                    }
                    OrtRuntime.Ensure();
                    net = Load(model);
                }
            }
            return RunNet(net, input); // one session serves concurrent runs
        }

        // Kept apart so no ORT type is compiled before OrtRuntime.Ensure ran.
        [MethodImpl(MethodImplOptions.NoInlining)]
        static IDisposable Load(byte[] model) => new Net(model);

        [MethodImpl(MethodImplOptions.NoInlining)]
        static float[] RunNet(IDisposable n, float[] input) => ((Net)n).Run(input);

        sealed class Net : IDisposable
        {
            readonly InferenceSession session;
            readonly RunOptions run = new RunOptions();
            readonly string[] inputs, outputs;

            public Net(byte[] model)
            {
                using (var o = new SessionOptions
                {
                    GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                    ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
                    IntraOpNumThreads = 2,
                    InterOpNumThreads = 1,
                })
                {
                    o.AddSessionConfigEntry("session.intra_op.allow_spinning", "0"); // no busy-waiting on cores a VR game needs
                    session = new InferenceSession(model, o);
                }
                inputs = new[] { session.InputNames[0] };
                outputs = new[] { session.OutputNames[0] };
            }

            public float[] Run(float[] input)
            {
                using (var value = OrtValue.CreateTensorValueFromMemory(input, new long[] { 1, 1, Size, Size }))
                using (var results = session.Run(run, inputs, new[] { value }, outputs))
                    return results[0].GetTensorDataAsSpan<float>().ToArray();
            }

            public void Dispose() { session.Dispose(); run.Dispose(); }
        }

        /// <summary>An outline found in a mirrored picture of <paramref name="width"/>, back onto the picture as shown.</summary>
        public static void Mirror(EyeOutlineFix f, double width)
        {
            void Flip(double[] xs, double[] ys)
            {
                for (int k = 0; k < xs.Length; k++) xs[k] = width - xs[k];
                Array.Reverse((Array)xs); Array.Reverse((Array)ys); // left to right again
            }
            Flip(f.UpperX, f.UpperY); Flip(f.LowerX, f.LowerY);
            if (!f.HasIris) return;
            f.IrisX = width - f.IrisX;
            f.IrisAngleDeg = -f.IrisAngleDeg;
        }

        static void Scale(EyeOutlineFix f, double s)
        {
            foreach (var a in new[] { f.UpperX, f.UpperY, f.LowerX, f.LowerY })
                for (int k = 0; k < a.Length; k++) a[k] *= s;
            f.IrisX *= s; f.IrisY *= s; f.IrisA *= s; f.IrisB *= s;
        }

        // ---------------------------------------------------------------- geometry

        /// <summary>
        /// The outline from a mask of 3 planes of <paramref name="size"/>², probabilities 0..1, starting at <paramref name="offset"/>:
        /// the eye opening, the visible pupil, the whole iris disc. Null without an opening big enough to outline (a shut eye).
        /// </summary>
        public static EyeOutlineFix FromMask(float[] mask, int offset, int size)
        {
            int n = size * size;
            var open = Largest(mask, offset, size, out int area, out int allOpen);
            if (open == null || area < n / 100) return null;
            int x0 = size, x1 = -1;
            var top = new int[size]; var bottom = new int[size];
            for (int x = 0; x < size; x++)
            {
                top[x] = -1;
                for (int y = 0; y < size; y++)
                    if (open[y * size + x]) { if (top[x] < 0) top[x] = y; bottom[x] = y; }
                if (top[x] < 0) continue;
                x0 = Math.Min(x0, x); x1 = x;
            }
            int columns = x1 - x0 + 1;
            if (columns < size / 10 || area < 3 * columns) return null; // a sliver: the lids are shut

            // the 0.5 crossing between the last pixel inside (value b) and the first one outside (value a), as the way from the
            // inside pixel's centre towards the outside one's
            double Out(float a, float b) => b > a ? Math.Max(0, Math.Min(1, (b - Threshold) / (b - a))) : 0.5;
            var up = new double[columns]; var lo = new double[columns];
            for (int c = 0; c < columns; c++)
            {
                int x = x0 + c, t = top[x], b = bottom[x];
                up[c] = t == 0 ? 0 : t + 0.5 - Out(mask[offset + (t - 1) * size + x], mask[offset + t * size + x]);
                lo[c] = b == size - 1 ? size : b + 0.5 + Out(mask[offset + (b + 1) * size + x], mask[offset + b * size + x]);
            }
            up = Smooth(up); lo = Smooth(lo);

            // the corners: how far the opening reaches sideways in its end columns, halfway between the lids there
            double left = x0 + 0.5, rightEnd = x1 + 0.5;
            for (int y = top[x0]; y <= bottom[x0]; y++)
                if (open[y * size + x0]) left = Math.Min(left, x0 == 0 ? 0 : x0 + 0.5 - Out(mask[offset + y * size + x0 - 1], mask[offset + y * size + x0]));
            for (int y = top[x1]; y <= bottom[x1]; y++)
                if (open[y * size + x1]) rightEnd = Math.Max(rightEnd, x1 == size - 1 ? size : x1 + 0.5 + Out(mask[offset + y * size + x1 + 1], mask[offset + y * size + x1]));
            // the corner itself: the lids carried on from the columns just inside until they meet (at most a pixel past that
            // crossing), its height on the line halfway between them (an end column is only a pixel or so high, too little to place it by)
            double Mid(int c) => (up[c] + lo[c]) / 2;
            double High(int c) => lo[c] - up[c];
            // how far from column a towards the end the lids meet, when they close from column b to column a
            double Meet(int a, int b) => High(b) > High(a) ? High(a) * Math.Abs(b - a) / (High(b) - High(a)) : 0;
            left = Math.Max(0, Math.Max(left - 1, Math.Min(left, x0 + 1.5 - Meet(1, 4))));
            rightEnd = Math.Min(size, Math.Min(rightEnd + 1, Math.Max(rightEnd, x1 - 0.5 + Meet(columns - 2, columns - 5))));
            double leftY = Mid(1) + (Mid(1) - Mid(4)) / 3 * (x0 + 1.5 - left);
            double rightY = Mid(columns - 2) + (Mid(columns - 2) - Mid(columns - 5)) / 3 * (rightEnd - (x1 - 0.5));

            // a point about every 2 px, evenly spaced from corner to corner
            int n2 = Math.Max(3, (int)Math.Round((rightEnd - left) / 2) + 1);
            var fix = new EyeOutlineFix { UpperX = new double[n2], UpperY = new double[n2], LowerX = new double[n2], LowerY = new double[n2] };
            for (int k = 1; k < n2 - 1; k++)
            {
                double x = left + (rightEnd - left) * k / (n2 - 1);
                double at = Math.Max(0, Math.Min(columns - 1, x - (x0 + 0.5)));
                int c = Math.Min(columns - 2, (int)at);
                double f = at - c;
                fix.UpperX[k] = fix.LowerX[k] = x;
                fix.UpperY[k] = up[c] + (up[c + 1] - up[c]) * f;
                fix.LowerY[k] = lo[c] + (lo[c + 1] - lo[c]) * f;
            }
            fix.UpperX[0] = fix.LowerX[0] = left;
            fix.UpperY[0] = fix.LowerY[0] = leftY;
            fix.UpperX[n2 - 1] = fix.LowerX[n2 - 1] = rightEnd;
            fix.UpperY[n2 - 1] = fix.LowerY[n2 - 1] = rightY;

            fix.Confidence = Decided(mask, offset, size, open) * (area / (double)allOpen);
            Iris(fix, mask, offset, size, open);
            return fix;
        }

        /// <summary>A 5-point quadratic (Savitzky-Golay) filter: a parabola, so a lid's peak too, passes unchanged; the two points at each end are kept.</summary>
        static double[] Smooth(double[] v)
        {
            var s = (double[])v.Clone();
            for (int i = 2; i < v.Length - 2; i++) s[i] = (-3 * v[i - 2] + 12 * v[i - 1] + 17 * v[i] + 12 * v[i + 1] - 3 * v[i + 2]) / 35;
            return s;
        }

        /// <summary>The mean of |2p − 1| (0 undecided .. 1 sure) over the opening and the 2 px around it.</summary>
        static double Decided(float[] mask, int offset, int size, bool[] open)
        {
            const int Around = 2;
            double sum = 0; int count = 0;
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    bool near = false;
                    for (int dy = Math.Max(0, y - Around); !near && dy <= Math.Min(size - 1, y + Around); dy++)
                        for (int dx = Math.Max(0, x - Around); !near && dx <= Math.Min(size - 1, x + Around); dx++)
                            near = open[dy * size + dx];
                    if (!near) continue;
                    sum += Math.Abs(2.0 * mask[offset + y * size + x] - 1); count++;
                }
            return count == 0 ? 0 : Math.Min(1, sum / count);
        }

        /// <summary>The largest 8-connected region above 0.5 of the plane at <paramref name="start"/>; null when there is none.</summary>
        static bool[] Largest(float[] mask, int start, int size, out int area, out int all)
        {
            int n = size * size;
            var label = new int[n]; var stack = new Stack<int>();
            int best = 0, next = 0; area = 0; all = 0;
            for (int i = 0; i < n; i++)
            {
                if (label[i] != 0 || !(mask[start + i] > Threshold)) continue;
                int id = ++next, count = 0;
                label[i] = id; stack.Push(i);
                while (stack.Count > 0)
                {
                    int p = stack.Pop(), px = p % size, py = p / size;
                    count++;
                    for (int y = Math.Max(0, py - 1); y <= Math.Min(size - 1, py + 1); y++)
                        for (int x = Math.Max(0, px - 1); x <= Math.Min(size - 1, px + 1); x++)
                        {
                            int q = y * size + x;
                            if (label[q] == 0 && mask[start + q] > Threshold) { label[q] = id; stack.Push(q); }
                        }
                }
                all += count;
                if (count > area) { area = count; best = id; }
            }
            if (best == 0) return null;
            var region = new bool[n];
            for (int i = 0; i < n; i++) region[i] = label[i] == best;
            return region;
        }

        /// <summary>The iris ellipse from the second moments of the iris plane's largest region, when that region is an ellipse.</summary>
        static void Iris(EyeOutlineFix fix, float[] mask, int offset, int size, bool[] open)
        {
            var iris = Largest(mask, offset + 2 * size * size, size, out int area, out _);
            if (iris == null || area < size * size / 200) return;
            double mx = 0, my = 0; int seen = 0, border = 0;
            for (int i = 0; i < iris.Length; i++)
            {
                if (!iris[i]) continue;
                int x = i % size, y = i / size;
                mx += x + 0.5; my += y + 0.5;
                if (open[i]) seen++;
                if (x == 0 || y == 0 || x == size - 1 || y == size - 1) border++;
            }
            mx /= area; my /= area;
            double xx = 0, yy = 0, xy = 0;
            for (int i = 0; i < iris.Length; i++)
            {
                if (!iris[i]) continue;
                double dx = i % size + 0.5 - mx, dy = i / size + 0.5 - my;
                xx += dx * dx; yy += dy * dy; xy += dx * dy;
            }
            xx = xx / area + 1.0 / 12; yy = yy / area + 1.0 / 12; xy /= area; // 1/12: a pixel's own width
            double mean = (xx + yy) / 2, half = Math.Sqrt((xx - yy) * (xx - yy) / 4 + xy * xy);
            double a = 2 * Math.Sqrt(mean + half), b = 2 * Math.Sqrt(Math.Max(0, mean - half));
            double angle = 0.5 * Math.Atan2(2 * xy, xx - yy);
            // not drawn: a streak (an iris seen from the side is narrow, about a quarter as wide as high at the furthest look), one cut
            // off by the picture's edge, one mostly outside the opening, or one that is no ellipse
            if (b < 0.2 * a || border > b || seen < 0.35 * area) return;
            double cos = Math.Cos(angle), sin = Math.Sin(angle);
            int inside = 0, both = 0;
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    double dx = x + 0.5 - mx, dy = y + 0.5 - my, u = (dx * cos + dy * sin) / a, v = (dy * cos - dx * sin) / b;
                    if (u * u + v * v > 1) continue;
                    inside++;
                    if (iris[y * size + x]) both++;
                }
            if (both < 0.85 * (inside + area - both)) return;
            fix.HasIris = true;
            fix.IrisX = mx; fix.IrisY = my; fix.IrisA = a; fix.IrisB = b;
            fix.IrisAngleDeg = angle * 180 / Math.PI;
        }
    }
}
