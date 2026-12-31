using System;
using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace DreamAirEye.Views
{
    /// <summary>
    /// The eyelid picture of the eye recording's in-between holds and guided slow blink (<see cref="Eye.EyeStep.LidGuide"/>): an eye
    /// opening with its iris, the upper lid lowered over it to the level (1 = relaxed open, 0 = shut), its edge a bright line, and how
    /// open in words underneath. Drawn into the headset's prompt text (HeadsetOverlays.DrawEyeText).
    /// </summary>
    public static class LidGuidePicture
    {
        static readonly Brush White = Frozen(Color.FromRgb(0xE8, 0xE8, 0xE8)), Iris = Frozen(Color.FromRgb(0x4A, 0x6F, 0x8F));
        /// <summary>The lid's colour (tests count its pixels).</summary>
        public static readonly Color LidColour = Color.FromRgb(0x5A, 0x4A, 0x44);
        static readonly Brush Lid = Frozen(LidColour);
        static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

        /// <summary>The words under the picture: "open", "shut" or "NN% open".</summary>
        public static string Words(double lid) =>
            lid >= 0.995 ? "open" : lid <= 0.005 ? "shut" : Math.Round(lid * 100).ToString("0", CultureInfo.InvariantCulture) + "% open";

        /// <param name="text">Makes the label (its words and size in pixels).</param>
        public static void Draw(DrawingContext dc, Rect box, double lid, Brush accent, Func<string, double, FormattedText> text)
        {
            lid = Math.Min(1, Math.Max(0, lid));
            var label = text(Words(lid), 30);
            double eyeH = box.Height - label.Height - 10, w = box.Width, cx = box.Left + w / 2, top = box.Top, bottom = top + eyeH, mid = (top + bottom) / 2;
            // the opening: an almond between the two corners
            var almond = new StreamGeometry();
            using (var g = almond.Open())
            {
                g.BeginFigure(new Point(box.Left, mid), true, true);
                g.QuadraticBezierTo(new Point(cx, top - eyeH * 0.35), new Point(box.Right, mid), true, true);
                g.QuadraticBezierTo(new Point(cx, bottom + eyeH * 0.35), new Point(box.Left, mid), true, true);
            }
            almond.Freeze();
            dc.PushClip(almond);
            dc.DrawRectangle(White, null, new Rect(box.Left, top - eyeH, w, eyeH * 3));
            double r = eyeH * 0.42;
            dc.DrawEllipse(Iris, null, new Point(cx, mid), r, r);
            dc.DrawEllipse(Brushes.Black, null, new Point(cx, mid), r * 0.45, r * 0.45);
            // the upper lid down to the level: just above the opening at 1, just below it at 0
            double edge = top + (1 - lid) * (bottom - top + eyeH * 0.1) - eyeH * 0.05;
            dc.DrawRectangle(Lid, null, new Rect(box.Left, top - eyeH, w, Math.Max(0, edge - (top - eyeH))));
            dc.DrawLine(new Pen(accent, 8), new Point(box.Left, edge), new Point(box.Right, edge));
            dc.Pop();
            dc.DrawGeometry(null, new Pen(Brushes.White, 4), almond);
            label.TextAlignment = TextAlignment.Center; label.MaxTextWidth = w;
            dc.DrawText(label, new Point(box.Left, bottom + 10));
        }
    }
}
