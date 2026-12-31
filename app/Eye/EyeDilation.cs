using System;
using System.Collections.Generic;
using System.Threading;

namespace DreamAirEye.Eye
{
    /// <summary>
    /// Pupil dilation, per eye, from the camera pictures. The pupil finder gives the pupil's diameter and the iris finder the iris's, in
    /// the same image; their ratio is what is measured, because it does not change with the camera's distance, a headset slip or the
    /// foreshortening when the eye turns (pupil and iris shrink alike), which a pupil size in pixels would. The ratio becomes
    /// millimetres through the average visible iris (<see cref="EyeDilation.IrisMm"/>), and the output is those millimetres as a share of
    /// the 2 to 8 mm a human pupil spans (what VRCFaceTracking's module reads as <c>PupilL</c> / <c>PupilR</c>, and the module and
    /// VRChat then scale to the avatar). Dilation changes over seconds, so it is measured a few times a second, off the engine thread,
    /// and smoothed.
    /// </summary>
    public static class EyeDilation
    {
        /// <summary>The visible iris's average width, in mm (the horizontal visible iris diameter of an adult, 11.7 mm).</summary>
        public const double IrisMm = 11.7;
        /// <summary>The pupil's range in mm that maps to 0..1: 2 mm (fully constricted) to 8 mm (fully dilated).</summary>
        public const double MinMm = 2, MaxMm = 8;
        /// <summary>Pupil over iris outside this is not a pupil and an iris (a lash or shadow taken for one): the sample is dropped.</summary>
        public const double MinRatio = 0.12, MaxRatio = 0.85;
        /// <summary>The model's raw openness from which an eye is measured: a lid that covers part of the pupil (a narrowed eye, a laugh, a half blink) makes it look smaller than it is.</summary>
        public const double OpenAtLeast = 0.85;
        /// <summary>
        /// ... and the model's squint up to which it is measured: a smile or a laugh pushes the cheek up over the pupil with the eye still
        /// "open" (on the user's recording, 0.24 to 0.34 against 0.56 on the same eyes looking ahead; none of those frames pass this).
        /// </summary>
        public const double SquintAtMost = 0.3;

        /// <summary>Whether the model's reading of an eye says its pupil is whole in the picture: seen, open and not squinting.</summary>
        public static bool Measurable(EyeRaw raw) => raw.Present && raw.Open >= OpenAtLeast && raw.Squint <= SquintAtMost;

        /// <summary>
        /// The ratio of the pupil's diameter to the iris's in an 8-bit grey image framed like the model's input, or NaN when either is not
        /// found confidently (a closed eye, a lid over the iris, glints, a turned eye) or the pair is not plausible. About 3 ms at 112².
        /// </summary>
        public static double Ratio(byte[] image, int size)
        {
            if (image == null || size < 16 || image.Length < size * size) return double.NaN;
            var pupil = EyePupil.Find(image, size, size);
            if (!(pupil is EyePupilFix p) || !p.Confident) return double.NaN;
            var iris = EyeIris.Find(image, size, size, pupil);
            if (!(iris is EyeIrisFix i) || !i.Confident || i.R <= 0) return double.NaN;
            double ratio = p.Diameter / (2 * i.R);
            return ratio >= MinRatio && ratio <= MaxRatio ? ratio : double.NaN;
        }

        /// <summary>Millimetres from the pupil-to-iris ratio.</summary>
        public static double Mm(double ratio) => ratio * IrisMm;

        /// <summary>0..1 over the human range (2 to 8 mm) from millimetres; NaN stays NaN.</summary>
        public static float Normalised(double mm) => double.IsNaN(mm) ? float.NaN : (float)Math.Max(0, Math.Min(1, (mm - MinMm) / (MaxMm - MinMm)));
    }

    /// <summary>
    /// One eye's dilation over time: the median of the last few ratios (a wrong sample from a glint or a lid does not move it), then a
    /// smoothing with a time constant of <see cref="TauS"/>; with no sample for <see cref="StaleS"/> seconds it is unknown (NaN).
    /// Single-threaded: used by <see cref="EyeDilationTracker"/>'s worker, and by tests.
    /// </summary>
    public sealed class EyeDilationFilter
    {
        public const double TauS = 0.5, StaleS = 3.0;
        const int Window = 5;
        readonly double[] recent = new double[Window];
        int count, next;
        double value = double.NaN, valueT, lastSampleT = double.NegativeInfinity;

