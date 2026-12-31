// Eye tracking: The app's calibration sections, short focused steps in the headset that each measure one thing from the model's raw
// output and save it to the headset type's calibration.json (eyes open and closed, winks, blinks, squint and wide), and the two
// one-shot measures (recentre the gaze, set the wide and squint neutral). The steps and their labels are the recording's
// (EyeProtocol, from Dream Air Eye Tracking's protocol.py), so their frames can also be kept as a small training session.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;

namespace DreamAirEye.Eye
{
    /// <summary>One engine frame's raw model output during a section, with the step it fell in.</summary>
    public struct EyeSectionSample
    {
        public double T;
        public int Step;
        public string Phase;
        public bool Settle;
        public EyeRaw L, R;
        public EyeRaw Eye(int e) => e == 0 ? L : R;
        /// <summary>The recording category of the step (<see cref="EyeCategories.Of"/>).</summary>
        public string Category;
        /// <summary>What the engine sent for this frame (after calibration, the gate and the squint hold); only when it was given (<see cref="EyeSection.Feed(EyeRaw[], double, EyeOutput?)"/>).</summary>
        public EyeOutput Out;
        public bool HasOut;
        /// <summary>The dot's place on the prompt panel at this moment and how far away it is, for the gaze error of a check; null without a dot.</summary>
        public (double Yaw, double Pitch)? Target;
        public double DistM;
    }

    /// <summary>
    /// The things to do in the headset: a recording category on its own (<see cref="EyeCategories"/>: its prompts are kept
    /// for training, and where it measures something, calibration.json too), and the one-shot measures (the quick calibration, recentring
    /// the gaze, setting the wide neutral).
    /// </summary>
    public static class EyeSections
    {
        public const string Gaze = "gaze", Recentre = "recentre", Neutral = "neutral";
        public const string GazeMap = EyeCategories.GazeMap, Close = EyeCategories.Close, Relaxed = EyeCategories.Relaxed, Winks = EyeCategories.Winks, Squint = EyeCategories.Squint, Wide = EyeCategories.Wide;
        /// <summary>The categories in recording order; each can be recorded on its own.</summary>
        public static readonly string[] Ids = EyeCategories.Ids;

        public static string Name(string id)
        {
            switch (id)
            {
                case Gaze: return "Looking around";
                case Recentre: return "Recentre gaze";
                case Neutral: return "Set wide neutral";
                default: return EyeCategories.Is(id) ? EyeCategories.Name(id) : id;
            }
        }

        public static string What(string id)
        {
            switch (id)
            {
                case Gaze: return "Five dots and a close: the quick calibration. About 15 s.";
                case Recentre: return "Look at one dot for a moment; straight ahead is reset. No pause.";
                case Neutral: return "Relax your eyes for a moment; that reads as no wide and no squint.";
                default: return EyeCategories.Is(id) ? EyeCategories.What(id) : "";
            }
        }

        /// <summary>What recording the category also does besides keeping its frames for training; "" for none.</summary>
        public static string Measures(string id)
        {
            switch (id)
            {
                case Relaxed: return "Sets how open each eye reads and how your blinks are timed.";
                case Winks: return "Sets how a wink is told from a blink.";
                case Squint: return "Sets how far each eye squints.";
                case Wide: return "Sets how far each eye widens.";
                default: return "";
            }
        }

        const double NaN = double.NaN;

        /// <summary>A category recorded on its own: a pause to start, its prompts, a short "done".</summary>
        public static List<EyeStep> Steps(string id, EyeRecorderSettings rc)
        {
            if (!EyeCategories.Is(id)) throw new ArgumentException("No category " + id);
            var steps = new List<EyeStep>();
            string listen = id == EyeCategories.Brows ? EyeProtocol.BrowPauseText
                : id == EyeCategories.Relaxed || id == EyeCategories.Winks || id == EyeCategories.Smile || id == EyeCategories.Squint || id == EyeCategories.Wide ? "When your eyes are closed, listen for the beeps." : "";
            steps.Add(EyeProtocol.Pause("intro", Name(id) + ".\n" + What(id) + (listen.Length > 0 ? "\n" + listen : ""), "Quick training: " + Name(id).ToLowerInvariant() + ". " + What(id)));
            steps.AddRange(EyeCategories.Steps(id, rc, new Random()));
            if (steps.Count == 1) throw new InvalidOperationException(Name(id) + " has nothing to record with the current settings.");
            steps.Add(EyeProtocol.Message("done", 2, "Done.", "Done."));
            return steps;
        }

        // ------------------------------------------------------------ measuring

        static double Clip(double v, double lo, double hi) => v < lo ? lo : v > hi ? hi : v;
        static string F2(double v) => v.ToString("0.00", CultureInfo.InvariantCulture);
        static readonly string[] EyeName = { "left", "right" };

