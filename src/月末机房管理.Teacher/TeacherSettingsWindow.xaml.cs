using System.Windows;
using System.Windows.Controls;
using 月末机房管理.Core;

namespace 月末机房管理.Teacher;

public partial class TeacherSettingsWindow : Window
{
    public int Port { get; private set; }
    public int DiscoveryPort { get; private set; }
    public bool UseMulticast { get; private set; } = true;

    public TeacherSettingsWindow(int port, int discoveryPort, bool useMulticast = true)
    {
        InitializeComponent();
        Port = port;
        DiscoveryPort = discoveryPort;
        UseMulticast = useMulticast;
        PortBox.Text = port.ToString();
        DiscoveryBox.Text = discoveryPort.ToString();
        BroadcastModeBox.SelectedIndex = useMulticast ? 0 : 1;
    }

    private void BtnOk_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(PortBox.Text.Trim(), out var port) || port < 1 || port > 65535)
        {
            MessageBox.Show(this, "服务端口必须在 1-65535 之间。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (!int.TryParse(DiscoveryBox.Text.Trim(), out var discovery) || discovery < 1 || discovery > 65535)
        {
            MessageBox.Show(this, "发现端口必须在 1-65535 之间。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        Port = port;
        DiscoveryPort = discovery;
        UseMulticast = (BroadcastModeBox.SelectedItem as ComboBoxItem)?.Tag as string != "unicast";
        // 保留已保存的手机遥控口令，避免改端口时被清空
        var (_, _, pin) = TeacherConfig.Load();
        TeacherConfig.SaveIfChanged(TeacherConfig.Serialize(port, discovery, pin, UseMulticast));
        DialogResult = true;
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
