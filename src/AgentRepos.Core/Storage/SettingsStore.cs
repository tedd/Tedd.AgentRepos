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
/// Settings in one readable JSON file, with a copy of the last good settings beside it. When the file is damaged, the copy is used and the user is
/// told: see <see cref="LoadProblem"/>. The damaged file is kept too.
/// A virus scanner or a backup can hold the file for a moment. Then the change is in use, and the file is written later.
/// </summary>
public sealed class SettingsStore
{
    // People edit this file. A comma too much, a comment or a number in quotes is not damage.
    static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, Converters = { new JsonStringEnumConverter() }, RespectNullableAnnotations = true,
        AllowTrailingCommas = true, ReadCommentHandling = JsonCommentHandling.Skip, NumberHandling = JsonNumberHandling.AllowReadingFromString
    };
    readonly string _file, _copy;
    readonly Lock _lock = new();
    readonly TimeSpan _retryAfter;
    readonly Timer _retry;
    volatile AppSettings _current = new();
    volatile string? _saveProblem, _loadProblem;

    /// <summary>Has the settings before and after. Both are the same when only <see cref="SaveProblem"/> changed.</summary>
    public event Action<AppSettings, AppSettings>? Changed;
    public AppSettings Current => _current;
    /// <summary>The settings are in use, but the file could not be written. Null when it is up to date.</summary>
    public string? SaveProblem => _saveProblem;
    /// <summary>The settings file was damaged or gone at the start, and what the app uses now. Null when it was good, and after the next change of the user.</summary>
    public string? LoadProblem => _loadProblem;

    /// <exception cref="IOException">The file exists and cannot be read. An empty list of repositories would look like "all is safe".</exception>
    public SettingsStore(string file) : this(file, TimeSpan.FromSeconds(5)) { }

    internal SettingsStore(string file, TimeSpan retryAfter)
    {
        (_file, _copy) = (file, file + ".bak");
        _retryAfter = retryAfter;
        _retry = new(_ => SaveAgain());
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
        for (int i = 1; ; i++)
            try { Load(); break; }
            catch (Exception e) when (IsLocked(e) && i < 30) { Thread.Sleep(100); }
    }

    void Load()
    {
        if (Read(_file) is { } good)
        {
            _current = Upgrade(good);
            if (ReferenceEquals(_current, good)) KeepCopy(); else Save(tries: 5);
            return;
        }
        bool damaged = File.Exists(_file);
        var last = Read(_copy);
        if (last is null && !damaged) return; // the first start
        var text = (damaged ? "The settings file was damaged. " : "The settings file was gone. ")
            + (last is null ? "AgentRepos has no list of repositories now and monitors nothing. Add your repositories again." : "AgentRepos uses the last good settings.");
        if (damaged)
        {
            // Named after the time of the file, so that the next start does not keep the same file again.
            var kept = _file + ".damaged-" + File.GetLastWriteTimeUtc(_file).ToString("yyyyMMddHHmmss");
            File.Copy(_file, kept, overwrite: true);
            text += " The damaged file is " + kept;
        }
        AppLog.Warn("settings", text);
        _loadProblem = text;
        // Without good settings the damaged file stays until the user changes something. So each start tells it again.
        if (last is null) return;
        _current = Upgrade(last);
        Save(tries: 5);
    }

    /// <summary>In version 1 CloseToTray was on by default and saved with each change, so the value does not show a choice of the user.</summary>
    static AppSettings Upgrade(AppSettings s) => s.Version < 2 ? s with { Version = 2, CloseToTray = false } : s;

    /// <summary>Null when the file does not exist or is damaged.</summary>
    static AppSettings? Read(string file)
    {
        try { return File.Exists(file) ? JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(file), Json) : null; }
        catch (JsonException) { return null; }
    }

    /// <summary>The settings file is good at this moment.</summary>
    void KeepCopy()
    {
        try { File.Copy(_file, _copy, overwrite: true); }
        catch (Exception e) when (IsLocked(e)) { AppLog.Warn("settings", "No copy of the settings: " + e.Message); }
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
            _loadProblem = null;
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
                using (var f = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    f.Write(JsonSerializer.SerializeToUtf8Bytes(_current, Json));
                    f.Flush(flushToDisk: true); // else the file can have only zeros after a power loss
                }
                File.Move(tmp, _file, overwrite: true);
                _saveProblem = null;
                KeepCopy();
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

    /// <summary>For the end of the app: tries for about one second to save a change that still waits.</summary>
    public void Flush()
    {
        lock (_lock)
        {
            if (_saveProblem is null) return;
            Save(tries: 25);
            if (_saveProblem is not null) AppLog.Warn("settings", "The app ends, and the last change of the settings is not saved.");
        }
    }
}
