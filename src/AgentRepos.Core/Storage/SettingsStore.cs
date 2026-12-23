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

/// <summary>
/// Settings in one readable JSON file. A damaged file is kept beside the new one.
/// A virus scanner or a backup can hold the file for a moment. Then the change is in use, and the file is written later.
/// </summary>
public sealed class SettingsStore
{
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, Converters = { new JsonStringEnumConverter() } };
    readonly string _file;
    readonly Lock _lock = new();
    readonly TimeSpan _retryAfter;
    readonly Timer _retry;
    volatile AppSettings _current;
    volatile string? _saveProblem;

    /// <summary>Has the settings before and after. Both are the same when only <see cref="SaveProblem"/> changed.</summary>
    public event Action<AppSettings, AppSettings>? Changed;
    public AppSettings Current => _current;
    /// <summary>The settings are in use, but the file could not be written. Null when it is up to date.</summary>
    public string? SaveProblem => _saveProblem;

    /// <exception cref="IOException">The file exists and cannot be read. An empty list of repositories would look like "all is safe".</exception>
    public SettingsStore(string file) : this(file, TimeSpan.FromSeconds(5)) { }

    internal SettingsStore(string file, TimeSpan retryAfter)
    {
        _file = file;
        _retryAfter = retryAfter;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
        _current = Load();
        _retry = new(_ => SaveAgain());
    }

    AppSettings Load()
    {
        for (int i = 1; ; i++)
            try
            {
                if (!File.Exists(_file)) return new();
                try { return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(_file), Json) ?? new(); }
                catch (JsonException)
                {
                    File.Move(_file, _file + ".damaged-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss"), overwrite: true);
                    return new();
                }
            }
            catch (Exception e) when (IsLocked(e) && i < 30) { Thread.Sleep(100); }
    }

    static bool IsLocked(Exception e) => e is IOException or UnauthorizedAccessException;

    /// <summary>Does not throw when the file cannot be written: see <see cref="SaveProblem"/>.</summary>
    public AppSettings Update(Func<AppSettings, AppSettings> change)
    {
        AppSettings old, next;
        lock (_lock)
        {
            old = _current;
            next = change(old);
            if (ReferenceEquals(old, next)) return next;
            _current = next;
            Save(tries: _saveProblem is null ? 5 : 1);
        }
        Changed?.Invoke(old, next);
        return next;
    }

    void Save(int tries)
    {
        for (int i = 1; ; i++)
            try
            {
                var tmp = _file + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(_current, Json));
                File.Move(tmp, _file, overwrite: true);
                _saveProblem = null;
                return;
            }
            catch (Exception e) when (IsLocked(e))
            {
                if (i < tries) { Thread.Sleep(40); continue; }
                if (_saveProblem is null) AppLog.Error("settings", e);
                _saveProblem = "The settings are in use, but they are not saved yet. AgentRepos tries again. The reason: " + e.Message;
                _retry.Change(_retryAfter, Timeout.InfiniteTimeSpan);
                return;
            }
    }

    void SaveAgain()
    {
        AppSettings now;
        lock (_lock)
        {
            if (_saveProblem is null) return;
            Save(tries: 1);
            if (_saveProblem is not null) return;
            now = _current;
        }
        Changed?.Invoke(now, now);
    }
}
