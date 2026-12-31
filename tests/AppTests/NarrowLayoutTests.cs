using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using DreamAirEye.Backend;
using DreamAirEye.Eye;
using DreamAirEye.Views;

// The Eye page's tabs laid out offscreen at the narrowest content width the window allows, with long values: every control and every
// named value must lie whole inside the page, not cut off by a cell or column too narrow for it.
static partial class Program
{
    static void NarrowLayout()
    {
        var _ = System.IO.Packaging.PackUriHelper.UriSchemePack;
        if (Application.Current == null)
        {
            var app = new DreamAirEye.App(); app.InitializeComponent(); app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        }
        // The narrowest page: the window's minimum width less its frame (MainWindow.xaml).
        string shell = File.ReadAllText(FindUp(@"app\MainWindow.xaml"));
        int minWidth = int.Parse(Regex.Match(shell, @"MinWidth=""(\d+)""").Groups[1].Value), startWidth = int.Parse(Regex.Match(shell, @"\sWidth=""(\d+)"" Height=").Groups[1].Value);
        int narrowest = minWidth - 16, normal = startWidth - 16;
        Check(narrowest > 400 && narrowest < 800, "narrowest page width from MainWindow.xaml: " + narrowest + " px");
        var model = new AppModel(Dispatcher.CurrentDispatcher);
        try { EyePageNarrow(model, narrowest, normal); }
        finally { model.Dispose(); }
    }

    static string Listed(List<string> bad) => bad.Count == 0 ? "" : " (cut: " + string.Join("; ", bad.Take(8)) + ")";

