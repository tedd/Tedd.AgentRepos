using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using AgentRepos.Core.Model;
using AgentRepos.Core.Storage;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace AgentRepos.Core.Agents.Codex;

/// <summary>
/// One sync. Three steps, each with the newest threads first: (1) the thread list, worktrees and rate limits in one batch,
/// (2) messages, tool calls and git commands from the history database, (3) token counts from the rollout files.
/// Step 3 has to unpack the files, so it comes last. Every batch holds the records and the cursor that belongs to them.
/// </summary>
internal sealed class CodexSync(CodexHome home, string stateDb, string? historyDb, IAgentIndex index, bool ownerRunning, IProgress<SyncProgress>? progress)
{
    /// <summary>Ordinals and file positions of one part of a thread are below 2^40.</summary>
    public const int PartShift = 40;
    const int BatchRecords = 3000;
    const long NoLimit = long.MaxValue;
    static readonly TimeSpan ReadTime = TimeSpan.FromMilliseconds(200), CommitTime = TimeSpan.FromMilliseconds(700);

    /// <param name="Limit">Items from this ordinal on were cut off when the user edited an earlier message.</param>
    /// <param name="Earlier">A part that the newest one does not continue.</param>
    sealed record Part(string Storage, string RolloutPath, long Limit, bool Earlier);

    sealed class Job(ThreadRow row, ThreadCursor cursor, Projection? projection, Lazy<List<Part>> parts, bool items)
    {
        public ThreadRow Row => row;
        public Projection? Projection => projection;
        public List<Part> Parts => parts.Value;
        public bool NeedsItems => items;
        public ThreadCursor Cursor = cursor;
        public bool Started;
    }

    Dictionary<string, Projection> _projections = [];
    HashSet<string> _voice = [];
    readonly Dictionary<string, ThreadCursor> _known = [];

    /// <param name="listed">Called with the compared threads as soon as the list is in the index. A full sync compares all of them.</param>
    public void Run(bool full, Action<IReadOnlyCollection<ThreadRow>> listed, CancellationToken ct)
    {
        foreach (var c in index.GetCursors(ThreadCursor.Prefix).Values) { var t = ThreadCursor.Parse(c); _known[t.Id] = t; }
        var mark = index.GetState("threads");
        var name = Path.GetFileName(stateDb) + "|";
        long since = 0;
        if (mark is null || !mark.StartsWith(name, StringComparison.Ordinal) || !long.TryParse(mark.AsSpan(name.Length), CultureInfo.InvariantCulture, out since)) full = true;

        var (rows, newest, recent) = ForeignDb.Read(stateDb, db =>
        {
            var (l, n) = CodexTables.ReadThreads(db, full ? null : since);
            return (l, n, n == since ? [] : CodexTables.NewestRollouts(db, 12));
        }, ownerRunning);
        if (historyDb is not null)
            (_projections, _voice) = ForeignDb.Read(historyDb, db => (CodexTables.ReadProjections(db), CodexTables.ReadVoiceThreads(db)), ownerRunning);
        ct.ThrowIfCancellationRequested();

        var byId = rows.ToDictionary(r => r.Id);
        if (!full && _known.Values.Where(c => !byId.ContainsKey(c.Id) && IsBehind(c)).Select(c => c.Id).ToList() is { Count: > 0 } behind)
            foreach (var r in ForeignDb.Read(stateDb, db => CodexTables.ReadThreads(db, behind), ownerRunning)) byId[r.Id] = r;
        var ordered = byId.Values.OrderByDescending(r => r.RecencyMs).ToList();

        var first = new ImportBatch();
        foreach (var r in ordered) AddThread(first, r);
        AddAttachments(first);
        AddQuota(first, recent);
        if (mark != name + newest) first.State["threads"] = name + newest.ToString(CultureInfo.InvariantCulture);
        if (!first.IsEmpty) index.Commit(first);
        listed(ordered);

        var jobs = ordered.Select(ToJob).OfType<Job>().ToList();
        var items = jobs.Where(j => j.NeedsItems).ToList();
        if (items.Count > 0) ReadItems(items, ct);
        if (jobs.Count > 0) ReadRollouts(jobs, ct);
    }

