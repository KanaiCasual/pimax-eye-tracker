using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Principal;
using EyeChipViewer;

static bool IsAdministrator()
{
    using var identity = WindowsIdentity.GetCurrent();
    return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
}

// A lease that is held right now (by the helper below) is not a leftover: the recovery lock file is open in that process.
static bool LeaseHeldNow()
{
    try
    {
        string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EyeChipViewer", "runtime-recovery.lock");
        using var probe = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        return false;
    }
    catch (IOException) { return true; }
    catch (UnauthorizedAccessException) { return true; }
}

// --lease <the app's process id> <ready event> <failure log>: the administrator helper. Stopping Pimax's eye runtime needs administrator rights, which
// the app itself does not need, so it asks for them only for this helper. The helper takes Pimax's eye runtime over, signals the
// event the app made, and holds it until the app has ended, then gives it back.
if (args is ["--lease", var parentText, var readyName, var failureLog] && int.TryParse(parentText, out int parentPid))
{
    if (!IsAdministrator()) return 3;
    // A small terminal shows what is stopped, then hides itself once the cameras are free (the helper stays until the app ends).
    Console.Title = "Pimax Eye Tracker: taking over the eye cameras";
    Console.WriteLine("Pimax Eye Tracker: taking over the eye cameras.");
    static void Say(string text) => Console.WriteLine(text);
    using var holder = new Mutex(false, "Local\\PimaxEyeCameraLease");
    bool first = holder.WaitOne(0);
    try
    {
        using var ready = EventWaitHandle.OpenExisting(readyName);
        using var acquire = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        if (!first)
        {
            // Another helper already holds Pimax's runtime (and puts it back when the app ends); this one (a Reconnect) only closes
            // what holds the cameras now: other eye trackers, and Pimax's runtime if the Pimax launcher started it again.
            Say("Closing other eye trackers and Pimax's eye runtime if they hold the cameras...");
            bool closed = RuntimeLease.StopClients(Say, acquire.Token);
            closed |= RuntimeLease.StopRestartedRuntime(Say, acquire.Token);
            if (closed) { Say("Waiting 8 seconds for the cameras to settle..."); Thread.Sleep(TimeSpan.FromSeconds(8)); }
            Say("Done.");
            ready.Set();
            Native.HideConsole();
            return 0;
        }
        if (RuntimeLease.RecoveryPending && !LeaseHeldNow()) { Say("Putting back what an earlier session left stopped..."); RuntimeLease.Recover(Say); }
        // Other eye trackers are closed (they hold the cameras too); Pimax's eye runtime is killed and kept off until the app has ended
        Say("Closing other eye trackers if they hold the cameras...");
        bool closedClient = RuntimeLease.StopClients(Say, acquire.Token);
        Say("Stopping Pimax's eye runtime...");
        IDisposable? lease = RuntimeLease.HasRuntimeConflict() ? RuntimeLease.Acquire(Say, acquire.Token) : null;
        if (closedClient && lease == null) { Say("Waiting 8 seconds for the cameras to settle..."); Thread.Sleep(TimeSpan.FromSeconds(8)); }
        try
        {
            Say("Done.");
            ready.Set();
            Native.HideConsole();
            // Held until the app ends. Pimax's launcher starts its eye runtime again by itself; it is killed again each time.
            while (true)
            {
                try { using var parent = System.Diagnostics.Process.GetProcessById(parentPid); if (parent.WaitForExit(2000)) break; }
                catch (ArgumentException) { break; } // the app is already gone
                try
                {
                    if (lease != null) RuntimeLease.StopRestartedRuntime(_ => { }, CancellationToken.None);
                    else if (RuntimeLease.HasRuntimeConflict()) lease = RuntimeLease.Acquire(_ => { }, CancellationToken.None); // it came up after the takeover
                }
                catch (Exception e) when (e is Win32Exception or IOException or InvalidOperationException or InvalidDataException or AggregateException or TimeoutException or UnauthorizedAccessException) { }
            }
        }
        finally { lease?.Dispose(); }
        return 0;
    }
    catch (Exception e) when (e is Win32Exception or IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException
                                  or TimeoutException or AggregateException or OperationCanceledException or WaitHandleCannotBeOpenedException)
    {
        // The app shows this: without it a failed takeover only says that the helper ended.
        Say("Failed: " + e.Message);
        try
        {
            // only the app's own log, in its data folder (which exists)
            if (Path.GetFileName(failureLog) == "eye-takeover.log") File.WriteAllText(failureLog, e is AggregateException ? string.Join(" ", ((AggregateException)e).InnerExceptions.Select(x => x.Message)) : e.Message);
        }
        catch (Exception log) when (log is IOException or UnauthorizedAccessException) { }
        Thread.Sleep(TimeSpan.FromSeconds(10)); // long enough to read
        return 1;
    }
    finally { if (first) holder.ReleaseMutex(); }
}

