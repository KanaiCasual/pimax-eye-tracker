using System;
using System.Collections.Generic;
using System.Windows.Threading;
using DreamAirEye.Backend;

namespace DreamAirEye.Overlay
{
    /// <summary>
    /// The app's single OpenVR connection (OpenVR allows one per process), shared by the play area, live settings,
    /// the performance overlay and the dashboard panel. Connects only while some feature wants it and SteamVR is
    /// already running; connects as a background application, so it never starts SteamVR or keeps it running.
    /// After SteamVR asks applications to quit, it waits 10 s before trying again so a closing SteamVR is not re-attached.
    /// </summary>
    public sealed class SteamVrLink
    {
        readonly Func<string> runtime;
        readonly DispatcherTimer timer;
        readonly HashSet<string> users = new HashSet<string>();
        OpenVrClient client; DateTime nextAttempt = DateTime.MinValue;

        public string Reason { get; private set; } = "SteamVR is not running.";
        /// <summary>Raised on the UI thread after a connection is made / after it is gone.</summary>
        public event Action Connected, Disconnected;

        public SteamVrLink(Dispatcher ui, Func<string> runtime)
        {
            this.runtime = runtime;
            timer = new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Background, (s, e) => Tick(), ui);
            timer.Stop();
        }

        public OpenVrClient Client => client != null && client.Open ? client : null;

        /// <summary>
        /// Held by the overlay thread around its SteamVR calls and by the disconnect, so the connection is never shut
        /// down in the middle of another thread's call.
        /// </summary>
        public readonly object Gate = new object();

        public void Want(string user, bool want)
        {
            if (want) users.Add(user); else users.Remove(user);
            if (users.Count > 0) { if (!timer.IsEnabled) { timer.Start(); Tick(); } }
            else { timer.Stop(); Drop(); }
        }

        void Tick()
        {
            if (client != null && !client.Open) Drop();
            if (client == null)
            {
                if (DateTime.UtcNow < nextAttempt) return;
                nextAttempt = DateTime.UtcNow.AddSeconds(3);
                if (!Processes.SteamVR) { Reason = "SteamVR is not running."; return; }
                client = OpenVrClient.TryConnect(runtime(), out var reason);
                Reason = reason;
                if (client != null) Connected?.Invoke();
                return;
            }
            if (!client.PumpEvents()) { Drop(); nextAttempt = DateTime.UtcNow.AddSeconds(10); Reason = "SteamVR closed."; }
        }

        void Drop()
        {
            if (client == null) return;
            var c = client; client = null;
            lock (Gate) c.Dispose();
            Disconnected?.Invoke();
        }

        public void Dispose() { timer.Stop(); Drop(); }
    }
}
