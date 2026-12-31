using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using DreamAirEye.Eye;

// Eye tracking slice S1: camera stream, preprocessing and the CNN in ONNX Runtime, against golden data from the original's
// Python (tests\eye-golden\make_input_golden.py: OpenCV 5.1, numpy 2.5, ORT 1.32).
static partial class Program
{
    static string EyeInGoldenDir => Path.Combine(RepoRoot(), "tests", "AppTests", "eye-input-golden");
    /// <summary>ORT is extracted outside the sandbox (its DLLs stay loaded, so the sandbox could not be deleted) and reused.</summary>
    static string EyeInRuntimeRoot => Path.Combine(Path.GetTempPath(), "dae-test-eye-runtime");

    sealed class EyeInGolden
    {
        public List<string> Eye = new List<string>();
        public List<byte[]> Jpeg = new List<byte[]>(), Gray = new List<byte[]>(), U8 = new List<byte[]>();
        public List<int> Width = new List<int>(), Height = new List<int>();
        public List<string[]> Norm = new List<string[]>();
        public List<int[]> ResizeCases = new List<int[]>();
        public List<byte[]> ResizeSrc = new List<byte[]>(), ResizeDst = new List<byte[]>();
    }

    static EyeInGolden eyeInGolden;

    static EyeInGolden LoadEyeInGolden()
    {
        if (eyeInGolden != null) return eyeInGolden;
        var g = new EyeInGolden();
        byte[] frames = File.ReadAllBytes(PrivateData("frames.bin"));
        byte[] Gz(string path) { using (var f = new GZipStream(File.OpenRead(path), CompressionMode.Decompress)) using (var m = new MemoryStream()) { f.CopyTo(m); return m.ToArray(); } }
        byte[] gray = Gz(PrivateData("gray.bin.gz")), u8 = Gz(PrivateData("u8.bin.gz")), resize = Gz(PrivateData("resize.bin.gz"));
        int gAt = 0, uAt = 0;
        foreach (var line in File.ReadAllLines(PrivateData("frames.csv")).Skip(1))
        {
            var c = line.Split(',');
            int off = int.Parse(c[3]), len = int.Parse(c[4]), w = int.Parse(c[5]), h = int.Parse(c[6]);
            g.Eye.Add(c[1]); g.Width.Add(w); g.Height.Add(h);
            g.Jpeg.Add(frames.Skip(off).Take(len).ToArray());
            g.Gray.Add(gray.Skip(gAt).Take(w * h).ToArray()); gAt += w * h;
            g.U8.Add(u8.Skip(uAt).Take(112 * 112).ToArray()); uAt += 112 * 112;
        }
        g.Norm = File.ReadAllLines(PrivateData("norm.csv")).Skip(1).Select(l => l.Split(',')).ToList();
        int rAt = 0;
        foreach (var line in File.ReadAllLines(PrivateData("resize.csv")).Skip(1))
        {
            var c = line.Split(',').Select(int.Parse).ToArray();
            g.ResizeCases.Add(c);
            g.ResizeSrc.Add(resize.Skip(rAt).Take(c[0] * c[1]).ToArray()); rAt += c[0] * c[1];
            g.ResizeDst.Add(resize.Skip(rAt).Take(c[2] * c[3]).ToArray()); rAt += c[2] * c[3];
        }
        return eyeInGolden = g;
    }

    static string EyeInBits(float v) => BitConverter.ToUInt32(BitConverter.GetBytes(v), 0).ToString("x8");

