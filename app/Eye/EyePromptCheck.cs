// Judges from the cameras whether the wearer did what a recording step asked, with the live view's eye outline network
// (EyeOutline). Only what that network reads reliably is judged: an eye that should be open or shut, and widening where the
// upper lid can be compared with the same wearer's relaxed eye at the same gaze. Everything else is Unknown, and so is every
// doubt: repeating a prompt that was done annoys more than keeping one that was not.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;

namespace DreamAirEye.Eye
{
    public sealed class EyePromptCheck : IEyePromptCheck
    {
        /// <summary>Seconds into the step between two frames judged, per eye (about 10 a second).</summary>
        public const double SampleEveryS = 0.095;
        /// <summary>Frames waiting for the network; a frame that finds the queue full is dropped.</summary>
        public const int QueueSize = 4;
        /// <summary>The fewest frames of an eye that say anything about a step.</summary>
        public const int MinSamples = 5;
        /// <summary>The start of an eyelid prompt's recorded part left unjudged: the lids are still moving at the beep.</summary>
        public const double EyelidLeadS = 0.7;
        /// <summary>A gaze prompt is missed when an eye was open in fewer than this share of its frames (a few blinks stay above it).</summary>
        public const double OpenMissedBelow = 0.35;
        /// <summary>...and done when both eyes were open in at least this share.</summary>
        public const double OpenDoneFrom = 0.65;
        /// <summary>A shut prompt is missed when an eye that had to close was open in more than this share of its frames.</summary>
        public const double ShutMissedAbove = 0.7;
        /// <summary>...and done when each was open in at most this share.</summary>
        public const double ShutDoneUpTo = 0.3;
        /// <summary>
        /// The upper lid's height over the iris against relaxed eyes at the same place: below this in both eyes, wide is missed;
        /// from <see cref="WideDoneFrom"/> in either eye it is done.
        /// </summary>
        public const double WideMissedBelow = 1.07, WideDoneFrom = 1.2;
        /// <summary>
        /// Wide is judged only for dots this close to straight ahead: looking up or far to a side the lids and the cheek hide too
        /// much of the change, and for the low dot the one relaxed hold a restart is sure to have, at the centre, is too far off.
        /// </summary>
        const double WideDotDeg = 3;
        /// <summary>Relaxed steps within this of the dot make its baseline, the nearest <see cref="BaselineSteps"/> of them.</summary>
        const double BaselineDeg = 12;
        const int BaselineSteps = 4, BaselineMin = 2;
        const int FinishWaitMs = 40;

        enum Ask { Nothing, Open, Shut, Wide }

        /// <summary>The frames of one run of one step.</summary>
        sealed class Run
        {
            public EyeStep Step;
            public int Pending;
            public readonly double[] Accepted = { double.NegativeInfinity, double.NegativeInfinity };
            public readonly int[] Frames = new int[2], Open = new int[2];
            /// <summary>Per eye, the upper lid's height over the iris centre in iris radii, one per open frame that shows the iris.</summary>
            public readonly List<double>[] Lid = { new List<double>(), new List<double>() };
        }

        struct Item { public Run Run; public int Eye; public GrayFrame Frame; }

        readonly EyeInputSpec input;
        readonly Func<byte[], int, bool, EyeOutlineFix> find;
        readonly object sync = new object();
        readonly Queue<Item> queue = new Queue<Item>(QueueSize);
        readonly Thread worker;
        /// <summary>This wearer's relaxed lid height per dot (yaw, pitch) and eye, from the gaze prompts done so far; Held: from a relaxed-eyes hold.</summary>
        readonly List<(double Yaw, double Pitch, double Lid, bool Held)>[] relaxed = { new List<(double, double, double, bool)>(), new List<(double, double, double, bool)>() };
        readonly bool[] seenOpen = new bool[2];
        /// <summary>The evidence of each attempt (step index) not yet judged, and the indexes judged or abandoned: their late frames count for nothing.</summary>
        readonly Dictionary<int, Run> runs = new Dictionary<int, Run>();
        readonly HashSet<int> closed = new HashSet<int>();
        readonly bool network;
        bool disposed, broken;

        /// <param name="crop">The model's input spec, for its per-eye crop; null for the whole frame.</param>
        public EyePromptCheck(EyeInputSpec crop) : this(crop, null) { }

        /// <param name="find">Stands in for <see cref="EyeOutline.Find"/> (tests); null for the network.</param>
        public EyePromptCheck(EyeInputSpec crop, Func<byte[], int, bool, EyeOutlineFix> find)
        {
            input = crop ?? EyeInputSpec.WholeFrame();
            network = find == null;
            this.find = find ?? EyeOutline.Find;
            broken = network && EyeOutline.Error != null;
            worker = new Thread(Work) { IsBackground = true, Name = "Prompt check", Priority = ThreadPriority.BelowNormal };
            worker.Start();
        }

