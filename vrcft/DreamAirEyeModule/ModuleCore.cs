// The app's VRCFaceTracking module: everything the module does except touching VRCFT's types, so it is testable from
// The app's tests (net48) as well as compiled into the module (net10.0). DreamAirEyeModule.cs is the thin VRCFT adapter.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;

namespace DreamAirEye.Vrcft
{
    /// <summary>What the VRCFT adapter does after a <see cref="DreamAirEyeModuleCore.Step"/>.</summary>
    public enum StepAction
    {
        /// <summary>Write nothing.</summary>
        None,
        /// <summary>A new frame: write <see cref="DreamAirEyeModuleCore.Targets"/> to VRCFT.</summary>
        Apply,
        /// <summary>Data stopped: put VRCFT's unset markers back (once), then write nothing.</summary>
        Clear,
    }

    /// <summary>
    /// The module's logic. <see cref="Initialize"/> returns at once: VRCFT 1.0.0 gives the eye slot to whichever module's Init
    /// reply arrives first (UnifiedLibManager.HandleReplyInit), so nothing slow runs there. The scan for other eye modules runs
    /// on a background task, started by the first <see cref="Step"/> and then every 10 s, so it never stalls the update loop.
    /// </summary>
    public sealed class DreamAirEyeModuleCore : IDisposable
    {
        public const int StatusEveryMs = 250, ScanEveryMs = 10000;
        const string Prefix = "Pimax Eye Tracker: ";
        public const string EyeTakenMessage = "Another eye tracking module is active; Pimax Eye Tracker is not supplying eyes.";

        readonly Action<string> info, warn;
        readonly Func<List<FoundModule>> scan;
        readonly Func<ulong> clock;
        readonly string eyeName, statusName;
        readonly ModuleStatus status = new ModuleStatus();
        EyeShmReader reader;
        ModuleStatusWriter statusWriter;
        Task<List<FoundModule>> scanTask;
        long lastFrame = long.MinValue;
        bool claimedEye, wrote;
        ulong nextStatus, nextScan;
        string lastConflictText = "";
        EyeReadResult lastResult = (EyeReadResult)(-1);

        public DreamAirEyeModuleCore(Action<string> info, Action<string> warn, Func<List<FoundModule>> scan = null,
                                  string eyeName = EyeShmLayout.Name, string statusName = ModuleStatusLayout.Name, Func<ulong> clock = null)
        {
            this.info = info ?? (_ => { }); this.warn = warn ?? (_ => { });
            this.scan = scan ?? (() => ConflictScan.EyeModules());
            this.eyeName = eyeName; this.statusName = statusName; this.clock = clock ?? Clock.TickMs;
        }

        public EyeTargets Targets { get; } = new EyeTargets();
        public ModuleStatus Status => status;
        public int ScansStarted { get; private set; }
        public int ScansCompleted { get; private set; }

        public (bool eyeSuccess, bool expressionSuccess) Initialize(bool eyeAvailable, bool expressionAvailable)
        {
            using (var self = Process.GetCurrentProcess()) status.Pid = (uint)self.Id;
            status.SetVersion(DreamAirEyeModuleInfo.Version);
            status.State = ModuleState.Starting;
            status.Claims = (eyeAvailable ? ModuleClaims.EyeOffered : 0) | (expressionAvailable ? ModuleClaims.ExpressionOffered : 0);
            try { statusWriter = new ModuleStatusWriter(statusName); }
            catch (Exception e) { warn(Prefix + "can't create the status block for the app: " + e.Message); }
            if (!eyeAvailable)
            {
                warn(EyeTakenMessage);
                status.State = ModuleState.EyeSlotTaken;
                Publish(clock(), true);
                return (false, false);
            }
            claimedEye = true;
            status.Claims |= ModuleClaims.Eye;
            status.State = ModuleState.WaitingForApp;
            // Succeeds even if the app is not running yet: VRCFT initialises modules once, and the app may start later.
            reader = new EyeShmReader(m => info(Prefix + m), eyeName, clock);
            Publish(clock(), true);
            info("Pimax Eye Tracker " + DreamAirEyeModuleInfo.Version + " ready; reading " + eyeName + ".");
            return (true, false);
        }

