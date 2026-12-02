using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: System.Reflection.AssemblyTitle("迅载 安装程序")]
[assembly: System.Reflection.AssemblyDescription("迅载 1.2.0 安装程序")]
[assembly: System.Reflection.AssemblyProduct("迅载")]
[assembly: System.Reflection.AssemblyCompany("XunZai")]
[assembly: System.Reflection.AssemblyVersion("1.2.0.0")]
[assembly: System.Reflection.AssemblyFileVersion("1.2.0.0")]
[assembly: System.Reflection.AssemblyInformationalVersion("1.2.0")]

namespace XunZaiSetup
{
    internal static class Program
    {
        internal const string AppName = "迅载";
        internal const string AppNameEn = "XunZai";
        internal const string Version = "1.2.0";
        internal const string ExeName = "XunZai.exe";

        internal static string SetupLogPath
        {
            get
            {
                try
                {
                    return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "xunzai-setup.log");
                }
                catch
                {
                    return "xunzai-setup.log";
                }
            }
        }

        internal static void Log(string message)
        {
            try
            {
                File.AppendAllText(Program.SetupLogPath,
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + message + Environment.NewLine,
                    Encoding.UTF8);
            }
            catch
            {
            }
        }

        [STAThread]
        private static void Main(string[] args)
        {
            AppDomain.CurrentDomain.UnhandledException += delegate (object s2, UnhandledExceptionEventArgs e2)
            {
                Log("未处理异常: " + e2.ExceptionObject);
            };
            Application.ThreadException += delegate (object s2, ThreadExceptionEventArgs e2)
            {
                Log("界面异常: " + e2.Exception);
            };
            try
            {
                Console.Error.WriteLine("[xunzai] start args=" + string.Join(" ", args));
            }
            catch
            {
            }
            Log("启动 args=" + string.Join(" ", args));
            try
            {
                Run(args);
            }
            catch (Exception ex)
            {
                try
                {
                    Console.Error.WriteLine("[xunzai] fatal: " + ex);
                }
                catch
                {
                }
                Log("致命错误: " + ex);
                Environment.Exit(1);
            }
        }

        private static void Run(string[] args)
        {
            bool uninstall = Array.IndexOf(args, "--uninstall") >= 0;
            bool silent = Array.IndexOf(args, "--silent") >= 0;
            foreach (string arg in args)
            {
                if (arg != null && arg.StartsWith("--dir=", StringComparison.OrdinalIgnoreCase))
                {
                    InstallerForm.TargetOverride = arg.Substring(6).Trim('"');
                }
            }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            if (uninstall)
            {
                Uninstaller.Run(silent);
                return;
            }
            Application.Run(new InstallerForm(silent));
        }

        internal static string DefaultDir
        {
            get
            {
                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Programs", AppNameEn);
            }
        }

        internal static string UninstallKey
        {
            get { return @"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + AppNameEn; }
        }
    }

    internal sealed class InstallerForm : Form
    {
        private readonly bool silent;
        private readonly TextBox pathBox;
        private readonly CheckBox desktopBox;
        private readonly CheckBox startMenuBox;
        private readonly ProgressBar progress;
        private readonly Label status;
        private readonly Button installButton;
        private readonly Button cancelButton;
        private bool working;

        internal static string TargetOverride;

