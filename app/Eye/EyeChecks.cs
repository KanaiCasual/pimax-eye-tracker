// Eye tracking: the check report. A check runs the live model for a few seconds per category (dots to look at, a squint, a wide, an
// eyebrow raise ...) and says pass or fail against set limits, from what the engine actually sends (EyeOutput: after the gate and the
// squint hold), so it measures what the user gets in use, with the headset as it sits that day. It needs a model; what it records is
// not kept (no frames), so nothing of it can reach training.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;

namespace DreamAirEye.Eye
{
    /// <summary>One line of a check result: what was measured against which limit.</summary>
    public sealed class EyeCheckLine
    {
        public string Text;
        public bool Pass;
    }

    /// <summary>The result of checking one category.</summary>
    public sealed class EyeCheckResult
    {
        public string Id;
        public DateTime When;
        /// <summary>Every line passed (and there was enough to measure).</summary>
        public bool Pass;
        /// <summary>False: too few frames of what was asked were seen (cameras not arriving, prompts skipped), so there is no verdict.</summary>
        public bool Enough = true;
        public List<EyeCheckLine> Lines = new List<EyeCheckLine>();
        /// <summary>What to do about a fail; "" for a pass.</summary>
        public string Hint = "";

        public string Verdict => !Enough ? "Not enough to say" : Pass ? "Pass" : "Fail";

        /// <summary>One line for lists: "Squint: Fail. gaze while squinting 12.1° median (limit 8°)".</summary>
        public string Summary => EyeCategories.Name(Id) + ": " + Verdict + (Lines.Count > 0 ? ". " + string.Join("; ", Lines.Where(l => !l.Pass || Pass).Select(l => l.Text)) : "");
    }

    public static class EyeChecks
    {
        /// <summary>
        /// The categories that have a check, in recording order. Not the ones that only test where the eyes look (the dots, the bright
        /// screen, following, the close dots, the headset push): the gaze at a dot is about 1° off in them and does not need a check.
        /// Gaze is judged in the checks where it is the hard part (squint, smile).
        /// </summary>
        public static readonly string[] Ids = EyeCategories.Ids.Where(id => id != EyeCategories.GazeMap && id != EyeCategories.Bright && id != EyeCategories.Following
            && id != EyeCategories.Close && id != EyeCategories.Push).ToArray();

        public static bool Checkable(string id) => Array.IndexOf(Ids, id) >= 0;

        /// <summary>Frames of a thing a check asks for that must be seen (about 0.7 s at 60 Hz) before it says anything.</summary>
        public const int MinFrames = 40;
        /// <summary>The share of frames in which the engine must send a usable gaze for the dots.</summary>
        public const double UsableMin = 0.85;
        /// <summary>Gaze while smiling and while squinting (a squinted eye's gaze is the hard one: the model's held-out error there is about 6° to 7°).</summary>
        public const double SmileMedianMaxDeg = 6.0, SquintMedianMaxDeg = 8.0, SquintP90MaxDeg = 15.0;
        /// <summary>An expression reads "on" above, and "off" below, these (0..1).</summary>
        public const double OnAbove = 0.5, OffBelow = 0.3, OpenAbove = 0.7, ShutBelow = 0.3;
        /// <summary>With the headset off, the share of frames in which neither eye may be counted as there.</summary>
        public const double NoEyeMin = 0.9;

        const double S = 3.0, D = 2.5;
        static readonly (double, double) Centre = (0.0, 0.0);

