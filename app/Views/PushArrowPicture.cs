using System;
using System.Windows;
using System.Windows.Media;

namespace DreamAirEye.Views
{
    /// <summary>
    /// The arrow of the eye recording's headset pushes (<see cref="Eye.EyeStep.Arrow"/>): the way to slide the headset, as the
    /// wearer sees it (left points left, up points up), with a word underneath. Dim while getting ready, bright while sliding that
    /// way, turned round while letting it come back. Drawn into the headset's prompt text (HeadsetOverlays.DrawEyeText).
    /// </summary>
    public static class PushArrowPicture
    {
        /// <summary>The word under the arrow for a phase (<see cref="Eye.EyeProtocol.ArrowPhase"/>).</summary>
        public static string Words(int phase) => phase == 2 ? "SLIDE" : phase == 3 ? "BACK" : "NEXT";

        /// <summary>The arrow's direction in the picture for a push direction (1 left, 2 right, 3 up, 4 down) and phase: (dx, dy), y down; turned round in phase 3.</summary>
        public static (int Dx, int Dy) Direction(int arrow, int phase)
        {
            int dx = arrow == 1 ? -1 : arrow == 2 ? 1 : 0, dy = arrow == 3 ? -1 : arrow == 4 ? 1 : 0;
            return phase == 3 ? (-dx, -dy) : (dx, dy);
        }

        /// <param name="text">Makes the label (its words, size in pixels and colour).</param>
        public static void Draw(DrawingContext dc, Rect box, int arrow, int phase, Brush active, Brush dim, Func<string, double, Brush, FormattedText> text)
        {
            var label = text(Words(phase), 34, phase == 1 ? dim : active);
            var (dx, dy) = Direction(arrow, phase);
            double area = box.Height - label.Height - 10, cx = box.Left + box.Width / 2, cy = box.Top + area / 2;
            double half = Math.Min(box.Width, area) / 2;           // from the middle to the tip
            double shaft = half * 0.28, head = half * 0.62;       // half the shaft's thickness, half the head's width
            // drawn pointing right then turned to the direction: the tip at +half, the tail at -half
            var g = new StreamGeometry();
            using (var c = g.Open())
            {
                c.BeginFigure(new Point(-half, -shaft), true, true);
                c.LineTo(new Point(half - head * 1.1, -shaft), true, false);
                c.LineTo(new Point(half - head * 1.1, -head), true, false);
                c.LineTo(new Point(half, 0), true, false);
                c.LineTo(new Point(half - head * 1.1, head), true, false);
                c.LineTo(new Point(half - head * 1.1, shaft), true, false);
                c.LineTo(new Point(-half, shaft), true, false);
            }
            g.Freeze();
            double angle = Math.Atan2(dy, dx) * 180 / Math.PI;
            dc.PushTransform(new TranslateTransform(cx, cy));
            dc.PushTransform(new RotateTransform(angle));
            dc.DrawGeometry(phase == 1 ? dim : active, null, g);
            dc.Pop(); dc.Pop();
            label.TextAlignment = TextAlignment.Center; label.MaxTextWidth = box.Width;
            dc.DrawText(label, new Point(box.Left, box.Top + area + 10));
        }
    }
}
