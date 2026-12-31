using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DreamAirEye.Backend;
using DreamAirEye.Eye;
using DreamAirEye.Views;

namespace DreamAirEye.Overlay
{
    /// <summary>
    /// The engine's recording, calibration sections and quick calibration in the headset (design §7), through SteamVR overlays: a
    /// backdrop, the dot, the text, and the gaze check's wall of crosses with its ring, all fixed to the headset, so a dot's
    /// direction from the head is exact however the head moves. Everything that talks to SteamVR runs on this class's own thread,
    /// so a slow compositor never freezes the window. Images are drawn with WPF on that thread into shared D3D11 textures that
    /// SteamVR reads directly (SetOverlayRaw is only the fallback). The script is stepped every 50 ms; it says what to show.
    ///
    /// Continue and back, all meaning the same thing:
    ///   keyboard   Enter = continue, Backspace or Esc = back (seen through a keyboard hook; the keys still reach other programs)
    ///   controller SteamVR Input actions (rebindable in SteamVR): A = continue, B = back (X and Y on the left Touch controller;
    ///              the trigger and the menu button on Vive wands)
    ///   desktop    the Continue, Pause and Stop buttons on the Eye page
    /// Back pauses, and a second back ends (<see cref="IEyeScript.Back"/>).
    /// </summary>
    public sealed class HeadsetOverlays : Observable, IEyePromptDisplay, IDisposable
    {
        public const int DotPx = 256, MarkPx = 1024, CursorPx = 128;
        public const double DotHalfTan = .0524, MarkHalfTan = .75, CursorHalfTan = .0262; // ±3°, ±36.9°, ±1.5°
        public const float BackDistance = 3f, DotDistance = 2f, MarkDistance = 2.5f, CursorDistance = 1.9f, TextWidthM = 1.6f;
        /// <summary>
        /// The text over the gaze check's wall, centred this far up (at <see cref="DotDistance"/>, facing the eyes): above the
        /// top row of crosses (20°), clear of them and their circles.
        /// </summary>
        public const double WallTextPitchDeg = 28;
        // the text overlay: the prompt's part, and a strip for the small status and input lines
        public const int EyeTextW = 1400, EyeMainH = 360, EyeSmallH = 170, EyeTextH = EyeMainH + EyeSmallH, EyeRepeatTicks = 4;
        const double EyeTextPitchDeg = 10, LidGuideW = 300, LidGuideH = 240;
        const int FlagPremultiplied = 2097152, MaxTexturePixels = MarkPx * MarkPx;
        const int VkEnter = 0x0D, VkBack = 0x08, VkEscape = 0x1B;
        const string ActionSet = "/actions/dreamaireye";

        readonly AppModel model; readonly SteamVrLink link; readonly Dispatcher uiThread;
        readonly Thread thread; Dispatcher worker;
        readonly HashSet<string> reported = new HashSet<string>();

        // Worker thread, except eyeScript and eyeStop (set from the UI thread).
        OpenVrClient owner;
        ulong calBack, calDot, calText, calHome, calCursor;
        SharedTexture calDotTexture, calBackTexture, calHomeTexture, calCursorTexture, eyeTextTexture;
        bool textureUnavailable, dashOpen;
        uint backColour, fadeFrom; long fadeStart;
        readonly Stopwatch calClock = Stopwatch.StartNew();
        volatile IEyeScript eyeScript;
        volatile string eyeStop;
        volatile bool eyeOpen, connected;
        bool eyeDotShown, eyeWallShown, eyeCursorShown;
        double eyeTextPd = double.NaN;
        OpenVrClient eyeOwner;
        string eyeShownText;
        byte[] eyeTextPixels;
        double eyeShownScale = -1, eyeDotDist = double.NaN;
        bool eyeShownBright;
        int eyeTextRepeat, eyeDotRepeat, eyeWallRepeat;
        // SteamVR's IPD (Prop_UserIpdMeters), read once a second while connected; NaN when not known.
        double ipdMm = double.NaN; DateTime nextIpd;

        public HeadsetOverlays(AppModel model)
        {
            this.model = model; link = model.SteamVr; uiThread = model.Dispatcher;
            EyeWindowKeys.Watch(() => eyeScript, a => worker?.BeginInvoke(new Action(() => Dispatch(a))));
            link.Connected += () => Raise(nameof(Status));
            link.Disconnected += () => Raise(nameof(Status));
            var started = new ManualResetEventSlim();
            thread = new Thread(() =>
            {
                worker = Dispatcher.CurrentDispatcher;
                new DispatcherTimer(TimeSpan.FromMilliseconds(50), DispatcherPriority.Background, (s, e) => Tick(), worker).Start();
                started.Set();
                Dispatcher.Run();
            }) { IsBackground = true, Name = "Headset prompts" };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            started.Wait();
            link.Want("prompts", true); // connects only while SteamVR already runs, as a background application
            model.Eye.Training.Display = this;
        }

        /// <summary>The in-headset prompts' state, for the Eye page.</summary>
        public string Status => link.Client != null
            ? (link.Client.HasOverlay ? "SteamVR connected. Recording and calibration show in the headset." : "This SteamVR version does not provide the overlay interface the prompts need.")
            : "SteamVR is not running. Recording and calibration show their dots in the headset through SteamVR.";

        // ------------------------------------------------------------ IEyePromptDisplay (UI thread)

        /// <summary>A recording or calibration is up in the headset.</summary>
        public bool EyeSessionOpen => eyeScript != null;

        public string CannotShow
        {
            get
            {
                if (eyeScript != null) return "A recording or quick calibration is already running.";
                if (link.Client == null) return "SteamVR is not running. Recording and quick calibration show their dots in the headset through SteamVR.";
                if (!link.Client.HasOverlay) return "This SteamVR version does not provide the overlay interface the prompts need.";
                return null;
            }
        }

