using System.Collections.ObjectModel;
using System.Windows;
using 月末机房管理.Core;

namespace 月末机房管理.Teacher;

public partial class DemoSelectWindow : Window
{
    private readonly ObservableCollection<StudentSession> _sessions;

    public Guid SelectedClientId { get; private set; }
    public bool AllowControl => ControlCheck.IsChecked == true;

    public DemoSelectWindow(IEnumerable<StudentSession> sessions)
    {
        InitializeComponent();
        _sessions = new ObservableCollection<StudentSession>(sessions.Where(s => s.Info.Online));
        StudentList.ItemsSource = _sessions;
        StudentList.DisplayMemberPath = "Info.StudentName";
        if (_sessions.Count > 0) StudentList.SelectedIndex = 0;
    }

    private void BtnOk_Click(object sender, RoutedEventArgs e)
    {
        if (StudentList.SelectedItem is not StudentSession session)
        {
            MessageBox.Show(this, "请选择一名学生。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        SelectedClientId = session.ClientId;
        DialogResult = true;
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
