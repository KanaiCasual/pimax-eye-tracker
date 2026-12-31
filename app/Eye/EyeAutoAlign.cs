using System;
using System.Collections.Generic;

namespace DreamAirEye.Eye
{
    /// <summary>
    /// Keeps the gaze aligned by itself as the headset is taken off and put back on, or slips (the original's DriftCorrector in
    /// autocal.py, which the app's port never ran, plus the put-on). Over a few minutes, where your gaze sits on average hardly changes; a
    /// headset that sits differently moves that average. So:
    /// <list type="bullet">
    /// <item>Reference: where the gaze sits on average (the median of open-eye gaze, sampled 4 times a second) in the
    /// <see cref="LearnS"/> after you aligned it (Recentre or the quick calibration), saved with the calibration
    /// (<see cref="EyeCalibration.CentreYaw"/>). Without one, the first <see cref="LearnS"/> of this run, not saved.</item>
    /// <item>Put back on (no eyes for <see cref="OffS"/> or more, then eyes again; also when the engine starts): from the next
    /// <see cref="MinSamples"/> samples (about 30 s of open eyes) the shift that brings their median back to the reference,
    /// reached at <see cref="FastDegS"/> and kept following at that rate as the estimate firms up, for <see cref="LearnS"/>.</item>
    /// <item>Put back on as the presence detector saw it (<see cref="Away"/>: nobody was in front of the cameras, then eyes again):
    /// the same, but from <see cref="PutOnSamples"/> samples (about 5 s of open eyes) and at <see cref="PutOnDegS"/>.</item>
    /// <item>Then, slowly (<see cref="SlowDegS"/>), the same over the last <see cref="WindowS"/>, for slow slip.</item>
    /// </list>
    /// Never more than <see cref="MaxDeg"/> either way. The engine adds <see cref="OffsetYaw"/>/<see cref="OffsetPitch"/> to the
    /// gaze it sends, and feeds the gaze before it.
    /// </summary>
    public sealed class EyeAutoAlign
    {
        public const double SampleS = 0.25, WindowS = 240, OffS = 8, LearnS = 120, OpenAbove = 0.6, SlowDegS = 0.03, FastDegS = 1.0;
        public const int MinSamples = 120;
        /// <summary>After a put-on the presence detector saw (<see cref="Away"/>): realigning starts from this many samples, at this rate.</summary>
        public const int PutOnSamples = 20;
        public const double PutOnDegS = 2.0;
        const int Cap = (int)(WindowS / SampleS) + 2;

        public enum Phase { Learning, Realign, Steady }

        public readonly double MaxDeg;
        public volatile bool Enabled;
        public double OffsetYaw { get; private set; }
        public double OffsetPitch { get; private set; }
        public double RefYaw { get; private set; } = double.NaN;
        public double RefPitch { get; private set; } = double.NaN;
        public Phase State { get; private set; }

        readonly double[] ts = new double[Cap], ys = new double[Cap], ps = new double[Cap], sortY = new double[Cap], sortP = new double[Cap];
        int head, count;
        bool keep, away, quick;
        double learnFrom = double.NaN, lastT = double.NaN, lastSeen = double.NaN, lastSample = double.NegativeInfinity, medY, medP;

        /// <param name="refYaw">The saved reference (<see cref="EyeCalibration.CentreYaw"/>), NaN for none.</param>
        public EyeAutoAlign(double maxDeg, double refYaw, double refPitch, bool enabled)
        {
            MaxDeg = Math.Max(0, maxDeg); Enabled = enabled;
            if (!double.IsNaN(refYaw) && !double.IsNaN(refPitch)) { RefYaw = refYaw; RefPitch = refPitch; State = Phase.Realign; }
            else State = Phase.Learning;
        }

        /// <summary>A reference saved meanwhile (another run learned it); taken unless this one is learning its own.</summary>
        public void Reference(double yaw, double pitch)
        {
            if (State == Phase.Learning || double.IsNaN(yaw) || double.IsNaN(pitch)) return;
            RefYaw = yaw; RefPitch = pitch;
        }

