using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Web.Script.Serialization;
using DreamAirEye.Backend;
using DreamAirEye.Eye;

// The recording categories (EyeCategories): the full session is the categories in a row, each can be recorded on
// its own; a category of a recording can be left out of training (ignored.json); the check report (EyeChecks) judges the live output.
static partial class Program
{
    // ------------------------------------------------------------------ the categories' scripts

    static void EyeCategoriesScript()
    {
        var rc = new EyeRecorderSettings();
        bool Near(double a, double b) => Math.Abs(a - b) < 1e-9;
        // every kind of prompt belongs to exactly one category
        var every = EyeProtocol.EyelidBlock(rc, new Random(1)).Concat(EyeProtocol.BrowBlock(rc, new Random(1))).Select(s => s.Phase)
            .Concat(new[] { "grid", "grid_edge", "grid_inner", "grid_bright", "pursuit", "saccade", "grid_near", "slip_push" }).Distinct().ToList();
        var unowned = every.Where(ph => EyeCategories.OfPhase(ph) == null).ToList();
        var owners = EyeCategories.Ids.SelectMany(id => EyeCategories.Phases(id)).ToList();
        Check(unowned.Count == 0 && owners.Count == owners.Distinct().Count() && EyeCategories.OfPhase("grid_check") == null && EyeCategories.OfPhase("break") == null,
              "every kind of prompt belongs to one category, none to two; the check dots of older recordings and breaks to none (" + string.Join(", ", unowned) + ")");

        foreach (var id in EyeCategories.Ids)
        {
            var steps = EyeCategories.Steps(id, rc, new Random(3));
            var prompts = steps;
            if (id == EyeCategories.Empty)
            {
                // the headset off: one hold with no dot, 10 s to take it off and 15 s recorded, ended by a beep; no pause after it
                var one = steps.Single();
                Check(one.Category == id && one.Phase == "no_eye" && one.Kind == "noeye" && !one.Target.HasValue && !one.Wait && one.Record && one.BeepEnd
                      && one.Settle == 10 && one.Duration - one.Settle == 15 && EyeCategories.OfPhase("no_eye") == id,
                      EyeCategories.Name(id) + ": one step with the headset off, 10 s to take it off, 15 s recorded, an end beep");
                continue;
            }
            // Wide begins with a relaxed hold of its own (the baseline its widening is judged against)
            Check(prompts.Count > 0 && steps.All(s => s.Category == id) && prompts.Skip(id == EyeCategories.Wide ? 1 : 0).All(s => EyeCategories.OfPhase(s.Phase) == id),
                  EyeCategories.Name(id) + ": its " + prompts.Count + " prompts and nothing else (no check dots), every step carrying the category");
        }

        // the full session is the categories in a row
        var all = EyeProtocol.Build(rc, new Random(5));
        var viaCategories = EyeCategories.Session(rc, new Random(5), EyeCategories.Ids);
        Check(all.Select(s => s.Phase + "|" + s.Text).SequenceEqual(viaCategories.Select(s => s.Phase + "|" + s.Text)) && all[0].Wait && all[0].Phase == "intro" && all[all.Count - 1].Phase == "done"
              && Near(EyeCategories.Ids.Sum(id => EyeCategories.Seconds(id, rc)) + 3, EyeProtocol.TotalSeconds(all)),
              "the full recording is every category in order, and the categories' seconds add up to it (" + (EyeProtocol.TotalSeconds(all) / 60).ToString("0.0", CultureInfo.InvariantCulture) + " min)");
        Check(EyeCategories.Ids.All(id => EyeCategories.Seconds(id, rc) <= 300 && EyeCategories.Seconds(id, rc) > 5 && EyeCategories.DurationText(id, rc).StartsWith("about ")),
              "each category takes a few minutes at most as a quick training (" + string.Join(", ", EyeCategories.Ids.Select(id => EyeCategories.Name(id) + " " + EyeCategories.DurationText(id, rc).Replace("about ", ""))) + ")");

        // some of them, and the short test
        var two = EyeCategories.Session(rc, new Random(6), new[] { EyeCategories.Squint, EyeCategories.Wide });
        var cats = two.Where(s => s.Category != null).Select(s => s.Category).Distinct().ToList();
        Check(two[0].Wait && cats.SequenceEqual(new[] { EyeCategories.Squint, EyeCategories.Wide }) && two.Count(s => s.Wait) == 2 && two.First(s => s.Category == EyeCategories.Wide).Wait && two[two.Count - 1].Phase == "done"
              && two.Where(s => !s.Wait && s.Phase != "done").All(s => s.Category == EyeCategories.Squint || s.Category == EyeCategories.Wide),
              "a session of two categories: the start pause, squint, a pause, wide, done");
        var browOff = rc.Clone(); browOff.BrowPrompts = false;
        var noBrow = EyeCategories.Session(browOff, new Random(7), EyeCategories.Ids);
        Check(EyeCategories.Steps(EyeCategories.Brows, browOff, new Random(7)).Count == 0 && noBrow.All(s => s.Category != EyeCategories.Brows) && noBrow.Count(s => s.Wait) == 11
              && Enumerable.Range(1, noBrow.Count - 1).All(i => !(noBrow[i].Wait && noBrow[i - 1].Wait)),
              "with eyebrow prompts off the eyebrow category is left out, with its pause");
        var quick = EyeCategories.Session(rc, new Random(8), EyeCategories.Ids, quick: true);
        Check(EyeProtocol.TotalSeconds(quick) < EyeProtocol.TotalSeconds(all) / 2 && quick.All(s => s.Phase != "grid_check"), "the short test session is the same categories, fewer prompts, no check dots");
        var legacy = new EyeStep { Phase = "squint" };
        Check(EyeCategories.Of(legacy) == EyeCategories.Squint && EyeCategories.Of(new EyeStep { Phase = "squint", Category = EyeCategories.Wide }) == EyeCategories.Wide && EyeCategories.Of(new EyeStep { Phase = "grid_check" }) == null,
              "a step of an older recording is placed by its phase");
    }

