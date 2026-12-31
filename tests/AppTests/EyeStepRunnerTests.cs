using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using DreamAirEye.Eye;

// The step runner behind the recording and the calibration sections: the inputs' effect on it. Continue, pause and resume (the
// part starts again, nothing of the abandoned attempt is left to train on), retakes of missed prompts, and the status line.
static partial class Program
{
    /// <summary>Two parts (squint, wide) of two 1 s prompts each.</summary>
    static List<EyeStep> RunnerScript()
    {
        EyeStep Wait(string phase, string category) => new EyeStep { Kind = "message", Phase = phase, Wait = true, Record = false, Text = "Ready?", Category = category };
        EyeStep Dot(string category) => new EyeStep { Kind = "eyelid", Phase = category, Duration = 1.0, Settle = 0.2, Target = (0.0, 0.0), OpennessL = 1, OpennessR = 1, Text = "Look at the dot.", Category = category };
        return new List<EyeStep>
        {
            Wait("intro", null), Dot(EyeCategories.Squint), Dot(EyeCategories.Squint),
            Wait("break", EyeCategories.Wide), Dot(EyeCategories.Wide), Dot(EyeCategories.Wide),
            new EyeStep { Kind = "message", Phase = "done", Duration = 0.5, Record = false, Text = "Done!" },
        };
    }

    sealed class Driver
    {
        public readonly EyeScriptRun Run;
        public double T = 1000;
        public EyePrompt P;
        long seq;
        readonly byte[] jpeg;
        /// <summary>Which cameras deliver.</summary>
        public Func<int, bool> Eyes = e => true;
        public Driver(EyeScriptRun run, byte[] jpeg = null) { Run = run; run.Clock = () => T; this.jpeg = jpeg ?? new byte[] { 0xFF, 0xD8, 1, 0xFF, 0xD9 }; }
        public EyePrompt Tick()
        {
            seq++;
            for (int e = 0; e < 2; e++) if (Eyes(e)) Run.OnFrame(e, seq, T + e * 0.001, jpeg);
            P = Run.Advance(T); T += 0.05; return P;
        }
        public EyePrompt For(double seconds) { double until = T + seconds - 1e-9; while (T < until && !Tick().Done) { } return P; }
        /// <summary>Continue at every pause until <paramref name="stop"/> says so or the script ends.</summary>
        public EyePrompt Until(Func<EyePrompt, bool> stop)
        {
            for (int i = 0; i < 4000; i++)
            {
                if (Tick().Done || stop(P)) return P;
                if (Run.Waiting && !Run.Paused) Run.Continue();
            }
            throw new InvalidOperationException("the script did not get there");
        }
        public void Finish() => Until(p => false);
    }

    static EyeRecording RunnerRecording(string name, List<EyeStep> steps = null, IEyePromptCheck check = null, FakeCues cues = null) =>
        new EyeRecording(steps ?? RunnerScript(), new EyeRecorderSettings(), Path.Combine(sandbox, "eye-runner", name), 64, cues ?? new FakeCues(), null, null, check: check);

    static (List<string[]> Rows, List<Dictionary<string, object>> Steps, Dictionary<string, object> Meta) ReadRun(string folder)
    {
        var rows = File.ReadAllLines(Path.Combine(folder, "labels.csv")).Skip(1).Select(l => l.Split(',')).ToList();
        var meta = ReadJson(Path.Combine(folder, "meta.json"));
        return (rows, ((object[])meta["steps"]).Cast<Dictionary<string, object>>().ToList(), meta);
    }

    static bool Gone(Dictionary<string, object> step) => step.ContainsKey("discarded") && (bool)step["discarded"];

    /// <summary>Every row belongs to a kept, recorded step; every kept recorded step has rows; discarded steps say nothing.</summary>
    static bool Clean(string folder, int discardedSteps, int recordedPrompts)
    {
        var (rows, steps, meta) = ReadRun(folder);
        var used = new HashSet<int>(rows.Select(r => int.Parse(r[6], CultureInfo.InvariantCulture)));
        var kept = Enumerable.Range(0, steps.Count).Where(i => !Gone(steps[i]) && (bool)steps[i]["record"]).ToList();
        var saved = (Dictionary<string, object>)meta["frames_saved"];
        return steps.Count(Gone) == discardedSteps && steps.Where(Gone).All(s => !(bool)s["record"] && s["category"] == null)
            && used.SetEquals(kept) && kept.Count == recordedPrompts
            && Dbl(saved["left"]) == rows.Count(r => r[1] == "left") && Dbl(saved["right"]) == rows.Count(r => r[1] == "right") && !(bool)meta["aborted"];
    }

