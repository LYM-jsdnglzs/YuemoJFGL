using System.IO;
using System.Runtime.InteropServices;

namespace 月末机房管理.Core;

public static class NativeMethods
{
    public const int WH_KEYBOARD_LL = 13;
    public const int WH_MOUSE_LL = 14;
    public const int WM_KEYDOWN = 0x0100;
    public const int WM_SYSKEYDOWN = 0x0104;
    public const int WM_MOUSEMOVE = 0x0200;
    public const int WM_LBUTTONDOWN = 0x0201;
    public const int WM_LBUTTONUP = 0x0202;
    public const int WM_RBUTTONDOWN = 0x0204;
    public const int WM_RBUTTONUP = 0x0205;
    public const int WM_MBUTTONDOWN = 0x0207;
    public const int WM_MBUTTONUP = 0x0208;
    public const int WM_MOUSEWHEEL = 0x020A;
    public const int WM_LBUTTONDBLCLK = 0x0203;

    public delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    public static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern bool BlockInput(bool fBlockIt);

    [DllImport("user32.dll")]
    public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    public static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    public static extern IntPtr GetDesktopWindow();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr GetModuleHandle(string lpModuleName);

    [DllImport("user32.dll")]
    public static extern bool SystemParametersInfo(uint uiAction, uint uiParam, ref RECT pvParam, uint fWinIni);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool SystemParametersInfo(uint uiAction, uint uiParam, IntPtr pvParam, uint fWinIni);

    [DllImport("user32.dll")]
    public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    public static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    public static extern bool SetCursorPos(int X, int Y);

    [DllImport("user32.dll")]
    public static extern void mouse_event(uint dwFlags, uint dx, uint dy, uint dwData, UIntPtr dwExtraInfo);

    [DllImport("user32.dll")]
    public static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

    [DllImport("user32.dll")]
    public static extern uint MapVirtualKey(uint uCode, uint uMapType);