    // ------------------------------------------------------------------ leaving a category of a recording out of training

    static string WriteCategoryRecording(string sessions, string name, bool complete, params (string Phase, string Category)[] steps)
    {
        string d = Path.Combine(sessions, name); Directory.CreateDirectory(d);
        File.WriteAllLines(Path.Combine(d, "labels.csv"), new[] { "frame_id,eye" }.Concat(Enumerable.Range(0, 3).Select(i => i + ",left")));
        File.WriteAllBytes(Path.Combine(d, "left.bin"), new byte[1000]);
        var meta = new Dictionary<string, object>
        {
            ["started"] = "2026-12-10T10:00:00", ["aborted"] = false, ["topup"] = false, ["quick"] = false, ["frames_saved"] = new Dictionary<string, object> { ["left"] = 3, ["right"] = 0 },
            ["steps"] = steps.Select(s => s.Category != null ? new Dictionary<string, object> { ["phase"] = s.Phase, ["category"] = s.Category } : new Dictionary<string, object> { ["phase"] = s.Phase }).ToList(),
        };
        if (complete) meta["ended"] = "2026-12-10T10:07:00";
        File.WriteAllText(Path.Combine(d, "meta.json"), new JavaScriptSerializer().Serialize(meta));
        return d;
    }

    static void EyeCategoryIgnore()
    {
        string sessions = Path.Combine(sandbox, "eye-ignore", "sessions");
        if (Directory.Exists(sessions)) Directory.Delete(sessions, true);
        // an older recording with no category on its steps (placed by phase), and a newer one with the categories written in
        string old = WriteCategoryRecording(sessions, "2026-12-10_10-00-00", true, ("intro", null), ("squint", null), ("squint", null), ("brow_up", null), ("closed", null));
        string fresh = WriteCategoryRecording(sessions, "2026-12-11_10-00-00", true, ("intro", null), ("break", EyeCategories.Squint), ("squint", EyeCategories.Squint), ("squint", EyeCategories.Squint), ("grid_check", EyeCategories.Squint), ("wide", EyeCategories.Wide));
        string stopped = WriteCategoryRecording(sessions, "2026-12-12_10-00-00", false, ("intro", null), ("squint", EyeCategories.Squint));
        Check(EyeRecordings.CategoriesIn(old).SequenceEqual(new[] { EyeCategories.Relaxed, EyeCategories.Squint, EyeCategories.Brows })
              && EyeRecordings.CategoriesIn(fresh).SequenceEqual(new[] { EyeCategories.Squint, EyeCategories.Wide }),
              "the categories of a recording, in recording order: from the steps' category, else from their phases");
        Check(EyeRecordings.Latest(sessions, EyeCategories.Squint) == fresh && EyeRecordings.Latest(sessions, EyeCategories.Brows) == old && EyeRecordings.Latest(sessions, EyeCategories.Winks) == null,
              "the newest complete recording with a category (the one stopped part way is never one)");

        Check(EyeRecordings.SetIgnored(fresh, EyeCategories.Squint, true) == null, "leaving squint out of the newer recording works");
        var written = (Dictionary<string, object>)new JavaScriptSerializer().DeserializeObject(File.ReadAllText(Path.Combine(fresh, EyeRecordings.IgnoredFile)));
        var cats = ((System.Collections.IEnumerable)written["categories"]).Cast<object>().Select(x => (string)x).ToList();
        var idx = ((System.Collections.IEnumerable)written["steps"]).Cast<object>().Select(x => (int)x).ToList();
        Check(cats.SequenceEqual(new[] { "squint" }) && idx.SequenceEqual(new[] { 1, 2, 3, 4 }) && EyeRecordings.Ignored(fresh).SetEquals(new[] { EyeCategories.Squint }) && EyeRecordings.Ignored(old).Count == 0,
              "ignored.json lists the category and the indexes of its steps in meta.json (the break, the two squints, the check dots: 1, 2, 3, 4), only for that recording");
        Check(EyeRecordings.Latest(sessions, EyeCategories.Squint) == old && EyeRecordings.Latest(sessions, EyeCategories.Wide) == fresh,
              "training then uses the category's previous good recording; the recording's other categories are still used");
        var info = EyeRecordings.List(sessions).Single(r => r.Folder == fresh);
        Check(info.Ignored.SetEquals(new[] { EyeCategories.Squint }) && info.Categories.SequenceEqual(new[] { EyeCategories.Squint, EyeCategories.Wide }) && info.Details.Contains("left out of training: Squint"),
              "the Recordings list says what is left out: " + info.Details);
        Check(EyeRecordings.SetIgnored(fresh, EyeCategories.Wide, true) == null && EyeRecordings.Ignored(fresh).SetEquals(new[] { EyeCategories.Squint, EyeCategories.Wide })
              && EyeRecordings.SetIgnored(fresh, EyeCategories.Squint, false) == null && EyeRecordings.Ignored(fresh).SetEquals(new[] { EyeCategories.Wide }),
              "categories are left out one by one and put back one by one");
        Check(EyeRecordings.SetIgnored(fresh, EyeCategories.Wide, false) == null && !File.Exists(Path.Combine(fresh, EyeRecordings.IgnoredFile)) && EyeRecordings.Latest(sessions, EyeCategories.Squint) == fresh,
              "with nothing left out the file is gone and the recording is used whole again");
        File.WriteAllText(Path.Combine(fresh, EyeRecordings.IgnoredFile), "not json");
        Check(EyeRecordings.Ignored(fresh).Count == 0 && EyeRecordings.SetIgnored(fresh, "no_such_category", true) != null && EyeRecordings.SetIgnored(Path.Combine(sessions, "missing"), EyeCategories.Squint, true) != null,
              "an unreadable ignored.json leaves the whole recording in; an unknown category or a missing recording is refused");
        File.Delete(Path.Combine(fresh, EyeRecordings.IgnoredFile));
    }

