using System.Collections.Concurrent;
using System.Globalization;

namespace AgentRepos.Core.Git;

/// <summary>
/// Is the work of a commit that only a log has still at another place? Only a commit that a ref or a HEAD has now can prove it, with one of these signs:
/// 1. It is the same commit, written again by an amend, a rebase or a cherry-pick: git keeps the author time then, and the title or the parents stay too.
/// 2. It has exactly the same files, for example after "git reset --soft" and a new commit.
/// 3. Later commits change the same files and have at least half of the new lines. The title alone is no proof, because agents use "Fix the tests" again and again.
/// </summary>
public sealed partial class RepoReader
{
    /// <param name="Version">Versions of one commit have the same number.</param>
    /// <param name="Proof">The commits that still have the work. Empty: there is no work to lose. Null: it is lost.</param>
    sealed record Fate(int Version, string[]? Proof);

    /// <param name="Key">The state of the refs, from <see cref="RefFacts"/>.</param>
    /// <param name="Patches">Changes of the lost commits, because these ones are tested again when a ref moves.</param>
    sealed record Fates(string Key, Dictionary<string, Fate> Of, Dictionary<string, CommitText> Texts, Dictionary<string, Dictionary<string, FileChange>> Patches);

    readonly ConcurrentDictionary<string, Fates> _fates = new();

    sealed record CommitText(string Oid, string[] Parents, long Author, long Commit, string Tree, string Mail, string Title);

    /// <param name="merged">Commits that the merge test found in a local branch.</param>
    /// <returns>An answer for each commit in <see cref="RefFacts.Gone"/>. Null: not tested yet.</returns>
    async Task<Fates?> FindFatesAsync(GitLayout at, RefFacts facts, RepoLogs logs, HashSet<string> merged, bool test, CancellationToken ct)
    {
        var id = PathNorm.Key(at.CommonDir); var gone = facts.Gone;
        var known = _fates.GetValueOrDefault(id);
        if (known?.Key == facts.Key) return known;

        // An answer is good as long as a ref has its proof
        var proofs = gone.Keys.Where(c => known?.Of.GetValueOrDefault(c)?.Proof?.Any(facts.OldProofs.Contains) == false).ToDictionary(c => c, c => known!.Of[c].Proof!, StringComparer.Ordinal);
        var texts = known?.Texts.Where(t => gone.ContainsKey(t.Key)).ToDictionary(StringComparer.Ordinal) ?? [];
        List<string> Open() => [.. gone.Keys.Where(c => !proofs.ContainsKey(c) && !merged.Contains(c))];
        var open = Open();
        if (open.Count > 0 && !test) return null;

        var versions = new Versions();
        List<CommitText> kept = [];
        long since = long.MaxValue;
        // A commit that was written again keeps its author time, so its copy can be older than the last version. Then ask one more time.
        for (long start = open.Count == 0 ? since : open.Min(c => gone[c].At); start < since; start = open.Count == 0 ? since : open.Min(c => texts.GetValueOrDefault(c)?.Author ?? since))
        {
            since = start;
            string[] fields = ["log", "--ignore-missing", "--stdin", "--format=%H%x00%P%x00%at%x00%ct%x00%T%x00%ce%x00%s"];
            kept.Clear();
            void Take(string output)
            {
                foreach (var l in output.Split('\n'))
                    if (l.Split('\0') is [var oid, var parents, var author, var commit, var tree, var mail, var title] && long.TryParse(author, CultureInfo.InvariantCulture, out var a) && long.TryParse(commit, CultureInfo.InvariantCulture, out var c)
                        && new CommitText(oid, parents.Split(' ', StringSplitOptions.RemoveEmptyEntries), a, c, tree, mail, title) is var t)
                        if (gone.ContainsKey(oid)) texts[oid] = t; else kept.Add(t);
            }
            static string Lines(IEnumerable<string> oids) => string.Concat(oids.Select(o => o + "\n"));
            Take((await AskAsync(at, [.. fields, "-n", "40000", "--since=" + DateTimeOffset.FromUnixTimeSeconds(Math.Clamp(since, 0, uint.MaxValue)).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture), "--branches", "--remotes", "--tags", "--"],
                Lines(facts.Held.Concat(gone.Keys.Where(c => !texts.ContainsKey(c)))), ct).ConfigureAwait(false)).Out);
            // Wrong times or a very long history can hide some of them
            if (open.Where(c => !texts.ContainsKey(c)).ToList() is { Count: > 0 } hidden) Take((await AskAsync(at, [.. fields, "--no-walk=unsorted", "--"], Lines(hidden), ct).ConfigureAwait(false)).Out);

            foreach (var c in open)
                if (!logs.Made.Contains(c) && texts.TryGetValue(c, out var t) && !logs.Mails.Contains(t.Mail)) proofs[c] = []; // somebody else has it
            foreach (var c in From(gone, logs.Received.Where(logs.IsForeign), [.. logs.Made])) proofs.TryAdd(c, []);
            versions = new(texts.Values, kept, logs.Amended);
            var trees = kept.GroupBy(k => k.Tree).ToDictionary(g => g.Key, g => g.MaxBy(k => k.Commit)!, StringComparer.Ordinal);
            foreach (var c in open)
                if (versions.KeptOf(c) is { } copy) proofs[c] = [copy];
                else if (texts.TryGetValue(c, out var t) && trees.TryGetValue(t.Tree, out var same) && same.Commit >= t.Commit) foreach (var a in From(gone, [c])) proofs.TryAdd(a, [same.Oid]);
            open = Open();
        }
        var patches = open.Count == 0 ? [] : await CompareAsync(at, gone, open, kept, proofs, known?.Patches ?? [], ct).ConfigureAwait(false);

