using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using DreamAirEye.Eye;

// Eye tracking engine, slice S2: the outputs (the gaze direction, ETVR OSC, the contract A block) and the engine loop with fake
// frames and a fake model. No camera, driver or VRCFT is touched; UDP goes to this test's own loopback socket.
static partial class Program
{
    static string Hex(byte[] b, int n) => string.Concat(b.Take(n).Select(x => x.ToString("x2")));

    static void EyeGazeDirection()
    {
        EyeOutputs.Direction(0, 0, out float x0, out float y0, out float z0);
        EyeOutputs.Direction(30, -10, out float x1, out float y1, out float z1);
        Check(x0 == 0 && y0 == 0 && z0 == -1 && x1 > 0.49f && y1 < -0.17f && z1 < -0.85f && Math.Abs(x1 * x1 + y1 * y1 + z1 * z1 - 1) < 1e-6,
            "gaze direction: straight ahead is (0, 0, -1); +yaw right, +pitch up, unit length (the driver needs 0.8..1.2 and z < 0)");
    }

    static void EyeEtvrOsc()
    {
        var g = EyeGolden();
        var seg = GA(g["segments"]).Cast<Dictionary<string, object>>().First(s => (string)s["name"] == "blink_natural");
        var cfg = GoldenConfig(seg, false);
        var frames = GA(seg["frames"]);
        var hex = GA(seg["etvr"]);
        var v = new double[9];
        var buf = new byte[64];
        int same = 0;
        for (int i = 0; i < hex.Length; i++)
        {
            var o = GA(GA(frames[i])[5]).Select(GD).ToArray();
            EyeOutputs.Etvr(cfg, o[0], o[1], o[2], o[3], o[7], o[8], o[11], o[12], o[9], o[10], double.NaN, double.NaN, v);
            var sb = new StringBuilder();
            for (int k = 0; k < v.Length; k++)
                if (!double.IsNaN(v[k])) sb.Append(Hex(buf, EyeOutputs.OscFloat(buf, "/avatar/parameters/v2/" + EyeOutputs.EtvrNames[k], (float)v[k])));
            if (sb.ToString() == (string)hex[i]) same++;
        }
        Check(hex.Length == 12 && same == hex.Length, "ETVR v2 OSC: " + same + " of " + hex.Length + " frames byte for byte as the original's to_etvr + osc.message (no PupilDilation without pupils)");

        cfg.InvertX = true; cfg.GazeGain = 2; cfg.MaxGazeDeg = 30;
        EyeOutputs.Etvr(cfg, 40, -10, 0, 0, 1.0, 0.5, 0.5, 0.5, 0.2, 0.1, 0.4, 0.6, v);
        Check(v[0] == -1 && Math.Abs(v[1] - Math.Max(-1, 2 * Math.Tan(-10 * Math.PI / 180) / Math.Tan(30 * Math.PI / 180))) < 1e-12 && Math.Abs(v[4] - 1.15) < 1e-12 && v[5] == 0.5 && Math.Abs(v[8] - 0.5) < 1e-12,
            "ETVR mapping: gain and inversion, clamped to ±1; lid above 1 by wide_lid_boost·wide only when open > 0.95; pupil the mean");

        using (var rx = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
        using (var sink = new EtvrSink(new EyeConfig(), ((IPEndPoint)rx.Client.LocalEndPoint).Port))
        {
            rx.Client.ReceiveTimeout = 2000;
            var from = new IPEndPoint(IPAddress.Any, 0);
            sink.Send(new EyeOutput { OpenL = 1, OpenR = 1, PupilL = float.NaN, PupilR = float.NaN, PresentL = true, PresentR = true });
            var names = new List<string>();
            rx.Client.ReceiveTimeout = 300;
            try { while (true) { var b = rx.Receive(ref from); names.Add(Encoding.ASCII.GetString(b, 0, Array.IndexOf(b, (byte)0))); } } catch (SocketException) { }
            Check(names.Count == 8 && names[0] == "/avatar/parameters/v2/EyeLeftX" && !names.Any(n => n.EndsWith("PupilDilation")), "ETVR sink: one datagram per value (8 without pupils)");
        }
    }

    static EyeShmBlock ContractAVector()
    {
        var j = (Dictionary<string, object>)new JavaScriptSerializer().DeserializeObject(File.ReadAllText(FindUp(@"tests\AppTests\EyeShmVectors\contractA_v1.json")));
        float F(object o) => o == null ? float.NaN : (float)GD(o);
        float[] P(string k) => GA(j[k]).Select(F).ToArray();
        var b = new EyeShmBlock
        {
            Seq = (uint)GD(j["seq"]), Flags = (EyeShmBlock.Flag)(uint)GD(j["flags"]), Engine = (uint)GD(j["engine"]), WriterPid = (uint)GD(j["writerPid"]),
            Frame = (long)GD(j["frame"]), HeartbeatMs = Convert.ToUInt64(j["heartbeatMs"]), SampleQpc = Convert.ToUInt64(j["sampleQpc"]), QpcFrequency = Convert.ToUInt64(j["qpcFrequency"]),
            Vergence = F(j["vergence"]), TypeKey = (string)j["typeKey"],
        };
        var lg = P("leftGaze"); b.LeftGazeX = lg[0]; b.LeftGazeY = lg[1];
        var rg = P("rightGaze"); b.RightGazeX = rg[0]; b.RightGazeY = rg[1];
        var op = P("openness"); b.OpenL = op[0]; b.OpenR = op[1];
        var wd = P("wide"); b.WideL = wd[0]; b.WideR = wd[1];
        var sq = P("squint"); b.SquintL = sq[0]; b.SquintR = sq[1];
        var pu = P("pupil"); b.PupilL = pu[0]; b.PupilR = pu[1];
        var pm = P("pupilMm"); b.PupilMmL = pm[0]; b.PupilMmR = pm[1];
        var bu = P("browUp"); b.BrowUpL = bu[0]; b.BrowUpR = bu[1];
        var bd = P("browDown"); b.BrowDownL = bd[0]; b.BrowDownR = bd[1];
        var cf = P("confidence"); b.ConfL = cf[0]; b.ConfR = cf[1];
        var ld = P("leftDir"); b.LeftDirX = ld[0]; b.LeftDirY = ld[1]; b.LeftDirZ = ld[2];
        var rd = P("rightDir"); b.RightDirX = rd[0]; b.RightDirY = rd[1]; b.RightDirZ = rd[2];
        return b;
    }

    static void EyeShmWriter()
    {
        var want = File.ReadAllBytes(FindUp(@"tests\AppTests\EyeShmVectors\contractA_v1.bin"));
        var buf = new byte[EyeShmBlock.Size];
        ContractAVector().Encode(buf);
        int firstDiff = Enumerable.Range(0, 256).FirstOrDefault(i => buf[i] != want[i]);
        Check(want.Length == 256 && buf.SequenceEqual(want), "contract A: the shared vector (contractA_v1.json) encodes to contractA_v1.bin byte for byte" + (buf.SequenceEqual(want) ? "" : " (first difference at " + firstDiff + ")"));

        var cfg = new EyeConfig();
        var o = new EyeOutput { LeftYaw = 10, LeftPitch = -5, RightYaw = 6, RightPitch = -5, Vergence = 4, ConfL = .8f, ConfR = .7f, OpenL = .9f, OpenR = .95f, SquintL = .1f, WideR = .2f,
            PupilL = float.NaN, PupilR = float.NaN, PresentL = true, PresentR = true, GazeValid = true, Frame = 77, T = 12.5 };
        var blk = EyeShmBlock.FromOutput(o, cfg, 1, "DreamAir");
        var F = EyeShmBlock.Flag.Valid | EyeShmBlock.Flag.LeftPresent | EyeShmBlock.Flag.RightPresent | EyeShmBlock.Flag.HasGaze | EyeShmBlock.Flag.HasOpenness
                | EyeShmBlock.Flag.HasWide | EyeShmBlock.Flag.HasSquint | EyeShmBlock.Flag.GazePerEye;
        double lx = Math.Tan(10 * Math.PI / 180);
        Check(blk.Flags == F && Math.Abs(blk.LeftGazeX - lx) < 1e-6 && Math.Abs(blk.LeftGazeY - Math.Tan(-5 * Math.PI / 180)) < 1e-6 && blk.LeftDirZ < -0.95f
              && float.IsNaN(blk.PupilL) && float.IsNaN(blk.PupilMmR) && float.IsNaN(blk.BrowUpL) && blk.Vergence == 4 && blk.OpenR == .95f && blk.Frame == 77,
            "a CNN frame as a block: flags (valid, both eyes, gaze per eye, lids, wide, squint), VRCFT gaze (tan y, tan p), head-space direction; pupils and brows (brow_gain 0) NaN");
        cfg.InvertY = true; cfg.BrowGain = 1;
        var inv = EyeShmBlock.FromOutput(o, cfg, 1, "DreamAir");
        o.GazeValid = false; o.PresentR = false;
        var noGaze = EyeShmBlock.FromOutput(o, cfg, 1, "DreamAir");
        Check(Math.Abs(inv.LeftGazeY + blk.LeftGazeY) < 1e-7 && (inv.Flags & EyeShmBlock.Flag.HasBrow) != 0 && !float.IsNaN(inv.BrowUpL)
              && (noGaze.Flags & (EyeShmBlock.Flag.HasGaze | EyeShmBlock.Flag.RightPresent)) == 0 && (noGaze.Flags & EyeShmBlock.Flag.Valid) != 0 && float.IsNaN(noGaze.LeftGazeX) && float.IsNaN(noGaze.LeftDirX),
            "invert_y flips the VRCFT gaze; brows provided once brow_gain > 0; gaze invalid: no gaze flag and NaN gaze, lids still valid");

        string name = "Local\\DreamAirEyeTest_" + Guid.NewGuid().ToString("N");
        using (var shm = new EyeShm("DreamAir", 1, new EyeConfig(), name))
        using (var map = MemoryMappedFile.OpenExisting(name, MemoryMappedFileRights.Read))
        using (var view = map.CreateViewAccessor(0, 256, MemoryMappedFileAccess.Read))
        {
            var b = new byte[256];
            bool Read()
            {
                for (int i = 0; i < 3; i++)
                {
                    uint s1 = view.ReadUInt32(12);
                    if ((s1 & 1) != 0) { Thread.SpinWait(50); continue; }
                    Thread.MemoryBarrier();
                    view.ReadArray(0, b, 0, 256);
                    Thread.MemoryBarrier();
                    if (view.ReadUInt32(12) == s1) return true;
                }
                return false;
            }
            uint Flags() => BitConverter.ToUInt32(b, 16);
            Read();
            Check(BitConverter.ToUInt32(b, 0) == 0x45594546 && BitConverter.ToUInt16(b, 4) == 1 && BitConverter.ToUInt32(b, 8) == 256 && (BitConverter.ToUInt32(b, 12) & 1) == 0
                  && Encoding.UTF8.GetString(b, 200, 8) == "DreamAir" && b[208] == 0 && (Flags() & 1) == 0 && BitConverter.ToUInt32(b, 24) == (uint)System.Diagnostics.Process.GetCurrentProcess().Id,
                "the mapping exists at once: magic FEYE, v1.0, 256 bytes, even seq, TypeKey, writer PID; not running yet");

            string sddl;
            using (var acl = MemoryMappedFile.OpenExisting(name, MemoryMappedFileRights.Read | MemoryMappedFileRights.ReadPermissions))
                sddl = acl.GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access);
            string user = WindowsIdentity.GetCurrent().User.Value;
            Check(sddl.Contains(";;;" + user + ")") && sddl.Contains("D:P") && !sddl.Contains(";;;WD)"), "DACL: protected, the current user's SID granted (so the module opens it at any elevation), not Everyone (" + sddl + ")");

            shm.Running = true;
            o.GazeValid = true; o.PresentR = true;
            shm.Send(o);
            Read();
            Check((Flags() & 0x3) == 0x3 && BitConverter.ToInt64(b, 32) == 77 && BitConverter.ToSingle(b, 84) == .95f && BitConverter.ToUInt32(b, 104) == 0x7FC00000
                  && BitConverter.ToUInt64(b, 56) == (ulong)System.Diagnostics.Stopwatch.Frequency, "a frame: running and valid, frame counter, openness, NaN pupils as 0x7FC00000, QPC frequency");

            // heartbeat without frames, and the valid flag clearing once the frame is old
            var beats = new HashSet<ulong>();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            bool validLate = true;
            while (sw.ElapsedMilliseconds < 500)
            {
                if (Read()) { beats.Add(BitConverter.ToUInt64(b, 40)); if (sw.ElapsedMilliseconds > 400) validLate = (Flags() & 2) != 0; }
                Thread.Sleep(5);
            }
            Check(beats.Count >= 10 && (Flags() & 1) == 1 && !validLate, "heartbeat: " + beats.Count + " stamps in 0.5 s with no frames (20 Hz or more); still running; valid cleared once the frame is older than 250 ms");

            // torn reads: a fast writer, a reader checking each frame's fields agree
            int torn = 0, reads = 0;
            var stop = false;
            var writer = new Thread(() =>
            {
                var wo = o; long f = 1000;
                while (!Volatile.Read(ref stop)) { wo.Frame = ++f; wo.OpenL = (f % 1000) / 1000f; wo.SquintL = wo.OpenL; wo.LeftYaw = f % 40; shm.Send(wo); }
            });
            writer.Start();
            sw.Restart();
            while (sw.ElapsedMilliseconds < 300)
            {
                if (!Read()) continue;
                long f = BitConverter.ToInt64(b, 32);
                if (f < 1000) continue;
                reads++;
                if (BitConverter.ToSingle(b, 80) != (f % 1000) / 1000f || BitConverter.ToSingle(b, 96) != (f % 1000) / 1000f) torn++;
            }
            Volatile.Write(ref stop, true);
            writer.Join();
            Check(reads > 100 && torn == 0, "seqlock: " + reads + " reads against a writer in a tight loop, no torn frame");

            shm.Running = false;
            Read();
            Check((Flags() & 3) == 0, "engine stopped: running and valid cleared");
        }
        Check(!Exists(name), "the mapping goes with the writer");

        bool Exists(string n) { try { using (MemoryMappedFile.OpenExisting(n, MemoryMappedFileRights.Read)) return true; } catch (FileNotFoundException) { return false; } }
    }

