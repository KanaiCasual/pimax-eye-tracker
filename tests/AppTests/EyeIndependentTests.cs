using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using DreamAirEye.Backend;
using DreamAirEye.Eye;
using DreamAirEye.Views;

// Each eye on its own (EyePost "independent", the default): synthetic streams (converging, crossing, an eye lost at extreme yaw and
// coming back, divergence, winks, blinks, squint and wide), the gate on recorded frames, the user's own recording through the user's
// model, and the live view's overlays (pupil port against pupil.py, arrow geometry, the heatmap worker's lifecycle and rate).
static partial class Program
{
    static EyePred EP(double yaw, double pitch = 0, double open = 1.0, double logvar = -5, double squint = 0, double wide = 0) =>
        new EyePred { Present = true, Yaw = yaw, Pitch = pitch, LogVar = logvar, Open = open, Squint = squint, Wide = wide };

    /// <summary>A 60 Hz stream through one EyePost; returns every output.</summary>
    sealed class EyeStream
    {
        public readonly EyePost Post;
        public double T = 100;
        public readonly List<EyeOutput> Out = new List<EyeOutput>();
        public EyeStream(EyeConfig c) { Post = new EyePost(c); }
        public EyeOutput Step(EyePred l, EyePred r) { T += 1 / 60.0; var o = Post.Process(l, r, T); Out.Add(o); return o; }
        public List<EyeOutput> Run(int frames, Func<int, EyePred> l, Func<int, EyePred> r) { var list = new List<EyeOutput>(); for (int i = 0; i < frames; i++) list.Add(Step(l(i), r(i))); return list; }
    }

    static EyeConfig Mode(string mode) { var c = new EyeConfig(); if (mode != null) c.EyeMode = mode; return c; }
    static string F1(double v) => v.ToString("0.0", CultureInfo.InvariantCulture);
    static string F2i(double v) => v.ToString("0.00", CultureInfo.InvariantCulture);

    static void EyeIndependentGaze()
    {
        var cfg = new EyeConfig();
        Check(cfg.EyeMode == "independent" && cfg.Independent && new EyePost(cfg).Independent && !new EyePost(Mode("fused")).Independent && Mode("FUSED").Independent == false,
              "eye_mode: independent by default, \"fused\" (any case) selects the original's post-processing");

        // crossing: left +25°, right −27° (the user's screenshot), both sure
        foreach (var (name, ly, ry) in new[] { ("crossing (left +25°, right −27°)", 25.0, -27.0), ("converging (left +8°, right −8°)", 8.0, -8.0), ("both right (+20°, +20°)", 20.0, 20.0) })
        {
            var s = new EyeStream(cfg);
            s.Run(60, i => EP(0, -4), i => EP(0, -4));
            var o = s.Run(60, i => EP(ly, -4), i => EP(ry, -4)).Last();
            var f = new EyeStream(Mode("fused"));
            f.Run(60, i => EP(0, -4), i => EP(0, -4));
            var of = f.Run(60, i => EP(ly, -4), i => EP(ry, -4)).Last();
            Check(Math.Abs(o.LeftYaw - ly) < 0.5 && Math.Abs(o.RightYaw - ry) < 0.5 && Math.Abs(o.LeftPitch + 4) < 0.3 && Math.Abs(o.RightPitch + 4) < 0.3
                  && !o.BorrowL && !o.BorrowR && s.Post.Counters.Disagreement == 0 && o.GazeValid && Math.Abs(o.Vergence - (ly - ry)) < 1
                  && Math.Abs(o.CombinedYaw - (ly + ry) / 2) < 0.5,
                  name + ": each eye follows itself (sent L " + F1(o.LeftYaw) + "°, R " + F1(o.RightYaw) + "°, combined " + F1(o.CombinedYaw) + "°), no eye rejected; fused mode sent L "
                  + F1(of.LeftYaw) + "°, R " + F1(of.RightYaw) + "° (" + f.Post.Counters.Disagreement + " frames rejected)");
        }

        // one eye lost at extreme yaw: the right eye's model gets unsure (log-variance −1) while both look far right
        {
            var s = new EyeStream(cfg);
            s.Run(90, i => EP(28, 2), i => EP(31, 2));
            var lostRun = s.Run(30, i => EP(28 + i * 0.1, 2), i => EP(-5, 10, logvar: -1));
            var during = lostRun.Skip(3).ToList();
            bool borrowed = during.All(o => o.BorrowR && !o.BorrowL);
            double off0 = 3, worstFollow = during.Max(o => Math.Abs(o.RightYaw - o.LeftYaw) - 0.01);
            var back = s.Run(30, i => EP(31, 2), i => EP(38, 2));
            double maxStep = 0;
            float prev = lostRun.Last().RightYaw;
            foreach (var o in back.Take(12)) { maxStep = Math.Max(maxStep, Math.Abs(o.RightYaw - prev)); prev = o.RightYaw; }
            Check(borrowed && during.Max(o => o.RightYaw) < 33 && during.Min(o => o.RightYaw) > 27 && worstFollow <= off0 && during.All(o => o.GazeValid && o.ConfR == 0 && o.ConfL > 0.5),
                  "right eye lost at far right: it borrows the left eye's gaze plus their last offset (sent R " + F1(during.First().RightYaw) + "…" + F1(during.Last().RightYaw)
                  + "°, never the model's unsure −5°), its confidence 0");
            var noBlendCfg = new EyeConfig { BorrowBlendMs = 0 };
            var nb = new EyeStream(noBlendCfg);
            nb.Run(90, i => EP(28, 2), i => EP(31, 2)); nb.Run(30, i => EP(28 + i * 0.1, 2), i => EP(-5, 10, logvar: -1));
            float prevNb = nb.Out.Last().RightYaw; double maxStepNb = 0;
            foreach (var o in nb.Run(12, i => EP(31, 2), i => EP(38, 2))) { maxStepNb = Math.Max(maxStepNb, Math.Abs(o.RightYaw - prevNb)); prevNb = o.RightYaw; }
            Check(back.Take(2).All(o => !o.BorrowR) && Math.Abs(back.Last().RightYaw - 38) < 1 && maxStep < maxStepNb && maxStep < 2.5,
                  "it comes back blended over 100 ms: largest step " + F2i(maxStep) + "° a frame (" + F2i(maxStepNb) + "° without the blend), then its own 38°");
            // absent eye (no frame / no eye seen), gate off too
            var a = new EyeStream(new EyeConfig { OutlierGate = false });
            a.Run(60, i => EP(10), i => EP(6));
            var ab = a.Run(20, i => EP(12), i => default).Last();
            Check(ab.BorrowR && !ab.PresentR && Math.Abs(ab.RightYaw - (12 - 4 * Math.Exp(-20 / 60.0))) < 0.6,
                  "an absent eye borrows too, the offset between the eyes decaying (sent R " + F1(ab.RightYaw) + "°, L " + F1(ab.LeftYaw) + "°)");
            var both = new EyeStream(cfg);
            both.Run(60, i => EP(10), i => EP(-6));
            var closed = both.Run(6, i => EP(10, open: 0.05), i => EP(-6, open: 0.05)).Last();
            Check(!closed.BorrowL && !closed.BorrowR && Math.Abs(closed.LeftYaw - 10) < 0.5 && Math.Abs(closed.RightYaw + 6) < 0.5 && closed.GazeValid,
                  "both eyes closed (a blink): each holds its own gaze, nothing borrowed");
        }

        // gate rule 2: only a physically impossible divergence with one clearly less confident eye drops that eye
        {
            var s = new EyeStream(cfg);
            s.Run(60, i => EP(-10), i => EP(10));
            long sameConf = s.Post.Counters.Disagreement;
            var o = s.Run(30, i => EP(-10), i => EP(10, logvar: -3.2)).Last();
            Check(sameConf == 0 && s.Post.Counters.Disagreement > 20 && o.BorrowR && !o.BorrowL && Math.Abs(o.LeftYaw + 10) < 0.5,
                  "eyes 20° apart (diverging): kept while equally sure; the clearly less sure eye dropped and borrowing (" + s.Post.Counters.Disagreement + " frames)");
            var cross = new EyeStream(cfg);
            cross.Run(60, i => EP(25), i => EP(-27, logvar: -3.2));
            Check(cross.Post.Counters.Disagreement == 0 && !cross.Out.Last().BorrowR && Math.Abs(cross.Out.Last().RightYaw + 27) < 0.5,
                  "crossed eyes, one less sure: crossing is real, nothing dropped");
        }

        // confidence 0..1
        Check(EyePost.Certainty(-6, -2.5) == 1 && EyePost.Certainty(-2.5, -2.5) == 0 && Math.Abs(EyePost.Certainty(-5.62, -2.5) - 0.891) < 0.001 && EyePost.Certainty(-8, -2.5) == 1 && EyePost.Certainty(3, -2.5) == 0,
              "gaze confidence 0..1 from the log-variance: 1 at −6, 0 at gate_logvar_abs (−2.5); the screenshot's log-variance −5.62 (weight 16.65) is 0.89");
        {
            var s = new EyeStream(cfg);
            var o = s.Run(30, i => EP(0, logvar: -5.625), i => EP(0, logvar: -4, open: 0.5)).Last();
            Check(Math.Abs(o.ConfL - 0.891) < 0.01 && Math.Abs(o.WeightL - 16.65) < 0.05 && o.ConfR > 0 && o.ConfR < Math.Abs(EyePost.Certainty(-4, -2.5)) && o.ConfR <= 1,
                  "the outputs carry the 0..1 confidence (L " + F2i(o.ConfL) + ", R " + F2i(o.ConfR) + " half open) and live.py's weight apart (L " + F2i(o.WeightL) + ")");
        }
    }

