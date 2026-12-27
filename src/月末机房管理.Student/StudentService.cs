using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text;
using System.Windows;
using System.Windows.Media.Imaging;
using 月末机房管理.Core;

namespace 月末机房管理.Student;

public sealed class StudentService : IDisposable
{
    private readonly StudentConfigData _config;
    private RpcClient? _rpc;
    private CancellationTokenSource? _cts;
    private Task? _captureTask;
    private readonly SemaphoreSlim _connectLock = new(1, 1);
    private readonly ConcurrentDictionary<string, FileReceiveState> _receives = new();
    private readonly ConcurrentDictionary<string, FileSubmitState> _submits = new();
    private FileReceiveState? _activeBroadcastFile;
    private FileSubmitState? _activeSubmitFile;
    private int _monitorInterval = 0;
    private string _currentExamId = "";
    private string _currentHomeworkId = "";
    private string _currentGroup = "";
    private string _demoStudentIdForInput = "";
    private volatile bool _screenLocked;
    private volatile bool _broadcastActive;
    private volatile bool _demoActive;
    private DateTime _lastMonitorTick;
    private int _busySendingFrame;
    private int _disposed;
    private volatile bool _strictMode;
    private Process? _guardProcess;
    private readonly object _guardLock = new();
    private Task? _guardTask;
    private Task? _examWatchTask;
    private MulticastFrameReceiver? _multicastReceiver;
    private string _broadcastSessionId = "";
    private long _multicastFramesReceived;
    private long _tcpBroadcastFramesReceived;

    public string StudentId { get; } = Guid.NewGuid().ToString("N");
    public string MachineName { get; } = Environment.MachineName;
    public string StudentName => _config.StudentName;
    public string ReceiveDirectory => _config.ReceiveDirectory;
    public StudentConfigData Config => _config;
    public bool IsConnected => _rpc?.IsConnected == true;
    public bool IsScreenLocked => _screenLocked;
    public bool IsBroadcastActive => _broadcastActive;
    public bool IsDemoActive => _demoActive;
    public string CurrentExamId => _currentExamId;
    public string CurrentHomeworkId => _currentHomeworkId;
    public string CurrentGroup => _currentGroup;
    public bool IsStrictMode => _strictMode;
    /// <summary>当前是否通过 UDP 组播接收广播画面。</summary>
    public bool IsMulticastActive => _multicastReceiver != null;
    public long MulticastFramesReceived => Interlocked.Read(ref _multicastFramesReceived);
    public long TcpBroadcastFramesReceived => Interlocked.Read(ref _tcpBroadcastFramesReceived);

    public event Action<string>? StatusChanged;
    public event Action<MessagePayload>? MessageReceived;
    public event Action<bool, string?>? ScreenLockChanged;
    public event Action? BroadcastStarted;
    public event Action? BroadcastStopped;
    public event Action<BitmapSource>? BroadcastFrame;
    public event Action<DemoStartPayload>? DemoStarted;
    public event Action? DemoStopped;
    public event Action<BitmapSource>? DemoFrame;
    public event Action<string>? FileReceived;
    public event Action<string>? LogAdded;
    public event Action<ExamStartPayload>? ExamStarted;
    public event Action? ExamStopped;
    public event Action<HomeworkPublishPayload>? HomeworkPublished;
    public event Action<string>? HomeworkStopped;
    public event Action<GroupAssignPayload>? GroupAssigned;
    public event Action<GroupChatPayload>? GroupChatReceived;
    public event Action? GroupDissolved;
    public event Action<InternetPolicyPayload>? InternetPolicyChanged;
    public event Action? CommandCompleted;
    public event Action<CommandResultPayload>? CommandResultReceived;

    public event Action? RollCallRequested;
    public event Action<HandRaiseAckPayload>? HandRaiseAcknowledged;
    public event Action<AnnotationPayload>? AnnotationReceived;
    public event Action<bool>? StrictModeChanged;

    public StudentService()
    {
        _config = StudentConfig.Load();
        if (string.IsNullOrWhiteSpace(_config.ReceiveDirectory))
            _config.ReceiveDirectory = StudentConfigData.DefaultReceiveDirectory;
        try { Directory.CreateDirectory(_config.ReceiveDirectory); }
        catch
        {
            _config.ReceiveDirectory = StudentConfigData.DefaultReceiveDirectory;
            try { Directory.CreateDirectory(_config.ReceiveDirectory); } catch { }
        }
    }

    public async Task StartAsync()
    {
        _cts = new CancellationTokenSource();
        _captureTask = Task.Run(() => CaptureLoopAsync(_cts.Token));
        _guardTask = Task.Run(() => GuardLoopAsync(_cts.Token));
        _examWatchTask = Task.Run(() => ExamWatchLoopAsync(_cts.Token));
        if (_config.AutoConnect) await ConnectLoopAsync(_cts.Token);
    }

    public void UpdateConfig(string studentName, string teacherIp, int port, string receiveDirectory)
    {
        _config.StudentName = studentName;
        _config.TeacherIp = teacherIp;
        _config.Port = port;
        _config.ReceiveDirectory = receiveDirectory;
        StudentConfig.Save(_config);
        try { Directory.CreateDirectory(receiveDirectory); } catch { }
    }

