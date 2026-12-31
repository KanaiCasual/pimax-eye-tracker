// Eye tracking: the step runner behind the recording (EyeRecording) and the calibration sections and checks (EyeSection): the
// timeline, pauses between the parts, pause and resume, retakes, the voice and beeps, and the frames kept for training.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;

namespace DreamAirEye.Eye
{
    public enum EyePromptVerdict { Unknown, Done, Missed }

    public struct EyePromptResult
    {
        public EyePromptVerdict Verdict;
        /// <summary>Short spoken and shown reason, e.g. "Your left eye stayed open."</summary>
        public string Say;
    }

    /// <summary>Judges from the camera frames whether a prompt was done.</summary>
    public interface IEyePromptCheck : IDisposable
    {
        /// <summary>A recorded frame of the step; any camera thread, returns at once.</summary>
        void Offer(int eye, GrayFrame frame, EyeStep step, int stepIndex, double inStep);
        /// <summary>When the step ended; never blocks more than 50 ms; Unknown when unsure.</summary>
        EyePromptResult Finish(EyeStep step, int stepIndex);
        /// <summary>The wearer may have refitted the headset.</summary>
        void Reset();
    }

    /// <summary>
    /// A list of <see cref="EyeStep"/>s driven by the headset display: <see cref="Advance"/> about 20 times a second, frames on the
    /// camera threads, labelled with the step at their arrival time and the dot as shown. A pause step (<see cref="EyeStep.Wait"/>)
    /// holds until the user continues; the steps after it start from that moment.
    ///
    /// A part starts at a pause of phase intro or break. <see cref="Back"/> pauses; continuing then starts the current part again.
    /// Steps are never run twice under one index: the abandoned ones are discarded (their rows leave labels.csv when the recording
    /// closes) and fresh ones are appended, so a step's index stays its position in meta.json's step list.
    /// </summary>
    public abstract class EyeScriptRun : IEyeScript
    {
        public const int MaxRetakes = 8;
        /// <summary>How long into a user's pause the keyboard stops counting unless the app is in front (<see cref="KeyCounts"/>).</summary>
        public const double KeyGraceS = 5.0;
        /// <summary>A back this soon after the pause began is ignored: two quick presses must not delete a recording.</summary>
        public const double EndAfterS = 1.0;
        /// <summary>A camera silent this long during a prompt pauses the run.</summary>
        public const double CameraStallS = 3.0;
        const string RetakePhase = "retake";
        const double RetakeNoticeS = 1.5;

        /// <summary>
        /// Whether Enter, Backspace or Esc seen outside the app's windows counts: they are watched whatever has the focus. A user who
        /// paused is likely typing, so <see cref="KeyGraceS"/> into a pause they stop counting. A scheduled break can last as long as
        /// it likes while the user wears the headset, so there they count in the window that was in front when it began (the game,
        /// SteamVR), and in no other.
        /// </summary>
        public static bool KeyCounts(bool waiting, double pausedSince, double now, bool appInFront, IntPtr foreground, IntPtr atBreak) =>
            appInFront || (!double.IsNaN(pausedSince) ? now - pausedSince < KeyGraceS : !waiting || foreground == atBreak);

        protected readonly List<EyeStep> steps;
        protected readonly EyeRecorderSettings rc;
        protected readonly object sync = new object();
        readonly IEyeCues cues;
        readonly IEyePromptCheck check;
        protected List<double> starts;
        /// <summary>Each step's length: its Duration, a pause's time until the user continued (infinite while it waits).</summary>
        List<double> durs;
        /// <summary>Each step's place in the script as given (-1: a retake notice), so a prompt is retaken only once.</summary>
        readonly List<int> origin;
        readonly HashSet<int> discarded = new HashSet<int>(), retaken = new HashSet<int>();
        int index = -1, continues, waitBase, pausedStep, retakes;
        bool paused, announced, finished;
        string pauseReason;
        double pausedSince = double.NaN;
        /// <summary>When each camera last delivered, and since when the run has been expecting pictures.</summary>
        readonly double[] lastFrame = { double.NaN, double.NaN };
        double expectingSince;
        /// <summary>Steps of the categories that ended up without pictures from both eyes: left out like abandoned ones.</summary>
        readonly HashSet<int> unpictured = new HashSet<int>();
        /// <summary>The time of the last <see cref="Advance"/>, and how long the current step's clock has waited for the voice (<see cref="EyeProtocol.VoiceHold"/>).</summary>
        double lastAdvance = double.NaN, voiceHeld;
        string prevPhase;
        HashSet<string> beeped = new HashSet<string>();
        // the dot as the prompt last showed it (a moving dot's row must carry the place it was shown at, not where it has since moved)
        (double Yaw, double Pitch)? shownTarget;
        int shownIndex = -1;

