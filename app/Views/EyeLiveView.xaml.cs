// The eye tracking engine's live view, modelled on Dream Air Eye Tracking's (app.py _overlay, _update_live_view and Bar),
// Copyright (C) 2026 Venti FBT LLC, used with the author's permission. See ATTRIBUTION.txt.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DreamAirEye.Backend;
using DreamAirEye.Eye;

namespace DreamAirEye.Views
{
    /// <summary>One eye as the live view shows it. NaN: not provided.</summary>
    public sealed class EyeLiveEye
    {
        /// <summary>A camera frame of this eye went into the pass; the model saw an eye in it.</summary>
        public bool HasFrame, Present;
        /// <summary>Processed values, 0..1: openness, squint, wide, the gaze confidence (EyeOutput.ConfL / ConfR).</summary>
        public double Open = double.NaN, Squint = double.NaN, Wide = double.NaN, Confidence = double.NaN;
        /// <summary>The model's eyebrows after calibration (EyePred.BrowUp / BrowDown), 0..1: what it reads whether or not they are sent (live.brow_gain).</summary>
        public double BrowUp = double.NaN, BrowDown = double.NaN;
        /// <summary>The gaze on the field (x right, y up, each −1..1): the model's output, after calibration, and as sent; null without.</summary>
        public Point? Raw, Calibrated, Sent;
        /// <summary>This eye's gaze as sent is the other eye's (its own is lost this frame).</summary>
        public bool Borrowing;
        public string Text = "";
        /// <summary>The headset slip follower for this eye in words (<see cref="EyeLiveValues.SlipLine"/>); empty when it is off.</summary>
        public string Slip = "";
    }

    /// <summary>A snapshot mapped for display (<see cref="From"/>).</summary>
    public sealed class EyeLiveValues
    {
        /// <summary>The field's half-widths in degrees, as Dream Air Eye Tracking's gaze canvas.</summary>
        public const double FieldYawDeg = 40, FieldPitchDeg = 35;

        public EyeLiveEye Left, Right;
        /// <summary>Both eyes combined after processing (EyeOutput.CombinedYaw / CombinedPitch).</summary>
        public Point? Combined;
        public bool GazeValid;
        /// <summary>The outlier gate's counters since the engine started, and the events since the previous snapshot.</summary>
        public long Held, Rejected, Invalid, LidDips, NewHeld, NewRejected, NewInvalid, NewLidDips;
        public string RateText = "";

        public static Point FieldPoint(double yawDeg, double pitchDeg) =>
            new Point(Math.Max(-1, Math.Min(1, yawDeg / FieldYawDeg)), Math.Max(-1, Math.Min(1, pitchDeg / FieldPitchDeg)));

        static readonly CultureInfo C = CultureInfo.CurrentCulture;
        static string F2(double v) => double.IsNaN(v) ? "–" : v.ToString("0.00", C);
        static string Deg(double v) => (v < -0.5 ? "−" : "+") + Math.Abs(v).ToString("0", C) + "°";

        /// <summary>The values to show for a snapshot; <paramref name="previous"/> (the one shown before, or null) gives the new gate events.</summary>
        public static EyeLiveValues From(EyeLiveSnapshot s, EyeLiveSnapshot previous)
        {
            var v = new EyeLiveValues();
            var o = s.Out;
            bool gaze = o.GazeValid && (o.PresentL || o.PresentR);
            v.Left = Cnn(s.InputL != null, s.RawL, s.CalL, o.OpenL, o.SquintL, o.WideL, o.ConfL, gaze, o.LeftYaw, o.LeftPitch, o.BorrowL, "right");
            v.Right = Cnn(s.InputR != null, s.RawR, s.CalR, o.OpenR, o.SquintR, o.WideR, o.ConfR, gaze, o.RightYaw, o.RightPitch, o.BorrowR, "left");
            v.Left.Slip = SlipLine(s.SlipStatusL); v.Right.Slip = SlipLine(s.SlipStatusR);
            if (!s.NoModel)
            {
                // the pupil's width in mm (2 to 8 mm over the 0..1 the outputs carry), when it is being measured
                string Pupil(float norm) => float.IsNaN(norm) ? "" : " Pupil " + (EyeDilation.MinMm + norm * (EyeDilation.MaxMm - EyeDilation.MinMm)).ToString("0.0", C) + " mm.";
                if (v.Left.Present) v.Left.Text += Pupil(o.PupilL);
                if (v.Right.Present) v.Right.Text += Pupil(o.PupilR);
            }
            if (s.NoModel)
            {
                v.Left.Text = s.CameraL != null ? "Camera picture only: there is no model yet." : "No camera frame.";
                v.Right.Text = s.CameraR != null ? "Camera picture only: there is no model yet." : "No camera frame.";
            }
            v.GazeValid = gaze;
            v.Combined = FieldPoint(o.CombinedYaw, o.CombinedPitch);
            var g = s.Gate ?? new EyeGateCounters();
            var p = previous != null && previous.Gate != null && previous.Seq < s.Seq ? previous.Gate : null;
            long New(long now, long before) => p == null ? 0 : Math.Max(0, now - before);
            v.Held = g.JumpHeld; v.Rejected = g.Confidence + g.Disagreement; v.Invalid = g.HoldExpired; v.LidDips = g.LidDip;
            if (p != null)
            {
                v.NewHeld = New(g.JumpHeld, p.JumpHeld);
                v.NewRejected = New(g.Confidence, p.Confidence) + New(g.Disagreement, p.Disagreement);
                v.NewInvalid = New(g.HoldExpired, p.HoldExpired);
                v.NewLidDips = New(g.LidDip, p.LidDip);
            }
            v.RateText = "Engine " + s.OutputFps.ToString("0", C) + " fps · cameras " + s.CameraFpsL.ToString("0", C) + " / " + s.CameraFpsR.ToString("0", C)
                         + " fps · inference " + s.InferMs.ToString("0.0", C) + " ms · frame " + s.Frame.ToString(C);
            return v;
        }

        /// <summary>
        /// One eye's slip follower in a line: how far the crop is moved (camera px), how well the face matches the reference (1 = the
        /// same picture) and what it is doing (following, held at the camera edge, no reference yet...); empty when following is off.
        /// </summary>
        public static string SlipLine(EyeSlipStatus st)
        {
            if (!st.Active) return "";
            return "Slip: " + EyeSlipFollower.Words(st.Offset) + (double.IsNaN(st.Peak) ? "" : ", match " + st.Peak.ToString("0.00", C)) + ", " + EyeSlipFollower.Words(st.Condition) + ".";
        }

        static EyeLiveEye Cnn(bool hasFrame, EyeRaw raw, EyePred cal, float open, float squint, float wide, float conf,
                              bool gaze, float sentYaw, float sentPitch, bool borrow, string other)
        {
            var e = new EyeLiveEye { HasFrame = hasFrame, Present = hasFrame && raw.Present };
            if (gaze) { e.Sent = FieldPoint(sentYaw, sentPitch); e.Borrowing = borrow; }
            if (!e.Present)
            {
                e.Text = (hasFrame ? "No eye seen." : "No camera frame.") + (gaze && borrow ? " Sent: the " + other + " eye's gaze." : "");
                return e;
            }
            e.Open = open; e.Squint = squint; e.Wide = wide; e.Confidence = conf;
            if (cal.Present) { e.BrowUp = cal.BrowUp; e.BrowDown = cal.BrowDown; }
            e.Raw = FieldPoint(raw.YawDeg, raw.PitchDeg);
            if (cal.Present) e.Calibrated = FieldPoint(cal.Yaw, cal.Pitch);
            e.Text = "Model gaze " + Deg(raw.YawDeg) + " " + Deg(raw.PitchDeg)
                     + (cal.Present ? ", calibrated " + Deg(cal.Yaw) + " " + Deg(cal.Pitch) : "")
                     + (gaze ? (borrow ? ", sent: the " + other + " eye's gaze" : ", sent " + Deg(sentYaw) + " " + Deg(sentPitch)) : "")
                     + ". Model open " + F2(raw.Open) + "." + (raw.HasSeen ? " Eye in the picture " + F2(raw.Seen) + "." : "");
            return e;
        }
    }

