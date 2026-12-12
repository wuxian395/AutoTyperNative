using System;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace AutoTyperNative
{
    /// <summary>
    /// 全局 F9 热键（RegisterHotKey），对应 Python 版 pynput Listener。
    /// </summary>
    internal sealed class HotkeyManager : IDisposable
    {
        private const int WM_HOTKEY = 0x0312;
        private const int HotkeyId = 0x0001;
        private const uint VK_F9 = 0x78;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        private readonly IntPtr _handle;
        public event Action Triggered;
        public bool Registered { get; private set; }

        public HotkeyManager(IntPtr handle)
        {
            _handle = handle;
            Registered = RegisterHotKey(_handle, HotkeyId, 0, VK_F9);
        }

        public void Process(ref Message m)
        {
            if (m.Msg == WM_HOTKEY && m.WParam.ToInt32() == HotkeyId)
                Triggered?.Invoke();
        }

        public void Dispose()
        {
            if (Registered) UnregisterHotKey(_handle, HotkeyId);
        }
    }
}
