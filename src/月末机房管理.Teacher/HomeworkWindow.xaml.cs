using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using 月末机房管理.Core;

namespace 月末机房管理.Teacher;

public partial class HomeworkWindow : Window
{
    private readonly TeacherServer _server;
    private readonly ObservableCollection<SubmitRow> _rows = new();
    private readonly string _submitRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "月末机房管理", "作业提交");
    private string _currentHomeworkId = "";
    private readonly Dictionary<string, string> _filePaths = new();

    public HomeworkWindow(TeacherServer server, IEnumerable<StudentSession> sessions)
    {
        InitializeComponent();
        _server = server;
        SubmitGrid.ItemsSource = _rows;
        _server.HomeworkSubmitted += OnHomeworkSubmitted;
        Closed += (_, _) => _server.HomeworkSubmitted -= OnHomeworkSubmitted;
        Directory.CreateDirectory(_submitRoot);
        Refresh();
    }

    private void OnHomeworkSubmitted(HomeworkSubmitPayload payload, string filePath) => Dispatcher.BeginInvoke(() =>
    {
        _filePaths[payload.StudentId] = filePath;
        Refresh();
    });

    private void Refresh()
    {
        _rows.Clear();
        var hw = _server.ActiveHomework ?? (_currentHomeworkId.Length > 0 ? _server.GetHomework(_currentHomeworkId) : null);
        if (hw == null)
        {
            StatusText.Text = "暂无进行中的作业";
            return;
        }
        foreach (var s in _server.Sessions)
        {
            var sub = hw.Submissions.TryGetValue(s.Info.StudentId, out var x) ? x : null;
            _rows.Add(new SubmitRow(
                s.Info.StudentName,
                sub?.FileName ?? "-",
                sub == null ? "-" : FormatSize(sub.FileSize),
                sub == null ? "-" : sub.SubmittedAt.ToString("yyyy-MM-dd HH:mm:ss"),
                sub == null ? "未提交" : "已提交",
                s.Info.StudentId));
        }
        StatusText.Text = $"《{hw.Payload.Title}》已提交 {hw.Submissions.Count}/{_server.Sessions.Count}";
    }

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        return $"{bytes / 1024.0 / 1024.0:F2} MB";
    }

    private async void BtnPublish_Click(object sender, RoutedEventArgs e)
    {
        if (_server.ActiveHomework != null)
        {
            MessageBox.Show(this, "当前已有进行中的作业，请先结束。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var title = string.IsNullOrWhiteSpace(TitleBox.Text) ? "课堂作业" : TitleBox.Text.Trim();
        DateTime? deadline = null;
        if (!string.IsNullOrWhiteSpace(DeadlineBox.Text))
        {
            if (!DateTime.TryParse(DeadlineBox.Text.Trim(), out var parsed))
            {
                MessageBox.Show(this, "截止时间格式不正确，例如：2026-12-31 18:00", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            deadline = parsed;
        }
        var id = Guid.NewGuid().ToString("N");
        _currentHomeworkId = id;
        var payload = new HomeworkPublishPayload(id, title, DescBox.Text.Trim(), _submitRoot, deadline);
        await _server.PublishHomeworkAsync(payload);
        Refresh();
        StatusText.Text = $"已发布作业《{title}》";
    }

    private async void BtnStop_Click(object sender, RoutedEventArgs e)
    {
        if (_server.ActiveHomework == null)
        {
            MessageBox.Show(this, "当前没有进行中的作业。", "提示");
            return;
        }
        await _server.StopHomeworkAsync();
        Refresh();
    }

    private void BtnOpenDir_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", _submitRoot) { UseShellExecute = true }); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message); }
    }

    private void SubmitGrid_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e) { }

    private void BtnOpenSelected_Click(object sender, RoutedEventArgs e)
    {
        if (SubmitGrid.SelectedItem is not SubmitRow row || row.StudentId.Length == 0)
        {
            MessageBox.Show(this, "请先选择一条提交记录。", "提示");
            return;
        }
        if (!_filePaths.TryGetValue(row.StudentId, out var path) || !File.Exists(path))
        {
            MessageBox.Show(this, "未找到该学生的提交文件。", "提示");
            return;
        }
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message); }
    }

    private void BtnRefresh_Click(object sender, RoutedEventArgs e) => Refresh();
    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();

    private sealed class SubmitRow
    {
        public string StudentName { get; }
        public string FileName { get; }
        public string SizeText { get; }
        public string TimeText { get; }
        public string StateText { get; }
        public string StudentId { get; }

        public SubmitRow(string studentName, string fileName, string sizeText, string timeText, string stateText, string studentId)
        {
            StudentName = studentName;
            FileName = fileName;
            SizeText = sizeText;
            TimeText = timeText;
            StateText = stateText;
            StudentId = studentId;
        }
    }
}
