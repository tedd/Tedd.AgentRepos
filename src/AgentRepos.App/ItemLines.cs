using AgentRepos.Core.Engine;
using AgentRepos.Core.Git;
using AgentRepos.Core.Model;
using AgentRepos.Core.Tracking;

namespace AgentRepos.AppParts;

/// <param name="Tone">Name of a colour: "Info", "Warning" or "Critical".</param>
public sealed record NoteRow(string Tone, string Icon, string? Title, string Text) { public bool HasTitle => Title is not null; }
public sealed class NoteLine(string key, NoteRow r) : Line<NoteRow>(key, r);

public enum FactAction { MakeLocal, OpenFolder, Copy, OpenWeb }
public sealed record FactButton(FactAction Action, string Value, string Text, string? Icon = null, string? Tip = null);

/// <summary>One line of the facts. Its parts stand in the order of the properties. A part that is null is not there.</summary>
public sealed record FactRow(string? Text = null, string? Mono = null, string? Dim = null)
{
    /// <summary>Only the first line of a fact has it.</summary>
    public string? Label { get; init; }
    public string? Agent { get; init; }
    public string? Chat { get; init; }
    public long ChatId { get; init; }
    public FactButton? First { get; init; }
    public FactButton? Second { get; init; }
    public string? Tip { get; init; }
    public bool HasAgent => Agent is not null;
    public bool HasText => Text is not null;
    public bool HasMono => Mono is not null;
    public bool HasChat => Chat is not null;
    public bool HasDim => Dim is not null;
    public bool HasFirst => First is not null;
    public bool HasSecond => Second is not null;
    /// <summary>A text that belongs to the line above it.</summary>
    public bool IsTight => Label is null && First is null;
}
public sealed class FactLine(string key, FactRow r) : Line<FactRow>(key, r);

/// <param name="Text">Null: there is nothing to copy, and <paramref name="Reason"/> says why.</param>
public sealed record CommandRow(string Label, string? Text, string? Reason, bool Copied)
{
    public bool HasText => Text is not null;
    public bool HasReason => Text is null;
    public string Icon => Copied ? "check" : "copy";
    public string Button => Copied ? "Copied" : "Copy";
    /// <summary>For a screen reader: which of the commands.</summary>
    public string ButtonName => Button + ": " + Label;
}
public sealed class CommandLine(string key, CommandRow r) : Line<CommandRow>(key, r);

public sealed record CommitRow(string? Agent, string AgentTip, string Oid, string Subject, string Author, string Ago, string Date) { public string Id => Oid[..Math.Min(8, Oid.Length)]; public override string ToString() => Subject + ", commit " + Id + " by " + Author; }
public sealed class CommitLine(CommitRow r) : Line<CommitRow>(r.Oid, r);

/// <param name="Tone">Name of a colour.</param>
public sealed record FileRow(string Sign, string Tone, string State, string? Agent, string AgentTip, string Path, string Ago, string? Date) { public override string ToString() => Path + ", " + State; }
public sealed class FileLine(FileRow r) : Line<FileRow>(r.Sign + r.Path, r);

public sealed record ChatRow(long Id, string Agent, string Title, string Relation, string Ago, string Date) { public override string ToString() => Title + ", " + AgentIds.DisplayName(Agent) + ", " + Relation; }
public sealed class ChatLine(ChatRow r) : Line<ChatRow>("" + r.Id, r);

public sealed record EvidenceRow(string Agent, string Text, long? ChatId, string Date) { public bool HasChat => ChatId is not null; public override string ToString() => Text; }
public sealed class EvidenceTextLine(string key, EvidenceRow r) : Line<EvidenceRow>(key, r);

/// <summary>A dim sentence below the rows.</summary>
public sealed class RemarkLine(string text) : Line<string>("remark", text);

/// <summary>The texts of the dialog for one branch, worktree, stash or snapshot. A branch and its worktree are shown together.</summary>
static class ItemLines
{
    /// <summary>The keys of the parts. Who opens the dialog can name the first part with them.</summary>
    public const string Summary = "overview", Commits = "commits", Files = "files", Chats = "chats", Evidence = "evidence";
    const int MaxContributors = 8;

