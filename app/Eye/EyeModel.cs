// Eye tracking engine, CNN inference.
// The loop around the session follows Dream Air Eye Tracking (eyetrack/live.py Predictor), Copyright (C) 2026 Venti FBT LLC,
// used with the copyright holder's permission. See ATTRIBUTION.txt. Runs both its v2 models and the app's own (dae-eye v3), whose
// ONNX graph is the same and whose input is each eye's crop (EyeInputSpec).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Microsoft.ML.OnnxRuntime;

namespace DreamAirEye.Eye
{
    /// <summary>One eye, model output after un-mirroring (right-eye yaw negated back), in degrees.</summary>
    public struct EyeRaw
    {
        public bool Present;
        public float YawDeg, PitchDeg, LogVar, Open, Squint, Wide, BrowUp, BrowDown;
        /// <summary>
        /// A model with the pupil output (the model contract's v3.1): where it puts the pupil centre in its input as displayed (the
        /// right eye unmirrored), 0..1 each way (0 the left or top edge; it may fall slightly outside), and how sure it is the pupil
        /// shows (the sigmoid of its logit). <see cref="EyeInputSpec.InputToCamera"/> maps it to camera pixels.
        /// </summary>
        public bool HasPupil;
        public float PupilU, PupilV, PupilVisible;
        /// <summary>
        /// A model with the iris output (contract v3.2): the iris centre (u, v as the pupil's), its radius as a fraction of the input
        /// width, and how sure it is the iris shows (the sigmoid of its logit).
        /// </summary>
        public bool HasIris;
        public float IrisU, IrisV, IrisR, IrisVisible;
        /// <summary>
        /// A model with the lid output (contract v3.2): v of the upper and the lower lid at <see cref="LidU"/> of the input as
        /// displayed (the right eye unmirrored, so its points are the model's in reverse order); null without.
        /// </summary>
        public float[] LidUpper, LidLower;
        public bool HasLids => LidUpper != null;
        /// <summary>
        /// A model with the present output (contract v3.3): how sure it is that an eye is in the picture at all (the sigmoid of its
        /// logit; a shut eye is one, the headset's gasket, headband or the room is none). <see cref="HasSeen"/> is false without it.
        /// </summary>
        public bool HasSeen;
        public float Seen;
        /// <summary>The u's of the lid points, left to right in the displayed input.</summary>
        public static readonly float[] LidU = { 0.2f, 0.35f, 0.5f, 0.65f, 0.8f };
    }

    /// <summary>The CNN engine's model: S1 implements, S2 consumes.</summary>
    public interface IEyeModel
    {
        bool Ready { get; }
        /// <summary>Square input size in pixels (model_meta.input_size, 112).</summary>
        int Size { get; }
        /// <summary>How the model's input is made from a camera frame (v2 the whole frame, v3 each eye's crop).</summary>
        EyeInputSpec Input { get; }
        float GazeScaleDeg { get; }
        /// <summary>model_meta.metrics.gaze_err_deg of the running model (NaN when unknown).</summary>
        double GazeErrDeg { get; }
        /// <summary>
        /// [0] = left, [1] = right. A null frame gives an absent eye. Never null; both absent when not Ready. Each eye's crop is moved
        /// by its offset (a headset slip, <see cref="EyeSlipFollower"/>; ignored by a v2 model, whose input is the whole frame).
        /// </summary>
        EyeRaw[] Predict(GrayFrame left, GrayFrame right, EyeSlipOffset offsetL = default, EyeSlipOffset offsetR = default);
    }

    /// <summary>
    /// A model the live view's occlusion heatmap can probe without touching the engine's session: <see cref="CreateProbe"/> opens a
    /// separate one-thread session on the same model, rebuilt when <see cref="Version"/> changes (a hot-reloaded model).
    /// </summary>
    public interface IEyeProbeSource
    {
        /// <summary>Changes with every model load.</summary>
        int Version { get; }
        /// <summary>A new session on the running model (CPU, one thread, the caller's thread); null without a model.</summary>
        IEyeProbe CreateProbe();
    }

    /// <summary>A separate inference session; <see cref="Run"/> as <see cref="EyeModel.RunRaw"/>.</summary>
    public interface IEyeProbe : IDisposable
    {
        int Size { get; }
        float GazeScaleDeg { get; }
        /// <summary>The raw outputs for [n, 2, Size, Size] (gaze, gaze_logvar, openness, squint, wide, …, and a v3.1 model's pupil last), each flattened.</summary>
        float[][] Run(float[] input, int n);
    }

