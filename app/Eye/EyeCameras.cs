using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using DreamAirEye.Backend;

namespace DreamAirEye.Eye
{
    /// <summary>Where a camera stream stands, for the Eye page and the log.</summary>
    public enum CameraState
    {
        Stopped,
        Connecting,
        /// <summary>The camera worker failed or the cameras are held by another program; retried every few seconds.</summary>
        Error,
        /// <summary>The worker runs, no frame has come through yet.</summary>
        Connected,
        Streaming,
    }

    /// <summary>One camera owner shared by inference, live view and any recording or calibration.</summary>
    public abstract class EyeCameras : IDisposable
    {
        public abstract IEyeFrameSource Left { get; }
        public abstract IEyeFrameSource Right { get; }
        public abstract CameraState LeftState { get; }
        public abstract CameraState RightState { get; }
        public abstract void Start();
        public abstract void Dispose();
    }

    /// <summary>The viewer's .NET 10 USB session runs in a private child. Only frames cross into the .NET Framework app.</summary>
    public sealed class EyeChipCameras : EyeCameras
    {
        /// <summary>The worker embedded in the app's EXE and extracted with the payload (DAE_CAMERA_WORKER overrides, for tests).</summary>
        public static string Worker = Environment.GetEnvironmentVariable("DAE_CAMERA_WORKER") is string w && w.Length > 0 ? w
            : Path.Combine(Paths.CameraWorker, "PimaxEyeCamera.exe");
        readonly CancellationTokenSource stop = new CancellationTokenSource();
        readonly Sensor left, right;
        Thread thread;
        volatile string error;
        volatile CameraState state = CameraState.Stopped;

        public EyeChipCameras() { left = new Sensor(this); right = new Sensor(this); }
        public override IEyeFrameSource Left => left;
        public override IEyeFrameSource Right => right;
        public override CameraState LeftState => left.State;
        public override CameraState RightState => right.State;

        sealed class Sensor : IEyeFrameSource
        {
            readonly EyeChipCameras pair;
            GrayFrame latest;
            long sequence;
            int count;
            double start, rate;
            public Sensor(EyeChipCameras pair) { this.pair = pair; }
            public GrayFrame Latest() => Volatile.Read(ref latest);
            public long Seq => Latest()?.Seq ?? -1;
            public bool Connected => Latest() is GrayFrame f && EyeEngine.Now - f.T < 1;
            public double Fps => Connected ? Volatile.Read(ref rate) : 0;
            public CameraState State => Connected ? CameraState.Streaming : pair.state;
            public string Error => Connected ? null : pair.error ?? (pair.state == CameraState.Connected
                ? "Waiting for EyeChip camera frames." : "Connecting to the EyeChip cameras.");
            public event Action FrameArrived;

            public void Publish(double t, byte[] pixels)
            {
                if (count == 0) start = t;
                else if (t - start >= 0.25)
                {
                    Volatile.Write(ref rate, count / (t - start));
                    start = t; count = 0;
                }
                count++;
                Volatile.Write(ref latest, new GrayFrame(200, 200, pixels) { T = t, Seq = ++sequence });
                FrameArrived?.Invoke();
            }

            public void Clear()
            {
                Volatile.Write(ref latest, null);
                count = 0; Volatile.Write(ref rate, 0);
            }
        }

        public override void Start()
        {
            if (thread != null) return;
            state = CameraState.Connecting;
            thread = new Thread(Run) { IsBackground = true, Name = "EyeChip frames" };
            thread.Start();
        }

        int disposed;

        /// <summary>Never waits: Poll calls this on the UI thread, and the worker holds the USB device for 8 s after it is told to stop.
        /// The capture thread ends by itself; a replacement worker waits for the old one on a named mutex.</summary>
        public override void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            stop.Cancel(); // closes the worker's stdin: it releases USB, including while waiting for the first frame
            if (thread == null) stop.Dispose();
        }

        void Run()
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    if (!File.Exists(Worker)) error = "The camera worker is missing from the app's files. Start the app again; if that does not help, download it again.";
                    else Capture();
                }
                catch (Exception e) when (e is Win32Exception || e is IOException || e is InvalidDataException || e is UnauthorizedAccessException)
                { error = "EyeChip camera: " + e.Message; }
                left.Clear(); right.Clear();
                state = CameraState.Error;
                if (stop.Token.WaitHandle.WaitOne(3000)) break;
            }
            state = CameraState.Stopped;
            stop.Dispose();
        }

        void Capture()
        {
            var start = new ProcessStartInfo(Worker, "--frames-v1")
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(Worker),
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            using (var process = Process.Start(start))
            using (var input = process.StandardInput)
            using (var close = stop.Token.Register(input.Close))
            using (var output = new BinaryReader(process.StandardOutput.BaseStream))
            {
                var failure = process.StandardError.ReadToEndAsync();
                while (!stop.IsCancellationRequested && ReadFrame(output)) { }
                if (stop.IsCancellationRequested) return;
                string reason = failure.GetAwaiter().GetResult().Trim();
                error = reason.Length == 0 ? "EyeChip camera disconnected. Retrying." : reason;
            }
        }

        // Same QPC clock as EyeEngine.Now, even across processes. Never timestamp queued frames as fresh.
        public bool ReadFrame(BinaryReader input)
        {
            int eye = input.BaseStream.ReadByte();
            if (eye < 0) return false;
            if (eye > 1) throw new InvalidDataException("Unexpected EyeChip camera index.");
            double t = input.ReadInt64() / (double)Stopwatch.Frequency;
            byte[] pixels = input.ReadBytes(40000);
            if (pixels.Length != 40000) throw new EndOfStreamException("Incomplete EyeChip frame.");
            error = null; state = CameraState.Connected;
            (eye == 0 ? left : right).Publish(t, pixels);
            return true;
        }
    }
}
