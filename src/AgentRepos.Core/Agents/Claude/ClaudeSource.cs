using System.Diagnostics;
using System.Text.Json;
using AgentRepos.Core.Model;

namespace AgentRepos.Core.Agents.Claude;

/// <summary>
/// Claude Code and the Claude desktop app. Conversations are the transcripts below ".claude/projects"; the desktop app adds titles,
/// worktrees, branches, pull requests and the archive state.
/// </summary>
public sealed class ClaudeSource : IAgentSource
{
    readonly AgentPaths _paths;
    readonly string _config, _projects, _live;
    readonly SemaphoreSlim _gate = new(1, 1);
    readonly Dictionary<string, (long Ticks, LiveFile? File)> _liveFiles = new(StringComparer.OrdinalIgnoreCase);

    public ClaudeSource(AgentPaths paths)
    {
        _paths = paths;
        _config = Path.Combine(paths.UserProfile, ".claude");
        // The variable belongs to the real user, not to the fixture folder of a test.
        if (paths == AgentPaths.Current && Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") is { Length: > 0 } c && Path.IsPathFullyQualified(c)) _config = Path.TrimEndingDirectorySeparator(Path.GetFullPath(c));
        _projects = Path.Combine(_config, "projects");
        _live = Path.Combine(_config, "sessions");
    }

    public string AgentId => AgentIds.Claude;

    /// <summary>Counts of the last sync, for the log and for tests.</summary>
    internal (int Files, long Lines, long BadLines, long Bytes) LastSync { get; private set; }

    public AgentProbe Probe() =>
        Directory.Exists(_projects) ? new(true, _projects)
        : DesktopStore.FindFolder(_paths) is { } d && Directory.Exists(Path.Combine(d, DesktopStore.SessionFolder)) ? new(true, d)
        : new(false, "No data of Claude Code in " + _config);

    public IReadOnlyList<AgentWatch> Watches
    {
        get
        {
            var store = DesktopStore.FindFolder(_paths) ?? Path.Combine(_paths.AppData, "Claude");
            return [new(_projects, true), new(_live, false), new(store, false), new(Path.Combine(store, DesktopStore.SessionFolder), true)];
        }
    }

    /// <summary>None: Claude opens a transcript for each write and closes it again.</summary>
    public IReadOnlyList<string> PolledFiles => [];

    public async Task SyncAsync(IAgentIndex index, SyncRequest request, IProgress<SyncProgress>? progress, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try { await Task.Factory.StartNew(() => Sync(index, request, progress, ct), ct, TaskCreationOptions.LongRunning, TaskScheduler.Default).ConfigureAwait(false); }
        finally { _gate.Release(); }
    }

    void Sync(IAgentIndex index, SyncRequest request, IProgress<SyncProgress>? progress, CancellationToken ct)
    {
        LastSync = default;
        var store = DesktopStore.FindFolder(_paths);
        bool desktopChanged = request.Full || store is not null && request.ChangedFolders.Concat(request.ChangedFiles).Any(p => PathNorm.IsUnder(PathNorm.Key(p), PathNorm.Key(store)));
        if (request.Full) progress?.Report(new(AgentId, "Reading sessions of the Claude app", 0, 0));
        var desktop = new DesktopStore(store, index).Sync(desktopChanged, ct);
        var quota = new QuotaTracker(index);

        var files = request.Full ? TranscriptFiles.Walk(_projects, _projects) : Changed(request);
        var work = Plan(index, files, request.Full);
        if (work.Count > 0) Read(index, desktop, quota, work, progress, ct);
        if (request.Full && Directory.Exists(_projects)) NoteMissing(index, desktop, files);
        quota.Finish(index, store is null ? null : Path.Combine(store, DesktopStore.UsageFile), DateTimeOffset.UtcNow);
    }

    List<TranscriptFile> Changed(SyncRequest request)
    {
        var found = new Dictionary<string, TranscriptFile>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in request.ChangedFiles) if (TranscriptFiles.FromPath(_projects, f) is { } t) found[t.Path] = t;
        foreach (var d in request.ChangedFolders) foreach (var t in TranscriptFiles.Walk(_projects, d)) found[t.Path] = t;
        return [.. found.Values];
    }

