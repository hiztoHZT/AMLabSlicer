using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace AMLabSlicer.Controls;

public sealed class PreviewRulerSlider : Slider
{
    private static readonly DependencyPropertyKey HoverValuePropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(HoverValue), typeof(int?), typeof(PreviewRulerSlider),
        new PropertyMetadata(null, (owner, _) =>
        {
            var slider = (PreviewRulerSlider)owner;
            slider.HoverValueChanged?.Invoke(slider, EventArgs.Empty);
        }));

    public static readonly DependencyProperty HoverValueProperty = HoverValuePropertyKey.DependencyProperty;
    public int? HoverValue => (int?)GetValue(HoverValueProperty);
    public event EventHandler? HoverValueChanged;
    private Point _lastPointer;
    private Point? _wheelPointer;

    public PreviewRulerSlider()
    {
        SizeChanged += (_, _) => RefreshHover();
        IsEnabledChanged += (_, _) => RefreshHover();
        IsVisibleChanged += (_, _) => RefreshHover();
    }

    protected override void OnMouseEnter(MouseEventArgs e)
    {
        base.OnMouseEnter(e);
        UpdateHover(e.GetPosition(this));
    }

    protected override void OnPreviewMouseMove(MouseEventArgs e)
    {
        base.OnPreviewMouseMove(e);
        UpdateHover(e.GetPosition(this));
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        ClearHover();
    }

    internal void FollowWheelSelection(int value)
    {
        if (HoverValue is null) return;
        _wheelPointer = _lastPointer;
        SetValue(HoverValuePropertyKey, value);
    }

    internal double GetTickPosition(int value)
    {
        bool vertical = Orientation == Orientation.Vertical;
        double extent = vertical ? ActualHeight : ActualWidth;
        double length = Math.Max(0, extent - 2 * PreviewRuler.EndPadding);
        double fraction = Maximum > Minimum ? Math.Clamp((value - Minimum) / (Maximum - Minimum), 0, 1) : 0.5;
        double offset = (extent - length) / 2 + fraction * length;
        return vertical ? extent - offset : offset;
    }

    protected override void OnValueChanged(double oldValue, double newValue)
    {
        base.OnValueChanged(oldValue, newValue);
        if (_wheelPointer is not null) SetValue(HoverValuePropertyKey, (int)newValue);
    }

    protected override void OnMinimumChanged(double oldMinimum, double newMinimum)
    {
        base.OnMinimumChanged(oldMinimum, newMinimum);
        RefreshHover();
    }

    protected override void OnMaximumChanged(double oldMaximum, double newMaximum)
    {
        base.OnMaximumChanged(oldMaximum, newMaximum);
        RefreshHover();
    }

    private void RefreshHover()
    {
        if (!IsMouseOver || !IsVisible || !IsEnabled) ClearHover();
        else if (_wheelPointer is null) UpdateHover(Mouse.GetPosition(this));
    }

    private void ClearHover()
    {
        _wheelPointer = null;
        ClearValue(HoverValuePropertyKey);
    }

    private void UpdateHover(Point position)
    {
        if (!IsEnabled || !new Rect(RenderSize).Contains(position))
        {
            ClearHover();
            return;
        }

        if (_wheelPointer == position) return;
        _wheelPointer = null;
        _lastPointer = position;

        bool vertical = Orientation == Orientation.Vertical;
        double extent = vertical ? ActualHeight : ActualWidth;
        double offset = vertical ? extent - position.Y : position.X;
        double length = extent - 2 * PreviewRuler.EndPadding;
        double fraction = length > 0 ? Math.Clamp((offset - PreviewRuler.EndPadding) / length, 0, 1) : 0;
        var value = (int)Math.Round(Minimum + fraction * (Maximum - Minimum), MidpointRounding.AwayFromZero);
        if (HoverValue != value) SetValue(HoverValuePropertyKey, value);
    }
}
