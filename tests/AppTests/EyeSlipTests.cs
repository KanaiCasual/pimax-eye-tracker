using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using DreamAirEye.Eye;

// Headset slip following (app/Eye/EyeSlip.cs) against the app's reference implementation (tools/dae_eye/slip.py and
// data.prep_eye with an offset): tests/private/slip_cases.json.gz is made by fixtures/make_slip_cases.py. Then model_meta.json's
// slip_reference, the engine's wiring (offsets into the model, live references, the switch) and the cost of one measure.
static partial class Program
{
    const int SlipW = 200, SlipH = 200;

    static Dictionary<string, object> slipCases;

    static Dictionary<string, object> SlipCases()
    {
        if (slipCases != null) return slipCases;
        using (var f = new GZipStream(File.OpenRead(PrivateData("slip_cases.json.gz")), CompressionMode.Decompress))
        using (var r = new StreamReader(f, Encoding.UTF8))
            return slipCases = (Dictionary<string, object>)new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.DeserializeObject(r.ReadToEnd());
    }

    static byte[] SlipPicture(object index) => Convert.FromBase64String((string)((object[])SlipCases()["pictures"])[(int)Dbl(index)]);

    static float[] SlipFloats(byte[] px) { var f = new float[px.Length]; for (int i = 0; i < px.Length; i++) f[i] = px[i]; return f; }

