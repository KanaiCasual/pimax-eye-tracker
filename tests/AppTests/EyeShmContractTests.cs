using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Web.Script.Serialization;
using DreamAirEye.Backend;
using DreamAirEye.Vrcft;

// The app's VRCFaceTracking module (eye-vrcft/DreamAirEyeModule, linked in): contract A (Local\DreamAirEye1) read with the
// shared test vector, torn reads against a fast writer, stale/absent/invalid blocks, NaN and flag handling in the
// VRCFT field mapping, contract B round trip, a second process opening both blocks, and the other-module scan.
static partial class Program
{
    static string EyeVectorDir([CallerFilePath] string here = "") => Path.Combine(Path.GetDirectoryName(here), "EyeShmVectors");
    static string EyeShmTestName(string tag) => @"Local\DreamAirEyeTest-" + tag + "-" + Guid.NewGuid().ToString("N").Substring(0, 8);

    static void EyeShmVector()
    {
        byte[] bin = File.ReadAllBytes(Path.Combine(EyeVectorDir(), "contractA_v1.bin"));
        var j = (Dictionary<string, object>)new JavaScriptSerializer().DeserializeObject(File.ReadAllText(Path.Combine(EyeVectorDir(), "contractA_v1.json")));
        Check(bin.Length == EyeShmLayout.Size && bin[0] == 0x46 && bin[1] == 0x45 && bin[2] == 0x59 && bin[3] == 0x45, "vector: 256 bytes starting FEYE");
        var f = new EyeFrame();
        Check(EyeShmLayout.HeaderOk(bin), "vector: header accepted (major 1)");
        EyeShmLayout.Decode(bin, f);
        float J(string k, int i = -1)
        {
            object v = j[k]; if (i >= 0) v = ((object[])v)[i];
            return v == null ? float.NaN : (float)Convert.ToDouble(v);
        }
        bool Same(float a, float b) => float.IsNaN(b) ? float.IsNaN(a) : a == b;
        Check(f.Major == 1 && f.Minor == 0 && f.Size == 256 && f.Seq == 8 && (uint)f.Flags == 0x7FF && f.Engine == 1 && f.WriterPid == 4242,
              "vector: version, size, seq, flags, engine, PID");
        Check(f.Frame == Convert.ToInt64(j["frame"]) && f.HeartbeatMs == Convert.ToUInt64(j["heartbeatMs"]) && f.SampleQpc == Convert.ToUInt64(j["sampleQpc"])
              && f.QpcFrequency == Convert.ToUInt64(j["qpcFrequency"]), "vector: frame, heartbeat, QPC, QPC frequency");
        bool floats = Same(f.LeftGazeX, J("leftGaze", 0)) && Same(f.LeftGazeY, J("leftGaze", 1)) && Same(f.RightGazeX, J("rightGaze", 0)) && Same(f.RightGazeY, J("rightGaze", 1))
            && Same(f.OpenL, J("openness", 0)) && Same(f.OpenR, J("openness", 1)) && Same(f.WideL, J("wide", 0)) && Same(f.WideR, J("wide", 1))
            && Same(f.SquintL, J("squint", 0)) && Same(f.SquintR, J("squint", 1)) && Same(f.PupilL, J("pupil", 0)) && Same(f.PupilR, J("pupil", 1))
            && Same(f.PupilMmL, J("pupilMm", 0)) && Same(f.PupilMmR, J("pupilMm", 1)) && Same(f.BrowUpL, J("browUp", 0)) && Same(f.BrowUpR, J("browUp", 1))
            && Same(f.BrowDownL, J("browDown", 0)) && Same(f.BrowDownR, J("browDown", 1)) && Same(f.Vergence, J("vergence"))
            && Same(f.ConfL, J("confidence", 0)) && Same(f.ConfR, J("confidence", 1))
            && Same(f.LeftDirX, J("leftDir", 0)) && Same(f.LeftDirY, J("leftDir", 1)) && Same(f.LeftDirZ, J("leftDir", 2))
            && Same(f.RightDirX, J("rightDir", 0)) && Same(f.RightDirY, J("rightDir", 1)) && Same(f.RightDirZ, J("rightDir", 2));
        Check(floats && float.IsNaN(f.PupilMmL), "vector: every float at its offset, the NaN (pupil mm left) read as not provided");
        Check(f.TypeKey == (string)j["typeKey"], "vector: TypeKey read up to the NUL");
        var again = new byte[EyeShmLayout.Size];
        EyeShmLayout.Encode(f, again);
        Check(again.SequenceEqual(bin), "vector: encoding the decoded frame gives the same 256 bytes (canonical NaN, reserved zero)");

        var future = (byte[])bin.Clone(); future[6] = 7; future[180] = 0xAB; future[19] |= 0x80; // minor 7, reserved byte, unknown flag bit 31
        EyeShmLayout.Decode(future, f);
        Check(EyeShmLayout.HeaderOk(future) && f.Minor == 7 && f.Has(EyeFlags.Running | EyeFlags.Valid), "a later minor with reserved bytes and unknown flags is still read");
        var major2 = (byte[])bin.Clone(); major2[4] = 2;
        var badMagic = (byte[])bin.Clone(); badMagic[0] = 0;
        Check(!EyeShmLayout.HeaderOk(major2) && !EyeShmLayout.HeaderOk(badMagic), "major 2 or a wrong magic is refused");

        // The vector through a real mapping and the reader.
        string name = EyeShmTestName("vec");
        using (var mem = SharedMemory.Create(name, EyeShmLayout.Size))
        {
            Marshal.Copy(bin, 0, mem.Pointer, bin.Length);
            ulong hb = Convert.ToUInt64(j["heartbeatMs"]);
            using (var r = new EyeShmReader(null, name, () => hb + 100))
                Check(r.Read() == EyeReadResult.Ok && r.Last.Frame == 123456789 && r.Last.TypeKey == "DreamAir", "reader: the vector in a mapping reads Ok");
        }
    }