        /// <summary>The categories' short check prompts, with the category on every step; no pause, no done.</summary>
        public static List<EyeStep> Prompts(string id, EyeRecorderSettings rc)
        {
            List<EyeStep> r;
            switch (id)
            {
                case EyeCategories.Relaxed:
                    r = new List<EyeStep>
                    {
                        EyeProtocol.EyelidHold(S, D, "open_relaxed", "Eyes relaxed and open. Look at the dot.", 1, 1, beep: false),
                        EyeProtocol.EyelidHold(S, D, "closed", "Gently CLOSE BOTH eyes. Open them at the beep.", 0, 0),
                        EyeProtocol.BlinkNatural(S, 6.0),
                    };
                    break;
                case EyeCategories.Winks:
                    r = new List<EyeStep>
                    {
                        EyeProtocol.EyelidHold(rc.WinkSettleS, rc.WinkStepS, "wink_left", "Close your LEFT eye only. Open it at the beep.", 0, 1),
                        EyeProtocol.EyelidHold(rc.WinkSettleS, rc.WinkStepS, "wink_right", "Close your RIGHT eye only. Open it at the beep.", 1, 0),
                    };
                    break;
                case EyeCategories.Smile: r = EyeProtocol.FaceHolds(rc).Take(1).ToList(); break;
                case EyeCategories.Squint:
                    r = new[] { Centre, (-rc.GridYawDeg, 0.0), (rc.GridYawDeg, 0.0), (rc.GridYawDeg, rc.GridPitchDeg) }.Select(t => EyeProtocol.SquintHold(S, D, t)).ToList(); break;
                case EyeCategories.Wide:
                    r = new List<EyeStep>
                    {
                        EyeProtocol.EyelidHold(S, D, "open_relaxed", "Eyes relaxed and open. Look at the dot.", 1, 1, beep: false),
                        // only the eyebrows: this must not read as wide (a model that reads brows as wide passes a check that only widens)
                        EyeProtocol.EyelidHold(rc.BrowSettleS, rc.BrowStepS, "brow_up", "RAISE your EYEBROWS only; keep your eyes as they are, don't open them wider. Relax at the beep.", double.NaN, double.NaN, wide: 0, target: Centre, browUp: 1),
                        EyeProtocol.EyelidHold(S, D, "wide", "WIDEN your eyes while looking at the dot. Your eyebrows may move as they like. Relax at the beep.", 1, 1, wide: 1, target: Centre, browUp: double.NaN, browDown: double.NaN),
                        EyeProtocol.EyelidHold(S, D, "wide", "WIDEN your eyes while looking at the dot. Your eyebrows may move as they like. Relax at the beep.", 1, 1, wide: 1, target: (rc.GridYawDeg, 0.0), browUp: double.NaN, browDown: double.NaN),
                    };
                    break;
                case EyeCategories.Brows:
                    r = new List<EyeStep>
                    {
                        EyeProtocol.EyelidHold(rc.BrowSettleS, rc.BrowStepS, "brow_up", "RAISE your EYEBROWS only; keep your eyes as they are, don't open them wider. Relax at the beep.", double.NaN, double.NaN, wide: 0, target: Centre, browUp: 1),
                        EyeProtocol.EyelidHold(rc.BrowSettleS, rc.BrowStepS, "brow_down", "FROWN: eyebrows DOWN and together. Relax at the beep.", double.NaN, double.NaN, squint: double.NaN, target: Centre, browDown: 1),
                    };
                    break;
                case EyeCategories.Empty:
                    {
                        // the headset off for a few seconds: the recording's step, shortened
                        r = EyeProtocol.NoEye();
                        r[0].Duration = r[0].Settle + 5;
                        break;
                    }
                default: throw new ArgumentException("No category " + id);
            }
            foreach (var s in r) s.Category = id;
            return r;
        }

        /// <summary>A check script for one category: a pause to start, the prompts, "done".</summary>
        public static List<EyeStep> Steps(string id, EyeRecorderSettings rc)
        {
            var steps = new List<EyeStep>
            {
                EyeProtocol.Pause("intro", "Check: " + EyeCategories.Name(id) + ".\n" + Ask(id), "Check: " + EyeCategories.Name(id).ToLowerInvariant() + ". " + Ask(id)),
            };
            steps.AddRange(Prompts(id, rc));
            steps.Add(EyeProtocol.Message("done", 2, "Done.", "Done."));
            return steps;
        }

        /// <summary>One script for every category in recording order (the quick full check).</summary>
        public static List<EyeStep> StepsAll(EyeRecorderSettings rc)
        {
            var steps = new List<EyeStep>
            {
                EyeProtocol.Pause("intro", "Check everything.\nA few seconds of each category: eyelids, winks, smile, squint, wide, eyebrows, headset off. Nothing is kept.",
                    "Check everything. A few seconds of each category. Nothing is kept."),
            };
            foreach (var id in Ids) steps.AddRange(Prompts(id, rc));
            steps.Add(EyeProtocol.Message("done", 2, "Done.", "Done."));
            return steps;
        }

