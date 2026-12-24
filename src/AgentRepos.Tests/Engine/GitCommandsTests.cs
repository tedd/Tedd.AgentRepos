using System.Diagnostics;
using AgentRepos.Core.Engine;
using AgentRepos.Core.Git;
using AgentRepos.Core.Model;
using AgentRepos.Tests.Git;
using static AgentRepos.Tests.Engine.EngineHarness;

namespace AgentRepos.Tests.Engine;

public sealed class GitCommandsTests : IDisposable
{
    const string Main = @"D:\src\shop", Folder = @"D:\wt\x";
    const string Tip = "1234567890123456789012345678901234567890", Lost = "abcdefabcdefabcdefabcdefabcdefabcdefabcd";
    readonly TestFolder _dir = new();
    public void Dispose() => _dir.Dispose();

    static readonly BranchInfo Open = Branch("agent/x", "x") with { Tip = Tip };
    static readonly BranchInfo Merged = Open with { Merge = MergeState.Merged, Ahead = 0, Unpushed = 0 };
    static readonly WorktreeInfo Tree = new() { Id = "x", Path = Folder, Branch = "agent/x", Head = Tip, Work = Clean };
    static readonly WorktreeInfo Detached = Tree with { Branch = null };
    static readonly WorktreeInfo Gone = Tree with { Exists = false, Missing = WorktreeMissing.Deleted, Work = null };

    static List<CopyCommand> For(BranchInfo? b, WorktreeInfo? w, params WorktreeInfo[] others)
    {
        var s = new RepoSnapshot { RepoId = "r", Path = Main, State = RepoState.Ok, RemoteUrl = "https://example.invalid/r", LocalBranches = ["main"], Branches = [Branch("main") with { Merge = MergeState.Integration }], Worktrees = [.. others, .. w is null ? [] : new[] { w }] };
        return [.. GitCommands.For(new ItemDetails { Repo = new(new() { Id = "r", Path = Main }, s, new Dictionary<string, ItemAttribution>()), ItemKey = "x", Branch = b, Worktree = w })];
    }
    static IEnumerable<string> Labels(IEnumerable<CopyCommand> l) => l.Select(c => c.Label);

    // ---------- names ----------

    [Theory]
    [InlineData("feature/a-1", true)]
    [InlineData(@"C:\Program Files (x86)\a", true)]
    [InlineData("a#b@c+d=e,f", true)]
    [InlineData("stash@{0}", true)]
    [InlineData("-d", true)]
    [InlineData("it's", false)]
    [InlineData("a&b", false)]
    [InlineData("a|b", false)]
    [InlineData("a;b", false)]
    [InlineData("a$b", false)]
    [InlineData("a`b", false)]
    [InlineData("a\"b", false)]
    [InlineData("a<b", false)]
    [InlineData("a>b", false)]
    [InlineData("100%", false)]
    [InlineData("a!b", false)]
    [InlineData("a^b", false)]
    [InlineData("a\nb", false)]
    [InlineData("a\tb", false)]
    public void Names_with_characters_that_a_shell_changes_give_no_command(string name, bool safe)
    {
        Assert.Equal(safe, GitCommands.IsSafe(name));
        Assert.Equal(safe, GitCommands.Push(Main, name) is not null);
        Assert.Equal(safe, GitCommands.Status(name) is not null);
    }

    [Fact]
    public void Quotation_marks_and_invisible_characters_of_other_languages_are_not_safe_but_letters_are()
    {
        Assert.False(GitCommands.IsSafe(""));
        // The four typographic marks end a text in PowerShell. Then the marks of double quotes, a line separator, an invisible sign, a sign that turns the text around, and half a character.
        foreach (int c in (int[])[0x2018, 0x2019, 0x201A, 0x201B, 0x201C, 0x201D, 0x201E, 0x2028, 0x200B, 0x202E, 0xD800]) Assert.False(GitCommands.IsSafe("a" + (char)c + "b"), c.ToString("X"));
        // Norwegian, Russian, Japanese, a rare Chinese letter of two units, and an accent as a character of its own.
        foreach (var s in (string[])["bl" + (char)0xE5 + "b" + (char)0xE6 + "r", char.ConvertFromUtf32(0x0436), char.ConvertFromUtf32(0x65E5), char.ConvertFromUtf32(0x20BB7), "e" + (char)0x301]) Assert.True(GitCommands.IsSafe(s), s);
        for (int c = 0x2018; c <= 0x201B; c++) Assert.Equal("'a" + (char)c + (char)c + "b'", GitCommands.Quote("a" + (char)c + "b"));
    }