        /// <summary>SteamVR's IPD while it runs; null otherwise (the trainer then uses config.json's ipd_mm).</summary>
        public double? MeasuredIpdMm { get { double v = ipdMm; return double.IsNaN(v) ? (double?)null : v; } }

        public void Show(IEyeScript script)
        {
            eyeStop = null; eyeAtBreak = false; eyeBreakWindow = IntPtr.Zero; eyeScript = script;
            SyncKeys();
            worker.BeginInvoke(new Action(OpenEyeSession));
        }

        public void StopScript(string reason) { if (eyeScript != null) eyeStop = reason ?? "stopped"; }

        // ------------------------------------------------------------ worker thread

        void Tick()
        {
            try { TickCore(); }
            catch (Exception e) { Report("tick:" + e.GetType().Name, "In-headset prompt error: " + e.Message); ReleaseUnwantedInput(); }
        }

        void TickCore()
        {
            var now = DateTime.UtcNow;
            lock (link.Gate)
            {
                var c = link.Client;
                if (eyeOpen && c != eyeOwner) EndEye(true, "SteamVR closed");
                if (c != owner)
                {
                    owner = c; calBack = calDot = calText = calHome = calCursor = 0; inputTried = false; toolInput.Forget(); dashOpen = false;
                    ipdMm = double.NaN; connected = c != null;
                }
                if (c == null || !c.HasOverlay) return;
                if (now >= nextIpd)
                {
                    nextIpd = now.AddSeconds(1);
                    float? m = c.FloatProperty(0, OpenVrClient.PropUserIpdMeters);
                    ipdMm = m.HasValue && m.Value > 0.04f && m.Value < 0.09f ? Math.Round(m.Value * 1000, 1) : double.NaN;
                }
                dashOpen = c.IsDashboardVisible();
                SetupInput(c); SyncInput(c);
                if (eyeOpen) StepEyeSession(c);
            }
            if (!eyeOpen) { Drop(ref calDotTexture); Drop(ref calBackTexture); Drop(ref calHomeTexture); Drop(ref calCursorTexture); }
        }

        void OpenEyeSession()
        {
            string problem = null;
            OpenVrClient owned = null;
            lock (link.Gate)
            {
                var c = link.Client;
                if (c == null || c != owner || !c.HasOverlay) problem = "SteamVR is not running";
                else
                {
                    ulong Make(string key, ulong h) => h != 0 || c.CreateOverlay("dreamaireye.eye." + key, "Pimax Eye Tracker " + key, out h) == 0 ? h : 0;
                    calBack = Make("back", calBack); calDot = Make("dot", calDot); calText = Make("text", calText); calHome = Make("home", calHome); calCursor = Make("cursor", calCursor);
                    if (calBack == 0 || calDot == 0 || calText == 0 || calHome == 0 || calCursor == 0) problem = "the overlays could not be created";
                    else
                    {
                        c.SetOverlaySortOrder(calBack, 120); c.SetOverlaySortOrder(calHome, 121); c.SetOverlaySortOrder(calDot, 122); c.SetOverlaySortOrder(calText, 122); c.SetOverlaySortOrder(calCursor, 124);
                        foreach (var h in new[] { calDot, calText, calHome, calCursor }) c.SetOverlayFlag(h, FlagPremultiplied, true);
                        c.SetOverlayWidthInMeters(calBack, BackDistance * 4); // ±63°: fills the view
                        c.SetOverlayTransformDeviceRelative(calBack, 0, Transform(0, 0, -BackDistance, 0, 0));
                        c.SetOverlayWidthInMeters(calDot, (float)(DotDistance * 2 * DotHalfTan));
                        c.SetOverlayWidthInMeters(calText, TextWidthM);
                        // The gaze check's wall of crosses and its ring (shown before a quick calibration).
                        c.SetOverlayWidthInMeters(calHome, (float)(MarkDistance * 2 * MarkHalfTan));
                        c.SetOverlayTransformDeviceRelative(calHome, 0, Transform(0, 0, -MarkDistance, 0, 0));
                        c.SetOverlayWidthInMeters(calCursor, (float)(CursorDistance * 2 * CursorHalfTan));
                        foreach (var h in new[] { calDot, calText, calHome, calCursor }) c.HideOverlay(h);
                        c.ShowOverlay(calBack);
                        owned = c;
                    }
                }
            }
            if (problem != null) { EndEye(true, problem); return; }
            eyeOwner = owned; eyeOpen = true;
            StartEyeDotMover(eyeScript);
            eyeShownText = null; eyeShownScale = -1; eyeDotShown = false; eyeTextRepeat = eyeDotRepeat = 0; eyeDotDist = double.NaN; eyeShownBright = false;
            eyeWallShown = eyeCursorShown = false; eyeWallRepeat = 0; eyeTextPd = double.NaN;
            backColour = 0xFF000000; fadeFrom = 0; PaintBack(0xFF000000, once: true); // black: the pupils stay as in play
            Ui(() => Raise(nameof(EyeSessionOpen)));
        }