    static void EyeIndependentLids()
    {
        var cfg = new EyeConfig();
        foreach (bool leftWinks in new[] { true, false })
        {
            string side = leftWinks ? "left" : "right";
            EyePred Wink(int i, bool winking) => EP(0, open: winking ? (i < 3 ? 0.6 - 0.25 * i : 0.02) : (i < 30 ? 0.95 : 0.97));
            var s = new EyeStream(cfg);
            s.Run(60, i => EP(0), i => EP(0));
            var w = s.Run(30, i => Wink(i, leftWinks), i => Wink(i, !leftWinks));
            var after = s.Run(30, i => EP(0), i => EP(0));
            double otherMin = w.Concat(after).Min(o => leftWinks ? o.OpenR : o.OpenL), closedMax = w.Skip(4).Max(o => leftWinks ? o.OpenL : o.OpenR);
            var f = new EyeStream(Mode("fused"));
            f.Run(60, i => EP(0), i => EP(0));
            var fw = f.Run(30, i => Wink(i, leftWinks), i => Wink(i, !leftWinks));
            double fusedOtherMin = fw.Min(o => leftWinks ? o.OpenR : o.OpenL);
            Check(otherMin >= 0.94 && closedMax == 0,
                  side + " wink: the " + side + " eye shut (" + F2i(closedMax) + "), the other eye stays open (lowest " + F2i(otherMin) + "); fused mode pulled it to " + F2i(fusedOtherMin));
        }

        // blink: both drop within a frame → both closed on the same frame and reopen together
        {
            var s = new EyeStream(cfg);
            s.Run(60, i => EP(0), i => EP(0));
            var b = s.Run(30, i => EP(0, open: i < 8 ? 0.05 : 0.97), i => EP(0, open: i < 8 ? 0.05 : 0.97));
            int cl = b.FindIndex(o => o.OpenL == 0), cr = b.FindIndex(o => o.OpenR == 0);
            int ol = b.FindIndex(cl, o => o.OpenL > 0), or = b.FindIndex(cr, o => o.OpenR > 0);
            Check(cl == 0 && cr == 0 && ol == or && ol >= 8, "blink of both eyes: closed together at once, reopen on the same frame (" + ol + ")");
            // staggered: the right eye 3 frames (50 ms) later and reopening 3 frames later
            var g = new EyeStream(cfg);
            g.Run(60, i => EP(0), i => EP(0));
            var st = g.Run(30, i => EP(0, open: i < 8 ? 0.05 : 0.97), i => EP(0, open: i >= 3 && i < 11 ? 0.05 : 0.97));
            int scl = st.FindIndex(o => o.OpenL == 0), scr = st.FindIndex(o => o.OpenR == 0);
            int sol = st.FindIndex(scl, o => o.OpenL > 0), sor = st.FindIndex(scr, o => o.OpenR > 0);
            Check(scl == 1 && scr == 3 && sol == 8 && sor == 11 && st.Skip(3).Take(5).All(o => o.OpenL == 0 && o.OpenR == 0),
                  "blink with the right eye 50 ms behind: a pair, the right eye latches on its first closed frame (" + scr + "); each reopens with its own reading (" + sol + ", " + sor + ")");
            // a blink where the model reads one eye only half shut (the user's left eye reads 0.5–0.6 through a natural blink)
            var h = new EyeStream(cfg);
            h.Run(60, i => EP(0), i => EP(0));
            var half = h.Run(30, i => EP(0, open: i < 15 ? 0.55 : 0.95), i => EP(0, open: i < 15 ? 0.1 : 0.95));
            int hl = half.FindIndex(o => o.OpenL > 0), hr = half.FindIndex(o => o.OpenR > 0);
            Check(half[0].OpenL == 0 && half[0].OpenR == 0 && hl == 15 && hr == 15,
                  "a blink with one eye read half shut: both shut at once and reopen together (frame " + hl + ", " + hr + "), no flicker of the half-read eye");
            // a lone dip of one eye (gate on: needs 2 frames) does not close the other
            var d = new EyeStream(cfg);
            d.Run(60, i => EP(0), i => EP(0));
            var dip = d.Run(10, i => EP(0, open: i == 2 ? 0.1 : 1.0), i => EP(0));
            Check(dip.All(o => o.OpenR > 0.99) && dip.All(o => o.OpenL > 0) && d.Post.Counters.LidDip == 1, "a one-frame dip of one eye: no blink, the other eye untouched, counted as a lid dip");
        }

        // squint and wide per eye
        {
            var s = new EyeStream(cfg);
            var o = s.Run(60, i => EP(0, open: 0.8, squint: 0.8), i => EP(0, open: 1.0, wide: 0.7)).Last();
            var f = new EyeStream(Mode("fused"));
            var of = f.Run(60, i => EP(0, open: 0.8, squint: 0.8), i => EP(0, open: 1.0, wide: 0.7)).Last();
            Check(Math.Abs(o.SquintL - 0.8) < 0.02 && o.SquintR == 0 && Math.Abs(o.WideR - 0.7) < 0.02 && o.WideL == 0,
                  "squint left, wide right: each eye its own (squint L " + F2i(o.SquintL) + " R " + F2i(o.SquintR) + ", wide L " + F2i(o.WideL) + " R " + F2i(o.WideR)
                  + "); fused mode linked them (squint R " + F2i(of.SquintR) + ", wide L " + F2i(of.WideL) + ")");
            var etvr = new double[9];
            EyeOutputs.Etvr(cfg, 0, 0, 0, 0, 1, 1, 0, o.WideR, 0, 0, double.NaN, double.NaN, etvr);
            Check(etvr[4] == 1 && Math.Abs(etvr[5] - (1 + cfg.WideLidBoost * o.WideR)) < 1e-6, "wide_lid_boost per eye: only the wide eye's lid goes above 1 (ETVR)");
        }
    }