        /// <summary>numpy.percentile (linear) of the values; NaN when there are none.</summary>
        public static double Percentile(IEnumerable<double> values, double q)
        {
            var a = values.ToArray();
            if (a.Length == 0) return NaN;
            Array.Sort(a);
            return AutoLids.Percentile(a, a.Length, q);
        }

        /// <summary>
        /// Measures what category <paramref name="id"/> measures from its samples into <paramref name="cal"/> (changed only when it succeeds).
        /// A category that measures nothing (the dots, the headset pushes, smiles, eyebrows) is only kept for training: false, and why.
        /// </summary>
        public static bool Measure(string id, IList<EyeSectionSample> samples, EyeCalibration cal, out string summary)
        {
            switch (id)
            {
                case Relaxed: return MeasureRelaxed(samples, cal, out summary);
                case Winks: return MeasureWinks(samples, cal, out summary);
                case Squint: return MeasureSquint(samples, cal, out summary);
                case Wide: return MeasureWide(samples, cal, out summary);
                default:
                    summary = EyeCategories.Is(id) ? Name(id) + " is kept for training; nothing is calibrated from it." : "No category " + id + ".";
                    return false;
            }
        }

        /// <summary>
        /// Relaxed and blinking: the eyelid curve first (<see cref="MeasureLidLevels"/>), then the blinks through it
        /// (<see cref="MeasureBlinks"/>). Either may fail on its own; what succeeded is kept.
        /// </summary>
        public static bool MeasureRelaxed(IList<EyeSectionSample> s, EyeCalibration cal, out string summary)
        {
            bool lids = MeasureLidLevels(s, cal, out string a);
            bool blinks = MeasureBlinks(s, cal, out string b);
            summary = a + " " + b;
            return lids || blinks;
        }

        static List<double> Held(IList<EyeSectionSample> s, string phase, int e, Func<EyeRaw, double> f) =>
            s.Where(x => x.Phase == phase && !x.Settle && x.Eye(e).Present).Select(x => f(x.Eye(e))).ToList();

        /// <summary>Frames an eye needs in each hold (about a second at 60 Hz).</summary>
        public const int MinHeld = 40;

        /// <summary>
        /// In-between eyelids: per eye the median raw openness relaxed open, three-quarters, half and a quarter open, and gently closed.
        /// Open and closed have to be 0.3 apart (as <see cref="MeasureLids"/>); each in-between level is used only where it reads in
        /// order, as <see cref="EyeCalibration.Eye.Map"/> uses it (more than 0.05 above the level under it and 0.05 under open).
        /// Sets open, closed and the three in-between points of each eye's curve.
        /// </summary>
        public static bool MeasureLidLevels(IList<EyeSectionSample> s, EyeCalibration cal, out string summary)
        {
            var res = new (double o, double c, double q, double h, double t)[2];
            var parts = new List<string>();
            var skipped = new List<string>();
            for (int e = 0; e < 2; e++)
            {
                var o = Held(s, "open_relaxed", e, r => r.Open); var c = Held(s, "closed", e, r => r.Open);
                if (o.Count < MinHeld || c.Count < MinHeld)
                {
                    summary = "Not enough of the " + EyeName[e] + " eye was seen with the eyes " + (o.Count < MinHeld ? "open" : "closed") + ", so nothing changed. Are both eye images arriving?";
                    return false;
                }
                double mo = EyeCalibration.Median(o), mc = EyeCalibration.Median(c);
                if (mo - mc < 0.3)
                {
                    summary = "The " + EyeName[e] + " eye read nearly the same open (" + F2(mo) + ") and closed (" + F2(mc) + "), so nothing changed. Try again, closing the eyes fully.";
                    return false;
                }
                // a quarter, half, three-quarters: from closed upwards
                var pts = new double[3];
                double last = mc;
                for (int i = 0; i < 3; i++)
                {
                    var (_, phase, words) = EyeProtocol.LidLevels[2 - i];
                    var v = Held(s, phase, e, r => r.Open);
                    double m = v.Count >= MinHeld ? EyeCalibration.Median(v) : NaN;
                    if (m > last + 0.05 && m < mo - 0.05) { pts[i] = m; last = m; }
                    else { pts[i] = NaN; skipped.Add(EyeName[e] + " " + words); }
                }
                string P(double v) => double.IsNaN(v) ? "-" : F2(v);
                parts.Add(EyeName[e] + " open " + F2(mo) + ", three-quarters " + P(pts[2]) + ", half " + P(pts[1]) + ", a quarter " + P(pts[0]) + ", closed " + F2(mc));
                res[e] = (mo, mc, pts[0], pts[1], pts[2]);
            }
            for (int e = 0; e < 2; e++)
            {
                var d = cal.Eyes[e];
                d.OpenRef = res[e].o; d.ClosedRef = res[e].c; d.QuarterRef = res[e].q; d.HalfRef = res[e].h; d.ThreeQuarterRef = res[e].t;
            }
            summary = "In-between eyelids saved (" + string.Join("; ", parts) + ")."
                + (skipped.Count > 0 ? " Not read in order, so the curve goes straight past: " + string.Join(", ", skipped) + ". Training on these frames teaches the model the difference." : "");
            return true;
        }

