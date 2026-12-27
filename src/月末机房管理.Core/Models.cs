using System.IO;

namespace 月末机房管理.Core;

public sealed class StudentInfo
{
    public string StudentId { get; set; } = "";
    public string MachineName { get; set; } = "";
    public string StudentName { get; set; } = "";
    public string Ip { get; set; } = "";
    public string Group { get; set; } = "";
    public bool Online { get; set; }
    public bool ScreenLocked { get; set; }
    public bool HandRaised { get; set; }
    public string CurrentExam { get; set; } = "";
    public string Status { get; set; } = "在线";
    public DateTime LastSeen { get; set; } = DateTime.Now;
}

public sealed record BroadcastStartPayload(
    string SessionId,
    int Width,
    int Height,
    bool UseMulticast = false,
    string? MulticastGroup = null,
    int MulticastPort = 0);
public sealed record BroadcastStopPayload(string? SessionId);
public sealed record BroadcastFramePayload(string SessionId, int Width, int Height);

public sealed record DemoStartPayload(string SessionId, string StudentId, int Width, int Height);
public sealed record DemoStopPayload(string? SessionId);
public sealed record DemoFramePayload(string SessionId, int Width, int Height);

public sealed record MonitorRequestPayload(bool Enabled, int IntervalMs = 800);
public sealed record MonitorStopPayload();
public sealed record MonitorFramePayload(string StudentId, int Width, int Height);

public sealed record LockPayload(bool Locked, string? Reason);
public sealed record PowerPayload(PowerActionKind Action, int DelaySeconds = 3);
public sealed record RemoteCommandPayload(string Command, int TimeoutSeconds = 15);

public sealed record FileSendStartPayload(string TransferId, string FileName, long TotalSize, int ChunkSize, string TargetDirectory);
public sealed record FileSendEndPayload(string TransferId);
public sealed record FileSubmitStartPayload(string TransferId, string FileName, long TotalSize, int ChunkSize, string HomeworkTitle);
public sealed record FileSubmitEndPayload(string TransferId, string? StudentName);

public sealed record MessagePayload(string Text, string? Title = null);
public sealed record CommandResultPayload(string Command, int ExitCode, string Output);
public sealed record HandRaisePayload(string StudentId, string Message);
public sealed record HandRaiseAckPayload(string StudentId, bool Accepted);

public sealed record RollCallRequestPayload(string SessionId);
public sealed record RollCallResultPayload(string StudentId, string StudentName, bool Present);
public sealed record RollCallReportPayload(string SessionId, string StudentId, string StudentName, bool Present);

public sealed record GroupAssignPayload(string GroupName, string? DiscussionTopic, bool EnableChat, bool EnableFiles);
public sealed record GroupChatPayload(string GroupName, string From, string Text);
public sealed record GroupDissolvePayload();

public sealed record InternetPolicyPayload(bool BlockInternet, string[]? AllowedDomains, string? CustomBlockedHosts);
public sealed record StudentStatusPayload(StudentInfo Student);
public sealed record LogPayload(string Message);

public sealed record ExamStartPayload(
    string ExamId,
    string Title,
    int DurationMinutes,
    string[] Questions,
    string[] Choices,
    int[] CorrectAnswers,
    bool ShuffleQuestions);

public sealed record ExamSubmitPayload(string ExamId, string StudentId, int[] Answers);
public sealed record ExamStopPayload(string? ExamId);
public sealed record ExamReportPayload(
    string ExamId,
    string StudentId,
    string StudentName,
    string Title,
    int[] Answers,
    int Score,
    int Total,
    DateTime SubmittedAt,
    bool AutoSubmitted = false);

public sealed record HomeworkPublishPayload(
    string HomeworkId,
    string Title,
    string Description,
    string TargetDirectory,
    DateTime? Deadline);

public sealed record HomeworkSubmitPayload(
    string HomeworkId,
    string StudentId,
    string StudentName,
    string FileName,
    long FileSize,
    DateTime SubmittedAt);

public sealed record HomeworkStopPayload(string? HomeworkId);
public sealed record HomeworkReportPayload(string HomeworkId, string Title, int SubmittedCount, int TotalCount);

// ===== 屏幕批注 =====
/// <summary>
/// 教师端批注笔迹。Action: draw（新增一笔）/ undo（撤销最后一笔）/ clear（清空）/ end（结束批注）。
/// Points 为归一化坐标 [x0,y0,x1,y1,...]，范围 0~1（相对教师主屏）；Thickness 为相对屏幕高度的比例。
/// </summary>
public sealed record AnnotationPayload(string Action, string? Color, double Thickness, double[]? Points);

// ===== 课堂弹幕 / 匿名提问墙 =====
public sealed record DanmakuPayload(string StudentId, string StudentName, string Text, bool Anonymous, DateTime SentAt);

// ===== 防作弊监考 =====
public sealed record ExamAlertPayload(string StudentId, string StudentName, string ExamId, string Kind, string Detail, DateTime At);

// ===== 防逃课严格模式 =====
public sealed record GuardPolicyPayload(bool Enabled);

// ===== 机房高频控制 =====
/// <summary>音量控制：Mute=true 静音，否则按 VolumePercent 设置 0-100。</summary>
public sealed record AudioVolumePayload(bool Mute, int VolumePercent = 60);
public sealed record SnapshotRequestPayload(string RequestId, string StudentId, string StudentName, string MachineName);
public sealed record SnapshotResultPayload(string RequestId, string StudentId, string StudentName, string MachineName, string FileName);

public static class JsonHelper
{
    public static T? FromPayload<T>(string? payload) where T : class
    {
        if (string.IsNullOrWhiteSpace(payload)) return null;
        try { return System.Text.Json.JsonSerializer.Deserialize<T>(payload, Protocol.JsonOptions); }
        catch { return null; }
    }

    public static string ToPayload<T>(T value)
        => System.Text.Json.JsonSerializer.Serialize(value, Protocol.JsonOptions);
}

public static class FileTransferHelper
{
    public const int ChunkSize = 64 * 1024;
    public const int ThumbnailWidth = 320;
    public const int ThumbnailHeight = 180;

    public static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new System.Text.StringBuilder(name.Length);
        foreach (var c in name) sb.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
        var result = sb.ToString().Trim().TrimEnd('.');
        return string.IsNullOrEmpty(result) ? "unnamed" : result;
    }

    public static string GetSafeRelativePath(string path)
    {
        var parts = path.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries);
        var safe = new List<string>();
        foreach (var part in parts)
        {
            if (part == ".." || part == ".") continue;
            safe.Add(SanitizeFileName(part));
        }
        return safe.Count == 0 ? "unnamed" : Path.Combine(safe.ToArray());
    }
}
