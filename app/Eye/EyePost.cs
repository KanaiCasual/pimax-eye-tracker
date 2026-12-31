// Eye tracking engine, post-processing: per-eye gaze and eyelids (The app's default), or the original's eyelid linking, eye fusion and
// vergence; gaze smoothing, squint / wide / brows.
// The "fused" mode is ported from Dream Air Eye Tracking (eyetrack/live.py PostProcessor), Copyright (C) 2026 Venti FBT LLC, used
// with the author's permission. See ATTRIBUTION.txt. The outlier gate (design §6) and the "independent" mode are the app's own.
using System;

namespace DreamAirEye.Eye
{
    /// <summary>One eye's calibrated prediction in double precision (live.py's per-eye dict after calibration).</summary>
    public struct EyePred
    {
        public bool Present;
        public double Yaw, Pitch, LogVar, Open, Squint, Wide, BrowUp, BrowDown;
        /// <summary>The model's own squint reading, before the calibration's squint range: how much of the pupil the lids cover, which decides how far the gaze can be trusted (<see cref="EyeSquintGaze"/>).</summary>
        public double SquintRaw;
        /// <summary>
        /// The squint floor raised <see cref="Open"/> (<see cref="EyeCalibration.Apply"/>); <see cref="OpenLid"/> is then the openness from
        /// the eyelid reading alone, which a winking eye goes by (<see cref="EyePost.WinkOpenAt"/>): a tight wink's squint does not open it.
        /// </summary>
        public bool Floored;
        public double OpenLid;
        /// <summary>The calibration that made it (<see cref="EyeCalibration.Apply"/>), for the user's wink and blink measurements; null: none.</summary>
        public EyeCalibration Cal;
    }

    /// <summary>
    /// One processed frame. Angles in degrees (+yaw right, +pitch up), the rest 0..1. NaN = not provided (pupils in phase 1).
    /// <see cref="GazeValid"/> (The app's addition to the design's contract) is false once no eye has given a usable gaze for longer than
    /// the gate's <c>hold_ms</c>; the outputs then mark the gaze invalid.
    /// </summary>
    public struct EyeOutput
    {
        /// <summary>
        /// Per eye. <see cref="ConfL"/>/<see cref="ConfR"/>: the gaze confidence actually used, 0..1 (see <see cref="EyePost.Certainty"/>),
        /// times how open the eye is, 0 when the gate dropped the eye's gaze. <see cref="WeightL"/>/<see cref="WeightR"/>: live.py's
        /// conf_l / conf_r, the fusion weight exp(−½·logvar)·lid (0..20).
        /// </summary>
        public float LeftYaw, LeftPitch, RightYaw, RightPitch, Vergence, ConfL, ConfR, WeightL, WeightR,
            OpenL, OpenR, SquintL, SquintR, WideL, WideR, BrowUpL, BrowUpR, BrowDownL, BrowDownR,
            PupilL, PupilR;
        /// <summary>Both eyes as one gaze: the confidence-weighted mean of the eyes with a usable gaze (fused mode: the fused gaze).</summary>
        public float CombinedYaw, CombinedPitch;
        public bool PresentL, PresentR;
        /// <summary>Independent mode: this eye's gaze is the other eye's (plus their last offset), its own being lost this frame.</summary>
        public bool BorrowL, BorrowR;
        public long Frame;
        public double T;
        public bool GazeValid;
    }

    /// <summary>Frames rejected or held by each rule of the outlier gate (design §6). Written by the engine thread only.</summary>
    public sealed class EyeGateCounters
    {
        /// <summary>Rule 1: an eye's gaze dropped for its log-variance (absolute or above its running median).</summary>
        public long Confidence;
        /// <summary>
        /// Rule 2: an eye's gaze dropped because the eyes disagreed. Fused mode: more than max_vergence_deg / max_pitch_diff_deg apart,
        /// the less confident eye dropped. Independent mode: only eyes pointing apart (diverging beyond max_divergence_deg) or a
        /// vertical split beyond max_pitch_diff_deg, and only when one eye is clearly less confident (under half the other's weight).
        /// </summary>
        public long Disagreement;
        /// <summary>Rule 3: frames with a jump held for confirmation (once per frame, either eye).</summary>
        public long JumpHeld;
        /// <summary>Rule 4: frames sent with the gaze invalid after hold_ms without a usable gaze.</summary>
        public long HoldExpired;
        /// <summary>Rule 5: a one-eye eyelid dip that did not latch a blink.</summary>
        public long LidDip;
        /// <summary>Frames an open eye was kept open while the other eye winked, its dip within the user's measured wink dip.</summary>
        public long WinkGuard;

        public EyeGateCounters Clone() => (EyeGateCounters)MemberwiseClone();
    }

