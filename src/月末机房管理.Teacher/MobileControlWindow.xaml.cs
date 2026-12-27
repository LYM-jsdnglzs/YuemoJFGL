using System.Windows;
using System.Windows.Controls;
using 月末机房管理.Core;

namespace 月末机房管理.Teacher;

public partial class MobileControlWindow : Window
{
    private readonly MobileWebServer _web;
    private bool _loading;

    public MobileControlWindow(MobileWebServer web)
    {
        InitializeComponent();
        _web = web;
        _loading = true;
        PinBox.Text = _web.Pin;
        _loading = false;
        RefreshState();
    }

    private void RefreshState()
    {
        AddressList.ItemsSource = MobileWebServer.GetLocalAddresses()
            .Select(ip => $"http://{ip}:{_web.Port}/")
            .ToList();
        StatusText.Text = _web.IsRunning
            ? $"● 服务运行中 · 端口 {_web.Port}（手机与教师机需在同一局域网）"
            : "● 服务未启动，点击下方“启动服务”";
        BtnToggle.Content = _web.IsRunning ? "停止服务" : "启动服务";
        PinStateText.Text = _web.PinEnabled ? $"已启用 · 口令 {_web.Pin}" : "未启用口令";
    }

    private void PinBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loading) return;
        // 只允许输入数字，最多 4 位
        var digits = new string(PinBox.Text.Where(char.IsDigit).Take(4).ToArray());
        if (digits != PinBox.Text)
        {
            var caret = PinBox.CaretIndex;
            PinBox.Text = digits;
            PinBox.CaretIndex = Math.Min(caret, digits.Length);
        }
    }

    private void BtnSavePin_Click(object sender, RoutedEventArgs e)
    {
        var pin = TeacherConfig.NormalizePin(PinBox.Text);
        if (pin.Length != 4)
        {
            MessageBox.Show(this, "口令必须是 4 位数字，例如 2580。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        _web.Pin = pin;
        SavePinToConfig(pin);
        RefreshState();
        StatusText.Text = "口令已保存，之前登录的手机需要重新输入口令";
    }

    private void BtnClearPin_Click(object sender, RoutedEventArgs e)
    {
        _web.Pin = "";
        _loading = true;
        PinBox.Text = "";
        _loading = false;
        SavePinToConfig("");
        RefreshState();
        StatusText.Text = "已清除口令，手机打开页面可直接进入控制台";
    }

    private void SavePinToConfig(string pin)
    {
        var (port, discovery, _) = TeacherConfig.Load();
        TeacherConfig.SaveIfChanged(TeacherConfig.Serialize(port, discovery, pin));
    }

    private void BtnToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_web.IsRunning) _web.Stop();
        else _web.Start();
        RefreshState();
    }

    private void BtnCopy_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var first = MobileWebServer.GetLocalAddresses().FirstOrDefault() ?? "127.0.0.1";
            Clipboard.SetText($"http://{first}:{_web.Port}/");
            StatusText.Text = "已复制地址到剪贴板，发给手机浏览器打开即可";
        }
        catch (Exception ex)
        {
            StatusText.Text = "复制失败：" + ex.Message;
        }
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();
}
