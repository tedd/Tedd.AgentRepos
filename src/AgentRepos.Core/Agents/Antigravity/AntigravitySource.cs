using System.Diagnostics;
using System.Runtime.ExceptionServices;
using AgentRepos.Core.Model;
using AgentRepos.Core.Storage;
using Microsoft.Data.Sqlite;

namespace AgentRepos.Core.Agents.Antigravity;

/// <summary>
/// Reads the conversations of Google Antigravity: the desktop app, the command line, and the IDE when a conversation exists only there.
/// </summary>
public sealed class AntigravitySource(AgentPaths paths) : IAgentSource
{
    const string SummaryState = "summaries", ModelState = "models", WorktreeState = "worktrees";
    const string TextOnly = "Older Antigravity format. Showing text from Antigravity's search index. Tool calls and token counts are not available.";
    const string HeadOnly = "This conversation is stored in a format only Antigravity can open. Title, dates and folder are shown.";

    // The order decides which copy counts: the same conversation can be in several folders.
    readonly AntigravityStore[] _stores = [.. ((string[])["antigravity", "antigravity-cli", "antigravity-ide"]).Select(n => new AntigravityStore(Path.Combine(paths.UserProfile, ".gemini", n)))];
    readonly SemaphoreSlim _gate = new(1, 1);
    readonly ModelNames _models = new();
    SummaryCache? _summaries;
    (long At, bool Runs) _owner;

    /// <summary>For tests.</summary>
    internal Func<bool> OwnerRuns { get; init; } = () => ((string[])["language_server", "Antigravity", "Antigravity IDE", "agy"]).Any(ForeignDb.IsProcessRunning);
    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    public string AgentId => AgentIds.Antigravity;

    /// <summary>The IDE has no summary database.</summary>
    AntigravityStore[] Listed => _stores[..2];
    SummaryCache Summaries => _summaries ??= new(Listed);

    public AgentProbe Probe()
    {
        var found = _stores.Where(s => Directory.Exists(s.Conversations) || File.Exists(s.SummaryDb)).Select(s => s.Root).ToList();
        return found.Count > 0 ? new(true, string.Join(", ", found)) : new(false, "No data in " + _stores[0].Root);
    }

    public IReadOnlyList<AgentWatch> Watches => [.. Listed.Select(s => new AgentWatch(s.Root, false)), .. _stores.Select(s => new AgentWatch(s.Conversations, false)), new(_stores[0].Worktrees, false)];

    /// <summary>The write-ahead logs of the lists, and of the conversations that were active in the last day.</summary>
    public IReadOnlyList<string> PolledFiles
    {
        get
        {
            var since = Clock.GetUtcNow().UtcDateTime.AddDays(-1);
            var recent = _stores.SelectMany(s => Files(s.Conversations)).Where(f => f.Extension.Equals(".db", StringComparison.OrdinalIgnoreCase) && f.LastWriteTimeUtc > since)
                .OrderByDescending(f => f.LastWriteTimeUtc).Take(10).Select(f => f.FullName + "-wal");
            return [.. Listed.SelectMany(s => (string[])[s.SummaryDb, s.SummaryDb + "-wal"]), .. recent];
        }
    }