    /// <summary>
    /// The post-processing. <see cref="EyeConfig.EyeMode"/> "independent" (default): each eye on its own (<see cref="ProcessIndependent"/>);
    /// "fused": live.py's PostProcessor (<see cref="ProcessFused"/>). Both with the outlier gate when <see cref="EyeConfig.OutlierGate"/> is on.
    /// </summary>
    public sealed class EyePost
    {
        const int MedianWindow = 61, MedianMinSamples = 15;
        /// <summary>Gate rule 2 (independent): an eye is clearly less confident under this fraction of the other's weight.</summary>
        const double ClearlyWorse = 0.5;
        /// <summary>
        /// A blink of both eyes (latched within blink_pair_ms of each other), for at most <see cref="PairHoldMaxS"/> from its start: an eye
        /// whose own reading is still under <see cref="PairOpenBelow"/> stays shut while the other is shut (the user's model reads the left
        /// eye 0.5–0.6 through a natural blink), and an eye not yet latched is shown shut once its reading is under
        /// <see cref="PairCloseBelow"/> (a slow blink). An open eye (a wink) reads above both and is never held or pulled: on the user's
        /// recording the open eye read 0.46 at its lowest at the start of a wink and over 0.65 from 130 ms after it.
        /// </summary>
        const double PairHoldMaxS = 0.5, PairOpenBelow = 0.65, PairCloseBelow = 0.4;
        /// <summary>
        /// A wink: one eye latched shut for at least <see cref="WinkAfterS"/> while the other reads open (not latched, at least the wink
        /// guard's level). It stays shut, going by its own eyelid reading (never the squint floor: a tight wink reads a strong squint),
        /// until that reading is at least <see cref="WinkOpenAt"/>, or within <see cref="WinkAlike"/> of the other eye (both eyes alike:
        /// no longer a wink, e.g. both squinting), for <see cref="WinkOpenFrames"/> frames in a row; then it lets go as any blink does. A
        /// closed eye whose reading drifts up (the head tilted toward it) does not open.
        /// From the user's recordings (2026-12-12, 2026-12-14): a held wink reads 0.00 (median) with the open eye at 0.96–0.99; a squint
        /// reads 0.52–0.83 raw (1st–99th percentile, about 0.45–0.81 calibrated) with both eyes within 0.11 of each other (95th
        /// percentile); an eye opening from a wink passes 0.65 within 1–7 frames (mostly 2–5); a natural blink's eye is latched 0.1–0.15 s.
        /// 0.65 is the level the blink pairing already counts as clearly open (<see cref="PairOpenBelow"/>), 0.15 over half open, so a closed
        /// eye drifting up to about half open stays shut, and a one-eye squint after a wink (0.6–0.75 on the recording) opens within a few frames.
        /// </summary>
        public const double WinkAfterS = 0.3, WinkOpenAt = PairOpenBelow, WinkAlike = 0.15;
        public const int WinkOpenFrames = 3;
        /// <summary>The lid filter's quick-drop size without a blink calibration (live.py's LidFilter drop).</summary>
        const double LidDropDefault = 0.3;
        /// <summary>
        /// The wink guard starts for an eye that still reads at least this open when the other eye's blink condition is met (without the
        /// blink section's own value). On the user's recording the open eye read 0.96 and 0.75 when a wink shut the other eye, and the
        /// trailing eye of a natural blink 0.31–0.47.
        /// </summary>
        public const double WinkOpenAboveDefault = 0.65;
        /// <summary>Jump-hold slots: 0 left, 1 right (independent), 2 the fused gaze.</summary>
        const int Fused = 2;

        readonly EyeConfig c;
        readonly bool gate, independent;
        readonly OneEuro fYaw, fPitch, fVerg;
        readonly OneEuro[] fEyeYaw, fEyePitch;
        readonly OneEuro[] fSquint, fWide, fBrowUp, fBrowDown;
        /// <summary>
        /// An eye is not sent as wide while the other one, present, reads shut (with the outlier gate on, as the app's own additions are): that is a wink, and the model reads the open eye of a wink
        /// as wide (and the brow up) where it has not seen one, at a hard side look above all.
        /// </summary>
        public const double WideOtherShut = 0.3;
        /// <summary>With both eyes open (independent mode, outlier gate on) an eye's wide is at most the other eye's reading plus this.</summary>
        public const double WideAgreeMargin = 0.4;
        readonly LidFilter[] lid;
        double vergence;
        int winkL, winkR;

        public readonly EyeGateCounters Counters = new EyeGateCounters();
        readonly double[][] logvars = { new double[MedianWindow], new double[MedianWindow] };
        readonly int[] logvarCount = new int[2], logvarNext = new int[2];
        readonly double[] scratch = new double[MedianWindow];
        double lastGoodT = double.NaN;

        // gate rule 3 per slot; heldYaw/heldPitch are also the gaze held while no eye gives one
        readonly bool[] pending = new bool[3], hasHeld = new bool[3];
        readonly double[] heldYaw = new double[3], heldPitch = new double[3], pendYaw = new double[3], pendPitch = new double[3];
        readonly int[] confirms = new int[3], heldFrames = new int[3];

