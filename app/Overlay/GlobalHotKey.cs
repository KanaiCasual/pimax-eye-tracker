using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;

namespace DreamAirEye.Overlay
{
    /// <summary>
    /// A shortcut as a combination, with the same rules as VR Gaze Mirror's Desktop Cover hotkey (CoverHotKeys): each modifier
    /// names its key (LCtrl, RAlt, ...) - the modifier's own bit, the same bit four places up for the left key, eight places up
    /// for the right one, both for both keys held together. Stored as text, e.g. "LCtrl + LAlt + O".
    /// </summary>
    public static class HotKeyCombo
    {
        // The values Windows' RegisterHotKey uses.
        public const int Alt = 1, Ctrl = 2, Shift = 4, Win = 8, All = Alt | Ctrl | Shift | Win;
        public const int Sides = All << 4 | All << 8;
        public static bool Sided(int modifiers) => (modifiers & Sides) != 0;

        /// <summary>A side counts only with its modifier.</summary>
        public static int Tidy(int modifiers) { int named = modifiers & All; return named | (modifiers & (named << 4 | named << 8)); }

        /// <summary>A combination saved before the sides existed ("Ctrl+Alt+O") took either key: it names the left keys from now on.</summary>
        public static int WithSides(int modifiers)
        {
            int tidy = Tidy(modifiers);
            foreach (int m in new[] { Alt, Ctrl, Shift, Win })
                if ((tidy & m) != 0 && (tidy & (m << 4 | m << 8)) == 0) tidy |= m << 4;
            return tidy;
        }

        // Virtual-key codes of the two keys of each modifier, in the order the text names them.
        static readonly (int Modifier, int LeftKey, int RightKey, string Name)[] Table =
            { (Ctrl, 0xA2, 0xA3, "Ctrl"), (Alt, 0xA4, 0xA5, "Alt"), (Shift, 0xA0, 0xA1, "Shift"), (Win, 0x5B, 0x5C, "Win") };

        /// <summary>
        /// Whether exactly these modifiers are down: one not named = neither of its keys; one named with its sides = the keys
        /// named and not the other (both named = both); one named without a side = either key.
        /// </summary>
        public static bool Held(int modifiers, Func<int, bool> isDown)
        {
            foreach (var (m, leftKey, rightKey, _) in Table)
            {
                bool left = isDown(leftKey), right = isDown(rightKey);
                bool wantLeft = (modifiers & m << 4) != 0, wantRight = (modifiers & m << 8) != 0;
                bool held = (modifiers & m) == 0 ? !left && !right : wantLeft || wantRight ? left == wantLeft && right == wantRight : left || right;
                if (!held) return false;
            }
            return true;
        }

        /// <summary>F1 to F24, Pause and Scroll Lock: keys nobody types with, so they may stand alone or with Shift only.</summary>
        public static bool StandsAlone(int vk) => vk >= 0x70 && vk <= 0x87 || vk == 0x13 || vk == 0x91;

        /// <summary>A key one types with needs Ctrl, Alt or the Windows key with it, or every press while typing would toggle the OSD.</summary>
        public static bool Allowed(int vk, int modifiers) => vk > 0 && vk < 256 && (StandsAlone(vk) || (modifiers & (Ctrl | Alt | Win)) != 0);

        public static string KeyName(int vk)
        {
            var key = KeyInterop.KeyFromVirtualKey(vk);
            return key >= Key.D0 && key <= Key.D9 ? ((int)(key - Key.D0)).ToString() : key.ToString();
        }

        public static string Text(int vk, int modifiers)
        {
            if (vk <= 0 || vk >= 256) return "";
            var parts = new List<string>();
            foreach (var (m, _, _, name) in Table)
            {
                if ((modifiers & m) == 0) continue;
                bool left = (modifiers & m << 4) != 0, right = (modifiers & m << 8) != 0;
                if (left) parts.Add("L" + name);
                if (right) parts.Add("R" + name);
                if (!left && !right) parts.Add(name);
            }
            parts.Add(KeyName(vk));
            return string.Join(" + ", parts);
        }