    static void EyeShmMapping()
    {
        var f = new EyeFrame();
        EyeShmLayout.Decode(File.ReadAllBytes(Path.Combine(EyeVectorDir(), "contractA_v1.bin")), f);
        var t = new EyeTargets();
        EyeMapping.Map(f, t);
        Check(t.LeftGazeX == .25f && t.LeftGazeY == -.125f && t.RightGazeX == .3f && t.RightGazeY == -.1f, "gaze copied as VRCFT's (x, y)");
        Check(t.OpenL == .9f && t.OpenR == .85f, "openness copied");
        Check(t.PupilMmL == 2f + 6f * .5f && t.PupilMmR == 4.5f, "pupil: mm when given, else 2 + 6 × normalised (left mm is NaN)");
        Check(t.Shapes[EyeTargets.WideL] == .1f && t.Shapes[EyeTargets.WideR] == .2f && t.Shapes[EyeTargets.SquintL] == .05f && t.Shapes[EyeTargets.SquintR] == 0f,
              "wide and squint to EyeWide/EyeSquint left and right");
        Check(t.Shapes[EyeTargets.BrowInnerUpL] == .3f && t.Shapes[EyeTargets.BrowOuterUpL] == .3f && t.Shapes[EyeTargets.BrowInnerUpR] == .35f
              && t.Shapes[EyeTargets.BrowLowererR] == .1f && t.Shapes[EyeTargets.BrowPinchR] == .1f && t.Shapes[EyeTargets.BrowLowererL] == 0f,
              "brow up to inner and outer up; brow down to lowerer and pinch");

        f.Flags &= ~(EyeFlags.HasWide | EyeFlags.HasBrow);
        EyeMapping.Map(f, t);
        Check(float.IsNaN(t.Shapes[EyeTargets.WideL]) && float.IsNaN(t.Shapes[EyeTargets.BrowPinchR]) && t.Shapes[EyeTargets.SquintL] == .05f,
              "a cleared has-flag leaves its shapes unprovided even though values are in the block");
        f.Flags &= ~EyeFlags.LeftPresent;
        EyeMapping.Map(f, t);
        Check(float.IsNaN(t.LeftGazeX) && float.IsNaN(t.OpenL) && float.IsNaN(t.PupilMmL) && float.IsNaN(t.Shapes[EyeTargets.SquintL]) && t.OpenR == .85f,
              "left eye not present: nothing for the left eye, the right eye still mapped");
        f.Flags |= EyeFlags.LeftPresent;
        f.OpenR = float.PositiveInfinity; f.RightGazeY = float.NaN; f.LeftGazeX = 1.5f; f.OpenL = -.2f; f.PupilMmR = float.NaN; f.PupilR = float.NaN;
        EyeMapping.Map(f, t);
        Check(float.IsNaN(t.OpenR) && float.IsNaN(t.RightGazeX) && float.IsNaN(t.RightGazeY) && float.IsNaN(t.PupilMmR), "infinity and NaN are not provided; a half-NaN gaze is dropped whole");
        Check(t.LeftGazeX == 1f && t.OpenL == 0f, "gaze clamped to [-1, 1], openness to [0, 1]");
    }