    // ---------- step 1: threads ----------

    /// <summary>The history has more than the index. Only for threads whose row was not read.</summary>
    bool IsBehind(ThreadCursor c) =>
        c.Storage.Length == 0 || (c.Storage.StartsWith(ThreadCursor.FilePrefix, StringComparison.Ordinal)
            ? c.Bytes < 0 || _projections.ContainsKey(c.Storage[ThreadCursor.FilePrefix.Length..])
            : _projections.TryGetValue(c.Storage, out var p) && (c.Bytes != p.Bytes || c.Revision != p.Revision || c.TokenBytes < p.Bytes));

    void AddThread(ImportBatch b, ThreadRow r)
    {
        if (!_known.TryGetValue(r.Id, out var c)) c = new(r.Id);
        if (c.Fingerprint == r.Fingerprint) { _known[r.Id] = c; return; }
        b.Conversations.Add(new()
        {
            SourceId = r.Id, ParentSourceId = r.Parent, Kind = r.Kind == ThreadKind.Main ? ConversationKind.Main : ConversationKind.Subagent, Title = r.Title, Model = r.Model,
            Folder = r.Folder.Length > 0 ? r.Folder : null, RemoteUrl = r.RemoteUrl, StartedAt = CodexSink.Time(r.CreatedMs), LastActiveAt = CodexSink.Time(r.RecencyMs), Archived = r.Archived,
            SourcePath = r.RolloutPath,
            // The list has the branch that Codex saw last. The rollout has the one at the start, which is better when it is known.
            Branch = c.StartBranch is null ? r.Branch : null
        });
        AddLastBranch(b, r, c.StartBranch);
        c = c with { Fingerprint = r.Fingerprint };
        b.Cursors.Add(c.ToCursor());
        _known[r.Id] = c;
    }

    static void AddLastBranch(ImportBatch b, ThreadRow r, string? startBranch)
    {
        if (startBranch is not null && !string.IsNullOrEmpty(r.Branch) && r.Branch != startBranch)
            b.BranchLinks.Add(new(r.Id, r.Branch, r.Folder, BranchRelation.Interacted, CodexSink.Time(r.RecencyMs)));
    }

    void AddAttachments(ImportBatch b)
    {
        var (worktrees, pulls) = ForeignDb.Read(stateDb, CodexTables.ReadAttachments, ownerRunning);
        worktrees = CodexWorktrees.AddOwners(home, worktrees);
        var state = IndexStore.Hash(string.Join('\n', worktrees) + "\n" + string.Join('\n', pulls)).ToString("x");
        if (worktrees.Count + pulls.Count == 0 || index.GetState("attachments") == state) return;
        b.Worktrees.AddRange(worktrees);
        b.PullRequests.AddRange(pulls);
        b.State["attachments"] = state;
    }

    void AddQuota(ImportBatch b, List<string> rollouts)
    {
        (DateTimeOffset At, JsonElement Limits)? best = null;
        foreach (var f in rollouts)
            try { if (File.Exists(f) && CodexRollout.LastRateLimits(f) is { } x && (best is null || x.At > best.Value.At)) best = x; }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        if (best is not { } q) return;
        long at = q.At.ToUnixTimeMilliseconds();
        var old = index.GetState("quota")?.Split('|');
        if (old is { Length: 2 } && long.TryParse(old[0], CultureInfo.InvariantCulture, out long before) && before >= at) return;
        var windows = CodexQuota.Read(q.At, q.Limits);
        if (windows.Count == 0) return;
        b.Quota.AddRange(windows);
        // The plan of the user can change. A window that is gone must not stay with its old value.
        foreach (var gone in (old is { Length: 2 } ? old[1].Split(',') : []).Except(windows.Select(w => w.Window)))
            b.Quota.Add(new(gone, CodexQuota.Label(gone), null, null, false, false, q.At, "Codex does not report this limit any more."));
        b.State["quota"] = at.ToString(CultureInfo.InvariantCulture) + "|" + string.Join(',', windows.Select(w => w.Window));
    }