    sealed class FakeFrames : IEyeFrameSource
    {
        long seq = -1;
        GrayFrame frame;
        public bool Dead;
        public long Seq => Interlocked.Read(ref seq);
        public GrayFrame Latest() => Volatile.Read(ref frame);
        public bool Connected => true;
        public double Fps => Dead ? 0 : 100;
        public string Error => null;
        public event Action FrameArrived;
        public void Push()
        {
            var g = new GrayFrame(4, 4, new byte[16]);
            g.Seq = Interlocked.Increment(ref seq);
            g.T = EyeEngine.Now;
            Volatile.Write(ref frame, g);
            FrameArrived?.Invoke();
        }
    }

    sealed class FakeModel : IEyeModel
    {
        public int Calls, BothCalls;
        public bool Ready => true;
        public int Size => 112;
        public EyeInputSpec Input => EyeInputSpec.WholeFrame(112);
        public float GazeScaleDeg => 20;
        public double GazeErrDeg => 9.3;
        public EyeRaw[] Predict(GrayFrame left, GrayFrame right, EyeSlipOffset offsetL = default, EyeSlipOffset offsetR = default)
        {
            Calls++; if (left != null && right != null) BothCalls++;
            Thread.Sleep(1);
            EyeRaw E(GrayFrame f, float yaw) => f == null ? default : new EyeRaw { Present = true, YawDeg = yaw, PitchDeg = -3, LogVar = -5, Open = 0.95f, Squint = 0.1f, Wide = 0.05f };
            return new[] { E(left, 6), E(right, 2) };
        }
    }