        // independent mode, per eye
        readonly double[] inYaw = new double[2], inPitch = new double[2];        // what went into the eye's gaze filter last
        readonly double[] offYaw = new double[2], offPitch = new double[2];      // this eye minus the other, last seen both valid
        readonly double[] fromYaw = new double[2], fromPitch = new double[2];    // the borrowed or held gaze when the eye came back
        readonly double[] returnT = { double.NegativeInfinity, double.NegativeInfinity };
        readonly bool[] lost = new bool[2];
        readonly double[] ownYaw = new double[2], ownPitch = new double[2], w = new double[2], open = new double[2], lidF = new double[2], cert = new double[2];
        readonly bool[] valid = new bool[2];
        // the gaze held through a hard squint: per eye (independent), and the fused gaze
        readonly EyeSquintGaze[] squintGaze = { new EyeSquintGaze(), new EyeSquintGaze() };
        readonly EyeSquintGaze fusedSquintGaze = new EyeSquintGaze();
        // the wink guard, per eye: kept open (at guardLevel) while the other eye is shut and this one dips only within its wink dip
        readonly bool[] guard = new bool[2], present = new bool[2];
        readonly double[] guardLevel = new double[2], lidIn = new double[2];
        // the wink hold, per eye: latched shut while the other eye is open; frames in a row its own reading was open enough to let go
        readonly bool[] winking = new bool[2], hold = new bool[2];
        readonly int[] winkOpenRun = new int[2];
        double lastT = double.NaN;

        /// <summary>The running model's gaze error on hard squints on its held-out recording, set by the engine (NaN: unknown); sets how far the squint hold is needed (<see cref="EyeSquintGaze.Floor"/>).</summary>
        public double SquintGazeErrDeg = double.NaN;

        public EyePost(EyeConfig config)
        {
            c = config;
            gate = c.OutlierGate;
            independent = c.Independent;
            fYaw = new OneEuro(c.GazeMinCutoff, c.GazeBeta);
            fPitch = new OneEuro(c.GazeMinCutoff, c.GazeBeta);
            fVerg = new OneEuro(0.5, 0.0);
            OneEuro[] Pair(double cutoff, double beta) => new[] { new OneEuro(cutoff, beta), new OneEuro(cutoff, beta) };
            fEyeYaw = Pair(c.GazeMinCutoff, c.GazeBeta); fEyePitch = Pair(c.GazeMinCutoff, c.GazeBeta);
            fSquint = Pair(c.LidMinCutoff, c.LidBeta); fWide = Pair(c.LidMinCutoff, c.LidBeta);
            fBrowUp = Pair(c.LidMinCutoff, c.LidBeta); fBrowDown = Pair(c.LidMinCutoff, c.LidBeta);
            lid = new[] { new LidFilter(c.LidMinCutoff, c.LidBeta, closeBelow: c.BlinkCloseBelow), new LidFilter(c.LidMinCutoff, c.LidBeta, closeBelow: c.BlinkCloseBelow) };
            if (gate) lid[0].ConfirmFrames = lid[1].ConfirmFrames = Math.Max(1, c.LidConfirmFrames);
            lid[0].QuickReopen = lid[1].QuickReopen = independent;
        }

        /// <summary>The mode this instance runs (read from the config once, at construction).</summary>
        public bool Independent => independent;

        /// <summary>After a calibration: the gaze filters start afresh (live.py resets post.f).</summary>
        public void ResetGaze()
        {
            fYaw.Reset(); fPitch.Reset();
            for (int e = 0; e < 2; e++) { fEyeYaw[e].Reset(); fEyePitch[e].Reset(); returnT[e] = double.NegativeInfinity; lost[e] = false; }
            for (int k = 0; k < 3; k++) { pending[k] = false; heldFrames[k] = 0; hasHeld[k] = false; }
            squintGaze[0].Reset(); squintGaze[1].Reset(); fusedSquintGaze.Reset();
        }

        static double Clip(double v, double lo, double hi) => v < lo ? lo : v > hi ? hi : v;
        static double Conf(double logvar) => Math.Exp(-0.5 * Math.Max(-6.0, Math.Min(6.0, logvar)));

        /// <summary>
        /// The model's certainty about an eye's gaze, 0..1, from its log-variance: 1 at −6 (the most certain live.py counts) falling
        /// linearly to 0 at <paramref name="gateLogvarAbs"/> (gate_logvar_abs, −2.5: where the gate drops the eye). With the gaze output
        /// scaled by 20°, that is a standard deviation of about 1° at 1 and 5.7° at 0.
        /// </summary>
        public static double Certainty(double logvar, double gateLogvarAbs) =>
            Clip((gateLogvarAbs - logvar) / Math.Max(0.5, gateLogvarAbs + 6.0), 0, 1);

        double RunningMedian(int e)
        {
            int n = logvarCount[e];
            Array.Copy(logvars[e], scratch, n);
            Array.Sort(scratch, 0, n);
            return n % 2 == 1 ? scratch[n / 2] : (scratch[n / 2 - 1] + scratch[n / 2]) / 2;
        }

        /// <summary>Gate rule 1 for one present eye: whether its gaze is too uncertain. Its log-variance then joins the window.</summary>
        bool Unsure(int e, double logvar)
        {
            bool bad = logvar > c.GateLogvarAbs || (logvarCount[e] >= MedianMinSamples && logvar > RunningMedian(e) + c.GateLogvarRel);
            logvars[e][logvarNext[e]] = logvar;
            logvarNext[e] = (logvarNext[e] + 1) % MedianWindow;
            if (logvarCount[e] < MedianWindow) logvarCount[e]++;
            return bad;
        }

        public EyeOutput Process(in EyePred l, in EyePred r, double t) => independent ? ProcessIndependent(l, r, t) : ProcessFused(l, r, t);

