using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using DreamAirEye.Eye;
using DreamAirEye.Overlay;

namespace DreamAirEye.Views
{
    /// <summary>The window whose keys run a recording (MainWindow, which has the session's buttons): while a dialog is up in it, they are the dialog's.</summary>
    public interface IEyeKeysWindow { bool DialogOpen { get; } }

    /// <summary>
    /// Enter, Backspace and Esc while a recording, calibration or check is up and the app's main window has the keyboard: taken before
    /// the focused control sees them, so one keystroke does one thing (Enter on a focused Stop button must not also press it). A text
    /// box, a dialog and the app's other windows (the pupil marker uses these keys) keep their keys, which the keyboard hook ignores
    /// too; outside the app the hook hears them (<see cref="HeadsetOverlays"/>).
    /// </summary>
    public static class EyeWindowKeys
    {
        static Func<IEyeScript> script;
        static Action<HeadsetOverlays.CalAction> press;

        static EyeWindowKeys() =>
            EventManager.RegisterClassHandler(typeof(Window), Keyboard.PreviewKeyDownEvent, new KeyEventHandler(OnKey));

        /// <summary>Where the script comes from and where its presses go; nulls to stop.</summary>
        public static void Watch(Func<IEyeScript> current, Action<HeadsetOverlays.CalAction> to) { script = current; press = to; }

        static void OnKey(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter && e.Key != Key.Back && e.Key != Key.Escape || script?.Invoke() == null) return;
            if (ComponentDispatcher.IsThreadModal || !(sender is IEyeKeysWindow main) || main.DialogOpen) return;
            if (e.OriginalSource is TextBoxBase || e.OriginalSource is PasswordBox || e.OriginalSource is ComboBox box && box.IsEditable) return;
            e.Handled = true;
            if (!e.IsRepeat) press?.Invoke(e.Key == Key.Enter ? HeadsetOverlays.CalAction.Confirm : HeadsetOverlays.CalAction.Back);
        }
    }
}
