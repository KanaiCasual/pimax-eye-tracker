using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;

namespace DreamAirEye
{
    public abstract class Observable : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler PropertyChanged;
        protected void Raise([CallerMemberName] string name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        protected bool Set<T>(ref T field, T value, [CallerMemberName] string name = null)
        {
            if (EqualityComparer<T>.Default.Equals(field, value)) return false;
            field = value; Raise(name); return true;
        }
    }
}

namespace DreamAirEye.Backend
{
    public static class AppInfo
    {
        public const string Name = "Pimax Eye Tracker";
        public const string Version = "0.7.0";
    }

    /// <summary>The app's folders. Everything it writes is under <see cref="Data"/> (%LOCALAPPDATA%\PimaxEyeTracker).</summary>
    public static class Paths
    {
        // Explicit static constructor: fields are initialised at first use, so a process that redirects LOCALAPPDATA first (tests)
        // gets the redirected folder.
        static Paths() { }

        /// <summary>DAE_LOCALAPPDATA_ROOT stands in for LOCALAPPDATA.</summary>
        public static readonly string LocalAppData =
            Environment.GetEnvironmentVariable("DAE_LOCALAPPDATA_ROOT") is string r && r.Length > 0 ? r
            : Environment.GetEnvironmentVariable("LOCALAPPDATA") is string v && v.Length > 0
                ? v : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        public static readonly string Data = ResolveData(LocalAppData);

        /// <summary>The data folder the app was called before it worked with every Pimax headset.</summary>
        const string LegacyFolder = "DreamAirEye";
        const string Folder = "PimaxEyeTracker";

