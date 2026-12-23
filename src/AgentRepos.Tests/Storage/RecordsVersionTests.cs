using AgentRepos.Core;
using AgentRepos.Core.Agents;
using AgentRepos.Core.Model;
using AgentRepos.Core.Storage;

namespace AgentRepos.Tests.Storage;

/// <summary>The attribution keeps the records in memory until this version changes. A change without a new version would hide an agent.</summary>
public sealed class RecordsVersionTests : IDisposable
{
    static readonly DateTimeOffset T = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    static readonly GitActionUpsert Add = new("a", "1", GitVerb.WorktreeAdd, "f", "D:/wt/f", "D:/src/app", T, null, null, false, false, "git worktree add D:/wt/f f");
    static readonly AgentWorktree Tree = new("D:/wt/x", "x", "main", "D:/src/app", T, "a", "a list");
    static readonly BranchLink Link = new("a", "x", "D:/src/app", BranchRelation.Wrote, T);
    readonly TestFolder _dir = new();
    readonly IndexStore _s;
    public RecordsVersionTests() => _s = new IndexStore(_dir["index.db"]);
    public void Dispose() { _s.Dispose(); _dir.Dispose(); }

    /// <summary>Imports a batch and tells if the records have a new version.</summary>
    bool Changes(Action<ImportBatch> fill)
    {
        long records = _s.RecordsVersion, version = _s.Version;
        var b = new ImportBatch();
        fill(b);
        _s.ForAgent(AgentIds.Claude).Commit(b);
        Assert.Equal(version + 1, _s.Version);
        return _s.RecordsVersion != records;
    }

    static ConversationUpsert Chat(string id, string? parent = null) => new() { SourceId = id, ParentSourceId = parent, Kind = parent is null ? ConversationKind.Main : ConversationKind.Subagent, Folder = "D:/src/app", LastActiveAt = T };

    [Fact]
    public void Texts_edits_tokens_and_cursors_are_no_records()
    {
        Changes(b => { b.Conversations.Add(Chat("a")); b.GitActions.Add(Add); });
        Assert.False(Changes(b =>
        {
            b.Conversations.Add(Chat("a") with { Title = "t", LastActiveAt = T.AddHours(1) });
            b.Messages.Add(new("a", "1", 1, MessageRole.User, "x", T));
            b.Paths.Add(new("a", "D:/src/app/a.cs", PathUse.Edit, T, T, 1));
            b.Usage.Add(new("u", "a", "m", T, 1, 1, 1, 1));
            b.Quota.Add(new("weekly", "Weekly", 1, null, false, false, T, null));
            b.Cursors.Add(new("D:/x.jsonl", 1, 1, "f", 1, "h", 1));
            b.State["k"] = "v";
        }));
        Assert.False(Changes(b => b.Conversations.Add(Chat("b"))));
        Assert.False(Changes(b => b.Conversations.Add(Chat("sub", "a")))); // a new subagent has no records yet
    }

    [Fact]
    public void New_and_changed_records_count_but_the_same_ones_again_do_not()
    {
        void Same(Action<ImportBatch> b) => Assert.False(Changes(b));
        void New(Action<ImportBatch> b) { Assert.True(Changes(b)); Same(b); }

        New(b => b.GitActions.Add(Add));
        New(b => b.GitActions.Add(Add with { EndedAt = T.AddMinutes(1) }));
        New(b => b.GitActions.Add(Add with { Succeeded = true }));
        New(b => b.GitActions.Add(Add with { Confirmed = true }));
        New(b => b.GitActions.Add(Add with { StartedAt = T.AddMinutes(-1) }));
        Same(b => b.GitActions.Add(Add));
        var a = Assert.Single(_s.GetRefActions());
        Assert.Equal((T.AddMinutes(-1), T.AddMinutes(1), true, true), (a.StartedAt, a.EndedAt, a.Succeeded, a.Confirmed));

        New(b => b.Worktrees.Add(Tree));
        New(b => b.Worktrees.Add(Tree with { Branch = "y", DeletionRisk = T.AddDays(1) }));
        New(b => b.Worktrees.Add(Tree with { Branch = null })); // no risk any more
        var w = Assert.Single(_s.GetAgentWorktrees());
        Assert.Equal(("y", null), (w.Branch, w.DeletionRisk));

        New(b => b.BranchLinks.Add(Link));
        New(b => b.BranchLinks.Add(Link with { At = T.AddMinutes(1) }));
        Same(b => b.BranchLinks.Add(Link with { At = null }));
        Assert.Equal(T.AddMinutes(1), Assert.Single(_s.GetBranchLinks()).At);
    }