    /// <summary>
    /// model.onnx of one model folder in ONNX Runtime: both eyes in one batch (left, right), each made as its model_meta.json says
    /// (<see cref="EyeInputSpec"/>: v2 the whole frame, v3 each eye's crop), the right eye mirrored in and its yaw negated back
    /// out, eyes beyond 70 degrees or not finite dropped. The folder is checked every 2 s; a new model.onnx loads in the background
    /// and replaces the running one unless it is worse (<see cref="Worse"/>) or the app can't run it (a newer format).
    /// </summary>
    public sealed class EyeModel : IEyeModel, IEyeProbeSource, IEyeSlipSource, ISquintGazeSource, IDisposable
    {
        public const double ReloadCheckS = 2.0;
        /// <summary>
        /// What "auto" picks. Measured 2026-12-12 on the user's model, batch of 2, paced at 60 Hz (tests\eye-golden\eye-bench.ps1,
        /// Ryzen 9 9950X3D, RTX 5090, SteamVR closed): CPU 1 thread p50 4.6 ms / p95 5.0 ms at 29 % of one core; 2 threads
        /// 4.3 / 5.0 ms at 51 %; 4 threads 2.9 / 3.2 ms at 64 %; DirectML on the RTX 5090 1.0 / 1.3 ms at 4 % (the integrated
        /// GPU 5.3 / 5.7 ms). The CPU is well inside a 60 Hz frame and never competes with the game for the GPU; DirectML stays
        /// an option until its cost under a VR game's GPU load is measured.
        /// </summary>
        public const string AutoProvider = "cpu";

        public readonly string Dir;
        /// <summary>"cpu", "directml" or "auto", as requested.</summary>
        public readonly string Provider;
        public readonly int Threads, DeviceId;
        public event Action<string> Log;

        readonly object runGate = new object(), loadGate = new object();
        OrtSession session;
        Dictionary<string, object> meta = new Dictionary<string, object>();
        DateTime loadedMtime = DateTime.MinValue;
        double lastCheck = double.NegativeInfinity;
        Task pending;
        EyeInputSpec spec = EyeInputSpec.WholeFrame();
        EyeSlipReference[] slipRefs = new EyeSlipReference[2];
        float scale = 20f;
        bool heldOut;
        double gazeErr = double.NaN;
        double squintGazeErr = double.NaN;
        volatile string lastError, activeProvider;
        float[] input1, input2;
        byte[] loadedBytes;
        bool disposed;

        /// <param name="provider">"cpu", "directml" or "auto" (<see cref="AutoProvider"/>). DirectML falls back to CPU when it cannot start.</param>
        /// <param name="threads">CPU intra-op threads. 1 by default: 2 cost 75 % more CPU for 0.3 ms (see <see cref="AutoProvider"/>).</param>
        /// <param name="deviceId">DirectML adapter index (DXGI order; 0 is the RTX 5090 on the user's PC, 1 the integrated GPU).</param>
        /// <param name="runtimeRoot">Where ORT is extracted (OrtRuntime.Ensure); null for DreamAirEye\eye\runtime.</param>
        public EyeModel(string dir, string provider = "auto", int threads = 1, int deviceId = 0, Action<string> log = null, string runtimeRoot = null)
        {
            Dir = dir;
            Provider = (provider ?? "auto").Trim().ToLowerInvariant();
            if (Provider != "cpu" && Provider != "directml" && Provider != "auto") throw new ArgumentException("provider must be cpu, directml or auto", nameof(provider));
            Threads = Math.Max(1, threads); DeviceId = deviceId;
            if (log != null) Log += log;
            OrtRuntime.Ensure(runtimeRoot);
            Reload(force: true);
        }

        public bool Ready { get { lock (runGate) return session != null; } }
        public int Size => spec.Size;
        public EyeInputSpec Input => spec;
        public float GazeScaleDeg => scale;
        public double GazeErrDeg => gazeErr;
        public double SquintGazeErrDeg => squintGazeErr;
        /// <summary>The running model's metrics are held out (a v3 model: scored on recordings it was not trained on).</summary>
        public bool HeldOutMetrics => heldOut;
        /// <summary>The running model has the pupil output (the model contract's v3.1: an output named "pupil", [n, 3]).</summary>
        public bool HasPupilOutput { get { lock (runGate) return session != null && session.PupilIndex >= 0; } }
        /// <summary>The provider the running session uses: "CPU" or "DirectML"; null without a model.</summary>
        public string ActiveProvider => activeProvider;
        /// <summary>The last load problem (file mid-write, fallback to CPU, rejected model), or null.</summary>
        public string LastError => lastError;
        /// <summary>Time of the last ORT run (batch), milliseconds.</summary>
        public double LastRunMs { get; private set; }
        /// <summary>model_meta.json of the running model (empty without one).</summary>
        public IReadOnlyDictionary<string, object> Meta => meta;
        /// <summary>Models loaded so far (the first one included).</summary>
        public int Loads { get; private set; }
        public int Version => Loads;

