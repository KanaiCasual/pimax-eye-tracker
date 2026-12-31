using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DreamAirEye.Backend;
using DreamAirEye.Eye;
using HeadsetOverlays = DreamAirEye.Overlay.HeadsetOverlays;

// Recording, quick calibration and training for the eye engine (design §3.3, §7): the recording script against the original's
// protocol.py (from the original's own repository, a reference only), the head-locked dot geometry, the session writer read by
// The app's data loader (tools\dae_eye) and trained on by the app's trainer through EyeTrainer (the original's venv
// standing in for the downloaded tools), the quick calibration's fit, the trainer's progress lines and the tools' verification
// wording. Python runs only in the sandbox; training uses the GPU only while no VR runs.
static partial class Program
{
    /// <summary>The original's venv (DAE_EYE_PYTHON), standing in for DreamAirEye\eye\toolchain; null when absent.</summary>
    static string EyePython()
    {
        string p = Environment.GetEnvironmentVariable("DAE_EYE_PYTHON");
        return File.Exists(p) ? p : null;
    }

    /// <summary>tools: The app's trainer (the dae_eye package) as the app ships it.</summary>
    static string EyeToolsDir => Path.GetDirectoryName(Path.GetDirectoryName(FindUp(@"tools\dae_eye\train.py")));

    /// <summary>
    /// The original's own repository (DAE_EYE_ORIGINAL_DIR), holding the original eyetrack package that the app's ports
    /// (the recording protocol, the pupil search) are checked against; null when absent. The app does not ship it.
    /// </summary>
    static string OriginalToolsDir
    {
        get
        {
            string d = Environment.GetEnvironmentVariable("DAE_EYE_ORIGINAL_DIR") ?? "";
            return File.Exists(Path.Combine(d, "eyetrack", "protocol.py")) ? d : null;
        }
    }

    /// <summary>Runs a Python script (written to the sandbox) with the payload's dae_eye importable; returns stdout, throws with stderr on failure.</summary>
    static string RunEyePython(string py, string script, params string[] args) => RunPythonIn(EyeToolsDir, py, script, args);

    /// <summary>Runs a Python script (written to the sandbox) from <paramref name="cwd"/>, its packages importable.</summary>
    static string RunPythonIn(string cwd, string py, string script, params string[] args)
    {
        string dir = Path.Combine(sandbox, "eye-py");
        Directory.CreateDirectory(dir);
        string file = Path.Combine(dir, "s" + Guid.NewGuid().ToString("N") + ".py");
        File.WriteAllText(file, "import os, sys\nsys.path.insert(0, os.getcwd())\n" + script, new UTF8Encoding(false));
        var psi = new ProcessStartInfo(py, "\"" + file + "\" " + string.Join(" ", args.Select(a => "\"" + a + "\"")))
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = cwd };
        EyeToolchain.PythonEnvironment(psi);
        using (var p = Process.Start(psi))
        {
            var err = p.StandardError.ReadToEndAsync();
            string stdout = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(300000)) { try { p.Kill(); } catch { } throw new TimeoutException("python timed out"); }
            if (p.ExitCode != 0) throw new InvalidOperationException("python failed: " + err.Result);
            return stdout;
        }
    }

    /// <summary>The VR processes that keep the GPU off limits for tests (the house rule: no GPU work while they run).</summary>
    static string VrProcessRunning()
    {
        foreach (var n in new[] { "vrserver", "vrcompositor", "VRChat" })
        {
            var ps = Process.GetProcessesByName(n);
            foreach (var p in ps) p.Dispose();
            if (ps.Length > 0) return n;
        }
        return null;
    }

    /// <summary>
    /// While VR runs, hides the GPU from the Python children started meanwhile (CUDA_VISIBLE_DEVICES=-1, so PyTorch trains on
    /// the CPU) and says so; restores the variable when disposed.
    /// </summary>
    sealed class CpuWhileVr : IDisposable
    {
        readonly string before;
        readonly bool set;
        public readonly string Note;
        public CpuWhileVr()
        {
            string vr = VrProcessRunning();
            if (vr == null) { Note = "on the GPU if there is one (no VR running)"; return; }
            before = Environment.GetEnvironmentVariable("CUDA_VISIBLE_DEVICES");
            Environment.SetEnvironmentVariable("CUDA_VISIBLE_DEVICES", "-1");
            set = true;
            Note = "on the CPU: " + vr + " is running";
        }
        public void Dispose() { if (set) Environment.SetEnvironmentVariable("CUDA_VISIBLE_DEVICES", before); }
    }

    static Dictionary<string, object> ReadJson(string path) =>
        (Dictionary<string, object>)new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.DeserializeObject(File.ReadAllText(path));

    static double Dbl(object o) => o == null ? double.NaN : EyeConfig.Number(o);
    static bool Same(double a, double b, double tol = 1e-9) => double.IsNaN(a) ? double.IsNaN(b) : !double.IsNaN(b) && Math.Abs(a - b) <= tol;

    sealed class FakeCues : IEyeCues
    {
        public double Now;
        public readonly List<(double T, string What)> Log = new List<(double, string)>();
        public void Say(string text) => Log.Add((Now, "say:" + text));
        public void Beep(int hz, int ms) => Log.Add((Now, "beep:" + hz + "/" + ms));
        public void Tone(int hz) => Log.Add((Now, "tone:" + hz));
        public bool Speaking { get; set; }
    }

    /// <summary>The app's trainer's labels: each eye's direction to a dot (dae_eye.data.eye_direction).</summary>
    const string EyeDirectionPy = @"
import json, sys
from dae_eye.data import eye_direction
gaze = []
for y in (-30.0, -12.5, 0.0, 7.0, 25.0):
    for p in (-20.0, -5.0, 0.0, 14.0, 26.0):
        for eye in ('left', 'right'):
            for ipd in (0.058, 0.064, 0.071):
                for d in (1.0, 2.0):
                    gy, gp = eye_direction(y, p, eye, ipd, d)
                    gaze.append([y, p, eye, ipd, d, gy, gp])
