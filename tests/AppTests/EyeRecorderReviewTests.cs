using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using DreamAirEye.Backend;
using DreamAirEye.Eye;
using DreamAirEye.Overlay;
using DreamAirEye.Views;

// Regression tests for the recording's review: one keystroke one action, the keys at breaks, a pause latched when accepted, a
// trainer that holds labels.csv, cameras that stop, top-ups by category, the prompt check by attempt, shutdown.
static partial class Program
{
    sealed class KeysWindow : Window, IEyeKeysWindow { public bool DialogOpen => false; }

    static void EyeReviewKeys()
    {
        var rec = RunnerRecording("enter");
        var d = new Driver(rec);
        d.Until(p => rec.Waiting);
        IEyeScript up = rec;
        var presses = new List<HeadsetOverlays.CalAction>();
        EyeWindowKeys.Watch(() => up, a => { presses.Add(a); if (a == HeadsetOverlays.CalAction.Confirm) rec.Continue(); else rec.Back(); });
        int stopped = 0;
        var stop = new Button { Content = "Stop" };
        stop.Click += (s, e) => stopped++;
        var box = new TextBox();
        var panel = new StackPanel(); panel.Children.Add(stop); panel.Children.Add(box);
        var window = new KeysWindow { Content = panel, Left = -10000, Top = -10000, Width = 200, Height = 100, ShowInTaskbar = false, ShowActivated = false };
        var other = new Window { Content = new Button(), Left = -10000, Top = -10000, Width = 100, Height = 100, ShowInTaskbar = false, ShowActivated = false };
        window.Show(); other.Show();
        try
        {
            // as WPF delivers a key: the preview first, the key itself only if nothing took the preview
            bool Press(UIElement at, Key key)
            {
                var preview = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(at), 0, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
                at.RaiseEvent(preview);
                if (!preview.Handled) at.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(at), 0, key) { RoutedEvent = Keyboard.KeyDownEvent });
                return preview.Handled;
            }
            stop.Focus();
            Press(stop, Key.Enter);
            d.Tick();
            Check(stopped == 0 && presses.SequenceEqual(new[] { HeadsetOverlays.CalAction.Confirm }) && !rec.Waiting && !rec.Paused,
                  "Enter with the Stop button focused continues the recording and never presses Stop (stop pressed " + stopped + " times)");
            Press(stop, Key.Back);
            Check(stopped == 0 && rec.Paused && presses.Count == 2, "Backspace there is one back");
            Check(!Press(box, Key.Back) && !Press(box, Key.Enter) && presses.Count == 2, "a text box keeps its own keys");
            var button = (Button)other.Content;
            Check(!Press(button, Key.Enter) && !Press(button, Key.Back) && !Press(button, Key.Escape) && presses.Count == 2,
                  "another window of the app (the pupil marker) keeps Enter, Backspace and Esc");
            up = null;
            Press(stop, Key.Enter);
            Check(stopped == 1 && presses.Count == 2, "with no script up, Enter is the button's as usual");
        }
        finally { EyeWindowKeys.Watch(null, null); window.Close(); other.Close(); rec.End(true, "test over"); }

        // outside the app's windows (the keyboard hook)
        IntPtr game = (IntPtr)11, editor = (IntPtr)12;
        Check(EyeScriptRun.KeyCounts(true, double.NaN, 100000, false, game, game) && !EyeScriptRun.KeyCounts(true, double.NaN, 100000, false, editor, game),
              "at a scheduled break the window in front when it began keeps its keys however long it lasts, another one's do not count");
        Check(EyeScriptRun.KeyCounts(false, double.NaN, 100, false, editor, game) && EyeScriptRun.KeyCounts(true, 100, 104.9, false, editor, game)
              && !EyeScriptRun.KeyCounts(true, 100, 105, false, game, game) && EyeScriptRun.KeyCounts(true, 100, 500, true, editor, game),
              "during prompts they count; 5 s into the user's own pause only with the app in front");
        Check(new[] { "Esc", "Y on a left Touch", "menu on a Vive wand", "Backspace" }.All(EyeProtocol.PauseLine.Contains), "the pause line names every way: " + EyeProtocol.PauseLine);
    }

    static void EyeReviewBack()
    {
        // quick presses
        var rec = RunnerRecording("quick");
        var d = new Driver(rec);
        d.Until(p => p.HasDot);
        rec.Back();
        d.For(0.5);
        Check(rec.Back() && rec.Paused, "a second back within a second of the pause is taken and ignored");
        d.For(0.6);
        Check(!rec.Back(), "a second or more into the pause, back ends the recording");
        rec.End(true, "stopped in the headset");

        // pressed in the last prompt of a part, the display's next tick only after the boundary
        var rec2 = RunnerRecording("latch");
        var d2 = new Driver(rec2);
        d2.Until(p => p.HasDot);
        d2.Until(p => p.Status.EndsWith("prompt 2 of 2"));
        d2.For(0.5);
        rec2.Back();
        d2.T += 5;
        var p = d2.Tick();
        Check(rec2.Paused && p.Status == "Category 1 of 2 · Squint · prompt 2 of 2" && p.Text.Contains("start of Squint"), "the pause is of the prompt it was pressed in: " + p.Status);
        rec2.Continue(); d2.Tick(); rec2.Continue(); d2.Finish();
        rec2.End(false, null);
        Check(Clean(rec2.Folder, 3, 4), "and nothing of the abandoned attempt is kept");

        // pressed before the script was seen to be done
        var rec3 = RunnerRecording("done");
        var d3 = new Driver(rec3);
        d3.Until(x => x.Text == "Done!");
        d3.T += 10;
        rec3.Back();
        var late = d3.Tick();
        Check(!late.Done && rec3.Paused, "a back accepted before the final done wins");
        rec3.Continue(); d3.Tick(); rec3.Continue(); d3.Finish();
        Check(d3.P.Done && rec3.Back() && !rec3.Paused, "one after the end is ignored");
        rec3.End(false, null);

        // one part: just its name
        var one = RunnerScript().Take(3).ToList();
        var rec4 = RunnerRecording("one", one);
        var d4 = new Driver(rec4);
        d4.Until(x => x.HasDot);
        Check(d4.P.Status == "Squint · prompt 1 of 2", "a one-part recording names the category without a count: " + d4.P.Status);
        rec4.End(true, null);
    }

    static void EyeReviewLockedLabels()
    {
        var rec = RunnerRecording("locked");
        var d = new Driver(rec);
        d.Until(p => p.HasDot);
        rec.Back(); d.Tick(); rec.Continue(); d.Finish();
        // a trainer reading along: shares reading and writing, not deleting (so the file cannot be replaced)
        var held = new FileStream(Path.Combine(rec.Folder, "labels.csv"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var letGo = new Thread(() => { Thread.Sleep(1500); held.Dispose(); });
        letGo.Start();
        string folder = null; rec.Finished += (f, m) => folder = f;
        var clock = Stopwatch.StartNew();
        rec.End(false, null);
        letGo.Join();
        Check(folder == rec.Folder && clock.ElapsedMilliseconds >= 1000 && Clean(rec.Folder, 2, 4), "labels.csv held open by another program is replaced once it lets go (" + clock.ElapsedMilliseconds + " ms)");

        string py = EyePython();
        if (py == null) { Console.WriteLine("  SKIP no Python venv (set DAE_EYE_PYTHON)"); return; }
        var open = RunnerRecording("still-recording");
        var d2 = new Driver(open, EyeTestJpegs()[0]);
        d2.Until(p => p.HasDot);
        d2.For(0.5);
        File.WriteAllText(Path.Combine(open.Folder, "meta.json"), "{\"ended\": \"now\", \"aborted\": true}");
        open.End(true, null); // closes the writer; the folder is made again below as a recording without an end
        Directory.CreateDirectory(open.Folder);
        File.WriteAllText(Path.Combine(open.Folder, "labels.csv"), "frame_id,eye\r\n");
        string json = Path.Combine(sandbox, "eye-incomplete.json");
        using (new FileStream(Path.Combine(open.Folder, "labels.csv"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            RunEyePython(py, @"
import json, sys
from dae_eye import data
s = data.Session(sys.argv[1])
json.dump({'rows': len(s.rows), 'complete': bool(s.complete)}, open(sys.argv[2], 'w'))
", open.Folder, json);
        var g = ReadJson(json);
        Check(Dbl(g["rows"]) == 0 && !(bool)g["complete"], "the trainer never opens labels.csv of an incomplete recording (here it could not have)");
    }

    static void EyeReviewStalledDisk()
    {
        var rec = RunnerRecording("stalled");
        var d = new Driver(rec);
        d.Until(p => p.HasDot);
        var writer = (EyeSessionWriter)typeof(EyeScriptRun).GetField("writer", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(rec);
        object gate = typeof(EyeSessionWriter).GetField("pictured", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(writer);
        writer.CloseWaitMs = 300;
        string folder = null, said = null; rec.Finished += (f, m) => { folder = f; said = m; };
        lock (gate) // the writer's thread waits here with rows not yet on disk
        {
            d.Finish();
            rec.End(false, null);
        }
        var meta = ReadJson(Path.Combine(rec.Folder, "meta.json"));
        Check(folder == rec.Folder && (bool)meta["aborted"] && !EyeRecordings.Complete(rec.Folder) && said.Contains("could not be finished"),
              "a disk that does not take the last pictures: the recording is kept but marked unusable, not published as whole");
        writer.CloseWaitMs = 10000;
        Check(writer.Close() == null, "the writer finishes and closes its files by itself once the disk answers");
    }

    static void EyeReviewCameras()
    {
        // one camera gone for the whole second part: that category is left out, the first kept
        var rec = RunnerRecording("one-eye");
        var d = new Driver(rec);
        d.Until(p => p.HasDot);
        d.Until(p => rec.Waiting);
        d.Eyes = e => e == 0;
        rec.Continue(); d.Finish();
        string said = null; rec.Finished += (f, m) => said = m;
        rec.End(false, null);
        var run = ReadRun(rec.Folder);
        Check(said.EndsWith("No pictures from both eyes for Wide, so it was left out.") && EyeRecordings.CategoriesIn(rec.Folder).SequenceEqual(new[] { EyeCategories.Squint })
              && run.Rows.All(r => r[6] == "1" || r[6] == "2") && !(bool)run.Meta["aborted"] && run.Steps.Count(Gone) == 3,
              "a category one camera never saw is left out and said so; only the others are advertised: " + said);

        // no category with both
        var rec2 = RunnerRecording("no-eyes");
        var d2 = new Driver(rec2);
        d2.Tick();
        d2.Eyes = e => e == 0;
        d2.Finish();
        string said2 = null, left = "unset"; rec2.Finished += (f, m) => { left = f; said2 = m; };
        rec2.End(false, null);
        Check(left == null && !Directory.Exists(rec2.Folder) && said2.StartsWith("No pictures from both eyes"), "nothing usable: not kept: " + said2);

        // the cameras stop during a long prompt
        var steps = RunnerScript();
        steps[1].Duration = 20;
        var cues = new FakeCues();
        var rec3 = RunnerRecording("stall", steps, cues: cues);
        var d3 = new Driver(rec3);
        d3.Until(p => p.HasDot);
        d3.Eyes = e => e == 0;
        d3.For(2.5);
        Check(!rec3.Paused, "a camera silent for a moment changes nothing");
        d3.For(1);
        Check(rec3.Paused && d3.P.Text.StartsWith("The eye cameras stopped. Paused\n") && cues.Log.Any(l => l.What == "say:The eye cameras stopped. Paused.") && rec3.Progress.Contains("The eye cameras stopped."),
              "after 3 s the recording pauses by itself and says why");
        d3.Eyes = e => true;
        rec3.Continue(); d3.Tick(); rec3.Continue(); d3.Finish();
        rec3.End(false, null);
        Check(!rec3.Paused && Clean(rec3.Folder, 2, 4), "and continues from the part's start once they are back");
    }

    static void EyeReviewTopupAndWide()
    {
        var rc = new EyeRecorderSettings();
        var t = EyeProtocol.BuildTopup(rc, new[] { "grid", "squint", "wide" }, new Random(9));
        var blocks = t.Where(s => s.Category != null && !s.Wait).Select(s => s.Category).Distinct().ToList();
        bool each = blocks.Skip(1).All(c => { int at = t.FindIndex(s => s.Category == c && !s.Wait); return t[at - 1].Wait && t[at - 1].Phase == "break" && t[at - 1].Category == c; });
        Check(blocks.SequenceEqual(new[] { EyeCategories.GazeMap, EyeCategories.Following, EyeCategories.Relaxed, EyeCategories.Squint, EyeCategories.Wide })
              && each && t.Count(s => s.Wait) == blocks.Count && t.Where(s => !s.Wait && s.Phase != "done").All(s => s.Category != null) && !t.Any(s => s.Phase == "grid_check"),
              "a top-up is its categories in order, each with its own break to restart from, and no trailing check dots: " + string.Join(", ", blocks));
        var rec = RunnerRecording("topup-status", t);
        var d = new Driver(rec);
        d.Until(p => p.HasDot);
        Check(d.P.Status.StartsWith("Category 1 of 5 · Dots across the screen · prompt 1 of "), "its status counts categories: " + d.P.Status);
        rec.End(true, null);

        var wide = EyeCategories.Steps(EyeCategories.Wide, rc, new Random(2));
        Check(wide[0].Phase == "open_relaxed" && wide[0].Category == EyeCategories.Wide && wide[0].Target.Value == (0.0, 0.0) && wide.Count(s => s.Phase == "open_relaxed") == 1
              && t.First(s => s.Category == EyeCategories.Wide && !s.Wait).Phase == "open_relaxed",
              "Wide begins with a relaxed hold at the centre, in the category itself, also in a top-up and the short session");
        using (var check = new EyePromptCheck(null, PromptFake))
        {
            var hold = PromptStep("eyelid", "open_relaxed");
            var open = PromptStep("eyelid", "wide"); open.Wide = 1;
            PromptRun(check, hold, 1, 20, 20);
            var same = PromptRun(check, open, 2, 20, 20);
            check.Reset();
            PromptRun(check, hold, 3, 20, 20);
            var again = PromptRun(check, open, 4, 20, 20);
            Check(same.Verdict == EyePromptVerdict.Missed && again.Verdict == EyePromptVerdict.Missed, "that one hold is baseline enough, also after a restart: not widening is missed");
        }
    }

    static void EyeReviewCheckerAttempts()
    {
        using (var check = new EyePromptCheck(null, PromptFake))
        {
            var closed = PromptStep("eyelid", "closed", 0, 0);
            var next = PromptStep("eyelid", "closed", 0, 0);
            void Feed(EyeStep step, int index, byte level)
            {
                for (int k = 0; k < 10; k++)
                    for (int eye = 0; eye < 2; eye++) { check.Offer(eye, PromptFrame(level), step, index, step.Settle + 1 + k * 0.1); PromptJudged.Wait(200); }
            }
            Feed(closed, 1, 20);
            Feed(next, 2, 0); // a late display tick: the next step's frames before this one is judged
            var first = check.Finish(closed, 1);
            Feed(closed, 1, 20); // late frames of a judged attempt
            Check(first.Verdict == EyePromptVerdict.Missed && check.Finish(closed, 1).Verdict == EyePromptVerdict.Unknown && check.Finish(next, 2).Verdict == EyePromptVerdict.Done,
                  "each attempt keeps its own evidence until it is judged; frames for a judged one count for nothing");
        }
    }

    static void EyeReviewHeldOut()
    {
        string py = EyePython();
        if (py == null) { Console.WriteLine("  SKIP no Python venv (set DAE_EYE_PYTHON)"); return; }
        string json = Path.Combine(sandbox, "eye-held-out.json");
        RunEyePython(py, @"
import json, sys
from dae_eye.train import held_out_steps, keep_no_eye_in_training
def rows(pairs): return [{'step_index': str(i), 'phase': p} for i, p in pairs]
grid = [(i, 'grid') for i in range(6)]
import numpy as np
def part(phases): return (np.arange(len(phases)), np.array([[p] for p in phases]))
def moved(train, held):
    tr, va = keep_no_eye_in_training(train, held, 0, 9)
    return {'train': [int(x) for p in tr for x in p[1][:, 0]], 'held': [int(x) for x in va[1][:, 0]], 'images': [int(x) for x in va[0]]}
json.dump({'one': sorted(held_out_steps(rows(grid + [(7, 'no_eye')]))), 'three': sorted(held_out_steps(rows([(10, 'no_eye'), (11, 'no_eye'), (12, 'no_eye')]))),
    'only': moved([part([1, 2])], part([3, 9, 4, 9])), 'also': moved([part([1, 9])], part([3, 9]))}, open(sys.argv[1], 'w'))
", json);
        var g = ReadJson(json);
        Check(!((object[])g["one"]).Select(o => (int)Dbl(o)).Contains(7) && ((object[])g["three"]).Select(o => (int)Dbl(o)).SequenceEqual(new[] { 12 }),
              "a recording's only headset-off prompt (step 7, which the step number alone would hold out) stays in training; of three, the third is held out");
        string Parts(string key)
        {
            var m = (Dictionary<string, object>)g[key];
            return string.Join("/", new[] { "train", "held", "images" }.Select(k => string.Join(",", ((object[])m[k]).Select(o => (int)Dbl(o)))));
        }
        Check(Parts("only") == "1,2,9,9/3,4/0,2", "the only recording with the headset off held out: its no-eye frames alone move to training: " + Parts("only"));
        Check(Parts("also") == "1,9/3,9/0,1", "another training recording has them: the split is as it was: " + Parts("also"));
    }

    static void EyeReviewRecalibrationRows()
    {
        var rc = new EyeRecorderSettings();
        var steps = EyeSections.Steps(EyeSections.Relaxed, rc);
        int own = steps.Count;
        var wide = EyeProtocol.WideBaseline(rc); wide.Category = EyeCategories.Wide;
        steps.Add(wide);
        string folder = Path.Combine(sandbox, "eye-recal-rows", "2026-12-13_10-00-00");
        WriteSectionRecording(folder, EyeSections.Relaxed, false, steps, (ph, e) => 0.9);
        Func<GrayFrame, GrayFrame, EyeRaw[]> predict = (l, r) => new[] { SR(0.9), SR(0.9) };
        var rows = EyeRecalibration.Samples(folder, predict, default, EyeCategories.Relaxed);
        Check(rows.Any(x => x.Phase == "open_relaxed") && rows.All(x => x.Step < own)
              && EyeRecalibration.Samples(folder, predict, default, EyeCategories.Wide).All(x => x.Step == own),
              "rows are chosen by the step's recorded category: Wide's relaxed hold is not among Relaxed's");
        File.WriteAllText(Path.Combine(folder, "meta.json"), "{\"ended\": \"then\", \"steps\": []}");
        Check(EyeRecalibration.Samples(folder, predict, default, EyeCategories.Relaxed).Any(x => x.Step == own), "a recording without categories goes by the phase");
    }

    static void EyeReviewWideDotWriterAndCheck()
    {
        using (var check = new EyePromptCheck(null, PromptFake))
        {
            var hold = PromptStep("eyelid", "open_relaxed");
            var near = PromptStep("eyelid", "open_relaxed"); near.Target = (0.0, -12.0);
            var low = PromptStep("eyelid", "wide"); low.Wide = 1; low.Target = (0.0, -20.0);
            PromptRun(check, hold, 1, 20, 20);
            PromptRun(check, near, 2, 20, 20);
            Check(PromptRun(check, low, 3, 20, 20).Verdict == EyePromptVerdict.Unknown, "widening at the low dot is not judged, even with a relaxed hold near it");
        }

        var writer = new EyeSessionWriter(Path.Combine(sandbox, "eye-writer-coverage"));
        var jpeg = new byte[] { 0xFF, 0xD8, 1, 0xFF, 0xD9 };
        writer.Put(0, jpeg, new EyeSessionRow { StepIndex = 1 });
        writer.Put(1, jpeg, new EyeSessionRow { StepIndex = 1, Settle = true });
        writer.Put(1, jpeg, new EyeSessionRow { StepIndex = 2 });
        writer.Close();
        Check(writer.Pictured(1) == 1 && writer.Pictured(2) == 2 && writer.Pictured(3) == 0, "coverage is what the writer wrote after the settle, per step and eye");

        var sec = new EyeSection("check_all", new EyeRecorderSettings(), new FakeCues(), null, 64, null, null, EyeChecks.StepsAll(new EyeRecorderSettings()), "Check everything");
        var d = new Driver(sec);
        d.Until(p => p.HasDot);
        sec.Back();
        var paused = d.Tick();
        Check(paused.Text.Contains("start of the whole check"), "Check everything has one start pause, and says so: " + paused.Text);
        sec.End(true, null);
    }

    sealed class LastStep : IEyeScript
    {
        public Action During;
        public readonly ManualResetEventSlim Ended = new ManualResetEventSlim();
        public bool Aborted;
        public string Name => "Recording";
        public string Progress => "";
        public bool Waiting => false;
        public void Continue() { }
        public bool Back() => false;
        public double PausedSince => double.NaN;
        public EyePrompt Advance(double now) { During?.Invoke(); return new EyePrompt { Done = true }; }
        public (double Yaw, double Pitch, double DistM)? DotAt(double now) => null;
        public void End(bool aborted, string reason) { Aborted = aborted; Ended.Set(); }
    }

    static object OverlaysField(HeadsetOverlays o, string name) => typeof(HeadsetOverlays).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance).GetValue(o);

    static void EyeReviewFinalStop()
    {
        var model = new AppModel(Dispatcher.CurrentDispatcher);
        var overlays = new HeadsetOverlays(model);
        var worker = (Dispatcher)OverlaysField(overlays, "worker");
        var field = typeof(HeadsetOverlays).GetField("eyeScript", BindingFlags.NonPublic | BindingFlags.Instance);
        var tick = typeof(HeadsetOverlays).GetMethod("StepEyeSession", BindingFlags.NonPublic | BindingFlags.Instance);
        LastStep Run(bool stop)
        {
            var s = new LastStep { During = stop ? () => overlays.StopScript("stopped in the app") : (Action)null };
            worker.Invoke(new Action(() => { field.SetValue(overlays, s); tick.Invoke(overlays, new object[] { null }); }));
            s.Ended.Wait(5000);
            return s;
        }
        var stopped = Run(true); var finished = Run(false);
        Check(stopped.Ended.IsSet && stopped.Aborted && finished.Ended.IsSet && !finished.Aborted, "a Stop that arrives while the last step is worked out wins; without one the run is saved");

        // a worker that does not answer: still told to end, so it does once it is free
        var release = new ManualResetEventSlim();
        var busy = new ManualResetEventSlim();
        worker.BeginInvoke(new Action(() => { busy.Set(); release.Wait(); }));
        busy.Wait(); // else Dispose's own calls, of a higher priority, could run first
        var thread = (Thread)OverlaysField(overlays, "thread");
        var running = new LastStep();
        field.SetValue(overlays, running);
        overlays.Dispose();
        bool stuck = thread.IsAlive && !running.Ended.IsSet;
        release.Set();
        Check(stuck && thread.Join(5000) && running.Ended.Wait(5000) && running.Aborted, "closing the app while the overlays' worker is busy still ends the recording and that thread once it is free");
        model.Dispose();
    }

    sealed class SlowEnd : IEyeScript
    {
        public volatile bool Ended;
        public string Name => "Recording";
        public string Progress => "";
        public bool Waiting => false;
        public void Continue() { }
        public bool Back() => false;
        public double PausedSince => double.NaN;
        public EyePrompt Advance(double now) => default;
        public (double Yaw, double Pitch, double DistM)? DotAt(double now) => null;
        public void End(bool aborted, string reason) { Thread.Sleep(600); Ended = true; }
    }

    static void EyeReviewShutdown()
    {
        var model = new AppModel(Dispatcher.CurrentDispatcher);
        var overlays = new HeadsetOverlays(model);
        var script = new SlowEnd();
        overlays.Show(script); // without SteamVR it ends at once, on the thread pool
        overlays.Dispose();
        Check(script.Ended, "closing the app waits for the script's End before the overlays' worker goes");
        model.Dispose();
    }
}
