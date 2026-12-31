using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using DreamAirEye.Eye;

// The eye prompts' countdown (EyeProtocol.CountdownText, CountdownTicks): what the user sees and hears while looking at a dot and not at the text.
static partial class Program
{
    sealed class TickCues : IEyeCues
    {
        public readonly List<(double T, int Hz)> Beeps = new List<(double, int)>();
        public double Now;
        public void Say(string text) { }
        public void Beep(int hz, int ms) => Beeps.Add((Now, hz));
        public void Tone(int hz) => Beeps.Add((Now, hz));
        public bool Speaking { get; set; }
    }

    /// <summary>The ticks (and the guide's tone) the step plays over its length, as the recorder's loop calls them every 50 ms.</summary>
    static List<(double T, int Hz)> PlayTicks(EyeStep step)
    {
        var cues = new TickCues(); var beeped = new HashSet<string>();
        for (double ts = 0; ts < step.Duration; ts += 0.05)
        {
            cues.Now = ts;
            EyeProtocol.GuideTone(step, ts, cues);
            EyeProtocol.CountdownTicks(step, ts, beeped, cues);
        }
        return cues.Beeps;
    }

    static void EyeCountdownPrompts()
    {
        var rc = new EyeRecorderSettings();
        // a hold (3 s to get ready, 3.5 recorded, beeps at the start and the end): two ticks before the start, two before the end beep
        var hold = EyeProtocol.EyelidHold(3.0, 3.5, "closed", "Gently CLOSE BOTH eyes. Open them at the beep.", 0, 0);
        var t = PlayTicks(hold).Where(b => b.Hz == EyeProtocol.TickHz).Select(b => Math.Round(b.T, 1)).ToArray();
        Check(t.SequenceEqual(new[] { 1.0, 2.0, 4.5, 5.5 }), "a hold: ticks 2 s and 1 s before the start and before the end beep (at " + string.Join(", ", t) + " s), none when the step has no beeps");
        var quiet = EyeProtocol.EyelidHold(3.0, 3.5, "look_up_open", "Look at the HIGH dot.", 1, 1, beep: false);
        Check(PlayTicks(quiet).Count == 0, "an eyes-open hold with no beeps has no ticks either");
        // a squint ramp (3 s + 8 s, the turn at the beep halfway): before the start, before the turn, before the end
        var ramp = EyeProtocol.SquintRamp(3.0, 8.0, (0.0, 0.0));
        t = PlayTicks(ramp).Where(b => b.Hz == EyeProtocol.TickHz).Select(b => Math.Round(b.T, 1)).ToArray();
        Check(t.SequenceEqual(new[] { 1.0, 2.0, 5.0, 6.0, 9.0, 10.0 }), "a squint ramp: ticks before the start, before the turn at 7 s and before the end (at " + string.Join(", ", t) + " s)");
        // the guided slow blink has its own falling and rising tone: only the lead-in ticks are added
        var blink = EyeProtocol.SlowBlink(3.0, 8.0);
        var all = PlayTicks(blink);
        t = all.Where(b => b.Hz == EyeProtocol.TickHz).Select(b => Math.Round(b.T, 1)).ToArray();
        Check(t.SequenceEqual(new[] { 1.0, 2.0 }) && all.Count > 20, "the guided slow blink: ticks before the start only (at " + string.Join(", ", t) + " s) with the guide's tone running as before (" + all.Count(b => b.Hz != EyeProtocol.TickHz) + " tones)");
        // normal blinking used to have no beeps at all
        var bn = EyeProtocol.BlinkNatural(3.0, 6.0);
        Check(bn.BeepStart && bn.BeepEnd && PlayTicks(bn).Count(b => b.Hz == EyeProtocol.TickHz) == 4, "normal blinking has its start and end beeps and the ticks before them");
        // a short get-ready (the winks' 2 s) has its one tick
        var wink = EyeProtocol.EyelidHold(2.0, 4.5, "wink_left", "Close your LEFT eye only. Open it at the beep.", 0, 1);
        t = PlayTicks(wink).Where(b => b.Hz == EyeProtocol.TickHz).Select(b => Math.Round(b.T, 1)).ToArray();
        Check(t.SequenceEqual(new[] { 1.0, 4.5, 5.5 }), "a wink with 2 s to get ready: one tick before the start (at " + string.Join(", ", t) + " s)");

        // the number on screen: seconds to get ready, then seconds to the next beep (the turn, then the end)
        Check(EyeProtocol.CountdownText(ramp, 0.1) == "Get ready... 3" && EyeProtocol.CountdownText(ramp, 2.5) == "Get ready... 1"
              && EyeProtocol.CountdownText(ramp, 3.2) == "4" && EyeProtocol.CountdownText(ramp, 6.5) == "1" && EyeProtocol.CountdownText(ramp, 7.2) == "4" && EyeProtocol.CountdownText(ramp, 10.5) == "1",
              "a ramp counts 3, 2, 1 to get ready, then 4 to 1 to the turn, then 4 to 1 to the end (not 8 to 1 for the whole ramp)");
        Check(EyeProtocol.CountdownText(hold, 3.2) == "4" && EyeProtocol.CountdownText(hold, 6.4) == "1" && EyeProtocol.CountdownText(new EyeStep { Kind = "fixation", Settle = 0.7, Duration = 2.2 }, 1.0) == null,
              "a hold counts to its end beep; a dot has no countdown");

        // a headset push: ticks before the slide, before the let-go beep and before the end; the arrow turns round at the let-go beep
        var push = EyeProtocol.SlipPush(rc, new[] { (0.0, 0.0) })[0];
        t = PlayTicks(push).Where(b => b.Hz == EyeProtocol.TickHz).Select(b => Math.Round(b.T, 1)).ToArray();
        Check(t.SequenceEqual(new[] { 1.5, 2.5, 4.3, 5.3, 7.0, 8.0 }), "a headset push: ticks 2 s and 1 s before the slide (3.5 s), the let-go beep (6.25 s) and the end (9 s) (at " + string.Join(", ", t) + " s)");
        Check(EyeProtocol.ArrowPhase(push, 1.0) == 1 && EyeProtocol.ArrowPhase(push, 4.0) == 2 && EyeProtocol.ArrowPhase(push, 6.5) == 3 && EyeProtocol.ArrowPhase(hold, 4.0) == 0
              && EyeProtocol.CountdownText(push, 0.2) == "Get ready... 4" && EyeProtocol.CountdownText(push, 3.6) == "3" && EyeProtocol.CountdownText(push, 6.3) == "3",
              "a push's arrow is the way to slide while getting ready, the same while sliding, turned round once to let it come back; the number counts to each beep");
        var (lx, ly) = DreamAirEye.Views.PushArrowPicture.Direction(1, 2); var (bx, by) = DreamAirEye.Views.PushArrowPicture.Direction(1, 3);
        var (ux, uy) = DreamAirEye.Views.PushArrowPicture.Direction(3, 2); var (dx2, dy2) = DreamAirEye.Views.PushArrowPicture.Direction(4, 2);
        Check(lx == -1 && ly == 0 && bx == 1 && by == 0 && ux == 0 && uy == -1 && dx2 == 0 && dy2 == 1, "the arrow points the way the headset moves for the wearer (left points left, up points up) and back the other way when letting it come back");
    }
}