        // keeping the frames for training
        readonly string sessionsDir;
        protected readonly double ipdMm;
        readonly IEyeFrameSource[] readers;
        readonly long[] lastSeq = { -1, -1 };
        readonly double[] lastSaved = { double.NegativeInfinity, double.NegativeInfinity };
        protected readonly bool[] seen = new bool[2];
        readonly double minGap;
        protected double tSession;
        protected DateTime startedAt;
        protected EyeSessionWriter writer;
        protected bool ended;

        /// <param name="sessionsDir">Where to keep the frames for training; null: not kept.</param>
        /// <param name="left">The cameras; null in tests, which call <see cref="OnFrame(int,long,double,byte[])"/> themselves.</param>
        /// <param name="check">Judges each recorded prompt; a missed one is run again. Disposed with the run.</param>
        protected EyeScriptRun(List<EyeStep> steps, EyeRecorderSettings rc, IEyeCues cues, string sessionsDir, double ipdMm,
            IEyeFrameSource left, IEyeFrameSource right, IEyePromptCheck check)
        {
            this.steps = steps; this.rc = rc; this.cues = cues; this.sessionsDir = sessionsDir; this.ipdMm = ipdMm; this.check = check;
            origin = Enumerable.Range(0, steps.Count).ToList();
            minGap = rc.SaveFpsCap > 0 ? 1.0 / rc.SaveFpsCap - 0.002 : 0.0;
            readers = new[] { left, right };
            if (sessionsDir != null)
            {
                if (left != null) left.FrameArrived += LeftArrived;
                if (right != null) right.FrameArrived += RightArrived;
            }
        }

        public abstract string Name { get; }
        /// <summary>The frames are kept for training.</summary>
        protected bool Kept => sessionsDir != null;
        public string Progress { get; protected set; }
        public bool Waiting { get; private set; }
        /// <summary>The user paused (<see cref="Back"/>); <see cref="Continue"/> starts the current part again.</summary>
        public bool Paused => paused;
        public double PausedSince => pausedSince;
        /// <summary>The time, on <see cref="Advance"/>'s clock: <see cref="Back"/> latches the step at the moment it is accepted.</summary>
        public Func<double> Clock = () => EyeEngine.Now;
        public void Continue() => Interlocked.Increment(ref continues);
        public string Folder => writer?.Folder;
        /// <summary>Prompts run again because the check saw them missed.</summary>
        public int Retakes => retakes;

        /// <summary>
        /// The first back pauses. False (the caller then ends the script) before the start and for a back <see cref="EndAfterS"/> or
        /// more into the pause; an earlier one, and one after the last step was reached, is taken and ignored.
        /// </summary>
        public bool Back()
        {
            lock (sync)
            {
                if (finished) return true;
                if (ended || starts == null) return false;
                double now = Clock();
                if (paused) return now - pausedSince < EndAfterS;
                Latch(now, null);
                return true;
            }
        }

        /// <summary>Under the lock: paused at the step running now, whatever the display has shown of it.</summary>
        void Latch(double now, string reason)
        {
            // by time, not only by what was entered: a step begun since the last Advance may already have rows
            pausedStep = Math.Min(Math.Max(index, Current(now)), steps.Count - 1);
            paused = true; pausedSince = now; pauseReason = reason; announced = false; Waiting = true;
            waitBase = Volatile.Read(ref continues);
        }

        /// <summary>A recorded step's labels say nothing about an attempt that was abandoned.</summary>
        protected bool Discarded(int i) => discarded.Contains(i);

        // ------------------------------------------------------------ the timeline

        /// <summary>A prompt to show instead while the run cannot start yet; null when it can.</summary>
        protected virtual EyePrompt? NotReady(double now) => null;

