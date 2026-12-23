using System.Diagnostics;
using AgentRepos.Core.Agents;
using AgentRepos.Core.Agents.Claude;
using AgentRepos.Core.Model;
using AgentRepos.Core.Storage;
using AgentRepos.Core.Tracking;

namespace AgentRepos.Tests.Agents.Claude;

/// <summary>
/// Reads the real data of this computer into a new index and prints counts and timings, never names or text.
/// Run with: -- -explicit only -class "AgentRepos.Tests.Agents.Claude.ClaudeRealDataTests"
/// AGENTREPOS_REAL_INDEX keeps the index at that path.
/// </summary>
public sealed class ClaudeRealDataTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact(Explicit = true)]
    public async Task Sync_of_the_real_data()
    {
        using var dir = new TestFolder();
        var path = Environment.GetEnvironmentVariable("AGENTREPOS_REAL_INDEX") is { Length: > 0 } p ? p : dir["real.db"];
        Assert.False(File.Exists(path), "The index must be new.");
        var o = TestContext.Current.TestOutputHelper!;
        using var me = Process.GetCurrentProcess();
        using (var store = new IndexStore(path))
        {
            var source = new ClaudeSource(AgentPaths.Current);
            o.WriteLine($"found={source.Probe().Found} live={source.GetLiveSessions().Count}");
            var sw = Stopwatch.StartNew();
            var index = new Meter(store.ForAgent(AgentIds.Claude), sw);
            var cpu = me.TotalProcessorTime;
            await source.SyncAsync(index, SyncRequest.Everything, null, Ct);
            me.Refresh();
            o.WriteLine($"first sync {sw.Elapsed.TotalSeconds:F1} s, cpu {(me.TotalProcessorTime - cpu).TotalSeconds:F1} s, peak working set {me.PeakWorkingSet64 >> 20} MB, {index.Report()}");
            o.WriteLine($"files={source.LastSync.Files} lines={source.LastSync.Lines} bad={source.LastSync.BadLines} bytes={source.LastSync.Bytes / 1e9:F2} GB, index {new FileInfo(path).Length >> 20} MB");
            for (int i = 0; i < 3; i++)
            {
                sw.Restart();
                await source.SyncAsync(index, SyncRequest.Everything, null, Ct);
                o.WriteLine($"next full sync {sw.ElapsedMilliseconds} ms, changed files={source.LastSync.Files} lines={source.LastSync.Lines}");
            }
            var newest = store.GetConversations(new(), 0, 3).Select(c => c.SourcePath!).ToList();
            for (int i = 0; i < 3; i++)
            {
                sw.Restart();
                await source.SyncAsync(index, new(false, [], [newest[i]]), null, Ct);
                o.WriteLine($"sync of one file {sw.ElapsedMilliseconds} ms, lines={source.LastSync.Lines}");
            }
            sw.Restart();
            for (int i = 0; i < 20; i++) source.GetLiveSessions();
            o.WriteLine($"live sessions {sw.Elapsed.TotalMilliseconds / 20:F1} ms");

            var t = store.GetAgentTotals(DateTimeOffset.UtcNow).Single();
            o.WriteLine($"conversations={t.Conversations} subagents={t.Subagents} active7={t.ActiveLast7Days} without tokens={t.TokensNotRecorded}");
            o.WriteLine($"tokens in={t.Tokens.Input / 1e6:F2} M cw={t.Tokens.CacheWrite / 1e9:F2} G cr={t.Tokens.CacheRead / 1e9:F1} G out={t.Tokens.Output / 1e6:F1} M; of these advisor {index.Advisor()}");
            foreach (var q in t.Quota) o.WriteLine($"quota {q.Window} used={q.UsedPercent} reset={q.ResetsAt:u} estimated={q.ResetIsEstimated} reached={q.LimitReached} asof={q.AsOf:u}");
            var actions = store.GetRefActions();
            o.WriteLine("ref actions " + string.Join(", ", actions.GroupBy(a => a.Verb).Select(g => $"{g.Key}={g.Count()}")) + $" confirmed={actions.Count(a => a.Confirmed)} dynamic={actions.Count(a => a.IsDynamic)} without end={actions.Count(a => a.EndedAt is null)}");
            var work = store.GetCommitActions(DateTimeOffset.UnixEpoch, DateTimeOffset.UtcNow);
            o.WriteLine($"commit commands={work.Count(a => a.Verb == GitVerb.Commit)} pushes={work.Count(a => a.Verb == GitVerb.Push)}");
            var trees = store.GetAgentWorktrees();
            o.WriteLine("worktrees " + string.Join(", ", trees.GroupBy(w => w.Registry).Select(g => $"{g.Key}: {g.Count()}")) + $", with deletion date={trees.Count(w => w.DeletionRisk is not null)}, without conversation={trees.Count(w => w.ConversationId is null)}, on disk={trees.Count(w => Directory.Exists(w.PathKey))}");
            o.WriteLine("links " + string.Join(", ", store.GetBranchLinks().GroupBy(l => l.Relation).Select(g => $"{g.Key}={g.Count()}")) + $", pull requests={store.GetPullRequests().Select(r => r.Url).Distinct().Count()}");
            var rows = store.GetConversations(new(), 0, 5000);
            o.WriteLine($"rows={rows.Count} titled={rows.Count(r => r.Title is not null)} folder={rows.Count(r => r.Folder is not null)} branch={rows.Count(r => r.Branch is not null)} archived={rows.Count(r => r.Archived)} noted={rows.Count(r => r.Note is { Length: > 0 })} "
                + $"with prompt={rows.Count(r => r.UserMessages > 0)} prompts={rows.Sum(r => r.UserMessages)} answers={rows.Sum(r => r.AssistantMessages)}");
        }
        o.WriteLine($"closed index {new FileInfo(path).Length >> 20} MB");
    }

    /// <summary>Copies some transcripts into the test folder in pieces, reads after each piece, and compares with reading at once.</summary>
    [Fact(Explicit = true)]
    public async Task Reading_real_files_in_pieces()
    {
        using var f = new ClaudeFixture();
        var random = new Random(7);
        var root = Path.Combine(AgentPaths.Current.UserProfile, ".claude", "projects");
        var files = TranscriptFiles.Walk(root, root).Where(x => x.Length is > 100_000 and < 12_000_000).OrderBy(_ => random.Next()).DistinctBy(x => x.SourceId).Take(150).ToList();
        var parts = files.Select(x =>
        {
            using var s = new FileStream(x.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var b = new byte[x.Length];
            s.ReadExactly(b);
            var target = f.Dir["home/.claude/projects/" + Path.GetRelativePath(root, x.Path)];
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            return (Target: target, Bytes: b, Cuts: Enumerable.Range(0, 11).Select(_ => random.Next(b.Length)).Append(b.Length).Order().ToArray());
        }).ToList();
        for (int i = 0; i < 12; i++)
        {
            foreach (var p in parts) { int from = i == 0 ? 0 : p.Cuts[i - 1]; using var w = new FileStream(p.Target, FileMode.Append); w.Write(p.Bytes, from, p.Cuts[i] - from); }
            await f.Sync();
        }
        using var once = new IndexStore(f.Dir["once.db"]);
        await f.Source.SyncAsync(once.ForAgent(AgentIds.Claude), SyncRequest.Everything, null, Ct);
        List<string> a = ClaudeFixture.Facts(once), b = ClaudeFixture.Facts(f.Store);
        static string Kinds(IEnumerable<string> l) => string.Join(", ", l.GroupBy(x => x.Split(' ')[0]).Select(g => $"{g.Key}={g.Count()}"));
        var missing = Difference(a, b); var extra = Difference(b, a);
        TestContext.Current.TestOutputHelper!.WriteLine($"files={files.Count} bytes={files.Sum(x => x.Length) / 1e6:F0} MB, facts: {Kinds(a)}; only at once: {Kinds(missing)}; only in pieces: {Kinds(extra)}");
        Assert.True(missing.Count == 0 && extra.Count == 0);

        static List<string> Difference(List<string> x, List<string> y)
        {
            var count = y.GroupBy(v => v).ToDictionary(g => g.Key, g => g.Count());
            var l = new List<string>();
            foreach (var v in x) if (count.TryGetValue(v, out var n) && n > 0) count[v] = n - 1; else l.Add(v);
            return l;
        }
    }

    /// <summary>The time without the database.</summary>
    [Fact(Explicit = true)]
    public async Task Reading_alone()
    {
        using var me = Process.GetCurrentProcess();
        var cpu = me.TotalProcessorTime;
        var sw = Stopwatch.StartNew();
        var source = new ClaudeSource(AgentPaths.Current);
        await source.SyncAsync(new Nothing(), SyncRequest.Everything, null, Ct);
        me.Refresh();
        TestContext.Current.TestOutputHelper!.WriteLine($"reading {sw.Elapsed.TotalSeconds:F1} s, cpu {(me.TotalProcessorTime - cpu).TotalSeconds:F1} s, files={source.LastSync.Files} bytes={source.LastSync.Bytes / 1e9:F2} GB, peak working set {me.PeakWorkingSet64 >> 20} MB");
    }

    sealed class Nothing : IAgentIndex
    {
        public FileCursor? GetCursor(string path) => null;
        public IReadOnlyDictionary<string, FileCursor> GetCursors(string prefix) => new Dictionary<string, FileCursor>();
        public string? GetState(string key) => null;
        public void Commit(ImportBatch batch) { }
    }

    /// <summary>Counts what is written and how fast, without keeping it.</summary>
    sealed class Meter(IAgentIndex inner, Stopwatch clock) : IAgentIndex
    {
        readonly Dictionary<string, UsageUpsert> _advisor = [];
        long _records, _messages, _tools, _edits, _claims, _userChars, _agentChars; int _commits; double _first, _commitSeconds;
        public FileCursor? GetCursor(string path) => inner.GetCursor(path);
        public IReadOnlyDictionary<string, FileCursor> GetCursors(string prefix) => inner.GetCursors(prefix);
        public string? GetState(string key) => inner.GetState(key);
        public void Commit(ImportBatch b)
        {
            var t = clock.Elapsed.TotalSeconds;
            inner.Commit(b);
            lock (_advisor)
            {
                _commits++; _records += b.Count; _edits += b.Paths.Where(x => x.Use == PathUse.Edit).Sum(x => x.Count); _claims += b.Commits.Count;
                foreach (var m in b.Messages) { _messages++; if (m.Role == MessageRole.Tool) _tools++; else if (m.Role == MessageRole.User) _userChars += m.Text.Length; else if (m.Role == MessageRole.Assistant) _agentChars += m.Text.Length; }
                if (_first == 0 && b.Messages.Count > 0) _first = clock.Elapsed.TotalSeconds;
                _commitSeconds += clock.Elapsed.TotalSeconds - t;
                foreach (var u in b.Usage) if (u.Key.Contains('#') && (!_advisor.TryGetValue(u.Key, out var a) || a.Output < u.Output)) _advisor[u.Key] = u;
            }
        }
        public string Report() => $"first messages after {_first:F1} s, commits={_commits} ({_commitSeconds:F1} s in all threads), records={_records} messages={_messages} tools={_tools} edits={_edits} claims={_claims} chars user={_userChars / 1e6:F1} M agent={_agentChars / 1e6:F1} M";
        public string Advisor() => $"rows={_advisor.Count} in={_advisor.Values.Sum(u => u.Input) / 1e6:F2} M cw={_advisor.Values.Sum(u => u.CacheWrite) / 1e9:F3} G cr={_advisor.Values.Sum(u => u.CacheRead) / 1e9:F2} G out={_advisor.Values.Sum(u => u.Output) / 1e6:F1} M";
    }
}