    /// <summary>slip.shift: the picture moved by whole pixels, the edges repeated.</summary>
    static byte[] SlipShift(byte[] g, int w, int h, int dx, int dy)
    {
        var o = new byte[w * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                o[y * w + x] = g[Math.Max(0, Math.Min(h - 1, y - dy)) * w + Math.Max(0, Math.Min(w - 1, x - dx))];
        return o;
    }

    /// <summary>make_slip_cases.py trace_frame: the base moved, the camera-fixed spots on top, deterministic noise of -3..3.</summary>
    static byte[] SlipTraceFrame(byte[] baseU8, byte[] spots, int k, int sx, int sy)
    {
        var f = SlipShift(baseU8, SlipW, SlipH, sx, sy);
        for (int i = 0; i < f.Length; i++)
        {
            ulong hsh = ((ulong)i * 2654435761UL + (ulong)k * 40503UL + 12345UL) & 0xFFFFFFFFUL;
            int n = (int)((hsh >> 13) % 7) - 3;
            f[i] = (byte)Math.Max(0, Math.Min(255, Math.Max(f[i], spots[i]) + n));
        }
        return f;
    }

    static string SlipState(EyeSlipState s) => s == EyeSlipState.Capturing ? "capturing" : s == EyeSlipState.Following ? "following" : "no reference";

    static string F3(double v) => v.ToString("0.000", CultureInfo.InvariantCulture);

    static void EyeSlipParity()
    {
        var doc = SlipCases();
        // the measure
        int n = 0, ok = 0;
        double worstD = 0, worstP = 0;
        var bad = new List<string>();
        foreach (Dictionary<string, object> c in (object[])doc["measures"])
        {
            n++;
            var r = new EyeSlipReference(SlipPicture(c["ref"]), SlipW, SlipH);
            var m = r.Measure(SlipFloats(SlipPicture(c["mean"])));
            double dd = Math.Max(Math.Abs(m.Dx - Dbl(c["dx"])), Math.Abs(m.Dy - Dbl(c["dy"]))), dp = Math.Abs(m.Peak - Dbl(c["peak"]));
            worstD = Math.Max(worstD, dd); worstP = Math.Max(worstP, dp);
            if (dd <= 0.25 && dp <= 0.02) ok++;
            else bad.Add((string)c["name"] + ": C# " + F3(m.Dx) + ", " + F3(m.Dy) + " (" + F3(m.Peak) + "), Python " + F3(Dbl(c["dx"])) + ", " + F3(Dbl(c["dy"])) + " (" + F3(Dbl(c["peak"])) + ")");
        }
        Check(n >= 15 && ok == n, "the measure: " + ok + " of " + n + " cases (synthetic shifts with camera-fixed spots, the user's recordings) within 0.25 px and 0.02 of slip.py (worst "
              + F3(worstD) + " px, " + F3(worstP) + ")" + (bad.Count > 0 ? ": " + string.Join("; ", bad.Take(4)) : ""));

        // a live reference from a float mean
        var fm = (Dictionary<string, object>)doc["from_mean"];
        var sum = Convert.FromBase64String((string)fm["sum_u16"]);
        float frames = (float)Dbl(fm["frames"]);
        var mean = new float[SlipW * SlipH];
        for (int i = 0; i < mean.Length; i++) mean[i] = BitConverter.ToUInt16(sum, 2 * i) / frames;
        Check(Sha256Hex(EyeSlipReference.FromMean(mean, SlipW, SlipH).Gray) == (string)fm["gray_sha256"], "a live reference from a mean of 120 frames: the same 8-bit picture as slip.Reference (clip(mean + 0.5), truncated)");

        // the follower, frame by frame
        foreach (Dictionary<string, object> tr in (object[])doc["traces"])
        {
            byte[] baseU8 = SlipPicture(tr["base"]), spots = SlipPicture(tr["spots"]);
            bool trained = (bool)tr["trained"];
            EyeSlipFollower f;
            if (trained)
            {
                var refPx = new byte[baseU8.Length];
                for (int i = 0; i < refPx.Length; i++) refPx[i] = Math.Max(baseU8[i], spots[i]);
                f = new EyeSlipFollower(new EyeSlipReference(refPx, SlipW, SlipH));
            }
            else { f = new EyeSlipFollower(); f.Capture(); }
            var t = (object[])tr["t"]; var op = (object[])tr["open"]; var sx = (object[])tr["sx"]; var sy = (object[])tr["sy"]; var outs = (object[])tr["out"];
            int same = 0, states = 0, moved = 0;
            double worst = 0;
            string first = null;
            for (int k = 0; k < t.Length; k++)
            {
                f.Feed(SlipTraceFrame(baseU8, spots, k, (int)Dbl(sx[k]), (int)Dbl(sy[k])), SlipW, SlipH, Dbl(op[k]), Dbl(t[k]));
                var o = (Dictionary<string, object>)outs[k];
                int px = (int)Dbl(o["x"]), py = (int)Dbl(o["y"]);
                if (f.Offset.X == px && f.Offset.Y == py) same++;
                else if (first == null) first = "frame " + k + ": C# " + f.Offset + ", Python " + px + ", " + py;
                if (SlipState(f.State) == (string)o["state"]) states++;
                if (px != 0 || py != 0) moved++;
                worst = Math.Max(worst, Math.Max(Math.Abs(f.OffsetX - Dbl(o["ox"])), Math.Abs(f.OffsetY - Dbl(o["oy"]))));
            }
            Check(same == t.Length && states == t.Length && moved > t.Length / 4,
                  "the follower (" + (string)tr["name"] + "): the offset after each of " + t.Length + " frames as SlipFollower's (" + same + " equal, states " + states + ", moved on "
                  + moved + ", worst " + F3(worst) + " px)" + (first != null ? "; first difference " + first : ""));
        }

        // the crop moved by an offset: byte for byte as data.prep_eye(..., offset); an offset that would reach past the frame slides the
        // crop back inside (data.crop_rect), the same size, so the input is made of the frame's own pixels and never of repeated edges
        var spec = EyeInputSpec.FromMeta(JsonDict(V3MetaJson(2.0)), out _);
        var frame = new GrayFrame(SlipW, SlipH, SlipPicture(doc["prep_picture"]));
        int prepN = 0, prepOk = 0, clamped = 0, inside = 0, own = 0;
        var prepBad = new List<string>();
        foreach (Dictionary<string, object> c in (object[])doc["prep"])
        {
            prepN++;
            bool right = (string)c["eye"] == "right";
            var off = (object[])c["offset"];
            var o = new EyeSlipOffset((int)Dbl(off[0]), (int)Dbl(off[1]));
            spec.CropRect(right, SlipW, SlipH, out int bx, out int by, out int bw, out int bh);
            spec.CropRect(right, SlipW, SlipH, o, out int x, out int y, out int cw, out int ch);
            if (bx + o.X < 0 || by + o.Y < 0 || bx + o.X + bw > SlipW || by + o.Y + bh > SlipH) clamped++;
            int wantX = Math.Min(Math.Max(bx + o.X, 0), SlipW - bw), wantY = Math.Min(Math.Max(by + o.Y, 0), SlipH - bh);
            if (x == wantX && y == wantY && cw == bw && ch == bh && x >= 0 && y >= 0 && x + cw <= SlipW && y + ch <= SlipH) inside++;
            // the input is the resize of exactly that in-frame block (no pixel from outside it, none repeated)
            var block = new byte[bw * bh];
            for (int r = 0; r < bh; r++) Buffer.BlockCopy(frame.Pixels, (wantY + r) * SlipW + wantX, block, r * bw, bw);
            var want = new byte[spec.Size * spec.Size];
            EyePreprocess.ResizeArea(block, bw, bh, want, spec.Size, spec.Size);
            if (right) EyePreprocess.MirrorRows(want, spec.Size, spec.Size);
            var got = spec.Prep(frame, right, o);
            if (got.SequenceEqual(want)) own++;
            if (Sha256Hex(got) == (string)c["sha256"]) prepOk++; else prepBad.Add(c["eye"] + " " + o);
        }
        Check(prepN == 16 && prepOk == prepN && clamped >= 6 && inside == prepN && own == prepN,
              "the model input with the crop moved: " + prepOk + " of " + prepN + " byte for byte as data.prep_eye(..., offset); " + clamped + " offsets would reach past the frame and the crop slides back inside, the same size ("
              + inside + " of " + prepN + " rectangles as data.crop_rect), the input made of that block of the frame alone (" + own + ")" + (prepBad.Count > 0 ? ": " + string.Join(", ", prepBad) : ""));

        // the mapping between the input and the camera follows the moved crop; a v2 model's whole frame never moves
        var mv = new EyeSlipOffset(-12, 7);
        spec.InputToCamera(true, 0.25, 0.75, SlipW, SlipH, out double x0, out double y0);
        spec.InputToCamera(true, 0.25, 0.75, SlipW, SlipH, mv, out double x1, out double y1);
        spec.CameraToInput(true, x1, y1, SlipW, SlipH, mv, out double u1, out double v1);
        spec.ModelToCamera(true, 0.75, 0.75, SlipW, SlipH, mv, out double x2, out double y2);
        var v2 = EyeInputSpec.WholeFrame();
        v2.InputToCamera(false, 0.5, 0.5, SlipW, SlipH, mv, out double x3, out double y3);
        Check(Math.Abs(x1 - x0 + 12) < 1e-9 && Math.Abs(y1 - y0 - 7) < 1e-9 && Math.Abs(u1 - 0.25) < 1e-12 && Math.Abs(v1 - 0.75) < 1e-12 && x2 == x1 && y2 == y1
              && x3 == 100 && y3 == 100 && v2.Prep(frame, false, mv).SequenceEqual(v2.Prep(frame, false)),
              "the pupil overlay's and the marker's mapping (InputToCamera, CameraToInput, ModelToCamera) moves with the crop; a v2 model's whole frame is never moved");

        // under an offset the crop is slid back from, the mapping uses the slid-back crop the input was made from: the right eye's
        // (64, 0, 136, 136) moved by (12, -7) stays where it is, (-30, 20) on the left eye's (0, 0, 136, 136) moves down only
        var mvc = new EyeSlipOffset(12, -7);
        spec.InputToCamera(true, 0.25, 0.75, SlipW, SlipH, mvc, out double cx1, out double cy1);
        spec.CameraToInput(true, cx1, cy1, SlipW, SlipH, mvc, out double cu1, out double cv1);
        spec.InputToCamera(true, 1, 0, SlipW, SlipH, mvc, out double ex, out double ey);
        var mvl = new EyeSlipOffset(-30, 20);
        spec.InputToCamera(false, 0.5, 0.5, SlipW, SlipH, out double lx0, out double ly0);
        spec.InputToCamera(false, 0.5, 0.5, SlipW, SlipH, mvl, out double lx1, out double ly1);
        spec.CameraToInput(false, lx1, ly1, SlipW, SlipH, mvl, out double lu, out double lv);
        Check(cx1 == x0 && cy1 == y0 && Math.Abs(cu1 - 0.25) < 1e-12 && Math.Abs(cv1 - 0.75) < 1e-12 && ex == SlipW && ey == 0
              && lx1 == lx0 && Math.Abs(ly1 - ly0 - 20) < 1e-9 && Math.Abs(lu - 0.5) < 1e-12 && Math.Abs(lv - 0.5) < 1e-12,
              "an offset past the frame: InputToCamera and CameraToInput use the crop slid back inside, the one the input was made from, and round trip (the input's corner stays on the frame's edge)");
    }

    static string SlipRefJson(byte[] px, int w, int h, string format = EyeSlipReference.Format) =>
        "{\"format\": \"" + format + "\", \"width\": " + w + ", \"height\": " + h + ", \"gray\": \"" + Convert.ToBase64String(px) + "\"}";

    static string WithSlipReference(string metaJson, string left, string right) =>
        metaJson.Substring(0, metaJson.LastIndexOf('}')) + ", \"slip_reference\": {" + string.Join(", ", new[] { left != null ? "\"left\": " + left : null, right != null ? "\"right\": " + right : null }.Where(s => s != null)) + "}}";

    static void EyeSlipMeta()
    {
        var doc = SlipCases();
        var tr = (Dictionary<string, object>)((object[])doc["traces"])[0];
        byte[] pic = SlipPicture(tr["base"]);
        var good = SlipRefJson(pic, SlipW, SlipH);
        Check(EyeSlipReference.FromMeta(JsonDict(V3MetaJson(2.0)), false) == null && EyeSlipReference.FromMeta(JsonDict(V3MetaJson(2.0)), true) == null && EyeSlipReference.FromMeta(null, false) == null,
              "an older model_meta.json without slip_reference: no reference (the follower then takes one live)");
        var both = JsonDict(WithSlipReference(V3MetaJson(2.0), good, null));
        var l = EyeSlipReference.FromMeta(both, false);
        Check(l != null && l.Width == SlipW && l.Height == SlipH && l.Border == 40 && l.Gray.SequenceEqual(pic) && EyeSlipReference.FromMeta(both, true) == null,
              "slip_reference read per eye (format dae-slip-ref-1, width, height, base64 gray): the left one, border 40 px; an eye left out has none");
        Check(EyeSlipReference.FromJson(JsonDict(SlipRefJson(pic, 100, 100))) == null && EyeSlipReference.FromJson(JsonDict(SlipRefJson(pic, SlipW, SlipH, "dae-slip-ref-2"))) == null
              && EyeSlipReference.FromJson(JsonDict(SlipRefJson(new byte[100], 10, 10))) == null
              && EyeSlipReference.FromJson(JsonDict("{\"format\": \"dae-slip-ref-1\", \"width\": 200, \"height\": 200, \"gray\": \"not base64!\"}")) == null,
              "a reference whose pixels don't fill its size, another format, one under 20 px or broken base64 is ignored");

        // a reference of another camera size is never used: nothing measured, no offset
        var f = new EyeSlipFollower(l);
        var small = new byte[160 * 160];
        for (int k = 0; k < 120; k++) f.Feed(small, 160, 160, 0.95, k / 60.0);
        Check(f.Measures == 0 && f.Offset.IsZero && double.IsNaN(f.Peak) && f.Trained, "a reference with the wrong size for the camera: never measured against, the offset stays 0");

        // EyeModel reads it, and Predict moves each eye's crop by its offset
        var g = LoadEyeInGolden();
        string dir = Path.Combine(sandbox, "eye-models", "slip");
        Directory.CreateDirectory(dir);
        var t0 = new DateTime(2026, 12, 14, 0, 0, 0, DateTimeKind.Utc);
        V3ModelInto("tiny_a", dir, WithSlipReference(V3MetaJson(2.0), good, SlipRefJson(pic, SlipW, SlipH)), t0);
        var frameL = new GrayFrame(200, 200, g.Gray[0]); var frameR = new GrayFrame(200, 200, g.Gray[1]);
        using (var m = new EyeModel(dir, "cpu", 1, runtimeRoot: EyeInRuntimeRoot))
        {
            var src = (IEyeSlipSource)m;
            int v = src.Version;
            bool loaded = src.SlipReference(false)?.Gray.SequenceEqual(pic) == true && src.SlipReference(true) != null;
            EyeSlipOffset ol = new EyeSlipOffset(9, -4), or = new EyeSlipOffset(-30, 25);
            var r = m.Predict(frameL, frameR, ol, or);
            int count = 112 * 112;
            var t = new float[4 * count];
            EyePreprocess.ToInput(m.Input.Prep(frameL, false, ol), count, false, t, 0);
            EyePreprocess.ToInput(m.Input.Prep(frameR, true, or), count, true, t, 2 * count);
            var o = m.RunRaw(t, 2);
            var plain = m.Predict(frameL, frameR);
            bool moved = Math.Abs(r[0].YawDeg - o[0][0] * 20f) < 1e-3 && Math.Abs(r[1].YawDeg + o[0][2] * 20f) < 1e-3 && Math.Abs(r[0].YawDeg - plain[0].YawDeg) > 1e-4;
            V3ModelInto("tiny_b", dir, V3MetaJson(2.0), t0.AddSeconds(10));
            bool reloaded = m.Reload(force: true) && src.Version != v && src.SlipReference(false) == null && src.SlipReference(true) == null;
            Check(loaded && moved && reloaded, "EyeModel: the trainer's references from model_meta.json; Predict makes each eye's input with its crop moved by that eye's offset; an older model loaded after it has none");
        }
    }

    /// <summary>Frames for the engine: a picture moved by a settable shift, a new frame object each push.</summary>
    sealed class SlipFrames : IEyeFrameSource
    {
        readonly byte[] picture;
        long seq = -1;
        GrayFrame frame;
        public volatile int Sx, Sy;
        public SlipFrames(byte[] picture) { this.picture = picture; }
        public long Seq => Interlocked.Read(ref seq);
        public GrayFrame Latest() => Volatile.Read(ref frame);
        public bool Connected => true;
        public double Fps => 100;
        public string Error => null;
        public event Action FrameArrived;
        public void Push()
        {
            var g = new GrayFrame(SlipW, SlipH, SlipShift(picture, SlipW, SlipH, Sx, Sy)) { Seq = Interlocked.Increment(ref seq), T = EyeEngine.Now };
            Volatile.Write(ref frame, g);
            FrameArrived?.Invoke();
        }
    }

    /// <summary>A v3 model (each eye cropped) that remembers the offsets it was given, with settable slip references (a reload bumps Version).</summary>
    sealed class SlipModel : IEyeModel, IEyeSlipSource
    {
        public volatile int Loads = 1;
        public EyeSlipReference Left, Right;
        public EyeSlipOffset LastL, LastR;
        public bool Ready => true;
        public int Size => 112;
        public EyeInputSpec Input { get; } = EyeInputSpec.FromMeta(JsonDict(V3MetaJson(2.0)), out _);
        public float GazeScaleDeg => 20;
        public double GazeErrDeg => 2;
        public int Version => Loads;
        public EyeSlipReference SlipReference(bool right) { lock (this) return right ? Right : Left; }
        public EyeRaw[] Predict(GrayFrame left, GrayFrame right, EyeSlipOffset offsetL = default, EyeSlipOffset offsetR = default)
        {
            lock (this) { LastL = offsetL; LastR = offsetR; }
            EyeRaw E(GrayFrame f) => f == null ? default : new EyeRaw { Present = true, YawDeg = 1, PitchDeg = -1, LogVar = -5, Open = 0.95f };
            return new[] { E(left), E(right) };
        }
        public (EyeSlipOffset L, EyeSlipOffset R) Last { get { lock (this) return (LastL, LastR); } }
        public void Reload(EyeSlipReference l, EyeSlipReference r) { lock (this) { Left = l; Right = r; } Loads++; }
    }

    static void EyeSlipEngine()
    {
        var doc = SlipCases();
        var tr = (Dictionary<string, object>)((object[])doc["traces"])[0];
        byte[] baseU8 = SlipPicture(tr["base"]), spots = SlipPicture(tr["spots"]);
        var pic = new byte[baseU8.Length];
        for (int i = 0; i < pic.Length; i++) pic[i] = Math.Max(baseU8[i], spots[i]);
        var refPic = new EyeSlipReference(pic, SlipW, SlipH);
        var model = new SlipModel { Left = refPic, Right = refPic };
        var l = new SlipFrames(pic); var r = new SlipFrames(pic);
        var cal = new EyeCalibration();
        using (var engine = new EyeEngine(new EyeConfig { PairWaitMs = 5 }, model, l, r, cal, null))
        {
            engine.Start();
            void Run(double seconds) { var sw = Stopwatch.StartNew(); while (sw.Elapsed.TotalSeconds < seconds) { l.Push(); Thread.Sleep(1); r.Push(); Thread.Sleep(9); } Thread.Sleep(50); }
            bool Until(Func<bool> done, double seconds) { var sw = Stopwatch.StartNew(); while (sw.Elapsed.TotalSeconds < seconds) { l.Push(); Thread.Sleep(1); r.Push(); Thread.Sleep(9); if (done()) return true; } return done(); }

            // the follower stops within its 1.5 px deadband of the target, so "followed" is within 2 px
            bool Near(EyeSlipOffset o, int x, int y) => Math.Abs(o.X - x) <= 2 && Math.Abs(o.Y - y) <= 2 && !o.IsZero;

            // the trainer's reference: the face sits 8 px left and 5 px down in both cameras; the crops follow
            l.Sx = r.Sx = -8; l.Sy = r.Sy = 5;
            bool followed = Until(() => Near(engine.Slip.Left.Offset, -8, 5) && Near(engine.Slip.Right.Offset, -8, 5), 4);
            Run(0.6); // settled inside the deadband
            var s = engine.Slip; var last = model.Last; var st = engine.Status;
            string text = EyeSlipFollower.Describe(s.Left, s.Right);
            string Words(EyeSlipOffset o) => -o.X + " px left, " + o.Y + " px down";
            Check(followed && s.Left.Active && s.Left.Trained && s.Left.State == EyeSlipState.Following && Near(s.Left.Offset, -8, 5) && last.L.Equals(s.Left.Offset) && last.R.Equals(s.Right.Offset)
                  && st.SlipL.Offset.Equals(s.Left.Offset) && text == "Following a headset slip: left " + Words(s.Left.Offset) + "; right " + Words(s.Right.Offset) + ".",
                  "with the trainer's reference the crops follow a slip of 8 px left and 5 px down (" + s.Left.Offset + "), the model is given it, the status shows it: '" + text + "'");

            // the live view's snapshot is the input made with the offsets
            using (engine.Live.Watch())
            {
                Run(0.15);
                var snap = engine.Live.Latest;
                Check(snap != null && !snap.SlipL.IsZero && snap.InputL.SequenceEqual(model.Input.Prep(snap.CameraL, false, snap.SlipL)) && !snap.InputL.SequenceEqual(model.Input.Prep(snap.CameraL, false)),
                      "the live view shows the model's input made with the crop moved");
            }

            // an older model is loaded: no reference; one is taken live about 2 s into tracking, then a slip from there is followed
            model.Reload(null, null);
            Run(0.3);
            var cleared = engine.Slip;
            bool capturing = Until(() => engine.Slip.Left.State == EyeSlipState.Capturing, 4);
            string learning = EyeSlipFollower.Describe(engine.Slip.Left, engine.Slip.Right);
            bool live = Until(() => engine.Slip.Left.State == EyeSlipState.Following && engine.Slip.Right.State == EyeSlipState.Following, 4);
            var fresh = engine.Slip;
            l.Sx = r.Sx = 2; l.Sy = r.Sy = -1;
            bool second = Until(() => Near(engine.Slip.Left.Offset, 10, -6) && Near(engine.Slip.Right.Offset, 10, -6), 4);
            Check(cleared.Left.State == EyeSlipState.NoReference && cleared.Left.Offset.IsZero && !cleared.Left.Trained && capturing && learning == "Headset slip: learning where your eyes sit…"
                  && live && fresh.Left.Offset.IsZero && second && !engine.Slip.Left.Trained,
                  "an older model: the trainer's reference dropped (offset 0), a live one taken ~2 s into tracking ('" + learning + "'), then a slip of 10 px right, 6 px up from there followed ("
                  + engine.Slip.Left.Offset + ")");
            EyeSlipStatus Followed(int x, int y, EyeSlipCondition c = EyeSlipCondition.Following) =>
                new EyeSlipStatus { Active = true, State = EyeSlipState.Following, Offset = new EyeSlipOffset(x, y), Condition = c, Peak = 0.7 };
            Check(EyeSlipFollower.Describe(Followed(12, 3), Followed(0, 0)) == "Following a headset slip: left 12 px right, 3 px down; right 0 px."
                  && EyeSlipFollower.Describe(Followed(0, 0), Followed(0, 0)) == "Following a headset slip: left 0 px; right 0 px."
                  && EyeSlipFollower.Describe(Followed(0, 0, EyeSlipCondition.Measuring), Followed(0, -4, EyeSlipCondition.AtEdge))
                  == "Following a headset slip: left 0 px (measuring); right 4 px up (held at the camera edge)."
                  && EyeSlipFollower.Describe(Followed(-3, 0, EyeSlipCondition.EyeHidden), new EyeSlipStatus()) == "Following a headset slip: left 3 px left (eye hidden).",
                  "the Eye page's line: 'Following a headset slip: left 12 px right, 3 px down; right 0 px.', a line at (0, 0) too, and what an eye not plainly followed is doing");

            // the switch: off puts the crops back and nothing is measured
            engine.SlipFollow = false;
            Run(0.2);
            var off = engine.Slip; last = model.Last;
            Check(!off.Left.Active && off.Left.Offset.IsZero && last.L.IsZero && last.R.IsZero && EyeSlipFollower.Describe(off.Left, off.Right) == null && new EyeConfig().SlipFollow,
                  "Follow headset slips off: the model gets the crops unmoved, nothing is said; on by default");

            // a gaze calibration (Recentre) takes a new live reference
            engine.SlipFollow = true;
            var recentred = cal.Clone(); recentred.MarkDone(EyeSections.Recentre, DateTime.Now);
            engine.Calibration = recentred;
            bool retaken = Until(() => engine.Slip.Left.State == EyeSlipState.Capturing && engine.Slip.Right.State == EyeSlipState.Capturing, 1);
            Check(retaken, "a Recentre (as a quick calibration) takes a new live reference: where the headset sits now is right");

            // a trained reference of another camera size is not used: a live one is taken instead
            var small = new EyeSlipReference(new byte[160 * 160], 160, 160);
            model.Reload(small, small);
            Run(0.3);
            var wrong = engine.Slip;
            Check(!wrong.Left.Trained && wrong.Left.State != EyeSlipState.Following && wrong.Left.Offset.IsZero, "a trained reference of another camera size is dropped for a live one (" + wrong.Left.State + ")");
            engine.Stop();
        }

        var cfgPath = Path.Combine(sandbox, "eye-slip", "config.json");
        new EyeConfig { SlipFollow = false }.Save(cfgPath);
        Check(!EyeConfig.Load(cfgPath).SlipFollow && File.ReadAllText(cfgPath).Contains("\"slip_follow\":false"), "slip_follow saved in config.json's live section and read back");
    }

    static void EyeSlipTiming()
    {
        var doc = SlipCases();
        var c = (Dictionary<string, object>)((object[])doc["measures"])[1];
        var r = new EyeSlipReference(SlipPicture(c["ref"]), SlipW, SlipH);
        var mean = SlipFloats(SlipPicture(c["mean"]));
        var scratch = new EyeSlipScratch();
        for (int i = 0; i < 5; i++) r.Measure(mean, scratch);
        var ms = new List<double>();
        for (int i = 0; i < 40; i++)
        {
            var sw = Stopwatch.StartNew();
            r.Measure(mean, scratch);
            ms.Add(sw.Elapsed.TotalMilliseconds);
        }
        ms.Sort();
        var swr = Stopwatch.StartNew();
        new EyeSlipReference(SlipPicture(c["ref"]), SlipW, SlipH);
        double refMs = swr.Elapsed.TotalMilliseconds;
#if DEBUG
        const bool release = false;
#else
        const bool release = true;
#endif
        double p50 = ms[ms.Count / 2], p95 = ms[(int)(ms.Count * 0.95)];
        Check(!release || p50 < 15, "one measure (200 x 200, the whole ±40 px search) takes p50 " + p50.ToString("0.00", CultureInfo.InvariantCulture) + " ms, p95 "
              + p95.ToString("0.00", CultureInfo.InvariantCulture) + " ms (under 15 ms in Release; off the frame thread, twice a second per eye); a reference "
              + refMs.ToString("0.00", CultureInfo.InvariantCulture) + " ms" + (release ? "" : " (Debug build: not judged)"));
    }
}
