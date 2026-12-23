using AgentRepos.Core.Agents;
using AgentRepos.Core.Model;
using AgentRepos.Core.Storage;
using static AgentRepos.Core.Storage.IndexStore;

namespace AgentRepos.Tests.Storage;

public sealed class SearchTests(SearchTests.Index index) : IClassFixture<SearchTests.Index>
{
    /// <summary>30,000 messages in 300 conversations. Many have the same time, and a part has none.</summary>
    public sealed class Index : IDisposable
    {
        public static readonly DateTimeOffset T = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        readonly TestFolder _dir = new();
        public IndexStore Store { get; }

        public Index()
        {
            Store = new(_dir["index.db"]);
            var random = new Random(7);
            foreach (var agent in (string[])[AgentIds.Claude, AgentIds.Cursor])
            {
                var b = new ImportBatch();
                for (int c = 0; c < 150; c++)
                {
                    var id = "c" + c;
                    b.Conversations.Add(new()
                    {
                        SourceId = id, Title = "Chat " + c, Folder = c % 10 == 0 ? "D:/src/small" : "D:/src/big", Archived = c % 7 == 0, LastActiveAt = c % 11 == 0 ? null : T.AddMinutes(c / 3),
                        Kind = c % 13 == 12 ? ConversationKind.Subagent : ConversationKind.Main, ParentSourceId = c % 13 == 12 ? "c" + (c - 1) : null
                    });
                    for (int m = 0; m < 100; m++)
                        b.Messages.Add(new(id, "m" + m, m, (MessageRole)(m % 4 == 3 ? 2 : m % 2), random.Next(100) == 0 ? "a rare word in the text" : random.Next(3) > 0 ? "the common text " + m : "something else",
                            (agent == AgentIds.Cursor ? m % 3 == 0 : c % 5 == 0) ? null : T.AddMinutes(random.Next(60))));
                }
                Store.ForAgent(agent).Commit(b);
            }
            Store.MapConversations([new("small", ["d:/src/small"], null), new("big", ["d:/src/big"], null)]);
        }

        public void Dispose() { Store.Dispose(); _dir.Dispose(); }
    }

    readonly IndexStore _s = index.Store;

    public static TheoryData<string, string?, string?, bool, int> Searches()
    {
        var d = new TheoryData<string, string?, string?, bool, int>();
        foreach (var text in (string[])["th", "the common", "rare", "\"common text 5\"", "nothing", "el"])
            foreach (var (repo, agent, archived) in ((string?, string?, bool)[])[(null, null, true), ("small", null, true), ("big", AgentIds.Cursor, true), (null, AgentIds.Claude, false), ("other", null, true)])
                foreach (var limit in (int[])[1, 60, 100_000]) d.Add(text, repo, agent, archived, limit);
        return d;
    }

    [Theory, MemberData(nameof(Searches))]
    public void All_ways_to_search_give_the_same_rows(string text, string? repo, string? agent, bool archived, int limit)
    {
        var filter = new ConversationFilter(repo, agent is null ? null : [agent], archived);
        var expected = _s.Search(text, filter, limit, true, SearchPlan.EachHit, default);
        foreach (var plan in (SearchPlan[])[SearchPlan.Auto, SearchPlan.NewestFirst, SearchPlan.EachConversation]) Assert.Equal(expected, _s.Search(text, filter, limit, true, plan, default));
        if (limit > 1 && text != "nothing" && repo != "other") Assert.NotEmpty(expected);
    }

    [Fact]
    public void The_newest_hits_come_first_and_a_text_without_a_time_counts_as_the_end_of_its_chat()
    {
        var chats = _s.GetConversations(new(), 0, 1000).ToDictionary(c => c.Id);
        var all = _s.Search("the", new(), 100_000);
        Assert.Contains(all, h => h.At is null);
        var expected = all.OrderByDescending(h => h.At ?? chats[h.ConversationId].LastActiveAt ?? DateTimeOffset.MinValue).ThenByDescending(h => h.MessageId).ToList();
        Assert.Equal(expected, all);
        Assert.Equal(expected.Take(50), _s.Search("the", new(), 50));
        Assert.All(all, h => Assert.Contains(SearchHit.HitStart + "the" + SearchHit.HitEnd, h.Snippet));
    }

    [Fact]
    public async Task A_cancelled_search_stops_and_the_connection_works_afterwards()
    {
        var expected = _s.Search("the", new(), 100_000).Count;
        Assert.Throws<OperationCanceledException>(() => _s.Search("the", new(), 10, ct: new(canceled: true)));
        using var end = new CancellationTokenSource();
        // The search of somebody else at the same time must not be stopped
        var other = Task.Run(() => { int n = 0; do { Assert.Equal(expected, _s.Search("the", new(), 100_000).Count); n++; } while (!end.IsCancellationRequested); return n; });
        int stopped = 0;
        for (int i = 0; i < 400 && (i < 60 || stopped == 0); i++)
        {
            using var ct = new CancellationTokenSource();
            var search = Task.Run(() => _s.Search("the", new(), 100_000, true, (SearchPlan)(i % 4), ct.Token));
            await Task.Delay(i % 5);
            ct.Cancel();
            try { Assert.Equal(expected, (await search).Count); }
            catch (OperationCanceledException e) { stopped++; Assert.Equal(ct.Token, e.CancellationToken); }
            if (i % 10 == 0) Assert.Equal(expected, _s.Search("the", new(), 100_000).Count);
        }
        Assert.NotEqual(0, stopped);
        end.Cancel();
        Assert.NotEqual(0, await other);
    }
}
