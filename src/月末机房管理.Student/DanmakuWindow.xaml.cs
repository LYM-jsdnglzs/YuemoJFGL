using System.Windows;
using System.Windows.Input;

namespace 月末机房管理.Student;

public partial class DanmakuWindow : Window
{
    public string MessageText => InputBox.Text.Trim();
    public bool Anonymous => AnonymousCheck.IsChecked == true;

    public DanmakuWindow()
    {
        InitializeComponent();
        Loaded += (_, _) => InputBox.Focus();
    }

    private void BtnOk_Click(object sender, RoutedEventArgs e)
    {
        if (MessageText.Length == 0)
        {
            MessageBox.Show(this, "请输入要发送的内容。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        DialogResult = true;
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private void InputBox_KeyDown(object sender, KeyEventArgs e)
    {
        // Ctrl+Enter 发送
        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            BtnOk_Click(sender, e);
            e.Handled = true;
        }
    }
}
