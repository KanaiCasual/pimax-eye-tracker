// Eye tracking engine, filters.
// Ported from Dream Air Eye Tracking (eyetrack/live.py OneEuro, LidFilter; eyetrack/autocal.py AutoLids),
// Copyright (C) 2026 Venti FBT LLC, used with the author's permission. See ATTRIBUTION.txt.
// Smoothing uses the One Euro Filter (Casiez, Roussel & Vogel, 2012).
using System;
using System.Collections.Generic;

namespace DreamAirEye.Eye
{
    /// <summary>One Euro filter in double precision, as live.py's OneEuro. The first sample passes through.</summary>
    public sealed class OneEuro
    {
        readonly double minCutoff, beta, dCutoff;
        public bool HasValue;
        /// <summary>Filtered value and time of the last sample (valid when <see cref="HasValue"/>).</summary>
        public double X, T;
        double dx;

        public OneEuro(double minCutoff, double beta, double dCutoff = 1.0)
        {
            this.minCutoff = minCutoff; this.beta = beta; this.dCutoff = dCutoff;
        }

        static double Alpha(double cutoff, double dt)
        {
            double tau = 1.0 / (2 * Math.PI * cutoff);
            return 1.0 / (1.0 + tau / dt);
        }

        /// <summary>As live.py's reset: the next sample passes through (the derivative is kept, as there).</summary>
        public void Reset() => HasValue = false;

        /// <summary>Sets the state without filtering (LidFilter's "open_f.x, open_f.t = x, t").</summary>
        public void Set(double x, double t) { X = x; T = t; HasValue = true; }

        public double Filter(double x, double t)
        {
            if (!HasValue)
            {
                X = x; T = t; dx = 0; HasValue = true;
                return x;
            }
            double dt = Math.Max(t - T, 1e-4);
            T = t;
            double d = (x - X) / dt;
            double ad = Alpha(dCutoff, dt);
            dx = ad * d + (1 - ad) * dx;
            double cutoff = minCutoff + beta * Math.Abs(dx);
            double a = Alpha(cutoff, dt);
            X = a * x + (1 - a) * X;
            return X;
        }
    }

    /// <summary>
    /// Eyelid smoothing that never slows down a blink (live.py's LidFilter): closing follows at once, opening is smoothed, and a quick
    /// drop is a blink held fully closed for at least <c>min_closed_s</c>.
    /// The app's outlier gate (§6 rule 5) adds <see cref="ConfirmFrames"/>: the blink latch needs that many frames in a row that meet the
    /// blink condition, unless the caller says the frame is part of a blink of both eyes. 1 = the original behaviour.
    /// The app's independent eyes add <see cref="BlinkStart"/> and <c>keepClosed</c> (an eye of a blink of both eyes reopens with the other).
    /// The "under close_below" latch never sits above <see cref="CloseBelowMax"/> (live.py's 0.35), whatever the calibration says: a lid
    /// lowered slowly or held half-way must show as it is, not snap shut at 0.5. Fast blinks latch on the drop.
    /// The app's independent eyes also set <see cref="QuickReopen"/>: a blink lets go as soon as the eye clearly opens out of it, and the
    /// opening follows the reading instead of rising from 0 through the smoothing.
    /// </summary>
    public sealed class LidFilter
    {
        readonly OneEuro openF;
        readonly double windowS, minClosedS;
        public int ConfirmFrames = 1;
        /// <summary>
        /// Off (live.py): a latched blink lets go once the reading is over 0.5, and the opening rises from 0 through the One Euro filter.
        /// On (The app's independent eyes): it also lets go once the reading rises (higher than the frame before) to <see cref="ReleaseRise"/>
        /// above its lowest in the blink and <see cref="ReleaseMargin"/> above the shut level, and for <see cref="ReopenS"/> after letting go
        /// the output is the reading itself. On the user's recording (2026-12-14, 60 fps) the left eye read 0.45–0.55 for two to four
        /// frames on its way open while the right was past 0.6, so "over 0.5" held the left shut longer, and both eyes then rose from 0
        /// 2–3 frames behind their readings.
        /// </summary>
        public bool QuickReopen;
        public const double ReleaseRise = 0.25, ReleaseMargin = 0.1, ReopenS = 0.25;
        /// <summary>The blink condition: a fall of at least <see cref="Drop"/> within the window to under 0.6, or under <see cref="CloseBelow"/>
        /// (at most <see cref="CloseBelowMax"/>). Set per frame from the user's blink calibration.</summary>
        public double Drop, CloseBelow;
        /// <summary>The highest "under this the eye is shut" level, live.py's close_below: above it only a fast drop latches a blink.</summary>
        public const double CloseBelowMax = 0.35;
        double ShutBelow => Math.Min(CloseBelow, CloseBelowMax);
        readonly List<double> histT = new List<double>(16), histX = new List<double>(16);
        bool hasValue;
        double value, blinkUntil, blinkMin, reopenUntil = double.NegativeInfinity;
        int run;
        public bool InBlink { get; private set; }
        /// <summary>When the current (or last) blink latched; −∞ before the first.</summary>
        public double BlinkStart { get; private set; } = double.NegativeInfinity;