    static IEnumerable<FileInfo> Files(string folder)
    {
        try { return Directory.Exists(folder) ? [.. new DirectoryInfo(folder).EnumerateFiles()] : []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    // ---------- sync ----------

    public Task SyncAsync(IAgentIndex index, SyncRequest request, IProgress<SyncProgress>? progress, CancellationToken ct) => Task.Run(async () =>
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try { Sync(index, request, progress, ct); }
        finally { _gate.Release(); }
    }, ct);

    /// <param name="HadNote">The conversation was imported before from a source with less data. Its note is not true any more.</param>
    sealed record Job(ConversationFile File, FileStamp Stamp, FileCursor? Cursor, ConversationSummary? Summary, bool HadNote);

    void Sync(IAgentIndex index, SyncRequest request, IProgress<SyncProgress>? progress, CancellationToken ct)
    {
        SyncWorktrees(index);
        bool listChanged = Listed.Any(s => FileStamp.Of(s.SummaryDb) is var now && now != default && !ReadPosition.IsCurrent(index.GetCursor(s.SummaryDb), now));
        var wanted = Select(request);
        if (!listChanged && wanted is { Count: 0 }) return;


        // Compare first. In the usual case nothing changed, and then no database is opened.
        var all = ListFiles();
        var cursors = _stores.SelectMany(s => index.GetCursors(s.Conversations + Path.DirectorySeparatorChar)).ToDictionary(StringComparer.OrdinalIgnoreCase);
        var imported = cursors.Keys.Select(p => Path.GetFileNameWithoutExtension(p)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var changed = new List<Job>();
        foreach (var f in wanted is null ? all.Values : wanted.Select(id => all.GetValueOrDefault(id)).OfType<ConversationFile>())
        {
            var stamp = FileStamp.Of(f.Path, f.Kind == SourceKind.Database);
            var cursor = cursors.GetValueOrDefault(f.Path);
            if (stamp != default && !ReadPosition.IsCurrent(cursor, stamp)) changed.Add(new(f, stamp, cursor, null, cursor is null && f.Kind == SourceKind.Database && imported.Contains(f.Id)));
        }
        if (changed.Count == 0 && !listChanged) return;

        var (stamps, rows) = Summaries.Get();
        if (listChanged)
        {
            CommitSummaries(index, stamps, rows);
            foreach (var id in rows.Keys)
                if (!all.ContainsKey(id) && !imported.Contains(id)) changed.Add(new(new(id, Path.Combine(_stores[0].Conversations, id), SourceKind.None), default, null, null, false));
        }
        var jobs = changed.Select(j => j with { Summary = rows.GetValueOrDefault(j.File.Id) })
            .OrderByDescending(j => j.Summary?.LastActive ?? (j.Stamp.Ticks > 0 ? new DateTimeOffset(j.Stamp.Ticks, TimeSpan.Zero) : DateTimeOffset.MinValue)).ToList();
        if (jobs.Count == 0) return;

        _models.Load(index.GetState(ModelState));
        var known = _models.Save();
        int done = 0;
        void Report(int n) => progress?.Report(new(AgentId, "Reading conversations", Interlocked.Add(ref done, n), jobs.Count));
        Report(0);
        ImportDatabases(index, [.. jobs.Where(j => j.File.Kind == SourceKind.Database)], rows, Report, ct);
        ImportWithoutDatabase(index, [.. jobs.Where(j => j.File.Kind != SourceKind.Database)], Report, ct);
        if (_models.Save() is var names && names != known) index.Commit(new() { State = { [ModelState] = names } });
    }

    /// <summary>Ids of the conversations to compare, or null for all.</summary>
    HashSet<string>? Select(SyncRequest request)
    {
        var own = _stores.Select(s => PathNorm.Key(s.Conversations)).ToHashSet();
        if (request.Full || request.ChangedFolders.Any(f => own.Contains(PathNorm.Key(f)))) return null;
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in request.ChangedFiles)
        {
            var key = PathNorm.Key(f);
            int slash = key.LastIndexOf('/');
            // "id.db", "id.db-wal", "id.db-shm" or "id.pb"
            if (slash > 0 && own.Contains(key[..slash]) && key.IndexOf('.', slash) is var dot && dot > slash + 1) ids.Add(key[(slash + 1)..dot]);
        }
        return ids;
    }

    /// <summary>One file per conversation. A database is better than an encrypted file, then the order of the stores decides.</summary>
    Dictionary<string, ConversationFile> ListFiles()
    {
        var d = new Dictionary<string, ConversationFile>(StringComparer.OrdinalIgnoreCase);
        foreach (var (ext, kind) in ((string, SourceKind)[])[(".db", SourceKind.Database), (".pb", SourceKind.Encrypted)])
            foreach (var s in _stores)
                foreach (var f in Files(s.Conversations))
                    if (f.Extension.Equals(ext, StringComparison.OrdinalIgnoreCase)) d.TryAdd(Path.GetFileNameWithoutExtension(f.Name), new(Path.GetFileNameWithoutExtension(f.Name), f.FullName, kind));
        return d;
    }

    /// <summary>Titles, dates and folders of all conversations. Writes only the rows that changed.</summary>
    void CommitSummaries(IAgentIndex index, FileStamp[] stamps, Dictionary<string, ConversationSummary> rows)
    {
        var known = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in index.GetState(SummaryState)?.Split('\n') ?? []) if (line.Split('=') is [var id, var print]) known[id] = print;
        var batch = new ImportBatch();
        foreach (var s in rows.Values.OrderByDescending(s => s.LastActive))
        {
            var print = s.Fingerprint().ToString("x");
            if (known.GetValueOrDefault(s.Id) == print) continue;
            known[s.Id] = print;
            s.AddTo(batch);
        }
        for (int i = 0; i < stamps.Length; i++)
            if (stamps[i] != default) batch.Cursors.Add(ReadPosition.Start.ToCursor(_stores[i].SummaryDb, stamps[i], true));
        if (batch.Count > 0) batch.State[SummaryState] = string.Join('\n', known.Select(x => x.Key + "=" + x.Value));
        index.Commit(batch);
    }

