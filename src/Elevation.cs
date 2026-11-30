using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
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

        // 令牌完整性级别：WindowsIdentity.Groups 会把 S-1-16-* 过滤掉，
        // 只能读 TokenInformation 的 TokenIntegrityLevel（实测提权进程的 Groups 里没有它）。
        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);
        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool GetTokenInformation(IntPtr tokenHandle, int tokenInformationClass,
                                                       IntPtr tokenInformation, int tokenInformationLength,
                                                       out int returnLength);
        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool ConvertSidToStringSid(IntPtr sid, out string sidString);
        [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();

        private const uint TOKEN_QUERY = 0x0008;
        private const int TOKEN_INTEGRITY_LEVEL = 25;   // TokenIntegrityLevel

        /// <summary>当前进程是否已经提权（完整性级别 ≥ High）。</summary>
        public static bool IsElevated
        {
            get
            {
                IntPtr token;
                if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, out token)) return false;
                try
                {
                    int need = 0;
                    GetTokenInformation(token, TOKEN_INTEGRITY_LEVEL, IntPtr.Zero, 0, out need);
                    if (need <= 0) return false;
                    IntPtr buf = Marshal.AllocHGlobal(need);
                    try
                    {
                        if (!GetTokenInformation(token, TOKEN_INTEGRITY_LEVEL, buf, need, out need)) return false;
                        IntPtr sid = Marshal.ReadIntPtr(buf);   // TOKEN_MANDATORY_LABEL.Sid
                        string s;
                        if (!ConvertSidToStringSid(sid, out s)) return false;
                        int dash = s.LastIndexOf('-');
                        int level;
                        return dash >= 0 && int.TryParse(s.Substring(dash + 1), out level) && level >= 12288;
                    }
                    finally { Marshal.FreeHGlobal(buf); }
                }
                finally { CloseHandle(token); }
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
                    // 注意：WindowsIdentity.Groups 会滤掉「仅用于拒绝」的组，而管理员的过滤令牌里
                    // BUILTIN\Administrators 正是仅拒绝组，所以必须直接读令牌的 TokenGroups。
                    return TokenHasSid("S-1-5-32-544");
                }
                catch { }
                return false;
            }
        }

        private const int TOKEN_GROUPS = 2;   // TokenGroups（含"仅用于拒绝"的组）

        /// <summary>当前进程的令牌里是否包含指定 SID（不受 deny-only 过滤影响）。</summary>
        private static bool TokenHasSid(string sidValue)
        {
            IntPtr token;
            if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, out token)) return false;
            try
            {
                int need = 0;
                GetTokenInformation(token, TOKEN_GROUPS, IntPtr.Zero, 0, out need);
                if (need <= 0) return false;
                IntPtr buf = Marshal.AllocHGlobal(need);
                try
                {
                    if (!GetTokenInformation(token, TOKEN_GROUPS, buf, need, out need)) return false;
                    int count = Marshal.ReadInt32(buf);                  // TOKEN_GROUPS.GroupCount
                    IntPtr p = IntPtr.Add(buf, IntPtr.Size);             // 之后是 SID_AND_ATTRIBUTES 数组
                    for (int i = 0; i < count; i++)
                    {
                        IntPtr sid = Marshal.ReadIntPtr(p);              // SID_AND_ATTRIBUTES.Sid
                        string s;
                        if (ConvertSidToStringSid(sid, out s) &&
                            string.Equals(s, sidValue, StringComparison.Ordinal)) return true;
                        p = IntPtr.Add(p, IntPtr.Size * 2);               // 跳过 Sid + Attributes
                    }
                    return false;
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            finally { CloseHandle(token); }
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
