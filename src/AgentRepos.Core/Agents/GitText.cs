using System.Text.RegularExpressions;
using AgentRepos.Core.Model;

namespace AgentRepos.Core.Agents;

/// <param name="Folder">Folder from "git -C" or from a "cd" before the command. Null when the command does not name one.</param>
/// <param name="Text">The git command as written.</param>
public sealed record GitCall(GitVerb Verb, string? Branch, string? Path, string? Folder, bool IsDynamic, string Text);

/// <summary>Finds git actions in the text of a shell tool call (bash or PowerShell, also embedded in a script).</summary>
public static partial class GitCommandParser
{
    [GeneratedRegex("""(?:[^\s"'\x60;|&(),\[\]]+|"[^"\n]*"|'[^'\n]*')+""")] private static partial Regex Token();
    [GeneratedRegex("""\bgit(?:\.exe)?["']?[\s,]+(?<a>[^\n;|&]+)""")] private static partial Regex GitCmd();
    [GeneratedRegex("""(?:^|[\n;&|({])\s*(?:cd|pushd|Set-Location|sl|Push-Location)\s+(?:/d\s+|-LiteralPath\s+|-Path\s+|--\s+)?(?<p>"[^"\n]+"|'[^'\n]+'|[^\s;&|"']+)""", RegexOptions.IgnoreCase)] private static partial Regex Cd();
    static readonly HashSet<string> GlobalWithArg = ["-C", "-c", "--git-dir", "--work-tree", "--namespace"];

    /// <summary>A quick test on raw text, before any parsing.</summary>
    public static bool MayContain(string text) => text.Contains("git", StringComparison.Ordinal);

    public static IEnumerable<GitCall> Parse(string text)
    {
        if (!MayContain(text)) yield break;
        text = text.Replace("\r", "").Replace("\\\n", "  ").Replace("\x60\n", "  ");
        var cds = Cd().Matches(text);
        foreach (Match m in GitCmd().Matches(text))
        {
            var t = Token().Matches(m.Groups["a"].Value).Select(x => x.Value.Trim('"', '\'')).ToList();
            string? folder = null;
            for (int c = cds.Count - 1; c >= 0; c--) if (cds[c].Index < m.Index) { folder = cds[c].Groups["p"].Value.Trim('"', '\''); break; }
            int i = 0;
            while (i < t.Count && t[i].StartsWith('-'))
            {
                if (t[i] == "-C" && i + 1 < t.Count) folder = Join(folder, t[i + 1]);
                i += GlobalWithArg.Contains(t[i]) ? 2 : 1;
            }
            if (i >= t.Count) continue;
            var a = t[(i + 1)..];
            string raw = m.Value.Trim(); if (raw.Length > 1000) raw = raw[..1000]; // the store makes it shorter, after it has hidden secrets
            string? Next(params string[] f) { int k = a.FindIndex(z => f.Contains(z)); return k >= 0 && k + 1 < a.Count ? a[k + 1] : null; }
            GitCall Mk(GitVerb v, string? b, string? p = null) => new(v, b, p, folder, IsVar(b) || IsVar(p), raw);
            switch (t[i])
            {
                case "checkout" when Next("-b", "-B", "--orphan") is { } b: yield return Mk(GitVerb.BranchCreate, b); break;
                case "switch" when Next("-c", "-C", "--create", "--force-create", "--orphan") is { } b: yield return Mk(GitVerb.BranchCreate, b); break;
                case "commit": yield return Mk(GitVerb.Commit, null); break;
                case "push": yield return Mk(GitVerb.Push, PushedBranch(a)); break;
                case "branch":
                    if (a.Any(z => z is "-d" or "-D" or "--delete")) { yield return Mk(GitVerb.BranchDelete, a.LastOrDefault(IsWord)); break; }
                    if (a.Any(z => z is "-m" or "-M" or "--move")) { yield return Mk(GitVerb.BranchRename, a.LastOrDefault(IsWord)); break; }
                    if (a.Count > 0 && a.All(z => !z.StartsWith('-') || z is "-f" or "--force" or "-q" or "--quiet" or "-t" or "--track" or "--no-track")
                        && a.FirstOrDefault(IsWord) is { } nb) yield return Mk(GitVerb.BranchCreate, nb);
                    break;
                case "worktree" when a.Count > 1 && a[0] == "remove": yield return Mk(GitVerb.WorktreeRemove, null, a.Skip(1).FirstOrDefault(IsWord)); break;
                case "worktree" when a.Count > 1 && a[0] == "add":
                {
                    string? br = null, path = null, start = null; bool detached = false;
                    for (int k = 1; k < a.Count; k++)
                        switch (a[k])
                        {
                            case "-b" or "-B": br = ++k < a.Count ? a[k] : null; break;
                            case "--reason": k++; break;
                            case "-d" or "--detach": detached = true; break;
                            case var z when !IsWord(z): break;
                            default: if (path is null) path = a[k]; else start ??= a[k]; break;
                        }
                    // Without -b and without a start point, git creates a branch with the name of the folder.
                    if (br is null && start is null && !detached && path is not null && !IsVar(path)) br = path.TrimEnd('/', '\\').Split('/', '\\')[^1];
                    // "git worktree add <path> <branch>" checks out an existing branch.
                    yield return Mk(GitVerb.WorktreeAdd, br, path); break;
                }
            }
        }
    }

