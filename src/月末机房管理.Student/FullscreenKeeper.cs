using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using 月末机房管理.Core;

namespace 月末机房管理.Student;

/// <summary>
/// 强制全屏窗口的守护器：
/// 1) 把窗口铺满整个虚拟桌面（含任务栏区域、多显示器）；
/// 2) 窗口始终置顶，失去焦点/被最小化后自动恢复，保证学生无法切走；
/// 3) 禁止用户关闭（Alt+F4 / 关闭消息都会被取消），只有调用 <see cref="ForceClose"/> 才能关闭。
/// </summary>
internal sealed class FullscreenKeeper
{
    private static readonly HashSet<FullscreenKeeper> _active = new();
    private static bool _forceAllClose;

    private readonly Window _window;
    private readonly DispatcherTimer _timer;
    private bool _allowClose;

    public FullscreenKeeper(Window window)
    {
        _window = window;
        CoverAllScreens();
        window.Closing += (_, e) =>
        {
            if (!_allowClose && !_forceAllClose) e.Cancel = true;
        };
        window.Deactivated += (_, _) => Reassert(activate: true);
        window.StateChanged += (_, _) => Reassert(activate: false);
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _timer.Tick += (_, _) =>
        {
            if (!_forceAllClose) Reassert(activate: false);
        };
        _timer.Start();
        window.Closed += (_, _) =>
        {
            _timer.Stop();
            lock (_active) _active.Remove(this);
        };
        lock (_active) _active.Add(this);
    }

    /// <summary>紧急退出后门使用：停止所有全屏守护并允许关闭，避免全屏窗口遮挡“已强制退出”提示。</summary>
    public static void DisableAll()
    {
        _forceAllClose = true;
        List<FullscreenKeeper> snapshot;
        lock (_active) snapshot = _active.ToList();
        foreach (var keeper in snapshot)
        {
            try { keeper._timer.Stop(); } catch { }
        }
    }

    /// <summary>铺满整个虚拟桌面（坐标与尺寸均为 WPF 的设备无关单位）。</summary>
    private void CoverAllScreens()
    {
        _window.WindowStartupLocation = WindowStartupLocation.Manual;
        _window.WindowState = WindowState.Normal;
        _window.Left = SystemParameters.VirtualScreenLeft;
        _window.Top = SystemParameters.VirtualScreenTop;
        _window.Width = SystemParameters.VirtualScreenWidth;
        _window.Height = SystemParameters.VirtualScreenHeight;
    }

    private void Reassert(bool activate)
    {
        try
        {
            var hwnd = new WindowInteropHelper(_window).Handle;
            if (hwnd == IntPtr.Zero) return;

            // 位置/尺寸被改动或窗口被最小化时立即恢复全屏
            if (_window.WindowState != WindowState.Normal) _window.WindowState = WindowState.Normal;
            if (Math.Abs(_window.Left - SystemParameters.VirtualScreenLeft) > 0.5 ||
                Math.Abs(_window.Top - SystemParameters.VirtualScreenTop) > 0.5 ||
                Math.Abs(_window.Width - SystemParameters.VirtualScreenWidth) > 0.5 ||
                Math.Abs(_window.Height - SystemParameters.VirtualScreenHeight) > 0.5)
            {
                CoverAllScreens();
            }

            NativeMethods.SetWindowPos(hwnd, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);

            // 前台窗口不是本进程的窗口时（学生用任务栏/其他程序抢焦点），把全屏窗口拉回前台
            if (activate || !IsForegroundOwnedByCurrentProcess())
            {
                _window.Activate();
                _window.Focus();
            }
        }
        catch
        {
            // 忽略单次恢复失败
        }
    }

    private static bool IsForegroundOwnedByCurrentProcess()
    {
        var fg = NativeMethods.GetForegroundWindow();
        if (fg == IntPtr.Zero) return false;
        NativeMethods.GetWindowThreadProcessId(fg, out var pid);
        return pid == (uint)Environment.ProcessId;
    }

    /// <summary>允许并执行关闭（教师停止广播 / 解锁时调用）。</summary>
    public void ForceClose()
    {
        _allowClose = true;
        try { _window.Close(); } catch { }
    }
}
