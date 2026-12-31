using System;
using System.Collections.Generic;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DreamAirEye.Eye;
using DreamAirEye.Views;

// Mark your pupils: labels_manual.json (round trip, atomic write), the frames picked from a recording, Hardest first, the model
// contract's v3.1 pupil output mapped back to camera pixels (its test vectors and a tiny ONNX model with the output), the marking
// window (coordinates across zoom and pan, keys, reopening where the user left off, the recording's other files untouched, a render
// to %TEMP%\dae-pupil-marker\window.png), and the live view's model pupil cross.
static partial class Program
{
    static string PupilModelDir => Path.Combine(RepoRoot(), "tests", "AppTests", "eye-pupil-model");
    static string F2(double v) => v.ToString("0.00", CultureInfo.InvariantCulture);

    // ------------------------------------------------------------------ labels_manual.json

    static void PupilLabelsFile()
    {
        string dir = Path.Combine(sandbox, "pupil-labels", "rec");
        Directory.CreateDirectory(dir);
        var l = EyeManualLabels.Load(dir);
        Check(l.Marks.Count == 0 && l.LoadError == null && !File.Exists(l.FilePath), "no file yet: no marks, nothing written by loading");
        l.Set(new EyeManualMark { FrameId = 123, Eye = "left", StepIndex = 12, Pupil = new[] { 101.254, 88.5 }, IrisR = 18.5, LidTop = new[] { 100.0, 60.0 }, LidBottom = new[] { 99.0, 120.25 }, Time = "2026-12-12T12:00:00Z" });
        l.Set(new EyeManualMark { FrameId = 124, Eye = "right", StepIndex = 12, State = EyeManualMark.Closed, Time = "2026-12-12T12:00:01Z" });
        l.Set(new EyeManualMark { FrameId = 125, Eye = "left", StepIndex = 13, State = EyeManualMark.NotVisible, Pupil = new[] { 1.0, 2.0 }, Time = "2026-12-12T12:00:02Z" });
        l.Set(new EyeManualMark { FrameId = 123, Eye = "right", StepIndex = 12, Pupil = new[] { 50.0, 60.0 }, Time = "2026-12-12T12:00:03Z" });
        l.Save();
        var json = (Dictionary<string, object>)new JavaScriptSerializer().DeserializeObject(File.ReadAllText(l.FilePath));
        var frames = (object[])json["frames"];
        var f0 = (Dictionary<string, object>)frames[0];
        var f1 = (Dictionary<string, object>)frames[1];
        Check(Convert.ToInt32(json["version"]) == 1 && frames.Length == 4 && Convert.ToInt64(f0["frame_id"]) == 123 && (string)f0["eye"] == "left" && Convert.ToInt32(f0["step_index"]) == 12
              && (string)f0["state"] == "visible" && Convert.ToDouble(((object[])f0["pupil"])[0]) == 101.25 && Convert.ToDouble(f0["iris_r"]) == 18.5 && ((object[])f0["lid_top"]).Length == 2
              && (string)f0["by"] == "user" && (string)f0["time"] == "2026-12-12T12:00:00Z" && (string)f1["state"] == "closed" && f1["pupil"] == null && f1["iris_r"] == null && !f1.ContainsKey("lid_top")
              && f1["iris_points"] == null && f1["iris"] == null && f1["eye_outline"] == null && ((Dictionary<string, object>)frames[2])["pupil"] == null,
              "the file as the shared contract says: version 1, frames with frame_id, eye, step_index, state, pupil (null unless visible), iris_r, iris_points, iris, eye_outline, by, time; "
              + "old lid points written only where a frame has them; pupil to 0.01 px");
        var back = EyeManualLabels.Load(dir);
        var a = back.Get(123, "left"); var b = back.Get(124, "right"); var c = back.Get(125, "left"); var d = back.Get(123, "right");
        Check(back.LoadError == null && back.Marks.Count == 4 && a.Pupil[0] == 101.25 && a.Pupil[1] == 88.5 && a.IrisR == 18.5 && a.LidTop[1] == 60 && a.LidBottom[1] == 120.25 && a.StepIndex == 12
              && b.State == EyeManualMark.Closed && b.Pupil == null && c.State == EyeManualMark.NotVisible && c.Pupil == null && d.Pupil[0] == 50 && d.IrisR == null && back.Get(124, "left") == null,
              "round trip: every field back, the same frame per eye kept apart, closed and not visible without a pupil");
        // keys this version doesn't know (the trainer's or a newer the app's) survive a save
        File.WriteAllText(l.FilePath, "{\"version\": 1, \"source\": \"x\", \"frames\": [{\"frame_id\": 7, \"eye\": \"left\", \"step_index\": 1, \"state\": \"visible\", \"pupil\": [1.5, 2.5], \"iris_r\": null, \"lid_top\": null, \"lid_bottom\": null, \"by\": \"user\", \"time\": \"t\", \"note\": \"kept\"},"
                                      + " {\"frame_id\": 8, \"eye\": \"middle\", \"state\": \"visible\"}]}");
        var withExtra = EyeManualLabels.Load(dir);
        withExtra.Set(new EyeManualMark { FrameId = 9, Eye = "right", State = EyeManualMark.Closed });
        withExtra.Save();
        string text = File.ReadAllText(l.FilePath);
        Check(withExtra.Marks.Count == 2 && text.Contains("\"note\":\"kept\"") && text.Contains("\"source\": \"x\"") && !text.Contains("middle"),
              "unknown keys of a frame and of the file are kept; a frame with an unknown eye is left out");

        // the shapes (iris points and fit, the eye outline): a round trip, an outline still open, an old file with lid points
        var shapes = EyeManualLabels.Load(Path.Combine(sandbox, "pupil-labels", "shapes"));
        Directory.CreateDirectory(shapes.Folder);
        var fit = new EyeIrisFit { Cx = 100.123, Cy = 90.456, Rx = 24.004, Ry = 18.016, AngleDeg = 20.004, Ellipse = true };
        shapes.Set(new EyeManualMark { FrameId = 1, Eye = "left", Pupil = new[] { 100.0, 90.0 }, IrisPoints = new List<double[]> { new[] { 80.111, 90.0 }, new[] { 100.0, 70.0 }, new[] { 120.0, 90.0 }, new[] { 99.0, 108.0 }, new[] { 85.0, 80.0 } },
                                       Iris = fit, IrisR = fit.MeanR, Outline = new List<double[]> { new[] { 50.0, 90.0 }, new[] { 100.0, 55.0 }, new[] { 150.0, 90.0 }, new[] { 100.0, 125.0 } }, OutlineClosed = true });
        shapes.Set(new EyeManualMark { FrameId = 2, Eye = "left", IrisPoints = new List<double[]> { new[] { 1.0, 2.0 } }, Outline = new List<double[]> { new[] { 10.0, 10.0 }, new[] { 20.0, 5.0 } } });
        shapes.Save();
        var sj = (object[])((Dictionary<string, object>)new JavaScriptSerializer().DeserializeObject(File.ReadAllText(shapes.FilePath)))["frames"];
        var s0 = (Dictionary<string, object>)sj[0]; var s1 = (Dictionary<string, object>)sj[1];
        var iris = (Dictionary<string, object>)s0["iris"];
        bool keys = ((object[])s0["iris_points"]).Length == 5 && Convert.ToDouble(((object[])((object[])s0["iris_points"])[0])[0]) == 80.11 && Convert.ToDouble(iris["cx"]) == 100.12
                    && Convert.ToDouble(iris["cy"]) == 90.46 && Convert.ToDouble(iris["rx"]) == 24 && Convert.ToDouble(iris["ry"]) == 18.02 && Convert.ToDouble(iris["angle_deg"]) == 20
                    && Convert.ToDouble(s0["iris_r"]) == 21.01 && ((object[])s0["eye_outline"]).Length == 4 && !s0.ContainsKey("eye_outline_open")
                    && s1["eye_outline"] == null && ((object[])s1["eye_outline_open"]).Length == 2 && (string)s1["state"] == "visible" && s1["pupil"] == null;
        var sb = EyeManualLabels.Load(shapes.Folder);
        var r0 = sb.Get(1, "left"); var r1 = sb.Get(2, "left");
        Check(keys && r0.IrisPoints.Count == 5 && r0.Iris != null && r0.Iris.Rx == 24 && r0.Iris.AngleDeg == 20 && r0.Iris.Ellipse && r0.OutlineClosed && r0.Outline.Count == 4 && r0.Outline[1][1] == 55
              && r1 != null && !r1.OutlineClosed && r1.Outline.Count == 2 && r1.Pupil == null && !r1.Done && r0.Done,
              "shapes round trip: iris_points, iris {cx, cy, rx, ry, angle_deg}, iris_r their mean, eye_outline when closed, an open outline kept as eye_outline_open, "
              + "all to 0.01 px; a frame with shapes but no pupil yet is kept (visible, pupil null) and doesn't count as marked");
        File.WriteAllText(shapes.FilePath, "{\"version\": 1, \"frames\": [{\"frame_id\": 5, \"eye\": \"right\", \"step_index\": 2, \"state\": \"visible\", \"pupil\": [60, 70], \"iris_r\": 17.5, "
                                           + "\"lid_top\": [61, 40], \"lid_bottom\": [62, 98], \"by\": \"user\", \"time\": \"t\", \"zoom_hint\": 3}]}");
        var old = EyeManualLabels.Load(shapes.Folder);
        var om = old.Get(5, "right");
        old.Set(new EyeManualMark { FrameId = 6, Eye = "right", State = EyeManualMark.Closed });
        old.Save();
        string oldText = File.ReadAllText(shapes.FilePath);
        Check(old.LoadError == null && om != null && om.LidTop[1] == 40 && om.LidBottom[1] == 98 && om.IrisR == 17.5 && om.IrisPoints.Count == 0 && om.Iris == null && om.Outline.Count == 0
              && oldText.Contains("\"lid_top\":[61,40]") && oldText.Contains("\"zoom_hint\":3"),
              "a file from before the shapes: lid_top and lid_bottom read (shown as plain points) and written back, iris_r kept, unknown keys kept");

        // atomic: a reader reading as the file is rewritten 300 times never sees half a file, and no temporary file is left
        var big = EyeManualLabels.Load(dir);
        int partial = 0, reads = 0; string firstError = null;
        var stop = new ManualResetEventSlim();
        var reader = new Thread(() =>
        {
            while (!stop.IsSet)
            {
                var r = EyeManualLabels.Load(dir);
                Interlocked.Increment(ref reads);
                if (r.LoadError != null) { Interlocked.Increment(ref partial); firstError = firstError ?? r.LoadError; }
            }
        }) { IsBackground = true };
        reader.Start();
        int failedSaves = 0;
        for (int i = 0; i < 300; i++)
        {
            big.Set(new EyeManualMark { FrameId = 1000 + i, Eye = i % 2 == 0 ? "left" : "right", StepIndex = i, Pupil = new[] { i * 0.5, 100 - i * 0.25 }, IrisR = 10 + i % 7, Time = "t" });
            try { big.Save(); } catch (IOException) { failedSaves++; }
        }
        stop.Set(); reader.Join();
        Check(partial == 0 && failedSaves == 0 && reads > 20 && EyeManualLabels.Load(dir).Marks.Count == big.Marks.Count && !File.Exists(l.FilePath + ".tmp"),
              "atomic write: 300 saves while another thread reads the file " + reads + " times: never a partial file (" + partial + (firstError != null ? ": " + firstError : "") + "), every save done, no .tmp left");
        // a save that cannot write leaves the old file as it was
        string before = File.ReadAllText(l.FilePath);
        Directory.CreateDirectory(l.FilePath + ".tmp"); // the temporary file cannot be made
        big.Set(new EyeManualMark { FrameId = 99999, Eye = "left", State = EyeManualMark.Closed });
        bool threw = false;
        try { big.Save(); } catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { threw = true; }
        Directory.Delete(l.FilePath + ".tmp");
        Check(threw && File.ReadAllText(l.FilePath) == before, "a save that fails throws and leaves the old file whole");
        File.WriteAllText(l.FilePath, "{\"version\": 1, \"frames\": [");
        var broken = EyeManualLabels.Load(dir);
        Check(broken.LoadError != null && broken.Marks.Count == 0, "a file that isn't JSON: no marks, the reason given (" + broken.LoadError + ")");
    }