    /// <summary>What one eye's overlay layer draws, in pixels of the displayed (unmirrored) model input, <see cref="Size"/> square.</summary>
    public sealed class EyeOverlayData
    {
        public int Size;
        /// <summary>Measured in the image (<see cref="EyePupil.Find"/>), not by the model; null when the image has no candidate. Drawn only when confident.</summary>
        public EyePupilFix? Pupil;
        /// <summary>The iris measured in the image (<see cref="EyeIris.Find"/>); null when none. Drawn only when confident.</summary>
        public EyeIrisFix? Iris;
        /// <summary>The lids measured in the image (<see cref="EyeLids.Find"/>) around the eye's centre (<see cref="CentreX"/>, <see cref="CentreY"/>); null without.</summary>
        public EyeLidFix Lids;
        /// <summary>The eye's centre the lids were searched around: the pupil, else the previous frame's, else the iris, else the image centre.</summary>
        public double CentreX, CentreY;
        public EyeCentreFrom CentreFrom;
        /// <summary>The model's gaze arrow and its openness as lid lines, placed at the pupil when it is confident, else at the eye centre.</summary>
        public double ArrowX0, ArrowY0, ArrowX1, ArrowY1, UpperLidY, LowerLidY, LidCx;
        /// <summary>The model's wide output (0..1; NaN without a model) and the neutral and wide lines it draws (<see cref="EyeOverlayGeometry.WideLine"/>).</summary>
        public double Wide = double.NaN, NeutralLidY, WideLineY;
        /// <summary>The wide line is drawn once the model reads wide at all (below it the eye is relaxed and the neutral line would only clutter).</summary>
        public const double WideShownFrom = 0.05;
        public bool ShowsWide => HasModel && Wide >= WideShownFrom;
        public bool HasModel;
        /// <summary>A model with the pupil output (contract v3.1): its pupil centre in pixels of the displayed input (kept inside the image), and how sure it is the pupil shows.</summary>
        public bool HasModelPupil;
        public double ModelPupilX, ModelPupilY, ModelPupilVisible;
        /// <summary>A model with the iris output (contract v3.2): its iris circle in pixels of the displayed input, and how sure it is the iris shows.</summary>
        public bool HasModelIris;
        public double ModelIrisX, ModelIrisY, ModelIrisR, ModelIrisVisible;
        /// <summary>A model with the lid output (contract v3.2): its lid points in pixels of the displayed input, left to right; null without.</summary>
        public double[] ModelLidX, ModelLidUpperY, ModelLidLowerY;
        /// <summary>Occlusion sensitivity per cell (EyeHeatmap.Grid², row-major), and the value drawn at full strength; null without one.</summary>
        public float[] Heat;
        public double HeatMax;

        /// <summary>A copy drawing <paramref name="heat"/> as its heatmap (the finders' results are kept).</summary>
        public EyeOverlayData WithHeat(float[] heat)
        {
            var d = (EyeOverlayData)MemberwiseClone();
            d.Heat = heat; d.HeatMax = 0;
            if (heat != null) foreach (var v in heat) d.HeatMax = Math.Max(d.HeatMax, v);
            return d;
        }

        /// <summary>The engine says no eye is in front of this camera (the headset is off): nothing is searched for or drawn but a note.</summary>
        public bool NoEye { get; private set; }
        public static EyeOverlayData Absent(int size) => new EyeOverlayData { Size = size, NoEye = true };

        /// <summary>The network's outline of the eye (<see cref="EyeOutline.Find"/>); null without. Drawn, when confident, instead of every other source.</summary>
        public EyeOutlineFix Outline { get; set; }
        /// <summary>The lids, and the iris, are drawn from the outline.</summary>
        public bool OutlineLids => Outline != null && Outline.Confident && Outline.UpperX != null && Outline.UpperX.Length > 1;
        public bool OutlineIris => Outline != null && Outline.Confident && Outline.HasIris;
        /// <summary>A confident pupil to draw, or null ("pupil not found").</summary>
        public EyePupilFix? ShownPupil => Pupil is EyePupilFix p && p.Confident ? Pupil : null;
        /// <summary>A confident iris to draw, or null.</summary>
        public EyeIrisFix? ShownIris => !OutlineLids && Iris is EyeIrisFix i && i.Confident ? Iris : null;
        /// <summary>The tracked lids are drawn (<see cref="UseTrackedLids"/>); otherwise the openness lines, drawn as an estimate.</summary>
        public bool TrackedLids => !OutlineLids && UseTrackedLids(Lids);
        /// <summary>No confident lids in the image, but the model has its own lid curves: they are drawn as the lids, solid and marked as the model's (they follow the image's to a pixel or two, and never drop out).</summary>
        public bool LidsFromModel => !OutlineLids && !TrackedLids && ModelLidX != null;
        /// <summary>No confident iris in the image, but the model sees the iris: its circle is drawn as the iris, solid and marked as the model's. Not beside the outline's lids: an iris they leave out is too covered to place.</summary>
        public bool IrisFromModel => !OutlineLids && ShownIris == null && HasModelIris && ModelIrisVisible >= 0.5;

        /// <summary>The lids measured in the image are drawn only when the finder is confident; otherwise the model's openness lines stand in, marked as an estimate.</summary>
        public static bool UseTrackedLids(EyeLidFix lids) => lids != null && lids.Confident && lids.UpperX != null && lids.UpperX.Length > 1;

        /// <summary>The label in the image's corner when no pupil is drawn: whether the iris places the eye instead; null when the pupil is drawn.</summary>
        public static string FinderNote(bool pupil, bool iris) => pupil ? null : iris ? EyeOverlayLayer.PupilNotFoundIrisFound : EyeOverlayLayer.PupilNotFound;

