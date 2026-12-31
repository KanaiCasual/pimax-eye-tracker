using System;
using System.Collections.Generic;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using DreamAirEye.Backend;
using DreamAirEye.Eye;
using DreamAirEye.Views;

// Send eyebrows (the Eye page's Outputs switch, config.json live.brow_gain): saved with the config's other keys kept, handed to the
// running engine at once (contract A carries the brows or not from the next frames, the engine and its filters untouched), the
// model's eyebrow error in the row's description, and the live view's Brow up / Brow down bars, shown dimmed while not sent.
static partial class Program
{
    /// <summary>A model that sees an eye with its brows raised (brow_up 0.8, brow_down 0.1).</summary>
    sealed class BrowModel : IEyeModel
    {
        public const float Up = .8f, Down = .1f;
        public bool Ready => true;
        public int Size => 112;
        public EyeInputSpec Input => EyeInputSpec.WholeFrame(112);
        public float GazeScaleDeg => 20;
        public double GazeErrDeg => 2;
        public EyeRaw[] Predict(GrayFrame left, GrayFrame right, EyeSlipOffset offsetL = default, EyeSlipOffset offsetR = default)
        {
            EyeRaw E(GrayFrame f) => f == null ? default : new EyeRaw { Present = true, YawDeg = 4, PitchDeg = -2, LogVar = -5, Open = .9f, BrowUp = Up, BrowDown = Down };
            return new[] { E(left), E(right) };
        }
    }

    /// <summary>As the app's CnnRunner: one engine whose post-processing and contract A block (a test mapping) share the config it is started with.</summary>
    sealed class BrowRunner : IEyeRunner, IEyeLiveSource
    {
        public readonly EyeRunSpec Spec;
        public readonly LiveFrames L = new LiveFrames(), R = new LiveFrames();
        public readonly CaptureSink Sink = new CaptureSink();
        public readonly EyeEngine Engine;
        public readonly string ShmName = "Local\\DreamAirEyeTest_" + Guid.NewGuid().ToString("N");
        public bool Disposed;
        public BrowRunner(EyeRunSpec s)
        {
            Spec = s;
            Engine = new EyeEngine(s.Config, new BrowModel(), L, R, new EyeCalibration(), new IEyeSink[] { Sink, new EyeShm(s.TypeKey, 1, s.Config, ShmName) });
        }
        public void Start() => Engine.Start();
        public EyeStatus Status => Engine.Status;
        public CameraState LeftState => CameraState.Streaming;
        public CameraState RightState => CameraState.Streaming;
        public EyeLiveTap Live => Engine.Live;
        public void Dispose() { Disposed = true; Engine.Dispose(); }
    }

    /// <summary>A Dream Air host (as EyeHostRig.Make) whose engine is a <see cref="BrowRunner"/>; polled once, so it runs.</summary>
    static EyeHost BrowHost(EyeHostRig rig, List<BrowRunner> runners)
    {
        var host = rig.Host = new EyeHost(new EyeHost.Env
        {
            Root = rig.Root, Ui = rig.Ui, TypeKey = () => rig.TypeKey,
            Log = rig.Logs.Add, CreateRunner = s => { var r = new BrowRunner(s); runners.Add(r); return r; },
            CustomLibs = rig.CustomLibs, ModuleZip = ModuleZipPath(),
            ReadModule = () => null, NowMs = () => rig.Now,
        });
        host.Poll();
        return host;
    }

    /// <summary>Frames for both eyes every 10 ms on a thread of its own until disposed.</summary>
    sealed class BrowPump : IDisposable
    {
        readonly Thread thread;
        volatile bool stop;
        public BrowPump(BrowRunner r)
        {
            thread = new Thread(() => { while (!stop) { r.L.Push(); Thread.Sleep(1); r.R.Push(); Thread.Sleep(9); } }) { IsBackground = true, Name = "brow frames" };
            thread.Start();
        }
        public void Dispose() { stop = true; thread.Join(1000); }
    }

    static Dictionary<string, object> BrowJson(string path) => (Dictionary<string, object>)new JavaScriptSerializer().DeserializeObject(File.ReadAllText(path));