    /// <summary>
    /// The Eye page over a Dream Air engine host with long texts (another eye module, a result in each notice), at the narrowest
    /// page and the start width: the tab strip whole, the sections in their order on each tab, every control of a setting or action
    /// once and on its tab, every control and value whole; a running session's notice on every tab; with the Eye images tab open
    /// too. Rendered to %TEMP%\dae-eye-ui\after-*.png.
    /// </summary>
    static void EyePageNarrow(AppModel model, int narrowest, int normal)
    {
        var rig = new EyeHostRig("eye-page-narrow") { TypeKey = "DreamAir" };
        string original = Path.Combine(rig.CustomLibs, "original");
        Directory.CreateDirectory(original);
        File.WriteAllText(Path.Combine(original, "module.json"), "{\"ModuleName\":\"Dream Air Eye Tracking (VRCFaceTracking module, long name for layout)\",\"DllFileName\":\"DreamAirModule.dll\"}");
        var host = rig.Make();
        host.RefreshModules();
        string[] order = { "Eye tracking", "Calibrate", "Live view", "Status", "Advanced", "Record and train", "Check", "One part at a time", "Improve the next training", "Model", "Games and VRChat" };
        var tabs = EyeView.Tabs.Select(t => t.Tab).ToArray();
        var controls = new Dictionary<EyeTab, string[]>
        {
            { EyeTab.Everyday, new[] { "Run the engine", "Reconnect the eye cameras", "Recentre gaze", "Quick calibration", "Set wide neutral", "Keep gaze aligned", "Follow headset slips",
                                       "Show the live gaze", "Show the live view", "IPD without SteamVR", "Open the data folder" } },
            { EyeTab.Training, new[] { "Record an eye tracking session", "Record a refresh session", "Record a top-up session", "Manage recordings", "Train or stop training",
                                       "Get the training tools", "Mark your pupils", "Choose the camera crop", "Import model folder", "Delete model and recordings" } },
            { EyeTab.Outputs, new[] { "Send to VRCFaceTracking", "Install the VRCFaceTracking module", "Send eyebrows", "Send pupil size", "EyeTrackVR OSC port", "Send EyeTrackVR OSC" } },
        };
        string Named(DependencyObject d) => System.Windows.Automation.AutomationProperties.GetName(d);
        EyeView MakePage()
        {
            var page = new EyeView(model, host);
            foreach (var (box, text, message) in new[] { ("ModelResultBox", "ModelResultText", "Not imported: the folder has no model.onnx, so nothing was copied for the Dream Air."),
                                                         ("ModuleResultBox", "ModuleResultText", "VRCFaceTracking has the module open. Close VRCFaceTracking, then install again.") })
            {
                ((TextBlock)page.FindName(text)).Text = message;
                ((FrameworkElement)page.FindName(box)).Visibility = Visibility.Visible;
            }
            foreach (var section in Sections(page)) section.IsExpanded = true;
            return page;
        }
        try
        {
            foreach (int width in new[] { narrowest, normal })
            {
                // The window's header: the tabs, 32 px in on each side.
                var strip = new ListBox { Style = (Style)Application.Current.FindResource("TitleTabs"), ItemsSource = EyeView.Tabs, SelectedIndex = 0 };
                var header = new Border { Padding = new Thickness(32, 8, 32, 8), Child = strip };
                var cut = LaidOutWhole(header, width);
                Check(Visuals(strip).OfType<ListBoxItem>().Count() == 3 && cut.Count == 0, "Eye page's tab strip at " + width + " px: three tabs, whole" + Listed(cut));

                var page = MakePage();
                var bad = new List<string>();
                var seen = new List<(EyeTab Tab, string Name)>();
                var order2 = new List<string>(); // the buttons of the order checks, top to bottom
                foreach (var tab in tabs)
                {
                    page.ShowTab(tab);
                    bad.AddRange(LaidOutWhole(page, width));
                    var shown = Visuals(page).OfType<Control>().Where(x => (x is ButtonBase || x is TextBox) && Showing(x, page)).ToList();
                    seen.AddRange(shown.Select(x => (tab, Named(x))));
                    order2.AddRange(shown.Where(x => controls[tab].Contains(Named(x))).OrderBy(x => x.TranslatePoint(new Point(), page).Y).Select(Named));
                }
                var headers = Sections(page).Select(x => x.Header as string).ToList();
                Check(host.OtherModulesText.Length > 0 && bad.Count == 0 && headers.SequenceEqual(order),
                      "Eye page at " + width + " px, each tab: " + string.Join(", ", headers) + "; every control and value whole" + Listed(bad));
                var wrong = controls.SelectMany(t => t.Value.Where(name => seen.Count(x => x.Name == name) != 1 || !seen.Contains((t.Key, name)))).ToList();
                Check(wrong.Count == 0, "Eye page at " + width + " px: every setting and action has one control, on its tab" + (wrong.Count == 0 ? "" : " (NOT: " + string.Join(", ", wrong) + ")"));
                int At(string name) => order2.IndexOf(name);
                Check(At("Reconnect the eye cameras") < At("Recentre gaze"), "Eye page at " + width + " px: Reconnect above the calibration");
                // The training tools are not downloaded here, so their row comes before Training.
                Check(At("Record an eye tracking session") < At("Get the training tools") && At("Get the training tools") < At("Train or stop training")
                      && At("Train or stop training") < At("Mark your pupils"),
                      "Eye page at " + width + " px: Record session, the training tools (not downloaded yet), Training, then Mark your pupils");
                if (width == normal)
                    foreach (var tab in tabs) { var picture = MakePage(); picture.ShowTab(tab); Render(picture, normal, "after-" + tab + "-" + normal); }
            }
            // While a session runs, its notice with Stop is above the page on every tab; afterwards it is back on its card.
            var running = MakePage(); LaidOutWhole(running, normal);
            var sessionField = typeof(EyeTraining).GetField("session", BindingFlags.NonPublic | BindingFlags.Instance);
            var place = typeof(EyeView).GetMethod("PlaceNotice", BindingFlags.NonPublic | BindingFlags.Instance);
            var pinnedNotice = (ContentControl)running.FindName("RunningSession"); var notice = running.FindName("SessionNotice");
            bool before = pinnedNotice.Content == null, during = true;
            sessionField.SetValue(host.Training, System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(EyeRecording)));
            try { foreach (var tab in tabs) { running.ShowTab(tab); place.Invoke(running, null); during &= pinnedNotice.Content == notice && Showing(pinnedNotice, running); } }
            finally { sessionField.SetValue(host.Training, null); }
            place.Invoke(running, null);
            Check(before && during && pinnedNotice.Content == null && ((ContentControl)running.FindName("CalibrateSession")).Content == notice,
                  "Eye page: a running session's Stop and Continue are above the page on every tab, and its result is back on its card");

            host.LiveViewShown = true;
            foreach (int width in new[] { narrowest, normal })
            {
                var page = MakePage();
                var bad = LaidOutWhole(page, width);
                Check(((RadioButton)page.FindName("ImagesTab")).IsChecked == true && ((FrameworkElement)page.FindName("LiveHost")).Visibility == Visibility.Visible
                      && ((FrameworkElement)page.FindName("GazePane")).Visibility == Visibility.Collapsed && bad.Count == 0,
                      "Eye page at " + width + " px with the Eye images tab open (kept from last time): the eye images and Pop out, every control and value whole" + Listed(bad));
                ((ContentControl)page.FindName("LiveHost")).Content = null; // lets the live view go
            }
            Render(MakePage(), normal, "after-images-" + normal);
            host.LiveViewShown = false;
        }
        finally { host.Dispose(); }
    }

    static List<Expander> Sections(EyeView page) => ((StackPanel)((ScrollViewer)page.FindName("Scroller")).Content).Children.OfType<StackPanel>()
        .SelectMany(tab => tab.Children.OfType<FrameworkElement>()).SelectMany(c => c is StackPanel cards ? cards.Children.OfType<Expander>() : c is Expander x ? new[] { x } : Enumerable.Empty<Expander>()).ToList();

    /// <summary>The page at its full height on the window's background, to %TEMP%\dae-eye-ui\&lt;name&gt;.png.</summary>
    static void Render(FrameworkElement page, int width, string name)
    {
        var border = new Border { Width = width, Background = (Brush)Application.Current.FindResource("B.Window"), Child = page, UseLayoutRounding = true };
        for (int i = 0; i < 2; i++)
        {
            border.Measure(new Size(width, double.PositiveInfinity)); border.Arrange(new Rect(border.DesiredSize)); border.UpdateLayout();
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        }
        var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap(width, (int)Math.Ceiling(border.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bmp.Render(border);
        SavePng(bmp, Path.Combine(Path.GetTempPath(), "dae-eye-ui", name + ".png"));
        border.Child = null;
    }

    /// <summary>Lays the view out at the width and the height of the window's page area at its start size (a long page scrolls,
    /// its scroll bar taking its width as on screen), and lists the controls and named values a cell, column or the page cuts
    /// off (scrolling reaches the ones further down).</summary>
    static List<string> LaidOutWhole(FrameworkElement view, int width)
    {
        const double height = 640;
        var host = new Border { Width = width, Height = height, Child = view, UseLayoutRounding = true };
        host.Measure(new Size(width, height)); host.Arrange(new Rect(0, 0, width, height)); host.UpdateLayout();
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle); // bindings and templates
        host.UpdateLayout();
        var bad = new List<string>();
        foreach (var e in Visuals(host).OfType<FrameworkElement>())
        {
            var text = e as TextBlock;
            bool control = (e is ButtonBase || e is TextBox || e is ComboBox) && !Within<ScrollBar>(e) && !Within<ComboBox>(e) && !Within<Slider>(e);
            bool value = text != null && text.Name.Length > 0 && text.Text.Length > 0 && !Within<ButtonBase>(text);
            if (!control && !value || e.RenderSize.Width < 1 || !Showing(e, host)) continue;
            if (!Whole(e, host)) bad.Add(e.GetType().Name + (e.Name.Length > 0 ? " " + e.Name : "") + (text != null ? " \"" + text.Text + "\"" : e is ContentControl c && c.Content is string s ? " \"" + s + "\"" : ""));
            else if (value && text.Inlines.Count <= 1 && text.TextWrapping == TextWrapping.NoWrap && text.TextTrimming == TextTrimming.None
                     && new FormattedText(text.Text, System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface(text.FontFamily, text.FontStyle, text.FontWeight, text.FontStretch),
                                          text.FontSize, Brushes.Black, 1.0).WidthIncludingTrailingWhitespace > text.RenderSize.Width + 1)
                bad.Add("TextBlock " + text.Name + " \"" + text.Text + "\" cut mid-word");
        }
        host.Child = null;
        return bad;
    }

    /// <summary>Whether the element lies whole inside every layout clip above it (a Grid cell, a panel arranged narrower than
    /// it asked) and inside the page's width. From a scrolling viewer up, clips count only sideways: scrolling reaches the rest.</summary>
    static bool Whole(FrameworkElement e, FrameworkElement host)
    {
        var bounds = e.TransformToAncestor(host).TransformBounds(new Rect(e.RenderSize));
        var seen = Rect.Intersect(bounds, new Rect(0, -1e6, host.RenderSize.Width, 2e6));
        bool scrolls = false;
        for (DependencyObject p = e; p != null && p != host && !seen.IsEmpty; p = VisualTreeHelper.GetParent(p))
        {
            if (!(p is FrameworkElement f)) continue;
            scrolls |= p is ScrollContentPresenter;
            var clip = p is ScrollContentPresenter ? new RectangleGeometry(new Rect(f.RenderSize)) : LayoutInformation.GetLayoutClip(f);
            if (clip == null) continue;
            var area = f.TransformToAncestor(host).TransformBounds(clip.Bounds);
            seen.Intersect(scrolls ? new Rect(area.X, -1e6, area.Width, 2e6) : area);
        }
        return !seen.IsEmpty && seen.Width >= bounds.Width - 1 && seen.Height >= bounds.Height - 1;
    }

    static bool Showing(DependencyObject e, DependencyObject host)
    {
        for (var p = e; p != null && p != host; p = VisualTreeHelper.GetParent(p))
            if (p is UIElement u && u.Visibility != Visibility.Visible) return false;
        return true;
    }

    static bool Within<T>(DependencyObject e) where T : DependencyObject
    {
        for (var p = VisualTreeHelper.GetParent(e); p != null; p = VisualTreeHelper.GetParent(p)) if (p is T) return true;
        return false;
    }

    static IEnumerable<DependencyObject> Visuals(DependencyObject d)
    {
        yield return d;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++)
            foreach (var c in Visuals(VisualTreeHelper.GetChild(d, i))) yield return c;
    }
}
