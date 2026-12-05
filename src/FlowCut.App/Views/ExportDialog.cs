using FlowCut.App.Services;
using FlowCut.Core.Editing;
using FlowCut.Core.Export;
using FlowCut.Core.Rendering;
using FlowCut.Core.Time;
using FlowCut.Media;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;

namespace FlowCut.App.Views;

/// <summary>Export settings, progress and result dialogs.</summary>
public static class ExportDialog
{
    public static async Task ShowAsync(Window window, XamlRoot root, EditorSession session, ITextRasterizer? text = null)
    {
        var seq = session.Root;
        if (seq.Duration <= 0) { await Simple(root, "Nothing to export", "Add some clips to the timeline first."); return; }

        IReadOnlyList<EncoderInfo> encoders;
        try { encoders = await HardwareEncoderDetector.DetectAsync(); }
        catch (Exception e) { await Simple(root, "FFmpeg problem", e.Message); return; }

        var videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        var safeName = string.Concat(session.Project.Name.Where(ch => !Path.GetInvalidFileNameChars().Contains(ch))).Trim();
        if (safeName.Length == 0) safeName = "FlowCut export";

        // ---- form
        var presetItems = ExportPresets.All.Select(p => ((ExportPreset?)p, p.Name)).ToList();
        presetItems.Add((null, "Custom"));
        var defaultPreset = ExportPresets.All.FirstOrDefault(p => Math.Abs(p.Aspect - seq.Width / (double)seq.Height) < 0.01 && p.Codec == VideoCodec.H264 && p.Height <= 1920)
                            ?? ExportPresets.Find("yt1080")!;
        var presetBox = Ui.Combo(presetItems, defaultPreset);
        var wBox = Ui.Number(seq.Width, 16, 8192, 2);
        var hBox = Ui.Number(seq.Height, 16, 8192, 2);
        var fpsBox = Ui.Combo(FrameRate.Standard.Select(r => (r, r + " fps")), seq.Rate);
        var codecBox = Ui.Combo(Enum.GetValues<VideoCodec>().Select(c => (c, CodecInfo.Label(c))), VideoCodec.H264);
        var mbps = Ui.Number(12, 0.5, 400, 1, 1);
        var encBox = Ui.Combo(new[] { (EncoderPreference.Auto, "Automatic (GPU if available)"), (EncoderPreference.Hardware, "GPU"), (EncoderPreference.Software, "CPU (software)") }, EncoderPreference.Auto);
        var willUse = new TextBlock { FontSize = 12, Opacity = 0.75, TextWrapping = TextWrapping.Wrap };
        var pathBox = new TextBox { Text = "" };
        var browse = new Button { Content = "Browse…" };
        var warn = new InfoBar { Severity = InfoBarSeverity.Warning, IsClosable = false, IsOpen = false };

        string Ext() => CodecInfo.Extension(Ui.Selected<VideoCodec>(codecBox));
        string UniquePath(string dir, string name)
        {
            var p = Path.Combine(dir, name + Ext());
            for (int i = 2; File.Exists(p); i++) p = Path.Combine(dir, $"{name} ({i}){Ext()}");
            return p;
        }
        pathBox.Text = UniquePath(videos, safeName);

        void UpdateEncoderText()
        {
            var pick = HardwareEncoderDetector.Pick(encoders, Ui.Selected<VideoCodec>(codecBox), Ui.Selected<EncoderPreference>(encBox));
            willUse.Text = pick == null ? "This FFmpeg build has no encoder for that codec." : $"Will use {pick.Label} ({pick.Name})";
            var codec = Ui.Selected<VideoCodec>(codecBox);
            mbps.IsEnabled = codec is VideoCodec.H264 or VideoCodec.HEVC or VideoCodec.AV1 or VideoCodec.WebmVp9Alpha;
            if (CodecInfo.HasAlpha(codec)) willUse.Text += " · transparent background";
            if (!CodecInfo.HasAudio(codec)) willUse.Text += " · no audio";
            pathBox.Text = Path.ChangeExtension(pathBox.Text, Ext());
        }
        void ApplyPreset()
        {
            if (Ui.Selected<ExportPreset?>(presetBox) is not ExportPreset p) { warn.IsOpen = false; return; }
            var s = ExportSettings.FromPreset(p, seq, pathBox.Text);
            wBox.Value = s.Width; hBox.Value = s.Height;
            codecBox.SelectedItem = codecBox.Items.OfType<ComboBoxItem>().First(i => (VideoCodec)i.Tag == s.Codec);
            if (s.VideoMbps > 0) mbps.Value = s.VideoMbps;
            warn.Message = s.Warning ?? "";
            warn.IsOpen = s.Warning != null;
            UpdateEncoderText();
        }
        presetBox.SelectionChanged += (_, _) => ApplyPreset();
        codecBox.SelectionChanged += (_, _) => UpdateEncoderText();
        encBox.SelectionChanged += (_, _) => UpdateEncoderText();
        browse.Click += async (_, _) =>
        {
            var picker = new FileSavePicker { SuggestedFileName = Path.GetFileNameWithoutExtension(pathBox.Text), SuggestedStartLocation = PickerLocationId.VideosLibrary };
            picker.FileTypeChoices.Add(CodecInfo.Label(Ui.Selected<VideoCodec>(codecBox)), new List<string> { Ext() });
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(window));
            var f = await picker.PickSaveFileAsync();
            if (f != null) pathBox.Text = f.Path;
        };
        ApplyPreset();

        var pathRow = new Grid { ColumnSpacing = 6 };
        pathRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        pathRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        pathRow.Children.Add(pathBox);
        Grid.SetColumn(browse, 1);
        pathRow.Children.Add(browse);

