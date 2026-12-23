using System.Diagnostics;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using AgentRepos.Core.Model;
using Microsoft.Data.Sqlite;

namespace AgentRepos.Core.Agents.Cursor;

/// <summary>
/// Reads the chats of the Cursor editor and of its command line.
/// The database has the messages with times, folders and results. A transcript is used only for a chat without messages there,
/// so no chat is read twice. The copies below ".grok" have the same ids and nothing new, so they are ignored.
/// </summary>
public sealed class CursorSource(AgentPaths paths) : IAgentSource
{
    /// <summary>Change it when the reader finds more in the same data. Then everything is compared again.</summary>
    const string ReaderVersion = "1";
    const string ReaderState = "reader", DatabaseState = "database", RecencyState = "recency", WorktreeState = "worktrees", PullRequestState = "pullrequests";
    const int BatchRecords = 4000, BatchCharacters = 4_000_000;
    /// <summary>The first batches are small, so that the user soon sees something.</summary>
    const int FirstChats = 50, FirstBatchRecords = 300;
    /// <summary>Cursor can write messages without a new time in the list of chats. So chats of the last hour are always compared.</summary>
    static readonly TimeSpan Recheck = TimeSpan.FromHours(1);
    static readonly TimeSpan LiveWindow = TimeSpan.FromMinutes(10), BusyWindow = TimeSpan.FromSeconds(30);

    readonly string _storage = Path.Combine(paths.AppData, "Cursor", "User", "globalStorage");
    readonly string _database = Path.Combine(paths.AppData, "Cursor", "User", "globalStorage", "state.vscdb");
    readonly CursorFiles _files = new(Path.Combine(paths.UserProfile, ".cursor", "projects"), Path.Combine(paths.UserProfile, ".cursor", "chats"));
    readonly SemaphoreSlim _gate = new(1, 1);
    readonly Lock _liveLock = new();
    /// <summary>Transcripts that changed lately, with title and folder. For the live sessions of the command line.</summary>
    readonly Dictionary<string, (TranscriptFile File, string? Title, string? Folder)> _active = new(StringComparer.OrdinalIgnoreCase);
    IReadOnlyList<LiveSession> _live = [];
    long _liveRead = long.MinValue;
    /// <summary>
    /// How far the last pass came. Cursor writes to its database all the time, mostly nothing about chats. The index gets the new
    /// mark only together with other news, because each commit there refreshes the app.
    /// </summary>
    string? _stamp; long? _recency;

    /// <summary>For tests, which must not depend on the programs that run.</summary>
    internal Func<bool> IsCursorRunning { get; init; } = static () => ForeignDb.IsProcessRunning("Cursor");
    internal Func<DateTimeOffset> Now { get; init; } = static () => DateTimeOffset.UtcNow;
    internal int Workers { get; init; } = Math.Clamp(Environment.ProcessorCount / 4, 1, 4);

    public string AgentId => AgentIds.Cursor;

    public IReadOnlyList<AgentWatch> Watches => [new(_storage, false), new(_files.Projects, true), new(_files.Chats, true)];
    public IReadOnlyList<string> PolledFiles => [_database, _database + "-wal"];

    public AgentProbe Probe()
    {
        bool files = Directory.Exists(_files.Projects) || Directory.Exists(_files.Chats);
        if (!File.Exists(_database)) return files ? new(true, _files.Projects) : new(false, "No Cursor data in " + _storage);
        try
        {
            return ForeignDb.Read(_database, db => ForeignDb.HasTable(db, "composerHeaders"), IsCursorRunning())
                ? new(true, _storage) : new(files, "This version of Cursor is too old: its database has no list of chats.");
        }
        catch (SqliteException e) { return new(files, "Cursor's database cannot be read now (SQLite error " + e.SqliteErrorCode + ")."); }
    }

