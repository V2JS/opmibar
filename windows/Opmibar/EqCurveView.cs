using System;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace Opmibar;

/// <summary>
/// 5 段均衡器曲线图（60Hz / 200Hz / 800Hz / 3kHz / 10kHz，增益 -12 ~ +12 dB）。
/// 纯 WPF OnRender 绘制：网格、刻度、平滑贝塞尔曲线、渐变填充和 5 个可拖动控制点。
/// 在图上按住任意一个频段上下拖动即可调节（1 dB 一档），拖动过程通过事件通知外部。
/// </summary>
public sealed class EqCurveView : FrameworkElement
{
    public static readonly DependencyProperty GainsProperty = DependencyProperty.Register(
        nameof(Gains), typeof(double[]), typeof(EqCurveView),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>5 个频段的增益（dB，-12 ~ +12）。</summary>
    public double[] Gains
    {
        get => (double[])GetValue(GainsProperty);
        set => SetValue(GainsProperty, value);
    }

    /// <summary>拖动中：频段下标(0~4)，新的增益整数值(-12~12)。</summary>
    public event Action<int, int> BandDragging;

    /// <summary>松手：频段下标(0~4)，最终增益整数值(-12~12)。</summary>
    public event Action<int, int> BandDragCompleted;

    static readonly string[] BandLabels = { "60Hz", "200Hz", "800Hz", "3kHz", "10kHz" };
    const double MinDb = -12, MaxDb = 12;
    const double PadLeft = 52, PadRight = 26, PadTop = 30, PadBottom = 34;

    static readonly Typeface LabelFace = new(new FontFamily("Microsoft YaHei UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    static readonly Typeface ValueFace = new(new FontFamily("Microsoft YaHei UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

    Brush _strokeBrush;
    Brush _fillBrush;
    Brush _columnHiBrush;
    Pen _gridPen, _zeroPen, _curveGlow, _curvePen, _dotPen;

    int _dragBand = -1, _hoverBand = -1;
    int _lastGain;

    void EnsureBrushes()
    {
        if (_strokeBrush != null) return;

        var stroke = new LinearGradientBrush(Color.FromRgb(0xFF, 0x9A, 0x3D), Color.FromRgb(0xFF, 0x5A, 0x00), new Point(0, 0), new Point(1, 0));
        stroke.Freeze();
        _strokeBrush = stroke;

        var fill = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1),
        };
        fill.GradientStops.Add(new GradientStop(Color.FromArgb(0x66, 0xFF, 0x7A, 0x18), 0.0));
        fill.GradientStops.Add(new GradientStop(Color.FromArgb(0x14, 0xFF, 0x7A, 0x18), 0.75));
        fill.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0xFF, 0x7A, 0x18), 1.0));
        fill.Freeze();
        _fillBrush = fill;

        var columnHi = new SolidColorBrush(Color.FromArgb(0x14, 0xFF, 0x9A, 0x3D));
        columnHi.Freeze();
        _columnHiBrush = columnHi;

        var grid = new SolidColorBrush(Color.FromRgb(0x27, 0x2E, 0x3C)); grid.Freeze();
        _gridPen = new Pen(grid, 1);
        var zero = new SolidColorBrush(Color.FromRgb(0x3E, 0x48, 0x5A)); zero.Freeze();
        _zeroPen = new Pen(zero, 1.2) { DashStyle = new DashStyle(new double[] { 4, 4 }, 0) };

        var glow = new SolidColorBrush(Color.FromArgb(0x38, 0xFF, 0x7A, 0x18)); glow.Freeze();
        _curveGlow = new Pen(glow, 9) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        _curvePen = new Pen(_strokeBrush, 3.2) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        _dotPen = new Pen(_strokeBrush, 2.4);
    }

    // ----- 坐标换算 -----

    bool GetPlot(out double left, out double right, out double top, out double bottom)
    {
        double w = ActualWidth, h = ActualHeight;
        left = right = top = bottom = 0;
        if (w < 80 || h < 60) return false;
        left = PadLeft; right = w - PadRight; top = PadTop; bottom = h - PadBottom;
        return right - left > 10 && bottom - top > 10;
    }

    bool TryBandAt(Point p, out int band)
    {
        band = -1;
        if (!GetPlot(out double left, out double right, out double top, out double bottom)) return false;
        double plotW = right - left;
        if (p.X < left - 20 || p.X > right + 20 || p.Y < top - 16 || p.Y > bottom + 16) return false;
        int best = -1; double bestD = double.MaxValue;
        for (int i = 0; i < 5; i++)
        {
            double d = Math.Abs(p.X - (left + plotW * i / 4.0));
            if (d < bestD) { bestD = d; best = i; }
        }
        // 每列宽度的一半再加上一点容错
        if (bestD > plotW / 8.0 + 8) return false;
        band = best;
        return true;
    }

    int GainFromY(double y)
    {
        if (!GetPlot(out _, out _, out double top, out double bottom)) return 0;
        double plotH = bottom - top;
        double db = MinDb + (bottom - y) / plotH * (MaxDb - MinDb);
        return Compat.Clamp((int)Math.Round(db), (int)MinDb, (int)MaxDb);
    }

    // ----- 鼠标拖动 -----

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        var p = e.GetPosition(this);
        if (!TryBandAt(p, out int band)) return;
        _dragBand = band;
        _hoverBand = band;
        CaptureMouse();
        Cursor = Cursors.SizeNS;
        UpdateDrag(p);
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var p = e.GetPosition(this);
        if (_dragBand >= 0)
        {
            UpdateDrag(p);
            return;
        }
        int hb = TryBandAt(p, out int b) ? b : -1;
        if (hb != _hoverBand)
        {
            _hoverBand = hb;
            InvalidateVisual();
        }
        Cursor = hb >= 0 ? Cursors.SizeNS : Cursors.Arrow;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_dragBand < 0) return;
        UpdateDrag(e.GetPosition(this));
        EndDrag();
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (_dragBand >= 0) EndDrag();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (_dragBand < 0 && _hoverBand != -1)
        {
            _hoverBand = -1;
            Cursor = Cursors.Arrow;
            InvalidateVisual();
        }
    }

    void UpdateDrag(Point p)
    {
        int b = _dragBand;
        if (b < 0) return;
        int gi = GainFromY(p.Y);
        var cur = Gains;
        var ng = cur != null && cur.Length >= 5 ? (double[])cur.Clone() : new double[5];
        _lastGain = gi;
        if (Math.Abs(ng[b] - gi) < 0.001) return;
        ng[b] = gi;
        Gains = ng;             // 触发重绘
        InvalidateVisual();
        BandDragging?.Invoke(b, gi);
    }

    void EndDrag()
    {
        int b = _dragBand;
        _dragBand = -1;
        _hoverBand = -1;
        Cursor = Cursors.Arrow;
        try { ReleaseMouseCapture(); } catch { }
        InvalidateVisual();
        if (b >= 0) BandDragCompleted?.Invoke(b, _lastGain);
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        double w = ActualWidth, h = ActualHeight;
        if (w < 80 || h < 60) return;
        EnsureBrushes();

        // 透明底（让整块图表可接收鼠标事件）
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h));

        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        double left = PadLeft, right = w - PadRight, top = PadTop, bottom = h - PadBottom;
        double plotW = right - left, plotH = bottom - top;
        if (plotW <= 10 || plotH <= 10) return;

        double Y(double db) => bottom - (Compat.Clamp(db, MinDb, MaxDb) - MinDb) / (MaxDb - MinDb) * plotH;
        double X(int i) => left + plotW * i / 4.0;

        var g = Gains;
        if (g == null || g.Length < 5) g = new double[5];

        // 鼠标所在 / 正在拖动的频段列高亮，提示可拖动
        int hi = _dragBand >= 0 ? _dragBand : _hoverBand;
        if (hi >= 0)
        {
            double half = plotW / 8.0;
            double cx = X(hi);
            dc.DrawRoundedRectangle(_columnHiBrush, null,
                new Rect(Math.Max(left, cx - half), top, Math.Min(half * 2, right - Math.Max(left, cx - half)), plotH), 6, 6);
        }

        // 水平网格 + 纵轴刻度（-12 ~ +12 每 2 dB 标一个数字）
        for (int db = (int)MinDb; db <= (int)MaxDb; db += 2)
        {
            double y = Y(db);
            dc.DrawLine(db == 0 ? _zeroPen : _gridPen, new Point(left, y), new Point(right, y));
            string txt = db > 0 ? $"+{db}" : db.ToString();
            var ft = new FormattedText(txt, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, LabelFace, 10.5, new SolidColorBrush(Color.FromRgb(0x7A, 0x86, 0x99)), dpi);
            dc.DrawText(ft, new Point(left - ft.Width - 8, y - ft.Height / 2));
        }

        // 垂直网格 + 频段刻度
        for (int i = 0; i < 5; i++)
        {
            double x = X(i);
            dc.DrawLine(_gridPen, new Point(x, top), new Point(x, bottom));
            var ft = new FormattedText(BandLabels[i], CultureInfo.InvariantCulture, FlowDirection.LeftToRight, LabelFace, 11.5, new SolidColorBrush(Color.FromRgb(0x7A, 0x86, 0x99)), dpi);
            dc.DrawText(ft, new Point(x - ft.Width / 2, bottom + 9));
        }

        var pts = new Point[5];
        for (int i = 0; i < 5; i++) pts[i] = new Point(X(i), Y(g[i]));

        // 平滑曲线（Catmull-Rom 转三次贝塞尔）
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(new Point(pts[0].X, bottom), true, true);
            ctx.LineTo(pts[0], false, false);
            for (int i = 0; i < 4; i++)
            {
                Point p0 = pts[Math.Max(0, i - 1)];
                Point p1 = pts[i];
                Point p2 = pts[i + 1];
                Point p3 = pts[Math.Min(4, i + 2)];
                var c1 = new Point(p1.X + (p2.X - p0.X) / 6.0, p1.Y + (p2.Y - p0.Y) / 6.0);
                var c2 = new Point(p2.X - (p3.X - p1.X) / 6.0, p2.Y - (p3.Y - p1.Y) / 6.0);
                ctx.BezierTo(c1, c2, p2, true, true);
            }
            ctx.LineTo(new Point(pts[4].X, bottom), false, false);
        }
        geo.Freeze();

        dc.DrawGeometry(_fillBrush, null, geo);

        // 只描边曲线部分（去掉底部封口线）
        var line = new StreamGeometry();
        using (var ctx = line.Open())
        {
            ctx.BeginFigure(pts[0], false, false);
            for (int i = 0; i < 4; i++)
            {
                Point p0 = pts[Math.Max(0, i - 1)];
                Point p1 = pts[i];
                Point p2 = pts[i + 1];
                Point p3 = pts[Math.Min(4, i + 2)];
                var c1 = new Point(p1.X + (p2.X - p0.X) / 6.0, p1.Y + (p2.Y - p0.Y) / 6.0);
                var c2 = new Point(p2.X - (p3.X - p1.X) / 6.0, p2.Y - (p3.Y - p1.Y) / 6.0);
                ctx.BezierTo(c1, c2, p2, true, true);
            }
        }
        line.Freeze();

        dc.DrawGeometry(null, _curveGlow, line);
        dc.DrawGeometry(null, _curvePen, line);

        // 控制点 + 数值
        for (int i = 0; i < 5; i++)
        {
            var p = pts[i];
            bool active = i == _dragBand;
            bool hover = i == _hoverBand;
            double r = active ? 8.6 : hover ? 7.6 : 6.2;
            if (active || hover)
            {
                dc.DrawEllipse(new SolidColorBrush(Color.FromArgb(0x33, 0xFF, 0x9A, 0x3D)), null, p, r + 5, r + 5);
            }
            dc.DrawEllipse(new SolidColorBrush(Color.FromRgb(0x14, 0x18, 0x21)), _dotPen, p, r, r);
            dc.DrawEllipse(Brushes.White, null, p, active ? 3.0 : 2.2, active ? 3.0 : 2.2);

            string vt = g[i] > 0.05 ? $"+{g[i]:0.#}" : g[i] < -0.05 ? $"{g[i]:0.#}" : "0";
            var ft = new FormattedText(vt, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, ValueFace, 12, new SolidColorBrush(Color.FromRgb(0xFF, 0xB0, 0x74)), dpi);
            // 两端频段的数值放到圆点内侧，避免压到纵轴刻度 / 卡片边缘
            double tx = i == 0 ? p.X + 12 : i == 4 ? p.X - ft.Width - 12 : p.X - ft.Width / 2;
            tx = Compat.Clamp(tx, 4, w - ft.Width - 4);
            double ty = p.Y - ft.Height - 10;
            if (ty < 2) ty = p.Y + 10;
            dc.DrawText(ft, new Point(tx, ty));
        }
    }
}
