// Eye tracking engine, the live loop: newest frames -> model -> calibration -> post-processing -> outputs.
// The loop follows Dream Air Eye Tracking (eyetrack/live.py LiveTracker._run), Copyright (C) 2026 Venti FBT LLC, used with the
// author's permission. See ATTRIBUTION.txt.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;

namespace DreamAirEye.Eye
{
    /// <summary>One eye's camera frames for the engine.</summary>
    public interface IEyeFrameSource
    {
        /// <summary>Sequence number of the newest frame, -1 before the first.</summary>
        long Seq { get; }
        /// <summary>The newest frame decoded, with Seq and T (Stopwatch seconds of receipt) set; null if none or undecodable.</summary>
        GrayFrame Latest();
        bool Connected { get; }
        double Fps { get; }
        /// <summary>What is wrong with the stream, in the user's terms; null while frames arrive.</summary>
        string Error { get; }
        /// <summary>Raised (on any thread) after a new frame is available.</summary>
        event Action FrameArrived;
    }

    public enum EyeState { Stopped, NoModel, WaitingForStream, Streaming, Tracking }

    /// <summary>A snapshot of the engine, published about twice a second and on state changes.</summary>
    public sealed class EyeStatus
    {
        public EyeState State;
        public double LeftFps, RightFps, OutputFps;
        /// <summary>Inference time per frame (both eyes), ms, over the last ~4 s; NaN before the first.</summary>
        public double InferMsP50 = double.NaN, InferMsP95 = double.NaN;
        public double ModelGazeErrDeg = double.NaN;
        public string LastError;
        public bool LeftConnected, RightConnected;
        public string LeftStreamError, RightStreamError;
        public long Frames;
        /// <summary>Frames that waited for the other eye's frame and got it.</summary>
        public long PairedFrames;
        public EyeGateCounters Gate = new EyeGateCounters();
        /// <summary>Each eye's headset slip follower: on or not, its state and the offset the model's input is made with.</summary>
        public EyeSlipStatus SlipL, SlipR;
        /// <summary>Each eye's presence detector (<see cref="EyePresence"/>): an eye in front of the camera or not, and its last score.</summary>
        public EyePresenceStatus PresenceL, PresenceR;
        /// <summary>No eye in front of either camera (the headset is off) while frames arrive: no gaze is sent and both eyes are absent.</summary>
        public bool NobodyThere;
    }

    /// <summary>
    /// One frame as the live view shows it (EyeLiveView): what the model saw and what came out at each step. Built on the engine
    /// thread only while a viewer is open (<see cref="EyeLiveTap"/>) and never written after it is published.
    /// </summary>
    public sealed class EyeLiveSnapshot
    {
        /// <summary>Numbered by the tap from 1.</summary>
        public long Seq;
        public long Frame;
        public double T;
        /// <summary>The CNN engine has no model yet: only the camera pictures (and the whole frame as the input) are filled in.</summary>
        public bool NoModel;
        /// <summary>
        /// What the network was given, 8-bit, <see cref="InputSize"/> square, per eye: the CNN model's input (EyeInputSpec: the whole frame for a v2 model, the eye's crop for v3; the right eye mirrored, as
        /// the model sees it; null for an eye without a fresh frame).
        /// </summary>
        public byte[] InputL, InputR;
        public int InputSize;
        /// <summary>The camera frames that went in, shared with the stream (frames are never written after decoding); null if none.</summary>
        public GrayFrame CameraL, CameraR;
        /// <summary>CNN: the model's output, the calibrated prediction, the processed frame and the gate's counters so far.</summary>
        public EyeRaw RawL, RawR;
        public EyePred CalL, CalR;
        public EyeOutput Out;
        public EyeGateCounters Gate;
        /// <summary>This frame's inference time, the engine's output rate and the cameras' rates.</summary>
        public double InferMs, OutputFps, CameraFpsL, CameraFpsR;
        /// <summary>CNN: each eye's crop offset for a headset slip that <see cref="InputL"/> and <see cref="InputR"/> were made with.</summary>
        public EyeSlipOffset SlipL, SlipR;
        /// <summary>CNN: each eye's slip follower after this frame (its condition, last match and offset) and its presence detector.</summary>
        public EyeSlipStatus SlipStatusL, SlipStatusR;
        public EyePresenceStatus PresenceL, PresenceR;
    }

