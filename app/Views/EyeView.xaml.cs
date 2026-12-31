using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using DreamAirEye.Backend;
using DreamAirEye.Overlay;

namespace DreamAirEye.Views
{
    /// <summary>The live gaze (the Eye page's Live view): rings around the centre, the gaze point with a short fading trail, a dashed
    /// ring while gaze is held through a blink. Mapping x/-z, y/-z.</summary>
    public sealed class GazePlot : FrameworkElement
    {
        public bool Valid, Held; public float X, Y; public string Message = "";
        readonly System.Collections.Generic.List<Point> trail = new System.Collections.Generic.List<Point>();
        const int TrailLength = 26;
        static readonly Pen Rule = FreezePen(new Pen(new SolidColorBrush(Color.FromRgb(0x2A, 0x2A, 0x2A)), 1));
        static readonly Brush Live = Freeze(new SolidColorBrush(Color.FromRgb(0x03, 0xDA, 0xC6)));
        static readonly Pen HeldRing = FreezePen(new Pen(new SolidColorBrush(Color.FromRgb(0xE1, 0xE1, 0xE1)), 1.5) { DashStyle = new DashStyle(new double[] { 2, 1.4 }, 0) });
        static readonly Pen LostRing = FreezePen(new Pen(new SolidColorBrush(Color.FromRgb(0xCF, 0x66, 0x79)), 1.5) { DashStyle = new DashStyle(new double[] { 2, 1.4 }, 0) });
        static readonly Brush Label = Freeze(new SolidColorBrush(Color.FromRgb(0x75, 0x75, 0x75)));
        static Brush Freeze(Brush b) { b.Freeze(); return b; }
        static Pen FreezePen(Pen p) { p.Freeze(); return p; }

