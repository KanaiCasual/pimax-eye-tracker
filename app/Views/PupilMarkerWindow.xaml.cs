using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DreamAirEye.Backend;
using DreamAirEye.Eye;

namespace DreamAirEye.Views
{
    /// <summary>
    /// Where the camera image sits in the marking canvas: fitted to the view, then zoomed (1 to <see cref="MaxZoom"/> times) and moved.
    /// Image coordinates are the camera's pixels, continuous: pixel (0, 0) spans 0..1, its centre is (0.5, 0.5). Marks are kept in
    /// image coordinates, so zooming and moving never change them.
    /// </summary>
    public sealed class PupilMarkerViewport
    {
        public const double MaxZoom = 16;
        public double ViewW, ViewH, Zoom = 1, PanX, PanY;
        public int ImageW, ImageH;

        /// <summary>Screen pixels per image pixel.</summary>
        public double Scale => ImageW <= 0 || ImageH <= 0 || ViewW <= 0 || ViewH <= 0 ? 1 : Math.Min(ViewW / ImageW, ViewH / ImageH) * Zoom;
        double OriginX => (ViewW - ImageW * Scale) / 2 + PanX;
        double OriginY => (ViewH - ImageH * Scale) / 2 + PanY;

        public Rect ImageRect => new Rect(OriginX, OriginY, ImageW * Scale, ImageH * Scale);
        public Point ToImage(Point screen) => new Point((screen.X - OriginX) / Scale, (screen.Y - OriginY) / Scale);
        public Point ToScreen(Point image) => new Point(OriginX + image.X * Scale, OriginY + image.Y * Scale);
        public bool Inside(Point image) => image.X >= 0 && image.Y >= 0 && image.X <= ImageW && image.Y <= ImageH;

        public void SetView(double w, double h) { ViewW = w; ViewH = h; }

        /// <summary>A new image size starts fitted; the same size keeps the zoom and position (the next frame of the same camera).</summary>
        public void SetImage(int w, int h) { if (w == ImageW && h == ImageH) return; ImageW = w; ImageH = h; Reset(); }

        public void Reset() { Zoom = 1; PanX = PanY = 0; }

        /// <summary>Zooms by <paramref name="factor"/> keeping the image point under <paramref name="screen"/> where it is.</summary>
        public void ZoomAt(Point screen, double factor)
        {
            var p = ToImage(screen);
            Zoom = Math.Max(1, Math.Min(MaxZoom, Zoom * factor));
            double s = Scale;
            PanX = screen.X - p.X * s - (ViewW - ImageW * s) / 2;
            PanY = screen.Y - p.Y * s - (ViewH - ImageH * s) / 2;
        }

        public void PanBy(double dx, double dy) { PanX += dx; PanY += dy; }
    }

    /// <summary>
    /// The marking canvas: the camera frame (unmirrored, pixels kept sharp), the hints faint, and the frame's mark: the pupil, the
    /// iris points and the iris fitted to them drawn whole (dashed where it runs outside a closed eye outline, behind the lids), the
    /// eye outline (shaded once closed); the current tool's points as handles.
    /// </summary>
    public sealed class PupilMarkerCanvas : FrameworkElement
    {
        public readonly PupilMarkerViewport Viewport = new PupilMarkerViewport();
        /// <summary>Iris outline segments drawn (for the dashed part behind the lids).</summary>
        public const int IrisSegments = 144;
        BitmapSource image;
        EyeManualMark mark;
        EyeMarkHint finder, model;
        bool hints;
        EyeMarkTool tool;

        static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
        static Pen FrozenPen(Brush b, double w, bool dashed)
        {
            var p = new Pen(b, w) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
            if (dashed) p.DashStyle = new DashStyle(new double[] { 3, 2.5 }, 0);
            p.Freeze();
            return p;
        }
        static readonly Brush MarkBrush = Frozen(Color.FromRgb(0x03, 0xDA, 0xC6)), IrisBrush = Frozen(Color.FromRgb(0xBB, 0x86, 0xFC)),
            LidBrush = Frozen(Color.FromRgb(0xFF, 0xEB, 0x3B)), LidFill = Frozen(Color.FromArgb(0x26, 0xFF, 0xEB, 0x3B)),
            FinderBrush = Frozen(Color.FromArgb(0xA0, 0x4F, 0xC3, 0xF7)), ModelBrush = Frozen(Color.FromArgb(0xB0, 0xF4, 0x8F, 0xB1)),
            LabelBg = Frozen(Color.FromArgb(0xA0, 0, 0, 0)), StateBrush = Frozen(Color.FromRgb(0xE1, 0xE1, 0xE1)), HandleFill = Frozen(Color.FromArgb(0x90, 0, 0, 0));
        static readonly Pen MarkPen = FrozenPen(MarkBrush, 2, false), IrisPen = FrozenPen(IrisBrush, 1.8, false), IrisHiddenPen = FrozenPen(IrisBrush, 1.4, true),
            LidPen = FrozenPen(LidBrush, 1.6, false), LidOpenPen = FrozenPen(LidBrush, 1.6, true),
            FinderPen = FrozenPen(FinderBrush, 1.5, true), ModelPen = FrozenPen(ModelBrush, 1.6, false), HandlePen = FrozenPen(StateBrush, 1.3, false);