    /// <summary>
    /// An engine's live view feed. With no viewer the engine pays one field read per frame; with one it builds a
    /// <see cref="EyeLiveSnapshot"/> at most <see cref="Hz"/> times a second, and the viewer takes the newest.
    /// </summary>
    public sealed class EyeLiveTap
    {
        public const double Hz = 30;
        const double Interval = 1.0 / Hz;
        int viewers;
        long published;
        double next = double.NegativeInfinity;
        EyeLiveSnapshot latest;
        /// <summary>The engine's model, for the live view's occlusion heatmap (a separate session of its own); null when it cannot be probed.</summary>
        public IEyeProbeSource Probe;

        /// <summary>A viewer: snapshots are built until every lease is disposed (on any thread).</summary>
        public IDisposable Watch()
        {
            Interlocked.Increment(ref viewers);
            return new Lease(this);
        }

        sealed class Lease : IDisposable
        {
            EyeLiveTap tap;
            public Lease(EyeLiveTap t) { tap = t; }
            public void Dispose()
            {
                var t = Interlocked.Exchange(ref tap, null);
                if (t != null && Interlocked.Decrement(ref t.viewers) == 0) Volatile.Write(ref t.latest, null);
            }
        }

        public bool Watched => Volatile.Read(ref viewers) > 0;
        /// <summary>The newest snapshot; null with no viewer or before the first frame.</summary>
        public EyeLiveSnapshot Latest => Volatile.Read(ref latest);
        /// <summary>Snapshots built so far.</summary>
        public long Published => Interlocked.Read(ref published);

        /// <summary>Engine thread, per frame at <paramref name="t"/> (Stopwatch seconds): whether to build a snapshot of it.</summary>
        public bool Due(double t)
        {
            if (Volatile.Read(ref viewers) == 0 || t < next) return false;
            next = next + Interval > t ? next + Interval : t + Interval;
            return true;
        }

        /// <summary>Engine thread: publishes a snapshot built after <see cref="Due"/>.</summary>
        public void Publish(EyeLiveSnapshot s)
        {
            s.Seq = Interlocked.Increment(ref published);
            if (Watched) Volatile.Write(ref latest, s);
        }
    }

    /// <summary>
    /// The CNN engine: on its own thread, each new frame (pairing the eyes: a new frame of one eye waits up to pair_wait_ms for the
    /// other's) goes through the model, the calibration, AutoLids and <see cref="EyePost"/>, and out to every sink. A frame older than
    /// <see cref="StaleFrameS"/> counts as that eye missing.
    /// </summary>
    public sealed class EyeEngine : IDisposable
    {
        public const double StaleFrameS = 0.5;
        const int StatusMs = 500, InferWindow = 240;

        readonly EyeConfig config;
        readonly IEyeModel model;
        readonly IEyeFrameSource left, right;
        readonly IEyeSink[] sinks;
        readonly object sync = new object();
        readonly AutoResetEvent wake = new AutoResetEvent(false);
        readonly ManualResetEventSlim stopEvent = new ManualResetEventSlim();
        Thread thread;
        volatile bool stopping;
        /// <summary>The pupil size measurement (<see cref="EyeDilationTracker"/>), alive while the engine thread is.</summary>
        EyeDilationTracker dilation;

        EyeCalibration calibration;
        EyePost post;
        AutoLids autoLids;
        volatile bool resetGaze;
        readonly EyeAutoAlign align;
        EyeCalibration alignCal;
        long alignedAt;
        double alignYaw, alignPitch;