    static void EyeRunnerPause()
    {
        // mid-prompt, in the first part
        var cues = new FakeCues();
        var rec = RunnerRecording("mid", cues: cues);
        var d = new Driver(rec);
        d.Until(p => p.HasDot);
        Check(d.P.Status == "Category 1 of 2 · Squint · prompt 1 of 2" && d.P.Inputs.SequenceEqual(new[] { EyeProtocol.PauseLine }), "a prompt says where it is and how to pause: " + d.P.Status);
        d.Until(p => p.Status.EndsWith("prompt 2 of 2"));
        d.For(0.4);
        rec.Continue(); // a press before the pause counts for nothing
        Check(rec.Back() && rec.Paused && rec.Waiting, "back pauses");
        double pausedAt = d.T;
        // frames keep arriving on another thread while paused
        var stop = false;
        double now = pausedAt;
        var camera = new Thread(() => { long s = 1000000; while (!Volatile.Read(ref stop)) { double at = Volatile.Read(ref now); rec.OnFrame((int)(s % 2), ++s, at, new byte[] { 0xFF, 0xD8, 1, 0xFF, 0xD9 }); Thread.Sleep(1); } });
        camera.Start();
        for (int i = 0; i < 100; i++) { d.Tick(); Volatile.Write(ref now, d.T); Thread.Sleep(1); }
        Volatile.Write(ref stop, true); camera.Join();
        Check(rec.Paused && d.P.Text == "Paused\nContinue goes back to the start of Squint." && !d.P.HasDot && rec.DotAt(d.T) == null && d.P.Status == "Category 1 of 2 · Squint · prompt 2 of 2"
              && d.P.Inputs[0] == EyeProtocol.ContinueLine && d.P.Inputs[1] == "End and delete this recording:\n" + EyeProtocol.BackInputs && cues.Log.Any(l => l.What == "say:Paused.")
              && rec.PausedSince >= pausedAt && rec.Progress.Contains("back to the start of Squint"),
              "paused: no dot, the screen says where continuing goes and how to end (" + d.P.Text.Replace("\n", " ") + ")");
        double resumedAt = d.T;
        rec.Continue();
        var after = d.Tick();
        Check(!rec.Paused && rec.Waiting && after.Text == "Ready?" && after.Status == "Category 1 of 2 · Squint" && double.IsNaN(rec.PausedSince),
              "continue: the part's own pause again, waiting for another press; " + after.Status);
        d.For(1);
        Check(rec.Waiting, "it stays until pressed");
        rec.Continue();
        Check(d.Tick().Status == "Category 1 of 2 · Squint · prompt 1 of 2", "the category starts at its first prompt");
        d.Finish();
        rec.End(false, null);
        var r = ReadRun(rec.Folder);
        double t0 = 1000;
        Check(Clean(rec.Folder, 3, 4) && r.Rows.All(x => { double t = double.Parse(x[5], CultureInfo.InvariantCulture) + t0; return t < pausedAt || t >= resumedAt; }),
              "labels.csv holds no row of the abandoned attempt and none from the pause; meta.json keeps its steps as discarded");
        Check(EyeRecordings.CategoriesIn(rec.Folder).SequenceEqual(new[] { EyeCategories.Squint, EyeCategories.Wide }), "the recording still has both categories");

        // at a break, in the last part, twice in a row
        var rec2 = RunnerRecording("break");
        var d2 = new Driver(rec2);
        d2.Until(p => p.HasDot);
        d2.Until(p => rec2.Waiting);
        Check(d2.P.Status == "Category 2 of 2 · Wide" && d2.P.Inputs.SequenceEqual(new[] { EyeProtocol.ContinueLine, EyeProtocol.PauseLine }), "a break lists continue and pause");
        Check(rec2.Back(), "back at a break pauses");
        d2.Tick(); rec2.Continue(); d2.Tick();
        Check(rec2.Waiting && !rec2.Paused && d2.P.Status == "Category 2 of 2 · Wide", "and continuing shows that break again");
        rec2.Continue(); d2.For(0.5);
        Check(rec2.Back(), "a second pause in the same part (the last one)");
        d2.Tick(); rec2.Continue(); d2.Tick();
        d2.Finish();
        rec2.End(false, null);
        // the first break (abandoned at it), then the second break and the first wide prompt (abandoned mid-prompt)
        Check(Clean(rec2.Folder, 3, 4) && ReadRun(rec2.Folder).Rows.Count(r => r[6] == "1" || r[6] == "2") > 0, "pause at a break, then mid-prompt in the last part: the finished first part stays, the rest runs once");

        // twice back ends
        var rec3 = RunnerRecording("twice");
        var d3 = new Driver(rec3);
        Check(!rec3.Back(), "before the cameras deliver, back ends at once");
        d3.Until(p => p.HasDot);
        bool first = rec3.Back(); d3.For(1.1);
        Check(first && !rec3.Back(), "a second back later is not taken: the display ends the recording");
        rec3.End(true, "stopped in the headset");
        Check(!Directory.Exists(rec3.Folder), "and nothing of it is kept");

        // labels.csv that can't be rewritten: nothing to train on
        var rec4 = RunnerRecording("unclean");
        var d4 = new Driver(rec4);
        d4.Until(p => p.HasDot);
        rec4.Back(); d4.Tick(); rec4.Continue(); d4.Finish();
        Directory.CreateDirectory(Path.Combine(rec4.Folder, "labels.csv.tmp"));
        string said = null, left = "unset"; rec4.Finished += (f, m) => { left = f; said = m; };
        rec4.End(false, null);
        var kept = ReadJson(Path.Combine(rec4.Folder, "meta.json"));
        Check(left == rec4.Folder && !EyeRecordings.Complete(rec4.Folder) && (bool)kept["aborted"] && ((string)kept["aborted_reason"]).StartsWith("labels.csv could not be rewritten")
              && said.StartsWith("The recording is saved in " + rec4.Folder) && said.Contains("not trained on") && File.Exists(Path.Combine(rec4.Folder, "left.bin")),
              "a finished recording that can't be cleaned is kept, marked unusable, and the user told where: " + said);
    }