    static void EyeInputPreprocessing()
    {
        var g = LoadEyeInGolden();
        Check(g.Jpeg.Count == 16 && g.Width.All(w => w == 200) && g.Height.All(h => h == 200), "golden: 16 recorded Dream Air frames, 200 x 200 (8 left/right pairs)");

        // JPEG decode (GDI+) against cv2.imdecode(IMREAD_GRAYSCALE)
        int worst = 0, differing = 0, decoded = 0;
        for (int i = 0; i < g.Jpeg.Count; i++)
        {
            var d = EyePreprocess.Decode(g.Jpeg[i]);
            if (d == null || d.Width != g.Width[i] || d.Height != g.Height[i]) continue;
            decoded++;
            for (int p = 0; p < d.Pixels.Length; p++) { int diff = Math.Abs(d.Pixels[p] - g.Gray[i][p]); if (diff > 0) differing++; worst = Math.Max(worst, diff); }
        }
        Check(decoded == 16 && worst <= 2, "JPEG to grey matches OpenCV within 2 grey levels (worst " + worst + ", " + differing + " of " + 16 * 40000 + " pixels differ)");
        EyePreprocess.Decode(g.Jpeg[0].Take(g.Jpeg[0].Length / 2).ToArray()); // a cut-off JPEG: GDI+ may fill the rest; it must not throw
        Check(EyePreprocess.Decode(new byte[] { 0xFF, 0xD8, 1, 2, 3, 0xFF, 0xD9 }) == null && EyePreprocess.Decode(new byte[0]) == null, "bytes that are no JPEG decode to null, never an exception");

        // prep_u8: INTER_AREA 200 -> 112 and the right eye mirrored, from OpenCV's own decode: exact
        int wrong = 0, wrongPixels = 0;
        for (int i = 0; i < g.Gray.Count; i++)
        {
            var u = EyePreprocess.PrepU8(new GrayFrame(200, 200, g.Gray[i]), g.Eye[i] == "right", 112);
            int bad = u.Where((v, p) => v != g.U8[i][p]).Count();
            if (bad > 0) { wrong++; wrongPixels += bad; }
        }
        Check(wrong == 0, "resize to 112 (INTER_AREA) and mirroring are bit-identical to prep_u8 on all 16 frames" + (wrong > 0 ? " (" + wrong + " frames, " + wrongPixels + " pixels differ)" : ""));

        // end to end from the JPEG: only the decoder's differences remain
        int e2e = 0;
        for (int i = 0; i < g.Jpeg.Count; i++)
        {
            var u = EyePreprocess.PrepU8(EyePreprocess.Decode(g.Jpeg[i]), g.Eye[i] == "right", 112);
            for (int p = 0; p < u.Length; p++) e2e = Math.Max(e2e, Math.Abs(u[p] - g.U8[i][p]));
        }
        Check(e2e <= 2, "JPEG to 112 x 112 within 2 grey levels of Python (worst " + e2e + ")");

        // cv2.resize(INTER_AREA) at other sizes: exact when shrinking (general and integer ratios), within 1 when enlarging
        for (int k = 0; k < g.ResizeCases.Count; k++)
        {
            var c = g.ResizeCases[k];
            var dst = new byte[c[2] * c[3]];
            EyePreprocess.ResizeArea(g.ResizeSrc[k], c[0], c[1], dst, c[2], c[3]);
            int bad = 0, max = 0;
            for (int p = 0; p < dst.Length; p++) { int diff = Math.Abs(dst[p] - g.ResizeDst[k][p]); if (diff > 0) bad++; max = Math.Max(max, diff); }
            bool shrink = c[0] >= c[2] && c[1] >= c[3];
            Check(shrink ? bad == 0 : max <= 1, string.Format("INTER_AREA {0}x{1} -> {2}x{3}: {4} (worst {5}, {6} pixels differ)", c[0], c[1], c[2], c[3], shrink ? "exact" : "within 1", max, bad));
        }

        // normalize: numpy's float32 mean and population std, and the normalised values, bit for bit
        int normBad = 0;
        var buffer = new float[2 * 112 * 112];
        for (int i = 0; i < g.U8.Count; i++)
        {
            EyePreprocess.Normalize(g.U8[i], 112 * 112, buffer, 0, out float mean, out float std);
            var n = g.Norm[i];
            if (EyeInBits(mean) != n[1] || EyeInBits(std) != n[2] || EyeInBits(buffer[0]) != n[3] || EyeInBits(buffer[112 * 112 - 1]) != n[4]) normBad++;
        }
        Check(normBad == 0, "per-image (x - mean) / max(std, 4) bit-identical to numpy's float32 on all 16 frames" + (normBad > 0 ? " (" + normBad + " differ)" : ""));
        EyePreprocess.ToInput(g.U8[1], 112 * 112, true, buffer, 0);
        Check(buffer.Skip(112 * 112).All(v => v == 1f), "second channel: 1 for the right eye");
        var flat = Enumerable.Repeat((byte)77, 112 * 112).ToArray();
        EyePreprocess.ToInput(flat, 112 * 112, false, buffer, 0);
        Check(buffer.Take(112 * 112).All(v => v == 0f) && buffer.Skip(112 * 112).All(v => v == 0f), "a flat image normalises to 0 (std floor 4, no division by zero); left eye id 0");
    }

    static Dictionary<string, object> EyeInOrtGolden(string name) =>
        (Dictionary<string, object>)new JavaScriptSerializer { MaxJsonLength = 1 << 26 }.DeserializeObject(File.ReadAllText(PrivateData(name)));