    public async Task SyncAsync(IAgentIndex index, SyncRequest request, IProgress<SyncProgress>? progress, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try { await Task.Run(() => new Pass(this, index, progress, ct).Run(request), ct).ConfigureAwait(false); }
        finally { _gate.Release(); }
    }

    /// <summary>One chat to compare. The database is asked first, then the transcript.</summary>
    sealed record Work(string Id, DateTimeOffset Time, ChatHeader? Header, TranscriptFile? File, CliChat? Cli);

    /// <summary>One run of the synchronization.</summary>
    sealed class Pass(CursorSource source, IAgentIndex index, IProgress<SyncProgress>? progress, CancellationToken ct)
    {
        readonly RepoFolders _repos = new();
        readonly string _database = source._database;
        readonly bool _running = source.IsCursorRunning();
        IReadOnlyDictionary<string, FileCursor>? _chatCursors, _fileCursors, _metaCursors;
        bool? _readable;
        Lazy<Dictionary<string, string>> _slugs = new(() => []);
        int _done, _next;
        long _failedRecency = long.MaxValue, _reported;
        volatile bool _wrote;

        public void Run(SyncRequest request)
        {
            bool finished = index.GetState(ReaderState) == ReaderVersion;
            // Until one pass has ended, old chats can be missing, and nothing but a full comparison finds them.
            bool full = request.Full || !finished;
            var changed = request.ChangedFolders.Concat(request.ChangedFiles).ToList();
            bool Touched(string folder) { var k = PathNorm.Key(folder); return full || changed.Any(c => PathNorm.Key(c) is { Length: > 0 } x && (PathNorm.IsUnder(x, k) || PathNorm.IsUnder(k, x))); }

            var end = new ImportBatch();
            var work = new Dictionary<string, Work>(StringComparer.OrdinalIgnoreCase);
            if (full)
            {
                _chatCursors = index.GetCursors(ChatImporter.CursorPath(_database, ""));
                _fileCursors = index.GetCursors(source._files.Projects + Path.DirectorySeparatorChar);
                _metaCursors = index.GetCursors(source._files.Chats + Path.DirectorySeparatorChar);
            }

            IReadOnlyList<ChatHeader> headers = [];
            // The database is opened only when it has news. Opening it while Cursor runs changes the time of a side file, which is reported as a change again.
            var stamp = DatabaseStamp(_database, _running);
            bool readDatabase = stamp is not null && Touched(source._storage) && !(finished && (source._stamp ?? index.GetState(DatabaseState)) == stamp) && HasDatabase;
            long recency = finished && source._recency is { } known ? known : long.TryParse(index.GetState(RecencyState), CultureInfo.InvariantCulture, out var saved) ? saved : 0;
            if (readDatabase)
            {
                Report("Reading the list of chats", 0, 0, true);
                long recheck = (source.Now() - Recheck).ToUnixTimeMilliseconds();
                (headers, var worktrees, var pulls) = Read(c =>
                {
                    using var db = new CursorDb(c);
                    bool items = ForeignDb.HasTable(c, "ItemTable");
                    return (db.Headers(full ? 0 : Math.Min(recency, recheck)), items ? db.Item(CursorRegistry.WorktreeKey) : null, items ? db.Items(CursorRegistry.PullRequestPrefix) : []);
                });
                foreach (var h in headers)
                    if (h.Recency >= recheck || !ChatState.HasHeader(ChatCursor(h.Id), h.Hash)) work[h.Id] = new(h.Id, CursorJson.Time(h.Recency) ?? default, h, null, null);
                AddWorktrees(end, worktrees);
                AddPullRequests(end, pulls, full ? headers : null);
                if (headers.Count > 0) recency = Math.Max(recency, headers[0].Recency);
            }

            bool commandLine = Touched(source._files.Chats);
            var files = full ? source._files.All(ct) : Touched(source._files.Projects) ? source._files.Changed(changed, ct) : [];
            Dictionary<string, CliChat> cli = full || commandLine || files.Count > 0 ? source._files.CommandLineChats() : [];
            AddFiles(work, files, cli);
            _slugs = new(() => Slugs(headers, cli));

            Import([.. work.Values.OrderByDescending(w => w.Time).ThenBy(w => w.Id, StringComparer.Ordinal)]);

            ct.ThrowIfCancellationRequested();
            if (full && !finished) end.State[ReaderState] = ReaderVersion;
            // A chat that failed stays above the mark, so the next pass takes it again.
            recency = Math.Min(recency, _failedRecency);
            bool save = readDatabase && (_wrote || !end.IsEmpty), complete = _failedRecency == long.MaxValue;
            if (save && index.GetState(RecencyState) != Text(recency)) end.State[RecencyState] = Text(recency);
            if (save && complete && index.GetState(DatabaseState) != stamp) end.State[DatabaseState] = stamp!;
            if (!end.IsEmpty) index.Commit(end);
            if (readDatabase) { source._recency = recency; if (complete) source._stamp = stamp; }
            Report("Up to date", work.Count, work.Count, true);
        }

