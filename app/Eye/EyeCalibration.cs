// Eye tracking engine, per-eye calibration (calibration.json).
// Ported from Dream Air Eye Tracking (eyetrack/live.py Calibration, LiveTracker.quick_calibrate's lid references),
// Copyright (C) 2026 Venti FBT LLC, used with the author's permission. See ATTRIBUTION.txt. The calibration sections' keys
// (half_ref, offset_deg, wink_dip, blink and squint/wide keys, sections) are the app's own.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;

namespace DreamAirEye.Eye
{
    /// <summary>
    /// Per-eye affine gaze correction <c>[yaw', pitch'] = A·[yaw, pitch, 1]</c> and the eyelid range, as the original's calibration.json:
    /// <c>{"left": {"A": [[a,b,c],[d,e,f]], "open_ref": 1.0, "closed_ref": 0.0}, "right": {...}}</c>, plus what the app's calibration
    /// sections measure (<see cref="EyeSections"/>): per eye <c>half_ref</c>, <c>offset_deg</c>, <c>wink_dip</c>,
    /// <c>blink_close_below</c>, <c>blink_drop</c>, <c>squint_max</c>, <c>wide_max</c>, <c>squint_open</c>, <c>squint_neutral</c>,
    /// <c>wide_neutral</c>; at the top <c>blink_pair_ms</c>, <c>blink_other_open</c>, <c>wink_other_open</c>, <c>sections</c>
    /// (when each was last done) and the user's own eyelid points <c>manual</c> (<see cref="ManualLids"/>).
    /// A key not measured is not written and changes nothing. Keys this class does not know are kept when the file is saved again,
    /// and live.py reads the file as before (it only looks at A, open_ref and closed_ref).
    /// </summary>
    public sealed class EyeCalibration
    {
        /// <summary>The closure (0 open .. 1 shut) of the winking eye at each <see cref="Eye.WinkDip"/> value.</summary>
        public static readonly double[] WinkDipAt = { 0.2, 0.4, 0.6, 0.8, 1.0 };
        /// <summary>A squint floors the eye's openness at this much at least (the blink latch's quick-drop rule needs under 0.6).</summary>
        public const double SquintFloorMin = 0.6;
        /// <summary>
        /// The squint floor needs the raw openness at least this far from closed to the measured squint openness. On the user's
        /// recordings (2026-12-12, 2026-12-14) a squint read 0.82–0.84 of the way at its 1st percentile (raw 0.52–0.55 for a squint
        /// openness of 0.64–0.65) and a tight close 0.00, so 0.7 keeps every squint and leaves a closing or tight-shut eye alone.
        /// </summary>
        public const double SquintFloorFrom = 0.7;
        /// <summary>The smallest gap between a manual closed and open point (and wide start and full).</summary>
        public const double ManualMinGap = 0.05;
        /// <summary>The smallest gap between wide start and wide full. Wide reads small live, so a close pair makes it a switch: with 0.06 between them a raw 0.08 sent full wide and a raw 0.015 with the brows up sent 0.25.</summary>
        public const double WideMinGap = 0.15;

        /// <summary>One eye's manual eyelid points, on the model's raw readings 0..1.</summary>
        public sealed class LidPoints
        {
            /// <summary>Raw openness shown fully closed and fully open; raw wide shown as no wide and fully wide.</summary>
            public double Closed, Open, WideStart, WideFull;
            public LidPoints Clone() => (LidPoints)MemberwiseClone();
            public double this[LidHandle h]
            {
                get => h == LidHandle.Closed ? Closed : h == LidHandle.Open ? Open : h == LidHandle.WideStart ? WideStart : WideFull;
                set { if (h == LidHandle.Closed) Closed = value; else if (h == LidHandle.Open) Open = value; else if (h == LidHandle.WideStart) WideStart = value; else WideFull = value; }
            }
            internal bool Valid =>
                Closed >= 0 && Open <= 1 && Open - Closed >= ManualMinGap - 1e-9 && WideStart >= 0 && WideFull <= 1 && WideFull - WideStart >= ManualMinGap - 1e-9;
        }

        public enum LidHandle { Closed, Open, WideStart, WideFull }