    static float[] EyeInTensor(EyeInGolden g, int first, int n)
    {
        int count = 112 * 112;
        var t = new float[n * 2 * count];
        for (int i = 0; i < n; i++) EyePreprocess.ToInput(g.U8[first + i], count, g.Eye[first + i] == "right", t, i * 2 * count);
        return t;
    }

    /// <summary>Largest difference between ORT outputs and a golden list of flattened outputs.</summary>
    static double EyeInMaxDiff(float[][] got, object[] want)
    {
        if (got == null || got.Length != want.Length) return double.PositiveInfinity;
        double max = 0;
        for (int o = 0; o < want.Length; o++)
        {
            var w = (object[])want[o];
            if (got[o].Length != w.Length) return double.PositiveInfinity;
            for (int i = 0; i < w.Length; i++) max = Math.Max(max, Math.Abs(got[o][i] - Convert.ToDouble(w[i], CultureInfo.InvariantCulture)));
        }
        return max;
    }

    static string EyeInModelCopy(string from, string name, double? err = null, DateTime? mtime = null)
    {
        string dir = Path.Combine(sandbox, "eye-models", name);
        Directory.CreateDirectory(dir);
        EyeInModelInto(from, dir, err, mtime);
        return dir;
    }

    static void EyeInModelInto(string from, string dir, double? err, DateTime? mtime)
    {
        string src = Path.Combine(EyeInGoldenDir, from);
        File.Copy(Path.Combine(src, "model.onnx"), Path.Combine(dir, "model.onnx"), true);
        if (err == null) File.Copy(Path.Combine(src, "model_meta.json"), Path.Combine(dir, "model_meta.json"), true);
        else File.WriteAllText(Path.Combine(dir, "model_meta.json"), "{\"version\": 2, \"input_size\": 112, \"gaze_scale_deg\": 20.0, \"metrics\": {\"gaze_err_deg\": "
            + err.Value.ToString(CultureInfo.InvariantCulture) + "}}");
        if (mtime != null) File.SetLastWriteTimeUtc(Path.Combine(dir, "model.onnx"), mtime.Value);
    }

    static int EyeInPredictMismatches(EyeModel m, EyeInGolden g, object[] pairs, ref int present, ref int absent)
    {
        int mismatches = 0;
        for (int k = 0; k < pairs.Length; k++)
        {
            var raw = (object[])pairs[k];
            var r = m.Predict(new GrayFrame(200, 200, g.Gray[2 * k]), new GrayFrame(200, 200, g.Gray[2 * k + 1]));
            for (int e = 0; e < 2; e++)
            {
                double D(int o, int i) => Convert.ToDouble(((object[])raw[o])[i], CultureInfo.InvariantCulture);
                double yaw = D(0, e * 2) * 20, pitch = D(0, e * 2 + 1) * 20;
                bool seen = Math.Abs(yaw) <= 70 && Math.Abs(pitch) <= 70;
                if (e == 1) yaw = -yaw;
                if (seen) present++; else absent++;
                bool ok = r[e].Present == seen && (!seen || Math.Abs(r[e].YawDeg - yaw) < 2e-3 && Math.Abs(r[e].PitchDeg - pitch) < 2e-3
                    && Math.Abs(r[e].LogVar - (D(1, e * 2) + D(1, e * 2 + 1)) / 2) < 1e-4 && Math.Abs(r[e].Open - D(2, e)) < 1e-4 && Math.Abs(r[e].Squint - D(3, e)) < 1e-4
                    && Math.Abs(r[e].Wide - D(4, e)) < 1e-4 && Math.Abs(r[e].BrowUp - D(5, e)) < 1e-4 && Math.Abs(r[e].BrowDown - D(6, e)) < 1e-4);
                if (!ok) mismatches++;
            }
        }
        return mismatches;
    }