        /// <summary>A live slip reference is taken this long after tracking starts when there is none.</summary>
        public const double SlipAutoCaptureS = 2.0;
        // headset slip: one follower per eye (engine thread only), the frame each was last fed, what they show (under sync)
        readonly EyeSlipFollower[] slip = { new EyeSlipFollower(background: true), new EyeSlipFollower(background: true) };
        readonly GrayFrame[] slipLast = new GrayFrame[2];
        int slipVersion = int.MinValue;
        EyeCalibration slipCal;
        long slipAlignedAt;
        double slipAutoAt = double.NaN;
        bool slipAutoDone, slipWasOn;
        volatile bool slipFollow;
        EyeSlipStatus slipL, slipR;
        // the slip log: what was last logged and when (engine thread only)
        /// <summary>A slip log line when an offset moved this far or a condition changed, at most once per <see cref="SlipLogEveryS"/>.</summary>
        public const int SlipLogPx = 2;
        public const double SlipLogEveryS = 10;
        EyeSlipStatus loggedL, loggedR;
        bool slipLogged;
        double slipLogAt = double.NegativeInfinity;

        // presence: one detector per eye (engine thread only), the frame each was last fed, whether anyone is there, what they show (under sync)
        readonly EyePresence[] presence = { new EyePresence(background: true), new EyePresence(background: true) };
        readonly GrayFrame[] presenceLast = new GrayFrame[2];
        readonly bool[] presentWas = { true, true };
        // the model's own "an eye is in the picture" (its present output): with the detector above, both must say yes
        readonly EyeSeenFilter[] seen = { new EyeSeenFilter(), new EyeSeenFilter() };
        bool userPresent = true;
        EyePresenceStatus presL, presR;

        EyeOutput latest;
        EyeStatus status = new EyeStatus();
        string lastError;
        long frames, paired;
        double lastPresentT = double.NegativeInfinity;
        readonly double[] inferMs = new double[InferWindow];
        int inferCount, inferNext;
        readonly Queue<double> outTimes = new Queue<double>();

        public event Action<EyeStatus> StatusChanged;
        /// <summary>Raised on the engine thread after each frame is sent (for recorders and quick calibration).</summary>
        public event Action<EyeOutput, EyeRaw[]> FrameProcessed;

        /// <summary>Snapshots for the live view, built only while it is open.</summary>
        public readonly EyeLiveTap Live = new EyeLiveTap();

        public EyeEngine(EyeConfig config, IEyeModel model, IEyeFrameSource left, IEyeFrameSource right, EyeCalibration calibration, IEnumerable<IEyeSink> sinks)
        {
            this.config = config; this.model = model; this.left = left; this.right = right;
            this.calibration = calibration ?? new EyeCalibration();
            this.sinks = (sinks ?? Enumerable.Empty<IEyeSink>()).Where(s => s != null).ToArray();
            post = new EyePost(config);
            autoLids = new AutoLids(this.calibration);
            align = new EyeAutoAlign(config.AlignMaxDeg, this.calibration.CentreYaw, this.calibration.CentrePitch, config.AutoAlign);
            alignCal = this.calibration; alignedAt = AlignedAt(this.calibration);
            slipCal = this.calibration; slipAlignedAt = alignedAt; slipFollow = config.SlipFollow;
            Live.Probe = model as IEyeProbeSource;
        }

        /// <summary>
        /// The sinks: the contract A block when the config sends to VRCFaceTracking or <paramref name="gazeForGames"/> (the app's
        /// engine is the gaze source: other programs read its gaze from that block), and ETVR OSC when asked.
        /// </summary>
        public static List<IEyeSink> CreateSinks(EyeConfig c, string typeKey, bool gazeForGames, out EyeShm shm)
        {
            var list = new List<IEyeSink>();
            shm = null;
            if (c.SendVrcft || gazeForGames) { shm = new EyeShm(typeKey, 1, c); list.Add(shm); }
            if (c.SendEtvr) list.Add(new EtvrSink(c, c.EtvrPort));
            return list;
        }

        public static double Now => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

        public EyeStatus Status { get { lock (sync) return status; } }
        public EyeOutput Latest { get { lock (sync) return latest; } }

        /// <summary>The calibration in use. Setting one (after a quick calibration) also restarts the gaze filters, as live.py does.</summary>
        public EyeCalibration Calibration
        {
            get { lock (sync) return calibration; }
            set { lock (sync) { calibration = value ?? new EyeCalibration(); autoLids.Calibration = calibration; resetGaze = true; } }
        }