    static string? Local(ItemDetails d) => d.Repo.Snapshot.LocalBranches.FirstOrDefault();

    // ---------- title ----------

    /// <summary>Until the item is read, only its key is known.</summary>
    public static string TitleOf(string itemKey) => itemKey[(itemKey.IndexOf(':') + 1)..] is { Length: > 0 } t ? t : "Main folder";

    public static string TitleOf(ItemDetails d) => d.Branch?.Name
        ?? (d.Worktree is { } w ? w.IsMain ? "Main folder" : ItemText.WorktreeTitles(d.Repo.Snapshot).GetValueOrDefault(w.Id, w.Id) : d.Stash?.Message ?? d.Hidden!.Subject);

    public static string KindOf(ItemDetails d) => d.Stash is not null ? "stash" : d.Hidden is not null ? "hidden snapshot of Codex" : d.Branch is null ? "worktree without a branch"
        : d.Worktree is null ? "branch" : d.Worktree.IsMain ? "branch in the main folder" : "branch with a worktree";

    /// <summary>Nobody asks which agent made the user's own branch or a stash.</summary>
    public static bool HasMaker(ItemDetails d) => d is { Stash: null, Branch: not { IsLocalBranch: true } };

    /// <summary>The engine did not find the item. "It is gone" is true only when the repository was read.</summary>
    /// <returns>Null while the first read of the repository runs.</returns>
    public static EmptyText? WhyMissing(RepoView? repo) => repo is null ? new("This repository is not in the list any more.", "You can add it again in Settings.")
        : repo.Snapshot.State == RepoState.NotScanned && repo.Config.Monitored ? null
        : !repo.Config.Monitored && !Format.HasData(repo.Snapshot) ? new("This repository is not monitored.", "Switch it on in Settings to see its branches and worktrees.")
        : !Format.HasData(repo.Snapshot) ? new("This item cannot be shown now.", "The repository cannot be read. Open its page for the reason.")
        : new("This item does not exist any more.", "It was removed or renamed since then.");

    // ---------- parts ----------

    public static IReadOnlyList<(string Key, string Text)> Parts(ItemDetails? d)
    {
        var l = new List<(string, string)> { (Summary, "Summary") };
        if (d is null) return l;
        if (d.Commits.Count > 0) l.Add((Commits, "Commits " + d.Commits.Count + (d.CommitsCut ? "+" : "")));
        if (d.Worktree is { Dirty: true, Work: { } w }) l.Add((Files, "Uncommitted files " + Format.Number(w.Total)));
        if (d.Conversations.Count > 0) l.Add((Chats, "Chats " + d.Conversations.Count));
        if (d.Attribution.Evidence.Count > 0) l.Add((Evidence, "Evidence " + d.Attribution.Evidence.Count));
        return l;
    }

    /// <summary>The rows of a part that is a list, and a sentence above them.</summary>
    public static (string? Intro, IReadOnlyList<Line> Rows) RowsOf(ItemDetails d, string part) => part switch
    {
        Commits => ("Commits that are not in your local branches, newest first.",
            [.. d.Commits.Select(c => new CommitLine(new(d.CommitAgents.GetValueOrDefault(c.Oid), d.CommitAgents.TryGetValue(c.Oid, out var agent) ? AgentIds.DisplayName(agent) + " made this commit\nIts own record has the commit number." : "No agent record for this commit",
                c.Oid, c.Subject, c.Author, Format.Ago(c.AuthoredAt), Format.Date(c.AuthoredAt)))),
             .. d.CommitsCut ? [new RemarkLine("Older commits are not shown.")] : Array.Empty<Line>()]),
        Files when d.Worktree?.Work is { } w => (w.Remark, [.. w.Files.Select(f => FileOf(d, f)), .. w.Total > w.Files.Count ? [new RemarkLine("and " + Format.Number(w.Total - w.Files.Count) + " more files")] : Array.Empty<Line>()]),
        Chats => (null, [.. d.Conversations.Select(c => new ChatLine(new(c.Row.Id, c.Row.Agent, c.Row.Title ?? "Chat without a title", c.Relation, Format.Ago(c.Row.LastActiveAt), Format.Date(c.Row.LastActiveAt))))]),
        Evidence => ("What AgentRepos found in the records of git and of the agents, strongest first.",
            [.. d.Attribution.Evidence.Select((e, i) => new EvidenceTextLine("" + i, new(e.Agent, e.Text, e.ConversationId, e.At is null ? "" : Format.Date(e.At))))]),
        _ => (null, [])
    };