static partial class Program
{
    /// <summary>The dot moves between the 50 ms steps: asked at any moment, a script gives the path's place at that moment.</summary>
    static void EyeDotBetweenSteps()
    {
        var rc = new EyeRecorderSettings();
        var steps = EyeProtocol.Pursuit(rc, 6);
        string dir = Path.Combine(sandbox, "eye-dot-at");
        var rec = new EyeRecording(steps, rc, dir, 63.5, null, null, null);
        var jpeg = EyeTestJpegs()[0];
        double t0 = 7000;
        Check(rec.DotAt(t0) == null, "before the recording has started there is no dot to place");
        rec.OnFrame(0, 0, t0 - 0.02, jpeg); rec.OnFrame(1, 0, t0 - 0.02, jpeg);
        rec.Advance(t0);
        long seq = 1; double worst = 0; int moved = 0; (double, double) last = (double.NaN, 0);
        foreach (double dt in new[] { 3.51, 3.513, 3.517, 3.52, 4.0, 4.004, 4.008, 5.3, 5.304, 5.9, 5.902 })
        {
            double now = t0 + dt; var d = rec.DotAt(now);
            var want = steps[0].TargetAt(dt);
            if (!d.HasValue || !want.HasValue) { worst = 99; continue; }
            worst = Math.Max(worst, Math.Max(Math.Abs(d.Value.Yaw - want.Value.Yaw), Math.Abs(d.Value.Pitch - want.Value.Pitch)));
            if ((d.Value.Yaw, d.Value.Pitch) != last) moved++;
            last = (d.Value.Yaw, d.Value.Pitch);
        }
        rec.End(true, "test");
        Check(worst < 1e-9 && moved == 11, "a following dot is asked for between steps: each of 11 moments 3 to 8 ms apart gives its own place on the path (moved " + moved + " times, worst difference " + worst + "°)");
    }
}