    [Fact]
    public void Names_that_look_like_an_option_or_a_forced_push_stay_names()
    {
        Assert.Equal(@"git -C 'D:\src\shop' push -u origin 'refs/heads/+main'", GitCommands.Push(Main, "+main"));
        Assert.Equal(@"git -C 'D:\src\shop' push -u origin refs/heads/--mirror", GitCommands.Push(Main, "--mirror"));
        Assert.Equal(@"git -C 'D:\src\shop' branch -d -- '-x'", GitCommands.DeleteBranch(Main, "-x"));
        Assert.Equal(@"git -C 'D:\src\shop' update-ref --no-deref -d refs/heads/-x " + Tip, GitCommands.ForceDeleteBranch(Main, "-x", Tip));
        Assert.Null(GitCommands.ForceDeleteBranch(Main, "x", "main"));
        Assert.Equal(@"git -C 'D:\src\shop' switch -- '-x'", GitCommands.Switch(Main, "-x"));
        Assert.Equal(@"git -C 'D:\src\shop' diff refs/heads/main...refs/heads/-x", GitCommands.Diff(Main, "refs/heads/main", "-x"));
        Assert.Equal(@"git -C 'D:\a b' worktree prune -v", GitCommands.PruneWorktrees(@"D:\a b\"));
    }

    [Fact]
    public async Task The_commands_work_in_PowerShell_and_in_bash()
    {
        string[] names = ["feature/a", "-x", "+main", "a#b@c+d=e,f", "bl" + (char)0xE5 + "b" + (char)0xE6 + "r"];
        var repo = new GitRepo(_dir, "my repo (x86)");
        var tip = repo.Commit("a", ("a.txt", "a"));
        var git = Path.GetDirectoryName(GitRunner.Locate()!)!;
        var bash = new[] { @"..\bin\bash.exe", @"..\..\bin\bash.exe", @"..\usr\bin\bash.exe" }.Select(p => Path.GetFullPath(p, git)).FirstOrDefault(File.Exists);
        foreach (var shell in (string?[])["powershell.exe", bash])
        {
            if (shell is null) continue;
            // git itself makes no branch with "-" in front, but other tools can.
            foreach (var n in names) repo.Run("update-ref", "refs/heads/" + n, tip);
            var tree = _dir["trees/one (1)"];
            repo.Run("worktree", "add", "-q", "--detach", tree);
            File.Delete(Path.Combine(tree, ".git")); // "remove" refuses without this file
            string[] commands = [.. names.Select(n => GitCommands.Diff(repo.Path, "refs/heads/main", n)!), .. names.Select(n => GitCommands.ForceDeleteBranch(repo.Path, n, tip)!), GitCommands.RepairWorktrees(repo.Path)!, GitCommands.RemoveWorktree(repo.Path, tree)!, GitCommands.BranchFromCommit(repo.Path, "rescue/12345678", tip)!];
            // A script file, because the way through the command line has its own rules for quotation marks. PowerShell 5 needs the mark at the start to know the encoding.
            var file = _dir.Write(shell == bash ? "run.sh" : "run.ps1", (shell == bash ? "" : ((char)0xFEFF).ToString()) + string.Join("\n", commands) + "\n");
            var psi = new ProcessStartInfo(shell, shell == bash ? [file] : ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", file]) { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            psi.Environment["PATH"] = git + ";" + psi.Environment["PATH"];
            foreach (var (k, v) in GitRepo.Environment(_dir)) psi.Environment[k] = v;
            using var p = Process.Start(psi)!;
            var error = p.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
            var o = await p.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken) + await error;
            await p.WaitForExitAsync(TestContext.Current.CancellationToken);
            Assert.True("refs/heads/main\nrefs/heads/rescue/12345678" == repo.Run("for-each-ref", "--format=%(refname)", "refs/heads"), shell + ": " + o);
            Assert.False(Directory.Exists(tree), shell + ": " + o);
            repo.Run("branch", "-D", "rescue/12345678");
        }
    }

    [Theory]
    [InlineData(@"D:\Code\my repo\", "git config --global --add safe.directory 'D:/Code/my repo'")]
    [InlineData(@"D:\Code\a&b", null)]
    public void A_folder_of_another_account_can_be_trusted(string path, string? command) => Assert.Equal(command, GitCommands.Trust(path));

    // ---------- the commands for one item ----------

    [Fact]
    public void An_open_branch_can_be_looked_at_and_pushed()
    {
        Assert.Equal([new("See what the branch adds", @"git -C 'D:\src\shop' diff refs/heads/main...refs/heads/agent/x"), new("Push the branch", @"git -C 'D:\wt\x' push -u origin refs/heads/agent/x")], For(Open, Tree));
        Assert.Equal(["See the uncommitted files", "See what the branch adds"], Labels(For(Open with { Unpushed = 0 }, Tree with { Work = Dirty() })));
    }

    [Fact]
    public void A_local_branch_with_new_commits_can_be_pushed_and_nothing_is_deleted()
    {
        var b = Branch("main") with { Merge = MergeState.Integration, Ahead = 0, Unpushed = 2 }; var home = Tree with { Id = "", Path = Main, Branch = "main", IsMain = true };
        Assert.Equal([new("Push the branch", @"git -C 'D:\src\shop' push -u origin refs/heads/main")], For(b, home));
        Assert.Empty(For(b with { Unpushed = 0 }, home));
    }

    [Fact]
    public void A_local_branch_that_exists_only_on_the_remote_is_compared_with_the_remote_copy()
    {
        var s = new RepoSnapshot { RepoId = "r", Path = Main, State = RepoState.Ok, LocalBranches = ["main"], Branches = [Open] };
        var c = GitCommands.For(new ItemDetails { Repo = new(new() { Id = "r", Path = Main }, s, new Dictionary<string, ItemAttribution>()), ItemKey = "x", Branch = Open });
        Assert.Contains("refs/remotes/origin/main...refs/heads/agent/x", Assert.Single(c).Text);
    }

    static readonly CopyCommand Remove = new("Remove the worktree", @"git -C 'D:\src\shop' worktree remove 'D:\wt\x'"), Prune = new("Remove the entries of missing folders", @"git -C 'D:\src\shop' worktree prune -v");

    [Theory] [InlineData(MergeState.Merged)] [InlineData(MergeState.NoCommits)]
    public void A_merged_branch_can_be_removed_with_its_clean_folder(MergeState state)
    {
        var b = Merged with { Merge = state }; var delete = new CopyCommand("Delete the branch", @"git -C 'D:\src\shop' branch -d agent/x");
        Assert.Equal([Remove, delete], For(b, Tree));
        Assert.Equal([Prune, delete], For(b, Gone));
        Assert.Equal([delete], For(b with { WorktreeId = null }, null));
    }

    /// <summary>git itself does not see that the branch is merged. Then the command names the tested commit, and it waits until no worktree has the branch.</summary>
    [Theory] [InlineData(MergeState.MergedByRebase)] [InlineData(MergeState.MergedBySquash)] [InlineData(MergeState.MergedEarlier)]
    public void A_forced_deletion_is_only_for_the_tested_commit(MergeState state)
    {
        var b = Merged with { Merge = state };
        Assert.Equal([Remove, new("Delete the branch", null, "Remove the worktree first.")], For(b, Tree));
        Assert.Equal([Prune, new("Delete the branch", null, "Remove the entries of missing folders first.")], For(b, Gone));
        Assert.Equal([new("Delete the branch", @"git -C 'D:\src\shop' update-ref --no-deref -d refs/heads/agent/x " + Tip)], For(b with { WorktreeId = null }, null));
    }

    [Theory] [InlineData("not monitored", "does not monitor")] [InlineData("error", "cannot read")] [InlineData("reading", "reads this repository now")]
    public void An_old_state_gives_no_command_that_deletes(string why, string reason)
    {
        List<CopyCommand> Old(BranchInfo? b, WorktreeInfo? w)
        {
            var s = new RepoSnapshot { RepoId = "r", Path = Main, State = why == "error" ? RepoState.Error : RepoState.Ok, RemoteUrl = "https://example.invalid/r", LocalBranches = ["main"], Branches = [Branch("main") with { Merge = MergeState.Integration }], Worktrees = w is null ? [] : [w] };
            return [.. GitCommands.For(new ItemDetails { Repo = new(new() { Id = "r", Path = Main, Monitored = why != "not monitored" }, s, new Dictionary<string, ItemAttribution>()), ItemKey = "x", Branch = b, Worktree = w, Reading = why == "reading" })];
        }
        void Check(int n, List<CopyCommand> l) { Assert.Equal(n, l.Count); Assert.All(l, c => { Assert.Null(c.Text); Assert.Contains(reason, c.Reason); }); }
        foreach (var state in (MergeState[])[MergeState.Merged, MergeState.NoCommits, MergeState.MergedBySquash])
        {
            var b = Merged with { Merge = state };
            Check(2, Old(b, Tree)); Check(2, Old(b, Gone)); Check(1, Old(b with { WorktreeId = null }, null));
        }
        Check(1, Old(null, Detached));
        // These destroy nothing.
        Assert.Equal(["See what the branch adds", "Push the branch"], Labels(Old(Open, Tree).Where(c => c.Text is not null)));
        Assert.Equal(["Keep the commits on a branch"], Labels(Old(null, Detached with { UniqueCommits = 1 }).Where(c => c.Text is not null)));
    }

    [Fact]
    public void A_branch_that_moved_after_the_test_stays()
    {
        var repo = new GitRepo(_dir);
        repo.Commit("a", ("a.txt", "a"));
        repo.Run("switch", "-q", "-c", "agent/x"); var tested = repo.Commit("one", ("b.txt", "b")); var command = GitCommands.ForceDeleteBranch(repo.Path, "agent/x", tested)!;
        var moved = repo.Commit("two", ("c.txt", "c")); repo.Run("switch", "-q", "main");
        // All parts of this command are free of spaces.
        string[] args = [.. command.Split(' ')[3..]];
        Assert.Contains("expected " + tested, Assert.Throws<InvalidOperationException>(() => repo.Run(args)).Message);
        Assert.Equal(moved, repo.Run("rev-parse", "agent/x"));
        repo.Run("update-ref", "refs/heads/agent/x", tested);
        repo.Run(args);
        Assert.Equal("refs/heads/main", repo.Run("for-each-ref", "--format=%(refname)"));
    }

    [Fact]
    public void A_folder_that_is_not_known_to_be_clean_gets_no_command_that_deletes()
    {
        Assert.Empty(For(Merged, Tree with { Work = null }));
        Assert.Equal(["See the status of the folder"], Labels(For(Merged, Tree with { StatusError = "locked" })));
        Assert.Equal(["See the uncommitted files"], Labels(For(Merged, Tree with { Work = Dirty() })));
        Assert.Empty(For(Merged, Tree with { Operation = GitOperation.Rebase }));
        Assert.Empty(For(Merged, Tree with { HasSubmodules = true }));
        Assert.Equal([new("See the commits in ext/lib", @"git -C 'D:\wt\x\ext\lib' log HEAD --branches --not --remotes")], For(Merged, Tree with { HasSubmodules = true, ModuleWork = [new("ext/lib", Tip, 1, 0, null), new("b", Tip, 0, 1, null)] }));
        Assert.Empty(For(Merged with { WorktreeId = "" }, Tree with { Id = "", Path = Main, IsMain = true }));
    }

    [Theory]
    [InlineData(1, "Remove the worktree and 1 ignored file or folder")]
    [InlineData(1200, "Remove the worktree and 1,200 ignored files or folders")]
    public void The_label_says_that_ignored_files_go_too(int n, string label) =>
        Assert.Equal(label, For(Merged, Tree with { Work = Clean with { Ignored = [".env"], IgnoredTotal = n } })[0].Label);

    [Fact]
    public void Commits_that_a_reset_removed_can_be_kept_and_nothing_is_deleted()
    {
        var keep = new CopyCommand("Keep the removed commits on a branch", @"git -C 'D:\src\shop' branch rescue/abcdefab " + Lost);
        Assert.Equal([keep], For(Merged with { DroppedTip = Lost, DroppedCommits = 2 }, Tree));
        Assert.Equal([keep], For(Merged with { DroppedTip = Lost, DroppedCommits = 2, WorktreeId = null }, null));
        Assert.Equal([keep], For(null, Detached with { DroppedTip = Lost, DroppedCommits = 2 }));
        Assert.Equal([keep], For(null, Detached with { DroppedTip = Lost, DroppedCommits = 2, Exists = false, Missing = WorktreeMissing.Deleted, Work = null }));
        Assert.Contains(keep, For(Open with { DroppedTip = Lost, DroppedCommits = 2 }, Tree));
        // Each row of lost commits needs a branch, also when both items have some
        var other = new CopyCommand(keep.Label, @"git -C 'D:\src\shop' branch rescue/" + Tip[..8] + " " + Tip);
        Assert.Equal([keep, other], For(Merged with { DroppedTip = Lost, DroppedCommits = 3, OtherDroppedTips = [Tip] }, Tree with { DroppedTip = Tip, DroppedCommits = 1 }));
    }

    [Fact]
    public void A_worktree_without_a_branch_is_removed_only_when_all_its_commits_are_somewhere_else()
    {
        Assert.Equal(["Remove the worktree"], Labels(For(null, Detached)));
        Assert.Equal([new("Keep the commits on a branch", @"git -C 'D:\src\shop' branch rescue/12345678 " + Tip)], For(null, Detached with { UniqueCommits = 1 }));
        Assert.Equal(["Keep the commits on a branch"], Labels(For(null, Gone with { Branch = null, UniqueCommits = 1 })));
        Assert.Empty(For(null, Tree)); // the branch is not known
    }

    [Fact]
    public void Prune_acts_on_all_missing_folders_so_each_of_them_must_be_harmless()
    {
        Assert.Equal([new("Remove the entries of missing folders", @"git -C 'D:\src\shop' worktree prune -v")], For(Open with { Unpushed = 0 }, Gone).Skip(1));
        Assert.Equal(["Remove the entries of missing folders", "Delete the branch"], Labels(For(Merged, Gone)));
        WorktreeInfo[] harmful =
        [
            Gone with { Id = "y", Branch = null, UniqueCommits = 1 }, Gone with { Id = "y", Branch = null, DroppedTip = Lost }, Gone with { Id = "y", Missing = WorktreeMissing.NotReachable },
            Gone with { Id = "y", Missing = WorktreeMissing.NoGitFile }, Gone with { Id = "y", Missing = WorktreeMissing.NetworkPath }, Gone with { Id = "y", Missing = WorktreeMissing.None }
        ];
        foreach (var other in harmful)
        {
            Assert.Empty(For(Merged, Gone, other));
            Assert.DoesNotContain(For(null, other), c => !c.Label.StartsWith("Keep") && !c.Label.StartsWith("Write"));
        }
    }

    [Fact]
    public void A_folder_without_its_git_file_can_be_connected_again()
    {
        var w = Gone with { Missing = WorktreeMissing.NoGitFile };
        Assert.Equal([new("Write the missing .git file of the folder again", @"git -C 'D:\src\shop' worktree repair")], For(Merged, w));
        Assert.Equal(["Write the missing .git file of the folder again", "Keep the commits on a branch"], Labels(For(null, w with { Branch = null, UniqueCommits = 1 })));
    }

    [Fact]
    public void An_unsafe_name_keeps_its_entry_without_a_text()
    {
        const string unsafeName = "A name has characters that are not safe in all shells.";
        Assert.Equal([new("See what the branch adds", null, unsafeName), new("Push the branch", null, unsafeName)], For(Open with { Name = "x;y" }, null));
        Assert.Equal([new("Remove the worktree", null, unsafeName), new("Delete the branch", @"git -C 'D:\src\shop' branch -d agent/x")], For(Merged, Tree with { Path = @"D:\R&D\x" }));
    }

    [Fact]
    public void An_id_that_is_not_an_id_gives_no_command()
    {
        Assert.Empty(For(null, Detached with { UniqueCommits = 1, Head = "" }));
        Assert.Empty(For(null, Detached with { UniqueCommits = 1, Head = "main; echo" }));
    }
}