    static void EyeCategoryRowsAndWindow()
    {
        var rig = new EyeHostRig("eye-category-rows") { TypeKey = "DreamAir" };
        string dream = Path.Combine(rig.Root, "DreamAir"), sessions = EyeModels.SessionsDir(dream);
        string old = WriteCategoryRecording(sessions, "2026-12-10_10-00-00", true, ("intro", null), ("squint", EyeCategories.Squint), ("wide", EyeCategories.Wide));
        string fresh = WriteCategoryRecording(sessions, "2026-12-11_10-00-00", true, ("intro", null), ("squint", EyeCategories.Squint));
        var host = rig.Make();
        var tr = host.Training;
        var squint = tr.Categories.Single(c => c.Id == EyeCategories.Squint); var wide = tr.Categories.Single(c => c.Id == EyeCategories.Wide); var winks = tr.Categories.Single(c => c.Id == EyeCategories.Winks);
        Check(tr.Categories.Select(c => c.Id).SequenceEqual(EyeCategories.Ids) && squint.Latest == fresh && wide.Latest == old && squint.Last.StartsWith("Last recorded 11 Dec 2026") && winks.Last == "Not recorded yet" && !winks.HasLatest
              && squint.Description.Contains("About ") && squint.Description.Contains("Sets how far each eye squints."),
              "the category rows: the newest recording of each, when, and what it asks, how long, what it sets (" + squint.Last + ")");

        var trainerField = typeof(EyeTraining).GetField("trainer", BindingFlags.NonPublic | BindingFlags.Instance);
        trainerField.SetValue(tr, new EyeTrainer("python", rig.Root, dream, 64));
        string busy = tr.IgnoreLatest(EyeCategories.Squint);
        trainerField.SetValue(tr, null);
        Check(busy.StartsWith("Training is running") && !File.Exists(Path.Combine(fresh, EyeRecordings.IgnoredFile)) && !squint.Ignored, "refused while training");
        string text = tr.IgnoreLatest(EyeCategories.Squint);
        Check(squint.Ignored && squint.IgnoreText == "Use again" && squint.Last.EndsWith("· left out of training") && EyeRecordings.Ignored(fresh).Contains(EyeCategories.Squint) && File.Exists(Path.Combine(dream, EyeTrainer.FreshFile))
              && text.Contains("left out of training") && text.Contains("replaces the current model") && rig.Logs.Contains(text) && tr.IgnoreLatest(EyeCategories.Winks).StartsWith("There is no recording of Winks"),
              "Leave out: the newest recording's squint is left out, the row says so, the next training replaces the model: " + text);
        string back = tr.IgnoreLatest(EyeCategories.Squint);
        Check(!squint.Ignored && squint.IgnoreText == "Leave out" && !File.Exists(Path.Combine(fresh, EyeRecordings.IgnoredFile)) && back.Contains("used for training again"), "Use again puts it back");

        // the Recordings window: a tick per category of each complete recording
        EnsureWpfApp();
        var w = DreamAirEye.Views.EyeRecordingsWindow.Open(sessions, tr, null);
        try
        {
            Pump();
            var row = w.Rows.Single(r => r.Info.Folder == old);
            var toggles = row.Toggles.ToList();
            Check(toggles.Select(t => t.Id).SequenceEqual(new[] { EyeCategories.Squint, EyeCategories.Wide }) && toggles.All(t => t.Used) && row.HasToggles && w.Rows.All(r => r.HasToggles),
                  "each complete recording lists its categories, all used for training at first");
            toggles[0].Used = false;
            Pump();
            row = w.Rows.Single(r => r.Info.Folder == old);
            Check(EyeRecordings.Ignored(old).SetEquals(new[] { EyeCategories.Squint }) && !row.Toggles[0].Used && row.Toggles[1].Used && row.Info.Details.Contains("left out of training: Squint")
                  && wide.Latest == old && !wide.Ignored,
                  "unticking squint on the older recording leaves just that out, and the list refreshes");
            var field = typeof(EyeTraining).GetField("trainer", BindingFlags.NonPublic | BindingFlags.Instance);
            field.SetValue(tr, new EyeTrainer("python", rig.Root, dream, 64));
            row.Toggles[1].Used = false;
            field.SetValue(tr, null);
            Pump();
            Check(EyeRecordings.Ignored(old).SetEquals(new[] { EyeCategories.Squint }) && w.Rows.Single(r => r.Info.Folder == old).Toggles[1].Used,
                  "refused while training: the tick goes back to what is on disk");
        }
        finally { w.Close(); }
        host.Dispose();
    }

