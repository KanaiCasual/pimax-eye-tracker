// Eye tracking: recording sessions in Dream Air Eye Tracking's format, which the app's trainer (dae_eye.data) reads.
// Ported from Dream Air Eye Tracking (eyetrack/recorder.py SessionWriter, run_session), Copyright (C) 2026 Venti FBT LLC, used
// with the author's permission. See ATTRIBUTION.txt.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DreamAirEye.Eye
{
    /// <summary>One labels.csv row before the writer adds frame_id, eye, byte_offset and byte_len. NaN is written empty.</summary>
    public sealed class EyeSessionRow
    {
        public long StreamSeq;
        public double TSession;
        public int StepIndex;
        public string Kind = "", Phase = "";
        public bool Settle;
        public double TargetYaw = double.NaN, TargetPitch = double.NaN, TargetX = double.NaN, TargetY = double.NaN, PanelYaw = double.NaN, PanelPitch = double.NaN;
        /// <summary>The dot's distance (target_dist_m), on every row: the step's <see cref="EyeStep.DistM"/>, 2 m but for the close dots.</summary>
        public double TargetDist = EyeGeometry.DotDistanceM;
        public EyeLabels Labels = new EyeLabels { OpennessL = double.NaN, OpennessR = double.NaN, Squint = double.NaN, Wide = double.NaN, BrowUp = double.NaN, BrowDown = double.NaN, GazeValidL = double.NaN, GazeValidR = double.NaN };
    }

    /// <summary>
    /// A session folder as recorder.py writes it: left.bin and right.bin (JPEG images back to back), labels.csv
    /// (one row per frame, Python's csv dialect) and, from <see cref="WriteMeta"/>, meta.json. Frames are written on a background
    /// thread; the .bin files are flushed before the CSV, so a trainer reading along never sees a row past the end of a file.
    /// </summary>
    public sealed class EyeSessionWriter : IDisposable
    {
        public static readonly string[] CsvFields = { "frame_id", "eye", "byte_offset", "byte_len", "stream_seq", "t_session", "step_index",
            "kind", "phase", "settle", "target_yaw_deg", "target_pitch_deg", "target_x_m", "target_y_m",
            "panel_yaw_deg", "panel_pitch_deg", "openness_l", "openness_r", "squint", "wide",
            "brow_up", "brow_down", "gaze_valid_l", "gaze_valid_r", "head_yaw_deg", "head_pitch_deg", "head_roll_deg", "head_x_m", "head_y_m", "head_z_m",
            "target_dist_m" }; // last, after the original's columns, so readers by position keep working
        public const int QueueSize = 4000;
        static readonly string[] EyeNames = { "left", "right" };

        public readonly string Folder;
        readonly FileStream[] bins = new FileStream[2];
        readonly StreamWriter csv;
        readonly BlockingCollection<(int Eye, byte[] Jpeg, GrayFrame Raw, EyeSessionRow Row)> queue = new BlockingCollection<(int, byte[], GrayFrame, EyeSessionRow)>(QueueSize);
        readonly Thread thread;
        readonly long[] offsets = new long[2];
        readonly long[] counts = new long[2];
        long nextId, dropped;
        readonly Dictionary<int, int> pictured = new Dictionary<int, int>(); // step: a bit for each eye with a written row after the settle
        bool closed;
        volatile string failure;
        /// <summary>How long <see cref="Close"/> waits for the queued frames to reach the disk.</summary>
        public int CloseWaitMs = 30000;

        public EyeSessionWriter(string folder)
        {
            Folder = folder;
            Directory.CreateDirectory(folder);
            for (int e = 0; e < 2; e++) bins[e] = new FileStream(Path.Combine(folder, EyeNames[e] + ".bin"), FileMode.Create, FileAccess.Write, FileShare.Read);
            csv = new StreamWriter(new FileStream(Path.Combine(folder, "labels.csv"), FileMode.Create, FileAccess.Write, FileShare.Read), new UTF8Encoding(false)) { NewLine = "\r\n" };
            csv.WriteLine(string.Join(",", CsvFields));
            csv.Flush();
            thread = new Thread(Run) { IsBackground = true, Name = "Eye session writer" };
            thread.Start();
        }

        public long Left => Interlocked.Read(ref counts[0]);
        public long Right => Interlocked.Read(ref counts[1]);
        public long Dropped => Interlocked.Read(ref dropped);

        // Take the pixels and their timestamp from the same snapshot.
        internal static (long Seq, double T, byte[] Jpeg, GrayFrame Raw) Latest(IEyeFrameSource source)
        {
            var raw = source.Latest();
            return raw == null ? default : (raw.Seq, raw.T, null, raw);
        }

        /// <summary>Queues one frame (eye 0 left, 1 right); a full queue drops it and counts it.</summary>
        public void Put(int eye, byte[] jpeg, EyeSessionRow row) => Put(eye, jpeg, null, row);

        internal void Put(int eye, byte[] jpeg, GrayFrame raw, EyeSessionRow row)
        {
            bool added;
            try { added = !closed && queue.TryAdd((eye, jpeg, raw, row)); }
            catch (InvalidOperationException) { added = false; } // closed meanwhile
            if (!added) Interlocked.Increment(ref dropped);
        }

        /// <summary>The writer's thread, which owns the files: a disk that fails or stalls must neither end the app nor have them closed under it.</summary>
        void Run()
        {
            try { using (csv) using (bins[0]) using (bins[1]) Write(); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { failure = e.Message; }
        }

        void Write()
        {
            var flushed = System.Diagnostics.Stopwatch.StartNew();
            // Rows wait here until the frames they point to are flushed: the CSV file gets nothing before its .bin data is on disk.
            var pending = new StringBuilder();
            void Flush()
            {
                foreach (var b in bins) b.Flush();
                csv.Write(pending.ToString());
                csv.Flush();
                pending.Clear();
                flushed.Restart();
            }
            MemoryStream encoded = null;
            foreach (var (eye, jpeg, raw, row) in queue.GetConsumingEnumerable())
            {
                int length;
                if (raw == null)
                {
                    length = jpeg.Length;
                    bins[eye].Write(jpeg, 0, length);
                }
                else
                {
                    // Encode only accepted frames. Keep the camera's orientation: the trainer handles mirroring.
                    var image = BitmapSource.Create(raw.Width, raw.Height, 96, 96, PixelFormats.Gray8, null, raw.Pixels, raw.Width);
                    var encoder = new JpegBitmapEncoder { QualityLevel = 95 };
                    encoder.Frames.Add(BitmapFrame.Create(image));
                    if (encoded == null) encoded = new MemoryStream();
                    encoded.SetLength(0);
                    encoder.Save(encoded);
                    length = (int)encoded.Length;
                    encoded.WriteTo(bins[eye]);
                }
                pending.Append(Line(nextId++, EyeNames[eye], offsets[eye], length, row)).Append("\r\n");
                offsets[eye] += length;
                Interlocked.Increment(ref counts[eye]);
                if (!row.Settle) lock (pictured) { pictured.TryGetValue(row.StepIndex, out int had); pictured[row.StepIndex] = had | 1 << eye; }
                if (flushed.ElapsedMilliseconds > 1000 || queue.Count == 0) Flush();
            }
            encoded?.Dispose();
            Flush();
        }

        /// <summary>One CSV line as Python's csv.DictWriter writes the original's row (round(v, 4), NaN and unknowns empty).</summary>
        public static string Line(long frameId, string eye, long offset, int length, EyeSessionRow r)
        {
            var l = r.Labels;
            string F4(double v) => PyFloat(v, 4);
            return string.Join(",", new[]
            {
                frameId.ToString(CultureInfo.InvariantCulture), eye, offset.ToString(CultureInfo.InvariantCulture), length.ToString(CultureInfo.InvariantCulture),
                r.StreamSeq.ToString(CultureInfo.InvariantCulture), PyFloat(r.TSession, 5), r.StepIndex.ToString(CultureInfo.InvariantCulture),
                r.Kind, r.Phase, r.Settle ? "1" : "0",
                F4(r.TargetYaw), F4(r.TargetPitch), F4(r.TargetX), F4(r.TargetY), F4(r.PanelYaw), F4(r.PanelPitch),
                F4(l.OpennessL), F4(l.OpennessR), F4(l.Squint), F4(l.Wide), F4(l.BrowUp), F4(l.BrowDown), F4(l.GazeValidL), F4(l.GazeValidR),
                "", "", "", "", "", "", // head pose: the dots are fixed to the headset, so none is needed (or known)
                F4(r.TargetDist),
            });
        }

        /// <summary>Python's repr(round(v, digits)): "1.0", "-0.25", "1e-05"; NaN as an empty field.</summary>
        public static string PyFloat(double v, int digits)
        {
            if (double.IsNaN(v) || double.IsInfinity(v)) return "";
            v = Math.Round(v, digits, MidpointRounding.ToEven);
            string s = v.ToString("R", CultureInfo.InvariantCulture);
            int e = s.IndexOf('E');
            if (e >= 0)
            {
                string mant = s.Substring(0, e), exp = s.Substring(e + 1);
                int n = int.Parse(exp, CultureInfo.InvariantCulture);
                if (n >= -4 && n < 16) return v.ToString("0.###################", CultureInfo.InvariantCulture);
                return mant + "e" + (n < 0 ? "-" : "+") + Math.Abs(n).ToString("00", CultureInfo.InvariantCulture);
            }
            if (s.IndexOf('.') < 0) s += ".0";
            return s;
        }

        /// <summary>Which eyes (bit 0 left, bit 1 right) have a written frame of <paramref name="step"/> after its settle time; all of them once <see cref="Close"/> has returned.</summary>
        public int Pictured(int step) { lock (pictured) return pictured.TryGetValue(step, out int eyes) ? eyes : 0; }

        /// <summary>Writes the queued frames and closes the files. Null when all of it is on disk, else why not.</summary>
        public string Close()
        {
            closed = true;
            queue.CompleteAdding();
            return !thread.Join(CloseWaitMs) ? "the disk did not take the last pictures in time" : failure;
        }

        public void Dispose() => Close();

        /// <summary>How long <see cref="Discard"/> waits for a program reading labels.csv to let go of it.</summary>
        public const int DiscardWaitMs = 10000;

        /// <summary>
        /// After <see cref="Close"/>: rewrites labels.csv without the rows of <paramref name="steps"/> (their images stay in the .bin
        /// files, unreferenced) and takes them off the frame counts. Null when done, else why not (labels.csv is then unchanged).
        /// </summary>
        public string Discard(ICollection<int> steps)
        {
            string path = Path.Combine(Folder, "labels.csv"), temp = path + ".tmp";
            int column = Array.IndexOf(CsvFields, "step_index");
            var gone = new long[2];
            try
            {
                using (var read = new StreamReader(path, Encoding.UTF8))
                using (var write = new StreamWriter(temp, false, new UTF8Encoding(false)) { NewLine = "\r\n" })
                {
                    write.WriteLine(read.ReadLine());
                    for (string line; (line = read.ReadLine()) != null;)
                    {
                        var cells = line.Split(',');
                        if (steps.Contains(int.Parse(cells[column], CultureInfo.InvariantCulture))) gone[cells[1] == EyeNames[0] ? 0 : 1]++;
                        else write.WriteLine(line);
                    }
                }
                EyeFiles.Replace(temp, path, DiscardWaitMs);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { return "labels.csv could not be rewritten: " + e.Message; }
            for (int e = 0; e < 2; e++) Interlocked.Add(ref counts[e], -gone[e]);
            return null;
        }

        /// <summary>meta.json: what recorder.py writes (the trainer reads geometry.distance_m, ipd_mm and config.recorded_by).</summary>
        public void WriteMeta(Dictionary<string, object> meta)
        {
            var json = new JavaScriptSerializer().Serialize(meta);
            File.WriteAllText(Path.Combine(Folder, "meta.json"), json, new UTF8Encoding(false));
        }
    }

    /// <summary>
    /// One recording session (recorder.py run_session) on the shared step runner (<see cref="EyeScriptRun"/>): it waits for both
    /// cameras, then writes every frame of a recorded step, at most <see cref="EyeRecorderSettings.SaveFpsCap"/> a second per eye.
    /// </summary>
    public sealed class EyeRecording : EyeScriptRun
    {
        public const double StreamWaitS = 15.0;

        readonly bool topUp;
        readonly string note;
        double created = double.NaN;

        /// <summary>Raised once from <see cref="End"/>: the session folder (null when nothing was recorded) and what to tell the user.</summary>
        public event Action<string, string> Finished;

        /// <summary>The two cameras may be null in tests that call <see cref="EyeScriptRun.OnFrame"/> themselves.</summary>
        public EyeRecording(List<EyeStep> steps, EyeRecorderSettings rc, string sessionsDir, double ipdMm, IEyeCues cues, IEyeFrameSource left, IEyeFrameSource right, bool topUp = false, string note = "",
            IEyePromptCheck check = null)
            : base(steps, rc, cues, sessionsDir, ipdMm, left, right, check)
        {
            this.topUp = topUp; this.note = note ?? "";
            Progress = "Waiting for the eye cameras…";
        }

        public override string Name => note == EyeRecordings.RefreshNote ? "Refresh recording" : topUp ? "Top-up recording" : "Recording";
        public long FramesLeft => writer?.Left ?? 0;
        public long FramesRight => writer?.Right ?? 0;

        protected override EyePrompt? NotReady(double now)
        {
            if (double.IsNaN(created)) created = now;
            bool both; lock (sync) both = seen[0] && seen[1];
            if (both) return null;
            if (now - created > StreamWaitS) return new EyePrompt { Done = true, Text = "No eye images" };
            return new EyePrompt { Text = "Waiting for the eye cameras…" };
        }

        protected override void Begin(double now)
        {
            var w = NewWriter();
            lock (sync) writer = w;
            base.Begin(now);
        }

        public override void End(bool aborted, string reason)
        {
            if (!Stop()) return;
            var w = writer;
            if (w == null)
            {
                string error = CameraError;
                Finished?.Invoke(null, aborted ? "Recording stopped before it began (" + (reason ?? "stopped") + "). Nothing was recorded."
                    : "No eye images arrived from both cameras within " + StreamWaitS + " s, so nothing was recorded." + (string.IsNullOrEmpty(error) ? "" : " " + error));
                return;
            }
            var closed = CloseWriter(aborted);
            bool cut = aborted || closed.Nothing, unusable = closed.Unclean != null;
            var meta = new Dictionary<string, object>
            {
                ["started"] = startedAt.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture),
                ["ended"] = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture),
                ["aborted"] = cut || unusable, ["quick"] = false, ["topup"] = topUp, ["note"] = note, ["ipd_mm"] = ipdMm,
                ["frames_saved"] = new Dictionary<string, object> { ["left"] = w.Left, ["right"] = w.Right },
                ["frames_dropped_by_writer"] = w.Dropped, ["retakes"] = Retakes,
                ["geometry"] = EyeGeometry.PanelMeta(rc),
                ["config"] = new Dictionary<string, object> { ["recorder"] = rc.ToDictionary(), ["recorded_by"] = "DreamAirEye", ["label_version"] = EyeProtocol.LabelVersion },
                ["steps"] = StepsMeta(),
            };
            if (unusable) meta["aborted_reason"] = closed.Unclean;
            string message;
            try
            {
                w.WriteMeta(meta);
                message = "Recording saved: " + w.Left + " left and " + w.Right + " right frames." + (w.Dropped > 0 ? " " + w.Dropped + " frames were dropped because the disk could not keep up." : "");
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { message = "The recording's meta.json could not be written: " + e.Message; }
            // A finished recording is the user's time: never deleted, even when it cannot be used as it is.
            if (unusable) message = "The recording is saved in " + w.Folder + ", but it could not be finished (" + closed.Unclean + "), so it is marked unusable and is not trained on.";
            if (!cut) { Finished?.Invoke(w.Folder, message + closed.Missing); return; }
            // Not finished, or nothing in it: never trained on. meta.json (written above) says aborted, so the trainer leaves it out
            // if it can't go.
            string why = EyeRecordings.Remove(w.Folder);
            message = (aborted ? "Recording stopped early" + (string.IsNullOrEmpty(reason) ? "" : " (" + reason + ")") + ", so it was not kept: only a recording that reaches the end is used for training."
                    : "No pictures from both eyes arrived for anything that was asked, so the recording was not kept.")
                + (why == null ? "" : " It could not be deleted (" + why + "); it is left out of training.");
            Finished?.Invoke(why == null ? null : w.Folder, message);
        }
    }
}
