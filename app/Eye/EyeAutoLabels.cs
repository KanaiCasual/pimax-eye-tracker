// Eye tracking: labels for training from the image finders. Before training, the app runs the pupil finder (EyePupil), the iris
// finder (EyeIris) and the lid finder (EyeLids) over a recording's frames and writes what they are sure of to labels_auto.json in
// the recording's folder, for the trainer to learn the pupil, the iris and the lids from (docs/eye-model-contract.md).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace DreamAirEye.Eye
{
    /// <summary>
    /// labels_auto.json of one recording: per labelled frame and eye the pupil centre, the iris circle and the lid lines the finders
    /// are confident of, in camera pixels of the raw (unmirrored) frame, pixel (0, 0)'s centre at (0.5, 0.5), as labels_manual.json.
    /// </summary>
    public static class EyeAutoLabels
    {
        /// <summary>The file format and the finders that wrote it: 2 since the eyelid finder looks at several edges per column (2026-12-20); a recording labelled with another version is labelled again before training.</summary>
        public const int Version = 2;
        public const string FileName = "labels_auto.json", Source = "dae-finders";
        /// <summary>
        /// A recording is labelled at about this many frames (every n-th frame of each eye in the fixation, pursuit and eyelid prompts):
        /// the finders and the JPEG decode take about 1.5 ms a frame at camera resolution, so a full recording (46 000 frames there,
        /// every 3rd labelled) takes about 5 s on 31 cores, and neighbouring frames 30 ms apart would add little.
        /// </summary>
        public const int TargetFrames = 16000;
        /// <summary>
        /// How sure each finder must be for its label to be written. Pupil 0.75: on the user's recordings almost every pupil the finder
        /// shows scores 1, and none of the closed-eye frames has one at 0.5. Iris 0.6 with a pupil, 0.8 without one (it then stands
        /// alone; the iris confidence ramps saturate on clean circles). Lids at the lid finder's own <see cref="EyeLids.ConfidentAt"/>.
        /// </summary>
        public const double PupilAt = 0.75, IrisAt = 0.6, IrisAloneAt = 0.8;

        static readonly HashSet<string> Kinds = new HashSet<string> { "fixation", "pursuit", "eyelid" };

        public static string FilePath(string sessionDir) => Path.Combine(sessionDir, FileName);

        /// <summary>labels_auto.json exists and was written by this version of the finders.</summary>
        public static bool Current(string sessionDir)
        {
            try
            {
                string path = FilePath(sessionDir);
                if (!File.Exists(path)) return false;
                var head = new char[128];
                int got;
                using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var r = new StreamReader(f, Encoding.UTF8)) got = r.ReadBlock(head, 0, head.Length);
                return new string(head, 0, got).StartsWith(Head(), StringComparison.Ordinal);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ArgumentException) { return false; }
        }

        /// <summary>The file's opening, which <see cref="Current"/> checks: the version first, then the source.</summary>
        static string Head() => "{\"version\": " + Version.ToString(CultureInfo.InvariantCulture) + ", \"source\": \"" + Source + "\"";

        /// <summary>One frame's finds, in camera pixels; geometry null where its finder isn't sure enough.</summary>
        public sealed class Entry
        {
            public long FrameId;
            public int Eye;
            public double[] Pupil, Iris;
            public double PupilConf, IrisConf, LidConf;
            public double[][] LidUpper, LidLower;
        }

        /// <summary>
        /// Labels a recording and writes labels_auto.json atomically (a temporary file, then a replace). Runs the finders on every
        /// n-th frame (<see cref="TargetFrames"/>) of each eye in the fixation, pursuit and eyelid prompts, on the eye's crop of the
        /// installed model (model_meta.json two folders up; the whole frame without a the app model) at camera resolution, on all cores
        /// but one. <paramref name="progress"/> gets 0..1 on the calling thread. Throws <see cref="OperationCanceledException"/> when
        /// <paramref name="ct"/> is cancelled (no file is written then), IOException when the recording can't be read or the file
        /// can't be written.
        /// </summary>
        public static void Write(string sessionDir, CancellationToken ct, Action<double> progress)
        {
            progress?.Invoke(0);
            var rows = EyeSessionFiles.ReadLabels(sessionDir).Where(r => Kinds.Contains(r.Kind)).ToList();
            int stride = Math.Max(1, (int)Math.Ceiling(rows.Count / (double)TargetFrames));
            var picked = new List<EyeSessionFrame>();
            var seen = new int[2];
            foreach (var r in rows) if (seen[r.Eye]++ % stride == 0) picked.Add(r);
            var spec = ModelSpec(sessionDir);
            var found = new Entry[picked.Count];
            int frameW = 0, frameH = 0, done = 0;
            using (var images = new EyeSessionImages(sessionDir))
            {
                var work = Task.Run(() => Parallel.For(0, picked.Count,
                    new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 1) },
                    i =>
                    {
                        var g = images.Gray(picked[i]);
                        if (g != null)
                        {
                            Interlocked.CompareExchange(ref frameW, g.Width, 0);
                            Interlocked.CompareExchange(ref frameH, g.Height, 0);
                            found[i] = Label(g, picked[i].Eye == 1, spec);
                            if (found[i] != null) found[i].FrameId = picked[i].FrameId;
                        }
                        Interlocked.Increment(ref done);
                    }), ct);
                // progress from the calling thread while the cores work
                while (!((IAsyncResult)work).AsyncWaitHandle.WaitOne(100)) progress?.Invoke(0.98 * Volatile.Read(ref done) / Math.Max(1, picked.Count));
                work.GetAwaiter().GetResult(); // rethrows a cancellation or a failure
            }
            ct.ThrowIfCancellationRequested();
            Save(sessionDir, ToJson(frameW > 0 ? frameW : 200, frameH > 0 ? frameH : 200, found.Where(e => e != null)));
            progress?.Invoke(1);
        }

        /// <summary>The installed model's input (its crops) for a recording in &lt;type&gt;\sessions\&lt;name&gt;; the whole frame without one.</summary>
        internal static EyeInputSpec ModelSpec(string sessionDir)
        {
            try
            {
                string typeDir = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(sessionDir).TrimEnd(Path.DirectorySeparatorChar)));
                string meta = typeDir != null ? Path.Combine(typeDir, "model_meta.json") : null;
                if (meta != null && File.Exists(meta))
                {
                    string text;
                    using (var f = new FileStream(meta, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var r = new StreamReader(f)) text = r.ReadToEnd();
                    if (new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.DeserializeObject(text) is Dictionary<string, object> d
                        && EyeInputSpec.FromMeta(d, out _) is EyeInputSpec s) return s;
                }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ArgumentException || e is InvalidOperationException) { }
            return EyeInputSpec.WholeFrame();
        }

        /// <summary>
        /// The finders on one camera frame: the eye's crop at camera resolution, then the pupil, the iris (from the pupil) and the lids
        /// (around the iris, else the pupil, else the crop's centre), mapped back to camera pixels. Null when no finder is sure enough.
        /// </summary>
        public static Entry Label(GrayFrame g, bool right, EyeInputSpec spec)
        {
            spec.CropRect(right, g.Width, g.Height, out int x0, out int y0, out int cw, out int ch);
            byte[] img;
            if (x0 == 0 && y0 == 0 && cw == g.Width && ch == g.Height) img = g.Pixels;
            else
            {
                img = new byte[cw * ch];
                for (int r = 0; r < ch; r++) Buffer.BlockCopy(g.Pixels, (y0 + r) * g.Width + x0, img, r * cw, cw);
            }
            var e = new Entry { Eye = right ? 1 : 0 };
            var pupil = EyePupil.Find(img, cw, ch);
            var iris = EyeIris.Find(img, cw, ch, pupil);
            double cx = cw / 2.0, cy = ch / 2.0, irisR = double.NaN;
            if (pupil is EyePupilFix p)
            {
                e.PupilConf = p.Confidence;
                if (p.Confidence >= PupilAt) e.Pupil = new[] { x0 + p.X + 0.5, y0 + p.Y + 0.5 };
                if (p.Confident) { cx = p.X + 0.5; cy = p.Y + 0.5; }
            }
            if (iris is EyeIrisFix i)
            {
                e.IrisConf = i.Confidence;
                if (i.Confidence >= (e.Pupil != null ? IrisAt : IrisAloneAt)) e.Iris = new[] { x0 + i.X, y0 + i.Y, i.R };
                if (i.Confident) { cx = i.X; cy = i.Y; irisR = i.R; }
            }
            var lids = EyeLids.Find(img, cw, ch, cx, cy, irisR);
            if (lids != null)
            {
                e.LidConf = lids.Confidence;
                if (lids.Confident)
                {
                    e.LidUpper = Points(lids.UpperX, lids.UpperY, x0, y0);
                    e.LidLower = Points(lids.LowerX, lids.LowerY, x0, y0);
                }
            }
            return e.Pupil != null || e.Iris != null || e.LidUpper != null ? e : null;
        }

        static double[][] Points(double[] xs, double[] ys, int x0, int y0)
        {
            if (xs == null || ys == null || xs.Length == 0 || xs.Length != ys.Length) return null;
            var pts = new double[xs.Length][];
            for (int k = 0; k < xs.Length; k++) pts[k] = new[] { x0 + xs[k], y0 + ys[k] };
            return pts;
        }

        /// <summary>The file's text: the contract's keys in its order, one frame per line, coordinates to 0.01 px.</summary>
        public static string ToJson(int frameW, int frameH, IEnumerable<Entry> entries)
        {
            var sb = new StringBuilder(Head());
            sb.Append(", \"frame\": [").Append(frameW.ToString(CultureInfo.InvariantCulture)).Append(", ").Append(frameH.ToString(CultureInfo.InvariantCulture)).Append("],\n \"frames\": [");
            bool first = true;
            foreach (var e in entries.OrderBy(e => e.FrameId).ThenBy(e => e.Eye))
            {
                sb.Append(first ? "\n  " : ",\n  ");
                first = false;
                sb.Append("{\"frame_id\": ").Append(e.FrameId.ToString(CultureInfo.InvariantCulture)).Append(", \"eye\": \"").Append(e.Eye == 0 ? "left" : "right").Append('"');
                sb.Append(", \"pupil\": "); Numbers(sb, e.Pupil); sb.Append(", \"pupil_conf\": ").Append(N(e.PupilConf));
                sb.Append(", \"iris\": "); Numbers(sb, e.Iris); sb.Append(", \"iris_conf\": ").Append(N(e.IrisConf));
                sb.Append(", \"lid_upper\": "); Polyline(sb, e.LidUpper); sb.Append(", \"lid_lower\": "); Polyline(sb, e.LidLower);
                sb.Append(", \"lid_conf\": ").Append(N(e.LidConf)).Append('}');
            }
            sb.Append(first ? "]}\n" : "\n]}\n");
            return sb.ToString();
        }

        static string N(double v) => Math.Round(v, 2).ToString("0.##", CultureInfo.InvariantCulture);

        static void Numbers(StringBuilder sb, double[] v)
        {
            if (v == null) { sb.Append("null"); return; }
            sb.Append('[');
            for (int k = 0; k < v.Length; k++) sb.Append(k == 0 ? "" : ", ").Append(N(v[k]));
            sb.Append(']');
        }

        static void Polyline(StringBuilder sb, double[][] pts)
        {
            if (pts == null) { sb.Append("null"); return; }
            sb.Append('[');
            for (int k = 0; k < pts.Length; k++) { if (k > 0) sb.Append(", "); Numbers(sb, pts[k]); }
            sb.Append(']');
        }

        /// <summary>
        /// Writes the file atomically: <c>labels_auto.json.tmp</c>, flushed to disk, then renamed over the old file in one step
        /// (MoveFileEx, as <see cref="EyeManualLabels.Save"/>), tried again for up to half a second while another program holds it.
        /// </summary>
        static void Save(string sessionDir, string json)
        {
            string path = FilePath(sessionDir), tmp = path + ".tmp";
            try
            {
                var bytes = new UTF8Encoding(false).GetBytes(json);
                using (var f = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    f.Write(bytes, 0, bytes.Length);
                    f.Flush(true);
                }
                EyeFiles.Replace(tmp, path, EyeManualLabels.ReplaceWaitMs);
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
    }
}
