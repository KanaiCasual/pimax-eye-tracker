using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using DreamAirEye.Eye;

// The presence detector (app/Eye/EyeSlip.cs EyePresence: nobody in front of the eye cameras, the headset off) on the user's
// hardest on-head frames (tests/private/presence_frames.json.gz, made by fixtures/make_presence_frames.py) and on empty views; in the
// engine (no gaze and both eyes absent in contract A, the engine still running); the put-on realign (EyeAutoAlign.Away, the slip
// follower's Reacquire); Recentre's countdown; the slip follower's line at 0 px.
static partial class Program
{
    const int PresW = 200, PresH = 200;

    static Dictionary<string, object> presenceDoc;

    static Dictionary<string, object> PresenceDoc()
    {
        if (presenceDoc != null) return presenceDoc;
        using (var f = new GZipStream(File.OpenRead(PrivateData("presence_frames.json.gz")), CompressionMode.Decompress))
        using (var r = new StreamReader(f, Encoding.UTF8))
            return presenceDoc = (Dictionary<string, object>)new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.DeserializeObject(r.ReadToEnd());
    }

    static byte[] PresenceRefPixels(string eye) => Convert.FromBase64String((string)((Dictionary<string, object>)PresenceDoc()["reference"])[eye]);

    /// <summary>The user's hardest on-head frames of one eye: (phase, 8-bit pixels).</summary>
    static List<(string Phase, byte[] Px)> PresenceFrames(string eye)
    {
        var list = new List<(string, byte[])>();
        foreach (Dictionary<string, object> f in (object[])PresenceDoc()["frames"])
            if ((string)f["eye"] == eye)
            {
                var g = EyePreprocess.Decode(Convert.FromBase64String((string)f["jpeg"]));
                if (g != null && g.Width == PresW && g.Height == PresH) list.Add(((string)f["phase"], g.Pixels));
            }
        return list;
    }

    static int PresenceNoise(int i, int k) => (int)(((((ulong)i * 2654435761UL + (ulong)k * 40503UL + 777UL) & 0xFFFFFFFFUL) >> 13) % 7) - 3;

    /// <summary>
    /// What a camera sees with nobody there: dark, with the LED glints the reference shows (camera-fixed) and noise; with
    /// <paramref name="housing"/> also the lens housing lit softly from the middle. A new noise pattern per <paramref name="k"/>.
    /// </summary>
    static byte[] PresenceEmpty(byte[] reference, int k, bool housing)
    {
        var o = new byte[PresW * PresH];
        for (int y = 0; y < PresH; y++)
            for (int x = 0; x < PresW; x++)
            {
                int i = y * PresW + x;
                double v = 8 + (housing ? 70 * Math.Exp(-((x - 100) * (x - 100) + (y - 100) * (y - 100)) / (2 * 60.0 * 60.0)) : 0) + PresenceNoise(i, k);
                if (reference[i] > EyeSlipReference.Sat) v = reference[i];
                o[i] = (byte)Math.Max(0, Math.Min(255, Math.Round(v)));
            }
        return o;
    }

    /// <summary>A lit, detailed view with nobody there (a room in daylight seen through the lenses): bright blocks, softened, noise.</summary>
    static byte[] PresenceRoom(int k)
    {
        var rnd = new Random(k);
        var v = new double[PresW * PresH];
        double bg = 60 + rnd.NextDouble() * 80;
        for (int i = 0; i < v.Length; i++) v[i] = bg;
        for (int b = 0, nb = 6 + rnd.Next(8); b < nb; b++)
        {
            int x0 = rnd.Next(PresW), y0 = rnd.Next(PresH), x1 = rnd.Next(PresW), y1 = rnd.Next(PresH);
            double level = rnd.NextDouble() * 255;
            for (int y = Math.Min(y0, y1); y <= Math.Max(y0, y1); y++)
                for (int x = Math.Min(x0, x1); x <= Math.Max(x0, x1); x++) v[y * PresW + x] = level;
        }
        var o = new byte[v.Length];
        for (int y = 0; y < PresH; y++)
            for (int x = 0; x < PresW; x++)
            {
                double s = 0; int n = 0; // a 5 x 5 box blur: out of focus
                for (int dy = -2; dy <= 2; dy++)
                    for (int dx = -2; dx <= 2; dx++)
                    {
                        int yy = y + dy, xx = x + dx;
                        if (yy < 0 || yy >= PresH || xx < 0 || xx >= PresW) continue;
                        s += v[yy * PresW + xx]; n++;
                    }
                int i = y * PresW + x;
                o[i] = (byte)Math.Max(0, Math.Min(255, Math.Round(s / n + PresenceNoise(i, k))));
            }
        return o;
    }

