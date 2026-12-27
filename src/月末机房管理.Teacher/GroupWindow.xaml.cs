using System.Windows;
using System.Windows.Input;
using 月末机房管理.Core;

namespace 月末机房管理.Teacher;

public partial class GroupWindow : Window
{
    private readonly TeacherServer _server;
    private readonly IEnumerable<StudentSession> _sessions;
    private readonly Dictionary<string, List<string>> _groupChats = new();
    private readonly List<(string Group, string From, string Text)> _chatHistory = new();
    private string _selectedGroup = "";

    public GroupWindow(TeacherServer server, IEnumerable<StudentSession> sessions)
    {
        InitializeComponent();
        _server = server;
        _sessions = sessions;
        _server.GroupChatReceived += OnGroupChatReceived;
        Closed += (_, _) => _server.GroupChatReceived -= OnGroupChatReceived;
        RefreshGroups();
    }

    private void OnGroupChatReceived(GroupChatPayload payload) => Dispatcher.BeginInvoke(() =>
    {
        if (!_groupChats.TryGetValue(payload.GroupName, out var list))
        {
            list = new List<string>();
            _groupChats[payload.GroupName] = list;
        }
        list.Add($"{payload.From}：{payload.Text}");
        _chatHistory.Add((payload.GroupName, payload.From, payload.Text));
        if (payload.GroupName == _selectedGroup) RefreshChat();
    });

    private void RefreshGroups()
    {
        GroupList.Items.Clear();
        if (_server.CurrentGroups.Count == 0)
        {
            GroupList.Items.Add("尚未分组");
            StatusText.Text = "";
            return;
        }
        var total = 0;
        foreach (var kv in _server.CurrentGroups.OrderBy(k => k.Key))
        {
            var names = new List<string>();
            foreach (var id in kv.Value)
            {
                var s = _server.FindSession(id);
                if (s != null) names.Add(s.Info.StudentName);
            }
            total += names.Count;
            GroupList.Items.Add($"{kv.Key}（{names.Count} 人）：{string.Join("、", names)}");
        }
        StatusText.Text = $"共 {_server.CurrentGroups.Count} 组，{total} 人；主题：{(_server.CurrentGroupTopic.Length > 0 ? _server.CurrentGroupTopic : "自由讨论")}";
    }

    private void RefreshChat()
    {
        ChatBox.Text = string.Join(Environment.NewLine, _groupChats.TryGetValue(_selectedGroup, out var list) ? list : new List<string>());
        ChatBox.ScrollToEnd();
    }

    private async void BtnAssign_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(CountBox.Text.Trim(), out var count) || count < 1)
        {
            MessageBox.Show(this, "请输入有效的分组数量。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        await _server.AssignGroupsAsync(count, TopicBox.Text.Trim(), ChatCheck.IsChecked == true, FileCheck.IsChecked == true);
        _selectedGroup = "第1组";
        RefreshGroups();
    }

    private async void BtnDissolve_Click(object sender, RoutedEventArgs e)
    {
        await _server.DissolveGroupsAsync();
        _selectedGroup = "";
        RefreshGroups();
    }

    private void GroupList_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (GroupList.SelectedItem is string text && text.Contains('（'))
        {
            _selectedGroup = text[..text.IndexOf('（')];
            RefreshChat();
        }
    }

    private void ChatInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { SendChat(); e.Handled = true; }
    }

    private void BtnChatSend_Click(object sender, RoutedEventArgs e) => SendChat();

    private async void SendChat()
    {
        var text = ChatInput.Text.Trim();
        if (text.Length == 0 || _selectedGroup.Length == 0) return;
        ChatInput.Text = "";
        await _server.SendGroupChatAsync(_selectedGroup, "教师", text);
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();
}