        static Ask Asked(EyeStep step)
        {
            if (step == null || step.Wait) return Ask.Nothing;
            if (step.Kind == "eyelid" && (step.OpennessL == 0 || step.OpennessR == 0)) return Ask.Shut;
            switch (step.Phase)
            {
                case "wide": return Ask.Wide;
                case "grid":
                case "grid_edge":
                case "grid_inner":
                case "grid_bright":
                case "grid_near":
                case "pursuit":
                case "saccade":
                case "look_up_open":
                case "look_down_open":
                case "open_relaxed": return Ask.Open;
                default: return Ask.Nothing;
            }
        }

        public void Offer(int eye, GrayFrame frame, EyeStep step, int stepIndex, double inStep)
        {
            var ask = Asked(step);
            if (ask == Ask.Nothing || frame == null || eye < 0 || eye > 1) return;
            double from = step.Settle + (ask == Ask.Open ? 0 : EyelidLeadS);
            if (inStep < from) return;
            lock (sync)
            {
                if (disposed || broken || closed.Contains(stepIndex)) return;
                // the next step's frames may arrive before this one is judged: each attempt keeps its own
                if (!runs.TryGetValue(stepIndex, out var run)) runs[stepIndex] = run = new Run { Step = step };
                if (inStep - run.Accepted[eye] < SampleEveryS || queue.Count >= QueueSize) return;
                run.Accepted[eye] = inStep;
                run.Pending++;
                queue.Enqueue(new Item { Run = run, Eye = eye, Frame = frame });
                Monitor.PulseAll(sync);
            }
        }

        void Work()
        {
            while (true)
            {
                Item item;
                lock (sync)
                {
                    while (queue.Count == 0 && !disposed) Monitor.Wait(sync);
                    if (disposed) return;
                    item = queue.Dequeue();
                }
                EyeOutlineFix fix = null;
                bool failed = false;
                try
                {
                    bool right = item.Eye == 1;
                    fix = find(input.PrepShown(item.Frame, right), input.Size, right);
                }
                catch (Exception e) when (!(e is OutOfMemoryException)) { failed = true; }
                lock (sync)
                {
                    var r = item.Run;
                    r.Pending--;
                    // without the network every eye would look shut
                    if (network && EyeOutline.Error != null) broken = true;
                    else if (!failed)
                    {
                        r.Frames[item.Eye]++;
                        if (fix != null && fix.Confident)
                        {
                            r.Open[item.Eye]++;
                            double lid = LidOverIris(fix);
                            if (!double.IsNaN(lid)) r.Lid[item.Eye].Add(lid);
                        }
                    }
                    Monitor.PulseAll(sync);
                }
            }
        }

        static double LidOverIris(EyeOutlineFix f)
        {
            if (!f.HasIris || f.IrisX < f.UpperX[0]) return double.NaN;
            for (int k = 1; k < f.UpperX.Length; k++)
            {
                if (f.IrisX > f.UpperX[k]) continue;
                double u = (f.IrisX - f.UpperX[k - 1]) / Math.Max(1e-9, f.UpperX[k] - f.UpperX[k - 1]);
                return (f.IrisY - (f.UpperY[k - 1] + u * (f.UpperY[k] - f.UpperY[k - 1]))) / f.IrisA;
            }
            return double.NaN;
        }

        public EyePromptResult Finish(EyeStep step, int stepIndex)
        {
            var clock = Stopwatch.StartNew();
            lock (sync)
            {
                if (disposed) return default;
                closed.Add(stepIndex);
                if (!runs.TryGetValue(stepIndex, out var r) || r.Step != step) return default;
                runs.Remove(stepIndex);
                while (r.Pending > 0)
                {
                    int left = FinishWaitMs - (int)clock.ElapsedMilliseconds;
                    if (left <= 0 || !Monitor.Wait(sync, left)) break;
                }
                if (broken) return default;
                for (int e = 0; e < 2; e++) if (r.Open[e] >= MinSamples) seenOpen[e] = true;
                switch (Asked(step))
                {
                    case Ask.Open: return JudgeOpen(r);
                    case Ask.Shut: return JudgeShut(r);
                    case Ask.Wide: return JudgeWide(r);
                    default: return default;
                }
            }
        }