    sealed class CaptureSink : IEyeSink
    {
        public readonly List<EyeOutput> Got = new List<EyeOutput>();
        public void Send(in EyeOutput o) { lock (Got) Got.Add(o); }
    }

    static void EyeEngineLoop()
    {
        var l = new FakeFrames(); var r = new FakeFrames();
        var model = new FakeModel();
        var sink = new CaptureSink();
        var cfg = new EyeConfig { PairWaitMs = 5 };
        var statuses = new List<EyeStatus>();
        using (var engine = new EyeEngine(cfg, model, l, r, new EyeCalibration(), new IEyeSink[] { sink }))
        {
            engine.StatusChanged += s => { lock (statuses) statuses.Add(s); };
            engine.Start();
            Thread.Sleep(100);
            var waiting = engine.Status.State;
            // 60 frame pairs, the right eye 1 ms after the left
            for (int i = 0; i < 60; i++) { l.Push(); Thread.Sleep(1); r.Push(); Thread.Sleep(9); }
            Thread.Sleep(600);
            var st = engine.Status;
            List<EyeOutput> got; lock (sink.Got) got = sink.Got.ToList();
            Check(waiting == EyeState.WaitingForStream || waiting == EyeState.Streaming, "before frames: waiting for the stream (" + waiting + ")");
            Check(got.Count >= 50 && got.Count <= 70 && got.Select(o => o.Frame).SequenceEqual(Enumerable.Range(1, got.Count).Select(i => (long)i)),
                got.Count + " frames out for 60 pairs, frame numbers 1, 2, 3 … with no gaps");
            Check(model.BothCalls >= got.Count - 3 && st.PairedFrames >= 40, "frame pairing: the left frame waited for the right one (" + model.BothCalls + " of " + model.Calls + " predictions had both eyes, " + st.PairedFrames + " paired)");
            var last = got.Last();
            Check(st.State == EyeState.Tracking && last.PresentL && last.PresentR && Math.Abs((last.LeftYaw + last.RightYaw) / 2 - 4) < 0.5 && last.Vergence > 0 && st.OutputFps > 0 && st.Frames == got.Count
                  && !double.IsNaN(st.InferMsP50) && st.InferMsP95 >= st.InferMsP50 && st.ModelGazeErrDeg == 9.3,
                "status: Tracking, output and inference times (p50 " + st.InferMsP50.ToString("F1") + " ms, p95 " + st.InferMsP95.ToString("F1") + " ms), the model's gaze error; the fused gaze 4° between the eyes");

            // the right camera stops: its old frame is not reused, the eye counts as missing
            r.Dead = true;
            Thread.Sleep(600);
            for (int i = 0; i < 10; i++) { l.Push(); Thread.Sleep(10); }
            Thread.Sleep(100);
            lock (sink.Got) last = sink.Got.Last();
            Check(last.PresentL && !last.PresentR, "a camera that stopped: its last frame is older than 0.5 s and the eye is sent as missing");

            var cal = new EyeCalibration();
            cal.Eyes[0].A[2] = 5; cal.Eyes[1].A[2] = 5;
            engine.Calibration = cal;
            for (int i = 0; i < 5; i++) { l.Push(); Thread.Sleep(10); }
            Thread.Sleep(100);
            lock (sink.Got) last = sink.Got.Last();
            Check(Math.Abs((last.LeftYaw + last.RightYaw) / 2 - 11) < 1.0, "a new calibration applies at once (gaze filters restarted): yaw 6 + 5 → " + ((last.LeftYaw + last.RightYaw) / 2).ToString("F2"));
            engine.Stop();
            Check(engine.Status.State == EyeState.Stopped, "stopped");
        }
    }