    static float[] PresenceFloats(byte[] px) { var f = new float[px.Length]; for (int i = 0; i < px.Length; i++) f[i] = px[i]; return f; }

    /// <summary>The installed model's input (its crop and size) as the recordings were made with: what the finders look at.</summary>
    static EyeInputSpec PresenceSpec() => EyeInputSpec.FromMeta((Dictionary<string, object>)PresenceDoc()["meta"], out _);

    /// <summary>The pupil or iris finder is confident on the model's input made from a camera picture.</summary>
    static bool PresenceFinds(EyeInputSpec spec, byte[] px, bool right)
    {
        var im = spec.Prep(new GrayFrame(PresW, PresH, px), right);
        var p = EyePupil.Find(im, spec.Size, spec.Size);
        return (p.HasValue && p.Value.Confident) || EyeIris.Find(im, spec.Size, spec.Size, p) is EyeIrisFix i && i.Confident;
    }

    static string P2(double v) => v.ToString("0.00", CultureInfo.InvariantCulture);

    static void EyePresenceScores()
    {
        foreach (var eye in new[] { "left", "right" })
        {
            var refPx = PresenceRefPixels(eye);
            var r = new EyeSlipReference(refPx, PresW, PresH);
            var frames = PresenceFrames(eye);
            var scores = frames.Select(f => (f.Phase, S: r.Score(PresenceFloats(f.Px)))).ToList();
            var worst = scores.OrderBy(s => s.S.Peak).First();
            string seen = string.Join(", ", scores.Select(s => s.Phase + " " + P2(s.S.Peak)));
            Check(frames.Count == 8 && scores.All(s => !EyePresence.Empty(s.S) && s.S.Peak > EyePresence.PeakNone + 0.12 && s.S.Bright > EyePresence.DimBelow + 0.1 && s.S.Grad > EyePresence.DimBelow + 0.1),
                  eye + " eye: the user's hardest on-head frames (closed, tightly closed, squint, winks, a blink, the far edge of the grid) all count as an eye, with margin: " + seen);
            var empty = new[] { (Name: "dark with the LED glints", Px: PresenceEmpty(refPx, 1, false)), (Name: "the lens housing lit", Px: PresenceEmpty(refPx, 2, true)) }
                .Select(e => (e.Name, S: r.Score(PresenceFloats(e.Px)))).ToList();
            Check(empty.All(e => EyePresence.Empty(e.S)),
                  eye + " eye: empty views count as nobody there: " + string.Join(", ", empty.Select(e => e.Name + " (match " + P2(e.S.Peak) + ", brightness " + P2(e.S.Bright) + ", detail " + P2(e.S.Grad) + ")"))
                  + "; the worst eye frame matched " + P2(worst.S.Peak) + " (" + worst.Phase + ")");
            // the finders: no pupil or iris in an empty view (through the model's crop and through the whole frame), as many noise patterns as a 10 s hold looks at
            var spec = PresenceSpec(); var whole = EyeInputSpec.WholeFrame(112);
            int falseFinds = 0;
            for (int k = 0; k < 50; k++)
            {
                var px = PresenceEmpty(refPx, 100 + k, k % 2 == 0);
                if (PresenceFinds(spec, px, eye == "right")) falseFinds++;
                if (PresenceFinds(whole, px, eye == "right")) falseFinds++;
            }
            Check(falseFinds == 0, eye + " eye: the pupil and iris finders see no eye in 50 empty views (model crop and whole frame): " + falseFinds + " found");
        }
    }

