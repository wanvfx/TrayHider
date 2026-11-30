using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace TrayHider
{
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            try
            {
                return Run(args);
            }
            catch (Exception ex)
            {
                // 启动期异常会被这里接住并写日志，便于在别的机器上定位。
                try
                {
                    File.WriteAllText(
                        Path.Combine(Path.GetTempPath(), "TrayHider_startup.log"),
                        ex.ToString(), Encoding.UTF8);
                }
                catch { }
                MessageBox.Show("TrayHider 启动失败：\r\n\r\n" + ex + "\r\n\r\n日志: " +
                                Path.Combine(Path.GetTempPath(), "TrayHider_startup.log"),
                                "TrayHider", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
        }

        private static int Run(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            // 记录未处理异常，便于定位崩溃
            Application.ThreadException += delegate(object s, System.Threading.ThreadExceptionEventArgs e)
            {
                LogException("UI线程异常", e.Exception);
            };
            AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e)
            {
                LogException("未处理异常", e.ExceptionObject as Exception);
            };

            // 内部参数可能同时出现（例如提权重启时带上 --boot-start），所以遍历全部参数判断
            bool elevatedRestart = args.Any(a => string.Equals(a, Elevation.RestartArg, StringComparison.OrdinalIgnoreCase));
            bool bootStart = args.Any(a => string.Equals(a, Elevation.BootArg, StringComparison.OrdinalIgnoreCase));
            bool dropElevation = args.Any(a => string.Equals(a, Elevation.DropArg, StringComparison.OrdinalIgnoreCase));

            // 降权：先让任务计划程序以普通权限把新实例拉起来（它会等互斥体），再退出当前提权实例。
            // 必须在拿互斥体之前处理，否则新实例会被自己挡住。
            if (dropElevation)
            {
                // 命令行降权：取消「下次开机自动提权」，尝试以普通权限拉起新实例
                var s = SettingsStore.Load();
                s.AutoElevateOnStart = false;
                SettingsStore.Save(s);
                try { Elevation.TryStartNormal(); } catch { }
                return 0;
            }

            // 提权重启时，旧实例可能还占着单实例互斥体（正在退出），等一等再进。
            Mutex single = AcquireSingleInstance(elevatedRestart ? TimeSpan.FromSeconds(15) : TimeSpan.Zero);
            if (single == null)
            {
                if (!TryActivateExistingWindow())
                    MessageBox.Show("TrayHider 已经在运行（窗口在后台/托盘中）。", "TrayHider",
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                return 0;
            }
            using (single)
            {
                // 内部参数（提权重启 / 开机启动）必须在 CLI 分发之前处理，
                // 否则会掉进 switch 的 default 分支打印"未知参数"然后退出
                if (elevatedRestart || bootStart) return RunMain(bootStart);

                if (args.Length > 0)
                {
                    switch (args[0].ToLowerInvariant())
                    {
                        case "--selftest": return SelfTest.Run();
                        case "--about": return ShowAbout();
                        case "--hotkey": return ShowHotkey();
                        case "--winrules": return ShowWindowRules();
                        case "--hotkey-test": return Cli.RunHotkeyTest();
                        case "--win10-probe": return Cli.RunWin10Probe();
                        case "--list": return Cli.RunList(args);
                        case "--hide": return Cli.RunHide(args, true);
                        case "--show": return Cli.RunHide(args, false);
                        case "--restore-all": return Cli.RunRestoreAll();
                        case "--restore-hidden-windows": return Cli.RunRestoreHiddenWindows();
                        case "--export-diagnostics": return Cli.RunExportDiagnostics();
                        case "--help":
                        case "-h":
                        case "/?": return Cli.RunHelp();
                        default:
                            Console.WriteLine("未知参数: " + args[0]);
                            return Cli.RunHelp();
                    }
                }
                return RunMain(false);
            }
        }

        private static int RunMain(bool bootStarted)
        {
            Application.Run(new MainForm(SettingsStore.Load(), bootStarted));
            return 0;
        }

        /// <summary>
        /// 拿单实例互斥体。wait 非零时在规定时间内轮询重试——提权重启时
        /// 旧实例还占着互斥体（正在退出），新实例等它让出来。
        /// </summary>
        private static Mutex AcquireSingleInstance(TimeSpan wait)
        {
            DateTime until = DateTime.Now + wait;
            while (true)
            {
                bool created;
                var m = new Mutex(true, @"Local\TrayHider_SingleInstance", out created);
                if (created) return m;
                m.Dispose();
                if (DateTime.Now >= until) return null;
                Thread.Sleep(200);
            }
        }

        /// <summary>找到已有实例的窗口并显示到前台；没有可用窗口时返回 false。</summary>
        private static bool TryActivateExistingWindow()
        {
            try
            {
                string name = Process.GetCurrentProcess().ProcessName;
                foreach (Process p in Process.GetProcessesByName(name))
                {
                    if (p.Id == Process.GetCurrentProcess().Id) continue;
                    IntPtr hwnd = p.MainWindowHandle;
                    if (hwnd == IntPtr.Zero)
                    {
                        // 隐藏启动的实例主窗口句柄可能为 0，枚举它的窗口找一下
                        hwnd = FindWindowOfProcess((uint)p.Id);
                    }
                    if (hwnd == IntPtr.Zero) continue;
                    Native.ShowWindow(hwnd, 9 /* SW_RESTORE */);
                    Native.ShowWindow(hwnd, 5 /* SW_SHOW */);
                    Native.SetForegroundWindow(hwnd);
                    return true;
                }
            }
            catch { }
            return false;
        }

        private static IntPtr FindWindowOfProcess(uint processId)
        {
            IntPtr found = IntPtr.Zero;
            Native.EnumWindows(delegate(IntPtr h, IntPtr l)
            {
                uint pid;
                Native.GetWindowThreadProcessId(h, out pid);
                if (pid == processId && Native.IsWindowVisible(h) && Native.GetWindowTextLength(h) > 0)
                {
                    found = h;
                    return false;
                }
                return true;
            }, IntPtr.Zero);
            return found;
        }

        private static void LogException(string title, Exception ex)
        {
            try
            {
                File.WriteAllText(
                    Path.Combine(Path.GetTempPath(), "TrayHider_exception.log"),
                    title + "\r\n" + (ex == null ? "(null)" : ex.ToString()) + "\r\n",
                    Encoding.UTF8);
            }
            catch { }
        }

        private static int ShowAbout()
        {
            using (var form = new AboutForm())
            {
                form.StartPosition = FormStartPosition.CenterScreen;
                form.ShowDialog();
            }
            return 0;
        }

        private static int ShowHotkey()
        {
            var settings = SettingsStore.Load();
            using (var form = new HotkeyForm(settings))
            {
                form.StartPosition = FormStartPosition.CenterScreen;
                form.ShowDialog();
            }
            return 0;
        }

        private static int ShowWindowRules()
        {
            // 规则页已经并入主窗口，这里只是打开主窗口并切到该页。
            var settings = SettingsStore.Load();
            var form = new MainForm(settings);
            form.SelectTab(1);
            Application.Run(form);
            return 0;
        }
    }
}