        /// <summary>
        /// Each eye on its own. Gaze: the eye's calibrated gaze through its own One Euro filter; crossing and converging come through as
        /// they are. An eye whose gaze is lost (not present, eyelid shut, or dropped by the gate) borrows the other eye's gaze plus the
        /// last offset seen between them (decaying to 0, borrow_offset_decay_s), and blends back to its own over borrow_blend_ms.
        /// Eyelids, squint and wide: each eye's own reading and filters; both eyes starting to close within blink_pair_ms is a blink: both
        /// latch at once and reopen together (see <see cref="PairOpenBelow"/>). With the user's wink calibration (<see cref="EyeCalibration.Eye.WinkDip"/>)
        /// a wink cannot pull the open eye: while the other eye is shut, an eye that was open dips only within its measured wink dip
        /// counts as open (the wink guard), so it neither latches nor pairs; only closing beyond that dip is a blink of both eyes.
        /// The blink thresholds and pairing window are the user's (blink section) when measured. A blink lets go as soon as the eye opens
        /// out of it and the opening follows the reading (<see cref="LidFilter.QuickReopen"/>); a wink holds until the closed eye clearly
        /// opens, by its eyelid reading, not the squint floor (<see cref="WinkOpenAt"/>).
        /// </summary>
        EyeOutput ProcessIndependent(in EyePred l, in EyePred r, double t)
        {
            double cb = c.BlinkCloseBelow;
            double dt = double.IsNaN(lastT) ? 0 : Math.Max(0, t - lastT);
            lastT = t;
            bool pl = l.Present, pr = r.Present;
            for (int e = 0; e < 2; e++)
            {
                ref readonly EyePred p = ref (e == 0 ? ref l : ref r);
                open[e] = p.Present ? Clip(p.Open, 0, 1.2) : 1.0;
                lidF[e] = Clip((open[e] - cb) / 0.3, 0, 1);
                w[e] = p.Present ? Conf(p.LogVar) * lidF[e] : 0.0;
                cert[e] = p.Present ? Certainty(p.LogVar, c.GateLogvarAbs) : 0.0;
            }
            if (gate)
            {
                if (pl && Unsure(0, l.LogVar)) { if (w[0] > 0) Counters.Confidence++; w[0] = 0; }
                if (pr && Unsure(1, r.LogVar)) { if (w[1] > 0) Counters.Confidence++; w[1] = 0; }
                // rule 2: converging and crossing are real; only eyes pointing apart (or split vertically) are not, and then only a
                // clearly less confident eye is dropped (with two equally sure eyes there is no telling which one is wrong)
                if (w[0] > 0 && w[1] > 0 && (r.Yaw - l.Yaw > c.MaxDivergenceDeg || Math.Abs(l.Pitch - r.Pitch) > c.MaxPitchDiffDeg))
                {
                    if (w[0] < ClearlyWorse * w[1]) { w[0] = 0; Counters.Disagreement++; }
                    else if (w[1] < ClearlyWorse * w[0]) { w[1] = 0; Counters.Disagreement++; }
                }
            }

            // each eye's own gaze, with gate rule 3 per eye
            bool any = false, heldAny = false;
            for (int e = 0; e < 2; e++)
            {
                ref readonly EyePred p = ref (e == 0 ? ref l : ref r);
                valid[e] = w[e] > 1e-6;
                if (!valid[e]) continue;
                double y = p.Yaw, pi = p.Pitch;
                if (gate && JumpHold(e, y, pi)) { y = heldYaw[e]; pi = heldPitch[e]; heldAny = true; }
                else { heldYaw[e] = y; heldPitch[e] = pi; hasHeld[e] = true; }
                squintGaze[e].Apply(EyeSquintGaze.Trust(p.SquintRaw, EyeSquintGaze.Floor(SquintGazeErrDeg)), c.SquintGazeHoldS, t, ref y, ref pi);
                ownYaw[e] = y; ownPitch[e] = pi;
                any = true;
            }
            if (gate && any) lastGoodT = t;
            if (heldAny) Counters.JumpHeld++;
            if (valid[0] && valid[1])
            {
                offYaw[0] = ownYaw[0] - ownYaw[1]; offPitch[0] = ownPitch[0] - ownPitch[1];
                offYaw[1] = -offYaw[0]; offPitch[1] = -offPitch[0];
            }
            else if (dt > 0)
            {
                double k = c.BorrowOffsetDecayS > 0 ? Math.Exp(-dt / c.BorrowOffsetDecayS) : 0.0;
                for (int e = 0; e < 2; e++) { offYaw[e] *= k; offPitch[e] *= k; }
            }

            var o = new EyeOutput { PresentL = pl, PresentR = pr, T = t, PupilL = float.NaN, PupilR = float.NaN, GazeValid = true };
            double blendS = c.BorrowBlendMs / 1000.0;
            double yawL = 0, pitchL = 0, yawR = 0, pitchR = 0;
            for (int e = 0; e < 2; e++)
            {
                int other = 1 - e;
                double y, pi;
                bool borrow = false;
                if (valid[e])
                {
                    if (lost[e]) { lost[e] = false; returnT[e] = t; fromYaw[e] = inYaw[e]; fromPitch[e] = inPitch[e]; }
                    y = ownYaw[e]; pi = ownPitch[e];
                    if (blendS > 0 && t - returnT[e] < blendS)
                    {
                        double k = (t - returnT[e]) / blendS;
                        y = fromYaw[e] + k * (y - fromYaw[e]); pi = fromPitch[e] + k * (pi - fromPitch[e]);
                    }
                }
                else
                {
                    lost[e] = true;
                    if (valid[other]) { y = ownYaw[other] + offYaw[e]; pi = ownPitch[other] + offPitch[e]; borrow = true; }
                    else { y = inYaw[e]; pi = inPitch[e]; } // no eye sees: hold where this eye was looking
                }
                inYaw[e] = y; inPitch[e] = pi;
                double yf = fEyeYaw[e].Filter(y, t) + c.YawOffsetDeg, pf = fEyePitch[e].Filter(pi, t) + c.PitchOffsetDeg;
                if (e == 0) { yawL = yf; pitchL = pf; o.BorrowL = borrow; } else { yawR = yf; pitchR = pf; o.BorrowR = borrow; }
            }
            if (gate && !(t - lastGoodT <= c.HoldMs / 1000.0)) { o.GazeValid = false; Counters.HoldExpired++; }
            o.LeftYaw = (float)yawL; o.LeftPitch = (float)pitchL; o.RightYaw = (float)yawR; o.RightPitch = (float)pitchR;
            vergence = yawL - yawR;
            o.Vergence = (float)vergence;
            double cL = valid[0] ? cert[0] * lidF[0] : 0.0, cR = valid[1] ? cert[1] * lidF[1] : 0.0;
            o.ConfL = (float)cL; o.ConfR = (float)cR;
            o.WeightL = (float)w[0]; o.WeightR = (float)w[1];
            double cs = cL + cR;
            if (cs > 1e-6) { o.CombinedYaw = (float)((cL * yawL + cR * yawR) / cs); o.CombinedPitch = (float)((cL * pitchL + cR * pitchR) / cs); }
            else { o.CombinedYaw = (float)((yawL + yawR) / 2); o.CombinedPitch = (float)((pitchL + pitchR) / 2); }

            // eyelids: each on its own; both eyes starting to close within the pairing window latch together and reopen together
            var cal = l.Cal ?? r.Cal;
            double pairS = (cal != null && !double.IsNaN(cal.BlinkPairMs) ? cal.BlinkPairMs : c.BlinkPairMs) / 1000.0;
            double winkAbove = cal?.WinkOpenAbove ?? WinkOpenAboveDefault;
            present[0] = pl; present[1] = pr;
            for (int e = 0; e < 2; e++)
            {
                var d = cal?.Eyes[e];
                lid[e].CloseBelow = d != null && !double.IsNaN(d.BlinkCloseBelow) ? d.BlinkCloseBelow : cb;
                lid[e].Drop = d != null && !double.IsNaN(d.BlinkDrop) ? d.BlinkDrop : LidDropDefault;
                lidIn[e] = open[e];
            }
            for (int e = 0; e < 2; e++)
            {
                int other = 1 - e;
                bool otherShut = present[other] && (lid[other].InBlink || lid[other].BlinkCondition(open[other], t));
                double floor = cal != null && present[e] && otherShut ? cal.WinkFloor(e, Clip(1 - open[other], 0, 1)) : double.NaN;
                if (double.IsNaN(floor)) { guard[e] = false; continue; }
                if (!guard[e] && !lid[e].InBlink && open[e] >= winkAbove) { guard[e] = true; guardLevel[e] = Math.Min(1.0, open[e]); }
                if (!guard[e]) continue;
                if (open[e] >= floor) { lidIn[e] = Math.Max(open[e], guardLevel[e]); Counters.WinkGuard++; }
                else guard[e] = false; // closed beyond its wink dip: its own reading again (a blink of both eyes)
            }
            // the wink hold: an eye latched shut long enough while the other is open stays shut, on its eyelid reading alone (a tight
            // wink's squint must not lift it), until that reading clearly opens; then it goes by its usual reading and lets go
            for (int e = 0; e < 2; e++)
            {
                int other = 1 - e;
                hold[e] = false;
                if (!present[e] || !lid[e].InBlink) { winking[e] = false; winkOpenRun[e] = 0; continue; }
                if (winkOpenRun[e] >= WinkOpenFrames) continue; // this wink has opened: it lets go as any blink does
                if (!winking[e] && present[other] && !lid[other].InBlink && open[other] >= winkAbove && t - lid[e].BlinkStart >= WinkAfterS) winking[e] = true;
                if (!winking[e]) continue;
                ref readonly EyePred p = ref (e == 0 ? ref l : ref r);
                double own = p.Floored ? Clip(p.OpenLid, 0, 1.2) : open[e];
                winkOpenRun[e] = own >= WinkOpenAt || own >= open[other] - WinkAlike ? winkOpenRun[e] + 1 : 0;
                if (winkOpenRun[e] >= WinkOpenFrames) continue;
                hold[e] = true;
                lidIn[e] = own;
            }
            bool condL = pl && lid[0].BlinkCondition(lidIn[0], t), condR = pr && lid[1].BlinkCondition(lidIn[1], t);
            bool wasL = lid[0].InBlink, wasR = lid[1].InBlink;
            bool agreeL = (condL && condR) || (wasR && t - lid[1].BlinkStart <= pairS);
            bool agreeR = (condL && condR) || (wasL && t - lid[0].BlinkStart <= pairS);
            bool paired = wasL && wasR && Math.Abs(lid[0].BlinkStart - lid[1].BlinkStart) <= pairS && t - Math.Min(lid[0].BlinkStart, lid[1].BlinkStart) <= PairHoldMaxS;
            // a blink of both eyes: an eye not yet clearly open waits while the other is still shut (not about to let go this frame);
            // both asked before either filter runs, so neither eye goes first
            bool shutL = paired && !lid[0].ReleaseReady(lidIn[0], t), shutR = paired && !lid[1].ReleaseReady(lidIn[1], t);
            o.OpenL = (float)Clip(lid[0].Filter(lidIn[0], t, agreeL, hold[0] || (shutR && lidIn[0] < PairOpenBelow)), 0, 1);
            o.OpenR = (float)Clip(lid[1].Filter(lidIn[1], t, agreeR, hold[1] || (shutL && lidIn[1] < PairOpenBelow)), 0, 1);
            // a slow blink: one eye latched, the other closing too (its own reading under PairCloseBelow, not latched in this blink) is shown shut with it
            if (lid[0].InBlink && !lid[1].InBlink && pr && lidIn[1] < PairCloseBelow && t - lid[0].BlinkStart <= PairHoldMaxS && lid[1].BlinkStart < lid[0].BlinkStart - pairS) o.OpenR = 0;
            if (lid[1].InBlink && !lid[0].InBlink && pl && lidIn[0] < PairCloseBelow && t - lid[1].BlinkStart <= PairHoldMaxS && lid[0].BlinkStart < lid[1].BlinkStart - pairS) o.OpenL = 0;
            if (gate)
            {
                if (condL && !wasL && !lid[0].InBlink) Counters.LidDip++;
                if (condR && !wasR && !lid[1].InBlink) Counters.LidDip++;
            }

            // squint / wide: each eye's own; brows blended by brow_link (brow_gain 0 by default: not sent)
            double confL = w[0] + 0.05, confR = w[1] + 0.05, den = (pl ? confL : 0) + (pr ? confR : 0);
            double Avg(double vl, double vr) => den > 0 ? ((pl ? confL * vl : 0) + (pr ? confR * vr : 0)) / den : 0.0;
            double avgBu = Avg(l.BrowUp, r.BrowUp), avgBd = Avg(l.BrowDown, r.BrowDown);
            for (int e = 0; e < 2; e++)
            {
                ref readonly EyePred p = ref (e == 0 ? ref l : ref r);
                double sq = p.Present ? Clip(p.Squint * c.SquintGain, 0, 1) : 0.0, wd = p.Present ? Clip(p.Wide * c.WideGain, 0, 1) : 0.0;
                if (sq > wd) wd = 0.0; else sq = 0.0;
                if (open[e] < 0.7) wd = 0.0;
                if (gate && (e == 0 ? pr : pl) && open[1 - e] < WideOtherShut) wd = 0.0; // a wink: the open eye is not wide (the face reads it so far out)
                // both eyes open: one is not read far wider than the other (a hard side look reads one eye wide on its own); the fused mode's link does this there
                // (not while the other eye squints: one eye squinting and the other widening is an expression of its own)
                if (gate && (e == 0 ? pr : pl) && open[1 - e] >= 0.7 && Clip((e == 0 ? r.Squint : l.Squint) * c.SquintGain, 0, 1) < 0.3)
                    wd = Math.Min(wd, Clip((e == 0 ? r.Wide : l.Wide) * c.WideGain, 0, 1) + WideAgreeMargin);
                float squint = (float)Clip(fSquint[e].Filter(sq, t), 0, 1), wide = (float)Clip(fWide[e].Filter(wd, t), 0, 1);
                Brows(e, p.Present ? p.BrowUp : 0.0, p.Present ? p.BrowDown : 0.0, avgBu, avgBd, t, out float browUp, out float browDown);
                if (e == 0) { o.SquintL = squint; o.WideL = wide; o.BrowUpL = browUp; o.BrowDownL = browDown; }
                else { o.SquintR = squint; o.WideR = wide; o.BrowUpR = browUp; o.BrowDownR = browDown; }
            }
            return o;
        }

