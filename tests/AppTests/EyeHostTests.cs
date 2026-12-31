using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using DreamAirEye.Backend;
using DreamAirEye.Eye;
using DreamAirEye.Vrcft;

// The eye tracking host (EyeHost, design §8–§10): per-headset-type folders and engines, the outputs, the engine's lifecycle
// and log, the camera diagnostics, the VRCFT module install and its status block. Engines and cameras are fakes: no USB, no ORT.
static partial class Program
{
    sealed class FakeRunner : IEyeRunner
    {
        public EyeRunSpec Spec; public bool Started, Disposed;
        public CameraState Left = CameraState.Streaming, Right = CameraState.Streaming;
        public void Start() => Started = true;
        public EyeStatus Status { get; set; } = new EyeStatus { State = EyeState.Streaming };
        public CameraState LeftState => Left;
        public CameraState RightState => Right;
        public void Dispose() => Disposed = true;
    }

    sealed class EyeHostRig
    {
        public string Root, TypeKey = "", CustomLibs, ModelSource;
        public bool Vrcft;
        /// <summary>What the app's camera check says (EyeHost.Env.CameraBlocker); null: the cameras are free.</summary>
        public string Blocked;
        public readonly List<string> Logs = new List<string>();
        public ModuleStatus Module;
        public ulong Now = 1_000_000;
        public readonly List<FakeRunner> Runners = new List<FakeRunner>();
        /// <summary>The cameras handed to each recording or quick calibration: never a real worker.</summary>
        public readonly List<FakeEyeCameras> Cameras = new List<FakeEyeCameras>();
        public readonly UiState Ui = new UiState { EyeAutoStart = true }; // Run the engine on, as a user who turned it on
        public EyeHost Host;

        public EyeHostRig(string name)
        {
            Root = Path.Combine(sandbox, name, "eye"); CustomLibs = Path.Combine(sandbox, name, "CustomLibs"); ModelSource = Path.Combine(sandbox, name, "model-source");
            Directory.CreateDirectory(Root); Directory.CreateDirectory(CustomLibs);
        }

        /// <summary>What the administrator helper answers (null: done), and how often it was asked: never the real Windows prompt.</summary>
        public Func<string> Takeover = () => null;
        public int TakeoverCalls;
        /// <summary>Off in most tests: the real app asks by itself when another program has the cameras (EyeHostAutoTakeover).</summary>
        public bool AutoTakeover;

        public EyeHost Make()
        {
            Host = new EyeHost(new EyeHost.Env
            {
                Root = Root, Ui = Ui, TypeKey = () => TypeKey,
                CameraBlocker = () => Blocked, Log = Logs.Add, UiContext = UiContext,
                CreateRunner = s => { var r = new FakeRunner { Spec = s }; Runners.Add(r); return r; },
                CreateCameras = () => { var c = new FakeEyeCameras(EyeTestJpegs()); Cameras.Add(c); return c; },
                StartTakeover = () => { Interlocked.Increment(ref TakeoverCalls); return Takeover(); },
                AutoTakeover = AutoTakeover,
                CustomLibs = CustomLibs, ModuleZip = ModuleZipPath(),
                ReadModule = () => Module, NowMs = () => Now,
            });
            return Host;
        }
        public FakeRunner Live => Runners.LastOrDefault(r => !r.Disposed);
        /// <summary>The UI thread's context, as AppModel gives it; null: callbacks run inline.</summary>
        public SynchronizationContext UiContext;
    }

    /// <summary>
    /// A stand-in UI thread: posted callbacks run in order on one dedicated thread (as WPF's dispatcher does), so a test can see
    /// that script ends are applied there and not on the thread that finished the script.
    /// </summary>
    sealed class UiThreadContext : SynchronizationContext, IDisposable
    {
        readonly System.Collections.Concurrent.BlockingCollection<Action> queue = new System.Collections.Concurrent.BlockingCollection<Action>();
        readonly Thread thread;
        int pending;
        public int Ran;
        public UiThreadContext()
        {
            thread = new Thread(() => { foreach (var a in queue.GetConsumingEnumerable()) { try { a(); } finally { Ran++; Interlocked.Decrement(ref pending); } } }) { IsBackground = true, Name = "test UI" };
            thread.Start();
        }
        public bool OnThread => Thread.CurrentThread == thread;
        public override void Post(SendOrPostCallback d, object state) { Interlocked.Increment(ref pending); queue.Add(() => d(state)); }
        public override void Send(SendOrPostCallback d, object state) => throw new NotSupportedException();
        /// <summary>Waits until everything posted so far has run (at most 5 s).</summary>
        public bool Drain() { var sw = Stopwatch.StartNew(); while (Volatile.Read(ref pending) > 0 && sw.ElapsedMilliseconds < 5000) Thread.Sleep(5); return Volatile.Read(ref pending) == 0; }
        public void Dispose() => queue.CompleteAdding();
    }

