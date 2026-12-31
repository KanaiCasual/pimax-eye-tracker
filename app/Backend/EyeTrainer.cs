// Eye tracking: recording, quick calibration and training for the Dream Air's own model (design §3.3, §7, §8). Recording and
// the quick calibration show their dots in the headset (HeadsetOverlays.EyeRecord); training runs the app's own trainer
// (tools\dae_eye, the dae-eye model contract) with the downloaded tools (EyeToolchain), on this headset type's
// recordings, into its folder, where the engine's hot reload (with its worse-model guard) picks the new model up.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using DreamAirEye.Eye;

namespace DreamAirEye.Backend
{
    /// <summary>The headset display that shows a recording or quick calibration (HeadsetOverlays).</summary>
    public interface IEyePromptDisplay
    {
        /// <summary>Why a script cannot be shown now; null when it can.</summary>
        string CannotShow { get; }
        /// <summary>Shows <paramref name="script"/> until it is done; then calls its End (on another thread).</summary>
        void Show(IEyeScript script);
        /// <summary>Ends the running script early.</summary>
        void StopScript(string reason);
        /// <summary>The app's measured IPD, mm; null when not reported.</summary>
        double? MeasuredIpdMm { get; }
    }

    /// <summary>The two cameras (and, for a quick calibration, an engine) for the length of one script; borrowed from the running
    /// engine or opened just for it.</summary>
    public sealed class EyeFeed : IDisposable
    {
        public readonly IEyeFrameSource Left, Right;
        public readonly EyeEngine Engine;
        readonly IDisposable[] owned;
        readonly Action released;
        int disposed;

