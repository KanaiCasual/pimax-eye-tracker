using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using DreamAirEye.Backend;

namespace DreamAirEye
{
    public static class Program
    {
        const string InstanceMutex = "Local\\PimaxEyeTracker1";
        public const string ShowEvent = "Local\\PimaxEyeTrackerShow1";

        /// <summary>--no-engine: the engine stays off this session whatever Run the engine says (the switch itself is not changed).</summary>
        public static bool NoEngine { get; private set; }

        [STAThread]
        public static int Main(string[] args)
        {
            NoEngine = args.Contains("--no-engine");
            Mutex instance = null;
            try
            {
                instance = new Mutex(true, InstanceMutex, out bool created);
                if (!created)
                {
                    try { using (var signal = EventWaitHandle.OpenExisting(ShowEvent)) signal.Set(); } catch { }
                    instance.Dispose(); instance = null;
                    return 0;
                }
                Directory.CreateDirectory(Paths.Data);
                Payload.Prepare();
                var app = new App();
                app.InitializeComponent();
                FontFiles.Use(app.Resources);
                app.ShutdownMode = ShutdownMode.OnMainWindowClose;
                var window = new MainWindow();
                window.Show();
                return app.Run(window);
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.ToString(), AppInfo.Name + " startup error", MessageBoxButton.OK, MessageBoxImage.Error);
                return 1;
            }
            finally
            {
                if (instance != null) { try { instance.ReleaseMutex(); } catch { } instance.Dispose(); }
            }
        }
    }
}