        public PupilMarkerCanvas() { RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.NearestNeighbor); }

        public BitmapSource Image => image;

        public void Set(BitmapSource img, EyeManualMark m, EyeMarkHint finderHint, EyeMarkHint modelHint, bool showHints, EyeMarkTool currentTool)
        {
            image = img; mark = m; finder = finderHint; model = modelHint; hints = showHints; tool = currentTool;
            if (img != null) Viewport.SetImage(img.PixelWidth, img.PixelHeight);
            InvalidateVisual();
        }

        /// <summary>The mark changed (a point placed or dragged): drawn again without touching the image or the hints.</summary>
        public void SetMark(EyeManualMark m, EyeMarkTool currentTool) { mark = m; tool = currentTool; InvalidateVisual(); }

        protected override void OnRenderSizeChanged(SizeChangedInfo info)
        {
            base.OnRenderSizeChanged(info);
            Viewport.SetView(info.NewSize.Width, info.NewSize.Height);
        }

        protected override void OnRender(DrawingContext dc)
        {
            double w = ActualWidth, h = ActualHeight;
            dc.DrawRectangle(Brushes.Black, null, new Rect(0, 0, Math.Max(0, w), Math.Max(0, h)));
            if (image == null || w <= 0 || h <= 0) return;
            var vp = Viewport;
            vp.SetView(w, h);
            dc.PushClip(new RectangleGeometry(new Rect(0, 0, w, h)));
            dc.DrawImage(image, vp.ImageRect);
            double s = vp.Scale, dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            Point S(double x, double y) => vp.ToScreen(new Point(x, y));
            void Label(string text, Point at, Brush b)
            {
                var ft = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), 12, b, dpi);
                double x = Math.Max(2, Math.Min(w - ft.Width - 2, at.X)), y = Math.Max(2, Math.Min(h - ft.Height - 2, at.Y));
                dc.DrawRectangle(LabelBg, null, new Rect(x - 2, y, ft.Width + 4, ft.Height));
                dc.DrawText(ft, new Point(x, y));
            }
            void Cross(Pen pen, Point c, double r) { dc.DrawLine(pen, new Point(c.X - r, c.Y), new Point(c.X + r, c.Y)); dc.DrawLine(pen, new Point(c.X, c.Y - r), new Point(c.X, c.Y + r)); }
            void Polyline(List<Point> pts, bool closed, Brush fill, Pen pen)
            {
                if (pts.Count < 2) return;
                var g = new StreamGeometry();
                using (var ctx = g.Open()) { ctx.BeginFigure(pts[0], closed, closed); for (int i = 1; i < pts.Count; i++) ctx.LineTo(pts[i], true, true); }
                g.Freeze();
                dc.DrawGeometry(fill, pen, g);
            }
            void Handles(IReadOnlyList<double[]> pts, bool active, Brush b, bool firstBig)
            {
                for (int i = 0; i < pts.Count; i++)
                {
                    var c = S(pts[i][0], pts[i][1]);
                    if (active) dc.DrawEllipse(HandleFill, HandlePen, c, firstBig && i == 0 ? 6.5 : 4.5, firstBig && i == 0 ? 6.5 : 4.5);
                    dc.DrawEllipse(b, null, c, active ? 2 : 2.5, active ? 2 : 2.5);
                }
            }
            var C = CultureInfo.CurrentCulture;
            if (hints && finder.Has)
            {
                var c = S(finder.X, finder.Y);
                dc.DrawEllipse(null, FinderPen, c, Math.Max(4, finder.R * s), Math.Max(4, finder.R * s));
                Label("image " + finder.Confidence.ToString("0.00", C), new Point(c.X + Math.Max(4, finder.R * s) + 3, c.Y + 2), FinderBrush);
            }
            if (hints && model.Has)
            {
                var c = S(model.X, model.Y);
                Cross(ModelPen, c, 7);
                Label("model " + model.Confidence.ToString("0.00", C), new Point(c.X + 9, c.Y - 18), ModelBrush);
            }
            var m = mark;
            if (m != null)
            {
                // the eye outline: dashed while open, shaded once closed
                Polyline(m.Outline.Select(p => S(p[0], p[1])).ToList(), m.OutlineClosed, m.OutlineClosed ? LidFill : null, m.OutlineClosed ? LidPen : LidOpenPen);
                // the iris whole: solid inside a closed outline, dashed where it runs outside it (behind the lids)
                if (m.Iris is EyeIrisFit f)
                {
                    bool clip = m.OutlineClosed && m.Outline.Count >= 3;
                    var run = new List<Point>(); bool? runInside = null;
                    for (int i = 0; i <= IrisSegments; i++)
                    {
                        f.At(2 * Math.PI * i / IrisSegments, out double x, out double y);
                        bool inside = !clip || EyeShapes.Inside(m.Outline, x, y);
                        var p = S(x, y);
                        if (runInside.HasValue && inside != runInside.Value)
                        {
                            run.Add(p);
                            Polyline(run, false, null, runInside.Value ? IrisPen : IrisHiddenPen);
                            run = new List<Point>();
                        }
                        run.Add(p);
                        runInside = inside;
                    }
                    if (runInside.HasValue) Polyline(run, false, null, runInside.Value ? IrisPen : IrisHiddenPen);
                    dc.DrawEllipse(IrisBrush, null, S(f.Cx, f.Cy), 1.5, 1.5);
                }
                else if (m.IrisR is double r && m.Pupil != null && m.IrisPoints.Count == 0)
                    dc.DrawEllipse(null, IrisPen, S(m.Pupil[0], m.Pupil[1]), r * s, r * s); // from before the iris tool: a radius around the pupil
                else if (m.IrisPoints.Count >= EyeShapes.CirclePoints)
                {
                    var last = m.IrisPoints[m.IrisPoints.Count - 1];
                    Label("points don't fit a circle yet", S(last[0], last[1]) + new Vector(8, 6), IrisBrush);
                }
                Handles(m.IrisPoints, tool == EyeMarkTool.Iris, IrisBrush, false);
                Handles(m.Outline, tool == EyeMarkTool.Lids, LidBrush, !m.OutlineClosed && m.Outline.Count >= 3);
                foreach (var p in new[] { m.LidTop, m.LidBottom }) if (p != null) dc.DrawEllipse(LidBrush, null, S(p[0], p[1]), 3, 3);
                if (m.State == EyeManualMark.Visible && m.Pupil != null)
                {
                    var c = S(m.Pupil[0], m.Pupil[1]);
                    Cross(MarkPen, c, 9);
                    if (tool == EyeMarkTool.Pupil) dc.DrawEllipse(null, HandlePen, c, 5, 5);
                }
                else if (m.State != EyeManualMark.Visible) Label(m.State == EyeManualMark.Closed ? "Marked: closed" : "Marked: pupil not visible", new Point(8, 8), StateBrush);
            }
            dc.Pop();
        }
    }

    /// <summary>A recording in the picker.</summary>
    public sealed class PupilMarkerRecording
    {
        public string Folder { get; set; }
        public string Title { get; set; }
    }

    /// <summary>
    /// Mark your pupils (the Eye page's Model and training): the frames worth marking in a recording (<see cref="EyeMarkPicker"/>),
    /// one at a time, raw and unmirrored, with the image finder's and the model's guesses as faint hints. Marks are saved to the
    /// recording's labels_manual.json as they are made and the window opens where the user left off. One window at a time.
    /// </summary>
    public partial class PupilMarkerWindow : Window
    {
        /// <summary>Screen pixels a press must move before it drags a point; and how near a point a press picks it up.</summary>
        public const double DragStart = 3, HitPx = 8;
        readonly string sessionsDir;
        readonly EyeTraining training;
        IEyeModel model;
        EyeSessionImages images;
        List<EyeMarkItem> picked = new List<EyeMarkItem>();
        CancellationTokenSource rankCancel;
        GrayFrame shown;
        bool pressing, dragged, closeOnClick, panning, closed;
        Point pressScreen, panFrom;
        int dragIndex;
        EyeMarkTool dragTool;
        EyeMarkItem shownItem;
        string hintLine = "";

        /// <summary>The open window, or null.</summary>
        public static PupilMarkerWindow Current { get; private set; }
        /// <summary>The recording being marked; null without one.</summary>
        public EyeMarkSession Session { get; private set; }
        public PupilMarkerViewport Viewport => MarkCanvas.Viewport;
        /// <summary>The model's loading (it opens in the background); its result is null without a model.</summary>
        public Task<IEyeModel> ModelLoading { get; }
        /// <summary>The ordering under way for Hardest first, or null.</summary>
        public Task Ranking { get; private set; }
        public EyeMarkHint FinderHint { get; private set; }
        public EyeMarkHint ModelHint { get; private set; }

        /// <param name="sessionsDir">The headset type's recordings (DreamAirEye\eye\&lt;type&gt;\sessions).</param>
        /// <param name="training">The Train button's state and action for "Done"; null hides it.</param>
        /// <param name="openModel">Opens the current model (CPU) for the hints and Hardest first, on a background thread; null or returning null: none.</param>
        public PupilMarkerWindow(string sessionsDir, EyeTraining training, Func<IEyeModel> openModel)
        {
            this.sessionsDir = sessionsDir; this.training = training;
            InitializeComponent();
            TrainRow.DataContext = training;
            TrainRow.Visibility = training != null ? Visibility.Visible : Visibility.Collapsed;
            var recordings = EyeSessionFiles.Sessions(sessionsDir).Select(d => new PupilMarkerRecording { Folder = d, Title = RecordingTitle(d) }).ToList();
            SessionBox.ItemsSource = recordings;
            SessionBox.SelectionChanged += (s, e) => { if (SessionBox.SelectedItem is PupilMarkerRecording r) OpenSession(r.Folder); };
            HardestSwitch.Checked += (s, e) => StartRanking();
            HardestSwitch.Unchecked += (s, e) => { StopRanking(); Session?.Reorder(picked, false); Status(null); };
            foreach (var r in new[] { PupilTool, IrisTool, LidsTool }) r.Checked += (s, e) => ShowFrame();
            HintsSwitch.Checked += (s, e) => ShowFrame(true); HintsSwitch.Unchecked += (s, e) => ShowFrame(true);
            PreviewKeyDown += OnPreviewKey;
            MarkCanvas.MouseLeftButtonDown += (s, e) => { MarkCanvas.Focus(); MarkCanvas.CaptureMouse(); PressAt(e.GetPosition(MarkCanvas)); e.Handled = true; };
            MarkCanvas.MouseLeftButtonUp += (s, e) => { if (MarkCanvas.IsMouseCaptured && !panning) MarkCanvas.ReleaseMouseCapture(); ReleaseAt(e.GetPosition(MarkCanvas)); e.Handled = true; };
            MarkCanvas.MouseRightButtonDown += (s, e) => { StartPan(e.GetPosition(MarkCanvas)); e.Handled = true; };
            MarkCanvas.MouseRightButtonUp += (s, e) => { EndPan(); e.Handled = true; };
            MarkCanvas.MouseDown += (s, e) => { if (e.ChangedButton == MouseButton.Middle) { StartPan(e.GetPosition(MarkCanvas)); e.Handled = true; } };
            MarkCanvas.MouseUp += (s, e) => { if (e.ChangedButton == MouseButton.Middle) { EndPan(); e.Handled = true; } };
            MarkCanvas.MouseMove += (s, e) =>
            {
                var p = e.GetPosition(MarkCanvas);
                if (panning) { PanBy(p.X - panFrom.X, p.Y - panFrom.Y); panFrom = p; }
                else if (pressing) DragTo(p);
            };
            MarkCanvas.MouseWheel += (s, e) => { ZoomAt(e.GetPosition(MarkCanvas), e.Delta > 0 ? 1.25 : 0.8); e.Handled = true; };
            ModelLoading = openModel == null ? Task.FromResult<IEyeModel>(null) : Task.Run(() => { try { return openModel(); } catch (Exception e) when (!(e is OutOfMemoryException)) { return null; } });
            ModelLoading.ContinueWith(t => Dispatcher.BeginInvoke(new Action(() => OnModel(t.Result))));
            if (recordings.Count > 0) SessionBox.SelectedIndex = 0; // the newest
            else { Status("No recordings yet. Record a session first, then mark your pupils in it."); ShowFrame(); }
        }

        /// <summary>The window, or the open one brought to the front.</summary>
        public static PupilMarkerWindow Open(string sessionsDir, EyeTraining training, Func<IEyeModel> openModel, Window owner)
        {
            if (Current != null) { Current.Activate(); return Current; }
            var w = new PupilMarkerWindow(sessionsDir, training, openModel);
            if (owner != null && owner.IsLoaded) w.Owner = owner;
            WindowPlace.CentreOnPrimaryAtStart(w);
            Current = w;
            w.Show();
            return w;
        }

        /// <summary>A recording's folder name (its start time, "2026-12-12_11-56-07") as "12 Dec 2026, 11:56".</summary>
        static string RecordingTitle(string folder)
        {
            string name = Path.GetFileName(folder);
            string title = DateTime.TryParseExact(name, "yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)
                ? t.ToString("d MMM yyyy, HH:mm", CultureInfo.CurrentCulture) : name;
            return title + (File.Exists(Path.Combine(folder, EyeManualLabels.FileName)) ? " · has marks" : "");
        }

        void OnModel(IEyeModel m)
        {
            if (closed) { (m as IDisposable)?.Dispose(); return; }
            model = m;
            ShowFrame(true);
            if (HardestSwitch.IsChecked == true) StartRanking();
        }

        /// <summary>Marks <paramref name="folder"/>'s frames (the picker over its labels.csv), from where the user left off.</summary>
        public void OpenSession(string folder)
        {
            StopRanking();
            images?.Dispose(); images = null;
            Session = null;
            try
            {
                picked = EyeMarkPicker.Pick(EyeSessionFiles.ReadLabels(folder));
                images = new EyeSessionImages(folder);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                picked = new List<EyeMarkItem>();
                Status("Couldn't read this recording (" + e.Message + ").");
                ShowFrame();
                return;
            }
            Session = new EyeMarkSession(folder, picked.ToList());
            Session.Changed += ShowFrame;
            DoneBox.Visibility = Visibility.Collapsed;
            Status(Session.Labels.LoadError ?? (picked.Count == 0 ? "This recording has no fixation, pursuit, wink or closed prompts to mark." : null));
            if (HardestSwitch.IsChecked == true) StartRanking();
            ShowFrame();
        }

        void Status(string text)
        {
            StatusText.Text = text ?? "";
            StatusText.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
        }

        bool HintsOn => HintsSwitch.IsChecked == true;

        // ------------------------------------------------------------ Hardest first

        void StopRanking() { rankCancel?.Cancel(); rankCancel = null; Ranking = null; }

        void StartRanking()
        {
            StopRanking();
            if (Session == null || picked.Count == 0) return;
            if (model == null || !model.Ready)
            {
                Status(ModelLoading.IsCompleted ? "Hardest first needs a model. Train one first." : "Hardest first starts once the model has loaded.");
                return;
            }
            var cts = rankCancel = new CancellationTokenSource();
            var items = picked.ToList();
            string folder = Session.Folder;
            var m = model;
            int total = items.Count;
            var c = CultureInfo.CurrentCulture;
            Status("Finding the frames your model finds hardest… 0 of " + total.ToString(c));
            Ranking = Task.Run(() =>
            {
                using (var img = new EyeSessionImages(folder))
                    return EyeMarkPicker.HardestFirst(items, img.Gray, m, cts.Token, done =>
                    {
                        if (done % 8 == 0) Dispatcher.BeginInvoke(new Action(() => { if (rankCancel == cts) Status("Finding the frames your model finds hardest… " + done.ToString(c) + " of " + total.ToString(c)); }));
                    });
            }, cts.Token).ContinueWith(t => Dispatcher.BeginInvoke(new Action(() =>
            {
                if (rankCancel != cts || closed) return;
                rankCancel = null;
                if (t.IsCanceled) return;
                if (t.IsFaulted) { Status("Couldn't order the frames (" + t.Exception.GetBaseException().Message + ")."); return; }
                Status(null);
                Session?.Reorder(t.Result, true);
            })));
        }

        // ------------------------------------------------------------ the frame shown

        static readonly CultureInfo Ui = CultureInfo.CurrentCulture;
        static string Deg(double v) => (v < -0.05 ? "−" : "+") + Math.Abs(v).ToString("0", Ui) + "°";
        static string Px(double v) => v.ToString("0.0", Ui);

        /// <summary>The frame shown, its mark and the texts. The image and the hints are made again only for another frame (or <paramref name="reload"/>).</summary>
        void ShowFrame() => ShowFrame(false);

        void ShowFrame(bool reload)
        {
            var s = Session;
            var it = s?.Current;
            ProgressText.Text = s != null ? s.ProgressText : "";
            UndoButton.IsEnabled = s?.CanUndo == true;
            if (it == null)
            {
                shown = null; shownItem = null;
                MarkCanvas.Set(null, null, default, default, false, Tool);
                FrameText.Text = s == null ? "" : "No frames to mark in this recording.";
                ToolText.Text = MarkText.Text = HintText.Text = "";
                AcceptButton.IsEnabled = false;
                return;
            }
            var f = it.Frame;
            bool right = f.Eye == 1;
            var mark = s.CurrentMark;
            if (reload || !ReferenceEquals(it, shownItem))
            {
                shownItem = it;
                shown = images?.Gray(f);
                BitmapSource bmp = null;
                if (shown != null)
                {
                    bmp = BitmapSource.Create(shown.Width, shown.Height, 96, 96, PixelFormats.Gray8, null, shown.Pixels, shown.Width);
                    bmp.Freeze();
                    s.ImageW = shown.Width; s.ImageH = shown.Height;
                }
                var spec = model != null && model.Ready ? model.Input : EyeInputSpec.WholeFrame();
                FinderHint = EyeMarkHints.Finder(shown, right, spec);
                ModelHint = EyeMarkHints.Model(shown, right, model);
                MarkCanvas.Set(bmp, mark, FinderHint, ModelHint, HintsOn, Tool);
                string what = it.Kind == EyeMarkKind.Fixation ? "dot" : it.Kind == EyeMarkKind.Pursuit ? "moving dot" : it.Kind == EyeMarkKind.Wink ? "wink" : "eyes closed";
                string dot = (it.Kind == EyeMarkKind.Fixation || it.Kind == EyeMarkKind.Pursuit) && !double.IsNaN(f.TargetYaw) && !double.IsNaN(f.TargetPitch)
                    ? " at " + Deg(f.TargetYaw) + " " + Deg(f.TargetPitch) : "";
                string hard = double.IsNaN(it.Hardness) ? "" : it.Hardness > 1 ? " · the model saw no eye" : !double.IsNaN(it.GazeErrDeg) ? " · model off by " + it.GazeErrDeg.ToString("0.0", Ui) + "°" : "";
                FrameText.Text = "Frame " + (s.Index + 1).ToString(Ui) + " of " + s.Items.Count.ToString(Ui) + " · " + (right ? "right" : "left") + " eye · prompt " + f.StepIndex.ToString(Ui)
                                 + " (" + f.Phase + "), " + what + dot + hard + (shown == null ? " · the image couldn't be read" : "");
                string finderText = FinderHint.Has ? "image finder: the dashed circle (" + FinderHint.Confidence.ToString("0.00", Ui) + " sure)" : "image finder: nothing found";
                string modelText = ModelHint.Has ? "model: the cross (" + ModelHint.Confidence.ToString("0.00", Ui) + " sure the pupil shows)"
                    : model == null ? (ModelLoading.IsCompleted ? "no model yet" : "model loading…")
                    : model is EyeModel em && !em.HasPupilOutput ? "the model has no pupil of its own yet (train again with your marks)" : "model: no pupil";
                hintLine = "Hints: " + finderText + "; " + modelText + ".";
            }
            else MarkCanvas.SetMark(mark, Tool);
            HintText.Text = HintsOn ? hintLine : "Hints off (H).";
            ToolText.Text = EyeMarkSession.ToolStatus(mark, Tool);
            MarkText.Text = MarkSummary(mark) + (s.SaveError != null ? " " + s.SaveError : "");
            AcceptButton.IsEnabled = Hint().Has;
            if (s.AllMarked) ShowDone();
        }

        /// <summary>What this frame holds, in a line.</summary>
        static string MarkSummary(EyeManualMark m)
        {
            if (m == null) return "Not marked yet.";
            var parts = new List<string>();
            if (m.State == EyeManualMark.Closed) parts.Add("closed");
            else if (m.State == EyeManualMark.NotVisible) parts.Add("pupil not visible");
            else if (m.Pupil != null) parts.Add("pupil at " + Px(m.Pupil[0]) + ", " + Px(m.Pupil[1]));
            else parts.Add("no pupil yet");
            if (m.Iris is EyeIrisFit f) parts.Add((f.Ellipse ? "iris ellipse " + Px(2 * f.Rx) + " × " + Px(2 * f.Ry) : "iris circle, radius " + Px(f.Rx)) + " px from " + m.IrisPoints.Count.ToString(Ui) + " points");
            else if (m.IrisPoints.Count > 0) parts.Add("iris " + m.IrisPoints.Count.ToString(Ui) + (m.IrisPoints.Count == 1 ? " point" : " points") + ", not fitted yet");
            else if (m.IrisR is double r) parts.Add("iris radius " + Px(r) + " px");
            if (m.Outline.Count > 0) parts.Add("eye outline " + (m.OutlineClosed ? "closed, " : "open, ") + m.Outline.Count.ToString(Ui) + " points");
            if (m.LidTop != null || m.LidBottom != null) parts.Add("lid points");
            return "Marked: " + string.Join(", ", parts) + ".";
        }

        /// <summary>What A takes: the model's pupil when it is sure the pupil shows, else the image finder's guess.</summary>
        EyeMarkHint Hint() => ModelHint.Has && ModelHint.Confidence >= 0.5 ? ModelHint : FinderHint;

        void ShowDone()
        {
            var s = Session;
            DoneText.Text = (s != null ? s.ProgressText + " in this recording. " : "") + "Your marks are saved with the recording. Train again to use your marks.";
            DoneBox.Visibility = Visibility.Visible;
        }

        // ------------------------------------------------------------ marking (mouse and keys; public for the tests)

        /// <summary>The tool a click uses (the Pupil, Iris and Lids buttons; P, I, L).</summary>
        public EyeMarkTool Tool
        {
            get => IrisTool.IsChecked == true ? EyeMarkTool.Iris : LidsTool.IsChecked == true ? EyeMarkTool.Lids : EyeMarkTool.Pupil;
            set { (value == EyeMarkTool.Iris ? IrisTool : value == EyeMarkTool.Lids ? LidsTool : PupilTool).IsChecked = true; }
        }

        /// <summary>The current tool's point within <see cref="HitPx"/> screen pixels of a canvas point (the nearest), or -1.</summary>
        public int HitPoint(Point screen)
        {
            var pts = EyeMarkSession.PointsOf(Session?.CurrentMark, Tool);
            int best = -1; double bestD = HitPx;
            for (int i = 0; i < pts.Count; i++)
            {
                double d = (Viewport.ToScreen(new Point(pts[i][0], pts[i][1])) - screen).Length;
                if (d <= bestD) { bestD = d; best = i; }
            }
            return best;
        }

        /// <summary>
        /// A left press at a canvas point. On a point of the current tool (within <see cref="HitPx"/>): picks it up to drag (a click without
        /// moving on the first point of an open outline closes it). Elsewhere on the image: the pupil there (Pupil), or a new point of
        /// the iris edge or the outline, which follows the mouse until the release. A closed outline takes no new points.
        /// </summary>
        public void PressAt(Point screen)
        {
            var s = Session;
            if (s?.Current == null || shown == null) return;
            var p = Viewport.ToImage(screen);
            var tool = Tool;
            int hit = HitPoint(screen);
            var m = s.CurrentMark;
            closeOnClick = false;
            if (hit >= 0)
            {
                closeOnClick = tool == EyeMarkTool.Lids && hit == 0 && s.CanCloseOutline;
                s.BeginEdit();
                dragIndex = hit; dragTool = tool;
            }
            else
            {
                if (!Viewport.Inside(p) || tool == EyeMarkTool.Lids && m != null && m.OutlineClosed) return;
                s.BeginEdit();
                dragTool = tool;
                dragIndex = s.SetPoint(tool, tool == EyeMarkTool.Pupil ? 0 : -1, p.X, p.Y);
            }
            pressing = true; dragged = false; pressScreen = screen;
        }

        /// <summary>The mouse moved with the button down: past <see cref="DragStart"/> screen pixels the point follows it (kept on the image).</summary>
        public void DragTo(Point screen)
        {
            if (!pressing) return;
            if (!dragged && (screen - pressScreen).Length < DragStart) return;
            dragged = true;
            var p = Viewport.ToImage(screen);
            double x = Math.Max(0, Math.Min(Viewport.ImageW, p.X)), y = Math.Max(0, Math.Min(Viewport.ImageH, p.Y));
            Session.SetPoint(dragTool, dragIndex, x, y);
        }

        public void ReleaseAt(Point screen)
        {
            if (!pressing) return;
            DragTo(screen);
            pressing = false;
            Session.EndEdit();
            if (closeOnClick && !dragged) Session.CloseOutline();
            closeOnClick = false;
        }

        public void ZoomAt(Point screen, double factor) { Viewport.ZoomAt(screen, factor); MarkCanvas.InvalidateVisual(); }
        public void PanBy(double dx, double dy) { Viewport.PanBy(dx, dy); MarkCanvas.InvalidateVisual(); }
        void StartPan(Point p) { panning = true; panFrom = p; MarkCanvas.CaptureMouse(); }
        void EndPan() { panning = false; if (MarkCanvas.IsMouseCaptured) MarkCanvas.ReleaseMouseCapture(); }

        /// <summary>
        /// The marking keys: P, I, L the tool; C closed, N not visible, S skip, A take the hint, K copy the previous frame's iris and
        /// outline; Backspace the tool's last point (else undo), Delete the tool's shape; Enter closes an open outline (Lids), else
        /// next; → next, ← previous; H hints, 0 or Home the whole image. True when the key was one of them.
        /// </summary>
        public bool HandleKey(Key key)
        {
            var s = Session;
            switch (key)
            {
                case Key.P: Tool = EyeMarkTool.Pupil; return true;
                case Key.I: Tool = EyeMarkTool.Iris; return true;
                case Key.L: Tool = EyeMarkTool.Lids; return true;
                case Key.H: HintsSwitch.IsChecked = !HintsOn; return true;
                case Key.D0: case Key.NumPad0: case Key.Home: Viewport.Reset(); MarkCanvas.InvalidateVisual(); return true;
            }
            if (s == null) return false;
            switch (key)
            {
                case Key.C: s.MarkState(EyeManualMark.Closed); return true;
                case Key.N: s.MarkState(EyeManualMark.NotVisible); return true;
                case Key.S: s.Skip(); return true;
                case Key.A: Accept(); return true;
                case Key.K: Copy(); return true;
                case Key.Back: s.RemoveLastPoint(Tool); return true;
                case Key.Delete: s.ClearShape(Tool); return true;
                case Key.Enter: if (!(Tool == EyeMarkTool.Lids && s.CloseOutline())) s.Next(); return true;
                case Key.Right: s.Next(); return true;
                case Key.Left: s.Previous(); return true;
            }
            return false;
        }

        void Accept()
        {
            var h = Hint();
            if (!h.Has || Session == null) return;
            Session.Accept(h);
            if (Tool == EyeMarkTool.Pupil) Session.Next();
        }

        void Copy()
        {
            if (Session == null) return;
            var from = Session.CopyFromPrevious();
            Status(from == null ? "No earlier frame of this eye has an iris or an outline to copy." : null);
        }

        void OnPreviewKey(object sender, KeyEventArgs e)
        {
            if (Keyboard.Modifiers != ModifierKeys.None || SessionBox.IsDropDownOpen || e.OriginalSource is TextBoxBase) return;
            if (HandleKey(e.Key == Key.System ? e.SystemKey : e.Key)) e.Handled = true;
        }

        void OnPrevious(object sender, RoutedEventArgs e) => Session?.Previous();
        void OnNext(object sender, RoutedEventArgs e) => Session?.Next();
        void OnClosed(object sender, RoutedEventArgs e) => Session?.MarkState(EyeManualMark.Closed);
        void OnNotVisible(object sender, RoutedEventArgs e) => Session?.MarkState(EyeManualMark.NotVisible);
        void OnSkip(object sender, RoutedEventArgs e) => Session?.Skip();
        void OnAccept(object sender, RoutedEventArgs e) => Accept();
        void OnCopy(object sender, RoutedEventArgs e) => Copy();
        void OnUndo(object sender, RoutedEventArgs e) => Session?.Undo();
        void OnDone(object sender, RoutedEventArgs e) => ShowDone();

        void OnTrain(object sender, RoutedEventArgs e)
        {
            string message = training?.ToggleTraining();
            if (!string.IsNullOrEmpty(message)) Status(message);
        }

        protected override void OnClosed(EventArgs e)
        {
            base.OnClosed(e);
            closed = true;
            StopRanking();
            Session?.EndEdit();
            images?.Dispose(); images = null;
            (model as IDisposable)?.Dispose(); model = null;
            if (Current == this) Current = null;
        }
    }
}
