using System.Numerics;
using FlowCut.Core.Editing;
using FlowCut.Core.Model;
using FlowCut.Core.Time;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;
using Windows.UI;

namespace FlowCut.App.Views;

/// <summary>
/// After Effects-style graph editor for the selected clip: value or speed graph, draggable
/// keyframes, bezier handles and one-click easing presets (ease, overshoot, bounce, elastic, hold).
/// </summary>
public sealed partial class GraphEditor : UserControl
{
    private readonly CanvasControl _canvas;
    private readonly ComboBox _propBox;
    private readonly ToggleButton _speedGraph;
    private EditorSession? _s;
    private string? _prop;
    private int _selected = -1;
    private DragState? _drag;
    private Rect _plot;
    private double _vMin, _vMax;

    private sealed record DragState(int Index, int Handle, string Key);

    public GraphEditor()
    {
        var root = new Grid { RowSpacing = 6, Padding = new Thickness(10) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var top = new Grid { ColumnSpacing = 6 };
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _propBox = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, PlaceholderText = "No animated properties" };
        _propBox.SelectionChanged += (_, _) => { _prop = (_propBox.SelectedItem as ComboBoxItem)?.Tag as string; _selected = -1; _canvas?.Invalidate(); };
        _speedGraph = new ToggleButton { Content = "Speed graph" };
        ToolTipService.SetToolTip(_speedGraph, "Show how fast the value changes instead of the value itself");
        _speedGraph.Click += (_, _) => _canvas!.Invalidate();
        top.Children.Add(_propBox);
        Grid.SetColumn(_speedGraph, 1);
        top.Children.Add(_speedGraph);
        root.Children.Add(top);

        // Wrap the easing presets onto as many rows as needed so none are clipped and no scrollbar overlaps them.
        var presets = new VariableSizedWrapGrid { Orientation = Orientation.Horizontal, ItemWidth = 82, ItemHeight = 30, Margin = new Thickness(0, 2, 0, 2) };
        foreach (var (k, label) in new[] { (EasingKind.Linear, "Linear"), (EasingKind.EaseInOut, "Ease"), (EasingKind.EaseIn, "In"), (EasingKind.EaseOut, "Out"),
                                           (EasingKind.Overshoot, "Overshoot"), (EasingKind.Bounce, "Bounce"), (EasingKind.Elastic, "Elastic"), (EasingKind.Hold, "Hold") })
        {
            var b = new Button { Content = label, FontSize = 12, HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 0, 4, 4) };
            ToolTipService.SetToolTip(b, "Apply to the selected keyframe (or all keyframes if none is selected)");
            b.Click += (_, _) => ApplyEasing(k);
            presets.Children.Add(b);
        }
        Grid.SetRow(presets, 1);
        root.Children.Add(presets);

        _canvas = new CanvasControl();
        _canvas.Draw += OnDraw;
        _canvas.PointerPressed += OnPressed;
        _canvas.PointerMoved += OnMoved;
        _canvas.PointerReleased += (_, e) => { _drag = null; _canvas.ReleasePointerCapture(e.Pointer); };
        _canvas.DoubleTapped += OnDoubleTapped;
        Grid.SetRow(_canvas, 2);
        root.Children.Add(_canvas);

