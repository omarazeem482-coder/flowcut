using FlowCut.App.Services;
using FlowCut.App.Views;
using FlowCut.Core.Analysis;
using FlowCut.Core.Media;
using FlowCut.Core.Model;
using FlowCut.Core.Time;
using FlowCut.Media;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using NAudio.Wave;

namespace FlowCut.App;

/// <summary>
/// "Get" tab: link downloader (yt-dlp), AI captions (whisper.cpp), smart cuts (silence, filler words, scenes, beats),
/// auto-ducking, motion tracking, auto reframe, voice-over recording and enhance tools.
/// Long jobs share one status strip with progress and Cancel.
/// </summary>
public sealed partial class MainWindow
{
    private CancellationTokenSource? _toolCts;
    private StackPanel? _toolStrip;
    private TextBlock? _toolText;
    private ProgressBar? _toolBar;
    private Button? _toolCancel;
    private RemoteInfo? _remote;
    private string? _remoteUrl;
    private readonly Dictionary<(Guid Media, long In, long Length), List<Word>> _transcripts = new();
    private WaveInEvent? _mic;
    private WaveFileWriter? _micWriter;
    private string? _micPath;
    private long _micAt;

    private static readonly VideoDownloader Downloader = new();

    private static string DownloadsDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "FlowCut Downloads");
    private static string GeneratedDir => Directory.CreateDirectory(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "FlowCut Generated")).FullName;

    private void BuildGetLibrary(StackPanel p)
    {
        p.Children.Add(ToolStrip());
        BuildAutoCut(p);
        BuildBackgroundRemoval(p);
        BuildSmartCuts(p);
        BuildAudioTools(p);
        BuildMotionTools(p);
        BuildEnhanceTools(p);
    }

    // ---------------------------------------------------------------- shared job runner

    private StackPanel ToolStrip()
    {
        if (_toolStrip != null) return _toolStrip;
        _toolText = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        _toolBar = new ProgressBar { Minimum = 0, Maximum = 1, IsIndeterminate = true };
        _toolCancel = new Button { Content = "Cancel", HorizontalAlignment = HorizontalAlignment.Right };
        _toolCancel.Click += (_, _) => _toolCts?.Cancel();
        _toolStrip = new StackPanel { Spacing = 6, Visibility = Visibility.Collapsed, Padding = new Thickness(0, 0, 0, 8) };
        _toolStrip.Children.Add(_toolText);
        _toolStrip.Children.Add(_toolBar);
        _toolStrip.Children.Add(_toolCancel);
        return _toolStrip;
    }

    private void JobProgress(string text, double? fraction)
    {
        if (_toolText == null || _toolBar == null) return;
        _toolText.Text = text;
        _toolBar.IsIndeterminate = fraction is null or <= 0;
        if (fraction is > 0) _toolBar.Value = Math.Clamp(fraction.Value, 0, 1);
    }

    /// <summary>Runs a tool job; only one at a time. Errors are shown in a dialog.</summary>
    private async Task RunJob(string title, Func<CancellationToken, Task<string?>> job, bool needsFfmpeg = true)
    {
        if (_toolCts != null) { ShowMessage("Busy", "Another tool is still running. Wait for it or press Cancel."); return; }
        if (needsFfmpeg && !FfmpegLocator.Available) { await AskForFfmpegAsync(); if (!FfmpegLocator.Available) return; }
        _toolCts = new CancellationTokenSource();
        ToolStrip().Visibility = Visibility.Visible;
        JobProgress(title + "…", null);
        try
        {
            var done = await job(_toolCts.Token);
            if (!string.IsNullOrEmpty(done)) ShowMessage(title, done);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Write($"{title} failed: {ex}");
            ShowMessage(title, ex is HttpRequestException ? "Couldn't reach the internet to fetch a needed tool. Check your connection and try again." : ex.Message);
        }
        finally
        {
            _toolCts.Dispose();
            _toolCts = null;
            ToolStrip().Visibility = Visibility.Collapsed;
            RefreshAll();
        }
    }

    private static Button ToolButton(string text, Action click, string? tip = null)
    {
        var b = new Button { Content = text, HorizontalAlignment = HorizontalAlignment.Stretch };
        if (tip != null) ToolTipService.SetToolTip(b, tip);
        b.Click += (_, _) => click();
        return b;
    }

    private static Expander Group(StackPanel parent, string title, string subtitle, bool open = false)
    {
        var body = new StackPanel { Spacing = 8 };
        var head = new StackPanel();
        head.Children.Add(new TextBlock { Text = title, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        head.Children.Add(new TextBlock { Text = subtitle, FontSize = 11, Opacity = 0.7, TextWrapping = TextWrapping.Wrap });
        var ex = new Expander { Header = head, Content = body, IsExpanded = open, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 0, 0, 6) };
        parent.Children.Add(ex);
        return ex;
    }

    private static StackPanel Body(Expander e) => (StackPanel)e.Content;

    /// <summary>The selected media clip and its asset, or a message telling the user what to select.</summary>
    private (Track Track, Clip Clip, MediaAsset Media)? SelectedMedia(string need, bool audio = false, bool video = false)
    {
        if (_session.Selected is (Track t, Clip c) && c.Kind == ClipKind.Media && _session.Project.FindMedia(c.MediaId) is { } m &&
            (!audio || m.HasAudio) && (!video || m.HasVideo))
            return (t, c, m);
        ShowMessage("Select a clip", need);
        return null;
    }

    private static double Sec(long t) => Flicks.ToSeconds(t);

    // ---------------------------------------------------------------- downloader

    private TextBox? _urlBox;

    private void BuildDownloader(StackPanel p, bool standalone = false)
    {
        StackPanel body;
        if (standalone)
        {
            body = p;
            p.Children.Add(Ui.Header("Download from a link"));
            p.Children.Add(Note("Paste one link, or several (one per line). Video up to 4K or audio as MP3/M4A — straight into your media bin."));
        }
        else body = Body(Group(p, "Download from a link", "Video up to 4K, or audio as MP3/M4A. Goes straight into your media bin.", open: true));
        body.Children.Add(new InfoBar
        {
            IsOpen = true, IsClosable = false, Severity = InfoBarSeverity.Warning, Title = "Your responsibility",
            Message = VideoDownloader.RightsNotice,
        });
        var url = _urlBox = new TextBox { PlaceholderText = "Paste a link (or several, one per line)", Text = _remoteUrl ?? "", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 34, MaxHeight = 120 };
        body.Children.Add(url);
        var info = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Opacity = 0.85 };
        var opts = new List<DownloadOption> { new(DownloadKind.Video) };
        opts.AddRange(new[] { 2160, 1440, 1080, 720, 480 }.Select(h => new DownloadOption(DownloadKind.Video, h)));
        opts.Add(new DownloadOption(DownloadKind.AudioMp3));
        opts.Add(new DownloadOption(DownloadKind.AudioM4a));
        var quality = Ui.Combo(opts.Select(o => (o.Label, o.Label)), _settings.DownloadQuality ?? "Video 1080p");
        quality.SelectionChanged += (_, _) => { _settings.DownloadQuality = Ui.Selected<string>(quality); _settings.Save(); };
        body.Children.Add(Ui.Row("Quality", quality));

        var part = new CheckBox { Content = "Only part of the video" };
        var from = new TextBox { PlaceholderText = "from 0:30", Width = 100 };
        var to = new TextBox { PlaceholderText = "to 1:15", Width = 100 };
        var partRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Visibility = Visibility.Collapsed };
        partRow.Children.Add(from); partRow.Children.Add(to);
        part.Checked += (_, _) => partRow.Visibility = Visibility.Visible;
        part.Unchecked += (_, _) => partRow.Visibility = Visibility.Collapsed;
        var playlist = new CheckBox { Content = "Whole playlist (if the link is one)" };
        var subs = new CheckBox { Content = "Also get subtitles and add them as captions" };
        var addToTimeline = new CheckBox { Content = "Put it on the timeline too", IsChecked = false };
        body.Children.Add(part); body.Children.Add(partRow); body.Children.Add(playlist); body.Children.Add(subs); body.Children.Add(addToTimeline);

        var consent = new CheckBox { Content = "I own this content or have permission to use it" };
        var get = new Button { Content = "Download", Style = (Style)Application.Current.Resources["AccentButtonStyle"], HorizontalAlignment = HorizontalAlignment.Stretch, IsEnabled = false };
        consent.Checked += (_, _) => get.IsEnabled = true;
        consent.Unchecked += (_, _) => get.IsEnabled = false;

        List<string> Links() => url.Text.Split('\n', '\r', ' ').Select(x => x.Trim()).Where(x => x.Length > 0).ToList();

        var check = ToolButton("Check link", () => _ = RunJob("Reading link", async ct =>
        {
            var links = Links();
            if (links.Count == 0 || !Uri.TryCreate(links[0], UriKind.Absolute, out var uri) || (uri.Scheme != "https" && uri.Scheme != "http"))
                return "That doesn't look like a web link. Copy the address from your browser and paste it here.";
            JobProgress("Getting the downloader ready…", null);
            await ToolLocator.EnsureYtDlpAsync(new Progress<double>(f => JobProgress("Getting the downloader ready…", f)), ct);
            JobProgress("Reading link…", null);
            var r = _remote = await Downloader.ProbeAsync(links[0], ct);
            _remoteUrl = url.Text;
            info.Text = $"{r.Title}{(r.Uploader is { Length: > 0 } u ? " · " + u : "")}{(r.Duration > 0 ? " · " + TimeSpan.FromSeconds(r.Duration).ToString(r.Duration >= 3600 ? @"h\:mm\:ss" : @"m\:ss") : "")}" +
                        (r.Heights.Count > 0 ? $" · up to {r.Heights[0]}p" : "");
            return null;
        }, needsFfmpeg: false));
        body.Children.Add(check);
        body.Children.Add(info);
        body.Children.Add(consent);
        body.Children.Add(get);

        get.Click += (_, _) => _ = RunJob("Download", async ct =>
        {
            var links = Links();
            var label = Ui.Selected<string>(quality);
            var opt = opts.FirstOrDefault(o => o.Label == label) ?? opts[0];
            double? f0 = null, f1 = null;
            if (part.IsChecked == true)
            {
                f0 = ParseTime(from.Text); f1 = ParseTime(to.Text);
                if (f0 == null && f1 == null) return "Type the part you want, like 0:30 and 1:15.";
                if (f0 != null && f1 != null && f1 <= f0) return "The end time must be after the start time.";
            }
            var all = new List<string>();
            var failed = new List<string>();
            for (int i = 0; i < links.Count; i++)
            {
                string prefix = links.Count > 1 ? $"[{i + 1}/{links.Count}] " : "";
                try
                {
                    var files = await Downloader.DownloadAllAsync(links[i], opt, DownloadsDir,
                        new Progress<DownloadProgress>(pr => JobProgress(prefix + (pr.Stage == "Processing" ? "Finishing…" : $"Downloading {pr.Fraction:P0}  {pr.Speed}  ETA {pr.Eta}"), pr.Stage == "Processing" ? null : pr.Fraction)),
                        ct, f0, f1, playlist.IsChecked == true, subs.IsChecked == true);
                    all.AddRange(files);
                }
                catch (InvalidOperationException e) { failed.Add($"{links[i]}: {e.Message}"); }
            }
            var media = all.Where(x => !x.EndsWith(".srt", StringComparison.OrdinalIgnoreCase)).ToList();
            var items = media.Count > 0 ? await _library.ImportAsync(media) : new();
            foreach (var it in items)
            {
                long offset = 0;
                if (addToTimeline.IsChecked == true && _session.AddToTimeline(it.Asset.Id) is { } placed) offset = placed.Start;
                if (subs.IsChecked != true) continue;
                // yt-dlp names subtitles after the video: "<name>.<lang>.srt"
                var stem = Path.Combine(Path.GetDirectoryName(it.Asset.Path)!, Path.GetFileNameWithoutExtension(it.Asset.Path));
                var srt = Directory.GetFiles(Path.GetDirectoryName(it.Asset.Path)!, "*.srt").FirstOrDefault(x => x.StartsWith(stem + ".", StringComparison.OrdinalIgnoreCase));
                if (srt != null) AddSrtCaptions(await File.ReadAllTextAsync(srt, ct), offset);
            }
            consent.IsChecked = false;
            var msg = media.Count == 0 ? "Nothing was downloaded." : $"Downloaded {media.Count} file{(media.Count == 1 ? "" : "s")} to {DownloadsDir}. They're in your media bin.";
            if (failed.Count > 0) msg += "\n\nThese didn't work:\n" + string.Join("\n", failed);
            return msg;
        });

        body.Children.Add(ToolButton("Open downloads folder", () => { Directory.CreateDirectory(DownloadsDir); System.Diagnostics.Process.Start("explorer.exe", DownloadsDir); }));
        body.Children.Add(ToolButton("Update downloader", () => _ = RunJob("Update downloader", async ct => await Downloader.UpdateAsync(ct), needsFfmpeg: false),
            "Sites change often. If a link stops working, update first."));
    }

    /// <summary>"90", "1:30" or "1:02:03" → seconds.</summary>
    private static double? ParseTime(string s)
    {
        s = s.Trim();
        if (s.Length == 0) return null;
        double total = 0;
        foreach (var part in s.Split(':'))
        {
            if (!double.TryParse(part, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v)) return null;
            total = total * 60 + v;
        }
        return total;
    }

    // ---------------------------------------------------------------- captions

    private ComboBox? _modelBox, _langBox;

    private sealed record CaptionLook(string Id, string Name, string Font, string Color, double Size, double Outline, string? Box, bool Upper, string Mode);

    private static readonly CaptionLook[] Looks =
    {
        new("clean", "Clean", "Montserrat", "#FFFFFF", 0.055, 0, null, false, "lines"),
        new("bold", "Bold yellow", "Montserrat Black", "#FFE14D", 0.06, 6, null, false, "lines"),
        new("boxed", "Boxed", "Poppins", "#FFFFFF", 0.05, 0, "#B0000000", false, "lines"),
        new("karaoke", "Karaoke highlight", "Montserrat Black", "#FFFFFF", 0.062, 6, null, true, "karaoke"),
        new("oneword", "One word at a time", "Anton", "#FFFFFF", 0.1, 6, null, true, "words"),
        new("pop", "Word pop", "Bangers", "#FFFFFF", 0.085, 5, null, true, "pop"),
        new("comic", "Comic", "Luckiest Guy", "#FFD23F", 0.07, 7, null, true, "lines"),
        new("minimal", "Minimal lowercase", "Inter", "#FFFFFF", 0.045, 0, null, false, "lower"),
        new("typewriter", "Typewriter", "Special Elite", "#FFFFFF", 0.05, 0, "#90000000", false, "type"),
        new("neon", "Neon", "Righteous", "#8EF6FF", 0.06, 0, null, false, "lines"),
    };

    private void BuildCaptionTools(StackPanel p, bool standalone = false)
    {
        StackPanel body;
        if (standalone)
        {
            body = p;
            p.Children.Add(Ui.Header("Auto captions"));
            p.Children.Add(Note("Select a clip with speech, pick a look, press Generate. Speech recognition runs on your PC — nothing is uploaded."));
        }
        else body = Body(Group(p, "Auto captions", "Speech to text on your PC (whisper.cpp). Nothing is uploaded."));
        _modelBox = Ui.Combo(ToolLocator.WhisperModels.Select(m => (m.File, $"{m.Name} · {m.SizeMb} MB")), _settings.WhisperModel ?? "ggml-base.bin");
        _modelBox.SelectionChanged += (_, _) => { _settings.WhisperModel = Ui.Selected<string>(_modelBox); _settings.Save(); };
        _langBox = Ui.Combo(new[] { ("auto", "Detect language"), ("en", "English"), ("es", "Spanish"), ("fr", "French"), ("de", "German"), ("ar", "Arabic"), ("hi", "Hindi"), ("ur", "Urdu"), ("pt", "Portuguese"), ("it", "Italian"), ("tr", "Turkish"), ("ru", "Russian"), ("ja", "Japanese"), ("ko", "Korean"), ("zh", "Chinese") }, "auto");
        body.Children.Add(Ui.Row("Accuracy", _modelBox));
        body.Children.Add(Ui.Row("Language", _langBox));

        var look = Ui.Combo(Looks.Select(l => (l.Id, l.Name)), "karaoke");
        body.Children.Add(Ui.Row("Look", look));
        var fonts = new List<(string, string)> { ("", "Look's font") };
        fonts.AddRange(Services.FontInstaller.BundledFamilies.Select(f => (f, f)));
        var font = Ui.Combo(fonts, "");
        body.Children.Add(Ui.Row("Font", font));
        var pos = Ui.Combo(new[] { (0.33, "Bottom"), (0.0, "Middle"), (-0.3, "Top") }, 0.33);
        body.Children.Add(Ui.Row("Position", pos));
        var size = Ui.Slider(1, 0.6, 1.8, 0.05);
        body.Children.Add(Ui.Row("Size", size));
        var hi = Ui.Combo(new[] { ("#FFE14D", "Yellow"), ("#3DF07A", "Green"), ("#FF4D8D", "Pink"), ("#4DB8FF", "Blue"), ("#FF8A3D", "Orange") }, "#FFE14D");
        body.Children.Add(Ui.Row("Highlight", hi));

        body.Children.Add(new Button
        {
            Content = "Generate captions", Style = (Style)Application.Current.Resources["AccentButtonStyle"], HorizontalAlignment = HorizontalAlignment.Stretch,
        }.Also(b => b.Click += (_, _) => _ = GenerateCaptions(Looks.First(l => l.Id == (Ui.Selected<string>(look) ?? "clean")),
            Ui.Selected<string>(font) is { Length: > 0 } ff ? ff : null, Ui.Selected<double>(pos), size.Value, Ui.Selected<string>(hi) ?? "#FFE14D")));
        body.Children.Add(ToolButton("Restyle existing captions with this look", () => RestyleCaptions(Looks.First(l => l.Id == (Ui.Selected<string>(look) ?? "clean")),
            Ui.Selected<string>(font) is { Length: > 0 } ff ? ff : null, Ui.Selected<double>(pos), size.Value)));
        body.Children.Add(ToolButton("Remove filler words (um, uh…)", () => _ = RemoveFillers()));
        body.Children.Add(ToolButton("Import .srt subtitles as captions", () => _ = ImportSrt()));
        body.Children.Add(ToolButton("Save captions as .srt", () => _ = SaveSrt()));
        body.Children.Add(Note("First use downloads the speech model you pick (75–466 MB). Captions are normal text clips — edit words, fonts and animation in the Inspector."));

        if (!standalone) return;
        // ---- Edit by text: the clip's words; mark words to cut them out of the video.
        p.Children.Add(Ui.Header("Edit video by text"));
        p.Children.Add(Note("Select a clip with speech and show its transcript. Click words to mark them (they turn red), then cut them out of the video in one go."));
        var words = new StackPanel { Spacing = 4 };
        var marked = new HashSet<int>();
        List<Word>? current = null;
        Clip? currentClip = null;
        var cut = new Button { Content = "Cut marked words", IsEnabled = false, HorizontalAlignment = HorizontalAlignment.Stretch };
        p.Children.Add(ToolButton("Show transcript of selected clip", () =>
        {
            if (SelectedMedia("Select a clip with speech on the timeline first.", audio: true) is not (Track _, Clip c, MediaAsset m)) return;
            _ = RunJob("Transcript", async ct =>
            {
                var w = await TranscriptFor(c, m, ct);
                current = w; currentClip = c; marked.Clear(); cut.IsEnabled = false;
                words.Children.Clear();
                if (w == null || w.Count == 0) return "No speech was found in this clip.";
                foreach (var (line, ls, le) in Captions.Chunk(w, maxChars: 34, dropFillers: false))
                {
                    var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
                    foreach (var (word, idx) in w.Select((x, i) => (x, i)).Where(x => x.x.Start >= ls - 1e-6 && x.x.End <= le + 1e-6))
                    {
                        var b = new ToggleButton { Content = word.Text, Padding = new Thickness(5, 2, 5, 2), MinWidth = 0, FontSize = 13 };
                        if (Captions.Fillers.Contains(word.Text.Trim('.', ',', '!', '?'))) b.Opacity = 0.6; // um, uh…
                        int wi = idx;
                        b.Click += (_, _) =>
                        {
                            if (b.IsChecked == true) marked.Add(wi); else marked.Remove(wi);
                            b.Foreground = b.IsChecked == true ? new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 255, 90, 90)) : null;
                            cut.IsEnabled = marked.Count > 0;
                            if (currentClip != null) _session.SetPlayhead(ToTimeline(currentClip, current![wi].Start));
                        };
                        row.Children.Add(b);
                    }
                    if (row.Children.Count > 0) words.Children.Add(row);
                }
                return null;
            });
        }));
        cut.Click += (_, _) =>
        {
            if (current == null || currentClip == null || marked.Count == 0) return;
            // Neighbouring marked words become one cut, padded a little so no syllable is left behind.
            var ranges = marked.OrderBy(i => i).Select(i => (Flicks.FromSeconds(Math.Max(0, current[i].Start - 0.02)), Flicks.FromSeconds(current[i].End + 0.03))).ToList();
            var merged = new List<(long, long)>();
            foreach (var r in ranges)
                if (merged.Count > 0 && r.Item1 - merged[^1].Item2 < Flicks.FromSeconds(0.12)) merged[^1] = (merged[^1].Item1, Math.Max(merged[^1].Item2, r.Item2));
                else merged.Add(r);
            var cid = currentClip.Id;
            int n = 0;
            _session.Execute("Cut words", (ed, seq) => seq.Find(cid) is (Track tr, Clip cc) && (n = RangeCutter.RemoveSourceRanges(ed, tr, cc, merged, Flicks.FromSeconds(0.05))) > 0);
            words.Children.Clear(); marked.Clear(); cut.IsEnabled = false; current = null;
            ShowMessage("Edit by text", n == 0 ? "Nothing was cut." : $"Cut {n} part{(n == 1 ? "" : "s")} out of the video. Press Ctrl+Z to undo.");
        };
        p.Children.Add(new ScrollViewer { Content = words, MaxHeight = 320 });
        p.Children.Add(cut);

        // ---- All captions as editable text
        p.Children.Add(Ui.Header("Caption list"));
        var list = new StackPanel { Spacing = 4 };
        void FillList()
        {
            list.Children.Clear();
            var caps = _session.Sequence.Tracks.SelectMany(t => t.Clips).Where(c => c.Kind == ClipKind.Text && (c.Name ?? "").StartsWith("Caption")).OrderBy(c => c.Start).ToList();
            if (caps.Count == 0) { list.Children.Add(Note("No captions yet.")); return; }
            foreach (var c in caps)
            {
                var cid = c.Id;
                var g = new Grid { ColumnSpacing = 4 };
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var go = new Button { Content = Timecode.Short(c.Start), FontSize = 11, Padding = new Thickness(4, 2, 4, 2), MinWidth = 0 };
                go.Click += (_, _) => { _session.SetPlayhead(c.Start); _session.Select(cid); };
                var box = new TextBox { Text = c.Text!.Text, FontSize = 13, TextWrapping = TextWrapping.Wrap };
                box.LostFocus += (_, _) =>
                {
                    if (_session.Sequence.Find(cid) is (Track, Clip cur) && cur.Text!.Text != box.Text)
                        _session.UpdateClip(cid, "Edit caption", x => { x.Text!.Text = box.Text; x.Text.HighlightLength = Math.Min(x.Text.HighlightLength, Math.Max(0, box.Text.Length - x.Text.HighlightStart)); });
                };
                Grid.SetColumn(box, 1);
                g.Children.Add(go); g.Children.Add(box);
                list.Children.Add(g);
            }
        }
        FillList();
        p.Children.Add(ToolButton("Refresh list", FillList));
        p.Children.Add(new ScrollViewer { Content = list, MaxHeight = 360 });
    }
    private async Task<List<Word>?> TranscriptFor(Clip c, MediaAsset m, CancellationToken ct)
    {
        var key = (c.MediaId, c.SourceIn, c.SourceLength);
        if (_transcripts.TryGetValue(key, out var cached)) return cached;
        var lang = Ui.Selected<string>(_langBox!) ?? "auto";
        var words = await new Transcriber().TranscribeAsync(m.Path, Sec(c.SourceIn), Sec(c.SourceLength), Ui.Selected<string>(_modelBox!) ?? "ggml-base.bin", lang,
            new Progress<(string Stage, double Fraction)>(x => JobProgress(x.Stage + "…", x.Fraction)), ct);
        _transcripts[key] = words;
        return words;
    }

    /// <summary>Source seconds → timeline time for a constant-speed, forward clip.</summary>
    private static long ToTimeline(Clip c, double sourceSeconds) => c.Start + (long)((Flicks.FromSeconds(sourceSeconds) - c.SourceIn) / Math.Max(0.01, c.Speed));

    private const string CaptionTrackTag = "caption";

    private void StyleCaption(Clip k, CaptionLook look, string? font, double pos, double size)
    {
        double h = _session.Sequence.Height;
        var t = k.Text!;
        t.Font = font ?? look.Font;
        t.Bold = false;
        t.Size = Math.Round(h * look.Size * size);
        t.Color = look.Color;
        t.OutlineWidth = look.Outline;
        t.OutlineColor = "#000000";
        t.Shadow = look.Box == null;
        t.Background = look.Box;
        if (look.Upper) t.Text = t.Text.ToUpperInvariant();
        if (look.Mode == "lower") t.Text = t.Text.ToLowerInvariant().TrimEnd('.');
        k.Y = Math.Round(h * pos);
        k.Name = "Caption: " + (t.Text.Length > 20 ? t.Text[..20] + "…" : t.Text);
        if (look.Id == "neon")
        {
            var glow = Effect.Create(EffectType.Glow); glow.Params["threshold"] = 0.2; glow.Params["radius"] = 18; glow.Params["intensity"] = 1.8;
            k.Effects.Add(glow);
        }
        if (look.Mode is "pop" or "words")
        {
            Animation.SetKey(k, Prop.Scale, 0, look.Mode == "pop" ? 0.5 : 0.85, 0).Easing = EasingKind.Overshoot;
            Animation.SetKey(k, Prop.Scale, Flicks.FromSeconds(0.12), 1, 0);
        }
        if (look.Mode == "type") { t.Animator = TextAnimator.Typewriter; t.AnimatorDuration = Math.Min(k.Duration * 2 / 3, Flicks.FromSeconds(0.04 * t.Text.Length)); }
    }

    private Task GenerateCaptions(CaptionLook look, string? font, double pos, double size, string highlight)
    {
        if (SelectedMedia("Select a clip with speech on the timeline first.", audio: true) is not (Track _, Clip c, MediaAsset m)) return Task.CompletedTask;
        if (c.Reverse || c.Keyframes.ContainsKey(Prop.Speed)) { ShowMessage("Auto captions", "Captions need a clip playing forward at a steady speed."); return Task.CompletedTask; }
        return RunJob("Auto captions", async ct =>
        {
            var words = await TranscriptFor(c, m, ct);
            if (words == null || words.Count == 0) return "No speech was found in this clip.";
            List<(string Text, long Start, long End)> caps;
            List<(int Start, int Len)>? hl = null;
            switch (look.Mode)
            {
                case "karaoke":
                    var k = Captions.Karaoke(words, maxChars: 26);
                    caps = k.Select(x => (x.Text, ToTimeline(c, x.Start), ToTimeline(c, x.End))).ToList();
                    hl = k.Select(x => (x.HiStart, x.HiLength)).ToList();
                    break;
                case "words":
                case "pop":
                    var single = words.Where(w => !Captions.Fillers.Contains(w.Text.Trim('.', ',', '!', '?'))).ToList();
                    caps = single.Select((w, i) => (w.Text.Trim(',', '.'), ToTimeline(c, w.Start), ToTimeline(c, Math.Max(w.End, i + 1 < single.Count ? Math.Min(single[i + 1].Start, w.End + 0.4) : w.End + 0.3)))).ToList();
                    break;
                default:
                    caps = Captions.Chunk(words, maxChars: 32).Select(x => (x.Text, ToTimeline(c, x.Start), ToTimeline(c, x.End + 0.15))).ToList();
                    break;
            }
            int n = _session.AddCaptions(caps, (clip, i) =>
            {
                StyleCaption(clip, look, font, pos, size);
                if (hl != null) { clip.Text!.HighlightStart = hl[i].Start; clip.Text.HighlightLength = hl[i].Len; clip.Text.HighlightColor = highlight; }
            });
            return n == 0 ? "No captions were added." : null;
        });
    }

    private void RestyleCaptions(CaptionLook look, string? font, double pos, double size)
    {
        var ids = _session.Sequence.Tracks.SelectMany(t => t.Clips).Where(c => c.Kind == ClipKind.Text && (c.Name ?? "").StartsWith("Caption")).Select(c => c.Id).ToList();
        if (ids.Count == 0) { ShowMessage("Restyle captions", "There are no captions on the timeline yet."); return; }
        _session.Execute("Restyle captions", (_, seq) =>
        {
            foreach (var id in ids)
                if (seq.Find(id) is (Track, Clip c))
                {
                    int hs = c.Text!.HighlightStart, hl = c.Text.HighlightLength; var hc = c.Text.HighlightColor;
                    c.Effects.Clear(); c.Keyframes.Remove(Prop.Scale); c.Text.Animator = TextAnimator.None;
                    StyleCaption(c, look, font, pos, size);
                    if (look.Mode == "karaoke") { c.Text.HighlightStart = hs; c.Text.HighlightLength = hl; c.Text.HighlightColor = hc; }
                    else c.Text.HighlightLength = 0;
                }
            return true;
        });
    }

    private void AddSrtCaptions(string srt, long offset)
    {
        var caps = Captions.ParseSrt(srt).Select(x => (x.Text, offset + Flicks.FromSeconds(x.Start), offset + Flicks.FromSeconds(x.End))).ToList();
        _session.AddCaptions(caps, (k, _) => StyleCaption(k, Looks[0], null, 0.33, 1));
    }

    private async Task ImportSrt()
    {
        var picker = new Windows.Storage.Pickers.FileOpenPicker();
        picker.FileTypeFilter.Add(".srt"); picker.FileTypeFilter.Add(".vtt");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        var file = await picker.PickSingleFileAsync();
        if (file == null) return;
        AddSrtCaptions(await File.ReadAllTextAsync(file.Path), 0);
    }

    private Task RemoveFillers()
    {
        if (SelectedMedia("Select a clip with speech on the timeline first.", audio: true) is not (Track t, Clip c, MediaAsset m)) return Task.CompletedTask;
        return RunJob("Remove filler words", async ct =>
        {
            var words = await TranscriptFor(c, m, ct);
            var ranges = Captions.FillerRanges(words ?? new()).Select(r => (Flicks.FromSeconds(r.Start), Flicks.FromSeconds(r.End))).ToList();
            if (ranges.Count == 0) return "No filler words found.";
            int n = 0;
            _session.Execute("Remove filler words", (ed, seq) =>
                seq.Find(c.Id) is (Track tr, Clip cc) && (n = RangeCutter.RemoveSourceRanges(ed, tr, cc, ranges, Flicks.FromSeconds(0.08))) > 0);
            return $"Removed {n} filler word{(n == 1 ? "" : "s")}. Press Ctrl+Z to undo.";
        });
    }

    private async Task SaveSrt()
    {
        var caps = _session.Sequence.Tracks.SelectMany(t => t.Clips).Where(c => c.Kind == ClipKind.Text && c.Text != null)
            .OrderBy(c => c.Start).Select(c => (c.Text!.Text.Replace('\n', ' '), Sec(c.Start), Sec(c.End))).ToList();
        if (caps.Count == 0) { ShowMessage("Save captions", "There are no text clips on the timeline yet."); return; }
        var picker = new Windows.Storage.Pickers.FileSavePicker { SuggestedFileName = _session.Project.Name };
        picker.FileTypeChoices.Add("Subtitles", new List<string> { ".srt" });
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        var file = await picker.PickSaveFileAsync();
        if (file == null) return;
        await File.WriteAllTextAsync(file.Path, Captions.ToSrt(caps));
    }

    // ---------------------------------------------------------------- AutoCut

    private void BuildAutoCut(StackPanel p)
    {
        var body = Body(Group(p, "AutoCut", "Pick clips and a song — FlowCut edits them together on the beat.", open: true));
        body.Children.Add(new Button { Content = "Make an AutoCut…", Style = (Style)Application.Current.Resources["AccentButtonStyle"], HorizontalAlignment = HorizontalAlignment.Stretch }
            .Also(b => b.Click += async (_, _) => await AutoCutDialogAsync()));
    }

    private async Task AutoCutDialogAsync()
    {
        var shots = _library.Items.Where(i => i.Asset.HasVideo).ToList();
        var songs = _library.Items.Where(i => i.Asset.HasAudio && !i.Asset.IsStill).ToList();
        if (shots.Count == 0 || songs.Count == 0) { ShowMessage("AutoCut", "Import some videos or pictures and a song first (the Media tab or the Download tab)."); return; }
        var panel = new StackPanel { Spacing = 8, MinWidth = 380 };
        panel.Children.Add(new TextBlock { Text = "Clips", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        var checks = new StackPanel { Spacing = 2 };
        foreach (var it in shots) checks.Children.Add(new CheckBox { Content = it.Name, Tag = it.Asset.Id, IsChecked = true });
        panel.Children.Add(new ScrollViewer { Content = checks, MaxHeight = 220 });
        var song = Ui.Combo(songs.Select(i => (i.Asset.Id, i.Name)), songs.FirstOrDefault(i => i.Asset.Kind == MediaKind.Audio)?.Asset.Id ?? songs[0].Asset.Id);
        panel.Children.Add(Ui.Row("Song", song));
        var pace = Ui.Combo(new[] { (1, "Fast — every beat"), (2, "Medium — every 2 beats"), (4, "Relaxed — every bar") }, 2);
        panel.Children.Add(Ui.Row("Pace", pace));
        var tr = Ui.Combo(new[] { ((TransitionType?)null, "Hard cuts"), (TransitionType.Flash, "Flash"), (TransitionType.ZoomPunch, "Zoom punch"), (TransitionType.WhipPan, "Whip pan"), (TransitionType.CrossDissolve, "Dissolve") }, (TransitionType?)TransitionType.ZoomPunch);
        panel.Children.Add(Ui.Row("Every 4th cut", tr));
        var d = new ContentDialog
        {
            Title = "AutoCut", Content = panel, PrimaryButtonText = "Make it", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme,
        };
        if (await d.ShowAsync() != ContentDialogResult.Primary) return;
        var ids = checks.Children.OfType<CheckBox>().Where(c => c.IsChecked == true).Select(c => (Guid)c.Tag).ToList();
        if (ids.Count == 0) return;
        var musicId = Ui.Selected<Guid>(song);
        int every = Math.Max(1, Ui.Selected<int>(pace));
        var transition = Ui.Selected<TransitionType?>(tr);
        var music = _session.Project.FindMedia(musicId)!;
        await RunJob("AutoCut", async ct =>
        {
            JobProgress("Listening for the beat…", null);
            var env = await MediaAnalyzer.EnvelopeAsync(music.Path, 0, Sec(music.Duration), 100, ct);
            var (beats, bpm) = BeatDetector.Detect(env, 100);
            int n = _session.AutoCut(ids, musicId, beats, every, transition);
            return n == 0 ? "Couldn't make an edit — the clips may be too short for this pace." : $"Made {n} cuts on the beat ({bpm:0} BPM). Undo with Ctrl+Z.";
        });
    }

    // ---------------------------------------------------------------- background removal

    private void BuildBackgroundRemoval(StackPanel p)
    {
        var body = Body(Group(p, "Remove background", "One click: cut the person or object out of a video or picture. Runs on your graphics card.", open: true));
        var model = Ui.Combo(Services.OnnxSegmenter.Models.Select(m => (m.Id, $"{m.Name} · {m.SizeMb} MB")), _settings.CutoutModel ?? "people");
        model.SelectionChanged += (_, _) => { _settings.CutoutModel = Ui.Selected<string>(model); _settings.Save(); };
        body.Children.Add(Ui.Row("Model", model));
        var soft = Ui.Slider(0.25, 0, 0.8, 0.05);
        body.Children.Add(Ui.Row("Edge softness", soft));
        var shift = Ui.Slider(0, -4, 4, 1);
        body.Children.Add(Ui.Row("Shrink / grow edge", shift));
        var steady = Ui.Slider(0.35, 0, 0.8, 0.05);
        body.Children.Add(Ui.Row("Reduce flicker", steady));
        body.Children.Add(new Button { Content = "Remove background from selected clip", Style = (Style)Application.Current.Resources["AccentButtonStyle"], HorizontalAlignment = HorizontalAlignment.Stretch }
            .Also(b => b.Click += (_, _) => _ = RemoveBackground(Services.OnnxSegmenter.Models.First(m => m.Id == (Ui.Selected<string>(model) ?? "people")),
                new MatteRefiner { Softness = soft.Value, Shift = (int)shift.Value, Temporal = steady.Value })));
        body.Children.Add(Note("Makes a new transparent copy (ProRes 4444 .mov, or .png for pictures) and swaps it in. Put a new background on the track below. First use downloads the model."));

        // --- Put a background behind the cut-out (one click) ---
        var bgBody = Body(Group(p, "Add a background", "Drop a colour or a designed background behind the selected cut-out.", open: true));
        var bgStyle = Ui.Combo(
            new[] { ("solid", "Solid colour") }.Concat(Services.BackgroundMaker.Styles.Select(x => (x.Id.ToString(), x.Name))), "solid");
        bgBody.Children.Add(Ui.Row("Style", bgStyle));
        string colA = "#1e3c72", colB = "#2a5298";
        bgBody.Children.Add(Ui.Row("Colour", ColorButton(colA, false, v => colA = v)));
        bgBody.Children.Add(Ui.Row("Colour 2", ColorButton(colB, false, v => colB = v)));
        var prompt = new TextBox { PlaceholderText = "Describe it (e.g. sunset, ocean, night)…", Margin = new Thickness(0, 4, 0, 0) };
        bgBody.Children.Add(prompt);
        var fromWords = new Button { Content = "Pick colours from the words", FontSize = 12, Margin = new Thickness(0, 4, 0, 0) };
        fromWords.Click += (_, _) =>
        {
            var (pa, pb, st) = Services.BackgroundMaker.Palette(prompt.Text);
            colA = pa; colB = pb;
            bgStyle.SelectedItem = bgStyle.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string?)i.Tag == st.ToString()) ?? bgStyle.SelectedItem;
            ShowMessage("Background", $"Set colours {pa} and {pb}. Now press “Add behind selected”.");
        };
        bgBody.Children.Add(fromWords);
        bgBody.Children.Add(new Button { Content = "Add behind selected clip", Style = (Style)Application.Current.Resources["AccentButtonStyle"], HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 4, 0, 0) }
            .Also(b => b.Click += (_, _) => _ = AddBackground(Ui.Selected<string>(bgStyle) ?? "solid", colA, colB)));
        bgBody.Children.Add(Note("Inserts a full-screen background on a new track just behind the selected clip. True text-to-image AI backgrounds aren't built in yet."));
    }

    private Task RemoveBackground(Services.SegmentModel model, MatteRefiner refiner)
    {
        if (SelectedMedia("Select a video or picture on the timeline first.", video: true) is not (Track _, Clip c, MediaAsset m)) return Task.CompletedTask;
        if (c.Reverse || c.Keyframes.ContainsKey(Prop.Speed)) { ShowMessage("Remove background", "Turn off reverse and speed ramps on this clip first (you can add them back after)."); return Task.CompletedTask; }
        return RunJob("Remove background", async ct =>
        {
            JobProgress("Getting the AI model ready…", null);
            using var seg = await Services.OnnxSegmenter.LoadAsync(model, new Progress<double>(f => JobProgress($"Downloading the {model.Name.Split(' ')[0].ToLower()} model…", f)), ct);
            string name = Path.GetFileNameWithoutExtension(m.Path);
            string outPath;
            long newIn = 0;
            if (m.IsStill)
            {
                outPath = Path.Combine(GeneratedDir, $"{name} (cutout).png");
                JobProgress("Cutting out…", null);
                await StillCutout.ProcessAsync(m, seg, refiner, outPath, ct);
            }
            else
            {
                outPath = Path.Combine(GeneratedDir, $"{name} (cutout {DateTime.Now:HHmmss}).mov");
                double start = Sec(c.SourceIn), len = Sec(c.SourceLength);
                var sw = System.Diagnostics.Stopwatch.StartNew();
                await BackgroundRemover.ProcessAsync(m, start, len, seg, refiner, outPath,
                    new Progress<double>(f => JobProgress($"Cutting out {f:P0}{(seg.UsingGpu ? "" : " (CPU — slower)")}" +
                        (f > 0.02 ? $" · about {TimeSpan.FromSeconds(sw.Elapsed.TotalSeconds * (1 - f) / f):m\\:ss} left" : ""), f)), ct);
            }
            var items = await _library.ImportAsync(new[] { outPath });
            if (items.FirstOrDefault() is not { } it) return "The cut-out file couldn't be imported.";
            _session.Execute("Remove background", (_, s) =>
            {
                if (s.Find(c.Id) is not (Track, Clip cc)) return false;
                cc.MediaId = it.Asset.Id;
                cc.SourceIn = newIn;
                return true;
            });
            return null;
        });
    }

    private Task AddBackground(string style, string colorA, string colorB)
    {
        if (_session.Selected is not (_, Clip c)) { ShowMessage("Add background", "Select a clip first (usually the cut-out)."); return Task.CompletedTask; }
        if (style == "solid") { _session.AddColorBackgroundBehind(c.Id, colorA); return Task.CompletedTask; }
        if (!Enum.TryParse<Services.BackgroundMaker.Style>(style, out var st)) { _session.AddColorBackgroundBehind(c.Id, colorA); return Task.CompletedTask; }
        return RunJob("Make background", async ct =>
        {
            int w = Math.Max(16, _session.Sequence.Width), h = Math.Max(16, _session.Sequence.Height);
            var path = Path.Combine(GeneratedDir, $"Background {st} {DateTime.Now:HHmmss}.png");
            await Services.BackgroundMaker.RenderAsync(st, colorA, colorB, w, h, path);
            var items = await _library.ImportAsync(new[] { path });
            if (items.FirstOrDefault() is not { } it) return "Couldn't create the background.";
            _session.AddImageBackgroundBehind(c.Id, it.Asset.Id);
            return null;
        }, needsFfmpeg: false);
    }

    // ---------------------------------------------------------------- smart cuts

    private void BuildSmartCuts(StackPanel p)
    {
        var body = Body(Group(p, "Smart cuts", "Remove silences, split at scene changes, or cut to the music."));
        var thr = Ui.Number(-35, -70, -10, 1);
        var minLen = Ui.Number(0.6, 0.2, 5, 0.1, 1);
        var pad = Ui.Number(0.12, 0, 1, 0.02, 2);
        body.Children.Add(Ui.Row("Quieter than (dB)", thr));
        body.Children.Add(Ui.Row("Longer than (s)", minLen));
        body.Children.Add(Ui.Row("Keep around speech (s)", pad));
        body.Children.Add(ToolButton("Remove silences from selected clip", () => _ = RemoveSilences(thr.Value, minLen.Value, pad.Value)));
        var sens = Ui.Slider(0.35, 0.1, 0.8, 0.05);
        body.Children.Add(Ui.Row("Scene sensitivity", sens));
        body.Children.Add(ToolButton("Split selected clip at scene changes", () => _ = SplitScenes(0.9 - sens.Value)));
        var every = Ui.Combo(new[] { (1, "Every beat"), (2, "Every 2 beats"), (4, "Every bar (4)") }, 2);
        body.Children.Add(Ui.Row("Cut", every));
        body.Children.Add(ToolButton("Cut main track to the selected music's beat", () => _ = BeatCuts(Ui.Selected<int>(every))));
        body.Children.Add(ToolButton("Add beat markers from the selected music", () => _ = BeatCuts(Ui.Selected<int>(every), markersOnly: true),
            "Marks every beat on the timeline; clips snap to the markers while you edit."));
    }

    private Task RemoveSilences(double db, double minSeconds, double keep)
    {
        if (SelectedMedia("Select a clip with sound on the timeline first.", audio: true) is not (Track t, Clip c, MediaAsset m)) return Task.CompletedTask;
        return RunJob("Remove silences", async ct =>
        {
            var sil = await MediaAnalyzer.SilencesAsync(m.Path, db, minSeconds, ct);
            double end = Sec(m.Duration);
            var ranges = sil.Select(s => (Start: s.Start <= 0.01 ? 0 : s.Start + keep, End: double.IsInfinity(s.End) || s.End >= end - 0.01 ? end : s.End - keep))
                .Where(r => r.End - r.Start > 0.05)
                .Select(r => (Flicks.FromSeconds(r.Start), Flicks.FromSeconds(r.End))).ToList();
            if (ranges.Count == 0) return "No silences found with these settings.";
            int n = 0;
            _session.Execute("Remove silences", (ed, seq) =>
                seq.Find(c.Id) is (Track tr, Clip cc) && (n = RangeCutter.RemoveSourceRanges(ed, tr, cc, ranges, Flicks.FromSeconds(0.1))) > 0);
            return n == 0 ? "Nothing in the selected part of the clip was silent enough." : $"Removed {n} silent part{(n == 1 ? "" : "s")}. Press Ctrl+Z to undo.";
        });
    }

    private Task SplitScenes(double threshold)
    {
        if (SelectedMedia("Select a video clip on the timeline first.", video: true) is not (Track _, Clip c, MediaAsset m)) return Task.CompletedTask;
        return RunJob("Scene detection", async ct =>
        {
            var cuts = await MediaAnalyzer.ScenesAsync(m.Path, threshold, ct);
            var times = cuts.Select(s => ToTimeline(c, s)).Where(x => x > c.Start && x < c.End).ToList();
            if (times.Count == 0) return "No scene changes found.";
            int n = _session.SplitAtTimes(times, c.Id);
            return $"Split into {n + 1} parts.";
        });
    }

    private Task BeatCuts(int every, bool markersOnly = false)
    {
        if (SelectedMedia("Select the music clip on the timeline first.", audio: true) is not (Track _, Clip c, MediaAsset m)) return Task.CompletedTask;
        return RunJob("Beat sync", async ct =>
        {
            var env = await MediaAnalyzer.EnvelopeAsync(m.Path, Sec(c.SourceIn), Sec(c.SourceLength), 100, ct);
            var (beats, bpm) = BeatDetector.Detect(env, 100);
            if (beats.Count < 2) return "Couldn't find a clear beat in this music.";
            var times = beats.Where((_, i) => i % Math.Max(1, every) == 0).Select(b => c.Start + (long)(Flicks.FromSeconds(b) / Math.Max(0.01, c.Speed))).ToList();
            if (markersOnly)
            {
                int m = _session.AddMarkers(times, "Beat", "#FF4D8D");
                return $"About {bpm:0} BPM. Added {m} beat marker{(m == 1 ? "" : "s")}. Clips snap to them; Shift+M jumps to the next one.";
            }
            int n = _session.SplitAtTimes(times);
            return $"About {bpm:0} BPM. Made {n} cut{(n == 1 ? "" : "s")} on the main track — delete or swap the pieces to edit on the beat.";
        });
    }

    // ---------------------------------------------------------------- audio

    private void BuildAudioTools(StackPanel p)
    {
        var body = Body(Group(p, "Audio", "Voice-over, auto-ducking, voice clean-up and sync."));
        var rec = new Button { Content = _mic == null ? "● Record voice-over at playhead" : "■ Stop recording", HorizontalAlignment = HorizontalAlignment.Stretch };
        rec.Click += (_, _) => { ToggleRecording(); rec.Content = _mic == null ? "● Record voice-over at playhead" : "■ Stop recording"; };
        body.Children.Add(rec);
        var duck = Ui.Slider(0.25, 0.05, 0.8, 0.05);
        body.Children.Add(Ui.Row("Music level under speech", duck));
        body.Children.Add(ToolButton("Auto-duck selected music under speech", () => _ = AutoDuck(duck.Value)));
        body.Children.Add(ToolButton("Clean up voice on selected clip", () => _ = CleanVoice(), "Removes hum and background noise and evens out loudness."));
        var vfx = Ui.Combo(MediaAnalyzer.VoiceEffects.Select(v => (v.Id, v.Name)), "chipmunk");
        body.Children.Add(Ui.Row("Voice changer", vfx));
        body.Children.Add(ToolButton("Change the voice on selected clip", () => _ = ChangeVoice(Ui.Selected<string>(vfx) ?? "chipmunk")));
        body.Children.Add(ToolButton("Sync selected clip to the main track by sound", () => _ = SyncByAudio(), "For two cameras or a separate mic recording of the same moment."));
    }

    private void ToggleRecording()
    {
        if (_mic != null) { _mic.StopRecording(); return; }
        try
        {
            var dir = Directory.CreateDirectory(Path.Combine(AppPaths.Root, "Recordings")).FullName;
            _micPath = Path.Combine(dir, $"Voice-over {DateTime.Now:yyyy-MM-dd HH-mm-ss}.wav");
            _micAt = _session.Playhead;
            _mic = new WaveInEvent { WaveFormat = new WaveFormat(48000, 16, 1), BufferMilliseconds = 50 };
            _micWriter = new WaveFileWriter(_micPath, _mic.WaveFormat);
            _mic.DataAvailable += (_, a) => _micWriter?.Write(a.Buffer, 0, a.BytesRecorded);
            _mic.RecordingStopped += (_, a) => DispatcherQueue.TryEnqueue(async () =>
            {
                _micWriter?.Dispose(); _micWriter = null;
                _mic?.Dispose(); _mic = null;
                if (_leftTab == "get") BuildLibrary();
                if (a.Exception != null) { ShowMessage("Recording", a.Exception.Message); return; }
                if (_micPath != null && File.Exists(_micPath))
                {
                    var items = await _library.ImportAsync(new[] { _micPath });
                    if (items.FirstOrDefault() is { } it) _session.AddToTimeline(it.Asset.Id, _micAt);
                }
            });
            _mic.StartRecording();
            _player.Play();
        }
        catch (Exception ex)
        {
            _micWriter?.Dispose(); _micWriter = null; _mic?.Dispose(); _mic = null;
            ShowMessage("Recording", "No microphone was found, or Windows blocked access. Check Settings › Privacy & security › Microphone.\n\n" + ex.Message);
        }
    }

    /// <summary>Loudness of everything except <paramref name="except"/> over the given timeline range.</summary>
    private async Task<float[]> SpeechEnvelope(long from, long to, Guid except, CancellationToken ct)
    {
        const int rate = 100;
        var env = new float[(int)Math.Ceiling(Sec(to - from) * rate)];
        foreach (var tr in _session.Sequence.Tracks.Where(t => !t.Muted))
            foreach (var c in tr.Clips.Where(c => c.Id != except && c.Kind == ClipKind.Media && c.End > from && c.Start < to && !c.Reverse && c.Volume > 0))
            {
                if (_session.Project.FindMedia(c.MediaId) is not { HasAudio: true } m) continue;
                long s = Math.Max(from, c.Start), e = Math.Min(to, c.End);
                double srcStart = Sec(c.SourceIn) + Sec(s - c.Start) * c.Speed;
                var part = await MediaAnalyzer.EnvelopeAsync(m.Path, srcStart, Sec(e - s) * c.Speed, rate, ct);
                int off = (int)(Sec(s - from) * rate);
                for (int i = 0; i < part.Length; i++)
                {
                    int j = off + (int)(i / c.Speed);
                    if (j >= 0 && j < env.Length) env[j] = Math.Max(env[j], part[i] * (float)c.Volume);
                }
            }
        return env;
    }

    private Task AutoDuck(double level)
    {
        if (SelectedMedia("Select the music clip on the timeline first.", audio: true) is not (Track _, Clip c, MediaAsset _)) return Task.CompletedTask;
        return RunJob("Auto-duck", async ct =>
        {
            var env = await SpeechEnvelope(c.Start, c.End, c.Id, ct);
            var keys = AutoDucking.Keyframes(env, 100, c.Start, duckGain: level);
            if (keys.Count <= 1) return "No speech found under this music.";
            _session.Execute("Auto-duck", (_, seq) =>
            {
                if (seq.Find(c.Id) is not (Track, Clip cc)) return false;
                AutoDucking.Apply(cc, keys);
                return true;
            });
            return null;
        });
    }

    private Task CleanVoice()
    {
        if (SelectedMedia("Select a clip with speech on the timeline first.", audio: true) is not (Track _, Clip c, MediaAsset m)) return Task.CompletedTask;
        return RunJob("Clean up voice", async ct =>
        {
            var outPath = Path.Combine(GeneratedDir, Path.GetFileNameWithoutExtension(m.Path) + " (clean voice).wav");
            var (exit, _, err) = await MediaAnalyzer.CleanVoiceAsync(m.Path, outPath, ct);
            if (exit != 0) return "FFmpeg couldn't process this file.\n" + err.Split('\n').LastOrDefault(l => l.Trim().Length > 0);
            var items = await _library.ImportAsync(new[] { outPath });
            if (items.FirstOrDefault() is not { } it) return null;
            _session.Execute("Clean up voice", (ed, seq) =>
            {
                if (seq.Find(c.Id) is not (Track, Clip cc)) return false;
                var a = cc.Clone(); a.Id = Guid.NewGuid(); a.MediaId = it.Asset.Id; a.Effects.Clear(); a.Masks.Clear(); a.Keyframes.Remove(Prop.Speed);
                var track = ed.FindOrCreateFreeTrack(TrackKind.Audio, a.Start, a.End, skipMain: true);
                cc.Volume = 0;
                cc.Keyframes.Remove(Prop.Volume); cc.Expressions.Remove(Prop.Volume); // keyframed volume would still be heard
                a.Keyframes.Clear();
                return ed.Insert(track, a, ripple: false);
            });
            return "Added the cleaned voice on an audio track and muted the original clip's sound.";
        });
    }

    private Task ChangeVoice(string effect)
    {
        if (SelectedMedia("Select a clip with a voice on the timeline first.", audio: true) is not (Track _, Clip c, MediaAsset m)) return Task.CompletedTask;
        return RunJob("Voice changer", async ct =>
        {
            var name = MediaAnalyzer.VoiceEffects.First(v => v.Id == effect).Name;
            var outPath = Path.Combine(GeneratedDir, $"{Path.GetFileNameWithoutExtension(m.Path)} ({name.ToLower()} voice).wav");
            var (exit, _, err) = await MediaAnalyzer.VoiceEffectAsync(m.Path, outPath, effect, ct);
            if (exit != 0) return "FFmpeg couldn't process this sound.\n" + err.Split('\n').LastOrDefault(l => l.Trim().Length > 0);
            var items = await _library.ImportAsync(new[] { outPath });
            if (items.FirstOrDefault() is not { } it) return null;
            _session.Execute("Voice changer: " + name, (ed, seq) =>
            {
                if (seq.Find(c.Id) is not (Track, Clip cc)) return false;
                var a = cc.Clone(); a.Id = Guid.NewGuid(); a.MediaId = it.Asset.Id; a.Effects.Clear(); a.Masks.Clear(); a.Keyframes.Remove(Prop.Speed);
                var track = ed.FindOrCreateFreeTrack(TrackKind.Audio, a.Start, a.End, skipMain: true);
                cc.Volume = 0; cc.Keyframes.Remove(Prop.Volume); cc.Expressions.Remove(Prop.Volume); a.Keyframes.Clear();
                return ed.Insert(track, a, ripple: false);
            });
            return $"Added the {name.ToLower()} voice on an audio track and muted the original.";
        });
    }

    private Task SyncByAudio()
    {
        if (SelectedMedia("Select the second camera or mic clip (not on the main track) first.", audio: true) is not (Track t, Clip c, MediaAsset m)) return Task.CompletedTask;
        var main = _session.Sequence.MainTrack;
        var under = main?.Clips.Where(x => x.Kind == ClipKind.Media && x.Id != c.Id).OrderBy(x => Math.Abs(x.Start - c.Start)).FirstOrDefault();
        if (main == null || t == main || under == null || _session.Project.FindMedia(under.MediaId) is not { HasAudio: true } um)
        { ShowMessage("Sync by sound", "Put the main recording on the main track and select the other clip on a track above or below it."); return Task.CompletedTask; }
        return RunJob("Sync by sound", async ct =>
        {
            var a = await MediaAnalyzer.EnvelopeAsync(um.Path, Sec(under.SourceIn), Sec(under.SourceLength), 100, ct);
            var b = await MediaAnalyzer.EnvelopeAsync(m.Path, Sec(c.SourceIn), Sec(c.SourceLength), 100, ct);
            var (off, conf) = AudioSync.FindOffset(a, b, 100, 60);
            if (conf < 0.3) return "Couldn't find matching sound. Make sure both clips recorded the same moment.";
            long newStart = under.Start + Flicks.FromSeconds(off);
            _session.MoveClip(c.Id, t.Id, Math.Max(0, newStart));
            return $"Moved by {Sec(newStart - c.Start):+0.00;-0.00} s (match {conf:P0}).";
        });
    }

    // ---------------------------------------------------------------- motion

    private void BuildMotionTools(StackPanel p)
    {
        var body = Body(Group(p, "Motion", "Make text or stickers follow something, or reframe for vertical video."));
        body.Children.Add(Note("Place a text, sticker or shape over the thing to follow, move the playhead there, select it, then:"));
        body.Children.Add(ToolButton("Track: follow the spot under the selected layer", () => _ = TrackUnderLayer()));
        body.Children.Add(ToolButton("Planar track: pin the selected layer onto a surface", () => _ = PlanarTrack(),
            "Put a picture or video over a phone screen, sign or wall, turn on Corner pin and drag the corners onto the surface's corners, then press this."));
        var aspect = Ui.Combo(new[] { ("9:16", "Vertical 9:16"), ("1:1", "Square 1:1"), ("4:5", "Portrait 4:5") }, "9:16");
        body.Children.Add(Ui.Row("Format", aspect));
        body.Children.Add(ToolButton("Auto reframe the selected clip", () => _ = Reframe(Ui.Selected<string>(aspect) ?? "9:16"),
            "Changes the canvas and pans the clip so the action stays in frame."));
    }

    private Task TrackUnderLayer()
    {
        if (_session.Selected is not (Track lt, Clip layer))
        { ShowMessage("Track motion", "Select the text, sticker or shape that should follow the motion."); return Task.CompletedTask; }
        long t0 = Math.Clamp(_session.Playhead, layer.Start, layer.End - 1);
        var seq = _session.Sequence;
        // The video below the layer at the playhead.
        var video = seq.Tracks.Where(tr => tr.Kind == TrackKind.Video && tr != lt)
            .SelectMany(tr => tr.Clips.Where(c => c.Kind == ClipKind.Media && c.Start <= t0 && t0 < c.End).Select(c => (tr, c)))
            .FirstOrDefault(x => _session.Project.FindMedia(x.c.MediaId) is { HasVideo: true });
        if (video.c == null) { ShowMessage("Track motion", "There's no video under the selected layer at the playhead."); return Task.CompletedTask; }
        var v = video.c;
        var m = _session.Project.FindMedia(v.MediaId)!;
        if (v.Reverse || v.Keyframes.ContainsKey(Prop.Speed)) { ShowMessage("Track motion", "Tracking needs a video playing forward at a steady speed."); return Task.CompletedTask; }
        return RunJob("Tracking", async ct =>
        {
            const double fps = 15;
            long t1 = Math.Min(layer.End, v.End);
            double len = Math.Min(30, Sec(t1 - t0));
            var src0 = Sec(v.SourceTimeAt(t0));
            JobProgress("Reading frames…", null);
            var frames = await MediaAnalyzer.SampleFramesAsync(m.Path, m.Width, m.Height, src0, len * v.Speed, fps / Math.Max(0.01, v.Speed), 640, 640, ct);
            if (frames.Count < 2) return "The video is too short here to track.";
            double sw = frames[0].Width, sh = frames[0].Height;
            double W = seq.Width, H = seq.Height;
            double fit = Math.Min(W / m.Width, H / m.Height) * v.Scale;
            double pxToCanvas = fit * m.Width / sw;
            // Layer position (canvas offset from centre) → sample-frame pixels.
            double lx = Animation.Value(layer, Prop.X, t0 - layer.Start), ly = Animation.Value(layer, Prop.Y, t0 - layer.Start);
            double vx = Animation.Value(v, Prop.X, t0 - v.Start), vy = Animation.Value(v, Prop.Y, t0 - v.Start);
            double fx = sw / 2 + (lx - vx) / pxToCanvas, fy = sh / 2 + (ly - vy) / pxToCanvas;
            if (fx < 12 || fy < 12 || fx > sw - 12 || fy > sh - 12) return "Move the layer over the video first — it's outside the picture.";
            JobProgress("Following the point…", null);
            var track = await Task.Run(() => PointTracker.Track(frames, fx, fy, patch: 10, search: 20), ct);
            int good = track.TakeWhile(p => p.Confidence > 0.5).Count();
            if (good < 2) return "Couldn't follow that spot. Pick something with clear detail (a corner, an eye, a logo).";
            _session.Execute("Track motion", (_, s) =>
            {
                if (s.Find(layer.Id) is not (Track, Clip cl)) return false;
                cl.Keyframes.Remove(Prop.X); cl.Keyframes.Remove(Prop.Y);
                double dx = lx - (vx + (fx - sw / 2) * pxToCanvas), dy = ly - (vy + (fy - sh / 2) * pxToCanvas);
                for (int i = 0; i < good; i++)
                {
                    long lt2 = t0 - cl.Start + (long)(Flicks.PerSecond * i / fps);
                    if (lt2 > cl.Duration) break;
                    var (x, y, _) = track[i];
                    Animation.SetKey(cl, Prop.X, lt2, Math.Round(vx + (x - sw / 2) * pxToCanvas + dx, 1), 0).Easing = EasingKind.Linear;
                    Animation.SetKey(cl, Prop.Y, lt2, Math.Round(vy + (y - sh / 2) * pxToCanvas + dy, 1), 0).Easing = EasingKind.Linear;
                }
                return true;
            });
            return good < track.Count ? $"Tracked {good / fps:0.0} s, then lost the point. You can track again from there." : null;
        });
    }

    /// <summary>Tracks the layer's four corner pins through the video below and keyframes them (corner-pin planar tracking).</summary>
    private Task PlanarTrack()
    {
        if (_session.Selected is not (Track lt, Clip layer)) { ShowMessage("Planar track", "Select the layer to pin (a picture, video or text) first."); return Task.CompletedTask; }
        long t0 = Math.Clamp(_session.Playhead, layer.Start, layer.End - 1);
        var seq = _session.Sequence;
        var video = seq.Tracks.Where(tr => tr.Kind == TrackKind.Video && tr != lt)
            .SelectMany(tr => tr.Clips.Where(c => c.Kind == ClipKind.Media && c.Start <= t0 && t0 < c.End))
            .FirstOrDefault(c => _session.Project.FindMedia(c.MediaId) is { HasVideo: true });
        if (video == null) { ShowMessage("Planar track", "There's no video under the selected layer at the playhead."); return Task.CompletedTask; }
        var m = _session.Project.FindMedia(video.MediaId)!;
        if (video.Reverse || video.Keyframes.ContainsKey(Prop.Speed)) { ShowMessage("Planar track", "Tracking needs a video playing forward at a steady speed."); return Task.CompletedTask; }
        if (!layer.CornerPin) _session.SetCornerPin(layer.Id, true);
        var cl = _session.Sequence.Find(layer.Id)!.Value.Clip;
        return RunJob("Planar tracking", async ct =>
        {
            const double fps = 15;
            long t1 = Math.Min(cl.End, video.End);
            double len = Math.Min(30, Sec(t1 - t0));
            JobProgress("Reading frames…", null);
            var frames = await MediaAnalyzer.SampleFramesAsync(m.Path, m.Width, m.Height, Sec(video.SourceTimeAt(t0)), len * video.Speed, fps / Math.Max(0.01, video.Speed), 640, 640, ct);
            if (frames.Count < 2) return "The video is too short here to track.";
            double sw = frames[0].Width, sh = frames[0].Height, W = seq.Width, H = seq.Height;
            double pxToCanvas = Math.Min(W / m.Width, H / m.Height) * video.Scale * m.Width / sw;
            double vx = W / 2 + Animation.Value(video, Prop.X, t0 - video.Start), vy = H / 2 + Animation.Value(video, Prop.Y, t0 - video.Start);
            var tracks = new List<List<(double X, double Y, double Confidence)>>();
            for (int i = 0; i < 4; i++)
            {
                double px = Animation.Value(cl, Prop.PinX(i), t0 - cl.Start), py = Animation.Value(cl, Prop.PinY(i), t0 - cl.Start);
                double fx = sw / 2 + (px - vx) / pxToCanvas, fy = sh / 2 + (py - vy) / pxToCanvas;
                if (fx < 12 || fy < 12 || fx > sw - 12 || fy > sh - 12) return "Every corner pin must sit on the video. Drag the pins onto the surface's corners first.";
                JobProgress($"Following corner {i + 1} of 4…", i / 4.0);
                tracks.Add(await Task.Run(() => PointTracker.Track(frames, fx, fy, patch: 10, search: 24), ct));
            }
            int good = tracks.Min(tr => tr.TakeWhile(p => p.Confidence > 0.5).Count());
            if (good < 2) return "Couldn't follow the corners. Put each pin on a sharp corner with clear detail.";
            _session.Execute("Planar track", (_, s) =>
            {
                if (s.Find(cl.Id) is not (Track, Clip c)) return false;
                for (int i = 0; i < 4; i++) { c.Keyframes.Remove(Prop.PinX(i)); c.Keyframes.Remove(Prop.PinY(i)); }
                for (int f = 0; f < good; f++)
                {
                    long lt2 = t0 - c.Start + (long)(Flicks.PerSecond * f / fps);
                    if (lt2 > c.Duration) break;
                    for (int i = 0; i < 4; i++)
                    {
                        var (x, y, _) = tracks[i][f];
                        Animation.SetKey(c, Prop.PinX(i), lt2, Math.Round(vx + (x - sw / 2) * pxToCanvas, 1), 0).Easing = EasingKind.Linear;
                        Animation.SetKey(c, Prop.PinY(i), lt2, Math.Round(vy + (y - sh / 2) * pxToCanvas, 1), 0).Easing = EasingKind.Linear;
                    }
                }
                return true;
            });
            return good < tracks[0].Count ? $"Tracked {good / fps:0.0} s, then lost the surface." : null;
        });
    }

    private Task Reframe(string aspect)
    {
        if (SelectedMedia("Select a video clip on the timeline first.", video: true) is not (Track _, Clip c, MediaAsset m)) return Task.CompletedTask;
        return RunJob("Auto reframe", async ct =>
        {
            int h = Math.Max(_session.Sequence.Width, _session.Sequence.Height);
            int w = aspect switch { "1:1" => h, "4:5" => h * 4 / 5, _ => h * 9 / 16 } / 2 * 2;
            const double fps = 4;
            var frames = await MediaAnalyzer.SampleFramesAsync(m.Path, m.Width, m.Height, Sec(c.SourceIn), Sec(c.SourceLength), fps, 160, 160, ct);
            if (frames.Count == 0) return "Couldn't read this clip.";
            var centres = AutoReframe.Centres(frames);
            _session.SetCanvas(w, h);
            _session.Execute("Auto reframe", (_, s) =>
            {
                if (s.Find(c.Id) is not (Track, Clip cc)) return false;
                var samples = centres.Select((x, i) => ((long)(Flicks.PerSecond * i / fps / Math.Max(0.01, cc.Speed)), x)).Where(x => x.Item1 <= cc.Duration).ToList();
                AutoReframe.Apply(cc, samples, m.Width, m.Height, w, h);
                return true;
            });
            return null;
        });
    }

    // ---------------------------------------------------------------- enhance

    private void BuildEnhanceTools(StackPanel p)
    {
        var body = Body(Group(p, "Enhance", "Makes a new, improved copy of the clip's file and swaps it in."));
        var smooth = Ui.Slider(20, 5, 60, 1);
        body.Children.Add(Ui.Row("Steadiness", smooth));
        body.Children.Add(ToolButton("Stabilize shaky footage", () => _ = Enhance("stabilize", async m =>
            {
                var (e, err) = await MediaAnalyzer.StabilizeAsync(m.Path, OutFor(m, "stabilized"), (int)smooth.Value, _toolCts!.Token);
                return (e, "", err);
            }, "stabilized"),
            "Smooths out handheld shake (like Warp Stabilizer). Higher steadiness = calmer camera, slightly more zoom."));
        body.Children.Add(ToolButton("Smooth slow motion (60 fps)", () => _ = Enhance("smooth", m => MediaAnalyzer.InterpolateAsync(m.Path, OutFor(m, "smooth 60fps"), 60, _toolCts!.Token), "smooth 60fps"),
            "Creates in-between frames so slowed-down clips look fluid. Slow, but worth it."));
        body.Children.Add(ToolButton("Upscale to 1080p", () => _ = Enhance("upscale", m => MediaAnalyzer.UpscaleAsync(m.Path, OutFor(m, "1080p"), 1080, _toolCts!.Token), "1080p")));
        body.Children.Add(ToolButton("Upscale to 4K", () => _ = Enhance("upscale", m => MediaAnalyzer.UpscaleAsync(m.Path, OutFor(m, "4K"), 2160, _toolCts!.Token), "4K")));
    }

    private static string OutFor(MediaAsset m, string tag) => Path.Combine(GeneratedDir, $"{Path.GetFileNameWithoutExtension(m.Path)} ({tag}).mp4");

    private Task Enhance(string what, Func<MediaAsset, Task<(int Exit, string Out, string Err)>> run, string tag)
    {
        if (SelectedMedia("Select a video clip on the timeline first.", video: true) is not (Track _, Clip c, MediaAsset m)) return Task.CompletedTask;
        return RunJob(what switch { "smooth" => "Smooth slow motion", "stabilize" => "Stabilize", _ => "Upscale" }, async ct =>
        {
            JobProgress("Processing… this can take a while for long clips", null);
            var (exit, _, err) = await run(m);
            ct.ThrowIfCancellationRequested();
            var outPath = OutFor(m, tag);
            if (exit != 0 || !File.Exists(outPath)) return "FFmpeg couldn't process this clip.\n" + err.Split('\n').LastOrDefault(l => l.Trim().Length > 0);
            var items = await _library.ImportAsync(new[] { outPath });
            if (items.FirstOrDefault() is not { } it) return null;
            _session.Execute("Swap in enhanced clip", (_, s) =>
            {
                if (s.Find(c.Id) is not (Track, Clip cc)) return false;
                cc.MediaId = it.Asset.Id;
                return true;
            });
            return null;
        });
    }
}
