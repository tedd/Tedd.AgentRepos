using System.Net;
using System.Security.Cryptography;
using AgentRepos.Core.Storage;

namespace AgentRepos.Core.Updates;

public enum UpdateStep
{
    None,
    /// <summary>The user must choose: now, at the end of the app, or skip.</summary>
    Ask,
    Loading,
    /// <summary>The setup program is loaded and checked. It starts when the app ends.</summary>
    Ready
}

/// <param name="Now">Loading: the user wants the update as soon as it is loaded.</param>
/// <param name="Problem">Ask: why the last try did not work.</param>
public sealed record UpdateState(UpdateStep Step, Release? Release = null, bool Now = false, int Percent = 0, string? Problem = null);

/// <summary>
/// Looks for a newer release, asks the user through <see cref="State"/>, and loads the setup program. It does not start it: the app does, because it must end first.
/// The request contains no data of the user, only the name of the app.
/// </summary>
public sealed class Updater : IDisposable
{
    const long MaxBytes = 600L << 20;
    static readonly TimeSpan FirstLook = TimeSpan.FromSeconds(10), LookEvery = TimeSpan.FromHours(24), NoData = TimeSpan.FromSeconds(60);

    readonly SettingsStore _settings;
    readonly string _folder;
    readonly Uri _feed;
    readonly HttpClient _http;
    readonly Lock _lock = new();
    readonly CancellationTokenSource _stop = new();
    CancellationTokenSource? _load;
    Timer? _timer;
    byte[]? _hash;
    volatile UpdateState _state = new(UpdateStep.None);

    public Version Current { get; }
    public UpdateState State => _state;
    /// <summary>Raised on any thread.</summary>
    public event Action? Changed;
    /// <summary>A look without the user found a version that the user did not see yet in this run.</summary>
    public event Action<Release>? Found;
    /// <summary>The user chose "now", and the setup program is ready.</summary>
    public event Action? InstallNow;

    /// <param name="folder">For the setup program. Only the updater uses it.</param>
    public Updater(SettingsStore settings, string folder, Version current, Uri? feed = null, HttpMessageHandler? handler = null)
    {
        (_settings, _folder, Current, _feed) = (settings, folder, current, feed ?? ReleaseFeed.GitHub);
        _http = new(handler ?? new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(20) }) { Timeout = TimeSpan.FromSeconds(60) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("AgentRepos"); // GitHub refuses a request without a name
    }

    string SetupFile(Release r) => Path.Combine(_folder, $"AgentRepos-Setup-{r.Version}.exe");

