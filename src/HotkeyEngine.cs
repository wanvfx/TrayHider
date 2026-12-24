using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace TrayHider
{
    /// <summary>
    /// Passive global hotkey engine. It never blocks keys, so other applications keep
    /// receiving them exactly as before; the tool only reacts to the configured trigger.
    ///
    ///   Mode 0: modifiers + key
    ///   Mode 1: an ordered key sequence (any keys, any counts)
    ///
    /// 修饰键一律用 GetAsyncKeyState 实时查询，不自己维护计数器——
    /// 计数器一旦与真实按键状态脱节（keyup 丢失 / 钩子重装 / 提权切换）就永久残留。
    /// </summary>
    internal sealed class HotkeyEngine : IDisposable
    {
        public event Action Triggered;

        public bool Enabled;
        public int Mode;
        public uint Modifiers;
        public int Key;
        public List<int> Sequence = new List<int>();
        public int WindowMs = 800;

        private KeyboardHook hook;
        private readonly List<int> buffer = new List<int>();
        private readonly List<long> stamps = new List<long>();
        private bool disposed;

        private readonly SynchronizationContext uiContext;

        // 掉线自愈：每 60 秒无条件重装一次钩子。
        // 钩子被系统超时摘除后 Installed 仍为 true，靠这个兜底；重装没有副作用
        // （修饰键走实时查询，不依赖任何内部状态）。
        private System.Windows.Forms.Timer watchdog;

        public HotkeyEngine()
        {
            uiContext = SynchronizationContext.Current;
        }

        public void Start()
        {
            if (hook == null)
            {
                hook = new KeyboardHook();
                hook.KeyDown += OnKeyDown;
            }
            if (!hook.Installed) hook.Install();
            StartWatchdog();
        }

        public void Stop()
        {
            if (hook != null) hook.Uninstall();
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            if (watchdog != null) { watchdog.Stop(); watchdog.Dispose(); watchdog = null; }
            if (hook != null) { hook.Dispose(); hook = null; }
        }

        private void StartWatchdog()
        {
            if (watchdog != null) return;
            watchdog = new System.Windows.Forms.Timer { Interval = 60000 };
            watchdog.Tick += delegate
            {
                try { if (!disposed && hook != null) hook.Reinstall(); }
                catch { }
            };
            watchdog.Start();
        }

        private void OnKeyDown(int vk)
        {
            if (!Enabled) return;

            if (Mode == 0)
            {
                if (vk != Key || !ModifiersMatch()) return;
                Fire();
                return;
            }

            if (Sequence == null || Sequence.Count == 0) return;
            long now = Stopwatch.GetTimestamp();
            if (stamps.Count > 0 &&
                (now - stamps[0]) * 1000L / Stopwatch.Frequency > WindowMs)
            {
                buffer.Clear();
                stamps.Clear();
            }
            buffer.Add(vk);
            stamps.Add(now);
            while (buffer.Count > Sequence.Count) { buffer.RemoveAt(0); stamps.RemoveAt(0); }
            if (buffer.Count != Sequence.Count) return;
            for (int i = 0; i < Sequence.Count; i++)
                if (buffer[i] != Sequence[i]) return;
            buffer.Clear();
            stamps.Clear();
            Fire();
        }

        /// <summary>
        /// 修饰键实时状态查询（GetAsyncKeyState）。返回值高位为 1 表示当前按下。
        /// 注意这里用的是 VK 码（0x11/0x12/0x10/0x5B/0x5C），
        /// 和 VirtualKeys.MOD_*（配置里的位掩码）不是一套常量。
        /// </summary>
        private bool ModifiersMatch()
        {
            if ((Modifiers & VirtualKeys.MOD_CONTROL) != 0 && !KeyIsDown(0x11)) return false;
            if ((Modifiers & VirtualKeys.MOD_ALT) != 0 && !KeyIsDown(0x12)) return false;
            if ((Modifiers & VirtualKeys.MOD_SHIFT) != 0 && !KeyIsDown(0x10)) return false;
            if ((Modifiers & VirtualKeys.MOD_WIN) != 0 && !KeyIsDown(0x5B) && !KeyIsDown(0x5C)) return false;
            return true;
        }

        private static bool KeyIsDown(int vk)
        {
            return (Native.GetAsyncKeyState(vk) & 0x8000) != 0;
        }

        /// <summary>
        /// 回调里绝不做 UI 操作：钩子回调阻塞过久会被 Windows 静默摘除。
        /// 触发一律投递回 UI 线程。
        /// </summary>
        private void Fire()
        {
            var sink = Triggered;
            if (sink == null) return;
            var ctx = uiContext;
            if (ctx != null) ctx.Post(delegate { sink(); }, null);
            else sink();
        }

        /// <summary>
        /// 自测用：走与钩子完全相同的判断路径。修饰键由 Cli 用 keybd_event 真实按下，
        /// 这样 ModifiersMatch() 才能查到真实状态。
        /// </summary>
        internal void SimulateKey(int vk) { OnKeyDown(vk); }
    }
}
