using System.Numerics;
using FlowCut.App.Services;
using FlowCut.Core.Editing;
using FlowCut.Core.Model;
using FlowCut.Core.Time;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Graphics.DirectX;
using Windows.UI;

namespace FlowCut.App.Views;

public enum TimelineTool { Select, Blade, Slip, Slide, Roll }

/// <summary>
/// Multi-track timeline drawn with Win2D: ruler, track headers, clips with filmstrip
/// thumbnails, transitions, playhead and snap guides. Handles select / move / trim /
/// blade / slip / slide / roll, magnetic snapping, zoom and drag-and-drop from the bin.
/// </summary>
public sealed partial class TimelineView : UserControl
{
    private const float HeaderW = 156, RulerH = 28, EdgePx = 7;
    private readonly CanvasControl _canvas;
    private readonly ScrollBar _hbar, _vbar;
    private readonly Slider _zoom;
    private readonly ToggleButton _snapBtn, _magBtn;
    private readonly Dictionary<TimelineTool, ToggleButton> _toolBtns = new();
    private readonly List<FrameworkElement> _proOnly = new();
    private readonly Dictionary<Guid, CanvasBitmap> _bitmaps = new();

    private EditorSession? _s;
    private MediaLibrary? _lib;
    private double _pps = 60;        // pixels per second
    private double _scrollSec;       // left edge of the view, seconds
    private double _scrollY;
    private Drag? _drag;
    private Point _hover;
    private long? _snapLine;
    private bool _updatingBars;

