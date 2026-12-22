using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace AMLabSlicer.Controls;

public sealed class PreviewPositionInput : TextBox
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(int), typeof(PreviewPositionInput),
        new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
            (owner, _) => ((PreviewPositionInput)owner).ShowValue()));

    public static readonly DependencyProperty MinimumProperty = DependencyProperty.Register(
        nameof(Minimum), typeof(int), typeof(PreviewPositionInput), new PropertyMetadata(0));

    public static readonly DependencyProperty MaximumProperty = DependencyProperty.Register(
        nameof(Maximum), typeof(int), typeof(PreviewPositionInput), new PropertyMetadata(0));

    public int Value { get => (int)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public int Minimum { get => (int)GetValue(MinimumProperty); set => SetValue(MinimumProperty, value); }
    public int Maximum { get => (int)GetValue(MaximumProperty); set => SetValue(MaximumProperty, value); }

    public PreviewPositionInput() => ShowValue();

    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (IsReadOnly && e.ClickCount == 2)
        {
            BeginEdit();
            e.Handled = true;
            return;
        }
        base.OnPreviewMouseLeftButtonDown(e);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.F2 when IsReadOnly:
            case Key.Enter when IsReadOnly:
                BeginEdit();
                break;
            case Key.Enter:
                CommitEdit();
                break;
            case Key.Escape when !IsReadOnly:
                ShowValue();
                break;
            default:
                base.OnPreviewKeyDown(e);
                return;
        }
        e.Handled = true;
    }

    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        if (!IsReadOnly) CommitEdit();
        base.OnLostKeyboardFocus(e);
    }

    internal void CancelEdit()
    {
        if (!IsReadOnly) ShowValue();
    }

    private void BeginEdit()
    {
        SetCurrentValue(IsReadOnlyProperty, false);
        Focus();
        SelectAll();
    }

    private void CommitEdit()
    {
        if (int.TryParse(Text, NumberStyles.Integer, CultureInfo.CurrentCulture, out int value))
            SetCurrentValue(ValueProperty, Math.Clamp(value, Minimum, Math.Max(Minimum, Maximum)));
        ShowValue();
    }

    private void ShowValue()
    {
        SetCurrentValue(IsReadOnlyProperty, true);
        SetCurrentValue(TextProperty, Value.ToString(CultureInfo.CurrentCulture));
    }
}
