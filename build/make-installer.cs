// Cordis Desktop 单文件自解压安装器。
// 结构：本 exe 代码 + 载荷 zip + 尾部页脚（ASCII 标记 + 载荷长度）。
// 运行时读取自身文件，截取尾部载荷 zip 解压到 %LOCALAPPDATA%\Cordis Desktop\，
// 写入全新 settings.json（零个人数据），创建桌面与开始菜单快捷方式。
// 用法：
//   Cordis Desktop 安装.exe            安装（已安装则询问是否覆盖）
//   Cordis Desktop 安装.exe /uninstall 卸载（删除安装目录与快捷方式）
// 编译：Roslyn csc，目标 .NET Framework 4.8（见 make-installer 的构建脚本）。
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace CordisInstaller
{
    internal static class Program
    {
        private const string PayloadMarker = "CORDIS_PAYLOAD:";
        private const string AppName = "Cordis Desktop";
        private const string InstallSubDir = "Cordis Desktop";

        [STAThread]
        private static int Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            string installDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), InstallSubDir);

            bool uninstall = Array.IndexOf(args, "/uninstall") >= 0 || Array.IndexOf(args, "/u") >= 0;
            if (uninstall)
            {
                return Uninstall(installDir);
            }

            if (Directory.Exists(installDir))
            {
                DialogResult overwrite = MessageBox.Show(
                    "检测到已安装的 " + AppName + "。\n是否覆盖安装？（不会删除已有的 DSH 数据）",
                    AppName + " 安装", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (overwrite != DialogResult.Yes) return 2;
            }

            using (var form = new InstallForm(installDir))
            {
                Application.Run(form);
                return form.Succeeded ? 0 : 1;
            }
        }

        private static int Uninstall(string installDir)
        {
            DialogResult ask = MessageBox.Show(
                "确定卸载 " + AppName + " 吗？\n将删除：" + installDir + "\n以及桌面/开始菜单快捷方式。",
                AppName + " 卸载", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (ask != DialogResult.Yes) return 2;
            try
            {
                if (Directory.Exists(installDir))
                {
                    // 保留用户的 DSH 数据目录（%LOCALAPPDATA%\CordisDesktop\dsh-home）？
                    // 卸载默认一并删除，提示已包含在确认文案中。
                    Directory.Delete(installDir, true);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show("删除安装目录失败：" + ex.Message, AppName + " 卸载",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            ShortcutUtil.Delete(DesktopShortcutPath());
            ShortcutUtil.Delete(StartMenuShortcutPath());
            MessageBox.Show(AppName + " 已卸载。", AppName + " 卸载",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 0;
        }

        private static string DesktopShortcutPath()
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                AppName + ".lnk");
        }

        private static string StartMenuShortcutPath()
        {
            string startMenu = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Programs), AppName);
            return Path.Combine(startMenu, AppName + ".lnk");
        }
    }

    /// <summary>安装进度窗口：解压载荷 → 写设置 → 建快捷方式 → 询问启动。</summary>
    internal sealed class InstallForm : Form
    {
        private readonly string _installDir;
        private readonly ProgressBar _bar;
        private readonly Label _status;
        private readonly Button _cancel;
        private volatile bool _cancelled;
        private volatile bool _succeeded;

        public bool Succeeded { get { return _succeeded; } }

        public InstallForm(string installDir)
        {
            _installDir = installDir;
            Text = Program.AppName + " 安装";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ClientSize = new Size(460, 130);
            StartPosition = FormStartPosition.CenterScreen;
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); }
            catch (Exception) { }

            var heading = new Label
            {
                Text = "正在安装 " + Program.AppName + " …",
                Location = new Point(16, 14),
                AutoSize = true,
            };
            _bar = new ProgressBar
            {
                Location = new Point(16, 44),
                Width = 428,
                Height = 20,
            };
            _status = new Label
            {
                Text = "",
                Location = new Point(16, 72),
                AutoSize = true,
                ForeColor = SystemColors.GrayText,
            };
            _cancel = new Button
            {
                Text = "取消",
                Location = new Point(360, 96),
                Size = new Size(84, 26),
                DialogResult = DialogResult.Cancel,
            };
            _cancel.Click += (s, e) => { _cancelled = true; };
            Controls.Add(heading);
            Controls.Add(_bar);
            Controls.Add(_status);
            Controls.Add(_cancel);

            Shown += async (s, e) =>
            {
                try
                {
                    bool ok = await System.Threading.Tasks.Task.Run(() => Install());
                    _succeeded = ok;
                    if (ok)
                    {
                        DialogResult run = MessageBox.Show(
                            Program.AppName + " 安装完成。\n是否立即启动？",
                            Program.AppName + " 安装", MessageBoxButtons.YesNo, MessageBoxIcon.Information);
                        if (run == DialogResult.Yes)
                        {
                            string exe = Path.Combine(_installDir, "Cordis Desktop.exe");
                            Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true });
                        }
                    }
                    Close();
                }
                catch (Exception ex)
                {
                    MessageBox.Show("安装失败：" + ex.Message, Program.AppName + " 安装",
                        MessageBoxButtons.OK, MessageBoxIcon.Error);
                    _succeeded = false;
                    Close();
                }
            };
        }

        private bool Install()
        {
            string payloadZip = Path.Combine(Path.GetTempPath(),
                "cordis-payload-" + Guid.NewGuid().ToString("N") + ".zip");
            try
            {
                ExtractPayload(payloadZip);
                if (_cancelled) return false;
                SetStatus("解压文件中…");
                Directory.CreateDirectory(_installDir);
                using (var zip = ZipFile.OpenRead(payloadZip))
                {
                    long total = 0;
                    foreach (ZipArchiveEntry entry in zip.Entries) total += entry.Length;
                    long done = 0;
                    foreach (ZipArchiveEntry entry in zip.Entries)
                    {
                        if (_cancelled) return false;
                        string dest = Path.Combine(_installDir, entry.FullName);
                        if (!dest.StartsWith(_installDir, StringComparison.OrdinalIgnoreCase))
                        {
                            throw new IOException("非法的解压路径：" + entry.FullName);
                        }
                        Directory.CreateDirectory(Path.GetDirectoryName(dest));
                        entry.ExtractToFile(dest, true);
                        done += entry.Length;
                        int percent = total == 0 ? 100 : (int)(done * 100 / total);
                        SetProgress(percent);
                    }
                }

                SetStatus("写入配置与快捷方式…");
                WriteSettings();
                ShortcutUtil.Create(Program.DesktopShortcutPath(), ExePath());
                ShortcutUtil.Create(Program.StartMenuShortcutPath(), ExePath());
                SetProgress(100);
                return true;
            }
            finally
            {
                try { File.Delete(payloadZip); }
                catch (Exception) { }
            }
        }

        private string ExePath()
        {
            return Path.Combine(_installDir, "Cordis Desktop.exe");
        }

        /// <summary>从自身文件尾部截取载荷 zip（避免整文件读入内存）。</summary>
        private void ExtractPayload(string targetZip)
        {
            string self = Application.ExecutablePath;
            long payloadStart = -1;
            long payloadLength = 0;
            using (var fs = new FileStream(self, FileMode.Open, FileAccess.Read))
            {
                int tailLen = 96;
                fs.Seek(-tailLen, SeekOrigin.End);
                var tail = new byte[tailLen];
                fs.Read(tail, 0, tailLen);
                string tailText = System.Text.Encoding.ASCII.GetString(tail);
                int marker = tailText.IndexOf(Program.PayloadMarker, StringComparison.Ordinal);
                if (marker < 0) throw new InvalidDataException("未找到安装载荷（此文件不是有效的安装包）。");
                int lenStart = marker + Program.PayloadMarker.Length;
                int lenEnd = lenStart;
                while (lenEnd < tailText.Length && char.IsDigit(tailText[lenEnd])) lenEnd++;
                payloadLength = long.Parse(tailText.Substring(lenStart, lenEnd - lenStart));
                payloadStart = fs.Length - payloadLength;
                if (payloadStart <= 0) throw new InvalidDataException("安装载荷无效。");
                fs.Seek(payloadStart, SeekOrigin.Begin);
                using (var outFs = new FileStream(targetZip, FileMode.Create, FileAccess.Write))
                {
                    fs.CopyTo(outFs);
                }
            }
        }

        private void WriteSettings()
        {
            var settings = new Dictionary<string, object>
            {
                { "RepoPath", "" },
                { "RuntimePath", "" },
                { "DshHome", @"%LOCALAPPDATA%\CordisDesktop\dsh-home" },
                { "Host", "127.0.0.1" },
                { "Port", 3080 },
                { "StopServerOnExit", true },
                { "ShortcutPrompted", false },
            };
            var ser = new System.Web.Script.Serialization.JavaScriptSerializer();
            File.WriteAllText(Path.Combine(_installDir, "settings.json"),
                ser.Serialize(settings), System.Text.Encoding.UTF8);
        }

        private void SetProgress(int percent)
        {
            if (IsDisposed) return;
            try { BeginInvoke((Action)(() => _bar.Value = Math.Max(0, Math.Min(100, percent)))); }
            catch (Exception) { }
        }

        private void SetStatus(string text)
        {
            if (IsDisposed) return;
            try { BeginInvoke((Action)(() => _status.Text = text)); }
            catch (Exception) { }
        }
    }

    /// <summary>通过 WScript.Shell COM 创建/删除 .lnk。</summary>
    internal static class ShortcutUtil
    {
        public static bool Create(string linkPath, string targetExe)
        {
            try
            {
                Type shellType = Type.GetTypeFromProgID("WScript.Shell");
                if (shellType == null) return false;
                object shell = Activator.CreateInstance(shellType);
                object link = shellType.InvokeMember("CreateShortcut", System.Reflection.BindingFlags.InvokeMethod,
                    null, shell, new object[] { linkPath });
                Type t = link.GetType();
                t.InvokeMember("TargetPath", System.Reflection.BindingFlags.SetProperty, null, link,
                    new object[] { targetExe });
                t.InvokeMember("WorkingDirectory", System.Reflection.BindingFlags.SetProperty, null, link,
                    new object[] { Path.GetDirectoryName(targetExe) });
                t.InvokeMember("IconLocation", System.Reflection.BindingFlags.SetProperty, null, link,
                    new object[] { targetExe + ",0" });
                t.InvokeMember("Description", System.Reflection.BindingFlags.SetProperty, null, link,
                    new object[] { Program.AppName + " — DeepSeek Harness Web UI" });
                t.InvokeMember("Save", System.Reflection.BindingFlags.InvokeMethod, null, link, null);
                Marshal.FinalReleaseComObject(link);
                Marshal.FinalReleaseComObject(shell);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        public static void Delete(string linkPath)
        {
            try { if (File.Exists(linkPath)) File.Delete(linkPath); }
            catch (Exception) { }
        }
    }
}
