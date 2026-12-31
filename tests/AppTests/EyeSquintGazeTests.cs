using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using DreamAirEye.Eye;

// Gaze through a hard squint (EyeSquintGaze): the trust curve, the hold and its release, the post-processing in both modes, and the user's
// own recording, where the model's gaze slides to the centre as the lids cover the pupil.
static partial class Program
{
    static void EyeSquintGazeUnit()
    {
        Check(EyeSquintGaze.Trust(0.0) == 1 && EyeSquintGaze.Trust(EyeSquintGaze.TrustFrom) == 1 && EyeSquintGaze.Trust(EyeSquintGaze.TrustTo) == 0 && EyeSquintGaze.Trust(1.0) == 0
              && Math.Abs(EyeSquintGaze.Trust(0.6) - 0.5) < 1e-9,
              "trust: 1 up to " + EyeSquintGaze.TrustFrom + ", 0 from " + EyeSquintGaze.TrustTo + ", linear between (0.6 is half)");
        Check(EyeSquintGaze.Floor(double.NaN) == 0 && EyeSquintGaze.Floor(16) == 0 && EyeSquintGaze.Floor(EyeSquintGaze.FloorFromDeg) == 0 && EyeSquintGaze.Floor(EyeSquintGaze.FloorToDeg) == 1
              && EyeSquintGaze.Floor(2) == 1 && Math.Abs(EyeSquintGaze.Floor(11) - 0.5) < 1e-9 && EyeSquintGaze.Floor(7.1) == 1
              && EyeSquintGaze.Trust(1.0, 0.5) == 0.5 && EyeSquintGaze.Trust(0.0, 0.5) == 1 && EyeSquintGaze.Trust(1.0, 1.0) == 1,
              "the share of the gaze trusted at any squint follows the model's measured squint gaze error: 0 at 14° and over (or unknown), half at 11°, all at 8° and under");
        var s = new EyeSquintGaze();
        double y = 12, p = -3;
        s.Apply(0.0, 3.0, 0.0, ref y, ref p);
        Check(y == 12 && p == -3, "nothing read well yet: the model's gaze is left as it is");
        y = 20; p = 5; s.Apply(1.0, 3.0, 1.0, ref y, ref p);
        Check(y == 20 && p == 5, "full trust: the gaze goes through (and is held)");
        y = 4; p = 0; s.Apply(0.0, 3.0, 1.5, ref y, ref p);
        Check(Math.Abs(y - 20) < 1e-9 && Math.Abs(p - 5) < 1e-9, "no trust: the held gaze (20, 5) instead of the model's slide to the centre (" + y.ToString("0.0", CultureInfo.InvariantCulture) + ", " + p.ToString("0.0", CultureInfo.InvariantCulture) + ")");
        y = 4; p = 0; s.Apply(0.5, 3.0, 2.0, ref y, ref p);
        Check(Math.Abs(y - 12) < 1e-9 && Math.Abs(p - 2.5) < 1e-9, "half trust: halfway between the model's and the held gaze");
        y = 4; p = 0; s.Apply(0.0, 3.0, 1.0 + 3.0 + EyeSquintGaze.FadeS / 2, ref y, ref p);
        Check(Math.Abs(y - 12) < 1e-9, "held for longer than the hold time: half let go after half the fade (" + y.ToString("0.0", CultureInfo.InvariantCulture) + ")");
        y = 4; p = 0; s.Apply(0.0, 3.0, 1.0 + 3.0 + EyeSquintGaze.FadeS + 0.1, ref y, ref p);
        Check(y == 4 && p == 0, "after the fade the model's gaze again: a squint that goes on is not held for ever");
        y = 4; p = 0; s.Apply(0.0, 0.0, 1.5, ref y, ref p);
        Check(y == 4 && p == 0, "hold time 0: off, and the held gaze is forgotten");
        y = 4; p = 0; s.Apply(0.0, 3.0, 1.6, ref y, ref p);
        Check(y == 4, "turned off, then on again: nothing is held until a gaze is read well again");
    }

    /// <summary>One frame pair of a steady look at (yaw, pitch) with the given raw squint; the model's gaze shrinks toward the centre as the squint rises, as measured.</summary>
    static EyePred SquintPred(double yaw, double pitch, double squint, bool slide)
    {
        double keep = slide ? 1.0 - 0.8 * Math.Min(1.0, Math.Max(0.0, (squint - 0.3) / 0.5)) : 1.0;
        return new EyePred { Present = true, Yaw = yaw * keep, Pitch = pitch * keep, LogVar = -5, Open = 0.7, OpenLid = 0.7, Squint = squint, SquintRaw = squint };
    }

