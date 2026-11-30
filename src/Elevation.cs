using System;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Windows.Forms;
using Microsoft.Win32;

namespace TrayHider
{
    /// <summary>
    /// 提权相关判定与操作。
    ///
    /// 背景：程序清单是 asInvoker（不能用 highestAvailable——那会让 HKCU\Run 的开机自启
    /// 在登录阶段被 Windows 静默跳过）。所以「拦提权窗口」改成按需提权：
    /// 用户在「窗口规则」页点「以管理员身份重新启动」，或在开机时按设置自动提权。
    /// </summary>
    internal static class Elevation
    {
        /// <summary>内部参数：新实例靠它知道「前一个实例正在退出，互斥体要让一下」。</summary>
        public const string RestartArg = "--elevated-restart";

        /// <summary>内部参数：开机启动项拉起的标记，用来区分「开机启动」和用户手动双击。</summary>
        public const string BootArg = "--boot-start";

        /// <summary>当前进程是否已经提权（令牌完整性级别 ≥ High）。</summary>
        public static bool IsElevated
        {
            get
            {
                try
                {
                    using (var id = WindowsIdentity.GetCurrent())
                    {
                        foreach (var g in id.Groups)
                        {
                            string v = g.Value;
                            if (v == null || !v.StartsWith("S-1-16-", StringComparison.Ordinal)) continue;
                            int level;
                            if (int.TryParse(v.Substring(v.LastIndexOf('-') + 1), out level))
                                return level >= 12288;   // 12288=High，16384=System
                        }
                    }
                }
                catch { }
                return false;
            }
        }

        /// <summary>
        /// 当前用户是否是管理员。注意：进程没提权时，管理员的过滤令牌里 Administrators
        /// 是「仅拒绝」组，WindowsPrincipal.IsInRole 会返回 false，所以这里直接查 SID。
        /// 它表示「这个用户有能力提权」。
        /// </summary>
        public static bool IsAdmin
        {
            get
            {
                try
                {
                    using (var id = WindowsIdentity.GetCurrent())
                    {
                        foreach (var g in id.Groups)
                        {
                            if (g == null) continue;
                            // 本地内置管理员组的 SID；过滤令牌里它是「仅拒绝」组，所以只能查 SID
                            if (string.Equals(g.Value, "S-1-5-32-544", StringComparison.Ordinal)) return true;
                        }
                    }
                }
                catch { }
                return false;
            }
        }

        /// <summary>
        /// 能不能「静默」提权：UAC 开着，且管理员的同意提示设为「直接提升，不提示」。
        /// 只有满足这个条件才允许「开机自动提权」——否则每次登录都会弹 UAC 同意框。
        /// </summary>
        public static bool CanElevateSilently()
        {
            try
            {
                using (var k = Registry.LocalMachine.OpenSubKey(
                    @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System"))
                {
                    if (k == null) return false;
                    object lua = k.GetValue("EnableLUA");
                    if (lua == null || Convert.ToInt32(lua) == 0) return false;   // UAC 关闭时提权请求会被拒
                    object consent = k.GetValue("ConsentPromptBehaviorAdmin");
                    int c = consent == null ? 2 : Convert.ToInt32(consent);
                    return c == 0;   // 0 = 直接提升，不提示
                }
            }
            catch { return false; }
        }

        /// <summary>开机自动提权的前提：现在没提权、是管理员、且能静默提权。</summary>
        public static bool CanAutoElevate()
        {
            return !IsElevated && IsAdmin && CanElevateSilently();
        }

        /// <summary>
        /// 以管理员身份重新启动本程序。
        /// onFailure：把失败写进运行日志（正常路径会 Exit，来不及写）。
        /// 成功返回 true，调用方应退出当前实例把单实例互斥体让出来。
        /// </summary>
        public static bool TryRestartElevated(string extraArgs, Action<string> onFailure)
        {
            try
            {
                var info = new ProcessStartInfo(Application.ExecutablePath)
                {
                    UseShellExecute = true,
                    Verb = "runas",
                    WorkingDirectory = Path.GetDirectoryName(Application.ExecutablePath),
                };
                if (!string.IsNullOrEmpty(extraArgs)) info.Arguments = extraArgs;
                using (Process p = Process.Start(info)) { }
                return true;
            }
            catch (Exception ex)
            {
                if (onFailure != null) onFailure(ex.GetType().Name + ": " + ex.Message);
                MessageBox.Show(null,
                    "以管理员身份重新启动失败：" + ex.Message + "\r\n\r\n" +
                    "如果系统弹出了 UAC 提示，请点击「是」。",
                    "TrayHider", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }
        }

        /// <summary>以管理员身份重新启动本程序（失败只弹提示）。</summary>
        public static bool TryRestartElevated(string extraArgs)
        {
            return TryRestartElevated(extraArgs, null);
        }
    }
}
