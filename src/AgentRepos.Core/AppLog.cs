using System.Globalization;

namespace AgentRepos.Core;

/// <summary>A small text log in the data folder. At most two files of 1 MB. Must not contain message texts of conversations.</summary>
public static class AppLog
{
    const long MaxBytes = 1 << 20;
    static readonly Lock Gate = new();
    static string? _file;

    public static void Start(string folder)
    {
        Directory.CreateDirectory(folder);
        lock (Gate) _file = Path.Combine(folder, "app.log");
    }

    public static void Info(string area, string text) => Write("INFO ", area, text);
    public static void Warn(string area, string text) => Write("WARN ", area, text);
    public static void Error(string area, Exception e) => Write("ERROR", area, e.ToString());

    static void Write(string level, string area, string text)
    {
        lock (Gate)
        {
            if (_file is null) return;
            try
            {
                if (new FileInfo(_file) is { Exists: true, Length: > MaxBytes }) File.Move(_file, _file + ".old", overwrite: true);
                File.AppendAllText(_file, string.Create(CultureInfo.InvariantCulture, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {level} [{area}] {text}\n"));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
