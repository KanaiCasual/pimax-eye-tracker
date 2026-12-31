// Eye tracking: the user's own pupil marks. labels_manual.json in a recording's folder (the only file the app writes there after the
// recording), the frames worth marking in a recording, the image finder's and the model's guesses as hints, and the marking itself
// (PupilMarkerWindow is its window). The app's trainer (tools\dae_eye) learns the pupil from the marks.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Runtime.InteropServices;
using System.Threading;
using System.Web.Script.Serialization;

namespace DreamAirEye.Eye
{
    /// <summary>
    /// One frame's mark as labels_manual.json holds it. Points are camera pixels of the recorded JPEG, unmirrored and continuous
    /// (pixel (0, 0)'s centre is (0.5, 0.5)); never the model's crop or input. Keys this version does not know are kept.
    /// </summary>
    public sealed class EyeManualMark
    {
        public const string Visible = "visible", Closed = "closed", NotVisible = "not_visible";
        public long FrameId;
        /// <summary>"left" or "right".</summary>
        public string Eye = "left";
        public int StepIndex;
        public string State = Visible;
        /// <summary>The pupil centre [x, y]; null unless <see cref="State"/> is visible (and until it is marked).</summary>
        public double[] Pupil;
        /// <summary>The iris radius in pixels (the mean of the fit's two radii), or null when not marked.</summary>
        public double? IrisR;
        /// <summary>Points clicked on the visible edge of the iris, and the iris fitted to them (null until they fit one).</summary>
        public List<double[]> IrisPoints = new List<double[]>();
        public EyeIrisFit Iris;
        /// <summary>Points around the eye opening in click order (along the upper lid and back along the lower), and whether it is closed.</summary>
        public List<double[]> Outline = new List<double[]>();
        public bool OutlineClosed;
        /// <summary>A point on the upper and the lower lid [x, y], or null (files from before the outline; shown as plain points).</summary>
        public double[] LidTop, LidBottom;
        public string By = "user";
        /// <summary>When it was marked, UTC, "2026-12-12T12:00:00Z".</summary>
        public string Time = "";
        Dictionary<string, object> extra;

        /// <summary>Anything drawn besides the pupil: iris points, an outline, old lid points.</summary>
        public bool HasShapes => IrisPoints.Count > 0 || Outline.Count > 0 || LidTop != null || LidBottom != null;
        /// <summary>A visible mark with nothing in it (no pupil, no shapes, no iris radius): not worth keeping.</summary>
        public bool IsEmpty => State == Visible && Pupil == null && !HasShapes && IrisR == null;
        /// <summary>The frame counts as marked: a pupil, or closed, or not visible (shapes alone don't).</summary>
        public bool Done => State != Visible || Pupil != null;

        public EyeManualMark Clone()
        {
            var c = (EyeManualMark)MemberwiseClone();
            c.Pupil = (double[])Pupil?.Clone(); c.LidTop = (double[])LidTop?.Clone(); c.LidBottom = (double[])LidBottom?.Clone();
            c.IrisPoints = IrisPoints.Select(p => (double[])p.Clone()).ToList(); c.Iris = Iris?.Clone();
            c.Outline = Outline.Select(p => (double[])p.Clone()).ToList();
            c.extra = extra == null ? null : new Dictionary<string, object>(extra);
            return c;
        }

        static readonly string[] Known = { "frame_id", "eye", "step_index", "state", "pupil", "iris_r", "iris_points", "iris", "eye_outline", "eye_outline_open",
                                           "lid_top", "lid_bottom", "by", "time" };

        static double R(double v) => Math.Round(v, 2, MidpointRounding.AwayFromZero);
        static object Pt(double[] p) => p == null ? null : new object[] { R(p[0]), R(p[1]) };
        static object Pts(List<double[]> p) => p.Count == 0 ? null : p.Select(Pt).ToArray();

        public Dictionary<string, object> ToJson()
        {
            var d = new Dictionary<string, object>
            {
                ["frame_id"] = FrameId, ["eye"] = Eye, ["step_index"] = StepIndex, ["state"] = State,
                ["pupil"] = State == Visible ? Pt(Pupil) : null, ["iris_r"] = IrisR.HasValue ? (object)R(IrisR.Value) : null,
                ["iris_points"] = Pts(IrisPoints), ["iris"] = Iris?.ToJson(), ["eye_outline"] = OutlineClosed ? Pts(Outline) : null,
            };
            // an outline still being drawn is kept (The app's own key; the trainer reads none of the shapes but iris_r)
            if (!OutlineClosed && Outline.Count > 0) d["eye_outline_open"] = Pts(Outline);
            if (LidTop != null) d["lid_top"] = Pt(LidTop);
            if (LidBottom != null) d["lid_bottom"] = Pt(LidBottom);
            d["by"] = By; d["time"] = Time;
            if (extra != null) foreach (var kv in extra) d[kv.Key] = kv.Value;
            return d;
        }

        static double? Num(object v)
        {
            if (v == null || v is bool || v is string) return null;
            try { double d = Convert.ToDouble(v, CultureInfo.InvariantCulture); return double.IsNaN(d) || double.IsInfinity(d) ? (double?)null : d; } catch (Exception) { return null; }
        }

        static double[] Point(object v) => v is object[] a && a.Length == 2 && Num(a[0]) is double x && Num(a[1]) is double y ? new[] { x, y } : null;

