using AgentRepos.Core.Model;
using AgentRepos.Core.Storage;

namespace AgentRepos.Tests.Storage;

public sealed class SettingsStoreTests : IDisposable
{
    readonly TestFolder _dir = new();
    readonly string _file;
    public SettingsStoreTests() => _file = _dir["settings.json"];
    public void Dispose() => _dir.Dispose();

    static AppSettings Dark(AppSettings s) => s with { Theme = "dark" };

    [Theory]
    [InlineData(FileShare.ReadWrite)] [InlineData(FileShare.ReadWrite | FileShare.Delete)] [InlineData(FileShare.None)]
    public void A_change_counts_when_another_program_holds_the_file_and_is_saved_later(FileShare share)
    {
        var s = new SettingsStore(_file, TimeSpan.FromMilliseconds(50));
        s.Update(x => x with { IdleHours = 72 });
        var before = File.ReadAllText(_file);
        var seen = new List<(AppSettings Old, AppSettings Now, string? Problem)>();
        s.Changed += (old, now) => { lock (seen) seen.Add((old, now, s.SaveProblem)); };
        using (new FileStream(_file, FileMode.Open, FileAccess.Read, share))
        {
            Assert.Equal("dark", s.Update(Dark).Theme);
            Assert.Equal(("dark", 72), (s.Current.Theme, s.Current.IdleHours));
            Assert.NotNull(s.SaveProblem);
            Thread.Sleep(200);
            Assert.NotNull(s.SaveProblem);
        }
        Assert.True(SpinWait.SpinUntil(() => { lock (seen) return seen.Count == 2; }, 30_000));
        Assert.Null(s.SaveProblem);
        Assert.NotEqual(before, File.ReadAllText(_file));
        Assert.Equal(("dark", 72), (new SettingsStore(_file).Current.Theme, new SettingsStore(_file).Current.IdleHours));
        Assert.Equal(("auto", "dark"), (seen[0].Old.Theme, seen[0].Now.Theme));
        // The second event tells the pages that the problem is over
        Assert.Same(seen[1].Old, seen[1].Now);
        Assert.Equal((false, true), (seen[0].Problem is null, seen[1].Problem is null));
    }

    [Fact]
    public void The_next_change_also_saves_the_one_before()
    {
        var s = new SettingsStore(_file, TimeSpan.FromHours(1));
        s.Update(x => x with { IdleHours = 72 });
        using (new FileStream(_file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) s.Update(Dark);
        Assert.NotNull(s.SaveProblem);
        s.Update(x => x with { CloseToTray = false });
        Assert.Null(s.SaveProblem);
        var again = new SettingsStore(_file).Current;
        Assert.Equal(("dark", false, 72), (again.Theme, again.CloseToTray, again.IdleHours));
    }

    [Fact]
    public async Task A_file_that_is_locked_at_the_start_is_read_when_it_is_free()
    {
        new SettingsStore(_file).Update(Dark);
        var held = new FileStream(_file, FileMode.Open, FileAccess.Read, FileShare.None);
        var free = Task.Delay(300).ContinueWith(_ => held.Dispose());
        Assert.Equal("dark", new SettingsStore(_file).Current.Theme);
        await free;
    }

    [Fact]
    public void A_file_that_stays_locked_is_never_replaced_by_empty_settings()
    {
        new SettingsStore(_file).Update(Dark);
        using (new FileStream(_file, FileMode.Open, FileAccess.Read, FileShare.None)) Assert.ThrowsAny<IOException>(() => new SettingsStore(_file));
        Assert.Equal("dark", new SettingsStore(_file).Current.Theme);
        Assert.Single(Directory.GetFiles(_dir.Path));
    }
}