    static void EyePresenceHold()
    {
        var refPx = PresenceRefPixels("left");
        var r = new EyeSlipReference(refPx, PresW, PresH);
        var eyes = PresenceFrames("left").Select(f => f.Px).ToList();
        var closed = PresenceFrames("left").First(f => f.Phase == "closed_tight").Px;
        var d = new EyePresence { Reference = r };
        double t = 100;
        int k = 0;
        // feeds frames at 60 a second for a while: each from pick(k); false if the detector said absent on any of them
        bool Run(double secs, Func<int, byte[]> pick, Action<double> each = null)
        {
            bool always = true;
            for (double end = t + secs; t < end - 1e-9; t += 1 / 60.0)
            {
                d.Feed(pick(k++), PresW, PresH, t);
                always &= d.Present;
                each?.Invoke(t);
            }
            return always;
        }
        byte[] Empty(int i) => PresenceEmpty(refPx, i, i % 2 == 0);

        bool stayed = Run(6, i => eyes[(i / 6) % eyes.Count]);
        Check(stayed && d.Known && d.Present, "6 s of the user's closed, squinted, winking, blinking and far-sideways frames in turn: present all along");

        double t0 = t, gone = double.NaN;
        Run(1.5, Empty, now => { if (double.IsNaN(gone) && !d.Present) gone = now; });
        double after = gone - t0;
        Check(!d.Present && after >= EyePresence.OffS - 1e-9 && after <= EyePresence.OffS + 0.25,
              "an empty view: absent only after the " + EyePresence.OffS + " s hold (" + after.ToString("0.00", CultureInfo.InvariantCulture) + " s)");

        double t1 = t, back = double.NaN;
        Run(1, i => closed, now => { if (double.IsNaN(back) && d.Present) back = now; });
        double on = back - t1;
        Check(d.Present && on >= EyePresence.OnS - 1e-9 && on <= EyePresence.OnS + 0.25,
              "the eye back (shut tight): present again after " + on.ToString("0.00", CultureInfo.InvariantCulture) + " s (" + EyePresence.OnS + " s)");

        bool interrupted = Run(0.8, Empty) & Run(0.15, i => closed) & Run(0.8, Empty);
        Check(interrupted && d.Present, "an eye seen for a moment within an empty view starts the hold again: 0.8 s + 0.8 s of empty view is not absent");

        Run(0.5, i => closed);
        bool beforeGap = Run(0.8, Empty);
        t += 2; // no frames: the camera stalled
        bool afterGap = Run(0.6, Empty);
        Check(beforeGap && afterGap && d.Present, "frames missing for 2 s between two short empty runs: not joined into one, still present");
        Run(0.6, Empty);
        bool absent = !d.Present;
        t += 3;
        Run(1.0 / 60, Empty);
        Check(absent && !d.Present, "absent stays absent across 3 s without frames: missing frames say nothing either way");

        // a lit, detailed empty view (bright, no match, nothing found): absent too, but only after the long hold
        var spec = PresenceSpec();
        var room = Enumerable.Range(1, 40).Select(PresenceRoom).FirstOrDefault(px => !PresenceFinds(spec, px, false) && EyePresence.Empty(r.Score(PresenceFloats(px))) && !EyePresence.Dim(r.Score(PresenceFloats(px))));
        if (room == null) Check(false, "a lit, detailed empty view that matches nothing: none of 40 made");
        else
        {
            var rs = r.Score(PresenceFloats(room));
            Run(1, i => closed);
            double tr = t, lit = double.NaN;
            Run(6, i => room, now => { if (double.IsNaN(lit) && !d.Present) lit = now; });
            Check(!d.Present && lit - tr >= EyePresence.OffBrightS - 1e-9 && lit - tr <= EyePresence.OffBrightS + 0.25,
                  "a lit, detailed empty view (match " + P2(rs.Peak) + ", brightness " + P2(rs.Bright) + ", detail " + P2(rs.Grad) + "): absent after the " + EyePresence.OffBrightS + " s hold ("
                  + (lit - tr).ToString("0.00", CultureInfo.InvariantCulture) + " s), so a headset left facing a lit room still sleeps");
        }

        var none = new EyePresence();
        double tn = 0;
        bool always = true;
        for (int i = 0; i < 180; i++, tn += 1 / 60.0) { none.Feed(Empty(i), PresW, PresH, tn); always &= none.Present; }
        Check(always && !none.Known && double.IsNaN(none.Score.Peak), "without a reference of the user's eye nothing is known: always present, nothing scored");
    }

