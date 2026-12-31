// Eye tracking engine, contract A writer: Local\DreamAirEye1, the eye data the app's VRCFaceTracking module reads (design §10).
using System;
using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;

namespace DreamAirEye.Eye
{
    /// <summary>One contract A block (256 bytes, little-endian). Floats NaN = not provided.</summary>
    public sealed class EyeShmBlock
    {
        public const int Size = 256, TypeKeyOffset = 200, TypeKeyBytes = 32;
        public const uint Magic = 0x45594546; // "FEYE"
        public const ushort Major = 1, Minor = 0;

        [Flags]
        public enum Flag : uint
        {
            Running = 1 << 0, Valid = 1 << 1, LeftPresent = 1 << 2, RightPresent = 1 << 3, HasGaze = 1 << 4, HasOpenness = 1 << 5,
            HasWide = 1 << 6, HasSquint = 1 << 7, HasPupil = 1 << 8, HasBrow = 1 << 9, GazePerEye = 1 << 10,
        }

        public uint Seq;
        public Flag Flags;
        /// <summary>0 none, 1 CNN (every headset with eye cameras).</summary>
        public uint Engine;
        public uint WriterPid;
        public long Frame;
        public ulong HeartbeatMs, SampleQpc, QpcFrequency;
        public float LeftGazeX = float.NaN, LeftGazeY = float.NaN, RightGazeX = float.NaN, RightGazeY = float.NaN;
        public float OpenL = float.NaN, OpenR = float.NaN, WideL = float.NaN, WideR = float.NaN, SquintL = float.NaN, SquintR = float.NaN;
        public float PupilL = float.NaN, PupilR = float.NaN, PupilMmL = float.NaN, PupilMmR = float.NaN;
        public float BrowUpL = float.NaN, BrowUpR = float.NaN, BrowDownL = float.NaN, BrowDownR = float.NaN;
        public float Vergence = float.NaN, ConfL = float.NaN, ConfR = float.NaN;
        public float LeftDirX = float.NaN, LeftDirY = float.NaN, LeftDirZ = float.NaN, RightDirX = float.NaN, RightDirY = float.NaN, RightDirZ = float.NaN;
        public string TypeKey = "";

        public EyeShmBlock Clone() => (EyeShmBlock)MemberwiseClone();

        /// <summary>The whole block into b[0..256): header, <see cref="Seq"/> as set, reserved bytes zero, NaN as 0x7FC00000.</summary>
        public void Encode(byte[] b)
        {
            Array.Clear(b, 0, Size);
            U32(b, 0, Magic); U16(b, 4, Major); U16(b, 6, Minor); U32(b, 8, Size);
            U32(b, 12, Seq); U32(b, 16, (uint)Flags); U32(b, 20, Engine); U32(b, 24, WriterPid);
            U64(b, 32, (ulong)Frame); U64(b, 40, HeartbeatMs); U64(b, 48, SampleQpc); U64(b, 56, QpcFrequency);
            F(b, 64, LeftGazeX); F(b, 68, LeftGazeY); F(b, 72, RightGazeX); F(b, 76, RightGazeY);
            F(b, 80, OpenL); F(b, 84, OpenR); F(b, 88, WideL); F(b, 92, WideR); F(b, 96, SquintL); F(b, 100, SquintR);
            F(b, 104, PupilL); F(b, 108, PupilR); F(b, 112, PupilMmL); F(b, 116, PupilMmR);
            F(b, 120, BrowUpL); F(b, 124, BrowUpR); F(b, 128, BrowDownL); F(b, 132, BrowDownR);
            F(b, 136, Vergence); F(b, 140, ConfL); F(b, 144, ConfR);
            F(b, 148, LeftDirX); F(b, 152, LeftDirY); F(b, 156, LeftDirZ); F(b, 160, RightDirX); F(b, 164, RightDirY); F(b, 168, RightDirZ);
            var key = Encoding.UTF8.GetBytes(TypeKey ?? "");
            Buffer.BlockCopy(key, 0, b, TypeKeyOffset, Math.Min(key.Length, TypeKeyBytes - 1)); // always NUL-terminated
        }

        static void F(byte[] b, int o, float v)
        {
            if (float.IsNaN(v)) U32(b, o, 0x7FC00000);
            else U32(b, o, (uint)BitConverter.ToInt32(BitConverter.GetBytes(v), 0));
        }
        static void U16(byte[] b, int o, ushort v) { b[o] = (byte)v; b[o + 1] = (byte)(v >> 8); }
        static void U32(byte[] b, int o, uint v) { for (int i = 0; i < 4; i++) b[o + i] = (byte)(v >> (8 * i)); }
        static void U64(byte[] b, int o, ulong v) { for (int i = 0; i < 8; i++) b[o + i] = (byte)(v >> (8 * i)); }

