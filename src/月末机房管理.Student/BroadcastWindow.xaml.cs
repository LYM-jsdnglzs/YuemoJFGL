using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using 月末机房管理.Core;
using Ellipse = System.Windows.Shapes.Ellipse;
using Polyline = System.Windows.Shapes.Polyline;

namespace 月末机房管理.Student;

/// <summary>
/// 强制全屏的屏幕广播窗口：全屏置顶、不可关闭，叠加显示教师端发来的批注笔迹。
/// </summary>
public partial class BroadcastWindow : Window
{
    private readonly FullscreenKeeper _keeper;
    private readonly List<AnnotationPayload> _annotations = new();
    private (int W, int H) _imageSize;

    public BroadcastWindow()
    {
        InitializeComponent();
        _keeper = new FullscreenKeeper(this);
        FrameImage.SizeChanged += (_, _) => RedrawAnnotations();
        AnnotationCanvas.SizeChanged += (_, _) => RedrawAnnotations();
    }

    public void SetFrame(BitmapSource image)
    {
        FrameImage.Source = image;
        // 画面尺寸变化（如教师切换分辨率）时重绘批注
        if (_annotations.Count > 0 && (_imageSize.W != image.PixelWidth || _imageSize.H != image.PixelHeight))
            RedrawAnnotations();
    }

    public void HandleAnnotation(AnnotationPayload payload)
    {
        switch (payload.Action)
        {
            case "draw":
                if (payload.Points is { Length: >= 4 }) _annotations.Add(payload);
                break;
            case "undo":
                if (_annotations.Count > 0) _annotations.RemoveAt(_annotations.Count - 1);
                break;
            case "clear":
            case "end":
                _annotations.Clear();
                break;
        }
        RedrawAnnotations();
    }

    public void ClearAll()
    {
        _annotations.Clear();
        FrameImage.Source = null;
        AnnotationCanvas.Children.Clear();
        _imageSize = (0, 0);
    }

    /// <summary>把批注按归一化坐标绘制到广播画面的实际显示区域（Stretch=Uniform 的居中矩形）上。</summary>
    private void RedrawAnnotations()
    {
        AnnotationCanvas.Children.Clear();
        if (FrameImage.Source is not BitmapSource src) return;
        var cw = AnnotationCanvas.ActualWidth;
        var ch = AnnotationCanvas.ActualHeight;
        var iw = src.PixelWidth;
        var ih = src.PixelHeight;
        if (cw <= 0 || ch <= 0 || iw <= 0 || ih <= 0) return;
        _imageSize = (iw, ih);

        var scale = Math.Min(cw / iw, ch / ih);
        var dw = iw * scale;
        var dh = ih * scale;
        var ox = (cw - dw) / 2;
        var oy = (ch - dh) / 2;

        foreach (var stroke in _annotations)
        {
            if (stroke.Points is not { Length: >= 4 }) continue;
            Brush brush;
            try { brush = (Brush)new BrushConverter().ConvertFromString(string.IsNullOrEmpty(stroke.Color) ? "#EF4444" : stroke.Color)!; }
            catch { brush = Brushes.Red; }
            var thickness = Math.Max(1.5, stroke.Thickness * dh);

            if (stroke.Points.Length == 2)
            {
                // 单点：画一个圆点
                var dot = new Ellipse { Width = thickness, Height = thickness, Fill = brush };
                Canvas.SetLeft(dot, ox + stroke.Points[0] * dw - thickness / 2);
                Canvas.SetTop(dot, oy + stroke.Points[1] * dh - thickness / 2);
                AnnotationCanvas.Children.Add(dot);
                continue;
            }

            var poly = new Polyline
            {
                Stroke = brush,
                StrokeThickness = thickness,
                StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                IsHitTestVisible = false,
            };
            for (var i = 0; i + 1 < stroke.Points.Length; i += 2)
                poly.Points.Add(new Point(ox + stroke.Points[i] * dw, oy + stroke.Points[i + 1] * dh));
            AnnotationCanvas.Children.Add(poly);
        }
    }

    public void ForceClose() => _keeper.ForceClose();
}
