using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentRepos.Core.Model;

namespace AgentRepos.Core.Agents.Claude;

/// <summary>What the desktop app knows about each transcript.</summary>
sealed class DesktopIndex
{
    public const string PriorNote = "An earlier part of a session that goes on in a newer transcript.";
    public const string MissingNote = "The messages of this session are not on this computer any more.";
    public const string MissingState = "missing";

    readonly Dictionary<string, (DesktopSession Session, bool IsPrior)> _byTranscript = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> _missing;

    public IReadOnlyList<DesktopSession> Sessions { get; }

    public DesktopIndex(IReadOnlyList<DesktopSession> sessions, string? missing)
    {
        Sessions = sessions;
        foreach (var s in sessions) foreach (var p in s.Prior ?? []) _byTranscript[p] = (s, true);
        foreach (var s in sessions) if (s.Cli is not null) _byTranscript[s.Cli] = (s, false);
        _missing = [.. (missing ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries)];
    }

    public DesktopSession? Find(string transcript, out bool isPrior)
    {
        bool found = _byTranscript.TryGetValue(transcript, out var x);
        isPrior = x.IsPrior;
        return found ? x.Session : null;
    }

    /// <summary>The session was stored with the note that its messages are gone.</summary>
    public bool WasMissing(string transcript) => _missing.Contains(transcript);
}

/// <summary>
/// Reads the store of the Claude desktop app: one JSON file per session, the worktree registry and the plan usage.
/// Only these file names are opened. The folder also holds tokens and keys.
/// </summary>
sealed class DesktopStore(string? folder, IAgentIndex index)
{
    public const string SessionFolder = "claude-code-sessions", RegistryFile = "git-worktrees.json", UsageFile = "plan-usage-history.json";
    const string Registry = "the worktree list of the Claude app", SessionList = "the session list of the Claude app";