    static bool IsWord(string z) => z.Length > 0 && !z.StartsWith('-') && !z.StartsWith('>') && !z.StartsWith("1>") && !z.StartsWith("2>");
    static bool IsVar(string? s) => s is not null && (s.Contains('$') || s.Contains("{{") || s.Contains('%') && s.Count(c => c == '%') > 1);

    static string? PushedBranch(List<string> args)
    {
        var words = args.Where(IsWord).ToList();
        if (words.Count < 2) return null;
        var r = words[1]; int colon = r.IndexOf(':'); if (colon >= 0) r = r[(colon + 1)..];
        r = r.TrimStart('+');
        return r is "" or "HEAD" ? null : r.StartsWith("refs/heads/", StringComparison.Ordinal) ? r[11..] : r;
    }

    static string Join(string? folder, string path) => folder is null || PathNorm.Key(path).Length > 0 ? path : folder.TrimEnd('/', '\\') + "/" + path;
}

/// <summary>Text that git prints in tool results. The strongest proof, and cheap to match.</summary>
public static partial class GitOutputParser
{
    [GeneratedRegex(@"\[(?<b>[\w./+@#-]{1,120}|detached HEAD)(?: \(root-commit\))? (?<h>[0-9a-f]{7,40})\] ")] public static partial Regex CommitLine();
    [GeneratedRegex(@"Preparing worktree \((?:new branch|resetting branch) '(?<b>[^']+)'")] public static partial Regex NewWorktreeBranch();
    [GeneratedRegex(@"Switched to a new branch '(?<b>[^']+)'")] public static partial Regex NewBranch();
}

