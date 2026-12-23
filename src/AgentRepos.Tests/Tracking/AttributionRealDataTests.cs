using System.Buffers;
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentRepos.Core;
using AgentRepos.Core.Agents;
using AgentRepos.Core.Git;
using AgentRepos.Core.Model;
using AgentRepos.Core.Storage;
using AgentRepos.Core.Tracking;

namespace AgentRepos.Tests.Tracking;

/// <summary>
/// Checks the attribution with the data of this computer. AGENTREPOS_ATTRIBUTION_DATA is the folder with the extracts of the research scripts
/// (gitstate.json, final.json, codex.jsonl, other.jsonl, gitout.jsonl, paths.jsonl). The transcripts of Claude are read from their own place.
/// Prints only numbers.
/// </summary>
public sealed class AttributionRealDataTests(ITestOutputHelper output)
{
    internal static readonly string? Data = Environment.GetEnvironmentVariable("AGENTREPOS_ATTRIBUTION_DATA");

    [Fact(Explicit = true)]
    public void Levels_and_precision_on_this_computer()
    {
        Assert.SkipWhen(string.IsNullOrEmpty(Data), "AGENTREPOS_ATTRIBUTION_DATA is not set.");
        using var dir = new TestFolder();
        using var store = new IndexStore(dir["index.db"]);
        var clock = Stopwatch.StartNew();
        int claude = ImportClaude(store);
        output.WriteLine($"Claude calls {claude}, {clock.Elapsed.TotalSeconds:0.0} s");
        clock.Restart();
        ImportExtracts(store);
        output.WriteLine($"extracts {clock.Elapsed.TotalSeconds:0.0} s, ref actions {store.GetRefActions().Count}");

        var truth = new Dictionary<(string, string), (string? Proven, string? Best)>();
        using (var doc = Open("final.json"))
            foreach (var r in doc.RootElement.EnumerateArray())
                truth[(Text(r, "repo")!, Text(r, "b")!)] = (Number(r, "lv") == 2 ? Text(r, "ag") : null, Text(r, "agent") is { } best ? CommitOwners.AgentOfAuthor(best.Split(',')[^1]) ?? best : null);

        var levels = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var agents = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var codes = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var check = new SortedDictionary<string, int>(StringComparer.Ordinal);
        void Count(SortedDictionary<string, int> d, string k) => d[k] = d.GetValueOrDefault(k) + 1;
        double slowest = 0, sum = 0; string size = "";
        var attributor = new Attributor();
        using var state = Open("gitstate.json");
        foreach (var g in state.RootElement.EnumerateArray())
        {
            var (snapshot, commits) = Snapshot(g);
            clock.Restart();
            var a = attributor.Attribute(snapshot, commits, store);
            sum += clock.Elapsed.TotalMilliseconds;
            if (clock.Elapsed.TotalMilliseconds > slowest) { slowest = clock.Elapsed.TotalMilliseconds; size = $"{snapshot.Branches.Count} branches, {snapshot.Worktrees.Count} worktrees, {commits.Count} commits"; }
            var repo = Path.GetFileName(snapshot.Path);
            foreach (var b in snapshot.Branches)
            {
                if (b.IsLocalBranch || !truth.TryGetValue((repo, b.Name), out var t)) continue;
                var x = a.GetValueOrDefault(b.Key);
                var level = x?.Creator?.Level ?? ClaimLevel.Unknown;
                Count(levels, "branch " + level + (x?.RunnerUp is null ? "" : " disputed"));
                if (x?.Creator is { } c) Count(agents, c.Agent);
                if (x?.Evidence is { } e) foreach (var l in e.Where(l => l.IsCreatorEvidence)) Count(codes, l.Code + ":" + l.Points);
                if (t.Proven is not null) Count(check, "proven, " + level + ": " + (x?.Creator is null ? "none" : x.Creator.Agent == t.Proven ? "same" : x.RunnerUp?.Agent == t.Proven ? "second" : "DIFFERENT"));
                if (x?.Creator is { } y && t.Best is not null) Count(check, "best answer of the research: " + (y.Agent == t.Best || x.RunnerUp?.Agent == t.Best ? "same" : "different"));
                if (x?.Contributors.Count > 0) Count(levels, "branch with workers");
            }
            foreach (var w in snapshot.Worktrees.Where(w => !w.IsMain))
            {
                var x = a.GetValueOrDefault(w.Key);
                Count(levels, "worktree " + (x?.Creator?.Level ?? ClaimLevel.Unknown) + (x?.RunnerUp is null ? "" : " disputed"));
                if (x?.Contributors.Count > 0) Count(levels, "worktree with workers");
            }
        }
        foreach (var d in (SortedDictionary<string, int>[])[levels, agents, codes, check]) output.WriteLine(string.Join(", ", d.Select(x => x.Key + " = " + x.Value)));
        output.WriteLine($"all repositories {sum:0} ms, slowest {slowest:0} ms ({size}), memory {Environment.WorkingSet >> 20} MB");
        Assert.True(slowest < 1000);
    }

