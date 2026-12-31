// Eye tracking: the recording script, the head-locked dot geometry and the quick calibration.
// The script started as a port of Dream Air Eye Tracking's (eyetrack/protocol.py, dataset.py eye_gaze, live.py
// quick_calibrate), Copyright (C) 2026 Venti FBT LLC, used with the copyright holder's permission (see ATTRIBUTION.txt); it is
// The app's own now (longer off-axis dots, an outer-ring pass, two winks per side, labelled squints, more closed and blink
// prompts). The app shows the dots fixed to the headset (design §7), so a dot's direction from the head is exact without a head pose.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace DreamAirEye.Eye
{
    /// <summary>
    /// The recording settings (meta.json "config" "recorder", under the original's key names): the grid ±25° in yaw and ±20° in
    /// pitch, 7×5. That is about as far as the Dream Air's cameras still see the iris; the app tried ±30° and the tracking stopped
    /// moving past about these angles anyway.
    /// </summary>
    public sealed class EyeRecorderSettings
    {
        public double SaveFpsCap = 60, GridYawDeg = 25, GridPitchDeg = 20;
        public int GridCols = 7, GridRows = 5;
        /// <summary>
        /// Each dot 0.7 s to get there and 1.5 s recorded (the held-out error still fell up to 1.6 s); eyelid holds 3 s to get
        /// ready and 3.5 s recorded, winks 2 s and 4.5 s (the eye shuts 1.5–2.5 s in, so more of the steady wink is recorded).
        /// </summary>
        public double FixationSettleS = 0.7, FixationRecordS = 1.5, PursuitSeconds = 20, EyelidSettleS = 3.0, EyelidStepS = 3.5,
            WinkSettleS = 2.0, WinkStepS = 4.5, BlinkNaturalS = 6.0, RampSeconds = 8.0;
        /// <summary>
        /// Each headset push (<see cref="EyeProtocol.SlipPush"/>): 3.5 s to hear and read which way (voice, arrow, ticks), then 5.5 s
        /// recorded: slide the headset slowly that way for the first half (a beep starts it), let it come back for the second (a beep).
        /// </summary>
        public double SlipSettleS = 3.5, SlipStepS = 5.5;
        /// <summary>
        /// Smiles and laughs (<see cref="EyeProtocol.FaceHolds"/>): 2.5 s to get ready, 3 s recorded. The bright dots
        /// (<see cref="EyeProtocol.BrightGrid"/>): the background at 80 % white, 3 s for the pupils to shrink before the first dot.
        /// The close dots (<see cref="EyeProtocol.NearDots"/>): 0.5 m away, ±10°, 1 s to turn the eyes in. The jumping dot
        /// (<see cref="EyeProtocol.Saccades"/>): a jump every 1.2 s (0.7 s was too fast to follow), the first 0.3 s of each left unlabelled, for 22 s.
        /// </summary>
        public double FaceSettleS = 2.5, FaceStepS = 3.0, BrightLevel = 0.8, BrightAdaptS = 3.0, NearDistM = 0.5, NearDeg = 10, NearSettleS = 1.0,
            SaccadeStepS = 1.2, SaccadeSettleS = 0.3, SaccadeSeconds = 22;
        /// <summary>
        /// The eyebrow raises and frowns (<see cref="EyeProtocol.BrowBlock"/>): 2 s to get ready (short prompts, the pause before
        /// them says the rest), 3 s recorded.
        /// </summary>
        public double BrowSettleS = 2.0, BrowStepS = 3.0;
        public bool Voice = true, BrowPrompts = true;

        public EyeRecorderSettings Clone() => (EyeRecorderSettings)MemberwiseClone();

        /// <summary>The settings under the original's key names and the app's own (meta.json "config").</summary>
        public Dictionary<string, object> ToDictionary() => new Dictionary<string, object>
        {
            ["save_fps_cap"] = SaveFpsCap, ["overlay_distance_m"] = EyeGeometry.DotDistanceM, ["grid_yaw_deg"] = GridYawDeg,
            ["grid_pitch_deg"] = GridPitchDeg, ["grid_cols"] = GridCols, ["grid_rows"] = GridRows, ["fixation_settle_s"] = FixationSettleS,
            ["fixation_record_s"] = FixationRecordS, ["pursuit_seconds"] = PursuitSeconds, ["eyelid_settle_s"] = EyelidSettleS,
            ["eyelid_step_s"] = EyelidStepS, ["wink_settle_s"] = WinkSettleS, ["wink_step_s"] = WinkStepS, ["blink_natural_s"] = BlinkNaturalS,
            ["ramp_seconds"] = RampSeconds, ["slip_settle_s"] = SlipSettleS, ["slip_step_s"] = SlipStepS,
            ["face_settle_s"] = FaceSettleS, ["face_step_s"] = FaceStepS, ["bright_level"] = BrightLevel, ["bright_adapt_s"] = BrightAdaptS,
            ["near_dist_m"] = NearDistM, ["near_deg"] = NearDeg, ["near_settle_s"] = NearSettleS, ["saccade_step_s"] = SaccadeStepS,
            ["saccade_settle_s"] = SaccadeSettleS, ["saccade_seconds"] = SaccadeSeconds, ["brow_settle_s"] = BrowSettleS, ["brow_step_s"] = BrowStepS,
            ["voice"] = Voice,
            ["brow_prompts"] = BrowPrompts, ["head_locked"] = true,
        };
    }

    /// <summary>Label values of one frame (protocol.py Step.labels_at); NaN = unknown.</summary>
    public struct EyeLabels
    {
        public double OpennessL, OpennessR, Squint, Wide, BrowUp, BrowDown, GazeValidL, GazeValidR;
    }

    /// <summary>One step of the script (protocol.py Step).</summary>
    public sealed class EyeStep
    {
        public string Kind, Phase, Text = "";
        public double Duration, Settle;
        /// <summary>(yaw, pitch) in degrees on the prompt panel; null for none.</summary>
        public (double Yaw, double Pitch)? Target;
        /// <summary>Pursuit: time since the step started → (yaw, pitch).</summary>
        public Func<double, (double Yaw, double Pitch)> Path;
        public double OpennessL = double.NaN, OpennessR = double.NaN, Squint, Wide, BrowUp, BrowDown, GazeValidL = 1, GazeValidR = 1;
        /// <summary>Label name ("openness" sets both eyes) → [(fraction of the recorded part, value)].</summary>
        public Dictionary<string, (double F, double V)[]> Ramps = new Dictionary<string, (double, double)[]>();
        public string Say, SayMid;
        /// <summary>Said on entry even when the step before is of the same phase (a headset push says its direction each time).</summary>
        public bool SayAlways;
        /// <summary>
        /// A headset push's direction, 1 left, 2 right, 3 up, 4 down (as the wearer sees it, an index into <see cref="EyeProtocol.SlipDirections"/> + 1);
        /// 0 for no arrow. The headset shows the arrow (<see cref="EyePrompt.Arrow"/>).
        /// </summary>
        public int Arrow;
        public double[] BeepsAt = new double[0];
        public bool BeepStart, BeepEnd, Record = true, ShrinkDot;
        /// <summary>A pause: it lasts until the user continues (<see cref="IEyeScript.Continue"/>); <see cref="Duration"/> is 0.</summary>
        public bool Wait;
        /// <summary>
        /// The headset shows an eyelid picture at the step's openness label (<see cref="EyeProtocol.GuideLevel"/>), so the user can
        /// match a level or follow a ramp; a ramp also ticks with a tone that falls as the lids close (heard with the eyes shut).
        /// </summary>
        public bool LidGuide;
        /// <summary>The background while the step runs: 0 black (every step but the bright dots) … 1 white.</summary>
        public double Background;
        /// <summary>How far away the dot is shown, metres (labels.csv target_dist_m): the usual 2 m but for the close dots.</summary>
        public double DistM = EyeGeometry.DotDistanceM;
        /// <summary>The recording category this step belongs to (<see cref="EyeCategories"/>); null for steps of the older kinds of recording, which <see cref="EyeCategories.Of"/> places by phase.</summary>
        public string Category;

        public (double Yaw, double Pitch)? TargetAt(double t) => Path != null ? Path(t) : Target;

        public EyeLabels LabelsAt(double t)
        {
            var o = new EyeLabels { OpennessL = OpennessL, OpennessR = OpennessR, Squint = Squint, Wide = Wide, BrowUp = BrowUp, BrowDown = BrowDown, GazeValidL = GazeValidL, GazeValidR = GazeValidR };
            if (Ramps.Count > 0)
            {
                double span = Math.Max(Duration - Settle, 1e-6);
                double f = Math.Min(1.0, Math.Max(0.0, (t - Settle) / span));
                foreach (var kv in Ramps)
                {
                    double v = EyeProtocol.Interp(kv.Value, f);
                    switch (kv.Key)
                    {
                        case "openness": o.OpennessL = o.OpennessR = v; break;
                        case "squint": o.Squint = v; break;
                        case "wide": o.Wide = v; break;
                        case "brow_up": o.BrowUp = v; break;
                        case "brow_down": o.BrowDown = v; break;
                        case "openness_l": o.OpennessL = v; break;
                        case "openness_r": o.OpennessR = v; break;
                    }
                }
            }
            // an eye that is mostly closed isn't looking at anything
            if (!double.IsNaN(o.OpennessL) && o.OpennessL < 0.6) o.GazeValidL = 0;
            if (!double.IsNaN(o.OpennessR) && o.OpennessR < 0.6) o.GazeValidR = 0;
            return o;
        }
    }

    /// <summary>The recording script: the full session and the top-up.</summary>
    public static class EyeProtocol
    {
        const double NaN = double.NaN;

        /// <summary>
        /// meta.json config "label_version": 2 = every step states its own labels (squints openness 0.6 (and, since 2026-12-21, their gaze; before, none), the winks'
        /// open eye), so the app's trainer (dae_eye.data) adds no label rules of its own; older sessions get them.
        /// </summary>
        public const int LabelVersion = 2;

        /// <summary>Piecewise-linear value at fraction f.</summary>
        public static double Interp((double F, double V)[] keys, double f)
        {
            if (f <= keys[0].F) return keys[0].V;
            for (int i = 0; i + 1 < keys.Length; i++)
                if (f <= keys[i + 1].F) return keys[i].V + (keys[i + 1].V - keys[i].V) * (f - keys[i].F) / Math.Max(keys[i + 1].F - keys[i].F, 1e-9);
            return keys[keys.Length - 1].V;
        }

        static List<double> Linspace(double a, double b, int n)
        {
            if (n == 1) return new List<double> { 0.0 };
            return Enumerable.Range(0, n).Select(i => a + (b - a) * i / (n - 1)).ToList();
        }

        /// <summary>Python's random.shuffle with System.Random (the order is random either way).</summary>
        static void Shuffle<T>(IList<T> list, Random rng)
        {
            for (int i = list.Count - 1; i > 0; i--)
            {
                int j = rng.Next(i + 1);
                var t = list[i]; list[i] = list[j]; list[j] = t;
            }
        }

        /// <summary>A shuffled cols×rows grid of dots within ±yaw by ±pitch (the recording grid when not given).</summary>
        public static List<EyeStep> GazeGrid(EyeRecorderSettings rc, Random rng, int cols = 0, int rows = 0, string tag = "grid", double yawDeg = 0, double pitchDeg = 0)
        {
            cols = cols > 0 ? cols : rc.GridCols; rows = rows > 0 ? rows : rc.GridRows;
            yawDeg = yawDeg > 0 ? yawDeg : rc.GridYawDeg; pitchDeg = pitchDeg > 0 ? pitchDeg : rc.GridPitchDeg;
            var pts = (from y in Linspace(-yawDeg, yawDeg, cols) from p in Linspace(-pitchDeg, pitchDeg, rows) select (y, p)).ToList();
            Shuffle(pts, rng);
            return Fixations(rc, pts, tag);
        }

        /// <summary>
        /// A second pass over the grid's outer ring (|yaw| or |pitch| at the grid's edge), shuffled: off-axis gaze is where the
        /// errors are largest, so it gets twice the dots. Its own phase, so the trainer can say when the edge is weak.
        /// </summary>
        public static List<EyeStep> OuterRing(EyeRecorderSettings rc, Random rng, string tag = "grid_edge")
        {
            var pts = (from y in Linspace(-rc.GridYawDeg, rc.GridYawDeg, rc.GridCols) from p in Linspace(-rc.GridPitchDeg, rc.GridPitchDeg, rc.GridRows)
                       where Math.Abs(Math.Abs(y) - rc.GridYawDeg) < 1e-9 || Math.Abs(Math.Abs(p) - rc.GridPitchDeg) < 1e-9 select (y, p)).ToList();
            Shuffle(pts, rng);
            return Fixations(rc, pts, tag);
        }

        /// <summary>The rings of <see cref="InnerRing"/>: degrees from the centre.</summary>
        public static readonly double[] InnerRadiiDeg = { 4, 7 };

        /// <summary>
        /// Dots near the centre, 8 directions on each ring (<see cref="InnerRadiiDeg"/>), shuffled, phase grid_inner. The grid's
        /// nearest dots are 8.3° and 10° out while every eyelid prompt is at the centre dot, so the user's recordings held 41 % of their
        /// gaze labels within 3° of the centre and nothing at all 3–8° out: the model pulled small looks away from the centre back onto
        /// it, a dead zone around (0, 0).
        /// </summary>
        public static List<EyeStep> InnerRing(EyeRecorderSettings rc, Random rng, IEnumerable<double> radiiDeg = null, string tag = "grid_inner")
        {
            var pts = (from r in radiiDeg ?? InnerRadiiDeg from k in Enumerable.Range(0, 8)
                       let a = k * Math.PI / 4 select (Math.Round(r * Math.Cos(a), 9), Math.Round(r * Math.Sin(a), 9))).ToList();
            Shuffle(pts, rng);
            return Fixations(rc, pts, tag);
        }

        /// <summary>The moving dot again, small (±8° by ±7°) and through the centre, for the same reason as <see cref="InnerRing"/>.</summary>
        public static List<EyeStep> InnerPursuit(double seconds) => PursuitPath(seconds, 8, 7);

        static List<EyeStep> Fixations(EyeRecorderSettings rc, List<(double, double)> pts, string tag) => pts.Select(t => new EyeStep
        {
            Kind = "fixation", Phase = tag, Duration = rc.FixationSettleS + rc.FixationRecordS, Settle = rc.FixationSettleS,
            Text = "Look at the dot.", Target = t, OpennessL = 1, OpennessR = 1, ShrinkDot = true,
        }).ToList();

        /// <summary>The follow-the-dot steps' get-ready countdown, after the spoken instructions.</summary>
        public const double PursuitSettleS = 3.0;

        public static List<EyeStep> Pursuit(EyeRecorderSettings rc, double seconds) => PursuitPath(seconds, rc.GridYawDeg * 0.9, rc.GridPitchDeg * 0.9);

        static List<EyeStep> PursuitPath(double seconds, double ay, double ap)
        {
            // the dot waits at the centre through the countdown and starts to move at the go
            (double, double) Path(double t0)
            {
                double t = Math.Max(0.0, t0 - PursuitSettleS), k = Math.Min(1.0, t / 1.0); // ease in over the first second
                return (k * ay * Math.Sin(2 * Math.PI * 0.11 * t), k * ap * Math.Sin(2 * Math.PI * 0.17 * t + 0.5));
            }
            return new List<EyeStep> { new EyeStep { Kind = "pursuit", Phase = "pursuit", Duration = seconds, Settle = PursuitSettleS, Text = "Follow the dot with your eyes.", Path = Path, OpennessL = 1, OpennessR = 1, BeepStart = true } };
        }

        /// <summary>The headset push directions of <see cref="SlipPush"/>: (shown, said).</summary>
        public static readonly (string Shown, string Said)[] SlipDirections =
        {
            ("LEFT", "left"), ("RIGHT", "right"), ("UP", "up"), ("DOWN", "down"),
        };

        /// <summary>
        /// Where the headset is pushed (<see cref="SlipPush"/>): the centre and two of the grid's inner dots, upper left and lower
        /// right (a third of the grid's yaw, half its pitch), so slip isn't learnt for one gaze only.
        /// </summary>
        public static (double Yaw, double Pitch)[] SlipTargets(EyeRecorderSettings rc) => new[]
        {
            (0.0, 0.0), (-rc.GridYawDeg / 3, rc.GridPitchDeg / 2), (rc.GridYawDeg / 3, -rc.GridPitchDeg / 2),
        };

        /// <summary>
        /// Slip (phase slip_push): the eyes stay on one dot while the user slowly slides the headset left and lets it back, then
        /// right, up and down, one step each. The dot keeps the gaze label true while the eye moves in the camera image, so the
        /// model learns that a shift with no change of gaze is the headset moving, over the whole push, not only its ends. Each
        /// step says its direction on entry and shows it as an arrow ("slide the headset to the left" is the way it moves, not the
        /// side it is pushed from); a beep starts the slide (ticks 2 s and 1 s before), a second beep says to let it come back, a
        /// third ends the step.
        /// </summary>
        public static List<EyeStep> SlipPush(EyeRecorderSettings rc, IEnumerable<(double Yaw, double Pitch)> targets = null) =>
            (from t in targets ?? SlipTargets(rc) from d in SlipDirections select new EyeStep
            {
                Kind = "fixation", Phase = "slip_push", Duration = rc.SlipSettleS + rc.SlipStepS, Settle = rc.SlipSettleS, Target = t,
                Text = "Keep looking at the dot.\nAt the first beep, slowly slide the headset to the " + d.Shown + ".\nAt the second beep, let it come back.",
                Say = "Slide the headset " + d.Said + " at the beep.", SayMid = "Let it come back.",
                SayAlways = true, Arrow = Array.IndexOf(SlipDirections, d) + 1,
                OpennessL = 1, OpennessR = 1, BeepStart = true, BeepsAt = new[] { 0.5 }, BeepEnd = true,
            }).ToList();

        /// <summary>
        /// What a headset push's arrow shows at <paramref name="ts"/>: 0 none, 1 get ready (the way to slide, dim), 2 slide that way,
        /// 3 let it come back (the arrow turned round).
        /// </summary>
        public static int ArrowPhase(EyeStep step, double ts)
        {
            if (step.Arrow == 0) return 0;
            if (ts < step.Settle) return 1;
            double turn = step.BeepsAt.Length > 0 ? step.Settle + step.BeepsAt[0] * (step.Duration - step.Settle) : step.Duration;
            return ts < turn ? 2 : 3;
        }

        /// <summary>
        /// Dots on a bright background (phase grid_bright): the view turns 80 % white so the pupils shrink, and the model sees small
        /// pupils at known gaze (every other step is on black, where they are wide). 3×3 dots within half the grid, shuffled, dark on
        /// the bright background, with the dots' usual timing; the first also waits <see cref="EyeRecorderSettings.BrightAdaptS"/>
        /// for the pupils (left unlabelled as its settle). Put a pause after it, so the pupils widen again on black.
        /// </summary>
        public static List<EyeStep> BrightGrid(EyeRecorderSettings rc, Random rng)
        {
            var pts = (from y in Linspace(-rc.GridYawDeg / 2, rc.GridYawDeg / 2, 3) from p in Linspace(-rc.GridPitchDeg / 2, rc.GridPitchDeg / 2, 3) select (y, p)).ToList();
            Shuffle(pts, rng);
            var steps = Fixations(rc, pts, "grid_bright");
            foreach (var s in steps) s.Background = rc.BrightLevel;
            steps[0].Settle += rc.BrightAdaptS; steps[0].Duration += rc.BrightAdaptS;
            steps[0].Text = "The screen turns bright. Look at the dot.";
            return steps;
        }

        /// <summary>
        /// The headset off the face (phase no_eye): what the cameras see with no eye in front of them, so the model learns an eye is
        /// not there. One step: the user takes the headset off and rests it on something during its settle; the beep at its end is
        /// the sign to pick it up. Nothing is labelled but "no eye"; the step is of kind "noeye", which the eye finders
        /// (labels_auto.json) leave alone.
        /// </summary>
        public static List<EyeStep> NoEye() => new List<EyeStep>
        {
            new EyeStep
            {
                Kind = "noeye", Phase = "no_eye", Duration = 25, Settle = 10, BeepEnd = true,
                Text = "Take the headset off and rest it on something.\nLeave it until you hear the beep.",
                Say = "Take the headset off and rest it on something. Leave it until you hear the beep.",
            },
        };

        /// <summary>
        /// Close dots (phase grid_near): <see cref="EyeRecorderSettings.NearDistM"/> away instead of 2 m, so the eyes turn in as they
        /// do for something close; the centre and ±<see cref="EyeRecorderSettings.NearDeg"/>° across and up and down, shuffled, with
        /// <see cref="EyeRecorderSettings.NearSettleS"/> to get there. Each eye's gaze label comes from the dot's distance
        /// (labels.csv target_dist_m).
        /// </summary>
        public static List<EyeStep> NearDots(EyeRecorderSettings rc, Random rng)
        {
            double a = rc.NearDeg;
            var pts = new List<(double, double)> { (0.0, 0.0), (-a, 0.0), (a, 0.0), (0.0, a), (0.0, -a) };
            Shuffle(pts, rng);
            return pts.Select(t => new EyeStep
            {
                Kind = "fixation", Phase = "grid_near", Duration = rc.NearSettleS + rc.FixationRecordS, Settle = rc.NearSettleS,
                Text = "Look at the close dot.", Target = t, OpennessL = 1, OpennessR = 1, ShrinkDot = true, DistM = rc.NearDistM,
            }).ToList();
        }

        /// <summary>
        /// The jumping dot (phase saccade): every <see cref="EyeRecorderSettings.SaccadeStepS"/> it jumps to another spot of the grid or
        /// the rings near the centre (random, at least 5° away), for about <paramref name="seconds"/>; each jump is its own step, its
        /// first <see cref="EyeRecorderSettings.SaccadeSettleS"/> (the eye on its way) unlabelled. Teaches fast looks, not only held ones.
        /// </summary>
        public static List<EyeStep> Saccades(EyeRecorderSettings rc, Random rng, double seconds)
        {
            var spots = (from y in Linspace(-rc.GridYawDeg, rc.GridYawDeg, rc.GridCols) from p in Linspace(-rc.GridPitchDeg, rc.GridPitchDeg, rc.GridRows) select (y, p))
                .Concat(from r in InnerRadiiDeg from k in Enumerable.Range(0, 8) let a = k * Math.PI / 4 select (Math.Round(r * Math.Cos(a), 9), Math.Round(r * Math.Sin(a), 9)))
                .ToList();
            int n = Math.Max(1, (int)Math.Round(seconds / rc.SaccadeStepS));
            var steps = new List<EyeStep>();
            (double Y, double P) prev = (double.NaN, double.NaN);
            for (int i = 0; i < n; i++)
            {
                (double, double) t;
                do t = spots[rng.Next(spots.Count)];
                while (!double.IsNaN(prev.Y) && Math.Sqrt((t.Item1 - prev.Y) * (t.Item1 - prev.Y) + (t.Item2 - prev.P) * (t.Item2 - prev.P)) < 5);
                prev = t;
                steps.Add(new EyeStep
                {
                    Kind = "fixation", Phase = "saccade", Duration = rc.SaccadeStepS, Settle = rc.SaccadeSettleS,
                    Text = "Follow the dot as it jumps.", Target = t, OpennessL = 1, OpennessR = 1,
                });
            }
            return steps;
        }

        /// <summary>
        /// Smiles and laughs at the centre dot, eyes open (the cheeks push the lower lids up): smile (squint 0.5), a big laugh
        /// (openness 0.8, squint 0.8) and a smiling wink per side (the winking eye 0 with no gaze, the other 1, squint 0.5).
        /// </summary>
        public static List<EyeStep> FaceHolds(EyeRecorderSettings rc)
        {
            EyeStep Face(string phase, string text, double ol, double or, double squint) => EyelidHold(rc.FaceSettleS, rc.FaceStepS, phase, text, ol, or, squint: squint);
            return new List<EyeStep>
            {
                Face("smile", "SMILE, cheeks up, eyes open. Keep looking at the dot. Relax at the beep.", 1, 1, 0.5),
                Face("laugh", "Big LAUGHING smile, eyes open. Keep looking at the dot. Relax at the beep.", 0.8, 0.8, 0.8),
                Face("smile_wink_left", "SMILE and close your LEFT eye only. Open it at the beep.", 0, 1, 0.5),
                Face("smile_wink_right", "SMILE and close your RIGHT eye only. Open it at the beep.", 1, 0, 0.5),
            };
        }

        /// <summary>
        /// What is said for a phase, short enough to finish before its start beep: the screen has the whole instruction, the voice only the
        /// action (the beeps say when). A line is heard while looking at a dot, so it is kept to about 2.8 words a second of the time
        /// before the beep (<see cref="SpokenWordsFor"/>). Null: say the screen's text.
        /// </summary>
        public static string SpokenLine(string phase)
        {
            switch (phase)
            {
                case "open_relaxed": return "Eyes open and relaxed.";
                case "closed": return "Gently close both eyes.";
                case "closed_tight": return "Close both eyes tightly.";
                case "wink_left": return "Close your left eye.";
                case "wink_right": return "Close your right eye.";
                case "smile_wink_left": return "Smile, and close your left eye.";
                case "smile_wink_right": return "Smile, and close your right eye.";
                case "smile": return "Smile, eyes open.";
                case "laugh": return "Big laughing smile, eyes open.";
                case "squint": return "Squint at the dot.";
                case "wide": return "Widen your eyes.";
                case "look_up_open": return "Look at the high dot.";
                case "look_down_open": return "Look at the low dot.";
                case "brow_up": return "Raise your eyebrows only.";
                case "brow_down": return "Frown: eyebrows down.";
                case "half_closed": return "Match the picture: half open.";
                default: return null;
            }
        }

        /// <summary>The most words a line can have to be said in <paramref name="settleS"/> s, with a moment's room before the ticks and the beep.</summary>
        public static int SpokenWordsFor(double settleS) => (int)Math.Floor(2.8 * (settleS - 0.3));

        /// <summary>
        /// One eyelid hold: <paramref name="s"/> s to get ready, then <paramref name="d"/> s recorded, with the labels the app's
        /// trainer learns from (dae_eye.data). Also the calibration sections' steps, so their frames are labelled the same way.
        /// </summary>
        public static EyeStep EyelidHold(double s, double d, string phase, string text, double ol, double or, double squint = 0, double wide = 0, (double, double)? target = null,
            bool beep = true, double gl = 1, double gr = 1, double browUp = 0, double browDown = 0, string say = null) => new EyeStep
        {
            Kind = "eyelid", Phase = phase, Duration = s + d, Settle = s, Text = text, Say = say ?? SpokenLine(phase), Target = target ?? (0.0, 0.0), OpennessL = ol, OpennessR = or,
            Squint = squint, Wide = wide, GazeValidL = gl, GazeValidR = gr, BrowUp = browUp, BrowDown = browDown, BeepStart = beep, BeepEnd = beep,
        };

        /// <summary>
        /// A slow blink: close over half the recorded part, open over the other half, following the eyelid picture and the falling
        /// then rising tone, so the lids move as evenly as the labels say (unguided, people keep them open, then shut them at once).
        /// </summary>
        public static EyeStep SlowBlink(double s, double rampS) => new EyeStep
        {
            Kind = "ramp", Phase = "slow_blink", Duration = s + rampS, Settle = s, Target = (0.0, 0.0), LidGuide = true,
            Text = "SLOWLY close your eyes with the picture and the falling tone, then SLOWLY open them as the tone rises.",
            Say = "At the beep, slowly close your eyes.", SayMid = "Now slowly open.",
            Ramps = { ["openness"] = new[] { (0.0, 1.0), (0.5, 0.0), (1.0, 1.0) } }, BeepsAt = new[] { 0.5 }, BeepStart = true, BeepEnd = true,
        };

        /// <summary>The in-between eyelid holds: level → (phase, how it is said).</summary>
        public static readonly (double Level, string Phase, string Words)[] LidLevels =
        {
            (0.75, "lid_75", "three-quarters open"), (0.5, "half_closed", "half open"), (0.25, "lid_25", "a quarter open"),
        };

        /// <summary>
        /// An in-between eyelid hold with the eyelid picture: lower the lids to <paramref name="level"/> and keep looking at the dot.
        /// Gaze counts from 0.6 open (as every step: <see cref="EyeStep.LabelsAt"/>).
        /// </summary>
        public static EyeStep LidHold(double s, double d, double level, (double, double)? target = null)
        {
            var l = LidLevels.First(x => Math.Abs(x.Level - level) < 1e-9);
            var step = EyelidHold(s, d, l.Phase, "Lower your eyelids to match the picture: " + l.Words + ". Keep looking at the dot. Relax at the beep.", level, level, target: target,
                say: "Match the picture: " + l.Words + ".");
            step.LidGuide = true;
            return step;
        }

        /// <summary>The eyelid picture's openness at <paramref name="ts"/> s into the step (its start level while getting ready); NaN without a guide.</summary>
        public static double GuideLevel(EyeStep step, double ts)
        {
            if (!step.LidGuide) return NaN;
            var l = step.LabelsAt(Math.Max(ts, step.Settle));
            return Math.Min(1.0, Math.Max(0.0, (l.OpennessL + l.OpennessR) / 2));
        }

        /// <summary>A guided ramp's tone: its pitch with the picture shut and open, and how long after the start beep it comes in (the beep is heard alone).</summary>
        public const double GuideStartS = 0.15;
        public const int GuideToneShutHz = 250, GuideToneOpenHz = 500;

        /// <summary>The guide tone's pitch for an openness: even steps of pitch (the ear hears ratios) from shut to open.</summary>
        public static int GuideToneHz(double level) =>
            (int)Math.Round(GuideToneShutHz * Math.Pow((double)GuideToneOpenHz / GuideToneShutHz, Math.Min(1.0, Math.Max(0.0, level))));

        /// <summary>The most a step's clock waits for the voice (a voice that hangs must not freeze the recording).</summary>
        public const double VoiceHoldMaxS = 15;

        /// <summary>
        /// How much of the <paramref name="dt"/> s since the last call the step's clock waits (all of it, or 0): while the voice is still
        /// giving the step's instructions, the clock stands at the start of the step, so the get-ready countdown (and its ticks) begins
        /// when the instructions are over and the action when the countdown is. <paramref name="held"/> adds up what this step has waited.
        /// Only before the recorded part: a line spoken mid-step ("Now slowly relax.") never stops the clock.
        /// </summary>
        public static double VoiceHold(IEyeCues cues, EyeStep step, double ts, double dt, ref double held)
        {
            if (cues == null || step == null || step.Wait || dt <= 0 || ts >= step.Settle || held >= VoiceHoldMaxS || !cues.Speaking) return 0;
            double take = Math.Min(dt, VoiceHoldMaxS - held);
            held += take;
            return take;
        }

        /// <summary>The tick before a start or a beep: <see cref="TickLeadS"/> s and 1 s ahead of it (the beep itself is the go), a short low tone.</summary>
        public const double TickLeadS = 2.0;
        public const int TickHz = 440, TickMs = 60;
        /// <summary>The first tick is not played earlier than this into the step (the voice prompt is still being spoken at the very start).</summary>
        const double TickAfterS = 0.3;

        /// <summary>
        /// The big number on the prompt: "Get ready... N" while the step settles, then the seconds until the next beep (a ramp's turn,
        /// then its end; a hold's end). It used to count the whole step's seconds left, which said nothing about when the eyes should
        /// close or open. Null for steps that have no countdown (dots, pursuit).
        /// </summary>
        public static string CountdownText(EyeStep step, double ts)
        {
            if (step.Kind != "eyelid" && step.Kind != "ramp" && step.Kind != "pursuit" && step.Arrow == 0) return null;
            if (ts < step.Settle) return "Get ready... " + Math.Ceiling(step.Settle - ts).ToString(CultureInfo.InvariantCulture);
            if (step.Kind == "pursuit") return null; // the eyes are on the moving dot: no number to count down
            double next = step.Duration;
            foreach (var f in step.BeepsAt)
            {
                double tb = step.Settle + f * (step.Duration - step.Settle);
                if (tb > ts && tb < next) next = tb;
            }
            return Math.Ceiling(next - ts).ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// The audible countdown, for eyes on a dot rather than on the text: a tick 2 s and 1 s before the step's recorded part starts
        /// (<see cref="CountdownText"/>'s "Get ready"), and before each beep that turns or ends it (not in a guided ramp, whose tone
        /// already runs). The start and the beeps themselves are played by the caller. A tick is played once.
        /// </summary>
        public static void CountdownTicks(EyeStep step, double ts, ISet<string> beeped, IEyeCues cues)
        {
            if (cues == null || step.Kind != "eyelid" && step.Kind != "ramp" && step.Kind != "pursuit" && step.Arrow == 0) return;
            void Tick(string key, double at)
            {
                if (at >= TickAfterS && ts >= at && ts < at + 0.5 && beeped.Add(key)) cues.Beep(TickHz, TickMs);
            }
            if (step.BeepStart)
                for (int k = (int)TickLeadS; k >= 1; k--) Tick("lead" + k.ToString(CultureInfo.InvariantCulture), step.Settle - k);
            if (step.LidGuide) return;
            var beeps = new List<double>();
            foreach (var f in step.BeepsAt) beeps.Add(step.Settle + f * (step.Duration - step.Settle));
            if (step.BeepEnd) beeps.Add(step.Duration);
            foreach (double tb in beeps)
                for (int k = (int)TickLeadS; k >= 1; k--)
                    if (tb - k > step.Settle + 0.3) Tick("tick@" + tb.ToString("R", CultureInfo.InvariantCulture) + "-" + k.ToString(CultureInfo.InvariantCulture), tb - k);
        }

        /// <summary>
        /// A guided ramp's tone, held from just after the start beep to the step's end and pitched by the guide's openness at that moment;
        /// called as often as the loop runs (every 50 ms), and the cues glide between its pitches.
        /// </summary>
        public static void GuideTone(EyeStep step, double ts, IEyeCues cues)
        {
            if (cues == null || !step.LidGuide || step.Kind != "ramp" || ts < step.Settle + GuideStartS || ts >= step.Duration) return;
            cues.Tone(GuideToneHz(GuideLevel(step, ts)));
        }

        /// <summary>Normal blinking while looking at a dot (the centre one unless given).</summary>
        public static EyeStep BlinkNatural(double s, double seconds, (double, double)? target = null) => new EyeStep
        {
            Kind = "eyelid", Phase = "blink_natural", Duration = s + seconds, Settle = s,
            Text = "Blink normally a few times while looking at the dot.", Say = "Blink normally, looking at the dot.", Target = target ?? (0.0, 0.0), GazeValidL = NaN, GazeValidR = NaN,
            BeepStart = true, BeepEnd = true,
        };

        /// <summary>
        /// A squint hold: openness 0.6 (a squint is never a closed eye: EyeCalibration.SquintFloorMin), both stated in the step so
        /// the trainer adds no rule of its own, and the gaze counts: the eyes are on the dot and the model has to read where from a
        /// squinted eye (recordings before 2026-12-21 said "no gaze" here, so it never learnt to; the trainer counts their squint
        /// gaze too, dae_eye.data SQUINT_GAZE_PHASES).
        /// </summary>
        public static EyeStep SquintHold(double s, double d, (double, double)? target = null) =>
            EyelidHold(s, d, "squint", "SQUINT HARD while looking at the dot. Relax at the beep.", 0.6, 0.6, squint: 1, target: target, browUp: NaN, browDown: NaN);

        /// <summary>
        /// A hard squint while the dot moves over the field (<paramref name="pass"/> 0 or 1, two different paths, each sweeping across
        /// and up and down in a few seconds so the eyes keep up): the gaze changes continuously, so the model cannot learn a squint as
        /// "one of five spots" and has to read the direction itself. The dot waits at the centre while the user gets ready.
        /// </summary>
        public static EyeStep SquintFollow(EyeRecorderSettings rc, double s, double d, int pass)
        {
            double ay = rc.GridYawDeg * 0.9, ap = rc.GridPitchDeg * 0.9;
            double fy = pass == 0 ? 0.11 : 0.15, fp = pass == 0 ? 0.17 : 0.09, ph = pass == 0 ? 0.5 : 2.0;
            var step = EyelidHold(s, d, "squint", "SQUINT HARD and follow the dot with your eyes. Relax at the beep.", 0.6, 0.6, squint: 1, browUp: NaN, browDown: NaN,
                say: "Squint hard and follow the dot.");
            step.SayAlways = true;
            // the dot waits at the centre through the countdown and starts to move at the go
            step.Path = t0 => { double t = Math.Max(0.0, t0 - s), k = Math.Min(1.0, t); return (k * ay * Math.Sin(2 * Math.PI * fy * t), k * ap * Math.Sin(2 * Math.PI * fp * t + ph)); };
            return step;
        }

        /// <summary>
        /// Squint harder, then relax, looking at a dot: the squint goes 0 → 1 → 0 and each eye's openness 1 → 0.6 → 1 with it, so
        /// squints short of closing are seen at every strength; the gaze counts, as in <see cref="SquintHold"/>.
        /// </summary>
        public static EyeStep SquintRamp(double s, double rampS, (double, double) target) => new EyeStep
        {
            Kind = "ramp", Phase = "slow_squint", Duration = s + rampS, Settle = s, Target = target,
            Text = "SLOWLY squint harder until the beep, then SLOWLY relax until the next beep.",
            Say = "At the beep, slowly squint harder.", SayMid = "Now slowly relax.",
            BrowUp = NaN, BrowDown = NaN,
            Ramps =
            {
                ["squint"] = new[] { (0.0, 0.0), (0.5, 1.0), (1.0, 0.0) },
                ["openness_l"] = new[] { (0.0, 1.0), (0.5, 0.6), (1.0, 1.0) },
                ["openness_r"] = new[] { (0.0, 1.0), (0.5, 0.6), (1.0, 1.0) },
            },
            BeepsAt = new[] { 0.5 }, BeepStart = true, BeepEnd = true,
        };

        /// <summary>
        /// More places to squint at, between the centre and the edges (half way along each axis, and four diagonals at three quarters),
        /// so the squinted gaze is seen over the whole field (the full recording and the top-up for squint).
        /// </summary>
        public static (double Yaw, double Pitch)[] SquintGazeTargets(EyeRecorderSettings rc)
        {
            double y = rc.GridYawDeg, p = rc.GridPitchDeg;
            return new[]
            {
                (-0.5 * y, 0.0), (0.5 * y, 0.0), (0.0, 0.5 * p), (0.0, -0.5 * p),
                (-0.75 * y, 0.75 * p), (0.75 * y, 0.75 * p), (-0.75 * y, -0.75 * p), (0.75 * y, -0.75 * p),
            };
        }

        /// <summary>Where wide is held besides <see cref="SquintWideTargets"/>: the four corners, at the squint places' 0.75 of the grid.</summary>
        public static (double Yaw, double Pitch)[] WideCorners(EyeRecorderSettings rc) => new[]
        {
            (-0.75 * rc.GridYawDeg, 0.75 * rc.GridPitchDeg), (0.75 * rc.GridYawDeg, 0.75 * rc.GridPitchDeg),
            (-0.75 * rc.GridYawDeg, -0.75 * rc.GridPitchDeg), (0.75 * rc.GridYawDeg, -0.75 * rc.GridPitchDeg),
        };

        /// <summary>Where each eye winks besides the centre: the grid's four edges (a hard look to each side, up and down).</summary>
        public static (double Yaw, double Pitch)[] WinkTargets(EyeRecorderSettings rc) => new[]
        {
            (-rc.GridYawDeg, 0.0), (rc.GridYawDeg, 0.0), (0.0, rc.GridPitchDeg), (0.0, -rc.GridPitchDeg),
        };

        /// <summary>
        /// Where squint and wide are held (the full recording, the Squint and the Wide categories): the centre and the grid's four edges
        /// (±yaw across, ±pitch up and down), so an eye looking far out is seen squinted and wide too.
        /// </summary>
        public static (double Yaw, double Pitch)[] SquintWideTargets(EyeRecorderSettings rc) => new[]
        {
            (0.0, 0.0), (-rc.GridYawDeg, 0.0), (rc.GridYawDeg, 0.0), (0.0, rc.GridPitchDeg), (0.0, -rc.GridPitchDeg),
        };

        /// <summary>
        /// The eyelid prompts: the holds shuffled (two closed, a quarter, two half and a three-quarters open with the eyelid picture, two winks per side, the smiles and
        /// the laugh (<see cref="FaceHolds"/>), squint and wide at the centre and the grid's four edges), then the winks with the head tilted (<see cref="TiltWinks"/>), then the slow ramps (a squint ramp at
        /// the centre and to each side), then normal blinking at the centre and at ±20° (0.8 of the grid's yaw). The eyebrow prompts are <see cref="BrowBlock"/>.
        /// </summary>
        public static List<EyeStep> EyelidBlock(EyeRecorderSettings rc, Random rng)
        {
            double s = rc.EyelidSettleS, d = rc.EyelidStepS;
            double gy = rc.GridYawDeg * 0.6, by = rc.GridYawDeg * 0.8;
            var c = (0.0, 0.0);
            EyeStep Hold(string phase, string text, double ol, double or, double squint = 0, double wide = 0, (double, double)? target = null, bool beep = true,
                double gl = 1, double gr = 1, double browUp = 0, double browDown = 0, string say = null) => EyelidHold(s, d, phase, text, ol, or, squint, wide, target, beep, gl, gr, browUp, browDown, say);
            EyeStep Wink(string phase, string text, double ol, double or) => EyelidHold(rc.WinkSettleS, rc.WinkStepS, phase, text, ol, or);
            var items = new List<EyeStep>
            {
                Hold("open_relaxed", "Eyes relaxed and open. Look at the dot.", 1, 1, beep: false),
                Hold("closed", "Gently CLOSE BOTH eyes. Open them at the beep.", 0, 0),
                Hold("closed", "Gently CLOSE BOTH eyes. Open them at the beep.", 0, 0),
                Hold("closed_tight", "Close both eyes TIGHTLY. Open them at the beep.", 0, 0, squint: 1, browDown: NaN),
                LidHold(s, d, 0.75),
                LidHold(s, d, 0.5),
                LidHold(s, d, 0.5),
                LidHold(s, d, 0.25),
                Wink("wink_left", "Close your LEFT eye only. Open it at the beep.", 0, 1),
                Wink("wink_left", "Close your LEFT eye only. Open it at the beep.", 0, 1),
                Wink("wink_right", "Close your RIGHT eye only. Open it at the beep.", 1, 0),
                Wink("wink_right", "Close your RIGHT eye only. Open it at the beep.", 1, 0),
                Hold("look_down_open", "Look at the LOW dot. Keep your eyes open.", 1, 1, target: (0.0, -rc.GridPitchDeg), beep: false),
                Hold("look_up_open", "Look at the HIGH dot. Keep your eyes open.", 1, 1, target: (0.0, rc.GridPitchDeg), beep: false),
            };
            items.AddRange(FaceHolds(rc));
            // a squinted eye's gaze must be read at every place, not five: more squint spots and two squints following a moving dot
            foreach (var tgt in SquintGazeTargets(rc)) items.Add(SquintHold(s, d, tgt));
            items.Add(SquintFollow(rc, s, 7.0, 0));
            items.Add(SquintFollow(rc, s, 7.0, 1));
            // squint and wide while looking in different directions, so they aren't confused with gaze; out to the grid's edges,
            // where an eye looking far out must still read wide (the outer dots alone teach "far out = not wide")
            foreach (var tgt in SquintWideTargets(rc))
            {
                items.Add(SquintHold(s, d, tgt));
                items.Add(Hold("wide", "WIDEN your eyes while looking at the dot. Your eyebrows may move as they like. Relax at the beep.", 1, 1, wide: 1, target: tgt, browUp: NaN, browDown: NaN));
                // wide together with each brow movement, at the centre and to each side: wide must not depend on where the brows are
                // (it is hard to widen the eyes with the brows still, and the model reads wide from a raised brow otherwise)
                if (Array.IndexOf(SquintWideTargets(rc), tgt) < 3)
                {
                    items.Add(Hold("wide", "WIDEN your eyes AND RAISE your EYEBROWS while looking at the dot. Relax at the beep.", 1, 1, wide: 1, target: tgt, browUp: 1, browDown: 0,
                        say: "Widen your eyes and raise your eyebrows."));
                    items.Add(Hold("wide", "WIDEN your eyes AND FROWN (eyebrows DOWN and together) while looking at the dot. Relax at the beep.", 1, 1, wide: 1, target: tgt, browUp: 0, browDown: 1,
                        say: "Widen your eyes and frown."));
                }
            }
            // wide looking into the corners too: it was only ever held at the centre and on the axes, and failed off axis
            foreach (var tgt in WideCorners(rc))
                items.Add(Hold("wide", "WIDEN your eyes while looking at the dot. Your eyebrows may move as they like. Relax at the beep.", 1, 1, wide: 1, target: tgt, browUp: NaN, browDown: NaN));
            // winks at the hard looks: an open eye reads wide and brow up in a wink it has never seen out there
            foreach (var tgt in WinkTargets(rc))
            {
                items.Add(EyelidHold(rc.WinkSettleS, rc.WinkStepS, "wink_left", "Close your LEFT eye only, looking at the dot. Open it at the beep.", 0, 1, target: tgt, say: "Close left eye."));
                items.Add(EyelidHold(rc.WinkSettleS, rc.WinkStepS, "wink_right", "Close your RIGHT eye only, looking at the dot. Open it at the beep.", 1, 0, target: tgt, say: "Close right eye."));
            }
            Shuffle(items, rng);
            // after the shuffled holds, so they come after the plain winks and the head-tilt prompts run together
            items.AddRange(TiltWinks(rc));

            double rs = rc.RampSeconds;
            (double, double)[] UpDown(double a, double b) => new[] { (0.0, a), (0.5, b), (1.0, a) };
            EyeStep WideRamp((double, double) tgt) => new EyeStep { Kind = "ramp", Phase = "slow_wide", Duration = s + rs, Settle = s, Target = tgt,
                Text = "SLOWLY widen your eyes until the beep, then SLOWLY relax until the next beep.",
                Say = "At the beep, slowly widen your eyes.", SayMid = "Now slowly relax.",
                OpennessL = 1, OpennessR = 1, BrowUp = NaN, BrowDown = NaN,
                Ramps = { ["wide"] = UpDown(0, 1) }, BeepsAt = new[] { 0.5 }, BeepStart = true, BeepEnd = true };
            var ramps = new List<EyeStep>
            {
                SlowBlink(s, rs),
                SquintRamp(s, rs, c),
                SquintRamp(s, rs, (-gy, 0.0)),
                SquintRamp(s, rs, (gy, 0.0)),
                // wide is the subtlest of the expressions (a few pixels of upper lid), so it gets as many graded ramps as squint: the
                // ramps are what teach the model that a small widening is a small wide
                WideRamp(c),
                WideRamp((-gy, 0.0)),
                WideRamp((gy, 0.0)),
            };
            items.AddRange(ramps);
            foreach (var tgt in new[] { c, (-by, 0.0), (by, 0.0) }) items.Add(BlinkNatural(s, rc.BlinkNaturalS, tgt));
            return items;
        }

        /// <summary>What the pause before the eyebrow prompts asks for: eyes open on the dot, eyebrows at rest between prompts.</summary>
        public const string BrowPauseText = "Next: eyebrow prompts. Keep your eyes open and on the dot.\nOn a raise, move only your eyebrows: keep your eyes as they are.\nBetween prompts, let your eyebrows rest.";

        /// <summary>
        /// The eyebrow prompts (empty when they are off): a raise and a frown at the centre and at ±15° across and ±12° up and down
        /// (0.6 of the grid), shuffled, so brows are seen with the eyes turned, not only straight ahead; then a slow raise and a slow
        /// frown at the centre (phase slow_brow, brow_up or brow_down 0 → 1 → 0). The eyes stay on the dot (gaze kept); openness is
        /// left unstated (raised brows lift the lids, a frown lowers them), as squint on a frown; wide on a raise is stated 0 (the eyes
        /// stay as they are), against the wide prompts that raise the brows too (<see cref="EyelidBlock"/>), so the two are told apart.
        /// </summary>
        public static List<EyeStep> BrowBlock(EyeRecorderSettings rc, Random rng)
        {
            var items = new List<EyeStep>();
            if (!rc.BrowPrompts) return items;
            double gy = rc.GridYawDeg * 0.6, gp = rc.GridPitchDeg * 0.6;
            foreach (var tgt in new[] { (0.0, 0.0), (-gy, 0.0), (gy, 0.0), (0.0, gp), (0.0, -gp) })
            {
                items.Add(EyelidHold(rc.BrowSettleS, rc.BrowStepS, "brow_up", "RAISE your EYEBROWS only; keep your eyes as they are, don't open them wider. Relax at the beep.", NaN, NaN, wide: 0, target: tgt, browUp: 1));
                items.Add(EyelidHold(rc.BrowSettleS, rc.BrowStepS, "brow_down", "FROWN: eyebrows DOWN and together. Relax at the beep.", NaN, NaN, squint: NaN, target: tgt, browDown: 1));
            }
            Shuffle(items, rng);
            double s = rc.EyelidSettleS, rs = rc.RampSeconds;
            (double, double)[] UpDown = { (0.0, 0.0), (0.5, 1.0), (1.0, 0.0) };
            items.Add(new EyeStep { Kind = "ramp", Phase = "slow_brow", Duration = s + rs, Settle = s, Target = (0.0, 0.0),
                Text = "SLOWLY raise your eyebrows until the beep, then SLOWLY lower them until the next beep. Keep your eyes as they are.",
                Say = "At the beep, slowly raise your eyebrows.", SayMid = "Now slowly lower them.",
                OpennessL = NaN, OpennessR = NaN, Wide = 0,
                Ramps = { ["brow_up"] = UpDown }, BeepsAt = new[] { 0.5 }, BeepStart = true, BeepEnd = true });
            items.Add(new EyeStep { Kind = "ramp", Phase = "slow_brow", Duration = s + rs, Settle = s, Target = (0.0, 0.0),
                Text = "SLOWLY frown until the beep, then SLOWLY relax until the next beep.",
                Say = "At the beep, slowly frown.", SayMid = "Now slowly relax.",
                OpennessL = NaN, OpennessR = NaN, Squint = NaN,
                Ramps = { ["brow_down"] = UpDown }, BeepsAt = new[] { 0.5 }, BeepStart = true, BeepEnd = true });
            return items;
        }

        /// <summary>
        /// Relaxed open eyes at the centre, the first of the Wide prompts: what widening is judged against (the prompt check's
        /// baseline), also after a restart or in a recording of Wide alone.
        /// </summary>
        public static EyeStep WideBaseline(EyeRecorderSettings rc) =>
            EyelidHold(rc.EyelidSettleS, rc.EyelidStepS, "open_relaxed", "Eyes relaxed and open. Look at the dot.", 1, 1, beep: false);

        /// <summary>One of each kind of prompt (the short test session): the first step of each phase and ramped label.</summary>
        internal static List<EyeStep> OneOfEach(List<EyeStep> block)
        {
            var seen = new HashSet<string>();
            return block.Where(b => seen.Add(b.Phase + "|" + string.Join(",", b.Ramps.Keys))).ToList();
        }

        /// <summary>
        /// Winks with the head tilted (phases wink_left_tilt, wink_right_tilt), labelled as the plain winks: the closed eye 0 with no
        /// gaze, the open eye 1. Each eye is closed with the head tilted toward it, then toward the other side: a wink read as
        /// opening when the head leant toward the closed eye, and the recordings had winks with the head level only. 3 s to close
        /// the eye and tilt, then the wink's 4.5 s recorded.
        /// </summary>
        public static List<EyeStep> TiltWinks(EyeRecorderSettings rc)
        {
            EyeStep Tilt(string phase, string eye, string side, double ol, double or) => EyelidHold(rc.EyelidSettleS, rc.WinkStepS, phase,
                "Close your " + eye + " eye only and tilt your head toward your " + side + " shoulder. Open it and sit up straight at the beep.", ol, or,
                say: "Close " + eye.ToLowerInvariant() + " eye. Tilt head " + side.ToLowerInvariant() + ".");
            return new List<EyeStep>
            {
                Tilt("wink_left_tilt", "LEFT", "LEFT", 0, 1),
                Tilt("wink_left_tilt", "LEFT", "RIGHT", 0, 1),
                Tilt("wink_right_tilt", "RIGHT", "RIGHT", 1, 0),
                Tilt("wink_right_tilt", "RIGHT", "LEFT", 1, 0),
            };
        }

        internal static EyeStep Message(string phase, double duration, string text, string say = null) =>
            new EyeStep { Kind = "message", Phase = phase, Duration = duration, Record = false, Text = text, Say = say };

        /// <summary>The inputs listed on screen at a pause and, for <see cref="PauseLine"/>, on every prompt.</summary>
        public const string ContinueLine = "Continue: Enter · A (X on a left Touch) · trigger on a Vive wand, or Continue in the app";
        public const string BackInputs = "Backspace or Esc · B (Y on a left Touch) · menu on a Vive wand";
        public const string PauseLine = "Pause: " + BackInputs;
        /// <summary>The big text while the voice is still giving a step's instructions (<see cref="VoiceHold"/>), before "Get ready... 3".</summary>
        public const string ListenText = "Listen…";

        /// <summary>A pause that waits for the user (the original's breaks ran on a timer).</summary>
        internal static EyeStep Pause(string phase, string text, string say = null) =>
            new EyeStep { Kind = "message", Phase = phase, Duration = 0, Record = false, Wait = true, Text = text, Say = (say ?? text) + " Press A or Enter when you're ready." };

        /// <summary>
        /// The full session, or the short test version: every category of <see cref="EyeCategories"/> in a row (the dots across the screen,
        /// the bright screen, the moving and jumping dot, the close dots, the headset pushes, relaxed eyes and blinking, winks, smiles,
        /// squint, wide, eyebrows), each after a break that waits for the user. The short version has fewer
        /// dots and one of each prompt.
        /// </summary>
        public static List<EyeStep> Build(EyeRecorderSettings rc, Random rng, bool quick = false) => EyeCategories.Session(rc, rng, EyeCategories.Ids, quick);

        /// <summary>Seconds of prompts; the pauses count as nothing.</summary>
        public static double TotalSeconds(IEnumerable<EyeStep> steps) => steps.Sum(s => s.Duration);

        public static readonly HashSet<string> GazePhases = new HashSet<string> { "grid", "grid_edge", "grid_inner", "grid_check", "pursuit", "look_down_open", "look_up_open" };

        /// <summary>Readable phase names.</summary>
        public static readonly Dictionary<string, string> Nice = new Dictionary<string, string>
        {
            ["grid"] = "looking around", ["grid_edge"] = "looking far out", ["grid_inner"] = "looking near the centre", ["grid_check"] = "looking around",
            ["pursuit"] = "following a moving dot",
            ["look_down_open"] = "looking down", ["look_up_open"] = "looking up", ["squint"] = "squint", ["wide"] = "wide", ["brow_up"] = "eyebrows up", ["brow_down"] = "frown",
            ["closed"] = "closed eyes", ["closed_tight"] = "tight closed eyes", ["half_closed"] = "half-closed eyes", ["wink_left"] = "left wink",
            ["wink_right"] = "right wink", ["slow_blink"] = "slow blink", ["slow_squint"] = "slow squint", ["slow_wide"] = "slow widen",
            ["slow_brow"] = "slow eyebrow raise and frown", ["open_relaxed"] = "relaxed eyes", ["blink_natural"] = "normal blinking",
            ["lid_75"] = "three-quarters open eyes", ["lid_25"] = "quarter open eyes",
            ["slip_push"] = "looking at a dot while the headset moves", ["wink_left_tilt"] = "left wink with the head tilted",
            ["wink_right_tilt"] = "right wink with the head tilted", ["smile"] = "smile", ["laugh"] = "laugh",
            ["smile_wink_left"] = "smiling left wink", ["smile_wink_right"] = "smiling right wink",
            ["grid_bright"] = "looking around on a bright screen", ["grid_near"] = "looking at close dots", ["saccade"] = "following a jumping dot",
        };

        /// <summary>
        /// A short session that practises only what the model is still worst at (model_meta.json weak_phases): a 5×4 grid, the dots
        /// near the centre and the moving dot (large and small) for weak gaze, the outer ring again when the edge is weak, the headset
        /// pushes when slip is weak, and the weak eyelid prompts (winks two per side). Built as categories in their order, each with
        /// its own break to restart from; relaxed eyes are always asked, so the model doesn't drift toward the weak prompts.
        /// </summary>
        public static List<EyeStep> BuildTopup(EyeRecorderSettings rc, IEnumerable<string> weakPhases, Random rng)
        {
            var brows = new HashSet<string> { "brow_up", "brow_down", "slow_brow" };
            var weak = (weakPhases ?? Enumerable.Empty<string>()).Where(p => Nice.ContainsKey(p) && (rc.BrowPrompts || !brows.Contains(p))).ToList();
            if (weak.Count == 0) weak = new List<string> { "grid", "squint", "wide" };
            string names = string.Join(", ", weak.Select(p => Nice[p]).Distinct());
            var steps = new List<EyeStep> { Pause("intro", "Top-up session: " + names + ".\nPut the headset on the way it normally sits. Move only your eyes.", "Top up session. " + names + ". Put the headset on the way it normally sits.") };
            bool gaze = weak.Any(p => p != "grid_edge" && GazePhases.Contains(p));
            var block = EyelidBlock(rc, rng);
            var lids = block.Concat(BrowBlock(rc, rng)).Where(b => weak.Contains(b.Phase)).Concat(block.Where(b => b.Phase == "open_relaxed")).Distinct().ToList();
            AddCategories(steps, id =>
            {
                var part = new List<EyeStep>();
                switch (id)
                {
                    case EyeCategories.GazeMap:
                        if (gaze) { part.AddRange(GazeGrid(rc, rng, 5, 4)); part.AddRange(InnerRing(rc, rng)); }
                        if (weak.Contains("grid_edge")) part.AddRange(OuterRing(rc, rng));
                        break;
                    case EyeCategories.Bright:
                        if (weak.Contains("grid_bright")) part.AddRange(BrightGrid(rc, rng));
                        break;
                    case EyeCategories.Following:
                        if (gaze) { part.AddRange(Pursuit(rc, 12.0)); part.AddRange(InnerPursuit(12.0)); }
                        if (weak.Contains("saccade")) part.AddRange(Saccades(rc, rng, rc.SaccadeSeconds));
                        break;
                    case EyeCategories.Close:
                        if (weak.Contains("grid_near")) part.AddRange(NearDots(rc, rng));
                        break;
                    case EyeCategories.Push:
                        if (weak.Contains("slip_push")) part.AddRange(SlipPush(rc));
                        break;
                    default:
                        part = lids.Where(b => EyeCategories.OfPhase(b.Phase) == id).ToList();
                        Shuffle(part, rng);
                        if (id == EyeCategories.Wide && part.Count > 0) part.Insert(0, WideBaseline(rc));
                        break;
                }
                return part;
            });
            return steps;
        }

        /// <summary>
        /// Adds each category's prompts in their order, every category but the first after its own break (so a pause can restart it
        /// and the status counts them), then the done screen. A category with nothing to ask is left out.
        /// </summary>
        static void AddCategories(List<EyeStep> steps, Func<string, List<EyeStep>> prompts, Func<string, string> what = null)
        {
            bool first = true;
            foreach (var id in EyeCategories.Ids)
            {
                var part = prompts(id);
                if (part.Count == 0) continue;
                foreach (var s in part) s.Category = id;
                // the first category follows the start pause, which already says what is next
                if (!first) { var rest = EyeCategories.Break(id, what?.Invoke(id)); rest.Category = id; steps.Add(rest); }
                first = false;
                steps.AddRange(part);
            }
            steps.Add(Message("done", 3, "Done!"));
        }

        /// <summary>
        /// The refresh recording (about 3 minutes): a few prompts of the categories a new fitting moves, to add to the full recordings,
        /// not replace them. The list is the composition that was tried in training (the recording-length study's "mix"); places are
        /// given as parts of the grid's yaw and pitch (25° and 20°).
        /// </summary>
        public static List<EyeStep> BuildRefresh(EyeRecorderSettings rc, Random rng)
        {
            double y = rc.GridYawDeg, p = rc.GridPitchDeg;
            var steps = new List<EyeStep> { Pause("intro", "Refresh recording: a few prompts for how the headset sits now.\nPut the headset on the way it normally sits now. Move only your eyes.",
                "Refresh recording. Put the headset on the way it normally sits now. During the recording, move only your eyes.") };
            var grid = new List<(double, double)>
            {
                (-y, -p), (-y, p), (y, -p), (y, p), (-y, 0), (y, 0), (0, -p / 2), (0, p / 2),
                (-y / 3, -p), (-y / 3, p), (y / 3, -p), (y / 3, p), (-y / 3, 0), (y / 3, 0), (y * 2 / 3, p / 2), (-y * 2 / 3, -p / 2),
            };
            // the inner rings' diagonal dots: the outer ring's (7°) upper two, the inner ring's (4°) lower two
            double far = Math.Round(InnerRadiiDeg[1] * Math.Sqrt(0.5), 9), near = Math.Round(InnerRadiiDeg[0] * Math.Sqrt(0.5), 9);
            var inner = new List<(double, double)> { (-far, far), (far, far), (-near, -near), (near, -near) };
            Shuffle(grid, rng);
            Shuffle(inner, rng);
            // the eyelid prompts are the full recording's own, picked from its block (holds shuffled, normal blinking after them)
            var block = EyelidBlock(rc, rng);
            bool At(EyeStep s, double yaw, double pitch) => s.Path == null && s.Target is (double ty, double tp) && Math.Abs(ty - yaw) < 1e-9 && Math.Abs(tp - pitch) < 1e-9;
            EyeStep First(string phase, double yaw = 0, double pitch = 0, Func<EyeStep, bool> also = null) =>
                block.First(s => s.Phase == phase && At(s, yaw, pitch) && (also == null || also(s)));
            List<EyeStep> InBlockOrder(params EyeStep[] picked) => block.Where(picked.Contains).ToList();
            bool Plain(EyeStep s) => double.IsNaN(s.BrowDown);
            var pushes = new[] { (At: (0.0, 0.0), Arrow: 1), (At: (0.0, 0.0), Arrow: 3), (At: (-y / 3, p / 2), Arrow: 2), (At: (y / 3, -p / 2), Arrow: 1) };
            AddCategories(steps, id =>
            {
                switch (id)
                {
                    case EyeCategories.GazeMap: return Fixations(rc, grid, "grid").Concat(Fixations(rc, inner, "grid_inner")).ToList();
                    case EyeCategories.Following: return Pursuit(rc, rc.PursuitSeconds);
                    case EyeCategories.Push:
                        {
                            var all = SlipPush(rc);
                            return pushes.Select(w => all.First(s => s.Arrow == w.Arrow && At(s, w.At.Item1, w.At.Item2))).ToList();
                        }
                    case EyeCategories.Relaxed: return InBlockOrder(First("open_relaxed"), First("closed"), First("half_closed"), First("blink_natural", -y * 0.8));
                    case EyeCategories.Winks: return InBlockOrder(First("wink_left"), First("wink_right"));
                    case EyeCategories.Squint: return InBlockOrder(First("squint"), First("squint", 0, p), First("squint", -y), First("squint", y));
                    case EyeCategories.Wide:
                        {
                            var part = InBlockOrder(First("wide", also: Plain), First("wide", also: s => s.BrowDown == 1), First("wide", -y, also: Plain), First("wide", y, also: Plain));
                            part.Insert(0, WideBaseline(rc));
                            return part;
                        }
                    default: return new List<EyeStep>();
                }
            }, RefreshWhat);
            return steps;
        }

        /// <summary>What a refresh asks of a category, where the category's own sentence names prompts it leaves out; null where it fits.</summary>
        static string RefreshWhat(string id)
        {
            switch (id)
            {
                case EyeCategories.Following: return "Follow a moving dot.";
                case EyeCategories.Relaxed: return "Eyes relaxed, gently closed and half-closed, and normal blinks.";
                case EyeCategories.Winks: return "Each eye winks once.";
                case EyeCategories.Squint: return "Squint at dots in a few places.";
                case EyeCategories.Wide: return "Look relaxed first, then widen your eyes at dots, once while frowning.";
                default: return null;
            }
        }
    }

    /// <summary>
    /// Dots fixed to the headset (design §7). A dot at panel angles (yaw, pitch) sits where that direction meets a flat panel
    /// <c>d</c> ahead, as in the original's overlay: head space (d·tan yaw, d·tan pitch, −d). Its direction from the head is
    /// <c>target_yaw = atan2(x, d)</c>, <c>target_pitch = atan2(y, hypot(x, d))</c>, from which the trainer's eye_direction rebuilds
    /// the same point.
    /// </summary>
    public static class EyeGeometry
    {
        /// <summary>HeadsetOverlays.DotDistance: the dots are 2 m ahead (meta.json geometry.distance_m).</summary>
        public const double DotDistanceM = 2.0;
        /// <summary>overlay.py MARGIN_DEG, for the panel size in meta.json.</summary>
        public const double MarginDeg = 6.0;
        const double Deg = Math.PI / 180;

        /// <summary>Head-space position (metres, x right, y up) of a dot at panel angles, <paramref name="d"/> ahead.</summary>
        public static (double X, double Y) DotPosition(double panelYawDeg, double panelPitchDeg, double d = DotDistanceM) =>
            (d * Math.Tan(panelYawDeg * Deg), d * Math.Tan(panelPitchDeg * Deg));

        /// <summary>Direction from the head to a dot at head-space (x, y, −d), in degrees.</summary>
        public static (double Yaw, double Pitch) HeadAngles(double x, double y, double d = DotDistanceM) =>
            (Math.Atan2(x, d) / Deg, Math.Atan2(y, Math.Sqrt(x * x + d * d)) / Deg);

        /// <summary>A dot's direction from the head, from its panel angles.</summary>
        public static (double Yaw, double Pitch) TargetAngles(double panelYawDeg, double panelPitchDeg, double d = DotDistanceM)
        {
            var p = DotPosition(panelYawDeg, panelPitchDeg, d);
            return HeadAngles(p.X, p.Y, d);
        }

        /// <summary>
        /// Where a gaze (the engine's yaw and pitch, as <see cref="HeadAngles"/>) meets the panel <paramref name="d"/> ahead:
        /// <see cref="HeadAngles"/> undone, (d·tan yaw, d·tan pitch / cos yaw). The gaze ring placed here sits on a dot or cross
        /// that the eyes look at; d·tan pitch alone falls short off the centre column (3.2° low at the ±30° corners).
        /// </summary>
        public static (double X, double Y) PanelPoint(double yawDeg, double pitchDeg, double d = DotDistanceM)
        {
            double y = yawDeg * Deg;
            return (d * Math.Tan(y), d * Math.Tan(pitchDeg * Deg) / Math.Cos(y));
        }

        /// <summary>dataset.py eye_gaze: direction from one eye (0 left, 1 right) to a target given as its direction from the head.</summary>
        public static (double Yaw, double Pitch) EyeGaze(double yawDeg, double pitchDeg, int eye, double ipdM, double distM)
        {
            double y = yawDeg * Deg, p = pitchDeg * Deg;
            double r = distM / Math.Max(Math.Cos(y) * Math.Cos(p), 0.2);
            double x = r * Math.Cos(p) * Math.Sin(y), h = r * Math.Sin(p), z = r * Math.Cos(p) * Math.Cos(y);
            double ex = eye == 0 ? -ipdM / 2 : ipdM / 2;
            double dx = x - ex;
            return (Math.Atan2(dx, z) / Deg, Math.Atan2(h, Math.Sqrt(dx * dx + z * z)) / Deg);
        }

        /// <summary>The prompt panel's size for meta.json (overlay.py Geometry at the app's distance).</summary>
        public static Dictionary<string, object> PanelMeta(EyeRecorderSettings rc, double d = DotDistanceM)
        {
            double halfW = d * Math.Tan((rc.GridYawDeg + MarginDeg) * Deg), top = d * Math.Tan((rc.GridPitchDeg + MarginDeg) * Deg), bottom = -top;
            return new Dictionary<string, object>
            {
                ["distance_m"] = d, ["width_m"] = 2 * halfW, ["height_m"] = top - bottom, ["center_y_m"] = (top + bottom) / 2, ["head_locked"] = true,
            };
        }
    }

    // ------------------------------------------------------------ in-headset scripts

    /// <summary>What the headset shows at one moment of a script.</summary>
    public struct EyePrompt
    {
        public bool Done;
        public string Text, Countdown;
        public bool HasDot;
        /// <summary>The dot's panel angles (degrees; see <see cref="EyeGeometry"/>) and its ring size (1 = settled).</summary>
        public double Yaw, Pitch, DotScale;
        /// <summary>The eyelid picture (<see cref="EyeStep.LidGuide"/>), at openness <see cref="Lid"/> (0 shut … 1 open).</summary>
        public bool HasLid;
        public double Lid;
        /// <summary>A headset push's arrow (<see cref="EyeStep.Arrow"/>: 0 none, 1 left, 2 right, 3 up, 4 down) and what it shows (<see cref="EyeProtocol.ArrowPhase"/>).</summary>
        public int Arrow, ArrowPhase;
        /// <summary>The background's brightness (<see cref="EyeStep.Background"/>; 0 black, the default) and the dot's distance in metres (0: the usual <see cref="EyeGeometry.DotDistanceM"/>).</summary>
        public double Background, DotDistM;
        /// <summary>Small lines beside the prompt: where the script is, and the inputs that work now. Null for none.</summary>
        public string Status;
        public string[] Inputs;
        /// <summary>The gaze check's wall of crosses, with a ring where the engine sees the eyes look (when <see cref="CursorValid"/>).</summary>
        public bool Wall, CursorValid;
        /// <summary>The ring's direction from the head (degrees, +yaw right, +pitch up).</summary>
        public double CursorYaw, CursorPitch;
    }

    /// <summary>Voice prompts and beeps.</summary>
    public interface IEyeCues
    {
        void Say(string text);
        void Beep(int hz, int ms);
        /// <summary>
        /// A held tone that follows <paramref name="hz"/>: asked again every few milliseconds, it glides to the new pitch without a break,
        /// and stops by itself a moment after the last ask. The guided slow blink's tone (a falling and rising pitch to close and open to).
        /// </summary>
        void Tone(int hz);
        /// <summary>
        /// A spoken line is being made or played. The step the line belongs to does not start its get-ready countdown until it is
        /// over (<see cref="EyeProtocol.VoiceHold"/>): the instructions are heard in full, then the countdown, then the action.
        /// </summary>
        bool Speaking { get; }
    }

    /// <summary>A script the headset display steps through (recording, quick calibration).</summary>
    public interface IEyeScript
    {
        /// <summary>"Recording", "Quick calibration".</summary>
        string Name { get; }
        /// <summary>The state at <paramref name="now"/> (<see cref="EyeEngine.Now"/> seconds); called about 20 times a second on the display's thread.</summary>
        EyePrompt Advance(double now);
        /// <summary>
        /// Where the dot is at <paramref name="now"/>: its panel angles in degrees and its distance in metres (0: the usual one); null for
        /// none yet. Nothing else changes: the headset asks about every few milliseconds so a moving dot is smooth, where
        /// <see cref="Advance"/> comes about 20 times a second.
        /// </summary>
        (double Yaw, double Pitch, double DistM)? DotAt(double now);
        /// <summary>One line for the app while it runs.</summary>
        string Progress { get; }
        /// <summary>At a pause, waiting for <see cref="Continue"/>.</summary>
        bool Waiting { get; }
        /// <summary>The user pressed continue (any thread). Only a press made while the pause is up counts.</summary>
        void Continue();
        /// <summary>The user pressed back (any thread). True: the script handled it (it paused); false: the display ends the script.</summary>
        bool Back();
        /// <summary>When the user's pause began (<see cref="Advance"/>'s clock); NaN while not paused.</summary>
        double PausedSince { get; }
        /// <summary>Called once when the script is done, stopped or cut off (aborted, with <paramref name="reason"/>).</summary>
        void End(bool aborted, string reason);
    }

    /// <summary>
    /// live.py quick_calibrate, about 13 s with dots fixed to the headset: five dots (1.8 s each, the median raw gaze after 0.8 s
    /// of settling), then the eyes closed (a 520 Hz beep after 1.5 s, 2.5 s collected after 1 s, a 990 Hz beep). Fits each eye's
    /// affine (<see cref="EyeCalibration.Fit"/>) against <see cref="EyeGeometry.EyeGaze"/> of the dot with the measured IPD, and
    /// the eyelid references (<see cref="EyeCalibration.LidRefs"/>). Raw model output (before calibration) is fed from the engine.
    /// Unlike live.py it opens on the gaze check's wall (a ring where the engine sees the eyes look, <see cref="Show"/>) and
    /// starts only when the user continues, so the headset can be put on and the tracking looked at first.
    /// </summary>
    public sealed class EyeQuickCalibration : IEyeScript
    {
        public const double DotS = 1.8, DotSettleS = 0.8, CloseWaitS = 1.5, CloseS = 2.5, CloseSettleS = 1.0;
        public const int MinSamples = 5;

        public readonly (double Yaw, double Pitch)[] Points;
        readonly double ipdM, distM;
        readonly IEyeCues cues;
        readonly object sync = new object();
        double start = double.NaN;
        int lastIndex = -2, continues, waitBase = -1;
        bool beepClose, beepEnd;
        readonly List<EyeRaw>[][] dots;
        readonly List<double>[] closed = { new List<double>(), new List<double>() };

        /// <summary>Raised once from <see cref="End"/>: the fitted calibration (null when aborted or no usable data) and what to tell the user.</summary>
        public event Action<EyeCalibration, string> Finished;

        /// <summary>
        /// The dots: the centre and 0.7 of the recording grid each way, as live.py: (±17.5°, 0) and (0, ±14°) with the ±25°/±20°
        /// grid. A wider span sets the gain a little better at the edges, but 0.7 keeps every dot inside the range the model was
        /// trained on and short of where an eye loses its iris, where one bad median would tilt the whole fit.
        /// </summary>
        public EyeQuickCalibration(EyeRecorderSettings rc, double ipdMm, IEyeCues cues, double distM = EyeGeometry.DotDistanceM)
        {
            double gy = rc.GridYawDeg * 0.7, gp = rc.GridPitchDeg * 0.7;
            Points = new[] { (0.0, 0.0), (-gy, 0.0), (gy, 0.0), (0.0, gp), (0.0, -gp) };
            ipdM = ipdMm / 1000.0; this.distM = distM; this.cues = cues;
            dots = Points.Select(_ => new[] { new List<EyeRaw>(), new List<EyeRaw>() }).ToArray();
        }

        public string Name => "Quick calibration";
        public double TotalS => Points.Length * DotS + CloseWaitS + CloseS;
        double CloseStart => Points.Length * DotS;
        public string Progress { get; private set; } = "Starting…";
        public bool Waiting => double.IsNaN(start);
        public void Continue() => Interlocked.Increment(ref continues);
        public bool Back() => false;
        public double PausedSince => double.NaN;

        /// <summary>One engine frame's raw output (<see cref="EyeEngine.FrameProcessed"/>), at <paramref name="now"/>.</summary>
        public void Feed(EyeRaw[] raw, double now)
        {
            if (raw == null) return;
            lock (sync)
            {
                if (double.IsNaN(start)) return;
                double t = now - start;
                if (t < 0) return;
                if (t < CloseStart)
                {
                    int i = (int)(t / DotS);
                    if (t - i * DotS <= DotSettleS) return;
                    for (int e = 0; e < 2 && e < raw.Length; e++) if (raw[e].Present) dots[i][e].Add(raw[e]);
                }
                else
                {
                    double c = t - CloseStart - CloseWaitS;
                    if (c <= CloseSettleS || c >= CloseS) return;
                    for (int e = 0; e < 2 && e < raw.Length; e++) if (raw[e].Present) closed[e].Add(raw[e].Open);
                }
            }
        }

        (double Yaw, double Pitch, double T) live = (0, 0, double.NegativeInfinity);

        /// <summary>
        /// One engine frame's calibrated output, at <paramref name="now"/>: the gaze check before the dots shows a ring there (the
        /// mean of the eyes that see; vergence cancels out).
        /// </summary>
        public void Show(EyeOutput o, double now)
        {
            if (!o.GazeValid || !(o.PresentL || o.PresentR)) return;
            double y = o.PresentL && o.PresentR ? (o.LeftYaw + o.RightYaw) / 2.0 : o.PresentL ? o.LeftYaw : o.RightYaw;
            double p = o.PresentL && o.PresentR ? (o.LeftPitch + o.RightPitch) / 2.0 : o.PresentL ? o.LeftPitch : o.RightPitch;
            if (double.IsNaN(y) || double.IsNaN(p)) return;
            lock (sync) live = (y, p, now);
        }

        /// <summary>Nothing to add to <see cref="Advance"/>: the dot is where the last step put it.</summary>
        public (double Yaw, double Pitch, double DistM)? DotAt(double now) => null;

        public EyePrompt Advance(double now)
        {
            double t;
            lock (sync)
            {
                if (double.IsNaN(start))
                {
                    if (waitBase < 0)
                    {
                        waitBase = Volatile.Read(ref continues);
                        Progress = "Gaze check in the headset: press Enter or A (or Continue here) to calibrate · Backspace, B or Stop closes";
                        cues?.Say("Gaze check. The ring is where the eye engine sees you look. Press A or Enter to calibrate.");
                    }
                    if (Volatile.Read(ref continues) == waitBase)
                        return new EyePrompt
                        {
                            Wall = true, CursorValid = now - live.T < 0.3, CursorYaw = live.Yaw, CursorPitch = live.Pitch,
                            Text = "Gaze check: the ring is where the eye engine sees you look. Look at the crosses.",
                            Countdown = "Calibrate: Enter · A        Close: Backspace · B",
                        };
                    start = now; cues?.Say("Look at each dot.");
                }
                t = now - start;
            }
            if (t < CloseStart)
            {
                int i = (int)(t / DotS);
                double inDot = t - i * DotS;
                if (i != lastIndex) { lastIndex = i; Progress = "Dot " + (i + 1) + " of " + Points.Length + " · B or Stop cancels"; }
                return new EyePrompt { Text = "Look at the dot.", HasDot = true, Yaw = Points[i].Yaw, Pitch = Points[i].Pitch, DotScale = 1 + 2 * Math.Max(0, 1 - inDot / DotSettleS) };
            }
            if (lastIndex != -1) { lastIndex = -1; Progress = "Eyes closed · B or Stop cancels"; cues?.Say("Close both eyes until the beep."); }
            double c = t - CloseStart;
            if (c >= CloseWaitS && !beepClose) { beepClose = true; cues?.Beep(520, 120); }
            if (c >= CloseWaitS + CloseS)
            {
                if (!beepEnd) { beepEnd = true; cues?.Beep(990, 180); cues?.Say("Done."); }
                return new EyePrompt { Done = true };
            }
            return new EyePrompt { Text = "Close both eyes until the beep.", HasDot = true, Yaw = 0, Pitch = 0, DotScale = 1 };
        }

        /// <summary>Where each eye should look at dot <paramref name="i"/>: the dot's direction from the head, seen from that eye.</summary>
        public (double Yaw, double Pitch) Truth(int i, int eye)
        {
            var h = EyeGeometry.TargetAngles(Points[i].Yaw, Points[i].Pitch, distM);
            return EyeGeometry.EyeGaze(h.Yaw, h.Pitch, eye, ipdM, distM);
        }

        /// <summary>
        /// The fit from what was collected: per eye the dots with at least <see cref="MinSamples"/> frames. Null (and the reason)
        /// when an eye had no usable dot; the previous calibration then stays.
        /// </summary>
        public EyeCalibration Fit(out string summary)
        {
            var cal = new EyeCalibration();
            var parts = new List<string>();
            string[] names = { "left", "right" };
            lock (sync)
            {
                for (int e = 0; e < 2; e++)
                {
                    var pred = new List<(double, double)>();
                    var truth = new List<(double, double)>();
                    var open = new List<double>();
                    for (int i = 0; i < Points.Length; i++)
                    {
                        var vs = dots[i][e];
                        if (vs.Count < MinSamples) continue;
                        pred.Add((EyeCalibration.Median(vs.Select(v => (double)v.YawDeg).ToList()), EyeCalibration.Median(vs.Select(v => (double)v.PitchDeg).ToList())));
                        truth.Add(Truth(i, e));
                        open.AddRange(vs.Select(v => (double)v.Open));
                    }
                    if (pred.Count == 0)
                    {
                        summary = "No steady gaze from the " + names[e] + " eye during the dots, so the calibration is unchanged. Is the headset on, and are both eye images arriving?";
                        return null;
                    }
                    var A = EyeCalibration.Fit(pred, truth);
                    var lids = EyeCalibration.LidRefs(open, closed[e]);
                    cal.Eyes[e] = new EyeCalibration.Eye { A = A, OpenRef = lids.openRef, ClosedRef = lids.closedRef };
                    double err = 0;
                    for (int k = 0; k < pred.Count; k++)
                    {
                        cal.Gaze(e, pred[k].Item1, pred[k].Item2, out double y, out double p);
                        err += Math.Sqrt((y - truth[k].Item1) * (y - truth[k].Item1) + (p - truth[k].Item2) * (p - truth[k].Item2));
                    }
                    parts.Add(names[e] + " " + pred.Count + " dots, " + (err / pred.Count).ToString("0.0") + "° left over");
                }
            }
            summary = "Quick calibration saved (" + string.Join("; ", parts) + ").";
            return cal;
        }

        public void End(bool aborted, string reason)
        {
            if (aborted) { Finished?.Invoke(null, reason ?? "Quick calibration cancelled. The calibration is unchanged."); return; }
            var cal = Fit(out string summary);
            Finished?.Invoke(cal, summary);
        }
    }
}