        /// <summary>
        /// The user's manual eyelid points and their switches (the Eye page's eyelid response) into the calibration in use, from any
        /// thread, without what a new <see cref="Calibration"/> brings: the gaze filters, the auto-align and slip references and what
        /// AutoLids learned stay as they are. A copy is handed over whole; the next frame uses it.
        /// </summary>
        public void SetManualLids(EyeCalibration.ManualLids manual)
        {
            var m = manual?.Clone() ?? new EyeCalibration.ManualLids();
            lock (sync) calibration.Manual = m;
        }

        /// <summary>Keep the gaze aligned by itself (<see cref="EyeAutoAlign"/>): its shift is added to the gaze sent while on.</summary>
        public bool AutoAlign { get => align.Enabled; set => align.Enabled = value; }

        /// <summary>The shift the auto-align adds now (degrees; 0 while off), and its phase.</summary>
        public (double Yaw, double Pitch, EyeAutoAlign.Phase State) AlignShift { get { lock (sync) return (align.Enabled ? alignYaw : 0, align.Enabled ? alignPitch : 0, align.State); } }

        /// <summary>Raised on the engine thread when the auto-align learned where your gaze sits while aligned (to save with the calibration).</summary>
        public event Action<double, double> CentreLearned;

        /// <summary>Raised on the engine thread when the auto-align finished bringing the gaze back after the headset was put on (the shift).</summary>
        public event Action<double, double> Realigned;

        /// <summary>Raised on the engine thread when nobody is seen any more (false: the headset was taken off) and when eyes are seen again (true).</summary>
        public event Action<bool> PresenceChanged;

        /// <summary>Raised on the engine thread with a line for the log when a slip follower's offset or condition changed (<see cref="SlipLogPx"/>, <see cref="SlipLogEveryS"/>).</summary>
        public event Action<string> SlipChanged;

        /// <summary>Each eye's presence detector as of the last frame, and whether anyone is there (true while not known).</summary>
        public (EyePresenceStatus Left, EyePresenceStatus Right, bool Anyone) Presence { get { lock (sync) return (presL, presR, userPresent); } }

        /// <summary>
        /// Follow headset slips (<see cref="EyeSlipFollower"/>): each eye's crop moves with the face in its camera picture (a model that
        /// crops each eye, v3). Off: offset 0, nothing measured.
        /// </summary>
        public bool SlipFollow { get => slipFollow; set => slipFollow = value; }

        /// <summary>Each eye's slip follower as of the last frame.</summary>
        public (EyeSlipStatus Left, EyeSlipStatus Right) Slip { get { lock (sync) return (slipL, slipR); } }

        /// <summary>When the gaze was last aligned by hand (Recentre or quick calibration) in <paramref name="c"/>; 0 if never.</summary>
        static long AlignedAt(EyeCalibration c) =>
            Math.Max(c.Done(EyeSections.Recentre)?.Ticks ?? 0, c.Done(EyeSections.Gaze)?.Ticks ?? 0);

        public void Start()
        {
            if (thread != null) return;
            stopping = false; stopEvent.Reset();
            foreach (var s in sinks.OfType<EyeShm>()) s.Running = true;
            left.FrameArrived += Wake; right.FrameArrived += Wake;
            dilation = new EyeDilationTracker();
            thread = new Thread(Run) { IsBackground = true, Name = "Eye engine", Priority = ThreadPriority.AboveNormal };
            thread.Start();
        }

        public void Stop()
        {
            if (thread == null) return;
            stopping = true; stopEvent.Set(); wake.Set();
            thread.Join(3000);
            thread = null;
            dilation?.Dispose(); dilation = null;
            left.FrameArrived -= Wake; right.FrameArrived -= Wake;
            foreach (var s in sinks.OfType<EyeShm>()) s.Running = false;
            SetState(EyeState.Stopped, true);
        }

        public void Dispose()
        {
            Stop();
            foreach (var s in sinks.OfType<IDisposable>()) s.Dispose();
        }

        void Wake() => wake.Set();