        /// <param name="vrcftActive">VRCFT marked the module active (ExtTrackingModule.Status == Active).</param>
        /// <param name="usingEye">VRCFT made this module the eye source (ModuleInformation.UsingEye).</param>
        public StepAction Step(bool vrcftActive, bool usingEye)
        {
            ulong now = clock();
            PollScan(now);
            var action = StepAction.None;
            if (claimedEye)
            {
                var r = reader.Read();
                switch (r)
                {
                    case EyeReadResult.Ok:
                        status.State = ModuleState.Receiving;
                        if (reader.Last.Frame != lastFrame)
                        {
                            lastFrame = reader.Last.Frame;
                            EyeMapping.Map(reader.Last, Targets);
                            status.FramesRead++;
                            wrote = true;
                            action = StepAction.Apply;
                        }
                        break;
                    case EyeReadResult.Torn:
                        break; // keep the last frame; the next Step reads again
                    case EyeReadResult.Absent:
                    case EyeReadResult.BadHeader:
                        status.State = ModuleState.WaitingForApp;
                        action = Unwrite();
                        break;
                    default: // Stale or NotValid: write nothing, so VRCFT sees unset fields instead of frozen eyes
                        status.State = ModuleState.Stale;
                        action = Unwrite();
                        break;
                }
                if (r != lastResult && r != EyeReadResult.Torn)
                {
                    if (r == EyeReadResult.Stale) info(Prefix + "the eye data is stale (engine stopped or headset off).");
                    else if (r == EyeReadResult.NotValid) info(Prefix + "the eye tracker is running but not tracking.");
                    else if (r == EyeReadResult.Ok) info(Prefix + "receiving eye data.");
                    lastResult = r;
                }
                if (vrcftActive && !usingEye) status.State = ModuleState.EyeSlotTaken; // VRCFT gave the eyes to a module that answered first
            }
            if (usingEye) status.Claims |= ModuleClaims.UsingEye; else status.Claims &= ~ModuleClaims.UsingEye;
            Publish(now, false);
            return action;
        }

        StepAction Unwrite()
        {
            if (!wrote) return StepAction.None;
            wrote = false;
            lastFrame = long.MinValue;
            return StepAction.Clear;
        }

        void PollScan(ulong now)
        {
            if (scanTask != null && scanTask.IsCompleted)
            {
                var t = scanTask; scanTask = null;
                ScansCompleted++;
                if (t.Status == TaskStatus.RanToCompletion) Report(t.Result);
            }
            if (scanTask == null && now >= nextScan)
            {
                nextScan = now + ScanEveryMs;
                ScansStarted++;
                scanTask = Task.Run(scan);
            }
        }

        // One log line per change in what the scan finds.
        void Report(List<FoundModule> found)
        {
            status.Conflicts = ConflictScan.Bits(found);
            string text = string.Join(", ", found.Select(m => m.ToString()));
            if (text == lastConflictText) return;
            lastConflictText = text;
            if (status.Conflicts != ModuleConflicts.None)
                warn(Prefix + "other eye tracking modules are loaded in VRCFaceTracking: " + text + ". Only one module can supply eyes; remove the others from VRCFaceTracking to use this one.");
            else if (found.Count > 0)
                info(Prefix + "other eye tracking modules are installed but not loaded: " + text + ".");
        }

        void Publish(ulong now, bool force)
        {
            if (statusWriter == null || (!force && now < nextStatus)) return;
            nextStatus = now + StatusEveryMs;
            status.HeartbeatMs = now;
            statusWriter.Write(status);
        }

        public void Dispose()
        {
            reader?.Dispose(); reader = null;
            statusWriter?.Dispose(); statusWriter = null;
        }
    }
}
