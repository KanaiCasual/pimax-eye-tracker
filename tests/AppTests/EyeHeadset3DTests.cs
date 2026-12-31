using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using System.Web.Script.Serialization;
using DreamAirEye.Backend;
using DreamAirEye.Eye;
using DreamAirEye.Views;

static partial class Program
{
    static void EyeHeadsetMapping()
    {
        var s = LiveCnnSnapshot(1, new EyeGateCounters());
        s.Out.PupilL = float.NaN;
        var v = EyeHeadsetState.From(s);
        Check(v.Left.Seen && v.Right.Seen && v.HasCombined && v.Left.Yaw == 24 && v.Right.Yaw == 18 && v.CombinedYaw == 20 && v.Left.Pupil == .5, "3D mapping: each eye's own calibrated gaze, the combined gaze as sent, a middle pupil when unknown");
        s.Out.BorrowL = true; s.Out.LeftYaw = -30;
        s.Out.OpenL = .9f; s.RawL.LogVar = -3;
        v = EyeHeadsetState.From(s);
        Check(v.Left.Yaw == 24 && v.Left.Unsure, "borrowed gaze is not shown as this eye's own; an open eye the model is uncertain of is unsure");
        s.RawL.LogVar = -5; s.Out.OpenL = .51f; s.Out.ConfL = .38f;
        Check(!EyeHeadsetState.From(s).Left.Unsure, "a certain model is not unsure when only the narrow lid lowers the sent confidence");
        s.RawL.LogVar = -3;
        s.Out.OpenL = .1f; v = EyeHeadsetState.From(s);
        Check(!v.Left.Unsure, "blink does not produce an unsure warning");
        s.CalL.Present = false; s.Out.GazeValid = false; s.RawL.YawDeg = 17;
        v = EyeHeadsetState.From(s);
        Check(v.Left.Yaw == 17 && !v.HasCombined, "invalid gaze uses own raw prediction without combined marker");
        s.NoModel = true; v = EyeHeadsetState.From(s);
        Check(!v.Left.Seen && !v.Right.Seen && !v.HasCombined, "no model: no eye or combined gaze");
        s.NoModel = false; s.RawL.Present = s.RawR.Present = false; s.Out.GazeValid = true;
        v = EyeHeadsetState.From(s);
        Check(!v.Left.Seen && !v.Right.Seen && !v.HasCombined, "headset off: no eye or combined gaze");
        s.RawL.Present = true; s.Out.BorrowL = false; s.RawL.YawDeg = float.PositiveInfinity; s.Out.OpenL = float.NaN; s.Out.PupilL = float.PositiveInfinity;
        v = EyeHeadsetState.From(s);
        Check(v.Left.Yaw == 0 && v.Left.Open == 0 && v.Left.Pupil == 0 && v.HasCombined, "nonfinite values are safe, and one eye still has a combined gaze");
        var json = new JavaScriptSerializer(); var ui = new UiState();
        Check(ui.EyeLive3D && json.Deserialize<UiState>(json.Serialize(ui)).EyeLive3D && !json.Deserialize<UiState>(json.Serialize(new UiState { EyeLive3D = false })).EyeLive3D,
              "3D view defaults on and its choice survives JSON");
    }

    static RenderTargetBitmap HeadsetImage(EyeHeadset3D view, EyeHeadsetState state)
    {
        view.Set(state);
        var border = new Border { Width = 433, Height = 218, Background = new SolidColorBrush(Color.FromRgb(0x18, 0x18, 0x18)), Child = view };
        border.Measure(new Size(433, 218)); border.Arrange(new Rect(0, 0, 433, 218)); border.UpdateLayout();
        var image = new RenderTargetBitmap(433, 218, 96, 96, PixelFormats.Pbgra32); image.Render(border);
        border.Child = null;
        return image;
    }

    static EyeHeadsetState HeadsetPose(double yaw = 0, double pitch = 0)
    {
        var e = new EyeHeadsetEye { Seen = true, Open = .95, Confidence = .92, Pupil = .5, Yaw = yaw, Pitch = pitch };
        return new EyeHeadsetState { Left = e, Right = e, HasCombined = true, CombinedYaw = yaw, CombinedPitch = pitch };
    }

