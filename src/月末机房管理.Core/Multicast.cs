using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace 月末机房管理.Core;

public static class MulticastConfig
{
    public const string DefaultGroup = "239.255.42.1";
    public const int DefaultPort = 45210;
    public const int ChunkSize = 1400;      // 小于以太网 MTU，避免 IP 分片
    public const int HeaderSize = 14;       // MJ(2) + seq(4) + index(2) + total(2) + length(4)
    private static readonly byte[] Magic = { (byte)'M', (byte)'J' };

    public static void WriteHeader(byte[] packet, uint seq, int index, int total, int frameLength)
    {
        packet[0] = Magic[0];
        packet[1] = Magic[1];
        packet[2] = (byte)(seq >> 24);
        packet[3] = (byte)(seq >> 16);
        packet[4] = (byte)(seq >> 8);
        packet[5] = (byte)seq;
        packet[6] = (byte)(index >> 8);
        packet[7] = (byte)index;
        packet[8] = (byte)(total >> 8);
        packet[9] = (byte)total;
        packet[10] = (byte)(frameLength >> 24);
        packet[11] = (byte)(frameLength >> 16);
        packet[12] = (byte)(frameLength >> 8);
        packet[13] = (byte)frameLength;
    }

    public static bool TryParseHeader(byte[] packet, int length, out uint seq, out int index, out int total, out int frameLength)
    {
        seq = 0; index = 0; total = 0; frameLength = 0;
        if (length < HeaderSize || packet[0] != Magic[0] || packet[1] != Magic[1]) return false;
        seq = ((uint)packet[2] << 24) | ((uint)packet[3] << 16) | ((uint)packet[4] << 8) | packet[5];
        index = (packet[6] << 8) | packet[7];
        total = (packet[8] << 8) | packet[9];
        frameLength = (packet[10] << 24) | (packet[11] << 16) | (packet[12] << 8) | packet[13];
        return total > 0 && total <= 1024 && frameLength > 0 && frameLength <= Protocol.MaxFrameSize;
    }
}

/// <summary>
/// UDP 组播广播发送器：教师机只编码并发送一份画面流，由交换机复制给所有加入组播组的学生机。
/// 帧被拆成小于 MTU 的 UDP 包，学生端按帧号重组；丢包时整帧丢弃，不重传，避免延迟累积。
/// </summary>
public sealed class MulticastFrameSender : IDisposable
{
    private readonly UdpClient _udp;
    private readonly IPEndPoint _target;
    private uint _frameSeq;
    private bool _disposed;

    public string Group { get; }
    public int Port { get; }
    public long FramesSent { get; private set; }
    public long BytesSent { get; private set; }
    public long DatagramsSent { get; private set; }

    public MulticastFrameSender(string group = MulticastConfig.DefaultGroup, int port = MulticastConfig.DefaultPort)
    {
        Group = group;
        Port = port;
        _target = new IPEndPoint(IPAddress.Parse(group), port);
        _udp = new UdpClient(AddressFamily.InterNetwork);
        _udp.Ttl = 1; // 仅本子网，避免画面流扩散到校园网其他网段
        _udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
    }

    public void SendFrame(byte[] jpeg)
    {
        if (_disposed || jpeg == null || jpeg.Length == 0) return;
        var seq = ++_frameSeq;
        var total = (jpeg.Length + MulticastConfig.ChunkSize - 1) / MulticastConfig.ChunkSize;
        for (var i = 0; i < total; i++)
        {
            var offset = i * MulticastConfig.ChunkSize;
            var len = Math.Min(MulticastConfig.ChunkSize, jpeg.Length - offset);
            var packet = new byte[MulticastConfig.HeaderSize + len];
            MulticastConfig.WriteHeader(packet, seq, i, total, jpeg.Length);
            Buffer.BlockCopy(jpeg, offset, packet, MulticastConfig.HeaderSize, len);
            try
            {
                _udp.Send(packet, packet.Length, _target);
                DatagramsSent++;
            }
            catch
            {
                // 单次发送失败忽略，下一帧继续
            }
            // 帧较大时（约 200+ 个包）在包间让出时间片，避免发送缓冲区溢出导致整帧丢失
            if ((i & 31) == 31) Thread.Yield();
        }
        FramesSent++;
        BytesSent += jpeg.Length;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _udp.Close(); } catch { }
    }
}

