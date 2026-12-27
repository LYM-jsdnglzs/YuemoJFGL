using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media.Imaging;
using 月末机房管理.Core;

namespace 月末机房管理.Teacher;

public sealed class StudentSession : INotifyPropertyChanged
{
    private StudentInfo _info = new();
    private BitmapSource? _thumbnail;
    private string _statusText = "在线";

    public Guid ClientId { get; init; }

    public StudentInfo Info
    {
        get => _info;
        set
        {
            if (ReferenceEquals(_info, value)) return;
            _info = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(DisplayName));
        }
    }

    public BitmapSource? Thumbnail
    {
        get => _thumbnail;
        set
        {
            if (ReferenceEquals(_thumbnail, value)) return;
            _thumbnail = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasThumbnail));
        }
    }

    public bool HasThumbnail => _thumbnail != null;

    public DateTime LastFrameAt { get; set; }

    public string StatusText
    {
        get => _statusText;
        set
        {
            if (_statusText == value) return;
            _statusText = value;
            OnPropertyChanged();
        }
    }

    public string DisplayName => string.IsNullOrWhiteSpace(_info.StudentName) ? _info.MachineName : _info.StudentName;

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class TeacherServer : IDisposable
{
    private readonly TeacherClient _server = new();
    private readonly ConcurrentDictionary<Guid, StudentSession> _sessions = new();
    private readonly ConcurrentDictionary<string, Guid> _studentIdMap = new();
    private readonly ConcurrentDictionary<string, PendingTransfer> _fileTransfers = new();
    private readonly ConcurrentDictionary<string, FileSubmitReceiver> _submitReceivers = new();
    private readonly ConcurrentDictionary<Guid, FileSubmitReceiver> _submitReceiversByClient = new();
    private readonly string _submitRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "月末机房管理", "作业提交");
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource<CommandResultPayload>> _commandWaiters = new();
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource<CommandResultPayload>> _commandWaitersByClient = new();
    private readonly ConcurrentDictionary<string, ExamSession> _exams = new();
    private readonly ConcurrentDictionary<string, HomeworkSession> _homeworks = new();
    private readonly ConcurrentDictionary<string, RollCallSession> _rollCalls = new();
    private readonly ConcurrentDictionary<Guid, ConcurrentQueue<byte[]>> _monitorQueues = new();
    private readonly ConcurrentDictionary<Guid, DateTime> _monitorLast = new();
    private readonly ConcurrentDictionary<Guid, int> _monitorBusy = new();
    private CancellationTokenSource? _cts;
    private Task? _monitorTask;
    private bool _monitorEnabled;
    private volatile bool _broadcastActive;
    private string _broadcastSessionId = "";
    private volatile bool _demoActive;
    private Guid _demoClientId;
    private Guid _demoStudentClientId;
    private string _demoSessionId = "";
    private readonly object _sendLock = new();
    private int _frameBusy;
    private volatile bool _disposed;
    private MulticastFrameSender? _multicastSender;
    private byte[]? _lastBroadcastFrame;
    private byte[]? _lastBroadcastSignature;
    private DateTime _lastBroadcastChangeAt = DateTime.MinValue;
    private readonly ConcurrentDictionary<string, int> _snapshotRequests = new();
    private readonly ConcurrentDictionary<string, string> _snapshotDirs = new();
    // 广播实时统计（供状态栏显示帧率与单帧大小）
    private long _broadcastFramesSent;
    private long _broadcastBytesSent;
    private long _broadcastFramesSkipped;
    private long _broadcastFramesTotal;
    private DateTime _broadcastStatsSince = DateTime.MinValue;
    private readonly object _broadcastStatsLock = new();

    public ObservableCollection<StudentSession> Sessions { get; } = new();
    public int Port { get; private set; } = Protocol.DefaultPort;
    public int DiscoveryPort { get; private set; } = Protocol.DefaultPort + 1;
    public bool IsBroadcasting => _broadcastActive;
    public bool IsDemoActive => _demoActive;
    public bool IsMonitorEnabled => _monitorEnabled;
    public Guid DemoClientId => _demoClientId;
    public ExamSession? ActiveExam { get; private set; }
    public HomeworkSession? ActiveHomework { get; private set; }
    public RollCallSession? ActiveRollCall { get; private set; }
    public bool InternetBlocked { get; private set; }
    public string[] InternetCustomHosts { get; private set; } = Array.Empty<string>();
    public string CurrentGroupTopic { get; private set; } = "";
    public Dictionary<string, List<Guid>> CurrentGroups { get; private set; } = new();
    public bool StrictMode { get; private set; }
    public List<HandRaisePayload> HandRaises { get; } = new();
    /// <summary>广播是否使用 UDP 组播（默认开启，创建失败时自动回退单播）。</summary>
    public bool UseMulticast { get; set; } = true;
    public bool IsMulticastActive => _multicastSender != null && UseMulticast && _broadcastActive;
    public long MulticastFramesSent => _multicastSender?.FramesSent ?? 0;
    public long MulticastBytesSent => _multicastSender?.BytesSent ?? 0;
    public long MulticastDatagramsSent => _multicastSender?.DatagramsSent ?? 0;
    public long BroadcastFramesSent => Interlocked.Read(ref _broadcastFramesSent);
    public long BroadcastBytesSent => Interlocked.Read(ref _broadcastBytesSent);
    public long BroadcastFramesSkipped => Interlocked.Read(ref _broadcastFramesSkipped);
    public long BroadcastFramesCaptured => Interlocked.Read(ref _broadcastFramesTotal);

    /// <summary>取广播实时统计并重置窗口：返回实际发送帧率、捕获帧率、平均单帧字节数、跳过帧数。</summary>
    public (double Fps, double CaptureFps, int AvgFrameBytes, long Skipped) TakeBroadcastStats()
    {
        lock (_broadcastStatsLock)
        {
            var now = DateTime.Now;
            var seconds = _broadcastStatsSince == DateTime.MinValue ? 0 : (now - _broadcastStatsSince).TotalSeconds;
            var frames = _broadcastFramesSent;
            var captured = _broadcastFramesTotal;
            var bytes = _broadcastBytesSent;
            var skipped = _broadcastFramesSkipped;
            _broadcastFramesSent = 0;
            _broadcastBytesSent = 0;
            _broadcastFramesSkipped = 0;
            _broadcastFramesTotal = 0;
            _broadcastStatsSince = now;
            if (seconds <= 0.05) return (0, 0, 0, skipped);
            var avg = frames > 0 ? (int)(bytes / frames) : 0;
            return (frames / seconds, captured / seconds, avg, skipped);
        }
    }

    public event Action? SessionsChanged;
    public event Action<Guid>? FrameReceived;
    public event Action<string>? LogAdded;
    public event Action<StudentInfo>? StudentStatusUpdated;
    public event Action<HandRaisePayload>? HandRaised;
    public event Action<CommandResultPayload>? CommandResultReceived;
    public event Action<FileTransferProgress>? FileTransferProgress;
    public event Action<ExamReportPayload>? ExamSubmitted;
    public event Action<HomeworkSubmitPayload, string>? HomeworkSubmitted;
    public event Action<RollCallReportPayload>? RollCallReported;
    public event Action<GroupChatPayload>? GroupChatReceived;
    public event Action<bool>? MonitorStateChanged;
    public event Action? DemoStopped;
    public event Action? BroadcastStopped;
    public event Action? PowerActionSent;
    public event Action<DemoInputPayload>? DemoInputReceived;
    public event Action<InternetPolicyPayload>? InternetPolicyUpdated;
    public event Action<DanmakuPayload>? DanmakuReceived;
    public event Action<ExamAlertPayload>? ExamAlertReceived;
    public event Action<SnapshotResultPayload, byte[]>? SnapshotReceived;

    /// <summary>某次快照请求对应的汇总目录（同一次请求的多台学生机写入同一目录）。</summary>
    public string? GetSnapshotDirectory(string requestId)
        => _snapshotDirs.TryGetValue(requestId, out var dir) ? dir : null;

    public TeacherServer()
    {
        _server.MessageReceived += OnMessage;
        _server.ClientDisconnected += OnClientDisconnected;
        _server.Log += m => Log(m);
    }

    public void Start(int port, int discoveryPort)
    {
        Port = port;
        DiscoveryPort = discoveryPort;
        _server.Start(port, discoveryPort);
        try { _multicastSender = new MulticastFrameSender(); }
        catch { _multicastSender = null; }
        _cts = new CancellationTokenSource();
        _monitorTask = Task.Run(() => MonitorLoopAsync(_cts.Token));
    }

    public void Log(string message) => LogAdded?.Invoke($"[{DateTime.Now:HH:mm:ss}] {message}");

    public StudentSession? FindSession(Guid clientId)
        => _sessions.TryGetValue(clientId, out var s) ? s : null;

    public Guid? FindClientIdByStudentId(string studentId)
        => _studentIdMap.TryGetValue(studentId, out var id) ? id : null;

    public List<Guid> AllClientIds => _sessions.Keys.ToList();

    public List<Guid> OnlineClientIds => _sessions.Values.Where(s => s.Info.Online).Select(s => s.ClientId).ToList();

    public List<Guid> ClientIdsInGroup(string group)
    {
        if (string.IsNullOrEmpty(group) || !CurrentGroups.TryGetValue(group, out var ids)) return new List<Guid>();
        return ids.ToList();
    }

    public StudentInfo? GetStudentInfo(Guid clientId)
        => _sessions.TryGetValue(clientId, out var s) ? s.Info : null;

    // ================= 消息处理 =================
    private void OnMessage(Guid clientId, MessageEnvelope env)
    {
        try
        {
            HandleMessage(clientId, env);
        }
        catch (Exception ex)
        {
            Log($"处理学生消息出错: {ex.Message}");
        }
    }

    private void HandleMessage(Guid clientId, MessageEnvelope env)
    {
        switch (env.Type)
        {
            case MessageType.HelloStudent:
                {
                    var info = JsonHelper.FromPayload<StudentInfo>(env.Payload);
                    if (info == null) return;
                    info.Online = true;
                    var session = new StudentSession { ClientId = clientId, Info = info };
                    _sessions[clientId] = session;
                    _studentIdMap[info.StudentId] = clientId;
                    AddOrUpdateSession(session);
                    _ = _server.SendAsync(clientId, MessageType.HelloAck, new LogPayload("欢迎连接月末机房管理"));
                    Log($"学生上线：{info.StudentName}（{info.MachineName} / {info.Ip}）");
                    // 每台学生机上线后都持续推送低帧率缩略画面，教师端学生机列表里无需点开即可看到实时预览
                    _ = _server.SendAsync(clientId, MessageType.MonitorRequest,
                        new MonitorRequestPayload(true, _monitorEnabled ? LiveMonitorIntervalMs : ThumbnailIntervalMs));
                    if (_broadcastActive)
                    {
                        var useMulti = _multicastSender != null && UseMulticast;
                        var b = System.Windows.Forms.Screen.PrimaryScreen?.Bounds ?? new System.Drawing.Rectangle(0, 0, 1920, 1080);
                        _ = _server.SendAsync(clientId, MessageType.BroadcastStart, new BroadcastStartPayload(
                            _broadcastSessionId, b.Width, b.Height, useMulti,
                            useMulti ? MulticastConfig.DefaultGroup : null,
                            useMulti ? MulticastConfig.DefaultPort : 0));
                        // 单播兜底：新上线学生立刻收到一帧当前画面，不必等下一次变化
                        if (!useMulti && _lastBroadcastFrame != null)
                        {
                            _ = _server.SendAsync(clientId, MessageType.BroadcastFrame, new BroadcastFramePayload(_broadcastSessionId, b.Width, b.Height), _lastBroadcastFrame);
                        }
                    }
                    if (_demoActive && _demoClientId != clientId)
                    {
                        var demoInfo = GetStudentInfo(_demoClientId);
                        _ = _server.SendAsync(clientId, MessageType.DemoStart, new DemoStartPayload(_demoSessionId, demoInfo?.StudentId ?? "", 1280, 720));
                    }
                    if (ActiveExam != null)
                    {
                        _ = _server.SendAsync(clientId, MessageType.ExamStart, ActiveExam.Payload);
                    }
                    if (ActiveHomework != null)
                    {
                        _ = _server.SendAsync(clientId, MessageType.HomeworkPublish, ActiveHomework.Payload);
                    }
                    if (InternetBlocked)
                    {
                        _ = _server.SendAsync(clientId, MessageType.InternetPolicy, new InternetPolicyPayload(true, null, string.Join(',', InternetCustomHosts)));
                    }
                    if (StrictMode)
                    {
                        _ = _server.SendAsync(clientId, MessageType.GuardPolicy, new GuardPolicyPayload(true));
                    }
                    break;
                }
            case MessageType.Heartbeat:
                _ = _server.SendAsync(clientId, MessageType.HeartbeatAck, null);
                if (_sessions.TryGetValue(clientId, out var hb))
                {
                    hb.Info.LastSeen = DateTime.Now;
                }
                break;
            case MessageType.HeartbeatAck:
                break;
            case MessageType.StudentStatus:
                {
                    var info = JsonHelper.FromPayload<StudentInfo>(env.Payload);
                    if (info == null) return;
                    if (_sessions.TryGetValue(clientId, out var session))
                    {
                        var handRaised = session.Info.HandRaised;
                        var oldGroup = session.Info.Group;
                        info.HandRaised = handRaised;
                        info.Online = true;
                        session.Info = info;
                        session.StatusText = info.ScreenLocked ? "已锁定" : (info.Status ?? "在线");
                        if (oldGroup != info.Group)
                        {
                            if (!string.IsNullOrEmpty(oldGroup) && CurrentGroups.TryGetValue(oldGroup, out var oldList))
                                oldList.Remove(clientId);
                            if (!string.IsNullOrEmpty(info.Group) && CurrentGroups.TryGetValue(info.Group, out var newList))
                            {
                                if (!newList.Contains(clientId)) newList.Add(clientId);
                            }
                        }
                        UpdateRow(session);
                        StudentStatusUpdated?.Invoke(info);
                    }
                    break;
                }
            case MessageType.MonitorFrame:
                {
                    var payload = JsonHelper.FromPayload<MonitorFramePayload>(env.Payload);
                    if (payload != null && env.Binary is { Length: > 0 })
                    {
                        var q = _monitorQueues.GetOrAdd(clientId, _ => new ConcurrentQueue<byte[]>());
                        while (q.Count > 2) q.TryDequeue(out _);
                        q.Enqueue(env.Binary);
                    }
                    break;
                }
            case MessageType.BroadcastFrame:
            case MessageType.DemoFrame:
                {
                    if (env.Binary is { Length: > 0 } && _sessions.TryGetValue(clientId, out var session))
                    {
                        var img = DecodeImage(env.Binary);
                        if (img != null)
                        {
                            Application.Current?.Dispatcher.BeginInvoke(() =>
                            {
                                session.Thumbnail = img;
                                session.LastFrameAt = DateTime.Now;
                                FrameReceived?.Invoke(clientId);
                            });
                        }
                    }
                    break;
                }
            case MessageType.HandRaise:
                {
                    var payload = JsonHelper.FromPayload<HandRaisePayload>(env.Payload);
                    if (payload == null) return;
                    if (_sessions.TryGetValue(clientId, out var session))
                    {
                        session.Info.HandRaised = true;
                        UpdateRow(session);
                    }
                    lock (HandRaises) HandRaises.Add(payload);
                    HandRaised?.Invoke(payload);
                    _ = _server.SendAsync(clientId, MessageType.HandRaise, new HandRaiseAckPayload(payload.StudentId, true));
                    break;
                }
            case MessageType.DanmakuSend:
                {
                    var payload = JsonHelper.FromPayload<DanmakuPayload>(env.Payload);
                    if (payload == null || string.IsNullOrWhiteSpace(payload.Text)) return;
                    DanmakuReceived?.Invoke(payload);
                    break;
                }
            case MessageType.ExamAlert:
                {
                    var payload = JsonHelper.FromPayload<ExamAlertPayload>(env.Payload);
                    if (payload == null) return;
                    if (_exams.TryGetValue(payload.ExamId, out var exam)) exam.Alerts.Enqueue(payload);
                    ExamAlertReceived?.Invoke(payload);
                    Log($"【考试告警】{payload.StudentName}：{payload.Kind} - {payload.Detail}");
                    break;
                }
            case MessageType.SnapshotResult:
                {
                    var payload = JsonHelper.FromPayload<SnapshotResultPayload>(env.Payload);
                    if (payload != null)
                    {
                        if (_snapshotRequests.TryGetValue(payload.RequestId, out var pending))
                        {
                            // 先触发事件（MainWindow 需要按 RequestId 取汇总目录），再清理请求状态
                            SnapshotReceived?.Invoke(payload, env.Binary ?? Array.Empty<byte>());
                            if (pending <= 1)
                            {
                                _snapshotRequests.TryRemove(payload.RequestId, out _);
                                _snapshotDirs.TryRemove(payload.RequestId, out _);
                            }
                            else _snapshotRequests[payload.RequestId] = pending - 1;
                        }
                        else
                        {
                            // 未知请求（如学生端超时重发）：照常交给上层保存，避免丢快照
                            SnapshotReceived?.Invoke(payload, env.Binary ?? Array.Empty<byte>());
                        }
                    }
                    break;
                }
            case MessageType.RollCallResult:
                {
                    var payload = JsonHelper.FromPayload<RollCallResultPayload>(env.Payload);
                    if (payload != null) HandleRollCallResult(clientId, payload);
                    break;
                }
            case MessageType.FileSubmitStart:
                {
                    if (env.Binary is { Length: > 0 } && _submitReceiversByClient.ContainsKey(clientId))
                    {
                        OnStudentFileBinary(clientId, env.Binary);
                    }
                    else
                    {
                        var sub = JsonHelper.FromPayload<FileSubmitStartPayload>(env.Payload);
                        if (sub != null)
                        {
                            var dir = Path.Combine(_submitRoot, FileTransferHelper.SanitizeFileName(sub.HomeworkTitle));
                            Directory.CreateDirectory(dir);
                            var receiver = new FileSubmitReceiver(sub.TransferId, sub.FileName, sub.HomeworkTitle, dir, r =>
                            {
                                var info = GetStudentInfo(clientId);
                                var studentId = info?.StudentId ?? "";
                                var studentName = info?.StudentName ?? "学生";
                                var payload2 = new HomeworkSubmitPayload(sub.HomeworkTitle, studentId, studentName, sub.FileName, sub.TotalSize, DateTime.Now);
                                var hw = _homeworks.Values.FirstOrDefault(h => h.Payload.Title == sub.HomeworkTitle);
                                if (hw != null) hw.Submissions[studentId] = payload2;
                                Log($"收到作业文件：{studentName} → {sub.FileName}");
                                HomeworkSubmitted?.Invoke(payload2, Path.Combine(dir, $"{FileTransferHelper.SanitizeFileName(studentName)}_{sub.FileName}"));
                            });
                            _submitReceivers[sub.TransferId] = receiver;
                            _submitReceiversByClient[clientId] = receiver;
                        }
                    }
                    break;
                }
            case MessageType.CommandResult:
                {
                    var payload = JsonHelper.FromPayload<CommandResultPayload>(env.Payload);
                    if (payload == null) return;
                    CommandResultReceived?.Invoke(payload);
                    if (_commandWaitersByClient.TryRemove(clientId, out var waiter) && waiter.TrySetResult(payload))
                    {
                        // 已通知等待者
                    }
                    break;
                }
            case MessageType.ExamSubmit:
                {
                    var payload = JsonHelper.FromPayload<ExamSubmitPayload>(env.Payload);
                    if (payload == null) return;
                    HandleExamSubmit(clientId, payload);
                    break;
                }
            case MessageType.ExamReport:
                {
                    var payload = JsonHelper.FromPayload<ExamReportPayload>(env.Payload);
                    if (payload != null)
                    {
                        if (_exams.TryGetValue(payload.ExamId, out var exam))
                        {
                            exam.Reports[payload.StudentId] = payload;
                        }
                        ExamSubmitted?.Invoke(payload);
                        Log($"考试提交：{payload.StudentName} 得分 {payload.Score}/{payload.Total}");
                    }
                    break;
                }
            case MessageType.GroupChat:
                {
                    var payload = JsonHelper.FromPayload<GroupChatPayload>(env.Payload);
                    if (payload != null) GroupChatReceived?.Invoke(payload);
                    break;
                }
            case MessageType.InternetPolicy:
                {
                    var payload = JsonHelper.FromPayload<InternetPolicyPayload>(env.Payload);
                    if (payload != null) InternetPolicyUpdated?.Invoke(payload);
                    break;
                }
            case MessageType.InputEvent:
                {
                    var payload = JsonHelper.FromPayload<DemoInputPayload>(env.Payload);
                    if (payload != null) DemoInputReceived?.Invoke(payload);
                    break;
                }
            case MessageType.Log:
                {
                    var payload = JsonHelper.FromPayload<LogPayload>(env.Payload);
                    if (payload != null) Log("学生端：" + payload.Message);
                    break;
                }
        }
    }

    private void AddOrUpdateSession(StudentSession session)
    {
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            var existing = Sessions.FirstOrDefault(s => s.ClientId == session.ClientId);
            if (existing == null) Sessions.Add(session);
            else
            {
                existing.Info = session.Info;
                existing.StatusText = session.StatusText;
            }
            SessionsChanged?.Invoke();
        });
    }

    private void UpdateRow(StudentSession session)
    {
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            var existing = Sessions.FirstOrDefault(s => s.ClientId == session.ClientId);
            if (existing != null)
            {
                existing.StatusText = session.StatusText;
                existing.Info = session.Info;
            }
            SessionsChanged?.Invoke();
        });
    }

    private void OnClientDisconnected(Guid clientId)
    {
        if (_sessions.TryRemove(clientId, out var session))
        {
            _studentIdMap.TryRemove(session.Info.StudentId, out _);
            _monitorQueues.TryRemove(clientId, out _);
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                Sessions.Remove(session);
                SessionsChanged?.Invoke();
            });
            Log($"学生下线：{session.Info.StudentName}（{session.Info.MachineName}）");
        }
    }

    private async Task MonitorLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                {
                    var now = DateTime.Now;
                    foreach (var kv in _monitorQueues.ToList())
                    {
                        if (!_sessions.TryGetValue(kv.Key, out var session)) { _monitorQueues.TryRemove(kv.Key, out _); continue; }
                        var last = _monitorLast.TryGetValue(kv.Key, out var lastValue) ? lastValue : DateTime.MinValue;
                        if ((now - last).TotalMilliseconds < 300) continue;
                        var busy = _monitorBusy.GetOrAdd(kv.Key, 0);
                        if (Interlocked.CompareExchange(ref busy, 1, 0) != 0) continue;
                        if (kv.Value.TryDequeue(out var bytes))
                        {
                            _monitorLast[kv.Key] = now;
                            _ = Task.Run(() =>
                            {
                                try
                                {
                                    var img = DecodeImage(bytes);
                                    if (img != null && _sessions.ContainsKey(kv.Key))
                                    {
                                        Application.Current?.Dispatcher.BeginInvoke(() =>
                                        {
                                            session.Thumbnail = img;
                                            session.LastFrameAt = DateTime.Now;
                                            FrameReceived?.Invoke(kv.Key);
                                        });
                                    }
                                }
                                finally
                                {
                                    Interlocked.Exchange(ref busy, 0);
                                }
                            });
                        }
                        else
                        {
                            Interlocked.Exchange(ref busy, 0);
                        }
                    }
                }
            }
            catch
            {
                // 忽略单帧异常
            }
            try { await Task.Delay(80, ct).ConfigureAwait(false); } catch { break; }
        }
    }

    private static BitmapSource? DecodeImage(byte[] data)
    {
        try
        {
            using var ms = new MemoryStream(data);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    // ================= 监控 =================
    /// <summary>学生机列表缩略预览的刷新间隔（每台学生机都持续推送）。</summary>
    public const int ThumbnailIntervalMs = 1500;
    /// <summary>选中学生的大画面预览 / 实时监控开启时的刷新间隔。</summary>
    public const int LiveMonitorIntervalMs = 450;

    public void SetMonitor(bool enabled, int intervalMs = LiveMonitorIntervalMs)
    {
        _monitorEnabled = enabled;
        MonitorStateChanged?.Invoke(enabled);
        // 关闭“实时监控”后仍保持缩略预览，只是把刷新频率降回缩略图间隔
        var interval = enabled ? intervalMs : ThumbnailIntervalMs;
        foreach (var id in _sessions.Keys) _ = _server.SendAsync(id, MessageType.MonitorRequest, new MonitorRequestPayload(true, interval));
        Log(enabled ? "已开启实时屏幕监控（所有学生机高频刷新）" : "已关闭实时屏幕监控（列表缩略预览继续刷新）");
    }

    /// <summary>选中某台学生机查看大画面时，单独提高它的刷新频率。</summary>
    public void RequestMonitorFor(Guid clientId)
    {
        _ = _server.SendAsync(clientId, MessageType.MonitorRequest, new MonitorRequestPayload(true, LiveMonitorIntervalMs));
    }

    /// <summary>取消选中后把该学生机的刷新频率降回缩略图间隔。</summary>
    public void ReleaseMonitorFor(Guid clientId)
    {
        if (_monitorEnabled) return; // 实时监控开启时全部保持高频
        _ = _server.SendAsync(clientId, MessageType.MonitorRequest, new MonitorRequestPayload(true, ThumbnailIntervalMs));
    }

    // ================= 广播 =================
    public async Task StartBroadcastAsync()
    {
        if (_broadcastActive) return;
        _broadcastSessionId = Guid.NewGuid().ToString("N");
        _broadcastActive = true;
        var bounds = System.Windows.Forms.Screen.PrimaryScreen?.Bounds ?? new System.Drawing.Rectangle(0, 0, 1920, 1080);
        var useMulti = _multicastSender != null && UseMulticast;
        _lastBroadcastFrame = null;
        _lastBroadcastSignature = null;
        _lastBroadcastChangeAt = DateTime.MinValue;
        lock (_broadcastStatsLock)
        {
            _broadcastFramesSent = 0;
            _broadcastBytesSent = 0;
            _broadcastFramesSkipped = 0;
            _broadcastFramesTotal = 0;
            _broadcastStatsSince = DateTime.Now;
        }
        await _server.SendToAllAsync(MessageType.BroadcastStart, new BroadcastStartPayload(
            _broadcastSessionId, bounds.Width, bounds.Height, useMulti,
            useMulti ? MulticastConfig.DefaultGroup : null,
            useMulti ? MulticastConfig.DefaultPort : 0));
        Log(useMulti
            ? $"开始屏幕广播（UDP 组播 {MulticastConfig.DefaultGroup}:{MulticastConfig.DefaultPort}，原生画质 1920px / q90）"
            : "开始屏幕广播（TCP 单播模式）");
        _ = Task.Run(() => BroadcastLoopAsync(_broadcastSessionId));
    }

    public async Task StopBroadcastAsync()
    {
        if (!_broadcastActive) return;
        _broadcastActive = false;
        await _server.SendToAllAsync(MessageType.BroadcastStop, new BroadcastStopPayload(_broadcastSessionId));
        Log("结束屏幕广播");
        BroadcastStopped?.Invoke();
    }

    private async Task BroadcastLoopAsync(string sessionId)
    {
        while (_broadcastActive && _broadcastSessionId == sessionId && !_disposed)
        {
            try
            {
                if (Interlocked.Exchange(ref _frameBusy, 1) == 0)
                {
                    try
                    {
                        // 组播下只编码/发送一份，教师机负载与学生数无关，可稳定保持原生分辨率 + 高画质；
                        // 单播兜底时按在线人数适度降档。
                        var useMulti = _multicastSender != null && UseMulticast;
                        var onlineCount = OnlineClientIds.Count;
                        var (quality, maxWidth) = useMulti || onlineCount <= 20 ? (90, 1920) : (85, 1600);
                        using var screen = ScreenCaptureHelper.CapturePrimaryScreen();
                        if (screen != null)
                        {
                            var now = DateTime.Now;
                            Interlocked.Increment(ref _broadcastFramesTotal);
                            // 画面变化检测分两级：
                            // 1) 先比较 32x18 灰度差异签名，画面基本未变时直接跳过 JPEG 编码（省 CPU）；
                            // 2) 编码后再与上一帧逐字节比较，完全一致则跳过发送（省带宽）。
                            // 每 2 秒强制补发一帧作为心跳，便于新加入或丢帧的学生端恢复画面。
                            var sig = ScreenCaptureHelper.ComputeSignature(screen);
                            var forced = (now - _lastBroadcastChangeAt).TotalSeconds >= 2;
                            var changed = _lastBroadcastSignature == null || sig == null
                                || ScreenCaptureHelper.SignatureDistance(_lastBroadcastSignature, sig) >= 2;
                            if (!changed && !forced)
                            {
                                Interlocked.Increment(ref _broadcastFramesSkipped);
                            }
                            else
                            {
                                var jpeg = ScreenCaptureHelper.EncodeJpeg(screen, quality, maxWidth);
                                var unchanged = _lastBroadcastFrame != null && jpeg.AsSpan().SequenceEqual(_lastBroadcastFrame);
                                if (!unchanged || forced)
                                {
                                    if (!unchanged)
                                    {
                                        _lastBroadcastFrame = jpeg;
                                        _lastBroadcastSignature = sig;
                                        _lastBroadcastChangeAt = now;
                                    }
                                    if (useMulti)
                                    {
                                        _multicastSender!.SendFrame(jpeg);
                                    }
                                    else
                                    {
                                        var bounds = System.Windows.Forms.Screen.PrimaryScreen?.Bounds ?? new System.Drawing.Rectangle(0, 0, 1280, 720);
                                        await _server.SendToAllAsync(MessageType.BroadcastFrame, new BroadcastFramePayload(sessionId, bounds.Width, bounds.Height), jpeg).ConfigureAwait(false);
                                    }
                                    Interlocked.Increment(ref _broadcastFramesSent);
                                    Interlocked.Add(ref _broadcastBytesSent, jpeg.Length);
                                }
                                else
                                {
                                    Interlocked.Increment(ref _broadcastFramesSkipped);
                                }
                            }
                        }
                    }
                    finally
                    {
                        Interlocked.Exchange(ref _frameBusy, 0);
                    }
                }
            }
            catch
            {
                // 忽略单帧错误
            }
            try { await Task.Delay(120).ConfigureAwait(false); } catch { break; }
        }
    }

    // ================= 学生演示 =================
    public async Task StartDemoAsync(Guid clientId, bool allowControl)
    {
        if (_demoActive) await StopDemoAsync();
        if (!_sessions.TryGetValue(clientId, out var session)) return;
        _demoSessionId = Guid.NewGuid().ToString("N");
        _demoActive = true;
        _demoClientId = clientId;
        _demoStudentClientId = clientId;
        var bounds = System.Windows.Forms.Screen.PrimaryScreen?.Bounds ?? new System.Drawing.Rectangle(0, 0, 1920, 1080);
        var payload = new DemoStartPayload(_demoSessionId, session.Info.StudentId, bounds.Width, bounds.Height);
        await _server.SendToAllAsync(MessageType.DemoStart, payload);
        if (allowControl) _server.StartForwardingInput(clientId);
        Log($"开始演示：{session.Info.StudentName}");
    }

    public async Task StopDemoAsync()
    {
        if (!_demoActive) return;
        _demoActive = false;
        _demoClientId = Guid.Empty;
        _demoStudentClientId = Guid.Empty;
        _server.StopForwardingInput();
        await _server.SendToAllAsync(MessageType.DemoStop, new DemoStopPayload(_demoSessionId));
        Log("结束学生演示");
        DemoStopped?.Invoke();
    }

    // ================= 锁定 / 电源 / 命令 / 消息 =================
    public async Task LockAsync(IEnumerable<Guid> targets, bool locked, string? reason = null)
    {
        var payload = new LockPayload(locked, reason);
        var list = targets.ToList();
        foreach (var id in list) await _server.SendAsync(id, MessageType.LockScreen, payload);
        foreach (var id in list)
        {
            if (_sessions.TryGetValue(id, out var s))
            {
                s.Info.ScreenLocked = locked;
                s.StatusText = locked ? "已锁定" : "在线";
                UpdateRow(s);
            }
        }
        Log(locked ? $"已锁定 {list.Count} 台学生机" : $"已解锁 {list.Count} 台学生机");
    }

    public async Task SendPowerAsync(IEnumerable<Guid> targets, PowerActionKind action, int delaySeconds = 5)
    {
        var payload = new PowerPayload(action, delaySeconds);
        foreach (var id in targets) await _server.SendAsync(id, MessageType.PowerAction, payload);
        Log($"已向 {targets.Count()} 台学生机发送{(action == PowerActionKind.Shutdown ? "关机" : action == PowerActionKind.Restart ? "重启" : "注销")}指令（延迟 {delaySeconds} 秒）");
        PowerActionSent?.Invoke();
    }

    public async Task<CommandResultPayload?> RunCommandAsync(IEnumerable<Guid> targets, string command, int timeoutSeconds = 20)
    {
        var list = targets.ToList();
        var tasks = new List<Task<CommandResultPayload?>>();
        foreach (var id in list)
        {
            var waiterKey = Guid.NewGuid();
            var tcs = new TaskCompletionSource<CommandResultPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
            _commandWaiters[waiterKey] = tcs;
            _commandWaitersByClient[id] = tcs;
            await _server.SendAsync(id, MessageType.RemoteCommand, new RemoteCommandPayload(command, timeoutSeconds));
            tasks.Add(WaitWithTimeout(tcs, timeoutSeconds + 3));
        }
        var results = await Task.WhenAll(tasks);
        return results.FirstOrDefault(r => r != null);
    }

    private static async Task<CommandResultPayload?> WaitWithTimeout(TaskCompletionSource<CommandResultPayload> tcs, int seconds)
    {
        var completed = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(seconds)));
        if (completed == tcs.Task) return await tcs.Task;
        return null;
    }

    public async Task SendMessageAsync(IEnumerable<Guid> targets, string text, string? title = null)
    {
        var payload = new MessagePayload(text, title);
        foreach (var id in targets) await _server.SendAsync(id, MessageType.Message, payload);
        Log($"已发送消息给 {targets.Count()} 台学生机：{text}");
    }

    public Task AskRollCallAsync()
    {
        var session = new RollCallSession { SessionId = Guid.NewGuid().ToString("N") };
        ActiveRollCall = session;
        foreach (var id in _sessions.Keys)
        {
            _ = _server.SendAsync(id, MessageType.RollCallRequest, new RollCallRequestPayload(session.SessionId));
        }
        Log("已发起电子点名");
        return Task.CompletedTask;
    }

    private void HandleRollCallResult(Guid clientId, RollCallResultPayload payload)
    {
        var session = ActiveRollCall;
        if (session == null) return;
        var report = new RollCallReportPayload(session.SessionId, payload.StudentId, payload.StudentName, payload.Present);
        session.Results[payload.StudentId] = report;
        RollCallReported?.Invoke(report);
    }

    // ================= 分组讨论 =================
    public async Task AssignGroupsAsync(int groupCount, string topic, bool enableChat, bool enableFiles)
    {
        var online = _sessions.Values.Where(s => s.Info.Online).OrderBy(s => s.Info.MachineName).ToList();
        if (online.Count == 0)
        {
            Log("没有在线学生，无法分组");
            return;
        }
        groupCount = Math.Max(1, Math.Min(groupCount, online.Count));
        var groups = new Dictionary<string, List<Guid>>();
        for (var i = 0; i < groupCount; i++) groups[$"第{i + 1}组"] = new List<Guid>();
        for (var i = 0; i < online.Count; i++)
        {
            groups[$"第{i % groupCount + 1}组"].Add(online[i].ClientId);
        }
        CurrentGroups = groups;
        CurrentGroupTopic = topic;
        foreach (var kv in groups)
        {
            var payload = new GroupAssignPayload(kv.Key, topic, enableChat, enableFiles);
            foreach (var id in kv.Value)
            {
                await _server.SendAsync(id, MessageType.GroupAssign, payload);
                if (_sessions.TryGetValue(id, out var s))
                {
                    s.Info.Group = kv.Key;
                    UpdateRow(s);
                }
            }
        }
        Log($"已分组讨论：共 {groupCount} 组，主题：{(string.IsNullOrEmpty(topic) ? "自由讨论" : topic)}");
    }

    public async Task SendGroupChatAsync(string group, string from, string text)
    {
        var payload = new GroupChatPayload(group, from, text);
        foreach (var id in ClientIdsInGroup(group))
            await _server.SendAsync(id, MessageType.GroupChat, payload);
    }

    public async Task DissolveGroupsAsync()
    {
        foreach (var id in _sessions.Keys) await _server.SendAsync(id, MessageType.GroupDissolve, new GroupDissolvePayload());
        CurrentGroups = new Dictionary<string, List<Guid>>();
        CurrentGroupTopic = "";
        Log("已结束分组讨论");
    }

    // ================= 上网限制 =================
    public async Task SetInternetPolicyAsync(bool block, string[]? customHosts)
    {
        InternetBlocked = block;
        InternetCustomHosts = customHosts ?? Array.Empty<string>();
        var payload = new InternetPolicyPayload(block, null, string.Join(',', InternetCustomHosts));
        await _server.SendToAllAsync(MessageType.InternetPolicy, payload);
        Log(block ? $"已开启上网限制（自定义屏蔽 {InternetCustomHosts.Length} 个域名）" : "已解除上网限制");
    }

    // ================= 屏幕批注 =================
    public Task SendAnnotationAsync(AnnotationPayload payload)
        => _server.SendToAllAsync(MessageType.AnnotationStroke, payload);

    // ================= 严格模式（防逃课） =================
    public async Task SetStrictModeAsync(bool enabled)
    {
        StrictMode = enabled;
        await _server.SendToAllAsync(MessageType.GuardPolicy, new GuardPolicyPayload(enabled));
        Log(enabled
            ? "已开启严格模式：学生端将禁止关闭、屏蔽退出热键并启动进程守护"
            : "已关闭严格模式：学生端恢复正常");
    }

    /// <summary>线程安全地获取举手列表快照。</summary>
    public List<HandRaisePayload> GetHandRaiseSnapshot()
    {
        lock (HandRaises) return HandRaises.ToList();
    }

    /// <summary>线程安全地获取当前学生信息快照（供手机遥控等非 UI 线程读取）。</summary>
    public List<StudentInfo> GetStudentSnapshot()
    {
        // 直接读并发字典：不依赖 UI 线程/消息循环（手机遥控、联调测试等都可能在没有 WPF 消息泵的线程上调用），
        // 也不再因为跨线程访问 ObservableCollection 而抛异常。
        return _sessions.Values.Select(s => s.Info).ToList();
    }

    // ================= 考试 =================
    public async Task StartExamAsync(ExamStartPayload payload)
    {
        var session = new ExamSession(payload);
        _exams[payload.ExamId] = session;
        ActiveExam = session;
        foreach (var id in _sessions.Keys) await _server.SendAsync(id, MessageType.ExamStart, payload);
        Log($"已发布考试：{payload.Title}，时长 {payload.DurationMinutes} 分钟");
    }

    public async Task StopExamAsync(string? examId = null)
    {
        var id = examId ?? ActiveExam?.Payload.ExamId;
        if (id == null) return;
        await _server.SendToAllAsync(MessageType.ExamStop, new ExamStopPayload(id));
        if (ActiveExam?.Payload.ExamId == id) ActiveExam = null;
        Log("已结束考试");
    }

    public ExamSession? GetExam(string examId) => _exams.TryGetValue(examId, out var s) ? s : null;

    private void HandleExamSubmit(Guid clientId, ExamSubmitPayload payload)
    {
        if (!_exams.TryGetValue(payload.ExamId, out var exam)) return;
        if (!_sessions.TryGetValue(clientId, out var session)) return;
        if (exam.Reports.ContainsKey(payload.StudentId)) return;
        var score = 0;
        var total = exam.Payload.Questions.Length;
        for (var i = 0; i < total; i++)
        {
            var correct = i < exam.Payload.CorrectAnswers.Length ? exam.Payload.CorrectAnswers[i] : -1;
            var answer = i < payload.Answers.Length ? payload.Answers[i] : -1;
            if (answer >= 0 && answer == correct) score++;
        }
        var report = new ExamReportPayload(payload.ExamId, payload.StudentId, session.Info.StudentName, exam.Payload.Title,
            payload.Answers, score, total, DateTime.Now);
        exam.Reports[payload.StudentId] = report;
        ExamSubmitted?.Invoke(report);
        Log($"考试提交：{session.Info.StudentName} 得分 {score}/{total}");
    }

    private void OnStudentFileBinary(Guid clientId, byte[] data)
    {
        if (_submitReceiversByClient.TryGetValue(clientId, out var receiver))
        {
            receiver.Append(data);
        }
    }

    // ================= 作业 =================
    public async Task PublishHomeworkAsync(HomeworkPublishPayload payload)
    {
        var session = new HomeworkSession(payload);
        _homeworks[payload.HomeworkId] = session;
        ActiveHomework = session;
        try { Directory.CreateDirectory(Path.Combine(_submitRoot, FileTransferHelper.SanitizeFileName(payload.Title))); } catch { }
        foreach (var id in _sessions.Keys) await _server.SendAsync(id, MessageType.HomeworkPublish, payload);
        Log($"已发布作业：{payload.Title}");
    }

    public async Task StopHomeworkAsync(string? homeworkId = null)
    {
        var id = homeworkId ?? ActiveHomework?.Payload.HomeworkId;
        if (id == null) return;
        await _server.SendToAllAsync(MessageType.HomeworkStop, new HomeworkStopPayload(id));
        if (ActiveHomework?.Payload.HomeworkId == id) ActiveHomework = null;
        Log("已结束作业提交");
    }

    public HomeworkSession? GetHomework(string homeworkId) => _homeworks.TryGetValue(homeworkId, out var s) ? s : null;

    // ================= 文件分发 =================
    public async Task DistributeFileAsync(Guid clientId, string filePath, string targetDirectory, string transferId)
    {
        if (!File.Exists(filePath)) return;
        var info = new FileInfo(filePath);
        const int chunkSize = 64 * 1024;
        await _server.SendAsync(clientId, MessageType.FileSendStart,
            new FileSendStartPayload(transferId, info.Name, info.Length, chunkSize, targetDirectory));
        await using var fs = File.OpenRead(filePath);
        var buffer = new byte[chunkSize];
        long sent = 0;
        int read;
        while ((read = await fs.ReadAsync(buffer)) > 0)
        {
            var chunk = read == chunkSize ? buffer : buffer.AsSpan(0, read).ToArray();
            await _server.SendAsync(clientId, MessageType.FileSendStart, null, chunk);
            sent += read;
            FileTransferProgress?.Invoke(new FileTransferProgress(transferId, sent, info.Length));
        }
        await _server.SendAsync(clientId, MessageType.FileSendEnd, new FileSendEndPayload(transferId));
    }

    public async Task SendFileToClientsAsync(IEnumerable<Guid> targets, string filePath, string targetDirectory)
    {
        foreach (var id in targets)
        {
            var transferId = Guid.NewGuid().ToString("N");
            try
            {
                await DistributeFileAsync(id, filePath, targetDirectory, transferId);
            }
            catch (Exception ex)
            {
                Log($"分发文件到 {id} 失败: {ex.Message}");
            }
        }
    }

    public async Task SendFileWithControlAsync(Guid clientId, string filePath, string targetDirectory)
    {
        var transferId = Guid.NewGuid().ToString("N");
        await DistributeFileAsync(clientId, filePath, targetDirectory, transferId);
    }

    public async Task SendFileToGroupAsync(string group, string filePath, string targetDirectory)
    {
        await SendFileToClientsAsync(ClientIdsInGroup(group), filePath, targetDirectory);
    }

    // ================= 学生作业文件接收 =================
    public void RegisterSubmitReceiver(FileSubmitReceiver receiver)
    {
        _submitReceivers[receiver.TransferId] = receiver;
    }

    // ================= 清理 =================
    // ================= 机房高频控制 =================
    /// <summary>向指定学生下发静音/音量设置（targets 为空表示全体在线）。</summary>
    public async Task SendAudioVolumeAsync(IEnumerable<Guid> targets, bool mute, int volumePercent)
    {
        var list = targets.ToList();
        if (list.Count == 0) list = OnlineClientIds;
        if (list.Count == 0) return;
        var payload = new AudioVolumePayload(mute, Math.Clamp(volumePercent, 0, 100));
        foreach (var id in list) await _server.SendAsync(id, MessageType.AudioVolume, payload).ConfigureAwait(false);
        Log(mute ? $"已向 {list.Count} 台学生机下发静音指令" : $"已向 {list.Count} 台学生机设置音量 {volumePercent}%");
    }

    /// <summary>请求所有在线学生回传当前屏幕快照，由 MainWindow 汇总保存到目录。</summary>
    public async Task<int> RequestSnapshotsAsync(IEnumerable<Guid>? targets = null)
    {
        var list = (targets?.ToList() ?? OnlineClientIds).Where(id => _sessions.ContainsKey(id)).ToList();
        if (list.Count == 0) return 0;
        var requestId = Guid.NewGuid().ToString("N");
        var sent = 0;
        foreach (var id in list)
        {
            var info = GetStudentInfo(id);
            if (info == null) continue;
            await _server.SendAsync(id, MessageType.SnapshotRequest,
                new SnapshotRequestPayload(requestId, info.StudentId, info.StudentName, info.MachineName)).ConfigureAwait(false);
            sent++;
        }
        if (sent > 0)
        {
            _snapshotRequests[requestId] = sent;
            _snapshotDirs[requestId] = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "月末机房管理", "屏幕快照",
                DateTime.Now.ToString("yyyy-MM-dd_HHmmss"));
        }
        Log($"已向 {sent} 台学生机请求屏幕快照");
        return sent;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _cts?.Cancel(); } catch { }
        try { _multicastSender?.Dispose(); } catch { }
        try { _server.Dispose(); } catch { }
        try { _cts?.Dispose(); } catch { }
    }
}