        /// <summary>
        /// The overlay for one eye: <paramref name="image"/> is the displayed model input; raw is the model's output for it. Without a
        /// confident pupil the arrow starts at the fixed eye centre, the centre of the model's input: the whole camera frame for a v2
        /// model, the model's eye crop for a v3 one (its input is that crop). The lids are searched around the pupil, else
        /// <paramref name="previous"/>'s centre (this eye's last overlay: a closed eye shows no pupil), else the iris, else the image centre. Costs a few
        /// milliseconds (the pupil search most): call it off the UI thread. A confident <paramref name="outline"/> replaces the
        /// image's lid and iris searches.
        /// </summary>
        public static EyeOverlayData For(byte[] image, int size, EyeRaw raw, float[] heat, EyeOverlayData previous = null, EyeOutlineFix outline = null)
        {
            var d = new EyeOverlayData { Size = size, Pupil = EyePupil.Find(image, size, size), Heat = heat, Outline = outline };
            if (!d.OutlineLids) d.Iris = EyeIris.Find(image, size, size, d.Pupil);
            if (heat != null) { double m = 0; foreach (var v in heat) m = Math.Max(m, v); d.HeatMax = m; }
            double cx = size / 2.0, cy = size / 2.0;
            if (d.ShownPupil is EyePupilFix p) { cx = p.X + 0.5; cy = p.Y + 0.5; }
            // The lids' centre: measured on the user's 2026-12-14 recording, the iris's centre and radius made the lid search worse
            // on half-closed eyes (an iris found on a lid fold), so the previous frame's centre comes before it and the band keeps
            // its default width (the iris radius is not passed).
            if (d.ShownPupil != null) { d.CentreX = cx; d.CentreY = cy; d.CentreFrom = EyeCentreFrom.Pupil; }
            else if (previous != null && previous.Size == size && previous.CentreFrom != EyeCentreFrom.ImageCentre)
            { d.CentreX = previous.CentreX; d.CentreY = previous.CentreY; d.CentreFrom = EyeCentreFrom.Previous; }
            else if (d.OutlineIris && outline.IrisX >= 0 && outline.IrisX <= size && outline.IrisY >= 0 && outline.IrisY <= size) { d.CentreX = outline.IrisX; d.CentreY = outline.IrisY; d.CentreFrom = EyeCentreFrom.Iris; }
            else if (d.ShownIris is EyeIrisFix i && i.X >= 0 && i.X <= size && i.Y >= 0 && i.Y <= size) { d.CentreX = i.X; d.CentreY = i.Y; d.CentreFrom = EyeCentreFrom.Iris; }
            else { d.CentreX = size / 2.0; d.CentreY = size / 2.0; d.CentreFrom = EyeCentreFrom.ImageCentre; }
            if (!d.OutlineLids) d.Lids = EyeLids.Find(image, size, size, d.CentreX, d.CentreY, double.NaN);
            if (raw.Present)
            {
                d.HasModel = true;
                d.ArrowX0 = cx; d.ArrowY0 = cy;
                EyeOverlayGeometry.Arrow(cx, cy, raw.YawDeg, raw.PitchDeg, size, out d.ArrowX1, out d.ArrowY1);
                EyeOverlayGeometry.LidLines(cy, raw.Open, size, out d.UpperLidY, out d.LowerLidY);
                d.Wide = raw.Wide;
                EyeOverlayGeometry.WideLine(cy, raw.Wide, size, out d.NeutralLidY, out d.WideLineY);
                d.LidCx = cx;
                double In(double v) => Math.Max(0, Math.Min(size, v * (double)size));
                if (raw.HasPupil)
                {
                    d.HasModelPupil = true;
                    d.ModelPupilX = In(raw.PupilU);
                    d.ModelPupilY = In(raw.PupilV);
                    d.ModelPupilVisible = raw.PupilVisible;
                }
                if (raw.HasIris)
                {
                    d.HasModelIris = true;
                    d.ModelIrisX = In(raw.IrisU); d.ModelIrisY = In(raw.IrisV);
                    d.ModelIrisR = Math.Max(0, Math.Min(size, raw.IrisR * (double)size));
                    d.ModelIrisVisible = raw.IrisVisible;
                }
                if (raw.HasLids)
                {
                    int n = EyeRaw.LidU.Length;
                    d.ModelLidX = new double[n]; d.ModelLidUpperY = new double[n]; d.ModelLidLowerY = new double[n];
                    for (int k = 0; k < n; k++) { d.ModelLidX[k] = EyeRaw.LidU[k] * size; d.ModelLidUpperY[k] = In(raw.LidUpper[k]); d.ModelLidLowerY[k] = In(raw.LidLower[k]); }
                }
            }
            return d;
        }
    }

    /// <summary>Where the eye's centre for the lid search came from (<see cref="EyeOverlayData.CentreFrom"/>).</summary>
    public enum EyeCentreFrom { ImageCentre, Pupil, Iris, Previous }

    /// <summary>Overlays over one eye image (<see cref="EyeOverlayData"/>), scaled to the image's size on screen.</summary>
    public sealed class EyeOverlayLayer : FrameworkElement
    {
        EyeOverlayData data;
        static readonly Brush Heat = Frozen(Color.FromRgb(0xFF, 0x8A, 0x3D)), PupilBrush = Frozen(Color.FromRgb(0x4F, 0xC3, 0xF7)),
            ArrowBrush = Frozen(Color.FromRgb(0xFF, 0xEB, 0x3B)), LidBrush = Frozen(Color.FromRgb(0xE1, 0xE1, 0xE1)), LabelBg = Frozen(Color.FromArgb(0xA0, 0, 0, 0)),
            ModelPupilBrush = Frozen(Color.FromRgb(0xF4, 0x8F, 0xB1)), IrisBrush = Frozen(Color.FromRgb(0x81, 0xC7, 0x84)), WideBrush = Frozen(Color.FromRgb(0x26, 0xC6, 0xDA));
        static readonly Pen PupilPen = FrozenPen(PupilBrush, 1.5, false), ArrowPen = FrozenPen(ArrowBrush, 2, false), LidPen = FrozenPen(LidBrush, 1.2, true),
            TrackedLidPen = FrozenPen(LidBrush, 1.6, false), IrisPen = FrozenPen(IrisBrush, 1.3, false), WidePen = FrozenPen(WideBrush, 2, false), NeutralPen = FrozenPen(LidBrush, 0.8, true),
            ModelPupilPen = FrozenPen(ModelPupilBrush, 1.8, false), ModelShapePen = FrozenPen(ModelPupilBrush, 1.3, true);
        static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
        static Pen FrozenPen(Brush b, double w, bool dashed)
        {
            var p = new Pen(b, w) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            if (dashed) p.DashStyle = new DashStyle(new double[] { 3, 2 }, 0);
            p.Freeze();
            return p;
        }

        public EyeOverlayData Data => data;