    // ---------- git state ----------

    internal static (RepoSnapshot Snapshot, List<CommitInfo> Commits) Snapshot(JsonElement g)
    {
        string path = Text(g, "dir")!;
        var locals = g.GetProperty("bases").EnumerateArray().Select(x => x.GetString()!).Where(x => x.StartsWith("refs/heads/")).Select(x => x[11..]).ToList();
        var worktrees = new List<WorktreeInfo>();
        foreach (var w in g.GetProperty("wt").EnumerateArray())
        {
            var adm = w.TryGetProperty("adm", out var ad) && ad.ValueKind == JsonValueKind.Object ? ad : default;
            bool main = worktrees.Count == 0;
            DateTimeOffset? born = main || adm.ValueKind != JsonValueKind.Object ? null
                : Birth(adm.GetProperty("log")) ?? DateTimeOffset.FromUnixTimeMilliseconds((long)(adm.GetProperty("birth").GetDouble() * 1000));
            worktrees.Add(new()
            {
                Id = main ? "" : adm.ValueKind == JsonValueKind.Object ? Text(adm, "id")! : "?" + worktrees.Count, Path = Text(w, "path")!, IsMain = main, Head = Text(w, "head") ?? "",
                Branch = Text(w, "branch") is { Length: > 0 } b ? b : null, CreatedAt = born, CreatedSource = born is null ? DateSource.Unknown : DateSource.WorktreeFolder
            });
        }
        var branches = new List<BranchInfo>();
        foreach (var p in g.GetProperty("branches").EnumerateObject())
        {
            var b = p.Value;
            if (b.TryGetProperty("cfgOnly", out _)) continue;
            var log = b.GetProperty("reflog");
            var worktree = worktrees.FirstOrDefault(w => w.Branch == p.Name);
            var born = Birth(log); var source = born is null ? DateSource.Unknown : DateSource.Reflog;
            if (born is null && worktree is { IsMain: false, CreatedAt: { } c }) { born = c; source = DateSource.WorktreeFolder; }
            var from = log.TryGetProperty("first", out var f) && Text(f, "m") is { } m && m.StartsWith("branch: Created from ") ? m[21..] : null;
            branches.Add(new()
            {
                Name = p.Name, Tip = Text(b, "oid")!, TipDate = DateTimeOffset.FromUnixTimeSeconds(Number(b, "cd")), TipAuthor = Text(b, "an") ?? "", WorktreeId = worktree?.Id,
                Ahead = b.GetProperty("ab").EnumerateObject().Select(x => x.Value[0].GetInt32()).DefaultIfEmpty(0).Min(), Merge = locals.Contains(p.Name) ? MergeState.Integration : MergeState.NotMerged,
                CreatedAt = born, CreatedSource = source, CreatedFrom = from,
                FormerNames = log.TryGetProperty("ren", out var ren) ? [.. ren.EnumerateArray().Select(x => Regex.Match(Text(x, "m") ?? "", "^Branch: renamed refs/heads/(.+) to refs/heads/")).Where(x => x.Success).Select(x => x.Groups[1].Value)] : []
            });
        }
        return (new() { RepoId = path, Path = path, State = RepoState.Ok, LocalBranches = locals, Branches = branches, Worktrees = worktrees }, OpenCommits(path, g));
    }