        /// <summary>What the check asks, in a sentence (the pause before it).</summary>
        public static string Ask(string id)
        {
            switch (id)
            {
                case EyeCategories.Relaxed: return "Eyes relaxed, then gently closed, then blink normally.";
                case EyeCategories.Winks: return "Close one eye, then the other.";
                case EyeCategories.Smile: return "Smile, eyes open, looking at the dot.";
                case EyeCategories.Squint: return "Squint hard at the dot, at the centre, to each side and in a corner.";
                case EyeCategories.Wide: return "Eyes relaxed, then raise only your eyebrows, then widen your eyes, at the centre and to the right.";
                case EyeCategories.Brows: return "Raise your eyebrows, then frown, keeping your eyes as they are.";
                case EyeCategories.Empty: return "Take the headset off and rest it on something until you hear the beep.";
                default: return "";
            }
        }

        // ------------------------------------------------------------ measuring

        static double Median(IList<double> v) => v.Count == 0 ? double.NaN : EyeSections.Percentile(v, 50);
        static string D1(double v) => v.ToString("0.0", CultureInfo.InvariantCulture) + "°";
        static string F2(double v) => v.ToString("0.00", CultureInfo.InvariantCulture);
        static bool Held(EyeSectionSample x, string phase) => x.HasOut && x.Phase == phase && !x.Settle;

        /// <summary>
        /// The gaze error of the samples against the dots, per eye, in degrees: the engine's gaze (<see cref="EyeOutput"/>) against the
        /// direction from that eye to the dot (the dot at its panel place and distance, seen from the eye at the IPD). Frames in which the
        /// engine sent no usable gaze count against <paramref name="usable"/>, not in the errors.
        /// </summary>
        public static List<double> GazeErrors(IEnumerable<EyeSectionSample> samples, double ipdM, out double usable)
        {
            var errs = new List<double>();
            int frames = 0, ok = 0;
            foreach (var x in samples)
            {
                if (!x.HasOut || x.Settle || !x.Target.HasValue) continue;
                var (px, py) = EyeGeometry.DotPosition(x.Target.Value.Yaw, x.Target.Value.Pitch, x.DistM);
                var (hy, hp) = EyeGeometry.HeadAngles(px, py, x.DistM);
                for (int e = 0; e < 2; e++)
                {
                    // an eye the app counted as not there (no camera frame, or the model said no eye) is a frame without a usable gaze
                    bool present = e == 0 ? x.Out.PresentL : x.Out.PresentR;
                    frames++;
                    if (!present || !x.Out.GazeValid || (e == 0 ? x.Out.ConfL : x.Out.ConfR) <= 0) continue;
                    ok++;
                    var truth = EyeGeometry.EyeGaze(hy, hp, e, ipdM, x.DistM);
                    double yaw = e == 0 ? x.Out.LeftYaw : x.Out.RightYaw, pitch = e == 0 ? x.Out.LeftPitch : x.Out.RightPitch;
                    errs.Add(Math.Sqrt((yaw - truth.Yaw) * (yaw - truth.Yaw) + (pitch - truth.Pitch) * (pitch - truth.Pitch)));
                }
            }
            usable = frames == 0 ? 0 : (double)ok / frames;
            return errs;
        }

        static void Add(EyeCheckResult r, bool pass, string text) => r.Lines.Add(new EyeCheckLine { Pass = pass, Text = text });

        /// <summary>The gaze lines: error median and 90th percentile against the limits, and the share of frames with a usable gaze.</summary>
        static void GazeLines(EyeCheckResult r, List<EyeSectionSample> s, double ipdM, string what, double medMax, double p90Max)
        {
            var errs = GazeErrors(s, ipdM, out double usable);
            if (errs.Count < MinFrames) { r.Enough = false; return; }
            double med = Median(errs), p90 = EyeSections.Percentile(errs, 90);
            Add(r, med <= medMax, "gaze " + what + " " + D1(med) + " median (limit " + D1(medMax).Replace(".0", "") + ")");
            Add(r, p90 <= p90Max, "90 % of frames within " + D1(p90) + " (limit " + D1(p90Max).Replace(".0", "") + ")");
            Add(r, usable >= UsableMin, "a gaze sent in " + Math.Round(usable * 100).ToString("0", CultureInfo.InvariantCulture) + " % of frames (at least " + Math.Round(UsableMin * 100).ToString("0", CultureInfo.InvariantCulture) + ")");
        }

