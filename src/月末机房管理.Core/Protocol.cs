using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace 月末机房管理.Core;

public static class Protocol
{
    public const int DefaultPort = 45200;
    public const string DiscoveryRequest = "MOJI-DISCOVER";
    public const string DiscoveryReplyPrefix = "MOJI-TEACHER ";
    public const int MaxFrameSize = 32 * 1024 * 1024;

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };
}

public enum MessageType
{
    // 握手 / 心跳
    HelloStudent,
    HelloAck,
    Heartbeat,
    HeartbeatAck,
    // 控制
    LockScreen,
    UnlockScreen,
    PowerAction,
    // 广播 / 演示 / 监控
    BroadcastStart,
    BroadcastStop,
    BroadcastFrame,
    DemoStart,
    DemoStop,
    DemoFrame,
    MonitorRequest,
    MonitorStop,
    MonitorFrame,
    // 文件 / 命令 / 消息
    FileSendStart,
    FileSendEnd,
    FileSubmitStart,
    FileSubmitEnd,
    RemoteCommand,
    CommandResult,
    Message,
    // 课堂互动
    HandRaise,
    RollCallRequest,
    RollCallResult,
    RollCallReport,
    // 分组讨论
    GroupAssign,
    GroupChat,
    GroupDissolve,
    // 上网限制
    InternetPolicy,
    // 考试
    ExamStart,
    ExamSubmit,
    ExamStop,
    ExamReport,
    // 作业
    HomeworkPublish,
    HomeworkSubmit,
    HomeworkStop,
    HomeworkReport,
    // 事件通知
    StudentStatus,
    Log,
    InputEvent,
    // 屏幕批注
    AnnotationStroke,
    // 课堂弹幕
    DanmakuSend,
    // 防作弊监考
    ExamAlert,
    // 防逃课严格模式
    GuardPolicy,
    // 机房常用控制
    AudioVolume,
    SnapshotRequest,
    SnapshotResult,
}

/// <summary>教师端转发给演示学生的键鼠事件。</summary>
public sealed record DemoInputPayload(
    int KeyCode,
    bool Down,
    bool Extended,
    int MouseX,
    int MouseY,
    int ScreenWidth,
    int ScreenHeight,
    bool IsMouseButton = false,
    int WheelDelta = 0);

public enum PowerActionKind
{
    Shutdown,
    Restart,
    LogOff,
}

public sealed class MessageEnvelope
{
    public MessageType Type { get; set; }
    public string? RequestId { get; set; }
    public string? Payload { get; set; }
    public byte[]? Binary { get; set; }
}

/// <summary>
/// 基于 TCP 长度前缀帧的简单可靠通信层（客户端侧），用于学生端与教师端通信。
/// </summary>
public sealed class RpcClient : IAsyncDisposable
{
    private readonly TcpClient _client = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private NetworkStream? _stream;
    private Task? _readLoop;
    private int _disposed;

    public event Action<MessageEnvelope>? MessageReceived;
    public event Action? Disconnected;

    public bool IsConnected => _client.Connected && _stream != null && Volatile.Read(ref _disposed) == 0;

    public async Task ConnectAsync(string host, int port, CancellationToken ct = default)
    {
        await _client.ConnectAsync(host, port, ct).ConfigureAwait(false);
        _client.NoDelay = true;
        _stream = _client.GetStream();
        _readLoop = Task.Run(() => ReadLoopAsync(_cts.Token));
    }

    public async Task SendAsync(MessageEnvelope envelope, CancellationToken ct = default)
    {
        if (_stream == null) throw new InvalidOperationException("未连接到教师端");
        var json = JsonSerializer.SerializeToUtf8Bytes(envelope, Protocol.JsonOptions);
        var frame = new byte[4 + json.Length];
        BinaryPrimitives_WriteInt32(frame, json.Length);
        Buffer.BlockCopy(json, 0, frame, 4, json.Length);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _stream.WriteAsync(frame, ct).ConfigureAwait(false);
            await _stream.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public Task SendAsync(MessageType type, object? payload = null, byte[]? binary = null, string? requestId = null, CancellationToken ct = default)
    {
        var envelope = new MessageEnvelope
        {
            Type = type,
            RequestId = requestId,
            Binary = binary,
            Payload = payload == null ? null : JsonSerializer.Serialize(payload, Protocol.JsonOptions),
        };
        return SendAsync(envelope, ct);
    }

    private async Task ReadLoopAsync(CancellationToken ct)
    {
        var header = new byte[4];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (!await ReadExactAsync(header, ct).ConfigureAwait(false)) break;
                var length = BinaryPrimitives_ReadInt32(header);
                if (length <= 0 || length > Protocol.MaxFrameSize) break;
                var body = new byte[length];
                if (!await ReadExactAsync(body, ct).ConfigureAwait(false)) break;
                MessageEnvelope? envelope;
                try
                {
                    envelope = JsonSerializer.Deserialize<MessageEnvelope>(body, Protocol.JsonOptions);
                }
                catch
                {
                    continue;
                }
                if (envelope != null)
                {
                    try { MessageReceived?.Invoke(envelope); } catch { }
                }
            }
        }
        catch
        {
            // 连接断开或取消
        }
        finally
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                try { Disconnected?.Invoke(); } catch { }
            }
        }
    }

    private async Task<bool> ReadExactAsync(byte[] buffer, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await _stream!.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct).ConfigureAwait(false);
            if (read == 0) return false;
            offset += read;
        }
        return true;
    }

    private static void BinaryPrimitives_WriteInt32(byte[] buffer, int value)
    {
        buffer[0] = (byte)(value >> 24);
        buffer[1] = (byte)(value >> 16);
        buffer[2] = (byte)(value >> 8);
        buffer[3] = (byte)value;
    }

    private static int BinaryPrimitives_ReadInt32(byte[] buffer)
        => (buffer[0] << 24) | (buffer[1] << 16) | (buffer[2] << 8) | buffer[3];

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _cts.Cancel(); } catch { }
        try { _client.Close(); } catch { }
        if (_readLoop != null)
        {
            try { await _readLoop.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); } catch { }
        }
        _cts.Dispose();
        _writeLock.Dispose();
    }
}

/// <summary>
/// 局域网发现：教师端监听 UDP 广播，学生端发送发现请求并获取教师端 IP 与端口。
/// </summary>
public static class Discovery
{
    public static async Task<(IPAddress Address, int Port)?> FindTeacherAsync(int discoveryPort, TimeSpan timeout)
    {
        try
        {
            using var udp = new UdpClient();
            udp.EnableBroadcast = true;
            var request = Encoding.UTF8.GetBytes(Protocol.DiscoveryRequest);
            var target = new IPEndPoint(IPAddress.Broadcast, discoveryPort);
            await udp.SendAsync(request, request.Length, target).ConfigureAwait(false);
            var deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                var remaining = deadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero) break;
                using var cts = new CancellationTokenSource(remaining);
                try
                {
                    var result = await udp.ReceiveAsync(cts.Token).ConfigureAwait(false);
                    var text = Encoding.UTF8.GetString(result.Buffer);
                    if (!text.StartsWith(Protocol.DiscoveryReplyPrefix, StringComparison.Ordinal)) continue;
                    if (int.TryParse(text.AsSpan(Protocol.DiscoveryReplyPrefix.Length).Trim(), out var port))
                    {
                        return (result.RemoteEndPoint.Address, port);
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
        catch
        {
            // 广播不可用时回退为手动输入
        }
        return null;
    }
}
