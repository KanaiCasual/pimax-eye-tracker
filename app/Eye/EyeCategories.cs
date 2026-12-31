// Eye tracking: the recording's categories. The full session is the categories in a row, and each category can be recorded on its
// own as a quick training (a few minutes). Its frames carry the category (EyeStep.Category, "category" in each step of meta.json) so a category of a recording can
// be left out of training (ignored.json).
using System;
using System.Collections.Generic;
using System.Linq;

namespace DreamAirEye.Eye
{
    public static class EyeCategories
    {
        public const string GazeMap = "gaze_map", Bright = "bright", Following = "following", Close = "close", Push = "push", Relaxed = "relaxed",
            Winks = "winks", Smile = "smile", Squint = "squint", Wide = "wide", Brows = "brows", Empty = "empty";

        /// <summary>The categories in recording order.</summary>
        public static readonly string[] Ids = { GazeMap, Bright, Following, Close, Push, Relaxed, Winks, Smile, Squint, Wide, Brows, Empty };

        public static bool Is(string id) => Array.IndexOf(Ids, id) >= 0;

        public static string Name(string id)
        {
            switch (id)
            {
                case GazeMap: return "Dots across the screen";
                case Bright: return "Bright screen";
                case Following: return "Following a dot";
                case Close: return "Close dots";
                case Push: return "Headset push";
                case Relaxed: return "Relaxed and blinking";
                case Winks: return "Winks";
                case Smile: return "Smiling and laughing";
                case Squint: return "Squint";
                case Wide: return "Wide";
                case Brows: return "Eyebrows";
                case Empty: return "Headset off";
                default: return id;
            }
        }

        /// <summary>One sentence: what the category asks for and what it teaches.</summary>
        public static string What(string id)
        {
            switch (id)
            {
                case GazeMap: return "Look at dots across the whole screen and near the centre: the gaze map.";
                case Bright: return "Look at dots on a bright screen, so the pupils are small.";
                case Following: return "Follow a moving dot, then a jumping dot.";
                case Close: return "Look at dots close to your face.";
                case Push: return "Keep looking at a dot while you gently push the headset, so a slipping headset isn't read as a look.";
                case Relaxed: return "Eyes relaxed, gently closed and half-closed, looking up and down, and normal and slow blinks.";
                case Winks: return "Each eye winks, also with the head tilted, so a wink doesn't close the other eye.";
                case Smile: return "Smile and laugh, also with one eye shut.";
                case Squint: return "Squint at dots in many places and while following a moving dot, so the gaze is read through a squint.";
                case Wide: return "Widen your eyes at dots, also with the eyebrows raised or frowning, and slowly.";
                case Brows: return "Raise your eyebrows and frown, and slowly, keeping your eyes as they are.";
                case Empty: return "Take the headset off and rest it on something, so the app learns what no eye looks like.";
                default: return "";
            }
        }

        static readonly Dictionary<string, string[]> PhasesOf = new Dictionary<string, string[]>
        {
            [GazeMap] = new[] { "grid", "grid_edge", "grid_inner" },
            [Bright] = new[] { "grid_bright" },
            [Following] = new[] { "pursuit", "saccade" },
            [Close] = new[] { "grid_near" },
            [Push] = new[] { "slip_push" },
            [Relaxed] = new[] { "open_relaxed", "closed", "closed_tight", "half_closed", "lid_25", "lid_75", "look_down_open", "look_up_open", "blink_natural", "slow_blink" },
            [Winks] = new[] { "wink_left", "wink_right", "wink_left_tilt", "wink_right_tilt" },
            [Smile] = new[] { "smile", "laugh", "smile_wink_left", "smile_wink_right" },
            [Squint] = new[] { "squint", "slow_squint" },
            [Wide] = new[] { "wide", "slow_wide" },
            [Brows] = new[] { "brow_up", "brow_down", "slow_brow" },
            [Empty] = new[] { "no_eye" },
        };

        /// <summary>The prompts' phases that belong to a category (the check dots of older recordings, phase grid_check, belong to none).</summary>
        public static IReadOnlyList<string> Phases(string id) => PhasesOf.TryGetValue(id, out var p) ? p : new string[0];

        /// <summary>The category whose prompts have this phase; null for the check dots, breaks and anything older than the categories.</summary>
        public static string OfPhase(string phase)
        {
            foreach (var kv in PhasesOf) if (Array.IndexOf(kv.Value, phase) >= 0) return kv.Key;
            return null;
        }

        /// <summary>A step's category: the one it was built for, else the one its phase belongs to (older recordings and top-ups); null for none.</summary>
        public static string Of(EyeStep s) => s.Category ?? OfPhase(s.Phase);

        /// <summary>The short version (the "Short test recording"): fewer dots and one of each prompt.</summary>
        public static EyeRecorderSettings Quick(EyeRecorderSettings rc)
        {
            rc = rc.Clone();
            rc.GridCols = 3; rc.GridRows = 3; rc.PursuitSeconds = 8; rc.EyelidStepS = 3; rc.WinkStepS = 3; rc.BlinkNaturalS = 4; rc.RampSeconds = 7;
            return rc;
        }

