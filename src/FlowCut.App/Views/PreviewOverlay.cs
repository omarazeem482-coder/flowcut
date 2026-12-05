using System.Numerics;
using FlowCut.Core.Editing;
using FlowCut.Core.Model;
using FlowCut.Core.Rendering;
using Microsoft.Graphics.Canvas;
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
    private enum Mode { None, Move, Scale, Rotate, Pen, MaskPoint, Pin }
    private int _pinIndex;

    // Pen tool: click to add corners, click-drag for curves, click the first point (or double-click) to close.
    private Guid? _penClip;
    private readonly List<MaskPoint> _pen = new();
    private bool _penDragging;
    private (Guid Mask, int Index)? _dragPoint;

    /// <summary>Raised when the pen tool finishes or is cancelled.</summary>
    public event Action? PenEnded;
    public bool IsPenActive => _penClip != null;

    public void StartPen(Guid clipId) { _penClip = clipId; _pen.Clear(); _canvas.Invalidate(); ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.Cross); }

    public void CancelPen() { _penClip = null; _pen.Clear(); _penDragging = false; _canvas.Invalidate(); ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.Arrow); PenEnded?.Invoke(); }

    private void FinishPen()
    {
        if (_penClip is Guid id && _pen.Count >= 3) _s?.AddPathMask(id, _pen.ToList());
        CancelPen();
    }

    /// <summary>Screen point → layer fractions (0..1 across the layer's own width and height).</summary>
    private static (double X, double Y) ToLayer(Layer l, Point p, Rect area, double k)
    {
        var (x, y) = l.Transform.Invert().Apply((p.X - area.X) / k, (p.Y - area.Y) / k);
        return (x / l.ContentW, y / l.ContentH);
    }

    private static Vector2 ToScreen(Layer l, double fx, double fy, Rect area, double k)
    {
        var (x, y) = l.Transform.Apply(fx * l.ContentW, fy * l.ContentH);
        return new Vector2((float)(area.X + x * k), (float)(area.Y + y * k));
    }

    private void DrawPath(CanvasDrawingSession ds, Layer l, IReadOnlyList<MaskPoint> pts, bool closed, Rect area, double k, Color col)
    {
        if (pts.Count == 0) return;
        using var pb = new CanvasPathBuilder(ds);
        pb.BeginFigure(ToScreen(l, pts[0].X, pts[0].Y, area, k));
        int n = closed ? pts.Count : pts.Count - 1;
        for (int i = 0; i < n; i++)
        {
            var a = pts[i]; var b = pts[(i + 1) % pts.Count];
            pb.AddCubicBezier(ToScreen(l, a.X + a.OutX, a.Y + a.OutY, area, k), ToScreen(l, b.X + b.InX, b.Y + b.InY, area, k), ToScreen(l, b.X, b.Y, area, k));
        }
        pb.EndFigure(closed ? CanvasFigureLoop.Closed : CanvasFigureLoop.Open);
        using var geo = CanvasGeometry.CreatePath(pb);
        ds.DrawGeometry(geo, col, 1.5f);
        foreach (var p in pts)
        {
            var c = ToScreen(l, p.X, p.Y, area, k);
            if (p.OutX != 0 || p.OutY != 0)
            {
                var o = ToScreen(l, p.X + p.OutX, p.Y + p.OutY, area, k); var i = ToScreen(l, p.X + p.InX, p.Y + p.InY, area, k);
                ds.DrawLine(i, o, Color.FromArgb(160, col.R, col.G, col.B), 1);
                ds.FillCircle(o, 3, col); ds.FillCircle(i, 3, col);
            }
            ds.FillRectangle(c.X - 4, c.Y - 4, 8, 8, Color.FromArgb(255, 255, 255, 255));
            ds.DrawRectangle(c.X - 4, c.Y - 4, 8, 8, col, 1.5f);
        }
    }

    public PreviewOverlay()
    {
        IsTabStop = true;
        _canvas = new CanvasControl { Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent) };
        _canvas.Draw += OnDraw;
        _canvas.PointerPressed += OnPressed;
        _canvas.PointerMoved += OnMoved;
        _canvas.PointerReleased += (_, e) => { _mode = Mode.None; _penDragging = false; _dragPoint = null; _canvas.ReleasePointerCapture(e.Pointer); };
        _canvas.DoubleTapped += (_, e) => { if (_penClip != null) { FinishPen(); e.Handled = true; } };
        KeyDown += (_, e) =>
        {
            if (_penClip == null) return;
            if (e.Key == Windows.System.VirtualKey.Escape) { CancelPen(); e.Handled = true; }
            else if (e.Key == Windows.System.VirtualKey.Enter) { FinishPen(); e.Handled = true; }
        };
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

    private bool _guides;
    /// <summary>Title-safe (80%) and action-safe (90%) frames plus a rule-of-thirds grid.</summary>
    public bool ShowGuides { get => _guides; set { _guides = value; _canvas.Invalidate(); } }

    private void DrawGuides(CanvasDrawingSession ds)
    {
        if (!_guides || _s == null) return;
        var (a, _) = View();
        var col = Color.FromArgb(110, 255, 255, 255);
        void Frame(double f) => ds.DrawRectangle((float)(a.X + a.Width * (1 - f) / 2), (float)(a.Y + a.Height * (1 - f) / 2), (float)(a.Width * f), (float)(a.Height * f), col, 1);
        Frame(0.9); Frame(0.8);
        for (int i = 1; i < 3; i++)
        {
            float x = (float)(a.X + a.Width * i / 3), y = (float)(a.Y + a.Height * i / 3);
            ds.DrawLine(x, (float)a.Y, x, (float)(a.Y + a.Height), Color.FromArgb(70, 255, 255, 255), 1);
            ds.DrawLine((float)a.X, y, (float)(a.X + a.Width), y, Color.FromArgb(70, 255, 255, 255), 1);
        }
        float cx = (float)(a.X + a.Width / 2), cy = (float)(a.Y + a.Height / 2);
        ds.DrawLine(cx - 8, cy, cx + 8, cy, col, 1); ds.DrawLine(cx, cy - 8, cx, cy + 8, col, 1);
    }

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
        DrawGuides(ds);
        if (_s == null || SelectedLayer(out var c) is not { } l || c == null || l.Kind == LayerKind.Adjustment) return;
        var (area, k) = View();
        var accent = Color.FromArgb(255, 96, 205, 255);
        var maskCol = Color.FromArgb(255, 255, 200, 61);
        foreach (var m in c.Masks.Where(m => m.Shape == MaskShape.Path && m.Points.Count >= 3)) DrawPath(ds, l, m.Points, true, area, k, maskCol);
        if (_penClip == c.Id)
        {
            DrawPath(ds, l, _pen, false, area, k, Color.FromArgb(255, 255, 90, 160));
            ds.DrawText("Pen: click to add points, drag for curves. Click the first point or press Enter to close. Esc cancels.",
                (float)area.X + 8, (float)area.Y + 8, Color.FromArgb(255, 255, 255, 255), new Microsoft.Graphics.Canvas.Text.CanvasTextFormat { FontSize = 13 });
            return;
        }
        if (c.CornerPin)
        {
            var pins = Enumerable.Range(0, 4).Select(i => new Vector2((float)(area.X + Animation.Value(c, Prop.PinX(i), l.LocalTime) * k), (float)(area.Y + Animation.Value(c, Prop.PinY(i), l.LocalTime) * k))).ToArray();
            using (var quad = CanvasGeometry.CreatePolygon(ds, pins)) ds.DrawGeometry(quad, Color.FromArgb(255, 61, 255, 160), 1.5f);
            foreach (var pp in pins) { ds.FillCircle(pp, 6, Color.FromArgb(255, 61, 255, 160)); ds.DrawCircle(pp, 6, Color.FromArgb(255, 0, 0, 0), 1); }
            return;
        }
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
        if (SelectedLayer(out var c) is not { } l || c == null || l.Kind == LayerKind.Adjustment) { if (_penClip != null) CancelPen(); EmptyClick?.Invoke(); return; }
        var (area, k) = View();
        var v = new Vector2((float)p.X, (float)p.Y);
        Focus(FocusState.Programmatic);
        if (_penClip != null)
        {
            if (_penClip != c.Id) { CancelPen(); return; }
            if (pt.Properties.IsRightButtonPressed) { CancelPen(); return; }
            if (_pen.Count >= 3 && Vector2.Distance(ToScreen(l, _pen[0].X, _pen[0].Y, area, k), v) < 10) { FinishPen(); return; }
            var (fx, fy) = ToLayer(l, p, area, k);
            _pen.Add(new MaskPoint { X = fx, Y = fy });
            _penDragging = true;
            _mode = Mode.Pen;
            _canvas.CapturePointer(e.Pointer);
            _canvas.Invalidate();
            e.Handled = true;
            return;
        }
        // Corner pins
        if (c.CornerPin)
        {
            for (int i = 0; i < 4; i++)
            {
                var pp = new Vector2((float)(area.X + Animation.Value(c, Prop.PinX(i), l.LocalTime) * k), (float)(area.Y + Animation.Value(c, Prop.PinY(i), l.LocalTime) * k));
                if (Vector2.Distance(pp, v) < 10) { _mode = Mode.Pin; _pinIndex = i; _canvas.CapturePointer(e.Pointer); e.Handled = true; return; }
            }
            EmptyClick?.Invoke();
            return;
        }
        // Drag a point of a pen mask.
        foreach (var m in c.Masks.Where(m => m.Shape == MaskShape.Path))
            for (int i = 0; i < m.Points.Count; i++)
                if (Vector2.Distance(ToScreen(l, m.Points[i].X, m.Points[i].Y, area, k), v) < 8)
                {
                    _dragPoint = (m.Id, i); _mode = Mode.MaskPoint;
                    _canvas.CapturePointer(e.Pointer); e.Handled = true;
                    return;
                }
        var cs = Corners(l, area, k);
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
        if (_mode == Mode.Pen && _penDragging && _pen.Count > 0)
        {
            // Dragging out a handle makes the point smooth (symmetrical handles).
            var (fx, fy) = ToLayer(l, p, area, k);
            var last = _pen[^1];
            last.OutX = fx - last.X; last.OutY = fy - last.Y; last.InX = -last.OutX; last.InY = -last.OutY;
            _canvas.Invalidate();
            return;
        }
        if (_mode == Mode.MaskPoint && _dragPoint is (Guid mid, int idx))
        {
            var (fx, fy) = ToLayer(l, p, area, k);
            _s.UpdateMask(c.Id, mid, "Move mask point", m => { if (idx < m.Points.Count) { m.Points[idx].X = fx; m.Points[idx].Y = fy; } });
            return;
        }
        if (_mode == Mode.Pin)
        {
            _s.SetProperties(c.Id, "Move pin", (Prop.PinX(_pinIndex), Math.Round((p.X - area.X) / k, 1)), (Prop.PinY(_pinIndex), Math.Round((p.Y - area.Y) / k, 1)));
            return;
        }
        if (_penClip != null) return;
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