        /// <summary>
        /// The CNN engine's frame as a block. VRCFT gaze <c>(tan y, tan p)</c> uses gaze_gain (angles clamped to ±80°) and invert_x /
        /// invert_y; the unit directions are the plain head-space gaze. VRCFT turns Eye.Gaze into VRChat's eye angles with atan
        /// (Vector2.ToYaw / ToPitch for /tracking/eye/LeftRightPitchYaw), so a 30° gaze reaches VRChat as 30°; the original's packet
        /// sent <c>(cos p·sin y, sin p)</c>, which arrived as 26.6°. The module clamps to ±1, which is ±45°. Gaze is NaN
        /// while <see cref="EyeOutput.GazeValid"/> is false or no eye is present; brows are NaN while brow_gain is 0, pupils
        /// while the output has none.
        /// </summary>
        public static EyeShmBlock FromOutput(in EyeOutput o, EyeConfig c, uint engine, string typeKey, bool gazePerEye = true)
        {
            var b = new EyeShmBlock { Engine = engine, TypeKey = typeKey, Frame = o.Frame, QpcFrequency = (ulong)Stopwatch.Frequency };
            b.SampleQpc = (ulong)Math.Max(0, Math.Round(o.T * Stopwatch.Frequency));
            bool any = o.PresentL || o.PresentR, gaze = any && o.GazeValid;
            Flag f = 0;
            if (any) f |= Flag.Valid | Flag.HasOpenness | Flag.HasSquint | Flag.HasWide;
            if (o.PresentL) f |= Flag.LeftPresent;
            if (o.PresentR) f |= Flag.RightPresent;
            if (gaze) f |= Flag.HasGaze;
            if (gazePerEye) f |= Flag.GazePerEye;
            if (gaze)
            {
                double sx = c.InvertX ? -1 : 1, sy = c.InvertY ? -1 : 1;
                Vrcft(o.LeftYaw, o.LeftPitch, c.GazeGain, sx, sy, out b.LeftGazeX, out b.LeftGazeY);
                Vrcft(o.RightYaw, o.RightPitch, c.GazeGain, sx, sy, out b.RightGazeX, out b.RightGazeY);
                EyeOutputs.Direction(o.LeftYaw, o.LeftPitch, out b.LeftDirX, out b.LeftDirY, out b.LeftDirZ);
                EyeOutputs.Direction(o.RightYaw, o.RightPitch, out b.RightDirX, out b.RightDirY, out b.RightDirZ);
                b.Vergence = o.Vergence;
            }
            if (any)
            {
                b.OpenL = o.OpenL; b.OpenR = o.OpenR; b.WideL = o.WideL; b.WideR = o.WideR; b.SquintL = o.SquintL; b.SquintR = o.SquintR;
                b.ConfL = o.ConfL; b.ConfR = o.ConfR;
                if (!float.IsNaN(o.PupilL) || !float.IsNaN(o.PupilR)) { f |= Flag.HasPupil; b.PupilL = o.PupilL; b.PupilR = o.PupilR; }
                if (c.BrowGain > 0) { f |= Flag.HasBrow; b.BrowUpL = o.BrowUpL; b.BrowUpR = o.BrowUpR; b.BrowDownL = o.BrowDownL; b.BrowDownR = o.BrowDownR; }
            }
            b.Flags = f;
            return b;
        }

        static void Vrcft(double yawDeg, double pitchDeg, double gain, double sx, double sy, out float x, out float y)
        {
            double yr = Math.Max(-80, Math.Min(80, gain * yawDeg)) * Math.PI / 180, pr = Math.Max(-80, Math.Min(80, gain * pitchDeg)) * Math.PI / 180;
            x = (float)(sx * Math.Tan(yr));
            y = (float)(sy * Math.Tan(pr));
        }
    }

    /// <summary>
    /// The contract A writer. Seqlock: seq odd while writing, even when stable. A heartbeat thread restamps the block every 30 ms or so even
    /// without frames; a frame older than <see cref="StaleFrameMs"/> loses its valid flag. The mapping's DACL grants the current
    /// user (and SYSTEM) full access and Administrators read, so the module opens it whether or not the app runs elevated.
    /// </summary>
    public sealed class EyeShm : IEyeSink, IDisposable
    {
        public const string DefaultName = "Local\\DreamAirEye1";
        /// <summary>Restamp after this long without a write (checked every 10 ms; with Windows' 15.6 ms ticks that is about 30 Hz, contract A needs 20).</summary>
        public const int HeartbeatMs = 30, StaleFrameMs = 250;

