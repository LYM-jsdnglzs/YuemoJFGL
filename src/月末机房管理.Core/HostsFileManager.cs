using System.IO;
using System.Text;
using System.Text.Json;

namespace 月末机房管理.Core;

public static class HostsFileManager
{
    private static readonly string HostsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.System),
        "drivers", "etc", "hosts");
    private const string BeginMarker = "# 月末机房管理-上网限制-开始";
    private const string EndMarker = "# 月末机房管理-上网限制-结束";

    public static readonly string[] DefaultBlockedDomains =
    {
        "www.baidu.com", "baidu.com", "www.qq.com", "www.taobao.com", "www.jd.com",
        "www.weibo.com", "www.douyin.com", "www.bilibili.com", "www.163.com",
        "www.sina.com.cn", "www.sohu.com", "www.google.com", "www.youtube.com",
        "www.facebook.com", "www.twitter.com", "www.x.com", "www.instagram.com",
        "www.tiktok.com", "www.4399.com", "www.7k7k.com", "www.hao123.com",
    };

    public static bool Apply(bool block, IEnumerable<string>? customHosts, out string message)
    {
        try
        {
            var lines = File.Exists(HostsPath) ? File.ReadAllLines(HostsPath, Encoding.UTF8).ToList() : new List<string>();
            lines = RemoveBlock(lines);
            if (block)
            {
                var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var h in DefaultBlockedDomains) hosts.Add(h);
                foreach (var h in customHosts ?? Array.Empty<string>())
                {
                    var trimmed = h.Trim().TrimStart('*', '.');
                    if (trimmed.Length > 0 && !trimmed.Contains(' ') && !trimmed.Contains('/')) hosts.Add(trimmed);
                }
                lines.Add(BeginMarker);
                foreach (var h in hosts.OrderBy(x => x))
                {
                    lines.Add("127.0.0.1 " + h);
                    lines.Add("::1 " + h);
                }
                lines.Add(EndMarker);
            }
            File.WriteAllLines(HostsPath, lines, new UTF8Encoding(false));
            message = block ? "已启用上网限制（修改 hosts 文件）" : "已解除上网限制（恢复 hosts 文件）";
            return true;
        }
        catch (Exception ex)
        {
            message = "修改 hosts 失败（需要以管理员身份运行学生端）：" + ex.Message;
            return false;
        }
    }

    private static List<string> RemoveBlock(List<string> lines)
    {
        var result = new List<string>();
        var inside = false;
        foreach (var line in lines)
        {
            if (line.Trim() == BeginMarker) { inside = true; continue; }
            if (line.Trim() == EndMarker) { inside = false; continue; }
            if (!inside) result.Add(line);
        }
        return result;
    }

    public static bool IsBlocked()
    {
        try
        {
            return File.Exists(HostsPath) && File.ReadAllText(HostsPath).Contains(BeginMarker);
        }
        catch { return false; }
    }
}

public static class StudentConfig
{
    private static string ConfigPath => Path.Combine(AppContext.BaseDirectory, "student-config.json");

    public static StudentConfigData Load()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                var data = JsonSerializer.Deserialize<StudentConfigData>(File.ReadAllText(ConfigPath), Protocol.JsonOptions);
                if (data != null) return data;
            }
        }
        catch { }
        return new StudentConfigData();
    }

    public static void Save(StudentConfigData data)
    {
        // 先写临时文件再原子替换：避免别的进程（教师端读取、测试、配置工具）读到写了一半的文件
        try
        {
            var json = JsonSerializer.Serialize(data, Protocol.JsonOptions);
            var tmp = ConfigPath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, ConfigPath, overwrite: true);
        }
        catch { }
    }
}

public sealed class StudentConfigData
{
    public string StudentName { get; set; } = Environment.UserName;
    public string TeacherIp { get; set; } = "";
    public int Port { get; set; } = Protocol.DefaultPort;
    public int DiscoveryPort { get; set; } = Protocol.DefaultPort + 1;
    public string ReceiveDirectory { get; set; } = DefaultReceiveDirectory;
    public bool AutoConnect { get; set; } = true;

    /// <summary>默认接收目录：位于本机应用数据目录下，普通用户一定有写权限。</summary>
    public static string DefaultReceiveDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "月末机房管理", "接收文件");
}