/// <summary>Turns one shell tool call into index records. Used by every agent reader, so that the rules are the same.</summary>
public static class GitFacts
{
    /// <param name="callId">Id of the tool call, unique in the conversation.</param>
    /// <param name="folder">Working folder of the call, if the agent recorded it.</param>
    /// <param name="output">Tool output, if at hand. Only git's own lines are used; nothing of it is stored.</param>
    public static void Add(ImportBatch batch, string sourceId, string callId, string command, string? folder,
        DateTimeOffset? started, DateTimeOffset? ended, bool? succeeded, string? output)
    {
        // The exit code belongs to the last command of a line: when a build after "git worktree add" fails, the worktree exists.
        if (succeeded == false && command.AsSpan().Trim().IndexOfAny(";|&\n") >= 0) succeeded = null;
        int n = 0;
        HashSet<string>? named = null;
        if (output is { Length: > 0 })
            foreach (var r in (System.Text.RegularExpressions.Regex[])[GitOutputParser.NewWorktreeBranch(), GitOutputParser.NewBranch()])
                foreach (System.Text.RegularExpressions.Match m in r.Matches(output)) (named ??= []).Add(m.Groups["b"].Value);
        string? commitFolder = null;
        bool hasCommit = false;
        foreach (var c in GitCommandParser.Parse(command))
        {
            var f = Resolve(folder, c.Folder);
            if (c.Verb == GitVerb.Commit) { hasCommit = true; commitFolder ??= f; }
            bool confirmed = c.Branch is not null && named?.Remove(c.Branch) == true;
            batch.GitActions.Add(new(sourceId, callId + "#" + n++, c.Verb, c.Branch, c.Path is null ? null : Resolve(f, c.Path), f, started, ended,
                confirmed ? true : succeeded, c.IsDynamic, confirmed, c.Text));
        }
        // Names that git printed but that the command has only as a variable, or in a script file.
        if (named is not null)
            foreach (var b in named)
                batch.GitActions.Add(new(sourceId, callId + "#" + n++, GitVerb.BranchCreate, b, null, folder, started, ended, true, false, true, "git: new branch '" + b + "'"));
        if (output is { Length: > 0 } && (hasCommit || output.Length < 200_000))
            foreach (System.Text.RegularExpressions.Match m in GitOutputParser.CommitLine().Matches(output))
            {
                var b = m.Groups["b"].Value;
                batch.Commits.Add(new(sourceId, m.Groups["h"].Value, b == "detached HEAD" ? null : b, commitFolder ?? folder, ended ?? started));
            }
    }

    static string? Resolve(string? baseFolder, string? path)
    {
        if (string.IsNullOrEmpty(path)) return baseFolder;
        if (path.Contains('$')) return path == baseFolder ? null : baseFolder;
        if (PathNorm.Key(path).Length > 0) return path;
        return PathNorm.Key(baseFolder).Length == 0 ? null : PathNorm.Native(baseFolder + "/" + path);
    }
}

/// <summary>Agent names that a branch name or worktree path tells.</summary>
public static partial class NameHints
{
    [GeneratedRegex(@"-\d{16,20}$")] private static partial Regex JulesSuffix();
    [GeneratedRegex(@"-fork-\d{8}-\d{4}-[0-9a-f]{8}$")] private static partial Regex AntigravityFork();
    [GeneratedRegex(@"^worktree-(agent-[0-9a-f]{12,}|wf_)")] private static partial Regex ClaudeSubagent();

    /// <summary>The order matters: Jules also makes codex/... names, so its suffix is tested first.</summary>
    public static string? FromBranch(string b) =>
        JulesSuffix().IsMatch(b) ? AgentIds.Jules
        : AntigravityFork().IsMatch(b) ? AgentIds.Antigravity
        : ClaudeSubagent().IsMatch(b) || Is(b, "claude/") ? AgentIds.Claude
        : Is(b, "codex/") ? AgentIds.Codex
        : Is(b, "cursor/") ? AgentIds.Cursor
        : Is(b, "opencode/") ? AgentIds.OpenCode
        : Is(b, "copilot/") ? AgentIds.Copilot : null;

    /// <param name="pathKey">From <see cref="PathNorm.Key"/>.</param>
    public static string? FromWorktreePath(string pathKey)
    {
        var p = pathKey + "/";
        return p.Contains("/.codex/worktrees/") ? AgentIds.Codex
            : p.Contains("/.claude/worktrees/") || p.Contains("/appdata/local/temp/claude/") ? AgentIds.Claude
            : p.Contains("/.cursor/worktrees/") ? AgentIds.Cursor
            : p.Contains("/.gemini/antigravity") ? AgentIds.Antigravity
            : p.Contains("/opencode/worktree/") ? AgentIds.OpenCode : null;
    }

    static bool Is(string b, string prefix) => b.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
}