        /// <summary>From the tick (inside link.Gate) every 50 ms while a script is up.</summary>
        void StepEyeSession(OpenVrClient c)
        {
            var s = eyeScript;
            if (s == null) return;
            string stop = eyeStop;
            if (stop != null) { EndEye(true, stop); return; }
            EyePrompt p;
            try { p = s.Advance(EyeEngine.Now); }
            catch (Exception e) { EndEye(true, "error: " + e.Message); return; }
            // a Stop the app asked for while this last step was worked out still counts; reading it here is the commit
            if (p.Done) { stop = eyeStop; EndEye(stop != null, stop); return; }
            TrackBreak(s);

            // The step's background (the bright dots: light grey, so the pupils shrink), faded over 1.5 s; the dot and the text turn dark on it.
            byte grey = (byte)Math.Round(255 * Math.Min(1, Math.Max(0, p.Background)));
            FadeTo(0xFF000000u | (uint)grey << 16 | (uint)grey << 8 | grey);
            if (fadeFrom != 0) StepFade();
            bool bright = p.Background > 0.5;

            if (p.HasDot)
            {
                // At the step's distance (the close dots 0.5 m away): the overlay itself moves, so each eye sees it from its own side
                // and turns in for it; its width keeps the dot the same size in degrees.
                double d = p.DotDistM > 0 ? p.DotDistM : DotDistance;
                if (d != eyeDotDist) { eyeDotDist = d; c.SetOverlayWidthInMeters(calDot, (float)(d * 2 * DotHalfTan)); }
                // The dot's own thread keeps it moving (EyeDotLoop); here it is placed once, when it first shows, and handed the
                // step's place for the scripts that don't say where the dot is between steps.
                if (!eyeDotShown) PlaceEyeDot(c, p.Yaw, p.Pitch, d);
                eyeSteppedDot = new double[] { p.Yaw, p.Pitch, p.DotDistM };
                double scale = Math.Round(p.DotScale, 2);
                if (scale != eyeShownScale || bright != eyeShownBright) { eyeShownScale = scale; eyeShownBright = bright; eyeDotRepeat = EyeRepeatTicks; }
                if (eyeDotRepeat > 0) { eyeDotRepeat--; Present(calDot, ref calDotTexture, DotPx, DotPx, Render(DotPx, DotPx, dc => DrawEyeDot(dc, scale, bright))); }
                if (!eyeDotShown) { c.ShowOverlay(calDot); eyeDotShown = true; }
            }
            else { eyeSteppedDot = null; if (eyeDotShown) { c.HideOverlay(calDot); eyeDotShown = false; } }

            if (p.Wall)
            {
                if (!eyeWallShown) { c.ShowOverlay(calHome); eyeWallShown = true; eyeWallRepeat = EyeRepeatTicks; }
                if (eyeWallRepeat > 0)
                {
                    eyeWallRepeat--;
                    Present(calHome, ref calHomeTexture, MarkPx, MarkPx, Render(MarkPx, MarkPx, DrawMarkers), raw: true);
                    Present(calCursor, ref calCursorTexture, CursorPx, CursorPx, Render(CursorPx, CursorPx, DrawCursor), raw: true);
                }
                if (p.CursorValid)
                {
                    // Where the gaze meets the panel, turned to face the eyes.
                    var (u, w) = EyeGeometry.PanelPoint(p.CursorYaw, p.CursorPitch, CursorDistance);
                    float yaw = (float)(-Math.Atan(u / CursorDistance) * 180 / Math.PI), pitch = (float)(Math.Atan(w / CursorDistance) * 180 / Math.PI);
                    c.SetOverlayTransformDeviceRelative(calCursor, 0, Transform((float)u, (float)w, -CursorDistance, pitch, yaw));
                    if (!eyeCursorShown) { c.ShowOverlay(calCursor); eyeCursorShown = true; }
                }
                else if (eyeCursorShown) { c.HideOverlay(calCursor); eyeCursorShown = false; }
            }
            else if (eyeWallShown)
            {
                c.HideOverlay(calHome); c.HideOverlay(calCursor);
                eyeWallShown = eyeCursorShown = false;
            }

            // The prompt sits 10° above eye level, or below when the dot is high, so the two never overlap (overlay.py); over the
            // wall it sits above the top row of crosses. The overlay reaches further, away from eye level,
            // for the status and input lines.
            double pd = p.Wall ? WallTextPitchDeg : !p.HasDot || p.Pitch <= 3.0 ? EyeTextPitchDeg : -EyeTextPitchDeg;
            string text = (p.Text ?? "") + "\n" + (p.Countdown ?? "") + (bright ? "\nbright" : "") + "\n" + p.Status + "\n" + (p.Inputs == null ? "" : string.Join("\n", p.Inputs));
            // the eyelid picture in steps of 0.05: redrawn as a guided ramp moves, not every tick
            if (p.HasLid) text += "\nlid " + (Math.Round(p.Lid * 20) / 20).ToString("0.00", CultureInfo.InvariantCulture);
            if (p.Arrow != 0) text += "\narrow " + p.Arrow + " " + p.ArrowPhase;
            if (text != eyeShownText || pd != eyeTextPd)
            {
                bool placeOnly = text == eyeShownText && pd < 0 == eyeTextPd < 0;
                eyeShownText = text; eyeTextPd = pd;
                double y = DotDistance * Math.Tan(pd * Math.PI / 180) + (pd < 0 ? -1 : 1) * (EyeSmallH / 2.0) * TextWidthM / EyeTextW;
                c.SetOverlayTransformDeviceRelative(calText, 0, Transform(0, (float)y, -DotDistance, (float)pd, 0));
                if (!placeOnly)
                {
                    eyeTextPixels = (byte[])Render(EyeTextW, EyeTextH, dc => DrawEyeText(dc, p, pd < 0)).Clone();
                    eyeTextRepeat = EyeRepeatTicks;
                }
                c.ShowOverlay(calText);
            }
            // Each change is handed over a few times: a shared texture handed over only once was not always shown.
            if (eyeTextRepeat > 0 && eyeTextPixels != null) { eyeTextRepeat--; Present(calText, ref eyeTextTexture, EyeTextW, EyeTextH, (byte[])eyeTextPixels.Clone()); }
        }