json.dump(gaze, open(sys.argv[1], 'w'))
";

    // ------------------------------------------------------------ the app's recording script

    static void EyeProtocolScript()
    {
        var rc = new EyeRecorderSettings();
        var all = EyeProtocol.Build(rc, new Random(1));
        var steps = all.Where(s => !s.Wait).ToList();
        List<EyeStep> Of(string phase) => steps.Where(s => s.Phase == phase).ToList();
        bool Near(double a, double b) => Math.Abs(a - b) < 1e-9;
        bool At(EyeStep s, double y, double p) => s.Target.HasValue && Near(s.Target.Value.Yaw, y) && Near(s.Target.Value.Pitch, p);

        double total = EyeProtocol.TotalSeconds(all);
        Check(Near(total, 960.6), "the full session is " + total.ToString("0.0") + " s of prompts (" + (total / 60).ToString("0.0") + " minutes): 35 dots, 20 outer dots and 16 dots near the centre at 2.2 s, "
              + "9 bright dots at 2.2 s and 3 s to adapt, a 20 s and a 12 s moving dot, 18 jumps at 1.2 s, 5 close dots at 2.5 s, 12 headset pushes at 9 s, "
              + "28 eyelid holds and the Wide baseline hold and 6 wide-with-brows holds and 4 wide holds in the corners and 12 winks (4 at the centre, 8 at the grid's edges) at 6.5 s, 2 squints following a dot at 10 s, 4 smiles at 5.5 s, 4 tilted winks at 7.5 s, 10 eyebrow holds at 5 s, 9 slow ramps at 11 s, 3 × 9 s of blinking, 25 s with the headset off (one step), 3 s 'done'");

        // the dots: the grid, its outer ring again
        var grid = Of("grid"); var edge = Of("grid_edge"); var check = Of("grid_check");
        bool timing = grid.Concat(edge).Concat(check).All(s => s.Kind == "fixation" && Near(s.Settle, 0.7) && Near(s.Duration - s.Settle, 1.5) && s.ShrinkDot);
        var ring = grid.Select(s => s.Target.Value).Where(t => Near(Math.Abs(t.Yaw), 25) || Near(Math.Abs(t.Pitch), 20)).Select(t => (Math.Round(t.Yaw, 6), Math.Round(t.Pitch, 6))).OrderBy(t => t).ToList();
        var edgeT = edge.Select(s => (Math.Round(s.Target.Value.Yaw, 6), Math.Round(s.Target.Value.Pitch, 6))).ToList();
        Check(grid.Count == 35 && timing && ring.Count == 20 && edgeT.OrderBy(t => t).SequenceEqual(ring) && !edgeT.SequenceEqual(ring),
              "dots: 35 on the ±25° by ±20° 7×5 grid, then its 20 outer dots (|yaw| 25° or |pitch| 20°) again, shuffled; each 0.7 s to get there and 1.5 s recorded");
        // the dots near the centre and the small moving dot: the recordings had no gaze 3–8° out, a dead zone round (0, 0)
        var inner = Of("grid_inner");
        var innerT = inner.Select(s => s.Target.Value).ToList();
        var rings = innerT.GroupBy(t => Math.Round(Math.Sqrt(t.Yaw * t.Yaw + t.Pitch * t.Pitch), 6)).OrderBy(g => g.Key).ToList();
        bool dirs = rings.All(g => g.Select(t => (int)Math.Round(Math.Atan2(t.Pitch, t.Yaw) / (Math.PI / 4) + 8) % 8).Distinct().Count() == 8);
        Check(inner.Count == 16 && rings.Select(g => g.Key).SequenceEqual(new[] { 4.0, 7.0 }) && dirs
              && inner.All(s => s.Kind == "fixation" && Near(s.Settle, 0.7) && Near(s.Duration - s.Settle, 1.5) && s.ShrinkDot),
              "dots near the centre: 8 directions on rings 4° and 7° out, 0.7 s to get there and 1.5 s recorded");
        var pur = Of("pursuit");
        var small = Enumerable.Range(0, 1200).Select(i => pur.Count == 2 ? pur[1].Path(pur[1].Settle + i * (pur[1].Duration - pur[1].Settle) / 1200) : (99.0, 99.0)).ToList();
        Check(pur.Count == 2 && Near(pur[0].Duration, 20) && Near(pur[1].Duration, 12) && small.All(t => Math.Abs(t.Item1) <= 8 + 1e-9 && Math.Abs(t.Item2) <= 7 + 1e-9)
              && small.Max(t => Math.Abs(t.Item1)) > 7 && small.Max(t => Math.Abs(t.Item2)) > 6
              && small.Count(t => { double r = Math.Sqrt(t.Item1 * t.Item1 + t.Item2 * t.Item2); return r >= 3 && r <= 8; }) > 480,
              "the moving dot twice: 20 s over the grid, then 12 s within ±8° by ±7°, over 40 % of the recorded part 3–8° from the centre");
        Check(pur.All(p => Near(p.Settle, EyeProtocol.PursuitSettleS) && Near(EyeProtocol.PursuitSettleS, 3.0) && p.BeepStart && p.Path(0) == (0.0, 0.0) && p.Path(p.Settle - 0.1) == (0.0, 0.0) && p.Path(p.Settle + 3) != (0.0, 0.0)),
              "each moving dot gets a 3 s get-ready countdown with the dot still at the centre, and starts moving, with a beep, when it ends");
        Check(check.Count == 0, "no check dots end the categories");
        int First(string ph) => steps.FindIndex(s => s.Phase == ph);
        var cats = steps.Where(x => x.Category != null).Select(x => x.Category).Distinct().ToList();
        Check(steps.FindLastIndex(s => s.Phase == "grid") < First("grid_edge") && steps.FindLastIndex(s => s.Phase == "grid_edge") < First("grid_inner")
              && cats.SequenceEqual(EyeCategories.Ids) && Enumerable.Range(1, steps.Count - 1).All(i => EyeCategories.Ids.ToList().IndexOf(steps[i].Category ?? steps[i - 1].Category ?? "") >= EyeCategories.Ids.ToList().IndexOf(steps[i - 1].Category ?? ""))
              && steps.Where(x => x.Category == null).All(x => x.Phase == "done") && steps[steps.Count - 1].Phase == "done",
              "in order: the 11 categories (the dots, the bright screen, following, close dots, pushes, relaxed and blinking, winks, smiles, squint, wide, eyebrows), then done");

        // winks
        var winks = Of("wink_left").Concat(Of("wink_right")).ToList();
        Check(Of("wink_left").Count == 6 && Of("wink_right").Count == 6 && winks.All(s => Near(s.Settle, 2.0) && Near(s.Duration, 6.5))
              && Of("closed").Concat(Of("half_closed")).All(s => Near(s.Settle, 3.0) && Near(s.Duration, 6.5)),
              "winks: two per side at the centre and one per side at each of the grid's four edges, 2.0 s to get ready and 4.5 s recorded (the other holds 3.0 s and 3.5 s)");
        Check(EyeProtocol.WinkTargets(rc).All(t => Of("wink_left").Any(s => At(s, t.Yaw, t.Pitch)) && Of("wink_right").Any(s => At(s, t.Yaw, t.Pitch)))
              && Of("wink_left").Count(s => At(s, 0, 0)) == 2 && Of("wink_right").Count(s => At(s, 0, 0)) == 2,
              "each eye winks at the centre twice and once at the hard look to each side, up and down: an open eye is not read as wide or brow up out there");
        var wl = Of("wink_left")[0].LabelsAt(4); var wr = Of("wink_right")[0].LabelsAt(4);
        Check(wl.OpennessL == 0 && wl.OpennessR == 1 && wl.GazeValidL == 0 && wl.GazeValidR == 1 && wr.OpennessR == 0 && wr.OpennessL == 1 && wr.GazeValidR == 0 && wr.GazeValidL == 1,
              "a wink's labels: the closed eye 0 with no gaze, the open eye 1 with its gaze");

        // squints: openness and gaze written into the step
        var sq = Of("squint"); var wd = Of("wide");
        var sqAt = new[] { (0.0, 0.0), (-25.0, 0.0), (25.0, 0.0), (0.0, 20.0), (0.0, -20.0) };
        var sqHolds = sq.Where(s => s.Path == null).ToList(); var sqFollow = sq.Where(s => s.Path != null).ToList();
        Check(sq.Count == 15 && sqHolds.Count == 13 && sq.All(s => { var l = s.LabelsAt(s.Settle + 1); return l.OpennessL == 0.6 && l.OpennessR == 0.6 && l.Squint == 1 && l.GazeValidL == 1 && l.GazeValidR == 1; })
              && sqAt.All(t => sqHolds.Any(s => At(s, t.Item1, t.Item2)))
              && EyeProtocol.SquintGazeTargets(rc).All(t => sqHolds.Any(s => At(s, t.Yaw, t.Pitch))) && sqHolds.Select(s => s.Target.Value).Distinct().Count() == 13,
              "squint holds at 13 different places (the centre, the grid's edges ±25° across and ±20° up and down, half way out, and four diagonals): squint 1, openness 0.6 and the gaze counted, written into the step");
        double Reach(EyeStep s, Func<(double Yaw, double Pitch), double> f) { double m = 0; for (double t = s.Settle; t <= s.Duration; t += 0.05) m = Math.Max(m, Math.Abs(f(s.TargetAt(t).Value))); return m; }
        Check(sqFollow.Count == 2 && sqFollow.All(s => s.Duration - s.Settle == 7.0 && s.SayAlways && Reach(s, p => p.Yaw) > 15 && Reach(s, p => p.Pitch) > 10 && s.LabelsAt(s.Settle + 2).GazeValidL == 1)
              && !sqFollow[0].TargetAt(sqFollow[0].Settle + 3).Equals(sqFollow[1].TargetAt(sqFollow[1].Settle + 3)),
              "two squints follow a moving dot over most of the field (more than 15° across and 10° up or down in the 7 s recorded) on two different paths, with the gaze counted");
        Check(wd.Count == 15 && wd.All(s => { var l = s.LabelsAt(s.Settle + 1); return l.Wide == 1 && l.OpennessL == 1 && l.GazeValidL == 1; })
              && sqAt.All(t => wd.Any(s => At(s, t.Item1, t.Item2))) && EyeProtocol.WideCorners(rc).All(t => wd.Any(s => At(s, t.Yaw, t.Pitch))),
              "wide holds at the centre, the grid's edges and the four corners (and, at the centre and the two sides, with the brows raised and with them down), so an eye looking far out or into a corner is seen wide: wide 1, open, with its gaze");
        var sr = Of("slow_squint");
        bool ramps = sr.Count == 3 && sr.All(s =>
        {
            double r = s.Duration - s.Settle;
            var a = s.LabelsAt(s.Settle); var q = s.LabelsAt(s.Settle + r / 4); var m = s.LabelsAt(s.Settle + r / 2); var z = s.LabelsAt(s.Duration);
            return a.Squint == 0 && a.OpennessL == 1 && a.OpennessR == 1 && Near(q.Squint, 0.5) && Near(q.OpennessL, 0.8) && Near(q.OpennessR, 0.8)
                && m.Squint == 1 && m.OpennessL == 0.6 && m.OpennessR == 0.6 && z.Squint == 0 && z.OpennessL == 1
                && a.GazeValidL == 1 && m.GazeValidR == 1 && s.BeepsAt.SequenceEqual(new[] { 0.5 }) && s.SayMid == "Now slowly relax.";
        }) && new[] { 0.0, -15, 15 }.All(y => sr.Any(s => At(s, y, 0)));
        Check(ramps, "squint harder, then relax, at the centre and ±15° across: squint 0 → 1 → 0 with each eye's openness 1 → 0.6 → 1, the gaze counted, the turn at the beep halfway");

        // closed, half closed and blinking
        var bn = Of("blink_natural");
        Check(Of("closed").Count == 2 && Of("half_closed").Count == 2 && Of("closed_tight").Count == 1 && bn.Count == 3 && new[] { 0.0, -20, 20 }.All(y => bn.Any(s => At(s, y, 0)))
              && Of("closed")[0].LabelsAt(4).OpennessL == 0 && Of("half_closed")[0].LabelsAt(4).OpennessR == 0.5,
              "two closed and two half-closed holds, one tight; normal blinking at the centre and at ±20°");
        var mid = Of("lid_75").Concat(Of("half_closed")).Concat(Of("lid_25")).ToList();
        Check(Of("lid_75").Count == 1 && Of("lid_25").Count == 1 && Of("lid_75")[0].LabelsAt(4).OpennessL == 0.75 && Of("lid_25")[0].LabelsAt(4).OpennessR == 0.25
              && mid.All(s => s.LidGuide) && Of("slow_blink").Single().LidGuide && !Of("closed")[0].LidGuide && !Of("slow_squint")[0].LidGuide,
              "in-between holds with the eyelid picture: three-quarters, two half and a quarter open; the slow blink is guided too (picture and tone); other prompts have no picture");

        // pauses
        var breaks = all.Where(s => s.Kind == "message" && s.Phase != "done").ToList();
        bool pauses = all[0].Wait && all[0].Phase == "intro" && !all[all.Count - 1].Wait && all[all.Count - 1].Phase == "done"
            && breaks.All(s => s.Wait && s.Duration == 0 && !s.Record && s.Say.EndsWith("Press A or Enter when you're ready."))
            && Enumerable.Range(1, all.Count - 1).All(i => !(all[i].Wait && all[i - 1].Wait));
        var catSteps = EyeCategories.Ids.ToDictionary(id => id, id => all.FindIndex(x => x.Category == id && !x.Wait));
        Check(pauses && all.Count(s => s.Wait) == 12 && EyeCategories.Ids.Skip(1).All(id => all[catSteps[id] - 1].Wait && all[catSteps[id] - 1].Category == id && all[catSteps[id] - 1].Phase == "break")
              && all[1].Category == EyeCategories.GazeMap && !all[1].Wait,
              "12 pauses that wait for the user, never two in a row: the start (before the dots across the screen) and one before each of the other 11 categories; Headset off ends by itself, 'done' on a timer");

        // the short test session: one of each prompt
        var quick = EyeProtocol.Build(rc, new Random(2), quick: true);
        var qe = quick.Where(s => s.Kind == "eyelid" || s.Kind == "ramp").ToList();
        var qb = qe.Where(s => s.Phase == "slow_brow").Select(s => string.Join(",", s.Ramps.Keys)).OrderBy(k => k).ToList();
        Check(quick.Count(s => s.Phase == "grid") == 9 && quick.Count(s => s.Phase == "grid_edge") == 8 && quick.Count(s => s.Phase == "grid_inner") == 8 && quick.Count(s => s.Phase == "grid_check") == 0
              && qe.Count == 27 && qe.Where(s => s.Phase != "slow_brow").GroupBy(s => s.Phase).All(gr => gr.Count() == (gr.Key == "open_relaxed" ? 2 : 1)) && qb.SequenceEqual(new[] { "brow_down", "brow_up" })
              && EyeProtocol.TotalSeconds(quick) < total / 2,
              "the short test session: a 3×3 grid, its 8 outer dots and 8 dots near the centre, one of each of the 26 eyelid and eyebrow prompts and the Wide baseline hold, the slow raise and the slow frown both (" + EyeProtocol.TotalSeconds(quick).ToString("0") + " s)");

        // top-ups weight what is weak
        var t1 = EyeProtocol.BuildTopup(rc, new[] { "grid_edge", "wink_left" }, new Random(3));
        Check(t1.Count(s => s.Phase == "grid_edge") == 20 && !t1.Any(s => s.Phase == "grid" || s.Phase == "grid_inner" || s.Kind == "pursuit") && t1.Count(s => s.Phase == "wink_left") == 6 && !t1.Any(s => s.Phase == "wink_right")
              && t1.Count(s => s.Phase == "open_relaxed") == 1 && !t1.Any(s => s.Phase == "grid_check") && t1[0].Text.StartsWith("Top-up session: looking far out, left wink.")
              && Enumerable.Range(1, t1.Count - 1).All(i => !(t1[i].Wait && t1[i - 1].Wait)),
              "top-up for weak outer dots and left winks: the 20 outer dots again, all six left winks, a relaxed hold");
        var t2 = EyeProtocol.BuildTopup(rc, new[] { "grid", "squint", "closed", "brow_up" }, new Random(4));
        Check(t2.Count(s => s.Phase == "grid") == 20 && t2.Count(s => s.Phase == "grid_inner") == 16 && t2.Count(s => s.Kind == "pursuit") == 2 && !t2.Any(s => s.Phase == "grid_edge") && t2.Count(s => s.Phase == "squint") == 15
              && t2.Count(s => s.Phase == "closed") == 2 && t2.Count(s => s.Phase == "brow_up") == 5 && !t2.Any(s => s.Phase == "brow_down" || s.Phase == "slow_brow")
              && t2.Any(s => s.Wait && s.Text.Contains("let your eyebrows rest")),
              "top-up for weak gaze, squint, closed eyes and raised eyebrows (eyebrow prompts on by default): a 5×4 grid, the dots near the centre, both moving dots, the fifteen squints (thirteen places, two following a dot), both closed holds, the five eyebrow raises, a reminder to rest the eyebrows between them");
        var t3 = EyeProtocol.BuildTopup(rc, new string[0], new Random(5));
        Check(t3.Count(s => s.Phase == "grid") == 20 && t3.Count(s => s.Phase == "squint") == 15 && t3.Count(s => s.Phase == "wide") == 15, "top-up with nothing weak: gaze, squint and wide");

        // the labels the app's trainer learns from: each eye's direction to the dot, as EyeGeometry.EyeGaze
        string py = EyePython();
        if (py == null) { Console.WriteLine("  SKIP eye_direction: no Python venv (set DAE_EYE_PYTHON)"); return; }
        string gazeJson = Path.Combine(sandbox, "eye-direction.json");
        RunEyePython(py, EyeDirectionPy, gazeJson);
        int bad = 0, n = 0;
        foreach (object[] r in (object[])new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.DeserializeObject(File.ReadAllText(gazeJson)))
        {
            var (y, p) = EyeGeometry.EyeGaze(Dbl(r[0]), Dbl(r[1]), (string)r[2] == "left" ? 0 : 1, Dbl(r[3]), Dbl(r[4]));
            n++; if (Math.Abs(y - Dbl(r[5])) > 1e-9 || Math.Abs(p - Dbl(r[6])) > 1e-9) bad++;
        }
        Check(bad == 0 && n == 300, "eye_direction: " + n + " directions (both eyes, three IPDs, 1 and 2 m) as dae_eye's data loader labels them, within 1e-9°");
    }

    /// <summary>
    /// The headset pushes (slip_push) and the winks with the head tilted: their labels (the dot's gaze for every push frame, the
    /// winking eye shut with no gaze), where they sit in the full and the short session, and the top-up when they are weak.
    /// </summary>
    static void EyeProtocolSlipAndTiltWinks()
    {
        var rc = new EyeRecorderSettings();
        var all = EyeProtocol.Build(rc, new Random(11));
        var steps = all.Where(s => !s.Wait).ToList();
        bool Near(double a, double b) => Math.Abs(a - b) < 1e-9;

        // headset pushes: each dot four times (left, right, up, down), the dot still the whole step, open eyes with their gaze
        var slip = steps.Where(s => s.Phase == "slip_push").ToList();
        var want = new[] { (0.0, 0.0), (-25.0 / 3, 10.0), (25.0 / 3, -10.0) };
        var byDot = slip.GroupBy(s => (Math.Round(s.Target.Value.Yaw, 9), Math.Round(s.Target.Value.Pitch, 9))).ToList();
        bool dots = byDot.Count == 3 && want.All(w => byDot.Any(g => Near(g.Key.Item1, Math.Round(w.Item1, 9)) && Near(g.Key.Item2, w.Item2)))
            && byDot.All(g => g.Count() == 4 && new[] { "LEFT", "RIGHT", "UP", "DOWN" }.All(d => g.Count(s => s.Text.Contains("slide the headset to the " + d + ".")) == 1));
        bool still = slip.All(s => Enumerable.Range(0, 61).All(i => { var t = s.TargetAt(i * s.Duration / 60); return t.HasValue && t.Value == s.Target.Value; }));
        bool labels = slip.All(s => Enumerable.Range(0, 11).All(i =>
        {
            var l = s.LabelsAt(s.Settle + i * (s.Duration - s.Settle) / 10);
            return l.OpennessL == 1 && l.OpennessR == 1 && l.GazeValidL == 1 && l.GazeValidR == 1 && l.Squint == 0 && l.Wide == 0;
        }));
        Check(slip.Count == 12 && dots && still && labels && slip.All(s => s.Kind == "fixation" && s.Record && Near(s.Settle, 3.5) && Near(s.Duration, 9.0)),
              "headset pushes: 12 fixation steps (3.5 s to hear and read which way, 5.5 s recorded), the centre, upper-left (-8.3°, 10°) and lower-right (8.3°, -10°) dots each pushed left, right, up and down; the dot stays put and every recorded frame is open eyes with the dot's gaze");
        Check(slip.All(s => s.BeepStart && s.BeepsAt.SequenceEqual(new[] { 0.5 }) && s.BeepEnd && s.SayAlways && s.Say.StartsWith("Slide the headset ") && s.SayMid == "Let it come back." && s.Text.StartsWith("Keep looking at the dot."))
              && slip.Select(s => s.Say).Distinct().Count() == 4 && slip.Select(s => s.Arrow).Distinct().OrderBy(a => a).SequenceEqual(new[] { 1, 2, 3, 4 }),
              "each push says its own direction on entry (every time) and shows its arrow; a beep starts the slide, a second says to let it come back, a third ends it");

        // tilted winks: labelled as the plain winks, toward both shoulders, after the plain winks and before the slow ramps
        var tl = steps.Where(s => s.Phase == "wink_left_tilt").ToList(); var tr = steps.Where(s => s.Phase == "wink_right_tilt").ToList();
        bool tiltLabels = tl.All(s => { var l = s.LabelsAt(s.Settle + 1); return l.OpennessL == 0 && l.GazeValidL == 0 && l.OpennessR == 1 && l.GazeValidR == 1; })
            && tr.All(s => { var l = s.LabelsAt(s.Settle + 1); return l.OpennessR == 0 && l.GazeValidR == 0 && l.OpennessL == 1 && l.GazeValidL == 1; });
        bool sides = new[] { tl, tr }.All(g => g.Count(s => s.Text.Contains("toward your LEFT shoulder")) == 1 && g.Count(s => s.Text.Contains("toward your RIGHT shoulder")) == 1)
            && tl.All(s => s.Text.StartsWith("Close your LEFT eye")) && tr.All(s => s.Text.StartsWith("Close your RIGHT eye"));
        int lastWink = steps.FindLastIndex(s => s.Phase == "wink_left" || s.Phase == "wink_right"), firstTilt = steps.FindIndex(s => s.Phase.EndsWith("_tilt"));
        int lastTilt = steps.FindLastIndex(s => s.Phase.EndsWith("_tilt")), nextBreak = steps.FindIndex(s => s.Category == EyeCategories.Smile);
        Check(tl.Count == 2 && tr.Count == 2 && tiltLabels && sides && tl.Concat(tr).All(s => s.Kind == "eyelid" && Near(s.Settle, 3.0) && Near(s.Duration, 7.5) && s.BeepEnd)
              && lastWink >= 0 && lastWink < firstTilt && lastTilt < nextBreak && lastTilt - firstTilt == 3,
              "tilted winks: two per eye (head toward each shoulder), 3 s to close and tilt, 4.5 s recorded; the closed eye 0 with no gaze, the open eye 1 with its gaze; together after the plain winks, before the next category");
        Check(all.Where(s => s.Text != null).All(s => s.Text.IndexOf("worn", StringComparison.OrdinalIgnoreCase) < 0 && (s.Say ?? "").IndexOf("worn", StringComparison.OrdinalIgnoreCase) < 0 && (s.SayMid ?? "").IndexOf("worn", StringComparison.OrdinalIgnoreCase) < 0),
              "no prompt says 'worn'");

        // the short session: the centre dot's four pushes, one tilted wink per eye
        var quick = EyeProtocol.Build(rc, new Random(12), quick: true);
        var qs = quick.Where(s => s.Phase == "slip_push").ToList();
        Check(qs.Count == 4 && qs.All(s => s.Target.Value == (0.0, 0.0)) && quick.Count(s => s.Phase == "wink_left_tilt") == 1 && quick.Count(s => s.Phase == "wink_right_tilt") == 1,
              "the short test session: the centre dot pushed four ways, one tilted wink per eye");

        // top-ups
        var t1 = EyeProtocol.BuildTopup(rc, new[] { "slip_push" }, new Random(13));
        Check(t1.Count(s => s.Phase == "slip_push") == 12 && !t1.Any(s => s.Phase == "grid" || s.Phase == "grid_inner" || s.Kind == "pursuit")
              && t1[0].Text.StartsWith("Top-up session: looking at a dot while the headset moves.") && Enumerable.Range(1, t1.Count - 1).All(i => !(t1[i].Wait && t1[i - 1].Wait)),
              "top-up for weak slip: the 12 headset pushes, no gaze grid, never two pauses in a row");
        var t2 = EyeProtocol.BuildTopup(rc, new[] { "grid", "slip_push", "wink_right_tilt" }, new Random(14));
        int lastGaze = t2.FindLastIndex(s => s.Kind == "pursuit"), slipAt = t2.FindIndex(s => s.Phase == "slip_push");
        Check(t2.Count(s => s.Phase == "slip_push") == 12 && t2[slipAt - 1].Wait && lastGaze < slipAt && t2.Count(s => s.Phase == "wink_right_tilt") == 2 && !t2.Any(s => s.Phase == "wink_left_tilt" || s.Phase == "wink_right"),
              "top-up for weak gaze, slip and tilted right winks: the gaze dots, a pause, the pushes, both tilted right winks only");
    }

    /// <summary>
    /// The smiles, the bright dots, the close dots, the jumping dot and the eyebrow prompts: their labels, background and distance
    /// in the script, where they sit, the top-up, and a recording's target_dist_m column and meta.json dist_m.
    /// </summary>
    static void EyeProtocolFacesLightDepth()
    {
        var rc = new EyeRecorderSettings();
        var all = EyeProtocol.Build(rc, new Random(21));
        var steps = all.Where(s => !s.Wait).ToList();
        List<EyeStep> Of(string phase) => steps.Where(s => s.Phase == phase).ToList();
        bool Near(double a, double b) => Math.Abs(a - b) < 1e-9;
        int First(string ph) => all.FindIndex(s => s.Phase == ph);
        int Last(string ph) => all.FindLastIndex(s => s.Phase == ph);

        // smiles: the stated openness, squint and gaze
        EyeLabels L(string ph) => Of(ph).Single().LabelsAt(Of(ph).Single().Settle + 1);
        var sm = L("smile"); var la = L("laugh"); var swl = L("smile_wink_left"); var swr = L("smile_wink_right");
        Check(sm.OpennessL == 1 && sm.OpennessR == 1 && sm.Squint == 0.5 && sm.GazeValidL == 1 && sm.GazeValidR == 1
              && la.OpennessL == 0.8 && la.OpennessR == 0.8 && la.Squint == 0.8 && la.GazeValidL == 1 && la.GazeValidR == 1
              && swl.OpennessL == 0 && swl.GazeValidL == 0 && swl.OpennessR == 1 && swl.GazeValidR == 1 && swl.Squint == 0.5
              && swr.OpennessR == 0 && swr.GazeValidR == 0 && swr.OpennessL == 1 && swr.GazeValidL == 1 && swr.Squint == 0.5
              && new[] { "smile", "laugh", "smile_wink_left", "smile_wink_right" }.All(p => Of(p).Single().Kind == "eyelid" && Near(Of(p).Single().Settle, 2.5) && Near(Of(p).Single().Duration, 5.5) && At0(Of(p).Single())),
              "smiles at the centre dot, 2.5 s to get ready and 3 s recorded: smile open with squint 0.5 and gaze; laugh 0.8 open, squint 0.8, gaze; a smiling wink shuts one eye (no gaze), the other open, squint 0.5");
        bool At0(EyeStep s) => s.Target.HasValue && s.Target.Value == (0.0, 0.0);

        // the bright dots: 80 % white, 3×3 within half the grid, the first waits 3 s more for the pupils; a pause on black on each side
        var br = Of("grid_bright");
        var brT = br.Select(s => (Math.Round(s.Target.Value.Yaw, 9), Math.Round(s.Target.Value.Pitch, 9))).OrderBy(t => t).ToList();
        var want = (from y in new[] { -12.5, 0, 12.5 } from p in new[] { -10.0, 0, 10 } select (y, p)).OrderBy(t => t).ToList();
        Check(br.Count == 9 && brT.SequenceEqual(want) && br.All(s => s.Background == 0.8 && s.Kind == "fixation") && steps.Where(s => s.Phase != "grid_bright").All(s => s.Background == 0)
              && Near(br[0].Settle, 3.7) && Near(br[0].Duration, 5.2) && br.Skip(1).All(s => Near(s.Settle, 0.7) && Near(s.Duration, 2.2))
              && all[First("grid_bright") - 1].Wait && all[Last("grid_bright") + 1].Phase == "break" && Last("grid_inner") < First("grid_bright") && Last("grid_bright") < First("pursuit"),
              "bright dots: the background 0.8 for those 9 only (3×3 within ±12.5° by ±10°), the first with 3 s more to adapt (3.7 s unlabelled), after a pause on black, before the next category's pause, after the dots near the centre");

        // the close dots: 0.5 m, the centre and ±10°, 1 s to get there; every other step at 2 m
        var nr = Of("grid_near");
        var nrT = nr.Select(s => s.Target.Value).OrderBy(t => t).ToList();
        Check(nr.Count == 5 && nr.All(s => s.DistM == 0.5 && s.Kind == "fixation" && Near(s.Settle, 1.0) && Near(s.Duration, 2.5) && s.LabelsAt(2).GazeValidL == 1)
              && nrT.SequenceEqual(new[] { (-10.0, 0.0), (0.0, -10.0), (0.0, 0.0), (0.0, 10.0), (10.0, 0.0) }) && steps.Where(s => s.Phase != "grid_near").All(s => s.DistM == EyeGeometry.DotDistanceM)
              && all[First("grid_near") - 1].Wait,
              "close dots: 5 at 0.5 m (the centre, ±10° across and up and down), 1 s to turn the eyes in and 1.5 s recorded; every other step at 2 m");

        // the jumping dot: 18 jumps of 1.2 s, 0.3 s settle, at least 5° apart, on the grid or the rings near the centre
        var sc = Of("saccade");
        bool apart = Enumerable.Range(1, Math.Max(0, sc.Count - 1)).All(i =>
        {
            var a = sc[i - 1].Target.Value; var b = sc[i].Target.Value;
            return Math.Sqrt((a.Yaw - b.Yaw) * (a.Yaw - b.Yaw) + (a.Pitch - b.Pitch) * (a.Pitch - b.Pitch)) >= 5;
        });
        Check(sc.Count == 18 && apart && sc.All(s => s.Kind == "fixation" && Near(s.Settle, 0.3) && Near(s.Duration, 1.2) && !s.ShrinkDot && Math.Abs(s.Target.Value.Yaw) <= 25 && Math.Abs(s.Target.Value.Pitch) <= 20)
              && sc.Select(s => s.Target.Value).Distinct().Count() > 8 && Last("pursuit") < First("saccade") && Last("saccade") < First("grid_near"),
              "the jumping dot: 18 jumps every 1.2 s (21.6 s), the first 0.3 s of each unlabelled, at least 5° apart, after the moving dot");

        // eyebrow prompts, on by default: a raise and a frown at five dots, eyes on the dot (gaze kept), openness unstated
        var bu = Of("brow_up"); var bd = Of("brow_down"); var sb = Of("slow_brow");
        var browAt = new[] { (0.0, 0.0), (-15.0, 0.0), (15.0, 0.0), (0.0, 12.0), (0.0, -12.0) };
        bool AtB(EyeStep s, (double, double) pt) => s.Target.HasValue && Near(s.Target.Value.Yaw, pt.Item1) && Near(s.Target.Value.Pitch, pt.Item2);
        bool browHolds = bu.Count == 5 && bd.Count == 5 && browAt.All(pt => bu.Count(s => AtB(s, pt)) == 1 && bd.Count(s => AtB(s, pt)) == 1)
            && bu.Concat(bd).All(s => s.Kind == "eyelid" && s.Record && Near(s.Settle, 2.0) && Near(s.Duration, 5.0) && s.BeepEnd && s.Ramps.Count == 0)
            && bu.All(s => { var l = s.LabelsAt(s.Settle + 1); return l.BrowUp == 1 && l.BrowDown == 0 && l.Wide == 0 && l.Squint == 0 && double.IsNaN(l.OpennessL) && double.IsNaN(l.OpennessR) && l.GazeValidL == 1 && l.GazeValidR == 1; })
            && bd.All(s => { var l = s.LabelsAt(s.Settle + 1); return l.BrowDown == 1 && l.BrowUp == 0 && double.IsNaN(l.Squint) && l.Wide == 0 && double.IsNaN(l.OpennessL) && double.IsNaN(l.OpennessR) && l.GazeValidL == 1 && l.GazeValidR == 1; });
        Check(rc.BrowPrompts && browHolds,
              "eyebrow prompts by default: a raise and a frown each at the centre, ±15° across and ±12° up and down, 2 s to get ready and 3 s recorded; raise brow_up 1 (wide 0), frown brow_down 1 (squint unknown), openness unknown, gaze kept on the dot");
        // the slow raise and the slow frown: phase slow_brow, 0 → 1 → 0 turning at the beep halfway, the other brow 0, gaze kept
        EyeStep SlowB(string key) => sb.FirstOrDefault(s => s.Ramps.Count == 1 && s.Ramps.ContainsKey(key));
        bool Ramp(EyeStep s, Func<EyeLabels, double> on, Func<EyeLabels, double> other)
        {
            if (s == null || s.Kind != "ramp" || !At0(s) || !Near(s.Settle, 3.0) || !Near(s.Duration, 11.0) || !s.BeepsAt.SequenceEqual(new[] { 0.5 })) return false;
            double r = s.Duration - s.Settle;
            var a = s.LabelsAt(s.Settle); var q = s.LabelsAt(s.Settle + r / 4); var m = s.LabelsAt(s.Settle + r / 2); var z = s.LabelsAt(s.Duration);
            return on(a) == 0 && Near(on(q), 0.5) && on(m) == 1 && on(z) == 0 && other(a) == 0 && other(m) == 0 && m.GazeValidL == 1 && m.GazeValidR == 1 && double.IsNaN(m.OpennessL);
        }
        var up = SlowB("brow_up"); var down = SlowB("brow_down");
        Check(sb.Count == 2 && Ramp(up, l => l.BrowUp, l => l.BrowDown) && Ramp(down, l => l.BrowDown, l => l.BrowUp) && up.LabelsAt(7).Wide == 0 && double.IsNaN(down.LabelsAt(7).Squint)
              && down.SayMid == "Now slowly relax." && up.SayMid == "Now slowly lower them.",
              "a slow raise and a slow frown at the centre (slow_brow): brow_up or brow_down 0 → 0.5 → 1 → 0 with the other brow 0, the turn at the beep halfway, gaze kept");
        // together after the eyelid prompts' blinking, after a pause that asks for resting eyebrows, holds first
        int b0 = all.FindIndex(s => s.Phase.StartsWith("brow_") || s.Phase == "slow_brow"), b1 = all.FindLastIndex(s => s.Phase.StartsWith("brow_") || s.Phase == "slow_brow");
        Check(b0 > 0 && b1 - b0 == 11 && all.Skip(b0).Take(10).All(s => s.Phase == "brow_up" || s.Phase == "brow_down") && all.Skip(b0 + 10).Take(2).All(s => s.Phase == "slow_brow")
              && all[b0 - 1].Wait && all[b0 - 1].Text.EndsWith(EyeProtocol.BrowPauseText) && Last("blink_natural") < b0 && all[b1 + 1].Phase == "break" && all[b1 + 1].Category == EyeCategories.Empty,
              "the eyebrow prompts run together after the eyelid prompts: a pause asking to keep the eyes on the dot and the eyebrows at rest between prompts, the 10 holds, the slow raise and the slow frown, then Headset off's pause");
        var browOff = rc.Clone(); browOff.BrowPrompts = false;
        var noBrow = EyeProtocol.Build(browOff, new Random(24));
        Check(!noBrow.Any(s => s.Phase.StartsWith("brow_") || s.Phase == "slow_brow" || s.Text.EndsWith(EyeProtocol.BrowPauseText)) && Enumerable.Range(1, noBrow.Count - 1).All(i => !(noBrow[i].Wait && noBrow[i - 1].Wait))
              && Near(EyeProtocol.TotalSeconds(noBrow), EyeProtocol.TotalSeconds(all) - 72),
              "eyebrow prompts off: no eyebrow steps and no eyebrow pause (72 s shorter), never two pauses in a row");

        // top-up when these are weak
        var t = EyeProtocol.BuildTopup(rc, new[] { "grid_bright", "grid_near", "saccade", "laugh" }, new Random(22));
        int lb = t.FindLastIndex(s => s.Phase == "grid_bright");
        Check(t.Count(s => s.Phase == "grid_bright") == 9 && t[lb + 1].Wait && t.Count(s => s.Phase == "grid_near") == 5 && t.Count(s => s.Phase == "saccade") == 18 && t.Count(s => s.Phase == "laugh") == 1
              && !t.Any(s => s.Phase == "grid" || s.Kind == "pursuit") && Enumerable.Range(1, t.Count - 1).All(i => !(t[i].Wait && t[i - 1].Wait))
              && t[0].Text.StartsWith("Top-up session: looking around on a bright screen, looking at close dots, following a jumping dot, laugh."),
              "top-up for weak bright, close and jumping dots and laughs: those steps, a pause on black after the bright dots, no plain gaze grid");

        // A recording: target_dist_m on every row (0.5 at the close dots, 2 elsewhere), the dot's head-space position at its distance,
        // the prompt's background and distance, meta.json steps' dist_m.
        var rng = new Random(23);
        var script = new List<EyeStep>();
        script.AddRange(EyeProtocol.BrightGrid(rc, rng).Take(2));
        script.AddRange(EyeProtocol.NearDots(rc, rng).Where(s => s.Target.Value != (0.0, 0.0)).Take(2));
        script.Add(EyeProtocol.FaceHolds(rc)[0]);
        string dir = Path.Combine(sandbox, "eye-dist");
        var cues = new FakeCues();
        var rec = new EyeRecording(script, rc, dir, 63.5, cues, null, null);
        var jpeg = EyeTestJpegs()[0];
        double t0 = 5000, end = t0 + EyeProtocol.TotalSeconds(script);
        rec.OnFrame(0, 0, t0 - 0.02, jpeg); rec.OnFrame(1, 0, t0 - 0.02, jpeg);
        var prompts = new List<(double T, EyePrompt P)>();
        long seq = 1;
        for (double now = t0; now < end + 0.2; now += 1.0 / 30, seq++)
        {
            cues.Now = now;
            prompts.Add((now, rec.Advance(now)));
            rec.OnFrame(0, seq, now + 0.001, jpeg); rec.OnFrame(1, seq, now + 0.002, jpeg);
        }
        rec.End(false, null);
        EyePrompt PromptAt(double tt) => prompts.First(x => x.T >= tt).P;
        double s1 = t0 + script[0].Duration + script[1].Duration;
        var pb = PromptAt(t0 + 1); var pn = PromptAt(s1 + 1.2); var pf = PromptAt(end - 1);
        Check(pb.Background == 0.8 && pb.HasDot && pn.Background == 0 && pn.DotDistM == 0.5 && pf.Background == 0 && pf.DotDistM == EyeGeometry.DotDistanceM,
              "the headset is told each step's background (0.8 for the bright dots, else black) and dot distance (0.5 m for the close dots, else 2 m)");
        var lines = File.ReadAllLines(Path.Combine(rec.Folder, "labels.csv"));
        var head = lines[0].Split(',');
        int cD = Array.IndexOf(head, "target_dist_m"), cPh = Array.IndexOf(head, "phase"), cX = Array.IndexOf(head, "target_x_m"), cPy = Array.IndexOf(head, "panel_yaw_deg"), cTy = Array.IndexOf(head, "target_yaw_deg");
        var rows = lines.Skip(1).Select(l => l.Split(',')).ToList();
        bool distOk = rows.Count > 100 && rows.All(r => r.Length == head.Length && r[cD] == (r[cPh] == "grid_near" ? "0.5" : "2.0"));
        bool xOk = rows.Where(r => r[cPh] == "grid_near").All(r =>
        {
            double py = double.Parse(r[cPy], CultureInfo.InvariantCulture), x = double.Parse(r[cX], CultureInfo.InvariantCulture), ty = double.Parse(r[cTy], CultureInfo.InvariantCulture);
            return Math.Abs(x - Math.Round(0.5 * Math.Tan(py * Math.PI / 180), 4)) < 1e-9 && Math.Abs(ty - py) < 1e-3;
        });
        var metaSteps = ((object[])ReadJson(Path.Combine(rec.Folder, "meta.json"))["steps"]).Cast<Dictionary<string, object>>().ToList();
        Check(cD == head.Length - 1 && head.Length == EyeSessionWriter.CsvFields.Length && distOk && xOk && rows.Any(r => r[cPh] == "grid_near") && rows.Any(r => r[cPh] == "smile")
              && metaSteps.Select(m => Dbl(m["dist_m"])).SequenceEqual(script.Select(s => s.DistM)) && metaSteps.Select(m => Dbl(m["background"])).SequenceEqual(script.Select(s => s.Background)),
              "labels.csv's last column target_dist_m on every row (" + rows.Count + "): 0.5 at the close dots, 2.0 elsewhere; a close dot's target_x_m is 0.5·tan(yaw) at the same direction; meta.json steps carry dist_m and background");
    }

    // ------------------------------------------------------------ head-locked placement

    static void EyeHeadLockedGeometry()
    {
        const double d = EyeGeometry.DotDistanceM;
        bool yawExact = true, rebuilt = true, facing = true;
        foreach (var yaw in new[] { -30.0, -25, -17.5, -8.3, 0, 12.5, 30 })
            foreach (var pitch in new[] { -30.0, -14, -5, 0, 10, 20, 30 })
            {
                var (x, y) = EyeGeometry.DotPosition(yaw, pitch);
                var (hy, hp) = EyeGeometry.HeadAngles(x, y);
                if (Math.Abs(hy - yaw) > 1e-9) yawExact = false;
                if (Math.Abs(Math.Atan2(x, d) * 180 / Math.PI - hy) > 1e-12 || Math.Abs(Math.Atan2(y, Math.Sqrt(x * x + d * d)) * 180 / Math.PI - hp) > 1e-12) rebuilt = false;
                // the data loader's eye_direction puts the head's own direction back on the panel: r = d / (cos y · cos p), point = r·(cos p sin y, sin p, cos p cos y).
                double yr = hy * Math.PI / 180, pr = hp * Math.PI / 180, r = d / Math.Max(Math.Cos(yr) * Math.Cos(pr), 0.2);
                if (Math.Abs(r * Math.Cos(pr) * Math.Sin(yr) - x) > 1e-9 || Math.Abs(r * Math.Sin(pr) - y) > 1e-9 || Math.Abs(r * Math.Cos(pr) * Math.Cos(yr) - d) > 1e-9) rebuilt = false;
                // The overlay faces the eyes: its normal (the transform's third column) points back along the dot's direction.
                float oy = (float)(-Math.Atan(x / d) * 180 / Math.PI), op = (float)(Math.Atan(y / d) * 180 / Math.PI);
                var m = DreamAirEye.Overlay.HeadsetOverlays.Transform((float)x, (float)y, (float)-d, op, oy);
                double nx = m[2], ny = m[6], nz = m[10], len = Math.Sqrt(x * x + y * y + d * d);
                double cos = -(nx * x + ny * y + nz * -d) / len;
                if (Math.Abs(m[3] - x) > 1e-5 || Math.Abs(m[7] - y) > 1e-5 || cos < 0.995) facing = false;
            }
        Check(yawExact, "a dot at panel yaw Y is at head yaw Y exactly (atan2(x, d) with x = d·tan Y)");
        Check(rebuilt, "target_pitch = atan2(y, hypot(x, d)), and the data loader's eye_direction rebuilds the dot's head-space point from it exactly");
        Check(facing, "the dot overlay sits at (x, y, −2 m) in head space and faces the eyes (PlaceDot's rotation)");
        var (lx, ly) = EyeGeometry.DotPosition(0, 0);
        var g0 = EyeGeometry.EyeGaze(0, 0, 0, 0.064, d); var g1 = EyeGeometry.EyeGaze(0, 0, 1, 0.064, d);
        Check(lx == 0 && ly == 0 && Math.Abs(g0.Yaw - Math.Atan2(0.032, 2) * 180 / Math.PI) < 1e-12 && Math.Abs(g0.Yaw + g1.Yaw) < 1e-12,
              "the centre dot: each eye turns in by atan(IPD/2 ÷ 2 m) (0.92° at 64 mm), mirror images of each other");
        var rc = new EyeRecorderSettings();
        var meta = EyeGeometry.PanelMeta(rc);
        Check((double)meta["distance_m"] == 2.0 && Math.Abs((double)meta["width_m"] - 2 * 2 * Math.Tan(31 * Math.PI / 180)) < 1e-12 && Math.Abs((double)meta["height_m"] - 2 * 2 * Math.Tan(26 * Math.PI / 180)) < 1e-12,
              "meta.json geometry: distance_m 2 (The app's dot distance), the panel ±31° by ±26° (the ±25°/±20° grid and overlay.py's 6° margin)");

        // config.py's range, which is about where the Dream Air's cameras stop seeing the iris: ±25° by ±20°, 7×5; the moving dot
        // to 0.9 of it, the low and high dots at ±20°.
        var grid = EyeProtocol.GazeGrid(rc, new Random(1)).Select(s => s.Target.Value).ToList();
        Check(grid.Count == 35 && grid.Select(g => Math.Round(g.Yaw, 9)).Distinct().OrderBy(v => v).SequenceEqual(new[] { -25.0, -50.0 / 3, -25.0 / 3, 0, 25.0 / 3, 50.0 / 3, 25 }.Select(v => Math.Round(v, 9)))
              && grid.Select(g => Math.Round(g.Pitch, 9)).Distinct().OrderBy(v => v).SequenceEqual(new[] { -20.0, -10, 0, 10, 20 }),
              "the recording grid: 35 dots, 7 across ±25° and 5 up and down ±20°");
        var pursuit = EyeProtocol.Pursuit(rc, rc.PursuitSeconds)[0];
        double maxYaw = 0, maxPitch = 0;
        for (double t = 0; t < rc.PursuitSeconds; t += 0.005) { var q = pursuit.TargetAt(t).Value; maxYaw = Math.Max(maxYaw, Math.Abs(q.Yaw)); maxPitch = Math.Max(maxPitch, Math.Abs(q.Pitch)); }
        Check(maxYaw > 22.4 && maxYaw <= 22.5 + 1e-9 && maxPitch > 17.9 && maxPitch <= 18 + 1e-9, "the moving dot sweeps to ±22.5° across and ±18° up and down (0.9 of the grid) (" + maxYaw.ToString("0.00") + "°, " + maxPitch.ToString("0.00") + "°)");
        var block = EyeProtocol.EyelidBlock(rc, new Random(1));
        Check(block.First(b => b.Phase == "look_up_open").Target.Value.Pitch == 20 && block.First(b => b.Phase == "look_down_open").Target.Value.Pitch == -20,
              "the high and low dots of the eyelid block at ±20°");
        var steps10 = new[] { -30.0, -20, -10, 0, 10, 20, 30 };

        // The gaze ring: a gaze at a dot's direction lands on that dot, on any panel distance.
        bool onDot = true;
        foreach (var yaw in steps10)
            foreach (var pitch in steps10)
            {
                var h = EyeGeometry.TargetAngles(yaw, pitch);
                var dot = EyeGeometry.DotPosition(yaw, pitch, 1.9);
                var ring = EyeGeometry.PanelPoint(h.Yaw, h.Pitch, 1.9);
                if (Math.Abs(ring.X - dot.X) > 1e-12 || Math.Abs(ring.Y - dot.Y) > 1e-12) onDot = false;
            }
        Check(onDot, "the gaze ring for a gaze at a dot sits on the dot (PanelPoint undoes HeadAngles), corners included");
    }

    /// <summary>The gaze check's wall (HeadsetOverlays.Calibration, also before a quick calibration): crosses to ±30° across and ±20° up and down, the text clear of them.</summary>
    static void EyeGazeCheckWall()
    {
        const double Deg = Math.PI / 180;
        var marks = HeadsetOverlays.WallMarks().ToList();
        Check(marks.Count == 35 && marks.Select(m => m.Yaw).Distinct().OrderBy(v => v).SequenceEqual(new[] { -30, -20, -10, 0, 10, 20, 30 })
              && marks.Select(m => m.Pitch).Distinct().OrderBy(v => v).SequenceEqual(new[] { -20, -10, 0, 10, 20 }),
              "crosses every 10°, to ±30° across and ±20° up and down (gaze reads to about ±25° by ±20°; they went to ±30° up and down every 15°)");
        // Each cross's circle (1°) and axis label (to about 4° right of and 2.3° below the centre) on the marker texture.
        double edge = Math.Tan(34 * Deg);
        Check(edge < HeadsetOverlays.MarkHalfTan, "the ±30° crosses with their circles and labels fit the marker texture (±" + (Math.Atan(HeadsetOverlays.MarkHalfTan) / Deg).ToString("0.0") + "°)");

        // The text overlay as placed: 1.6 m wide, its centre DotDistance ahead and WallTextPitchDeg up, facing the eyes.
        double P = HeadsetOverlays.WallTextPitchDeg * Deg, d = HeadsetOverlays.DotDistance;
        double[] c = { 0, d * Math.Tan(P), -d }, n = { 0, Math.Sin(P), -Math.Cos(P) }, up = { 0, Math.Cos(P), Math.Sin(P) };
        double halfW = HeadsetOverlays.TextWidthM / 2.0, halfH = halfW * HeadsetOverlays.EyeMainH / HeadsetOverlays.EyeTextW;
        double Dot(double[] a, double[] b) => a[0] * b[0] + a[1] * b[1] + a[2] * b[2];
        bool Covered(double[] v)
        {
            double t = Dot(c, n) / Dot(v, n);
            if (t <= 0) return false;
            double[] q = { t * v[0] - c[0], t * v[1] - c[1], t * v[2] - c[2] };
            return Math.Abs(q[0]) <= halfW && Math.Abs(Dot(q, up)) <= halfH;
        }
        // Every cross's direction and a 2.5° rim round it (its circle and label).
        var hit = new List<string>();
        foreach (var (h, v) in marks)
        {
            double[] m = { Math.Tan(h * Deg), Math.Tan(v * Deg), -1 };
            double len = Math.Sqrt(Dot(m, m)); for (int k = 0; k < 3; k++) m[k] /= len;
            double[] e1 = { Math.Cos(h * Deg), 0, Math.Sin(h * Deg) }; // perpendicular to m (no y, m·e1 = 0)
            double[] e2 = { m[1] * e1[2] - m[2] * e1[1], m[2] * e1[0] - m[0] * e1[2], m[0] * e1[1] - m[1] * e1[0] };
            double r = 2.5 * Deg;
            for (int a = 0; a < 72; a++)
            {
                double ca = Math.Cos(a * 5 * Deg), sa = Math.Sin(a * 5 * Deg);
                double[] rim = { 0, 0, 0 };
                for (int k = 0; k < 3; k++) rim[k] = Math.Cos(r) * m[k] + Math.Sin(r) * (ca * e1[k] + sa * e2[k]);
                if (Covered(rim) || Covered(m)) { hit.Add(h + "°/" + v + "°"); break; }
            }
        }
        double band = Math.Atan(halfH / (d / Math.Cos(P))) / Deg;
        Check(hit.Count == 0, "the text (" + (HeadsetOverlays.WallTextPitchDeg - band).ToString("0.0") + "° to " + (HeadsetOverlays.WallTextPitchDeg + band).ToString("0.0")
              + "° up) covers no cross, circle or label" + (hit.Count > 0 ? " — " + string.Join(", ", hit) : ""));
        Check(HeadsetOverlays.WallTextPitchDeg - band > 20 && HeadsetOverlays.WallTextPitchDeg + band < Math.Atan(HeadsetOverlays.MarkHalfTan) / Deg,
              "the text sits above the top row (20°) and inside the wall's ±" + (Math.Atan(HeadsetOverlays.MarkHalfTan) / Deg).ToString("0.0") + "°");

        // The engine's ring on the wall (HeadsetOverlays.EyeRecord): a gaze at a cross's direction lands on that cross.
        bool onCross = marks.All(m =>
        {
            var g = EyeGeometry.TargetAngles(m.Yaw, m.Pitch);
            var p = EyeGeometry.PanelPoint(g.Yaw, g.Pitch, HeadsetOverlays.CursorDistance);
            return Math.Abs(p.X / HeadsetOverlays.CursorDistance - Math.Tan(m.Yaw * Deg)) < 1e-6 && Math.Abs(p.Y / HeadsetOverlays.CursorDistance - Math.Tan(m.Pitch * Deg)) < 1e-6;
        });
        Check(onCross, "the engine's gaze ring sits on the cross the eyes look at, the corners (±30°, ±20°) included");
    }

    // ------------------------------------------------------------ the session writer, read by the app's data loader

    const string DataLoaderPy = @"
