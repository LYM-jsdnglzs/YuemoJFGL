using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using 月末机房管理.Core;

namespace 月末机房管理.Teacher;

public partial class ExamWindow : Window
{
    private readonly TeacherServer _server;
    private readonly ObservableCollection<ScoreRow> _rows = new();
    private readonly ObservableCollection<AlertRow> _alertRows = new();
    private string _currentExamId = "";
    private ExamStartPayload? _payload;
    private readonly string[] _sampleQuestions =
    {
        "计算机中存储容量的基本单位是？",
        "以下哪一项属于输出设备？",
        "Windows 中复制文件的快捷键是？",
        "互联网的基础协议是？",
        "计算机断电后，数据会丢失的存储器是？",
    };
    private readonly string[] _sampleChoices =
    {
        "字节|位|千字节|兆字节",
        "键盘|鼠标|显示器|扫描仪",
        "Ctrl+C|Ctrl+V|Ctrl+X|Ctrl+Z",
        "IP|HTTP|FTP|SMTP",
        "硬盘|U盘|内存|光盘",
    };
    private readonly int[] _sampleAnswers = { 0, 2, 0, 0, 2 };

    public ExamWindow(TeacherServer server, IEnumerable<StudentSession> sessions)
    {
        InitializeComponent();
        _server = server;
        ScoreGrid.ItemsSource = _rows;
        AlertGrid.ItemsSource = _alertRows;
        _server.ExamSubmitted += OnExamSubmitted;
        _server.ExamAlertReceived += OnExamAlertReceived;
        Closed += (_, _) =>
        {
            _server.ExamSubmitted -= OnExamSubmitted;
            _server.ExamAlertReceived -= OnExamAlertReceived;
        };
        QuestionsBox.Text = BuildSamplePaper();
        RefreshScores();
        RefreshAlerts();
    }

    private void OnExamAlertReceived(ExamAlertPayload payload) => Dispatcher.BeginInvoke(() =>
    {
        if (_server.ActiveExam != null && payload.ExamId != _server.ActiveExam.Payload.ExamId) return;
        _alertRows.Insert(0, new AlertRow(payload.At.ToString("HH:mm:ss"), payload.StudentName, payload.Kind, payload.Detail));
        AlertCountText.Text = $"共 {_alertRows.Count} 条";
    });

    private void RefreshAlerts()
    {
        _alertRows.Clear();
        var exam = _server.ActiveExam ?? (_currentExamId.Length > 0 ? _server.GetExam(_currentExamId) : null);
        if (exam != null)
        {
            foreach (var a in exam.Alerts.Reverse())
                _alertRows.Add(new AlertRow(a.At.ToString("HH:mm:ss"), a.StudentName, a.Kind, a.Detail));
        }
        AlertCountText.Text = $"共 {_alertRows.Count} 条";
    }

    private string BuildSamplePaper()
    {
        var sb = new StringBuilder();
        for (var i = 0; i < _sampleQuestions.Length; i++)
        {
            sb.AppendLine($"题目：{_sampleQuestions[i]}");
            sb.AppendLine($"选项：{_sampleChoices[i]}");
            sb.AppendLine($"答案：{(char)('A' + _sampleAnswers[i])}");
            sb.AppendLine();
        }
        return sb.ToString();
    }

    private void OnExamSubmitted(ExamReportPayload payload) => Dispatcher.BeginInvoke(RefreshScores);

    private void RefreshScores()
    {
        _rows.Clear();
        var exam = _server.ActiveExam ?? (_currentExamId.Length > 0 ? _server.GetExam(_currentExamId) : null);
        if (exam == null)
        {
            StatusText.Text = "暂无进行中的考试";
            return;
        }
        foreach (var s in _server.Sessions)
        {
            var report = exam.Reports.TryGetValue(s.Info.StudentId, out var r) ? r : null;
            _rows.Add(new ScoreRow(
                s.Info.StudentName,
                report == null ? "未提交" : $"{report.Score}/{report.Total}",
                report == null ? "-" : report.SubmittedAt.ToString("HH:mm:ss"),
                report == null ? "等待提交" : "已提交"));
        }
        StatusText.Text = $"《{exam.Payload.Title}》已提交 {exam.Reports.Count}/{_server.Sessions.Count}";
    }