        void Brows(int e, double bu, double bd, double avgBu, double avgBd, double t, out float browUp, out float browDown)
        {
            bu = Clip((bu + c.BrowLink * (avgBu - bu)) * c.BrowGain, 0, 1);
            bd = Clip((bd + c.BrowLink * (avgBd - bd)) * c.BrowGain, 0, 1);
            if (bu > bd) bd = 0.0; else bu = 0.0;
            browUp = (float)Clip(fBrowUp[e].Filter(bu, t), 0, 1); browDown = (float)Clip(fBrowDown[e].Filter(bd, t), 0, 1);
        }

        /// <summary>
        /// live.py's PostProcessor (eye_mode "fused"), plus the outlier gate: eyelids pulled together unless a wink lasts, one fused gaze
        /// with a clamped vergence, squint and wide blended toward the eyes' average, one eye's blink closing a dropping other eye.
        /// </summary>
        EyeOutput ProcessFused(in EyePred l, in EyePred r, double t)
        {
            double cb = c.BlinkCloseBelow;
            bool pl = l.Present, pr = r.Present;
            double oL = pl ? Clip(l.Open, 0, 1.2) : 1.0, oR = pr ? Clip(r.Open, 0, 1.2) : 1.0;
            double ownL = oL, ownR = oR; // each eye's own reading, before the linking below
            // eyelids: pulled together unless one is clearly shut and the other clearly open (a wink)
            if (pl && pr)
            {
                bool wink = c.WinkEnabled && Math.Abs(oL - oR) > 0.45 && Math.Min(oL, oR) < cb;
                winkL = wink ? winkL + 1 : 0;
                winkR = wink ? winkR + 1 : 0;
                if (!(wink && winkL > 6))
                {
                    double cL = Conf(l.LogVar), cR = Conf(r.LogVar);
                    double m = (cL * oL + cR * oR) / Math.Max(cL + cR, 1e-6);
                    double side = Math.Min(1.0, Math.Abs(0.5 * (l.Yaw + r.Yaw)) / 25.0);
                    double k = c.LidLink + (1.0 - c.LidLink) * c.SideLinkBoost * side;
                    oL += k * (m - oL);
                    oR += k * (m - oR);
                }
            }

            // gaze confidence per eye
            double wL = pl ? Conf(l.LogVar) * Clip((oL - cb) / 0.3, 0, 1) : 0.0;
            double wR = pr ? Conf(r.LogVar) * Clip((oR - cb) / 0.3, 0, 1) : 0.0;
            if (gate)
            {
                if (pl && Unsure(0, l.LogVar)) { if (wL > 0) Counters.Confidence++; wL = 0; }
                if (pr && Unsure(1, r.LogVar)) { if (wR > 0) Counters.Confidence++; wR = 0; }
                if (wL > 0 && wR > 0 && (Math.Abs(l.Yaw - r.Yaw) > c.MaxVergenceDeg || Math.Abs(l.Pitch - r.Pitch) > c.MaxPitchDiffDeg))
                {
                    Counters.Disagreement++;
                    if (wL >= wR) wR = 0; else wL = 0;
                }
            }
            double tot = wL + wR, yaw, pitch;
            if (tot > 1e-6)
            {
                // an eye whose lids cover the pupil counts for less, and its gaze is held (EyeSquintGaze)
                double floor = EyeSquintGaze.Floor(SquintGazeErrDeg);
                double trL = pl && wL > 0 ? EyeSquintGaze.Trust(l.SquintRaw, floor) : 0.0, trR = pr && wR > 0 ? EyeSquintGaze.Trust(r.SquintRaw, floor) : 0.0;
                if (c.FuseEyes)
                {
                    double sL = wL * (trL + 0.001), sR = wR * (trR + 0.001), sT = sL + sR;
                    yaw = (sL * (pl ? l.Yaw : 0) + sR * (pr ? r.Yaw : 0)) / sT;
                    pitch = (sL * (pl ? l.Pitch : 0) + sR * (pr ? r.Pitch : 0)) / sT;
                    if (wL > 0.2 * tot && wR > 0.2 * tot)
                        vergence = fVerg.Filter(Clip(l.Yaw - r.Yaw, -1.0, 8.0), t);
                }
                else if (wL >= wR) { yaw = l.Yaw; pitch = l.Pitch; }
                else { yaw = r.Yaw; pitch = r.Pitch; }
                bool hold = false;
                if (gate) { lastGoodT = t; hold = JumpHold(Fused, yaw, pitch); }
                if (hold) { yaw = heldYaw[Fused]; pitch = heldPitch[Fused]; Counters.JumpHeld++; }
                else { heldYaw[Fused] = yaw; heldPitch[Fused] = pitch; hasHeld[Fused] = true; }
                fusedSquintGaze.Apply(Math.Max(trL, trR), c.SquintGazeHoldS, t, ref yaw, ref pitch);
            }
            else { yaw = heldYaw[Fused]; pitch = heldPitch[Fused]; } // both eyes closed: hold where they were looking
            double yawF = fYaw.Filter(yaw, t) + c.YawOffsetDeg;
            double pitchF = fPitch.Filter(pitch, t) + c.PitchOffsetDeg;

            var o = new EyeOutput { PresentL = pl, PresentR = pr, T = t, PupilL = float.NaN, PupilR = float.NaN, GazeValid = true };
            if (gate && !(t - lastGoodT <= c.HoldMs / 1000.0)) { o.GazeValid = false; Counters.HoldExpired++; }
            if (c.FuseEyes)
            {
                o.LeftYaw = (float)(yawF + vergence / 2); o.RightYaw = (float)(yawF - vergence / 2);
            }
            else o.LeftYaw = o.RightYaw = (float)yawF;
            o.LeftPitch = o.RightPitch = (float)pitchF;
            o.CombinedYaw = (float)yawF; o.CombinedPitch = (float)pitchF;
            o.Vergence = (float)vergence;
            o.WeightL = (float)wL; o.WeightR = (float)wR;
            o.ConfL = (float)(wL > 0 ? Certainty(l.LogVar, c.GateLogvarAbs) * Clip((oL - cb) / 0.3, 0, 1) : 0.0);
            o.ConfR = (float)(wR > 0 ? Certainty(r.LogVar, c.GateLogvarAbs) * Clip((oR - cb) / 0.3, 0, 1) : 0.0);

            // squint / wide / brows: each eye blended toward the confidence-weighted average
            double confL = wL + 0.05, confR = wR + 0.05, den = (pl ? confL : 0) + (pr ? confR : 0);
            double Avg(double vl, double vr) => den > 0 ? ((pl ? confL * vl : 0) + (pr ? confR * vr : 0)) / den : 0.0;
            double avgSq = Avg(l.Squint, r.Squint), avgWd = Avg(l.Wide, r.Wide), avgBu = Avg(l.BrowUp, r.BrowUp), avgBd = Avg(l.BrowDown, r.BrowDown);
            double link = c.ExpressionLink;
            if (pl && pr)
            {
                double side = Math.Min(1.0, Math.Abs(0.5 * (l.Yaw + r.Yaw)) / 25.0);
                link = link + (1.0 - link) * c.SideLinkBoost * side;
            }

            bool agreed = false;
            bool condL = false, condR = false, wasL = false, wasR = false;
            if (gate)
            {
                condL = lid[0].BlinkCondition(oL, t); condR = lid[1].BlinkCondition(oR, t);
                // both eyes agree only on their own readings: the linking itself pulls a one-eye dip into the other eye
                agreed = pl && pr && lid[0].BlinkCondition(ownL, t) && lid[1].BlinkCondition(ownR, t);
                wasL = lid[0].InBlink; wasR = lid[1].InBlink;
            }
            for (int e = 0; e < 2; e++)
            {
                bool present = e == 0 ? pl : pr;
                ref readonly EyePred p = ref (e == 0 ? ref l : ref r);
                double sqRaw = present ? p.Squint : 0, wdRaw = present ? p.Wide : 0;
                sqRaw += link * (avgSq - sqRaw);
                wdRaw += link * (avgWd - wdRaw);
                double sq = Clip(sqRaw * c.SquintGain, 0, 1), wd = Clip(wdRaw * c.WideGain, 0, 1);
                if (sq > wd) wd = 0.0; else sq = 0.0;
                double oe = e == 0 ? oL : oR;
                if (oe < 0.7) wd = 0.0;
                if (gate && (e == 0 ? pr : pl) && (e == 0 ? oR : oL) < WideOtherShut) wd = 0.0;
                float openE = (float)Clip(lid[e].Filter(oe, t, agreed), 0, 1);
                if (e == 0) o.OpenL = openE; else o.OpenR = openE;
                if (e == 1)
                {
                    // blinks are almost always both eyes: one eye snapped shut and the other dropping closes both
                    if (gate)
                    {
                        if (condL && !wasL && !lid[0].InBlink) Counters.LidDip++;
                        if (condR && !wasR && !lid[1].InBlink) Counters.LidDip++;
                    }
                    for (int a = 0; a < 2; a++)
                    {
                        LidFilter fa = lid[a], fb = lid[1 - a];
                        if (fa.InBlink && !fb.InBlink && fb.HistCount > 0)
                        {
                            double drop = fb.HistMax - fb.HistLast;
                            if (drop >= 0.12 || fb.HistLast < 0.7) { if (a == 0) o.OpenR = 0; else o.OpenL = 0; }
                        }
                    }
                }
                float squint = (float)Clip(fSquint[e].Filter(sq, t), 0, 1), wide = (float)Clip(fWide[e].Filter(wd, t), 0, 1);
                Brows(e, present ? p.BrowUp : 0.0, present ? p.BrowDown : 0.0, avgBu, avgBd, t, out float browUp, out float browDown);
                if (e == 0) { o.SquintL = squint; o.WideL = wide; o.BrowUpL = browUp; o.BrowDownL = browDown; }
                else { o.SquintR = squint; o.WideR = wide; o.BrowUpR = browUp; o.BrowDownR = browDown; }
            }
            return o;
        }

