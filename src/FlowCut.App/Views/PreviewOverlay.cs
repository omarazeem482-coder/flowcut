using System.Numerics;
using FlowCut.Core.Editing;
using FlowCut.Core.Model;
using FlowCut.Core.Rendering;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;
using Windows.UI;

namespace FlowCut.App.Views;

/// <summary>
/// Drawn over the preview: the selected layer's bounding box with scale and rotate handles,
/// its anchor point, and its motion path (with keyframe dots). Drag to move, corners to scale,
/// the top handle to rotate. With the property animated, dragging adds keyframes at the playhead.
/// </summary>
public sealed partial class PreviewOverlay : UserControl
{
    private readonly CanvasControl _canvas;
    private EditorSession? _s;
    private Mode _mode;
    private Point _start;
    private double _x0, _y0, _scale0, _rot0;
    private enum Mode { None, Move, Scale, Rotate }

    public PreviewOverlay()
    {
        _canvas = new CanvasControl { Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent) };
        _canvas.Draw += OnDraw;
        _canvas.PointerPressed += OnPressed;
        _canvas.PointerMoved += OnMoved;
        _canvas.PointerReleased += (_, e) => { _mode = Mode.None; _canvas.ReleasePointerCapture(e.Pointer); };
        Content = _canvas;
    }

    /// <summary>Raised for a click that doesn't hit the selected layer (the window toggles playback).</summary>
    public event Action? EmptyClick;

    public void Attach(EditorSession s)
    {
        _s = s;
        s.Changed += (_, _) => _canvas.Invalidate();
    }

    public void Invalidate() => _canvas.Invalidate();

    /// <summary>The area the preview image occupies (Stretch=Uniform) and the canvas→screen scale.</summary>
    private (Rect area, double k) View()
    {
        var seq = _s!.Sequence;
        double W = ActualWidth, H = ActualHeight;
        double k = Math.Min(W / seq.Width, H / seq.Height);
        double w = seq.Width * k, h = seq.Height * k;
        return (new Rect((W - w) / 2, (H - h) / 2, w, h), k);
    }

    private Layer? SelectedLayer(out Clip? clip)
    {
        clip = _s?.Selected?.Clip;
        if (_s == null || clip == null || _s.Selected?.Track.Kind != TrackKind.Video) return null;
        long t = Math.Clamp(_s.Playhead, clip.Start, clip.End - 1);
        return FrameEvaluator.ClipLayer(_s.Sequence, clip, t, 0, _s.Project.FindMedia);
    }

    private Vector2[] Corners(Layer l, Rect area, double k)
    {
        var pts = new[] { (0.0, 0.0), (l.ContentW, 0.0), (l.ContentW, l.ContentH), (0.0, l.ContentH) };
        return pts.Select(p => { var (x, y) = l.Transform.Apply(p.Item1, p.Item2); return new Vector2((float)(area.X + x * k), (float)(area.Y + y * k)); }).ToArray();
    }

    private void OnDraw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        var ds = args.DrawingSession;
        if (_s == null || SelectedLayer(out var c) is not { } l || c == null || l.Kind == LayerKind.Adjustment) return;
        var (area, k) = View();
        var accent = Color.FromArgb(255, 96, 205, 255);
        var cs = Corners(l, area, k);
        using (var box = CanvasGeometry.CreatePolygon(ds, cs)) ds.DrawGeometry(box, accent, 1.5f);
        foreach (var p in cs) ds.FillRectangle(p.X - 4, p.Y - 4, 8, 8, accent);
        // Rotate handle above the top edge
        var topMid = (cs[0] + cs[1]) / 2;
        var up = Vector2.Normalize(cs[0] - cs[3] == Vector2.Zero ? new Vector2(0, -1) : cs[0] - cs[3]);
        var rh = topMid + up * 24;
        ds.DrawLine(topMid, rh, accent, 1.5f);
        ds.FillCircle(rh, 5, accent);
        // Anchor point
        var (ax, ay) = l.Transform.Apply(Animation.Value(c, Prop.AnchorX, l.LocalTime) * l.ContentW, Animation.Value(c, Prop.AnchorY, l.LocalTime) * l.ContentH);
        var ap = new Vector2((float)(area.X + ax * k), (float)(area.Y + ay * k));
        ds.DrawCircle(ap, 6, accent, 1.5f);
        ds.DrawLine(ap.X - 9, ap.Y, ap.X + 9, ap.Y, accent, 1);
        ds.DrawLine(ap.X, ap.Y - 9, ap.X, ap.Y + 9, accent, 1);
        // Motion path
        if (Animation.IsAnimated(c, Prop.X) || Animation.IsAnimated(c, Prop.Y))
        {
            var seq = _s.Sequence;
            Vector2 P(long lt) => new((float)(area.X + (seq.Width / 2 + Animation.Value(c, Prop.X, lt)) * k), (float)(area.Y + (seq.Height / 2 + Animation.Value(c, Prop.Y, lt)) * k));
            var prev = P(0);
            for (int i = 1; i <= 120; i++)
            {
                var p = P(c.Duration * i / 120);
                ds.DrawLine(prev, p, Color.FromArgb(200, 255, 200, 61), 1.5f);
                prev = p;
            }
            var times = (c.Keyframes.GetValueOrDefault(Prop.X) ?? new()).Concat(c.Keyframes.GetValueOrDefault(Prop.Y) ?? new()).Select(x => x.Time).Distinct();
            foreach (var t in times) ds.FillCircle(P(Math.Clamp(t, 0, c.Duration)), 4, Color.FromArgb(255, 255, 200, 61));
        }
    }

    private void OnPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_s == null) return;
        var pt = e.GetCurrentPoint(_canvas);
        var p = pt.Position;
        if (SelectedLayer(out var c) is not { } l || c == null || l.Kind == LayerKind.Adjustment) { EmptyClick?.Invoke(); return; }
        var (area, k) = View();
        var cs = Corners(l, area, k);
        var v = new Vector2((float)p.X, (float)p.Y);
        var topMid = (cs[0] + cs[1]) / 2;
        var up = Vector2.Normalize(cs[0] - cs[3] == Vector2.Zero ? new Vector2(0, -1) : cs[0] - cs[3]);
        if (Vector2.Distance(v, topMid + up * 24) < 10) _mode = Mode.Rotate;
        else if (cs.Any(cn => Vector2.Distance(cn, v) < 10)) _mode = Mode.Scale;
        else if (Inside(cs, v)) _mode = Mode.Move;
        else { EmptyClick?.Invoke(); return; }
        _start = p;
        long lt = l.LocalTime;
        _x0 = Animation.Value(c, Prop.X, lt); _y0 = Animation.Value(c, Prop.Y, lt);
        _scale0 = Animation.Value(c, Prop.Scale, lt); _rot0 = Animation.Value(c, Prop.Rotation, lt);
        _canvas.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private static bool Inside(Vector2[] poly, Vector2 p)
    {
        bool inside = false;
        for (int i = 0, j = poly.Length - 1; i < poly.Length; j = i++)
            if ((poly[i].Y > p.Y) != (poly[j].Y > p.Y) && p.X < (poly[j].X - poly[i].X) * (p.Y - poly[i].Y) / (poly[j].Y - poly[i].Y) + poly[i].X) inside = !inside;
        return inside;
    }

    private void OnMoved(object sender, PointerRoutedEventArgs e)
    {
        var p = e.GetCurrentPoint(_canvas).Position;
        if (_s == null || SelectedLayer(out var c) is not { } l || c == null) return;
        var (area, k) = View();
        if (_mode == Mode.None)
        {
            var cs = Corners(l, area, k);
            var v = new Vector2((float)p.X, (float)p.Y);
            ProtectedCursor = InputSystemCursor.Create(cs.Any(cn => Vector2.Distance(cn, v) < 10) ? InputSystemCursorShape.SizeNorthwestSoutheast
                : Inside(cs, v) ? InputSystemCursorShape.SizeAll : InputSystemCursorShape.Arrow);
            return;
        }
        // Centre of the layer on screen
        var (cxs, cys) = l.Transform.Apply(Animation.Value(c, Prop.AnchorX, l.LocalTime) * l.ContentW, Animation.Value(c, Prop.AnchorY, l.LocalTime) * l.ContentH);
        double cx = area.X + cxs * k, cy = area.Y + cys * k;
        switch (_mode)
        {
            case Mode.Move:
                bool shift = InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Shift).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
                double dx = (p.X - _start.X) / k, dy = (p.Y - _start.Y) / k;
                if (shift) { if (Math.Abs(dx) > Math.Abs(dy)) dy = 0; else dx = 0; } // Shift: constrain to an axis
                _s.SetProperties(c.Id, "Move", (Prop.X, Math.Round(_x0 + dx)), (Prop.Y, Math.Round(_y0 + dy)));
                break;
            case Mode.Scale:
            {
                double d0 = Math.Sqrt((_start.X - cx) * (_start.X - cx) + (_start.Y - cy) * (_start.Y - cy));
                double d1 = Math.Sqrt((p.X - cx) * (p.X - cx) + (p.Y - cy) * (p.Y - cy));
                if (d0 > 1) _s.SetProperty(c.Id, Prop.Scale, Math.Round(Math.Max(0.01, _scale0 * d1 / d0), 3));
                break;
            }
            case Mode.Rotate:
            {
                double a0 = Math.Atan2(_start.Y - cy, _start.X - cx), a1 = Math.Atan2(p.Y - cy, p.X - cx);
                _s.SetProperty(c.Id, Prop.Rotation, Math.Round(_rot0 + (a1 - a0) * 180 / Math.PI, 1));
                break;
            }
        }
    }
}
