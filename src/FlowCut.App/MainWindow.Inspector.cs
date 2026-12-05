using FlowCut.App.Views;
using FlowCut.Core.Model;
using FlowCut.Core.Time;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FlowCut.App;

/// <summary>Inspector panel: clip properties when a clip is selected, project settings otherwise.</summary>
public sealed partial class MainWindow
{
    /// <summary>Runs an edit coming from the inspector without rebuilding the inspector (keeps slider drags smooth).</summary>
    private void FromInspector(Action a)
    {
        _fromInspector = true;
        try { a(); } finally { _fromInspector = false; }
    }

    private void BuildInspector()
    {
        var p = InspectorPanel;
        p.Children.Clear();
        if (_session.Selected is not (Track track, Clip clip)) { BuildProjectInspector(p); return; }
        var media = _session.Project.FindMedia(clip.MediaId);
        var rate = _session.Sequence.Rate;
        var id = clip.Id;

        p.Children.Add(new TextBlock { Text = media?.Name ?? "Missing media", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontSize = 15, Margin = new Thickness(0, 12, 0, 2), TextTrimming = TextTrimming.CharacterEllipsis });
        p.Children.Add(new TextBlock
        {
            Text = $"Starts {Timecode.Format(clip.Start, rate)}  ·  {Flicks.ToSeconds(clip.Duration):0.00} s  ·  source from {Timecode.Short(clip.SourceIn)}",
            FontSize = 12, Opacity = 0.7, TextWrapping = TextWrapping.Wrap,
        });

        if (track.Kind == TrackKind.Video)
        {
            p.Children.Add(Ui.Header("Compositing"));
            var op = Ui.Slider(clip.Opacity * 100, 0, 100, 1);
            op.ValueChanged += (_, e) => FromInspector(() => _session.UpdateClip(id, "Opacity", c => c.Opacity = e.NewValue / 100));
            p.Children.Add(Ui.Row("Opacity", op));
            var blend = Ui.Combo(Enum.GetValues<BlendMode>().Select(b => (b, b.ToString())), clip.Blend);
            blend.SelectionChanged += (_, _) => FromInspector(() => _session.UpdateClip(id, "Blend mode", c => c.Blend = Ui.Selected<BlendMode>(blend)));
            p.Children.Add(Ui.Row("Blend", blend));
        }

        if (media?.HasAudio == true)
        {
            p.Children.Add(Ui.Header("Audio"));
            var vol = Ui.Slider(clip.Volume * 100, 0, 400, 1);
            var volText = new TextBlock { Text = VolumeLabel(clip.Volume), VerticalAlignment = VerticalAlignment.Center, MinWidth = 64 };
            vol.ValueChanged += (_, e) =>
            {
                volText.Text = VolumeLabel(e.NewValue / 100);
                FromInspector(() => _session.UpdateClip(id, "Volume", c => c.Volume = e.NewValue / 100));
            };
            var volRow = new Grid { ColumnSpacing = 8 };
            volRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            volRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            volRow.Children.Add(vol);
            Grid.SetColumn(volText, 1);
            volRow.Children.Add(volText);
            p.Children.Add(Ui.Row("Volume", volRow));
            var fin = Ui.Number(Flicks.ToSeconds(clip.FadeIn), 0, Flicks.ToSeconds(clip.Duration), 0.1, 2);
            fin.ValueChanged += (_, e) => { if (!double.IsNaN(e.NewValue)) FromInspector(() => _session.UpdateClip(id, "Fade in", c => c.FadeIn = Flicks.FromSeconds(e.NewValue))); };
            p.Children.Add(Ui.Row("Fade in (s)", fin));
            var fout = Ui.Number(Flicks.ToSeconds(clip.FadeOut), 0, Flicks.ToSeconds(clip.Duration), 0.1, 2);
            fout.ValueChanged += (_, e) => { if (!double.IsNaN(e.NewValue)) FromInspector(() => _session.UpdateClip(id, "Fade out", c => c.FadeOut = Flicks.FromSeconds(e.NewValue))); };
            p.Children.Add(Ui.Row("Fade out (s)", fout));
        }

        if (track.Kind == TrackKind.Video)
        {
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
            if (tr != null)
            {
                var dur = Ui.Number(Flicks.ToSeconds(tr.Duration), Flicks.ToSeconds(rate.FrameDuration), 10, 0.1, 2);
                dur.ValueChanged += (_, e) => { if (!double.IsNaN(e.NewValue)) FromInspector(() => UpdateTransition(id, x => x.Duration = Flicks.FromSeconds(e.NewValue))); };
                p.Children.Add(Ui.Row("Duration (s)", dur));
                var ease = Ui.Combo(new[] { (EasingKind.Linear, "Linear"), (EasingKind.EaseIn, "Ease in"), (EasingKind.EaseOut, "Ease out"), (EasingKind.EaseInOut, "Ease in and out") }, tr.Easing);
                ease.SelectionChanged += (_, _) => FromInspector(() => UpdateTransition(id, x => x.Easing = Ui.Selected<EasingKind>(ease)));
                p.Children.Add(Ui.Row("Easing", ease));
                if (tr.Type is TransitionType.Wipe or TransitionType.Slide or TransitionType.Push)
                {
                    var dir = Ui.Combo(Enum.GetValues<TransitionDirection>().Select(d => (d, d.ToString())), tr.Direction);
                    dir.SelectionChanged += (_, _) => FromInspector(() => UpdateTransition(id, x => x.Direction = Ui.Selected<TransitionDirection>(dir)));
                    p.Children.Add(Ui.Row("Direction", dir));
                }
                if (track.AdjacentBefore(clip) == null)
                    p.Children.Add(new TextBlock { Text = "No clip right before this one, so the transition fades from the background.", FontSize = 12, TextWrapping = TextWrapping.Wrap, Opacity = 0.7, Margin = new Thickness(0, 4, 0, 0) });
            }
        }

        p.Children.Add(Ui.Header("Clip"));
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        void Act(string text, Action a) { var b = new Button { Content = text }; b.Click += (_, _) => a(); actions.Children.Add(b); }
        Act("Split", () => _session.SplitAtPlayhead());
        Act("Delete", () => _session.DeleteSelected(false));
        Act("Ripple delete", () => _session.DeleteSelected(true));
        p.Children.Add(actions);
    }

