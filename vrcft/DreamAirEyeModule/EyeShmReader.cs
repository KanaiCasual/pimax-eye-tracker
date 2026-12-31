// The app's VRCFaceTracking module: the two shared-memory contracts between the app and the module.
//   Contract A  Local\DreamAirEye1        the app -> module, 256 bytes, eye data (reader here, field mapping to VRCFT).
//   Contract B  Local\DreamAirEyeModule1  module -> the app, 64 bytes, module status (writer and reader here).
// Pure .NET with no VRCFaceTracking types: compiled into the module (net10.0) and linked into the app's tests (net48),
// so the app can link this file to read contract B. New code, not derived from any other module.
using System;
using System.ComponentModel;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;

namespace DreamAirEye.Vrcft
{
    /// <summary>What the app's install button (slice S3) needs to know about the shipped module.</summary>
    public static class DreamAirEyeModuleInfo
    {
        /// <summary>Fixed VRCFT ModuleId; never change it (VRCFT installs to CustomLibs\&lt;ModuleId&gt;\).</summary>
        public const string ModuleId = "648fc7bb-9470-42fc-945c-14fac9630765";
        public const string Name = "Pimax Eye Tracker";
        public const string Version = "1.0.0";
        /// <summary>Target framework the shipped DLL is built for; build-module.ps1 refuses to build if VRCFT's differs.</summary>
        public const string Tfm = "net10.0";
        /// <summary>Older VRCFaceTracking lines (5.x runs on net7.0) get their own build of the module, shipped as
        /// DreamAirEye-VRCFT.&lt;tfm&gt;.zip beside the main zip.</summary>
        public static readonly string[] LegacyTfms = { "net7.0" };
        public const string DllFileName = "DreamAirEyeModule.dll";
        /// <summary>The prebuilt zip (module.json + DLL), relative to the payload root.</summary>
        public const string PayloadZip = @"eye\vrcft\DreamAirEye-VRCFT.zip";
    }

    [Flags]
    public enum EyeFlags : uint
    {
        None = 0,
        Running = 1 << 0,
        Valid = 1 << 1,
        LeftPresent = 1 << 2,
        RightPresent = 1 << 3,
        HasGaze = 1 << 4,
        HasOpenness = 1 << 5,
        HasWide = 1 << 6,
        HasSquint = 1 << 7,
        HasPupil = 1 << 8,
        HasBrow = 1 << 9,
        GazePerEye = 1 << 10,
    }

    /// <summary>One contract A block, decoded. Floats are NaN when the engine did not provide them.</summary>
    public sealed class EyeFrame
    {
        public ushort Major, Minor;
        public uint Size, Seq, Engine, WriterPid;
        public EyeFlags Flags;
        public long Frame;
        public ulong HeartbeatMs, SampleQpc, QpcFrequency;
        public float LeftGazeX, LeftGazeY, RightGazeX, RightGazeY;
        public float OpenL, OpenR, WideL, WideR, SquintL, SquintR;
        public float PupilL, PupilR, PupilMmL, PupilMmR;
        public float BrowUpL, BrowUpR, BrowDownL, BrowDownR;
        public float Vergence, ConfL, ConfR;
        public float LeftDirX, LeftDirY, LeftDirZ, RightDirX, RightDirY, RightDirZ;
        public string TypeKey = "";

        public bool Has(EyeFlags f) => (Flags & f) == f;
    }

