using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using DreamAirEye.Backend;
using DreamAirEye.Eye;

// The refresh recording: the composition tried in training, built by category, added to the full recordings and never taken for one.
static partial class Program
{
    static void EyeRefreshPrompts()
    {
        var rc = new EyeRecorderSettings();
        var steps = EyeProtocol.BuildRefresh(rc, new Random(4));
        string N(double v) => Math.Round(v, 1).ToString("0.#", CultureInfo.InvariantCulture);
        string Say(EyeStep s) => s.Phase + (s.Path != null ? "" : " " + N(s.Target.Value.Yaw) + "," + N(s.Target.Value.Pitch))
            + (s.Arrow > 0 ? " " + EyeProtocol.SlipDirections[s.Arrow - 1].Said : "") + (s.Phase == "wide" && s.BrowDown == 1 ? " frown" : "");
        var prompts = steps.Where(s => !s.Wait && s.Phase != "done").ToList();
        var expected = new Dictionary<string, string>
        {
            [EyeCategories.GazeMap] = "grid -25,-20;grid -25,20;grid 25,-20;grid 25,20;grid -25,0;grid 25,0;grid 0,-10;grid 0,10;grid -8.3,-20;grid -8.3,20;grid 8.3,-20;grid 8.3,20;grid -8.3,0;grid 8.3,0;grid 16.7,10;grid -16.7,-10;"
                + "grid_inner -4.9,4.9;grid_inner 4.9,4.9;grid_inner -2.8,-2.8;grid_inner 2.8,-2.8",
            [EyeCategories.Following] = "pursuit",
            [EyeCategories.Push] = "slip_push 0,0 left;slip_push 0,0 up;slip_push -8.3,10 right;slip_push 8.3,-10 left",
            [EyeCategories.Relaxed] = "open_relaxed 0,0;closed 0,0;half_closed 0,0;blink_natural -20,0",
            [EyeCategories.Winks] = "wink_left 0,0;wink_right 0,0",
            [EyeCategories.Squint] = "squint 0,0;squint 0,20;squint -25,0;squint 25,0",
            [EyeCategories.Wide] = "open_relaxed 0,0;wide 0,0;wide 0,0 frown;wide -25,0;wide 25,0",
        };
        var got = prompts.GroupBy(s => s.Category).ToDictionary(g => g.Key, g => g.Select(Say).ToList());
        var wrong = expected.Where(e => !got.ContainsKey(e.Key) || !got[e.Key].OrderBy(x => x, StringComparer.Ordinal).SequenceEqual(e.Value.Split(';').OrderBy(x => x, StringComparer.Ordinal))).Select(e => e.Key + ": " + (got.ContainsKey(e.Key) ? string.Join(";", got[e.Key]) : "none")).ToList();
        Check(wrong.Count == 0 && got.Count == expected.Count && prompts.Count == 40, "the 40 prompts tried in training, at their places: " + string.Join(" | ", wrong));
        var other = EyeProtocol.BuildRefresh(rc, new Random(5)).Where(s => s.Category == EyeCategories.GazeMap && !s.Wait).Select(Say);
        Check(got[EyeCategories.Relaxed].Last() == "blink_natural -20,0" && got[EyeCategories.Wide][0] == "open_relaxed 0,0" && got[EyeCategories.GazeMap].Skip(16).All(x => x.StartsWith("grid_inner"))
              && !got[EyeCategories.GazeMap].SequenceEqual(other), "blinking last, the wide baseline first, the dots shuffled, the grid's before the inner ones");
        var blocks = prompts.Select(s => s.Category).Distinct().ToList();
        Check(blocks.SequenceEqual(EyeCategories.Ids.Where(expected.ContainsKey)) && steps.Count(s => s.Wait) == 7 && steps[0].Phase == "intro"
              && blocks.Skip(1).All(c => { var b = steps[steps.FindIndex(s => s.Category == c && !s.Wait) - 1]; return b.Wait && b.Phase == "break" && b.Category == c; }),
              "seven categories in order, each after its own break");
        string breaks = string.Join("\n", steps.Where(s => s.Phase == "break").Select(s => s.Text + "\n" + s.Say));
        var never = new[] { "jumping", "goes dark", "looking up", "slow", "tilted", "following a moving", "raised" }.Where(breaks.Contains).ToList();
        Check(never.Count == 0, "the breaks name no prompt a refresh leaves out: " + string.Join(", ", never));
        double seconds = prompts.Sum(s => s.Duration);
        Check(Math.Abs(seconds - 200) < 1e-6 && Math.Abs(EyeProtocol.TotalSeconds(steps) - 203) < 1e-6, "200 s of prompts and the 3 s done screen: " + seconds);
    }

