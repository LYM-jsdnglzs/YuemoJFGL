using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using 月末机房管理.Core;

namespace 月末机房管理.Teacher;

/// <summary>
/// 手机遥控：教师端内嵌的极简 HTTP 服务（TcpListener 实现，无需管理员权限）。
/// 手机浏览器访问 http://教师机IP:45202/ 即可查看在线学生、发消息、点名、锁屏/解锁、开关广播、切换严格模式。
/// 启用 4 位 PIN 口令后，页面需先输入口令换取令牌，所有控制接口都要求携带 X-Auth-Token。
/// </summary>
public sealed class MobileWebServer : IDisposable
{
    public const int DefaultPort = Protocol.DefaultPort + 2;

    private readonly TeacherServer _server;
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private int _port;
    private string _pin = "";
    private readonly Dictionary<string, DateTime> _tokens = new();
    private readonly Dictionary<string, int> _failedAttempts = new();
    private DateTime _lockedUntil = DateTime.MinValue;
    private readonly object _authLock = new();

    public bool IsRunning => _listener != null;
    public int Port => _port;

    /// <summary>访问口令（4 位数字）；为空表示不启用口令校验。</summary>
    public string Pin
    {
        get => _pin;
        set
        {
            var next = (value ?? "").Trim();
            if (next == _pin) return;
            _pin = next;
            // 口令变更后，之前签发的令牌全部失效
            lock (_authLock)
            {
                _tokens.Clear();
                _failedAttempts.Clear();
                _lockedUntil = DateTime.MinValue;
            }
        }
    }

    public bool PinEnabled => _pin.Length > 0;

    public MobileWebServer(TeacherServer server) => _server = server;

    public bool Start(int port = DefaultPort)
    {
        try
        {
            _port = port;
            _cts = new CancellationTokenSource();
            _listener = new TcpListener(IPAddress.Any, port);
            _listener.Start();
            _ = Task.Run(() => AcceptLoopAsync(_cts.Token));
            return true;
        }
        catch
        {
            _listener = null;
            return false;
        }
    }

    public void Stop()
    {
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        _listener = null;
        lock (_authLock)
        {
            _tokens.Clear();
            _failedAttempts.Clear();
            _lockedUntil = DateTime.MinValue;
        }
    }

    public void Dispose() => Stop();

