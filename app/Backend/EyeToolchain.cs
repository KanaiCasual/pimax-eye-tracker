// Eye tracking: the training tools, downloaded on request into DreamAirEye\eye\toolchain (design §3.3): Python 3.12 installed
// into that folder, a venv, NumPy, OpenCV, ONNX, ONNX Runtime and PyTorch (the CUDA 12.8 build for NVIDIA graphics cards,
// else the CPU build), what the app's trainer (tools\dae_eye) needs. Nothing of it ships with the app; the app's
// self-test (dae_eye.selftest) checks it.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace DreamAirEye.Backend
{
    /// <summary>What the verification found (<see cref="EyeToolchain.Parse"/>).</summary>
    public sealed class EyeToolchainCheck
    {
        /// <summary>Null when PyTorch could not be imported.</summary>
        public string Torch;
        public bool Cuda;
        public string Gpu = "";
        public bool NvidiaCard;
        /// <summary>The self-test printed PASS (true) or FAIL (false); null when it did not run or printed neither.</summary>
        public bool? SelfTest;
        public string SelfTestLine = "";
        public bool Ready => Torch != null && SelfTest == true;
    }

    public sealed class EyeToolchain
    {
        public const string PythonVersion = "3.12.10";
        public const string CudaIndex = "https://download.pytorch.org/whl/cu128", CpuIndex = "https://download.pytorch.org/whl/cpu";
        /// <summary>The training tools' Python instead of the downloaded one (tests use Dream Air Eye Tracking's own venv).</summary>
        public const string OverrideVariable = "DAE_EYE_TOOLCHAIN_PYTHON";
        /// <summary>What dae_eye imports besides PyTorch (which comes from <see cref="CudaIndex"/> or <see cref="CpuIndex"/>).</summary>
        public static readonly string[] Packages = { "numpy", "opencv-python-headless", "onnx", "onnxruntime" };
        const long NeedBytes = 8L << 30;

        public const string SizeWarning =
            "The app downloads Python, PyTorch and a few libraries into PimaxEyeTracker\\eye\\toolchain. With an NVIDIA graphics card that is " +
            "about 3 GB to download and 5–6 GB on disk; without one, PyTorch's processor-only build is much smaller but trains far slower. " +
            "It takes 10–20 minutes. Continue?";

        public readonly string Root, ToolsDir;
        readonly string pythonOverride;

        /// <param name="root">DreamAirEye\eye\toolchain.</param>
        /// <param name="toolsDir">The folder holding the app's trainer, the dae_eye package (tools).</param>
        public EyeToolchain(string root, string toolsDir, string pythonOverride = null)
        {
            Root = root; ToolsDir = toolsDir;
            this.pythonOverride = pythonOverride ?? Environment.GetEnvironmentVariable(OverrideVariable);
            if (string.IsNullOrWhiteSpace(this.pythonOverride)) this.pythonOverride = null;
        }

        public string BaseDir => Path.Combine(Root, "python");
        public string VenvDir => Path.Combine(Root, "venv");
        public string LogPath => Path.Combine(Root, "install_log.txt");
        string StatePath => Path.Combine(Root, "toolchain.json");
        public bool Overridden => pythonOverride != null;

        /// <summary>The Python that runs training: the override, else the venv's.</summary>
        public string Python => pythonOverride ?? Path.Combine(VenvDir, "Scripts", "python.exe");

        public bool Installed => File.Exists(Python);

        /// <summary>The last verification, when it passed (toolchain.json); the override counts as verified once it exists.</summary>
        public EyeToolchainCheck Verified
        {
            get
            {
                if (!Installed) return null;
                if (Overridden) return new EyeToolchainCheck { Torch = "?", SelfTest = true };
                try
                {
                    if (!File.Exists(StatePath)) return null;
                    var d = new JavaScriptSerializer().DeserializeObject(File.ReadAllText(StatePath, Encoding.UTF8)) as Dictionary<string, object>;
                    if (d == null || !(d.TryGetValue("ready", out var r) && r is bool b && b)) return null;
                    return new EyeToolchainCheck
                    {
                        Torch = d.TryGetValue("torch", out var t) ? t as string : null, Cuda = d.TryGetValue("cuda", out var c) && c is bool cb && cb,
                        Gpu = d.TryGetValue("gpu", out var g) ? g as string ?? "" : "", NvidiaCard = d.TryGetValue("nvidia", out var n) && n is bool nb && nb, SelfTest = true,
                    };
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ArgumentException || e is InvalidOperationException) { return null; }
            }
        }

        public bool Ready => Verified != null;

        // ------------------------------------------------------------ wording

        /// <summary>The tools' state for the panel.</summary>
        public string StatusText
        {
            get
            {
                var v = Verified;
                if (v != null) return Overridden ? "Using the Python at " + Python + " (" + OverrideVariable + ")." : Describe(v);
                if (Installed) return "Downloaded but not checked yet. Get training tools again to finish.";
                return "Not downloaded. Training needs about 5–6 GB of tools (PyTorch), downloaded once.";
            }
        }

        /// <summary>What a verification means for the user.</summary>
        public static string Describe(EyeToolchainCheck c)
        {
            if (c.Torch == null) return "PyTorch did not load in the training tools. Get training tools again.";
            if (c.SelfTest == false) return "The training self-test failed" + (c.SelfTestLine.Length > 0 ? ": " + c.SelfTestLine.TrimEnd('.') : "") + ". The details are in install_log.txt in the toolchain folder.";
            if (c.SelfTest == null) return "The training self-test did not finish. The details are in install_log.txt in the toolchain folder.";
            if (c.Cuda) return "Ready: PyTorch " + c.Torch + " on the " + (c.Gpu.Length > 0 ? c.Gpu : "NVIDIA graphics card") + ". The training self-test passed.";
            if (c.NvidiaCard) return "Ready, but PyTorch " + c.Torch + " does not see your NVIDIA graphics card, so training runs on the processor and is much slower. Update the NVIDIA driver, then get training tools again.";
            return "Ready: PyTorch " + c.Torch + " on the processor (no NVIDIA graphics card found). Training is much slower than on an NVIDIA card. The training self-test passed.";
        }

        /// <summary>
        /// Reads the check script's line (<c>TORCH version|0 or 1|GPU name</c>) and the self-test's output (its last PASS or FAIL
        /// line).
        /// </summary>
        public static EyeToolchainCheck Parse(string checkOutput, string selfTestOutput, bool nvidiaCard)
        {
            var c = new EyeToolchainCheck { NvidiaCard = nvidiaCard };
            foreach (var raw in (checkOutput ?? "").Split('\n'))
            {
                string line = raw.Trim();
                if (!line.StartsWith("TORCH ", StringComparison.Ordinal)) continue;
                var parts = line.Substring(6).Split('|');
                c.Torch = parts[0].Trim();
                c.Cuda = parts.Length > 1 && parts[1].Trim() == "1";
                c.Gpu = parts.Length > 2 ? parts[2].Trim() : "";
            }
            foreach (var raw in (selfTestOutput ?? "").Split('\n'))
            {
                string line = raw.Trim();
                if (line == "PASS") { c.SelfTest = true; c.SelfTestLine = ""; }
                else if (line.StartsWith("FAIL", StringComparison.Ordinal)) { c.SelfTest = false; c.SelfTestLine = line.Substring(4).TrimStart(':', ' '); }
            }
            if (c.SelfTest == false && c.SelfTestLine.Length == 0) c.SelfTestLine = "no reason given";
            return c;
        }

        public const string CheckScript = "import torch, onnx, cv2, numpy; c = torch.cuda.is_available(); " +
            "print('TORCH ' + torch.__version__ + '|' + ('1' if c else '0') + '|' + (torch.cuda.get_device_name(0) if c else ''))";

        // ------------------------------------------------------------ install

        /// <summary>An NVIDIA graphics card in Windows' list of display adapters.</summary>
        public static bool HasNvidiaCard()
        {
            try
            {
                using (var s = new ManagementObjectSearcher("SELECT Name FROM Win32_VideoController"))
                using (var list = s.Get())
                    foreach (ManagementObject o in list)
                        using (o) if ((o["Name"] as string ?? "").IndexOf("NVIDIA", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
            catch (Exception) { }
            return false;
        }

        /// <summary>
        /// Downloads and checks everything (several minutes). <paramref name="progress"/> gets one line per stage and pip's own
        /// lines; everything also goes to install_log.txt. Returns what to tell the user.
        /// </summary>
        public async Task<string> InstallAsync(IProgress<string> progress, CancellationToken ct)
        {
            Directory.CreateDirectory(Root);
            using (var log = new StreamWriter(LogPath, append: true, encoding: new UTF8Encoding(false)) { AutoFlush = true })
            {
                void Say(string s) { lock (log) log.WriteLine(DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + " " + s); progress?.Report(s); }
                void Show(string s) => progress?.Report(s); // a tool's own line: Run logs it already
                try
                {
                    if (Overridden) return await VerifyAsync(Say, Show, log, ct);
                    var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(Root)));
                    if (!Installed && drive.AvailableFreeSpace < NeedBytes)
                        return "Not enough disk space: the training tools need about 8 GB free on " + drive.Name + " (" + (drive.AvailableFreeSpace / (1L << 30)) + " GB free).";

                    string basePy = BasePython();
                    if (basePy == null && !Installed)
                    {
                        Say("Downloading Python " + PythonVersion + "…");
                        string installer = Path.Combine(Root, "python-" + PythonVersion + "-amd64.exe");
                        await Download("https://www.python.org/ftp/python/" + PythonVersion + "/python-" + PythonVersion + "-amd64.exe", installer, ct);
                        Say("Installing Python into " + BaseDir + "…");
                        await Run(installer, "/quiet InstallAllUsers=0 TargetDir=\"" + BaseDir + "\" Include_launcher=0 Include_test=0 Include_doc=0 Shortcuts=0 AssociateFiles=0 PrependPath=0 Include_tcltk=0",
                            Root, log, null, ct, TimeSpan.FromMinutes(10));
                        try { File.Delete(installer); } catch (Exception) { }
                        basePy = BasePython();
                        if (basePy == null) return "Python " + PythonVersion + " could not be installed. The details are in " + LogPath + ".";
                    }
                    if (!Installed)
                    {
                        Say("Making the training environment…");
                        int rc = await Run(basePy, "-m venv \"" + VenvDir + "\"", Root, log, null, ct, TimeSpan.FromMinutes(5));
                        if (rc != 0 || !Installed) return "The Python environment could not be made (exit " + rc + "). The details are in " + LogPath + ".";
                    }
                    Say("Installing NumPy, OpenCV, ONNX and ONNX Runtime…");
                    await Run(Python, "-m pip install --upgrade pip", Root, log, Show, ct, TimeSpan.FromMinutes(10));
                    int prc = await Run(Python, "-m pip install " + string.Join(" ", Packages), Root, log, Show, ct, TimeSpan.FromMinutes(30));
                    if (prc != 0) return "The libraries could not be installed (pip exit " + prc + "). Check the internet connection; the details are in " + LogPath + ".";
                    bool nvidia = HasNvidiaCard();
                    Say(nvidia ? "Installing PyTorch for your NVIDIA graphics card (about 3 GB)…" : "No NVIDIA graphics card found: installing PyTorch for the processor…");
                    int trc = await Run(Python, "-m pip install torch --index-url " + (nvidia ? CudaIndex : CpuIndex), Root, log, Show, ct, TimeSpan.FromMinutes(90));
                    if (trc != 0) return "PyTorch could not be installed (pip exit " + trc + "). Check the internet connection and the free disk space; the details are in " + LogPath + ".";
                    return await VerifyAsync(Say, Show, log, ct, nvidia);
                }
                catch (OperationCanceledException) { Say("Cancelled."); return "Cancelled. What was downloaded so far stays in " + Root + "; Get training tools continues from there."; }
                catch (Exception e) when (e is WebException || e is IOException || e is UnauthorizedAccessException || e is System.ComponentModel.Win32Exception || e is InvalidOperationException)
                {
                    Say("Error: " + e);
                    return "The training tools could not be set up: " + e.Message;
                }
            }
        }

        /// <summary>Runs the check script and the app's self-test (two small synthetic recordings, two training rounds, export, load, timing).</summary>
        async Task<string> VerifyAsync(Action<string> say, Action<string> show, StreamWriter log, CancellationToken ct, bool? nvidia = null)
        {
            say("Checking PyTorch…");
            var check = new StringBuilder();
            var self = new StringBuilder();
            await Run(Python, "-c \"" + CheckScript + "\"", ToolsDir, log, l => { lock (check) check.AppendLine(l); }, ct, TimeSpan.FromMinutes(5));
            say("Running the training self-test (about a minute)…");
            await Run(Python, "-m dae_eye.selftest", ToolsDir, log, l => { lock (self) self.AppendLine(l); show(l); }, ct, TimeSpan.FromMinutes(20));
            var c = Parse(check.ToString(), self.ToString(), nvidia ?? HasNvidiaCard());
            if (!Overridden)
            {
                var state = new Dictionary<string, object> { ["ready"] = c.Ready, ["torch"] = c.Torch, ["cuda"] = c.Cuda, ["gpu"] = c.Gpu, ["nvidia"] = c.NvidiaCard,
                    ["checked"] = DateTime.Now.ToString("s", CultureInfo.InvariantCulture) };
                File.WriteAllText(StatePath, new JavaScriptSerializer().Serialize(state), new UTF8Encoding(false));
            }
            return Describe(c);
        }

        /// <summary>The toolchain's own Python, else a Python 3.12 already installed for this user or all users.</summary>
        string BasePython()
        {
            string own = Path.Combine(BaseDir, "python.exe");
            if (File.Exists(own)) return own;
            foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
                try
                {
                    using (var k = hive.OpenSubKey(@"Software\Python\PythonCore\3.12\InstallPath"))
                    {
                        var exe = k?.GetValue("ExecutablePath") as string ?? (k?.GetValue("") is string dir ? Path.Combine(dir, "python.exe") : null);
                        if (exe != null && File.Exists(exe)) return exe;
                    }
                }
                catch (Exception) { }
            return null;
        }

        static async Task Download(string url, string path, CancellationToken ct)
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            string tmp = path + ".part";
            using (var wc = new WebClient())
            using (ct.Register(wc.CancelAsync))
            {
                try { await wc.DownloadFileTaskAsync(new Uri(url), tmp); }
                catch (WebException e) when (e.Status == WebExceptionStatus.RequestCanceled) { throw new OperationCanceledException(ct); }
            }
            if (File.Exists(path)) File.Delete(path);
            File.Move(tmp, path);
        }

        /// <summary>Environment for the tools' Python: UTF-8, unbuffered, no .pyc files in the app's folders, no pip nagging.</summary>
        public static void PythonEnvironment(ProcessStartInfo psi)
        {
            psi.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";
            psi.EnvironmentVariables["PYTHONUNBUFFERED"] = "1";
            psi.EnvironmentVariables["PYTHONDONTWRITEBYTECODE"] = "1";
            psi.EnvironmentVariables["PIP_DISABLE_PIP_VERSION_CHECK"] = "1";
            psi.EnvironmentVariables.Remove("PYTHONHOME");
            psi.EnvironmentVariables.Remove("PYTHONPATH");
        }

        /// <summary>Runs a process hidden, every output line to the log and <paramref name="line"/>; kills it on cancel or timeout.</summary>
        static async Task<int> Run(string exe, string args, string cwd, StreamWriter log, Action<string> line, CancellationToken ct, TimeSpan timeout)
        {
            var psi = new ProcessStartInfo(exe, args)
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = cwd,
                RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            };
            PythonEnvironment(psi);
            lock (log) log.WriteLine("> " + exe + " " + args);
            using (var p = new Process { StartInfo = psi, EnableRaisingEvents = true })
            {
                var done = new TaskCompletionSource<bool>();
                DataReceivedEventHandler h = (s, e) => { if (e.Data == null) return; lock (log) log.WriteLine(e.Data); line?.Invoke(e.Data); };
                p.OutputDataReceived += h; p.ErrorDataReceived += h;
                p.Exited += (s, e) => done.TrySetResult(true);
                p.Start();
                p.BeginOutputReadLine(); p.BeginErrorReadLine();
                using (ct.Register(() => done.TrySetCanceled()))
                {
                    var finished = await Task.WhenAny(done.Task, Task.Delay(timeout));
                    if (finished != done.Task || done.Task.IsCanceled)
                    {
                        try { p.Kill(); } catch (Exception) { }
                        ct.ThrowIfCancellationRequested();
                        lock (log) log.WriteLine("Timed out after " + timeout.TotalMinutes + " min.");
                        return -1;
                    }
                }
                p.WaitForExit();
                return p.ExitCode;
            }
        }
    }
}
