using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DreamAirEye.Eye;
using DreamAirEye.Views;

// The eye tracking engine's live view (EyeLiveView, EyeLiveTap): the engines build snapshots only while a viewer is open and at
// most 30 a second; the view's values from fake engine outputs; a render with fake data (kept in %TEMP%\dae-eye-liveview).
static partial class Program
{
    /// <summary>Gradient frames (the right half brighter at the top), so a mirror or a resize shows.</summary>
    sealed class LiveFrames : IEyeFrameSource
    {
        long seq = -1;
        GrayFrame frame;
        public long Seq => Interlocked.Read(ref seq);
        public GrayFrame Latest() => Volatile.Read(ref frame);
        public bool Connected => true;
        public double Fps => 120;
        public string Error => null;
        public event Action FrameArrived;
        public GrayFrame Push(int w = 64, int h = 48)
        {
            var px = new byte[w * h];
            for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) px[y * w + x] = (byte)(x * 255 / w * (h - y) / h);
            return PushImage(px, w, h);
        }

        /// <summary>A frame with these pixels (a picture of an eye, say).</summary>
        public GrayFrame PushImage(byte[] px, int w, int h)
        {
            var g = new GrayFrame(w, h, px) { T = EyeEngine.Now };
            g.Seq = Interlocked.Increment(ref seq);
            Volatile.Write(ref frame, g);
            FrameArrived?.Invoke();
            return g;
        }
    }

    static bool LiveUntil(Func<bool> f, int ms = 3000) { var sw = Stopwatch.StartNew(); while (!f() && sw.ElapsedMilliseconds < ms) Thread.Sleep(2); return f(); }

    /// <summary>A model that is not there (no model.onnx): not Ready, and nothing to predict.</summary>
    sealed class MissingModel : IEyeModel
    {
        public bool Ready => false;
        public int Size => 0;
        public EyeInputSpec Input => null;
        public float GazeScaleDeg => 20;
        public double GazeErrDeg => double.NaN;
        public EyeRaw[] Predict(GrayFrame left, GrayFrame right, EyeSlipOffset offsetL = default, EyeSlipOffset offsetR = default) => new EyeRaw[2];
    }

    static void EyeLiveNoModel()
    {
        var l = new LiveFrames(); var r = new LiveFrames();
        int processed = 0;
        using (var engine = new EyeEngine(new EyeConfig { PairWaitMs = 2 }, new MissingModel(), l, r, new EyeCalibration(), null))
        {
            engine.FrameProcessed += (o, raw) => Interlocked.Increment(ref processed);
            engine.Start();
            for (int i = 0; i < 20; i++) { l.Push(); r.Push(); Thread.Sleep(5); }
            Check(engine.Live.Published == 0 && engine.Live.Latest == null, "no viewer, no model: no snapshot is built");

            using (engine.Live.Watch())
            {
                GrayFrame gl = null, gr = null; bool matched = false;
                LiveUntil(() =>
                {
                    if (matched) return true;
                    gl = l.Push(); gr = r.Push(); Thread.Sleep(10);
                    var s0 = engine.Live.Latest;
                    return matched = s0 != null && ReferenceEquals(s0.CameraL, gl) && ReferenceEquals(s0.CameraR, gr);
                });
                Check(matched, "a viewer, no model: a snapshot holds the camera frames");
                var s = engine.Live.Latest;
                var v = EyeLiveValues.From(s, null);
                Check(s.NoModel && s.InputSize == 112 && s.InputL.SequenceEqual(EyePreprocess.PrepU8(gl, false, 112)) && s.InputR.SequenceEqual(EyePreprocess.PrepU8(gr, true, 112))
                      && s.CameraFpsL == 120 && v.Left.Text.Contains("no model yet") && v.Right.Text.Contains("no model yet"),
                      "the whole frame as the input (the right eye mirrored), the camera rates, and each eye says there is no model yet (not 'no eye seen')");
                Check(engine.Status.State == EyeState.NoModel && Volatile.Read(ref processed) == 0, "the engine stays in No model and processes nothing");
                long n = engine.Live.Published;
                var sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < 500) { l.Push(); r.Push(); Thread.Sleep(2); }
                long made = engine.Live.Published - n;
                Check(made >= 5 && made <= sw.Elapsed.TotalSeconds * EyeLiveTap.Hz + 2, "snapshots at most 30 a second with no model either: " + made + " in " + sw.Elapsed.TotalSeconds.ToString("0.00") + " s");
            }
            long after = engine.Live.Published;
            for (int i = 0; i < 10; i++) { l.Push(); r.Push(); Thread.Sleep(5); }
            Thread.Sleep(300);
            Check(engine.Live.Published == after && engine.Live.Latest == null, "viewer closed: no more snapshots");
        }
    }

    static void EyeLiveTapHook()
    {
        // The cap on its own clock: 2 s of frames at 1 kHz.
        var tap = new EyeLiveTap();
        int due = 0;
        for (int i = 0; i <= 2000; i++) if (tap.Due(i / 1000.0)) due++;
        Check(due == 0, "no viewer: no frame is due");
        using (tap.Watch())
        {
            int perSecondMax = 0; var times = new System.Collections.Generic.List<double>();
            for (int i = 0; i <= 2000; i++)
            {
                double t = 10 + i / 1000.0;
                if (!tap.Due(t)) continue;
                times.Add(t);
                perSecondMax = Math.Max(perSecondMax, times.Count(x => t - x < 1.0));
            }
            Check(times.Count >= 59 && times.Count <= 61 && perSecondMax <= 31, "a viewer, frames at 1 kHz: " + times.Count + " snapshots in 2 s, at most " + perSecondMax + " in any second (cap 30 Hz)");
        }
        Check(!tap.Watched && !tap.Due(20), "lease disposed: nothing due again");

        // The CNN engine with fake frames and model.
        var l = new LiveFrames(); var r = new LiveFrames();
        int processed = 0;
        using (var engine = new EyeEngine(new EyeConfig { PairWaitMs = 2 }, new FakeModel(), l, r, new EyeCalibration(), null))
        {
            engine.FrameProcessed += (o, raw) => Interlocked.Increment(ref processed);
            engine.Start();
            for (int i = 0; i < 30; i++) { l.Push(); r.Push(); LiveUntil(() => Volatile.Read(ref processed) > i, 500); }
            Check(Volatile.Read(ref processed) >= 20 && engine.Live.Published == 0 && engine.Live.Latest == null,
                  "no viewer: " + processed + " frames processed, no snapshot built");

            var lease = engine.Live.Watch();
            int before = Volatile.Read(ref processed);
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 1000) { l.Push(); r.Push(); Thread.Sleep(2); }
            double elapsed = sw.Elapsed.TotalSeconds;
            int during = Volatile.Read(ref processed) - before;
            long published = engine.Live.Published;
            Check(published >= 10 && published <= elapsed * EyeLiveTap.Hz + 2 && during > published,
                  "a viewer: " + published + " snapshots from " + during + " frames in " + elapsed.ToString("0.00") + " s (at most 30 a second)");

            // Content: a snapshot of the frames pushed last (pushing until one is built for them).
            GrayFrame gl = null, gr = null;
            bool matched = false;
            LiveUntil(() =>
            {
                if (matched) return true;
                gl = l.Push(); gr = r.Push(); Thread.Sleep(10);
                var s0 = engine.Live.Latest;
                return matched = s0 != null && ReferenceEquals(s0.CameraL, gl) && ReferenceEquals(s0.CameraR, gr);
            });
            Check(matched, "a snapshot holds the frames that went in");
            var s = engine.Live.Latest;
            Check(s.InputSize == 112 && s.InputL.SequenceEqual(EyePreprocess.PrepU8(gl, false, 112)) && s.InputR.SequenceEqual(EyePreprocess.PrepU8(gr, true, 112))
                  && !s.InputR.SequenceEqual(s.InputL),
                  "model input: prep_u8 of each frame, 112 × 112, the right eye mirrored as the model sees it");
            Check(ReferenceEquals(s.CameraR, gr) && s.RawL.Present && s.RawL.YawDeg == 6 && s.RawR.YawDeg == 2 && s.CalL.Present && s.CalL.Yaw == 6
                  && s.Out.Frame == s.Frame && s.Gate != null && s.InferMs > 0 && s.OutputFps > 0 && s.CameraFpsL == 120,
                  "the camera frames (shared, not copied), the model's output, calibrated, processed, gate counters, rates");

            lease.Dispose();
            long after = engine.Live.Published;
            Check(engine.Live.Latest == null, "viewer closed: the last snapshot is let go");
            for (int i = 0; i < 10; i++) { l.Push(); r.Push(); Thread.Sleep(5); }
            Thread.Sleep(50);
            Check(engine.Live.Published == after, "viewer closed: no more snapshots (" + (engine.Live.Published - after) + " after)");
        }
    }

    /// <summary>A CNN snapshot: the left eye looking right and up, the right eye missing a frame or present.</summary>
    static EyeLiveSnapshot LiveCnnSnapshot(long seq, EyeGateCounters gate, bool rightPresent = true)
    {
        var img = SrSynthFrame(112, 112, 3, 0.8);
        var cam = SrSynthFrame(200, 200, 3, 0.8);
        var s = new EyeLiveSnapshot
        {
            Seq = seq, Frame = 1000 + seq, T = EyeEngine.Now, InputSize = 112, InputL = img, InputR = rightPresent ? img.Reverse().ToArray() : null,
            CameraL = new GrayFrame(200, 200, cam), CameraR = rightPresent ? new GrayFrame(200, 200, cam) : null,
            RawL = new EyeRaw { Present = true, YawDeg = 20, PitchDeg = 10, Open = .9f, LogVar = -4 },
            RawR = new EyeRaw { Present = rightPresent, YawDeg = 16, PitchDeg = 8, Open = .7f, LogVar = -4 },
            CalL = new EyePred { Present = true, Yaw = 24, Pitch = 14 }, CalR = new EyePred { Present = rightPresent, Yaw = 18, Pitch = 12 },
            Out = new EyeOutput
            {
                LeftYaw = 22, LeftPitch = 13, RightYaw = 18, RightPitch = 11, CombinedYaw = 20, CombinedPitch = 12, OpenL = .82f, OpenR = .64f, SquintL = .2f, SquintR = .3f, WideL = .05f, WideR = .1f,
                ConfL = .9f, ConfR = .6f, PresentL = true, PresentR = rightPresent, GazeValid = true, Frame = 1000 + seq,
            },
            Gate = gate, InferMs = 4.6, OutputFps = 118, CameraFpsL = 120, CameraFpsR = 119,
        };
        return s;
    }

    /// <summary>A synthetic eye picture: skin, sclera, pupil, lids open by <paramref name="openness"/>, noise from <paramref name="seed"/>.</summary>
    static byte[] SrSynthFrame(int w, int h, int seed, double openness)
    {
        var rnd = new Random(seed);
        var b = new byte[w * h];
        double cx = w * (0.45 + 0.1 * rnd.NextDouble()), cy = h * 0.5, rx = w * 0.32, ry = h * 0.22 * openness;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                double v = 150 + 40.0 * x / w - 30.0 * y / h;                             // skin, lit from one side
                double ex = (x - cx) / rx, ey = (y - cy) / Math.Max(ry, 1e-3);
                if (ex * ex + ey * ey < 1) v = 200;                                       // sclera
                double px = (x - cx) / (w * 0.08), py = (y - cy) / (h * 0.08);
                if (px * px + py * py < 1 && ex * ex + ey * ey < 1) v = 25;                // pupil inside the lids
                v += rnd.Next(-12, 13);
                b[y * w + x] = (byte)Math.Max(0, Math.Min(255, (int)v));
            }
        return b;
    }

    static void EyeLiveViewModel()
    {
        var p = EyeLiveValues.FieldPoint(20, -35);
        var c = EyeLiveValues.FieldPoint(80, 50);
        Check(p.X == .5 && p.Y == -1 && c.X == 1 && c.Y == 1, "field: ±40° yaw and ±35° pitch to ±1, up positive, clamped at the edge");

        var g1 = new EyeGateCounters { JumpHeld = 3, Confidence = 10, Disagreement = 2, HoldExpired = 1, LidDip = 4 };
        var g2 = new EyeGateCounters { JumpHeld = 5, Confidence = 11, Disagreement = 2, HoldExpired = 1, LidDip = 4 };
        var first = LiveCnnSnapshot(1, g1);
        var v1 = EyeLiveValues.From(first, null);
        Check(v1.Left.Present && v1.Left.HasFrame && Math.Abs(v1.Left.Open - .82) < 1e-6 && Math.Abs(v1.Left.Squint - .2) < 1e-6
              && Math.Abs(v1.Left.Wide - .05) < 1e-6 && Math.Abs(v1.Left.Confidence - .9) < 1e-6 && Math.Abs(v1.Right.Confidence - .6) < 1e-6,
              "bars: processed openness, squint, wide and confidence per eye");
        Check(v1.Left.Raw == EyeLiveValues.FieldPoint(20, 10) && v1.Left.Calibrated == EyeLiveValues.FieldPoint(24, 14) && v1.Right.Raw == EyeLiveValues.FieldPoint(16, 8)
              && v1.Combined == EyeLiveValues.FieldPoint(20, 12) && v1.GazeValid,
              "gaze: the model's and the calibrated per eye, both eyes combined from the processed output");
        Check(v1.Held == 3 && v1.Rejected == 12 && v1.Invalid == 1 && v1.LidDips == 4 && v1.NewHeld + v1.NewRejected + v1.NewInvalid + v1.NewLidDips == 0,
              "gate: totals (rejected = low confidence + eyes disagree); no new events without an earlier snapshot");
        var v2 = EyeLiveValues.From(LiveCnnSnapshot(2, g2), first);
        Check(v2.NewHeld == 2 && v2.NewRejected == 1 && v2.NewInvalid == 0 && v2.NewLidDips == 0, "gate: the events since the snapshot before (2 held, 1 rejected)");
        var restarted = EyeLiveValues.From(LiveCnnSnapshot(3, new EyeGateCounters { JumpHeld = 1 }), LiveCnnSnapshot(9, g2));
        Check(restarted.NewHeld == 0, "gate: a snapshot from an earlier engine gives no events");
        Check(v1.Left.Text.Contains("+20°") && v1.Left.Text.Contains("+24°") && v1.RateText.Contains("118 fps") && v1.RateText.Contains("120 / 119")
              && v1.RateText.Contains(4.6.ToString("0.0")) && v1.RateText.Contains("1001"),
              "text: the gaze in degrees, the rates, inference ms and the frame (" + v1.RateText + ")");

        var one = EyeLiveValues.From(LiveCnnSnapshot(4, g1, rightPresent: false), null);
        Check(!one.Right.HasFrame && !one.Right.Present && double.IsNaN(one.Right.Open) && one.Right.Raw == null && one.Right.Text == "No camera frame.",
              "one eye without a frame: no bars, no points, said so");
        var unseen = LiveCnnSnapshot(5, g1); unseen.RawL.Present = false;
        var u = EyeLiveValues.From(unseen, null);
        Check(u.Left.HasFrame && !u.Left.Present && u.Left.Text == "No eye seen." && double.IsNaN(u.Left.Confidence), "a frame without an eye: not seen");
        var invalid = LiveCnnSnapshot(6, g1); invalid.Out.GazeValid = false;
        Check(!EyeLiveValues.From(invalid, null).GazeValid, "gaze marked invalid by the gate: shown as invalid");

    }

    static void EnsureWpfApp()
    {
        var _ = System.IO.Packaging.PackUriHelper.UriSchemePack;
        if (Application.Current == null)
        {
            var app = new DreamAirEye.App(); app.InitializeComponent(); app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        }
    }

    /// <summary>A live view showing fake data: two snapshots, so the gate's chips have events.</summary>
    static EyeLiveView LiveViewWithData(out EyeLiveTap tap)
    {
        var t = tap = new EyeLiveTap();
        var view = new EyeLiveView(() => t, () => "Tracking", () => "");
        view.Refresh(); // takes the lease
        double now = EyeEngine.Now;
        var g1 = new EyeGateCounters { JumpHeld = 3, Confidence = 10, Disagreement = 2, HoldExpired = 1, LidDip = 4 };
        var g2 = new EyeGateCounters { JumpHeld = 4, Confidence = 12, Disagreement = 2, HoldExpired = 1, LidDip = 4 };
        if (t.Due(now)) t.Publish(LiveCnnSnapshot(0, g1));
        view.Refresh();
        if (t.Due(now + .1)) t.Publish(LiveCnnSnapshot(0, g2));
        view.Refresh();
        return view;
    }

    static RenderTargetBitmap RenderLive(FrameworkElement view, int width)
    {
        var host = new Border { Width = width, Background = (Brush)Application.Current.FindResource("B.Window"), Padding = new Thickness(16), Child = view, UseLayoutRounding = true };
        host.Measure(new Size(width, double.PositiveInfinity));
        host.Arrange(new Rect(host.DesiredSize));
        host.UpdateLayout();
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        host.UpdateLayout();
        var bmp = new RenderTargetBitmap(width, (int)Math.Ceiling(host.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bmp.Render(host);
        host.Child = null;
        return bmp;
    }

    static int CountNear(BitmapSource b, byte r, byte g, byte bl)
    {
        int w = b.PixelWidth, h = b.PixelHeight; var px = new byte[w * h * 4];
        b.CopyPixels(px, w * 4, 0);
        int n = 0;
        for (int i = 0; i < px.Length; i += 4) if (Math.Abs(px[i] - bl) < 16 && Math.Abs(px[i + 1] - g) < 16 && Math.Abs(px[i + 2] - r) < 16) n++;
        return n;
    }

    static void SavePng(BitmapSource b, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        var enc = new PngBitmapEncoder(); enc.Frames.Add(BitmapFrame.Create(b));
        using (var f = File.Create(path)) enc.Save(f);
    }

    static void EyeLiveViewRender()
    {
        EnsureWpfApp();
        string keep = Path.Combine(Path.GetTempPath(), "dae-eye-liveview");

        var view = LiveViewWithData(out var tap);
        var leftBars = (EyeLiveBars)view.FindName("LeftBars");
        var state = (TextBlock)view.FindName("LiveState");
        var held = (TextBlock)view.FindName("HeldText");
        var rejected = (TextBlock)view.FindName("RejectedText");
        var heldChip = (Border)view.FindName("HeldChip");
        var invalidChip = (Border)view.FindName("InvalidChip");
        Check(view.Watching && tap.Watched && state.Text == "Tracking" && leftBars.Rows.Count == 6 && Math.Abs(leftBars.Rows[0].Value - .82) < 1e-6,
              "the view takes the engine's newest snapshot: state, six bars per eye with the eyebrows (open " + (leftBars.Rows.Count > 0 ? leftBars.Rows[0].Value.ToString("0.00") : "–") + ")");
        Check(held.Text == "Held 4" && rejected.Text == "Rejected 14" && heldChip.Background == Application.Current.FindResource("B.AccentSoft") && invalidChip.Background == Application.Current.FindResource("B.SurfaceAlt"),
              "gate chips: totals, a chip lit for a new held frame, the others not");
        var bmp = RenderLive(view, 555);
        string png = Path.Combine(sandbox, "eye-liveview", "liveview.png");
        SavePng(bmp, png); SavePng(bmp, Path.Combine(keep, "liveview.png"));
        int teal = CountNear(bmp, 0x03, 0xDA, 0xC6), purple = CountNear(bmp, 0xBB, 0x86, 0xFC), sclera = CountNear(bmp, 200, 200, 200);
        Check(File.Exists(png) && new FileInfo(png).Length > 5000 && teal > 200 && purple > 100 && sclera > 500,
              "render at 555 px with fake data: images, bars, the gaze field (" + bmp.PixelWidth + " × " + bmp.PixelHeight + ", " + teal + " teal, " + purple + " purple, " + sclera + " image px; " + Path.Combine(keep, "liveview.png") + ")");

        ((RadioButton)view.FindName("ShowCamera")).IsChecked = true;
        var camera = RenderLive(view, 555);
        SavePng(camera, Path.Combine(keep, "liveview-camera.png"));
        Check(((Image)view.FindName("LeftImage")).Source is WriteableBitmap wb && wb.PixelWidth == 200 && ((TextBlock)view.FindName("RightNoImage")).Visibility == Visibility.Collapsed,
              "Camera: the camera frames (200 × 200) instead of the model input");
        view.Stop();
        Check(!view.Watching && !tap.Watched && tap.Latest == null, "hidden: the view lets go, the engine builds no more snapshots");

        var idle = new EyeLiveView(() => null, () => "Stopped", () => "Off.");
        idle.Refresh();
        Check(((TextBlock)idle.FindName("LiveState")).Text == "The engine is not running. Off." && ((FrameworkElement)idle.FindName("Tiles")).Visibility == Visibility.Collapsed && !idle.Watching,
              "no engine: says why in plain words, nothing else");
        var waiting = new EyeLiveTap();
        var wait = new EyeLiveView(() => waiting, () => "No model", () => "No model.onnx for the Dream Air yet. Import a model folder.");
        wait.Refresh();
        Check(((TextBlock)wait.FindName("LiveState")).Text == "Waiting for the first frame. No model.onnx for the Dream Air yet. Import a model folder." && waiting.Watched,
              "engine running, no frame yet: waits, with the engine's reason");
        wait.Stop();
        SavePng(RenderLive(idle, 555), Path.Combine(keep, "liveview-idle.png"));
    }

    /// <summary>Real windows, moved as the Eye page moves it (OnPopOut, PlaceLive): WPF raises the old place's Unloaded after the view is already in the new one.</summary>
    static void EyeLiveViewPopOut()
    {
        EnsureWpfApp();
        var tap = new EyeLiveTap();
        var view = new EyeLiveView(() => tap, () => "Tracking", () => "");
        var place = new ContentControl { Content = view };
        var page = new Window { Content = place, Left = -10000, Top = -10000, Width = 700, Height = 600, ShowInTaskbar = false, ShowActivated = false };
        // running: it holds the engine and the next frame reaches the screen without anyone calling Refresh
        bool Runs(long frame)
        {
            PumpFor(200);
            if (!view.Watching || !tap.Due(EyeEngine.Now)) return false;
            var s = LiveCnnSnapshot(0, new EyeGateCounters { JumpHeld = frame });
            tap.Publish(s);
            PumpFor(200);
            return ((TextBlock)view.FindName("HeldText")).Text == "Held " + frame;
        }
        try
        {
            page.Show();
            Check(Runs(1), "on the page: runs");
            for (int round = 1; round <= 2; round++)
            {
                place.Content = null;
                var window = EyeLiveWindow.Open(view, page, () => place.Content = view);
                Check(window.Hosts(view) && Runs(round * 10), "popped out (" + round + "): runs in its own window");
                Check(window.Title == "Eye tracking live view – Pimax Eye Tracker", "popped out (" + round + "): the title saved OBS captures look for");
                window.Close();
                Check(EyeLiveWindow.Current == null && place.Content == view && Runs(round * 10 + 1), "closed (" + round + "): back on the page and running at once");
            }
            place.Content = null; PumpFor(200);
            Check(!view.Watching && !tap.Watched, "taken off the page: lets the engine go");
            place.Content = view; PumpFor(200);
            place.Visibility = Visibility.Collapsed; PumpFor(200);
            Check(!view.Watching && !tap.Watched, "hidden on the page: lets the engine go");
            place.Visibility = Visibility.Visible;
            Check(Runs(50), "shown again: runs");
        }
        finally { EyeLiveWindow.Current?.Close(); page.Close(); }
        PumpFor(200);
        Check(!view.Watching && !tap.Watched, "the page's window closed: lets the engine go");
    }

    /// <summary>NarrowLayout: the live view with data (Dream Air) at 315 and 555 px, and at 968 px, the Eye page's Live
    /// view at the window's start width (EyePageNarrow checks it there with the Eye images tab open).</summary>
    static void EyeLiveViewNarrow()
    {
        foreach (int width in new[] { 315, 555, 968 })
        {
            var view = LiveViewWithData(out _);
            var bad = LaidOutWhole(Scrolling(view), width);
            view.Stop();
            Check(bad.Count == 0, "Eye live view, Dream Air, at " + width + " px: images, bars, chips and texts whole" + Listed(bad));
        }
    }
}