        public EyeFeed(IEyeFrameSource left, IEyeFrameSource right, EyeEngine engine, IDisposable[] owned, Action released)
        {
            Left = left; Right = right; Engine = engine; this.owned = owned ?? new IDisposable[0]; this.released = released;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 1) return;
            foreach (var d in owned) d?.Dispose();
            released?.Invoke();
        }
    }

    /// <summary>Progress of the trainer (dae_eye.train) from its output lines and train_status.json.</summary>
    public sealed class TrainProgress
    {
        public string State = "";
        public int Epoch, TotalEpochs;
        public double GazeErrDeg = double.NaN, GazeErrP90Deg = double.NaN, BlinkAccuracy = double.NaN;
        public string Device = "", Message = "";
        public int ModelsSaved;
        public bool Finished, NotEnoughData;
        /// <summary>The trainer kept the current model because it scored better on the held-out recording ("Kept the current model: …"); "" otherwise.</summary>
        public string Kept = "";

        static readonly Regex Round = new Regex(@"^Round (\d+)/(\d+) \(([\d.]+)s\): (.*)$");
        static readonly Regex Metrics = new Regex(@"gaze error (n/a|[\d.]+)° \(90% under (n/a|[\d.]+)°\), blink (n/a|[\d.]+)% right");

        static double Num(string s) => s == "n/a" ? double.NaN : double.Parse(s, CultureInfo.InvariantCulture);

        /// <summary>Takes one line of the trainer's output; true when it changed something shown.</summary>
        public bool Parse(string line)
        {
            if (line == null) return false;
            line = line.Trim();
            var m = Round.Match(line);
            if (m.Success)
            {
                Epoch = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                TotalEpochs = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
                var g = Metrics.Match(m.Groups[4].Value);
                if (g.Success)
                {
                    GazeErrDeg = Num(g.Groups[1].Value); GazeErrP90Deg = Num(g.Groups[2].Value);
                    double b = Num(g.Groups[3].Value); BlinkAccuracy = double.IsNaN(b) ? b : b / 100;
                }
                State = "training"; Message = "";
                return true;
            }
            if (line.StartsWith("Training on the CPU", StringComparison.Ordinal)) { Device = "the processor"; State = "loading"; return true; }
            if (line.StartsWith("Training on ", StringComparison.Ordinal)) { Device = line.Substring(12).Trim(); State = "loading"; return true; }
            if (line.StartsWith("Loaded ", StringComparison.Ordinal))
            {
                var n = Regex.Match(line, @"^Loaded (\d+) new images");
                if (n.Success) { Message = "Loaded " + n.Groups[1].Value + " images."; return true; }
            }
            if (line.StartsWith("Saved model.onnx", StringComparison.Ordinal)) { ModelsSaved++; return true; }
            if (line.StartsWith("Not enough recorded data", StringComparison.Ordinal)) { NotEnoughData = true; Message = "Not enough recorded data to train. Record a session first."; return true; }
            if (line.StartsWith("Continuing from the last trained model", StringComparison.Ordinal)) { Message = "Continuing from the last trained model."; return true; }
            if (line.StartsWith("Kept the current model", StringComparison.Ordinal)) { Kept = line; return true; }
            if (line == "Training finished.") { Finished = true; State = "done"; return true; }
            if (line == "Stop requested.") { State = "stopping"; return true; }
            return false;
        }

        /// <summary>train_status.json (write_status): state, epoch, total_epochs, metrics, message.</summary>
        public void ReadStatus(string path)
        {
            try
            {
                if (!File.Exists(path)) return;
                if (!(new JavaScriptSerializer().DeserializeObject(File.ReadAllText(path, Encoding.UTF8)) is Dictionary<string, object> d)) return;
                if (d.TryGetValue("state", out var s) && s is string st) State = st;
                if (d.TryGetValue("epoch", out var e) && e != null) Epoch = (int)EyeConfig.Number(e);
                if (d.TryGetValue("total_epochs", out var t) && t != null) TotalEpochs = (int)EyeConfig.Number(t);
                if (d.TryGetValue("metrics", out var mo) && mo is Dictionary<string, object> m) ReadMetrics(m);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is InvalidOperationException || ex is FormatException) { }
        }

        void ReadMetrics(Dictionary<string, object> m)
        {
            double Get(string k) => m.TryGetValue(k, out var v) && v != null ? EyeConfig.Number(v) : double.NaN;
            GazeErrDeg = Get("gaze_err_deg"); GazeErrP90Deg = Get("gaze_err_deg_p90"); BlinkAccuracy = Get("blink_accuracy");
        }

        /// <summary>
        /// The scores of the model in a folder (model_meta.json "metrics"), and its weak phases for a top-up; <see cref="OldTrainer"/>
        /// when the meta has no "format" (a v2 model from Dream Air Eye Tracking's trainer).
        /// </summary>
        public static TrainProgress FromModelMeta(string typeDir, out List<string> weakPhases)
        {
            weakPhases = new List<string>();
            string path = Path.Combine(typeDir, "model_meta.json");
            try
            {
                if (!File.Exists(path)) return null;
                if (!(new JavaScriptSerializer().DeserializeObject(File.ReadAllText(path, Encoding.UTF8)) is Dictionary<string, object> d)) return null;
                var p = new TrainProgress { OldTrainer = !d.ContainsKey("format") };
                if (d.TryGetValue("metrics", out var mo) && mo is Dictionary<string, object> m) p.ReadMetrics(m);
                if (d.TryGetValue("weak_phases", out var w) && w is object[] arr) weakPhases = arr.OfType<string>().ToList();
                return p;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is InvalidOperationException || ex is FormatException) { return null; }
        }

        /// <summary>From <see cref="FromModelMeta"/>: the model was made by the old (v2) trainer.</summary>
        public bool OldTrainer;

        /// <summary>"Gaze error 9.3° (90% under 25.8°) · blinks 98.6% right"; empty without scores.</summary>
        public string ScoreText
        {
            get
            {
                var parts = new List<string>();
                if (!double.IsNaN(GazeErrDeg)) parts.Add("Gaze error " + GazeErrDeg.ToString("0.0", CultureInfo.CurrentCulture) + "°" + (double.IsNaN(GazeErrP90Deg) ? "" : " (90% under " + GazeErrP90Deg.ToString("0.0", CultureInfo.CurrentCulture) + "°)"));
                if (!double.IsNaN(BlinkAccuracy)) parts.Add("blinks " + (BlinkAccuracy * 100).ToString("0.0", CultureInfo.CurrentCulture) + "% right");
                return string.Join(" · ", parts);
            }
        }
    }

    /// <summary>
    /// The app's trainer as a child process: <c>python -m dae_eye.train --data &lt;sessions&gt; --out &lt;type folder&gt;</c>, from
    /// tools. Exit codes (the model contract): 0 a new model saved, 1 not enough data, 2 bad arguments or missing tools,
    /// 3 stopped before a model was saved, 4 the current model scored better and stays. Stopped by the stop_training file it
    /// watches between rounds, killed if it does not stop. Before it starts, every recording without current eye-finder labels
    /// gets them (<see cref="EyeAutoLabels"/>, labels_auto.json, the "Labelling eyes" phase): the trainer's iris and lid heads
    /// learn from them. A recording that fails to label is skipped (logged); a stop during labelling ends with exit 3.
    /// </summary>
    public sealed class EyeTrainer : IDisposable
    {
        public const string StopFile = "stop_training", StatusFile = "train_status.json";
        public const int ExitSaved = 0, ExitNoData = 1, ExitBadSetup = 2, ExitStopped = 3, ExitKept = 4;
        public readonly string Python, ToolsDir, TypeDir;
        readonly double ipdMm;
        readonly int epochs;
        Process process;
        CancellationTokenSource labelling;
        bool stopped;
        readonly object gate = new object();
        public readonly TrainProgress Progress = new TrainProgress();
        public readonly List<string> Output = new List<string>();

        /// <summary>Every output line (on a reader thread).</summary>
        public event Action<string> Line;
        /// <summary>The process ended (on a reader thread).</summary>
        public event Action<int> Exited;

        /// <param name="fresh">Replace the current model even if it scores better (the trainer's --fresh): after recordings it
        /// learned from were deleted.</param>
        public EyeTrainer(string python, string toolsDir, string typeDir, double ipdMm, int epochs = 0, bool fresh = false)
        {
            Python = python; ToolsDir = toolsDir; TypeDir = typeDir; this.ipdMm = ipdMm; this.epochs = epochs; this.fresh = fresh;
        }

        readonly bool fresh;

        /// <summary>In the type's folder after recordings were deleted: the next training replaces the model (see <see cref="EyeTraining.DeleteRecordings"/>).</summary>
        public const string FreshFile = "train_fresh.flag";

        /// <param name="crop">The eye crop (config.json model.crop, <see cref="EyeCrop.TrainerArgument"/>); null: the trainer's default (auto).</param>
        public static string Arguments(string sessionsDir, string outDir, double ipdMm, int epochs = 0, bool fresh = false, EyeCrop crop = null) =>
            "-u -m dae_eye.train --data \"" + sessionsDir + "\" --out \"" + outDir + "\" --ipd " + ipdMm.ToString("0.##", CultureInfo.InvariantCulture)
            + (epochs > 0 ? " --epochs " + epochs.ToString(CultureInfo.InvariantCulture) : "") + (fresh ? " --fresh" : "")
            + (crop != null ? " " + crop.TrainerArgument() : "");

        public bool Running { get { var p = process; try { return p != null && !p.HasExited; } catch (InvalidOperationException) { return false; } } }

        /// <summary>
        /// Labels the recordings that need it (on a worker thread, <see cref="Line"/> and <see cref="Progress"/> report it), then
        /// starts the trainer. Without recordings to label the trainer starts at once, on this thread (a start failure throws, as
        /// before); after labelling a start failure ends with <see cref="ExitBadSetup"/> and the reason in <see cref="Output"/>.
        /// </summary>
        public void Start()
        {
            // the crop as config.json says now (the Camera crop window saves it there)
            var crop = EyeConfig.Load(EyeModels.ConfigPath(TypeDir)).Crop;
            var psi = new ProcessStartInfo(Python, Arguments(EyeModels.SessionsDir(TypeDir), TypeDir, ipdMm, epochs, fresh, crop))
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = ToolsDir,
                RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            };
            EyeToolchain.PythonEnvironment(psi);
            try { File.Delete(Path.Combine(TypeDir, StopFile)); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            var todo = ToLabel(EyeModels.SessionsDir(TypeDir));
            if (todo.Count == 0) { Launch(psi); return; }
            var cts = labelling = new CancellationTokenSource();
            Task.Run(() =>
            {
                LabelEyes(todo, cts.Token);
                try
                {
                    if (Launch(psi)) return;
                    Say("Stop requested.");
                    Exited?.Invoke(ExitStopped);
                }
                catch (Exception e) when (e is System.ComponentModel.Win32Exception || e is InvalidOperationException)
                {
                    Say("Training could not start: " + e.Message);
                    Exited?.Invoke(ExitBadSetup);
                }
            });
        }

        /// <summary>The recordings (finished: meta.json written) without current eye-finder labels.</summary>
        static List<string> ToLabel(string sessionsDir)
        {
            var list = new List<string>();
            try
            {
                if (!Directory.Exists(sessionsDir)) return list;
                foreach (var dir in Directory.GetDirectories(sessionsDir).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
                    if (File.Exists(Path.Combine(dir, "labels.csv")) && File.Exists(Path.Combine(dir, "meta.json")) && !EyeAutoLabels.Current(dir)) list.Add(dir);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
            return list;
        }

        /// <summary>The "Labelling eyes" phase: <see cref="EyeAutoLabels.Write"/> for each recording, until stopped. A recording that
        /// fails is reported and skipped; training goes on without its labels.</summary>
        void LabelEyes(List<string> dirs, CancellationToken ct)
        {
            int shown = -1;
            void Report(double fraction)
            {
                int pct = (int)Math.Round(100 * Math.Max(0, Math.Min(1, fraction)));
                if (pct == shown) return;
                shown = pct;
                string text = "Labelling eyes… " + pct + "%";
                lock (Progress) { Progress.State = "labelling"; Progress.Message = text; }
                Line?.Invoke(text);
            }
            Say("Labelling eyes in " + dirs.Count + (dirs.Count == 1 ? " recording" : " recordings") + " for training…");
            for (int i = 0; i < dirs.Count && !ct.IsCancellationRequested; i++)
            {
                int k = i;
                Report(k / (double)dirs.Count);
                try { EyeAutoLabels.Write(dirs[k], ct, f => Report((k + Math.Max(0, Math.Min(1, f))) / dirs.Count)); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception e) { Say("Could not label the eyes in " + Path.GetFileName(dirs[k]) + ": " + e.Message + " Training goes on without them."); }
            }
            lock (Progress) if (Progress.State == "labelling") { Progress.State = "loading"; Progress.Message = ""; }
        }

        /// <summary>One line into <see cref="Output"/>, <see cref="Progress"/> and <see cref="Line"/>, as the trainer's own lines.</summary>
        void Say(string line)
        {
            lock (Output) { Output.Add(line); if (Output.Count > 2000) Output.RemoveAt(0); }
            lock (Progress) Progress.Parse(line);
            Line?.Invoke(line);
        }

        /// <summary>Starts the trainer process; false (not started) when a stop came first.</summary>
        bool Launch(ProcessStartInfo psi)
        {
            var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
            DataReceivedEventHandler h = (s, e) =>
            {
                if (e.Data == null) return;
                lock (Output) { Output.Add(e.Data); if (Output.Count > 2000) Output.RemoveAt(0); }
                lock (Progress) Progress.Parse(e.Data);
                Line?.Invoke(e.Data);
            };
            p.OutputDataReceived += h; p.ErrorDataReceived += h;
            p.Exited += (s, e) => { int code; try { p.WaitForExit(); code = p.ExitCode; } catch (InvalidOperationException) { code = -1; } Exited?.Invoke(code); };
            lock (gate)
            {
                if (stopped) return false;
                p.Start();
                process = p;
            }
            try { p.PriorityClass = ProcessPriorityClass.BelowNormal; } catch (Exception) { } // games stay smooth while it trains
            p.BeginOutputReadLine(); p.BeginErrorReadLine();
            return true;
        }

        /// <summary>Asks the trainer to stop after its current round (the stop_training file); kills it after <paramref name="killAfter"/>.
        /// While it is still labelling, the labelling stops and the trainer never starts.</summary>
        public void Stop(TimeSpan killAfter)
        {
            Process p;
            lock (gate) { stopped = true; p = process; }
            try { labelling?.Cancel(); } catch (ObjectDisposedException) { }
            if (p == null) return;
            try { File.WriteAllText(Path.Combine(TypeDir, StopFile), ""); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            Task.Delay(killAfter).ContinueWith(_ => { try { if (!p.HasExited) p.Kill(); } catch (Exception) { } });
        }

        public void Dispose()
        {
            Process p;
            lock (gate) { stopped = true; p = process; }
            try { labelling?.Cancel(); } catch (ObjectDisposedException) { }
            if (p == null) return;
            try { File.WriteAllText(Path.Combine(TypeDir, StopFile), ""); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            try { if (!p.WaitForExit(3000)) p.Kill(); } catch (Exception) { }
        }
    }

    /// <summary>One row of the calibration sections list (EyeCalibrationSections): what it is and when it was last done.</summary>
    public sealed class EyeSectionRow : Observable
    {
        public string Id { get; }
        public string Name => EyeSections.Name(Id);
        public string What => EyeSections.What(Id);
        string last = "Not yet";
        /// <summary>"Last done 12 Dec 2026" or "Not yet".</summary>
        public string Last { get => last; set => Set(ref last, value); }
        public EyeSectionRow(string id) { Id = id; }
    }

    /// <summary>One row of the categories list: what the category is, when it was last recorded, whether that recording is left out of training, and its last check.</summary>
    public sealed class EyeCategoryRow : Observable
    {
        public string Id { get; }
        public string Name => EyeCategories.Name(Id);
        /// <summary>What it asks for, how long it takes, and what recording it also sets.</summary>
        public string Description { get; }
        string last = "Not recorded yet", ignoreText = "Leave out", check = "";
        bool hasLatest, ignored;
        bool? checkPass;
        /// <summary>The newest complete recording with this category's prompts (a folder); null when there is none.</summary>
        public string Latest { get; set; }
        /// <summary>"Last recorded 12 Dec 2026 14:03", "… · left out of training", or "Not recorded yet".</summary>
        public string Last { get => last; set => Set(ref last, value); }
        /// <summary>There is a recording to leave out or use again.</summary>
        public bool HasLatest { get => hasLatest; set => Set(ref hasLatest, value); }
        /// <summary>That recording's category is left out of training.</summary>
        public bool Ignored { get => ignored; set => Set(ref ignored, value); }
        /// <summary>The button: "Leave out" (of training) or "Use again".</summary>
        public string IgnoreText { get => ignoreText; set => Set(ref ignoreText, value); }
        /// <summary>The last check: "Pass, 12 Dec 14:10 · better than last time", "Fail, …", or "".</summary>
        public string Check { get => check; set => Set(ref check, value); }
        /// <summary>True pass, false fail, null not checked (or no verdict).</summary>
        public bool? CheckPass { get => checkPass; set => Set(ref checkPass, value); }
        /// <summary>The category has a check (the ones that only test where the eyes look do not).</summary>
        public bool CanCheck { get; }
        public EyeCategoryRow(string id)
        {
            Id = id;
            CanCheck = EyeChecks.Checkable(id);
            string time = EyeCategories.DurationText(id, new EyeRecorderSettings());
            string measures = EyeSections.Measures(id);
            Description = EyeCategories.What(id) + (time.Length > 0 ? " " + char.ToUpperInvariant(time[0]) + time.Substring(1) + "." : "") + (measures.Length > 0 ? " " + measures : "");
        }
    }

    /// <summary>One row of the check report: a category's newest check result.</summary>
    public sealed class EyeCheckRow : Observable
    {
        public string Id { get; }
        public string Name => EyeCategories.Name(Id);
        string verdict = "Not checked yet", details = "", hint = "", when = "";
        bool? pass;
        public string Verdict { get => verdict; set => Set(ref verdict, value); }
        /// <summary>The measured lines, one per line.</summary>
        public string Details { get => details; set => Set(ref details, value); }
        /// <summary>What to do about a fail.</summary>
        public string Hint { get => hint; set => Set(ref hint, value); }
        public string When { get => when; set => Set(ref when, value); }
        public bool? Pass { get => pass; set => Set(ref pass, value); }
        public EyeCheckRow(string id) { Id = id; }
    }

    /// <summary>
    /// The Eye page's recording and training section over <see cref="EyeHost"/>: Record session, Top-up, Quick calibrate, the
    /// calibration sections, Recentre and Set wide neutral, Get training tools, Train / Stop, progress and the model's scores, and
    /// Delete model and recordings. Only for the Dream Air's own model (the CNN engine).
    /// </summary>
    public sealed class EyeTraining : Observable, IDisposable
    {
        readonly EyeHost host;
        readonly SynchronizationContext ui;
        public readonly EyeToolchain Toolchain;
        IEyeScript session;
        EyeFeed feed;
        bool disposed;
        IEyeCues cues;
        EyeTrainer trainer;
        CancellationTokenSource toolsCancel;
        string toolsLine = "", message = "";
        TrainProgress modelScores;
        List<string> weakPhases = new List<string>();
        readonly Random rng = new Random();
        string calPath;
        DateTime calStamp;
        string categoriesStamp;
        List<EyeCheckResult> checkHistory = new List<EyeCheckResult>();

        public EyeTraining(EyeHost host, EyeToolchain toolchain)
        {
            this.host = host; Toolchain = toolchain;
            ui = host.UiContext ?? SynchronizationContext.Current;
            Sections = new[] { EyeSections.Gaze, EyeSections.Recentre, EyeSections.Neutral }.Select(id => new EyeSectionRow(id)).ToList();
            Categories = EyeCategories.Ids.Select(id => new EyeCategoryRow(id)).ToList();
            Checks = EyeChecks.Ids.Select(id => new EyeCheckRow(id)).ToList();
            RefreshModel();
        }

        /// <summary>Set by the headset overlays when they start.</summary>
        public IEyePromptDisplay Display { get; set; }

        /// <summary>Voice and beeps for a script (the argument: voice on); tests give silent ones.</summary>
        public Func<bool, IEyeCues> MakeCues { get; set; } = voice => new SystemCues(voice);

        void Post(Action a) { if (ui != null) ui.Post(_ => a(), null); else a(); }

        /// <summary>
        /// A script's end, on the UI thread: whatever measuring, saving or applying its result does, the session ends and the user
        /// is told. A throw here once left a finished Winks section showing as running, with every Start disabled.
        /// </summary>
        void FinishSession(string name, Func<string> work) => Post(() =>
        {
            if (disposed) return; // the app is closing: the cameras were let go of, and there is no page left to tell
            string text;
            try { text = work(); }
            catch (Exception e) { text = name + " finished, but its result could not be applied: " + e.Message; }
            EndSession();
            Done(text);
        });

        public bool Available => host.Kind == EyeEngineKind.Cnn && host.TypeDir != null;
        string Sessions => EyeModels.SessionsDir(host.TypeDir);
        double IpdMm => Display?.MeasuredIpdMm ?? host.Config.IpdMm;

        // ------------------------------------------------------------ what the panel shows

        public bool SessionRunning => session != null;
        /// <summary>A recording or quick calibration is at a pause, waiting for the user to continue.</summary>
        public bool SessionWaiting => session?.Waiting == true;
        /// <summary>A recording, calibration section or check runs and is not paused.</summary>
        public bool SessionCanPause => session is EyeScriptRun run && !run.Paused;
        public bool CanRecord => Available && session == null;
        public bool CanRefresh => CanRecord && EyeRecordings.HasFull(Sessions);
        public bool CanQuickCalibrate => Available && session == null && EyeModels.HasModel(host.TypeDir);
        /// <summary>A calibration section, Recentre or Set wide neutral can start (as the quick calibration: a model, nothing running).</summary>
        public bool CanStartSection => CanQuickCalibrate;
        public string SessionText => session != null ? session.Progress : message;

        /// <summary>The quick calibration, Recentre and Set wide neutral, with when each was last done.</summary>
        public IReadOnlyList<EyeSectionRow> Sections { get; }

        /// <summary>The recording categories, each recordable on its own as a quick training, with when it was last recorded, whether that is left out of training, and its last check.</summary>
        public IReadOnlyList<EyeCategoryRow> Categories { get; }

        /// <summary>The check report: each category's newest check result.</summary>
        public IReadOnlyList<EyeCheckRow> Checks { get; }

        /// <summary>The id that checks every category in one script (<see cref="StartCheck"/>).</summary>
        public const string CheckAll = "all";

        /// <summary>The engine's keep gaze aligned (<see cref="EyeHost.AutoAlign"/>), for the switch beside Recentre.</summary>
        public bool AutoAlign { get => host.AutoAlign; set { host.AutoAlign = value; Raise(); } }

        /// <summary>The engine's follow headset slips (<see cref="EyeHost.SlipFollow"/>), for the switch under Keep gaze aligned.</summary>
        public bool SlipFollow { get => host.SlipFollow; set { host.SlipFollow = value; Raise(); Raise(nameof(SlipText)); } }

        /// <summary>What the slip followers do now (<see cref="EyeSlipFollower.Describe"/>); null when there is nothing to say.</summary>
        public string SlipText { get { var s = host.Slip; return s.HasValue ? EyeSlipFollower.Describe(s.Value.Left, s.Value.Right) : null; } }

        /// <summary>Recordings training uses: the complete ones (<see cref="EyeRecordings.Complete"/>).</summary>
        public int Recordings => Available ? EyeSessionFiles.Sessions(Sessions).Count(EyeRecordings.Complete) : 0;

        public string RecordingsText
        {
            get
            {
                if (!Available) return "Recording and training are for your own trained model; this headset type has none.";
                var all = EyeSessionFiles.Sessions(Sessions);
                int n = all.Count(EyeRecordings.Complete), cut = all.Count - n;
                string left = cut == 0 ? "" : " " + cut + (cut == 1 ? " incomplete recording is" : " incomplete recordings are") + " left out of training.";
                if (n == 0) return "No recordings for the " + host.TypeName + " yet. A recording takes about 16 minutes in the headset." + left;
                long bytes = 0;
                try { bytes = new DirectoryInfo(Sessions).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                return n + (n == 1 ? " recording" : " recordings") + " for the " + host.TypeName + " (" + (bytes / 1e9).ToString("0.0", CultureInfo.CurrentCulture) + " GB)." + left;
            }
        }

        /// <summary>
        /// Deletes the chosen recordings (to the Recycle Bin), for one trained on by mistake; train again afterwards. Only folders
        /// in this type's sessions folder; not while a recording, calibration or training runs (they read them).
        /// </summary>
        public string DeleteRecordings(IReadOnlyCollection<string> folders)
        {
            if (!Available) return Done("Recordings are for your own trained model; this headset type has none.", false);
            if (trainer != null) return Done("Training is running. Stop it first, then delete recordings.", false);
            if (session != null) return Done("A recording or calibration is running. Stop it first, then delete recordings.", false);
            string root = Path.GetFullPath(Sessions).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            int gone = 0; var failed = new List<string>();
            foreach (var f in folders)
            {
                string full = Path.GetFullPath(f);
                if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase) || full.Length <= root.Length || !Directory.Exists(full)) continue;
                string why = EyeRecordings.Remove(full);
                if (why == null) gone++; else failed.Add(Path.GetFileName(full) + " (" + why + ")");
            }
            if (gone > 0)
                try { File.WriteAllText(Path.Combine(host.TypeDir, EyeTrainer.FreshFile), DateTime.Now.ToString("s", CultureInfo.InvariantCulture)); }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
            string text = gone == 0 && failed.Count == 0 ? "No recordings were deleted."
                : (gone > 0 ? "Deleted " + gone + (gone == 1 ? " recording" : " recordings") + " (in the Recycle Bin). Train again: the next training replaces the current model, which learned from "
                    + (gone == 1 ? "it" : "them") + ", even if that one scores better." : "")
                  + (failed.Count > 0 ? (gone > 0 ? " " : "") + "Could not delete: " + string.Join(", ", failed) + "." : "");
            RaiseAll();
            return Done(text, gone > 0 || failed.Count > 0);
        }

        public bool ToolsBusy => toolsCancel != null;
        public string ToolsButtonText => ToolsBusy ? "Cancel" : Toolchain.Ready ? "Check again" : "Get training tools";
        public string ToolsText => ToolsBusy ? toolsLine : Toolchain.StatusText;

        public bool Training => trainer != null;
        public string TrainButtonText => Training ? "Stop" : "Train";
        public bool CanTrain => Training || (Available && Toolchain.Ready && !ToolsBusy && Recordings > 0);

        public string TrainText
        {
            get
            {
                if (trainer == null) return Toolchain.Ready ? (Recordings > 0 ? "Not training." : "Record a session first.") : "Get the training tools first.";
                TrainProgress p = trainer.Progress;
                lock (p)
                {
                    string on = p.Device.Length > 0 ? " on " + p.Device : "";
                    if (p.State == "stopping") return "Stopping after this round…";
                    if (p.Epoch > 0) return "Round " + p.Epoch + " of " + p.TotalEpochs + on + (p.ScoreText.Length > 0 ? " · " + p.ScoreText : "") + (p.ModelsSaved > 0 ? " · model updated " + p.ModelsSaved + "×" : "");
                    return (p.Message.Length > 0 ? p.Message : "Loading the recordings…") + on;
                }
            }
        }

        /// <summary>0..1 while training.</summary>
        public double TrainFraction { get { var t = trainer; if (t == null) return 0; lock (t.Progress) return t.Progress.TotalEpochs > 0 ? Math.Min(1, t.Progress.Epoch / (double)t.Progress.TotalEpochs) : 0; } }

        /// <summary>The current model's scores (model_meta.json).</summary>
        public string ScoreText
        {
            get
            {
                if (!Available) return "";
                if (!EyeModels.HasModel(host.TypeDir)) return "No model yet.";
                string s = modelScores?.ScoreText ?? "";
                return s.Length > 0 ? s : "The model has no scores (model_meta.json).";
            }
        }

        /// <summary>One line under the model while it is a v2 model (made by the old trainer); "" otherwise.</summary>
        public string ModelOriginText => Available && EyeModels.HasModel(host.TypeDir) && modelScores?.OldTrainer == true ? OldTrainerText : "";
        public const string OldTrainerText = "Made with an older trainer; train again to use this one.";

        void RefreshModel()
        {
            modelScores = Available ? TrainProgress.FromModelMeta(host.TypeDir, out weakPhases) : null;
            if (modelScores == null) weakPhases = new List<string>();
            RefreshSections();
            RefreshCategories(false);
        }

        string ChecksPath => Path.Combine(host.TypeDir, EyeCheckHistory.FileName);

        /// <summary>
        /// Each category's newest recording and last check. Read again only when a recording's meta.json or ignored.json, or checks.json,
        /// changed (a stat per file; once a second from <see cref="Poll"/>), or when <paramref name="force"/>.
        /// </summary>
        void RefreshCategories(bool force)
        {
            if (!Available)
            {
                if (categoriesStamp == null && !force) return;
                categoriesStamp = null;
                foreach (var row in Categories) { row.Latest = null; row.HasLatest = false; row.Ignored = false; row.Last = "Not recorded yet"; row.Check = ""; row.CheckPass = null; }
                foreach (var row in Checks) { row.Verdict = "Not checked yet"; row.Details = row.Hint = row.When = ""; row.Pass = null; }
                return;
            }
            var dirs = EyeSessionFiles.Sessions(Sessions);
            var sb = new StringBuilder();
            foreach (var d in dirs)
                try
                {
                    sb.Append(d).Append('|').Append(File.GetLastWriteTimeUtc(Path.Combine(d, "meta.json")).Ticks).Append('|')
                      .Append(File.Exists(Path.Combine(d, EyeRecordings.IgnoredFile)) ? File.GetLastWriteTimeUtc(Path.Combine(d, EyeRecordings.IgnoredFile)).Ticks : 0).Append(';');
                }
                catch (IOException) { } catch (UnauthorizedAccessException) { }
            try { sb.Append(File.Exists(ChecksPath) ? File.GetLastWriteTimeUtc(ChecksPath).Ticks : 0); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            string stamp = sb.ToString();
            if (!force && stamp == categoriesStamp) return;
            categoriesStamp = stamp;
            // a refresh holds only a few prompts of a category: the row keeps naming (and leaving out) the last whole one
            var recs = dirs.Where(d => EyeRecordings.Complete(d) && !EyeRecordings.IsRefresh(d)).Select(d => (Dir: d, Cats: EyeRecordings.CategoriesIn(d), Ign: EyeRecordings.Ignored(d))).ToList();
            checkHistory = EyeCheckHistory.Load(ChecksPath);
            var latestCheck = EyeCheckHistory.Latest(checkHistory);
            foreach (var row in Categories)
            {
                var r = recs.FirstOrDefault(x => x.Cats.Contains(row.Id));
                row.Latest = r.Dir;
                row.HasLatest = r.Dir != null;
                row.Ignored = r.Dir != null && r.Ign.Contains(row.Id);
                row.IgnoreText = row.Ignored ? "Use again" : "Leave out";
                if (r.Dir == null) row.Last = "Not recorded yet";
                else
                {
                    var when = DateTime.TryParseExact(Path.GetFileName(r.Dir), "yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) ? t.ToString("d MMM yyyy HH:mm", CultureInfo.CurrentCulture) : Path.GetFileName(r.Dir);
                    row.Last = "Last recorded " + when + (row.Ignored ? " · left out of training" : "");
                }
                latestCheck.TryGetValue(row.Id, out var chk);
                row.Check = chk == null ? "" : chk.Verdict + ", " + chk.When.ToString("d MMM HH:mm", CultureInfo.CurrentCulture) + (EyeCheckHistory.Trend(checkHistory, row.Id) is string tr && tr.Length > 0 ? " · " + tr : "");
                row.CheckPass = chk == null || !chk.Enough ? (bool?)null : chk.Pass;
            }
            foreach (var row in Checks)
            {
                latestCheck.TryGetValue(row.Id, out var chk);
                if (chk == null) { row.Verdict = "Not checked yet"; row.Details = row.Hint = row.When = ""; row.Pass = null; continue; }
                string trend = EyeCheckHistory.Trend(checkHistory, row.Id);
                row.Verdict = chk.Verdict + (trend.Length > 0 ? " · " + trend : "");
                row.Details = string.Join("\n", chk.Lines.Select(l => (l.Pass ? "ok  " : "no  ") + l.Text));
                row.Hint = chk.Hint;
                row.When = chk.When.ToString("d MMM yyyy HH:mm", CultureInfo.CurrentCulture);
                row.Pass = chk.Enough ? chk.Pass : (bool?)null;
            }
        }

        /// <summary>Each row's "last done" from calibration.json's sections, read again only when the file changed.</summary>
        void RefreshSections()
        {
            string path = Available ? EyeModels.CalibrationPath(host.TypeDir) : null;
            DateTime stamp = DateTime.MinValue;
            try { if (path != null && File.Exists(path)) stamp = File.GetLastWriteTimeUtc(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            if (path == calPath && stamp == calStamp) return;
            calPath = path; calStamp = stamp;
            var cal = path != null ? EyeCalibration.Load(path) : new EyeCalibration();
            foreach (var row in Sections)
            {
                var when = cal.Done(row.Id);
                row.Last = when.HasValue ? "Last done " + when.Value.ToString("d MMM yyyy HH:mm", CultureInfo.CurrentCulture) : "Not yet";
            }
        }

        public void RaiseAll()
        {
            foreach (var p in new[] { nameof(Available), nameof(SessionRunning), nameof(SessionWaiting), nameof(SessionCanPause), nameof(CanRecord), nameof(CanRefresh), nameof(CanQuickCalibrate), nameof(CanStartSection), nameof(SessionText), nameof(RecordingsText),
                nameof(ToolsBusy), nameof(ToolsButtonText), nameof(ToolsText), nameof(Training), nameof(TrainButtonText), nameof(CanTrain), nameof(TrainText),
                nameof(TrainFraction), nameof(ScoreText), nameof(ModelOriginText), nameof(CanReset), nameof(ResetSummary), nameof(SlipText) })
                Raise(p);
        }

        /// <summary>About once a second from EyeHost.Poll.</summary>
        public void Poll()
        {
            if (trainer != null) lock (trainer.Progress) trainer.Progress.ReadStatus(Path.Combine(trainer.TypeDir, EyeTrainer.StatusFile));
            RefreshModel();
            RaiseAll();
        }

        void Done(string text)
        {
            message = text ?? "";
            if (!string.IsNullOrEmpty(text)) host.Log(text);
            RaiseAll();
        }

        // ------------------------------------------------------------ recording and quick calibration

        string Blocked()
        {
            if (!Available) return "Recording and quick calibration are for your own trained model; this headset type has none.";
            if (session != null) return "A recording or quick calibration is running. Stop it first.";
            if (Display == null) return "The in-headset display is not ready yet.";
            return Display.CannotShow;
        }

        /// <summary>Sees from the camera frames whether a kept prompt was done, through the installed model's eye crops.</summary>
        IEyePromptCheck PromptCheck() => new EyePromptCheck(EyeAutoLabels.ModelSpec(Path.Combine(Sessions, "next")));

        /// <summary>Records a session (about 16 minutes), or a top-up of what the model is worst at (about 3 minutes).</summary>
        public string Record(bool topUp) => Record(topUp ? "Top-up" : "Recording", topUp, "",
            rc => topUp ? EyeProtocol.BuildTopup(rc, weakPhases, rng) : EyeProtocol.Build(rc, rng));

        /// <summary>
        /// A short recording for how the headset sits now (<see cref="EyeProtocol.BuildRefresh"/>), added to the full ones. Saved as a
        /// top-up, so it is never the recording a new model is tested on.
        /// </summary>
        public string Refresh() => Available && session == null && !EyeRecordings.HasFull(Sessions) ? Done("A refresh adds to a full recording: record a session for this headset first.", false)
            : Record("Refresh", true, EyeRecordings.RefreshNote, rc => EyeProtocol.BuildRefresh(rc, rng));

        string Record(string what, bool topUp, string note, Func<EyeRecorderSettings, List<EyeStep>> script)
        {
            string why = Blocked();
            if (why != null) return Done(why, false);
            var rc = new EyeRecorderSettings();
            var steps = script(rc);
            EyeFeed f;
            try { f = host.OpenFeed(false); }
            catch (Exception e) { return Done("The eye cameras could not be opened: " + e.Message, false); }
            cues = MakeCues(rc.Voice);
            var rec = new EyeRecording(steps, rc, Sessions, IpdMm, cues, f.Left, f.Right, topUp, note, check: PromptCheck());
            rec.Finished += (folder, text) => FinishSession(rec.Name, () => text);
            Begin(rec, f);
            return what + " started in the headset: about " + Math.Max(1, Math.Round(EyeProtocol.TotalSeconds(steps) / 60)) + " minutes of prompts. Put the headset on, then press Enter or A to begin; each break waits for you the same way. Backspace or B pauses.";
        }

        /// <summary>
        /// Five dots and a close (about 15 s): refits this headset type's calibration.json (the gaze, and the eyelid range unless the
        /// "Eyes open and closed" section set it; the other sections' values stay) and applies it at once.
        /// </summary>
        public string QuickCalibrate()
        {
            string why = Blocked();
            if (why != null) return Done(why, false);
            if (!EyeModels.HasModel(host.TypeDir)) return Done("No model for the " + host.TypeName + " yet. Record a session and train first.", false);
            EyeFeed f;
            try { f = host.OpenFeed(true); }
            catch (Exception e) { return Done("The eye tracking engine could not be started for the calibration: " + e.Message, false); }
            var rc = new EyeRecorderSettings();
            cues = MakeCues(rc.Voice);
            var qc = new EyeQuickCalibration(rc, IpdMm, cues);
            Action<EyeOutput, EyeRaw[]> feedRaw = (o, raw) => { double n = EyeEngine.Now; qc.Feed(raw, n); qc.Show(o, n); };
            f.Engine.FrameProcessed += feedRaw;
            string path = EyeModels.CalibrationPath(host.TypeDir);
            qc.Finished += (fit, text) => FinishSession(qc.Name, () =>
            {
                f.Engine.FrameProcessed -= feedRaw;
                if (fit != null)
                {
                    var cal = EyeCalibration.Load(path);
                    cal.TakeQuick(fit);
                    cal.MarkDone(EyeSections.Gaze, DateTime.Now);
                    text = SaveAndApply(cal, path) ?? text;
                }
                return text;
            });
            Begin(qc, f);
            return "Quick calibration started in the headset: press Enter or A to begin, then look at each dot and close your eyes until the beep.";
        }

        /// <summary>Saves the calibration and gives it to the running engine; the error to show when it could not be saved, else null.</summary>
        string SaveAndApply(EyeCalibration cal, string path)
        {
            try { cal.Save(path); host.ApplyCalibration(cal); return null; }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { return "The calibration could not be saved: " + e.Message; }
        }

        /// <summary>Starts a row of <see cref="Sections"/>: a calibration section, the quick calibration ("gaze"), Recentre or Set wide neutral.</summary>
        public string Start(string id)
        {
            switch (id)
            {
                case EyeSections.Gaze: return QuickCalibrate();
                case EyeSections.Recentre: return Recentre();
                case EyeSections.Neutral: return SetNeutral();
                default: return StartSection(id);
            }
        }

        /// <summary>
        /// One calibration section in the headset (<see cref="EyeSection"/>): it waits for Enter or A, measures from the engine's
        /// raw output, then saves what it measured into this headset type's calibration.json and applies it at once. Its frames are
        /// always kept as a session for the next training: the sections are where the user practises what the model reads badly.
        /// </summary>
        public string StartSection(string id)
        {
            if (!EyeSections.Ids.Contains(id)) return Done("No category " + id + ".", false);
            string why = Blocked();
            if (why != null) return Done(why, false);
            if (!EyeModels.HasModel(host.TypeDir)) return Done("No model for the " + host.TypeName + " yet. Record a session and train first.", false);
            EyeFeed f;
            try { f = host.OpenFeed(true); }
            catch (Exception e) { return Done("The eye tracking engine could not be started for the calibration: " + e.Message, false); }
            var rc = new EyeRecorderSettings();
            cues = MakeCues(rc.Voice);
            var sec = new EyeSection(id, rc, cues, Sessions, IpdMm, f.Left, f.Right, check: PromptCheck());
            Action<EyeOutput, EyeRaw[]> feedRaw = (o, raw) => sec.Feed(raw, EyeEngine.Now, o);
            f.Engine.FrameProcessed += feedRaw;
            string path = EyeModels.CalibrationPath(host.TypeDir);
            sec.Finished += (aborted, reason, kept) => FinishSession(sec.Name, () =>
            {
                f.Engine.FrameProcessed -= feedRaw;
                string text;
                if (aborted) text = sec.Name + " stopped (" + (reason ?? "stopped") + "). The calibration is unchanged.";
                else
                {
                    var cal = EyeCalibration.Load(path);
                    if (EyeSections.Measure(id, sec.Samples, cal, out text))
                    {
                        cal.MarkDone(id, DateTime.Now);
                        text = SaveAndApply(cal, path) ?? text;
                    }
                }
                RefreshCategories(true);
                return text + kept;
            });
            Begin(sec, f);
            return sec.Name + " started in the headset: press Enter or A to begin. Backspace or B pauses.";
        }

        // ------------------------------------------------------------ the categories' override and check report

        /// <summary>
        /// Leaves the newest recording's prompts of category <paramref name="id"/> out of training (or puts them back): for a category that went wrong,
        /// so its data does not carry into every later training; the training then uses the category's previous good recording. The recording
        /// is untouched. Train again afterwards (the next training replaces the model even if it scores worse).
        /// </summary>
        public string IgnoreLatest(string id)
        {
            var row = Categories.FirstOrDefault(c => c.Id == id);
            if (row == null || row.Latest == null) return Done("There is no recording of " + (row?.Name ?? id) + " to leave out.", false);
            return SetIgnored(row.Latest, id, !row.Ignored);
        }

        /// <summary>One recording's category left out of training, or back in (<see cref="EyeRecordings.SetIgnored"/>); the message to show.</summary>
        public string SetIgnored(string folder, string id, bool ignore)
        {
            if (!Available) return Done("Recordings are for the Dream Air's own model.", false);
            if (trainer != null) return Done("Training is running. Stop it first, then change what it leaves out.", false);
            if (session != null) return Done("A recording or calibration is running. Stop it first.", false);
            string why = EyeRecordings.SetIgnored(folder, id, ignore);
            if (why != null) return Done("Could not change it: " + why, true);
            try { File.WriteAllText(Path.Combine(host.TypeDir, EyeTrainer.FreshFile), DateTime.Now.ToString("s", CultureInfo.InvariantCulture)); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
            RefreshCategories(true);
            RaiseAll();
            return Done(EyeCategories.Name(id) + " of the recording " + Path.GetFileName(folder) + " is " + (ignore ? "left out of training." : "used for training again.")
                + " Train again: the next training replaces the current model, which learned from it, even if that one scores better.", true);
        }

        /// <summary>
        /// A check in the headset: a few seconds of one category (or <see cref="CheckAll"/>: every category), judged from what the engine
        /// sends against set limits, with a pass or fail each. Nothing is kept for training; results go to checks.json and the report.
        /// </summary>
        public string StartCheck(string id)
        {
            bool all = id == CheckAll;
            if (!all && !EyeChecks.Checkable(id)) return Done("There is no check for " + id + ".", false);
            string why = Blocked();
            if (why != null) return Done(why, false);
            if (!EyeModels.HasModel(host.TypeDir)) return Done("No model for the " + host.TypeName + " yet. Record a session and train first.", false);
            EyeFeed f;
            try { f = host.OpenFeed(true); }
            catch (Exception e) { return Done("The eye tracking engine could not be started for the check: " + e.Message, false); }
            var rc = new EyeRecorderSettings();
            cues = MakeCues(rc.Voice);
            var script = all ? EyeChecks.StepsAll(rc) : EyeChecks.Steps(id, rc);
            var sec = new EyeSection(all ? "check_all" : "check_" + id, rc, cues, null, IpdMm, null, null, script, all ? "Check everything" : "Check: " + EyeCategories.Name(id));
            Action<EyeOutput, EyeRaw[]> feedRaw = (o, raw) => sec.Feed(raw, EyeEngine.Now, o);
            f.Engine.FrameProcessed += feedRaw;
            sec.Finished += (aborted, reason, kept) => FinishSession(sec.Name, () =>
            {
                f.Engine.FrameProcessed -= feedRaw;
                if (aborted) return sec.Name + " stopped (" + (reason ?? "stopped") + "). Nothing was saved.";
                var samples = sec.Samples;
                var results = (all ? EyeChecks.Ids : new[] { id }).Select(c => EyeChecks.Evaluate(c, samples, IpdMm / 1000.0)).ToList();
                string err = EyeCheckHistory.Append(ChecksPath, results);
                RefreshCategories(true);
                return CheckSummary(results) + (err != null ? " The result could not be saved: " + err : "");
            });
            Begin(sec, f);
            return sec.Name + " started in the headset: press Enter or A to begin. Backspace or B pauses.";
        }

        /// <summary>The line after a check: one category's verdict with what failed and what to do, or the count for every category.</summary>
        public static string CheckSummary(IList<EyeCheckResult> results)
        {
            if (results.Count == 1)
            {
                var r = results[0];
                return r.Summary + (r.Hint.Length > 0 ? " " + r.Hint : "");
            }
            int pass = results.Count(r => r.Pass), none = results.Count(r => !r.Enough);
            var failed = results.Where(r => r.Enough && !r.Pass).Select(r => EyeCategories.Name(r.Id)).ToList();
            return "Checked " + results.Count + " categories: " + pass + " pass" + (failed.Count > 0 ? ", " + failed.Count + " fail (" + string.Join(", ", failed) + ")" : "")
                + (none > 0 ? ", " + none + " without enough to say" : "") + ". The list below has the details.";
        }

        /// <summary>Recentre gaze: a 5 s countdown, then about 1.5 s on the centre dot; each eye's straight ahead is shifted onto the dot.</summary>
        public string Recentre() => QuickMeasure(EyeSections.Recentre);

        /// <summary>Set wide neutral: about 1.5 s with the eyes relaxed, no pause; that wide and squint then send 0.</summary>
        public string SetNeutral() => QuickMeasure(EyeSections.Neutral);

        string QuickMeasure(string id)
        {
            string why = Blocked();
            if (why != null) return Done(why, false);
            if (!EyeModels.HasModel(host.TypeDir)) return Done("No model for the " + host.TypeName + " yet. Record a session and train first.", false);
            EyeFeed f;
            try { f = host.OpenFeed(true); }
            catch (Exception e) { return Done("The eye tracking engine could not be started: " + e.Message, false); }
            cues = MakeCues(new EyeRecorderSettings().Voice);
            var qm = new EyeQuickMeasure(id, f.Engine.Calibration.Clone(), IpdMm, host.Config.GateLogvarAbs, cues);
            Action<EyeOutput, EyeRaw[]> feedRaw = (o, raw) => qm.Feed(raw, EyeEngine.Now);
            f.Engine.FrameProcessed += feedRaw;
            string path = EyeModels.CalibrationPath(host.TypeDir);
            qm.Finished += (aborted, reason) => FinishSession(qm.Name, () =>
            {
                f.Engine.FrameProcessed -= feedRaw;
                string text;
                if (aborted) text = qm.Name + " stopped (" + (reason ?? "stopped") + "). Nothing changed.";
                else
                {
                    var cal = EyeCalibration.Load(path);
                    if (qm.ApplyTo(cal, out text))
                    {
                        cal.MarkDone(id, DateTime.Now);
                        text = SaveAndApply(cal, path) ?? text;
                    }
                }
                return text;
            });
            Begin(qm, f);
            return qm.Name + " in the headset…";
        }

        void Begin(IEyeScript s, EyeFeed f)
        {
            session = s; feed = f; message = "";
            Display.Show(s);
            RaiseAll();
        }

        void EndSession()
        {
            session = null;
            feed?.Dispose(); feed = null;
            (cues as IDisposable)?.Dispose(); cues = null;
            RefreshModel();
        }

        string Done(string text, bool log)
        {
            message = text;
            if (log) host.Log(text);
            RaiseAll();
            return text;
        }

        public void StopSession(string reason = null) { if (session != null) Display?.StopScript(reason ?? "stopped in the app"); }

        /// <summary>The app's Continue: as Enter or A at a pause.</summary>
        public void ContinueSession() { session?.Continue(); RaiseAll(); }

        /// <summary>The app's Pause: as back in the headset.</summary>
        public void PauseSession() { if (session != null && !session.Back()) StopSession(); RaiseAll(); }

        /// <summary>The headset type changed: a running recording or calibration ends (what was recorded stays).</summary>
        public void OnTypeChanged()
        {
            StopSession("the headset type changed");
            RefreshModel();
            RaiseAll();
        }

        // ------------------------------------------------------------ a clean slate: this headset type's model and recordings deleted

        /// <summary>The files a reset deletes, by name, inside the type's folder (plus the trainers' checkpoints, *checkpoint*.pt, and the sessions folder).</summary>
        static readonly string[] ResetFiles = { "model.onnx", "model_meta.json", EyeTrainer.StatusFile, EyeTrainer.StopFile, EyeTrainer.FreshFile, "calibration.json", EyeCheckHistory.FileName };

        /// <summary>Delete model and recordings can be offered: nothing records, calibrates or trains.</summary>
        public bool CanReset => Available && trainer == null && session == null;

        static List<string> Checkpoints(string dir) =>
            Directory.GetFiles(dir, "*checkpoint*.pt", SearchOption.TopDirectoryOnly).Where(f => f.EndsWith(".pt", StringComparison.OrdinalIgnoreCase)).ToList();

        /// <summary>What <see cref="ResetAll"/> would delete, for the confirmation ("1 model, 3 recordings (2.4 GB), calibration"); "" when nothing.</summary>
        public string ResetSummary
        {
            get
            {
                string dir = host.TypeDir;
                if (dir == null || !Directory.Exists(dir)) return "";
                var parts = new List<string>();
                try
                {
                    if (File.Exists(Path.Combine(dir, "model.onnx"))) parts.Add("1 model");
                    int ck = Checkpoints(dir).Count;
                    if (ck > 0) parts.Add(ck + (ck == 1 ? " training checkpoint" : " training checkpoints"));
                    string sessions = EyeModels.SessionsDir(dir);
                    if (Directory.Exists(sessions))
                    {
                        int n = Directory.GetDirectories(sessions).Length;
                        long bytes = new DirectoryInfo(sessions).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);
                        if (n > 0 || bytes > 0) parts.Add(n + (n == 1 ? " recording" : " recordings") + " (" + Size(bytes) + ")");
                    }
                    if (File.Exists(Path.Combine(dir, "calibration.json"))) parts.Add("calibration");
                }
                catch (IOException) { } catch (UnauthorizedAccessException) { }
                return string.Join(", ", parts);
            }
        }

        static string Size(long bytes) =>
            bytes >= 1e9 ? (bytes / 1e9).ToString("0.0", CultureInfo.CurrentCulture) + " GB" : bytes >= 1e6 ? (bytes / 1e6).ToString("0", CultureInfo.CurrentCulture) + " MB" : (bytes / 1e3).ToString("0", CultureInfo.CurrentCulture) + " KB";

        /// <summary>
        /// Deletes this headset type's model, training checkpoints and status, calibration and every recording, permanently; its
        /// settings (config.json), other headset types and the training tools stay. A running recording or calibration
        /// is stopped first; refused while training runs. The engine lets go of the model and comes back with none.
        /// </summary>
        public async Task<string> ResetAll()
        {
            string dir = host.TypeDir;
            if (dir == null) return Done("No headset type yet, so there is nothing to delete.", false);
            if (trainer != null) return Done("Training is running. Stop it first, then delete.", false);
            if (session != null)
            {
                string name = session.Name.ToLowerInvariant();
                StopSession("the model and recordings are being deleted");
                for (int i = 0; i < 100 && session != null; i++) await Task.Delay(100);
                if (session != null) return Done("The " + name + " did not stop, so nothing was deleted. Try again.", true);
            }
            if (trainer != null) return Done("Training is running. Stop it first, then delete.", false);
            string what = ResetSummary;
            if (what.Length == 0) return Done("Nothing to delete for the " + host.TypeName + ".", false);
            string root = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            bool Inside(string p) { string f = Path.GetFullPath(p); return f.Length > root.Length && f.StartsWith(root, StringComparison.OrdinalIgnoreCase); }
            long bytes = 0;
            var failed = new List<string>();
            host.RestartEngine("the model and recordings are being deleted", () =>
            {
                var targets = ResetFiles.Select(n => Path.Combine(dir, n)).Where(File.Exists).Concat(Checkpoints(dir));
                foreach (var f in targets)
                {
                    if (!Inside(f)) continue;
                    try { var fi = new FileInfo(f); bytes += fi.Length; fi.Attributes = FileAttributes.Normal; fi.Delete(); }
                    catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { failed.Add(Path.GetFileName(f)); }
                }
                string sessions = EyeModels.SessionsDir(dir);
                if (Directory.Exists(sessions) && Inside(sessions))
                {
                    try { DeleteTree(new DirectoryInfo(sessions), ref bytes); }
                    catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { failed.Add("sessions (" + e.Message + ")"); }
                }
            });
            message = "";
            RefreshModel();
            string text = failed.Count == 0
                ? "Deleted for the " + host.TypeName + ": " + what + "; " + Size(bytes) + " freed. Settings kept."
                : "Deleted for the " + host.TypeName + " except " + string.Join(", ", failed) + " (in use?). " + Size(bytes) + " freed. Settings kept.";
            return Done(text, true);
        }

        /// <summary>Deletes a folder and everything in it; a link inside (junction or symbolic link) is removed itself, never followed.</summary>
        static void DeleteTree(DirectoryInfo d, ref long bytes)
        {
            if ((d.Attributes & FileAttributes.ReparsePoint) != 0) { d.Delete(); return; }
            foreach (var f in d.GetFiles())
            {
                if ((f.Attributes & FileAttributes.ReparsePoint) == 0) bytes += f.Length;
                f.Attributes = FileAttributes.Normal;
                f.Delete();
            }
            foreach (var sub in d.GetDirectories()) DeleteTree(sub, ref bytes);
            d.Attributes = FileAttributes.Directory;
            d.Delete();
        }

        // ------------------------------------------------------------ training tools

        /// <summary>Downloads and checks the tools, or cancels a download in progress. The caller shows <see cref="EyeToolchain.SizeWarning"/> first.</summary>
        public async Task<string> GetTools()
        {
            if (toolsCancel != null) { toolsCancel.Cancel(); return "Cancelling…"; }
            toolsCancel = new CancellationTokenSource();
            toolsLine = "Starting…";
            RaiseAll();
            var progress = new Progress<string>(l => { toolsLine = l.Length > 160 ? l.Substring(0, 160) + "…" : l; Raise(nameof(ToolsText)); });
            string result;
            try { result = await Task.Run(() => Toolchain.InstallAsync(progress, toolsCancel.Token)); }
            finally { toolsCancel.Dispose(); toolsCancel = null; }
            Done(result);
            return result;
        }

        // ------------------------------------------------------------ training

        /// <summary>Starts the app's trainer on this type's recordings, or asks it to stop.</summary>
        public string ToggleTraining()
        {
            if (trainer != null)
            {
                trainer.Stop(TimeSpan.FromMinutes(2));
                lock (trainer.Progress) trainer.Progress.State = "stopping";
                RaiseAll();
                return "Stopping after this round. The best model so far stays.";
            }
            if (!Available) return Done("Training is for your own trained model; this headset type has none.", false);
            if (!Toolchain.Ready) return Done("Get the training tools first.", false);
            if (Recordings == 0) return Done("Record a session first.", false);
            string freshFlag = Path.Combine(host.TypeDir, EyeTrainer.FreshFile);
            var t = new EyeTrainer(Toolchain.Python, Toolchain.ToolsDir, host.TypeDir, host.Config.IpdMm, fresh: File.Exists(freshFlag));
            t.Line += l => Post(() => { if (trainer == t) { Raise(nameof(TrainText)); Raise(nameof(TrainFraction)); } });
            t.Exited += code => Post(() =>
            {
                if (trainer != t) return;
                trainer = null;
                TrainProgress p = t.Progress;
                string text;
                lock (p)
                    text = p.NotEnoughData ? p.Message
                        : code == EyeTrainer.ExitSaved ? (p.ModelsSaved > 0 ? "Training finished; the new model is in use." : "Training finished; the model did not improve, so the previous one stays.")
                        : code == EyeTrainer.ExitKept ? "Training finished; the current model scored better on the held-out recording, so it stays." + (p.Kept.Length > 0 ? " (" + p.Kept + ")" : "")
                        : code == EyeTrainer.ExitStopped ? "Training stopped before a new model was saved; the current one stays."
                        : "Training stopped (exit " + code + "). " + LastLines(t);
                RefreshModel();
                if (code == EyeTrainer.ExitSaved && p.ModelsSaved > 0)
                {
                    try { File.Delete(freshFlag); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                    Recalibrate(text);
                }
                else Done(text);
            });
            try { t.Start(); }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception || e is InvalidOperationException) { return Done("Training could not start: " + e.Message, true); }
            trainer = t;
            message = "";
            host.Log("Eye model training started for the " + host.TypeName + ".");
            RaiseAll();
            return "Training started.";
        }

        static string LastLines(EyeTrainer t)
        {
            lock (t.Output) return string.Join(" ", t.Output.Skip(Math.Max(0, t.Output.Count - 2)));
        }

        CancellationTokenSource recal;

        /// <summary>
        /// After a new model: the calibration sections done before are measured again on it from their saved recordings
        /// (<see cref="EyeRecalibration"/>), in the background on the processor, then saved and applied. Left alone when a section
        /// saved the calibration meanwhile (that one is newer).
        /// </summary>
        void Recalibrate(string trained)
        {
            string path = EyeModels.CalibrationPath(host.TypeDir), sessions = Sessions, dir = host.TypeDir;
            var cal = EyeCalibration.Load(path);
            var stamp = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
            recal?.Cancel();
            var cts = recal = new CancellationTokenSource();
            Done(trained + " Redoing the calibration for it from your saved sections…");
            Task.Run(() =>
            {
                using (var model = new EyeModel(dir, "cpu", 2))
                    return model.Ready ? EyeRecalibration.Run(cal, sessions, (l, r) => model.Predict(l, r), cts.Token) : "The new model could not be loaded to redo the calibration: " + model.LastError;
            }, cts.Token).ContinueWith(task => Post(() =>
            {
                if (recal != cts) return;
                recal = null; cts.Dispose();
                string text;
                if (task.IsCanceled) return;
                if (task.IsFaulted) text = "The calibration could not be redone: " + task.Exception.GetBaseException().Message;
                else if (task.Result == null) text = null;
                else if ((File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue) != stamp) text = "The calibration changed meanwhile, so it was left as it is.";
                else text = (SaveAndApply(cal, path) ?? task.Result);
                Done(text == null ? trained : trained + " " + text);
            }), TaskScheduler.Default);
        }

        public void Dispose()
        {
            disposed = true;
            StopSession("the app closed"); // the overlays end a running script themselves as they close; this is for any other display
            feed?.Dispose(); feed = null;
            toolsCancel?.Cancel();
            recal?.Cancel();
            trainer?.Dispose(); trainer = null;
        }
    }
}