        /// <summary>Margin added to a measured wink dip; the most a dip may be, as a share of the eye's open-to-closed span.</summary>
        public const double WinkDipMargin = 0.05, WinkDipMaxShare = 0.85;
        /// <summary>The winking eye counts as shut from this calibrated openness down; a wink needs it shut this long.</summary>
        const double WinkShutBelow = 0.3, WinkShutS = 0.5;

        /// <summary>
        /// Winks: for each direction, the open eye's raw openness drop under its open reference while the other eye winks, as the
        /// winking eye's closure grows (the most per closure band, never falling with closure, plus <see cref="WinkDipMargin"/>,
        /// capped at <see cref="WinkDipMaxShare"/> of the eye's span so a real blink still closes it), counted over each wink: the
        /// winking eye's longest shut run in its step, from 0.15 s before it to 0.5 s after it reopens (a blink of both eyes before
        /// the wink is left out). Also how open the open eye still read when the wink shut the other.
        /// </summary>
        public static bool MeasureWinks(IList<EyeSectionSample> s, EyeCalibration cal, out string summary)
        {
            var all = s.OrderBy(x => x.T).ToList();
            var dips = new double[2][];
            double otherOpenMin = double.PositiveInfinity;
            var parts = new List<string>();
            foreach (var (phase, w) in new[] { ("wink_left", 0), ("wink_right", 1) })
            {
                int o = 1 - w;
                var cw = cal.Eyes[w]; var co = cal.Eyes[o];
                var max = new double[EyeCalibration.WinkDipAt.Length];
                var has = new bool[max.Length];
                double lowest = double.PositiveInfinity;
                int events = 0, bothShut = 0;
                foreach (var step in all.Where(x => x.Phase == phase).Select(x => x.Step).Distinct())
                {
                    double end = all.Where(x => x.Step == step).Max(x => x.T);
                    var frames = all.Where(x => (x.Step == step || (x.T > end && x.T <= end + 0.5)) && x.L.Present && x.R.Present).ToList();
                    var (a, b) = LongestShut(frames.Select(f => cw.Map(f.Eye(w).Open)).ToList());
                    if (a < 0 || frames[b - 1].T - frames[a].T < WinkShutS) continue;
                    var openHeld = frames.Skip(a).Take(b - a).Select(f => co.Map(f.Eye(o).Open)).ToList();
                    if (EyeCalibration.Median(openHeld) < 0.5) { bothShut++; continue; }
                    events++;
                    otherOpenMin = Math.Min(otherOpenMin, co.Map(frames[a].Eye(o).Open));
                    // the wink: from just before the eye shut to half a second after it opened again (not a blink before it)
                    double from = frames[a].T - 0.15, to = frames[b - 1].T + 0.5;
                    foreach (var f in frames.Where(x => x.T >= from && x.T <= to))
                    {
                        double c = Clip(1 - cw.Map(f.Eye(w).Open), 0, 1);
                        if (c < 0.1) continue;
                        int bin = Math.Min(max.Length - 1, Math.Max(0, (int)Math.Round(c / 0.2) - 1));
                        double dip = Math.Max(0, co.OpenRef - f.Eye(o).Open);
                        if (!has[bin] || dip > max[bin]) { max[bin] = dip; has[bin] = true; }
                        lowest = Math.Min(lowest, f.Eye(o).Open);
                    }
                }
                string wName = EyeName[w], oName = EyeName[o];
                if (events == 0)
                {
                    summary = bothShut > 0 ? "During the " + wName + " winks the " + oName + " eye read closed too, so nothing changed. Keep the other eye relaxed and open."
                        : "The " + wName + " eye was not seen closed during its winks, so nothing changed. Is the headset on, and are both eye images arriving?";
                    return false;
                }
                double cap = WinkDipMaxShare * Math.Max(0, co.OpenRef - co.ClosedRef);
                var dip5 = new double[max.Length];
                for (int i = 0; i < max.Length; i++)
                {
                    double v = has[i] ? Math.Min(max[i] + WinkDipMargin, cap) : (i > 0 ? dip5[i - 1] : 0);
                    dip5[i] = Math.Max(v, i > 0 ? dip5[i - 1] : 0);
                }
                dips[o] = dip5;
                parts.Add(wName + " wink: the " + oName + " eye read " + F2(lowest) + " at its lowest, counts as open down to " + F2(co.OpenRef - dip5[dip5.Length - 1]));
            }
            cal.Eyes[0].WinkDip = dips[0]; cal.Eyes[1].WinkDip = dips[1];
            if (!double.IsInfinity(otherOpenMin)) cal.WinkOtherOpen = otherOpenMin;
            summary = "Winks saved (" + string.Join("; ", parts) + ").";
            return true;
        }

