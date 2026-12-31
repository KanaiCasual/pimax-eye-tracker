using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Web.Script.Serialization;
using DreamAirEye.Backend;
using DreamAirEye.Eye;

// The eye engine's calibration sections (EyeSections): calibration.json's new keys, the openness curve, squint and wide scaling and the
// squint floor, the wink guard in the post-processing, the sections' scripts and measurements on synthetic data, Recentre and Set
// wide neutral through a running engine, the wink fix on the user's own recording, and Delete model and recordings.
static partial class Program
{
    static EyeRaw SR(double open, double squint = 0, double wide = 0, double yaw = 0, double pitch = 0) =>
        new EyeRaw { Present = true, Open = (float)open, Squint = (float)squint, Wide = (float)wide, YawDeg = (float)yaw, PitchDeg = (float)pitch, LogVar = -5 };

    static EyePred CP(EyeCalibration cal, double open) { var p = EP(0, open: open); p.Cal = cal; return p; }

    // ------------------------------------------------------------------ calibration.json

    static void EyeSectionsCalibrationFile()
    {
        string dir = Path.Combine(sandbox, "eye-sections-cal"); Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "calibration.json");
        File.WriteAllText(path, "{\"left\": {\"A\": [[1, 0, 2], [0, 1, -1]], \"open_ref\": 0.9, \"closed_ref\": 0.1, \"custom_eye\": [1, 2]}, \"right\": {\"open_ref\": 1.0}, \"from_python\": {\"k\": \"v\"}}");
        var c = EyeCalibration.Load(path);
        Check(c.Eyes[0].A[2] == 2 && c.Eyes[0].OpenRef == 0.9 && double.IsNaN(c.Eyes[0].HalfRef) && c.Eyes[0].WinkDip == null && double.IsNaN(c.BlinkPairMs)
              && c.WinkOpenAbove == EyePost.WinkOpenAboveDefault && c.Done("lids") == null,
              "the original's calibration.json reads as before; nothing measured yet (no half point, no wink dip, the config's blinks)");
        var l = c.Eyes[0]; var r = c.Eyes[1];
        l.HalfRef = 0.3; l.OffsetYaw = 1.25; l.OffsetPitch = -0.5; l.WinkDip = new[] { 0.02, 0.05, 0.1, 0.4, 0.62 };
        l.BlinkCloseBelow = 0.42; l.BlinkDrop = 0.24; l.SquintMax = 0.9; l.WideMax = 0.8; l.SquintOpen = 0.2; l.SquintNeutral = 0.05; l.WideNeutral = 0.12;
        r.WinkDip = new[] { 0.0, 0.0, 0.05, 0.3, 0.5 };
        c.BlinkPairMs = 240; c.BlinkOtherOpen = 0.47; c.WinkOtherOpen = 0.75;
        c.MarkDone("lids", new DateTime(2026, 12, 12, 9, 30, 5));
        c.Save(path);
        var b = EyeCalibration.Load(path);
        var bl = b.Eyes[0];
        Check(bl.HalfRef == 0.3 && bl.OffsetYaw == 1.25 && bl.OffsetPitch == -0.5 && bl.WinkDip.SequenceEqual(l.WinkDip) && b.Eyes[1].WinkDip.SequenceEqual(r.WinkDip)
              && bl.BlinkCloseBelow == 0.42 && bl.BlinkDrop == 0.24 && bl.SquintMax == 0.9 && bl.WideMax == 0.8 && bl.SquintOpen == 0.2 && bl.SquintNeutral == 0.05 && bl.WideNeutral == 0.12
              && b.BlinkPairMs == 240 && b.BlinkOtherOpen == 0.47 && b.WinkOtherOpen == 0.75 && b.Done("lids") == new DateTime(2026, 12, 12, 9, 30, 5),
              "every section's key saves and reads back exactly, with when the section was done");
        var root = (Dictionary<string, object>)new JavaScriptSerializer().DeserializeObject(File.ReadAllText(path));
        Check(root.ContainsKey("from_python") && ((Dictionary<string, object>)root["left"]).ContainsKey("custom_eye") && !((Dictionary<string, object>)root["right"]).ContainsKey("half_ref"),
              "keys the app does not know are kept (top level and per eye); unmeasured keys are not written");
        Check(Math.Abs(EyeCalibration.Load(path).WinkOpenAbove - (0.52 + 0.72) / 2) < 1e-9, "the wink guard's start level sits between the blinks' trailing eye (0.47 + 0.05) and the winks' open eye (0.75 − 0.03)");
        c.BlinkOtherOpen = 0.8; c.WinkOtherOpen = 0.6;
        Check(Math.Abs(c.WinkOpenAbove - 0.85) < 1e-9, "when blinks and winks overlap, blinks win (the guard starts only above the blinks' trailing eye)");

        // the openness curve
        Check(Math.Abs(l.Map(0.1)) < 1e-12 && Math.Abs(l.Map(0.3) - 0.5) < 1e-12 && Math.Abs(l.Map(0.9) - 1) < 1e-12 && Math.Abs(l.Map(0.2) - 0.25) < 1e-12 && Math.Abs(l.Map(0.6) - 0.75) < 1e-12,
              "three points: closed → 0, half-closed → 0.5, open → 1, straight between");
        var straight = new EyeCalibration.Eye { OpenRef = 0.9, ClosedRef = 0.1, HalfRef = 0.88 };
        Check(Math.Abs(straight.Map(0.5) - 0.5) < 1e-12, "a half point not between closed and open is ignored: live.py's straight line");
        var five = new EyeCalibration.Eye { ClosedRef = 0.05, QuarterRef = 0.15, HalfRef = 0.4, ThreeQuarterRef = 0.85, OpenRef = 0.97 };
        Check(Math.Abs(five.Map(0.05)) < 1e-12 && Math.Abs(five.Map(0.15) - 0.25) < 1e-12 && Math.Abs(five.Map(0.4) - 0.5) < 1e-12 && Math.Abs(five.Map(0.85) - 0.75) < 1e-12
              && Math.Abs(five.Map(0.97) - 1) < 1e-12 && Math.Abs(five.Map(0.625) - 0.625) < 1e-12 && Math.Abs(five.Map(1.03) - 1.125) < 1e-12 && five.Map(0.0) < 0,
              "five points (In-between eyelids): closed 0, a quarter, half, three-quarters, open 1, straight between and past the ends");
        var unordered = new EyeCalibration.Eye { ClosedRef = 0.05, QuarterRef = 0.5, HalfRef = 0.4, ThreeQuarterRef = 0.95, OpenRef = 0.97 };
        Check(Math.Abs(unordered.Map(0.5) - 0.25) < 1e-12 && Math.Abs(unordered.Map(0.97) - 1) < 1e-12 && Math.Abs(unordered.Map(0.735) - 0.625) < 1e-12,
              "a point reading under the one below it (half 0.4 under a quarter 0.5) or within 0.05 of open (three-quarters 0.95) is skipped; the curve still rises");
        l.QuarterRef = 0.18; l.ThreeQuarterRef = 0.6;
        c.Save(path);
        var q = EyeCalibration.Load(path).Eyes[0];
        Check(q.QuarterRef == 0.18 && q.ThreeQuarterRef == 0.6 && double.IsNaN(EyeCalibration.Load(path).Eyes[1].QuarterRef), "the in-between points save and read back (quarter_ref, three_quarter_ref); unmeasured stays unmeasured");
        l.QuarterRef = l.ThreeQuarterRef = double.NaN;

        // squint and wide scaling
        Check(EyeCalibration.Eye.Scale(0.12, 0.12, 0.8) == 0 && Math.Abs(EyeCalibration.Eye.Scale(0.8, 0.12, 0.8) - 1) < 1e-12 && Math.Abs(EyeCalibration.Eye.Scale(0.46, 0.12, 0.8) - 0.5) < 1e-12
              && EyeCalibration.Eye.Scale(0.05, 0.12, 0.8) == 0 && Math.Abs(EyeCalibration.Eye.Scale(0.56, 0.12, double.NaN) - 0.5) < 1e-12 && Math.Abs(EyeCalibration.Eye.Scale(0.3, 0, double.NaN) - 0.3) < 1e-12,
              "sent = max(0, (raw − neutral) / (most − neutral)), the most 1 when not measured; no neutral and no most: unchanged");

        // the squint floor
        var sc = new EyeCalibration();
        sc.Eyes[0].SquintOpen = 0.2; sc.Eyes[0].SquintMax = 1.0;
        var squinting = sc.Apply(0, SR(0.15, squint: 1)); var tight = sc.Apply(0, SR(0.02, squint: 1)); var light = sc.Apply(0, SR(0.15, squint: 0.2)); var none = new EyeCalibration().Apply(0, SR(0.15, squint: 1));
        Check(squinting.Open >= EyeCalibration.SquintFloorMin && Math.Abs(tight.Open - 0.02) < 1e-6 && Math.Abs(light.Open - 0.15) < 1e-6 && Math.Abs(none.Open - 0.15) < 1e-6,
              "a strong squint reading 0.15 open is floored at " + F2i(squinting.Open) + " (no blink latch); a tight close (0.02) stays shut; a light squint and an unmeasured eye are unchanged");
        var post = new EyePost(new EyeConfig());
        double t = 100, minSq = 1, minNo = 1;
        var nc = new EyeCalibration();
        var postNo = new EyePost(new EyeConfig());
        for (int i = 0; i < 120; i++)
        {
            t += 1 / 60.0;
            double o = i < 20 ? 1.0 : Math.Max(0.15, 1.0 - (i - 20) * 0.05), s = i < 20 ? 0 : Math.Min(1, (i - 20) * 0.06);
            minSq = Math.Min(minSq, post.Process(sc.Apply(0, SR(o, s)), sc.Apply(1, SR(1.0)), t).OpenL);
            minNo = Math.Min(minNo, postNo.Process(nc.Apply(0, SR(o, s)), nc.Apply(1, SR(1.0)), t).OpenL);
        }
        Check(minSq >= 0.5 && minNo == 0, "squinting (openness to 0.15, squint to 1): the avatar's eye stays " + F2i(minSq) + " open at least; without the squint section it shut");