    public void Start() => _timer = new(async _ =>
    {
        try { await LookAsync(byUser: false); }
        // No network is a normal state. The next look is tomorrow or at the next start.
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException or IOException or ObjectDisposedException) { AppLog.Warn("update", e.Message); }
        catch (Exception e) { AppLog.Error("update", e); }
    }, null, FirstLook, LookEvery);

    /// <param name="byUser">Also when the look once a day is off, and also for a version that the user skipped.</param>
    /// <returns>The newer release, or null.</returns>
    public async Task<Release?> LookAsync(bool byUser)
    {
        if (!byUser && !_settings.Current.LookForUpdates) return null;
        Release? found;
        using (var a = await _http.GetAsync(_feed, _stop.Token))
        {
            // 404: there is no release yet.
            found = a.StatusCode == HttpStatusCode.NotFound ? null : ReleaseFeed.Parse(await a.EnsureSuccessStatusCode().Content.ReadAsStringAsync(_stop.Token), _feed);
        }
        if (found is not null && found.Version <= Current) found = null;
        if (found is null) { if (_state.Step == UpdateStep.None) DeleteOld(null); return null; }
        if (!byUser && _settings.Current.SkippedVersion == found.Version.ToString()) return null;
        lock (_lock)
        {
            // The user made the choice for this version already.
            if (_state.Release?.Version == found.Version) return found;
            _load?.Cancel();
            _hash = null;
            _state = new(UpdateStep.Ask, found);
        }
        Changed?.Invoke();
        if (!byUser) Found?.Invoke(found);
        return found;
    }

    public void Skip()
    {
        Release? r;
        lock (_lock)
        {
            if ((r = _state.Release) is null) return;
            _load?.Cancel();
            _hash = null;
            _state = new(UpdateStep.None);
        }
        _settings.Update(s => s with { SkippedVersion = r.Version.ToString() });
        DeleteOld(null);
        Changed?.Invoke();
    }

    /// <summary>Loads the setup program. Then it reports <see cref="InstallNow"/>, or waits for the end of the app.</summary>
    public async Task LoadAsync(bool now)
    {
        Release r;
        CancellationTokenSource load;
        lock (_lock)
        {
            if (_state.Release is null) return;
            r = _state.Release;
            if (_state.Step == UpdateStep.Loading) { _state = _state with { Now = now }; load = null!; }
            else if (_state.Step == UpdateStep.Ready) { load = null!; }
            else { _state = new(UpdateStep.Loading, r, now); _load = load = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token); }
        }
        Changed?.Invoke();
        if (load is null) { if (now && _state.Step == UpdateStep.Ready) InstallNow?.Invoke(); return; }
        try
        {
            var hash = await LoadFileAsync(r, load.Token);
            lock (_lock)
            {
                if (load.IsCancellationRequested) return;
                now = _state.Now;
                _hash = hash;
                _state = new(UpdateStep.Ready, r);
            }
            Changed?.Invoke();
            if (now) InstallNow?.Invoke();
        }
        catch (Exception) when (load.IsCancellationRequested) { } // skipped, a newer version, or the end of the app
        catch (Exception e)
        {
            AppLog.Error("update", e);
            Fail(r, e.Message);
        }
    }

    /// <summary>Asks again and shows the reason.</summary>
    public void Fail(Release r, string problem)
    {
        lock (_lock) { if (_state.Release != r) return; _hash = null; _state = new(UpdateStep.Ask, r, Problem: problem); }
        Changed?.Invoke();
    }

    async Task<byte[]> LoadFileAsync(Release r, CancellationToken stop)
    {
        var hash = ReleaseFeed.HashOf(await _http.GetStringAsync(r.Checksum, stop)) ?? throw new InvalidDataException("The checksum of the new version is not readable.");
        var file = SetupFile(r);
        Directory.CreateDirectory(_folder);
        DeleteOld(file);
        if (File.Exists(file) && IsGood(file, hash)) return hash;

        var part = file + ".part";
        // The time limit of HttpClient ends with the first byte. A server that stops in the middle must not hold the update without an end.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        try
        {
            using var a = await _http.GetAsync(r.Setup, HttpCompletionOption.ResponseHeadersRead, stop);
            a.EnsureSuccessStatusCode();
            long? all = a.Content.Headers.ContentLength;
            await using var from = await a.Content.ReadAsStreamAsync(stop);
            await using var to = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None);
            var buffer = new byte[128 << 10];
            long done = 0;
            for (; ; )
            {
                limit.CancelAfter(NoData);
                int n = await from.ReadAsync(buffer, limit.Token);
                if (n == 0) break;
                if ((done += n) > MaxBytes) throw new InvalidDataException("The new version is larger than expected.");
                await to.WriteAsync(buffer.AsMemory(0, n), stop);
                if (all is > 0) Percent((int)(100 * done / all.Value), stop);
            }
        }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested) { throw new IOException("The server does not answer."); }
        if (!IsGood(part, hash)) { File.Delete(part); throw new InvalidDataException("The loaded file is damaged. Its checksum is wrong."); }
        File.Move(part, file, overwrite: true);
        return hash;
    }

    void Percent(int n, CancellationToken stop)
    {
        lock (_lock)
        {
            if (stop.IsCancellationRequested || _state.Step != UpdateStep.Loading || _state.Percent == n) return;
            _state = _state with { Percent = n };
        }
        Changed?.Invoke();
    }

    static bool IsGood(string file, byte[] hash)
    {
        using var f = File.OpenRead(file);
        return CryptographicOperations.FixedTimeEquals(SHA256.HashData(f), hash);
    }

    /// <summary>The setup program that is ready to start. Null when there is none, or when the file changed since it was loaded.</summary>
    public string? TakeSetup()
    {
        UpdateState s; byte[]? hash;
        lock (_lock) (s, hash) = (_state, _hash);
        if (s is not { Step: UpdateStep.Ready, Release: { } r } || hash is null) return null;
        try { if (IsGood(SetupFile(r), hash)) return SetupFile(r); AppLog.Warn("update", "The setup program changed after it was loaded."); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { AppLog.Error("update", e); }
        return null;
    }

    void DeleteOld(string? keep)
    {
        if (!Directory.Exists(_folder)) return;
        foreach (var f in Directory.EnumerateFiles(_folder, "AgentRepos-Setup-*"))
            if (!f.Equals(keep, StringComparison.OrdinalIgnoreCase))
                try { File.Delete(f); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { AppLog.Warn("update", e.Message); }
    }

    public void Dispose()
    {
        _timer?.Dispose();
        _stop.Cancel();
        _http.Dispose();
    }
}
