// Eye tracking engine, outputs: the gaze direction and the optional EyeTrackVR OSC (the app's VRCFT module
// reads the engine's contract A block, EyeShm.cs). The ETVR mapping is ported from Dream Air Eye Tracking (eyetrack/live.py
// to_etvr, eyetrack/osc.py), Copyright (C) 2026 Venti FBT LLC, used with the author's permission. See ATTRIBUTION.txt.
using System;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace DreamAirEye.Eye
{
    /// <summary>A consumer of processed frames, called on the engine thread once per frame. Must not block; send errors are ignored.</summary>
    public interface IEyeSink
    {
        void Send(in EyeOutput o);
    }

    public static class EyeOutputs
    {
        /// <summary>Head-space unit direction (x right, y up, −z forward) of a gaze in degrees: (cos p·sin y, sin p, −cos p·cos y).</summary>
        public static void Direction(double yawDeg, double pitchDeg, out float x, out float y, out float z)
        {
            double yr = yawDeg * Math.PI / 180, pr = pitchDeg * Math.PI / 180;
            x = (float)(Math.Cos(pr) * Math.Sin(yr));
            y = (float)Math.Sin(pr);
            z = (float)(-Math.Cos(pr) * Math.Cos(yr));
        }

        static void Be32(byte[] b, int o, uint v) { b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v; }
        static void BeF(byte[] b, int o, float v) => Be32(b, o, (uint)BitConverter.ToInt32(BitConverter.GetBytes(v), 0));

        /// <summary>Writes an OSC string (NUL-terminated, padded to 4 bytes) at o; returns the next offset.</summary>
        static int OscString(byte[] b, int o, string s)
        {
            int n = Encoding.ASCII.GetBytes(s, 0, s.Length, b, o);
            int end = o + ((n + 4) & ~3);
            for (int i = o + n; i < end; i++) b[i] = 0;
            return end;
        }

        /// <summary>One OSC message with a single float argument (osc.py's message(address, f)). Returns the length.</summary>
        public static int OscFloat(byte[] b, string address, float v)
        {
            int o = OscString(b, 0, address);
            o = OscString(b, o, ",f");
            BeF(b, o, v);
            return o + 4;
        }

        public static readonly string[] EtvrNames =
            { "EyeLeftX", "EyeLeftY", "EyeRightX", "EyeRightY", "EyeLidLeft", "EyeLidRight", "EyeSquintLeft", "EyeSquintRight", "PupilDilation" };

        /// <summary>
        /// live.py's to_etvr in double precision, values in <see cref="EtvrNames"/> order; PupilDilation is NaN (not sent) when the
        /// pupils are not provided.
        /// </summary>
        public static void Etvr(EyeConfig c, double leftYaw, double leftPitch, double rightYaw, double rightPitch, double openL, double openR,
            double wideL, double wideR, double squintL, double squintR, double pupilL, double pupilR, double[] v)
        {
            double g = c.GazeGain, m = Math.Tan(c.MaxGazeDeg * Math.PI / 180);
            double sx = c.InvertX ? -1.0 : 1.0, sy = c.InvertY ? -1.0 : 1.0;
            double N(double deg) => Math.Min(1, Math.Max(-1, g * Math.Tan(Math.Max(-80, Math.Min(80, deg)) * Math.PI / 180) / m));
            double boost = c.WideLidBoost;
            v[0] = sx * N(leftYaw); v[1] = sy * N(leftPitch); v[2] = sx * N(rightYaw); v[3] = sy * N(rightPitch);
            v[4] = openL > 0.95 ? openL + boost * wideL : openL;
            v[5] = openR > 0.95 ? openR + boost * wideR : openR;
            v[6] = squintL; v[7] = squintR;
            v[8] = double.IsNaN(pupilL) || double.IsNaN(pupilR) ? double.NaN : 0.5 * (pupilL + pupilR);
        }
    }

    /// <summary>UDP to 127.0.0.1:port; send errors (nobody listening) are ignored.</summary>
    public abstract class UdpEyeSink : IEyeSink, IDisposable
    {
        protected readonly Socket socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        protected readonly IPEndPoint target;
        /// <summary>Datagrams sent (attempted).</summary>
        public long Sent { get; protected set; }

        protected UdpEyeSink(int port) { target = new IPEndPoint(IPAddress.Loopback, port); }

        protected void SendBytes(byte[] b, int n)
        {
            try { socket.SendTo(b, 0, n, SocketFlags.None, target); } catch (SocketException) { } catch (ObjectDisposedException) { }
            Sent++;
        }

        public abstract void Send(in EyeOutput o);
        public void Dispose() => socket.Dispose();
    }

    /// <summary>EyeTrackVR v2 OSC (/avatar/parameters/v2/...), one datagram per value, as the original app sends it. Off by default.</summary>
    public sealed class EtvrSink : UdpEyeSink
    {
        readonly EyeConfig c;
        readonly byte[] buf = new byte[64];
        readonly double[] v = new double[9];
        static readonly string[] Addresses = Array.ConvertAll(EyeOutputs.EtvrNames, n => "/avatar/parameters/v2/" + n);

        public EtvrSink(EyeConfig config, int port) : base(port) { c = config; }

        public override void Send(in EyeOutput o)
        {
            EyeOutputs.Etvr(c, o.LeftYaw, o.LeftPitch, o.RightYaw, o.RightPitch, o.OpenL, o.OpenR, o.WideL, o.WideR, o.SquintL, o.SquintR, o.PupilL, o.PupilR, v);
            for (int i = 0; i < v.Length; i++)
                if (!double.IsNaN(v[i])) SendBytes(buf, EyeOutputs.OscFloat(buf, Addresses[i], (float)v[i]));
        }
    }
}
