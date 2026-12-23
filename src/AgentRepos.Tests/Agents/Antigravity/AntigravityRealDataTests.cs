using System.Diagnostics;
using AgentRepos.Core.Agents;
using AgentRepos.Core.Agents.Antigravity;
using AgentRepos.Core.Model;
using AgentRepos.Core.Storage;
using Microsoft.Data.Sqlite;

namespace AgentRepos.Tests.Agents.Antigravity;

/// <summary>
/// Reads the data of this computer and prints counts and times only. AGENTREPOS_CHECK_ROOT is the folder for the new index.
/// Run: dotnet run ... -- -explicit only -class "AgentRepos.Tests.Agents.Antigravity.AntigravityRealDataTests" -showLiveOutput
/// </summary>
public class AntigravityRealDataTests(ITestOutputHelper output)
{
    /// <summary>The summary databases are left out: Antigravity opens and closes them all the time while it runs.</summary>
    static HashSet<string> SideFiles() => [.. ((string[])["antigravity", "antigravity-cli", "antigravity-ide"]).Select(s => Path.Combine(AgentPaths.Current.UserProfile, ".gemini", s, "conversations"))
        .Where(Directory.Exists).SelectMany(Directory.EnumerateFiles).Where(f => f.EndsWith("-wal", StringComparison.Ordinal) || f.EndsWith("-shm", StringComparison.Ordinal))];

