using FlowCut.App.Views;
using FlowCut.Core.Model;
using FlowCut.Core.Time;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.Storage.Pickers;

namespace FlowCut.App;

/// <summary>Inspector: transform with keyframes, text/shape/particle settings, effects, masks, speed, audio, transitions.</summary>
public sealed partial class MainWindow
{
    /// <summary>Animated rows to refresh when the playhead moves (value shown at the playhead).</summary>
    private readonly List<(FrameworkElement Control, string Prop, double DisplayScale, ToggleButton Watch)> _animRows = new();
    private bool _updatingInspector;
    private static string[]? _fonts;

    /// <summary>Runs an edit coming from the inspector without rebuilding the inspector (keeps slider drags smooth).</summary>
    private void FromInspector(Action a)
    {
        if (_updatingInspector) return;
        _fromInspector = true;
        try { a(); } finally { _fromInspector = false; }
    }

    // ================================================================== building blocks

    private static TextBlock Note(string text) => new() { Text = text, FontSize = 12, Opacity = 0.7, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) };

    /// <summary>A property row with value control, stopwatch (animate), add-keyframe and graph buttons.</summary>
    private FrameworkElement AnimRow(Clip c, string prop, string label, double scale, double min, double max, double step, int decimals, bool slider = false)
    {
        var id = c.Id;
        double v = Animation.Value(c, prop, _session.LocalTime(c)) * scale;
        FrameworkElement ctl;
        if (slider)
        {
            var sl = Ui.Slider(Math.Clamp(v, min, max), min, max, step);
            sl.ValueChanged += (_, e) => FromInspector(() => _session.SetProperty(id, prop, e.NewValue / scale));
            ctl = sl;
        }
        else
        {
            var nb = Ui.Number(v, min, max, step, decimals);
            nb.ValueChanged += (_, e) => { if (!double.IsNaN(e.NewValue)) FromInspector(() => _session.SetProperty(id, prop, e.NewValue / scale)); };
            ctl = nb;
        }
        bool animated = Animation.IsAnimated(c, prop);
        var watch = new ToggleButton { Content = new FontIcon { Glyph = "", FontSize = 13 }, IsChecked = animated, Padding = new Thickness(5), MinWidth = 0 };
        ToolTipService.SetToolTip(watch, "Animate (stopwatch): adds a keyframe at the playhead. Click again to stop animating.");
        watch.Click += (_, _) => _session.ToggleAnimation(id, prop);
        var key = new Button { Content = new FontIcon { Glyph = "", FontSize = 11 }, Padding = new Thickness(5), MinWidth = 0, IsEnabled = animated };
        ToolTipService.SetToolTip(key, "Add a keyframe at the playhead");
        key.Click += (_, _) => _session.AddKeyframe(id, prop);
        var graph = new Button { Content = new FontIcon { Glyph = "", FontSize = 12 }, Padding = new Thickness(5), MinWidth = 0, IsEnabled = animated, Visibility = _settings.ProMode ? Visibility.Visible : Visibility.Collapsed };
        ToolTipService.SetToolTip(graph, "Open in the graph editor");
        graph.Click += (_, _) => { RightTabs.SelectedItem = GraphTab; Graph.Show(prop); };

        var fx = ExpressionButton(c, prop);

        var g = new Grid { ColumnSpacing = 4, Margin = new Thickness(0, 2, 0, 2) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(92) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (int i = 0; i < 4; i++) g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var lab = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, Opacity = 0.75, TextTrimming = TextTrimming.CharacterEllipsis };
        if (animated) lab.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 255, 200, 61));
        g.Children.Add(lab);
        Grid.SetColumn(ctl, 1); g.Children.Add(ctl);
        Grid.SetColumn(watch, 2); g.Children.Add(watch);
        Grid.SetColumn(key, 3); g.Children.Add(key);
        Grid.SetColumn(graph, 4); g.Children.Add(graph);
        if (fx != null) { Grid.SetColumn(fx, 5); g.Children.Add(fx); }
        if (c.Expressions.ContainsKey(prop)) lab.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 96, 205, 255));
        _animRows.Add((ctl, prop, scale, watch));
        return g;
    }

    /// <summary>ƒx: expression editor with one-click behaviours (no code needed) and live error messages.</summary>
    private Button? ExpressionButton(Clip c, string prop)
    {
        if (prop == Prop.Speed) return null;
        var id = c.Id;
        bool has = c.Expressions.TryGetValue(prop, out var current);
        var btn = new Button { Content = new TextBlock { Text = "ƒx", FontSize = 12, FontStyle = Windows.UI.Text.FontStyle.Italic, FontWeight = has ? Microsoft.UI.Text.FontWeights.Bold : Microsoft.UI.Text.FontWeights.Normal }, Padding = new Thickness(6, 3, 6, 3), MinWidth = 0 };
        ToolTipService.SetToolTip(btn, has ? "Expression: " + current : "Add an expression or behaviour (wiggle, loop, spin…)");
        var flyout = new Flyout();
        btn.Flyout = flyout;
        // The editor is built only when opened: the Inspector has many rows and is rebuilt often.
        flyout.Opening += (_, _) => { if (flyout.Content == null) flyout.Content = BuildExpressionPanel(id, prop, current); };
        return btn;
    }

    private StackPanel BuildExpressionPanel(Guid id, string prop, string? current)
    {
        var panel = new StackPanel { Spacing = 8, Width = 330 };
        panel.Children.Add(new TextBlock { Text = "Behaviours", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        var box = new TextBox { Text = current ?? "", PlaceholderText = "e.g. wiggle(2, 30)", FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Cascadia Mono, Consolas"), AcceptsReturn = false };
        var err = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 255, 120, 100)) };
        void Show() => err.Text = Expressions.Validate(box.Text) is { } e && box.Text.Trim().Length > 0 ? e : Expressions.ErrorFor(id, prop) ?? "";
        var presets = new VariableSizedWrapGrid { Orientation = Orientation.Horizontal, ItemWidth = 108, ItemHeight = 34 };
        bool angle = prop == Prop.Rotation, opac = prop == Prop.Opacity, sc = prop == Prop.Scale;
        string amt = angle ? "15" : opac ? "0.3" : sc ? "0.1" : "40";
        foreach (var (name, expr) in new[]
        {
            ("Wiggle", $"wiggle(3, {amt})"), ("Gentle drift", $"wiggle(0.5, {amt}, 2)"), ("Jitter", $"wiggle(12, {(angle ? "4" : opac ? "0.15" : sc ? "0.03" : "8")})"),
            ("Loop", "loopOut(\"cycle\")"), ("Ping-pong", "loopOut(\"pingpong\")"), ("Keep going", "loopOut(\"continue\")"),
            (angle ? "Spin" : "Drift", angle ? "value + time * 90" : opac ? "value" : sc ? "value + time * 0.05" : "value + time * 60"),
            ("Pulse", sc ? "value * (1 + 0.08 * Math.sin(time * 6))" : opac ? "0.6 + 0.4 * Math.sin(time * 6)" : $"value + {amt} * Math.sin(time * 6)"),
            ("Blink", opac ? "Math.floor(time * 4) % 2" : "value"),
        })
        {
            if (expr == "value") continue;
            var b = new Button { Content = name, HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 0, 4, 4), Padding = new Thickness(4, 2, 4, 2), FontSize = 12 };
            b.Click += (_, _) => { box.Text = expr; _session.SetExpression(id, prop, expr); Show(); };
            presets.Children.Add(b);
        }
        panel.Children.Add(presets);
        panel.Children.Add(new TextBlock { Text = "Expression", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        panel.Children.Add(box);
        panel.Children.Add(err);
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var apply = new Button { Content = "Apply", Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
        apply.Click += (_, _) => { if (Expressions.Validate(box.Text) == null || box.Text.Trim().Length == 0) _session.SetExpression(id, prop, box.Text); Show(); };
        var remove = new Button { Content = "Remove" };
        remove.Click += (_, _) => { box.Text = ""; _session.SetExpression(id, prop, null); err.Text = ""; };
        row.Children.Add(apply); row.Children.Add(remove);
        panel.Children.Add(row);
        panel.Children.Add(new TextBlock
        {
            FontSize = 11, Opacity = 0.7, TextWrapping = TextWrapping.Wrap,
            Text = "Use value (the keyframed value), time (seconds), and functions like " + string.Join(", ", Expressions.FunctionNames.Take(6)) + ". Link to another layer by its name: layer(\"Logo\").x + 100",
        });
        box.TextChanged += (_, _) => Show();
        box.KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Enter) { if (Expressions.Validate(box.Text) == null) _session.SetExpression(id, prop, box.Text); Show(); } };
        Show();
        return panel;
    }

    /// <summary>Called when the playhead moves: animated values change over time.</summary>
    private void RefreshAnimatedValues()
    {
        if (_session.Selected is not (Track _, Clip c)) return;
        _updatingInspector = true;
        try
        {
            foreach (var (ctl, prop, scale, _) in _animRows)
            {
                if (!Animation.IsAnimated(c, prop) && !c.Expressions.ContainsKey(prop)) continue;
                double v = Animation.Value(c, prop, _session.LocalTime(c)) * scale;
                if (ctl is NumberBox nb) nb.Value = Math.Round(v, 3);
                else if (ctl is Slider sl) sl.Value = Math.Clamp(v, sl.Minimum, sl.Maximum);
            }
        }
        finally { _updatingInspector = false; }
    }

    private DropDownButton ColorButton(string? hex, bool alpha, Action<string> onChange)
    {
        var btn = new DropDownButton { Content = string.IsNullOrEmpty(hex) ? "None" : hex.ToUpperInvariant(), HorizontalAlignment = HorizontalAlignment.Stretch };
        var picker = new ColorPicker { IsAlphaEnabled = alpha, Color = ParseColor(hex ?? "#FFFFFF") };
        if (alpha && hex?.TrimStart('#').Length == 8) picker.Color = Windows.UI.Color.FromArgb((byte)(FlowCut.Core.Rendering.FrameEvaluator.ParseColor(hex) >> 24), picker.Color.R, picker.Color.G, picker.Color.B);
        picker.ColorChanged += (_, e) =>
        {
            var c = e.NewColor;
            var s = alpha ? $"#{c.A:X2}{c.R:X2}{c.G:X2}{c.B:X2}" : $"#{c.R:X2}{c.G:X2}{c.B:X2}";
            btn.Content = s;
            FromInspector(() => onChange(s));
        };
        btn.Flyout = new Flyout { Content = picker };
        return btn;
    }

    private ToggleSwitch Switch(bool on, Action<bool> changed)
    {
        var t = new ToggleSwitch { IsOn = on, OnContent = "On", OffContent = "Off", MinWidth = 0 };
        t.Toggled += (_, _) => FromInspector(() => changed(t.IsOn));
        return t;
    }

    private NumberBox Num(double v, double min, double max, double step, int dec, Action<double> changed)
    {
        var nb = Ui.Number(v, min, max, step, dec);
        nb.ValueChanged += (_, e) => { if (!double.IsNaN(e.NewValue)) FromInspector(() => changed(e.NewValue)); };
        return nb;
    }

    // ================================================================== the inspector

    private void BuildInspector()
    {
        var p = InspectorPanel;
        p.Children.Clear();
        _animRows.Clear();
        if (_session.Selected is not (Track track, Clip clip)) { BuildProjectInspector(p); return; }
        var media = clip.IsGenerated ? null : _session.Project.FindMedia(clip.MediaId);
        var rate = _session.Sequence.Rate;
        var id = clip.Id;

        // ---- header
        if (clip.IsGenerated)
        {
            var name = new TextBox { Text = clip.Name ?? clip.Kind.ToString(), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 12, 0, 2) };
            name.LostFocus += (_, _) => { if (name.Text != clip.Name) _session.UpdateClip(id, "Rename", c => c.Name = name.Text); };
            p.Children.Add(name);
        }
        else p.Children.Add(new TextBlock { Text = media?.Name ?? "Missing media", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontSize = 15, Margin = new Thickness(0, 12, 0, 2), TextTrimming = TextTrimming.CharacterEllipsis });
        p.Children.Add(Note($"Starts {Timecode.Format(clip.Start, rate)}  ·  {Flicks.ToSeconds(clip.Duration):0.00} s" + (clip.IsGenerated ? "" : $"  ·  source from {Timecode.Short(clip.SourceIn)}")));

        if (track.Kind == TrackKind.Video)
        {
            if (clip.Kind == ClipKind.Text && clip.Text != null) BuildTextSection(p, clip);
            if (clip.Kind == ClipKind.Shape && clip.Shape != null) BuildShapeSection(p, clip);
            if (clip.Kind == ClipKind.Particles && clip.Particles != null) BuildParticleSection(p, clip);
            if (clip.Kind == ClipKind.Solid)
            {
                p.Children.Add(Ui.Header("Colour"));
                p.Children.Add(Ui.Row("Fill", ColorButton(clip.SolidColor, false, v => _session.UpdateClip(id, "Colour", c => c.SolidColor = v))));
            }
            if (clip.Kind == ClipKind.Adjustment)
                p.Children.Add(Note("Effects on an adjustment layer apply to everything on the tracks below it. Add effects from the Effects tab."));

            if (clip.Kind is not (ClipKind.Adjustment or ClipKind.Null or ClipKind.Camera)) BuildAnimationSection(p, clip);
            BuildAnimatorSection(p, clip);
            if (clip.Kind != ClipKind.Adjustment)
            {
                p.Children.Add(Ui.Header("Transform"));
                // One-click keyframe (CapCut style): captures the whole transform at the playhead.
                var kf = new Button { Content = "◆ Add keyframe here", HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 0, 0, 6) };
                kf.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
                ToolTipService.SetToolTip(kf, "Records the position, scale, rotation and opacity at the playhead. Move the playhead, change the clip, and press again to animate between them.");
                kf.Click += (_, _) => _session.AddKeyframeAtPlayhead(id);
                p.Children.Add(kf);
                p.Children.Add(AnimRow(clip, Prop.X, "Position X", 1, -10000, 10000, 1, 0));
                p.Children.Add(AnimRow(clip, Prop.Y, "Position Y", 1, -10000, 10000, 1, 0));
                p.Children.Add(AnimRow(clip, Prop.Scale, "Scale %", 100, 0, 2000, 1, 1));
                p.Children.Add(AnimRow(clip, Prop.Rotation, "Rotation °", 1, -3600, 3600, 1, 1));
                if (_settings.ProMode)
                {
                    p.Children.Add(AnimRow(clip, Prop.AnchorX, "Anchor X", 100, -500, 600, 1, 0));
                    p.Children.Add(AnimRow(clip, Prop.AnchorY, "Anchor Y", 100, -500, 600, 1, 0));
                }
                var reset = new Button { Content = "Reset transform", Margin = new Thickness(0, 4, 0, 0) };
                reset.Click += (_, _) => _session.UpdateClip(id, "Reset transform", c =>
                {
                    foreach (var pr in Prop.Transform.Where(x => x != Prop.Opacity)) c.Keyframes.Remove(pr);
                    c.X = c.Y = c.Rotation = 0; c.Scale = 1; c.AnchorX = c.AnchorY = 0.5;
                });
                p.Children.Add(reset);
                if (clip.Kind is ClipKind.Media or ClipKind.Precomp)
                {
                    var cm = clip.Masks.FirstOrDefault(m => m.IsCrop);
                    double cl = cm?.X ?? 0, ct = cm?.Y ?? 0, cr = cm == null ? 0 : 1 - cm.X - cm.W, cb = cm == null ? 0 : 1 - cm.Y - cm.H;
                    var crop = new Expander { Header = cm == null ? "Crop" : "Crop (on)", HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
                    var cpanel = new StackPanel();
                    Slider CS(string label, double v, Action<double> set)
                    {
                        var sl = Ui.Slider(Math.Round(v * 100), 0, 90, 1);
                        sl.ValueChanged += (_, e) => { set(e.NewValue / 100); FromInspector(() => _session.SetCrop(id, cl, ct, cr, cb)); };
                        cpanel.Children.Add(Ui.Row(label, sl));
                        return sl;
                    }
                    CS("Left %", cl, v => cl = v); CS("Right %", cr, v => cr = v); CS("Top %", ct, v => ct = v); CS("Bottom %", cb, v => cb = v);
                    var none = new Button { Content = "Reset crop" };
                    none.Click += (_, _) => _session.SetCrop(id, 0, 0, 0, 0);
                    cpanel.Children.Add(none);
                    crop.Content = cpanel;
                    p.Children.Add(crop);
                }
                if (clip.Kind == ClipKind.Camera)
                {
                    p.Children.Add(Ui.Header("Camera"));
                    p.Children.Add(AnimRow(clip, Prop.Z, "Dolly (Z)", 1, -20000, 20000, 1, 0));
                    p.Children.Add(AnimRow(clip, Prop.RotationY, "Pan °", 1, -360, 360, 1, 1));
                    p.Children.Add(AnimRow(clip, Prop.RotationX, "Tilt °", 1, -360, 360, 1, 1));
                    p.Children.Add(AnimRow(clip, Prop.Zoom, "Zoom (0 = 50 mm)", 1, 0, 50000, 10, 0));
                    p.Children.Add(AnimRow(clip, Prop.Aperture, "Depth of field", 1, 0, 200, 1, 1));
                    p.Children.Add(AnimRow(clip, Prop.Focus, "Focus distance (0 = auto)", 1, 0, 50000, 10, 0));
                    p.Children.Add(Note("The camera looks at every 3D layer. Position X/Y and Rotation (roll) are above. Depth of field blurs layers away from the focus distance."));
                }
                else
                {
                    p.Children.Add(Ui.Row("3D layer", Switch(clip.Is3D, on => _session.UpdateClip(id, "3D layer", c => c.Is3D = on))));
                    p.Children.Add(Ui.Row("Corner pin", Switch(clip.CornerPin, on => _session.SetCornerPin(id, on))));
                    if (clip.CornerPin)
                    {
                        string[] names = { "Top-left", "Top-right", "Bottom-right", "Bottom-left" };
                        for (int i = 0; i < 4; i++)
                        {
                            p.Children.Add(AnimRow(clip, Prop.PinX(i), names[i] + " X", 1, -20000, 20000, 1, 1));
                            p.Children.Add(AnimRow(clip, Prop.PinY(i), names[i] + " Y", 1, -20000, 20000, 1, 1));
                        }
                        p.Children.Add(Note("Drag the corner dots on the preview onto a surface, then use AI tools › Motion › Planar track to follow it."));
                    }
                    if (clip.Is3D)
                    {
                        p.Children.Add(AnimRow(clip, Prop.Z, "Position Z", 1, -20000, 20000, 1, 0));
                        p.Children.Add(AnimRow(clip, Prop.RotationX, "X rotation °", 1, -3600, 3600, 1, 1));
                        p.Children.Add(AnimRow(clip, Prop.RotationY, "Y rotation °", 1, -3600, 3600, 1, 1));
                        p.Children.Add(Ui.Row("Cast shadow", Switch(clip.CastShadow, on => _session.SetCastShadow(id, on))));
                        p.Children.Add(Note("Bigger Z is farther away. Add a Camera from Elements to fly around your 3D layers. Turn on the 3D Light (deselect everything) so lighting and shadows show."));
                    }
                }
                // Parenting: follow another layer (often a null object).
                var others = _session.Sequence.Tracks.Where(t => t.Kind == TrackKind.Video).SelectMany(t => t.Clips)
                    .Where(o => o.Id != clip.Id).Select(o => ((Guid?)o.Id, (o.Kind == ClipKind.Null ? "◇ " : "") + (o.Name ?? _session.Project.FindMedia(o.MediaId)?.Name ?? o.Kind.ToString()))).ToList();
                others.Insert(0, (null, "None"));
                var parent = Ui.Combo(others, clip.ParentId);
                parent.SelectionChanged += (_, _) => FromInspector(() => _session.SetParent(id, Ui.Selected<Guid?>(parent)));
                p.Children.Add(Ui.Row("Parent", parent));
                if (clip.Kind == ClipKind.Null) p.Children.Add(Note("A null is invisible. Set it as the Parent of other layers, then animate the null to move them all together."));
            }
            if (clip.Kind == ClipKind.Precomp && clip.CompId is Guid cid)
            {
                var open = new Button { Content = "Open precomp", Margin = new Thickness(0, 6, 0, 0) };
                open.Click += (_, _) => _session.OpenComp(cid);
                p.Children.Add(open);
            }
            p.Children.Add(Ui.Header("Compositing"));
            p.Children.Add(AnimRow(clip, Prop.Opacity, "Opacity %", 100, 0, 100, 1, 0, slider: true));
            var blend = Ui.Combo(Enum.GetValues<BlendMode>().Select(b => (b, b.ToString())), clip.Blend);
            blend.SelectionChanged += (_, _) => FromInspector(() => _session.UpdateClip(id, "Blend mode", c => c.Blend = Ui.Selected<BlendMode>(blend)));
            p.Children.Add(Ui.Row("Blend", blend));
            var matte = Ui.Combo(new[] { (MatteMode.None, "None"), (MatteMode.Alpha, "Alpha matte"), (MatteMode.AlphaInverted, "Alpha inverted"), (MatteMode.Luma, "Luma matte"), (MatteMode.LumaInverted, "Luma inverted") }, clip.Matte);
            ToolTipService.SetToolTip(matte, "Show this clip only through the layer on the track directly above (that layer is hidden).");
            matte.SelectionChanged += (_, _) => FromInspector(() => _session.UpdateClip(id, "Track matte", c => c.Matte = Ui.Selected<MatteMode>(matte)));
            p.Children.Add(Ui.Row("Track matte", matte));
            p.Children.Add(Ui.Row("Motion blur", Switch(clip.MotionBlur, on => _session.UpdateClip(id, "Motion blur", c => c.MotionBlur = on))));
            p.Children.Add(Ui.Row("Auto-orient", Switch(clip.AutoOrient, on => _session.UpdateClip(id, "Auto-orient", c => c.AutoOrient = on))));
            var flips = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            var fh = new ToggleButton { Content = "↔ Flip", IsChecked = clip.FlipH }; fh.Click += (_, _) => _session.UpdateClip(id, "Flip", c => c.FlipH = fh.IsChecked == true);
            var fv = new ToggleButton { Content = "↕ Flip", IsChecked = clip.FlipV }; fv.Click += (_, _) => _session.UpdateClip(id, "Flip", c => c.FlipV = fv.IsChecked == true);
            flips.Children.Add(fh); flips.Children.Add(fv);
            p.Children.Add(Ui.Row("Mirror", flips));
            if (clip.Kind == ClipKind.Media)
            {
                var bg = Ui.Combo(new[] { (BackgroundFill.None, "None"), (BackgroundFill.Blur, "Blurred copy"), (BackgroundFill.Color, "Colour") }, clip.Background);
                bg.SelectionChanged += (_, _) => FromInspector(() => _session.UpdateClip(id, "Background", c => c.Background = Ui.Selected<BackgroundFill>(bg)));
                p.Children.Add(Ui.Row("Background", bg));
                if (clip.Background == BackgroundFill.Color)
                    p.Children.Add(Ui.Row("Colour", ColorButton(clip.BackgroundColor, false, v => _session.UpdateClip(id, "Background colour", c => c.BackgroundColor = v))));
            }

            if (!clip.IsGenerated) BuildSpeedSection(p, clip);
            BuildEffectsSection(p, clip);
            if (clip.Kind != ClipKind.Adjustment) BuildMasksSection(p, clip);
            BuildTransitionSection(p, track, clip);
        }

        if (media?.HasAudio == true)
        {
            p.Children.Add(Ui.Header("Audio"));
            p.Children.Add(AnimRow(clip, Prop.Volume, "Volume %", 100, 0, 400, 1, 0, slider: true));
            p.Children.Add(Ui.Row("Fade in (s)", Num(Flicks.ToSeconds(clip.FadeIn), 0, Flicks.ToSeconds(clip.Duration), 0.1, 2, v => _session.UpdateClip(id, "Fade in", c => c.FadeIn = Flicks.FromSeconds(v)))));
            p.Children.Add(Ui.Row("Fade out (s)", Num(Flicks.ToSeconds(clip.FadeOut), 0, Flicks.ToSeconds(clip.Duration), 0.1, 2, v => _session.UpdateClip(id, "Fade out", c => c.FadeOut = Flicks.FromSeconds(v)))));
            if (track.Kind == TrackKind.Audio) BuildSpeedSection(p, clip);
        }

        p.Children.Add(Ui.Header("Clip"));
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        void Act(string text, Action a) { var b = new Button { Content = text }; b.Click += (_, _) => a(); actions.Children.Add(b); }
        Act("Split", () => _session.SplitAtPlayhead());
        Act("Delete", () => _session.DeleteSelected(false));
        Act("Ripple delete", () => _session.DeleteSelected(true));
        p.Children.Add(actions);
    }

    // ---------------------------------------------------------------- one-click animations (CapCut style)

    private AnimPhase _animPhase = AnimPhase.In;

    private void BuildAnimationSection(StackPanel p, Clip clip)
    {
        var id = clip.Id;
        p.Children.Add(Ui.Header("Animation"));
        var tabs = new SelectorBar();
        foreach (var ph in new[] { AnimPhase.In, AnimPhase.Out, AnimPhase.Loop })
            tabs.Items.Add(new SelectorBarItem { Text = ph == AnimPhase.In ? "In" : ph == AnimPhase.Out ? "Out" : "Loop", Tag = ph, IsSelected = ph == _animPhase });
        p.Children.Add(tabs);
        double maxLen = Math.Max(0.1, Math.Min(5, Flicks.ToSeconds(clip.Duration) / 2));
        var len = Ui.Slider(Math.Min(0.5, maxLen), 0.1, maxLen, 0.05);
        var lenRow = Ui.Row("Duration (s)", len);
        var grid = new VariableSizedWrapGrid { Orientation = Orientation.Horizontal, ItemWidth = 96, ItemHeight = 34, Margin = new Thickness(0, 4, 0, 0) };
        void Fill()
        {
            grid.Children.Clear();
            lenRow.Visibility = _animPhase == AnimPhase.Loop ? Visibility.Collapsed : Visibility.Visible;
            var none = new Button { Content = "None", HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 0, 4, 4), FontSize = 12 };
            none.Click += (_, _) => _session.ClearAnimation(id, _animPhase, len.Value);
            grid.Children.Add(none);
            foreach (var pr in AnimationPresets.All.Where(x => x.Phase == _animPhase))
            {
                var b = new Button { Content = pr.Name, HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 0, 4, 4), FontSize = 12 };
                b.Click += (_, _) =>
                {
                    _session.ApplyAnimation(id, pr.Id, pr.Phase, len.Value);
                    // Show it right away, like CapCut: jump to where it happens and play.
                    _session.SetPlayhead(pr.Phase == AnimPhase.Out ? Math.Max(clip.Start, clip.End - Flicks.FromSeconds(len.Value + 0.3)) : clip.Start);
                    _player.Play();
                };
                grid.Children.Add(b);
            }
        }
        tabs.SelectionChanged += (_, _) => { if (tabs.SelectedItem?.Tag is AnimPhase ph) { _animPhase = ph; Fill(); } };
        Fill();
        p.Children.Add(grid);
        p.Children.Add(lenRow);
    }

    // ---------------------------------------------------------------- stand-alone motion animators

    private void BuildAnimatorSection(StackPanel p, Clip clip)
    {
        var id = clip.Id;
        var head = new Grid { Margin = new Thickness(0, 10, 0, 0) };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var title = Ui.Header("Animate"); Grid.SetColumn(title, 0); head.Children.Add(title);

        var add = new DropDownButton { Content = "＋ Add", FontSize = 12 };
        var menu = new MenuFlyout();
        foreach (AnimatorType t in Enum.GetValues<AnimatorType>())
        {
            var item = new MenuFlyoutItem { Text = AnimatorCatalog.DisplayName(t) };
            ToolTipService.SetToolTip(item, AnimatorCatalog.Hint(t));
            var type = t;
            item.Click += (_, _) => { _session.AddAnimator(id, type); _session.SetPlayhead(clip.Start); _player.Play(); };
            menu.Items.Add(item);
        }
        add.Flyout = menu; Grid.SetColumn(add, 1); head.Children.Add(add);
        p.Children.Add(head);

        // One-click looks (tuned stacks).
        var looks = new VariableSizedWrapGrid { Orientation = Orientation.Horizontal, ItemWidth = 108, ItemHeight = 32, Margin = new Thickness(0, 2, 0, 2) };
        foreach (var combo in AnimatorCombos.All)
        {
            var b = new Button { Content = combo.Name, FontSize = 11, HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 0, 4, 4) };
            ToolTipService.SetToolTip(b, combo.Hint);
            var cid = combo.Id;
            b.Click += (_, _) => { _session.AddAnimatorCombo(id, cid); _session.SetPlayhead(clip.Start); _player.Play(); };
            looks.Children.Add(b);
        }
        p.Children.Add(looks);

        if (clip.Animators.Count == 0)
        {
            p.Children.Add(Note("Add a live motion like a head bob, pulse or sway. Stack several and tweak them with the sliders."));
            return;
        }

        for (int i = 0; i < clip.Animators.Count; i++)
        {
            int index = i;
            var anim = clip.Animators[i];
            var card = new StackPanel { Spacing = 2, Padding = new Thickness(8), Margin = new Thickness(0, 4, 0, 0),
                CornerRadius = new CornerRadius(6), Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"] };

            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var on = new CheckBox { IsChecked = anim.Enabled, MinWidth = 0, Margin = new Thickness(0, 0, 6, 0) };
            on.Checked += (_, _) => _session.ToggleAnimator(id, index, true);
            on.Unchecked += (_, _) => _session.ToggleAnimator(id, index, false);
            Grid.SetColumn(on, 0); row.Children.Add(on);
            var name = new TextBlock { Text = AnimatorCatalog.DisplayName(anim.Type), VerticalAlignment = VerticalAlignment.Center, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
            Grid.SetColumn(name, 1); row.Children.Add(name);
            var del = new Button { Content = "✕", FontSize = 11, Padding = new Thickness(6, 2, 6, 2) };
            del.Click += (_, _) => _session.RemoveAnimator(id, index);
            Grid.SetColumn(del, 2); row.Children.Add(del);
            card.Children.Add(row);

            foreach (var spec in AnimatorCatalog.Params(anim.Type))
            {
                double cur = anim.Params.TryGetValue(spec.Name, out var v) ? v : spec.Default;
                var sl = Ui.Slider(cur, spec.Min, spec.Max, spec.Step);
                var pn = spec.Name;
                sl.ValueChanged += (_, e) => FromInspector(() => _session.SetAnimatorParam(id, index, pn, e.NewValue));
                card.Children.Add(Ui.Row(spec.Unit.Length > 0 ? $"{spec.Label} ({spec.Unit})" : spec.Label, sl));
            }

            // Beat reactivity: make this motion pump with the clip's audio.
            var react = new CheckBox { Content = "React to audio", IsChecked = anim.Reactive, FontSize = 12, Margin = new Thickness(0, 2, 0, 0) };
            var sens = Ui.Slider(anim.Sensitivity, 0, 3, 0.1);
            var sensRow = Ui.Row("Sensitivity", sens);
            sensRow.Visibility = anim.Reactive ? Visibility.Visible : Visibility.Collapsed;
            react.Checked += (_, _) => { _session.SetAnimatorReactive(id, index, true); EnsureAudioEnvelope(id); sensRow.Visibility = Visibility.Visible; };
            react.Unchecked += (_, _) => { _session.SetAnimatorReactive(id, index, false); sensRow.Visibility = Visibility.Collapsed; };
            sens.ValueChanged += (_, e) => FromInspector(() => _session.SetAnimatorSensitivity(id, index, e.NewValue));
            card.Children.Add(react);
            card.Children.Add(sensRow);
            if (anim.Reactive) EnsureAudioEnvelope(id);
            p.Children.Add(card);
        }

        var clear = new Button { Content = "Remove all", FontSize = 12, Margin = new Thickness(0, 6, 0, 0) };
        clear.Click += (_, _) => _session.ClearAnimators(id);
        p.Children.Add(clear);
    }

    // ---------------------------------------------------------------- text, shape, particles

    private void BuildTextSection(StackPanel p, Clip clip)
    {
        var id = clip.Id; var t = clip.Text!;
        p.Children.Add(Ui.Header("Text"));
        var box = new TextBox { Text = t.Text, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 60 };
        box.TextChanged += (_, _) => FromInspector(() => _session.UpdateClip(id, "Edit text", c => { c.Text!.Text = box.Text; c.Name = box.Text.Split('\n')[0]; }));
        p.Children.Add(box);

        // One-click text styles (templates).
        p.Children.Add(new TextBlock { Text = "Styles", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 6, 0, 2) });
        var styles = new VariableSizedWrapGrid { Orientation = Orientation.Horizontal, ItemWidth = 108, ItemHeight = 32 };
        foreach (var title in TitlePresets.All)
        {
            var b = new Button { Content = title.Name, FontSize = 11, HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 0, 4, 4) };
            ToolTipService.SetToolTip(b, title.Hint);
            var tid = title.Id;
            b.Click += (_, _) => _session.ApplyTitlePreset(id, tid);
            styles.Children.Add(b);
        }
        p.Children.Add(styles);
        _fonts ??= Microsoft.Graphics.Canvas.Text.CanvasTextFormat.GetSystemFontFamilies().OrderBy(f => f).ToArray();
        // FlowCut's fonts first (each shown in itself), then everything installed on the PC.
        var font = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, MaxDropDownHeight = 460 };
        var bundled = Services.FontInstaller.BundledFamilies;
        // Only the current font is created up front; the full list (hundreds of fonts) is filled in when the list opens.
        var currentItem = new ComboBoxItem { Tag = t.Font, Content = new TextBlock { Text = t.Font, FontFamily = new Microsoft.UI.Xaml.Media.FontFamily(t.Font), FontSize = 15 } };
        font.Items.Add(currentItem);
        font.SelectedItem = currentItem;
        bool filled = false;
        font.DropDownOpened += (_, _) =>
        {
            if (filled) return;
            filled = true;
            var sel = font.SelectedItem as ComboBoxItem;
            void Head(string text) => font.Items.Add(new ComboBoxItem { Content = text, IsEnabled = false, FontSize = 11, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            if (bundled.Count > 0) Head("FLOWCUT FONTS");
            foreach (var f in bundled.Where(f => f != t.Font))
                font.Items.Add(new ComboBoxItem { Tag = f, Content = new TextBlock { Text = f, FontFamily = new Microsoft.UI.Xaml.Media.FontFamily(f), FontSize = 15 } });
            Head("ON THIS PC");
            foreach (var f in _fonts.Except(bundled).Where(f => f != t.Font)) font.Items.Add(new ComboBoxItem { Tag = f, Content = f });
            font.SelectedItem = sel;
        };
        font.SelectionChanged += (_, _) => { if (font.SelectedItem is ComboBoxItem { Tag: string f } && f != t.Font) FromInspector(() => _session.UpdateClip(id, "Font", c => c.Text!.Font = f)); };
        p.Children.Add(Ui.Row("Font", font));
        p.Children.Add(Ui.Row("Size", Num(t.Size, 4, 1000, 2, 0, v => _session.UpdateClip(id, "Text size", c => c.Text!.Size = v))));
        p.Children.Add(Ui.Row("Colour", ColorButton(t.Color, false, v => _session.UpdateClip(id, "Text colour", c => c.Text!.Color = v))));
        var style = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        var bold = new ToggleButton { Content = "B", IsChecked = t.Bold, FontWeight = Microsoft.UI.Text.FontWeights.Bold };
        bold.Click += (_, _) => _session.UpdateClip(id, "Bold", c => c.Text!.Bold = bold.IsChecked == true);
        var italic = new ToggleButton { Content = "I", IsChecked = t.Italic, FontStyle = Windows.UI.Text.FontStyle.Italic };
        italic.Click += (_, _) => _session.UpdateClip(id, "Italic", c => c.Text!.Italic = italic.IsChecked == true);
        var align = Ui.Combo(Enum.GetValues<TextAlign>().Select(a => (a, a.ToString())), t.Align);
        align.SelectionChanged += (_, _) => _session.UpdateClip(id, "Align", c => c.Text!.Align = Ui.Selected<TextAlign>(align));
        style.Children.Add(bold); style.Children.Add(italic); style.Children.Add(align);
        p.Children.Add(Ui.Row("Style", style));
        p.Children.Add(Ui.Row("Outline", Num(t.OutlineWidth, 0, 50, 0.5, 1, v => _session.UpdateClip(id, "Outline", c => c.Text!.OutlineWidth = v))));
        p.Children.Add(Ui.Row("Outline colour", ColorButton(t.OutlineColor, false, v => _session.UpdateClip(id, "Outline colour", c => c.Text!.OutlineColor = v))));
        p.Children.Add(Ui.Row("Shadow", Switch(t.Shadow, v => _session.UpdateClip(id, "Shadow", c => c.Text!.Shadow = v))));
        var bgRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        bgRow.Children.Add(Switch(t.Background != null, on => _session.UpdateClip(id, "Text box", c => c.Text!.Background = on ? "#B0000000" : null)));
        bgRow.Children.Add(ColorButton(t.Background ?? "#B0000000", true, v => _session.UpdateClip(id, "Box colour", c => c.Text!.Background = v)));
        p.Children.Add(Ui.Row("Box", bgRow));
        var anim = Ui.Combo(new[] { (TextAnimator.None, "None"), (TextAnimator.Typewriter, "Typewriter"), (TextAnimator.FadeByCharacter, "Fade in by character"), (TextAnimator.FadeByWord, "Fade in by word"), (TextAnimator.SlideUpByLine, "Slide up by line"),
            (TextAnimator.BounceLetters, "Letters bounce in"), (TextAnimator.PopLetters, "Letters pop in"), (TextAnimator.RotateLetters, "Letters spin in"),
            (TextAnimator.BlurLetters, "Letters un-blur"), (TextAnimator.DropLetters, "Letters drop in"), (TextAnimator.ZoomLetters, "Letters zoom in"), (TextAnimator.SlideLetters, "Letters slide in"), (TextAnimator.WaveLoop, "Wave (loops)"), (TextAnimator.FloatLoop, "Float (loops)"), (TextAnimator.SwayLoop, "Sway (loops)"), (TextAnimator.PulseLoop, "Pulse (loops)") }, t.Animator);
        anim.SelectionChanged += (_, _) => _session.UpdateClip(id, "Text animator", c => c.Text!.Animator = Ui.Selected<TextAnimator>(anim));
        p.Children.Add(Ui.Row("Animator", anim));
        p.Children.Add(Ui.Row("Reveal time (s)", Num(Flicks.ToSeconds(t.AnimatorDuration), 0.1, 30, 0.1, 1, v => _session.UpdateClip(id, "Reveal time", c => c.Text!.AnimatorDuration = Flicks.FromSeconds(v)))));
        var curve = Ui.Slider(t.Curve, -100, 100, 1);
        curve.ValueChanged += (_, e) => FromInspector(() => _session.UpdateClip(id, "Curve text", c => c.Text!.Curve = e.NewValue));
        p.Children.Add(Ui.Row("Curve", curve));
        var track = Ui.Slider(t.Tracking, -20, 100, 1);
        track.ValueChanged += (_, e) => FromInspector(() => _session.UpdateClip(id, "Letter spacing", c => c.Text!.Tracking = e.NewValue));
        p.Children.Add(Ui.Row("Letter spacing", track));

        // Text to speech (Windows voices): reads the text into a sound clip under it.
        var voices = Windows.Media.SpeechSynthesis.SpeechSynthesizer.AllVoices;
        if (voices.Count > 0)
        {
            var voice = Ui.Combo(voices.Select(v => (v.Id, $"{v.DisplayName} ({v.Language})")), Windows.Media.SpeechSynthesis.SpeechSynthesizer.DefaultVoice?.Id ?? voices[0].Id);
            p.Children.Add(Ui.Row("Voice", voice));
            var speak = new Button { Content = "Read aloud (text to speech)", HorizontalAlignment = HorizontalAlignment.Stretch };
            speak.Click += async (_, _) => await SpeakAsync(id, Ui.Selected<string>(voice));
            p.Children.Add(speak);
        }
    }

    private async Task SpeakAsync(Guid clipId, string? voiceId)
    {
        if (_session.Sequence.Find(clipId) is not (Track, Clip c) || c.Text is null || c.Text.Text.Trim().Length == 0) return;
        try
        {
            using var synth = new Windows.Media.SpeechSynthesis.SpeechSynthesizer();
            var v = Windows.Media.SpeechSynthesis.SpeechSynthesizer.AllVoices.FirstOrDefault(x => x.Id == voiceId);
            if (v != null) synth.Voice = v;
            using var stream = await synth.SynthesizeTextToStreamAsync(c.Text.Text.Replace('\n', ' '));
            var dir = Directory.CreateDirectory(Path.Combine(Services.AppPaths.Root, "Voice")).FullName;
            var path = Path.Combine(dir, $"Speech {DateTime.Now:yyyyMMdd HHmmss}.wav");
            using (var input = stream.AsStreamForRead())
            using (var file = File.Create(path)) await input.CopyToAsync(file);
            var items = await _library.ImportAsync(new[] { path });
            if (items.FirstOrDefault() is { } it) _session.AddToTimeline(it.Asset.Id, c.Start);
        }
        catch (Exception ex) { ShowMessage("Text to speech", ex.Message); }
    }

    private void BuildShapeSection(StackPanel p, Clip clip)
    {
        var id = clip.Id; var s = clip.Shape!;
        p.Children.Add(Ui.Header("Shape"));
        var type = Ui.Combo(new[] { (ShapeType.Rectangle, "Rectangle"), (ShapeType.RoundedRectangle, "Rounded rectangle"), (ShapeType.Ellipse, "Ellipse"), (ShapeType.Polygon, "Polygon"), (ShapeType.Star, "Star"), (ShapeType.Heart, "Heart"), (ShapeType.Arrow, "Arrow") }, s.Type);
        type.SelectionChanged += (_, _) => _session.UpdateClip(id, "Shape type", c => c.Shape!.Type = Ui.Selected<ShapeType>(type));
        p.Children.Add(Ui.Row("Type", type));
        p.Children.Add(Ui.Row("Width", Num(s.Width, 1, 8000, 2, 0, v => _session.UpdateClip(id, "Shape width", c => c.Shape!.Width = v))));
        p.Children.Add(Ui.Row("Height", Num(s.Height, 1, 8000, 2, 0, v => _session.UpdateClip(id, "Shape height", c => c.Shape!.Height = v))));
        if (s.Type == ShapeType.RoundedRectangle) p.Children.Add(Ui.Row("Corners", Num(s.CornerRadius, 0, 2000, 1, 0, v => _session.UpdateClip(id, "Corners", c => c.Shape!.CornerRadius = v))));
        if (s.Type is ShapeType.Polygon or ShapeType.Star)
            p.Children.Add(Ui.Row(s.Type == ShapeType.Star ? "Points" : "Sides", Num(s.Points, 3, 64, 1, 0, v => _session.UpdateClip(id, "Points", c => c.Shape!.Points = (int)v))));
        if (s.Type == ShapeType.Star)
            p.Children.Add(Ui.Row("Inner size %", Num(s.InnerRatio * 100, 5, 100, 1, 0, v => _session.UpdateClip(id, "Star inner size", c => c.Shape!.InnerRatio = v / 100))));
        var fillRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        fillRow.Children.Add(Switch(s.Fill != null, on => _session.UpdateClip(id, "Fill", c => c.Shape!.Fill = on ? "#4C9AFF" : null)));
        fillRow.Children.Add(ColorButton(s.Fill ?? "#4C9AFF", true, v => _session.UpdateClip(id, "Fill colour", c => c.Shape!.Fill = v)));
        p.Children.Add(Ui.Row("Fill", fillRow));
        var gradRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        gradRow.Children.Add(Switch(s.Fill2 != null, on => _session.UpdateClip(id, "Gradient", c => c.Shape!.Fill2 = on ? "#FF4D8D" : null)));
        if (s.Fill2 != null)
        {
            gradRow.Children.Add(ColorButton(s.Fill2, true, v => _session.UpdateClip(id, "Gradient colour", c => c.Shape!.Fill2 = v)));
            p.Children.Add(Ui.Row("Gradient", gradRow));
            p.Children.Add(Ui.Row("Gradient angle", Num(s.GradientAngle, 0, 360, 5, 0, v => _session.UpdateClip(id, "Gradient angle", c => c.Shape!.GradientAngle = v))));
        }
        else p.Children.Add(Ui.Row("Gradient", gradRow));
        p.Children.Add(Ui.Row("Stroke", Num(s.StrokeWidth, 0, 200, 0.5, 1, v => _session.UpdateClip(id, "Stroke width", c => c.Shape!.StrokeWidth = v))));
        p.Children.Add(Ui.Row("Stroke colour", ColorButton(s.StrokeColor, false, v => _session.UpdateClip(id, "Stroke colour", c => c.Shape!.StrokeColor = v))));
        p.Children.Add(AnimRow(clip, Prop.TrimStart, "Trim start %", 100, 0, 100, 1, 0, slider: true));
        p.Children.Add(AnimRow(clip, Prop.TrimEnd, "Trim end %", 100, 0, 100, 1, 0, slider: true));
        p.Children.Add(Note("Trim paths draw part of the stroke: animate Trim end from 0 to 100% to draw the outline on."));
        p.Children.Add(Ui.Header("Repeater"));
        p.Children.Add(Ui.Row("Copies", Num(s.Copies, 1, 64, 1, 0, v => _session.UpdateClip(id, "Copies", c => c.Shape!.Copies = (int)v))));
        p.Children.Add(Ui.Row("Offset X", Num(s.CopyOffsetX, -2000, 2000, 1, 0, v => _session.UpdateClip(id, "Copy offset", c => c.Shape!.CopyOffsetX = v))));
        p.Children.Add(Ui.Row("Offset Y", Num(s.CopyOffsetY, -2000, 2000, 1, 0, v => _session.UpdateClip(id, "Copy offset", c => c.Shape!.CopyOffsetY = v))));
        p.Children.Add(Ui.Row("Rotation °", Num(s.CopyRotation, -360, 360, 1, 0, v => _session.UpdateClip(id, "Copy rotation", c => c.Shape!.CopyRotation = v))));
        p.Children.Add(Ui.Row("Scale step", Num(s.CopyScale, 0.1, 3, 0.05, 2, v => _session.UpdateClip(id, "Copy scale", c => c.Shape!.CopyScale = v))));
    }

    private void BuildParticleSection(StackPanel p, Clip clip)
    {
        var id = clip.Id; var pt = clip.Particles!;
        p.Children.Add(Ui.Header("Particles"));
        var preset = Ui.Combo(Enum.GetValues<ParticlePreset>().Select(x => (x, x.ToString())), pt.Preset);
        preset.SelectionChanged += (_, _) => _session.UpdateClip(id, "Particle preset", c => c.Particles!.Preset = Ui.Selected<ParticlePreset>(preset));
        p.Children.Add(Ui.Row("Preset", preset));
        p.Children.Add(Ui.Row("Amount / s", Num(pt.Rate, 0, 2000, 5, 0, v => _session.UpdateClip(id, "Particle rate", c => c.Particles!.Rate = v))));
        p.Children.Add(Ui.Row("Size", Num(pt.Size, 0.1, 10, 0.1, 1, v => _session.UpdateClip(id, "Particle size", c => c.Particles!.Size = v))));
        p.Children.Add(Ui.Row("Speed", Num(pt.Speed, 0.1, 10, 0.1, 1, v => _session.UpdateClip(id, "Particle speed", c => c.Particles!.Speed = v))));
        p.Children.Add(Ui.Row("Variation", Num(pt.Seed, 1, 9999, 1, 0, v => _session.UpdateClip(id, "Particle seed", c => c.Particles!.Seed = (int)v))));
    }

    // ---------------------------------------------------------------- speed

    private void BuildSpeedSection(StackPanel p, Clip clip)
    {
        var id = clip.Id;
        p.Children.Add(Ui.Header("Speed"));
        var speeds = new[] { 0.1, 0.25, 0.5, 0.75, 1, 1.25, 1.5, 2, 3, 4, 8 };
        var sp = Ui.Combo(speeds.Select(s => (s, $"{s:0.##}×")), speeds.OrderBy(s => Math.Abs(s - clip.Speed)).First());
        sp.SelectionChanged += (_, _) => { var v = Ui.Selected<double>(sp); if (Math.Abs(v - clip.Speed) > 1e-6) _session.SetSpeed(id, v); };
        p.Children.Add(Ui.Row("Speed", sp));
        var ramps = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        foreach (var r in new[] { "Montage", "Hero", "Bullet", "Flash in" })
        {
            var b = new Button { Content = r, Padding = new Thickness(8, 3, 8, 3), FontSize = 12 };
            b.Click += (_, _) => _session.SetSpeedRamp(id, r);
            ramps.Children.Add(b);
        }
        if (Animation.IsAnimated(clip, Prop.Speed))
        {
            var none = new Button { Content = "None", Padding = new Thickness(8, 3, 8, 3), FontSize = 12 };
            none.Click += (_, _) => _session.UpdateClip(id, "Remove speed ramp", c => c.Keyframes.Remove(Prop.Speed));
            ramps.Children.Add(none);
        }
        p.Children.Add(new ScrollViewer { Content = ramps, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled });
        if (Animation.IsAnimated(clip, Prop.Speed))
        {
            p.Children.Add(AnimRow(clip, Prop.Speed, "Speed ×", 1, 0.05, 16, 0.05, 2));
            p.Children.Add(Note("Speed ramp active: shape the curve in the Graph tab (Pro mode). Ramped clips play without sound."));
        }
        p.Children.Add(Ui.Row("Reverse", Switch(clip.Reverse, on => _session.SetReverse(id, on))));
        var freeze = new Button { Content = "Freeze frame at playhead (2 s)" };
        freeze.Click += (_, _) => _session.FreezeFrame(id, 2 * Flicks.PerSecond);
        p.Children.Add(freeze);
    }

    // ---------------------------------------------------------------- effects and masks

    private void BuildEffectsSection(StackPanel p, Clip clip)
    {
        var id = clip.Id;
        var header = new Grid();
        header.Children.Add(Ui.Header("Effects"));
        var add = new DropDownButton { Content = "Add effect", HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 4) };
        add.Flyout = EffectMenu(t => _session.AddEffect(id, t));
        header.Children.Add(add);
        p.Children.Add(header);
        if (clip.Effects.Count == 0) p.Children.Add(Note("No effects. Add one here, or from the Effects tab on the left."));
        for (int i = 0; i < clip.Effects.Count; i++)
        {
            var fx = clip.Effects[i];
            var info = EffectCatalog.Get(fx.Type);
            var body = new StackPanel();
            foreach (var prm in info.Params)
            {
                bool percent = prm.Max <= 1.0001 && prm.Min >= -1.0001 && prm.Step < 1;
                body.Children.Add(AnimRow(clip, Prop.Effect(fx.Id, prm.Name), prm.Label, 1, prm.Min, prm.Max, prm.Step, prm.Step < 1 ? 2 : 0, slider: true));
            }
            if (fx.Type == EffectType.Lut)
            {
                var browse = new Button { Content = fx.LutPath == null ? "Choose .cube file…" : Path.GetFileName(fx.LutPath) };
                browse.Click += async (_, _) =>
                {
                    var picker = new FileOpenPicker();
                    picker.FileTypeFilter.Add(".cube");
                    InitPicker(picker);
                    var f = await picker.PickSingleFileAsync();
                    if (f == null) return;
                    try { FlowCut.Core.Rendering.CubeLut.Parse(await File.ReadAllTextAsync(f.Path)); }
                    catch (Exception e) { ShowMessage("Can't use that LUT", e.Message); return; }
                    _session.UpdateEffect(id, fx.Id, "Load LUT", x => x.LutPath = f.Path);
                };
                body.Children.Add(Ui.Row("LUT file", browse));
            }
            if (fx.Type == EffectType.CustomShader)
            {
                var shaderFxId = fx.Id;
                var code = new TextBox
                {
                    Text = fx.Shader ?? Services.ShaderHost.Example, AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap, MinHeight = 180, MaxHeight = 360,
                    FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Cascadia Mono, Consolas"), FontSize = 12, IsSpellCheckEnabled = false,
                };
                ScrollViewer.SetHorizontalScrollBarVisibility(code, ScrollBarVisibility.Auto);
                var err = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 255, 120, 100)) };
                var presets = new ComboBox { PlaceholderText = "Start from an example…", HorizontalAlignment = HorizontalAlignment.Stretch };
                foreach (var (n, _) in Services.ShaderHost.Presets) presets.Items.Add(n);
                presets.SelectionChanged += (_, _) => { if (presets.SelectedIndex >= 0) code.Text = Services.ShaderHost.Presets[presets.SelectedIndex].Code; };
                var run = new Button { Content = "Compile and apply", Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
                run.Click += async (_, _) =>
                {
                    var src = code.Text;
                    var e = await Task.Run(() => Services.ShaderHost.Check(src));
                    err.Text = e ?? "";
                    if (e == null) _session.UpdateEffect(id, shaderFxId, "Edit shader", x => x.Shader = src);
                };
                body.Children.Add(presets);
                body.Children.Add(code);
                body.Children.Add(run);
                body.Children.Add(err);
                body.Children.Add(Note("Write float4 effect(float4 color, float2 uv). Use pixel(uv) to read any spot, and time, amount, param1, param2, size. GLSL names (vec2, mix, fract) work too."));
                if (fx.Shader == null) _ = Task.Run(() => Services.ShaderHost.Check(code.Text)); // warm the compiler
            }
            var head = new Grid { ColumnSpacing = 2 };
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            for (int k = 0; k < 3; k++) head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var en = new CheckBox { IsChecked = fx.Enabled, MinWidth = 0 };
            ToolTipService.SetToolTip(en, "Turn this effect on or off");
            en.Click += (_, _) => _session.UpdateEffect(id, fx.Id, "Toggle effect", x => x.Enabled = en.IsChecked == true);
            head.Children.Add(en);
            var title = new TextBlock { Text = info.Name, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(title, 1); head.Children.Add(title);
            Button Small(string glyph, string tip, int col, Action a)
            {
                var b = new Button { Content = new FontIcon { Glyph = glyph, FontSize = 11 }, Padding = new Thickness(5), MinWidth = 0 };
                ToolTipService.SetToolTip(b, tip);
                b.Click += (_, _) => a();
                Grid.SetColumn(b, col); head.Children.Add(b);
                return b;
            }
            var fxId = fx.Id;
            Small("", "Move up", 2, () => _session.MoveEffect(id, fxId, -1)).IsEnabled = i > 0;
            Small("", "Move down", 3, () => _session.MoveEffect(id, fxId, 1)).IsEnabled = i < clip.Effects.Count - 1;
            Small("", "Remove effect", 4, () => _session.RemoveEffect(id, fxId));
            p.Children.Add(new Expander { Header = head, Content = body, IsExpanded = true, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 2, 0, 2) });
        }
    }

    /// <summary>Effect picker grouped by category (shared by the inspector and the Effects tab).</summary>
    internal static MenuFlyout EffectMenu(Action<EffectType> pick)
    {
        var menu = new MenuFlyout();
        foreach (var group in EffectCatalog.All.GroupBy(e => e.Category))
        {
            var sub = new MenuFlyoutSubItem { Text = group.Key };
            foreach (var e in group)
            {
                var item = new MenuFlyoutItem { Text = e.Name };
                var type = e.Type;
                item.Click += (_, _) => pick(type);
                sub.Items.Add(item);
            }
            menu.Items.Add(sub);
        }
        return menu;
    }

    private void BuildMasksSection(StackPanel p, Clip clip)
    {
        var id = clip.Id;
        p.Children.Add(Ui.Header("Masks"));
        var adds = new VariableSizedWrapGrid { Orientation = Orientation.Horizontal, ItemWidth = 92, ItemHeight = 32 };
        foreach (var (shape, label) in new[] {
            (MaskShape.Rectangle, "▭ Rectangle"), (MaskShape.Ellipse, "◯ Circle"), (MaskShape.Triangle, "△ Triangle"),
            (MaskShape.Diamond, "◇ Diamond"), (MaskShape.Heart, "♥ Heart"), (MaskShape.Star, "★ Star") })
        {
            var b = new Button { Content = label, FontSize = 11, HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 0, 4, 4) };
            var sh = shape;
            b.Click += (_, _) => _session.AddMask(id, sh);
            adds.Children.Add(b);
        }
        var pen = new Button { Content = "✎ Pen", FontSize = 11, HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 0, 4, 4) };
        ToolTipService.SetToolTip(pen, "Click points on the preview; drag for curves; click the first point or press Enter to close.");
        pen.Click += (_, _) => { Overlay.StartPen(id); Overlay.Focus(FocusState.Programmatic); };
        adds.Children.Add(pen);
        p.Children.Add(adds);

        // Cut the masked part (a head, an object…) onto its own layer so it can be animated separately.
        bool hasRegion = clip.Masks.Any(m => !m.IsCrop);
        var detach = new CheckBox { Content = "Also cut it out of the original", FontSize = 11, IsChecked = false, Margin = new Thickness(0, 2, 0, 0) };
        var cutout = new Button { Content = "✂ Cut out to its own layer", FontSize = 12, HorizontalAlignment = HorizontalAlignment.Stretch, IsEnabled = hasRegion, Margin = new Thickness(0, 4, 0, 0) };
        ToolTipService.SetToolTip(cutout, "Draw a mask around a part first, then this copies that part to a new layer above so you can animate it on its own. Run it again for more parts.");
        cutout.Click += (_, _) =>
        {
            if (_session.CutOutToNewLayer(id, detach.IsChecked == true) is null)
                ShowMessage("Cut out", "Draw a mask around the part you want (circle, shape or pen) first, then press Cut out.");
        };
        p.Children.Add(cutout);
        if (hasRegion) p.Children.Add(detach);
        foreach (var m in clip.Masks.Where(m => !m.IsCrop))
        {
            var mid = m.Id;
            var body = new StackPanel();
            Slider S(double v, double min, double max, string label, Action<Mask, double> set)
            {
                var sl = Ui.Slider(v, min, max, 0.01);
                sl.ValueChanged += (_, e) => FromInspector(() => _session.UpdateMask(id, mid, label, x => set(x, e.NewValue)));
                body.Children.Add(Ui.Row(label, sl));
                return sl;
            }
            if (m.Shape != MaskShape.Path)
            {
                S(m.X * 100, -50, 150, "Left %", (x, v) => x.X = v / 100);
                S(m.Y * 100, -50, 150, "Top %", (x, v) => x.Y = v / 100);
                S(m.W * 100, 0, 200, "Width %", (x, v) => x.W = v / 100);
                S(m.H * 100, 0, 200, "Height %", (x, v) => x.H = v / 100);
            }
            else body.Children.Add(Note($"{m.Points.Count} points — drag them on the preview."));
            S(m.Feather, 0, 300, "Feather px", (x, v) => x.Feather = v);
            S(m.Expansion, -200, 200, "Expansion px", (x, v) => x.Expansion = v);
            S(m.Opacity * 100, 0, 100, "Opacity %", (x, v) => x.Opacity = v / 100);
            body.Children.Add(Ui.Row("Invert", Switch(m.Invert, on => _session.UpdateMask(id, mid, "Invert mask", x => x.Invert = on))));
            var remove = new Button { Content = "Remove mask" };
            remove.Click += (_, _) => _session.RemoveMask(id, mid);
            body.Children.Add(remove);
            p.Children.Add(new Expander { Header = m.Shape switch { MaskShape.Ellipse => "Circle mask", MaskShape.Path => "Pen mask", MaskShape.Triangle => "Triangle mask", MaskShape.Diamond => "Diamond mask", MaskShape.Heart => "Heart mask", MaskShape.Star => "Star mask", _ => "Rectangle mask" }, Content = body, IsExpanded = true, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 2, 0, 2) });
        }
    }

    // ---------------------------------------------------------------- transitions

    private void BuildTransitionSection(StackPanel p, Track track, Clip clip)
    {
        var id = clip.Id;
        var rate = _session.Sequence.Rate;
        p.Children.Add(Ui.Header("Transition in"));
        var tr = clip.TransitionIn;
        var types = new List<(TransitionType?, string)> { (null, "None") };
        types.AddRange(Enum.GetValues<TransitionType>().Select(t => ((TransitionType?)t, Ui.TransitionName(t))));
        var typeBox = Ui.Combo(types, tr?.Type);
        typeBox.SelectionChanged += (_, _) =>
        {
            var t = Ui.Selected<TransitionType?>(typeBox);
            var cur = _session.Sequence.Find(id)?.Clip.TransitionIn;
            _session.SetTransition(id, t == null ? null : new Transition
            {
                Type = t.Value, Duration = cur?.Duration ?? Flicks.PerSecond / 2,
                Easing = cur?.Easing ?? EasingKind.EaseInOut, Direction = cur?.Direction ?? TransitionDirection.Left,
            });
        };
        p.Children.Add(Ui.Row("Type", typeBox));
        if (tr == null) return;
        var dur = Ui.Number(Flicks.ToSeconds(tr.Duration), Flicks.ToSeconds(rate.FrameDuration), 10, 0.1, 2);
        dur.ValueChanged += (_, e) => { if (!double.IsNaN(e.NewValue)) FromInspector(() => UpdateTransition(id, x => x.Duration = Flicks.FromSeconds(e.NewValue))); };
        p.Children.Add(Ui.Row("Duration (s)", dur));
        var ease = Ui.Combo(Enum.GetValues<EasingKind>().Where(k => k != EasingKind.Bezier).Select(k => (k, k.ToString())), tr.Easing);
        ease.SelectionChanged += (_, _) => FromInspector(() => UpdateTransition(id, x => x.Easing = Ui.Selected<EasingKind>(ease)));
        p.Children.Add(Ui.Row("Easing", ease));
        if (tr.Type is TransitionType.Wipe or TransitionType.Slide or TransitionType.Push or TransitionType.WhipPan)
        {
            var dir = Ui.Combo(Enum.GetValues<TransitionDirection>().Select(d => (d, d.ToString())), tr.Direction);
            dir.SelectionChanged += (_, _) => FromInspector(() => UpdateTransition(id, x => x.Direction = Ui.Selected<TransitionDirection>(dir)));
            p.Children.Add(Ui.Row("Direction", dir));
        }
        if (track.AdjacentBefore(clip) == null) p.Children.Add(Note("No clip right before this one, so the transition blends from the background."));
    }

    private void UpdateTransition(Guid clipId, Action<Transition> change)
    {
        var cur = _session.Sequence.Find(clipId)?.Clip.TransitionIn;
        if (cur == null) return;
        var t = cur.Clone();
        change(t);
        _session.SetTransition(clipId, t);
    }

    // ---------------------------------------------------------------- project

    private void BuildProjectInspector(StackPanel p)
    {
        var seq = _session.Sequence;
        p.Children.Add(Ui.Header("Project"));
        var name = new TextBox { Text = _session.Project.Name };
        name.LostFocus += (_, _) =>
        {
            var v = name.Text.Trim();
            if (v.Length > 0 && v != _session.Project.Name) { _session.Project.Name = v; _session.MarkDirty(); }
        };
        p.Children.Add(Ui.Row("Name", name));

        p.Children.Add(Ui.Header("Canvas"));
        var presets = AspectPreset.All.Select(a => ((AspectPreset?)a, a.Label)).ToList();
        var match = AspectPreset.All.FirstOrDefault(a => a.Width == seq.Width && a.Height == seq.Height);
        presets.Add((null, "Custom size"));
        var fmt = Ui.Combo(presets, match);
        if (match == null) fmt.SelectedIndex = presets.Count - 1;
        fmt.SelectionChanged += (_, _) => { if (Ui.Selected<AspectPreset?>(fmt) is AspectPreset a) _session.SetCanvas(a.Width, a.Height); };
        p.Children.Add(Ui.Row("Format", fmt));
        p.Children.Add(Ui.Row("Width", Num(seq.Width, 16, 8192, 2, 0, v => { if ((int)v != _session.Sequence.Width) _session.SetCanvas((int)v, _session.Sequence.Height); })));
        p.Children.Add(Ui.Row("Height", Num(seq.Height, 16, 8192, 2, 0, v => { if ((int)v != _session.Sequence.Height) _session.SetCanvas(_session.Sequence.Width, (int)v); })));
        var fps = Ui.Combo(FrameRate.Standard.Select(r => (r, r.ToString() + " fps")), seq.Rate);
        fps.SelectionChanged += (_, _) => _session.SetFrameRate(Ui.Selected<FrameRate>(fps));
        p.Children.Add(Ui.Row("Frame rate", fps));
        p.Children.Add(Ui.Row("Background", ColorButton(seq.Background, false, hex => _session.SetBackground(hex))));

        p.Children.Add(Ui.Header("Timeline"));
        p.Children.Add(Ui.Row("Magnetic", Switch(seq.Magnetic, on => { if (on != _session.Sequence.Magnetic) _session.SetMagnetic(on); })));

        p.Children.Add(Ui.Header("3D Light"));
        p.Children.Add(Ui.Row("Enable", Switch(seq.Light.Enabled, on => _session.SetLight("Enable light", l => l.Enabled = on))));
        void LightSlider(string label, double value, double min, double max, double step, Action<SceneLight, double> set)
        {
            var sl = Ui.Slider(value, min, max, step);
            sl.ValueChanged += (_, e) => FromInspector(() => _session.SetLight(label, l => set(l, e.NewValue)));
            p.Children.Add(Ui.Row(label, sl));
        }
        LightSlider("Direction °", seq.Light.Azimuth, 0, 360, 1, (l, v) => l.Azimuth = v);
        LightSlider("Height °", seq.Light.Elevation, 0, 90, 1, (l, v) => l.Elevation = v);
        LightSlider("Intensity", seq.Light.Intensity, 0, 2, 0.05, (l, v) => l.Intensity = v);
        LightSlider("Ambient", seq.Light.Ambient, 0, 1, 0.05, (l, v) => l.Ambient = v);
        p.Children.Add(Note("Shades your 3D layers so they brighten and darken as they rotate. Turn on \"Cast shadow\" on a 3D clip to add its shadow."));
        int clips = seq.Tracks.Sum(t => t.Clips.Count);
        p.Children.Add(Note($"{clips} clip{(clips == 1 ? "" : "s")} on {seq.Tracks.Count} tracks · {Timecode.Short(seq.Duration)} long"));
        p.Children.Add(Note("Select a clip on the timeline to animate it, add effects and masks, change its speed or add a transition."));
    }

    private static Windows.UI.Color ParseColor(string hex)
    {
        uint v = FlowCut.Core.Rendering.FrameEvaluator.ParseColor(hex);
        return Windows.UI.Color.FromArgb(255, (byte)(v >> 16), (byte)(v >> 8), (byte)v);
    }
}