    /// <summary>The engine's gaze at ±30° through contract A and the module to what VRCFT hands VRChat (Vector2.ToYaw / ToPitch).</summary>
    static void EyeShmGaze30()
    {
        double Deg(double rad) => rad * 180 / Math.PI;
        var targets = new EyeTargets();
        var frame = new EyeFrame();
        var bytes = new byte[EyeShmLayout.Size];
        void Through(float ly, float lp, float ry, float rp, DreamAirEye.Eye.EyeConfig c = null)
        {
            var o = new DreamAirEye.Eye.EyeOutput { LeftYaw = ly, LeftPitch = lp, RightYaw = ry, RightPitch = rp, PresentL = true, PresentR = true, GazeValid = true,
                OpenL = 1, OpenR = 1, PupilL = float.NaN, PupilR = float.NaN, Frame = 9 };
            DreamAirEye.Eye.EyeShmBlock.FromOutput(o, c ?? new DreamAirEye.Eye.EyeConfig(), 1, "DreamAir").Encode(bytes);
            EyeShmLayout.Decode(bytes, frame);
            EyeMapping.Map(frame, targets);
        }
        // VRCFT: yaw = atan(x), pitch = −atan(y) (VRChat's pitch is positive down), so atan(y) is the pitch up.
        double Yaw(float x) => Deg(Math.Atan(x));
        double Up(float y) => Deg(Math.Atan(y));

        Through(30, -30, -30, 30);
        Check(Math.Abs(Yaw(targets.LeftGazeX) - 30) < 1e-3 && Math.Abs(Up(targets.LeftGazeY) + 30) < 1e-3 && Math.Abs(Yaw(targets.RightGazeX) + 30) < 1e-3 && Math.Abs(Up(targets.RightGazeY) - 30) < 1e-3
              && Math.Abs(targets.LeftGazeX) < .58f && Math.Abs(targets.RightGazeY) < .58f,
              "a ±30° gaze, each eye its own, reaches VRChat as ±30° (VRCFT gaze tan 30° = 0.577, well inside the module's ±1)");
        Check(Math.Abs(Deg(Math.Atan2(frame.LeftDirX, -frame.LeftDirZ)) - 30) < 1e-3 && Math.Abs(Deg(Math.Asin(frame.LeftDirY)) + 30) < 1e-3
              && Math.Abs(frame.LeftDirX * frame.LeftDirX + frame.LeftDirY * frame.LeftDirY + frame.LeftDirZ * frame.LeftDirZ - 1) < 1e-5 && frame.LeftDirZ < 0,
              "the driver's head-space direction at 30°: unit length, forward, yaw 30° and pitch −30°");
        Through(20, 10, -12.5f, -5);
        Check(Math.Abs(Yaw(targets.LeftGazeX) - 20) < 1e-3 && Math.Abs(Up(targets.LeftGazeY) - 10) < 1e-3 && Math.Abs(Yaw(targets.RightGazeX) + 12.5) < 1e-3 && Math.Abs(Up(targets.RightGazeY) + 5) < 1e-3,
              "smaller angles arrive unchanged too (no compression toward the edge)");
        Through(44, -44, 50, 60);
        Check(Yaw(targets.LeftGazeX) > 43.99 && Up(targets.LeftGazeY) < -43.99 && targets.RightGazeX == 1f && targets.RightGazeY == 1f,
              "the module's ±1 clamp sits at 45°: 44° passes, 50° and 60° stop at 45°");
        Through(30, 30, 30, 30, new DreamAirEye.Eye.EyeConfig { InvertX = true, InvertY = true });
        Check(Math.Abs(Yaw(targets.LeftGazeX) + 30) < 1e-3 && Math.Abs(Up(targets.LeftGazeY) + 30) < 1e-3, "invert_x and invert_y still flip it");
    }

