using System.IO;
using System.Text.Json;
using 月末机房管理.Core;

namespace 月末机房管理.Teacher;

/// <summary>教师端设置（teacher-config.json）：服务端口、发现端口与手机遥控口令。</summary>
public sealed class TeacherConfigData
{
    public int Port { get; set; } = Protocol.DefaultPort;
    public int DiscoveryPort { get; set; } = Protocol.DefaultPort + 1;
    /// <summary>手机遥控 4 位 PIN 口令；为空表示不启用口令。</summary>
    public string MobilePin { get; set; } = "";
    /// <summary>屏幕广播是否优先使用 UDP 组播（默认开启）；关闭后走 TCP 单播。</summary>
    public bool UseMulticast { get; set; } = true;
}

public static class TeacherConfig
{
    public static string FilePath => Path.Combine(AppContext.BaseDirectory, "teacher-config.json");

    public static (int Port, int DiscoveryPort, string MobilePin) Load()
    {
        var c = LoadAll();
        return (c.Port, c.DiscoveryPort, c.MobilePin);
    }

    /// <summary>读取完整配置（含广播模式）。</summary>
    public static TeacherConfigData LoadAll()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var data = JsonSerializer.Deserialize<TeacherConfigData>(File.ReadAllText(FilePath), Protocol.JsonOptions);
                if (data != null)
                {
                    data.Port = data.Port is > 0 and <= 65535 ? data.Port : Protocol.DefaultPort;
                    data.DiscoveryPort = data.DiscoveryPort is > 0 and <= 65535 ? data.DiscoveryPort : Protocol.DefaultPort + 1;
                    data.MobilePin = NormalizePin(data.MobilePin);
                    return data;
                }
            }
        }
        catch { }
        return new TeacherConfigData();
    }

    public static string Serialize(int port, int discoveryPort, string mobilePin = "", bool useMulticast = true)
        => JsonSerializer.Serialize(new TeacherConfigData
        {
            Port = port,
            DiscoveryPort = discoveryPort,
            MobilePin = NormalizePin(mobilePin),
            UseMulticast = useMulticast
        }, Protocol.JsonOptions);

    /// <summary>只接受 4 位数字口令，其余一律视为未启用口令。</summary>
    public static string NormalizePin(string? pin)
    {
        var p = (pin ?? "").Trim();
        if (p.Length != 4) return "";
        foreach (var c in p)
        {
            if (c < '0' || c > '9') return "";
        }
        return p;
    }

    /// <summary>
    /// 仅当内容与磁盘上的现有配置不同时才写入；返回是否真正发生了写入。
    /// </summary>
    public static bool SaveIfChanged(string json)
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var existing = File.ReadAllText(FilePath);
                if (existing == json) return false;
            }
            File.WriteAllText(FilePath, json);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
