using System.Collections.ObjectModel;
using System.Windows;
using 月末机房管理.Core;

namespace 月末机房管理.Teacher;

public partial class RollCallWindow : Window
{
    private readonly TeacherServer _server;
    private readonly ObservableCollection<RollRow> _rows = new();

    public RollCallWindow(TeacherServer server, IEnumerable<StudentSession> sessions)
    {
        InitializeComponent();
        _server = server;
        Grid.ItemsSource = _rows;
        _server.RollCallReported += OnReported;
        Closed += (_, _) => _server.RollCallReported -= OnReported;
        Refresh();
    }

    private void OnReported(RollCallReportPayload payload) => Dispatcher.BeginInvoke(Refresh);

    private void Refresh()
    {
        var session = _server.ActiveRollCall;
        _rows.Clear();
        var present = 0;
        var absent = 0;
        var pending = 0;
        foreach (var s in _server.Sessions)
        {
            var result = session?.Results.TryGetValue(s.Info.StudentId, out var r) == true ? r : null;
            var text = result == null ? "待响应" : (result.Present ? "在座" : "缺席");
            if (result != null) { if (result.Present) present++; else absent++; } else pending++;
            _rows.Add(new RollRow(s.Info.StudentName, s.Info.MachineName, text));
        }
        SummaryText.Text = $"在座 {present} 人 · 缺席 {absent} 人 · 待响应 {pending} 人";
    }

    private async void BtnStart_Click(object sender, RoutedEventArgs e)
    {
        await _server.AskRollCallAsync();
        Refresh();
    }

    private void BtnRefresh_Click(object sender, RoutedEventArgs e) => Refresh();

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();

    private sealed class RollRow
    {
        public string StudentName { get; }
        public string MachineName { get; }
        public string Result { get; }

        public RollRow(string studentName, string machineName, string result)
        {
            StudentName = studentName;
            MachineName = machineName;
            Result = result;
        }
    }
}