        void Run()
        {
            long lastL = -1, lastR = -1;
            double nextStatus = 0;
            while (!stopping)
            {
                double now = Now;
                if (now >= nextStatus) { nextStatus = now + StatusMs / 1000.0; Publish(CurrentState(now)); }
                if (!model.Ready)
                {
                    SetState(EyeState.NoModel, false);
                    // a viewer still sees the cameras: the live view is polled often, nothing else needs to be
                    if (Live.Watched) { PublishCameraOnly(now); stopEvent.Wait((int)(1000 / EyeLiveTap.Hz)); }
                    else stopEvent.Wait(200);
                    continue;
                }
                long sl = left.Seq, sr = right.Seq;
                bool nl = sl >= 0 && sl != lastL, nr = sr >= 0 && sr != lastR;
                if (!nl && !nr)
                {
                    SetState(CurrentState(now), false);
                    wake.WaitOne(50);
                    continue;
                }
                // pairing: the other eye's frame usually follows within ~1.3 ms
                if (nl != nr && config.PairWaitMs > 0)
                {
                    var other = nl ? right : left;
                    long otherLast = nl ? lastR : lastL;
                    if (other.Seq >= 0)
                    {
                        double deadline = now + config.PairWaitMs / 1000.0;
                        bool got = false;
                        while (!stopping)
                        {
                            long os = other.Seq;
                            if (os >= 0 && os != otherLast) { got = true; break; }
                            double left_ = deadline - Now;
                            if (left_ <= 0) break;
                            wake.WaitOne(Math.Max(1, (int)Math.Ceiling(left_ * 1000)));
                        }
                        if (got) paired++;
                    }
                    sl = left.Seq; sr = right.Seq;
                }
                lastL = sl; lastR = sr;
                ProcessFrame();
            }
        }

        /// <summary>No model: the live view's snapshot with the cameras' newest pictures and nothing the model makes.</summary>
        void PublishCameraOnly(double t)
        {
            if (!Live.Due(t)) return;
            GrayFrame gl = Fresh(left), gr = Fresh(right);
            if (gl == null && gr == null) return;
            var input = EyeInputSpec.WholeFrame(112);
            Live.Publish(new EyeLiveSnapshot
            {
                NoModel = true, T = t, InputSize = input.Size,
                InputL = gl != null ? input.Prep(gl, false, default) : null, InputR = gr != null ? input.Prep(gr, true, default) : null,
                CameraL = gl, CameraR = gr, Gate = new EyeGateCounters(), CameraFpsL = left.Fps, CameraFpsR = right.Fps,
            });
        }

        GrayFrame Fresh(IEyeFrameSource s)
        {
            var g = s.Seq >= 0 ? s.Latest() : null;
            return g != null && Now - g.T <= StaleFrameS ? g : null;
        }

