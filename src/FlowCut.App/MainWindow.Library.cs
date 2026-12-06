using FlowCut.App.Services;
using FlowCut.App.Views;
using FlowCut.Core.Model;
using FlowCut.Core.Time;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FlowCut.App;

/// <summary>Left panel tabs: Media, Text presets, Effects, Transitions, Elements and Get (Phase 3 tools).</summary>
public sealed partial class MainWindow
{
    private string _leftTab = "media";

    private void LeftTabs_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        _leftTab = (sender.SelectedItem?.Tag as string) ?? "media";
        bool media = _leftTab == "media";
        MediaHeader.Visibility = media ? Visibility.Visible : Visibility.Collapsed;
        MediaGrid.Visibility = media ? Visibility.Visible : Visibility.Collapsed;
        BinEmpty.Visibility = media && _library.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        LibraryPane.Visibility = media ? Visibility.Collapsed : Visibility.Visible;
        if (!media) BuildLibrary();
    }

    private void BuildLibrary()
    {
        var p = LibraryPanel;
        p.Children.Clear();
        switch (_leftTab)
        {
            case "text": BuildTextLibrary(p); break;
            case "effects": BuildEffectsLibrary(p); break;
            case "transitions": BuildTransitionsLibrary(p); break;
            case "elements": BuildElementsLibrary(p); break;
            case "download": p.Children.Add(ToolStrip()); BuildDownloader(p, standalone: true); break;
            case "captions": p.Children.Add(ToolStrip()); BuildCaptionTools(p, standalone: true); break;
            case "get": BuildGetLibrary(p); break;
        }
    }

    private static Grid TileGrid() { var g = new Grid { ColumnSpacing = 6, RowSpacing = 6 }; g.ColumnDefinitions.Add(new ColumnDefinition()); g.ColumnDefinitions.Add(new ColumnDefinition()); return g; }

    private static void AddTile(Grid g, string title, string subtitle, Action click)
    {
        int i = g.Children.Count;
        if (i % 2 == 0) g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var content = new StackPanel { Spacing = 2 };
        content.Children.Add(new TextBlock { Text = title, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        content.Children.Add(new TextBlock { Text = subtitle, FontSize = 11, Opacity = 0.7, TextWrapping = TextWrapping.Wrap });
        var b = new Button { Content = content, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Stretch, Padding = new Thickness(10, 8, 10, 8) };
        b.Click += (_, _) => click();
        Grid.SetRow(b, i / 2); Grid.SetColumn(b, i % 2);
        g.Children.Add(b);
    }

    // ---------------------------------------------------------------- text

    private void BuildTextLibrary(StackPanel p)
    {
        p.Children.Add(Note("Click a style to add it at the playhead, then edit the words in the Inspector."));
        var g = TileGrid();
        void Text(string title, string sub, Action<Clip> init) => AddTile(g, title, sub, () => _session.AddGenerated(ClipKind.Text, null, c => { init(c); c.Name = c.Text!.Text.Split('\n')[0]; }));
        long sec = Flicks.PerSecond;
        Text("Title", "Big, bold, centred", c => { c.Text!.Text = "YOUR TITLE"; c.Text.Size = 170; c.Text.Font = "Anton"; c.Text.Bold = false; FadeInOut(c); });
        Text("Subtitle", "Clean with a box", c => { c.Text!.Text = "A subtitle line"; c.Text.Size = 56; c.Text.Bold = false; c.Text.Background = "#B0000000"; c.Text.Shadow = false; c.Y = 380; });
        Text("Social caption", "Outlined, punchy", c => { c.Text!.Text = "wait for it…"; c.Text.Size = 90; c.Text.Font = "Montserrat Black"; c.Text.Bold = false; c.Text.OutlineWidth = 6; c.Text.Animator = TextAnimator.FadeByWord; c.Text.AnimatorDuration = sec; });
        Text("Lower third", "Name and role", c => { c.Text!.Text = "Jordan Rivera\nHost"; c.Text.Size = 52; c.Text.Font = "Poppins"; c.Text.Align = TextAlign.Left; c.Text.Background = "#E03A6DF0"; c.X = -520; c.Y = 330; SlideIn(c); });
        Text("Neon", "Glowing sign", c =>
        {
            c.Text!.Text = "neon nights"; c.Text.Size = 140; c.Text.Font = "Pacifico"; c.Text.Bold = false; c.Text.Color = "#FFB8F0"; c.Text.Shadow = false;
            var glow = Effect.Create(EffectType.Glow); glow.Params["threshold"] = 0.2; glow.Params["radius"] = 30; glow.Params["intensity"] = 2.2; c.Effects.Add(glow);
        });
        Text("Typewriter", "Letters appear one by one", c => { c.Text!.Text = "Once upon a time…"; c.Text.Size = 80; c.Text.Font = "Special Elite"; c.Text.Bold = false; c.Text.Animator = TextAnimator.Typewriter; c.Text.AnimatorDuration = 2 * sec; });
        Text("Kinetic pop", "Words pop in with overshoot", c =>
        {
            c.Text!.Text = "MAKE IT POP"; c.Text.Size = 140; c.Text.Font = "Bangers"; c.Text.Bold = false; c.Text.Color = "#FFE14D"; c.Text.OutlineWidth = 4;
            Animation.SetKey(c, Prop.Scale, 0, 0.2, 0).Easing = EasingKind.Overshoot;
            Animation.SetKey(c, Prop.Scale, sec / 2, 1, 0);
        });
        Text("Credits roll", "Scrolls up the screen", c =>
        {
            c.Text!.Text = "Directed by\nYou\n\nEdited with\nFlowCut"; c.Text.Size = 64; c.Text.Bold = false;
            c.Duration = 8 * sec;
            Animation.SetKey(c, Prop.Y, 0, 900, 0).Easing = EasingKind.Linear;
            Animation.SetKey(c, Prop.Y, 8 * sec, -900, 0);
        });
        Text("Slide-up lines", "Each line rises in", c => { c.Text!.Text = "Line one\nLine two\nLine three"; c.Text.Size = 80; c.Text.Font = "Oswald"; c.Text.Animator = TextAnimator.SlideUpByLine; c.Text.AnimatorDuration = (long)(1.5 * sec); });
        Text("Cinematic", "Wide, classic serif", c => { c.Text!.Text = "THE LAST SUMMER"; c.Text.Size = 110; c.Text.Font = "Cinzel"; c.Text.Bold = false; c.Text.Shadow = false; FadeInOut(c); });
        Text("Arcade", "Retro pixel game", c => { c.Text!.Text = "LEVEL UP!"; c.Text.Size = 80; c.Text.Font = "Press Start 2P"; c.Text.Bold = false; c.Text.Color = "#7CFF6B"; c.Text.OutlineWidth = 6; });
        Text("Handwritten", "Marker note", c => { c.Text!.Text = "don't miss this"; c.Text.Size = 100; c.Text.Font = "Permanent Marker"; c.Text.Bold = false; c.Rotation = -6; });
        Text("Elegant", "Wedding script", c => { c.Text!.Text = "Forever"; c.Text.Size = 170; c.Text.Font = "Great Vibes"; c.Text.Bold = false; c.Text.Color = "#F5E1B8"; FadeInOut(c); });
        Text("Horror", "Dripping letters", c => { c.Text!.Text = "DON'T LOOK"; c.Text.Size = 150; c.Text.Font = "Creepster"; c.Text.Bold = false; c.Text.Color = "#D61F1F"; });
        Text("Comic", "Fun and loud", c => { c.Text!.Text = "BOOM!"; c.Text.Size = 180; c.Text.Font = "Luckiest Guy"; c.Text.Bold = false; c.Text.Color = "#FFD23F"; c.Text.OutlineWidth = 8; c.Rotation = -8; });
        Text("Bouncy letters", "Each letter bounces in", c => { c.Text!.Text = "HELLO!"; c.Text.Size = 170; c.Text.Font = "Luckiest Guy"; c.Text.Bold = false; c.Text.Color = "#FFD23F"; c.Text.OutlineWidth = 6; c.Text.Animator = TextAnimator.BounceLetters; c.Text.AnimatorDuration = (long)(1.2 * sec); });
        Text("Spin-in letters", "Letters twist into place", c => { c.Text!.Text = "Amazing"; c.Text.Size = 150; c.Text.Font = "Montserrat Black"; c.Text.Bold = false; c.Text.Animator = TextAnimator.RotateLetters; c.Text.AnimatorDuration = sec; });
        Text("Focus pull", "Letters come into focus", c => { c.Text!.Text = "CINEMATIC"; c.Text.Size = 130; c.Text.Font = "Cinzel"; c.Text.Bold = false; c.Text.Animator = TextAnimator.BlurLetters; c.Text.AnimatorDuration = (long)(1.5 * sec); });
        Text("Wavy", "Letters bob in a wave", c => { c.Text!.Text = "good vibes"; c.Text.Size = 140; c.Text.Font = "Pacifico"; c.Text.Bold = false; c.Text.Color = "#8EF6FF"; c.Text.Animator = TextAnimator.WaveLoop; });
        Text("Arabic title", "عنوان بخط لالزار", c => { c.Text!.Text = "عنوان رائع"; c.Text.Size = 150; c.Text.Font = "Lalezar"; c.Text.Bold = false; });
        p.Children.Add(g);

        BuildFontGallery(p);
        BuildFontLibrary(p);
    }

    private static IReadOnlyList<FlowCut.Media.FontLibrary.Entry>? _fontCatalog;

    /// <summary>The whole Google Fonts library, searchable; a click downloads and installs a family.</summary>
    private void BuildFontLibrary(StackPanel p)
    {
        try { _fontCatalog ??= FlowCut.Media.FontLibrary.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Assets", "fontcatalog.json"))); }
        catch (Exception) { return; }
        p.Children.Add(Ui.Header($"Font library ({_fontCatalog.Count:N0})"));
        p.Children.Add(Note("Every Google font. Search, then click to download it (free, OFL). New fonts appear everywhere after FlowCut restarts."));
        var search = new AutoSuggestBox { PlaceholderText = "Search fonts (e.g. bold, script, Roboto)", QueryIcon = new SymbolIcon(Symbol.Find) };
        var results = new StackPanel { Spacing = 2 };
        void Show(string q)
        {
            results.Children.Clear();
            var hits = _fontCatalog!.Where(e => q.Length == 0 || e.Family.Contains(q, StringComparison.OrdinalIgnoreCase)).Take(60).ToList();
            foreach (var e in hits)
            {
                var entry = e;
                bool installed = Directory.Exists(Path.Combine(FlowCut.Media.FontLibrary.Folder, e.Package)) && Directory.GetFiles(Path.Combine(FlowCut.Media.FontLibrary.Folder, e.Package), "*.ttf").Length > 0;
                var preview = new TextBlock { Text = (installed ? "✓ " : "⬇ ") + e.Family, FontSize = 15 };
                if (installed) preview.FontFamily = new Microsoft.UI.Xaml.Media.FontFamily(e.Family); // null is not a valid FontFamily and crashes WinUI
                var b = new Button
                {
                    Content = preview,
                    HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left,
                };
                b.Click += (_, _) => _ = RunJob("Get font", async ct =>
                {
                    JobProgress($"Downloading {entry.Family}…", null);
                    var files = await FlowCut.Media.FontLibrary.DownloadAsync(entry, ct);
                    await Task.Run(() => FontInstaller.InstallFiles(files), ct);
                    var family = FlowCut.Core.Text.FontNames.Read(files[0])?.Family ?? entry.Family;
                    if (_session.Selected is (Track, Clip { Kind: ClipKind.Text } tc)) _session.UpdateClip(tc.Id, "Font", c => { c.Text!.Font = family; c.Text.Bold = false; });
                    else _session.AddGenerated(ClipKind.Text, null, c => { c.Text!.Text = entry.Family; c.Text.Font = family; c.Text.Bold = false; c.Name = entry.Family; });
                    Show(search.Text.Trim());
                    return null;
                }, needsFfmpeg: false);
                results.Children.Add(b);
            }
            if (hits.Count == 0) results.Children.Add(Note("No fonts match."));
        }
        search.TextChanged += (_, a) => { if (a.Reason == AutoSuggestionBoxTextChangeReason.UserInput) Show(search.Text.Trim()); };
        p.Children.Add(ToolStrip());
        p.Children.Add(search);
        p.Children.Add(new ScrollViewer { Content = results, MaxHeight = 420 });
        Show("");
    }

    /// <summary>Every bundled font, shown in itself. Click: change the selected text's font, or add new text in that font.</summary>
    private void BuildFontGallery(StackPanel p)
    {
        var fams = Services.FontInstaller.BundledFamilies;
        if (fams.Count == 0) return;
        p.Children.Add(Ui.Header($"Fonts ({fams.Count})"));
        p.Children.Add(Note(Services.FontInstaller.InstalledThisSession > 0
            ? "New fonts were just installed — restart FlowCut once so the preview can use them."
            : "Select a text clip, then click a font. With nothing selected, a new text is added."));
        var wrap = new VariableSizedWrapGrid { Orientation = Orientation.Horizontal, ItemWidth = 160, ItemHeight = 44 };
        foreach (var f in fams)
        {
            var b = new Button
            {
                Content = new TextBlock { Text = f, FontFamily = new Microsoft.UI.Xaml.Media.FontFamily(f), FontSize = 17, TextTrimming = TextTrimming.CharacterEllipsis },
                HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch, Margin = new Thickness(0, 0, 6, 6),
                HorizontalContentAlignment = HorizontalAlignment.Left,
            };
            ToolTipService.SetToolTip(b, f);
            b.Click += (_, _) =>
            {
                if (_session.Selected is (Track _, Clip { Kind: ClipKind.Text } sel)) _session.UpdateClip(sel.Id, "Font", c => { c.Text!.Font = f; c.Text.Bold = false; });
                else _session.AddGenerated(ClipKind.Text, null, c => { c.Text!.Text = f; c.Text.Font = f; c.Text.Bold = false; c.Name = f; });
            };
            wrap.Children.Add(b);
        }
        p.Children.Add(wrap);
    }

    private static void FadeInOut(Clip c)
    {
        long d = c.Duration, s = Flicks.PerSecond / 2;
        Animation.SetKey(c, Prop.Opacity, 0, 0, 0);
        Animation.SetKey(c, Prop.Opacity, s, 1, 0);
        Animation.SetKey(c, Prop.Opacity, d - s, 1, 0);
        Animation.SetKey(c, Prop.Opacity, d, 0, 0);
    }

    private static void SlideIn(Clip c)
    {
        Animation.SetKey(c, Prop.X, 0, c.X - 500, 0).Easing = EasingKind.EaseOut;
        Animation.SetKey(c, Prop.X, Flicks.PerSecond / 2, c.X, 0);
    }

    // ---------------------------------------------------------------- effects

    private void BuildEffectsLibrary(StackPanel p)
    {
        p.Children.Add(Note("Click a filter or effect to add it to the selected clip. With nothing selected, it goes on an adjustment layer that affects everything below it."));
        p.Children.Add(Ui.Header("Filters"));
        var fg = TileGrid();
        AddTile(fg, "None", "Remove the filter", () => { if (_session.Selected is (Track, Clip sc)) _session.ApplyFilter(sc.Id, null); });
        foreach (var f in FilterPresets.All)
        {
            var fid = f.Id;
            AddTile(fg, f.Name, f.Hint, () =>
            {
                if (_session.Selected is (Track tr, Clip c) && tr.Kind == TrackKind.Video) { _session.ApplyFilter(c.Id, fid); return; }
                var adj = _session.AddGenerated(ClipKind.Adjustment, null, a => a.Name = f.Name, Math.Max(5 * Flicks.PerSecond, _session.Sequence.Duration - _session.Playhead));
                if (adj != null) _session.ApplyFilter(adj.Id, fid);
            });
        }
        p.Children.Add(fg);
        foreach (var group in EffectCatalog.All.GroupBy(e => e.Category))
        {
            p.Children.Add(Ui.Header(group.Key));
            var g = TileGrid();
            foreach (var e in group)
            {
                var type = e.Type;
                AddTile(g, e.Name, string.Join(", ", e.Params.Take(2).Select(x => x.Label.Split(' ')[0].ToLower())), () => ApplyEffectFromLibrary(type));
            }
            p.Children.Add(g);
        }
    }

    private void ApplyEffectFromLibrary(EffectType type)
    {
        if (_session.Selected is (Track tr, Clip c) && tr.Kind == TrackKind.Video)
        {
            _session.AddEffect(c.Id, type);
            return;
        }
        var adj = _session.AddGenerated(ClipKind.Adjustment, null, a => a.Name = EffectCatalog.Get(type).Name, Math.Max(5 * Flicks.PerSecond, _session.Sequence.Duration - _session.Playhead));
        if (adj != null) _session.AddEffect(adj.Id, type);
    }

    // ---------------------------------------------------------------- transitions

    private void BuildTransitionsLibrary(StackPanel p)
    {
        p.Children.Add(Note("Select the clip AFTER a cut, then click a transition. Change its length, easing and direction in the Inspector."));
        var groups = new (string Title, TransitionType[] Types)[]
        {
            ("Basic", new[] { TransitionType.CrossDissolve, TransitionType.DipToBlack, TransitionType.DipToWhite, TransitionType.Wipe, TransitionType.Slide, TransitionType.Push, TransitionType.IrisRound }),
            ("Dynamic", new[] { TransitionType.ZoomIn, TransitionType.ZoomOut, TransitionType.Spin, TransitionType.WhipPan, TransitionType.Shake, TransitionType.Flip, TransitionType.BlurDissolve }),
            ("Stylized", new[] { TransitionType.Glitch, TransitionType.RgbSplit, TransitionType.LightLeak, TransitionType.FilmBurn, TransitionType.Ink }),
        };
        foreach (var (title, types) in groups)
        {
            p.Children.Add(Ui.Header(title));
            var g = TileGrid();
            foreach (var t in types)
            {
                var type = t;
                AddTile(g, Ui.TransitionName(t), Ui.TransitionHint(t), () => ApplyTransitionFromLibrary(type));
            }
            p.Children.Add(g);
        }
    }

    private void ApplyTransitionFromLibrary(TransitionType type)
    {
        var target = _session.Selected?.Clip;
        if (target == null && _session.Sequence.MainTrack is Track main)
            target = main.Clips.Where(c => c.Start > 0).OrderBy(c => Math.Abs(c.Start - _session.Playhead)).FirstOrDefault();
        if (target == null) { ShowMessage("Add a transition", "Put two clips next to each other, select the second one, then pick a transition."); return; }
        _session.SetTransition(target.Id, new Transition { Type = type, Duration = target.TransitionIn?.Duration ?? Flicks.PerSecond / 2, Easing = EasingKind.EaseInOut });
        _session.Select(target.Id);
    }

    // ---------------------------------------------------------------- elements

    private void BuildElementsLibrary(StackPanel p)
    {
        // ---- the user's own templates
        var files = Directory.Exists(Path.Combine(AppPaths.Root, "Templates")) ? Directory.GetFiles(Path.Combine(AppPaths.Root, "Templates"), "*" + FlowCut.Core.Persistence.ClipTemplate.Extension) : Array.Empty<string>();
        p.Children.Add(Ui.Header("My templates"));
        if (files.Length == 0) p.Children.Add(Note("Right-click clips on the timeline › Save as template… to reuse titles, lower thirds and intros."));
        else
        {
            var tg = TileGrid();
            foreach (var file in files.OrderBy(f => f))
            {
                var path = file;
                AddTile(tg, Path.GetFileNameWithoutExtension(path), "Insert at the playhead", () =>
                {
                    try { _session.InsertTemplate(FlowCut.Core.Persistence.ClipTemplate.FromJson(File.ReadAllText(path))); }
                    catch (Exception ex) { ShowMessage("Template", "This template couldn't be read: " + ex.Message); }
                });
            }
            p.Children.Add(tg);
            p.Children.Add(ToolButton("Open templates folder", () => System.Diagnostics.Process.Start("explorer.exe", Path.Combine(AppPaths.Root, "Templates"))));
        }

        p.Children.Add(Ui.Header("Stickers"));
        p.Children.Add(Note("Click to drop a sticker at the playhead. It pops in; drag it on the preview."));
        var stickers = new VariableSizedWrapGrid { Orientation = Orientation.Horizontal, ItemWidth = 52, ItemHeight = 52 };
        foreach (var emo in new[] { "😂", "😍", "🔥", "💯", "😎", "🤯", "😭", "🥳", "👀", "👏", "🙌", "👍", "❤️", "💔", "✨", "⭐", "⚡", "💥", "🎉", "🎵",
                                    "📌", "➡️", "⬇️", "✅", "❌", "❓", "❗", "💡", "🚀", "🏆", "💰", "📈", "🤔", "😱", "🙏", "💀", "🤡", "🥶", "😴", "👑" })
        {
            var b = new Button { Content = new TextBlock { Text = emo, FontSize = 24, FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Segoe UI Emoji") }, Margin = new Thickness(0, 0, 4, 4), Padding = new Thickness(2), HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch };
            b.Click += (_, _) =>
            {
                var c = _session.AddGenerated(ClipKind.Text, null, x =>
                {
                    x.Text!.Text = emo; x.Text.Font = "Segoe UI Emoji"; x.Text.Size = 240; x.Text.Bold = false; x.Text.Shadow = false; x.Name = "Sticker " + emo;
                }, 3 * Flicks.PerSecond);
                if (c != null) _session.ApplyAnimation(c.Id, "pop", AnimPhase.In, 0.35);
            };
            stickers.Children.Add(b);
        }
        p.Children.Add(stickers);

        p.Children.Add(Ui.Header("Sound effects"));
        p.Children.Add(Note("Click to drop a sound at the playhead. Made by FlowCut — free to use anywhere."));
        var sfx = TileGrid();
        foreach (var (sid, sname, shint) in FlowCut.Core.Audio.SoundEffects.All)
            AddTile(sfx, "🔊 " + sname, shint, async () =>
            {
                var path = await Task.Run(() => FlowCut.Core.Audio.SoundEffects.Ensure(Path.Combine(AppPaths.Root, "Sound effects"), sid));
                var items = await _library.ImportAsync(new[] { path });
                if (items.FirstOrDefault() is { } it) _session.AddToTimeline(it.Asset.Id, _session.Playhead);
            });
        p.Children.Add(sfx);

        long sec = Flicks.PerSecond;
        p.Children.Add(Ui.Header("Shapes"));
        var shapes = TileGrid();
        void Shape(string title, string sub, Action<Clip> init) => AddTile(shapes, title, sub, () => _session.AddGenerated(ClipKind.Shape, null, c => { init(c); c.Name = title; }));
        Shape("Rectangle", "Solid box", c => { c.Shape!.Type = ShapeType.Rectangle; });
        Shape("Star", "Five points", c => { c.Shape!.Type = ShapeType.Star; c.Shape.Width = c.Shape.Height = 420; c.Shape.Fill = "#FFD23F"; });
        Shape("Burst", "Starburst badge", c => { c.Shape!.Type = ShapeType.Star; c.Shape.Points = 16; c.Shape.InnerRatio = 0.75; c.Shape.Width = c.Shape.Height = 400; c.Shape.Fill = "#FF4D8D"; c.Shape.Fill2 = "#FFB03D"; });
        Shape("Hexagon", "Six sides", c => { c.Shape!.Type = ShapeType.Polygon; c.Shape.Points = 6; c.Shape.Width = c.Shape.Height = 400; c.Shape.Fill = "#3DDC84"; });
        Shape("Gradient bar", "Two-colour fill", c => { c.Shape!.Type = ShapeType.RoundedRectangle; c.Shape.Width = 900; c.Shape.Height = 140; c.Shape.Fill = "#6A5CFF"; c.Shape.Fill2 = "#00D4FF"; });
        Shape("Rounded box", "Soft corners", c => { c.Shape!.Type = ShapeType.RoundedRectangle; });
        Shape("Circle", "Filled ellipse", c => { c.Shape!.Type = ShapeType.Ellipse; c.Shape.Width = c.Shape.Height = 400; c.Shape.Fill = "#FFC83D"; });
        Shape("Draw-on ring", "Stroke that draws itself", c =>
        {
            c.Shape!.Type = ShapeType.Ellipse; c.Shape.Width = c.Shape.Height = 420; c.Shape.Fill = null; c.Shape.StrokeWidth = 14; c.Shape.StrokeColor = "#FFFFFF";
            Animation.SetKey(c, Prop.TrimEnd, 0, 0, 0).Easing = EasingKind.EaseInOut;
            Animation.SetKey(c, Prop.TrimEnd, sec, 1, 0);
        });
        Shape("Dot row", "Repeater of circles", c => { c.Shape!.Type = ShapeType.Ellipse; c.Shape.Width = c.Shape.Height = 60; c.Shape.Copies = 7; c.Shape.CopyOffsetX = 100; c.Shape.Fill = "#60CDFF"; });
        Shape("Lower-third bar", "Wide strip", c => { c.Shape!.Type = ShapeType.Rectangle; c.Shape.Width = 900; c.Shape.Height = 120; c.Shape.Fill = "#CC000000"; c.Y = 330; c.X = -420; });
        p.Children.Add(shapes);

        p.Children.Add(Ui.Header("Layers"));
        var layers = TileGrid();
        AddTile(layers, "Colour background", "Solid colour, full frame", () => _session.AddGenerated(ClipKind.Solid));
        AddTile(layers, "Adjustment layer", "Effects for everything below", () => _session.AddGenerated(ClipKind.Adjustment));
        AddTile(layers, "Null object", "Invisible handle: parent layers to it", () => _session.AddGenerated(ClipKind.Null));
        AddTile(layers, "Camera", "Fly through 3D layers, depth of field", () => _session.AddGenerated(ClipKind.Camera, null, c => c.Name = "Camera"));
        AddTile(layers, "3D card flip", "A text card that turns in 3D", () => _session.AddGenerated(ClipKind.Text, null, c =>
        {
            c.Text!.Text = "FLIP"; c.Text.Size = 200; c.Text.Font = "Anton"; c.Text.Bold = false; c.Is3D = true; c.Name = "3D flip";
            Animation.SetKey(c, Prop.RotationY, 0, -90, 0).Easing = EasingKind.Overshoot;
            Animation.SetKey(c, Prop.RotationY, sec * 3 / 4, 0, 0);
        }));
        p.Children.Add(layers);

        p.Children.Add(Ui.Header("Particles"));
        var parts = TileGrid();
        foreach (var (preset, sub) in new[] { (ParticlePreset.Snow, "Gentle falling snow"), (ParticlePreset.Sparks, "Fountain of sparks"), (ParticlePreset.Dust, "Floating dust motes"), (ParticlePreset.Confetti, "Party confetti"), (ParticlePreset.Bubbles, "Rising bubbles") })
        {
            var pr = preset;
            AddTile(parts, preset.ToString(), sub, () => _session.AddGenerated(ClipKind.Particles, null, c => { c.Particles!.Preset = pr; c.Name = pr.ToString(); c.Blend = pr == ParticlePreset.Sparks ? BlendMode.Add : BlendMode.Normal; }));
        }
        p.Children.Add(parts);
    }
}