    /// <summary>Contract A layout (design §10). Little-endian; a reader accepts any minor of major 1.</summary>
    public static class EyeShmLayout
    {
        public const string Name = @"Local\DreamAirEye1";
        public const int Size = 256;
        public const uint Magic = 0x45594546; // bytes 46 45 59 45, "FEYE"
        public const ushort Major = 1, Minor = 0;
        public const int OffMagic = 0, OffMajor = 4, OffMinor = 6, OffSize = 8, OffSeq = 12, OffFlags = 16, OffEngine = 20, OffPid = 24,
            OffFrame = 32, OffHeartbeat = 40, OffQpc = 48, OffQpcFreq = 56,
            OffGazeL = 64, OffGazeR = 72, OffOpen = 80, OffWide = 88, OffSquint = 96, OffPupil = 104, OffPupilMm = 112,
            OffBrowUp = 120, OffBrowDown = 128, OffVergence = 136, OffConf = 140, OffDirL = 148, OffDirR = 160,
            OffTypeKey = 200, TypeKeyBytes = 32;

        /// <summary>True if the block is a contract A block this reader understands.</summary>
        public static bool HeaderOk(byte[] b) =>
            BitConverter.ToUInt32(b, OffMagic) == Magic && BitConverter.ToUInt16(b, OffMajor) == Major && BitConverter.ToUInt32(b, OffSize) >= Size;

        public static void Decode(byte[] b, EyeFrame f)
        {
            f.Major = BitConverter.ToUInt16(b, OffMajor); f.Minor = BitConverter.ToUInt16(b, OffMinor);
            f.Size = BitConverter.ToUInt32(b, OffSize); f.Seq = BitConverter.ToUInt32(b, OffSeq);
            f.Flags = (EyeFlags)BitConverter.ToUInt32(b, OffFlags); f.Engine = BitConverter.ToUInt32(b, OffEngine);
            f.WriterPid = BitConverter.ToUInt32(b, OffPid); f.Frame = BitConverter.ToInt64(b, OffFrame);
            f.HeartbeatMs = BitConverter.ToUInt64(b, OffHeartbeat); f.SampleQpc = BitConverter.ToUInt64(b, OffQpc);
            f.QpcFrequency = BitConverter.ToUInt64(b, OffQpcFreq);
            f.LeftGazeX = F(b, OffGazeL); f.LeftGazeY = F(b, OffGazeL + 4); f.RightGazeX = F(b, OffGazeR); f.RightGazeY = F(b, OffGazeR + 4);
            f.OpenL = F(b, OffOpen); f.OpenR = F(b, OffOpen + 4); f.WideL = F(b, OffWide); f.WideR = F(b, OffWide + 4);
            f.SquintL = F(b, OffSquint); f.SquintR = F(b, OffSquint + 4); f.PupilL = F(b, OffPupil); f.PupilR = F(b, OffPupil + 4);
            f.PupilMmL = F(b, OffPupilMm); f.PupilMmR = F(b, OffPupilMm + 4); f.BrowUpL = F(b, OffBrowUp); f.BrowUpR = F(b, OffBrowUp + 4);
            f.BrowDownL = F(b, OffBrowDown); f.BrowDownR = F(b, OffBrowDown + 4); f.Vergence = F(b, OffVergence);
            f.ConfL = F(b, OffConf); f.ConfR = F(b, OffConf + 4);
            f.LeftDirX = F(b, OffDirL); f.LeftDirY = F(b, OffDirL + 4); f.LeftDirZ = F(b, OffDirL + 8);
            f.RightDirX = F(b, OffDirR); f.RightDirY = F(b, OffDirR + 4); f.RightDirZ = F(b, OffDirR + 8);
            int n = 0; while (n < TypeKeyBytes && b[OffTypeKey + n] != 0) n++;
            if (n != f.TypeKey.Length || !SameAscii(b, OffTypeKey, n, f.TypeKey)) f.TypeKey = System.Text.Encoding.UTF8.GetString(b, OffTypeKey, n);
        }