        void ProcessFrame()
        {
            GrayFrame gl = Fresh(left), gr = Fresh(right);
            if (gl == null && gr == null) return;
            bool follow = SlipBefore();
            EyeSlipOffset ol = follow ? slip[0].Offset : default, or = follow ? slip[1].Offset : default;
            EyeRaw[] raw;
            long t0 = Stopwatch.GetTimestamp();
            try { raw = model.Predict(gl, gr, ol, or); }
            catch (Exception e)
            {
                lock (sync) lastError = "Model error: " + e.Message;
                stopEvent.Wait(500);
                return;
            }
            double t = Now;
            double ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
            EyeCalibration cal;
            lock (sync)
            {
                cal = calibration;
                inferMs[inferNext] = ms; inferNext = (inferNext + 1) % InferWindow; if (inferCount < InferWindow) inferCount++;
            }
            if (resetGaze) { resetGaze = false; post.ResetGaze(); }
            EyeRaw rl = raw != null && raw.Length > 0 ? raw[0] : default, rr = raw != null && raw.Length > 1 ? raw[1] : default;
            PresenceFrame(gl, gr, ol, or, t, ref rl, ref rr);
            var pl = cal.Apply(0, rl);
            var pr = cal.Apply(1, rr);
            post.SquintGazeErrDeg = (model as ISquintGazeSource)?.SquintGazeErrDeg ?? double.NaN;
            var o = post.Process(pl, pr, t);
            if (!userPresent) o.GazeValid = false;
            if (config.Pupils && dilation != null)
            {
                // pupil size: measured a few times a second on a thread of its own, only while the eye is open and not squinting
                dilation.Offer(t, gl, gr, ol, or, model.Input ?? EyeInputSpec.WholeFrame(model.Size > 0 ? model.Size : 112), rl.Present, rr.Present,
                               EyeDilation.Measurable(rl), EyeDilation.Measurable(rr));
                dilation.Read(t, out o.PupilL, out o.PupilR);
            }
            if (config.AutoEyelids) autoLids.Feed(rl.Present ? rl.Open : double.NaN, rr.Present ? rr.Open : double.NaN, t);
            AutoAlignFrame(cal, ref o, t);
            SlipAfter(cal, gl, gr, rl, rr, follow, t);
            o.Frame = ++frames;
            foreach (var s in sinks)
            {
                try { s.Send(o); }
                catch (Exception e) { lock (sync) lastError = "Output error (" + s.GetType().Name + "): " + e.Message; }
            }
            var rawCopy = new[] { rl, rr };
            bool snap = Live.Due(t);
            int outFps;
            lock (sync)
            {
                latest = o;
                if (o.PresentL || o.PresentR) lastPresentT = t;
                outTimes.Enqueue(t);
                while (outTimes.Count > 0 && t - outTimes.Peek() > 1.0) outTimes.Dequeue();
                outFps = outTimes.Count;
            }
            if (snap)
            {
                var input = model.Input ?? EyeInputSpec.WholeFrame(model.Size > 0 ? model.Size : 112);
                Live.Publish(new EyeLiveSnapshot
                {
                    Frame = o.Frame, T = t, InputSize = input.Size,
                    InputL = gl != null ? input.Prep(gl, false, ol) : null, InputR = gr != null ? input.Prep(gr, true, or) : null, SlipL = ol, SlipR = or,
                    SlipStatusL = slipL, SlipStatusR = slipR, PresenceL = presL, PresenceR = presR,
                    CameraL = gl, CameraR = gr, RawL = rl, RawR = rr, CalL = pl, CalR = pr, Out = o, Gate = post.Counters.Clone(),
                    InferMs = ms, OutputFps = outFps, CameraFpsL = left.Fps, CameraFpsR = right.Fps,
                });
            }
            FrameProcessed?.Invoke(o, rawCopy);
        }

        /// <summary>
        /// Presence for one frame, before the calibration: each eye's new camera frame goes to its detector, whose reference is the slip
        /// follower's when that is surely of the user's eye (<see cref="EyeSlipFollower.Sure"/>; else nothing is known and the eye is
        /// present); its pupil and iris finders look at the model's input made as the live view makes it (this frame's slip offset).
        /// An eye with nothing in front of its camera is absent for everything after (as an eye without a frame); one that
        /// comes back makes its slip follower find it again. Nobody at all: the auto-align takes it as the headset off, and the change
        /// is raised once (<see cref="PresenceChanged"/>). A missing or stale frame changes nothing here.
        /// </summary>
        void PresenceFrame(GrayFrame gl, GrayFrame gr, EyeSlipOffset ol, EyeSlipOffset or, double t, ref EyeRaw rl, ref EyeRaw rr)
        {
            for (int e = 0; e < 2; e++)
            {
                var raw = e == 0 ? rl : rr;
                var d = presence[e];
                var f = slip[e];
                d.Reference = f.Sure ? f.Reference : null;
                var g = e == 0 ? gl : gr;
                if (g != null && !ReferenceEquals(g, presenceLast[e]))
                {
                    presenceLast[e] = g;
                    d.Feed(g, model.Input ?? EyeInputSpec.WholeFrame(model.Size > 0 ? model.Size : 112), e == 1, e == 1 ? or : ol);
                }
                bool modelSees = seen[e].Feed(t, raw.HasSeen, raw.Seen);
                bool now = d.Present && modelSees;
                if (now && !presentWas[e]) f.Reacquire();
                presentWas[e] = now;
            }
            if (!presentWas[0]) rl.Present = false;
            if (!presentWas[1]) rr.Present = false;
            bool anyone = presentWas[0] || presentWas[1];
            var sl = presence[0].Status; var sr = presence[1].Status;
            bool changed = anyone != userPresent;
            lock (sync) { presL = sl; presR = sr; userPresent = anyone; }
            if (!changed) return;
            if (!anyone) align.Away();
            PresenceChanged?.Invoke(anyone);
        }