public sealed class ExamSession
{
    public ExamStartPayload Payload { get; }
    public ConcurrentDictionary<string, ExamReportPayload> Reports { get; } = new();
    public ConcurrentQueue<ExamAlertPayload> Alerts { get; } = new();
    public DateTime StartedAt { get; } = DateTime.Now;

    public ExamSession(ExamStartPayload payload) => Payload = payload;
}

public sealed class HomeworkSession
{
    public HomeworkPublishPayload Payload { get; }
    public ConcurrentDictionary<string, HomeworkSubmitPayload> Submissions { get; } = new();

    public HomeworkSession(HomeworkPublishPayload payload) => Payload = payload;
}

public sealed class RollCallSession
{
    public string SessionId { get; init; } = "";
    public ConcurrentDictionary<string, RollCallReportPayload> Results { get; } = new();
}

public sealed record FileTransferProgress(string TransferId, long Sent, long Total);

public sealed class FileSubmitReceiver
{
    public string TransferId { get; }
    public string FileName { get; }
    public string HomeworkTitle { get; }
    public string TargetDirectory { get; }
    public string TempPath { get; }
    private readonly Action<FileSubmitReceiver> _onFinished;
    public long Received { get; private set; }

    public FileSubmitReceiver(string transferId, string fileName, string homeworkTitle, string targetDirectory, Action<FileSubmitReceiver> onFinished)
    {
        TransferId = transferId;
        FileName = fileName;
        HomeworkTitle = homeworkTitle;
        TargetDirectory = targetDirectory;
        _onFinished = onFinished;
        Directory.CreateDirectory(targetDirectory);
        TempPath = Path.Combine(targetDirectory, transferId + ".part");
    }

    public void Append(byte[] data)
    {
        using var fs = new FileStream(TempPath, FileMode.Append, FileAccess.Write, FileShare.Read);
        fs.Write(data, 0, data.Length);
        Received += data.Length;
    }

    public void Finish(string? studentName)
    {
        try
        {
            if (!File.Exists(TempPath)) return;
            var safeStudent = FileTransferHelper.SanitizeFileName(studentName ?? "student");
            var final = Path.Combine(TargetDirectory, $"{safeStudent}_{DateTime.Now:HHmmss}_{FileTransferHelper.SanitizeFileName(FileName)}");
            if (File.Exists(final)) File.Delete(final);
            File.Move(TempPath, final);
            _onFinished(this);
        }
        catch { }
    }
}

public sealed class PendingTransfer
{
    public string TransferId { get; init; } = "";
    public string FileName { get; init; } = "";
    public string TargetDirectory { get; init; } = "";
    public long TotalSize { get; init; }
}