import csv, json, math, sys
from pathlib import Path
from dae_eye import data
folder = Path(sys.argv[1])
s = data.Session(folder, 64.0)
X, Y, G = s.load(112, None, {'wink_onset': False, 'squint_open': None})
Xd, Yd, Gd = s.load(112, None)
old = data.Session(folder, 64.0)
(old.meta.get('config') or {}).pop('label_version', None)
Xo, Yo, Go = old.load(112, None)
Xc, _, _ = s.load(112, data.DEFAULT_CROP, {'wink_onset': False, 'squint_open': None})
header = open(folder / 'labels.csv', newline='').readline().rstrip('\r\n').split(',')
need = ['frame_id', 'eye', 'byte_offset', 'byte_len', 'stream_seq', 't_session', 'step_index', 'kind', 'phase', 'settle', 'target_yaw_deg',
        'target_pitch_deg', 'openness_l', 'openness_r', 'squint', 'wide', 'brow_up', 'brow_down', 'gaze_valid_l', 'gaze_valid_r']
def n(v):
    v = float(v)
    return None if math.isnan(v) else v
rows = list(csv.DictReader(open(folder / 'labels.csv', newline='', encoding='utf-8')))
ok_bytes = True
for eye in ('left', 'right'):
    b = (folder / (eye + '.bin')).read_bytes()
    pos = 0
    for r in rows:
        if r['eye'] != eye: continue
        o, l = int(r['byte_offset']), int(r['byte_len'])
        if o != pos or b[o:o + 2] != b'\xff\xd8' or b[o + l - 2:o + l] != b'\xff\xd9': ok_bytes = False
        pos = o + l
    if pos != len(b): ok_bytes = False