        /// <summary>
        /// The user's own eyelid points (the Eye page's eyelid response), <c>"manual": {"enabled": false, "link": false, "left": {"closed": ..,
        /// "open": .., "wide_start": .., "wide_full": ..}, "right": {...}}</c>. Off: the measured calibration (the model defaults). On: openness
        /// is a straight line from the closed point (0) to the open point (1) on the raw reading, clamped to 0..1; the in-between points
        /// (a quarter, half, three-quarters) are not used, as they were measured against the model's own closed and open readings and would
        /// bend the line wherever the user moved its ends. Wide is 0 at the wide start and 1 at the wide full point. The points are kept
        /// when it is switched off, so switching on again brings them back; sections and recalibration leave them alone.
        /// </summary>
        public sealed class ManualLids
        {
            public bool Enabled, Link;
            /// <summary>[0] left, [1] right; null until set (the model defaults are copied in when first switched on).</summary>
            public readonly LidPoints[] Eyes = new LidPoints[2];
            internal Dictionary<string, object> Extra = new Dictionary<string, object>();

            public ManualLids Clone()
            {
                var m = new ManualLids { Enabled = Enabled, Link = Link, Extra = new Dictionary<string, object>(Extra) };
                m.Eyes[0] = Eyes[0]?.Clone(); m.Eyes[1] = Eyes[1]?.Clone();
                return m;
            }

            internal bool Empty => !Enabled && !Link && Eyes[0] == null && Eyes[1] == null && Extra.Count == 0;
        }

        public sealed class Eye
        {
            /// <summary>Row-major 2×3: a00 a01 a02 a10 a11 a12.</summary>
            public double[] A = Identity();
            public double OpenRef = 1.0, ClosedRef = 0.0;
            /// <summary>Raw openness half-closed: the openness curve's middle point (0.5). NaN: a straight line from closed to open.</summary>
            public double HalfRef = double.NaN;
            /// <summary>Raw openness a quarter and three-quarters open (the Relaxed and blinking category): more points of the curve; NaN = not measured.</summary>
            public double QuarterRef = double.NaN, ThreeQuarterRef = double.NaN;
            /// <summary>Recentre: degrees added after <see cref="A"/>.</summary>
            public double OffsetYaw, OffsetPitch;
            /// <summary>
            /// How far this eye's raw openness drops below <see cref="OpenRef"/> while the other eye winks, at the winking eye's
            /// closure <see cref="WinkDipAt"/> (never falling with closure). Null: not measured, no wink guard for this eye.
            /// </summary>
            public double[] WinkDip;
            /// <summary>This eye's blink thresholds in calibrated openness (the lid filter's close_below and quick drop); NaN = the config's.</summary>
            public double BlinkCloseBelow = double.NaN, BlinkDrop = double.NaN;
            /// <summary>Raw squint and wide at their most, and the raw openness while squinting; NaN = not measured.</summary>
            public double SquintMax = double.NaN, WideMax = double.NaN, SquintOpen = double.NaN;
            /// <summary>Raw squint and wide with the eyes relaxed: they send 0 there.</summary>
            public double SquintNeutral, WideNeutral;
            internal Dictionary<string, object> Extra = new Dictionary<string, object>();

            public Eye Clone()
            {
                var e = (Eye)MemberwiseClone();
                e.A = (double[])A.Clone();
                e.WinkDip = (double[])WinkDip?.Clone();
                e.Extra = new Dictionary<string, object>(Extra);
                return e;
            }

            /// <summary>
            /// Raw openness to calibrated (1 = relaxed open, 0 = gently closed): live.py's straight line from closed_ref to open_ref, or
            /// through the measured in-between points (a quarter, half and three-quarters open), each used only when it reads more than
            /// 0.05 above the last point used and 0.05 under open, so the curve always rises. Past either end the nearest line goes on.
            /// </summary>
            public double Map(double o)
            {
                double lo = ClosedRef, hi = OpenRef;
                if (hi - lo < 0.2) return o;
                // the segment holding o: walk the usable points from closed upwards
                double r0 = lo, l0 = 0;
                for (int i = 0; i < 3; i++)
                {
                    double r = i == 0 ? QuarterRef : i == 1 ? HalfRef : ThreeQuarterRef, l = 0.25 * (i + 1);
                    if (double.IsNaN(r) || r <= r0 + 0.05 || r >= hi - 0.05) continue;
                    if (o <= r) return l0 + (l - l0) * (o - r0) / (r - r0);
                    r0 = r; l0 = l;
                }
                return l0 + (1 - l0) * (o - r0) / (hi - r0);
            }

            /// <summary>The wink dip at the winking eye's closure <paramref name="c"/> (0..1), between the measured points; NaN when not measured.</summary>
            public double DipAt(double c)
            {
                if (WinkDip == null || WinkDip.Length != WinkDipAt.Length) return double.NaN;
                if (c <= 0) return 0;
                if (c <= WinkDipAt[0]) return WinkDip[0] * c / WinkDipAt[0];
                for (int i = 1; i < WinkDipAt.Length; i++)
                    if (c <= WinkDipAt[i]) return WinkDip[i - 1] + (WinkDip[i] - WinkDip[i - 1]) * (c - WinkDipAt[i - 1]) / (WinkDipAt[i] - WinkDipAt[i - 1]);
                return WinkDip[WinkDip.Length - 1];
            }

