using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Windows.Forms;
using Microsoft.Win32;

/// <summary>
/// 茶间 安装器（v0.7.0 · 当前用户安装，无需管理员）。
/// 用法：
///   安装.exe                 图形界面安装
///   安装.exe /silent [/dir=D:\Path]   静默安装（可选目标目录）
///   安装.exe /uninstall      卸载（删除程序文件与快捷方式，保留项目数据）
/// </summary>
static class MojingSetup
{
    private const string AppName = "茶间";
    private const string AppExe = "ChaJian.exe";
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\ChaJian";
    private const string WebView2Client = @"{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}";

    private static string DefaultTarget = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Programs", "ChaJian");

    private static string SourceDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "app");

    [STAThread]
    private static void Main(string[] args)
    {
        try
        {
            var target = DefaultTarget;
            foreach (var a in args)
            {
                if (a.StartsWith("/dir=", StringComparison.OrdinalIgnoreCase) && a.Length > 5)
                {
                    target = a.Substring(5).Trim('"');
                }
            }

            if (HasArg(args, "/uninstall"))
            {
                Uninstall(target);
                return;
            }

            if (HasArg(args, "/silent"))
            {
                var testMode = HasArg(args, "/test"); // /test：不建快捷方式、不写注册表（自动化验证用）
                Install(target, false, false, createStartMenu: !testMode, register: !testMode);
                return;
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new InstallForm(target));
        }
        catch (Exception ex)
        {
            if (HasArg(args, "/silent"))
            {
                try
                {
                    File.WriteAllText(
                        Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "install-error.log"),
                        DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "\n" + ex.ToString());
                }
                catch { }
                Environment.Exit(1);
            }
            MessageBox.Show("安装失败：\n" + ex.Message, AppName, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private static bool HasArg(string[] args, string name)
    {
        foreach (var a in args)
        {
            if (a.Equals(name, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>执行安装：复制程序 → 确保 WebView2 → 快捷方式 → 卸载注册。</summary>
    public static void Install(string target, bool desktopShortcut, bool launch, bool createStartMenu = true, bool register = true)
    {
        if (!File.Exists(Path.Combine(SourceDir, AppExe)))
        {
            throw new InvalidOperationException("安装包不完整：缺少 app\\" + AppExe + "，请重新解压后再安装。");
        }

        CopyDirectory(SourceDir, target, true);
        EnsureWebView2();

        if (desktopShortcut)
        {
            CreateShortcut(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), AppName + ".lnk"), target);
        }
        if (createStartMenu)
        {
            var startMenuDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs");
            CreateShortcut(Path.Combine(startMenuDir, AppName + ".lnk"), target);
        }
        if (register)
        {
            RegisterUninstall(target);
        }

        if (launch)
        {
            Process.Start(new ProcessStartInfo(Path.Combine(target, AppExe)) { WorkingDirectory = target, UseShellExecute = true });
        }
    }

    /// <summary>目录复制（覆盖安装）；跳过无法复制的文件并给出提示。</summary>
    private static void CopyDirectory(string source, string target, bool overwrite)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.GetFiles(source))
        {
            var name = Path.GetFileName(file);
            var dest = Path.Combine(target, name);
            try
            {
                File.Copy(file, dest, overwrite);
            }
            catch (IOException)
            {
                // 目标文件被占用（程序正在运行）：提示用户关闭后重试
                throw new IOException("文件被占用：" + name + "\n请先关闭正在运行的茶间后重试。");
            }
        }
        foreach (var dir in Directory.GetDirectories(source))
        {
            CopyDirectory(dir, Path.Combine(target, Path.GetFileName(dir)), overwrite);
        }
    }

    /// <summary>检测 WebView2 Runtime；缺失时运行随包安装器（静默）。</summary>
    private static void EnsureWebView2()
    {
        if (HasWebView2()) return;
        var bootstrapper = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "MicrosoftEdgeWebView2Setup.exe");
        if (!File.Exists(bootstrapper))
        {
            return; // 无安装器时跳过；程序启动会给出缺失提示
        }
        var p = Process.Start(new ProcessStartInfo(bootstrapper, "/silent /install")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        });
        if (p != null)
        {
            p.WaitForExit(180000);
        }
    }

    private static bool HasWebView2()
    {
        return HasWebView2Key(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\" + WebView2Client)
            || HasWebView2Key(Registry.LocalMachine, @"SOFTWARE\Microsoft\EdgeUpdate\Clients\" + WebView2Client)
            || HasWebView2Key(Registry.CurrentUser, @"SOFTWARE\Microsoft\EdgeUpdate\Clients\" + WebView2Client);
    }

    private static bool HasWebView2Key(RegistryKey root, string path)
    {
        try
        {
            using (var key = root.OpenSubKey(path))
            {
                var pv = key == null ? null : key.GetValue("pv") as string;
                return !string.IsNullOrEmpty(pv) && pv != "0.0.0.0";
            }
        }
        catch
        {
            return false;
        }
    }

    /// <summary>创建快捷方式（WScript.Shell，无额外依赖）。</summary>
    private static void CreateShortcut(string lnkPath, string targetDir)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(lnkPath));
        var shellType = Type.GetTypeFromProgID("WScript.Shell");
        var shell = Activator.CreateInstance(shellType);
        var shortcut = shellType.InvokeMember("CreateShortcut", System.Reflection.BindingFlags.InvokeMethod, null, shell, new object[] { lnkPath });
        var scType = shortcut.GetType();
        scType.InvokeMember("TargetPath", System.Reflection.BindingFlags.SetProperty, null, shortcut, new object[] { Path.Combine(targetDir, AppExe) });
        scType.InvokeMember("WorkingDirectory", System.Reflection.BindingFlags.SetProperty, null, shortcut, new object[] { targetDir });
        scType.InvokeMember("IconLocation", System.Reflection.BindingFlags.SetProperty, null, shortcut, new object[] { Path.Combine(targetDir, AppExe) + ",0" });
        scType.InvokeMember("Description", System.Reflection.BindingFlags.SetProperty, null, shortcut, new object[] { "茶间 · 离线小说写作软件" });
        scType.InvokeMember("Save", System.Reflection.BindingFlags.InvokeMethod, null, shortcut, null);
    }

    /// <summary>写入“应用和功能”卸载项；卸载程序复制为安装目录下的 卸载.exe。</summary>
    private static void RegisterUninstall(string targetDir)
    {
        try
        {
            var self = System.Reflection.Assembly.GetExecutingAssembly().Location;
            var uninstallExe = Path.Combine(targetDir, "卸载.exe");
            if (!string.Equals(self, uninstallExe, StringComparison.OrdinalIgnoreCase))
            {
                File.Copy(self, uninstallExe, true);
            }
            using (var key = Registry.CurrentUser.CreateSubKey(UninstallKey))
            {
                key.SetValue("DisplayName", AppName);
                key.SetValue("DisplayVersion", "1.0.16");
                key.SetValue("Publisher", "MoJing Studio");
                key.SetValue("DisplayIcon", Path.Combine(targetDir, AppExe) + ",0");
                key.SetValue("InstallLocation", targetDir);
                key.SetValue("UninstallString", "\"" + uninstallExe + "\" /uninstall");
                key.SetValue("NoModify", 1, RegistryValueKind.DWord);
                key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            }
        }
        catch
        {
            // 注册表写入失败不影响程序可用（仅“应用和功能”不显示）
        }
    }

    /// <summary>卸载：删除快捷方式与注册项，延迟删除安装目录（保留用户项目数据）。</summary>
    private static void Uninstall(string targetDir)
    {
        if (!Directory.Exists(targetDir))
        {
            MessageBox.Show("未找到安装目录：" + targetDir, AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (MessageBox.Show("确定卸载「" + AppName + "」？\n\n项目数据保存在：\n" +
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ChaJian") +
                "\n卸载不会删除项目数据。", AppName, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
        {
            return;
        }
        TryDelete(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), AppName + ".lnk"));
        TryDelete(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs", AppName + ".lnk"));
        try { Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, false); } catch { }
        // 自身可能正在安装目录中运行：用 cmd 延迟删除
        var cmd = "timeout /t 2 /nobreak >nul & rmdir /s /q \"" + targetDir + "\"";
        Process.Start(new ProcessStartInfo("cmd.exe", "/c " + cmd) { CreateNoWindow = true, UseShellExecute = false });
        MessageBox.Show("已卸载。项目数据已保留。", AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    /// <summary>简洁安装向导：显示目标目录 + 桌面快捷方式勾选。</summary>
    private sealed class InstallForm : Form
    {
        private readonly string _target;
        private readonly TextBox _pathBox;
        private readonly CheckBox _desktop;
        private readonly CheckBox _launch;
        private readonly Button _install;

        public InstallForm(string target)
        {
            _target = target;
            Text = AppName + " 安装";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterScreen;
            MaximizeBox = false;
            MinimizeBox = false;
            ClientSize = new Size(520, 260);
            BackColor = Color.FromArgb(250, 248, 243);
            Font = new Font("Microsoft YaHei UI", 9F);

            var title = new Label
            {
                Text = "安装 茶间",
                Font = new Font("Microsoft YaHei UI", 15F, FontStyle.Bold),
                ForeColor = Color.FromArgb(57, 58, 54),
                AutoSize = true,
                Location = new Point(24, 22),
            };
            var desc = new Label
            {
                Text = "离线小说写作软件 · 可自选安装磁盘（当前用户安装，无需管理员权限）",
                ForeColor = Color.FromArgb(129, 121, 110),
                AutoSize = true,
                Location = new Point(26, 60),
            };
            var pathLabel = new Label
            {
                Text = "安装位置（可切换到其他磁盘；建议使用当前用户可写的文件夹）：",
                AutoSize = true,
                Location = new Point(26, 92),
            };
            var pathBox = new TextBox
            {
                Text = _target,
                ReadOnly = false,
                Width = 372,
                Location = new Point(26, 116),
                BackColor = Color.White,
            };
            _pathBox = pathBox;
            var browse = new Button
            {
                Text = "浏览…",
                Width = 78,
                Height = 24,
                Location = new Point(404, 115),
                BackColor = Color.White,
                FlatStyle = FlatStyle.System,
            };
            browse.Click += (s, e) =>
            {
                using (var dlg = new FolderBrowserDialog
                {
                    Description = "选择安装位置（可选择任意磁盘上的文件夹）",
                    ShowNewFolderButton = true,
                    SelectedPath = Directory.Exists(pathBox.Text)
                        ? pathBox.Text
                        : Path.GetDirectoryName(pathBox.Text.TrimEnd('\\', '/')),
                })
                {
                    if (dlg.ShowDialog(this) == DialogResult.OK)
                    {
                        pathBox.Text = dlg.SelectedPath;
                    }
                }
            };
            var dataNote = new Label
            {
                Text = "项目数据默认保存在 %LOCALAPPDATA%\\ChaJian，卸载不会删除。",
                ForeColor = Color.FromArgb(129, 121, 110),
                AutoSize = true,
                Location = new Point(26, 148),
            };
            _desktop = new CheckBox
            {
                Text = "创建桌面快捷方式",
                Checked = true,
                AutoSize = true,
                Location = new Point(26, 176),
            };
            _launch = new CheckBox
            {
                Text = "安装完成后启动",
                Checked = true,
                AutoSize = true,
                Location = new Point(210, 176),
            };
            _install = new Button
            {
                Text = "开始安装",
                Width = 120,
                Height = 34,
                Location = new Point(360, 208),
                BackColor = Color.FromArgb(61, 90, 71),
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat,
            };
            _install.FlatAppearance.BorderSize = 0;
            _install.Click += (s, e) => DoInstall();

            Controls.AddRange(new Control[] { title, desc, pathLabel, pathBox, browse, dataNote, _desktop, _launch, _install });
        }

        private void DoInstall()
        {
            var target = (_pathBox.Text ?? string.Empty).Trim().Trim('"');
            if (target.Length == 0)
            {
                MessageBox.Show("请选择安装位置。", AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            try
            {
                target = Path.GetFullPath(target);
            }
            catch (Exception)
            {
                MessageBox.Show("安装路径无效，请重新选择。", AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            // 防止把程序装进安装包自身目录（复制会递归/污染源包）
            var baseDir = Path.GetFullPath(AppDomain.CurrentDomain.BaseDirectory);
            if (target.TrimEnd('\\').StartsWith(baseDir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            {
                MessageBox.Show("请不要安装到安装包自身目录，请选择其他文件夹。", AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            // 磁盘空间检查（程序约 100MB，预留 200MB）
            try
            {
                var root = Path.GetPathRoot(target);
                if (!string.IsNullOrEmpty(root))
                {
                    var free = new DriveInfo(root).AvailableFreeSpace;
                    if (free < 200L * 1024 * 1024)
                    {
                        MessageBox.Show("所选磁盘可用空间不足 200MB，请更换位置。", AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        return;
                    }
                }
            }
            catch
            {
                // 空间读取失败不阻断安装
            }

            _install.Enabled = false;
            _install.Text = "正在安装…";
            Cursor = Cursors.WaitCursor;
            try
            {
                Directory.CreateDirectory(target);
                Install(target, _desktop.Checked, _launch.Checked);
                Cursor = Cursors.Default;
                MessageBox.Show("安装完成！\n\n程序位置：" + target +
                    (_desktop.Checked ? "\n桌面快捷方式已创建。" : ""), AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                Close();
            }
            catch (UnauthorizedAccessException)
            {
                Cursor = Cursors.Default;
                MessageBox.Show("该文件夹没有写入权限，请选择其他位置（例如 D:\\茶间 或默认的用户目录）。",
                    AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                _install.Enabled = true;
                _install.Text = "开始安装";
            }
            catch (Exception ex)
            {
                Cursor = Cursors.Default;
                MessageBox.Show("安装失败：\n" + ex.Message, AppName, MessageBoxButtons.OK, MessageBoxIcon.Error);
                _install.Enabled = true;
                _install.Text = "开始安装";
            }
        }
    }
}