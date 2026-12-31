using System;
using System.Collections.Generic;
using System.IO;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DreamAirEye.Backend;
using DreamAirEye.Eye;

namespace DreamAirEye.Views
{
    /// <summary>
    /// One eye's camera image overlay in the Camera crop window: the running model's crop (dashed) and the crop for the next training
    /// (solid, the rest dimmed). Editable: drag inside to move it, a corner or an edge to resize it; arrow keys move it a pixel, with Shift
    /// they move the lower right corner. Rectangles are [x0, y0, x1, y1] normalised to the camera frame, edited in whole frame pixels.
    /// </summary>
    public sealed class EyeCropLayer : FrameworkElement
    {
        enum Grab { None, Move, Left, Top, Right, Bottom, TopLeft, TopRight, BottomLeft, BottomRight }

        const double HandlePx = 8;
        static readonly Brush Dim = Frozen(Color.FromArgb(0x70, 0, 0, 0));
        Pen modelPen, chosenPen;
        Brush handleBrush;
        double[] model, chosen;
        bool editable;
        Grab grab;
        Point grabAt;
        int[] grabRect;

        /// <summary>The camera frame's size in pixels (the custom rectangle snaps to its pixels).</summary>
        public int FrameW = 200, FrameH = 200;

        /// <summary>The user moved or resized the rectangle (normalised).</summary>
        public event Action<double[]> Edited;

        public EyeCropLayer() { Focusable = true; }

        static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

        public void SetBrushes(Brush modelLine, Brush accent)
        {
            modelPen = new Pen(modelLine, 1.5) { DashStyle = new DashStyle(new double[] { 4, 3 }, 0) }; modelPen.Freeze();
            chosenPen = new Pen(accent, 2); chosenPen.Freeze();
            handleBrush = accent;
        }

        /// <summary>What to draw: the model's crop and the chosen one (either null for none); editable: the chosen one can be dragged.</summary>
        public void Set(double[] model, double[] chosen, bool editable)
        {
            bool was = this.editable;
            this.model = model; this.chosen = chosen; this.editable = editable && chosen != null;
            if (!this.editable && grab != Grab.None) { grab = Grab.None; ReleaseMouseCapture(); }
            if (was && !this.editable) Cursor = null;
            InvalidateVisual();
        }

        Rect Screen(double[] r) => new Rect(r[0] * ActualWidth, r[1] * ActualHeight, (r[2] - r[0]) * ActualWidth, (r[3] - r[1]) * ActualHeight);

