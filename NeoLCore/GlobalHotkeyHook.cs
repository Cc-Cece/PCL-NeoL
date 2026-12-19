using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace NeoLCore
{
    /// <summary>
    /// Windows 低级全局键盘钩子（WH_KEYBOARD_LL），用于全局按键说话（默认 F8）。
    /// 须在带有消息循环的 UI 线程中启用；钩子安装或回调失败均不抛出崩溃异常。
    /// </summary>
    public sealed class GlobalHotkeyHook : IDisposable
    {
        public const int VkF8 = 0x77;
        public const int VkLeftAlt = 0xA4;

        private const int WhKeyboardLl = 13;
        private const int WmKeyDown = 0x0100;
        private const int WmKeyUp = 0x0101;
        private const int WmSysKeyDown = 0x0104;
        private const int WmSysKeyUp = 0x0105;

        private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct KbdLlHookStruct
        {
            public uint vkCode;
            public uint scanCode;
            public uint flags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern IntPtr GetModuleHandle(string? lpModuleName);

        // 保持委托实例字段引用，避免被 GC 回收导致非托管回调崩溃
        private readonly LowLevelKeyboardProc _proc;
        private IntPtr _hookHandle = IntPtr.Zero;
        private volatile int _targetVirtualKey;
        private volatile bool _isKeyDown;
        private bool _disposed;

        public event EventHandler? HotkeyDown;
        public event EventHandler? HotkeyUp;
        public event EventHandler<string>? HookError;

        public bool IsEnabled => _hookHandle != IntPtr.Zero;

        public int TargetVirtualKey
        {
            get => _targetVirtualKey;
            set
            {
                if (_targetVirtualKey == value) return;
                _targetVirtualKey = value;
                if (_isKeyDown)
                {
                    _isKeyDown = false;
                    SafeRaise(HotkeyUp);
                }
            }
        }

        public GlobalHotkeyHook(int virtualKey = VkF8)
        {
            _targetVirtualKey = virtualKey;
            _proc = HookCallback;
        }

        /// <summary>
        /// 安装全局键盘钩子。失败时返回 false 并通过 HookError 上报，不抛异常。
        /// </summary>
        public bool Enable()
        {
            if (_disposed) return false;
            if (_hookHandle != IntPtr.Zero) return true;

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

                _hookHandle = SetWindowsHookEx(WhKeyboardLl, _proc, moduleHandle, 0);
                if (_hookHandle == IntPtr.Zero)
                {
                    var err = Marshal.GetLastWin32Error();
                    HookError?.Invoke(this, $"全局热键注册失败（Win32 错误码 {err}）");
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                _hookHandle = IntPtr.Zero;
                HookError?.Invoke(this, $"全局热键注册异常：{ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// 卸载全局键盘钩子。
        /// </summary>
        public void Disable()
        {
            var handle = _hookHandle;
            _hookHandle = IntPtr.Zero;

            if (_isKeyDown)
            {
                _isKeyDown = false;
                SafeRaise(HotkeyUp);
            }

            if (handle == IntPtr.Zero) return;

            try
            {
                UnhookWindowsHookEx(handle);
            }
            catch
            {
            }
        }

        private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                if (nCode >= 0 && lParam != IntPtr.Zero)
                {
                    int msg = wParam.ToInt32();
                    if (msg == WmKeyDown || msg == WmSysKeyDown || msg == WmKeyUp || msg == WmSysKeyUp)
                    {
                        var info = Marshal.PtrToStructure<KbdLlHookStruct>(lParam);
                        if ((int)info.vkCode == _targetVirtualKey)
                        {
                            bool isDown = msg == WmKeyDown || msg == WmSysKeyDown;
                            if (isDown && !_isKeyDown)
                            {
                                _isKeyDown = true;
                                SafeRaise(HotkeyDown);
                            }
                            else if (!isDown && _isKeyDown)
                            {
                                _isKeyDown = false;
                                SafeRaise(HotkeyUp);
                            }
                        }
                    }
                }
            }
            catch
            {
                // 钩子回调中绝不向外抛异常
            }

            return CallNextHookEx(_hookHandle, nCode, wParam, lParam);
        }

        private void SafeRaise(EventHandler? handler)
        {
            try
            {
                handler?.Invoke(this, EventArgs.Empty);
            }
            catch
            {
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
