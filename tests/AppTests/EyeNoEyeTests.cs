using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using DreamAirEye.Eye;

// The model's "an eye is in the picture" (present output, contract v3.3): its reading from the outputs, the steadying filter, the
// engine taking both eyes absent when the model says no eye (the headset off, the cameras seeing the gasket), and the check of the
// Headset off category.
static partial class Program
{
    static void EyeSeenFilterRuns()
    {
        var f = new EyeSeenFilter();
        double t = 0;
        bool Run(double seconds, float seen, double hz = 60)
        {
            bool last = f.Present;
            for (double end = t + seconds; t < end; t += 1 / hz) last = f.Feed(t, true, seen);
            return last;
        }
        Check(f.Present && Run(1.0, 0.9f), "starts as an eye there, and stays there while the model says yes");
        Check(Run(0.3, 0.05f) && !Run(0.4, 0.05f), "no eye for 0.3 s changes nothing, 0.7 s in all makes it gone (it takes 0.5 s of no, so one odd frame never blanks the eye)");
        Check(!Run(0.1, 0.9f) && Run(0.3, 0.9f), "back only after 0.2 s of yes in a row, not on a frame or two");
        // a lone frame of no among yes, and of yes among no
        for (int i = 0; i < 120; i++) f.Feed(t += 1 / 60.0, true, i % 30 == 0 ? 0.05f : 0.9f);
        Check(f.Present, "a lone no frame every half second never makes the eye gone");
        for (int i = 0; i < 120; i++) f.Feed(t += 1 / 60.0, true, 0.05f);
        for (int i = 0; i < 120; i++) f.Feed(t += 1 / 60.0, true, i % 30 == 0 ? 0.9f : 0.05f);
        Check(!f.Present, "a lone yes frame every half second never brings the eye back");
        // no value: a stale frame keeps what was known; after a while of nothing, nothing is known and the eye counts as there
        for (int i = 0; i < 24; i++) f.Feed(t += 1 / 60.0, false, 0f);
        bool stillGone = !f.Present;
        for (int i = 0; i < 60; i++) f.Feed(t += 1 / 60.0, false, 0f);
        Check(stillGone && f.Present, "frames without a value for 0.4 s keep the eye gone; after more than 0.5 s of nothing it counts as there again (an older model, another model)");
        // a gap in the frames starts a run again
        var g = new EyeSeenFilter();
        double u = 0;
        for (int i = 0; i < 30; i++) g.Feed(u += 1 / 60.0, true, 0.05f);   // 0.5 s of no, just short
        u += 1.0;                                                          // a pause in the frames
        g.Feed(u, true, 0.05f);
        Check(g.Present, "a pause in the frames starts the run of no again");
    }

    static void EyeSeenOutputs()
    {
        float[][] Out(float seen, float len = 1) => new[]
        {
            new[] { 0.1f, 0.1f }, new[] { -5f, -5f }, new[] { 1f }, new[] { 0f }, new[] { 0f }, new[] { 0f }, new[] { 0f }, new[] { seen },
        };
        var yes = EyeModel.FromOutputs(Out(4f), 0, false, 20f, -1, true, -1, -1, 7);
        var no = EyeModel.FromOutputs(Out(-4f), 0, true, 20f, -1, true, -1, -1, 7);
        var none = EyeModel.FromOutputs(Out(4f), 0, false, 20f, -1, true, -1, -1, -1);
        var nan = EyeModel.FromOutputs(Out(float.NaN), 0, false, 20f, -1, true, -1, -1, 7);
        Check(yes.HasSeen && Math.Abs(yes.Seen - 0.982) < 0.001 && no.HasSeen && Math.Abs(no.Seen - 0.018) < 0.001 && no.Present && yes.Present,
              "the present output is the sigmoid of its logit per eye (" + yes.Seen.ToString("0.000") + " and " + no.Seen.ToString("0.000") + ")");
        Check(!none.HasSeen && !nan.HasSeen && none.Present, "without the output (an older model), or a NaN one, nothing is said");
    }

    sealed class SeenModel : IEyeModel
    {
        public volatile bool Sees = true, Has = true;
        public bool Ready => true;
        public int Size => 112;
        public EyeInputSpec Input => EyeInputSpec.WholeFrame(112);
        public float GazeScaleDeg => 20;
        public double GazeErrDeg => 2;
        public EyeRaw[] Predict(GrayFrame left, GrayFrame right, EyeSlipOffset offsetL = default, EyeSlipOffset offsetR = default)
        {
            EyeRaw E(GrayFrame f) => f == null ? default
                : new EyeRaw { Present = true, YawDeg = 4, PitchDeg = -2, LogVar = -5, Open = 0.9f, HasSeen = Has, Seen = Sees ? 0.95f : 0.02f };
            return new[] { E(left), E(right) };
        }
    }