    // ------------------------------------------------------------------ the iris fit

    /// <summary><paramref name="n"/> points on an iris from <paramref name="fromDeg"/> to <paramref name="toDeg"/>, each moved off it by up to <paramref name="noise"/> px (a fixed pattern).</summary>
    static List<double[]> IrisArc(EyeIrisFit truth, double fromDeg, double toDeg, int n, double noise = 0)
    {
        var list = new List<double[]>();
        for (int i = 0; i < n; i++)
        {
            truth.At((fromDeg + (toDeg - fromDeg) * i / (n - 1)) * Math.PI / 180, out double x, out double y);
            double k = noise * (i * 4 % 5 - 2) / 2.0, dx = x - truth.Cx, dy = y - truth.Cy, d = Math.Sqrt(dx * dx + dy * dy);
            list.Add(new[] { x + dx / d * k, y + dy / d * k });
        }
        return list;
    }

    /// <summary>The largest distance between two irises' outlines (sampled), pixels.</summary>
    static double IrisGap(EyeIrisFit a, EyeIrisFit b) =>
        Enumerable.Range(0, 72).Max(i => { a.At(i * Math.PI / 36, out double x, out double y); return Math.Abs(b.Distance(x, y)); });

    static void PupilIrisFit()
    {
        // the upper 120° of a circle (the lower lid hides the rest), a little clicking error
        var circle = new EyeIrisFit { Cx = 100, Cy = 90, Rx = 22, Ry = 22 };
        var arc = IrisArc(circle, 210, 330, 6, 0.1);
        var c = EyeShapes.FitCircle(arc);
        var ci = EyeShapes.FitIris(arc, 200, 200);
        double cErr = Math.Max(Math.Sqrt((c.Cx - 100) * (c.Cx - 100) + (c.Cy - 90) * (c.Cy - 90)), Math.Abs(c.Rx - 22));
        Check(cErr < 0.5 && ci != null && !ci.Ellipse && ci.Cx == c.Cx && ci.Rx == c.Rx,
              "circle from 6 points on a 120° arc (±0.1 px): centre and radius within " + cErr.ToString("0.000", CultureInfo.InvariantCulture) + " px (the whole outline within "
              + IrisGap(circle, c).ToString("0.000", CultureInfo.InvariantCulture) + " px); FitIris keeps the circle" + (ci != null && ci.Ellipse ? " [ellipse]" : ""));
        var exact3 = EyeShapes.FitIris(IrisArc(circle, 210, 330, 3), 200, 200);
        Check(exact3 != null && IrisGap(circle, exact3) < 1e-6, "3 points: the circle through them");

        // an iris seen at an angle: an ellipse 48 × 36 px turned 20°, only 120° of it visible
        var ellipse = new EyeIrisFit { Cx = 100, Cy = 90, Rx = 24, Ry = 18, AngleDeg = 20 };
        var earc = IrisArc(ellipse, 160, 280, 7);
        var e = EyeShapes.FitEllipse(earc);
        var ei = EyeShapes.FitIris(earc, 200, 200);
        double major = Math.Max(e.Rx, e.Ry), minor = Math.Min(e.Rx, e.Ry), majorAngle = e.Rx >= e.Ry ? e.AngleDeg : e.AngleDeg + 90;
        double angErr = Math.Abs(((majorAngle - 20) % 180 + 270) % 180 - 90);
        double cr = EyeShapes.Rms(EyeShapes.FitCircle(earc), earc);
        Check(Math.Abs(e.Cx - 100) < .5 && Math.Abs(e.Cy - 90) < .5 && Math.Abs(major - 24) < .5 && Math.Abs(minor - 18) < .5 && angErr < 1 && IrisGap(ellipse, e) < .5
              && ei != null && ei.Ellipse && IrisGap(ellipse, ei) < .5,
              "ellipse from 7 points on a 120° arc: centre (" + F2(e.Cx) + ", " + F2(e.Cy) + "), radii " + F2(major) + " × " + F2(minor) + " at " + F2(majorAngle) + "°, the whole outline within "
              + IrisGap(ellipse, e).ToString("0.000", CultureInfo.InvariantCulture) + " px; FitIris picks it (a circle misses the points by " + F2(cr) + " px RMS)");

        // clicking error on a short arc: the circle is kept, an ellipse would follow the error
        var noisy = IrisArc(circle, 210, 330, 9, 1.0);
        var ni = EyeShapes.FitIris(noisy, 200, 200);
        Check(ni != null && !ni.Ellipse, "9 clicks on a 120° arc with ±1 px error: FitIris keeps the circle (radius " + F2(ni?.Rx ?? 0) + " px" + (ni != null && ni.Ellipse ? ", an ellipse " + F2(ni.Rx) + " × " + F2(ni.Ry) : "")
              + "; the circle alone " + F2(EyeShapes.FitCircle(noisy).Rx) + " px)");

        // degenerate: points on a line, too few, too small, too big
        var line = Enumerable.Range(0, 6).Select(i => new[] { 50.0 + 10 * i, 40.0 + 5 * i }).ToList();
        var tiny = IrisArc(new EyeIrisFit { Cx = 50, Cy = 50, Rx = 1.5, Ry = 1.5 }, 0, 240, 5);
        var huge = IrisArc(new EyeIrisFit { Cx = 100, Cy = 300, Rx = 220, Ry = 220 }, 250, 290, 6);
        var same = Enumerable.Repeat(new[] { 80.0, 80.0 }, 4).ToList();
        Check(EyeShapes.FitIris(line, 200, 200) == null && EyeShapes.FitIris(arc.Take(2).ToList(), 200, 200) == null && EyeShapes.FitIris(tiny, 200, 200) == null
              && EyeShapes.FitIris(huge, 200, 200) == null && EyeShapes.FitIris(same, 200, 200) == null && EyeShapes.Collinear(line),
              "degenerate points give no iris: on a line, 2 points, the same point 4 times, a radius under 2 px, a radius over half the image");
        Check(EyeMarkSession.ToolStatus(new EyeManualMark { IrisPoints = line }, EyeMarkTool.Iris).Contains("points don't fit a circle yet"),
              "the status says \"points don't fit a circle yet\" for them");

        // the outline: inside and outside
        var outline = new List<double[]> { new[] { 50.0, 90.0 }, new[] { 100.0, 60.0 }, new[] { 150.0, 90.0 }, new[] { 100.0, 115.0 } };
        Check(EyeShapes.Inside(outline, 100, 90) && !EyeShapes.Inside(outline, 100, 50) && !EyeShapes.Inside(outline, 100, 120) && !EyeShapes.Inside(outline.Take(2).ToList(), 100, 90),
              "the eye outline: a point in the opening is inside, above the upper lid or below the lower lid outside");
    }