        /// <summary>A measured ratio (NaN: none this time) at time <paramref name="t"/> in seconds.</summary>
        public void Add(double ratio, double t)
        {
            if (double.IsNaN(ratio)) return;
            if (t - lastSampleT > StaleS) { count = next = 0; value = double.NaN; } // after a gap the old samples are another moment's
            recent[next] = ratio; next = (next + 1) % Window; if (count < Window) count++;
            var sorted = new double[count]; Array.Copy(recent, sorted, count); Array.Sort(sorted);
            double median = sorted[count / 2];
            if (double.IsNaN(value) || t - lastSampleT > StaleS) value = median;
            else value += (median - value) * (1 - Math.Exp(-Math.Max(0, t - valueT) / TauS));
            valueT = t; lastSampleT = t;
        }

        /// <summary>The smoothed ratio at <paramref name="t"/>, NaN once there has been no sample for <see cref="StaleS"/>.</summary>
        public double Value(double t) => double.IsNaN(value) || t - lastSampleT > StaleS ? double.NaN : value;

        /// <summary>Forget everything (the headset came off: the next eye is not this one).</summary>
        public void Reset() { count = next = 0; value = double.NaN; lastSampleT = double.NegativeInfinity; }
    }

    /// <summary>
    /// Runs the dilation measurement on a thread of its own, so the engine thread (which must keep up with the cameras' frame rate)
    /// only hands over the newest pictures and reads the last result. The pupil and iris searches take a few milliseconds each.
    /// </summary>
    public sealed class EyeDilationTracker : IDisposable
    {
        /// <summary>How often each eye is measured.</summary>
        public const double Hz = 12;

        readonly object gate = new object();
        readonly EyeDilationFilter[] filters = { new EyeDilationFilter(), new EyeDilationFilter() };
        readonly ManualResetEventSlim work = new ManualResetEventSlim(false);
        readonly Thread thread;
        volatile bool stopping;
        double nextOffer = double.NegativeInfinity;
        // the job: the newest frames and how the model's input is made from them
        GrayFrame jobL, jobR; EyeSlipOffset offL, offR; EyeInputSpec jobInput; double jobT;

        public EyeDilationTracker()
        {
            thread = new Thread(Run) { IsBackground = true, Name = "eye dilation", Priority = ThreadPriority.BelowNormal };
            thread.Start();
        }

        /// <summary>
        /// Engine thread, per frame: if one is due (<see cref="Hz"/>), hands the eyes' frames to the worker, each only when the eye is
        /// <see cref="EyeDilation.Measurable"/> (<paramref name="measureL"/>/<paramref name="measureR"/>). An eye that is absent (no eye
        /// in front of its camera) is forgotten at once; one that is only blinking or squinting keeps its last value for a while. Never waits.
        /// </summary>
        public void Offer(double t, GrayFrame gl, GrayFrame gr, EyeSlipOffset ol, EyeSlipOffset or, EyeInputSpec input,
                          bool presentL, bool presentR, bool measureL, bool measureR)
        {
            lock (gate)
            {
                if (!presentL) filters[0].Reset();
                if (!presentR) filters[1].Reset();
            }
            if (t < nextOffer) return;
            nextOffer = t + 1.0 / Hz;
            lock (gate)
            {
                jobL = measureL ? gl : null; jobR = measureR ? gr : null; offL = ol; offR = or; jobInput = input; jobT = t;
            }
            work.Set();
        }

        /// <summary>
        /// Each eye's dilation, 0..1 over 2 to 8 mm, NaN when unknown. One eye unknown takes the other's: the pupils react together
        /// (the consensual light reflex).
        /// </summary>
        public void Read(double t, out float l, out float r)
        {
            double ml, mr;
            lock (gate) { ml = EyeDilation.Mm(filters[0].Value(t)); mr = EyeDilation.Mm(filters[1].Value(t)); }
            if (double.IsNaN(ml)) ml = mr;
            if (double.IsNaN(mr)) mr = ml;
            l = EyeDilation.Normalised(ml); r = EyeDilation.Normalised(mr);
        }

        void Run()
        {
            while (!stopping)
            {
                work.Wait();
                work.Reset();
                if (stopping) return;
                GrayFrame gl, gr; EyeSlipOffset ol, or; EyeInputSpec input; double t;
                lock (gate) { gl = jobL; gr = jobR; ol = offL; or = offR; input = jobInput; t = jobT; }
                if (input == null) continue;
                for (int e = 0; e < 2; e++)
                {
                    var frame = e == 0 ? gl : gr;
                    if (frame == null) continue;
                    double ratio;
                    try { ratio = EyeDilation.Ratio(input.Prep(frame, e == 1, e == 0 ? ol : or), input.Size); }
                    catch (Exception) { ratio = double.NaN; } // a picture the finders cannot take is one without a pupil
                    lock (gate) filters[e].Add(ratio, t);
                }
            }
        }

        public void Dispose()
        {
            stopping = true; work.Set();
            thread.Join(1000);
            work.Dispose();
        }
    }
}
