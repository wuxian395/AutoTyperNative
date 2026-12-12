using System;
using System.Runtime.InteropServices;
using System.Text;

namespace AutoTyperNative
{
    /// <summary>
    /// Windows 原生键盘输入（SendInput），与原 Python 脚本行为一致。
    /// </summary>
    internal static class NativeInput
    {
        private const uint INPUT_KEYBOARD = 1;
        private const uint KEYEVENTF_KEYUP = 0x0002;
        private const uint KEYEVENTF_UNICODE = 0x0004;

        public const ushort VK_SHIFT = 0x10;
        public const ushort VK_RETURN = 0x0D;
        public const ushort VK_TAB = 0x09;
        public const ushort VK_BACK = 0x08;
        public const ushort VK_CONTROL = 0x11;
        public const ushort VK_V = 0x56;

        [StructLayout(LayoutKind.Sequential)]
        private struct MOUSEINPUT
        {
            public int dx;
            public int dy;
            public uint mouseData;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KEYBDINPUT
        {
            public ushort wVk;
            public ushort wScan;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HARDWAREINPUT
        {
            public uint uMsg;
            public ushort wParamL;
            public ushort wParamH;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct INPUTUNION
        {
            [FieldOffset(0)] public MOUSEINPUT mi;
            [FieldOffset(0)] public KEYBDINPUT ki;
            [FieldOffset(0)] public HARDWAREINPUT hi;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct INPUT
        {
            public uint type;
            public INPUTUNION u;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint nInputs, [In] INPUT[] pInputs, int cbSize);

        [DllImport("user32.dll")]
        private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

        private static INPUT Ki(ushort vk, ushort scan, uint flags)
        {
            return new INPUT
            {
                type = INPUT_KEYBOARD,
                u = new INPUTUNION
                {
                    ki = new KEYBDINPUT
                    {
                        wVk = vk,
                        wScan = scan,
                        dwFlags = flags,
                        time = 0,
                        dwExtraInfo = IntPtr.Zero
                    }
                }
            };
        }

        private static void Send(params INPUT[] inputs)
        {
            uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf(typeof(INPUT)));
            if (sent == 0)
            {
                throw new InvalidOperationException("SendInput 失败（可能目标程序权限更高）");
            }
        }

        public static void SendVirtualKey(ushort vk)
        {
            Send(Ki(vk, 0, 0), Ki(vk, 0, KEYEVENTF_KEYUP));
        }

        public static void SendShiftVirtualKey(ushort vk)
        {
            Send(
                Ki(VK_SHIFT, 0, 0),
                Ki(vk, 0, 0),
                Ki(vk, 0, KEYEVENTF_KEYUP),
                Ki(VK_SHIFT, 0, KEYEVENTF_KEYUP));
        }

        public static void SendBackspace()
        {
            SendVirtualKey(VK_BACK);
        }

        /// <summary>
        /// 发送一个文本元素（1~2 个 UTF-16 单元），支持代理对。
        /// </summary>
        public static void SendUnicodeString(string units, bool shiftEnter)
        {
            if (units == "\n")
            {
                if (shiftEnter) SendShiftVirtualKey(VK_RETURN);
                else SendVirtualKey(VK_RETURN);
                return;
            }
            if (units == "\t")
            {
                SendVirtualKey(VK_TAB);
                return;
            }

            var inputs = new System.Collections.Generic.List<INPUT>();
            foreach (char c in units)
            {
                inputs.Add(Ki(0, c, KEYEVENTF_UNICODE));
                inputs.Add(Ki(0, c, KEYEVENTF_UNICODE | KEYEVENTF_KEYUP));
            }
            Send(inputs.ToArray());
        }

        /// <summary>
        /// 发送 Ctrl+V（剪贴板粘贴模式）。
        /// </summary>
        public static void SendCtrlV()
        {
            Send(
                Ki(VK_CONTROL, 0, 0),
                Ki(VK_V, 0, 0),
                Ki(VK_V, 0, KEYEVENTF_KEYUP),
                Ki(VK_CONTROL, 0, KEYEVENTF_KEYUP));
        }

        /// <summary>
        /// 发送单个 ASCII 字符（剪贴板模式下的 ASCII 分支）。
        /// </summary>
        public static void SendAscii(char ch)
        {
            SendAsciiKey(ch, false);
        }

        public static void SendAsciiShifted(char ch)
        {
            SendAsciiKey(ch, true);
        }

        private static void SendAsciiKey(char ch, bool shifted)
        {
            byte vk = (byte)char.ToUpperInvariant(ch);
            bool needShift = shifted || (ch >= 'A' && ch <= 'Z');
            if (needShift)
            {
                Send(
                    Ki(VK_SHIFT, 0, 0),
                    Ki(vk, 0, 0),
                    Ki(vk, 0, KEYEVENTF_KEYUP),
                    Ki(VK_SHIFT, 0, KEYEVENTF_KEYUP));
            }
            else
            {
                SendVirtualKey(vk);
            }
        }
    }
}
