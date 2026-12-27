using System.Windows;

namespace 月末机房管理.Teacher;

public partial class CommandWindow : Window
{
    public string CommandText => CommandBox.Text.Trim();
    public int TimeoutSeconds { get; private set; } = 20;

    public CommandWindow()
    {
        InitializeComponent();
        Loaded += (_, _) => CommandBox.Focus();
    }

    private void BtnOk_Click(object sender, RoutedEventArgs e)
    {
        if (CommandText.Length == 0)
        {
            MessageBox.Show(this, "请输入要执行的命令。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (!int.TryParse(TimeoutBox.Text.Trim(), out var timeout) || timeout < 1 || timeout > 600)
        {
            MessageBox.Show(this, "超时时间必须在 1-600 秒之间。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        TimeoutSeconds = timeout;
        DialogResult = true;
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