    Job? ToJob(ThreadRow r)
    {
        var c = _known[r.Id];
        var parts = new Lazy<List<Part>>(() => PartsOf(r));
        if (_projections.TryGetValue(r.Storage, out var p))
        {
            bool items = c.Storage != r.Storage || c.Bytes != p.Bytes || c.Revision != p.Revision;
            return items || c.TokenBytes < p.Bytes ? new(r, c, p, parts, items) : null;
        }
        if (CodexRollout.Find(r.RolloutPath) is not { } file) return null;
        return c.Storage != ThreadCursor.FilePrefix + r.Storage || c.Bytes != new FileInfo(file).Length ? new(r, c, null, parts, false) : null;
    }

    // ---------- split threads ----------

    readonly Lock _segmentLock = new();
    Dictionary<string, SortedDictionary<string, string>>? _segments;

    /// <summary>
    /// When the user edits an earlier message, Codex continues in a new file with a segment id. "history_base" in its first line names the file
    /// and the ordinal where it continues. Without it, the conversation was started again, and the older files are an earlier version.
    /// </summary>
    List<Part> PartsOf(ThreadRow r)
    {
        if (!r.IsSplit) return [new(r.Storage, r.RolloutPath, NoLimit, false)];
        SortedDictionary<string, string> files;
        lock (_segmentLock)
        {
            _segments ??= ListSegments();
            files = _segments.GetValueOrDefault(r.Id) ?? [];
        }
        var byStorage = files.Values.DistinctBy(f => CodexTables.StorageId(f, r.Id)).ToDictionary(f => CodexTables.StorageId(f, r.Id));
        byStorage[r.Storage] = r.RolloutPath;
        var chain = new List<Part>();
        (string Storage, long Limit)? next = (r.Storage, NoLimit);
        while (next is { } n && byStorage.Remove(n.Storage, out var path))
        {
            chain.Add(new(n.Storage, path, n.Limit, false));
            try { next = CodexRollout.Find(path) is { } f ? CodexRollout.HistoryBase(f, CancellationToken.None) : null; }
            catch (IOException) { next = null; }
        }
        chain.Reverse();
        return [.. byStorage.OrderBy(x => Path.GetFileName(x.Value), StringComparer.Ordinal).Select(x => new Part(x.Key, x.Value, NoLimit, true)), .. chain];
    }

    /// <summary>Thread id to its files, by name, which starts with the time. Only threads that have a segment.</summary>
    Dictionary<string, SortedDictionary<string, string>> ListSegments()
    {
        const int id = 36;
        var all = new Dictionary<string, SortedDictionary<string, string>>();
        var split = new HashSet<string>();
        foreach (var dir in (string[])[home.Sessions, home.ArchivedSessions])
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var f in Directory.EnumerateFiles(dir, "rollout-*.jsonl*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }))
            {
                var plain = f.EndsWith(".zst", StringComparison.OrdinalIgnoreCase) ? f[..^4] : f;
                var n = Path.GetFileNameWithoutExtension(plain);
                bool segment = n.Length > 2 * id + 1 && n[^(id + 1)] == '_';
                if (n.Length <= id) continue;
                var thread = segment ? n[^(2 * id + 1)..^(id + 1)] : n[^id..];
                if (segment) split.Add(thread);
                if (!all.TryGetValue(thread, out var l)) all[thread] = l = new(StringComparer.Ordinal);
                l[Path.GetFileName(plain)] = plain;
            }
        }
        return all.Where(x => split.Contains(x.Key)).ToDictionary();
    }

    // ---------- step 2: items ----------

    sealed record Chunk(CodexSink Sink, List<ThreadCursor> Cursors, bool LastIsPartial);