        /// <summary>Centred on the dot's direction and turned to face the eyes, as PlaceDot.</summary>
        void PlaceEyeDot(OpenVrClient c, double yawDeg, double pitchDeg, double d)
        {
            var (x, y) = EyeGeometry.DotPosition(yawDeg, pitchDeg, d);
            float yaw = (float)(-Math.Atan(x / d) * 180 / Math.PI), pitch = (float)(Math.Atan(y / d) * 180 / Math.PI);
            c.SetOverlayTransformDeviceRelative(calDot, 0, Transform((float)x, (float)y, (float)-d, pitch, yaw));
        }

        /// <summary>
        /// 2026-12-20: the dot moved only when the script was stepped, 20 times a second, so a following dot went in small jumps. A
        /// thread of its own now asks the script where the dot is every few milliseconds (<see cref="IEyeScript.DotAt"/>) and moves
        /// it, for as long as that script is up; the text, voice, beeps and textures stay on the 50 ms step.
        /// </summary>
        void StartEyeDotMover(IEyeScript script)
        {
            new Thread(() => EyeDotLoop(script)) { IsBackground = true, Name = "Eye dot", Priority = ThreadPriority.AboveNormal }.Start();
        }

        const double EyeDotEveryMs = 4;
        volatile double[] eyeSteppedDot; // yaw, pitch, distance of the last step's dot; null with no dot

        void EyeDotLoop(IEyeScript script)
        {
            var timer = WaitTimer.TryCreate();
            double lastYaw = double.NaN, lastPitch = 0, lastDist = double.NaN, lastWidthDist = double.NaN;
            try
            {
                while (eyeOpen && eyeScript == script)
                {
                    var dot = script.DotAt(EyeEngine.Now);
                    var stepped = eyeSteppedDot;
                    if (!dot.HasValue && stepped != null) dot = (stepped[0], stepped[1], stepped[2]);
                    if (dot.HasValue && Volatile.Read(ref eyeDotShown) && (dot.Value.Yaw != lastYaw || dot.Value.Pitch != lastPitch || dot.Value.DistM != lastDist))
                    {
                        var (yawDeg, pitchDeg, dm) = dot.Value;
                        double d = dm > 0 ? dm : DotDistance;
                        lock (link.Gate)
                        {
                            var c = link.Client;
                            if (c == null || c != eyeOwner || !eyeOpen || eyeScript != script) return;
                            if (d != lastWidthDist) { lastWidthDist = d; c.SetOverlayWidthInMeters(calDot, (float)(d * 2 * DotHalfTan)); }
                            PlaceEyeDot(c, yawDeg, pitchDeg, d);
                        }
                        lastYaw = yawDeg; lastPitch = pitchDeg; lastDist = dm;
                    }
                    if (timer != null && timer.Arm(EyeDotEveryMs)) timer.WaitOne(); else Thread.Sleep((int)EyeDotEveryMs);
                }
            }
            catch (Exception e) { Report("eye-dot:" + e.GetType().Name, "The recording's dot stopped moving smoothly: " + e.Message); }
            finally { timer?.Dispose(); }
        }

        /// <summary>The last script's End, on the thread pool; the app's shutdown waits for it (<see cref="Dispose"/>).</summary>
        Task eyeEnding;
        /// <summary>How long closing the app waits for a recording to be closed off.</summary>
        static readonly TimeSpan EyeEndWait = TimeSpan.FromSeconds(15);

        /// <summary>Takes the overlays down and hands the script its end (on the thread pool: a recording's last frames are written then).</summary>
        void EndEye(bool aborted, string reason)
        {
            var s = eyeScript;
            eyeScript = null; eyeStop = null;
            if (eyeOpen)
            {
                eyeOpen = false;
                lock (link.Gate)
                {
                    var c = link.Client;
                    if (c != null && c == owner) foreach (var h in new[] { calBack, calDot, calText, calHome, calCursor }) if (h != 0) c.HideOverlay(h);
                }
                Drop(ref eyeTextTexture); eyeTextPixels = null; eyeOwner = null;
            }
            if (s != null) eyeEnding = Task.Run(() => { try { s.End(aborted, reason); } catch (Exception e) { Ui(() => model.Log("Eye " + s.Name.ToLowerInvariant() + ": " + e.Message)); } });
            Ui(() => { Raise(nameof(EyeSessionOpen)); SyncKeys(); });
        }

        // ------------------------------------------------------------ continue and back

        public enum CalAction { Confirm, Back }

        GlobalHotKey[] calKeys;

        /// <summary>Keys are watched only while a script is up (UI thread).</summary>
        void SyncKeys()
        {
            bool want = eyeScript != null;
            if (want == (calKeys != null)) return;
            if (!want) { foreach (var k in calKeys) k.Dispose(); calKeys = null; return; }
            GlobalHotKey Key(int vk, CalAction a) { var k = new GlobalHotKey(); k.Watch(vk); k.Pressed += () => KeyAction(a); return k; }
            calKeys = new[] { Key(VkEnter, CalAction.Confirm), Key(VkBack, CalAction.Back), Key(VkEscape, CalAction.Back) };
        }

        void KeyAction(CalAction a)
        {
            // With a window of the app in front, the window takes the key itself (EyeWindowKeys): one keystroke, one action.
            // A user who paused is likely typing elsewhere.
            var script = eyeScript;
            if (script == null || AppInFront() || !EyeScriptRun.KeyCounts(script.Waiting, script.PausedSince, EyeEngine.Now, false, GetForegroundWindow(), eyeBreakWindow)) return;
            worker.BeginInvoke(new Action(() => Dispatch(a)));
        }