json.dump({'rows_read': len(s.rows), 'shape': list(X.shape), 'crop_shape': list(Xc.shape), 'labels': [[n(v) for v in row] for row in Y.tolist()], 'groups': G.tolist(),
           'default_labels': [[n(v) for v in row] for row in Yd.tolist()], 'default_groups': Gd.tolist(),
           'old_labels': [[n(v) for v in row] for row in Yo.tolist()], 'labelled': s.labelled, 'old_labelled': old.labelled,
           'dist': s.dist_m, 'ipd': s.ipd_m, 'own': s.own, 'header_ok': all(c in header for c in need), 'found': [p.name for p in data.find_sessions(folder.parent)],
           'ids_ok': [int(r['frame_id']) for r in rows] == list(range(len(rows))), 'bytes_ok': ok_bytes, 'phases': data.PHASES,
           'squint_open': data.SQUINT_OPEN}, open(sys.argv[2], 'w'))
";

    static byte[][] EyeTestJpegs()
    {
        var list = new List<byte[]>();
        var rnd = new Random(11);
        for (int k = 0; k < 12; k++)
        {
            var px = new byte[64 * 64];
            for (int i = 0; i < px.Length; i++) px[i] = (byte)((i % 64) * 2 + k * 9 + rnd.Next(30));
            var src = BitmapSource.Create(64, 64, 96, 96, PixelFormats.Gray8, null, px, 64);
            var enc = new JpegBitmapEncoder { QualityLevel = 80 };
            enc.Frames.Add(BitmapFrame.Create(src));
            using (var ms = new MemoryStream()) { enc.Save(ms); list.Add(ms.ToArray()); }
        }
        return list.ToArray();
    }

    /// <summary>
    /// A short script with every kind of step: message, fixations, pursuit, eyelid holds (with NaN labels), ramps, and an older
    /// protocol's squint hold that leaves the openness unstated (for the trainer's rules on older sessions).
    /// </summary>
    static List<EyeStep> EyeTestSteps(EyeRecorderSettings rc, int seed)
    {
        var rng = new Random(seed);
        var steps = new List<EyeStep> { new EyeStep { Kind = "message", Phase = "intro", Duration = 1.0, Record = false, Text = "Starting soon..." } };
        steps.AddRange(EyeProtocol.GazeGrid(rc, rng, 3, 2));
        steps.AddRange(EyeProtocol.Pursuit(rc, 4.0));
        var block = EyeProtocol.EyelidBlock(rc, rng);
        foreach (var ph in new[] { "closed", "wink_left", "squint", "slow_squint", "slow_blink", "blink_natural" }) steps.Add(block.First(b => b.Phase == ph));
        steps.Add(EyeProtocol.EyelidHold(rc.EyelidSettleS, rc.EyelidStepS, "squint", "SQUINT while looking at the dot. Relax at the beep.", double.NaN, double.NaN, squint: 1, browUp: double.NaN, browDown: double.NaN));
        steps.Add(new EyeStep { Kind = "message", Phase = "done", Duration = 1.0, Record = false, Text = "Done!" });
        return steps;
    }

    sealed class ExpectedSample { public int Eye, Step; public double TargetYaw = double.NaN, TargetPitch = double.NaN; public EyeLabels L; public string Phase; }

    /// <summary>
    /// Drives a recording on a fake clock: cameras at 90 fps each (the right 1.3 ms after the left), the display at 20 Hz. Returns
    /// what the data loader should read back for the frames that are saved (60 fps cap, no settle, no messages).
    /// </summary>
    static List<ExpectedSample> DriveRecording(EyeRecording rec, List<EyeStep> steps, FakeCues cues, double t0, out int framesIn, out double start, double stopAt = double.PositiveInfinity, Action<double> midway = null)
    {
        var jpegs = EyeTestJpegs();
        var expected = new List<ExpectedSample>();
        double[] lastSaved = { double.NegativeInfinity, double.NegativeInfinity };
        double minGap = 1.0 / 60 - 0.002;
        double begin = double.NaN; framesIn = 0;
        cues.Now = t0;
        var p0 = rec.Advance(t0);
        Check(!p0.Done && p0.Text == "Waiting for the eye cameras…" && !p0.HasDot, "before the cameras deliver: waiting, no dot");
        long seq = 0; double nextFrame = t0 + 0.01, nextTick = t0 + 0.05;
        EyePrompt shown = p0; int shownStep = -1;
        int StepAt(double t, out double inStep)
        {
            inStep = 0; if (double.IsNaN(begin) || t < begin) return -1;
            double acc = begin;
            for (int i = 0; i < steps.Count; i++) { if (t < acc + steps[i].Duration) { inStep = t - acc; return i; } acc += steps[i].Duration; }
            return -1;
        }
        for (int guard = 0; guard < 200000; guard++)
        {
            if (nextFrame <= nextTick)
            {
                seq++;
                for (int eye = 0; eye < 2; eye++)
                {
                    double t = nextFrame + eye * 0.0013;
                    framesIn++;
                    rec.OnFrame(eye, seq, t, jpegs[(int)(seq % jpegs.Length)]);
                    int i = StepAt(t, out double ins);
                    if (i < 0 || !steps[i].Record || t - lastSaved[eye] < minGap) continue;
                    lastSaved[eye] = t;
                    if (ins < steps[i].Settle) continue;
                    var s = steps[i];
                    var tg = i == shownStep && s.Path != null ? ((double, double)?)(shown.Yaw, shown.Pitch) : s.TargetAt(ins);
                    var e = new ExpectedSample { Eye = eye, Step = i, L = s.LabelsAt(ins), Phase = s.Phase };
                    if (tg.HasValue) { var (x, y) = EyeGeometry.DotPosition(tg.Value.Item1, tg.Value.Item2); (e.TargetYaw, e.TargetPitch) = EyeGeometry.HeadAngles(x, y); }
                    expected.Add(e);
                }
                nextFrame += 1 / 90.0;
                continue;
            }
            cues.Now = nextTick;
            if (nextTick >= stopAt) break;
            var p = rec.Advance(nextTick);
            if (double.IsNaN(begin) && rec.Folder != null) begin = nextTick;
            midway?.Invoke(nextTick);
            if (p.Done) break;
            shown = p; shownStep = StepAt(nextTick, out _);
            nextTick += 0.05;
        }
        start = begin;
        return expected;
    }

    static void EyeSessionFormat()
    {
        // Python's repr(round(v, n)) as csv.DictWriter writes it.
        Check(EyeSessionWriter.PyFloat(1, 4) == "1.0" && EyeSessionWriter.PyFloat(-0.25, 4) == "-0.25" && EyeSessionWriter.PyFloat(12.345678, 4) == "12.3457"
              && EyeSessionWriter.PyFloat(0.00001, 5) == "1e-05" && EyeSessionWriter.PyFloat(double.NaN, 4) == "" && EyeSessionWriter.PyFloat(0.00012, 4) == "0.0001"
              && EyeSessionWriter.PyFloat(1234567.0, 4) == "1234567.0", "numbers as Python writes them: 1.0, -0.25, 12.3457, 1e-05, 0.0001, NaN empty");

        var rc = new EyeRecorderSettings();
        var steps = EyeTestSteps(rc, 5);
        string sessions = Path.Combine(sandbox, "eye-session", "DreamAir", "sessions");
        var cues = new FakeCues();
        var rec = new EyeRecording(steps, rc, sessions, 63.5, cues, null, null);
        // Mid-recording, as a trainer reading along would: every row on disk points inside its .bin file.
        int checks = 0; bool inside = true;
        void Midway(double now)
        {
            if (rec.Folder == null || (int)(now * 20) % 40 != 0) return;
            Thread.Sleep(30);
            using (var f = new FileStream(Path.Combine(rec.Folder, "labels.csv"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var r = new StreamReader(f))
            {
                long left = new FileInfo(Path.Combine(rec.Folder, "left.bin")).Length, right = new FileInfo(Path.Combine(rec.Folder, "right.bin")).Length;
                var text = r.ReadToEnd();
                foreach (var line in text.Split(new[] { "\r\n" }, StringSplitOptions.None).Skip(1))
                {
                    var c = line.Split(',');
                    if (c.Length < 4) continue;
                    long end = long.Parse(c[2]) + long.Parse(c[3]);
                    if (end > (c[1] == "left" ? left : right)) inside = false;
                }
                checks++;
            }
        }
        var expected = DriveRecording(rec, steps, cues, 500.0, out int framesIn, out double start, midway: Midway);
        string folder = rec.Folder;
        string finished = null, message = null;
        rec.Finished += (f, m) => { finished = f; message = m; };
        rec.End(false, null);
        Check(folder != null && finished == folder && Path.GetDirectoryName(folder) == sessions && System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(folder), @"^\d{4}-\d\d-\d\d_\d\d-\d\d-\d\d$"),
              "the session goes to <type>\\sessions\\<yyyy-mm-dd_HH-MM-SS>");
        Check(checks >= 3 && inside, "while recording (" + checks + " looks): no labels.csv row points past the end of its .bin file (the .bin files are flushed first)");
        Check(message != null && message.StartsWith("Recording saved: ") && rec.FramesLeft > 0 && rec.FramesLeft + rec.FramesRight < framesIn,
              "60 fps cap: " + (rec.FramesLeft + rec.FramesRight) + " of " + framesIn + " frames saved (cameras at 90 fps)");

        // Voice and beeps on the step boundaries.
        var log = cues.Log;
        double StartOf(int i) => start + steps.Take(i).Sum(s => s.Duration);
        int closedAt = steps.FindIndex(s => s.Phase == "closed"), ramp = steps.FindIndex(s => s.Phase == "slow_blink");
        bool Near(string what, double t) => log.Any(l => l.What == what && Math.Abs(l.T - t) <= 0.051);
        Check(log.Count(l => l.What == "say:Look at the dot.") == 1 && log.Any(l => l.What == "say:Starting soon.") && log.Any(l => l.What == "say:Follow the dot with your eyes."),
              "voice: each new kind of prompt once ('Look at the dot.' only for the first of the dots), '...' spoken as '.'");
        Check(Near("beep:520/120", StartOf(closedAt) + steps[closedAt].Settle) && Near("beep:990/180", StartOf(closedAt + 1))
              && Near("beep:760/150", StartOf(ramp) + steps[ramp].Settle + 0.5 * (steps[ramp].Duration - steps[ramp].Settle)) && log.Any(l => l.What == "say:Now slowly open."),
              "beeps: 520 Hz when a hold starts, 990 Hz when it ends, 760 Hz and the spoken cue halfway through a ramp");

        string py = EyePython();
        if (py == null) { Console.WriteLine("  SKIP the app's data loader: no Python venv (set DAE_EYE_PYTHON)"); return; }
        string json = Path.Combine(sandbox, "eye-dataset.json");
        RunEyePython(py, DataLoaderPy, folder, json);
        var g = ReadJson(json);
        var labels = ((object[])g["labels"]).Cast<object[]>().ToList();
        var groups = ((object[])g["groups"]).Select(o => (int)Dbl(o)).ToList();
        var phases = ((object[])g["phases"]).Cast<string>().ToList();
        Check((bool)g["header_ok"] && (bool)g["ids_ok"] && (bool)g["bytes_ok"], "labels.csv has every column the app's data loader reads; frame ids count up; every row's bytes are one whole JPEG, back to back in its .bin");
        Check(((object[])g["found"]).Cast<string>().SequenceEqual(new[] { Path.GetFileName(folder) }) && Math.Abs(Dbl(g["dist"]) - 2.0) < 1e-12 && Math.Abs(Dbl(g["ipd"]) - 0.0635) < 1e-12 && (bool)g["own"],
              "The app's data loader finds the session and reads meta.json: distance_m 2.0, ipd_mm 63.5, recorded by the app");
        var shape = ((object[])g["shape"]).Select(o => (int)Dbl(o)).ToArray(); var cropShape = ((object[])g["crop_shape"]).Select(o => (int)Dbl(o)).ToArray();
        Check((int)Dbl(g["rows_read"]) == rec.FramesLeft + rec.FramesRight && labels.Count == expected.Count && shape.SequenceEqual(new[] { expected.Count, 112, 112 }) && cropShape.SequenceEqual(shape),
              "it reads every row (" + Dbl(g["rows_read"]) + ") and keeps the " + expected.Count + " outside settle and messages as 112 × 112 images, whole frame or the default eye crop");
        int bad = 0; string first = null;
        for (int k = 0; k < Math.Min(labels.Count, expected.Count); k++)
        {
            var e = expected[k]; var y = labels[k].Select(Dbl).ToArray();
            double R4(double v) => double.IsNaN(v) ? v : Math.Round(v, 4, MidpointRounding.ToEven);
            double valid = e.Eye == 0 ? R4(e.L.GazeValidL) : R4(e.L.GazeValidR), open = R4(e.Eye == 0 ? e.L.OpennessL : e.L.OpennessR);
            if (double.IsNaN(valid)) valid = double.IsNaN(open) || open >= 0.6 ? 1 : 0;
            bool ok = valid >= 0.5 && !double.IsNaN(e.TargetYaw);
            double gy = double.NaN, gp = double.NaN;
            if (ok) { (gy, gp) = EyeGeometry.EyeGaze(R4(e.TargetYaw), R4(e.TargetPitch), e.Eye, 0.0635, 2.0); if (e.Eye == 1) gy = -gy; }
            bool same = Same(y[0], gy, 1e-4) && Same(y[1], gp, 1e-4) && Same(y[2], open, 1e-6) && Same(y[3], R4(e.L.Squint), 1e-6) && Same(y[4], R4(e.L.Wide), 1e-6)
                && y[5] == e.Eye && y[6] == (ok ? 1 : 0) && (int)y[7] == phases.IndexOf(e.Phase) && Same(y[8], R4(e.L.BrowUp), 1e-6) && Same(y[9], R4(e.L.BrowDown), 1e-6)
                && y[10] == 0 && groups[k] == e.Step;
            if (!same) { bad++; first = first ?? "sample " + k + " (" + e.Phase + ", eye " + e.Eye + "): " + string.Join(" ", y.Select(v => v.ToString("0.####"))) + " vs gaze " + gy + "," + gp; }
        }
        Check(bad == 0, "every sample as recorded, as the app's data loader reads it: per-eye gaze from the head-locked target (right eye mirrored), openness, squint, wide, eye, gaze_ok, phase id, brows, step group" + (first != null ? " — " + first : ""));

        // The app's labelled protocol (label_version 2): the trainer takes every step's labels as they are, no rules on top.
        var dl = ((object[])g["default_labels"]).Cast<object[]>().Select(r => r.Select(Dbl).ToArray()).ToList();
        var raws = labels.Select(r => r.Select(Dbl).ToArray()).ToList();
        int stated = raws.Count(y => phases[(int)y[7]] == "squint" && Math.Abs(y[2] - 0.6) < 1e-6 && y[6] == 1), unstated = raws.Count(y => phases[(int)y[7]] == "squint" && double.IsNaN(y[2]));
        int rampSq = raws.Count(y => phases[(int)y[7]] == "slow_squint" && y[2] < 1 - 1e-6 && y[2] > 0.6 - 1e-6 && y[6] == 1);
        Check((bool)g["labelled"] && dl.Count == raws.Count && Enumerable.Range(0, dl.Count).All(k => Enumerable.Range(0, 11).All(c => Same(dl[k][c], raws[k][c], 1e-9)))
              && stated > 0 && unstated > 0 && rampSq > 0,
              "a labelled session (meta.json label_version 2) trains on its steps' labels as they are: " + stated + " squint samples at openness 0.6 with their gaze, " + rampSq
              + " squint-ramp samples between 1 and 0.6, an unstated openness stays unknown, no wink settle samples");

        // Older sessions (no label_version): a squint prompt's unstated openness from its squint, a wink's open eye kept from 1.5 s into the prompt
        var ol = ((object[])g["old_labels"]).Cast<object[]>().Select(r => r.Select(Dbl).ToArray()).ToList();
        double so = Dbl(g["squint_open"]);
        var plain = ol.Where(y => y[10] == 0).ToList(); var onset = ol.Where(y => y[10] == 1).ToList();
        int badRule = plain.Count == raws.Count ? 0 : 1, squints = 0;
        for (int k = 0; k < Math.Min(plain.Count, raws.Count); k++)
        {
            var raw = raws[k]; var d = plain[k];
            string ph = phases[(int)raw[7]];
            double want = raw[2];
            if (double.IsNaN(raw[2]) && (ph == "squint" || ph == "slow_squint" && !double.IsNaN(raw[3]))) { want = 1 - (1 - so) * (double.IsNaN(raw[3]) ? 1 : raw[3]); squints++; }
            if (!Same(d[2], want, 1e-6) || Enumerable.Range(0, 10).Any(c => c != 2 && !Same(d[c], raw[c], 1e-9))) badRule++;
        }
        bool winks = onset.Count > 0 && onset.All(y => (phases[(int)y[7]] == "wink_left" || phases[(int)y[7]] == "wink_right") && y[2] > 0.5);
        Check(!(bool)g["old_labelled"] && badRule == 0 && squints == unstated && winks && Math.Abs(so - EyeCalibration.SquintFloorMin) < 1e-12,
              "an older session gets the trainer's label rules: " + squints + " squint samples with no stated openness get 1 − " + (1 - so).ToString("0.0", CultureInfo.InvariantCulture)
              + " × squint (the squint floor), stated ones stay; " + onset.Count + " settle samples of a wink's open eye are kept as open, the rest as recorded");
        var meta = ReadJson(Path.Combine(folder, "meta.json"));
        var config = (Dictionary<string, object>)meta["config"]; var recorder = (Dictionary<string, object>)config["recorder"];
        Check((bool)meta["aborted"] == false && ((object[])meta["steps"]).Length == steps.Count && Dbl(((Dictionary<string, object>)meta["frames_saved"])["left"]) == rec.FramesLeft
              && (int)Dbl(config["label_version"]) == EyeProtocol.LabelVersion && Dbl(recorder["fixation_record_s"]) == 1.5 && Dbl(recorder["wink_step_s"]) == 4.5,
              "meta.json: not aborted, the step list, frames saved per eye, label_version 2 and the recorder settings (1.5 s dots, 4.5 s winks)");

        // Stopped early: not kept (only a recording that reaches the end is trained on), and the user is told.
        var cues2 = new FakeCues();
        var rec2 = new EyeRecording(steps, rc, sessions, 64, cues2, null, null);
        DriveRecording(rec2, steps, cues2, 900.0, out _, out _, stopAt: 906.0);
        string msg2 = null, folder2 = "unset"; rec2.Finished += (f, m) => { folder2 = f; msg2 = m; };
        bool hadFrames = rec2.FramesLeft > 0 && Directory.Exists(rec2.Folder);
        rec2.End(true, "stopped in the app");
        Check(hadFrames && !Directory.Exists(rec2.Folder) && folder2 == null
              && msg2 == "Recording stopped early (stopped in the app), so it was not kept: only a recording that reaches the end is used for training.",
              "stopped early: the frames so far are deleted, never trained on; " + msg2);
        var rec2b = new EyeRecording(steps, rc, sessions, 64, cues2, null, null);
        DriveRecording(rec2b, steps, cues2, 900.0, out _, out _, stopAt: 906.0);
        var removeBefore = EyeRecordings.RemoveFolder;
        EyeRecordings.RemoveFolder = d => throw new IOException("in use");
        string msg2b = null; rec2b.Finished += (f, m) => msg2b = m;
        try { rec2b.End(true, null); } finally { EyeRecordings.RemoveFolder = removeBefore; }
        Check(Directory.Exists(rec2b.Folder) && !EyeRecordings.Complete(rec2b.Folder) && (bool)ReadJson(Path.Combine(rec2b.Folder, "meta.json"))["aborted"]
              && msg2b.EndsWith("It could not be deleted (in use); it is left out of training."),
              "one that can't be deleted stays marked aborted, so it is left out of training: " + msg2b);
        Directory.Delete(rec2b.Folder, true);

        // No camera frames: nothing is written, and the user is told why.
        var rec3 = new EyeRecording(steps, rc, Path.Combine(sandbox, "eye-session", "none"), 64, null, null, null);
        string msg3 = null; rec3.Finished += (f, m) => msg3 = m;
        var p = rec3.Advance(10); var p2 = rec3.Advance(10 + EyeRecording.StreamWaitS + 0.1);
        rec3.End(false, null);
        Check(!p.Done && p2.Done && msg3.StartsWith("No eye images arrived") && !Directory.Exists(Path.Combine(sandbox, "eye-session", "none")), "no eye images within 15 s: it ends, nothing written");
    }

    // ------------------------------------------------------------ pauses that wait for the user

    static void EyeRecordingPauses()
    {
        var rc = new EyeRecorderSettings();
        var jpeg = EyeTestJpegs()[0];
        EyeStep Wait(string phase) => new EyeStep { Kind = "message", Phase = phase, Wait = true, Record = false, Text = "Ready?" };
        EyeStep Dot() => new EyeStep { Kind = "fixation", Phase = "grid", Duration = 1.0, Settle = 0.2, Target = (0.0, 0.0), OpennessL = 1, OpennessR = 1, Text = "Look at the dot." };
        var steps = new List<EyeStep> { Wait("intro"), Dot(), Wait("break"), Dot(), new EyeStep { Kind = "message", Phase = "done", Duration = 0.5, Record = false, Text = "Done!" } };
        var rec = new EyeRecording(steps, rc, Path.Combine(sandbox, "eye-pauses"), 64, new FakeCues(), null, null);
        long seq = 0; double t = 1000;
        EyePrompt Tick() { seq++; rec.OnFrame(0, seq, t, jpeg); rec.OnFrame(1, seq, t + 0.001, jpeg); var pr = rec.Advance(t); t += 0.05; return pr; }
        EyePrompt Run(double seconds) { EyePrompt pr = default; double until = t + seconds - 1e-9; while (t < until) { pr = Tick(); if (pr.Done) break; } return pr; }

        var p1 = Run(30);
        Check(rec.Waiting && p1.Inputs.Contains(EyeProtocol.ContinueLine) && !p1.HasDot && rec.Folder != null && rec.FramesLeft == 0 && rec.Progress.Contains("waiting"),
              "the recording waits at its start for as long as it takes (30 s): no dot, nothing saved, 'press Enter or A'");
        rec.Continue();
        var p2 = Tick();
        Check(!rec.Waiting && p2.HasDot, "continue: the dots start at once");
        Run(0.5);
        rec.Continue(); // pressed during the dots: must not skip the next pause
        Run(10);
        Thread.Sleep(300); // the writer thread catches up before counting
        long saved = rec.FramesLeft;
        var p4 = Run(5);
        Thread.Sleep(300);
        Check(rec.Waiting && p4.Inputs.Contains(EyeProtocol.ContinueLine) && saved > 0 && rec.FramesLeft == saved,
              "the break waits too (15 s), a press made before it came up does not skip it, and nothing is saved meanwhile (waiting " + rec.Waiting + ", " + saved + " then " + rec.FramesLeft + " frames)");
        rec.Continue();
        var p5 = Run(3);
        Check(p5.Done && !rec.Waiting, "after the last continue the rest runs on its timer to the end");
        rec.End(false, null);
        var d = ((object[])ReadJson(Path.Combine(rec.Folder, "meta.json"))["steps"]).Cast<Dictionary<string, object>>().Select(s => Dbl(s["duration"])).ToArray();
        Check(Math.Abs(d[0] - 30) < 0.11 && d[2] > 14 && d[2] < 15 && d[1] == 1.0 && d[3] == 1.0,
              "meta.json: each pause's real length (" + d[0].ToString("0.00") + " s, " + d[2].ToString("0.00") + " s), the prompts their own");
    }

    // ------------------------------------------------------------ the app's trainer on a the app recording, through EyeTrainer

    static void EyeTrainOnSession()
    {
        string py = EyePython();
        if (py == null) { Console.WriteLine("  SKIP no Python venv (set DAE_EYE_PYTHON)"); return; }
        // a whole recording made by the app's writer (the full protocol, its pauses left out), enough for the trainer's held-out split
        var rc = new EyeRecorderSettings();
        var steps = EyeProtocol.Build(rc, new Random(8)).Where(s => !s.Wait).ToList();
        string typeDir = Path.Combine(sandbox, "eye-train", "DreamAir");
        var cues = new FakeCues();
        var rec = new EyeRecording(steps, rc, EyeModels.SessionsDir(typeDir), 63.5, cues, null, null);
        DriveRecording(rec, steps, cues, 2000.0, out _, out _);
        rec.End(false, null);
        var tools = new EyeToolchain(Path.Combine(sandbox, "eye-toolchain"), EyeToolsDir, py);
        Check(tools.Overridden && tools.Installed && tools.Ready && tools.Python == py, "the original's venv stands in for the downloaded tools through the override");
        using (var cpu = new CpuWhileVr())
        {
            var trainer = new EyeTrainer(tools.Python, tools.ToolsDir, typeDir, 63.5, epochs: 1);
            var exited = new ManualResetEventSlim(); int code = -99;
            trainer.Exited += c => { code = c; exited.Set(); };
            trainer.Start();
            bool done = exited.Wait(TimeSpan.FromMinutes(20));
            if (!done) trainer.Dispose();
            var output = trainer.Output.ToList();
            Console.WriteLine("  (The app's trainer, " + cpu.Note + ", on " + (rec.FramesLeft + rec.FramesRight) + " frames said: " + string.Join(" | ", output.Where(l => !l.Contains("Warning")).Take(14)) + ")");
            Check(done && code == EyeTrainer.ExitSaved && File.Exists(Path.Combine(typeDir, "model.onnx")) && File.Exists(Path.Combine(typeDir, "model_meta.json")),
                  "The app's trainer (dae_eye.train) trains on the app's recording and writes model.onnx and model_meta.json into the type's folder (exit " + code + ")");
            var p = trainer.Progress;
            Check(p.Epoch >= 1 && p.Epoch == p.TotalEpochs && p.ModelsSaved == 1 && p.Finished && p.Device.Length > 0 && !double.IsNaN(p.GazeErrDeg),
                  "its output parsed while it ran: round " + p.Epoch + " of " + p.TotalEpochs + " on " + p.Device + ", held-out gaze error " + p.GazeErrDeg.ToString("0.0") + "°, model saved, finished");
            var st = new TrainProgress(); st.ReadStatus(Path.Combine(typeDir, EyeTrainer.StatusFile));
            Check(st.State == "done" && st.Epoch == p.Epoch, "train_status.json read: done after round " + st.Epoch);
            var scores = TrainProgress.FromModelMeta(typeDir, out var weak);
            var meta = ReadJson(Path.Combine(typeDir, "model_meta.json"));
            Check(scores != null && !scores.OldTrainer && !double.IsNaN(scores.GazeErrDeg) && scores.ScoreText.StartsWith("Gaze error ")
                  && meta.TryGetValue("format", out var fmt) && (string)fmt == EyeInputSpec.Format && Math.Floor(Dbl(meta["version"])) == EyeInputSpec.Version,
                  "model_meta.json is a dae-eye v3 meta with scores: " + scores?.ScoreText);
            var frame = EyePreprocess.Decode(EyeTestJpegs()[0]);
            using (var model = new EyeModel(typeDir, "cpu", 1, runtimeRoot: EyeInRuntimeRoot))
            {
                var r = model.Predict(frame, frame);
                Check(model.Ready && model.Input.V3Model && model.HeldOutMetrics && model.Size == 112 && model.LastRunMs > 0 && r.Length == 2,
                      "EyeModel loads the trained v3 model (The app's, held-out scores, input 112, its eye crop) and runs it on both eyes");
            }
            byte[] saved = File.ReadAllBytes(Path.Combine(typeDir, "model.onnx"));
            // Stop: the stop_training file, checked between rounds; stopped before a new model is saved, the current one stays.
            var t2 = new EyeTrainer(tools.Python, tools.ToolsDir, typeDir, 63.5, epochs: 50);
            var exited2 = new ManualResetEventSlim(); int code2 = -99;
            t2.Exited += c => { code2 = c; exited2.Set(); };
            t2.Start();
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed < TimeSpan.FromMinutes(10)) { lock (t2.Progress) if (t2.Progress.Epoch >= 1) break; if (exited2.IsSet) break; Thread.Sleep(100); }
            t2.Stop(TimeSpan.FromMinutes(2));
            bool stopped = exited2.Wait(TimeSpan.FromMinutes(3));
            if (!stopped) t2.Dispose();
            Check(stopped && code2 == EyeTrainer.ExitStopped && t2.Progress.Epoch < 50 && t2.Output.Contains("Stop requested.") && File.ReadAllBytes(Path.Combine(typeDir, "model.onnx")).SequenceEqual(saved),
                  "Stop: the stop_training file ends the trainer after its round (" + t2.Progress.Epoch + " of " + t2.Progress.TotalEpochs + "), exit 3, the saved model untouched");
        }
    }

    // Recorded output of the app's trainer (dae_eye.train, through EyeTrainer, on the RTX 5090) on a whole recording the app's writer
    // made: the held-out pass (every 5th prompt held out), then the final pass on everything, one round each.
    static readonly string[] RecordedTrainFresh =
    {
        "Training on NVIDIA GeForce RTX 5090",
        "Eye crop: left [0.078, 0.062, 0.875, 0.859], right [0.078, 0.062, 0.875, 0.859] (auto).",
        "Loaded 13486 new images. Training set: 11011 images: 10069 with gaze, 10472 with eyelid labels (628 closed), 987 squint, 1616 wide. Validation: 2475 images (every 5th prompt)",
        "Held-out pass: 11011 training images, testing on 2475 images.",
        "Round 1/2 (27.0s): gaze error 19.32° (90% under 28.7°), blink 68% right, eyelid error 0.37, squint 0.39, wide 0.02",
        "Final pass on all recordings: 13486 images, 1 rounds.",
        "Round 2/2 (2.3s): gaze error 19.32° (90% under 28.7°), blink 68% right, eyelid error 0.37, squint 0.39, wide 0.02",
        "Saved model.onnx (live tracking picks it up automatically).",
        "Training finished.",
    };

    // A run whose new model scored worse on the held-out recording than the current one (train.py's own lines; exit 4).
    static readonly string[] TrainKeptCurrent =
    {
        "Training on NVIDIA GeForce RTX 5090",
        "Continuing from the last trained model.",
        "Loaded 13486 new images. Training set: 11011 images: 10069 with gaze, 10472 with eyelid labels (628 closed), 987 squint, 1616 wide. Validation: 2475 images (session 2026-12-12_08-02-19)",
        "Held-out pass: 11011 training images, testing on 2475 images.",
        "Round 1/2 (19.0s): gaze error 2.50° (90% under 4.1°), blink 98% right, eyelid error 0.04, squint 0.08, wide 0.03",
        "Round 2/2 (3.3s): gaze error 2.48° (90% under 4.0°), blink 98% right, eyelid error 0.04, squint 0.08, wide 0.03",
        "Kept the current model: the new one is not better on the held-out recording (2.48° vs 2.10°).",
        "Training finished.",
    };

    static void EyeTrainProgressParsing()
    {
        var p = new TrainProgress();
        bool changed = p.Parse(RecordedTrainFresh[0]);
        Check(changed && p.Device == "NVIDIA GeForce RTX 5090", "'Training on …': the graphics card");
        Check(!p.Parse(RecordedTrainFresh[1]) && p.Parse(RecordedTrainFresh[2]) && p.Message == "Loaded 13486 images.", "the eye crop line is informational; 'Loaded N new images': the count");
        p.Parse(RecordedTrainFresh[3]);
        p.Parse(RecordedTrainFresh[4]);
        Check(p.Epoch == 1 && p.TotalEpochs == 2 && Math.Abs(p.GazeErrDeg - 19.32) < 1e-9 && Math.Abs(p.GazeErrP90Deg - 28.7) < 1e-9 && Math.Abs(p.BlinkAccuracy - 0.68) < 1e-9 && p.ModelsSaved == 0,
              "'Round 1/2' of the held-out pass: round, held-out gaze error and its 90th percentile, blink accuracy");
        foreach (var l in RecordedTrainFresh.Skip(5)) p.Parse(l);
        Check(p.Epoch == 2 && p.TotalEpochs == 2 && p.ModelsSaved == 1 && p.Finished && p.State == "done" && p.Kept == "",
              "the final pass's round counts on (2 of 2, the held-out scores repeated), 'Saved model.onnx' counted, 'Training finished.'");
        Check(p.ScoreText == "Gaze error " + 19.32.ToString("0.0") + "° (90% under " + 28.7.ToString("0.0") + "°) · blinks " + 68.0.ToString("0.0") + "% right", "the scores worded for the panel: " + p.ScoreText);
        var c = new TrainProgress();
        foreach (var l in TrainKeptCurrent) c.Parse(l);
        Check(c.Epoch == 2 && c.ModelsSaved == 0 && c.Finished && c.Kept.StartsWith("Kept the current model: ") && c.Kept.Contains("2.48° vs 2.10°"),
              "a run that kept the current model: no export counted, the reason kept for the panel");
        var na = new TrainProgress();
        na.Parse("Round 2/3 (2.6s): gaze error n/a° (90% under n/a°), blink n/a% right, eyelid error n/a, squint n/a, wide n/a"); // describe() with no validation scores
        Check(na.Epoch == 2 && double.IsNaN(na.GazeErrDeg) && double.IsNaN(na.BlinkAccuracy) && na.ScoreText == "", "a round without validation scores ('n/a', train.py's describe()) shows none");
        var cpu = new TrainProgress();
        cpu.Parse("Training on the CPU (slow). The GPU version of PyTorch isn't installed or no GPU found.");
        var none = new TrainProgress();
        none.Parse("Not enough recorded data to train. Record a session first.");
        Check(cpu.Device == "the processor" && none.NotEnoughData && none.Message == "Not enough recorded data to train. Record a session first.", "the processor named; too little data reported");
        Check(EyeTrainer.Arguments(@"C:\x\sessions", @"C:\x", 63.5, 0) == "-u -m dae_eye.train --data \"C:\\x\\sessions\" --out \"C:\\x\" --ipd 63.5"
              && EyeTrainer.Arguments(@"C:\x\sessions", @"C:\x", 63.5, 3).EndsWith(" --ipd 63.5 --epochs 3")
              && EyeTrainer.Arguments(@"C:\x\sessions", @"C:\x", 63.5, 0, fresh: true).EndsWith(" --ipd 63.5 --fresh"),
              "The app's trainer runs on the type's sessions into the type's folder (the model contract's command line); after deleting recordings, --fresh");

        string dir = Path.Combine(sandbox, "eye-status"); Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "train_status.json"), "{\"time\": 1765500000.5, \"state\": \"training\", \"epoch\": 7, \"total_epochs\": 40, \"metrics\": {\"gaze_err_deg\": 9.329862594604492, \"gaze_err_deg_p90\": 25.830820083618164, \"openness_err\": 0.0234, \"blink_accuracy\": 0.9857339859008789, \"squint_err\": 0.016, \"wide_err\": 0.0839, \"brow_up_err\": null, \"brow_down_err\": null}, \"message\": \"Round 7/40\"}");
        var s = new TrainProgress(); s.ReadStatus(Path.Combine(dir, "train_status.json"));
        Check(s.State == "training" && s.Epoch == 7 && s.TotalEpochs == 40 && Math.Abs(s.GazeErrDeg - 9.3298626) < 1e-6 && Math.Abs(s.BlinkAccuracy - 0.98573) < 1e-5, "train_status.json: state, round, scores");
    }

    // ------------------------------------------------------------ quick calibration

    static void EyeQuickCalibrationFit()
    {
        var rc = new EyeRecorderSettings();
        var cues = new FakeCues();
        var qc = new EyeQuickCalibration(rc, 63.0, cues);
        Check(qc.Points.SequenceEqual(new[] { (0.0, 0.0), (-17.5, 0.0), (17.5, 0.0), (0.0, 14.0), (0.0, -14.0) }), "five dots at (0, 0), (±17.5°, 0) and (0, ±14°): 0.7 of the ±25°/±20° grid, as live.py");
        // The model's raw gaze is off by a per-eye affine; the fit has to undo it. Settle windows carry junk that must be ignored.
        double[][] M = { new[] { 1.2, 0.1, -3.0, -0.05, 0.9, 2.0 }, new[] { 0.95, -0.08, 4.0, 0.12, 1.1, -1.5 } }; // truth = M · [raw, 1]
        (double, double) Raw(int eye, (double Yaw, double Pitch) truth)
        {
            var m = M[eye]; double a = m[0], b = m[1], c = m[3], d = m[4], det = a * d - b * c, ty = truth.Yaw - m[2], tp = truth.Pitch - m[5];
            return ((d * ty - b * tp) / det, (-c * ty + a * tp) / det);
        }
        var rnd = new Random(9);
        double t0 = 100, t = t0, nextTick = t0; EyePrompt p = default; int ticks = 0;
        // It shows the gaze check first (time to put the headset on and see the engine's gaze): the wall, no dots, frames for the
        // fit ignored, however long it takes; the ring follows the engine's calibrated gaze.
        cues.Now = t0 - 60;
        var w1 = qc.Advance(t0 - 60);
        qc.Feed(new[] { new EyeRaw { Present = true, YawDeg = 40, PitchDeg = -30, Open = .1f }, new EyeRaw { Present = true, YawDeg = 40, PitchDeg = -30, Open = .1f } }, t0 - 30);
        qc.Show(new EyeOutput { GazeValid = true, PresentL = true, PresentR = true, LeftYaw = 8, RightYaw = 12, LeftPitch = -4, RightPitch = -6 }, t0 - 1);
        var w2 = qc.Advance(t0 - 0.9);
        qc.Show(new EyeOutput { GazeValid = false, PresentL = true, LeftYaw = -20 }, t0 - 0.85);
        var w3 = qc.Advance(t0 - 0.6);
        Check(qc.Waiting && w1.Wall && !w1.HasDot && !w1.CursorValid && w2.Wall && w2.CursorValid && w2.CursorYaw == 10 && w2.CursorPitch == -5 && !w3.CursorValid
              && w2.Text.StartsWith("Gaze check") && w2.Countdown.StartsWith("Calibrate: Enter") && qc.Progress.StartsWith("Gaze check"),
              "quick calibration opens on the gaze check wall (60 s here): the ring at the engine's gaze (both eyes' mean), hidden once it is invalid or stale");
        qc.Continue();
        while (true)
        {
            if (t >= nextTick) { cues.Now = t; p = qc.Advance(t); nextTick += 0.05; ticks++; if (p.Done) break; }
            double rel = t - t0;
            var raw = new EyeRaw[2];
            for (int e = 0; e < 2; e++)
            {
                raw[e].Present = true;
                if (rel < 5 * EyeQuickCalibration.DotS)
                {
                    int i = (int)(rel / EyeQuickCalibration.DotS);
                    bool settling = rel - i * EyeQuickCalibration.DotS <= EyeQuickCalibration.DotSettleS;
                    var (y, pt) = Raw(e, qc.Truth(i, e));
                    raw[e].YawDeg = (float)(settling ? 40 : y + (rnd.NextDouble() - .5) * 0.2); raw[e].PitchDeg = (float)(settling ? -30 : pt + (rnd.NextDouble() - .5) * 0.2);
                    raw[e].Open = settling ? 0.1f : 0.92f;
                }
                else raw[e].Open = 0.04f + (float)rnd.NextDouble() * 0.02f;
            }
            qc.Feed(raw, t);
            t += 1 / 90.0;
        }
        double total = t - t0;
        Check(Math.Abs(total - qc.TotalS) < 0.06 && Math.Abs(qc.TotalS - 13.0) < 1e-9, "about 15 s: five 1.8 s dots, 1.5 s to close, 2.5 s closed (" + total.ToString("0.00") + " s)");
        EyeCalibration cal = null; string text = null;
        qc.Finished += (c, s) => { cal = c; text = s; };
        qc.End(false, null);
        bool fit = cal != null && Enumerable.Range(0, 2).All(e => Enumerable.Range(0, 6).All(k => Math.Abs(cal.Eyes[e].A[k] - M[e][k]) < 0.05));
        Check(fit, "each eye's affine recovered from its five dots (settle frames ignored)" + (cal == null ? " — " + text : ": left " + string.Join(" ", cal.Eyes[0].A.Select(v => v.ToString("0.00")))));
        Check(cal != null && Math.Abs(cal.Eyes[0].OpenRef - 0.92) < 1e-6 && cal.Eyes[0].ClosedRef > 0.04 && cal.Eyes[0].ClosedRef < 0.06 && text.StartsWith("Quick calibration saved"),
              "eyelid references: open from the dots, closed from the last 1.5 s with the eyes shut");
        Check(cues.Log.First().What.StartsWith("say:Gaze check.") && cues.Log.Any(l => l.What == "say:Look at each dot." && Math.Abs(l.T - t0) < 1e-9)
              && cues.Log.Any(l => l.What == "beep:520/120" && Math.Abs(l.T - t0 - 10.5) < 0.06)
              && cues.Log.Any(l => l.What == "beep:990/180" && Math.Abs(l.T - t0 - 13.0) < 0.06) && cues.Log.Any(l => l.What == "say:Close both eyes until the beep."),
              "voice and the 520 / 990 Hz beeps when the eyes close and may open");

        // Saved and read back as calibration.json.
        string path = Path.Combine(sandbox, "eye-quick", "calibration.json");
        cal.Save(path);
        var back = EyeCalibration.Load(path);
        Check(Enumerable.Range(0, 6).All(k => back.Eyes[1].A[k] == cal.Eyes[1].A[k]) && back.Eyes[1].ClosedRef == cal.Eyes[1].ClosedRef, "saved to calibration.json and read back exactly");

        // One eye unseen: nothing is changed.
        var qc2 = new EyeQuickCalibration(rc, 63.0, null);
        qc2.Advance(199); qc2.Continue();
        for (double u = 0; u < 13.2; u += 1 / 90.0)
        {
            if (Math.Abs(u * 20 - Math.Round(u * 20)) < 1e-6) qc2.Advance(200 + u);
            qc2.Feed(new[] { new EyeRaw { Present = true, YawDeg = 1, PitchDeg = 1, Open = .9f }, new EyeRaw { Present = false } }, 200 + u);
        }
        EyeCalibration cal2 = new EyeCalibration(); string text2 = null;
        qc2.Finished += (c, s) => { cal2 = c; text2 = s; };
        qc2.End(false, null);
        Check(cal2 == null && text2.Contains("right eye") && text2.Contains("unchanged"), "no steady gaze from one eye: no calibration, the old one stays — " + text2);
        var qc3 = new EyeQuickCalibration(rc, 63.0, null);
        qc3.Finished += (c, s) => { cal2 = c; text2 = s; };
        qc3.End(true, null);
        Check(cal2 == null && text2.Contains("cancelled"), "cancelled: nothing changes");
    }

    // ------------------------------------------------------------ the training tools' wording

    static void EyeToolchainWording()
    {
        const string selfPass = "torch 2.11.0+cu128, CUDA available: True (NVIDIA GeForce RTX 5090)\ntrained 2 rounds in 9.8s\nlive model speed: 1.2 ms per frame pair\nPASS\n";
        var gpu = EyeToolchain.Parse("TORCH 2.11.0+cu128|1|NVIDIA GeForce RTX 5090\r\n", selfPass, true);
        Check(gpu.Ready && gpu.Cuda && EyeToolchain.Describe(gpu) == "Ready: PyTorch 2.11.0+cu128 on the NVIDIA GeForce RTX 5090. The training self-test passed.", EyeToolchain.Describe(gpu));
        var cpu = EyeToolchain.Parse("TORCH 2.11.0+cpu|0|\n", "PASS", false);
        Check(cpu.Ready && EyeToolchain.Describe(cpu).StartsWith("Ready: PyTorch 2.11.0+cpu on the processor (no NVIDIA graphics card found)"), EyeToolchain.Describe(cpu));
        var noCuda = EyeToolchain.Parse("TORCH 2.11.0+cpu|0|", "PASS", true);
        Check(EyeToolchain.Describe(noCuda).Contains("does not see your NVIDIA graphics card") && EyeToolchain.Describe(noCuda).Contains("Update the NVIDIA driver"), EyeToolchain.Describe(noCuda));
        var fail = EyeToolchain.Parse("TORCH 2.11.0+cu128|1|RTX", "torch 2.11.0\nFAIL: training did not produce model.onnx\n", true);
        Check(!fail.Ready && EyeToolchain.Describe(fail) == "The training self-test failed: training did not produce model.onnx. The details are in install_log.txt in the toolchain folder.", EyeToolchain.Describe(fail));
        var noTorch = EyeToolchain.Parse("Traceback (most recent call last):\nModuleNotFoundError: No module named 'torch'", "", true);
        Check(!noTorch.Ready && EyeToolchain.Describe(noTorch).StartsWith("PyTorch did not load"), EyeToolchain.Describe(noTorch));
        var cut = EyeToolchain.Parse("TORCH 2.11.0+cu128|1|RTX", "recording...\n", true);
        Check(!cut.Ready && EyeToolchain.Describe(cut).StartsWith("The training self-test did not finish"), EyeToolchain.Describe(cut));
        Check(EyeToolchain.SizeWarning.Contains("5–6 GB") && EyeToolchain.SizeWarning.Contains("PimaxEyeTracker\\eye\\toolchain"), "the size warning names 5–6 GB and where it goes");
        var none = new EyeToolchain(Path.Combine(sandbox, "eye-toolchain-none"), EyeToolsDir, null);
        Check(!none.Installed && !none.Ready && none.StatusText.StartsWith("Not downloaded"), "nothing downloaded: " + none.StatusText);

        string py = EyePython();
        if (py == null) { Console.WriteLine("  SKIP the check script on a real PyTorch: no Python venv"); return; }
        var psi = new ProcessStartInfo(py, "-c \"" + EyeToolchain.CheckScript + "\"") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        EyeToolchain.PythonEnvironment(psi);
        string outp;
        using (var p = Process.Start(psi)) { outp = p.StandardOutput.ReadToEnd(); p.WaitForExit(120000); }
        var real = EyeToolchain.Parse(outp, "PASS", EyeToolchain.HasNvidiaCard());
        Check(real.Torch != null && real.Torch.Length > 0, "the check script on the original's PyTorch: " + EyeToolchain.Describe(real));
    }

    // ------------------------------------------------------------ EyeHost's recording and quick calibration, end to end on a fake stream

    sealed class FakeEyeDisplay : IEyePromptDisplay
    {
        public string Cannot;
        public IEyeScript Shown;
        public volatile string Stopped;
        public string CannotShow => Cannot;
        public void Show(IEyeScript s) { Shown = s; Stopped = null; }
        public void StopScript(string reason) => Stopped = reason;
        public double? MeasuredIpdMm => 61.5;

        /// <summary>What HeadsetOverlays does: Advance every 50 ms (real time) until done, stopped or <paramref name="seconds"/> pass.</summary>
        public void Run(double seconds)
        {
            var s = Shown; var sw = Stopwatch.StartNew();
            while (true)
            {
                if (Stopped != null) { s.End(true, Stopped); return; }
                var pr = s.Advance(EyeEngine.Now);
                if (pr.Done) { s.End(false, null); return; }
                if (s.Waiting) s.Continue(); // the user presses A at each pause
                if (sw.Elapsed.TotalSeconds > seconds) { Stopped = "test over"; s.End(true, Stopped); return; }
                Thread.Sleep(50);
            }
        }
    }

    static void EyeTrainingHost()
    {
        // As in the app, script ends are applied on the UI thread (AppModel hands its dispatcher over as EyeHost.Env.UiContext).
        var ui = new UiThreadContext();
        var rig = new EyeHostRig("eye-training-host") { TypeKey = "CrystalLight", UiContext = ui };
        // a type the app has no engine for (no eye tracker): no own model
        Directory.CreateDirectory(Path.Combine(rig.Root, "CrystalLight"));
        var host = rig.Make();
        var tr = host.Training;
        tr.MakeCues = _ => null; // silent
        Check(!tr.Available && tr.Record(false).Contains("your own trained model") && !tr.CanRecord, "a type without an engine: no recording or training (no own model)");
        string dream = Path.Combine(rig.Root, "DreamAir");
        {
            rig.TypeKey = "DreamAir"; host.OnTypeChanged();
            Check(tr.Available && tr.CanRecord && tr.Record(false).StartsWith("The in-headset display is not ready"), "Dream Air: available; without the headset display it says so");
            var disp = new FakeEyeDisplay { Cannot = "SteamVR is not running." };
            tr.Display = disp;
            Check(tr.Record(false) == "SteamVR is not running." && tr.SessionText == "SteamVR is not running." && disp.Shown == null, "the display's reason is shown (SteamVR not running)");
            disp.Cannot = null;
            Check(tr.QuickCalibrate().StartsWith("No model for the Dream Air") && !tr.CanQuickCalibrate, "quick calibration needs a model");
            host.Poll();
            Check(rig.Live != null, "the engine runs before recording");
            string started = tr.Record(false);
            Check(rig.Cameras.Count == 1 && rig.Cameras[0].Started, "the recording opens its own cameras (the engine let them go first)");
            Check(started.StartsWith("Recording started in the headset: about 16 minutes") && disp.Shown is EyeRecording && tr.SessionRunning && !tr.CanRecord && tr.Record(true).Contains("running"),
                  "Record: shown in the headset; a second one is refused while it runs");
            host.Poll();
            Check(rig.Live == null, "while recording, the engine is not restarted on the cameras the recording holds");
            double keptIpd = double.NaN;
            var remove = EyeRecordings.RemoveFolder;
            EyeRecordings.RemoveFolder = d => { keptIpd = Dbl(ReadJson(Path.Combine(d, "meta.json"))["ipd_mm"]); remove(d); };
            var watch = new Thread(() => disp.Run(8.0)); watch.Start();
            Thread.Sleep(7500);
            tr.StopSession();
            watch.Join();
            EyeRecordings.RemoveFolder = remove;
            Check(ui.Drain() && ui.Ran > 0 && !tr.SessionRunning,
                  "the recording's end is applied through the UI thread's context (" + ui.Ran + " posted), and the session is over afterwards, not left showing as running");
            Check((!Directory.Exists(EyeModels.SessionsDir(dream)) || Directory.GetDirectories(EyeModels.SessionsDir(dream)).Length == 0) && keptIpd == 61.5,
                  "Stop: the recording stopped part way is not kept (its meta.json had the measured IPD, " + keptIpd + " mm)");
            Check(!tr.SessionRunning && tr.SessionText.StartsWith("Recording stopped early (stopped in the app), so it was not kept"), "the panel says it stopped early and was not kept: " + tr.SessionText);
            host.Poll();
            Check(rig.Live != null && tr.Recordings == 0 && tr.RecordingsText.StartsWith("No recordings for the Dream Air"), "afterwards the engine runs again; no recording listed");

            // Quick calibration with the v3 model the app's trainer made (EyeTrainOnSession), through a measuring engine.
            string trained = Path.Combine(sandbox, "eye-train", "DreamAir", "model.onnx");
            if (!File.Exists(trained)) { Console.WriteLine("  SKIP quick calibration end to end: no trained model (no Python venv)"); host.Dispose(); ui.Dispose(); return; }
            foreach (var f in new[] { "model.onnx", "model_meta.json" }) File.Copy(Path.Combine(Path.GetDirectoryName(trained), f), Path.Combine(dream, f), true);
            host.Poll();
            Check(tr.CanQuickCalibrate && tr.ScoreText.StartsWith("Gaze error "), "with a model: quick calibration offered, its scores shown: " + tr.ScoreText);
            string qs = tr.QuickCalibrate();
            Check(qs.StartsWith("Quick calibration started") && disp.Shown is EyeQuickCalibration, "Quick calibrate: shown in the headset");
            disp.Run(20);
            ui.Drain();
            Check(tr.SessionText.StartsWith("Quick calibration saved") && File.Exists(EyeModels.CalibrationPath(dream)) && !tr.SessionRunning,
                  "the measuring engine's raw output fed the fit; calibration.json saved for the Dream Air: " + tr.SessionText);
            Check(!File.Exists(EyeModels.CalibrationPath(Path.Combine(rig.Root, "CrystalSuper50PPD"))), "nothing written for the other headset type");
        }
        host.Dispose();
        ui.Dispose();
    }
}