/// <summary>UDP 组播广播接收器：加入组播组、按帧号重组完整 JPEG 帧。</summary>
public sealed class MulticastFrameReceiver : IDisposable
{
    private UdpClient? _udp;
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private readonly ConcurrentDictionary<uint, FrameBuffer> _frames = new();
    private bool _disposed;

    public event Action<byte[]>? FrameReceived;
    public long FramesReceived { get; private set; }
    public long DatagramsReceived { get; private set; }

    public bool Start(string group = MulticastConfig.DefaultGroup, int port = MulticastConfig.DefaultPort)
    {
        try
        {
            Stop();
            _cts = new CancellationTokenSource();
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            socket.Bind(new IPEndPoint(IPAddress.Any, port));
            socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastLoopback, true);
            // 放大接收缓冲区：一帧约 200+ 个 UDP 包突发到达，默认 64KB 缓冲容易丢包导致整帧重组失败
            try { socket.ReceiveBufferSize = 1024 * 1024; } catch { }
            _udp = new UdpClient { Client = socket };
            _udp.JoinMulticastGroup(IPAddress.Parse(group));
            _loop = Task.Run(() => ReceiveLoopAsync(_cts.Token));
            return true;
        }
        catch
        {
            Stop();
            return false;
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _udp != null)
        {
            try
            {
                var result = await _udp.ReceiveAsync(ct).ConfigureAwait(false);
                var buf = result.Buffer;
                DatagramsReceived++;
                if (!MulticastConfig.TryParseHeader(buf, buf.Length, out var seq, out var index, out var total, out var frameLength))
                    continue;
                var payloadLen = buf.Length - MulticastConfig.HeaderSize;
                if (index >= total || payloadLen <= 0) continue;

                var frame = _frames.GetOrAdd(seq, _ => new FrameBuffer(total, frameLength, DateTime.UtcNow));
                if (frame.Total != total || frame.Length != frameLength) continue;
                frame.SetChunk(index, buf, MulticastConfig.HeaderSize, payloadLen);
                if (frame.IsComplete)
                {
                    _frames.TryRemove(seq, out _);
                    // 丢弃过期帧，避免乱序旧帧覆盖新画面
                    foreach (var old in _frames.Where(kv => (DateTime.UtcNow - kv.Value.CreatedAt).TotalSeconds > 2))
                        _frames.TryRemove(old.Key, out _);
                    var data = frame.ToArray();
                    if (data != null)
                    {
                        FramesReceived++;
                        try { FrameReceived?.Invoke(data); } catch { }
                    }
                }
                else if ((DateTime.UtcNow - frame.CreatedAt).TotalSeconds > 2)
                {
                    // 过期仍未收齐（丢包）的帧直接丢弃
                    _frames.TryRemove(seq, out _);
                }
            }
            catch (OperationCanceledException) { break; }
            catch { if (ct.IsCancellationRequested) break; }
        }
    }

    public void Stop()
    {
        try { _cts?.Cancel(); } catch { }
        try { _loop?.Wait(TimeSpan.FromMilliseconds(500)); } catch { }
        try { _udp?.Close(); } catch { }
        _udp = null;
        _cts = null;
        _loop = null;
        _frames.Clear();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }

    private sealed class FrameBuffer
    {
        private readonly byte[][] _chunks;
        private readonly int[] _lengths;
        private int _received;

        public int Total { get; }
        public int Length { get; }
        public DateTime CreatedAt { get; }
        public bool IsComplete => Volatile.Read(ref _received) == Total;

        public FrameBuffer(int total, int length, DateTime createdAt)
        {
            Total = total;
            Length = length;
            CreatedAt = createdAt;
            _chunks = new byte[total][];
            _lengths = new int[total];
        }

        public void SetChunk(int index, byte[] packet, int offset, int len)
        {
            if (_chunks[index] != null) return;
            var chunk = new byte[len];
            Buffer.BlockCopy(packet, offset, chunk, 0, len);
            _chunks[index] = chunk;
            _lengths[index] = len;
            Interlocked.Increment(ref _received);
        }

        public byte[]? ToArray()
        {
            if (!IsComplete) return null;
            var result = new byte[Length];
            var pos = 0;
            for (var i = 0; i < Total; i++)
            {
                if (_chunks[i] == null || pos + _lengths[i] > Length) return null;
                Buffer.BlockCopy(_chunks[i], 0, result, pos, _lengths[i]);
                pos += _lengths[i];
            }
            return pos == Length ? result : null;
        }
    }
}