    /// <summary>The design §6 glitch injection on the golden session's recorded frames, in independent mode.</summary>
    static void EyeIndependentGate()
    {
        var g = EyeGolden();
        var segs = GA(g["segments"]).Cast<Dictionary<string, object>>().Where(x => !((string)x["name"]).StartsWith("synthetic")).ToList();
        var rnd = new Random(42);
        int injected = 0, onsetsClean = 0, onsetsBad = 0;
        double peakOn = 0, peakOff = 0;
        int Onsets(List<EyeOutput> outs) { int n = 0; for (int i = 1; i < outs.Count; i++) { if (outs[i].OpenL == 0 && outs[i - 1].OpenL > 0) n++; if (outs[i].OpenR == 0 && outs[i - 1].OpenR > 0) n++; } return n; }
        foreach (var seg in segs)
        {
            var clean = GA(seg["frames"]).Cast<object[]>().Select(f => (t: GD(f[0]), l: GoldenPred(f[3]), r: GoldenPred(f[4]))).ToList();
            var bad = clean.ToList();
            for (int i = 3; i < bad.Count; i++)
            {
                var (t, l, r) = bad[i];
                switch (i % 23 == 0 ? 0 : i % 31 == 0 ? 2 : i % 37 == 0 ? 3 : -1)
                {
                    case 0: if (l.Present) l.Yaw += rnd.Next(2) == 0 ? 20 : -20; break;
                    case 2: if (l.Present && l.Open > 0.6) l.Open = 0.1; break;
                    case 3: if (r.Present) { r.LogVar = -1.0; r.Yaw -= 25; r.Pitch += 15; } break;
                    default: continue;
                }
                bad[i] = (t, l, r); injected++;
            }
            foreach (bool gate in new[] { true, false })
            {
                var c = new EyeConfig(); c.Apply("live", GO(seg["live"])); c.OutlierGate = gate; c.EyeMode = "independent";
                var pc = new EyePost(c); var pb = new EyePost(c);
                var oc = clean.Select(x => pc.Process(x.l, x.r, x.t)).ToList();
                var ob = bad.Select(x => pb.Process(x.l, x.r, x.t)).ToList();
                double peak = oc.Zip(ob, (a, b) => new[] { a.LeftYaw - b.LeftYaw, a.RightYaw - b.RightYaw, a.LeftPitch - b.LeftPitch, a.RightPitch - b.RightPitch }.Max(Math.Abs)).Max();
                if (gate) { peakOn = Math.Max(peakOn, peak); onsetsClean += Onsets(oc); onsetsBad += Onsets(ob); } else peakOff = Math.Max(peakOff, peak);
            }
        }
        Check(injected > 15 && peakOn < 2.5 && peakOff > 2 * peakOn,
              "independent mode, " + injected + " glitch frames in the recorded golden frames: peak per-eye gaze deviation with the gate " + F2i(peakOn) + "°, without " + F2i(peakOff) + "°");
        Check(onsetsBad <= onsetsClean, "one-frame eyelid dips: no spurious blinks (" + onsetsClean + " → " + onsetsBad + " eyelid closings)");
    }

    // ------------------------------------------------------------------ the user's recording through the user's model