        internal InstallerForm(bool silent)
        {
            this.silent = silent;

            Text = Program.AppName + " " + Program.Version + " 安装程序";
            ClientSize = new Size(560, 340);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.FromArgb(10, 14, 23);
            ForeColor = Color.FromArgb(230, 237, 247);
            Font = new Font("Microsoft YaHei UI", 9f);
            try
            {
                Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            }
            catch
            {
            }

            Panel header = new Panel
            {
                Location = new Point(0, 0),
                Size = new Size(560, 92),
                BackColor = Color.FromArgb(17, 24, 38)
            };
            Controls.Add(header);

            PictureBox logo = new PictureBox
            {
                Location = new Point(24, 20),
                Size = new Size(52, 52),
                SizeMode = PictureBoxSizeMode.Zoom
            };
            try
            {
                logo.Image = Icon.ExtractAssociatedIcon(Application.ExecutablePath).ToBitmap();
            }
            catch
            {
            }
            header.Controls.Add(logo);

            Label title = new Label
            {
                Text = Program.AppName + "  " + Program.Version,
                Location = new Point(90, 20),
                AutoSize = true,
                Font = new Font("Microsoft YaHei UI", 15f, FontStyle.Bold),
                ForeColor = Color.White
            };
            header.Controls.Add(title);

            Label subtitle = new Label
            {
                Text = "内置浏览器 · 自动抓链 · PCL 分段多线程下载",
                Location = new Point(92, 54),
                AutoSize = true,
                ForeColor = Color.FromArgb(139, 152, 173)
            };
            header.Controls.Add(subtitle);

            Label dirLabel = new Label
            {
                Text = "安装位置",
                Location = new Point(24, 118),
                AutoSize = true,
                ForeColor = Color.FromArgb(139, 152, 173)
            };
            Controls.Add(dirLabel);

            pathBox = new TextBox
            {
                Location = new Point(24, 142),
                Size = new Size(430, 26),
                Text = string.IsNullOrEmpty(TargetOverride) ? Program.DefaultDir : TargetOverride,
                BackColor = Color.FromArgb(18, 24, 38),
                ForeColor = Color.FromArgb(230, 237, 247),
                BorderStyle = BorderStyle.FixedSingle
            };
            Controls.Add(pathBox);

            Button browse = new Button
            {
                Text = "浏览…",
                Location = new Point(464, 140),
                Size = new Size(72, 28),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(18, 24, 38),
                ForeColor = Color.FromArgb(230, 237, 247)
            };
            browse.FlatAppearance.BorderColor = Color.FromArgb(40, 52, 74);
            browse.Click += BrowseClick;
            Controls.Add(browse);

            desktopBox = new CheckBox
            {
                Text = "创建桌面快捷方式",
                Location = new Point(24, 182),
                AutoSize = true,
                Checked = true,
                ForeColor = Color.FromArgb(230, 237, 247)
            };
            Controls.Add(desktopBox);

            startMenuBox = new CheckBox
            {
                Text = "添加到开始菜单",
                Location = new Point(200, 182),
                AutoSize = true,
                Checked = true,
                ForeColor = Color.FromArgb(230, 237, 247)
            };
            Controls.Add(startMenuBox);

            Label sizeLabel = new Label
            {
                Text = "需要约 " + Payload.InstalledSizeText + " 磁盘空间 · 安装后可直接卸载",
                Location = new Point(24, 210),
                AutoSize = true,
                ForeColor = Color.FromArgb(110, 124, 148)
            };
            Controls.Add(sizeLabel);

            progress = new ProgressBar
            {
                Location = new Point(24, 244),
                Size = new Size(512, 8),
                Style = ProgressBarStyle.Continuous
            };
            Controls.Add(progress);

            status = new Label
            {
                Text = "准备就绪",
                Location = new Point(24, 258),
                Size = new Size(512, 20),
                ForeColor = Color.FromArgb(139, 152, 173)
            };
            Controls.Add(status);

            installButton = new Button
            {
                Text = "开始安装",
                Location = new Point(344, 292),
                Size = new Size(110, 34),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(59, 110, 246),
                ForeColor = Color.White
            };
            installButton.FlatAppearance.BorderSize = 0;
            installButton.Click += InstallClick;
            Controls.Add(installButton);

            cancelButton = new Button
            {
                Text = "取消",
                Location = new Point(462, 292),
                Size = new Size(74, 34),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(18, 24, 38),
                ForeColor = Color.FromArgb(200, 210, 224)
            };
            cancelButton.FlatAppearance.BorderColor = Color.FromArgb(40, 52, 74);
            cancelButton.Click += delegate { Close(); };
            Controls.Add(cancelButton);

            if (silent)
            {
                Shown += delegate
                {
                    BeginInvoke((MethodInvoker)delegate { InstallClick(null, EventArgs.Empty); });
                };
            }
        }