        /// <summary>Reads "LCtrl + LAlt + O" (and the older "Ctrl+Alt+O", which becomes the left keys).</summary>
        public static bool TryParse(string text, out int vk, out int modifiers)
        {
            vk = 0; modifiers = 0;
            foreach (var part in (text ?? "").Split('+').Select(p => p.Trim()).Where(p => p.Length > 0))
            {
                string p = part.ToLowerInvariant(), side = "";
                if (p.Length > 1 && (p[0] == 'l' || p[0] == 'r') && Table.Any(t => t.Name.ToLowerInvariant() == p.Substring(1))) { side = p.Substring(0, 1); p = p.Substring(1); }
                if (p == "control") p = "ctrl";
                int m = Table.Where(t => t.Name.ToLowerInvariant() == p).Select(t => t.Modifier).FirstOrDefault();
                if (m != 0) { modifiers |= m | (side == "l" ? m << 4 : side == "r" ? m << 8 : 0); continue; }
                if (vk != 0) return false;
                string name = part.Length == 1 && char.IsDigit(part[0]) ? "D" + part : part;
                if (!Enum.TryParse(name, true, out Key key) || IsModifier(key)) return false;
                vk = KeyInterop.VirtualKeyFromKey(key);
            }
            modifiers = WithSides(modifiers);
            return vk > 0 && vk < 256;
        }

        /// <summary>The combination being pressed now (WPF key event), each modifier with the key of it that is down - left, right or both.</summary>
        public static int ModifiersHeld()
        {
            var held = Keyboard.Modifiers;
            int One(ModifierKeys which, int m, Key left, Key right)
            {
                if (!held.HasFlag(which)) return 0;
                int sides = (Keyboard.IsKeyDown(left) ? m << 4 : 0) | (Keyboard.IsKeyDown(right) ? m << 8 : 0);
                return m | (sides != 0 ? sides : m << 4);
            }
            return One(ModifierKeys.Alt, Alt, Key.LeftAlt, Key.RightAlt) | One(ModifierKeys.Control, Ctrl, Key.LeftCtrl, Key.RightCtrl)
                 | One(ModifierKeys.Shift, Shift, Key.LeftShift, Key.RightShift) | One(ModifierKeys.Windows, Win, Key.LWin, Key.RWin);
        }

        public static bool IsModifier(Key k) => k == Key.LeftCtrl || k == Key.RightCtrl || k == Key.LeftAlt || k == Key.RightAlt ||
            k == Key.LeftShift || k == Key.RightShift || k == Key.LWin || k == Key.RWin || k == Key.System;
    }