    static void EyeBrowSwitch()
    {
        var rig = new EyeHostRig("eye-brows-switch") { TypeKey = "DreamAir" };
        string typeDir = EyeModels.TypeDir(rig.Root, "DreamAir");
        Directory.CreateDirectory(typeDir);
        string cfg = EyeModels.ConfigPath(typeDir), meta = Path.Combine(typeDir, "model_meta.json");
        // the user's own keys and an original section the app does not know
        File.WriteAllText(cfg, "{\"engine\":\"cnn\",\"live\":{\"brow_gain\":0,\"brow_link\":0.4,\"my_own_key\":7},\"original\":{\"a\":1}}");
        var host = rig.Make();
        try
        {
            bool offFirst = !host.SendBrows;
            host.SendBrows = true;
            var d = BrowJson(cfg); var live = (Dictionary<string, object>)d["live"];
            Check(offFirst && host.SendBrows && EyeConfig.Number(live["brow_gain"]) == 1 && EyeConfig.Number(live["brow_link"]) == 0.4 && EyeConfig.Number(live["my_own_key"]) == 7
                  && d["original"] is Dictionary<string, object> f && EyeConfig.Number(f["a"]) == 1 && (string)d["engine"] == "cnn" && rig.Logs.Contains("Eye tracking: send eyebrows on."),
                  "Send eyebrows on: off at first (brow_gain 0), then live.brow_gain 1 in config.json, brow_link, the user's own key and an unknown section kept, logged");
            host.Dispose();
            host = rig.Make(); // the app started again
            bool kept = host.SendBrows;
            host.SendBrows = false;
            d = BrowJson(cfg); live = (Dictionary<string, object>)d["live"];
            Check(kept && !host.SendBrows && EyeConfig.Number(live["brow_gain"]) == 0 && EyeConfig.Number(live["my_own_key"]) == 7 && d.ContainsKey("original"),
                  "read back on the next start (on), then off: live.brow_gain 0, the other keys still kept");

            // the row's description: what it does, then the model's eyebrow error on its test recording
            Check(host.BrowText == EyeHost.BrowNote, "no model_meta.json: only what the switch does (" + host.BrowText + ")");
            File.WriteAllText(meta, "{\"format\":\"dae-eye\",\"metrics\":{\"gaze_err_deg\":1.4,\"brow_up_err\":0.08,\"brow_down_err\":0.114},"
                                    + "\"phase_scores\":{\"grid\":1.3,\"brow_up\":0.9,\"brow_down\":1.2}}");
            File.SetLastWriteTimeUtc(meta, DateTime.UtcNow.AddSeconds(-30));
            string trained = host.BrowText;
            string want = "raise " + 8.ToString("0.#") + "%, frown " + 11.4.ToString("0.#") + "%";
            Check(trained.StartsWith(EyeHost.BrowNote) && trained.Contains("Error on the test recording: " + want + "."),
                  "a model tested on the eyebrow prompts: its held-out errors as a share of the range (" + trained + ")");
            // as the user's model now: brow errors measured, but its test recording had no eyebrow prompts (no brow phase scored)
            File.WriteAllText(meta, "{\"format\":\"dae-eye\",\"metrics\":{\"gaze_err_deg\":1.4,\"brow_up_err\":0.0013,\"brow_down_err\":0.0013},"
                                    + "\"phase_scores\":{\"grid\":1.3,\"squint\":1.7,\"wide\":0.6}}");
            File.SetLastWriteTimeUtc(meta, DateTime.UtcNow.AddSeconds(-20));
            string untrained = host.BrowText;
            File.WriteAllText(meta, "{\"format\":\"dae-eye\",\"metrics\":{\"gaze_err_deg\":1.4,\"brow_up_err\":null,\"brow_down_err\":null}}");
            File.SetLastWriteTimeUtc(meta, DateTime.UtcNow.AddSeconds(-10));
            string none = host.BrowText;
            Check(untrained == EyeHost.BrowNote + " " + EyeHost.BrowUntrained && none == untrained && !untrained.Contains("%"),
                  "no eyebrow prompts in the test recording (a near-zero error that only says the brows sat still) or no errors: says to record and train, no number");
        }
        finally { host.Dispose(); }
    }