    /// <summary>
    /// Someone else in the headset: the right eye's detector (the user's right eye as reference) shown the user's LEFT camera pictures
    /// unmirrored through the left crop (an eye where an eye sits, but another eye's picture: it matches the reference only 0.09 to 0.27
    /// on the recordings, often under the low-match line). Open, the finders see it and it stays present; closed, nothing tells it from
    /// a lit empty view, but such a bright, detailed view goes absent only after the long hold (a blink or a squint never), and comes
    /// back once the eyes open.
    /// </summary>
    static void EyePresenceGuest()
    {
        var spec = PresenceSpec();
        var r = new EyeSlipReference(PresenceRefPixels("right"), PresW, PresH);
        var frames = PresenceFrames("left").ToDictionary(f => f.Phase, f => f.Px);
        double Peak(byte[] px) => r.Score(PresenceFloats(px)).Peak;
        string Seen(string ph) => ph + " match " + P2(Peak(frames[ph])) + (PresenceFinds(spec, frames[ph], false) ? " found" : " not found");

        var withFinders = new EyePresence { Reference = r }; var matchOnly = new EyePresence { Reference = r };
        double t = 0;
        bool Run(EyePresence d, double secs, byte[] px, bool finders, Action<double> each = null)
        {
            bool always = true;
            for (double end = t + secs; t < end - 1e-9; t += 1 / 60.0)
            {
                var g = new GrayFrame(PresW, PresH, px) { T = t };
                if (finders) d.Feed(g, spec, false); else d.Feed(g);
                always &= d.Present;
                each?.Invoke(t);
            }
            return always;
        }
        var open = new[] { "open_relaxed", "grid_edge" }.Where(ph => PresenceFinds(spec, frames[ph], false)).ToList();
        bool stays = true, lostWithout = false;
        foreach (var ph in open)
        {
            double t0 = t;
            stays &= Run(withFinders, 3, frames[ph], true);
            t = t0;
            lostWithout |= !Run(matchOnly, 3, frames[ph], false);
        }
        Check(open.Count >= 1 && stays && withFinders.Found,
              "a guest's open eye (another eye's picture): the finders see it, present all along (" + string.Join(", ", new[] { "open_relaxed", "grid_edge" }.Select(Seen))
              + (lostWithout ? "; by the match alone it would have gone absent" : "") + ")");
        if (open.Count == 0) return;

        // someone else's closed eye: the left camera's closed frames that match the right reference worst (fixture guest_closed)
        var guests = ((object[])PresenceDoc()["guest_closed"]).Cast<Dictionary<string, object>>().Select(f => EyePreprocess.Decode(Convert.FromBase64String((string)f["jpeg"])).Pixels).ToList();
        string GuestSeen(byte[] px) => "match " + P2(Peak(px)) + (PresenceFinds(spec, px, false) ? " found" : " not found");
        var shut = guests.FirstOrDefault(px => !PresenceFinds(spec, px, false) && EyePresence.Empty(r.Score(PresenceFloats(px))));
        Check(shut != null, "a guest's closed eye: the finders don't see it and it matches under the low-match line (" + string.Join(", ", guests.Select(GuestSeen)) + ")");
        if (shut == null) return;
        var sh = r.Score(PresenceFloats(shut));
        bool threeS = Run(withFinders, 3, shut, true) & Run(withFinders, 0.5, frames[open[0]], true) & Run(withFinders, 3, shut, true);
        Check(!EyePresence.Dim(sh) && threeS && withFinders.Present,
              "a guest closing their eyes for 3 s, opening, closing 3 s again: present all along (a bright, detailed view: brightness " + P2(sh.Bright) + ", detail " + P2(sh.Grad) + ")");
        Run(withFinders, 1, frames[open[0]], true);
        double tc = t, gone = double.NaN, back = double.NaN;
        Run(withFinders, 6, shut, true, now => { if (double.IsNaN(gone) && !withFinders.Present) gone = now; });
        double to = t;
        Run(withFinders, 1, frames[open[0]], true, now => { if (double.IsNaN(back) && withFinders.Present) back = now; });
        Check(!double.IsNaN(gone) && gone - tc >= EyePresence.OffBrightS - 1e-9 && gone - tc <= EyePresence.OffBrightS + 0.25 && withFinders.Present
              && back - to >= EyePresence.OnS - 1e-9 && back - to <= EyePresence.OnS + 0.25,
              "a guest keeping their eyes closed (" + GuestSeen(shut) + "): absent " + (gone - tc).ToString("0.00", CultureInfo.InvariantCulture) + " s after closing ("
              + EyePresence.OffBrightS + " s hold: nothing tells another person's closed eye from a lit empty view), present again "
              + (back - to).ToString("0.00", CultureInfo.InvariantCulture) + " s after opening");
    }

