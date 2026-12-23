using AgentRepos.Core.Engine;
using AgentRepos.Core.Model;
using static AgentRepos.Tests.Engine.EngineHarness;

namespace AgentRepos.Tests.Engine;

/// <summary>Agents that appear later, files that are locked, and the work that new chats cause.</summary>
public sealed class EngineAgentTests : IDisposable
{
    readonly EngineHarness _h = new();
    readonly FakeSource _agent = new(AgentIds.Codex);
    public EngineAgentTests() => _h.Sources.Add(_agent);
    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task An_agent_that_is_installed_later_is_read_completely()
    {
        _agent.Found = false;
        await using var e = await _h.StartAsync();
        await Until(() => _h.Monitor.Saved > 0, "end of the start"); // the timer runs after the agents
        await QuietAsync(300);
        Assert.Empty(_agent.Requests);
        Assert.Null(e.Agents.Single().LastSync);

        _agent.Found = true;
        _h.Monitor.TellAgent(AgentIds.Codex, _h.Dir["codex/sessions"]);
        await Until(() => e.Agents.Single() is { Probe.Found: true, LastSync: not null }, "sync");
        Assert.True(Assert.Single(_agent.Requests).Full);
        _h.Monitor.TellAgent(AgentIds.Codex, _h.Dir["codex/sessions"]);
        await Until(() => _agent.Requests.Count == 2, "next change");
        Assert.False(_agent.Requests.Last().Full);
    }

    [Fact]
    public async Task Files_that_could_not_be_read_are_asked_for_again()
    {
        await using var e = await _h.StartAsync(Quick with { RetrySync = [TimeSpan.FromSeconds(1)] });
        await Until(() => _agent.Requests.Count == 1 && !e.Agents.Single().Syncing, "first sync");
        _agent.FailNext = 1;
        _h.Monitor.TellAgent(AgentIds.Codex, "a");
        await Until(() => e.Agents.Single().Error is not null, "failed sync");
        // Another folder works. The error stays, because the first one is still missing.
        _h.Monitor.TellAgent(AgentIds.Codex, "b");
        await Until(() => _agent.Requests.Count >= 3 && !e.Agents.Single().Syncing, "other folder");
        Assert.NotNull(e.Agents.Single().Error);
        await Until(() => e.Agents.Single() is { Error: null, Syncing: false }, "second try");
        Assert.Equal([["a"], ["b"], ["a"]], _agent.Requests.Skip(1).Select(r => r.ChangedFolders));
        await QuietAsync(1500);
        Assert.Equal(4, _agent.Requests.Count);
    }

    [Fact]
    public async Task A_sync_that_always_fails_is_not_repeated_without_a_pause()
    {
        _agent.FailNext = int.MaxValue;
        await using var e = await _h.StartAsync(Quick with { RetrySync = [TimeSpan.FromMilliseconds(100), TimeSpan.FromMinutes(5)] });
        await Until(() => _agent.Requests.Count == 2, "second try");
        await QuietAsync(1000);
        Assert.Equal(2, _agent.Requests.Count);
        // A click on "Refresh all" does not wait.
        _agent.FailNext = 0;
        e.RefreshAll();
        await Until(() => e.Agents.Single() is { Error: null, LastSync: not null }, "sync");
    }

    [Fact]
    public async Task A_new_worktree_attributes_only_its_own_repository()
    {
        for (int i = 0; i < 10; i++) _h.Add("r" + i);
        _agent.ChatFolders = [_h.Dir["repos/r3"], _h.Dir["trees/new"]];
        await using var e = await _h.StartAsync();
        await Until(() => e.GetConversationCounts("r3").Count == 1, "chats");
        await QuietAsync();
        _h.Attributor.Runs.Clear();
        _h.Add("r5", _h.Tree("new"));
        _h.Monitor.Tell("r5", AgentRepos.Core.Git.RefreshScope.Everything);
        // The chat in the new folder belongs to the repository without a new record of the agent.
        await Until(() => e.GetConversationCounts("r5").Count == 1, "chats of the new folder");
        await QuietAsync();
        Assert.Equal(["r5"], _h.Attributor.Runs.Keys);
    }
}