        /// <summary>
        /// The auto-align for one frame: a calibration aligned by hand since the last one starts it learning again (else its saved
        /// reference is taken), the gaze before the shift is fed, and the shift is added to the gaze sent while it is on.
        /// </summary>
        void AutoAlignFrame(EyeCalibration cal, ref EyeOutput o, double t)
        {
            if (!ReferenceEquals(cal, alignCal))
            {
                long at = AlignedAt(cal);
                if (at > alignedAt) { alignedAt = at; align.Aligned(t); }
                else align.Reference(cal.CentreYaw, cal.CentrePitch);
                alignCal = cal;
            }
            var before = align.State;
            double open = Math.Min(o.PresentL ? o.OpenL : 1.0, o.PresentR ? o.OpenR : 1.0);
            if (align.Feed((o.PresentL || o.PresentR) && o.GazeValid, o.CombinedYaw, o.CombinedPitch, open > EyeAutoAlign.OpenAbove, t))
                CentreLearned?.Invoke(align.RefYaw, align.RefPitch);
            if (before == EyeAutoAlign.Phase.Realign && align.State == EyeAutoAlign.Phase.Steady) Realigned?.Invoke(align.OffsetYaw, align.OffsetPitch);
            lock (sync) { alignYaw = align.OffsetYaw; alignPitch = align.OffsetPitch; }
            if (!align.Enabled || (alignYaw == 0 && alignPitch == 0)) return;
            float dy = (float)alignYaw, dp = (float)alignPitch;
            o.LeftYaw += dy; o.RightYaw += dy; o.CombinedYaw += dy;
            o.LeftPitch += dp; o.RightPitch += dp; o.CombinedPitch += dp;
        }

        /// <summary>
        /// Before a frame's prediction: a newly loaded model brings its own slip references (the trainer's; none for an older model,
        /// whose followers then take one live), and the switch turned off puts the crops back. True while following.
        /// </summary>
        bool SlipBefore()
        {
            var input = model.Input;
            bool on = slipFollow && input != null && input.V3Model;
            if (model is IEyeSlipSource src && src.Version != slipVersion)
            {
                slipVersion = src.Version;
                for (int e = 0; e < 2; e++) slip[e] = new EyeSlipFollower(src.SlipReference(e == 1), background: true);
                slipAutoDone = false; slipAutoAt = double.NaN;
            }
            if (!on && slipWasOn) { slip[0].Reset(); slip[1].Reset(); }
            slipWasOn = on;
            return on;
        }

        /// <summary>
        /// After a frame's prediction: a gaze calibration that finished (quick calibration or Looking around, Recentre) takes a live
        /// reference, as does tracking that has run <see cref="SlipAutoCaptureS"/> without one; each eye's new frame is fed with that
        /// eye's raw openness.
        /// </summary>
        void SlipAfter(EyeCalibration cal, GrayFrame gl, GrayFrame gr, in EyeRaw rl, in EyeRaw rr, bool on, double t)
        {
            if (!ReferenceEquals(cal, slipCal))
            {
                long at = AlignedAt(cal);
                if (at > slipAlignedAt) { slipAlignedAt = at; slip[0].Capture(calibration: true); slip[1].Capture(calibration: true); }
                slipCal = cal;
            }
            if (on)
            {
                double now = (gl ?? gr).T;
                if (!slipAutoDone && double.IsNaN(slipAutoAt) && (rl.Present || rr.Present)) slipAutoAt = now + SlipAutoCaptureS;
                if (!slipAutoDone && now >= slipAutoAt)
                {
                    slipAutoDone = true;
                    foreach (var f in slip) if (f.Reference == null && f.State != EyeSlipState.Capturing) f.Capture();
                }
                SlipFeed(0, gl, rl);
                SlipFeed(1, gr, rr);
            }
            var sl = SlipShown(0, on); var sr = SlipShown(1, on);
            lock (sync) { slipL = sl; slipR = sr; }
            if (on) SlipLog(sl, sr, t);
            else slipLogged = false;
        }

