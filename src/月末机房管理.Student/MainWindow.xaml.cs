using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Ellipse = System.Windows.Shapes.Ellipse;
using Polyline = System.Windows.Shapes.Polyline;
using 月末机房管理.Core;

namespace 月末机房管理.Student;

public partial class MainWindow : Window
{
    private readonly StudentService _service;
    private readonly DispatcherTimer _examTimer;
    private readonly DispatcherTimer _heartbeatTimer;
    private readonly DispatcherTimer _demoInputTimer;
    private ExamStartPayload? _currentExam;
    private DateTime _examEnd;
    private readonly List<QuestionView> _questionViews = new();
    private HomeworkPublishPayload? _currentHomework;
    private readonly ObservableCollection<string> _groupMessages = new();
    private readonly List<(int Vk, bool Down, bool Extended)> _pendingInputs = new();
    private readonly object _inputLock = new();
    private bool _examSubmitted;
    private bool _examActive;
    private DateTime _examStartTime;
    private double _inputScaleX = 1;
    private double _inputScaleY = 1;
    private string _demoStudentId = "";
    private bool _handRaised;
    private BroadcastWindow? _broadcastWindow;
    private LockWindow? _lockWindow;
    private TrayIconHelper? _tray;
    private System.Windows.Forms.ToolStripMenuItem? _trayExitItem;
    private bool _exitRequested;
    private bool _trayBalloonShown;
    private bool _inTrayTransition;