    void ReadItems(List<Job> jobs, CancellationToken ct)
    {
        var queue = new ConcurrentQueue<Job>(jobs);
        int done = 0;
        progress?.Report(new(AgentIds.Codex, "Reading conversations", 0, jobs.Count));
        Workers(jobs.Count, ct, token =>
        {
            var mine = new Queue<Job>();
            var batch = new ImportBatch();
            var time = Stopwatch.StartNew();
            while (true)
            {
                while (mine.Count < 8 && queue.TryDequeue(out var j)) mine.Enqueue(j);
                if (mine.Count == 0) break;
                token.ThrowIfCancellationRequested();
                Chunk chunk;
                try { chunk = ForeignDb.Read(historyDb!, db => ReadChunk(db, mine, token), ownerRunning); }
                catch (SqliteException e) when (e.SqliteErrorCode is not (5 or 6)) { mine.Dequeue(); continue; }   // a damaged page: go on with the next thread
                chunk.Sink.MoveTo(batch);
                foreach (var c in chunk.Cursors)
                {
                    var job = mine.Peek();
                    (job.Cursor, job.Started) = (c, true);
                    batch.Cursors.Add(c.ToCursor());
                    if (chunk.LastIsPartial && c == chunk.Cursors[^1]) break;
                    mine.Dequeue();
                    Interlocked.Increment(ref done);
                }
                if (batch.Count < BatchRecords && time.Elapsed < CommitTime) continue;
                Commit(ref batch);
                time.Restart();
            }
            Commit(ref batch);
        });

        void Commit(ref ImportBatch b)
        {
            if (b.IsEmpty) return;
            CommitFast(b);
            b = new();
            progress?.Report(new(AgentIds.Codex, "Reading conversations", Volatile.Read(ref done), jobs.Count));
        }
    }

    /// <summary>Reads for a short time on one connection. Codex cannot shorten its log while a reader is open. Can run again after an error, so it changes no job.</summary>
    Chunk ReadChunk(SqliteConnection db, IEnumerable<Job> jobs, CancellationToken ct)
    {
        var sink = new CodexSink();
        var cursors = new List<ThreadCursor>();
        var time = Stopwatch.StartNew();
        using var k = db.CreateCommand();
        k.CommandText = """
            SELECT updated_at_ordinal, rollout_ordinal, turn_id, item_id, item_type, item_json, coalesce(started_at_ms, created_at_ms), coalesce(completed_at_ms, created_at_ms)
            FROM thread_items WHERE thread_id=$t AND updated_at_ordinal>=$o ORDER BY updated_at_ordinal
            """;
        k.Parameters.AddWithValue("$t", "");
        k.Parameters.AddWithValue("$o", 0L);
        foreach (var job in jobs)
        {
            var c = job.Cursor;
            bool complete = ReadThread(db, k, job, ref c, sink, time, ct);
            cursors.Add(c);
            if (!complete) return new(sink, cursors, true);
            if (sink.Count >= BatchRecords || time.Elapsed > ReadTime) break;
        }
        return new(sink, cursors, false);
    }

