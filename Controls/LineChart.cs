using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace CpuCleaner.Controls;

public sealed class LineChart : FrameworkElement
{
    public static readonly DependencyProperty LineBrushProperty = DependencyProperty.Register(
        nameof(LineBrush), typeof(Brush), typeof(LineChart),
        new FrameworkPropertyMetadata(Brushes.DodgerBlue, FrameworkPropertyMetadataOptions.AffectsRender));

    public Brush LineBrush { get => (Brush)GetValue(LineBrushProperty); set => SetValue(LineBrushProperty, value); }
    public double MaxValue { get; set; } = 100;
    public string EmptyText { get; set; } = "در انتظار داده…";
    public int Capacity { get; set; } = 60;

    readonly List<double> data = new();

    public void Push(double v)
    {
        data.Add(Math.Clamp(v, 0, MaxValue));
        while (data.Count > Capacity) data.RemoveAt(0);
        InvalidateVisual();
    }

    public void Clear() { data.Clear(); InvalidateVisual(); }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w < 4 || h < 4) return;
        dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromRgb(0x11, 0x15, 0x1B)), null, new Rect(0, 0, w, h), 8, 8);
        var gridPen = new Pen(new SolidColorBrush(Color.FromRgb(0x23, 0x29, 0x34)), 1);
        for (int i = 1; i < 4; i++) dc.DrawLine(gridPen, new Point(0, h * i / 4), new Point(w, h * i / 4));

        if (data.Count < 2)
        {
            var ft = new FormattedText(EmptyText, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                new Typeface("Segoe UI"), 12, new SolidColorBrush(Color.FromRgb(0x8B, 0x93, 0xA1)),
                VisualTreeHelper.GetDpi(this).PixelsPerDip);
            dc.DrawText(ft, new Point((w - ft.Width) / 2, (h - ft.Height) / 2));
            return;
        }

        double step = w / (Capacity - 1);
        double x0 = w - (data.Count - 1) * step;
        Point P(int i) => new(x0 + i * step, h - 3 - data[i] / MaxValue * (h - 8));

        var line = new StreamGeometry();
        using (var c = line.Open())
        {
            c.BeginFigure(P(0), false, false);
            for (int i = 1; i < data.Count; i++) c.LineTo(P(i), true, true);
        }
        line.Freeze();

        var area = new StreamGeometry();
        using (var c = area.Open())
        {
            c.BeginFigure(new Point(x0, h), true, true);
            for (int i = 0; i < data.Count; i++) c.LineTo(P(i), true, false);
            c.LineTo(new Point(x0 + (data.Count - 1) * step, h), true, false);
        }
        area.Freeze();

        var fill = LineBrush.CloneCurrentValue();
        fill.Opacity = 0.16;
        dc.DrawGeometry(fill, null, area);
        dc.DrawGeometry(null, new Pen(LineBrush, 2) { LineJoin = PenLineJoin.Round }, line);
    }
}
