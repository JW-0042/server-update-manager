using System.Text;
using System.Text.Json;
using ServerUpdateManager.Core.Models;

namespace ServerUpdateManager.Core.Storage;

/// <summary>Where the tool keeps its files. Groups and settings roam with the profile; logs stay local.</summary>
public sealed class AppPaths
{
    public AppPaths(string? roamingRoot = null, string? localRoot = null)
    {
        Roaming = roamingRoot ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ServerUpdateManager");
        Local = localRoot ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ServerUpdateManager");
    }

    public string Roaming { get; }
    public string Local { get; }
    public string GroupsFile => Path.Combine(Roaming, "groups.json");
    public string SettingsFile => Path.Combine(Roaming, "settings.json");
    public string AdCacheFile => Path.Combine(Local, "ad-cache.json");
    public string LogDirectory => Path.Combine(Local, "logs");
}

/// <summary>Small JSON file store with atomic replace, so a crash never leaves a half-written file.</summary>
public static class JsonFile
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static T Load<T>(string path, Func<T> fallback)
    {
        try
        {
            if (!File.Exists(path)) return fallback();
            return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Options) ?? fallback();
        }
        catch (JsonException)
        {
            // Keep the broken file for inspection and start clean.
            File.Copy(path, path + ".broken", overwrite: true);
            return fallback();
        }
    }

    public static void Save<T>(string path, T value)
    {
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(value, Options), Encoding.UTF8);
        File.Move(tmp, path, overwrite: true);
    }
}

public sealed class GroupStore
{
    private readonly string _path;

    public GroupStore(AppPaths paths) => _path = paths.GroupsFile;

    public List<ServerGroup> Load() => JsonFile.Load(_path, () => new List<ServerGroup>());

    public void Save(IEnumerable<ServerGroup> groups) => JsonFile.Save(_path, groups.ToList());

    public static void Export(string path, IEnumerable<ServerGroup> groups) => JsonFile.Save(path, groups.ToList());

    /// <summary>Imported groups get new ids, so importing twice never overwrites anything.</summary>
    public static List<ServerGroup> Import(string path)
    {
        var groups = JsonFile.Load(path, () => new List<ServerGroup>());
        foreach (var g in groups) g.Id = Guid.NewGuid();
        return groups;
    }
}

public sealed class SettingsStore
{
    private readonly string _path;

    public SettingsStore(AppPaths paths) => _path = paths.SettingsFile;

    public AppSettings Load() => JsonFile.Load(_path, () => new AppSettings());

    public void Save(AppSettings settings) => JsonFile.Save(_path, settings);
}

/// <summary>Daily log file, one line per event: time, operator, server, action, result.</summary>
public sealed class FileLog
{
    private readonly string _dir;
    private readonly object _lock = new();

    public FileLog(AppPaths paths) => _dir = paths.LogDirectory;

    public event Action<string>? LineWritten;

    public string CurrentFile => Path.Combine(_dir, $"{DateTime.Now:yyyy-MM-dd}.log");

    public void Write(string operatorName, string server, string action, string result)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}\t{operatorName}\t{server}\t{action}\t{result.ReplaceLineEndings(" ")}";
        lock (_lock)
        {
            System.IO.Directory.CreateDirectory(_dir);
            File.AppendAllText(CurrentFile, line + Environment.NewLine, Encoding.UTF8);
        }
        LineWritten?.Invoke(line);
    }
}
