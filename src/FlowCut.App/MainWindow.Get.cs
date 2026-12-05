using FlowCut.App.Services;
using FlowCut.App.Views;
using FlowCut.Core.Analysis;
using FlowCut.Core.Media;
using FlowCut.Core.Model;
using FlowCut.Core.Time;
using FlowCut.Media;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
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
    private readonly Dictionary<Guid, List<Word>> _transcripts = new();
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
        BuildDownloader(p);
        BuildCaptionTools(p);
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

    private void BuildDownloader(StackPanel p)
    {
        var body = Body(Group(p, "Download from a link", "Video up to 4K, or audio as MP3/M4A. Goes straight into your media bin.", open: true));
        body.Children.Add(new InfoBar
        {
            IsOpen = true, IsClosable = false, Severity = InfoBarSeverity.Warning, Title = "Your responsibility",
            Message = VideoDownloader.RightsNotice,
        });
        var url = new TextBox { PlaceholderText = "Paste a link", Text = _remoteUrl ?? "" };
        body.Children.Add(url);
        var info = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Opacity = 0.85 };
        var quality = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, Visibility = Visibility.Collapsed };
        var consent = new CheckBox { Content = "I own this content or have permission to use it", Visibility = Visibility.Collapsed };
        var get = new Button { Content = "Download", Style = (Style)Application.Current.Resources["AccentButtonStyle"], HorizontalAlignment = HorizontalAlignment.Stretch, IsEnabled = false, Visibility = Visibility.Collapsed };
        consent.Checked += (_, _) => get.IsEnabled = true;
        consent.Unchecked += (_, _) => get.IsEnabled = false;

        void ShowOptions()
        {
            if (_remote == null) return;
            var r = _remote;
            info.Text = $"{r.Title}{(r.Uploader is { Length: > 0 } u ? " · " + u : "")}{(r.Duration > 0 ? " · " + TimeSpan.FromSeconds(r.Duration).ToString(r.Duration >= 3600 ? @"h\:mm\:ss" : @"m\:ss") : "")}";
            quality.Items.Clear();
            var opts = new List<DownloadOption> { new(DownloadKind.Video) };
            foreach (var h in new[] { 2160, 1440, 1080, 720, 480 })
                if (r.Heights.Any(x => x >= h) && r.Heights.Max() > h || r.Heights.Contains(h)) opts.Add(new DownloadOption(DownloadKind.Video, h));
            opts.Add(new DownloadOption(DownloadKind.AudioMp3));
            opts.Add(new DownloadOption(DownloadKind.AudioM4a));
            foreach (var o in opts.DistinctBy(o => o.Label)) quality.Items.Add(new ComboBoxItem { Content = o.Label, Tag = o });
            quality.SelectedIndex = 0;
            quality.Visibility = consent.Visibility = get.Visibility = Visibility.Visible;
        }

        var check = ToolButton("Check link", () => _ = RunJob("Reading link", async ct =>
        {
            var u = url.Text.Trim();
            if (!Uri.TryCreate(u, UriKind.Absolute, out var uri) || (uri.Scheme != "https" && uri.Scheme != "http"))
                return "That doesn't look like a web link. Copy the address from your browser and paste it here.";
            JobProgress("Getting the downloader ready (first time only)…", null);
            await ToolLocator.EnsureYtDlpAsync(new Progress<double>(f => JobProgress("Getting the downloader ready…", f)), ct);
            JobProgress("Reading link…", null);
            _remote = await Downloader.ProbeAsync(u, ct);
            _remoteUrl = u;
            ShowOptions();
            return null;
        }, needsFfmpeg: false));
        body.Children.Add(check);
        body.Children.Add(info);
        body.Children.Add(quality);
        body.Children.Add(consent);
        body.Children.Add(get);
        if (_remote != null && _remoteUrl == url.Text) ShowOptions();

        get.Click += (_, _) => _ = RunJob("Download", async ct =>
        {
            if (quality.SelectedItem is not ComboBoxItem { Tag: DownloadOption opt } || _remoteUrl == null) return null;
            var file = await Downloader.DownloadAsync(_remoteUrl, opt, DownloadsDir,
                new Progress<DownloadProgress>(pr => JobProgress(pr.Stage == "Processing" ? "Finishing…" : $"Downloading {pr.Fraction:P0}  {pr.Speed}  ETA {pr.Eta}", pr.Stage == "Processing" ? null : pr.Fraction)), ct);
            await _library.ImportAsync(new[] { file });
            consent.IsChecked = false;
            return $"Saved to {file}\nIt's in your media bin now.";
        });

        body.Children.Add(ToolButton("Update downloader", () => _ = RunJob("Update downloader", async ct => await Downloader.UpdateAsync(ct), needsFfmpeg: false),
            "Sites change often. If a link stops working, update first."));
    }

    // ---------------------------------------------------------------- captions

    private ComboBox? _modelBox, _langBox;

    private void BuildCaptionTools(StackPanel p)
    {
        var body = Body(Group(p, "Auto captions", "Speech to text on your PC (whisper.cpp). Nothing is uploaded."));
        _modelBox = Ui.Combo(ToolLocator.WhisperModels.Select(m => (m.File, $"{m.Name} · {m.SizeMb} MB")), _settings.WhisperModel ?? "ggml-base.bin");
        _modelBox.SelectionChanged += (_, _) => { _settings.WhisperModel = Ui.Selected<string>(_modelBox); _settings.Save(); };
        _langBox = Ui.Combo(new[] { ("auto", "Detect language"), ("en", "English"), ("es", "Spanish"), ("fr", "French"), ("de", "German"), ("ar", "Arabic"), ("hi", "Hindi"), ("pt", "Portuguese"), ("ja", "Japanese") }, "auto");
        body.Children.Add(Ui.Row("Model", _modelBox));
        body.Children.Add(Ui.Row("Language", _langBox));
        var style = Ui.Combo(new[] { ("clean", "Clean white"), ("bold", "Bold yellow"), ("boxed", "Boxed"), ("pop", "Word pop") }, "clean");
        body.Children.Add(Ui.Row("Style", style));
        body.Children.Add(ToolButton("Generate captions for selected clip", () => _ = GenerateCaptions(Ui.Selected<string>(style) ?? "clean")));
        body.Children.Add(ToolButton("Remove filler words (um, uh…)", () => _ = RemoveFillers()));
        body.Children.Add(ToolButton("Save captions as .srt", () => _ = SaveSrt()));
        body.Children.Add(Note("First use downloads the speech engine (~5 MB) and the model you pick. On ARM64 PCs, install whisper-cli yourself and put it on PATH."));
    }

    private async Task<List<Word>?> TranscriptFor(Clip c, MediaAsset m, CancellationToken ct)
    {
        if (_transcripts.TryGetValue(c.Id, out var cached)) return cached;
        var lang = Ui.Selected<string>(_langBox!) ?? "auto";
        var words = await new Transcriber().TranscribeAsync(m.Path, Sec(c.SourceIn), Sec(c.SourceLength), Ui.Selected<string>(_modelBox!) ?? "ggml-base.bin", lang,
            new Progress<(string Stage, double Fraction)>(x => JobProgress(x.Stage + "…", x.Fraction)), ct);
        _transcripts[c.Id] = words;
        return words;
    }

    /// <summary>Source seconds → timeline time for a constant-speed, forward clip.</summary>
    private static long ToTimeline(Clip c, double sourceSeconds) => c.Start + (long)((Flicks.FromSeconds(sourceSeconds) - c.SourceIn) / Math.Max(0.01, c.Speed));

    private Task GenerateCaptions(string style)
    {
        if (SelectedMedia("Select a clip with speech on the timeline first.", audio: true) is not (Track _, Clip c, MediaAsset m)) return Task.CompletedTask;
        if (c.Reverse || c.Keyframes.ContainsKey(Prop.Speed)) { ShowMessage("Auto captions", "Captions need a clip playing forward at a steady speed."); return Task.CompletedTask; }
        return RunJob("Auto captions", async ct =>
        {
            var words = await TranscriptFor(c, m, ct);
            if (words == null || words.Count == 0) return "No speech was found in this clip.";
            var caps = Captions.Chunk(words, maxChars: style == "pop" ? 12 : 32)
                .Select(x => (x.Text, ToTimeline(c, x.Start), ToTimeline(c, x.End + 0.15))).ToList();
            double h = _session.Sequence.Height;
            int n = _session.AddCaptions(caps, k =>
            {
                var t = k.Text!;
                t.Size = Math.Round(h * (style == "pop" ? 0.075 : 0.055));
                t.Shadow = true;
                k.Y = Math.Round(h * 0.33);
                switch (style)
                {
                    case "bold": t.Color = "#FFE14D"; t.OutlineWidth = 6; t.OutlineColor = "#000000"; break;
                    case "boxed": t.Background = "#B0000000"; t.Bold = false; t.Shadow = false; break;
                    case "pop":
                        t.OutlineWidth = 5; k.Y = Math.Round(h * 0.2);
                        Animation.SetKey(k, Prop.Scale, 0, 0.6, 0).Easing = EasingKind.Overshoot;
                        Animation.SetKey(k, Prop.Scale, Flicks.FromSeconds(0.15), 1, 0);
                        break;
                }
            });
            return n == 0 ? "No captions were added." : null;
        });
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
            _transcripts.Remove(c.Id);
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
            _transcripts.Remove(c.Id);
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

    private Task BeatCuts(int every)
    {
        if (SelectedMedia("Select the music clip on the timeline first.", audio: true) is not (Track _, Clip c, MediaAsset m)) return Task.CompletedTask;
        return RunJob("Beat sync", async ct =>
        {
            var env = await MediaAnalyzer.EnvelopeAsync(m.Path, Sec(c.SourceIn), Sec(c.SourceLength), 100, ct);
            var (beats, bpm) = BeatDetector.Detect(env, 100);
            if (beats.Count < 2) return "Couldn't find a clear beat in this music.";
            var times = beats.Where((_, i) => i % Math.Max(1, every) == 0).Select(b => c.Start + (long)(Flicks.FromSeconds(b) / Math.Max(0.01, c.Speed))).ToList();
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
                var a = cc.Clone(); a.Id = Guid.NewGuid(); a.MediaId = it.Asset.Id; a.Keyframes.Clear(); a.Effects.Clear(); a.Masks.Clear();
                var track = ed.FindOrCreateFreeTrack(TrackKind.Audio, a.Start, a.End, skipMain: true);
                cc.Volume = 0;
                return ed.Insert(track, a, ripple: false);
            });
            return "Added the cleaned voice on an audio track and muted the original clip's sound.";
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
        body.Children.Add(ToolButton("Smooth slow motion (60 fps)", () => _ = Enhance("smooth", m => MediaAnalyzer.InterpolateAsync(m.Path, OutFor(m, "smooth 60fps"), 60, _toolCts!.Token), "smooth 60fps"),
            "Creates in-between frames so slowed-down clips look fluid. Slow, but worth it."));
        body.Children.Add(ToolButton("Upscale to 1080p", () => _ = Enhance("upscale", m => MediaAnalyzer.UpscaleAsync(m.Path, OutFor(m, "1080p"), 1080, _toolCts!.Token), "1080p")));
        body.Children.Add(ToolButton("Upscale to 4K", () => _ = Enhance("upscale", m => MediaAnalyzer.UpscaleAsync(m.Path, OutFor(m, "4K"), 2160, _toolCts!.Token), "4K")));
    }

    private static string OutFor(MediaAsset m, string tag) => Path.Combine(GeneratedDir, $"{Path.GetFileNameWithoutExtension(m.Path)} ({tag}).mp4");

    private Task Enhance(string what, Func<MediaAsset, Task<(int Exit, string Out, string Err)>> run, string tag)
    {
        if (SelectedMedia("Select a video clip on the timeline first.", video: true) is not (Track _, Clip c, MediaAsset m)) return Task.CompletedTask;
        return RunJob(what == "smooth" ? "Smooth slow motion" : "Upscale", async ct =>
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