        /// <summary>A list of points, or empty when the value is missing or any entry is not a point.</summary>
        static List<double[]> Points(object v)
        {
            if (!(v is object[] a)) return new List<double[]>();
            var list = a.Select(Point).ToList();
            return list.Any(p => p == null) ? new List<double[]>() : list;
        }

        /// <summary>A mark from one entry of "frames"; null when it has no frame_id, eye or known state, or is visible with neither a pupil nor shapes.</summary>
        public static EyeManualMark FromJson(Dictionary<string, object> d)
        {
            if (d == null || !(Num(d.TryGetValue("frame_id", out var id) ? id : null) is double frame) || !(d.TryGetValue("eye", out var e) && (e as string == "left" || e as string == "right"))) return null;
            string state = d.TryGetValue("state", out var s) ? s as string : null;
            if (state != Visible && state != Closed && state != NotVisible) return null;
            object Get(string k) => d.TryGetValue(k, out var v) ? v : null;
            var m = new EyeManualMark
            {
                FrameId = (long)frame, Eye = (string)e, State = state,
                StepIndex = Num(Get("step_index")) is double si ? (int)si : 0,
                Pupil = state == Visible ? Point(Get("pupil")) : null,
                IrisR = Num(Get("iris_r")),
                IrisPoints = Points(Get("iris_points")), Iris = EyeIrisFit.FromJson(Get("iris")),
                LidTop = Point(Get("lid_top")), LidBottom = Point(Get("lid_bottom")),
                By = Get("by") is string bys ? bys : "user", Time = Get("time") is string ts ? ts : "",
            };
            var closedOutline = Points(Get("eye_outline"));
            if (closedOutline.Count >= 3) { m.Outline = closedOutline; m.OutlineClosed = true; }
            else m.Outline = Points(Get("eye_outline_open"));
            if (state == Visible && m.Pupil == null && !m.HasShapes) return null;
            foreach (var kv in d) if (Array.IndexOf(Known, kv.Key) < 0) (m.extra ?? (m.extra = new Dictionary<string, object>()))[kv.Key] = kv.Value;
            return m;
        }
    }

    /// <summary>
    /// labels_manual.json of one recording: the user's marks, one per frame and eye. <see cref="Save"/> writes it atomically (a
    /// temporary file in the same folder, then a replace), so the trainer never reads half a file; no other file of the recording is
    /// ever written.
    /// </summary>
    public sealed class EyeManualLabels
    {
        public const string FileName = "labels_manual.json";
        public const int Version = 1;
        public readonly string Folder;
        readonly List<EyeManualMark> marks = new List<EyeManualMark>();
        readonly Dictionary<(long, string), EyeManualMark> byFrame = new Dictionary<(long, string), EyeManualMark>();
        Dictionary<string, object> extra;

        EyeManualLabels(string folder) { Folder = folder; }

        public string FilePath => Path.Combine(Folder, FileName);
        public IReadOnlyList<EyeManualMark> Marks => marks;
        /// <summary>Why the file could not be read (it is then treated as empty and replaced on the first save), or null.</summary>
        public string LoadError { get; private set; }

        /// <summary>The marks in <paramref name="folder"/>; none when there is no file yet.</summary>
        public static EyeManualLabels Load(string folder)
        {
            var l = new EyeManualLabels(folder);
            string path = l.FilePath;
            if (!File.Exists(path)) return l;
            try
            {
                string text;
                using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var r = new StreamReader(f, Encoding.UTF8)) text = r.ReadToEnd();
                var root = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.DeserializeObject(text) as Dictionary<string, object>;
                if (root == null) throw new InvalidDataException("not a JSON object");
                if (root.TryGetValue("frames", out var frames) && frames is object[] list)
                    foreach (var o in list)
                        if (EyeManualMark.FromJson(o as Dictionary<string, object>) is EyeManualMark m) l.Put(m);
                foreach (var kv in root) if (kv.Key != "version" && kv.Key != "frames") (l.extra ?? (l.extra = new Dictionary<string, object>()))[kv.Key] = kv.Value;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ArgumentException || e is InvalidOperationException || e is InvalidDataException)
            {
                l.LoadError = "Couldn't read " + FileName + " (" + e.Message + ").";
            }
            return l;
        }

        void Put(EyeManualMark m)
        {
            var key = (m.FrameId, m.Eye);
            if (byFrame.TryGetValue(key, out var old)) marks[marks.IndexOf(old)] = m; else marks.Add(m);
            byFrame[key] = m;
        }

        public EyeManualMark Get(long frameId, string eye) => byFrame.TryGetValue((frameId, eye), out var m) ? m : null;

        /// <summary>Adds the mark, or replaces the one of the same frame and eye in its place.</summary>
        public void Set(EyeManualMark m) => Put(m);

        public bool Remove(long frameId, string eye)
        {
            if (!byFrame.TryGetValue((frameId, eye), out var m)) return false;
            byFrame.Remove((frameId, eye));
            marks.Remove(m);
            return true;
        }

        /// <summary>The file's text: version 1, one frame per line.</summary>
        public string ToJson()
        {
            var json = new JavaScriptSerializer();
            var sb = new StringBuilder();
            sb.Append("{\"version\": ").Append(Version.ToString(CultureInfo.InvariantCulture));
            if (extra != null) foreach (var kv in extra) sb.Append(", ").Append(json.Serialize(kv.Key)).Append(": ").Append(json.Serialize(kv.Value));
            sb.Append(", \"frames\": [");
            for (int i = 0; i < marks.Count; i++) sb.Append(i == 0 ? "\n  " : ",\n  ").Append(json.Serialize(marks[i].ToJson()));
            sb.Append(marks.Count > 0 ? "\n]}\n" : "]}\n");
            return sb.ToString();
        }

