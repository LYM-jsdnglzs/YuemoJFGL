using System.Windows;

namespace 月末机房管理.Teacher;

public partial class FileDistributeWindow : Window
{
    public string TargetDirectory => string.IsNullOrWhiteSpace(DirBox.Text) ? "文件分发" : DirBox.Text.Trim();

    public FileDistributeWindow(string filePath)
    {
        InitializeComponent();
        FileText.Text = filePath;
    }

    private void BtnOk_Click(object sender, RoutedEventArgs e) => DialogResult = true;
    private void BtnCancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