        protected virtual void Begin(double now)
        {
            var st = new List<double>(steps.Count);
            var du = steps.Select(s => s.Wait ? double.PositiveInfinity : s.Duration).ToList();
            double acc = now;
            for (int i = 0; i < steps.Count; i++) { st.Add(acc); acc += du[i]; }
            lock (sync) { tSession = expectingSince = now; durs = du; starts = st; }
        }

        /// <summary>The step running at <paramref name="now"/> (steps.Count when all are done).</summary>
        int Current(double now)
        {
            int i = 0;
            while (i < steps.Count && now >= starts[i] + durs[i]) i++;
            return i;
        }

        public (double Yaw, double Pitch, double DistM)? DotAt(double now)
        {
            lock (sync)
            {
                if (starts == null || paused) return null;
                int i = Current(now);
                if (i >= steps.Count || steps[i].Wait) return null;
                var t = steps[i].TargetAt(now - starts[i]);
                return t.HasValue ? (t.Value.Yaw, t.Value.Pitch, steps[i].DistM) : ((double, double, double)?)null;
            }
        }

        public EyePrompt Advance(double now)
        {
            if (starts == null)
            {
                var waiting = NotReady(now);
                if (waiting.HasValue) return waiting.Value;
                Begin(now);
            }
            if (paused)
            {
                if (!announced) Announce();
                if (Volatile.Read(ref continues) == waitBase) return PausedPrompt();
                Resume(now);
            }
            int i = Current(now);
            if (CamerasStopped(now, i))
            {
                lock (sync) if (!paused) Latch(now, "The eye cameras stopped.");
                Announce();
                return PausedPrompt();
            }
            if (i > index && Missed(out string why) && RetakeStep(now, why)) i = Current(now);
            Enter(i);
            // A pause the user has answered (a press made while it was up): it ends now and the steps after it start from here.
            if (i < steps.Count && steps[i].Wait && Volatile.Read(ref continues) != waitBase)
            {
                lock (sync)
                {
                    durs[i] = Math.Max(0, now - starts[i]);
                    for (int j = i + 1; j < steps.Count; j++) starts[j] = starts[j - 1] + durs[j - 1];
                }
                i = Current(now);
                Enter(i);
            }
            Waiting = paused || i < steps.Count && steps[i].Wait;
            if (i >= steps.Count)
            {
                lock (sync) finished = !paused; // a back accepted before this wins
                if (finished) return new EyePrompt { Done = true };
                Announce();
                return PausedPrompt();
            }
            var step = steps[i];
            if (step.Wait) return new EyePrompt { Text = step.Text, Status = Status(i), Inputs = new[] { EyeProtocol.ContinueLine, EyeProtocol.PauseLine } };
            double ts = now - starts[i];
            // the instructions are heard in full first: while the voice speaks, this step and every later one start later by the time
            // it takes; the get-ready countdown then runs, and the action starts when it ends
            double dt = double.IsNaN(lastAdvance) ? 0 : now - lastAdvance;
            lastAdvance = now;
            double hold = EyeProtocol.VoiceHold(cues, step, ts, dt, ref voiceHeld);
            if (hold > 0)
            {
                lock (sync) for (int j = i; j < steps.Count; j++) starts[j] += hold;
                ts = now - starts[i];
            }
            bool settle = ts < step.Settle;
            var target = step.TargetAt(ts);
            double scale = step.ShrinkDot && settle && step.Settle > 0 ? 1.0 + 2.0 * (1.0 - ts / step.Settle) : 1.0;
            string countdown = hold > 0 ? EyeProtocol.ListenText : EyeProtocol.CountdownText(step, ts);
            if (step.BeepStart && !settle && beeped.Add("start")) cues?.Beep(520, 120);
            EyeProtocol.GuideTone(step, ts, cues);
            EyeProtocol.CountdownTicks(step, ts, beeped, cues);
            foreach (var frac in step.BeepsAt)
            {
                double tb = step.Settle + frac * (step.Duration - step.Settle);
                if (tb <= ts && beeped.Add("at" + frac.ToString("R", CultureInfo.InvariantCulture)))
                {
                    cues?.Beep(760, 150);
                    if (step.SayMid != null) cues?.Say(step.SayMid);
                }
            }
            lock (sync) { shownTarget = target; shownIndex = i; }
            double lid = EyeProtocol.GuideLevel(step, ts);
            return new EyePrompt
            {
                Text = step.Text, Countdown = countdown, HasDot = target.HasValue, Background = step.Background, DotDistM = step.DistM,
                Yaw = target?.Yaw ?? 0, Pitch = target?.Pitch ?? 0, DotScale = scale, HasLid = !double.IsNaN(lid), Lid = double.IsNaN(lid) ? 0 : lid,
                Arrow = step.Arrow, ArrowPhase = EyeProtocol.ArrowPhase(step, ts), Status = Status(i), Inputs = new[] { EyeProtocol.PauseLine },
            };
        }

