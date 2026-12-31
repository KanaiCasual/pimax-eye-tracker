using System;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;

namespace DreamAirEye.Controls
{
    /// <summary>A status colour from Theme.xaml.</summary>
    public enum Tone { Neutral, Info, Success, Warning, Danger }

    /// <summary>Tone → foreground (status text/dot) or soft background brush from Theme.xaml.</summary>
    public sealed class ToneBrush : IValueConverter
    {
        public bool Soft { get; set; }
        public object Convert(object value, Type t, object p, CultureInfo c)
        {
            var tone = value is Tone x ? x : Tone.Neutral;
            string key = tone == Tone.Success ? "Success" : tone == Tone.Warning ? "Warning" : tone == Tone.Danger ? "Danger" : tone == Tone.Info ? "Accent" : "Neutral";
            if (Soft) key = tone == Tone.Info ? "AccentSoft" : key + "Soft";
            return Application.Current.FindResource("B." + key);
        }
        public object ConvertBack(object v, Type t, object p, CultureInfo c) => throw new NotSupportedException();
    }

    /// <summary>bool / non-empty string / non-null / non-zero → Visible (or the inverse).</summary>
    public sealed class Visible : IValueConverter
    {
        public bool Invert { get; set; }
        public object Convert(object value, Type t, object p, CultureInfo c)
        {
            bool v = value is bool b ? b : value is string s ? s.Length > 0 : value is int i ? i != 0 : value != null;
            // "A|B" matches any of the listed values.
            if (p is string expected) v = Array.IndexOf(expected.Split('|'), System.Convert.ToString(value, CultureInfo.InvariantCulture)) >= 0;
            return v ^ Invert ? Visibility.Visible : Visibility.Collapsed;
        }
        public object ConvertBack(object v, Type t, object p, CultureInfo c) => throw new NotSupportedException();
    }

    public sealed class Not : IValueConverter
    {
        public object Convert(object value, Type t, object p, CultureInfo c) => !(value is bool b && b);
        public object ConvertBack(object value, Type t, object p, CultureInfo c) => !(value is bool b && b);
    }

    /// <summary>
    /// Equal-width columns: as many as fit at MinColumnWidth, one row height per row. Used for status
    /// tiles so they reflow at narrow widths instead of clipping.
    /// </summary>
    public sealed class Columns : Panel
    {
        public static readonly DependencyProperty MinColumnWidthProperty = DependencyProperty.Register(nameof(MinColumnWidth), typeof(double), typeof(Columns),
            new FrameworkPropertyMetadata(220.0, FrameworkPropertyMetadataOptions.AffectsMeasure));
        public static readonly DependencyProperty MaxColumnsProperty = DependencyProperty.Register(nameof(MaxColumns), typeof(int), typeof(Columns),
            new FrameworkPropertyMetadata(4, FrameworkPropertyMetadataOptions.AffectsMeasure));
        public static readonly DependencyProperty GapProperty = DependencyProperty.Register(nameof(Gap), typeof(double), typeof(Columns),
            new FrameworkPropertyMetadata(12.0, FrameworkPropertyMetadataOptions.AffectsMeasure));
        public double MinColumnWidth { get => (double)GetValue(MinColumnWidthProperty); set => SetValue(MinColumnWidthProperty, value); }
        public int MaxColumns { get => (int)GetValue(MaxColumnsProperty); set => SetValue(MaxColumnsProperty, value); }
        public double Gap { get => (double)GetValue(GapProperty); set => SetValue(GapProperty, value); }

        int count; double[] rowHeights = new double[0];
        int VisibleCount() { int n = 0; foreach (UIElement e in InternalChildren) if (e.Visibility != Visibility.Collapsed) n++; return n; }

        protected override Size MeasureOverride(Size available)
        {
            double width = double.IsInfinity(available.Width) ? MinColumnWidth * MaxColumns : available.Width;
            int n = VisibleCount();
            count = Math.Max(1, Math.Min(Math.Min(MaxColumns, Math.Max(1, n)), (int)((width + Gap) / (MinColumnWidth + Gap))));
            double col = (width - Gap * (count - 1)) / count;
            int rows = (n + count - 1) / count;
            rowHeights = new double[Math.Max(rows, 0)];
            int i = 0;
            foreach (UIElement e in InternalChildren)
            {
                if (e.Visibility == Visibility.Collapsed) continue;
                e.Measure(new Size(col, double.PositiveInfinity));
                rowHeights[i / count] = Math.Max(rowHeights[i / count], e.DesiredSize.Height);
                i++;
            }
            double h = 0; foreach (var r in rowHeights) h += r; h += Gap * Math.Max(0, rows - 1);
            return new Size(width, h);
        }