    /// <summary>获取本机所有可用的局域网 IPv4 地址。</summary>
    public static List<string> GetLocalAddresses()
    {
        var result = new List<string>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var ip = ua.Address.ToString();
                    if (ip.StartsWith("169.254.")) continue;
                    if (!result.Contains(ip)) result.Add(ip);
                }
            }
        }
        catch { }
        if (result.Count == 0) result.Add("127.0.0.1");
        return result;
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var client = await _listener!.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                _ = Task.Run(() => HandleClientAsync(client, ct));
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

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                client.ReceiveTimeout = 5000;
                client.SendTimeout = 5000;
                using var stream = client.GetStream();
                var request = await ReadRequestAsync(stream, ct).ConfigureAwait(false);
                if (request == null) return;
                var (method, path, body, headers) = request.Value;
                // 从请求头里取出 X-Auth-Token，供 /api/* 做口令校验
                var token = headers.TryGetValue("x-auth-token", out var t) ? t : "";
                var (status, contentType, content) = await DispatchAsync(method, path, body, token).ConfigureAwait(false);
                var bodyBytes = Encoding.UTF8.GetBytes(content);
                var header = $"HTTP/1.1 {status}\r\nContent-Type: {contentType}; charset=utf-8\r\nContent-Length: {bodyBytes.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n";
                var headerBytes = Encoding.ASCII.GetBytes(header);
                await stream.WriteAsync(headerBytes, ct).ConfigureAwait(false);
                await stream.WriteAsync(bodyBytes, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                // 单次请求失败忽略
            }
        }
    }

    private static async Task<(string Method, string Path, string Body, Dictionary<string, string> Headers)?> ReadRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[4096];
        var headerEnd = -1;
        while (headerEnd < 0)
        {
            var n = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (n <= 0) return null;
            ms.Write(buffer, 0, n);
            headerEnd = IndexOf(ms.GetBuffer(), (int)ms.Length, "\r\n\r\n"u8.ToArray());
            if (ms.Length > 64 * 1024) return null;
        }

        var all = ms.ToArray();
        var headerText = Encoding.ASCII.GetString(all, 0, headerEnd);
        var lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0) return null;
        var requestLine = lines[0].Split(' ');
        if (requestLine.Length < 2) return null;
        var method = requestLine[0].ToUpperInvariant();
        var path = requestLine[1];

        var contentLength = 0;
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var li = 1; li < lines.Length; li++)
        {
            var colon = lines[li].IndexOf(':');
            if (colon <= 0) continue;
            var name = lines[li][..colon].Trim();
            var value = lines[li][(colon + 1)..].Trim();
            headers[name] = value;
            if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(value, out var len))
            {
                contentLength = Math.Clamp(len, 0, 1024 * 1024);
            }
        }

        var bodyStart = headerEnd + 4;
        var bodyBytes = new List<byte>();
        for (var i = bodyStart; i < all.Length; i++) bodyBytes.Add(all[i]);
        while (bodyBytes.Count < contentLength)
        {
            var n = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (n <= 0) break;
            for (var i = 0; i < n; i++) bodyBytes.Add(buffer[i]);
        }
        var take = Math.Min(contentLength, bodyBytes.Count);
        var body = Encoding.UTF8.GetString(bodyBytes.ToArray(), 0, take);
        return (method, path, body, headers);
    }

    private static int IndexOf(byte[] buffer, int length, byte[] pattern)
    {
        for (var i = 0; i <= length - pattern.Length; i++)
        {
            var match = true;
            for (var j = 0; j < pattern.Length; j++)
            {
                if (buffer[i + j] != pattern[j]) { match = false; break; }
            }
            if (match) return i;
        }
        return -1;
    }

    private async Task<(string Status, string ContentType, string Content)> DispatchAsync(string method, string path, string body, string token)
    {
        path = path.Split('?')[0];
        try
        {
            if (method == "GET" && (path == "/" || path == "/index.html"))
                return ("200 OK", "text/html", PageHtml);

            // 口令登录：校验 PIN 并签发临时令牌（未启用口令时直接放行）
            if (method == "POST" && path == "/api/login")
                return HandleLogin(body);

            if (method == "GET" && path == "/api/status")
                return ("200 OK", "application/json", BuildStatusJson());

            // 其余控制接口：启用口令时必须携带有效令牌
            if (method == "POST" && path.StartsWith("/api/", StringComparison.Ordinal) && !IsAuthorized(token))
                return ("401 Unauthorized", "application/json", "{\"error\":\"unauthorized\"}");

            if (method == "POST" && path == "/api/logout")
            {
                lock (_authLock) _tokens.Remove(token);
                return Ok();
            }
            if (method == "POST" && path == "/api/message")
            {
                var text = GetString(body, "text");
                if (string.IsNullOrWhiteSpace(text)) return Error("消息内容不能为空");
                await _server.SendMessageAsync(_server.OnlineClientIds, text.Trim(), "教师消息");
                return Ok();
            }
            if (method == "POST" && path == "/api/broadcast")
            {
                var on = GetBool(body, "on");
                if (on) await _server.StartBroadcastAsync();
                else await _server.StopBroadcastAsync();
                return Ok();
            }
            if (method == "POST" && path == "/api/lock")
            {
                var locked = GetBool(body, "locked");
                await _server.LockAsync(_server.OnlineClientIds, locked, locked ? "教师已锁定屏幕，请认真听讲" : null);
                return Ok();
            }
            if (method == "POST" && path == "/api/rollcall")
            {
                await _server.AskRollCallAsync();
                return Ok();
            }
            if (method == "POST" && path == "/api/strict")
            {
                await _server.SetStrictModeAsync(GetBool(body, "on"));
                return Ok();
            }
            return ("404 Not Found", "application/json", "{\"error\":\"not found\"}");
        }
        catch (Exception ex)
        {
            return ("500 Internal Server Error", "application/json", JsonSerializer.Serialize(new { error = ex.Message }, WebJsonOptions));
        }
    }

    private static (string, string, string) Ok() => ("200 OK", "application/json", "{\"ok\":true}");
    private static (string, string, string) Error(string message) => ("400 Bad Request", "application/json", JsonSerializer.Serialize(new { error = message }, WebJsonOptions));

    private const int TokenHours = 8;
    private const int MaxFailedAttempts = 8;
    private const int LockoutMinutes = 5;

    /// <summary>手机页面读取的 JSON 使用 camelCase（与页面脚本中的 s.pinRequired / s.broadcasting 等一致）。</summary>
    private static readonly JsonSerializerOptions WebJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private (string, string, string) HandleLogin(string body)
    {
        var pin = GetString(body, "pin").Trim();
        lock (_authLock)
        {
            if (!PinEnabled)
            {
                var freeToken = Guid.NewGuid().ToString("N");
                _tokens[freeToken] = DateTime.Now.AddHours(TokenHours);
                return ("200 OK", "application/json", JsonSerializer.Serialize(new { ok = true, token = freeToken, pinRequired = false }, WebJsonOptions));
            }
            var now = DateTime.Now;
            // 连续输错次数过多时短暂锁定，防止暴力尝试 4 位口令
            if (_lockedUntil > now)
            {
                return ("429 Too Many Requests", "application/json", "{\"error\":\"too_many_attempts\"}");
            }
            if (pin == _pin)
            {
                _failedAttempts.Clear();
                _lockedUntil = DateTime.MinValue;
                var token = Guid.NewGuid().ToString("N");
                _tokens[token] = now.AddHours(TokenHours);
                return ("200 OK", "application/json", JsonSerializer.Serialize(new { ok = true, token, pinRequired = true }, WebJsonOptions));
            }
            _failedAttempts["__fail"] = _failedAttempts.TryGetValue("__fail", out var fails) ? fails + 1 : 1;
            if (_failedAttempts["__fail"] >= MaxFailedAttempts)
            {
                _failedAttempts["__fail"] = 0;
                _lockedUntil = now.AddMinutes(LockoutMinutes);
                return ("429 Too Many Requests", "application/json", "{\"error\":\"too_many_attempts\"}");
            }
            return ("401 Unauthorized", "application/json", "{\"error\":\"wrong_pin\"}");
        }
    }

    private bool IsAuthorized(string token)
    {
        if (!PinEnabled) return true;
        if (string.IsNullOrEmpty(token)) return false;
        lock (_authLock)
        {
            if (!_tokens.TryGetValue(token, out var expireAt)) return false;
            if (expireAt < DateTime.Now)
            {
                _tokens.Remove(token);
                return false;
            }
            return true;
        }
    }

    private static string GetString(string body, string name)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String)
                return v.GetString() ?? "";
        }
        catch { }
        return "";
    }

    private static bool GetBool(string body, string name)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty(name, out var v))
            {
                if (v.ValueKind == JsonValueKind.True) return true;
                if (v.ValueKind == JsonValueKind.False) return false;
                if (v.ValueKind == JsonValueKind.String) return v.GetString() == "true";
            }
        }
        catch { }
        return false;
    }

    private string BuildStatusJson()
    {
        var students = _server.GetStudentSnapshot();
        var hands = _server.GetHandRaiseSnapshot();
        var roll = _server.ActiveRollCall;
        var exam = _server.ActiveExam;

        var present = new List<string>();
        var absent = new List<string>();
        var pending = 0;
        if (roll != null)
        {
            foreach (var s in students)
            {
                if (roll.Results.TryGetValue(s.StudentId, out var r))
                {
                    if (r.Present) present.Add(s.StudentName);
                    else absent.Add(s.StudentName);
                }
                else pending++;
            }
        }

        var status = new
        {
            online = students.Count(s => s.Online),
            total = students.Count,
            broadcasting = _server.IsBroadcasting,
            demo = _server.IsDemoActive,
            monitor = _server.IsMonitorEnabled,
            strictMode = _server.StrictMode,
            pinRequired = PinEnabled,
            locked = students.Count(s => s.ScreenLocked),
            students = students.Select(s => new
            {
                name = s.StudentName,
                machine = s.MachineName,
                ip = s.Ip,
                group = s.Group,
                status = s.Status,
                locked = s.ScreenLocked,
                online = s.Online,
            }).ToList(),
            hands = hands.Select(h => new
            {
                student = students.FirstOrDefault(s => s.StudentId == h.StudentId)?.StudentName ?? h.StudentId,
                message = h.Message,
            }).ToList(),
            rollCall = roll == null ? null : new { active = true, present, absent, pending },
            exam = exam == null ? null : new
            {
                title = exam.Payload.Title,
                submitted = exam.Reports.Count,
                total = students.Count,
                alerts = exam.Alerts.Count,
            },
        };
        return JsonSerializer.Serialize(status, WebJsonOptions);
    }

    private const string PageHtml = """
<!DOCTYPE html>
<html lang="zh-CN">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1, maximum-scale=1">
<title>月末机房管理 · 手机遥控</title>
<style>
  * { box-sizing: border-box; -webkit-tap-highlight-color: transparent; }
  body { margin:0; font-family: -apple-system, "PingFang SC", "Microsoft YaHei", sans-serif; background:#0f172a; color:#e2e8f0; padding:12px 12px 40px; }
  h1 { font-size: 18px; margin: 4px 0 12px; }
  .card { background:#1e293b; border-radius:12px; padding:12px; margin-bottom:12px; }
  .row { display:flex; gap:8px; flex-wrap:wrap; }
  button { flex:1; min-width: 90px; padding:12px 8px; font-size:15px; border:0; border-radius:10px; background:#2563eb; color:#fff; font-weight:600; }
  button:active { opacity:.8; }
  button.warn { background:#d97706; } button.danger { background:#dc2626; } button.ghost { background:#334155; }
  input[type=text], input[type=password] { flex:1; padding:12px; font-size:15px; border-radius:10px; border:1px solid #334155; background:#0f172a; color:#fff; }
  .stat { display:flex; gap:14px; flex-wrap:wrap; font-size:13px; color:#94a3b8; }
  .stat b { color:#e2e8f0; }
  .student { display:flex; justify-content:space-between; align-items:center; gap:8px; padding:8px 0; border-bottom:1px solid #334155; font-size:14px; }
  .student:last-child { border-bottom:0; }
  .tag { font-size:12px; padding:2px 8px; border-radius:8px; background:#334155; color:#cbd5e1; white-space:nowrap; }
  .tag.on { background:#166534; color:#bbf7d0; }
  .tag.lock { background:#7f1d1d; color:#fecaca; }
  .toast { position:fixed; left:50%; bottom:24px; transform:translateX(-50%); background:#16a34a; color:#fff; padding:10px 18px; border-radius:10px; display:none; font-size:14px; z-index:9; }
  .muted { color:#94a3b8; font-size:13px; }
  /* 登录遮罩：启用口令后先输 PIN 才能进入控制台 */
  #loginMask { position:fixed; inset:0; background:#0f172a; z-index:20; display:none; align-items:center; justify-content:center; padding:24px; }
  #loginMask .box { width:100%; max-width:320px; background:#1e293b; border-radius:14px; padding:20px; }
  #loginMask h2 { font-size:17px; margin:0 0 6px; }
  #pinInput { width:100%; text-align:center; letter-spacing:10px; font-size:24px; margin:14px 0; }
  #loginErr { color:#fca5a5; font-size:13px; min-height:18px; margin-bottom:8px; }
  #logoutBtn { display:none; }
</style>
</head>
<body>
<div id="loginMask">
  <div class="box">
    <h2>月末机房管理 · 手机遥控</h2>
    <div class="muted">请输入教师机设置的 4 位访问口令</div>
    <input type="password" id="pinInput" inputmode="numeric" maxlength="4" autocomplete="off" placeholder="••••" />
    <div id="loginErr"></div>
    <div class="row">
      <button onclick="doLogin()">进入控制台</button>
    </div>
  </div>
</div>

<h1>月末机房管理 · 手机遥控</h1>
<div class="card">
  <div class="stat">
    <span>在线 <b id="online">0</b></span>
    <span>已锁定 <b id="locked">0</b></span>
    <span>广播 <b id="broadcast">-</b></span>
    <span>严格模式 <b id="strict">-</b></span>
  </div>
  <div id="examInfo" class="muted" style="margin-top:8px"></div>
</div>
<div class="card">
  <div class="row">
    <button id="btnBroadcast" onclick="toggleBroadcast()">开始广播</button>
    <button class="warn" onclick="lockAll(true)">锁定全体</button>
    <button class="ghost" onclick="lockAll(false)">解锁全体</button>
  </div>
  <div class="row" style="margin-top:8px">
    <button class="ghost" onclick="rollCall()">电子点名</button>
    <button class="ghost" id="btnStrict" onclick="toggleStrict()">开启严格模式</button>
  </div>
  <div id="rollInfo" class="muted" style="margin-top:10px"></div>
</div>
<div class="card">
  <div class="row">
    <input type="text" id="msg" placeholder="输入要发给全班的消息" />
    <button style="flex:0 0 auto" onclick="sendMsg()">发送</button>
  </div>
</div>
<div class="card">
  <div style="font-weight:600;margin-bottom:6px">举手 <span class="muted" id="handCount"></span></div>
  <div id="hands" class="muted">暂无举手</div>
</div>
<div class="card">
  <div style="font-weight:600;margin-bottom:6px">学生机 <span class="muted" id="stuCount"></span></div>
  <div id="students" class="muted">加载中...</div>
</div>
<div class="card" id="logoutCard" style="display:none">
  <button class="ghost" onclick="doLogout()">退出登录</button>
</div>
<div class="toast" id="toast"></div>
<script>
let broadcasting = false, strictMode = false, pinRequired = false;
let authToken = '';
try { authToken = localStorage.getItem('moji_token') || ''; } catch(e) {}
function toast(t){ const el = document.getElementById('toast'); el.textContent = t; el.style.display='block'; clearTimeout(window._t); window._t = setTimeout(()=>el.style.display='none', 1800); }
function esc(t){ return String(t == null ? '' : t).replace(/[&<>"]/g, c => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;'}[c])); }
function saveToken(t){ authToken = t || ''; try { if(t) localStorage.setItem('moji_token', t); else localStorage.removeItem('moji_token'); } catch(e) {} }
function showLogin(err){
  document.getElementById('loginMask').style.display = 'flex';
  document.getElementById('logoutCard').style.display = 'none';
  document.getElementById('loginErr').textContent = err || '';
  const inp = document.getElementById('pinInput'); inp.value = ''; setTimeout(()=>inp.focus(), 60);
}
function hideLogin(){
  document.getElementById('loginMask').style.display = 'none';
  document.getElementById('logoutCard').style.display = pinRequired ? 'block' : 'none';
}
function needAuth(){ pinRequired && !authToken; }
async function api(path, data){
  if(needAuth()){ showLogin(''); return null; }
  const opts = data ? { method:'POST', headers:{'Content-Type':'application/json','X-Auth-Token':authToken}, body: JSON.stringify(data) } : { headers:{'X-Auth-Token':authToken} };
  try {
    const r = await fetch(path, opts);
    if(r.status === 401){ saveToken(''); showLogin('登录已失效，请重新输入口令'); return null; }
    return await r.json();
  } catch(e) { toast('请求失败'); return null; }
}
async function doLogin(){
  const pin = document.getElementById('pinInput').value.trim();
  if(pin.length !== 4){ document.getElementById('loginErr').textContent = '请输入 4 位数字口令'; return; }
  try {
    const r = await fetch('/api/login', { method:'POST', headers:{'Content-Type':'application/json'}, body: JSON.stringify({ pin }) });
    const j = await r.json();
    if(r.ok && j.ok){ saveToken(j.token); pinRequired = !!j.pinRequired; hideLogin(); refresh(); }
    else if(j.error === 'too_many_attempts'){ document.getElementById('loginErr').textContent = '尝试次数过多，请 5 分钟后再试'; }
    else { document.getElementById('loginErr').textContent = '口令不正确'; }
  } catch(e) { document.getElementById('loginErr').textContent = '网络错误，请重试'; }
}
async function doLogout(){
  await api('/api/logout', {}); saveToken(''); pinRequired = true; showLogin('');
}
document.getElementById('pinInput').addEventListener('keydown', e => { if(e.key === 'Enter') doLogin(); });
async function refresh(){
  if(needAuth()){ showLogin(''); return; }
  const s = await api('/api/status'); if(!s) return;
  if(s.pinRequired !== pinRequired){ pinRequired = s.pinRequired; document.getElementById('logoutCard').style.display = pinRequired ? 'block' : 'none'; }
  broadcasting = s.broadcasting; strictMode = s.strictMode;
  document.getElementById('online').textContent = s.online + ' / ' + s.total;
  document.getElementById('locked').textContent = s.locked;
  document.getElementById('broadcast').textContent = s.broadcasting ? '进行中' : '未开始';
  document.getElementById('strict').textContent = s.strictMode ? '已开启' : '关闭';
  document.getElementById('btnBroadcast').textContent = s.broadcasting ? '停止广播' : '开始广播';
  document.getElementById('btnStrict').textContent = s.strictMode ? '关闭严格模式' : '开启严格模式';
  document.getElementById('examInfo').textContent = s.exam ? ('考试《' + s.exam.title + '》已提交 ' + s.exam.submitted + '/' + s.exam.total + (s.exam.alerts ? '，异常告警 ' + s.exam.alerts + ' 次' : '')) : '';
  const hands = s.hands || [];
  document.getElementById('handCount').textContent = hands.length ? '（' + hands.length + '）' : '';
  document.getElementById('hands').innerHTML = hands.length ? hands.map(h => '<div class="student"><span>' + esc(h.student) + '</span><span class="muted">' + esc(h.message) + '</span></div>').join('') : '暂无举手';
  const roll = s.rollCall;
  document.getElementById('rollInfo').textContent = roll ? ('点名结果：已签到 ' + roll.present.length + ' 人，缺席 ' + roll.absent.length + ' 人，未响应 ' + roll.pending + ' 人' + (roll.absent.length ? '（缺席：' + roll.absent.join('、') + '）' : '')) : '';
  const stus = s.students || [];
  document.getElementById('stuCount').textContent = '（' + stus.length + '）';
  document.getElementById('students').innerHTML = stus.length ? stus.map(x => '<div class="student"><span>' + esc(x.name) + ' <span class="muted">' + esc(x.machine) + ' · ' + esc(x.ip) + '</span></span><span class="tag ' + (x.locked ? 'lock' : 'on') + '">' + esc(x.locked ? '已锁定' : x.status) + '</span></div>').join('') : '暂无学生';
}
async function toggleBroadcast(){ const r = await api('/api/broadcast', { on: !broadcasting }); if(r) toast(broadcasting ? '已停止广播' : '已开始广播'); refresh(); }
async function lockAll(on){ const r = await api('/api/lock', { locked: on }); if(r) toast(on ? '已锁定全体' : '已解锁全体'); refresh(); }
async function rollCall(){ const r = await api('/api/rollcall', {}); if(r) toast('已发起点名'); refresh(); }
async function toggleStrict(){ const r = await api('/api/strict', { on: !strictMode }); if(r) toast(strictMode ? '已关闭严格模式' : '已开启严格模式'); refresh(); }
async function sendMsg(){ const el = document.getElementById('msg'); const text = el.value.trim(); if(!text) return; const r = await api('/api/message', { text }); if(r){ el.value=''; toast('消息已发送'); } }
refresh(); setInterval(refresh, 2000);
</script>
</body>
</html>
""";
}