        static string Text(long n) => n.ToString(CultureInfo.InvariantCulture);

        /// <summary>The database exists and has the tables of the versions that this reader knows. Opens it at the first call.</summary>
        bool HasDatabase
        {
            get { lock (_repos) return _readable ??= File.Exists(_database) && Read(d => ForeignDb.HasTable(d, "composerHeaders") && ForeignDb.HasTable(d, "cursorDiskKV")); }
        }

        T Read<T>(Func<SqliteConnection, T> work) => ForeignDb.Read(_database, work, _running);

        FileCursor? ChatCursor(string id)
        {
            var path = ChatImporter.CursorPath(_database, id);
            return _chatCursors is null ? index.GetCursor(path) : _chatCursors.GetValueOrDefault(path);
        }

        FileCursor? Cursor(string path) => _fileCursors is null ? index.GetCursor(path) : _fileCursors.GetValueOrDefault(path);

        void AddWorktrees(ImportBatch end, string? json)
        {
            var list = CursorRegistry.Worktrees(json, Directory.Exists);
            var hash = CursorJson.Hash(string.Join('|', list)).ToString("x16");
            if (list.Count == 0 || index.GetState(WorktreeState) == hash) return;
            end.Worktrees.AddRange(list);
            end.State[WorktreeState] = hash;
        }

        void AddPullRequests(ImportBatch end, List<(string Key, string Value)> items, IReadOnlyList<ChatHeader>? all)
        {
            var hash = CursorJson.Hash(string.Join('|', items)).ToString("x16");
            if (items.Count == 0 || index.GetState(PullRequestState) == hash) return;
            all ??= Read(c => { using var db = new CursorDb(c); return db.Headers(0); });
            end.PullRequests.AddRange(CursorRegistry.PullRequests(items, all));
            end.State[PullRequestState] = hash;
        }

        void AddFiles(Dictionary<string, Work> work, List<TranscriptFile> files, Dictionary<string, CliChat> cli)
        {
            // A chat that moved to another window has a file in two folders. The longer one has everything.
            if (_fileCursors is null) files = [.. files.Concat(files.Where(f => f.ParentId is null && Cursor(f.Path) is null).SelectMany(f => source._files.OfChat(f.Id)).ToList()).DistinctBy(f => f.Path, StringComparer.OrdinalIgnoreCase)];
            foreach (var same in files.GroupBy(f => f.Id, StringComparer.OrdinalIgnoreCase))
            {
                var f = same.OrderByDescending(x => x.Size).ThenByDescending(x => x.WriteTicks).ThenBy(x => x.Path, StringComparer.Ordinal).First();
                if (source.Now() - f.Written < LiveWindow) source.Remember(f, null, cli.GetValueOrDefault(f.Id)?.Folder);
                if (work.TryGetValue(f.Id, out var w)) { work[f.Id] = w with { File = f }; continue; }
                // The transcript of a chat in the database is not read. But when it is reported as changed, the chat has news.
                bool news = ChatState.InDatabase(ChatCursor(f.Id)) ? _chatCursors is null : !f.IsCurrent(Cursor(f.Path)) || MetaChanged(cli.GetValueOrDefault(f.Id));
                if (news) work[f.Id] = new(f.Id, f.Written, null, f, cli.GetValueOrDefault(f.Id));
            }
            foreach (var c in cli.Values)
                if (!work.ContainsKey(c.Id) && MetaChanged(c)) work[c.Id] = new(c.Id, c.Updated ?? c.Created ?? default, null, null, c);
                else if (work.TryGetValue(c.Id, out var w) && w.Cli is null) work[c.Id] = w with { Cli = c };
        }

