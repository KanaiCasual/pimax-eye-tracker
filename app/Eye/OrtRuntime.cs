using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace DreamAirEye.Eye
{
    /// <summary>
    /// Makes ONNX Runtime (1.24.4, CPU and DirectML providers) loadable in the single-EXE app. The managed API, its
    /// netstandard helpers and the native DLLs come from the embedded EyeRuntime.zip (built by DreamAirEye.csproj),
    /// extracted on first use into DreamAirEye\eye\runtime\&lt;zip hash&gt;\ (never into Runtime-&lt;version&gt;, which
    /// Payload.Prepare prunes to the payload's files). Call <see cref="Ensure"/> before any code that touches an ORT type
    /// is compiled: the managed assemblies are found through AppDomain.AssemblyResolve, onnxruntime.dll by preloading it.
    /// </summary>
    public static class OrtRuntime
    {
        public const string ResourceName = "EyeRuntime.zip";
        static readonly object gate = new object();
        static string folder;
        static bool directMlLoaded;
        static string directMlError;

        /// <summary>The folder ORT was loaded from; null before <see cref="Ensure"/>.</summary>
        public static string Folder => folder;

        public static string DefaultRoot => Path.Combine(DreamAirEye.Backend.Paths.Data, "eye", "runtime");

        /// <summary>Extracts (once per zip content) and hooks up the runtime. Idempotent; the first root wins for the process.</summary>
        public static string Ensure(string root = null)
        {
            lock (gate)
            {
                if (folder != null) return folder;
                root = root ?? DefaultRoot;
                byte[] zip;
                using (var input = typeof(OrtRuntime).Assembly.GetManifestResourceStream(ResourceName))
                {
                    if (input == null) throw new InvalidOperationException("The eye tracking runtime (" + ResourceName + ") is not embedded in this build.");
                    using (var memory = new MemoryStream()) { input.CopyTo(memory); zip = memory.ToArray(); }
                }
                string hash;
                using (var sha = SHA256.Create()) hash = BitConverter.ToString(sha.ComputeHash(zip)).Replace("-", "").Substring(0, 16).ToLowerInvariant();
                string dir = Path.Combine(root, hash), done = Path.Combine(dir, ".complete");
                if (!File.Exists(done))
                {
                    Directory.CreateDirectory(dir);
                    using (var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read))
                        foreach (var entry in archive.Entries)
                        {
                            if (entry.FullName.EndsWith("/") || entry.FullName.EndsWith("\\")) continue;
                            string name = Path.GetFileName(entry.FullName.Replace('\\', '/').Split('/').Last());
                            string path = Path.Combine(dir, name), temporary = path + ".new";
                            using (var src = entry.Open()) using (var dst = File.Create(temporary)) src.CopyTo(dst);
                            if (File.Exists(path)) File.Delete(path);
                            File.Move(temporary, path);
                        }
                    File.WriteAllText(done, hash);
                }
                // Older extractions (another app version) go when nothing holds them any more.
                foreach (var other in Directory.GetDirectories(root).Where(d => !string.Equals(Path.GetFileName(d), hash, StringComparison.OrdinalIgnoreCase)))
                    try { Directory.Delete(other, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }

                AppDomain.CurrentDomain.AssemblyResolve += Resolve;
                folder = dir;
                if (LoadLibraryExW(Path.Combine(dir, "onnxruntime.dll"), IntPtr.Zero, LoadWithAlteredSearchPath) == IntPtr.Zero)
                {
                    int error = Marshal.GetLastWin32Error();
                    AppDomain.CurrentDomain.AssemblyResolve -= Resolve;
                    folder = null;
                    throw new DllNotFoundException("onnxruntime.dll could not be loaded from " + dir + " (Windows error " + error + ").");
                }
                return folder;
            }
        }

        /// <summary>
        /// Loads DirectML.dll from the runtime folder (onnxruntime.dll finds it by name when the DirectML provider starts;
        /// System32 holds an older one). False with <paramref name="error"/> when it cannot be loaded.
        /// </summary>
        public static bool LoadDirectMl(out string error)
        {
            lock (gate)
            {
                if (folder == null) throw new InvalidOperationException("OrtRuntime.Ensure first.");
                if (!directMlLoaded && directMlError == null)
                {
                    if (LoadLibraryExW(Path.Combine(folder, "DirectML.dll"), IntPtr.Zero, LoadWithAlteredSearchPath) != IntPtr.Zero) directMlLoaded = true;
                    else directMlError = "DirectML.dll could not be loaded (Windows error " + Marshal.GetLastWin32Error() + ").";
                }
                error = directMlError;
                return directMlLoaded;
            }
        }

        static readonly HashSet<string> managed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "Microsoft.ML.OnnxRuntime", "System.Memory", "System.Buffers", "System.Numerics.Vectors", "System.Runtime.CompilerServices.Unsafe" };

        static Assembly Resolve(object sender, ResolveEventArgs args)
        {
            string name = new AssemblyName(args.Name).Name;
            if (!managed.Contains(name) || folder == null) return null;
            string path = Path.Combine(folder, name + ".dll");
            return File.Exists(path) ? Assembly.LoadFrom(path) : null;
        }

        const uint LoadWithAlteredSearchPath = 0x00000008;
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr LoadLibraryExW(string path, IntPtr file, uint flags);
    }
}
