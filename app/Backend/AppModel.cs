using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;
using System.Windows.Threading;
using DreamAirEye.Eye;
using DreamAirEye.Overlay;

namespace DreamAirEye.Backend
{
    /// <summary>
    /// The app: its preferences, the engine host (EyeHost) polled about once a second, the SteamVR link for the in-headset
    /// prompts, the plugged-in headset, and the log. Lives on the UI thread.
    /// </summary>
    public sealed class AppModel : Observable, IDisposable
    {
        public readonly UiState Ui;
        public readonly EyeHost Eye;
        public readonly SteamVrLink SteamVr;
        public readonly Dispatcher Dispatcher;
        readonly DispatcherTimer timer;
        int tick;

        readonly bool noEngine;

        /// <param name="noEngine">Keep the engine off this session (--no-engine), whatever Run the engine says.</param>
        public AppModel(Dispatcher ui, bool noEngine = false)
        {
            Dispatcher = ui; this.noEngine = noEngine;
            Ui = UiState.Load();
            SteamVr = new SteamVrLink(ui, SteamVrRuntime);
            headset = HeadsetInfo.Find();
            if (headset.Present && headset.Key != Ui.SettingsType) { Ui.SettingsType = headset.Key; Ui.Save(); }
            Eye = new EyeHost(new EyeHost.Env
            {
                Root = EyeModels.Root, Ui = Ui, TypeKey = () => headset.Present ? headset.Key : Ui.SettingsType,
                CameraBlocker = CameraBlocker,
                CustomLibs = VrcftModule.CustomLibs(), ModuleZip = VrcftModule.PayloadZip,
                StartTakeover = () => PimaxTakeover.Start(EyeChipCameras.Worker), AutoTakeover = true,
                Log = Log,
                UiContext = new DispatcherSynchronizationContext(ui),
            });
            timer = new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background, (s, e) => Poll(), ui);
        }

        /// <summary>Starts polling; the engine starts at the first poll if Run the engine is on and nothing blocks it.</summary>
        public void Start() { timer.Start(); Poll(); }

        void Poll()
        {
            tick++;
            if (tick % 4 == 1) CheckHeadset();
            if (tick % 2 == 1) Eye.Poll();
        }

        // ------------------------------------------------------------ headset and cameras

        Headset headset = new Headset();
        /// <summary>The plugged-in headset in the user's terms, or why it can't be used.</summary>
        public string HeadsetText => HeadsetInfo.Problem(headset) ?? headset.Name;

        /// <summary>A different headset (or the same one's eye chip) showing up or going: the Eye page moves to that type's files.</summary>
        void CheckHeadset()
        {
            var h = HeadsetInfo.Find();
            if (h.Key == headset.Key && h.Chip == headset.Chip && h.Product == headset.Product) return;
            headset = h;
            if (h.Present && h.Key != Ui.SettingsType) { Ui.SettingsType = h.Key; Ui.Save(); }
            Raise(nameof(HeadsetText));
            Eye.OnTypeChanged();
        }

        /// <summary>Why the engine can't take the cameras now (EyeHost.Env.CameraBlocker); null when it can.</summary>
        string CameraBlocker()
        {
            if (noEngine) return "Started with --no-engine: the engine stays off until the app is started again.";
            return HeadsetInfo.Problem(headset);
        }

        // ------------------------------------------------------------ SteamVR

        /// <summary>SteamVR's folder: openvrpaths.vrpath's runtime, or Steam's default SteamVR folder.</summary>
        static string SteamVrRuntime()
        {
            try
            {
                string vrpath = Path.Combine(Paths.LocalAppData, "openvr", "openvrpaths.vrpath");
                if (File.Exists(vrpath) && new JavaScriptSerializer().DeserializeObject(File.ReadAllText(vrpath)) is Dictionary<string, object> d
                    && d.TryGetValue("runtime", out var r) && r is object[] list)
                    foreach (var p in list.OfType<string>()) if (Directory.Exists(p)) return p;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ArgumentException || e is InvalidOperationException) { }
            string steam = Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string;
            if (string.IsNullOrEmpty(steam)) steam = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam");
            return Path.Combine(steam.Replace('/', '\\'), "steamapps", "common", "SteamVR");
        }

        // ------------------------------------------------------------ log

        string lastLog = "";
        /// <summary>The newest log line, for the window's status line.</summary>
        public string LastLog => lastLog;

        public void Log(string text)
        {
            LogFile.Append(LogFile.AppLog, text);
            if (Dispatcher.CheckAccess()) { lastLog = text; Raise(nameof(LastLog)); }
            else Dispatcher.BeginInvoke(new Action(() => { lastLog = text; Raise(nameof(LastLog)); }));
        }

        public void Dispose()
        {
            timer.Stop();
            Eye.Dispose();
            SteamVr.Dispose();
        }
    }
}