        /// <summary>A log line when an offset moved <see cref="SlipLogPx"/> or more or a condition changed since the last one, at most once per <see cref="SlipLogEveryS"/>.</summary>
        void SlipLog(in EyeSlipStatus sl, in EyeSlipStatus sr, double t)
        {
            bool Moved(in EyeSlipStatus a, in EyeSlipStatus b) =>
                a.Condition != b.Condition || Math.Abs(a.Offset.X - b.Offset.X) >= SlipLogPx || Math.Abs(a.Offset.Y - b.Offset.Y) >= SlipLogPx;
            if (slipLogged && !Moved(sl, loggedL) && !Moved(sr, loggedR)) return;
            if (t - slipLogAt < SlipLogEveryS) return;
            slipLogged = true; loggedL = sl; loggedR = sr; slipLogAt = t;
            SlipChanged?.Invoke(EyeSlipFollower.LogLine(sl, sr));
        }

        void SlipFeed(int e, GrayFrame g, in EyeRaw r)
        {
            if (g == null || ReferenceEquals(g, slipLast[e])) return;
            slipLast[e] = g;
            var f = slip[e];
            if (f.Trained && (g.Width != f.Reference.Width || g.Height != f.Reference.Height))
            {
                // the trainer's reference is of another camera size: not used for this eye; one is taken live instead
                slip[e] = f = new EyeSlipFollower(null, background: true);
                slipAutoDone = false; slipAutoAt = double.NaN;
            }
            f.Feed(g, r.Present ? r.Open : double.NaN, g.T);
        }

        EyeSlipStatus SlipShown(int e, bool on)
        {
            var f = slip[e];
            return new EyeSlipStatus { Active = on, State = f.State, Offset = on ? f.Offset : default, Trained = f.Trained, Peak = f.Peak, Condition = f.Condition };
        }

        EyeState CurrentState(double now)
        {
            if (stopping) return EyeState.Stopped;
            if (!model.Ready) return EyeState.NoModel;
            if (now - lastPresentT <= 1.0) return EyeState.Tracking;
            bool streaming = (left.Seq >= 0 && left.Fps > 0) || (right.Seq >= 0 && right.Fps > 0);
            return streaming ? EyeState.Streaming : EyeState.WaitingForStream;
        }

        void SetState(EyeState s, bool force)
        {
            EyeState old;
            lock (sync) old = status.State;
            if (force || old != s) Publish(s);
        }

        void Publish(EyeState state)
        {
            EyeStatus st;
            lock (sync)
            {
                double now = Now;
                while (outTimes.Count > 0 && now - outTimes.Peek() > 1.0) outTimes.Dequeue();
                st = new EyeStatus
                {
                    State = state, LeftFps = left.Fps, RightFps = right.Fps, OutputFps = outTimes.Count,
                    ModelGazeErrDeg = model.GazeErrDeg, LastError = lastError,
                    LeftConnected = left.Connected, RightConnected = right.Connected, LeftStreamError = left.Error, RightStreamError = right.Error,
                    Frames = frames, PairedFrames = paired, Gate = post.Counters.Clone(),
                    SlipL = slipL, SlipR = slipR, PresenceL = presL, PresenceR = presR, NobodyThere = !userPresent,
                };
                if (inferCount > 0)
                {
                    var s = new double[inferCount];
                    Array.Copy(inferMs, s, inferCount);
                    Array.Sort(s);
                    st.InferMsP50 = s[(int)Math.Round(0.50 * (inferCount - 1))];
                    st.InferMsP95 = s[(int)Math.Round(0.95 * (inferCount - 1))];
                }
                status = st;
            }
            StatusChanged?.Invoke(st);
        }
    }
}
