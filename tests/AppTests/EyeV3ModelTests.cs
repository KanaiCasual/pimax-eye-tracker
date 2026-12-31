using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;
using DreamAirEye.Backend;
using DreamAirEye.Eye;
using DreamAirEye.Views;

// The app's own eye model (model_meta "format": "dae-eye", version 3, the model contract): the per-eye crop against the contract's
// test vectors, v2 and v3 metas told apart (and newer ones refused), v3 models in EyeModel with hot reload and the worse-model guard
// across v2 and v3, the "made with the old trainer" line; and the live view's pupil confidence on the user's own recordings.
static partial class Program
{
    static string EyeV3VectorsDir => Path.GetDirectoryName(PrivateData(@"eye-v3-vectors\vectors.json"));

    /// <summary>A model_meta.json as the app's trainer writes it (the contract's §2), with this gaze error and version.</summary>
    static string V3MetaJson(double? gazeErr, int version = 3, string resize = "area") =>
        "{\"format\": \"dae-eye\", \"version\": " + version + ", \"trainer\": \"dae_eye 1\", \"input_size\": 112,"
        + " \"input\": {\"name\": \"input\", \"shape\": [\"n\", 2, 112, 112], \"dtype\": \"float32\", \"channels\": [\"image\", \"eye_id\"]},"
        + " \"right_eye_mirrored\": true, \"crop\": {\"left\": [0.0, 0.0, 0.68, 0.68], \"right\": [0.32, 0.0, 1.0, 0.68]}, \"crop_frame\": [200, 200],"
        + " \"crop_px\": {\"left\": [0, 0, 136, 136], \"right\": [64, 0, 136, 136]}, \"resize\": \"" + resize + "\", \"normalise\": \"per_image_std4\", \"gaze_scale_deg\": 20.0,"
        + " \"metrics\": {\"gaze_err_deg\": " + (gazeErr.HasValue ? gazeErr.Value.ToString(CultureInfo.InvariantCulture) : "null") + "}, \"validation\": {\"kind\": \"steps\"}}";

    static Dictionary<string, object> JsonDict(string json) => (Dictionary<string, object>)new JavaScriptSerializer().DeserializeObject(json);

    static string Sha256Hex(byte[] b) { using (var s = SHA256.Create()) return string.Concat(s.ComputeHash(b).Select(x => x.ToString("x2"))); }

    static string F32Hex(float v) => string.Concat(BitConverter.GetBytes(v).Select(x => x.ToString("x2"))); // little-endian bytes, as struct.pack('<f')