    /// <summary>A model whose output is an eye with a gaze whatever the camera sees (as the CNN does facing an empty view), carrying the user's slip references.</summary>
    sealed class PresenceModel : IEyeModel, IEyeSlipSource
    {
        public EyeSlipReference Left, Right;
        public bool Ready => true;
        public int Size => 112;
        public EyeInputSpec Input => EyeInputSpec.WholeFrame(112);
        public float GazeScaleDeg => 20;
        public double GazeErrDeg => 2;
        public int Version => 1;
        public EyeSlipReference SlipReference(bool right) => right ? Right : Left;
        public EyeRaw[] Predict(GrayFrame left, GrayFrame right, EyeSlipOffset offsetL = default, EyeSlipOffset offsetR = default)
        {
            EyeRaw E(GrayFrame f) => f == null ? default : new EyeRaw { Present = true, YawDeg = 4, PitchDeg = -2, LogVar = -5, Open = 0.9f };
            return new[] { E(left), E(right) };
        }
    }

    /// <summary>Camera frames of a settable picture, a new frame object each push.</summary>
    sealed class PresenceCamera : IEyeFrameSource
    {
        long seq = -1;
        GrayFrame frame;
        public volatile byte[] Picture;
        public long Seq => Interlocked.Read(ref seq);
        public GrayFrame Latest() => Volatile.Read(ref frame);
        public bool Connected => true;
        public double Fps => 100;
        public string Error => null;
        public event Action FrameArrived;
        public void Push()
        {
            var g = new GrayFrame(PresW, PresH, Picture) { Seq = Interlocked.Increment(ref seq), T = EyeEngine.Now };
            Volatile.Write(ref frame, g);
            FrameArrived?.Invoke();
        }
    }

