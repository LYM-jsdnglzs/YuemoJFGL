using System.Windows;

namespace 月末机房管理.Teacher;

public partial class MessageWindow : Window
{
    public string MessageText => InputBox.Text.Trim();
    public string TitleText => string.IsNullOrWhiteSpace(TitleBox.Text) ? "教师消息" : TitleBox.Text.Trim();

    public MessageWindow()
    {
        InitializeComponent();
        Loaded += (_, _) => InputBox.Focus();
    }

    public MessageWindow(string windowTitle, string defaultMessage, string contentLabel)
    {
        InitializeComponent();
        Title = windowTitle;
        HeaderText.Text = windowTitle;
        ContentLabel.Text = contentLabel;
        InputBox.Text = defaultMessage;
        Loaded += (_, _) => InputBox.Focus();
    }

    private void BtnOk_Click(object sender, RoutedEventArgs e)
    {
        if (MessageText.Length == 0)
        {
            MessageBox.Show(this, "请输入消息内容。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        DialogResult = true;
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