        private void BrowseClick(object sender, EventArgs e)
        {
            using (FolderBrowserDialog dialog = new FolderBrowserDialog())
            {
                dialog.Description = "选择 " + Program.AppName + " 的安装位置";
                dialog.SelectedPath = pathBox.Text;
                if (dialog.ShowDialog(this) == DialogResult.OK)
                {
                    pathBox.Text = dialog.SelectedPath.EndsWith(Program.AppNameEn)
                        ? dialog.SelectedPath
                        : Path.Combine(dialog.SelectedPath, Program.AppNameEn);
                }
            }
        }

        private void InstallClick(object sender, EventArgs e)
        {
            if (working)
            {
                return;
            }
            string target = pathBox.Text.Trim();
            if (target.Length == 0)
            {
                MessageBox.Show(this, "请选择安装位置。", Program.AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            try
            {
                target = Path.GetFullPath(target);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "安装路径无效：" + ex.Message, Program.AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            bool installed = File.Exists(Path.Combine(target, Program.ExeName));
            if (installed && !silent)
            {
                DialogResult result = MessageBox.Show(this,
                    "该位置已经装了 " + Program.AppName + "，是否覆盖安装？",
                    Program.AppName, MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (result != DialogResult.Yes)
                {
                    return;
                }
            }

            working = true;
            installButton.Enabled = false;
            cancelButton.Enabled = false;
            pathBox.Enabled = false;
            browse_Enabled(false);

            bool createDesktop = desktopBox.Checked;
            bool createStartMenu = startMenuBox.Checked;

            Thread thread = new Thread(new ThreadStart(delegate
            {
                try
                {
                    File.AppendAllText(Program.SetupLogPath,
                        DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " 开始安装 -> " + target
                        + Environment.NewLine, Encoding.UTF8);
                    Payload.Install(target, createDesktop, createStartMenu,
                        delegate (int percent, string message)
                        {
                            SetProgress(percent, message);
                        });
                    Finish(target);
                }
                catch (Exception ex)
                {
                    try
                    {
                        File.AppendAllText(Program.SetupLogPath,
                            DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " 安装失败 target=" + target
                            + Environment.NewLine + ex + Environment.NewLine + Environment.NewLine,
                            Encoding.UTF8);
                    }
                    catch
                    {
                    }
                    try
                    {
                        Console.Error.WriteLine("[xunzai] install failed: " + ex);
                    }
                    catch
                    {
                    }
                    working = false;
                    Ui(delegate
                    {
                        installButton.Enabled = true;
                        cancelButton.Enabled = true;
                        pathBox.Enabled = true;
                        browse_Enabled(true);
                        SetProgress(0, "安装失败：" + ex.Message);
                        if (silent)
                        {
                            Environment.Exit(1);
                        }
                        MessageBox.Show(this, "安装失败：\n" + ex.Message, Program.AppName,
                            MessageBoxButtons.OK, MessageBoxIcon.Hand);
                    });
                }
            }));
            thread.IsBackground = true;
            thread.Start();
        }

        private void Finish(string target)
        {
            Ui(delegate
            {
                SetProgress(100, "安装完成");
                working = false;
                if (silent)
                {
                    Close();
                    return;
                }
                DialogResult run = MessageBox.Show(this,
                    Program.AppName + " " + Program.Version + " 已安装到：\n" + target + "\n\n是否立即启动？",
                    Program.AppName, MessageBoxButtons.YesNo, MessageBoxIcon.Information);
                if (run == DialogResult.Yes)
                {
                    try
                    {
                        Process.Start(new ProcessStartInfo
                        {
                            FileName = Path.Combine(target, Program.ExeName),
                            WorkingDirectory = target
                        });
                    }
                    catch (Exception ex)
                    {
                        MessageBox.Show(this, "启动失败：" + ex.Message, Program.AppName,
                            MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }
                }
                Close();
            });
        }

        private void browse_Enabled(bool value)
        {
            foreach (Control control in Controls)
            {
                Button button = control as Button;
                if (button != null && button.Text.StartsWith("浏览"))
                {
                    button.Enabled = value;
                }
            }
        }

        private void SetProgress(int percent, string message)
        {
            Ui(delegate
            {
                progress.Value = Math.Max(0, Math.Min(100, percent));
                status.Text = message;
            });
        }

        private void Ui(MethodInvoker action)
        {
            if (IsDisposed)
            {
                return;
            }
            if (InvokeRequired)
            {
                try
                {
                    BeginInvoke(action);
                }
                catch
                {
                }
                return;
            }
            action();
        }
    }

    internal static class Payload
    {
        internal static string InstalledSizeText
        {
            get
            {
                long total = 0;
                using (Stream stream = Open())
                using (ZipArchive zip = new ZipArchive(stream, ZipArchiveMode.Read))
                {
                    foreach (ZipArchiveEntry entry in zip.Entries)
                    {
                        total += entry.Length;
                    }
                }
                return FormatSize(total);
            }
        }

        internal static Stream Open()
        {
            Assembly assembly = Assembly.GetExecutingAssembly();
            Stream stream = assembly.GetManifestResourceStream("payload.zip");
            if (stream == null)
            {
                throw new InvalidOperationException("安装包损坏：找不到内置文件");
            }
            return stream;
        }

        internal static string FormatSize(long value)
        {
            string[] units = { "B", "KB", "MB", "GB" };
            double size = value;
            int i = 0;
            while (size >= 1024 && i < units.Length - 1)
            {
                size /= 1024;
                i++;
            }
            return (size >= 100 ? size.ToString("0") : size.ToString("0.0")) + " " + units[i];
        }

        internal static void Install(string target, bool desktop, bool startMenu,
            Action<int, string> progress)
        {
            progress(0, "准备安装…");
            KillRunning(target);
            KillOrphanedWebView2();

            Directory.CreateDirectory(target);
            long totalBytes = 0;
            using (Stream stream = Open())
            using (ZipArchive zip = new ZipArchive(stream, ZipArchiveMode.Read))
            {
                foreach (ZipArchiveEntry entry in zip.Entries)
                {
                    totalBytes += entry.Length;
                }

                long done = 0;
                foreach (ZipArchiveEntry entry in zip.Entries)
                {
                    string name = entry.FullName.Replace('/', '\\');
                    if (name.EndsWith("\\"))
                    {
                        continue;
                    }
                    string path = Path.Combine(target, name);
                    string dir = Path.GetDirectoryName(path);
                    if (!string.IsNullOrEmpty(dir))
                    {
                        Directory.CreateDirectory(dir);
                    }
                    progress((int)Math.Min(95, done * 95 / Math.Max(1, totalBytes)),
                        "正在安装 " + name);
                    if (File.Exists(path))
                    {
                        long existing = -1;
                        try
                        {
                            existing = new FileInfo(path).Length;
                        }
                        catch
                        {
                        }
                        if (existing == entry.Length)
                        {
                            // 大小一致视为同一份文件，跳过写入，避免被占用的 dll 卡住安装
                            done += entry.Length;
                            continue;
                        }
                    }
                    ExtractWithRetry(entry, path);
                    done += entry.Length;
                }
            }

            progress(96, "写入卸载信息…");
            string uninstaller = Path.Combine(target, "uninstall.exe");
            try
            {
                WriteUninstaller(uninstaller);
            }
            catch (Exception ex)
            {
                Program.Log("写入卸载程序失败（不影响使用）: " + ex.Message);
            }

            long sizeKb = 0;
            try
            {
                foreach (FileInfo file in new DirectoryInfo(target).GetFiles("*", SearchOption.AllDirectories))
                {
                    sizeKb += file.Length;
                }
                sizeKb = sizeKb / 1024;
            }
            catch
            {
            }
            try
            {
                WriteUninstallEntry(target, sizeKb);
            }
            catch (Exception ex)
            {
                // 某些机器禁止写 Uninstall 注册表项，这不影响使用
                Program.Log("写入卸载信息失败（可忽略）: " + ex.Message);
            }

            progress(98, "创建快捷方式…");
            if (desktop)
            {
                try
                {
                    CreateShortcut(Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
                        Program.AppName + ".lnk"), target);
                }
                catch (Exception ex)
                {
                    Program.Log("创建桌面快捷方式失败（可手动创建）: " + ex.Message);
                }
            }
            if (startMenu)
            {
                try
                {
                    CreateShortcut(Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.Programs),
                        Program.AppName + ".lnk"), target);
                }
                catch (Exception ex)
                {
                    Program.Log("创建开始菜单快捷方式失败: " + ex.Message);
                }
            }
            progress(100, "完成");
        }

        /// <summary>解压单个文件，遇到占用/只读时重试几次。</summary>
        private static void ExtractWithRetry(ZipArchiveEntry entry, string path)
        {
            Exception last = null;
            for (int i = 0; i < 6; i++)
            {
                try
                {
                    if (File.Exists(path))
                    {
                        try
                        {
                            File.SetAttributes(path, FileAttributes.Normal);
                        }
                        catch
                        {
                        }
                    }
                    entry.ExtractToFile(path, true);
                    return;
                }
                catch (Exception ex)
                {
                    last = ex;
                    KillOrphanedWebView2();
                    System.Threading.Thread.Sleep(400);
                }
            }
            throw new IOException("写入失败 " + path + "：" + (last == null ? "未知错误" : last.Message));
        }

        /// <summary>杀掉父进程已经不在了的 WebView2 子进程，避免 DLL 被占用。</summary>
        private static void KillOrphanedWebView2()
        {
            try
            {
                using (System.Management.ManagementObjectSearcher searcher =
                    new System.Management.ManagementObjectSearcher(
                        "SELECT ProcessId, ParentProcessId FROM Win32_Process WHERE Name='msedgewebview2.exe'"))
                {
                    foreach (System.Management.ManagementObject item in searcher.Get())
                    {
                        int pid = Convert.ToInt32(item["ProcessId"]);
                        int parent = Convert.ToInt32(item["ParentProcessId"]);
                        bool parentAlive = false;
                        try
                        {
                            Process.GetProcessById(parent);
                            parentAlive = true;
                        }
                        catch
                        {
                        }
                        if (parentAlive)
                        {
                            continue;
                        }
                        try
                        {
                            Process.GetProcessById(pid).Kill();
                        }
                        catch
                        {
                        }
                    }
                }
            }
            catch
            {
            }
        }

        /// <summary>
        /// 把安装程序自己复制成 uninstall.exe。某些安全策略会拒绝用 File.Copy 建 exe，
        /// 这里退化成"读字节再写"，最后再退化成 .cmd。
        /// </summary>
        private static void WriteUninstaller(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.SetAttributes(path, FileAttributes.Normal);
                }
            }
            catch
            {
            }
            string source = Application.ExecutablePath;
            try
            {
                File.Copy(source, path, true);
                Program.Log("uninstaller: copy ok");
                return;
            }
            catch (Exception ex1)
            {
                Program.Log("uninstaller: copy failed (" + ex1.Message + "), trying bytes");
            }
            try
            {
                File.WriteAllBytes(path, File.ReadAllBytes(source));
                Program.Log("uninstaller: bytes ok");
                return;
            }
            catch (Exception ex2)
            {
                Program.Log("uninstaller: bytes failed (" + ex2.Message + "), fallback to cmd");
            }
            // 最后兜底：写一个批处理，功能等同
            string cmd = string.Join(Environment.NewLine, new string[]
            {
                "@echo off",
                "set DIR=%~dp0",
                "taskkill /f /im XunZai.exe >nul 2>nul",
                "reg delete \"HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\XunZai\" /f >nul 2>nul",
                "del \"%USERPROFILE%\\Desktop\\迅载.lnk\" >nul 2>nul",
                "start \"\" cmd /c \"timeout /t 1 /nobreak >nul & rmdir /s /q \"%DIR%\"\"",
                "del \"%~f0\" >nul 2>nul"
            });
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(path), "uninstall.cmd"),
                cmd, Encoding.Default);
            Program.Log("uninstaller: wrote uninstall.cmd fallback");
        }

        private static void KillRunning(string target)
        {
            try
            {
                foreach (Process process in Process.GetProcessesByName("XunZai"))
                {
                    try
                    {
                        process.Kill();
                        process.WaitForExit(3000);
                    }
                    catch
                    {
                    }
                }
            }
            catch
            {
            }
        }

        private static void WriteUninstallEntry(string target, long sizeKb)
        {
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(Program.UninstallKey))
            {
                key.SetValue("DisplayName", Program.AppName + " " + Program.Version);
                key.SetValue("DisplayVersion", Program.Version);
                key.SetValue("Publisher", Program.AppNameEn);
                key.SetValue("InstallLocation", target);
                key.SetValue("DisplayIcon", Path.Combine(target, Program.ExeName) + ",0");
                key.SetValue("UninstallString", "\"" + Path.Combine(target, "uninstall.exe") + "\"");
                key.SetValue("NoModify", 1, RegistryValueKind.DWord);
                key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                key.SetValue("EstimatedSize", (int)sizeKb, RegistryValueKind.DWord);
            }
        }

        internal static void CreateShortcut(string linkPath, string target)
        {
            Uninstaller.DeleteFile(linkPath);
            Type shellType = Type.GetTypeFromProgID("WScript.Shell");
            object shell = Activator.CreateInstance(shellType);
            object shortcut = shellType.InvokeMember("CreateShortcut",
                BindingFlags.InvokeMethod, null, shell, new object[] { linkPath });
            Type shortcutType = shortcut.GetType();
            shortcutType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, shortcut,
                new object[] { Path.Combine(target, Program.ExeName) });
            shortcutType.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, shortcut,
                new object[] { target });
            shortcutType.InvokeMember("IconLocation", BindingFlags.SetProperty, null, shortcut,
                new object[] { Path.Combine(target, Program.ExeName) + ",0" });
            shortcutType.InvokeMember("Description", BindingFlags.SetProperty, null, shortcut,
                new object[] { Program.AppName + " " + Program.Version });
            shortcutType.InvokeMember("Save", BindingFlags.InvokeMethod, null, shortcut, null);
        }
    }

    internal static class Uninstaller
    {
        internal static void Run(bool silent)
        {
            string dir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
            if (!silent)
            {
                DialogResult result = MessageBox.Show(
                    "确定要卸载 " + Program.AppName + " 吗？\n\n安装目录：" + dir
                    + "\n（下载的文件和浏览记录不会被删除）",
                    Program.AppName + " 卸载", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (result != DialogResult.Yes)
                {
                    return;
                }
            }

            try
            {
                foreach (Process process in Process.GetProcessesByName("XunZai"))
                {
                    try
                    {
                        process.Kill();
                        process.WaitForExit(3000);
                    }
                    catch
                    {
                    }
                }
            }
            catch
            {
            }

            try
            {
                Registry.CurrentUser.DeleteSubKeyTree(Program.UninstallKey, false);
            }
            catch
            {
            }

            DeleteFile(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
                Program.AppName + ".lnk"));
            DeleteFile(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs),
                Program.AppName + ".lnk"));

            // 自己删自己：交给 cmd 延迟执行
            string script = "timeout /t 1 /nobreak >nul & rmdir /s /q \"" + dir + "\"";
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = "/c " + script,
                    CreateNoWindow = true,
                    UseShellExecute = false
                });
            }
            catch
            {
            }

            if (!silent)
            {
                MessageBox.Show(Program.AppName + " 已卸载。", Program.AppName,
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }

        internal static void DeleteFile(string path)
        {
            for (int i = 0; i < 3; i++)
            {
                try
                {
                    if (!File.Exists(path))
                    {
                        return;
                    }
                    File.SetAttributes(path, FileAttributes.Normal);
                    File.Delete(path);
                    return;
                }
                catch
                {
                    System.Threading.Thread.Sleep(250);
                }
            }
        }
    }
}