        /// <summary>Encodes a whole block (header included, seq as given, reserved bytes zero). For tests and reference writers.</summary>
        public static void Encode(EyeFrame f, byte[] b)
        {
            Array.Clear(b, 0, Size);
            U32(b, OffMagic, Magic); U16(b, OffMajor, f.Major); U16(b, OffMinor, f.Minor); U32(b, OffSize, f.Size);
            U32(b, OffSeq, f.Seq); U32(b, OffFlags, (uint)f.Flags); U32(b, OffEngine, f.Engine); U32(b, OffPid, f.WriterPid);
            U64(b, OffFrame, (ulong)f.Frame); U64(b, OffHeartbeat, f.HeartbeatMs); U64(b, OffQpc, f.SampleQpc); U64(b, OffQpcFreq, f.QpcFrequency);
            W(b, OffGazeL, f.LeftGazeX); W(b, OffGazeL + 4, f.LeftGazeY); W(b, OffGazeR, f.RightGazeX); W(b, OffGazeR + 4, f.RightGazeY);
            W(b, OffOpen, f.OpenL); W(b, OffOpen + 4, f.OpenR); W(b, OffWide, f.WideL); W(b, OffWide + 4, f.WideR);
            W(b, OffSquint, f.SquintL); W(b, OffSquint + 4, f.SquintR); W(b, OffPupil, f.PupilL); W(b, OffPupil + 4, f.PupilR);
            W(b, OffPupilMm, f.PupilMmL); W(b, OffPupilMm + 4, f.PupilMmR); W(b, OffBrowUp, f.BrowUpL); W(b, OffBrowUp + 4, f.BrowUpR);
            W(b, OffBrowDown, f.BrowDownL); W(b, OffBrowDown + 4, f.BrowDownR); W(b, OffVergence, f.Vergence);
            W(b, OffConf, f.ConfL); W(b, OffConf + 4, f.ConfR);
            W(b, OffDirL, f.LeftDirX); W(b, OffDirL + 4, f.LeftDirY); W(b, OffDirL + 8, f.LeftDirZ);
            W(b, OffDirR, f.RightDirX); W(b, OffDirR + 4, f.RightDirY); W(b, OffDirR + 8, f.RightDirZ);
            var key = System.Text.Encoding.UTF8.GetBytes(f.TypeKey ?? "");
            Buffer.BlockCopy(key, 0, b, OffTypeKey, Math.Min(key.Length, TypeKeyBytes - 1));
        }

        static bool SameAscii(byte[] b, int off, int n, string s) { for (int i = 0; i < n; i++) if (b[off + i] != s[i]) return false; return true; }
        /// <summary>f32 little-endian; every NaN is written as the canonical quiet NaN 0x7FC00000 (C#'s float.NaN is 0xFFC00000).</summary>
        internal static void W(byte[] b, int o, float v)
        {
            if (float.IsNaN(v)) U32(b, o, 0x7FC00000);
            else Buffer.BlockCopy(BitConverter.GetBytes(v), 0, b, o, 4);
        }
        static float F(byte[] b, int o) => BitConverter.ToSingle(b, o);
        internal static void U16(byte[] b, int o, ushort v) { b[o] = (byte)v; b[o + 1] = (byte)(v >> 8); }
        internal static void U32(byte[] b, int o, uint v) { for (int i = 0; i < 4; i++) b[o + i] = (byte)(v >> (8 * i)); }
        internal static void U64(byte[] b, int o, ulong v) { for (int i = 0; i < 8; i++) b[o + i] = (byte)(v >> (8 * i)); }
    }

    public enum EyeReadResult
    {
        /// <summary>The mapping does not exist (The app not running) or is not open yet; retried every 500 ms.</summary>
        Absent,
        /// <summary>Not a contract A block of major 1.</summary>
        BadHeader,
        /// <summary>The writer kept changing the block for 3 attempts; keep the previous frame.</summary>
        Torn,
        /// <summary>Heartbeat older than 500 ms, or the running flag is clear.</summary>
        Stale,
        /// <summary>Engine alive but this frame is not tracking (valid flag clear).</summary>
        NotValid,
        Ok,
    }