        // the gaze offset
        var gp = b.Apply(0, SR(1.0, yaw: 3, pitch: 1));
        Check(Math.Abs(gp.Yaw - (3 + 2 + 1.25)) < 1e-6 && Math.Abs(gp.Pitch - (1 - 1 - 0.5)) < 1e-6, "Recentre's offset adds after the affine");

        // a quick calibration afterwards: the gaze and (only without the eyelid section) the eyelid range; the sections stay
        var fit = new EyeCalibration();
        fit.Eyes[0].A = new double[] { 1.1, 0, 3, 0, 0.9, -2 }; fit.Eyes[0].OpenRef = 0.95; fit.Eyes[0].ClosedRef = 0.05;
        var merged = b.Clone(); merged.TakeQuick(fit);
        var fresh = new EyeCalibration(); fresh.TakeQuick(fit);
        Check(merged.Eyes[0].A.SequenceEqual(fit.Eyes[0].A) && merged.Eyes[0].OffsetYaw == 0 && merged.Eyes[0].OpenRef == 0.9 && merged.Eyes[0].HalfRef == 0.3 && merged.Eyes[0].WinkDip != null
              && merged.BlinkPairMs == 240 && fresh.Eyes[0].OpenRef == 0.95 && fresh.Eyes[0].ClosedRef == 0.05,
              "a quick calibration takes the new gaze fit (the recentre offset back to 0), keeps the eyelid section's three points, the winks and the blinks; without the eyelid section it sets the eyelid range as before");
    }

    // ------------------------------------------------------------------ the wink guard (EyePost, independent mode)

    static void EyeSectionsWinkGuard()
    {
        var cal = new EyeCalibration();
        cal.Eyes[0].WinkDip = new[] { 0.05, 0.05, 0.1, 0.5, 0.8 }; cal.Eyes[1].WinkDip = new[] { 0.05, 0.05, 0.1, 0.5, 0.8 };
        // the user's right wink: the right eye shuts in two frames; the left dips to 0.25 four frames later and takes 0.3 s to come back
        double[] dip = { 0.4, 0.25, 0.3, 0.37, 0.44, 0.5, 0.6, 0.7, 0.75, 0.83, 0.88, 0.9 };
        double LeftAt(int i) => i >= 34 && i < 34 + dip.Length ? dip[i - 34] : 0.97;
        double RightAt(int i) => i < 30 ? 1.0 : i == 30 ? 0.6 : i < 210 ? 0.0 : 1.0;
        List<EyeOutput> Wink(EyeCalibration k) { var s = new EyeStream(new EyeConfig()); return s.Run(260, i => CP(k, LeftAt(i)), i => CP(k, RightAt(i))); }
        var before = Wink(null); var after = Wink(cal);
        double minBefore = before.Min(o => o.OpenL), minAfter = after.Min(o => o.OpenL);
        Check(minBefore == 0 && minAfter >= 0.9 && after.Skip(40).Take(150).All(o => o.OpenR == 0),
              "a right wink whose left eye dips to 0.25: without the wink calibration the left eye shut (lowest " + F2i(minBefore) + "), with it it stays " + F2i(minAfter) + "; the right eye shut throughout");

        // blinks still close both eyes: together, with the trailing eye a few frames late, during a held wink, and slowly
        var s1 = new EyeStream(new EyeConfig());
        var blink = s1.Run(80, i => CP(cal, i < 30 ? 0.97 : i == 30 ? 0.7 : i < 33 ? 0.4 : i < 40 ? 0.02 : 1.0), i => CP(cal, i < 30 ? 1.0 : i == 30 ? 0.5 : i < 40 ? 0.02 : 1.0));
        int shutL = blink.FindIndex(o => o.OpenL == 0), shutR = blink.FindIndex(o => o.OpenR == 0);
        Check(shutL > 0 && shutR > 0 && Math.Abs(shutL - shutR) <= 3, "a blink (the left eye 3 frames behind): both eyes shut, " + Math.Abs(shutL - shutR) + " frames apart");
        var s2 = new EyeStream(new EyeConfig());
        var inWink = s2.Run(160, i => CP(cal, i >= 100 && i < 110 ? 0.02 : 0.97), i => CP(cal, i < 30 ? 1.0 : 0.03));
        Check(inWink.Skip(102).Take(6).All(o => o.OpenL == 0) && inWink.Skip(40).Take(55).All(o => o.OpenL > 0.9), "a blink of the open eye during a held wink (to 0.02, beyond its wink dip) shuts it");
        var s3 = new EyeStream(new EyeConfig());
        var slow = s3.Run(260, i => CP(cal, Math.Max(0, 1 - Math.Max(0, i - 20) / 120.0)), i => CP(cal, Math.Max(0, 1 - Math.Max(0, i - 20) / 120.0)));
        int slowL = slow.FindIndex(o => o.OpenL == 0), slowR = slow.FindIndex(o => o.OpenR == 0);
        Check(slowL > 0 && slowR > 0 && Math.Abs(slowL - slowR) <= 2, "a slow blink of both eyes: both shut together (frames " + slowL + ", " + slowR + ")");
    }

    // ------------------------------------------------------------------ measuring, on synthetic sections

    /// <summary>A section's samples at 60 Hz from per-step functions (time into the step → left, right).</summary>
    static List<EyeSectionSample> SynthSection(IList<EyeStep> steps, Func<int, double, (EyeRaw L, EyeRaw R)> at, double t0 = 100)
    {
        var list = new List<EyeSectionSample>();
        double t = t0;
        for (int k = 0; k < steps.Count; k++)
        {
            if (steps[k].Wait) continue;
            for (double u = 0; u < steps[k].Duration; u += 1 / 60.0)
            {
                var (l, r) = at(k, u);
                list.Add(new EyeSectionSample { T = t + u, Step = k, Phase = steps[k].Phase, Settle = u < steps[k].Settle, L = l, R = r });
            }
            t += steps[k].Duration;
        }
        return list;
    }

    static void EyeSectionsMeasure()
    {
        var rc = new EyeRecorderSettings();
        // relaxed and blinking: the lid holds, the blinks; measured through the in-between eyelids and the blinks
        var relSteps = EyeSections.Steps(EyeSections.Relaxed, rc);
        var relPhases = relSteps.Select(x => x.Phase).Distinct().ToList();
        Check(relSteps[0].Wait && relSteps.Last().Phase == "done" && new[] { "open_relaxed", "closed", "half_closed", "lid_25", "lid_75", "look_up_open", "look_down_open", "blink_natural", "slow_blink" }.All(relPhases.Contains) && !relPhases.Contains("grid_check")
              && !relPhases.Any(ph => ph.StartsWith("wink") || ph == "squint" || ph == "wide" || ph.StartsWith("brow")) && relSteps.Where(x => x.Phase == "half_closed").All(x => x.OpennessL == 0.5 && x.OpennessR == 0.5)
              && relSteps.Where(x => x.Phase == "closed").All(x => x.OpennessL == 0 && x.OpennessR == 0),
              "Relaxed and blinking: a pause, the relaxed, closed, in-between, up and down holds and the blinks, labelled as the recording's");
        double Lv(string ph, int e) => ph == "open_relaxed" ? (e == 0 ? 0.93 : 0.97) : ph == "closed" ? (e == 0 ? 0.06 : 0.02) : ph == "half_closed" ? (e == 0 ? 0.41 : 0.55)
            : ph == "lid_75" ? (e == 0 ? 0.7 : 0.8) : ph == "lid_25" ? (e == 0 ? 0.2 : 0.25) : 0.9;
        var cal = new EyeCalibration();
        var relaxed = SynthSection(relSteps, (k, u) => (SR(Lv(relSteps[k].Phase, 0)), SR(Lv(relSteps[k].Phase, 1))));
        bool ok = EyeSections.Measure(EyeSections.Relaxed, relaxed, cal, out string text);
        Check(ok && Math.Abs(cal.Eyes[0].OpenRef - 0.93) < 1e-6 && Math.Abs(cal.Eyes[0].ClosedRef - 0.06) < 1e-6 && Math.Abs(cal.Eyes[0].HalfRef - 0.41) < 1e-6 && Math.Abs(cal.Eyes[1].HalfRef - 0.55) < 1e-6
              && Math.Abs(cal.Eyes[1].Map(0.55) - 0.5) < 1e-6, "per eye the relaxed, closed and half-closed readings: " + text);
        var flat = SynthSection(relSteps, (k, u) => (SR(0.6), SR(Lv(relSteps[k].Phase, 1))));
        var untouched = new EyeCalibration();
        Check(!EyeSections.Measure(EyeSections.Relaxed, flat, untouched, out text) && untouched.Eyes[1].OpenRef == 1.0 && text.Contains("left eye read nearly the same"), "an eye that reads the same open and closed: nothing changes (" + text + ")");
        Check(!EyeSections.Measure(EyeSections.Relaxed, relaxed.Take(30).ToList(), new EyeCalibration(), out text) && text.Contains("Not enough"), "too few frames: nothing changes");
        Check(!EyeSections.Measure(EyeSections.GazeMap, relaxed, new EyeCalibration(), out text) && text.Contains("kept for training"), "a category that measures nothing is only kept for training (" + text + ")");

        // winks: the user's pattern (the open eye dips to 0.35 just after the other shuts)
        var winkSteps = EyeSections.Steps(EyeSections.Winks, rc);
        Check(winkSteps.Count(s => s.Phase == "wink_left") == 6 && winkSteps.Count(s => s.Phase == "wink_right") == 6 && winkSteps.Count(s => s.Phase == "wink_left_tilt") == 2
              && winkSteps.Where(s => s.Phase == "wink_left").All(s => s.OpennessL == 0 && s.OpennessR == 1 && Math.Abs(s.Duration - (rc.WinkSettleS + rc.WinkStepS)) < 1e-9) && winkSteps.All(s => s.Phase != "grid_check"),
              "Winks: six per eye (two at the centre, one at each hard look), two more per eye with the head tilted, each held as long as the recording's, and no check dots");
        (EyeRaw, EyeRaw) WinkAt(int k, double u)
        {
            string ph = winkSteps[k].Phase;
            if (ph != "wink_left" && ph != "wink_right") return (SR(0.98), SR(0.98));
            double shut = u < 1.0 ? 0.98 : u < 1.017 ? 0.5 : 0.02;
            double d = u - 1.07, open = d < 0 ? 0.98 : d < 0.13 ? 0.35 : d < 0.43 ? 0.35 + (0.95 - 0.35) * (d - 0.13) / 0.3 : 0.97;
            return ph == "wink_left" ? (SR(shut), SR(open)) : (SR(open), SR(shut));
        }
        var winks = SynthSection(winkSteps, WinkAt);
        ok = EyeSections.MeasureWinks(winks, cal, out text);
        double floorR = cal.WinkFloor(1, 1.0), floorL = cal.WinkFloor(0, 1.0);
        Check(ok && Math.Abs(cal.Eyes[1].WinkDip[4] - (0.97 - 0.35 + EyeSections.WinkDipMargin)) < 1e-6 && cal.Eyes[0].WinkDip[4] > 0.6 && cal.Eyes[1].WinkDip.Zip(cal.Eyes[1].WinkDip.Skip(1), (a, b) => b >= a).All(x => x)
              && floorR < cal.Eyes[1].Map(0.35) && Math.Abs(cal.WinkOtherOpen - Math.Min(cal.Eyes[0].Map(0.98f), cal.Eyes[1].Map(0.98f))) < 1e-6,
              "each eye's dip while the other winks (never falling with closure), so 0.35 counts as open (floor " + F2i(floorR) + " right, " + F2i(floorL) + " left): " + text);
        var both = SynthSection(winkSteps, (k, u) => winkSteps[k].Phase.StartsWith("wink") && u > 1 ? (SR(0.02), SR(0.02)) : (SR(0.98), SR(0.98)));
        Check(!EyeSections.MeasureWinks(both, new EyeCalibration(), out text) && text.Contains("read closed too"), "both eyes shut during the winks: nothing changes (" + text + ")");

        // blinks: five natural blinks with the left eye 200 ms behind the right (the user's), then two slow blinks
        var blinkSteps = relSteps;
        Check(blinkSteps.Count(s => s.Phase == "blink_natural") == 3 && blinkSteps.Where(s => s.Phase == "blink_natural").All(s => s.Duration - s.Settle >= rc.BlinkNaturalS - 1e-9) && blinkSteps.Count(s => s.Phase == "slow_blink") == 1,
              "Relaxed and blinking: normal blinking at the centre and at both sides, and a slow blink");
        (EyeRaw, EyeRaw) BlinkAt(int k, double u)
        {
            if (blinkSteps[k].Phase == "slow_blink") { double f = Math.Max(0, Math.Min(1, (u - 3) / rc.RampSeconds)); double o = f < 0.5 ? 1 - 2 * f : 2 * f - 1; return (SR(Math.Max(0.04, o)), SR(Math.Max(0.04, o))); }
            if (blinkSteps[k].Phase != "blink_natural" || u < 3.2) return (SR(0.98), SR(0.98));
            // the right eye blinks every 1.5 s from 3.5 s; the left has sunk slowly to 0.45 over the 0.3 s before and shuts 0.2 s after the right
            double p = (u - 3.5 + 1.5) % 1.5; if (p > 1.2) p -= 1.5;
            double r = p < 0 ? 0.98 : p < 0.017 ? 0.6 : p < 0.034 ? 0.25 : p < 0.25 ? 0.05 : 0.98;
            double l = p < 0 ? 0.98 - 0.53 * (p + 0.3) / 0.3 : p < 0.2 ? 0.45 : p < 0.26 ? 0.08 : 0.98;
            return (SR(l), SR(r));
        }
        var blinks = SynthSection(blinkSteps, BlinkAt);
        ok = EyeSections.MeasureBlinks(blinks, cal, out text);
        Check(ok && cal.BlinkPairMs > 180 && cal.BlinkPairMs < 260 && cal.Eyes[0].BlinkCloseBelow >= EyeSections.CloseBelowMin && cal.Eyes[0].BlinkCloseBelow <= LidFilter.CloseBelowMax && Math.Abs(cal.BlinkOtherOpen - cal.Eyes[0].Map(0.45f)) < 0.01,
              "the pairing window from the gap between the eyes (" + Math.Round(cal.BlinkPairMs) + " ms), the thresholds per eye, the trailing eye's level (" + F2i(cal.BlinkOtherOpen) + "): " + text);
        var natural = blinks.Where(x => x.Phase == "blink_natural").ToList();
        var s = new EyeStream(new EyeConfig());
        var outB = natural.Select(x => s.Step(cal.Apply(0, x.L), cal.Apply(1, x.R))).ToList();
        var sDef = new EyeStream(new EyeConfig());
        var outDef = natural.Select(x => sDef.Step(new EyeCalibration().Apply(0, x.L), new EyeCalibration().Apply(1, x.R))).ToList();
        int Starts(List<EyeOutput> o, bool left) => Enumerable.Range(1, o.Count - 1).Count(i => (left ? o[i].OpenL : o[i].OpenR) == 0 && (left ? o[i - 1].OpenL : o[i - 1].OpenR) != 0);
        Check(Starts(outB, true) >= 5 && Starts(outB, true) == Starts(outB, false) && Starts(outB, true) == Starts(outDef, true), "with the user's blink timing every blink still shuts both eyes (" + Starts(outB, true) + " and " + Starts(outB, false) + ")");
        Check(!EyeSections.MeasureBlinks(blinks.Where(x => x.T < blinks.First(y => y.Phase == "blink_natural").T + 5).ToList(), new EyeCalibration(), out text) && text.StartsWith("Only "), "fewer than three blinks: nothing changes (" + text + ")");

        // a lid lowered slowly and held half-way, with a calibration from before the cap (close_below 0.53): it shows as it is; a fast blink still shuts
        var old = new EyeCalibration();
        for (int e = 0; e < 2; e++) { old.Eyes[e].BlinkCloseBelow = 0.53; old.Eyes[e].BlinkDrop = 0.3; }
        var sh = new EyeStream(new EyeConfig());
        double Lower(int i) => i < 120 ? 1 - 0.55 * i / 120.0 : 0.45;
        var slow = sh.Run(180, i => old.Apply(0, SR(Lower(i))), i => old.Apply(1, SR(Lower(i))));
        double held = slow.Skip(135).Min(o => Math.Min(o.OpenL, o.OpenR));
        double[] blink = { 1, 0.6, 0.2, 0.1, 0.2, 0.6 };
        double Blink(int i) => i >= 40 && i < 40 + blink.Length ? blink[i - 40] : 1;
        var fast = sh.Run(90, i => old.Apply(0, SR(Blink(i))), i => old.Apply(1, SR(Blink(i))));
        Check(!slow.Any(o => o.OpenL == 0 || o.OpenR == 0) && held > 0.4 && held < 0.5 && fast.Any(o => o.OpenL == 0 && o.OpenR == 0),
              "a lid lowered slowly over 2 s and held at 0.45 shows about half open (lowest " + F2i(held) + "), even with an old close_below of 0.53; a fast blink still shuts both eyes");

        // squint and wide, each its own category
        var sqSteps = EyeSections.Steps(EyeSections.Squint, rc);
        var sqw = SynthSection(sqSteps, (k, u) => sqSteps[k].Phase == "squint" ? (SR(0.2, squint: 0.85), SR(0.25, squint: 0.9)) : (SR(0.98), SR(0.98)));
        ok = EyeSections.Measure(EyeSections.Squint, sqw, cal, out text);
        var sqTargets = sqSteps.Where(x => x.Phase == "squint" && x.Target.HasValue).Select(x => (x.Target.Value.Yaw, x.Target.Value.Pitch)).ToList();
        Check(ok && Math.Abs(cal.Eyes[0].SquintMax - 0.85) < 1e-6 && Math.Abs(cal.Eyes[1].SquintOpen - 0.25) < 1e-6
              && sqSteps.Where(x => x.Phase == "squint").All(x => x.OpennessL == 0.6 && x.OpennessR == 0.6 && x.GazeValidL == 1 && x.GazeValidR == 1 && x.Squint == 1),
              "squint at its most and the openness while squinting, per eye: " + text);
        Check(EyeProtocol.SquintWideTargets(rc).All(t => sqTargets.Contains((t.Yaw, t.Pitch))) && sqTargets.Count >= 13 && sqSteps.All(x => x.Phase != "grid_check"),
              "the squint category squints at the centre and each edge of the grid and at the other spots, no check dots");
        var wdSteps = EyeSections.Steps(EyeSections.Wide, rc);
        var wdSamples = SynthSection(wdSteps, (k, u) => wdSteps[k].Phase == "wide" ? (SR(1, wide: 0.7), SR(1, wide: 0.75)) : (SR(0.98), SR(0.98)));
        ok = EyeSections.Measure(EyeSections.Wide, wdSamples, cal, out text);
        var wdTargets = wdSteps.Where(x => x.Phase == "wide" && x.Target.HasValue).Select(x => (x.Target.Value.Yaw, x.Target.Value.Pitch)).ToList();
        Check(ok && Math.Abs(cal.Eyes[0].WideMax - 0.7) < 1e-6 && Math.Abs(cal.Eyes[1].WideMax - 0.75) < 1e-6 && EyeProtocol.SquintWideTargets(rc).All(t => wdTargets.Contains((t.Yaw, t.Pitch))),
              "wide at its most, per eye, widening at the centre and each edge of the grid: " + text);
        var still = SynthSection(sqSteps, (k, u) => (SR(0.98), SR(0.98)));
        Check(!EyeSections.Measure(EyeSections.Squint, still, new EyeCalibration(), out text) && text.Contains("barely moved")
              && !EyeSections.Measure(EyeSections.Wide, SynthSection(wdSteps, (k, u) => (SR(0.98), SR(0.98))), new EyeCalibration(), out text) && text.Contains("barely moved"), "no squint or wide seen: nothing changes (" + text + ")");
    }

    sealed class ToneLog : IEyeCues
    {
        public readonly List<int> Hz = new List<int>();
        public void Say(string text) { }
        public void Beep(int hz, int ms) { lock (Hz) Hz.Add(hz); }
        public void Tone(int hz) { lock (Hz) Hz.Add(hz); }
        public bool Speaking { get; set; }
    }

    /// <summary>In-between eyelids: its steps and eyelid picture, the guided slow blink's tone, the measure into the five-point curve, the picture rendered.</summary>
    static void EyeSectionsLidLevels()
    {
        var rc = new EyeRecorderSettings();
        var steps = EyeSections.Steps(EyeSections.Relaxed, rc);
        var holds = steps.Where(x => x.Kind == "eyelid" && !double.IsNaN(x.OpennessL)).ToList();
        var inBetween = holds.Where(x => x.OpennessL > 0 && x.OpennessL < 1).ToList();
        Check(EyeSections.Ids[5] == EyeSections.Relaxed && EyeSections.Name(EyeSections.Relaxed) == "Relaxed and blinking"
              && inBetween.Select(x => x.OpennessL).OrderBy(v => v).SequenceEqual(new[] { 0.25, 0.5, 0.5, 0.75 }) && holds.All(x => x.OpennessR == x.OpennessL)
              && inBetween.All(x => x.LidGuide) && steps.Count(x => x.Phase == "slow_blink" && x.LidGuide) == 1,
              "Relaxed and blinking, sixth in the list: a quarter, two half and a three-quarters hold, each with the eyelid picture, and a guided slow blink ("
              + EyeProtocol.TotalSeconds(steps).ToString("0", CultureInfo.InvariantCulture) + " s)");
        var h75 = holds.First(x => x.Phase == "lid_75"); var h25 = holds.First(x => x.Phase == "lid_25");
        Check(h75.LabelsAt(4).GazeValidL == 1 && h25.LabelsAt(4).GazeValidL == 0 && EyeProtocol.GuideLevel(h25, 0) == 0.25 && EyeProtocol.GuideLevel(h75, 5) == 0.75
              && double.IsNaN(EyeProtocol.GuideLevel(holds.First(x => x.Phase == "open_relaxed"), 4)) && h75.Text.Contains("three-quarters open"),
              "a three-quarters hold keeps its gaze, a quarter hold has none; the picture shows the hold's level from the start (getting ready too); plain holds have no picture");

        // the guided slow blink: the picture follows the label, the tone falls while closing and rises while opening
        var ramp = steps.First(x => x.Phase == "slow_blink");
        var tones = new ToneLog();
        var beeped = new HashSet<string>();
        for (double ts = 0; ts < ramp.Duration; ts += 0.05) EyeProtocol.GuideTone(ramp, ts, tones);
        int n = tones.Hz.Count, low = tones.Hz.IndexOf(tones.Hz.Min());
        bool falls = Enumerable.Range(1, low).All(i => tones.Hz[i] <= tones.Hz[i - 1]), rises = Enumerable.Range(low + 1, n - low - 1).All(i => tones.Hz[i] >= tones.Hz[i - 1]);
        // the loop asks for the tone every 50 ms, from just after the start beep to the end
        Check(Math.Abs(n - (rc.RampSeconds - EyeProtocol.GuideStartS) / 0.05) <= 2 && tones.Hz[0] > EyeProtocol.GuideToneOpenHz - 60 && tones.Hz.Min() <= EyeProtocol.GuideToneShutHz + 40 && falls && rises
              && Math.Abs(EyeProtocol.GuideLevel(ramp, ramp.Settle + rc.RampSeconds / 4) - 0.5) < 1e-9 && EyeProtocol.GuideLevel(ramp, 0) == 1,
              "the slow blink's tone is asked for every 50 ms (" + n + " times), from " + tones.Hz[0] + " Hz open down to " + tones.Hz.Min() + " Hz shut and back up; the picture is half shut a quarter of the way in");

        // measured into the curve
        double Raw(string ph, int e) => ph == "open_relaxed" ? 0.97 : ph == "lid_75" ? (e == 0 ? 0.88 : 0.96) : ph == "half_closed" ? 0.55 : ph == "lid_25" ? 0.22 : ph == "closed" ? 0.03 : 0.9;
        var samples = SynthSection(steps, (k, u) => (SR(Raw(steps[k].Phase, 0)), SR(Raw(steps[k].Phase, 1))));
        var cal = new EyeCalibration();
        bool ok = EyeSections.MeasureLidLevels(samples, cal, out string text);
        var L = cal.Eyes[0]; var R = cal.Eyes[1];
        bool Near2(double a, double b) => Math.Abs(a - b) < 1e-6;
        Check(ok && Near2(L.OpenRef, 0.97) && Near2(L.ClosedRef, 0.03) && Near2(L.QuarterRef, 0.22) && Near2(L.HalfRef, 0.55) && Near2(L.ThreeQuarterRef, 0.88) && double.IsNaN(R.ThreeQuarterRef) && Near2(R.HalfRef, 0.55)
              && Math.Abs(L.Map(0.88f) - 0.75) < 1e-6 && Math.Abs(L.Map(0.22f) - 0.25) < 1e-6 && text.Contains("right three-quarters open"),
              "per eye open, three-quarters, half, a quarter and closed; the right eye's three-quarters (0.96, within 0.05 of open) is left out and named: " + text);
        var flat = SynthSection(steps, (k, u) => (SR(0.6), SR(Raw(steps[k].Phase, 1))));
        var before = new EyeCalibration();
        Check(!EyeSections.MeasureLidLevels(flat, before, out text) && text.Contains("nearly the same") && before.Eyes[0].OpenRef == 1.0, "open and closed reading the same: nothing changes (" + text + ")");
        Check(steps.Where(x => x.Phase == "half_closed").All(x => x.LidGuide), "the half-closed holds show the picture too");

        // the picture, as the headset draws it beside the prompt (HeadsetOverlays.DrawEyeText: a 300 px box at 30, 30 of the 1400 × 300 text)
        string dir = Path.Combine(Path.GetTempPath(), "dae-eye-ui");
        var face = new System.Windows.Media.Typeface("Segoe UI");
        System.Windows.Media.FormattedText Txt(string s, double size, System.Windows.Media.Brush b) =>
            new System.Windows.Media.FormattedText(s, CultureInfo.InvariantCulture, System.Windows.FlowDirection.LeftToRight, face, size, b, 1.0);
        var accent = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xBB, 0x86, 0xFC));
        var lit = new List<int>();
        foreach (var lv in new[] { 1.0, 0.75, 0.5, 0.25, 0.0 })
        {
            var vis = new System.Windows.Media.DrawingVisual();
            using (var dc = vis.RenderOpen())
            {
                dc.DrawRectangle(System.Windows.Media.Brushes.Black, null, new System.Windows.Rect(0, 0, 1400, 300));
                DreamAirEye.Views.LidGuidePicture.Draw(dc, new System.Windows.Rect(30, 30, 300, 240), lv, accent, (s, size) => Txt(s, size, System.Windows.Media.Brushes.White));
                var t = Txt(lv == 1.0 ? "Eyes relaxed and open. Look at the dot." : h75.Text, 40, System.Windows.Media.Brushes.White); t.MaxTextWidth = 1000; t.TextAlignment = System.Windows.TextAlignment.Center;
                dc.DrawText(t, new System.Windows.Point(360, 60));
            }
            var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap(1400, 300, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
            bmp.Render(vis);
            SavePng(bmp, Path.Combine(dir, "lid-guide-" + Math.Round(lv * 100) + ".png"));
            // how much of the opening's middle column is lid-coloured: grows as the level falls
            var px = new byte[1400 * 300 * 4]; bmp.CopyPixels(px, 1400 * 4, 0);
            var c = DreamAirEye.Views.LidGuidePicture.LidColour;
            int lid = 0; for (int y = 0; y < 300; y++) { int i = (y * 1400 + 180) * 4; if (px[i + 2] == c.R && px[i + 1] == c.G && px[i] == c.B) lid++; }
            lit.Add(lid);
        }
        Check(Enumerable.Range(1, lit.Count - 1).All(i => lit[i] > lit[i - 1]) && lit[0] == 0 && DreamAirEye.Views.LidGuidePicture.Words(0.5) == "50% open",
              "the picture's upper lid comes down as the level falls (lid rows in the middle column: " + string.Join(", ", lit) + "), \"50% open\" under it; " + Path.Combine(dir, "lid-guide-50.png"));
    }

    // ------------------------------------------------------------------ after training: the calibration redone from the saved sections

    /// <summary>A uniform grey JPEG (8 × 8) of <paramref name="level"/> 0..1: the stand-in model below reads its brightness back.</summary>
    static byte[] GreyJpeg(double level)
    {
        var px = Enumerable.Repeat((byte)Math.Round(level * 255), 64).ToArray();
        var enc = new System.Windows.Media.Imaging.JpegBitmapEncoder { QualityLevel = 100 };
        enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(System.Windows.Media.Imaging.BitmapSource.Create(8, 8, 96, 96, System.Windows.Media.PixelFormats.Gray8, null, px, 8)));
        using (var ms = new MemoryStream()) { enc.Save(ms); return ms.ToArray(); }
    }

    /// <summary>A section's saved recording as EyeSection keeps it: labels.csv, left.bin, right.bin, meta.json; each eye's image grey at its openness.</summary>
    static void WriteSectionRecording(string folder, string id, bool aborted, IList<EyeStep> steps, Func<string, int, double> open)
    {
        Directory.CreateDirectory(folder);
        var cache = new Dictionary<double, byte[]>();
        var csv = new List<string> { "frame_id,eye,byte_offset,byte_len,t_session,step_index,kind,phase,settle" };
        using (var l = File.Create(Path.Combine(folder, "left.bin")))
        using (var r = File.Create(Path.Combine(folder, "right.bin")))
        {
            long id0 = 0; double t = 0;
            for (int k = 0; k < steps.Count; k++)
            {
                if (steps[k].Wait) continue;
                for (double u = 0; u < steps[k].Duration; u += 1 / 60.0)
                    for (int e = 0; e < 2; e++)
                    {
                        double v = Math.Round(open(steps[k].Phase, e), 2);
                        if (!cache.TryGetValue(v, out var jpg)) cache[v] = jpg = GreyJpeg(v);
                        var bin = e == 0 ? l : r;
                        csv.Add(string.Join(",", id0++, e == 0 ? "left" : "right", bin.Position, jpg.Length, (t + u + e * 0.005).ToString("0.0000", CultureInfo.InvariantCulture),
                            k, steps[k].Kind, steps[k].Phase, u < steps[k].Settle ? "1" : "0"));
                        bin.Write(jpg, 0, jpg.Length);
                    }
                t += steps[k].Duration;
            }
        }
        File.WriteAllLines(Path.Combine(folder, "labels.csv"), csv);
        File.WriteAllText(Path.Combine(folder, "meta.json"), new JavaScriptSerializer().Serialize(new Dictionary<string, object>
        {
            ["section"] = id, ["category"] = id, ["aborted"] = aborted, ["topup"] = true, ["started"] = "2026-12-13T10:00:00", ["ended"] = "2026-12-13T10:03:00",
            ["steps"] = steps.Select(x => new Dictionary<string, object> { ["phase"] = x.Phase, ["category"] = EyeCategories.Of(x) }).ToList(),
        }));
    }

    static void EyeSectionsRedo()
    {
        var rc = new EyeRecorderSettings();
        string sessions = Path.Combine(sandbox, "eye-sections-redo", "sessions");
        if (Directory.Exists(sessions)) Directory.Delete(sessions, true);
        var steps = EyeSections.Steps(EyeSections.Relaxed, rc);
        // what the new model reads: left and right a little apart
        double New(string ph, int e) => (ph == "open_relaxed" ? 0.97 : ph == "lid_75" ? 0.8 : ph == "half_closed" ? 0.55 : ph == "lid_25" ? 0.25 : ph == "closed" ? 0.03 : 0.9) - e * 0.02;
        WriteSectionRecording(Path.Combine(sessions, "2026-12-13_10-00-00"), EyeSections.Relaxed, false, steps, New);
        WriteSectionRecording(Path.Combine(sessions, "2026-12-13_10-05-00"), EyeSections.Relaxed, true, steps, (ph, e) => 0.5); // newer, but stopped part way
        // the stand-in model: openness is the image's brightness; wide and squint a constant
        Func<GrayFrame, GrayFrame, EyeRaw[]> predict = (gl, gr) => new[] { gl, gr }.Select(g => SR(g.Pixels.Average(b => (double)b) / 255, squint: 0.12, wide: 0.08)).ToArray();

        // measured on the old model
        var cal = new EyeCalibration();
        foreach (var e in cal.Eyes) { e.OpenRef = 0.6; e.ClosedRef = 0.2; e.HalfRef = 0.4; e.WideNeutral = 0.3; e.SquintNeutral = 0.3; }
        cal.MarkDone(EyeSections.Relaxed, new DateTime(2026, 12, 13, 10, 0, 0));
        cal.MarkDone(EyeSections.Neutral, new DateTime(2026, 12, 13, 9, 0, 0));
        cal.MarkDone(EyeSections.Winks, new DateTime(2026, 12, 13, 9, 30, 0)); // run when keeping was a switch, and it was off: nothing saved
        cal.MarkDone(EyeSections.Wide, new DateTime(2026, 12, 13, 9, 40, 0));
        foreach (var e in cal.Eyes) e.WideMax = 0.35;
        string doneBefore = cal.Sections[EyeSections.Relaxed];
        string text = EyeRecalibration.Run(cal, sessions, predict);
        var L = cal.Eyes[0]; var R = cal.Eyes[1];
        bool Near3(double a, double b) => Math.Abs(a - b) < 0.006;
        Check(Near3(L.OpenRef, 0.97) && Near3(L.ThreeQuarterRef, 0.8) && Near3(L.HalfRef, 0.55) && Near3(L.QuarterRef, 0.25) && Near3(L.ClosedRef, 0.03) && Near3(R.OpenRef, 0.95) && Near3(R.ClosedRef, 0.01)
              && Near3(L.WideNeutral, 0.08) && Near3(R.SquintNeutral, 0.12) && cal.Sections[EyeSections.Relaxed] == doneBefore
              && cal.Eyes[0].WideMax == 0.35 && !text.Contains("Wide (") && text.StartsWith("Calibration redone for the new model from your saved recordings: Set wide neutral, Relaxed and blinking.") && text.Contains("Winks (its frames weren't kept)"),
              "after training, Relaxed and blinking is measured again on the new model from its newest complete recording (the newer stopped one is left out), the neutral from its relaxed hold; a section with no saved frames is named: " + text);
        Check(EyeRecalibration.Run(new EyeCalibration(), sessions, predict) == null, "no section ever done: nothing to redo, nothing said");
        var only = new EyeCalibration();
        only.Eyes[0].WideNeutral = only.Eyes[1].WideNeutral = 0.3;
        only.MarkDone(EyeSections.Neutral, new DateTime(2026, 12, 13, 9, 0, 0));
        double openBefore = only.Eyes[0].OpenRef;
        text = EyeRecalibration.Run(only, sessions, predict);
        Check(Near3(only.Eyes[0].WideNeutral, 0.08) && Near3(only.Eyes[1].WideNeutral, 0.08) && only.Eyes[0].OpenRef == openBefore && text.EndsWith("Set wide neutral."),
              "Set wide neutral done but never the Relaxed section: the neutral still comes from the saved relaxed hold, the eyelids are left as they were: " + text);
    }

    // ------------------------------------------------------------------ the section script, and keeping its frames for training

    static void EyeSectionsScript()
    {
        var rc = new EyeRecorderSettings();
        string sessions = Path.Combine(sandbox, "eye-sections-keep", "sessions");
        var cues = new FakeCues();
        var sec = new EyeSection(EyeSections.Relaxed, rc, cues, sessions, 62.5);
        double t0 = 500;
        var p = sec.Advance(t0);
        sec.Feed(new[] { SR(0.9), SR(0.9) }, t0 + 1);
        sec.OnFrame(0, 1, t0 + 1, new byte[] { 0xFF, 0xD8, 1, 0xFF, 0xD9 });
        var p2 = sec.Advance(t0 + 20);
        Check(sec.Waiting && p2.Inputs.Contains(EyeProtocol.ContinueLine) && !p2.HasDot && sec.Samples.Count == 0 && cues.Log.Any(l => l.What.StartsWith("say:Quick training: relaxed and blinking")),
              "it opens on a pause (Enter or A) for as long as it takes; nothing is measured or kept meanwhile");
        sec.Continue();
        double start = t0 + 25;
        sec.Advance(start);
        var steps = sec.Script;
        double t = start; long seq = 10; bool dotShown = false;
        for (int k = 1; k < steps.Count; t += steps[k].Duration, k++)
            for (double u = 0; u < steps[k].Duration; u += 1 / 60.0)
            {
                double now = t + u;
                if (Math.Abs(u * 20 - Math.Round(u * 20)) < 0.01) { var pr = sec.Advance(now); dotShown |= pr.HasDot && pr.Yaw == 0 && pr.Pitch == 0; }
                string ph = steps[k].Phase;
                double o = ph == "closed" ? 0.03 : ph == "half_closed" ? 0.5 : 0.96;
                sec.Feed(new[] { SR(o), SR(o) }, now);
                seq++;
                sec.OnFrame(0, seq, now, new byte[] { 0xFF, 0xD8, (byte)seq, 0xFF, 0xD9 });
                sec.OnFrame(1, seq, now, new byte[] { 0xFF, 0xD8, (byte)seq, 0xFF, 0xD9 });
            }
        var done = sec.Advance(start + steps.Skip(1).Sum(x => x.Duration) + 0.1);
        bool fin = false; string kept = null;
        sec.Finished += (aborted, reason, k) => { fin = !aborted; kept = k; };
        sec.End(false, null);
        var cal = new EyeCalibration();
        bool ok = EyeSections.Measure(EyeSections.Relaxed, sec.Samples, cal, out string text);
        Check(done.Done && fin && dotShown && ok && Math.Abs(cal.Eyes[0].OpenRef - 0.96) < 1e-6 && Math.Abs(cal.Eyes[1].HalfRef - 0.5) < 1e-6,
              "the centre dot, the holds in order, then done; the engine's raw output per step gives the references: " + text);
        Check(cues.Log.Count(l => l.What == "beep:520/120") >= 5 && cues.Log.Count(l => l.What == "beep:990/180") >= 5 && cues.Log.Any(l => l.What == "say:Gently close both eyes."),
              "voice and the start and end beeps of the holds, as the recording's");
        var folder = Directory.GetDirectories(sessions).Single();
        var rows = File.ReadAllLines(Path.Combine(folder, "labels.csv")).Skip(1).Select(l => l.Split(',')).ToList();
        var meta = ReadJson(Path.Combine(folder, "meta.json"));
        var phases = rows.Select(r => r[8]).Distinct().ToList();
        Check(kept.Contains("Kept for training") && new[] { "open_relaxed", "closed", "half_closed", "blink_natural" }.All(phases.Contains) && rows.Count > 600 && (string)meta["section"] == "relaxed" && (string)meta["category"] == "relaxed" && Dbl(meta["ipd_mm"]) == 62.5
              && rows.Where(r => r[8] == "half_closed" && r[9] == "0").All(r => r[16] == "0.5" && r[17] == "0.5") && File.Exists(Path.Combine(folder, "left.bin")),
              "kept for training: the frames as a session in the original's format, labelled with the steps' phases and openness (" + rows.Count + " rows" + kept + ")");

        var sec2 = new EyeSection(EyeSections.Winks, rc, null);
        sec2.Advance(10); sec2.Continue(); sec2.Advance(11);
        string kept2 = null; bool aborted2 = false;
        sec2.Finished += (a, r, k) => { aborted2 = a; kept2 = k; };
        sec2.End(true, "stopped in the app");
        Check(aborted2 && kept2 == "" && !sec2.Keeping, "without keeping: no session; stopping early says so");

        // stopped part way while keeping: its frames go, so it is never trained on
        var sec3 = new EyeSection(EyeSections.Relaxed, rc, null, sessions, 62.5);
        sec3.Advance(600); sec3.Continue(); sec3.Advance(601);
        for (int i = 0; i < 120; i++) { sec3.Advance(601 + i / 60.0); sec3.OnFrame(0, 1000 + i, 601 + i / 60.0, new byte[] { 0xFF, 0xD8, 1, 0xFF, 0xD9 }); sec3.OnFrame(1, 1000 + i, 601 + i / 60.0, new byte[] { 0xFF, 0xD8, 1, 0xFF, 0xD9 }); }
        string kept3 = null; sec3.Finished += (a, r, k) => kept3 = k;
        sec3.End(true, "stopped in the app");
        Check(Directory.GetDirectories(sessions).Length == 1 && kept3 == " It didn't finish, so its frames were not kept.",
              "a section stopped part way: its frames are deleted, never trained on (" + kept3.Trim() + ")");
    }

    // ------------------------------------------------------------------ Recentre and Set wide neutral, through a running engine

    static void EyeSectionsQuickMeasures()
    {
        const double ipd = 63.0;
        // the offset math, on fed frames
        var cal = new EyeCalibration();
        cal.Eyes[0].A[2] = 1.0;
        var qm = new EyeQuickMeasure(EyeSections.Recentre, cal, ipd, -2.5, null);
        qm.Advance(10);
        var pr = qm.Advance(10 + EyeQuickMeasure.RecentreCountdownS); // the dot, after the countdown
        for (double u = 0; u <= 6.5; u += 1 / 60.0) qm.Feed(new[] { SR(0.95, yaw: 3, pitch: -2), SR(0.95, yaw: -1, pitch: 0.5) }, 10 + u);
        var target = cal.Clone();
        bool ok = qm.ApplyTo(target, out string text);
        var truthL = EyeGeometry.EyeGaze(0, 0, 0, ipd / 1000, EyeGeometry.DotDistanceM); var truthR = EyeGeometry.EyeGaze(0, 0, 1, ipd / 1000, EyeGeometry.DotDistanceM);
        target.Gaze(0, 3, -2, out double ly, out double lp); target.Gaze(1, -1, 0.5, out double ry, out double rp);
        Check(pr.HasDot && pr.Yaw == 0 && pr.Pitch == 0 && ok && Math.Abs(ly - truthL.Yaw) < 1e-9 && Math.Abs(lp - truthL.Pitch) < 1e-9 && Math.Abs(ry - truthR.Yaw) < 1e-9 && Math.Abs(rp - truthR.Pitch) < 1e-9
              && truthL.Yaw > 0.8 && truthR.Yaw < -0.8 && target.Eyes[0].A[2] == 1.0 && text.StartsWith("Recentred: left −3.1° +2.0°, right +0.1° −0.5°"),
              "Recentre: the centre dot; each eye's calibrated gaze moved onto the dot's direction from that eye (" + F1(truthL.Yaw) + "° and " + F1(truthR.Yaw) + "° at " + ipd + " mm), on top of the affine: " + text);
        var few = new EyeQuickMeasure(EyeSections.Recentre, new EyeCalibration(), ipd, -2.5, null);
        few.Advance(10);
        for (double u = 0; u <= 6.5; u += 1 / 60.0) few.Feed(new[] { SR(0.95, yaw: 3), u < 5.8 ? SR(0.95) : SR(0.1) }, 10 + u); // the right eye shuts for most of the measure
        var untouched = new EyeCalibration();
        Check(!few.ApplyTo(untouched, out text) && untouched.Eyes[1].OffsetYaw == 0 && text.Contains("right eye") && text.Contains("20 needed"), "too few usable frames: refused, nothing changed (" + text + ")");

        // the neutral
        var nq = new EyeQuickMeasure(EyeSections.Neutral, new EyeCalibration(), ipd, -2.5, null);
        var np = nq.Advance(20);
        for (double u = 0; u <= 1.5; u += 1 / 60.0) nq.Feed(new[] { SR(0.97, squint: 0.03, wide: 0.12), SR(0.96, squint: 0.02, wide: 0.09) }, 20 + u);
        var nc = new EyeCalibration(); nc.Eyes[0].WideMax = 0.82;
        ok = nq.ApplyTo(nc, out text);
        Check(!np.HasDot && np.Text.StartsWith("Relax your eyes") && ok && Math.Abs(nc.Eyes[0].WideNeutral - 0.12) < 1e-6 && Math.Abs(nc.Eyes[1].SquintNeutral - 0.02) < 1e-6
              && nc.Apply(0, SR(0.97, wide: 0.12)).Wide == 0 && Math.Abs(nc.Apply(0, SR(0.97, wide: 0.47)).Wide - 0.5) < 1e-6 && Math.Abs(nc.Apply(1, SR(0.97, wide: 0.545)).Wide - 0.5) < 1e-6
              && text == "Neutral set: wide L 0.12 R 0.09, squint L 0.03 R 0.02 (open L 0.97 R 0.96).",
              "Set wide neutral: text only; resting wide sends 0, and (raw − neutral) / (most − neutral) above it, the most 1 unless measured: " + text);
        string dir = Path.Combine(sandbox, "eye-sections-quick"); string path = Path.Combine(dir, "calibration.json");
        target.Save(path); var back = EyeCalibration.Load(path);
        nc.Save(path); var back2 = EyeCalibration.Load(path);
        Check(back.Eyes[0].OffsetYaw == target.Eyes[0].OffsetYaw && back.Eyes[1].OffsetPitch == target.Eyes[1].OffsetPitch && back2.Eyes[0].WideNeutral == nc.Eyes[0].WideNeutral && back2.Eyes[1].SquintNeutral == nc.Eyes[1].SquintNeutral,
              "both saved to calibration.json and read back exactly");

        // live: through a running engine (fake frames and model: left yaw 6°, right 2°, pitch −3°, squint 0.1, wide 0.05)
        var lf = new FakeFrames(); var rf = new FakeFrames();
        var sink = new CaptureSink();
        using (var engine = new EyeEngine(new EyeConfig { PairWaitMs = 5 }, new FakeModel(), lf, rf, new EyeCalibration(), new IEyeSink[] { sink }))
        {
            engine.Start();
            EyeOutput Pump(double seconds) { var end = EyeEngine.Now + seconds; while (EyeEngine.Now < end) { lf.Push(); rf.Push(); Thread.Sleep(10); } Thread.Sleep(50); lock (sink.Got) return sink.Got.Last(); }
            var first = Pump(0.4);
            var m = new EyeQuickMeasure(EyeSections.Recentre, engine.Calibration.Clone(), ipd, -2.5, null, countdownS: 0); // the countdown's timing is EyePresenceRecentreCountdown's
            var n = new EyeQuickMeasure(EyeSections.Neutral, engine.Calibration.Clone(), ipd, -2.5, null);
            Action<EyeOutput, EyeRaw[]> feed = (o, raw) => { m.Feed(raw, EyeEngine.Now); n.Feed(raw, EyeEngine.Now); };
            engine.FrameProcessed += feed;
            m.Advance(EyeEngine.Now); n.Advance(EyeEngine.Now);
            Pump(1.6);
            engine.FrameProcessed -= feed;
            var live = engine.Calibration.Clone();
            bool a = m.ApplyTo(live, out string t1), b = n.ApplyTo(live, out string t2);
            engine.Calibration = live;
            var after = Pump(0.6);
            Check(a && b && Math.Abs(first.LeftYaw - 6) < 0.3 && Math.Abs(after.LeftYaw - truthL.Yaw) < 0.3 && Math.Abs(after.RightYaw - truthR.Yaw) < 0.3 && Math.Abs(after.LeftPitch - truthL.Pitch) < 0.3
                  && first.SquintL > 0.05 && after.SquintL < 0.01,
                  "applied live: the engine's gaze moves from " + F1(first.LeftYaw) + "° / " + F1(first.RightYaw) + "° to the dot (" + F1(after.LeftYaw) + "° / " + F1(after.RightYaw) + "°), the resting squint "
                  + F2i(first.SquintL) + " → " + F2i(after.SquintL) + " (" + t1 + " " + t2 + ")");
            engine.Stop();
        }
    }

    // ------------------------------------------------------------------ the wink fix on the user's own recording

    static void EyeSectionsUserWinks()
    {
        if (!UserSessionThere(out string why)) { Console.WriteLine("  SKIP the user's recording: " + why); return; }
        var pairs = ReadSessionPairs(EyeUserSession);
        var runs = new List<(string phase, int start, int end)>();
        for (int i = 0; i < pairs.Count;)
        {
            int j = i; while (j < pairs.Count && pairs[j].Phase == pairs[i].Phase) j++;
            runs.Add((pairs[i].Phase, i, j)); i = j;
        }
        var wanted = new HashSet<string> { "wink_left", "wink_right", "blink_natural", "slow_blink" };
        var pick = runs.Where(r => wanted.Contains(r.phase)).ToList();
        var userCfg = EyeConfig.Load(Path.Combine(EyeUserDir, "config.json")); userCfg.EyeMode = "independent";
        var cal0 = EyeCalibration.Load(Path.Combine(EyeUserDir, "calibration.json"));
        // each run with 1 s before it (the filters settle; a wink's closing is in its own step)
        var replay = new Dictionary<int, (List<EyeRaw[]> raw, List<SessionPair> p, int lead)>();
        var samples = new List<EyeSectionSample>();
        using (var model = new EyeModel(UserModelCopy(), "cpu", 2, runtimeRoot: EyeInRuntimeRoot))
        using (var fl = new FileStream(Path.Combine(EyeUserSession, "left.bin"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (var fr = new FileStream(Path.Combine(EyeUserSession, "right.bin"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            for (int ri = 0; ri < pick.Count; ri++)
            {
                var run = pick[ri];
                int from = Math.Max(0, run.start - 60), to = Math.Min(pairs.Count, run.end + 30);
                var raws = new List<EyeRaw[]>(); var ps = new List<SessionPair>();
                for (int k = from; k < to; k++)
                {
                    var p = pairs[k];
                    var raw = model.Predict(EyePreprocess.Decode(ReadAt(fl, p.OffL, p.LenL)), EyePreprocess.Decode(ReadAt(fr, p.OffR, p.LenR)));
                    raws.Add(raw); ps.Add(p);
                    // the section as the user would do it: this run's frames as one step (and its next half second, as the section keeps it)
                    if (k >= run.start) samples.Add(new EyeSectionSample { T = p.T, Step = k < run.end ? ri : -1 - ri, Phase = k < run.end ? run.phase : "after", Settle = p.Settle, L = raw[0], R = raw[1] });
                }
                replay[ri] = (raws, ps, run.start - from);
            }
        }
        var calW = cal0.Clone();
        bool okW = EyeSections.MeasureWinks(samples, calW, out string wText);
        bool okB = EyeSections.MeasureBlinks(samples, calW, out string bText);
        Console.WriteLine("  measured from the recording: " + wText + " " + bText + " The wink guard starts at " + F2i(calW.WinkOpenAbove) + ".");
        Check(okW && okB, "the Winks and Blinks sections, simulated from the recording's own wink and blink phases, measure");
        List<EyeOutput> Play(int ri, EyeCalibration cal)
        {
            var post = new EyePost(userCfg);
            var (raws, ps, lead) = replay[ri];
            return raws.Select((raw, i) => post.Process(cal.Apply(0, raw[0]), cal.Apply(1, raw[1]), ps[i].T)).Skip(lead).ToList();
        }
        for (int ri = 0; ri < pick.Count; ri++)
        {
            string phase = pick[ri].phase;
            if (!phase.StartsWith("wink")) continue;
            bool leftWinks = phase == "wink_left";
            var b = Play(ri, cal0); var a = Play(ri, calW);
            float Open(EyeOutput o) => leftWinks ? o.OpenR : o.OpenL;
            float Wink(EyeOutput o) => leftWinks ? o.OpenL : o.OpenR;
            // the wink itself: the winking eye's longest shut run, 0.15 s before it to 0.5 s after (as the Winks section measures it)
            var (raws, ps, lead) = replay[ri];
            int w = leftWinks ? 0 : 1;
            var mapped = Enumerable.Range(lead, raws.Count - lead).Select(i => raws[i][w].Present ? calW.Eyes[w].Map(raws[i][w].Open) : 1.0).ToList();
            var (sa, sb) = EyeSections.LongestShut(mapped);
            double from = ps[lead + sa].T - 0.15, to = ps[lead + sb - 1].T + 0.5;
            var win = Enumerable.Range(0, a.Count).Where(i => ps[lead + i].T >= from && ps[lead + i].T <= to).ToList();
            double minB = win.Min(i => Open(b[i])), minA = win.Min(i => Open(a[i]));
            int zeroB = win.Count(i => Open(b[i]) == 0), zeroA = win.Count(i => Open(a[i]) == 0);
            // the open eye's own reading (before the post-processing): sent lower than that would be a pull
            double own = win.Where(i => raws[lead + i][1 - w].Present).Min(i => calW.Eyes[1 - w].Map(raws[lead + i][1 - w].Open));
            double winkHeld = Enumerable.Range(sa, sb - sa).Count(i => Wink(a[i]) == 0) / (double)(sb - sa);
            Check(zeroA == 0 && minA >= Math.Min(0.6, own) - 0.02 && winkHeld > 0.95,
                  phase + " (" + F2i(ps[lead + sb - 1].T - ps[lead + sa].T) + " s shut): during the wink the open (" + (leftWinks ? "right" : "left") + ") eye's lowest sent openness " + F2i(minB) + " before (shut " + zeroB
                  + " frames), " + F2i(minA) + " with the wink calibration (shut " + zeroA + "; the model's own lowest reading " + F2i(own) + "); the winking eye shut in " + (100 * winkHeld).ToString("0") + "% of it");
        }
        foreach (var phase in new[] { "blink_natural", "slow_blink" })
        {
            int ri = pick.FindIndex(r => r.phase == phase);
            if (ri < 0) continue;
            (int blinks, int both, int maxApart) Count(List<EyeOutput> o)
            {
                int n = 0, bo = 0, mx = 0;
                for (int i = 0; i < o.Count;)
                {
                    if (o[i].OpenL != 0 && o[i].OpenR != 0) { i++; continue; }
                    int j = i; while (j < o.Count && (o[j].OpenL == 0 || o[j].OpenR == 0)) j++;
                    n++;
                    int sl = -1, sr = -1;
                    for (int k = i; k < j; k++) { if (sl < 0 && o[k].OpenL == 0) sl = k; if (sr < 0 && o[k].OpenR == 0) sr = k; }
                    if (sl >= 0 && sr >= 0) { bo++; mx = Math.Max(mx, Math.Abs(sl - sr)); }
                    i = j;
                }
                return (n, bo, mx);
            }
            var cb = Count(Play(ri, cal0)); var ca = Count(Play(ri, calW));
            Check(ca.blinks > 0 && ca.both == ca.blinks && (phase != "blink_natural" || ca.both >= cb.both),
                  phase + ": " + ca.blinks + " blinks, both eyes shut in " + ca.both + " (at most " + ca.maxApart + " frames apart) with the wink and blink calibration; before " + cb.blinks + ", both in " + cb.both + " (" + cb.maxApart + " apart)");
        }
    }

    // ------------------------------------------------------------------ Delete model and recordings

    static void EyeSectionsReset()
    {
        var rig = new EyeHostRig("eye-sections-reset") { TypeKey = "DreamAir" };
        string dream = Path.Combine(rig.Root, "DreamAir"), other = Path.Combine(rig.Root, "CrystalSuper50PPD"), tools = Path.Combine(rig.Root, "toolchain"), runtime = Path.Combine(rig.Root, "runtime");
        void Put(string p, int bytes) { Directory.CreateDirectory(Path.GetDirectoryName(p)); File.WriteAllBytes(p, new byte[bytes]); }
        foreach (var f in new[] { "model.onnx", "model_meta.json", "checkpoint.pt", "checkpoint_last.pt", "dae_checkpoint.pt", "train_status.json", "stop_training", "calibration.json", "leftover.json", "notes.txt" }) Put(Path.Combine(dream, f), 1000);
        Put(Path.Combine(dream, "sessions", "2026-12-01_10-00-00", "left.bin"), 600_000); Put(Path.Combine(dream, "sessions", "2026-12-01_10-00-00", "labels.csv"), 1000);
        Put(Path.Combine(dream, "sessions", "2026-12-02_10-00-00", "right.bin"), 400_000);
        Put(Path.Combine(other, "model.onnx"), 10); Put(Path.Combine(other, "sessions", "s", "left.bin"), 10);
        Put(Path.Combine(tools, "python.exe"), 10); Put(Path.Combine(runtime, "onnxruntime.dll"), 10);
        new EyeConfig { GazeGain = 1.5 }.Save(EyeModels.ConfigPath(dream));
        var host = rig.Make();
        host.Poll();
        var tr = host.Training;
        var firstRunner = rig.Live;
        string summary = tr.ResetSummary;
        Check(summary == "1 model, 3 training checkpoints, 2 recordings (1 MB), calibration" && tr.CanReset, "the confirmation lists what goes: " + summary);

        // refused while training runs
        var trainerField = typeof(EyeTraining).GetField("trainer", BindingFlags.NonPublic | BindingFlags.Instance);
        trainerField.SetValue(tr, new EyeTrainer("python", tools, dream, 64));
        string busy = tr.ResetAll().Result;
        Check(!tr.CanReset && busy.StartsWith("Training is running") && File.Exists(Path.Combine(dream, "model.onnx")), "refused while training runs: " + busy);
        trainerField.SetValue(tr, null);

        string result = tr.ResetAll().Result;
        string[] gone = { "model.onnx", "model_meta.json", "dae_checkpoint.pt", "checkpoint_last.pt", "checkpoint.pt", "train_status.json", "stop_training", "calibration.json" };
        Check(gone.All(f => !File.Exists(Path.Combine(dream, f))) && !Directory.Exists(Path.Combine(dream, "sessions")),
              "the model, both trainers' checkpoints, training status, stop file, calibration and every recording are deleted");
        Check(File.Exists(Path.Combine(dream, "config.json")) && EyeConfig.Load(Path.Combine(dream, "config.json")).GazeGain == 1.5 && File.Exists(Path.Combine(dream, "leftover.json")) && File.Exists(Path.Combine(dream, "notes.txt"))
              && File.Exists(Path.Combine(other, "model.onnx")) && File.Exists(Path.Combine(other, "sessions", "s", "left.bin")) && File.Exists(Path.Combine(tools, "python.exe")) && File.Exists(Path.Combine(runtime, "onnxruntime.dll")),
              "settings (config.json), files it does not know (a leftover.json), the other headset type, the training tools and the runtime stay");
        Check(firstRunner.Disposed && rig.Live != null && rig.Live != firstRunner && result.StartsWith("Deleted for the Dream Air: 1 model, 3 training checkpoints, 2 recordings (1 MB), calibration; 1 MB freed")
              && rig.Logs.Contains(result) && tr.ResetSummary == "" && tr.Recordings == 0,
              "the engine let go of its model and runs again without one; the result is logged: " + result);
        Check(tr.ResetAll().Result.StartsWith("Nothing to delete"), "nothing left: says so");

        // a running recording is stopped first, then deleted with the rest
        {
            rig.TypeKey = "CrystalSuper50PPD"; host.OnTypeChanged(); rig.TypeKey = "DreamAir"; host.OnTypeChanged();
            Put(Path.Combine(dream, "model.onnx"), 10);
            var disp = new FakeEyeDisplay();
            tr.Display = disp; tr.MakeCues = _ => null;
            string started = tr.Record(false);
            var watch = new Thread(() => disp.Run(30)); watch.Start();
            Thread.Sleep(2500);
            Check(tr.SessionRunning && !tr.CanReset, "while recording, Delete is not offered (" + started.Substring(0, Math.Min(40, started.Length)) + "…)");
            string r2 = tr.ResetAll().Result;
            watch.Join();
            Check(!tr.SessionRunning && r2.StartsWith("Deleted for the Dream Air") && !Directory.Exists(Path.Combine(dream, "sessions")) && !File.Exists(Path.Combine(dream, "model.onnx")),
                  "a running recording is stopped first, then everything goes: " + r2);
        }
        host.Dispose();
    }

    // ------------------------------------------------------------------ Recordings > Manage: list them, delete chosen ones

    static void EyeRecordingsManage()
    {
        var rig = new EyeHostRig("eye-recordings") { TypeKey = "DreamAir" };
        string dream = Path.Combine(rig.Root, "DreamAir"), sessions = EyeModels.SessionsDir(dream);
        void Rec(string name, Dictionary<string, object> meta, int rows = 3)
        {
            string d = Path.Combine(sessions, name); Directory.CreateDirectory(d);
            File.WriteAllLines(Path.Combine(d, "labels.csv"), new[] { "frame_id,eye" }.Concat(Enumerable.Range(0, rows).Select(i => i + ",left")));
            File.WriteAllBytes(Path.Combine(d, "left.bin"), new byte[2_000_000]);
            if (meta != null) File.WriteAllText(Path.Combine(d, "meta.json"), new JavaScriptSerializer().Serialize(meta));
        }
        Dictionary<string, object> M(bool aborted, bool topup = false, string section = null) => new Dictionary<string, object>
        {
            ["started"] = "2026-12-10T10:00:00", ["ended"] = "2026-12-10T10:07:00", ["aborted"] = aborted, ["topup"] = topup, ["quick"] = false,
            ["section"] = section, ["frames_saved"] = new Dictionary<string, object> { ["left"] = 100, ["right"] = 99 },
        };
        Rec("2026-12-10_10-00-00", M(false));
        Rec("2026-12-11_10-00-00", M(false, true, EyeSections.Relaxed));
        Rec("2026-12-12_10-00-00", M(true, true));
        Rec("2026-12-13_10-00-00", null, rows: 5); // the app closed mid-recording: no meta.json
        var list = EyeRecordings.List(sessions);
        Check(list.Select(r => r.What).SequenceEqual(new[] { "Recording", "Top-up", "Quick training: Relaxed and blinking", "Full recording" }) && list.Select(r => r.Complete).SequenceEqual(new[] { false, false, true, true })
              && list[3].Frames == 199 && list[0].Frames == 5 && list[3].Details.StartsWith("7 min · 199 frames · 2 MB") && list[0].Details.EndsWith("incomplete, not used for training"),
              "the list, newest first: what each is, frames, length; ones that didn't reach the end are incomplete (" + string.Join(" | ", list.Select(r => r.Title + ": " + r.Details)) + ")");

        var host = rig.Make();
        var tr = host.Training;
        Check(tr.Recordings == 2 && tr.RecordingsText.EndsWith("2 incomplete recordings are left out of training."), "the panel counts only complete ones: " + tr.RecordingsText);

        var trainerField = typeof(EyeTraining).GetField("trainer", BindingFlags.NonPublic | BindingFlags.Instance);
        trainerField.SetValue(tr, new EyeTrainer("python", rig.Root, dream, 64));
        string busy = tr.DeleteRecordings(new[] { list[3].Folder });
        trainerField.SetValue(tr, null);
        string outside = Path.Combine(rig.Root, "elsewhere"); Directory.CreateDirectory(outside);
        string none = tr.DeleteRecordings(new[] { outside, dream });
        Check(busy.StartsWith("Training is running") && Directory.Exists(list[3].Folder) && none == "No recordings were deleted." && Directory.Exists(outside) && Directory.Exists(dream),
              "refused while training; only folders inside the sessions folder go");

        EnsureWpfApp();
        var w = DreamAirEye.Views.EyeRecordingsWindow.Open(sessions, tr, null);
        try
        {
            Pump();
            var shot = new System.Windows.Media.Imaging.RenderTargetBitmap((int)w.ActualWidth, (int)w.ActualHeight, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
            var vis = new System.Windows.Media.DrawingVisual();
            var root = (System.Windows.FrameworkElement)w.Content;
            using (var dc = vis.RenderOpen()) { dc.DrawRectangle(w.Background, null, new System.Windows.Rect(0, 0, w.ActualWidth, w.ActualHeight)); dc.DrawRectangle(new System.Windows.Media.VisualBrush(root), null, new System.Windows.Rect(0, 0, root.ActualWidth, root.ActualHeight)); }
            shot.Render(vis);
            SavePng(shot, Path.Combine(Path.GetTempPath(), "dae-eye-ui", "recordings-window.png"));
            typeof(DreamAirEye.Views.EyeRecordingsWindow).GetMethod("OnSelectIncomplete", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(w, new object[] { null, null });
            var picked = w.Rows.Where(r => r.Selected).Select(r => r.Info.What).ToList();
            string text = w.DeleteSelected(ask: false);
            Check(picked.SequenceEqual(new[] { "Recording", "Top-up" }) && w.Rows.Count == 2 && !Directory.Exists(list[0].Folder) && !Directory.Exists(list[1].Folder) && Directory.Exists(list[3].Folder)
                  && File.Exists(Path.Combine(dream, EyeTrainer.FreshFile)) && text.StartsWith("Deleted 2 recordings (in the Recycle Bin). Train again: the next training replaces the current model")
                  && rig.Logs.Contains(text),
                  "the window: Select incomplete ticks the two, Delete removes them, the list refreshes; the next training replaces the model: " + text);
        }
        finally { w.Close(); }
        host.Dispose();
    }

    // ------------------------------------------------------------------ keep gaze aligned (EyeAutoAlign)

    static void EyeAutoAlignFit()
    {
        var rnd = new Random(7);
        double t = 1000, fy = 0, fp = 0, fixEnd = 0; int learned = 0;
        // 60 frames a second; the gaze wanders around where it sits on average (1° across, −2° up), held 0.3 s per look;
        // a headset that sits differently adds (sy, sp) to everything the model reads
        void Feed(EyeAutoAlign a, double secs, double sy = 0, double sp = 0, bool present = true, bool open = true)
        {
            for (double end = t + secs; t < end; t += 1 / 60.0)
            {
                if (t >= fixEnd) { fy = 1 + (rnd.NextDouble() * 2 - 1) * 4; fp = -2 + (rnd.NextDouble() * 2 - 1) * 4; fixEnd = t + 0.3; }
                if (a.Feed(present, fy + sy, fp + sp, open, t)) learned++;
            }
        }
        bool Near(double x, double y, double tol) => Math.Abs(x - y) < tol;
        string F(double v) => v.ToString("0.00", CultureInfo.InvariantCulture);

        var a = new EyeAutoAlign(5, double.NaN, double.NaN, true);
        a.Aligned(t);
        Feed(a, 130);
        Check(learned == 1 && Near(a.RefYaw, 1, 0.5) && Near(a.RefPitch, -2, 0.5) && Math.Abs(a.OffsetYaw) <= 10 * EyeAutoAlign.SlowDegS + 1e-9 && a.State == EyeAutoAlign.Phase.Steady,
              "after a Recentre: two minutes later it knows where the gaze sits on average (" + F(a.RefYaw) + ", " + F(a.RefPitch) + "), to be saved; then only slow changes");

        Feed(a, 10, present: false);
        Feed(a, 20, 3, -1.5);
        bool waited = Math.Abs(a.OffsetYaw) < 0.31 && a.State == EyeAutoAlign.Phase.Realign;
        Feed(a, 20, 3, -1.5);
        bool soon = Near(a.OffsetYaw, -3, 1.0) && Near(a.OffsetPitch, 1.5, 1.0);
        string at40 = F(a.OffsetYaw) + ", " + F(a.OffsetPitch);
        Feed(a, 90, 3, -1.5);
        Check(waited && soon && Near(a.OffsetYaw, -3, 0.6) && Near(a.OffsetPitch, 1.5, 0.6) && a.State == EyeAutoAlign.Phase.Steady,
              "taken off for 10 s, put back on sitting 3° right and 1.5° low: nothing for the first 20 s, by 40 s the shift brings it back (" + at40 + "), two minutes in it is firm ("
              + F(a.OffsetYaw) + ", " + F(a.OffsetPitch) + ")");

        double before = a.OffsetYaw;
        Feed(a, 3, present: false);
        Feed(a, 5, 6, 0);
        Check(Math.Abs(a.OffsetYaw - before) <= 5 * EyeAutoAlign.SlowDegS + 1e-9, "looking away for 3 s is not a put-on: the shift moves only slowly (" + F(before) + " → " + F(a.OffsetYaw) + ")");

        t += 12; // the cameras sent nothing while it was off
        Feed(a, 45, 9, 0);
        Check(a.OffsetYaw == -5, "no frames at all for 12 s also counts; a 9° shift is corrected only up to 5° (" + F(a.OffsetYaw) + ")");

        t += 12;
        Feed(a, 60, 0, 0, open: false);
        Check(a.OffsetYaw == -5, "eyes closed after the put-on: nothing counted, the shift stays");

        var b = new EyeAutoAlign(5, double.NaN, double.NaN, true);
        learned = 0;
        Feed(b, 130, 2, 0);
        Check(learned == 0 && Near(b.RefYaw, 3, 0.5) && Math.Abs(b.OffsetYaw) <= 10 * EyeAutoAlign.SlowDegS + 1e-9, "never aligned: this run's first two minutes are its reference, not saved (" + F(b.RefYaw) + ")");

        var c = new EyeAutoAlign(5, 1, -2, true);
        Feed(c, 130, 2, 0);
        Check(c.State == EyeAutoAlign.Phase.Steady && Near(c.OffsetYaw, -2, 0.6) && Near(c.OffsetPitch, 0, 0.6),
              "the engine starting with a saved reference counts as a put-on: the headset sitting 2° right is corrected (" + F(c.OffsetYaw) + ", " + F(c.OffsetPitch) + ")");

        // saved with the calibration
        string path = Path.Combine(sandbox, "eye-autoalign", "calibration.json");
        var cal = new EyeCalibration { CentreYaw = 1.25, CentrePitch = -2.5 };
        cal.Save(path);
        var back = EyeCalibration.Load(path);
        Check(back.CentreYaw == 1.25 && back.CentrePitch == -2.5 && double.IsNaN(new EyeCalibration().CentreYaw) && back.Clone().CentrePitch == -2.5,
              "the learned centre saved in calibration.json (gaze_centre) and read back");

        // in the engine: a calibration aligned by hand since starts it learning again; on by default, off by the switch
        var l = new FakeFrames(); var r = new FakeFrames();
        using (var engine = new EyeEngine(new EyeConfig { PairWaitMs = 5 }, new FakeModel(), l, r, back, null))
        {
            engine.Start();
            void Frames() { for (int i = 0; i < 5; i++) { l.Push(); Thread.Sleep(1); r.Push(); Thread.Sleep(9); } Thread.Sleep(100); }
            Frames();
            var started = engine.AlignShift.State;
            var aligned = back.Clone(); aligned.MarkDone(EyeSections.Recentre, DateTime.Now);
            engine.Calibration = aligned;
            Frames();
            var afterRecentre = engine.AlignShift.State;
            engine.AutoAlign = false;
            Check(started == EyeAutoAlign.Phase.Realign && afterRecentre == EyeAutoAlign.Phase.Learning && new EyeConfig().AutoAlign && !engine.AutoAlign && engine.AlignShift.Yaw == 0,
                  "the engine: with a saved centre it starts by realigning; a Recentre makes it learn again; on by default, the switch turns it off");
            engine.Stop();
        }
    }
}
