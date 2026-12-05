using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using FlowCut.Core.Model;

namespace FlowCut.Core.Persistence;

public sealed class UnsupportedProjectVersionException(int version)
    : Exception($"This project was made with a newer FlowCut (format {version}). Update FlowCut to open it.")
{
    public int Version { get; } = version;
}

/// <summary>Reads and writes .flow files (versioned JSON) with crash-safe saves.</summary>
public static class ProjectSerializer
{
    public const int CurrentFormatVersion = 1;
    public const string Extension = ".flow";

    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    /// <summary>Upgrades older documents one version at a time. Key = version being upgraded from.</summary>
    private static readonly Dictionary<int, Action<JsonObject>> Migrations = new()
    {
        // Example for the future: [1] = doc => { /* rename fields for v2 */ },
    };

    public static string Serialize(Project p)
    {
        p.FormatVersion = CurrentFormatVersion;
        return JsonSerializer.Serialize(p, Options);
    }

    public static Project Deserialize(string json)
    {
        var node = JsonNode.Parse(json) as JsonObject ?? throw new InvalidDataException("Not a FlowCut project.");
        int version = node["formatVersion"]?.GetValue<int>() ?? throw new InvalidDataException("Not a FlowCut project (no formatVersion).");
        if (version > CurrentFormatVersion) throw new UnsupportedProjectVersionException(version);
        for (int v = version; v < CurrentFormatVersion; v++)
            if (Migrations.TryGetValue(v, out var m)) m(node);
        node["formatVersion"] = CurrentFormatVersion;
        var p = node.Deserialize<Project>(Options) ?? throw new InvalidDataException("Empty project.");
        Validate(p);
        return p;
    }

    /// <summary>Repairs things a hand-edited or partly corrupted file could get wrong.</summary>
    private static void Validate(Project p)
    {
        p.Sequence ??= Sequence.CreateDefault();
        if (p.Sequence.Width < 16 || p.Sequence.Height < 16) { p.Sequence.Width = 1920; p.Sequence.Height = 1080; }
        if (p.Sequence.Rate.Numerator <= 0 || p.Sequence.Rate.Denominator <= 0) p.Sequence.Rate = Time.FrameRate.Fps30;
        if (!p.Sequence.Tracks.Any(t => t.Kind == TrackKind.Video))
            p.Sequence.Tracks.Insert(0, new Track { Kind = TrackKind.Video, Name = "Main" });
        var ids = p.Media.Select(m => m.Id).ToHashSet();
        foreach (var t in p.Sequence.Tracks)
        {
            t.Clips.RemoveAll(c => (!c.IsGenerated && !ids.Contains(c.MediaId)) || c.Duration <= 0);
            t.Sort();
        }
    }

    /// <summary>Writes to a temp file then swaps it in, so a crash mid-save can't corrupt the project.</summary>
    public static async Task SaveAsync(Project p, string path, CancellationToken ct = default)
    {
        p.Modified = DateTime.UtcNow;
        var json = Serialize(p);
        var dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(dir);
        var tmp = path + ".tmp";
        await File.WriteAllTextAsync(tmp, json, ct);
        if (File.Exists(path)) File.Replace(tmp, path, null, ignoreMetadataErrors: true);
        else File.Move(tmp, path);
    }

    public static async Task<Project> LoadAsync(string path, CancellationToken ct = default) =>
        Deserialize(await File.ReadAllTextAsync(path, ct));
}

/// <summary>An autosaved copy and where the real project lives.</summary>
public sealed class AutosaveRecord
{
    public int FormatVersion { get; set; } = 1;
    public string? OriginalPath { get; set; }
    public DateTime SavedAtUtc { get; set; }
    public JsonObject? Project { get; set; }
}

public sealed record RecoveryCandidate(Guid ProjectId, string ProjectName, string AutosavePath, string? OriginalPath, DateTime SavedAtUtc);

/// <summary>
/// Autosave and crash recovery. A session marker exists while FlowCut runs; if it is
/// still there at start-up, the last session crashed and autosaves newer than their
/// project files are offered for recovery.
/// </summary>
public sealed class RecoveryManager
{
    private readonly string _dir;
    private readonly string _lockPath;

    public RecoveryManager(string appDataDir)
    {
        _dir = Path.Combine(appDataDir, "Autosave");
        Directory.CreateDirectory(_dir);
        _lockPath = Path.Combine(appDataDir, "session.lock");
    }

    public string AutosaveDirectory => _dir;

    /// <summary>Call at start-up. Returns true if the previous session did not exit cleanly.</summary>
    public bool BeginSession()
    {
        bool crashed = File.Exists(_lockPath);
        File.WriteAllText(_lockPath, $"{Environment.ProcessId} {DateTime.UtcNow:O}");
        return crashed;
    }

    /// <summary>Call on clean exit.</summary>
    public void EndSession()
    {
        try { File.Delete(_lockPath); } catch (IOException) { }
    }

    public string AutosavePathFor(Guid projectId) => Path.Combine(_dir, projectId.ToString("N") + ProjectSerializer.Extension);

    public void WriteAutosave(Project p, string? originalPath)
    {
        var rec = new AutosaveRecord
        {
            OriginalPath = originalPath,
            SavedAtUtc = DateTime.UtcNow,
            Project = JsonNode.Parse(ProjectSerializer.Serialize(p)) as JsonObject,
        };
        var path = AutosavePathFor(p.Id);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(rec, ProjectSerializer.Options));
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>Autosaves that hold work the user never saved.</summary>
    public List<RecoveryCandidate> FindRecoverable()
    {
        var list = new List<RecoveryCandidate>();
        foreach (var f in Directory.EnumerateFiles(_dir, "*" + ProjectSerializer.Extension))
        {
            try
            {
                var rec = JsonSerializer.Deserialize<AutosaveRecord>(File.ReadAllText(f), ProjectSerializer.Options);
                if (rec?.Project == null) continue;
                bool newer = rec.OriginalPath == null || !File.Exists(rec.OriginalPath) ||
                             File.GetLastWriteTimeUtc(rec.OriginalPath) < rec.SavedAtUtc.AddSeconds(-1);
                if (!newer) continue;
                var id = Guid.TryParse(rec.Project["id"]?.GetValue<string>(), out var g) ? g : Guid.Empty;
                list.Add(new RecoveryCandidate(id, rec.Project["name"]?.GetValue<string>() ?? "Untitled", f, rec.OriginalPath, rec.SavedAtUtc));
            }
            catch (Exception e) when (e is JsonException or IOException or InvalidOperationException) { }
        }
        return list.OrderByDescending(c => c.SavedAtUtc).ToList();
    }

    public Project Recover(RecoveryCandidate c)
    {
        var rec = JsonSerializer.Deserialize<AutosaveRecord>(File.ReadAllText(c.AutosavePath), ProjectSerializer.Options)!;
        return ProjectSerializer.Deserialize(rec.Project!.ToJsonString());
    }

    public void Discard(Guid projectId)
    {
        try { File.Delete(AutosavePathFor(projectId)); } catch (IOException) { }
    }
}