    static void EyeV3Preprocessing()
    {
        string dir = EyeV3VectorsDir;
        var doc = JsonDict(File.ReadAllText(Path.Combine(dir, "vectors.json")));
        byte[] gray;
        using (var f = new GZipStream(File.OpenRead(Path.Combine(dir, "gray.bin.gz")), CompressionMode.Decompress)) using (var m = new MemoryStream()) { f.CopyTo(m); gray = m.ToArray(); }
        var spec = EyeInputSpec.FromMeta(JsonDict(V3MetaJson(2.0)), out string refusal);
        Check(spec != null && refusal == null && spec.V3Model && spec.Size == 112 && spec.MirrorRight, "the contract's v3 meta is a the app model: input 112, the right eye mirrored, a crop per eye");
        int cases = 0, u8Same = 0, inputSame = 0, normSame = 0, rects = 0, jpegs = 0, worst = 0;
        var bad = new List<string>();
        foreach (Dictionary<string, object> c in (object[])doc["vectors"])
        {
            cases++;
            string name = (string)c["name"];
            int w = (int)Dbl(c["width"]), h = (int)Dbl(c["height"]), off = (int)Dbl(c["gray_offset"]), s = (int)Dbl(c["input_size"]);
            bool right = (string)c["eye"] == "right";
            var px = ((object[])c["crop_px"]).Select(o => (int)Dbl(o)).ToArray();
            spec.CropRect(right, w, h, out int x, out int y, out int cw, out int ch);
            if (x == px[0] && y == px[1] && cw == px[2] && ch == px[3]) rects++; else bad.Add(name + " crop " + x + "," + y + "," + cw + "," + ch);
            var frame = new GrayFrame(w, h, gray.Skip(off).Take(w * h).ToArray());
            var u8 = spec.Prep(frame, right);
            if (Sha256Hex(u8) == (string)c["u8_sha256"]) u8Same++; else bad.Add(name + " u8");
            var t = new float[2 * s * s];
            EyePreprocess.ToInput(u8, s * s, right, t, 0);
            var bytes = new byte[t.Length * 4]; Buffer.BlockCopy(t, 0, bytes, 0, bytes.Length);
            if (Sha256Hex(bytes) == (string)c["input_sha256"]) inputSame++; else bad.Add(name + " input");
            EyePreprocess.Normalize(u8, s * s, new float[s * s], 0, out float mean, out float std);
            if (F32Hex(mean) == (string)c["mean_f32_hex"] && F32Hex(std) == (string)c["std_f32_hex"]) normSame++; else bad.Add(name + " mean/std " + F32Hex(mean) + "/" + F32Hex(std));
            if (c.TryGetValue("jpeg", out var jp) && jp is string jpeg)
            {
                var d = EyePreprocess.Decode(File.ReadAllBytes(Path.Combine(dir, jpeg)));
                if (d != null && d.Width == w && d.Height == h) { jpegs++; for (int i = 0; i < w * h; i++) worst = Math.Max(worst, Math.Abs(d.Pixels[i] - frame.Pixels[i])); }
            }
        }
        Check(cases == 10 && rects == cases, "the crop rectangle of all " + cases + " cases: crop_px at the trained 200 × 200, the normalised rectangle rounded as data.py at 321 × 240" + (bad.Count > 0 ? " — " + string.Join("; ", bad.Take(4)) : ""));
        Check(u8Same == cases && inputSame == cases && normSame == cases,
              "crop, INTER_AREA and mirror give data.py's 8-bit input bit for bit (" + u8Same + " of " + cases + "), and the tensor and its float32 mean and std too (" + inputSame + ", " + normSame + ")");
        Check(jpegs == 8 && worst <= 2, "the 8 recorded JPEGs decode to cv2.imdecode's grey within 2 levels (worst " + worst + ")");
        // without crop_frame the rectangle comes from the normalised crop alone, the same at 200 × 200
        var plain = JsonDict(V3MetaJson(2.0)); plain.Remove("crop_frame"); plain.Remove("crop_px");
        var spec2 = EyeInputSpec.FromMeta(plain, out _);
        spec2.CropRect(true, 200, 200, out int x2, out int y2, out int w2, out int h2);
        Check(x2 == 64 && y2 == 0 && w2 == 136 && h2 == 136, "without crop_px the normalised crop gives the same 200 × 200 rectangle (64, 0, 136, 136)");
        var v2 = EyeInputSpec.FromMeta(new Dictionary<string, object> { ["version"] = 2, ["input_size"] = 112 }, out _);
        var any = new GrayFrame(200, 200, gray.Take(40000).ToArray());
        Check(!v2.V3Model && v2.Prep(any, true).SequenceEqual(EyePreprocess.PrepU8(any, true, 112)), "a v2 meta: the whole frame, as before (prep_u8)");
    }

