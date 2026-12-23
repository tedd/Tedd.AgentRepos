using AgentRepos.Core.Model;

namespace AgentRepos.Core.Agents.Cursor;

/// <summary>
/// Writes the messages and facts of one chat to a batch. Database and transcripts use the same rules through this class.
/// </summary>
/// <param name="folder">Working folder that Cursor recorded for the chat, or null when the window has several folders.</param>
/// <param name="fallback">Folders that can hold the work when a path has no repository any more.</param>
internal sealed class ChatWriter(ImportBatch batch, string id, PathTally tally, string? folder, IReadOnlyList<string> fallback)
{
    /// <summary>Text messages of the user and the assistant in this part of the chat.</summary>
    public int Texts { get; private set; }
    public string? FirstUserText { get; private set; }
    public DateTimeOffset? Last { get; private set; }
    public PathTally Tally => tally;

    public void Text(string key, long seq, MessageRole role, string text, DateTimeOffset? at)
    {
        batch.Messages.Add(new(id, key, seq, role, text, at));
        Texts++;
        if (role == MessageRole.User) FirstUserText ??= text;
        Last = PathTally.Max(Last, at);
    }

    /// <param name="succeeded">Null when Cursor did not record it.</param>
    /// <param name="open">The call still runs and is read again later. Then its paths are not counted yet, because counts are added.</param>
    /// <param name="resolve">Finds the absolute path of a relative one.</param>
    /// <param name="timed">False when <paramref name="at"/> is only the start of the turn. Then the message itself gets no time.</param>
    public void Tool(string key, long seq, string name, ToolKind kind, in ToolArgs a, DateTimeOffset? at, DateTimeOffset? ended, bool? succeeded, string? output,
        bool open = false, Func<string, string?>? resolve = null, bool timed = true)
    {
        batch.Messages.Add(new(id, key, seq, MessageRole.Tool, CursorTool.Line(name, kind, a), timed ? at : null));
        Last = PathTally.Max(Last, at);
        if (kind == ToolKind.Shell && a.Command is { } command)
        {
            var at2 = Absolute(a.Folder, resolve) ?? folder;
            GitFacts.Add(batch, id, key, command, at2, at, ended, succeeded, output);
            if (output is not null && command.Contains("gh ", StringComparison.Ordinal) && command.Contains("pr create", StringComparison.Ordinal)) PullRequest(output, ended ?? at);
            if (open || at2 is null) return;
            if (a.Folder is not null) tally.Touch(PathUse.WorkingFolder, at2, at);
            tally.Weigh(at2, PathTally.ShellWeight, false, fallback);
            return;
        }
        if (open) return;
        switch (kind)
        {
            case ToolKind.Edit when succeeded != false:
                foreach (var f in a.PatchFiles is { Count: > 0 } many ? many : a.Path is null ? [] : (IEnumerable<string>)[a.Path])
                    if (Absolute(f, resolve) is { } file) Edit(file, at);
                break;
            case ToolKind.Read: tally.Weigh(a.Path, PathTally.ReadWeight, true, fallback); break;
            case ToolKind.Folder: tally.Weigh(a.Path, PathTally.ReadWeight, false, fallback); break;
        }
    }

    public void Edit(string file, DateTimeOffset? at)
    {
        tally.Touch(PathUse.Edit, file, at);
        tally.Weigh(file, PathTally.EditWeight, true, fallback);
    }

    string? Absolute(string? path, Func<string, string?>? resolve)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        if (PathNorm.Key(path).Length > 0) return path;
        return folder is not null ? folder + "/" + path : resolve?.Invoke(path);
    }

    void PullRequest(string output, DateTimeOffset? at)
    {
        if (CursorTool.PullRequestUrl().Matches(output) is { Count: > 0 } m && int.TryParse(m[^1].Groups["n"].Value, out int n))
            batch.PullRequests.Add(new(id, m[^1].Value, n, m[^1].Groups["r"].Value, null, null, at));
    }

    /// <summary>A title for a chat without one: the first line of the first message.</summary>
    public static string? TitleFrom(string? text)
    {
        if (text is null) return null;
        foreach (var line in text.AsSpan().EnumerateLines())
            if (line.Trim() is { Length: > 0 } l) return SecretText.Hide(l) is var s && s.Length > 100 ? s[..99] + "…" : s;
        return null;
    }
}
