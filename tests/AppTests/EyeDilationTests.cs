using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Diagnostics;
using System.Threading;
using DreamAirEye.Eye;

// Pupil dilation (EyeDilation, EyeDilationFilter, EyeDilationTracker, and the engine's PupilL / PupilR): the pupil-to-iris ratio on
// synthetic eyes, the smoothing, the worker thread, the engine's output, and the user's own recording, where the dots on a bright
// screen (phase grid_bright) make the pupils shrink.
static partial class Program
{
    /// <summary>The user's newest recording with a labels.csv (the app's own folder: it is never changed), null when there is none.</summary>
    static string NewestUserSession()
    {
        string dir = Path.Combine(EyeUserDir, "sessions");
        return Directory.Exists(dir) ? Directory.GetDirectories(dir).OrderByDescending(d => d).FirstOrDefault(d => File.Exists(Path.Combine(d, "labels.csv"))) : null;
    }

    static void EyeDilationSynthetic()
    {
        const double irisR = 17;
        var ratios = new List<double>();
        foreach (double pupilR in new[] { 5.0, 7.0, 9.0, 11.0 })
        {
            double ratio = EyeDilation.Ratio(SynthEye(112, 112, 56, 56, pupilR, irisR, true, false), 112);
            ratios.Add(ratio);
        }
        Check(ratios.All(r => !double.IsNaN(r)) && ratios.Zip(ratios.Skip(1), (a, b) => b > a).All(x => x),
              "synthetic eyes with the pupil growing from 5 to 11 px in a 17 px iris: found each time, the ratio grows (" + string.Join(", ", ratios.Select(r => r.ToString("0.00", CultureInfo.InvariantCulture))) + ")");
        Check(Enumerable.Range(0, 4).All(i => Math.Abs(ratios[i] - new[] { 5.0, 7.0, 9.0, 11.0 }[i] / irisR) < 0.1),
              "and it is the pupil's size over the iris's, within 0.1 of the drawn ratio");
        Check(double.IsNaN(EyeDilation.Ratio(SynthEye(112, 112, 56, 56, 11.5, 19, false, true), 112)) && double.IsNaN(EyeDilation.Ratio(null, 112)) && double.IsNaN(EyeDilation.Ratio(new byte[10], 112)),
              "a closed eye, no picture, a picture too short: no ratio (not a made-up one)");
        // the same eye, bigger in the picture (the camera nearer, or a crop): the same ratio
        double near = EyeDilation.Ratio(SynthEye(112, 112, 56, 56, 7.0 * 1.3, irisR * 1.3, true, false), 112);
        Check(!double.IsNaN(near) && Math.Abs(near - ratios[1]) < 0.06, "the same eye 30 % bigger in the picture: the same ratio (" + near.ToString("0.00", CultureInfo.InvariantCulture) + " against " + ratios[1].ToString("0.00", CultureInfo.InvariantCulture) + ")");
        Check(EyeDilation.Normalised(2) == 0 && EyeDilation.Normalised(8) == 1 && Math.Abs(EyeDilation.Normalised(5) - 0.5) < 1e-6 && EyeDilation.Normalised(1) == 0 && EyeDilation.Normalised(30) == 1 && float.IsNaN(EyeDilation.Normalised(double.NaN)),
              "2 mm is 0, 8 mm is 1, 5 mm is half, beyond that is clamped, unknown stays unknown");
        Check(Math.Abs(EyeDilation.Mm(0.5) - 5.85) < 1e-9, "a pupil half the iris is 5.85 mm (iris 11.7 mm)");
        var open = new EyeRaw { Present = true, Open = 0.95f, Squint = 0.1f };
        Check(EyeDilation.Measurable(open) && !EyeDilation.Measurable(new EyeRaw { Present = false, Open = 0.95f }) && !EyeDilation.Measurable(new EyeRaw { Present = true, Open = 0.5f })
              && !EyeDilation.Measurable(new EyeRaw { Present = true, Open = 0.95f, Squint = 0.6f }),
              "measured only while the eye is seen, open and not squinting");
    }

