using System.Text.Json;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;
using Windows.System;
using Windows.System.Power;

namespace FlowCut.App.Services;

/// <summary>%LOCALAPPDATA%\FlowCut and its sub-folders.</summary>
public static class AppPaths
{
    public static string Root { get; } = Directory.CreateDirectory(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FlowCut")).FullName;
    public static string Proxies => Directory.CreateDirectory(Path.Combine(Root, "Proxies")).FullName;
    public static string SettingsFile => Path.Combine(Root, "settings.json");
    public static string ShortcutsFile => Path.Combine(Root, "shortcuts.json");
    public static string LogFile => Path.Combine(Root, "flowcut.log");
}

public static class AppLog
{
    private static readonly object Gate = new();
    public static void Write(string msg)
    {
        try
        {
            lock (Gate)
            {
                var fi = new FileInfo(AppPaths.LogFile);
                if (fi.Exists && fi.Length > 2_000_000) fi.Delete();
                File.AppendAllText(AppPaths.LogFile, $"{DateTime.Now:O} {msg}{Environment.NewLine}");
            }
        }
        catch (IOException) { }
    }
}

/// <summary>User preferences, saved as JSON.</summary>
public sealed class AppSettings
{
    public bool ProMode { get; set; }
    public string Theme { get; set; } = "System"; // System | Light | Dark
    public double PreviewScale { get; set; } = 0.5;
    public bool Snapping { get; set; } = true;
    public string? LastFolder { get; set; }
    public string? FfmpegDir { get; set; }
    public string? WhisperModel { get; set; }
    public string? DownloadQuality { get; set; }
    public string? CutoutModel { get; set; }
    public bool GpuPreview { get; set; } = true;
    public bool ShowGuides { get; set; }
    public List<string> RecentProjects { get; set; } = new();

    public static AppSettings Load()
    {
        try { return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(AppPaths.SettingsFile)) ?? new(); }
        catch (Exception) { return new(); }
    }

    public void Save()
    {
        try { File.WriteAllText(AppPaths.SettingsFile, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true })); }
        catch (IOException) { }
    }

    public void AddRecent(string path)
    {
        RecentProjects.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        RecentProjects.Insert(0, path);
        if (RecentProjects.Count > 10) RecentProjects.RemoveRange(10, RecentProjects.Count - 10);
        Save();
    }
}

/// <summary>Windows toast notifications (e.g. "Export finished").</summary>
public static class Notifications
{
    private static bool _ok;

    public static void Initialize()
    {
        try { AppNotificationManager.Default.Register(); _ok = true; }
        catch (Exception e) { AppLog.Write("Notifications unavailable: " + e.Message); }
    }

    public static void Show(string title, string body)
    {
        if (!_ok) return;
        try { AppNotificationManager.Default.Show(new AppNotificationBuilder().AddText(title).AddText(body).BuildNotification()); }
        catch (Exception e) { AppLog.Write("Toast failed: " + e.Message); }
    }

    public static void Shutdown()
    {
        if (_ok) try { AppNotificationManager.Default.Unregister(); } catch { }
    }
}

/// <summary>
/// Battery saver / Efficiency Mode awareness: when Windows asks apps to save energy,
/// FlowCut drops the preview to ¼ resolution and slows background jobs.
/// </summary>
public static class PowerWatcher
{
    public static bool SavingEnergy => PowerManager.EnergySaverStatus == EnergySaverStatus.On;
    public static event Action<bool>? Changed;

    public static void Start()
    {
        PowerManager.EnergySaverStatusChanged += (_, _) => Changed?.Invoke(SavingEnergy);
    }

    /// <summary>Background thread priority for thumbnails and proxies.</summary>
    public static ThreadPriority JobPriority => SavingEnergy ? ThreadPriority.Lowest : ThreadPriority.BelowNormal;
}