        /// <summary>Whether every new step's line is spoken; false: a run of dots of one phase says it once.</summary>
        protected virtual bool SayEveryStep => false;

        /// <summary>Steps that ended since the last call get their end beeps; a new step its voice prompt (a pause also its wait).</summary>
        void Enter(int i)
        {
            while (index < i)
            {
                if (index >= 0 && steps[index].BeepEnd && !discarded.Contains(index)) cues?.Beep(990, 180);
                index++;
                beeped = new HashSet<string>();
                voiceHeld = 0;
                if (index >= steps.Count) break;
                var s = steps[index];
                if (SayEveryStep || s.Kind != "fixation" || s.Phase != prevPhase || s.SayAlways) cues?.Say(s.Say ?? s.Text.Replace("...", ".").Replace("\n", " "));
                prevPhase = s.Phase;
                string status = Status(index);
                string head = Name + (status.Length > 0 ? " · " + status : "");
                if (s.Wait)
                {
                    waitBase = Volatile.Read(ref continues);
                    Progress = head + " · waiting: Continue here, or Enter or A · Pause or Stop";
                }
                else
                {
                    double left = 0;
                    for (int k = index; k < steps.Count; k++) if (!steps[k].Wait && !discarded.Contains(k)) left += steps[k].Duration;
                    Progress = head + " · " + (left >= 90 ? (int)Math.Ceiling(left / 60.0) + " min" : (int)Math.Ceiling(left) + " s") + " left · Pause: Backspace or B";
                }
            }
        }

        /// <summary>During a recorded prompt, a camera that delivers (or delivered) has been silent for <see cref="CameraStallS"/>.</summary>
        bool CamerasStopped(double now, int i)
        {
            lock (sync)
            {
                if (!Kept || i >= steps.Count || steps[i].Wait || !steps[i].Record) { expectingSince = now; return false; }
                for (int e = 0; e < 2; e++)
                {
                    if (readers[e] == null && double.IsNaN(lastFrame[e])) continue; // a test without this camera
                    double since = double.IsNaN(lastFrame[e]) ? expectingSince : Math.Max(lastFrame[e], expectingSince);
                    if (now - since > CameraStallS) return true;
                }
                return false;
            }
        }

        // ------------------------------------------------------------ parts

        bool StartsPart(int i) => steps[i].Wait && (steps[i].Phase == "intro" || steps[i].Phase == "break") && !discarded.Contains(i);

        /// <summary>The step the part of step <paramref name="i"/> starts at; the first live step in a script without such pauses.</summary>
        int PartStart(int i)
        {
            for (int k = i; k >= 0; k--) if (StartsPart(k)) return k;
            int first = 0;
            while (first < i && discarded.Contains(first)) first++;
            return first;
        }

        /// <summary>The part's place, its number of parts, the category it asks for (null: none) and, on a prompt, which prompt of how many.</summary>
        (int Part, int Parts, string Category, int Prompt, int Prompts) Where(int i)
        {
            int start = PartStart(i), parts = 0, part = 0, prompt = 0, prompts = 0;
            for (int k = 0; k < steps.Count; k++)
                if (StartsPart(k)) { parts++; if (k <= i) part++; }
            string category = steps[i].Category;
            for (int k = start; k < steps.Count && (k == start || !StartsPart(k)); k++)
            {
                if (discarded.Contains(k)) continue;
                var s = steps[k];
                category = category ?? s.Category;
                if (s.Wait || s.Kind == "message") continue;
                prompts++;
                if (k <= i) prompt++;
            }
            if (steps[i].Wait || steps[i].Kind == "message") prompt = 0;
            return (Math.Max(1, part), Math.Max(1, parts), category, prompt, prompts);
        }