    /// <summary>
    /// A system-wide keyboard shortcut that works while the app is in the tray and inside games. It comes two ways, as VR Gaze
    /// Mirror's Desktop Cover hotkey does: a hotkey registered with Windows (it also tells when another program owns the
    /// combination), and a low-level keyboard hook, because a game that reads the keyboard itself (DCS does) keeps Windows'
    /// hotkeys from firing while it has focus. Both may see the same press: presses within a moment of each other count once.
    /// The hook runs on a thread of its own, so a busy app never delays anyone's typing; it only looks, it never swallows a key.
    /// A game running as administrator is out of reach of both while it has focus (Windows keeps lower-rights programs out).
    /// </summary>
    public sealed class GlobalHotKey : IDisposable
    {
        const int Id = 0xC1A7, WmHotkey = 0x0312, WhKeyboardLl = 13, WmKeyDown = 0x100, WmKeyUp = 0x101, WmSysKeyDown = 0x104, WmSysKeyUp = 0x105, WmQuit = 0x12;
        const uint ModNoRepeat = 0x4000;
        const int SamePressMs = 400;
        delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);
        [StructLayout(LayoutKind.Sequential)] struct Msg { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public int x, y; }
        [DllImport("user32", SetLastError = true)] static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint vk);
        [DllImport("user32", SetLastError = true)] static extern bool UnregisterHotKey(IntPtr hwnd, int id);
        [DllImport("user32")] static extern short GetAsyncKeyState(int vk);
        [DllImport("user32", SetLastError = true)] static extern IntPtr SetWindowsHookEx(int id, HookProc proc, IntPtr module, uint thread);
        [DllImport("user32")] static extern bool UnhookWindowsHookEx(IntPtr hook);
        [DllImport("user32")] static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
        [DllImport("user32")] static extern int GetMessage(out Msg msg, IntPtr hwnd, uint min, uint max);
        [DllImport("user32")] static extern bool PostThreadMessage(uint thread, uint msg, IntPtr wParam, IntPtr lParam);
        [DllImport("kernel32")] static extern uint GetCurrentThreadId();
        [DllImport("kernel32", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandle(string name);

        readonly HwndSource window;
        readonly System.Windows.Threading.Dispatcher dispatcher;
        readonly HookProc hookProc; // kept alive: Windows holds only a pointer to it
        readonly System.Threading.Thread hookThread;
        uint hookThreadId;
        bool registered;
        volatile int targetVk, modifiers; // 0 = no shortcut (or one is being recorded)
        bool keyDown; long lastPress = long.MinValue / 2;
        public event Action Pressed;

        public GlobalHotKey()
        {
            dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            window = new HwndSource(new HwndSourceParameters("DreamAirEyeHotKey") { ParentWindow = new IntPtr(-3), Width = 0, Height = 0, WindowStyle = 0 });
            window.AddHook((IntPtr hwnd, int msg, IntPtr w, IntPtr l, ref bool handled) =>
            {
                // Windows knows Ctrl, not LCtrl or RCtrl: the sides are checked as the hotkey arrives.
                if (msg == WmHotkey && (int)w == Id) { handled = true; if (ExactlyHeld()) Fire(); }
                return IntPtr.Zero;
            });
            hookProc = OnKey;
            var started = new System.Threading.ManualResetEventSlim();
            hookThread = new System.Threading.Thread(() =>
            {
                hookThreadId = GetCurrentThreadId();
                IntPtr hook = SetWindowsHookEx(WhKeyboardLl, hookProc, GetModuleHandle(null), 0);
                started.Set();
                while (GetMessage(out var m, IntPtr.Zero, 0, 0) > 0) { } // low-level hooks are called through this thread's message loop
                if (hook != IntPtr.Zero) UnhookWindowsHookEx(hook);
            }) { IsBackground = true, Name = "Keyboard hook" };
            hookThread.Start();
            started.Wait(2000);
        }

        bool ExactlyHeld() { int m = modifiers; return !HotKeyCombo.Sided(m) || HotKeyCombo.Held(m, vk => (GetAsyncKeyState(vk) & 0x8000) != 0); }

        IntPtr OnKey(int code, IntPtr wParam, IntPtr lParam)
        {
            int vk = targetVk;
            if (code >= 0 && vk != 0 && Marshal.ReadInt32(lParam) == vk)
            {
                int msg = (int)wParam;
                if (msg == WmKeyDown || msg == WmSysKeyDown)
                {
                    // Key repeat sends more downs; one press = one toggle. The modifiers are already down, so they read as held.
                    if (!keyDown && ExactlyHeld()) dispatcher.BeginInvoke(new Action(Fire));
                    keyDown = true;
                }
                else if (msg == WmKeyUp || msg == WmSysKeyUp) keyDown = false;
            }
            return CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
        }

        /// <summary>On the app's thread: the hotkey and the hook both report the same press on the desktop; it counts once.</summary>
        void Fire()
        {
            long now = Environment.TickCount;
            if (now - lastPress < SamePressMs) return;
            lastPress = now;
            Pressed?.Invoke();
        }

        /// <summary>Registers "LCtrl + LAlt + O"-style text. Returns "" on success, otherwise why it failed. Empty text releases the shortcut.</summary>
        public string Register(string text)
        {
            targetVk = 0;
            if (registered) { UnregisterHotKey(window.Handle, Id); registered = false; }
            if (string.IsNullOrWhiteSpace(text)) return "";
            if (!HotKeyCombo.TryParse(text, out int vk, out int mods)) return "\"" + text + "\" is not a valid shortcut.";
            if (!RegisterHotKey(window.Handle, Id, (uint)(mods & HotKeyCombo.All) | ModNoRepeat, (uint)vk))
                return HotKeyCombo.Text(vk, mods) + " is already used by another program. Choose a different shortcut.";
            registered = true; modifiers = mods; targetVk = vk;
            return "";
        }

        /// <summary>0.5.24: reports one key (0 = none) through the hook only, without RegisterHotKey, so it still reaches other programs.</summary>
        public void Watch(int vk) { Register(""); modifiers = 0; targetVk = vk; }

        public void Dispose()
        {
            targetVk = 0;
            if (registered) UnregisterHotKey(window.Handle, Id);
            if (hookThreadId != 0) PostThreadMessage(hookThreadId, WmQuit, IntPtr.Zero, IntPtr.Zero);
            window.Dispose();
        }
    }
}