        /// <summary>The trainer's slip reference for one eye (model_meta.json "slip_reference"); null for an older model or an eye it left out.</summary>
        public EyeSlipReference SlipReference(bool right) { lock (runGate) return slipRefs[right ? 1 : 0]; }

        /// <summary>A separate CPU session (one thread) on the bytes of the running model, so it explains exactly that model.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public IEyeProbe CreateProbe()
        {
            byte[] bytes; int s; float g;
            lock (runGate)
            {
                if (session == null || disposed || loadedBytes == null) return null;
                bytes = loadedBytes; s = spec.Size; g = scale;
            }
            return new EyeProbe(new OrtSession(bytes, false, 1, 0), s, g);
        }

        static double Now => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

        /// <summary>
        /// Loads model.onnx when its modification time changed. Without <paramref name="force"/> it only looks every 2 s. True when a
        /// new model now runs. Safe to call from any thread; Predict calls it in the background.
        /// </summary>
        public bool Reload(bool force = false)
        {
            lock (loadGate)
            {
                if (disposed) return false;
                double now = Now;
                if (!force && now - lastCheck < ReloadCheckS) return false;
                lastCheck = now;
                string path = Path.Combine(Dir, "model.onnx");
                if (!File.Exists(path)) return false;
                DateTime mtime = File.GetLastWriteTimeUtc(path);
                if (mtime == loadedMtime) return false;
                OrtSession next;
                Dictionary<string, object> nextMeta;
                byte[] bytes;
                EyeInputSpec nextSpec;
                EyeSlipReference[] nextSlip = null;
                string refusal;
                try
                {
                    using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var m = new MemoryStream()) { f.CopyTo(m); bytes = m.ToArray(); }
                    string metaPath = Path.Combine(Dir, "model_meta.json");
                    nextMeta = File.Exists(metaPath) ? ReadMeta(metaPath) : new Dictionary<string, object>();
                    nextSpec = EyeInputSpec.FromMeta(nextMeta, out refusal);
                    if (nextSpec != null) nextSlip = new[] { EyeSlipReference.FromMeta(nextMeta, false), EyeSlipReference.FromMeta(nextMeta, true) };
                    next = nextSpec != null ? Open(bytes) : null;
                }
                catch (Exception e) when (!(e is OutOfMemoryException))
                {
                    lastError = "Couldn't load the model yet (" + e.Message + ").";
                    Say(lastError);
                    return false; // file may be mid-write: try again shortly
                }
                if (nextSpec == null)
                {
                    loadedMtime = mtime;
                    lastError = refusal;
                    Say(lastError);
                    return false;
                }
                double newErr = GazeError(nextMeta);
                bool running;
                lock (runGate) running = session != null;
                if (running && Worse(newErr, nextSpec.V3Model, gazeErr, heldOut))
                {
                    loadedMtime = mtime;
                    next.Dispose();
                    lastError = string.Format(CultureInfo.InvariantCulture, "Ignored a new model that is worse ({0}gaze error {1:0.0}° vs {2:0.0}°).",
                        nextSpec.V3Model && heldOut ? "held-out " : "", newErr, gazeErr);
                    Say(lastError);
                    return false;
                }
                OrtSession old;
                lock (runGate)
                {
                    old = session;
                    session = next; meta = nextMeta; loadedMtime = mtime; loadedBytes = bytes;
                    spec = nextSpec; slipRefs = nextSlip;
                    scale = Number(nextMeta, "gaze_scale_deg") is double g ? (float)g : 20f;
                    gazeErr = newErr; heldOut = nextSpec.V3Model;
                    squintGazeErr = SquintGazeError(nextMeta);
                    activeProvider = next.Provider;
                    input1 = input2 = null;
                    Loads++;
                }
                old?.Dispose();
                lastError = next.Note;
                Say("Loaded eye model" + (newErr > 0 ? string.Format(CultureInfo.InvariantCulture, " (gaze error {0:0.00}°)", newErr) : "") + " on " + next.Provider + "."
                    + (next.Note != null ? " " + next.Note : ""));
                return true;
            }
        }