    static void EyeConfigFile()
    {
        string dir = Path.Combine(sandbox, "eye-config");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "config.json");
        var d = new EyeConfig();
        Check(d.GazeMinCutoff == 1.2 && d.GazeBeta == 0.04 && d.LidMinCutoff == 6 && d.BlinkCloseBelow == 0.35 && d.LidLink == 0.65 && d.BrowGain == 0 && !d.SendEtvr && d.SendVrcft
              && d.OutlierGate && d.GateLogvarAbs == -2.5 && d.JumpDeg == 8 && d.HoldMs == 150 && d.PairWaitMs == 3 && d.Engine == "cnn",
            "defaults: the original's live values, the gate (§6) on, ETVR off, VRCFT on");
        // an original config.json copied over, with a key the app does not know
        File.WriteAllText(path, "{\"config_version\":5,\"live\":{\"gaze_min_cutoff\":0.8,\"fuse_eyes\":false,\"brow_gain\":1,\"save_play_frames\":true},\"model\":{\"ipd_mm\":61.5}}");
        var c = EyeConfig.Load(path);
        Check(c.GazeMinCutoff == 0.8 && !c.FuseEyes && c.BrowGain == 1 && c.IpdMm == 61.5 && c.GazeBeta == 0.04, "the original's key names read; missing keys keep their defaults");
        Check(c.EyeMode == "independent" && c.Independent && c.BlinkPairMs == 80 && c.BorrowBlendMs == 100 && c.MaxDivergenceDeg == 12,
            "a config without eye_mode (the user's, the original's) runs each eye on its own");
        File.WriteAllText(path, "{\"live\":{\"eye_mode\":\"fused\",\"blink_pair_ms\":60}}");
        var fused = EyeConfig.Load(path);
        Check(fused.EyeMode == "fused" && !fused.Independent && fused.BlinkPairMs == 60, "eye_mode \"fused\" read back (the original's post-processing)");
        File.WriteAllText(path, "{\"config_version\":5,\"live\":{\"gaze_min_cutoff\":0.8,\"fuse_eyes\":false,\"brow_gain\":1,\"save_play_frames\":true},\"model\":{\"ipd_mm\":61.5}}");
        c = EyeConfig.Load(path);
        c.SendEtvr = true; c.Save(path);
        var again = EyeConfig.Load(path);
        string text = File.ReadAllText(path);
        Check(again.SendEtvr && again.GazeMinCutoff == 0.8 && text.Contains("\"save_play_frames\":true") && text.Contains("\"config_version\":5"),
            "saved and read back; keys the app does not know are kept");
        File.WriteAllText(path, "{ not json");
        Check(EyeConfig.Load(path).GazeMinCutoff == 1.2, "an unreadable file gives the defaults");
    }
}