        bool MetaChanged(CliChat? c) => c?.MetaCursor is { } m && (_metaCursors is null ? index.GetCursor(m.Path) : _metaCursors.GetValueOrDefault(m.Path)) is var old && (old is null || old.Size != m.Size || old.LastWriteUtcTicks != m.LastWriteUtcTicks);

        Dictionary<string, string> Slugs(IReadOnlyList<ChatHeader> headers, Dictionary<string, CliChat> cli)
        {
            var d = new Dictionary<string, string>();
            foreach (var p in headers.SelectMany(h => h.Repos.Select(r => (string?)PathNorm.Native(r.Path)).Append(h.Folder)).Concat(headers.Select(h => h.WorkspaceFile).Distinct().OfType<string>().SelectMany(_repos.WorkspaceFolders)).Concat(cli.Values.Select(c => c.Folder)).Distinct())
                if (p is { Length: > 0 }) d.TryAdd(CursorFiles.Slug(p), p);
            return d;
        }

        void Import(List<Work> work)
        {
            if (work.Count == 0) return;
            Report("Reading conversations", 0, work.Count, true);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            // Own threads, because the reads block, and with low priority, because the user works on this computer.
            var workers = Enumerable.Range(0, Math.Min(source.Workers, work.Count)).Select(_ => Task.Factory.StartNew(() =>
            {
                Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
                try { Worker(work, stop.Token); }
                catch { stop.Cancel(); throw; }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
            try { Task.WaitAll(workers); }
            catch (AggregateException e)
            {
                ct.ThrowIfCancellationRequested();
                ExceptionDispatchInfo.Throw(e.InnerExceptions.FirstOrDefault(x => x is not OperationCanceledException) ?? e.InnerExceptions[0]);
            }
        }

        void Worker(List<Work> work, CancellationToken stop)
        {
            var importer = new ChatImporter(_repos, _database, source.Now);
            var transcripts = new TranscriptImporter(_repos);
            var batch = new ImportBatch();
            long characters = 0;
            var current = Take();
            while (current is not null)
            {
                try
                {
                    if (HasDatabase) Read(c => { using var db = new CursorDb(c); Some(db); return 0; });
                    else Some(null);
                }
                catch (SqliteException)
                {
                    // One damaged page must not hide all other chats.
                    if (current!.Header is { } h) lock (_repos) _failedRecency = Math.Min(_failedRecency, h.Recency);
                    current = Take();
                }
                if (Full() || current is null) Flush();
            }

            void Flush()
            {
                // The commit holds the lock of the index. A slow thread there would block all others.
                Thread.CurrentThread.Priority = ThreadPriority.Normal;
                if (!batch.IsEmpty) { index.Commit(batch); _wrote = true; }
                Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
                batch = new ImportBatch(); characters = 0;
            }

            bool Full() => batch.Count >= (Volatile.Read(ref _done) < FirstChats ? FirstBatchRecords : BatchRecords) || characters >= BatchCharacters;

            // A connection stays open for a short time only: Cursor can start and write at any moment.
            void Some(CursorDb? db)
            {
                for (long start = Stopwatch.GetTimestamp(); current is not null && !Full() && Stopwatch.GetElapsedTime(start) < TimeSpan.FromMilliseconds(500); current = Take())
                    One(db, current);
            }

            Work? Take()
            {
                stop.ThrowIfCancellationRequested();
                int i = Interlocked.Increment(ref _next) - 1;
                return i < work.Count ? work[i] : null;
            }

            void One(CursorDb? db, Work w)
            {
                // A record is complete or absent: a retry after an error starts with a new part.
                var part = new ImportBatch();
                var header = w.Header ?? (db?.Header(w.Id));
                bool done = header is not null && importer.Import(db!, header, ChatCursor(w.Id), w.File is not null && Cursor(w.File.Path) is not null, part);
                bool meta = MetaChanged(w.Cli);
                // Row and file can both be known already, for example for a chat of the last hour, which is always compared.
                bool known = part.IsEmpty && !meta && w.File is not null && w.File.IsCurrent(Cursor(w.File.Path));
                if (!done && !known && w.File is not null)
                {
                    try { transcripts.Import(w.File, Cursor(w.File.Path), w.Cli, header, s => _slugs.Value.GetValueOrDefault(CursorFiles.Slug(s)), part); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // gone or locked: the next pass takes it
                    if (part.Conversations.LastOrDefault() is { } v && source.Now() - w.File.Written < LiveWindow) source.Remember(w.File, v.Title, v.Folder);
                }
                else if (w.File is null && w.Cli is { } c && header is null)
                    part.Conversations.Add(new() { SourceId = c.Id, Title = c.Title, Folder = c.Folder, StartedAt = c.Created, LastActiveAt = c.Updated ?? c.Created });
                if (meta) part.Cursors.Add(w.Cli!.MetaCursor!);
                Append(batch, part);
                foreach (var m in part.Messages) characters += m.Text.Length;
                Report("Reading conversations", Interlocked.Increment(ref _done), work.Count, false);
            }
        }

        static void Append(ImportBatch to, ImportBatch from)
        {
            to.Conversations.AddRange(from.Conversations); to.Messages.AddRange(from.Messages); to.Usage.AddRange(from.Usage); to.Paths.AddRange(from.Paths);
            to.GitActions.AddRange(from.GitActions); to.Commits.AddRange(from.Commits); to.BranchLinks.AddRange(from.BranchLinks); to.PullRequests.AddRange(from.PullRequests);
            to.Cursors.AddRange(from.Cursors); to.ResetConversations.UnionWith(from.ResetConversations);
        }

        void Report(string stage, int done, int total, bool always)
        {
            if (progress is null) return;
            long now = Stopwatch.GetTimestamp(), last = Interlocked.Read(ref _reported);
            if (!always && (Stopwatch.GetElapsedTime(last, now) < TimeSpan.FromMilliseconds(100) || Interlocked.CompareExchange(ref _reported, now, last) != last)) return;
            progress.Report(new(AgentIds.Cursor, stage, done, total));
        }
    }

    /// <summary>
    /// Changes with every commit to the database. Null when there is no database. Windows can write the file times late while Cursor
    /// has the files open, but the start of the "-shm" file counts the commits, and reading it as a file leaves no trace.
    /// Without that file, a running Cursor makes every stamp different.
    /// </summary>
    internal static string? DatabaseStamp(string database, bool running)
    {
        var f = new FileInfo(database);
        if (!f.Exists) return null;
        static string Of(FileInfo f) => f.Exists ? string.Create(CultureInfo.InvariantCulture, $"{f.Length},{f.LastWriteTimeUtc.Ticks}") : "-";
        string shm = "";
        try
        {
            // The lock bytes of SQLite start at 120. A buffered read would touch them.
            using var s = new FileStream(database + "-shm", FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 0);
            Span<byte> head = stackalloc byte[48];
            if (s.ReadAtLeast(head, head.Length, false) == head.Length) shm = Convert.ToHexString(head);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return running && shm.Length == 0 ? "?" + Guid.NewGuid() : Of(f) + ";" + Of(new FileInfo(database + "-wal")) + ";" + shm;
    }

    // ---------- live sessions ----------

    void Remember(TranscriptFile f, string? title, string? folder)
    {
        lock (_active) _active[f.Id] = _active.TryGetValue(f.Id, out var old) ? (f, title ?? old.Title, folder ?? old.Folder) : (f, title, folder);
    }

    /// <summary>
    /// Cursor does not record which chats run. A chat counts as live when it changed in the last minutes: in the database while
    /// Cursor runs, or in a transcript that the last sync saw.
    /// </summary>
    public IReadOnlyList<LiveSession> GetLiveSessions()
    {
        lock (_liveLock)
        {
            if (_liveRead != long.MinValue && Stopwatch.GetElapsedTime(_liveRead) < TimeSpan.FromSeconds(3)) return _live;
            var now = Now();
            var found = new Dictionary<string, LiveSession>(StringComparer.OrdinalIgnoreCase);
            if (File.Exists(_database) && IsCursorRunning())
                try { foreach (var s in FromDatabase(now)) found[s.SourceId] = s; }
                catch (SqliteException) { } // busy: the next call sees it
            foreach (var s in FromTranscripts(now)) found.TryAdd(s.SourceId, s);
            _live = [.. found.Values.OrderByDescending(s => s.UpdatedAt)];
            _liveRead = Stopwatch.GetTimestamp();
            return _live;
        }
    }

    List<LiveSession> FromDatabase(DateTimeOffset now) => ForeignDb.Read(_database, c =>
    {
        var l = new List<LiveSession>();
        if (!ForeignDb.HasTable(c, "composerHeaders")) return l;
        using var db = new CursorDb(c);
        foreach (var h in db.Headers((now - LiveWindow).ToUnixTimeMilliseconds()).Where(h => !h.Subagent).Take(20))
        {
            var at = CursorJson.Time(h.Recency) ?? now;
            bool busy = db.Detail(h.Id).Status is { } s ? s == "generating" : now - at < BusyWindow;
            l.Add(new(AgentIds.Cursor, h.Id, h.Title, h.Folder ?? h.Repos.Select(r => PathNorm.Native(r.Path)).FirstOrDefault(p => p.Length > 0), busy, at));
        }
        return l;
    }, true);

    List<LiveSession> FromTranscripts(DateTimeOffset now)
    {
        List<KeyValuePair<string, (TranscriptFile File, string? Title, string? Folder)>> active;
        lock (_active) active = [.. _active];
        var l = new List<LiveSession>();
        foreach (var (id, a) in active)
        {
            var f = new FileInfo(a.File.Path);
            if (!f.Exists || now - f.LastWriteTimeUtc > LiveWindow) { lock (_active) _active.Remove(id); continue; }
            if (a.File.ParentId is null) l.Add(new(AgentIds.Cursor, id, a.Title, a.Folder, !TurnEnded(f) && now - f.LastWriteTimeUtc < BusyWindow, f.LastWriteTimeUtc));
        }
        return l;
    }

    /// <summary>The last line of a transcript is a "turn_ended" record when the agent waits for the user.</summary>
    static bool TurnEnded(FileInfo f)
    {
        try
        {
            using var s = new FileStream(f.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var b = new byte[Math.Min(2048, s.Length)];
            s.Position = s.Length - b.Length;
            var text = b.AsSpan(0, s.ReadAtLeast(b, b.Length, false)).TrimEnd("\r\n "u8);
            var last = text[(text.LastIndexOf((byte)'\n') + 1)..];
            return last.IndexOf("\"turn_ended\""u8) is >= 0 and < 40;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; }
    }
}