    static void EyeV3Meta()
    {
        string Refusal(string json) { var s = EyeInputSpec.FromMeta(JsonDict(json), out string r); return s == null ? r : null; }
        Check(EyeInputSpec.FromMeta(new Dictionary<string, object>(), out string r0) is EyeInputSpec s0 && !s0.V3Model && s0.Size == 112 && r0 == null,
              "no meta keys: a v2 model, input 112");
        Check(Refusal(V3MetaJson(2.0, version: 4)) == "This eye model needs a newer version of the app.", "dae-eye version 4: refused, 'needs a newer version of the app'");
        Check((Refusal(V3MetaJson(2.0, resize: "linear")) ?? "").Contains("preprocessing"), "another resize: refused");
        Check(Refusal(V3MetaJson(2.0).Replace("\"dae-eye\"", "\"other\"")) != null, "another format: refused");
        Check(Refusal(V3MetaJson(2.0).Replace("\"left\": [0.0, 0.0, 0.68, 0.68]", "\"left\": [0.5, 0.0, 0.4, 0.68]")) != null, "a crop that is no rectangle: refused");
        Check(Refusal(V3MetaJson(2.0).Replace("\"eye_id\"", "\"depth\"")) != null, "other input channels: refused");
        Check(EyeModel.Worse(2.3, true, 2.0, true) && !EyeModel.Worse(2.15, true, 2.0, true) && EyeModel.Worse(4.0, false, 2.15, true) && !EyeModel.Worse(3.0, false, 2.15, true)
              && EyeModel.Worse(9.0, true, 3.0, false) && !EyeModel.Worse(4.0, true, 3.0, false) && !EyeModel.Worse(double.NaN, true, 2.0, true) && !EyeModel.Worse(5.0, true, double.NaN, true),
              "the worse-model guard: two held-out (v3) errors compared directly (a new one over 1.1× is worse), else the old rule (above 3° and 1.5×), unknown errors never block");
    }

    static void V3ModelInto(string from, string dir, string metaJson, DateTime mtime)
    {
        File.Copy(Path.Combine(EyeInGoldenDir, from, "model.onnx"), Path.Combine(dir, "model.onnx"), true);
        File.WriteAllText(Path.Combine(dir, "model_meta.json"), metaJson);
        File.SetLastWriteTimeUtc(Path.Combine(dir, "model.onnx"), mtime);
    }

    static string V2MetaJson(double err) => "{\"version\": 2, \"input_size\": 112, \"gaze_scale_deg\": 20.0, \"metrics\": {\"gaze_err_deg\": " + err.ToString(CultureInfo.InvariantCulture) + "}}";

