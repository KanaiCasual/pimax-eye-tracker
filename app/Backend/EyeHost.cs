// The app's eye tracking engine (design §3.2, §8, §9, §10): which engine the headset type uses, when it runs,
// camera diagnostics, model import and the app's VRCFT module.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;
using DreamAirEye.Eye;
using DreamAirEye.Vrcft;

namespace DreamAirEye.Backend
{
    /// <summary>One running engine with its camera streams; Dispose stops it and clears the shared-memory flags.</summary>
    public interface IEyeRunner : IDisposable
    {
        void Start();
        EyeStatus Status { get; }
        CameraState LeftState { get; }
        CameraState RightState { get; }
    }

    /// <summary>A runner whose engine feeds the live view (EyeLiveView).</summary>
    public interface IEyeLiveSource
    {
        EyeLiveTap Live { get; }
    }

    /// <summary>What a runner is made from: the type's engine, folder and config.</summary>
    public sealed class EyeRunSpec
    {
        public EyeEngineKind Kind;
        public string TypeKey, TypeDir;
        public EyeConfig Config;
    }

    public sealed class EyeHost : Observable, IDisposable
    {
        const int ScanEveryPolls = 10;
        /// <summary>No frame processed for this long while both camera streams deliver: logged once.</summary>
        public const ulong StallMs = 10000;

        /// <summary>What the host needs from the app; tests give their own.</summary>
        public sealed class Env
        {
            public string Root;
            public UiState Ui;
            public Func<string> TypeKey;
            /// <summary>Why the cameras can't be used now (no headset with eye cameras plugged in, the engine switched off for this session); null when they can.</summary>
            public Func<string> CameraBlocker = () => null;
            public Func<EyeRunSpec, IEyeRunner> CreateRunner = CreateRealRunner;
            /// <summary>The cameras for a recording or quick calibration.</summary>
            public Func<EyeCameras> CreateCameras = () => new EyeChipCameras();
            /// <summary>Takes Pimax's eye runtime over with the administrator helper (<see cref="PimaxTakeover"/>); null when it is done, else why not.
            /// Blocks until the user has answered the Windows prompt.</summary>
            public Func<string> StartTakeover = () => "No takeover is set up.";
            /// <summary>When another program has the eye cameras (Pimax's eye tracking), ask once to take them over, without
            /// waiting for the button: the Windows administrator prompt opens by itself. Off unless the app turns it on, so nothing
            /// else that builds an environment (a test) can open a real Windows prompt.</summary>
            public bool AutoTakeover;
            public string CustomLibs, ModuleZip;
            public Func<ModuleStatus> ReadModule = () => ModuleStatusLayout.TryRead();
            public Func<ulong> NowMs = Clock.TickMs;
            public Action<string> Log = _ => { };
            /// <summary>The folder holding the app's trainer (the dae_eye package); null: the payload's eye\tools.</summary>
            public string EyeTools;
            /// <summary>The UI thread (AppModel's dispatcher): script and training ends are applied there. Null in tests: inline.</summary>
            public System.Threading.SynchronizationContext UiContext;
        }

        readonly Env env;
        string typeKey = "", typeDir;
        EyeEngineKind kind;
        EyeConfig config = new EyeConfig();
        IEyeRunner runner;
        /// <summary>The config the running engine was started with (its own copy, which its post-processing and outputs read each frame); null while none runs.</summary>
        EyeConfig runConfig;
        int polls;
        volatile bool takeoverBusy;
        bool autoTakeoverAsked;
        string diagnostic, moduleVersion;
        ModuleStatus module;
        List<FoundModule> others = new List<FoundModule>();
        bool disposed;
        /// <summary>Recordings and quick calibrations holding the cameras (EyeFeed): the engine is neither started nor stopped by Poll meanwhile.</summary>
        int leases;

        public EyeHost(Env env)
        {
            this.env = env;
            Load(env.TypeKey() ?? "");
            RefreshModules();
            Training = new EyeTraining(this, new EyeToolchain(Path.Combine(env.Root, "toolchain"), env.EyeTools ?? Path.Combine(Paths.Runtime, "eye", "tools")));
        }

        // ------------------------------------------------------------ per headset type

        public string TypeKey => typeKey;
        public string TypeDir => typeDir;
        public EyeEngineKind Kind => kind;
        public EyeConfig Config => config;
        public bool Running => runner != null;
        /// <summary>The running engine's live view feed (EyeLiveView); null while none runs.</summary>
        public EyeLiveTap LiveTap => (runner as IEyeLiveSource)?.Live;
        /// <summary>The Eye page's live view is open (UiState.EyeLiveView).</summary>
        public bool LiveViewShown
        {
            get => env.Ui.EyeLiveView;
            set { if (env.Ui.EyeLiveView == value) return; env.Ui.EyeLiveView = value; env.Ui.Save(); }
        }
        /// <summary>The live view's 3D headset is shown (UiState.EyeLive3D).</summary>
        public bool Live3D
        {
            get => env.Ui.EyeLive3D;
            set { if (env.Ui.EyeLive3D == value) return; env.Ui.EyeLive3D = value; env.Ui.Save(); }
        }

