using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;
using DreamAirEye.Eye;

// Eye tracking engine, slice S2: the post-processing against the original Python (tests\private\golden.json, made by
// make_golden.py with the original's live.py / autocal.py on 320 recorded frame pairs and synthetic streams), and the outlier gate.
static partial class Program
{
    static double GD(object o) => EyeConfig.Number(o);
    static object[] GA(object o) => (object[])o;
    static Dictionary<string, object> GO(object o) => (Dictionary<string, object>)o;

    static Dictionary<string, object> eyeGolden;
    static Dictionary<string, object> EyeGolden()
    {
        if (eyeGolden == null)
            eyeGolden = (Dictionary<string, object>)new JavaScriptSerializer { MaxJsonLength = int.MaxValue }
                .DeserializeObject(File.ReadAllText(PrivateData("golden.json")));
        return eyeGolden;
    }

    /// <summary>A golden prediction [yaw, pitch, logvar, open, squint, wide, brow_up, brow_down] (null = absent).</summary>
    static EyePred GoldenPred(object o)
    {
        if (o == null) return default;
        var v = GA(o).Select(GD).ToArray();
        return new EyePred { Present = true, Yaw = v[0], Pitch = v[1], LogVar = v[2], Open = v[3], Squint = v[4], Wide = v[5], BrowUp = v[6], BrowDown = v[7] };
    }

    static EyeRaw GoldenRaw(object o)
    {
        if (o == null) return default;
        var v = GA(o).Select(GD).ToArray();
        return new EyeRaw { Present = true, YawDeg = (float)v[0], PitchDeg = (float)v[1], LogVar = (float)v[2], Open = (float)v[3], Squint = (float)v[4], Wide = (float)v[5], BrowUp = (float)v[6], BrowDown = (float)v[7] };
    }

    static double[] OutVector(in EyeOutput o) => new double[]
    {
        o.LeftYaw, o.LeftPitch, o.RightYaw, o.RightPitch, o.Vergence, o.WeightL, o.WeightR, o.OpenL, o.OpenR,
        o.SquintL, o.SquintR, o.WideL, o.WideR, o.BrowUpL, o.BrowUpR, o.BrowDownL, o.BrowDownR,
    };

    /// <summary>The golden segment's live keys in the original's mode ("fused": the Python goldens are live.py's).</summary>
    static EyeConfig GoldenConfig(Dictionary<string, object> seg, bool gate)
    {
        var c = new EyeConfig();
        c.Apply("live", GO(seg["live"]));
        c.OutlierGate = gate;
        c.EyeMode = "fused";
        return c;
    }

