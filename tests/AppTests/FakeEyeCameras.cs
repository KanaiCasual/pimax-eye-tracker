using System;
using System.Threading;
using DreamAirEye.Eye;

/// <summary>
/// A stand-in for the EyeChip cameras (no USB, no worker process): both eyes replay the given JPEGs, decoded, at a fixed rate
/// from Start until Dispose, as <see cref="EyeChipCameras"/> publishes frames.
/// </summary>
sealed class FakeEyeCameras : EyeCameras
{
    sealed class Sensor : IEyeFrameSource
    {
        readonly FakeEyeCameras owner;
        GrayFrame latest;
        long sequence;
        public Sensor(FakeEyeCameras owner) { this.owner = owner; }
        public GrayFrame Latest() => Volatile.Read(ref latest);
        public long Seq => Latest()?.Seq ?? -1;
        public bool Connected => Latest() != null;
        public double Fps => owner.Running ? owner.fps : 0;
        public string Error => Connected ? null : "Waiting for EyeChip camera frames.";
        public event Action FrameArrived;
        public void Publish(GrayFrame source)
        {
            Volatile.Write(ref latest, new GrayFrame(source.Width, source.Height, source.Pixels) { Seq = ++sequence, T = EyeEngine.Now });
            FrameArrived?.Invoke();
        }
    }

    readonly GrayFrame[] frames;
    readonly double fps;
    readonly Sensor left, right;
    Thread thread;
    volatile bool stop;

    public FakeEyeCameras(byte[][] jpegs, double fps = 60)
    {
        frames = Array.ConvertAll(jpegs, EyePreprocess.Decode);
        this.fps = fps;
        left = new Sensor(this); right = new Sensor(this);
    }

    public bool Started => thread != null;
    public bool Disposed { get; private set; }
    bool Running => thread != null && !stop;

    public override IEyeFrameSource Left => left;
    public override IEyeFrameSource Right => right;
    public override CameraState LeftState => Running && left.Connected ? CameraState.Streaming : Running ? CameraState.Connecting : CameraState.Stopped;
    public override CameraState RightState => Running && right.Connected ? CameraState.Streaming : Running ? CameraState.Connecting : CameraState.Stopped;

    public override void Start()
    {
        if (thread != null) return;
        thread = new Thread(() =>
        {
            for (int i = 0; !stop; i++)
            {
                left.Publish(frames[i % frames.Length]); right.Publish(frames[(i + 1) % frames.Length]);
                Thread.Sleep((int)(1000 / fps));
            }
        }) { IsBackground = true, Name = "fake EyeChip frames" };
        thread.Start();
    }

    public override void Dispose()
    {
        Disposed = true; stop = true;
        thread?.Join(2000);
    }
}
