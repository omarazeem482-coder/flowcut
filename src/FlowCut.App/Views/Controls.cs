using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace FlowCut.App.Views;

/// <summary>A thin bar you drag to resize panels. Raises <see cref="Dragged"/> with the pointer delta in DIPs.</summary>
public sealed partial class SplitterBar : Grid
{
    private double _last;
    private bool _down;

    public SplitterBar()
    {
        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        Loaded += (_, _) => ProtectedCursor = InputSystemCursor.Create(Orientation == Orientation.Vertical
            ? InputSystemCursorShape.SizeNorthSouth : InputSystemCursorShape.SizeWestEast);
        PointerPressed += (_, e) => { _down = CapturePointer(e.Pointer); _last = Pos(e); e.Handled = true; };
        PointerMoved += (_, e) =>
        {
            if (!_down) return;
            double p = Pos(e);
            Dragged?.Invoke(p - _last);
            _last = p;
        };
        PointerReleased += (_, e) => { _down = false; ReleasePointerCapture(e.Pointer); DragCompleted?.Invoke(); };
        PointerCaptureLost += (_, _) => _down = false;
    }

    /// <summary>Vertical = a horizontal bar that resizes rows.</summary>
    public Orientation Orientation { get; set; } = Orientation.Horizontal;
    public event Action<double>? Dragged;
    public event Action? DragCompleted;

    private double Pos(PointerRoutedEventArgs e)
    {
        var p = e.GetCurrentPoint(null).Position;
        return Orientation == Orientation.Vertical ? p.Y : p.X;
    }
}

public sealed partial class EmptyToCollapsedConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language) =>
        string.IsNullOrEmpty(value as string) ? Visibility.Collapsed : Visibility.Visible;
    public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
}

/// <summary>Helpers for building inspector rows in code.</summary>
internal static class Ui
{
    public static TextBlock Header(string text) => new() { Text = text, Style = (Style)Application.Current.Resources["SectionHeader"] };

    public static Grid Row(string label, FrameworkElement control)
    {
        var g = new Grid { ColumnSpacing = 10, Margin = new Thickness(0, 3, 0, 3) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var t = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, Opacity = 0.75 };
        g.Children.Add(t);
        Grid.SetColumn(control, 1);
        g.Children.Add(control);
        return g;
    }

    public static ComboBox Combo<T>(IEnumerable<(T Value, string Label)> items, T selected)
    {
        var cb = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var (v, l) in items)
        {
            var it = new ComboBoxItem { Content = l, Tag = v };
            cb.Items.Add(it);
            if (EqualityComparer<T>.Default.Equals(v, selected)) cb.SelectedItem = it;
        }
        return cb;
    }

    public static T? Selected<T>(ComboBox cb) => cb.SelectedItem is ComboBoxItem { Tag: T v } ? v : default;

    public static NumberBox Number(double value, double min, double max, double step, int decimals = 0) => new()
    {
        Value = value, Minimum = min, Maximum = max, SmallChange = step, LargeChange = step * 10,
        SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact, HorizontalAlignment = HorizontalAlignment.Stretch,
        NumberFormatter = new Windows.Globalization.NumberFormatting.DecimalFormatter
        {
            FractionDigits = decimals, IntegerDigits = 1,
            NumberRounder = new Windows.Globalization.NumberFormatting.IncrementNumberRounder { Increment = Math.Pow(10, -decimals) },
        },
    };

    public static string TransitionName(FlowCut.Core.Model.TransitionType t) => t switch
    {
        FlowCut.Core.Model.TransitionType.CrossDissolve => "Cross dissolve",
        FlowCut.Core.Model.TransitionType.DipToBlack => "Dip to black",
        FlowCut.Core.Model.TransitionType.DipToWhite => "Dip to white",
        FlowCut.Core.Model.TransitionType.Wipe => "Wipe",
        FlowCut.Core.Model.TransitionType.Slide => "Slide",
        _ => "Push",
    };

    public static Slider Slider(double value, double min, double max, double step) => new()
    {
        Value = value, Minimum = min, Maximum = max, StepFrequency = step, HorizontalAlignment = HorizontalAlignment.Stretch,
    };
}