        var form = new StackPanel { Spacing = 2, MinWidth = 460 };
        form.Children.Add(Ui.Row("Preset", presetBox));
        form.Children.Add(warn);
        form.Children.Add(Ui.Row("Width", wBox));
        form.Children.Add(Ui.Row("Height", hBox));
        form.Children.Add(Ui.Row("Frame rate", fpsBox));
        form.Children.Add(Ui.Row("Codec", codecBox));
        form.Children.Add(Ui.Row("Bitrate (Mbps)", mbps));
        form.Children.Add(Ui.Row("Encoder", encBox));
        form.Children.Add(willUse);
        form.Children.Add(Ui.Row("Save to", pathRow));

        var dlg = new ContentDialog
        {
            Title = "Export video", Content = new ScrollViewer { Content = form }, PrimaryButtonText = "Export", CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary, XamlRoot = root, RequestedTheme = (root.Content as FrameworkElement)?.ActualTheme ?? ElementTheme.Default,
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        var settings = new ExportSettings
        {
            Width = (int)wBox.Value / 2 * 2, Height = (int)hBox.Value / 2 * 2, Rate = Ui.Selected<FrameRate>(fpsBox),
            Codec = Ui.Selected<VideoCodec>(codecBox), VideoMbps = mbps.Value, AudioKbps = Ui.Selected<ExportPreset?>(presetBox)?.AudioKbps ?? 320,
            Encoder = Ui.Selected<EncoderPreference>(encBox), OutputPath = pathBox.Text.Trim(),
        };
        if (string.IsNullOrEmpty(settings.OutputPath) || !Path.IsPathFullyQualified(settings.OutputPath))
        { await Simple(root, "Choose where to save", "Enter a full file path or press Browse."); return; }
        await RunAsync(root, session, settings, encoders, text);
    }

    private static async Task RunAsync(XamlRoot root, EditorSession session, ExportSettings settings, IReadOnlyList<EncoderInfo> encoders, ITextRasterizer? text)
    {
        var pick = HardwareEncoderDetector.Pick(encoders, settings.Codec, settings.Encoder);
        if (pick == null) { await Simple(root, "Can't export", "No encoder is available for that codec."); return; }

        var bar = new ProgressBar { Minimum = 0, Maximum = 1, Value = 0, Margin = new Thickness(0, 8, 0, 8) };
        var status = new TextBlock { Text = "Starting…", TextWrapping = TextWrapping.Wrap };
        var info = new TextBlock { Text = $"{settings.Width}×{settings.Height} · {settings.Rate} fps · {pick.Label}", FontSize = 12, Opacity = 0.7 };
        var panel = new StackPanel { MinWidth = 420 };
        panel.Children.Add(info); panel.Children.Add(bar); panel.Children.Add(status);
        using var cts = new CancellationTokenSource();
        var dlg = new ContentDialog { Title = "Exporting…", Content = panel, CloseButtonText = "Cancel", XamlRoot = root };
        bool finished = false;
        dlg.Closing += (_, e) => { if (!finished) cts.Cancel(); };

        var snap = session.Snapshot(root: true);
        var progress = new Progress<ExportProgress>(p =>
        {
            bar.Value = p.Fraction;
            status.Text = p.Stage == "Finishing" ? "Finishing file…" : p.Stage == "Preparing audio" ? "Preparing sound for speed ramps…" :
                $"Frame {p.Frame:N0} of {p.TotalFrames:N0}  ·  {p.FramesPerSecond / settings.Rate.Value:0.0}× real time  ·  {Timecode.Short(Flicks.FromSeconds(p.Remaining.TotalSeconds))} left";
        });
        var started = DateTime.Now;
        var job = Task.Run(async () =>
        {
            using var reader = new FfmpegFrameReader();
            using var sink = new FfmpegEncoderSink(pick.Name);
            using var audio = new FfmpegAudioReader();
            await ExportJob.RunAsync(snap, settings, reader, new CpuCompositor(), sink, progress, cts.Token, text, audio);
        });
        _ = dlg.ShowAsync();
        Exception? error = null;
        try { await job; }
        catch (OperationCanceledException) { }
        catch (Exception e) { error = e; AppLog.Write("Export: " + e); }
        finished = true;
        dlg.Hide();

        if (cts.IsCancellationRequested && error == null) return;
        if (error != null)
        {
            Notifications.Show("Export failed", Path.GetFileName(settings.OutputPath));
            await Simple(root, "Export failed", error.Message);
            return;
        }
        var took = DateTime.Now - started;
        Notifications.Show("Export finished", $"{Path.GetFileName(settings.OutputPath)} · {took:m\\:ss}");
        var done = new ContentDialog
        {
            Title = "Export finished",
            Content = new TextBlock { Text = $"Saved {Path.GetFileName(settings.OutputPath)} in {took:m\\:ss}.\n{settings.OutputPath}", TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true },
            PrimaryButtonText = "Show in folder", SecondaryButtonText = "Play", CloseButtonText = "Close", XamlRoot = root,
        };
        var r = await done.ShowAsync();
        if (r == ContentDialogResult.Primary)
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"/select,\"{settings.OutputPath}\"") { UseShellExecute = true });
        else if (r == ContentDialogResult.Secondary)
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(settings.OutputPath) { UseShellExecute = true });
    }

    private static Task Simple(XamlRoot root, string title, string body) =>
        new ContentDialog { Title = title, Content = body, CloseButtonText = "OK", XamlRoot = root }.ShowAsync().AsTask();
}