    void ImportDatabases(IAgentIndex index, IReadOnlyList<Job> jobs, Dictionary<string, ConversationSummary> rows, Action<int> report, CancellationToken ct)
    {
        if (jobs.Count == 0) return;
        int next = -1, workers = Math.Min(Math.Clamp(Environment.ProcessorCount / 4, 1, 4), jobs.Count);
        try { Parallel.For(0, workers, new() { MaxDegreeOfParallelism = workers, CancellationToken = ct }, _ => Work()); }
        catch (AggregateException e) { ExceptionDispatchInfo.Throw(e.Flatten().InnerExceptions.FirstOrDefault(x => x is OperationCanceledException && ct.IsCancellationRequested) ?? e.InnerExceptions[0]); }

        void Work()
        {
            // Small conversations share a transaction. A cursor always travels with its data.
            var ready = new ImportBatch();
            int finished = 0;
            long since = Stopwatch.GetTimestamp();
            void Flush()
            {
                ct.ThrowIfCancellationRequested();
                if (!ready.IsEmpty) index.Commit(ready);
                if (finished > 0) report(finished);
                (ready, finished, since) = (new(), 0, Stopwatch.GetTimestamp());
            }
            for (int i; (i = Interlocked.Increment(ref next)) < jobs.Count;)
            {
                var (file, stamp, cursor, summary, hadNote) = jobs[i];
                var reader = new ConversationReader(_stores, file, summary, summary?.ForkParentId is not { } p || rows.ContainsKey(p), hadNote, _models);
                var at = ReadPosition.From(cursor);
                for (bool more = true; more;)
                {
                    ct.ThrowIfCancellationRequested();
                    ConversationReader.Piece piece;
                    try { piece = reader.Read(at, ct); }
                    catch (Exception e) when (e is SqliteException or IOException or UnauthorizedAccessException or InvalidCastException)
                    {
                        // Damaged: try again only when the file changes. Locked or gone: try again with the next sync.
                        if (e is SqliteException { SqliteErrorCode: 1 or 11 or 26 }) ready.Cursors.Add((at ?? ReadPosition.Start).ToCursor(file.Path, stamp, true));
                        break;
                    }
                    (at, more) = (piece.Next, piece.More);
                    piece.Batch.Cursors.Add(at.ToCursor(file.Path, stamp, !more));
                    if (more) index.Commit(piece.Batch);
                    else Append(ready, piece.Batch);
                }
                finished++;
                if (ready.Count >= 2000 || Stopwatch.GetElapsedTime(since).TotalMilliseconds > 500) Flush();
            }
            Flush();
        }
    }

