using AgentRepos.AppParts;
using AgentRepos.Core.Engine;
using AgentRepos.Core.Model;

namespace AgentRepos.Tests.AppParts;

public class TodoListTests
{
    static readonly Coverage Known = new(Monitored: 2, Off: 0, Reading: 0, Unreadable: 0, Checking: 0, StatusUnknown: 0);
    static readonly HashSet<string> Open = [TodoList.KeyOf(Urgency.AtRisk), TodoList.KeyOf(Urgency.NotMerged)];

    static TodoItem Item(string title, TodoKind kind = TodoKind.BranchUnpushed, Urgency urgency = Urgency.AtRisk, string repo = "Shop", string? agent = null, TodoState state = TodoState.Open, string? path = null, bool unmerged = false) => new()
    {
        RepoId = repo.ToLowerInvariant(), RepoName = repo, ItemKey = kind + ":" + title, Kind = kind, Urgency = urgency, Title = title, Why = "2 commits, not merged. The last commit was 3 days ago.",
        Branch = kind == TodoKind.OrphanFolder ? null : title, Path = path, Unmerged = unmerged, Fingerprint = "f", State = state, LastActivity = DateTimeOffset.Now.AddDays(-3), SnoozedUntil = state == TodoState.Snoozed ? DateTimeOffset.Now.AddDays(7) : null,
        Attribution = agent is null ? ItemAttribution.None : new() { Creator = new(agent, ClaimLevel.Certain, null, null, null) }
    };