    static void EyePresenceEngine()
    {
        byte[] refL = PresenceRefPixels("left"), refR = PresenceRefPixels("right");
        byte[] eyeL = PresenceFrames("left").First(f => f.Phase == "open_relaxed").Px, eyeR = PresenceFrames("right").First(f => f.Phase == "open_relaxed").Px;
        byte[] closedL = PresenceFrames("left").First(f => f.Phase == "closed_tight").Px, closedR = PresenceFrames("right").First(f => f.Phase == "closed_tight").Px;
        byte[] emptyL = PresenceEmpty(refL, 5, true), emptyR = PresenceEmpty(refR, 6, false);
        var model = new PresenceModel { Left = new EyeSlipReference(refL, PresW, PresH), Right = new EyeSlipReference(refR, PresW, PresH) };
        var l = new PresenceCamera { Picture = eyeL }; var r = new PresenceCamera { Picture = eyeR };
        var sink = new CaptureSink();
        var cfg = new EyeConfig { PairWaitMs = 5 };
        string name = "Local\\DreamAirEyeTest_" + Guid.NewGuid().ToString("N");
        var events = new List<bool>();
        using (var shm = new EyeShm("DreamAir", 1, cfg, name))
        using (var map = MemoryMappedFile.OpenExisting(name, MemoryMappedFileRights.Read))
        using (var view = map.CreateViewAccessor(0, 256, MemoryMappedFileAccess.Read))
        using (var engine = new EyeEngine(cfg, model, l, r, new EyeCalibration(), new IEyeSink[] { sink, shm }))
        {
            engine.PresenceChanged += a => { lock (events) events.Add(a); };
            engine.Start();
            var b = new byte[256];
            void ReadBlock()
            {
                for (int i = 0; i < 50; i++)
                {
                    uint s1 = view.ReadUInt32(12);
                    if ((s1 & 1) != 0) { Thread.Sleep(1); continue; }
                    Thread.MemoryBarrier();
                    view.ReadArray(0, b, 0, 256);
                    Thread.MemoryBarrier();
                    if (view.ReadUInt32(12) == s1) return;
                }
            }
            EyeOutput Pump(double seconds, bool frames = true)
            {
                var sw = Stopwatch.StartNew();
                while (sw.Elapsed.TotalSeconds < seconds) { if (frames) { l.Push(); Thread.Sleep(1); r.Push(); } Thread.Sleep(9); }
                lock (sink.Got) return sink.Got.Last();
            }
            int Events() { lock (events) return events.Count; }

            var seen = Pump(1.0);
            var p = engine.Presence;
            Check(seen.PresentL && seen.PresentR && seen.GazeValid && p.Anyone && p.Left.Known && p.Right.Known && (p.Left.Found || p.Left.Peak > 0.5) && (p.Right.Found || p.Right.Peak > 0.5) && Events() == 0,
                  "the user's eyes in front of the cameras: both present with a gaze; the detectors know the eyes (" + (p.Left.Found ? "pupil or iris found" : "match " + P2(p.Left.Peak)) + " / "
                  + (p.Right.Found ? "pupil or iris found" : "match " + P2(p.Right.Peak)) + ")");

            l.Picture = closedL; r.Picture = closedR;
            var shut = Pump(1.5);
            Check(shut.PresentL && shut.PresentR && engine.Presence.Anyone && Events() == 0, "eyes shut tight for 1.5 s: still present (eyes closed are not nobody)");

            Pump(1.5, frames: false);
            Check(engine.Presence.Anyone && Events() == 0, "no camera frames for 1.5 s: not taken as nobody there");

            l.Picture = emptyL; r.Picture = emptyR;
            var early = Pump(0.7);
            bool notYet = early.PresentL && engine.Presence.Anyone;
            var gone = Pump(1.3);
            Pump(1.2); // the status is published twice a second, and Tracking lasts 1 s after the last eye
            var off = Pump(0.1);
            ReadBlock();
            uint flags = BitConverter.ToUInt32(b, 16);
            long frame1 = BitConverter.ToInt64(b, 32);
            float gazeX = BitConverter.ToSingle(b, 64);
            Pump(0.1);
            ReadBlock();
            long frame2 = BitConverter.ToInt64(b, 32);
            var st = engine.Status;
            var flag = (EyeShmBlock.Flag)flags;
            Check(notYet && !gone.PresentL && !gone.PresentR && !gone.GazeValid && !off.PresentL && !off.PresentR && !off.GazeValid && !engine.Presence.Anyone
                  && st.NobodyThere && st.State == EyeState.Streaming && Events() == 1 && events[0] == false,
                  "an empty view: still present 0.7 s in, then both eyes absent and no gaze (the model's output ignored), the status says nobody there, raised once ("
                  + st.State + ")");
            Check((flag & EyeShmBlock.Flag.Running) != 0 && (flag & (EyeShmBlock.Flag.LeftPresent | EyeShmBlock.Flag.RightPresent | EyeShmBlock.Flag.HasGaze)) == 0 && float.IsNaN(gazeX) && frame2 > frame1,
                  "contract A while nobody is there: running, frames still counting (" + frame1 + " → " + frame2 + "), neither eye present, no gaze (flags 0x" + flags.ToString("X") + ")");

            l.Picture = eyeL; r.Picture = eyeR;
            var soon = Pump(0.6);
            var again = Pump(0.4);
            Check(soon.PresentL && soon.PresentR && again.GazeValid && engine.Presence.Anyone && Events() == 2 && events[1],
                  "the eyes back: present with a gaze within 0.6 s, raised once more");
            engine.Stop();
        }
    }