    // ------------------------------------------------------------------ the check report

    /// <summary>What the engine would send looking at a dot: the gaze at the dot's direction from each eye plus <paramref name="errDeg"/> in yaw.</summary>
    static EyeOutput CheckOut((double Yaw, double Pitch)? target, double dist, double errDeg, double ipdM = 0.064, bool gazeValid = true)
    {
        var o = new EyeOutput { PresentL = true, PresentR = true, GazeValid = gazeValid, ConfL = 1, ConfR = 1, OpenL = 1, OpenR = 1 };
        if (target.HasValue)
        {
            var (x, y) = EyeGeometry.DotPosition(target.Value.Yaw, target.Value.Pitch, dist);
            var (hy, hp) = EyeGeometry.HeadAngles(x, y, dist);
            var l = EyeGeometry.EyeGaze(hy, hp, 0, ipdM, dist); var r = EyeGeometry.EyeGaze(hy, hp, 1, ipdM, dist);
            o.LeftYaw = (float)(l.Yaw + errDeg); o.LeftPitch = (float)l.Pitch; o.RightYaw = (float)(r.Yaw + errDeg); o.RightPitch = (float)r.Pitch;
        }
        return o;
    }

    static List<EyeSectionSample> CheckFrames(string category, string phase, int n, Func<int, EyeOutput> make, (double, double)? target = null, double dist = 2.0, bool settle = false) =>
        Enumerable.Range(0, n).Select(i => new EyeSectionSample { T = i / 60.0, Step = 1, Phase = phase, Category = category, Settle = settle, HasOut = true, Out = make(i), Target = target, DistM = dist }).ToList();

