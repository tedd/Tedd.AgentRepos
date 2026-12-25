using System.Net;
using System.Security.Cryptography;
using AgentRepos.AppParts;
using AgentRepos.Core.Storage;
using AgentRepos.Core.Updates;

namespace AgentRepos.Tests.Updates;

public sealed class UpdaterTests : IDisposable
{
    const string Files = "https://github.com/tedd/Tedd.AgentRepos/releases/download/v0.2.0/";
    static readonly byte[] Setup = [.. Enumerable.Range(0, 300_000).Select(i => (byte)(i * 7))];

    readonly TestFolder _dir = new();
    readonly SettingsStore _settings;
    readonly Server _server = new();
    readonly Updater _updater;

    public UpdaterTests()
    {
        _settings = new(_dir["settings.json"]);
        _updater = New("0.1.0");
        _server.Pages[ReleaseFeed.GitHub.AbsoluteUri] = Json("v0.2.0");
        _server.Pages[Files + ReleaseFeed.SetupName] = Setup;
        _server.Pages[Files + ReleaseFeed.SetupName + ".sha256"] = Text(Convert.ToHexStringLower(SHA256.HashData(Setup)) + "  " + ReleaseFeed.SetupName + "\n");
    }

    public void Dispose() { _updater.Dispose(); _dir.Dispose(); }

    Updater New(string version) => new(_settings, _dir["updates"], new(version), handler: _server);
    static byte[] Text(string s) => System.Text.Encoding.UTF8.GetBytes(s);
    static byte[] Json(string tag, string files = Files, string more = "") => Text($$"""
        { "tag_name": "{{tag}}", "html_url": "https://github.com/tedd/Tedd.AgentRepos/releases/tag/{{tag}}", "draft": false, "prerelease": false {{more}}, "assets": [
          { "name": "{{ReleaseFeed.SetupName}}", "browser_download_url": "{{files}}{{ReleaseFeed.SetupName}}" },
          { "name": "{{ReleaseFeed.SetupName}}.sha256", "browser_download_url": "{{files}}{{ReleaseFeed.SetupName}}.sha256" } ] }
        """);
    static CancellationToken Stop => TestContext.Current.CancellationToken;