        [DllImport("user32")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32")] static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);

        static bool AppInFront()
        {
            GetWindowThreadProcessId(GetForegroundWindow(), out uint process);
            using (var me = Process.GetCurrentProcess()) return process == me.Id;
        }

        /// <summary>The window in front when the script's current break began; its Enter and Backspace count however long the break lasts.</summary>
        IntPtr eyeBreakWindow;
        bool eyeAtBreak;

        /// <summary>After each step of the script (worker thread).</summary>
        void TrackBreak(IEyeScript s)
        {
            bool atBreak = s.Waiting && double.IsNaN(s.PausedSince);
            if (atBreak && !eyeAtBreak) eyeBreakWindow = GetForegroundWindow();
            eyeAtBreak = atBreak;
        }

        /// <summary>One place that acts (worker thread): back pauses, or (paused a while, or a script that cannot) ends; confirm continues.</summary>
        void Dispatch(CalAction a)
        {
            if (!eyeOpen) return;
            var s = eyeScript;
            if (a == CalAction.Confirm) s?.Continue();
            else if (s != null && !s.Back()) eyeStop = "stopped in the headset";
        }

        readonly ToolInput toolInput = new ToolInput(); bool inputTried;

        void SetupInput(OpenVrClient c)
        {
            if (inputTried) return;
            inputTried = true;
            if (!c.HasInput) { Report("input", "SteamVR Input is not available; use the keyboard or the Continue button on the Eye page."); return; }
            string manifest;
            try { manifest = WriteActionManifest(); }
            catch (Exception e) { Report("input", "The controller bindings could not be written: " + e.Message); return; }
            ulong set = 0, confirm = 0, back = 0;
            int error = c.SetActionManifest(manifest);
            if (error == 0) error = c.GetActionHandle(ActionSet, true, out set);
            if (error == 0) error = c.GetActionHandle(ActionSet + "/in/confirm", false, out confirm);
            if (error == 0) error = c.GetActionHandle(ActionSet + "/in/back", false, out back);
            if (error != 0) { Report("input", "SteamVR Input did not accept the controller actions (input error " + error + "); use the keyboard or the Continue button on the Eye page."); return; }
            toolInput.Register(set, confirm, back);
        }

        /// <summary>A recording or calibration takes the controller buttons while the SteamVR dashboard is not over it.</summary>
        bool InputWanted => eyeOpen && !dashOpen;

        /// <summary>Every tick: the set active while a script wants it, given back at once otherwise; a press is carried out.</summary>
        void SyncInput(OpenVrClient c)
        {
            var press = toolInput.Tick(c, InputWanted, out int error);
            if (error != 0)
            {
                if (toolInput.Active && InputWanted) Report("inputupdate", "SteamVR Input refused to update the controller actions (input error " + error + ").");
                else if (toolInput.Active) Report("inputrelease", "SteamVR Input did not give the controller buttons back (input error " + error + "); retrying.");
            }
            if (press.HasValue) Dispatch(press.Value);
        }

        void ReleaseUnwantedInput()
        {
            lock (link.Gate) { var c = link.Client; if (c != null && c == owner && !InputWanted) toolInput.Release(c); }
        }

        /// <summary>
        /// The app's SteamVR Input action set, active only while a script wants it and given back at once otherwise, so A and B
        /// stay the game's the rest of the time.
        /// </summary>
        public sealed class ToolInput
        {
            /// <summary>k_nActionSetOverlayGlobalPriorityMin, only while a script runs: the lowest priority that takes the bound
            /// buttons from the game. Only the bound buttons are taken.</summary>
            public const int Priority = 0x01000000;

            ulong set, confirm, back;

            /// <summary>The set was made active (or SteamVR was asked to) and has not been given back since.</summary>
            public bool Active { get; private set; }

            public void Register(ulong set, ulong confirm, ulong back)
            {
                this.set = set; this.confirm = confirm; this.back = back;
            }

            /// <summary>Once per tick (50 ms). While wanted, the set is made active for the tick and a press is read; otherwise the
            /// set is given back if it was active. error: SteamVR's input error of a call that failed, else 0.</summary>
            public CalAction? Tick(IActionInput c, bool wanted, out int error)
            {
                if (!wanted || set == 0) { error = Release(c); return null; }
                Active = true; // also when SteamVR refuses: it may have taken the set all the same, so it is given back on close
                error = c.UpdateActionState(set, Priority);
                if (error != 0) return null;
                if (c.DigitalPressed(confirm, out _)) return CalAction.Confirm;
                if (c.DigitalPressed(back, out _)) return CalAction.Back;
                return null;
            }

            /// <summary>Gives the buttons back: an UpdateActionState with no sets, else the set at priority 0 (which takes no input
            /// from other applications). Active stays true (and the next tick tries again) only if both calls failed.</summary>
            public int Release(IActionInput c)
            {
                if (!Active) return 0;
                int error = c.ReleaseActionSets();
                if (error == 0 || c.UpdateActionState(set, 0) == 0) Active = false;
                return error;
            }

            /// <summary>The connection is gone: SteamVR drops the set with it, and these handles are no longer valid.</summary>
            public void Forget() { set = confirm = back = 0; Active = false; }
        }

        /// <summary>The action manifest and its default bindings (Index, Touch, Vive wands), by file name. Only continue and back
        /// are bound, each to a button.</summary>
        public static Dictionary<string, string> ActionFiles()
        {
            string Bindings(string type, List<(string Path, string Mode, string Output)> sources)
            {
                var items = new List<string>();
                foreach (var s in sources)
                    items.Add("        { \"path\": \"" + s.Path + "\", \"mode\": \"" + s.Mode + "\", \"inputs\": { \"click\": { \"output\": \"" + ActionSet + "/in/" + s.Output + "\" } } }");
                return "{\n  \"controller_type\": \"" + type + "\",\n  \"name\": \"Pimax Eye Tracker\",\n  \"bindings\": {\n    \"" + ActionSet + "\": {\n      \"sources\": [\n" +
                       string.Join(",\n", items) + "\n      ]\n    }\n  }\n}";
            }
            var knuckles = new List<(string, string, string)>();
            var touch = new List<(string, string, string)>();
            var wands = new List<(string, string, string)>();
            foreach (var h in new[] { "left", "right" })
            {
                string input = "/user/hand/" + h + "/input/";
                knuckles.Add((input + "a", "button", "confirm"));
                knuckles.Add((input + "b", "button", "back"));
                touch.Add((input + (h == "right" ? "a" : "x"), "button", "confirm"));
                touch.Add((input + (h == "right" ? "b" : "y"), "button", "back"));
                wands.Add((input + "trigger", "trigger", "confirm"));
                wands.Add((input + "application_menu", "button", "back"));
            }
            return new Dictionary<string, string>
            {
                ["actions.json"] = @"{
  ""default_bindings"": [
    { ""controller_type"": ""knuckles"", ""binding_url"": ""bindings_knuckles.json"" },
    { ""controller_type"": ""oculus_touch"", ""binding_url"": ""bindings_oculus_touch.json"" },
    { ""controller_type"": ""vive_controller"", ""binding_url"": ""bindings_vive_controller.json"" }
  ],
  ""actions"": [
    { ""name"": """ + ActionSet + @"/in/confirm"", ""type"": ""boolean"" },
    { ""name"": """ + ActionSet + @"/in/back"", ""type"": ""boolean"" }
  ],
  ""action_sets"": [ { ""name"": """ + ActionSet + @""", ""usage"": ""leftright"" } ],
  ""localization"": [ {
    ""language_tag"": ""en_US"",
    """ + ActionSet + @""": ""Pimax Eye Tracker"",
    """ + ActionSet + @"/in/confirm"": ""Continue"",
    """ + ActionSet + @"/in/back"": ""Pause / stop""
  } ]
}",
                ["bindings_knuckles.json"] = Bindings("knuckles", knuckles),
                ["bindings_oculus_touch.json"] = Bindings("oculus_touch", touch),
                ["bindings_vive_controller.json"] = Bindings("vive_controller", wands),
            };
        }

        /// <summary>Writes ActionFiles to DreamAirEye\input, where SteamVR reads them; returns the manifest's path.</summary>
        static string WriteActionManifest()
        {
            string dir = Path.Combine(Paths.Data, "input"); Directory.CreateDirectory(dir);
            foreach (var f in ActionFiles()) File.WriteAllText(Path.Combine(dir, f.Key), f.Value);
            return Path.Combine(dir, "actions.json");
        }

        // ------------------------------------------------------------ images (worker thread)

        void Ui(Action a) => uiThread.BeginInvoke(a);

        void Report(string kind, string text)
        {
            lock (reported) if (!reported.Add(kind)) return;
            Ui(() => model.Log(text));
        }

        static void Drop(ref SharedTexture texture) { texture?.Dispose(); texture = null; }

        /// <summary>3×4 row-major transform: rotate about X (pitch, degrees) then Y (yaw), then translate.</summary>
        public static float[] Transform(float x, float y, float z, float pitchDeg, float yawDeg)
        {
            double p = pitchDeg * Math.PI / 180, w = yawDeg * Math.PI / 180;
            float cp = (float)Math.Cos(p), sp = (float)Math.Sin(p), cy = (float)Math.Cos(w), sy = (float)Math.Sin(w);
            // R = Ry(yaw) · Rx(pitch)
            return new[] { cy, sy * sp, sy * cp, x,
                           0f, cp, -sp, y,
                           -sy, cy * sp, cy * cp, z };
        }

        /// <summary>Per thread: a render target and a pixel buffer per image size, reused for every image of that size (a new
        /// RenderTargetBitmap per image makes WPF force full garbage collections). The returned pixels are valid until the next
        /// image of the same size on the same thread.</summary>
        [ThreadStatic] static Dictionary<long, (RenderTargetBitmap Target, byte[] Pixels)> targets;

        static byte[] Render(int w, int h, Action<DrawingContext> draw)
        {
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen()) draw(dc);
            RenderTargetBitmap bitmap; byte[] px;
            if (w * h <= MaxTexturePixels)
            {
                long key = (long)w << 32 | (uint)h;
                if (targets == null) targets = new Dictionary<long, (RenderTargetBitmap, byte[])>();
                if (targets.TryGetValue(key, out var t)) t.Target.Clear();
                else targets[key] = t = (new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32), new byte[w * h * 4]);
                bitmap = t.Target; px = t.Pixels;
            }
            else { bitmap = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32); px = new byte[w * h * 4]; }
            bitmap.Render(visual);
            bitmap.CopyPixels(px, w * 4, 0);
            return px;
        }

        /// <summary>Hands the image to SteamVR through a shared D3D11 texture (two used in turn, so the compositor never samples one
        /// mid-copy), or SetOverlayRaw; failures and slow calls are logged once.</summary>
        void Present(ulong handle, ref SharedTexture texture, int w, int h, byte[] bgra, bool raw = false)
        {
            if (!raw && texture == null && !textureUnavailable)
            {
                texture = SharedTexture.TryCreate(w, h, out var reason);
                if (texture == null) { textureUnavailable = true; Report("d3d", "Overlays fall back to SetOverlayRaw: " + reason); }
            }
            var watch = Stopwatch.StartNew();
            int error;
            lock (link.Gate)
            {
                var c = link.Client;
                if (c == null || c != owner || handle == 0) return;
                if (!raw && texture != null) { texture.Update(bgra); error = c.SetOverlayTextureD3D11(handle, texture.Handle); }
                else
                {
                    for (int i = 0; i < bgra.Length; i += 4) { byte b = bgra[i]; bgra[i] = bgra[i + 2]; bgra[i + 2] = b; } // BGRA → RGBA
                    var pin = GCHandle.Alloc(bgra, GCHandleType.Pinned);
                    try { error = c.SetOverlayRaw(handle, pin.AddrOfPinnedObject(), w, h); } finally { pin.Free(); }
                }
            }
            if (error != 0) Report("present" + error, "SteamVR rejected an overlay image (overlay error " + error + ").");
            if (watch.ElapsedMilliseconds > 250) Report("slow", "SteamVR took " + watch.ElapsedMilliseconds + " ms to accept an overlay image.");
        }

        void FadeTo(uint colour) { if (colour == backColour) return; fadeFrom = backColour; fadeStart = calClock.ElapsedMilliseconds; backColour = colour; }

        void StepFade()
        {
            double t = Math.Min(1, (calClock.ElapsedMilliseconds - fadeStart) / 1500.0);
            uint a = fadeFrom, b = backColour;
            byte Mix(int shift) => (byte)Math.Round(((a >> shift) & 255) * (1 - t) + ((b >> shift) & 255) * t);
            PaintBack(0xFF000000u | (uint)Mix(16) << 16 | (uint)Mix(8) << 8 | Mix(0), once: t >= 1);
            if (t >= 1) fadeFrom = 0;
        }

        /// <summary>The backdrop: a shared texture updated in place while it fades; the last image of a fade (or a single paint) also
        /// goes up raw, so it is shown for sure.</summary>
        void PaintBack(uint argb, bool once = false)
        {
            var px = new byte[16 * 16 * 4];
            for (int i = 0; i < px.Length; i += 4) { px[i] = (byte)argb; px[i + 1] = (byte)(argb >> 8); px[i + 2] = (byte)(argb >> 16); px[i + 3] = 255; }
            Present(calBack, ref calBackTexture, 16, 16, px, raw: once);
        }

        // ------------------------------------------------------------ drawing

        static readonly FontFamily Archivo = FontFiles.Archivo();
        static readonly Typeface Face = new Typeface(Archivo, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        static readonly Typeface Bold = new Typeface(Archivo, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
        static Brush B(uint argb) { var b = new SolidColorBrush(Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb)); b.Freeze(); return b; }
        static readonly Brush Text = B(0xFFE1E1E1), Dim = B(0xFF9E9E9E), Faint = B(0xFF757575), Accent = B(0xFFBB86FC), BrightDim = B(0xFF3A3A3A);
        static Pen P(Brush b, double w) { var p = new Pen(b, w); p.Freeze(); return p; }

        static FormattedText T(string s, double size, Brush brush, bool bold = false) =>
            new FormattedText(s, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, bold ? Bold : Face, size, brush, 1.0);

        /// <summary>The dot: a ring 0.8° in radius (times the settle scale, up to 3) round a filled centre of 0.22°; black on a
        /// bright background (<paramref name="bright"/>).</summary>
        static void DrawEyeDot(DrawingContext dc, double scale, bool bright = false)
        {
            double pxPerDeg = DotPx / (2 * Math.Atan(DotHalfTan) * 180 / Math.PI);
            var c = new Point(DotPx / 2.0, DotPx / 2.0);
            double ring = 0.8 * scale * pxPerDeg, inner = 0.22 * pxPerDeg;
            dc.DrawEllipse(null, new Pen(bright ? Brushes.Black : Accent, Math.Max(2, ring * 0.25)), c, ring, ring);
            dc.DrawEllipse(bright ? Brushes.Black : Brushes.White, null, c, inner, inner);
        }

        /// <summary>The text overlay as an image of its own (premultiplied BGRA), for checking its layout without a headset.
        /// <paramref name="below"/>: as placed below eye level.</summary>
        public static (int Width, int Height, byte[] Bgra) RenderEyeText(EyePrompt p, bool below = false) =>
            (EyeTextW, EyeTextH, (byte[])Render(EyeTextW, EyeTextH, dc => DrawEyeText(dc, p, below)).Clone());

        /// <summary>The dot's overlay as an image of its own, likewise.</summary>
        public static (int Width, int Height, byte[] Bgra) RenderEyeDot(double scale, bool bright = false) =>
            (DotPx, DotPx, (byte[])Render(DotPx, DotPx, dc => DrawEyeDot(dc, scale, bright)).Clone());

        /// <summary>
        /// The prompt and its countdown; with an eyelid guide or a headset push's arrow the picture sits on the left. The small status
        /// and input lines take the strip on the side away from eye level (<paramref name="below"/>: the bottom), so they never come
        /// nearer the dot than the prompt does. Black and dark grey on a bright background.
        /// </summary>
        static void DrawEyeText(DrawingContext dc, EyePrompt p, bool below)
        {
            bool bright = p.Background > 0.5;
            double top = below ? 0 : EyeSmallH;
            double left = 40, width = EyeTextW - 80;
            var picture = new Rect(30, top + (EyeMainH - LidGuideH) / 2, LidGuideW, LidGuideH);
            if (p.HasLid)
            {
                // in steps of 0.05, as the overlay is redrawn
                LidGuidePicture.Draw(dc, picture, Math.Round(p.Lid * 20) / 20, Accent, (s, size) => T(s, size, Text, true));
                left = LidGuideW + 60; width = EyeTextW - left - 40;
            }
            else if (p.Arrow != 0)
            {
                PushArrowPicture.Draw(dc, picture, p.Arrow, p.ArrowPhase, Accent, Dim, (s, size, b) => T(s, size, b, true));
                left = LidGuideW + 60; width = EyeTextW - left - 40;
            }
            var t = T(p.Text ?? "", 40, bright ? Brushes.Black : Text, true);
            t.MaxTextWidth = width; t.TextAlignment = TextAlignment.Center;
            FormattedText big = null;
            if (!string.IsNullOrEmpty(p.Countdown))
            {
                big = T(p.Countdown, char.IsDigit(p.Countdown[0]) ? 72 : 40, bright ? Brushes.Black : Accent, true);
                big.MaxTextWidth = width; big.TextAlignment = TextAlignment.Center;
            }
            double total = t.Height + (big != null ? big.Height + 8 : 0), y = top + Math.Max(0, (EyeMainH - total) / 2);
            dc.DrawText(t, new Point(left, y));
            if (big != null) dc.DrawText(big, new Point(left, y + t.Height + 8));

            var small = new List<FormattedText>();
            void Small(string line, Brush brush)
            {
                var f = T(line, 28, brush);
                f.MaxTextWidth = EyeTextW - 80; f.TextAlignment = TextAlignment.Center;
                small.Add(f);
            }
            if (!string.IsNullOrEmpty(p.Status)) Small(p.Status, bright ? Brushes.Black : Text);
            foreach (var line in p.Inputs ?? new string[0]) Small(line, bright ? BrightDim : Dim);
            // against the prompt's side of the strip, so the lines read as one block with it
            double h = 0; foreach (var f in small) h += f.Height;
            double at = below ? EyeMainH : Math.Max(0, EyeSmallH - h);
            foreach (var f in small) { dc.DrawText(f, new Point(40, at)); at += f.Height; }
        }

        /// <summary>
        /// The gaze check's crosses (panel yaw, pitch in degrees): every 10° across to ±30° and every 10° up and down to ±20°.
        /// </summary>
        public static IEnumerable<(int Yaw, int Pitch)> WallMarks()
        {
            for (int h = -30; h <= 30; h += 10)
                for (int v = -20; v <= 20; v += 10) yield return (h, v);
        }

        /// <summary>Reference crosses (<see cref="WallMarks"/>), each in a circle 1° in radius, labelled on the axes.</summary>
        static void DrawMarkers(DrawingContext dc)
        {
            double scale = MarkPx / (2 * MarkHalfTan);
            Point At(double h, double v) => new Point(MarkPx / 2.0 + Math.Tan(h * Math.PI / 180) * scale, MarkPx / 2.0 - Math.Tan(v * Math.PI / 180) * scale);
            double deg = Math.Tan(Math.PI / 180) * scale, arm = .6 * deg;
            var cross = P(Dim, 2); var ring = P(Faint, 1.5);
            foreach (var (h, v) in WallMarks())
            {
                var p = At(h, v);
                dc.DrawEllipse(null, ring, p, deg, deg);
                dc.DrawLine(cross, new Point(p.X - arm, p.Y), new Point(p.X + arm, p.Y));
                dc.DrawLine(cross, new Point(p.X, p.Y - arm), new Point(p.X, p.Y + arm));
                string label = v == 0 && h != 0 ? Math.Abs(h) + "°" : h == 0 && v != 0 ? Math.Abs(v) + "°" : null;
                if (label != null) { var t = T(label, 15, Faint); dc.DrawText(t, new Point(p.X + deg + 3, p.Y + deg - 2)); }
            }
        }

        /// <summary>The live gaze ring: accent with a dark edge, so it reads on any background; open in the middle so the cross stays visible.</summary>
        static void DrawCursor(DrawingContext dc)
        {
            double deg = CursorPx / (2 * Math.Atan(CursorHalfTan) * 180 / Math.PI);
            var c = new Point(CursorPx / 2.0, CursorPx / 2.0);
            dc.DrawEllipse(null, P(B(0xC0000000), .2 * deg), c, .7 * deg, .7 * deg);
            dc.DrawEllipse(null, P(Accent, .12 * deg), c, .7 * deg, .7 * deg);
        }

        // ------------------------------------------------------------ shutdown

        public void Dispose()
        {
            if (calKeys != null) { foreach (var k in calKeys) k.Dispose(); calKeys = null; }
            EyeWindowKeys.Watch(null, null);
            // Queued rather than invoked: an Invoke that times out is cancelled, while these still run, in this order and before the
            // shutdown below, once a busy worker is free.
            bool Ends(Action action) => worker?.BeginInvoke(DispatcherPriority.Send, new Action(() => { try { action(); } catch { /* shutting down anyway */ } }))
                .Wait(TimeSpan.FromSeconds(2)) == DispatcherOperationStatus.Completed;
            // A recording still running is ended now, while the worker that would have ended it is there: it closes its files,
            // lets the cameras go and disposes its prompt check.
            Ends(() => { if (eyeScript != null) EndEye(true, "the app closed"); });
            // also one that finished just before and is still being written
            try { eyeEnding?.Wait(EyeEndWait); } catch { /* shutting down anyway */ }
            Ends(() =>
            {
                lock (link.Gate)
                {
                    var c = link.Client;
                    if (c != null && c == owner) { toolInput.Release(c); foreach (var h in new[] { calBack, calDot, calText, calHome, calCursor }) if (h != 0) c.DestroyOverlay(h); }
                }
                toolInput.Forget(); // no later tick makes the set active again before the worker stops
                calDotTexture?.Dispose(); calBackTexture?.Dispose(); calHomeTexture?.Dispose(); calCursorTexture?.Dispose(); eyeTextTexture?.Dispose();
            });
            // asked even when the worker did not answer: no further tick starts, and the one running is the last
            worker?.BeginInvokeShutdown(DispatcherPriority.Send);
            link.Want("prompts", false);
        }
    }
}