        public void Set(EyeOverlayData d)
        {
            data = d;
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            var d = data;
            double w = ActualWidth, h = ActualHeight;
            if (d == null || d.Size <= 0 || w <= 0 || h <= 0) return;
            double sx = w / d.Size, sy = h / d.Size;
            Point P(double x, double y) => new Point(x * sx, y * sy);
            if (!d.NoEye && d.Heat != null && d.HeatMax > 0)
            {
                int g = EyeHeatmap.Grid; double cw = w / g, ch = h / g;
                for (int i = 0; i < d.Heat.Length; i++)
                {
                    double a = Math.Max(0, Math.Min(1, d.Heat[i] / d.HeatMax));
                    if (a < 0.05) continue;
                    dc.PushOpacity(0.6 * a);
                    dc.DrawRectangle(Heat, null, new Rect(i % g * cw, i / g * ch, cw, ch));
                    dc.Pop();
                }
            }
            double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            void Label(string text, Point at, Brush b)
            {
                var ft = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), 10, b, dpi);
                var x = Math.Max(1, Math.Min(w - ft.Width - 1, at.X)); var y = Math.Max(1, Math.Min(h - ft.Height - 1, at.Y));
                dc.DrawRectangle(LabelBg, null, new Rect(x - 1, y, ft.Width + 2, ft.Height));
                dc.DrawText(ft, new Point(x, y));
            }
            void Polyline(Pen pen, double[] xs, double[] ys)
            {
                for (int k = 1; k < xs.Length; k++) dc.DrawLine(pen, P(xs[k - 1], ys[k - 1]), P(xs[k], ys[k]));
            }
            // A smooth curve through the points (Catmull-Rom as Béziers).
            void Curve(Pen pen, double[] xs, double[] ys)
            {
                var g = new StreamGeometry();
                using (var c = g.Open())
                {
                    int n = xs.Length;
                    Point At(int k) { k = Math.Max(0, Math.Min(n - 1, k)); return P(xs[k], ys[k]); }
                    c.BeginFigure(At(0), false, false);
                    for (int k = 0; k + 1 < n; k++)
                    {
                        Point a = At(k - 1), b = At(k), e = At(k + 1), f = At(k + 2);
                        c.BezierTo(b + (e - a) / 6, e - (f - b) / 6, e, true, true);
                    }
                }
                g.Freeze();
                dc.DrawGeometry(null, pen, g);
            }
            if (d.NoEye) { Label(NoEyeLabel, new Point(2, 2), PupilBrush); return; }
            if (d.OutlineLids)
            {
                // the network's lid margins; on wide eyes the upper one itself is coloured as the wide reading
                var o = d.Outline;
                Curve(d.ShowsWide ? WidePen : TrackedLidPen, o.UpperX, o.UpperY);
                Curve(TrackedLidPen, o.LowerX, o.LowerY);
                int last = o.UpperX.Length - 1;
                Label(OutlineLidsLabel, new Point(P(o.UpperX[last], 0).X + 2, P(0, o.UpperY[last]).Y - 7), LidBrush);
                if (d.ShowsWide)
                {
                    int peak = 0;
                    for (int k = 1; k <= last; k++) if (o.UpperY[k] < o.UpperY[peak]) peak = k;
                    var at = P(o.UpperX[peak], o.UpperY[peak]);
                    Label(WideLabel(d.Wide), new Point(at.X - 20, at.Y - 16), WideBrush);
                }
            }
            else if (d.TrackedLids)
            {
                // the lids measured in the image: solid curves along the lid margins
                var l = d.Lids;
                Polyline(TrackedLidPen, l.UpperX, l.UpperY);
                Polyline(TrackedLidPen, l.LowerX, l.LowerY);
                int last = l.UpperX.Length - 1;
                Label(LidsLabel, new Point(P(l.UpperX[last], 0).X + 2, P(0, l.UpperY[last]).Y - 7), LidBrush);
            }
            else if (d.LidsFromModel)
            {
                // the image has no confident lids: the model's curves stand in, solid, so the lid edges are always there
                Polyline(TrackedLidPen, d.ModelLidX, d.ModelLidUpperY);
                Polyline(TrackedLidPen, d.ModelLidX, d.ModelLidLowerY);
                int last = d.ModelLidX.Length - 1;
                Label(ModelLidsLabel, new Point(P(d.ModelLidX[last], 0).X + 2, P(0, d.ModelLidUpperY[last]).Y - 7), LidBrush);
            }
            if (d.HasModel)
            {
                if (!d.OutlineLids && !d.TrackedLids && !d.LidsFromModel)
                {
                    // no confident lids in the image: the model's openness as dashed lines, an estimate
                    double r = 0.3 * d.Size;
                    dc.DrawLine(LidPen, P(d.LidCx - r, d.UpperLidY), P(d.LidCx + r, d.UpperLidY));
                    dc.DrawLine(LidPen, P(d.LidCx - r, d.LowerLidY), P(d.LidCx + r, d.LowerLidY));
                    Label(LidEstimateLabel, new Point(P(d.LidCx + r, d.UpperLidY).X + 2, P(0, d.UpperLidY).Y - 7), LidBrush);
                }
                if (d.ShowsWide && !d.OutlineLids)
                {
                    // wide eyes: the lid cannot be seen above its neutral place from the openness alone, so the model's wide output draws a line that rises above a dotted neutral one
                    double r = 0.3 * d.Size;
                    dc.DrawLine(NeutralPen, P(d.LidCx - r, d.NeutralLidY), P(d.LidCx + r, d.NeutralLidY));
                    dc.DrawLine(WidePen, P(d.LidCx - r, d.WideLineY), P(d.LidCx + r, d.WideLineY));
                    Label(WideLabel(d.Wide), new Point(P(d.LidCx + r, d.WideLineY).X + 2, P(0, d.WideLineY).Y - 7), WideBrush);
                }
                var a0 = P(d.ArrowX0, d.ArrowY0); var a1 = P(d.ArrowX1, d.ArrowY1);
                dc.DrawLine(ArrowPen, a0, a1);
                double dx = a1.X - a0.X, dy = a1.Y - a0.Y, len = Math.Sqrt(dx * dx + dy * dy);
                if (len > 4)
                {
                    double ux = dx / len, uy = dy / len, hs = Math.Min(7, len / 2);
                    dc.DrawLine(ArrowPen, a1, new Point(a1.X - hs * (ux - uy * 0.6), a1.Y - hs * (uy + ux * 0.6)));
                    dc.DrawLine(ArrowPen, a1, new Point(a1.X - hs * (ux + uy * 0.6), a1.Y - hs * (uy - ux * 0.6)));
                }
                else dc.DrawEllipse(ArrowBrush, null, a0, 2, 2);
            }
            if (d.OutlineIris)
            {
                var o = d.Outline;
                var c = P(o.IrisX, o.IrisY);
                var ellipse = new EllipseGeometry(new Point(o.IrisX, o.IrisY), o.IrisA, o.IrisB);
                // turned and scaled as geometry, so the pen keeps its width when the control is not square
                var place = new TransformGroup();
                place.Children.Add(new RotateTransform(o.IrisAngleDeg, o.IrisX, o.IrisY));
                place.Children.Add(new ScaleTransform(sx, sy));
                ellipse.Transform = place;
                ellipse.Freeze();
                dc.DrawGeometry(null, IrisPen, ellipse);
                if (d.ShownPupil == null) dc.DrawEllipse(IrisBrush, null, c, 2, 2);
                var box = ellipse.Bounds;
                Label(OutlineIrisLabel, new Point(box.Left, box.Bottom + 1), IrisBrush);
            }
            else if (d.ShownIris is EyeIrisFix ir)
            {
                var c = P(ir.X, ir.Y);
                dc.DrawEllipse(null, IrisPen, c, ir.R * sx, ir.R * sy);
                if (d.ShownPupil == null) dc.DrawEllipse(IrisBrush, null, c, 2, 2); // the eye's centre when the pupil isn't found
                Label("iris (image)", new Point(c.X - ir.R * sx, c.Y + ir.R * sy + 1), IrisBrush);
            }
            else if (d.IrisFromModel)
            {
                // the image has no confident iris: the model's circle stands in, solid
                var c = P(d.ModelIrisX, d.ModelIrisY);
                dc.DrawEllipse(null, IrisPen, c, d.ModelIrisR * sx, d.ModelIrisR * sy);
                if (d.ShownPupil == null) dc.DrawEllipse(IrisBrush, null, c, 2, 2);
                Label(ModelIrisLabel, new Point(c.X - d.ModelIrisR * sx, c.Y + d.ModelIrisR * sy + 1), IrisBrush);
            }
            if (d.ShownPupil is EyePupilFix p)
            {
                var c = P(p.X + 0.5, p.Y + 0.5);
                dc.DrawEllipse(null, PupilPen, c, p.Diameter / 2 * sx, p.Diameter / 2 * sy);
                dc.DrawEllipse(PupilBrush, null, c, 2, 2);
                Label("pupil (image)", new Point(c.X + p.Diameter / 2 * sx + 2, c.Y + 2), PupilBrush);
            }
            else Label(EyeOverlayData.FinderNote(false, d.OutlineIris || d.ShownIris != null), new Point(2, 2), PupilBrush);
            if (!d.OutlineLids && (d.HasModelIris || d.ModelLidX != null))
            {
                // the model's own iris and lids (contract v3.2): dashed, dimmed when the model thinks the iris is hidden
                bool seen = !d.HasModelIris || d.ModelIrisVisible >= 0.5;
                if (!seen) dc.PushOpacity(0.5);
                if (d.HasModelIris && !d.IrisFromModel) dc.DrawEllipse(null, ModelShapePen, P(d.ModelIrisX, d.ModelIrisY), d.ModelIrisR * sx, d.ModelIrisR * sy);
                if (d.ModelLidX != null && !d.LidsFromModel)
                {
                    Polyline(ModelShapePen, d.ModelLidX, d.ModelLidUpperY);
                    Polyline(ModelShapePen, d.ModelLidX, d.ModelLidLowerY);
                    Label(ModelLidsLabel, new Point(P(d.ModelLidX[0], 0).X - 2, P(0, d.ModelLidLowerY[0]).Y + 2), ModelPupilBrush);
                }
                if (!seen) dc.Pop();
            }
            if (d.HasModelPupil)
            {
                // the model's own pupil (contract v3.1): a cross, dimmed when the model thinks the pupil is hidden
                var c = P(d.ModelPupilX, d.ModelPupilY);
                bool seen = d.ModelPupilVisible >= 0.5;
                if (!seen) dc.PushOpacity(0.5);
                dc.DrawLine(ModelPupilPen, new Point(c.X - 6, c.Y), new Point(c.X + 6, c.Y));
                dc.DrawLine(ModelPupilPen, new Point(c.X, c.Y - 6), new Point(c.X, c.Y + 6));
                Label(seen ? ModelPupilLabel : ModelPupilLabel + ", unsure", new Point(c.X + 8, c.Y - 16), ModelPupilBrush);
                if (!seen) dc.Pop();
            }
        }

        /// <summary>The overlay's only label while the engine sees no eye in front of the camera.</summary>
        public const string NoEyeLabel = "no eye seen";
        /// <summary>The overlay's label when the image shows no confident pupil.</summary>
        public const string PupilNotFound = "pupil not found";
        /// <summary>The overlay's label when the image shows no confident pupil but a confident iris (its centre is drawn).</summary>
        public const string PupilNotFoundIrisFound = "pupil not found, iris found";
        /// <summary>The labels at the lids measured in the image, at the openness lines that stand in for them, and at the model's own lids.</summary>
        public const string LidsLabel = "lids (image)", LidEstimateLabel = "openness (estimate)", ModelLidsLabel = "lids (model)", ModelIrisLabel = "iris (model)";
        /// <summary>The labels at the network's outline of the lids and of the whole iris.</summary>
        public const string OutlineLidsLabel = "lids", OutlineIrisLabel = "iris";
        /// <summary>The label at the wide line: the model's wide reading.</summary>
        public static string WideLabel(double wide) => "wide " + wide.ToString("0.00", CultureInfo.InvariantCulture);
        /// <summary>The label at the model's own pupil (a model with the pupil output).</summary>
        public const string ModelPupilLabel = "pupil (model)";
    }

    /// <summary>Labelled 0..1 bars, one row each (Dream Air Eye Tracking's Bar); a dimmed row is a value that is not sent.</summary>
    public sealed class EyeLiveBars : FrameworkElement
    {
        public struct Row { public string Label; public double Value; public Brush Fill; public bool Dim; }
        const double DimOpacity = .4;
        const double RowHeight = 20, LabelWidth = 74, ValueWidth = 38, BarHeight = 8;
        Row[] rows = new Row[0];
        static readonly Brush Track = Frozen(Color.FromRgb(0x34, 0x34, 0x34)), Text = Frozen(Color.FromRgb(0x9E, 0x9E, 0x9E)), Strong = Frozen(Color.FromRgb(0xE1, 0xE1, 0xE1));
        static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

        public IReadOnlyList<Row> Rows => rows;

        public void Set(Row[] value)
        {
            bool relayout = value.Length != rows.Length;
            rows = value;
            if (relayout) InvalidateMeasure();
            InvalidateVisual();
        }

        protected override Size MeasureOverride(Size available) =>
            new Size(double.IsInfinity(available.Width) ? 150 : available.Width, rows.Length * RowHeight);

        protected override void OnRender(DrawingContext dc)
        {
            double w = ActualWidth, track = Math.Max(10, w - LabelWidth - ValueWidth);
            double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            var face = new Typeface(TextElement.GetFontFamily(this), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
            for (int i = 0; i < rows.Length; i++)
            {
                var r = rows[i];
                double y = i * RowHeight, mid = y + RowHeight / 2;
                if (r.Dim) dc.PushOpacity(DimOpacity);
                var label = new FormattedText(r.Label, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, face, 12, Text, dpi) { MaxTextWidth = LabelWidth - 6, MaxLineCount = 1, Trimming = TextTrimming.CharacterEllipsis };
                dc.DrawText(label, new Point(0, mid - label.Height / 2));
                dc.DrawRoundedRectangle(Track, null, new Rect(LabelWidth, mid - BarHeight / 2, track, BarHeight), 4, 4);
                bool has = !double.IsNaN(r.Value);
                if (has)
                {
                    double f = Math.Max(0, Math.Min(1, r.Value));
                    if (f > 0) dc.DrawRoundedRectangle(r.Fill, null, new Rect(LabelWidth, mid - BarHeight / 2, Math.Max(BarHeight, track * f), BarHeight), 4, 4);
                }
                var value = new FormattedText(has ? r.Value.ToString("0.00", CultureInfo.CurrentCulture) : "–", CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, face, 12, Strong, dpi);
                dc.DrawText(value, new Point(w - value.Width, mid - value.Height / 2));
                if (r.Dim) dc.Pop();
            }
        }
    }

    /// <summary>The gaze field: ±40° yaw, ±35° pitch, rings every 20°/≈17°. Per eye the model's gaze (ring) and the gaze as sent (dot; a
    /// dashed ring while the eye borrows the other's); both eyes combined (white), a dashed danger ring while the gaze is marked invalid.</summary>
    public sealed class EyeLiveField : FrameworkElement
    {
        EyeLiveValues values;
        static readonly Pen Rule = FrozenPen(Color.FromRgb(0x2A, 0x2A, 0x2A), 1, false);
        static readonly Pen Lost = FrozenPen(Color.FromRgb(0xCF, 0x66, 0x79), 1.5, true);
        static readonly Pen HeldPen = FrozenPen(Color.FromRgb(0xE1, 0xE1, 0xE1), 1.5, true);
        static readonly Brush LeftBrush = Frozen(Color.FromRgb(0xBB, 0x86, 0xFC)), RightBrush = Frozen(Color.FromRgb(0x03, 0xDA, 0xC6)), White = Frozen(Color.FromRgb(0xE1, 0xE1, 0xE1));
        static readonly Pen LeftPen = new Pen(LeftBrush, 1.5), RightPen = new Pen(RightBrush, 1.5);
        static readonly Pen LeftBorrowPen = FrozenPen(Color.FromRgb(0xBB, 0x86, 0xFC), 1.5, true), RightBorrowPen = FrozenPen(Color.FromRgb(0x03, 0xDA, 0xC6), 1.5, true);
        static EyeLiveField() { LeftPen.Freeze(); RightPen.Freeze(); }
        static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
        static Pen FrozenPen(Color c, double w, bool dashed)
        {
            var p = new Pen(new SolidColorBrush(c), w);
            if (dashed) p.DashStyle = new DashStyle(new double[] { 2, 1.4 }, 0);
            p.Freeze();
            return p;
        }

        public bool Held;

        public void Set(EyeLiveValues v, bool held)
        {
            values = v; Held = held;
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            double w = ActualWidth, h = ActualHeight;
            if (w <= 0 || h <= 0) return;
            const double pad = 10;
            double cx = w / 2, cy = h / 2, rx = cx - pad, ry = cy - pad;
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h));
            dc.DrawLine(Rule, new Point(pad, cy), new Point(w - pad, cy));
            dc.DrawLine(Rule, new Point(cx, pad), new Point(cx, h - pad));
            foreach (double k in new[] { .5, 1.0 }) dc.DrawEllipse(null, Rule, new Point(cx, cy), rx * k, ry * k);
            var v = values;
            if (v == null) return;
            Point At(Point g) => new Point(cx + g.X * rx, cy - g.Y * ry);
            void Eye(EyeLiveEye e, Brush b, Pen p, Pen borrowPen)
            {
                if (e == null) return;
                if (e.Raw.HasValue) dc.DrawEllipse(null, p, At(e.Raw.Value), 5, 5);
                if (e.Sent.HasValue)
                {
                    if (e.Borrowing) dc.DrawEllipse(null, borrowPen, At(e.Sent.Value), 4, 4);
                    else dc.DrawEllipse(b, null, At(e.Sent.Value), 3.5, 3.5);
                }
            }
            Eye(v.Left, LeftBrush, LeftPen, LeftBorrowPen);
            Eye(v.Right, RightBrush, RightPen, RightBorrowPen);
            if (v.Combined.HasValue)
            {
                var c = At(v.Combined.Value);
                if (!v.GazeValid) dc.DrawEllipse(null, Lost, c, 7, 7);
                else if (Held) dc.DrawEllipse(null, HeldPen, c, 7, 7);
                else dc.DrawEllipse(White, null, c, 6, 6);
            }
        }
    }

    /// <summary>
    /// The live view (Eye page, Eye tracking engine section, or its own window): takes the running engine's newest snapshot about
    /// 30 times a second while it is on screen, and holds no lease on the engine otherwise (hidden, page away, window minimised).
    /// With "Overlays" on (CNN engine, model input shown) it draws on each eye image where the image finds the pupil, the model's own
    /// pupil when it has one, the model's gaze arrow and openness; with "Heatmap" on as well, an occlusion heatmap computed by an
    /// <see cref="EyeOverlayWorker"/> that exists only meanwhile (with the heatmap off no probe session or extra inference runs).
    /// The optional 3D headset shows the same snapshot as the rest of the view.
    /// </summary>
    public partial class EyeLiveView : UserControl
    {
        /// <summary>The overlays' explanation (the toggle's and the images' tooltip).</summary>
        public const string OverlayHelp = "Draws what the image and the model find on each eye image.\n\n"
            + "Blue circle: the pupil; green ring: the whole iris; solid curves: the lids where they meet the eye\n"
            + "These are image measurements, drawn only when found confidently\n"
            + "No outline found: the image searches, else the model (\"iris (model)\", \"lids (model)\")\n"
            + "Cross: the model's own pupil (\"pupil (model)\"); pink dashed: its iris and lids\n"
            + "Arrow: the model's gaze, from the pupil when the circle is shown\n"
            + "Dashed lines from openness stand in when no lids are found (an estimate)\n"
            + "Teal: the model's wide reading (the upper lid itself when outlined); heatmap has its own switch";
        /// <summary>The heatmap switch's tooltip.</summary>
        public const string HeatmapHelp = "Shows which parts of the image move the model's answer.\n\nBrightest = most used\nCosts about half a CPU core while shown";
        /// <summary>Heatmaps per second while the heatmap is on. Measured on the user's model: 100 images take about 265 ms on one
        /// below-normal thread, so 2 a second is about half of one core, only while the heatmap is shown.</summary>
        public const double HeatmapHz = 2;
        /// <summary>Under the eyes while Send eyebrows is off: the Brow up and Brow down bars are dimmed, the model's reading only.</summary>
        public const string BrowsOffNote = "Eyebrows are not sent: Send eyebrows (Outputs) is off.";
        const double FlashS = .5, StaleS = 1.0;
        readonly Func<EyeLiveTap> tapSource;
        readonly Func<string> stateText, stateDetail;
        readonly Func<bool> browsSent;
        readonly Action<bool> saveOverlays, saveHeatmap, save3D;
        EyeHeadset3D headset3D;
        readonly DispatcherTimer timer;
        EyeLiveTap watched;
        IDisposable lease;
        EyeLiveSnapshot previous;
        long shownSeq;
        double heldAt = double.NegativeInfinity, rejectedAt = double.NegativeInfinity, invalidAt = double.NegativeInfinity, lidDipAt = double.NegativeInfinity;
        readonly WriteableBitmap[] bitmaps = new WriteableBitmap[2];
        readonly bool[] blank = new bool[2];
        readonly Brush chipOff, chipOn, textOff, textOn;
        readonly Brush openFill, squintFill, wideFill, confFill;
        EyeOverlayWorker worker;
        EyeLiveTap workerTap;
        byte[] unmirrored;
        // the overlay pass on the thread pool: one at a time; overlayGen changes when the overlays are cleared, so a late result is dropped
        bool overlayBusy;
        int overlayGen;
        EyeOverlayData lastL, lastR;

        public EyeLiveView(EyeHost host) : this(() => host.LiveTap, () => host.StateText, () => host.StateDetail, host.LiveOverlays, v => host.LiveOverlays = v,
                                                host.LiveHeatmap, v => host.LiveHeatmap = v, () => host.SendBrows, host.Live3D, v => host.Live3D = v) { }

        /// <param name="tap">The running engine's feed, or null while none runs (asked each refresh).</param>
        /// <param name="state">The engine's state in words (EyeHost.StateText); <paramref name="detail"/> why (EyeHost.StateDetail).</param>
        /// <param name="overlays">The overlays shown at first; <paramref name="saveOverlays"/> is told when the user switches them.</param>
        /// <param name="heatmap">The heatmap on at first (under the overlays); <paramref name="saveHeatmap"/> is told when the user switches it.</param>
        /// <param name="browsSent">Whether the engine sends eyebrows now (EyeHost.SendBrows), asked each refresh; null: not sent.</param>
        /// <param name="view3D">The 3D headset shown at first; <paramref name="save3D"/> is told when the user switches it.</param>
        public EyeLiveView(Func<EyeLiveTap> tap, Func<string> state, Func<string> detail, bool overlays = false, Action<bool> saveOverlays = null,
                           bool heatmap = false, Action<bool> saveHeatmap = null, Func<bool> browsSent = null, bool view3D = false, Action<bool> save3D = null)
        {
            tapSource = tap; stateText = state; stateDetail = detail; this.saveOverlays = saveOverlays; this.saveHeatmap = saveHeatmap; this.save3D = save3D;
            this.browsSent = browsSent ?? (() => false);
            InitializeComponent();
            chipOff = (Brush)FindResource("B.SurfaceAlt"); chipOn = (Brush)FindResource("B.AccentSoft");
            textOff = (Brush)FindResource("B.TextSecondary"); textOn = (Brush)FindResource("B.Accent");
            openFill = (Brush)FindResource("B.Secondary"); squintFill = (Brush)FindResource("B.Accent");
            wideFill = (Brush)FindResource("B.Text"); confFill = (Brush)FindResource("B.TextTertiary");
            OverlaysToggle.IsChecked = overlays;
            HeatmapToggle.IsChecked = heatmap;
            View3DToggle.IsChecked = view3D;
            View3DToggle.Checked += (s, e) => On3D();
            View3DToggle.Unchecked += (s, e) => On3D();
            Tiles.SizeChanged += (s, e) => Size3D();
            LeftImage.SizeChanged += (s, e) => Size3D();
            Apply3D();
            ShowInput.Checked += (s, e) => Redraw();
            ShowCamera.Checked += (s, e) => Redraw();
            HeatGaze.Checked += (s, e) => Redraw();
            HeatOpen.Checked += (s, e) => Redraw();
            OverlaysToggle.Checked += (s, e) => OnOverlays();
            OverlaysToggle.Unchecked += (s, e) => OnOverlays();
            HeatmapToggle.Checked += (s, e) => OnHeatmap();
            HeatmapToggle.Unchecked += (s, e) => OnHeatmap();
            OverlayChrome();
            Blank(LeftImage, 0, 112); Blank(RightImage, 1, 112);
            timer = new DispatcherTimer(TimeSpan.FromSeconds(1 / EyeLiveTap.Hz), DispatcherPriority.Render, (s, e) => Refresh(), Dispatcher);
            timer.Stop();
            // Not Unloaded as well: moved between the page and its own window, WPF raises that after the view is visible in the new place.
            IsVisibleChanged += (s, e) => { if (IsVisible) Start(); else Stop(); };
            Idle(tapSource() != null, false);
        }

        /// <summary>Shown: refreshes at the tap's rate.</summary>
        void Start() { if (!timer.IsEnabled) timer.Start(); Refresh(); }

        /// <summary>Hidden (or a test done with it): no refreshes, no lease and no heatmap worker, so the engine builds nothing for it.</summary>
        public void Stop()
        {
            timer.Stop();
            lease?.Dispose(); lease = null; watched = null;
            StopWorker();
        }

        /// <summary>Whether the view holds a lease on an engine's tap (snapshots are being built for it).</summary>
        public bool Watching => lease != null;
        /// <summary>The heatmap worker while the overlays and the heatmap are on and shown; null otherwise.</summary>
        public EyeOverlayWorker Worker => worker;

        /// <summary>
        /// The gaze column ends level with the eye columns. 3D view off: the field is as tall as the eye image. On, beside both eyes:
        /// the field and the box's minimum follow the image's height, small enough that the eye columns always set the row and the
        /// box takes what is left of it. Both depend only on the width, so this settles in one more layout pass.
        /// </summary>
        void Size3D()
        {
            double image = LeftImage.ActualHeight;
            bool beside = Tiles.ActualWidth >= Tiles.MaxColumns * Tiles.MinColumnWidth + (Tiles.MaxColumns - 1) * Tiles.Gap;
            Field.Height = View3DToggle.IsChecked != true ? Math.Max(beside ? 0 : 170, image) : beside ? Math.Max(80, Math.Min(150, image * .6)) : 150;
            View3DBox.MinHeight = beside ? 90 : 200;
        }

        void On3D()
        {
            save3D?.Invoke(View3DToggle.IsChecked == true);
            Apply3D();
        }

        void Apply3D()
        {
            bool on = View3DToggle.IsChecked == true;
            if (on && headset3D == null) View3DBox.Child = headset3D = new EyeHeadset3D();
            View3DTitle.Visibility = View3DBox.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            Size3D();
            if (on && previous != null) headset3D.Set(EyeHeadsetState.From(previous));
        }

        bool OverlaysOn => OverlaysToggle.IsChecked == true;
        bool HeatmapOn => OverlaysOn && HeatmapToggle.IsChecked == true;

        void OnOverlays()
        {
            saveOverlays?.Invoke(OverlaysOn);
            OverlayChrome();
            UpdateWorker();
            Redraw();
        }

        void OnHeatmap()
        {
            saveHeatmap?.Invoke(HeatmapToggle.IsChecked == true);
            OverlayChrome();
            UpdateWorker();
            Redraw();
        }

        void OverlayChrome()
        {
            bool on = OverlaysOn;
            HeatmapToggle.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            HeatmapKindBar.Visibility = on && HeatmapOn ? Visibility.Visible : Visibility.Collapsed;
            ToolTipService.SetIsEnabled(LeftImageGrid, on); ToolTipService.SetIsEnabled(RightImageGrid, on);
            if (!on) { overlayGen++; LeftOverlay.Set(null); RightOverlay.Set(null); lastL = lastR = null; OverlayText.Visibility = Visibility.Collapsed; }
        }

        /// <summary>The heatmap worker (its own model session and inference) runs only while the overlays and the heatmap are on over
        /// the model input of a CNN engine this view watches.</summary>
        void UpdateWorker()
        {
            bool want = HeatmapOn && ShowInput.IsChecked == true && lease != null && watched?.Probe != null;
            if (want && worker != null && ReferenceEquals(workerTap, watched)) return;
            StopWorker();
            if (!want) return;
            var t = workerTap = watched;
            worker = new EyeOverlayWorker(() => t.Latest, t.Probe, HeatmapHz);
        }

        void StopWorker()
        {
            worker?.Dispose(); worker = null; workerTap = null;
        }

        /// <summary>One refresh: follows the running engine, takes its newest snapshot and shows it, or says why there is none.
        /// In a minimised window it only lets go of the engine.</summary>
        public void Refresh()
        {
            var w = Window.GetWindow(this);
            if (w != null && w.WindowState == WindowState.Minimized) { lease?.Dispose(); lease = null; watched = null; StopWorker(); return; }
            var tap = tapSource();
            if (!ReferenceEquals(tap, watched))
            {
                lease?.Dispose();
                watched = tap; lease = tap?.Watch();
                previous = null; shownSeq = 0;
            }
            var s = tap?.Latest;
            UpdateWorker();
            double now = EyeEngine.Now;
            if (s == null || now - s.T > StaleS)
            {
                Idle(tap != null, s != null || previous != null);
                return;
            }
            if (s.Seq != shownSeq)
            {
                Show(s, EyeLiveValues.From(s, previous), now);
                previous = s; shownSeq = s.Seq;
            }
            Flashes(now);
        }

        void Idle(bool running, bool hadFrames)
        {
            string state = stateText() ?? "", detail = stateDetail() ?? "";
            string why;
            if (!running) why = "The engine is not running." + (detail.Length > 0 ? " " + detail : state.Length > 0 && state != "Stopped" ? " " + state + "." : "");
            else why = (hadFrames ? "No new frames. " : "Waiting for the first frame. ") + (detail.Length > 0 ? detail : state + ".");
            LiveState.Text = why;
            LiveState.Visibility = Visibility.Visible;
            bool keep = running && hadFrames;
            Tiles.Visibility = keep ? Visibility.Visible : Visibility.Collapsed;
            Tiles.Opacity = .4;
            GateChips.Visibility = keep ? Visibility.Visible : Visibility.Collapsed;
            BrowNote.Visibility = Visibility.Collapsed;
            RateText.Visibility = Visibility.Collapsed;
        }

        void Show(EyeLiveSnapshot s, EyeLiveValues v, double now)
        {
            LiveState.Text = stateText() ?? "";
            LiveState.Visibility = LiveState.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            Tiles.Visibility = Visibility.Visible; Tiles.Opacity = 1;
            GateChips.Visibility = Visibility.Visible;
            RateText.Visibility = Visibility.Visible;
            Draw(s);
            string Borrow(EyeLiveEye e, string other) => e.Borrowing ? ", gaze from the " + other + " eye" : "";
            string Seen(EyeLiveEye e) => e.Present || s.NoModel && e.HasFrame ? "" : e.HasFrame ? ", not seen" : ", no frame";
            LeftTitle.Text = "Left eye" + Seen(v.Left) + Borrow(v.Left, "right");
            RightTitle.Text = "Right eye" + Seen(v.Right) + Borrow(v.Right, "left");
            bool brows = browsSent();
            LeftBars.Set(Rows(v.Left, brows));
            RightBars.Set(Rows(v.Right, brows));
            BrowNote.Visibility = !brows ? Visibility.Visible : Visibility.Collapsed;
            LeftText.Text = v.Left.Slip.Length > 0 ? v.Left.Text + "\n" + v.Left.Slip : v.Left.Text;
            RightText.Text = v.Right.Slip.Length > 0 ? v.Right.Text + "\n" + v.Right.Slip : v.Right.Text;
            if (v.NewHeld > 0) heldAt = now;
            if (v.NewRejected > 0) rejectedAt = now;
            if (v.NewInvalid > 0) invalidAt = now;
            if (v.NewLidDips > 0) lidDipAt = now;
            var c = CultureInfo.CurrentCulture;
            HeldText.Text = "Held " + v.Held.ToString(c); RejectedText.Text = "Rejected " + v.Rejected.ToString(c);
            InvalidText.Text = "Gaze invalid " + v.Invalid.ToString(c); LidDipText.Text = "Lid dips " + v.LidDips.ToString(c);
            Field.Set(v, v.NewHeld > 0);
            if (View3DToggle.IsChecked == true) headset3D.Set(EyeHeadsetState.From(s));
            RateText.Text = v.RateText;
        }

        /// <summary>Openness, squint, wide, confidence, then the model's eyebrows, dimmed while they are not sent.</summary>
        EyeLiveBars.Row[] Rows(EyeLiveEye e, bool browsSent) => new[]
        {
            new EyeLiveBars.Row { Label = "Open", Value = e.Open, Fill = openFill }, new EyeLiveBars.Row { Label = "Squint", Value = e.Squint, Fill = squintFill },
            new EyeLiveBars.Row { Label = "Wide", Value = e.Wide, Fill = wideFill }, new EyeLiveBars.Row { Label = "Confidence", Value = e.Confidence, Fill = confFill },
            new EyeLiveBars.Row { Label = "Brow up", Value = e.BrowUp, Fill = openFill, Dim = !browsSent },
            new EyeLiveBars.Row { Label = "Brow down", Value = e.BrowDown, Fill = squintFill, Dim = !browsSent },
        };

        void Flashes(double now)
        {
            void Chip(Border b, TextBlock t, double at)
            {
                bool on = now - at < FlashS;
                b.Background = on ? chipOn : chipOff;
                t.Foreground = on ? textOn : textOff;
            }
            Chip(HeldChip, HeldText, heldAt); Chip(RejectedChip, RejectedText, rejectedAt);
            Chip(InvalidChip, InvalidText, invalidAt); Chip(LidDipChip, LidDipText, lidDipAt);
        }

        void Redraw() { UpdateWorker(); if (previous != null) Draw(previous); }

        void Draw(EyeLiveSnapshot s)
        {
            bool camera = ShowCamera.IsChecked == true;
            // the CNN is given the right eye mirrored; it is shown unmirrored
            byte[] inputR = s.InputR;
            if (inputR != null && s.InputSize > 0)
            {
                if (unmirrored == null || unmirrored.Length != inputR.Length) unmirrored = new byte[inputR.Length];
                Buffer.BlockCopy(inputR, 0, unmirrored, 0, inputR.Length);
                EyePreprocess.MirrorRows(unmirrored, s.InputSize, s.InputSize);
                inputR = unmirrored;
            }
            Eye(LeftImage, LeftNoImage, 0, camera, s.CameraL, s.InputL, s.InputSize);
            Eye(RightImage, RightNoImage, 1, camera, s.CameraR, inputR, s.InputSize);
            bool overlays = OverlaysOn && !camera && s.InputSize > 0;
            if (!overlays) { overlayGen++; LeftOverlay.Set(null); RightOverlay.Set(null); lastL = lastR = null; OverlayText.Visibility = Visibility.Collapsed; return; }
            var hm = HeatmapOn ? worker?.Latest : null;
            bool gazeHeat = HeatGaze.IsChecked == true;
            OverlayText.Text = OverlayCaption(HeatmapOn, hm, gazeHeat, watched?.Probe != null, s.RawL.HasPupil || s.RawR.HasPupil,
                                              s.RawL.HasIris || s.RawR.HasIris || s.RawL.HasLids || s.RawR.HasLids);
            OverlayText.Visibility = Visibility.Visible;
            // The image finders (pupil, iris, lids) cost a few milliseconds per eye: they run on the thread pool, one pass at a time
            // (a frame that comes while one runs is skipped). A finished pass is shown at the next refresh or when the dispatcher gets
            // to it, whichever comes first, with the heatmap as it is then; the heatmap alone is kept current on every refresh.
            TakeOverlays();
            if (overlayBusy) { RefreshHeat(); return; }
            overlayBusy = true;
            var pass = new OverlayPass { Gen = overlayGen };
            int size = s.InputSize;
            var prevL = lastL; var prevR = lastR;
            byte[] inL = s.InputL, inR = s.InputR == null ? null : (byte[])s.InputR.Clone();
            EyeRaw rawL = s.RawL, rawR = s.RawR;
            // the engine's own decision, as the status line says it; without a model there is none, and the image searches still run
            bool noL = !s.NoModel && !rawL.Present, noR = !s.NoModel && !rawR.Present;
            System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    if (inR != null) EyePreprocess.MirrorRows(inR, size, size);
                    pass.L = inL == null ? null : noL ? EyeOverlayData.Absent(size) : EyeOverlayData.For(inL, size, rawL, null, prevL, EyeOutline.Find(inL, size, false));
                    pass.R = inR == null ? null : noR ? EyeOverlayData.Absent(size) : EyeOverlayData.For(inR, size, rawR, null, prevR, EyeOutline.Find(inR, size, true));
                }
                finally
                {
                    Volatile.Write(ref donePass, pass);
                    Dispatcher.BeginInvoke(new Action(TakeOverlays));
                }
            });
        }

        sealed class OverlayPass { public int Gen; public EyeOverlayData L, R; }
        OverlayPass donePass;

        /// <summary>The heatmap cells to draw for an eye now (null with the heatmap off or not computed yet).</summary>
        float[] CurrentHeat(int e)
        {
            var hm = HeatmapOn ? worker?.Latest : null;
            return hm == null ? null : HeatGaze.IsChecked == true ? hm.Gaze[e] : hm.Open[e];
        }

        /// <summary>Shows a finished finder pass (UI thread), unless the overlays were cleared since it started.</summary>
        void TakeOverlays()
        {
            var pass = Interlocked.Exchange(ref donePass, null);
            if (pass == null) return;
            overlayBusy = false;
            if (pass.Gen != overlayGen) return; // switched off (or to the camera) meanwhile
            lastL = pass.L ?? lastL; lastR = pass.R ?? lastR;
            LeftOverlay.Set(pass.L?.WithHeat(CurrentHeat(0))); RightOverlay.Set(pass.R?.WithHeat(CurrentHeat(1)));
        }

        /// <summary>The shown finder results with the current heatmap, while a new pass runs.</summary>
        void RefreshHeat()
        {
            var l = LeftOverlay.Data; var r = RightOverlay.Data;
            float[] hl = CurrentHeat(0), hr = CurrentHeat(1);
            if (l != null && !ReferenceEquals(l.Heat, hl)) LeftOverlay.Set(l.WithHeat(hl));
            if (r != null && !ReferenceEquals(r.Heat, hr)) RightOverlay.Set(r.WithHeat(hr));
        }

        /// <summary>What the overlays show; with the heatmap on, also its scale and its cost.</summary>
        public static string OverlayCaption(bool heatmap, EyeHeatmap hm, bool gaze, bool probeable, bool modelPupil, bool modelShapes = false)
        {
            var c = CultureInfo.CurrentCulture;
            string intro = "Blue circle: the pupil measured in the image; green ring: the whole iris; solid curves: the lids where they meet the eye. "
                           + "When the eye's outline isn't found, the image's own lid and iris searches draw them"
                           + (modelShapes ? ", else the model (marked \"model\"). " : ". ")
                           + (modelPupil ? "Cross: the model's own pupil. " : "") + (modelShapes ? "Pink dashed: the model's own iris and lids, while the image searches' are drawn. " : "")
                           + "Arrow: the model's gaze." + (modelShapes ? "" : " Dashed lines: an estimate from the model's openness, when the lids aren't found.")
                           + " Wide eyes: the upper lid turns teal with the model's wide reading (without the outline, a teal line above a dotted one).";
            if (!heatmap) return intro;
            intro += " ";
            if (!probeable) return intro + "Heatmap: not available for this engine.";
            if (hm == null) return intro + "Heatmap: computing…";
            double Max(float[] a) { double m = 0; if (a != null) foreach (var v in a) m = Math.Max(m, v); return m; }
            var arr = gaze ? hm.Gaze : hm.Open;
            string unit(double v) => gaze ? v.ToString("0.0", c) + "°" : v.ToString("0.00", c);
            string eyes = (arr[0] != null ? "left " + unit(Max(arr[0])) : "") + (arr[0] != null && arr[1] != null ? ", " : "") + (arr[1] != null ? "right " + unit(Max(arr[1])) : "");
            return intro + "Heatmap: greying out a cell (1/" + EyeHeatmap.Grid + " of the image each way) moves the model's " + (gaze ? "gaze" : "openness") + " by up to " + eyes
                   + " (brightest cell). Updated up to " + HeatmapHz.ToString("0", c) + " times a second on its own model session, " + hm.Batch.ToString(c) + " images in "
                   + hm.Ms.ToString("0", c) + " ms each time.";
        }

        void Eye(Image image, TextBlock none, int i, bool camera, GrayFrame frame, byte[] input, int size)
        {
            byte[] px; int w, h;
            if (camera && frame != null) { px = frame.Pixels; w = frame.Width; h = frame.Height; }
            else if (!camera && input != null && size > 0) { px = input; w = h = size; }
            else
            {
                none.Visibility = Visibility.Visible;
                Blank(image, i, size > 0 ? size : 112);
                return;
            }
            none.Visibility = Visibility.Collapsed;
            Target(image, i, w, h).WritePixels(new Int32Rect(0, 0, w, h), px, w, 0);
            blank[i] = false;
        }

        /// <summary>The eye's bitmap, made again only when the image size changes.</summary>
        WriteableBitmap Target(Image image, int i, int w, int h)
        {
            var b = bitmaps[i];
            if (b == null || b.PixelWidth != w || b.PixelHeight != h)
            {
                b = bitmaps[i] = new WriteableBitmap(w, h, 96, 96, PixelFormats.Gray8, null);
                image.Source = b;
            }
            return b;
        }

        /// <summary>Black, written only when the bitmap held an image (a new bitmap starts black).</summary>
        void Blank(Image image, int i, int size)
        {
            var old = bitmaps[i];
            var b = Target(image, i, size, size);
            if (b == old && !blank[i]) b.WritePixels(new Int32Rect(0, 0, size, size), new byte[size * size], size, 0);
            blank[i] = true;
        }
    }
}