        /// <summary>The live view's overlays are shown (UiState.EyeLiveOverlays).</summary>
        public bool LiveOverlays
        {
            get => env.Ui.EyeLiveOverlays;
            set { if (env.Ui.EyeLiveOverlays == value) return; env.Ui.EyeLiveOverlays = value; env.Ui.Save(); }
        }
        /// <summary>The live view's occlusion heatmap is on, under the overlays (UiState.EyeLiveHeatmap; off by default: it costs about half a CPU core).</summary>
        public bool LiveHeatmap
        {
            get => env.Ui.EyeLiveHeatmap;
            set { if (env.Ui.EyeLiveHeatmap == value) return; env.Ui.EyeLiveHeatmap = value; env.Ui.Save(); }
        }
        /// <summary>Recording, quick calibration and training (EyeTrainer.cs).</summary>
        public EyeTraining Training { get; }

        void Load(string key)
        {
            typeKey = key;
            kind = EyeModels.EngineFor(key);
            typeDir = EyeModels.TypeDir(env.Root, key);

            config = EyeModels.LoadConfig(typeDir, kind);
        }

        /// <summary>
        /// After the headset type may have changed (AppModel.SwitchHeadsetSettings): stops the engine (clearing the shared-memory
        /// flags), loads the new type's config, model and calibration, sets the driver's gaze hand-off for that type and starts
        /// again if it should run. Nothing of the old type is carried over or touched.
        /// </summary>
        public void OnTypeChanged()
        {
            string key = env.TypeKey() ?? "";
            if (string.Equals(key, typeKey, StringComparison.OrdinalIgnoreCase)) return;
            StopEngine("the headset type changed");
            Load(key);
            Training.OnTypeChanged();

            Poll();
            RaiseAll();
        }

        public string TypeName => typeKey.Length == 0 ? "No headset type yet" : HeadsetInfo.TypeName(typeKey);

        public string EngineText =>
            kind == EyeEngineKind.Cnn ? "Your own trained model"
            : typeKey.Length == 0 ? "Connect the headset first" : "The " + TypeName + " has no eye tracker this app can use.";

        /// <summary>The app's engine supports this headset type (every headset with eye cameras); the Eye page shows its engine controls only then.</summary>
        public bool Supported => kind == EyeEngineKind.Cnn;

        // ------------------------------------------------------------ lifecycle

        /// <summary>The Run the engine switch.</summary>
        public bool AutoStart
        {
            get => env.Ui.EyeAutoStart;
            set { if (env.Ui.EyeAutoStart == value) return; env.Ui.EyeAutoStart = value; env.Ui.Save(); if (!value) StopEngine("turned off"); Poll(); RaiseAll(); }
        }

        /// <summary>Why the engine does not run now; null when it should run.</summary>
        string Blocker()
        {
            if (kind == EyeEngineKind.None) return EngineText;
            if (typeDir == null) return "Connect the headset first.";
            if (!env.Ui.EyeAutoStart) return "Off.";
            return env.CameraBlocker(); // reads the cameras itself: no SteamVR, game or VRCFaceTracking needed
        }

        /// <summary>What is wrong with the EyeChip cameras, in the user's terms; null while both deliver frames.</summary>
        static string DirectDiagnostic(EyeStatus st) => st == null ? null : st.LeftStreamError ?? st.RightStreamError;

        /// <summary>About once a second (AppModel.Poll): starts or stops the engine and refreshes the diagnostics.</summary>
        public void Poll()
        {
            if (disposed) return;

            string blocker = Blocker();
            if (leases == 0)
            {
                if (blocker != null && runner != null) StopEngine(blocker.TrimEnd('.'));
                if (blocker == null && runner == null) StartEngine();
            }
            diagnostic = runner == null ? null : DirectDiagnostic(runner.Status);
            // Another program has the cameras: ask once per such spell (the cameras coming back, or the other program leaving, ends it),
            // so a declined prompt is not shown again every few seconds; the button asks again.
            if (!(runner != null && PimaxTakeover.Needed(diagnostic))) autoTakeoverAsked = false;
            else if ((env.AutoTakeover || askOnNeed) && !autoTakeoverAsked && !takeoverBusy) { autoTakeoverAsked = true; askOnNeed = false; TakeOver(); }
            if (runner != null) LogRunner();
            module = env.ReadModule();
            if (++polls % ScanEveryPolls == 0) RefreshModules();
            Training.Poll();
            RaiseAll();
        }