        /// <summary>Both eyes' values of a calibrated output, one list.</summary>
        static List<double> Both(IEnumerable<EyeSectionSample> s, Func<EyeOutput, float> l, Func<EyeOutput, float> r) =>
            s.SelectMany(x => new[] { (double)l(x.Out), (double)r(x.Out) }).ToList();

        /// <summary>
        /// Judges category <paramref name="id"/> from the samples of its check (<see cref="Steps"/>, fed with the engine's output): pass
        /// when every line passes. A thing the check asked for that was seen in fewer than <see cref="MinFrames"/> frames gives no verdict.
        /// </summary>
        public static EyeCheckResult Evaluate(string id, IEnumerable<EyeSectionSample> samples, double ipdM, DateTime? when = null)
        {
            var all = samples.Where(x => x.Category == id || x.Category == null).ToList();
            var r = new EyeCheckResult { Id = id, When = when ?? DateTime.Now };
            List<EyeSectionSample> Ph(string phase) => all.Where(x => Held(x, phase)).ToList();
            bool Seen(List<EyeSectionSample> s) { if (s.Count < MinFrames) r.Enough = false; return s.Count >= MinFrames; }
            switch (id)
            {
                case EyeCategories.Smile:
                    {
                        var s = Ph("smile");
                        if (!Seen(s)) break;
                        GazeLines(r, s, ipdM, "while smiling", SmileMedianMaxDeg, SmileMedianMaxDeg * 2);
                        double open = Median(Both(s, o => o.OpenL, o => o.OpenR));
                        Add(r, open >= 0.6, "eyes read " + F2(open) + " open while smiling (at least 0.60)");
                        break;
                    }
                case EyeCategories.Squint:
                    {
                        var s = Ph("squint");
                        if (!Seen(s)) break;
                        double sq = Median(Both(s, o => o.SquintL, o => o.SquintR));
                        Add(r, sq >= OnAbove, "squint reads " + F2(sq) + " (at least " + F2(OnAbove) + ")");
                        GazeLines(r, s, ipdM, "while squinting", SquintMedianMaxDeg, SquintP90MaxDeg);
                        break;
                    }
                case EyeCategories.Wide:
                    {
                        var w = Ph("wide"); var n = Ph("open_relaxed"); var b = Ph("brow_up");
                        if (!Seen(w) | !Seen(n) | !Seen(b)) break;
                        // the widens at the centre and off to the side are judged apart: a model can read the one and miss the other
                        var wc = w.Where(x => x.Target.HasValue && Math.Abs(x.Target.Value.Yaw) < 1e-9 && Math.Abs(x.Target.Value.Pitch) < 1e-9).ToList();
                        var wo = w.Where(x => !wc.Contains(x)).ToList();
                        if (!Seen(wc) | !Seen(wo)) break;
                        double Raw(List<EyeSectionSample> s) => Median(s.SelectMany(x => new[] { (double)x.L.Wide, (double)x.R.Wide }).ToList());
                        // what is sent after calibration (the manual eyelid points can lift it), and what the model itself reads
                        Add(r, Median(Both(wc, o => o.WideL, o => o.WideR)) >= OnAbove, "wide reads " + F2(Median(Both(wc, o => o.WideL, o => o.WideR))) + " at the centre when widening (at least " + F2(OnAbove) + "; the model's own reading " + F2(Raw(wc)) + ")");
                        Add(r, Median(Both(wo, o => o.WideL, o => o.WideR)) >= OnAbove, "wide reads " + F2(Median(Both(wo, o => o.WideL, o => o.WideR))) + " off to the side when widening (at least " + F2(OnAbove) + "; the model's own reading " + F2(Raw(wo)) + ")");
                        double off = Median(Both(n, o => o.WideL, o => o.WideR)), brow = Median(Both(b, o => o.WideL, o => o.WideR));
                        Add(r, off <= OffBelow, "wide reads " + F2(off) + " when relaxed (at most " + F2(OffBelow) + ")");
                        Add(r, brow <= OffBelow, "wide reads " + F2(brow) + " when only the eyebrows rise (at most " + F2(OffBelow) + "; the model's own reading " + F2(Raw(b)) + ")");
                        break;
                    }
                case EyeCategories.Brows:
                    {
                        var u = Ph("brow_up"); var d = Ph("brow_down");
                        if (!Seen(u) | !Seen(d)) break;
                        double uu = Median(Both(u, o => o.BrowUpL, o => o.BrowUpR)), ud = Median(Both(u, o => o.BrowDownL, o => o.BrowDownR));
                        double dd = Median(Both(d, o => o.BrowDownL, o => o.BrowDownR)), du = Median(Both(d, o => o.BrowUpL, o => o.BrowUpR));
                        Add(r, uu >= OnAbove && ud <= OffBelow, "raised eyebrows read up " + F2(uu) + " (at least " + F2(OnAbove) + ") and down " + F2(ud) + " (at most " + F2(OffBelow) + ")");
                        Add(r, dd >= OnAbove && du <= OffBelow, "a frown reads down " + F2(dd) + " (at least " + F2(OnAbove) + ") and up " + F2(du) + " (at most " + F2(OffBelow) + ")");
                        break;
                    }
                case EyeCategories.Relaxed:
                    {
                        var o = Ph("open_relaxed"); var c = Ph("closed"); var b = Ph("blink_natural");
                        if (!Seen(o) | !Seen(c) | !Seen(b)) break;
                        double open = Median(Both(o, x => x.OpenL, x => x.OpenR)), shut = Median(Both(c, x => x.OpenL, x => x.OpenR));
                        Add(r, open >= OpenAbove, "relaxed eyes read " + F2(open) + " open (at least " + F2(OpenAbove) + ")");
                        Add(r, shut <= ShutBelow, "closed eyes read " + F2(shut) + " open (at most " + F2(ShutBelow) + ")");
                        int blinks = Blinks(b);
                        Add(r, blinks >= 2, blinks + " blink" + (blinks == 1 ? "" : "s") + " seen in 6 s of blinking (at least 2; both eyes shut)");
                        break;
                    }
                case EyeCategories.Empty:
                    {
                        var s = Ph("no_eye");
                        if (!Seen(s)) break;
                        int gone = s.Count(x => !x.Out.PresentL && !x.Out.PresentR);
                        double share = (double)gone / s.Count;
                        Add(r, share >= NoEyeMin, "no eye seen in " + Math.Round(share * 100).ToString("0", CultureInfo.InvariantCulture) + " % of frames with the headset off (at least " + Math.Round(NoEyeMin * 100).ToString("0", CultureInfo.InvariantCulture) + " %)");
                        break;
                    }
                case EyeCategories.Winks:
                    {
                        var l = Ph("wink_left"); var rt = Ph("wink_right");
                        if (!Seen(l) | !Seen(rt)) break;
                        double lShut = Median(l.Select(x => (double)x.Out.OpenL).ToList()), lOther = Median(l.Select(x => (double)x.Out.OpenR).ToList());
                        double rShut = Median(rt.Select(x => (double)x.Out.OpenR).ToList()), rOther = Median(rt.Select(x => (double)x.Out.OpenL).ToList());
                        Add(r, lShut <= ShutBelow && lOther >= OpenAbove - 0.1, "left wink: the left eye reads " + F2(lShut) + " (at most " + F2(ShutBelow) + "), the right " + F2(lOther) + " (at least " + F2(OpenAbove - 0.1) + ")");
                        Add(r, rShut <= ShutBelow && rOther >= OpenAbove - 0.1, "right wink: the right eye reads " + F2(rShut) + " (at most " + F2(ShutBelow) + "), the left " + F2(rOther) + " (at least " + F2(OpenAbove - 0.1) + ")");
                        break;
                    }
                default: throw new ArgumentException("No category " + id);
            }
            r.Pass = r.Enough && r.Lines.Count > 0 && r.Lines.All(l => l.Pass);
            if (!r.Enough) { r.Lines.Clear(); r.Hint = "Too few frames of what was asked were seen. Are both eye images arriving, and did you follow the prompts?"; }
            else if (!r.Pass) r.Hint = "Record " + EyeCategories.Name(id) + " again as a quick training, then train"
                + (id == EyeCategories.Brows ? ". (Eyebrows read 0 when Send eyebrows is off.)"
                    : id == EyeCategories.Empty ? ", with the headset really off. A model trained before has not learned what no eye looks like."
                    : ".");
            return r;
        }

