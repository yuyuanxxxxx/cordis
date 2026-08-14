// Cordis Desktop — a desktop wrapper around the DeepSeek Harness Web UI.
//
// It embeds the harness web client (http://127.0.0.1:3080 by default) in a
// WebView2 window, starts the `dsh web` server from the local repository
// checkout when it is not already running, and can install a desktop shortcut
// pointing at itself.
//
// Build: see setup.ps1 (Roslyn csc targeting .NET Framework 4.8).

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Microsoft.Win32;

namespace CordisDesktop
{
    internal static class Program
    {
        public const string AppName = "Cordis Desktop";
        public const string AppDescription = "Cordis Desktop — DeepSeek Harness Web UI";
        private const string MutexName = @"Local\CordisDesktop.SingleInstance";
        private const string ActivateEventName = @"Local\CordisDesktop.Activate";

        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        [STAThread]
        private static int Main(string[] args)
        {
            using (var mutex = new Mutex(true, MutexName, out bool ownMutex))
            {
                if (!ownMutex)
                {
                    SignalExistingInstance();
                    return 0;
                }

                using (var activate = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName))
                {
                    if (Array.IndexOf(args, "--create-shortcut") >= 0)
                    {
                        return CreateShortcutOnly();
                    }

                    SetProcessDPIAware();
                    Application.EnableVisualStyles();
                    Application.SetCompatibleTextRenderingDefault(false);
                    Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                    Application.ThreadException += (s, e) => CrashLog(e.Exception);
                    AppDomain.CurrentDomain.UnhandledException += (s, e) => CrashLog(e.ExceptionObject as Exception);

                    Application.Run(new MainForm(activate));
                }
            }
            return 0;
        }