    static void EyeChecksEvaluate()
    {
        var rc = new EyeRecorderSettings();
        const double ipd = 0.064;
        EyeCheckResult Ev(string id, params List<EyeSectionSample>[] parts) => EyeChecks.Evaluate(id, parts.SelectMany(p => p).ToList(), ipd, new DateTime(2026, 12, 23, 10, 0, 0));
        var c0 = ((double, double)?)(0.0, 0.0);

        // which categories have a check: not the ones that only test where the eyes look
        Check(EyeChecks.Ids.SequenceEqual(new[] { EyeCategories.Relaxed, EyeCategories.Winks, EyeCategories.Smile, EyeCategories.Squint, EyeCategories.Wide, EyeCategories.Brows, EyeCategories.Empty })
              && !EyeChecks.Checkable(EyeCategories.GazeMap) && !EyeChecks.Checkable(EyeCategories.Push) && !EyeChecks.Checkable(EyeCategories.Following) && EyeChecks.Checkable(EyeCategories.Squint),
              "the checks: relaxed, winks, smile, squint, wide, eyebrows and headset off; the dots, bright screen, following, close dots and push only test the gaze and have none");

        // gaze error against the limits, a usable gaze, enough frames (smiling: the gaze is read and the eyes read open)
        var good = Ev(EyeCategories.Smile, CheckFrames(EyeCategories.Smile, "smile", 120, i => CheckOut(c0, 2, 1.0), c0));
        var off = Ev(EyeCategories.Smile, CheckFrames(EyeCategories.Smile, "smile", 120, i => CheckOut(c0, 2, 7.0), c0));
        var dropped = Ev(EyeCategories.Smile, CheckFrames(EyeCategories.Smile, "smile", 120, i => CheckOut(c0, 2, 1.0, gazeValid: i % 3 != 0), c0));
        var few = Ev(EyeCategories.Smile, CheckFrames(EyeCategories.Smile, "smile", 10, i => CheckOut(c0, 2, 1.0), c0));
        var settling = Ev(EyeCategories.Smile, CheckFrames(EyeCategories.Smile, "smile", 120, i => CheckOut(c0, 2, 1.0), c0, settle: true));
        Check(good.Pass && good.Verdict == "Pass" && good.Lines.Count == 4 && good.Lines[0].Text.Contains("1.0° median") && good.Hint == ""
              && !off.Pass && off.Verdict == "Fail" && off.Lines[0].Text.Contains("7.0° median") && off.Hint.StartsWith("Record Smiling and laughing again as a quick training, then train")
              && !dropped.Pass && dropped.Lines.Any(l => !l.Pass && l.Text.Contains("67 % of frames"))
              && !few.Pass && !few.Enough && few.Verdict == "Not enough to say" && few.Lines.Count == 0 && few.Hint.Contains("eye images arriving") && !settling.Enough,
              "gaze: 1° passes, 7° fails and says what to do, a gaze sent in two thirds of the frames fails, too few frames (or only the get-ready seconds) give no verdict: " + off.Summary);
        // an eye the app counts as not there is a frame without a gaze, and frames of another category count for nothing
        var gone = Ev(EyeCategories.Smile, CheckFrames(EyeCategories.Smile, "smile", 120, i => { var o = CheckOut(c0, 2, 1.0); o.PresentL = i % 2 == 0; return o; }, c0));
        Check(!gone.Pass && gone.Lines.Any(l => !l.Pass && l.Text.Contains("of frames"))
              && !Ev(EyeCategories.Smile, CheckFrames(EyeCategories.Squint, "smile", 120, i => CheckOut(c0, 2, 1.0), c0)).Enough,
              "an eye counted as not there counts against the gaze sent; frames of another category count for nothing");

        // squint: it must read squinted and its gaze must still be read
        EyeOutput Sq(double squint, double errDeg) { var o = CheckOut(c0, 2, errDeg); o.SquintL = o.SquintR = (float)squint; return o; }
        var sqGood = Ev(EyeCategories.Squint, CheckFrames(EyeCategories.Squint, "squint", 100, i => Sq(0.8, 4.0), c0));
        var sqNoRead = Ev(EyeCategories.Squint, CheckFrames(EyeCategories.Squint, "squint", 100, i => Sq(0.2, 4.0), c0));
        var sqLost = Ev(EyeCategories.Squint, CheckFrames(EyeCategories.Squint, "squint", 100, i => Sq(0.8, 12.0), c0));
        Check(sqGood.Pass && sqGood.Lines.Count == 4 && !sqNoRead.Pass && sqNoRead.Lines[0].Text.Contains("squint reads 0.20") && !sqNoRead.Lines[0].Pass && sqNoRead.Lines.Skip(1).All(l => l.Pass)
              && !sqLost.Pass && sqLost.Lines[0].Pass && sqLost.Lines.Any(l => !l.Pass && l.Text.Contains("while squinting 12.0° median")),
              "squint: reading squinted and a gaze within 8° pass; a squint that is not read fails; a gaze lost while squinting fails: " + sqLost.Summary);

        // wide: on when widening at the centre and off to the side, off when relaxed and when only the eyebrows rise
        EyeOutput Wd(double wide) { var o = CheckOut(c0, 2, 0); o.WideL = o.WideR = (float)wide; return o; }
        var side = ((double, double)?)(25.0, 0.0);
        List<EyeSectionSample> Wf(string phase, int n, double wide, (double, double)? at, double raw = 0.9) =>
            CheckFrames(EyeCategories.Wide, phase, n, i => Wd(wide), at).Select(x => { x.L = x.R = SR(0.9, wide: raw); return x; }).ToList();
        EyeCheckResult WdEv(double centre, double sideWide, double relaxed, double brows, double raw = 0.9) =>
            Ev(EyeCategories.Wide, Wf("wide", 100, centre, c0, raw), Wf("wide", 100, sideWide, side, raw), Wf("open_relaxed", 100, relaxed, c0, 0), Wf("brow_up", 100, brows, c0, 0.1));
        var wdGood = WdEv(0.8, 0.8, 0.05, 0.05, 0.25);
        var wdStuck = WdEv(0.8, 0.8, 0.7, 0.05);
        var wdDead = WdEv(0.2, 0.8, 0.0, 0.0);
        var wdSideDead = WdEv(0.8, 0.1, 0.0, 0.0);
        var wdBrows = WdEv(0.8, 0.8, 0.0, 0.7);
        Check(wdGood.Pass && wdGood.Lines.Count == 4 && wdGood.Lines[0].Text.Contains("the model's own reading 0.25") && !wdStuck.Pass && wdStuck.Lines.Single(l => !l.Pass).Text.Contains("when relaxed")
              && !wdDead.Pass && wdDead.Lines.Single(l => !l.Pass).Text.Contains("at the centre when widening")
              && !wdSideDead.Pass && wdSideDead.Lines.Single(l => !l.Pass).Text.Contains("off to the side when widening")
              && !wdBrows.Pass && wdBrows.Lines.Single(l => !l.Pass).Text.Contains("only the eyebrows rise"),
              "wide: reads wide when widening at the centre and off to the side, not when relaxed and not when only the eyebrows rise; any failing fails and says which, with the model's own reading: " + wdBrows.Summary);
        Check(!Ev(EyeCategories.Wide, Wf("wide", 100, 0.8, c0), Wf("open_relaxed", 100, 0.0, c0, 0), Wf("brow_up", 100, 0.0, c0, 0)).Enough,
              "wide without its off-axis widen has no verdict");

        // eyebrows
        EyeOutput Br(double up, double down) { var o = CheckOut(c0, 2, 0); o.BrowUpL = o.BrowUpR = (float)up; o.BrowDownL = o.BrowDownR = (float)down; return o; }
        var brGood = Ev(EyeCategories.Brows, CheckFrames(EyeCategories.Brows, "brow_up", 80, i => Br(0.8, 0.0), c0), CheckFrames(EyeCategories.Brows, "brow_down", 80, i => Br(0.0, 0.8), c0));
        var brBoth = Ev(EyeCategories.Brows, CheckFrames(EyeCategories.Brows, "brow_up", 80, i => Br(0.8, 0.0), c0), CheckFrames(EyeCategories.Brows, "brow_down", 80, i => Br(0.8, 0.0), c0));
        var brOff = Ev(EyeCategories.Brows, CheckFrames(EyeCategories.Brows, "brow_up", 80, i => Br(0, 0), c0), CheckFrames(EyeCategories.Brows, "brow_down", 80, i => Br(0, 0), c0));
        Check(brGood.Pass && !brBoth.Pass && !brBoth.Lines[1].Pass && brBoth.Lines[0].Pass && !brOff.Pass && brOff.Hint.Contains("Send eyebrows"), "eyebrows: a raise reads up and not down, a frown down and not up; all zero hints at the Send eyebrows switch");

        // winks and the relaxed eyes
        EyeOutput Wk(double l, double r) { var o = CheckOut(c0, 2, 0); o.OpenL = (float)l; o.OpenR = (float)r; return o; }
        var wkGood = Ev(EyeCategories.Winks, CheckFrames(EyeCategories.Winks, "wink_left", 80, i => Wk(0.05, 0.9), c0), CheckFrames(EyeCategories.Winks, "wink_right", 80, i => Wk(0.9, 0.05), c0));
        var wkBoth = Ev(EyeCategories.Winks, CheckFrames(EyeCategories.Winks, "wink_left", 80, i => Wk(0.05, 0.1), c0), CheckFrames(EyeCategories.Winks, "wink_right", 80, i => Wk(0.9, 0.05), c0));
        Check(wkGood.Pass && !wkBoth.Pass && !wkBoth.Lines[0].Pass && wkBoth.Lines[1].Pass, "winks: the winking eye reads shut and the other open; the other eye closing too fails that wink");
        EyeOutput Both(double v) { var o = CheckOut(c0, 2, 0); o.OpenL = o.OpenR = (float)v; return o; }
        var blinking = CheckFrames(EyeCategories.Relaxed, "blink_natural", 360, i => Both(i % 90 < 4 ? 0.0 : 0.95), c0);
        var staring = CheckFrames(EyeCategories.Relaxed, "blink_natural", 360, i => Both(0.95), c0);
        var rxGood = Ev(EyeCategories.Relaxed, CheckFrames(EyeCategories.Relaxed, "open_relaxed", 100, i => Both(0.95), c0), CheckFrames(EyeCategories.Relaxed, "closed", 100, i => Both(0.04), c0), blinking);
        var rxNoBlink = Ev(EyeCategories.Relaxed, CheckFrames(EyeCategories.Relaxed, "open_relaxed", 100, i => Both(0.95), c0), CheckFrames(EyeCategories.Relaxed, "closed", 100, i => Both(0.04), c0), staring);
        var rxHalf = Ev(EyeCategories.Relaxed, CheckFrames(EyeCategories.Relaxed, "open_relaxed", 100, i => Both(0.5), c0), CheckFrames(EyeCategories.Relaxed, "closed", 100, i => Both(0.04), c0), blinking);
        Check(rxGood.Pass && rxGood.Lines[2].Text.StartsWith("4 blinks") && !rxNoBlink.Pass && rxNoBlink.Lines[2].Text.StartsWith("0 blinks") && !rxHalf.Pass && !rxHalf.Lines[0].Pass,
              "relaxed and blinking: open reads open, closed reads shut, and the blinks are seen (4 in 6 s here)");
        var smile = Ev(EyeCategories.Smile, CheckFrames(EyeCategories.Smile, "smile", 100, i => Both(0.9), c0));
        Check(smile.Pass && !Ev(EyeCategories.Smile, CheckFrames(EyeCategories.Smile, "smile", 100, i => Both(0.3), c0)).Pass, "smiling: the gaze is read and the eyes read open");
    }