    static void EyeSeenEngine()
    {
        var model = new SeenModel();
        var pic = Enumerable.Range(0, PresW * PresH).Select(i => (byte)(90 + (i * 7) % 90)).ToArray();
        var l = new PresenceCamera { Picture = pic }; var r = new PresenceCamera { Picture = pic };
        var sink = new CaptureSink();
        var events = new List<bool>();
        using (var engine = new EyeEngine(new EyeConfig { PairWaitMs = 5 }, model, l, r, new EyeCalibration(), new IEyeSink[] { sink }))
        {
            engine.PresenceChanged += a => { lock (events) events.Add(a); };
            engine.Start();
            EyeOutput Pump(double seconds)
            {
                var sw = Stopwatch.StartNew();
                while (sw.Elapsed.TotalSeconds < seconds) { l.Push(); Thread.Sleep(1); r.Push(); Thread.Sleep(9); }
                lock (sink.Got) return sink.Got.Last();
            }
            int Events() { lock (events) return events.Count; }
            var seen = Pump(1.0);
            Check(seen.PresentL && seen.PresentR && seen.GazeValid && engine.Presence.Anyone && Events() == 0, "the model says an eye is there: both present with a gaze");

            model.Sees = false;
            var early = Pump(0.3);
            var gone = Pump(1.0);
            Pump(1.0);
            var st = engine.Status;
            Check(early.PresentL && early.GazeValid && !gone.PresentL && !gone.PresentR && !gone.GazeValid && !engine.Presence.Anyone && st.NobodyThere && Events() == 1 && !events[0],
                  "the model says no eye (the cameras see the gasket): still there 0.3 s in, then both eyes absent with no gaze, the status says nobody there, raised once");

            model.Sees = true;
            Pump(0.1);
            var back = Pump(0.7);
            Check(back.PresentL && back.PresentR && back.GazeValid && engine.Presence.Anyone && Events() == 2 && events[1], "an eye in the picture again: present with a gaze within 0.8 s, raised once more");

            model.Has = false; model.Sees = false;
            var old = Pump(1.5);
            Check(old.PresentL && old.PresentR && old.GazeValid && engine.Presence.Anyone && Events() == 2,
                  "a model without the present output is never taken as no eye");
        }
    }

    static void EyeChecksNoEye()
    {
        const double ipd = 0.064;
        EyeCheckResult Ev(string id, List<EyeSectionSample> s) => EyeChecks.Evaluate(id, s, ipd, new DateTime(2026, 12, 23, 10, 0, 0));
        EyeOutput Gone(bool l, bool r) => new EyeOutput { PresentL = l, PresentR = r, GazeValid = l || r, ConfL = l ? 1 : 0, ConfR = r ? 1 : 0 };
        var good = Ev(EyeCategories.Empty, CheckFrames(EyeCategories.Empty, "no_eye", 120, i => Gone(false, false)));
        var seen = Ev(EyeCategories.Empty, CheckFrames(EyeCategories.Empty, "no_eye", 120, i => Gone(true, true)));
        var oneEye = Ev(EyeCategories.Empty, CheckFrames(EyeCategories.Empty, "no_eye", 120, i => Gone(i % 4 == 0, false)));    
        var few = Ev(EyeCategories.Empty, CheckFrames(EyeCategories.Empty, "no_eye", 10, i => Gone(false, false)));
        var settling = Ev(EyeCategories.Empty, CheckFrames(EyeCategories.Empty, "no_eye", 120, i => Gone(true, true), settle: true));
        var most = Ev(EyeCategories.Empty, CheckFrames(EyeCategories.Empty, "no_eye", 100, i => Gone(i < 8, false)));              // 92 % gone
        Check(good.Pass && good.Lines.Count == 1 && good.Lines[0].Text.StartsWith("no eye seen in 100 %") && good.Hint == ""
              && !seen.Pass && seen.Lines[0].Text.StartsWith("no eye seen in 0 %") && seen.Hint.Contains("with the headset really off")
              && !oneEye.Pass && oneEye.Lines[0].Text.StartsWith("no eye seen in 75 %")
              && most.Pass && !few.Enough && few.Verdict == "Not enough to say" && !settling.Enough,
              "Headset off: passes when neither eye is counted as there in 90 % of the frames; fails (with the hint to record it again) when an eye still is; the time to take it off is not judged ("
              + good.Summary + " | " + seen.Summary + ")");
        // an eye the engine counts as not there is a frame without a usable gaze, not one left out
        var c0 = ((double, double)?)(0.0, 0.0);
        var absent = Ev(EyeCategories.Smile, CheckFrames(EyeCategories.Smile, "smile", 120, i => { var o = CheckOut(c0, 2, 1.0); if (i % 2 == 0) { o.PresentL = false; o.PresentR = false; } return o; }, c0));
        Check(!absent.Pass && absent.Lines.Any(l => !l.Pass && l.Text.Contains("50 % of frames")),
              "smiling frames in which half the frames count both eyes as not there fail on the share of frames with a gaze (the eyes are not hidden from the check): " + absent.Summary);
        var script = EyeChecks.Steps(EyeCategories.Empty, new EyeRecorderSettings());
        Check(script.Count == 3 && script[0].Wait && script[1].Phase == "no_eye" && script[1].Settle == 10 && script[1].Duration == 15 && script[1].BeepEnd
              && script[2].Phase == "done" && script.All(s => s.Category == null || s.Category == EyeCategories.Empty),
              "the Headset off check: take it off and leave it, 5 s recorded, then the beep and done");
    }
}