    static void EyeV3ModelLoadAndGuard()
    {
        var g = LoadEyeInGolden();
        var t0 = new DateTime(2026, 12, 12, 0, 0, 0, DateTimeKind.Utc);
        string dir = Path.Combine(sandbox, "eye-models", "v3");
        Directory.CreateDirectory(dir);
        V3ModelInto("tiny_a", dir, V3MetaJson(2.0), t0);
        var log = new List<string>();
        var frameL = new GrayFrame(200, 200, g.Gray[0]); var frameR = new GrayFrame(200, 200, g.Gray[1]);
        using (var m = new EyeModel(dir, "cpu", 1, log: s => { lock (log) log.Add(s); }, runtimeRoot: EyeInRuntimeRoot))
        {
            Check(m.Ready && m.Input.V3Model && m.HeldOutMetrics && m.GazeErrDeg == 2.0 && m.Size == 112, "a v3 model loads: The app's, held-out gaze error 2.0°, input 112");
            // Predict makes each eye's input with the model's crop
            var r = m.Predict(frameL, frameR);
            int count = 112 * 112;
            var t = new float[4 * count];
            EyePreprocess.ToInput(m.Input.Prep(frameL, false), count, false, t, 0);
            EyePreprocess.ToInput(m.Input.Prep(frameR, true), count, true, t, 2 * count);
            var o = m.RunRaw(t, 2);
            var whole = new float[4 * count];
            EyePreprocess.ToInput(EyePreprocess.PrepU8(frameL, false, 112), count, false, whole, 0);
            EyePreprocess.ToInput(EyePreprocess.PrepU8(frameR, true, 112), count, true, whole, 2 * count);
            var ow = m.RunRaw(whole, 2);
            bool cropUsed = Math.Abs(r[0].YawDeg - o[0][0] * 20f) < 1e-3 && Math.Abs(r[1].YawDeg + o[0][2] * 20f) < 1e-3 && Math.Abs(r[0].Open - o[2][0]) < 1e-5;
            Check(r[0].Present && r[1].Present && cropUsed && Math.Abs(o[0][0] - ow[0][0]) > 1e-4,
                  "Predict runs each eye's crop (its yaw " + r[0].YawDeg.ToString("0.0000", CultureInfo.InvariantCulture) + "°, the right eye's negated back), not the whole frame (" + (ow[0][0] * 20).ToString("0.0000", CultureInfo.InvariantCulture) + "°)");

            V3ModelInto("tiny_b", dir, V3MetaJson(2.3), t0.AddSeconds(10));
            Check(!m.Reload(force: true) && m.GazeErrDeg == 2.0 && (m.LastError ?? "").Contains("worse (held-out gaze error 2.3° vs 2.0°)"),
                  "v3 after v3: a held-out error over 1.1× the running one's (2.3° vs 2.0°) is ignored: " + m.LastError);
            V3ModelInto("tiny_b", dir, V3MetaJson(2.15), t0.AddSeconds(20));
            Check(m.Reload(force: true) && m.GazeErrDeg == 2.15 && m.Input.V3Model, "v3 after v3: 2.15° (within 1.1×) replaces it");
            V3ModelInto("tiny_a", dir, V2MetaJson(4.0), t0.AddSeconds(30));
            Check(!m.Reload(force: true) && m.Input.V3Model && m.GazeErrDeg == 2.15, "v2 after v3: the old rule, 4.0° is above 3° and 1.5 × 2.15°, ignored");
            V3ModelInto("tiny_a", dir, V2MetaJson(3.0), t0.AddSeconds(40));
            Check(m.Reload(force: true) && !m.Input.V3Model && !m.HeldOutMetrics && m.GazeErrDeg == 3.0, "v2 after v3: 3.0° (not above 3°) loads, and runs on the whole frame");
            V3ModelInto("tiny_b", dir, V3MetaJson(9.0), t0.AddSeconds(50));
            Check(!m.Reload(force: true) && m.GazeErrDeg == 3.0, "v3 after v2: the old rule, 9.0° vs 3.0° ignored");
            V3ModelInto("tiny_b", dir, V3MetaJson(4.0), t0.AddSeconds(60));
            Check(m.Reload(force: true) && m.Input.V3Model && m.GazeErrDeg == 4.0, "v3 after v2: 4.0° (not 1.5× 3.0°) loads, a held-out error against an optimistic v2 one");
            V3ModelInto("tiny_a", dir, V3MetaJson(1.0, version: 4), t0.AddSeconds(70));
            int loads = m.Loads;
            Check(!m.Reload(force: true) && m.Ready && m.Loads == loads && m.LastError == "This eye model needs a newer version of the app." && !m.Reload(force: true),
                  "a dae-eye v4 model is not loaded ('needs a newer version of the app'), the running one stays, the file is not retried");
        }
        string fresh = Path.Combine(sandbox, "eye-models", "v4-only");
        Directory.CreateDirectory(fresh);
        V3ModelInto("tiny_a", fresh, V3MetaJson(1.0, version: 4), t0);
        using (var m = new EyeModel(fresh, "cpu", 1, runtimeRoot: EyeInRuntimeRoot))
            Check(!m.Ready && m.LastError == "This eye model needs a newer version of the app." && !m.Predict(frameL, frameR)[0].Present, "only a v4 model: not ready, both eyes absent, the reason given");
    }