    /// <summary>A real check run: the script through EyeSection, frames fed with the engine's output, judged.</summary>
    static void EyeChecksRun()
    {
        var rc = new EyeRecorderSettings();
        const double ipd = 0.064;
        foreach (bool squintRead in new[] { true, false })
        {
            var script = EyeChecks.Steps(EyeCategories.Squint, rc);
            var sec = new EyeSection("check_squint", rc, null, null, 64, null, null, script, "Check: Squint");
            double t0 = 300; sec.Advance(t0); sec.Continue();
            double start = t0 + 1; sec.Advance(start);
            double t = start;
            for (int k = 1; k < script.Count; t += script[k].Duration, k++)
                for (double u = 0; u < script[k].Duration; u += 1 / 60.0)
                {
                    if (Math.Abs(u * 20 - Math.Round(u * 20)) < 0.01) sec.Advance(t + u);
                    var o = CheckOut(script[k].TargetAt(u), script[k].DistM, 3.0);
                    o.SquintL = o.SquintR = squintRead ? 0.85f : 0.1f;
                    sec.Feed(new[] { SR(0.5), SR(0.5) }, t + u, o);
                }
            sec.End(false, null);
            var res = EyeChecks.Evaluate(EyeCategories.Squint, sec.Samples, ipd);
            Check(res.Enough && res.Pass == squintRead && sec.Name == "Check: Squint" && !sec.Keeping && sec.Samples.Where(x => x.Phase != "done").All(x => x.Category == EyeCategories.Squint) && script.Count(s => s.Phase == "squint") == 4
                  && sec.Samples.Where(x => x.Phase == "squint" && !x.Settle).Select(x => x.Target.Value).Distinct().Count() == 4,
                  "a check run through the section: four squints (centre, each side, a corner), nothing kept; " + (squintRead ? "a squint that is read and a gaze 3° off passes" : "a squint that is not read fails") + ": " + res.Summary);
        }
        // every category has a check script of its own, and the one for everything runs them in order, nothing kept
        var all = EyeChecks.StepsAll(rc);
        var order = all.Where(s => s.Category != null).Select(s => s.Category).Distinct().ToList();
        Check(EyeChecks.Ids.All(id => EyeChecks.Steps(id, rc).Count(s => !s.Wait && s.Phase != "done") >= 1 && EyeChecks.Steps(id, rc).Where(s => s.Category != null).All(s => s.Category == id))
              && order.SequenceEqual(EyeChecks.Ids) && all[0].Wait && all.Count(s => s.Wait) == 1 && EyeProtocol.TotalSeconds(all) < 240
              && EyeChecks.Ids.All(id => EyeChecks.Steps(id, rc)[0].Text.StartsWith("Check: " + EyeCategories.Name(id))),
              "a check script for each category that has a check, and one for everything in order (" + EyeProtocol.TotalSeconds(all).ToString("0", CultureInfo.InvariantCulture) + " s)");
    }