        public LidFilter(double minCutoff, double beta, double drop = 0.3, double windowS = 0.12, double minClosedS = 0.09, double closeBelow = 0.35)
        {
            openF = new OneEuro(minCutoff, beta);
            Drop = drop; this.windowS = windowS; this.minClosedS = minClosedS; CloseBelow = closeBelow;
        }

        public int HistCount => histX.Count;
        public double HistLast => histX[histX.Count - 1];
        public double HistMax { get { double m = double.NegativeInfinity; foreach (var v in histX) if (v > m) m = v; return m; } }

        /// <summary>Whether x at t meets the blink condition, without changing the filter.</summary>
        public bool BlinkCondition(double x, double t)
        {
            double max = x;
            for (int i = 0; i < histX.Count; i++) if (t - histT[i] <= windowS && histX[i] > max) max = histX[i];
            return (max - x >= Drop && x < 0.6) || x < ShutBelow;
        }

        /// <summary>With <see cref="QuickReopen"/>: the level a latched blink lets go at when the reading rises, before it is over 0.5.</summary>
        double ReleaseLevel => Math.Max(ShutBelow + ReleaseMargin, blinkMin + ReleaseRise);

        /// <summary>Whether a latched blink lets go at x (not held), with <paramref name="prev"/> the reading the frame before (NaN: none).</summary>
        bool Releases(double x, double t, double prev) =>
            InBlink && t >= blinkUntil && (x > 0.5 || (QuickReopen && x >= ReleaseLevel && x > prev));

        /// <summary>Whether this frame's x at t would let a latched blink go (unless held), without changing the filter; false when not in a blink.</summary>
        public bool ReleaseReady(double x, double t)
        {
            int n = histX.Count;
            return Releases(x, t, n > 0 && t - histT[n - 1] <= windowS ? histX[n - 1] : double.NaN);
        }

