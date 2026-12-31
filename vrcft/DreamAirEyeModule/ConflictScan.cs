// The app's VRCFaceTracking module: finds other eye-tracking modules VRCFT has loaded or installed, so the module and
// The app can warn about them. It only reads process command lines and module.json files; it never deletes, disables
// or changes another module. Pure .NET: compiled into the module (net10.0) and linked into the app's tests (net48).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace DreamAirEye.Vrcft
{
    public sealed class FoundModule
    {
        public string Name;     // module.json ModuleName, else the DLL's file name
        public string DllPath;
        public bool Running;    // a VRCFaceTracking.ModuleProcess has it loaded
        public ModuleConflicts Kind;
        public override string ToString() => Name + (Running ? " (running)" : " (installed)");
    }

    public static class ConflictScan
    {
        const string SandboxProcess = "VRCFaceTracking.ModuleProcess";
        static readonly Regex ModulePathArg = new Regex("--module-path\\s+(?:\"([^\"]+)\"|(\\S+))", RegexOptions.IgnoreCase);
        static readonly Regex ModuleNameField = new Regex("\"ModuleName\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"");
        static readonly Regex DllField = new Regex("\"DllFileName\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"");
        static readonly Regex EyeSupportedField = new Regex("\"IsEyeSupported\"\\s*:\\s*(true|false)", RegexOptions.IgnoreCase);

        /// <summary>Baballonia's settings file, beside its DLL in its CustomLibs folder.</summary>
        public const string BabbleConfigFile = "BabbleConfig.json";

        /// <summary>
        /// Whether Baballonia's module in <paramref name="moduleDir"/> takes the eyes when VRCFT offers them: its BabbleConfig.json
        /// "IsEyeSupported" (a missing key reads as false, as Baballonia's Config does). Null when there is no readable file.
        /// </summary>
        public static bool? BabbleClaimsEyes(string moduleDir)
        {
            try
            {
                string path = Path.Combine(moduleDir ?? "", BabbleConfigFile);
                if (!File.Exists(path)) return null;
                var m = EyeSupportedField.Match(File.ReadAllText(path));
                return m.Success && m.Groups[1].Value.Equals("true", StringComparison.OrdinalIgnoreCase);
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (ArgumentException) { return null; }
        }

        // Baballonia set to mouth only is not an eye module.
        static ModuleConflicts Refine(ModuleConflicts kind, string dllPath)
        {
            if (kind != ModuleConflicts.BaballoniaEyes || string.IsNullOrEmpty(dllPath)) return kind;
            string dir;
            try { dir = Path.GetDirectoryName(dllPath); } catch (ArgumentException) { return kind; }
            return BabbleClaimsEyes(dir) == false ? ModuleConflicts.None : kind;
        }

        /// <summary>
        /// Which kind of eye module a name or DLL path is. The app's own module is never a conflict. Names are matched
        /// case-insensitively: SRanibro; EyeTrackVR/ETVR; DreamAir (the original's Dream Air module); Baballonia (it can
        /// supply eyes); anything else with "eye" in its name is Other. Mouth-only modules (Babble) are not conflicts.
        /// By name only; the scans below also drop Baballonia when its BabbleConfig.json turns its eyes off.
        /// </summary>
        public static ModuleConflicts Classify(string name, string dllPath)
        {
            string file = string.IsNullOrEmpty(dllPath) ? "" : Path.GetFileName(dllPath);
            string all = ((name ?? "") + " " + file).ToLowerInvariant();
            string dir = string.IsNullOrEmpty(dllPath) ? "" : (Path.GetDirectoryName(dllPath) ?? "");
            if (file.Equals(DreamAirEyeModuleInfo.DllFileName, StringComparison.OrdinalIgnoreCase)
                || dir.EndsWith(DreamAirEyeModuleInfo.ModuleId, StringComparison.OrdinalIgnoreCase)
                || (name ?? "").Equals(DreamAirEyeModuleInfo.Name, StringComparison.OrdinalIgnoreCase)) return ModuleConflicts.None;
            if (all.Contains("sranibro")) return ModuleConflicts.SRanibro;
            if (all.Contains("eyetrackvr") || Regex.IsMatch(all, "\\betvr\\b")) return ModuleConflicts.EyeTrackVR;
            if (all.Contains("dreamair") || all.Contains("dream air")) return ModuleConflicts.DreamAir;
            if (all.Contains("baballonia")) return ModuleConflicts.BaballoniaEyes;
            if (all.Contains("eye")) return ModuleConflicts.Other;
            return ModuleConflicts.None;
        }

        /// <summary>Modules in VRCFT's sandbox processes, from each process's --module-path. Ours excluded only by Classify.</summary>
        public static List<FoundModule> Running()
        {
            var list = new List<FoundModule>();
            foreach (var p in Process.GetProcessesByName(SandboxProcess))
            {
                using (p)
                {
                    string cmd = CommandLine(p.Id);
                    var m = cmd == null ? null : ModulePathArg.Match(cmd);
                    if (m == null || !m.Success) continue;
                    string dll = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
                    list.Add(Describe(dll, true));
                }
            }
            return list;
        }

        /// <summary>Modules installed in VRCFT's CustomLibs (subfolders with module.json, and loose DLLs in its root).</summary>
        public static List<FoundModule> Installed(string customLibs = null)
        {
            customLibs = customLibs ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VRCFaceTracking", "CustomLibs");
            var list = new List<FoundModule>();
            if (!Directory.Exists(customLibs)) return list;
            try
            {
                foreach (var dll in Directory.GetFiles(customLibs, "*.dll")) list.Add(Describe(dll, false));
                foreach (var dir in Directory.GetDirectories(customLibs))
                {
                    string json = Path.Combine(dir, "module.json");
                    if (!File.Exists(json)) continue;
                    string text = File.ReadAllText(json);
                    var dm = DllField.Match(text);
                    string dll = Path.Combine(dir, dm.Success ? Regex.Unescape(dm.Groups[1].Value) : "");
                    var nm = ModuleNameField.Match(text);
                    var f = new FoundModule { Name = nm.Success ? Regex.Unescape(nm.Groups[1].Value) : Path.GetFileName(dir), DllPath = dll };
                    f.Kind = Refine(Classify(f.Name, dll), dll);
                    list.Add(f);
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return list;
        }

        /// <summary>Other eye modules: running ones first, then installed-but-not-running ones (by DLL path).</summary>
        public static List<FoundModule> EyeModules(string customLibs = null)
        {
            var running = Running();
            var all = running.Where(m => m.Kind != ModuleConflicts.None).ToList();
            foreach (var m in Installed(customLibs))
                if (m.Kind != ModuleConflicts.None && !running.Any(r => string.Equals(Full(r.DllPath), Full(m.DllPath), StringComparison.OrdinalIgnoreCase)))
                    all.Add(m);
            return all;
        }

        public static ModuleConflicts Bits(IEnumerable<FoundModule> modules, bool runningOnly = true)
        {
            var b = ModuleConflicts.None;
            foreach (var m in modules) if (m.Running || !runningOnly) b |= m.Kind;
            return b;
        }

        static FoundModule Describe(string dll, bool running)
        {
            string name = Path.GetFileNameWithoutExtension(dll);
            try
            {
                string json = Path.Combine(Path.GetDirectoryName(dll) ?? "", "module.json");
                if (File.Exists(json))
                {
                    var nm = ModuleNameField.Match(File.ReadAllText(json));
                    if (nm.Success) name = Regex.Unescape(nm.Groups[1].Value);
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (ArgumentException) { }
            return new FoundModule { Name = name, DllPath = dll, Running = running, Kind = Refine(Classify(name, dll), dll) };
        }

        static string Full(string p) { try { return Path.GetFullPath(p); } catch (Exception) { return p ?? ""; } }

        /// <summary>Another process's command line via NtQueryInformationProcess(ProcessCommandLineInformation); null if unavailable.</summary>
        public static string CommandLine(int pid)
        {
            IntPtr h = OpenProcess(0x1000 /*PROCESS_QUERY_LIMITED_INFORMATION*/, false, pid);
            if (h == IntPtr.Zero) return null;
            IntPtr buf = IntPtr.Zero;
            try
            {
                int len = 0;
                NtQueryInformationProcess(h, 60, IntPtr.Zero, 0, out len);
                if (len <= 0 || len > 1 << 20) return null;
                buf = Marshal.AllocHGlobal(len);
                if (NtQueryInformationProcess(h, 60, buf, len, out len) != 0) return null;
                int bytes = (ushort)Marshal.ReadInt16(buf);                  // UNICODE_STRING.Length
                IntPtr text = Marshal.ReadIntPtr(buf, IntPtr.Size);           // UNICODE_STRING.Buffer (after 2×u16 + padding)
                return text == IntPtr.Zero ? null : Marshal.PtrToStringUni(text, bytes / 2);
            }
            finally
            {
                if (buf != IntPtr.Zero) Marshal.FreeHGlobal(buf);
                CloseHandle(h);
            }
        }

        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
        [DllImport("ntdll.dll")] static extern int NtQueryInformationProcess(IntPtr process, int infoClass, IntPtr info, int length, out int returnLength);
    }
}