        /// <summary>
        /// The longest run of calibrated openness under <paramref name="below"/> (a held wink), gaps of up to <paramref name="gap"/>
        /// frames bridged: (first index, index after the last); (−1, −1) when the eye never reads shut.
        /// </summary>
        public static (int Start, int End) LongestShut(IList<double> mapped, double below = WinkShutBelow, int gap = 2)
        {
            int bestA = -1, bestB = -1;
            for (int i = 0; i < mapped.Count;)
            {
                if (mapped[i] >= below) { i++; continue; }
                int j = i + 1, last = i;
                while (j < mapped.Count && j - last <= gap + 1) { if (mapped[j] < below) last = j; j++; }
                if (last + 1 - i > bestB - bestA) { bestA = i; bestB = last + 1; }
                i = last + 1;
            }
            return (bestA, bestB);
        }

        /// <summary>The blink latch's defaults (live.py's LidFilter): a fall of 0.3 within 120 ms to under 0.6.</summary>
        public const double DropDefault = 0.3, DropWindowS = 0.12;
        /// <summary>The lowest close_below the Blinks section sets (its highest is <see cref="LidFilter.CloseBelowMax"/>).</summary>
        public const double CloseBelowMin = 0.2;
        /// <summary>A blink: either eye under 0.5 for at most this long.</summary>
        const double BlinkMaxS = 0.8;
        public const int MinBlinks = 3;

        /// <summary>
        /// Blinks: the natural blinks (either eye under 0.5 calibrated, at most 0.8 s), per eye how low it goes and how fast it falls,
        /// and when each eye's blink latch would fire. Per eye: close_below = the shallow end of its blinks (75th percentile of its
        /// lowest readings) + 0.15, 0.2..0.35 (never above live.py's 0.35: above it a slowly lowered or half-closed lid would snap
        /// shut; fast blinks latch on the drop), raised so the bottom of a slow blink (10th
        /// percentile) is under it; drop = 0.6 × its typical fall within 120 ms, 0.22..0.3. The pairing window: the 90th percentile
        /// of the gap between the eyes' latches + 40 ms, 80..300 ms. Also how open the trailing eye still reads when the first latches.
        /// </summary>
        public static bool MeasureBlinks(IList<EyeSectionSample> s, EyeCalibration cal, out string summary)
        {
            var nat = s.Where(x => x.Phase == "blink_natural" && !x.Settle && x.L.Present && x.R.Present).OrderBy(x => x.T).ToList();
            int n = nat.Count;
            var m = new double[2][];
            for (int e = 0; e < 2; e++) { var d = cal.Eyes[e]; m[e] = nat.Select(x => d.Map(x.Eye(e).Open)).ToArray(); }
            double[] t = nat.Select(x => x.T).ToArray();
            // the fall within the drop window up to each frame
            var fall = new double[2][];
            for (int e = 0; e < 2; e++)
            {
                fall[e] = new double[n];
                for (int i = 0; i < n; i++)
                {
                    double mx = m[e][i];
                    for (int j = i - 1; j >= 0 && t[i] - t[j] <= DropWindowS; j--) mx = Math.Max(mx, m[e][j]);
                    fall[e][i] = mx - m[e][i];
                }
            }
            var spans = new List<(int a, int b)>();
            for (int i = 0; i < n;)
            {
                if (Math.Min(m[0][i], m[1][i]) >= 0.5) { i++; continue; }
                int j = i; while (j < n && Math.Min(m[0][j], m[1][j]) < 0.5) j++;
                if (t[j - 1] - t[i] <= BlinkMaxS && m[0].Skip(i).Take(j - i).Min() < 0.6 && m[1].Skip(i).Take(j - i).Min() < 0.6) spans.Add((Math.Max(0, i - 8), j));
                i = j;
            }
            if (spans.Count < MinBlinks)
            {
                summary = "Only " + spans.Count + (spans.Count == 1 ? " blink of both eyes was" : " blinks of both eyes were") + " seen (" + MinBlinks + " needed), so nothing changed. Blink normally a few times while looking at the dot.";
                return false;
            }
            var close = new double[2]; var drop = new double[2];
            for (int e = 0; e < 2; e++)
            {
                var minima = spans.Select(sp => m[e].Skip(sp.a).Take(sp.b - sp.a).Min());
                var falls = spans.Select(sp => fall[e].Skip(sp.a).Take(sp.b - sp.a).Max());
                close[e] = Clip(Percentile(minima, 75) + 0.15, CloseBelowMin, LidFilter.CloseBelowMax);
                drop[e] = Clip(0.6 * EyeCalibration.Median(falls.ToList()), 0.22, DropDefault);
                var d = cal.Eyes[e];
                foreach (var step in s.Where(x => x.Phase == "slow_blink").Select(x => x.Step).Distinct())
                {
                    double bottom = Percentile(s.Where(x => x.Step == step && !x.Settle && x.Eye(e).Present).Select(x => d.Map(x.Eye(e).Open)), 10);
                    if (bottom + 0.1 > close[e]) close[e] = Math.Min(LidFilter.CloseBelowMax, bottom + 0.1);
                }
            }
            var gaps = new List<double>(); var trailing = new List<double>();
            foreach (var (a, b) in spans)
            {
                var latch = new double[2]; var at = new int[2];
                for (int e = 0; e < 2; e++)
                {
                    latch[e] = NaN; at[e] = -1;
                    for (int i = a; i < b; i++)
                        if (m[e][i] < close[e] || (fall[e][i] >= drop[e] && m[e][i] < 0.6)) { latch[e] = t[i]; at[e] = i; break; }
                }
                if (at[0] < 0 || at[1] < 0) continue;
                gaps.Add(Math.Abs(latch[0] - latch[1]));
                int lead = latch[0] <= latch[1] ? 0 : 1;
                trailing.Add(m[1 - lead][at[lead]]);
            }
            double pairMs = gaps.Count > 0 ? Clip(Percentile(gaps, 90) * 1000 + 40, 80, 300) : NaN;
            for (int e = 0; e < 2; e++) { cal.Eyes[e].BlinkCloseBelow = close[e]; cal.Eyes[e].BlinkDrop = drop[e]; }
            cal.BlinkPairMs = pairMs;
            cal.BlinkOtherOpen = trailing.Count > 0 ? Percentile(trailing, 90) : NaN;
            summary = "Blinks saved (" + spans.Count + " blinks" + (double.IsNaN(pairMs) ? "" : ", both eyes within " + Math.Round(pairMs) + " ms")
                + "; left shuts under " + F2(close[0]) + ", right under " + F2(close[1]) + ").";
            return true;
        }

