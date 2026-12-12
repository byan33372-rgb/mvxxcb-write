using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Windows.Forms;
using Microsoft.Win32;
using System.IO.Compression;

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

    // ---- v1.0.16.1：单文件安装程序支持（载荷 zip 附加在 EXE 尾部）----
    // 追加格式：<安装.exe stub> + <payload.zip> + <16 字节尾标>
    // 尾标 = ASCII "CJPAY001"(8) + payload 字节数 int64(8, 小端)。
    private const string PayloadMagic = "CJPAY001";
    private static string _payloadTempDir; // 解压临时目录（安装完成后清理）

    /// <summary>
    /// 若当前 EXE 尾部带内嵌载荷 → 解压到 %TEMP% 并把 SourceDir 指向解压结果；
    /// 否则保持 app\ 子目录布局（兼容旧的分发形式）。任何异常都静默回退 app\ 布局。
    /// </summary>
    private static void PrepareSource()
    {
        try
        {
            var exe = System.Reflection.Assembly.GetExecutingAssembly().Location;
            using (var fs = new FileStream(exe, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (fs.Length < 16) return;
                fs.Seek(-16, SeekOrigin.End);
                var trailer = new byte[16];
                fs.Read(trailer, 0, 16);
                var magic = System.Text.Encoding.ASCII.GetString(trailer, 0, 8);
                if (magic != PayloadMagic) return;
                long size = BitConverter.ToInt64(trailer, 8);
                if (size <= 0 || size > fs.Length - 16) return;
                long offset = fs.Length - 16 - size;

                var tempDir = Path.Combine(Path.GetTempPath(),
                    "ChaJianSetup_" + Guid.NewGuid().ToString("N").Substring(0, 8));
                Directory.CreateDirectory(tempDir);
                var zipPath = Path.Combine(tempDir, "payload.zip");
                fs.Seek(offset, SeekOrigin.Begin);
                using (var outFs = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    var buf = new byte[81920];
                    long remain = size;
                    while (remain > 0)
                    {
                        int n = fs.Read(buf, 0, (int)Math.Min(buf.Length, remain));
                        if (n <= 0) break;
                        outFs.Write(buf, 0, n);
                        remain -= n;
                    }
                }
                var appDir = Path.Combine(tempDir, "app");
                Directory.CreateDirectory(appDir);
                ZipFile.ExtractToDirectory(zipPath, appDir);
                File.Delete(zipPath);
                SourceDir = appDir;
                _payloadTempDir = tempDir;
            }
        }
        catch
        {
            // 载荷读取/解压失败：回退 app\ 目录布局（由 Install 的存在性校验给出话术）
        }
    }

    /// <summary>清理内嵌载荷的解压临时目录（安装完成后调用）。</summary>
    private static void CleanupPayload()
    {
        if (_payloadTempDir == null) return;
        try { Directory.Delete(_payloadTempDir, true); } catch { }
        _payloadTempDir = null;
    }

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
                Uninstall(target, HasArg(args, "/silent"));
                return;
            }

            PrepareSource(); // v1.0.16.1：单文件载荷解压（无内嵌载荷时回退 app\ 布局）

            if (HasArg(args, "/silent"))
            {
                var testMode = HasArg(args, "/test"); // /test：不建快捷方式、不写注册表（自动化验证用）
                var portableSilent = HasArg(args, "/portable"); // v1.0.17：便携模式（数据保存在安装目录 data\）
                Install(target, false, false, createStartMenu: !testMode, register: !testMode, portable: portableSilent);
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
    public static void Install(string target, bool desktopShortcut, bool launch, bool createStartMenu = true, bool register = true, bool portable = false)
    {
        if (!File.Exists(Path.Combine(SourceDir, AppExe)))
        {
            throw new InvalidOperationException(
                "安装包不完整：未找到程序文件 app\\" + AppExe + "。\n\n" +
                "如果你是在压缩包的预览窗口里直接运行的安装程序，请先关闭预览窗口：\n" +
                "  ① 下载并直接运行「单文件安装程序」（推荐，无需解压）；或\n" +
                "  ② 把压缩包「全部解压」到一个文件夹，再运行解压出来的 安装.exe。");
        }

        CleanupDotnetExtractCache(); // v1.0.17：清掉旧版本单文件解压缓存（%TEMP%\.net\ChaJian*）
        CopyDirectory(SourceDir, target, true);
        if (portable)
        {
            // v1.0.17 便携模式：exe 旁 data 目录 = 应用数据根（AppPaths 自动识别），程序与数据都随安装位置走
            Directory.CreateDirectory(Path.Combine(target, "data"));
        }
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

        CleanupPayload(); // v1.0.16.1：内嵌载荷临时目录用完即清
    }

    /// <summary>v1.0.17：清理 .NET 单文件宿主的历史解压缓存（%TEMP%\.net\ChaJian*），每次安装/卸载时执行。</summary>
    private static void CleanupDotnetExtractCache()
    {
        try
        {
            // v1.0.18：有茶间实例运行时跳过（其解压目录可能正在使用）
            if (Process.GetProcessesByName("ChaJian").Length > 0) return;
            var netRoot = Path.Combine(Path.GetTempPath(), ".net");
            if (!Directory.Exists(netRoot)) return;
            foreach (var d in Directory.GetDirectories(netRoot, "ChaJian*"))
            {
                try { Directory.Delete(d, true); } catch { }
            }
        }
        catch { }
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
                key.SetValue("DisplayVersion", "1.0.19");
                key.SetValue("Publisher", "MoJing Studio");
                key.SetValue("DisplayIcon", Path.Combine(targetDir, AppExe) + ",0");
                key.SetValue("InstallLocation", targetDir);
                key.SetValue("UninstallString", "\"" + uninstallExe + "\" /uninstall /dir=\"" + targetDir + "\"");
                key.SetValue("NoModify", 1, RegistryValueKind.DWord);
                key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            }
        }
        catch
        {
            // 注册表写入失败不影响程序可用（仅“应用和功能”不显示）
        }
    }

    /// <summary>
    /// 卸载（v1.0.18 重写）：
    /// ① 便携数据保护——安装目录存在 data（含项目/备份）时默认保留 data，只删程序文件；
    /// ② 静默模式（/uninstall /silent）全程无弹窗，按「保留数据」安全路径执行；
    /// ③ 删除队列 = 落盘 ps1 + powershell -File（Zero-Quoting 传输）：
    ///     后台等本进程退出（Wait-Process）→ 删除程序文件 → 脚本自删除。
    ///     v1.0.17 的 cmd 后台删除两处缺陷：timeout 在重定向下中止后续命令（队列不执行）；
    ///     便携模式下 rmdir 会把 data（项目）一并删除（数据丢失级）。
    /// </summary>
    private static void Uninstall(string targetDir, bool silent)
    {
        if (!Directory.Exists(targetDir))
        {
            if (!silent) MessageBox.Show("未找到安装目录：" + targetDir, AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var portableData = Path.Combine(targetDir, "data");
        var hasPortableData = Directory.Exists(portableData) &&
            (Directory.Exists(Path.Combine(portableData, "projects")) ||
             Directory.Exists(Path.Combine(portableData, "backups")) ||
             File.Exists(Path.Combine(portableData, "settings.json")) ||
             File.Exists(Path.Combine(portableData, "recents.json")));

        var defaultRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ChaJian");
        var dataNote = hasPortableData
            ? "检测到便携数据目录：\n" + portableData + "\n（项目与备份）。卸载将保留该目录，只删除程序文件。"
            : "项目数据保存在：\n" + defaultRoot + "\n卸载不会删除项目数据。";

        if (!silent)
        {
            if (MessageBox.Show("确定卸载「" + AppName + "」？\n\n" + dataNote,
                    AppName, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            {
                return;
            }
        }

        CleanupDotnetExtractCache();
        if (!silent && !hasPortableData && Directory.Exists(defaultRoot) &&
            MessageBox.Show("是否同时清理缓存文件？\n\n将删除：日志（logs）、临时文件（tmp）、浏览器缓存（webview2）。\n" +
                "项目数据（projects）与备份（backups）不受影响。",
                AppName, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
        {
            foreach (var sub in new[] { "logs", "tmp", "webview2" })
            {
                try
                {
                    var dir = Path.Combine(defaultRoot, sub);
                    if (Directory.Exists(dir)) Directory.Delete(dir, true);
                }
                catch { }
            }
        }
        else if (silent && !hasPortableData && Directory.Exists(defaultRoot))
        {
            foreach (var sub in new[] { "logs", "tmp", "webview2" })
            {
                try
                {
                    var dir = Path.Combine(defaultRoot, sub);
                    if (Directory.Exists(dir)) Directory.Delete(dir, true);
                }
                catch { }
            }
        }

        TryDelete(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), AppName + ".lnk"));
        TryDelete(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs", AppName + ".lnk"));
        try { Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, false); } catch { }

        var t = targetDir;
        var p = Process.GetCurrentProcess().Id;
        var script = "$t='" + t.Replace("'", "''") + "';$p=" + p + ";$pr=Get-Process -Id $p -ErrorAction SilentlyContinue;if($pr -and $pr.ProcessName -eq '卸载'){Wait-Process -Id $p};$kb=0;do{$kb++;Get-ChildItem -LiteralPath $t -Force -ErrorAction SilentlyContinue"
            + (hasPortableData ? " | Where-Object {$_.Name -ne 'data'}" : "")
            + " | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue;if(-not (Test-Path (Join-Path $t '卸载.exe'))){break};Start-Sleep -Milliseconds 400}while($kb -lt 15);Remove-Item -LiteralPath $t -Force -ErrorAction SilentlyContinue;Remove-Item -LiteralPath $PSCommandPath -Force -ErrorAction SilentlyContinue";
        var ps1 = Path.Combine(Path.GetTempPath(), "chajian-uninstall-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".ps1");
        File.WriteAllText(ps1, script, new System.Text.UTF8Encoding(true));
        var diag = Path.Combine(Path.GetTempPath(), "chajian-psdiag-" + Guid.NewGuid().ToString("N").Substring(0, 6) + ".txt");
        var psi = new ProcessStartInfo("powershell.exe",
            "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"" + ps1 + "\"")
        { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        var child = Process.Start(psi);
        if (child != null)
        {
            child.OutputDataReceived += (s, e) => { if (e.Data != null) { try { File.AppendAllText(diag, "OUT:" + e.Data + System.Environment.NewLine); } catch { } } };
            child.ErrorDataReceived += (s, e) => { if (e.Data != null) { try { File.AppendAllText(diag, "ERR:" + e.Data + System.Environment.NewLine); } catch { } } };
            child.BeginOutputReadLine();
            child.BeginErrorReadLine();
        }

        if (!silent)
        {
            MessageBox.Show(hasPortableData
                    ? "已卸载程序文件。\n\n你的项目数据仍保存在：\n" + portableData
                    : "已卸载。项目数据已保留：\n" + defaultRoot,
                AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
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
        private readonly CheckBox _portable;
        private readonly Button _install;

        public InstallForm(string target)
        {
            _target = target;
            Text = AppName + " 安装";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterScreen;
            MaximizeBox = false;
            MinimizeBox = false;
            ClientSize = new Size(520, 292);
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
            // v1.0.17：便携模式——数据跟程序走，不写 C 盘数据目录（AppPaths 自动识别 exe 旁 data 目录）
            _portable = new CheckBox
            {
                Text = "便携模式：数据保存在安装目录的 data 文件夹（不写入 C 盘数据目录）",
                Checked = false,
                AutoSize = true,
                Location = new Point(26, 200),
            };
            _install = new Button
            {
                Text = "开始安装",
                Width = 120,
                Height = 34,
                Location = new Point(360, 238),
                BackColor = Color.FromArgb(61, 90, 71),
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat,
            };
            _install.FlatAppearance.BorderSize = 0;
            _install.Click += (s, e) => DoInstall();

            Controls.AddRange(new Control[] { title, desc, pathLabel, pathBox, browse, dataNote, _desktop, _launch, _portable, _install });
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
                Install(target, _desktop.Checked, _launch.Checked, portable: _portable.Checked);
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