    static void EyePostGolden()
    {
        var g = EyeGolden();
        var calib = new EyeCalibration();
        calib.Read(GO(g["calibration"]));
        Check(Math.Abs(calib.Eyes[1].A[2] - 13.035306484849412) < 1e-12 && Math.Abs(calib.Eyes[0].OpenRef - 0.9980621337890625) < 1e-15,
            "the user's calibration.json reads back (right eye offset 13.04°, left open_ref 0.998)");

        int frames = 0, calChecked = 0, flagsWrong = 0;
        double maxPost = 0, maxCal = 0;
        string worst = "";
        foreach (Dictionary<string, object> seg in GA(g["segments"]))
        {
            var post = new EyePost(GoldenConfig(seg, false));
            foreach (object[] f in GA(seg["frames"]))
            {
                double t = GD(f[0]);
                for (int e = 0; e < 2; e++)
                {
                    if (f[1 + e] == null) continue;
                    var p = calib.Apply(e, GoldenRaw(f[1 + e]));
                    var want = GoldenPred(f[3 + e]);
                    double d = new[] { p.Yaw - want.Yaw, p.Pitch - want.Pitch, p.Open - want.Open, p.LogVar - want.LogVar, p.Squint - want.Squint }.Max(Math.Abs);
                    maxCal = Math.Max(maxCal, d); calChecked++;
                }
                var o = post.Process(GoldenPred(f[3]), GoldenPred(f[4]), t);
                var got = OutVector(o);
                var exp = GA(f[5]).Select(GD).ToArray();
                for (int i = 0; i < exp.Length; i++)
                {
                    double d = Math.Abs(got[i] - exp[i]);
                    if (d > maxPost) { maxPost = d; worst = seg["name"] + " frame " + frames + " value " + i + ": " + got[i] + " vs " + exp[i]; }
                }
                if (o.PresentL != (f[3] != null) || o.PresentR != (f[4] != null) || !o.GazeValid || !float.IsNaN(o.PupilL)) flagsWrong++;
                frames++;
            }
        }
        // EyeRaw carries the model's outputs as float (yaw = float gaze × 20 is rounded to float there), so 1e-5 here, not exact
        Check(calChecked >= 150 && maxCal < 1e-5, "calibration: " + calChecked + " raw model outputs through the per-eye affine and lid range match Python (max " + maxCal.ToString("G3") + ")");
        Check(frames == 590 && maxPost <= 1e-5, "post-processing: " + frames + " frames (blinks, a wink, saccades with offsets, absent eyes, winks, held gaze, brows, unfused) match Python within 1e-5 (max " + maxPost.ToString("G3") + (maxPost > 1e-5 ? "; worst " + worst : "") + ")");
        Check(flagsWrong == 0, "every frame: eyes present as given, gaze valid (gate off), pupils not provided (NaN)");

        // filters alone
        var fl = GO(g["filters"]);
        var oe = new OneEuro(1.2, 0.04);
        var lid = new LidFilter(6.0, 1.0, closeBelow: 0.35);
        double mo = 0, ml = 0;
        var input = GA(fl["input"]); var wantOe = GA(fl["one_euro"]); var wantLid = GA(fl["lid"]);
        for (int i = 0; i < input.Length; i++)
        {
            var tx = GA(input[i]);
            mo = Math.Max(mo, Math.Abs(oe.Filter(GD(tx[1]), GD(tx[0])) - GD(wantOe[i])));
            ml = Math.Max(ml, Math.Abs(lid.Filter(GD(tx[1]), GD(tx[0])) - GD(wantLid[i])));
        }
        Check(mo < 1e-12 && ml < 1e-12, "One Euro and the eyelid filter, 200 samples with repeated and tiny time steps: as Python (max " + Math.Max(mo, ml).ToString("G3") + ")");

        // AutoLids
        var al = GO(g["autolids"]);
        var c = new EyeCalibration();
        c.Eyes[1].OpenRef = 0.95;
        var auto = new AutoLids(c);
        var refs = GA(al["refs"]).Select(r => GA(r).Select(GD).ToArray()).ToDictionary(r => (int)r[0]);
        var ins = GA(al["input"]);
        double ma = 0; int changes = 0;
        double[] wantRef = { 1.0, 0.95 };
        for (int k = 0; k < ins.Length; k++)
        {
            var row = GA(ins[k]);
            auto.Feed(row[1] == null ? double.NaN : GD(row[1]), row[2] == null ? double.NaN : GD(row[2]), GD(row[0]));
            if (refs.TryGetValue(k, out var r)) { wantRef[0] = r[1]; wantRef[1] = r[2]; changes++; }
            ma = Math.Max(ma, Math.Max(Math.Abs(c.Eyes[0].OpenRef - wantRef[0]), Math.Abs(c.Eyes[1].OpenRef - wantRef[1])));
        }
        Check(changes >= 5 && ma < 1e-12, "AutoLids: open_ref moves at the same 10 s steps to the same values as Python (" + changes + " updates, max " + ma.ToString("G3") + ")");

        // Calibration.fit
        double mf = 0; int fits = 0;
        foreach (Dictionary<string, object> fit in GA(g["fits"]))
        {
            var P = GA(fit["pred"]).Select(p => (GD(GA(p)[0]), GD(GA(p)[1]))).ToList();
            var T = GA(fit["true"]).Select(p => (GD(GA(p)[0]), GD(GA(p)[1]))).ToList();
            var A = EyeCalibration.Fit(P, T);
            var want = GA(fit["A"]).SelectMany(r => GA(r).Select(GD)).ToArray();
            mf = Math.Max(mf, A.Zip(want, (a, b) => Math.Abs(a - b)).Max());
            fits++;
        }
        Check(fits == 7 && mf < 1e-9, "Calibration.fit: identity, offset only, least squares and the clamps as numpy (max " + mf.ToString("G3") + ")");
        var refsLid = EyeCalibration.LidRefs(new[] { 0.9, 1.0, 0.95, 0.97 }, new[] { 0.1, 0.05, 0.2 });
        var refsSpan = EyeCalibration.LidRefs(new[] { 0.5, 0.52 }, new[] { 0.3 });
        var refsOpenClosed = EyeCalibration.LidRefs(new[] { 0.8 }, new[] { 0.4, 0.5 });
        Check(Math.Abs(refsLid.openRef - 0.96) < 1e-12 && refsLid.closedRef == 0.1 && refsSpan.openRef == 1.0 && refsSpan.closedRef == 0.0
              && refsOpenClosed.openRef == 0.8 && refsOpenClosed.closedRef == 0.0,
            "quick calibration's lid references: medians; a closed reading above 0.35 is 0 and a span under 0.3 resets to (1, 0)");

        // calibration.json round trip
        string path = Path.Combine(sandbox, "eye-cal", "calibration.json");
        calib.Save(path);
        var back = EyeCalibration.Load(path);
        Check(back.Eyes.Zip(calib.Eyes, (a, b) => a.A.SequenceEqual(b.A) && a.OpenRef == b.OpenRef && a.ClosedRef == b.ClosedRef).All(x => x)
              && EyeCalibration.Load(Path.Combine(sandbox, "eye-cal", "missing.json")).Eyes[0].A.SequenceEqual(EyeCalibration.Identity()),
            "calibration.json saves and loads exactly; a missing file is the identity");
    }