    private static string VolumeLabel(double v) => v <= 0.0001 ? "−∞ dB" : $"{20 * Math.Log10(v):+0.0;−0.0;0.0} dB";

    private void UpdateTransition(Guid clipId, Action<Transition> change)
    {
        var cur = _session.Sequence.Find(clipId)?.Clip.TransitionIn;
        if (cur == null) return;
        var t = cur.Clone();
        change(t);
        _session.SetTransition(clipId, t);
    }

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
        var w = Ui.Number(seq.Width, 16, 8192, 2);
        var h = Ui.Number(seq.Height, 16, 8192, 2);
        w.ValueChanged += (_, e) => { if (!double.IsNaN(e.NewValue) && (int)e.NewValue != _session.Sequence.Width) _session.SetCanvas((int)e.NewValue, _session.Sequence.Height); };
        h.ValueChanged += (_, e) => { if (!double.IsNaN(e.NewValue) && (int)e.NewValue != _session.Sequence.Height) _session.SetCanvas(_session.Sequence.Width, (int)e.NewValue); };
        p.Children.Add(Ui.Row("Width", w));
        p.Children.Add(Ui.Row("Height", h));
        var fps = Ui.Combo(FrameRate.Standard.Select(r => (r, r.ToString() + " fps")), seq.Rate);
        fps.SelectionChanged += (_, _) => _session.SetFrameRate(Ui.Selected<FrameRate>(fps));
        p.Children.Add(Ui.Row("Frame rate", fps));

        var bgBtn = new DropDownButton { Content = seq.Background.ToUpperInvariant() };
        var picker = new ColorPicker { IsAlphaEnabled = false, Color = ParseColor(seq.Background) };
        picker.ColorChanged += (_, e) =>
        {
            var hex = $"#{e.NewColor.R:X2}{e.NewColor.G:X2}{e.NewColor.B:X2}";
            bgBtn.Content = hex;
            FromInspector(() => _session.SetBackground(hex));
        };
        bgBtn.Flyout = new Flyout { Content = picker };
        p.Children.Add(Ui.Row("Background", bgBtn));

        p.Children.Add(Ui.Header("Timeline"));
        var mag = new ToggleSwitch { IsOn = seq.Magnetic, OnContent = "On", OffContent = "Off" };
        mag.Toggled += (_, _) => { if (mag.IsOn != _session.Sequence.Magnetic) _session.SetMagnetic(mag.IsOn); };
        p.Children.Add(Ui.Row("Magnetic", mag));
        int clips = seq.Tracks.Sum(t => t.Clips.Count);
        p.Children.Add(new TextBlock
        {
            Text = $"{clips} clip{(clips == 1 ? "" : "s")} on {seq.Tracks.Count} tracks · {Timecode.Short(seq.Duration)} long",
            FontSize = 12, Opacity = 0.7, Margin = new Thickness(0, 6, 0, 0),
        });
        p.Children.Add(new TextBlock
        {
            Text = "Tip: select a clip on the timeline to edit its opacity, blend mode, volume, fades and transition.",
            FontSize = 12, Opacity = 0.7, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0),
        });
    }

    private static Windows.UI.Color ParseColor(string hex)
    {
        var s = hex.TrimStart('#');
        if (s.Length != 6 || !uint.TryParse(s, System.Globalization.NumberStyles.HexNumber, null, out var v)) return Microsoft.UI.Colors.Black;
        return Windows.UI.Color.FromArgb(255, (byte)(v >> 16), (byte)(v >> 8), (byte)v);
    }
}
