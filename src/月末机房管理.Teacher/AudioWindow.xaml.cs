using System.Windows;
using 月末机房管理.Core;

namespace 月末机房管理.Teacher;

/// <summary>机房音量控制：全体/选中学生机静音、解除静音、设置统一音量。</summary>
public partial class AudioWindow : Window
{
    private readonly TeacherServer _server;
    private readonly List<Guid> _targets;
    private readonly string _targetLabel;

    public AudioWindow(TeacherServer server, List<Guid> targets, string targetLabel)
    {
        InitializeComponent();
        _server = server;
        _targets = targets;
        _targetLabel = targetLabel;
        TargetText.Text = $"操作对象：{_targetLabel}（共 {targets.Count} 台在线）";
        VolumeText.Text = $"{(int)VolumeSlider.Value}%";
    }

    private async Task ApplyAsync(bool mute, int volume)
    {
        BtnMute.IsEnabled = false;
        BtnUnmute.IsEnabled = false;
        BtnApply.IsEnabled = false;
        try
        {
            await _server.SendAudioVolumeAsync(_targets, mute, volume);
            StatusText.Text = mute
                ? $"已向 {_targetLabel} 下发静音指令"
                : $"已向 {_targetLabel} 下发音量 {volume}% 指令";
        }
        catch (Exception ex)
        {
            StatusText.Text = "操作失败：" + ex.Message;
        }
        finally
        {
            BtnMute.IsEnabled = true;
            BtnUnmute.IsEnabled = true;
            BtnApply.IsEnabled = true;
        }
    }

    private async void BtnMute_Click(object sender, RoutedEventArgs e) => await ApplyAsync(true, (int)VolumeSlider.Value);

    private async void BtnUnmute_Click(object sender, RoutedEventArgs e) => await ApplyAsync(false, (int)VolumeSlider.Value);

    private async void BtnApply_Click(object sender, RoutedEventArgs e) => await ApplyAsync(false, (int)VolumeSlider.Value);

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (VolumeText != null) VolumeText.Text = $"{(int)e.NewValue}%";
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();
}
