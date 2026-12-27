using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace 月末机房管理.Core;

public sealed class TeacherClient : IDisposable
{
    private readonly ConcurrentDictionary<Guid, TcpClient> _clients = new();
    private readonly ConcurrentDictionary<Guid, NetworkStream> _streams = new();
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _locks = new();
    private TcpListener? _listener;
    private UdpClient? _udp;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;
    private Task? _udpTask;
    private InputForwarder? _inputForwarder;
    private Guid _demoStudentClientId;
    private int _lastMouseX;
    private int _lastMouseY;
    private int _screenWidth = 1920;
    private int _screenHeight = 1080;

    public int Port { get; private set; } = Protocol.DefaultPort;
    public int DiscoveryPort { get; private set; } = Protocol.DefaultPort + 1;
    public string ServerName { get; set; } = Environment.MachineName;

    public event Action<Guid, MessageEnvelope>? MessageReceived;
    public event Action<Guid>? ClientDisconnected;
    public event Action<string>? Log;

    public void Start(int port = Protocol.DefaultPort, int discoveryPort = Protocol.DefaultPort + 1)
    {
        Port = port;
        DiscoveryPort = discoveryPort;
        _cts = new CancellationTokenSource();
        _listener = new TcpListener(IPAddress.Any, port);
        _listener.Start();
        _acceptTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
        try
        {
            _udp = new UdpClient(discoveryPort) { EnableBroadcast = true };
            _udpTask = Task.Run(() => UdpLoopAsync(_cts.Token));
        }
        catch (Exception ex)
        {
            Log?.Invoke($"UDP 发现服务启动失败（不影响手动连接）: {ex.Message}");
        }
        Log?.Invoke($"教师端服务已启动，端口 {port}，发现端口 {discoveryPort}");
    }