// Only the app's private child pipes: no network listener or image files. The only program stopped is Pimax's own eye runtime,
// and only by the helper above while the app runs.
if (!Console.IsInputRedirected || !Console.IsOutputRedirected || args is not ["--frames-v1"]) return 2;

// CameraSession waits 8 s after releasing USB; a replacement worker must not open the settling firmware, so workers take turns.
using var slot = new Mutex(false, "Local\\PimaxEyeCameraWorker");
bool owns;
try { owns = slot.WaitOne(TimeSpan.FromSeconds(20)); }
catch (AbandonedMutexException) { owns = true; }
if (!owns)
{
    Console.Error.WriteLine("The previous camera session is still letting go of the eye cameras. Retrying.");
    return 1;
}
using var stop = new CancellationTokenSource();
using var frames = new BinaryWriter(Console.OpenStandardOutput());
// Closing stdin also covers a parent crash while the headset is not sending frames.
new Thread(() =>
{
    try { Console.OpenStandardInput().ReadByte(); }
    catch (IOException) { }
    try { stop.Cancel(); }
    catch (ObjectDisposedException) { } // session already ended
}) { IsBackground = true }.Start();

try
{
    // An earlier session that was killed left Pimax's eye runtime switched off: put it back before anything else.
    if (RuntimeLease.RecoveryPending && !LeaseHeldNow())
    {
        if (!IsAdministrator())
        {
            Console.Error.WriteLine("Pimax's eye tracking was left switched off by an earlier session. The app puts it back: answer the Windows administrator prompt.");
            return 3;
        }
        RuntimeLease.Recover(_ => { });
    }
    void OnFrame(EyeFrame frame)
    {
        if (frame.Width != 200 || frame.Height != 200 || frame.Pixels.Length != 40000 || frame.Eye is not (0 or 1))
            throw new InvalidDataException($"These eye cameras send {frame.Width}×{frame.Height} pictures (camera {frame.Eye}); the app reads 200×200 only so far.");
        // v1: camera index, Windows performance-counter timestamp, raw Y8 pixels in sensor order.
        frames.Write((byte)frame.Eye);
        frames.Write(Stopwatch.GetTimestamp());
        frames.Write(frame.Pixels);
    }
    // The cameras are tried as they are. If Pimax's eye runtime has them and this process has administrator rights, it is stopped
    // for as long as this process runs and restored when it ends; without them: exit code 3 (the app then offers the helper).
    var flow = new ConnectionFlow(
        (settle, cancel) => CameraSession.Run(OnFrame, _ => { }, cancel, settle),
        cancel => RuntimeLease.StopClients(_ => { }, cancel),
        RuntimeLease.HasRuntimeConflict,
        IsAdministrator,
        cancel => RuntimeLease.Acquire(_ => { }, cancel),
        (time, cancel) => { if (cancel.WaitHandle.WaitOne(time)) cancel.ThrowIfCancellationRequested(); },
        _ => { });
    if (flow.Run(stop.Token) == ConnectionResult.ElevationRequired)
    {
        Console.Error.WriteLine("Another program is using the eye cameras (Pimax's eye tracking or another eye tracker). The app closes it while it runs, and Pimax's eye tracking comes back when the app closes: answer the Windows administrator prompt.");
        return 3;
    }
    return 0;
}
catch (OperationCanceledException) when (stop.IsCancellationRequested) { return 0; }
catch (CameraBusyException)
{
    Console.Error.WriteLine("Eye cameras busy. Close any other program that is using the eye cameras.");
}
catch (Exception e) when (e is Win32Exception or IOException or InvalidDataException or CryptographicException or UnauthorizedAccessException
                              or InvalidOperationException or TimeoutException or AggregateException)
{
    Console.Error.WriteLine(e.Message);
}
return 1;

static class Native
{
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern IntPtr GetConsoleWindow();
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool ShowWindow(IntPtr window, int command);
    /// <summary>Hides the helper's terminal once the cameras are free; the helper itself stays until the app ends.</summary>
    public static void HideConsole() { IntPtr w = GetConsoleWindow(); if (w != IntPtr.Zero) ShowWindow(w, 0); }
}