    private (string[] Questions, string[] Choices, int[] Answers) ParsePaper()
    {
        var text = QuestionsBox.Text.Trim();
        if (text.Length == 0) return (_sampleQuestions, _sampleChoices, _sampleAnswers);
        var questions = new List<string>();
        var choices = new List<string>();
        var answers = new List<int>();
        string? currentQ = null;
        string? currentC = null;
        var currentA = -1;
        var linePattern = new Regex(@"^(题目|题干|选项|答案)[:：]\s*(.*)$");
        void Flush()
        {
            if (currentQ != null)
            {
                questions.Add(currentQ);
                choices.Add(currentC ?? "A|B|C|D");
                answers.Add(currentA >= 0 ? currentA : 0);
            }
        }
        foreach (var raw in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            var m = linePattern.Match(line);
            if (m.Success)
            {
                var kind = m.Groups[1].Value;
                var value = m.Groups[2].Value.Trim();
                if (kind == "题目" || kind == "题干")
                {
                    Flush();
                    currentQ = value;
                    currentC = null;
                    currentA = -1;
                }
                else if (kind == "选项")
                {
                    currentC = value;
                }
                else if (kind == "答案")
                {
                    var v = value.Trim().ToUpperInvariant();
                    currentA = v.Length > 0 && v[0] >= 'A' && v[0] <= 'Z' ? v[0] - 'A' : -1;
                }
            }
            else if (currentQ == null)
            {
                currentQ = line;
                currentC = null;
                currentA = -1;
            }
            else if (currentC == null)
            {
                currentC = line;
            }
        }
        Flush();
        if (questions.Count == 0) return (_sampleQuestions, _sampleChoices, _sampleAnswers);
        return (questions.ToArray(), choices.ToArray(), answers.ToArray());
    }

    private async void BtnPublish_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(DurationBox.Text.Trim(), out var minutes) || minutes < 1 || minutes > 600)
        {
            MessageBox.Show(this, "考试时长必须在 1-600 分钟之间。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (_server.ActiveExam != null)
        {
            MessageBox.Show(this, "当前已有进行中的考试，请先结束。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var (questions, choices, answers) = ParsePaper();
        var payload = new ExamStartPayload(
            Guid.NewGuid().ToString("N"),
            string.IsNullOrWhiteSpace(TitleBox.Text) ? "在线考试" : TitleBox.Text.Trim(),
            minutes, questions, choices, answers, ShuffleCheck.IsChecked == true);
        _payload = payload;
        _currentExamId = payload.ExamId;
        await _server.StartExamAsync(payload);
        RefreshScores();
        RefreshAlerts();
        StatusText.Text = $"已发布《{payload.Title}》，共 {questions.Length} 题";
    }

    private async void BtnStop_Click(object sender, RoutedEventArgs e)
    {
        if (_server.ActiveExam == null)
        {
            MessageBox.Show(this, "当前没有进行中的考试。", "提示");
            return;
        }
        await _server.StopExamAsync();
        RefreshScores();
    }

    private void BtnExport_Click(object sender, RoutedEventArgs e)
    {
        var exam = _server.ActiveExam ?? _server.GetExam(_currentExamId);
        if (exam == null)
        {
            MessageBox.Show(this, "没有可导出的考试。", "提示");
            return;
        }
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "导出成绩",
            FileName = $"考试成绩_{exam.Payload.Title}_{DateTime.Now:yyyyMMdd_HHmm}.csv",
            Filter = "CSV 文件 (*.csv)|*.csv",
        };
        if (dialog.ShowDialog(this) != true) return;
        var sb = new StringBuilder();
        sb.AppendLine("学生姓名,得分,总分,提交时间");
        foreach (var s in _server.Sessions)
        {
            if (exam.Reports.TryGetValue(s.Info.StudentId, out var r))
                sb.AppendLine($"{s.Info.StudentName},{r.Score},{r.Total},{r.SubmittedAt:yyyy-MM-dd HH:mm:ss}");
            else
                sb.AppendLine($"{s.Info.StudentName},未提交,{exam.Payload.Questions.Length},");
        }
        File.WriteAllText(dialog.FileName, sb.ToString(), new UTF8Encoding(true));
        MessageBox.Show(this, "成绩已导出：" + dialog.FileName, "导出成功", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void BtnImport_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = "导入试卷", Filter = "文本文件 (*.txt)|*.txt|所有文件 (*.*)|*.*" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            QuestionsBox.Text = File.ReadAllText(dialog.FileName, Encoding.UTF8);
            StatusText.Text = "试卷已导入：" + Path.GetFileName(dialog.FileName);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "导入失败：" + ex.Message, "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();

    private sealed class ScoreRow
    {
        public string StudentName { get; }
        public string ScoreText { get; }
        public string TimeText { get; }
        public string StateText { get; }

        public ScoreRow(string studentName, string scoreText, string timeText, string stateText)
        {
            StudentName = studentName;
            ScoreText = scoreText;
            TimeText = timeText;
            StateText = stateText;
        }
    }

    private sealed class AlertRow
    {
        public string TimeText { get; }
        public string StudentName { get; }
        public string Kind { get; }
        public string Detail { get; }

        public AlertRow(string timeText, string studentName, string kind, string detail)
        {
            TimeText = timeText;
            StudentName = studentName;
            Kind = kind;
            Detail = detail;
        }
    }
}