    static void EyeBrowLive()
    {
        var rig = new EyeHostRig("eye-brows-live") { TypeKey = "DreamAir" };
        var runners = new List<BrowRunner>();
        var host = BrowHost(rig, runners);
        try
        {
            var run = runners.Single();
            Check(host.Running && !host.SendBrows && run.Spec.Config.BrowGain == 0, "the engine runs with Send eyebrows off (brow_gain 0)");
            var b = new byte[256];
            using (var map = MemoryMappedFile.OpenExisting(run.ShmName, MemoryMappedFileRights.Read))
            using (var view = map.CreateViewAccessor(0, 256, MemoryMappedFileAccess.Read))
            using (new BrowPump(run))
            {
                void Block()
                {
                    for (int i = 0; i < 50; i++)
                    {
                        uint s1 = view.ReadUInt32(12);
                        if ((s1 & 1) != 0) { Thread.Sleep(1); continue; }
                        Thread.MemoryBarrier();
                        view.ReadArray(0, b, 0, 256);
                        Thread.MemoryBarrier();
                        if (view.ReadUInt32(12) == s1) return;
                    }
                }
                bool HasBrow() => (((EyeShmBlock.Flag)BitConverter.ToUInt32(b, 16)) & EyeShmBlock.Flag.HasBrow) != 0;
                float F(int o) => BitConverter.ToSingle(b, o);
                int Count() { lock (run.Sink.Got) return run.Sink.Got.Count; }
                EyeOutput Last() { lock (run.Sink.Got) return run.Sink.Got.Last(); }

                LiveUntil(() => Count() >= 40);
                Block();
                var off = Last();
                bool offOk = !HasBrow() && float.IsNaN(F(120)) && float.IsNaN(F(124)) && float.IsNaN(F(128)) && float.IsNaN(F(132)) && off.BrowUpL == 0 && off.BrowUpR == 0;

                int before = Count();
                host.SendBrows = true;
                LiveUntil(() => Count() >= before + 50);
                Block();
                List<EyeOutput> got; lock (run.Sink.Got) got = run.Sink.Got.ToList();
                var on = got.Last();
                int first = got.FindIndex(before, o => o.BrowUpL > 0);
                float firstUp = first >= 0 ? got[first].BrowUpL : float.NaN;
                Check(offOk && HasBrow() && Math.Abs(F(120) - BrowModel.Up) < .02 && Math.Abs(F(124) - BrowModel.Up) < .02 && F(128) == 0 && F(132) == 0
                      && Math.Abs(on.BrowUpL - BrowModel.Up) < .02 && run.Spec.Config.BrowGain == 1,
                      "contract A: no brows while off (flag clear, NaN); on, within frames: the flag set, brow up " + F(120).ToString("0.00") + " / " + F(124).ToString("0.00")
                      + " (the model reads 0.80), brow down 0 (up and down never both)");
                Check(runners.Count == 1 && !run.Disposed && got.Select(o => o.Frame).SequenceEqual(Enumerable.Range(1, got.Count).Select(i => (long)i))
                      && firstUp > 0 && firstUp < BrowModel.Up - .05,
                      "applied to the running engine: no restart (one engine, frames 1 … " + got.Count + " without a break), the brow filter rose from where it was (first frame "
                      + firstUp.ToString("0.00") + ", not a reset filter's 0.80)");

                before = Count();
                host.SendBrows = false;
                LiveUntil(() => Count() >= before + 20);
                Thread.Sleep(30);
                Block();
                Check(!HasBrow() && float.IsNaN(F(120)) && float.IsNaN(F(128)) && Last().BrowUpL < .05 && runners.Count == 1 && !run.Disposed && run.Spec.Config.BrowGain == 0,
                      "off again: contract A without brows, the same engine still running");
            }
        }
        finally { host.Dispose(); }
    }