    // The user's real data: %LOCALAPPDATA%\PimaxEyeTracker (an earlier version called it DreamAirEye, until the app moves it).
    static string EyeUserDir => Environment.GetEnvironmentVariable("DAE_EYE_USER_DIR") ?? Path.Combine(UserDataDir, "eye", "DreamAir");
    static string UserDataDir
    {
        get
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string now = Path.Combine(local, "PimaxEyeTracker");
            return Directory.Exists(now) ? now : Path.Combine(local, "DreamAirEye");
        }
    }
    static string EyeUserSession => Path.Combine(EyeUserDir, "sessions", "2026-12-12_05-55-20");

    sealed class SessionPair
    {
        public double T; public string Phase; public bool Settle;
        public long OffL, OffR; public int LenL, LenR;
        public double TargetYaw, TargetPitch;
    }

    static List<SessionPair> ReadSessionPairs(string dir)
    {
        var lines = File.ReadAllLines(Path.Combine(dir, "labels.csv"));
        var head = lines[0].Split(',');
        int I(string n) => Array.IndexOf(head, n);
        int cEye = I("eye"), cOff = I("byte_offset"), cLen = I("byte_len"), cSeq = I("stream_seq"), cT = I("t_session"), cPhase = I("phase"), cSettle = I("settle"), cTy = I("target_yaw_deg"), cTp = I("target_pitch_deg");
        var pairs = new List<SessionPair>();
        string[] left = null;
        foreach (var line in lines.Skip(1))
        {
            var f = line.Split(',');
            if (f[cEye] == "left") { left = f; continue; }
            if (left == null || left[cSeq] != f[cSeq]) { left = null; continue; }
            double D(string s) => s.Length == 0 ? double.NaN : double.Parse(s, CultureInfo.InvariantCulture);
            pairs.Add(new SessionPair
            {
                T = D(left[cT]), Phase = left[cPhase], Settle = left[cSettle] == "1",
                OffL = long.Parse(left[cOff]), LenL = int.Parse(left[cLen]), OffR = long.Parse(f[cOff]), LenR = int.Parse(f[cLen]),
                TargetYaw = D(left[cTy]), TargetPitch = D(left[cTp]),
            });
            left = null;
        }
        return pairs;
    }

    static byte[] ReadAt(FileStream f, long off, int len) { var b = new byte[len]; f.Seek(off, SeekOrigin.Begin); int n = 0; while (n < len) { int k = f.Read(b, n, len - n); if (k <= 0) break; n += k; } return b; }

    /// <summary>A copy of the user's model in the sandbox (the original is only read).</summary>
    static string UserModelCopy()
    {
        string copy = Path.Combine(sandbox, "eye-models", "user-dreamair");
        Directory.CreateDirectory(copy);
        File.Copy(Path.Combine(EyeUserDir, "model.onnx"), Path.Combine(copy, "model.onnx"), true);
        File.Copy(Path.Combine(EyeUserDir, "model_meta.json"), Path.Combine(copy, "model_meta.json"), true);
        return copy;
    }

    static bool UserSessionThere(out string why)
    {
        why = !File.Exists(Path.Combine(EyeUserDir, "model.onnx")) ? "no model.onnx in " + EyeUserDir
            : !File.Exists(Path.Combine(EyeUserSession, "labels.csv")) ? "no recording " + EyeUserSession : null;
        return why == null;
    }

    static void EyeSessionReplay()
    {
        if (!UserSessionThere(out string why)) { Console.WriteLine("  SKIP the user's recording: " + why); return; }
        var pairs = ReadSessionPairs(EyeUserSession);
        // contiguous phase runs; each replayed with 1 s before it so the filters settle
        var runs = new List<(string phase, int start, int end)>();
        for (int i = 0; i < pairs.Count;)
        {
            int j = i; while (j < pairs.Count && pairs[j].Phase == pairs[i].Phase) j++;
            runs.Add((pairs[i].Phase, i, j)); i = j;
        }
        var wanted = new[] { "wink_left", "wink_right", "closed", "closed_tight", "slow_blink", "blink_natural", "squint", "wide", "open_relaxed" };
        var pick = wanted.Select(p => runs.FirstOrDefault(r => r.phase == p)).Where(r => r.phase != null).ToList();
        var userCfg = EyeConfig.Load(Path.Combine(EyeUserDir, "config.json"));
        var cal = EyeCalibration.Load(Path.Combine(EyeUserDir, "calibration.json"));
        var sw = Stopwatch.StartNew();
        int predicted = 0;
        var results = new Dictionary<string, (List<EyeOutput> ind, List<EyeOutput> fus, List<EyeRaw[]> raw, List<SessionPair> p)>();
        using (var model = new EyeModel(UserModelCopy(), "cpu", 2, runtimeRoot: EyeInRuntimeRoot))
        using (var fl = new FileStream(Path.Combine(EyeUserSession, "left.bin"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (var fr = new FileStream(Path.Combine(EyeUserSession, "right.bin"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            Check(model.Ready, "the user's model loads from a sandbox copy (gaze error " + model.GazeErrDeg.ToString("0.00", CultureInfo.InvariantCulture) + "°)");
            foreach (var run in pick)
            {
                int from = Math.Max(0, run.start - 60);
                var ic = userCfg.Clone(); ic.EyeMode = "independent";
                var fc = userCfg.Clone(); fc.EyeMode = "fused";
                var pi = new EyePost(ic); var pf = new EyePost(fc);
                var outI = new List<EyeOutput>(); var outF = new List<EyeOutput>(); var raws = new List<EyeRaw[]>(); var ps = new List<SessionPair>();
                for (int k = from; k < run.end; k++)
                {
                    var p = pairs[k];
                    var gl = EyePreprocess.Decode(ReadAt(fl, p.OffL, p.LenL)); var gr = EyePreprocess.Decode(ReadAt(fr, p.OffR, p.LenR));
                    var raw = model.Predict(gl, gr); predicted++;
                    var l = cal.Apply(0, raw[0]); var r = cal.Apply(1, raw[1]);
                    var oi = pi.Process(l, r, p.T); var of = pf.Process(l, r, p.T);
                    if (k >= run.start) { outI.Add(oi); outF.Add(of); raws.Add(raw); ps.Add(p); }
                }
                results[run.phase] = (outI, outF, raws, ps);
            }
        }
        Console.WriteLine("  (" + predicted + " frame pairs through the model and both post-processings in " + sw.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s)");
        IEnumerable<int> Held(List<SessionPair> ps) => Enumerable.Range(0, ps.Count).Where(i => !ps[i].Settle);
        double Min(IEnumerable<double> v) => v.DefaultIfEmpty(double.NaN).Min();
        double Max(IEnumerable<double> v) => v.DefaultIfEmpty(double.NaN).Max();
        double Med(IEnumerable<double> v) { var a = v.OrderBy(x => x).ToArray(); return a.Length == 0 ? double.NaN : a[a.Length / 2]; }

        foreach (var (phase, closedLeft) in new[] { ("wink_left", true), ("wink_right", false) })
        {
            if (!results.TryGetValue(phase, out var res)) continue;
            var idx = Held(res.p).ToList();
            var all = Enumerable.Range(0, res.p.Count).ToList(); // the whole step: closing the eye during the settle part, then holding
            float Other(EyeOutput o) => closedLeft ? o.OpenR : o.OpenL;
            float Winker(EyeOutput o) => closedLeft ? o.OpenL : o.OpenR;
            double otherMin = Min(all.Select(i => (double)Other(res.ind[i])));
            int otherZero = all.Count(i => Other(res.ind[i]) == 0);
            double winkMed = Med(idx.Select(i => (double)Winker(res.ind[i])));
            double rawOtherMin = Min(all.Where(i => res.raw[i][closedLeft ? 1 : 0].Present).Select(i => (double)res.raw[i][closedLeft ? 1 : 0].Open));
            double rawWinkMed = Med(idx.Where(i => res.raw[i][closedLeft ? 0 : 1].Present).Select(i => (double)res.raw[i][closedLeft ? 0 : 1].Open));
            double fusedOtherMin = Min(all.Select(i => (double)Other(res.fus[i])));
            int fusedOtherZero = all.Count(i => Other(res.fus[i]) == 0);
            int winkShut = all.Count(i => Winker(res.ind[i]) == 0);
            // shut while the model had read it open (0.6 or more) for two frames: pulled by the other eye (one frame is the original's 90 ms blink minimum)
            bool OpenRead(int i) => i > 0 && res.raw[i][closedLeft ? 1 : 0].Open >= 0.6 && res.raw[i - 1][closedLeft ? 1 : 0].Open >= 0.6;
            int pulledOpen = all.Count(i => Other(res.ind[i]) == 0 && OpenRead(i));
            int fusedPulledOpen = all.Count(i => Other(res.fus[i]) == 0 && OpenRead(i));
            // Without a wink calibration the retrained model's dip of the open eye can still latch it (the user's report); the fix is
            // the Winks section's wink guard, checked on this recording in "Eye sections: the wink fix". Here: never worse than fused.
            Check(otherZero <= fusedOtherZero && winkMed == 0,
                  phase + " (" + all.Count + " frames, the closing included, no wink calibration): the open eye's lowest openness " + F2i(otherMin) + " (the model's own reading lowest " + F2i(rawOtherMin)
                  + "), shut in " + otherZero + " frames (" + pulledOpen + " of them while the model read it 0.6 or more open); the winking eye shut in " + winkShut + " frames, median while held " + F2i(winkMed) + " (model " + F2i(rawWinkMed)
                  + "). Fused mode: open eye lowest " + F2i(fusedOtherMin) + ", shut in " + fusedOtherZero + " frames (" + fusedPulledOpen + " while the model read it 0.6 or more open)");
        }
        foreach (var phase in new[] { "closed", "closed_tight" })
        {
            if (!results.TryGetValue(phase, out var res)) continue;
            var idx = Held(res.p).ToList();
            int both = idx.Count(i => res.ind[i].OpenL < 0.1 && res.ind[i].OpenR < 0.1), one = idx.Count(i => (res.ind[i].OpenL < 0.1) != (res.ind[i].OpenR < 0.1));
            Check(both >= 0.9 * idx.Count, phase + ": both eyes closed in " + both + " of " + idx.Count + " frames, one eye only in " + one
                  + " (max open L " + F2i(Max(idx.Select(i => (double)res.ind[i].OpenL))) + ", R " + F2i(Max(idx.Select(i => (double)res.ind[i].OpenR))) + ")");
        }
        foreach (var phase in new[] { "slow_blink", "blink_natural" })
        {
            if (!results.TryGetValue(phase, out var res)) continue;
            // blinks: spans where either eye is shut; per span when each eye shut and reopened, and whether an eye reopened and shut again
            (int blinks, int bothShut, int maxOnset, int maxReopen, int flickers, int oneFrames) Blinks(List<EyeOutput> o)
            {
                int n = 0, both = 0, mo = 0, mr = 0, fl = 0, one = 0;
                for (int i = 0; i < o.Count;)
                {
                    if (o[i].OpenL != 0 && o[i].OpenR != 0) { i++; continue; }
                    int j = i; while (j < o.Count && (o[j].OpenL == 0 || o[j].OpenR == 0)) j++;
                    n++;
                    int sl = -1, sr = -1, el = -1, er = -1;
                    for (int k = i; k < j; k++)
                    {
                        if (o[k].OpenL == 0) { if (sl < 0) sl = k; else if (o[k - 1].OpenL != 0) fl++; el = k; }
                        if (o[k].OpenR == 0) { if (sr < 0) sr = k; else if (o[k - 1].OpenR != 0) fl++; er = k; }
                        if ((o[k].OpenL == 0) != (o[k].OpenR == 0)) one++;
                    }
                    if (sl >= 0 && sr >= 0) { both++; mo = Math.Max(mo, Math.Abs(sl - sr)); mr = Math.Max(mr, Math.Abs(el - er)); }
                    i = j;
                }
                return (n, both, mo, mr, fl, one);
            }
            var o2 = res.ind;
            var bi = Blinks(o2); var bf = Blinks(res.fus);
            // natural blinks must stay paired; the slow ramp crosses the eyelid threshold at different times when the model reads the eyes apart
            bool strict = phase == "blink_natural";
            Check(bi.blinks > 0 && bi.flickers == 0 && (!strict || bi.bothShut == bi.blinks && bi.maxOnset <= 2 && bi.maxReopen <= 3),
                  phase + ": " + bi.blinks + " blinks, both eyes shut in " + bi.bothShut + "; shut at most " + bi.maxOnset + " frames apart, reopened at most " + bi.maxReopen
                  + " frames apart, " + bi.flickers + " reopen-and-shut flickers, " + bi.oneFrames + " frames one eye only; fused mode " + bf.blinks + " blinks, both in " + bf.bothShut
                  + ", " + bf.maxOnset + " / " + bf.maxReopen + " frames apart, " + bf.flickers + " flickers, " + bf.oneFrames + " frames one only");
        }
        foreach (var (phase, squint) in new[] { ("squint", true), ("wide", false), ("open_relaxed", false) })
        {
            if (!results.TryGetValue(phase, out var res)) continue;
            var idx = Held(res.p).ToList();
            double l = Med(idx.Select(i => (double)(squint ? res.ind[i].SquintL : res.ind[i].WideL))), r = Med(idx.Select(i => (double)(squint ? res.ind[i].SquintR : res.ind[i].WideR)));
            double rl = Med(idx.Select(i => (double)(squint ? res.raw[i][0].Squint : res.raw[i][0].Wide))), rr = Med(idx.Select(i => (double)(squint ? res.raw[i][1].Squint : res.raw[i][1].Wide)));
            double fl2 = Med(idx.Select(i => (double)(squint ? res.fus[i].SquintL : res.fus[i].WideL))), fr2 = Med(idx.Select(i => (double)(squint ? res.fus[i].SquintR : res.fus[i].WideR)));
            double ol = Med(idx.Select(i => (double)res.ind[i].OpenL)), or = Med(idx.Select(i => (double)res.ind[i].OpenR));
            double rol = Med(idx.Select(i => (double)res.raw[i][0].Open)), ror = Med(idx.Select(i => (double)res.raw[i][1].Open));
            Check(!double.IsNaN(l) && !double.IsNaN(r), phase + ": " + (squint ? "squint" : "wide") + " median L " + F2i(l) + ", R " + F2i(r) + " (model L " + F2i(rl) + ", R " + F2i(rr)
                  + "; fused L " + F2i(fl2) + ", R " + F2i(fr2) + "), openness L " + F2i(ol) + ", R " + F2i(or) + " (model L " + F2i(rol) + ", R " + F2i(ror) + ")");
        }
    }

    // ------------------------------------------------------------------ overlays

    /// <summary>A probe whose gaze yaw is the sum of channel 0 over model cell (row 2, col 1), so greying that cell moves it; counts runs.</summary>
    sealed class FakeProbe : IEyeProbe
    {
        public static int Runs, Disposed;
        public int Size => 112;
        public float GazeScaleDeg => 20;
        public float[][] Run(float[] input, int n)
        {
            Interlocked.Increment(ref Runs);
            int count = 112 * 112, per = 2 * count;
            var gaze = new float[n * 2]; var lv = new float[n * 2]; var open = new float[n]; var z = new float[n];
            for (int i = 0; i < n; i++)
            {
                double s = 0;
                for (int y = 32; y < 48; y++) for (int x = 16; x < 32; x++) s += input[i * per + y * 112 + x];
                gaze[i * 2] = (float)(s / 256.0); open[i] = (float)(input[i * per + 100 * 112 + 100]);
            }
            return new[] { gaze, lv, open, z, z };
        }
        public void Dispose() => Interlocked.Increment(ref Disposed);
    }

    sealed class FakeProbeSource : IEyeProbeSource
    {
        public int Version { get; set; } = 1;
        /// <summary>Probe sessions opened so far.</summary>
        public int Created;
        public IEyeProbe CreateProbe() { Interlocked.Increment(ref Created); return new FakeProbe(); }
    }

    static void EyeOverlayGeometryAndPupil()
    {
        EyeOverlayGeometry.Arrow(56, 56, 0, 0, 112, out double x0, out double y0);
        EyeOverlayGeometry.Arrow(56, 56, 30, 0, 112, out double xr, out double yr);
        EyeOverlayGeometry.Arrow(56, 56, 0, 30, 112, out double xu, out double yu);
        EyeOverlayGeometry.Arrow(40, 60, -15, -15, 112, out double xd, out double yd);
        EyeOverlayGeometry.Arrow(56, 56, 80, 0, 112, out double xc, out double yc);
        Check(x0 == 56 && y0 == 56 && Math.Abs(xr - (56 - 44.8)) < 1e-9 && yr == 56 && xu == 56 && Math.Abs(yu - (56 - 44.8)) < 1e-9
              && Math.Abs(xd - (40 + 22.4)) < 1e-9 && Math.Abs(yd - (60 + 22.4)) < 1e-9 && Math.Abs(xc - 0) < 1e-9,
              "gaze arrow: no length at 0°; 30° is 0.4 of the image; right gaze points left in the image (the cameras face the eyes), up is up; capped at half the image");
        EyeOverlayGeometry.LidLines(50, 1.0, 112, out double up1, out double lo1);
        EyeOverlayGeometry.LidLines(50, 0.0, 112, out double up0, out double lo0);
        Check(up1 < up0 && up0 < 50 && lo1 == lo0 && lo1 > 50, "openness lid lines: the upper line lower for a closed eye, the lower line fixed");
        EyeOverlayGeometry.WideLine(50, 0.0, 112, out double wn0, out double ww0);
        EyeOverlayGeometry.WideLine(50, 0.5, 112, out double wn5, out double ww5);
        EyeOverlayGeometry.WideLine(50, 1.0, 112, out double wn1, out double ww1);
        EyeOverlayGeometry.WideLine(50, 3.0, 112, out _, out double wwOver);
        EyeOverlayGeometry.WideLine(50, double.NaN, 112, out _, out double wwNaN);
        Check(wn0 == up1 && ww0 == wn0 && wn5 == wn0 && wn1 == wn0 && ww5 < ww0 && ww1 < ww5 && Math.Abs(ww1 - (wn1 - 11.2)) < 1e-9 && wwOver == ww1 && wwNaN == ww0,
              "wide line: the neutral line is the fully open upper lid line, the wide line rises above it with the wide reading up to a tenth of the image, and stays within 0..1");
        Check(!new EyeOverlayData { HasModel = true, Wide = 0.02 }.ShowsWide && new EyeOverlayData { HasModel = true, Wide = 0.5 }.ShowsWide
              && !new EyeOverlayData { HasModel = false, Wide = 0.9 }.ShowsWide && !new EyeOverlayData { HasModel = true, Wide = double.NaN }.ShowsWide,
              "the wide line is drawn only for a model that reads wide at all");

        // the blob search, ported from pupil.py: its own choice (EyePupil.Measure) on a synthetic image
        var img = new byte[112 * 112];
        for (int y = 0; y < 112; y++) for (int x = 0; x < 112; x++)
        {
            double d = Math.Sqrt((x - 61.0) * (x - 61.0) + (y - 47.0) * (y - 47.0));
            img[y * 112 + x] = (byte)(d < 7 ? 25 : 120 + x / 4);
        }
        var fix = EyePupil.Measure(img, 112, 112);
        Check(fix.HasValue && fix.Value.X == 61 && fix.Value.Y == 47 && Math.Abs(fix.Value.Diameter - 11.11324596323283) < 1e-9 && EyePupil.Measure(new byte[112 * 112], 112, 112) == null,
              "pupil search: a dark disc of radius 7 found at its centre, 11.11 px across (the blob under the darkest level + 12, as pupil.py gives); a flat image has none");

        // against Dream Air Eye Tracking's pupil.py on the user's frames
        string py = EyePython();
        if (py == null) { Console.WriteLine("  SKIP pupil.py comparison: no Python venv (set DAE_EYE_PYTHON)"); return; }
        string original = OriginalToolsDir;
        if (original == null) { Console.WriteLine("  SKIP pupil.py comparison: the original's repository is not here (set DAE_EYE_ORIGINAL_DIR)"); return; }
        var recs = EyeUserRecordings();
        if (recs.Count == 0) { Console.WriteLine("  SKIP pupil.py comparison: no recordings of the user's"); return; }
        var frames = RecordingFrames(recs[0], 20).Select(f => f.Img).Take(80).ToList();
        string raw = Path.Combine(sandbox, "eye-pupil", "frames.u8");
        Directory.CreateDirectory(Path.GetDirectoryName(raw));
        File.WriteAllBytes(raw, frames.SelectMany(f => f).ToArray());
        string outText = RunPythonIn(original, py, "import json, numpy as np\nfrom eyetrack.pupil import measure_pupil\n"
            + "a = np.fromfile(sys.argv[1], np.uint8).reshape(-1, 112, 112)\n"
            + "print(json.dumps([None if m is None else [float(m[0]), float(m[1][0]), float(m[1][1])] for m in (measure_pupil(x) for x in a)]))\n", raw);
        var want = (object[])new JavaScriptSerializer().DeserializeObject(outText.Trim().Split('\n').Last());
        int found = 0, same = 0; double worst = 0;
        for (int i = 0; i < frames.Count; i++)
        {
            var got = EyePupil.Measure(frames[i], 112, 112);
            var w = want[i] as object[];
            if ((w == null) != (got == null)) continue;
            if (w == null) { same++; continue; }
            found++;
            double d = Math.Max(Math.Abs(got.Value.Diameter - GD(w[0])), Math.Max(Math.Abs(got.Value.X - GD(w[1])), Math.Abs(got.Value.Y - GD(w[2]))));
            worst = Math.Max(worst, d);
            if (d < 1e-6) same++;
        }
        Check(same == frames.Count && found > 5, "pupil search against pupil.py's measure_pupil on " + frames.Count + " of the user's frames (" + Path.GetFileName(recs[0]) + ", model input, unmirrored): "
              + same + " identical (" + found + " with a pupil, worst difference " + worst.ToString("g3", CultureInfo.InvariantCulture) + " px)");
    }

    static void EyeOverlayHeatmapWorker()
    {
        // the heatmap itself, with a probe that only looks at model cell (row 2, col 1)
        var img = new byte[112 * 112];
        for (int i = 0; i < img.Length; i++) img[i] = (byte)(40 + (i * 7919) % 180);
        var hm = EyeOcclusion.Compute(new FakeProbe(), img, img);
        int argL = Array.IndexOf(hm.Gaze[0], hm.Gaze[0].Max()), argR = Array.IndexOf(hm.Gaze[1], hm.Gaze[1].Max());
        Check(hm.Batch == 100 && argL == 2 * 7 + 1 && argR == 2 * 7 + 5 && hm.Gaze[0].Count(v => v > 1e-4) == 1,
              "occlusion heatmap: one batch of 100 (each eye whole + 49 greyed cells); the cell that moves the gaze, shown unmirrored for the right eye (cell " + argL + " left, " + argR + " right)");

        // lifecycle: only while the overlays and the heatmap are on, shown, over the model input; at most 3 a second
        EnsureWpfApp();
        var tap = new EyeLiveTap { Probe = new FakeProbeSource() };
        var saved = new List<bool>(); var savedHeat = new List<bool>();
        var view = new EyeLiveView(() => tap, () => "Tracking", () => "", false, v => saved.Add(v), false, v => savedHeat.Add(v));
        double t = EyeEngine.Now;
        long seq = 0;
        void Pump(double seconds)
        {
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed.TotalSeconds < seconds)
            {
                t = Math.Max(t + 1 / 30.0, EyeEngine.Now);
                if (tap.Due(t)) { var s = LiveCnnSnapshot(++seq, new EyeGateCounters()); s.T = EyeEngine.Now; tap.Publish(s); }
                view.Refresh();
                System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);
                Thread.Sleep(33);
            }
        }
        int before = FakeProbe.Runs;
        view.Refresh();
        Pump(0.8);
        Check(view.Worker == null && FakeProbe.Runs == before && view.Watching, "overlays off: no heatmap worker, no extra inference");
        var toggle = (ToggleButton)view.FindName("OverlaysToggle");
        var heat = (ToggleButton)view.FindName("HeatmapToggle");
        Check(heat.Visibility == Visibility.Collapsed && heat.IsChecked != true, "overlays off: no Heatmap switch shown, the heatmap off by default");
        toggle.IsChecked = true;
        before = FakeProbe.Runs;
        Pump(0.8);
        Check(view.Worker == null && FakeProbe.Runs == before && ((FakeProbeSource)tap.Probe).Created == 0 && heat.Visibility == Visibility.Visible
              && ((FrameworkElement)view.FindName("HeatmapKindBar")).Visibility == Visibility.Collapsed && !((TextBlock)view.FindName("OverlayText")).Text.Contains("Heatmap"),
              "overlays on, heatmap off (the default): the Heatmap switch shown, no Gaze/Openness choice, no heatmap worker, no probe session opened, no extra inference");
        heat.IsChecked = true;
        Pump(0.2);
        var worker = view.Worker;
        before = FakeProbe.Runs;
        var sw2 = Stopwatch.StartNew();
        Pump(2.0);
        double secs = sw2.Elapsed.TotalSeconds;
        long runs = FakeProbe.Runs - before;
        Check(worker != null && runs >= 3 && runs <= Math.Ceiling(secs * EyeLiveView.HeatmapHz) + 1 && saved.SequenceEqual(new[] { true }) && savedHeat.SequenceEqual(new[] { true })
              && ((FrameworkElement)view.FindName("HeatmapKindBar")).Visibility == Visibility.Visible,
              "heatmap on: a heatmap worker, " + runs + " heatmaps in " + secs.ToString("0.0", CultureInfo.InvariantCulture) + " s (cap " + EyeLiveView.HeatmapHz + " a second), the Gaze/Openness choice shown; both switches saved");
        ((FakeProbeSource)tap.Probe).Version = 2;
        Pump(0.8);
        Check(worker.ProbeBuilds == 2, "a model reload in the engine: the probe session is rebuilt (" + worker.ProbeBuilds + " sessions)");
        ((RadioButton)view.FindName("ShowCamera")).IsChecked = true;
        Pump(0.1);
        Check(view.Worker == null, "camera images shown: no heatmap worker");
        ((RadioButton)view.FindName("ShowInput")).IsChecked = true;
        Pump(0.2);
        int disposedBefore = FakeProbe.Disposed;
        view.Stop();
        before = FakeProbe.Runs;
        Thread.Sleep(800);
        Check(view.Worker == null && FakeProbe.Runs == before && FakeProbe.Disposed > disposedBefore && !tap.Watched,
              "view hidden: the worker stops and its session is closed, no more inference");
        toggle.IsChecked = false;
        Check(saved.Last() == false, "switching the overlays off is saved too");
        heat.IsChecked = false;
        Check(savedHeat.Last() == false, "switching the heatmap off is saved too");

        // the choice in UiState and through EyeHost
        var json = new JavaScriptSerializer();
        var ui = json.Deserialize<UiState>(json.Serialize(new UiState { EyeLiveOverlays = true, EyeLiveHeatmap = true }));
        var rig = new EyeHostRig("eye-overlays") { TypeKey = "DreamAir" };
        var host = rig.Make();
        Check(!new UiState().EyeLiveHeatmap && !host.LiveHeatmap, "the heatmap is off in a fresh ui-state.json");
        host.LiveOverlays = true;
        host.LiveHeatmap = true;
        var fromHost = new EyeLiveView(host);
        Check(ui.EyeLiveOverlays && ui.EyeLiveHeatmap && rig.Ui.EyeLiveOverlays && rig.Ui.EyeLiveHeatmap && ((ToggleButton)fromHost.FindName("OverlaysToggle")).IsChecked == true
              && ((ToggleButton)fromHost.FindName("HeatmapToggle")).IsChecked == true,
              "the overlays and heatmap switches are kept in ui-state.json (EyeLiveOverlays, EyeLiveHeatmap) and a new live view opens with them");
        fromHost.Stop();
        host.Dispose();
    }

    /// <summary>A live view render with the overlays on, from the user's frames and model when they are there.</summary>
    static void EyeOverlayRender()
    {
        EnsureWpfApp();
        string keep = Path.Combine(Path.GetTempPath(), "dae-eye-liveview");
        var tap = new EyeLiveTap();
        EyeLiveSnapshot snap;
        EyeModel model = null;
        string source = "synthetic frames, fake probe";
        if (UserSessionThere(out string why))
        {
            var pairs = ReadSessionPairs(EyeUserSession);
            var p = pairs.First(x => x.Phase == "grid" && !x.Settle && x.TargetYaw > 10 && x.TargetPitch > 5);
            GrayFrame gl, gr;
            using (var fl = new FileStream(Path.Combine(EyeUserSession, "left.bin"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var fr = new FileStream(Path.Combine(EyeUserSession, "right.bin"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            { gl = EyePreprocess.Decode(ReadAt(fl, p.OffL, p.LenL)); gr = EyePreprocess.Decode(ReadAt(fr, p.OffR, p.LenR)); }
            model = new EyeModel(UserModelCopy(), "cpu", 1, runtimeRoot: EyeInRuntimeRoot);
            var raw = model.Predict(gl, gr);
            var cal = new EyeCalibration();
            var post = new EyePost(new EyeConfig());
            EyeOutput o = default;
            for (int i = 0; i < 30; i++) o = post.Process(cal.Apply(0, raw[0]), cal.Apply(1, raw[1]), 10 + i / 60.0);
            snap = new EyeLiveSnapshot
            {
                InputSize = 112, InputL = EyePreprocess.PrepU8(gl, false, 112), InputR = EyePreprocess.PrepU8(gr, true, 112), CameraL = gl, CameraR = gr,
                RawL = raw[0], RawR = raw[1], CalL = cal.Apply(0, raw[0]), CalR = cal.Apply(1, raw[1]), Out = o, Gate = post.Counters.Clone(),
                InferMs = model.LastRunMs, OutputFps = 120, CameraFpsL = 120, CameraFpsR = 120, Frame = 1,
            };
            tap.Probe = model;
            source = "the user's frame (grid dot at " + F1(p.TargetYaw) + "°, " + F1(p.TargetPitch) + "°) and model";

            // the heatmap's cost on the user's model, one CPU thread
            using (var probe = model.CreateProbe())
            {
                EyeOcclusion.Compute(probe, snap.InputL, snap.InputR);
                var ms = Enumerable.Range(0, 5).Select(_ => EyeOcclusion.Compute(probe, snap.InputL, snap.InputR).Ms).OrderBy(x => x).ToArray();
                Check(ms[2] > 0, "heatmap cost on the user's model: " + ms[2].ToString("0", CultureInfo.InvariantCulture) + " ms median (" + ms[0].ToString("0", CultureInfo.InvariantCulture) + "–"
                      + ms[4].ToString("0", CultureInfo.InvariantCulture) + ") for 100 images on one thread, about " + (ms[2] * EyeLiveView.HeatmapHz / 10).ToString("0", CultureInfo.InvariantCulture)
                      + " % of one core at " + EyeLiveView.HeatmapHz + " a second, only while the overlays are shown");
            }
        }
        else
        {
            Console.WriteLine("  (no user recording: " + why + "; rendering synthetic frames)");
            snap = LiveCnnSnapshot(1, new EyeGateCounters());
            tap.Probe = new FakeProbeSource();
        }
        snap.RawL.Wide = 0.7f; snap.RawR.Wide = 0f; // the left eye reads wide: the picture shows the wide line above the neutral one
        var view = new EyeLiveView(() => tap, () => "Tracking", () => "", true, null, true);
        view.Refresh();
        double t = EyeEngine.Now;
        long seq = 0;
        void Publish() { t += 0.1; if (tap.Due(t)) { snap.T = EyeEngine.Now; tap.Publish(Clone(snap, ++seq)); } view.Refresh(); }
        EyeLiveSnapshot Clone(EyeLiveSnapshot s, long n) => new EyeLiveSnapshot
        {
            InputSize = s.InputSize, InputL = s.InputL, InputR = s.InputR, CameraL = s.CameraL, CameraR = s.CameraR, RawL = s.RawL, RawR = s.RawR, CalL = s.CalL, CalR = s.CalR,
            Out = s.Out, Gate = s.Gate, InferMs = s.InferMs, OutputFps = s.OutputFps, CameraFpsL = s.CameraFpsL, CameraFpsR = s.CameraFpsR, Frame = n, T = EyeEngine.Now,
        };
        Publish();
        var sw = Stopwatch.StartNew();
        while (view.Worker?.Latest == null && sw.ElapsedMilliseconds < 10000) Thread.Sleep(20);
        Publish();
        var left = (EyeOverlayLayer)view.FindName("LeftOverlay");
        var right = (EyeOverlayLayer)view.FindName("RightOverlay");
        // the overlay data (finders, heatmap) comes from a worker thread a little after the snapshot: wait for both eyes' before drawing
        sw.Restart();
        while ((left.Data?.Heat == null || right.Data?.Heat == null) && sw.ElapsedMilliseconds < 15000) { Thread.Sleep(50); Publish(); }
        var bmp = RenderLive(view, 760);
        SavePng(bmp, Path.Combine(keep, "liveview-overlays.png"));
        var title = ((TextBlock)view.FindName("RightTitle")).Text;
        Check(left.Data != null && left.Data.ShowsWide && Math.Abs(left.Data.Wide - 0.7) < 1e-6 && left.Data.WideLineY < left.Data.NeutralLidY - 5 && !right.Data.ShowsWide,
              "a wide reading on the left eye gives its overlay a wide line well above the neutral one; the right eye (not wide) draws none");
        Check(view.Worker?.Latest != null && left.Data?.Heat != null && right.Data?.Heat != null && left.Data.HasModel && !title.Contains("mirrored")
              && ((TextBlock)view.FindName("OverlayText")).Text.Contains("Heatmap"),
              "render with the overlays on (" + source + "): heatmap, arrow and lid lines per eye, pupil circle " + (left.Data?.ShownPupil != null ? "shown" : "not found") + " left / "
              + (right.Data?.ShownPupil != null ? "shown" : "not found") + " right, the right eye titled plainly (\"" + title + "\"); " + Path.Combine(keep, "liveview-overlays.png"));
        // the right eye shown unmirrored: the displayed image is the camera frame resized without the mirror
        var shown = new byte[112 * 112];
        ((System.Windows.Media.Imaging.WriteableBitmap)((Image)view.FindName("RightImage")).Source).CopyPixels(shown, 112, 0);
        Check(model == null || shown.SequenceEqual(EyePreprocess.PrepU8(snap.CameraR, false, 112)), "Model input: the right eye shown as the camera sees it (the model still gets it mirrored)");
        view.Stop();
        model?.Dispose();
    }
}

static partial class Program
{
    /// <summary>A wink at a hard side look: the model reads the open eye wide (0.9) and the brow up; the open eye is sent as not wide.</summary>
    static void EyeWinkNotWide()
    {
        EyeConfig Gate(string mode, bool gate) { var c = Mode(mode); c.OutlierGate = gate; return c; }
        EyePred Wide() => EP(27, -4, 1.0, wide: 0.9);
        foreach (var mode in new[] { "independent", "fused" })
        {
            var s = new EyeStream(Gate(mode, true));
            s.Run(60, i => EP(27, -4), i => EP(27, -4));
            var open = s.Run(60, i => Wide(), i => EP(27, -4, 1.0, wide: 0.9)).Last();
            var wink = s.Run(90, i => Wide(), i => EP(27, -4, 0.0)).Last();
            Check(open.WideL > 0.8 && wink.WideL < 0.05 && wink.OpenR < 0.1 && wink.OpenL > 0.9,
                  mode + ": the left eye reads wide " + F2i(open.WideL) + " with the right open, and " + F2i(wink.WideL) + " once the right eye is shut in a wink (open " + F2i(wink.OpenL) + ")");
            var back = s.Run(90, i => Wide(), i => EP(27, -4, 1.0, wide: 0.9)).Last();
            Check(back.WideL > 0.8, mode + ": wide comes back when the wink ends (" + F2i(back.WideL) + ")");
        }
        // both eyes open: one eye far wider than the other (a hard side look reads one eye wide) is held to the other's reading and 0.4
        double Left(string mode, bool gate, double l, double r)
        {
            var q = new EyeStream(Gate(mode, gate));
            q.Run(60, i => EP(27, -4), i => EP(27, -4));
            return q.Run(90, i => EP(27, -4, 1.0, wide: l), i => EP(27, -4, 1.0, wide: r)).Last().WideL;
        }
        double lonely = Left("independent", true, 0.9, 0.0), both = Left("independent", true, 0.9, 0.9), near = Left("independent", true, 0.5, 0.3), off = Left("independent", false, 0.9, 0.0);
        Check(Math.Abs(lonely - 0.4) < 0.03 && both > 0.85 && Math.Abs(near - 0.5) < 0.03 && off > 0.85,
              "both eyes open: one reading wide 0.9 and the other 0 is sent as " + F2i(lonely) + " (the other's reading plus 0.4); both wide " + F2i(both) + "; 0.5 against 0.3 stays " + F2i(near) + "; gate off " + F2i(off));
        // ... unless the other eye squints: squint on one side and wide on the other is an expression of its own
        var sw = new EyeStream(Gate("independent", true));
        sw.Run(60, i => EP(27, -4), i => EP(27, -4));
        var sqw = sw.Run(90, i => EP(27, -4, 1.0, squint: 0.8), i => EP(27, -4, 1.0, wide: 0.9)).Last();
        Check(sqw.WideR > 0.85 && sqw.SquintL > 0.7, "left squinting, right wide: the right keeps its wide " + F2i(sqw.WideR) + " (left squint " + F2i(sqw.SquintL) + ")");
        // an eye the engine does not see at all (not present) is not a wink: the other eye's wide stands
        var ab = new EyeStream(Gate("independent", true));
        ab.Run(60, i => EP(27, -4), i => EP(27, -4));
        var lone = ab.Run(90, i => Wide(), i => default).Last();
        Check(lone.WideL > 0.8, "the other eye absent (not present): the open eye's wide stands (" + F2i(lone.WideL) + ")");
        // the original's post-processing exactly (fused, gate off) is unchanged
        var fr = new EyeStream(Gate("fused", false));
        fr.Run(60, i => EP(27, -4), i => EP(27, -4));
        var fw = fr.Run(90, i => Wide(), i => EP(27, -4, 0.0)).Last();
        Check(fw.WideL > 0.8, "fused with the outlier gate off (the original's behaviour) keeps its wide in a wink (" + F2i(fw.WideL) + ")");
    }
}
