using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using 月末机房管理.Core;

namespace 月末机房管理.Teacher;

/// <summary>
/// 全屏透明批注层：教师在屏幕上圈画，笔迹以归一化坐标实时同步到所有学生端的广播画面上。
/// 支持画笔 / 直线 / 矩形 / 颜色 / 粗细 / 撤销 / 清空。
/// </summary>
public partial class AnnotationWindow : Window
{
    private readonly TeacherServer _server;
    private readonly List<Shape> _strokes = new();
    private readonly List<Point> _activePoints = new();
    private Shape? _activeShape;
    private Point _startPoint;
    private bool _drawing;
    private string _tool = "pen";
    private string _colorHex = "#EF4444";
    private double _thickness = 6;
    private bool _endSent;

    public AnnotationWindow(TeacherServer server)
    {
        InitializeComponent();
        _server = server;
        Left = 0;
        Top = 0;
        Width = SystemParameters.PrimaryScreenWidth;
        Height = SystemParameters.PrimaryScreenHeight;
        UpdateToolVisuals();
        Closed += (_, _) => SendEnd();
    }

    private void UpdateToolVisuals()
    {
        foreach (var btn in new[] { BtnPen, BtnLine, BtnRect })
            btn.Background = (Brush)new BrushConverter().ConvertFromString((string)btn.Tag == _tool ? "#2563EB" : "#334155")!;
        foreach (var btn in new[] { BtnRed, BtnYellow, BtnBlue, BtnGreen, BtnWhite })
            btn.BorderBrush = (Brush)new BrushConverter().ConvertFromString((string)btn.Tag == _colorHex ? "#FFFFFF" : "#64748B")!;
        foreach (var btn in new[] { BtnThin, BtnMid, BtnThick })
            btn.Background = (Brush)new BrushConverter().ConvertFromString(double.Parse((string)btn.Tag) == _thickness ? "#2563EB" : "#334155")!;
    }

    private void BtnTool_Click(object sender, RoutedEventArgs e)
    {
        _tool = (string)((Button)sender).Tag;
        UpdateToolVisuals();
    }

    private void BtnColor_Click(object sender, RoutedEventArgs e)
    {
        _colorHex = (string)((Button)sender).Tag;
        UpdateToolVisuals();
    }

    private void BtnThickness_Click(object sender, RoutedEventArgs e)
    {
        _thickness = double.Parse((string)((Button)sender).Tag);
        UpdateToolVisuals();
    }

    private void BtnUndo_Click(object sender, RoutedEventArgs e)
    {
        if (_strokes.Count == 0) return;
        var last = _strokes[^1];
        _strokes.RemoveAt(_strokes.Count - 1);
        DrawCanvas.Children.Remove(last);
        Send("undo", null, 0, null);
    }

    private void BtnClear_Click(object sender, RoutedEventArgs e)
    {
        if (_strokes.Count == 0 && DrawCanvas.Children.Count == 0) return;
        ClearLocal();
        Send("clear", null, 0, null);
    }

