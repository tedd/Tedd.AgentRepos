using System.Diagnostics;
using AgentRepos.Core.Agents;
using AgentRepos.Core.Agents.Cursor;
using AgentRepos.Core.Model;
using AgentRepos.Core.Storage;
using Microsoft.Data.Sqlite;

namespace AgentRepos.Tests.Agents.Cursor;

/// <summary>
/// Reads the Cursor data of this computer and prints counts and timings only.
/// AGENTREPOS_CHECK_DIR is the folder for the new index. Run with: -class "...CursorRealDataTests" -explicit only
/// </summary>
public sealed class CursorRealDataTests(ITestOutputHelper output)
{
    static readonly string Database = Path.Combine(AgentPaths.Current.AppData, "Cursor", "User", "globalStorage", "state.vscdb");

    static string NewIndex()
    {
        var dir = Environment.GetEnvironmentVariable("AGENTREPOS_CHECK_DIR") is { Length: > 0 } d ? d : Path.Combine(AppContext.BaseDirectory, "check");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, $"index-{DateTime.Now:MMdd-HHmmss}.db");
    }

    static string[] SideFiles => [.. Directory.GetFiles(Path.GetDirectoryName(Database)!, "state.vscdb*").Select(f => new FileInfo(f)).Select(f => $"{f.Name} {f.Length} {f.LastWriteTimeUtc.Ticks}")];

    sealed class Reports : IProgress<SyncProgress> { public int Count; public void Report(SyncProgress value) => Interlocked.Increment(ref Count); }

    /// <summary>Measures the time in the index. Without an inner index it only counts, which shows the speed of the reader alone.</summary>
    sealed class TimedIndex(IAgentIndex? inner) : IAgentIndex
    {
        long _ticks;
        public int Commits, Records;
        public double Seconds => Stopwatch.GetElapsedTime(0, Interlocked.Read(ref _ticks)).TotalSeconds;
        public string Last = "";
        public FileCursor? GetCursor(string path) => inner?.GetCursor(path);
        public IReadOnlyDictionary<string, FileCursor> GetCursors(string pathPrefix) => inner?.GetCursors(pathPrefix) ?? new Dictionary<string, FileCursor>();
        public string? GetState(string key) => inner?.GetState(key);
        public void Commit(ImportBatch batch)
        {
            long start = Stopwatch.GetTimestamp();
            Interlocked.Increment(ref Commits); Interlocked.Add(ref Records, batch.Count);
            Last = $"{batch.Conversations.Count} chats, {batch.Messages.Count} messages, {batch.Cursors.Count} cursors, {batch.ResetConversations.Count} resets, {batch.State.Count} states";
            inner?.Commit(batch);
            Interlocked.Add(ref _ticks, Stopwatch.GetTimestamp() - start);
        }
    }

    [Fact(Explicit = true)]
    public async Task Read_without_index()
    {
        var index = new TimedIndex(null);
        var time = Stopwatch.StartNew();
        await new CursorSource(AgentPaths.Current).SyncAsync(index, SyncRequest.Everything, null, TestContext.Current.CancellationToken);
        output.WriteLine($"{time.Elapsed.TotalSeconds:0.0} s, {index.Records} records, peak working set {Process.GetCurrentProcess().PeakWorkingSet64 >> 20} MB");
    }

    [Fact(Explicit = true)]
    public async Task Sync_twice()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = NewIndex();
        var before = SideFiles;
        using var store = new IndexStore(path);
        var source = new CursorSource(AgentPaths.Current);
        var index = new TimedIndex(store.ForAgent(AgentIds.Cursor));
        var process = Process.GetCurrentProcess();
        output.WriteLine($"Probe: found {source.Probe().Found}; Cursor runs: {ForeignDb.IsProcessRunning("Cursor")}");

        var time = Stopwatch.StartNew();
        double first = 0; 
        store.ConversationsChanged += ids => { if (first == 0) first = time.Elapsed.TotalSeconds; };
        var progress = new Reports();
        var cpu = process.TotalProcessorTime;
        long allocated = GC.GetTotalAllocatedBytes();
        await source.SyncAsync(index, SyncRequest.Everything, progress, ct);
        process.Refresh();
        output.WriteLine($"First sync: {time.Elapsed.TotalSeconds:0.0} s, CPU {(process.TotalProcessorTime - cpu).TotalSeconds:0.0} s, first text after {first:0.00} s, {index.Commits} commits with {index.Records} records and {index.Seconds:0.0} s in the index (sum of all threads), reports {progress.Count}, peak working set {process.PeakWorkingSet64 >> 20} MB, allocated {(GC.GetTotalAllocatedBytes() - allocated) >> 20} MB");
        Counts(path);

        long version = store.Version;
        for (int i = 0; i < 10; i++) { time.Restart(); await source.SyncAsync(index, SyncRequest.Everything, null, ct); output.WriteLine($"Full sync without changes: {time.Elapsed.TotalMilliseconds:0} ms, commits {store.Version - version} {index.Last}"); }
        Assert.True(version == store.Version || ForeignDb.IsProcessRunning("Cursor"), "A repeated sync wrote something.");
        time.Restart();
        await source.SyncAsync(index, new(false, [Path.GetDirectoryName(Database)!], []), null, ct);
        output.WriteLine($"Sync after a report about the database folder: {time.Elapsed.TotalMilliseconds:0} ms, commits {store.Version - version} {index.Last}");

        // As if Cursor had written: every row of the list of chats is compared, and nothing differs.
        var b = new ImportBatch(); b.State["database"] = "forgotten"; index.Commit(b); source = new CursorSource(AgentPaths.Current);
        time.Restart();
        await source.SyncAsync(index, SyncRequest.Everything, null, ct);
        output.WriteLine($"Full sync that compares all chats: {time.Elapsed.TotalMilliseconds:0} ms");
        b = new ImportBatch(); b.State["database"] = "forgotten"; index.Commit(b); source = new CursorSource(AgentPaths.Current);
        time.Restart();
        await source.SyncAsync(index, new(false, [Path.GetDirectoryName(Database)!], []), null, ct);
        output.WriteLine($"Sync of new chats only: {time.Elapsed.TotalMilliseconds:0} ms");
        time.Restart();
        var live = source.GetLiveSessions();
        output.WriteLine($"Live sessions: {live.Count} in {time.Elapsed.TotalMilliseconds:0} ms");
        output.WriteLine($"Side files of the database unchanged: {before.SequenceEqual(SideFiles)}");
        output.WriteLine($"Index size {new FileInfo(path).Length >> 20} MB");
    }

    [Fact(Explicit = true)]
    public void Parts_of_a_repeated_sync()
    {
        var files = new CursorFiles(Path.Combine(AgentPaths.Current.UserProfile, ".cursor", "projects"), Path.Combine(AgentPaths.Current.UserProfile, ".cursor", "chats"));
        for (int i = 0; i < 4; i++)
        {
            var time = Stopwatch.StartNew();
            int n = files.All(CancellationToken.None).Count;
            var transcripts = time.Elapsed.TotalMilliseconds;
            time.Restart();
            int m = files.CommandLineChats().Count;
            var chats = time.Elapsed.TotalMilliseconds;
            time.Restart();
            bool runs = ForeignDb.IsProcessRunning("Cursor");
            output.WriteLine($"{n} transcripts {transcripts:0} ms, {m} command line chats {chats:0} ms, process check {time.Elapsed.TotalMilliseconds:0} ms ({runs}), stamp {(CursorSource.DatabaseStamp(Database, runs) is not null)}");
        }
    }

    void Counts(string path)
    {
        using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        c.Open();
        foreach (var (name, sql) in new (string, string)[]
        {
            ("rows by kind", "SELECT kind, count(*) FROM conversation GROUP BY 1"),
            ("visible by kind", "SELECT kind, count(*) FROM conversation WHERE user_count+assistant_count>0 GROUP BY 1"),
            ("from database/transcript", "SELECT source_path LIKE '%.vscdb', kind, count(*) FROM conversation GROUP BY 1,2"),
            ("subagents without parent", "SELECT count(*) FROM conversation WHERE kind=1 AND root_id=id"),
            ("title/model/folder/branch missing in visible main chats", "SELECT sum(title IS NULL), sum(model IS NULL), sum(folder IS NULL), sum(branch IS NULL) FROM conversation WHERE kind=0 AND user_count+assistant_count>0"),
            ("archived", "SELECT sum(archived) FROM conversation"),
            ("coverage", "SELECT tokens, count(*) FROM conversation GROUP BY 1"),
            ("note with extra messages", "SELECT count(*) FROM conversation WHERE note LIKE '%own list%'"),
            ("messages by role", "SELECT role, count(*), sum(at_ms IS NULL), sum(length(text))/1000000 FROM message GROUP BY 1"),
            ("usage", "SELECT count(*), count(DISTINCT conversation_id), sum(input), sum(output) FROM usage"),
            ("path uses", "SELECT use, count(*), count(DISTINCT conversation_id), sum(count) FROM path_use GROUP BY 1"),
            ("git actions by verb", "SELECT verb, count(*), sum(succeeded IS NULL), sum(succeeded=0), sum(confirmed), sum(started_ms IS NULL), sum(folder_key IS NULL) FROM git_action GROUP BY 1"),
            ("commit claims", "SELECT count(*), count(DISTINCT sha), count(DISTINCT conversation_id) FROM commit_claim"),
            ("branch links", "SELECT relation, count(*), count(DISTINCT conversation_id) FROM branch_link GROUP BY 1"),
            ("worktrees, at risk", "SELECT count(*), count(risk_ms) FROM agent_worktree"),
            ("pull requests", "SELECT count(*), count(DISTINCT url) FROM pull_request"),
            ("quota", "SELECT count(*) FROM quota"),
            ("cursors", "SELECT count(*), sum(path LIKE '%#%'), sum(path LIKE '%.jsonl'), sum(path LIKE '%meta.json') FROM file_cursor"),
            ("folder known by month of start", "SELECT strftime('%Y-%m',started_ms/1000,'unixepoch'), count(*), count(folder) FROM conversation WHERE user_count+assistant_count>0 GROUP BY 1"),
        })
        {
            using var k = c.CreateCommand();
            k.CommandText = sql;
            using var r = k.ExecuteReader();
            var rows = new List<string>();
            while (r.Read()) rows.Add(string.Join(' ', Enumerable.Range(0, r.FieldCount).Select(i => r.IsDBNull(i) ? "null" : r.GetValue(i).ToString())));
            output.WriteLine(name + ": " + string.Join(" | ", rows));
        }
    }

    [Fact(Explicit = true)]
    public void Statements_on_the_real_database()
    {
        ForeignDb.Read(Database, c =>
        {
            foreach (var (sql, plan) in CursorSourceTests.Plans(c)) { Assert.All(plan, p => Assert.StartsWith("SEARCH ", p)); output.WriteLine(string.Join("; ", plan)); }
            using var db = new CursorDb(c);
            var time = Stopwatch.StartNew();
            var all = db.Headers(0);
            output.WriteLine($"{all.Count} chats: {time.Elapsed.TotalMilliseconds:0} ms");
            time.Restart();
            int n = db.Headers(all[Math.Min(20, all.Count - 1)].Recency).Count;
            output.WriteLine($"{n} newest chats: {time.Elapsed.TotalMilliseconds:0.0} ms");
            time.Restart();
            int parts = 0, details = 0, ids = 0;
            foreach (var h in all.Take(200)) { parts += db.ChunkedOrder(h.Id).Count; }
            output.WriteLine($"Order of 200 chats, {parts} entries: {time.Elapsed.TotalMilliseconds:0} ms");
            time.Restart();
            foreach (var h in all.Skip(200).Take(200)) details += db.Detail(h.Id).Order.Count;
            output.WriteLine($"Detail of 200 chats, {details} entries: {time.Elapsed.TotalMilliseconds:0} ms");
            time.Restart();
            foreach (var h in all.Skip(200).Take(200)) ids += db.BubbleIds(h.Id).Count;
            output.WriteLine($"Message ids of 200 chats, {ids}: {time.Elapsed.TotalMilliseconds:0} ms");
            return 0;
        }, ForeignDb.IsProcessRunning("Cursor"));
    }
}
