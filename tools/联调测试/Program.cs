using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using 月末机房管理.Core;

namespace 联调测试;

/// <summary>
/// 协议层联调测试（无界面）：验证 Core 中教师端 TeacherClient 与学生端 RpcClient 的完整消息收发，
/// 以及 UDP 局域网发现、二进制帧传输、断开检测。
/// </summary>
internal static class Program
{
    private static int _passed;
    private static int _failed;

    private static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        try
        {
            RunAsync().GetAwaiter().GetResult();
            if (args.Length == 0 || args[0] != "--protocol-only")
            {
                RunEndToEnd().GetAwaiter().GetResult();
                RunHighFreqTests().GetAwaiter().GetResult();
                RunFeatureTests().GetAwaiter().GetResult();
                RunPinTests().GetAwaiter().GetResult();
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine("测试异常: " + ex);
            _failed++;
        }
        Console.WriteLine($"\n===== 测试结果：通过 {_passed} 项，失败 {_failed} 项 =====");
        return _failed == 0 ? 0 : 1;
    }

    private static void Check(bool condition, string name)
    {
        if (condition) { _passed++; Console.WriteLine($"  [通过] {name}"); }
        else { _failed++; Console.WriteLine($"  [失败] {name}"); }
    }

    private static async Task<bool> WaitFor(Func<bool> condition, int timeoutMs)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            try { if (condition()) return true; } catch { }
            await Task.Delay(50);
        }
        try { return condition(); } catch { return false; }
    }

    private static async Task RunAsync()
    {
        Console.WriteLine("[1] 协议层测试（TeacherClient ↔ RpcClient）");
        var port = 46200;
        var discoveryPort = 46201;
        var server = new TeacherClient();
        var received = new ConcurrentQueue<(Guid ClientId, MessageEnvelope Envelope)>();
        var disconnected = new ManualResetEventSlim();
        var clientIdHolder = new Holder();
        server.MessageReceived += (id, env) =>
        {
            clientIdHolder.Value = id;
            received.Enqueue((id, env));
        };
        server.ClientDisconnected += _ => disconnected.Set();
        server.Start(port, discoveryPort);

        // UDP 发现
        var found = await Discovery.FindTeacherAsync(discoveryPort, TimeSpan.FromSeconds(2));
        Check(found != null && found.Value.Port == port, $"UDP 广播发现教师端成功（地址 {found?.Address}）");

        // 学生连接
        await using var client = new RpcClient();
        var clientReceived = new ConcurrentQueue<MessageEnvelope>();
        client.MessageReceived += env => clientReceived.Enqueue(env);
        await client.ConnectAsync("127.0.0.1", port);
        var info = new StudentInfo
        {
            StudentId = "stu-001", StudentName = "张三", MachineName = "PC-01", Ip = "127.0.0.1", Online = true,
        };
        await client.SendAsync(MessageType.HelloStudent, info);
        Check(await WaitFor(() => received.Any(r => r.Envelope.Type == MessageType.HelloStudent), 3000), "学生 HelloStudent 消息到达教师端");
        var clientId = clientIdHolder.Value;
        Check(clientId != Guid.Empty, "教师端为连接分配了 ClientId");

        // 教师 -> 学生：消息
        await server.SendAsync(clientId, MessageType.Message, new MessagePayload("你好，同学"));
        Check(await WaitFor(() => clientReceived.Any(e => e.Type == MessageType.Message), 3000), "教师发送 Message，学生端收到");
        var msgEnv = clientReceived.FirstOrDefault(e => e.Type == MessageType.Message);
        Check(JsonHelper.FromPayload<MessagePayload>(msgEnv?.Payload)?.Text == "你好，同学", "消息负载正确反序列化");

        // 学生 -> 教师：举手
        await client.SendAsync(MessageType.HandRaise, new HandRaisePayload("stu-001", "老师我有问题"));
        Check(await WaitFor(() => received.Any(r => r.Envelope.Type == MessageType.HandRaise), 3000), "学生举手消息到达教师端");

        // 二进制帧
        var binary = new byte[64 * 1024];
        new Random(1).NextBytes(binary);
        await server.SendAsync(clientId, MessageType.BroadcastFrame, new BroadcastFramePayload("s1", 1280, 720), binary);
        Check(await WaitFor(() => clientReceived.Any(e => e.Type == MessageType.BroadcastFrame), 3000), "教师发送二进制屏幕帧，学生端收到");
        var frameEnv = clientReceived.FirstOrDefault(e => e.Type == MessageType.BroadcastFrame);
        Check(frameEnv?.Binary != null && frameEnv.Binary.Length == binary.Length && frameEnv.Binary.SequenceEqual(binary), "二进制帧内容完整一致（64KB）");

        // 多帧连续发送（模拟广播）
        for (var i = 0; i < 5; i++)
            await server.SendAsync(clientId, MessageType.BroadcastFrame, new BroadcastFramePayload("s1", 1280, 720), binary);
        Check(await WaitFor(() => clientReceived.Count(e => e.Type == MessageType.BroadcastFrame) >= 6, 3000), "连续发送 5 帧屏幕数据全部到达");

        // ===== 新功能协议：批注 / 弹幕 / 考试告警 / 严格模式 =====
        var annotation = new AnnotationPayload("draw", "#EF4444", 0.01, new[] { 0.1, 0.2, 0.5, 0.6 });
        await server.SendAsync(clientId, MessageType.AnnotationStroke, annotation);
        Check(await WaitFor(() => clientReceived.Any(e => e.Type == MessageType.AnnotationStroke), 3000), "教师发送批注笔迹 AnnotationStroke，学生端收到");
        var annEnv = clientReceived.LastOrDefault(e => e.Type == MessageType.AnnotationStroke);
        var annBack = JsonHelper.FromPayload<AnnotationPayload>(annEnv?.Payload);
        Check(annBack != null && annBack.Action == "draw" && annBack.Points is { Length: 4 } && Math.Abs(annBack.Points[2] - 0.5) < 1e-6, "批注笔迹负载（归一化坐标）正确反序列化");

        await client.SendAsync(MessageType.DanmakuSend, new DanmakuPayload("stu-001", "张三", "老师讲慢一点", true, DateTime.Now));
        Check(await WaitFor(() => received.Any(r => r.Envelope.Type == MessageType.DanmakuSend), 3000), "学生弹幕消息到达教师端");
        var dm = JsonHelper.FromPayload<DanmakuPayload>(received.FirstOrDefault(r => r.Envelope.Type == MessageType.DanmakuSend).Envelope?.Payload);
        Check(dm != null && dm.Text == "老师讲慢一点" && dm.Anonymous && dm.StudentName == "张三", "弹幕负载（匿名）正确反序列化");

        await client.SendAsync(MessageType.ExamAlert, new ExamAlertPayload("stu-001", "张三", "exam-1", "浏览器", "打开了浏览器（chrome.exe）", DateTime.Now));
        Check(await WaitFor(() => received.Any(r => r.Envelope.Type == MessageType.ExamAlert), 3000), "学生考试告警到达教师端");
        var alert = JsonHelper.FromPayload<ExamAlertPayload>(received.FirstOrDefault(r => r.Envelope.Type == MessageType.ExamAlert).Envelope?.Payload);
        Check(alert != null && alert.Kind == "浏览器" && alert.StudentId == "stu-001" && alert.Detail.Contains("chrome"), "考试告警负载正确反序列化");

        await server.SendAsync(clientId, MessageType.GuardPolicy, new GuardPolicyPayload(true));
        Check(await WaitFor(() => clientReceived.Any(e => e.Type == MessageType.GuardPolicy), 3000), "教师下发严格模式策略 GuardPolicy，学生端收到");
        var gp = JsonHelper.FromPayload<GuardPolicyPayload>(clientReceived.LastOrDefault(e => e.Type == MessageType.GuardPolicy)?.Payload);
        Check(gp?.Enabled == true, "严格模式策略负载正确反序列化");

        // ===== 机房高频功能协议：音量 / 快照 / 组播 =====
        await server.SendAsync(clientId, MessageType.AudioVolume, new AudioVolumePayload(true, 0));
        Check(await WaitFor(() => clientReceived.Any(e => e.Type == MessageType.AudioVolume), 3000), "教师发送静音指令 AudioVolume，学生端收到");
        var av = JsonHelper.FromPayload<AudioVolumePayload>(clientReceived.LastOrDefault(e => e.Type == MessageType.AudioVolume)?.Payload);
        Check(av != null && av.Mute && av.VolumePercent == 0, "静音负载正确反序列化");

        await server.SendAsync(clientId, MessageType.AudioVolume, new AudioVolumePayload(false, 35));
        Check(await WaitFor(() => clientReceived.Count(e => e.Type == MessageType.AudioVolume) >= 2, 3000), "教师发送音量设置 AudioVolume 到达");
        var av2 = JsonHelper.FromPayload<AudioVolumePayload>(clientReceived.LastOrDefault(e => e.Type == MessageType.AudioVolume)?.Payload);
        Check(av2 != null && !av2.Mute && av2.VolumePercent == 35, "音量负载正确反序列化（解除静音 + 35%）");

        await server.SendAsync(clientId, MessageType.SnapshotRequest, new SnapshotRequestPayload("req-1", "stu-001", "张三", "PC-01"));
        Check(await WaitFor(() => clientReceived.Any(e => e.Type == MessageType.SnapshotRequest), 3000), "教师发送快照请求 SnapshotRequest，学生端收到");
        var sr = JsonHelper.FromPayload<SnapshotRequestPayload>(clientReceived.LastOrDefault(e => e.Type == MessageType.SnapshotRequest)?.Payload);
        Check(sr != null && sr.RequestId == "req-1" && sr.StudentId == "stu-001" && sr.StudentName == "张三" && sr.MachineName == "PC-01", "快照请求负载正确反序列化");

        var snapJpeg = new byte[8192];
        new Random(2).NextBytes(snapJpeg);
        await client.SendAsync(MessageType.SnapshotResult,
            new SnapshotResultPayload("req-1", "stu-001", "张三", "PC-01", "张三_PC-01.jpg"), snapJpeg);
        Check(await WaitFor(() => received.Any(r => r.Envelope.Type == MessageType.SnapshotResult), 3000), "学生回传快照 SnapshotResult 到达教师端");
        var srEnv = received.LastOrDefault(r => r.Envelope.Type == MessageType.SnapshotResult).Envelope;
        var srBack = JsonHelper.FromPayload<SnapshotResultPayload>(srEnv?.Payload);
        Check(srBack != null && srBack.RequestId == "req-1" && srBack.FileName == "张三_PC-01.jpg" && srEnv?.Binary != null && srEnv.Binary.Length == snapJpeg.Length && srEnv.Binary.SequenceEqual(snapJpeg), "快照回传负载与 JPEG 二进制完整一致");

        await server.SendAsync(clientId, MessageType.BroadcastStart, new BroadcastStartPayload("s-multi", 1920, 1080, true, "239.255.42.1", 45210));
        Check(await WaitFor(() => clientReceived.Any(e => e.Type == MessageType.BroadcastStart), 3000), "教师发送带组播参数的 BroadcastStart，学生端收到");
        var bs = JsonHelper.FromPayload<BroadcastStartPayload>(clientReceived.LastOrDefault(e => e.Type == MessageType.BroadcastStart)?.Payload);
        Check(bs != null && bs.UseMulticast && bs.MulticastGroup == "239.255.42.1" && bs.MulticastPort == 45210 && bs.SessionId == "s-multi", "组播广播参数（组地址/端口/会话）正确反序列化");

        // ===== UDP 组播收发 =====
        Console.WriteLine("\n[1.5] UDP 组播广播通道（MulticastFrameSender ↔ MulticastFrameReceiver）");
        const string mGroup = "239.255.42.77";
        const int mPort = 46210;
        using var mReceiver = new MulticastFrameReceiver();
        var mFrames = new ConcurrentQueue<byte[]>();
        mReceiver.FrameReceived += f => mFrames.Enqueue(f);
        Check(mReceiver.Start(mGroup, mPort), $"组播接收端加入组播组 {mGroup}:{mPort}");
        using var mSender = new MulticastFrameSender(mGroup, mPort);
        Check(mSender.Group == mGroup && mSender.Port == mPort, "组播发送端配置正确（组地址 / 端口）");

        var small = new byte[3000];
        new Random(3).NextBytes(small);
        mSender.SendFrame(small);
        Check(await WaitFor(() => mFrames.Count >= 1, 3000), "组播发送 3KB 小帧，接收端重组成功");
        Check(mFrames.TryPeek(out var gotSmall) && gotSmall.SequenceEqual(small), "组播小帧内容与发送完全一致");

        // 大帧：模拟 1920px q90 JPEG（约 180KB，130 个 UDP 包），验证分片重组与丢包整帧丢弃
        var large = new byte[180 * 1024];
        new Random(4).NextBytes(large);
        var beforeLarge = mFrames.Count;
        mSender.SendFrame(large);
        Check(await WaitFor(() => mFrames.Count > beforeLarge, 4000), "组播发送 180KB 大帧（约 130 个分片），接收端重组成功");
        var gotLarge = mFrames.LastOrDefault();
        Check(gotLarge != null && gotLarge.Length == large.Length && gotLarge.SequenceEqual(large), "组播大帧分片重组后内容逐字节一致");
        Check(mSender.FramesSent >= 2 && mSender.DatagramsSent > 100, $"组播发送统计正确（{mSender.FramesSent} 帧 / {mSender.DatagramsSent} 个数据报）");
        Check(mReceiver.FramesReceived >= 2 && mReceiver.DatagramsReceived > 100, $"组播接收统计正确（{mReceiver.FramesReceived} 帧 / {mReceiver.DatagramsReceived} 个数据报）");

        // 连续多帧：模拟广播循环
        var sentFrames = new List<byte[]>();
        for (var i = 0; i < 5; i++)
        {
            var f = new byte[20000 + i * 777];
            new Random(10 + i).NextBytes(f);
            sentFrames.Add(f);
            mSender.SendFrame(f);
        }
        Check(await WaitFor(() => mReceiver.FramesReceived >= 7, 4000), "组播连续发送 5 帧全部重组成功");
        mSender.Dispose();
        Check(mSender.FramesSent == 7, "组播帧序号连续递增（7 帧）");

        // 帧头协议解析
        var pkt = new byte[MulticastConfig.HeaderSize + 10];
        MulticastConfig.WriteHeader(pkt, 0x01020304, 5, 9, 123456);
        var headerOk = MulticastConfig.TryParseHeader(pkt, pkt.Length, out var hSeq, out var hIndex, out var hTotal, out var hLen);
        Check(headerOk && hSeq == 0x01020304 && hIndex == 5 && hTotal == 9 && hLen == 123456, "组播帧头（seq / index / total / frameLength）写入与解析一致");
        var bad = new byte[MulticastConfig.HeaderSize];
        bad[0] = (byte)'X';
        Check(!MulticastConfig.TryParseHeader(bad, bad.Length, out _, out _, out _, out _), "非法魔数的组播包被丢弃");

        // ===== 画面变化检测签名 =====
        Console.WriteLine("\n[1.6] 广播变化检测（32×18 灰度签名）");
        using (var bmpA = new System.Drawing.Bitmap(320, 180))
        using (var bmpB = new System.Drawing.Bitmap(320, 180))
        using (var bmpC = new System.Drawing.Bitmap(320, 180))
        using (var gA = System.Drawing.Graphics.FromImage(bmpA))
        using (var gB = System.Drawing.Graphics.FromImage(bmpB))
        using (var gC = System.Drawing.Graphics.FromImage(bmpC))
        {
            gA.Clear(System.Drawing.Color.FromArgb(30, 30, 30));
            gB.Clear(System.Drawing.Color.FromArgb(30, 30, 30));
            gC.Clear(System.Drawing.Color.FromArgb(30, 30, 30));
            gC.FillRectangle(System.Drawing.Brushes.White, 0, 0, 160, 180);
            var sigA = ScreenCaptureHelper.ComputeSignature(bmpA);
            var sigB = ScreenCaptureHelper.ComputeSignature(bmpB);
            var sigC = ScreenCaptureHelper.ComputeSignature(bmpC);
            Check(sigA != null && sigA.Length == 32 * 18, "画面签名长度正确（32×18 = 576 格）");
            Check(sigA != null && sigB != null && ScreenCaptureHelper.SignatureDistance(sigA, sigB) == 0, "相同画面签名差异为 0（跳过 JPEG 编码）");
            Check(sigA != null && sigC != null && ScreenCaptureHelper.SignatureDistance(sigA, sigC) >= 2, "半屏变化时签名差异超过阈值（触发编码发送）");
        }

        // 断开
        await client.DisposeAsync();
        Check(disconnected.Wait(3000), "学生断开后教师端触发 ClientDisconnected");
        server.Stop();
    }

    private static async Task RunEndToEnd()
    {
        Console.WriteLine("\n[2] 端到端测试（真实教师端 EXE + 真实学生端 EXE）");
        var root = FindWorkspaceRoot();
        var teacherExe = Path.Combine(root, "src", "月末机房管理.Teacher", "bin", "Debug", "net8.0-windows", "月末机房管理-教师端.exe");
        var studentExe = Path.Combine(root, "src", "月末机房管理.Student", "bin", "Debug", "net8.0-windows", "月末机房管理-学生端.exe");
        var studentDir = Path.GetDirectoryName(studentExe)!;
        Check(File.Exists(teacherExe), "找到教师端可执行文件");
        Check(File.Exists(studentExe), "找到学生端可执行文件");
        if (!File.Exists(teacherExe) || !File.Exists(studentExe)) return;

        var configPath = Path.Combine(studentDir, "student-config.json");
        var oldConfig = File.Exists(configPath) ? File.ReadAllText(configPath) : null;
        var receiveDir = Path.Combine(Path.GetTempPath(), "moji-e2e-receive-" + Guid.NewGuid().ToString("N")[..6]);
        var studentConfig = new
        {
            StudentName = "联调学生",
            TeacherIp = "",
            Port = Protocol.DefaultPort,
            DiscoveryPort = Protocol.DefaultPort + 1,
            ReceiveDirectory = receiveDir,
            AutoConnect = true,
        };
        File.WriteAllText(configPath, JsonSerializer.Serialize(studentConfig, Protocol.JsonOptions));

        Process? teacherProcess = null;
        Process? studentProcess = null;
        var probe = new TeacherClient();
        var probePort = Protocol.DefaultPort + 100;
        var probeDisco = Protocol.DefaultPort + 101;
        probe.Start(probePort, probeDisco);
        var helloReceived = new ManualResetEventSlim();
        var messages = new ConcurrentQueue<(Guid Id, MessageEnvelope Env)>();
        Guid probeClientId = Guid.Empty;
        probe.MessageReceived += (id, env) =>
        {
            messages.Enqueue((id, env));
            if (env.Type == MessageType.HelloStudent) { probeClientId = id; helloReceived.Set(); }
        };

        try
        {
            teacherProcess = Process.Start(new ProcessStartInfo(teacherExe) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(teacherExe)! });
            Check(teacherProcess != null, "教师端 EXE 启动");
            var listening = await WaitFor(() => CanConnect(Protocol.DefaultPort), 8000);
            Check(listening, $"教师端开始监听 TCP {Protocol.DefaultPort}");
            if (!listening) return;

            studentProcess = Process.Start(new ProcessStartInfo(studentExe) { UseShellExecute = false, WorkingDirectory = studentDir });
            Check(studentProcess != null, "学生端 EXE 启动");

            // 等待学生端通过 UDP 自动发现教师端（发现成功后会把 TeacherIp 写回配置）
            var discovered = await WaitFor(() =>
            {
                if (!File.Exists(configPath)) return false;
                var text = File.ReadAllText(configPath);
                return text.Contains("\"TeacherIp\":\"1") || text.Contains("\"TeacherIp\": \"1");
            }, 12000);
            Check(discovered, "学生端通过 UDP 广播自动发现教师端并写入配置");
            try { if (File.Exists(configPath)) Console.WriteLine("        student-config.json = " + File.ReadAllText(configPath).Replace("\r\n", " ")); } catch { }

            await Task.Delay(1500);
            Check(studentProcess != null && !studentProcess.HasExited, "学生端运行中未崩溃");
            Check(teacherProcess != null && !teacherProcess.HasExited, "教师端运行中未崩溃");
            var errorLog = Path.Combine(studentDir, "student-error.log");
            Check(!File.Exists(errorLog), "学生端没有产生错误日志");
        }
        finally
        {
            probe.Stop();
            try { if (studentProcess != null && !studentProcess.HasExited) studentProcess.Kill(true); } catch { }
            try { if (teacherProcess != null && !teacherProcess.HasExited) teacherProcess.Kill(true); } catch { }
            // 等被结束的 EXE 真正退出（Kill 只是发信号，不等退出时 45200 仍可能被占用，紧接着的 [2.5] 会撞 10048）
            try { teacherProcess?.WaitForExit(5000); } catch { }
            try { studentProcess?.WaitForExit(5000); } catch { }
            // 学生端守护进程（若有）可能还在，兜底清掉同名的残留实例
            foreach (var name in new[] { "月末机房管理-教师端", "月末机房管理-学生端" })
            {
                foreach (var p in Process.GetProcessesByName(name))
                {
                    try { p.Kill(); p.WaitForExit(3000); } catch { }
                }
            }
            // 再等端口真正可绑定（最多 5 秒）
            var freed = await WaitFor(() =>
            {
                try
                {
                    var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Any, Protocol.DefaultPort);
                    l.Start();
                    l.Stop();
                    return true;
                }
                catch { return false; }
            }, 5000);
            if (!freed) Console.WriteLine("        警告：TCP 45200 在端到端测试清理后仍未释放");
            if (oldConfig != null) File.WriteAllText(configPath, oldConfig); else if (File.Exists(configPath)) File.Delete(configPath);
            try { if (Directory.Exists(receiveDir)) Directory.Delete(receiveDir, true); } catch { }
        }
    }

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(5) };

    /// <summary>带自定义请求头的 HTTP 请求，返回 (状态码, 响应体)。</summary>
    private static async Task<(int Status, string Body)> HttpSendAsync(HttpMethod method, string url, string? json = null, string? token = null)
    {
        try
        {
            using var req = new HttpRequestMessage(method, url);
            if (json != null) req.Content = new StringContent(json, Encoding.UTF8, "application/json");
            if (!string.IsNullOrEmpty(token)) req.Headers.TryAddWithoutValidation("X-Auth-Token", token);
            using var resp = await Http.SendAsync(req).ConfigureAwait(false);
            return ((int)resp.StatusCode, await resp.Content.ReadAsStringAsync().ConfigureAwait(false));
        }
        catch (Exception ex) { return (0, "ERR:" + ex.Message); }
    }

    private static string JsonField(string json, string name)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            // 协议 JSON 使用 PascalCase（如 pinRequired -> PinRequired），这里按忽略大小写匹配
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    if (prop.Value.ValueKind == JsonValueKind.String) return prop.Value.GetString() ?? "";
                    if (prop.Value.ValueKind == JsonValueKind.True) return "true";
                    if (prop.Value.ValueKind == JsonValueKind.False) return "false";
                    return prop.Value.ToString();
                }
            }
        }
        catch { }
        return "";
    }

    /// <summary>
    /// 手机遥控 PIN 口令测试：直接启动教师端内嵌 Web 服务（独立端口 46202），验证
    /// 无口令放行 / 开启口令后未授权 401 / 错误口令 401 / 正确口令签发令牌 / 令牌可调用控制接口 /
    /// 退出登录后令牌失效 / 连续输错锁定 429 / 修改口令后旧令牌全部失效。
    /// </summary>
    private static async Task RunPinTests()
    {
        Console.WriteLine("\n[4] 手机遥控 PIN 口令（真实 MobileWebServer，端口 46202）");
        const int port = 46202;
        var server = new 月末机房管理.Teacher.TeacherServer();
        var web = new 月末机房管理.Teacher.MobileWebServer(server);
        var baseUrl = $"http://127.0.0.1:{port}";
        try
        {
            server.Start(port - 2, port - 1);
            Check(web.Start(port), $"手机遥控 Web 服务启动（端口 {port}）");
            Check(!web.PinEnabled, "默认未启用口令（PinEnabled=false）");

            // ---- 未启用口令：直接放行 ----
            var (st, body) = await HttpSendAsync(HttpMethod.Post, baseUrl + "/api/login", "{\"pin\":\"\"}");
            Check(st == 200 && JsonField(body, "pinRequired") == "false" && JsonField(body, "token").Length > 0,
                "未启用口令时 /api/login 直接签发令牌（pinRequired=false）");
            var freeToken = JsonField(body, "token");
            (st, body) = await HttpSendAsync(HttpMethod.Post, baseUrl + "/api/strict", "{\"on\":false}", freeToken);
            Check(st == 200 && body.Contains("\"ok\":true"), "未启用口令时携带令牌调用控制接口成功");
            (st, body) = await HttpSendAsync(HttpMethod.Post, baseUrl + "/api/strict", "{\"on\":false}");
            Check(st == 200, "未启用口令时甚至不带令牌也能调用控制接口（保持向后兼容）");

            // ---- 启用口令 ----
            web.Pin = "2580";
            Check(web.PinEnabled && web.Pin == "2580", "设置 4 位口令后 PinEnabled=true");
            var (s0, b0) = await HttpSendAsync(HttpMethod.Post, baseUrl + "/api/strict", "{\"on\":false}", freeToken);
            Check(s0 == 401 && b0.Contains("unauthorized"), "启用口令后旧令牌立即失效（401 unauthorized）");
            var (s1, b1) = await HttpSendAsync(HttpMethod.Post, baseUrl + "/api/strict", "{\"on\":false}");
            Check(s1 == 401, "启用口令后不带令牌调用控制接口被拒绝（401）");
            var (s2, b2) = await HttpSendAsync(HttpMethod.Post, baseUrl + "/api/message", "{\"text\":\"x\"}");
            Check(s2 == 401, "发消息接口同样受口令保护（401）");
            var (s3, b3) = await HttpSendAsync(HttpMethod.Post, baseUrl + "/api/broadcast", "{\"on\":false}");
            Check(s3 == 401, "广播开关接口同样受口令保护（401）");

            // 状态接口仍然可读，便于页面判断是否需要登录
            var (s4, b4) = await HttpGetWithStatus(baseUrl + "/api/status");
            Check(s4 == 200 && b4.Contains("\"pinRequired\":true"), "/api/status 无需令牌但会告知页面 pinRequired=true");

            // 错误口令
            var (s5, b5) = await HttpSendAsync(HttpMethod.Post, baseUrl + "/api/login", "{\"pin\":\"0000\"}");
            Check(s5 == 401 && b5.Contains("wrong_pin"), "错误口令返回 401 wrong_pin");
            var (s6, b6) = await HttpSendAsync(HttpMethod.Post, baseUrl + "/api/login", "{\"pin\":\"258\"}");
            Check(s6 == 401, "口令位数不足同样被拒绝");

            // 正确口令
            var (s7, b7) = await HttpSendAsync(HttpMethod.Post, baseUrl + "/api/login", "{\"pin\":\"2580\"}");
            Check(s7 == 200 && JsonField(b7, "pinRequired") == "true" && JsonField(b7, "token").Length > 0,
                "正确口令登录成功并签发令牌（pinRequired=true）");
            var token = JsonField(b7, "token");
            var (s8, b8) = await HttpSendAsync(HttpMethod.Post, baseUrl + "/api/strict", "{\"on\":false}", token);
            Check(s8 == 200 && b8.Contains("\"ok\":true"), "携带令牌调用控制接口成功（200 ok）");
            var (s9, b9) = await HttpSendAsync(HttpMethod.Post, baseUrl + "/api/lock", "{\"locked\":false}", token);
            Check(s9 == 200, "携带令牌调用锁屏接口成功");

            // 错误令牌
            var (s10, b10) = await HttpSendAsync(HttpMethod.Post, baseUrl + "/api/strict", "{\"on\":false}", "deadbeef");
            Check(s10 == 401, "伪造令牌被拒绝（401）");

            // 退出登录
            var (s11, b11) = await HttpSendAsync(HttpMethod.Post, baseUrl + "/api/logout", "{}", token);
            Check(s11 == 200, "退出登录成功");
            var (s12, b12) = await HttpSendAsync(HttpMethod.Post, baseUrl + "/api/strict", "{\"on\":false}", token);
            Check(s12 == 401, "退出登录后令牌立即失效（401）");

            // 页面内容：含登录遮罩与令牌头
            var page = await HttpGet(baseUrl + "/");
            Check(page.Contains("id=\"loginMask\"") && page.Contains("doLogin") && page.Contains("X-Auth-Token") && page.Contains("/api/login"),
                "手机页面包含口令登录遮罩、登录脚本与 X-Auth-Token 请求头");
            Check(!page.Contains("🏫") && !page.Contains("🙋") && !page.Contains("💻"), "手机页面已去除装饰性 emoji");

            // ---- 连续输错锁定 ----
            web.Pin = "1357";
            var wrongStatus = new List<int>();
            for (var i = 0; i < 7; i++)
            {
                var (sw, _) = await HttpSendAsync(HttpMethod.Post, baseUrl + "/api/login", "{\"pin\":\"9999\"}");
                wrongStatus.Add(sw);
            }
            Check(wrongStatus.All(x => x == 401), "前 7 次输错均返回 401（尚未锁定）");
            var (sLock, bLock) = await HttpSendAsync(HttpMethod.Post, baseUrl + "/api/login", "{\"pin\":\"9999\"}");
            Check(sLock == 429 && bLock.Contains("too_many_attempts"), "第 8 次输错触发锁定（429 too_many_attempts）");
            var (sLocked, bLocked) = await HttpSendAsync(HttpMethod.Post, baseUrl + "/api/login", "{\"pin\":\"1357\"}");
            Check(sLocked == 429, "锁定期间即使输入正确口令也被拒绝（429）");
            // 改口令会同时解除锁定并清空失败计数
            web.Pin = "2468";
            var (sAfter, bAfter) = await HttpSendAsync(HttpMethod.Post, baseUrl + "/api/login", "{\"pin\":\"2468\"}");
            Check(sAfter == 200 && JsonField(bAfter, "token").Length > 0, "更换口令后解除锁定，新口令可正常登录");

            // ---- 修改口令使旧令牌失效 ----
            var token2 = JsonField(bAfter, "token");
            web.Pin = "8642";
            var (sOld, _) = await HttpSendAsync(HttpMethod.Post, baseUrl + "/api/strict", "{\"on\":false}", token2);
            Check(sOld == 401, "修改口令后此前签发的令牌全部失效（401）");
            web.Pin = "";
            Check(!web.PinEnabled, "清空口令后恢复为不启用校验");
            var (sOpen, _) = await HttpSendAsync(HttpMethod.Post, baseUrl + "/api/strict", "{\"on\":false}");
            Check(sOpen == 200, "清空口令后控制接口恢复直接放行");

            // ---- 教师端配置持久化：端口 / 口令 / 广播通道 ----
            var cfg = 月末机房管理.Teacher.TeacherConfig.LoadAll();
            Check(cfg.UseMulticast, "默认广播通道为 UDP 组播（UseMulticast=true）");
            var json1 = 月末机房管理.Teacher.TeacherConfig.Serialize(45200, 45201, "2580", false);
            var round = JsonSerializer.Deserialize<月末机房管理.Teacher.TeacherConfigData>(json1, Protocol.JsonOptions)!;
            Check(round.MobilePin == "2580" && !round.UseMulticast && round.Port == 45200, "Serialize 可完整保留口令与单播开关");
            var json2 = 月末机房管理.Teacher.TeacherConfig.Serialize(45200, 45201, "12ab", true);
            var round2 = JsonSerializer.Deserialize<月末机房管理.Teacher.TeacherConfigData>(json2, Protocol.JsonOptions)!;
            Check(round2.MobilePin == "" && round2.UseMulticast, "非 4 位数字口令被归一化为空（不启用）");

            // ---- 单播模式回退：关闭组播后 BroadcastStart 不带组播参数，且帧走 TCP 单播 ----
            var uServer = new 月末机房管理.Teacher.TeacherServer { UseMulticast = false };
            uServer.Start(port + 10, port + 11);
            try
            {
                await using var uClient = new RpcClient();
                var uInbox = new ConcurrentQueue<MessageEnvelope>();
                uClient.MessageReceived += env => uInbox.Enqueue(env);
                await uClient.ConnectAsync("127.0.0.1", port + 10);
                await uClient.SendAsync(MessageType.HelloStudent, new StudentInfo
                {
                    StudentId = "uc-001", StudentName = "单播测试", MachineName = "PC-U", Ip = "127.0.0.1", Online = true,
                });
                Check(await WaitFor(() => uServer.GetStudentSnapshot().Any(s => s.StudentId == "uc-001" && s.Online), 5000),
                    "单播模式：学生端连接上线");
                await uServer.StartBroadcastAsync();
                Check(!uServer.IsMulticastActive, "关闭组播开关后 IsMulticastActive=false");
                Check(await WaitFor(() => uInbox.Any(e => e.Type == MessageType.BroadcastStart), 4000),
                    "单播模式：学生端收到 BroadcastStart");
                var uStart = JsonHelper.FromPayload<BroadcastStartPayload>(uInbox.LastOrDefault(e => e.Type == MessageType.BroadcastStart)?.Payload);
                Check(uStart != null && !uStart.UseMulticast && string.IsNullOrEmpty(uStart.MulticastGroup) && uStart.MulticastPort == 0,
                    "单播模式：BroadcastStart 不携带组播组地址与端口");
                Check(await WaitFor(() => uInbox.Any(e => e.Type == MessageType.BroadcastFrame && e.Binary is { Length: > 0 }), 6000),
                    "单播模式：画面帧经 TCP 单播到达学生端");
                await uServer.StopBroadcastAsync();
            }
            finally
            {
                uServer.Dispose();
            }
        }
        finally
        {
            web.Dispose();
            server.Dispose();
        }
    }

    private static async Task<(int Status, string Body)> HttpGetWithStatus(string url)
    {
        try
        {
            using var resp = await Http.GetAsync(url).ConfigureAwait(false);
            return ((int)resp.StatusCode, await resp.Content.ReadAsStringAsync().ConfigureAwait(false));
        }
        catch (Exception ex) { return (0, "ERR:" + ex.Message); }
    }

    private static async Task<string> HttpGet(string url)
    {
        try { return await Http.GetStringAsync(url).ConfigureAwait(false); }
        catch (Exception ex) { return "ERR:" + ex.Message; }
    }

    private static async Task<string> HttpPost(string url, string json)
    {
        try
        {
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            using var resp = await Http.PostAsync(url, content).ConfigureAwait(false);
            return await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
        }
        catch (Exception ex) { return "ERR:" + ex.Message; }
    }

    private static async Task<bool> WaitForAsync(Func<Task<bool>> condition, int timeoutMs)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            try { if (await condition().ConfigureAwait(false)) return true; } catch { }
            await Task.Delay(100).ConfigureAwait(false);
        }
        try { return await condition().ConfigureAwait(false); } catch { return false; }
    }

    private static int CountProcesses(string name)
    {
        try { return Process.GetProcessesByName(name).Length; } catch { return 0; }
    }

    /// <summary>
    /// 新功能端到端测试：启动真实教师端（含手机遥控 Web 服务）与真实学生端，
    /// 通过 HTTP 接口验证 发消息 / 锁屏 / 广播 / 严格模式守护进程 / 电子点名。
    /// </summary>
    private static async Task RunFeatureTests()
    {
        Console.WriteLine("\n[3] 新功能端到端测试（手机遥控 Web + 真实学生端 + 严格模式守护进程）");
        var root = FindWorkspaceRoot();
        var teacherExe = Path.Combine(root, "src", "月末机房管理.Teacher", "bin", "Debug", "net8.0-windows", "月末机房管理-教师端.exe");
        var studentExe = Path.Combine(root, "src", "月末机房管理.Student", "bin", "Debug", "net8.0-windows", "月末机房管理-学生端.exe");
        var studentDir = Path.GetDirectoryName(studentExe)!;
        if (!File.Exists(teacherExe) || !File.Exists(studentExe)) { Check(false, "找到教师端/学生端可执行文件"); return; }

        var configPath = Path.Combine(studentDir, "student-config.json");
        var oldConfig = File.Exists(configPath) ? File.ReadAllText(configPath) : null;
        var receiveDir = Path.Combine(Path.GetTempPath(), "moji-feature-receive-" + Guid.NewGuid().ToString("N")[..6]);
        var studentConfig = new
        {
            StudentName = "联调学生",
            TeacherIp = "",
            Port = Protocol.DefaultPort,
            DiscoveryPort = Protocol.DefaultPort + 1,
            ReceiveDirectory = receiveDir,
            AutoConnect = true,
        };
        File.WriteAllText(configPath, JsonSerializer.Serialize(studentConfig, Protocol.JsonOptions));

        Process? teacherProcess = null;
        Process? studentProcess = null;
        var baseUrl = $"http://127.0.0.1:{Protocol.DefaultPort + 2}";
        try
        {
            await Task.Delay(500);
            teacherProcess = Process.Start(new ProcessStartInfo(teacherExe) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(teacherExe)! });
            var webUp = await WaitForAsync(async () => (await HttpGet(baseUrl + "/api/status")).Contains("\"online\""), 10000);
            Check(webUp, $"手机遥控 Web 服务启动（{baseUrl}）");
            if (!webUp) return;

            var page = await HttpGet(baseUrl + "/");
            Check(page.Contains("月末机房管理") && page.Contains("/api/status"), "手机遥控页面可访问（含状态轮询脚本）");

            studentProcess = Process.Start(new ProcessStartInfo(studentExe) { UseShellExecute = false, WorkingDirectory = studentDir });
            Check(studentProcess != null, "学生端 EXE 启动");
            var online = await WaitForAsync(async () => (await HttpGet(baseUrl + "/api/status")).Contains("\"online\":1"), 15000);
            Check(online, "学生端上线并出现在手机遥控状态中");

            var msgResp = await HttpPost(baseUrl + "/api/message", "{\"text\":\"手机发来的消息\"}");
            Check(msgResp.Contains("\"ok\":true"), "手机遥控发送消息成功");

            await HttpPost(baseUrl + "/api/lock", "{\"locked\":true}");
            var locked = await WaitForAsync(async () => (await HttpGet(baseUrl + "/api/status")).Contains("\"locked\":1"), 5000);
            Check(locked, "手机遥控锁定全体学生成功（状态显示已锁定 1 台）");
            await HttpPost(baseUrl + "/api/lock", "{\"locked\":false}");
            var unlocked = await WaitForAsync(async () => (await HttpGet(baseUrl + "/api/status")).Contains("\"locked\":0"), 5000);
            Check(unlocked, "手机遥控解锁全体学生成功");

            await HttpPost(baseUrl + "/api/broadcast", "{\"on\":true}");
            var bOn = await WaitForAsync(async () => (await HttpGet(baseUrl + "/api/status")).Contains("\"broadcasting\":true"), 5000);
            Check(bOn, "手机遥控开始屏幕广播成功");
            await HttpPost(baseUrl + "/api/broadcast", "{\"on\":false}");
            var bOff = await WaitForAsync(async () => (await HttpGet(baseUrl + "/api/status")).Contains("\"broadcasting\":false"), 5000);
            Check(bOff, "手机遥控停止屏幕广播成功");

            // 严格模式 + 守护进程
            await HttpPost(baseUrl + "/api/strict", "{\"on\":true}");
            var strictOn = await WaitForAsync(async () => (await HttpGet(baseUrl + "/api/status")).Contains("\"strictMode\":true"), 5000);
            Check(strictOn, "手机遥控开启严格模式成功");
            var guardStarted = await WaitFor(() => CountProcesses("月末机房管理-学生端") >= 2, 8000);
            Check(guardStarted, "学生端启动守护进程（进程数变为 2）");
            // 守护进程从创建到完成初始化需要约 0.4 秒，等它就绪后再模拟“学生强杀主进程”
            await Task.Delay(1200);

            var oldPids = Process.GetProcessesByName("月末机房管理-学生端").Select(p => p.Id).ToHashSet();
            var mainProcess = studentProcess!;
            try { mainProcess.Kill(); } catch { }   // 只结束主进程，守护进程应存活并重新拉起
            var restarted = await WaitFor(() =>
            {
                var now = Process.GetProcessesByName("月末机房管理-学生端").Select(p => p.Id).ToHashSet();
                return now.Count > 0 && now.Any(id => !oldPids.Contains(id)) && !now.Contains(mainProcess.Id);
            }, 12000);
            Check(restarted, "强制结束学生端主进程后，守护进程自动重新拉起学生端");
            var backOnline = await WaitForAsync(async () => (await HttpGet(baseUrl + "/api/status")).Contains("\"online\":1"), 15000);
            Check(backOnline, "被拉起的学生端重新连接教师端（在线 1）");

            await HttpPost(baseUrl + "/api/strict", "{\"on\":false}");
            var strictOff = await WaitForAsync(async () => (await HttpGet(baseUrl + "/api/status")).Contains("\"strictMode\":false"), 5000);
            Check(strictOff, "手机遥控关闭严格模式成功");
            var guardStopped = await WaitFor(() => CountProcesses("月末机房管理-学生端") <= 1, 8000);
            Check(guardStopped, "关闭严格模式后守护进程退出（进程数恢复为 1）");

            await HttpPost(baseUrl + "/api/rollcall", "{}");
            var roll = await WaitForAsync(async () => (await HttpGet(baseUrl + "/api/status")).Contains("\"rollCall\":{\"active\":true"), 5000);
            Check(roll, "手机遥控发起电子点名，状态返回点名结果");
        }
        finally
        {
            try { if (studentProcess != null && !studentProcess.HasExited) studentProcess.Kill(true); } catch { }
            foreach (var p in Process.GetProcessesByName("月末机房管理-学生端"))
            {
                try { p.Kill(); } catch { }
            }
            try { if (teacherProcess != null && !teacherProcess.HasExited) teacherProcess.Kill(true); } catch { }
            if (oldConfig != null) File.WriteAllText(configPath, oldConfig); else if (File.Exists(configPath)) File.Delete(configPath);
            try { if (Directory.Exists(receiveDir)) Directory.Delete(receiveDir, true); } catch { }
        }
    }

    /// <summary>
    /// 高频功能联调：用进程内真实的教师端 TeacherServer（TCP 45200 + 组播 45210）与学生端 RpcClient 握手，
    /// 验证 组播广播帧下发 / 静音音量下发 / 全体快照请求与回传。
    /// </summary>
    private static async Task RunHighFreqTests()
    {
        Console.WriteLine("\n[2.5] 高频功能联调（真实教师端服务 ↔ 协议客户端：组播广播 / 静音音量 / 全体快照）");
        // 联调测试工程已直接引用 Teacher 项目，可直接构造真实的 TeacherServer
        var server = new 月末机房管理.Teacher.TeacherServer();
        server.UseMulticast = true;
        server.Start(Protocol.DefaultPort, Protocol.DefaultPort + 1);
        try
        {
            await using var client = new RpcClient();
            var inbox = new ConcurrentQueue<MessageEnvelope>();
            client.MessageReceived += env => inbox.Enqueue(env);
            await client.ConnectAsync("127.0.0.1", Protocol.DefaultPort);
            await client.SendAsync(MessageType.HelloStudent, new StudentInfo
            {
                StudentId = "hf-001", StudentName = "高频学生", MachineName = "PC-HF", Ip = "127.0.0.1", Online = true,
            });
            var online = await WaitFor(() => server.GetStudentSnapshot().Any(s => s.StudentId == "hf-001" && s.Online), 5000);
            Check(online, "学生端连接真实教师端并上线");

            // ---- 组播广播 ----
            var multiFrames = new ConcurrentQueue<byte[]>();
            var receiver = new MulticastFrameReceiver();
            receiver.FrameReceived += f => multiFrames.Enqueue(f);
            Check(receiver.Start(MulticastConfig.DefaultGroup, MulticastConfig.DefaultPort), $"学生端加入默认组播组 {MulticastConfig.DefaultGroup}:{MulticastConfig.DefaultPort}");
            await server.StartBroadcastAsync();
            Check(await WaitFor(() => inbox.Any(e => e.Type == MessageType.BroadcastStart), 4000), "教师端广播起始消息到达学生端");
            var bStart = JsonHelper.FromPayload<BroadcastStartPayload>(inbox.LastOrDefault(e => e.Type == MessageType.BroadcastStart)?.Payload);
            Check(bStart != null && bStart.UseMulticast && bStart.MulticastGroup == MulticastConfig.DefaultGroup && bStart.MulticastPort == MulticastConfig.DefaultPort,
                "教师端广播起始消息携带组播组地址与端口");
            Check(server.IsMulticastActive, "教师端处于组播广播状态");
            // 真实屏幕采集：画面有变化才会发帧；屏幕完全静止时 2 秒心跳也会补发一帧
            var gotFrame = await WaitFor(() => multiFrames.Count > 0, 6000);
            Check(gotFrame, $"教师端通过组播发出真实屏幕帧（已收 {multiFrames.Count} 帧）");
            if (gotFrame)
            {
                multiFrames.TryPeek(out var frame);
                Check(frame != null && frame.Length > 2 && frame[0] == 0xFF && frame[1] == 0xD8, "组播帧是合法 JPEG（FF D8 起始）");
            }
            var (fps, captureFps, avgBytes, skipped) = server.TakeBroadcastStats();
            Console.WriteLine($"        广播统计：发送 {fps:0.0} fps，采集 {captureFps:0.0} fps，平均 {avgBytes / 1024.0:0.0} KB/帧，跳过 {skipped} 帧");
            Check(avgBytes > 0 || skipped > 0, "广播统计已记录（帧大小 / 跳过帧数）");
            Check(inbox.Count(e => e.Type == MessageType.BroadcastFrame) == 0, "组播模式下教师端不再向 TCP 单播重复发送画面帧");
            await server.StopBroadcastAsync();
            Check(await WaitFor(() => inbox.Any(e => e.Type == MessageType.BroadcastStop), 3000), "教师端广播停止消息已下发");
            receiver.Dispose();

            // ---- 全体静音 / 音量 ----
            var targets = server.OnlineClientIds;
            await server.SendAudioVolumeAsync(targets, true, 0);
            Check(await WaitFor(() => inbox.Any(e => e.Type == MessageType.AudioVolume), 3000), "全体静音指令到达学生端");
            var mutePayload = JsonHelper.FromPayload<AudioVolumePayload>(inbox.LastOrDefault(e => e.Type == MessageType.AudioVolume)?.Payload);
            Check(mutePayload != null && mutePayload.Mute, "静音指令负载为 Mute=true");
            await server.SendAudioVolumeAsync(targets, false, 45);
            Check(await WaitFor(() => inbox.Count(e => e.Type == MessageType.AudioVolume) >= 2, 3000), "解除静音 + 设置音量指令到达学生端");
            var volPayload = JsonHelper.FromPayload<AudioVolumePayload>(inbox.LastOrDefault(e => e.Type == MessageType.AudioVolume)?.Payload);
            Check(volPayload != null && !volPayload.Mute && volPayload.VolumePercent == 45, "音量指令负载为 Mute=false / 45%");
            await server.SendAudioVolumeAsync(Array.Empty<Guid>(), true, 0);
            Check(await WaitFor(() => inbox.Count(e => e.Type == MessageType.AudioVolume) >= 3, 3000), "targets 为空时默认发给全体在线学生");

            // ---- 全体快照 ----
            var snapshotDir = "";
            var gotSnapshot = new ManualResetEventSlim();
            SnapshotResultPayload? snapPayload = null;
            server.SnapshotReceived += (p, jpeg) =>
            {
                snapPayload = p;
                snapshotDir = server.GetSnapshotDirectory(p.RequestId) ?? "";
                gotSnapshot.Set();
            };
            var sent = await server.RequestSnapshotsAsync(targets);
            Check(sent == 1, $"RequestSnapshotsAsync 向 1 台在线学生发出请求（实际 {sent}）");
            Check(await WaitFor(() => inbox.Any(e => e.Type == MessageType.SnapshotRequest), 3000), "快照请求 SnapshotRequest 到达学生端");
            var reqPayload = JsonHelper.FromPayload<SnapshotRequestPayload>(inbox.LastOrDefault(e => e.Type == MessageType.SnapshotRequest)?.Payload);
            Check(reqPayload != null && reqPayload.StudentName == "高频学生" && reqPayload.MachineName == "PC-HF" && reqPayload.RequestId.Length > 0,
                "快照请求携带 RequestId / 学生姓名 / 计算机名");
            // 学生端回传一张合成 JPEG（模拟学生端 HandleSnapshotRequest 的行为）
            var fakeJpeg = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01, 0xFF, 0xD9 };
            await client.SendAsync(MessageType.SnapshotResult,
                new SnapshotResultPayload(reqPayload!.RequestId, reqPayload.StudentId, reqPayload.StudentName, reqPayload.MachineName, "高频学生_PC-HF.jpg"),
                fakeJpeg);
            Check(gotSnapshot.Wait(4000), "教师端收到快照回传并触发 SnapshotReceived");
            Check(snapPayload != null && snapPayload.StudentName == "高频学生" && snapPayload.FileName == "高频学生_PC-HF.jpg",
                "快照回传负载包含学生姓名与文件名");
            Check(snapshotDir.Length > 0 && snapshotDir.Contains("屏幕快照"), $"同一次快照请求的汇总目录已确定（{snapshotDir}）");
            // 回传计数归零后目录映射被清理，避免字典无限增长
            var dirCleaned = await WaitFor(() => server.GetSnapshotDirectory(reqPayload.RequestId) == null, 2000);
            Check(dirCleaned, "快照全部回传后清理请求状态（防止字典泄漏）");
        }
        finally
        {
            server.Dispose();
        }
    }

    private static bool CanConnect(int port)
    {
        try
        {
            using var tcp = new TcpClient();
            var task = tcp.ConnectAsync("127.0.0.1", port);
            return task.Wait(300) && tcp.Connected;
        }
        catch { return false; }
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

    private sealed class Holder
    {
        public Guid Value { get; set; }
    }
}