    static void EyePresenceAutoAlign()
    {
        // 60 frames a second; the gaze wanders around where it sits on average (1° across, −2° up), held 0.3 s per look (as EyeAutoAlignFit)
        (EyeAutoAlign A, Action<double, double, double, bool> Feed, Func<double> T) Make()
        {
            var a = new EyeAutoAlign(5, 1, -2, true);
            var rnd = new Random(11);
            double t = 1000, fy = 0, fp = 0, fixEnd = 0;
            void Feed(double secs, double sy, double sp, bool present)
            {
                for (double end = t + secs; t < end; t += 1 / 60.0)
                {
                    if (t >= fixEnd) { fy = 1 + (rnd.NextDouble() * 2 - 1) * 4; fp = -2 + (rnd.NextDouble() * 2 - 1) * 4; fixEnd = t + 0.3; }
                    a.Feed(present, fy + sy, fp + sp, true, t);
                }
            }
            return (a, Feed, () => t);
        }
        string F(double v) => v.ToString("0.00", CultureInfo.InvariantCulture);
        var seen = Make(); var timed = Make();
        foreach (var m in new[] { seen, timed }) m.Feed(130, 0, 0, true);
        bool steady = seen.A.State == EyeAutoAlign.Phase.Steady && Math.Abs(seen.A.OffsetYaw) < 0.6;
        double seenWas = seen.A.OffsetYaw, timedWas = timed.A.OffsetYaw;

        // taken off: the presence detector says so at once (Away) for one; the other only knows from 10 s without eyes
        seen.A.Away(); seen.Feed(3, 0, 0, false);
        timed.Feed(10, 0, 0, false);
        seen.Feed(4, 3, -1.5, true); timed.Feed(4, 3, -1.5, true);
        bool waited = seen.A.OffsetYaw == seenWas && seen.A.State == EyeAutoAlign.Phase.Realign;
        seen.Feed(8, 3, -1.5, true); timed.Feed(8, 3, -1.5, true);
        Check(steady && waited && Math.Abs(seen.A.OffsetYaw + 3) < 1.2 && Math.Abs(seen.A.OffsetPitch - 1.5) < 1.2 && timed.A.OffsetYaw == timedWas,
              "put back on 3° right and 1.5° low after the presence detector saw it off: nothing in the first 4 s, by 12 s the shift brings it back (" + F(seen.A.OffsetYaw) + ", "
              + F(seen.A.OffsetPitch) + "); a put-on known only from 10 s without eyes still waits (" + F(timed.A.OffsetYaw) + ")");
        seen.Feed(115, 3, -1.5, true);
        Check(seen.A.State == EyeAutoAlign.Phase.Steady && Math.Abs(seen.A.OffsetYaw + 3) < 0.6, "two minutes after the put-on it is firm and back to slow changes (" + F(seen.A.OffsetYaw) + ")");

        double before = seen.A.OffsetYaw;
        seen.Feed(3, 0, 0, false); seen.Feed(5, 9, 0, true);
        Check(Math.Abs(seen.A.OffsetYaw - before) <= 5 * EyeAutoAlign.SlowDegS + 1e-9, "eyes gone 3 s without the detector saying so is not a put-on: only slow changes (" + F(before) + " → " + F(seen.A.OffsetYaw) + ")");

        seen.A.Away(); seen.Feed(2, 0, 0, false); seen.Feed(20, 9, 0, true);
        Check(seen.A.OffsetYaw == -5, "a put-on 9° off is corrected only up to 5° (" + F(seen.A.OffsetYaw) + ")");
    }

    /// <summary>The picture moved by whole pixels, the edges repeated.</summary>
    static byte[] PresenceShift(byte[] g, int dx, int dy)
    {
        var o = new byte[g.Length];
        for (int y = 0; y < PresH; y++)
            for (int x = 0; x < PresW; x++)
                o[y * PresW + x] = g[Math.Max(0, Math.Min(PresH - 1, y - dy)) * PresW + Math.Max(0, Math.Min(PresW - 1, x - dx))];
        return o;
    }