    static string FakeRecording(string sessions, string name, string note, bool topUp, bool aborted = false, string section = null, bool quick = false)
    {
        string folder = Path.Combine(sessions, name);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "labels.csv"), "frame_id,eye\r\n");
        File.WriteAllText(Path.Combine(folder, "meta.json"), "{\"ended\":\"then\",\"aborted\":" + (aborted ? "true" : "false") + ",\"topup\":" + (topUp ? "true" : "false")
            + ",\"quick\":" + (quick ? "true" : "false") + ",\"note\":\"" + note + "\"" + (section == null ? "" : ",\"category\":\"" + section + "\"")
            + ",\"steps\":[{\"phase\":\"open_relaxed\",\"category\":\"relaxed\"}]}");
        return folder;
    }

    static void EyeRefreshBesideFull()
    {
        var rig = new EyeHostRig("eye-refresh") { TypeKey = "DreamAir" };
        var host = rig.Make();
        var training = host.Training;
        string sessions = EyeModels.SessionsDir(host.TypeDir);
        FakeRecording(sessions, "2026-12-01_10-00-00", "", true);
        FakeRecording(sessions, "2026-12-01_10-01-00", EyeRecordings.RefreshNote, true);
        FakeRecording(sessions, "2026-12-01_10-02-00", "category: Winks", true, section: EyeCategories.Winks);
        FakeRecording(sessions, "2026-12-01_10-03-00", "", false, aborted: true);
        FakeRecording(sessions, "2026-12-01_10-04-00", "", false, quick: true);
        training.RaiseAll();
        string refused = training.Refresh();
        Check(!training.CanRefresh && !EyeRecordings.HasFull(sessions) && refused.Contains("full recording") && rig.Cameras.Count == 0,
              "no complete full recording (only a top-up, a refresh, a category, a stopped and a short one): no refresh, and it says why: " + refused);
        string full = FakeRecording(sessions, "2026-12-02_10-00-00", "", false);
        string newer = FakeRecording(sessions, "2026-12-03_10-00-00", EyeRecordings.RefreshNote, true);
        training.Poll();
        var row = training.Categories.First(c => c.Id == EyeCategories.Relaxed);
        Check(training.CanRefresh, "with a full recording the refresh is offered");
        Check(row.Latest == full && EyeRecordings.Latest(sessions, EyeCategories.Relaxed) == full && EyeRecordings.List(sessions).First(r => r.Folder == newer).What == "Refresh"
              && EyeRecordings.List(sessions).First(r => r.Folder == full).What == "Full recording",
              "a newer refresh is listed as one; the category's last recording, what Leave out changes and what the calibration is redone from stay the full one");
    }

    static void EyeRefreshRun()
    {
        var rec = new EyeRecording(EyeProtocol.BuildRefresh(new EyeRecorderSettings(), new Random(6)), new EyeRecorderSettings(), Path.Combine(sandbox, "eye-refresh-run"), 64,
            new FakeCues(), null, null, true, EyeRecordings.RefreshNote);
        var d = new Driver(rec, EyeTestJpegs()[0]);
        do
        {
            d.Until(p => rec.Waiting);
            if (!d.P.Done) rec.Continue();
        } while (!d.P.Done);
        string said = null; rec.Finished += (f, m) => said = m;
        Check(rec.Name == "Refresh recording", "it is called the refresh recording");
        rec.End(false, null);
        var meta = ReadJson(Path.Combine(rec.Folder, "meta.json"));
        Check((bool)meta["topup"] && (string)meta["note"] == "refresh" && !(bool)meta["aborted"] && said.StartsWith("Recording saved: ") && !said.Contains("No pictures")
              && EyeRecordings.CategoriesIn(rec.Folder).Count == 7, "run to the end: a top-up with the note refresh, seven categories: " + said);
        string py = EyePython();
        if (py == null) { Console.WriteLine("  SKIP no Python venv (set DAE_EYE_PYTHON)"); return; }
        string json = Path.Combine(sandbox, "eye-refresh.json");
        RunEyePython(py, @"
import json, sys
from dae_eye import data
s = data.Session(sys.argv[1])
json.dump({'rows': len(s.rows), 'complete': bool(s.complete), 'full': bool(s.full)}, open(sys.argv[2], 'w'))
", rec.Folder, json);
        var g = ReadJson(json);
        Check(Dbl(g["rows"]) > 1000 && (bool)g["complete"] && !(bool)g["full"], "the trainer reads it as complete and not full (" + Dbl(g["rows"]) + " rows)");
    }
}
