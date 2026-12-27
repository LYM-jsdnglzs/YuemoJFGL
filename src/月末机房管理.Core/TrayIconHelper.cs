using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace 月末机房管理.Core;

/// <summary>
/// 系统托盘图标（教师端/学生端共用）：
/// 提供托盘菜单、双击恢复、气泡提示；程序退出时必须 Dispose，避免托盘残留“僵尸图标”。
/// </summary>
public sealed class TrayIconHelper : IDisposable
{
    private readonly NotifyIcon _notify;
    private readonly ContextMenuStrip _menu = new();
    private readonly Icon _icon;
    private bool _disposed;

    public TrayIconHelper(string title, Action onDoubleClick)
    {
        _icon = CreateIcon();
        _notify = new NotifyIcon
        {
            Icon = _icon,
            Text = title,
            Visible = true,
            ContextMenuStrip = _menu,
        };
        _notify.DoubleClick += (_, _) =>
        {
            try { onDoubleClick(); } catch { }
        };
    }

    /// <summary>托盘提示文字（Windows 限制 63 字符，超出部分会被截断）。</summary>
    public string Text
    {
        get => _notify.Text;
        set
        {
            try { _notify.Text = value.Length > 63 ? value[..63] : value; } catch { }
        }
    }

    public ToolStripMenuItem AddMenuItem(string text, Action? onClick, bool enabled = true)
    {
        var item = new ToolStripMenuItem(text) { Enabled = enabled };
        if (onClick != null)
            item.Click += (_, _) =>
            {
                try { onClick(); } catch { }
            };
        _menu.Items.Add(item);
        return item;
    }

    public void AddSeparator() => _menu.Items.Add(new ToolStripSeparator());

    public void ShowBalloon(string title, string text, ToolTipIcon icon = ToolTipIcon.Info)
    {
        try { _notify.ShowBalloonTip(2500, title, text, icon); } catch { }
    }

    /// <summary>动态生成 32x32 托盘图标（蓝底白字「末」），无需额外资源文件。</summary>
    private static Icon CreateIcon()
    {
        using var bmp = new Bitmap(32, 32, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            using var bg = new SolidBrush(Color.FromArgb(30, 58, 138));
            g.FillRectangle(bg, 0, 0, 32, 32);
            using var accent = new SolidBrush(Color.FromArgb(59, 130, 246));
            g.FillRectangle(accent, 0, 0, 32, 4);
            using var font = new Font("Microsoft YaHei UI", 16, FontStyle.Bold, GraphicsUnit.Pixel);
            using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString("末", font, Brushes.White, new RectangleF(0, 2, 32, 30), sf);
        }
        return Icon.FromHandle(bmp.GetHicon());
    }

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            _notify.Visible = false;
            _notify.ContextMenuStrip = null;
            _notify.Dispose();
            _menu.Dispose();
            DestroyIcon(_icon.Handle);
            _icon.Dispose();
        }
        catch
        {
            // 退出阶段忽略清理异常
        }
    }
}