    public void Stop()
    {
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        try { _udp?.Dispose(); } catch { }
        foreach (var id in _clients.Keys.ToList()) Disconnect(id);
        // 等待监听/发现循环真正退出，避免调用方紧接着重新绑定同一端口时撞上 10048
        try
        {
            var tasks = new List<Task>(2);
            if (_acceptTask != null) tasks.Add(_acceptTask);
            if (_udpTask != null) tasks.Add(_udpTask);
            if (tasks.Count > 0) Task.WaitAll(tasks.ToArray(), 1500);
        }
        catch { }
        _acceptTask = null;
        _udpTask = null;
        _listener = null;
        _udp = null;
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var client = await _listener!.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                client.NoDelay = true;
                var id = Guid.NewGuid();
                _clients[id] = client;
                var stream = client.GetStream();
                _streams[id] = stream;
                _locks[id] = new SemaphoreSlim(1, 1);
                _ = Task.Run(() => ReadLoopAsync(id, stream, ct), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                if (ct.IsCancellationRequested) break;
                await Task.Delay(50).ConfigureAwait(false);
            }
        }
    }

    private async Task UdpLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var result = await _udp!.ReceiveAsync(ct).ConfigureAwait(false);
                var text = Encoding.UTF8.GetString(result.Buffer);
                if (text == Protocol.DiscoveryRequest)
                {
                    var reply = Encoding.UTF8.GetBytes(Protocol.DiscoveryReplyPrefix + Port);
                    await _udp.SendAsync(reply, reply.Length, result.RemoteEndPoint).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                if (ct.IsCancellationRequested) break;
                await Task.Delay(50).ConfigureAwait(false);
            }
        }
    }

    private async Task ReadLoopAsync(Guid clientId, NetworkStream stream, CancellationToken ct)
    {
        var header = new byte[4];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (!await ReadExactAsync(stream, header, ct).ConfigureAwait(false)) break;
                var length = ReadInt32(header);
                if (length <= 0 || length > Protocol.MaxFrameSize) break;
                var body = new byte[length];
                if (!await ReadExactAsync(stream, body, ct).ConfigureAwait(false)) break;
                MessageEnvelope? envelope;
                try
                {
                    envelope = JsonSerializer.Deserialize<MessageEnvelope>(body, Protocol.JsonOptions);
                }
                catch
                {
                    continue;
                }
                if (envelope == null) continue;
                try { MessageReceived?.Invoke(clientId, envelope); } catch { }
            }
        }
        catch
        {
            // 客户端断开
        }
        finally
        {
            Disconnect(clientId);
        }
    }

    private static async Task<bool> ReadExactAsync(NetworkStream stream, byte[] buffer, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct).ConfigureAwait(false);
            if (read == 0) return false;
            offset += read;
        }
        return true;
    }

    private static int ReadInt32(byte[] buffer)
        => (buffer[0] << 24) | (buffer[1] << 16) | (buffer[2] << 8) | buffer[3];

    private static void WriteInt32(byte[] buffer, int value)
    {
        buffer[0] = (byte)(value >> 24);
        buffer[1] = (byte)(value >> 16);
        buffer[2] = (byte)(value >> 8);
        buffer[3] = (byte)value;
    }

    public async Task SendAsync(Guid clientId, MessageType type, object? payload = null, byte[]? binary = null, CancellationToken ct = default)
    {
        if (!_streams.TryGetValue(clientId, out var stream)) return;
        if (!_locks.TryGetValue(clientId, out var gate)) return;
        var envelope = new MessageEnvelope
        {
            Type = type,
            Payload = payload == null ? null : JsonSerializer.Serialize(payload, Protocol.JsonOptions),
            Binary = binary,
        };
        var json = JsonSerializer.SerializeToUtf8Bytes(envelope, Protocol.JsonOptions);
        var frame = new byte[4 + json.Length];
        WriteInt32(frame, json.Length);
        Buffer.BlockCopy(json, 0, frame, 4, json.Length);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await stream.WriteAsync(frame, ct).ConfigureAwait(false);
        }
        catch
        {
            Disconnect(clientId);
        }
        finally
        {
            gate.Release();
        }
    }

    public Task SendAsync(Guid clientId, MessageType type, object? payload, CancellationToken ct)
        => SendAsync(clientId, type, payload, null, ct);

    public async Task SendToAllAsync(MessageType type, object? payload = null, byte[]? binary = null)
    {
        foreach (var id in _clients.Keys.ToList())
        {
            await SendAsync(id, type, payload, binary).ConfigureAwait(false);
        }
    }

    private void OnKeyEvent(int vk, bool down, bool extended)
    {
        if (_demoStudentClientId == Guid.Empty) return;
        var payload = new DemoInputPayload(vk, down, extended, _lastMouseX, _lastMouseY, _screenWidth, _screenHeight);
        _ = SendAsync(_demoStudentClientId, MessageType.InputEvent, payload);
    }

    private void OnMouseMove(int x, int y, int sw, int sh)
    {
        _screenWidth = sw;
        _screenHeight = sh;
        _lastMouseX = x;
        _lastMouseY = y;
        if (_demoStudentClientId == Guid.Empty) return;
        var payload = new DemoInputPayload(0, false, false, x, y, sw, sh);
        _ = SendAsync(_demoStudentClientId, MessageType.InputEvent, payload);
    }

    private void OnMouseButton(int button, bool down)
    {
        if (_demoStudentClientId == Guid.Empty) return;
        var payload = new DemoInputPayload(button, down, false, _lastMouseX, _lastMouseY, _screenWidth, _screenHeight, IsMouseButton: true);
        _ = SendAsync(_demoStudentClientId, MessageType.InputEvent, payload);
    }

    private void OnMouseWheel(int delta)
    {
        if (_demoStudentClientId == Guid.Empty) return;
        var payload = new DemoInputPayload(0, false, false, _lastMouseX, _lastMouseY, _screenWidth, _screenHeight, WheelDelta: delta);
        _ = SendAsync(_demoStudentClientId, MessageType.InputEvent, payload);
    }

    /// <summary>开始把教师端键鼠事件转发给正在演示的学生。</summary>
    public void StartForwardingInput(Guid studentClientId)
    {
        _demoStudentClientId = studentClientId;
        _inputForwarder ??= new InputForwarder();
        _inputForwarder.KeyEvent += OnKeyEvent;
        _inputForwarder.MouseMove += OnMouseMove;
        _inputForwarder.MouseButton += OnMouseButton;
        _inputForwarder.MouseWheel += OnMouseWheel;
        _inputForwarder.Enabled = true;
    }

    public void StopForwardingInput()
    {
        _demoStudentClientId = Guid.Empty;
        if (_inputForwarder != null) _inputForwarder.Enabled = false;
    }

    public void Disconnect(Guid clientId)
    {
        if (!_clients.TryRemove(clientId, out var client)) return;
        try { client.Close(); } catch { }
        _streams.TryRemove(clientId, out _);
        _locks.TryRemove(clientId, out _);
        try { ClientDisconnected?.Invoke(clientId); } catch { }
    }

    public void Dispose() => Stop();
}

