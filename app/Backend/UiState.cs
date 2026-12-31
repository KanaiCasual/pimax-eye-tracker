using System;
using System.IO;
using System.Web.Script.Serialization;

namespace DreamAirEye.Backend
{
    /// <summary>The app's own preferences, in DreamAirEye\ui-state.json. The engine's choices per headset type are in its config.json.</summary>
    public sealed class UiState
    {
        /// <summary>Start the engine when the app opens (the Run the engine switch's state at start).</summary>
        public bool EyeAutoStart { get; set; }
        /// <summary>The Eye page's live view of the engine (EyeLiveView) is open.</summary>
        public bool EyeLiveView { get; set; }
        /// <summary>The live view's 3D headset is shown.</summary>
        public bool EyeLive3D { get; set; } = true;
        /// <summary>The live view's overlays are shown.</summary>
        public bool EyeLiveOverlays { get; set; } = true;
        /// <summary>The live view's occlusion heatmap is on (off by default: about half a CPU core).</summary>
        public bool EyeLiveHeatmap { get; set; }
        /// <summary>The last headset type seen (its folder key): the Eye page shows that type's files while no headset is plugged in.</summary>
        public string SettingsType { get; set; } = "DreamAir";

        static string FilePath => Path.Combine(Paths.Data, "ui-state.json");
        static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
        static readonly object Gate = new object();

        public static UiState Load()
        {
            try
            {
                if (File.Exists(FilePath))
                {
                    var s = Json.Deserialize<UiState>(File.ReadAllText(FilePath));
                    if (s != null)
                    {
                        s.SettingsType = string.IsNullOrEmpty(s.SettingsType) ? "DreamAir" : s.SettingsType;
                        return s;
                    }
                }
            }
            catch (Exception)
            {
                // A corrupt file is kept aside rather than silently overwritten.
                try { File.Copy(FilePath, FilePath + ".unreadable", true); } catch { }
            }
            return new UiState();
        }

        public void Save()
        {
            lock (Gate)
            {
                try
                {
                    Directory.CreateDirectory(Paths.Data);
                    string temp = FilePath + ".tmp";
                    File.WriteAllText(temp, Json.Serialize(this));
                    if (File.Exists(FilePath)) File.Replace(temp, FilePath, null); else File.Move(temp, FilePath);
                }
                catch { /* preferences are best-effort */ }
            }
        }
    }
}