    static void EyeShmTornReads()
    {
        string name = EyeShmTestName("torn");
        using (var mem = SharedMemory.Create(name, EyeShmLayout.Size))
        {
            var frame = new EyeFrame { Major = 1, Size = 256, Flags = (EyeFlags)0x7FF, Engine = 1, TypeKey = "DreamAir" };
            var block = new byte[EyeShmLayout.Size];
            EyeShmLayout.Encode(frame, block);
            Marshal.Copy(block, 0, mem.Pointer, EyeShmLayout.Size);
            bool stop = false; long written = 0;
            var writer = new Thread(() =>
            {
                uint seq = 0;
                for (int k = 1; !Volatile.Read(ref stop); k = k % 1000000 + 1)
                {
                    float v = k;
                    frame.Frame = k; frame.HeartbeatMs = Clock.TickMs();
                    frame.LeftGazeX = frame.LeftGazeY = frame.RightGazeX = frame.RightGazeY = frame.OpenL = frame.OpenR = frame.WideL = frame.WideR = v;
                    frame.SquintL = frame.SquintR = frame.PupilL = frame.PupilR = frame.PupilMmL = frame.PupilMmR = frame.BrowUpL = frame.BrowUpR = v;
                    frame.BrowDownL = frame.BrowDownR = frame.Vergence = frame.ConfL = frame.ConfR = v;
                    frame.LeftDirX = frame.LeftDirY = frame.LeftDirZ = frame.RightDirX = frame.RightDirY = frame.RightDirZ = v;
                    EyeShmLayout.Encode(frame, block);
                    Marshal.WriteInt32(mem.Pointer, EyeShmLayout.OffSeq, (int)++seq);   // odd: writing
                    Interlocked.MemoryBarrier();
                    Marshal.Copy(block, 16, mem.Pointer + 16, EyeShmLayout.Size - 16);
                    Interlocked.MemoryBarrier();
                    Marshal.WriteInt32(mem.Pointer, EyeShmLayout.OffSeq, (int)++seq);   // even: stable
                    written++;
                }
            }) { IsBackground = true };
            writer.Start();
            int ok = 0, torn = 0, bad = 0, distinct = 0; long last = -1;
            using (var r = new EyeShmReader(null, name))
            {
                var sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < 400)
                {
                    var res = r.Read();
                    if (res == EyeReadResult.Torn) { torn++; continue; }
                    if (res != EyeReadResult.Ok) continue;
                    ok++;
                    var g = r.Last; float v = g.Frame;
                    bool same = g.LeftGazeX == v && g.LeftGazeY == v && g.RightGazeX == v && g.RightGazeY == v && g.OpenL == v && g.OpenR == v && g.WideL == v
                        && g.WideR == v && g.SquintL == v && g.SquintR == v && g.PupilL == v && g.PupilR == v && g.PupilMmL == v && g.PupilMmR == v
                        && g.BrowUpL == v && g.BrowUpR == v && g.BrowDownL == v && g.BrowDownR == v && g.Vergence == v && g.ConfL == v && g.ConfR == v
                        && g.LeftDirX == v && g.LeftDirY == v && g.LeftDirZ == v && g.RightDirX == v && g.RightDirY == v && g.RightDirZ == v;
                    if (!same) bad++;
                    if (g.Frame != last) { distinct++; last = g.Frame; }
                }
            }
            Volatile.Write(ref stop, true); writer.Join();
            Console.WriteLine("    torn-read run: " + written + " frames written, " + ok + " reads Ok (" + distinct + " distinct), " + torn + " gave up after 3 tries, " + bad + " mixed");
            Check(bad == 0, "seqlock: no frame mixes two writes (" + ok + " reads against a writer at full speed)");
            Check(distinct > 50 && written > 10000, "the writer really ran during the reads (" + distinct + " distinct frames seen)");
        }
    }

    static void EyeShmStaleAndAbsent()
    {
        var logs = new List<string>();
        ulong now = 10000;
        string name = EyeShmTestName("absent");
        var r = new EyeShmReader(logs.Add, name, () => now);
        Check(r.Read() == EyeReadResult.Absent && r.OpenAttempts == 1 && logs.Count == 1 && logs[0] == EyeShmReader.NotRunningMessage,
              "no mapping: Absent, one log line \"" + EyeShmReader.NotRunningMessage + "\"");
        now = 10100; r.Read(); now = 10499; r.Read();
        Check(r.OpenAttempts == 1, "no retry of OpenExisting within 500 ms");
        now = 10500; r.Read(); now = 11000; r.Read();
        Check(r.OpenAttempts == 3 && logs.Count == 1, "retried every 500 ms without logging again");

        using (var mem = SharedMemory.Create(name, EyeShmLayout.Size))
        {
            var f = new EyeFrame { Major = 1, Size = 256, Flags = EyeFlags.Running | EyeFlags.Valid, Frame = 5, HeartbeatMs = 11200 };
            var b = new byte[EyeShmLayout.Size];
            void Put() { EyeShmLayout.Encode(f, b); Marshal.Copy(b, 0, mem.Pointer, b.Length); }
            Put();
            now = 11200; var early = r.Read();
            now = 11500; var res = r.Read();
            Check(early == EyeReadResult.Absent && res == EyeReadResult.Ok && r.IsOpen && logs.Count == 2, "mapping created: found at the next 500 ms retry, logged once");
            now = 11700; Check(r.Read() == EyeReadResult.Ok, "heartbeat 500 ms old: still fresh");
            now = 11701; Check(r.Read() == EyeReadResult.Stale, "heartbeat 501 ms old: stale");
            now = 11300; f.Flags = EyeFlags.Valid; Put();
            Check(r.Read() == EyeReadResult.Stale, "running flag clear: stale even with a fresh heartbeat");
            f.Flags = EyeFlags.Running; Put();
            Check(r.Read() == EyeReadResult.NotValid, "running but the frame not valid: NotValid (headset off, no tracking)");
            f.Flags = EyeFlags.Running | EyeFlags.Valid; f.HeartbeatMs = 11400; Put();
            Check(r.Read() == EyeReadResult.Ok, "a heartbeat slightly ahead of the reader's clock is fresh");
            b[0] = 0; Marshal.Copy(b, 0, mem.Pointer, 1);
            Check(r.Read() == EyeReadResult.BadHeader, "wrong magic: BadHeader");
            Put();
            Marshal.WriteInt32(mem.Pointer, EyeShmLayout.OffSeq, 3);
            Check(r.Read() == EyeReadResult.Torn && r.Last.HeartbeatMs == 11400, "writer stuck mid-frame (odd seq): Torn after 3 tries, previous frame kept");
            Marshal.WriteInt32(mem.Pointer, EyeShmLayout.OffSeq, 4);
            f.HeartbeatMs = 20000; Put();
            now = 20600; Check(r.Read() == EyeReadResult.Stale && r.IsOpen, "stale: kept open at first");
            now = 22601; r.Read();
            Check(!r.IsOpen, "stale for over 2 s: closed so a restarted the app's block is opened");
            now = 23101; f.HeartbeatMs = 23101; Put();
            Check(r.Read() == EyeReadResult.Ok && r.IsOpen, "reopened at the next retry");
        }
        r.Dispose();
    }

    static void EyeModuleStatusRoundTrip()
    {
        string name = EyeShmTestName("status");
        Check(ModuleStatusLayout.TryRead(name) == null, "no module: status null");
        using (var w = new ModuleStatusWriter(name))
        {
            var s = new ModuleStatus { Pid = 777, State = ModuleState.Receiving, HeartbeatMs = 123456789012, FramesRead = 98765,
                Conflicts = ModuleConflicts.EyeTrackVR | ModuleConflicts.BaballoniaEyes, Claims = ModuleClaims.Eye | ModuleClaims.EyeOffered | ModuleClaims.UsingEye };
            s.SetVersion("1.2.3");
            w.Write(s); w.Write(s);
            var back = ModuleStatusLayout.TryRead(name);
            Check(back != null && back.Major == 1 && back.Pid == 777 && back.State == ModuleState.Receiving && back.HeartbeatMs == 123456789012 && back.FramesRead == 98765
                  && back.Conflicts == (ModuleConflicts.EyeTrackVR | ModuleConflicts.BaballoniaEyes) && back.Claims == (ModuleClaims.Eye | ModuleClaims.EyeOffered | ModuleClaims.UsingEye)
                  && back.Version == "1.2.3", "contract B: every field round-trips");
            Check(ModuleStatusLayout.IsAlive(back, 123456789012 + 2000) && !ModuleStatusLayout.IsAlive(back, 123456789012 + 2001), "module alive while its heartbeat is within 2 s");
            var raw = new byte[ModuleStatusLayout.Size];
            ModuleStatusLayout.Encode(s, 4, raw);
            Check(raw[0] == 0x46 && raw[1] == 0x45 && raw[2] == 0x4D && raw[3] == 0x44 && BitConverter.ToUInt32(raw, 8) == 777 && BitConverter.ToUInt32(raw, 48) == 4,
                  "contract B bytes: FEMD, PID at 8, seq at 48");
        }
    }

    static void EyeShmOtherProcess()
    {
        // VRCFT 1.0.0 starts VRCFaceTracking.ModuleProcess with a plain Process.Start (asInvoker, same token, no
        // restricted token or AppContainer); so the module runs as the same user. Check a second, non-elevated process
        // of this user opens both blocks created with the user DACL, read-only, as the module and the app do.
        string a = EyeShmTestName("xproc-a"), b = EyeShmTestName("xproc-b");
        using (var memA = SharedMemory.Create(a, EyeShmLayout.Size))
        using (var w = new ModuleStatusWriter(b))
        {
            var bin = File.ReadAllBytes(Path.Combine(EyeVectorDir(), "contractA_v1.bin"));
            Marshal.Copy(bin, 0, memA.Pointer, bin.Length);
            w.Write(new ModuleStatus { Pid = 1 });
            string script = "foreach($n in @('" + a + "','" + b + "')){ $m=[IO.MemoryMappedFiles.MemoryMappedFile]::OpenExisting($n,[IO.MemoryMappedFiles.MemoryMappedFileRights]::Read); " +
                            "$v=$m.CreateViewAccessor(0,0,[IO.MemoryMappedFiles.MemoryMappedFileAccess]::Read); [Console]::WriteLine($v.ReadUInt32(0)) }";
            var psi = new ProcessStartInfo("powershell.exe", "-NoProfile -NonInteractive -Command \"" + script + "\"")
            { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            using (var p = Process.Start(psi))
            {
                string output = p.StandardOutput.ReadToEnd(), err = p.StandardError.ReadToEnd();
                p.WaitForExit(30000);
                var lines = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                Check(lines.Length == 2 && lines[0] == EyeShmLayout.Magic.ToString() && lines[1] == ModuleStatusLayout.Magic.ToString(),
                      "another process of this user opens contract A and B read-only (" + (output + err).Trim().Replace("\r\n", " | ") + ")");
            }
        }
        Check(SharedMemory.CurrentUserSddl().StartsWith("D:P(A;;GA;;;S-1-5-") && SharedMemory.CurrentUserSddl().Contains("(A;;GA;;;SY)"),
              "DACL: protected, full access for the user's SID and SYSTEM");
    }

    static void EyeModuleConflicts()
    {
        Check(ConflictScan.Classify("EyeTrackVR", @"C:\x\ETVRModule.dll") == ModuleConflicts.EyeTrackVR && ConflictScan.Classify(null, @"C:\x\ETVR.dll") == ModuleConflicts.EyeTrackVR,
              "EyeTrackVR recognised by name or DLL");
        Check(ConflictScan.Classify(null, @"C:\CustomLibs\DreamAirModule.dll") == ModuleConflicts.DreamAir && ConflictScan.Classify("Dream Air Eye Tracking", "") == ModuleConflicts.DreamAir,
              "the original's Dream Air module recognised (loose DLL or name)");
        Check(ConflictScan.Classify("Baballonia", @"C:\x\Baballonia.VRCFaceTracking.dll") == ModuleConflicts.BaballoniaEyes, "Baballonia flagged (it can supply eyes)");
        Check(ConflictScan.Classify("Pimax Eye Tracking", @"C:\x\PimaxEye.dll") == ModuleConflicts.Other, "another eye module: Other");
        Check(ConflictScan.Classify("Babble", @"C:\x\BabbleModule.dll") == ModuleConflicts.None, "a mouth-only module is not a conflict");
        Check(ConflictScan.Classify(DreamAirEyeModuleInfo.Name, @"C:\x\" + DreamAirEyeModuleInfo.ModuleId + @"\DreamAirEyeModule.dll") == ModuleConflicts.None, "The app's own module is never a conflict");

        string libs = Path.Combine(Path.GetTempPath(), "cn-customlibs-" + Guid.NewGuid().ToString("N").Substring(0, 6));
        try
        {
            Directory.CreateDirectory(Path.Combine(libs, "4d4b786f-e496-4df9-9421-dae811edff06"));
            File.WriteAllText(Path.Combine(libs, "4d4b786f-e496-4df9-9421-dae811edff06", "module.json"), "{ \"ModuleName\": \"EyeTrackVR\", \"DllFileName\": \"EyeTrackVR.dll\" }");
            Directory.CreateDirectory(Path.Combine(libs, DreamAirEyeModuleInfo.ModuleId));
            File.WriteAllText(Path.Combine(libs, DreamAirEyeModuleInfo.ModuleId, "module.json"), File.ReadAllText(Path.Combine(EyeVectorDir(), @"..\..\..\vrcft\DreamAirEyeModule\module.json")));
            Directory.CreateDirectory(Path.Combine(libs, "360b014b"));
            File.WriteAllText(Path.Combine(libs, "360b014b", "module.json"), "{ \"ModuleName\": \"Baballonia\", \"DllFileName\": \"Baballonia.VRCFaceTracking.dll\" }");
            File.WriteAllBytes(Path.Combine(libs, "DreamAirModule.dll"), new byte[0]);
            string Snapshot() => string.Join("|", Directory.GetFiles(libs, "*", SearchOption.AllDirectories).OrderBy(p => p).Select(p => p + ":" + File.ReadAllText(p)));
            string before = Snapshot();
            var found = ConflictScan.Installed(libs);
            Check(found.Count == 4 && found.Count(m => m.Kind != ModuleConflicts.None) == 3
                  && ConflictScan.Bits(found, false) == (ModuleConflicts.EyeTrackVR | ModuleConflicts.DreamAir | ModuleConflicts.BaballoniaEyes)
                  && ConflictScan.Bits(found) == ModuleConflicts.None,
                  "CustomLibs scan: EyeTrackVR, Baballonia and the loose Dream Air DLL found, ours not a conflict; installed-only is not running (" + string.Join(", ", found) + ")");
            Check(Snapshot() == before && Directory.GetFiles(libs, "*", SearchOption.AllDirectories).Length == 4, "the scan changes nothing in CustomLibs");
        }
        finally { try { Directory.Delete(libs, true); } catch { } }
        string me = ConflictScan.CommandLine(Process.GetCurrentProcess().Id);
        Check(me != null && me.IndexOf(Path.GetFileName(Process.GetCurrentProcess().MainModule.FileName), StringComparison.OrdinalIgnoreCase) >= 0,
              "a process's command line is read (as for --module-path)");
    }

    // VRCFT 1.0.0 gives the eye slot to whichever module's Init reply arrives first, so Initialize must not wait for the
    // other-module scan: it runs on a background task started by the first Step, and its warning is logged once per change.
    static void EyeModuleInitializeFast()
    {
        var logs = new List<string>();
        int scans = 0;
        ulong now = 100000;
        List<FoundModule> SlowScan()
        {
            Interlocked.Increment(ref scans);
            Thread.Sleep(600);
            return new List<FoundModule> { new FoundModule { Name = "EyeTrackVR", DllPath = @"C:\libs\4d4b\EyeTrackVR.dll", Running = true, Kind = ModuleConflicts.EyeTrackVR } };
        }
        string stat = EyeShmTestName("core-status");
        using (var core = new DreamAirEyeModuleCore(m => { lock (logs) logs.Add("I " + m); }, m => { lock (logs) logs.Add("W " + m); }, SlowScan, EyeShmTestName("core-eye"), stat, () => now))
        {
            var sw = Stopwatch.StartNew();
            var r = core.Initialize(true, true);
            long initMs = sw.ElapsedMilliseconds;
            Check(r.eyeSuccess && !r.expressionSuccess && initMs < 200 && Volatile.Read(ref scans) == 0,
                  "Initialize claims the eyes only and returns in " + initMs + " ms without scanning (the scan takes 600 ms)");
            var st = ModuleStatusLayout.TryRead(stat);
            Check(st != null && st.State == ModuleState.WaitingForApp && st.Claims == (ModuleClaims.Eye | ModuleClaims.EyeOffered | ModuleClaims.ExpressionOffered)
                  && st.Version == DreamAirEyeModuleInfo.Version, "Initialize writes the status block: waiting for the app, eye claimed, version " + DreamAirEyeModuleInfo.Version);
            sw.Restart();
            core.Step(false, false);
            long stepMs = sw.ElapsedMilliseconds;
            Check(stepMs < 200 && core.ScansStarted == 1, "the first update starts the scan in the background and returns in " + stepMs + " ms");
            sw.Restart();
            while (core.ScansCompleted == 0 && sw.ElapsedMilliseconds < 5000) { core.Step(false, false); Thread.Sleep(5); }
            Func<int> warnings = () => { lock (logs) return logs.Count(l => l.StartsWith("W ") && l.Contains("EyeTrackVR")); };
            Check(core.ScansCompleted == 1 && core.Status.Conflicts == ModuleConflicts.EyeTrackVR && warnings() == 1, "the scan's result reaches the status block and is logged once");
            now += DreamAirEyeModuleCore.ScanEveryMs;
            core.Step(false, false);
            sw.Restart();
            while (core.ScansCompleted == 1 && sw.ElapsedMilliseconds < 5000) { core.Step(false, false); Thread.Sleep(5); }
            Check(core.ScansStarted == 2 && core.ScansCompleted == 2 && warnings() == 1, "scanned again 10 s later; the same finding is not logged again");
            core.Step(true, false);
            Check(core.Status.State == ModuleState.EyeSlotTaken, "VRCFT active but the eyes went to another module: status says the eye slot is taken");
        }
        logs.Clear();
        using (var core = new DreamAirEyeModuleCore(m => logs.Add("I " + m), m => logs.Add("W " + m), () => new List<FoundModule>(), EyeShmTestName("core-eye2"), stat))
        {
            var r = core.Initialize(false, true);
            var st = ModuleStatusLayout.TryRead(stat);
            Check(!r.eyeSuccess && !r.expressionSuccess && logs.Contains("W " + DreamAirEyeModuleCore.EyeTakenMessage) && st != null && st.State == ModuleState.EyeSlotTaken,
                  "eyes not offered: (false, false), the warning logged, status says the eye slot is taken");
        }
    }

    // "Make Baballonia mouth only": the user's own action on Baballonia's BabbleConfig.json.
    static void EyeBabbleMouthOnly()
    {
        string Babble(string libs)
        {
            string dir = Path.Combine(libs, "360b014b-b57b-450f-8f12-9904618ff370");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "module.json"), "{ \"ModuleName\": \"VRCFT-Babble\", \"DllFileName\": \"VRCFaceTracking.Baballonia.dll\" }");
            File.WriteAllBytes(Path.Combine(dir, "VRCFaceTracking.Baballonia.dll"), new byte[0]);
            return Path.Combine(dir, ConflictScan.BabbleConfigFile);
        }
        ModuleConflicts Kind(string libs) => ConflictScan.Installed(libs).Single(m => m.Name == "VRCFT-Babble").Kind;
        string root = TempFolder("babble");
        try
        {
            // As on the user's PC: one line, with a BOM.
            string libs = Path.Combine(root, "a"), cfg = Babble(libs);
            byte[] bom = { 0xEF, 0xBB, 0xBF };
            byte[] original = bom.Concat(System.Text.Encoding.UTF8.GetBytes("{\"Host\":\"127.0.0.1\",\"Port\":8888,\"IsEyeSupported\":true,\"IsFaceSupported\":true}")).ToArray();
            File.WriteAllBytes(cfg, original);
            Check(VrcftModule.BabbleConfigClaimingEyes(libs) == cfg && Kind(libs) == ModuleConflicts.BaballoniaEyes, "Baballonia set to take the eyes: found, listed as an eye module");
            Check(VrcftModule.Advice(ConflictScan.Installed(libs).Single(m => m.Name == "VRCFT-Babble")).Contains("whichever module answers first"), "its note says VRCFaceTracking gives the eyes to whichever module answers first");

            var r = VrcftModule.MakeBabbleMouthOnly(libs, true);
            Check(!r.Ok && r.Message.Contains("Close VRCFaceTracking") && File.ReadAllBytes(cfg).SequenceEqual(original) && !File.Exists(cfg + ".bak"),
                  "VRCFaceTracking running: refused, nothing changed, no .bak");
            r = VrcftModule.MakeBabbleMouthOnly(libs, false);
            byte[] expected = bom.Concat(System.Text.Encoding.UTF8.GetBytes("{\"Host\":\"127.0.0.1\",\"Port\":8888,\"IsEyeSupported\":false,\"IsFaceSupported\":true}")).ToArray();
            Check(r.Ok && File.ReadAllBytes(cfg).SequenceEqual(expected), "IsEyeSupported set to false; every other key, the layout and the BOM kept");
            Check(File.Exists(cfg + ".bak") && File.ReadAllBytes(cfg + ".bak").SequenceEqual(original), "the old file kept as BabbleConfig.json.bak");
            Check(VrcftModule.BabbleConfigClaimingEyes(libs) == null && Kind(libs) == ModuleConflicts.None, "afterwards: no button, Baballonia no longer listed as an eye module");
            File.WriteAllText(cfg + ".bak", "marker");
            r = VrcftModule.MakeBabbleMouthOnly(libs, false);
            Check(r.Ok && r.Message.Contains("already") && File.ReadAllBytes(cfg).SequenceEqual(expected) && File.ReadAllText(cfg + ".bak") == "marker",
                  "already mouth only: nothing written, the .bak left alone");

            // Indented, CRLF, no BOM: only the one value changes.
            string libs2 = Path.Combine(root, "b"), cfg2 = Babble(libs2);
            string text = "{\r\n  \"Host\": \"127.0.0.1\",\r\n  \"Port\": 8888,\r\n  \"IsEyeSupported\" : true,\r\n  \"IsFaceSupported\": true\r\n}\r\n";
            File.WriteAllText(cfg2, text, new System.Text.UTF8Encoding(false));
            Check(VrcftModule.MakeBabbleMouthOnly(libs2, false).Ok && File.ReadAllText(cfg2) == text.Replace("\"IsEyeSupported\" : true", "\"IsEyeSupported\" : false")
                  && File.ReadAllBytes(cfg2)[0] == (byte)'{', "indented CRLF file without a BOM: only the value changes");

            string libs3 = Path.Combine(root, "c"); Directory.CreateDirectory(libs3);
            Check(!VrcftModule.MakeBabbleMouthOnly(libs3, false).Ok, "no Baballonia module: refused");
            Check(VrcftModule.Advice(new FoundModule { Name = "DreamAirModule", DllPath = @"C:\libs\DreamAirModule.dll", Kind = ModuleConflicts.DreamAir })
                  .Contains("claims eyes and mouth; remove it from CustomLibs"), "the original's loose Dream Air module: a note to remove it, no file action");
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }
}