        var hint = new TextBlock
        {
            Text = "Drag keyframes to change time and value. With Bezier easing, drag the handles. Double-click the curve to add a keyframe; select one and press Delete to remove it.",
            TextWrapping = TextWrapping.Wrap, FontSize = 11, Opacity = 0.7,
        };
        Grid.SetRow(hint, 3);
        root.Children.Add(hint);
        Content = root;
        IsTabStop = true;
        KeyDown += (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.Delete && _s != null && Keys() is { } keys && _selected >= 0 && _selected < keys.Count && Clip() is { } c)
            { _s.RemoveKeyframe(c.Id, _prop!, keys[_selected].Time); _selected = -1; e.Handled = true; }
        };
    }

    public void Attach(EditorSession session)
    {
        _s = session;
        session.Changed += (_, c) =>
        {
            if ((c & (SessionChange.Selection | SessionChange.Structure | SessionChange.History)) != 0) RefreshProps();
            _canvas.Invalidate();
        };
        RefreshProps();
    }

    /// <summary>Shows a property (called when the user clicks a property's graph button in the inspector).</summary>
    public void Show(string prop)
    {
        RefreshProps();
        var item = _propBox.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == prop);
        if (item != null) _propBox.SelectedItem = item;
    }

    private Clip? Clip() => _s?.Selected?.Clip;
    private List<Keyframe>? Keys() => Clip() is { } c && _prop != null && c.Keyframes.TryGetValue(_prop, out var k) ? k : null;

    private void RefreshProps()
    {
        var c = Clip();
        var props = c == null ? new List<string>() : c.Keyframes.Where(k => k.Value.Count > 0).Select(k => k.Key).ToList();
        var current = _prop;
        _propBox.Items.Clear();
        foreach (var p in props)
        {
            string label = Prop.Label(p);
            if (c != null && Animation.TryEffectParam(c, p, out var fx, out _)) label = $"{EffectCatalog.Get(fx.Type).Name}: {label}";
            _propBox.Items.Add(new ComboBoxItem { Content = label, Tag = p });
        }
        var keep = _propBox.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == current) ?? _propBox.Items.OfType<ComboBoxItem>().FirstOrDefault();
        _propBox.SelectedItem = keep;
        _prop = keep?.Tag as string;
    }

    private void ApplyEasing(EasingKind k)
    {
        if (_s == null || Clip() is not { } c || _prop == null) return;
        if (_selected >= 0) _s.UpdateKeyframe(c.Id, _prop, _selected, kf => kf.Easing = k);
        else _s.SetEasing(c.Id, _prop, k);
    }

    // ------------------------------------------------------------------ mapping

    private double ValueAt(Clip c, long lt)
    {
        if (_speedGraph.IsChecked != true) return Animation.Value(c, _prop!, lt);
        long dt = Math.Max(1, c.Duration / 400);
        return (Animation.Value(c, _prop!, lt + dt) - Animation.Value(c, _prop!, lt - dt)) / (2 * Flicks.ToSeconds(dt));
    }

    private float X(long lt, long dur) => (float)(_plot.X + _plot.Width * lt / Math.Max(1.0, dur));
    private float Y(double v) => (float)(_plot.Y + _plot.Height * (1 - (v - _vMin) / Math.Max(1e-9, _vMax - _vMin)));
    private long TimeAtX(double x, long dur) => (long)Math.Clamp((x - _plot.X) / _plot.Width * dur, 0, dur);
    private double ValueAtY(double y) => _vMin + (1 - (y - _plot.Y) / _plot.Height) * (_vMax - _vMin);

    // ------------------------------------------------------------------ drawing

    private void OnDraw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        var ds = args.DrawingSession;
        bool dark = ActualTheme != ElementTheme.Light;
        var bg = dark ? Color.FromArgb(255, 22, 22, 28) : Color.FromArgb(255, 245, 245, 250);
        var grid = dark ? Color.FromArgb(40, 255, 255, 255) : Color.FromArgb(40, 0, 0, 0);
        var text = dark ? Color.FromArgb(200, 230, 230, 240) : Color.FromArgb(200, 30, 30, 40);
        var curveCol = Color.FromArgb(255, 96, 205, 255);
        var keyCol = Color.FromArgb(255, 255, 200, 61);
        ds.Clear(bg);
        float W = (float)sender.ActualWidth, H = (float)sender.ActualHeight;
        _plot = new Rect(44, 12, Math.Max(10, W - 56), Math.Max(10, H - 34));
        var fmt = new CanvasTextFormat { FontSize = 10, FontFamily = "Segoe UI" };
        var c = Clip();
        if (c == null || _prop == null || Keys() is not { Count: > 0 } keys)
        {
            ds.DrawText(c == null ? "Select a clip to see its animation curves." : "Click the stopwatch next to a property in the Inspector to animate it.",
                new Rect(10, 0, W - 20, H), text, new CanvasTextFormat { FontSize = 12, WordWrapping = CanvasWordWrapping.Wrap, VerticalAlignment = CanvasVerticalAlignment.Center, HorizontalAlignment = CanvasHorizontalAlignment.Center });
            return;
        }
        long dur = Math.Max(c.Duration, keys[^1].Time);
        // Value range: fit the curve (sampled, since overshoot/bounce leave the keyframe range).
        var samples = new List<(long t, double v)>();
        for (int i = 0; i <= 240; i++) { long t = dur * i / 240; samples.Add((t, ValueAt(c, t))); }
        _vMin = samples.Min(s => s.v); _vMax = samples.Max(s => s.v);
        if (_vMax - _vMin < 1e-6) { _vMin -= 1; _vMax += 1; }
        double pad = (_vMax - _vMin) * 0.12; _vMin -= pad; _vMax += pad;

        // Grid and labels
        for (int i = 0; i <= 4; i++)
        {
            float y = (float)(_plot.Y + _plot.Height * i / 4);
            ds.DrawLine((float)_plot.X, y, (float)(_plot.X + _plot.Width), y, grid);
            ds.DrawText($"{_vMax - (_vMax - _vMin) * i / 4:0.##}", 2, y - 7, text, fmt);
        }
        for (int i = 0; i <= 4; i++)
        {
            long t = dur * i / 4;
            float x = X(t, dur);
            ds.DrawLine(x, (float)_plot.Y, x, (float)(_plot.Y + _plot.Height), grid);
            ds.DrawText($"{Flicks.ToSeconds(t):0.0}s", x - 10, (float)(_plot.Y + _plot.Height + 4), text, fmt);
        }
        // Curve
        using (var pb = new CanvasPathBuilder(ds))
        {
            pb.BeginFigure(X(samples[0].t, dur), Y(samples[0].v));
            foreach (var (t, v) in samples.Skip(1)) pb.AddLine(X(t, dur), Y(v));
            pb.EndFigure(CanvasFigureLoop.Open);
            using var geo = CanvasGeometry.CreatePath(pb);
            ds.DrawGeometry(geo, curveCol, 2);
        }
        // Playhead
        if (_s != null)
        {
            float px = X(_s.LocalTime(c), dur);
            ds.DrawLine(px, (float)_plot.Y, px, (float)(_plot.Y + _plot.Height), Color.FromArgb(160, 255, 255, 255), 1);
        }
        // Keyframes and bezier handles (value graph only)
        if (_speedGraph.IsChecked != true)
            for (int i = 0; i < keys.Count; i++)
            {
                var k = keys[i];
                float kx = X(k.Time, dur), ky = Y(k.Value);
                if (i == _selected && k.Easing == EasingKind.Bezier && i < keys.Count - 1)
                {
                    var (h1, h2) = Handles(keys, i, dur);
                    var n = keys[i + 1];
                    ds.DrawLine(kx, ky, h1.X, h1.Y, keyCol, 1); ds.FillCircle(h1, 5, keyCol);
                    ds.DrawLine(X(n.Time, dur), Y(n.Value), h2.X, h2.Y, keyCol, 1); ds.FillCircle(h2, 5, keyCol);
                }
                var d = new[] { new Vector2(kx, ky - 7), new Vector2(kx + 7, ky), new Vector2(kx, ky + 7), new Vector2(kx - 7, ky) };
                using var diamond = CanvasGeometry.CreatePolygon(ds, d);
                ds.FillGeometry(diamond, i == _selected ? Color.FromArgb(255, 255, 255, 255) : keyCol);
            }
    }

    private (Vector2 H1, Vector2 H2) Handles(List<Keyframe> keys, int i, long dur)
    {
        var a = keys[i]; var b = keys[i + 1];
        long dt = b.Time - a.Time; double dv = b.Value - a.Value;
        var h1 = new Vector2(X(a.Time + (long)(a.X1 * dt), dur), Y(a.Value + a.Y1 * dv));
        var h2 = new Vector2(X(a.Time + (long)(a.X2 * dt), dur), Y(a.Value + a.Y2 * dv));
        return (h1, h2);
    }

    // ------------------------------------------------------------------ input

    private void OnPressed(object sender, PointerRoutedEventArgs e)
    {
        Focus(FocusState.Pointer);
        if (_s == null || Clip() is not { } c || Keys() is not { } keys || _speedGraph.IsChecked == true) return;
        var p = e.GetCurrentPoint(_canvas).Position;
        long dur = Math.Max(c.Duration, keys[^1].Time);
        // Handles of the selected key first
        if (_selected >= 0 && _selected < keys.Count - 1 && keys[_selected].Easing == EasingKind.Bezier)
        {
            var (h1, h2) = Handles(keys, _selected, dur);
            if (Vector2.Distance(h1, new Vector2((float)p.X, (float)p.Y)) < 9) { Start(_selected, 1, e); return; }
            if (Vector2.Distance(h2, new Vector2((float)p.X, (float)p.Y)) < 9) { Start(_selected, 2, e); return; }
        }
        for (int i = 0; i < keys.Count; i++)
            if (Math.Abs(X(keys[i].Time, dur) - p.X) < 9 && Math.Abs(Y(keys[i].Value) - p.Y) < 9) { _selected = i; Start(i, 0, e); _canvas.Invalidate(); return; }
        _selected = -1;
        _s.SetPlayhead(c.Start + TimeAtX(p.X, c.Duration));
        _canvas.Invalidate();
    }

    private void Start(int index, int handle, PointerRoutedEventArgs e)
    {
        _drag = new DragState(index, handle, Guid.NewGuid().ToString("N"));
        _canvas.CapturePointer(e.Pointer);
    }

    private void OnMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_drag is not { } d || _s == null || Clip() is not { } c || Keys() is not { } keys || d.Index >= keys.Count) return;
        var p = e.GetCurrentPoint(_canvas).Position;
        long dur = Math.Max(c.Duration, keys[^1].Time);
        if (d.Handle == 0)
        {
            long t = _s.Sequence.Rate.Snap(TimeAtX(p.X, dur));
            double v = ValueAtY(p.Y);
            _s.UpdateKeyframe(c.Id, _prop!, d.Index, k => { k.Time = t; k.Value = v; }, "graph" + d.Key);
            // Sorting may move the key; follow it.
            var nk = Keys();
            if (nk != null) _selected = nk.FindIndex(k => k.Time == t);
            _drag = d with { Index = Math.Max(0, _selected) };
        }
        else if (d.Index < keys.Count - 1)
        {
            var a = keys[d.Index]; var b = keys[d.Index + 1];
            double ux = Math.Clamp((TimeAtX(p.X, dur) - a.Time) / (double)Math.Max(1, b.Time - a.Time), 0, 1);
            double dv = b.Value - a.Value;
            double uy = Math.Abs(dv) < 1e-9 ? 0 : (ValueAtY(p.Y) - a.Value) / dv;
            _s.UpdateKeyframe(c.Id, _prop!, d.Index, k =>
            {
                k.Easing = EasingKind.Bezier;
                if (d.Handle == 1) { k.X1 = ux; k.Y1 = uy; } else { k.X2 = ux; k.Y2 = uy; }
            }, "graph" + d.Key);
        }
    }

    private void OnDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (_s == null || Clip() is not { } c || _prop == null || Keys() is not { } keys) return;
        var p = e.GetPosition(_canvas);
        long t = _s.Sequence.Rate.Snap(TimeAtX(p.X, Math.Max(c.Duration, keys[^1].Time)));
        _s.UpdateClip(c.Id, "Add keyframe", x => Animation.SetKey(x, _prop, t, Animation.Value(x, _prop, t), _s.Sequence.Rate.FrameDuration / 2));
    }
}