    static DateTimeOffset? Birth(JsonElement log) =>
        log.TryGetProperty("zero", out var z) && z.GetBoolean() ? DateTimeOffset.FromUnixTimeSeconds(Number(log.GetProperty("first"), "t")) : null;

    /// <summary>Reads the parents of the commits, which the extract does not have.</summary>
    static List<CommitInfo> OpenCommits(string repo, JsonElement g)
    {
        var l = new List<CommitInfo>();
        foreach (var line in Git(repo, ["log", "--branches", "--format=%H%x1f%P%x1f%at%x1f%ct%x1f%an%x1f%(trailers:key=Co-authored-by,valueonly,separator=%x3B)", "--not", .. g.GetProperty("bases").EnumerateArray().Select(x => x.GetString()!)]).Split('\n'))
        {
            var x = line.Split((char)31);
            if (x.Length == 6) l.Add(new(x[0], x[1].Split(' ', StringSplitOptions.RemoveEmptyEntries), DateTimeOffset.FromUnixTimeSeconds(long.Parse(x[2])), DateTimeOffset.FromUnixTimeSeconds(long.Parse(x[3])), x[4], "", "", x[5]));
        }
        return l;
    }

    /// <summary>Read-only: git takes no locks, writes no index and does not use the network.</summary>
    internal static string Git(string repo, params string[] args)
    {
        var start = new ProcessStartInfo("git") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true, StandardOutputEncoding = System.Text.Encoding.UTF8 };
        foreach (var a in (string[])["--no-optional-locks", "-c", "core.fsmonitor=false", "-C", repo, .. args]) start.ArgumentList.Add(a);
        start.Environment["GIT_OPTIONAL_LOCKS"] = "0"; start.Environment["GIT_NO_LAZY_FETCH"] = "1"; start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        using var p = Process.Start(start)!;
        var errors = p.StandardError.ReadToEndAsync();
        var text = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return text;
    }

    // ---------- agents ----------

    sealed record Call(string Session, string Id, string Command, string? Folder, DateTimeOffset? At) { public DateTimeOffset? End; public bool? Ok; public string? Output; }

    /// <summary>All shell calls with git of all Claude transcripts, with the same rules as the reader: folder, time, answer of git.</summary>
    static int ImportClaude(IndexStore store)
    {
        var root = Path.Combine(AgentPaths.Current.UserProfile, ".claude", "projects");
        var calls = new System.Collections.Concurrent.ConcurrentDictionary<string, Call>();
        Parallel.ForEach(Directory.EnumerateFiles(root, "*.jsonl", SearchOption.AllDirectories).OrderByDescending(f => new FileInfo(f).Length), new ParallelOptions { MaxDegreeOfParallelism = 10 }, file =>
        {
            // <project>/<session>.jsonl or <project>/<session>/subagents/...
            var session = Path.GetRelativePath(root, file).Split('\\', '/') is { Length: > 1 } p ? Path.GetFileNameWithoutExtension(p[1]) : "?";
            var open = new Dictionary<string, Call>();
            // Calls made inside a script tool. Their own rows are written when the script ends, so the real times come from the "host-row" lines,
            // or from the script when an older version did not write such lines.
            var host = new Dictionary<string, (DateTimeOffset? Start, DateTimeOffset? End)>();
            var scripts = new Dictionary<string, DateTimeOffset?>();
            ReadLines(file, line =>
            {
                bool git = line.IndexOf("git"u8) >= 0, call = line.IndexOf("\"tool_use\""u8) >= 0;
                bool script = call && line.IndexOf("\"REPL\""u8) >= 0, result = (open.Count > 0 || host.Count > 0) && line.IndexOf("\"tool_use_id\""u8) >= 0;
                if (!(call && git) && !script && !result) return;
                try
                {
                    var reader = new Utf8JsonReader(line);
                    using var doc = JsonDocument.ParseValue(ref reader);
                    var o = doc.RootElement;
                    DateTimeOffset? at = Text(o, "timestamp") is { } s && DateTimeOffset.TryParse(s, out var x) ? x : null;
                    if (Text(o, "type") == "host-row" && o.TryGetProperty("block", out var h))
                    {
                        if (Text(h, "type") == "tool_use" && Text(h, "id") is { } hid) host.TryAdd(hid, (at, null));
                        else if (Text(h, "tool_use_id") is { } rid && host.TryGetValue(rid, out var started)) host[rid] = (started.Start, at);
                        return;
                    }
                    // "api-request-blob" lines repeat the messages without a time.
                    if (Text(o, "type") is not ("assistant" or "user") || !o.TryGetProperty("message", out var m) || m.ValueKind != JsonValueKind.Object || !m.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array) return;
                    foreach (var c in content.EnumerateArray())
                        if (Text(c, "type") == "tool_use" && Text(c, "id") is { } id)
                        {
                            if (Text(c, "name") == "REPL") scripts.TryAdd(id, at);
                            if (!c.TryGetProperty("input", out var input) || (Text(input, "command") ?? Text(input, "code")) is not { } command || !GitCommandParser.MayContain(command)) continue;
                            DateTimeOffset? start = at, end = null;
                            if (Text(o, "ranByToolUseId") is { } outer) (start, end) = host.TryGetValue(id, out var real) ? (real.Start, real.End ?? at) : (scripts.GetValueOrDefault(outer) ?? at, at);
                            var made = new Call(session, id, command, Text(o, "cwd"), start) { End = end };
                            // Resumed sessions copy old records. The earliest copy is the original.
                            open[id] = calls.AddOrUpdate(id, made, (_, old) => old.At <= start ? old : made);
                        }
                        else if (Text(c, "type") == "tool_result" && Text(c, "tool_use_id") is { } done && open.Remove(done, out var k))
                        {
                            k.End ??= at; k.Ok = !(c.TryGetProperty("is_error", out var e) && e.ValueKind == JsonValueKind.True);
                            if (c.TryGetProperty("content", out var t)) k.Output = t.ValueKind == JsonValueKind.String ? t.GetString() : t.ValueKind == JsonValueKind.Array ? string.Join('\n', t.EnumerateArray().Select(y => Text(y, "text"))) : null;
                        }
                }
                catch (Exception e) when (e is JsonException or InvalidOperationException) { }
            });
        });
        var b = new ImportBatch();
        foreach (var c in calls.Values) GitFacts.Add(b, c.Session, c.Id, c.Command, c.Folder, c.At, c.End, c.Ok, c.Output);
        store.ForAgent(AgentIds.Claude).Commit(b);
        return calls.Count;
    }

    delegate void LineAction(ReadOnlySpan<byte> line);

    static void ReadLines(string file, LineAction use)
    {
        using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);
        var buffer = ArrayPool<byte>.Shared.Rent(1 << 20);
        int have = 0;
        while (true)
        {
            if (have == buffer.Length) { var bigger = ArrayPool<byte>.Shared.Rent(buffer.Length * 2); buffer.AsSpan(0, have).CopyTo(bigger); ArrayPool<byte>.Shared.Return(buffer); buffer = bigger; }
            int n = fs.Read(buffer, have, buffer.Length - have);
            if (n == 0) break;
            have += n;
            int start = 0;
            for (int i; (i = buffer.AsSpan(start, have - start).IndexOf((byte)'\n')) >= 0; start += i + 1) if (i > 1) use(buffer.AsSpan(start, i));
            buffer.AsSpan(start, have - start).CopyTo(buffer);
            have -= start;
        }
        ArrayPool<byte>.Shared.Return(buffer);
    }

    static void ImportExtracts(IndexStore store)
    {
        var batches = new Dictionary<string, ImportBatch>();
        ImportBatch For(string agent) => batches.TryGetValue(agent, out var b) ? b : batches[agent] = new();
        // git's own answers, per session
        var answers = new Dictionary<(string, string), List<(DateTimeOffset At, string Branch)>>();
        foreach (var o in Lines("gitout.jsonl"))
        {
            string agent = o[0].GetString()!, session = o[1].GetString()!, kind = o[2].GetString()!, branch = o[3].GetString()!, x = o[4].GetString()!;
            DateTimeOffset? at = DateTimeOffset.TryParse(o[5].GetString(), out var t) ? t : null;
            if (agent == AgentIds.Claude) continue;
            if (kind == "C") For(agent).Commits.Add(new(session, x, branch, null, at));
            else if (at is { } time && (kind == "S" || kind == "W" && x is "new branch" or "resetting branch"))
            {
                if (!answers.TryGetValue((agent, session), out var l)) answers[(agent, session)] = l = [];
                l.Add((time, branch));
            }
        }
        void Calls(string agent, string session, string id, JsonElement c, string? folder, DateTimeOffset? start, DateTimeOffset? end, bool? ok)
        {
            var b = For(agent);
            var known = answers.GetValueOrDefault((agent, session))?.Where(a => start is { } s && a.At >= s && a.At <= (end ?? s.AddMinutes(1)).AddSeconds(5)).Select(a => a.Branch).ToHashSet() ?? [];
            int n = 0;
            foreach (var seg in c.GetProperty("segs").EnumerateArray())
                foreach (var g in GitCommandParser.Parse("git " + seg.GetString()))
                {
                    bool confirmed = g.Branch is not null && known.Remove(g.Branch);
                    b.GitActions.Add(new(session, id + "#" + n++, g.Verb, g.Branch, g.Path is { } p && !p.Contains('$') ? p : folder, folder, start, end, confirmed ? true : ok, g.IsDynamic, confirmed, g.Text));
                }
            foreach (var k in known) b.GitActions.Add(new(session, id + "#" + n++, GitVerb.BranchCreate, k, null, folder, start, end, true, false, true, "git: new branch"));
            if (n == 0 && c.GetProperty("cr").GetBoolean()) b.GitActions.Add(new(session, id + "#" + n++, GitVerb.WorktreeAdd, null, null, folder, start, end, ok, true, false, "git script"));
            if (c.GetProperty("acts").EnumerateArray().Any(a => a.GetString() == "commit")) b.GitActions.Add(new(session, id + "#" + n, GitVerb.Commit, null, null, folder, start, end, ok, false, false, "git commit"));
        }
        foreach (var r in Lines("codex.jsonl"))
            foreach (var c in r.GetProperty("calls").EnumerateObject())
            {
                DateTimeOffset? start = Number(c.Value, "st") is > 0 and var s ? DateTimeOffset.FromUnixTimeMilliseconds(s) : DateTimeOffset.TryParse(Text(c.Value, "ts"), out var t) ? t : null;
                Calls(AgentIds.Codex, Text(r, "id")!, c.Name, c.Value, Text(c.Value, "cwd") is { Length: > 0 } f ? f : Text(r.GetProperty("meta"), "cwd"), start, Number(c.Value, "en") is > 0 and var e ? DateTimeOffset.FromUnixTimeMilliseconds(e) : null, Number(c.Value, "ec") is 0 ? null : false);
            }
        foreach (var r in Lines("other.jsonl"))
        {
            var agent = Text(r, "ag")!;
            bool cursor = agent == AgentIds.Cursor;
            Calls(agent, Text(r, "sess")!, Text(r, "id")!, r, Text(r, "cwd"), cursor ? Seconds(r, "b0") : DateTimeOffset.TryParse(Text(r, "ts"), out var t) ? t : null, cursor ? Seconds(r, "m1") : null, null);
        }
        foreach (var o in Lines("paths.jsonl"))
            foreach (var p in o[2].EnumerateObject())
                if (p.Value is { ValueKind: JsonValueKind.Array } v && v[1].GetInt32() is > 0 and var n)
                    For(o[0].GetString()!).Paths.Add(new(o[1].GetString()!, p.Name + "/file", PathUse.Edit, DateTimeOffset.TryParse(v[4].GetString(), out var a) ? a : null, DateTimeOffset.TryParse(v[5].GetString(), out var z) ? z : null, n));
        foreach (var (agent, b) in batches) store.ForAgent(agent).Commit(b);
    }

    internal static JsonDocument Open(string name) { using var f = File.OpenRead(Path.Combine(Data!, name)); return JsonDocument.Parse(f); }
    static IEnumerable<JsonElement> Lines(string name) { foreach (var l in File.ReadLines(Path.Combine(Data!, name))) { using var d = JsonDocument.Parse(l); yield return d.RootElement; } }
    static string? Text(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    static long Number(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? (long)v.GetDouble() : 0;
    static DateTimeOffset? Seconds(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? DateTimeOffset.FromUnixTimeMilliseconds((long)(v.GetDouble() * 1000)) : null;
}
