using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Opmibar;

public enum DialogKind
{
    Info,
    Success,
    Warning,
    Error,
    Danger,
}

/// <summary>
/// 深色主题的应用内对话框，替代系统 MessageBox（白色系统弹窗与整体界面风格不搭）。
/// </summary>
public partial class AppDialog : Window
{
    bool _result;

    public AppDialog()
    {
        InitializeComponent();
    }

    /// <summary>显示一个模态提示框。secondary 为 null 时只显示一个主按钮。</summary>
    public static bool Show(Window owner, string title, string message, DialogKind kind,
        string primary = "知道了", string secondary = null)
    {
        var dlg = Create(owner, title, message, kind, primary, secondary);
        dlg.ShowDialog();
        return dlg._result;
    }

    public static AppDialog Create(Window owner, string title, string message, DialogKind kind,
        string primary = "知道了", string secondary = null)
    {
        var dlg = new AppDialog();
        dlg.TxtTitle.Text = title;
        dlg.TxtMessage.Text = message;

        // 图标与配色
        switch (kind)
        {
            case DialogKind.Warning:
                dlg.SetIcon("!", "#3A2A12", "#FFB020");
                break;
            case DialogKind.Danger:
            case DialogKind.Error:
                dlg.SetIcon("!", "#3B1B1E", "#FF8E86");
                break;
            case DialogKind.Success:
                dlg.SetIcon("✓", "#12261C", "#4ADE80");
                break;
            default:
                dlg.SetIcon("i", "#2A1D12", "#FFB27A");
                break;
        }

        dlg.BtnPrimary.Content = primary;
        dlg.BtnPrimary.Style = (Style)dlg.FindResource(kind == DialogKind.Danger ? "DlgDanger" : "DlgPrimary");
        if (secondary == null)
        {
            dlg.BtnSecondary.Visibility = Visibility.Collapsed;
        }
        else
        {
            dlg.BtnSecondary.Visibility = Visibility.Visible;
            dlg.BtnSecondary.Content = secondary;
        }

        dlg.BtnPrimary.Click += (_, _) => { dlg._result = true; dlg.Close(); };
        dlg.BtnSecondary.Click += (_, _) => { dlg._result = false; dlg.Close(); };

        if (owner != null && owner.IsVisible)
        {
            dlg.Owner = owner;
            dlg.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            // 让主窗口先完成变暗/渲染，再弹出对话框
            dlg.Opacity = 0;
            dlg.Loaded += async (_, _) =>
            {
                await Task.Delay(60);
                dlg.Opacity = 1;
            };
        }
        else
        {
            dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        return dlg;
    }

    /// <summary>把对话框内容渲染成 PNG（调试/文档用）。</summary>
    public void RenderToPng(string path)
    {
        var content = (FrameworkElement)Content;
        content.UpdateLayout();
        int w = Math.Max(1, (int)Math.Ceiling(content.ActualWidth));
        int h = Math.Max(1, (int)Math.Ceiling(content.ActualHeight));
        var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(content);
        var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
        enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
        using var fs = System.IO.File.Create(path);
        enc.Save(fs);
    }

    void SetIcon(string glyph, string bg, string fg)
    {
        IconGlyph.Text = glyph;
        IconGlyph.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(fg));
        IconBadge.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(bg));
    }

    void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            _result = false;
            Close();
        }
        else if (e.Key == Key.Enter)
        {
            _result = true;
            Close();
        }
    }

    void BtnClose_Click(object sender, RoutedEventArgs e)
    {
        _result = false;
        Close();
    }

    void BtnPrimary_Click(object sender, RoutedEventArgs e)
    {
        _result = true;
        Close();
    }

    void BtnSecondary_Click(object sender, RoutedEventArgs e)
    {
        _result = false;
        Close();
    }
}