        [DllImport("kernel32")] static extern ulong GetTickCount64();

        readonly MemoryMappedFile map;
        readonly MemoryMappedViewAccessor view;
        readonly object gate = new object();
        readonly byte[] buf = new byte[EyeShmBlock.Size];
        readonly Thread thread;
        readonly ManualResetEventSlim stop = new ManualResetEventSlim();
        EyeShmBlock current;
        uint seq;
        ulong lastFrameMs, lastWriteMs;
        bool running, disposed;

        /// <summary>Settings for <see cref="Send"/> (gaze gain, inversion, brows).</summary>
        public EyeConfig Config;
        public uint Engine;
        public string TypeKey;
        public bool GazePerEye = true;
        /// <summary>Blocks written so far (frames and heartbeats).</summary>
        public long Writes { get; private set; }

        public EyeShm(string typeKey, uint engine, EyeConfig config, string name = DefaultName)
        {
            TypeKey = typeKey ?? ""; Engine = engine; Config = config ?? new EyeConfig();
            var sec = new MemoryMappedFileSecurity();
            string user = WindowsIdentity.GetCurrent().User.Value;
            sec.SetSecurityDescriptorSddlForm("D:P(A;;GA;;;" + user + ")(A;;GA;;;SY)(A;;GR;;;BA)");
            map = MemoryMappedFile.CreateOrOpen(name, EyeShmBlock.Size, MemoryMappedFileAccess.ReadWrite, MemoryMappedFileOptions.None, sec, System.IO.HandleInheritability.None);
            view = map.CreateViewAccessor(0, EyeShmBlock.Size, MemoryMappedFileAccess.ReadWrite);
            current = new EyeShmBlock { Engine = engine, TypeKey = TypeKey, WriterPid = (uint)Process.GetCurrentProcess().Id, QpcFrequency = (ulong)Stopwatch.Frequency };
            lock (gate) WriteLocked();
            thread = new Thread(Beat) { IsBackground = true, Name = "DreamAirEye1 heartbeat", Priority = ThreadPriority.AboveNormal };
            thread.Start();
        }

        /// <summary>Engine alive (flag bit 0). Clearing it also clears the frame's valid flag.</summary>
        public bool Running
        {
            get { lock (gate) return running; }
            set { lock (gate) { running = value; if (!value) current.Flags &= ~EyeShmBlock.Flag.Valid; WriteLocked(); } }
        }

        public void Send(in EyeOutput o)
        {
            var b = EyeShmBlock.FromOutput(o, Config, Engine, TypeKey, GazePerEye);
            Write(b);
        }

        /// <summary>A whole frame from any engine (S6 writes its own with engine 2). Seq, PID, heartbeat and the running flag are set here.</summary>
        public void Write(EyeShmBlock b)
        {
            lock (gate)
            {
                if (disposed) return;
                current = b.Clone();
                current.WriterPid = (uint)Process.GetCurrentProcess().Id;
                if (current.QpcFrequency == 0) current.QpcFrequency = (ulong)Stopwatch.Frequency;
                lastFrameMs = GetTickCount64();
                WriteLocked();
            }
        }

        void WriteLocked()
        {
            if (disposed) return;
            ulong now = GetTickCount64();
            if (running) current.Flags |= EyeShmBlock.Flag.Running; else current.Flags &= ~EyeShmBlock.Flag.Running;
            if (now - lastFrameMs > StaleFrameMs) current.Flags &= ~EyeShmBlock.Flag.Valid;
            current.HeartbeatMs = now;
            seq |= 1;                       // odd: writing
            current.Seq = seq;
            current.Encode(buf);
            view.Write(12, seq);
            Thread.MemoryBarrier();
            view.WriteArray(0, buf, 0, 12);
            view.WriteArray(16, buf, 16, EyeShmBlock.Size - 16);
            Thread.MemoryBarrier();
            seq++;                          // even: stable
            view.Write(12, seq);
            lastWriteMs = now;
            Writes++;
        }

        void Beat()
        {
            while (!stop.Wait(10))
            {
                lock (gate)
                {
                    if (disposed) return;
                    if (GetTickCount64() - lastWriteMs >= HeartbeatMs) WriteLocked();
                }
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (disposed) return;
                running = false;
                current.Flags &= ~(EyeShmBlock.Flag.Valid | EyeShmBlock.Flag.Running);
                WriteLocked();
                disposed = true;
            }
            stop.Set();
            thread.Join(1000);
            view.Dispose();
            map.Dispose();
            stop.Dispose();
        }
    }
}
