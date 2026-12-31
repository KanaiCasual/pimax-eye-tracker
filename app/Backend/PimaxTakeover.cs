using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Threading;

namespace DreamAirEye.Backend
{
    /// <summary>
    /// Pimax's eye runtime holds the eye cameras while it runs. The app takes it over while it runs and gives it back when it closes.
    /// Stopping it needs administrator rights, which the app itself does not need, so a small helper does it: the camera worker started
    /// with <c>--lease</c> through a Windows administrator prompt. It signals an event the app made, holds the takeover until the app
    /// has ended, then restores Pimax's runtime.
    /// </summary>
    public static class PimaxTakeover
    {
        /// <summary>Both camera worker messages that ask for the helper end their advice with this.</summary>
        public const string Marker = "answer the Windows administrator prompt";

        /// <summary>Where the helper writes why it failed (it runs elevated and ends before the app can read its output).</summary>
        static string FailureLog => System.IO.Path.Combine(Paths.Data, "eye-takeover.log");

        static string Failure()
        {
            try { return System.IO.File.Exists(FailureLog) ? System.IO.File.ReadAllText(FailureLog).Trim() : ""; }
            catch (System.IO.IOException) { return ""; }
            catch (UnauthorizedAccessException) { return ""; }
        }
        const int WaitSeconds = 90;

        /// <summary>Whether a camera error is the worker asking for the helper.</summary>
        public static bool Needed(string cameraError) => cameraError != null && cameraError.Contains(Marker);

        /// <summary>Starts the helper (the user answers the Windows prompt) and waits until it has Pimax's runtime stopped.
        /// Null when it is done; otherwise why not, in the user's terms. Blocks: not for the UI thread.</summary>
        public static string Start(string worker)
        {
            try { System.IO.File.Delete(FailureLog); } catch (System.IO.IOException) { } catch (UnauthorizedAccessException) { }
            string name = "Local\\PimaxEyeLeaseReady-" + Guid.NewGuid().ToString("N");
            using (var ready = new EventWaitHandle(false, EventResetMode.ManualReset, name))
            {
                var info = new ProcessStartInfo(worker, "--lease " + Process.GetCurrentProcess().Id + " " + name + " \"" + FailureLog + "\"")
                { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Normal }; // a small terminal shows what is stopped
                Process helper;
                try { helper = Process.Start(info); }
                catch (Win32Exception e) when (e.NativeErrorCode == 1223) { return "The administrator prompt was declined."; }
                catch (Win32Exception e) { return "The helper could not start: " + e.Message; }
                using (helper)
                {
                    var wait = Stopwatch.StartNew();
                    while (wait.Elapsed.TotalSeconds < WaitSeconds)
                    {
                        if (ready.WaitOne(250)) return null;
                        bool gone;
                        try { gone = helper != null && helper.HasExited; } catch (Win32Exception) { gone = false; }
                        if (gone)
                        {
                            if (ready.WaitOne(0)) return null;
                            string why = Failure();
                            return "The helper could not take the eye cameras over" + (why.Length > 0 ? ": " + why : " (exit code " + SafeCode(helper) + ")") + ".";
                        }
                    }
                    return "Pimax's eye tracking did not stop in " + WaitSeconds + " s.";
                }
            }
        }

        static string SafeCode(Process p) { try { return p.ExitCode.ToString(); } catch (Win32Exception) { return "unknown"; } }
    }
}
