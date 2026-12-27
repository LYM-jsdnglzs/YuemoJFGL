using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;
using 月末机房管理.Core;

namespace 月末机房管理.Teacher;

public partial class MainWindow : Window
{
    private readonly TeacherServer _server = new();
    private readonly Dictionary<Guid, DispatcherTimer> _refreshTimers = new();
    private readonly DispatcherTimer _clockTimer;
    private readonly DispatcherTimer _autoSaveTimer;
    private readonly List<HandRaisePayload> _handRaises = new();
    // 学生列表搜索/筛选/排序状态
    private string _searchText = "";
    private string _filterKey = "all";
    private string _sortKey = "default";
    private bool _sortDescending;
    private Guid _selectedClientId;
    // 快照汇总目录
    private readonly string _snapshotRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "月末机房管理", "屏幕快照");
    private int _port = Protocol.DefaultPort;
    private int _discoveryPort = Protocol.DefaultPort + 1;
    private string _mobilePin = "";
    private bool _useMulticast = true;
    private AnnotationWindow? _annotationWindow;
    private MobileControlWindow? _mobileWindow;
    private DanmakuWallWindow? _danmakuWindow;
    private MobileWebServer? _webServer;
    private bool _annotationAutoBroadcast;
    private TrayIconHelper? _tray;
    private bool _exitRequested;
    private bool _trayBalloonShown;
    private bool _inTrayTransition;

    /// <summary>学生机列表直接绑定 TeacherServer 的会话集合（上线/下线由服务器维护）。</summary>
    private ObservableCollection<StudentSession> _students => _server.Sessions;

    public ObservableCollection<StudentSession> Students => _students;

    public MainWindow()
    {
        InitializeComponent();
        WindowPlacement.Attach(this);
        SetupTray();
        // 读取上次保存的端口设置与手机遥控口令
        (_port, _discoveryPort, _mobilePin) = TeacherConfig.Load();
        _useMulticast = TeacherConfig.LoadAll().UseMulticast;
        StudentList.ItemsSource = _students;
        _server.SessionsChanged += OnSessionsChanged;
        _server.LogAdded += OnLogAdded;
        _server.FrameReceived += OnFrameReceived;
        _server.HandRaised += OnHandRaised;
        _server.ExamSubmitted += OnExamSubmitted;
        _server.HomeworkSubmitted += OnHomeworkSubmitted;
        _server.RollCallReported += OnRollCallReported;
        _server.GroupChatReceived += OnGroupChatReceived;
        _server.MonitorStateChanged += OnMonitorStateChanged;
        _server.SnapshotReceived += OnSnapshotReceived;
        _server.BroadcastStopped += () => Dispatcher.BeginInvoke(() =>
        {
            // 广播被外部停止（如手机遥控）时，同步关闭批注层
            if (_annotationWindow != null) _annotationWindow.Close();
            UpdateBadges();
        });
        _server.DemoStopped += () => Dispatcher.BeginInvoke(UpdateBadges);
        _server.InternetPolicyUpdated += p => Dispatcher.BeginInvoke(() => _server.Log("学生端上网策略已生效"));

        _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _clockTimer.Tick += (_, _) => { UpdateOnlineCount(); UpdateBroadcastStats(); };
        _clockTimer.Start();

        // 每 30 秒检查一次教师端设置：与磁盘上已保存内容不同才写入
        _autoSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        _autoSaveTimer.Tick += (_, _) => AutoSaveSettings();
        _autoSaveTimer.Start();

        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized && !_exitRequested && !_inTrayTransition)
                HideToTray();
        };

        Loaded += (_, _) => StartServer();
        Closing += (_, e) =>
        {
            if (!_exitRequested)
            {
                // 点击关闭按钮/Alt+F4 时隐藏到托盘，避免误关教师端导致全班失控
                e.Cancel = true;
                HideToTray(showBalloon: true);
                return;
            }
            _clockTimer.Stop();
            _autoSaveTimer.Stop();
            AutoSaveSettings();
            try { _tray?.Dispose(); } catch { }
            try { _webServer?.Dispose(); } catch { }
            _server.Dispose();
        };
    }

    private void SetupTray()
    {
        _tray = new TrayIconHelper("月末机房管理 · 教师端", ShowFromTray);
        _tray.AddMenuItem("显示主窗口", ShowFromTray);
        _tray.AddMenuItem("隐藏到托盘", () => HideToTray());
        _tray.AddSeparator();
        _tray.AddMenuItem("开始 / 停止广播", () => Dispatcher.BeginInvoke(() =>
        {
            if (_server.IsBroadcasting) _ = _server.StopBroadcastAsync().ContinueWith(_ => Dispatcher.BeginInvoke(UpdateBadges));
            else _ = _server.StartBroadcastAsync().ContinueWith(_ => Dispatcher.BeginInvoke(UpdateBadges));
        }));
        _tray.AddSeparator();
        _tray.AddMenuItem("退出教师端", () =>
        {
            _exitRequested = true;
            Application.Current.Shutdown();
        });
    }

    private void ShowFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    private void HideToTray(bool showBalloon = false)
    {
        _inTrayTransition = true;
        try
        {
            if (WindowState != WindowState.Minimized) WindowState = WindowState.Minimized;
            Hide();
        }
        finally
        {
            _inTrayTransition = false;
        }
        if (showBalloon && !_trayBalloonShown)
        {
            _trayBalloonShown = true;
            _tray?.ShowBalloon("月末机房管理 · 教师端", "已最小化到托盘，双击托盘图标或右键菜单可恢复窗口");
        }
    }

    /// <summary>每 30 秒自动保存教师端设置；内容与已保存的一致时不写文件。</summary>
    private void AutoSaveSettings()
    {
        try
        {
            var json = TeacherConfig.Serialize(_port, _discoveryPort, _mobilePin, _useMulticast);
            if (TeacherConfig.SaveIfChanged(json)) _server.Log("已自动保存教师端设置");
        }
        catch
        {
            // 自动保存失败不影响正常使用
        }
    }

    private void StartServer()
    {
        try
        {
            _server.UseMulticast = _useMulticast;
            _server.Start(_port, _discoveryPort);
            ServerInfoText.Text = $"监听端口 {_port} · 发现端口 {_discoveryPort} · 本机 IP {GetLocalIp()}";
            AppendLog($"教师端服务已启动，等待学生端连接（端口 {_port}）");
            if (!_useMulticast) AppendLog("屏幕广播通道：TCP 单播（可在「设置」中切回 UDP 组播）");
            _webServer = new MobileWebServer(_server) { Pin = _mobilePin };
            if (_webServer.Start())
            {
                var urls = MobileWebServer.GetLocalAddresses().Select(ip => $"http://{ip}:{_webServer.Port}/");
                AppendLog("手机遥控已启动：" + string.Join("  ", urls));
            }
            else
            {
                AppendLog($"手机遥控服务启动失败（端口 {MobileWebServer.DefaultPort} 可能被占用），不影响其他功能");
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "教师端启动失败：" + ex.Message, "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private static string GetLocalIp()
    {
        try
        {
            using var socket = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp);
            socket.Connect("8.8.8.8", 53);
            return (socket.LocalEndPoint as System.Net.IPEndPoint)?.Address.ToString() ?? "127.0.0.1";
        }
        catch { return "127.0.0.1"; }
    }

    private void AppendLog(string line)
    {
        LogBox.AppendText(line + Environment.NewLine);
        LogBox.ScrollToEnd();
    }

    private void OnLogAdded(string line) => Dispatcher.BeginInvoke(() => AppendLog(line));

    private void OnSessionsChanged() => Dispatcher.BeginInvoke(() =>
    {
        ApplyStudentView();
        UpdateOnlineCount();
        UpdateBadges();
    });

    private void UpdateBroadcastStats()
    {
        if (!_server.IsBroadcasting)
        {
            if (BroadcastStatsText.Text.Length > 0) BroadcastStatsText.Text = "";
            return;
        }
        var (fps, captureFps, avgBytes, skipped) = _server.TakeBroadcastStats();
        var mode = _server.IsMulticastActive ? "组播" : "单播";
        var size = avgBytes > 0 ? $"{avgBytes / 1024.0:0.0} KB" : "--";
        BroadcastStatsText.Text = $"{mode} {fps:0.0} fps · {size}/帧 · 跳过 {skipped}";
    }

    // ================= 学生列表：搜索 / 筛选 / 排序 =================
    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _searchText = SearchBox.Text.Trim();
        if (SearchHint != null) SearchHint.Visibility = _searchText.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ApplyStudentView();
    }

    private void FilterCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _filterKey = (FilterCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "all";
        ApplyStudentView();
    }

    private void SortCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _sortKey = (SortCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "default";
        ApplyStudentView();
    }

    private void BtnSortDir_Click(object sender, RoutedEventArgs e)
    {
        _sortDescending = !_sortDescending;
        BtnSortDir.Content = _sortDescending ? "降序" : "升序";
        ApplyStudentView();
    }

    private void BtnSortColumn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string key) return;
        // 再次点击同一列切换升降序，点击新列时从升序开始
        if (_sortKey == key) _sortDescending = !_sortDescending;
        else _sortDescending = false;
        _sortKey = key;
        SelectSortCombo(key);
        BtnSortDir.Content = _sortDescending ? "降序" : "升序";
        ApplyStudentView();
    }

    private void SelectSortCombo(string key)
    {
        foreach (var item in SortCombo.Items.OfType<ComboBoxItem>())
        {
            if ((item.Tag as string) == key)
            {
                SortCombo.SelectionChanged -= SortCombo_SelectionChanged;
                SortCombo.SelectedItem = item;
                SortCombo.SelectionChanged += SortCombo_SelectionChanged;
                break;
            }
        }
    }

    /// <summary>按当前搜索词、状态筛选与排序规则重排学生列表（不改变服务器会话集合）。</summary>
    private void ApplyStudentView()
    {
        if (StudentList == null) return;
        var selected = StudentList.SelectedItems.OfType<StudentSession>().ToList();
        var keyword = _searchText;
        IEnumerable<StudentSession> query = _students;
        if (keyword.Length > 0)
        {
            query = query.Where(s =>
                s.Info.StudentName.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                || s.Info.MachineName.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                || s.Info.Ip.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                || s.DisplayName.Contains(keyword, StringComparison.OrdinalIgnoreCase));
        }
        query = _filterKey switch
        {
            "online" => query.Where(s => s.Info.Online),
            "locked" => query.Where(s => s.Info.ScreenLocked),
            "hand" => query.Where(s => s.Info.HandRaised),
            "exam" => query.Where(s => !string.IsNullOrEmpty(s.Info.CurrentExam)),
            _ => query,
        };
        var list = query.ToList();
        if (_sortKey != "default")
        {
            Func<StudentSession, string> selector = _sortKey switch
            {
                "name" => s => s.DisplayName,
                "machine" => s => s.Info.MachineName,
                "ip" => s => IpSortKey(s.Info.Ip),
                "status" => s => s.StatusText,
                "hand" => s => s.Info.HandRaised ? "0" : "1",
                _ => s => s.DisplayName,
            };
            list = _sortDescending
                ? list.OrderByDescending(selector, StringComparer.CurrentCultureIgnoreCase).ToList()
                : list.OrderBy(selector, StringComparer.CurrentCultureIgnoreCase).ToList();
        }

        // 重新绑定 ItemsSource：保持用户当前选中的学生不被清掉
        StudentList.SelectionChanged -= StudentList_SelectionChanged;
        StudentList.ItemsSource = list;
        StudentList.SelectedItems.Clear();
        foreach (var s in selected)
        {
            if (list.Contains(s)) StudentList.SelectedItems.Add(s);
        }
        StudentList.SelectionChanged += StudentList_SelectionChanged;
        SelectionText.Text = $"已选 {StudentList.SelectedItems.Count} 台";
            if (list.Count == 0 && _students.Count > 0)
            {
                // 没有任何匹配时给出提示
                PreviewHintPanel.Visibility = Visibility.Visible;
                PreviewHint.Text = "没有符合筛选条件的学生机";
            }
            else if (_selectedClientId == Guid.Empty && PreviewHint.Text == "没有符合筛选条件的学生机")
            {
                PreviewHint.Text = "在左侧选择一台学生机查看大画面";
            }
        }

    /// <summary>把 IPv4 转成可排序的定长字符串（按数值而非字典序排序）。</summary>
    private static string IpSortKey(string ip)
    {
        var parts = ip.Split('.');
        if (parts.Length != 4) return ip;
        var nums = new int[4];
        for (var i = 0; i < 4; i++)
        {
            if (!int.TryParse(parts[i], out nums[i])) return ip;
        }
        return $"{nums[0]:000}.{nums[1]:000}.{nums[2]:000}.{nums[3]:000}";
    }

    private void UpdateOnlineCount()
    {
        var online = _students.Count(s => s.Info.Online);
        OnlineCountText.Text = $"在线学生：{online} / {_students.Count}";
        if (_tray != null)
            _tray.Text = $"月末机房管理 · 教师端 · 在线 {online}" + (_server.IsBroadcasting ? " · 广播中" : "");
    }

    private void UpdateBadges()
    {
        BroadcastBadge.Visibility = _server.IsBroadcasting ? Visibility.Visible : Visibility.Collapsed;
        DemoBadge.Visibility = _server.IsDemoActive ? Visibility.Visible : Visibility.Collapsed;
        ExamBadge.Visibility = _server.ActiveExam != null ? Visibility.Visible : Visibility.Collapsed;
        BtnBroadcast.Content = _server.IsBroadcasting ? "停止广播" : "屏幕广播";
        BtnMonitor.Content = _server.IsMonitorEnabled ? "停止监控" : "实时监控";
        BtnDemo.Content = _server.IsDemoActive ? "结束演示" : "学生演示";
        if (_tray != null)
            _tray.Text = $"月末机房管理 · 教师端 · 在线 {_students.Count(s => s.Info.Online)}" + (_server.IsBroadcasting ? " · 广播中" : "");
    }

    private void OnFrameReceived(Guid clientId) => Dispatcher.BeginInvoke(() =>
    {
        if (clientId != _selectedClientId) return;
        var session = _students.FirstOrDefault(s => s.ClientId == clientId);
        if (session?.Thumbnail != null)
        {
            PreviewImage.Source = session.Thumbnail;
            PreviewHintPanel.Visibility = Visibility.Collapsed;
            PreviewInfoBar.Visibility = Visibility.Visible;
            PreviewInfoText.Text = $"{session.Info.StudentName} · {session.Info.MachineName} · {session.Info.Ip}";
        }
    });

    // ================= 选择 =================
    private List<StudentSession> SelectedSessions => StudentList.SelectedItems.OfType<StudentSession>().ToList();

    private List<Guid> SelectedClientIds => SelectedSessions.Select(s => s.ClientId).ToList();

    private List<Guid> TargetClientIds => SelectedClientIds.Count > 0 ? SelectedClientIds : _server.AllClientIds;

    private List<Guid> OnlineTargetClientIds => SelectedClientIds.Count > 0 ? SelectedClientIds : _server.OnlineClientIds;

    private void StudentList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        SelectionText.Text = $"已选 {StudentList.SelectedItems.Count} 台";
        if (StudentList.SelectedItem is StudentSession session)
        {
            // 之前选中的学生机降回缩略图刷新频率，新选中的提高频率
            if (_selectedClientId != Guid.Empty && _selectedClientId != session.ClientId)
                _server.ReleaseMonitorFor(_selectedClientId);
            _selectedClientId = session.ClientId;
            if (session.Thumbnail != null)
            {
                PreviewImage.Source = session.Thumbnail;
                PreviewHintPanel.Visibility = Visibility.Collapsed;
                PreviewInfoBar.Visibility = Visibility.Visible;
                PreviewInfoText.Text = $"{session.Info.StudentName} · {session.Info.MachineName} · {session.Info.Ip}";
            }
            else
            {
                PreviewImage.Source = null;
                PreviewHintPanel.Visibility = Visibility.Visible;
                PreviewHint.Text = "正在获取屏幕画面...";
                PreviewInfoBar.Visibility = Visibility.Collapsed;
            }
            _server.RequestMonitorFor(session.ClientId);
        }
        else
        {
            _selectedClientId = Guid.Empty;
            PreviewImage.Source = null;
            PreviewHintPanel.Visibility = Visibility.Visible;
            PreviewHint.Text = "在左侧选择一台学生机查看大画面";
            PreviewInfoBar.Visibility = Visibility.Collapsed;
        }
    }

    private void BtnSelectAll_Click(object sender, RoutedEventArgs e) => StudentList.SelectAll();

    private void BtnSelectNone_Click(object sender, RoutedEventArgs e) => StudentList.UnselectAll();

    // ================= 工具栏 =================
    private async void BtnBroadcast_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_server.IsBroadcasting) await _server.StopBroadcastAsync();
            else await _server.StartBroadcastAsync();
            UpdateBadges();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "广播操作失败：" + ex.Message, "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void BtnDemo_Click(object sender, RoutedEventArgs e)
    {
        if (_server.IsDemoActive)
        {
            await _server.StopDemoAsync();
            UpdateBadges();
            return;
        }
        if (_students.Count == 0)
        {
            MessageBox.Show(this, "当前没有在线学生。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var win = new DemoSelectWindow(_students);
        if (ShowChildDialog(win) != true) return;
        await _server.StartDemoAsync(win.SelectedClientId, win.AllowControl);
        UpdateBadges();
    }

    private void BtnMonitor_Click(object sender, RoutedEventArgs e)
    {
        _server.SetMonitor(!_server.IsMonitorEnabled);
        UpdateBadges();
    }

    private void OnMonitorStateChanged(bool enabled) => Dispatcher.BeginInvoke(UpdateBadges);

    private void BtnFileDistribute_Click(object sender, RoutedEventArgs e)
    {
        var targets = TargetClientIds;
        if (targets.Count == 0) { MessageBox.Show(this, "没有可操作的学生机。", "提示"); return; }
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = "选择要分发的文件", Filter = "所有文件 (*.*)|*.*" };
        if (dialog.ShowDialog(this) != true) return;
        var win = new FileDistributeWindow(dialog.FileName);
        if (ShowChildDialog(win) != true) return;
        _ = Task.Run(async () =>
        {
            try
            {
                var progress = new Progress<FileTransferProgress>(p => { });
                await _server.SendFileToClientsAsync(targets, dialog.FileName, win.TargetDirectory);
                _server.Log($"文件分发完成：{Path.GetFileName(dialog.FileName)} → {targets.Count} 台学生机");
            }
            catch (Exception ex)
            {
                _server.Log("文件分发失败：" + ex.Message);
            }
        });
    }

    private void BtnRemoteCommand_Click(object sender, RoutedEventArgs e)
    {
        var targets = TargetClientIds;
        if (targets.Count == 0) { MessageBox.Show(this, "没有可操作的学生机。", "提示"); return; }
        var win = new CommandWindow();
        if (ShowChildDialog(win) != true) return;
        _ = Task.Run(async () =>
        {
            var result = await _server.RunCommandAsync(targets, win.CommandText, win.TimeoutSeconds);
            if (result != null)
                _server.Log($"命令执行完成：{result.Command}（退出码 {result.ExitCode}）\n{result.Output}");
            else
                _server.Log("命令执行超时，未收到学生端返回结果");
        });
    }

    private void BtnSendMessage_Click(object sender, RoutedEventArgs e)
    {
        var targets = OnlineTargetClientIds;
        if (targets.Count == 0) { MessageBox.Show(this, "没有在线学生。", "提示"); return; }
        var win = new MessageWindow();
        if (ShowChildDialog(win) != true) return;
        _ = _server.SendMessageAsync(targets, win.MessageText, win.TitleText);
    }

    private async void BtnLock_Click(object sender, RoutedEventArgs e)
    {
        var targets = OnlineTargetClientIds;
        if (targets.Count == 0) { MessageBox.Show(this, "没有在线学生。", "提示"); return; }
        var win = new MessageWindow("锁定屏幕", "屏幕已锁定，请认真听讲，等待教师解锁。", "锁定说明");
        if (ShowChildDialog(win) != true) return;
        await _server.LockAsync(targets, true, win.MessageText);
    }

    private async void BtnUnlock_Click(object sender, RoutedEventArgs e)
    {
        var targets = OnlineTargetClientIds;
        if (targets.Count == 0) { MessageBox.Show(this, "没有在线学生。", "提示"); return; }
        await _server.LockAsync(targets, false);
    }

    // ================= 机房高频控制 =================
    private void BtnAudio_Click(object sender, RoutedEventArgs e)
    {
        var targets = SelectedClientIds.Count > 0 ? SelectedClientIds : _server.OnlineClientIds;
        if (targets.Count == 0) { MessageBox.Show(this, "没有在线学生。", "提示"); return; }
        var label = SelectedClientIds.Count > 0 ? "选中的学生机" : "全体在线学生";
        var win = new AudioWindow(_server, targets, label);
        ShowChildDialog(win);
    }

    private async void BtnSnapshot_Click(object sender, RoutedEventArgs e)
    {
        var targets = SelectedClientIds.Count > 0 ? SelectedClientIds : _server.OnlineClientIds;
        if (targets.Count == 0) { MessageBox.Show(this, "没有在线学生。", "提示"); return; }
        try
        {
            var sent = await _server.RequestSnapshotsAsync(targets);
            if (sent == 0)
            {
                MessageBox.Show(this, "没有可操作的学生机。", "提示");
                return;
            }
            _server.Log($"正在收集 {sent} 台学生机的屏幕快照，完成后会保存到：{_snapshotRoot}");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "请求快照失败：" + ex.Message, "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnSnapshotReceived(SnapshotResultPayload payload, byte[] jpeg)
    {
        try
        {
            if (jpeg == null || jpeg.Length == 0) return;
            // 同一次“全体快照”回传的多台学生机写入同一个目录（目录名在发起请求时确定）
            var dir = _server.GetSnapshotDirectory(payload.RequestId)
                ?? Path.Combine(_snapshotRoot, DateTime.Now.ToString("yyyy-MM-dd_HHmmss"));
            Directory.CreateDirectory(dir);
            var fileName = string.IsNullOrWhiteSpace(payload.FileName)
                ? $"{FileTransferHelper.SanitizeFileName(payload.StudentName)}_{FileTransferHelper.SanitizeFileName(payload.MachineName)}.jpg"
                : FileTransferHelper.SanitizeFileName(payload.FileName);
            var path = Path.Combine(dir, fileName);
            File.WriteAllBytes(path, jpeg);
            Dispatcher.BeginInvoke(() => AppendLog($"已保存 {payload.StudentName}（{payload.MachineName}）的屏幕快照：{path}"));
        }
        catch (Exception ex)
        {
            _server.Log("保存屏幕快照失败：" + ex.Message);
        }
    }

    private async void BtnPower_Click(object sender, RoutedEventArgs e)
    {
        var targets = OnlineTargetClientIds;
        if (targets.Count == 0) { MessageBox.Show(this, "没有在线学生。", "提示"); return; }
        var win = new PowerWindow();
        if (ShowChildDialog(win) != true) return;
        await _server.SendPowerAsync(targets, win.Action, win.DelaySeconds);
    }

    private void BtnHandRaise_Click(object sender, RoutedEventArgs e)
    {
        var win = new HandRaiseListWindow(_handRaises, _students, _server);
        ShowChildDialog(win);
    }

    private void OnHandRaised(HandRaisePayload payload)
    {
        Dispatcher.BeginInvoke(() =>
        {
            _handRaises.Add(payload);
            var session = _students.FirstOrDefault(s => s.Info.StudentId == payload.StudentId);
            var name = session?.Info.StudentName ?? payload.StudentId;
            AppendLog($"【举手】{name}：{payload.Message}");
        });
    }

    private void BtnRollCall_Click(object sender, RoutedEventArgs e)
    {
        var win = new RollCallWindow(_server, _students);
        ShowChildDialog(win);
    }

    private void OnRollCallReported(RollCallReportPayload payload) => Dispatcher.BeginInvoke(() =>
    {
        var session = _students.FirstOrDefault(s => s.Info.StudentId == payload.StudentId);
        var name = session?.Info.StudentName ?? payload.StudentName;
        AppendLog($"点名结果：{name} {(payload.Present ? "已签到" : "缺席")}");
    });

    private void BtnGroup_Click(object sender, RoutedEventArgs e)
    {
        var win = new GroupWindow(_server, _students);
        ShowChildDialog(win);
    }

    private void OnGroupChatReceived(GroupChatPayload payload) => Dispatcher.BeginInvoke(() =>
        AppendLog($"【{payload.GroupName}】{payload.From}：{payload.Text}"));

    private void BtnInternet_Click(object sender, RoutedEventArgs e)
    {
        var win = new InternetPolicyWindow(_server);
        ShowChildDialog(win);
    }

    private void BtnExam_Click(object sender, RoutedEventArgs e)
    {
        var win = new ExamWindow(_server, _students);
        ShowChildDialog(win);
        UpdateBadges();
    }

    private void OnExamSubmitted(ExamReportPayload payload) => Dispatcher.BeginInvoke(() =>
        AppendLog($"【考试】{payload.StudentName} 提交了《{payload.Title}》，得分 {payload.Score}/{payload.Total}"));

    private void BtnHomework_Click(object sender, RoutedEventArgs e)
    {
        var win = new HomeworkWindow(_server, _students);
        ShowChildDialog(win);
    }

    private void OnHomeworkSubmitted(HomeworkSubmitPayload payload, string filePath) => Dispatcher.BeginInvoke(() =>
        AppendLog($"【作业】{payload.StudentName} 提交了：{Path.GetFileName(filePath)}"));


    private void BtnSettings_Click(object sender, RoutedEventArgs e)
    {
        var win = new TeacherSettingsWindow(_port, _discoveryPort, _useMulticast);
        if (ShowChildDialog(win) != true) return;
        var portChanged = win.Port != _port || win.DiscoveryPort != _discoveryPort;
        var modeChanged = win.UseMulticast != _useMulticast;
        _port = win.Port;
        _discoveryPort = win.DiscoveryPort;
        _useMulticast = win.UseMulticast;
        TeacherConfig.SaveIfChanged(TeacherConfig.Serialize(_port, _discoveryPort, _mobilePin, _useMulticast));
        if (modeChanged)
        {
            _server.UseMulticast = _useMulticast;
            _server.Log(_useMulticast
                ? "广播通道已切换为 UDP 组播"
                : "广播通道已切换为 TCP 单播");
            if (_server.IsBroadcasting)
            {
                // 广播中切换通道：先停掉当前广播，下次开始广播即按新通道进行
                _ = _server.StopBroadcastAsync();
                _server.Log("当前广播已停止，请重新点击「开始广播」按新通道推送");
            }
            UpdateBadges();
        }
        if (!portChanged)
        {
            if (!modeChanged) _server.Log("教师端设置已保存（无变更）");
            return;
        }
        _server.Log($"教师端设置已保存：服务端口 {_port}，发现端口 {_discoveryPort}");
        _server.Dispose();
        // 重新创建服务器需要重启程序，这里提示用户
        MessageBox.Show(this, "端口设置已保存，请重启教师端程序后生效。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    // ================= 预览区快捷操作 =================
    private async void BtnDemoSelected_Click(object sender, RoutedEventArgs e)
    {
        if (StudentList.SelectedItem is not StudentSession session)
        {
            MessageBox.Show(this, "请先在左侧选择一名学生。", "提示");
            return;
        }
        if (_server.IsDemoActive)
        {
            await _server.StopDemoAsync();
            UpdateBadges();
            return;
        }
        await _server.StartDemoAsync(session.ClientId, true);
        UpdateBadges();
    }

    private async void BtnBroadcastSelected_Click(object sender, RoutedEventArgs e)
    {
        if (StudentList.SelectedItem is not StudentSession session)
        {
            MessageBox.Show(this, "请先在左侧选择一名学生。", "提示");
            return;
        }
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = "选择要发送给学生机的文件", Filter = "所有文件 (*.*)|*.*" };
        if (dialog.ShowDialog(this) != true) return;
        var win = new FileDistributeWindow(dialog.FileName);
        if (ShowChildDialog(win) != true) return;
        try
        {
            await _server.SendFileWithControlAsync(session.ClientId, dialog.FileName, win.TargetDirectory);
            AppendLog($"已向 {session.Info.StudentName} 发送文件：{Path.GetFileName(dialog.FileName)}");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "发送失败：" + ex.Message, "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void BtnMessageSelected_Click(object sender, RoutedEventArgs e)
    {
        var targets = SelectedClientIds;
        if (targets.Count == 0) { MessageBox.Show(this, "请先选择学生。", "提示"); return; }
        var win = new MessageWindow();
        if (ShowChildDialog(win) != true) return;
        _ = _server.SendMessageAsync(targets, win.MessageText, win.TitleText);
    }

    private void BtnFileSelected_Click(object sender, RoutedEventArgs e)
    {
        var targets = SelectedClientIds;
        if (targets.Count == 0) { MessageBox.Show(this, "请先选择学生。", "提示"); return; }
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = "选择要发送的文件", Filter = "所有文件 (*.*)|*.*" };
        if (dialog.ShowDialog(this) != true) return;
        var win = new FileDistributeWindow(dialog.FileName);
        if (ShowChildDialog(win) != true) return;
        _ = Task.Run(async () =>
        {
            await _server.SendFileToClientsAsync(targets, dialog.FileName, win.TargetDirectory);
            _server.Log($"文件已发送给 {targets.Count} 台学生机：{Path.GetFileName(dialog.FileName)}");
        });
    }

    private void BtnCommandSelected_Click(object sender, RoutedEventArgs e)
    {
        var targets = SelectedClientIds;
        if (targets.Count == 0) { MessageBox.Show(this, "请先选择学生。", "提示"); return; }
        var win = new CommandWindow();
        if (ShowChildDialog(win) != true) return;
        _ = Task.Run(async () =>
        {
            var result = await _server.RunCommandAsync(targets, win.CommandText, win.TimeoutSeconds);
            _server.Log(result == null ? "命令执行超时" : $"命令执行结果：退出码 {result.ExitCode}\n{result.Output}");
        });
    }

    private async void BtnLockSelected_Click(object sender, RoutedEventArgs e)
    {
        var targets = SelectedClientIds;
        if (targets.Count == 0) { MessageBox.Show(this, "请先选择学生。", "提示"); return; }
        await _server.LockAsync(targets, true, "屏幕已锁定，请认真听讲");
    }

    private async void BtnUnlockSelected_Click(object sender, RoutedEventArgs e)
    {
        var targets = SelectedClientIds;
        if (targets.Count == 0) { MessageBox.Show(this, "请先选择学生。", "提示"); return; }
        await _server.LockAsync(targets, false);
    }

    private async void BtnShutdownSelected_Click(object sender, RoutedEventArgs e)
    {
        var targets = SelectedClientIds;
        if (targets.Count == 0) { MessageBox.Show(this, "请先选择学生。", "提示"); return; }
        var confirm = MessageBox.Show(this, $"确定要关闭选中的 {targets.Count} 台学生机吗？", "远程关机确认", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;
        await _server.SendPowerAsync(targets, PowerActionKind.Shutdown, 5);
    }

    private void BtnClearLog_Click(object sender, RoutedEventArgs e) => LogBox.Clear();

    private void BtnToggleLog_Click(object sender, RoutedEventArgs e)
    {
        var collapsed = LogBox.Visibility == Visibility.Collapsed;
        LogBox.Visibility = collapsed ? Visibility.Visible : Visibility.Collapsed;
        BtnToggleLog.Content = collapsed ? "收起" : "展开";
    }

    // ================= 屏幕批注 =================
    private async void BtnAnnotation_Click(object sender, RoutedEventArgs e)
    {
        if (_annotationWindow != null)
        {
            _annotationWindow.Close();
            return;
        }
        if (!_server.IsBroadcasting)
        {
            try
            {
                await _server.StartBroadcastAsync();
                _annotationAutoBroadcast = true;
                UpdateBadges();
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "开始广播失败：" + ex.Message, "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }
        _annotationWindow = new AnnotationWindow(_server);
        _annotationWindow.Closed += (_, _) =>
        {
            _annotationWindow = null;
            BtnAnnotation.Content = "屏幕批注";
            if (_annotationAutoBroadcast)
            {
                _annotationAutoBroadcast = false;
                _ = StopBroadcastFromAnnotationAsync();
            }
        };
        _annotationWindow.Show();
        BtnAnnotation.Content = "结束批注";
        _server.Log("已进入屏幕批注模式：在屏幕上圈画即可同步到学生端（按 Esc 或点“结束批注”退出）");
    }

    private async Task StopBroadcastFromAnnotationAsync()
    {
        try
        {
            if (_server.IsBroadcasting) await _server.StopBroadcastAsync();
            UpdateBadges();
        }
        catch { }
    }

    // ================= 手机遥控 =================
    private void BtnMobile_Click(object sender, RoutedEventArgs e)
    {
        if (_mobileWindow != null)
        {
            _mobileWindow.Activate();
            return;
        }
        _webServer ??= new MobileWebServer(_server) { Pin = _mobilePin };
        if (!_webServer.IsRunning) _webServer.Start();
        _mobileWindow = new MobileControlWindow(_webServer);
        _mobileWindow.Closed += (_, _) =>
        {
            _mobileWindow = null;
            // 窗口里可能改过口令，同步回内存并持久化
            if (_webServer.Pin != _mobilePin)
            {
                _mobilePin = _webServer.Pin;
                TeacherConfig.SaveIfChanged(TeacherConfig.Serialize(_port, _discoveryPort, _mobilePin, _useMulticast));
            }
        };
        ShowChildDialog(_mobileWindow);
    }

    // ================= 严格模式（防逃课） =================
    private async void BtnStrict_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var on = !_server.StrictMode;
            if (on)
            {
                var confirm = MessageBox.Show(this,
                    "开启严格模式后，学生端将：\n\n" +
                    "· 禁止关闭（关闭按钮/Alt+F4 无效）\n" +
                    "· 屏蔽 Win 键、Alt+Tab、Ctrl+Shift+Esc\n" +
                    "· 自动关闭任务管理器\n" +
                    "· 学生端进程被结束后自动重新拉起（守护进程）\n\n" +
                    "确定要对全体在线学生开启吗？",
                    "严格模式", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (confirm != MessageBoxResult.Yes) return;
            }
            await _server.SetStrictModeAsync(on);
            UpdateStrictButton();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "切换严格模式失败：" + ex.Message, "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void UpdateStrictButton()
    {
        BtnStrict.Content = _server.StrictMode ? "严格模式：已开启" : "严格模式";
        BtnStrict.Style = (Style)FindResource(_server.StrictMode ? "ToolDangerButton" : "ToolGhostButton");
    }

    // ================= 弹幕墙 =================
    private void BtnDanmaku_Click(object sender, RoutedEventArgs e)
    {
        if (_danmakuWindow != null)
        {
            _danmakuWindow.Activate();
            return;
        }
        _danmakuWindow = new DanmakuWallWindow(_server) { Owner = this };
        _danmakuWindow.Closed += (_, _) => _danmakuWindow = null;
        _danmakuWindow.Show();
    }

    /// <summary>
    /// 以主窗口为 Owner 显示子窗口，并在显示前统一修正位置：
    /// 始终居中到主窗口所在显示器的工作区、超出屏幕时自动缩小，
    /// 避免 CenterOwner 在主窗口最大化/多屏/小屏时把子窗口算到屏幕外。
    /// </summary>
    private bool? ShowChildDialog(Window window)
    {
        window.Owner = this;
        WindowPlacement.Attach(window, this);
        return window.ShowDialog();
    }
}