        /// <summary>
        /// Squint: per eye the raw squint at its most (90th percentile of the squint holds) and the raw openness while squinting (median).
        /// The squint has to reach 0.2 above its neutral.
        /// </summary>
        public static bool MeasureSquint(IList<EyeSectionSample> s, EyeCalibration cal, out string summary)
        {
            var res = new (double sq, double so)[2];
            var parts = new List<string>();
            for (int e = 0; e < 2; e++)
            {
                var d = cal.Eyes[e];
                var sq = Held(s, "squint", e, r => r.Squint); var so = Held(s, "squint", e, r => r.Open);
                if (sq.Count < MinHeld)
                {
                    summary = "Not enough of the " + EyeName[e] + " eye was seen while squinting, so nothing changed. Are both eye images arriving?";
                    return false;
                }
                double msq = Percentile(sq, 90), mso = EyeCalibration.Median(so);
                if (msq - d.SquintNeutral < 0.2)
                {
                    summary = "The " + EyeName[e] + " eye's squint barely moved, so nothing changed. Squint as hard as you can.";
                    return false;
                }
                res[e] = (msq, mso);
                parts.Add(EyeName[e] + " squint " + F2(msq) + " (open " + F2(mso) + ")");
            }
            for (int e = 0; e < 2; e++) { var d = cal.Eyes[e]; d.SquintMax = res[e].sq; d.SquintOpen = res[e].so; }
            summary = "Squint saved (" + string.Join("; ", parts) + ").";
            return true;
        }

        /// <summary>Wide: per eye the raw wide at its most (90th percentile of the wide holds); it has to reach 0.2 above its neutral.</summary>
        public static bool MeasureWide(IList<EyeSectionSample> s, EyeCalibration cal, out string summary)
        {
            var res = new double[2];
            var parts = new List<string>();
            for (int e = 0; e < 2; e++)
            {
                var d = cal.Eyes[e];
                var wd = Held(s, "wide", e, r => r.Wide);
                if (wd.Count < MinHeld)
                {
                    summary = "Not enough of the " + EyeName[e] + " eye was seen while widening, so nothing changed. Are both eye images arriving?";
                    return false;
                }
                double mwd = Percentile(wd, 90);
                if (mwd - d.WideNeutral < 0.2)
                {
                    summary = "The " + EyeName[e] + " eye's wide barely moved, so nothing changed. Widen your eyes as far as you can.";
                    return false;
                }
                res[e] = mwd;
                parts.Add(EyeName[e] + " wide " + F2(mwd));
            }
            for (int e = 0; e < 2; e++) cal.Eyes[e].WideMax = res[e];
            summary = "Wide saved (" + string.Join("; ", parts) + ").";
            return true;
        }
    }