        private static int CreateShortcutOnly()
        {
            string link = ShortcutUtil.DesktopLinkPath();
            if (ShortcutUtil.Create(link, Application.ExecutablePath))
            {
                return 0;
            }
            MessageBox.Show("创建桌面快捷方式失败：" + link, AppName, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }

        private static void SignalExistingInstance()
        {
            try
            {
                using (var evt = EventWaitHandle.OpenExisting(ActivateEventName))
                {
                    evt.Set();
                }
            }
            catch (Exception)
            {
                // No first instance around; nothing to activate.
            }
        }

        private static void CrashLog(Exception ex)
        {
            if (ex == null) return;
            try
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CordisDesktop");
                Directory.CreateDirectory(dir);
                File.AppendAllText(Path.Combine(dir, "crash.log"),
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + ex + Environment.NewLine + Environment.NewLine,
                    Encoding.UTF8);
            }
            catch (Exception)
            {
            }
        }
    }

    /// <summary>Persisted user choices; a small JSON file next to the executable.</summary>
    internal sealed class AppSettings
    {
        public string RepoPath = "";
        public string RuntimePath = "";
        public string DshHome = "";
        public string Host = "127.0.0.1";
        public int Port = 3080;
        public bool StopServerOnExit = true;
        public bool ShortcutPrompted = false;

        private static string SettingsPath
        {
            get { return Path.Combine(Path.GetDirectoryName(Application.ExecutablePath) ?? ".", "settings.json"); }
        }

        public static AppSettings Load()
        {
            try
            {
                string path = SettingsPath;
                if (File.Exists(path))
                {
                    var ser = new JavaScriptSerializer();
                    AppSettings loaded = ser.Deserialize<AppSettings>(File.ReadAllText(path, Encoding.UTF8));
                    if (loaded != null) return loaded;
                }
            }
            catch (Exception)
            {
            }
            return new AppSettings();
        }

        public void Save()
        {
            try
            {
                var ser = new JavaScriptSerializer();
                File.WriteAllText(SettingsPath, ser.Serialize(this), Encoding.UTF8);
            }
            catch (Exception)
            {
            }
        }
    }

    /// <summary>Owns the `dsh web` server process lifecycle and readiness probing.</summary>
    internal sealed class ServerManager
    {
        private readonly object _logLock = new object();
        private readonly StringBuilder _logTail = new StringBuilder();
        private Process _process;

        public bool WeStarted { get; private set; }

        public string LogPath { get; private set; }

        public string LogTailText
        {
            get
            {
                lock (_logLock) return _logTail.ToString();
            }
        }

        public ServerManager()
        {
            LogPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "CordisDesktop", "server.log");
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogPath));
            }
            catch (Exception)
            {
            }
        }

        /// <summary>Repository checkout expected beside the app folder (dist/../../deepseek-harness).</summary>
        public static string DefaultRepoPath()
        {
            string exeDir = Path.GetDirectoryName(Application.ExecutablePath) ?? ".";
            return Path.GetFullPath(Path.Combine(exeDir, "..", "..", "deepseek-harness"));
        }

        public static bool IsValidRepo(string path)
        {
            return !string.IsNullOrEmpty(path)
                && File.Exists(Path.Combine(path, "apps", "cli", "src", "bin.ts"));
        }

        /// <summary>
        /// The bundled dsh installation shipped beside the app (`runtime\`):
        /// an npm-installed `@deepseek-ai/dsh` whose `node_modules` carries the
        /// whole dsh family, so the server runs fully offline. Returns the dsh
        /// bin path, or null when no bundle exists.
        /// </summary>
        public static string ResolveBundledRuntime(string configuredPath)
        {
            string[] candidates;
            if (!string.IsNullOrEmpty(configuredPath))
            {
                candidates = new[] { configuredPath, DefaultRuntimePath() };
            }
            else
            {
                candidates = new[] { DefaultRuntimePath() };
            }
            foreach (string candidate in candidates)
            {
                if (string.IsNullOrEmpty(candidate)) continue;
                string bin = Path.Combine(candidate, "node_modules", "@deepseek-ai", "dsh", "lib", "bin.js");
                if (File.Exists(bin)) return bin;
            }
            return null;
        }

        /// <summary>The bundled runtime folder beside the executable (`runtime\`).</summary>
        public static string DefaultRuntimePath()
        {
            string exeDir = Path.GetDirectoryName(Application.ExecutablePath) ?? ".";
            return Path.Combine(exeDir, "runtime");
        }

        public static string ResolveNode(string runtimeDir)
        {
            // Prefer a portable Node bundled inside the runtime folder.
            if (!string.IsNullOrEmpty(runtimeDir))
            {
                string bundled = Path.Combine(runtimeDir, "node.exe");
                if (File.Exists(bundled)) return bundled;
            }
            return ResolveNode();
        }

        public static string ResolveNode()
        {
            try
            {
                string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
                foreach (string dir in pathEnv.Split(';'))
                {
                    string trimmed = dir.Trim();
                    if (trimmed.Length == 0) continue;
                    string candidate = Path.Combine(trimmed, "node.exe");
                    if (File.Exists(candidate)) return candidate;
                }
            }
            catch (Exception)
            {
            }
            string[] known = new[]
            {
                @"C:\nvm4w\nodejs\node.exe",
                @"C:\Program Files\nodejs\node.exe",
                @"C:\Program Files (x86)\nodejs\node.exe",
            };
            foreach (string candidate in known)
            {
                if (File.Exists(candidate)) return candidate;
            }
            return null;
        }

        public bool IsRunning(string host, int port)
        {
            try
            {
                using (var client = new TcpClient())
                {
                    IAsyncResult ar = client.BeginConnect(host, port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(800)) return false;
                    client.EndConnect(ar);
                    return true;
                }
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// Start the `dsh web` server. Launch source resolution order: the
        /// bundled dsh runtime (`runtime\` beside the app, or the configured
        /// RuntimePath), then the repository checkout (RepoPath). Returns an
        /// error message, or null on success.
        /// </summary>
        public string Start(AppSettings settings)
        {
            string nodeExe;
            string arguments;
            string workingDir;

            string dshBin = ResolveBundledRuntime(settings.RuntimePath);
            if (dshBin != null)
            {
                string runtimeDir = Path.GetDirectoryName(Path.GetDirectoryName(
                    Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(dshBin)))));
                nodeExe = ResolveNode(runtimeDir);
                if (nodeExe == null) return "未找到 Node.js，无法启动服务器。请安装 Node.js 后重试。";
                arguments = "\"" + dshBin + "\" web";
                workingDir = runtimeDir;
            }
            else if (IsValidRepo(settings.RepoPath))
            {
                nodeExe = ResolveNode();
                if (nodeExe == null) return "未找到 Node.js，无法启动服务器。请安装 Node.js 后重试。";
                arguments = "--import tsx/esm apps/cli/src/bin.ts web";
                workingDir = settings.RepoPath;
            }
            else
            {
                return "未找到 dsh 运行时：请在“设置”中指定 deepseek-harness 仓库路径，"
                    + "或将运行时放在应用目录的 runtime\\ 文件夹下。";
            }

            var psi = new ProcessStartInfo(nodeExe)
            {
                Arguments = arguments,
                WorkingDirectory = workingDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            if (!string.IsNullOrEmpty(settings.DshHome))
            {
                // Isolate the server's data home (profiles, settings, credentials,
                // sessions) away from the shared ~/.dsh, so each installation keeps
                // its own data. Environment variables are expanded at launch.
                psi.EnvironmentVariables["DSH_HOME"] = Environment.ExpandEnvironmentVariables(settings.DshHome);
            }
            try
            {
                _process = Process.Start(psi);
                WeStarted = true;
                _process.OutputDataReceived += (s, e) => AppendLog(e.Data);
                _process.ErrorDataReceived += (s, e) => AppendLog(e.Data);
                _process.BeginOutputReadLine();
                _process.BeginErrorReadLine();
                return null;
            }
            catch (Exception ex)
            {
                return "无法启动服务器进程: " + ex.Message;
            }
        }

        /// <summary>
        /// Poll until the web UI answers or the timeout expires. Prefers the URL
        /// the server prints (`dsh web: http://...`), falls back to the
        /// configured host/port. Returns the ready URL, or null on timeout.
        /// </summary>
        public async Task<string> WaitReadyAsync(AppSettings settings, int timeoutMs, CancellationToken ct, Action<string> progress)
        {
            var sw = Stopwatch.StartNew();
            string url = null;
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                ct.ThrowIfCancellationRequested();
                Match m = Regex.Match(LogTailText, @"dsh web: (http://\S+)");
                if (m.Success) url = m.Groups[1].Value;
                if (url == null) url = "http://" + settings.Host + ":" + settings.Port + "/";
                if (TryGet(url)) return url;
                if (progress != null)
                {
                    progress("正在启动 Cordis 服务器… (" + (sw.ElapsedMilliseconds / 1000) + "s)");
                }
                try { await Task.Delay(500, ct); }
                catch (OperationCanceledException) { throw; }
            }
            return null;
        }

        public void Stop()
        {
            if (_process == null) return;
            try
            {
                var killer = Process.Start(new ProcessStartInfo("taskkill")
                {
                    Arguments = "/PID " + _process.Id + " /T /F",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                });
                if (killer != null) killer.WaitForExit(5000);
            }
            catch (Exception)
            {
                try { _process.Kill(); }
                catch (Exception) { }
            }
            _process = null;
        }

        private void AppendLog(string line)
        {
            if (line == null) return;
            lock (_logLock)
            {
                _logTail.AppendLine(line);
                if (_logTail.Length > 200000)
                {
                    _logTail.Remove(0, _logTail.Length - 200000);
                }
                try
                {
                    File.AppendAllText(LogPath,
                        DateTime.Now.ToString("HH:mm:ss") + " " + line + Environment.NewLine, Encoding.UTF8);
                }
                catch (Exception)
                {
                }
            }
        }

        private static bool TryGet(string url)
        {
            try
            {
                var req = (HttpWebRequest)WebRequest.Create(url);
                req.Timeout = 1500;
                req.Method = "GET";
                using (var resp = (HttpWebResponse)req.GetResponse())
                {
                    return resp.StatusCode == HttpStatusCode.OK;
                }
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    /// <summary>Desktop .lnk creation through the WScript.Shell COM object.</summary>
    internal static class ShortcutUtil
    {
        public static string DesktopLinkPath()
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                Program.AppName + ".lnk");
        }

        public static bool Create(string linkPath, string targetExe)
        {
            try
            {
                Type shellType = Type.GetTypeFromProgID("WScript.Shell");
                if (shellType == null) return false;
                object shell = Activator.CreateInstance(shellType);
                object link = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell,
                    new object[] { linkPath });
                Type linkType = link.GetType();
                linkType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, link, new object[] { targetExe });
                linkType.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, link,
                    new object[] { Path.GetDirectoryName(targetExe) });
                linkType.InvokeMember("IconLocation", BindingFlags.SetProperty, null, link,
                    new object[] { targetExe + ",0" });
                linkType.InvokeMember("Description", BindingFlags.SetProperty, null, link,
                    new object[] { Program.AppDescription });
                linkType.InvokeMember("Save", BindingFlags.InvokeMethod, null, link, null);
                Marshal.FinalReleaseComObject(link);
                Marshal.FinalReleaseComObject(shell);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    /// <summary>Resolved chrome theme; the embedded page reports it over the theme bridge.</summary>
    internal enum ThemeKind
    {
        Light,
        Dark,
    }

    /// <summary>One palette for the native chrome (title bar, toolbar, chrome controls).</summary>
    internal sealed class ThemeColors
    {
        public Color Toolbar;
        public Color ToolbarBorder;
        public Color ButtonFill;
        public Color ButtonHover;
        public Color ButtonPressed;
        public Color ButtonBorder;
        public Color ButtonBorderHover;
        public Color ButtonText;
        public Color ButtonTextPressed;
        public Color PillBg;
        public Color PillText;
        public Color CheckText;
        public Color CheckBorder;
        public Color CheckHover;
        public Color LoadingBg;
        public Color LoadingText;
        public Color DotOk;
        public Color DotBusy;

        public static readonly ThemeColors Light = new ThemeColors
        {
            Toolbar = Color.FromArgb(243, 244, 248),
            ToolbarBorder = Color.FromArgb(217, 220, 227),
            ButtonFill = Color.FromArgb(243, 244, 248),
            ButtonHover = Color.FromArgb(229, 232, 239),
            ButtonPressed = Color.FromArgb(216, 220, 229),
            ButtonBorder = Color.FromArgb(217, 220, 227),
            ButtonBorderHover = Color.FromArgb(190, 196, 208),
            ButtonText = Color.FromArgb(40, 45, 54),
            ButtonTextPressed = Color.FromArgb(110, 116, 128),
            PillBg = Color.FromArgb(233, 236, 242),
            PillText = Color.FromArgb(100, 108, 122),
            CheckText = Color.FromArgb(80, 88, 102),
            CheckBorder = Color.FromArgb(190, 196, 208),
            CheckHover = Color.FromArgb(229, 232, 239),
            LoadingBg = Color.FromArgb(250, 250, 252),
            LoadingText = Color.FromArgb(100, 108, 122),
            DotOk = Color.FromArgb(21, 128, 61),
            DotBusy = Color.FromArgb(217, 119, 6),
        };

        public static readonly ThemeColors Dark = new ThemeColors
        {
            Toolbar = Color.FromArgb(42, 47, 55),
            ToolbarBorder = Color.FromArgb(58, 64, 75),
            ButtonFill = Color.FromArgb(42, 47, 56),
            ButtonHover = Color.FromArgb(64, 70, 82),
            ButtonPressed = Color.FromArgb(45, 49, 58),
            ButtonBorder = Color.FromArgb(58, 64, 75),
            ButtonBorderHover = Color.FromArgb(96, 104, 120),
            ButtonText = Color.FromArgb(236, 239, 244),
            ButtonTextPressed = Color.FromArgb(170, 176, 188),
            PillBg = Color.FromArgb(36, 41, 49),
            PillText = Color.FromArgb(154, 163, 178),
            CheckText = Color.FromArgb(169, 176, 188),
            CheckBorder = Color.FromArgb(72, 79, 92),
            CheckHover = Color.FromArgb(50, 56, 66),
            LoadingBg = Color.FromArgb(22, 25, 31),
            LoadingText = Color.FromArgb(154, 163, 178),
            DotOk = Color.FromArgb(74, 222, 128),
            DotBusy = Color.FromArgb(251, 191, 36),
        };
    }

    /// <summary>The desktop window: toolbar, loading overlay, embedded WebView2.</summary>
    internal sealed class MainForm : Form
    {
        private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
        private const int DWMWA_USE_IMMERSIVE_DARK_MODE_PRE_1809 = 19;

        [DllImport("dwmapi.dll", PreserveSig = true)]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        private readonly AppSettings _settings;
        private readonly ServerManager _server = new ServerManager();
        private readonly EventWaitHandle _activate;

        private WebView2 _web;
        private Panel _loading;
        private Label _loadingLabel;
        private ToolbarPanel _toolbar;
        private StatusPill _statusPill;
        private CheckBox _chkStopServer;
        private CancellationTokenSource _cts;
        private string _url;
        private readonly List<ToolbarButton> _toolbarButtons = new List<ToolbarButton>();
        private ThemeKind _theme = ThemeKind.Dark;
        private string _statusText = "";
        private bool _statusReady;

        public MainForm(EventWaitHandle activate)
        {
            _activate = activate;
            _settings = AppSettings.Load();

            Text = Program.AppName;
            StartPosition = FormStartPosition.CenterScreen;
            Size = new Size(1280, 820);
            MinimumSize = new Size(960, 600);
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); }
            catch (Exception) { }

            // Add order fixes dock precedence: the last-added control docks
            // first, so the toolbar (added last) claims the top strip and the
            // WebView (added first) fills only the space below it.
            BuildWeb();
            BuildLoading();
            BuildToolbar();

            // Until the embedded page reports its theme, match the OS scheme
            // (the default product preference is "system", so this agrees with
            // what the page resolves at first paint).
            ApplyTheme(IsSystemDark() ? ThemeKind.Dark : ThemeKind.Light);
        }

        protected override async void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            StartActivationWatcher();
            try
            {
                await BootstrapAsync();
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Fail(ex);
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            ApplyDarkTitleBar(_theme == ThemeKind.Dark);
        }

        private void ApplyDarkTitleBar(bool dark)
        {
            try
            {
                if (Handle == IntPtr.Zero) return;
                int value = dark ? 1 : 0;
                DwmSetWindowAttribute(Handle, DWMWA_USE_IMMERSIVE_DARK_MODE, ref value, sizeof(int));
                DwmSetWindowAttribute(Handle, DWMWA_USE_IMMERSIVE_DARK_MODE_PRE_1809, ref value, sizeof(int));
            }
            catch (Exception)
            {
            }
        }

        private static bool IsSystemDark()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                {
                    if (key != null)
                    {
                        object value = key.GetValue("AppsUseLightTheme");
                        if (value is int i) return i == 0;
                    }
                }
            }
            catch (Exception)
            {
            }
            return false;
        }

        /// <summary>
        /// Re-theme the native chrome. Called with the OS scheme at startup and
        /// again whenever the embedded page reports its resolved theme over the
        /// theme bridge.
        /// </summary>
        private void ApplyTheme(ThemeKind kind)
        {
            _theme = kind;
            ThemeColors c = kind == ThemeKind.Dark ? ThemeColors.Dark : ThemeColors.Light;
            ApplyDarkTitleBar(kind == ThemeKind.Dark);
            _toolbar.ApplyTheme(c);
            foreach (ToolbarButton btn in _toolbarButtons) btn.ApplyTheme(c);
            _statusPill.ApplyTheme(c);
            _chkStopServer.BackColor = c.Toolbar;
            _chkStopServer.ForeColor = c.CheckText;
            _chkStopServer.FlatAppearance.BorderColor = c.CheckBorder;
            _chkStopServer.FlatAppearance.MouseOverBackColor = c.CheckHover;
            _chkStopServer.FlatAppearance.CheckedBackColor = c.CheckHover;
            _loading.BackColor = c.LoadingBg;
            _loadingLabel.ForeColor = c.LoadingText;
            SetStatus(_statusText, _statusReady);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (_cts != null) _cts.Cancel();
            try
            {
                if (_web != null && _web.CoreWebView2 != null) _web.CoreWebView2.Stop();
            }
            catch (Exception)
            {
            }
            if (_server.WeStarted && _settings.StopServerOnExit) _server.Stop();
            base.OnFormClosing(e);
        }

        private void BuildToolbar()
        {
            _toolbar = new ToolbarPanel
            {
                Dock = DockStyle.Top,
                Height = 54,
            };

            int x = 14;
            x = AddToolbarButton(x, "刷新", OnRefresh);
            x = AddToolbarButton(x, "在浏览器打开", OnBrowserOpen);
            x = AddToolbarButton(x, "创建桌面快捷方式", OnCreateShortcut);
            AddToolbarButton(x, "设置", OnSettings);

            _statusPill = new StatusPill("正在检查服务器…")
            {
                Anchor = AnchorStyles.Top | AnchorStyles.Right,
            };

            _chkStopServer = new CheckBox
            {
                Text = "退出时停止服务器",
                FlatStyle = FlatStyle.Flat,
                ForeColor = Color.FromArgb(169, 176, 188),
                BackColor = Color.FromArgb(42, 47, 55),
                AutoSize = true,
                Checked = _settings.StopServerOnExit,
                Anchor = AnchorStyles.Top | AnchorStyles.Right,
                Font = new Font("Microsoft YaHei UI", 9f),
            };
            _chkStopServer.FlatAppearance.BorderColor = Color.FromArgb(72, 79, 92);
            _chkStopServer.FlatAppearance.MouseOverBackColor = Color.FromArgb(50, 56, 66);
            _chkStopServer.FlatAppearance.CheckedBackColor = Color.FromArgb(50, 56, 66);
            _chkStopServer.CheckedChanged += (s, e) => { _settings.StopServerOnExit = _chkStopServer.Checked; _settings.Save(); };

            _toolbar.Controls.Add(_statusPill);
            _toolbar.Controls.Add(_chkStopServer);
            _toolbar.Resize += (s, e) => LayoutRightSide();
            LayoutRightSide();

            Controls.Add(_toolbar);
        }

        private int AddToolbarButton(int x, string text, EventHandler onClick)
        {
            var btn = new ToolbarButton(text)
            {
                Location = new Point(x, (_toolbar.Height - 32) / 2),
            };
            btn.Click += onClick;
            _toolbarButtons.Add(btn);
            _toolbar.Controls.Add(btn);
            return x + btn.Width + 8;
        }

        private void LayoutRightSide()
        {
            if (_toolbar == null || _statusPill == null || _chkStopServer == null) return;
            _statusPill.Location = new Point(
                _toolbar.ClientSize.Width - _statusPill.Width - 14,
                (_toolbar.Height - _statusPill.Height) / 2);
            _chkStopServer.Location = new Point(
                _statusPill.Left - _chkStopServer.Width - 18,
                (_toolbar.Height - _chkStopServer.Height) / 2);
        }

        private void SetStatus(string text, bool ready)
        {
            _statusText = text;
            _statusReady = ready;
            if (_statusPill == null) return;
            ThemeColors c = _theme == ThemeKind.Dark ? ThemeColors.Dark : ThemeColors.Light;
            _statusPill.SetStatus(text, ready ? c.DotOk : c.DotBusy);
            LayoutRightSide();
        }

        private void BuildLoading()
        {
            _loading = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = Color.FromArgb(22, 25, 31),
                Visible = false,
            };
            _loadingLabel = new Label
            {
                Text = "正在启动 Cordis 服务器…",
                ForeColor = Color.FromArgb(154, 163, 178),
                AutoSize = false,
                TextAlign = ContentAlignment.MiddleCenter,
                Font = new Font("Microsoft YaHei UI", 13f),
                Dock = DockStyle.Fill,
            };
            _loading.Controls.Add(_loadingLabel);
            Controls.Add(_loading);
        }

        private void BuildWeb()
        {
            _web = new WebView2
            {
                Dock = DockStyle.Fill,
                DefaultBackgroundColor = Color.FromArgb(22, 25, 31),
            };
            Controls.Add(_web);
        }

        private void StartActivationWatcher()
        {
            if (_activate == null) return;
            var thread = new Thread(() =>
            {
                while (true)
                {
                    try { _activate.WaitOne(); }
                    catch (Exception) { return; }
                    try
                    {
                        BeginInvoke((Action)(() =>
                        {
                            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
                            Activate();
                        }));
                    }
                    catch (Exception) { return; }
                }
            });
            thread.IsBackground = true;
            thread.Start();
        }

        private async Task BootstrapAsync()
        {
            _loading.Visible = true;
            _loading.BringToFront();
            UpdateLoading("正在检查服务器…");

            string host = _settings.Host;
            int port = _settings.Port;
            string url;
            if (_server.IsRunning(host, port))
            {
                url = "http://" + host + ":" + port + "/";
            }
            else
            {
                UpdateLoading("服务器未运行，正在启动…");
                // Bundled runtime first; otherwise let the user point at a
                // repository checkout (the settings dialog can pre-set both).
                if (ServerManager.ResolveBundledRuntime(_settings.RuntimePath) == null
                    && !ServerManager.IsValidRepo(_settings.RepoPath))
                {
                    string repo = ChooseRepo();
                    if (repo == null) return;
                }
                string error = _server.Start(_settings);
                if (error != null)
                {
                    Fail(error);
                    return;
                }
                _cts = new CancellationTokenSource();
                url = await _server.WaitReadyAsync(_settings, 120000, _cts.Token, UpdateLoading);
                if (url == null)
                {
                    Fail("服务器启动超时（120 秒）。请检查运行时/仓库路径和 Node.js 环境。");
                    return;
                }
            }

            _url = url;
            SetStatus("服务器: " + url, true);
            await ApplyThemeFromIndexAsync(url);
            await ShowWebAsync(url);
        }

        /// <summary>
        /// Read the durable theme preference the server embeds in the index
        /// HTML (light/dark/system) and apply it before the page paints, so the
        /// chrome never flashes the wrong scheme. The page's own theme bridge
        /// keeps it in sync afterwards.
        /// </summary>
        private async Task ApplyThemeFromIndexAsync(string url)
        {
            try
            {
                var req = (HttpWebRequest)WebRequest.Create(url);
                req.Timeout = 3000;
                using (var resp = (HttpWebResponse)await req.GetResponseAsync())
                using (var reader = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                {
                    Match m = Regex.Match(await reader.ReadToEndAsync(), @"const preference = ""(\w+)""");
                    if (!m.Success) return;
                    string pref = m.Groups[1].Value;
                    if (pref == "dark") ApplyTheme(ThemeKind.Dark);
                    else if (pref == "light") ApplyTheme(ThemeKind.Light);
                    else ApplyTheme(IsSystemDark() ? ThemeKind.Dark : ThemeKind.Light);
                }
            }
            catch (Exception)
            {
            }
        }

        private string ChooseRepo()
        {
            if (ServerManager.IsValidRepo(_settings.RepoPath)) return _settings.RepoPath;

            string def = ServerManager.DefaultRepoPath();
            if (ServerManager.IsValidRepo(def))
            {
                _settings.RepoPath = def;
                _settings.Save();
                return def;
            }

            using (var dlg = new FolderBrowserDialog())
            {
                dlg.Description = "请选择 deepseek-harness 仓库目录（需包含 apps/cli/src/bin.ts）";
                dlg.SelectedPath = Directory.Exists(def) ? def : "D:\\";
                if (dlg.ShowDialog(this) != DialogResult.OK) return null;
                if (ServerManager.IsValidRepo(dlg.SelectedPath))
                {
                    _settings.RepoPath = dlg.SelectedPath;
                    _settings.Save();
                    return dlg.SelectedPath;
                }
                MessageBox.Show(this, "所选目录不是有效的仓库（缺少 apps/cli/src/bin.ts）。", Program.AppName,
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return null;
            }
        }

        private async Task ShowWebAsync(string url)
        {
            try
            {
                string userData = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "CordisDesktop", "WebView2");
                CoreWebView2Environment env = await CoreWebView2Environment.CreateAsync(null, userData);
                await _web.EnsureCoreWebView2Async(env);
                _web.CoreWebView2.WebMessageReceived += OnWebMessageReceived;
                await _web.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(ThemeBridgeScript);
                _web.CoreWebView2.NewWindowRequested += (s, e) =>
                {
                    e.Handled = true;
                    OpenBrowser(e.Uri);
                };
                _web.CoreWebView2.NavigationCompleted += OnNavigationCompleted;
                _web.Source = new Uri(url);
            }
            catch (Exception ex)
            {
                Fail("无法初始化 WebView2 窗口: " + ex.Message + "\n\n已改用默认浏览器打开。");
                OpenBrowser(url);
            }
        }

        /// <summary>
        /// Injected into every document: mirrors the page's resolved theme
        /// (`&lt;body data-ds-dark-theme&gt;`, set by the host theme bootstrap and
        /// kept current by the client ThemePresenter) to the native host.
        /// </summary>
        private const string ThemeBridgeScript = @"(function () {
  function report() {
    try {
      var dark = !!(document.body && document.body.hasAttribute('data-ds-dark-theme'));
      window.chrome.webview.postMessage(JSON.stringify({ source: 'cordis-theme', dark: dark }));
    } catch (e) {}
  }
  function start() {
    if (!document.body) return;
    report();
    try {
      new MutationObserver(report).observe(document.body, { attributes: true, attributeFilter: ['data-ds-dark-theme'] });
    } catch (e) {}
  }
  if (document.readyState === 'loading') {
    document.addEventListener('DOMContentLoaded', start);
  } else {
    start();
  }
  window.addEventListener('load', report);
})();";

        private void OnWebMessageReceived(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            string json;
            try
            {
                json = e.TryGetWebMessageAsString();
            }
            catch (Exception)
            {
                return;
            }
            try
            {
                var ser = new JavaScriptSerializer();
                var msg = ser.Deserialize<Dictionary<string, object>>(json);
                if (msg != null && Convert.ToString(msg["source"]) == "cordis-theme")
                {
                    ApplyTheme(Convert.ToBoolean(msg["dark"]) ? ThemeKind.Dark : ThemeKind.Light);
                }
            }
            catch (Exception)
            {
            }
        }

        private void OnNavigationCompleted(object sender, CoreWebView2NavigationCompletedEventArgs e)
        {
            if (!e.IsSuccess) return;
            _loading.Visible = false;
            SetStatus("服务器: " + _url, true);
            if (!_settings.ShortcutPrompted)
            {
                _settings.ShortcutPrompted = true;
                _settings.Save();
                DialogResult ask = MessageBox.Show(this,
                    "是否在桌面创建快捷方式？\n（之后可在窗口内点击“创建桌面快捷方式”随时重建）",
                    Program.AppName, MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (ask == DialogResult.Yes)
                {
                    TryCreateShortcut(true);
                }
            }
        }

        private void TryCreateShortcut(bool report)
        {
            string link = ShortcutUtil.DesktopLinkPath();
            if (ShortcutUtil.Create(link, Application.ExecutablePath))
            {
                if (report)
                {
                    MessageBox.Show(this, "已在桌面创建快捷方式：\n" + link, Program.AppName,
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
            }
            else if (report)
            {
                MessageBox.Show(this, "创建快捷方式失败：\n" + link, Program.AppName,
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void UpdateLoading(string text)
        {
            if (IsDisposed) return;
            try
            {
                _loadingLabel.Text = text;
                SetStatus(text, false);
            }
            catch (Exception)
            {
            }
        }

        private void OpenBrowser(string url)
        {
            try
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch (Exception)
            {
            }
        }

        private void Fail(string message)
        {
            _loading.Visible = false;
            string tail = _server.LogTailText;
            if (tail.Length > 2000) tail = tail.Substring(tail.Length - 2000);
            string body = message;
            if (tail.Length > 0) body += "\n\n服务器日志:\n" + tail;
            MessageBox.Show(this, body, Program.AppName, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }

        private void Fail(Exception ex)
        {
            Fail("发生错误: " + ex.Message);
        }

        private void OnRefresh(object sender, EventArgs e)
        {
            try
            {
                if (_web != null && _web.CoreWebView2 != null) _web.CoreWebView2.Reload();
            }
            catch (Exception)
            {
            }
        }

        private void OnBrowserOpen(object sender, EventArgs e)
        {
            string url = _url;
            if (url == null) url = "http://" + _settings.Host + ":" + _settings.Port + "/";
            OpenBrowser(url);
        }

        private void OnCreateShortcut(object sender, EventArgs e)
        {
            TryCreateShortcut(true);
        }

        private void OnSettings(object sender, EventArgs e)
        {
            using (var dlg = new SettingsDialog(_settings,
                _theme == ThemeKind.Dark ? ThemeColors.Dark : ThemeColors.Light))
            {
                if (dlg.ShowDialog(this) == DialogResult.OK)
                {
                    _settings.Save();
                }
            }
        }
    }

    /// <summary>Shared geometry helper for the owner-drawn UI pieces.</summary>
    internal static class UiPath
    {
        public static GraphicsPath RoundedRect(RectangleF r, float radius)
        {
            var path = new GraphicsPath();
            float d = radius * 2f;
            path.AddArc(r.X, r.Y, d, d, 180f, 90f);
            path.AddArc(r.Right - d, r.Y, d, d, 270f, 90f);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0f, 90f);
            path.AddArc(r.X, r.Bottom - d, d, d, 90f, 90f);
            path.CloseFigure();
            return path;
        }
    }

    /// <summary>Toolbar strip with a subtle bottom separator line.</summary>
    internal sealed class ToolbarPanel : Panel
    {
        private Color _border = ThemeColors.Dark.ToolbarBorder;

        public ToolbarPanel()
        {
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true);
            BackColor = ThemeColors.Dark.Toolbar;
        }

        public void ApplyTheme(ThemeColors c)
        {
            BackColor = c.Toolbar;
            _border = c.ToolbarBorder;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            using (var pen = new Pen(_border))
            {
                e.Graphics.DrawLine(pen, 0, Height - 1, Width, Height - 1);
            }
        }
    }

    /// <summary>
    /// Rounded text button for the toolbar: subtle fill on hover, pressed
    /// state, and a thin border. Owner-drawn so the corners can be rounded.
    /// </summary>
    internal sealed class ToolbarButton : Control
    {
        private readonly Font _labelFont = new Font("Microsoft YaHei UI", 9.5f);
        private readonly string _label;
        private ThemeColors _c = ThemeColors.Dark;
        private bool _hover;
        private bool _pressed;

        public ToolbarButton(string label)
        {
            _label = label;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer
                | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            Cursor = Cursors.Hand;
            Height = 32;
            Size text = TextRenderer.MeasureText(_label, _labelFont);
            Width = 14 + text.Width + 14;
        }

        public void ApplyTheme(ThemeColors c)
        {
            _c = c;
            Invalidate();
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            _hover = true;
            Invalidate();
            base.OnMouseEnter(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            _hover = false;
            _pressed = false;
            Invalidate();
            base.OnMouseLeave(e);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                _pressed = true;
                Invalidate();
            }
            base.OnMouseDown(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                _pressed = false;
                Invalidate();
            }
            base.OnMouseUp(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            var rect = new Rectangle(0, 0, Width - 1, Height - 1);
            using (GraphicsPath path = UiPath.RoundedRect(rect, 7))
            {
                Color fill = _pressed
                    ? _c.ButtonPressed
                    : _hover ? _c.ButtonHover : _c.ButtonFill;
                using (var brush = new SolidBrush(fill)) g.FillPath(brush, path);
                using (var pen = new Pen(_hover ? _c.ButtonBorderHover : _c.ButtonBorder))
                {
                    g.DrawPath(pen, path);
                }
            }
            var textRect = new Rectangle(14, 0, Width - 28, Height);
            TextRenderer.DrawText(g, _label, _labelFont, textRect,
                _pressed ? _c.ButtonTextPressed : _c.ButtonText,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
        }
    }

    /// <summary>Rounded status pill on the toolbar's right side: colored dot + text.</summary>
    internal sealed class StatusPill : Control
    {
        private readonly Font _font = new Font("Microsoft YaHei UI", 9f);
        private string _text;
        private Color _dot = ThemeColors.Dark.DotBusy;
        private ThemeColors _c = ThemeColors.Dark;

        public StatusPill(string initial)
        {
            _text = initial;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer
                | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            Height = 26;
            RecomputeWidth();
        }

        public void ApplyTheme(ThemeColors c)
        {
            _c = c;
            Invalidate();
        }

        public void SetStatus(string text, Color dot)
        {
            _text = text;
            _dot = dot;
            RecomputeWidth();
            Invalidate();
        }

        private void RecomputeWidth()
        {
            Size textSize = TextRenderer.MeasureText(_text, _font);
            Width = 12 + 8 + 8 + textSize.Width + 12;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            using (GraphicsPath path = UiPath.RoundedRect(new Rectangle(0, 0, Width - 1, Height - 1), 13))
            using (var background = new SolidBrush(_c.PillBg))
            {
                g.FillPath(background, path);
            }
            using (var dot = new SolidBrush(_dot))
            {
                g.FillEllipse(dot, 12, (Height - 8) / 2f, 8, 8);
            }
            var textRect = new Rectangle(12 + 8 + 8, 0, Width - 12 - 8 - 8 - 12, Height);
            TextRenderer.DrawText(g, _text, _font, textRect, _c.PillText,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
        }
    }

    /// <summary>Minimal settings dialog: repository path selection.</summary>
    internal sealed class SettingsDialog : Form
    {
        private readonly AppSettings _settings;
        private readonly TextBox _repo;
        private readonly TextBox _runtime;
        private readonly TextBox _dshHome;

        public SettingsDialog(AppSettings settings, ThemeColors palette)
        {
            _settings = settings;
            Text = Program.AppName + " — 设置";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ClientSize = new Size(560, 236);
            StartPosition = FormStartPosition.CenterParent;
            Font = new Font("Microsoft YaHei UI", 9f);
            BackColor = palette.LoadingBg;
            ForeColor = palette.ButtonText;

            int y = 14;
            var lblRepo = AddRow(palette, "仓库路径（deepseek-harness，需包含 apps/cli/src/bin.ts）:", ref y, out _repo);
            _repo.Text = settings.RepoPath;
            var btnRepo = AddBrowse(palette, y - 26, "选择 deepseek-harness 仓库目录", _repo);

            var lblRuntime = AddRow(palette, "dsh 运行时目录（含 node_modules/@deepseek-ai/dsh，留空自动用 runtime\\）:", ref y, out _runtime);
            _runtime.Text = settings.RuntimePath;
            var btnRuntime = AddBrowse(palette, y - 26, "选择 dsh 运行时目录（node_modules 的上一级）", _runtime);

            var lblHome = AddRow(palette, "DSH 数据目录（密钥/会话存这里，留空用 ~/.dsh）:", ref y, out _dshHome);
            _dshHome.Text = settings.DshHome;
            var btnHome = AddBrowse(palette, y - 26, "选择 DSH 数据目录", _dshHome);

            var btnOk = new Button
            {
                Text = "保存",
                DialogResult = DialogResult.OK,
                Location = new Point(330, y + 6),
                Size = new Size(90, 28),
                BackColor = palette.ButtonHover,
                ForeColor = palette.ButtonText,
                FlatStyle = FlatStyle.Flat,
            };
            btnOk.FlatAppearance.BorderColor = palette.ButtonBorder;
            var btnCancel = new Button
            {
                Text = "取消",
                DialogResult = DialogResult.Cancel,
                Location = new Point(430, y + 6),
                Size = new Size(90, 28),
                BackColor = palette.ButtonHover,
                ForeColor = palette.ButtonText,
                FlatStyle = FlatStyle.Flat,
            };
            btnCancel.FlatAppearance.BorderColor = palette.ButtonBorder;
            AcceptButton = btnOk;
            CancelButton = btnCancel;

            Controls.Add(lblRepo);
            Controls.Add(_repo);
            Controls.Add(btnRepo);
            Controls.Add(lblRuntime);
            Controls.Add(_runtime);
            Controls.Add(btnRuntime);
            Controls.Add(lblHome);
            Controls.Add(_dshHome);
            Controls.Add(btnHome);
            Controls.Add(btnOk);
            Controls.Add(btnCancel);
        }

        private Label AddRow(ThemeColors palette, string text, ref int y, out TextBox box)
        {
            var lbl = new Label
            {
                Text = text,
                Location = new Point(12, y),
                AutoSize = true,
                ForeColor = palette.PillText,
            };
            box = new TextBox
            {
                Location = new Point(12, y + 24),
                Width = 430,
                BackColor = palette.PillBg,
                ForeColor = palette.ButtonText,
                BorderStyle = BorderStyle.FixedSingle,
            };
            y += 66;
            return lbl;
        }

        private Button AddBrowse(ThemeColors palette, int y, string description, TextBox target)
        {
            var btn = new Button
            {
                Text = "浏览…",
                Location = new Point(452, y),
                Size = new Size(90, 26),
                BackColor = palette.ButtonHover,
                ForeColor = palette.ButtonText,
                FlatStyle = FlatStyle.Flat,
            };
            btn.FlatAppearance.BorderColor = palette.ButtonBorder;
            btn.Click += (s, e) =>
            {
                using (var dlg = new FolderBrowserDialog())
                {
                    dlg.Description = description;
                    if (Directory.Exists(target.Text)) dlg.SelectedPath = target.Text;
                    if (dlg.ShowDialog(this) == DialogResult.OK) target.Text = dlg.SelectedPath;
                }
            };
            return btn;
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (DialogResult == DialogResult.OK)
            {
                _settings.RepoPath = (_repo.Text ?? "").Trim();
                _settings.RuntimePath = (_runtime.Text ?? "").Trim();
                _settings.DshHome = (_dshHome.Text ?? "").Trim();
            }
            base.OnFormClosing(e);
        }
    }
}