        /// <summary>The prompts of one category; every step carries the category. Empty when the category has nothing to ask (eyebrow prompts off).</summary>
        public static List<EyeStep> Steps(string id, EyeRecorderSettings rc, Random rng, bool quick = false)
        {
            if (!Is(id)) throw new ArgumentException("No category " + id);
            var steps = Prompts(id, quick ? Quick(rc) : rc, rng, quick);
            if (steps.Count == 0) return steps;
            foreach (var s in steps) s.Category = id;
            return steps;
        }

        static List<EyeStep> Prompts(string id, EyeRecorderSettings rc, Random rng, bool quick)
        {
            switch (id)
            {
                case GazeMap:
                    {
                        var s = EyeProtocol.GazeGrid(rc, rng);
                        s.AddRange(EyeProtocol.OuterRing(rc, rng));
                        s.AddRange(EyeProtocol.InnerRing(rc, rng, quick ? new[] { 5.5 } : null));
                        return s;
                    }
                case Bright: return EyeProtocol.BrightGrid(rc, rng);
                case Following:
                    {
                        var s = EyeProtocol.Pursuit(rc, rc.PursuitSeconds);
                        s.AddRange(EyeProtocol.InnerPursuit(quick ? 6 : 12));
                        s.AddRange(EyeProtocol.Saccades(rc, rng, quick ? 7 : rc.SaccadeSeconds));
                        return s;
                    }
                case Close: return EyeProtocol.NearDots(rc, rng);
                case Push: return EyeProtocol.SlipPush(rc, quick ? new[] { (0.0, 0.0) } : null);
                case Brows: return OfKind(EyeProtocol.BrowBlock(rc, rng), id, quick);
                case Empty: return EyeProtocol.NoEye();
                case Wide:
                    {
                        var s = OfKind(EyeProtocol.EyelidBlock(rc, rng), id, quick);
                        s.Insert(0, EyeProtocol.WideBaseline(rc));
                        return s;
                    }
                default: return OfKind(EyeProtocol.EyelidBlock(rc, rng), id, quick);
            }
        }

        /// <summary>The block's steps of this category's phases, in the block's order (holds shuffled, then ramps, then normal blinking).</summary>
        static List<EyeStep> OfKind(List<EyeStep> block, string id, bool quick)
        {
            var phases = PhasesOf[id];
            var mine = block.Where(b => Array.IndexOf(phases, b.Phase) >= 0).ToList();
            return quick ? EyeProtocol.OneOfEach(mine) : mine;
        }

        /// <summary>
        /// The pause before a category: what comes next, and for the screens that need the eyes rested, why. <paramref name="what"/>:
        /// the sentence for a recording that asks less than the whole category; it comes after no bright screen.
        /// </summary>
        public static EyeStep Break(string id, string what = null)
        {
            string extra = id == Empty ? "\nAfter you continue, take the headset off when the voice says."
                : id == Bright || id == Following && what == null ? "\nThe screen goes dark for a moment so your pupils widen again."
                : id == Brows ? "\n" + EyeProtocol.BrowPauseText
                : id == Relaxed || id == Winks || id == Smile || id == Squint || id == Wide ? "\nWhen your eyes are closed, listen for the beeps."
                : "";
            what = what ?? What(id);
            string say = "Next: " + Name(id).ToLowerInvariant() + ". " + what;
            return EyeProtocol.Pause("break", "Short break. Blink freely.\nNext: " + Name(id) + ". " + what + extra, say);
        }

        /// <summary>
        /// A session of the given categories (the full session: all of them) in the order given: the start pause, then for each a break
        /// and its prompts, then the done screen. Categories with nothing to ask are left out.
        /// </summary>
        public static List<EyeStep> Session(EyeRecorderSettings rc, Random rng, IEnumerable<string> ids, bool quick = false)
        {
            var steps = new List<EyeStep> { EyeProtocol.Pause("intro", "Put the headset on the way it normally sits on your face, and get comfortable.\nDuring the recording, move only your eyes.",
                "Eye tracking recording. Put the headset on the way it normally sits, and get comfortable. During the recording, move only your eyes.") };
            bool first = true;
            foreach (var id in ids)
            {
                var part = Steps(id, rc, rng, quick);
                if (part.Count == 0) continue;
                // the first category follows the start pause, which already says what is next
                if (!first) { var b = Break(id); b.Category = id; steps.Add(b); }
                first = false;
                steps.AddRange(part);
            }
            // a session ending with the headset off is only heard to be done
            steps.Add(EyeProtocol.Message("done", 3, "Done!" + (steps.Count > 0 && steps[steps.Count - 1].Category == Empty ? "" : " You can take the headset off."), "Done."));
            return steps;
        }

        /// <summary>The seconds of prompts in a category (the pauses count as nothing), for the "about N min" in the lists.</summary>
        public static double Seconds(string id, EyeRecorderSettings rc) =>
            Steps(id, rc, new Random(0)).Where(s => !s.Wait).Sum(s => s.Duration);

        /// <summary>"about 2 min" / "about 40 s".</summary>
        public static string DurationText(string id, EyeRecorderSettings rc)
        {
            double s = Seconds(id, rc);
            if (s <= 0) return "";
            return s >= 90 ? "about " + Math.Round(s / 60).ToString("0") + " min" : "about " + (Math.Round(s / 10) * 10).ToString("0") + " s";
        }
    }
}