    /// <summary>
    /// Contract A reader. <see cref="Read"/> never throws for a missing mapping: it retries OpenExisting at most every
    /// 500 ms and logs "Pimax Eye Tracker is not running." once until the mapping appears. A block stale for more than
    /// 2 s is closed and reopened, so a restarted the app is picked up.
    /// </summary>
    public sealed class EyeShmReader : IDisposable
    {
        public const int RetryMs = 500, StaleMs = 500, ReopenAfterStaleMs = 2000, MaxAttempts = 3;
        public const string NotRunningMessage = "Pimax Eye Tracker is not running.";

        readonly string name;
        readonly Func<ulong> now;
        readonly Action<string> log;
        readonly byte[] buf = new byte[EyeShmLayout.Size];
        MemoryMappedFile map;
        MemoryMappedViewAccessor view;
        ulong nextOpen, staleSince;
        bool loggedAbsent, loggedHeader, loggedDenied;

        public EyeShmReader(Action<string> log = null, string name = EyeShmLayout.Name, Func<ulong> clock = null)
        {
            this.name = name; this.log = log ?? (_ => { }); now = clock ?? Clock.TickMs;
        }

        /// <summary>The last block read with a good header (only replaced after a consistent read).</summary>
        public EyeFrame Last { get; } = new EyeFrame();
        public bool IsOpen => view != null;
        public int OpenAttempts { get; private set; }
        public int TornReads { get; private set; }

        public EyeReadResult Read()
        {
            ulong t = now();
            if (view == null && !TryOpen(t)) return EyeReadResult.Absent;
            if (!ReadConsistent()) { TornReads++; return EyeReadResult.Torn; }
            if (!EyeShmLayout.HeaderOk(buf))
            {
                if (!loggedHeader) { log("Pimax Eye Tracker block has an unknown format; update the app or the module."); loggedHeader = true; }
                return EyeReadResult.BadHeader;
            }
            loggedHeader = false;
            EyeShmLayout.Decode(buf, Last);
            long age = (long)(t - Last.HeartbeatMs);
            if (!Last.Has(EyeFlags.Running) || age > StaleMs)
            {
                if (staleSince == 0) staleSince = t == 0 ? 1 : t;
                else if ((long)(t - staleSince) > ReopenAfterStaleMs) { Close(); nextOpen = t + RetryMs; }
                return EyeReadResult.Stale;
            }
            staleSince = 0;
            return Last.Has(EyeFlags.Valid) ? EyeReadResult.Ok : EyeReadResult.NotValid;
        }

        bool TryOpen(ulong t)
        {
            if (t < nextOpen) return false;
            nextOpen = t + RetryMs;
            OpenAttempts++;
            try
            {
                map = MemoryMappedFile.OpenExisting(name, MemoryMappedFileRights.Read);
                view = map.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
                if (view.Capacity < EyeShmLayout.Size) { Close(); return false; }
            }
            catch (FileNotFoundException) { Close(); NotRunning(); return false; }
            catch (UnauthorizedAccessException)
            {
                Close();
                if (!loggedDenied) { log("Pimax Eye Tracker memory is not readable by this process (access denied)."); loggedDenied = true; }
                return false;
            }
            catch (IOException) { Close(); NotRunning(); return false; }
            log(loggedAbsent || loggedDenied ? "Pimax Eye Tracker found." : "Connected to Pimax Eye Tracker.");
            loggedAbsent = loggedDenied = false; staleSince = 0;
            return true;
        }

        void NotRunning() { if (!loggedAbsent) { log(NotRunningMessage); loggedAbsent = true; } }

        // Seqlock: read seq; odd means the writer is mid-frame; copy; the frame is good if seq did not move. At most 3 tries.
        bool ReadConsistent()
        {
            for (int i = 0; i < MaxAttempts; i++)
            {
                uint s1 = view.ReadUInt32(EyeShmLayout.OffSeq);
                if ((s1 & 1) != 0) { Thread.SpinWait(64); continue; }
                Interlocked.MemoryBarrier();
                view.ReadArray(0, buf, 0, EyeShmLayout.Size);
                Interlocked.MemoryBarrier();
                if (view.ReadUInt32(EyeShmLayout.OffSeq) == s1) return true;
            }
            return false;
        }