    [Fact]
    public void A_reset_counts_when_commands_are_deleted()
    {
        Changes(b => { b.GitActions.Add(Add); b.Conversations.Add(Chat("b")); });
        Assert.Single(_s.GetRefActions());
        Assert.False(Changes(b => b.ResetConversations.Add("b")));
        Assert.True(Changes(b => b.ResetConversations.Add("a")));
        Assert.Empty(_s.GetRefActions());
    }

    [Fact]
    public void A_chat_that_moves_to_another_main_chat_takes_its_records_along()
    {
        Changes(b => { b.GitActions.Add(Add); b.Worktrees.Add(Tree); b.BranchLinks.Add(Link); });
        long before = Assert.Single(_s.GetRefActions()).ConversationId;
        Assert.True(Changes(b => b.Conversations.Add(Chat("a", "parent"))));
        long parent = Assert.Single(_s.GetRefActions()).ConversationId;
        Assert.NotEqual(before, parent);
        Assert.Equal((parent, parent), (_s.GetAgentWorktrees()[0].ConversationId, _s.GetBranchLinks()[0].ConversationId));
        Assert.False(Changes(b => b.Conversations.Add(Chat("a", "parent"))));
        // The parent of the parent arrives last: the grandchild moves too
        Assert.True(Changes(b => b.Conversations.Add(Chat("parent", "root"))));
        Assert.Equal(_s.FindConversation(AgentIds.Claude, "parent"), _s.GetRefActions()[0].ConversationId);
    }

    [Fact]
    public void A_failed_import_gives_no_new_version()
    {
        long records = _s.RecordsVersion;
        Assert.ThrowsAny<Exception>(() => Changes(b => { b.GitActions.Add(Add); b.Messages.Add(new("a", "1", 1, MessageRole.User, null!, T)); b.Commits.Add(new("a", null!, null, null, T)); }));
        Assert.Equal(records, _s.RecordsVersion);
        Assert.Empty(_s.GetRefActions());
    }

    [Fact]
    public void Records_read_while_an_agent_writes_are_never_older_than_their_version()
    {
        const int Count = 300;
        var writer = Task.Run(() => { for (int i = 0; i < Count; i++) { var b = new ImportBatch(); b.GitActions.Add(Add with { SourceKey = i.ToString() }); _s.ForAgent(AgentIds.Claude).Commit(b); } });
        while (!writer.IsCompleted) { long v = _s.RecordsVersion; Assert.True(_s.GetRefActions().Count >= v - 1); }
        Assert.Equal(Count, _s.GetRefActions().Count);
    }

    [Fact]
    public void A_small_map_uses_new_worktrees_and_leaves_other_chats_alone()
    {
        Changes(b => { b.Conversations.Add(Chat("main1")); b.Conversations.Add(Chat("gone") with { Folder = "D:/wt/f/src" }); b.Messages.Add(new("main1", "1", 1, MessageRole.User, "x", T)); b.Messages.Add(new("gone", "1", 1, MessageRole.User, "x", T)); });
        RepoRoots[] repos = [new("r", ["d:/src/app"], null)];
        _s.MapConversations(repos);
        Assert.Equal(1, _s.CountConversations(new("r")));
        Changes(b => b.GitActions.Add(Add));
        _s.MapConversations(repos, [_s.GetRefActions()[0].ConversationId]);
        Assert.Equal(1, _s.CountConversations(new("r")));
        _s.MapConversations(repos, [_s.GetConversations(new(), 0, 10).Single(c => c.SourceId == "gone").Id]);
        Assert.Equal(2, _s.CountConversations(new("r")));
    }
}
