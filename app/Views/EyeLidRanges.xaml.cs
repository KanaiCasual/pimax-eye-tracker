using System;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using DreamAirEye.Backend;
using DreamAirEye.Eye;
using Handle = DreamAirEye.Eye.EyeCalibration.LidHandle;

namespace DreamAirEye.Views
{
    /// <summary>
    /// The live eyelid response and the user's own eyelid points (<see cref="EyeCalibration.ManualLids"/>), for the Eye page's Advanced
    /// fold. Per eye: how open the avatar's eye is now (the engine's output), the model's readings, and a line of the model's openness
    /// reading 0..1 with the closed and open points and the wide start and full points. Switches, drags and Reset are saved in this
    /// headset type's calibration.json and the points handed to the running engine at once (<see cref="EyeHost.ApplyManualLids"/>: its
    /// filters and learned state are left as they are), at most <see cref="ApplyHz"/> times a second while dragging. Refreshes at
    /// <see cref="Hz"/> only while shown; the engine builds its live snapshots only while some view watches.
    /// </summary>
    public partial class EyeLidRanges : UserControl
    {
        public const double Hz = 20, ApplyHz = 10;
        const double StaleS = 1.0;
        readonly EyeHost host;
        readonly DispatcherTimer timer;
        readonly EyeLidTrack[] tracks;
        readonly EyeLiveBars[] bars;
        readonly TextBlock[] texts;
        readonly Brush openFill;
        EyeLiveTap watched;
        IDisposable lease;
        EyeCalibration cal = new EyeCalibration();
        string calPath;
        DateTime calStamp;
        bool dragging, pending;
        string saveError;
        double appliedAt = double.NegativeInfinity;

        public EyeLidRanges(EyeHost host)
        {
            this.host = host;
            InitializeComponent();
            tracks = new[] { LeftTrack, RightTrack };
            bars = new[] { LeftBars, RightBars };
            texts = new[] { LeftText, RightText };
            openFill = (Brush)FindResource("B.Secondary");
            for (int e = 0; e < 2; e++)
            {
                int eye = e;
                tracks[e].Moved += (h, v) => OnMoved(eye, h, v);
                tracks[e].DragStarted += () => dragging = true;
                tracks[e].DragEnded += OnDragEnded;
            }
            ManualSwitch.Click += (s, e) => { cal.SetManual(ManualSwitch.IsChecked == true); Push(true, true); };
            LinkSwitch.Click += (s, e) => { cal.Manual.Link = LinkSwitch.IsChecked == true; Push(true, false); };
            ResetButton.Click += (s, e) => { cal.ResetManual(); Push(true, cal.Manual.Enabled); };
            timer = new DispatcherTimer(TimeSpan.FromSeconds(1 / Hz), DispatcherPriority.Render, (s, e) => Refresh(), Dispatcher);
            timer.Stop();
            IsVisibleChanged += (s, e) => { if (IsVisible) Start(); else Stop(); };
            Unloaded += (s, e) => Stop();
            Reload(true);
            ShowLive(null);
        }

        void Start()
        {
            Reload(false);
            if (!timer.IsEnabled) timer.Start();
            Refresh();
        }

        /// <summary>Hidden: no refreshes and no lease on the engine's live feed (a drag still under way is saved).</summary>
        public void Stop()
        {
            timer.Stop();
            lease?.Dispose(); lease = null; watched = null;
            if (pending) OnDragEnded();
        }

