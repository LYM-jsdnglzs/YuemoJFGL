using System.Windows;
using 月末机房管理.Core;

namespace 月末机房管理.Teacher;

public partial class PowerWindow : Window
{
    public PowerActionKind Action => ShutdownRadio.IsChecked == true ? PowerActionKind.Shutdown
        : RestartRadio.IsChecked == true ? PowerActionKind.Restart : PowerActionKind.LogOff;
    public int DelaySeconds { get; private set; } = 5;

    public PowerWindow() => InitializeComponent();

    private void BtnOk_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(DelayBox.Text.Trim(), out var delay) || delay < 0 || delay > 600)
        {
            MessageBox.Show(this, "延迟必须在 0-600 秒之间。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        DelaySeconds = delay;
        DialogResult = true;
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