    public MainWindow(StudentService service)
    {
        InitializeComponent();
        WindowPlacement.Attach(this);
        SetupTray();
        _service = service;
        _service.StatusChanged += OnStatusChanged;
        _service.MessageReceived += OnMessageReceived;
        _service.ScreenLockChanged += OnScreenLockChanged;
        _service.BroadcastStarted += OnBroadcastStarted;
        _service.BroadcastStopped += OnBroadcastStopped;
        _service.BroadcastFrame += OnBroadcastFrame;
        _service.DemoStarted += OnDemoStarted;
        _service.DemoStopped += OnDemoStopped;
        _service.DemoFrame += OnDemoFrame;
        _service.FileReceived += path => Dispatcher.BeginInvoke(() => AppendLog("收到文件：" + path));
        _service.LogAdded += line => Dispatcher.BeginInvoke(() => AppendLog(line));
        _service.ExamStarted += OnExamStarted;
        _service.ExamStopped += OnExamStopped;
        _service.HomeworkPublished += OnHomeworkPublished;
        _service.HomeworkStopped += OnHomeworkStopped;
        _service.GroupAssigned += OnGroupAssigned;
        _service.GroupChatReceived += OnGroupChatReceived;
        _service.GroupDissolved += OnGroupDissolved;
        _service.InternetPolicyChanged += OnInternetPolicyChanged;
        _service.HandRaiseAcknowledged += OnHandRaiseAcknowledged;
        _service.RollCallRequested += OnRollCallRequested;
        _service.AnnotationReceived += OnAnnotationReceived;
        _service.StrictModeChanged += OnStrictModeChanged;

        _examTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _examTimer.Tick += ExamTimer_Tick;
        _heartbeatTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _heartbeatTimer.Tick += (_, _) => { if (_service.IsConnected) _ = _service.SendAsync(MessageType.Heartbeat, null); };
        _heartbeatTimer.Start();

        _demoInputTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        _demoInputTimer.Tick += (_, _) => FlushDemoInput();

        StateChanged += (_, _) =>
        {
            // 严格模式下保持常规最小化到任务栏，方便学生随时恢复主窗口举手/发弹幕
            if (WindowState == WindowState.Minimized && !_exitRequested && !_service.IsStrictMode && !_inTrayTransition)
                HideToTray();
        };

        Loaded += (_, _) => RefreshInfo();
        Closing += (_, e) =>
        {
            // 严格模式：禁止关闭学生端（教师关闭严格模式后即可正常退出）
            if (_service.IsStrictMode && !_exitRequested)
            {
                e.Cancel = true;
                MessageBox.Show(this, "当前处于教师端严格模式，无法退出。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (!_exitRequested)
            {
                e.Cancel = true;
                HideToTray(showBalloon: true);
                return;
            }
            _examTimer.Stop();
            _heartbeatTimer.Stop();
            _demoInputTimer.Stop();
            try { _tray?.Dispose(); } catch { }
        };
    }

    private void SetupTray()
    {
        _tray = new TrayIconHelper("月末机房管理 · 学生端", ShowFromTray);
        _tray.AddMenuItem("显示主窗口", ShowFromTray);
        _tray.AddMenuItem("隐藏到托盘", () => HideToTray());
        _tray.AddSeparator();
        _trayExitItem = _tray.AddMenuItem("退出学生端", () =>
        {
            if (_service.IsStrictMode)
            {
                MessageBox.Show(this, "当前处于教师端严格模式，无法退出。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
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
            _tray?.ShowBalloon("月末机房管理 · 学生端", "已最小化到托盘，双击托盘图标或右键菜单可恢复窗口");
        }
    }

    private void UpdateTrayText()
    {
        if (_tray == null) return;
        var state = _service.IsStrictMode ? "严格模式" : (_service.IsScreenLocked ? "已锁定" : (_service.IsBroadcastActive ? "正在听讲" : (_service.IsConnected ? "已连接" : "未连接")));
        _tray.Text = $"月末机房管理 · 学生端 · {state}";
        if (_trayExitItem != null) _trayExitItem.Enabled = !_service.IsStrictMode;
    }

    /// <summary>L+Y+M 紧急退出后门调用：释放托盘图标并允许窗口关闭。</summary>
    public void PrepareForceExit()
    {
        _exitRequested = true;
        try { _tray?.Dispose(); } catch { }
        _tray = null;
    }

    private void RefreshInfo()
    {
        StudentInfoText.Text = $"{_service.StudentName} · {_service.MachineName}";
        NameText.Text = _service.StudentName;
        MachineText.Text = _service.MachineName;
        GroupText.Text = string.IsNullOrEmpty(_service.CurrentGroup) ? "未分组" : _service.CurrentGroup;
        ScreenStateText.Text = _service.IsScreenLocked ? "已锁定" : "正常";
        ScreenStateText.Foreground = _service.IsScreenLocked
            ? (Brush)FindResource("DangerBrush")
            : (Brush)FindResource("SuccessBrush");
        ReceiveDirText.Text = _service.ReceiveDirectory;
        InternetText.Text = HostsFileManager.IsBlocked() ? "已限制" : "未限制";
        InternetText.Foreground = HostsFileManager.IsBlocked() ? (Brush)FindResource("DangerBrush") : (Brush)FindResource("TextBrush");
        GroupPanel.Visibility = string.IsNullOrEmpty(_service.CurrentGroup) ? Visibility.Collapsed : Visibility.Visible;
        GroupTitleText.Text = $"分组讨论 · {_service.CurrentGroup}";
        UpdateTrayText();
    }

    private void OnStatusChanged(string status)
    {
        Dispatcher.BeginInvoke(() =>
        {
            StatusText.Text = status;
            StatusDot.Fill = _service.IsConnected ? new SolidColorBrush(Color.FromRgb(34, 197, 94)) : new SolidColorBrush(Color.FromRgb(245, 158, 11));
            RefreshInfo();
        });
    }

    private void AppendLog(string line)
    {
        LogBox.AppendText(line + Environment.NewLine);
        LogBox.ScrollToEnd();
    }

    private void OnMessageReceived(MessagePayload payload)
    {
        Dispatcher.BeginInvoke(() =>
        {
            AppendLog($"【教师消息】{payload.Text}");
            // 广播/锁屏期间以强制全屏窗口为 Owner 弹出，保证消息显示在最上层
            var owner = GetTopmostWindow();
            if (owner != null)
                MessageBox.Show(owner, payload.Text, string.IsNullOrEmpty(payload.Title) ? "教师消息" : payload.Title, MessageBoxButton.OK, MessageBoxImage.Information);
            else
                MessageBox.Show(this, payload.Text, string.IsNullOrEmpty(payload.Title) ? "教师消息" : payload.Title, MessageBoxButton.OK, MessageBoxImage.Information);
        });
    }

    /// <summary>当前位于最上层的窗口（锁屏窗口 > 广播窗口 > 主窗口），用于让弹窗显示在全屏层之上。</summary>
    private Window? GetTopmostWindow()
    {
        if (_lockWindow != null) return _lockWindow;
        if (_broadcastWindow != null) return _broadcastWindow;
        return null;
    }

    private void OnScreenLockChanged(bool locked, string? reason)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (Application.Current is App app && app.IsForceExiting) return;
            if (locked)
            {
                if (_lockWindow == null)
                {
                    _lockWindow = new LockWindow(reason);
                    _lockWindow.Show();
                }
                else
                {
                    _lockWindow.SetReason(reason);
                    _lockWindow.Activate();
                }
            }
            else
            {
                _lockWindow?.ForceClose();
                _lockWindow = null;
            }
            ScreenStateText.Text = locked ? "已锁定" : "正常";
            AppendLog(locked ? "屏幕已被教师锁定（强制全屏）" : "屏幕已解锁");
            RefreshInfo();
        });
    }

    private void OnBroadcastStarted()
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (Application.Current is App app && app.IsForceExiting) return;
            if (_broadcastWindow == null)
            {
                _broadcastWindow = new BroadcastWindow();
                _broadcastWindow.Show();
            }
            else
            {
                _broadcastWindow.Activate();
            }
            RefreshInfo();
        });
    }

    private void OnBroadcastStopped()
    {
        Dispatcher.BeginInvoke(() =>
        {
            _broadcastWindow?.ForceClose();
            _broadcastWindow = null;
            RefreshInfo();
        });
    }

    private void OnBroadcastFrame(BitmapSource image)
    {
        Dispatcher.BeginInvoke(() => _broadcastWindow?.SetFrame(image));
    }

    // ============ 教师批注叠加 ============
    private void OnAnnotationReceived(AnnotationPayload payload)
    {
        Dispatcher.BeginInvoke(() => _broadcastWindow?.HandleAnnotation(payload));
    }

    private void OnStrictModeChanged(bool enabled)
    {
        Dispatcher.BeginInvoke(() =>
        {
            StrictBadge.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
            UpdateTrayText();
            AppendLog(enabled
                ? "教师已开启严格模式：请勿尝试退出，退出热键已屏蔽"
                : "教师已关闭严格模式");
        });
    }

    private void BtnDanmaku_Click(object sender, RoutedEventArgs e)
    {
        if (!_service.IsConnected)
        {
            MessageBox.Show(this, "尚未连接教师端，无法发送弹幕。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var win = new DanmakuWindow();
        if (ShowChildDialog(win) == true && win.MessageText.Length > 0)
        {
            _ = _service.SendDanmakuAsync(win.MessageText, win.Anonymous);
            AppendLog(win.Anonymous ? "已匿名发送弹幕" : "已发送弹幕：" + win.MessageText);
        }
    }

    private void OnDemoStarted(DemoStartPayload payload)
    {
        Dispatcher.BeginInvoke(() =>
        {
            _demoStudentId = payload.StudentId;
            DemoPanel.Visibility = Visibility.Visible;
            IdlePanel.Visibility = Visibility.Collapsed;
            DemoText.Text = payload.StudentId == _service.StudentId ? "你正在演示（教师可远程控制你的鼠标键盘）" : $"同学演示中 · {payload.StudentId[..Math.Min(8, payload.StudentId.Length)]}";
            if (payload.StudentId == _service.StudentId && payload.Width > 0 && payload.Height > 0)
            {
                _inputScaleX = payload.Width / 1920.0;
                _inputScaleY = payload.Height / 1080.0;
            }
            _demoInputTimer.Start();
        });
    }

    private void OnDemoStopped()
    {
        Dispatcher.BeginInvoke(() =>
        {
            DemoPanel.Visibility = Visibility.Collapsed;
            DemoImage.Source = null;
            _demoStudentId = "";
            _demoInputTimer.Stop();
            if (ExamPanel.Visibility != Visibility.Visible && HomeworkPanel.Visibility != Visibility.Visible && DemoPanel.Visibility != Visibility.Visible)
                IdlePanel.Visibility = Visibility.Visible;
        });
    }

    private void OnDemoFrame(BitmapSource image)
    {
        Dispatcher.BeginInvoke(() => DemoImage.Source = image);
    }

    private void OnInternetPolicyChanged(InternetPolicyPayload policy)
    {
        Dispatcher.BeginInvoke(() =>
        {
            AppendLog(policy.BlockInternet
                ? "教师已开启上网限制（hosts 屏蔽常见网站）"
                : "教师已解除上网限制");
            RefreshInfo();
        });
    }

    private void OnHandRaiseAcknowledged(HandRaiseAckPayload ack)
    {
        Dispatcher.BeginInvoke(() =>
        {
            _handRaised = ack.Accepted;
            BtnRaise.Content = ack.Accepted ? "已举手" : "举手";
            AppendLog(ack.Accepted ? "教师已收到你的举手请求" : "举手请求未被接受");
        });
    }

    private void OnRollCallRequested()
    {
        Dispatcher.BeginInvoke(() =>
        {
            var result = MessageBox.Show(this, "教师正在进行电子点名，请确认你是否在座位上。\n\n点击“是”表示在座，点击“否”表示缺席。",
                "电子点名", MessageBoxButton.YesNo, MessageBoxImage.Question);
            _ = _service.SubmitRollCallAsync(result == MessageBoxResult.Yes);
            AppendLog(result == MessageBoxResult.Yes ? "已签到（在座）" : "已提交缺席");
        });
    }

    // ============ 考试 ============
    private void OnExamStarted(ExamStartPayload exam)
    {
        Dispatcher.BeginInvoke(() =>
        {
            _currentExam = exam;
            _examActive = true;
            _examSubmitted = false;
            _examStartTime = DateTime.Now;
            _examEnd = DateTime.Now.AddMinutes(Math.Max(1, exam.DurationMinutes));
            ExamTitleText.Text = exam.Title;
            ExamQuestionsPanel.Children.Clear();
            _questionViews.Clear();
            var order = Enumerable.Range(0, exam.Questions.Length).ToList();
            if (exam.ShuffleQuestions)
            {
                var rng = new Random();
                for (var i = order.Count - 1; i > 0; i--)
                {
                    var j = rng.Next(i + 1);
                    (order[i], order[j]) = (order[j], order[i]);
                }
            }
            var index = 1;
            foreach (var qIdx in order)
            {
                var question = exam.Questions[qIdx];
                var choices = qIdx < exam.Choices.Length ? exam.Choices[qIdx] : "";
                var correct = qIdx < exam.CorrectAnswers.Length ? exam.CorrectAnswers[qIdx] : -1;
                var view = BuildQuestionView(index, question, choices, qIdx, correct);
                _questionViews.Add(view);
                ExamQuestionsPanel.Children.Add(view.Container);
                index++;
            }
            ExamProgressText.Text = $"共 {_questionViews.Count} 题";
            ExamPanel.Visibility = Visibility.Visible;
            IdlePanel.Visibility = Visibility.Collapsed;
            HomeworkPanel.Visibility = Visibility.Collapsed;
            _examTimer.Start();
            ExamTimer_Tick(null, EventArgs.Empty);
            AppendLog("开始考试：" + exam.Title);
            RefreshInfo();
        });
    }

    private QuestionView BuildQuestionView(int displayNumber, string question, string choicesText, int originalIndex, int correct)
    {
        var container = new StackPanel { Margin = new Thickness(0, 0, 0, 16) };
        var qText = new TextBlock
        {
            Text = $"{displayNumber}. {question}",
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(30, 41, 59)),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8),
        };
        container.Children.Add(qText);
        var choicePanel = new StackPanel();
        container.Children.Add(choicePanel);
        var choices = choicesText.Split('|', StringSplitOptions.RemoveEmptyEntries);
        var view = new QuestionView(originalIndex, correct, choicePanel);
        for (var i = 0; i < choices.Length; i++)
        {
            var idx = i;
            var rb = new RadioButton
            {
                Content = $"{(char)('A' + i)}. {choices[i].Trim()}",
                GroupName = "ExamQ_" + originalIndex,
                Margin = new Thickness(8, 4, 0, 4),
                FontSize = 14,
            };
            rb.Checked += (_, _) =>
            {
                view.Selected = idx;
                UpdateExamProgress();
            };
            view.Options.Add(rb);
            choicePanel.Children.Add(rb);
        }
        return view;
    }

    private void UpdateExamProgress()
    {
        var answered = _questionViews.Count(v => v.Selected >= 0);
        ExamProgressText.Text = $"已答 {answered}/{_questionViews.Count} 题";
    }

    private void ExamTimer_Tick(object? sender, EventArgs e)
    {
        if (!_examActive) return;
        var remaining = _examEnd - DateTime.Now;
        if (remaining < TimeSpan.Zero) remaining = TimeSpan.Zero;
        ExamTimerText.Text = $"剩余 {remaining.Minutes:00}:{remaining.Seconds:00}";
        if (remaining <= TimeSpan.Zero && !_examSubmitted)
        {
            _examSubmitted = true;
            SubmitExam(auto: true);
        }
    }

    private void BtnSubmitExam_Click(object sender, RoutedEventArgs e)
    {
        if (!_examActive || _examSubmitted) return;
        var unanswered = _questionViews.Count(v => v.Selected < 0);
        var confirm = MessageBox.Show(this,
            unanswered > 0 ? $"还有 {unanswered} 题未作答，确定要提交试卷吗？" : "确定要提交试卷吗？",
            "提交确认", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;
        _examSubmitted = true;
        SubmitExam(auto: false);
    }

    private void SubmitExam(bool auto)
    {
        if (_currentExam == null) return;
        var exam = _currentExam;
        var answers = new int[exam.Questions.Length];
        for (var i = 0; i < answers.Length; i++) answers[i] = -1;
        foreach (var v in _questionViews)
        {
            if (v.OriginalIndex >= 0 && v.OriginalIndex < answers.Length)
                answers[v.OriginalIndex] = v.Selected;
        }
        var score = 0;
        for (var i = 0; i < answers.Length; i++)
        {
            var correct = i < exam.CorrectAnswers.Length ? exam.CorrectAnswers[i] : -1;
            if (answers[i] >= 0 && answers[i] == correct) score++;
        }
        var total = answers.Length;
        _ = _service.SubmitExamAsync(exam.ExamId, answers, score, total);
        _examActive = false;
        _examTimer.Stop();
        var elapsed = DateTime.Now - _examStartTime;
        MessageBox.Show(this, $"{(auto ? "考试时间到，已自动提交。" : "试卷已提交。")}\n得分：{score} / {total}\n用时：{(int)elapsed.TotalMinutes} 分 {elapsed.Seconds} 秒",
            "提交成功", MessageBoxButton.OK, MessageBoxImage.Information);
        AppendLog($"考试已提交，得分 {score}/{total}");
        ExamPanel.Visibility = Visibility.Collapsed;
        if (ExamPanel.Visibility != Visibility.Visible && HomeworkPanel.Visibility != Visibility.Visible && DemoPanel.Visibility != Visibility.Visible)
            IdlePanel.Visibility = Visibility.Visible;
        RefreshInfo();
    }

    private void OnExamStopped()
    {
        Dispatcher.BeginInvoke(() =>
        {
            _examActive = false;
            _examTimer.Stop();
            ExamPanel.Visibility = Visibility.Collapsed;
            if (ExamPanel.Visibility != Visibility.Visible && HomeworkPanel.Visibility != Visibility.Visible && DemoPanel.Visibility != Visibility.Visible)
                IdlePanel.Visibility = Visibility.Visible;
            RefreshInfo();
        });
    }

    // ============ 作业 ============
    private void OnHomeworkPublished(HomeworkPublishPayload homework)
    {
        Dispatcher.BeginInvoke(() =>
        {
            _currentHomework = homework;
            HomeworkTitleText.Text = homework.Title;
            HomeworkDescText.Text = string.IsNullOrEmpty(homework.Description) ? "请按要求完成作业并上传文件" : homework.Description;
            HomeworkDeadlineText.Text = homework.Deadline.HasValue ? $"截止时间：{homework.Deadline:yyyy-MM-dd HH:mm}" : "";
            HomeworkStatusText.Text = "";
            HomeworkPanel.Visibility = Visibility.Visible;
            IdlePanel.Visibility = Visibility.Collapsed;
            AppendLog("收到作业：" + homework.Title);
        });
    }

    private void OnHomeworkStopped(string homeworkId)
    {
        Dispatcher.BeginInvoke(() =>
        {
            HomeworkPanel.Visibility = Visibility.Collapsed;
            if (ExamPanel.Visibility != Visibility.Visible && DemoPanel.Visibility != Visibility.Visible && HomeworkPanel.Visibility != Visibility.Visible)
                IdlePanel.Visibility = Visibility.Visible;
            _currentHomework = null;
        });
    }

    private async void BtnSubmitHomework_Click(object sender, RoutedEventArgs e)
    {
        if (_currentHomework == null) return;
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择要提交的作业文件",
            Filter = "所有文件 (*.*)|*.*",
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            HomeworkStatusText.Text = "正在上传...";
            await _service.SubmitHomeworkFileAsync(_currentHomework, dialog.FileName);
            HomeworkStatusText.Text = $"已提交：{Path.GetFileName(dialog.FileName)}";
            AppendLog("作业已提交：" + Path.GetFileName(dialog.FileName));
        }
        catch (Exception ex)
        {
            HomeworkStatusText.Text = "提交失败：" + ex.Message;
        }
    }

    // ============ 分组讨论 ============
    private void OnGroupAssigned(GroupAssignPayload group)
    {
        Dispatcher.BeginInvoke(() =>
        {
            _groupMessages.Clear();
            GroupChatText.Text = "";
            GroupTitleText.Text = $"分组讨论 · {group.GroupName}";
            GroupTopicText.Text = string.IsNullOrEmpty(group.DiscussionTopic) ? "请与组内同学交流讨论" : "讨论主题：" + group.DiscussionTopic;
            GroupChatInput.IsEnabled = group.EnableChat;
            GroupPanel.Visibility = Visibility.Visible;
            AppendLog($"你已被分到分组：{group.GroupName}");
            RefreshInfo();
        });
    }

    private void OnGroupChatReceived(GroupChatPayload chat)
    {
        Dispatcher.BeginInvoke(() =>
        {
            _groupMessages.Add($"{chat.From}：{chat.Text}");
            GroupChatText.Text = string.Join(Environment.NewLine, _groupMessages);
            GroupChatScroll.ScrollToEnd();
        });
    }

    private void OnGroupDissolved()
    {
        Dispatcher.BeginInvoke(() =>
        {
            GroupPanel.Visibility = Visibility.Collapsed;
            GroupChatText.Text = "";
            _groupMessages.Clear();
            AppendLog("分组讨论已结束");
            RefreshInfo();
        });
    }

    private void BtnGroupSend_Click(object sender, RoutedEventArgs e) => SendGroupMessage();

    private void GroupChatInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            SendGroupMessage();
            e.Handled = true;
        }
    }

    private void SendGroupMessage()
    {
        var text = GroupChatInput.Text.Trim();
        if (text.Length == 0) return;
        GroupChatInput.Text = "";
        _ = _service.SendGroupChatAsync(text);
        OnGroupChatReceived(new GroupChatPayload(_service.CurrentGroup, "我", text));
    }

    // ============ 按钮 ============
    private async void BtnReconnect_Click(object sender, RoutedEventArgs e)
    {
        BtnReconnect.IsEnabled = false;
        try { await _service.ReconnectNowAsync(); }
        finally { BtnReconnect.IsEnabled = true; }
    }

    private void BtnSettings_Click(object sender, RoutedEventArgs e)
    {
        var win = new SettingsWindow(_service.Config);
        if (ShowChildDialog(win) == true)
        {
            _service.UpdateConfig(win.StudentName, win.TeacherIp, win.Port, win.ReceiveDirectory);
            RefreshInfo();
            AppendLog("设置已保存，正在重新连接...");
            _ = _service.ReconnectNowAsync();
        }
    }

    private async void BtnRaise_Click(object sender, RoutedEventArgs e)
    {
        if (!_service.IsConnected)
        {
            MessageBox.Show(this, "尚未连接教师端，无法举手。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (_handRaised)
        {
            MessageBox.Show(this, "你已经举手了，请等待教师回应。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var win = new HandRaiseWindow();
        if (ShowChildDialog(win) == true)
        {
            await _service.RaiseHandAsync(win.MessageText);
            BtnRaise.Content = "已举手";
            AppendLog("已向教师举手：" + win.MessageText);
        }
    }

    private void BtnOpenReceiveDir_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_service.ReceiveDirectory);
            Process.Start(new ProcessStartInfo("explorer.exe", _service.ReceiveDirectory) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppendLog("打开目录失败：" + ex.Message);
        }
    }

    // ============ 演示时教师远程控制 ============
    private void FlushDemoInput()
    {
        if (_demoStudentId != _service.StudentId) return;
        lock (_inputLock)
        {
            foreach (var (vk, down, extended) in _pendingInputs)
                InputInjector.InjectKey(vk, down, extended);
            _pendingInputs.Clear();
        }
    }

    public void QueueKey(int vk, bool down, bool extended)
    {
        if (_demoStudentId != _service.StudentId) return;
        lock (_inputLock) _pendingInputs.Add((vk, down, extended));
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

    private sealed class QuestionView
    {
        public int OriginalIndex { get; }
        public int Correct { get; }
        public StackPanel Container { get; }
        public List<RadioButton> Options { get; } = new();
        public int Selected { get; set; } = -1;

        public QuestionView(int originalIndex, int correct, StackPanel container)
        {
            OriginalIndex = originalIndex;
            Correct = correct;
            Container = container;
        }
    }
}