        void StartEngine()
        {
            var spec = new EyeRunSpec { Kind = kind, TypeKey = typeKey, TypeDir = typeDir, Config = config.Clone() };
            try
            {
                Directory.CreateDirectory(typeDir);
                runner = env.CreateRunner(spec);
                runConfig = spec.Config;
                if (runner is CnnRunner cnn) WireAutoAlign(cnn.Engine);
                runner.Start();
                startError = null;
                runLog = new RunLog { FramesAt = env.NowMs() };
                env.Log("Eye tracking engine started for the " + TypeName + " (reading the EyeChip cameras directly).");
            }
            catch (Exception e)
            {
                runner?.Dispose(); runner = null; runConfig = null;
                startError = "Could not start: " + e.Message;
                env.Log("Eye tracking engine: " + startError);
            }
        }
        string startError;
        readonly object centreGate = new object();

        /// <summary>
        /// The auto-align's learned centre saved with the calibration (engine thread), and its realign after a put-on logged; so are
        /// the headset taken off and put back on (the presence detector) and the slip followers' changes.
        /// </summary>
        void WireAutoAlign(EyeEngine engine)
        {
            string path = EyeModels.CalibrationPath(typeDir);
            string Deg(double v) => (v >= 0 ? "+" : "−") + Math.Abs(v).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + "°";
            engine.CentreLearned += (y, p) =>
            {
                lock (centreGate)
                    try
                    {
                        var c = EyeCalibration.Load(path);
                        c.CentreYaw = y; c.CentrePitch = p;
                        c.Save(path);
                        env.Log("Eye tracking: learned where your gaze sits while aligned (" + Deg(y) + " across, " + Deg(p) + " up); after the headset is put back on, the gaze is brought back to it.");
                    }
                    catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { env.Log("Eye tracking: the learned gaze centre could not be saved: " + e.Message); }
            };
            engine.Realigned += (y, p) => env.Log("Eye tracking: gaze aligned again by itself after the headset was put on (shift " + Deg(y) + " across, " + Deg(p) + " up).");
            engine.PresenceChanged += anyone => env.Log(anyone ? "Eye tracking: eyes seen again." : "Eye tracking: no eyes seen: headset off. No gaze is sent until eyes are seen again.");
            engine.SlipChanged += line => env.Log("Eye tracking: " + line);
        }

        /// <summary>Keep the gaze aligned by itself (<see cref="EyeAutoAlign"/>); the panel's switch.</summary>
        public bool AutoAlign { get => config.AutoAlign; set => SetAutoAlign(value); }

        /// <summary>Keep the gaze aligned by itself: saved in the type's config and applied to the running engine at once.</summary>
        public void SetAutoAlign(bool on)
        {
            if (config.AutoAlign == on) return;
            config.AutoAlign = on;
            if (typeDir != null) config.Save(EyeModels.ConfigPath(typeDir));
            if (runner is CnnRunner cnn) cnn.Engine.AutoAlign = on;
            env.Log("Eye tracking: keep gaze aligned " + (on ? "on." : "off."));
            RaiseAll();
        }

        /// <summary>Follow headset slips (<see cref="EyeSlipFollower"/>); the panel's switch under Keep gaze aligned.</summary>
        public bool SlipFollow { get => config.SlipFollow; set => SetSlipFollow(value); }

        /// <summary>Follow headset slips: saved in the type's config and applied to the running engine at once.</summary>
        public void SetSlipFollow(bool on)
        {
            if (config.SlipFollow == on) return;
            config.SlipFollow = on;
            if (typeDir != null) config.Save(EyeModels.ConfigPath(typeDir));
            if (runner is CnnRunner cnn) cnn.Engine.SlipFollow = on;
            env.Log("Eye tracking: follow headset slips " + (on ? "on." : "off."));
            RaiseAll();
        }

        /// <summary>Send eyebrows (live.brow_gain: 0 off, the default; 1 on); the Outputs switch.</summary>
        public bool SendBrows { get => config.BrowGain > 0; set => SetSendBrows(value); }

        /// <summary>
        /// Send eyebrows: brow_gain 1 or 0, saved in the type's config and handed to the running engine at once. Its post-processing
        /// and its contract A block read the config it was started with each frame, so the next frame carries the brows or not;
        /// nothing restarts and no filter is reset.
        /// </summary>
        public void SetSendBrows(bool on)
        {
            if (SendBrows == on) return;
            config.BrowGain = on ? 1.0 : 0.0;
            if (typeDir != null) config.Save(EyeModels.ConfigPath(typeDir));
            if (runConfig != null) runConfig.BrowGain = config.BrowGain;
            env.Log("Eye tracking: send eyebrows " + (on ? "on." : "off."));
            RaiseAll();
        }