            /// <summary>Raw squint or wide to what is sent: 0 at the neutral, 1 at the measured most (1 when not measured), never under 0.</summary>
            public static double Scale(double v, double neutral, double max)
            {
                double top = double.IsNaN(max) ? 1.0 : max;
                double span = top - neutral;
                if (span < 0.05) return Math.Max(0, v - neutral);
                return Math.Max(0, (v - neutral) / span);
            }
        }

        /// <summary>[0] = left, [1] = right.</summary>
        public readonly Eye[] Eyes = { new Eye(), new Eye() };
        /// <summary>The user's blink pairing window (both eyes' blink latches this close count as one blink); NaN = the config's blink_pair_ms.</summary>
        public double BlinkPairMs = double.NaN;
        /// <summary>
        /// How open the other eye still reads when the first eye's blink latches: in the user's blinks (90th percentile) and in the
        /// user's winks (the lowest). NaN = not measured. <see cref="WinkOpenAbove"/> is set between them.
        /// </summary>
        public double BlinkOtherOpen = double.NaN, WinkOtherOpen = double.NaN;
        /// <summary>
        /// Where the gaze sits on average while aligned (degrees, both eyes as one): learned by <see cref="EyeAutoAlign"/> after a
        /// Recentre or quick calibration, which brings the gaze back to it after the headset is put back on. NaN = not learned yet.
        /// </summary>
        public double CentreYaw = double.NaN, CentrePitch = double.NaN;

        /// <summary>
        /// The wink guard (<see cref="EyePost"/>) starts only for an eye reading at least this open when the other eye's blink
        /// condition is met: above how open the trailing eye of the user's blinks reads, below how open the open eye of the user's
        /// winks reads. When the two overlap, blinks win (the guard needs the higher value). Unmeasured: <see cref="EyePost.WinkOpenAboveDefault"/>.
        /// </summary>
        public double WinkOpenAbove
        {
            get
            {
                double b = BlinkOtherOpen, w = WinkOtherOpen, def = EyePost.WinkOpenAboveDefault;
                double lo = double.IsNaN(b) ? double.NaN : b + 0.05, hi = double.IsNaN(w) ? double.NaN : w - 0.03;
                double v = double.IsNaN(lo) && double.IsNaN(hi) ? def
                    : double.IsNaN(hi) ? Math.Max(def, lo)
                    : double.IsNaN(lo) ? Math.Min(def, hi)
                    : lo <= hi ? (lo + hi) / 2 : lo;
                return Clamp(v, 0.5, 0.9);
            }
        }

        /// <summary>Section id → when it was last done (local time, ISO 8601).</summary>
        public readonly Dictionary<string, string> Sections = new Dictionary<string, string>();
        /// <summary>
        /// The user's own eyelid points (off by default). Replaced as a whole while an engine uses this calibration
        /// (<see cref="EyeEngine.SetManualLids"/>), never changed in place there; <see cref="Apply"/> reads it once per eye.
        /// </summary>
        public ManualLids Manual { get => manual; set => manual = value ?? new ManualLids(); }
        volatile ManualLids manual = new ManualLids();
        Dictionary<string, object> extra = new Dictionary<string, object>();

        public static double[] Identity() => new double[] { 1, 0, 0, 0, 1, 0 };

        /// <summary>Eye <paramref name="e"/>'s points from the measured calibration (the model defaults): closed and open reference, wide neutral and most (1 unmeasured).</summary>
        public LidPoints ModelPoints(int e)
        {
            var d = Eyes[e];
            double closed = Clamp(d.ClosedRef, 0, 1 - ManualMinGap), start = Clamp(d.WideNeutral, 0, 1 - WideMinGap);
            return new LidPoints
            {
                Closed = closed, Open = Clamp(d.OpenRef, closed + ManualMinGap, 1),
                WideStart = start, WideFull = Clamp(double.IsNaN(d.WideMax) ? 1.0 : d.WideMax, start + WideMinGap, 1),
            };
        }

        /// <summary>The manual points of eye <paramref name="e"/> as shown on the handles: the user's, or the model defaults while none are set.</summary>
        public LidPoints ManualPoints(int e) => (Manual.Eyes[e] ?? ModelPoints(e)).Clone();

        /// <summary>Manual points on or off. On for the first time: the model defaults are copied in; on again: the user's points come back.</summary>
        public void SetManual(bool on)
        {
            Manual.Enabled = on;
            if (on) for (int e = 0; e < 2; e++) if (Manual.Eyes[e] == null) Manual.Eyes[e] = ModelPoints(e);
        }