    static void EyeSquintGazePost()
    {
        foreach (var mode in new[] { "independent", "fused" })
        {
            double Run(double holdS, bool afterHold)
            {
                var cfg = new EyeConfig { EyeMode = mode, SquintGazeHoldS = holdS };
                var post = new EyePost(cfg);
                double t = 0; EyeOutput o = default;
                for (int i = 0; i < 200; i++, t += 0.01) o = post.Process(SquintPred(22, -6, 0.0, true), SquintPred(22, -6, 0.0, true), t); // looking at the edge
                for (int i = 0; i < 100; i++, t += 0.01) { double sq = i / 100.0 * 0.95; o = post.Process(SquintPred(22, -6, sq, true), SquintPred(22, -6, sq, true), t); } // the squint closes in
                int n = afterHold ? 700 : 100; // 1 s of hard squint, or 7 s
                for (int i = 0; i < n; i++, t += 0.01) o = post.Process(SquintPred(22, -6, 0.95, true), SquintPred(22, -6, 0.95, true), t);
                return o.CombinedYaw;
            }
            double held = Run(3.0, false), off = Run(0.0, false), late = Run(3.0, true);
            Check(held > 19.0, mode + ": looking at 22° and squinting hard for a second, the gaze stays at the edge (" + held.ToString("0.0", CultureInfo.InvariantCulture) + "°)");
            Check(off < 10.0, mode + ": the same with the hold off is the model's slide toward the centre (" + off.ToString("0.0", CultureInfo.InvariantCulture) + "°), which is what the hold prevents");
            Check(late < 10.0, mode + ": a squint that goes on for 7 s lets the held gaze go (" + late.ToString("0.0", CultureInfo.InvariantCulture) + "°)");
        }
        // a model that reads a squinted eye's gaze (its held-out error says so) is followed through a hard squint; one that does not is held
        foreach (var mode in new[] { "independent", "fused" })
        {
            double Look(double errDeg)
            {
                var post = new EyePost(new EyeConfig { EyeMode = mode }) { SquintGazeErrDeg = errDeg };
                double t = 0; EyeOutput o = default;
                for (int i = 0; i < 200; i++, t += 0.01) o = post.Process(SquintPred(-10, 3, 0.0, false), SquintPred(-10, 3, 0.0, false), t);
                for (int i = 0; i < 100; i++, t += 0.01) { double sq = i / 100.0 * 0.95; o = post.Process(SquintPred(-10, 3, sq, false), SquintPred(-10, 3, sq, false), t); }
                for (int i = 0; i < 200; i++, t += 0.01) o = post.Process(SquintPred(15, 3, 0.95, false), SquintPred(15, 3, 0.95, false), t); // looks to the other side, squinting hard
                return o.CombinedYaw;
            }
            double reads = Look(3.5), unknown = Look(double.NaN), poor = Look(15);
            Check(reads > 13 && unknown < -5 && poor < -5,
                  mode + ": looking from -10° to 15° while squinting hard, a model that reads it (3.5° error) follows (" + reads.ToString("0.0", CultureInfo.InvariantCulture) + "°); unknown or poor (15°) is held at the old gaze ("
                  + unknown.ToString("0.0", CultureInfo.InvariantCulture) + "°, " + poor.ToString("0.0", CultureInfo.InvariantCulture) + "°)");
        }
        // a squint that is not hard leaves the gaze alone, and a change of look while not squinting follows at once
        foreach (var mode in new[] { "independent", "fused" })
        {
            var post = new EyePost(new EyeConfig { EyeMode = mode });
            double t = 0; EyeOutput o = default;
            for (int i = 0; i < 200; i++, t += 0.01) o = post.Process(SquintPred(-10, 3, 0.2, true), SquintPred(-10, 3, 0.2, true), t);
            double a = o.CombinedYaw;
            for (int i = 0; i < 200; i++, t += 0.01) o = post.Process(SquintPred(15, 3, 0.2, true), SquintPred(15, 3, 0.2, true), t);
            Check(Math.Abs(a + 10) < 0.5 && Math.Abs(o.CombinedYaw - 15) < 0.5, mode + ": with a light squint (0.2) the gaze follows the eyes as before (" + a.ToString("0.0", CultureInfo.InvariantCulture) + "° then " + o.CombinedYaw.ToString("0.0", CultureInfo.InvariantCulture) + "°)");
        }
    }