    bool ReadThread(SqliteConnection db, SqliteCommand k, Job job, ref ThreadCursor c, CodexSink sink, Stopwatch time, CancellationToken ct)
    {
        var row = job.Row;
        var p = job.Projection!.Value;
        if (!job.Started)
        {
            bool fresh = c.Storage != row.Storage || c.Bytes > p.Bytes || c.Part == c.Parts - 1 && c.Ordinal > p.Ordinal || c.LastItem.Length > 0 && !Exists(db, c, job)
                || c.Part < c.Parts - 1 && c.Parts != job.Parts.Count;
            if (fresh)
            {
                if (c.Storage.Length > 0) sink.Batch.ResetConversations.Add(row.Id);
                c = new ThreadCursor(row.Id) { Fingerprint = c.Fingerprint, StartBranch = c.StartBranch, Storage = row.Storage, Parts = job.Parts.Count };
                sink.Touch(row.Id, row.Folder, PathUse.WorkingFolder, row.CreatedMs);
            }
            c = c with { Bytes = -1 };
        }
        bool voice = _voice.Contains(row.Storage);
        while (true)
        {
            // The older parts of a split thread do not change, so their files are not opened again.
            bool newest = c.Part == c.Parts - 1;
            var part = newest ? new(row.Storage, row.RolloutPath, NoLimit, false) : job.Parts[c.Part];
            if (c.Part > 0 && c.Ordinal == 0 && !part.Earlier && job.Parts[c.Part - 1].Earlier)
                sink.Message(row.Id, "restart", ((long)c.Part << PartShift) - 1, MessageRole.Notice, "The conversation was started again here. The text above is an earlier version.", null);
            if (!ReadPart(k, row, part, ref c, voice, sink, time, ct)) return false;
            if (newest) break;
            c = c with { Part = c.Part + 1, Ordinal = 0, LastTurn = "", LastItem = "" };
        }
        if (voice) ReadVoice(db, row, c.Part, sink);
        c = c with { Bytes = p.Bytes, Revision = p.Revision, Done = c.Ordinal };
        return true;
    }

    /// <summary>The last item that was imported is gone when the user went back in the conversation.</summary>
    static bool Exists(SqliteConnection db, ThreadCursor c, Job job)
    {
        using var k = db.CreateCommand();
        k.CommandText = "SELECT 1 FROM thread_items WHERE thread_id=$t AND turn_id=$u AND item_id=$i";
        k.Parameters.AddWithValue("$t", c.Part == c.Parts - 1 || c.Part >= job.Parts.Count ? c.Storage : job.Parts[c.Part].Storage);
        k.Parameters.AddWithValue("$u", c.LastTurn);
        k.Parameters.AddWithValue("$i", c.LastItem);
        return k.ExecuteScalar() is not null;
    }

    static bool ReadPart(SqliteCommand k, ThreadRow row, Part part, ref ThreadCursor c, bool voice, CodexSink sink, Stopwatch time, CancellationToken ct)
    {
        k.Parameters[0].Value = part.Storage;
        k.Parameters[1].Value = c.Ordinal;
        using var r = k.ExecuteReader();
        var h = r.Handle!;
        long next = c.Ordinal, shift = (long)c.Part << PartShift;
        string lastTurn = c.LastTurn, lastItem = c.LastItem;
        HashSet<string>? open = null;
        bool complete = true;
        for (int n = 1; r.Read(); n++)
        {
            long at = r.GetInt64(0);
            // Items with the same ordinal stay together, because the cursor is an ordinal.
            if (at >= next && n > 1 && (sink.Count >= BatchRecords || (n & 63) == 0 && time.Elapsed > ReadTime)) { complete = false; break; }
            if ((n & 255) == 0) ct.ThrowIfCancellationRequested();
            next = at + 1;
            (lastTurn, lastItem) = (r.GetString(2), r.GetString(3));
            // The text of the row is read in the memory of SQLite. The rows have 4 GB in total.
            var type = raw.sqlite3_column_blob(h, 4);
            if (type.SequenceEqual("reasoning"u8)) continue;
            var key = lastTurn + "|" + lastItem;
            long ordinal = r.GetInt64(1);
            bool again = ordinal < c.Done && !c.Open.Contains(key);
            var item = new ItemInfo(row.Id, c.Part == 0 ? key : c.Part + "|" + key, shift + ordinal, r.IsDBNull(6) ? null : r.GetInt64(6), r.IsDBNull(7) ? null : r.GetInt64(7), ordinal < part.Limit, !again, voice, row.Kind != ThreadKind.Main);
            bool closed = CodexItems.Read(item, type, raw.sqlite3_column_blob(h, 5), sink);
            if (closed == (open ?? c.Open).Contains(key)) { open ??= [.. c.Open]; if (closed) open.Remove(key); else open.Add(key); }
        }
        c = c with { Ordinal = next, LastTurn = lastTurn, LastItem = lastItem, Open = open ?? c.Open };
        return complete;
    }