        /// <summary>
        /// Writes the file atomically: <c>labels_manual.json.tmp</c>, flushed to disk, then renamed over the old file in one step
        /// (MoveFileEx with MOVEFILE_REPLACE_EXISTING; File.Replace leaves a moment without the file, which a trainer reading along
        /// would take for no marks). Windows refuses the rename while another program has the file open (a trainer reading it, a
        /// virus scanner looking at the new file), so a refused rename is tried again for up to <see cref="ReplaceWaitMs"/>. Throws on
        /// failure; the old file stays whole.
        /// </summary>
        public void Save()
        {
            string path = FilePath, tmp = path + ".tmp";
            try
            {
                var bytes = new UTF8Encoding(false).GetBytes(ToJson());
                using (var f = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    f.Write(bytes, 0, bytes.Length);
                    f.Flush(true);
                }
                EyeFiles.Replace(tmp, path, ReplaceWaitMs);
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }

        /// <summary>How long a save waits for another program to let go of the file.</summary>
        public const int ReplaceWaitMs = 500;
    }

    /// <summary>File operations the recordings' writers share.</summary>
    static class EyeFiles
    {
        const int MoveFileReplaceExisting = 0x1, MoveFileWriteThrough = 0x8, ErrorAccessDenied = 5, ErrorSharingViolation = 32;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool MoveFileEx(string existing, string replacement, int flags);

        /// <summary>
        /// Renames <paramref name="tmp"/> over <paramref name="path"/> in one step. Windows refuses while another program has the
        /// file open (a trainer reading it, a virus scanner), so a refused rename is tried again for up to <paramref name="waitMs"/>.
        /// </summary>
        public static void Replace(string tmp, string path, int waitMs)
        {
            var waited = System.Diagnostics.Stopwatch.StartNew();
            while (!MoveFileEx(tmp, path, MoveFileReplaceExisting | MoveFileWriteThrough))
            {
                int error = Marshal.GetLastWin32Error();
                if ((error != ErrorAccessDenied && error != ErrorSharingViolation) || waited.ElapsedMilliseconds >= waitMs)
                    throw new IOException("Couldn't replace " + Path.GetFileName(path) + ": " + new System.ComponentModel.Win32Exception(error).Message);
                Thread.Sleep(5);
            }
        }
    }

    /// <summary>One labels.csv row: which eye, where its JPEG is in left.bin or right.bin, the prompt and the dot.</summary>
    public sealed class EyeSessionFrame
    {
        public long FrameId, Offset;
        public int Length, StepIndex;
        /// <summary>0 left, 1 right.</summary>
        public int Eye;
        public string Kind = "", Phase = "";
        public bool Settle;
        public double T, TargetYaw = double.NaN, TargetPitch = double.NaN;
        public string EyeName => Eye == 0 ? "left" : "right";
    }

    /// <summary>A recording folder's files as the recorder writes them (EyeSessionWriter), read only.</summary>
    public static class EyeSessionFiles
    {
        /// <summary>The recordings (folders with labels.csv) in <paramref name="sessionsDir"/>, newest first (their names are their start times).</summary>
        public static List<string> Sessions(string sessionsDir)
        {
            if (string.IsNullOrEmpty(sessionsDir) || !Directory.Exists(sessionsDir)) return new List<string>();
            return Directory.GetDirectories(sessionsDir).Where(d => File.Exists(Path.Combine(d, "labels.csv")))
                .OrderByDescending(d => Path.GetFileName(d), StringComparer.Ordinal).ToList();
        }

        static double D(string s) => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : double.NaN;

