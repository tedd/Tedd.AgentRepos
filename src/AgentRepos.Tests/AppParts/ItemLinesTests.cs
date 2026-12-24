using AgentRepos.AppParts;
using AgentRepos.Core.Engine;
using AgentRepos.Core.Git;
using AgentRepos.Core.Model;
using AgentRepos.Core.Storage;
using AgentRepos.Core.Tracking;

namespace AgentRepos.Tests.AppParts;

public class ItemLinesTests
{
    static readonly DateTimeOffset At = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);

    static BranchInfo Branch(MergeState merge = MergeState.NotMerged, int ahead = 0, int unpushed = 0) =>
        new() { Name = "feat/x", Tip = new('a', 40), TipDate = At, TipSubject = "Do it", TipAuthor = "Ann", Merge = merge, Ahead = ahead, Unpushed = unpushed, CreatedAt = At, CreatedSource = DateSource.Reflog };
    static WorktreeInfo Tree(int dirty = 0) => new() { Id = "x", Path = @"D:\w\x", Branch = "feat/x", Head = new('a', 40), Work = new() { Total = dirty, Modified = dirty, NewestChange = At } };
    static RepoView Repo(RepoState state = RepoState.Ok, bool monitored = true) => new(new() { Id = "r", Path = @"D:\r", Monitored = monitored },
        new() { RepoId = "r", Path = @"D:\r", State = state, LocalBranches = ["main"] }, new Dictionary<string, ItemAttribution>());
    static ItemDetails Item(BranchInfo? b = null, WorktreeInfo? w = null) => new() { Repo = Repo(), ItemKey = "branch:feat/x", Branch = b, Worktree = w };

    static List<NoteRow> Notes(ItemDetails d) => [.. ItemLines.Notes(d).Cast<NoteLine>().Select(l => l.Data)];
    static List<FactRow> Facts(ItemDetails d, string? copied = null, string? problem = null) => [.. ItemLines.Facts(d, copied, problem).Cast<FactLine>().Select(l => l.Data)];
    static List<string?> Labels(ItemDetails d) => [.. Facts(d).Select(f => f.Label).Where(l => l is not null)];

    // ---------- what is at risk ----------

    [Fact]
    public void Uncommitted_files_come_first_and_name_the_commits_too()
    {
        var n = Assert.Single(Notes(Item(Branch(ahead: 3, unpushed: 2), Tree(dirty: 1))));
        Assert.Equal(("Critical", "1 file is not committed"), (n.Tone, n.Title));
        Assert.EndsWith("The branch also has 2 commits that are only on this computer.", n.Text);
        Assert.StartsWith("The branch is merged, but these changes are not part of it.", Notes(Item(Branch(MergeState.Merged), Tree(dirty: 2)))[0].Text);
    }

    [Theory]
    [InlineData(MergeState.NotMerged, 3, 3, "3 commits only on this computer", "The branch is not merged into main and is not pushed.")]
    [InlineData(MergeState.NotMerged, 3, 1, "1 commit only on this computer", "The branch is not merged into main and is pushed only in part.")]
    [InlineData(MergeState.NotMerged, 3, 0, "Not merged into main", "All commits are pushed. The commits were pushed or fetched. AgentRepos does not know if the server still has them.")]
    [InlineData(MergeState.Checking, 3, 0, null, null)] // it can be merged
    [InlineData(MergeState.Merged, 0, 0, null, null)]
    public void Tells_what_is_only_here(MergeState merge, int ahead, int unpushed, string? title, string? text)
    {
        var n = Notes(Item(Branch(merge, ahead, unpushed))).SingleOrDefault();
        Assert.Equal((title, text), (n?.Title, n?.Text));
    }

    [Fact]
    public void An_unknown_state_is_a_warning()
    {
        var d = Item(Branch(MergeState.Merged), Tree() with { Work = null, StatusError = "no access" });
        Assert.Equal("The state of the files is not known", Assert.Single(Notes(d)).Title);
        Assert.Equal("The files cannot be read: no access.", Facts(d).Single(f => f.Label == "Files").Text);
        d = Item(Branch(MergeState.Merged), Tree() with { Work = null, Exists = false, Missing = WorktreeMissing.NotReachable });
        Assert.Equal("AgentRepos cannot read this folder", Assert.Single(Notes(d)).Title);
    }

    [Fact]
    public void Shows_each_other_risk()
    {
        var d = Item(null, Tree() with { Branch = null, UniqueCommits = 2, DroppedTip = "b", DroppedCommits = 1 }) with { DeletionRisk = At, Problem = "git failed" };
        Assert.Equal(["2 commits on no branch", "1 commit left behind", "The agent application can delete this folder by itself after " + Format(At) + ".", null], Notes(d).Select(n => n.Title));
        Assert.Equal("The commits were not read: git failed", Notes(d)[^1].Text);
        Assert.Equal("This work is on no branch", Assert.Single(Notes(new() { Repo = Repo(), ItemKey = "hidden:h", Hidden = new("refs/codex/h", "c", At, "Snapshot", 1) })).Title);
    }

    [Fact]
    public void Shows_the_work_that_a_push_of_this_repository_does_not_take_along()
    {
        var w = Tree() with { ModuleWork = [new("lib", "m", 2, 1, At), new("docs", "n", 0, 1, At)] };
        var n = Assert.Single(Notes(Item(Branch(MergeState.Merged), w)));
        Assert.Equal(("Critical", "lib: 2 commits and 1 stash that no remote has\ndocs: 1 stash that no remote has\nOnly this folder has them."), (n.Tone, n.Text));
        Assert.EndsWith("A push of this repository does not push them.", Notes(Item(Branch(MergeState.Integration), w with { IsMain = true }))[0].Text);
        n = Assert.Single(Notes(Item(Branch(MergeState.Integration, unpushed: 2) with { MovedAt = At })));
        Assert.Equal(("Warning", "2 commits not pushed", "Only this computer has them. The branch changed last on " + Format(At) + "."), (n.Tone, n.Title, n.Text));
    }

    [Fact]
    public void Shows_the_removed_commits_of_the_branch_and_of_its_folder()
    {
        var d = Item(Branch(MergeState.Merged) with { DroppedTip = "b", DroppedCommits = 2 }, Tree() with { DroppedTip = "c", DroppedCommits = 1 });
        Assert.Equal(["2 commits removed by a reset or rebase", "1 commit left behind"], Notes(d).Select(n => n.Title));
    }

    [Fact]
    public void Says_that_the_state_can_be_old_while_the_repository_is_read() =>
        Assert.Equal(("Info", "AgentRepos reads this repository now. This state can be old."), Notes(Item(Branch(MergeState.Merged)) with { Reading = true }).Select(n => (n.Tone, n.Text)).Single());

    static string Format(DateTimeOffset at) => AgentRepos.AppParts.Format.Date(at);

    // ---------- facts ----------

    [Fact]
    public void Only_work_of_agents_has_a_maker()
    {
        Assert.Equal(["Created by", "Branch", "Branch created", "Last commit", "Remote", "Compared"], Labels(Item(Branch(ahead: 1, unpushed: 1))));
        Assert.Equal(["Branch", "Last commit", "Remote"], Labels(Item(Branch(MergeState.Integration))));
        Assert.Equal(["Stashed"], Labels(new() { Repo = Repo(), ItemKey = "stash:s", Stash = new(0, "s", At, "WIP", "main") }));
        Assert.Equal(["Created by", "Saved", "Reference"], Labels(new() { Repo = Repo(), ItemKey = "hidden:h", Hidden = new("refs/codex/h", "c", At, "Snapshot", 1) }));
    }

    [Fact]
    public void Names_the_maker_as_sure_as_the_records_are()
    {
        string? Maker(ItemAttribution a) => Facts(Item(Branch()) with { Attribution = a })[0].Text;
        AgentClaim Claim(ClaimLevel l, string agent = AgentIds.Claude) => new(agent, l, At, null, null);
        Contributor edits = new(AgentIds.Claude, 0, 2, At, At, null, null);
        Assert.Equal("No agent record found", Maker(new()));
        Assert.Equal("Not known", Maker(new() { Contributors = [edits] }));
        Assert.Equal("Claude", Maker(new() { Creator = Claim(ClaimLevel.Certain) }));
        Assert.Equal("Probably Claude", Maker(new() { Creator = Claim(ClaimLevel.Probable) }));
        Assert.Equal("Claude or Codex", Maker(new() { Creator = Claim(ClaimLevel.Certain), RunnerUp = Claim(ClaimLevel.Certain, AgentIds.Codex) }));
    }

    [Fact]
    public void Links_to_the_chats()
    {
        Contributor Work(int edits, long? chat, string? title) => new(AgentIds.Codex, 0, edits, At, null, chat, title);
        var f = Facts(Item(Branch()) with { Attribution = new() { Creator = new(AgentIds.Claude, ClaimLevel.Certain, At, 7, null), Contributors = [Work(2, 8, "Fix"), Work(0, 9, null), Work(1, null, null)] } });
        Assert.Equal(("Claude, in the chat", "without a title", 7), (f[0].Text, f[0].Chat, f[0].ChatId));
        Assert.Equal([("Codex made 2 edits in", "Fix"), ("Codex had a session here:", "a chat without a title"), ("Codex made 1 edit", null)], f.Skip(1).Take(3).Select(x => (x.Text!, x.Chat)));
        Assert.Equal(["Worked on it", null, null], f.Skip(1).Take(3).Select(x => x.Label));
    }

    [Fact]
    public void Says_how_many_workers_are_not_shown()
    {
        var many = Enumerable.Range(1, 11).Select(i => new Contributor(AgentIds.Codex, 1, 0, At, At, i, "c" + i)).ToList();
        Assert.Equal("and 3 more", Facts(Item(Branch()) with { Attribution = new() { Contributors = many } }).Last(f => f.Chat is null && f.Label is null && f.Text is null).Dim);
    }

    [Fact]
    public void Offers_only_actions_that_can_work()
    {
        FactRow Folder(WorktreeInfo w, string? copied = null) => Facts(Item(Branch(MergeState.Merged), w), copied).Single(f => f.Label == "Folder");
        Assert.Equal((FactAction.OpenFolder, "Copy path"), (Folder(Tree()).First!.Action, Folder(Tree()).Second!.Text));
        Assert.Equal("Copied", Folder(Tree(), Tree().Path).Second!.Text);
        var gone = Folder(Tree() with { Exists = false, Missing = WorktreeMissing.Deleted });
        Assert.Equal((FactAction.Copy, null), (gone.First!.Action, gone.Second));
        Assert.Equal(FactAction.OpenFolder, Folder(Tree() with { Exists = false, Missing = WorktreeMissing.NoGitFile }).First!.Action);

        Assert.Equal(FactAction.MakeLocal, Facts(Item(Branch(ahead: 1))).Single(f => f.Label == "Branch").First!.Action);
        Assert.Null(Facts(Item(Branch(MergeState.Merged))).Single(f => f.Label == "Branch").First);
    }

    [Fact]
    public void Says_why_the_folder_did_not_open()
    {
        var f = Facts(Item(Branch(MergeState.Merged), Tree()), problem: "This does not exist now");
        Assert.Equal("This does not exist now.", f[f.FindIndex(x => x.Label == "Folder") + 1].Text);
    }

    [Fact]
    public void Names_ignored_files_because_git_deletes_them_without_a_question()
    {
        FactRow Ignored(int total, params string[] names) => Facts(Item(Branch(MergeState.Merged), Tree() with { Work = new() { Ignored = names, IgnoredTotal = total } }))[^1];
        Assert.Equal("The folder also has 1 ignored file, for example .env. \"git worktree remove\" deletes it without a question.", Ignored(1, ".env").Text);
        Assert.Equal("The folder also has 3 ignored files, for example a. \"git worktree remove\" deletes them without a question.", Ignored(3, "a.", "b").Text);
        Assert.Equal("Ignored files\na.\nb\nand 1 more", Ignored(3, "a.", "b").Tip);
    }

    [Fact]
    public void Shows_pull_requests_and_the_commit_of_a_squash()
    {
        var d = Item(Branch(MergeState.MergedBySquash) with { MergedInto = "main", MergedCommit = "0123456789abcdef" }) with { PullRequests = [new(1, AgentIds.Claude, "https://example.com/1", 12, null, "feat/x", "OPEN", At), new(1, AgentIds.Claude, "https://example.com/2", 13, null, "feat/x", null, At)] };
        var f = Facts(d);
        Assert.Equal(("Merged by squash into main in commit", "012345678"), (f.Single(x => x.Label == "Branch").Text, f.Single(x => x.Label == "Branch").Mono));
        Assert.Equal([("Pull request", "#12 open"), (null, "#13")], f.TakeLast(2).Select(x => (x.Label, x.First!.Text)));
    }

    // ---------- lists ----------

    [Fact]
    public void Shows_only_parts_with_content()
    {
        Assert.Equal([("overview", "Summary")], ItemLines.Parts(null));
        Assert.Equal([("overview", "Summary")], ItemLines.Parts(Item(Branch(), Tree())));
        var c = new CommitInfo("c1", [], At, At, "Ann", "a@example.com", "Do it");
        var d = Item(Branch(), Tree(dirty: 1200)) with { Commits = [c], CommitsCut = true, Attribution = new() { Evidence = [new(AgentIds.Claude, true, 1, "x", "Text", At, null)] } };
        Assert.Equal(["Summary", "Commits 1+", "Uncommitted files 1,200", "Evidence 1"], ItemLines.Parts(d).Select(p => p.Text));
    }

    [Fact]
    public void Lists_a_file_that_is_deleted_in_the_index_and_new_in_the_folder()
    {
        var w = Tree() with { Work = new() { Total = 5, Files = [new("a", 'D', null), new("a", '?', At)] } };
        var rows = new LineList();
        rows.Set(ItemLines.RowsOf(Item(Branch(), w) with { FileAgents = new Dictionary<string, string> { ["a"] = AgentIds.Codex } }, ItemLines.Files).Rows);
        Assert.Equal(["a, Deleted", "a, New file", "and 3 more files"], rows.Select(r => r.ToString()));
        Assert.Equal(("+", "Good", "Codex edited this file last"), (((FileLine)rows[1]).Data.Sign, ((FileLine)rows[1]).Data.Tone, ((FileLine)rows[1]).Data.AgentTip));
        Assert.Equal(("", null), (((FileLine)rows[0]).Data.Ago, ((FileLine)rows[0]).Data.Date));
    }

    [Fact]
    public void Says_that_older_commits_are_missing()
    {
        var c = new CommitInfo("0123456789", [], At, At, "Ann", "a@example.com", "Do it");
        var d = Item(Branch()) with { Commits = [c], CommitsCut = true };
        Assert.Equal(["Do it, commit 01234567 by Ann", "Older commits are not shown."], ItemLines.RowsOf(d, ItemLines.Commits).Rows.Select(r => r.ToString()));
        Assert.Single(ItemLines.RowsOf(d with { CommitsCut = false }, ItemLines.Commits).Rows);
    }

    // ---------- commands, title, no item ----------

    [Fact]
    public void Marks_the_command_that_was_copied()
    {
        var d = Item(Branch(ahead: 1), Tree(dirty: 1));
        var all = ItemLines.CommandsOf(d).Cast<CommandLine>().Select(l => l.Data).ToList();
        Assert.All(all, c => Assert.Equal("Copy", c.Button));
        var after = ItemLines.CommandsOf(d, all[1].Text).Cast<CommandLine>().Select(l => l.Data).ToList();
        Assert.Equal(all.Select((_, i) => i == 1), after.Select(c => c.Copied));
    }

    [Fact]
    public void A_name_that_is_not_safe_has_no_command()
    {
        var c = ((CommandLine)ItemLines.CommandsOf(Item(Branch(ahead: 1) with { Name = "what's-new" }))[0]).Data;
        Assert.True(c is { HasText: false, HasReason: true, Reason.Length: > 0, Copied: false });
    }

    [Fact]
    public void Has_a_title_before_and_after_the_read()
    {
        Assert.Equal(["feat/a:b", "Main folder"], new[] { "branch:feat/a:b", "worktree:" }.Select(ItemLines.TitleOf));
        Assert.Equal("feat/x", ItemLines.TitleOf(Item(Branch(), Tree())));
        Assert.Equal("Main folder", ItemLines.TitleOf(Item(null, Tree() with { IsMain = true, Branch = null })));
        Assert.Equal(["branch", "branch with a worktree", "worktree without a branch"], new[] { Item(Branch()), Item(Branch(), Tree()), Item(null, Tree()) }.Select(ItemLines.KindOf));
    }

    [Fact]
    public void Does_not_say_gone_when_the_repository_was_not_read()
    {
        Assert.Equal("This item does not exist any more.", ItemLines.WhyMissing(Repo())!.Title);
        Assert.Null(ItemLines.WhyMissing(Repo(RepoState.NotScanned)));
        Assert.Equal("This item cannot be shown now.", ItemLines.WhyMissing(Repo(RepoState.Missing))!.Title);
        Assert.Equal("This repository is not monitored.", ItemLines.WhyMissing(Repo(RepoState.NotScanned, monitored: false))!.Title);
        Assert.Equal("This repository is not in the list any more.", ItemLines.WhyMissing(null)!.Title);
    }
}
