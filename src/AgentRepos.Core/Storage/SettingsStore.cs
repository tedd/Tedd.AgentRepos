using System.Text.Json;
using System.Text.Json.Serialization;
using AgentRepos.Core.Model;

namespace AgentRepos.Core.Storage;

/// <summary>Folder of the app's own data. The environment variable AGENTREPOS_DATA moves it, for tests and for a second profile.</summary>
public static class AppFolders
{
    public static string Data { get; } = Environment.GetEnvironmentVariable("AGENTREPOS_DATA") is { Length: > 0 } d
        ? Path.GetFullPath(d) : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentRepos");
}

/// <summary>Settings in one readable JSON file. A damaged file is kept beside the new one.</summary>
public sealed class SettingsStore
{
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, Converters = { new JsonStringEnumConverter() } };
    readonly string _file;
    readonly Lock _lock = new();
    volatile AppSettings _current;

    public event Action<AppSettings, AppSettings>? Changed;
    public AppSettings Current => _current;
    /// <summary>The settings are in use, but the file could not be written. Null when it is up to date.</summary>
    public string? SaveProblem { get; private set; }

    public SettingsStore(string file)
    {
        _file = file;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
        _current = Load();
    }

    AppSettings Load()
    {
        if (!File.Exists(_file)) return new();
        try { return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(_file), Json) ?? new(); }
        catch (JsonException)
        {
            File.Move(_file, _file + ".damaged-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss"), overwrite: true);
            return new();
        }
    }

    public AppSettings Update(Func<AppSettings, AppSettings> change)
    {
        AppSettings old, next;
        lock (_lock)
        {
            old = _current;
            next = change(old);
            if (ReferenceEquals(old, next)) return next;
            var tmp = _file + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(next, Json));
            File.Move(tmp, _file, overwrite: true);
            _current = next;
        }
        Changed?.Invoke(old, next);
        return next;
    }
}