        /// <summary>
        /// The worse-model guard. When both models' errors are held out (both v3), a new one more than <see cref="HeldOutMargin"/>
        /// times the running one's is ignored (The app's trainer already compares the two on the same held-out recording before it
        /// replaces model.onnx; this catches a model copied in by hand). Otherwise, as Dream Air Eye Tracking's Predictor.reload,
        /// one above 3° and 1.5 times the running one's. Unknown errors never block.
        /// </summary>
        public static bool Worse(double newErr, bool newHeldOut, double oldErr, bool oldHeldOut)
        {
            if (!(oldErr > 0 && newErr > 0)) return false;
            if (newHeldOut && oldHeldOut) return newErr > HeldOutMargin * oldErr;
            return newErr > 3.0 && newErr > 1.5 * oldErr;
        }

        /// <summary>How much worse a held-out error may be (the held-out recordings of the two models may differ).</summary>
        public const double HeldOutMargin = 1.1;

        /// <summary>Kept out of Reload so no ORT type is compiled before OrtRuntime.Ensure ran.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        OrtSession Open(byte[] bytes)
        {
            string p = Provider == "auto" ? AutoProvider : Provider;
            return new OrtSession(bytes, p == "directml", Threads, DeviceId);
        }

        static Dictionary<string, object> ReadMeta(string path)
        {
            using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var r = new StreamReader(f))
                return new JavaScriptSerializer().DeserializeObject(r.ReadToEnd()) as Dictionary<string, object> ?? new Dictionary<string, object>();
        }

        static double? Number(Dictionary<string, object> d, string key)
        {
            if (d == null || !d.TryGetValue(key, out var v) || v == null || v is bool || v is string) return null;
            try { return Convert.ToDouble(v, CultureInfo.InvariantCulture); } catch (Exception) { return null; }
        }

        static double GazeError(Dictionary<string, object> m) =>
            m.TryGetValue("metrics", out var x) && x is Dictionary<string, object> metrics && Number(metrics, "gaze_err_deg") is double e ? e : double.NaN;

        /// <summary>The model's gaze error on squinted frames (hard squints) on its held-out recording (model_meta.json heldout.squint_gaze_hard_err_deg); NaN when unknown.</summary>
        static double SquintGazeError(Dictionary<string, object> m) =>
            m.TryGetValue("heldout", out var x) && x is Dictionary<string, object> held && Number(held, "squint_gaze_hard_err_deg") is double e ? e : double.NaN;

        void Say(string text) { try { Log?.Invoke(text); } catch { } }

        void PollInBackground()
        {
            var p = pending;
            if (p != null && !p.IsCompleted) return;
            if (Now - lastCheck < ReloadCheckS) return;
            pending = Task.Run(() => Reload());
        }

        public EyeRaw[] Predict(GrayFrame left, GrayFrame right, EyeSlipOffset offsetL = default, EyeSlipOffset offsetR = default)
        {
            PollInBackground();
            var result = new EyeRaw[2];
            if (left == null && right == null) return result;
            int n = (left != null ? 1 : 0) + (right != null ? 1 : 0);
            lock (runGate)
            {
                if (session == null || disposed) return result;
                int count = spec.Size * spec.Size, per = 2 * count;
                float[] input = n == 1 ? (input1 ?? (input1 = new float[per])) : (input2 ?? (input2 = new float[2 * per]));
                int slot = 0;
                if (left != null) EyePreprocess.ToInput(spec.Prep(left, false, offsetL), count, false, input, per * slot++);
                if (right != null) EyePreprocess.ToInput(spec.Prep(right, true, offsetR), count, true, input, per * slot);
                var outputs = RunLocked(input, n);
                slot = 0;
                if (left != null) result[0] = FromOutputs(outputs, slot++, false, scale, session.PupilIndex, spec.MirrorRight, session.IrisIndex, session.LidIndex, session.PresentIndex);
                if (right != null) result[1] = FromOutputs(outputs, slot, true, scale, session.PupilIndex, spec.MirrorRight, session.IrisIndex, session.LidIndex, session.PresentIndex);
            }
            return result;
        }

        /// <summary>
        /// The raw network outputs for an input tensor [n, 2, Size, Size] (to_input's layout), in the model's output order
        /// (gaze, gaze_logvar, openness, squint, wide, brow_up, brow_down, and a v3.1 model's pupil), each flattened. Null without a model.
        /// </summary>
        public float[][] RunRaw(float[] input, int n)
        {
            lock (runGate) return session == null ? null : RunLocked(input, n);
        }

        float[][] RunLocked(float[] input, int n)
        {
            long t0 = Stopwatch.GetTimestamp();
            var outputs = session.Run(input, n, spec.Size);
            LastRunMs = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
            return outputs;
        }

        /// <summary>
        /// Eye <paramref name="i"/> of a batch's outputs: gaze times the scale (the right eye's yaw negated back), its mean log variance,
        /// openness, squint, wide, brows; and with a pupil output (index <paramref name="pupil"/>, -1 without) its centre (u, v, the
        /// right eye's u mirrored back when the model's input mirrors it) and visibility (the sigmoid of its logit). An eye beyond 70°
        /// or not finite is absent.
        /// </summary>
        public static EyeRaw FromOutputs(float[][] o, int i, bool right, float scale, int pupil, bool mirrorRight) =>
            FromOutputs(o, i, right, scale, pupil, mirrorRight, -1, -1);

        /// <summary>
        /// As above, and with v3.2's iris (index <paramref name="iris"/>, [n, 4]: u, v, r, logit) and lid (index <paramref name="lid"/>,
        /// [n, 10]: the upper lid's v at <see cref="EyeRaw.LidU"/>, then the lower's) outputs, -1 without; the right eye's u mirrored
        /// back (its lid points reversed) when the model's input mirrors it. A non-finite value leaves that output out.
        /// </summary>
        public static EyeRaw FromOutputs(float[][] o, int i, bool right, float scale, int pupil, bool mirrorRight, int iris, int lid) =>
            FromOutputs(o, i, right, scale, pupil, mirrorRight, iris, lid, -1);

        /// <summary>As above, and with v3.3's present output (index <paramref name="present"/>, [n, 1]: a logit), -1 without.</summary>
        public static EyeRaw FromOutputs(float[][] o, int i, bool right, float scale, int pupil, bool mirrorRight, int iris, int lid, int present)
        {
            bool flip = right && mirrorRight;
            double yaw = o[0][i * 2] * (double)scale, pitch = o[0][i * 2 + 1] * (double)scale;
            if (double.IsNaN(yaw) || double.IsInfinity(yaw) || double.IsNaN(pitch) || double.IsInfinity(pitch) || Math.Abs(yaw) > 70 || Math.Abs(pitch) > 70)
                return default; // nonsense output (e.g. no eye in view): this eye is not seen
            if (right) yaw = -yaw;
            var e = new EyeRaw
            {
                Present = true, YawDeg = (float)yaw, PitchDeg = (float)pitch,
                LogVar = (o[1][i * 2] + o[1][i * 2 + 1]) / 2f,
                Open = o[2][i], Squint = o[3][i], Wide = o[4][i],
                BrowUp = o.Length > 5 ? o[5][i] : 0f, BrowDown = o.Length > 6 ? o[6][i] : 0f,
            };
            if (pupil >= 0 && pupil < o.Length && o[pupil].Length >= (i + 1) * 3)
            {
                float u = o[pupil][i * 3], v = o[pupil][i * 3 + 1], logit = o[pupil][i * 3 + 2];
                if (!float.IsNaN(u) && !float.IsInfinity(u) && !float.IsNaN(v) && !float.IsInfinity(v) && !float.IsNaN(logit))
                {
                    e.HasPupil = true;
                    e.PupilU = flip ? 1f - u : u;
                    e.PupilV = v;
                    e.PupilVisible = (float)(1.0 / (1.0 + Math.Exp(-logit)));
                }
            }
            if (iris >= 0 && iris < o.Length && o[iris].Length >= (i + 1) * 4)
            {
                float u = o[iris][i * 4], v = o[iris][i * 4 + 1], r = o[iris][i * 4 + 2], logit = o[iris][i * 4 + 3];
                if (Finite(u) && Finite(v) && Finite(r) && !float.IsNaN(logit))
                {
                    e.HasIris = true;
                    e.IrisU = flip ? 1f - u : u;
                    e.IrisV = v; e.IrisR = r;
                    e.IrisVisible = (float)(1.0 / (1.0 + Math.Exp(-logit)));
                }
            }
            if (present >= 0 && present < o.Length && o[present].Length >= i + 1 && !float.IsNaN(o[present][i]))
            {
                e.HasSeen = true;
                e.Seen = (float)(1.0 / (1.0 + Math.Exp(-o[present][i])));
            }
            if (lid >= 0 && lid < o.Length && o[lid].Length >= (i + 1) * 10)
            {
                var up = new float[5]; var lo = new float[5]; bool ok = true;
                for (int k = 0; k < 5; k++)
                {
                    int src = flip ? 4 - k : k;
                    up[k] = o[lid][i * 10 + src]; lo[k] = o[lid][i * 10 + 5 + src];
                    ok &= Finite(up[k]) && Finite(lo[k]);
                }
                if (ok) { e.LidUpper = up; e.LidLower = lo; }
            }
            return e;
        }

        static bool Finite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);

        public void Dispose()
        {
            lock (loadGate)
                lock (runGate)
                {
                    if (disposed) return;
                    disposed = true;
                    session?.Dispose();
                    session = null;
                    activeProvider = null;
                }
        }
    }

    /// <summary>The live view's probe session (<see cref="EyeModel.CreateProbe"/>).</summary>
    sealed class EyeProbe : IEyeProbe
    {
        readonly OrtSession session;
        public int Size { get; }
        public float GazeScaleDeg { get; }
        public EyeProbe(OrtSession s, int size, float scale) { session = s; Size = size; GazeScaleDeg = scale; }
        public float[][] Run(float[] input, int n) => session.Run(input, n, Size);
        public void Dispose() => session.Dispose();
    }

    /// <summary>The only class that touches ORT types.</summary>
    sealed class OrtSession : IDisposable
    {
        readonly InferenceSession session;
        readonly RunOptions run = new RunOptions();
        readonly string[] inputNames, outputNames;
        public readonly string Provider;
        /// <summary>The index of the output named "pupil" (the model contract's v3.1), or -1.</summary>
        public readonly int PupilIndex = -1;
        /// <summary>The indices of the outputs named "iris" and "lid_curve" (the model contract's v3.2), or -1.</summary>
        public readonly int IrisIndex = -1, LidIndex = -1;
        /// <summary>The index of the output named "present" (the model contract's v3.3), or -1.</summary>
        public readonly int PresentIndex = -1;
        /// <summary>Why the requested provider is not the one running, or null.</summary>
        public readonly string Note;

        public OrtSession(byte[] model, bool directMl, int threads, int deviceId)
        {
            if (directMl)
            {
                try
                {
                    if (!OrtRuntime.LoadDirectMl(out string error)) throw new InvalidOperationException(error);
                    using (var options = Options(threads))
                    {
                        options.EnableMemoryPattern = false; // the DirectML provider requires it off
                        options.AppendExecutionProvider_DML(deviceId);
                        session = new InferenceSession(model, options);
                    }
                    Provider = "DirectML";
                }
                catch (Exception e) when (!(e is OutOfMemoryException))
                {
                    Note = "DirectML is not available (" + e.Message + "); using the CPU.";
                }
            }
            if (session == null)
            {
                using (var options = Options(threads)) session = new InferenceSession(model, options);
                Provider = "CPU";
            }
            inputNames = new[] { session.InputNames[0] };
            outputNames = new string[session.OutputNames.Count];
            for (int i = 0; i < outputNames.Length; i++) { outputNames[i] = session.OutputNames[i]; if (outputNames[i] == "pupil") PupilIndex = i; else if (outputNames[i] == "iris") IrisIndex = i; else if (outputNames[i] == "lid_curve") LidIndex = i; else if (outputNames[i] == "present") PresentIndex = i; }
            if (outputNames.Length < 5) { session.Dispose(); throw new InvalidDataException("model.onnx has " + outputNames.Length + " outputs; the eye model has at least 5 (gaze, gaze_logvar, openness, squint, wide)."); }
        }

        static SessionOptions Options(int threads)
        {
            var o = new SessionOptions
            {
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
                IntraOpNumThreads = threads,
                InterOpNumThreads = 1,
            };
            // No busy-waiting between frames: the pool's threads would otherwise spin on cores a VR game needs.
            o.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
            return o;
        }

        public float[][] Run(float[] input, int n, int size)
        {
            using (var value = OrtValue.CreateTensorValueFromMemory(input, new long[] { n, 2, size, size }))
            using (var results = session.Run(run, inputNames, new[] { value }, outputNames))
            {
                var outputs = new float[results.Count][];
                for (int i = 0; i < outputs.Length; i++) outputs[i] = results[i].GetTensorDataAsSpan<float>().ToArray();
                return outputs;
            }
        }

        public void Dispose() { session.Dispose(); run.Dispose(); }
    }
}