    static void EyeDilationFilterBehaviour()
    {
        var f = new EyeDilationFilter();
        Check(double.IsNaN(f.Value(0)), "nothing measured: unknown");
        f.Add(0.5, 0); f.Add(0.5, 0.1); f.Add(0.5, 0.2);
        f.Add(0.9, 0.3); // a glint taken for a pupil
        Check(Math.Abs(f.Value(0.3) - 0.5) < 0.01, "one wrong sample among steady ones moves nothing (median of the last five): " + f.Value(0.3).ToString("0.000", CultureInfo.InvariantCulture));
        for (int i = 0; i < 40; i++) f.Add(0.3, 0.4 + i * 0.083);
        double settled = f.Value(0.4 + 39 * 0.083);
        Check(Math.Abs(settled - 0.3) < 0.01, "a real change settles on the new value (" + settled.ToString("0.000", CultureInfo.InvariantCulture) + ")");
        // it follows over about half a second, not in one step
        var g = new EyeDilationFilter();
        for (int i = 0; i < 10; i++) g.Add(0.6, i * 0.083);
        double t = 10 * 0.083;
        for (int i = 0; i < 5; i++) { g.Add(0.3, t); t += 0.083; } // five new samples: the median has moved
        double mid = g.Value(t);
        Check(mid < 0.6 && mid > 0.3, "the change is followed over a moment, not in one step (" + mid.ToString("0.000", CultureInfo.InvariantCulture) + " between 0.6 and 0.3)");
        Check(!double.IsNaN(f.Value(0.4 + 39 * 0.083 + 2.5)) && double.IsNaN(f.Value(0.4 + 39 * 0.083 + 3.5)), "no sample for 3 s: unknown again");
        f.Add(double.NaN, 100);
        Check(double.IsNaN(f.Value(100)), "a missing sample adds nothing");
        f.Add(0.55, 200);
        Check(Math.Abs(f.Value(200) - 0.55) < 0.05, "after a long gap the first sample is taken as it is (the old value is not blended in)");
        f.Reset();
        Check(double.IsNaN(f.Value(200)), "reset: unknown");
    }

    static EyeSlipOffset NoSlip => default;

    static GrayFrame EyeFrame(double pupilR, double irisR = 17, bool closed = false) => new GrayFrame(112, 112, SynthEye(112, 112, 56, 56, pupilR, irisR, true, closed)) { T = EyeEngine.Now };

    static void EyeDilationTrackerBehaviour()
    {
        var input = EyeInputSpec.WholeFrame(112);
        using (var tr = new EyeDilationTracker())
        {
            tr.Read(0, out float l0, out float r0);
            Check(float.IsNaN(l0) && float.IsNaN(r0), "nothing offered: unknown for both eyes");
            double t = 1000; // the tracker uses the time it is given
            var big = EyeFrame(11); var small = EyeFrame(6);
            bool ok = LiveUntil(() =>
            {
                tr.Offer(t, small, big, NoSlip, NoSlip, input, true, true, true, true); t += 0.1;
                tr.Read(t, out float a, out float b);
                return b - a > 0.3f; // until the right eye has a value of its own (until then it takes the left's)
            }, 6000);
            tr.Read(t, out float l, out float r);
            Check(ok && l < r && Math.Abs(l - 0.40) < 0.15 && Math.Abs(r - 0.92) < 0.15, "a small pupil on the left, a big one on the right: each its own, on the worker thread (left " + l.ToString("0.00", CultureInfo.InvariantCulture) + ", right " + r.ToString("0.00", CultureInfo.InvariantCulture) + ")");

            // an eye that cannot be measured now (squinting) takes the other's: the pupils react together
            LiveUntil(() => { tr.Offer(t, small, big, NoSlip, NoSlip, input, true, true, false, true); t += 0.1; tr.Read(t, out float a, out float b); return Math.Abs(a - b) < 1e-6; }, 3000);
            tr.Read(t, out l, out r);
            Check(Math.Abs(l - r) < 1e-6 && !float.IsNaN(l), "the left eye is squinting: it takes the right one's value, not a made-up one");

            // an eye with nobody in front of its camera is forgotten at once
            tr.Offer(t + 0.5, small, big, NoSlip, NoSlip, input, false, false, false, false);
            tr.Read(t + 0.5, out l, out r);
            Check(float.IsNaN(l) && float.IsNaN(r), "no eye in front of either camera: unknown at once");
        }
    }