        /// <summary>"Category 3 of 12 · Squint · prompt 4 of 24" (a session without categories: "Part 2 of 5 · …").</summary>
        string Status(int i)
        {
            var w = Where(i);
            var text = new List<string>();
            if (w.Parts > 1) text.Add((w.Category != null ? "Category " : "Part ") + w.Part + " of " + w.Parts);
            if (w.Category != null) text.Add(EyeCategories.Name(w.Category));
            if (w.Prompt > 0) text.Add("prompt " + w.Prompt + " of " + w.Prompts);
            return string.Join(" · ", text);
        }

        // ------------------------------------------------------------ pause, resume, retake

        void Announce()
        {
            announced = true; Waiting = true;
            string why = pauseReason == null ? "" : pauseReason + " ";
            cues?.Say(why + "Paused.");
            string status = Status(pausedStep);
            Progress = Name + (status.Length > 0 ? " · " + status : "") + " · " + why + "paused: Continue goes back to the start of " + PartName(pausedStep) + " · Stop ends it";
        }

        /// <summary>What Continue goes back to the start of, from a pause at step <paramref name="i"/>.</summary>
        string PartName(int i)
        {
            var w = Where(i);
            // one start pause over many categories (Check everything): all of it runs again, not just the category running
            if (w.Parts == 1 && steps.Where((s, k) => !discarded.Contains(k) && s.Category != null).Select(s => s.Category).Distinct().Count() > 1)
                return Kept ? "the whole recording" : "the whole check";
            return w.Category != null ? EyeCategories.Name(w.Category) : "this part";
        }

        /// <summary>What ending a paused run does, for the paused screen.</summary>
        string EndLine => (Kept ? "End and delete this recording" : "End this check") + ":\n" + EyeProtocol.BackInputs;

        EyePrompt PausedPrompt() => new EyePrompt
        {
            Text = (pauseReason == null ? "" : pauseReason + " ") + "Paused\nContinue goes back to the start of " + PartName(pausedStep) + ".",
            Status = Status(pausedStep),
            Inputs = new[] { EyeProtocol.ContinueLine, EndLine, "After " + KeyGraceS + " s the keyboard counts only in the app's main window." },
        };

        void Resume(double now)
        {
            Restart(PartStart(pausedStep), pausedStep, now, null);
            lock (sync) { paused = false; pausedSince = double.NaN; }
            check?.Reset();
        }

        /// <summary>
        /// Abandons steps <paramref name="from"/>…<paramref name="current"/> (the one running now) and appends fresh ones for
        /// <paramref name="from"/> onwards, in place of what had not run, starting at <paramref name="now"/>.
        /// </summary>
        void Restart(int from, int current, double now, EyeStep notice)
        {
            lock (sync)
            {
                var again = new List<(EyeStep Step, int Origin)>();
                if (notice != null) again.Add((notice, -1));
                for (int k = from; k < steps.Count; k++)
                    if (!discarded.Contains(k) && steps[k].Phase != RetakePhase) again.Add((steps[k], origin[k]));
                for (int k = from; k <= current; k++) discarded.Add(k);
                durs[current] = Math.Max(0, now - starts[current]);
                int keep = current + 1, cut = steps.Count - keep;
                steps.RemoveRange(keep, cut); origin.RemoveRange(keep, cut); starts.RemoveRange(keep, cut); durs.RemoveRange(keep, cut);
                double acc = now;
                foreach (var (step, o) in again)
                {
                    steps.Add(step); origin.Add(o); starts.Add(acc); durs.Add(step.Wait ? double.PositiveInfinity : step.Duration);
                    acc += durs[durs.Count - 1];
                }
                index = current;
                shownIndex = -1;
            }
            beeped = new HashSet<string>();
            voiceHeld = 0; lastAdvance = double.NaN; prevPhase = null;
        }