    /// <summary>The store is in %APPDATA%, or in the folder of the app package. The one that was written last is used.</summary>
    public static string? FindFolder(AgentPaths paths)
    {
        var candidates = new List<string> { Path.Combine(paths.AppData, "Claude") };
        try { foreach (var p in Directory.EnumerateDirectories(Path.Combine(paths.LocalAppData, "Packages"), "Claude_*")) candidates.Add(Path.Combine(p, "LocalCache", "Roaming", "Claude")); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return candidates.Where(c => Directory.Exists(Path.Combine(c, SessionFolder))).OrderByDescending(c => Directory.GetLastWriteTimeUtc(Path.Combine(c, SessionFolder))).FirstOrDefault()
            ?? candidates.FirstOrDefault(Directory.Exists);
    }

    /// <summary>Other files of the store change all the time and mean nothing here.</summary>
    public static bool IsRelevant(string folder, string changed)
    {
        var key = PathNorm.Key(changed); var root = PathNorm.Key(folder);
        return key == root || PathNorm.IsUnder(key, root + "/" + SessionFolder) || key == root + "/" + RegistryFile || key == root + "/" + UsageFile;
    }

    /// <summary>Loads what is known and, when <paramref name="compare"/> is set, reads the files that changed.</summary>
    public DesktopIndex Sync(bool compare, CancellationToken ct)
    {
        if (folder is null) return new([], index.GetState(DesktopIndex.MissingState));
        var root = Path.Combine(folder, SessionFolder);
        var cursors = index.GetCursors(root + Path.DirectorySeparatorChar);
        var sessions = new Dictionary<string, DesktopSession>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, c) in cursors) if (ClaudeJson.Parse(c.State, ClaudeJson.Default.DesktopSession) is { } s) sessions[path] = s;
        if (compare)
        {
            var batch = new ImportBatch();
            foreach (var (path, e) in Files(root).OrderByDescending(f => f.Entry.WriteTicks))
            {
                ct.ThrowIfCancellationRequested();
                cursors.TryGetValue(path, out var c);
                if (c is not null && c.Size == e.Length && c.LastWriteUtcTicks == e.WriteTicks) continue;
                if (ReadSession(path) is not { } s) continue;
                var state = JsonSerializer.Serialize(s, ClaudeJson.Default.DesktopSession);
                sessions[path] = s;
                batch.Cursors.Add(new(path, e.Length, e.Length, "", 0, "", e.WriteTicks, state));
                // Most writes change only fields that are not used here.
                if (state != c?.State) Emit(batch, s);
                if (batch.Count >= 2000) { index.Commit(batch); batch = new(); }
            }
            Worktrees(batch, sessions.Values);
            index.Commit(batch);
        }
        return new([.. sessions.Values], index.GetState(DesktopIndex.MissingState));
    }

    static IEnumerable<(string Path, TranscriptFiles.Entry Entry)> Files(string root)
    {
        foreach (var account in TranscriptFiles.List(root, ".json"))
        {
            if (!account.IsFolder) continue;
            var a = Path.Join(root, account.Name);
            foreach (var org in TranscriptFiles.List(a, ".json"))
            {
                if (!org.IsFolder) continue;
                var o = Path.Join(a, org.Name);
                foreach (var f in TranscriptFiles.List(o, ".json"))
                    if (!f.IsFolder && f.Name.StartsWith("local_", StringComparison.Ordinal)) yield return (Path.Join(o, f.Name), f);
            }
        }
    }

    static void Emit(ImportBatch b, DesktopSession s)
    {
        if (s.Cli is not null)
        {
            b.Conversations.Add(new() { SourceId = s.Cli, Title = s.Title, Model = s.Model, Folder = s.Cwd, Branch = s.Branch, StartedAt = Time(s.Created), Archived = s.Archived });
            foreach (var p in s.Prior ?? []) b.Conversations.Add(new() { SourceId = p, Archived = s.Archived, Note = DesktopIndex.PriorNote });
        }
        if (s.Branch is not null)
        {
            if (s.HasWorktree) b.BranchLinks.Add(new(s.SourceId, s.Branch, s.Origin, BranchRelation.Created, Time(s.Created)));
            else b.BranchLinks.Add(new(s.SourceId, s.Branch, s.Origin ?? s.Cwd, BranchRelation.Interacted, null));
        }
        if (s.SourceBranch is not null) b.BranchLinks.Add(new(s.SourceId, s.SourceBranch, s.Origin ?? s.Cwd, BranchRelation.StartedOn, Time(s.Created)));
        foreach (var w in s.Written ?? []) Link(w, BranchRelation.Wrote);
        foreach (var w in s.Worked ?? []) Link(w, BranchRelation.Interacted);
        foreach (var p in s.Pulls ?? []) b.PullRequests.Add(new(s.SourceId, p.Url, p.Number, p.Repository, p.Branch, p.State, null));

        void Link(string entry, BranchRelation relation)
        {
            int nul = entry.IndexOf('\0');
            var branch = entry[(nul + 1)..];
            if (branch.Length > 0) b.BranchLinks.Add(new(s.SourceId, branch, nul > 0 ? entry[..nul] : s.Origin ?? s.Cwd, relation, null));
        }
    }

    // ---------- worktrees ----------

    /// <summary>
    /// The app drops entries from its list when it archives a session, but the folder can stay for 30 days with work in it.
    /// So the entries are remembered, and the session files add those that were never seen in the list.
    /// </summary>
    void Worktrees(ImportBatch batch, IEnumerable<DesktopSession> all)
    {
        const string known = "registry", written = "registry.written";
        var path = Path.Combine(folder!, RegistryFile);
        var stored = index.GetState(known);
        var entries = ClaudeJson.Parse(stored, ClaudeJson.Default.ListRegisteredWorktree) ?? [];
        var file = new FileInfo(path);
        var cursor = index.GetCursor(path);
        if (file.Exists && (cursor is null || cursor.Size != file.Length || cursor.LastWriteUtcTicks != file.LastWriteTimeUtc.Ticks) && ReadRegistry(path) is { } now)
        {
            foreach (var e in now)
            {
                int i = entries.FindIndex(x => x.Created == e.Created && PathNorm.Key(x.Path) == PathNorm.Key(e.Path));
                if (i < 0) entries.Add(e); else entries[i] = e with { Session = e.Session ?? entries[i].Session };
            }
            batch.State[known] = JsonSerializer.Serialize(entries, ClaudeJson.Default.ListRegisteredWorktree);
            batch.Cursors.Add(new(path, file.Length, file.Length, "", 0, "", file.LastWriteTimeUtc.Ticks));
        }

        var sessions = all.ToList();
        var byId = new Dictionary<string, DesktopSession>();
        foreach (var s in sessions) byId[s.Id] = s;
        var rows = new List<AgentWorktree>();
        var urls = new List<(string Id, string Url)>();
        var listed = new HashSet<(string, string)>();
        foreach (var e in entries)
        {
            var s = e.Session is null ? null : byId.GetValueOrDefault(e.Session);
            var id = s?.SourceId ?? e.Session;
            // A pooled worktree was given back: it is clean, and the app can use it for another session.
            rows.Add(new(e.Path, e.Branch, e.SourceBranch, e.Repo, Time(e.Created), id, Registry, e.Pooled ? null : s?.DeletionRisk));
            if (id is not null) { listed.Add((PathNorm.Key(e.Path), id)); if (e.RemoteUrl is not null) urls.Add((id, e.RemoteUrl)); }
        }
        long recent = DateTimeOffset.UtcNow.AddMinutes(-10).ToUnixTimeMilliseconds();
        foreach (var s in sessions)
            // A new session is in the list a moment later. Waiting avoids two rows for one worktree.
            if (s.HasWorktree && s.Created < recent && !listed.Contains((PathNorm.Key(s.Cwd), s.SourceId)))
                rows.Add(new(s.Cwd!, s.Branch, s.SourceBranch, s.Origin, Time(s.Created), s.SourceId, SessionList, s.DeletionRisk));

        var sb = new StringBuilder();
        foreach (var r in rows.OrderBy(r => r.Path, StringComparer.Ordinal).ThenBy(r => r.CreatedAt)) sb.Append(r).Append('\n');
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
        if (rows.Count == 0 || hash == index.GetState(written)) return;
        batch.Worktrees.AddRange(rows);
        foreach (var (id, url) in urls.DistinctBy(u => u.Id)) batch.Conversations.Add(new() { SourceId = id, RemoteUrl = url });
        batch.State[written] = hash;
    }

    static List<RegisteredWorktree>? ReadRegistry(string path)
    {
        var bytes = SmallFile.Read(path, 2);
        if (bytes.Length == 0) return null;
        try
        {
            using var d = JsonDocument.Parse(bytes);
            var l = new List<RegisteredWorktree>();
            if (d.RootElement.ValueKind != JsonValueKind.Object || !d.RootElement.TryGetProperty("worktrees", out var w) || w.ValueKind != JsonValueKind.Object) return null;
            foreach (var p in w.EnumerateObject())
            {
                var e = p.Value;
                if (e.ValueKind != JsonValueKind.Object || Str(e, "path") is not { } folder) continue;
                // "local_x/wt/folder-0" is a second folder of session local_x.
                var session = Str(e, "leasedBy") is { } lease ? lease.Split('/')[0] : Str(e, "lastLessee")?.Split('/')[0];
                string? url = e.TryGetProperty("originRemote", out var o) && o.ValueKind == JsonValueKind.Object && Str(o, "host") is { } host && Str(o, "repo") is { } repo ? $"https://{host}/{repo}" : null;
                l.Add(new(folder, Num(e, "createdAt"), Str(e, "branch"), Str(e, "sourceBranch"), Str(e, "baseRepo"), session, Str(e, "leasedBy") is null, url));
            }
            return l;
        }
        catch (JsonException) { return null; }

        static string? Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;
        static long Num(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;
    }

    // ---------- session files ----------

    /// <summary>97% of a file is the configuration of remote servers. It is skipped without decoding.</summary>
    internal static DesktopSession? ReadSession(string path)
    {
        var bytes = SmallFile.Read(path, 1);
        if (bytes.Length == 0) return null;
        string? id = null, cli = null, title = null, model = null, cwd = null, origin = null, branch = null, source = null;
        long created = 0, active = 0, focused = 0, archivedAt = 0; bool archived = false, unavailable = false; int turns = 0;
        List<string>? prior = null, written = null, worked = null; List<DesktopPull>? pulls = null;
        try
        {
            var j = new Utf8JsonReader(bytes);
            if (!j.Read() || j.TokenType != JsonTokenType.StartObject) return null;
            while (j.Read() && j.TokenType == JsonTokenType.PropertyName)
            {
                if (j.ValueTextEquals("sessionId"u8)) id = Json.String(ref j);
                else if (j.ValueTextEquals("cliSessionId"u8)) cli = Json.String(ref j);
                else if (j.ValueTextEquals("priorCliSessionIds"u8)) prior = Strings(ref j);
                else if (j.ValueTextEquals("title"u8)) title = Json.String(ref j);
                else if (j.ValueTextEquals("model"u8)) model = Json.String(ref j);
                else if (j.ValueTextEquals("cwd"u8)) cwd = Json.String(ref j);
                else if (j.ValueTextEquals("originCwd"u8)) origin = Json.String(ref j);
                else if (j.ValueTextEquals("branch"u8)) branch = Json.String(ref j);
                else if (j.ValueTextEquals("sourceBranch"u8)) source = Json.String(ref j);
                else if (j.ValueTextEquals("createdAt"u8)) created = Json.Long(ref j);
                else if (j.ValueTextEquals("lastActivityAt"u8)) active = Json.Long(ref j);
                else if (j.ValueTextEquals("lastFocusedAt"u8)) focused = Json.Long(ref j);
                else if (j.ValueTextEquals("archiveSetAtMs"u8)) archivedAt = Json.Long(ref j);
                else if (j.ValueTextEquals("isArchived"u8)) archived = Json.Bool(ref j);
                else if (j.ValueTextEquals("transcriptUnavailable"u8)) unavailable = Json.Bool(ref j);
                else if (j.ValueTextEquals("completedTurns"u8)) turns = (int)Json.Long(ref j);
                else if (j.ValueTextEquals("writtenBranches"u8)) written = Strings(ref j);
                else if (j.ValueTextEquals("workedBranches"u8)) worked = Strings(ref j);
                else if (j.ValueTextEquals("prs"u8)) pulls = Pulls(ref j);
                else { j.Read(); j.Skip(); }
            }
        }
        catch (Exception e) when (Json.IsDamage(e)) { return null; }
        return new()
        {
            // The app can rename the field, the file name stays.
            Id = NotEmpty(id) ?? Path.GetFileNameWithoutExtension(path), Cli = NotEmpty(cli), Prior = prior, Title = string.IsNullOrWhiteSpace(title) ? null : ClaudeText.Redact(title.Trim()), Model = NotEmpty(model),
            Cwd = NotEmpty(cwd), Origin = NotEmpty(origin), Branch = NotEmpty(branch), SourceBranch = NotEmpty(source), Created = created, Active = active, Focused = focused,
            Archived = archived, ArchivedAt = archivedAt, Unavailable = unavailable, Turns = turns, Written = written, Worked = worked, Pulls = pulls
        };
        static string? NotEmpty(string? s) => string.IsNullOrEmpty(s) ? null : s;
    }

    static List<string>? Strings(ref Utf8JsonReader j)
    {
        j.Read();
        if (j.TokenType != JsonTokenType.StartArray) { j.Skip(); return null; }
        var l = new List<string>();
        while (j.Read() && j.TokenType != JsonTokenType.EndArray) if (j.TokenType == JsonTokenType.String) l.Add(j.GetString()!); else j.Skip();
        return l.Count == 0 ? null : l;
    }

    static List<DesktopPull>? Pulls(ref Utf8JsonReader j)
    {
        j.Read();
        if (j.TokenType != JsonTokenType.StartArray) { j.Skip(); return null; }
        var l = new List<DesktopPull>();
        while (j.Read() && j.TokenType != JsonTokenType.EndArray)
        {
            if (j.TokenType != JsonTokenType.StartObject) { j.Skip(); continue; }
            string? url = null, repo = null, branch = null, state = null; int number = 0; bool foreign = false;
            while (j.Read() && j.TokenType == JsonTokenType.PropertyName)
                if (j.ValueTextEquals("prNumber"u8)) number = (int)Json.Long(ref j);
                else if (j.ValueTextEquals("url"u8)) url = Json.String(ref j);
                else if (j.ValueTextEquals("repo"u8)) repo = Json.String(ref j);
                else if (j.ValueTextEquals("branch"u8)) branch = Json.String(ref j);
                else if (j.ValueTextEquals("state"u8)) state = Json.String(ref j);
                // The app marks pull requests that the session only looked at.
                else if (j.ValueTextEquals("unvouched"u8) || j.ValueTextEquals("notOwnRead"u8) || j.ValueTextEquals("onlySeen"u8)) foreign |= Json.Bool(ref j);
                else { j.Read(); j.Skip(); }
            if (!foreign && !string.IsNullOrEmpty(url) && number > 0) l.Add(new(number, url, repo, branch, state));
        }
        return l.Count == 0 ? null : l;
    }

    static DateTimeOffset? Time(long ms) => ms > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : null;
}