    sealed class FakePromptCheck : IEyePromptCheck
    {
        public Func<EyeStep, int, bool> Misses = (s, i) => false;
        public int Offered, Resets;
        public readonly List<int> Finished = new List<int>();
        public bool Disposed;
        public void Offer(int eye, GrayFrame frame, EyeStep step, int stepIndex, double inStep) => Interlocked.Increment(ref Offered);
        public EyePromptResult Finish(EyeStep step, int stepIndex)
        {
            Finished.Add(stepIndex);
            return Misses(step, stepIndex) ? new EyePromptResult { Verdict = EyePromptVerdict.Missed, Say = "Your left eye stayed open." } : default;
        }
        public void Reset() => Resets++;
        public void Dispose() => Disposed = true;
    }

    static void EyeRunnerRetake()
    {
        var steps = RunnerScript();
        var check = new FakePromptCheck();
        var original = steps.ToList();
        check.Misses = (s, i) => ReferenceEquals(s, original[1]);
        var cues = new FakeCues();
        var rec = RunnerRecording("retake", steps, check, cues);
        var d = new Driver(rec);
        d.Until(p => p.Text != null && p.Text.StartsWith("Let's do that one again"));
        Check(d.P.Text == "Let's do that one again\nYour left eye stayed open." && d.P.Status == "Category 1 of 2 · Squint" && cues.Log.Any(l => l.What == "say:Your left eye stayed open. Let's do that one again."),
              "a missed prompt says why and is announced again");
        d.Until(p => p.HasDot);
        Check(d.P.Status == "Category 1 of 2 · Squint · prompt 1 of 2", "the retake is the same prompt: " + d.P.Status);
        d.Finish();
        rec.End(false, null);
        Check(rec.Retakes == 1 && Dbl(ReadRun(rec.Folder).Meta["retakes"]) == 1 && Clean(rec.Folder, 2, 4) && ReadRun(rec.Folder).Rows.All(r => r[6] != "1") && check.Disposed,
              "taken again once (missed twice), the first attempt not in labels.csv, meta.json counts it");

        // at most 8 in a recording, and a pause in between forgets the fit
        var many = new List<EyeStep> { steps[0] };
        for (int i = 0; i < 10; i++) many.Add(new EyeStep { Kind = "eyelid", Phase = "squint", Duration = 0.5, Target = (0.0, 0.0), Text = "Squint " + i, Category = EyeCategories.Squint });
        var all = new FakePromptCheck { Misses = (s, i) => true };
        var rec2 = RunnerRecording("many", many, all);
        var d2 = new Driver(rec2);
        d2.Until(p => p.HasDot);
        rec2.Back(); d2.Tick(); rec2.Continue(); d2.Tick();
        d2.Finish();
        rec2.End(false, null);
        Check(rec2.Retakes == EyeScriptRun.MaxRetakes && all.Resets == 1, "no more than 8 retakes (" + rec2.Retakes + "); the check is reset after a pause");

        // frames from the cameras are offered to the check
        var cam = new PresenceCamera { Picture = Enumerable.Repeat((byte)90, PresW * PresH).ToArray() };
        var other = new PresenceCamera { Picture = cam.Picture };
        var offered = new FakePromptCheck();
        var rec3 = new EyeRecording(RunnerScript(), new EyeRecorderSettings(), Path.Combine(sandbox, "eye-runner", "offer"), 64, null, cam, other, check: offered);
        cam.Push(); other.Push();
        rec3.Advance(EyeEngine.Now);
        rec3.Continue();
        rec3.Advance(EyeEngine.Now);
        Thread.Sleep(30);
        cam.Push(); other.Push();
        rec3.End(true, null);
        Check(offered.Offered == 2, "each recorded camera frame is offered to the check (" + offered.Offered + ")");
    }