        /// <summary>Takes the newest sample: a valid, not-held point extends the trail; no gaze clears it.</summary>
        public void Push(bool valid, bool held, float x, float y)
        {
            Valid = valid; Held = held; X = x; Y = y;
            if (!valid) trail.Clear();
            else if (!held) { trail.Add(new Point(x, y)); if (trail.Count > TrailLength) trail.RemoveAt(0); }
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            double w = ActualWidth, h = ActualHeight;
            if (w <= 0 || h <= 0) return;
            double cx = w / 2, cy = h / 2, r = Math.Max(20, Math.Min(cy - 14, cx - 56));
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h));
            foreach (double k in new[] { 1, .66, .33 }) dc.DrawEllipse(null, Rule, new Point(cx, cy), r * k, r * k);
            dc.DrawLine(Rule, new Point(cx - r - 20, cy), new Point(cx + r + 20, cy));
            dc.DrawLine(Rule, new Point(cx, cy - r), new Point(cx, cy + r));
            double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            var right = Make("Right", dpi); dc.DrawText(right, new Point(cx + r + 24, cy - right.Height / 2));
            var left = Make("Left", dpi); dc.DrawText(left, new Point(cx - r - 24 - left.Width, cy - left.Height / 2));
            var up = Make("Up", dpi); dc.DrawText(up, new Point(cx - up.Width / 2, cy - r - up.Height - 2));
            Point At(Point g) => new Point(Math.Max(cx - r, Math.Min(cx + r, cx + g.X * r * .8)), Math.Max(cy - r, Math.Min(cy + r, cy - g.Y * r * .8)));
            for (int i = 1; i < trail.Count; i++)
            {
                var pen = new Pen(Live, 1.5) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
                dc.PushOpacity((double)i / trail.Count * .7);
                dc.DrawLine(pen, At(trail[i - 1]), At(trail[i]));
                dc.Pop();
            }
            if (Valid)
            {
                var p = At(new Point(X, Y));
                if (Held) dc.DrawEllipse(null, HeldRing, p, 7, 7); else dc.DrawEllipse(Live, null, p, 7, 7);
            }
            else
            {
                // Lost (gaze stopped arriving): a dashed danger ring at the centre. Not running: a muted ring and the message.
                bool notRunning = Message.Length > 0;
                dc.DrawEllipse(null, notRunning ? Rule : LostRing, new Point(cx, cy), 7, 7);
                if (notRunning) { var m = Make(Message, dpi); dc.DrawText(m, new Point(cx - m.Width / 2, cy + 14)); }
            }
        }

        static FormattedText Make(string s, double dpi) =>
            new FormattedText(s, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal), 13, Label, dpi);
    }

    /// <summary>The Eye page's tabs, in their order.</summary>
    public enum EyeTab { Everyday, Training, Outputs }

    /// <summary>One entry of the tab strip in the window's header (Theme.xaml "TitleTabs" shows Title).</summary>
    public sealed class PageTab
    {
        public PageTab(EyeTab tab, string title) { Tab = tab; Title = title; }
        public EyeTab Tab { get; }
        public string Title { get; }
    }

    /// <summary>The Eye page (EyeView.xaml) over an <see cref="EyeHost"/>; the in-headset prompts' state from <see cref="HeadsetOverlays"/>.</summary>
    public partial class EyeView : UserControl
    {
        public static readonly IReadOnlyList<PageTab> Tabs = new[]
        {
            new PageTab(EyeTab.Everyday, "Everyday"), new PageTab(EyeTab.Training, "Record and train"), new PageTab(EyeTab.Outputs, "Games and VRChat"),
        };

        // The tab shown (kept while the app runs) and the card the running or last session was started from.
        EyeTab shownTab = EyeTab.Everyday; ContentControl sessionHome;
        readonly AppModel model; readonly EyeHost engine; readonly HeadsetOverlays overlays; readonly DispatcherTimer timer;
        // Updates per second: the engine's frame number, differenced over at least a second.
        DateTime rateAt = DateTime.MinValue; long rateSamples = -1; string rateText = "–";
        // The engine's eye images (EyeLiveView): on the Live view's Eye images tab, or in their own window.
        EyeLiveView liveView;
        bool poppedOut;
        // "Make Baballonia mouth only": shown while Baballonia's settings take the eyes; checked again when the module list changes.
        string seenModules;

        public EyeView(AppModel model, HeadsetOverlays overlays) : this(model, model.Eye, overlays) { }

        /// <summary>The page over a given engine host (AppTests: a Dream Air without a headset); overlays may be null there.</summary>
        public EyeView(AppModel model, EyeHost engine, HeadsetOverlays overlays = null)
        {
            this.model = model; this.engine = engine; this.overlays = overlays;
            InitializeComponent();
            DataContext = model;
            AboutText.Text = AppInfo.Name + " " + AppInfo.Version + ". Based on Dream Air Eye Tracking by Venti, used with permission. Open source (GPL-3.0): github.com/KanaiCasual/pimax-eye-tracker";
            foreach (var part in new FrameworkElement[] { SourcePart, RunRow, ReconnectRow, ConnectionNote, StatusPart, ModelPart, ModelsSection, ModulePart, IpdRow }) part.DataContext = engine;
            QuickPart.DataContext = SessionNotice.DataContext = TrainingCards.DataContext = LidPart.DataContext = CalibrationSections.DataContext = CheckReport.DataContext = engine.Training;
            LidRangesHost.Content = new EyeLidRanges(engine);
            sessionHome = CalibrateSession;
            PlaceTools();
            SectionDescription(RecentreRow, DreamAirEye.Eye.EyeSections.Recentre);
            SectionDescription(NeutralRow, DreamAirEye.Eye.EyeSections.Neutral);
            // A part started in the list, or a check, shows its notice on Record and train, under the full session.
            CalibrationSections.AddHandler(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, new RoutedEventHandler((s, e) => SessionIn(TrainingSession)));
            CheckReport.AddHandler(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, new RoutedEventHandler((s, e) => SessionIn(TrainingSession)));
            ImagesTab.IsChecked = engine.LiveViewShown;
            timer = new DispatcherTimer(TimeSpan.FromMilliseconds(33), DispatcherPriority.Render, (s, e) => Refresh(), Dispatcher);
            timer.Stop();
            model.PropertyChanged += (s, e) => { if (e.PropertyName == nameof(AppModel.HeadsetText)) ShowHeadset(); };
            if (overlays != null) overlays.PropertyChanged += (s, e) => { if (e.PropertyName == nameof(HeadsetOverlays.Status)) ShowPrompts(); };
            Loaded += (s, e) =>
            {
                engine.PropertyChanged += OnEngineChanged; engine.Training.PropertyChanged += OnTrainingChanged;
                ShowBabbleButton(); PlaceTools(); PlaceNotice();
            };
            Unloaded += (s, e) => { engine.PropertyChanged -= OnEngineChanged; engine.Training.PropertyChanged -= OnTrainingChanged; };
            ShowHeadset(); ShowPrompts();
            Refresh();
        }

        public void Shown() { timer.Start(); }
        public void Hidden() { timer.Stop(); }

        /// <summary>Shows one tab's panel. The live eye images stop by themselves while theirs is collapsed (EyeLiveView.IsVisibleChanged).</summary>
        public void ShowTab(EyeTab tab)
        {
            if (tab == shownTab) return;
            shownTab = tab;
            EverydayTab.Visibility = tab == EyeTab.Everyday ? Visibility.Visible : Visibility.Collapsed;
            TrainingTab.Visibility = tab == EyeTab.Training ? Visibility.Visible : Visibility.Collapsed;
            OutputsTab.Visibility = tab == EyeTab.Outputs ? Visibility.Visible : Visibility.Collapsed;
            Scroller.ScrollToTop();
        }

        void ShowHeadset() => HeadsetValue.Text = model.HeadsetText;
        void ShowPrompts() => PromptState.Text = overlays?.Status ?? "–";

        /// <summary>The live gaze from the engine's newest output, every 33 ms while the page shows.</summary>
        void Refresh()
        {
            if (!engine.TryEngineGaze(out var o))
            {
                GazeState.Style = (Style)FindResource("MidValue");
                GazeState.Foreground = (Brush)FindResource("B.Text");
                GazeState.Text = "Not running";
                GazeSub.Text = "The gaze shows while the engine runs.";
                Plot.Message = "No gaze";
                Plot.Push(false, false, 0, 0);
                rateSamples = -1; rateText = "–";
                Rate.Text = rateText; Age.Text = "–"; AgeUnit.Text = "";
                Stats.Text = "The engine is not running.";
                return;
            }
            bool valid = GazeView.TryPlot(o, out float px, out float py);
            GazeState.Style = (Style)FindResource("BigValue");
            GazeState.Foreground = (Brush)FindResource(o.Frame == 0 || valid ? "B.Text" : "B.Danger");
            GazeState.Text = o.Frame == 0 ? "Waiting" : valid ? "Tracking" : "Lost";
            GazeSub.Text = o.Frame == 0 ? "The engine runs; no frame yet." : valid ? "" : "No valid gaze. Normal while your eyes are closed.";
            GazeSub.Visibility = GazeSub.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            Plot.Message = "";
            Plot.Push(valid, false, px, py);

            var now = DateTime.UtcNow;
            if (rateSamples < 0 || o.Frame < rateSamples) { rateSamples = o.Frame; rateAt = now; }
            else if ((now - rateAt).TotalSeconds >= 1)
            {
                rateText = Math.Round((o.Frame - rateSamples) / (now - rateAt).TotalSeconds).ToString("0");
                rateSamples = o.Frame; rateAt = now;
            }
            Rate.Text = rateText;
            double ageMs = (DreamAirEye.Eye.EyeEngine.Now - o.T) * 1000;
            if (o.Frame == 0) { Age.Text = "–"; AgeUnit.Text = ""; }
            else if (ageMs < 1000) { Age.Text = Math.Max(0, ageMs).ToString("0"); AgeUnit.Text = " ms ago"; }
            else { Age.Text = (ageMs / 1000).ToString(ageMs < 10000 ? "0.0" : "0"); AgeUnit.Text = " s ago"; }
            Stats.Text = "Frame " + o.Frame + (o.GazeValid ? "" : ", gaze not valid") + Environment.NewLine +
                         "Left " + (o.PresentL ? o.LeftYaw.ToString("F1") + "°, " + o.LeftPitch.ToString("F1") + "°" : "not seen") +
                         "   right " + (o.PresentR ? o.RightYaw.ToString("F1") + "°, " + o.RightPitch.ToString("F1") + "°" : "not seen");
        }

        void OnOpenData(object sender, RoutedEventArgs e)
        {
            Directory.CreateDirectory(Paths.Data);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Paths.Data) { UseShellExecute = true });
        }

        void OnTrainingChanged(object sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(EyeTraining.SessionRunning)) PlaceNotice();
            else if (e.PropertyName == nameof(EyeTraining.ToolsButtonText)) PlaceTools();
        }

        /// <summary>The training tools' row: above Training until the tools are downloaded (they come first then), under it after.</summary>
        void PlaceTools()
        {
            var rows = TrainingRows.Children;
            int at = engine.Training.Toolchain.Ready ? rows.Count - 1 : 0;
            if (rows.IndexOf(ToolsRow) == at) return;
            rows.Remove(ToolsRow);
            rows.Insert(at, ToolsRow);
        }

        void OnEngineChanged(object sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(EyeHost.OtherModulesText) && engine.OtherModulesText != seenModules) ShowBabbleButton();
        }

        // ------------------------------------------------------------ live view: the gaze, or the engine's eye images (here or in their own window)

        void OnLiveTab(object sender, RoutedEventArgs e)
        {
            if (ImagesPane == null) return; // GazeTab's IsChecked while the page is built
            bool images = ImagesTab.IsChecked == true;
            engine.LiveViewShown = images;
            if (images && liveView == null) liveView = new EyeLiveView(engine);
            GazePane.Visibility = images ? Visibility.Collapsed : Visibility.Visible;
            ImagesPane.Visibility = images ? Visibility.Visible : Visibility.Collapsed;
            PlaceLive();
        }

        void OnReconnect(object sender, RoutedEventArgs e) => engine.Reconnect();

        void OnPopOut(object sender, RoutedEventArgs e)
        {
            if (liveView == null) return;
            LiveHost.Content = null; // a view has one parent
            poppedOut = EyeLiveWindow.Open(liveView, Window.GetWindow(this), () => { poppedOut = false; PlaceLive(); }).Hosts(liveView);
            PlaceLive();
        }

        void PlaceLive()
        {
            bool images = ImagesTab.IsChecked == true, here = images && !poppedOut;
            LiveHost.Content = here ? liveView : null;
            LiveHost.Visibility = LivePopOut.Visibility = here ? Visibility.Visible : Visibility.Collapsed;
            LiveAway.Visibility = images && poppedOut ? Visibility.Visible : Visibility.Collapsed;
        }

        // ------------------------------------------------------------ model and VRCFT module

        static void Show(Border box, TextBlock text, string message)
        {
            text.Text = message ?? "";
            box.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
        }
        void ShowModel(string message) => Show(ModelResultBox, ModelResultText, message);
        void ShowModule(string message) => Show(ModuleResultBox, ModuleResultText, message);

        static string PickFolder(string title, string start)
        {
            using (var d = new System.Windows.Forms.FolderBrowserDialog { Description = title, ShowNewFolderButton = false })
            {
                if (!string.IsNullOrEmpty(start) && Directory.Exists(start)) d.SelectedPath = start;
                return d.ShowDialog() == System.Windows.Forms.DialogResult.OK ? d.SelectedPath : null;
            }
        }

        void OnImport(object sender, RoutedEventArgs e)
        {
            string folder = PickFolder("Choose a folder with model.onnx (and model_meta.json, calibration.json).", null);
            if (folder != null) ShowModel(engine.ImportModel(folder));
        }

        void OnInstallModule(object sender, RoutedEventArgs e)
        {
            var r = engine.InstallModule(VrcftModule.FindInstall(), VrcftModule.VrcftRunning());
            ShowModule(r.Message + (r.Warning.Length > 0 ? " " + r.Warning : ""));
        }

        void ShowBabbleButton()
        {
            seenModules = engine.OtherModulesText;
            BabbleMouthOnly.Visibility = VrcftModule.BabbleConfigClaimingEyes(VrcftModule.CustomLibs()) != null ? Visibility.Visible : Visibility.Collapsed;
        }

        void OnBabbleMouthOnly(object sender, RoutedEventArgs e)
        {
            var r = VrcftModule.MakeBabbleMouthOnly(VrcftModule.CustomLibs(), VrcftModule.VrcftRunning());
            ShowModule(r.Message);
            engine.RefreshModules();
            ShowBabbleButton();
        }

        // ------------------------------------------------------------ recording, quick calibration and training (EyeTraining)

        /// <summary>The session notice sits on the card of the button that started it: a calibration (also the headset's) on
        /// Calibrate, a recording or check on Record and train.</summary>
        void SessionIn(ContentControl place) { sessionHome = place; PlaceNotice(); }

        /// <summary>While a session runs its Stop and Continue are above the scrolling page, in sight on every tab; its result stays
        /// on the card where it was started.</summary>
        void PlaceNotice()
        {
            var place = engine.Training.SessionRunning ? RunningSession : sessionHome;
            if (place.Content == SessionNotice) return;
            RunningSession.Content = TrainingSession.Content = CalibrateSession.Content = null;
            place.Content = SessionNotice;
        }

        void OnRecord(object sender, RoutedEventArgs e) { SessionIn(TrainingSession); engine.Training.Record(false); }
        void OnRefresh(object sender, RoutedEventArgs e) { SessionIn(TrainingSession); engine.Training.Refresh(); }
        void OnTopUp(object sender, RoutedEventArgs e) { SessionIn(TrainingSession); engine.Training.Record(true); }
        void OnQuickCalibrate(object sender, RoutedEventArgs e) { SessionIn(CalibrateSession); engine.Training.QuickCalibrate(); }
        void OnRecentre(object sender, RoutedEventArgs e) { SessionIn(CalibrateSession); engine.Training.Recentre(); }
        void OnSetNeutral(object sender, RoutedEventArgs e) { SessionIn(CalibrateSession); engine.Training.SetNeutral(); }
        void OnStopSession(object sender, RoutedEventArgs e) => engine.Training.StopSession();
        void OnContinueSession(object sender, RoutedEventArgs e) => engine.Training.ContinueSession();
        void OnPauseSession(object sender, RoutedEventArgs e) => engine.Training.PauseSession();
        void OnTrain(object sender, RoutedEventArgs e) => engine.Training.ToggleTraining();

        /// <summary>Mark your pupils: the marking window over the recordings, with the current model (on the CPU) for its hints.</summary>
        void OnMarkPupils(object sender, RoutedEventArgs e)
        {
            string typeDir = engine.TypeDir;
            string sessions = typeDir != null ? EyeModels.SessionsDir(typeDir) : null;
            if (DreamAirEye.Eye.EyeSessionFiles.Sessions(sessions).Count == 0) { ShowModel("Record a session first, then mark your pupils in it."); return; }
            ShowModel(null);
            PupilMarkerWindow.Open(sessions, engine.Training,
                () => EyeModels.HasModel(typeDir) ? new DreamAirEye.Eye.EyeModel(typeDir, "cpu", 1) : null, Window.GetWindow(this));
        }

        /// <summary>Camera crop: the live camera images with the running model's crop, and the crop for the next training.</summary>
        void OnCameraCrop(object sender, RoutedEventArgs e)
        {
            if (engine.TypeDir == null) { ShowModel("No headset type yet, so there is no crop to choose."); return; }
            ShowModel(null);
            EyeCropWindow.Open(engine, Window.GetWindow(this));
        }

        /// <summary>Recordings > Manage: the recordings, to delete ones that went wrong.</summary>
        void OnManageRecordings(object sender, RoutedEventArgs e)
        {
            string typeDir = engine.TypeDir;
            if (typeDir == null) { ShowModel("No headset type yet, so there are no recordings."); return; }
            ShowModel(null);
            EyeRecordingsWindow.Open(EyeModels.SessionsDir(typeDir), engine.Training, Window.GetWindow(this));
        }

        /// <summary>A quick row's description: what it does and when it was last done (EyeTraining.Sections).</summary>
        void SectionDescription(Controls.SettingRow row, string id)
        {
            var section = engine.Training.Sections.First(s => s.Id == id);
            var text = new System.Windows.Data.MultiBinding { StringFormat = "{0} {1}." };
            text.Bindings.Add(new System.Windows.Data.Binding(nameof(EyeSectionRow.What)) { Source = section, Mode = System.Windows.Data.BindingMode.OneWay });
            text.Bindings.Add(new System.Windows.Data.Binding(nameof(EyeSectionRow.Last)) { Source = section, Mode = System.Windows.Data.BindingMode.OneWay });
            row.SetBinding(Controls.SettingRow.DescriptionProperty, text);
        }

        /// <summary>Start over: the model, checkpoints, recordings and calibration, after a question that defaults to Cancel. The
        /// button is off while a recording, calibration or training runs (EyeTraining.CanReset).</summary>
        async void OnReset(object sender, RoutedEventArgs e)
        {
            var t = engine.Training;
            string what = t.ResetSummary;
            if (!t.CanReset || what.Length == 0 || !(Window.GetWindow(this) is MainWindow shell)) return;
            if (!await shell.ConfirmAsync("Delete model and recordings?", "This deletes " + what + " for the " + engine.TypeName + ". Settings stay. This cannot be undone.", "Delete", danger: true)) return;
            ShowModel(await t.ResetAll());
        }

        async void OnGetTools(object sender, RoutedEventArgs e)
        {
            var t = engine.Training;
            if (!t.ToolsBusy && !t.Toolchain.Installed
                && MessageBox.Show(Window.GetWindow(this), EyeToolchain.SizeWarning, "Get training tools", MessageBoxButton.OKCancel, MessageBoxImage.Information) != MessageBoxResult.OK) return;
            await t.GetTools();
        }
    }

    /// <summary>The live gaze plot's point from the engine's output.</summary>
    public static class GazeView
    {
        /// <summary>The gaze point to plot (x/-z, y/-z of the mean of the seen eyes' directions); false when there is none.</summary>
        public static bool TryPlot(in DreamAirEye.Eye.EyeOutput o, out float px, out float py)
        {
            px = py = 0;
            if (!o.GazeValid || !(o.PresentL || o.PresentR)) return false;
            float x = 0, y = 0, z = 0;
            if (o.PresentL) { DreamAirEye.Eye.EyeOutputs.Direction(o.LeftYaw, o.LeftPitch, out float lx, out float ly, out float lz); x += lx; y += ly; z += lz; }
            if (o.PresentR) { DreamAirEye.Eye.EyeOutputs.Direction(o.RightYaw, o.RightPitch, out float rx, out float ry, out float rz); x += rx; y += ry; z += rz; }
            if (!(z < -.001f) || float.IsNaN(x) || float.IsNaN(y)) return false;
            px = x / -z; py = y / -z;
            return true;
        }
    }
}