    /// <summary>
    /// Finds the files with new data. A conversation has one valid cursor. Its file can move to another folder, and an old copy can
    /// stay in the first one: then the file that was written last counts.
    /// </summary>
    List<TranscriptWork> Plan(IAgentIndex index, List<TranscriptFile> files, bool full)
    {
        var work = new List<TranscriptWork>();
        if (files.Count == 0) return work;
        Dictionary<string, FileCursor>? byId = null;
        // One query for all cursors costs more than some single ones.
        if (full || files.Count > 50) byId = Load();
        foreach (var g in files.GroupBy(f => f.SourceId))
        {
            FileCursor? cursor = null;
            if (byId is null && g.Count() == 1) cursor = Valid(index.GetCursor(g.First().Path));
            cursor ??= (byId ??= Load()).GetValueOrDefault(g.Key);
            var f = g.Count() == 1 ? g.First()
                : g.OrderByDescending(x => x.WriteTicks).ThenByDescending(x => cursor is not null && Same(x.Path, cursor.Path)).ThenByDescending(x => x.Length).ThenBy(x => x.Path, StringComparer.OrdinalIgnoreCase).First();
            if (cursor is not null && Same(f.Path, cursor.Path)) { if (f.Length == cursor.Size && f.WriteTicks == cursor.LastWriteUtcTicks) continue; }
            else if (cursor is not null && !full && File.Exists(cursor.Path) && File.GetLastWriteTimeUtc(cursor.Path).Ticks > f.WriteTicks) continue;
            // The cursor's spelling of the path is the key in the index.
            work.Add(new(cursor is not null && Same(f.Path, cursor.Path) ? f with { Path = cursor.Path } : f, cursor));
        }
        return [.. work.OrderByDescending(w => w.File.IsMain).ThenByDescending(w => w.File.WriteTicks)];

        Dictionary<string, FileCursor> Load()
        {
            var d = new Dictionary<string, FileCursor>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in index.GetCursors(_projects + Path.DirectorySeparatorChar).Values) if (Valid(c) is not null) d[Path.GetFileNameWithoutExtension(c.Path)] = c;
            return d;
        }
        static FileCursor? Valid(FileCursor? c) => c is { FileId.Length: > 0 } ? c : null;
        static bool Same(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A few threads with low priority share the list. Each one commits its own batches.</summary>
    void Read(IAgentIndex index, DesktopIndex desktop, QuotaTracker quota, List<TranscriptWork> work, IProgress<SyncProgress>? progress, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        int next = -1, done = 0, main = work.Count(w => w.File.IsMain);
        long lines = 0, bad = 0, bytes = 0, reported = 0;
        Exception? failure = null;
        void Run()
        {
            var r = new TranscriptReader(index, desktop, quota, stop.Token);
            try
            {
                for (int i; (i = Interlocked.Increment(ref next)) < work.Count;)
                {
                    stop.Token.ThrowIfCancellationRequested();
                    r.Read(work[i]);
                    int n = Interlocked.Increment(ref done);
                    long now = Environment.TickCount64, last = Interlocked.Read(ref reported);
                    if (progress is not null && work.Count > 20 && now - last > 200 && Interlocked.CompareExchange(ref reported, now, last) == last)
                        progress.Report(n <= main ? new(AgentIds.Claude, "Reading conversations", n, work.Count) : new(AgentIds.Claude, "Reading subagents", n, work.Count));
                }
                r.Commit();
            }
            catch (Exception e)
            {
                if (e is not OperationCanceledException) Interlocked.CompareExchange(ref failure, e, null);
                stop.Cancel();
            }
            Interlocked.Add(ref lines, r.Lines); Interlocked.Add(ref bad, r.BadLines); Interlocked.Add(ref bytes, r.Bytes);
        }
        int count = work.Count < 4 ? 1 : Math.Clamp(Environment.ProcessorCount / 4, 1, 4);
        var threads = new Thread[count];
        for (int i = 0; i < count; i++) { threads[i] = new Thread(Run) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "Claude reader " + i }; threads[i].Start(); }
        foreach (var t in threads) t.Join();
        LastSync = (done, lines, bad, bytes);
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
        ct.ThrowIfCancellationRequested();
        if (work.Count > 20) progress?.Report(new(AgentId, "Reading subagents", work.Count, work.Count));
    }