    // ------------------------------------------------------------------ the frames to mark

    /// <summary>A recording in the app's format from the given rows; each frame's JPEG made by <paramref name="jpeg"/>.</summary>
    static void WriteRecording(string dir, string[] header, List<string[]> rows, Func<string[], byte[]> jpeg)
    {
        Directory.CreateDirectory(dir);
        int cEye = Array.IndexOf(header, "eye"), cOff = Array.IndexOf(header, "byte_offset"), cLen = Array.IndexOf(header, "byte_len");
        var sb = new StringBuilder(string.Join(",", header) + "\r\n");
        long[] off = new long[2];
        using (var l = File.Create(Path.Combine(dir, "left.bin")))
        using (var r = File.Create(Path.Combine(dir, "right.bin")))
            foreach (var row in rows)
            {
                var b = jpeg(row);
                int e = row[cEye] == "left" ? 0 : 1;
                (e == 0 ? l : r).Write(b, 0, b.Length);
                row[cOff] = off[e].ToString(CultureInfo.InvariantCulture); row[cLen] = b.Length.ToString(CultureInfo.InvariantCulture);
                off[e] += b.Length;
                sb.Append(string.Join(",", row)).Append("\r\n");
            }
        File.WriteAllText(Path.Combine(dir, "labels.csv"), sb.ToString());
        File.WriteAllText(Path.Combine(dir, "meta.json"), "{\"ipd_mm\": 72, \"config\": {\"recorded_by\": \"DreamAirEye\"}}");
    }

