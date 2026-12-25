using System.ComponentModel;
using System.Runtime.InteropServices;
using AgentRepos.Core.Git;
using Microsoft.Win32.SafeHandles;
using static AgentRepos.Core.Monitoring.UsnNative;

namespace AgentRepos.Core.Monitoring;

/// <summary>
/// Reads the change journal of one volume (NTFS or ReFS) without elevation. An unprivileged read has no file names, only the id of
/// the parent folder. The reader maps this id to a <see cref="DirClass"/> once and caches it. It keeps three handles on the root
/// folder of the volume and none below it, so it never blocks a deletion or rename of a user folder.
/// </summary>
internal sealed class JournalReader
{
    const uint Mask = (uint)(Reason.DataOverwrite | Reason.DataExtend | Reason.DataTruncation | Reason.FileCreate | Reason.FileDelete
        | Reason.RenameOldName | Reason.RenameNewName | Reason.ReparsePointChange);
    /// <summary>Written in place, by a program that did not make the file. The side files of a database are written like this.</summary>
    const uint RewriteMask = (uint)(Reason.DataOverwrite | Reason.DataTruncation), NotRewriteMask = (uint)(Reason.FileCreate | Reason.FileDelete | Reason.RenameOldName | Reason.RenameNewName);
    const int BufferSize = 64 * 1024, MaxCachedFolders = 100_000, MaxFileChecks = 10_000;
    /// <summary>Journal bytes per pass (80 per record). Between two passes the reader can stop or take new targets.</summary>
    const long MaxPass = 8 << 20;
    static readonly TimeSpan s_historyStep = TimeSpan.FromSeconds(10);

    [Flags] enum Seen : byte { File = 1, Rewrite = 2, Folder = 4, FolderGone = 8 }
    struct Parent { public long FirstUsn; public Seen Seen; }
    sealed record Baseline(long[] Stamps, long ValidFrom);
    sealed record PendingMap(WatchMap Map, TaskCompletionSource Done);

    readonly SafeFileHandle _sync;  // queries and reads that do not block
    readonly SafeFileHandle _wait;  // overlapped, only for waiting
    readonly SafeFileHandle _hint;  // for OpenFileById
    readonly ThreadPoolBoundHandle _bound;
    readonly unsafe byte* _buffer = (byte*)NativeMemory.AlignedAlloc(BufferSize, 8);
    readonly unsafe byte* _waitBuffer = (byte*)NativeMemory.AlignedAlloc(4096, 8);
    readonly unsafe READ_USN_JOURNAL_DATA_V1* _waitArgs = (READ_USN_JOURNAL_DATA_V1*)NativeMemory.AlignedAlloc((nuint)sizeof(READ_USN_JOURNAL_DATA_V1), 8);

    readonly ulong _serial;
    readonly MonitorOptions _options;
    readonly Action<JournalReader, ChangeBatch, long> _changed;
    readonly Action<JournalReader, int> _lost;
    readonly CancellationTokenSource _stop = new();
    readonly Lock _waitGate = new();
    unsafe NativeOverlapped* _waiting;
    bool _wake, _ended;

    // Used only by the loop.
    readonly Dictionary<UInt128, DirClass> _folders = [];
    readonly Dictionary<UInt128, WatchMap.Node> _rootIds = [];
    /// <summary>Does the folder of a root exist? By path.</summary>
    readonly Dictionary<string, bool> _present = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, Baseline> _gitFolders = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<UInt128, bool> _isSideFile = [];
    readonly Queue<(long Time, long Usn)> _history = new();
    WatchMap _map = WatchMap.Empty;
    ulong _journalId;
    long _next;
    int _missing;

    // One pass.
    Dictionary<UInt128, Parent> _parents = [];
    readonly List<(UInt128 Folder, UInt128 Parent)> _newFolders = [];
    readonly HashSet<UInt128> _renamedIn = [];
    readonly Dictionary<UInt128, UInt128> _rewritten = [];
    readonly HashSet<WatchMap.Node> _goneRoots = [];
    readonly Dictionary<string, RefreshParts> _gitParts = new(StringComparer.OrdinalIgnoreCase);

