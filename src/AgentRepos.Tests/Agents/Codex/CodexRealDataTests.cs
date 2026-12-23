using System.Diagnostics;
using AgentRepos.Core.Agents;
using AgentRepos.Core.Agents.Codex;
using AgentRepos.Core.Model;
using AgentRepos.Core.Storage;
using Microsoft.Data.Sqlite;

namespace AgentRepos.Tests.Agents.Codex;

/// <summary>Reads the Codex data of the current user. Prints only counts and times. The index is made in AGENTREPOS_TEST_ROOT and deleted.</summary>
public sealed class CodexRealDataTests(ITestOutputHelper output)
{
    sealed class Watch(CodexRealDataTests t, Stopwatch time) : IProgress<SyncProgress>
    {
        string _stage = "";
        public void Report(SyncProgress p) { lock (this) if (p.Stage != _stage || p.Done == p.Total) { _stage = p.Stage; t.Line($"{time.Elapsed.TotalSeconds,6:F1} s, processor {Environment.CpuUsage.TotalTime.TotalSeconds,6:F1} s  {p.Stage} {p.Done}/{p.Total}"); } }
    }

    /// <summary>Tells how much of the time the index takes.</summary>
    sealed class TimedIndex(IAgentIndex inner) : IAgentIndex
    {
        public long Ticks, Commits, Records, Largest;
        public FileCursor? GetCursor(string path) => inner.GetCursor(path);
        public IReadOnlyDictionary<string, FileCursor> GetCursors(string pathPrefix) => inner.GetCursors(pathPrefix);
        public string? GetState(string key) => inner.GetState(key);
        public void Commit(ImportBatch batch)
        {
            lock (this)
            {
                long t = Stopwatch.GetTimestamp();
                inner.Commit(batch);
                Ticks += Stopwatch.GetTimestamp() - t; Commits++; Records += batch.Count; Largest = Math.Max(Largest, batch.Count);
            }
        }
        public override string ToString() => $"{Commits} commits, {Records} records, largest {Largest}, {Stopwatch.GetElapsedTime(0, Ticks).TotalSeconds:F1} s in the index";
    }

    void Line(string s) => output.WriteLine(s);
    static double Mb(long bytes) => Math.Round(bytes / 1048576.0);

    static List<object?[]> Rows(string db, string sql)
    {
        using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        c.Open();
        using var k = c.CreateCommand();
        k.CommandText = sql;
        using var r = k.ExecuteReader();
        var l = new List<object?[]>();
        while (r.Read()) { var v = new object?[r.FieldCount]; for (int i = 0; i < v.Length; i++) v[i] = r.IsDBNull(i) ? null : r.GetValue(i); l.Add(v); }
        return l;
    }

    /// <summary>"tokens_used" of Codex against the sum of the index. They differ for inherited history, for counters that started again and for split threads.</summary>
    void CompareTokens(string db)
    {
        var sums = Rows(db, "SELECT c.source_id, c.kind, sum(u.input+u.cache_write+u.cache_read+u.output) FROM usage u JOIN conversation c ON c.id=u.conversation_id GROUP BY 1").ToDictionary(r => (string)r[0]!, r => (long)r[2]!);
        var home = new CodexHome(AgentPaths.Current);
        var (threads, _) = ForeignDb.Read(home.StateDb!, c => CodexTables.ReadThreads(c, since: null));
        foreach (var g in threads.GroupBy(t => (t.Kind, t.IsSplit)).OrderBy(g => g.Key))
        {
            var d = g.Select(t => (t.Tokens, Own: sums.GetValueOrDefault(t.Id))).ToList();
            Line($"tokens {g.Key}: threads {d.Count}, equal {d.Count(x => x.Tokens == x.Own)}, index has less {d.Count(x => x.Own < x.Tokens)} ({d.Sum(x => Math.Max(0, x.Tokens - x.Own)) / 1e6:F0} M), more {d.Count(x => x.Own > x.Tokens)} ({d.Sum(x => Math.Max(0, x.Own - x.Tokens)) / 1e6:F0} M), Codex total {d.Sum(x => x.Tokens) / 1e9:F2} billion");
        }
    }

    void Print(string db, string title, string sql) => Line(title + ": " + string.Join("; ", Rows(db, sql).Select(r => string.Join(" ", r))));