    /// <summary>Design §6 test: the golden session's frames with glitches injected, through the post-processing with and without the gate.</summary>
    static void EyeOutlierGate()
    {
        var g = EyeGolden();
        // the recorded frames only (the synthetic streams' random log-variances are not what a model gives)
        var segs = GA(g["segments"]).Cast<Dictionary<string, object>>().Where(s => !((string)s["name"]).StartsWith("synthetic")).ToList();
        var rnd = new Random(42);
        int injected = 0;
        double peakOn = 0, peakOff = 0;
        int blinksCleanOn = 0, blinksBadOn = 0, blinksCleanOff = 0, blinksBadOff = 0;
        long held = 0, conf = 0, disagree = 0, dips = 0;
        int Onsets(List<EyeOutput> outs) { int n = 0; for (int i = 1; i < outs.Count; i++) { if (outs[i].OpenL == 0 && outs[i - 1].OpenL > 0) n++; if (outs[i].OpenR == 0 && outs[i - 1].OpenR > 0) n++; } return n; }
        foreach (var seg in segs)
        {
            var frames = GA(seg["frames"]).Cast<object[]>().ToList();
            var clean = frames.Select(f => (t: GD(f[0]), l: GoldenPred(f[3]), r: GoldenPred(f[4]))).ToList();
            var bad = clean.ToList();
            for (int i = 3; i < bad.Count; i++)
            {
                var (t, l, r) = bad[i];
                switch (i % 23 == 0 ? 0 : i % 29 == 0 ? 1 : i % 31 == 0 ? 2 : i % 37 == 0 ? 3 : -1)
                {
                    case 0: if (l.Present) l.Yaw += rnd.Next(2) == 0 ? 20 : -20; break;           // one eye's gaze glitches, model sure
                    case 1: if (l.Present && r.Present && Math.Abs(l.Open - r.Open) < 0.3) { var x = l; l = r; r = x; l.Yaw += 12; } break; // eyes swapped (and off)
                    case 2: if (l.Present && l.Open > 0.6) l.Open = 0.1; break;                 // one-frame eyelid dip in one eye
                    case 3: if (r.Present) { r.LogVar = -1.0; r.Yaw -= 25; r.Pitch += 15; } break; // unsure garbage
                    default: continue;
                }
                bad[i] = (t, l, r); injected++;
            }
            foreach (bool gate in new[] { true, false })
            {
                var c = GoldenConfig(seg, gate);
                var pc = new EyePost(c); var pb = new EyePost(c);
                var oc = clean.Select(x => pc.Process(x.l, x.r, x.t)).ToList();
                var ob = bad.Select(x => pb.Process(x.l, x.r, x.t)).ToList();
                double peak = oc.Zip(ob, (a, b) => Math.Max(Math.Abs(a.LeftYaw + a.RightYaw - b.LeftYaw - b.RightYaw) / 2, Math.Abs(a.LeftPitch - b.LeftPitch))).Max();
                if (gate)
                {
                    peakOn = Math.Max(peakOn, peak); blinksCleanOn += Onsets(oc); blinksBadOn += Onsets(ob);
                    held += pb.Counters.JumpHeld; conf += pb.Counters.Confidence; disagree += pb.Counters.Disagreement; dips += pb.Counters.LidDip;
                }
                else { peakOff = Math.Max(peakOff, peak); blinksCleanOff += Onsets(oc); blinksBadOff += Onsets(ob); }
            }
        }
        Check(injected > 20 && peakOn < 2.0 && peakOff > 2 * peakOn,
            injected + " glitch frames: peak gaze deviation with the gate " + peakOn.ToString("F2") + "° (under 2°), without it " + peakOff.ToString("F2") + "°");
        Check(blinksBadOn - blinksCleanOn <= 0 && blinksBadOff > blinksCleanOff,
            "one-frame eyelid dips: no spurious blinks with the gate (" + blinksCleanOn + " → " + blinksBadOn + "), without it " + blinksCleanOff + " → " + blinksBadOff);
        Check(conf > 0 && disagree > 0 && dips > 0 && held >= 0,
            "gate counters: confidence " + conf + ", disagreement " + disagree + ", jumps held " + held + ", lid dips " + dips);

        // jump confirmation and hold, on a plain stream
        var cfg = new EyeConfig();
        var post = new EyePost(cfg);
        EyePred P(double yaw, double open = 1.0) => new EyePred { Present = true, Yaw = yaw, Pitch = 0, LogVar = -5, Open = open };
        double tt = 0;
        EyeOutput Step(EyePred l, EyePred r) { tt += 1 / 60.0; return post.Process(l, r, tt); }
        for (int i = 0; i < 60; i++) Step(P(0), P(0));
        var one = Step(P(20), P(20));          // a jump: held
        var back = Step(P(0), P(0));            // not confirmed: the glitch never shows
        Check(Math.Abs(one.LeftYaw + one.RightYaw) / 2 < 0.5 && Math.Abs(back.LeftYaw + back.RightYaw) / 2 < 0.5 && post.Counters.JumpHeld == 1,
            "a one-frame 20° jump of both eyes is held and dropped when the next frame does not confirm it");
        Step(P(20), P(20));
        var sac = Step(P(20.5), P(20.5));        // confirmed within 3°: the saccade goes through one frame late
        Check((sac.LeftYaw + sac.RightYaw) / 2 > 2 && post.Counters.JumpHeld == 2, "a saccade confirmed by the next frame goes through, one frame late");
        EyeOutput o = default;
        for (int i = 0; i < 8; i++) o = Step(default, default);   // both eyes lost for 133 ms
        bool validAt133 = o.GazeValid;
        for (int i = 0; i < 2; i++) o = Step(default, default);  // 167 ms
        Check(validAt133 && !o.GazeValid && post.Counters.HoldExpired > 0 && Step(P(20), P(20)).GazeValid,
            "hold: the last gaze stays valid for 150 ms without a usable eye, then is sent invalid; the next good frame is valid again");
    }
}