    /// <summary>
    /// One calibration section in the headset on the shared step runner (<see cref="EyeScriptRun"/>): a pause until the user
    /// continues, then its steps. The engine's raw output is fed to <see cref="Feed(EyeRaw[], double)"/> and kept per step; with
    /// <c>keep</c> the camera frames are also written as a recording session with the steps' labels, so the next training learns
    /// from them.
    /// </summary>
    public sealed class EyeSection : EyeScriptRun
    {
        public readonly string Id;
        readonly List<EyeSectionSample> samples = new List<EyeSectionSample>();

        /// <summary>Raised once from <see cref="End"/>: aborted or not, the reason, and what happened to the kept frames ("" when none were kept).</summary>
        public event Action<bool, string, string> Finished;

        /// <param name="sessionsDir">Where to keep the frames for training; null: not kept.</param>
        /// <param name="left">The cameras, for keeping the frames; null in tests, which call <see cref="EyeScriptRun.OnFrame"/> themselves.</param>
        /// <param name="script">The steps to run instead of the category's own (a check's); null: <see cref="EyeSections.Steps"/>.</param>
        /// <param name="name">What it is called in the headset and the app; null: the category's name.</param>
        public EyeSection(string id, EyeRecorderSettings rc, IEyeCues cues, string sessionsDir = null, double ipdMm = 0, IEyeFrameSource left = null, IEyeFrameSource right = null,
            IList<EyeStep> script = null, string name = null, IEyePromptCheck check = null)
            : base(script != null ? script.ToList() : EyeSections.Steps(id, rc), rc, cues, sessionsDir, ipdMm, left, right, check)
        {
            Id = id; this.name = name;
            Progress = "Starting…";
        }

        readonly string name;
        public override string Name => name ?? EyeSections.Name(Id);
        public IReadOnlyList<EyeStep> Script => steps;
        public bool Keeping => Kept;
        protected override bool SayEveryStep => true;
        protected override bool ClampToStep => false;

        /// <summary>What was fed, in order, without the abandoned attempts.</summary>
        public List<EyeSectionSample> Samples { get { lock (sync) return samples.Where(x => !Discarded(x.Step)).ToList(); } }

        /// <summary>One engine frame's raw output (<see cref="EyeEngine.FrameProcessed"/>), at <paramref name="now"/>; kept for every step but the pauses.</summary>
        public void Feed(EyeRaw[] raw, double now) => Feed(raw, now, null);

        /// <summary>As <see cref="Feed(EyeRaw[], double)"/>, with what the engine sent for the frame, for the checks (which judge that, not the raw output).</summary>
        public void Feed(EyeRaw[] raw, double now, EyeOutput? output)
        {
            if (raw == null || raw.Length < 2) return;
            lock (sync)
            {
                if (ended || Paused) return;
                int i = StepAt(now, out double inStep);
                if (i < 0 || steps[i].Wait) return;
                var tg = steps[i].TargetAt(inStep);
                samples.Add(new EyeSectionSample
                {
                    T = now, Step = i, Phase = steps[i].Phase, Settle = inStep < steps[i].Settle, L = raw[0], R = raw[1], Category = EyeCategories.Of(steps[i]),
                    Out = output ?? default, HasOut = output.HasValue, Target = tg, DistM = steps[i].DistM,
                });
            }
        }