        void Close()
        {
            view?.Dispose(); view = null;
            map?.Dispose(); map = null;
        }

        public void Dispose() => Close();
    }

    /// <summary>
    /// What the module hands to VRCFT, from one contract A frame. NaN = "do not provide" (the module then writes VRCFT's
    /// invalid sentinel so the field stays unset). Shapes are indexed like VRCFT's UnifiedExpressions 0..11, the eye
    /// and brow shapes that VRCFT carries with the eye slot.
    /// </summary>
    public sealed class EyeTargets
    {
        public const int SquintR = 0, SquintL = 1, WideR = 2, WideL = 3, BrowPinchR = 4, BrowPinchL = 5, BrowLowererR = 6, BrowLowererL = 7,
            BrowInnerUpR = 8, BrowInnerUpL = 9, BrowOuterUpR = 10, BrowOuterUpL = 11, ShapeCount = 12;
        public float LeftGazeX, LeftGazeY, RightGazeX, RightGazeY, OpenL, OpenR, PupilMmL, PupilMmR;
        public readonly float[] Shapes = new float[ShapeCount];
    }

    public static class EyeMapping
    {
        /// <summary>
        /// Field mapping (design §10). A value is provided only when its "has" flag is set, its eye is present and the
        /// value is finite. Gaze is clamped to [-1, 1]; openness and shapes to [0, 1]; pupil uses mm when provided,
        /// else 2 + 6·normalised. Brow up drives inner and outer up; brow down drives lowerer and pinch.
        /// </summary>
        public static void Map(EyeFrame f, EyeTargets t)
        {
            bool l = f.Has(EyeFlags.LeftPresent), r = f.Has(EyeFlags.RightPresent);
            bool gaze = f.Has(EyeFlags.HasGaze), open = f.Has(EyeFlags.HasOpenness), wide = f.Has(EyeFlags.HasWide),
                squint = f.Has(EyeFlags.HasSquint), pupil = f.Has(EyeFlags.HasPupil), brow = f.Has(EyeFlags.HasBrow);
            bool lg = l && gaze && Finite(f.LeftGazeX) && Finite(f.LeftGazeY), rg = r && gaze && Finite(f.RightGazeX) && Finite(f.RightGazeY);
            t.LeftGazeX = lg ? Clamp(f.LeftGazeX, -1, 1) : float.NaN; t.LeftGazeY = lg ? Clamp(f.LeftGazeY, -1, 1) : float.NaN;
            t.RightGazeX = rg ? Clamp(f.RightGazeX, -1, 1) : float.NaN; t.RightGazeY = rg ? Clamp(f.RightGazeY, -1, 1) : float.NaN;
            t.OpenL = Unit(l && open, f.OpenL); t.OpenR = Unit(r && open, f.OpenR);
            t.PupilMmL = Pupil(l && pupil, f.PupilMmL, f.PupilL); t.PupilMmR = Pupil(r && pupil, f.PupilMmR, f.PupilR);
            var s = t.Shapes;
            s[EyeTargets.WideL] = Unit(l && wide, f.WideL); s[EyeTargets.WideR] = Unit(r && wide, f.WideR);
            s[EyeTargets.SquintL] = Unit(l && squint, f.SquintL); s[EyeTargets.SquintR] = Unit(r && squint, f.SquintR);
            s[EyeTargets.BrowInnerUpL] = s[EyeTargets.BrowOuterUpL] = Unit(l && brow, f.BrowUpL);
            s[EyeTargets.BrowInnerUpR] = s[EyeTargets.BrowOuterUpR] = Unit(r && brow, f.BrowUpR);
            s[EyeTargets.BrowLowererL] = s[EyeTargets.BrowPinchL] = Unit(l && brow, f.BrowDownL);
            s[EyeTargets.BrowLowererR] = s[EyeTargets.BrowPinchR] = Unit(r && brow, f.BrowDownR);
        }