        /// <summary>labels.csv's rows, read by its header (older recordings have fewer columns); rows that don't parse are left out.</summary>
        public static List<EyeSessionFrame> ReadLabels(string folder)
        {
            var rows = new List<EyeSessionFrame>();
            using (var f = new FileStream(Path.Combine(folder, "labels.csv"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var r = new StreamReader(f, Encoding.UTF8))
            {
                var head = (r.ReadLine() ?? "").Split(',');
                int I(string n) => Array.IndexOf(head, n);
                int cId = I("frame_id"), cEye = I("eye"), cOff = I("byte_offset"), cLen = I("byte_len"), cT = I("t_session"), cStep = I("step_index"),
                    cKind = I("kind"), cPhase = I("phase"), cSettle = I("settle"), cTy = I("target_yaw_deg"), cTp = I("target_pitch_deg");
                if (cId < 0 || cEye < 0 || cOff < 0 || cLen < 0) return rows;
                string line;
                while ((line = r.ReadLine()) != null)
                {
                    var c = line.Split(',');
                    string At(int i) => i >= 0 && i < c.Length ? c[i] : "";
                    if (c.Length <= Math.Max(cOff, cLen) || !long.TryParse(At(cId), NumberStyles.Integer, CultureInfo.InvariantCulture, out long id)
                        || !long.TryParse(At(cOff), NumberStyles.Integer, CultureInfo.InvariantCulture, out long off) || !int.TryParse(At(cLen), NumberStyles.Integer, CultureInfo.InvariantCulture, out int len)) continue;
                    string eye = At(cEye);
                    if (eye != "left" && eye != "right") continue;
                    int.TryParse(At(cStep), NumberStyles.Integer, CultureInfo.InvariantCulture, out int step);
                    string settle = At(cSettle);
                    rows.Add(new EyeSessionFrame
                    {
                        FrameId = id, Eye = eye == "left" ? 0 : 1, Offset = off, Length = len, StepIndex = step, Kind = At(cKind), Phase = At(cPhase),
                        Settle = settle == "1" || settle == "True" || settle == "true", T = D(At(cT)), TargetYaw = D(At(cTy)), TargetPitch = D(At(cTp)),
                    });
                }
            }
            return rows;
        }
    }

    /// <summary>A recording's left.bin and right.bin opened for reading (shared, so a recorder or trainer may hold them too).</summary>
    public sealed class EyeSessionImages : IDisposable
    {
        readonly FileStream[] bins = new FileStream[2];
        readonly object gate = new object();

        public EyeSessionImages(string folder)
        {
            for (int e = 0; e < 2; e++)
            {
                string p = Path.Combine(folder, e == 0 ? "left.bin" : "right.bin");
                if (File.Exists(p)) bins[e] = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            }
        }

        /// <summary>The frame's JPEG bytes; null when its file is missing or shorter.</summary>
        public byte[] Jpeg(EyeSessionFrame f)
        {
            lock (gate)
            {
                var s = bins[f.Eye];
                if (s == null || f.Length <= 0 || f.Offset < 0 || f.Offset + f.Length > s.Length) return null;
                var b = new byte[f.Length];
                s.Position = f.Offset;
                int got = 0;
                while (got < b.Length) { int n = s.Read(b, got, b.Length - got); if (n <= 0) return null; got += n; }
                return b;
            }
        }

        /// <summary>The frame decoded to grey (as the engine decodes it), or null.</summary>
        public GrayFrame Gray(EyeSessionFrame f) => EyePreprocess.Decode(Jpeg(f));

        public void Dispose() { lock (gate) foreach (var b in bins) b?.Dispose(); }
    }

    /// <summary>Why a frame is in the list: one per fixation dot, a few per pursuit, wink and closed prompt.</summary>
    public enum EyeMarkKind { Fixation, Pursuit, Wink, Closed }

    /// <summary>A frame to mark, and how hard the current model finds it (<see cref="EyeMarkPicker.HardestFirst"/>).</summary>
    public sealed class EyeMarkItem
    {
        public EyeSessionFrame Frame;
        public EyeMarkKind Kind;
        /// <summary>0..1 (the higher of its percentile ranks in gaze log variance and gaze error); 2 when the model saw no eye; NaN before ranking.</summary>
        public double Hardness = double.NaN;
        /// <summary>The model's gaze against the dot, degrees (fixation and pursuit only), and its gaze log variance; NaN when not known.</summary>
        public double GazeErrDeg = double.NaN, LogVar = double.NaN;
    }

    /// <summary>Which frames of a recording to mark, and in which order.</summary>
    public static class EyeMarkPicker
    {
        /// <summary>Frames per eye from each wink and closed prompt (spread over the prompt after its settle time).</summary>
        public const int ExtraPerStep = 3;
        /// <summary>
        /// Seconds between the frames picked from a pursuit: the trainer interpolates the pupil only between visible marks at most
        /// 1 s apart (the model contract §8, PURSUIT_GAP_S) and recommends 0.5 s.
        /// </summary>
        public const double PursuitEveryS = 0.5;

        /// <summary>
        /// The kind of prompt a row belongs to, by its phase (recordings rebuilt from older formats call every prompt "fixation"): the
        /// trainer's fixation prompts (grid, grid_check, grid_edge, look_up_open, look_down_open), pursuit, winks, closed; null for the
        /// prompts not marked (squint, wide, half closed, blinks, ramps).
        /// </summary>
        public static EyeMarkKind? KindOf(EyeSessionFrame f)
        {
            string p = f.Phase ?? "";
            if (p.StartsWith("grid", StringComparison.Ordinal) || p == "look_up_open" || p == "look_down_open") return EyeMarkKind.Fixation;
            if (p == "pursuit" || f.Kind == "pursuit") return EyeMarkKind.Pursuit;
            if (p.StartsWith("wink", StringComparison.Ordinal)) return EyeMarkKind.Wink;
            if (p == "closed" || p == "closed_tight") return EyeMarkKind.Closed;
            return null;
        }

        /// <summary>
        /// The frames to mark, in recording order (by prompt, the left eye first): for each fixation prompt and eye the middle frame of
        /// the time recorded after the settle (the trainer spreads its mark over that prompt); for each pursuit and eye the frame
        /// nearest every <see cref="PursuitEveryS"/> after the settle (so the trainer can interpolate between them); for each wink and
        /// closed prompt and eye <see cref="ExtraPerStep"/> frames spread over that time. Settle frames are never picked; a prompt with
        /// none after its settle is left out.
        /// </summary>
        public static List<EyeMarkItem> Pick(IEnumerable<EyeSessionFrame> rows)
        {
            var groups = new Dictionary<(int, int), List<EyeSessionFrame>>();
            var steps = new List<int>();
            var kinds = new Dictionary<int, EyeMarkKind>();
            foreach (var f in rows)
            {
                if (!kinds.ContainsKey(f.StepIndex))
                {
                    var k = KindOf(f);
                    if (k == null) { kinds[f.StepIndex] = (EyeMarkKind)(-1); continue; }
                    kinds[f.StepIndex] = k.Value; steps.Add(f.StepIndex);
                }
                if ((int)kinds[f.StepIndex] < 0 || f.Settle) continue;
                if (!groups.TryGetValue((f.StepIndex, f.Eye), out var list)) groups[(f.StepIndex, f.Eye)] = list = new List<EyeSessionFrame>();
                list.Add(f);
            }
            var picked = new List<EyeMarkItem>();
            foreach (int step in steps)
                for (int eye = 0; eye < 2; eye++)
                {
                    if (!groups.TryGetValue((step, eye), out var list) || list.Count == 0) continue;
                    var sorted = list.OrderBy(f => f.T).ThenBy(f => f.FrameId).ToList();
                    var kind = kinds[step];
                    if (kind == EyeMarkKind.Fixation) { picked.Add(new EyeMarkItem { Frame = sorted[sorted.Count / 2], Kind = kind }); continue; }
                    if (kind == EyeMarkKind.Pursuit)
                    {
                        double t0 = sorted[0].T, end = sorted[sorted.Count - 1].T;
                        int at = 0;
                        EyeSessionFrame last = null;
                        for (int slot = 0; t0 + slot * PursuitEveryS <= end + 1e-9; slot++)
                        {
                            double t = t0 + slot * PursuitEveryS;
                            while (at + 1 < sorted.Count && Math.Abs(sorted[at + 1].T - t) <= Math.Abs(sorted[at].T - t)) at++;
                            if (sorted[at] != last) picked.Add(new EyeMarkItem { Frame = last = sorted[at], Kind = kind });
                        }
                        continue;
                    }
                    int k = Math.Min(ExtraPerStep, sorted.Count);
                    for (int j = 0; j < k; j++) picked.Add(new EyeMarkItem { Frame = sorted[(int)Math.Floor((j + 0.5) * sorted.Count / k)], Kind = kind });
                }
            return picked;
        }

        /// <summary>
        /// The items hardest first for the current model: each frame through <paramref name="model"/>; its hardness the higher of its
        /// percentile ranks in gaze log variance and in gaze error against the dot (fixation and pursuit); a frame where the model sees
        /// no eye first of all. Ties keep the recording order. Runs on the caller's thread (a background one); <paramref name="progress"/>
        /// is told the frames done.
        /// </summary>
        public static List<EyeMarkItem> HardestFirst(IReadOnlyList<EyeMarkItem> items, Func<EyeSessionFrame, GrayFrame> gray, IEyeModel model,
                                                     CancellationToken cancel = default, Action<int> progress = null)
        {
            var present = new bool[items.Count];
            for (int i = 0; i < items.Count; i++)
            {
                cancel.ThrowIfCancellationRequested();
                var it = items[i];
                var g = gray(it.Frame);
                var raw = g == null ? default : model.Predict(it.Frame.Eye == 0 ? g : null, it.Frame.Eye == 1 ? g : null)[it.Frame.Eye];
                present[i] = raw.Present;
                it.LogVar = raw.Present ? raw.LogVar : double.NaN;
                it.GazeErrDeg = raw.Present && (it.Kind == EyeMarkKind.Fixation || it.Kind == EyeMarkKind.Pursuit) && !double.IsNaN(it.Frame.TargetYaw) && !double.IsNaN(it.Frame.TargetPitch)
                    ? Math.Sqrt(Sq(raw.YawDeg - it.Frame.TargetYaw) + Sq(raw.PitchDeg - it.Frame.TargetPitch)) : double.NaN;
                progress?.Invoke(i + 1);
            }
            var pLv = Percentiles(items.Select(x => x.LogVar).ToArray());
            var pErr = Percentiles(items.Select(x => x.GazeErrDeg).ToArray());
            for (int i = 0; i < items.Count; i++)
                items[i].Hardness = !present[i] ? 2 : Math.Max(double.IsNaN(pLv[i]) ? 0 : pLv[i], double.IsNaN(pErr[i]) ? 0 : pErr[i]);
            return items.Select((x, i) => (x, i)).OrderByDescending(p => p.x.Hardness).ThenByDescending(p => double.IsNaN(p.x.GazeErrDeg) ? double.NegativeInfinity : p.x.GazeErrDeg)
                .ThenBy(p => p.i).Select(p => p.x).ToList();
        }

        static double Sq(double v) => v * v;

        /// <summary>Each finite value's rank among the finite ones, 0 (lowest) to 1 (highest), ties averaged; NaN stays NaN.</summary>
        static double[] Percentiles(double[] v)
        {
            var r = new double[v.Length];
            var idx = Enumerable.Range(0, v.Length).Where(i => !double.IsNaN(v[i])).OrderBy(i => v[i]).ToList();
            for (int i = 0; i < v.Length; i++) r[i] = double.NaN;
            for (int a = 0; a < idx.Count;)
            {
                int b = a;
                while (b + 1 < idx.Count && v[idx[b + 1]] == v[idx[a]]) b++;
                double p = idx.Count == 1 ? 1 : (a + b) / 2.0 / (idx.Count - 1);
                for (int k = a; k <= b; k++) r[idx[k]] = p;
                a = b + 1;
            }
            return r;
        }
    }

    /// <summary>A guess at the pupil to show while marking, in camera pixels.</summary>
    public struct EyeMarkHint
    {
        public bool Has;
        public double X, Y;
        /// <summary>The image finder: the pupil's radius in pixels (0 for the model).</summary>
        public double R;
        /// <summary>The image finder's confidence, or the model's pupil visibility, 0..1.</summary>
        public double Confidence;
    }

    public static class EyeMarkHints
    {
        /// <summary>
        /// The image finder's best candidate (<see cref="EyePupil.Find"/>, confident or not) on the model's input as the live view shows
        /// it (<paramref name="spec"/>: v3 the eye's crop; the right eye unmirrored), mapped back to camera pixels.
        /// </summary>
        public static EyeMarkHint Finder(GrayFrame g, bool right, EyeInputSpec spec)
        {
            if (g == null || spec == null) return default;
            var px = spec.PrepShown(g, right);
            if (!(EyePupil.Find(px, spec.Size, spec.Size) is EyePupilFix f)) return default;
            spec.InputToCamera(right, (f.X + 0.5) / spec.Size, (f.Y + 0.5) / spec.Size, g.Width, g.Height, out double x, out double y);
            spec.CropRect(right, g.Width, g.Height, out _, out _, out int cw, out _);
            return new EyeMarkHint { Has = true, X = x, Y = y, R = f.Diameter / 2 * cw / spec.Size, Confidence = f.Confidence };
        }

        /// <summary>The model's own pupil (a model with the pupil output, contract v3.1) in camera pixels, kept inside the frame; none without one.</summary>
        public static EyeMarkHint Model(GrayFrame g, bool right, IEyeModel model)
        {
            if (g == null || model == null || !model.Ready) return default;
            var raw = model.Predict(right ? null : g, right ? g : null)[right ? 1 : 0];
            if (!raw.Present || !raw.HasPupil) return default;
            model.Input.InputToCamera(right, raw.PupilU, raw.PupilV, g.Width, g.Height, out double x, out double y);
            return new EyeMarkHint { Has = true, X = Math.Max(0, Math.Min(g.Width, x)), Y = Math.Max(0, Math.Min(g.Height, y)), Confidence = raw.PupilVisible };
        }
    }

    /// <summary>What a click does in the marking window: the pupil centre, a point on the iris edge, a point of the eye outline.</summary>
    public enum EyeMarkTool { Pupil, Iris, Lids }

    /// <summary>
    /// Marking one recording: the frames to mark (<see cref="Items"/>), the one shown, and the marks, saved after every change and
    /// undoable one step at a time. Opens at the first frame not yet marked after the last marked one. A point is placed or moved as
    /// an edit (<see cref="BeginEdit"/>, <see cref="SetPoint"/> as often as the mouse moves, <see cref="EndEdit"/>), saved once at its end.
    /// </summary>
    public sealed class EyeMarkSession
    {
        public readonly string Folder;
        public readonly EyeManualLabels Labels;
        List<EyeMarkItem> items;
        readonly Stack<(EyeMarkItem Item, EyeManualMark Before)> undo = new Stack<(EyeMarkItem, EyeManualMark)>();
        EyeMarkItem editItem;
        EyeManualMark editBefore, editing;
        bool edited;
        /// <summary>The clock marks are stamped with (tests set it).</summary>
        public Func<DateTime> Clock = () => DateTime.UtcNow;
        /// <summary>The marks or the frame shown changed.</summary>
        public event Action Changed;
        /// <summary>The camera frame's size, for the iris fit's largest radius (half the smaller side); 0 for no limit.</summary>
        public int ImageW, ImageH;

        public EyeMarkSession(string folder, List<EyeMarkItem> items, EyeManualLabels labels = null)
        {
            Folder = folder; this.items = items; Labels = labels ?? EyeManualLabels.Load(folder);
            Index = ResumeIndex();
        }

        public IReadOnlyList<EyeMarkItem> Items => items;
        public int Index { get; private set; }
        public EyeMarkItem Current => Index >= 0 && Index < items.Count ? items[Index] : null;
        public EyeManualMark MarkOf(EyeMarkItem it) => it == null ? null : Labels.Get(it.Frame.FrameId, it.Frame.EyeName);
        public EyeManualMark CurrentMark => MarkOf(Current);
        bool IsDone(EyeMarkItem it) => MarkOf(it)?.Done == true;
        /// <summary>Frames with a pupil, closed or not visible (iris or outline alone don't count).</summary>
        public int Marked => items.Count(IsDone);
        public bool AllMarked => items.Count > 0 && Marked == items.Count;
        public string ProgressText => Marked.ToString(CultureInfo.CurrentCulture) + " of " + items.Count.ToString(CultureInfo.CurrentCulture) + " marked";
        /// <summary>Why the last save failed, or null.</summary>
        public string SaveError { get; private set; }
        public bool CanUndo => undo.Count > 0;

        /// <summary>The first unmarked frame after the last marked one (else the first unmarked; else the last).</summary>
        public int ResumeIndex()
        {
            int last = -1;
            for (int i = 0; i < items.Count; i++) if (IsDone(items[i])) last = i;
            for (int i = last + 1; i < items.Count; i++) if (!IsDone(items[i])) return i;
            for (int i = 0; i < items.Count; i++) if (!IsDone(items[i])) return i;
            return Math.Max(0, items.Count - 1);
        }

        /// <summary>A new order of the same frames (Hardest first, or back): <paramref name="resume"/> goes to the first unmarked one, else the frame shown stays.</summary>
        public void Reorder(List<EyeMarkItem> order, bool resume)
        {
            var shown = Current;
            items = order;
            Index = resume ? ResumeIndex() : Math.Max(0, items.IndexOf(shown));
            Changed?.Invoke();
        }

        public void Go(int i) { if (items.Count == 0) return; EndEdit(); Index = Math.Max(0, Math.Min(items.Count - 1, i)); Changed?.Invoke(); }
        public void Next() => Go(Index + 1);
        public void Previous() => Go(Index - 1);
        public void Skip() => Next();

        /// <summary>A tool's points in a mark: the pupil (one), the iris edge points, the outline's points; empty without.</summary>
        public static IReadOnlyList<double[]> PointsOf(EyeManualMark m, EyeMarkTool tool)
        {
            if (m == null) return new double[0][];
            switch (tool)
            {
                case EyeMarkTool.Pupil: return m.Pupil != null ? new[] { m.Pupil } : new double[0][];
                case EyeMarkTool.Iris: return m.IrisPoints;
                default: return m.Outline;
            }
        }

        /// <summary>The open outline on this frame has enough points to close (3).</summary>
        public bool CanCloseOutline => CurrentMark is EyeManualMark m && !m.OutlineClosed && m.Outline.Count >= 3;

        string Stamp() => Clock().ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

        EyeManualMark Fresh(string state)
        {
            var f = Current.Frame;
            return new EyeManualMark { FrameId = f.FrameId, Eye = f.EyeName, StepIndex = f.StepIndex, State = state, Time = Stamp() };
        }

        /// <summary>This frame's mark to change: a copy of it, or a new visible one.</summary>
        EyeManualMark Working() { var m = CurrentMark?.Clone() ?? Fresh(EyeManualMark.Visible); m.Time = Stamp(); return m; }

        /// <summary>The iris fitted again to its points (none: no fit), and iris_r from it.</summary>
        void Refit(EyeManualMark m)
        {
            m.Iris = EyeShapes.FitIris(m.IrisPoints, ImageW, ImageH);
            m.IrisR = m.Iris?.MeanR;
        }

        void Put(EyeMarkItem it, EyeManualMark m)
        {
            if (m == null || m.IsEmpty) Labels.Remove(it.Frame.FrameId, it.Frame.EyeName); else Labels.Set(m);
        }

        void Apply(EyeManualMark m)
        {
            EndEdit();
            var it = Current;
            undo.Push((it, MarkOf(it)?.Clone()));
            Put(it, m);
            Save();
        }

        void Save()
        {
            try { Labels.Save(); SaveError = null; }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { SaveError = "Couldn't save your marks (" + e.Message + ")."; }
            Changed?.Invoke();
        }

        // ------------------------------------------------------------ points: placing and dragging

        /// <summary>Starts changing this frame's points (a press); nothing is saved until <see cref="EndEdit"/>.</summary>
        public void BeginEdit()
        {
            EndEdit();
            if (Current == null) return;
            editItem = Current; editBefore = CurrentMark?.Clone(); editing = Working(); edited = false;
        }

        /// <summary>
        /// Puts point <paramref name="index"/> of the tool's shape at (x, y), camera pixels; -1 adds one (the pupil has only index 0).
        /// A pupil makes the frame visible. The iris is fitted again. Shown at once, saved at <see cref="EndEdit"/>. Returns the index.
        /// </summary>
        public int SetPoint(EyeMarkTool tool, int index, double x, double y)
        {
            if (editing == null) BeginEdit();
            if (editing == null) return -1;
            var p = new[] { x, y };
            switch (tool)
            {
                case EyeMarkTool.Pupil:
                    editing.Pupil = p; editing.State = EyeManualMark.Visible; index = 0;
                    break;
                case EyeMarkTool.Iris:
                    if (index < 0 || index >= editing.IrisPoints.Count) { editing.IrisPoints.Add(p); index = editing.IrisPoints.Count - 1; } else editing.IrisPoints[index] = p;
                    Refit(editing);
                    break;
                default:
                    if (index < 0 || index >= editing.Outline.Count) { editing.Outline.Add(p); index = editing.Outline.Count - 1; } else editing.Outline[index] = p;
                    break;
            }
            edited = true;
            Put(editItem, editing);
            Changed?.Invoke();
            return index;
        }

        /// <summary>Ends an edit: saved as one undo step when it changed anything.</summary>
        public void EndEdit()
        {
            if (editing == null) return;
            var it = editItem; var before = editBefore;
            bool changed = edited;
            editing = null; editItem = null; editBefore = null;
            if (!changed) return;
            undo.Push((it, before));
            Save();
        }

        /// <summary>The pupil centre at (x, y), camera pixels; the frame's iris and outline stay.</summary>
        public void MarkPupil(double x, double y) { BeginEdit(); SetPoint(EyeMarkTool.Pupil, 0, x, y); EndEdit(); }

        /// <summary>Closes the open outline (3 points or more); false when there is none to close.</summary>
        public bool CloseOutline()
        {
            if (!CanCloseOutline) return false;
            var m = Working();
            m.OutlineClosed = true;
            Apply(m);
            return true;
        }

        /// <summary>
        /// Backspace: the tool's last point on this frame (the pupil; the iris edge's last point, fitted again; the outline's last point,
        /// leaving it open); without one, the last change (<see cref="Undo"/>).
        /// </summary>
        public bool RemoveLastPoint(EyeMarkTool tool)
        {
            var cur = CurrentMark;
            if (PointsOf(cur, tool).Count == 0) return Undo();
            var m = Working();
            switch (tool)
            {
                case EyeMarkTool.Pupil: m.Pupil = null; break;
                case EyeMarkTool.Iris: m.IrisPoints.RemoveAt(m.IrisPoints.Count - 1); Refit(m); break;
                default: m.Outline.RemoveAt(m.Outline.Count - 1); m.OutlineClosed = false; break;
            }
            Apply(m);
            return true;
        }

        /// <summary>Delete: clears the tool's shape on this frame (the pupil; the iris points and fit; the outline and the old lid points).</summary>
        public bool ClearShape(EyeMarkTool tool)
        {
            var cur = CurrentMark;
            if (cur == null) return false;
            bool any = tool == EyeMarkTool.Lids ? cur.Outline.Count > 0 || cur.LidTop != null || cur.LidBottom != null
                     : tool == EyeMarkTool.Iris ? cur.IrisPoints.Count > 0 || cur.IrisR != null : cur.Pupil != null;
            if (!any) return false;
            var m = Working();
            switch (tool)
            {
                case EyeMarkTool.Pupil: m.Pupil = null; break;
                case EyeMarkTool.Iris: m.IrisPoints.Clear(); m.Iris = null; m.IrisR = null; break;
                default: m.Outline.Clear(); m.OutlineClosed = false; m.LidTop = m.LidBottom = null; break;
            }
            Apply(m);
            return true;
        }

        /// <summary>
        /// K: the iris points and the eye outline of the nearest earlier frame in the list of the same eye that has either, onto this
        /// frame (its pupil stays), so only dragging is left. The frame copied from, or null when there is none.
        /// </summary>
        public EyeMarkItem CopyFromPrevious()
        {
            var it = Current;
            if (it == null) return null;
            for (int i = Index - 1; i >= 0; i--)
            {
                var from = items[i];
                var src = MarkOf(from);
                if (from.Frame.Eye != it.Frame.Eye || src == null || src.IrisPoints.Count == 0 && src.Outline.Count == 0) continue;
                var m = Working();
                m.IrisPoints = src.IrisPoints.Select(p => (double[])p.Clone()).ToList();
                Refit(m);
                m.Outline = src.Outline.Select(p => (double[])p.Clone()).ToList();
                m.OutlineClosed = src.OutlineClosed;
                Apply(m);
                return from;
            }
            return null;
        }

        /// <summary>Closed or not visible, then the next frame: the pupil goes, the outline stays; closed also clears the iris.</summary>
        public void MarkState(string state)
        {
            if (Current == null) return;
            var m = Working();
            m.State = state; m.Pupil = null;
            if (state == EyeManualMark.Closed) { m.IrisPoints.Clear(); m.Iris = null; m.IrisR = null; }
            Apply(m);
            Next();
        }

        /// <summary>A hint taken as the pupil centre.</summary>
        public void Accept(EyeMarkHint h)
        {
            if (!h.Has) return;
            MarkPupil(h.X, h.Y);
        }

        /// <summary>Takes back the last change and shows its frame.</summary>
        public bool Undo()
        {
            EndEdit();
            if (undo.Count == 0) return false;
            var (it, before) = undo.Pop();
            Put(it, before);
            int i = items.IndexOf(it);
            if (i >= 0) Index = i;
            Save();
            return true;
        }

        /// <summary>What the tool shows and what the next click does, in a line ("Iris: 4 points, click more around the edge").</summary>
        public static string ToolStatus(EyeManualMark m, EyeMarkTool tool)
        {
            var c = CultureInfo.CurrentCulture;
            string F1(double v) => v.ToString("0.0", c);
            switch (tool)
            {
                case EyeMarkTool.Pupil:
                    if (m?.Pupil == null) return m != null && m.State == EyeManualMark.Closed ? "Pupil: marked closed. Click the pupil's centre if it shows."
                                                 : m != null && m.State == EyeManualMark.NotVisible ? "Pupil: marked not visible. Click its centre if it shows."
                                                 : "Pupil: click its centre.";
                    return "Pupil: at " + F1(m.Pupil[0]) + ", " + F1(m.Pupil[1]) + ". Click elsewhere or drag it to move it.";
                case EyeMarkTool.Iris:
                {
                    int n = m?.IrisPoints.Count ?? 0;
                    if (n == 0) return "Iris: click points on its visible edge, all around where you can see it.";
                    string pts = n + (n == 1 ? " point" : " points");
                    if (n < EyeShapes.CirclePoints) return "Iris: " + pts + ", click at least " + EyeShapes.CirclePoints + " around the edge.";
                    var f = m.Iris;
                    if (f == null) return "Iris: " + pts + ", points don't fit a circle yet. Move them or add more around the edge.";
                    string shape = f.Ellipse ? "ellipse " + F1(2 * f.Rx) + " × " + F1(2 * f.Ry) + " px" : "circle, radius " + F1(f.Rx) + " px";
                    return "Iris: " + pts + ", click more around the edge (" + shape + "). Drag a point to move it.";
                }
                default:
                {
                    int n = m?.Outline.Count ?? 0;
                    if (n == 0) return "Lids: click around the eye opening, along the upper lid and back along the lower lid.";
                    string pts = n + (n == 1 ? " point" : " points");
                    if (m.OutlineClosed) return "Lids: outline closed, " + pts + ". Drag points to adjust, Delete to start again.";
                    return "Lids: " + pts + ", click the next one" + (n >= 3 ? "; Enter or a click on the first point closes the outline." : ".");
                }
            }
        }
    }
}