public sealed class RemoteCommandRunner
{
    public static async Task<CommandResultPayload> RunAsync(string command, int timeoutSeconds)
    {
        var isCmd = !(command.TrimStart().StartsWith("powershell", StringComparison.OrdinalIgnoreCase) ||
                      command.TrimStart().StartsWith("pwsh", StringComparison.OrdinalIgnoreCase));
        var psi = new ProcessStartInfo
        {
            FileName = isCmd ? "cmd.exe" : "powershell.exe",
            Arguments = isCmd ? $"/c {command}" : $"-NoProfile -NonInteractive -Command \"{command.Replace("\"", "\\\"")}\"",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        using var process = new Process { StartInfo = psi };
        try
        {
            process.Start();
            var outputTask = process.StandardOutput.ReadToEndAsync();
            var errorTask = process.StandardError.ReadToEndAsync();
            var exited = process.WaitForExit(timeoutSeconds * 1000);
            if (!exited)
            {
                try { process.Kill(true); } catch { }
                return new CommandResultPayload(command, -1, "命令执行超时");
            }
            var output = await outputTask.ConfigureAwait(false) + await errorTask.ConfigureAwait(false);
            return new CommandResultPayload(command, process.ExitCode, output);
        }
        catch (Exception ex)
        {
            return new CommandResultPayload(command, -2, ex.Message);
        }
    }
}

public static class ScreenCaptureHelper
{
    public static Bitmap? CapturePrimaryScreen()
    {
        try
        {
            var bounds = System.Windows.Forms.Screen.PrimaryScreen?.Bounds ?? new System.Drawing.Rectangle(0, 0, 1024, 768);
            var bmp = new Bitmap(bounds.Width, bounds.Height, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
            using var g = Graphics.FromImage(bmp);
            g.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size, CopyPixelOperation.SourceCopy);
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    public static byte[]? CaptureJpeg(int quality = 60, int maxWidth = 0)
    {
        using var bmp = CapturePrimaryScreen();
        if (bmp == null) return null;
        return EncodeJpeg(bmp, quality, maxWidth);
    }

    public static byte[] EncodeJpeg(Bitmap bmp, int quality, int maxWidth = 0)
    {
        Bitmap? scaled = null;
        try
        {
            var target = bmp;
            if (maxWidth > 0 && bmp.Width > maxWidth)
            {
                var height = Math.Max(1, (int)Math.Round(bmp.Height * (double)maxWidth / bmp.Width));
                scaled = new Bitmap(maxWidth, height, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
                using var g = Graphics.FromImage(scaled);
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                g.CompositingQuality = System.Drawing.Drawing2D.CompositingQuality.HighQuality;
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.HighQuality;
                g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                g.DrawImage(bmp, 0, 0, maxWidth, height);
                target = scaled;
            }
            using var ms = new MemoryStream();
            var encoder = GetJpegEncoder();
            var parameters = new System.Drawing.Imaging.EncoderParameters(1);
            parameters.Param[0] = new System.Drawing.Imaging.EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)quality);
            target.Save(ms, encoder, parameters);
            return ms.ToArray();
        }
        finally
        {
            scaled?.Dispose();
        }
    }

    /// <summary>
    /// 快速差异签名：把屏幕缩成 32x18 灰度并量化，用于在编码前判断画面是否变化。
    /// 静态画面（PPT/板书）直接跳过 JPEG 编码，降低教师机 CPU 占用。
    /// </summary>
    public static byte[]? ComputeSignature(Bitmap bmp)
    {
        try
        {
            const int w = 32, h = 18;
            using var small = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(small))
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
                g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
                g.DrawImage(bmp, 0, 0, w, h);
            }
            var sig = new byte[w * h];
            for (var y = 0; y < h; y++)
            {
                for (var x = 0; x < w; x++)
                {
                    var c = small.GetPixel(x, y);
                    // 灰度并量化到 16 级，忽略极小的像素抖动
                    var gray = (c.R * 77 + c.G * 150 + c.B * 29) >> 8;
                    sig[y * w + x] = (byte)(gray >> 4);
                }
            }
            return sig;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>比较两个差异签名，返回不同格子数（0 表示画面基本未变）。</summary>
    public static int SignatureDistance(byte[] a, byte[] b)
    {
        if (a == null || b == null || a.Length != b.Length) return int.MaxValue;
        var diff = 0;
        for (var i = 0; i < a.Length; i++)
        {
            if (a[i] != b[i]) diff++;
        }
        return diff;
    }

    private static System.Drawing.Imaging.ImageCodecInfo GetJpegEncoder()
        => Array.Find(System.Drawing.Imaging.ImageCodecInfo.GetImageEncoders(), c => c.FormatID == System.Drawing.Imaging.ImageFormat.Jpeg.Guid)
           ?? throw new InvalidOperationException("找不到 JPEG 编码器");
}
