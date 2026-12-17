using System.Globalization;
using System.Windows;
using System.Windows.Media;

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

    protected override Size MeasureOverride(Size availableSize) => new(GaugeSize, GaugeSize + (string.IsNullOrWhiteSpace(SecondaryText) ? 43 : 59));

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        var size = Math.Min(GaugeSize, Math.Min(ActualWidth, GaugeSize));
        var center = new Point(ActualWidth / 2, size / 2 + 2);
        var radius = Math.Max(5, size / 2 - StrokeThickness - 2);
        var penWidth = StrokeThickness;
        var trackPen = new Pen(new SolidColorBrush(Color.FromRgb(48, 64, 86)), penWidth);
        trackPen.StartLineCap = trackPen.EndLineCap = PenLineCap.Round;
        dc.DrawEllipse(null, trackPen, center, radius, radius);

        if (!double.IsNaN(Percent) && !double.IsInfinity(Percent))
        {
            var angle = Math.Clamp(Percent, 0, 100) / 100d * 359.9 - 90;
            var end = new Point(center.X + radius * Math.Cos(angle * Math.PI / 180), center.Y + radius * Math.Sin(angle * Math.PI / 180));
            var geometry = new StreamGeometry();
            using (var ctx = geometry.Open())
            {
                ctx.BeginFigure(new Point(center.X, center.Y - radius), false, false);
                ctx.ArcTo(end, new Size(radius, radius), 0, Percent > 50, SweepDirection.Clockwise, true, false);
            }
            var accentColor = (Color)ColorConverter.ConvertFromString(Accent);
            var arcPen = new Pen(new SolidColorBrush(accentColor), penWidth) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            dc.DrawGeometry(null, arcPen, geometry);
        }

        var label = new FormattedText(Label.ToUpperInvariant(), CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new Typeface("Segoe UI Semibold"), size < 110 ? 9 : 12, new SolidColorBrush(Color.FromRgb(245, 158, 11)), VisualTreeHelper.GetDpi(this).PixelsPerDip);
        dc.DrawText(label, new Point(center.X - label.Width / 2, center.Y - (size < 110 ? 13 : 19)));
        var value = new FormattedText(ValueText, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new Typeface("Segoe UI Bold"), size < 110 ? 17 : 30, Brushes.White, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        dc.DrawText(value, new Point(center.X - value.Width / 2, center.Y + 1));
        if (!string.IsNullOrWhiteSpace(SecondaryText))
        {
            var secondary = new FormattedText(SecondaryText, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                new Typeface("Segoe UI Semibold"), size < 110 ? 8 : 10, new SolidColorBrush(Color.FromRgb(245, 158, 11)), VisualTreeHelper.GetDpi(this).PixelsPerDip)
            { MaxTextWidth = GaugeSize + 24, Trimming = TextTrimming.CharacterEllipsis, TextAlignment = TextAlignment.Center };
            dc.DrawText(secondary, new Point(center.X - secondary.Width / 2, size + 9));
        }

        var detail = new FormattedText(DetailText, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new Typeface("Segoe UI"), size < 110 ? 8 : 10, new SolidColorBrush(Color.FromRgb(169, 185, 204)), VisualTreeHelper.GetDpi(this).PixelsPerDip)
        { MaxTextWidth = GaugeSize + 24, Trimming = TextTrimming.CharacterEllipsis, TextAlignment = TextAlignment.Center };
        dc.DrawText(detail, new Point(center.X - detail.Width / 2, size + (string.IsNullOrWhiteSpace(SecondaryText) ? 9 : 25)));
    }
}