        /// <summary>Send to VRCFaceTracking: the engine writes its shared memory block (contract A), which the app's module reads.</summary>
        public bool SendVrcft { get => config.SendVrcft; set => SetOutputs(value, config.SendEtvr, config.EtvrPort); }
        /// <summary>Send EyeTrackVR OSC (v2 parameters) to <see cref="EtvrPort"/> on this PC.</summary>
        public bool SendEtvr { get => config.SendEtvr; set => SetOutputs(config.SendVrcft, value, config.EtvrPort); }
        public int EtvrPort => config.EtvrPort;
        /// <summary>The ETVR port as typed; text that is not a port from 1024 to 65535 is refused.</summary>
        public string EtvrPortText
        {
            get => config.EtvrPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
            set
            {
                if (int.TryParse(value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int port) && port >= 1024 && port <= 65535)
                    SetOutputs(config.SendVrcft, config.SendEtvr, port);
                Raise(nameof(EtvrPortText));
            }
        }

        /// <summary>
        /// Saves the outputs in the type's config. The engine makes its outputs when it starts, so a running engine is restarted on
        /// them, unless a recording or calibration holds the cameras: the change then applies at the engine's next start.
        /// </summary>
        public void SetOutputs(bool vrcft, bool etvr, int etvrPort)
        {
            if (config.SendVrcft == vrcft && config.SendEtvr == etvr && config.EtvrPort == etvrPort) return;
            config.SendVrcft = vrcft; config.SendEtvr = etvr; config.EtvrPort = etvrPort;
            if (typeDir != null) config.Save(EyeModels.ConfigPath(typeDir));
            env.Log("Eye tracking outputs: VRCFaceTracking " + (vrcft ? "on" : "off") + ", EyeTrackVR OSC " + (etvr ? "on, port " + etvrPort : "off") + ".");
            if (runner != null && leases == 0) { StopEngine("the outputs changed"); Poll(); }
            RaiseAll();
        }