    static void EyeInputOrt()
    {
        var g = LoadEyeInGolden();
        var a = EyeInOrtGolden("ort_tiny_a.json");
        var pairs = (object[])a["pairs"];
        using (var m = new EyeModel(EyeInModelCopy("tiny_a", "ort-a"), "cpu", 2, runtimeRoot: EyeInRuntimeRoot))
        {
            Check(m.Ready && m.ActiveProvider == "CPU" && m.Size == 112 && m.GazeScaleDeg == 20f && m.GazeErrDeg == 5.0,
                  "the model folder loads on the CPU with model_meta.json's size, gaze scale and gaze error");
            Check(string.Join(",", ((object[])a["outputs"]).Cast<string>()) == "gaze,gaze_logvar,openness,squint,wide,brow_up,brow_down", "golden model: the trainer's 7 outputs in order");
            double worst = 0;
            for (int k = 0; k < pairs.Length; k++) worst = Math.Max(worst, EyeInMaxDiff(m.RunRaw(EyeInTensor(g, 2 * k, 2), 2), (object[])pairs[k]));
            Check(worst <= 1e-4, "ORT 1.24 (C#) matches ORT 1.32 (Python) on the same tensors, batch of 2, 8 pairs: within 1e-4 (worst " + worst.ToString("g3", CultureInfo.InvariantCulture) + ")");
            double single = EyeInMaxDiff(m.RunRaw(EyeInTensor(g, 0, 1), 1), (object[])a["single_left"]);
            Check(single <= 1e-4, "batch of 1 (one eye) matches too (worst " + single.ToString("g3", CultureInfo.InvariantCulture) + ")");

            // Predict: Python's own decode in, Predictor.predict's mapping out (model B's yaw is past 70 degrees: absent)
            int present = 0, absent = 0;
            int mismatches = EyeInPredictMismatches(m, g, pairs, ref present, ref absent);
            using (var mb = new EyeModel(EyeInModelCopy("tiny_b", "ort-b"), "cpu", 2, runtimeRoot: EyeInRuntimeRoot))
                mismatches += EyeInPredictMismatches(mb, g, (object[])EyeInOrtGolden("ort_tiny_b.json")["pairs"], ref present, ref absent);
            Check(mismatches == 0 && present == 16 && absent == 16, "Predict: degrees = output x 20, right yaw negated back, logvar averaged, lids and brows; eyes past 70 degrees absent (" + present + " present, " + absent + " absent)");
            var lone = m.Predict(null, new GrayFrame(200, 200, g.Gray[1]));
            var both = m.Predict(new GrayFrame(200, 200, g.Gray[0]), new GrayFrame(200, 200, g.Gray[1]));
            Check(!lone[0].Present && lone[1].Present == both[1].Present && Math.Abs(lone[1].Open - both[1].Open) < 1e-5 && Math.Abs(lone[1].YawDeg - both[1].YawDeg) < 1e-3,
                  "one eye missing: that eye absent, the other as in the pair");
            var none = m.Predict(null, null);
            Check(none.Length == 2 && !none[0].Present && !none[1].Present, "no frames: both eyes absent");
            Check(m.LastRunMs > 0, "the last run's time is reported");
        }

        // DirectML: same numbers within GPU float tolerance, or a CPU fallback that says why
        using (var d = new EyeModel(EyeInModelCopy("tiny_a", "ort-dml"), "directml", 2, runtimeRoot: EyeInRuntimeRoot))
        {
            if (d.ActiveProvider == "DirectML")
            {
                double worst = 0;
                for (int k = 0; k < pairs.Length; k++) worst = Math.Max(worst, EyeInMaxDiff(d.RunRaw(EyeInTensor(g, 2 * k, 2), 2), (object[])pairs[k]));
                Check(worst <= 2e-3, "DirectML runs the same model within 2e-3 of Python's CPU outputs (worst " + worst.ToString("g3", CultureInfo.InvariantCulture) + ")");
            }
            else Check(d.Ready && d.ActiveProvider == "CPU" && (d.LastError ?? "").Contains("DirectML is not available"), "DirectML unavailable on this PC: CPU fallback, with the reason (" + d.LastError + ")");
        }

        // The user's own model (outside the repository): checked when it is the one the golden data came from
        var u = EyeInOrtGolden("ort_user.json");
        string userDir = Environment.GetEnvironmentVariable("DAE_EYE_USER_MODEL") ?? "";
        string userModel = Path.Combine(userDir, "model.onnx");
        string sha = null;
        if (File.Exists(userModel)) using (var h = System.Security.Cryptography.SHA256.Create()) sha = BitConverter.ToString(h.ComputeHash(File.ReadAllBytes(userModel))).Replace("-", "").ToLowerInvariant();
        if (sha != null && sha == (string)u["model_sha256"])
        {
            string copy = Path.Combine(sandbox, "eye-models", "user");
            Directory.CreateDirectory(copy);
            File.Copy(userModel, Path.Combine(copy, "model.onnx"), true);
            File.Copy(Path.Combine(userDir, "model_meta.json"), Path.Combine(copy, "model_meta.json"), true);
            using (var m = new EyeModel(copy, "cpu", 2, runtimeRoot: EyeInRuntimeRoot))
            {
                double worst = 0;
                var up = (object[])u["pairs"];
                for (int k = 0; k < up.Length; k++) worst = Math.Max(worst, EyeInMaxDiff(m.RunRaw(EyeInTensor(g, 2 * k, 2), 2), (object[])up[k]));
                Check(worst <= 1e-4 && Math.Abs(m.GazeErrDeg - 9.33) < 0.01, "the user's model (gaze error " + m.GazeErrDeg.ToString("0.00", CultureInfo.InvariantCulture) + "°): C# matches Python within 1e-4 (worst " + worst.ToString("g3", CultureInfo.InvariantCulture) + ")");
            }
        }
        else Console.WriteLine("  SKIP the user's model: " + (sha == null ? "not at " + userDir : "it changed since the golden data (re-run make_input_golden.py)"));
    }