    private void BtnExit_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) Close();
    }

    private void ClearLocal()
    {
        foreach (var s in _strokes) DrawCanvas.Children.Remove(s);
        _strokes.Clear();
    }

    private void SendEnd()
    {
        if (_endSent) return;
        _endSent = true;
        ClearLocal();
        Send("end", null, 0, null);
    }

    private void Send(string action, string? color, double thickness, double[]? points)
    {
        try { _ = _server.SendAnnotationAsync(new AnnotationPayload(action, color, thickness, points)); } catch { }
    }

    // ================= 绘制 =================
    private Brush CurrentBrush()
    {
        try { return (Brush)new BrushConverter().ConvertFromString(_colorHex)!; }
        catch { return Brushes.Red; }
    }

    private void DrawCanvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var p = e.GetPosition(DrawCanvas);
        _startPoint = p;
        _drawing = true;
        _activePoints.Clear();
        var brush = CurrentBrush();
        switch (_tool)
        {
            case "line":
                _activeShape = new Line
                {
                    X1 = p.X, Y1 = p.Y, X2 = p.X, Y2 = p.Y,
                    Stroke = brush, StrokeThickness = _thickness,
                    StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
                    IsHitTestVisible = false,
                };
                break;
            case "rect":
                _activeShape = new Rectangle
                {
                    Stroke = brush, StrokeThickness = _thickness, Width = 0, Height = 0,
                    IsHitTestVisible = false,
                };
                Canvas.SetLeft(_activeShape, p.X);
                Canvas.SetTop(_activeShape, p.Y);
                break;
            default:
                _activeShape = new Polyline
                {
                    Stroke = brush, StrokeThickness = _thickness,
                    StrokeLineJoin = PenLineJoin.Round,
                    StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
                    IsHitTestVisible = false,
                };
                _activePoints.Add(p);
                ((Polyline)_activeShape).Points.Add(p);
                break;
        }
        DrawCanvas.Children.Add(_activeShape);
        DrawCanvas.CaptureMouse();
        e.Handled = true;
    }

    private void DrawCanvas_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_drawing || _activeShape == null) return;
        var p = e.GetPosition(DrawCanvas);
        switch (_tool)
        {
            case "line":
                var line = (Line)_activeShape;
                line.X2 = p.X;
                line.Y2 = p.Y;
                break;
            case "rect":
                var rect = (Rectangle)_activeShape;
                var x = Math.Min(_startPoint.X, p.X);
                var y = Math.Min(_startPoint.Y, p.Y);
                Canvas.SetLeft(rect, x);
                Canvas.SetTop(rect, y);
                rect.Width = Math.Abs(p.X - _startPoint.X);
                rect.Height = Math.Abs(p.Y - _startPoint.Y);
                break;
            default:
                if (_activePoints.Count > 0)
                {
                    var last = _activePoints[^1];
                    if (Math.Abs(p.X - last.X) + Math.Abs(p.Y - last.Y) < 1.5) return;
                }
                _activePoints.Add(p);
                ((Polyline)_activeShape).Points.Add(p);
                break;
        }
    }

    private void DrawCanvas_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        FinishStroke();
    }

    private void FinishStroke()
    {
        if (!_drawing || _activeShape == null) return;
        _drawing = false;
        if (DrawCanvas.IsMouseCaptured) DrawCanvas.ReleaseMouseCapture();
        var shape = _activeShape;
        _activeShape = null;
        double[]? normalized = null;

        var cw = DrawCanvas.ActualWidth > 0 ? DrawCanvas.ActualWidth : Width;
        var ch = DrawCanvas.ActualHeight > 0 ? DrawCanvas.ActualHeight : Height;
        if (cw <= 0 || ch <= 0) { DrawCanvas.Children.Remove(shape); return; }

        switch (_tool)
        {
            case "line":
                var line = (Line)shape;
                if (Math.Abs(line.X2 - line.X1) + Math.Abs(line.Y2 - line.Y1) < 4)
                {
                    DrawCanvas.Children.Remove(shape);
                    return;
                }
                normalized = new[] { line.X1 / cw, line.Y1 / ch, line.X2 / cw, line.Y2 / ch };
                break;
            case "rect":
                var rect = (Rectangle)shape;
                if (rect.Width < 4 || rect.Height < 4)
                {
                    DrawCanvas.Children.Remove(shape);
                    return;
                }
                var left = Canvas.GetLeft(rect);
                var top = Canvas.GetTop(rect);
                var right = left + rect.Width;
                var bottom = top + rect.Height;
                normalized = new[]
                {
                    left / cw, top / ch,
                    right / cw, top / ch,
                    right / cw, bottom / ch,
                    left / cw, bottom / ch,
                    left / cw, top / ch,
                };
                break;
            default:
                if (_activePoints.Count < 2)
                {
                    DrawCanvas.Children.Remove(shape);
                    return;
                }
                var pts = new List<double>(_activePoints.Count * 2);
                foreach (var pt in _activePoints)
                {
                    pts.Add(pt.X / cw);
                    pts.Add(pt.Y / ch);
                }
                normalized = pts.ToArray();
                break;
        }

        _strokes.Add(shape);
        Send("draw", _colorHex, _thickness / ch, normalized);
    }

    private void DrawCanvas_MouseLeave(object sender, MouseEventArgs e)
    {
        // 鼠标移出画布（如移到工具栏）时结束当前笔画，避免笔画一直粘在鼠标上
        if (_drawing && _activeShape != null) FinishStroke();
    }
}