        /// <summary>A recorded prompt just ended: whether the check says it was missed (and it may still be taken again).</summary>
        bool Missed(out string why)
        {
            why = null;
            if (check == null || index < 0 || index >= steps.Count || discarded.Contains(index) || steps[index].Wait || !steps[index].Record) return false;
            var r = check.Finish(steps[index], index);
            why = r.Say;
            return r.Verdict == EyePromptVerdict.Missed && retakes < MaxRetakes && !retaken.Contains(origin[index]);
        }

        /// <summary>
        /// Discards the step just finished (the last one entered) and runs a fresh one next, after a short notice saying why. False
        /// when there is none to take again. A missed prompt's frames must not be trained on as what it asked.
        /// </summary>
        public bool RetakeStep(double now, string why)
        {
            lock (sync) // a back may not land half way
            {
                int from = index;
                if (starts == null || paused || from < 0 || from >= steps.Count || discarded.Contains(from) || steps[from].Wait) return false;
                var missed = steps[from];
                if (missed.BeepEnd) cues?.Beep(990, 180);
                why = why ?? "";
                var notice = EyeProtocol.Message(RetakePhase, RetakeNoticeS, "Let's do that one again" + (why.Length > 0 ? "\n" + why : ""), (why.Length > 0 ? why + " " : "") + "Let's do that one again.");
                notice.Settle = RetakeNoticeS; // the clock waits for the voice
                notice.Category = missed.Category;
                retaken.Add(origin[from]);
                retakes++;
                Restart(from, Math.Max(from, Math.Min(Current(now), steps.Count - 1)), now, notice);
                return true;
            }
        }

        // ------------------------------------------------------------ frames

        void LeftArrived() => Pull(0);
        void RightArrived() => Pull(1);

        void Pull(int eye)
        {
            var (seq, t, jpeg, raw) = EyeSessionWriter.Latest(readers[eye]);
            Save(eye, seq, t, jpeg, raw);
        }

        /// <summary>A JPEG frame (eye 0 left, 1 right) that arrived at <paramref name="t"/> (Stopwatch seconds).</summary>
        public void OnFrame(int eye, long seq, double t, byte[] jpeg) => Save(eye, seq, t, jpeg, null);

        /// <summary>The step at time t and the time into it; -1 before the start or after the end.</summary>
        protected int StepAt(double t, out double inStep)
        {
            inStep = 0;
            if (starts == null || t < tSession) return -1;
            for (int i = 0; i < steps.Count; i++)
                if (t < starts[i] + durs[i])
                {
                    if (t < starts[i] && !ClampToStep) return -1;
                    inStep = Math.Max(0, t - starts[i]);
                    return i;
                }
            return -1;
        }

        /// <summary>A frame just before a step the voice pushed back: true, it counts as the step's start; false, it is left out.</summary>
        protected virtual bool ClampToStep => true;

        /// <summary>Opens the session folder (named for the start time).</summary>
        protected EyeSessionWriter NewWriter()
        {
            startedAt = DateTime.Now;
            string name = startedAt.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture);
            string folder = Path.Combine(sessionsDir, name);
            for (int k = 2; Directory.Exists(folder); k++) folder = Path.Combine(sessionsDir, name + "_" + k);
            return new EyeSessionWriter(folder);
        }

        void Save(int eye, long seq, double t, byte[] jpeg, GrayFrame raw)
        {
            if (sessionsDir == null || (jpeg == null && raw == null)) return;
            EyeSessionRow row;
            EyeSessionWriter w;
            EyeStep step;
            int i;
            double inStep;
            lock (sync)
            {
                seen[eye] = true;
                if (ended || seq == lastSeq[eye]) return;
                lastSeq[eye] = seq;
                lastFrame[eye] = t;
                if (paused) return;
                i = StepAt(t, out inStep);
                if (i < 0 || !steps[i].Record || t - lastSaved[eye] < minGap) return;
                w = writer ?? (writer = NewWriter());
                lastSaved[eye] = t;
                step = steps[i];
                var target = i == shownIndex && step.Path != null ? shownTarget : step.TargetAt(inStep);
                row = new EyeSessionRow
                {
                    StreamSeq = seq, TSession = t - tSession, StepIndex = i, Kind = step.Kind, Phase = step.Phase, Settle = inStep < step.Settle,
                    Labels = step.LabelsAt(inStep), TargetDist = step.DistM,
                };
                if (target.HasValue)
                {
                    var (x, y) = EyeGeometry.DotPosition(target.Value.Yaw, target.Value.Pitch, step.DistM);
                    var (hy, hp) = EyeGeometry.HeadAngles(x, y, step.DistM);
                    row.TargetYaw = hy; row.TargetPitch = hp; row.TargetX = x; row.TargetY = y; row.PanelYaw = target.Value.Yaw; row.PanelPitch = target.Value.Pitch;
                }
            }
            w.Put(eye, jpeg, raw, row);
            if (raw != null) check?.Offer(eye, raw, step, i, inStep);
        }

