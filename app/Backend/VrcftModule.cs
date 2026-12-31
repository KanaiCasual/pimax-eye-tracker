// The app's VRCFaceTracking module (eye-vrcft\DreamAirEyeModule, design §10): install or update it into VRCFT's CustomLibs, read its
// status block (contract B), and list the other eye modules VRCFT has. Never deletes or disables another module.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.RegularExpressions;
using DreamAirEye.Vrcft;
using Microsoft.Win32;

namespace DreamAirEye.Backend
{
    public sealed class VrcftInstallResult
    {
        public bool Ok;
        /// <summary>What happened, in the user's terms.</summary>
        public string Message = "";
        /// <summary>A warning shown with the result (VRCFaceTracking running), or "".</summary>
        public string Warning = "";
        public List<FoundModule> OtherEyeModules = new List<FoundModule>();
    }

    public static class VrcftModule
    {
        /// <summary>The prebuilt module zip in the app's private payload.</summary>
        public static string PayloadZip => Path.Combine(Paths.Runtime, DreamAirEyeModuleInfo.PayloadZip);

        /// <summary>%APPDATA%\VRCFaceTracking\CustomLibs (the APPDATA variable first, so tests can redirect it).</summary>
        public static string CustomLibs(string appData = null)
        {
            appData = appData ?? (Environment.GetEnvironmentVariable("APPDATA") is string a && a.Length > 0 ? a : Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
            return Path.Combine(appData, "VRCFaceTracking", "CustomLibs");
        }

        public static string ModuleDir(string customLibs) => Path.Combine(customLibs, DreamAirEyeModuleInfo.ModuleId);

        static readonly Regex VersionField = new Regex("\"Version\"\\s*:\\s*\"([^\"]*)\"");

        /// <summary>The version in the installed module's module.json; null when it is not installed.</summary>
        public static string InstalledVersion(string customLibs)
        {
            try
            {
                string json = Path.Combine(ModuleDir(customLibs), "module.json");
                if (!File.Exists(json) || !File.Exists(Path.Combine(ModuleDir(customLibs), DreamAirEyeModuleInfo.DllFileName))) return null;
                var m = VersionField.Match(File.ReadAllText(json));
                return m.Success ? m.Groups[1].Value : "";
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        /// <summary>VRCFaceTracking's install folder: a running copy's, else the Steam libraries'; null when not found.</summary>
        public static string FindInstall()
        {
            foreach (var p in Process.GetProcessesByName("VRCFaceTracking"))
                using (p)
                    try { string dir = Path.GetDirectoryName(p.MainModule.FileName); if (IsInstall(dir)) return dir; } catch (Exception) { }
            try
            {
                string steam = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string;
                if (string.IsNullOrEmpty(steam)) steam = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam");
                var libs = new List<string> { steam.Replace('/', '\\') };
                string vdf = Path.Combine(steam, "steamapps", "libraryfolders.vdf");
                if (File.Exists(vdf))
                    foreach (Match m in Regex.Matches(File.ReadAllText(vdf), "\"path\"\\s+\"([^\"]+)\"")) libs.Add(m.Groups[1].Value.Replace("\\\\", "\\"));
                foreach (var l in libs)
                {
                    string dir = Path.Combine(l, "steamapps", "common", "VRCFaceTracking");
                    if (IsInstall(dir)) return dir;
                }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is System.Security.SecurityException || e is ArgumentException) { }
            return null;
        }

        /// <summary>The module zip built for an older VRCFaceTracking: "X.zip" becomes "X.&lt;tfm&gt;.zip".</summary>
        public static string LegacyZip(string zip, string tfm) => Path.Combine(Path.GetDirectoryName(zip) ?? "", Path.GetFileNameWithoutExtension(zip) + "." + tfm + ".zip");

        static bool IsInstall(string dir) => !string.IsNullOrEmpty(dir) && File.Exists(Path.Combine(dir, "VRCFaceTracking.Core.dll"));

        /// <summary>
        /// VRCFaceTracking's target framework ("net10.0"), as build-module.ps1 reads it: runtimeconfig.json's "tfm", else the
        /// ".NETCoreApp,Version=vX.Y" in deps.json or the core DLL. Null when none of them says.
        /// </summary>
        public static string ReadTfm(string installDir)
        {
            if (string.IsNullOrEmpty(installDir)) return null;
            try
            {
                string rc = Path.Combine(installDir, "VRCFaceTracking.runtimeconfig.json");
                if (File.Exists(rc))
                {
                    var m = Regex.Match(File.ReadAllText(rc), "\"tfm\"\\s*:\\s*\"([^\"]+)\"");
                    if (m.Success) return m.Groups[1].Value;
                }
                foreach (var f in new[] { "VRCFaceTracking.deps.json", "VRCFaceTracking.Core.dll" })
                {
                    string path = Path.Combine(installDir, f);
                    if (!File.Exists(path)) continue;
                    var m = Regex.Match(System.Text.Encoding.ASCII.GetString(File.ReadAllBytes(path)), "\\.NETCoreApp,Version=v(\\d+)\\.(\\d+)");
                    if (m.Success) return "net" + m.Groups[1].Value + "." + m.Groups[2].Value;
                }
            }
            catch (IOException) { } catch (UnauthorizedAccessException) { }
            return null;
        }

        public static bool VrcftRunning() => Processes.Running("VRCFaceTracking", "VRCFaceTracking.ModuleProcess");

        /// <summary>
        /// Installs or updates the module: refuses when VRCFaceTracking is not found or its .NET version differs from the shipped
        /// build's (<paramref name="shippedTfm"/>), warns when it runs, and unpacks module.json and the DLL into
        /// CustomLibs\&lt;ModuleId&gt;\. Other modules are only listed.
        /// </summary>
        public static VrcftInstallResult Install(string zip, string customLibs, string vrcftDir, bool vrcftRunning, string shippedTfm = DreamAirEyeModuleInfo.Tfm)
        {
            var r = new VrcftInstallResult();
            if (!File.Exists(zip)) { r.Message = "The module is missing from the app's files (" + zip + "). Build or reinstall the app, then try again."; return r; }
            if (string.IsNullOrEmpty(vrcftDir)) { r.Message = "VRCFaceTracking was not found, so its .NET version cannot be checked. Install it from Steam, or start it once, then try again."; return r; }
            string tfm = ReadTfm(vrcftDir);
            if (tfm == null) { r.Message = "Could not read VRCFaceTracking's .NET version in " + vrcftDir + ". Not installed."; return r; }
            if (!string.Equals(tfm, shippedTfm, StringComparison.OrdinalIgnoreCase))
            {
                string legacy = DreamAirEyeModuleInfo.LegacyTfms.FirstOrDefault(t => string.Equals(t, tfm, StringComparison.OrdinalIgnoreCase));
                string legacyZip = legacy == null ? null : LegacyZip(zip, legacy);
                if (legacyZip == null || !File.Exists(legacyZip))
                {
                    r.Message = "Not installed: VRCFaceTracking (read in " + vrcftDir + ") runs on " + tfm + ", and the app's module is built for " + shippedTfm
                        + (DreamAirEyeModuleInfo.LegacyTfms.Length > 0 ? " and " + string.Join(", ", DreamAirEyeModuleInfo.LegacyTfms) : "")
                        + ". It would not load. An app update with a module for " + tfm + " is needed.";
                    return r;
                }
                zip = legacyZip;
            }
            if (vrcftRunning) r.Warning = "VRCFaceTracking is running. Restart it to load the module.";
            string target = ModuleDir(customLibs);
            try
            {
                using (var archive = ZipFile.OpenRead(zip))
                {
                    var files = archive.Entries.Where(e => e.Name.Length > 0).ToList();
                    // Flat zip only: module.json and the DLL, no folders (nothing can land outside the module's folder).
                    if (files.Any(e => e.FullName != e.Name) || files.All(e => e.Name != "module.json") || files.All(e => !e.Name.Equals(DreamAirEyeModuleInfo.DllFileName, StringComparison.OrdinalIgnoreCase)))
                    { r.Message = "The module zip in the app's files is damaged. Reinstall the app, then try again."; return r; }
                    Directory.CreateDirectory(target);
                    foreach (var e in files)
                    {
                        string path = Path.Combine(target, e.Name), tmp = path + ".new";
                        e.ExtractToFile(tmp, true);
                        if (File.Exists(path)) File.Replace(tmp, path, null); else File.Move(tmp, path);
                    }
                }
            }
            catch (IOException e)
            {
                r.Message = vrcftRunning ? "VRCFaceTracking has the module open. Close VRCFaceTracking, then install again." : "Could not write to " + target + ": " + e.Message;
                return r;
            }
            catch (UnauthorizedAccessException e) { r.Message = "Could not write to " + target + ": " + e.Message; return r; }
            catch (InvalidDataException) { r.Message = "The module zip in the app's files is damaged. Reinstall the app, then try again."; return r; }
            r.Ok = true;
            r.Message = "Pimax Eye Tracker " + DreamAirEyeModuleInfo.Version + " is installed in VRCFaceTracking." + (vrcftRunning ? "" : " It loads the next time VRCFaceTracking starts.");
            r.OtherEyeModules = ConflictScan.Installed(customLibs).Where(m => m.Kind != ModuleConflicts.None).ToList();
            return r;
        }

        /// <summary>Other eye modules: those VRCFT runs, then those installed in <paramref name="customLibs"/>.</summary>
        public static List<FoundModule> OtherEyeModules(string customLibs) => ConflictScan.EyeModules(customLibs);

        /// <summary>What to do about another eye module. The app never removes it itself.</summary>
        public static string Advice(FoundModule m)
        {
            string where = m.Running ? "running in VRCFaceTracking" : "installed";
            switch (m.Kind)
            {
                case ModuleConflicts.EyeTrackVR: return m.Name + " (" + where + "): EyeTrackVR. Remove it in VRCFaceTracking if you do not use EyeTrackVR.";
                case ModuleConflicts.DreamAir: return m.Name + " (" + where + "): Dream Air Eye Tracking's module claims eyes and mouth; remove it from CustomLibs to use this app's.";
                case ModuleConflicts.BaballoniaEyes: return m.Name + " (" + where + "): Baballonia also claims the eyes; VRCFaceTracking gives them to whichever module answers first.";
                default: return m.Name + " (" + where + "): another eye module. Only one module can supply eyes; remove the one you do not use in VRCFaceTracking.";
            }
        }

        // ------------------------------------------------------------ Baballonia mouth only (the user's own action)

        static readonly Regex EyeSupportedTrue = new Regex("(\"IsEyeSupported\"\\s*:\\s*)true", RegexOptions.IgnoreCase);

        /// <summary>
        /// Baballonia's BabbleConfig.json when it is installed in <paramref name="customLibs"/> and set to take the eyes
        /// ("IsEyeSupported": true); null otherwise. Drives the Eye page's "Make Baballonia mouth only" button.
        /// </summary>
        public static string BabbleConfigClaimingEyes(string customLibs)
        {
            foreach (var m in ConflictScan.Installed(customLibs))
            {
                if (ConflictScan.Classify(m.Name, m.DllPath) != ModuleConflicts.BaballoniaEyes) continue;
                string dir = Path.GetDirectoryName(m.DllPath);
                if (ConflictScan.BabbleClaimsEyes(dir) == true) return Path.Combine(dir, ConflictScan.BabbleConfigFile);
            }
            return null;
        }

        /// <summary>
        /// Sets "IsEyeSupported" to false in Baballonia's BabbleConfig.json so Baballonia supplies the mouth only and leaves the
        /// eyes to the app's module. Only on the user's request; refused while VRCFaceTracking runs (Baballonia holds its settings
        /// then). Saves the old file as BabbleConfig.json.bak and changes nothing else in it (other keys, spacing, encoding).
        /// </summary>
        public static VrcftInstallResult MakeBabbleMouthOnly(string customLibs, bool vrcftRunning)
        {
            var r = new VrcftInstallResult();
            if (vrcftRunning) { r.Message = "Close VRCFaceTracking first: Baballonia keeps its settings while it runs. Nothing was changed."; return r; }
            string path = BabbleConfigClaimingEyes(customLibs);
            if (path == null)
            {
                bool installed = ConflictScan.Installed(customLibs).Any(m => ConflictScan.Classify(m.Name, m.DllPath) == ModuleConflicts.BaballoniaEyes);
                r.Ok = installed;
                r.Message = installed ? "Baballonia already supplies the mouth only; nothing to change." : "Baballonia's module was not found in VRCFaceTracking. Nothing was changed.";
                return r;
            }
            string tmp = path + ".new";
            try
            {
                byte[] bytes = File.ReadAllBytes(path);
                bool bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
                var utf8 = new System.Text.UTF8Encoding(bom);
                string text = utf8.GetString(bytes, bom ? 3 : 0, bytes.Length - (bom ? 3 : 0));
                string edited = EyeSupportedTrue.Replace(text, "${1}false", 1);
                File.Copy(path, path + ".bak", true);
                var outBytes = utf8.GetPreamble().Concat(utf8.GetBytes(edited)).ToArray();
                File.WriteAllBytes(tmp, outBytes);
                File.Replace(tmp, path, null);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                try { File.Delete(tmp); } catch (Exception) { }
                r.Message = "Could not change " + path + ": " + e.Message;
                return r;
            }
            r.Ok = true;
            r.Message = "Baballonia now supplies the mouth only (" + path + "; the old file is saved beside it as " + ConflictScan.BabbleConfigFile + ".bak). Start VRCFaceTracking: the eyes go to this app's module.";
            return r;
        }

        /// <summary>The module's state from its status block (null: no block) for the Eye page: a short title and a sentence.</summary>
        public static (string Title, string Detail) StatusText(ModuleStatus s, ulong nowMs, string installedVersion)
        {
            if (s == null || !ModuleStatusLayout.IsAlive(s, nowMs))
            {
                if (s != null) return ("Stale", "VRCFaceTracking's module stopped reporting. VRCFaceTracking was closed or is stuck.");
                if (installedVersion == null) return ("Not installed", "Install it to send the app's eye tracking to VRCFaceTracking.");
                return ("Not running", "Installed (" + installedVersion + "). It starts with VRCFaceTracking.");
            }
            string version = s.Version != DreamAirEyeModuleInfo.Version ? " Module " + s.Version + "; the app ships " + DreamAirEyeModuleInfo.Version + ": update it." : "";
            switch (s.State)
            {
                case ModuleState.Receiving: return ("Connected", "VRCFaceTracking receives the app's eye tracking." + version);
                case ModuleState.WaitingForApp: return ("Waiting", "VRCFaceTracking's module waits for the app's engine to run." + version);
                case ModuleState.EyeSlotTaken:
                    return ("Conflict", "Another eye module holds VRCFaceTracking's eye slot" + (s.Conflicts != ModuleConflicts.None ? " (" + Names(s.Conflicts) + ")" : "") + ". Remove it in VRCFaceTracking, then restart VRCFaceTracking." + version);
                case ModuleState.Stale: return ("Stale", "VRCFaceTracking's module is connected, but the eye data stopped." + version);
                default: return ("Starting", "VRCFaceTracking is starting the module." + version);
            }
        }

        static string Names(ModuleConflicts c)
        {
            var n = new List<string>();
            if ((c & ModuleConflicts.EyeTrackVR) != 0) n.Add("EyeTrackVR");
            if ((c & ModuleConflicts.DreamAir) != 0) n.Add("Dream Air");
            if ((c & ModuleConflicts.BaballoniaEyes) != 0) n.Add("Baballonia");
            if ((c & ModuleConflicts.Other) != 0) n.Add("another module");
            return string.Join(", ", n);
        }
    }
}
