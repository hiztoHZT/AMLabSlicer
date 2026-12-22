using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AMLabSlicer.Controls;

public sealed class PreviewRuler : FrameworkElement
{
    private const double MinimumPitch = 12;
    internal const double EndPadding = 4;

    public static readonly DependencyProperty ValueProperty = Register(nameof(Value), typeof(double), 0d);
    public static readonly DependencyProperty MinimumProperty = Register(nameof(Minimum), typeof(double), 0d);
    public static readonly DependencyProperty MaximumProperty = Register(nameof(Maximum), typeof(double), 0d);
    public static readonly DependencyProperty OrientationProperty = Register(nameof(Orientation), typeof(Orientation), Orientation.Horizontal);
    public static readonly DependencyProperty TickBrushProperty = Register(nameof(TickBrush), typeof(Brush), Brushes.Gray);
    public static readonly DependencyProperty CurrentBrushProperty = Register(nameof(CurrentBrush), typeof(Brush), Brushes.White);

    public static readonly DependencyProperty HoverValueProperty = Register(nameof(HoverValue), typeof(int?), null);

    public int? HoverValue { get => (int?)GetValue(HoverValueProperty); set => SetValue(HoverValueProperty, value); }
    public double Value { get => (double)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public double Minimum { get => (double)GetValue(MinimumProperty); set => SetValue(MinimumProperty, value); }
    public double Maximum { get => (double)GetValue(MaximumProperty); set => SetValue(MaximumProperty, value); }
    public Orientation Orientation { get => (Orientation)GetValue(OrientationProperty); set => SetValue(OrientationProperty, value); }
    public Brush TickBrush { get => (Brush)GetValue(TickBrushProperty); set => SetValue(TickBrushProperty, value); }
    public Brush CurrentBrush { get => (Brush)GetValue(CurrentBrushProperty); set => SetValue(CurrentBrushProperty, value); }

    private static DependencyProperty Register(string name, Type type, object? initial) => DependencyProperty.Register(
        name, type, typeof(PreviewRuler), new FrameworkPropertyMetadata(initial, FrameworkPropertyMetadataOptions.AffectsRender));

    protected override void OnRender(DrawingContext drawing)
    {
        bool vertical = Orientation == Orientation.Vertical;
        double extent = vertical ? ActualHeight : ActualWidth;
        double breadth = vertical ? ActualWidth : ActualHeight;
        if (extent <= 0 || breadth <= 2) return;

        double length = Math.Max(0, extent - 2 * EndPadding);
        double start = (extent - length) / 2;
        double range = Maximum - Minimum;
        double fraction = range > 0 ? Math.Clamp((Value - Minimum) / range, 0, 1) : 0.5;
        double selected = start + length * fraction;
        double? hover = HoverValue is { } value && range > 0 && value != Value && value >= Minimum && value <= Maximum
            ? (value - Minimum) / range
            : null;
        int intervals = (int)Math.Min(Math.Max(0, range), Math.Floor(length / MinimumPitch));

        if (intervals > 0)
        {
            int nearest = (int)Math.Round(fraction * intervals);
            int hoveredTick = hover is { } fractionHovered ? (int)Math.Round(fractionHovered * intervals) : -1;
            var tickPen = new Pen(TickBrush, 1.5);
            for (int index = 0; index <= intervals; index++)
            {
                if (index == nearest || index == hoveredTick) continue;
                int distance = Math.Abs(index - nearest);
                if (hoveredTick >= 0) distance = Math.Min(distance, Math.Abs(index - hoveredTick));
                double size = distance switch { 1 => 21, 2 => 14, _ => 7 };
                DrawTick(tickPen, start + length * index / intervals, size);
            }
        }

        var highlightPen = new Pen(CurrentBrush, 2);
        DrawTick(highlightPen, selected, 28);
        if (hover is { } position)
            DrawTick(highlightPen, start + length * position, 28);

        void DrawTick(Pen pen, double offset, double size)
        {
            double end = Math.Min(breadth - 1, 4 + size);
            double edge = Math.Min(4, breadth / 2);
            if (vertical)
                drawing.DrawLine(pen, new(edge, extent - offset), new(end, extent - offset));
            else
                drawing.DrawLine(pen, new(offset, breadth - edge), new(offset, breadth - end));
        }
    }
}