    /// <summary>A grey 200×200 eye-like JPEG with a dark pupil at (x, y).</summary>
    static byte[] SyntheticEyeJpeg(int x, int y)
    {
        using (var bmp = new System.Drawing.Bitmap(200, 200))
        using (var g = System.Drawing.Graphics.FromImage(bmp))
        using (var ms = new MemoryStream())
        {
            g.Clear(System.Drawing.Color.FromArgb(130, 130, 130));
            using (var iris = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(95, 95, 95))) g.FillEllipse(iris, x - 22, y - 22, 44, 44);
            using (var pupil = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(25, 25, 25))) g.FillEllipse(pupil, x - 8, y - 8, 16, 16);
            bmp.Save(ms, ImageFormat.Jpeg);
            return ms.ToArray();
        }
    }

    static readonly string[] SynthHeader = { "frame_id", "eye", "byte_offset", "byte_len", "stream_seq", "t_session", "step_index", "kind", "phase", "settle", "target_yaw_deg", "target_pitch_deg" };

    /// <summary>A synthetic recording: (step, kind, phase, settle rows, rows after the settle) per prompt, both eyes per moment.</summary>
    static void SyntheticRecording(string dir, (int Step, string Kind, string Phase, int Settle, int After)[] steps)
    {
        var rows = new List<string[]>();
        long id = 0; double t = 0;
        foreach (var s in steps)
            for (int i = 0; i < s.Settle + s.After; i++, t += 0.1)
                foreach (var eye in new[] { "left", "right" })
                    rows.Add(new[] { (id++).ToString(CultureInfo.InvariantCulture), eye, "0", "0", (1000 + rows.Count / 2).ToString(CultureInfo.InvariantCulture), t.ToString("0.00000", CultureInfo.InvariantCulture),
                                     s.Step.ToString(CultureInfo.InvariantCulture), s.Kind, s.Phase, i < s.Settle ? "1" : "0", (5 * s.Step - 10).ToString(CultureInfo.InvariantCulture), "2.5" });
        WriteRecording(dir, SynthHeader, rows, r => SyntheticEyeJpeg(60 + (int)(long.Parse(r[0]) % 40), 70 + (int)(long.Parse(r[0]) % 30)));
    }

    static string CachedRecording => Path.Combine(Path.GetTempPath(), "dae-eye-acc", "sessions_dae", "2026-12-12_05-55-20");

    /// <summary>
    /// A small copy of a real recording (the cached rebuild of the user's 2026-12-12_05-55-20, every third moment of its first three grid
    /// dots, its pursuit, wink and closed prompts and a squint) in <paramref name="dir"/>; false when the cache isn't there.
    /// </summary>
    static bool CopyRealFixture(string dir)
    {
        if (!File.Exists(Path.Combine(CachedRecording, "labels.csv"))) return false;
        var lines = File.ReadAllLines(Path.Combine(CachedRecording, "labels.csv"));
        var header = lines[0].Split(',');
        int cStep = Array.IndexOf(header, "step_index"), cPhase = Array.IndexOf(header, "phase"), cEye = Array.IndexOf(header, "eye"), cOff = Array.IndexOf(header, "byte_offset"), cLen = Array.IndexOf(header, "byte_len");
        var rows = lines.Skip(1).Select(x => x.Split(',')).ToList();
        var grid = rows.Where(r => r[cPhase] == "grid").Select(r => r[cStep]).Distinct().Take(3);
        var others = new[] { "pursuit", "wink_left", "closed", "squint" }.Select(p => rows.FirstOrDefault(r => r[cPhase] == p)?[cStep]).Where(s => s != null);
        var keep = new HashSet<string>(grid.Concat(others));
        var chosen = new List<string[]>();
        var within = new Dictionary<string, int>();
        foreach (var r in rows)
        {
            if (!keep.Contains(r[cStep])) continue;
            within.TryGetValue(r[cStep], out int n); within[r[cStep]] = n + 1;
            if (n / 2 % 3 == 0) chosen.Add(r);
        }
        using (var fl = new FileStream(Path.Combine(CachedRecording, "left.bin"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (var fr = new FileStream(Path.Combine(CachedRecording, "right.bin"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            var bytes = chosen.Select(r => ReadAt(r[cEye] == "left" ? fl : fr, long.Parse(r[cOff], CultureInfo.InvariantCulture), int.Parse(r[cLen], CultureInfo.InvariantCulture))).ToList();
            int k = 0;
            WriteRecording(dir, header, chosen, _ => bytes[k++]);
        }
        return true;
    }

    static void PupilFramePicker()
    {
        // exact: a synthetic recording
        string dir = Path.Combine(sandbox, "pupil-picker", "synthetic");
        SyntheticRecording(dir, new[] { (1, "fixation", "grid", 2, 5), (2, "fixation", "grid_check", 3, 4), (3, "eyelid", "squint", 2, 6), (4, "pursuit", "pursuit", 1, 10),
                                        (5, "eyelid", "wink_left", 2, 6), (6, "eyelid", "closed", 2, 2), (7, "fixation", "grid", 3, 0), (8, "fixation", "grid_edge", 0, 1),
                                        (9, "eyelid", "look_up_open", 2, 3) });
        var rows = EyeSessionFiles.ReadLabels(dir);
        var items = EyeMarkPicker.Pick(rows);
        List<EyeSessionFrame> After(int step, int eye) => rows.Where(r => r.StepIndex == step && r.Eye == eye && !r.Settle).OrderBy(r => r.T).ToList();
        bool fixOk = new[] { 1, 2, 8, 9 }.All(step => Enumerable.Range(0, 2).All(eye =>
        {
            var mine = items.Where(i => i.Frame.StepIndex == step && i.Frame.Eye == eye).ToList();
            var after = After(step, eye);
            return mine.Count == 1 && mine[0].Kind == EyeMarkKind.Fixation && mine[0].Frame == after[after.Count / 2];
        }));
        var pursuitL = items.Where(i => i.Frame.StepIndex == 4 && i.Frame.Eye == 0).Select(i => i.Frame).ToList();
        var pAfter = After(4, 0);
        bool extrasOk = pursuitL.SequenceEqual(new[] { pAfter[0], pAfter[5] }) && items.Count(i => i.Frame.StepIndex == 5) == 6 && items.Count(i => i.Frame.StepIndex == 6) == 4
                        && items.Where(i => i.Frame.StepIndex == 5).All(i => i.Kind == EyeMarkKind.Wink) && items.Where(i => i.Frame.StepIndex == 6).All(i => i.Kind == EyeMarkKind.Closed);
        Check(rows.Count == 2 * (7 + 7 + 8 + 11 + 8 + 4 + 3 + 1 + 5) && fixOk && extrasOk && items.All(i => !i.Frame.Settle) && !items.Any(i => i.Frame.StepIndex == 3 || i.Frame.StepIndex == 7)
              && items.Count == 8 + 4 + 6 + 4,
              "synthetic recording: one frame per fixation prompt and eye, the middle of the time after the settle (grid, grid_check, grid_edge, look_up_open); a pursuit's frames "
              + EyeMarkPicker.PursuitEveryS + " s apart from the end of its settle; 3 per eye spread over a wink, all of a short closed prompt; never a settle frame; "
              + "squint and a dot with only settle frames left out (" + items.Count + " frames)");
        Check(items.Select(i => (i.Frame.StepIndex, i.Frame.Eye)).SequenceEqual(items.Select(i => (i.Frame.StepIndex, i.Frame.Eye)).OrderBy(x => x.StepIndex).ThenBy(x => x.Eye)),
              "recording order: by prompt, the left eye's frames first");

        // a small real fixture (the cached rebuild of the user's recording)
        string real = Path.Combine(sandbox, "pupil-picker", "real");
        if (!CopyRealFixture(real)) { Console.WriteLine("  SKIP real fixture: no cached recording at " + CachedRecording); return; }
        var rr = EyeSessionFiles.ReadLabels(real);
        var ri = EyeMarkPicker.Pick(rr);
        var fixSteps = rr.Where(r => r.Phase == "grid").Select(r => r.StepIndex).Distinct().ToList();
        bool perStep = fixSteps.All(step => Enumerable.Range(0, 2).All(eye =>
        {
            var after = rr.Where(r => r.StepIndex == step && r.Eye == eye && !r.Settle).OrderBy(r => r.T).ToList();
            var mine = ri.Where(i => i.Frame.StepIndex == step && i.Frame.Eye == eye).ToList();
            return after.Count > 0 && mine.Count == 1 && mine[0].Frame == after[after.Count / 2];
        }));
        using (var img = new EyeSessionImages(real))
        {
            var decoded = ri.Select(i => img.Gray(i.Frame)).ToList();
            Check(fixSteps.Count == 3 && perStep && ri.All(i => !i.Frame.Settle) && ri.Count(i => i.Kind != EyeMarkKind.Pursuit) == 3 * 2 + 2 * 2 * 3 && PursuitSpaced(ri, rr)
                  && !ri.Any(i => i.Frame.Phase == "squint") && decoded.All(g => g != null && g.Width == 200 && g.Height == 200),
                  "the user's recording (a small copy of 2026-12-12_05-55-20, rebuilt with every prompt called fixation): one frame per grid dot and eye after the settle, "
                  + "3 per eye of wink and closed, the pursuit's frames at most 1 s apart over all of it (" + ri.Count(i => i.Kind == EyeMarkKind.Pursuit) + "), no squint; every frame decodes ("
                  + ri.Count + " frames, 200 × 200)");
        }
        // the whole cached recording: 35 grid and 9 check dots and the two look prompts, both eyes; the pursuit covered for the trainer
        var allRows = EyeSessionFiles.ReadLabels(CachedRecording);
        var all = EyeMarkPicker.Pick(allRows);
        int fix = all.Count(i => i.Kind == EyeMarkKind.Fixation);
        Check(fix == 2 * (35 + 9 + 2) && all.All(i => !i.Frame.Settle) && PursuitSpaced(all, allRows),
              "the whole recording: " + fix + " fixation frames ((35 + 9 dots + look up + look down) × 2 eyes), " + all.Count(i => i.Kind == EyeMarkKind.Pursuit)
              + " pursuit frames at most 1 s apart, " + all.Count + " frames in all, none from a settle");
    }

    /// <summary>
    /// Each pursuit's picked frames per eye start at its first frame after the settle, follow each other at most 1 s apart (the
    /// trainer's PURSUIT_GAP_S) and reach within 1 s of its last frame.
    /// </summary>
    static bool PursuitSpaced(List<EyeMarkItem> items, List<EyeSessionFrame> rows)
    {
        var groups = items.Where(i => i.Kind == EyeMarkKind.Pursuit).GroupBy(i => (i.Frame.StepIndex, i.Frame.Eye)).ToList();
        return groups.Count > 0 && groups.All(g =>
        {
            var t = g.Select(i => i.Frame.T).OrderBy(x => x).ToList();
            var after = rows.Where(r => r.StepIndex == g.Key.StepIndex && r.Eye == g.Key.Eye && !r.Settle).Select(r => r.T).ToList();
            return t[0] == after.Min() && after.Max() - t[t.Count - 1] <= 1.0 && t.Zip(t.Skip(1), (a, b) => b - a).All(d => d > 0 && d <= 1.0);
        });
    }

    // ------------------------------------------------------------------ Hardest first

    /// <summary>A model whose answer for a frame is set by the test (thread-safe: no state but the call count).</summary>
    sealed class FakeMarkModel : IEyeModel
    {
        public bool Ready => true;
        public int Size => Input.Size;
        public EyeInputSpec Input { get; set; } = EyeInputSpec.WholeFrame();
        public float GazeScaleDeg => 20;
        public double GazeErrDeg => 2;
        public Func<GrayFrame, int, EyeRaw> Answer = (g, e) => new EyeRaw { Present = true };
        public int Calls;
        public EyeRaw[] Predict(GrayFrame left, GrayFrame right, EyeSlipOffset offsetL = default, EyeSlipOffset offsetR = default)
        {
            Interlocked.Increment(ref Calls);
            var o = new EyeRaw[2];
            if (left != null) o[0] = Answer(left, 0);
            if (right != null) o[1] = Answer(right, 1);
            return o;
        }
    }

    static void PupilHardestFirst()
    {
        // per frame: (kind, target yaw, model yaw or NaN for no eye, log variance)
        var spec = new[]
        {
            ("A", EyeMarkKind.Fixation, 0.0, 1.0, -5f), ("B", EyeMarkKind.Fixation, 10.0, 10.0, -1f), ("C", EyeMarkKind.Fixation, 0.0, 8.0, -4f),
            ("D", EyeMarkKind.Wink, 0.0, 30.0, -3f), ("E", EyeMarkKind.Fixation, 0.0, double.NaN, 0f), ("F", EyeMarkKind.Pursuit, 5.0, 8.0, -6f),
        };
        var items = spec.Select((s, i) => new EyeMarkItem { Kind = s.Item2, Frame = new EyeSessionFrame { FrameId = i, Eye = i % 2, TargetYaw = s.Item3, TargetPitch = 0 } }).ToList();
        var model = new FakeMarkModel
        {
            Answer = (g, e) => { var s = spec[g.Pixels[0]]; return double.IsNaN(s.Item4) ? default : new EyeRaw { Present = true, YawDeg = (float)s.Item4, PitchDeg = 0, LogVar = s.Item5 }; },
        };
        int progress = 0;
        var order = EyeMarkPicker.HardestFirst(items, f => new GrayFrame(1, 1, new[] { (byte)f.FrameId }), model, default, n => progress = n);
        string names = string.Concat(order.Select(i => spec[i.Frame.FrameId].Item1));
        Check(names == "ECBDFA" && progress == 6 && model.Calls == 6 && order[0].Hardness == 2 && Math.Abs(items[2].GazeErrDeg - 8) < 1e-9 && double.IsNaN(items[3].GazeErrDeg)
              && Math.Abs(items[0].Hardness - 1 / 3.0) < 1e-9,
              "Hardest first with a fake model: no eye seen first, then the higher of each frame's rank in log variance and in error against the dot (a wink by its log variance only), "
              + "ties by the larger error: " + names);
        var cts = new CancellationTokenSource(); cts.Cancel();
        bool cancelled = false;
        try { EyeMarkPicker.HardestFirst(items, f => new GrayFrame(1, 1, new[] { (byte)f.FrameId }), model, cts.Token); } catch (OperationCanceledException) { cancelled = true; }
        Check(cancelled, "Hardest first stops when cancelled (another recording or the switch off)");
    }

    // ------------------------------------------------------------------ the v3.1 pupil output

    static EyeInputSpec V31Spec(Dictionary<string, object> vectorsMeta)
    {
        var meta = JsonDict(V3MetaJson(2.0));
        foreach (var k in new[] { "input_size", "right_eye_mirrored", "crop", "crop_frame", "crop_px", "pupil_output", "outputs" }) if (vectorsMeta.ContainsKey(k)) meta[k] = vectorsMeta[k];
        return EyeInputSpec.FromMeta(meta, out _);
    }

    static void PupilModelOutput()
    {
        // the contract's v3.1 vectors (PupilTrainer's make_vectors31.py): the network's (u, v, logit) to camera pixels, both eyes, both crop paths
        var vec = JsonDict(File.ReadAllText(Path.Combine(PupilModelDir, "pupil_vectors.json")));
        var spec = V31Spec((Dictionary<string, object>)vec["meta"]);
        int ok = 0, n = 0; double worst = 0, worstVis = 0;
        foreach (Dictionary<string, object> c in (object[])vec["cases"])
        {
            n++;
            bool right = (string)c["eye"] == "right";
            var frame = (object[])c["frame"]; var o = (object[])c["output"]; var cam = (object[])c["camera"]; var used = (object[])c["crop_px_used"];
            int w = (int)GD(frame[0]), h = (int)GD(frame[1]);
            // through EyeModel's output mapping (the right eye's u mirrored back), then the crop
            var outputs = new float[8][];
            outputs[0] = new float[2]; outputs[1] = new float[2]; for (int k = 2; k < 7; k++) outputs[k] = new float[1];
            outputs[7] = new[] { (float)GD(o[0]), (float)GD(o[1]), (float)GD(o[2]) };
            var raw = EyeModel.FromOutputs(outputs, 0, right, 20f, 7, spec.MirrorRight);
            spec.InputToCamera(right, raw.PupilU, raw.PupilV, w, h, out double x, out double y);
            spec.ModelToCamera(right, (float)GD(o[0]), (float)GD(o[1]), w, h, out double x2, out double y2);
            spec.CropRect(right, w, h, out int cx, out int cy, out int cw, out int ch);
            double err = Math.Max(Math.Max(Math.Abs(x - GD(cam[0])), Math.Abs(y - GD(cam[1]))), Math.Max(Math.Abs(x2 - GD(cam[0])), Math.Abs(y2 - GD(cam[1]))));
            double errVis = Math.Abs(raw.PupilVisible - GD(c["visible"]));
            worst = Math.Max(worst, err); worstVis = Math.Max(worstVis, errVis);
            bool crop = cx == (int)GD(used[0]) && cy == (int)GD(used[1]) && cw == (int)GD(used[2]) && ch == (int)GD(used[3]);
            spec.CameraToInput(right, x, y, w, h, out double u, out double v);
            if (raw.HasPupil && err < 1e-4 && errVis < 1e-6 && crop && Math.Abs(u - raw.PupilU) < 1e-6 && Math.Abs(v - raw.PupilV) < 1e-6) ok++;
        }
        Check(spec != null && n >= 20 && ok == n, "the contract's v3.1 vectors: " + ok + " of " + n + " cases map the network's pupil to the expected camera pixels (left and right, the right eye's mirror undone, "
              + "200 × 200 via crop_px and 321 × 240 via the rounded rectangle, u and v at 0, 1 and just outside), visibility the logit's sigmoid; worst " + worst.ToString("g3", CultureInfo.InvariantCulture) + " px");
        var noPupil = EyeModel.FromOutputs(new[] { new[] { .1f, .1f }, new[] { 0f, 0f }, new[] { 1f }, new[] { 0f }, new[] { 0f } }, 0, true, 20f, -1, true);
        Check(noPupil.Present && !noPupil.HasPupil && EyeInputSpec.FromMeta(JsonDict(V3MetaJson(2.0).Replace("\"version\": 3", "\"version\": 3.1")), out _) != null,
              "a model without the output: no pupil, the rest as before; a meta saying version 3.1 is read as v3");

        // a tiny ONNX model with the output (eye-pupil-model\make.py) through EyeModel and ONNX Runtime
        string dir = Path.Combine(sandbox, "eye-models", "pupil-v31");
        Directory.CreateDirectory(dir);
        File.Copy(Path.Combine(PupilModelDir, "model.onnx"), Path.Combine(dir, "model.onnx"), true);
        string metaJson = V3MetaJson(2.0);
        File.WriteAllText(Path.Combine(dir, "model_meta.json"), metaJson.Substring(0, metaJson.Length - 1) + ", \"pupil_output\": true}");
        var g = new GrayFrame(200, 200, Enumerable.Range(0, 200 * 200).Select(i => (byte)(i * 31 % 251)).ToArray());
        using (var m = new EyeModel(dir, "cpu", 1, runtimeRoot: EyeInRuntimeRoot))
        {
            var r = m.Predict(g, g);
            m.Input.InputToCamera(false, r[0].PupilU, r[0].PupilV, 200, 200, out double lx, out double ly);
            m.Input.InputToCamera(true, r[1].PupilU, r[1].PupilV, 200, 200, out double rx, out double ry);
            Check(m.Ready && m.HasPupilOutput && r[0].HasPupil && r[1].HasPupil && Math.Abs(r[0].PupilU - .3) < 1e-5 && Math.Abs(r[0].PupilV - .4) < 1e-5 && Math.Abs(r[0].PupilVisible - 1 / (1 + Math.Exp(-2))) < 1e-5
                  && Math.Abs(r[1].PupilU - .3) < 1e-5 && Math.Abs(r[1].PupilV - .5) < 1e-5 && Math.Abs(r[1].PupilVisible - 1 / (1 + Math.Exp(2))) < 1e-5
                  && Math.Abs(lx - 40.8) < 1e-3 && Math.Abs(ly - 54.4) < 1e-3 && Math.Abs(rx - 104.8) < 1e-3 && Math.Abs(ry - 68) < 1e-3 && Math.Abs(r[1].YawDeg + 6) < 1e-4,
                  "a v3.1 ONNX model in EyeModel: the output named pupil found; left (0.30, 0.40) at camera (" + F2(lx) + ", " + F2(ly) + "); the right eye's (0.70, 0.50) as the network sees it, "
                  + "unmirrored to 0.30 at camera (" + F2(rx) + ", " + F2(ry) + "); visibility the logit's sigmoid"
                  + (m.Ready && r[0].HasPupil ? "" : " [ready " + m.Ready + ", output " + m.HasPupilOutput + ", present " + r[0].Present + ", " + m.LastError + "]"));
            var hint = EyeMarkHints.Model(g, true, m);
            Check(hint.Has && Math.Abs(hint.X - 104.8) < 1e-3 && Math.Abs(hint.Y - 68) < 1e-3 && hint.Confidence < .5, "the marking window's model hint: the right eye's pupil in camera pixels, its visibility");
        }
        string old = Path.Combine(sandbox, "eye-models", "pupil-none");
        Directory.CreateDirectory(old);
        V3ModelInto("tiny_a", old, V3MetaJson(2.0), new DateTime(2026, 12, 12, 0, 0, 0, DateTimeKind.Utc));
        using (var m = new EyeModel(old, "cpu", 1, runtimeRoot: EyeInRuntimeRoot))
        {
            var r = m.Predict(g, g);
            Check(m.Ready && !m.HasPupilOutput && r[0].Present && !r[0].HasPupil && !EyeMarkHints.Model(g, false, m).Has, "a v3 model without the output keeps working: no pupil, no model hint");
        }
    }

    // ------------------------------------------------------------------ the marking window

    static void Pump() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

    /// <summary>The window's content laid out at a size (the window itself is not shown).</summary>
    static Border HostWindowContent(Window w, double width, double height)
    {
        var root = (FrameworkElement)w.Content;
        w.Content = null;
        var host = new Border { Width = width, Height = height, Background = (Brush)Application.Current.FindResource("B.Window"), Child = root, UseLayoutRounding = true };
        TextElement.SetFontFamily(host, (FontFamily)Application.Current.FindResource("F.Text"));
        TextElement.SetForeground(host, (Brush)Application.Current.FindResource("B.Text"));
        Lay(host);
        return host;
    }

    static void Lay(FrameworkElement host)
    {
        host.Measure(new Size(host.Width, host.Height)); host.Arrange(new Rect(0, 0, host.Width, host.Height)); host.UpdateLayout();
        Pump(); host.UpdateLayout();
    }

    static IEnumerable<T> Named<T>(DependencyObject root, string name) where T : FrameworkElement =>
        Visuals(root).OfType<T>().Where(e => AutomationProperties.GetName(e) == name);

    static void PupilMarkerWindowChecks()
    {
        EnsureWpfApp();
        // two recordings: the newest a small copy of the user's (or synthetic), an older synthetic one
        string sessions = Path.Combine(sandbox, "pupil-marker", "sessions");
        string newest = Path.Combine(sessions, "2026-12-12_05-55-20"), older = Path.Combine(sessions, "2026-12-11_10-00-00");
        bool real = CopyRealFixture(newest);
        if (!real) SyntheticRecording(newest, new[] { (1, "fixation", "grid", 2, 6), (2, "fixation", "grid", 2, 6), (3, "fixation", "grid", 2, 6), (4, "pursuit", "pursuit", 1, 9), (5, "eyelid", "wink_left", 1, 6), (6, "eyelid", "closed", 1, 6) });
        SyntheticRecording(older, new[] { (1, "fixation", "grid", 1, 3) });
        var filesBefore = Hashes(newest);

        var model = new FakeMarkModel
        {
            Input = EyeInputSpec.FromMeta(JsonDict(V3MetaJson(2.0)), out _),
            Answer = (g, e) => new EyeRaw { Present = true, LogVar = g.Pixels[g.Pixels.Length / 2] / 50f, HasPupil = true, PupilU = .45f, PupilV = .5f, PupilVisible = .9f },
        };
        var w = new PupilMarkerWindow(sessions, null, () => model);
        w.ModelLoading.Wait();
        Pump();
        var host = HostWindowContent(w, 1040, 800);
        var s = w.Session;
        var box = (ComboBox)w.FindName("SessionBox");
        Check(s != null && s.Folder == newest && box.SelectedIndex == 0 && box.Items.Count == 2 && s.Items.Count > 0 && s.Index == 0 && ((TextBlock)w.FindName("ProgressText")).Text == "0 of " + s.Items.Count + " marked",
              "opens the newest recording (" + Path.GetFileName(s?.Folder) + ", " + (real ? "a copy of the user's" : "synthetic") + "), at its first frame, \"0 of " + s?.Items.Count + " marked\"");
        Check(w.ModelHint.Has && w.FinderHint.Has, "hints shown: the image finder's guess and the model's pupil (" + ((TextBlock)w.FindName("HintText")).Text + ")");

        // the viewport alone: fitted, centred, zoom about the cursor, round trips
        var vp = new PupilMarkerViewport();
        vp.SetView(600, 400); vp.SetImage(200, 200);
        var o0 = vp.ToImage(new Point(100, 0));
        var at = new Point(250, 130); var under = vp.ToImage(at);
        vp.ZoomAt(at, 3); vp.PanBy(-40, 25);
        var under2 = vp.ToImage(new Point(at.X - 40, at.Y + 25));
        var rt = vp.ToImage(vp.ToScreen(new Point(123.4, 56.7)));
        vp.ZoomAt(at, 100);
        Check(o0.X == 0 && o0.Y == 0 && (under2 - under).Length < 1e-9 && (rt - new Point(123.4, 56.7)).Length < 1e-9 && vp.Zoom == PupilMarkerViewport.MaxZoom,
              "viewport: fitted and centred (600 × 400 view, 200 × 200 image at 2×), zooming keeps the point under the cursor, moving moves it with the image, screen ↔ image round trips, zoom capped at 16×");

        // a right-eye frame: shown unmirrored; a click after zooming and moving lands on the camera pixel under it
        int ri = s.Items.ToList().FindIndex(i => i.Frame.Eye == 1);
        s.Go(ri);
        var canvas = (PupilMarkerCanvas)w.FindName("MarkCanvas");
        byte[] jpegR; using (var img = new EyeSessionImages(newest)) jpegR = img.Jpeg(s.Current.Frame);
        var gray = EyePreprocess.Decode(jpegR);
        var shownPx = new byte[gray.Width * gray.Height];
        canvas.Image.CopyPixels(shownPx, gray.Width, 0);
        w.ZoomAt(new Point(300, 200), 2.5); w.PanBy(-37, 21);
        var target = new Point(150.25, 80.75);
        var screen = w.Viewport.ToScreen(target);
        w.PressAt(screen); w.ReleaseAt(screen);
        var m1 = EyeManualLabels.Load(newest).Get(s.Current.Frame.FrameId, "right");
        Check(shownPx.SequenceEqual(gray.Pixels) && m1 != null && m1.State == EyeManualMark.Visible && Math.Abs(m1.Pupil[0] - 150.25) < .006 && Math.Abs(m1.Pupil[1] - 80.75) < .006 && m1.IrisR == null,
              "right eye, zoomed 2.5× and moved: the image is the camera frame unmirrored, and a click at camera pixel (150.25, 80.75) is saved as (" + F2(m1?.Pupil[0] ?? -1) + ", " + F2(m1?.Pupil[1] ?? -1) + ")");
        // the pupil picked up and dragged: moved in camera pixels, whatever the zoom, one undo step
        var from = w.Viewport.ToScreen(new Point(150.25, 80.75));
        w.PressAt(new Point(from.X + 3, from.Y - 2)); w.DragTo(new Point(from.X + 15, from.Y + 20)); w.ReleaseAt(new Point(from.X + 30, from.Y + 40));
        var m2 = EyeManualLabels.Load(newest).Get(s.Current.Frame.FrameId, "right");
        double ex = 150.25 + 30 / w.Viewport.Scale, ey = 80.75 + 40 / w.Viewport.Scale;
        Check(Math.Abs(m2.Pupil[0] - ex) < .006 && Math.Abs(m2.Pupil[1] - ey) < .006 && s.Undo() && Math.Abs(s.CurrentMark.Pupil[0] - 150.25) < 1e-9 && s.CanUndo,
              "a press within 8 px of the pupil picks it up: dragged 30, 40 screen px it moves " + F2(30 / w.Viewport.Scale) + ", " + F2(40 / w.Viewport.Scale)
              + " camera px; one undo puts it back");
        w.HandleKey(Key.D0);
        Check(w.Viewport.Zoom == 1 && w.Viewport.PanX == 0, "0 shows the whole image again");

        // keys
        s.Go(0);
        var f0 = s.Items[0].Frame; var f1 = s.Items[1].Frame; var f2 = s.Items[2].Frame; var f3 = s.Items[3].Frame;
        string before1 = s.MarkOf(s.Items[1])?.State; // the right-eye frame marked above, when it is the second
        bool kc = w.HandleKey(Key.C), kn = w.HandleKey(Key.N);
        var afterCN = EyeManualLabels.Load(newest);
        bool cn = kc && kn && afterCN.Get(f0.FrameId, f0.EyeName)?.State == EyeManualMark.Closed && afterCN.Get(f1.FrameId, f1.EyeName)?.State == EyeManualMark.NotVisible && s.Index == 2;
        w.HandleKey(Key.S);
        bool skip = s.Index == 3 && s.MarkOf(s.Items[2]) == null;
        w.HandleKey(Key.Back);
        bool undo = s.Index == 1 && EyeManualLabels.Load(newest).Get(f1.FrameId, f1.EyeName)?.State == before1 && s.MarkOf(s.Items[0]) != null;
        w.HandleKey(Key.Right); bool right = s.Index == 2; w.HandleKey(Key.Enter); bool enter = s.Index == 3; w.HandleKey(Key.Left); bool left = s.Index == 2;
        w.HandleKey(Key.A);
        var acc = EyeManualLabels.Load(newest).Get(f2.FrameId, f2.EyeName);
        model.Input.ModelToCamera(f2.Eye == 1, f2.Eye == 1 ? 1 - .45 : .45, .5, 200, 200, out double hx, out double hy);
        bool accept = acc != null && acc.State == EyeManualMark.Visible && Math.Abs(acc.Pupil[0] - hx) < .006 && Math.Abs(acc.Pupil[1] - hy) < .006 && s.Index == 3;
        Check(cn && skip && undo && right && enter && left && accept,
              "keys: C closed and N not visible (each saved, then the next frame), S skips without a mark, Backspace takes back the last mark and shows its frame, → Enter ← move, "
              + "A takes the model's pupil (" + F2(hx) + ", " + F2(hy) + " in camera pixels) and moves on"
              + (cn && skip && undo && right && enter && left && accept ? "" : " [" + cn + skip + undo + right + enter + left + accept + " " + s.Index + " " + s.SaveError + "]"));
        // the shapes, on a later left-eye frame, zoomed in and moved
        var leftItems = s.Items.Select((it, i) => (it, i)).Where(x => x.it.Frame.Eye == 0 && x.i > 3).Select(x => x.i).ToList();
        int ia = leftItems[0], ib = leftItems[1];
        s.Go(ia);
        // centred on the frame's pupil (the 25 × 25 px patch darkest against the 49 × 49 px around it), so the render shows the shapes on an eye
        int iw = canvas.Image.PixelWidth, ih = canvas.Image.PixelHeight;
        var px = new byte[iw * ih];
        canvas.Image.CopyPixels(px, iw, 0);
        var sum = new long[(iw + 1) * (ih + 1)];
        for (int y = 0; y < ih; y++) for (int x = 0; x < iw; x++) sum[(y + 1) * (iw + 1) + x + 1] = px[y * iw + x] + sum[y * (iw + 1) + x + 1] + sum[(y + 1) * (iw + 1) + x] - sum[y * (iw + 1) + x];
        long Box(int x, int y, int r) => sum[(y + r + 1) * (iw + 1) + x + r + 1] - sum[(y - r) * (iw + 1) + x + r + 1] - sum[(y + r + 1) * (iw + 1) + x - r] + sum[(y - r) * (iw + 1) + x - r];
        var cen = new Point(iw / 2.0, ih / 2.0); double best = double.MaxValue;
        for (int y = 25; y < ih - 25; y++)
            for (int x = 25; x < iw - 25; x++)
            {
                long inner = Box(x, y, 12), outer = Box(x, y, 24);
                double score = inner / 625.0 - (outer - inner) / (2401.0 - 625.0);
                if (score < best) { best = score; cen = new Point(x, y); }
            }
        cen = new Point(Math.Max(70, Math.Min(iw - 70, cen.X)), Math.Max(40, Math.Min(ih - 20, cen.Y)));
        w.ZoomAt(w.Viewport.ToScreen(cen), 1.6); w.PanBy(12, -9);
        Point Scr(double x, double y) => w.Viewport.ToScreen(new Point(x, y));
        void Click(Point p) { w.PressAt(p); w.ReleaseAt(p); }
        string toolText() => ((TextBlock)w.FindName("ToolText")).Text;
        // iris: 6 clicks on the upper 120° of its edge (the lower lid hides the rest)
        bool toolI = w.HandleKey(Key.I) && w.Tool == EyeMarkTool.Iris && ((RadioButton)w.FindName("IrisTool")).IsChecked == true;
        var irisTruth = new EyeIrisFit { Cx = cen.X, Cy = cen.Y, Rx = 24, Ry = 24 };
        foreach (var q in IrisArc(irisTruth, 210, 330, 6)) Click(Scr(q[0], q[1]));
        var im = EyeManualLabels.Load(newest).Get(s.Current.Frame.FrameId, "left");
        string t6 = toolText();
        Check(toolI && im.IrisPoints.Count == 6 && im.Iris != null && IrisGap(irisTruth, im.Iris) < .5 && Math.Abs(im.IrisR.Value - 24) < .5 && t6.StartsWith("Iris: 6 points, click more around the edge"),
              "I, then 6 clicks on a 120° arc of the iris edge (zoomed 1.6×, moved): saved in camera pixels, the whole circle fitted within " + IrisGap(irisTruth, im.Iris ?? irisTruth).ToString("0.00", CultureInfo.InvariantCulture)
              + " px, iris_r " + F2(im.IrisR ?? 0) + "; \"" + t6 + "\"");
        // drag a point: picked up within 8 px, moved, the fit follows; Backspace takes the last point
        var p2 = im.IrisPoints[2];
        var at2 = Scr(p2[0], p2[1]);
        w.PressAt(new Point(at2.X + 5, at2.Y)); w.DragTo(new Point(at2.X + 5, at2.Y - 10)); w.ReleaseAt(new Point(at2.X + 5, at2.Y - 12));
        var dm = s.CurrentMark;
        bool dragOk = dm.IrisPoints.Count == 6 && Math.Abs(dm.IrisPoints[2][1] - (p2[1] - 12 / w.Viewport.Scale)) < 1e-6 && Math.Abs(dm.IrisPoints[2][0] - (p2[0] + 5 / w.Viewport.Scale)) < 1e-6
                      && Math.Abs(dm.Iris.Rx - im.Iris.Rx) > 0.05;
        w.HandleKey(Key.Back);
        bool backIris = s.CurrentMark.IrisPoints.Count == 5 && s.CurrentMark.Iris != null;
        Check(dragOk && backIris, "a press near an iris point drags it (" + F2(12 / w.Viewport.Scale) + " camera px up), the circle fitted again; Backspace removes the last iris point (5 left)");
        // lids: 8 clicks around the eye opening, along the upper lid and back along the lower lid; Enter closes it
        w.HandleKey(Key.L);
        var lidPts = new List<double[]>();
        for (int k = 0; k < 8; k++)
        {
            double t = Math.PI + k * 2 * Math.PI / 8, x = cen.X + 62 * Math.Cos(t), y = cen.Y + (Math.Sin(t) < 0 ? 36 * Math.Sin(t) : 14 * Math.Sin(t));
            lidPts.Add(new[] { x, y });
            Click(Scr(x, y));
        }
        string t8 = toolText();
        int idx = s.Index;
        bool enterClose = w.HandleKey(Key.Enter) && s.Index == idx && s.CurrentMark.OutlineClosed && s.CurrentMark.Outline.Count == 8;
        string tClosed = toolText();
        Click(Scr(cen.X, cen.Y + 4)); // a click inside a closed outline adds nothing
        bool noAdd = s.CurrentMark.Outline.Count == 8;
        Check(w.Tool == EyeMarkTool.Lids && t8.StartsWith("Lids: 8 points, click the next one") && enterClose && tClosed == "Lids: outline closed, 8 points. Drag points to adjust, Delete to start again." && noAdd,
              "L, then 8 clicks around the opening: \"" + t8 + "\"; Enter closes the outline (same frame): \"" + tClosed + "\"; a click then adds no point");
        w.HandleKey(Key.Back);
        bool reopened = !s.CurrentMark.OutlineClosed && s.CurrentMark.Outline.Count == 7;
        Click(Scr(lidPts[0][0] + 1, lidPts[0][1] - 1));
        bool firstClose = s.CurrentMark.OutlineClosed && s.CurrentMark.Outline.Count == 7 && Math.Abs(s.CurrentMark.Outline[0][0] - lidPts[0][0]) < 1e-9;
        Check(reopened && firstClose, "Backspace removes the outline's last point and opens it; a click on its first point closes it again (the point stays where it was)");
        // Delete clears only the tool's shape; Backspace with nothing left of the tool falls back to undo
        w.HandleKey(Key.I);
        bool del = w.HandleKey(Key.Delete) && s.CurrentMark.IrisPoints.Count == 0 && s.CurrentMark.Iris == null && s.CurrentMark.IrisR == null && s.CurrentMark.OutlineClosed;
        w.HandleKey(Key.Back);
        bool undoDel = s.CurrentMark.IrisPoints.Count == 5 && s.CurrentMark.Iris != null && s.Index == ia;
        w.HandleKey(Key.P);
        bool noPupil = !s.ClearShape(EyeMarkTool.Pupil);
        var saved = EyeManualLabels.Load(newest).Get(s.Current.Frame.FrameId, "left");
        Check(del && undoDel && noPupil && saved.IrisPoints.Count == 5 && saved.OutlineClosed && saved.Outline.Count == 7 && !saved.Done,
              "Delete clears the iris only (the outline stays); Backspace with no iris point left undoes the Delete; the shapes are saved as they are made (the frame not counted as marked without a pupil)");
        // K copies the iris and the outline to the next frame of the same eye
        s.Go(ib);
        bool kOk = w.HandleKey(Key.K);
        var cm = s.CurrentMark;
        Check(kOk && cm != null && cm.IrisPoints.Count == 5 && cm.Iris != null && IrisGap(saved.Iris, cm.Iris) < .02 && cm.OutlineClosed && cm.Outline.Count == 7 && cm.Pupil == null
              && cm.FrameId == s.Items[ib].Frame.FrameId && ((TextBlock)w.FindName("StatusText")).Visibility == Visibility.Collapsed,
              "K on the next left-eye frame copies the iris points (fitted again) and the closed outline; only dragging is left");
        w.HandleKey(Key.L); w.HandleKey(Key.Delete);
        Check(s.CurrentMark.Outline.Count == 0 && s.CurrentMark.IrisPoints.Count == 5, "Delete with Lids clears the outline, the iris stays");
        // render the shapes on frame A
        s.Go(ia); w.HandleKey(Key.I);
        Lay(host);
        var shapesBmp = new RenderTargetBitmap(1040, 800, 96, 96, PixelFormats.Pbgra32);
        shapesBmp.Render(host);
        string keepShapes = Path.Combine(Path.GetTempPath(), "dae-pupil-marker", "shapes.png");
        SavePng(shapesBmp, keepShapes);
        int purple = CountNear(shapesBmp, 0xBB, 0x86, 0xFC), yellow = CountNear(shapesBmp, 0xFF, 0xEB, 0x3B);
        Check(purple > 100 && yellow > 100, "render: the iris fitted from a 120° arc drawn whole, dashed where the lower lid hides it, and the closed, shaded eye outline on a "
              + (real ? "recorded" : "synthetic") + " frame (" + purple + " iris px, " + yellow + " outline px): " + keepShapes);
        w.Viewport.Reset();
        w.HandleKey(Key.P);
        bool h = w.HandleKey(Key.H) && ((TextBlock)w.FindName("HintText")).Text == "Hints off (H).";
        w.HandleKey(Key.H);
        Check(h && !w.HandleKey(Key.Q) && w.HandleKey(Key.Home), "H hides and shows the hints; other keys are left alone");

        // the recording's other files untouched; only labels_manual.json added
        var filesAfter = Hashes(newest);
        Check(filesBefore.All(kv => filesAfter.TryGetValue(kv.Key, out var v) && v == kv.Value) && filesAfter.Keys.Except(filesBefore.Keys).SequenceEqual(new[] { "\\" + EyeManualLabels.FileName }),
              "the recording's labels.csv, left.bin, right.bin and meta.json are untouched; labels_manual.json is the only file added");

        // Hardest first with the fake model: the window reorders, then opens the first unmarked frame
        ((CheckBox)w.FindName("HardestSwitch")).IsChecked = true;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while ((w.Ranking == null || !w.Ranking.IsCompleted) && sw.ElapsedMilliseconds < 10000) { Pump(); Thread.Sleep(10); }
        Pump();
        var hard = s.Items.Select(i => i.Hardness).ToList();
        Check(hard.All(x => !double.IsNaN(x)) && hard.Zip(hard.Skip(1), (a, b) => a >= b).All(x => x) && s.Current != null && s.CurrentMark?.Done != true,
              "Hardest first in the window: the frames ordered hardest first by the model, the first unmarked one shown");
        ((CheckBox)w.FindName("HardestSwitch")).IsChecked = false;
        Pump();

        // reopening: where the user left off, with the Train button's state on Done
        int marked = s.Marked;
        var items = s.Items.ToList();
        int last = items.FindLastIndex(i => s.MarkOf(i)?.Done == true);
        int expect = Enumerable.Range(last + 1, items.Count - last - 1).FirstOrDefault(i => s.MarkOf(items[i])?.Done != true);
        host.Child = null;
        w.Close();
        var rig = new EyeHostRig("pupil-marker-train") { TypeKey = "DreamAir" };
        var eyeHost = rig.Make();
        var w2 = new PupilMarkerWindow(sessions, eyeHost.Training, () => model);
        w2.ModelLoading.Wait(); Pump();
        var host2 = HostWindowContent(w2, 1040, 800);
        Check(w2.Session.Marked == marked && w2.Session.Index == expect, "reopened: " + marked + " marks read back, at the first unmarked frame after the last marked one (frame " + (expect + 1) + ")");
        var done = Named<Button>(host2, "Done marking").First();
        done.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Lay(host2);
        var doneText = ((TextBlock)w2.FindName("DoneText")).Text;
        var train = (Button)w2.FindName("TrainButton");
        Check(((FrameworkElement)w2.FindName("DoneBox")).Visibility == Visibility.Visible && doneText.Contains("Train again to use your marks.") && (string)train.Content == eyeHost.Training.TrainButtonText
              && train.IsEnabled == eyeHost.Training.CanTrain && ((TextBlock)w2.FindName("TrainState")).Text == eyeHost.Training.TrainText,
              "Done: \"" + doneText + "\" with the Train button's state (\"" + train.Content + "\", " + (train.IsEnabled ? "on" : "off") + ": " + ((TextBlock)w2.FindName("TrainState")).Text + ")");

        // the render
        string keep = Path.Combine(Path.GetTempPath(), "dae-pupil-marker");
        w2.Session.Go(w2.Session.Items.ToList().FindIndex(i => i.Frame.Eye == 0 && i.Kind == EyeMarkKind.Fixation));
        Lay(host2);
        var bmp = new RenderTargetBitmap(1040, 800, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(host2);
        SavePng(bmp, Path.Combine(keep, "window.png"));
        SavePng(bmp, Path.Combine(sandbox, "pupil-marker", "window.png"));
        int pink = CountNear(bmp, 0xF4, 0x8F, 0xB1) + CountNear(bmp, 0xAC, 0x65, 0x7D), grey = CountNear(bmp, 128, 128, 128);
        Check(new FileInfo(Path.Combine(keep, "window.png")).Length > 20000 && grey > 2000, "render with a cached recording frame (" + (real ? "the user's" : "synthetic") + "), hints and Done: "
              + Path.Combine(keep, "window.png") + " (" + grey + " image px, " + pink + " model-hint px)");

        // narrow: at its minimum width every control and value whole
        var root = (FrameworkElement)host2.Child;
        host2.Child = null;
        var bad = LaidOutWhole(root, 520);
        Check(bad.Count == 0, "the window at its minimum width (520 px): every control and value whole" + Listed(bad));
        w2.Close();
        eyeHost.Dispose();
    }

    // ------------------------------------------------------------------ the live view's model pupil

    static void EyeOverlayModelPupil()
    {
        var img = SrSynthFrame(112, 112, 3, 0.8);
        var with = EyeOverlayData.For(img, 112, new EyeRaw { Present = true, Open = 1, HasPupil = true, PupilU = .25f, PupilV = .6f, PupilVisible = .8f }, null);
        var outside = EyeOverlayData.For(img, 112, new EyeRaw { Present = true, Open = 1, HasPupil = true, PupilU = 1.05f, PupilV = -.02f, PupilVisible = .8f }, null);
        var without = EyeOverlayData.For(img, 112, new EyeRaw { Present = true, Open = 1 }, null);
        Check(with.HasModelPupil && with.ModelPupilX == 28 && Math.Abs(with.ModelPupilY - 67.2) < 1e-4 && outside.ModelPupilX == 112 && outside.ModelPupilY == 0 && !without.HasModelPupil,
              "the model's pupil on the displayed input: (0.25, 0.60) at (28, 67.2) of 112, kept inside the image; none without the output");

        EnsureWpfApp();
        string keep = Path.Combine(Path.GetTempPath(), "dae-eye-liveview");
        int Pink(bool pupil, out string caption)
        {
            var tap = new EyeLiveTap();
            var view = new EyeLiveView(() => tap, () => "Tracking", () => "", true);
            view.Refresh();
            var snap = LiveCnnSnapshot(1, new EyeGateCounters());
            if (pupil)
            {
                snap.RawL = new EyeRaw { Present = true, YawDeg = 20, PitchDeg = 10, Open = .9f, HasPupil = true, PupilU = .4f, PupilV = .45f, PupilVisible = .9f };
                snap.RawR = new EyeRaw { Present = true, YawDeg = 16, PitchDeg = 8, Open = .7f, HasPupil = true, PupilU = .6f, PupilV = .5f, PupilVisible = .9f };
            }
            if (tap.Due(EyeEngine.Now)) tap.Publish(snap);
            view.Refresh();
            // the overlays are computed on the thread pool; the first pass also loads the outline network
            var shown = (EyeOverlayLayer)view.FindName("LeftOverlay");
            for (int waited = 0; shown.Data == null && waited < 10000; waited += 20) PumpFor(20);
            var bmp = RenderLive(view, 555);
            if (pupil) SavePng(bmp, Path.Combine(keep, "liveview-model-pupil.png"));
            caption = ((TextBlock)view.FindName("OverlayText")).Text;
            bool noWorker = view.Worker == null;
            view.Stop();
            return noWorker ? CountNear(bmp, 0xF4, 0x8F, 0xB1) : -1;
        }
        OrtRuntime.Ensure(EyeInRuntimeRoot);
        int on = Pink(true, out string capOn), off = Pink(false, out string capOff);
        Check(on > 40 && off == 0 && capOn.Contains("Cross: the model's own pupil.") && !capOff.Contains("Cross") && !capOn.Contains("Heatmap"),
              "live view, overlays on, heatmap off: the model's pupil drawn as a cross with \"" + EyeOverlayLayer.ModelPupilLabel + "\" (" + on + " px) beside the image finder's circle, "
              + "said in the caption; nothing for a model without it; no heatmap worker; " + Path.Combine(keep, "liveview-model-pupil.png"));
    }
}
