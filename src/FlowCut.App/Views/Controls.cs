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
        FlowCut.Core.Model.TransitionType.ZoomIn => "Zoom in",
        FlowCut.Core.Model.TransitionType.ZoomOut => "Zoom out",
        FlowCut.Core.Model.TransitionType.WhipPan => "Whip pan",
        FlowCut.Core.Model.TransitionType.RgbSplit => "RGB split",
        FlowCut.Core.Model.TransitionType.LightLeak => "Light leak",
        FlowCut.Core.Model.TransitionType.FilmBurn => "Film burn",
        FlowCut.Core.Model.TransitionType.BlurDissolve => "Blur dissolve",
        FlowCut.Core.Model.TransitionType.IrisRound => "Iris",
        FlowCut.Core.Model.TransitionType.Cube => "3D cube",
        FlowCut.Core.Model.TransitionType.Door => "Door",
        FlowCut.Core.Model.TransitionType.CardSwap => "Card swap",
        FlowCut.Core.Model.TransitionType.Squeeze => "Squeeze",
        FlowCut.Core.Model.TransitionType.Flash => "Flash",
        FlowCut.Core.Model.TransitionType.Morph => "Morph",
        FlowCut.Core.Model.TransitionType.SpinBlur => "Spin blur",
        FlowCut.Core.Model.TransitionType.ZoomPunch => "Zoom punch",
        FlowCut.Core.Model.TransitionType.DiamondWipe => "Diamond",
        FlowCut.Core.Model.TransitionType.StarWipe => "Star",
        FlowCut.Core.Model.TransitionType.HeartWipe => "Heart",
        FlowCut.Core.Model.TransitionType.CrossWipe => "Cross",
        FlowCut.Core.Model.TransitionType.ClockWipe => "Clock",
        FlowCut.Core.Model.TransitionType.BarnDoors => "Barn doors",
        FlowCut.Core.Model.TransitionType.BarnDoorsVertical => "Split",
        FlowCut.Core.Model.TransitionType.SplitDiagonal => "Diagonal split",
        FlowCut.Core.Model.TransitionType.BlindsHorizontal => "Blinds",
        FlowCut.Core.Model.TransitionType.BlindsVertical => "Vertical blinds",
        FlowCut.Core.Model.TransitionType.CheckerWipe => "Checkerboard",
        FlowCut.Core.Model.TransitionType.DotsWipe => "Dots",
        FlowCut.Core.Model.TransitionType.ZigZagWipe => "Zig-zag",
        FlowCut.Core.Model.TransitionType.SpiralWipe => "Spiral",
        FlowCut.Core.Model.TransitionType.PixelDissolve => "Pixel dissolve",
        FlowCut.Core.Model.TransitionType.BoxIn => "Box in",
        FlowCut.Core.Model.TransitionType.BoxOut => "Box out",
        FlowCut.Core.Model.TransitionType.WaveWipe => "Wave",
        FlowCut.Core.Model.TransitionType.DiagonalWipe => "Diagonal",
        FlowCut.Core.Model.TransitionType.TriangleWipe => "Triangle",
        FlowCut.Core.Model.TransitionType.HexagonWipe => "Hexagon",
        FlowCut.Core.Model.TransitionType.RaysWipe => "Rays",
        FlowCut.Core.Model.TransitionType.SquaresWipe => "Squares",
        FlowCut.Core.Model.TransitionType.CircleWipe => "Circle",
        FlowCut.Core.Model.TransitionType.RippleWipe => "Ripple",
        FlowCut.Core.Model.TransitionType.WindmillWipe => "Windmill",
        FlowCut.Core.Model.TransitionType.FanWipe => "Fan",
        FlowCut.Core.Model.TransitionType.DiamondGridWipe => "Diamond grid",
        FlowCut.Core.Model.TransitionType.ChevronWipe => "Chevron",
        FlowCut.Core.Model.TransitionType.RadialBarsWipe => "Radial bars",
        FlowCut.Core.Model.TransitionType.BoxGridWipe => "Box grid",
        FlowCut.Core.Model.TransitionType.PlusGridWipe => "Plus grid",
        FlowCut.Core.Model.TransitionType.SwirlWipe => "Swirl",
        FlowCut.Core.Model.TransitionType.CrossHatchWipe => "Cross-hatch",
        FlowCut.Core.Model.TransitionType.LinesWipe => "Lines",
        FlowCut.Core.Model.TransitionType.Pixelate => "Pixelate",
        FlowCut.Core.Model.TransitionType.Blink => "Blink",
        FlowCut.Core.Model.TransitionType.Stretch => "Stretch",
        FlowCut.Core.Model.TransitionType.BounceIn => "Bounce in",
        FlowCut.Core.Model.TransitionType.RotateZoom => "Rotate zoom",
        FlowCut.Core.Model.TransitionType.Flip => "Card flip",
        FlowCut.Core.Model.TransitionType.Ink => "Ink dissolve",
        var x => x.ToString(),
    };

    public static string TransitionHint(FlowCut.Core.Model.TransitionType t) => t switch
    {
        FlowCut.Core.Model.TransitionType.CrossDissolve => "Smooth blend",
        FlowCut.Core.Model.TransitionType.DipToBlack => "Fade through black",
        FlowCut.Core.Model.TransitionType.DipToWhite => "Flash through white",
        FlowCut.Core.Model.TransitionType.Wipe => "Edge sweeps across",
        FlowCut.Core.Model.TransitionType.Slide => "New clip slides over",
        FlowCut.Core.Model.TransitionType.Push => "Pushes the old one out",
        FlowCut.Core.Model.TransitionType.IrisRound => "Circle opens up",
        FlowCut.Core.Model.TransitionType.Cube => "Shots turn like sides of a box",
        FlowCut.Core.Model.TransitionType.Door => "Shot swings open like a door",
        FlowCut.Core.Model.TransitionType.CardSwap => "Shots trade places in depth",
        FlowCut.Core.Model.TransitionType.Squeeze => "One squeezes out as the next stretches in",
        FlowCut.Core.Model.TransitionType.Flash => "Bright camera flash on the cut",
        FlowCut.Core.Model.TransitionType.Morph => "Soft blurred blend with a slight zoom",
        FlowCut.Core.Model.TransitionType.SpinBlur => "Fast spin with motion blur",
        FlowCut.Core.Model.TransitionType.ZoomPunch => "Punch in, land with a bounce",
        FlowCut.Core.Model.TransitionType.DiamondWipe => "Diamond opens from the centre",
        FlowCut.Core.Model.TransitionType.StarWipe => "Star shape grows",
        FlowCut.Core.Model.TransitionType.HeartWipe => "Heart shape grows",
        FlowCut.Core.Model.TransitionType.CrossWipe => "Plus shape opens",
        FlowCut.Core.Model.TransitionType.ClockWipe => "Sweeps round like a clock hand",
        FlowCut.Core.Model.TransitionType.BarnDoors => "Opens from the middle sideways",
        FlowCut.Core.Model.TransitionType.BarnDoorsVertical => "Opens from the middle up and down",
        FlowCut.Core.Model.TransitionType.SplitDiagonal => "Opens along a diagonal",
        FlowCut.Core.Model.TransitionType.BlindsHorizontal => "Horizontal blinds",
        FlowCut.Core.Model.TransitionType.BlindsVertical => "Vertical slats",
        FlowCut.Core.Model.TransitionType.CheckerWipe => "Squares in turn",
        FlowCut.Core.Model.TransitionType.DotsWipe => "Circles grow across",
        FlowCut.Core.Model.TransitionType.ZigZagWipe => "Saw-tooth edge sweeps across",
        FlowCut.Core.Model.TransitionType.SpiralWipe => "Spirals out from the centre",
        FlowCut.Core.Model.TransitionType.PixelDissolve => "Random blocks",
        FlowCut.Core.Model.TransitionType.BoxIn => "Closes in from the edges",
        FlowCut.Core.Model.TransitionType.BoxOut => "Opens from the centre",
        FlowCut.Core.Model.TransitionType.WaveWipe => "Wavy edge sweeps across",
        FlowCut.Core.Model.TransitionType.DiagonalWipe => "Corner to corner",
        FlowCut.Core.Model.TransitionType.TriangleWipe => "Triangle grows",
        FlowCut.Core.Model.TransitionType.HexagonWipe => "Hexagon grows",
        FlowCut.Core.Model.TransitionType.RaysWipe => "Fan of rays",
        FlowCut.Core.Model.TransitionType.SquaresWipe => "Little squares grow",
        FlowCut.Core.Model.TransitionType.LinesWipe => "Random lines race across",
        FlowCut.Core.Model.TransitionType.Pixelate => "Pixels grow, swap, sharpen",
        FlowCut.Core.Model.TransitionType.Blink => "Eyelids close and open",
        FlowCut.Core.Model.TransitionType.Stretch => "Stretches out and in",
        FlowCut.Core.Model.TransitionType.BounceIn => "Next shot drops in with a bounce",
        FlowCut.Core.Model.TransitionType.RotateZoom => "Spins and zooms through",
        FlowCut.Core.Model.TransitionType.ZoomIn => "Punch in with zoom blur",
        FlowCut.Core.Model.TransitionType.ZoomOut => "Pull back",
        FlowCut.Core.Model.TransitionType.Spin => "Spin and swap",
        FlowCut.Core.Model.TransitionType.WhipPan => "Fast blurred pan",
        FlowCut.Core.Model.TransitionType.Shake => "Camera shake hit",
        FlowCut.Core.Model.TransitionType.Flip => "3D-style card flip",
        FlowCut.Core.Model.TransitionType.BlurDissolve => "Blur out, blur in",
        FlowCut.Core.Model.TransitionType.Glitch => "Digital glitch",
        FlowCut.Core.Model.TransitionType.RgbSplit => "Colour channels split",
        FlowCut.Core.Model.TransitionType.LightLeak => "Warm light flare",
        FlowCut.Core.Model.TransitionType.FilmBurn => "Burning film flash",
        _ => "Organic ink spread",
    };

    public static Slider Slider(double value, double min, double max, double step) => new()
    {
        Value = value, Minimum = min, Maximum = max, StepFrequency = step, HorizontalAlignment = HorizontalAlignment.Stretch,
    };
}

public static class FluentExtensions
{
    /// <summary>Runs <paramref name="act"/> on <paramref name="x"/> and returns it (for building UI inline).</summary>
    public static T Also<T>(this T x, Action<T> act) { act(x); return x; }
}