    /// <summary>The engine puts the measurement in its output: it follows the pupil, and is NaN with the switch off.</summary>
    static void EyeDilationEngine()
    {
        foreach (bool pupils in new[] { true, false })
        {
            var l = new LiveFrames(); var r = new LiveFrames();
            var cfg = new EyeConfig { PairWaitMs = 2, Pupils = pupils };
            using (var engine = new EyeEngine(cfg, new FakeModel(), l, r, new EyeCalibration(), null))
            {
                engine.Start();
                void Pump(int ms, double pupilR)
                {
                    var px = SynthEye(112, 112, 56, 56, pupilR, 17, true, false);
                    var sw = Stopwatch.StartNew();
                    while (sw.ElapsedMilliseconds < ms) { l.PushImage(px, 112, 112); r.PushImage(px, 112, 112); Thread.Sleep(8); }
                }
                if (!pupils)
                {
                    Pump(1500, 7);
                    var off = engine.Latest;
                    Check(off.Frame > 0 && float.IsNaN(off.PupilL) && float.IsNaN(off.PupilR), "Send pupil size off: the output has no pupil");
                    continue;
                }
                bool got = false;
                var sw2 = Stopwatch.StartNew();
                while (!got && sw2.ElapsedMilliseconds < 8000) { Pump(300, 7); got = !float.IsNaN(engine.Latest.PupilL); }
                float small = engine.Latest.PupilL;
                Check(got && Math.Abs(small - 0.47) < 0.15 && Math.Abs(engine.Latest.PupilR - small) < 0.15, "the engine's output carries the pupil: a 7 px pupil in a 17 px iris reads about 0.47 (" + small.ToString("0.00", CultureInfo.InvariantCulture) + ")");
                bool grew = false;
                sw2.Restart();
                while (!grew && sw2.ElapsedMilliseconds < 8000) { Pump(300, 11); grew = engine.Latest.PupilL > 0.8f; }
                Check(grew, "the pupil dilates to 11 px: the output follows it up (" + engine.Latest.PupilL.ToString("0.00", CultureInfo.InvariantCulture) + ")");
                // the contract A block carries it as 'has pupil', for VRCFaceTracking's module
                var block = EyeShmBlock.FromOutput(engine.Latest, cfg, 2, "DreamAir");
                Check((block.Flags & EyeShmBlock.Flag.HasPupil) != 0 && Math.Abs(block.PupilL - engine.Latest.PupilL) < 1e-6, "and the shared-memory block says it has a pupil, with that value");
            }
        }
    }