    /// <summary>Sessions that the app still lists while their transcript is gone. They keep title, folder and branch.</summary>
    void NoteMissing(IAgentIndex index, DesktopIndex desktop, List<TranscriptFile> files)
    {
        HashSet<string>? read = null;
        var present = files.Where(f => f.IsMain).Select(f => f.SourceId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        long yesterday = DateTimeOffset.UtcNow.AddDays(-1).ToUnixTimeMilliseconds();
        var b = new ImportBatch();
        var ids = new List<string>();
        foreach (var s in desktop.Sessions)
        {
            if (present.Contains(s.SourceId) || s.Active > yesterday || !(s.Unavailable || s.Turns > 0 || s.Branch is not null)) continue;
            if (desktop.WasMissing(s.SourceId)) { ids.Add(s.SourceId); continue; }
            // A transcript that was read before it was deleted is still complete in the index.
            read ??= index.GetCursors(_projects + Path.DirectorySeparatorChar).Values.Where(c => c.FileId.Length > 0).Select(c => Path.GetFileNameWithoutExtension(c.Path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (read.Contains(s.SourceId)) continue;
            ids.Add(s.SourceId);
            b.Conversations.Add(new()
            {
                SourceId = s.SourceId, Title = s.Title, Model = s.Model, Folder = s.Cwd, Branch = s.Branch, StartedAt = Time(s.Created), LastActiveAt = Time(s.Active),
                Archived = s.Archived, Tokens = TokenCoverage.NotRecorded, Note = DesktopIndex.MissingNote
            });
        }
        var state = string.Join(' ', ids.Order(StringComparer.Ordinal));
        if (state != (index.GetState(DesktopIndex.MissingState) ?? "")) b.State[DesktopIndex.MissingState] = state;
        index.Commit(b);
    }

    static DateTimeOffset? Time(long ms) => ms > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : null;

    // ---------- live sessions ----------

    sealed record LiveFile(int Pid, string SessionId, string? Name, string? Cwd, bool Busy, long Updated, long ProcessStart);

    /// <summary>One small file per running process. A crash can leave a file, so the process and its start time are checked.</summary>
    public IReadOnlyList<LiveSession> GetLiveSessions()
    {
        var live = new List<LiveSession>();
        lock (_liveFiles)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in TranscriptFiles.List(_live, ".json"))
            {
                // The folder also has key files. Only "<process id>.json" is opened.
                if (e.IsFolder || !int.TryParse(e.Name.AsSpan(0, e.Name.Length - 5), System.Globalization.NumberStyles.None, null, out int pid)) continue;
                seen.Add(e.Name);
                if (!_liveFiles.TryGetValue(e.Name, out var known) || known.Ticks != e.WriteTicks) _liveFiles[e.Name] = known = (e.WriteTicks, ReadLive(Path.Join(_live, e.Name), pid));
                if (known.File is { } f && IsRunning(f)) live.Add(new(AgentId, f.SessionId, f.Name, f.Cwd, f.Busy, Time(f.Updated) ?? new DateTimeOffset(e.WriteTicks, TimeSpan.Zero)));
            }
            foreach (var gone in _liveFiles.Keys.Where(k => !seen.Contains(k)).ToList()) _liveFiles.Remove(gone);
        }
        return live;
    }

    static LiveFile? ReadLive(string path, int pid)
    {
        var bytes = SmallFile.Read(path);
        string? id = null, name = null, cwd = null, status = null, start = null; long updated = 0;
        try
        {
            var j = new Utf8JsonReader(bytes);
            if (bytes.Length == 0 || !j.Read() || j.TokenType != JsonTokenType.StartObject) return null;
            while (j.Read() && j.TokenType == JsonTokenType.PropertyName)
                if (j.ValueTextEquals("sessionId"u8)) id = Json.String(ref j);
                else if (j.ValueTextEquals("name"u8)) name = Json.String(ref j);
                else if (j.ValueTextEquals("cwd"u8)) cwd = Json.String(ref j);
                else if (j.ValueTextEquals("status"u8)) status = Json.String(ref j);
                else if (j.ValueTextEquals("procStart"u8)) start = Json.String(ref j);
                else if (j.ValueTextEquals("updatedAt"u8) || j.ValueTextEquals("statusUpdatedAt"u8)) updated = Math.Max(updated, Json.Long(ref j));
                else { j.Read(); j.Skip(); }
        }
        catch (Exception e) when (Json.IsDamage(e)) { return null; }
        return string.IsNullOrEmpty(id) ? null : new(pid, id, name, cwd, status == "busy", updated, long.TryParse(start, out var t) ? t : 0);
    }

    static bool IsRunning(LiveFile f)
    {
        try
        {
            using var p = Process.GetProcessById(f.Pid);
            // procStart is a Windows file time. Another program can get the same process id later.
            return f.ProcessStart <= 0 || Math.Abs(p.StartTime.ToFileTimeUtc() - f.ProcessStart) < TimeSpan.TicksPerSecond * 2;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException) { return false; }
        // The process runs, but its start time is not readable for this user.
        catch (System.ComponentModel.Win32Exception) { return true; }
    }
}
