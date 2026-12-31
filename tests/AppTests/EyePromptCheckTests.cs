using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using DreamAirEye.Eye;

// The recording's prompt check with a stand-in for the outline network: a frame's grey level says what it shows,
// 0 a shut eye, anything else an open one whose upper lid is that many pixels above the iris centre.
static partial class Program
{
    static readonly SemaphoreSlim PromptJudged = new SemaphoreSlim(0);

    static EyeOutlineFix PromptFake(byte[] image, int size, bool right)
    {
        double lid = image[0];
        PromptJudged.Release();
        if (lid == 0) return null;
        return new EyeOutlineFix
        {
            Confidence = 1, HasIris = true, IrisX = 56, IrisY = 60, IrisA = 18, IrisB = 18,
            UpperX = new double[] { 20, 56, 92 }, UpperY = new[] { 60, 60 - lid, 60 }, LowerX = new double[] { 20, 56, 92 }, LowerY = new double[] { 60, 80, 60 },
        };
    }

    static GrayFrame PromptFrame(byte level) => new GrayFrame(112, 112, Enumerable.Repeat(level, 112 * 112).ToArray());

    static EyeStep PromptStep(string kind, string phase, double left = 1, double right = 1) =>
        new EyeStep { Kind = kind, Phase = phase, Settle = 1, Duration = 4, OpennessL = left, OpennessR = right, Target = (0.0, 0.0) };

    /// <summary>A step with <paramref name="left"/> and <paramref name="right"/> shown to the eyes (null: that camera sends nothing), then its verdict.</summary>
    static EyePromptResult PromptRun(EyePromptCheck check, EyeStep step, int index, byte? left, byte? right)
    {
        for (int k = 0; k < 10; k++)
            for (int eye = 0; eye < 2; eye++)
                if ((eye == 0 ? left : right) is byte level)
                {
                    check.Offer(eye, PromptFrame(level), step, index, step.Settle + 1 + k * 0.1);
                    PromptJudged.Wait(2000);
                }
        return check.Finish(step, index);
    }

    static void EyePromptVerdicts()
    {
        using (var check = new EyePromptCheck(null, PromptFake))
        {
            var closed = PromptStep("eyelid", "closed", 0, 0);
            var open = PromptStep("fixation", "grid");
            var wink = PromptStep("eyelid", "wink_left", 0, 1);
            Check(check.Finish(closed, 1).Verdict == EyePromptVerdict.Unknown, "a step without a frame is Unknown");
            Check(PromptRun(check, open, 2, 20, 20).Verdict == EyePromptVerdict.Done && PromptRun(check, closed, 3, 0, 0).Verdict == EyePromptVerdict.Done
                  && PromptRun(check, wink, 4, 0, 20).Verdict == EyePromptVerdict.Done, "eyes open on a dot, shut for closed, one shut for a wink: done");
            var stayed = PromptRun(check, closed, 5, 20, 20);
            Check(stayed.Verdict == EyePromptVerdict.Missed && stayed.Say == "Your eyes stayed open.", "open eyes under closed are missed (" + stayed.Say + ")");
            var both = PromptRun(check, wink, 6, 0, 0);
            Check(both.Verdict == EyePromptVerdict.Missed && both.Say == "Keep your right eye open.", "a wink with both eyes shut is missed (" + both.Say + ")");
            Check(PromptRun(check, open, 7, 0, 0).Verdict == EyePromptVerdict.Missed, "shut eyes on a dot are missed");
            Check(PromptRun(check, PromptStep("eyelid", "squint"), 8, 0, 0).Verdict == EyePromptVerdict.Unknown, "a squint is not judged");

            // one eye's camera sends nothing
            Check(PromptRun(check, closed, 9, 0, null).Verdict == EyePromptVerdict.Unknown
                  && PromptRun(check, open, 10, 20, null).Verdict == EyePromptVerdict.Unknown, "with one eye missing nothing is called done");
            var one = PromptRun(check, closed, 11, 20, null);
            Check(one.Verdict == EyePromptVerdict.Missed && one.Say == "Your left eye stayed open.", "the eye that is there is still judged (" + one.Say + ")");

            // settle frames are not the prompt
            for (int k = 0; k < 9; k++) check.Offer(0, PromptFrame(20), closed, 12, k * 0.1);
            Check(check.Finish(closed, 12).Verdict == EyePromptVerdict.Unknown, "frames from the settle time are not judged");
        }
    }

    static void EyePromptWideAndReset()
    {
        using (var check = new EyePromptCheck(null, PromptFake))
        {
            var wide = PromptStep("eyelid", "wide");
            wide.Wide = 1;
            Check(PromptRun(check, wide, 1, 20, 20).Verdict == EyePromptVerdict.Unknown, "wide without a relaxed baseline is Unknown");
            PromptRun(check, PromptStep("fixation", "grid"), 2, 20, 20);
            PromptRun(check, PromptStep("eyelid", "open_relaxed"), 3, 20, 20);
            Check(PromptRun(check, wide, 4, 20, 20).Verdict == EyePromptVerdict.Missed && PromptRun(check, wide, 5, 28, 28).Verdict == EyePromptVerdict.Done,
                  "wide: a lid no higher than relaxed is missed, a clearly higher one done");
            check.Reset();
            Check(PromptRun(check, PromptStep("fixation", "grid"), 7, 0, 0).Verdict == EyePromptVerdict.Unknown,
                  "after Reset an eye not yet seen open in this fit does not fail a dot");
            Check(PromptRun(check, wide, 6, 20, 20).Verdict == EyePromptVerdict.Unknown, "after Reset the old baseline is gone");
        }
    }

    static void EyePromptQueueFull()
    {
        using (var gate = new ManualResetEventSlim())
        {
            int calls = 0;
            var check = new EyePromptCheck(null, (image, size, right) => { Interlocked.Increment(ref calls); gate.Wait(5000); return null; });
            var closed = PromptStep("eyelid", "closed", 0, 0);
            var frame = PromptFrame(20);
            var clock = Stopwatch.StartNew();
            for (int k = 0; k < 100; k++) check.Offer(k % 2, frame, closed, 1, closed.Settle + 1 + k * 0.1);
            Check(clock.ElapsedMilliseconds < 500, "Offer returns at once while the network is stuck (" + clock.ElapsedMilliseconds + " ms for 100)");
            clock.Restart();
            var result = check.Finish(closed, 1);
            Check(clock.ElapsedMilliseconds < 200 && result.Verdict == EyePromptVerdict.Unknown, "Finish does not wait for a stuck network (" + clock.ElapsedMilliseconds + " ms)");
            gate.Set();
            Thread.Sleep(200);
            check.Dispose();
            Check(calls <= EyePromptCheck.QueueSize + 1, "frames beyond the queue are dropped (" + calls + " judged)");
        }
    }
}