    static FileLine FileOf(ItemDetails d, ChangedFile f)
    {
        var (tone, state) = f.Status switch
        {
            '?' => ("Good", "New file"), 'A' => ("Good", "Added"), 'M' => ("Warning", "Modified"), 'D' => ("Critical", "Deleted"), 'U' => ("Critical", "Conflict"),
            'R' => ("Ink", "Renamed"), 'C' => ("Ink", "Copied"), 'T' => ("Ink", "Type changed"), _ => ("Ink", "Changed")
        };
        bool known = d.FileAgents.TryGetValue(f.Path, out var agent);
        return new(new(f.Status == '?' ? "+" : "" + f.Status, tone, state, agent, known ? AgentIds.DisplayName(agent!) + " edited this file last" : "No agent edit recorded for this file",
            f.Path, f.WrittenAt is null ? "" : Format.Ago(f.WrittenAt), f.WrittenAt is null ? null : Format.Date(f.WrittenAt)));
    }

    // ---------- summary: what is at risk ----------

    public static IReadOnlyList<Line> Notes(ItemDetails d)
    {
        var l = new List<Line>();
        var (b, w) = (d.Branch, d.Worktree);
        void Add(string key, string tone, string icon, string? title, string text) => l.Add(new NoteLine(key, new(tone, icon, title, text)));

        if (d.Reading) Add("reading", "Info", "clock", null, "AgentRepos reads this repository now. This state can be old.");
        if (MainRisk(d) is { } main) Add("main", main.Tone, "alert", main.Title, main.Text);
        if (w is { Dirty: true, IsMain: true, Work: { } own }) Add("files", "Warning", "alert", ItemText.Count(own.Total, "file") + (own.Total == 1 ? " is" : " are") + " not committed", "Discarding the changes destroys " + (own.Total == 1 ? "it." : "them."));
        if (d.Stash is not null) Add("stash", "Warning", "alert", "Only this computer has this stash", "Dropping it is final.");
        if (b?.DroppedTip is not null) Add("dropped", "Critical", "alert", Format.DroppedTitle(b.DroppedCommits), Format.Dropped(b.DroppedCommits));
        if (w?.DroppedTip is not null) Add("left", "Critical", "alert", Format.DroppedTitle(w.DroppedCommits, "left behind"), (w.IsMain ? "The main folder" : "This worktree") + " was on them and moved away. " + Format.Dropped(w.DroppedCommits));
        if (w is { ModuleWork.Count: > 0 }) Add("modules", "Critical", "alert", "Work in a submodule is only on this computer",
            string.Join("\n", w.ModuleWork.Select(Format.Module)) + "\n" + (w.IsMain ? "A push of this repository does not push them." : "Only this folder has them."));
        if (w is { Exists: true, StatusError: not null }) Add("status", "Warning", "alert", "The state of the files is not known", Format.Files(w));
        if (w is { Exists: false, Missing: not (WorktreeMissing.None or WorktreeMissing.Deleted) }) Add("missing", "Warning", "alert", "AgentRepos cannot read this folder", Format.Missing(w).Text);
        if (d.DeletionRisk is { } at && w is { Exists: true }) Add("deletion", "Warning", "clock", "The agent application can delete this folder by itself after " + Format.Date(at) + ".", "The chat is archived. Commit or copy what you need before that date.");
        if (d.Problem is not null) Add("problem", "Info", "info", null, "The commits were not read: " + d.Problem);
        return l;
    }