    private async Task ConnectLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            if (_rpc?.IsConnected == true)
            {
                try { await Task.Delay(2000, ct).ConfigureAwait(false); } catch { break; }
                continue;
            }
            try
            {
                await ConnectOnceAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                StatusChanged?.Invoke("未连接：" + ex.Message);
            }
            try { await Task.Delay(2500, ct).ConfigureAwait(false); } catch { break; }
        }
    }

    public async Task<bool> ReconnectNowAsync()
    {
        await _connectLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await DisposeRpcAsync().ConfigureAwait(false);
            var target = await ResolveTeacherAsync().ConfigureAwait(false);
            if (target == null)
            {
                StatusChanged?.Invoke("未找到教师端，请检查网络或手动填写教师端 IP");
                return false;
            }
            await ConnectToAsync(target.Value.Address.ToString(), target.Value.Port).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            StatusChanged?.Invoke("连接失败：" + ex.Message);
            return false;
        }
        finally
        {
            _connectLock.Release();
        }
    }

    private async Task ConnectOnceAsync(CancellationToken ct)
    {
        await _connectLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_rpc?.IsConnected == true) return;
            await DisposeRpcAsync().ConfigureAwait(false);
            var target = await ResolveTeacherAsync().ConfigureAwait(false);
            if (target == null)
            {
                StatusChanged?.Invoke("正在搜索教师端...");
                return;
            }
            await ConnectToAsync(target.Value.Address.ToString(), target.Value.Port).ConfigureAwait(false);
        }
        finally
        {
            _connectLock.Release();
        }
    }

    private async Task<(IPAddress Address, int Port)?> ResolveTeacherAsync()
    {
        if (!string.IsNullOrWhiteSpace(_config.TeacherIp) && IPAddress.TryParse(_config.TeacherIp.Trim(), out var ip))
        {
            return (ip, _config.Port);
        }
        var discovered = await Discovery.FindTeacherAsync(_config.DiscoveryPort, TimeSpan.FromSeconds(1.2)).ConfigureAwait(false);
        if (discovered != null)
        {
            _config.TeacherIp = discovered.Value.Address.ToString();
            StudentConfig.Save(_config);
            return discovered;
        }
        return null;
    }

    private async Task ConnectToAsync(string host, int port)
    {
        var rpc = new RpcClient();
        rpc.MessageReceived += OnMessage;
        rpc.Disconnected += OnDisconnected;
        await rpc.ConnectAsync(host, port).ConfigureAwait(false);
        _rpc = rpc;
        var info = BuildStudentInfo(online: true);
        await rpc.SendAsync(MessageType.HelloStudent, info).ConfigureAwait(false);
        StatusChanged?.Invoke($"已连接教师端 {host}:{port}");
        Log($"已连接到教师端 {host}:{port}");
    }

    private async Task DisposeRpcAsync()
    {
        var old = _rpc;
        _rpc = null;
        if (old != null)
        {
            old.MessageReceived -= OnMessage;
            old.Disconnected -= OnDisconnected;
            await old.DisposeAsync().ConfigureAwait(false);
        }
    }

    private void OnDisconnected()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        StatusChanged?.Invoke("与教师端断开连接，正在重连...");
        Log("与教师端断开连接");
    }

    public StudentInfo BuildStudentInfo(bool online)
    {
        return new StudentInfo
        {
            StudentId = StudentId,
            MachineName = MachineName,
            StudentName = _config.StudentName,
            Ip = GetLocalIp(),
            Group = _currentGroup,
            Online = online,
            ScreenLocked = _screenLocked,
            HandRaised = false,
            CurrentExam = _currentExamId,
            Status = _screenLocked ? "已锁定" : (_broadcastActive ? "正在听讲" : "在线"),
            LastSeen = DateTime.Now,
        };
    }

    private static string GetLocalIp()
    {
        try
        {
            using var socket = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp);
            socket.Connect("8.8.8.8", 53);
            return (socket.LocalEndPoint as IPEndPoint)?.Address.ToString() ?? "127.0.0.1";
        }
        catch
        {
            return "127.0.0.1";
        }
    }

    public async Task SendAsync(MessageType type, object? payload = null, byte[]? binary = null)
    {
        var rpc = _rpc;
        if (rpc == null || !rpc.IsConnected) return;
        try
        {
            await rpc.SendAsync(type, payload, binary).ConfigureAwait(false);
        }
        catch
        {
            // 断开后自动重连
        }
    }

    public void SetScreenLocked(bool locked, string? reason)
    {
        // 锁屏由强制全屏窗口（LockWindow）+ 全局钩子屏蔽退出热键实现；
        // 不再调用 BlockInput，避免把 L+Y+M 后门的键盘钩子也一并屏蔽掉。
        _screenLocked = locked;
        ScreenLockChanged?.Invoke(locked, reason);
        _ = SendAsync(MessageType.StudentStatus, BuildStudentInfo(IsConnected));
    }

    private void OnMessage(MessageEnvelope env)
    {
        try
        {
            HandleMessage(env);
        }
        catch (Exception ex)
        {
            Log("处理消息出错: " + ex.Message);
        }
    }

    private void HandleMessage(MessageEnvelope env)
    {
        switch (env.Type)
        {
            case MessageType.Heartbeat:
                _ = SendAsync(MessageType.HeartbeatAck, null);
                break;
            case MessageType.HelloAck:
                break;
            case MessageType.LockScreen:
                var lockPayload = JsonHelper.FromPayload<LockPayload>(env.Payload);
                SetScreenLocked(lockPayload?.Locked ?? true, lockPayload?.Reason);
                break;
            case MessageType.PowerAction:
                var power = JsonHelper.FromPayload<PowerPayload>(env.Payload);
                if (power != null)
                {
                    var delay = Math.Max(0, power.DelaySeconds);
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(delay * 1000).ConfigureAwait(false);
                        try
                        {
                            switch (power.Action)
                            {
                                case PowerActionKind.Shutdown:
                                    System.Diagnostics.Process.Start("shutdown.exe", "/s /t 0 /f");
                                    break;
                                case PowerActionKind.Restart:
                                    System.Diagnostics.Process.Start("shutdown.exe", "/r /t 0 /f");
                                    break;
                                case PowerActionKind.LogOff:
                                    System.Diagnostics.Process.Start("shutdown.exe", "/l");
                                    break;
                            }
                        }
                        catch (Exception ex)
                        {
                            Log("执行电源操作失败: " + ex.Message);
                        }
                    });
                }
                break;
            case MessageType.BroadcastStart:
                {
                    var start = JsonHelper.FromPayload<BroadcastStartPayload>(env.Payload);
                    _broadcastSessionId = start?.SessionId ?? "";
                    _broadcastActive = true;
                    // 组播模式：加入组播组接收画面；失败（端口被占/网卡不支持组播）时退回 TCP 单播
                    StopMulticastReceiver();
                    if (start is { UseMulticast: true } && !string.IsNullOrWhiteSpace(start.MulticastGroup))
                    {
                        var receiver = new MulticastFrameReceiver();
                        receiver.FrameReceived += OnMulticastFrame;
                        var port = start.MulticastPort > 0 ? start.MulticastPort : MulticastConfig.DefaultPort;
                        if (receiver.Start(start.MulticastGroup, port))
                        {
                            _multicastReceiver = receiver;
                            Log($"教师开始屏幕广播（组播 {start.MulticastGroup}:{port}）");
                        }
                        else
                        {
                            receiver.Dispose();
                            Log("加入组播组失败，将使用 TCP 单播接收广播");
                        }
                    }
                    else
                    {
                        Log("教师开始屏幕广播");
                    }
                    BroadcastStarted?.Invoke();
                    _ = SendAsync(MessageType.StudentStatus, BuildStudentInfo(IsConnected));
                    break;
                }
            case MessageType.BroadcastStop:
                _broadcastActive = false;
                _broadcastSessionId = "";
                StopMulticastReceiver();
                BroadcastStopped?.Invoke();
                Log("教师结束屏幕广播");
                _ = SendAsync(MessageType.StudentStatus, BuildStudentInfo(IsConnected));
                break;
            case MessageType.BroadcastFrame:
                if (_broadcastActive && env.Binary is { Length: > 0 })
                {
                    Interlocked.Increment(ref _tcpBroadcastFramesReceived);
                    var img = DecodeImage(env.Binary);
                    if (img != null) BroadcastFrame?.Invoke(img);
                }
                break;
            case MessageType.DemoStart:
                var demo = JsonHelper.FromPayload<DemoStartPayload>(env.Payload);
                if (demo != null)
                {
                    _demoActive = true;
                    _demoStudentIdForInput = demo.StudentId;
                    DemoStarted?.Invoke(demo);
                }
                break;
            case MessageType.DemoStop:
                _demoActive = false;
                _demoStudentIdForInput = "";
                DemoStopped?.Invoke();
                break;
            case MessageType.DemoFrame:
                if (_demoActive && env.Binary is { Length: > 0 })
                {
                    var img = DecodeImage(env.Binary);
                    if (img != null) DemoFrame?.Invoke(img);
                }
                break;
            case MessageType.MonitorRequest:
                var req = JsonHelper.FromPayload<MonitorRequestPayload>(env.Payload);
                _monitorInterval = req?.Enabled == true ? Math.Max(200, req.IntervalMs) : 0;
                _lastMonitorTick = DateTime.MinValue;
                break;
            case MessageType.MonitorStop:
                _monitorInterval = 0;
                break;
            case MessageType.FileSendStart:
                if (env.Binary is { Length: > 0 } && _activeBroadcastFile != null)
                {
                    OnFileBinary(env.Binary);
                }
                else
                {
                    var fs = JsonHelper.FromPayload<FileSendStartPayload>(env.Payload);
                    if (fs != null)
                    {
                        var target = Path.Combine(ReceiveDirectory, fs.TargetDirectory ?? "");
                        Directory.CreateDirectory(target);
                        var safeName = FileTransferHelper.SanitizeFileName(fs.FileName);
                        var temp = Path.Combine(target, safeName + ".part");
                        var state = new FileReceiveState(fs.TransferId, safeName, target, temp, fs.TotalSize);
                        _receives[fs.TransferId] = state;
                        _activeBroadcastFile = state;
                    }
                }
                break;
            case MessageType.FileSendEnd:
                var end = JsonHelper.FromPayload<FileSendEndPayload>(env.Payload);
                if (end != null && _receives.TryRemove(end.TransferId, out var done))
                {
                    done.Dispose();
                    FinalizeReceived(done);
                    if (ReferenceEquals(_activeBroadcastFile, done)) _activeBroadcastFile = null;
                    _ = SendAsync(MessageType.FileSubmitEnd, new FileSubmitEndPayload(end.TransferId, _config.StudentName));
                }
                break;
            case MessageType.FileSubmitStart:
                if (env.Binary is { Length: > 0 } && _activeSubmitFile != null)
                {
                    OnFileBinary(env.Binary);
                }
                else
                {
                    var sub = JsonHelper.FromPayload<FileSubmitStartPayload>(env.Payload);
                    if (sub != null)
                    {
                        var dir = Path.Combine(ReceiveDirectory, "作业提交");
                        Directory.CreateDirectory(dir);
                        var temp = Path.Combine(dir, sub.TransferId + ".part");
                        var state = new FileSubmitState(sub.TransferId, sub.FileName, sub.HomeworkTitle, temp, sub.TotalSize);
                        _submits[sub.TransferId] = state;
                        _activeSubmitFile = state;
                    }
                }
                break;
            case MessageType.FileSubmitEnd:
                var subEnd = JsonHelper.FromPayload<FileSubmitEndPayload>(env.Payload);
                if (subEnd != null && _submits.TryRemove(subEnd.TransferId, out var subDone))
                {
                    subDone.Dispose();
                    FinalizeSubmit(subDone, subEnd.StudentName ?? _config.StudentName);
                    if (ReferenceEquals(_activeSubmitFile, subDone)) _activeSubmitFile = null;
                }
                break;
            case MessageType.RemoteCommand:
                var cmd = JsonHelper.FromPayload<RemoteCommandPayload>(env.Payload);
                if (cmd != null)
                {
                    _ = Task.Run(async () =>
                    {
                        var result = await RemoteCommandRunner.RunAsync(cmd.Command, cmd.TimeoutSeconds).ConfigureAwait(false);
                        await SendAsync(MessageType.CommandResult, result).ConfigureAwait(false);
                        CommandResultReceived?.Invoke(result);
                        CommandCompleted?.Invoke();
                    });
                }
                break;
            case MessageType.Message:
                var msg = JsonHelper.FromPayload<MessagePayload>(env.Payload);
                if (msg != null)
                {
                    MessageReceived?.Invoke(msg);
                    Log("收到教师消息：" + msg.Text);
                }
                break;
            case MessageType.RollCallRequest:
                RollCallRequested?.Invoke();
                break;
            case MessageType.HandRaise:
                var ack = JsonHelper.FromPayload<HandRaiseAckPayload>(env.Payload);
                if (ack != null) HandRaiseAcknowledged?.Invoke(ack);
                break;
            case MessageType.GroupAssign:
                var group = JsonHelper.FromPayload<GroupAssignPayload>(env.Payload);
                if (group != null)
                {
                    _currentGroup = group.GroupName;
                    GroupAssigned?.Invoke(group);
                    _ = SendAsync(MessageType.StudentStatus, BuildStudentInfo(IsConnected));
                }
                break;
            case MessageType.GroupChat:
                var chat = JsonHelper.FromPayload<GroupChatPayload>(env.Payload);
                if (chat != null) GroupChatReceived?.Invoke(chat);
                break;
            case MessageType.GroupDissolve:
                _currentGroup = "";
                GroupDissolved?.Invoke();
                _ = SendAsync(MessageType.StudentStatus, BuildStudentInfo(IsConnected));
                break;
            case MessageType.InternetPolicy:
                var policy = JsonHelper.FromPayload<InternetPolicyPayload>(env.Payload);
                if (policy != null)
                {
                    var ok = HostsFileManager.Apply(policy.BlockInternet, policy.CustomBlockedHosts?.Split(',', StringSplitOptions.RemoveEmptyEntries), out var msg2);
                    Log(msg2);
                    InternetPolicyChanged?.Invoke(policy);
                }
                break;
            case MessageType.ExamStart:
                var exam = JsonHelper.FromPayload<ExamStartPayload>(env.Payload);
                if (exam != null)
                {
                    _currentExamId = exam.ExamId;
                    ExamStarted?.Invoke(exam);
                    Log("收到考试：" + exam.Title);
                    _ = SendAsync(MessageType.StudentStatus, BuildStudentInfo(IsConnected));
                }
                break;
            case MessageType.ExamStop:
                _currentExamId = "";
                ExamStopped?.Invoke();
                _ = SendAsync(MessageType.StudentStatus, BuildStudentInfo(IsConnected));
                break;
            case MessageType.Log:
                var logPayload = JsonHelper.FromPayload<LogPayload>(env.Payload);
                if (logPayload != null) Log(logPayload.Message);
                break;
            case MessageType.HomeworkPublish:
                var hw = JsonHelper.FromPayload<HomeworkPublishPayload>(env.Payload);
                if (hw != null)
                {
                    _currentHomeworkId = hw.HomeworkId;
                    HomeworkPublished?.Invoke(hw);
                    Log("收到作业：" + hw.Title);
                }
                break;
            case MessageType.HomeworkStop:
                HomeworkStopped?.Invoke(_currentHomeworkId);
                _currentHomeworkId = "";
                _ = SendAsync(MessageType.StudentStatus, BuildStudentInfo(IsConnected));
                break;
            case MessageType.InputEvent:
                var input = JsonHelper.FromPayload<DemoInputPayload>(env.Payload);
                if (input != null)
                {
                    if (_demoStudentIdForInput != StudentId) break;
                    if (input.IsMouseButton)
                    {
                        InputInjector.InjectMouseButton(input.KeyCode, input.Down);
                    }
                    else if (input.WheelDelta != 0)
                    {
                        InputInjector.InjectWheel(input.WheelDelta);
                    }
                    else if (input.KeyCode == 0)
                    {
                        var sw = System.Windows.Forms.Screen.PrimaryScreen?.Bounds.Width ?? 1920;
                        var sh = System.Windows.Forms.Screen.PrimaryScreen?.Bounds.Height ?? 1080;
                        var x = input.ScreenWidth > 0 ? (int)Math.Round(input.MouseX * (double)sw / input.ScreenWidth) : input.MouseX;
                        var y = input.ScreenHeight > 0 ? (int)Math.Round(input.MouseY * (double)sh / input.ScreenHeight) : input.MouseY;
                        InputInjector.InjectMouseMove(x, y);
                    }
                    else
                    {
                        InputInjector.InjectKey(input.KeyCode, input.Down, input.Extended);
                    }
                }
                break;
            case MessageType.AnnotationStroke:
                var annotation = JsonHelper.FromPayload<AnnotationPayload>(env.Payload);
                if (annotation != null) AnnotationReceived?.Invoke(annotation);
                break;
            case MessageType.GuardPolicy:
                var guard = JsonHelper.FromPayload<GuardPolicyPayload>(env.Payload);
                SetStrictMode(guard?.Enabled == true);
                break;
            case MessageType.AudioVolume:
                var audio = JsonHelper.FromPayload<AudioVolumePayload>(env.Payload);
                if (audio != null) _ = Task.Run(() => ApplyAudioVolume(audio));
                break;
            case MessageType.SnapshotRequest:
                var snap = JsonHelper.FromPayload<SnapshotRequestPayload>(env.Payload);
                if (snap != null) _ = Task.Run(() => HandleSnapshotRequest(snap));
                break;
            case MessageType.HeartbeatAck:
            default:
                break;
        }
    }

    private void FinalizeReceived(FileReceiveState state)
    {
        try
        {
            if (File.Exists(state.TempPath))
            {
                var final = Path.Combine(state.TargetDirectory, state.FileName);
                if (File.Exists(final)) File.Delete(final);
                File.Move(state.TempPath, final);
                FileReceived?.Invoke(final);
                Log("已接收文件：" + final);
            }
        }
        catch (Exception ex)
        {
            Log("保存接收文件失败: " + ex.Message);
        }
    }

    private void FinalizeSubmit(FileSubmitState state, string studentName)
    {
        try
        {
            if (File.Exists(state.TempPath))
            {
                var finalName = $"{FileTransferHelper.SanitizeFileName(studentName)}_{DateTime.Now:HHmmss}_{FileTransferHelper.SanitizeFileName(state.FileName)}";
                var final = Path.Combine(Path.GetDirectoryName(state.TempPath)!, finalName);
                if (File.Exists(final)) File.Delete(final);
                File.Move(state.TempPath, final);
                Log("作业文件已上传：" + final);
                _ = SendAsync(MessageType.FileSubmitEnd, new FileSubmitEndPayload(state.TransferId, _config.StudentName));
            }
        }
        catch (Exception ex)
        {
            Log("作业文件处理失败: " + ex.Message);
        }
    }

    public void OnFileBinary(byte[] data)
    {
        try
        {
            var tempPath = _activeBroadcastFile?.TempPath ?? _activeSubmitFile?.TempPath;
            if (tempPath == null) return;
            using var fs = new FileStream(tempPath, FileMode.Append, FileAccess.Write, FileShare.Read);
            fs.Write(data, 0, data.Length);
        }
        catch (Exception ex)
        {
            Log("写入文件失败: " + ex.Message);
        }
    }

    public async Task RaiseHandAsync(string message)
    {
        await SendAsync(MessageType.HandRaise, new HandRaisePayload(StudentId, message)).ConfigureAwait(false);
    }

    public async Task SubmitRollCallAsync(bool present)
    {
        await SendAsync(MessageType.RollCallResult, new RollCallResultPayload(StudentId, _config.StudentName, present)).ConfigureAwait(false);
    }

    public async Task SubmitExamAsync(string examId, int[] answers, int score, int total)
    {
        await SendAsync(MessageType.ExamSubmit, new ExamSubmitPayload(examId, StudentId, answers)).ConfigureAwait(false);
        await SendAsync(MessageType.ExamReport, new ExamReportPayload(examId, StudentId, _config.StudentName, "", answers, score, total, DateTime.Now)).ConfigureAwait(false);
        _currentExamId = "";
        await SendAsync(MessageType.StudentStatus, BuildStudentInfo(IsConnected)).ConfigureAwait(false);
    }

    public async Task SubmitHomeworkFileAsync(HomeworkPublishPayload homework, string filePath)
    {
        if (!File.Exists(filePath)) return;
        var info = new FileInfo(filePath);
        const int chunk = 64 * 1024;
        var transferId = Guid.NewGuid().ToString("N");
        await SendAsync(MessageType.FileSubmitStart, new FileSubmitStartPayload(transferId, info.Name, info.Length, chunk, homework.Title)).ConfigureAwait(false);
        using var fs = File.OpenRead(filePath);
        var buffer = new byte[chunk];
        int read;
        while ((read = await fs.ReadAsync(buffer).ConfigureAwait(false)) > 0)
        {
            var chunkBytes = read == chunk ? buffer : buffer.AsSpan(0, read).ToArray();
            await SendAsync(MessageType.FileSubmitStart, null, chunkBytes).ConfigureAwait(false);
        }
        await SendAsync(MessageType.FileSubmitEnd, new FileSubmitEndPayload(transferId, _config.StudentName)).ConfigureAwait(false);
    }

    public async Task SendGroupChatAsync(string text)
    {
        if (string.IsNullOrEmpty(_currentGroup)) return;
        await SendAsync(MessageType.GroupChat, new GroupChatPayload(_currentGroup, _config.StudentName, text)).ConfigureAwait(false);
    }

    public async Task SendDanmakuAsync(string text, bool anonymous)
    {
        await SendAsync(MessageType.DanmakuSend, new DanmakuPayload(StudentId, _config.StudentName, text, anonymous, DateTime.Now)).ConfigureAwait(false);
    }

    // ================= 组播广播接收 =================
    private void OnMulticastFrame(byte[] jpeg)
    {
        if (!_broadcastActive || _multicastReceiver == null || jpeg.Length == 0) return;
        Interlocked.Increment(ref _multicastFramesReceived);
        var img = DecodeImage(jpeg);
        if (img != null) BroadcastFrame?.Invoke(img);
    }

    private void StopMulticastReceiver()
    {
        var receiver = _multicastReceiver;
        _multicastReceiver = null;
        if (receiver == null) return;
        try { receiver.FrameReceived -= OnMulticastFrame; } catch { }
        try { receiver.Dispose(); } catch { }
    }

    // ================= 机房高频控制 =================
    private void ApplyAudioVolume(AudioVolumePayload payload)
    {
        string error;
        bool ok;
        if (payload.Mute)
        {
            ok = AudioControl.SetMute(true, out error);
            Log(ok ? "教师已将本机静音" : $"静音失败：{error}");
        }
        else
        {
            ok = AudioControl.SetMute(false, out error) && AudioControl.SetVolume(payload.VolumePercent, out error);
            Log(ok ? $"教师已将本机音量设为 {payload.VolumePercent}%" : $"设置音量失败：{error}");
        }
    }

    private void HandleSnapshotRequest(SnapshotRequestPayload request)
    {
        try
        {
            using var bmp = ScreenCaptureHelper.CapturePrimaryScreen();
            if (bmp == null)
            {
                Log("屏幕快照失败：无法采集当前屏幕");
                return;
            }
            var jpeg = ScreenCaptureHelper.EncodeJpeg(bmp, 85, 1920);
            if (jpeg == null || jpeg.Length == 0) return;
            var fileName = $"{FileTransferHelper.SanitizeFileName(request.StudentName)}_{FileTransferHelper.SanitizeFileName(request.MachineName)}.jpg";
            _ = SendAsync(MessageType.SnapshotResult,
                new SnapshotResultPayload(request.RequestId, request.StudentId, request.StudentName, request.MachineName, fileName),
                jpeg);
            Log("已回传屏幕快照");
        }
        catch (Exception ex)
        {
            Log("屏幕快照失败：" + ex.Message);
        }
    }

    // ================= 严格模式（防逃课守护） =================
    private void SetStrictMode(bool enabled)
    {
        if (_strictMode == enabled) return;
        _strictMode = enabled;
        if (enabled) EnsureGuardProcess();
        else StopGuardProcess();
        Log(enabled ? "教师已开启严格模式：无法退出、退出热键已屏蔽" : "教师已关闭严格模式");
        StrictModeChanged?.Invoke(enabled);
    }

    /// <summary>启动守护进程：主进程被结束时由守护进程重新拉起学生端。</summary>
    private void EnsureGuardProcess()
    {
        lock (_guardLock)
        {
            try
            {
                if (_guardProcess != null && !_guardProcess.HasExited) return;
                var exe = Environment.ProcessPath;
                if (string.IsNullOrEmpty(exe)) return;
                _guardProcess = Process.Start(new ProcessStartInfo(exe, $"--guard {Environment.ProcessId}")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
                    WorkingDirectory = AppContext.BaseDirectory,
                });
            }
            catch (Exception ex)
            {
                Log("启动守护进程失败：" + ex.Message);
            }
        }
    }

    private void StopGuardProcess()
    {
        lock (_guardLock)
        {
            try
            {
                if (_guardProcess != null && !_guardProcess.HasExited) _guardProcess.Kill(true);
            }
            catch { }
            _guardProcess = null;
        }
    }

    private async Task GuardLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (_strictMode)
                {
                    // 守护进程被结束时重新拉起（互相守护）
                    EnsureGuardProcess();
                    // 清理任务管理器
                    foreach (var p in Process.GetProcessesByName("taskmgr"))
                    {
                        try { p.Kill(); } catch { }
                        finally { p.Dispose(); }
                    }
                }
            }
            catch { }
            try { await Task.Delay(1500, ct).ConfigureAwait(false); } catch { break; }
        }
    }

    // ================= 防作弊监考（考试期间异常行为检测） =================
    private static readonly Dictionary<string, (string Kind, string Label)> SuspiciousProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        ["chrome"] = ("浏览器", "打开了浏览器"),
        ["msedge"] = ("浏览器", "打开了浏览器"),
        ["firefox"] = ("浏览器", "打开了浏览器"),
        ["iexplore"] = ("浏览器", "打开了浏览器"),
        ["360se"] = ("浏览器", "打开了浏览器"),
        ["360chrome"] = ("浏览器", "打开了浏览器"),
        ["360chromeX"] = ("浏览器", "打开了浏览器"),
        ["qqbrowser"] = ("浏览器", "打开了浏览器"),
        ["sogouexplorer"] = ("浏览器", "打开了浏览器"),
        ["opera"] = ("浏览器", "打开了浏览器"),
        ["brave"] = ("浏览器", "打开了浏览器"),
        ["qq"] = ("聊天工具", "打开了 QQ"),
        ["tim"] = ("聊天工具", "打开了 TIM"),
        ["wechat"] = ("聊天工具", "打开了微信"),
        ["weixin"] = ("聊天工具", "打开了微信"),
        ["dingtalk"] = ("聊天工具", "打开了钉钉"),
        ["feishu"] = ("聊天工具", "打开了飞书"),
        ["lark"] = ("聊天工具", "打开了飞书"),
        ["telegram"] = ("聊天工具", "打开了 Telegram"),
        ["skype"] = ("聊天工具", "打开了 Skype"),
        ["whatsapp"] = ("聊天工具", "打开了 WhatsApp"),
        ["mstsc"] = ("远程控制", "运行了远程桌面"),
        ["teamviewer"] = ("远程控制", "运行了 TeamViewer"),
        ["anydesk"] = ("远程控制", "运行了 AnyDesk"),
        ["todesk"] = ("远程控制", "运行了 ToDesk"),
        ["sunlogin"] = ("远程控制", "运行了向日葵"),
        ["rustdesk"] = ("远程控制", "运行了 RustDesk"),
        ["vncviewer"] = ("远程控制", "运行了 VNC"),
        ["virtualboxvm"] = ("虚拟机", "运行了 VirtualBox"),
        ["vmware"] = ("虚拟机", "运行了 VMware"),
        ["vmplayer"] = ("虚拟机", "运行了 VMware Player"),
        ["vboxheadless"] = ("虚拟机", "运行了 VirtualBox"),
        ["taskmgr"] = ("任务管理器", "打开了任务管理器"),
    };

    private async Task ExamWatchLoopAsync(CancellationToken ct)
    {
        var lastAlert = new Dictionary<string, DateTime>();
        var multiMonitorReported = false;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var examId = _currentExamId;
                if (examId.Length > 0)
                {
                    // 1) 多显示器
                    var screenCount = System.Windows.Forms.Screen.AllScreens.Length;
                    if (!multiMonitorReported && screenCount > 1)
                    {
                        multiMonitorReported = true;
                        ReportExamAlert(examId, "多显示器", $"检测到 {screenCount} 块显示器", lastAlert);
                    }

                    // 2) 前台窗口是否切换到其他程序
                    var fg = NativeMethods.GetForegroundWindow();
                    if (fg != IntPtr.Zero)
                    {
                        NativeMethods.GetWindowThreadProcessId(fg, out var pid);
                        if (pid != 0 && pid != Environment.ProcessId)
                        {
                            string procName = "";
                            string title = "";
                            try
                            {
                                using var p = Process.GetProcessById((int)pid);
                                procName = p.ProcessName;
                            }
                            catch { }
                            try
                            {
                                var sb = new StringBuilder(256);
                                NativeMethods.GetWindowText(fg, sb, sb.Capacity);
                                title = sb.ToString().Trim();
                            }
                            catch { }
                            if (!string.IsNullOrEmpty(procName) && !procName.Equals("explorer", StringComparison.OrdinalIgnoreCase))
                            {
                                if (SuspiciousProcesses.TryGetValue(procName, out var info))
                                    ReportExamAlert(examId, info.Kind, $"{info.Label}（{procName}.exe）{(title.Length > 0 ? "：" + title : "")}", lastAlert);
                                else
                                    ReportExamAlert(examId, "切屏", $"切换到其他程序：{procName}.exe{(title.Length > 0 ? "（" + title + "）" : "")}", lastAlert);
                            }
                        }
                    }
                }
                else
                {
                    multiMonitorReported = false;
                }
            }
            catch { }
            try { await Task.Delay(1500, ct).ConfigureAwait(false); } catch { break; }
        }
    }

    private void ReportExamAlert(string examId, string kind, string detail, Dictionary<string, DateTime> lastAlert)
    {
        var key = kind + "|" + detail;
        var now = DateTime.Now;
        if (lastAlert.TryGetValue(key, out var last) && (now - last).TotalSeconds < 20) return;
        lastAlert[key] = now;
        _ = SendAsync(MessageType.ExamAlert, new ExamAlertPayload(StudentId, _config.StudentName, examId, kind, detail, now));
    }

    private async Task CaptureLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var rpc = _rpc;
                if (rpc != null && rpc.IsConnected)
                {
                    var now = DateTime.UtcNow;
                    var sendMonitor = _monitorInterval > 0 && (now - _lastMonitorTick).TotalMilliseconds >= _monitorInterval;
                    if (_broadcastActive || _demoActive || sendMonitor)
                    {
                        if (Interlocked.Exchange(ref _busySendingFrame, 1) == 0)
                        {
                            try
                            {
                                if (sendMonitor) _lastMonitorTick = now;
                                using var bmp = ScreenCaptureHelper.CapturePrimaryScreen();
                                if (bmp != null)
                                {
                                    if (_demoActive)
                                    {
                                        var jpeg = ScreenCaptureHelper.EncodeJpeg(bmp, 85, 1600);
                                        await SendAsync(MessageType.DemoFrame, new DemoFramePayload("", bmp.Width, bmp.Height), jpeg).ConfigureAwait(false);
                                    }
                                    if (_broadcastActive)
                                    {
                                        var jpeg = ScreenCaptureHelper.EncodeJpeg(bmp, 85, 1920);
                                        await SendAsync(MessageType.BroadcastFrame, new BroadcastFramePayload("", bmp.Width, bmp.Height), jpeg).ConfigureAwait(false);
                                    }
                                    if (sendMonitor)
                                    {
                                        var jpeg = ScreenCaptureHelper.EncodeJpeg(bmp, 65, 640);
                                        await SendAsync(MessageType.MonitorFrame, new MonitorFramePayload(StudentId, bmp.Width, bmp.Height), jpeg).ConfigureAwait(false);
                                    }
                                }
                            }
                            finally
                            {
                                Interlocked.Exchange(ref _busySendingFrame, 0);
                            }
                        }
                    }
                }
            }
            catch
            {
                // 忽略单帧采集错误
            }
            try { await Task.Delay(_broadcastActive || _demoActive ? 120 : 400, ct).ConfigureAwait(false); } catch { break; }
        }
    }

    public static BitmapSource? DecodeImage(byte[] data)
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

    private void Log(string message)
    {
        LogAdded?.Invoke($"[{DateTime.Now:HH:mm:ss}] {message}");
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        StopGuardProcess();
        StopMulticastReceiver();
        try { _cts?.Cancel(); } catch { }
        try { _captureTask?.Wait(500); } catch { }
        try { _rpc?.DisposeAsync().AsTask().Wait(500); } catch { }
        try { NativeMethods.BlockInput(false); } catch { }
        foreach (var f in _receives.Values) f.Dispose();
        foreach (var f in _submits.Values) f.Dispose();
        _cts?.Dispose();
        _connectLock.Dispose();
    }

    private sealed class FileReceiveState : IDisposable
    {
        public string TransferId { get; }
        public string FileName { get; }
        public string TargetDirectory { get; }
        public string TempPath { get; }
        public long TotalSize { get; }

        public FileReceiveState(string transferId, string fileName, string targetDirectory, string tempPath, long totalSize)
        {
            TransferId = transferId;
            FileName = fileName;
            TargetDirectory = targetDirectory;
            TempPath = tempPath;
            TotalSize = totalSize;
        }

        public void Dispose()
        {
            try { if (File.Exists(TempPath) && new FileInfo(TempPath).Length == 0) File.Delete(TempPath); } catch { }
        }
    }

    private sealed class FileSubmitState : IDisposable
    {
        public string TransferId { get; }
        public string FileName { get; }
        public string HomeworkTitle { get; }
        public string TempPath { get; }
        public long TotalSize { get; }

        public FileSubmitState(string transferId, string fileName, string homeworkTitle, string tempPath, long totalSize)
        {
            TransferId = transferId;
            FileName = fileName;
            HomeworkTitle = homeworkTitle;
            TempPath = tempPath;
            TotalSize = totalSize;
        }

        public void Dispose()
        {
            try { if (File.Exists(TempPath) && new FileInfo(TempPath).Length == 0) File.Delete(TempPath); } catch { }
        }
    }
}