        public override void End(bool aborted, string reason)
        {
            if (!Stop()) return;
            var w = writer;
            string kept = "";
            if (w != null)
            {
                var closed = CloseWriter(aborted);
                bool cut = aborted || closed.Nothing;
                var meta = new Dictionary<string, object>
                {
                    ["started"] = startedAt.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture),
                    ["ended"] = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture),
                    ["aborted"] = cut || closed.Unclean != null, ["quick"] = false, ["topup"] = true, ["note"] = "category: " + Name, ["section"] = Id, ["category"] = Id, ["ipd_mm"] = ipdMm,
                    ["frames_saved"] = new Dictionary<string, object> { ["left"] = w.Left, ["right"] = w.Right },
                    ["frames_dropped_by_writer"] = w.Dropped, ["retakes"] = Retakes,
                    ["geometry"] = EyeGeometry.PanelMeta(rc),
                    ["config"] = new Dictionary<string, object> { ["recorder"] = rc.ToDictionary(), ["recorded_by"] = "DreamAirEye" },
                    ["steps"] = StepsMeta(),
                };
                if (closed.Unclean != null) meta["aborted_reason"] = closed.Unclean;
                try
                {
                    w.WriteMeta(meta);
                    kept = " Kept for training: " + w.Left + " left and " + w.Right + " right frames." + closed.Missing;
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { kept = " The frames for training could not be saved: " + e.Message; }
                if (closed.Unclean != null)
                    kept = " The frames are saved in " + w.Folder + ", but could not be finished (" + closed.Unclean + "), so they are marked unusable and are not trained on.";
                if (cut)
                {
                    // never trained on (meta.json says aborted, should it not go)
                    string why = EyeRecordings.Remove(w.Folder);
                    kept = (aborted ? " It didn't finish, so its frames were not kept." : " No pictures from both eyes arrived, so no frames were kept for training.")
                        + (why == null ? "" : " They could not be deleted (" + why + "); they are left out of training.");
                }
            }
            Finished?.Invoke(aborted, reason, kept);
        }
    }

    /// <summary>
    /// A one-shot measure, no pause: <see cref="EyeSections.Recentre"/> counts down (<see cref="CountdownS"/>, "Get ready... 5")
    /// and then shows the centre dot, <see cref="EyeSections.Neutral"/> a line of text at once, for <see cref="TotalS"/>; the last
    /// <see cref="CollectS"/> of each eye's frames are averaged.
    /// Recentre: each eye's calibrated gaze (frames the model is sure of, eye open) against the dot's direction from that eye
    /// (<see cref="EyeGeometry.EyeGaze"/> at the IPD); the difference is added to the eye's offset on top of the affine.
    /// Neutral: each eye's raw wide, squint and openness; wide and squint become the eye's neutral.
    /// </summary>
    public sealed class EyeQuickMeasure : IEyeScript
    {
        public const double TotalS = 1.5, CollectS = 1.0;
        public const int MinFrames = 20;
        /// <summary>Recentre's countdown before the dot, so you can settle and look ahead.</summary>
        public const double RecentreCountdownS = 5.0;

        public readonly string Id;
        /// <summary>The countdown before the measure (Recentre <see cref="RecentreCountdownS"/> unless given; Neutral none).</summary>
        public readonly double CountdownS;
        readonly EyeCalibration cal;
        readonly double ipdM, distM, logvarMax;
        readonly IEyeCues cues;
        readonly object sync = new object();
        double start = double.NaN;
        bool said, saidDot;
        double lastAdvance = double.NaN, voiceHeld;
        readonly List<double>[] a = { new List<double>(), new List<double>() }, b = { new List<double>(), new List<double>() }, c = { new List<double>(), new List<double>() };

        /// <summary>Raised once from <see cref="End"/>: aborted or not, and the reason; the caller then applies <see cref="ApplyTo"/>.</summary>
        public event Action<bool, string> Finished;

        /// <param name="calibration">The engine's calibration in use (Recentre measures through it); it is not changed.</param>
        /// <param name="countdownS">Recentre's countdown in seconds; NaN for <see cref="RecentreCountdownS"/>. Neutral has none.</param>
        public EyeQuickMeasure(string id, EyeCalibration calibration, double ipdMm, double gateLogvarAbs, IEyeCues cues, double distM = EyeGeometry.DotDistanceM,
            double countdownS = double.NaN)
        {
            if (id != EyeSections.Recentre && id != EyeSections.Neutral) throw new ArgumentException("No quick measure " + id);
            Id = id; cal = calibration ?? new EyeCalibration(); ipdM = ipdMm / 1000.0; this.distM = distM; logvarMax = gateLogvarAbs; this.cues = cues;
            CountdownS = id != EyeSections.Recentre ? 0 : double.IsNaN(countdownS) ? RecentreCountdownS : Math.Max(0, countdownS);
        }

        public string Name => EyeSections.Name(Id);
        public string Progress { get; private set; } = "Starting…";
        public bool Waiting => false;
        public void Continue() { }
        public bool Back() => false;
        public double PausedSince => double.NaN;

        public void Feed(EyeRaw[] raw, double now)
        {
            if (raw == null || raw.Length < 2) return;
            lock (sync)
            {
                if (double.IsNaN(start)) return;
                double t = now - start - CountdownS;
                if (t < TotalS - CollectS || t > TotalS) return;
                for (int e = 0; e < 2; e++)
                {
                    var r = raw[e];
                    if (!r.Present) continue;
                    if (Id == EyeSections.Recentre)
                    {
                        if (r.LogVar > logvarMax || cal.Eyes[e].Map(r.Open) < 0.5) continue;
                        cal.Gaze(e, r.YawDeg, r.PitchDeg, out double y, out double p);
                        a[e].Add(y); b[e].Add(p);
                    }
                    else { a[e].Add(r.Wide); b[e].Add(r.Squint); c[e].Add(r.Open); }
                }
            }
        }

        /// <summary>Nothing to add to <see cref="Advance"/>: the dot is where the last step put it.</summary>
        public (double Yaw, double Pitch, double DistM)? DotAt(double now) => null;

        public EyePrompt Advance(double now)
        {
            lock (sync) if (double.IsNaN(start)) start = now;
            // the instructions are heard in full before the countdown runs
            double dt = double.IsNaN(lastAdvance) ? 0 : now - lastAdvance;
            lastAdvance = now;
            bool listening = said && dt > 0 && voiceHeld < EyeProtocol.VoiceHoldMaxS && cues != null && cues.Speaking;
            if (listening) { voiceHeld += dt; lock (sync) start += dt; }
            double t = now - start - CountdownS;
            bool dot = Id == EyeSections.Recentre;
            if (!said)
            {
                said = true; Progress = Name + " · B or Stop cancels";
                cues?.Say(!dot ? "Relax your eyes." : CountdownS > 0 ? "Get ready to look at the dot." : "Look at the dot.");
                saidDot = !dot || CountdownS <= 0;
            }
            if (t < 0)
                return new EyePrompt { Text = "Look straight ahead at the dot when it shows.", Countdown = listening ? EyeProtocol.ListenText : "Get ready... " + Math.Ceiling(-t).ToString(CultureInfo.InvariantCulture) };
            if (!saidDot) { saidDot = true; cues?.Beep(520, 120); }
            if (t >= TotalS) return new EyePrompt { Done = true };
            return dot ? new EyePrompt { Text = "Look at the dot.", HasDot = true, DotScale = 1 }
                : new EyePrompt { Text = "Relax your eyes… " + Math.Ceiling(TotalS - t).ToString(CultureInfo.InvariantCulture) + " s" };
        }

        static string Deg(double v) => (v >= 0 ? "+" : "−") + Math.Abs(v).ToString("0.0", CultureInfo.InvariantCulture) + "°";
        static string F2(double v) => v.ToString("0.00", CultureInfo.InvariantCulture);

        /// <summary>
        /// Applies what was measured to <paramref name="target"/> (the saved calibration): the recentre shift added to each eye's offset,
        /// or the neutral set. False (and why) with fewer than <see cref="MinFrames"/> usable frames of either eye.
        /// </summary>
        public bool ApplyTo(EyeCalibration target, out string summary)
        {
            string[] names = { "left", "right" };
            lock (sync)
            {
                for (int e = 0; e < 2; e++)
                    if (a[e].Count < MinFrames)
                    {
                        summary = Name + ": only " + a[e].Count + " usable frames of the " + names[e] + " eye (" + MinFrames + " needed), so nothing changed."
                            + (Id == EyeSections.Recentre ? " Keep your eyes open on the dot." : " Is the headset on?");
                        return false;
                    }
                if (Id == EyeSections.Recentre)
                {
                    var parts = new string[2];
                    var shift = new (double y, double p)[2];
                    for (int e = 0; e < 2; e++)
                    {
                        var truth = EyeGeometry.EyeGaze(0, 0, e, ipdM, distM);
                        shift[e] = (truth.Yaw - a[e].Average(), truth.Pitch - b[e].Average());
                        parts[e] = names[e] + " " + Deg(shift[e].y) + " " + Deg(shift[e].p);
                    }
                    for (int e = 0; e < 2; e++) { target.Eyes[e].OffsetYaw += shift[e].y; target.Eyes[e].OffsetPitch += shift[e].p; }
                    summary = "Recentred: " + string.Join(", ", parts) + ".";
                    return true;
                }
                var wd = new double[2]; var sq = new double[2]; var op = new double[2];
                for (int e = 0; e < 2; e++)
                {
                    wd[e] = a[e].Average(); sq[e] = b[e].Average(); op[e] = c[e].Average();
                    var d = target.Eyes[e];
                    if ((!double.IsNaN(d.WideMax) && wd[e] > d.WideMax - 0.1) || (!double.IsNaN(d.SquintMax) && sq[e] > d.SquintMax - 0.1))
                    {
                        summary = "The " + names[e] + " eye read nearly as " + (!double.IsNaN(d.WideMax) && wd[e] > d.WideMax - 0.1 ? "wide" : "squinted") + " as at its most, so nothing changed. Relax your eyes and try again.";
                        return false;
                    }
                }
                for (int e = 0; e < 2; e++) { target.Eyes[e].WideNeutral = wd[e]; target.Eyes[e].SquintNeutral = sq[e]; }
                summary = "Neutral set: wide L " + F2(wd[0]) + " R " + F2(wd[1]) + ", squint L " + F2(sq[0]) + " R " + F2(sq[1]) + " (open L " + F2(op[0]) + " R " + F2(op[1]) + ").";
                return true;
            }
        }

        public void End(bool aborted, string reason) => Finished?.Invoke(aborted, reason);
    }
}