    static string RepoRoot() => Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, @"..\..\..\..\.."));

    /// <summary>The VRCFaceTracking module zip build.ps1 makes (vrcft\DreamAirEyeModule\build-module.ps1).</summary>
    static string ModuleZipPath() => Path.Combine(RepoRoot(), "build", "DreamAirEye-VRCFT.zip");

    static Dictionary<string, string> Hashes(string dir)
    {
        using (var sha = SHA256.Create())
            return Directory.GetFiles(dir, "*", SearchOption.AllDirectories).ToDictionary(f => f.Substring(dir.Length), f => Convert.ToBase64String(sha.ComputeHash(File.ReadAllBytes(f))) + File.GetLastWriteTimeUtc(f).Ticks);
    }

    static void EyeHostPerTypeSwitch()
    {
        var rig = new EyeHostRig("eye-host-switch");
        string dream = Path.Combine(rig.Root, "DreamAir"), crystal = Path.Combine(rig.Root, "CrystalSuper50PPD");
        Directory.CreateDirectory(dream);
        File.WriteAllBytes(Path.Combine(dream, "model.onnx"), new byte[] { 1, 2, 3 });
        File.WriteAllText(Path.Combine(dream, "calibration.json"), "{\"left\":{}}");
        var dc = new EyeConfig { GazeGain = 1.25 }; dc.Save(EyeModels.ConfigPath(dream));
        Directory.CreateDirectory(crystal);
        File.WriteAllText(Path.Combine(crystal, "old-engine.json"), "{\"path\":\"C:\\\\old\\\\Engine\"}"); // left by an older version: ignored

        var host = rig.Make();
        host.Poll();
        Check(host.Kind == EyeEngineKind.None && rig.Runners.Count == 0 && host.StateDetail.Contains("Connect the headset"), "no type yet: no engine, and it says to connect the headset");

        rig.TypeKey = "DreamAir"; host.OnTypeChanged();
        var cnn = rig.Live;
        Check(host.Kind == EyeEngineKind.Cnn && host.Supported && cnn != null && cnn.Started && cnn.Spec.Kind == EyeEngineKind.Cnn && cnn.Spec.TypeDir == dream
              && cnn.Spec.Config.GazeGain == 1.25,
              "Dream Air: the CNN runs from eye\\DreamAir with that type's config (gain 1.25)");
        var dreamBefore = Hashes(dream);

        rig.TypeKey = "CrystalSuper50PPD"; host.OnTypeChanged();
        var crystalCnn = rig.Live;
        Check(cnn.Disposed && crystalCnn != null && crystalCnn != cnn && crystalCnn.Started && host.Kind == EyeEngineKind.Cnn && host.Supported
              && crystalCnn.Spec.Kind == EyeEngineKind.Cnn && crystalCnn.Spec.TypeDir == crystal && crystalCnn.Spec.Config.GazeGain == 1.0 && host.EngineText == "Your own trained model",
              "Crystal Super 50PPD: the Dream Air's CNN stopped (shared memory cleared), the Crystal Super's own runs from eye\\CrystalSuper50PPD with its own config");
        Check(!File.Exists(Path.Combine(crystal, "model.onnx")) && !File.Exists(Path.Combine(crystal, "calibration.json")) && host.CanImport,
              "Crystal Super: no model or calibration carried over from the Dream Air; it can import its own");
        Check(Hashes(dream).SequenceEqual(dreamBefore), "the Dream Air's files are untouched by the switch");

        rig.TypeKey = "DreamAir"; host.OnTypeChanged();
        Check(crystalCnn.Disposed && rig.Live != null && rig.Live.Spec.Kind == EyeEngineKind.Cnn && rig.Live.Spec.TypeDir == dream,
              "back to the Dream Air: its CNN and its folder");
        Check(!File.Exists(Path.Combine(crystal, "config.json")) || EyeConfig.Load(Path.Combine(crystal, "config.json")).GazeGain == 1.0, "the Crystal Super's config never took the Dream Air's values");

        rig.TypeKey = "CrystalLight"; host.OnTypeChanged();
        Check(rig.Live == null && host.Kind == EyeEngineKind.None && host.StateDetail.StartsWith("The Crystal Light has no eye tracker"),
              "a headset with no eye tracker: no engine, a clear message");

        host.Dispose();
        Check(rig.Runners.All(r => r.Disposed), "Dispose stops the engine");
    }

    static void DataFolderMove()
    {
        string root = Path.Combine(Path.GetTempPath(), "dae-data-move-" + Guid.NewGuid().ToString("N"));
        try
        {
            // an earlier version's folder is moved with everything in it
            string old = Path.Combine(root, "a", "DreamAirEye"), now = Path.Combine(root, "a", "PimaxEyeTracker");
            Directory.CreateDirectory(Path.Combine(old, "eye", "DreamAir"));
            File.WriteAllText(Path.Combine(old, "eye", "DreamAir", "model.onnx"), "model");
            Check(Paths.ResolveData(Path.Combine(root, "a")) == now && !Directory.Exists(old) && File.ReadAllText(Path.Combine(now, "eye", "DreamAir", "model.onnx")) == "model",
                  "the old data folder is moved to the new name with its model");
            Check(Paths.ResolveData(Path.Combine(root, "a")) == now, "and the next start finds it there");
            // nothing before: the new name; both there: the new one wins and the old one is left alone
            Check(Paths.ResolveData(Path.Combine(root, "b")) == Path.Combine(root, "b", "PimaxEyeTracker"), "a first install uses the new name");
            Directory.CreateDirectory(Path.Combine(root, "c", "DreamAirEye")); Directory.CreateDirectory(Path.Combine(root, "c", "PimaxEyeTracker"));
            Check(Paths.ResolveData(Path.Combine(root, "c")) == Path.Combine(root, "c", "PimaxEyeTracker") && Directory.Exists(Path.Combine(root, "c", "DreamAirEye")),
                  "both folders: the new one is used, the old one is left alone");
            // a file of the old folder in use: the old folder keeps being used, nothing is lost
            string busy = Path.Combine(root, "d", "DreamAirEye");
            Directory.CreateDirectory(busy);
            string held = Path.Combine(busy, "app.log");
            File.WriteAllText(held, "x");
            using (new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.None))
                Check(Paths.ResolveData(Path.Combine(root, "d")) == busy && Directory.Exists(busy), "the old folder in use: it keeps being used");
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    /// <summary>Reconnect: the engine is stopped and started again with no restart of the app; a declined prompt is asked again afterwards.</summary>
    static void EyeHostReconnect()
    {
        var rig = new EyeHostRig("eye-host-reconnect") { TypeKey = "DreamAir", AutoTakeover = true };
        var host = rig.Make(); host.Poll();
        Check(rig.Runners.Count == 1 && host.CanReconnect, "engine running: Reconnect is offered");
        var first = rig.Runners[0];
        host.Reconnect();
        Check(first.Disposed && rig.Runners.Count == 2 && rig.Runners[1].Started && !rig.Runners[1].Disposed && rig.Logs.Any(l => l.Contains("reconnecting the eye cameras")),
              "Reconnect: the old engine is stopped, a new one is started");
        // a prompt that was declined is asked again after Reconnect, while the other program still holds the cameras
        string need = "Another program is using the eye cameras (Pimax's eye tracking or another eye tracker). The app closes it while it runs, and Pimax's eye tracking comes back when the app closes: answer the Windows administrator prompt.";
        rig.Takeover = () => "The administrator prompt was declined.";
        rig.Live.Status = new EyeStatus { State = EyeState.WaitingForStream, LeftStreamError = need };
        host.Poll();
        LiveUntil(() => rig.TakeoverCalls == 1 && !host.TakeoverBusy);
        for (int i = 0; i < 3; i++) host.Poll();
        Thread.Sleep(100);
        Check(rig.TakeoverCalls == 1 && host.CanReconnect, "declined once, not asked again by polling; Reconnect is still offered");
        host.Reconnect();
        rig.Live.Status = new EyeStatus { State = EyeState.WaitingForStream, LeftStreamError = need };
        host.Poll();
        LiveUntil(() => rig.TakeoverCalls == 2 && !host.TakeoverBusy);
        Check(rig.TakeoverCalls == 2 && rig.Runners.Count == 3, "after Reconnect the prompt is asked again (a third engine start, no more)");
        // not while the engine is off
        host.AutoStart = false;
        Check(!host.CanReconnect, "engine switched off: no Reconnect");
        int before = rig.Runners.Count;
        host.Reconnect();
        Check(rig.Runners.Count == before, "Reconnect with the engine off starts nothing");
        host.Dispose();
    }

    /// <summary>Another program has the cameras: the app asks to take them over by itself, once per spell, not again after a declined prompt.</summary>
    static void EyeHostAutoTakeover()
    {
        var rig = new EyeHostRig("eye-host-auto-takeover") { TypeKey = "DreamAir", AutoTakeover = true };
        var host = rig.Make(); host.Poll();
        var live = rig.Live;
        string need = "Another program is using the eye cameras (Pimax's eye tracking or Broken Eye). The app closes it while it runs, and Pimax's eye tracking comes back when the app closes: answer the Windows administrator prompt.";
        Check(rig.TakeoverCalls == 0, "cameras fine: nothing is asked");
        rig.Takeover = () => "The administrator prompt was declined.";
        live.Status = new EyeStatus { State = EyeState.WaitingForStream, LeftStreamError = need };
        host.Poll();
        LiveUntil(() => rig.TakeoverCalls == 1 && !host.TakeoverBusy);
        Check(rig.TakeoverCalls == 1 && rig.Logs.Any(l => l.Contains("Windows administrator prompt")), "another program has the cameras: the prompt is asked for by itself");
        for (int i = 0; i < 5; i++) host.Poll();
        Thread.Sleep(100);
        Check(rig.TakeoverCalls == 1 && host.StateDetail.Contains(PimaxTakeover.Marker), "declined: not asked again every poll; the advice stays");
        host.Reconnect();
        live = rig.Live;
        live.Status = new EyeStatus { State = EyeState.WaitingForStream, LeftStreamError = need };
        host.Poll();
        LiveUntil(() => rig.TakeoverCalls == 2 && !host.TakeoverBusy);
        Check(rig.TakeoverCalls == 2, "Reconnect asks again");
        // the cameras come back, then another program takes them again: a new spell, asked once more
        live.Status = new EyeStatus { State = EyeState.Streaming };
        host.Poll();
        rig.Takeover = () => null;
        live.Status = new EyeStatus { State = EyeState.WaitingForStream, LeftStreamError = need };
        host.Poll();
        LiveUntil(() => rig.TakeoverCalls == 3 && !host.TakeoverBusy);
        Check(rig.TakeoverCalls == 3, "a new spell after the cameras were back: asked again");
        // another camera problem is not ours to take over
        live.Status = new EyeStatus { State = EyeState.Streaming };
        host.Poll();
        live.Status = new EyeStatus { State = EyeState.WaitingForStream, LeftStreamError = "Eye cameras busy. Close any other program that is using the eye cameras." };
        host.Poll(); Thread.Sleep(100);
        Check(rig.TakeoverCalls == 3 && !host.StateDetail.Contains(PimaxTakeover.Marker), "another camera problem: no prompt");
        host.Dispose();
    }

    static void PimaxTakeoverMessages()
    {
        Check(PimaxTakeover.Needed("Another program is using the eye cameras (Pimax's eye tracking or Broken Eye). The app closes it while it runs, and Pimax's eye tracking comes back when the app closes: answer the Windows administrator prompt.")
              && PimaxTakeover.Needed("Pimax's eye tracking was left switched off by an earlier session. The app puts it back: answer the Windows administrator prompt.")
              && !PimaxTakeover.Needed("Eye cameras busy. Close any other program that is using the eye cameras.") && !PimaxTakeover.Needed(null) && !PimaxTakeover.Needed(""),
              "the worker's two helper messages are recognised, its other messages are not");
        Check(PimaxTakeover.Start(Path.Combine(Path.GetTempPath(), "no-such-worker-" + Guid.NewGuid().ToString("N") + ".exe")).Contains("could not start"),
              "a worker that is not there: the helper says it could not start (and no prompt is shown)");
    }

    static void EyeHostHeadsetTypes()
    {
        // Every type with eye cameras (XR5: Dream Air SE, Crystal Super 8K OLED; VR4: Crystal Super QLED, Crystal): the user's own model,
        // the EyeChip cameras read directly.
        foreach (var key in new[] { "DreamAirSE", "CrystalSuperOLED", "CrystalSuperQLED", "Crystal", "PimaxVR4" })
        {
            var rig = new EyeHostRig("eye-host-type-" + key) { TypeKey = key };
            var host = rig.Make(); host.Poll();
            Check(host.Kind == EyeEngineKind.Cnn && host.Supported && rig.Live != null && rig.Live.Started
                  && host.TypeName == HeadsetInfo.TypeName(key) && host.EngineText == "Your own trained model" && host.TypeDir == Path.Combine(rig.Root, key),
                  key + ": the CNN reads the EyeChip cameras, from its own folder eye\\" + key);
            Check(host.CanImport && host.Training.Available, key + ": it can record, train and import a model like any other type");
            host.Dispose();
        }
        // No eye tracker: nothing to run, and the page says so.
        var light = new EyeHostRig("eye-host-type-light") { TypeKey = "CrystalLight" };
        var lh = light.Make(); lh.Poll();
        Check(lh.Kind == EyeEngineKind.None && !lh.Supported && light.Live == null && lh.EngineText.Contains("no eye tracker") && !lh.CanImport && !lh.Training.Available,
              "Crystal Light: no engine, no recording or training, and the Headset row says why: \"" + lh.EngineText + "\"");
        lh.Dispose();
    }

    static void EyeHostCameraBlockAndOutputs()
    {
        var rig = new EyeHostRig("eye-host-source") { TypeKey = "DreamAir" };
        string dream = Path.Combine(rig.Root, "DreamAir");
        var host = rig.Make(); host.Poll();
        Check(rig.Live != null && rig.Live.Started && rig.Logs.Any(l => l.Contains("reading the EyeChip cameras directly")),
              "a new Dream Air reads the EyeChip cameras itself: the engine starts at once, logged");

        // The app's camera check (no headset with eye cameras plugged in): the engine lets go and says so.
        rig.Blocked = "No Pimax headset with eye tracking is plugged in.";
        host.Poll();
        Check(rig.Live == null && host.StateDetail == rig.Blocked && host.StateText == "Stopped", "blocked: stopped, the reason shown as it is");
        rig.Blocked = null; host.Poll();
        Check(rig.Live != null, "free again: started by itself");

        // Outputs: saved, and the running engine restarted on them (it makes its outputs at its start).
        var before = rig.Live;
        Check(host.SendVrcft && !host.SendEtvr && host.EtvrPort == 8889, "outputs by default: VRCFaceTracking on, EyeTrackVR OSC off on 8889");
        host.SendEtvr = true;
        Check(before.Disposed && rig.Live != null && rig.Live != before && rig.Live.Spec.Config.SendEtvr && EyeConfig.Load(EyeModels.ConfigPath(dream)).SendEtvr,
              "EyeTrackVR OSC on: saved, the engine restarted with it");
        host.EtvrPortText = "9000";
        Check(host.EtvrPort == 9000 && rig.Live.Spec.Config.EtvrPort == 9000, "a new port: saved and applied");
        int runners = rig.Runners.Count;
        host.EtvrPortText = "80"; host.EtvrPortText = "x";
        Check(host.EtvrPort == 9000 && rig.Runners.Count == runners, "a port below 1024 or not a number is refused; nothing restarts");
        host.SendVrcft = false;
        Check(!rig.Live.Spec.Config.SendVrcft && !EyeConfig.Load(EyeModels.ConfigPath(dream)).SendVrcft, "VRCFaceTracking off: saved and applied");
        host.IpdText = "66.5";
        Check(host.Config.IpdMm == 66.5 && EyeConfig.Load(EyeModels.ConfigPath(dream)).IpdMm == 66.5, "the IPD without SteamVR is saved in config.json");
        host.IpdText = "120";
        Check(host.Config.IpdMm == 66.5, "an IPD outside 50–80 mm is refused");
        host.Dispose();

        // Only the contract A block the app's own module reads; never the app's.
        Check(EyeShm.DefaultName == @"Local\DreamAirEye1" && EyeShmLayout.Name == EyeShm.DefaultName && ModuleStatusLayout.Name == @"Local\DreamAirEyeModule1",
              "shared memory: Local\\DreamAirEye1 (engine to module) and Local\\DreamAirEyeModule1 (module to app), not the app's names");
    }

    /// <summary>The live gaze plot from the engine's output.</summary>
    static void GazeViewFeed()
    {
        var o = new EyeOutput { GazeValid = true, PresentL = true, PresentR = true, LeftYaw = 10, RightYaw = 10, LeftPitch = -5, RightPitch = -5, Frame = 3 };
        Check(DreamAirEye.Views.GazeView.TryPlot(o, out float px, out float py) && Math.Abs(px - Math.Tan(10 * Math.PI / 180)) < 1e-4 && py < 0,
              "the engine's gaze plots: 10° right is right, looking down is down");
        o.PresentR = false; o.LeftYaw = -20;
        Check(DreamAirEye.Views.GazeView.TryPlot(o, out px, out _) && px < -.3, "one eye present: that eye's gaze");
        o.GazeValid = false;
        Check(!DreamAirEye.Views.GazeView.TryPlot(o, out _, out _), "gaze not valid: nothing plotted");
        o.GazeValid = true; o.PresentL = false;
        Check(!DreamAirEye.Views.GazeView.TryPlot(o, out _, out _), "no eye present: nothing plotted");
    }

    /// <summary>A camera source and stream addresses saved by an older version are ignored: the engine reads the EyeChip cameras directly.</summary>
    static void EyeHostOldSourceRunsDirect()
    {
        var rig = new EyeHostRig("eye-host-old-source") { TypeKey = "DreamAir" };
        string dream = Path.Combine(rig.Root, "DreamAir");
        Directory.CreateDirectory(dream);
        File.WriteAllText(EyeModels.ConfigPath(dream),
            "{\"engine\":\"cnn\",\"source\":\"sranibro\",\"stream\":{\"left_url\":\"http://127.0.0.1:5556/left.mjpg\",\"right_url\":\"http://127.0.0.1:5556/right.mjpg\",\"timeout_s\":5.0},\"live\":{\"gaze_gain\":1.5}}");
        var host = rig.Make();
        Check(host.Config.GazeGain == 1.5 && host.Config.Engine == "cnn", "an older config.json loads: its own keys read, the removed ones ignored");
        host.Poll();
        var live = rig.Live;
        Check(live != null && live.Started && host.StateDetail == "" && host.StateText != "Stopped",
              "an older saved camera source: the engine runs, with no blocker message");
        Check(rig.Logs.Any(l => l.StartsWith("Eye tracking engine started") && l.Contains("reading the EyeChip cameras directly")), "it reads the EyeChip cameras directly (the log says so)");
        host.Config.Save(EyeModels.ConfigPath(dream));
        Check(EyeConfig.Load(EyeModels.ConfigPath(dream)).GazeGain == 1.5, "saved again, the config still loads");
        host.Dispose();

        // old ui-state.json: fields that no longer exist are ignored, the rest kept
        string state = Path.Combine(Paths.Data, "ui-state.json"); string before = File.Exists(state) ? File.ReadAllText(state) : null;
        try
        {
            Directory.CreateDirectory(Paths.Data);
            File.WriteAllText(state, "{\"OldAutoStart\":false,\"OldPath\":\"C:\\\\Old\\\\Old.exe\",\"EyeAutoStart\":false}");
            var ui = UiState.Load();
            Check(!ui.EyeAutoStart, "an older ui-state.json with removed fields loads, and the rest is read");
            ui.Save();
            Check(!File.ReadAllText(state).Contains("OldPath"), "ui-state.json no longer has the removed fields once saved");
        }
        finally { if (before != null) File.WriteAllText(state, before); else File.Delete(state); }
    }

    static void EyeHostLifecycleLog()
    {
        var rig = new EyeHostRig("eye-host-log") { TypeKey = "DreamAir" };
        string dream = Path.Combine(rig.Root, "DreamAir");
        Directory.CreateDirectory(dream);
        File.WriteAllBytes(Path.Combine(dream, "model.onnx"), new byte[1234]);
        var host = rig.Make(); host.Poll();
        var r = rig.Live;
        Check(r != null && rig.Logs.Any(l => l.StartsWith("Eye tracking engine started") && l.Contains("reading the EyeChip cameras directly")),
              "no SteamVR or VRCFaceTracking: the Dream Air's engine starts by itself, logged with why");
        Check(rig.Logs.Count(l => l.Contains("left camera stream streaming")) == 1 && rig.Logs.Count(l => l.Contains("right camera stream streaming")) == 1
              && rig.Logs.Count(l => l.Contains("model loaded") && l.Contains("model.onnx") && l.Contains("1,234 bytes")) == 1,
              "at the start: both streams and the model loaded (its file and size) logged once each");
        r.Left = CameraState.Error; r.Right = CameraState.Connecting;
        host.Poll(); host.Poll();
        Check(rig.Logs.Count(l => l.Contains("left camera stream failed, retrying")) == 1 && rig.Logs.Count(l => l.Contains("right camera stream")) == 1,
              "a failed stream is logged once; a stream connecting is not logged");
        r.Left = CameraState.Streaming; r.Right = CameraState.Streaming; host.Poll(); host.Poll();
        Check(rig.Logs.Count(l => l.Contains("left camera stream streaming")) == 2 && rig.Logs.Count(l => l.Contains("right camera stream")) == 1 && !rig.Logs.Any(l => l.Contains("sending")),
              "the failed stream streaming again: logged once; no output yet, so nothing sent");
        r.Status = new EyeStatus { State = EyeState.Tracking, Frames = 7 }; host.Poll(); host.Poll();
        Check(rig.Logs.Count(l => l == "Eye tracking engine: sending gaze (frame 7).") == 1, "the first output after the start is logged once, with its frame");
        int before = rig.Logs.Count;
        rig.Now += EyeHost.StallMs - 1; host.Poll();
        Check(rig.Logs.Count == before, "no new frame for less than 10 s: nothing logged");
        rig.Now += 2; host.Poll(); host.Poll();
        Check(rig.Logs.Count(l => l.Contains("no frames processed for 10 s")) == 1, "no new frame for 10 s while both streams deliver: one warning");
        r.Status = new EyeStatus { State = EyeState.Tracking, Frames = 8 }; host.Poll();
        Check(rig.Logs.Count(l => l.Contains("processing frames again")) == 1, "frames again after the warning: logged once");
        r.Status = new EyeStatus { State = EyeState.NoModel, LastError = "model.onnx failed to load" }; host.Poll();
        Check(rig.Logs.Count(l => l.Contains("no model") && l.Contains("failed to load")) == 1, "a model that failed is logged with the engine's error");
        host.AutoStart = false;
        Check(rig.Live == null && r.Disposed && rig.Logs.Any(l => l.StartsWith("Eye tracking engine stopped: turned off")),
              "Run the engine turned off: the engine stops, logged with why");
        host.AutoStart = true;
        Check(rig.Live != null && rig.Logs.Count(l => l.StartsWith("Eye tracking engine started")) == 2, "turned on again: started again");
        host.Dispose();
    }

    /// <summary>The Dream Air's engine opens the EyeChip cameras itself, so nothing else has to run; it says why a camera fails.</summary>
    static void EyeHostDirectCameras()
    {
        var rig = new EyeHostRig("eye-host-direct") { TypeKey = "DreamAir", Vrcft = false };
        string dream = Path.Combine(rig.Root, "DreamAir");
        Directory.CreateDirectory(dream);
        var host = rig.Make();
        host.Poll();
        var live = rig.Live;
        Check(live != null && live.Started, "Dream Air: the engine runs with no SteamVR, no game and no VRCFaceTracking");
        Check(rig.Logs.Any(l => l.Contains("reading the EyeChip cameras directly")), "the log says the cameras are read directly");

        live.Status = new EyeStatus { State = EyeState.WaitingForStream, LeftStreamError = "Eye cameras busy. Close any other program." };
        live.Left = CameraState.Error;
        host.Poll();
        Check(host.StateDetail == "Eye cameras busy. Close any other program.", "a busy camera shows the camera's own message");
        Check(rig.Logs.Any(l => l.Contains("left camera stream failed, retrying. Eye cameras busy. Close any other program.")), "and logs it once with that message");
        // Pimax's eye runtime holds the cameras: the worker's message comes before a missing model, and the button asks the helper
        string need = "Another program is using the eye cameras (Pimax's eye tracking or Broken Eye). The app closes it while it runs, and Pimax's eye tracking comes back when the app closes: answer the Windows administrator prompt.";
        live.Status = new EyeStatus { State = EyeState.NoModel, LeftStreamError = need };
        host.Poll();
        Check(PimaxTakeover.Needed(host.StateDetail) && host.StateDetail == need, "Pimax's runtime holds the cameras: the worker's message comes before the missing model");
        host.Reconnect(); live = rig.Live;
        live.Status = new EyeStatus { State = EyeState.NoModel, LeftStreamError = need };
        host.Poll();
        LiveUntil(() => rig.TakeoverCalls == 1 && !host.TakeoverBusy);
        Check(rig.TakeoverCalls == 1 && rig.Logs.Any(l => l.Contains("Pimax's eye tracking is stopped while the app runs")), "Reconnect asks the helper once and logs that Pimax's runtime is stopped");
        rig.Takeover = () => "The administrator prompt was declined.";
        host.Reconnect(); live = rig.Live;
        live.Status = new EyeStatus { State = EyeState.NoModel, LeftStreamError = need };
        host.Poll();
        LiveUntil(() => rig.TakeoverCalls == 2 && !host.TakeoverBusy);
        host.Poll();
        Check(host.StateDetail.StartsWith("The administrator prompt was declined.") && host.StateDetail.EndsWith(need) && PimaxTakeover.Needed(host.StateDetail)
              && rig.Logs.Any(l => l.Contains("could not take the eye cameras over") && l.Contains("declined")), "declined: the reason is shown with the message and logged");
        rig.Takeover = () => null;
        live.Status = new EyeStatus { State = EyeState.NoModel, LeftStreamError = "Eye cameras busy. Close any other program." };
        host.Poll();
        Check(!PimaxTakeover.Needed(host.StateDetail) && host.StateDetail.StartsWith("No model.onnx"), "another camera problem: no advice, and the missing model is said as before");
        live.Status = new EyeStatus { State = EyeState.WaitingForStream, LeftStreamError = "Eye cameras busy. Close any other program." };
        host.Poll();
        live.Status = new EyeStatus { State = EyeState.Streaming };
        live.Left = CameraState.Streaming;
        host.Poll();
        Check(host.StateDetail == "", "both cameras delivering: nothing to say");

        host.AutoStart = false;
        Check(live.Disposed && rig.Live == null && host.StateDetail == "Off.", "Run the engine off: the cameras are let go");
        host.AutoStart = true;
        Check(rig.Live != null && rig.Live.Started, "and back on: it starts again, still without SteamVR");

        host.Dispose();
    }

    /// <summary>The camera worker's pipe: eye byte, the worker's Stopwatch ticks, 200 × 200 raw pixels.</summary>
    sealed class TrickleStream : MemoryStream
    {
        public TrickleStream(byte[] data) : base(data) { }
        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(count, 7));
    }

    static void EyeChipFramePipe()
    {
        long ticks = Stopwatch.GetTimestamp();
        var l = new byte[40000]; var r = new byte[40000];
        for (int i = 0; i < l.Length; i++) { l[i] = (byte)(i * 7); r[i] = (byte)(255 - (i % 251)); }
        var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms, System.Text.Encoding.UTF8, true))
        {
            w.Write((byte)0); w.Write(ticks); w.Write(l);
            w.Write((byte)1); w.Write(ticks + Stopwatch.Frequency / 100); w.Write(r);
            w.Write((byte)0); w.Write(ticks); w.Write(new byte[100]); // cut off
        }
        var cams = new EyeChipCameras();
        int leftEvents = 0, rightEvents = 0;
        cams.Left.FrameArrived += () => leftEvents++;
        cams.Right.FrameArrived += () => rightEvents++;
        var input = new BinaryReader(new TrickleStream(ms.ToArray()));
        Check(cams.Left.Latest() == null && cams.Left.Seq == -1 && !cams.Left.Connected, "before the first frame: no frame, no sequence, not connected");
        Check(cams.ReadFrame(input) && cams.ReadFrame(input), "two frames come out whole of reads of at most 7 bytes");
        var lf = cams.Left.Latest(); var rf = cams.Right.Latest();
        Check(lf != null && rf != null && lf.Width == 200 && lf.Height == 200 && lf.Seq == 1 && rf.Seq == 1 && leftEvents == 1 && rightEvents == 1,
              "eye 0 is the left camera, eye 1 the right, each with its own sequence and one FrameArrived");
        Check(lf.Pixels.SequenceEqual(l) && rf.Pixels.SequenceEqual(r), "the pixels are the camera's, unrotated and unmirrored");
        Check(Math.Abs(lf.T - ticks / (double)Stopwatch.Frequency) < 1e-9 && Math.Abs(rf.T - lf.T - 0.01) < 1e-6,
              "the worker's clock is the engine's (Stopwatch seconds), so frame ages are right across the process boundary");
        Check(cams.Left.Connected && cams.LeftState == CameraState.Streaming && cams.Left.Error == null, "a fresh frame: streaming, no error");
        bool cut = false;
        try { cams.ReadFrame(input); } catch (EndOfStreamException) { cut = true; }
        Check(cut, "a frame cut short is an error, not a short frame");
        bool bad = false;
        try { cams.ReadFrame(new BinaryReader(new MemoryStream(new byte[] { 2 }))); } catch (InvalidDataException) { bad = true; }
        Check(bad && !cams.ReadFrame(new BinaryReader(new MemoryStream(new byte[0]))), "an unknown camera is an error; the end of the pipe is a plain end");
        cams.Dispose();
        cams.Dispose();
    }

    static void EyeHostModelImport()
    {
        var rig = new EyeHostRig("eye-host-import") { TypeKey = "DreamAir" };
        Directory.CreateDirectory(rig.ModelSource);
        File.WriteAllBytes(Path.Combine(rig.ModelSource, "model.onnx"), new byte[] { 9, 9 });
        File.WriteAllText(Path.Combine(rig.ModelSource, "model_meta.json"), "{}");
        File.WriteAllText(Path.Combine(rig.ModelSource, "calibration.json"), "{}");
        File.WriteAllText(Path.Combine(rig.ModelSource, "other.txt"), "x");
        var host = rig.Make();
        string msg = host.ImportModel(rig.ModelSource);
        string dir = Path.Combine(rig.Root, "DreamAir");
        Check(msg.StartsWith("Imported") && EyeModels.ImportFiles.All(f => File.Exists(Path.Combine(dir, f))) && !File.Exists(Path.Combine(dir, "other.txt"))
              && File.ReadAllBytes(Path.Combine(dir, "model.onnx")).SequenceEqual(new byte[] { 9, 9 }), "import copies model.onnx, model_meta.json and calibration.json only");
        Check(File.Exists(Path.Combine(rig.ModelSource, "model.onnx")), "the source folder is left as it was");
        Check(host.ImportModel(Path.Combine(rig.Root, "nothing")).StartsWith("Not imported: No model.onnx"), "a folder without model.onnx is refused");
        host.Dispose();
        var xr = new EyeHostRig("eye-host-import-xr") { TypeKey = "CrystalSuper57PPD" };
        var h2 = xr.Make();
        Check(h2.CanImport && !File.Exists(Path.Combine(xr.Root, "CrystalSuper57PPD", "model.onnx")), "a Crystal Super imports a model of its own from a folder");
        var other = new EyeHostRig("eye-host-import-other") { TypeKey = "CrystalLight" }.Make();
        Check(!other.CanImport && other.ImportModel(rig.ModelSource).StartsWith("Models are for the engine"), "a type without an engine cannot import a model");
        other.Dispose();
        h2.Dispose();
    }

    static void EyeHostVrcftInstall()
    {
        string root = Path.Combine(sandbox, "vrcft-install"), libs = Path.Combine(root, "CustomLibs"), vrcft = Path.Combine(root, "VRCFaceTracking");
        Directory.CreateDirectory(libs); Directory.CreateDirectory(vrcft);
        File.WriteAllBytes(Path.Combine(vrcft, "VRCFaceTracking.Core.dll"), new byte[8]);
        string zip = ModuleZipPath();
        string other = Path.Combine(libs, "4d4b786f-e496-4df9-9421-dae811edff06");
        Directory.CreateDirectory(other);
        File.WriteAllText(Path.Combine(other, "module.json"), "{\"ModuleName\":\"EyeTrackVR\",\"DllFileName\":\"EyeTrackVR.dll\"}");
        File.WriteAllBytes(Path.Combine(other, "EyeTrackVR.dll"), new byte[] { 7 });
        var otherBefore = Hashes(other);

        File.WriteAllText(Path.Combine(vrcft, "VRCFaceTracking.runtimeconfig.json"), "{\"runtimeOptions\":{\"tfm\":\"net9.0\"}}");
        var r = VrcftModule.Install(zip, libs, vrcft, false);
        Check(!r.Ok && r.Message.Contains("net9.0") && r.Message.Contains(DreamAirEyeModuleInfo.Tfm) && !Directory.Exists(VrcftModule.ModuleDir(libs)),
              "VRCFT on net9.0: refused with both versions named, nothing written");
        File.Delete(Path.Combine(vrcft, "VRCFaceTracking.runtimeconfig.json"));
        File.WriteAllText(Path.Combine(vrcft, "VRCFaceTracking.deps.json"), "{\"runtimeTarget\":{\"name\":\".NETCoreApp,Version=v10.0/win-x64\"}}");
        Check(VrcftModule.ReadTfm(vrcft) == "net10.0", "the TFM is read from deps.json as well");
        Check(!VrcftModule.Install(zip, libs, null, false).Ok, "VRCFT not found: refused");

        r = VrcftModule.Install(zip, libs, vrcft, true);
        string dir = VrcftModule.ModuleDir(libs);
        Check(r.Ok && File.Exists(Path.Combine(dir, "module.json")) && File.Exists(Path.Combine(dir, DreamAirEyeModuleInfo.DllFileName)) && r.Warning.Contains("Restart"),
              "matching TFM: unpacked into CustomLibs\\<ModuleId>, with a restart warning while VRCFT runs");
        Check(VrcftModule.InstalledVersion(libs) == DreamAirEyeModuleInfo.Version, "the installed version is read back");
        // Another eye module may be installed: it takes the eye slot.
        Check(r.OtherEyeModules.Any(m => m.Kind == ModuleConflicts.EyeTrackVR) && Hashes(other).SequenceEqual(otherBefore), "another eye module is listed with advice and left untouched");
        Check(VrcftModule.Advice(r.OtherEyeModules.First(m => m.Kind == ModuleConflicts.EyeTrackVR)).Contains("Remove it in VRCFaceTracking"), "advice says to remove it");

        // VRCFaceTracking 5.x runs on net7.0: it gets the module built for net7.0, shipped beside the main zip as <name>.net7.0.zip.
        string zips = Path.Combine(root, "zips"); Directory.CreateDirectory(zips);
        string mainZip = Path.Combine(zips, "DreamAirEye-VRCFT.zip"), legacyZip = VrcftModule.LegacyZip(mainZip, "net7.0");
        Check(Path.GetFileName(legacyZip) == "DreamAirEye-VRCFT.net7.0.zip", "the legacy zip is named <name>.<tfm>.zip");
        WriteModuleZip(mainZip, 1); 
        string libs7 = Path.Combine(root, "CustomLibs7"); Directory.CreateDirectory(libs7);
        File.WriteAllText(Path.Combine(vrcft, "VRCFaceTracking.deps.json"), "{\"runtimeTarget\":{\"name\":\".NETCoreApp,Version=v7.0\"}}");
        r = VrcftModule.Install(mainZip, libs7, vrcft, false);
        Check(!r.Ok && r.Message.Contains("net7.0") && !Directory.Exists(VrcftModule.ModuleDir(libs7)), "net7.0 VRCFT without a net7.0 zip: refused, nothing written");
        WriteModuleZip(legacyZip, 7);
        r = VrcftModule.Install(mainZip, libs7, vrcft, false);
        Check(r.Ok && File.ReadAllBytes(Path.Combine(VrcftModule.ModuleDir(libs7), DreamAirEyeModuleInfo.DllFileName)).SequenceEqual(new byte[] { 7 }),
              "net7.0 VRCFT: the net7.0 module is installed, not the main one");
    }

    static void WriteModuleZip(string path, byte dllByte)
    {
        if (File.Exists(path)) File.Delete(path);
        using (var z = System.IO.Compression.ZipFile.Open(path, System.IO.Compression.ZipArchiveMode.Create))
        {
            using (var w = new StreamWriter(z.CreateEntry("module.json").Open())) w.Write("{\"ModuleId\":\"" + DreamAirEyeModuleInfo.ModuleId + "\",\"Version\":\"" + DreamAirEyeModuleInfo.Version + "\",\"DllFileName\":\"" + DreamAirEyeModuleInfo.DllFileName + "\"}");
            using (var s = z.CreateEntry(DreamAirEyeModuleInfo.DllFileName).Open()) s.WriteByte(dllByte);
        }
    }

    static void EyeHostModuleStatus()
    {
        string name = @"Local\DreamAirEyeModuleTest-" + Guid.NewGuid().ToString("N");
        Check(ModuleStatusLayout.TryRead(name) == null, "no block: null");
        using (var w = new ModuleStatusWriter(name))
        {
            var rig = new EyeHostRig("eye-host-module");
            var host = rig.Make();
            ulong now = Clock.TickMs();
            var s = new ModuleStatus { Pid = 42, State = ModuleState.Receiving, HeartbeatMs = now, FramesRead = 1234, Claims = ModuleClaims.Eye | ModuleClaims.UsingEye };
            s.SetVersion(DreamAirEyeModuleInfo.Version);
            w.Write(s);
            rig.Module = ModuleStatusLayout.TryRead(name); rig.Now = now + 100; host.Poll();
            Check(rig.Module != null && rig.Module.FramesRead == 1234 && host.ModuleTitle == "Connected", "a receiving module reads back as connected");
            s.State = ModuleState.WaitingForApp; w.Write(s);
            rig.Module = ModuleStatusLayout.TryRead(name); host.Poll();
            Check(host.ModuleTitle == "Waiting", "waiting for the app");
            s.State = ModuleState.EyeSlotTaken; s.Conflicts = ModuleConflicts.EyeTrackVR | ModuleConflicts.BaballoniaEyes; w.Write(s);
            rig.Module = ModuleStatusLayout.TryRead(name); host.Poll();
            Check(host.ModuleTitle == "Conflict" && host.ModuleDetail.Contains("EyeTrackVR") && host.ModuleDetail.Contains("Baballonia"), "eye slot taken: conflict, naming the other modules");
            rig.Now = now + (ulong)ModuleStatusLayout.GoneAfterMs + 1000; host.Poll();
            Check(host.ModuleTitle == "Stale", "no heartbeat for over 2 s: stale");
            rig.Module = null; host.Poll();
            Check(host.ModuleTitle == "Not installed" && host.ModuleButtonText == "Install", "no block and not installed: Install");
            host.Dispose();
        }
    }

    /// <summary>The section as the Eye page holds it: in a vertical scroller (the page scrolls; only sideways cuts count).</summary>
    static System.Windows.FrameworkElement Scrolling(System.Windows.FrameworkElement e) =>
        new System.Windows.Controls.ScrollViewer { Content = e, VerticalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Disabled };
}