    static void EyeDilationUserRecording()
    {
        string session = NewestUserSession();
        if (session == null || !File.Exists(Path.Combine(EyeUserDir, "model.onnx"))) { Console.WriteLine("  SKIP the user's recording: no recording with a labels.csv and model in " + EyeUserDir); return; }
        var pairs = ReadSessionPairs(session);
        // per phase and eye: the ratios of the frames the engine would measure (the model's openness and squint gates)
        var measured = new Dictionary<string, List<double>[]>();
        var frames = new Dictionary<string, int[]>(); // pairs, open frames per eye
        var sw = Stopwatch.StartNew();
        using (var model = new EyeModel(UserModelCopy(), "cpu", 2, runtimeRoot: EyeInRuntimeRoot))
        using (var fl = new FileStream(Path.Combine(session, "left.bin"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (var fr = new FileStream(Path.Combine(session, "right.bin"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            var input = model.Input;
            for (int k = 0; k < pairs.Count; k += 6)
            {
                var p = pairs[k];
                if (p.Settle || (p.Phase != "grid" && p.Phase != "grid_bright" && p.Phase != "grid_inner" && p.Phase != "slip_push" && p.Phase != "smile" && p.Phase != "laugh" && p.Phase != "lid_75" && p.Phase != "closed")) continue;
                if (!measured.ContainsKey(p.Phase)) { measured[p.Phase] = new[] { new List<double>(), new List<double>() }; frames[p.Phase] = new int[3]; }
                var gl = EyePreprocess.Decode(ReadAt(fl, p.OffL, p.LenL)); var gr = EyePreprocess.Decode(ReadAt(fr, p.OffR, p.LenR));
                var raw = model.Predict(gl, gr);
                frames[p.Phase][0]++;
                for (int e = 0; e < 2; e++)
                {
                    if (!EyeDilation.Measurable(raw[e])) continue;
                    frames[p.Phase][1 + e]++;
                    measured[p.Phase][e].Add(EyeDilation.Ratio(input.Prep(e == 0 ? gl : gr, e == 1), input.Size));
                }
            }
        }
        double Median(List<double> l) { var a = l.Where(v => !double.IsNaN(v)).OrderBy(v => v).ToArray(); return a.Length == 0 ? double.NaN : a[a.Length / 2]; }
        string F(double v) => double.IsNaN(v) ? "–" : v.ToString("0.00", CultureInfo.InvariantCulture);
        Console.WriteLine("  (" + frames.Values.Sum(f => f[0]) + " frame pairs through the model and the finders in " + sw.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s)");
        foreach (var ph in measured.Keys.OrderBy(k => k))
            Console.WriteLine("    " + ph.PadRight(12) + " pairs " + frames[ph][0] + ", measurable L/R " + frames[ph][1] + "/" + frames[ph][2] + ", median ratio L " + F(Median(measured[ph][0])) + " R " + F(Median(measured[ph][1])));
        if (!measured.ContainsKey("grid") || !measured.ContainsKey("grid_bright")) { Console.WriteLine("  SKIP the bright-screen check: this recording has no grid and grid_bright phases"); return; }
        for (int e = 0; e < 2; e++)
        {
            string eye = e == 0 ? "left" : "right";
            double dark = Median(measured["grid"][e]), bright = Median(measured["grid_bright"][e]);
            int found = measured["grid"][e].Count(v => !double.IsNaN(v)), n = Math.Max(1, frames["grid"][1 + e]);
            Check(found >= 0.3 * n, "the " + eye + " eye on the dark dots: the pupil and iris are found in " + (100.0 * found / n).ToString("0") + " % of the measurable frames (at least 30 %)");
            Check(dark >= 0.4 && dark <= 0.75, "the " + eye + " eye on the dark dots: the pupil is " + F(dark) + " of the iris, " + (EyeDilation.Mm(dark)).ToString("0.0", CultureInfo.InvariantCulture) + " mm (a human pupil in a dim room, 0.4 to 0.75)");
            Check(bright < 0.8 * dark, "the " + eye + " eye on the bright screen: the pupil is smaller, " + F(bright) + " against " + F(dark) + " (less than 80 %)");
        }
        // (not the smile and laugh: they are recorded with the eyes open, so a measured pupil there is right, and how much of it shows depends on the person)
        foreach (var ph in new[] { "lid_75", "closed" })
            if (measured.ContainsKey(ph))
                Check(frames[ph][1] + frames[ph][2] <= (ph == "lid_75" ? 0.5 : 0.25) * 2 * frames[ph][0], "a " + ph + " (the lid or cheek covers the pupil) is hardly measured at all: " + (frames[ph][1] + frames[ph][2]) + " of " + 2 * frames[ph][0] + " eye frames");
    }
}
