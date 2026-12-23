using AgentRepos.Core;
using AgentRepos.Core.Agents;
using AgentRepos.Core.Model;

namespace AgentRepos.Tests.Agents;

public class GitTextTests
{
    [Theory]
    [InlineData("git checkout -b feat/x", GitVerb.BranchCreate, "feat/x", null)]
    [InlineData("git -C D:/src/app switch -c feat/x origin/main", GitVerb.BranchCreate, "feat/x", null)]
    [InlineData("git worktree add -b feat/x ../wt origin/main", GitVerb.WorktreeAdd, "feat/x", "../wt")]
    [InlineData("git worktree add \"D:/a b/wt\" -b feat/x", GitVerb.WorktreeAdd, "feat/x", "D:/a b/wt")]
    [InlineData("git worktree add ../topic", GitVerb.WorktreeAdd, "topic", "../topic")]
    [InlineData("git worktree add --detach ../topic abc123", GitVerb.WorktreeAdd, null, "../topic")]
    [InlineData("git branch feat/y main", GitVerb.BranchCreate, "feat/y", null)]
    [InlineData("git branch -D old", GitVerb.BranchDelete, "old", null)]
    [InlineData("git branch -m old new", GitVerb.BranchRename, "new", null)]
    [InlineData("git push -u origin HEAD:refs/heads/feat/z", GitVerb.Push, "feat/z", null)]
    [InlineData("git push origin feat/z 2>&1 | tail -5", GitVerb.Push, "feat/z", null)]
    public void One_command(string text, GitVerb verb, string? branch, string? path)
    {
        var c = Assert.Single(GitCommandParser.Parse(text));
        Assert.Equal((verb, branch, path), (c.Verb, c.Branch, c.Path));
    }

    [Theory]
    [InlineData("git branch")] [InlineData("git branch -a")] [InlineData("git branch --list 'x*'")] [InlineData("git status")] [InlineData("echo digit -b x")] [InlineData("git log --oneline")] [InlineData("git worktree list")]
    public void Commands_that_change_nothing(string text) => Assert.Empty(GitCommandParser.Parse(text));

    [Fact]
    public void Several_commands_with_cd_and_line_continuation()
    {
        var l = GitCommandParser.Parse("cd /d/src/app && git fetch && git worktree add \\\n  -b a/b /d/wt/one origin/main\ncd \"D:/other repo\"; git commit -m x").ToList();
        Assert.Equal(("a/b", "/d/wt/one", "/d/src/app"), (l[0].Branch, l[0].Path, l[0].Folder));
        Assert.Equal((GitVerb.Commit, "D:/other repo"), (l[1].Verb, l[1].Folder));
    }

    [Fact]
    public void Variables_are_marked() => Assert.True(GitCommandParser.Parse("git worktree add -b \"$name\" ../x").Single().IsDynamic);

    [Fact]
    public void Facts_resolve_folders_and_use_the_output_of_git()
    {
        var b = new ImportBatch();
        var t = DateTimeOffset.UnixEpoch.AddDays(20000);
        GitFacts.Add(b, "conv", "call", "git worktree add -b feat/x ../wt && bash make.sh && git -C ../wt commit -qm x", "D:\\src\\app", t, t.AddSeconds(3), true,
            "Preparing worktree (new branch 'feat/x')\nPreparing worktree (new branch 'from-script')\n[feat/x 1a2b3c4] message\n[detached HEAD 5a6b7c8d] other\n");
        var add = b.GitActions[0];
        Assert.Equal((true, "d:/src/wt"), (add.Confirmed, PathNorm.Key(add.Path)));
        Assert.Contains(b.GitActions, a => a is { Branch: "from-script", Confirmed: true, Verb: GitVerb.BranchCreate });
        Assert.Equal([("1a2b3c4", "feat/x"), ("5a6b7c8d", null)], b.Commits.Select(c => (c.Sha, c.Branch)));
        Assert.Equal("d:/src/wt", PathNorm.Key(b.Commits[0].Folder));
        Assert.Equal(b.GitActions.Count, b.GitActions.Select(a => a.SourceKey).Distinct().Count());
    }

    /// <summary>The exit code belongs to the last command of a line, so a failed line does not say that git failed.</summary>
    [Theory]
    [InlineData("git worktree add ../wt && dotnet build", false, null)] [InlineData("git worktree add ../wt\ndotnet build", false, null)] [InlineData("git worktree add ../wt | tail", null, null)]
    [InlineData("git worktree add ../wt\n", false, false)] [InlineData("git worktree add ../wt && dotnet build", true, true)]
    public void Failed_line(string command, bool? result, bool? git)
    {
        var b = new ImportBatch();
        GitFacts.Add(b, "conv", "call", command, "D:\\src\\app", null, null, result, null);
        Assert.Equal(git, Assert.Single(b.GitActions).Succeeded);
    }

    [Theory]
    [InlineData("codex/documentation-sync-1234567890123456789", "jules")] [InlineData("codex/fix", "codex")] [InlineData("claude/quiet-turing-1a2b3c", "claude")]
    [InlineData("worktree-agent-0123456789abcdef", "claude")] [InlineData("feature/x", null)] [InlineData("app-fork-20261211-2041-1a2b3c4d", "antigravity")]
    public void Branch_names(string name, string? agent) => Assert.Equal(agent, NameHints.FromBranch(name));

    [Theory]
    [InlineData("D:\\Src\\App\\", "d:/src/app")] [InlineData("/d/Src/App", "d:/src/app")] [InlineData("\\\\?\\D:\\Src\\App", "d:/src/app")] [InlineData("file:///d%3A/Src/My%20App", "d:/src/my app")]
    [InlineData("file://D:/Src/App", "d:/src/app")] [InlineData("/d:/Src/App", "d:/src/app")] [InlineData("D:/Src/x/../App/./y", "d:/src/app/y")] [InlineData("/mnt/d/Src", "d:/src")] [InlineData("D:\\", "d:")]
    [InlineData("src/app", "")] [InlineData("", "")] [InlineData(null, "")] [InlineData("/home/me", "")] [InlineData("D:x", "")]
    public void Paths_have_one_key(string? path, string key) => Assert.Equal(key, PathNorm.Key(path));

    [Fact]
    public void Path_with_percent_sign_that_is_not_a_uri_stays() => Assert.Equal("D:\\a%20b", PathNorm.Native("d:/a%20b"));
}