        /// <summary>Blinks in a natural-blinking hold: the stretches in which both eyes read shut (0), at least two frames each.</summary>
        static int Blinks(List<EyeSectionSample> s)
        {
            int n = 0, run = 0;
            foreach (var x in s.OrderBy(x => x.T))
            {
                if (x.Out.OpenL <= 0.05f && x.Out.OpenR <= 0.05f) { if (++run == 2) n++; } else run = 0;
            }
            return n;
        }
    }

    /// <summary>The check results kept per headset type (checks.json): the newest results, so a re-record and retrain shows as better or worse.</summary>
    public static class EyeCheckHistory
    {
        public const string FileName = "checks.json";
        /// <summary>Results kept per category.</summary>
        public const int KeepPer = 20;

        public static List<EyeCheckResult> Load(string path)
        {
            var list = new List<EyeCheckResult>();
            try
            {
                if (!File.Exists(path)) return list;
                if (new JavaScriptSerializer().DeserializeObject(File.ReadAllText(path, Encoding.UTF8)) is Dictionary<string, object> root
                    && root.TryGetValue("results", out var rs) && rs is System.Collections.IEnumerable items)
                    foreach (var o in items.OfType<Dictionary<string, object>>())
                    {
                        string id = o.TryGetValue("id", out var i) ? i as string : null;
                        if (!EyeCategories.Is(id) || !o.TryGetValue("when", out var w) || !DateTime.TryParse(w as string, CultureInfo.InvariantCulture, DateTimeStyles.None, out var when)) continue;
                        var r = new EyeCheckResult { Id = id, When = when, Pass = o.TryGetValue("pass", out var p) && p is bool pb && pb, Enough = !(o.TryGetValue("enough", out var en) && en is bool eb && !eb) };
                        if (o.TryGetValue("lines", out var ls) && ls is System.Collections.IEnumerable lines)
                            foreach (var l in lines.OfType<Dictionary<string, object>>())
                                r.Lines.Add(new EyeCheckLine { Text = l.TryGetValue("text", out var t) ? t as string ?? "" : "", Pass = l.TryGetValue("pass", out var lp) && lp is bool lb && lb });
                        r.Hint = o.TryGetValue("hint", out var h) ? h as string ?? "" : "";
                        list.Add(r);
                    }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ArgumentException || e is InvalidOperationException) { }
            return list;
        }