    /// <summary>Encrypted conversations: the head from the summary, the text from Antigravity's search index.</summary>
    void ImportWithoutDatabase(IAgentIndex index, IReadOnlyList<Job> jobs, Action<int> report, CancellationToken ct)
    {
        if (jobs.Count == 0) return;
        var ids = jobs.Select(j => j.File.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var texts = new Dictionary<string, List<MessageUpsert>>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in Listed)
            try
            {
                if (File.Exists(s.SummaryDb)) foreach (var (id, l) in SearchIndexText.Read(s.SummaryDb, ids, ct)) texts.TryAdd(id, l);
            }
            // Without the index, the head is still good. Another version of Antigravity can have another index.
            catch (Exception e) when (e is SqliteException or IOException or UnauthorizedAccessException or InvalidCastException) { }
        foreach (var part in jobs.Chunk(50))
        {
            ct.ThrowIfCancellationRequested();
            var batch = new ImportBatch();
            foreach (var j in part)
            {
                var id = j.File.Id;
                var s = j.Summary ?? new ConversationSummary { Id = id };
                bool hasText = texts.TryGetValue(id, out var messages);
                batch.ResetConversations.Add(id);
                batch.Conversations.Add(s.ToUpsert() with { SourcePath = j.File.Kind == SourceKind.None ? null : j.File.Path, Tokens = TokenCoverage.NotRecorded, Note = hasText ? TextOnly : HeadOnly });
                if (hasText) batch.Messages.AddRange(messages!);
                foreach (var w in s.Workspaces) batch.Paths.Add(new(id, w.Folder, PathUse.WorkingFolder, s.Created, s.LastActive, 1));
                batch.Cursors.Add(ReadPosition.Start.ToCursor(j.File.Path, j.Stamp, true));
            }
            index.Commit(batch);
            report(part.Length);
        }
    }

    void SyncWorktrees(IAgentIndex index)
    {
        var found = OwnWorktrees.Find(_stores);
        var print = string.Join('\n', found.Select(w => $"{w.Path}\t{w.Branch}\t{w.RepoPath}"));
        if (print == (index.GetState(WorktreeState) ?? "")) return;
        var batch = new ImportBatch { State = { [WorktreeState] = print } };
        foreach (var w in found)
        {
            var key = PathNorm.Key(w.Path);
            var owner = Summaries.Get().Rows.Values.Where(s => s.Workspaces.Any(f => PathNorm.IsUnder(PathNorm.Key(f.Folder), key))).MinBy(s => s.Created ?? DateTimeOffset.MaxValue);
            batch.Worktrees.Add(w with { SourceId = owner?.Id });
        }
        index.Commit(batch);
    }

    static void Append(ImportBatch to, ImportBatch from)
    {
        to.Conversations.AddRange(from.Conversations); to.Messages.AddRange(from.Messages); to.Usage.AddRange(from.Usage); to.Paths.AddRange(from.Paths);
        to.GitActions.AddRange(from.GitActions); to.Commits.AddRange(from.Commits); to.Worktrees.AddRange(from.Worktrees); to.BranchLinks.AddRange(from.BranchLinks);
        to.PullRequests.AddRange(from.PullRequests); to.Quota.AddRange(from.Quota); to.Cursors.AddRange(from.Cursors);
        to.ResetConversations.UnionWith(from.ResetConversations);
    }

    // ---------- live sessions ----------

    /// <summary>
    /// Antigravity has no list of its running sessions. A conversation is live when the program runs and the conversation changed
    /// a short time ago. The recorded state alone is not enough: it stays "running" after the program was closed.
    /// </summary>
    public IReadOnlyList<LiveSession> GetLiveSessions()
    {
        var now = Clock.GetUtcNow();
        var l = new List<LiveSession>();
        foreach (var s in Summaries.Get().Rows.Values)
        {
            if (s.IsSubagent || s.LastActive is not { } at || now - at > TimeSpan.FromHours(24)) continue;
            foreach (var store in _stores)
            {
                // The list is written with a delay, the log of the conversation is not.
                var f = FileStamp.Of(Path.Combine(store.Conversations, s.Id + ".db"));
                long ticks = Math.Max(f.Ticks, f.WalTicks);
                if (ticks > at.UtcTicks) at = new(ticks, TimeSpan.Zero);
            }
            // A long shell command writes nothing while it runs.
            if (now - at <= (s.Busy ? TimeSpan.FromMinutes(60) : TimeSpan.FromMinutes(10))) l.Add(new(AgentId, s.Id, s.Title, s.Folder, s.Busy, at));
        }
        return l.Count > 0 && IsOwnerRunning() ? [.. l.OrderByDescending(x => x.UpdatedAt)] : [];
    }

    bool IsOwnerRunning()
    {
        // The list of processes costs some milliseconds.
        if (_owner.At == 0 || Clock.GetElapsedTime(_owner.At) > TimeSpan.FromSeconds(10)) _owner = (Clock.GetTimestamp(), OwnerRuns());
        return _owner.Runs;
    }
}
