using System;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using DreamAirEye.Backend;
using DreamAirEye.Overlay;
using DreamAirEye.Views;

namespace DreamAirEye
{
    public partial class MainWindow : Window, IEyeKeysWindow
    {
        public AppModel Model { get; }
        readonly HeadsetOverlays overlays;
        readonly EyeView page;
        readonly EventWaitHandle showSignal;
        readonly RegisteredWaitHandle showWait;
        TaskCompletionSource<bool> dialog;
        bool closed;

        public MainWindow()
        {
            InitializeComponent();
            Model = new AppModel(Dispatcher, Program.NoEngine);
            DataContext = Model;
            overlays = new HeadsetOverlays(Model);
            page = new EyeView(Model, overlays);
            Host.Content = page;
            TabStrip.ItemsSource = EyeView.Tabs;
            TabStrip.SelectedIndex = 0;
            WindowPlace.CentreOnPrimaryAtStart(this);
            // A second start brings this window forward instead of running twice.
            showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, Program.ShowEvent);
            showWait = ThreadPool.RegisterWaitForSingleObject(showSignal, (s, t) => Dispatcher.BeginInvoke(new Action(Reveal)), null, Timeout.Infinite, false);
            Loaded += (s, e) => { Model.Start(); page.Shown(); };
        }

        void Reveal()
        {
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            base.OnClosing(e);
            if (e.Cancel || closed) return;
            closed = true;
            page.Hidden();
            overlays.Dispose();
            Model.Dispose();
            showWait.Unregister(null);
            showSignal.Dispose();
        }

        // ------------------------------------------------------------ tabs

        void OnTab(object sender, SelectionChangedEventArgs e)
        {
            if (TabStrip.SelectedItem is PageTab tab) page.ShowTab(tab.Tab);
        }

        /// <summary>Ctrl+Tab and Ctrl+Shift+Tab: the next or previous tab. Keyboard focus that was on the page moves to the tab.</summary>
        void StepTab(int step)
        {
            bool refocus = Host.IsKeyboardFocusWithin || TabStrip.IsKeyboardFocusWithin;
            int count = TabStrip.Items.Count;
            TabStrip.SelectedIndex = (TabStrip.SelectedIndex + step + count) % count;
            if (!refocus) return;
            TabStrip.UpdateLayout();
            (TabStrip.ItemContainerGenerator.ContainerFromIndex(TabStrip.SelectedIndex) as UIElement)?.Focus();
        }

        // ------------------------------------------------------------ confirmation dialog

        bool IEyeKeysWindow.DialogOpen => DialogLayer.Visibility == Visibility.Visible;

        public Task<bool> ConfirmAsync(string title, string text, string ok, bool danger)
        {
            dialog?.TrySetResult(false);
            dialog = new TaskCompletionSource<bool>();
            DialogTitle.Text = title; DialogText.Text = text; DialogOk.Content = ok;
            DialogOk.Style = (Style)FindResource(danger ? "Danger" : "Primary");
            DialogLayer.Visibility = Visibility.Visible;
            Dispatcher.BeginInvoke(new Action(() => (danger ? DialogCancel : DialogOk).Focus()), DispatcherPriority.Input);
            return dialog.Task;
        }

        void CloseDialog(bool result)
        {
            DialogLayer.Visibility = Visibility.Collapsed;
            var d = dialog; dialog = null; d?.TrySetResult(result);
        }

        void OnDialogOk(object sender, RoutedEventArgs e) => CloseDialog(true);
        void OnDialogCancel(object sender, RoutedEventArgs e) => CloseDialog(false);

        protected override void OnPreviewKeyDown(KeyEventArgs e)
        {
            if (DialogLayer.Visibility == Visibility.Visible)
            {
                if (e.Key == Key.Escape) { CloseDialog(false); e.Handled = true; return; }
                if (e.Key == Key.Tab && !DialogLayer.IsKeyboardFocusWithin) { DialogCancel.Focus(); e.Handled = true; return; }
            }
            else if ((Keyboard.Modifiers & ~ModifierKeys.Shift) == ModifierKeys.Control && e.Key == Key.Tab)
            {
                StepTab((Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? -1 : 1); e.Handled = true; return;
            }
            base.OnPreviewKeyDown(e);
        }
    }
}