        /// <summary>Copies the model defaults into both eyes' manual points (whether or not they are in use).</summary>
        public void ResetManual()
        {
            for (int e = 0; e < 2; e++) Manual.Eyes[e] = ModelPoints(e);
        }

        /// <summary>
        /// Moves one handle of eye <paramref name="e"/> to <paramref name="value"/> (raw 0..1), kept inside 0..1 and at least
        /// <see cref="ManualMinGap"/> from its partner (closed under open, wide start under wide full). With <see cref="ManualLids.Link"/>
        /// the other eye's same handle moves by the same amount (within its own limits). Points not set yet start from the model defaults.
        /// </summary>
        public void MoveManual(int e, LidHandle h, double value)
        {
            for (int k = 0; k < 2; k++) if (Manual.Eyes[k] == null) Manual.Eyes[k] = ModelPoints(k);
            var p = Manual.Eyes[e];
            double before = p[h];
            Place(p, h, value);
            if (Manual.Link) { var q = Manual.Eyes[1 - e]; Place(q, h, q[h] + (p[h] - before)); }
        }

        static void Place(LidPoints p, LidHandle h, double v)
        {
            switch (h)
            {
                case LidHandle.Closed: p.Closed = Clamp(v, 0, p.Open - ManualMinGap); break;
                case LidHandle.Open: p.Open = Clamp(v, p.Closed + ManualMinGap, 1); break;
                case LidHandle.WideStart: p.WideStart = Clamp(v, 0, p.WideFull - WideMinGap); break;
                default: p.WideFull = Clamp(v, p.WideStart + WideMinGap, 1); break;
            }
        }

        /// <summary>The manual points in use for eye <paramref name="e"/>; null while manual points are off (or unset).</summary>
        LidPoints InUse(int e) { var m = manual; return m.Enabled ? m.Eyes[e] : null; }

        public EyeCalibration Clone()
        {
            var c = new EyeCalibration { BlinkPairMs = BlinkPairMs, BlinkOtherOpen = BlinkOtherOpen, WinkOtherOpen = WinkOtherOpen, CentreYaw = CentreYaw, CentrePitch = CentrePitch, Manual = Manual.Clone(), extra = new Dictionary<string, object>(extra) };
            c.Eyes[0] = Eyes[0].Clone(); c.Eyes[1] = Eyes[1].Clone();
            foreach (var kv in Sections) c.Sections[kv.Key] = kv.Value;
            return c;
        }

        /// <summary>The sections of calibration files from before the recording categories: what they became (squint and wide were one section).</summary>
        static readonly Dictionary<string, string[]> OldSectionIds = new Dictionary<string, string[]>
        {
            [EyeSections.Relaxed] = new[] { "lids", "lid_levels", "blink" }, [EyeSections.Squint] = new[] { "squint_wide" }, [EyeSections.Wide] = new[] { "squint_wide" },
        };

        /// <summary>When section <paramref name="id"/> was last done (or the section it came from, in older files); null when never.</summary>
        public DateTime? Done(string id)
        {
            DateTime? best = null;
            foreach (var key in OldSectionIds.TryGetValue(id, out var old) ? old.Concat(new[] { id }) : new[] { id })
                if (Sections.TryGetValue(key, out var s) && DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) && (best == null || d > best)) best = d;
            return best;
        }

