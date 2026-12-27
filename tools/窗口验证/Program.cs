using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using WF = System.Windows.Forms;

namespace 窗口验证;

/// <summary>
/// 验证教师端窗口位置修复：
/// 启动真实教师端 EXE，分别在主窗口“正常尺寸”和“最大化”两种状态下，
/// 通过 UI 自动化点击工具栏按钮弹出子窗口，检查子窗口是否完整落在屏幕工作区内。
/// </summary>
internal static class Program
{
    private const int SW_MAXIMIZE = 3;
    private const uint WM_CLOSE = 0x0010;

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hWnd, StringBuilder sb, int max);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int cmd);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern uint GetDpiForSystem();
    [DllImport("user32.dll")] private static extern bool SetProcessDpiAwarenessContext(IntPtr value);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    private static int _failed;

    private static void Check(bool ok, string name)
    {
        Console.WriteLine((ok ? "  [通过] " : "  [失败] ") + name);
        if (!ok) _failed++;
    }

    private static int Main()
    {
        // 与教师端/学生端一致启用 PerMonitorV2，避免验证程序自身在 150% 缩放下
        // 把 Screen.Bounds 虚拟化为 1280x720 而 GetWindowRect 返回物理坐标导致误报
        SetProcessDpiAwarenessContext(new IntPtr(-4));
        Console.OutputEncoding = Encoding.UTF8;
        var root = FindWorkspaceRoot();
        var exe = Path.Combine(root, "src", "月末机房管理.Teacher", "bin", "Debug", "net8.0-windows", "月末机房管理-教师端.exe");
        if (!File.Exists(exe))
        {
            Console.WriteLine("找不到教师端 EXE：" + exe);
            return 2;
        }

        var screen = WF.Screen.PrimaryScreen!;
        Console.WriteLine($"主屏：{screen.Bounds.Width}x{screen.Bounds.Height}，工作区：{screen.WorkingArea.Left},{screen.WorkingArea.Top} {screen.WorkingArea.Width}x{screen.WorkingArea.Height}");
        foreach (var s in WF.Screen.AllScreens)
            Console.WriteLine($"  显示器：{s.DeviceName} 主屏={s.Primary} 边界={s.Bounds.Left},{s.Bounds.Top} {s.Bounds.Width}x{s.Bounds.Height} 工作区={s.WorkingArea.Left},{s.WorkingArea.Top} {s.WorkingArea.Width}x{s.WorkingArea.Height}");
        Console.WriteLine($"  系统 DPI：{GetDpiForSystem()}，缩放：{GetDpiForSystem() / 96.0:P0}");

        var proc = Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe)! })!;
        try
        {
            IntPtr mainHwnd = IntPtr.Zero;
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                mainHwnd = FindWindowByPid(proc.Id, "教师端");
                if (mainHwnd != IntPtr.Zero) break;
                Thread.Sleep(200);
            }
            Check(mainHwnd != IntPtr.Zero, "教师端主窗口已显示");
            if (mainHwnd == IntPtr.Zero) return 1;

            Thread.Sleep(2000);
            var mainRect = GetRect(mainHwnd);
            var wa = WF.Screen.FromHandle(mainHwnd).WorkingArea;
            Console.WriteLine($"  主窗口(初始)：{mainRect.Left},{mainRect.Top} {mainRect.Right - mainRect.Left}x{mainRect.Bottom - mainRect.Top}，所在屏工作区 {wa.Left},{wa.Top} {wa.Width}x{wa.Height}，窗口 DPI {GetDpiForWindow(mainHwnd)}");
            Check(IsInside(mainRect, wa), "主窗口(初始)完整位于屏幕工作区内");

            // 场景 1：主窗口正常尺寸（用不依赖在线学生的窗口）
            TestDialog(proc.Id, mainHwnd, "考试", "主窗口正常尺寸 → 考试窗口（1040x720）");
            TestDialog(proc.Id, mainHwnd, "作业", "主窗口正常尺寸 → 作业窗口（1000x700）");
            TestDialog(proc.Id, mainHwnd, "分组讨论", "主窗口正常尺寸 → 分组讨论窗口（900x640）");
            TestDialog(proc.Id, mainHwnd, "设置", "主窗口正常尺寸 → 设置窗口（460x340）");

            // 场景 2：主窗口最大化（原先 CenterOwner 会算到屏幕外的场景）
            ShowWindow(mainHwnd, SW_MAXIMIZE);
            Thread.Sleep(700);
            var maxRect = GetRect(mainHwnd);
            var wa2 = WF.Screen.FromHandle(mainHwnd).WorkingArea;
            Console.WriteLine($"  主窗口(最大化)：{maxRect.Left},{maxRect.Top} {maxRect.Right - maxRect.Left}x{maxRect.Bottom - maxRect.Top}，所在屏工作区 {wa2.Left},{wa2.Top} {wa2.Width}x{wa2.Height}");
            TestDialog(proc.Id, mainHwnd, "考试", "主窗口最大化 → 考试窗口（1040x720）");
            TestDialog(proc.Id, mainHwnd, "作业", "主窗口最大化 → 作业窗口（1000x700）");
            TestDialog(proc.Id, mainHwnd, "分组讨论", "主窗口最大化 → 分组讨论窗口（900x640）");
            TestDialog(proc.Id, mainHwnd, "电子点名", "主窗口最大化 → 电子点名窗口（620x480）");
            TestDialog(proc.Id, mainHwnd, "上网限制", "主窗口最大化 → 上网限制窗口（520x420）");
            TestDialog(proc.Id, mainHwnd, "设置", "主窗口最大化 → 设置窗口（460x340）");
            TestDialog(proc.Id, mainHwnd, "弹幕墙", "主窗口最大化 → 弹幕墙窗口（置顶悬浮）");
            TestDialog(proc.Id, mainHwnd, "手机遥控", "主窗口最大化 → 手机遥控窗口（560x520）");
            TestDialog(proc.Id, mainHwnd, "屏幕批注", "主窗口最大化 → 全屏批注层", fullScreen: true);
            Thread.Sleep(800);
            Check(GetRect(mainHwnd).Right - GetRect(mainHwnd).Left > 100, "批注退出后教师端主窗口正常");
        }
        finally
        {
            try { if (!proc.HasExited) proc.Kill(true); } catch { }
        }

        // 学生端主窗口位置检查
        var studentExe = Path.Combine(root, "src", "月末机房管理.Student", "bin", "Debug", "net8.0-windows", "月末机房管理-学生端.exe");
        if (File.Exists(studentExe))
        {
            Console.WriteLine("[学生端主窗口]");
            var sp = Process.Start(new ProcessStartInfo(studentExe) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(studentExe)! })!;
            try
            {
                IntPtr hwnd = IntPtr.Zero;
                var deadline = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < deadline)
                {
                    hwnd = FindWindowByPid(sp.Id, "学生端");
                    if (hwnd != IntPtr.Zero) break;
                    Thread.Sleep(200);
                }
                Check(hwnd != IntPtr.Zero, "学生端主窗口已显示");
                if (hwnd != IntPtr.Zero)
                {
                    Thread.Sleep(600);
                    var r = GetRect(hwnd);
                    var swa = WF.Screen.FromHandle(hwnd).WorkingArea;
                    Console.WriteLine($"  学生端主窗口：{r.Left},{r.Top} {r.Right - r.Left}x{r.Bottom - r.Top}（工作区 {swa.Left},{swa.Top} {swa.Width}x{swa.Height}）");
                    Check(IsInside(r, swa), "学生端主窗口完整位于屏幕工作区内");
                }
            }
            finally
            {
                try { if (!sp.HasExited) sp.Kill(true); } catch { }
            }
        }

        Console.WriteLine($"\n===== 验证结果：失败 {_failed} 项 =====");
        return _failed == 0 ? 0 : 1;
    }

    private static void TestDialog(int pid, IntPtr mainHwnd, string buttonText, string label, bool fullScreen = false)
    {
        Console.WriteLine($"[{label}]");
        var btn = FindButton(mainHwnd, buttonText);
        Check(btn != null, $"找到工具栏按钮“{buttonText}”");
        if (btn == null) return;

        // Invoke 会阻塞直到模态窗口关闭，放到后台线程执行
        var pattern = (InvokePattern)btn.GetCurrentPattern(InvokePattern.Pattern);
        var invokeTask = Task.Run(() => { try { pattern.Invoke(); } catch { } });

        // 等待对话框出现（标题为按钮文字）
        IntPtr dlg = IntPtr.Zero;
        var deadline = DateTime.UtcNow.AddSeconds(6);
        while (DateTime.UtcNow < deadline)
        {
            dlg = FindWindowByPid(pid, buttonText, mainHwnd);
            if (dlg != IntPtr.Zero) break;
            Thread.Sleep(150);
        }
        Check(dlg != IntPtr.Zero, "子窗口已弹出");
        if (dlg == IntPtr.Zero) return;

        Thread.Sleep(500);
        var rect = GetRect(dlg);
        var screen = WF.Screen.FromHandle(mainHwnd);
        var wa = fullScreen ? screen.Bounds : screen.WorkingArea;
        Console.WriteLine($"  子窗口位置：{rect.Left},{rect.Top} {rect.Right - rect.Left}x{rect.Bottom - rect.Top}（区域 {wa.Left},{wa.Top} {wa.Width}x{wa.Height}）");
        Check(IsInside(rect, wa), fullScreen ? "全屏批注层覆盖整个屏幕" : "子窗口完整位于屏幕工作区内");
        if (!fullScreen) Check(rect.Right - rect.Left > 100 && rect.Bottom - rect.Top > 100, "子窗口尺寸正常（未被压扁）");

        PostMessage(dlg, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
        invokeTask.Wait(4000);
        Thread.Sleep(400);
    }

    private static bool IsInside(RECT r, System.Drawing.Rectangle wa)
    {
        const int tol = 1;
        return r.Left >= wa.Left - tol && r.Top >= wa.Top - tol && r.Right <= wa.Right + tol && r.Bottom <= wa.Bottom + tol;
    }

    private static RECT GetRect(IntPtr hwnd)
    {
        GetWindowRect(hwnd, out var r);
        return r;
    }

    private static AutomationElement? FindButton(IntPtr mainHwnd, string text)
    {
        try
        {
            var win = AutomationElement.FromHandle(mainHwnd);
            var buttons = win.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
            foreach (AutomationElement b in buttons)
            {
                var name = b.Current.Name ?? "";
                if (name.Contains(text)) return b;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine("  查找按钮异常：" + ex.Message);
        }
        return null;
    }

    private static IntPtr FindWindowByPid(int pid, string titleContains, IntPtr exclude = default)
    {
        IntPtr found = IntPtr.Zero;
        EnumWindows((h, _) =>
        {
            if (h == exclude || !IsWindowVisible(h)) return true;
            GetWindowThreadProcessId(h, out var wpid);
            if (wpid != (uint)pid) return true;
            var sb = new StringBuilder(256);
            GetWindowText(h, sb, sb.Capacity);
            if (sb.ToString().Contains(titleContains)) { found = h; return false; }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    private static string FindWorkspaceRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "月末机房管理.sln"))) return dir.FullName;
            dir = dir.Parent;
        }
        return Directory.GetCurrentDirectory();
    }
}