    static void EyeChecksHistory()
    {
        string dir = Path.Combine(sandbox, "eye-check-history"); Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, EyeCheckHistory.FileName);
        if (File.Exists(path)) File.Delete(path);
        EyeCheckResult R(string id, int day, bool pass, int passingLines, bool enough = true)
        {
            var r = new EyeCheckResult { Id = id, When = new DateTime(2026, 12, day, 10, 0, 0), Pass = pass, Enough = enough, Hint = pass ? "" : "Record it again." };
            for (int i = 0; i < 3; i++) r.Lines.Add(new EyeCheckLine { Text = "line " + i, Pass = i < passingLines });
            return r;
        }
        Check(EyeCheckHistory.Load(path).Count == 0 && EyeCheckHistory.Append(path, new[] { R("squint", 20, false, 1), R("wide", 20, true, 3) }) == null && EyeCheckHistory.Load(path).Count == 2,
              "no file: no history; results are appended");
        EyeCheckHistory.Append(path, new[] { R("squint", 21, false, 2) });
        var h = EyeCheckHistory.Load(path);
        var sq = h.Where(r => r.Id == "squint").OrderBy(r => r.When).ToList();
        Check(h.Count == 3 && sq.Count == 2 && sq[1].Lines.Count == 3 && sq[1].Lines.Count(l => l.Pass) == 2 && sq[1].Hint == "Record it again." && !sq[1].Pass && sq[1].When == new DateTime(2026, 12, 21, 10, 0, 0),
              "results read back as written, lines and hint included");
        Check(EyeCheckHistory.Trend(h, "squint") == "better than last time" && EyeCheckHistory.Trend(h, "wide") == "" && EyeCheckHistory.Latest(h)["squint"].When.Day == 21,
              "the trend: more lines passing than last time is better; one result has no trend");
        EyeCheckHistory.Append(path, new[] { R("squint", 22, true, 3) });
        EyeCheckHistory.Append(path, new[] { R("squint", 23, false, 0) });
        h = EyeCheckHistory.Load(path);
        Check(EyeCheckHistory.Trend(h, "squint") == "worse than last time" && EyeCheckHistory.Trend(h.Concat(new[] { R("squint", 24, false, 0) }), "squint") == "same as last time",
              "a pass beats a fail; the same as before says so");
        EyeCheckHistory.Append(path, Enumerable.Range(1, 25).Select(i => R("brows", 1 + i % 28 == 0 ? 28 : 1 + i % 28, true, 3)).ToList());
        var brows = EyeCheckHistory.Load(path).Where(r => r.Id == "brows").ToList();
        Check(brows.Count == EyeCheckHistory.KeepPer && EyeCheckHistory.Load(path).Count(r => r.Id == "squint") == 4, "the newest " + EyeCheckHistory.KeepPer + " results of each category are kept");
        File.WriteAllText(path, "{ nonsense");
        Check(EyeCheckHistory.Load(path).Count == 0, "an unreadable file is an empty history");
    }
    /// <summary>
    /// The check must fail when the tracking is wrong, not only pass when it is right: a good output of every check is faulted in the ways
    /// a mis-tracking model fails (a gaze offset, a mirrored gaze, a frozen gaze, a lost gaze, brows read as wide, a wink that shuts both
    /// eyes, eyes counted as there with the headset off), and each fault must turn it to a fail. A good output must pass first.
    /// </summary>
    static void EyeChecksFaults()
    {
        var rc = new EyeRecorderSettings();
        const double ipd = 0.064;
        var targets = new (double, double)?[] { (0.0, 0.0), (-rc.GridYawDeg, 0.0), (rc.GridYawDeg, 0.0), (rc.GridYawDeg, rc.GridPitchDeg) };
        // the squint check, the engine's output as a function of the dot (what the engine would send for a perfect, a faulted or a stuck model)
        EyeCheckResult Squint(Func<(double, double)?, EyeOutput> out_)
        {
            var s = targets.SelectMany(t => CheckFrames(EyeCategories.Squint, "squint", 70, i => out_(t), t)).ToList();
            return EyeChecks.Evaluate(EyeCategories.Squint, s, ipd, new DateTime(2026, 12, 23));
        }
        EyeOutput Read((double, double)? t, double err, double squint = 0.8, Func<EyeOutput, EyeOutput> fault = null)
        {
            var o = CheckOut(t, 2, err); o.SquintL = o.SquintR = (float)squint;
            return fault == null ? o : fault(o);
        }
        Check(Squint(t => Read(t, 0.5)).Pass, "a good squint output passes (the faults below are judged against this)");

        // the limit is where it is: 7° passes, 9° fails (the median limit is 8°)
        var sweep = new[] { 0.0, 3, 6, 7, 9, 12 }.Select(e => (e, Squint(t => Read(t, e)).Pass)).ToList();
        Check(sweep.Where(x => x.e <= 7).All(x => x.Item2) && sweep.Where(x => x.e >= 9).All(x => !x.Item2),
              "gaze offset while squinting: passes up to 7°, fails from 9° (" + string.Join(", ", sweep.Select(x => x.e.ToString("0", CultureInfo.InvariantCulture) + "° " + (x.Item2 ? "pass" : "fail"))) + ")");

        // faults that must fail
        Check(!Squint(t => Read(t, 0.5, fault: o => { o.LeftYaw = -o.LeftYaw; o.RightYaw = -o.RightYaw; return o; })).Pass, "a mirrored yaw (right reads as left) fails");
        Check(!Squint(t => Read(t, 0.5, fault: o => { o.LeftYaw = o.RightYaw = o.LeftPitch = o.RightPitch = 0; return o; })).Pass, "a frozen gaze (always straight ahead) fails at the sides and the corner");
        Check(!Squint(t => Read(t, 0.5, fault: o => { o.GazeValid = false; return o; })).Pass, "a gaze that is never sent fails");
        Check(!Squint(t => Read(t, 0.5, fault: o => { o.PresentR = false; return o; })).Pass, "an eye counted as not there fails");
        Check(!Squint(t => Read(t, 0.5, squint: 0.0)).Pass, "a squint that reads as nothing fails");
        Check(!Squint(t => { var o = Read(t, 0.5); if (t.Value.Item1 > 20) o.LeftYaw += 15; return o; }).Pass, "a gaze right at the centre but 15° off at the right fails: the check dots at the sides are judged too");

        // wide: eyebrows read as wide, and wide that dies off axis
        EyeOutput Wd(double w) { var o = CheckOut((0.0, 0.0), 2, 0); o.WideL = o.WideR = (float)w; return o; }
        var side = ((double, double)?)(25.0, 0.0);
        List<EyeSectionSample> Wf(string phase, double w, (double, double)? at) => CheckFrames(EyeCategories.Wide, phase, 100, i => Wd(w), at);
        bool WideOk(double centre, double sideW, double relaxed, double brow) =>
            EyeChecks.Evaluate(EyeCategories.Wide, Wf("wide", centre, (0.0, 0.0)).Concat(Wf("wide", sideW, side)).Concat(Wf("open_relaxed", relaxed, (0.0, 0.0))).Concat(Wf("brow_up", brow, (0.0, 0.0))).ToList(), ipd).Pass;
        Check(WideOk(0.85, 0.8, 0.02, 0.05) && !WideOk(0.85, 0.8, 0.02, 0.6) && !WideOk(0.85, 0.15, 0.02, 0.05) && !WideOk(0.85, 0.8, 0.5, 0.05) && !WideOk(0.1, 0.8, 0.02, 0.05),
              "wide passes only when it reads on at the centre and off to the side and off when relaxed and off when only the brows rise");

        // winks: both eyes shutting, or the open eye not reading open
        EyeOutput Wk(double l, double r) { var o = CheckOut((0.0, 0.0), 2, 0); o.OpenL = (float)l; o.OpenR = (float)r; return o; }
        bool WinkOk(double lShut, double lOther, double rShut, double rOther) => EyeChecks.Evaluate(EyeCategories.Winks,
            CheckFrames(EyeCategories.Winks, "wink_left", 80, i => Wk(lShut, lOther), (0.0, 0.0)).Concat(CheckFrames(EyeCategories.Winks, "wink_right", 80, i => Wk(rOther, rShut), (0.0, 0.0))).ToList(), ipd).Pass;
        Check(WinkOk(0.05, 0.95, 0.05, 0.95) && !WinkOk(0.05, 0.1, 0.05, 0.95) && !WinkOk(0.6, 0.95, 0.05, 0.95) && !WinkOk(0.05, 0.4, 0.05, 0.95),
              "winks: the winking eye must read shut and the other open; both shut, a half shut, or the other eye dimmed all fail");

        // headset off: an eye still counted as there
        List<EyeSectionSample> Empty(Func<int, bool> present) => CheckFrames(EyeCategories.Empty, "no_eye", 120, i => { var o = CheckOut(null, 2, 0); o.PresentL = o.PresentR = present(i); return o; });
        Check(EyeChecks.Evaluate(EyeCategories.Empty, Empty(i => false), ipd).Pass
              && !EyeChecks.Evaluate(EyeCategories.Empty, Empty(i => true), ipd).Pass,
              "headset off: passes when neither eye is counted as there, fails when an eye still is");
    }
}