    static void EyeToolchainSelfTest()
    {
        string py = EyePython();
        if (py == null) { Console.WriteLine("  SKIP no Python venv (set DAE_EYE_PYTHON)"); return; }
        var tools = new EyeToolchain(Path.Combine(sandbox, "eye-toolchain-selftest"), EyeToolsDir, py);
        using (var cpu = new CpuWhileVr())
        {
            string result = tools.InstallAsync(null, System.Threading.CancellationToken.None).Result;
            string log = File.Exists(tools.LogPath) ? File.ReadAllText(tools.LogPath) : "";
            Check(result.StartsWith(VrProcessRunning() == null ? "Ready: PyTorch " : "Ready") && log.Contains("-m dae_eye.selftest") && !log.Contains("eyetrack") && log.Split('\n').Any(l => l.Trim() == "PASS"),
                  "Get training tools verifies with the app's self-test (dae_eye.selftest), " + cpu.Note + ": " + result);
        }
    }

    static void EyeV3ModelOrigin()
    {
        var rig = new EyeHostRig("eye-model-origin") { TypeKey = "DreamAir" };
        string dream = Path.Combine(rig.Root, "DreamAir");
        Directory.CreateDirectory(dream);
        File.WriteAllBytes(Path.Combine(dream, "model.onnx"), new byte[] { 1, 2, 3 });
        File.WriteAllText(Path.Combine(dream, "model_meta.json"), V2MetaJson(3.5));
        var host = rig.Make();
        host.Poll();
        var tr = host.Training;
        string v2 = tr.ModelOriginText;
        File.WriteAllText(Path.Combine(dream, "model_meta.json"), V3MetaJson(2.1));
        host.Poll();
        string v3 = tr.ModelOriginText;
        File.Delete(Path.Combine(dream, "model.onnx"));
        host.Poll();
        Check(v2 == "Made with an older trainer; train again to use this one." && v3 == "" && tr.ModelOriginText == "",
              "Model and training says 'Made with an older trainer; train again to use this one.' for a v2 model only (not for a v3 model, not without a model)");
        host.Dispose();
    }

    // ------------------------------------------------------------------ the live view's pupil confidence

    /// <summary>
    /// The user's own recordings: The app's (DreamAirEye\eye\DreamAir\sessions) and those the user made with the original app
    /// (DAE_EYE_ORIGINAL_SESSIONS); empty when there are none.
    /// </summary>
    static List<string> EyeUserRecordings()
    {
        var list = new List<string>();
        void Add(string d) { if (Directory.Exists(d)) list.AddRange(Directory.GetDirectories(d).Where(s => File.Exists(Path.Combine(s, "labels.csv"))).OrderBy(s => s, StringComparer.Ordinal)); }
        Add(Path.Combine(EyeUserDir, "sessions"));
        Add(Environment.GetEnvironmentVariable("DAE_EYE_ORIGINAL_SESSIONS") ?? "");
        return list;
    }