    static void EyeBrowLiveView()
    {
        // values: the calibrated brows of each eye, not the output sent (0 while sending is off)
        var s = LiveCnnSnapshot(1, new EyeGateCounters());
        s.CalL.BrowUp = .7; s.CalL.BrowDown = .05; s.CalR.BrowUp = .1; s.CalR.BrowDown = .45;
        var v = EyeLiveValues.From(s, null);
        var gone = LiveCnnSnapshot(2, new EyeGateCounters(), rightPresent: false);
        gone.CalL.BrowUp = .7;
        var g = EyeLiveValues.From(gone, null);
        Check(Math.Abs(v.Left.BrowUp - .7) < 1e-9 && Math.Abs(v.Left.BrowDown - .05) < 1e-9 && Math.Abs(v.Right.BrowUp - .1) < 1e-9 && Math.Abs(v.Right.BrowDown - .45) < 1e-9
              && s.Out.BrowUpL == 0 && double.IsNaN(g.Right.BrowUp) && double.IsNaN(g.Right.BrowDown) && Math.Abs(g.Left.BrowUp - .7) < 1e-9,
              "values: each eye's calibrated brows (what the model reads, not the 0 sent while off); none for an eye without a frame");

        // the view, following whether they are sent
        EnsureWpfApp();
        var tap = new EyeLiveTap();
        bool sent = false;
        var lv = new EyeLiveView(() => tap, () => "Tracking", () => "", browsSent: () => sent);
        lv.Refresh();
        double t = EyeEngine.Now;
        if (tap.Due(t)) tap.Publish(s);
        lv.Refresh();
        var left = (EyeLiveBars)lv.FindName("LeftBars"); var right = (EyeLiveBars)lv.FindName("RightBars");
        var note = (TextBlock)lv.FindName("BrowNote");
        EyeLiveBars.Row Row(EyeLiveBars bars, string label) => bars.Rows.FirstOrDefault(r => r.Label == label);
        bool rowsOk = left.Rows.Count == 6 && left.Rows[4].Label == "Brow up" && left.Rows[5].Label == "Brow down"
                      && Math.Abs(Row(left, "Brow up").Value - .7) < 1e-9 && Math.Abs(Row(right, "Brow down").Value - .45) < 1e-9;
        Check(rowsOk && Row(left, "Brow up").Dim && Row(right, "Brow down").Dim && !Row(left, "Open").Dim && note.Visibility == Visibility.Visible
              && note.Text == EyeLiveView.BrowsOffNote,
              "Brow up and Brow down under Open, Squint, Wide and Confidence, the model's values; dimmed with a note while Send eyebrows is off");
        sent = true;
        var s2 = LiveCnnSnapshot(3, new EyeGateCounters()); s2.CalL.BrowUp = .6;
        if (tap.Due(t + .1)) tap.Publish(s2);
        lv.Refresh();
        Check(!Row(left, "Brow up").Dim && !Row(right, "Brow down").Dim && Math.Abs(Row(left, "Brow up").Value - .6) < 1e-9 && note.Visibility == Visibility.Collapsed,
              "switched on: the same bars at full strength, no note");
        lv.Stop();

        // from the host, over a running engine: the engine's own snapshot, and the switch as set on the Eye page
        var rig = new EyeHostRig("eye-brows-view") { TypeKey = "DreamAir" };
        var runners = new List<BrowRunner>();
        var host = BrowHost(rig, runners);
        try
        {
            var fromHost = new EyeLiveView(host);
            using (new BrowPump(runners.Single()))
            {
                fromHost.Refresh();
                LiveUntil(() => host.LiveTap?.Latest != null);
                fromHost.Refresh();
                var hl = (EyeLiveBars)fromHost.FindName("LeftBars");
                bool offView = Math.Abs(Row(hl, "Brow up").Value - BrowModel.Up) < 1e-6 && Math.Abs(Row(hl, "Brow down").Value - BrowModel.Down) < 1e-6 && Row(hl, "Brow up").Dim
                               && ((TextBlock)fromHost.FindName("BrowNote")).Visibility == Visibility.Visible;
                host.SendBrows = true;
                long seq = host.LiveTap.Latest.Seq;
                LiveUntil(() => host.LiveTap.Latest.Seq > seq);
                fromHost.Refresh();
                Check(offView && !Row(hl, "Brow up").Dim && ((TextBlock)fromHost.FindName("BrowNote")).Visibility == Visibility.Collapsed,
                      "the Eye page's live view over the running engine: the model's brows (0.80 / 0.10) dimmed while off, at full strength once Send eyebrows is on");
            }
            fromHost.Stop();
        }
        finally { host.Dispose(); }
    }
}
