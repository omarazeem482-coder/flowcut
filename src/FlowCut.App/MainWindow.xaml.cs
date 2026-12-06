using System.Runtime.InteropServices.WindowsRuntime;
using FlowCut.App.Services;
using FlowCut.App.Views;
using FlowCut.Core.Editing;
using FlowCut.Core.Model;
using FlowCut.Core.Persistence;
using FlowCut.Core.Rendering;
using FlowCut.Core.Time;
using FlowCut.Media;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.Storage.Pickers;
using VirtualKey = Windows.System.VirtualKey;

namespace FlowCut.App;

public sealed partial class MainWindow : Window
{
    private static readonly string[] MediaExtensions =
    {
        ".mp4", ".mov", ".m4v", ".mkv", ".webm", ".avi", ".wmv", ".mts", ".m2ts", ".mxf", ".3gp",
        ".mp3", ".wav", ".m4a", ".aac", ".flac", ".ogg", ".opus", ".wma",
        ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp", ".tif", ".tiff", ".heic",
    };

    private readonly EditorSession _session = new();
    private readonly AppSettings _settings = AppSettings.Load();
    private readonly ShortcutService _shortcuts = new();
    private readonly RecoveryManager _recovery = new(AppPaths.Root);
    private readonly MediaLibrary _library;
    private readonly Win2DTextRasterizer _textRasterizer = new();
    private readonly PreviewPlayer _player;
    private readonly DispatcherQueueTimer _autosave;
    private readonly TaskCompletionSource _loaded = new();
    private WriteableBitmap? _previewBitmap;
    private bool _closeConfirmed, _syncingUi, _fromInspector;
    private int _playheadTicks;

    public MainWindow()
    {
        InitializeComponent();
        ApplyFfmpegDir(_settings.FfmpegDir);
        var dq = DispatcherQueue;
        _library = new MediaLibrary(_session, dq);
        _player = new PreviewPlayer(_session, dq, _textRasterizer) { Scale = _settings.PreviewScale };

        SetupWindowChrome();
        SetupAudioReactivity();

        MediaGrid.ItemsSource = _library.Items;
        _library.Items.CollectionChanged += (_, _) =>
        {
            BinEmpty.Visibility = _library.Items.Count == 0 && _leftTab == "media" ? Visibility.Visible : Visibility.Collapsed;
            MediaCount.Text = _library.Items.Count == 0 ? "Your media" : $"{_library.Items.Count} file{(_library.Items.Count == 1 ? "" : "s")}";
        };
        _library.Failed += (name, msg) => ShowMessage($"Couldn't import {name}", msg);
        _library.AssetsChanged += () => _player.RefreshSnapshot();

        Timeline.Attach(_session, _library);
        Graph.Attach(_session);
        Overlay.Attach(_session);
        Timeline.RamRanges = () => _player.RamRanges;
        Timeline.SaveTemplateRequested += async ids => await SaveTemplateAsync(ids);
        _player.RamChanged += () => DispatcherQueue.TryEnqueue(Timeline.Invalidate);
        Overlay.EmptyClick += () => _player.TogglePlay();
        Timeline.Snapping = _settings.Snapping;
        Timeline.FilesDropped += async (paths, t, track) => await ImportAndPlaceAsync(paths, t, track);

        _player.FrameReady += ShowFrame;
        _player.PlayingChanged += playing => PlayIcon.Glyph = playing ? "\uE769" : "\uE768";

        _session.Changed += OnSessionChanged;

        BinSplitter.Dragged += d => BinColumn.Width = new GridLength(Math.Clamp(BinColumn.ActualWidth + d, 200, 560));
        InspectorSplitter.Dragged += d => InspectorColumn.Width = new GridLength(Math.Clamp(InspectorColumn.ActualWidth - d, 240, 560));
        TimelineSplitter.Dragged += d => TimelineRow.Height = new GridLength(Math.Clamp(TimelineRow.ActualHeight - d, 170, Math.Max(200, Root.ActualHeight - 260)));

        foreach (var a in AspectPreset.All) AspectBox.Items.Add(new ComboBoxItem { Content = a.Id, Tag = a });
        PreviewScaleBox.SelectedIndex = _settings.PreviewScale >= 1 ? 0 : _settings.PreviewScale >= 0.5 ? 1 : 2;

        SetProMode(_settings.ProMode);
        ApplyTheme(_settings.Theme);
        PowerWatcher.Start();
        PowerWatcher.Changed += saving => dq.TryEnqueue(() => { UpdateRateText(); _player.RequestFrame(); });

        _autosave = dq.CreateTimer();
        _autosave.Interval = TimeSpan.FromSeconds(60);
        _autosave.Tick += (_, _) => { if (_session.IsDirty && _session.Sequence.Tracks.Any(t => t.Clips.Count > 0)) EmergencyAutosave(); };

        AppWindow.Closing += OnClosing;
        Closed += OnClosed;
        Root.Loaded += (_, _) => { UpdateCaptionInset(); _loaded.TrySetResult(); };

        RefreshAll();
        BuildRecentMenu();
    }