        /// <summary>The IPD in mm used while SteamVR does not report one (config.json ipd_mm); text outside 50–80 mm is refused.</summary>
        public string IpdText
        {
            get => config.IpdMm.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);
            set
            {
                if (double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double mm) && mm >= 50 && mm <= 80 && mm != config.IpdMm)
                {
                    config.IpdMm = Math.Round(mm, 1);
                    if (typeDir != null) config.Save(EyeModels.ConfigPath(typeDir));
                    env.Log("Eye tracking: IPD without SteamVR " + IpdText + " mm.");
                }
                Raise(nameof(IpdText));
            }
        }

        /// <summary>Send pupil size (live.pupils: on by default); the Outputs switch.</summary>
        public bool SendPupils { get => config.Pupils; set => SetSendPupils(value); }

        /// <summary>Send pupil size on or off, saved in the type's config and handed to the running engine at once (it reads the config each frame).</summary>
        public void SetSendPupils(bool on)
        {
            if (SendPupils == on) return;
            config.Pupils = on;
            if (typeDir != null) config.Save(EyeModels.ConfigPath(typeDir));
            if (runConfig != null) runConfig.Pupils = on;
            env.Log("Eye tracking: send pupil size " + (on ? "on." : "off."));
            RaiseAll();
        }

        public string PupilText => PupilNote;
        public const string PupilNote = "How wide each pupil is (it narrows in bright scenes and widens in dark ones), measured from the pupil and iris in the eye cameras, only while the eye is open and not squinting.";

        public const string BrowNote = "Raise and frown from the eye cameras. Needs a model trained with the eyebrow prompts.";
        public const string BrowUntrained = "This model has not learned your eyebrows yet: record a session and train again.";

        /// <summary>The Send eyebrows row's description: what it does, then the current model's eyebrow error (<see cref="BrowScoreText"/>).</summary>
        public string BrowText
        {
            get
            {
                string path = kind == EyeEngineKind.Cnn && typeDir != null ? Path.Combine(typeDir, "model_meta.json") : null;
                DateTime stamp = DateTime.MinValue;
                try { if (path != null && File.Exists(path)) stamp = File.GetLastWriteTimeUtc(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                if (path != browMetaPath || stamp != browMetaStamp)
                {
                    browMetaPath = path; browMetaStamp = stamp;
                    browScore = stamp == DateTime.MinValue ? "" : BrowScoreText(path);
                }
                return browScore.Length > 0 ? BrowNote + " " + browScore : BrowNote;
            }
        }
        string browScore = "", browMetaPath;
        DateTime browMetaStamp;

        /// <summary>
        /// The model's eyebrow errors on the recording it was tested on (model_meta.json "metrics" brow_up_err / brow_down_err, the
        /// held-out pass; "heldout" if only there), as a share of the whole range: "Error on the test recording: raise 8%, frown 11%.".
        /// <see cref="BrowUntrained"/> when the test recording had no eyebrow prompts (no brow phase in "phase_scores": the errors
        /// then only say the brows sat still) or there are no errors; "" when the file can't be read.
        /// </summary>
        public static string BrowScoreText(string metaPath)
        {
            try
            {
                if (!(new JavaScriptSerializer().DeserializeObject(File.ReadAllText(metaPath, Encoding.UTF8)) is Dictionary<string, object> d)) return "";
                double Get(string key)
                {
                    foreach (var section in new[] { "metrics", "heldout" })
                        if (d.TryGetValue(section, out var s) && s is Dictionary<string, object> m && m.TryGetValue(key, out var v) && v != null) return EyeConfig.Number(v);
                    return double.NaN;
                }
                double up = Get("brow_up_err"), down = Get("brow_down_err");
                bool prompts = !(d.TryGetValue("phase_scores", out var ps) && ps is Dictionary<string, object> p) || p.Keys.Any(k => k == "brow_up" || k == "brow_down" || k == "slow_brow");
                if (!prompts || (double.IsNaN(up) && double.IsNaN(down))) return BrowUntrained;
                string Pct(double v) => double.IsNaN(v) ? "not measured" : (v * 100).ToString("0.#", System.Globalization.CultureInfo.CurrentCulture) + "%";
                return "Error on the test recording: raise " + Pct(up) + ", frown " + Pct(down) + ".";
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is InvalidOperationException || ex is FormatException) { return ""; }
        }

        /// <summary>The running engine's slip followers (left, right); null when the app's engine isn't running.</summary>
        public (EyeSlipStatus Left, EyeSlipStatus Right)? Slip => runner is CnnRunner cnn ? cnn.Engine.Slip : ((EyeSlipStatus, EyeSlipStatus)?)null;

        /// <summary>The running engine's presence detectors (left, right) and whether anyone is in front of the cameras; null when the app's engine isn't running.</summary>
        public (EyePresenceStatus Left, EyePresenceStatus Right, bool Anyone)? Presence => runner is CnnRunner cnn ? cnn.Engine.Presence : ((EyePresenceStatus, EyePresenceStatus, bool)?)null;

        void StopEngine(string reason)
        {
            if (runner == null) return;
            var r = runner; runner = null; runConfig = null;
            r.Dispose();
            diagnostic = null;
            env.Log("Eye tracking engine stopped: " + reason + ".");
        }

        /// <summary>What the engine's log has said since its start, so each change is logged once, never each frame.</summary>
        sealed class RunLog
        {
            public CameraState? Left, Right;
            public bool? NoModel;
            public bool Sending, Stalled;
            public long Frames;
            public ulong FramesAt;
        }
        RunLog runLog = new RunLog();

        /// <summary>
        /// Each poll while the engine runs, to settings.log on change only: each camera stream's state, the model loaded or
        /// missing, the first output after a start, and no frames processed for <see cref="StallMs"/> while both streams deliver.
        /// </summary>
        void LogRunner()
        {
            string cameraError = DirectDiagnostic(runner.Status);
            LogStream("left", runner.LeftState, ref runLog.Left, cameraError);
            LogStream("right", runner.RightState, ref runLog.Right, cameraError);
            var st = runner.Status;
            if (st == null || st.State == EyeState.Stopped) return;
            bool noModel = st.State == EyeState.NoModel;
            if (runLog.NoModel != noModel)
            {
                runLog.NoModel = noModel;
                env.Log(noModel ? "Eye tracking engine: no model. " + (st.LastError ?? "No model.onnx in " + typeDir + ".")
                    : "Eye tracking engine: model loaded, " + ModelFileText() + ".");
            }
            if (!runLog.Sending && st.Frames > 0)
            {
                runLog.Sending = true;
                env.Log("Eye tracking engine: sending gaze (frame " + st.Frames + ").");
            }
            ulong now = env.NowMs();
            bool streaming = runner.LeftState == CameraState.Streaming && runner.RightState == CameraState.Streaming;
            if (st.Frames != runLog.Frames || !streaming || noModel)
            {
                if (runLog.Stalled && st.Frames != runLog.Frames) env.Log("Eye tracking engine: processing frames again.");
                if (st.Frames != runLog.Frames) runLog.Stalled = false;
                runLog.Frames = st.Frames; runLog.FramesAt = now;
            }
            else if (!runLog.Stalled && now - runLog.FramesAt >= StallMs)
            {
                runLog.Stalled = true;
                env.Log("Eye tracking engine: no frames processed for " + StallMs / 1000 + " s while both camera streams deliver." + (st.LastError != null ? " " + st.LastError : ""));
            }
        }

        void LogStream(string eye, CameraState state, ref CameraState? logged, string cameraError)
        {
            // Connecting is a passing state: a stream retrying every few seconds is not logged each time.
            if (state == CameraState.Connecting || state == logged) return;
            logged = state;
            env.Log("Eye tracking engine: " + eye + " camera stream " + StreamText(state) + "." + (state == CameraState.Error && cameraError != null ? " " + cameraError : ""));
        }

        static string StreamText(CameraState s)
        {
            switch (s)
            {
                case CameraState.Streaming: return "streaming";
                case CameraState.Connected: return "stalled (connected, no frames)";
                case CameraState.Error: return "failed, retrying";
                default: return s.ToString().ToLowerInvariant();
            }
        }

        string ModelFileText()
        {
            var f = new FileInfo(Path.Combine(typeDir, "model.onnx"));
            return f.Exists ? f.FullName + " (" + f.Length.ToString("N0", System.Globalization.CultureInfo.InvariantCulture) + " bytes)" : f.FullName;
        }


        public string StateText
        {
            get
            {
                if (runner == null) return kind == EyeEngineKind.None ? "Not available" : startError != null && Blocker() == null ? "Error" : "Stopped";
                switch (runner.Status?.State ?? EyeState.WaitingForStream)
                {
                    case EyeState.Tracking: return "Tracking";
                    case EyeState.Streaming: return runner.Status?.NobodyThere == true ? "No eyes seen: headset off" : "No eyes seen";
                    case EyeState.NoModel: return "No model";
                    case EyeState.Stopped: return "Stopped";
                    default: return "Idle, no frames";
                }
            }
        }

        /// <summary>The helper is being started: the Windows administrator prompt is open, or Pimax's runtime is stopping.</summary>
        public bool TakeoverBusy => takeoverBusy;

        /// <summary>Starts the administrator helper on a thread of its own (the Windows prompt waits for the user). The camera
        /// stream retries by itself; once Pimax's runtime is stopped it gets the cameras. Holds until the app closes.</summary>
        void TakeOver()
        {
            if (takeoverBusy || runner == null) return;
            takeoverBusy = true;
            env.Log("Eye tracking: taking the eye cameras over from Pimax's eye tracking (Windows administrator prompt).");
            RaiseAll();
            System.Threading.Tasks.Task.Run(() =>
            {
                string problem;
                try { problem = env.StartTakeover(); }
                catch (Exception e) { problem = e.Message; }
                env.Log(problem == null ? "Eye tracking: Pimax's eye tracking is stopped while the app runs; it is started again when the app closes."
                                        : "Eye tracking: could not take the eye cameras over from Pimax's eye tracking. " + problem);
                lastTakeoverProblem = problem;
                takeoverBusy = false;
            });
        }

        volatile string lastTakeoverProblem;
        bool askOnNeed; // Reconnect: ask for the administrator prompt for the next spell even where it is not asked for by itself

        /// <summary>The engine is on and no recording, calibration or administrator prompt is using the cameras: Reconnect may run.</summary>
        public bool CanReconnect => Supported && env.Ui.EyeAutoStart && leases == 0 && !takeoverBusy && Blocker() == null;

        /// <summary>
        /// Opens the eye cameras afresh without restarting the app: stops the engine (its camera worker lets go of the cameras) and starts it
        /// again. The new worker closes other eye trackers that hold the cameras (the Windows administrator prompt opens only
        /// when that needs it, or for Pimax's eye tracking), exactly as at start-up.
        /// </summary>
        public void Reconnect()
        {
            if (!CanReconnect) return;
            env.Log("Eye tracking: reconnecting the eye cameras.");
            StopEngine("reconnecting");
            autoTakeoverAsked = false; askOnNeed = true; lastTakeoverProblem = null; startError = null;
            Poll(); // starts it
        }

        public string StateDetail
        {
            get
            {
                if (runner == null) return Blocker() ?? startError ?? "";
                var st = runner.Status;
                if (takeoverBusy) return "Taking the eye cameras over from Pimax's eye tracking. Answer the Windows administrator prompt.";
                if (PimaxTakeover.Needed(diagnostic)) // cameras that cannot be opened come before a missing model
                    return lastTakeoverProblem != null ? lastTakeoverProblem + " " + diagnostic : diagnostic;
                if (st?.State == EyeState.NoModel)
                    return "No model.onnx for the " + TypeName + " yet. Record and train one, or import a folder, under Record and train.";
                return diagnostic ?? st?.LastError ?? "";
            }
        }

        static string Num(double v, string format) => double.IsNaN(v) ? "–" : v.ToString(format, System.Globalization.CultureInfo.CurrentCulture);

        public string FpsText { get { var s = runner?.Status; return s == null ? "–" : Num(s.LeftFps, "0") + " / " + Num(s.RightFps, "0") + " fps"; } }
        public string InferText { get { var s = runner?.Status; return s == null ? "–" : Num(s.InferMsP50, "0.0") + " ms"; } }
        public string GazeErrorText { get { var s = runner?.Status; return s == null || kind != EyeEngineKind.Cnn ? "–" : Num(s.ModelGazeErrDeg, "0.0") + "°"; } }
        public string GateText
        {
            get
            {
                var g = runner?.Status?.Gate;
                if (g == null || kind != EyeEngineKind.Cnn) return "–";
                return "Low confidence " + g.Confidence + " · eyes disagree " + g.Disagreement + " · jumps held " + g.JumpHeld + " · held too long " + g.HoldExpired + " · lid dips " + g.LidDip;
            }
        }

        // ------------------------------------------------------------ model import

        public string ModelText
        {
            get
            {
                if (kind != EyeEngineKind.Cnn) return EngineText;
                if (!EyeModels.HasModel(typeDir)) return "No model for the " + TypeName + " yet.";
                var t = File.GetLastWriteTime(Path.Combine(typeDir, "model.onnx"));
                return "model.onnx from " + t.ToString("d MMM yyyy HH:mm", System.Globalization.CultureInfo.CurrentCulture) + (File.Exists(EyeModels.CalibrationPath(typeDir)) ? ", with calibration" : ", no calibration");
            }
        }

        public bool CanImport => kind == EyeEngineKind.Cnn && typeDir != null;

        /// <summary>Copies a model folder into this type's folder; the running engine picks the model up by itself.</summary>
        public string ImportModel(string folder)
        {
            if (!CanImport) return "Models are for the engine with your own trained model; this headset type has none.";
            try
            {
                var files = EyeModels.Import(folder, typeDir);
                string msg = "Imported " + string.Join(", ", files) + " for the " + TypeName + ".";
                env.Log(msg);
                if (files.Contains("calibration.json") && runner is CnnRunner cnn) cnn.ReloadCalibration();
                RaiseAll();
                return msg;
            }
            catch (Exception e) when (e is InvalidOperationException || e is IOException || e is UnauthorizedAccessException || e is ArgumentException)
            {
                return "Not imported: " + e.Message;
            }
        }


        // ------------------------------------------------------------ VRCFT module

        public void RefreshModules()
        {
            moduleVersion = VrcftModule.InstalledVersion(env.CustomLibs);
            try { others = VrcftModule.OtherEyeModules(env.CustomLibs); } catch (Exception) { others = new List<FoundModule>(); }
            module = env.ReadModule();
        }

        public string ModuleTitle => VrcftModule.StatusText(module, env.NowMs(), moduleVersion).Title;
        public string ModuleDetail => VrcftModule.StatusText(module, env.NowMs(), moduleVersion).Detail;
        public string ModuleButtonText => moduleVersion == null ? "Install" : moduleVersion != DreamAirEyeModuleInfo.Version ? "Update" : "Reinstall";
        public string OtherModulesText => others.Count == 0 ? "" : string.Join(Environment.NewLine, others.Select(VrcftModule.Advice));

        public VrcftInstallResult InstallModule(string vrcftDir, bool vrcftRunning)
        {
            var r = VrcftModule.Install(env.ModuleZip, env.CustomLibs, vrcftDir, vrcftRunning);
            env.Log("VRCFaceTracking module: " + r.Message + (r.Warning.Length > 0 ? " " + r.Warning : ""));
            RefreshModules();
            RaiseAll();
            return r;
        }

        void RaiseAll()
        {
            foreach (var p in new[] { nameof(TypeKey), nameof(TypeName), nameof(EngineText), nameof(Supported), nameof(AutoStart),
                nameof(Running), nameof(StateText), nameof(StateDetail), nameof(TakeoverBusy), nameof(CanReconnect), nameof(FpsText), nameof(InferText), nameof(GazeErrorText), nameof(GateText), nameof(ModelText),
                nameof(CanImport), nameof(ModuleTitle), nameof(ModuleDetail),
                nameof(ModuleButtonText), nameof(OtherModulesText), nameof(SendBrows), nameof(BrowText), nameof(SendPupils), nameof(PupilText), nameof(SendVrcft), nameof(SendEtvr), nameof(EtvrPort) })
                Raise(p);
        }

        public void Dispose()
        {
            if (disposed) return;
            Training.Dispose();
            StopEngine("the app is closing");
            disposed = true;
        }

        // ------------------------------------------------------------ cameras for recording and quick calibration (EyeTraining)

        internal void Log(string text) => env.Log(text);

        /// <summary>The UI thread's context (<see cref="Env.UiContext"/>); null in tests.</summary>
        internal System.Threading.SynchronizationContext UiContext => env.UiContext;

        /// <summary>
        /// The cameras for a recording or quick calibration: the running engine's own (the cameras open once), else new ones,
        /// with an engine without outputs when <paramref name="withEngine"/> (its raw output feeds the quick calibration). Released
        /// on Dispose, on the UI thread.
        /// </summary>
        internal EyeFeed OpenFeed(bool withEngine)
        {
            if (runner is CnnRunner cnn)
            {
                leases++;
                return new EyeFeed(cnn.Left, cnn.Right, cnn.Engine, null, () => leases--);
            }
            StopEngine("a recording or quick calibration uses the cameras");
            var cameras = env.CreateCameras();
            EyeModel model = null; EyeEngine engine = null;
            try
            {
                if (withEngine)
                {
                    model = new EyeModel(typeDir, config.Provider, config.Threads);
                    engine = new EyeEngine(config.Clone(), model, cameras.Left, cameras.Right, EyeCalibration.Load(EyeModels.CalibrationPath(typeDir)), null);
                }
                cameras.Start();
                engine?.Start();
            }
            catch
            {
                engine?.Dispose(); model?.Dispose(); cameras.Dispose();
                throw;
            }
            leases++;
            return new EyeFeed(cameras.Left, cameras.Right, engine, new IDisposable[] { engine, model, cameras }, () => leases--);
        }

        /// <summary>A new calibration (quick calibration) for the running engine, at once.</summary>
        internal void ApplyCalibration(EyeCalibration cal)
        {
            if (runner is CnnRunner cnn) cnn.SetCalibration(cal);
            RaiseAll();
        }

        /// <summary>New manual eyelid points for the running engine, its filters and learned state left as they are (<see cref="EyeEngine.SetManualLids"/>).</summary>
        internal void ApplyManualLids(EyeCalibration.ManualLids manual)
        {
            if (runner is CnnRunner cnn) cnn.Engine.SetManualLids(manual);
        }

        /// <summary>Stops the engine (letting go of its model and cameras), runs <paramref name="whileStopped"/>, then starts it again if it should run.</summary>
        internal void RestartEngine(string reason, Action whileStopped)
        {
            StopEngine(reason);
            whileStopped?.Invoke();
            Poll();
        }

        /// <summary>The running CNN engine's newest output, for the Eye page's gaze view without SteamVR; false while none runs.</summary>
        public bool TryEngineGaze(out EyeOutput output)
        {
            output = default;
            if (!(runner is CnnRunner cnn)) return false;
            output = cnn.Engine.Latest;
            return true;
        }

        // ------------------------------------------------------------ the real runners

        static IEyeRunner CreateRealRunner(EyeRunSpec s) =>
            s.Kind == EyeEngineKind.Cnn ? new CnnRunner(s) : throw new InvalidOperationException("No engine for this headset type.");

        abstract class StreamRunner
        {
            readonly EyeCameras cameras = new EyeChipCameras();
            protected IEyeFrameSource leftSource => cameras.Left;
            protected IEyeFrameSource rightSource => cameras.Right;
            public CameraState LeftState => cameras.LeftState;
            public CameraState RightState => cameras.RightState;
            protected void StartStreams() => cameras.Start();
            protected void DisposeStreams() => cameras.Dispose();
        }

        /// <summary>The CNN of the Dream Air and the Crystal Super: the type's model.onnx (hot reload watches that folder only) and calibration.json.</summary>
        sealed class CnnRunner : StreamRunner, IEyeRunner, IEyeLiveSource
        {
            readonly EyeModel model;
            readonly EyeEngine engine;
            readonly string calibrationPath;
            public CnnRunner(EyeRunSpec s)
            {
                calibrationPath = EyeModels.CalibrationPath(s.TypeDir);
                model = new EyeModel(s.TypeDir, s.Config.Provider, s.Config.Threads);
                // Contract A (shared memory, which the VRCFaceTracking module reads) while Send to VRCFaceTracking is on; ETVR OSC while that is.
                var sinks = EyeEngine.CreateSinks(s.Config, s.TypeKey, false, out _);
                engine = new EyeEngine(s.Config, model, leftSource, rightSource, EyeCalibration.Load(calibrationPath), sinks);
            }
            public void ReloadCalibration() => engine.Calibration = EyeCalibration.Load(calibrationPath);
            public void SetCalibration(EyeCalibration cal) => engine.Calibration = cal.Clone();
            public IEyeFrameSource Left => leftSource;
            public IEyeFrameSource Right => rightSource;
            public EyeEngine Engine => engine;
            public EyeLiveTap Live => engine.Live;
            public void Start() { StartStreams(); engine.Start(); }
            public EyeStatus Status => engine.Status;
            public void Dispose() { engine.Dispose(); model.Dispose(); DisposeStreams(); }
        }
    }
}