        static EyePromptResult Done => new EyePromptResult { Verdict = EyePromptVerdict.Done };
        static EyePromptResult Missed(string say) => new EyePromptResult { Verdict = EyePromptVerdict.Missed, Say = say };
        static double Share(Run r, int e) => r.Open[e] / (double)r.Frames[e];

        EyePromptResult JudgeOpen(Run r)
        {
            // an eye the network has never outlined for this wearer says nothing: it may only be badly placed for it
            bool Shut(int e) => r.Frames[e] >= MinSamples && seenOpen[e] && Share(r, e) < OpenMissedBelow;
            if (Shut(0) && Shut(1)) return Missed("Your eyes were closed or out of view.");
            if (Shut(0)) return Missed("Your left eye was closed or out of view.");
            if (Shut(1)) return Missed("Your right eye was closed or out of view.");
            if (Enumerable.Range(0, 2).Any(e => r.Frames[e] < MinSamples || Share(r, e) < OpenDoneFrom)) return default;
            var step = r.Step;
            // moving dots, the bright screen and close dots change the lids or have no one place: no baseline from them
            if (step.Target is (double yaw, double pitch) && step.Path == null && step.Phase != "saccade" && step.Phase != "grid_bright" && step.Phase != "grid_near")
                for (int e = 0; e < 2; e++)
                    if (r.Lid[e].Count >= MinSamples) relaxed[e].Add((yaw, pitch, Quantile(r.Lid[e], 0.5), step.Phase == "open_relaxed"));
            return Done;
        }

        EyePromptResult JudgeShut(Run r)
        {
            bool[] shut = { r.Step.OpennessL == 0, r.Step.OpennessR == 0 };
            var stayed = new bool[2];
            var closedToo = new bool[2];
            bool done = true;
            for (int e = 0; e < 2; e++)
            {
                if (r.Frames[e] < MinSamples) { done = false; continue; }
                double share = Share(r, e);
                if (shut[e]) { stayed[e] = share > ShutMissedAbove; done &= share <= ShutDoneUpTo; }
                else { closedToo[e] = seenOpen[e] && share < OpenMissedBelow; done &= share >= OpenDoneFrom; }
            }
            if (stayed[0] && stayed[1]) return Missed("Your eyes stayed open.");
            if (stayed[0]) return Missed("Your left eye stayed open.");
            if (stayed[1]) return Missed("Your right eye stayed open.");
            if (closedToo[0]) return Missed("Keep your left eye open.");
            if (closedToo[1]) return Missed("Keep your right eye open.");
            return done ? Done : default;
        }

        EyePromptResult JudgeWide(Run r)
        {
            if (!(r.Step.Target is (double yaw, double pitch)) || Math.Abs(yaw) > WideDotDeg || Math.Abs(pitch) > WideDotDeg) return default;
            double most = double.NegativeInfinity;
            bool both = true;
            for (int e = 0; e < 2; e++)
            {
                var near = relaxed[e].Select(b => (b.Lid, b.Held, Far: Math.Sqrt((b.Yaw - yaw) * (b.Yaw - yaw) / 2.25 + (b.Pitch - pitch) * (b.Pitch - pitch))))
                    .Where(b => b.Far <= BaselineDeg).OrderBy(b => b.Far).Take(BaselineSteps).ToList();
                // two dots' glances, or one relaxed hold, which is what it is there for
                double baseline = near.Count < BaselineMin && !near.Any(b => b.Held) ? 0 : near.Sum(b => b.Lid / (b.Far + 2)) / near.Sum(b => 1 / (b.Far + 2));
                if (baseline <= 0.05 || r.Lid[e].Count < MinSamples) { both = false; continue; }
                // the upper quartile: widening for part of the prompt counts
                most = Math.Max(most, Quantile(r.Lid[e], 0.75) / baseline);
            }
            if (most >= WideDoneFrom) return Done;
            return both && most < WideMissedBelow ? Missed("Your eyes didn't open any wider.") : default;
        }

        static double Quantile(List<double> values, double q)
        {
            var v = values.OrderBy(x => x).ToList();
            return v[(int)Math.Round(q * (v.Count - 1))];
        }

        /// <summary>The wearer may have refitted the headset: the relaxed baseline and the attempts not yet judged are forgotten.</summary>
        public void Reset()
        {
            lock (sync)
            {
                queue.Clear();
                closed.UnionWith(runs.Keys);
                runs.Clear();
                for (int e = 0; e < 2; e++) { relaxed[e].Clear(); seenOpen[e] = false; }
            }
        }

        public void Dispose()
        {
            lock (sync)
            {
                if (disposed) return;
                disposed = true;
                queue.Clear();
                Monitor.PulseAll(sync);
            }
            worker.Join(1000);
        }
    }
}