    static void EyePresenceSlipReacquire()
    {
        var refPx = PresenceRefPixels("left");
        var r = new EyeSlipReference(refPx, PresW, PresH);
        var fast = new EyeSlipFollower(r); var plain = new EyeSlipFollower(r);
        double t = 0;
        void Run(double secs, byte[] px) { for (double end = t + secs; t < end - 1e-9; t += 1 / 60.0) { fast.Feed(px, PresW, PresH, 0.95, t); plain.Feed(px, PresW, PresH, 0.95, t); } }
        EyeSlipStatus Shown(EyeSlipFollower f) => new EyeSlipStatus { Active = true, State = f.State, Offset = f.Offset, Trained = f.Trained, Peak = f.Peak, Condition = f.Condition };

        Run(2, refPx);
        string atZero = EyeSlipFollower.Describe(Shown(fast), Shown(plain));
        Check(fast.Offset.IsZero && fast.Condition == EyeSlipCondition.Following && atZero == "Following a headset slip: left 0 px; right 0 px."
              && EyeSlipFollower.LogLine(Shown(fast), Shown(plain)).StartsWith("headset slip: left 0 px, following (match 1.00)"),
              "the headset where it was trained: the Eye page still says it follows, at 0 px ('" + atZero + "')");

        // put back on 12 px to the right: one follower is told (the presence detector saw the eye come back), the other not
        var moved = PresenceShift(refPx, 12, 0);
        fast.Reacquire();
        Run(1.0, moved);
        Check(Math.Abs(fast.Offset.X - 12) <= 2 && fast.Offset.Y == 0 && plain.Offset.X < 8,
              "put back on 12 px off: told of the put-on the crop is there within 1 s (" + fast.Offset + "); without, it is still on its way (" + plain.Offset + ")");
        Run(3, moved);
        Check(Math.Abs(plain.Offset.X - 12) <= 2 && Math.Abs(fast.Offset.X - 12) <= 2, "both end at the same place (" + fast.Offset + ", " + plain.Offset + ")");
    }

    sealed class PresenceCues : IEyeCues
    {
        public readonly List<string> Heard = new List<string>();
        public void Say(string text) { lock (Heard) Heard.Add("say " + text); }
        public void Beep(int hz, int ms) { lock (Heard) Heard.Add("beep"); }
        public void Tone(int hz) { }
        public bool Speaking { get; set; }
    }

    static void EyePresenceRecentreCountdown()
    {
        const double ipd = 63.0;
        var cues = new PresenceCues();
        var qm = new EyeQuickMeasure(EyeSections.Recentre, new EyeCalibration(), ipd, -2.5, cues);
        var p0 = qm.Advance(100);
        var p1 = qm.Advance(101.2);
        var p4 = qm.Advance(104.9);
        int heardBefore = cues.Heard.Count;
        var dot = qm.Advance(105.0);
        bool beeped = cues.Heard.Count == heardBefore + 1 && cues.Heard.Last() == "beep";
        var still = qm.Advance(106.49);
        var done = qm.Advance(106.5);
        // the gaze is elsewhere (yaw 20°) until the dot has shown 0.5 s, then on it at 3° (as the model reads it)
        for (double u = 100; u <= 106.6; u += 1 / 60.0) qm.Feed(new[] { SR(0.95, yaw: u < 105.5 ? 20 : 3), SR(0.95, yaw: u < 105.5 ? 20 : 3) }, u);
        var target = new EyeCalibration();
        bool ok = qm.ApplyTo(target, out string text);
        var truth = EyeGeometry.EyeGaze(0, 0, 0, ipd / 1000, EyeGeometry.DotDistanceM);
        Check(qm.CountdownS == EyeQuickMeasure.RecentreCountdownS && !p0.HasDot && p0.Countdown == "Get ready... 5" && p1.Countdown == "Get ready... 4" && p4.Countdown == "Get ready... 1"
              && dot.HasDot && dot.Countdown == null && beeped && still.HasDot && !still.Done && done.Done
              && cues.Heard[0] == "say Get ready to look at the dot.",
              "Recentre: 'Get ready... 5' counting down with no dot, then the dot (a beep) for " + EyeQuickMeasure.TotalS + " s");
        Check(ok && Math.Abs(target.Eyes[0].OffsetYaw - (truth.Yaw - 3)) < 1e-9, "only the last second on the dot is measured, nothing from the countdown (" + text + ")");

        var nq = new EyeQuickMeasure(EyeSections.Neutral, new EyeCalibration(), ipd, -2.5, null);
        var n0 = nq.Advance(200);
        Check(nq.CountdownS == 0 && n0.Countdown == null && n0.Text.StartsWith("Relax your eyes") && nq.Advance(201.5).Done, "Set wide neutral has no countdown");
    }
}