        // ------------------------------------------------------------ the end

        /// <summary>Stops taking frames; false when already ended.</summary>
        protected bool Stop()
        {
            lock (sync)
            {
                if (ended) return false;
                ended = true;
            }
            if (readers[0] != null) readers[0].FrameArrived -= LeftArrived;
            if (readers[1] != null) readers[1].FrameArrived -= RightArrived;
            check?.Dispose();
            return true;
        }

        protected string CameraError => readers[0]?.Error ?? readers[1]?.Error;

        /// <summary>What closing a recording found.</summary>
        protected sealed class Closed
        {
            /// <summary>Why the files must not be trained on (frames not written, or abandoned rows still in labels.csv); null when they are whole and clean.</summary>
            public string Unclean;
            /// <summary>No category got pictures from both eyes: there is nothing to keep.</summary>
            public bool Nothing;
            /// <summary>The categories left out for want of pictures, and what to tell the user about them ("" for none).</summary>
            public string Missing = "";
        }

        /// <summary>
        /// Closes the writer and takes out of labels.csv the abandoned attempts and, of a run that reached its end, the categories
        /// that were asked for but not pictured by both cameras (a camera that stopped over a restart).
        /// </summary>
        protected Closed CloseWriter(bool aborted)
        {
            var closed = new Closed { Unclean = writer.Close() };
            if (aborted || closed.Unclean != null) return closed;
            var asked = Enumerable.Range(0, steps.Count).Where(i => steps[i].Record && !steps[i].Wait && !discarded.Contains(i))
                .GroupBy(i => EyeCategories.Of(steps[i]) ?? "").ToList();
            var empty = asked.Where(g => g.Aggregate(0, (eyes, i) => eyes | writer.Pictured(i)) != 3).ToList();
            foreach (var g in empty)
            {
                unpictured.UnionWith(g);
                // its break too: a step that names the category would still advertise it
                if (g.Key.Length > 0) unpictured.UnionWith(Enumerable.Range(0, steps.Count).Where(i => !discarded.Contains(i) && EyeCategories.Of(steps[i]) == g.Key));
            }
            closed.Nothing = empty.Count == asked.Count;
            if (closed.Nothing) return closed;
            var names = empty.Where(g => g.Key.Length > 0).Select(g => EyeCategories.Name(g.Key)).ToList();
            if (names.Count > 0) closed.Missing = " No pictures from both eyes for " + string.Join(", ", names) + ", so " + (names.Count == 1 ? "it was" : "they were") + " left out.";
            if (discarded.Count + unpictured.Count > 0) closed.Unclean = writer.Discard(new HashSet<int>(discarded.Concat(unpictured)));
            return closed;
        }

        /// <summary>meta.json "steps": one per index, the abandoned ones kept in place, unrecorded and of no category.</summary>
        protected List<Dictionary<string, object>> StepsMeta() => steps.Select((s, k) =>
        {
            bool gone = discarded.Contains(k) || unpictured.Contains(k);
            var d = new Dictionary<string, object>
            {
                ["phase"] = s.Phase, ["kind"] = s.Kind, ["category"] = gone ? null : EyeCategories.Of(s), ["duration"] = double.IsInfinity(durs[k]) ? 0.0 : durs[k], ["settle"] = s.Settle,
                ["target"] = s.Target.HasValue ? new object[] { s.Target.Value.Yaw, s.Target.Value.Pitch } : null, ["record"] = s.Record && !gone,
                ["dist_m"] = s.DistM, ["background"] = s.Background,
            };
            if (gone) d["discarded"] = true;
            return d;
        }).ToList();

        public abstract void End(bool aborted, string reason);
    }
}