        /// <summary>You just aligned the gaze (Recentre, quick calibration): no shift, and the reference learned again, to be saved.</summary>
        public void Aligned(double t)
        {
            OffsetYaw = OffsetPitch = 0; count = 0; State = Phase.Learning; keep = true; learnFrom = t; away = false; quick = false;
        }

        /// <summary>
        /// Nobody is in front of the cameras (the presence detector: the headset is off). When eyes come back it is a put-on, and the
        /// realign starts from <see cref="PutOnSamples"/> at <see cref="PutOnDegS"/>.
        /// </summary>
        public void Away()
        {
            away = true; quick = true;
        }

        /// <summary>
        /// One frame: whether any eye is there with a usable gaze, the gaze before the shift, whether the eyes are open enough to count.
        /// True once a reference worth saving was learned (<see cref="RefYaw"/>, <see cref="RefPitch"/>).
        /// </summary>
        public bool Feed(bool present, double yaw, double pitch, bool open, double t)
        {
            double dt = double.IsNaN(lastT) ? 0 : Math.Max(0, Math.Min(1, t - lastT));
            lastT = t;
            if (double.IsNaN(learnFrom)) learnFrom = t;
            // no eyes for a while: frames with none, or no frames at all (the cameras may stop while the headset is off)
            if (!double.IsNaN(lastSeen) && t - lastSeen >= OffS) away = true;
            if (!present || double.IsNaN(yaw) || double.IsNaN(pitch)) return false;
            lastSeen = t;
            if (away)
            {
                // put back on: what came before is another fit; a reference being learned then was for the old one
                away = false; count = 0; learnFrom = t;
                if (State == Phase.Learning && double.IsNaN(RefYaw)) { keep = false; quick = false; }
                else State = Phase.Realign;
            }
            bool added = false;
            if (open && t - lastSample >= SampleS)
            {
                lastSample = t;
                int i = (head + count) % Cap;
                ts[i] = t; ys[i] = yaw; ps[i] = pitch;
                if (count < Cap) count++; else head = (head + 1) % Cap;
                added = true;
            }
            while (count > 0 && t - ts[head] > WindowS) { head = (head + 1) % Cap; count--; }
            bool fast = quick && State == Phase.Realign;
            if (count < (fast ? PutOnSamples : MinSamples)) return false;
            if (added) { medY = Median(ys, sortY); medP = Median(ps, sortP); }
            switch (State)
            {
                case Phase.Learning:
                    if (t - learnFrom < LearnS) return false;
                    RefYaw = medY + OffsetYaw; RefPitch = medP + OffsetPitch;
                    State = Phase.Steady;
                    return keep;
                case Phase.Realign:
                    // fast, toward an estimate that firms up as the samples since the put-on grow, for LearnS
                    Toward((fast ? PutOnDegS : FastDegS) * dt);
                    if (t - learnFrom >= LearnS) { State = Phase.Steady; quick = false; }
                    return false;
                default:
                    Toward(SlowDegS * dt);
                    return false;
            }
        }

        /// <summary>Moves the shift toward the one that puts the median on the reference, at most <paramref name="step"/>.</summary>
        void Toward(double step)
        {
            double wy = Clamp(RefYaw - medY), wp = Clamp(RefPitch - medP);
            OffsetYaw += Math.Max(-step, Math.Min(step, wy - OffsetYaw));
            OffsetPitch += Math.Max(-step, Math.Min(step, wp - OffsetPitch));
        }

        double Clamp(double v) => Math.Max(-MaxDeg, Math.Min(MaxDeg, v));

        double Median(double[] v, double[] scratch)
        {
            for (int k = 0; k < count; k++) scratch[k] = v[(head + k) % Cap];
            Array.Sort(scratch, 0, count);
            return count % 2 == 1 ? scratch[count / 2] : 0.5 * (scratch[count / 2 - 1] + scratch[count / 2]);
        }
    }
}