        /// <summary>
        /// %LOCALAPPDATA%\PimaxEyeTracker. An earlier version's %LOCALAPPDATA%\DreamAirEye (models, recordings, calibration) is moved
        /// there on the first start; when it cannot be moved (a copy of the old app still has files open) the old folder keeps
        /// being used, so nothing looks lost.
        /// </summary>
        public static string ResolveData(string localAppData)
        {
            string now = Path.Combine(localAppData, Folder), old = Path.Combine(localAppData, LegacyFolder);
            if (Directory.Exists(now) || !Directory.Exists(old)) return now;
            // A virus scanner or the indexer can hold a file for a moment: a few tries, then the old folder stays in use.
            for (int attempt = 0; ; attempt++)
            {
                try { Directory.Move(old, now); return now; }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                    if (attempt >= 3) return old;
                    System.Threading.Thread.Sleep(250);
                }
            }
        }
        /// <summary>The embedded payload (the trainer and the VRCFaceTracking module), extracted per version.</summary>
        public static string Runtime => Path.Combine(Data, "Runtime-" + AppInfo.Version);
        /// <summary>Where the embedded camera worker is extracted (PimaxEyeCamera.exe).</summary>
        public static string CameraWorker => Path.Combine(Runtime, "eye", "camera");
        public static string ExePath => Assembly.GetExecutingAssembly().Location;
    }

    public static class Processes
    {
        public static bool Running(params string[] names)
        {
            foreach (var n in names)
            {
                var p = Process.GetProcessesByName(n);
                bool any = p.Length > 0;
                foreach (var x in p) x.Dispose();
                if (any) return true;
            }
            return false;
        }

        /// <summary>DAE_SIMULATE_NO_STEAMVR=1 (tests) keeps the app away from a SteamVR that is really running.</summary>
        public static bool SteamVR => Environment.GetEnvironmentVariable("DAE_SIMULATE_NO_STEAMVR") != "1" && Running("vrserver", "vrcompositor", "vrmonitor");

        public static int[] Ids(string name)
        {
            var p = Process.GetProcessesByName(name);
            var ids = p.Select(x => x.Id).OrderBy(i => i).ToArray();
            foreach (var x in p) x.Dispose();
            return ids;
        }

        /// <summary>The name and command line of each process of an executable (WMI); null when they cannot be read.</summary>
        public static List<(string Name, string CommandLine)> CommandLines(string exe)
        {
            try
            {
                using (var search = new System.Management.ManagementObjectSearcher("SELECT Name, CommandLine FROM Win32_Process WHERE Name = '" + exe.Replace("'", "") + "'"))
                using (var found = search.Get())
                    return found.Cast<System.Management.ManagementObject>().Select(o => { using (o) return ((string)o["Name"], (string)o["CommandLine"]); }).ToList();
            }
            catch (Exception e) when (e is System.Management.ManagementException || e is System.Runtime.InteropServices.COMException || e is UnauthorizedAccessException) { return null; }
        }
    }

    /// <summary>Extracts the embedded payload (Payload.zip: eye\tools, eye\vrcft) into <see cref="Paths.Runtime"/>.</summary>
    public static class Payload
    {
        public static void Prepare()
        {
            string root = Paths.Runtime;
            Directory.CreateDirectory(root);
            using (var input = Assembly.GetExecutingAssembly().GetManifestResourceStream("Payload.zip"))
            {
                if (input == null) throw new InvalidOperationException("Embedded payload is missing.");
                string fullRoot = Path.GetFullPath(root) + Path.DirectorySeparatorChar;
                var payload = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                using (var zip = new ZipArchive(input, ZipArchiveMode.Read))
                    foreach (var entry in zip.Entries)
                    {
                        if (entry.FullName.EndsWith("/")) continue;
                        string path = Path.GetFullPath(Path.Combine(root, entry.FullName.Replace('/', Path.DirectorySeparatorChar)));
                        if (!path.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Invalid payload path.");
                        payload.Add(path);
                        byte[] bytes;
                        using (var data = entry.Open()) using (var memory = new MemoryStream()) { data.CopyTo(memory); bytes = memory.ToArray(); }
                        if (File.Exists(path) && SameHash(File.ReadAllBytes(path), bytes)) continue;
                        Directory.CreateDirectory(Path.GetDirectoryName(path));
                        string temporary = path + ".new";
                        File.WriteAllBytes(temporary, bytes);
                        if (File.Exists(path)) File.Delete(path);
                        File.Move(temporary, path);
                    }
                RemoveStale(root, payload);
            }
        }

        /// <summary>Deletes the files under root that are not in keep (full paths), and the folders that leaves empty.</summary>
        public static void RemoveStale(string root, ISet<string> keep)
        {
            string full = Path.GetFullPath(root);
            foreach (var file in Directory.GetFiles(full, "*", SearchOption.AllDirectories))
                if (!keep.Contains(file)) try { File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            foreach (var dir in Directory.GetDirectories(full, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length))
                if (!Directory.EnumerateFileSystemEntries(dir).Any()) try { Directory.Delete(dir); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        static bool SameHash(byte[] a, byte[] b)
        {
            using (var hash = SHA256.Create())
                return Convert.ToBase64String(hash.ComputeHash(a)) == Convert.ToBase64String(hash.ComputeHash(b));
        }
    }

    /// <summary>
    /// The app's log (app.log in <see cref="Paths.Data"/>), kept to two files: past MaxBytes it becomes app.previous.log and a new
    /// one starts. Safe from any thread; a failed write is dropped.
    /// </summary>
    public static class LogFile
    {
        public const long MaxBytes = 1 << 20;
        static readonly object Gate = new object();

        public static string AppLog => Path.Combine(Paths.Data, "app.log");

        /// <summary>One line, stamped with the time.</summary>
        public static void Append(string path, string text, long maxBytes = MaxBytes)
        {
            try
            {
                lock (Gate)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    var file = new FileInfo(path);
                    if (file.Exists && file.Length >= maxBytes)
                    {
                        string previous = PreviousPath(path);
                        File.Delete(previous);
                        File.Move(path, previous);
                    }
                    File.AppendAllText(path, DateTime.Now.ToString("O") + " " + text + Environment.NewLine);
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        public static string PreviousPath(string path) => Path.Combine(Path.GetDirectoryName(path), Path.GetFileNameWithoutExtension(path) + ".previous" + Path.GetExtension(path));
    }
}
