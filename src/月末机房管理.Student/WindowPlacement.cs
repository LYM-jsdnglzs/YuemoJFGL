using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace 月末机房管理.Student;

/// <summary>
/// 窗口位置统一修正。
/// 背景：WPF 的 WindowStartupLocation=CenterOwner 在主窗口最大化、多显示器、小屏幕或 DPI 缩放时，
/// 会按主窗口的“还原位置”计算子窗口坐标，导致子窗口被算到屏幕外（主窗口变灰禁用，看起来像卡死）。
/// 这里改为：句柄创建后立即把位置约束到工作区内，加载完成后（此时 DPI 缩放已生效）再修正尺寸并居中到主窗口所在显示器的工作区，
/// 并在窗口尺寸超出屏幕时自动缩小，保证任何情况下窗口都完整可见、可拖动。
/// 注意：必须在 Loaded 而不是 SourceInitialized 里改尺寸——SourceInitialized 时 WPF 尚未应用
/// 显示器 DPI 缩放，此时设置 Width/Height 会被当成物理像素，在 125%/150% 缩放下窗口内容会被裁掉。
/// </summary>
internal static class WindowPlacement
{
    private const double ScreenMargin = 8;

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    /// <summary>
    /// 为窗口挂上自动定位逻辑。owner 为空时以窗口自身所在显示器为准；传入主窗口时以主窗口所在显示器为准。
    /// </summary>
    public static void Attach(Window window, Window? owner = null)
    {
        // 句柄创建后先把位置约束到工作区内，避免 WPF 启动阶段短暂出现在屏幕外；
        // Loaded 时 DPI 已稳定，再统一修正尺寸和最终居中位置。
        window.SourceInitialized += (_, _) => Place(window, owner, resize: false);
        window.Loaded += (_, _) => Place(window, owner, resize: true);
    }

    private static void Place(Window window, Window? owner, bool resize)
    {
        try
        {
            var handle = new WindowInteropHelper(window).Handle;
            if (handle == IntPtr.Zero) return;

            // 以主窗口（owner）所在显示器为基准，避免子窗口落到另一块屏幕
            var anchor = IntPtr.Zero;
            if (owner != null) anchor = new WindowInteropHelper(owner).Handle;
            var screen = System.Windows.Forms.Screen.FromHandle(anchor != IntPtr.Zero ? anchor : handle);
            var area = screen.WorkingArea;
            if (area.Width <= 0 || area.Height <= 0) return;

            var dpi = GetDpiForWindow(handle);
            var scale = dpi > 0 ? dpi / 96.0 : 1.0;

            // 工作区像素 → 设备无关单位（DIP），与 WPF 的 Left/Top/Width/Height 单位一致
            var areaDip = new Rect(area.Left / scale, area.Top / scale, area.Width / scale, area.Height / scale);

            var w = window.Width;
            var h = window.Height;
            if (double.IsNaN(w) || w <= 0) w = window.ActualWidth;
            if (double.IsNaN(h) || h <= 0) h = window.ActualHeight;
            if (double.IsNaN(w) || w <= 0) w = 800;
            if (double.IsNaN(h) || h <= 0) h = 600;

            // 窗口比屏幕还大时缩小到工作区内（四周留出少量边距）
            var maxW = Math.Max(320, areaDip.Width - ScreenMargin * 2);
            var maxH = Math.Max(240, areaDip.Height - ScreenMargin * 2);
            var newW = Math.Min(w, maxW);
            var newH = Math.Min(h, maxH);

            if (resize)
            {
                if (window.MinWidth > newW) window.MinWidth = newW;
                if (window.MinHeight > newH) window.MinHeight = newH;
                if (double.IsNaN(window.Width) || Math.Abs(window.Width - newW) > 0.5) window.Width = newW;
                if (double.IsNaN(window.Height) || Math.Abs(window.Height - newH) > 0.5) window.Height = newH;
            }

            window.Left = areaDip.Left + (areaDip.Width - newW) / 2;
            window.Top = areaDip.Top + (areaDip.Height - newH) / 2;
        }
        catch
        {
            // 定位失败时保留系统默认位置，不影响功能
        }
    }
}