    static int HeadsetTriangles(Model3D model)
    {
        if (model is GeometryModel3D geometry)
            return geometry.Material == null && geometry.BackMaterial == null ? 0 : ((MeshGeometry3D)geometry.Geometry).Positions.Count / 3;
        int total = 0;
        if (model is Model3DGroup group) foreach (var child in group.Children) total += HeadsetTriangles(child);
        return total;
    }

    static Point PurpleCentre(BitmapSource b)
    {
        var px = new byte[b.PixelWidth * b.PixelHeight * 4]; b.CopyPixels(px, b.PixelWidth * 4, 0);
        double x = 0, y = 0, n = 0;
        // Iris only, excluding the brow, confidence slot and rail.
        for (int j = 55; j < 145; j++) for (int i = 40; i < 210; i++)
        {
            int k = (j * b.PixelWidth + i) * 4;
            if (px[k] > 190 && px[k + 1] > 90 && px[k + 1] < 155 && px[k + 2] > 145 && px[k + 2] < 210) { x += i; y += j; n++; }
        }
        return n == 0 ? new Point(double.NaN, double.NaN) : new Point(x / n, y / n);
    }

    static void EyeHeadsetRender()
    {
        EnsureWpfApp();
        string keep = Path.Combine(Path.GetTempPath(), "dae-eye-headset3d"); Directory.CreateDirectory(keep);
        var view = new EyeHeadset3D();
        var poses = new EyeHeadsetState[11];
        for (int i = 0; i < poses.Length; i++) poses[i] = HeadsetPose();
        poses[1] = HeadsetPose(24, 12); poses[2] = HeadsetPose(-24, -14);
        poses[3].Left.Open = poses[3].Right.Open = 0;
        poses[4].Left.Open = 0;
        poses[5].Left.Squint = poses[5].Right.Squint = 1; poses[5].Left.Open = poses[5].Right.Open = .75;
        poses[6].Left.Wide = poses[6].Right.Wide = 1;
        poses[7].Left.BrowUp = poses[7].Right.BrowUp = 1;
        poses[8].Left.BrowDown = poses[8].Right.BrowDown = 1;
        poses[9].Left.Unsure = poses[9].Right.Unsure = true; poses[9].Left.Confidence = poses[9].Right.Confidence = .15;
        poses[10] = new EyeHeadsetState();
        var images = new RenderTargetBitmap[poses.Length];
        var sheet = new DrawingVisual();
        using (var dc = sheet.RenderOpen()) for (int i = 0; i < poses.Length; i++)
        {
            images[i] = HeadsetImage(view, poses[i]);
            dc.DrawImage(images[i], new Rect((i % 3) * 433, (i / 3) * 218, 433, 218));
        }
        var contact = new RenderTargetBitmap(433 * 3, 218 * 4, 96, 96, PixelFormats.Pbgra32); contact.Render(sheet);
        SavePng(contact, Path.Combine(keep, "contact-sheet.png"));
        var a = PurpleCentre(images[1]); var b = PurpleCentre(images[2]);
        Check(a.X > b.X && a.Y < b.Y, "iris moves right/up and left/down (" + a + " versus " + b + ")");
        Check(CountNear(images[9], 0xCF, 0x66, 0x79) > 10 && CountNear(images[3], 0xCF, 0x66, 0x79) == 0, "unsure brackets shown on open eye, not blink");
        Check(CountNear(images[10], 0xBB, 0x86, 0xFC) == 0 && CountNear(images[10], 0x03, 0xDA, 0xC6) == 0 && CountNear(images[10], 0xE1, 0xE1, 0xE1) == 0, "headset off has no eye or combined data colour");
        Check(CountNear(images[0], 0xD8, 0xD8, 0xD8) > CountNear(images[3], 0xD8, 0xD8, 0xD8) + 50, "blink hides sclera");
        // the ball seen from behind: closed, so a far side gaze shows no hole
        var pixel = new byte[4];
        HeadsetImage(view, HeadsetPose(180)).CopyPixels(new Int32Rect(125, 104, 1, 1), pixel, 4, 0);
        Check(pixel[0] > 0x80 && pixel[1] > 0x80 && pixel[2] > 0x80, "the back of the eyeball is closed (" + pixel[2] + ")");
        byte[] Shut(double gaze)
        {
            var headset = new EyeHeadset3D(); headset.Set(HeadsetPose(20, 5));
            var pose = HeadsetPose(gaze, 5); pose.Left.Open = pose.Right.Open = 0; pose.CombinedYaw = 20;
            var px = new byte[433 * 218 * 4]; HeadsetImage(headset, pose).CopyPixels(px, 433 * 4, 0); return px;
        }
        Check(System.Linq.Enumerable.SequenceEqual(Shut(-20), Shut(20)), "a shut eye and its pointers stay where it last looked");
        view.Set(poses[0]);
        var viewport = (Viewport3D)view.Children[0];
        int triangles = HeadsetTriangles(((ModelVisual3D)viewport.Children[0]).Content);
        Check(triangles < 3000, "3D headset rest pose: " + triangles + " triangles");
        var sw = Stopwatch.StartNew(); for (int i = 0; i < 1000; i++) view.Set(poses[i % 10]); sw.Stop();
        Check(sw.Elapsed.TotalMilliseconds < 1000, "1000 headset updates: " + sw.Elapsed.TotalMilliseconds.ToString("0.0") + " ms");

        bool? saved = null;
        var v = new EyeLiveView(() => null, () => "", () => "", save3D: x => saved = x);
        var toggle = (ToggleButton)v.FindName("View3DToggle"); var box = (Border)v.FindName("View3DBox");
        Check(box.Child == null && box.Visibility == Visibility.Collapsed, "3D view created lazily");
        toggle.IsChecked = true;
        Check(saved == true && box.Child is EyeHeadset3D && box.Visibility == Visibility.Visible, "3D toggle creates and saves on");
        toggle.IsChecked = false;
        Check(saved == false && box.Visibility == Visibility.Collapsed, "3D toggle saves off and hides the view");
        v.Stop();
        var live = LiveViewWithData(out _); ((ToggleButton)live.FindName("View3DToggle")).IsChecked = true;
        SavePng(RenderLive(live, 968), Path.Combine(keep, "live-view.png"));
        foreach (int width in new[] { 555, 700, 968, 1200 })
        {
            foreach (bool longText in new[] { false, true })
            {
                ((TextBlock)live.FindName("LeftText")).Text = longText ? "A long diagnostic line with extra words that wraps over several lines in the eye column. Model gaze and calibration details follow here." : "Eye seen.";
                ((TextBlock)live.FindName("RightText")).Text = "Eye seen.";
                RenderLive(live, width);
                var tile = (FrameworkElement)live.FindName("GazeTile");
                var b3 = (FrameworkElement)live.FindName("View3DBox");
                double bottom = b3.TranslatePoint(new Point(0, b3.ActualHeight), tile).Y;
                // the last line of text itself: the eye panels are stretched to the row, so their own height proves nothing
                double TextBottom(string name) { var t = (FrameworkElement)live.FindName(name); return t.TranslatePoint(new Point(0, t.ActualHeight), (UIElement)t.Parent).Y; }
                double text = Math.Max(TextBottom("LeftText"), TextBottom("RightText"));
                Check(Math.Abs(bottom - text) <= 1 && b3.ActualHeight >= 90, "3D box ends level with the eyes' text at " + width + (longText ? " long" : " short") + ": " + bottom.ToString("0.0") + " / " + text.ToString("0.0") + ", box " + b3.ActualHeight.ToString("0"));
            }
        }
        live.Stop();
        foreach (int width in new[] { 315, 555, 968 })
        {
            var narrow = LiveViewWithData(out _);
            ((ToggleButton)narrow.FindName("View3DToggle")).IsChecked = true;
            var bad = LaidOutWhole(Scrolling(narrow), width);
            Check(bad.Count == 0, "3D live view whole at " + width + Listed(bad));
            narrow.Stop();
        }
    }
}