    /// <summary>The spoken words of a voice session. There are few, so they are all read again.</summary>
    static void ReadVoice(SqliteConnection db, ThreadRow row, int part, CodexSink sink)
    {
        using var k = db.CreateCommand();
        k.CommandText = "SELECT item_id, rollout_ordinal, created_at_ms, item_json FROM thread_realtime_items WHERE thread_id=$t AND item_type='transcript_segment' ORDER BY rollout_ordinal";
        k.Parameters.AddWithValue("$t", row.Storage);
        using var r = k.ExecuteReader();
        while (r.Read())
            try
            {
                using var d = JsonDocument.Parse(r.GetString(3));
                if (d.RootElement.Text("text") is { } text && !string.IsNullOrWhiteSpace(text) && d.RootElement.Text("role") is { } role and ("user" or "assistant"))
                    sink.Message(row.Id, "voice|" + r.GetString(0), ((long)part << PartShift) + r.GetInt64(1), role == "user" ? MessageRole.User : MessageRole.Assistant, text.Trim(), r.GetInt64(2));
            }
            catch (JsonException) { }
    }

    // ---------- step 3: rollout files ----------

    void ReadRollouts(List<Job> jobs, CancellationToken ct)
    {
        var queue = new ConcurrentQueue<Job>(jobs);
        int done = 0;
        progress?.Report(new(AgentIds.Codex, "Reading token counts", 0, jobs.Count));
        Workers(jobs.Count, ct, token =>
        {
            var batch = new ImportBatch();
            var time = Stopwatch.StartNew();
            while (queue.TryDequeue(out var job))
            {
                try { ReadRollout(job, ref batch, token); }
                catch (IOException) { }                     // moved or locked now: the cursor stays, so the next sync reads it
                catch (UnauthorizedAccessException) { }
                Interlocked.Increment(ref done);
                if (batch.Count < BatchRecords && time.Elapsed < CommitTime) continue;
                Commit(ref batch);
                time.Restart();
            }
            Commit(ref batch);
        });

        void Commit(ref ImportBatch b)
        {
            if (b.IsEmpty) return;
            CommitFast(b);
            b = new();
            progress?.Report(new(AgentIds.Codex, "Reading token counts", Volatile.Read(ref done), jobs.Count));
        }
    }