    static (string Tone, string Title, string Text)? MainRisk(ItemDetails d)
    {
        var (b, w) = (d.Branch, d.Worktree);
        var into = b?.ComparedWith ?? Local(d) ?? "a local branch";
        int local = b is { HasOpenWork: true } ? ItemText.OwnUnpushed(b) : 0;
        if (w is { Dirty: true, IsMain: false, Work: { } work })
        {
            int loose = w.Branch is null ? w.UniqueCommits : 0;
            return ("Critical", ItemText.Count(work.Total, "file") + (work.Total == 1 ? " is" : " are") + " not committed",
                (b?.IsMerged == true ? "The branch is merged, but these changes are not part of it. " : "") + "Only this folder has them. When the folder is deleted, git cannot restore them."
                + (local > 0 ? $" The branch also has {ItemText.Count(local, "commit")} that {(local == 1 ? "is" : "are")} only on this computer." : "")
                + (loose > 0 ? $" It also has {ItemText.Count(loose, "commit")} that {(loose == 1 ? "is" : "are")} on no branch." : ""));
        }
        if (w is { UniqueCommits: > 0, Branch: null }) return ("Critical", ItemText.Count(w.UniqueCommits, "commit") + " on no branch", "Git deletes them some time after this worktree is removed or another commit is checked out.");
        if (d.Hidden is not null) return ("Critical", "This work is on no branch", "Codex saved it before it changed the repository. Normal git tools do not show it.");
        if (local > 0) return ("Critical", ItemText.Count(local, "commit") + " only on this computer", "The branch is not merged into " + into + " and " + (b!.Ahead == 0 ? "has commits that no remote has." : local == b.Ahead ? "is not pushed." : "is pushed only in part."));
        if (b is { HasOpenWork: true, Merge: not MergeState.Checking }) return ("Warning", "Not merged into " + into, "All commits are pushed. " + Format.RemoteCopy(b));
        if (b is { IsLocalBranch: true, Unpushed: > 0 }) return ("Warning", ItemText.Count(b.Unpushed, "commit") + " not pushed", "Only this computer has " + (b.Unpushed == 1 ? "it." : "them.") + (b.MovedAt is null ? "" : " The branch changed last on " + Format.Date(b.MovedAt) + "."));
        return null;
    }

    // ---------- summary: facts and commands ----------