        /// <param name="agreed">This frame's condition counts at once (both eyes agree on the drop).</param>
        /// <param name="keepClosed">A latched blink is not released this frame (the other eye of a blink of both eyes is still shut).</param>
        public double Filter(double x, double t, bool agreed = false, bool keepClosed = false)
        {
            int n = histX.Count;
            double prev = n > 0 && t - histT[n - 1] <= windowS ? histX[n - 1] : double.NaN;
            int w = 0;
            for (int i = 0; i < histX.Count; i++)
                if (t - histT[i] <= windowS) { histT[w] = histT[i]; histX[w] = histX[i]; w++; }
            histT.RemoveRange(w, histT.Count - w); histX.RemoveRange(w, histX.Count - w);
            histT.Add(t); histX.Add(x);
            double recentMax = HistMax;
            bool cond = (recentMax - x >= Drop && x < 0.6) || x < ShutBelow;
            run = cond ? run + 1 : 0;
            // the eye opening out of a blink still reads a quick drop from before it (the window reaches back over the blink): that must
            // not keep it shut
            bool quick = QuickReopen && !keepClosed && Releases(x, t, prev);
            if (cond && !quick && (InBlink || run >= ConfirmFrames || agreed))
            {
                if (!InBlink) { blinkUntil = t + minClosedS; BlinkStart = t; blinkMin = x; }
                InBlink = true;
                if (x < blinkMin) blinkMin = x;
            }
            else if (!keepClosed && Releases(x, t, prev))
            {
                InBlink = false;
                if (QuickReopen)
                {
                    reopenUntil = t + ReopenS;
                    // a new blink is a drop from the opening, not from before this blink
                    histT.RemoveRange(0, histT.Count - 1); histX.RemoveRange(0, histX.Count - 1);
                    run = 0;
                }
            }
            else if (InBlink && x < blinkMin) blinkMin = x;
            if (InBlink || t < blinkUntil)
            {
                value = 0.0; hasValue = true;
                openF.Set(0.0, t);
                return 0.0;
            }
            if (t < reopenUntil)
            {
                // just let go of a blink: the opening as read, from where it is (the smoothing takes over from here afterwards)
                value = x; hasValue = true;
                openF.Set(x, t);
                return x;
            }
            if (hasValue && x < value)
            {
                value = x;
                openF.Set(x, t);
                return x;
            }
            value = openF.Filter(x, t); hasValue = true;
            return value;
        }
    }

    /// <summary>
    /// autocal.py's AutoLids: keeps learning what "fully open" reads as for this user. A 120 s window of raw openness per eye; every 10 s,
    /// with at least 600 samples of which at least 300 above 0.5, open_ref moves 15 % toward the 80th percentile of the open ones
    /// (clamped to 0.7..1.15). In memory only.
    /// </summary>
    public sealed class AutoLids
    {
        readonly double windowS;
        readonly Queue<(double t, double v)>[] samples = { new Queue<(double, double)>(), new Queue<(double, double)>() };
        double lastUpdate;
        double[] scratch = new double[0];
        public EyeCalibration Calibration;

        public AutoLids(EyeCalibration calibration, double windowS = 120.0) { Calibration = calibration; this.windowS = windowS; }

        /// <summary>Raw (uncalibrated) openness of the eyes present this frame; NaN = eye absent.</summary>
        public void Feed(double openLeft, double openRight, double t)
        {
            for (int e = 0; e < 2; e++)
            {
                double v = e == 0 ? openLeft : openRight;
                if (double.IsNaN(v)) continue;
                var q = samples[e];
                q.Enqueue((t, v));
                while (q.Count > 0 && t - q.Peek().t > windowS) q.Dequeue();
            }
            if (t - lastUpdate < 10.0) return;
            lastUpdate = t;
            for (int e = 0; e < 2; e++)
            {
                var q = samples[e];
                if (q.Count < 600) continue;
                if (scratch.Length < q.Count) scratch = new double[q.Count * 2];
                int n = 0;
                foreach (var s in q) if (s.v > 0.5) scratch[n++] = s.v;
                if (n < 300) continue;
                Array.Sort(scratch, 0, n);
                double target = Math.Min(1.15, Math.Max(0.7, Percentile(scratch, n, 80)));
                var d = Calibration.Eyes[e];
                d.OpenRef = d.OpenRef + 0.15 * (target - d.OpenRef);
            }
        }

        /// <summary>numpy.percentile's default (linear) on sorted[0..n).</summary>
        internal static double Percentile(double[] sorted, int n, double q)
        {
            double pos = q / 100.0 * (n - 1);
            int lo = (int)Math.Floor(pos);
            int hi = Math.Min(lo + 1, n - 1);
            double f = pos - lo, diff = sorted[hi] - sorted[lo];
            return f >= 0.5 ? sorted[hi] - diff * (1 - f) : sorted[lo] + diff * f; // numpy's _lerp, both branches
        }
    }
}
