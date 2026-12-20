using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace NeoLCore
{
    /// <summary>
    /// Windows 低级全局键盘 + 鼠标钩子（WH_KEYBOARD_LL / WH_MOUSE_LL），
    /// 用于可改绑的按键说话 / 静音快捷键（含鼠标侧键）。
    /// 编码：键盘为虚拟键码（VK），鼠标侧键用 VK_XBUTTON1=0x05 / VK_XBUTTON2=0x06。
    /// 须在带消息循环的 UI 线程启用；回调绝不抛异常、不吞按键。
    /// </summary>
    public sealed class GlobalInputHook : IDisposable
    {
        public const int VkXButton1 = 0x05;
        public const int VkXButton2 = 0x06;
        public const int VkEscape = 0x1B;
        public const int VkSpace = 0x20;
        public const int VkF8 = 0x77;
        public const int VkF9 = 0x78;

        private const int WhKeyboardLl = 13;
        private const int WhMouseLl = 14;
        private const int WmKeyDown = 0x0100;
        private const int WmKeyUp = 0x0101;
        private const int WmSysKeyDown = 0x0104;
        private const int WmSysKeyUp = 0x0105;
        private const int WmXButtonDown = 0x020B;
        private const int WmXButtonUp = 0x020C;

        private delegate IntPtr LowLevelProc(int nCode, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct KbdLlHookStruct
        {
            public uint vkCode;
            public uint scanCode;
            public uint flags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PointStruct
        {
            public int x;
            public int y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MouseLlHookStruct
        {
            public PointStruct pt;
            public uint mouseData;
            public uint flags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelProc lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern IntPtr GetModuleHandle(string? lpModuleName);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern uint MapVirtualKey(uint uCode, uint uMapType);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern int GetKeyNameText(int lParam, StringBuilder lpString, int nSize);

        private readonly LowLevelProc _keyboardProc;
        private readonly LowLevelProc _mouseProc;
        private IntPtr _keyboardHook = IntPtr.Zero;
        private IntPtr _mouseHook = IntPtr.Zero;
        private bool _disposed;

        /// <summary>任意键/鼠标侧键按下（参数为编码）。重复触发的键盘连发也会上报，调用方自行去重。</summary>
        public event EventHandler<int>? InputDown;
        /// <summary>任意键/鼠标侧键松开（参数为编码）。</summary>
        public event EventHandler<int>? InputUp;
        public event EventHandler<string>? HookError;

        public bool IsEnabled => _keyboardHook != IntPtr.Zero || _mouseHook != IntPtr.Zero;

        public GlobalInputHook()
        {
            _keyboardProc = KeyboardCallback;
            _mouseProc = MouseCallback;
        }

        public bool Enable()
        {
            if (_disposed) return false;
            if (_keyboardHook != IntPtr.Zero && _mouseHook != IntPtr.Zero) return true;
            try
            {
                IntPtr moduleHandle = IntPtr.Zero;
                try
                {
                    using var curProcess = Process.GetCurrentProcess();
                    using var curModule = curProcess.MainModule;
                    if (curModule != null)
                        moduleHandle = GetModuleHandle(curModule.ModuleName);
                }
                catch
                {
                    moduleHandle = IntPtr.Zero;
                }

                if (_keyboardHook == IntPtr.Zero)
                    _keyboardHook = SetWindowsHookEx(WhKeyboardLl, _keyboardProc, moduleHandle, 0);
                if (_mouseHook == IntPtr.Zero)
                    _mouseHook = SetWindowsHookEx(WhMouseLl, _mouseProc, moduleHandle, 0);

                if (_keyboardHook == IntPtr.Zero && _mouseHook == IntPtr.Zero)
                {
                    var err = Marshal.GetLastWin32Error();
                    HookError?.Invoke(this, $"全局快捷键注册失败（Win32 错误码 {err}）");
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                HookError?.Invoke(this, $"全局快捷键注册异常：{ex.Message}");
                return false;
            }
        }

        public void Disable()
        {
            try
            {
                if (_keyboardHook != IntPtr.Zero) UnhookWindowsHookEx(_keyboardHook);
            }
            catch { }
            try
            {
                if (_mouseHook != IntPtr.Zero) UnhookWindowsHookEx(_mouseHook);
            }
            catch { }
            _keyboardHook = IntPtr.Zero;
            _mouseHook = IntPtr.Zero;
        }

        private IntPtr KeyboardCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                if (nCode >= 0 && lParam != IntPtr.Zero)
                {
                    int msg = wParam.ToInt32();
                    if (msg == WmKeyDown || msg == WmSysKeyDown || msg == WmKeyUp || msg == WmSysKeyUp)
                    {
                        var info = Marshal.PtrToStructure<KbdLlHookStruct>(lParam);
                        int code = (int)info.vkCode;
                        // 左右修饰键归一到通用码，方便绑定显示
                        if (code == 0xA0 || code == 0xA1) code = 0x10; // Shift
                        else if (code == 0xA2 || code == 0xA3) code = 0x11; // Ctrl
                        else if (code == 0xA4 || code == 0xA5) code = 0x12; // Alt
                        bool isDown = msg == WmKeyDown || msg == WmSysKeyDown;
                        SafeRaise(isDown ? InputDown : InputUp, code);
                    }
                }
            }
            catch { }
            return CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
        }

        private IntPtr MouseCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                if (nCode >= 0 && lParam != IntPtr.Zero)
                {
                    int msg = wParam.ToInt32();
                    if (msg == WmXButtonDown || msg == WmXButtonUp)
                    {
                        var info = Marshal.PtrToStructure<MouseLlHookStruct>(lParam);
                        uint which = info.mouseData >> 16;
                        int code = which == 2 ? VkXButton2 : VkXButton1;
                        SafeRaise(msg == WmXButtonDown ? InputDown : InputUp, code);
                    }
                }
            }
            catch { }
            return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
        }

        private void SafeRaise(EventHandler<int>? handler, int code)
        {
            try { handler?.Invoke(this, code); } catch { }
        }

        /// <summary>把编码转成给玩家看的键名，如 F8、鼠标侧键 1、空格、W。</summary>
        public static string Describe(int code)
        {
            switch (code)
            {
                case VkXButton1: return "鼠标侧键 1";
                case VkXButton2: return "鼠标侧键 2";
                case VkSpace: return "空格";
                case 0x10: return "Shift";
                case 0x11: return "Ctrl";
                case 0x12: return "Alt";
                case 0x09: return "Tab";
                case 0x0D: return "回车";
                case VkEscape: return "Esc";
                case 0x08: return "退格";
                case 0x2E: return "Delete";
                case 0xC0: return "`";
            }
            if (code >= 0x70 && code <= 0x87) return "F" + (code - 0x6F);
            if (code >= 0x30 && code <= 0x39) return ((char)code).ToString();
            if (code >= 0x41 && code <= 0x5A) return ((char)code).ToString();
            try
            {
                uint scan = MapVirtualKey((uint)code, 0);
                if (scan != 0)
                {
                    var sb = new StringBuilder(64);
                    int len = GetKeyNameText((int)(scan << 16), sb, sb.Capacity);
                    if (len > 0) return sb.ToString();
                }
            }
            catch { }
            return "键 " + code;
        }

        /// <summary>是否为游戏常用键（WASD/空格/Shift/Ctrl/E/Q/F/R 等），绑定时提示但不阻止。</summary>
        public static bool IsCommonGameKey(int code)
        {
            switch (code)
            {
                case VkSpace:
                case 0x10: // Shift
                case 0x11: // Ctrl
                case 0x57: // W
                case 0x41: // A
                case 0x53: // S
                case 0x44: // D
                case 0x45: // E
                case 0x51: // Q
                case 0x46: // F
                case 0x52: // R
                case 0x54: // T
                case 0x09: // Tab
                    return true;
                default:
                    return false;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Disable();
        }
    }
}
