using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace DreamAirEye.Views
{
    /// <summary>1.1.41: The app's windows open centred on the primary screen. WPF's CenterScreen uses the screen with the
    /// mouse on it, and window positions in device-independent units go wrong across screens at different scales, so this
    /// works in the window's own pixels. A window still moves where it is put during a session.</summary>
    static class WindowPlace
    {
        [StructLayout(LayoutKind.Sequential)] struct Rect32 { public int L, T, R, B; }
        [StructLayout(LayoutKind.Sequential)] struct Point32 { public int X, Y; }
        [StructLayout(LayoutKind.Sequential)] struct MonitorInfo { public int Size; public Rect32 Monitor, Work; public int Flags; }
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out Rect32 r);
        [DllImport("user32.dll")] static extern IntPtr MonitorFromPoint(Point32 p, int flags);
        [DllImport("user32.dll")] static extern bool GetMonitorInfo(IntPtr m, ref MonitorInfo mi);
        [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, int flags);

        /// <summary>Centres the window on the primary screen's work area: at SourceInitialized (before it is shown, so it
        /// takes that screen's scale) and again once loaded, when a window that sizes to its content has its final size.</summary>
        public static void CentreOnPrimaryAtStart(Window w)
        {
            w.WindowStartupLocation = WindowStartupLocation.Manual;
            w.SourceInitialized += (s, e) => CentreOnPrimary(w);
            RoutedEventHandler loaded = null;
            loaded = (s, e) => { w.Loaded -= loaded; CentreOnPrimary(w); };
            w.Loaded += loaded;
        }

        static void CentreOnPrimary(Window w)
        {
            var h = new WindowInteropHelper(w).Handle;
            var mi = new MonitorInfo { Size = Marshal.SizeOf(typeof(MonitorInfo)) };
            if (h == IntPtr.Zero || !GetWindowRect(h, out var r) || !GetMonitorInfo(MonitorFromPoint(new Point32(), 1), ref mi)) return; // MONITOR_DEFAULTTOPRIMARY
            int width = r.R - r.L, height = r.B - r.T;
            SetWindowPos(h, IntPtr.Zero, mi.Work.L + Math.Max(0, (mi.Work.R - mi.Work.L - width) / 2), mi.Work.T + Math.Max(0, (mi.Work.B - mi.Work.T - height) / 2), 0, 0,
                0x0001 | 0x0004 | 0x0010); // keep size, z-order and activation
        }
    }
}
