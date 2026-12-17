using System.Globalization;
using System.Windows;
using System.Windows.Media;
using Size = System.Windows.Size;
using Brush = System.Windows.Media.Brush;
using Point = System.Windows.Point;
using Pen = System.Windows.Media.Pen;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;
using Brushes = System.Windows.Media.Brushes;
using FlowDirection = System.Windows.FlowDirection;

namespace WindowsToolkit;

public sealed class CircularGauge : FrameworkElement
{
    public static readonly DependencyProperty LabelProperty = DependencyProperty.Register(nameof(Label), typeof(string), typeof(CircularGauge), new FrameworkPropertyMetadata("MONITOR", FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty ValueTextProperty = DependencyProperty.Register(nameof(ValueText), typeof(string), typeof(CircularGauge), new FrameworkPropertyMetadata("--", FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty DetailTextProperty = DependencyProperty.Register(nameof(DetailText), typeof(string), typeof(CircularGauge), new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty SecondaryTextProperty = DependencyProperty.Register(nameof(SecondaryText), typeof(string), typeof(CircularGauge), new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty PercentProperty = DependencyProperty.Register(nameof(Percent), typeof(double), typeof(CircularGauge), new FrameworkPropertyMetadata(double.NaN, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty GaugeSizeProperty = DependencyProperty.Register(nameof(GaugeSize), typeof(double), typeof(CircularGauge), new FrameworkPropertyMetadata(150d, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty StrokeThicknessProperty = DependencyProperty.Register(nameof(StrokeThickness), typeof(double), typeof(CircularGauge), new FrameworkPropertyMetadata(10d, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty AccentProperty = DependencyProperty.Register(nameof(Accent), typeof(string), typeof(CircularGauge), new FrameworkPropertyMetadata("#F59E0B", FrameworkPropertyMetadataOptions.AffectsRender));

    public string Label { get => (string)GetValue(LabelProperty); set => SetValue(LabelProperty, value); }
    public string ValueText { get => (string)GetValue(ValueTextProperty); set => SetValue(ValueTextProperty, value); }
    public string DetailText { get => (string)GetValue(DetailTextProperty); set => SetValue(DetailTextProperty, value); }
    public string SecondaryText { get => (string)GetValue(SecondaryTextProperty); set => SetValue(SecondaryTextProperty, value); }
    public double Percent { get => (double)GetValue(PercentProperty); set => SetValue(PercentProperty, value); }
    public double GaugeSize { get => (double)GetValue(GaugeSizeProperty); set => SetValue(GaugeSizeProperty, value); }
    public double StrokeThickness { get => (double)GetValue(StrokeThicknessProperty); set => SetValue(StrokeThicknessProperty, value); }
    public string Accent { get => (string)GetValue(AccentProperty); set => SetValue(AccentProperty, value); }

    protected override Size MeasureOverride(Size availableSize) =>
        new(GaugeSize, GaugeSize + (string.IsNullOrWhiteSpace(SecondaryText) ? 43 : 59));

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        // Use the gauge's own fixed drawing area instead of the width supplied by
        // its parent Button/ContentPresenter. This keeps all four gauges aligned
        // to the exact same horizontal center.
        var size = Math.Min(GaugeSize, ActualWidth);
        if (size <= 0 || double.IsNaN(size))
            return;

        var centerX = ActualWidth / 2;
        var centerY = size / 2 + 2;
        var center = new Point(centerX, centerY);
        var radius = Math.Max(5, size / 2 - StrokeThickness - 2);
        var penWidth = StrokeThickness;
        var trackPen = new Pen(new SolidColorBrush(Color.FromRgb(48, 64, 86)), penWidth)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round
        };
        dc.DrawEllipse(null, trackPen, center, radius, radius);

        if (!double.IsNaN(Percent) && !double.IsInfinity(Percent))
        {
            var clampedPercent = Math.Clamp(Percent, 0, 100);
            var angle = clampedPercent / 100d * 359.9 - 90;
            var end = new Point(center.X + radius * Math.Cos(angle * Math.PI / 180), center.Y + radius * Math.Sin(angle * Math.PI / 180));
            var geometry = new StreamGeometry();
            using (var ctx = geometry.Open())
            {
                ctx.BeginFigure(new Point(center.X, center.Y - radius), false, false);
                ctx.ArcTo(end, new Size(radius, radius), 0, clampedPercent > 50, SweepDirection.Clockwise, true, false);
            }

            var accentColor = (Color)ColorConverter.ConvertFromString(Accent);
            var arcPen = new Pen(new SolidColorBrush(accentColor), penWidth)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round
            };
            dc.DrawGeometry(null, arcPen, geometry);
        }

        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var compact = size < 110;
        var textWidth = Math.Max(20, Math.Min(GaugeSize, ActualWidth) - 12);

        DrawCenteredText(dc, Label.ToUpperInvariant(), centerX, centerY - (compact ? 13 : 19),
            compact ? 9 : 12, new SolidColorBrush(Color.FromRgb(245, 158, 11)),
            new Typeface("Segoe UI Semibold"), textWidth, dpi);

        DrawCenteredText(dc, ValueText, centerX, centerY + 1,
            compact ? 17 : 30, Brushes.White,
            new Typeface("Segoe UI Bold"), textWidth, dpi);

        if (!string.IsNullOrWhiteSpace(SecondaryText))
        {
            DrawCenteredText(dc, SecondaryText, centerX, size + 9,
                compact ? 8 : 10, new SolidColorBrush(Color.FromRgb(245, 158, 11)),
                new Typeface("Segoe UI Semibold"), GaugeSize, dpi);
        }

        DrawCenteredText(dc, DetailText, centerX,
            size + (string.IsNullOrWhiteSpace(SecondaryText) ? 9 : 25),
            compact ? 8 : 10, new SolidColorBrush(Color.FromRgb(169, 185, 204)),
            new Typeface("Segoe UI"), GaugeSize, dpi);
    }

    private static void DrawCenteredText(
        DrawingContext dc,
        string text,
        double centerX,
        double top,
        double fontSize,
        Brush brush,
        Typeface typeface,
        double maxWidth,
        double pixelsPerDip)
    {
        if (string.IsNullOrEmpty(text) || maxWidth <= 0)
            return;

        var formatted = new FormattedText(
            text,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            typeface,
            fontSize,
            brush,
            pixelsPerDip)
        {
            MaxTextWidth = maxWidth,
            TextAlignment = TextAlignment.Center,
            Trimming = TextTrimming.CharacterEllipsis
        };

        // FormattedText is laid out in a known-width box, then that box is
        // positioned around the actual center point.
        dc.DrawText(formatted, new Point(centerX - maxWidth / 2, top));
    }
}