    static TodoItem Folder(string title, string repo = "Old", TodoState state = TodoState.Open) => Item(title, TodoKind.OrphanFolder, repo: repo, agent: AgentIds.Codex, state: state, path: @"C:\w\" + title);

    static TodoList Make(IReadOnlyList<TodoItem> all, TodoFilter? filter = null, IReadOnlySet<string>? open = null, IReadOnlySet<string>? busy = null, Coverage? coverage = null) =>
        TodoList.Of(all, filter ?? new(), open ?? Open, busy ?? new HashSet<string>(), coverage ?? Known);

    /// <summary>"[At risk 2+] a b": the plus stands for an open group. A row inside of a line of folders has a dot.</summary>
    static string Text(TodoList l) => string.Join(" ", l.Lines.Select(x => x switch
    {
        TodoGroupLine g => $"[{g.Data.Title} {g.Data.Count}{(g.Data.IsOpen ? "+" : "-")}]",
        TodoFoldersLine f => $"({f.Data.Repo} {f.Data.Count}{(f.Data.IsOpen ? "+" : "-")})",
        TodoLine t => (t.Data.Inside ? "." : "") + t.Data.Title,
        EmptyLine e => e.Data.Title,
        _ => "?"
    }));

    [Theory]
    [InlineData("todo")]
    [InlineData("todo?show=nobranch")]
    [InlineData("todo?show=main&repo=My%20shop&agents=claude%2Ccodex&find=a%26b&closed=1")]
    [InlineData("todo?find=x&item=branch%3Ax")] // a value of another part of the window stays
    public void The_address_has_the_whole_filter(string address) => Assert.Equal(address, TodoFilter.From(new(address)).PutInto(new(address)).Text);

    [Fact]
    public void An_unknown_kind_in_the_address_is_no_filter()
    {
        var f = TodoFilter.From(new("todo?show=nonsense"));
        Assert.False(f.IsOn);
        Assert.Equal("todo", f.PutInto(new("todo?show=nonsense")).Text);
    }

    [Theory]
    [InlineData("", TodoKind.CleanupEmptyBranch, true)]
    [InlineData("uncommitted", TodoKind.WorktreeUncommitted, true)]
    [InlineData("uncommitted", TodoKind.MainUncommitted, true)]
    [InlineData("uncommitted", TodoKind.BranchUnpushed, false)]
    [InlineData("main", TodoKind.MainUncommitted, true)]
    [InlineData("main", TodoKind.WorktreeUncommitted, false)]
    [InlineData("notmerged", TodoKind.BranchNotMerged, true)]
    [InlineData("notmerged", TodoKind.WorktreeUncommitted, false)]
    [InlineData("notpushed", TodoKind.BranchUnpushed, true)]
    [InlineData("notpushed", TodoKind.LocalBranchUnpushed, true)]
    [InlineData("notpushed", TodoKind.SubmoduleUnpushed, true)]
    [InlineData("notpushed", TodoKind.BranchNotMerged, false)]
    [InlineData("nobranch", TodoKind.Stash, true)]
    [InlineData("nobranch", TodoKind.HiddenSnapshot, true)]
    [InlineData("nobranch", TodoKind.OrphanFolder, false)]
    [InlineData("unknown", TodoKind.StatusUnknown, true)]
    [InlineData("unknown", TodoKind.WorktreeUnreachable, true)]
    [InlineData("folders", TodoKind.OrphanFolder, true)]
    public void A_kind_is_a_set_of_problems(string show, TodoKind kind, bool fits) => Assert.Equal(fits, new TodoFilter { Kind = show }.Fits(Item("a", kind)));

    [Fact]
    public void A_branch_with_uncommitted_files_too_is_a_branch() => Assert.True(new TodoFilter { Kind = "notmerged" }.Fits(Item("a", TodoKind.WorktreeUncommitted, unmerged: true)));

    [Fact]
    public void Commits_that_the_text_names_too_count_for_the_filter()
    {
        var files = Item("a", TodoKind.WorktreeUncommitted);
        Assert.False(new TodoFilter { Kind = "notpushed" }.Fits(files) || new TodoFilter { Kind = "nobranch" }.Fits(files));
        Assert.True(new TodoFilter { Kind = "notpushed" }.Fits(files with { Unpushed = true }));
        Assert.True(new TodoFilter { Kind = "nobranch" }.Fits(files with { Loose = true }));
    }

    [Theory]
    [InlineData("", "", "", true)]
    [InlineData("Shop", "codex,claude", "FEAT", true)]
    [InlineData("", "", "trees", true)] // the path
    [InlineData("", "", "sho", true)] // the repository
    [InlineData("Api", "", "", false)]
    [InlineData("", "codex", "", false)]
    [InlineData("", "", "fix", false)]
    public void Each_part_of_the_filter_must_fit(string repo, string agents, string text, bool fits) =>
        Assert.Equal(fits, new TodoFilter { Repo = repo, Agents = agents.Split(',', StringSplitOptions.RemoveEmptyEntries).ToHashSet(), Text = text }.Fits(Item("feat/x", agent: AgentIds.Claude, path: @"C:\trees\x")));

    [Fact]
    public void The_groups_stand_in_the_order_of_their_urgency()
    {
        TodoItem[] all = [Item("c", TodoKind.CleanupEmptyBranch, Urgency.Cleanup), Item("n", urgency: Urgency.NotMerged), Item("a"), Item("b")];
        Assert.Equal("[At risk 2+] a b [Not merged or not pushed 1+] n [Cleanup 1-]", Text(Make(all)));
        Assert.Equal("[At risk 2-] [Not merged or not pushed 1-] [Cleanup 1+] c", Text(Make(all, open: new HashSet<string> { TodoList.KeyOf(Urgency.Cleanup) })));
        Assert.Equal("[Cleanup 1+] c", Text(Make(all, new() { Text = "c" }))); // a hit in a closed group
    }

    [Fact]
    public void Many_folders_of_one_repository_are_one_line_until_it_opens()
    {
        TodoItem[] few = [Folder("1"), Folder("2"), Folder("3")];
        Assert.Equal("[At risk 3+] 1 2 3", Text(Make(few)));

        TodoItem[] many = [Folder("1"), Item("a"), .. few[1..], Folder("4"), Folder("x", "New")];
        var closed = Make(many);
        Assert.Equal("[At risk 6+] (Old 4-) a x", Text(closed));
        var key = closed.Lines[1].Key;
        Assert.Equal(["1", "2", "3", "4"], closed.Items[key].Select(t => t.Title)); // "mark all" takes these
        var open = Make(many, open: Open.Append(key).ToHashSet());
        Assert.Equal("[At risk 6+] (Old 4+) .1 .2 .3 .4 a x", Text(open));
        Assert.Equal(open.Lines.Count, open.Lines.Select(l => l.Key).Distinct().Count());
    }

    [Fact]
    public void Folders_can_be_marked_while_one_of_them_is_open()
    {
        TodoItem[] all = [Folder("1", state: TodoState.Done), Folder("2", state: TodoState.Done), Folder("3", state: TodoState.Done), Folder("4")];
        static bool AnyOpen(IReadOnlyList<TodoItem> l) => Assert.Single(Make(l, new() { Closed = true }).Lines.OfType<TodoFoldersLine>()).Data.AnyOpen;
        Assert.True(AnyOpen(all));
        Assert.False(AnyOpen([.. all[..3], Folder("4", state: TodoState.Snoozed)]));
    }

    [Fact]
    public void Done_and_snoozed_items_are_counted_until_the_user_wants_to_see_them()
    {
        TodoItem[] all = [Item("a"), Item("d", state: TodoState.Done), Item("s", state: TodoState.Snoozed), Item("other", repo: "Api", state: TodoState.Done)];
        var l = Make(all, new() { Repo = "Shop" });
        Assert.Equal("[At risk 1+] a", Text(l));
        Assert.Equal(2, l.Hidden); // not the one that the filter hides
        Assert.Equal("[At risk 3+] a d s", Text(Make(all, new() { Repo = "Shop", Closed = true })));
    }

    [Fact]
    public void The_choices_have_what_the_filter_hides_and_what_the_user_selected()
    {
        TodoItem[] all = [Item("a", repo: "shop", agent: AgentIds.Cursor), Item("b", repo: "Api", agent: AgentIds.Claude), Item("c", repo: "Api")];
        var l = Make(all, new() { Repo = "Web", Agents = new HashSet<string> { AgentIds.Codex } });
        Assert.Equal([("Api", 2), ("shop", 1), ("Web", 0)], l.Repos);
        Assert.Equal(new[] { AgentIds.Claude, AgentIds.Codex, AgentIds.Cursor }.Order(), l.Agents.Order());
    }

    [Fact]
    public void A_row_is_busy_while_its_mark_is_written()
    {
        TodoItem a = Item("a"), b = Item("b");
        Assert.Equal([true, false], Make([a, b], busy: new HashSet<string> { a.Key }).Lines.OfType<TodoLine>().Select(l => l.Data.Busy));
    }

    [Fact]
    public void An_empty_list_says_nothing_to_do_only_when_everything_is_known()
    {
        static string Empty(IReadOnlyList<TodoItem> all, Coverage c, TodoFilter? f = null) => Assert.IsType<EmptyLine>(Assert.Single(Make(all, f, coverage: c).Lines)).ToString();
        Assert.StartsWith("Nothing to do. The branches on this computer are merged", Empty([], Known));
        Assert.EndsWith(" 1 repository is not monitored.", Empty([], Known with { Off = 1 }));
        Assert.StartsWith("Nothing to do. 1 item is done or snoozed.", Empty([Item("d", state: TodoState.Done)], Known));
        Assert.StartsWith("Nothing found until now. 1 repository is not read yet.", Empty([], Known with { Reading = 1 }));
        Assert.StartsWith("Nothing found until now. It is not known if 1 worktree has uncommitted files.", Empty([], Known with { StatusUnknown = 1 }));
        Assert.StartsWith("Nothing is checked. No repository is monitored. Go to Settings", Empty([], Known with { Monitored = 0, Off = 3 }));
        Assert.StartsWith("Nothing fits the filter.", Empty([Item("a")], Known, new() { Text = "zzz" }));
        Assert.StartsWith("Nothing to do.", Empty([], Known, new() { Text = "zzz" })); // the filter hides nothing
    }

    [Fact]
    public void The_name_for_a_screen_reader_has_the_problem_but_no_times()
    {
        var name = Make([Item("feat/x", agent: AgentIds.Claude)]).Lines[1].ToString();
        Assert.Equal("feat/x, Shop, Created by Claude. 2 commits, not merged.", name);
        Assert.StartsWith("d, Shop, No agent record found, done. ", Make([Item("d", state: TodoState.Done)], new() { Closed = true }).Lines[1].ToString());
        Assert.StartsWith("At risk, 1 item, open. ", Make([Item("a")]).Lines[0].ToString());
    }

    [Fact]
    public void A_folder_that_is_gone_cannot_be_opened()
    {
        static string? FolderOf(TodoKind kind) => Make([Item("a", kind, path: @"C:\a")]).Lines.OfType<TodoLine>().Single().Data.Folder;
        Assert.Equal(@"C:\a", FolderOf(TodoKind.WorktreeUncommitted));
        Assert.Null(FolderOf(TodoKind.CleanupMissingFolder));
    }
}