        public void MarkDone(string id, DateTime when) => Sections[id] = when.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);

        /// <summary>
        /// A quick calibration's fit taken in: each eye's affine (the recentre offset goes back to 0: the fit already centres), and its
        /// eyelid references unless the Relaxed and blinking category measured them (its five points are the better ones).
        /// </summary>
        public void TakeQuick(EyeCalibration fit)
        {
            bool lids = Done(EyeSections.Relaxed) != null;
            for (int e = 0; e < 2; e++)
            {
                var d = Eyes[e]; var f = fit.Eyes[e];
                d.A = (double[])f.A.Clone();
                d.OffsetYaw = d.OffsetPitch = 0;
                if (!lids) { d.OpenRef = f.OpenRef; d.ClosedRef = f.ClosedRef; d.HalfRef = double.NaN; }
            }
        }

        public void Gaze(int eye, double yaw, double pitch, out double outYaw, out double outPitch)
        {
            var d = Eyes[eye];
            var A = d.A;
            outYaw = A[0] * yaw + A[1] * pitch + A[2] + d.OffsetYaw;
            outPitch = A[3] * yaw + A[4] * pitch + A[5] + d.OffsetPitch;
        }

        /// <summary>Raw openness to calibrated: the measured curve (<see cref="Eye.Map"/>), or with manual points on, the straight line between them clamped to 0..1.</summary>
        public double Openness(int eye, double o) => Openness(Eyes[eye], InUse(eye), o);

        static double Openness(Eye d, LidPoints m, double o) => m == null ? d.Map(o) : Clamp((o - m.Closed) / (m.Open - m.Closed), 0, 1);

        /// <summary>Raw wide to what is sent: from the wide neutral to the measured most, or with manual points on, 0 at the wide start to 1 at the wide full point.</summary>
        public double Wideness(int eye, double w) => Wideness(Eyes[eye], InUse(eye), w);

        static double Wideness(Eye d, LidPoints m, double w) =>
            m == null ? Eye.Scale(w, d.WideNeutral, d.WideMax) : Clamp((w - m.WideStart) / (m.WideFull - m.WideStart), 0, 1);

        /// <summary>
        /// The calibrated prediction of one eye (live.py: gaze through A, openness rescaled; the rest unchanged), with the app's sections:
        /// the openness curve (or the user's manual points), squint and wide from their neutral to their most, and a squint that no
        /// longer reads as closed: while the squint is strong and the eye reads near the measured squint openness
        /// (<see cref="SquintFloorFrom"/> of the way from shut), the openness is at least the measured squint openness (and
        /// <see cref="SquintFloorMin"/>), so the blink latch does not shut the avatar's eye; <see cref="EyePred.Floored"/> then says so and
        /// <see cref="EyePred.OpenLid"/> keeps the reading's own openness (an eye latched shut goes by it). A tight close reads shut on the
        /// model's openness, and stays shut. <see cref="EyePred.Cal"/> is this calibration, for the post-processing.
        /// </summary>
        public EyePred Apply(int eye, in EyeRaw r)
        {
            if (!r.Present) return default;
            var d = Eyes[eye];
            Gaze(eye, r.YawDeg, r.PitchDeg, out double y, out double p);
            var m = InUse(eye); // once: the engine may be handed new manual points meanwhile
            double open = Openness(d, m, r.Open), own = open;
            double sq = Eye.Scale(r.Squint, d.SquintNeutral, d.SquintMax), wd = Wideness(d, m, r.Wide);
            double closed = m?.Closed ?? d.ClosedRef;
            if (!double.IsNaN(d.SquintOpen) && sq > 0.25 && r.Open >= closed + SquintFloorFrom * (d.SquintOpen - closed))
            {
                double floor = Math.Min(1.0, Math.Max(SquintFloorMin, Openness(d, m, d.SquintOpen))) * Math.Min(1.0, (sq - 0.25) / 0.25);
                if (open < floor) open = floor;
            }
            return new EyePred
            {
                Present = true, Yaw = y, Pitch = p, LogVar = r.LogVar, Open = open, Floored = open > own, OpenLid = own,
                Squint = sq, SquintRaw = r.Squint, Wide = wd, BrowUp = r.BrowUp, BrowDown = r.BrowDown, Cal = this,
            };
        }

        /// <summary>
        /// The lowest calibrated openness at which eye <paramref name="e"/> still counts as open while the other eye is closed by
        /// <paramref name="otherClosure"/> (its measured wink dip under its open reference, through its openness curve); NaN when not measured.
        /// </summary>
        public double WinkFloor(int e, double otherClosure)
        {
            var d = Eyes[e];
            double dip = d.DipAt(otherClosure);
            return double.IsNaN(dip) ? double.NaN : Openness(e, d.OpenRef - dip);
        }

        /// <summary>
        /// live.py Calibration.fit: (yaw, pitch) pairs, model vs truth, to a 2×3 affine. 0 points = identity, 1–2 = offset only,
        /// 3 or more = least squares, then the diagonal clamped to 0.6..1.6 and the cross terms to ±0.3.
        /// </summary>
        public static double[] Fit(IList<(double yaw, double pitch)> pred, IList<(double yaw, double pitch)> truth)
        {
            int n = pred.Count;
            if (n == 0) return Identity();
            if (n < 3)
            {
                double oy = 0, op = 0;
                for (int i = 0; i < n; i++) { oy += truth[i].yaw - pred[i].yaw; op += truth[i].pitch - pred[i].pitch; }
                return new double[] { 1, 0, oy / n, 0, 1, op / n };
            }
            // Normal equations (XᵀX) w = Xᵀt with X = [yaw, pitch, 1]; the same solution as numpy's lstsq for points not all on one line.
            var m = new double[3, 3];
            var rhs = new double[3, 2];
            for (int i = 0; i < n; i++)
            {
                double[] x = { pred[i].yaw, pred[i].pitch, 1 };
                for (int r = 0; r < 3; r++)
                {
                    for (int c = 0; c < 3; c++) m[r, c] += x[r] * x[c];
                    rhs[r, 0] += x[r] * truth[i].yaw;
                    rhs[r, 1] += x[r] * truth[i].pitch;
                }
            }
            var w = Solve3(m, rhs);
            if (w == null) // all points on one line: lstsq's minimum-norm answer is not reproduced; keep the offset
            {
                double oy = 0, op = 0;
                for (int i = 0; i < n; i++) { oy += truth[i].yaw - pred[i].yaw; op += truth[i].pitch - pred[i].pitch; }
                return new double[] { 1, 0, oy / n, 0, 1, op / n };
            }
            var A = new double[] { w[0, 0], w[1, 0], w[2, 0], w[0, 1], w[1, 1], w[2, 1] };
            A[0] = Clamp(A[0], 0.6, 1.6); A[4] = Clamp(A[4], 0.6, 1.6);
            A[1] = Clamp(A[1], -0.3, 0.3); A[3] = Clamp(A[3], -0.3, 0.3);
            return A;
        }

        static double Clamp(double v, double lo, double hi) => Math.Min(hi, Math.Max(lo, v));

        /// <summary>Gaussian elimination with partial pivoting; null when singular.</summary>
        static double[,] Solve3(double[,] m, double[,] b)
        {
            m = (double[,])m.Clone(); b = (double[,])b.Clone();
            double scale = 0;
            foreach (var v in m) scale = Math.Max(scale, Math.Abs(v));
            for (int c = 0; c < 3; c++)
            {
                int p = c;
                for (int r = c + 1; r < 3; r++) if (Math.Abs(m[r, c]) > Math.Abs(m[p, c])) p = r;
                if (Math.Abs(m[p, c]) <= 1e-12 * Math.Max(scale, 1)) return null;
                if (p != c)
                {
                    for (int k = 0; k < 3; k++) { var t = m[c, k]; m[c, k] = m[p, k]; m[p, k] = t; }
                    for (int k = 0; k < 2; k++) { var t = b[c, k]; b[c, k] = b[p, k]; b[p, k] = t; }
                }
                for (int r = 0; r < 3; r++)
                {
                    if (r == c) continue;
                    double f = m[r, c] / m[c, c];
                    for (int k = c; k < 3; k++) m[r, k] -= f * m[c, k];
                    for (int k = 0; k < 2; k++) b[r, k] -= f * b[c, k];
                }
            }
            var x = new double[3, 2];
            for (int r = 0; r < 3; r++) for (int k = 0; k < 2; k++) x[r, k] = b[r, k] / m[r, r];
            return x;
        }

        /// <summary>
        /// quick_calibrate's eyelid references from raw openness while looking at the dots and while the eyes were closed:
        /// medians; a closed reading above 0.35 counts as 0, and a span under 0.3 resets to (1, 0).
        /// </summary>
        public static (double openRef, double closedRef) LidRefs(IList<double> open, IList<double> closed)
        {
            double o = open.Count > 0 ? Median(open) : 1.0;
            double c = closed.Count > 0 ? Median(closed) : 0.0;
            if (c > 0.35) c = 0.0;
            if (o - c < 0.3) { o = 1.0; c = 0.0; }
            return (o, c);
        }

        /// <summary>numpy.median: the middle value, or the mean of the two middle ones.</summary>
        public static double Median(IList<double> v)
        {
            var s = v.ToArray();
            Array.Sort(s);
            int n = s.Length;
            return n % 2 == 1 ? s[n / 2] : (s[n / 2 - 1] + s[n / 2]) / 2;
        }

        /// <summary>Identity when the file is missing or unreadable (as live.py). An eye missing from the file keeps the identity.</summary>
        public static EyeCalibration Load(string path)
        {
            var c = new EyeCalibration();
            try
            {
                if (!File.Exists(path)) return c;
                if (new JavaScriptSerializer().DeserializeObject(File.ReadAllText(path, Encoding.UTF8)) is Dictionary<string, object> root) c.Read(root);
            }
            catch (IOException) { } catch (UnauthorizedAccessException) { } catch (ArgumentException) { } catch (InvalidOperationException) { }
            return c;
        }

        static readonly string[] EyeKeys = { "A", "open_ref", "closed_ref", "half_ref", "quarter_ref", "three_quarter_ref", "offset_deg", "wink_dip", "blink_close_below", "blink_drop", "squint_max", "wide_max", "squint_open", "squint_neutral", "wide_neutral" };
        static readonly string[] TopKeys = { "left", "right", "blink_pair_ms", "blink_other_open", "wink_other_open", "gaze_centre", "sections", "manual" };
        static readonly string[] ManualKeys = { "enabled", "link", "left", "right" };

        public void Read(IDictionary<string, object> root)
        {
            string[] names = { "left", "right" };
            double Num(IDictionary<string, object> d, string k, double fallback) => d.TryGetValue(k, out var v) && v != null ? EyeConfig.Number(v) : fallback;
            double[] Arr(object v, int n) => v is object[] a && a.Length == n ? a.Select(EyeConfig.Number).ToArray() : null;
            for (int e = 0; e < 2; e++)
            {
                if (!root.TryGetValue(names[e], out var o) || !(o is IDictionary<string, object> d)) continue;
                var eye = new Eye();
                try
                {
                    if (d.TryGetValue("A", out var a) && a is object[] rows && rows.Length == 2 && rows.All(r => r is object[] rr && rr.Length == 3))
                        for (int r = 0; r < 2; r++) for (int k = 0; k < 3; k++) eye.A[r * 3 + k] = EyeConfig.Number(((object[])rows[r])[k]);
                    eye.OpenRef = Num(d, "open_ref", 1.0);
                    eye.ClosedRef = Num(d, "closed_ref", 0.0);
                    eye.HalfRef = Num(d, "half_ref", double.NaN);
                    eye.QuarterRef = Num(d, "quarter_ref", double.NaN);
                    eye.ThreeQuarterRef = Num(d, "three_quarter_ref", double.NaN);
                    if (d.TryGetValue("offset_deg", out var off) && Arr(off, 2) is double[] oa) { eye.OffsetYaw = oa[0]; eye.OffsetPitch = oa[1]; }
                    if (d.TryGetValue("wink_dip", out var wd)) eye.WinkDip = Arr(wd, WinkDipAt.Length);
                    eye.BlinkCloseBelow = Num(d, "blink_close_below", double.NaN);
                    eye.BlinkDrop = Num(d, "blink_drop", double.NaN);
                    eye.SquintMax = Num(d, "squint_max", double.NaN);
                    eye.WideMax = Num(d, "wide_max", double.NaN);
                    eye.SquintOpen = Num(d, "squint_open", double.NaN);
                    eye.SquintNeutral = Num(d, "squint_neutral", 0.0);
                    eye.WideNeutral = Num(d, "wide_neutral", 0.0);
                }
                catch (FormatException) { continue; } catch (InvalidCastException) { continue; }
                foreach (var kv in d) if (!EyeKeys.Contains(kv.Key)) eye.Extra[kv.Key] = kv.Value;
                Eyes[e] = eye;
            }
            try
            {
                BlinkPairMs = Num(root, "blink_pair_ms", double.NaN);
                BlinkOtherOpen = Num(root, "blink_other_open", double.NaN);
                WinkOtherOpen = Num(root, "wink_other_open", double.NaN);
            }
            catch (FormatException) { } catch (InvalidCastException) { }
            try { if (root.TryGetValue("gaze_centre", out var gc) && Arr(gc, 2) is double[] ga) { CentreYaw = ga[0]; CentrePitch = ga[1]; } }
            catch (FormatException) { } catch (InvalidCastException) { }
            if (root.TryGetValue("sections", out var s) && s is IDictionary<string, object> sd)
                foreach (var kv in sd) if (kv.Value is string v) Sections[kv.Key] = v;
            if (root.TryGetValue("manual", out var mo) && mo is IDictionary<string, object> md) Manual = ReadManual(md);
            foreach (var kv in root) if (!TopKeys.Contains(kv.Key)) extra[kv.Key] = kv.Value;
        }

        static ManualLids ReadManual(IDictionary<string, object> md)
        {
            var m = new ManualLids { Enabled = md.TryGetValue("enabled", out var en) && en is bool b && b, Link = md.TryGetValue("link", out var lk) && lk is bool k && k };
            string[] names = { "left", "right" };
            for (int e = 0; e < 2; e++)
            {
                if (!md.TryGetValue(names[e], out var o) || !(o is IDictionary<string, object> d)) continue;
                try
                {
                    double N(string key) => d.TryGetValue(key, out var v) && v != null ? EyeConfig.Number(v) : double.NaN;
                    var p = new LidPoints { Closed = N("closed"), Open = N("open"), WideStart = N("wide_start"), WideFull = N("wide_full") };
                    if (p.Valid)
                    {
                        // points saved before the wide gap existed: widen a close pair (the handles then show what is in use)
                        if (p.WideFull - p.WideStart < WideMinGap - 1e-9)
                        {
                            p.WideFull = Math.Min(1, p.WideStart + WideMinGap);
                            if (p.WideFull - p.WideStart < WideMinGap) p.WideStart = p.WideFull - WideMinGap;
                        }
                        m.Eyes[e] = p;
                    } // a hand-edited point out of order or missing: as never set
                }
                catch (FormatException) { } catch (InvalidCastException) { }
            }
            foreach (var kv in md) if (!ManualKeys.Contains(kv.Key)) m.Extra[kv.Key] = kv.Value;
            return m;
        }

        public void Save(string path)
        {
            var js = new JavaScriptSerializer();
            string F(double v) => v.ToString("G17", CultureInfo.InvariantCulture); // "R" is not always round-trip on .NET Framework
            string Q(string s) => js.Serialize(s);
            string E(Eye e)
            {
                var lines = new List<string>
                {
                    "\"A\": [\n      [" + F(e.A[0]) + ", " + F(e.A[1]) + ", " + F(e.A[2]) + "],\n      [" + F(e.A[3]) + ", " + F(e.A[4]) + ", " + F(e.A[5]) + "]\n    ]",
                    "\"open_ref\": " + F(e.OpenRef), "\"closed_ref\": " + F(e.ClosedRef),
                };
                void Opt(string k, double v) { if (!double.IsNaN(v)) lines.Add(Q(k) + ": " + F(v)); }
                Opt("half_ref", e.HalfRef); Opt("quarter_ref", e.QuarterRef); Opt("three_quarter_ref", e.ThreeQuarterRef);
                if (e.OffsetYaw != 0 || e.OffsetPitch != 0) lines.Add("\"offset_deg\": [" + F(e.OffsetYaw) + ", " + F(e.OffsetPitch) + "]");
                if (e.WinkDip != null) lines.Add("\"wink_dip\": [" + string.Join(", ", e.WinkDip.Select(F)) + "]");
                Opt("blink_close_below", e.BlinkCloseBelow); Opt("blink_drop", e.BlinkDrop);
                Opt("squint_max", e.SquintMax); Opt("wide_max", e.WideMax); Opt("squint_open", e.SquintOpen);
                if (e.SquintNeutral != 0) Opt("squint_neutral", e.SquintNeutral);
                if (e.WideNeutral != 0) Opt("wide_neutral", e.WideNeutral);
                foreach (var kv in e.Extra) lines.Add(Q(kv.Key) + ": " + js.Serialize(kv.Value));
                return "{\n    " + string.Join(",\n    ", lines) + "\n  }";
            }
            var top = new List<string> { "\"left\": " + E(Eyes[0]), "\"right\": " + E(Eyes[1]) };
            if (!double.IsNaN(BlinkPairMs)) top.Add("\"blink_pair_ms\": " + F(BlinkPairMs));
            if (!double.IsNaN(BlinkOtherOpen)) top.Add("\"blink_other_open\": " + F(BlinkOtherOpen));
            if (!double.IsNaN(WinkOtherOpen)) top.Add("\"wink_other_open\": " + F(WinkOtherOpen));
            if (!double.IsNaN(CentreYaw) && !double.IsNaN(CentrePitch)) top.Add("\"gaze_centre\": [" + F(CentreYaw) + ", " + F(CentrePitch) + "]");
            if (Sections.Count > 0) top.Add("\"sections\": {\n    " + string.Join(",\n    ", Sections.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => Q(kv.Key) + ": " + Q(kv.Value))) + "\n  }");
            if (!Manual.Empty)
            {
                var m = new List<string> { "\"enabled\": " + (Manual.Enabled ? "true" : "false"), "\"link\": " + (Manual.Link ? "true" : "false") };
                string[] names = { "left", "right" };
                for (int e = 0; e < 2; e++)
                {
                    var p = Manual.Eyes[e];
                    if (p != null) m.Add(Q(names[e]) + ": {\"closed\": " + F(p.Closed) + ", \"open\": " + F(p.Open) + ", \"wide_start\": " + F(p.WideStart) + ", \"wide_full\": " + F(p.WideFull) + "}");
                }
                foreach (var kv in Manual.Extra) m.Add(Q(kv.Key) + ": " + js.Serialize(kv.Value));
                top.Add("\"manual\": {\n    " + string.Join(",\n    ", m) + "\n  }");
            }
            foreach (var kv in extra) top.Add(Q(kv.Key) + ": " + js.Serialize(kv.Value));
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path)));
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, "{\n  " + string.Join(",\n  ", top) + "\n}", new UTF8Encoding(false));
            if (File.Exists(path)) File.Replace(tmp, path, null); else File.Move(tmp, path);
        }
    }
}