    sealed class Server : HttpMessageHandler
    {
        public readonly Dictionary<string, byte[]> Pages = [];
        public readonly List<HttpRequestMessage> Requests = [];
        public Task Wait = Task.CompletedTask;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken stop)
        {
            Requests.Add(request);
            if (request.RequestUri!.AbsoluteUri.EndsWith(".exe")) await Wait.WaitAsync(stop);
            return Pages.TryGetValue(request.RequestUri.AbsoluteUri, out var b) ? new(HttpStatusCode.OK) { Content = new ByteArrayContent(b) } : new(HttpStatusCode.NotFound);
        }
    }

    [Fact]
    public async Task A_newer_version_asks_the_user_and_loads_nothing_before_the_answer()
    {
        Release? told = null; _updater.Found += r => told = r;
        var r = await _updater.LookAsync(byUser: false);
        Assert.Equal(new(0, 2, 0), r!.Version);
        Assert.Same(r, told);
        Assert.Equal(UpdateStep.Ask, _updater.State.Step);
        Assert.Equal("AgentRepos 0.2.0 is available. You use 0.1.0.", UpdateTexts.Of(_updater.State, _updater.Current));
        Assert.Null(_updater.TakeSetup());
        Assert.Equal("AgentRepos", Assert.Single(_server.Requests).Headers.UserAgent.ToString());
    }

    [Theory]
    [InlineData("0.2.0")] [InlineData("0.2.1")] [InlineData("0.10.0")]
    public async Task The_same_or_an_older_version_is_no_update(string own)
    {
        using var u = New(own);
        Assert.Null(await u.LookAsync(byUser: true));
        Assert.Equal(UpdateStep.None, u.State.Step);
    }

    [Fact]
    public async Task No_release_yet_is_no_error()
    {
        _server.Pages.Clear();
        Assert.Null(await _updater.LookAsync(byUser: true));
    }

    [Fact]
    public async Task Now_loads_the_file_and_asks_for_the_installation()
    {
        int install = 0; _updater.InstallNow += () => install++;
        await _updater.LookAsync(byUser: false);
        await _updater.LoadAsync(now: true);
        Assert.Equal(1, install);
        Assert.Equal(Setup, await File.ReadAllBytesAsync(_updater.TakeSetup()!, Stop));
    }

    [Fact]
    public async Task At_the_end_loads_the_file_and_waits()
    {
        int install = 0; _updater.InstallNow += () => install++;
        await _updater.LookAsync(byUser: false);
        await _updater.LoadAsync(now: false);
        Assert.Equal((0, UpdateStep.Ready), (install, _updater.State.Step));
        Assert.NotNull(_updater.TakeSetup());
        // The look of the next day does not ask again.
        await _updater.LookAsync(byUser: false);
        Assert.Equal(UpdateStep.Ready, _updater.State.Step);
        // The user can still decide for "now".
        await _updater.LoadAsync(now: true);
        Assert.Equal(1, install);
    }

    [Fact]
    public async Task The_choice_can_change_while_the_file_loads()
    {
        var gate = new TaskCompletionSource(); _server.Wait = gate.Task;
        int install = 0; _updater.InstallNow += () => install++;
        await _updater.LookAsync(byUser: false);
        var load = _updater.LoadAsync(now: true);
        await _updater.LoadAsync(now: false);
        gate.SetResult();
        await load;
        Assert.Equal((0, UpdateStep.Ready), (install, _updater.State.Step));
    }

    [Fact]
    public async Task A_skipped_version_comes_back_only_when_the_user_looks_or_a_later_one_exists()
    {
        await _updater.LookAsync(byUser: false);
        await _updater.LoadAsync(now: false);
        _updater.Skip();
        Assert.Equal(UpdateStep.None, _updater.State.Step);
        Assert.Null(_updater.TakeSetup());
        Assert.Empty(Directory.GetFiles(_dir["updates"]));
        Assert.Null(await _updater.LookAsync(byUser: false));

        using var next = New("0.1.0"); // after a new start
        Assert.Null(await next.LookAsync(byUser: false));
        Assert.NotNull(await next.LookAsync(byUser: true));
        _server.Pages[ReleaseFeed.GitHub.AbsoluteUri] = Json("v0.2.1");
        Assert.Equal(new(0, 2, 1), (await _updater.LookAsync(byUser: false))!.Version);
    }

    [Fact]
    public async Task Skip_stops_a_load()
    {
        _server.Wait = new TaskCompletionSource().Task;
        await _updater.LookAsync(byUser: false);
        var load = _updater.LoadAsync(now: true);
        _updater.Skip();
        await load.WaitAsync(TimeSpan.FromSeconds(10), Stop);
        Assert.Equal(UpdateStep.None, _updater.State.Step);
    }

    [Fact]
    public async Task A_damaged_file_is_never_used()
    {
        _server.Pages[Files + ReleaseFeed.SetupName] = [.. Setup.Reverse()];
        int install = 0; _updater.InstallNow += () => install++;
        await _updater.LookAsync(byUser: false);
        await _updater.LoadAsync(now: true);
        Assert.Equal((0, UpdateStep.Ask), (install, _updater.State.Step));
        Assert.Contains("checksum", _updater.State.Problem);
        Assert.Empty(Directory.GetFiles(_dir["updates"]));
    }

    [Fact]
    public async Task A_file_that_changed_after_the_load_is_not_used()
    {
        await _updater.LookAsync(byUser: false);
        await _updater.LoadAsync(now: false);
        await File.AppendAllTextAsync(_updater.TakeSetup()!, "x", Stop);
        Assert.Null(_updater.TakeSetup());
    }

    [Fact]
    public async Task The_setting_stops_the_look_once_a_day()
    {
        _settings.Update(s => s with { LookForUpdates = false });
        Assert.Null(await _updater.LookAsync(byUser: false));
        Assert.Empty(_server.Requests);
        Assert.NotNull(await _updater.LookAsync(byUser: true));
    }

    [Theory]
    [InlineData("http://github.com/tedd/Tedd.AgentRepos/releases/download/v0.2.0/")]
    [InlineData("https://github.com.example.org/tedd/Tedd.AgentRepos/releases/download/v0.2.0/")]
    [InlineData("https://github.com/other/project/releases/download/v0.2.0/")]
    public void Files_of_another_place_are_refused(string files) =>
        Assert.Null(ReleaseFeed.Parse(System.Text.Encoding.UTF8.GetString(Json("v0.2.0", files)), ReleaseFeed.GitHub));

    [Theory]
    [InlineData("v1.2.3", "1.2.3")] [InlineData("1.2.3", "1.2.3")] [InlineData("v1.2", null)] [InlineData("v1.2.3.4", null)] [InlineData("v1.2.3-beta", null)] [InlineData(null, null)]
    public void Tags(string? tag, string? version) => Assert.Equal(version, ReleaseFeed.VersionOf(tag)?.ToString());
}