    /// <param name="copied">The text that the user copied last.</param>
    /// <param name="openProblem">Why Explorer did not open the folder.</param>
    public static IReadOnlyList<Line> Facts(ItemDetails d, string? copied = null, string? openProblem = null)
    {
        var l = new List<Line>();
        var (a, b, w) = (d.Attribution, d.Branch, d.Worktree);
        void Add(string label, params ReadOnlySpan<FactRow?> rows)
        {
            int n = 0;
            foreach (var r in rows) if (r is not null) l.Add(new FactLine(label + n, n++ == 0 ? r with { Label = label } : r));
        }

        if (HasMaker(d))
        {
            var maker = a.Creator is not { } c ? a.Contributors.Count > 0 ? "Not known" : ItemText.NoRecord : c.Level == ClaimLevel.Certain && a.RunnerUp is null ? AgentIds.DisplayName(c.Agent) : ItemText.Creator(a);
            Add("Created by", a.Creator is { ConversationId: { } chat } ? new FactRow(maker + ", in the chat") { Chat = a.Creator.ConversationTitle ?? "without a title", ChatId = chat } : new FactRow(maker));
            Add("Worked on it", [.. a.Contributors.Take(MaxContributors).Select(Work), a.Contributors.Count > MaxContributors ? new(Dim: "and " + (a.Contributors.Count - MaxContributors) + " more") : null]);
        }
        if (b is not null)
        {
            Add("Branch", new FactRow((b.IsLocalBranch ? "Your local branch. Other work is compared with it." : ItemText.BranchState(b, Local(d))) + (b.MergedCommit is null ? "" : " in commit"), b.MergedCommit?[..Math.Min(9, b.MergedCommit.Length)])
            {
                First = b is { IsLocalBranch: false, HasOpenWork: true } ? new(FactAction.MakeLocal, b.Name, "Use as a local branch",
                    Tip: "Use as a local branch\nFor your own main branch, for example 'dev'. Other work is then compared with it too. You can change this in Settings.") : null
            });
            if (!b.IsLocalBranch) Add("Branch created", new FactRow(Format.Date(b.CreatedAt), Dim: "(" + Format.DateSourceText(b.CreatedSource) + ")" + (b.CreatedFrom is null ? "" : ", from " + b.CreatedFrom)));
            if (b.FormerNames.Count > 0) Add("Earlier names", new FactRow(string.Join(", ", b.FormerNames)));
            Add("Last commit", new(Format.Date(b.TipDate), Dim: b.TipAuthor.Length > 0 ? "by " + b.TipAuthor : null), b.TipSubject.Length > 0 ? new(b.TipSubject) : null);
            Add("Remote", new(b.Upstream is null ? "No remote branch is set" : b.UpstreamGone ? b.Upstream + " is not here. It was deleted on the server, or it was never pushed." : b.Upstream), b is { UpstreamGone: false, RemoteCopyAt: not null } ? new(Dim: Format.RemoteCopy(b)) : null);
            if (b is { HasOpenWork: true, Ahead: > 0 }) Add("Compared", new FactRow($"{ItemText.Count(b.Ahead, "commit")} ahead of {b.ComparedWith ?? Local(d) ?? "the local branch"}, {Format.Number(b.Behind)} behind"));
        }
        if (w is not null)
        {
            var copy = new FactButton(FactAction.Copy, w.Path, copied == w.Path ? "Copied" : "Copy path", copied == w.Path ? "check" : "copy");
            bool canOpen = w is { Exists: true } or { Missing: WorktreeMissing.NoGitFile };
            Add("Folder", new(Mono: w.Path) { First = canOpen ? new(FactAction.OpenFolder, w.Path, "Open", "folder") : copy, Second = canOpen ? copy : null }, openProblem is null ? null : new(openProblem + "."));
            if (!w.IsMain) Add("Folder created", new FactRow(Format.Date(w.CreatedAt), Dim: "(" + Format.DateSourceText(w.CreatedSource) + ")"));
            Add("Files", new(Format.Files(w), Dim: w is { StatusError: null, Work: { IsDirty: true, NewestChange: { } at } } ? "last change " + Format.Ago(at) : null),
                w is { StatusError: null, Work.Remark: { } remark } ? new(Dim: remark) : null,
                w is { IsMain: false, Work: { IgnoredTotal: > 0 } work } ? Ignored(work) : null,
                w is { Exists: true, IsMain: false, HasSubmodules: true } ? new("It has submodules, so git removes it only with --force.") : null,
                w.Operation != GitOperation.None ? new(ItemText.Operation(w.Operation)) : null);
        }
        if (d.Stash is { } s) Add("Stashed", new FactRow(Format.Date(s.At) + (s.Branch is null ? "" : " on " + s.Branch)));
        if (d.Hidden is { } h)
        {
            Add("Saved", new FactRow(Format.Date(h.At)));
            Add("Reference", new FactRow(Mono: h.Ref));
        }
        Add("Pull request", [.. d.PullRequests.Select(p => new FactRow { First = new(FactAction.OpenWeb, p.Url, "#" + p.Number + (p.State is null ? "" : " " + p.State.ToLowerInvariant()), "external", p.Url) })]);
        return l;
    }

    static FactRow Work(Contributor c) => new(ItemText.Contribution(c) + (c.ConversationId is null ? "" : c.Commits + c.Edits > 0 ? " in" : ":"), Dim: c.Last is null ? null : "(last: " + Format.Ago(c.Last) + ")")
    { Agent = c.Agent, Chat = c.ConversationId is null ? null : c.ConversationTitle ?? "a chat without a title", ChatId = c.ConversationId ?? 0 };

    static FactRow Ignored(WorkingState w)
    {
        var example = w.Ignored.FirstOrDefault();
        return new("The folder also has " + ItemText.Count(w.IgnoredTotal, "ignored file") + (example is null ? "" : ", for example " + example) + (example?.EndsWith('.') == true ? "" : ".")
            + " \"git worktree remove\" deletes " + (w.IgnoredTotal == 1 ? "it" : "them") + " without a question.")
        { Tip = "Ignored files\n" + string.Join("\n", w.Ignored) + (w.IgnoredTotal > w.Ignored.Count ? $"\nand {w.IgnoredTotal - w.Ignored.Count} more" : "") };
    }

    public static IReadOnlyList<Line> CommandsOf(ItemDetails d, string? copied = null) =>
        [.. GitCommands.For(d).Select((c, i) => new CommandLine("" + i, new(c.Label, c.Text, c.Reason, c.Text is not null && c.Text == copied)))];
}
