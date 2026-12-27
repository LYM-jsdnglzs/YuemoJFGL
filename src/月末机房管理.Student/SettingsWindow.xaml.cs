using System.Windows;
using 月末机房管理.Core;

namespace 月末机房管理.Student;

public partial class SettingsWindow : Window
{
    public string StudentName => NameBox.Text.Trim();
    public string TeacherIp => IpBox.Text.Trim();
    public int Port { get; private set; }
    public string ReceiveDirectory => DirBox.Text.Trim();

    public SettingsWindow(StudentConfigData config)
    {
        InitializeComponent();
        NameBox.Text = config.StudentName;
        IpBox.Text = config.TeacherIp;
        PortBox.Text = config.Port.ToString();
        DirBox.Text = config.ReceiveDirectory;
        Port = config.Port;
    }

    private void BtnBrowse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new System.Windows.Forms.FolderBrowserDialog { SelectedPath = DirBox.Text };
        if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
            DirBox.Text = dialog.SelectedPath;
    }

    private void BtnOk_Click(object sender, RoutedEventArgs e)
    {
        if (StudentName.Length == 0)
        {
            MessageBox.Show(this, "请输入学生姓名。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (!int.TryParse(PortBox.Text.Trim(), out var port) || port < 1 || port > 65535)
        {
            MessageBox.Show(this, "端口号必须在 1-65535 之间。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (TeacherIp.Length > 0 && !System.Net.IPAddress.TryParse(TeacherIp, out _))
        {
            MessageBox.Show(this, "教师端 IP 格式不正确。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (ReceiveDirectory.Length == 0)
        {
            MessageBox.Show(this, "请选择接收目录。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        Port = port;
        DialogResult = true;
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