    void ReadRollout(Job job, ref ImportBatch batch, CancellationToken ct)
    {
        var row = job.Row;
        var c = job.Cursor;
        bool items = job.Projection is null;
        // Nothing is known about the end of the items when step 2 failed for this thread.
        if (!items && c.Storage != row.Storage) return;
        bool fresh = items && c.Storage != ThreadCursor.FilePrefix + row.Storage;
        bool found = false, seen = false;
        string? startBranch = c.StartBranch, parent = null;
        long length = 0;
        var parts = items || row.IsSplit && c.TokenBytes < 0 ? job.Parts : [new(row.Storage, row.RolloutPath, NoLimit, false)];
        for (int n = 0; n < parts.Count; n++)
        {
            var part = parts[n];
            if (CodexRollout.Find(part.RolloutPath) is not { } file) continue;
            found = true;
            var cursor = index.GetCursor(part.RolloutPath);
            // An unpacked size that did not change means that a packed file does not have to be unpacked again.
            if (!items && cursor is not null && _projections.TryGetValue(part.Storage, out var p) && (cursor.Offset == p.Bytes || cursor.Offset > p.Bytes && c.TokenBytes >= 0)) { seen |= RolloutState.Parse(cursor.State).Seen; continue; }
            using var reader = CodexRollout.Open(file, fresh ? null : cursor, ct);
            bool again = reader.Rewritten || fresh || cursor is null;
            var state = again ? new RolloutState() : RolloutState.Parse(cursor!.State);
            var sink = new CodexSink();
            if (items && again && n == 0)
            {
                if (c.Storage.Length > 0) sink.Batch.ResetConversations.Add(row.Id);
                sink.Touch(row.Id, row.Folder, PathUse.WorkingFolder, row.CreatedMs);
            }
            if (items) c = c with { Storage = ThreadCursor.FilePrefix + row.Storage, Bytes = -1 };
            var pass = new CodexRolloutPass(row, part.Storage, n, items, state, sink);
            while (reader.Next(pass.Wanted, out var line))
            {
                pass.Line(line, reader.Position);
                if (sink.Count < BatchRecords) continue;
                Add(ref batch);
                CommitFast(batch);
                batch = new();
            }
            pass.Complete();
            Add(ref batch);
            seen |= state.Seen;
            if (part.Storage == row.Id) startBranch ??= pass.StartBranch;
            parent ??= pass.Parent;
            length = reader.Position;

            void Add(ref ImportBatch b)
            {
                sink.MoveTo(b);
                b.Cursors.Add(new(part.RolloutPath, reader.Position, reader.Position, "", reader.HeadLength, reader.HeadHash, 0, state.ToString()));
                if (items) b.Cursors.Add(c.ToCursor());
            }
        }

        c = c with { TokenBytes = Math.Max(length, job.Projection?.Bytes ?? 0), StartBranch = startBranch };
        if (items) c = c with { Bytes = CodexRollout.Find(row.RolloutPath) is { } f ? new FileInfo(f).Length : 0 };
        bool onlyTotal = !found && row.Tokens > 0;
        if (onlyTotal) batch.Usage.Add(new(row.Id, row.Id, row.Model, CodexSink.Time(row.RecencyMs), row.Tokens, 0, 0, 0));
        batch.Conversations.Add(new()
        {
            SourceId = row.Id, Kind = row.Kind == ThreadKind.Main ? ConversationKind.Main : ConversationKind.Subagent, ParentSourceId = row.Kind == ThreadKind.Review ? row.Parent ?? parent : null,
            Branch = startBranch, Tokens = seen ? TokenCoverage.Recorded : onlyTotal ? TokenCoverage.Partial : TokenCoverage.NotRecorded,
            // A note makes an empty conversation visible. A new thread has no token counts before the first answer, so the note can go away again.
            Note = seen || c.Ordinal == 0 && !items ? "" : onlyTotal ? "Only the total number of tokens is known." : "Codex did not record token counts for this conversation."
        });
        if (startBranch is not null && job.Cursor.StartBranch is null)
        {
            batch.BranchLinks.Add(new(row.Id, startBranch, row.Folder, BranchRelation.StartedOn, CodexSink.Time(row.CreatedMs)));
            AddLastBranch(batch, row, startBranch);
        }
        batch.Cursors.Add(c.ToCursor());
        job.Cursor = c;
    }

    // ---------- threads of the process ----------

    /// <summary>All agents share one writer. A thread with low priority would hold it for long on a busy computer.</summary>
    void CommitFast(ImportBatch b)
    {
        var t = Thread.CurrentThread;
        t.Priority = ThreadPriority.Normal;
        try { index.Commit(b); }
        finally { t.Priority = ThreadPriority.BelowNormal; }
    }

    /// <summary>Some threads with low priority: the app works in the background while the user works. The first error stops all of them.</summary>
    static void Workers(int jobs, CancellationToken ct, Action<CancellationToken> work)
    {
        int count = Math.Min(jobs, Math.Clamp(Environment.ProcessorCount / 4, 1, 4));
        if (count == 0) return;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var errors = new ConcurrentQueue<Exception>();
        var threads = Enumerable.Range(0, count).Select(_ => new Thread(() =>
        {
            try { work(stop.Token); }
            catch (Exception e) { errors.Enqueue(e); stop.Cancel(); }
        }) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "Codex reader" }).ToList();
        foreach (var t in threads) t.Start();
        foreach (var t in threads) t.Join();
        ct.ThrowIfCancellationRequested();
        if (errors.FirstOrDefault(e => e is not OperationCanceledException) is { } error) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
    }
}
