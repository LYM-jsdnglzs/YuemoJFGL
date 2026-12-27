using System.Windows;

namespace 月末机房管理.Student;

/// <summary>
/// 强制全屏的锁屏窗口：全屏置顶、不可关闭，只有教师解锁（或 L+Y+M 后门退出进程）才能解除。
/// </summary>
public partial class LockWindow : Window
{
    private readonly FullscreenKeeper _keeper;

    public LockWindow(string? reason)
    {
        InitializeComponent();
        ReasonText.Text = string.IsNullOrWhiteSpace(reason) ? "请认真听讲，等待教师解锁" : reason;
        _keeper = new FullscreenKeeper(this);
    }

    public void SetReason(string? reason)
        => ReasonText.Text = string.IsNullOrWhiteSpace(reason) ? "请认真听讲，等待教师解锁" : reason;

    public void ForceClose() => _keeper.ForceClose();
}