    [Fact(Explicit = true)]
    public async Task First_and_second_sync()
    {
        var root = Environment.GetEnvironmentVariable("AGENTREPOS_CHECK_ROOT") is { Length: > 0 } r ? r : Path.Combine(AppContext.BaseDirectory, "check");
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, $"index-{DateTime.Now:yyyyMMdd-HHmmss}.db");
        var source = new AntigravitySource(AgentPaths.Current);
        if (!source.Probe().Found) { output.WriteLine("No data."); return; }
        var before = SideFiles();
        using (var store = new IndexStore(path))
        {
            var index = new TimedIndex(store.ForAgent(AgentIds.Antigravity));
            var ct = TestContext.Current.CancellationToken;
            var watch = Stopwatch.StartNew();
            int commits = 0;
            store.ConversationsChanged += _ => { if (Interlocked.Increment(ref commits) is 1 or 2) output.WriteLine($"commit {commits} after {watch.ElapsedMilliseconds} ms"); };
            long allocated = GC.GetTotalAllocatedBytes();
            await source.SyncAsync(index, SyncRequest.Everything, null, ct);
            output.WriteLine($"first sync {watch.Elapsed.TotalSeconds:f1} s, {commits} commits, allocated {(GC.GetTotalAllocatedBytes() - allocated) >> 20} MB, peak working set {Process.GetCurrentProcess().PeakWorkingSet64 >> 20} MB");
            output.WriteLine($"time in commits {TimeSpan.FromTicks(index.Ticks).TotalSeconds:f1} s");
            var version = store.Version;
            foreach (var name in (string[])["second sync", "third sync"])
            {
                watch.Restart();
                await source.SyncAsync(index, SyncRequest.Everything, null, ct);
                output.WriteLine($"{name} {watch.Elapsed.TotalMilliseconds:f0} ms, changed: {store.Version != version}");
            }
            watch.Restart();
            await new AntigravitySource(AgentPaths.Current).SyncAsync(index, SyncRequest.Everything, null, ct);
            output.WriteLine($"sync after a restart {watch.Elapsed.TotalMilliseconds:f0} ms, changed: {store.Version != version}");
            var largest = index.GetCursors(AgentPaths.Current.UserProfile).Values.MaxBy(c => c.Size)!;
            index.Commit(new() { Cursors = { largest with { Size = -1 } } });
            watch.Restart();
            await source.SyncAsync(index, new(false, [], [largest.Path + "-wal"]), null, ct);
            output.WriteLine($"one changed conversation of {largest.Size >> 20} MB without new steps {watch.Elapsed.TotalMilliseconds:f0} ms");
            foreach (var name in (string[])["first", "next"]) { watch.Restart(); int n = source.GetLiveSessions().Count; output.WriteLine($"live sessions {n}, {name} call {watch.Elapsed.TotalMilliseconds:f1} ms"); }
            watch.Restart();
            output.WriteLine($"polled files {source.PolledFiles.Count}, {watch.Elapsed.TotalMilliseconds:f1} ms");
            var t = store.GetAgentTotals(DateTimeOffset.UtcNow).Single();
            output.WriteLine($"conversations {t.Conversations}, subagents {t.Subagents}, tokens not recorded {t.TokensNotRecorded}, quota readings {t.Quota.Count}, quota reset known {t.Quota.Count(q => q.ResetsAt is not null)}");
            output.WriteLine($"tokens: input {t.Tokens.Input}, cache read {t.Tokens.CacheRead}, cache write {t.Tokens.CacheWrite}, output {t.Tokens.Output}");
        }
        var created = SideFiles().Except(before).Count();
        output.WriteLine($"side files of conversations before {before.Count}, created {created}");
        Counts(path);
        output.WriteLine($"index size {new FileInfo(path).Length >> 20} MB");
        Assert.Equal(0, created);
    }

    /// <summary>Tells how much of the time the index needs. Commits run one at a time.</summary>
    sealed class TimedIndex(IAgentIndex inner) : IAgentIndex
    {
        readonly Lock _lock = new();
        public long Ticks { get; private set; }        public FileCursor? GetCursor(string path) => inner.GetCursor(path);
        public IReadOnlyDictionary<string, FileCursor> GetCursors(string pathPrefix) => inner.GetCursors(pathPrefix);
        public string? GetState(string key) => inner.GetState(key);
        public void Commit(ImportBatch batch)
        {
            lock (_lock)
            {
                long start = Stopwatch.GetTimestamp();
                inner.Commit(batch);
                Ticks += Stopwatch.GetElapsedTime(start).Ticks;            }
        }
    }

    void Counts(string path)
    {
        using var c = new SqliteConnection($"Data Source={path};Pooling=False;Mode=ReadOnly");
        c.Open();
        foreach (var (name, sql) in ((string, string)[])[
            ("all conversations", "SELECT count(*) FROM conversation"), ("with a title", "SELECT count(*) FROM conversation WHERE title IS NOT NULL"), ("with a folder", "SELECT count(*) FROM conversation WHERE folder IS NOT NULL"),
            ("with a branch", "SELECT count(*) FROM conversation WHERE branch IS NOT NULL"), ("with a model", "SELECT count(*) FROM conversation WHERE model IS NOT NULL"), ("with a start time", "SELECT count(*) FROM conversation WHERE started_ms IS NOT NULL"),
            ("archived", "SELECT count(*) FROM conversation WHERE archived=1"), ("with a note", "SELECT count(*) FROM conversation WHERE note IS NOT NULL"),
            ("with a note and text", "SELECT count(*) FROM conversation c WHERE note IS NOT NULL AND EXISTS(SELECT 1 FROM message WHERE conversation_id=c.id)"),
            ("messages by role (user, assistant, tool, notice)", "SELECT group_concat(n, ', ') FROM (SELECT count(*) AS n FROM message GROUP BY role ORDER BY role)"),
            ("tool messages without argument", "SELECT count(*) FROM message WHERE role=2 AND instr(text, ':')=0"), ("shell calls without command", "SELECT count(*) FROM message WHERE role=2 AND text='run_command'"),
            ("usage rows", "SELECT count(*) FROM usage"), ("usage rows without model", "SELECT count(*) FROM usage WHERE model IS NULL"), ("models", "SELECT count(DISTINCT model) FROM usage"),
            ("path uses (folders, edited files)", "SELECT group_concat(n, ', ') FROM (SELECT count(*) AS n FROM path_use GROUP BY use ORDER BY use)"), ("edits", "SELECT sum(count) FROM path_use WHERE use=1"),
            ("git actions by verb", "SELECT group_concat(verb || '=' || n, ', ') FROM (SELECT verb, count(*) AS n FROM git_action GROUP BY verb)"),
            ("branch or worktree actions confirmed by git", "SELECT count(*) FROM git_action WHERE verb<2 AND confirmed=1"), ("git actions failed, ok, unknown", "SELECT sum(succeeded=0) || ', ' || sum(succeeded=1) || ', ' || sum(succeeded IS NULL) FROM git_action"),
            ("commit claims, distinct commits", "SELECT count(*) || ', ' || count(DISTINCT sha) FROM commit_claim"), ("commits without branch", "SELECT count(*) FROM commit_claim WHERE branch IS NULL"),
            ("branch links", "SELECT count(*) FROM branch_link"), ("agent worktrees", "SELECT count(*) FROM agent_worktree"), ("pull requests", "SELECT count(DISTINCT url) FROM pull_request"), ("cursors", "SELECT count(*) FROM file_cursor")])
        {
            using var k = c.CreateCommand();
            k.CommandText = sql;
            output.WriteLine($"{name}: {k.ExecuteScalar()}");
        }
    }
}