        /// <summary>
        /// Gate rule 3 for one slot (an eye, or the fused gaze): a gaze more than jump_deg from the last accepted one is held until the next
        /// frame(s) land within jump_confirm_deg of it (a saccade confirms itself, a glitch does not), never longer than
        /// jump_max_held_frames. (Measured from the last accepted input rather than the filtered value, so the filter catching up after a
        /// saccade is not taken for more jumps.)
        /// </summary>
        bool JumpHold(int k, double yaw, double pitch)
        {
            if (!hasHeld[k] || Hypot(yaw - heldYaw[k], pitch - heldPitch[k]) <= c.JumpDeg)
            {
                pending[k] = false; heldFrames[k] = 0;
                return false;
            }
            if (pending[k] && Hypot(yaw - pendYaw[k], pitch - pendPitch[k]) <= c.JumpConfirmDeg) confirms[k]++;
            else { pending[k] = true; confirms[k] = 0; }
            pendYaw[k] = yaw; pendPitch[k] = pitch;
            if (confirms[k] >= c.JumpConfirmFrames || ++heldFrames[k] > c.JumpMaxHeldFrames)
            {
                pending[k] = false; heldFrames[k] = 0;
                return false;
            }
            return true;
        }

        static double Hypot(double a, double b) => Math.Sqrt(a * a + b * b);
    }
}