static partial class Program
{
    /// <summary>The get-ready countdown starts when the spoken instructions are over, and the action when the countdown is.</summary>
    static void EyeVoiceHoldsCountdown()
    {
        var rc = new EyeRecorderSettings();
        var step = EyeProtocol.EyelidHold(3.0, 3.5, "closed", "Gently CLOSE BOTH eyes. Open them at the beep.", 0, 0);
        var cues = new FakeCues { Speaking = true };
        var rec = new EyeRecording(new List<EyeStep> { step }, rc, Path.Combine(sandbox, "eye-voice-hold"), 63.5, cues, null, null);
        var jpeg = EyeTestJpegs()[0];
        double t0 = 9000; long seq = 1;
        rec.OnFrame(0, 0, t0 - 0.02, jpeg); rec.OnFrame(1, 0, t0 - 0.02, jpeg);
        var shown = new List<(double Dt, string Text)>();
        for (int k = 0; k <= 200; k++)
        {
            double dt = k * 0.05;
            if (dt > 4.0) cues.Speaking = false; // the voice takes 4 s
            cues.Now = dt;
            var p = rec.Advance(t0 + dt);
            shown.Add((dt, p.Countdown));
            rec.OnFrame(0, seq, t0 + dt, jpeg); rec.OnFrame(1, seq, t0 + dt, jpeg); seq++;
        }
        string Text(double dt) => shown.First(s => Math.Abs(s.Dt - dt) < 1e-6).Text;
        Check(shown.Where(s => s.Dt > 0 && s.Dt <= 4.0).All(s => s.Text == EyeProtocol.ListenText),
              "while the voice speaks (4 s) the prompt says '" + EyeProtocol.ListenText + "', not a number counting down");
        Check(Text(4.05) == "Get ready... 3" && Text(4.95) == "Get ready... 3" && Text(5.1) == "Get ready... 2" && Text(6.1) == "Get ready... 1" && Text(7.2) == "4",
              "when it is over: Get ready... 3, 2, 1 (" + Text(4.05) + ", " + Text(5.1) + ", " + Text(6.1) + "), then the seconds to the end beep (" + Text(7.2) + ")");
        var ticks = cues.Log.Where(l => l.What == "beep:" + EyeProtocol.TickHz + "/" + EyeProtocol.TickMs).Select(l => Math.Round(l.T, 1)).ToArray();
        var go = cues.Log.Where(l => l.What == "beep:520/120").Select(l => l.T).ToArray();
        Check(ticks.Take(2).SequenceEqual(new[] { 5.0, 6.0 }) && go.Length == 1 && Math.Abs(go[0] - 7.0) < 0.06,
              "the ticks come 1 s and 2 s after the voice ended (" + string.Join(", ", ticks.Take(2)) + ") and the start beep 3 s after it (" + (go.Length > 0 ? go[0].ToString("0.00", CultureInfo.InvariantCulture) : "none") + ")");
        string folder = rec.Folder;
        rec.End(false, null);
        var lines = File.ReadAllLines(Path.Combine(folder, "labels.csv"));
        var head = lines[0].Split(','); int cT = Array.IndexOf(head, "t_session"), cS = Array.IndexOf(head, "settle");
        var rows = lines.Skip(1).Select(l => l.Split(',')).Select(c => (T: double.Parse(c[cT], CultureInfo.InvariantCulture), Settle: c[cS] == "1")).ToList();
        Check(rows.Count > 100 && rows.Where(r => r.T < 6.9).All(r => r.Settle) && rows.Any(r => r.T > 7.2 && !r.Settle),
              "frames during the voice and the countdown are get-ready frames (not trained on): all " + rows.Count(r => r.T < 6.9) + " of those before 6.9 s; the recorded part follows");
    }
}
