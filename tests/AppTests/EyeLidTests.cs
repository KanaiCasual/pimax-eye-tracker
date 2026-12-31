using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using DreamAirEye.Backend;
using DreamAirEye.Eye;
using DreamAirEye.Views;

// The eyelids after a blink and in a wink (EyePost independent mode with LidFilter.QuickReopen), and the user's manual eyelid
// points (EyeCalibration.Manual): on, off and on again, reset, linked eyes, calibration.json.
static partial class Program
{
    /// <summary>The user's blink calibration (2026-12-14): shut under 0.2, a quick drop of 0.3, pairs within 80 ms; a straight eyelid line.</summary>
    static EyeCalibration LidCal()
    {
        var cal = new EyeCalibration { BlinkPairMs = 80 };
        foreach (var d in cal.Eyes) { d.BlinkCloseBelow = 0.2; d.BlinkDrop = 0.3; }
        return cal;
    }

    static void EyeLidReopen()
    {
        var cal = LidCal();
        double[] rise = { 0.02, 0.02, 0.02, 0.02, 0.02, 0.02, 0.02, 0.12, 0.38, 0.6, 0.82, 0.95, 0.97, 0.97, 0.97, 0.97 };
        List<EyeOutput> Blink(Func<int, double> left, Func<int, double> right)
        {
            var s = new EyeStream(new EyeConfig());
            s.Run(60, i => CP(cal, 0.97), i => CP(cal, 0.97));
            return s.Run(rise.Length, i => CP(cal, left(i)), i => CP(cal, right(i)));
        }

        // the same rise in both eyes: both reopen on the same frame, from the reading itself, and follow it
        var same = Blink(i => rise[i], i => rise[i]);
        int open = same.FindIndex(o => o.OpenL > 0);
        Check(same.All(o => o.OpenL == o.OpenR) && same.Take(7).All(o => o.OpenL == 0) && open == 8
              && Enumerable.Range(open, rise.Length - open).All(i => Math.Abs(same[i].OpenL - rise[i]) < 1e-6),
              "a blink of both eyes rising alike: both reopen on the frame the reading rises to 0.38 and show " + F2i(same[open].OpenL)
              + " there, the reading itself every frame after (no rise from 0, no smoothing lag)");

        // the user's left eye: it rises later and sits at 0.45–0.5 for a few frames; swapping the eyes swaps the output exactly
        double[] slow = { 0.02, 0.02, 0.02, 0.02, 0.02, 0.02, 0.02, 0.02, 0.05, 0.36, 0.47, 0.49, 0.5, 0.8, 0.95, 0.97 };
        var a = Blink(i => slow[i], i => rise[i]);
        var b = Blink(i => rise[i], i => slow[i]);
        int slowOpen = a.FindIndex(o => o.OpenL > 0);
        Check(a.Zip(b, (x, y) => x.OpenL == y.OpenR && x.OpenR == y.OpenL).All(v => v),
              "the slower eye left or right: the same output for each, swapped (no eye is treated differently)");
        Check(slowOpen == 9 && Math.Abs(a[slowOpen].OpenL - 0.36) < 1e-6 && a.Skip(9).Select((o, k) => Math.Abs(o.OpenL - slow[9 + k]) < 1e-6).All(v => v),
              "the slower eye reopens when its own reading rises to 0.36 (frame " + slowOpen + "), not once it is over 0.5 (frame 13), and shows 0.47–0.5 as read");

        // no flicker: a shut eye's noise (up to 0.15, under 0.3) does not reopen it; a lid lowered to half and held is shown as it is
        double[] noisy = { 0.02, 0.12, 0.05, 0.15, 0.08, 0.13, 0.04, 0.14, 0.06, 0.1, 0.05, 0.12 };
        var n = new EyeStream(new EyeConfig());
        n.Run(60, i => CP(cal, 0.97), i => CP(cal, 0.97));
        var shut = n.Run(noisy.Length, i => CP(cal, noisy[i]), i => CP(cal, noisy[i]));
        Check(shut.All(o => o.OpenL == 0 && o.OpenR == 0), "a shut eye reading 0.02–0.15 stays shut (it reopens at 0.25 over its lowest and 0.1 over the shut level)");
        var h = new EyeStream(new EyeConfig());
        h.Run(60, i => CP(cal, 0.97), i => CP(cal, 0.97));
        var half = h.Run(30, i => CP(cal, i < 20 ? 0.55 : 0.97), i => CP(cal, i < 20 ? 0.55 : 0.97));
        int hOpen = half.FindIndex(o => o.OpenL > 0);
        Check(half[0].OpenL == 0 && hOpen > 0 && hOpen <= 6 && half.Skip(hOpen).Take(20 - hOpen).All(o => Math.Abs(o.OpenL - 0.55) < 1e-6),
              "a quick half blink (to 0.55, held): shut for the blink minimum, then shown at 0.55 from frame " + hOpen);

        // fused mode keeps the original's eyelid filter (release over 0.5, the opening smoothed from 0)
        var f = new EyeStream(Mode("fused"));
        f.Run(60, i => CP(cal, 0.97), i => CP(cal, 0.97));
        var fo = f.Run(rise.Length, i => CP(cal, rise[i]), i => CP(cal, rise[i]));
        int fOpen = fo.FindIndex(o => o.OpenL > 0);
        Check(fOpen == 9 && fo[fOpen].OpenL < rise[fOpen] - 0.1, "fused mode unchanged: reopens over 0.5 (frame " + fOpen + "), rising from 0 (" + F2i(fo[fOpen].OpenL) + " for a reading of " + F2i(rise[fOpen]) + ")");
    }

