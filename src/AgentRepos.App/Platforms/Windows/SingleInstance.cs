using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace AgentRepos.AppParts;

/// <summary>
/// The right to use a data folder. The open file is the lock: it works for all copies of the exe, and Windows frees it when the process ends in any way.
/// </summary>
sealed class InstanceLock : IDisposable
{
    readonly FileStream _file;
    InstanceLock(FileStream file) => _file = file;

    /// <returns>Null when another process has the lock.</returns>
    public static InstanceLock? TryTake(string file)
    {
        FileStream f;
        try { f = new(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read); }
        catch (IOException e) when ((e.HResult & 0xFFFF) is 32 or 33) { return null; } // sharing violation, lock violation
        f.SetLength(0);
        f.Write(Encoding.ASCII.GetBytes(Environment.ProcessId.ToString(CultureInfo.InvariantCulture)));
        f.Flush();
        return new(f);
    }

    /// <summary>Id of the process that has the lock. 0 when it is not known.</summary>
    public static int OwnerOf(string file)
    {
        try
        {
            using var r = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            return int.TryParse(r.ReadToEnd(), CultureInfo.InvariantCulture, out int id) ? id : 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return 0; }
    }

    public void Dispose() => _file.Dispose();
}

enum StartResult { Start, Done, NoAnswer }

static class SingleInstance
{
    /// <summary>
    /// Decides what a new process does. The running app can be at its start, and has no window yet, or at its end, and does not listen any more.
    /// So the process tries both until one works: to take the lock, or to send its command.
    /// </summary>
    public static StartResult Enter(StartCommand c, Func<bool> take, Func<StartCommand, bool> send, TimeSpan patience)
    {
        bool sent = false;
        for (var t = Stopwatch.StartNew(); ; Thread.Sleep(100))
        {
            if (take()) return c.Action == StartAction.Exit ? StartResult.Done : StartResult.Start;
            // A script that ends the app wants to replace its files then. So "--exit" waits for the end of the process.
            if ((sent = sent || send(c)) && c.Action != StartAction.Exit) return StartResult.Done;
            if (t.Elapsed > patience) return StartResult.NoAnswer;
        }
    }
}