        protected override Size ArrangeOverride(Size final)
        {
            double col = (final.Width - Gap * (count - 1)) / count, y = 0; int i = 0;
            foreach (UIElement e in InternalChildren)
            {
                if (e.Visibility == Visibility.Collapsed) continue;
                int row = i / count, c = i % count;
                if (c == 0 && row > 0) y += rowHeights[row - 1] + Gap;
                e.Arrange(new Rect(c * (col + Gap), y, col, rowHeights[row]));
                i++;
            }
            return final;
        }
    }

    /// <summary>
    /// A setting row's label (first child) and control (second): side by side, the control at the right, while the label keeps
    /// at least MinLabelWidth; in a narrower column the control moves under the label instead of being cut off.
    /// </summary>
    public sealed class SettingRowPanel : Panel
    {
        public double MinLabelWidth { get; set; } = 144; // 120 for the words and the label's 24 px margin
        public double StackGap { get; set; } = 6;
        bool stacked;

        protected override Size MeasureOverride(Size available)
        {
            if (InternalChildren.Count < 2) return new Size();
            UIElement label = InternalChildren[0], control = InternalChildren[1];
            control.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double cw = control.DesiredSize.Width;
            stacked = !double.IsInfinity(available.Width) && MinLabelWidth + cw > available.Width;
            if (stacked)
            {
                label.Measure(new Size(available.Width, double.PositiveInfinity));
                control.Measure(new Size(available.Width, double.PositiveInfinity));
                return new Size(available.Width, label.DesiredSize.Height + StackGap + control.DesiredSize.Height);
            }
            label.Measure(new Size(double.IsInfinity(available.Width) ? double.PositiveInfinity : available.Width - cw, double.PositiveInfinity));
            return new Size(double.IsInfinity(available.Width) ? label.DesiredSize.Width + cw : available.Width,
                            Math.Max(label.DesiredSize.Height, control.DesiredSize.Height));
        }

        protected override Size ArrangeOverride(Size final)
        {
            if (InternalChildren.Count < 2) return final;
            UIElement label = InternalChildren[0], control = InternalChildren[1];
            double lh = label.DesiredSize.Height, cw = Math.Min(control.DesiredSize.Width, final.Width), ch = control.DesiredSize.Height;
            if (stacked)
            {
                label.Arrange(new Rect(0, 0, final.Width, lh));
                control.Arrange(new Rect(0, lh + StackGap, cw, ch));
            }
            else
            {
                label.Arrange(new Rect(0, (final.Height - lh) / 2, Math.Max(0, final.Width - cw), lh));
                control.Arrange(new Rect(final.Width - cw, (final.Height - ch) / 2, cw, ch));
            }
            return final;
        }
    }

    /// <summary>
    /// One label/value line of a Now panel (Theme.xaml NowRow): the value is the child with DockPanel.Dock="Right", else the last
    /// child. Both on one line, the value at the right, while they fit unbroken; otherwise the value goes under the label, so
    /// neither is broken mid-word in a narrow column.
    /// </summary>
    public sealed class NowRowPanel : Panel
    {
        public double Gap { get; set; } = 12;
        bool stacked;

        UIElement Value()
        {
            foreach (UIElement e in InternalChildren) if (e.ReadLocalValue(DockPanel.DockProperty) is Dock d && d == Dock.Right) return e;
            return InternalChildren[InternalChildren.Count - 1];
        }
        UIElement Label(UIElement value) { foreach (UIElement e in InternalChildren) if (e != value) return e; return null; }

        protected override Size MeasureOverride(Size available)
        {
            if (InternalChildren.Count < 2) return new Size();
            UIElement value = Value(), label = Label(value);
            var inf = new Size(double.PositiveInfinity, double.PositiveInfinity);
            label.Measure(inf); value.Measure(inf);
            double lw = label.DesiredSize.Width, vw = value.DesiredSize.Width, w = available.Width;
            stacked = !double.IsInfinity(w) && lw + Gap + vw > w;
            if (!stacked) return new Size(double.IsInfinity(w) ? lw + Gap + vw : w, Math.Max(label.DesiredSize.Height, value.DesiredSize.Height));
            label.Measure(new Size(w, double.PositiveInfinity)); value.Measure(new Size(w, double.PositiveInfinity));
            return new Size(w, label.DesiredSize.Height + 2 + value.DesiredSize.Height);
        }

        protected override Size ArrangeOverride(Size final)
        {
            if (InternalChildren.Count < 2) return final;
            UIElement value = Value(), label = Label(value);
            double lh = label.DesiredSize.Height, vh = value.DesiredSize.Height, vw = Math.Min(value.DesiredSize.Width, final.Width);
            if (stacked)
            {
                label.Arrange(new Rect(0, 0, final.Width, lh));
                value.Arrange(new Rect(0, lh + 2, vw, vh));
            }
            else
            {
                label.Arrange(new Rect(0, (final.Height - lh) / 2, Math.Max(0, final.Width - vw - Gap), lh));
                value.Arrange(new Rect(final.Width - vw, (final.Height - vh) / 2, vw, vh));
            }
            return final;
        }
    }
}