    static void EyeLidWinkHold()
    {
        // the user's eyelid and squint calibration (2026-12-14); squint section measured, so a strong squint lifts the openness
        var cal = LidCal();
        double[] open = { 0.991, 0.996 }, closed = { 0.0016, 0.0024 }, quarter = { 0.259, 0.255 }, halfR = { 0.538, 0.498 }, three = { 0.780, 0.761 }, squintOpen = { 0.647, 0.637 };
        for (int e = 0; e < 2; e++)
        {
            var d = cal.Eyes[e];
            d.OpenRef = open[e]; d.ClosedRef = closed[e]; d.QuarterRef = quarter[e]; d.HalfRef = halfR[e]; d.ThreeQuarterRef = three[e];
            d.SquintOpen = squintOpen[e]; d.SquintMax = 1.0;
        }
        cal.BlinkOtherOpen = 0.659; cal.WinkOtherOpen = 0.623;
        EyePred P(int e, double raw, double squint = 0) => cal.Apply(e, SR(raw, squint));

        // a left wink held 1 s, then the head tilts toward it: the closed eye's reading drifts up to 0.55 with a strong squint
        double Drift(int i) => Math.Min(0.55, i * 0.55 / 30);
        var tilted = P(0, 0.55, 1.0);
        var s = new EyeStream(new EyeConfig());
        s.Run(60, i => P(0, 0.99), i => P(1, 0.99));
        var close = s.Run(64, i => P(0, i < 3 ? 0.6 - 0.25 * i : 0.0, 1.0), i => P(1, 0.99));
        var drift = s.Run(90, i => P(0, Drift(i), 1.0), i => P(1, 0.98));
        var opened = s.Run(10, i => P(0, 0.97), i => P(1, 0.98));
        int back = opened.FindIndex(o => o.OpenL > 0.9);
        Check(tilted.Floored && tilted.Open >= EyeCalibration.SquintFloorMin && close.Skip(3).Concat(drift).All(o => o.OpenL == 0) && close.Concat(drift).Concat(opened).All(o => o.OpenR > 0.9),
              "a held left wink whose reading drifts up to 0.55 with a strong squint (lifted to " + F2i(tilted.Open) + " by the squint floor) stays shut; the right eye stays open");
        Check(back >= 0 && back <= 3, "the winking eye opening (0.97) is shown open " + back + " frames later");

        // a closed eye that opens to two-thirds (0.7 read, 0.67 calibrated, no squint) opens after the hold's 3 frames
        var t = new EyeStream(new EyeConfig());
        t.Run(60, i => P(0, 0.99), i => P(1, 0.99));
        t.Run(64, i => P(0, 0.0), i => P(1, 0.99));
        var part = t.Run(10, i => P(0, 0.7), i => P(1, 0.98));
        Check(part.Take(2).All(o => o.OpenL == 0) && part.Skip(2).All(o => o.OpenL > 0.6), "a winking eye opening to two-thirds (0.7 read) shows open on the 3rd frame, not at once");

        // a wink that becomes a squint of both eyes: no longer a wink, the eye opens with the other
        var q = new EyeStream(new EyeConfig());
        q.Run(60, i => P(0, 0.99), i => P(1, 0.99));
        q.Run(64, i => P(0, 0.0), i => P(1, 0.99));
        var both = q.Run(10, i => P(0, 0.58, 1.0), i => P(1, 0.6, 1.0));
        Check(both.Skip(3).All(o => o.OpenL >= 0.55 && o.OpenR >= 0.55), "a wink turning into a squint of both eyes (both reading about 0.6): the winking eye opens too (" + F2i(both.Last().OpenL) + ")");

        // a natural blink is not a wink: both eyes reopen as read
        var b = new EyeStream(new EyeConfig());
        b.Run(60, i => P(0, 0.99), i => P(1, 0.99));
        var blink = b.Run(20, i => P(0, i < 6 ? 0.0 : 0.6), i => P(1, i < 6 ? 0.0 : 0.6));
        Check(blink.Skip(8).All(o => o.OpenL > 0.5 && o.OpenR > 0.5), "a blink of both eyes reopens as read, no wink hold");
    }