    PendingMap? _pending;
    Task _loop = Task.CompletedTask;

    public string Volume { get; }
    /// <summary>Everything before this was handed to the changed callback.</summary>
    public JournalPosition? Position { get; private set; }
    public long RecordsRead { get; private set; }
    public long FoldersResolved { get; private set; }
    public long Wakeups { get; private set; }
    public int CachedFolders => _folders.Count;

    JournalReader(string volume, SafeFileHandle sync, SafeFileHandle wait, SafeFileHandle hint, ulong serial, MonitorOptions options, Action<JournalReader, ChangeBatch, long> changed, Action<JournalReader, int> lost)
    {
        (Volume, _sync, _wait, _hint, _serial, _options, _changed, _lost) = (volume, sync, wait, hint, serial, options, changed, lost);
        _bound = ThreadPoolBoundHandle.BindHandle(wait);
    }

    /// <summary>Null, with the Win32 error, when this volume has no journal that can be read (exFAT, network, journal off).</summary>
    /// <param name="changed">Called on the loop, one at a time. The number is the journal position before the changes, or -1 when changes were lost.</param>
    /// <param name="lost">Called once, after the last access, when the journal went away.</param>
    public static JournalReader? TryOpen(string volume, MonitorOptions options, Action<JournalReader, ChangeBatch, long> changed, Action<JournalReader, int> lost, out int error)
    {
        // The root folder, not \\.\D: . Every file system call on a \\.\D: handle without FILE_TRAVERSE gives error 1.
        var sync = CreateFile(volume, FILE_READ_ATTRIBUTES | SYNCHRONIZE, FILE_SHARE_READ_WRITE_DELETE, 0, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS, 0);
        if (sync.IsInvalid) { error = Marshal.GetLastPInvokeError(); sync.Dispose(); return null; }
        if (!Query(sync, out var jd, out error)) { sync.Dispose(); return null; }
        var wait = CreateFile(volume, FILE_READ_ATTRIBUTES | SYNCHRONIZE, FILE_SHARE_READ_WRITE_DELETE, 0, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OVERLAPPED, 0);
        var hint = OpenForQuery(volume);
        if (wait.IsInvalid || hint.IsInvalid || !TryGetId(hint, out ulong serial, out _))
        { error = Marshal.GetLastPInvokeError(); sync.Dispose(); wait.Dispose(); hint.Dispose(); return null; }
        var r = new JournalReader(volume, sync, wait, hint, serial, options, changed, lost) { _journalId = jd.UsnJournalID, _next = jd.NextUsn };
        // The read can be missing on an old Windows, or be denied, also when the query works.
        error = r.Read(jd.NextUsn, out _, out _);
        if (error != 0) { r.Release(); return null; }
        return r;
    }

    /// <summary>Takes the start position now, so that changes after this call are not lost. With a position that does not fit, all targets get the full scope.</summary>
    public void Start(WatchMap map, JournalPosition? saved)
    {
        bool full = true;
        if (Query(_sync, out var jd, out _))
        {
            (_journalId, _next) = (jd.UsnJournalID, jd.NextUsn);
            // A position after the end reads "nothing new" for ever, so it must be checked here.
            full = saved is null || saved.VolumeSerial != _serial || saved.JournalId != _journalId || saved.Usn > jd.NextUsn || saved.Usn < jd.FirstUsn
                || jd.NextUsn - saved.Usn > _options.MaxCatchUp;
            if (!full) _next = saved!.Usn;
        }
        _loop = RunAsync(map, full);
    }

    /// <summary>Replaces the targets between two passes. Ends when the new targets are active.</summary>
    public Task SetMapAsync(WatchMap map)
    {
        var p = new PendingMap(map, new(TaskCreationOptions.RunContinuationsAsynchronously));
        Interlocked.Exchange(ref _pending, p)?.Done.TrySetResult();
        Wake();
        if (Volatile.Read(ref _ended)) p.Done.TrySetResult();
        return p.Done.Task;
    }