    /// <summary>Every <paramref name="every"/>th left/right pair of a recording as the live view shows the model input (v2, both eyes unmirrored).</summary>
    static List<(byte[] Img, int Eye, string Phase, bool Settle)> RecordingFrames(string dir, int most)
    {
        var pairs = ReadSessionPairs(dir);
        int every = Math.Max(1, pairs.Count / most);
        var list = new List<(byte[], int, string, bool)>();
        using (var fl = new FileStream(Path.Combine(dir, "left.bin"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (var fr = new FileStream(Path.Combine(dir, "right.bin"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            for (int i = 0; i < pairs.Count; i += every)
            {
                var p = pairs[i];
                var gl = EyePreprocess.Decode(ReadAt(fl, p.OffL, p.LenL)); var gr = EyePreprocess.Decode(ReadAt(fr, p.OffR, p.LenR));
                if (gl == null || gr == null) continue;
                list.Add((EyePreprocess.PrepU8(gl, false, 112), 0, p.Phase, p.Settle));
                list.Add((EyePreprocess.PrepU8(gr, false, 112), 1, p.Phase, p.Settle));
            }
        return list;
    }

    static void EyePupilConfidence()
    {
        // synthetic: a dark disc on a grey ramp is a confident pupil, and still is with a glint on it (glints are filled in first); ringed by lash strands it is not
        byte[] Disc(Action<byte[]> extra)
        {
            var img = new byte[112 * 112];
            for (int y = 0; y < 112; y++) for (int x = 0; x < 112; x++)
                img[y * 112 + x] = (byte)(Math.Sqrt((x - 61.0) * (x - 61.0) + (y - 47.0) * (y - 47.0)) < 7 ? 25 : 120 + x / 4);
            extra?.Invoke(img);
            return img;
        }
        var clean = EyePupil.Find(Disc(null), 112, 112);
        var glint = EyePupil.Find(Disc(img => { for (int y = 45; y <= 49; y++) for (int x = 59; x <= 63; x++) img[y * 112 + x] = 255; }), 112, 112);
        var lashes = EyePupil.Find(Disc(img =>
        {
            for (int a = 0; a < 360; a += 15)
                for (double r = 10; r <= 26; r += 0.5)
                {
                    int x = (int)Math.Round(61 + r * Math.Cos(a * Math.PI / 180)), y = (int)Math.Round(47 + r * Math.Sin(a * Math.PI / 180));
                    if (x >= 0 && x < 112 && y >= 0 && y < 112) img[y * 112 + x] = 30;
                }
        }), 112, 112);
        Check(clean is EyePupilFix c && c.Confident && Math.Abs(c.X - 61) < 0.5 && Math.Abs(c.Y - 47) < 0.5 && EyePupil.Find(new byte[112 * 112], 112, 112) == null,
              "a dark round disc on a smooth grey ramp: a confident pupil at its centre (confidence " + (clean?.Confidence ?? double.NaN).ToString("0.00", CultureInfo.InvariantCulture) + "); a flat image has none");
        Check(glint is EyePupilFix gl && gl.Confident && Math.Abs(gl.X - 61) < 0.5 && Math.Abs(gl.Y - 47) < 0.5,
              "the same disc with a glint in it: still a confident pupil at its centre (confidence " + (glint?.Confidence ?? 0).ToString("0.00", CultureInfo.InvariantCulture) + ")");
        Check(!(lashes?.Confident ?? false),
              "the same disc ringed by lash strands (texture "
              + (lashes?.Texture ?? double.NaN).ToString("0", CultureInfo.InvariantCulture) + ", confidence " + (lashes?.Confidence ?? 0).ToString("0.00", CultureInfo.InvariantCulture) + "): not confident");
        var raw = new EyeRaw { Present = true, YawDeg = 12, PitchDeg = 5, Open = 1 };
        var od = EyeOverlayData.For(Disc(null), 112, raw, null);
        Check(od.ShownPupil != null && Math.Abs(od.ArrowX0 - 61.5) < 0.5 && Math.Abs(od.ArrowY0 - 47.5) < 0.5, "a confident pupil: the circle is drawn and the gaze arrow starts at it");

        var recs = EyeUserRecordings();
        if (recs.Count == 0) { Console.WriteLine("  SKIP the user's recordings: none in " + Path.Combine(EyeUserDir, "sessions") + " or the original app's data\\sessions (set DAE_EYE_USER_DIR or DAE_EYE_ORIGINAL_SESSIONS)"); return; }
        var open = new HashSet<string> { "grid", "grid_check", "pursuit", "open_relaxed", "look_down_open", "look_up_open" };
        int openFrames = 0, onEye = 0, lash = 0, lashConfident = 0, classicOnEye = 0;
        byte[] lashFrame = null; string lashName = null;
        foreach (var dir in recs)
        {
            var frames = RecordingFrames(dir, 500);
            // Where the recording's mean image is dark, the camera sees the housing between the lashes and the LED glints on
            // average; the eye is bright there (the pupil moves). That says which finds are lashes and glints, without the finder.
            var mean = new double[2][];
            for (int e = 0; e < 2; e++)
            {
                var sum = new double[112 * 112]; int n = 0;
                foreach (var f in frames.Where(f => f.Eye == e)) { n++; for (int i = 0; i < sum.Length; i++) sum[i] += f.Img[i]; }
                var box = new double[sum.Length];
                for (int y = 0; y < 112; y++) for (int x = 0; x < 112; x++)
                {
                    double s = 0; int k = 0;
                    for (int dy = -3; dy <= 3; dy++) for (int dx = -3; dx <= 3; dx++) { int yy = y + dy, xx = x + dx; if (yy < 0 || yy >= 112 || xx < 0 || xx >= 112) continue; s += sum[yy * 112 + xx]; k++; }
                    box[y * 112 + x] = s / k / Math.Max(1, n);
                }
                mean[e] = box;
            }
            foreach (var f in frames)
            {
                if (!open.Contains(f.Phase) || f.Settle) continue;
                openFrames++;
                double At(EyePupilFix p) => mean[f.Eye][(int)p.Y * 112 + (int)p.X];
                var classic = EyePupil.Measure(f.Img, 112, 112);
                var found = EyePupil.Find(f.Img, 112, 112);
                if (found is EyePupilFix fc && fc.Confident && At(fc) >= 85) onEye++;
                if (classic is EyePupilFix cm && At(cm) >= 85) classicOnEye++;
                if (!(classic is EyePupilFix m) || At(m) >= 60) continue;
                lash++;
                if (found is EyePupilFix ff && ff.Confident && At(ff) < 60) lashConfident++;
                // a lashes-and-glint frame for the overlay: the classic choice sits in the dark housing with a glint near it
                bool glintNear = false;
                for (int i = 0; i < f.Img.Length && !glintNear; i++)
                    if (f.Img[i] >= EyePupil.GlintLevel && Math.Abs(i % 112 - m.X) <= 15 && Math.Abs(i / 112 - m.Y) <= 15) glintNear = true;
                if (lashFrame == null && glintNear && !(found?.Confident ?? false)) { lashFrame = f.Img; lashName = Path.GetFileName(dir) + " " + (f.Eye == 0 ? "left" : "right") + " " + f.Phase; }
            }
        }
        // Too few such frames in the user's recordings to judge (it depends on which recordings are on this PC): skipped, not failed.
        if (lash < 20) Console.WriteLine("  SKIP the lashes-and-glints share: only " + lash + " such frames in the user's recordings (20 needed); the circle was shown in " + lashConfident);
        else Check(lashConfident <= 0.05 * lash,
              "the user's recordings (" + recs.Count + ", " + openFrames + " open-eye frames): pupil.py's choice lands in the lashes and glints in " + lash + "; there the circle is shown in "
              + lashConfident + " (" + (100.0 * lashConfident / Math.Max(1, lash)).ToString("0.0", CultureInfo.InvariantCulture) + " %)");
        Check(onEye >= 0.8 * openFrames,
              "a confident pupil on the eye in " + (100.0 * onEye / Math.Max(1, openFrames)).ToString("0", CultureInfo.InvariantCulture) + " % of the open-eye frames (pupil.py's choice was on the eye in "
              + (100.0 * classicOnEye / Math.Max(1, openFrames)).ToString("0", CultureInfo.InvariantCulture) + " %)");
        if (lashFrame == null) { Check(false, "a lashes-and-glint frame without a confident pupil was found"); return; }
        var d = EyeOverlayData.For(lashFrame, 112, raw, null);
        Check(d.ShownPupil == null && d.HasModel && d.ArrowX0 == 56 && d.ArrowY0 == 56,
              "a lashes-and-glint frame (" + lashName + "): no circle (\"" + EyeOverlayLayer.PupilNotFound + "\"), the gaze arrow from the eye centre (the centre of the model's input)");
    }
}
