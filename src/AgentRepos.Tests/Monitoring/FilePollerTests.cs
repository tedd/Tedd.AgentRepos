using System.Collections.Concurrent;
using AgentRepos.Core.Monitoring;

namespace AgentRepos.Tests.Monitoring;

public sealed class FilePollerTests : IDisposable
{
    readonly TestFolder _dir = new();
    readonly BlockingCollection<string> _changes = [];
    readonly FilePoller _poller;

    public FilePollerTests() => _poller = new(TimeSpan.FromMilliseconds(20), (_, path) => _changes.Add(Path.GetFileName(path)));
    public void Dispose() { _poller.Dispose(); _dir.Dispose(); }

    /// <summary>All reports until the poller has looked at all files twice. The marker file shows this.</summary>
    List<string> Look()
    {
        var seen = new List<string>();
        for (int i = 0; i < 2; i++)
        {
            File.AppendAllText(_dir["marker"], "x");
            for (string? x = null; x != "marker"; seen.Add(x)) if (!_changes.TryTake(out x, 60_000)) throw new TimeoutException();
        }
        return [.. seen.Where(x => x != "marker").Distinct()];
    }

    /// <summary>One write can give two reports, when a poll is between the change of the length and of the time. The second look must be empty.</summary>
    void Expect(params string[] files)
    {
        var seen = new HashSet<string>();
        for (int i = 0; i < 100 && !seen.SetEquals(files); i++) seen.UnionWith(Look());
        Assert.Equal(files, seen.Order());
        Look();
        Assert.Empty(Look());
    }

    void Watch(params string[] files) => _poller.SetFiles([("a", _dir["marker"]), .. files.Select(f => ("a", _dir[f]))]);

    static FileStream OpenLikeADatabase(string path) => new(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete, 1);

    [Fact]
    public void Sees_writes_to_files_that_stay_open()
    {
        using var db = OpenLikeADatabase(_dir["x.db"]); db.Write(new byte[10_000]);
        using var wal = OpenLikeADatabase(_dir["x.db-wal"]); wal.Write(new byte[10_000]);
        Watch("x.db", "missing.db"); Expect("x.db"); // new in the list
        db.Write(new byte[10]); Expect("x.db");
        // A WAL is written again from the start: the length stays.
        wal.Position = 0; wal.Write(new byte[100]); Expect("x.db");
        Watch("missing.db", "x.db"); Expect();
        _dir.Write("missing.db", "now"); Expect("missing.db");
        File.Delete(_dir["missing.db"]); Expect("missing.db");
    }

    [Fact]
    public void An_empty_wal_is_not_a_change()
    {
        _dir.Write("x.db", "data");
        Watch("x.db"); Expect("x.db");
        _dir.Write("x.db-wal", ""); Expect();
        _dir.Write("x.db-wal", "frames"); Expect("x.db");
    }
}