    public TimelineView()
    {
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // ---- toolbar
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Padding = new Thickness(8, 6, 8, 6) };
        Grid.SetColumnSpan(bar, 2);
        ToggleButton AddTool(TimelineTool t, string glyph, string tip, bool pro = false)
        {
            var b = new ToggleButton { Content = Icon(glyph), Padding = new Thickness(8, 5, 8, 5), IsChecked = t == TimelineTool.Select };
            ToolTipService.SetToolTip(b, tip);
            b.Click += (_, _) => SetTool(t);
            _toolBtns[t] = b;
            if (pro) _proOnly.Add(b);
            bar.Children.Add(b);
            return b;
        }
        Button Btn(string glyph, string tip, Action a)
        {
            var b = new Button { Content = Icon(glyph), Padding = new Thickness(8, 5, 8, 5) };
            ToolTipService.SetToolTip(b, tip);
            b.Click += (_, _) => a();
            bar.Children.Add(b);
            return b;
        }
        AddTool(TimelineTool.Select, "\uE8B0", "Select, move and trim (V)");
        AddTool(TimelineTool.Blade, "\uE8C6", "Blade: click a clip to cut it (C)");
        AddTool(TimelineTool.Slip, "\uE8AB", "Slip: change which part of the source plays (Y)", true);
        AddTool(TimelineTool.Slide, "\uE8AC", "Slide: move a clip between its neighbours (U)", true);
        AddTool(TimelineTool.Roll, "\uE8AD", "Roll: move a cut between two clips (N)", true);
        bar.Children.Add(Sep());
        Btn("\uE7A7", "Undo (Ctrl+Z)", () => _s?.Undo());
        Btn("\uE7A6", "Redo (Ctrl+Y)", () => _s?.Redo());
        Btn("\uE8C6", "Split at playhead (Ctrl+K)", () => _s?.SplitAtPlayhead());
        Btn("\uE74D", "Delete (Del) · Shift+Del ripples", () => _s?.DeleteSelected(false));
        bar.Children.Add(Sep());
        _snapBtn = new ToggleButton { Content = Icon("\uE8E9"), IsChecked = true, Padding = new Thickness(8, 5, 8, 5) };
        ToolTipService.SetToolTip(_snapBtn, "Snapping (Shift+S)");
        bar.Children.Add(_snapBtn);
        _magBtn = new ToggleButton { Content = Icon("\uE71B"), IsChecked = true, Padding = new Thickness(8, 5, 8, 5) };
        ToolTipService.SetToolTip(_magBtn, "Magnetic main track: no gaps, clips push each other");
        _magBtn.Click += (_, _) => _s?.SetMagnetic(_magBtn.IsChecked == true);
        bar.Children.Add(_magBtn);
        var addTrack = new DropDownButton { Content = Icon("\uE710"), Padding = new Thickness(8, 5, 8, 5) };
        ToolTipService.SetToolTip(addTrack, "Add track");
        var mf = new MenuFlyout();
        var av = new MenuFlyoutItem { Text = "Video track" }; av.Click += (_, _) => _s?.AddTrack(TrackKind.Video);
        var aa = new MenuFlyoutItem { Text = "Audio track" }; aa.Click += (_, _) => _s?.AddTrack(TrackKind.Audio);
        mf.Items.Add(av); mf.Items.Add(aa);
        addTrack.Flyout = mf;
        bar.Children.Add(addTrack);
        bar.Children.Add(Sep());
        bar.Children.Add(new FontIcon { Glyph = "\uE71E", FontSize = 14, FontFamily = IconFont, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) });
        _zoom = new Slider { Minimum = 0, Maximum = 100, Value = ZoomToSlider(60), Width = 160, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) };
        _zoom.ValueChanged += (_, e) => { if (!_updatingBars) SetZoom(SliderToZoom(e.NewValue), null); };
        ToolTipService.SetToolTip(_zoom, "Time scale — or Shift+scroll / Ctrl+scroll over the timeline");
        bar.Children.Add(_zoom);
        Btn("\uE9A6", "Zoom to fit (Shift+Z)", ZoomToFit);
        root.Children.Add(bar);

        // ---- canvas + scrollbars
        _canvas = new CanvasControl { AllowDrop = true, IsTabStop = true };
        _canvas.Draw += OnDraw;
        _canvas.CreateResources += (_, _) => _bitmaps.Clear();
        _canvas.PointerPressed += OnPressed;
        _canvas.DoubleTapped += (_, e) =>
        {
            if (_s == null) return;
            var (_, _, clip, _) = Hit(e.GetPosition(_canvas));
            if (clip is { Kind: ClipKind.Precomp, CompId: Guid id }) { _s.OpenComp(id); e.Handled = true; }
        };
        _canvas.PointerMoved += OnMoved;
        _canvas.PointerReleased += OnReleased;
        _canvas.PointerCaptureLost += (_, _) => EndDrag(commit: true);
        _canvas.PointerWheelChanged += OnWheel;
        _canvas.PointerExited += (_, _) => { _hover = new Point(-1, -1); _canvas.Invalidate(); };
        _canvas.DragOver += OnDragOver;
        _canvas.Drop += OnDrop;
        _canvas.SizeChanged += (_, _) => UpdateBars();
        Grid.SetRow(_canvas, 1);
        root.Children.Add(_canvas);

        _vbar = new ScrollBar { Orientation = Orientation.Vertical, IndicatorMode = ScrollingIndicatorMode.MouseIndicator };
        _vbar.ValueChanged += (_, e) => { if (!_updatingBars) { _scrollY = e.NewValue; _canvas.Invalidate(); } };
        Grid.SetRow(_vbar, 1); Grid.SetColumn(_vbar, 1);
        root.Children.Add(_vbar);
        _hbar = new ScrollBar { Orientation = Orientation.Horizontal, IndicatorMode = ScrollingIndicatorMode.MouseIndicator };
        _hbar.ValueChanged += (_, e) => { if (!_updatingBars) { _scrollSec = e.NewValue; _canvas.Invalidate(); } };
        Grid.SetRow(_hbar, 2);
        root.Children.Add(_hbar);
        Content = root;
        ProMode = false;
    }

    private static readonly Microsoft.UI.Xaml.Media.FontFamily IconFont = new("Segoe Fluent Icons,Segoe MDL2 Assets");
    private static FontIcon Icon(string glyph) => new() { Glyph = glyph, FontSize = 14, FontFamily = IconFont };
    private static Border Sep() => new() { Width = 1, Margin = new Thickness(4, 4, 4, 4), Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Color.FromArgb(60, 128, 128, 128)) };

    // ------------------------------------------------------------------ public API

    public TimelineTool Tool { get; private set; } = TimelineTool.Select;
    public bool Snapping { get => _snapBtn.IsChecked == true; set => _snapBtn.IsChecked = value; }

    /// <summary>Raised when the user asks to save clips as a template.</summary>
    public event Action<IReadOnlyList<Guid>>? SaveTemplateRequested;

    /// <summary>Raised when files from Explorer are dropped: paths, time, target track (may be null).</summary>
    public event Action<IReadOnlyList<string>, long, Guid?>? FilesDropped;

    private bool _pro;
    public bool ProMode
    {
        get => _pro;
        set
        {
            _pro = value;
            foreach (var e in _proOnly) e.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            if (!value && Tool is TimelineTool.Slip or TimelineTool.Slide or TimelineTool.Roll) SetTool(TimelineTool.Select);
        }
    }

    public void Attach(EditorSession session, MediaLibrary library)
    {
        _s = session;
        _lib = library;
        session.Changed += (_, c) =>
        {
            if ((c & SessionChange.Playhead) != 0) FollowPlayhead();
            if ((c & (SessionChange.Structure | SessionChange.History | SessionChange.Canvas)) != 0)
            {
                _magBtn.IsChecked = session.Sequence.Magnetic;
                UpdateBars();
            }
            _canvas.Invalidate();
        };
        library.ThumbnailsChanged += () => _canvas.Invalidate();
        UpdateBars();
    }

    public void SetTool(TimelineTool t)
    {
        if (!_pro && t is TimelineTool.Slip or TimelineTool.Slide or TimelineTool.Roll) return;
        Tool = t;
        foreach (var (k, b) in _toolBtns) b.IsChecked = k == t;
        _canvas.Invalidate();
    }

    public void ZoomBy(double factor) => SetZoom(_pps * factor, null);

    public void ZoomToFit()
    {
        if (_s == null) return;
        double secs = Math.Max(1, Flicks.ToSeconds(_s.Sequence.Duration));
        double w = Math.Max(100, _canvas.ActualWidth - HeaderW - 40);
        _scrollSec = 0;
        SetZoom(w / secs, null);
    }

    public void Invalidate() => _canvas.Invalidate();

    /// <summary>Parts of the timeline cached for RAM preview (drawn as a green bar under the ruler).</summary>
    public Func<IReadOnlyList<(long Start, long End)>>? RamRanges { get; set; }

    // ------------------------------------------------------------------ geometry

    private static double ZoomToSlider(double pps) => Math.Log(pps / 2) / Math.Log(400.0 / 2) * 100; // 2..800 px/s, logarithmic
    private static double SliderToZoom(double v) => 2 * Math.Pow(400.0, v / 100);

    private void SetZoom(double pps, double? anchorX)
    {
        pps = Math.Clamp(pps, 2, 800);
        double ax = anchorX ?? XOf(_s?.Playhead ?? 0);
        if (ax < HeaderW || ax > _canvas.ActualWidth) ax = HeaderW;
        double tAnchor = SecAt(ax);
        _pps = pps;
        _scrollSec = Math.Max(0, tAnchor - (ax - HeaderW) / _pps);
        _updatingBars = true; _zoom.Value = ZoomToSlider(pps); _updatingBars = false;
        UpdateBars();
        _canvas.Invalidate();
    }

    private float XOf(long t) => (float)(HeaderW + (Flicks.ToSeconds(t) - _scrollSec) * _pps);
    private double SecAt(double x) => (x - HeaderW) / _pps + _scrollSec;
    private long TimeAt(double x) => Math.Max(0, Flicks.FromSeconds(SecAt(x)));
    private long SnapThreshold => Flicks.FromSeconds(8 / _pps);

    private sealed record Row(Track Track, float Y, float H);

    private List<Row> Rows()
    {
        var rows = new List<Row>();
        if (_s == null) return rows;
        float y = RulerH - (float)_scrollY;
        var seq = _s.Sequence;
        foreach (var t in seq.VideoTracks.Reverse().Concat(seq.AudioTracks))
        {
            float h = t == seq.MainTrack ? 68 : t.Kind == TrackKind.Audio ? 48 : 56;
            rows.Add(new Row(t, y, h));
            y += h + 2;
        }
        return rows;
    }

    private Row? RowAt(double y) => Rows().FirstOrDefault(r => y >= r.Y && y < r.Y + r.H);

    private void UpdateBars()
    {
        if (_s == null) return;
        _updatingBars = true;
        double viewSecs = Math.Max(0.1, (_canvas.ActualWidth - HeaderW) / _pps);
        double total = Flicks.ToSeconds(_s.Sequence.Duration) + viewSecs * 0.5;
        _hbar.Minimum = 0;
        _hbar.Maximum = Math.Max(0, total - viewSecs);
        _hbar.ViewportSize = viewSecs;
        _hbar.LargeChange = viewSecs * 0.8;
        _hbar.SmallChange = viewSecs * 0.1;
        _scrollSec = Math.Clamp(_scrollSec, 0, Math.Max(0, _hbar.Maximum));
        _hbar.Value = _scrollSec;
        var rows = Rows();
        double content = rows.Count == 0 ? 0 : rows[^1].Y + rows[^1].H + _scrollY - RulerH + 20;
        double view = Math.Max(1, _canvas.ActualHeight - RulerH);
        _vbar.Maximum = Math.Max(0, content - view);
        _vbar.ViewportSize = view;
        _vbar.Visibility = _vbar.Maximum > 0 ? Visibility.Visible : Visibility.Collapsed;
        _scrollY = Math.Clamp(_scrollY, 0, _vbar.Maximum);
        _vbar.Value = _scrollY;
        _updatingBars = false;
    }

    private void FollowPlayhead()
    {
        if (_s == null || _drag != null) return;
        float x = XOf(_s.Playhead);
        double w = _canvas.ActualWidth;
        if (x > w - 30 || x < HeaderW)
        {
            _scrollSec = Math.Max(0, Flicks.ToSeconds(_s.Playhead) - (w - HeaderW) * 0.1 / _pps);
            UpdateBars();
        }
    }

    // ------------------------------------------------------------------ drawing

    private bool Dark => ActualTheme != ElementTheme.Light;
    private static Color C(uint argb) => Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);

    private static Color KindColor(MediaKind k) => k switch
    {
        MediaKind.Audio => C(0xFF1F9D63),
        MediaKind.Image => C(0xFF1A9C95),
        _ => C(0xFF3A6DF0),
    };

    private void OnDraw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        var ds = args.DrawingSession;
        float W = (float)sender.ActualWidth, H = (float)sender.ActualHeight;
        var bg = Dark ? C(0xFF15151B) : C(0xFFF3F3F7);
        var headBg = Dark ? C(0xFF1D1D25) : C(0xFFE9E9F0);
        var text = Dark ? C(0xFFE8E8EE) : C(0xFF202028);
        var subtle = Dark ? C(0xFF8C8C9C) : C(0xFF6A6A78);
        ds.Clear(bg);
        if (_s == null) return;
        var seq = _s.Sequence;
        var small = new CanvasTextFormat { FontSize = 11, FontFamily = "Segoe UI", WordWrapping = CanvasWordWrapping.NoWrap };
        var label = new CanvasTextFormat { FontSize = 12, FontFamily = "Segoe UI Semibold", WordWrapping = CanvasWordWrapping.NoWrap };
        var icons = new CanvasTextFormat { FontSize = 14, FontFamily = "Segoe Fluent Icons", WordWrapping = CanvasWordWrapping.NoWrap };

        // ---- tracks
        foreach (var r in Rows())
        {
            if (r.Y > H || r.Y + r.H < RulerH) continue;
            var lane = r.Track == seq.MainTrack ? (Dark ? C(0xFF1A1E2A) : C(0xFFE6ECF8)) : (Dark ? C(0xFF18181F) : C(0xFFEEEEF3));
            ds.FillRectangle(HeaderW, r.Y, W - HeaderW, r.H, lane);
            using (ds.CreateLayer(1f, new Rect(HeaderW, RulerH, Math.Max(0, W - HeaderW), Math.Max(0, H - RulerH))))
                foreach (var c in r.Track.Clips) DrawClip(ds, r, c, label, small, text);
        }

        // ---- move ghost
        if (_drag is { Mode: DragMode.Move, Moved: true } md && _s.Sequence.Find(md.ClipId) is (Track, Clip mc))
        {
            var row = Rows().FirstOrDefault(x => x.Track.Id == md.GhostTrack);
            if (row != null)
            {
                float gx = XOf(md.GhostStart), gw = (float)(Flicks.ToSeconds(mc.Duration) * _pps);
                ds.FillRoundedRectangle(gx, row.Y + 3, gw, row.H - 6, 6, 6, Color.FromArgb(70, 255, 255, 255));
                ds.DrawRoundedRectangle(gx, row.Y + 3, gw, row.H - 6, 6, 6, Color.FromArgb(220, 255, 255, 255), 2);
            }
        }

        // ---- headers (drawn after lanes so they cover clips scrolled under them)
        foreach (var r in Rows())
        {
            if (r.Y > H || r.Y + r.H < RulerH) continue;
            using var layer = ds.CreateLayer(1f, new Rect(0, RulerH, HeaderW, Math.Max(0, H - RulerH)));
            ds.FillRectangle(0, r.Y, HeaderW - 1, r.H, headBg);
            ds.FillRectangle(0, r.Y, 3, r.H, r.Track.Kind == TrackKind.Audio ? KindColor(MediaKind.Audio) : KindColor(MediaKind.Video));
            ds.DrawText(r.Track.Name, 12, r.Y + 8, text, label);
            float iy = r.Y + r.H - 24;
            int i = 0;
            foreach (var (glyph, on, _) in HeaderIcons(r.Track))
            {
                var col = on ? C(0xFFFF6B6B) : subtle;
                ds.DrawText(glyph, 12 + i * 26, iy, col, icons);
                i++;
            }
        }

        // ---- ruler
        ds.FillRectangle(0, 0, W, RulerH, headBg);
        DrawRuler(ds, W, small, subtle);
        ds.FillRectangle(0, 0, HeaderW, RulerH, headBg);
        ds.DrawText(Timecode.Format(_s.Playhead, seq.Rate), 10, 6, text, new CanvasTextFormat { FontSize = 12, FontFamily = "Cascadia Mono, Consolas" });

        // ---- RAM preview cache bar
        if (RamRanges?.Invoke() is { Count: > 0 } ram)
            foreach (var (a, b) in ram)
            {
                float xa = Math.Max(HeaderW, XOf(a)), xb = Math.Min(W, XOf(b));
                if (xb > xa) ds.FillRectangle(xa, RulerH - 3, xb - xa, 3, C(0xFF3DDC84));
            }

        // ---- markers
        foreach (var mk in seq.Markers)
        {
            float markX = XOf(mk.Time);
            if (markX < HeaderW || markX > W) continue;
            var markCol = C(FlowCut.Core.Rendering.FrameEvaluator.ParseColor(mk.Color));
            using (var tri = Microsoft.Graphics.Canvas.Geometry.CanvasGeometry.CreatePolygon(ds, new[] { new Vector2(markX - 5, RulerH - 10), new Vector2(markX + 5, RulerH - 10), new Vector2(markX, RulerH - 2) }))
                ds.FillGeometry(tri, markCol);
            ds.DrawLine(markX, RulerH, markX, H, Color.FromArgb(70, markCol.R, markCol.G, markCol.B), 1);
            if (mk.Label.Length > 0 && mk.Label != "Beat") ds.DrawText(mk.Label, markX + 6, 2, markCol, small);
        }

        // ---- snap guide, blade hover, playhead
        if (_snapLine is long sl) { float x = XOf(sl); ds.DrawLine(x, RulerH, x, H, C(0xFFFFC83D), 1); }
        if (Tool == TimelineTool.Blade && _hover.X > HeaderW && _hover.Y > RulerH && RowAt(_hover.Y) is Row br)
        {
            float x = (float)_hover.X;
            ds.DrawLine(x, br.Y, x, br.Y + br.H, C(0xFFFF4D6D), 2);
        }
        float px = XOf(_s.Playhead);
        if (px >= HeaderW)
        {
            ds.DrawLine(px, 0, px, H, Colors(0xFFFFFFFF, 0xFF101018), 1.5f);
            using var head = Microsoft.Graphics.Canvas.Geometry.CanvasGeometry.CreatePolygon(ds, new[] { new Vector2(px - 6, 0), new Vector2(px + 6, 0), new Vector2(px + 6, 10), new Vector2(px, 16), new Vector2(px - 6, 10) });
            ds.FillGeometry(head, Colors(0xFFFFFFFF, 0xFF101018));
        }
    }

    private Color Colors(uint dark, uint light) => Dark ? C(dark) : C(light);

    private void DrawRuler(CanvasDrawingSession ds, float W, CanvasTextFormat fmt, Color col)
    {
        double fps = _s!.Sequence.Rate.Value;
        double[] steps = { 1 / fps, 2 / fps, 5 / fps, 10 / fps, 0.5, 1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 1800 };
        double step = steps.FirstOrDefault(s => s * _pps >= 80, 1800);
        double minor = step >= 1 ? step / 5 : step / 2;
        double t0 = Math.Floor(_scrollSec / minor) * minor;
        for (double t = t0; ; t += minor)
        {
            float x = (float)(HeaderW + (t - _scrollSec) * _pps);
            if (x > W) break;
            if (x < HeaderW) continue;
            bool major = Math.Abs(t / step - Math.Round(t / step)) < 1e-6;
            ds.DrawLine(x, major ? 14 : 20, x, RulerH, col, 1);
            if (major)
            {
                string lab = step < 1 && Math.Abs(t - Math.Round(t)) > 1e-6
                    ? $"{(int)Math.Round((t % 1) * fps)}f"
                    : Timecode.Short(Flicks.FromSeconds(t));
                ds.DrawText(lab, x + 4, 2, col, fmt);
            }
        }
    }

    private void DrawClip(CanvasDrawingSession ds, Row r, Clip c, CanvasTextFormat label, CanvasTextFormat small, Color text)
    {
        float x = XOf(c.Start), w = (float)(Flicks.ToSeconds(c.Duration) * _pps);
        float W = (float)_canvas.ActualWidth;
        if (x > W || x + w < HeaderW) return;
        var item = c.IsGenerated ? null : _lib?.Find(c.MediaId);
        var kind = item?.Asset.Kind ?? MediaKind.Video;
        var rect = new Rect(x + 0.5, r.Y + 3, Math.Max(2, w - 1), r.H - 6);
        bool sel = _s!.SelectedClipId == c.Id;
        var baseCol = c.Kind switch
        {
            ClipKind.Text => C(0xFFB05CF0),
            ClipKind.Shape => C(0xFFE0832F),
            ClipKind.Solid => C(0xFF5A5A6E),
            ClipKind.Adjustment => C(0xFF1F8F8A),
            ClipKind.Particles => C(0xFFD4537E),
            ClipKind.Null => C(0xFF4A4F63),
            ClipKind.Precomp => C(0xFF3E7A4F),
            ClipKind.Camera => C(0xFF6B4FA8),
            _ => KindColor(kind),
        };
        if (item?.Status == "Missing") baseCol = C(0xFF6A6A6A);
        ds.FillRoundedRectangle(rect, 6, 6, baseCol);
        using (ds.CreateLayer(1f, Microsoft.Graphics.Canvas.Geometry.CanvasGeometry.CreateRoundedRectangle(ds, rect, 6, 6)))
        {
            // Filmstrip: the thumbnail repeated across the clip.
            if (item?.ThumbFrame is { } tf && r.H > 40)
            {
                if (!_bitmaps.TryGetValue(c.MediaId, out var bmp))
                {
                    bmp = CanvasBitmap.CreateFromBytes(ds, tf.Data, tf.Width, tf.Height, DirectXPixelFormat.B8G8R8A8UIntNormalized);
                    _bitmaps[c.MediaId] = bmp;
                }
                float th = r.H - 6 - 18, tw = th * tf.Width / tf.Height;
                for (float tx = (float)rect.X; tx < rect.X + rect.Width && tx < W; tx += tw)
                {
                    if (tx + tw < HeaderW) continue;
                    ds.DrawImage(bmp, new Rect(tx, r.Y + 3 + 18, tw, th), new Rect(0, 0, tf.Width, tf.Height), 0.9f);
                }
            }
            else if (kind == MediaKind.Audio)
            {
                // Placeholder waveform (real waveforms arrive in Phase 2).
                float mid = r.Y + 3 + 18 + (r.H - 24) / 2;
                for (float wx = (float)rect.X + 2; wx < rect.X + rect.Width; wx += 3)
                {
                    float a = (float)(Math.Abs(Math.Sin(wx * 0.13) * Math.Sin(wx * 0.031)) * (r.H - 30) / 2) + 1;
                    ds.DrawLine(wx, mid - a, wx, mid + a, Color.FromArgb(120, 255, 255, 255), 1.5f);
                }
            }
            ds.FillRectangle((float)rect.X, (float)rect.Y, (float)rect.Width, 18, Color.FromArgb(70, 0, 0, 0));
            string name = c.IsGenerated ? (c.Name ?? c.Kind.ToString()) : item?.Name ?? "Missing media";
            if (Math.Abs(c.Speed - 1) > 1e-6) name += c.Speed == 0 ? "  freeze" : $"  {c.Speed:0.##}×";
            if (Animation.IsAnimated(c, Prop.Speed)) name += "  ramp";
            if (c.Reverse) name += "  reversed";
            if (c.Effects.Count > 0) name += $"  fx{c.Effects.Count}";
            ds.DrawText(name, (float)rect.X + 6, (float)rect.Y + 1, Microsoft.UI.Colors.White, small);
            // Audio fades as ramps
            if (c.FadeIn > 0) ds.DrawLine((float)rect.X, (float)(rect.Y + rect.Height), (float)(rect.X + Flicks.ToSeconds(c.FadeIn) * _pps), (float)rect.Y + 18, Color.FromArgb(200, 255, 255, 255), 1.5f);
            if (c.FadeOut > 0) ds.DrawLine((float)(rect.X + rect.Width - Flicks.ToSeconds(c.FadeOut) * _pps), (float)rect.Y + 18, (float)(rect.X + rect.Width), (float)(rect.Y + rect.Height), Color.FromArgb(200, 255, 255, 255), 1.5f);
        }
        // Transition marker centred on the cut
        if (c.TransitionIn is { } tr)
        {
            float tw = Math.Max(10, (float)(Flicks.ToSeconds(tr.Duration) * _pps));
            var tr0 = new Rect(x - tw / 2, r.Y + 3, tw, r.H - 6);
            ds.FillRoundedRectangle(tr0, 4, 4, Color.FromArgb(90, 255, 255, 255));
            ds.DrawLine((float)tr0.X, (float)tr0.Y, (float)(tr0.X + tr0.Width), (float)(tr0.Y + tr0.Height), Color.FromArgb(200, 255, 255, 255), 1);
            ds.DrawLine((float)tr0.X, (float)(tr0.Y + tr0.Height), (float)(tr0.X + tr0.Width), (float)tr0.Y, Color.FromArgb(200, 255, 255, 255), 1);
        }
        if (sel)
        {
            // Keyframe markers along the bottom edge
            foreach (var kt in c.Keyframes.Values.SelectMany(k => k).Select(k => k.Time).Where(t => t >= 0 && t <= c.Duration).Distinct())
            {
                float kx = XOf(c.Start + kt), ky = (float)(rect.Y + rect.Height - 6);
                using var dia = Microsoft.Graphics.Canvas.Geometry.CanvasGeometry.CreatePolygon(ds, new[] { new Vector2(kx, ky - 4), new Vector2(kx + 4, ky), new Vector2(kx, ky + 4), new Vector2(kx - 4, ky) });
                ds.FillGeometry(dia, C(0xFFFFC83D));
            }
            ds.DrawRoundedRectangle(rect, 6, 6, Microsoft.UI.Colors.White, 2);
            ds.FillRoundedRectangle(new Rect(rect.X, rect.Y, 5, rect.Height), 2, 2, Microsoft.UI.Colors.White);
            ds.FillRoundedRectangle(new Rect(rect.X + rect.Width - 5, rect.Y, 5, rect.Height), 2, 2, Microsoft.UI.Colors.White);
        }
    }

    private IEnumerable<(string Glyph, bool On, string Action)> HeaderIcons(Track t)
    {
        if (t.Kind == TrackKind.Video) yield return (t.Hidden ? "\uED1A" : "\uE890", t.Hidden, "hide");
        yield return (t.Muted ? "\uE74F" : "\uE767", t.Muted, "mute");
        yield return ("\uE7C1", t.Solo, "solo"); // headphones-like marker: solo
        if (_pro) yield return (t.Locked ? "\uE72E" : "\uE785", t.Locked, "lock");
    }

    // ------------------------------------------------------------------ hit testing

    private enum Zone { None, Ruler, Header, Body, LeftEdge, RightEdge, Cut }

    private (Zone Zone, Row? Row, Clip? Clip, Clip? Right) Hit(Point p)
    {
        if (p.Y < RulerH) return p.X > HeaderW ? (Zone.Ruler, null, null, null) : (Zone.None, null, null, null);
        var row = RowAt(p.Y);
        if (row == null) return (Zone.None, null, null, null);
        if (p.X < HeaderW) return (Zone.Header, row, null, null);
        long t = TimeAt(p.X);
        foreach (var c in row.Track.Clips)
        {
            float x0 = XOf(c.Start), x1 = XOf(c.End);
            if (p.X < x0 - EdgePx || p.X > x1 + EdgePx) continue;
            var next = row.Track.AdjacentAfter(c);
            if (Math.Abs(p.X - x1) <= EdgePx && next != null && (Tool == TimelineTool.Roll || IsAltDown())) return (Zone.Cut, row, c, next);
            if (x1 - x0 > EdgePx * 3)
            {
                if (Math.Abs(p.X - x0) <= EdgePx) return (Zone.LeftEdge, row, c, null);
                if (Math.Abs(p.X - x1) <= EdgePx) return (Zone.RightEdge, row, c, null);
            }
            if (c.Start <= t && t < c.End) return (Zone.Body, row, c, null);
        }
        return (Zone.None, row, null, null);
    }

    private static bool IsAltDown() =>
        InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Menu).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
    private static bool IsShiftDown() =>
        InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Shift).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

    private void UpdateCursor(Point p)
    {
        var (zone, _, _, _) = Hit(p);
        var shape = zone switch
        {
            Zone.LeftEdge or Zone.RightEdge or Zone.Cut => InputSystemCursorShape.SizeWestEast,
            Zone.Body when Tool == TimelineTool.Blade => InputSystemCursorShape.Cross,
            Zone.Body when Tool is TimelineTool.Slip or TimelineTool.Slide => InputSystemCursorShape.SizeWestEast,
            Zone.Body => InputSystemCursorShape.SizeAll,
            Zone.Ruler => InputSystemCursorShape.IBeam,
            _ => InputSystemCursorShape.Arrow,
        };
        ProtectedCursor = InputSystemCursor.Create(shape);
    }

    // ------------------------------------------------------------------ pointer input

    private enum DragMode { Scrub, Move, TrimL, TrimR, Slip, Slide, Roll, Key }

    private sealed class Drag
    {
        public DragMode Mode;
        public Guid ClipId;
        public double StartX;
        public long PressTime, OrigStart, LastTime;
        public Guid GhostTrack;
        public long GhostStart;
        public bool Moved;
        public long KeyTime; // keyframe drag: the key's current clip-local time
        public string Key = Guid.NewGuid().ToString("N");
    }

    /// <summary>The keyframe time (clip-local) under the pointer on the selected clip, if any.</summary>
    private long? KeyAt(Row? row, Clip? clip, Point p)
    {
        if (_s == null || row == null || clip == null || _s.SelectedClipId != clip.Id) return null;
        float ky = row.Y + 3 + (row.H - 6) - 6;
        if (Math.Abs(p.Y - ky) > 7) return null;
        foreach (var kt in EditorSession.KeyTimes(clip))
            if (Math.Abs(XOf(clip.Start + kt) - p.X) <= 6) return kt;
        return null;
    }

    private void ShowKeyMenu(Clip clip, long kt, Point p)
    {
        var s = _s!;
        var menu = new MenuFlyout();
        void Add(MenuFlyoutItemBase item) => menu.Items.Add(item);
        var ease = new MenuFlyoutSubItem { Text = "Easing" };
        foreach (var (k, name) in new[] { (EasingKind.Linear, "Linear"), (EasingKind.EaseIn, "Ease in"), (EasingKind.EaseOut, "Ease out"), (EasingKind.EaseInOut, "Ease in and out"),
                                          (EasingKind.Hold, "Hold (jump)"), (EasingKind.Overshoot, "Overshoot"), (EasingKind.Bounce, "Bounce"), (EasingKind.Elastic, "Elastic") })
        {
            var i = new MenuFlyoutItem { Text = name };
            i.Click += (_, _) => s.SetEasingAt(clip.Id, kt, k);
            ease.Items.Add(i);
        }
        Add(ease);
        var go = new MenuFlyoutItem { Text = "Move playhead here" }; go.Click += (_, _) => s.SetPlayhead(clip.Start + kt); Add(go);
        var copy = new MenuFlyoutItem { Text = "Copy keyframes" }; copy.Click += (_, _) => s.CopyKeysAt(clip.Id, kt); Add(copy);
        if (s.HasCopiedKeys) { var paste = new MenuFlyoutItem { Text = "Paste keyframes at playhead" }; paste.Click += (_, _) => s.PasteKeys(clip.Id); Add(paste); }
        Add(new MenuFlyoutSeparator());
        var del = new MenuFlyoutItem { Text = "Delete keyframes" }; del.Click += (_, _) => s.DeleteKeysAt(clip.Id, kt); Add(del);
        menu.ShowAt(_canvas, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions { Position = p });
    }

    private void OnPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_s == null) return;
        var pt = e.GetCurrentPoint(_canvas);
        var p = pt.Position;
        var (zone, row, clip, right) = Hit(p);

        if (pt.Properties.IsRightButtonPressed)
        {
            if (KeyAt(row, clip, p) is long rk) ShowKeyMenu(clip!, rk, p);
            else if (clip != null) { _s.Select(clip.Id); ShowClipMenu(clip, p); }
            else if (zone == Zone.Ruler) ShowMarkerMenu(p);
            return;
        }
        if (!pt.Properties.IsLeftButtonPressed) return;
        _canvas.CapturePointer(e.Pointer);
        long t = TimeAt(p.X);

        switch (zone)
        {
            case Zone.Ruler:
                _drag = new Drag { Mode = DragMode.Scrub };
                _s.SetPlayhead(_s.Sequence.Rate.Snap(t));
                return;
            case Zone.Header when row != null:
                int idx = (int)((p.X - 12) / 26);
                var ic = HeaderIcons(row.Track).ElementAtOrDefault(idx);
                if (ic.Action != null && p.Y > row.Y + row.H - 28)
                {
                    var id = row.Track.Id;
                    switch (ic.Action)
                    {
                        case "hide": _s.UpdateTrack(id, "Show/hide track", tr => tr.Hidden = !tr.Hidden); break;
                        case "mute": _s.UpdateTrack(id, "Mute track", tr => tr.Muted = !tr.Muted); break;
                        case "lock": _s.UpdateTrack(id, "Lock track", tr => tr.Locked = !tr.Locked); break;
                        case "solo": _s.UpdateTrack(id, "Solo track", tr => tr.Solo = !tr.Solo); break;
                    }
                }
                return;
            case Zone.None:
                _s.Select(null);
                _drag = new Drag { Mode = DragMode.Scrub };
                _s.SetPlayhead(_s.Sequence.Rate.Snap(t));
                return;
        }
        if (clip == null) return;

        // Grab a keyframe diamond on the selected clip and slide it in time.
        if (Tool == TimelineTool.Select && KeyAt(row, clip, p) is long kt)
        {
            _drag = new Drag { Mode = DragMode.Key, ClipId = clip.Id, StartX = p.X, PressTime = t, KeyTime = kt };
            _s.SetPlayhead(clip.Start + kt);
            return;
        }

        if (Tool == TimelineTool.Blade && zone == Zone.Body)
        {
            long cut = Snapping ? Snapper.Snap(t, new[] { _s.Playhead }, SnapThreshold) ?? t : t;
            _s.SplitAt(clip.Id, cut);
            return;
        }

        _s.Select(clip.Id);
        var d = new Drag { ClipId = clip.Id, StartX = p.X, PressTime = t, OrigStart = clip.Start, LastTime = t, GhostTrack = row!.Track.Id, GhostStart = clip.Start };
        d.Mode = zone switch
        {
            Zone.Cut => DragMode.Roll,
            Zone.LeftEdge => DragMode.TrimL,
            Zone.RightEdge => DragMode.TrimR,
            _ => Tool switch { TimelineTool.Slip => DragMode.Slip, TimelineTool.Slide => DragMode.Slide, _ => DragMode.Move },
        };
        _drag = d;
    }

    private void OnMoved(object sender, PointerRoutedEventArgs e)
    {
        var p = e.GetCurrentPoint(_canvas).Position;
        _hover = p;
        if (_s == null) return;
        var d = _drag;
        if (d == null) { UpdateCursor(p); if (Tool == TimelineTool.Blade) _canvas.Invalidate(); return; }
        long t = TimeAt(p.X);
        if (!d.Moved && Math.Abs(p.X - d.StartX) < 3 && d.Mode != DragMode.Scrub) return;
        d.Moved = true;
        var pts = Snapping ? _s.Editor.SnapPoints(_s.Playhead, d.ClipId).ToList() : new List<long>();
        long? snapped = null;
        switch (d.Mode)
        {
            case DragMode.Key when _s.Sequence.Find(d.ClipId) is (Track, Clip kc):
            {
                long target = kc.Start + d.KeyTime + (t - d.PressTime);
                if (Snapping) target = Snapper.Snap(target, pts, SnapThreshold) ?? target;
                long lt = Math.Clamp(_s.Sequence.Rate.Snap(target - kc.Start), 0, kc.Duration);
                if (lt != d.KeyTime && _s.MoveKeyTime(kc.Id, d.KeyTime, lt, "keydrag:" + d.Key))
                {
                    d.PressTime += lt - d.KeyTime;
                    d.KeyTime = lt;
                    _s.SetPlayhead(kc.Start + lt);
                }
                break;
            }
            case DragMode.Scrub:
                _s.SetPlayhead(_s.Sequence.Rate.Snap(t));
                break;
            case DragMode.Move when _s.Sequence.Find(d.ClipId) is (Track from, Clip c):
            {
                long ns = Math.Max(0, d.OrigStart + (t - d.PressTime));
                ns = Snapping ? Snapper.SnapClip(ns, c.Duration, pts, SnapThreshold, out snapped) : ns;
                d.GhostStart = _s.Sequence.Rate.Snap(Math.Max(0, ns));
                var row = RowAt(p.Y);
                if (row != null && row.Track.Kind == from.Kind && !row.Track.Locked) d.GhostTrack = row.Track.Id;
                break;
            }
            case DragMode.TrimL:
            {
                long nt = Snapping ? Snapper.Snap(t, pts, SnapThreshold) ?? t : t;
                if (nt != t) snapped = nt;
                _s.TrimStart(d.ClipId, nt, "drag" + d.Key);
                break;
            }
            case DragMode.TrimR:
            {
                long nt = Snapping ? Snapper.Snap(t, pts, SnapThreshold) ?? t : t;
                if (nt != t) snapped = nt;
                _s.TrimEnd(d.ClipId, nt, IsShiftDown(), "drag" + d.Key);
                break;
            }
            case DragMode.Roll:
            {
                long nt = Snapping ? Snapper.Snap(t, pts, SnapThreshold) ?? t : t;
                if (nt != t) snapped = nt;
                _s.Roll(d.ClipId, nt);
                break;
            }
            case DragMode.Slip:
                // Dragging right reveals earlier source material, like Premiere.
                if (_s.Slip(d.ClipId, -(t - d.LastTime))) d.LastTime = t;
                break;
            case DragMode.Slide:
                if (_s.Slide(d.ClipId, t - d.LastTime)) d.LastTime = t;
                break;
        }
        _snapLine = snapped;
        _canvas.Invalidate();
    }

    private void OnReleased(object sender, PointerRoutedEventArgs e)
    {
        EndDrag(commit: true);
        _canvas.ReleasePointerCapture(e.Pointer);
    }

    private void EndDrag(bool commit)
    {
        var d = _drag;
        _drag = null;
        _snapLine = null;
        if (d == null || _s == null) return;
        if (commit && d.Mode == DragMode.Move && d.Moved)
            _s.MoveClip(d.ClipId, d.GhostTrack, d.GhostStart);
        _canvas.Invalidate();
    }

    /// <summary>
    /// Mouse wheel: scroll through time. Shift+wheel or Ctrl+wheel (and trackpad pinch): change the time scale
    /// around the mouse. Alt+wheel, or the wheel over the track headers: scroll the tracks up and down.
    /// Sideways trackpad swipes scroll through time.
    /// </summary>
    private void OnWheel(object sender, PointerRoutedEventArgs e)
    {
        var pt = e.GetCurrentPoint(_canvas);
        int delta = pt.Properties.MouseWheelDelta;
        var mods = e.KeyModifiers;
        bool zoom = mods.HasFlag(Windows.System.VirtualKeyModifiers.Shift) || mods.HasFlag(Windows.System.VirtualKeyModifiers.Control);
        bool vertical = mods.HasFlag(Windows.System.VirtualKeyModifiers.Menu) || (pt.Position.X < HeaderW && !zoom);
        if (zoom && !pt.Properties.IsHorizontalMouseWheel)
            SetZoom(_pps * Math.Pow(1.0018, delta), Math.Max(HeaderW, pt.Position.X)); // smooth with trackpads, ~25% per notch
        else if (vertical && !pt.Properties.IsHorizontalMouseWheel)
        {
            _scrollY = Math.Clamp(_scrollY - delta / 2.0, 0, _vbar.Maximum);
            UpdateBars();
        }
        else
        {
            // Wheel down / swipe right moves later in time; one notch ≈ 80 px.
            double px = pt.Properties.IsHorizontalMouseWheel ? delta : -delta;
            _scrollSec = Math.Max(0, _scrollSec + px / 120.0 * 80 / _pps);
            UpdateBars();
        }
        _canvas.Invalidate();
        e.Handled = true;
    }

    // ------------------------------------------------------------------ context menu

    private void ShowClipMenu(Clip clip, Point p)
    {
        var s = _s!;
        var menu = new MenuFlyout();
        void Add(string text, Action a) { var i = new MenuFlyoutItem { Text = text }; i.Click += (_, _) => a(); menu.Items.Add(i); }
        long t = TimeAt(p.X);
        Add("Split here", () => s.SplitAt(clip.Id, t));
        Add("Delete", () => s.DeleteSelected(false));
        Add("Ripple delete", () => s.DeleteSelected(true));
        var isVideoTrack = s.Sequence.Find(clip.Id) is (Track tr, _) && tr.Kind == TrackKind.Video;
        if (isVideoTrack)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            var sub = new MenuFlyoutSubItem { Text = clip.TransitionIn == null ? "Add transition in" : "Change transition" };
            foreach (var type in Enum.GetValues<TransitionType>())
            {
                var i = new MenuFlyoutItem { Text = Ui.TransitionName(type) };
                i.Click += (_, _) => s.SetTransition(clip.Id, new Transition { Type = type, Duration = clip.TransitionIn?.Duration ?? Flicks.PerSecond / 2 });
                sub.Items.Add(i);
            }
            menu.Items.Add(sub);
            if (clip.TransitionIn != null) Add("Remove transition", () => s.SetTransition(clip.Id, null));
            menu.Items.Add(new MenuFlyoutSeparator());
            Add("Precompose clip", () => s.Precompose(new[] { clip.Id }));
            Add("Precompose everything here", () =>
                s.Precompose(s.Sequence.Tracks.Where(x => x.Kind == TrackKind.Video).SelectMany(x => x.Clips).Where(o => o.Start < clip.End && o.End > clip.Start).Select(o => o.Id).ToList()));
            if (clip.Kind == ClipKind.Precomp && clip.CompId is Guid cid) Add("Open precomp", () => s.OpenComp(cid));
            if (clip.Kind == ClipKind.Media) Add("Extract audio", () => s.ExtractAudio(clip.Id));
            var split = new MenuFlyoutSubItem { Text = "Split screen (clips at the playhead)" };
            foreach (var (lay, name) in new[] { (EditorSession.SplitLayout.SideBySide, "Side by side"), (EditorSession.SplitLayout.Stacked, "Top and bottom"),
                                                (EditorSession.SplitLayout.ThreeColumns, "Three columns"), (EditorSession.SplitLayout.Grid2x2, "Four (2 × 2)"), (EditorSession.SplitLayout.BigAndSmall, "Picture in picture") })
            {
                var item = new MenuFlyoutItem { Text = name };
                item.Click += (_, _) => s.ApplySplitScreen(lay);
                split.Items.Add(item);
            }
            menu.Items.Add(split);
            Add("Save as template…", () => SaveTemplateRequested?.Invoke(new[] { clip.Id }));
            Add("Save everything here as template…", () => SaveTemplateRequested?.Invoke(
                s.Sequence.Tracks.SelectMany(x => x.Clips).Where(o => o.Start < clip.End && o.End > clip.Start).Select(o => o.Id).ToList()));
        }
        menu.ShowAt(_canvas, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions { Position = p });
    }

    private void ShowMarkerMenu(Point p)
    {
        var s = _s!;
        long t = s.Sequence.Rate.Snap(TimeAt(p.X));
        var menu = new MenuFlyout();
        void Add(string text, Action a) { var i = new MenuFlyoutItem { Text = text }; i.Click += (_, _) => a(); menu.Items.Add(i); }
        Add("Add marker here (M at the playhead)", () => s.AddMarker(t));
        var near = s.Sequence.Markers.OrderBy(m => Math.Abs(m.Time - t)).FirstOrDefault();
        if (near != null && Math.Abs(XOf(near.Time) - p.X) < 12) Add("Remove this marker", () => s.RemoveMarker(near.Id));
        if (s.Sequence.Markers.Count > 0) Add($"Clear all markers ({s.Sequence.Markers.Count})", () => s.ClearMarkers());
        menu.ShowAt(_canvas, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions { Position = p });
    }

    // ------------------------------------------------------------------ drag & drop

    private void OnDragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.Text) || e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = "Add to timeline";
            e.Handled = true;
        }
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        if (_s == null) return;
        e.Handled = true;
        var p = e.GetPosition(_canvas);
        long t = _s.Sequence.Rate.Snap(TimeAt(Math.Max(HeaderW, p.X)));
        var row = RowAt(p.Y);
        if (e.DataView.Contains(StandardDataFormats.Text))
        {
            var txt = await e.DataView.GetTextAsync();
            if (txt.StartsWith(MediaDragPrefix) && Guid.TryParse(txt[MediaDragPrefix.Length..], out var id))
                _s.AddToTimeline(id, t, row?.Track.Id);
        }
        else if (e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            var items = await e.DataView.GetStorageItemsAsync();
            var paths = items.Select(i => i.Path).Where(pth => !string.IsNullOrEmpty(pth)).ToList();
            if (paths.Count > 0) FilesDropped?.Invoke(paths, t, row?.Track.Id);
        }
    }

    public const string MediaDragPrefix = "flowcut-media:";
}
