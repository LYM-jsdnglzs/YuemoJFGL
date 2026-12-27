using System.Windows;

namespace 月末机房管理.Student;

public partial class HandRaiseWindow : Window
{
    public string MessageText => string.IsNullOrWhiteSpace(MessageBox.Text) ? "老师，我有问题" : MessageBox.Text.Trim();

    public HandRaiseWindow()
    {
        InitializeComponent();
        Loaded += (_, _) => MessageBox.Focus();
    }

    private void BtnOk_Click(object sender, RoutedEventArgs e) => DialogResult = true;
    private void BtnCancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