        /// <summary>Adds results (oldest first in the file) and writes it; keeps the newest <see cref="KeepPer"/> per category. Null when saved, else why not.</summary>
        public static string Append(string path, IEnumerable<EyeCheckResult> results)
        {
            var all = Load(path); all.AddRange(results);
            var keep = all.GroupBy(r => r.Id).SelectMany(g => g.OrderBy(r => r.When).Skip(Math.Max(0, g.Count() - KeepPer))).OrderBy(r => r.When).ToList();
            var root = new Dictionary<string, object>
            {
                ["results"] = keep.Select(r => new Dictionary<string, object>
                {
                    ["id"] = r.Id, ["when"] = r.When.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture), ["pass"] = r.Pass, ["enough"] = r.Enough, ["hint"] = r.Hint,
                    ["lines"] = r.Lines.Select(l => new Dictionary<string, object> { ["text"] = l.Text, ["pass"] = l.Pass }).ToList(),
                }).ToList(),
            };
            try { File.WriteAllText(path, new JavaScriptSerializer().Serialize(root), new UTF8Encoding(false)); return null; }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { return e.Message; }
        }

        /// <summary>The newest result of each category.</summary>
        public static Dictionary<string, EyeCheckResult> Latest(IEnumerable<EyeCheckResult> history) =>
            history.GroupBy(r => r.Id).ToDictionary(g => g.Key, g => g.OrderBy(r => r.When).Last());

        /// <summary>How the newest result compares with the one before it: "better", "worse", "same" or "" without two. Pass beats fail; otherwise the number of passing lines.</summary>
        public static string Trend(IEnumerable<EyeCheckResult> history, string id)
        {
            var h = history.Where(r => r.Id == id && r.Enough).OrderBy(r => r.When).ToList();
            if (h.Count < 2) return "";
            var a = h[h.Count - 2]; var b = h[h.Count - 1];
            int sa = (a.Pass ? 100 : 0) + a.Lines.Count(l => l.Pass), sb = (b.Pass ? 100 : 0) + b.Lines.Count(l => l.Pass);
            return sb > sa ? "better than last time" : sb < sa ? "worse than last time" : "same as last time";
        }
    }
}
