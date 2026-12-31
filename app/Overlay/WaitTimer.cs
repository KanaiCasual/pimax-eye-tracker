using System;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace DreamAirEye.Views
{
    /// <summary>A high-resolution waitable timer (Windows 10 1803 and later): a 4 ms wait takes about 4 ms, where a plain
    /// wait rounds up to the 15.6 ms system tick.</summary>
    internal sealed class WaitTimer : WaitHandle
    {
        [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)] static extern IntPtr CreateWaitableTimerExW(IntPtr attributes, string name, uint flags, uint access);
        [DllImport("kernel32", SetLastError = true)] static extern bool SetWaitableTimer(SafeWaitHandle timer, ref long due, int period, IntPtr routine, IntPtr argument, bool resume);
        const uint HighResolution = 2, AllAccess = 0x1F0003;

        WaitTimer(IntPtr handle) { SafeWaitHandle = new SafeWaitHandle(handle, true); }

        public static WaitTimer TryCreate()
        {
            var h = CreateWaitableTimerExW(IntPtr.Zero, null, HighResolution, AllAccess);
            return h == IntPtr.Zero ? null : new WaitTimer(h);
        }

        public bool Arm(double ms) { long due = -(long)(Math.Max(.1, ms) * 10000); return SetWaitableTimer(SafeWaitHandle, ref due, 0, IntPtr.Zero, IntPtr.Zero, false); }
    }
}
