using System.Windows;

namespace 月末机房管理.Teacher;

public partial class InternetPolicyWindow : Window
{
    private readonly TeacherServer _server;

    public InternetPolicyWindow(TeacherServer server)
    {
        InitializeComponent();
        _server = server;
        BlockCheck.IsChecked = _server.InternetBlocked;
        HostsBox.Text = string.Join(Environment.NewLine, _server.InternetCustomHosts);
    }

    private async void BtnApply_Click(object sender, RoutedEventArgs e)
    {
        var hosts = HostsBox.Text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(h => h.Trim()).Where(h => h.Length > 0).ToArray();
        await _server.SetInternetPolicyAsync(BlockCheck.IsChecked == true, hosts);
        StatusText.Text = BlockCheck.IsChecked == true ? "已下发上网限制策略" : "已下发解除限制策略";
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e) => Close();
}