/// <summary>A key plus modifiers, e.g. "Ctrl+Shift+Z".</summary>
public readonly record struct KeyChord(VirtualKey Key, bool Ctrl = false, bool Shift = false, bool Alt = false)
{
    public override string ToString() => $"{(Ctrl ? "Ctrl+" : "")}{(Shift ? "Shift+" : "")}{(Alt ? "Alt+" : "")}{Key}";

    public static KeyChord? Parse(string s)
    {
        bool c = false, sh = false, a = false;
        VirtualKey? key = null;
        foreach (var part in s.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            switch (part.ToLowerInvariant())
            {
                case "ctrl": c = true; break;
                case "shift": sh = true; break;
                case "alt": a = true; break;
                default: if (Enum.TryParse<VirtualKey>(part, true, out var k)) key = k; break;
            }
        }
        return key is VirtualKey vk ? new KeyChord(vk, c, sh, a) : null;
    }
}

/// <summary>
/// Customisable shortcuts. Defaults follow Premiere/CapCut conventions; users can edit
/// %LOCALAPPDATA%\FlowCut\shortcuts.json (action → chord). A shortcut editor UI arrives in Phase 2.
/// </summary>
public sealed class ShortcutService
{
    public static readonly IReadOnlyDictionary<string, string> Defaults = new Dictionary<string, string>
    {
        ["PlayPause"] = "Space", ["ShuttleReverse"] = "J", ["ShuttleStop"] = "K", ["ShuttleForward"] = "L",
        ["FrameBack"] = "Left", ["FrameForward"] = "Right", ["SecondBack"] = "Shift+Left", ["SecondForward"] = "Shift+Right",
        ["GoStart"] = "Home", ["GoEnd"] = "End",
        ["ToolSelect"] = "V", ["ToolBlade"] = "C", ["ToolSlip"] = "Y", ["ToolSlide"] = "U", ["ToolRoll"] = "N",
        ["SplitAtPlayhead"] = "Ctrl+K", ["SplitAlt"] = "S", ["Delete"] = "Delete", ["RippleDelete"] = "Shift+Delete",
        ["Undo"] = "Ctrl+Z", ["Redo"] = "Ctrl+Y", ["RedoAlt"] = "Ctrl+Shift+Z",
        ["Save"] = "Ctrl+S", ["SaveAs"] = "Ctrl+Shift+S", ["Open"] = "Ctrl+O", ["New"] = "Ctrl+N",
        ["Import"] = "Ctrl+I", ["Export"] = "Ctrl+E", ["ToggleSnap"] = "Shift+S", ["ZoomIn"] = "Add", ["ZoomOut"] = "Subtract",
        ["ZoomFit"] = "Shift+Z", ["AddTransition"] = "Ctrl+T", ["CloseGap"] = "Ctrl+G",
        ["RamPreview"] = "Ctrl+Enter", ["NextKeyframe"] = "Alt+Right", ["PrevKeyframe"] = "Alt+Left", ["AddMarker"] = "M", ["NextMarker"] = "Shift+M", ["PrevMarker"] = "Ctrl+M",
    };

    private readonly Dictionary<KeyChord, string> _map = new();

    public ShortcutService()
    {
        var merged = new Dictionary<string, string>(Defaults);
        try
        {
            if (File.Exists(AppPaths.ShortcutsFile))
                foreach (var (k, v) in JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(AppPaths.ShortcutsFile)) ?? new())
                    merged[k] = v;
            else File.WriteAllText(AppPaths.ShortcutsFile, JsonSerializer.Serialize(Defaults, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception e) { AppLog.Write("Shortcuts: " + e.Message); }
        foreach (var (action, chord) in merged)
            if (KeyChord.Parse(chord) is KeyChord kc) _map[kc] = action;
    }

    public string? ActionFor(KeyChord chord) => _map.TryGetValue(chord, out var a) ? a : null;

    public string ChordFor(string action) => _map.FirstOrDefault(kv => kv.Value == action).Key.ToString();
}