        static bool Finite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);
        static float Clamp(float v, float lo, float hi) => v < lo ? lo : v > hi ? hi : v;
        static float Unit(bool ok, float v) => ok && Finite(v) ? Clamp(v, 0, 1) : float.NaN;
        static float Pupil(bool ok, float mm, float norm) =>
            !ok ? float.NaN : Finite(mm) && mm > 0 ? mm : Finite(norm) ? 2f + 6f * Clamp(norm, 0, 1) : float.NaN;
    }

    // ------------------------------------------------------------------ contract B

    public enum ModuleState : uint { Starting = 0, WaitingForApp = 1, Receiving = 2, EyeSlotTaken = 3, Stale = 4 }

    [Flags]
    public enum ModuleConflicts : uint { None = 0, SRanibro = 1, EyeTrackVR = 2, DreamAir = 4, BaballoniaEyes = 8, Other = 16 }

    [Flags]
    public enum ModuleClaims : uint
    {
        None = 0,
        /// <summary>The module claimed the eye slot (Initialize returned eyeSuccess).</summary>
        Eye = 1,
        /// <summary>The module claimed the expression slot (never, see DreamAirEyeModule).</summary>
        Expression = 2,
        /// <summary>VRCFT offered the eye slot (eyeAvailable).</summary>
        EyeOffered = 4,
        /// <summary>VRCFT offered the expression slot (expressionAvailable).</summary>
        ExpressionOffered = 8,
        /// <summary>VRCFT confirmed the module is the active eye source (ModuleInformation.UsingEye).</summary>
        UsingEye = 16,
    }

    public sealed class ModuleStatus
    {
        public ushort Major = ModuleStatusLayout.Major, Minor = ModuleStatusLayout.Minor;
        public uint Pid;
        public ModuleState State;
        public ulong HeartbeatMs, FramesRead;
        public ModuleConflicts Conflicts;
        public ModuleClaims Claims;
        public ushort VersionMajor, VersionMinor, VersionPatch;
        public string Version => VersionMajor + "." + VersionMinor + "." + VersionPatch;

        public void SetVersion(string v)
        {
            var p = v.Split('.');
            VersionMajor = p.Length > 0 ? ushort.Parse(p[0]) : (ushort)0;
            VersionMinor = p.Length > 1 ? ushort.Parse(p[1]) : (ushort)0;
            VersionPatch = p.Length > 2 ? ushort.Parse(p[2]) : (ushort)0;
        }
    }

    /// <summary>
    /// Contract B layout, 64 bytes little-endian:
    /// 0 u32 magic "FEMD" (46 45 4D 44) | 4 u16 major 1, u16 minor 0 | 8 u32 module PID | 12 u32 state |
    /// 16 u64 heartbeat (GetTickCount64 ms) | 24 u64 frames read | 32 u32 conflict bits | 36 u32 claim bits |
    /// 40 u16×3 module version | 46 u16 reserved | 48 u32 seq (seqlock, odd while writing) | 52..63 reserved, zero.
    /// The app treats the module as gone when the heartbeat (stamped at least every 500 ms) is older than 2 s.
    /// </summary>
    public static class ModuleStatusLayout
    {
        public const string Name = @"Local\DreamAirEyeModule1";
        public const int Size = 64;
        public const uint Magic = 0x444D4546; // bytes 46 45 4D 44, "FEMD"
        public const ushort Major = 1, Minor = 0;
        public const int OffMagic = 0, OffMajor = 4, OffMinor = 6, OffPid = 8, OffState = 12, OffHeartbeat = 16, OffFrames = 24,
            OffConflicts = 32, OffClaims = 36, OffVersion = 40, OffSeq = 48;
        public const int GoneAfterMs = 2000;

        public static void Encode(ModuleStatus s, uint seq, byte[] b)
        {
            Array.Clear(b, 0, Size);
            EyeShmLayout.U32(b, OffMagic, Magic); EyeShmLayout.U16(b, OffMajor, s.Major); EyeShmLayout.U16(b, OffMinor, s.Minor);
            EyeShmLayout.U32(b, OffPid, s.Pid); EyeShmLayout.U32(b, OffState, (uint)s.State);
            EyeShmLayout.U64(b, OffHeartbeat, s.HeartbeatMs); EyeShmLayout.U64(b, OffFrames, s.FramesRead);
            EyeShmLayout.U32(b, OffConflicts, (uint)s.Conflicts); EyeShmLayout.U32(b, OffClaims, (uint)s.Claims);
            EyeShmLayout.U16(b, OffVersion, s.VersionMajor); EyeShmLayout.U16(b, OffVersion + 2, s.VersionMinor); EyeShmLayout.U16(b, OffVersion + 4, s.VersionPatch);
            EyeShmLayout.U32(b, OffSeq, seq);
        }

        public static bool TryDecode(byte[] b, out ModuleStatus s)
        {
            s = null;
            if (BitConverter.ToUInt32(b, OffMagic) != Magic || BitConverter.ToUInt16(b, OffMajor) != Major) return false;
            s = new ModuleStatus
            {
                Major = BitConverter.ToUInt16(b, OffMajor), Minor = BitConverter.ToUInt16(b, OffMinor),
                Pid = BitConverter.ToUInt32(b, OffPid), State = (ModuleState)BitConverter.ToUInt32(b, OffState),
                HeartbeatMs = BitConverter.ToUInt64(b, OffHeartbeat), FramesRead = BitConverter.ToUInt64(b, OffFrames),
                Conflicts = (ModuleConflicts)BitConverter.ToUInt32(b, OffConflicts), Claims = (ModuleClaims)BitConverter.ToUInt32(b, OffClaims),
                VersionMajor = BitConverter.ToUInt16(b, OffVersion), VersionMinor = BitConverter.ToUInt16(b, OffVersion + 2),
                VersionPatch = BitConverter.ToUInt16(b, OffVersion + 4),
            };
            return true;
        }

        /// <summary>The app's side: one consistent snapshot of the status block, or null if the module has not created it.</summary>
        public static ModuleStatus TryRead(string name = Name)
        {
            try
            {
                using (var map = MemoryMappedFile.OpenExisting(name, MemoryMappedFileRights.Read))
                using (var view = map.CreateViewAccessor(0, Size, MemoryMappedFileAccess.Read))
                {
                    var b = new byte[Size];
                    for (int i = 0; i < 3; i++)
                    {
                        uint s1 = view.ReadUInt32(OffSeq);
                        if ((s1 & 1) != 0) { Thread.SpinWait(64); continue; }
                        Interlocked.MemoryBarrier();
                        view.ReadArray(0, b, 0, Size);
                        Interlocked.MemoryBarrier();
                        if (view.ReadUInt32(OffSeq) == s1) return TryDecode(b, out var s) ? s : null;
                    }
                    return null;
                }
            }
            catch (FileNotFoundException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (IOException) { return null; }
        }

        /// <summary>True when the status is fresh (heartbeat within <see cref="GoneAfterMs"/>) at tick <paramref name="nowMs"/>.</summary>
        public static bool IsAlive(ModuleStatus s, ulong nowMs) => s != null && (long)(nowMs - s.HeartbeatMs) <= GoneAfterMs;
    }

    /// <summary>The module's contract B writer: creates the block with the user-only DACL and writes it under a seqlock.</summary>
    public sealed class ModuleStatusWriter : IDisposable
    {
        readonly SharedMemory mem;
        readonly byte[] buf = new byte[ModuleStatusLayout.Size];
        uint seq;

        public ModuleStatusWriter(string name = ModuleStatusLayout.Name) { mem = SharedMemory.Create(name, ModuleStatusLayout.Size); }

        public void Write(ModuleStatus s)
        {
            ModuleStatusLayout.Encode(s, 0, buf);
            seq += 1; Marshal.WriteInt32(mem.Pointer, ModuleStatusLayout.OffSeq, (int)seq); // odd: writing
            Interlocked.MemoryBarrier();
            Marshal.Copy(buf, 0, mem.Pointer, ModuleStatusLayout.OffSeq);
            Marshal.Copy(buf, ModuleStatusLayout.OffSeq + 4, mem.Pointer + ModuleStatusLayout.OffSeq + 4, ModuleStatusLayout.Size - ModuleStatusLayout.OffSeq - 4);
            Interlocked.MemoryBarrier();
            seq += 1; Marshal.WriteInt32(mem.Pointer, ModuleStatusLayout.OffSeq, (int)seq); // even: stable
        }

        public void Dispose() => mem.Dispose();
    }

    /// <summary>
    /// A named page-file mapping with an explicit DACL: full access for the current user's SID and SYSTEM, read for
    /// Administrators. So a reader of the same user opens it whether or not either side is elevated (an elevated
    /// creator's default DACL would otherwise grant only Administrators and SYSTEM). Works on net48 and net10.
    /// </summary>
    public sealed class SharedMemory : IDisposable
    {
        public IntPtr Pointer { get; private set; }
        IntPtr handle;

        public static string Sddl(string userSid) => "D:P(A;;GA;;;" + userSid + ")(A;;GA;;;SY)(A;;GR;;;BA)";
        public static string CurrentUserSddl()
        {
            using (var id = WindowsIdentity.GetCurrent()) return Sddl(id.User.Value);
        }

        public static SharedMemory Create(string name, int size)
        {
            if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(CurrentUserSddl(), 1, out IntPtr sd, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                var sa = new SECURITY_ATTRIBUTES { nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(), lpSecurityDescriptor = sd };
                var h = CreateFileMappingW(new IntPtr(-1), ref sa, 0x04 /*PAGE_READWRITE*/, 0, (uint)size, name);
                if (h == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
                var p = MapViewOfFile(h, 0x0002 | 0x0004 /*FILE_MAP_WRITE|READ*/, 0, 0, (UIntPtr)(uint)size);
                if (p == IntPtr.Zero) { int e = Marshal.GetLastWin32Error(); CloseHandle(h); throw new Win32Exception(e); }
                return new SharedMemory { handle = h, Pointer = p };
            }
            finally { LocalFree(sd); }
        }

        public void Dispose()
        {
            if (Pointer != IntPtr.Zero) { UnmapViewOfFile(Pointer); Pointer = IntPtr.Zero; }
            if (handle != IntPtr.Zero) { CloseHandle(handle); handle = IntPtr.Zero; }
        }

        [StructLayout(LayoutKind.Sequential)]
        struct SECURITY_ATTRIBUTES { public int nLength; public IntPtr lpSecurityDescriptor; public int bInheritHandle; }

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string sddl, uint revision, out IntPtr sd, IntPtr size);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr CreateFileMappingW(IntPtr file, ref SECURITY_ATTRIBUTES sa, uint protect, uint sizeHigh, uint sizeLow, string name);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr MapViewOfFile(IntPtr map, uint access, uint offHigh, uint offLow, UIntPtr bytes);
        [DllImport("kernel32.dll")] static extern bool UnmapViewOfFile(IntPtr p);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr p);
    }

    public static class Clock
    {
        /// <summary>GetTickCount64: the clock both contracts stamp heartbeats with.</summary>
        public static ulong TickMs() => GetTickCount64();
        [DllImport("kernel32.dll")] static extern ulong GetTickCount64();
    }
}
