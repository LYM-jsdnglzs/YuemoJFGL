using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using 月末机房管理.Core;

namespace 月末机房管理.Student;

public partial class App : Application
{
    private StudentService? _service;
    private InputForwarder? _inputForwarder;
    private bool _forceExiting;
    public bool IsForceExiting => _forceExiting;

    protected override void OnStartup(StartupEventArgs e)
    {
        // 守护进程模式：--guard <主进程PID>
        // 只做一件事：盯着主进程，一旦主进程被结束就重新拉起学生端（严格模式下防止学生退出逃课）。
        if (e.Args.Length >= 2 && e.Args[0] == "--guard" && int.TryParse(e.Args[1], out var guardTargetPid))
        {
            RunGuard(guardTargetPid);
            return;
        }

        base.OnStartup(e);
        DispatcherUnhandledException += OnUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
            {
                try { File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "student-error.log"), $"[{DateTime.Now:O}] {ex}\r\n"); } catch { }
            }
        };

        _service = new StudentService();
        var main = new MainWindow(_service);
        MainWindow = main;
        main.Show();
        _ = _service.StartAsync();

        // 全局键盘钩子：
        // 1) 学生演示时，教师端的键鼠事件会通过演示会话转发到本机；
        // 2) 严格模式 / 强制全屏广播 / 锁屏时，屏蔽 Alt+F4、Win、Alt+Tab、Ctrl+Esc 等退出类热键；
        // 3) 任何状态下同时按住 L、Y、M 三个键（不多不少）→ 后门：显示“已强制退出”并结束进程。
        _inputForwarder = new InputForwarder();
        _inputForwarder.KeyEvent += (vk, down, extended) => Dispatcher.BeginInvoke(() => main.QueueKey(vk, down, extended));
        _inputForwarder.EmergencyExitRequested += () => Dispatcher.BeginInvoke(ForceExit);
        _inputForwarder.Enabled = true;

        void UpdateKeyBlock()
        {
            if (_inputForwarder == null || _service == null) return;
            _inputForwarder.BlockEscapeKeys = _service.IsStrictMode || _service.IsBroadcastActive || _service.IsScreenLocked;
        }
        _service.StrictModeChanged += _ => UpdateKeyBlock();
        _service.BroadcastStarted += UpdateKeyBlock;
        _service.BroadcastStopped += UpdateKeyBlock;
        _service.ScreenLockChanged += (_, _) => UpdateKeyBlock();
        UpdateKeyBlock();
    }

    /// <summary>
    /// 后门退出：同时按下 L+Y+M 时调用。
    /// 先结束守护进程（否则会被重新拉起），再显示“已强制退出”，随后退出整个进程。
    /// </summary>
    private void ForceExit()
    {
        if (_forceExiting) return;
        _forceExiting = true;
        try { _inputForwarder?.Dispose(); } catch { }
        try { _service?.Dispose(); } catch { }
        // 先解除全屏广播/锁屏的置顶守护并关闭所有窗口，确保“已强制退出”提示可见
        try
        {
            if (MainWindow is Student.MainWindow main) main.PrepareForceExit();
            FullscreenKeeper.DisableAll();
            foreach (var win in Application.Current.Windows.OfType<Window>().ToList())
            {
                try { win.Close(); } catch { }
            }
        }
        catch { }

        try
        {
            var tip = new Window
            {
                Title = "已强制退出",
                WindowStyle = WindowStyle.None,
                ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false,
                Topmost = true,
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
                Width = 420,
                Height = 180,
                Background = new SolidColorBrush(Color.FromRgb(15, 23, 42)),
                Content = new StackPanel
                {
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = "已强制退出",
                            Foreground = Brushes.White,
                            FontSize = 30,
                            FontWeight = FontWeights.Bold,
                            HorizontalAlignment = HorizontalAlignment.Center,
                        },
                        new TextBlock
                        {
                            Text = "月末机房管理已退出",
                            Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
                            FontSize = 14,
                            Margin = new Thickness(0, 10, 0, 0),
                            HorizontalAlignment = HorizontalAlignment.Center,
                        },
                    },
                },
            };
            tip.Show();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                Environment.Exit(0);
            };
            timer.Start();
        }
        catch
        {
            Environment.Exit(0);
        }
    }

    private static void RunGuard(int targetPid)
    {
        try
        {
            var exe = Environment.ProcessPath;
            while (true)
            {
                Process? target = null;
                try { target = Process.GetProcessById(targetPid); } catch { }
                if (target == null || target.HasExited)
                {
                    if (!string.IsNullOrEmpty(exe) && File.Exists(exe))
                    {
                        try
                        {
                            Process.Start(new ProcessStartInfo(exe)
                            {
                                UseShellExecute = false,
                                WorkingDirectory = AppContext.BaseDirectory,
                            });
                        }
                        catch { }
                    }
                    break;
                }
                target.Dispose();
                Thread.Sleep(800);
            }
        }
        catch { }
        Environment.Exit(0);
    }

    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        try { File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "student-error.log"), $"[{DateTime.Now:O}] {e.Exception}\r\n"); } catch { }
        e.Handled = true;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _inputForwarder?.Dispose();
        _service?.Dispose();
        base.OnExit(e);
    }
}