    static void EyeSquintGazeUserRecording()
    {
        string session = NewestUserSession();
        if (session == null || !File.Exists(Path.Combine(EyeUserDir, "model.onnx"))) { Console.WriteLine("  SKIP the user's recording: no recording with a labels.csv and model in " + EyeUserDir); return; }
        var pairs = ReadSessionPairs(session);
        var runs = new List<(int start, int end)>();
        for (int i = 0; i < pairs.Count;)
        {
            int j = i; while (j < pairs.Count && pairs[j].Phase == pairs[i].Phase) j++;
            if (pairs[i].Phase == "slow_squint") runs.Add((i, j));
            i = j;
        }
        if (runs.Count == 0) { Console.WriteLine("  SKIP the user's recording: no slow_squint phase"); return; }
        var cfgFile = Path.Combine(EyeUserDir, "config.json");
        var userCfg = File.Exists(cfgFile) ? EyeConfig.Load(cfgFile) : new EyeConfig();
        var cal = EyeCalibration.Load(Path.Combine(EyeUserDir, "calibration.json"));
        // errors of the output gaze against the target, by the model's squint reading: with the hold (default) and without
        var bands = new[] { (0.0, 0.3), (0.3, 0.5), (0.5, 0.65), (0.65, 0.8), (0.8, 1.01) };
        var on = bands.Select(_ => new List<double>()).ToArray(); var off = bands.Select(_ => new List<double>()).ToArray();
        using (var model = new EyeModel(UserModelCopy(), "cpu", 2, runtimeRoot: EyeInRuntimeRoot))
        using (var fl = new FileStream(Path.Combine(session, "left.bin"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (var fr = new FileStream(Path.Combine(session, "right.bin"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            var cOn = userCfg.Clone(); cOn.SquintGazeHoldS = EyeSquintGaze.DefaultHoldS;
            var cOff = userCfg.Clone(); cOff.SquintGazeHoldS = 0;
            var pOn = new EyePost(cOn); var pOff = new EyePost(cOff);
            foreach (var run in runs)
                for (int k = Math.Max(0, run.start - 60); k < run.end; k++)
                {
                    var p = pairs[k];
                    var raw = model.Predict(EyePreprocess.Decode(ReadAt(fl, p.OffL, p.LenL)), EyePreprocess.Decode(ReadAt(fr, p.OffR, p.LenR)));
                    var l = cal.Apply(0, raw[0]); var r = cal.Apply(1, raw[1]);
                    var a = pOn.Process(l, r, p.T); var b = pOff.Process(l, r, p.T);
                    double ecc = Math.Sqrt(p.TargetYaw * p.TargetYaw + p.TargetPitch * p.TargetPitch);
                    if (k < run.start || p.Settle || !(ecc >= 10) || !raw[0].Present || !raw[1].Present) continue;
                    double sq = Math.Max(raw[0].Squint, raw[1].Squint);
                    int band = Array.FindIndex(bands, x => sq >= x.Item1 && sq < x.Item2);
                    double Err(EyeOutput o) => Math.Sqrt(Math.Pow(o.CombinedYaw - p.TargetYaw, 2) + Math.Pow(o.CombinedPitch - p.TargetPitch, 2));
                    if (band >= 0) { on[band].Add(Err(a)); off[band].Add(Err(b)); }
                }
        }
        string F(double v) => v.ToString("0.0", CultureInfo.InvariantCulture);
        for (int i = 0; i < bands.Length; i++)
            Console.WriteLine("    squint " + bands[i].Item1 + "–" + Math.Min(1.0, bands[i].Item2) + ": " + on[i].Count + " frames, gaze error with the hold " + (on[i].Count == 0 ? "–" : F(on[i].Average())) + "°, without " + (off[i].Count == 0 ? "–" : F(off[i].Average())) + "°");
        double eOn = on[3].Concat(on[4]).DefaultIfEmpty(double.NaN).Average(), eOff = off[3].Concat(off[4]).DefaultIfEmpty(double.NaN).Average();
        // a model trained on squint gaze (since 2026-12-21) reads these frames well by itself: nothing for the hold to put right
        if (eOff < 3.0) Console.WriteLine("  SKIP the hold's benefit: this model reads the gaze of a squint itself (" + F(eOff) + "° without the hold)");
        else
            Check(!double.IsNaN(eOn) && eOn < 0.7 * eOff,
                  "slow squints (the eyes held on one target while the lids close): from squint 0.65 up the gaze error is " + F(eOn) + "° with the hold, " + F(eOff) + "° without (at most 70 % of it)");
        double lOn = on[0].DefaultIfEmpty(double.NaN).Average(), lOff = off[0].DefaultIfEmpty(double.NaN).Average();
        Check(Math.Abs(lOn - lOff) < 0.1, "below squint 0.3 nothing changes: " + F(lOn) + "° with the hold, " + F(lOff) + "° without");
    }
}