        // What proves one version proves the others
        var of = gone.Keys.ToDictionary(c => c, c => versions.Of(c), StringComparer.Ordinal);
        var byVersion = proofs.Where(p => p.Value.Length > 0).GroupBy(p => of[p.Key]).ToDictionary(g => g.Key, g => g.First().Value);
        return _fates[id] = new(facts.Key, of.ToDictionary(c => c.Key, c => new Fate(c.Value, proofs.GetValueOrDefault(c.Key) ?? byVersion.GetValueOrDefault(c.Value)), StringComparer.Ordinal), texts, patches);
    }

    /// <summary>A question that must not stop the scan. When git fails, the answer is short or empty, and then a commit counts as lost.</summary>
    async Task<GitResult> AskAsync(GitLayout at, string[] args, string stdin, CancellationToken ct)
    {
        // The lines of a very large file say nothing, and each version of it would be in the answer
        var env = new Dictionary<string, string> { ["GIT_CONFIG_COUNT"] = "1", ["GIT_CONFIG_KEY_0"] = "core.bigFileThreshold", ["GIT_CONFIG_VALUE_0"] = "4m" };
        try { return await _git.RunAsync(WorkDir(at), args, stdin, env, background: true, ct: ct).ConfigureAwait(false); }
        catch (TimeoutException x) { return new(-1, "", x.Message); }
    }

    /// <summary>Finds the versions of the same commit.</summary>
    sealed class Versions
    {
        readonly Dictionary<string, int> _index = new(StringComparer.Ordinal);
        readonly List<int> _parent = [];
        readonly Dictionary<int, string> _kept = [];

        public Versions() { }

        public Versions(IReadOnlyCollection<CommitText> gone, IReadOnlyCollection<CommitText> kept, IEnumerable<(string Old, string New)> amended)
        {
            var times = gone.Select(g => g.Author).ToHashSet();
            var all = gone.Concat(kept.Where(k => times.Contains(k.Author))).DistinctBy(c => c.Oid).ToDictionary(c => c.Oid, StringComparer.Ordinal);
            // A script can make two commits with one title in one second. When one is before the other, they are two commits and not two versions.
            var twins = all.Values.Where(c => HasTwin(c, all)).Select(c => (c.Author, c.Title)).ToHashSet();
            foreach (var c in all.Values)
            {
                if (!twins.Contains((c.Author, c.Title))) Join(c.Oid, "title " + c.Author + " " + c.Title);
                Join(c.Oid, "parents " + c.Author + " " + string.Join(' ', c.Parents));
            }
            foreach (var (old, now) in amended) Join(old, now);
            foreach (var k in kept) if (_index.TryGetValue(k.Oid, out int i)) _kept.TryAdd(Root(i), k.Oid);
        }

        static bool HasTwin(CommitText c, Dictionary<string, CommitText> all)
        {
            var todo = new Stack<string>(c.Parents); var seen = new HashSet<string>(StringComparer.Ordinal);
            while (todo.TryPop(out var o))
                if (seen.Add(o) && all.TryGetValue(o, out var p) && p.Author == c.Author) { if (p.Title == c.Title) return true; foreach (var x in p.Parents) todo.Push(x); }
            return false;
        }

        public int Of(string oid) => Root(Index(oid));
        /// <summary>A version that a ref has.</summary>
        public string? KeptOf(string oid) => _index.TryGetValue(oid, out int i) ? _kept.GetValueOrDefault(Root(i)) : null;

        void Join(string a, string b) { int x = Root(Index(a)), y = Root(Index(b)); _parent[x] = y; }
        int Index(string key) { if (!_index.TryGetValue(key, out int i)) { _index[key] = i = _parent.Count; _parent.Add(i); } return i; }
        int Root(int i) { while (_parent[i] != i) i = _parent[i] = _parent[_parent[i]]; return i; }
    }

    // ---------- the lines ----------

    /// <summary>What a commit does with one file. A binary file has no lines, only the id of its new content.</summary>
    internal sealed class FileChange
    {
        public bool IsText { get; set; }
        public string? Blob { get; set; }
        /// <summary>"+text" and "-text" without white space at the ends, and only lines with a letter or a digit.</summary>
        public HashSet<string> Added { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Removed { get; } = new(StringComparer.Ordinal);
        /// <summary>Many rewrites remove the same old lines, so these prove something only when nothing else is there.</summary>
        public HashSet<string> Work => Added.Count > 0 ? Added : Removed;
    }

    /// <summary>
    /// Looks for the lines of the open commits in the later commits. First for all commits of a row together, because work that a later commit of the row
    /// changed again is no loss, and then for each one. Two processes, and one when the changes of the open commits are known.
    /// </summary>
    async Task<Dictionary<string, Dictionary<string, FileChange>>> CompareAsync(GitLayout at, Dictionary<string, GraphCommit> gone, List<string> open, List<CommitText> kept, Dictionary<string, string[]> proofs,
        Dictionary<string, Dictionary<string, FileChange>> known, CancellationToken ct)
    {
        var part = open.OrderByDescending(c => gone[c].At).Take(500).ToDictionary(c => c, c => gone[c], StringComparer.Ordinal);
        var rows = new List<(List<string> Commits, string? Question)>();
        foreach (var head in part.Keys.Except(part.Values.SelectMany(c => c.Parents)))
        {
            var row = From(part, [head]).ToList();
            // Merges of the local branch into the row give more than one start. The newest ones have the older ones in their history.
            var start = row.SelectMany(c => part[c].Parents).Where(p => !part.ContainsKey(p)).Distinct().Take(8).ToList();
            // "commit parent parent": git compares the commit with these ones in place of its parents
            rows.Add((row, row.Count > 1 && start.Count > 0 ? head + " " + string.Join(' ', start) : null));
        }
        var questions = part.Keys.Concat(rows.Select(r => r.Question).OfType<string>()).ToList();
        var patches = known.Where(k => questions.Contains(k.Key)).ToDictionary(StringComparer.Ordinal);
        if (questions.Where(q => !patches.ContainsKey(q)).ToList() is { Count: > 0 } ask)
        {
            var r = await AskAsync(at, [.. PatchArgs, "--"], string.Concat(ask.Select(q => q + "\n")), ct).ConfigureAwait(false);
            var answers = ParsePatches(r.Out);
            // After an error the last one can be cut off
            foreach (var (q, a) in ask.Zip(r.Ok ? answers : answers.SkipLast(1))) if (q.StartsWith(a.Commit, StringComparison.Ordinal)) patches[q] = a.Files;
        }

        var wanted = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var (path, change) in patches.Values.SelectMany(p => p)) { if (!wanted.TryGetValue(path, out var w)) wanted[path] = w = new(StringComparer.Ordinal); w.UnionWith(change.Work); }
        // Windows limits the length of a command line, so a commit with very many files needs more than one process. A file without an answer counts as lost.
        int length = 0;
        var has = new Dictionary<(string Path, string Line), string>();
        foreach (var paths in kept.Count == 0 ? [] : wanted.Keys.Select(w => ":(literal)" + w).GroupBy(p => (length += p.Length + 3) / 20000).Take(10))
            foreach (var (commit, files) in ParsePatches((await AskAsync(at, [.. PatchArgs, "--", .. paths], string.Concat(kept.Select(k => k.Oid + "\n")), ct).ConfigureAwait(false)).Out))
                foreach (var (path, change) in files)
                {
                    has.TryAdd((path, ""), commit);
                    if (change.Blob is not null) has.TryAdd((path, "=" + change.Blob), commit);
                    if (wanted.TryGetValue(path, out var w)) foreach (var l in change.Added.Concat(change.Removed)) if (w.Contains(l)) has.TryAdd((path, l), commit);
                }

        string[]? Find(string question)
        {
            if (!patches.TryGetValue(question, out var files)) return null;
            var proof = new HashSet<string>(StringComparer.Ordinal); int all = 0, found = 0;
            foreach (var (path, change) in files)
            {
                bool Look(string line) { if (!has.TryGetValue((path, line), out var c)) return false; proof.Add(c); return true; }
                int lines = change.Work.Count, there = change.Work.Count(Look);
                if (lines == 0 && (change.IsText || change.Blob is null || IsEmptyFile(change.Blob))) continue; // only white space, or another mode
                if (lines == 0 ? !Look("=" + change.Blob) : !Look("") || lines >= 10 && 2 * there < lines) return null;
                all += lines; found += there;
            }
            return 2 * found >= all ? [.. proof] : null;
        }
        foreach (var (row, question) in rows)
            if (question is not null && Find(question) is { } together) foreach (var c in row) proofs[c] = together;
            else foreach (var c in row) if (Find(c) is { } own) proofs[c] = own;
        return patches;
    }

    /// <summary>A merge shows only the files where it differs from all parents, thus the conflicts that somebody solved.</summary>
    static readonly string[] PatchArgs = ["diff-tree", "--stdin", "--always", "--cc", "-U0", "--root", "--no-renames", "--full-index", "--no-ext-diff", "--no-textconv"];

    static bool IsEmptyFile(string blob) => blob.StartsWith("e69de29bb2d1d6434b8b29ae775ad8c2e48c5391", StringComparison.Ordinal) || blob.StartsWith("473a0f4c3be8a93681a267e3b1e9a7dcda1185436fe141f7749120a303721813", StringComparison.Ordinal);

    /// <summary>The answer of git diff-tree: an id for each commit, and then its files. The columns in front of a line are one for each parent.</summary>
    internal static List<(string Commit, Dictionary<string, FileChange> Files)> ParsePatches(string text)
    {
        var res = new List<(string, Dictionary<string, FileChange> Files)>();
        FileChange? file = null; int columns = 0;
        foreach (var range in text.AsSpan().Split('\n'))
        {
            var l = text.AsSpan(range);
            if (l.Length is 40 or 64 && l.IndexOfAnyExcept(Hex) < 0) { res.Add((l.ToString(), new(StringComparer.Ordinal))); file = null; }
            else if (res.Count == 0) continue;
            else if (l.StartsWith("diff --")) { res[^1].Files[PathOf(l)] = file = new(); columns = 0; }
            else if (file is null) continue;
            else if (l.StartsWith("@@")) { columns = l.IndexOfAnyExcept('@') - 1; file.IsText = true; }
            else if (columns == 0) { if (l.StartsWith("index ") && l.IndexOf("..") is > 0 and var i) file.Blob = l[(i + 2)..].ToString().Split(' ')[0]; }
            else if (l.Length > columns && l[columns..].Trim() is var line && HasWord(line))
                if (l[..columns].IndexOfAnyExcept('+') < 0) file.Added.Add("+" + line.ToString());
                else if (l[..columns].IndexOfAnyExcept('-') < 0) file.Removed.Add("-" + line.ToString());
        }
        return res;
    }

    static readonly System.Buffers.SearchValues<char> Hex = System.Buffers.SearchValues.Create("0123456789abcdef");

    static bool HasWord(ReadOnlySpan<char> line) { foreach (var c in line) if (char.IsLetterOrDigit(c)) return true; return false; }

    /// <summary>"diff --git a/x b/x" or "diff --cc x". Without renames both names are the same.</summary>
    static string PathOf(ReadOnlySpan<char> line)
    {
        if (!line.StartsWith("diff --git ")) return line[(line[7..].IndexOf(' ') + 8)..].ToString();
        var second = line[11..][((line.Length - 11) / 2 + 1)..];
        return second is ['"', ..] ? "\"" + second[3..].ToString() : second[2..].ToString();
    }
}