    [Fact(Explicit = true)]
    public async Task First_and_second_sync()
    {
        using var dir = new TestFolder();
        var source = new CodexSource(AgentPaths.Current);
        Assert.True(source.Probe().Found);
        string db = dir["index.db"];
        var process = Process.GetCurrentProcess();
        using (var store = new IndexStore(db))
        {
            var index = new TimedIndex(store.ForAgent(AgentIds.Codex));
            long first = 0;
            var time = Stopwatch.StartNew();
            store.ConversationsChanged += _ => Interlocked.CompareExchange(ref first, time.ElapsedMilliseconds, 0);
            await source.SyncAsync(index, SyncRequest.Everything, new Watch(this, time), TestContext.Current.CancellationToken);
            process.Refresh();
            Line($"first sync {time.Elapsed.TotalSeconds:F1} s, first records after {first} ms, processor {process.TotalProcessorTime.TotalSeconds:F1} s, peak working set {Mb(process.PeakWorkingSet64)} MB");
            Line(index.ToString());
            for (int i = 0; i < 3; i++)
            {
                long version = store.Version;
                time.Restart();
                await source.SyncAsync(index, SyncRequest.Everything, null, TestContext.Current.CancellationToken);
                Line($"sync again, full: {time.ElapsedMilliseconds} ms, commits {store.Version - version}");
                version = store.Version;
                time.Restart();
                await source.SyncAsync(index, new(false, [], [source.PolledFiles[0]]), null, TestContext.Current.CancellationToken);
                Line($"sync again, one changed file: {time.ElapsedMilliseconds} ms, commits {store.Version - version}");
            }
            time.Restart();
            Line($"live sessions {source.GetLiveSessions().Count}, {time.ElapsedMilliseconds} ms");
            var t = store.GetAgentTotals(DateTimeOffset.UtcNow).Single();
            Line($"visible conversations {t.Conversations}, subagents {t.Subagents}, last 7 days {t.ActiveLast7Days}, tokens {t.Tokens.Total / 1e9:F2} billion, last 7 days {t.TokensLast7Days.Total / 1e9:F2} billion, not recorded {t.TokensNotRecorded}");
            Line($"quota: {string.Join(", ", t.Quota.Select(q => $"{q.Window} {q.UsedPercent}% reset {q.ResetsAt:u} as of {q.AsOf:u}"))}");
        }
        Line($"index {Mb(new FileInfo(db).Length)} MB");
        Print(db, "conversations by kind", "SELECT kind, count(*), sum(user_count), sum(assistant_count), sum(title IS NULL), sum(folder IS NULL), sum(branch IS NULL) FROM conversation GROUP BY 1");
        Print(db, "messages by role", "SELECT role, count(*), sum(length(text))/1000000 || ' M characters' FROM message GROUP BY 1");
        Print(db, "git actions by verb (total, dynamic, confirmed, ok)", "SELECT verb, count(*), sum(is_dynamic), sum(confirmed), sum(succeeded) FROM git_action GROUP BY 1");
        Print(db, "paths by use (rows, count)", "SELECT use, count(*), sum(count) FROM path_use GROUP BY 1");
        Print(db, "commit claims, worktrees, pull requests, cursors", "SELECT (SELECT count(*) FROM commit_claim), (SELECT count(*) FROM agent_worktree), (SELECT count(*) FROM pull_request), (SELECT count(*) FROM file_cursor)");
        Print(db, "branch links by relation", "SELECT relation, count(*) FROM branch_link GROUP BY 1");
        Print(db, "token coverage", "SELECT kind, tokens, count(*) FROM conversation GROUP BY 1, 2");
        // Wrappers that are not known yet would start with a tag or a heading. A pasted text can do this too.
        Print(db, "user messages that start with a tag, with a heading", "SELECT sum(text GLOB '<[a-z]*'), sum(text GLOB '#* [A-Z]*:*') FROM message WHERE role=0");
        Print(db, "longest message, messages over 100,000 characters", "SELECT max(length(text)), sum(length(text)>100000) FROM message");
        int Logins(string sql) => Rows(db, sql).Count(r => CodexText.WithoutLogins((string)r[0]!) != (string)r[0]!);
        Line($"tool texts with a login in a web address {Logins("SELECT text FROM message WHERE role=2 AND text LIKE '%://%@%'")}, git commands {Logins("SELECT command FROM git_action WHERE command LIKE '%://%@%'")}");
        Print(db, "conversations with a note", "SELECT note, count(*) FROM conversation WHERE note IS NOT NULL GROUP BY 1");
        var plain = Directory.EnumerateFiles(new CodexHome(AgentPaths.Current).Sessions, "rollout-*.jsonl", SearchOption.AllDirectories).ToList();
        Line($"plain rollout files {plain.Count}, with an open turn at the end {plain.Count(CodexRollout.IsTurnOpen)}");
        CompareTokens(db);
        Print(db, "tokens in billions by kind (input, cached, output, total)", "SELECT c.kind, round(sum(input)/1e9,2), round(sum(cache_read)/1e9,2), round(sum(output)/1e9,2), round(sum(input+cache_write+cache_read+output)/1e9,2), count(*) FROM usage u JOIN conversation c ON c.id=u.conversation_id GROUP BY 1");
    }
}
