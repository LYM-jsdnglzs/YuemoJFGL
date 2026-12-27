using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using 月末机房管理.Core;

namespace 月末机房管理.Teacher;

/// <summary>
/// 课堂弹幕墙：置顶悬浮在屏幕上，实时显示学生发来的弹幕/匿名提问。
/// 可拖动标题栏移动位置，可切换“显示真名/匿名”，可清空。
/// </summary>
public partial class DanmakuWallWindow : Window
{
    private readonly TeacherServer _server;
    private readonly ObservableCollection<DanmakuItem> _items = new();
    private readonly List<DanmakuPayload> _raw = new();
    private const int MaxItems = 100;

    public DanmakuWallWindow(TeacherServer server)
    {
        InitializeComponent();
        _server = server;
        DanmakuList.ItemsSource = _items;
        var wa = SystemParameters.WorkArea;
        Height = Math.Min(600, Math.Max(300, wa.Height - 32));
        Left = wa.Right - Width - 16;
        Top = wa.Top + 16;
        _server.DanmakuReceived += OnDanmakuReceived;
        Closed += (_, _) => _server.DanmakuReceived -= OnDanmakuReceived;
        UpdateEmptyHint();
    }

    private void OnDanmakuReceived(DanmakuPayload payload)
    {
        Dispatcher.BeginInvoke(() =>
        {
            _raw.Add(payload);
            while (_raw.Count > MaxItems) _raw.RemoveAt(0);
            Rebuild();
            WallScroll.ScrollToTop();
        });
    }

    private void Rebuild()
    {
        _items.Clear();
        var showRealName = RealNameCheck.IsChecked == true;
        for (var i = _raw.Count - 1; i >= 0; i--)
        {
            var p = _raw[i];
            var anonymous = p.Anonymous && !showRealName;
            _items.Add(new DanmakuItem(
                anonymous ? "匿名同学" : p.StudentName,
                p.Text,
                p.SentAt.ToString("HH:mm:ss"),
                anonymous ? "#FBBF24" : "#93C5FD"));
        }
        CountText.Text = $"共 {_raw.Count} 条";
        UpdateEmptyHint();
    }

    private void UpdateEmptyHint() => EmptyHint.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    private void RealNameCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        Rebuild();
    }

    private void BtnClear_Click(object sender, RoutedEventArgs e)
    {
        _raw.Clear();
        Rebuild();
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private sealed class DanmakuItem
    {
        public string Name { get; }
        public string Text { get; }
        public string Time { get; }
        public Brush NameBrush { get; }

        public DanmakuItem(string name, string text, string time, string colorHex)
        {
            Name = name;
            Text = text;
            Time = time;
            try { NameBrush = (Brush)new BrushConverter().ConvertFromString(colorHex)!; }
            catch { NameBrush = Brushes.LightBlue; }
        }
    }
}
