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
        s.Update(x => x with { CloseToTray = true });
        Assert.Null(s.SaveProblem);
        var again = new SettingsStore(_file).Current;
        Assert.Equal(("dark", true, 72), (again.Theme, again.CloseToTray, again.IdleHours));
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
        Assert.Empty(Damaged);
    }

    [Fact]
    public void Old_settings_end_the_app_with_the_window_until_the_user_selects_the_notification_area()
    {
        Assert.False(new AppSettings().CloseToTray);
        File.WriteAllText(_file, """{"Version":1,"CloseToTray":true,"IdleHours":72}""");
        var s = new SettingsStore(_file);
        Assert.Equal((2, false, 72), (s.Current.Version, s.Current.CloseToTray, s.Current.IdleHours));
        s.Update(x => x with { CloseToTray = true });
        Assert.True(new SettingsStore(_file).Current.CloseToTray);
    }

    // ---------- a damaged file ----------

    string[] Damaged => Directory.GetFiles(_dir.Path, "*.damaged-*");
    static AppSettings OneRepo(AppSettings s) => s with { Repos = [new() { Id = "r1", Path = "D:\\src\\app" }], IdleHours = 72 };

    public static readonly TheoryData<string> Damage = new("", "\0\0\0\0\0\0", "null", "{ not json", """{"Repos":[{"Id":"r1","Path":"D:\\src""", """{"Repos":null}""", """{"Repos":[{"Path":"D:\\src\\app"}]}""");

    [Theory, MemberData(nameof(Damage))]
    public void A_damaged_file_gives_the_last_good_settings_and_tells_it_once(string damage)
    {
        new SettingsStore(_file).Update(OneRepo);
        File.WriteAllText(_file, damage);
        var s = new SettingsStore(_file);
        Assert.Equal(("r1", 72), (Assert.Single(s.Current.Repos).Id, s.Current.IdleHours));
        var kept = Assert.Single(Damaged);
        Assert.Equal(damage, File.ReadAllText(kept));
        Assert.Contains(kept, s.LoadProblem);
        Assert.Null(s.SaveProblem);
        // The file is good again
        var next = new SettingsStore(_file);
        Assert.Equal(("r1", null), (Assert.Single(next.Current.Repos).Id, next.LoadProblem));
    }

    [Theory, MemberData(nameof(Damage))]
    public void Without_a_good_copy_each_start_tells_the_damage_until_the_user_changes_something(string damage)
    {
        File.WriteAllText(_file, damage);
        for (int start = 0; start < 2; start++)
        {
            var s = new SettingsStore(_file);
            Assert.Empty(s.Current.Repos);
            Assert.Contains(Assert.Single(Damaged), s.LoadProblem);
        }
        var last = new SettingsStore(_file);
        last.Update(OneRepo);
        Assert.Null(last.LoadProblem);
        Assert.Null(new SettingsStore(_file).LoadProblem);
        Assert.Equal(damage, File.ReadAllText(Assert.Single(Damaged)));
    }

    [Fact]
    public void A_file_that_is_gone_gives_the_last_good_settings()
    {
        new SettingsStore(_file).Update(OneRepo);
        File.Delete(_file);
        var s = new SettingsStore(_file);
        Assert.Single(s.Current.Repos);
        Assert.NotNull(s.LoadProblem);
        Assert.Null(new SettingsStore(_file).LoadProblem);
        Assert.Empty(Damaged);
    }

    [Fact]
    public void The_first_start_has_no_problem()
    {
        var s = new SettingsStore(_file);
        Assert.Equal((0, null, null), (s.Current.Repos.Count, s.LoadProblem, s.SaveProblem));
        Assert.Empty(Directory.GetFiles(_dir.Path));
    }

    [Fact]
    public void A_small_mistake_of_a_person_is_not_damage_and_the_edit_is_also_in_the_copy()
    {
        new SettingsStore(_file).Update(OneRepo);
        File.WriteAllText(_file, """
            {
              // my repositories
              "Repos": [ { "Id": "r1", "Path": "D:\\src\\app" }, { "Id": "r2", "Path": "D:\\src\\web" }, ],
              "IdleHours": "48",
            }
            """);
        var s = new SettingsStore(_file);
        Assert.Equal((2, 48, null), (s.Current.Repos.Count, s.Current.IdleHours, s.LoadProblem));
        Assert.Empty(Damaged);
        File.WriteAllText(_file, "");
        Assert.Equal(2, new SettingsStore(_file).Current.Repos.Count);
    }

    // ---------- the end of the app ----------

    [Fact]
    public void The_end_of_the_app_saves_a_change_that_waits()
    {
        var s = new SettingsStore(_file, TimeSpan.FromHours(1));
        s.Update(x => x with { IdleHours = 72 });
        using (new FileStream(_file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            s.Update(Dark);
            // Still locked: the end of the app does not wait long
            var clock = System.Diagnostics.Stopwatch.StartNew();
            s.Flush();
            Assert.InRange(clock.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(10));
            Assert.NotNull(s.SaveProblem);
        }
        s.Flush();
        Assert.Null(s.SaveProblem);
        Assert.Equal("dark", new SettingsStore(_file).Current.Theme);
    }
}