    static void EyeLidManualPoints()
    {
        var cal = new EyeCalibration();
        var l = cal.Eyes[0]; l.ClosedRef = 0.05; l.OpenRef = 0.9; l.HalfRef = 0.6; l.WideNeutral = 0.1; l.WideMax = 0.8;
        var r = cal.Eyes[1]; r.ClosedRef = 0.02; r.OpenRef = 0.95;
        double offMid = cal.Apply(0, SR(0.6)).Open, offWide = cal.Apply(0, SR(1, wide: 0.45)).Wide;
        Check(!cal.Manual.Enabled && Math.Abs(offMid - 0.5) < 1e-6 && Math.Abs(offWide - 0.5) < 1e-6, "manual points off by default: the measured curve (half point 0.6 reads 0.5) and wide range");

        // on for the first time: the model defaults, so nothing changes until a handle moves
        cal.SetManual(true);
        var p0 = cal.ManualPoints(0);
        Check(p0.Closed == 0.05 && p0.Open == 0.9 && p0.WideStart == 0.1 && p0.WideFull == 0.8 && cal.ManualPoints(1).WideFull == 1.0,
              "switched on the first time: the handles start at the model defaults (closed, open, wide neutral, wide most; 1 where not measured)");
        cal.MoveManual(0, EyeCalibration.LidHandle.Closed, 0.2); cal.MoveManual(0, EyeCalibration.LidHandle.Open, 0.7);
        cal.MoveManual(0, EyeCalibration.LidHandle.WideStart, 0.3); cal.MoveManual(0, EyeCalibration.LidHandle.WideFull, 0.5);
        Check(Math.Abs(cal.Apply(0, SR(0.45)).Open - 0.5) < 1e-6 && cal.Apply(0, SR(0.1)).Open == 0 && cal.Apply(0, SR(0.8)).Open == 1
              && Math.Abs(cal.Apply(0, SR(1, wide: 0.4)).Wide - 0.5) < 1e-6 && cal.Apply(0, SR(1, wide: 0.2)).Wide == 0 && cal.Apply(0, SR(1, wide: 0.9)).Wide == 1,
              "on: openness a straight line from the closed point (0.2) to the open point (0.7), clamped 0..1, the half point not used; wide 0 at its start, 1 at full");
        cal.MoveManual(0, EyeCalibration.LidHandle.Closed, 0.95);
        Check(Math.Abs(cal.Manual.Eyes[0].Closed - (0.7 - EyeCalibration.ManualMinGap)) < 1e-9, "the closed point cannot pass the open point (kept 0.05 under it)");
        cal.MoveManual(0, EyeCalibration.LidHandle.Closed, 0.2);

        // off: the model defaults again; on again: the user's points back
        cal.SetManual(false);
        bool offAgain = Math.Abs(cal.Apply(0, SR(0.6)).Open - offMid) < 1e-12 && Math.Abs(cal.Apply(0, SR(1, wide: 0.45)).Wide - offWide) < 1e-12;
        cal.SetManual(true);
        var back = cal.Manual.Eyes[0];
        Check(offAgain && back.Closed == 0.2 && back.Open == 0.7 && back.WideStart == 0.3 && back.WideFull == 0.5 && Math.Abs(cal.Apply(0, SR(0.45)).Open - 0.5) < 1e-6,
              "off: the measured calibration again; on again: the user's points come back (0.2, 0.7, 0.3, 0.5)");

        // linked: dragging one eye moves the other's same handle by as much, within its own limits
        cal.Manual.Link = true;
        double rOpen = cal.Manual.Eyes[1].Open, rClosed = cal.Manual.Eyes[1].Closed;
        cal.MoveManual(0, EyeCalibration.LidHandle.Open, 0.6);
        cal.MoveManual(1, EyeCalibration.LidHandle.Closed, rClosed + 0.04);
        Check(Math.Abs(cal.Manual.Eyes[1].Open - (rOpen - 0.1)) < 1e-9 && Math.Abs(cal.Manual.Eyes[0].Open - 0.6) < 1e-9 && Math.Abs(cal.Manual.Eyes[0].Closed - 0.24) < 1e-9,
              "linked: the left open point down 0.1 takes the right one down 0.1; the right closed point up 0.04 takes the left one up 0.04");
        cal.MoveManual(1, EyeCalibration.LidHandle.WideFull, 1.5);
        Check(cal.Manual.Eyes[1].WideFull == 1.0 && cal.Manual.Eyes[0].WideFull <= 1.0, "a handle stays within 0..1, linked or not");

        // reset: the model defaults copied into the handles (still on)
        cal.Manual.Link = false;
        cal.ResetManual();
        Check(cal.Manual.Enabled && cal.Manual.Eyes[0].Closed == 0.05 && cal.Manual.Eyes[0].Open == 0.9 && cal.Manual.Eyes[1].Open == 0.95 && cal.Manual.Eyes[0].WideFull == 0.8,
              "Reset to model defaults: both eyes' handles back to the measured values");

        // calibration.json: kept through a save, a reload, a section and a quick calibration; unknown keys survive
        cal.MoveManual(1, EyeCalibration.LidHandle.Open, 0.8);
        cal.SetManual(false);
        string dir = Path.Combine(sandbox, "eye-lid-manual"); Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "calibration.json");
        cal.Save(path);
        string text = File.ReadAllText(path);
        File.WriteAllText(path, text.Replace("\"link\": false", "\"link\": false, \"future_key\": 3").TrimEnd().TrimEnd('}') + ",\n  \"x_top\": {\"k\": \"v\"}\n}");
        var loaded = EyeCalibration.Load(path);
        loaded.MarkDone("lids", DateTime.Now);
        loaded.Eyes[0].OpenRef = 0.93; // a section measured the eyes again
        var fit = new EyeCalibration(); fit.Eyes[0].OpenRef = 0.8; loaded.TakeQuick(fit);
        loaded.Save(path);
        var again = EyeCalibration.Load(path);
        string saved = File.ReadAllText(path);
        Check(!again.Manual.Enabled && !again.Manual.Link && again.Manual.Eyes[1].Open == 0.8 && again.Manual.Eyes[0].Closed == 0.05
              && saved.Contains("\"future_key\": 3") && saved.Contains("\"x_top\"") && saved.Contains("\"enabled\": false"),
              "calibration.json \"manual\": saved off with the user's points, through a section and a quick calibration and back; unknown keys kept");
        again.SetManual(true);
        Check(Math.Abs(again.Apply(1, SR(0.41)).Open - 0.5) < 1e-6 && again.Clone().Manual.Eyes[1].Open == 0.8 && !ReferenceEquals(again.Clone().Manual.Eyes[1], again.Manual.Eyes[1]),
              "switched on after loading: the saved points in use (right 0.02..0.8); a clone carries its own copy for the engine");
        File.WriteAllText(path, "{\"left\": {\"open_ref\": 0.9}, \"manual\": {\"enabled\": true, \"left\": {\"closed\": 0.8, \"open\": 0.3, \"wide_start\": 0, \"wide_full\": 1}}}");
        var bad = EyeCalibration.Load(path);
        Check(bad.Manual.Enabled && bad.Manual.Eyes[0] == null && Math.Abs(bad.Apply(0, SR(0.45)).Open - 0.5) < 1e-6,
              "a hand-edited point out of order (closed over open) is ignored: that eye keeps the measured calibration");
    }

    /// <summary>A model reading both eyes at a yaw and openness the test sets.</summary>
    sealed class SetModel : IEyeModel
    {
        public volatile float Yaw = 6, Open = 0.5f;
        public bool Ready => true;
        public int Size => 112;
        public EyeInputSpec Input => EyeInputSpec.WholeFrame(112);
        public float GazeScaleDeg => 20;
        public double GazeErrDeg => 1;
        public EyeRaw[] Predict(GrayFrame left, GrayFrame right, EyeSlipOffset offsetL = default, EyeSlipOffset offsetR = default)
        {
            EyeRaw E(GrayFrame f) => f == null ? default : new EyeRaw { Present = true, YawDeg = Yaw, PitchDeg = 0, LogVar = -5, Open = Open };
            return new[] { E(left), E(right) };
        }
    }

    /// <summary>Manual eyelid points handed to a running engine: the output follows them at once, nothing else restarts.</summary>
    static void EyeLidManualLive()
    {
        var l = new FakeFrames(); var r = new FakeFrames();
        var model = new SetModel();
        var sink = new CaptureSink();
        var cal = new EyeCalibration();
        using (var engine = new EyeEngine(new EyeConfig { PairWaitMs = 5 }, model, l, r, cal, new IEyeSink[] { sink }))
        {
            engine.Start();
            EyeOutput Frames(int n) { for (int i = 0; i < n; i++) { l.Push(); Thread.Sleep(1); r.Push(); Thread.Sleep(12); } Thread.Sleep(60); lock (sink.Got) return sink.Got.Last(); }
            var settled = Frames(40);
            var inUse = engine.Calibration;
            inUse.Eyes[0].OpenRef = 0.97; // stands for what AutoLids learned (it moves open_ref of the calibration in use, in place)
            var autoLids = typeof(EyeEngine).GetField("autoLids", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(engine);
            var points = new EyeCalibration();
            points.SetManual(true);
            points.MoveManual(0, EyeCalibration.LidHandle.Open, 0.6); points.MoveManual(1, EyeCalibration.LidHandle.Open, 0.6);
            model.Yaw = 12; // a 6° step the gaze filter smooths
            engine.SetManualLids(points.Manual);
            points.MoveManual(0, EyeCalibration.LidHandle.Open, 0.9); // the engine has its own copy
            var first = Frames(1);
            var later = Frames(20);
            var learnedBy = (EyeCalibration)autoLids.GetType().GetField("Calibration").GetValue(autoLids);
            Check(Math.Abs(settled.OpenL - 0.5) < 0.01 && first.LeftYaw < 11.5 && first.LeftYaw > 6 && first.OpenL > 0.55
                  && Math.Abs(later.OpenL - 0.5 / 0.6) < 0.02 && Math.Abs(later.OpenR - 0.5 / 0.6) < 0.02,
                  "manual points handed to the running engine: the eyelids follow them (0.50 → " + F2i(later.OpenL) + "), the gaze filter keeps smoothing a 6° step (first frame "
                  + F1(first.LeftYaw) + "°, not 12°)");
            Check(ReferenceEquals(engine.Calibration, inUse) && ReferenceEquals(learnedBy, inUse) && inUse.Eyes[0].OpenRef == 0.97 && inUse.Manual.Eyes[0].Open == 0.6,
                  "the calibration in use and what AutoLids learned in it stay (open_ref 0.97 kept); only the points changed");
            // a whole new calibration still restarts the gaze filters (Sections, quick calibration)
            model.Yaw = 18;
            engine.Calibration = inUse.Clone();
            var restarted = Frames(1);
            Check(Math.Abs(restarted.LeftYaw - 18) < 0.5, "a new calibration (a section) still restarts the gaze filter: " + F1(restarted.LeftYaw) + "° at once");
            engine.Stop();
        }
    }

    /// <summary>The Eye page's eyelid response: its switches, keyboard moves and Reset saved in the type's calibration.json, the rest of the file kept.</summary>
    static void EyeLidRangesView()
    {
        EnsureWpfApp();
        var rig = new EyeHostRig("eye-lid-ranges") { TypeKey = "DreamAir" };
        var host = rig.Make();
        string path = EyeModels.CalibrationPath(host.TypeDir);
        var start = new EyeCalibration();
        start.Eyes[0].ClosedRef = 0.05; start.Eyes[0].OpenRef = 0.9; start.Eyes[1].ClosedRef = 0.02; start.Eyes[1].OpenRef = 0.95; start.Eyes[1].WideMax = 0.7;
        start.MarkDone("lids", new DateTime(2026, 12, 12, 17, 53, 52));
        start.Save(path);
        File.WriteAllText(path, File.ReadAllText(path).TrimEnd().TrimEnd('}') + ",\n  \"from_python\": 1\n}");
        var view = new EyeLidRanges(host);
        var source = new HwndSource(new HwndSourceParameters("EyeLidRanges test") { Width = 600, Height = 400 }) { RootVisual = view };
        try
        {
            var manual = (CheckBox)view.FindName("ManualSwitch"); var link = (CheckBox)view.FindName("LinkSwitch");
            var left = (EyeLidTrack)view.FindName("LeftTrack"); var right = (EyeLidTrack)view.FindName("RightTrack");
            void Click(ButtonBase b) { if (b is CheckBox c) c.IsChecked = c.IsChecked != true; b.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)); }
            void Key(UIElement e, Key k) => e.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, k) { RoutedEvent = Keyboard.KeyDownEvent });
            EyeCalibration Saved() => EyeCalibration.Load(path);
            bool Kept(EyeCalibration c) => c.Done("lids") != null && c.Eyes[0].OpenRef == 0.9 && File.ReadAllText(path).Contains("\"from_python\": 1");

            Check(manual.IsChecked == false && !left.IsEnabled && right.Points.Open == 0.95 && right.Points.WideFull == 0.7,
                  "off at first: the points shown are the calibration's (right open 0.95, wide full 0.7) and cannot be moved");
            Click(manual);
            Check(Saved().Manual.Enabled && left.IsEnabled && Saved().Manual.Eyes[1].Open == 0.95 && Kept(Saved()), "switched on: saved, the handles start at the calibration's points, the rest of the file kept");
            Key(right, System.Windows.Input.Key.Left); Key(right, System.Windows.Input.Key.Left);
            var s1 = Saved();
            Check(Math.Abs(s1.Manual.Eyes[1].Open - 0.93) < 1e-9 && s1.Manual.Eyes[0].Open == 0.9 && Math.Abs(right.Points.Open - 0.93) < 1e-9,
                  "Left arrow twice on the right eye's line: its open point 0.95 → 0.93, saved; the left eye unchanged (not linked)");
            Click(link);
            Key(left, System.Windows.Input.Key.Down); Key(left, System.Windows.Input.Key.Right);
            var s2 = Saved();
            Check(s2.Manual.Link && Math.Abs(s2.Manual.Eyes[0].WideStart - 0.01) < 1e-9 && Math.Abs(s2.Manual.Eyes[1].WideStart - 0.01) < 1e-9,
                  "linked: the left eye's wide start moved by 0.01 moves the right eye's too");
            Click(manual);
            var s3 = Saved();
            Check(!s3.Manual.Enabled && Math.Abs(s3.Manual.Eyes[1].Open - 0.93) < 1e-9 && right.Points.Open == 0.95 && !right.IsEnabled && Kept(s3),
                  "switched off: the calibration's points shown again, the user's kept in the file");
            Click(manual);
            Check(Math.Abs(right.Points.Open - 0.93) < 1e-9 && Saved().Manual.Enabled, "on again: the user's points back on the line");
            Click((Button)view.FindName("ResetButton"));
            var s4 = Saved();
            Check(s4.Manual.Enabled && s4.Manual.Eyes[1].Open == 0.95 && s4.Manual.Eyes[0].WideStart == 0 && right.Points.Open == 0.95 && Kept(s4),
                  "Reset to model defaults: the calibration's points saved as the user's");
        }
        finally { view.Stop(); source.Dispose(); host.Dispose(); }
    }
}