        protected override void OnRender(DrawingContext dc)
        {
            double w = ActualWidth, h = ActualHeight;
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h)); // hit-testable everywhere
            if (chosen != null)
            {
                var c = Screen(chosen);
                var dim = new CombinedGeometry(GeometryCombineMode.Exclude, new RectangleGeometry(new Rect(0, 0, w, h)), new RectangleGeometry(c));
                dc.DrawGeometry(Dim, null, dim);
            }
            if (model != null && modelPen != null) dc.DrawRectangle(null, modelPen, Inset(Screen(model), 0.75));
            if (chosen != null && chosenPen != null)
            {
                var c = Screen(chosen);
                dc.DrawRectangle(null, chosenPen, Inset(c, 1));
                if (editable)
                    foreach (var p in new[] { c.TopLeft, c.TopRight, c.BottomLeft, c.BottomRight })
                        dc.DrawRectangle(handleBrush, null, new Rect(Math.Min(Math.Max(p.X - HandlePx / 2, 0), w - HandlePx), Math.Min(Math.Max(p.Y - HandlePx / 2, 0), h - HandlePx), HandlePx, HandlePx));
            }
        }

        /// <summary>A rectangle pulled in so a pen of this half width stays inside the image.</summary>
        static Rect Inset(Rect r, double d) => r.Width > 2 * d && r.Height > 2 * d ? new Rect(r.X + d, r.Y + d, r.Width - 2 * d, r.Height - 2 * d) : r;

        Grab HitTest(Point p)
        {
            if (!editable) return Grab.None;
            var c = Screen(chosen);
            double t = HandlePx;
            bool l = Math.Abs(p.X - c.Left) <= t, r = Math.Abs(p.X - c.Right) <= t, tp = Math.Abs(p.Y - c.Top) <= t, b = Math.Abs(p.Y - c.Bottom) <= t;
            bool inX = p.X >= c.Left - t && p.X <= c.Right + t, inY = p.Y >= c.Top - t && p.Y <= c.Bottom + t;
            if (l && tp) return Grab.TopLeft;
            if (r && tp) return Grab.TopRight;
            if (l && b) return Grab.BottomLeft;
            if (r && b) return Grab.BottomRight;
            if (l && inY) return Grab.Left;
            if (r && inY) return Grab.Right;
            if (tp && inX) return Grab.Top;
            if (b && inX) return Grab.Bottom;
            return c.Contains(p) ? Grab.Move : Grab.None;
        }

        static Cursor CursorFor(Grab g) =>
            g == Grab.Move ? Cursors.SizeAll : g == Grab.Left || g == Grab.Right ? Cursors.SizeWE : g == Grab.Top || g == Grab.Bottom ? Cursors.SizeNS
            : g == Grab.TopLeft || g == Grab.BottomRight ? Cursors.SizeNWSE : g == Grab.TopRight || g == Grab.BottomLeft ? Cursors.SizeNESW : null;

        int[] Pixels(double[] r) => new[] { (int)Math.Round(r[0] * FrameW), (int)Math.Round(r[1] * FrameH), (int)Math.Round(r[2] * FrameW), (int)Math.Round(r[3] * FrameH) };

        /// <summary>A pixel rectangle moved or resized by (dx, dy) frame pixels, kept inside the frame and at least <see cref="EyeCrop.MinSize"/> of it each way.</summary>
        int[] Apply(int[] r, Grab g, int dx, int dy)
        {
            int minW = (int)Math.Ceiling(EyeCrop.MinSize * FrameW - 1e-9), minH = (int)Math.Ceiling(EyeCrop.MinSize * FrameH - 1e-9);
            int x0 = r[0], y0 = r[1], x1 = r[2], y1 = r[3];
            if (g == Grab.Move)
            {
                dx = Math.Min(Math.Max(dx, -x0), FrameW - x1); dy = Math.Min(Math.Max(dy, -y0), FrameH - y1);
                return new[] { x0 + dx, y0 + dy, x1 + dx, y1 + dy };
            }
            if (g == Grab.Left || g == Grab.TopLeft || g == Grab.BottomLeft) x0 = Math.Min(Math.Max(x0 + dx, 0), x1 - minW);
            if (g == Grab.Right || g == Grab.TopRight || g == Grab.BottomRight) x1 = Math.Max(Math.Min(x1 + dx, FrameW), x0 + minW);
            if (g == Grab.Top || g == Grab.TopLeft || g == Grab.TopRight) y0 = Math.Min(Math.Max(y0 + dy, 0), y1 - minH);
            if (g == Grab.Bottom || g == Grab.BottomLeft || g == Grab.BottomRight) y1 = Math.Max(Math.Min(y1 + dy, FrameH), y0 + minH);
            return new[] { x0, y0, x1, y1 };
        }

        void Emit(int[] px) => Edited?.Invoke(new[] { px[0] / (double)FrameW, px[1] / (double)FrameH, px[2] / (double)FrameW, px[3] / (double)FrameH });

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonDown(e);
            if (!editable) return;
            Focus();
            var g = HitTest(e.GetPosition(this));
            if (g == Grab.None) return;
            grab = g; grabAt = e.GetPosition(this); grabRect = Pixels(chosen);
            CaptureMouse();
            e.Handled = true;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            var p = e.GetPosition(this);
            if (grab == Grab.None) { Cursor = CursorFor(HitTest(p)); return; }
            if (ActualWidth <= 0 || ActualHeight <= 0) return;
            int dx = (int)Math.Round((p.X - grabAt.X) * FrameW / ActualWidth), dy = (int)Math.Round((p.Y - grabAt.Y) * FrameH / ActualHeight);
            Emit(Apply(grabRect, grab, dx, dy));
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonUp(e);
            if (grab == Grab.None) return;
            grab = Grab.None;
            ReleaseMouseCapture();
            e.Handled = true;
        }

        protected override void OnLostMouseCapture(MouseEventArgs e) { base.OnLostMouseCapture(e); grab = Grab.None; }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (!editable) return;
            int dx = e.Key == Key.Left ? -1 : e.Key == Key.Right ? 1 : 0, dy = e.Key == Key.Up ? -1 : e.Key == Key.Down ? 1 : 0;
            if (dx == 0 && dy == 0) return;
            Emit(Apply(Pixels(chosen), (Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? Grab.BottomRight : Grab.Move, dx, dy));
            e.Handled = true;
        }
    }

    /// <summary>
    /// Camera crop, opened from the Eye page: both live camera images uncropped (the right eye as its camera sees it), the running model's
    /// crop on each (moved with a headset slip, as the model is given it), and the crop the next training uses (config.json model.crop,
    /// <see cref="EyeCrop"/>): automatic, the whole frame or the user's own rectangle per eye. Saving changes only the next training.
    /// </summary>
    public partial class EyeCropWindow : Window
    {
        public static EyeCropWindow Current { get; private set; }

        static readonly double[] DefaultLeft = { 0.0, 0.0, 0.68, 0.68 }, DefaultRight = { 0.32, 0.0, 1.0, 0.68 }; // data.DEFAULT_CROP
        const double StaleS = 1.0;

        readonly EyeHost host;
        readonly DispatcherTimer timer;
        readonly EyeCropLayer[] layers;
        readonly WriteableBitmap[] bitmaps = new WriteableBitmap[2];
        EyeLiveTap watched;
        IDisposable lease;
        EyeCrop saved;
        EyeCrop.Kind mode;
        readonly double[][] custom = new double[2][];
        int frameW = 200, frameH = 200;
        EyeInputSpec modelSpec;
        bool hasModel;
        DateTime metaTime = DateTime.MinValue;
        bool filling;
        /// <summary>What saving did, shown until the choice changes again.</summary>
        string saveNote;

        EyeCropWindow(EyeHost host)
        {
            this.host = host;
            InitializeComponent();
            layers = new[] { LeftLayer, RightLayer };
            foreach (var l in layers) l.SetBrushes((Brush)FindResource("B.Text"), (Brush)FindResource("B.Accent"));
            LeftLayer.Edited += r => OnEdited(0, r);
            RightLayer.Edited += r => OnEdited(1, r);
            AutoChoice.Checked += (s, e) => OnMode(EyeCrop.Kind.Auto);
            FullChoice.Checked += (s, e) => OnMode(EyeCrop.Kind.Full);
            CustomChoice.Checked += (s, e) => OnMode(EyeCrop.Kind.Custom);
            SameBoth.Checked += (s, e) => { if (!filling) { custom[1] = Mirror(custom[0]); Update(); } };
            LoadMeta();
            saved = host.Config.Crop;
            Fill(saved);
            timer = new DispatcherTimer(TimeSpan.FromSeconds(0.1), DispatcherPriority.Render, (s, e) => Refresh(), Dispatcher);
            Closed += (s, e) => { timer.Stop(); Release(); if (Current == this) Current = null; };
            Refresh();
        }

        public static EyeCropWindow Open(EyeHost host, Window owner)
        {
            if (Current != null) { Current.Activate(); return Current; }
            var w = new EyeCropWindow(host);
            if (owner != null && owner.IsLoaded) w.Owner = owner;
            WindowPlace.CentreOnPrimaryAtStart(w);
            Current = w;
            w.Show();
            return w;
        }

        /// <summary>The choice as shown (the custom rectangles from the saved crop, else the running model's, else the trainer's default).</summary>
        void Fill(EyeCrop c)
        {
            filling = true;
            mode = c.Mode;
            for (int e = 0; e < 2; e++) custom[e] = c.Mode == EyeCrop.Kind.Custom ? c.Rect(e == 1) : null;
            if (custom[0] == null)
            {
                var l = ModelRect(false, default); var r = ModelRect(true, default);
                bool usable = modelSpec != null && modelSpec.V3Model && l != null && r != null && EyeCrop.Custom(l, r) != null && !Whole(l) && !Whole(r);
                custom[0] = usable ? l : (double[])DefaultLeft.Clone();
                custom[1] = usable ? r : (double[])DefaultRight.Clone();
            }
            AutoChoice.IsChecked = mode == EyeCrop.Kind.Auto;
            FullChoice.IsChecked = mode == EyeCrop.Kind.Full;
            CustomChoice.IsChecked = mode == EyeCrop.Kind.Custom;
            SameBoth.IsChecked = SameRect(custom[1], Mirror(custom[0]));
            filling = false;
            Update();
        }

        static bool Whole(double[] r) => r[0] <= 0 && r[1] <= 0 && r[2] >= 1 && r[3] >= 1;
        static bool SameRect(double[] a, double[] b) { for (int i = 0; i < 4; i++) if (Math.Abs(a[i] - b[i]) > 1e-6) return false; return true; }

        /// <summary>A rectangle on the other camera: mirrored left to right (in whole frame pixels), the same height.</summary>
        double[] Mirror(double[] r) =>
            new[] { (frameW - (int)Math.Round(r[2] * frameW)) / (double)frameW, r[1], (frameW - (int)Math.Round(r[0] * frameW)) / (double)frameW, r[3] };

        void OnMode(EyeCrop.Kind k)
        {
            if (filling) return;
            mode = k;
            Update();
        }

        void OnEdited(int eye, double[] r)
        {
            custom[eye] = r;
            if (SameBoth.IsChecked == true) custom[1 - eye] = Mirror(r);
            Update();
        }

        /// <summary>The crop chosen now; null when the custom rectangles can't be one (never, as the editor keeps them valid).</summary>
        EyeCrop Chosen() => mode == EyeCrop.Kind.Auto ? EyeCrop.Auto : mode == EyeCrop.Kind.Full ? EyeCrop.Full : EyeCrop.Custom(custom[0], custom[1]);

        void Update()
        {
            ModeText.Text = mode == EyeCrop.Kind.Auto
                ? "Automatic: the trainer picks the square around your eye from your recordings. This is the default."
                : mode == EyeCrop.Kind.Full
                    ? "Whole frame: the model sees the whole camera image. Your eye then takes up less of what the model sees."
                    : "Custom: drag a rectangle to move it, or drag a corner or an edge to resize it (at least 30 % of the image each way). A rectangle that isn't square is stretched to a square for the model.";
            SameBoth.Visibility = mode == EyeCrop.Kind.Custom ? Visibility.Visible : Visibility.Collapsed;
            var c = Chosen();
            bool changed = c != null && !c.Same(saved);
            if (changed) saveNote = null;
            SaveButton.IsEnabled = changed && host.TypeDir != null;
            Draw(lastSlipL, lastSlipR);
        }

        EyeSlipOffset lastSlipL, lastSlipR;

        void Draw(EyeSlipOffset slipL, EyeSlipOffset slipR)
        {
            lastSlipL = slipL; lastSlipR = slipR;
            for (int e = 0; e < 2; e++)
            {
                double[] chosen = mode == EyeCrop.Kind.Auto ? null : mode == EyeCrop.Kind.Full ? new[] { 0.0, 0.0, 1.0, 1.0 } : custom[e];
                layers[e].FrameW = frameW; layers[e].FrameH = frameH;
                layers[e].Set(ModelRect(e == 1, e == 0 ? slipL : slipR), chosen, mode == EyeCrop.Kind.Custom);
            }
            LegendText.Text = !hasModel ? "No model yet. Solid: the crop for the next training."
                : modelSpec == null ? "The running model's crop is not known. Solid: the crop for the next training."
                : "Dashed: what the model running now is given (it moves with headset slips). Solid: the crop for the next training.";
        }

        /// <summary>The running model's crop (moved by the slip offset) normalised to the frame; null without a model.</summary>
        double[] ModelRect(bool right, EyeSlipOffset slip)
        {
            if (modelSpec == null) return null;
            modelSpec.CropRect(right, frameW, frameH, slip, out int x, out int y, out int w, out int h);
            return new[] { x / (double)frameW, y / (double)frameH, (x + w) / (double)frameW, (y + h) / (double)frameH };
        }

        /// <summary>The model's input spec from its model_meta.json, read again when the file changes (a training replaced the model).</summary>
        void LoadMeta()
        {
            string dir = host.TypeDir;
            hasModel = EyeModels.HasModel(dir);
            if (!hasModel) { modelSpec = null; metaTime = DateTime.MinValue; return; }
            string path = Path.Combine(dir, "model_meta.json");
            try
            {
                var t = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
                if (t == metaTime && modelSpec != null) return;
                metaTime = t;
                Dictionary<string, object> meta = null;
                if (t != DateTime.MinValue)
                    using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var r = new StreamReader(f))
                        meta = new JavaScriptSerializer().DeserializeObject(r.ReadToEnd()) as Dictionary<string, object>;
                modelSpec = EyeInputSpec.FromMeta(meta ?? new Dictionary<string, object>(), out _);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ArgumentException || e is InvalidOperationException) { modelSpec = null; }
        }

        void Release() { lease?.Dispose(); lease = null; watched = null; }

        /// <summary>One refresh: the newest live camera images (a lease on the engine's live feed while shown), the model's crop on them.</summary>
        void Refresh()
        {
            if (WindowState == WindowState.Minimized) { Release(); return; }
            if (!timer.IsEnabled) timer.Start();
            var tap = host.LiveTap;
            if (!ReferenceEquals(tap, watched)) { lease?.Dispose(); watched = tap; lease = tap?.Watch(); }
            var s = tap?.Latest;
            bool live = s != null && EyeEngine.Now - s.T <= StaleS;
            var fl = live ? s.CameraL : null; var fr = live ? s.CameraR : null;
            var any = fl ?? fr;
            if (any != null && (any.Width != frameW || any.Height != frameH)) { frameW = any.Width; frameH = any.Height; }
            Show(LeftImage, LeftNoImage, 0, fl);
            Show(RightImage, RightNoImage, 1, fr);
            LoadMeta();
            Draw(live ? s.SlipL : default, live ? s.SlipR : default);
            string status = host.TypeDir == null ? "Connect the headset first."
                : saveNote ?? (live ? "" : tap == null ? "No camera images: start eye tracking on the Eye page to see them." : "Waiting for camera images…");
            if (StatusText.Text != status) StatusText.Text = status;
        }

        void Show(System.Windows.Controls.Image image, System.Windows.Controls.TextBlock none, int i, GrayFrame frame)
        {
            none.Visibility = frame == null ? Visibility.Visible : Visibility.Collapsed;
            if (frame == null) { image.Source = null; bitmaps[i] = null; return; }
            var b = bitmaps[i];
            if (b == null || b.PixelWidth != frame.Width || b.PixelHeight != frame.Height)
                image.Source = b = bitmaps[i] = new WriteableBitmap(frame.Width, frame.Height, 96, 96, PixelFormats.Gray8, null);
            b.WritePixels(new Int32Rect(0, 0, frame.Width, frame.Height), frame.Pixels, frame.Width, 0);
        }

        void OnSave(object sender, RoutedEventArgs e)
        {
            var c = Chosen();
            string dir = host.TypeDir;
            if (c == null || dir == null) return;
            var cfg = host.Config;
            var before = cfg.Crop;
            cfg.Crop = c;
            try { cfg.Save(EyeModels.ConfigPath(dir)); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                cfg.Crop = before;
                saveNote = "The crop could not be saved: " + ex.Message;
                Refresh();
                return;
            }
            saved = c;
            Update();
            saveNote = "Saved. The next training uses this crop: train again on the Eye page to use it. The model running now keeps its own crop until then.";
            Refresh();
        }

        void OnClose(object sender, RoutedEventArgs e) => Close();
    }
}