    [DllImport("user32.dll")]
    public static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    public static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll")]
    public static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    public static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("kernel32.dll")]
    public static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll")]
    public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll")]
    public static extern bool ClipCursor(ref RECT lpRect);

    [DllImport("user32.dll")]
    public static extern bool ClipCursor(IntPtr lpRect);

    [DllImport("user32.dll")]
    public static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern IntPtr GetDlgItem(IntPtr hDlg, int nIDDlgItem);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder lpString, int nMaxCount);

    public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT
    {
        public int X, Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MSLLHOOKSTRUCT
    {
        public POINT pt;
        public uint mouseData;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    public const int GWL_EXSTYLE = -20;
    public const int WS_EX_TOPMOST = 0x00000008;
    public const int WS_EX_TOOLWINDOW = 0x00000080;
    public const int WS_EX_NOACTIVATE = 0x08000000;
    public const int WS_EX_TRANSPARENT = 0x00000020;

    public static readonly IntPtr HWND_TOPMOST = new(-1);
    public const uint SWP_NOSIZE = 0x0001;
    public const uint SWP_NOMOVE = 0x0002;
    public const uint SWP_NOACTIVATE = 0x0010;
    public const uint SWP_SHOWWINDOW = 0x0040;
    public const uint SWP_FRAMECHANGED = 0x0020;
}

/// <summary>
/// 低级键盘/鼠标钩子，用于广播或演示时把教师的键鼠操作转发给学生端；
/// 同时负责严格模式/强制全屏下的热键屏蔽，以及 L+Y+M 紧急退出后门。
/// </summary>
public sealed class InputForwarder : IDisposable
{
    private const uint VkL = 0x4C;
    private const uint VkY = 0x59;
    private const uint VkM = 0x4D;

    private readonly NativeMethods.HookProc _keyboardProc;
    private readonly NativeMethods.HookProc _mouseProc;
    private IntPtr _keyboardHook;
    private IntPtr _mouseHook;
    private bool _disposed;
    private readonly HashSet<uint> _pressed = new();
    private readonly object _backdoorLock = new();
    private System.Threading.Timer? _backdoorTimer;
    private bool _backdoorFired;

    public event Action<int, bool, bool>? KeyEvent;       // vk, down, extended
    public event Action<int, int, int, int>? MouseMove;    // x, y, screenWidth, screenHeight
    public event Action<int, bool>? MouseButton;          // button (0 left, 1 right, 2 middle), down
    public event Action<int>? MouseWheel;                 // delta
    /// <summary>后门：同时按住 L、Y、M 三个键（不多不少）时触发。</summary>
    public event Action? EmergencyExitRequested;

    public bool Enabled
    {
        get => _enabled;
        set
        {
            _enabled = value;
            if (value) Hook(); else Unhook();
        }
    }
    /// <summary>严格模式下屏蔽退出类热键（Alt+F4、Win 键、Ctrl+Shift+Esc、Alt+Tab）。</summary>
    public bool BlockEscapeKeys { get; set; }

    private bool _enabled;

    public InputForwarder()
    {
        _keyboardProc = KeyboardProc;
        _mouseProc = MouseProc;
    }

    private void Hook()
    {
        if (_keyboardHook != IntPtr.Zero) return;
        try
        {
            var hMod = NativeMethods.GetModuleHandle(System.Diagnostics.Process.GetCurrentProcess().MainModule?.ModuleName ?? "月末机房管理");
            _keyboardHook = NativeMethods.SetWindowsHookEx(NativeMethods.WH_KEYBOARD_LL, _keyboardProc, hMod, 0);
            _mouseHook = NativeMethods.SetWindowsHookEx(NativeMethods.WH_MOUSE_LL, _mouseProc, hMod, 0);
        }
        catch
        {
            // 忽略
        }
    }

    private void Unhook()
    {
        if (_keyboardHook != IntPtr.Zero)
        {
            NativeMethods.UnhookWindowsHookEx(_keyboardHook);
            _keyboardHook = IntPtr.Zero;
        }
        if (_mouseHook != IntPtr.Zero)
        {
            NativeMethods.UnhookWindowsHookEx(_mouseHook);
            _mouseHook = IntPtr.Zero;
        }
    }

    private IntPtr KeyboardProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var info = Marshal.PtrToStructure<NativeMethods.KBDLLHOOKSTRUCT>(lParam);
            var msg = wParam.ToInt32();
            var down = msg == NativeMethods.WM_KEYDOWN || msg == NativeMethods.WM_SYSKEYDOWN;
            var up = msg == 0x0101 || msg == 0x0105; // WM_KEYUP / WM_SYSKEYUP

            // 记录当前按下的键（不受 BlockEscapeKeys 影响），用于后门判断
            lock (_backdoorLock)
            {
                if (down) _pressed.Add(info.vkCode);
                else if (up) _pressed.Remove(info.vkCode);
            }
            CheckBackdoor(down);

            if (BlockEscapeKeys && down && IsBlockedEscapeKey(info.vkCode))
            {
                // 严格模式 / 强制全屏：吞掉退出类热键，不传给系统
                return (IntPtr)1;
            }
            if (_enabled)
            {
                var extended = (info.flags & 0x01) != 0;
                try { KeyEvent?.Invoke((int)info.vkCode, down, extended); } catch { }
            }
        }
        return NativeMethods.CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
    }

    /// <summary>
    /// 后门判断：当前按下的键必须“恰好”是 L、Y、M 三个（多一个少一个都不行）。
    /// 第三个键按下后延迟 150ms 复核，防止“L+Y+M+其他键”同时按下时误触发。
    /// </summary>
    private void CheckBackdoor(bool down)
    {
        lock (_backdoorLock)
        {
            var hasAll = _pressed.Contains(VkL) && _pressed.Contains(VkY) && _pressed.Contains(VkM);
            if (!hasAll)
            {
                _backdoorFired = false;
                return;
            }
            if (!down || _backdoorFired || _pressed.Count != 3) return;
            _backdoorTimer ??= new System.Threading.Timer(_ => VerifyBackdoor(), null, Timeout.Infinite, Timeout.Infinite);
            _backdoorTimer.Change(150, Timeout.Infinite);
        }
    }

    private void VerifyBackdoor()
    {
        bool fire;
        lock (_backdoorLock)
        {
            // 多一个键都不行：复核时按下的键仍然必须正好是这 3 个
            fire = !_backdoorFired && _pressed.Count == 3
                && _pressed.Contains(VkL) && _pressed.Contains(VkY) && _pressed.Contains(VkM);
            if (fire)
            {
                // 少一个键都不行：三个键必须都真实处于按下状态
                fire = (NativeMethods.GetAsyncKeyState((int)VkL) & 0x8000) != 0
                    && (NativeMethods.GetAsyncKeyState((int)VkY) & 0x8000) != 0
                    && (NativeMethods.GetAsyncKeyState((int)VkM) & 0x8000) != 0;
            }
            if (fire) _backdoorFired = true;
        }
        if (fire)
        {
            try { EmergencyExitRequested?.Invoke(); } catch { }
        }
    }

    /// <summary>
    /// 严格模式 / 强制全屏下只拦截与“退出、关闭、切走、打开系统管理入口”相关的热键：
    /// Alt+F4、Ctrl+Esc、Alt+Esc、Ctrl+Shift+Esc、Alt+Tab、Win+Tab、Win+D、Win+L、Win+R、Win+X。
    /// 单独按 Win、Esc、Shift、Ctrl、Alt，以及 Ctrl+C / Ctrl+V / Alt+Shift+... 等与退出关闭无关的
    /// 按键或组合键一律放行，避免影响正常输入和快捷键。
    /// </summary>
    private bool IsBlockedEscapeKey(uint vk)
    {
        bool alt = _pressed.Contains(0x12) || _pressed.Contains(0xA4) || _pressed.Contains(0xA5);
        bool ctrl = _pressed.Contains(0x11) || _pressed.Contains(0xA2) || _pressed.Contains(0xA3);
        bool win = _pressed.Contains(0x5B) || _pressed.Contains(0x5C);
        return vk switch
        {
            0x73 => alt,        // Alt+F4：关闭窗口
            0x1B => ctrl || alt,// Ctrl+Esc（开始菜单）、Alt+Esc、Ctrl+Shift+Esc（任务管理器）
            0x09 => alt || win, // Alt+Tab / Alt+Shift+Tab（切换窗口）、Win+Tab（任务视图）
            0x44 => win,        // Win+D：显示桌面
            0x4C => win,        // Win+L：锁定计算机
            0x52 => win,        // Win+R：运行（可启动任务管理器/命令行）
            0x58 => win,        // Win+X：电源/高级用户菜单
            _ => false,
        };
    }

    private IntPtr MouseProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && _enabled)
        {
            var info = Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam);
            var msg = wParam.ToInt32();
            try
            {
                var sw = System.Windows.Forms.Screen.PrimaryScreen?.Bounds.Width ?? 1920;
                var sh = System.Windows.Forms.Screen.PrimaryScreen?.Bounds.Height ?? 1080;
                switch (msg)
                {
                    case NativeMethods.WM_MOUSEMOVE:
                        MouseMove?.Invoke(info.pt.X, info.pt.Y, sw, sh);
                        break;
                    case NativeMethods.WM_LBUTTONDOWN:
                        MouseButton?.Invoke(0, true);
                        break;
                    case NativeMethods.WM_LBUTTONUP:
                        MouseButton?.Invoke(0, false);
                        break;
                    case NativeMethods.WM_RBUTTONDOWN:
                        MouseButton?.Invoke(1, true);
                        break;
                    case NativeMethods.WM_RBUTTONUP:
                        MouseButton?.Invoke(1, false);
                        break;
                    case NativeMethods.WM_MBUTTONDOWN:
                        MouseButton?.Invoke(2, true);
                        break;
                    case NativeMethods.WM_MBUTTONUP:
                        MouseButton?.Invoke(2, false);
                        break;
                    case NativeMethods.WM_MOUSEWHEEL:
                        MouseWheel?.Invoke((short)((info.mouseData >> 16) & 0xFFFF));
                        break;
                }
            }
            catch { }
        }
        return NativeMethods.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _enabled = false;
        try { _backdoorTimer?.Dispose(); } catch { }
        Unhook();
    }
}

public static class InputInjector
{
    public static void InjectKey(int vk, bool down, bool extended)
    {
        var scan = NativeMethods.MapVirtualKey((uint)vk, 0);
        var flags = (uint)(down ? 0 : 2);
        if (extended) flags |= 1;
        NativeMethods.keybd_event((byte)vk, (byte)scan, flags, UIntPtr.Zero);
    }

    public static void InjectMouseButton(int button, bool down)
    {
        uint flag = button switch
        {
            0 => down ? 0x0002u : 0x0004u,
            1 => down ? 0x0008u : 0x0010u,
            2 => down ? 0x0020u : 0x0040u,
            _ => 0u,
        };
        if (flag != 0) NativeMethods.mouse_event(flag, 0, 0, 0, UIntPtr.Zero);
    }

    public static void InjectMouseMove(int x, int y)
    {
        NativeMethods.SetCursorPos(x, y);
    }

    public static void InjectWheel(int delta)
    {
        NativeMethods.mouse_event(0x0800, 0, 0, (uint)delta, UIntPtr.Zero);
    }
}
