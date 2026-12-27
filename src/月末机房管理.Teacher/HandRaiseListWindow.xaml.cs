using System.Windows;
using 月末机房管理.Core;

namespace 月末机房管理.Teacher;

public partial class HandRaiseListWindow : Window
{
    private readonly List<HandRaisePayload> _raises;
    private readonly IEnumerable<StudentSession> _sessions;
    private readonly TeacherServer _server;

    public HandRaiseListWindow(List<HandRaisePayload> raises, IEnumerable<StudentSession> sessions, TeacherServer server)
    {
        InitializeComponent();
        _raises = raises;
        _sessions = sessions;
        _server = server;
        Refresh();
    }

    private void Refresh()
    {
        RaiseList.Items.Clear();
        if (_raises.Count == 0)
        {
            RaiseList.Items.Add("暂无学生举手");
            return;
        }
        foreach (var r in _raises)
        {
            var session = _sessions.FirstOrDefault(s => s.Info.StudentId == r.StudentId);
            var name = session?.Info.StudentName ?? r.StudentId;
            RaiseList.Items.Add(new RaiseItem(r, name));
        }
        RaiseList.DisplayMemberPath = "Display";
    }

    private void BtnReply_Click(object sender, RoutedEventArgs e)
    {
        if (RaiseList.SelectedItem is not RaiseItem item)
        {
            MessageBox.Show(this, "请先选择一条举手请求。", "提示");
            return;
        }
        var clientId = _server.FindClientIdByStudentId(item.Payload.StudentId);
        if (clientId == null)
        {
            MessageBox.Show(this, "该学生已离线。", "提示");
            return;
        }
        var win = new MessageWindow { Owner = this };
        if (win.ShowDialog() != true) return;
        _ = _server.SendMessageAsync(new[] { clientId.Value }, win.MessageText, win.TitleText);
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();

    private sealed class RaiseItem
    {
        public HandRaisePayload Payload { get; }
        public string Display { get; }

        public RaiseItem(HandRaisePayload payload, string name)
        {
            Payload = payload;
            Display = $"{name}：{payload.Message}";
        }
    }
}