        /// <summary>calibration.json again when it changed on disk (a section, a quick calibration, another window), unless a drag is under way.</summary>
        void Reload(bool force)
        {
            string path = host.TypeDir != null ? EyeModels.CalibrationPath(host.TypeDir) : null;
            DateTime stamp = DateTime.MinValue;
            try { if (path != null && File.Exists(path)) stamp = File.GetLastWriteTimeUtc(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            if (!force && (dragging || pending || (path == calPath && stamp == calStamp))) return;
            calPath = path; calStamp = stamp;
            cal = path != null ? EyeCalibration.Load(path) : new EyeCalibration();
            ShowPoints();
        }

        void ShowPoints()
        {
            bool on = cal.Manual.Enabled;
            ManualSwitch.IsChecked = on;
            LinkSwitch.IsChecked = cal.Manual.Link;
            bool can = calPath != null;
            ManualSwitch.IsEnabled = LinkSwitch.IsEnabled = ResetButton.IsEnabled = can;
            for (int e = 0; e < 2; e++)
            {
                tracks[e].Points = on ? cal.ManualPoints(e) : cal.ModelPoints(e);
                tracks[e].IsEnabled = can && on;
            }
        }

        void OnMoved(int eye, Handle h, double value)
        {
            if (!cal.Manual.Enabled) return;
            cal.MoveManual(eye, h, value);
            for (int e = 0; e < 2; e++) tracks[e].Points = cal.ManualPoints(e);
            pending = true;
            if (EyeEngine.Now - appliedAt >= 1 / ApplyHz) Push(false, true);
        }

        void OnDragEnded()
        {
            dragging = false;
            if (pending) Push(true, true);
        }

        /// <summary>
        /// The manual points as they are now, on top of calibration.json as it is on disk (a section may have saved meanwhile): saved
        /// when <paramref name="save"/>, handed to the running engine when <paramref name="apply"/> (the points only).
        /// </summary>
        void Push(bool save, bool apply)
        {
            if (calPath == null) return;
            var fresh = EyeCalibration.Load(calPath);
            fresh.Manual = cal.Manual.Clone();
            if (save)
            {
                try
                {
                    fresh.Save(calPath);
                    calStamp = File.GetLastWriteTimeUtc(calPath);
                    pending = false;
                    saveError = null;
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                    saveError = "Your eyelid points could not be saved: " + e.Message;
                }
            }
            cal = fresh;
            if (apply) { host.ApplyManualLids(fresh.Manual); appliedAt = EyeEngine.Now; }
            ShowPoints();
        }

        void Refresh()
        {
            Reload(false);
            var w = Window.GetWindow(this);
            if (w != null && w.WindowState == WindowState.Minimized) { lease?.Dispose(); lease = null; watched = null; return; }
            var tap = host.LiveTap;
            if (!ReferenceEquals(tap, watched))
            {
                lease?.Dispose();
                watched = tap; lease = tap?.Watch();
            }
            var s = tap?.Latest;
            ShowLive(s == null || EyeEngine.Now - s.T > StaleS ? null : s);
        }

        void ShowLive(EyeLiveSnapshot s)
        {
            string F(double v) => v.ToString("0.00", CultureInfo.CurrentCulture);
            for (int e = 0; e < 2; e++)
            {
                var raw = s == null ? default : e == 0 ? s.RawL : s.RawR;
                double sent = s == null || !raw.Present ? double.NaN : e == 0 ? s.Out.OpenL : s.Out.OpenR;
                tracks[e].LiveOpen = raw.Present ? raw.Open : double.NaN;
                tracks[e].LiveWide = raw.Present ? raw.Wide : double.NaN;
                bars[e].Set(new[] { new EyeLiveBars.Row { Label = "Avatar", Value = sent, Fill = openFill } });
                texts[e].Text = !raw.Present ? "Model: –"
                    : "Model: open " + F(raw.Open) + ", wide " + F(raw.Wide) + "   Avatar: " + Math.Round(100 * sent).ToString(CultureInfo.CurrentCulture) + " %";
            }
            string note = saveError ?? (s == null ? "Live readings show while the engine runs." : null);
            if (State.Text != (note ?? "")) State.Text = note ?? "";
            State.Visibility = note == null ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    /// <summary>
    /// One eye's line of the model's raw reading, 0 at the left to 1 at the right: round points on the line for fully closed and fully
    /// open, points under it for where wide starts and where it is full, a tick for the model's openness reading now (and a small one
    /// under the line for its wide reading). Drag a point with the mouse; with the keyboard, Up and Down pick a point and Left and
    /// Right move it (Shift: in bigger steps).
    /// </summary>
    public sealed class EyeLidTrack : FrameworkElement
    {
        const double Pad = 10, LineY = 14, WideY = 30, Knob = 6, HitX = 12, Total = 42;
        static readonly Handle[] Order = { Handle.Closed, Handle.Open, Handle.WideStart, Handle.WideFull };
        EyeCalibration.LidPoints points = new EyeCalibration.LidPoints { Closed = 0, Open = 1, WideStart = 0, WideFull = 1 };
        double liveOpen = double.NaN, liveWide = double.NaN;
        Handle selected = Handle.Open;
        Handle? drag;
        Brush track, lid, wide, tick, text, focus;

        /// <summary>A point moved to a raw value (0..1) by the user.</summary>
        public event Action<Handle, double> Moved;
        public event Action DragStarted, DragEnded;

        public EyeLidTrack()
        {
            Focusable = true;
            FocusVisualStyle = null;
            IsEnabledChanged += (s, e) => { Opacity = IsEnabled ? 1 : 0.45; InvalidateVisual(); };
            GotKeyboardFocus += (s, e) => InvalidateVisual();
            LostKeyboardFocus += (s, e) => InvalidateVisual();
            ToolTip = "Round points: fully closed and fully open. Points under the line: where wide starts and where it is full.";
        }

        public EyeCalibration.LidPoints Points { get => points; set { points = value; InvalidateVisual(); } }
        public double LiveOpen { get => liveOpen; set { if (!Same(liveOpen, value)) { liveOpen = value; InvalidateVisual(); } } }
        public double LiveWide { get => liveWide; set { if (!Same(liveWide, value)) { liveWide = value; InvalidateVisual(); } } }
        static bool Same(double a, double b) => a == b || (double.IsNaN(a) && double.IsNaN(b));

        double Width0 => Math.Max(20, ActualWidth - 2 * Pad);
        double X(double v) => Pad + Width0 * Math.Max(0, Math.Min(1, v));
        double V(double x) => Math.Max(0, Math.Min(1, (x - Pad) / Width0));
        static bool IsWide(Handle h) => h == Handle.WideStart || h == Handle.WideFull;

        protected override Size MeasureOverride(Size available) => new Size(double.IsInfinity(available.Width) ? 200 : available.Width, Total);

        protected override void OnRender(DrawingContext dc)
        {
            if (track == null)
            {
                if (!(TryFindResource("B.Track") is Brush t)) return;
                track = t; lid = (Brush)FindResource("B.Secondary"); wide = (Brush)FindResource("B.Text");
                tick = (Brush)FindResource("B.Accent"); text = (Brush)FindResource("B.TextSecondary"); focus = (Brush)FindResource("B.Accent");
            }
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, Total)); // the whole strip takes the mouse
            dc.DrawRoundedRectangle(track, null, new Rect(Pad, LineY - 2, Width0, 4), 2, 2);
            dc.DrawRectangle(lid, null, new Rect(X(points.Closed), LineY - 2, Math.Max(0, X(points.Open) - X(points.Closed)), 4));
            dc.DrawRectangle(track, null, new Rect(Pad, WideY - 1, Width0, 2));
            dc.DrawRectangle(wide, null, new Rect(X(points.WideStart), WideY - 1, Math.Max(0, X(points.WideFull) - X(points.WideStart)), 2));
            if (!double.IsNaN(liveOpen)) dc.DrawRectangle(tick, null, new Rect(X(liveOpen) - 1, LineY - 10, 2, 20));
            if (!double.IsNaN(liveWide)) dc.DrawRectangle(tick, null, new Rect(X(liveWide) - 1, WideY - 5, 2, 10));
            var ring = new Pen(focus, 2);
            bool focused = IsKeyboardFocused;
            foreach (var h in Order)
            {
                double x = X(points[h]);
                bool mark = focused && h == selected || drag == h;
                if (IsWide(h))
                {
                    var g = new StreamGeometry();
                    using (var c = g.Open())
                    {
                        c.BeginFigure(new Point(x, WideY - 1), true, true);
                        c.LineTo(new Point(x + Knob, WideY + Knob + 3), true, false);
                        c.LineTo(new Point(x - Knob, WideY + Knob + 3), true, false);
                    }
                    g.Freeze();
                    dc.DrawGeometry(wide, mark ? ring : null, g);
                }
                else dc.DrawEllipse(lid, mark ? ring : null, new Point(x, LineY), Knob, Knob);
            }
            if (drag.HasValue)
            {
                double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
                var face = new Typeface(TextElement.GetFontFamily(this), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
                var label = new FormattedText(points[drag.Value].ToString("0.00", CultureInfo.CurrentCulture), CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, face, 11, text, dpi);
                double x = Math.Max(0, Math.Min(ActualWidth - label.Width, X(points[drag.Value]) - label.Width / 2));
                dc.DrawText(label, new Point(x, IsWide(drag.Value) ? Total - label.Height + 4 : -2));
            }
        }

        /// <summary>The point under <paramref name="p"/>: round points on the upper half, wide points on the lower; the nearest within reach.</summary>
        Handle? Hit(Point p)
        {
            bool wideRow = p.Y > (LineY + WideY) / 2;
            Handle? best = null; double bestD = HitX;
            foreach (var h in Order)
            {
                if (IsWide(h) != wideRow) continue;
                double d = Math.Abs(X(points[h]) - p.X);
                // two points on top of each other: the one the mouse is past (dragging out of the stack the way it moves)
                if (d < bestD || (d == bestD && best.HasValue && p.X > X(points[h]) == (h == Handle.Open || h == Handle.WideFull))) { best = h; bestD = d; }
            }
            return best;
        }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonDown(e);
            Focus();
            var h = Hit(e.GetPosition(this));
            if (!h.HasValue) return;
            selected = h.Value; drag = h;
            CaptureMouse();
            DragStarted?.Invoke();
            e.Handled = true;
            InvalidateVisual();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!drag.HasValue)
            {
                Cursor = IsEnabled && Hit(e.GetPosition(this)).HasValue ? Cursors.SizeWE : null;
                return;
            }
            Moved?.Invoke(drag.Value, V(e.GetPosition(this).X));
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonUp(e);
            if (drag.HasValue) { ReleaseMouseCapture(); e.Handled = true; }
        }

        protected override void OnLostMouseCapture(MouseEventArgs e)
        {
            base.OnLostMouseCapture(e);
            if (!drag.HasValue) return;
            drag = null;
            InvalidateVisual();
            DragEnded?.Invoke();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            int i = Array.IndexOf(Order, selected);
            double step = (Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? 0.05 : 0.01;
            switch (e.Key)
            {
                case Key.Up: selected = Order[(i + Order.Length - 1) % Order.Length]; break;
                case Key.Down: selected = Order[(i + 1) % Order.Length]; break;
                case Key.Left: DragStarted?.Invoke(); Moved?.Invoke(selected, points[selected] - step); DragEnded?.Invoke(); break;
                case Key.Right: DragStarted?.Invoke(); Moved?.Invoke(selected, points[selected] + step); DragEnded?.Invoke(); break;
                default: return;
            }
            e.Handled = true;
            InvalidateVisual();
        }
    }
}
