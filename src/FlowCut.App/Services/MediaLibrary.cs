using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices.WindowsRuntime;
using FlowCut.Core.Editing;
using FlowCut.Core.Model;
using FlowCut.Core.Rendering;
using FlowCut.Core.Time;
using FlowCut.Media;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media.Imaging;

namespace FlowCut.App.Services;

/// <summary>Bin item: a media asset plus its lazily loaded thumbnail and proxy status.</summary>
public sealed class MediaItem : INotifyPropertyChanged
{
    public MediaItem(MediaAsset asset) => Asset = asset;
    public MediaAsset Asset { get; }
    public Guid Id => Asset.Id;
    public string Name => Asset.Name;
    public string Badge => Asset.Kind == MediaKind.Image ? "IMG" : Timecode.Short(Asset.Duration);
    public string KindGlyph => Asset.Kind switch { MediaKind.Audio => "\uE8D6", MediaKind.Image => "\uEB9F", _ => "\uE714" };

    private WriteableBitmap? _thumb;
    public WriteableBitmap? Thumbnail { get => _thumb; set { _thumb = value; On(); On(nameof(HasThumbnail)); } }
    public bool HasThumbnail => _thumb != null;
    /// <summary>Raw thumbnail pixels, reused by the Win2D timeline.</summary>
    public BgraFrame? ThumbFrame { get; set; }

    private string _status = "";
    public string Status { get => _status; set { _status = value; On(); On(nameof(StatusVisibility)); } }
    public Microsoft.UI.Xaml.Visibility StatusVisibility =>
        string.IsNullOrEmpty(_status) ? Microsoft.UI.Xaml.Visibility.Collapsed : Microsoft.UI.Xaml.Visibility.Visible;

    public event PropertyChangedEventHandler? PropertyChanged;
    private void On([CallerMemberName] string? n = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
}

/// <summary>
/// Imports files (probe → add to project → thumbnail → proxy if heavy) and keeps the
/// bin's observable list in step with the project. Heavy work never runs on the UI thread.
/// </summary>
public sealed class MediaLibrary : IDisposable
{
    private readonly EditorSession _session;
    private readonly DispatcherQueue _ui;
    private readonly FfprobeMediaProbe _probe = new();
    private readonly ThumbnailService _thumbs = new();
    private readonly CancellationTokenSource _cts = new();

    public MediaLibrary(EditorSession session, DispatcherQueue ui)
    {
        _session = session;
        _ui = ui;
    }

    public ObservableCollection<MediaItem> Items { get; } = new();
    public event Action? ThumbnailsChanged;
    /// <summary>An asset's decode path changed (proxy ready): renderers need a fresh snapshot.</summary>
    public event Action? AssetsChanged;

    public MediaItem? Find(Guid id) => Items.FirstOrDefault(i => i.Id == id);

    /// <summary>Rebuilds the bin from the project (after open, new, or recovery).</summary>
    public void Reload()
    {
        Items.Clear();
        foreach (var m in _session.Project.Media)
        {
            var item = new MediaItem(m);
            if (!File.Exists(m.Path)) item.Status = "Missing";
            Items.Add(item);
            _ = LoadThumbAsync(item);
        }
    }

    public async Task<List<MediaItem>> ImportAsync(IEnumerable<string> paths)
    {
        var added = new List<MediaItem>();
        foreach (var path in paths)
        {
            var existing = Items.FirstOrDefault(i => string.Equals(i.Asset.Path, path, StringComparison.OrdinalIgnoreCase));
            if (existing != null) { added.Add(existing); continue; }
            MediaAsset asset;
            try { asset = await _probe.ProbeAsync(path, _cts.Token); }
            catch (Exception e)
            {
                AppLog.Write($"Import {path}: {e.Message}");
                Failed?.Invoke(Path.GetFileName(path), e.Message);
                continue;
            }
            _session.AddMedia(asset);
            var item = new MediaItem(asset);
            Items.Add(item);
            added.Add(item);
            _ = LoadThumbAsync(item);
            if (asset.NeedsProxy) _ = MakeProxyAsync(item);
        }
        return added;
    }

    public event Action<string, string>? Failed;

    public void Remove(MediaItem item)
    {
        if (_session.RemoveMedia(item.Id)) Items.Remove(item);
    }

    private async Task LoadThumbAsync(MediaItem item)
    {
        if (!item.Asset.HasVideo || !File.Exists(item.Asset.Path)) return;
        try
        {
            var f = await _thumbs.GetAsync(item.Asset, 192, 108, _cts.Token);
            if (f == null) return;
            // Copy: the reader may reuse its buffer.
            var copy = new BgraFrame(f.Width, f.Height, (byte[])f.Data.Clone());
            _ui.TryEnqueue(() =>
            {
                var wb = new WriteableBitmap(copy.Width, copy.Height);
                copy.Data.CopyTo(0, wb.PixelBuffer, 0, copy.Stride * copy.Height);
                wb.Invalidate();
                item.ThumbFrame = copy;
                item.Thumbnail = wb;
                ThumbnailsChanged?.Invoke();
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { AppLog.Write("Thumb: " + e.Message); }
    }

    /// <summary>Heavy footage (6K, 10-bit HEVC 4K, RAW) gets an edit-friendly proxy in the background.</summary>
    private async Task MakeProxyAsync(MediaItem item)
    {
        item.Status = "Proxy 0%";
        try
        {
            var progress = new Progress<double>(p => item.Status = $"Proxy {p:P0}");
            var path = await Task.Run(() => ProxyService.GenerateAsync(item.Asset, AppPaths.Proxies, progress, _cts.Token));
            _ui.TryEnqueue(() =>
            {
                // The project's asset and the item's asset are the same object.
                item.Asset.ProxyPath = path;
                item.Status = "Proxy ✓";
                AssetsChanged?.Invoke();
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { item.Status = "Proxy failed"; AppLog.Write("Proxy: " + e.Message); }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _thumbs.Dispose();
    }
}