    static void EyeInputModelReload()
    {
        var g = LoadEyeInGolden();
        var a = (object[])EyeInOrtGolden("ort_tiny_a.json")["pairs"];
        var b = (object[])EyeInOrtGolden("ort_tiny_b.json")["pairs"];
        var t0 = new DateTime(2026, 12, 12, 0, 0, 0, DateTimeKind.Utc);
        string dir = EyeInModelCopy("tiny_a", "reload", 5.0, t0);
        var input = EyeInTensor(g, 0, 2);
        var log = new List<string>();
        using (var m = new EyeModel(dir, "cpu", 2, log: s => { lock (log) log.Add(s); }, runtimeRoot: EyeInRuntimeRoot))
        {
            bool IsA() => EyeInMaxDiff(m.RunRaw(input, 2), (object[])a[0]) <= 1e-4;
            bool IsB() => EyeInMaxDiff(m.RunRaw(input, 2), (object[])b[0]) <= 1e-4;
            Check(m.Loads == 1 && IsA() && log.Any(l => l.Contains("Loaded eye model (gaze error 5.00°)")), "model A (5.0°) loads at start");
            Check(!m.Reload(), "a check within 2 s of the last one does nothing");

            EyeInModelInto("tiny_b", dir, 6.0, t0.AddSeconds(10));
            Check(m.Reload(force: true) && IsB() && m.GazeErrDeg == 6.0 && m.Loads == 2, "a new model.onnx (6.0°, not 1.5x worse) replaces the running one");
            Check(!m.Reload(force: true) && m.Loads == 2, "the same file again: nothing reloads");

            EyeInModelInto("tiny_a", dir, 9.5, t0.AddSeconds(20));
            Check(!m.Reload(force: true) && IsB() && m.GazeErrDeg == 6.0 && (m.LastError ?? "").Contains("worse (gaze error 9.5° vs 6.0°)"),
                  "a model above 3° and 1.5x the running one's error (9.5° vs 6.0°) is ignored; the old one keeps running");
            Check(!m.Reload(force: true) && m.Loads == 2, "the ignored file is not retried");

            File.WriteAllBytes(Path.Combine(dir, "model.onnx"), Encoding.ASCII.GetBytes("half a model"));
            File.SetLastWriteTimeUtc(Path.Combine(dir, "model.onnx"), t0.AddSeconds(30));
            Check(!m.Reload(force: true) && m.Ready && IsB() && (m.LastError ?? "").StartsWith("Couldn't load the model yet"), "an unreadable model.onnx (mid-write) keeps the running model and is retried");

            // Predict polls every 2 s and loads in the background
            EyeInModelInto("tiny_a", dir, 5.0, t0.AddSeconds(40));
            var sw = Stopwatch.StartNew();
            var frameL = new GrayFrame(200, 200, g.Gray[0]); var frameR = new GrayFrame(200, 200, g.Gray[1]);
            while (m.Loads < 3 && sw.Elapsed.TotalSeconds < 8) { m.Predict(frameL, frameR); Thread.Sleep(20); }
            Check(m.Loads == 3 && IsA() && m.GazeErrDeg == 5.0, "while predicting, a new model.onnx is picked up within " + sw.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s (checks every 2 s)");

            EyeInModelInto("tiny_b", dir, 2.9, t0.AddSeconds(50));
            m.Reload(force: true);
            EyeInModelInto("tiny_a", dir, 2.95, t0.AddSeconds(60));
            Check(m.Reload(force: true) && IsA(), "below 3° the guard never applies");
        }
        string empty = Path.Combine(sandbox, "eye-models", "empty");
        Directory.CreateDirectory(empty);
        using (var m = new EyeModel(empty, "auto", 2, runtimeRoot: EyeInRuntimeRoot))
        {
            var r = m.Predict(new GrayFrame(200, 200, g.Gray[0]), null);
            Check(!m.Ready && double.IsNaN(m.GazeErrDeg) && !r[0].Present && !r[1].Present, "no model.onnx: not ready, both eyes absent");
            EyeInModelInto("tiny_a", empty, null, null);
            Check(m.Reload(force: true) && m.Ready, "a model copied in later loads");
        }
    }

    /// <summary>
    /// Not in the test run (machine-specific, about 1.5 min): ORT latency for a batch of 2 on a model folder, CPU at 1/2/4/8 threads
    /// and DirectML per adapter, p50/p95 back to back (600 runs) and paced at 60 Hz (300 runs) after 50 warm-up runs, with the CPU
    /// they take; plus JPEG decode and preprocessing time. Run tests\eye-golden\eye-bench.ps1 after a Release build of AppTests.
    /// </summary>
    static void EyeBenchmark(string modelDir)
    {
        var g = LoadEyeInGolden();
        var input = EyeInTensor(g, 0, 2);
        string P(List<double> ms, double q) { ms.Sort(); return ms[(int)Math.Min(ms.Count - 1, Math.Round(q * (ms.Count - 1)))].ToString("0.000", CultureInfo.InvariantCulture); }
        timeBeginPeriod(1);
        try
        {
            foreach (var (provider, threads, device) in new[] { ("cpu", 1, 0), ("cpu", 2, 0), ("cpu", 4, 0), ("cpu", 8, 0), ("directml", 1, 0), ("directml", 1, 1) })
                using (var m = new EyeModel(modelDir, provider, threads, device, runtimeRoot: EyeInRuntimeRoot))
                {
                    for (int i = 0; i < 50; i++) m.RunRaw(input, 2);
                    foreach (bool paced in new[] { false, true })
                    {
                        // back to back, then at 60 Hz as the engine runs (threads idle between frames)
                        var ms = new List<double>();
                        var cpu = Process.GetCurrentProcess().TotalProcessorTime;
                        var wall = Stopwatch.StartNew();
                        for (int i = 0; i < (paced ? 300 : 600); i++)
                        {
                            if (paced) while (wall.Elapsed.TotalSeconds < i / 60.0) Thread.Sleep(1);
                            m.RunRaw(input, 2); ms.Add(m.LastRunMs);
                        }
                        double cpuPct = (Process.GetCurrentProcess().TotalProcessorTime - cpu).TotalMilliseconds / wall.Elapsed.TotalMilliseconds * 100;
                        Console.WriteLine("  {0,-9} threads {1} device {2} {3}: {4,-8} p50 {5} ms  p95 {6} ms  CPU {7:0}% of one core{8}",
                            provider, threads, device, paced ? "at 60 Hz    " : "back to back", m.ActiveProvider, P(ms, .5), P(ms, .95), cpuPct, m.LastError != null ? "  note: " + m.LastError : "");
                    }
                }
        }
        finally { timeEndPeriod(1); }
        var dec = new List<double>(); var pre = new List<double>();
        var buffer = new float[2 * 112 * 112];
        for (int i = 0; i < 400; i++)
        {
            var j = g.Jpeg[i % 16];
            long t0 = Stopwatch.GetTimestamp();
            var frame = EyePreprocess.Decode(j);
            long t1 = Stopwatch.GetTimestamp();
            EyePreprocess.ToInput(EyePreprocess.PrepU8(frame, (i & 1) == 1, 112), 112 * 112, (i & 1) == 1, buffer, 0);
            long t2 = Stopwatch.GetTimestamp();
            dec.Add((t1 - t0) * 1000.0 / Stopwatch.Frequency); pre.Add((t2 - t1) * 1000.0 / Stopwatch.Frequency);
        }
        Console.WriteLine("  per eye: JPEG decode p50 {0} ms p95 {1} ms; resize + mirror + normalise p50 {2} ms p95 {3} ms", P(dec, .5), P(dec, .95), P(pre, .5), P(pre, .95));
    }

    [System.Runtime.InteropServices.DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint ms);
    [System.Runtime.InteropServices.DllImport("winmm.dll")] static extern uint timeEndPeriod(uint ms);
}