    // ================================================================== window chrome

    private void SetupWindowChrome()
    {
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(DragRegion);
        var tb = AppWindow.TitleBar;
        tb.PreferredHeightOption = TitleBarHeightOption.Tall;
        tb.ButtonBackgroundColor = Colors.Transparent;
        tb.ButtonInactiveBackgroundColor = Colors.Transparent;
        try { AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "FlowCut.ico")); } catch (Exception) { }

        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        if (area.Width < 1700 || area.Height < 1000)
            (AppWindow.Presenter as OverlappedPresenter)?.Maximize();
        else
            AppWindow.MoveAndResize(new RectInt32(area.X + (area.Width - 1600) / 2, area.Y + (area.Height - 1000) / 2, 1600, 1000));
    }

    private void UpdateCaptionInset()
    {
        double scale = Root.XamlRoot?.RasterizationScale ?? 1;
        CaptionSpace.Width = new GridLength(Math.Max(140, AppWindow.TitleBar.RightInset / scale));
    }

    private void ApplyTheme(string theme)
    {
        _settings.Theme = theme;
        Root.RequestedTheme = theme switch { "Light" => ElementTheme.Light, "Dark" => ElementTheme.Dark, _ => ElementTheme.Default };
        ThemeSystem.IsChecked = theme == "System"; ThemeLight.IsChecked = theme == "Light"; ThemeDark.IsChecked = theme == "Dark";
        Root.ActualThemeChanged -= OnActualThemeChanged;
        Root.ActualThemeChanged += OnActualThemeChanged;
        OnActualThemeChanged(Root, null);
    }

    private void OnActualThemeChanged(FrameworkElement sender, object? args)
    {
        bool dark = Root.ActualTheme == ElementTheme.Dark;
        var tb = AppWindow.TitleBar;
        tb.ButtonForegroundColor = dark ? Colors.White : Colors.Black;
        tb.ButtonHoverBackgroundColor = dark ? Windows.UI.Color.FromArgb(30, 255, 255, 255) : Windows.UI.Color.FromArgb(30, 0, 0, 0);
        Timeline.Invalidate();
    }

    private void SetProMode(bool pro)
    {
        if (_syncingUi) return;
        _syncingUi = true;
        _settings.ProMode = pro;
        ProModeSwitch.IsOn = pro;
        ProModeItem.IsChecked = pro;
        GpuPreviewItem.IsChecked = _settings.GpuPreview;
        GuidesItem.IsChecked = _settings.ShowGuides;
        Overlay.ShowGuides = _settings.ShowGuides;
        _player.Gpu.Enabled = _settings.GpuPreview;
        Timeline.ProMode = pro;
        HistoryTab.Visibility = pro ? Visibility.Visible : Visibility.Collapsed;
        GraphTab.Visibility = pro ? Visibility.Visible : Visibility.Collapsed;
        if (!pro && (RightTabs.SelectedItem == HistoryTab || RightTabs.SelectedItem == GraphTab)) RightTabs.SelectedItem = InspectorTab;
        if (_session != null) BuildInspector();
        _syncingUi = false;
        Timeline.Invalidate();
    }

    // ================================================================== start-up and shutdown

    public async Task StartupAsync(string? path)
    {
        await _loaded.Task;
        if (!FfmpegLocator.Available) await AskForFfmpegAsync();

        bool crashed = _recovery.BeginSession();
        var candidates = _recovery.FindRecoverable();
        if (candidates.Count > 0 && (crashed || path == null))
        {
            var c = candidates[0];
            var ok = await Confirm(crashed ? "FlowCut closed unexpectedly" : "Unsaved work found",
                $"Recover \"{c.ProjectName}\" from {c.SavedAtUtc.ToLocalTime():g}?", "Recover", "Discard");
            if (ok)
            {
                try
                {
                    var p = _recovery.Recover(c);
                    LoadProject(p, c.OriginalPath);
                    _session.MarkDirty(); // recovered work isn't in the project file yet
                }
                catch (Exception e) { ShowMessage("Recovery failed", e.Message); }
            }
            else foreach (var x in candidates) _recovery.Discard(x.ProjectId);
        }
        if (path != null) await OpenPathAsync(path);
        // Open on the home screen when there's nothing to edit yet.
        if (_session.FilePath == null && !_session.Sequence.Tracks.Any(t => t.Clips.Count > 0)) ShowHome();
        _autosave.Start();
    }

    public void EmergencyAutosave()
    {
        try { _recovery.WriteAutosave(_session.Project, _session.FilePath); }
        catch (Exception e) { AppLog.Write("Autosave: " + e.Message); }
    }

    private async void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_closeConfirmed || !_session.IsDirty) return;
        args.Cancel = true;
        var choice = await AskSaveAsync();
        if (choice == null) return;
        if (choice == true && !await SaveAsync(false)) return;
        if (choice == false) _recovery.Discard(_session.Project.Id);
        _closeConfirmed = true;
        Close();
    }

    private void OnClosed(object sender, WindowEventArgs args)
    {
        _autosave.Stop();
        _settings.Snapping = Timeline.Snapping;
        _settings.Save();
        _player.Dispose();
        _library.Dispose();
        if (!_session.IsDirty) _recovery.Discard(_session.Project.Id);
        _recovery.EndSession();
        Notifications.Shutdown();
    }

    // ================================================================== session → UI

    private void OnSessionChanged(object? sender, SessionChange c)
    {
        if ((c & SessionChange.Playhead) != 0)
        {
            TimecodeText.Text = Timecode.Format(_session.Playhead, _session.Sequence.Rate);
            if (!_player.IsPlaying || ++_playheadTicks % 4 == 0) RefreshAnimatedValues();
        }
        if ((c & (SessionChange.Structure | SessionChange.History | SessionChange.Media)) != 0) UpdateTitle();
        if ((c & (SessionChange.Structure | SessionChange.Canvas)) != 0)
        {
            DurationText.Text = Timecode.Format(_session.Sequence.Duration, _session.Sequence.Rate);
            SyncAspectBox();
        }
        if ((c & SessionChange.History) != 0) RefreshHistory();
        if ((c & SessionChange.Structure) != 0)
        {
            var comp = _session.ActiveCompId is Guid _ ? _session.Sequence : null;
            CompBar.IsOpen = comp != null;
            if (comp != null) { CompBar.Title = "Editing precomp"; CompBar.Message = comp.Name; }
        }
        // Rebuilding the Inspector is heavy: do it at once when the selection changes, but only after
        // edits settle when something else changed (dragging in the preview or timeline sends many edits a second).
        var selNow = _session.SelectedClipId;
        if ((c & SessionChange.Selection) != 0 && selNow != _inspectorFor) { _inspectorFor = selNow; _inspectorTimer?.Stop(); BuildInspector(); }
        else if (((c & SessionChange.Structure) != 0 && !_fromInspector) || (c & SessionChange.Selection) != 0) ScheduleInspector();
    }

    private Guid? _inspectorFor;
    private DispatcherQueueTimer? _inspectorTimer;

    private void ScheduleInspector()
    {
        if (_inspectorTimer == null)
        {
            _inspectorTimer = DispatcherQueue.CreateTimer();
            _inspectorTimer.Interval = TimeSpan.FromMilliseconds(180);
            _inspectorTimer.IsRepeating = false;
            _inspectorTimer.Tick += (_, _) => BuildInspector();
        }
        RefreshAnimatedValues(); // cheap: keep visible numbers live meanwhile
        _inspectorTimer.Stop();
        _inspectorTimer.Start();
    }

    private void RefreshAll()
    {
        UpdateTitle();
        TimecodeText.Text = Timecode.Format(_session.Playhead, _session.Sequence.Rate);
        DurationText.Text = Timecode.Format(_session.Sequence.Duration, _session.Sequence.Rate);
        SyncAspectBox();
        RefreshHistory();
        BuildInspector();
        BinEmpty.Visibility = _library.Items.Count == 0 && _leftTab == "media" ? Visibility.Visible : Visibility.Collapsed;
        Timeline.Invalidate();
        _player.RequestFrame();
    }

    private void UpdateTitle()
    {
        var name = _session.Project.Name + (_session.IsDirty ? " •" : "");
        TitleText.Text = name;
        Title = $"{name} — FlowCut";
    }

    private void SyncAspectBox()
    {
        _syncingUi = true;
        var seq = _session.Sequence;
        var match = AspectBox.Items.OfType<ComboBoxItem>().FirstOrDefault(i => i.Tag is AspectPreset a && a.Width == seq.Width && a.Height == seq.Height);
        AspectBox.SelectedItem = match;
        AspectBox.PlaceholderText = match == null ? $"{seq.Width}×{seq.Height}" : "";
        _syncingUi = false;
    }

    private void RefreshHistory()
    {
        var rows = new List<HistoryRow> { new(0, "Original") };
        rows.AddRange(_session.History.Entries.Select((e, i) => new HistoryRow(i + 1, $"{e.Label}   ·   {e.When:t}")));
        HistoryList.ItemsSource = rows;
        HistoryList.SelectedIndex = _session.History.Position;
    }

    private void UpdateRateText()
    {
        string r = _player.IsPlaying && Math.Abs(_player.Rate - 1) > 1e-6 ? $"{_player.Rate:0.#}×  " : "";
        RateText.Text = r + (PowerWatcher.SavingEnergy ? "Battery saver · ¼ preview" : "");
    }

    private void ShowFrame(BgraFrame f, Action release)
    {
        try
        {
            if (_previewBitmap == null || _previewBitmap.PixelWidth != f.Width || _previewBitmap.PixelHeight != f.Height)
            {
                _previewBitmap = new WriteableBitmap(f.Width, f.Height);
                PreviewImage.Source = _previewBitmap;
            }
            f.Data.CopyTo(0, _previewBitmap.PixelBuffer, 0, f.Stride * f.Height);
            _previewBitmap.Invalidate();
        }
        finally { release(); }
        UpdateRateText();
    }

    // ================================================================== projects

    private void LoadProject(Project p, string? path)
    {
        _player.Pause();
        _session.Load(p, path);
        _library.Reload();
        _player.RefreshSnapshot();
        RefreshAll();
        Timeline.ZoomToFit();
        if (path != null) { _settings.AddRecent(path); BuildRecentMenu(); }
    }

    private async Task OpenPathAsync(string path)
    {
        try { LoadProject(await ProjectSerializer.LoadAsync(path), path); }
        catch (Exception e) { ShowMessage("Couldn't open project", e.Message); }
    }

    private async Task<bool> SaveAsync(bool saveAs)
    {
        string? path = saveAs ? null : _session.FilePath;
        if (path == null)
        {
            var picker = new FileSavePicker { SuggestedFileName = _session.Project.Name, SuggestedStartLocation = PickerLocationId.VideosLibrary };
            picker.FileTypeChoices.Add("FlowCut project", new List<string> { ProjectSerializer.Extension });
            InitPicker(picker);
            var file = await picker.PickSaveFileAsync();
            if (file == null) return false;
            path = file.Path;
            _session.Project.Name = Path.GetFileNameWithoutExtension(path);
        }
        try
        {
            await ProjectSerializer.SaveAsync(_session.Project, path);
            _session.FilePath = path;
            _session.MarkSaved();
            _recovery.Discard(_session.Project.Id);
            _settings.AddRecent(path);
            BuildRecentMenu();
            UpdateTitle();
            return true;
        }
        catch (Exception e) { ShowMessage("Couldn't save", e.Message); return false; }
    }

    private void BuildRecentMenu()
    {
        RecentMenu.Items.Clear();
        foreach (var p in _settings.RecentProjects.Where(File.Exists))
        {
            var item = new MenuFlyoutItem { Text = Path.GetFileName(p), Tag = p };
            ToolTipService.SetToolTip(item, p);
            item.Click += async (s, _) => { if (await ConfirmDiscardAsync()) await OpenPathAsync((string)((MenuFlyoutItem)s).Tag); };
            RecentMenu.Items.Add(item);
        }
        RecentMenu.IsEnabled = RecentMenu.Items.Count > 0;
    }

    private async Task<bool> ConfirmDiscardAsync()
    {
        if (!_session.IsDirty) return true;
        var choice = await AskSaveAsync();
        if (choice == null) return false;
        if (choice == true) return await SaveAsync(false);
        _recovery.Discard(_session.Project.Id);
        return true;
    }

    private void InitPicker(object picker) =>
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));

    // ================================================================== media

    private async Task ImportDialogAsync()
    {
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.VideosLibrary, ViewMode = PickerViewMode.Thumbnail };
        foreach (var e in MediaExtensions) picker.FileTypeFilter.Add(e);
        InitPicker(picker);
        var files = await picker.PickMultipleFilesAsync();
        if (files == null || files.Count == 0) return;
        await ImportAndPlaceAsync(files.Select(f => f.Path).ToList(), null, null);
    }

    /// <summary>Imports files; if the timeline is empty (or a drop position is given) they go straight onto it.</summary>
    private async Task ImportAndPlaceAsync(IReadOnlyList<string> paths, long? at, Guid? track)
    {
        var flow = paths.FirstOrDefault(p => p.EndsWith(ProjectSerializer.Extension, StringComparison.OrdinalIgnoreCase));
        if (flow != null) { if (await ConfirmDiscardAsync()) await OpenPathAsync(flow); return; }
        var media = paths.Where(p => MediaExtensions.Contains(Path.GetExtension(p).ToLowerInvariant())).ToList();
        if (media.Count == 0) return;
        bool emptyTimeline = _session.Sequence.Duration == 0;
        var items = await _library.ImportAsync(media);
        if (items.Count == 0) return;
        if (emptyTimeline && items.FirstOrDefault(i => i.Asset.Kind == MediaKind.Video) is { } first)
        {
            // Match the canvas to the first video, like CapCut does.
            int w = first.Asset.Width, h = first.Asset.Height;
            if (w > 0 && h > 0)
            {
                var preset = AspectPreset.All.FirstOrDefault(a => Math.Abs(a.Width / (double)a.Height - w / (double)h) < 0.01);
                if (preset != null) _session.SetCanvas(preset.Width, preset.Height);
                if (first.Asset.FrameRate is FrameRate r && FrameRate.Standard.Contains(r)) _session.SetFrameRate(r);
            }
        }
        if (at != null || emptyTimeline)
        {
            long t = at ?? 0;
            foreach (var it in items)
            {
                var c = _session.AddToTimeline(it.Id, at == null ? null : t, track);
                if (c != null && at != null) t = c.End;
            }
            Timeline.ZoomToFit();
        }
    }

    // ================================================================== keyboard

    private void Root_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        bool Down(VirtualKey k) => InputKeyboardSource.GetKeyStateForCurrentThread(k).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        var chord = new KeyChord(e.Key, Down(VirtualKey.Control), Down(VirtualKey.Shift), Down(VirtualKey.Menu));
        var focused = FocusManager.GetFocusedElement(Root.XamlRoot);
        bool typing = focused is TextBox or PasswordBox or RichEditBox or AutoSuggestBox;
        if (typing && (!chord.Ctrl || e.Key is VirtualKey.Z or VirtualKey.Y or VirtualKey.A or VirtualKey.C or VirtualKey.V or VirtualKey.X)) return;
        var action = _shortcuts.ActionFor(chord);
        if (action == null) return;
        e.Handled = true;
        RunAction(action);
    }

    private void RunAction(string action)
    {
        var rate = _session.Sequence.Rate;
        switch (action)
        {
            case "PlayPause": _player.TogglePlay(); break;
            case "ShuttleReverse": _player.Shuttle(-1); break;
            case "ShuttleStop": _player.Shuttle(0); break;
            case "ShuttleForward": _player.Shuttle(1); break;
            case "FrameBack": _player.Pause(); _session.StepFrames(-1); break;
            case "FrameForward": _player.Pause(); _session.StepFrames(1); break;
            case "SecondBack": _player.Pause(); _session.StepFrames(-(int)Math.Round(rate.Value)); break;
            case "SecondForward": _player.Pause(); _session.StepFrames((int)Math.Round(rate.Value)); break;
            case "GoStart": _session.SetPlayhead(0); break;
            case "GoEnd": _session.SetPlayhead(_session.Sequence.Duration); break;
            case "ToolSelect": Timeline.SetTool(TimelineTool.Select); break;
            case "ToolBlade": Timeline.SetTool(TimelineTool.Blade); break;
            case "ToolSlip": Timeline.SetTool(TimelineTool.Slip); break;
            case "ToolSlide": Timeline.SetTool(TimelineTool.Slide); break;
            case "ToolRoll": Timeline.SetTool(TimelineTool.Roll); break;
            case "SplitAtPlayhead": case "SplitAlt": _session.SplitAtPlayhead(); break;
            case "Delete": _session.DeleteSelected(false); break;
            case "RippleDelete": _session.DeleteSelected(true); break;
            case "Undo": _session.Undo(); break;
            case "Redo": case "RedoAlt": _session.Redo(); break;
            case "Save": _ = SaveAsync(false); break;
            case "SaveAs": _ = SaveAsync(true); break;
            case "Open": Open_Click(this, new RoutedEventArgs()); break;
            case "New": New_Click(this, new RoutedEventArgs()); break;
            case "Import": _ = ImportDialogAsync(); break;
            case "Export": Export_Click(this, new RoutedEventArgs()); break;
            case "ToggleSnap": Timeline.Snapping = !Timeline.Snapping; break;
            case "ZoomIn": Timeline.ZoomBy(1.25); break;
            case "ZoomOut": Timeline.ZoomBy(0.8); break;
            case "ZoomFit": Timeline.ZoomToFit(); break;
            case "AddTransition": AddTransition_Click(this, new RoutedEventArgs()); break;
            case "CloseGap": _session.CloseGapAtPlayhead(); break;
            case "AddMarker": _session.AddMarker(); break;
            case "RamPreview": _ = RamPreviewAsync(); break;
            case "NextKeyframe": _session.JumpToKeyframe(1); break;
            case "PrevKeyframe": _session.JumpToKeyframe(-1); break;
            case "NextMarker": _session.JumpToMarker(1); break;
            case "PrevMarker": _session.JumpToMarker(-1); break;
        }
    }

    // ================================================================== XAML handlers

    private async void New_Click(object sender, RoutedEventArgs e)
    {
        if (!await ConfirmDiscardAsync()) return;
        LoadProject(new Project(), null);
    }

    private async void Open_Click(object sender, RoutedEventArgs e)
    {
        if (!await ConfirmDiscardAsync()) return;
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.VideosLibrary };
        picker.FileTypeFilter.Add(ProjectSerializer.Extension);
        InitPicker(picker);
        var file = await picker.PickSingleFileAsync();
        if (file != null) await OpenPathAsync(file.Path);
    }

    private async void Save_Click(object sender, RoutedEventArgs e) => await SaveAsync(false);
    private async void SaveAs_Click(object sender, RoutedEventArgs e) => await SaveAsync(true);
    private async void Import_Click(object sender, RoutedEventArgs e) => await ImportDialogAsync();
    private void Exit_Click(object sender, RoutedEventArgs e) => Close();
    private void Undo_Click(object sender, RoutedEventArgs e) => _session.Undo();
    private void Redo_Click(object sender, RoutedEventArgs e) => _session.Redo();
    private void Split_Click(object sender, RoutedEventArgs e) => _session.SplitAtPlayhead();
    private void Delete_Click(object sender, RoutedEventArgs e) => _session.DeleteSelected(false);
    private void RippleDelete_Click(object sender, RoutedEventArgs e) => _session.DeleteSelected(true);
    private void CloseGap_Click(object sender, RoutedEventArgs e) => _session.CloseGapAtPlayhead();
    private void ZoomFit_Click(object sender, RoutedEventArgs e) => Timeline.ZoomToFit();

    private void AddTransition_Click(object sender, RoutedEventArgs e)
    {
        // Selected clip, or else the main-track clip that starts nearest the playhead.
        var target = _session.Selected?.Clip;
        if (target == null && _session.Sequence.MainTrack is Track main)
            target = main.Clips.Where(c => c.Start > 0).OrderBy(c => Math.Abs(c.Start - _session.Playhead)).FirstOrDefault();
        if (target == null) { ShowMessage("Add a transition", "Select a clip that follows another clip, then try again."); return; }
        _session.SetTransition(target.Id, new Transition { Type = TransitionType.CrossDissolve });
        _session.Select(target.Id);
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        _player.Pause();
        if (!FfmpegLocator.Available) { await AskForFfmpegAsync(); if (!FfmpegLocator.Available) return; }
        await ExportDialog.ShowAsync(this, Root.XamlRoot, _session, _textRasterizer);
    }

    private void ProMode_Click(object sender, RoutedEventArgs e) => SetProMode(ProModeItem.IsChecked);
    private void CloseComp_Click(object sender, RoutedEventArgs e) => _session.CloseComp();
    private void RamPreview_Click(object sender, RoutedEventArgs e) => _ = RamPreviewAsync();

    /// <summary>Saves the frame at the playhead, full size, as a PNG.</summary>
    private async void Snapshot_Click(object sender, RoutedEventArgs e)
    {
        if (!FfmpegLocator.Available) { await AskForFfmpegAsync(); return; }
        var picker = new FileSavePicker { SuggestedFileName = $"{_session.Project.Name} {Timecode.Short(_session.Playhead).Replace(':', '.')}", SuggestedStartLocation = PickerLocationId.PicturesLibrary };
        picker.FileTypeChoices.Add("PNG picture", new List<string> { ".png" });
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        var file = await picker.PickSaveFileAsync();
        if (file == null) return;
        var snap = _session.Snapshot();
        long t = _session.Playhead;
        try
        {
            await Task.Run(async () =>
            {
                using var reader = new FfmpegFrameReader();
                var frame = new FrameRenderer(reader, new CpuCompositor(), _textRasterizer).Render(snap, t, snap.Sequence.Width, snap.Sequence.Height);
                await StillCutout.SavePngAsync(frame, file.Path);
            });
        }
        catch (Exception ex) { ShowMessage("Save frame", ex.Message); }
    }

    private static string TemplatesDir => Directory.CreateDirectory(Path.Combine(AppPaths.Root, "Templates")).FullName;

    private async Task SaveTemplateAsync(IReadOnlyList<Guid> ids)
    {
        var name = new TextBox { PlaceholderText = "e.g. My lower third", Text = _session.Sequence.Find(ids[0])?.Clip.Name ?? "" };
        var d = new ContentDialog
        {
            Title = "Save as template", Content = name, PrimaryButtonText = "Save", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme,
        };
        if (await d.ShowAsync() != ContentDialogResult.Primary || name.Text.Trim().Length == 0) return;
        var clean = string.Concat(name.Text.Trim().Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch));
        var t = _session.MakeTemplate(ids, name.Text.Trim());
        await File.WriteAllTextAsync(Path.Combine(TemplatesDir, clean + FlowCut.Core.Persistence.ClipTemplate.Extension), t.ToJson());
        ShowMessage("Template saved", $"\"{t.Name}\" is in Elements › My templates.");
    }

    private void GuidesToggle_Click(object sender, RoutedEventArgs e)
    {
        _settings.ShowGuides = GuidesItem.IsChecked;
        _settings.Save();
        Overlay.ShowGuides = _settings.ShowGuides;
    }

    private CancellationTokenSource? _ramCts;

    /// <summary>Renders from the playhead into memory (press again to stop), then plays from where it started.</summary>
    private async Task RamPreviewAsync()
    {
        if (_ramCts != null) { _ramCts.Cancel(); return; }
        _player.Pause();
        long from = _session.Playhead >= _session.Sequence.Duration - _session.Sequence.Rate.FrameDuration ? 0 : _session.Playhead;
        _ramCts = new CancellationTokenSource();
        try
        {
            var progress = new Progress<double>(f => RamText.Text = $"{f:P0}");
            long end = await _player.BuildRamPreviewAsync(from, _session.Sequence.Duration, progress, _ramCts.Token);
            if (!_ramCts.IsCancellationRequested && end > from) { _session.SetPlayhead(from); _player.Play(); }
        }
        catch (Exception ex) { AppLog.Write("RAM preview: " + ex.Message); }
        finally { _ramCts?.Dispose(); _ramCts = null; RamText.Text = "RAM"; }
    }
    private void GpuPreview_Click(object sender, RoutedEventArgs e)
    {
        _settings.GpuPreview = GpuPreviewItem.IsChecked;
        _settings.Save();
        _player.Gpu.Enabled = _settings.GpuPreview;
        _player.RequestFrame();
    }
    private void ProModeSwitch_Toggled(object sender, RoutedEventArgs e) => SetProMode(ProModeSwitch.IsOn);
    private void Theme_Click(object sender, RoutedEventArgs e) => ApplyTheme((string)((FrameworkElement)sender).Tag);

    private void Shortcuts_Click(object sender, RoutedEventArgs e) =>
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(AppPaths.ShortcutsFile) { UseShellExecute = true });

    private async void LogFolder_Click(object sender, RoutedEventArgs e) =>
        await Windows.System.Launcher.LaunchFolderPathAsync(AppPaths.Root);

    private void ShortcutHelp_Click(object sender, RoutedEventArgs e)
    {
        var lines = ShortcutService.Defaults.Keys.Select(a => $"{_shortcuts.ChordFor(a),-18} {a}");
        ShowMessage("Keyboard shortcuts", string.Join("\n", lines) + "\n\nEdit them in View → Edit keyboard shortcuts, then restart FlowCut.");
    }

    private void Play_Click(object sender, RoutedEventArgs e) => _player.TogglePlay();
    private void GoStart_Click(object sender, RoutedEventArgs e) => _session.SetPlayhead(0);
    private void GoEnd_Click(object sender, RoutedEventArgs e) => _session.SetPlayhead(_session.Sequence.Duration);
    private void FrameBack_Click(object sender, RoutedEventArgs e) { _player.Pause(); _session.StepFrames(-1); }
    private void FrameForward_Click(object sender, RoutedEventArgs e) { _player.Pause(); _session.StepFrames(1); }

    private void PreviewScale_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (PreviewScaleBox.SelectedItem is ComboBoxItem { Tag: string s } && double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v))
        {
            _player.Scale = v;
            _settings.PreviewScale = v;
            _player.RequestFrame();
        }
    }

    private void Aspect_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingUi) return;
        if (AspectBox.SelectedItem is ComboBoxItem { Tag: AspectPreset a }) _session.SetCanvas(a.Width, a.Height);
    }

    private void RightTabs_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        bool history = sender.SelectedItem == HistoryTab, graph = sender.SelectedItem == GraphTab;
        HistoryList.Visibility = history ? Visibility.Visible : Visibility.Collapsed;
        Graph.Visibility = graph ? Visibility.Visible : Visibility.Collapsed;
        InspectorScroll.Visibility = history || graph ? Visibility.Collapsed : Visibility.Visible;
    }

    private void HistoryList_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is HistoryRow row && row.Index != _session.History.Position) _session.JumpTo(row.Index);
    }

    private void MediaGrid_DragItemsStarting(object sender, DragItemsStartingEventArgs e)
    {
        if (e.Items.FirstOrDefault() is MediaItem m)
        {
            e.Data.SetText(TimelineView.MediaDragPrefix + m.Id);
            e.Data.RequestedOperation = DataPackageOperation.Copy;
        }
    }

    private void MediaGrid_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is MediaItem m) _session.AddToTimeline(m.Id);
    }

    /// <summary>Right-click menu for bin items (built in code: Window templates can't wire item event handlers).</summary>
    private void MediaGrid_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is not MediaItem m) return;
        var menu = new MenuFlyout();
        var add = new MenuFlyoutItem { Text = "Add to timeline" };
        add.Click += (_, _) => _session.AddToTimeline(m.Id);
        var remove = new MenuFlyoutItem { Text = "Remove from project" };
        remove.Click += (_, _) =>
        {
            if (!_session.RemoveMedia(m.Id)) ShowMessage("File is in use", "Delete its clips from the timeline first.");
            else _library.Items.Remove(m);
        };
        menu.Items.Add(add);
        menu.Items.Add(remove);
        menu.ShowAt((FrameworkElement)e.OriginalSource, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions { Position = e.GetPosition((FrameworkElement)e.OriginalSource) });
        e.Handled = true;
    }

    private void Root_DragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems)) { e.AcceptedOperation = DataPackageOperation.Copy; e.DragUIOverride.Caption = "Import"; }
    }

    private async void Root_Drop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var items = await e.DataView.GetStorageItemsAsync();
        await ImportAndPlaceAsync(items.Select(i => i.Path).Where(p => !string.IsNullOrEmpty(p)).ToList(), null, null);
    }

    // ================================================================== dialogs

    internal void ShowMessage(string title, string body)
    {
        if (Root.XamlRoot == null) return;
        var text = new TextBlock { Text = body, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
        if (body.Contains('\n')) text.FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Cascadia Mono, Consolas");
        var d = new ContentDialog
        {
            Title = title, CloseButtonText = "OK", XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme,
            Content = new ScrollViewer { Content = text, MaxHeight = 420 },
        };
        _ = d.ShowAsync();
    }

    private async Task<bool> Confirm(string title, string body, string yes, string no)
    {
        var d = new ContentDialog
        {
            Title = title, Content = body, PrimaryButtonText = yes, CloseButtonText = no, DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme,
        };
        return await d.ShowAsync() == ContentDialogResult.Primary;
    }

    /// <summary>true = save, false = don't save, null = cancel.</summary>
    private async Task<bool?> AskSaveAsync()
    {
        var d = new ContentDialog
        {
            Title = "Save changes?", Content = $"Do you want to save changes to \"{_session.Project.Name}\"?",
            PrimaryButtonText = "Save", SecondaryButtonText = "Don't save", CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary, XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme,
        };
        return await d.ShowAsync() switch { ContentDialogResult.Primary => true, ContentDialogResult.Secondary => false, _ => null };
    }

    private async Task AskForFfmpegAsync()
    {
        var ok = await Confirm("FFmpeg is needed",
            "FlowCut uses FFmpeg to read and export video. Run scripts\\get-ffmpeg.ps1 from the FlowCut source folder, " +
            "or choose a folder that contains ffmpeg.exe and ffprobe.exe.", "Choose folder…", "Later");
        if (!ok) return;
        var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
        picker.FileTypeFilter.Add("*");
        InitPicker(picker);
        var folder = await picker.PickSingleFolderAsync();
        if (folder == null) return;
        ApplyFfmpegDir(folder.Path);
        if (FfmpegLocator.Available) { _settings.FfmpegDir = folder.Path; _settings.Save(); _player.RequestFrame(); }
        else ShowMessage("FFmpeg not found", $"No ffmpeg.exe and ffprobe.exe in {folder.Path}.");
    }

    private static void ApplyFfmpegDir(string? dir)
    {
        if (string.IsNullOrEmpty(dir)) return;
        Environment.SetEnvironmentVariable("FLOWCUT_FFMPEG_DIR", dir);
        FfmpegLocator.Reset();
    }
}

/// <summary>One line in the history panel.</summary>
public sealed record HistoryRow(int Index, string Label)
{
    public override string ToString() => Label;
}