    /// <summary>The loop frees the handles and buffers itself, so nothing is freed while it is in use.</summary>
    public Task StopAsync() { _stop.Cancel(); Wake(); return _loop; }

    async Task RunAsync(WatchMap map, bool full)
    {
        await Task.Yield();
        int error = 0, failures = 0;
        try
        {
            _history.Enqueue((Environment.TickCount64, _next));
            SwapMap(map, true);
            if (full) RaiseFull();
            while (!_stop.IsCancellationRequested)
            {
                lock (_waitGate) _wake = false;
                if (Interlocked.Exchange(ref _pending, null) is { } p) { SwapMap(p.Map, false); p.Done.TrySetResult(); }
                error = Pass(out bool more);
                if (_stop.IsCancellationRequested) return;
                if (error != 0)
                {
                    // 1181 = the position was overwritten, 87 = another journal id, 1178 and 1179 = the journal is being deleted or is off.
                    if (++failures > 3 || !Query(_sync, out var jd, out error)) { if (error == 0) error = -1; return; }
                    (_journalId, _next, error) = (jd.UsnJournalID, jd.NextUsn, 0);
                    _history.Clear(); _history.Enqueue((Environment.TickCount64, _next));
                    foreach (var (path, b) in _gitFolders.ToArray()) _gitFolders[path] = b with { ValidFrom = long.MaxValue };
                    RaiseFull();
                    continue;
                }
                failures = 0;
                if (more) continue;
                await WaitForDataAsync().ConfigureAwait(false);
                Wakeups++;
                // Wait in any case, whatever the wait returned. This limits the loop to some passes per second; a real error shows up in the next read.
                if (!Volatile.Read(ref _wake)) await Task.Delay(_options.Coalesce, _stop.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
        catch (Exception e) { error = e is Win32Exception w && w.NativeErrorCode != 0 ? w.NativeErrorCode : -1; }
        finally
        {
            Volatile.Write(ref _ended, true);
            Interlocked.Exchange(ref _pending, null)?.Done.TrySetResult();
            Release();
            if (error != 0 && !_stop.IsCancellationRequested) _lost(this, error);
        }
    }

    void RaiseFull()
    {
        var b = new ChangeBatch();
        b.AddAll(_map);
        if (!b.IsEmpty) _changed(this, b, -1);
        Position = new(_serial, _journalId, _next);
    }

    // ---- Journal

    internal static unsafe bool Query(SafeFileHandle h, out USN_JOURNAL_DATA_V2 jd, out int error)
    {
        USN_JOURNAL_DATA_V2 d = default; int n;
        bool ok = DeviceIoControl(h, FSCTL_QUERY_USN_JOURNAL, null, 0, &d, sizeof(USN_JOURNAL_DATA_V2), &n, null);
        error = ok ? 0 : Marshal.GetLastPInvokeError(); jd = d; return ok;
    }

    unsafe int Read(long start, out int bytes, out long next)
    {
        var a = new READ_USN_JOURNAL_DATA_V1 { StartUsn = start, ReasonMask = Mask, UsnJournalID = _journalId, MinMajorVersion = 2, MaxMajorVersion = 3 };
        int n = 0;
        bool ok = DeviceIoControl(_sync, FSCTL_READ_UNPRIVILEGED_USN_JOURNAL, &a, sizeof(READ_USN_JOURNAL_DATA_V1), _buffer, BufferSize, &n, null);
        bytes = n; next = ok && n >= 8 ? *(long*)_buffer : start;
        return ok ? 0 : Marshal.GetLastPInvokeError();
    }

    /// <summary>Reads to the end of the journal, or one pass of it. Returns a Win32 error, or 0.</summary>
    int Pass(out bool more)
    {
        more = false;
        long start = _next, next = start;
        ClearPass();
        while (!_stop.IsCancellationRequested)
        {
            int e = Read(next, out int n, out long after);
            if (e != 0) return e;
            if (n <= 8 && after == next) break; // 8 bytes and a new position: all records in this range were filtered out
            next = after;
            HandleBuffer(n, long.MaxValue);
            if (next - start >= MaxPass) { more = true; break; }
        }
        if (_parents.Count > 0)
        {
            var batch = new ChangeBatch();
            Classify(batch, null, next);
            // Stopped in the middle: nothing is raised and the position stays before these records.
            if (_stop.IsCancellationRequested) return 0;
            if (!batch.IsEmpty) _changed(this, batch, start);
        }
        if (_stop.IsCancellationRequested) return 0;
        _next = next;
        Position = new(_serial, _journalId, next); // after the callback, so that nobody can save a position with changes that are not posted
        Remember();
        return 0;
    }

    /// <summary>Keeps one position for about each ten seconds of the last minutes.</summary>
    void Remember()
    {
        long now = Environment.TickCount64;
        if (_history.Count > 0 && now - _history.Last().Time < s_historyStep.TotalMilliseconds) return;
        _history.Enqueue((now, _next));
        while (_history.Count > 1 && now - _history.ElementAt(1).Time > _options.Replay.TotalMilliseconds) _history.Dequeue();
    }

    void ClearPass()
    {
        if (_parents.Count > 20_000) _parents = []; else _parents.Clear();
        _newFolders.Clear(); _renamedIn.Clear(); _rewritten.Clear(); _goneRoots.Clear(); _gitParts.Clear();
    }

    unsafe void HandleBuffer(int bytes, long end)
    {
        byte* last = _buffer + bytes;
        for (byte* p = _buffer + 8; p < last; p += *(uint*)p)
        {
            UInt128 file, parent; long usn; uint reason, attributes;
            switch (*(ushort*)(p + 4)) // major version. V3 is what both file systems return; V2 has 64 bit ids.
            {
                case 3: file = new(*(ulong*)(p + 16), *(ulong*)(p + 8)); parent = new(*(ulong*)(p + 32), *(ulong*)(p + 24)); usn = *(long*)(p + 40); reason = *(uint*)(p + 56); attributes = *(uint*)(p + 68); break;
                case 2: file = *(ulong*)(p + 8); parent = *(ulong*)(p + 16); usn = *(long*)(p + 24); reason = *(uint*)(p + 40); attributes = *(uint*)(p + 52); break;
                default: continue;
            }
            if (usn >= end) return;
            RecordsRead++;
            ref var info = ref CollectionsMarshal.GetValueRefOrAddDefault(_parents, parent, out bool exists);
            if (!exists) info.FirstUsn = usn;
            if ((attributes & FILE_ATTRIBUTE_DIRECTORY) == 0)
            {
                if ((reason & RewriteMask) == 0 || (reason & NotRewriteMask) != 0 || _rewritten.Count >= MaxFileChecks) info.Seen |= Seen.File;
                else { info.Seen |= Seen.Rewrite; _rewritten[file] = parent; }
                continue;
            }
            info.Seen |= Seen.Folder;
            if ((reason & (uint)(Reason.FileCreate | Reason.RenameNewName)) != 0) _newFolders.Add((file, parent));
            if ((reason & (uint)(Reason.RenameOldName | Reason.RenameNewName)) != 0) _renamedIn.Add(parent);
            if ((reason & (uint)(Reason.FileDelete | Reason.RenameOldName | Reason.RenameNewName)) == 0) continue;
            info.Seen |= Seen.FolderGone;
            if (_rootIds.TryGetValue(file, out var root)) _goneRoots.Add(root);
        }
    }

    // ---- Targets

    void SwapMap(WatchMap map, bool first)
    {
        var added = first ? [] : map.Roots.Where(r => !_map.Reported(r)).Cast<object>().Concat(map.Agents.Where(a => !_map.Reported(a))).ToHashSet(ReferenceEqualityComparer.Instance);
        _map = map;
        _folders.Clear();
        foreach (var path in _present.Keys) if (!map.IsRoot(path)) _present.Remove(path);
        var batch = new ChangeBatch();
        FindRoots(batch);
        TakeBaselines();
        long since = _next;
        if (added.Count > 0)
        {
            // Changes in a new target since the caller read it were not reported, because it was not known then.
            since = _history.Peek().Usn;
            if (_next - since > _options.MaxReplay || !Replay(since, added, batch))
                foreach (var a in added) { if (a is WatchRoot r) batch.AddAll(r); else batch.AddAll((AgentRoot)a); }
        }
        if (!batch.IsEmpty) _changed(this, batch, since);
    }

    /// <summary>Reads the last minutes again, only for some targets.</summary>
    bool Replay(long from, HashSet<object> only, ChangeBatch batch)
    {
        ClearPass();
        for (long at = from; at < _next && !_stop.IsCancellationRequested;)
        {
            if (Read(at, out int n, out long after) != 0) return false;
            if (n <= 8 && after == at) break;
            HandleBuffer(n, _next);
            at = after;
        }
        Classify(batch, only, _next);
        return true;
    }

    /// <summary>Remembers the ids of the roots, because the id of a deleted folder cannot be resolved. Reports roots that disappeared or came back.</summary>
    void FindRoots(ChangeBatch batch)
    {
        _rootIds.Clear(); _missing = 0;
        foreach (var node in _map.Nodes)
        {
            using var h = OpenForQuery(new VolumePath(Volume, node.Path).Full);
            ulong serial = 0; UInt128 id = 0;
            bool exists = !h.IsInvalid && TryGetId(h, out serial, out id) && serial == _serial;
            if (exists) _rootIds[id] = node;
            bool known = _present.TryGetValue(node.Path, out bool before);
            _present[node.Path] = exists;
            if (!exists) _missing++;
            // A repository folder that is missing at the start is news. An agent that is not installed is not.
            if (!exists && (known ? before : node.Roots.Count > 0)) batch.AddGone(node);
            else if (exists && known && !before) batch.AddBack(node);
        }
    }

    /// <summary>
    /// Reads the state of the git folders, so that the first change can be told by file already. A baseline is valid only for records
    /// after it was taken: for an older record the file can be in the baseline already.
    /// </summary>
    void TakeBaselines()
    {
        var wanted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in _map.Roots)
        {
            if (r.WorktreeId is not null) continue;
            wanted.Add(r.Path);
            foreach (var id in r.Repo.LinkedIds) wanted.Add(AdminFolder(r, id));
        }
        foreach (var path in _gitFolders.Keys) if (!wanted.Contains(path)) _gitFolders.Remove(path);
        var taken = new List<(string, long[])>();
        foreach (var path in wanted)
            if (!_gitFolders.ContainsKey(path) && GitFiles.Stamp(new VolumePath(Volume, path).Full) is { } s) taken.Add((path, s));
        if (taken.Count == 0) return;
        long from = Query(_sync, out var jd, out _) ? jd.NextUsn : long.MaxValue;
        foreach (var (path, stamps) in taken) _gitFolders[path] = new(stamps, from);
    }

    // ---- Classification

    /// <param name="only">Null, or the only roots that count.</param>
    void Classify(ChangeBatch batch, HashSet<object>? only, long next)
    {
        HandleRenames(batch, only is not null);
        foreach (var (folder, parent) in _newFolders)
        {
            // Most new folders are in places that do not matter (node_modules, temporary files). They get the class of the parent without
            // being opened: an open handle, also for a moment, could make a rename in the other program fail.
            var c = ClassOf(parent);
            if (c.Inherits) Cache(folder, c); else _folders.Remove(folder);
        }
        foreach (var (file, parent) in _rewritten)
        {
            if (ClassOf(parent) is not { Agents.Length: > 0 } c) continue;
            ref var info = ref CollectionsMarshal.GetValueRefOrNullRef(_parents, parent);
            if ((info.Seen & Seen.File) == 0 && !IsSideFile(file, c.Agents[0].Folder)) info.Seen |= Seen.File;
        }
        foreach (var (parent, info) in _parents)
        {
            if (_stop.IsCancellationRequested) return;
            var c = ClassOf(parent);
            foreach (var hit in c.Hits) if (only is null || only.Contains(hit.Root)) Apply(batch, hit, info, next);
            foreach (var a in c.Agents)
                if ((info.Seen & (Seen.File | Seen.Folder)) != 0 && (only is null || only.Contains(a.Root))) batch.AddFolder(a.Root.AgentId, a.Folder);
        }
    }

    /// <summary>A renamed folder changes the path of everything below it. Drops as little of the cache as is safe.</summary>
    void HandleRenames(ChangeBatch batch, bool replay)
    {
        bool inside = false, outside = false, roots = _goneRoots.Count > 0;
        foreach (var parent in _renamedIn)
        {
            var c = ClassOf(parent);
            if (c == DirClass.Quiet) continue; // no class changes between two silent places
            roots |= c.RootsBelow;
            if (c.UnderRoot || c.Agents.Length > 0) inside = true; else outside = true;
        }
        if (roots || inside && outside) _folders.Clear();
        // Outside folders stay outside when all renames were between watched folders.
        else if (inside) foreach (var (id, c) in _folders) if (c != DirClass.Outside) _folders.Remove(id);
        if (replay) return;
        foreach (var node in _goneRoots) { batch.AddGone(node); _present[node.Path] = false; }
        if (!roots && _missing > 0) foreach (var (_, parent) in _newFolders) if (ClassOf(parent).RootsBelow) { roots = true; break; }
        if (roots) FindRoots(batch);
    }

    void Apply(ChangeBatch batch, in DirHit hit, in Parent info, long next)
    {
        var root = hit.Root; var repo = root.Repo;
        var id = root.WorktreeId ?? (hit.AdminId is null ? "" : repo.WorktreeId(hit.AdminId));
        switch (hit.Kind)
        {
            case DirKind.Files or DirKind.Module: if (_present.GetValueOrDefault(root.Path, true)) batch.Add(repo, RefreshParts.Status, id); break;
            case DirKind.GitTop: batch.Add(repo, ChangedGitFiles(root.Path, info.FirstUsn, next), id); break;
            case DirKind.WorktreeAdmin: batch.Add(repo, ChangedGitFiles(AdminFolder(root, hit.AdminId!), info.FirstUsn, next), id); break;
            case DirKind.WorktreeRefTable: batch.Add(repo, GitFiles.Any, id); break;
            case DirKind.WorktreeList: batch.Add(repo, RefreshParts.Worktrees | RefreshParts.Refs, null); break;
            case DirKind.Refs: batch.Add(repo, RefreshParts.Refs, null); break;
            case DirKind.RefTable: batch.Add(repo, RefreshParts.Worktrees | RefreshParts.Refs | RefreshParts.Stashes, null); break;
            case DirKind.Stash:
                if ((info.Seen & (Seen.File | Seen.Rewrite)) != 0) batch.Add(repo, RefreshParts.Stashes, null);
                if ((info.Seen & Seen.FolderGone) != 0) batch.Add(repo, RefreshParts.Refs, null); // somebody removed refs/remotes, for example
                break;
        }
    }

    static string AdminFolder(WatchRoot common, string id) => common.Path + @"\worktrees\" + id;

    /// <summary>Finds which of the known files changed since the last look. Only lock files and other unknown names give nothing.</summary>
    RefreshParts ChangedGitFiles(string path, long firstUsn, long next)
    {
        if (_gitParts.TryGetValue(path, out var parts)) return parts; // two targets with the same git folder
        var now = GitFiles.Stamp(new VolumePath(Volume, path).Full);
        if (now is null) { _gitFolders.Remove(path); return _gitParts[path] = RefreshParts.Worktrees | RefreshParts.Refs; }
        parts = _gitFolders.TryGetValue(path, out var old) && firstUsn >= old.ValidFrom ? GitFiles.Compare(old.Stamps, now) : GitFiles.Any;
        _gitFolders[path] = new(now, next);
        return _gitParts[path] = parts;
    }

    DirClass ClassOf(UInt128 id)
    {
        if (_folders.TryGetValue(id, out var c)) return c;
        c = Resolve(id);
        Cache(id, c);
        return c;
    }

    void Cache(UInt128 id, DirClass c)
    {
        if (_folders.Count >= MaxCachedFolders) _folders.Clear();
        _folders[id] = c;
    }

    unsafe DirClass Resolve(UInt128 id)
    {
        FoldersResolved++;
        var d = new FILE_ID_DESCRIPTOR { dwSize = 24, Type = 2, Lo = (ulong)id, Hi = (ulong)(id >> 64) };
        using var h = OpenFileById(_hint, d, 0, FILE_SHARE_READ_WRITE_DELETE, 0, FILE_FLAG_BACKUP_SEMANTICS);
        if (h.IsInvalid) return DirClass.Unknown; // 87 = the folder was deleted. Its own record has a parent that exists.
        const int cap = 1024;
        char* b = stackalloc char[cap];
        uint n = GetFinalPathNameByHandle(h, b, cap, VOLUME_NAME_NONE);
        if (n == 0) return DirClass.Unknown;
        return n < cap ? _map.Classify(new ReadOnlySpan<char>(b, (int)n)) : FinalPath(h, VOLUME_NAME_NONE) is { } s ? _map.Classify(s) : DirClass.Unknown;
    }

    /// <summary>
    /// True for the "-shm" file of a database. Reading a database whose owner stopped without cleaning up writes to this file.
    /// Without this test our own read would look like a change by the agent and start the next read, for ever.
    /// </summary>
    bool IsSideFile(UInt128 file, string folder)
    {
        if (_isSideFile.TryGetValue(file, out bool side)) return side;
        if (_isSideFile.Count >= MaxFileChecks) _isSideFile.Clear();
        ListFolder(folder, (name, id, _, _, isFolder) =>
        {
            if (id == file) side = !isFolder && name.EndsWith("-shm", StringComparison.OrdinalIgnoreCase);
        });
        return _isSideFile[file] = side;
    }

    // ---- Waiting

    void Wake()
    {
        lock (_waitGate)
        {
            _wake = true;
            unsafe { if (_waiting != null) CancelIoEx(_wait, _waiting); }
        }
    }

    /// <summary>
    /// Ends when something is written to the journal, or after <see cref="Wake"/>. Result and buffer are not used: NTFS completes the
    /// read with records, ReFS with error 1784 and an untouched buffer. The Timeout field never fires on either.
    /// </summary>
    unsafe Task WaitForDataAsync()
    {
        lock (_waitGate)
        {
            if (_wake) return Task.CompletedTask;
            *_waitArgs = new() { StartUsn = _next, ReasonMask = Mask, BytesToWaitFor = 1, UsnJournalID = _journalId, MinMajorVersion = 2, MaxMajorVersion = 3 };
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var ov = _bound.UnsafeAllocateNativeOverlapped((_, _, p) =>
            {
                lock (_waitGate) { _waiting = null; _bound.FreeNativeOverlapped(p); }
                done.TrySetResult();
            }, null, null);
            if (!DeviceIoControl(_wait, FSCTL_READ_UNPRIVILEGED_USN_JOURNAL, _waitArgs, sizeof(READ_USN_JOURNAL_DATA_V1), _waitBuffer, 4096, null, ov)
                && Marshal.GetLastPInvokeError() != ERROR_IO_PENDING)
            {
                _bound.FreeNativeOverlapped(ov); // no completion comes after an immediate failure
                return Task.CompletedTask;
            }
            _waiting = ov; // the completion comes also after an immediate success
            return done.Task;
        }
    }

    unsafe void Release()
    {
        _bound.Dispose(); _wait.Dispose(); _sync.Dispose(); _hint.Dispose();
        NativeMemory.AlignedFree(_buffer); NativeMemory.AlignedFree(_waitBuffer); NativeMemory.AlignedFree(_waitArgs);
    }
}