    static void EyeRunnerSection()
    {
        var rc = new EyeRecorderSettings();
        var sec = new EyeSection("squint", rc, null, Path.Combine(sandbox, "eye-runner", "section"), 64, script: RunnerScript(), name: "Squint");
        var d = new Driver(sec);
        void Feed(double open) => sec.Feed(new[] { SR(open), SR(open) }, d.T - 0.05);
        d.Tick(); sec.Continue(); d.Tick();
        for (int i = 0; i < 10; i++) { d.Tick(); Feed(0.11); }
        sec.Back(); d.Tick(); Feed(0.22);
        sec.Continue(); d.Tick();
        sec.Continue(); d.Tick();
        for (int i = 0; i < 10; i++) { d.Tick(); Feed(0.33); }
        Check(sec.Samples.Count == 10 && sec.Samples.All(s => Math.Abs(s.L.Open - 0.33) < 1e-6), "a section's samples of an abandoned attempt, and any during the pause, are not used (" + sec.Samples.Count + ")");
        d.Finish();
        sec.End(false, null);
        Check(ReadRun(sec.Folder).Rows.Count > 0 && Clean(sec.Folder, 2, 4), "nor are its frames");
    }

    static void EyeRunnerTrainerReads()
    {
        string py = EyePython();
        if (py == null) { Console.WriteLine("  SKIP no Python venv (set DAE_EYE_PYTHON)"); return; }
        var check = new FakePromptCheck { Misses = (s, i) => i == 4 };
        var rec = RunnerRecording("trainer", check: check);
        var d = new Driver(rec, EyeTestJpegs()[0]);
        d.Until(p => p.HasDot);
        rec.Back(); d.Tick(); rec.Continue(); d.Finish();
        rec.End(false, null);
        string json = Path.Combine(sandbox, "eye-runner", "read.json");
        RunEyePython(py, @"
import json, sys
from pathlib import Path
from dae_eye import data
s = data.Session(Path(sys.argv[1]), 64.0)
ims, ys, groups = s.load(112, data.FULL_CROP)
json.dump({'complete': bool(s.complete), 'rows': len(s.rows), 'samples': len(ims), 'groups': sorted({int(g) for g in groups})}, open(sys.argv[2], 'w'))
", rec.Folder, json);
        var g = ReadJson(json);
        var run = ReadRun(rec.Folder);
        var live = run.Rows.Select(r => int.Parse(r[6], CultureInfo.InvariantCulture)).Distinct().OrderBy(x => x).ToList();
        Check((bool)g["complete"] && Dbl(g["rows"]) == run.Rows.Count && Dbl(g["samples"]) > 0 && ((object[])g["groups"]).Select(o => (int)Dbl(o)).SequenceEqual(live) && run.Steps.Count(Gone) > 0,
              "dae_eye.data reads a recording with a pause and a retake: complete, " + g["rows"] + " rows, " + g["samples"] + " samples, gaps in frame_id and step_index and all");
    }
}
